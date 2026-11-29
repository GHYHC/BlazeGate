using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using BlazeGate.Model.EFCore;
using BlazeGate.Model.WebApi.Response;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Yarp.ReverseProxy;
using Yarp.ReverseProxy.Forwarder;
using Yarp.ReverseProxy.Model;

// 服务指标采集链路：
//   请求 → ServiceMetricsMiddleware（计时 + 状态码 + 本次转发到的目标节点 + 客户端 IP）
//        → ServiceMetricsPathResolver（定位服务归属、归一化路径，结果按原始路径缓存；
//          未命中代理集群的请求归属 MetricNames.GatewayService）
//        → ServiceMetricsCollector（按“服务 + 路径 + 分钟”无锁聚合到内存，
//          另外按“服务 + 目标节点 + 分钟”、“服务 + 客户端 IP + 分钟”各聚合一份，落到两张独立的小表）
//        → ServiceMetricsFlushService（定期落库、滚动聚合成小时桶、清理过期数据）
// 指标的查询与展示见 BlazeGate.Services.Implement.ServiceMetricService 与 Dashboard 的“监控统计”页。

namespace BlazeGate.Metrics
{
    /// <summary>
    /// 服务指标采集配置，对应 appsettings.json 的 <c>Metrics</c> 节。
    /// </summary>
    public class ServiceMetricsOptions
    {
        /// <summary>
        /// 是否启用采集。关闭后中间件直接放行，不产生统计开销。
        /// </summary>
        public bool Enabled { get; set; } = true;

        /// <summary>
        /// 网关节点标识。集群部署时用于区分各节点，查询时按此汇总。
        /// 为空时自动使用“机器名:端口”。<b>集群内每个实例必须唯一</b>（同一台机器跑多个实例、
        /// 容器主机名重复等情况请显式配置不同值），否则两个实例会写同一批行而互相覆盖。
        /// </summary>
        public string NodeId { get; set; }

        /// <summary>
        /// 内存指标落库间隔（秒），实际取值限制在 1~300。
        /// 越小数据越实时，但数据库写入越频繁。
        /// </summary>
        public int FlushSeconds { get; set; } = 10;

        /// <summary>
        /// 分钟桶保留天数，超过该天数的分钟数据会滚动聚合为小时桶（<c>BucketMinutes=60</c>）。
        /// 最小按 1 天计算。
        /// </summary>
        public int RawDays { get; set; } = 7;

        /// <summary>
        /// 数据总保留天数，超过该天数的数据（含小时桶）会被清理。
        /// </summary>
        public int KeepDays { get; set; } = 180;

        /// <summary>
        /// 归一化后请求路径的最大长度，超长部分截断，避免异常长 URL 撑大存储。
        /// </summary>
        public int MaxPathLength { get; set; } = 200;

        /// <summary>
        /// 内存中最多缓存的指标桶数量（服务 + 路径 + 分钟），达到上限后新桶直接丢弃。
        /// 这是防止异常流量（如大量随机路径）撑爆内存的兜底保护。
        /// 目标节点维度的桶共用这个上限值但独立计数，两类桶互不挤占额度。
        /// </summary>
        public int MaxBuckets { get; set; } = 5000;

        /// <summary>
        /// 客户端 IP 维度的桶数量上限（服务 + IP + 分钟），独立计数，不与路径 / 目标节点的额度互相挤占。
        /// IP 是唯一不受调用方约束的高基数维度，达到上限后新 IP 不再建桶，
        /// 其请求全部累加到固定的一行（见 <see cref="MetricNames.OtherClientIp"/>），因此请求总量仍然守恒。
        /// 默认 1000，对应每分钟最多 1000 个 IP 行（各服务合计）。
        /// </summary>
        public int MaxClientIps { get; set; } = 1000;

        /// <summary>
        /// 是否采集客户端 IP 维度。IP 属于个人信息，且经反向代理时来源取自可伪造的转发头，
        /// 不需要该维度时置为 false，请求热路径上就完全不再做 IP 转换与累加。
        /// </summary>
        public bool CollectClientIp { get; set; } = true;

        /// <summary>
        /// 是否额外给 ASP.NET Core 原生指标 <c>http.server.request.duration</c> 打上 <c>blazegate.service</c> 标签，
        /// 便于对接 OpenTelemetry / Prometheus。默认关闭，开启后每个被统计的请求会多写一个标签。
        /// </summary>
        public bool EmitNativeMetrics { get; set; }
    }

    /// <summary>
    /// 时延直方图定义：9 个上界（毫秒）+ 1 个溢出桶，共 10 个桶。
    /// 用于在只保存计数的情况下近似还原 P95 等分位数。
    /// </summary>
    internal static class LatencyHistogram
    {
        /// <summary>
        /// 各桶的上界（微秒），升序排列。直接存微秒并用整数比较，
        /// 省掉每个请求都要做的浮点除法与 int→double 转换。
        /// </summary>
        public static readonly long[] BoundsUs =
        [
            10_000, 25_000, 50_000, 100_000, 200_000, 500_000, 1_000_000, 2_000_000, 5_000_000
        ];

        /// <summary>桶数量 = 边界数量 + 1（最后一个是 &gt;5000ms 的溢出桶）。</summary>
        public const int Count = 10;

        /// <summary>
        /// 计算耗时所属的桶下标：返回第一个满足“耗时 &lt;= 上界”的下标，全部超出时返回溢出桶下标。
        /// </summary>
        /// <param name="microseconds">请求耗时（微秒）。</param>
        public static int IndexOf(long microseconds)
        {
            for (var i = 0; i < BoundsUs.Length; i++)
            {
                if (microseconds <= BoundsUs[i]) return i;
            }
            return BoundsUs.Length;
        }
    }

    /// <summary>
    /// 内存聚合的键：同一个服务、同一条归一化路径、同一分钟内共用一个桶。
    /// </summary>
    /// <param name="ServiceName">服务名称（即 YARP 集群 Id 的<strong>小写形式</strong>，如 <c>webapisample</c>）。</param>
    /// <param name="Path">归一化后的请求路径，如 <c>/api/Test/{id}</c>。</param>
    /// <param name="BucketTime">分钟桶的起始时间（UTC，已按分钟对齐）。</param>
    internal readonly record struct MetricKey(string ServiceName, string Path, DateTime BucketTime);

    /// <summary>
    /// 目标节点维度的内存聚合键：同一个服务、同一个下游目标节点、同一分钟内共用一个桶。
    /// 刻意<b>不含请求路径</b>——路径 × 目标节点会让行数按节点数倍增，因此单独聚合到独立的小表。
    /// </summary>
    /// <param name="ServiceName">服务名称（小写）。</param>
    /// <param name="Destination">本次请求最终转发到的目标节点地址（YARP 目标地址，如 <c>http://10.0.0.5:5001</c>）。</param>
    /// <param name="BucketTime">分钟桶的起始时间（UTC，已按分钟对齐）。</param>
    internal readonly record struct DestinationKey(string ServiceName, string Destination, DateTime BucketTime);

    /// <summary>
    /// 客户端 IP 维度的内存聚合键：同一个服务、同一个客户端 IP、同一分钟内共用一个桶。
    /// 同样<b>不含请求路径</b>，否则路径 × IP 的行数完全不可控。
    /// </summary>
    /// <param name="ServiceName">服务名称（小写）。</param>
    /// <param name="ClientIp">客户端 IP；超出上限的请求归入 <see cref="MetricNames.OtherClientIp"/>。</param>
    /// <param name="BucketTime">分钟桶的起始时间（UTC，已按分钟对齐）。</param>
    internal readonly record struct ClientIpKey(string ServiceName, string ClientIp, DateTime BucketTime);

    /// <summary>
    /// 单个指标桶的累计值。请求线程只调用 <see cref="Add"/> 做原子累加，落库线程读取换出后的快照。
    /// 服务名由 <see cref="MetricKey.ServiceName"/> 携带，这里不再重复保存。
    /// </summary>
    internal sealed class MetricValue
    {
        /// <summary>请求总数。</summary>
        public long Requests;

        /// <summary>4xx 响应数量。</summary>
        public long ClientErrors;

        /// <summary>5xx 响应数量。</summary>
        public long ServerErrors;

        /// <summary>耗时累加值（微秒），用于计算平均时延。</summary>
        public long TotalUs;

        /// <summary>最大耗时（微秒）。</summary>
        public long MaxUs;

        /// <summary>时延直方图各桶的计数，下标含义见 <see cref="LatencyHistogram"/>。</summary>
        public readonly long[] Latency = new long[LatencyHistogram.Count];

        /// <summary>
        /// 累加一次请求。全部使用 <see cref="Interlocked"/> 无锁操作，可被多个请求线程并发调用。
        /// </summary>
        /// <param name="statusCode">响应状态码，用于区分 4xx / 5xx。</param>
        /// <param name="elapsedUs">请求耗时（微秒）。</param>
        public void Add(int statusCode, long elapsedUs)
        {
            Interlocked.Increment(ref Requests);

            if (statusCode >= 500) Interlocked.Increment(ref ServerErrors);
            else if (statusCode >= 400) Interlocked.Increment(ref ClientErrors);

            Interlocked.Add(ref TotalUs, elapsedUs);
            Interlocked.Increment(ref Latency[LatencyHistogram.IndexOf(elapsedUs)]);

            UpdateMax(elapsedUs);
        }

        /// <summary>
        /// 用 CAS 循环更新最大值：只有更大的值才写入，冲突时重试。
        /// </summary>
        private void UpdateMax(long elapsedUs)
        {
            long current;
            while (elapsedUs > (current = Interlocked.Read(ref MaxUs)) &&
                   Interlocked.CompareExchange(ref MaxUs, elapsedUs, current) != current)
            {
            }
        }
    }

    /// <summary>
    /// 服务指标内存聚合器：请求线程写入（<see cref="Record"/>），后台服务定期换出落库（<see cref="Drain"/>）。
    /// 采集不加锁，落库也不阻塞新的请求写入。
    /// </summary>
    internal sealed class ServiceMetricsCollector
    {
        /// <summary>
        /// 当前正在累加的指标桶。落库时用 <see cref="Interlocked.Exchange{T}(ref T, T)"/> 整体换出得到快照，
        /// 因此不需要读写锁。
        /// </summary>
        private ConcurrentDictionary<MetricKey, MetricValue> buffer = new();

        /// <summary>
        /// 目标节点维度的指标桶。用独立字典和独立计数：目标节点基数由配置决定（远小于路径），
        /// 让它和路径桶互不计入对方的 <see cref="maxBuckets"/> 额度。
        /// </summary>
        private ConcurrentDictionary<DestinationKey, MetricValue> destinationBuffer = new();

        /// <summary>
        /// 客户端 IP 维度的指标桶。同样用独立字典和独立计数：IP 数量不可控（扫描、爬虫会持续造新 IP），
        /// 必须和自己的 <see cref="maxClientIps"/> 上限隔离，不能把路径 / 目标节点的额度吃掉。
        /// </summary>
        private ConcurrentDictionary<ClientIpKey, MetricValue> ipBuffer = new();

        /// <summary>
        /// 当前缓冲里的桶数量。必须自己计数，不能用 <c>buffer.Count</c>：
        /// <see cref="ConcurrentDictionary{TKey, TValue}.Count"/> 需要获取全部桶锁并遍历，实测 5000 个条目约 12μs，
        /// 放在请求热路径上会造成明显的尾延迟。并发下计数可能略有偏差，但这里只用作保护阈值。
        /// </summary>
        private int bucketCount;

        /// <summary>目标节点缓冲的桶数量，作用同 <see cref="bucketCount"/>。</summary>
        private int destinationBucketCount;

        /// <summary>客户端 IP 缓冲的桶数量，作用同 <see cref="bucketCount"/>。</summary>
        private int ipBucketCount;

        /// <summary>因桶数量达到上限而被丢弃的请求数，用于告警（正常流量下应长期为 0）。</summary>
        private int droppedRequests;

        private readonly bool enabled;
        private readonly bool emitNativeMetrics;
        private readonly bool collectClientIp;
        private readonly int maxBuckets;
        private readonly int maxClientIps;

        public ServiceMetricsCollector(IOptions<ServiceMetricsOptions> options)
        {
            var value = options.Value;
            enabled = value.Enabled;
            emitNativeMetrics = value.EmitNativeMetrics;
            collectClientIp = value.CollectClientIp;
            maxBuckets = value.MaxBuckets;
            maxClientIps = Math.Max(1, value.MaxClientIps);
        }

        /// <summary>是否启用采集。关闭后中间件直接放行。</summary>
        public bool Enabled => enabled;

        /// <summary>是否需要给 ASP.NET Core 原生指标打服务标签。</summary>
        public bool EmitNativeMetrics => emitNativeMetrics;

        /// <summary>是否采集客户端 IP 维度。关闭后中间件直接跳过 IP 解析与统计。</summary>
        public bool CollectClientIp => collectClientIp;

        /// <summary>时间桶上限，仅用于告警日志。</summary>
        public int MaxBuckets => maxBuckets;

        /// <summary>取走并清零累计的丢弃请求数。</summary>
        public int TakeDroppedRequests() => Interlocked.Exchange(ref droppedRequests, 0);

        /// <summary>
        /// 记录一次代理请求。
        /// </summary>
        /// <param name="serviceName">服务名称（YARP 集群 Id 的小写形式，由路径解析器统一归一化）。</param>
        /// <param name="path">归一化后的请求路径。</param>
        /// <param name="destination">本次转发到的目标节点地址；未经过反向代理（网关自身接口、404、无可用目标）时为 <c>null</c>。</param>
        /// <param name="clientIp">客户端 IP；不采集该维度时为 <c>null</c>。</param>
        /// <param name="statusCode">响应状态码。</param>
        /// <param name="elapsedUs">请求耗时（微秒）。</param>
        public void Record(string serviceName, string path, string? destination, string? clientIp, int statusCode, long elapsedUs)
        {
            var now = DateTime.UtcNow;
            var bucketTime = now.AddTicks(-(now.Ticks % TimeSpan.TicksPerMinute));

            Accumulate(buffer, ref bucketCount, new MetricKey(serviceName, path, bucketTime), statusCode, elapsedUs);

            // 没有经过反向代理的请求不产生目标节点数据（正常流量下只占极小比例）
            if (destination is not null)
            {
                // 与实体列宽保持一致；只有异常配置才会超长，先把键截短以避免落库时整批失败
                if (destination.Length > 256) destination = destination[..256];

                Accumulate(destinationBuffer, ref destinationBucketCount, new DestinationKey(serviceName, destination, bucketTime), statusCode, elapsedUs);
            }

            if (clientIp is not null) AccumulateClientIp(serviceName, clientIp, bucketTime, statusCode, elapsedUs);
        }

        /// <summary>
        /// 累加客户端 IP 维度。IP 是唯一不受控的高基数维度，因此单独限流行数：
        /// 已达 <see cref="maxClientIps"/> 上限后新出现的 IP 不再建桶，统一并入
        /// <see cref="MetricNames.OtherClientIp"/> 一行，保证总量守恒（不静默丢请求）。
        /// </summary>
        private void AccumulateClientIp(string serviceName, string clientIp, DateTime bucketTime, int statusCode, long elapsedUs)
        {
            var key = new ClientIpKey(serviceName, clientIp, bucketTime);
            if (ipBuffer.TryGetValue(key, out var value))
            {
                value.Add(statusCode, elapsedUs);
                return;
            }

            if (Volatile.Read(ref ipBucketCount) >= maxClientIps)
            {
                // “其他”行不计入上限：每个服务每分钟最多多 1 行，量级由服务数决定，可以忽略
                ipBuffer.GetOrAdd(key with { ClientIp = MetricNames.OtherClientIp }, static _ => new MetricValue())
                    .Add(statusCode, elapsedUs);
                return;
            }

            var created = new MetricValue();
            value = ipBuffer.GetOrAdd(key, created);
            if (ReferenceEquals(value, created)) Interlocked.Increment(ref ipBucketCount);
            value.Add(statusCode, elapsedUs);
        }

        /// <summary>
        /// 往指定字典累加一次请求，路径与目标节点两个维度共用同样的上限保护逻辑。
        /// </summary>
        private void Accumulate<TKey>(ConcurrentDictionary<TKey, MetricValue> dictionary, ref int count, TKey key, int statusCode, long elapsedUs)
            where TKey : notnull
        {
            if (!dictionary.TryGetValue(key, out var value))
            {
                // 超出上限说明出现了异常数量的时间桶（如大量随机路径），直接丢弃新桶以保护内存，
                // 丢弃量由 TakeDroppedRequests 带出并告警，避免静默失真
                if (Volatile.Read(ref count) >= maxBuckets)
                {
                    Interlocked.Increment(ref droppedRequests);
                    return;
                }

                var created = new MetricValue();
                value = dictionary.GetOrAdd(key, created);

                // 只有真正写入的一方才计数，避免并发创建同一个桶时重复累加
                if (ReferenceEquals(value, created)) Interlocked.Increment(ref count);
            }

            value.Add(statusCode, elapsedUs);
        }

        /// <summary>
        /// 原子换出当前缓冲并返回快照。换出后新的请求会写入新的字典。
        /// </summary>
        public (List<KeyValuePair<MetricKey, MetricValue>> Buckets, List<KeyValuePair<DestinationKey, MetricValue>> Destinations, List<KeyValuePair<ClientIpKey, MetricValue>> ClientIps) Drain()
        {
            var buckets = Drain(ref buffer, ref bucketCount);
            var destinations = Drain(ref destinationBuffer, ref destinationBucketCount);
            var clientIps = Drain(ref ipBuffer, ref ipBucketCount);
            return (buckets, destinations, clientIps);
        }

        /// <summary>
        /// 换出指定缓冲。<paramref name="dictionary"/> 必须按引用传入：按值传入时
        /// <see cref="Interlocked.Exchange{T}(ref T, T)"/> 只会替换形参副本，字段仍指向旧字典，
        /// 导致每次落库都把同一批累计值重复写进数据库，且缓冲永不释放。
        /// </summary>
        private static List<KeyValuePair<TKey, MetricValue>> Drain<TKey>(ref ConcurrentDictionary<TKey, MetricValue> dictionary, ref int count)
            where TKey : notnull
        {
            var snapshot = Interlocked.Exchange(ref dictionary, new ConcurrentDictionary<TKey, MetricValue>());
            Volatile.Write(ref count, 0);
            return [.. snapshot];
        }
    }

    /// <summary>
    /// 请求路径解析器：根据请求路径确定服务归属，并把路径归一化（如 <c>/api/Test/12345</c> → <c>/api/Test/{id}</c>）。
    /// 解析结果按“原始请求路径”缓存，命中缓存后只有一次字典查找 + 一次集群校验且不产生内存分配，
    /// 保证网关高并发下热路径开销足够低。
    /// 命中代理集群的路径归属该服务；其余请求（网关自身接口、健康检查、404 等）统一归属
    /// <see cref="MetricNames.GatewayService"/>，这样网关自身的请求量、时延、错误率同样可查。
    /// </summary>
    internal sealed class ServiceMetricsPathResolver(IOptions<ServiceMetricsOptions> options)
    {
        /// <summary>原始请求路径 → 解析结果（代理路径与网关自身路径都缓存）。</summary>
        private readonly ConcurrentDictionary<string, MetricPathInfo> cache = new();

        /// <summary>
        /// 缓存条目数量。缓存可能长到上万条，而 <c>cache.Count</c> 需要获取全部桶锁（上万条目时是数十微秒级），
        /// 所以在写入侧自己计数。
        /// </summary>
        private int cacheCount;

        /// <summary>
        /// 解析请求路径，返回服务归属与归一化路径。
        /// </summary>
        /// <param name="rawPath">原始请求路径，如 <c>/WebApiSample/api/Test/12345</c>。</param>
        /// <param name="proxyState">YARP 集群状态，用于校验服务是否仍然存在。</param>
        public MetricPathInfo Resolve(string rawPath, IProxyStateLookup proxyState)
        {
            // 1. 先查缓存。代理路径要校验集群仍然存在（服务可能已被删除或改名），
            //    网关自身路径的缓存不会失效，无需校验。
            //    缓存的 ServiceName 已转小写，YARP 的集群查找本身不区分大小写，可直接用于校验
            if (cache.TryGetValue(rawPath, out var info) &&
                (info.ServiceName == MetricNames.GatewayService || proxyState.TryGetCluster(info.ServiceName, out _)))
            {
                return info;
            }

            // 2. 取路径第一段作为服务名，路由模板统一为 /{ServiceName}/{**restOfPath}
            var end = rawPath.IndexOf('/', 1);
            var serviceName = end < 0 ? rawPath[1..] : rawPath[1..end];

            info = serviceName.Length > 0 && proxyState.TryGetCluster(serviceName, out var cluster)
                // 3. 命中代理集群：集群 Id 就是服务名，无需再读元数据。
                //    服务名统一转小写，URL 的路径段大小写不敏感（/WebApiSample 与 /webapisample 命中同一个集群），
                //    不归一化会把同一个服务拆成多条指标；路径只取服务名之后的部分
                ? new MetricPathInfo(cluster.Model.Config.ClusterId.ToLowerInvariant(), Normalize(end < 0 ? "/" : rawPath[end..]))
                // 4. 未命中集群：网关自身接口（/api/... 管理接口、健康检查等）或直接返回 404 的路径，
                //    统一记到 api 服务下，路径保留完整请求路径
                : new MetricPathInfo(MetricNames.GatewayService, Normalize(rawPath));

            // 5. 缓存过大时整体清空，避免无界增长
            if (Volatile.Read(ref cacheCount) > 10000)
            {
                cache.Clear();
                Interlocked.Exchange(ref cacheCount, 0);
            }

            cache[rawPath] = info;
            Interlocked.Increment(ref cacheCount);
            return info;
        }

        /// <summary>
        /// 逐段归一化路径：把数字、GUID、长十六进制串替换为占位符，避免高基数路径产生海量指标行，
        /// 最后按 <see cref="ServiceMetricsOptions.MaxPathLength"/> 截断。
        /// </summary>
        private string Normalize(string path)
        {
            var builder = new StringBuilder();
            foreach (var segment in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
            {
                builder.Append('/').Append(Simplify(segment));
            }

            var value = builder.Length == 0 ? "/" : builder.ToString();
            var maxLength = options.Value.MaxPathLength;
            return value.Length > maxLength ? value[..maxLength] : value;
        }

        /// <summary>
        /// 把单段路径里的“易变值”替换为占位符：12 位以内纯数字 → <c>{id}</c>，GUID → <c>{guid}</c>，
        /// 24 位以上十六进制串（哈希、TraceId 等）→ <c>{hash}</c>，其余原样保留。
        /// </summary>
        private static string Simplify(string segment)
        {
            if (segment.Length <= 12 && segment.All(char.IsAsciiDigit)) return "{id}";
            if (Guid.TryParse(segment, out _)) return "{guid}";
            if (segment.Length >= 24 && segment.All(Uri.IsHexDigit)) return "{hash}";
            return segment;
        }
    }

    /// <summary>
    /// 路径解析结果。
    /// </summary>
    /// <param name="ServiceName">
    /// 服务名称：命中代理集群时为集群 Id 的小写形式，同时用于校验集群是否仍然存在；
    /// 网关自身接口为 <see cref="MetricNames.GatewayService"/>。
    /// </param>
    /// <param name="Path">归一化后的请求路径。</param>
    internal readonly record struct MetricPathInfo(string ServiceName, string Path);

    /// <summary>
    /// 按服务维度采集请求速率、响应时延与错误率。命中代理集群的请求按服务统计，
    /// 网关自身接口（未命中任何集群）统一记为 <see cref="MetricNames.GatewayService"/>。
    /// </summary>
    internal sealed class ServiceMetricsMiddleware(
        RequestDelegate next,
        ServiceMetricsCollector collector,
        ServiceMetricsPathResolver resolver,
        IProxyStateLookup proxyState,
        ILogger<ServiceMetricsMiddleware> logger)
    {
        /// <summary>
        /// 记录一次代理请求的耗时与状态码，然后交给后续管道处理。
        /// </summary>
        public async Task InvokeAsync(HttpContext context)
        {
            // 采集已关闭：直接放行，不产生任何统计开销
            if (!collector.Enabled)
            {
                await next(context);
                return;
            }

            var rawPath = context.Request.Path.Value ?? "/";
            var info = resolver.Resolve(rawPath, proxyState);

            // 可选：把服务名补到原生 http.server.request.duration 的标签上，供 OpenTelemetry / Prometheus 使用
            if (collector.EmitNativeMetrics)
            {
                context.Features.Get<IHttpMetricsTagsFeature>()?.Tags.Add(new("blazegate.service", info.ServiceName));
            }

            var start = Stopwatch.GetTimestamp();

            // 默认按 5xx 计：下游抛异常导致响应中断时，这个请求也应体现为服务端错误
            var statusCode = StatusCodes.Status500InternalServerError;
            try
            {
                await next(context);
                statusCode = context.Response.StatusCode;
            }
            finally
            {
                // 采集失败不能影响正常响应，因此只记调试日志
                try
                {
                    // YARP 把转发异常吞成 feature，上游响应码可能仍是 200（响应未开始写），
                    // 不补判的话下游宕机/连接中断会被算成成功请求。客户端主动断开不算服务端错误。
                    if (statusCode < 400 && context.Features.Get<IForwarderErrorFeature>()?.Error is { } forwarderError
                        && forwarderError != ForwarderError.None && !IsClientAbort(forwarderError))
                    {
                        statusCode = StatusCodes.Status502BadGateway;
                    }

                    // YARP 在负载均衡阶段已把最终选中的目标节点写进 feature，请求结束后仍可读取。
                    // 网关自身接口、404、无可用目标等未经反向代理的请求取到 null，不产生目标节点数据。
                    var destination = context.Features.Get<IReverseProxyFeature>()?.ProxiedDestination?.Model?.Config?.Address;

                    // 先算耗时再算 IP：IP 转换的分配不计入接口时延
                    var elapsedUs = (long)Stopwatch.GetElapsedTime(start).TotalMicroseconds;
                    var clientIp = collector.CollectClientIp ? ResolveClientIp(context) : null;

                    collector.Record(info.ServiceName, info.Path, destination, clientIp, statusCode, elapsedUs);
                }
                catch (Exception ex)
                {
                    logger.LogDebug(ex, "记录服务请求指标失败");
                }
            }
        }

        /// <summary>
        /// 是否为客户端主动断开导致的转发中断（不计入服务端错误）。
        /// </summary>
        private static bool IsClientAbort(ForwarderError error) => error
            is ForwarderError.RequestBodyClient
            or ForwarderError.ResponseBodyClient
            or ForwarderError.UpgradeRequestClient
            or ForwarderError.UpgradeResponseClient;

        /// <summary>
        /// 取客户端 IP 作为统计维度。<b>必须在本中间件之后执行过 <c>UseForwardedHeaders</c></b>，
        /// 否则取到的是反向代理的地址。IPv4 映射到 IPv6 的地址会还原为 IPv4，
        /// 避免 <c>::ffff:10.0.0.1</c> 与 <c>10.0.0.1</c> 被当成两个 IP。
        /// </summary>
        private static string? ResolveClientIp(HttpContext context)
        {
            var address = context.Connection.RemoteIpAddress;
            if (address is null) return null;

            if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();

            var text = address.ToString();
            return text.Length > 64 ? text[..64] : text;
        }
    }

    /// <summary>
    /// 后台服务：定期把内存指标落库，并每小时滚动聚合、清理过期数据。
    /// 集群部署时每个节点只读写自己 <c>NodeId</c> 的行（互不阻塞、无写冲突），查询端再按服务汇总；
    /// 集群级的小时聚合与过期清理由数据库应用锁串行化，避免多节点重复累计。
    /// </summary>
    internal sealed class ServiceMetricsFlushService(
        ServiceMetricsCollector collector,
        IServiceScopeFactory scopeFactory,
        IOptions<ServiceMetricsOptions> options,
        IConfiguration configuration,
        ILogger<ServiceMetricsFlushService> logger)
        : Microsoft.Extensions.Hosting.BackgroundService
    {
        /// <summary>滚动聚合时需要累加的指标列，两张指标表共用（列名与顺序一致）。</summary>
        private static readonly string[] SumColumns =
        [
            "RequestCount", "ClientErrorCount", "ServerErrorCount", "TotalDurationUs",
            "Le10", "Le25", "Le50", "Le100", "Le200", "Le500", "Le1000", "Le2000", "Le5000", "Gt5000"
        ];

        private static readonly string RollupSql = BuildRollupSql("ServiceRequestMetric", "ServiceName", "[Path]", "NodeId");

        private static readonly string DestinationRollupSql = BuildRollupSql("ServiceDestinationMetric", "ServiceName", "[Destination]", "NodeId");

        private static readonly string ClientIpRollupSql = BuildRollupSql("ServiceClientIpMetric", "ServiceName", "[ClientIp]", "NodeId");

        /// <summary>当前节点的标识，落库时写入 <c>NodeId</c>，集群内用于区分各节点。</summary>
        private readonly string nodeId = ResolveNodeId(options, configuration);

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            // 落库间隔限制在 1~300 秒，避免配置错误导致空转或写入过频
            var interval = TimeSpan.FromSeconds(Math.Clamp(options.Value.FlushSeconds, 1, 300));
            logger.LogInformation("服务指标采集节点标识：{NodeId}", nodeId);

            using var timer = new PeriodicTimer(interval);
            var lastMaintenance = DateTime.UtcNow;
            try
            {
                while (await timer.WaitForNextTickAsync(stoppingToken))
                {
                    await FlushAsync(stoppingToken);

                    // 滚动聚合 + 过期清理是多条 SQL，开销较大，每小时执行一次即可
                    if (DateTime.UtcNow - lastMaintenance >= TimeSpan.FromHours(1))
                    {
                        lastMaintenance = DateTime.UtcNow;
                        await MaintainAsync(stoppingToken);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // 正常停机
            }
        }

        /// <summary>
        /// 停机前把内存里剩余的指标再落一次库，尽量少丢数据。
        /// </summary>
        public override async Task StopAsync(CancellationToken cancellationToken)
        {
            await base.StopAsync(cancellationToken);
            await FlushAsync(CancellationToken.None);
        }

        /// <summary>
        /// 解析节点标识：优先取配置的 <see cref="ServiceMetricsOptions.NodeId"/>，
        /// 否则退化为“机器名:端口”（端口取自 <c>urls</c> / <c>ASPNETCORE_URLS</c>）。
        /// </summary>
        private static string ResolveNodeId(IOptions<ServiceMetricsOptions> options, IConfiguration configuration)
        {
            if (!string.IsNullOrWhiteSpace(options.Value.NodeId)) return options.Value.NodeId;

            var urls = configuration["urls"] ?? configuration["ASPNETCORE_URLS"];
            var port = urls?.Split(';', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Split(':').LastOrDefault();
            return int.TryParse(port, out _) ? $"{Environment.MachineName}:{port}" : Environment.MachineName;
        }

        /// <summary>
        /// 把内存缓冲批量写入数据库。同一分钟内多次落库会累加到已存在的行上，不会产生重复数据。
        /// 路径、目标节点、客户端 IP 三个维度写三张表，但在同一事务里提交，不会出现只落一半的情况。
        /// </summary>
        private async Task FlushAsync(CancellationToken cancellationToken)
        {
            var (buckets, destinations, clientIps) = collector.Drain();

            var dropped = collector.TakeDroppedRequests();
            if (dropped > 0)
            {
                logger.LogWarning("服务指标时间桶已达上限 {MaxBuckets}，{Dropped} 次请求未计入统计", collector.MaxBuckets, dropped);
            }

            if (buckets.Count == 0 && destinations.Count == 0 && clientIps.Count == 0) return;

            try
            {
                using var scope = scopeFactory.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<BlazeGateContext>();

                if (buckets.Count > 0) await MergeBucketsAsync(db, buckets, cancellationToken);
                if (destinations.Count > 0) await MergeDestinationsAsync(db, destinations, cancellationToken);
                if (clientIps.Count > 0) await MergeClientIpsAsync(db, clientIps, cancellationToken);

                await db.SaveChangesAsync(cancellationToken);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "服务指标落库失败，{Count} 个时间桶已丢弃", buckets.Count + destinations.Count + clientIps.Count);
            }
        }

        /// <summary>把路径维度的桶写进 <see cref="ServiceRequestMetric"/>：没有的桶新建行，已有的行累加。</summary>
        private async Task MergeBucketsAsync(BlazeGateContext db, List<KeyValuePair<MetricKey, MetricValue>> batch, CancellationToken cancellationToken)
        {
            var minTime = batch.Min(x => x.Key.BucketTime);
            var maxTime = batch.Max(x => x.Key.BucketTime);

            var existing = await LoadExistingAsync(
                db.ServiceRequestMetrics.Where(x => x.NodeId == nodeId && x.BucketMinutes == 1 && x.BucketTime >= minTime && x.BucketTime <= maxTime),
                x => new MetricKey(x.ServiceName, x.Path, x.BucketTime),
                cancellationToken);

            foreach (var (key, value) in batch)
            {
                if (!existing.TryGetValue(key, out var row))
                {
                    row = new ServiceRequestMetric
                    {
                        ServiceName = key.ServiceName,
                        Path = key.Path,
                        NodeId = nodeId,
                        BucketTime = key.BucketTime,
                        BucketMinutes = 1
                    };
                    db.Add(row);
                    existing[key] = row;
                }

                Merge(row, value);
            }
        }

        /// <summary>把目标节点维度的桶写进 <see cref="ServiceDestinationMetric"/>，逻辑同路径维度。</summary>
        private async Task MergeDestinationsAsync(BlazeGateContext db, List<KeyValuePair<DestinationKey, MetricValue>> batch, CancellationToken cancellationToken)
        {
            var minTime = batch.Min(x => x.Key.BucketTime);
            var maxTime = batch.Max(x => x.Key.BucketTime);

            var existing = await LoadExistingAsync(
                db.ServiceDestinationMetrics.Where(x => x.NodeId == nodeId && x.BucketMinutes == 1 && x.BucketTime >= minTime && x.BucketTime <= maxTime),
                x => new DestinationKey(x.ServiceName, x.Destination, x.BucketTime),
                cancellationToken);

            foreach (var (key, value) in batch)
            {
                if (!existing.TryGetValue(key, out var row))
                {
                    row = new ServiceDestinationMetric
                    {
                        ServiceName = key.ServiceName,
                        Destination = key.Destination,
                        NodeId = nodeId,
                        BucketTime = key.BucketTime,
                        BucketMinutes = 1
                    };
                    db.Add(row);
                    existing[key] = row;
                }

                Merge(row, value);
            }
        }

        /// <summary>把客户端 IP 维度的桶写进 <see cref="ServiceClientIpMetric"/>，逻辑同目标节点维度。</summary>
        private async Task MergeClientIpsAsync(BlazeGateContext db, List<KeyValuePair<ClientIpKey, MetricValue>> batch, CancellationToken cancellationToken)
        {
            var minTime = batch.Min(x => x.Key.BucketTime);
            var maxTime = batch.Max(x => x.Key.BucketTime);

            var existing = await LoadExistingAsync(
                db.ServiceClientIpMetrics.Where(x => x.NodeId == nodeId && x.BucketMinutes == 1 && x.BucketTime >= minTime && x.BucketTime <= maxTime),
                x => new ClientIpKey(x.ServiceName, x.ClientIp, x.BucketTime),
                cancellationToken);

            foreach (var (key, value) in batch)
            {
                if (!existing.TryGetValue(key, out var row))
                {
                    row = new ServiceClientIpMetric
                    {
                        ServiceName = key.ServiceName,
                        ClientIp = key.ClientIp,
                        NodeId = nodeId,
                        BucketTime = key.BucketTime,
                        BucketMinutes = 1
                    };
                    db.Add(row);
                    existing[key] = row;
                }

                Merge(row, value);
            }
        }

        /// <summary>
        /// 取回本批涉及的时间窗内的已有行（通常只有当前分钟和上一分钟）。
        /// 用窄时间窗而不是 IN 列表，避开了 SQL Server 单条语句 2100 个参数的上限。
        /// </summary>
        private static async Task<Dictionary<TKey, TEntity>> LoadExistingAsync<TKey, TEntity>(
            IQueryable<TEntity> query, Func<TEntity, TKey> keyOf, CancellationToken cancellationToken)
            where TKey : notnull
        {
            var rows = await query.ToListAsync(cancellationToken);

            var existing = new Dictionary<TKey, TEntity>(rows.Count);
            foreach (var row in rows) existing.TryAdd(keyOf(row), row);
            return existing;
        }

        /// <summary>把内存累计值合并进数据库行，两张指标表共用。</summary>
        private static void Merge(IServiceMetricAggregate row, MetricValue value)
        {
            row.RequestCount += value.Requests;
            row.ClientErrorCount += value.ClientErrors;
            row.ServerErrorCount += value.ServerErrors;
            row.TotalDurationUs += value.TotalUs;
            row.MaxDurationUs = Math.Max(row.MaxDurationUs, value.MaxUs);

            // 10 个直方图桶，下标顺序与 LatencyHistogram.BoundsUs 一致
            row.Le10 += value.Latency[0];
            row.Le25 += value.Latency[1];
            row.Le50 += value.Latency[2];
            row.Le100 += value.Latency[3];
            row.Le200 += value.Latency[4];
            row.Le500 += value.Latency[5];
            row.Le1000 += value.Latency[6];
            row.Le2000 += value.Latency[7];
            row.Le5000 += value.Latency[8];
            row.Gt5000 += value.Latency[9];
        }

        /// <summary>
        /// 维护任务：先把超过 <see cref="ServiceMetricsOptions.RawDays"/> 的分钟桶滚动聚合为小时桶，
        /// 再删除超过保留天数的数据。三张指标表用同一套规则。
        /// </summary>
        private async Task MaintainAsync(CancellationToken cancellationToken)
        {
            try
            {
                using var scope = scopeFactory.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<BlazeGateContext>();

                // 分钟桶最少保留 1 天，避免当天数据就被聚合掉
                var rawCutoff = DateTime.UtcNow.AddDays(-Math.Max(1, options.Value.RawDays));
                await db.Database.ExecuteSqlRawAsync(RollupSql, rawCutoff);
                await db.Database.ExecuteSqlRawAsync(DestinationRollupSql, rawCutoff);
                await db.Database.ExecuteSqlRawAsync(ClientIpRollupSql, rawCutoff);

                // 取两者较大值，防止配置矛盾时删掉还没聚合的数据
                var keepCutoff = DateTime.UtcNow.AddDays(-Math.Max(options.Value.RawDays, options.Value.KeepDays));
                var deleted = await db.ServiceRequestMetrics.Where(x => x.BucketTime < keepCutoff).ExecuteDeleteAsync(cancellationToken);
                deleted += await db.ServiceDestinationMetrics.Where(x => x.BucketTime < keepCutoff).ExecuteDeleteAsync(cancellationToken);
                deleted += await db.ServiceClientIpMetrics.Where(x => x.BucketTime < keepCutoff).ExecuteDeleteAsync(cancellationToken);
                if (deleted > 0) logger.LogInformation("清理过期服务指标 {Count} 行", deleted);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "服务指标滚动聚合失败");
            }
        }

        /// <summary>
        /// 生成“分钟桶 → 小时桶”的滚动聚合 SQL，参数 <c>{0}</c> 为分钟桶的截止时间。
        /// 整体在一个事务内完成，分五步：
        /// 0. 先取集群级排他锁，同一时刻只允许一个节点执行（见下方注释）；
        /// 1. 把待聚合的分钟行按“维度 + 整点”汇总到临时表；
        /// 2. 已存在的小时桶直接累加；
        /// 3. 不存在的小时桶插入新行；
        /// 4. 删除已聚合的分钟行。
        /// 因为“加锁 + 累加 + 删除”在同一事务内完成，所以多节点/多次执行都不会重复累计，总量守恒。
        /// </summary>
        /// <param name="table">指标表名。</param>
        /// <param name="dimensions">不参与求和的维度列（除 BucketTime / BucketMinutes 外），即表的主键维度。</param>
        private static string BuildRollupSql(string table, params string[] dimensions)
        {
            var sums = string.Join(",", SumColumns.Select(c => $"SUM({c}) AS {c}"));
            var adds = string.Join(",", SumColumns.Select(c => $"t.{c}=t.{c}+s.{c}"));
            var columns = string.Join(",", SumColumns);
            var values = string.Join(",", SumColumns.Select(c => $"s.{c}"));
            var dims = string.Join(",", dimensions);
            var dimValues = string.Join(",", dimensions.Select(d => $"s.{d}"));

            // 时间截断到整点：先算与基准时间相差几个整点，再加回去
            const string hour = "DATEADD(HOUR,DATEDIFF(HOUR,CAST('2000-01-01' AS datetime2),BucketTime),CAST('2000-01-01' AS datetime2))";

            // 小时桶的匹配条件：同一维度组合 + 同一整点 + BucketMinutes=60
            var match = string.Join(" AND ", dimensions.Select(d => $"t.{d}=s.{d}")) + " AND t.BucketTime=s.H AND t.BucketMinutes=60";

            return $@"
SET NOCOUNT ON;
BEGIN TRAN;

-- 集群里每个节点都会执行本聚合，必须串行化：若两个节点同时把同一批分钟行读进临时表，
-- 累加会执行两次（小时桶数据翻倍）。用数据库级应用锁，取不到锁（返回负数）就跳过本次，下一轮再聚合。
DECLARE @lockResult int;
EXEC @lockResult = sp_getapplock @Resource='BlazeGate:ServiceMetricsRollup', @LockMode='Exclusive', @LockOwner='Transaction', @LockTimeout=0;
IF @lockResult >= 0
BEGIN
    SELECT {dims}, {hour} AS H, {sums}, MAX(MaxDurationUs) AS MaxDurationUs
    INTO #r FROM {table} WHERE BucketMinutes=1 AND BucketTime<{{0}}
    GROUP BY {dims}, {hour};

    UPDATE t SET {adds}, t.MaxDurationUs=CASE WHEN s.MaxDurationUs>t.MaxDurationUs THEN s.MaxDurationUs ELSE t.MaxDurationUs END
    FROM {table} t INNER JOIN #r s ON {match};

    INSERT INTO {table} ({dims},BucketTime,BucketMinutes,{columns},MaxDurationUs)
    SELECT {dimValues},s.H,60,{values},s.MaxDurationUs FROM #r s
    WHERE NOT EXISTS (SELECT 1 FROM {table} t WHERE {match});

    DELETE FROM {table} WHERE BucketMinutes=1 AND BucketTime<{{0}};
    DROP TABLE #r;
END

COMMIT;";
        }
    }

    /// <summary>
    /// 服务指标采集的服务注册与中间件启用入口。
    /// </summary>
    public static class ServiceMetricsExtensions
    {
        /// <summary>
        /// 注册配置、内存聚合器、路径解析器与落库后台服务。
        /// </summary>
        public static IServiceCollection AddServiceMetrics(this IServiceCollection services, IConfiguration configuration)
        {
            services.Configure<ServiceMetricsOptions>(configuration.GetSection("Metrics"));
            services.AddSingleton<ServiceMetricsCollector>();
            services.AddSingleton<ServiceMetricsPathResolver>();
            services.AddHostedService<ServiceMetricsFlushService>();
            return services;
        }

        /// <summary>
        /// 启用采集中间件，建议放在请求管道靠前的位置（路由之前），以便覆盖全部代理请求。
        /// </summary>
        public static IApplicationBuilder UseServiceMetrics(this IApplicationBuilder app)
        {
            return app.UseMiddleware<ServiceMetricsMiddleware>();
        }
    }
}
