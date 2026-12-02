using BlazeGate.Common.Autofac;
using BlazeGate.Model.EFCore;
using BlazeGate.Model.WebApi;
using BlazeGate.Model.WebApi.Request;
using BlazeGate.Model.WebApi.Response;
using BlazeGate.Services.Interface;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace BlazeGate.Services.Implement
{
    /// <summary>
    /// 服务指标查询。各网关节点把指标写入同一个数据库并用 NodeId 区分，此处直接聚合。
    /// </summary>
    internal class ServiceMetricService(BlazeGateContext db, IMemoryCache cache) : IServiceMetricService, IScopeDenpendency
    {
        /// <summary>时延直方图边界（毫秒），最后一个桶为 &gt;60000ms 的溢出桶</summary>
        private static readonly int[] Bounds = [10, 25, 50, 100, 200, 500, 1000, 2000, 5000, 10000, 30000, 60000];

        /// <summary>
        /// 查询结果缓存时长。指标按 <c>Metrics:FlushSeconds</c>（默认 10 秒）落库，
        /// 缓存这段时间可以把多个页面、多个用户的重复查询合并掉，而这期间数据本来就不会变。
        /// </summary>
        private static readonly TimeSpan CacheDuration = TimeSpan.FromSeconds(10);

        public async Task<ApiResult<MetricQueryResult>> Query(string? serviceName, MetricQuery query)
        {
            query ??= new MetricQuery();
            var key = BuildCacheKey(serviceName, query);

            // GetOrCreateAsync 对同一个键是原子的：缓存刚要过期时多个页面同时刷新，也只有一次查询落到数据库
            var result = await cache.GetOrCreateAsync(key, entry =>
            {
                entry.AbsoluteExpirationRelativeToNow = CacheDuration;
                return QueryCoreAsync(serviceName, query);
            }) ?? ApiResult<MetricQueryResult>.FailResult();

            // 失败结果不留在缓存里：网关/数据库恢复后要能立刻拿到数据
            if (!result.Success) cache.Remove(key);

            return result;
        }

        /// <summary>
        /// 缓存键。实时维度忽略基准日期（解析区间时不看它），其它维度必须带上日期，
        /// 否则翻到别的日期会命中上一个日期的缓存。
        /// </summary>
        private static string BuildCacheKey(string? serviceName, MetricQuery query)
        {
            var anchor = query.Dimension == MetricDimension.Realtime
                ? "*"
                : (query.Anchor?.Date ?? DateTime.Now.Date).ToString("yyyyMMdd");

            return $"{NormalizeName(serviceName) ?? "*"}|{(int)query.Dimension}|{anchor}|{query.Path}|{query.NodeId}|{query.IncludeClientErrors}";
        }

        private async Task<ApiResult<MetricQueryResult>> QueryCoreAsync(string? serviceName, MetricQuery query)
        {
            try
            {
                var (start, end, bucketMinutes) = ResolveRange(query);
                var startUtc = start.ToUniversalTime();
                var endUtc = end.ToUniversalTime();
                var nowUtc = DateTime.UtcNow;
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
                        Le10000 = g.Sum(x => x.Le10000),
                        Le30000 = g.Sum(x => x.Le30000),
                        Le60000 = g.Sum(x => x.Le60000),
                        Gt60000 = g.Sum(x => x.Gt60000)
                    })
                    .ToListAsync();

                var slotCount = (int)(end - start).TotalMinutes / bucketMinutes;
                var slotSeconds = bucketMinutes * 60d;
                // 平均 RPS 的分母取“有请求的时间跨度”，而不是整个统计区间。否则当天只运行了几小时时，
                // 没有流量的小时也会被计入平均，导致平均值远低于实际负载（如 3 小时跑了 138 万请求显示成 16 RPS）。
                // 汇总用全量数据的时间跨度，明细表则各算各的跨度，避免只在部分时段活跃的记录被整段空闲时间稀释。
                var averageSeconds = ResolveAverageSeconds(rows, startUtc, bucketMinutes, nowUtc);
                var slotTotals = rows.GroupBy(x => x.Slot).ToDictionary(g => g.Key, Fold);
                var total = Fold(rows);

                var points = new List<MetricPoint>(slotCount);
                var peakRps = 0d;
                var hasCompleted = false;
                for (var slot = 0; slot < slotCount; slot++)
                {
                    var bucketStart = startUtc.AddMinutes((long)slot * bucketMinutes);
                    // 统计区间可能延伸到未来（当天还没走完的小时、本周/本月还没到的日期），
                    // 这些时段不可能有数据，不生成空点，避免图表右侧出现一大片空白
                    if (bucketStart >= nowUtc) break;

                    var bucketEnd = bucketStart.AddMinutes(bucketMinutes);
                    // 正在累计的桶按“已过去的时间”折算速率，否则每到一个整点（或新的一天）
                    // 曲线末端就会从几百直接掉到接近 0，看起来像流量突然断了。
                    var seconds = bucketStart < nowUtc && nowUtc < bucketEnd
                        ? Math.Max(1, (nowUtc - bucketStart).TotalSeconds)
                        : slotSeconds;

                    var point = Fill(slotTotals.GetValueOrDefault(slot), start.AddMinutes((long)slot * bucketMinutes), seconds, includeClient);
                    points.Add(point);

                    // 峰值只统计已经走完的桶：未走完的桶样本太少，容易冲出一个虚高的瞬时值
                    if (nowUtc >= bucketEnd && point.Requests > 0)
                    {
                        hasCompleted = true;
                        if (point.Rps > peakRps) peakRps = point.Rps;
                    }
                }

                // 整个区间都还没走完（例如刚开始有流量）时退回到全部桶的最大值，避免峰值显示成 0
                if (!hasCompleted) peakRps = points.Count == 0 ? 0 : points.Max(x => x.Rps);

                var destinations = await QueryDestinations(db, serviceName, nodeId, startUtc, endUtc, bucketMinutes, includeClient, nowUtc);
                var clientIps = await QueryClientIps(db, serviceName, nodeId, startUtc, endUtc, bucketMinutes, includeClient, nowUtc);

                return ApiResult<MetricQueryResult>.SuccessResult(new MetricQueryResult
                {
                    Start = start,
                    End = end,
                    BucketMinutes = bucketMinutes,
                    Overview = new MetricOverview
                    {
                        Requests = total.Requests,
                        Rps = Rate(total.Requests, averageSeconds),
                        PeakRps = peakRps,
                        AvgMs = total.AverageMs,
                        P95Ms = Percentile(total),
                        ClientErrors = total.ClientErrors,
                        ServerErrors = total.ServerErrors,
                        ErrorRate = total.ErrorRate(includeClient)
                    },
                    Points = points,
                    Paths = rows.GroupBy(x => new { x.ServiceName, x.Path })
                        .Select(g => ToItem(g.Key.ServiceName, g.Key.Path, Fold(g), ResolveAverageSeconds(g, startUtc, bucketMinutes, nowUtc), includeClient))
                        .OrderByDescending(x => x.Requests).Take(50).ToList(),
                    Nodes = rows.GroupBy(x => new { x.ServiceName, x.NodeId })
                        .Select(g => ToItem(g.Key.ServiceName, g.Key.NodeId, Fold(g), ResolveAverageSeconds(g, startUtc, bucketMinutes, nowUtc), includeClient))
                        .OrderByDescending(x => x.Requests).ToList(),
                    Destinations = destinations,
                    ClientIps = clientIps,
                    // 只有跨服务查看时才需要服务下拉
                    AllServices = serviceName == null ? await LoadServiceNames(db) : [],
                    // 候选路径/节点只取当前统计区间内的值。不限定时间会扫描保留期（默认 180 天）的全部
                    // 历史行，而页面每 10~30 秒刷新一次，代价随数据量线性增长且与所选区间无关。
                    // 路径/节点筛选本身不参与：筛选之后仍然要能切到窗口内的其它值。
                    AllPaths = await LoadPaths(db, serviceName, startUtc, endUtc),
                    AllNodes = await LoadNodes(db, serviceName, startUtc, endUtc)
                });
            }
            catch (Exception ex)
            {
                return ApiResult<MetricQueryResult>.FailResult(ex.Message);
            }
        }

        /// <summary>统计区间内出现过的请求路径（路径下拉候选，最多 200 个）</summary>
        private static Task<List<string>> LoadPaths(BlazeGateContext db, string? serviceName, DateTime startUtc, DateTime endUtc)
            => db.ServiceRequestMetrics
                .Where(x => (serviceName == null || x.ServiceName == serviceName) && x.BucketTime >= startUtc && x.BucketTime < endUtc)
                .Select(x => x.Path).Distinct().OrderBy(x => x).Take(200).ToListAsync();

        /// <summary>统计区间内出现过的网关节点（节点下拉候选，最多 50 个）</summary>
        private static Task<List<string>> LoadNodes(BlazeGateContext db, string? serviceName, DateTime startUtc, DateTime endUtc)
            => db.ServiceRequestMetrics
                .Where(x => (serviceName == null || x.ServiceName == serviceName) && x.BucketTime >= startUtc && x.BucketTime < endUtc)
                .Select(x => x.NodeId).Distinct().OrderBy(x => x).Take(50).ToListAsync();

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
            BlazeGateContext db, string? serviceName, string? nodeId, DateTime startUtc, DateTime endUtc, int bucketMinutes, bool includeClient,
            DateTime nowUtc)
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
                    FirstBucket = g.Min(x => x.BucketTime),
                    LastBucket = g.Max(x => x.BucketTime),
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
                    Le10000 = g.Sum(x => x.Le10000),
                    Le30000 = g.Sum(x => x.Le30000),
                    Le60000 = g.Sum(x => x.Le60000),
                    Gt60000 = g.Sum(x => x.Gt60000)
                })
                .OrderByDescending(x => x.Requests)
                .ToListAsync();

            return [.. rows.Select(x => ToItem(x.ServiceName, x.Destination, Fold([x]),
                BucketSpanSeconds(x.FirstBucket, x.LastBucket, bucketMinutes, nowUtc), includeClient))];
        }

        /// <summary>
        /// 客户端 IP 维度的指标，按请求数取前 50 个（IP 数量不可控，不返回全量）。
        /// 与目标节点维度一样不采集请求路径，因此不受路径筛选影响；网关节点筛选同样生效。
        /// IP 行的桶宽（默认小时）可能比统计区间粗，因此按“与区间有交集”过滤：
        /// 否则实时视图在当前整点刚过时会只剩几分钟的数据。代价是区间比桶窄时（实时 60 分钟）
        /// 计数会包含桶内超出区间的部分，属于近似值，但 IP 页签只用于看排名，不影响结论。
        /// </summary>
        private static async Task<List<MetricItem>> QueryClientIps(
            BlazeGateContext db, string? serviceName, string? nodeId, DateTime startUtc, DateTime endUtc, int bucketMinutes, bool includeClient,
            DateTime nowUtc)
        {
            var rows = await db.ServiceClientIpMetrics
                .Where(x => serviceName == null || x.ServiceName == serviceName)
                .Where(x => EF.Functions.DateDiffMinute(x.BucketTime, startUtc) < x.BucketMinutes && x.BucketTime < endUtc)
                .Where(x => nodeId == null || x.NodeId == nodeId)
                .GroupBy(x => new { x.ServiceName, x.ClientIp })
                .Select(g => new MetricRow
                {
                    ServiceName = g.Key.ServiceName,
                    ClientIp = g.Key.ClientIp,
                    FirstBucket = g.Min(x => x.BucketTime),
                    LastBucket = g.Max(x => x.BucketTime),
                    RowBucketMinutes = g.Max(x => x.BucketMinutes),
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
                    Le10000 = g.Sum(x => x.Le10000),
                    Le30000 = g.Sum(x => x.Le30000),
                    Le60000 = g.Sum(x => x.Le60000),
                    Gt60000 = g.Sum(x => x.Gt60000)
                })
                .OrderByDescending(x => x.Requests)
                .Take(50)
                .ToListAsync();

            // 跨度取查询桶宽与实际落库桶宽的较大值：IP 行默认是小时桶，按 1 分钟算会把 RPS 放大 60 倍
            return [.. rows.Select(x => ToItem(x.ServiceName, x.ClientIp, Fold([x]),
                BucketSpanSeconds(x.FirstBucket, x.LastBucket, Math.Max(bucketMinutes, x.RowBucketMinutes), nowUtc), includeClient))];
        }

        /// <summary>
        /// Anchor 的安全区间。Anchor 由前端传入且未做校验，极端值会在本地时间转 UTC 后
        /// 落到 SQL Server <c>datetime</c> 的下界（1753-01-01）之外，或在 <c>AddMonths(1)</c> 时溢出，
        /// 这里统一收敛到安全区间内（指标数据只保留最近若干天，区间外的查询结果本来就是空）。
        /// </summary>
        private static readonly DateTime MinAnchor = new(1754, 1, 1);

        private static readonly DateTime MaxAnchor = new(9999, 11, 1);

        /// <summary>
        /// 实时：最近 60 分钟按分钟；天：所选日按小时；周：所选周（周一起）按天；月：所选月按天
        /// </summary>
        private static (DateTime Start, DateTime End, int BucketMinutes) ResolveRange(MetricQuery query)
        {
            // 实时维度是滚动窗口，与基准日期无关。结束时间取到下一分钟，保证“当前这一分钟”也在区间内
            if (query.Dimension == MetricDimension.Realtime)
            {
                var now = DateTime.Now;
                var end = new DateTime(now.Year, now.Month, now.Day, now.Hour, now.Minute, 0).AddMinutes(1);
                return (end.AddMinutes(-MetricQuery.RealtimeWindowMinutes), end, 1);
            }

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

        /// <summary>
        /// 平均 RPS 的分母：首个到最后一个有请求的时间桶之间的秒数。
        /// 最后一个桶通常就是“当前正在累计”的桶（如日视图下正在走的这一小时），此时只算到“现在”为止，
        /// 不按整桶宽度计。否则每到整点新开一个桶，分母就凭空多出一整个桶的时长，
        /// 平均 RPS 会在整点突然掉一大截，然后再随着新桶慢慢累积爬回原来的值。
        /// 没有数据时返回 0，由 <see cref="Rate"/> 输出 0，避免除零。
        /// </summary>
        private static double ResolveAverageSeconds(IEnumerable<MetricRow> rows, DateTime startUtc, int bucketMinutes, DateTime nowUtc)
        {
            var first = int.MaxValue;
            var last = int.MinValue;
            foreach (var row in rows)
            {
                if (row.Slot < first) first = row.Slot;
                if (row.Slot > last) last = row.Slot;
            }

            return first > last
                ? 0
                : SpanSeconds(
                    startUtc.AddMinutes((long)first * bucketMinutes),
                    startUtc.AddMinutes((long)last * bucketMinutes),
                    bucketMinutes,
                    nowUtc);
        }

        /// <summary>
        /// 目标节点/客户端 IP 两张表按时间戳分组，没有 Slot，直接用首末桶时间算跨度，
        /// 与 <see cref="ResolveAverageSeconds"/> 的口径保持一致。
        /// </summary>
        private static double BucketSpanSeconds(DateTime firstBucket, DateTime lastBucket, int bucketMinutes, DateTime nowUtc)
            => SpanSeconds(firstBucket, lastBucket, bucketMinutes, nowUtc);

        /// <summary>
        /// 首末桶之间的秒数。末桶若还没走完（<paramref name="nowUtc"/> 落在桶内），右边界取“现在”，
        /// 让分子分母都按“已过去的时间”算，避免整点开新桶时平均值出现阶梯式突变。
        /// </summary>
        private static double SpanSeconds(DateTime firstBucket, DateTime lastBucket, int bucketMinutes, DateTime nowUtc)
        {
            var naturalEnd = lastBucket.AddMinutes(bucketMinutes);
            var end = nowUtc < naturalEnd ? nowUtc : naturalEnd;

            // nowUtc 早于统计起点（跨节点时钟偏差、查询未来区间）时退回整桶口径，保证分母为正
            if (end <= firstBucket) end = naturalEnd;

            return Math.Max(1, (end - firstBucket).TotalSeconds);
        }

        private static double Rate(long requests, double seconds) => seconds <= 0 ? 0 : requests / seconds;

        private static MetricTotal Fold(IEnumerable<MetricRow> rows)
        {
            long requests = 0, clientErrors = 0, serverErrors = 0, totalUs = 0;

            // 桶数量必须按 Bounds 推导：写成固定值会让新增的慢请求桶在汇总时被静默丢掉，
            // 累计计数凑不够目标秩，P95 就会一直退化到溢出桶的下界
            var latency = new long[Bounds.Length + 1];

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
                Rps = Rate(total.Requests, seconds),
                AvgMs = total.AverageMs,
                P95Ms = Percentile(total),
                ErrorRate = total.ErrorRate(includeClient)
            };
        }

        /// <summary>
        /// 由直方图近似计算 P95（毫秒）。桶内按均匀分布线性插值：直接返回桶上界会让结果永远落在
        /// 10/25/50/100… 这些边界值上（最大偏高一个桶宽，如真实 28ms 会显示成 50ms）。
        /// 最后一个桶是 &gt;60000ms 的溢出桶，没有上界，只能给出下界 <c>Bounds[^1]</c>。
        /// </summary>
        private static double Percentile(MetricTotal total)
        {
            if (total.Requests <= 0) return 0;

            // 最近秩法：目标位置为第 0.95N 个样本（累计计数首次达到它的那个桶）
            var target = total.Requests * 0.95;
            long accumulated = 0;
            for (var i = 0; i < total.Latency.Length; i++)
            {
                var count = total.Latency[i];
                accumulated += count;
                if (accumulated < target) continue;

                if (i >= Bounds.Length) return Bounds[^1];

                var lower = i == 0 ? 0d : Bounds[i - 1];
                var upper = Bounds[i];
                if (count <= 0) return upper;

                // 目标样本在本桶内的相对位置（0~1），按均匀分布插值
                var offset = Math.Clamp((target - (accumulated - count)) / count, 0d, 1d);

                return lower + (upper - lower) * offset;
            }

            return Bounds[^1];
        }

        private sealed class MetricRow
        {
            public int Slot { get; set; }
            public DateTime FirstBucket { get; set; }
            public DateTime LastBucket { get; set; }

            /// <summary>该组行实际使用的落库桶宽（IP 维度可能是小时桶）。</summary>
            public int RowBucketMinutes { get; set; }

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
            public long Le10000 { get; set; }
            public long Le30000 { get; set; }
            public long Le60000 { get; set; }
            public long Gt60000 { get; set; }

            public long[] Latency =>
                [Le10, Le25, Le50, Le100, Le200, Le500, Le1000, Le2000, Le5000, Le10000, Le30000, Le60000, Gt60000];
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
