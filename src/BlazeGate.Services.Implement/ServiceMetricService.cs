using BlazeGate.Common.Autofac;
using BlazeGate.Model.EFCore;
using BlazeGate.Model.WebApi;
using BlazeGate.Model.WebApi.Request;
using BlazeGate.Model.WebApi.Response;
using BlazeGate.Services.Interface;
using Microsoft.EntityFrameworkCore;

namespace BlazeGate.Services.Implement
{
    /// <summary>
    /// 服务指标查询。各网关节点把指标写入同一个数据库并用 NodeId 区分，此处直接聚合。
    /// </summary>
    internal class ServiceMetricService(BlazeGateContext db) : IServiceMetricService, IScopeDenpendency
    {
        /// <summary>时延直方图边界（毫秒），最后一个桶为溢出桶</summary>
        private static readonly int[] Bounds = [10, 25, 50, 100, 200, 500, 1000, 2000, 5000];

        public async Task<ApiResult<MetricQueryResult>> Query(string? serviceName, MetricQuery query)
        {
            try
            {
                var (start, end, bucketMinutes) = ResolveRange(query);
                var startUtc = start.ToUniversalTime();
                var endUtc = end.ToUniversalTime();
                serviceName = NormalizeName(serviceName);
                var path = string.IsNullOrWhiteSpace(query.Path) ? null : query.Path;
                var nodeId = string.IsNullOrWhiteSpace(query.NodeId) ? null : query.NodeId;
                var includeClient = query.IncludeClientErrors;

                // 一次分组取到（时间桶 / 路径 / 节点）粒度数据，其余维度在内存中汇总
                var rows = await db.ServiceRequestMetrics
                    .Where(x => serviceName == null || x.ServiceName == serviceName)
                    .Where(x => x.BucketTime >= startUtc && x.BucketTime < endUtc)
                    .Where(x => path == null || x.Path == path)
                    .Where(x => nodeId == null || x.NodeId == nodeId)
                    .GroupBy(x => new { Slot = EF.Functions.DateDiffMinute(startUtc, x.BucketTime) / bucketMinutes, x.ServiceName, x.Path, x.NodeId })
                    .Select(g => new MetricRow
                    {
                        Slot = g.Key.Slot,
                        ServiceName = g.Key.ServiceName,
                        Path = g.Key.Path,
                        NodeId = g.Key.NodeId,
                        Requests = g.Sum(x => x.RequestCount),
                        ClientErrors = g.Sum(x => x.ClientErrorCount),
                        ServerErrors = g.Sum(x => x.ServerErrorCount),
                        TotalUs = g.Sum(x => x.TotalDurationUs),
                        Le10 = g.Sum(x => x.Le10),
                        Le25 = g.Sum(x => x.Le25),
                        Le50 = g.Sum(x => x.Le50),
                        Le100 = g.Sum(x => x.Le100),
                        Le200 = g.Sum(x => x.Le200),
                        Le500 = g.Sum(x => x.Le500),
                        Le1000 = g.Sum(x => x.Le1000),
                        Le2000 = g.Sum(x => x.Le2000),
                        Le5000 = g.Sum(x => x.Le5000),
                        Gt5000 = g.Sum(x => x.Gt5000)
                    })
                    .ToListAsync();

                var slotCount = (int)(end - start).TotalMinutes / bucketMinutes;
                var slotSeconds = bucketMinutes * 60d;
                var totalSeconds = Math.Max(1, (end - start).TotalSeconds);
                var slotTotals = rows.GroupBy(x => x.Slot).ToDictionary(g => g.Key, Fold);
                var total = Fold(rows);

                var points = new List<MetricPoint>(slotCount);
                for (var slot = 0; slot < slotCount; slot++)
                {
                    points.Add(Fill(slotTotals.GetValueOrDefault(slot), start.AddMinutes((long)slot * bucketMinutes), slotSeconds, includeClient));
                }

                var destinations = await QueryDestinations(db, serviceName, nodeId, startUtc, endUtc, totalSeconds, includeClient);
                var clientIps = await QueryClientIps(db, serviceName, nodeId, startUtc, endUtc, totalSeconds, includeClient);

                return ApiResult<MetricQueryResult>.SuccessResult(new MetricQueryResult
                {
                    Start = start,
                    End = end,
                    BucketMinutes = bucketMinutes,
                    Overview = new MetricOverview
                    {
                        Requests = total.Requests,
                        Rps = total.Requests / totalSeconds,
                        PeakRps = points.Count == 0 ? 0 : points.Max(x => x.Rps),
                        AvgMs = total.AverageMs,
                        P95Ms = Percentile(total),
                        ClientErrors = total.ClientErrors,
                        ServerErrors = total.ServerErrors,
                        ErrorRate = total.ErrorRate(includeClient)
                    },
                    Points = points,
                    Paths = rows.GroupBy(x => new { x.ServiceName, x.Path })
                        .Select(g => ToItem(g.Key.ServiceName, g.Key.Path, Fold(g), totalSeconds, includeClient))
                        .OrderByDescending(x => x.Requests).Take(50).ToList(),
                    Nodes = rows.GroupBy(x => new { x.ServiceName, x.NodeId })
                        .Select(g => ToItem(g.Key.ServiceName, g.Key.NodeId, Fold(g), totalSeconds, includeClient))
                        .OrderByDescending(x => x.Requests).ToList(),
                    Destinations = destinations,
                    ClientIps = clientIps,
                    // 只有跨服务查看时才需要服务下拉
                    AllServices = serviceName == null ? await LoadServiceNames(db) : [],
                    AllPaths = await db.ServiceRequestMetrics.Where(x => serviceName == null || x.ServiceName == serviceName)
                        .Select(x => x.Path).Distinct().OrderBy(x => x).Take(200).ToListAsync(),
                    AllNodes = await db.ServiceRequestMetrics.Where(x => serviceName == null || x.ServiceName == serviceName)
                        .Select(x => x.NodeId).Distinct().OrderBy(x => x).Take(50).ToListAsync()
                });
            }
            catch (Exception ex)
            {
                return ApiResult<MetricQueryResult>.FailResult(ex.Message);
            }
        }

        /// <summary>
        /// 网关中已配置的服务名称，统一小写（与指标表里写入的服务名一致）。
        /// </summary>
        private static async Task<List<string>> LoadServiceNames(BlazeGateContext db)
        {
            var names = await db.Services.AsNoTracking().Select(x => x.ServiceName).ToListAsync();

            return [.. names.Where(x => !string.IsNullOrWhiteSpace(x))
                .Select(x => x.Trim().ToLowerInvariant()).Distinct().OrderBy(x => x)];
        }

        /// <summary>
        /// 服务名统一转小写再比较：网关写入的就是小写，这样调用方即使传原始大小写
        /// （如 Dashboard 下拉框里的 <c>WebApiSample</c>）也能命中数据，不依赖数据库排序规则的大小写敏感性。
        /// 空白返回 null，表示不限定服务（跨服务汇总）。
        /// </summary>
        private static string? NormalizeName(string? serviceName) => string.IsNullOrWhiteSpace(serviceName) ? null : serviceName.Trim().ToLowerInvariant();

        /// <summary>
        /// 目标节点（下游转发目标）维度的指标。该维度不采集请求路径，因此不受路径筛选影响；
        /// 网关节点筛选则同样生效（表里有 NodeId）。
        /// </summary>
        private static async Task<List<MetricItem>> QueryDestinations(
            BlazeGateContext db, string? serviceName, string? nodeId, DateTime startUtc, DateTime endUtc, double totalSeconds, bool includeClient)
        {
            var rows = await db.ServiceDestinationMetrics
                .Where(x => serviceName == null || x.ServiceName == serviceName)
                .Where(x => x.BucketTime >= startUtc && x.BucketTime < endUtc)
                .Where(x => nodeId == null || x.NodeId == nodeId)
                .GroupBy(x => new { x.ServiceName, x.Destination })
                .Select(g => new MetricRow
                {
                    ServiceName = g.Key.ServiceName,
                    Destination = g.Key.Destination,
                    Requests = g.Sum(x => x.RequestCount),
                    ClientErrors = g.Sum(x => x.ClientErrorCount),
                    ServerErrors = g.Sum(x => x.ServerErrorCount),
                    TotalUs = g.Sum(x => x.TotalDurationUs),
                    Le10 = g.Sum(x => x.Le10),
                    Le25 = g.Sum(x => x.Le25),
                    Le50 = g.Sum(x => x.Le50),
                    Le100 = g.Sum(x => x.Le100),
                    Le200 = g.Sum(x => x.Le200),
                    Le500 = g.Sum(x => x.Le500),
                    Le1000 = g.Sum(x => x.Le1000),
                    Le2000 = g.Sum(x => x.Le2000),
                    Le5000 = g.Sum(x => x.Le5000),
                    Gt5000 = g.Sum(x => x.Gt5000)
                })
                .OrderByDescending(x => x.Requests)
                .ToListAsync();

            return [.. rows.Select(x => ToItem(x.ServiceName, x.Destination, Fold([x]), totalSeconds, includeClient))];
        }

        /// <summary>
        /// 客户端 IP 维度的指标，按请求数取前 50 个（IP 数量不可控，不返回全量）。
        /// 与目标节点维度一样不采集请求路径，因此不受路径筛选影响；网关节点筛选同样生效。
        /// </summary>
        private static async Task<List<MetricItem>> QueryClientIps(
            BlazeGateContext db, string? serviceName, string? nodeId, DateTime startUtc, DateTime endUtc, double totalSeconds, bool includeClient)
        {
            var rows = await db.ServiceClientIpMetrics
                .Where(x => serviceName == null || x.ServiceName == serviceName)
                .Where(x => x.BucketTime >= startUtc && x.BucketTime < endUtc)
                .Where(x => nodeId == null || x.NodeId == nodeId)
                .GroupBy(x => new { x.ServiceName, x.ClientIp })
                .Select(g => new MetricRow
                {
                    ServiceName = g.Key.ServiceName,
                    ClientIp = g.Key.ClientIp,
                    Requests = g.Sum(x => x.RequestCount),
                    ClientErrors = g.Sum(x => x.ClientErrorCount),
                    ServerErrors = g.Sum(x => x.ServerErrorCount),
                    TotalUs = g.Sum(x => x.TotalDurationUs),
                    Le10 = g.Sum(x => x.Le10),
                    Le25 = g.Sum(x => x.Le25),
                    Le50 = g.Sum(x => x.Le50),
                    Le100 = g.Sum(x => x.Le100),
                    Le200 = g.Sum(x => x.Le200),
                    Le500 = g.Sum(x => x.Le500),
                    Le1000 = g.Sum(x => x.Le1000),
                    Le2000 = g.Sum(x => x.Le2000),
                    Le5000 = g.Sum(x => x.Le5000),
                    Gt5000 = g.Sum(x => x.Gt5000)
                })
                .OrderByDescending(x => x.Requests)
                .Take(50)
                .ToListAsync();

            return [.. rows.Select(x => ToItem(x.ServiceName, x.ClientIp, Fold([x]), totalSeconds, includeClient))];
        }

        /// <summary>
        /// Anchor 的安全区间。Anchor 由前端传入且未做校验，极端值会在本地时间转 UTC 后
        /// 落到 SQL Server <c>datetime</c> 的下界（1753-01-01）之外，或在 <c>AddMonths(1)</c> 时溢出，
        /// 这里统一收敛到安全区间内（指标数据只保留最近若干天，区间外的查询结果本来就是空）。
        /// </summary>
        private static readonly DateTime MinAnchor = new(1754, 1, 1);

        private static readonly DateTime MaxAnchor = new(9999, 11, 1);

        /// <summary>
        /// 天：所选日按小时；周：所选周（周一起）按天；月：所选月按天
        /// </summary>
        private static (DateTime Start, DateTime End, int BucketMinutes) ResolveRange(MetricQuery query)
        {
            var anchor = (query.Anchor ?? DateTime.Now).Date;
            if (anchor < MinAnchor) anchor = MinAnchor;
            else if (anchor > MaxAnchor) anchor = MaxAnchor;

            if (query.Dimension == MetricDimension.Week)
            {
                var monday = anchor.AddDays(-(((int)anchor.DayOfWeek + 6) % 7));
                return (monday, monday.AddDays(7), 1440);
            }

            if (query.Dimension == MetricDimension.Month)
            {
                var firstDay = new DateTime(anchor.Year, anchor.Month, 1);
                return (firstDay, firstDay.AddMonths(1), 1440);
            }

            return (anchor, anchor.AddDays(1), 60);
        }

        private static MetricTotal Fold(IEnumerable<MetricRow> rows)
        {
            long requests = 0, clientErrors = 0, serverErrors = 0, totalUs = 0;
            var latency = new long[10];

            foreach (var row in rows)
            {
                requests += row.Requests;
                clientErrors += row.ClientErrors;
                serverErrors += row.ServerErrors;
                totalUs += row.TotalUs;

                var source = row.Latency;
                for (var i = 0; i < latency.Length; i++) latency[i] += source[i];
            }

            return new MetricTotal(requests, clientErrors, serverErrors, totalUs, latency);
        }

        private static MetricPoint Fill(MetricTotal total, DateTime time, double seconds, bool includeClient)
        {
            return new MetricPoint
            {
                Time = time,
                Requests = total.Requests,
                Rps = total.Requests / seconds,
                AvgMs = total.AverageMs,
                P95Ms = Percentile(total),
                ErrorRate = total.ErrorRate(includeClient)
            };
        }

        private static MetricItem ToItem(string serviceName, string name, MetricTotal total, double seconds, bool includeClient)
        {
            return new MetricItem
            {
                ServiceName = serviceName,
                Name = name,
                Requests = total.Requests,
                Rps = total.Requests / seconds,
                AvgMs = total.AverageMs,
                P95Ms = Percentile(total),
                ErrorRate = total.ErrorRate(includeClient)
            };
        }

        /// <summary>
        /// 由直方图近似计算 P95，返回所在桶的上界（毫秒）
        /// </summary>
        private static double Percentile(MetricTotal total)
        {
            if (total.Requests <= 0) return 0;

            var target = total.Requests * 0.95;
            long accumulated = 0;
            for (var i = 0; i < total.Latency.Length; i++)
            {
                accumulated += total.Latency[i];
                if (accumulated >= target) return Bounds[Math.Min(i, Bounds.Length - 1)];
            }

            return Bounds[^1];
        }

        private sealed class MetricRow
        {
            public int Slot { get; set; }
            public string ServiceName { get; set; }
            public string Path { get; set; }
            public string Destination { get; set; }
            public string ClientIp { get; set; }
            public string NodeId { get; set; }
            public long Requests { get; set; }
            public long ClientErrors { get; set; }
            public long ServerErrors { get; set; }
            public long TotalUs { get; set; }

            public long Le10 { get; set; }
            public long Le25 { get; set; }
            public long Le50 { get; set; }
            public long Le100 { get; set; }
            public long Le200 { get; set; }
            public long Le500 { get; set; }
            public long Le1000 { get; set; }
            public long Le2000 { get; set; }
            public long Le5000 { get; set; }
            public long Gt5000 { get; set; }

            public long[] Latency => [Le10, Le25, Le50, Le100, Le200, Le500, Le1000, Le2000, Le5000, Gt5000];
        }

        private readonly record struct MetricTotal(long Requests, long ClientErrors, long ServerErrors, long TotalUs, long[] Latency)
        {
            public double AverageMs => Requests > 0 ? TotalUs / (double)Requests / 1000 : 0;

            public double ErrorRate(bool includeClient)
            {
                if (Requests <= 0) return 0;
                return (ServerErrors + (includeClient ? ClientErrors : 0)) / (double)Requests;
            }
        }
    }
}
