using System.Collections.Concurrent;
using System.Text;
using BlazeGate.Common.Autofac;
using Yarp.ReverseProxy;
using Yarp.ReverseProxy.Model;

namespace BlazeGate.Routing
{
    /// <summary>
    /// 请求路径解析器（单例）：根据请求路径确定服务归属，并给出归一化路径与服务内相对路径。
    /// 解析结果按“原始请求路径”缓存，命中缓存后只有一次字典查找 + 一次集群校验且不产生内存分配，
    /// 保证网关高并发下热路径开销足够低。
    /// 命中代理集群的路径归属该服务；其余请求（网关自身接口、健康检查、404 等）统一归属
    /// <see cref="GatewayService"/>。
    /// </summary>
    public sealed class ServicePathResolver(IProxyStateLookup proxyState) : ISingletonDenpendency
    {
        /// <summary>
        /// 网关自身接口的服务名称（默认值）。未命中任何反向代理集群的请求（网关管理接口、健康检查、404 等）
        /// 都归属到这个服务名下，指标统计与白名单也都按这个约定区分。
        /// </summary>
        public const string GatewayService = "api";

        /// <summary>
        /// 归一化后路径的最大长度，超长部分截断，避免异常长的 URL 撑大缓存与存储。
        /// </summary>
        private const int MaxPathLength = 200;

        /// <summary>原始请求路径 → 解析结果（代理路径与网关自身路径都缓存）。</summary>
        private readonly ConcurrentDictionary<string, ServicePathInfo> cache = new();

        /// <summary>
        /// 缓存条目数量。缓存可能长到上万条，而 <c>cache.Count</c> 需要获取全部桶锁（上万条目时是数十微秒级），
        /// 所以在写入侧自己计数。
        /// </summary>
        private int cacheCount;

        /// <summary>
        /// 解析当前请求，返回服务归属、归一化路径与服务内相对路径。
        /// </summary>
        public ServicePathInfo Resolve(HttpContext context) => Resolve(context.Request.Path.Value ?? "/");

        /// <summary>
        /// 解析请求路径，返回服务归属、归一化路径与服务内相对路径。
        /// </summary>
        /// <param name="rawPath">原始请求路径，如 <c>/WebApiSample/api/Test/12345</c>。</param>
        public ServicePathInfo Resolve(string rawPath)
        {
            // 路径可能为空或不是以 / 开头，补上前导 / 保证下面按下标切分安全
            if (string.IsNullOrEmpty(rawPath) || rawPath[0] != '/')
            {
                rawPath = "/" + rawPath;
            }

            // 1. 先查缓存。代理路径要校验集群仍然存在（服务可能已被删除或改名），
            //    网关自身路径的缓存不会失效，无需校验。
            //    缓存的 ServiceName 已转小写，YARP 的集群查找本身不区分大小写，可直接用于校验
            if (cache.TryGetValue(rawPath, out var info) &&
                (info.ServiceName == GatewayService || proxyState.TryGetCluster(info.ServiceName, out _)))
            {
                return info;
            }

            // 2. 取路径第一段作为服务名，路由模板统一为 /{ServiceName}/{**restOfPath}
            var end = rawPath.IndexOf('/', 1);
            var serviceName = end < 0 ? rawPath[1..] : rawPath[1..end];

            // 3. 服务内相对路径（不含服务名，统一小写，不带尾部 /），鉴权与白名单沿用这个口径
            var relativePath = end < 0 ? "" : rawPath[end..].ToLowerInvariant().TrimEnd('/');

            info = serviceName.Length > 0 && proxyState.TryGetCluster(serviceName, out var cluster)
                // 4. 命中代理集群：集群 Id 就是服务名，无需再读元数据。
                //    服务名统一转小写，URL 的路径段大小写不敏感（/WebApiSample 与 /webapisample 命中同一个集群），
                //    不归一化会把同一个服务拆成多条指标
                ? new ServicePathInfo(cluster.Model.Config.ClusterId.ToLowerInvariant(), Normalize(end < 0 ? "/" : rawPath[end..]), relativePath)
                // 5. 未命中集群：网关自身接口（/api/... 管理接口、健康检查等）或直接返回 404 的路径，
                //    统一记到 api 服务下，路径保留完整请求路径
                : new ServicePathInfo(GatewayService, Normalize(rawPath), relativePath);

            // 6. 缓存过大时整体清空，避免无界增长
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
        /// 最后按 <see cref="MaxPathLength"/> 截断。
        /// </summary>
        private static string Normalize(string path)
        {
            var builder = new StringBuilder();
            foreach (var segment in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
            {
                builder.Append('/').Append(Simplify(segment));
            }

            var value = builder.Length == 0 ? "/" : builder.ToString();
            return value.Length > MaxPathLength ? value[..MaxPathLength] : value;
        }

        /// <summary>
        /// 把单段路径里的“易变值”替换为占位符：12 位以内纯数字 → <c>{id}</c>，GUID → <c>{guid}</c>，
        /// 24 位以上十六进制串（哈希、TraceId 等）→ <c>{hash}</c>，其余转小写保留。
        /// 普通段统一转小写：路径大小写不敏感（<c>/api/Test</c> 与 <c>/api/test</c> 是同一个接口），
        /// 而指标表的唯一索引区分不了大小写，混用大小写会让同一次落库出现重复键、整批数据丢失。
        /// </summary>
        private static string Simplify(string segment)
        {
            if (segment.Length <= 12 && segment.All(char.IsAsciiDigit)) return "{id}";
            if (Guid.TryParse(segment, out _)) return "{guid}";
            if (segment.Length >= 24 && segment.All(Uri.IsHexDigit)) return "{hash}";
            return segment.ToLowerInvariant();
        }
    }

    /// <summary>
    /// 路径解析结果。
    /// </summary>
    /// <param name="ServiceName">
    /// 服务名称：命中代理集群时为集群 Id 的小写形式，同时用于校验集群是否仍然存在；
    /// 网关自身接口为 <see cref="ServicePathResolver.GatewayService"/>。
    /// </param>
    /// <param name="Path">归一化后的请求路径（小写），如 <c>/api/test/{id}</c>，用于指标统计。</param>
    /// <param name="RawPath">
    /// 服务内相对路径（不含服务名，统一小写）的原样形式，如 <c>/api/test/12345</c>，
    /// 用于权限、白名单等按真实路径匹配的场景。请求只有服务名时为空字符串。
    /// </param>
    public readonly record struct ServicePathInfo(string ServiceName, string Path, string RawPath);
}
