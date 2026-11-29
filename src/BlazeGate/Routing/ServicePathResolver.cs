using System.Collections.Concurrent;
using BlazeGate.Common.Autofac;
using Yarp.ReverseProxy;
using Yarp.ReverseProxy.Model;

namespace BlazeGate.Routing
{
    /// <summary>
    /// 请求路径解析器（单例）：根据请求路径确定服务归属，并给出归一化路径与服务内相对路径。
    /// 命中代理集群的路径归属该服务；其余请求（网关自身接口、健康检查、404 等）统一归属
    /// <see cref="GatewayService"/>。
    /// </summary>
    /// <remarks>
    /// 高并发约定：
    /// <list type="number">
    /// <item>热路径（缓存命中）只有一次路径字典查找 + 一次集群存在性校验，无锁、无内存分配。</item>
    /// <item>缓存按“原始请求路径”索引，命中时用一次不区分大小写的集群查找复核结果是否已失效，
    /// 因此路由重载、服务删除或启动期集群尚未注册都不会把错误结果固化成永久缓存。</item>
    /// <item>高基数路径（带雪花 Id、TraceId 的 URL）会让缓存很快写满；达到上限时整体轮换成新字典，
    /// 不使用 <c>ConcurrentDictionary.Clear</c>，避免清空时获取全部桶锁导致所有并发请求一起停顿。</item>
    /// </list>
    /// </remarks>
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

        /// <summary>
        /// 缓存条目上限。达到上限后整体轮换成新的字典，避免高基数路径（如带雪花 Id 的 URL）把内存撑爆。
        /// </summary>
        private const int MaxCacheEntries = 10000;

        /// <summary>
        /// 当前缓存。刷新时用 <c>Interlocked.CompareExchange</c> 整体换成新字典，而不是调用 <c>Clear</c>：
        /// Clear 需要获取全部桶锁，上万条目、上万 QPS 时会让并发请求一起停顿；换引用是 O(1)，
        /// 已经拿到旧快照的读线程继续读旧字典也不会出错，旧字典随后交给 GC 回收。
        /// </summary>
        private CacheStore store = new();

        /// <summary>
        /// 缓存条目：解析结果 + 原始路径首段 + 是否为代理结果。
        /// <para>
        /// 不能只缓存 <see cref="ServicePathInfo"/>：网关启动或每 60 秒的路由重载期间，集群可能尚未注册，
        /// 此时请求会被判为网关自身接口。若把这一“未命中”结果永久缓存，集群恢复后同一路径仍会命中旧缓存，
        /// 导致指标里出现 <c>/服务名/...</c> 的完整路径却归属到 <see cref="GatewayService"/> 的错误数据。
        /// 保存首段与归属类型后即可在命中缓存时用一次集群查找复核结果是否已失效。
        /// </para>
        /// </summary>
        private readonly record struct CacheEntry(ServicePathInfo Info, string ServiceSegment, bool IsProxied);

        /// <summary>
        /// 一“代”缓存：条目字典 + 写入计数。轮换时整个对象被替换，计数随对象一起重置，
        /// 因此不会出现“计数被清零、字典仍在增长”导致缓存无界膨胀的问题。
        /// </summary>
        private sealed class CacheStore
        {
            public readonly ConcurrentDictionary<string, CacheEntry> Entries = new(StringComparer.Ordinal);

            private int count;

            /// <summary>
            /// 写入缓存条目。返回 <see langword="true"/> 表示已达上限，调用方应轮换到新的缓存。
            /// </summary>
            public bool Add(string rawPath, CacheEntry entry)
            {
                Entries[rawPath] = entry;
                return Interlocked.Increment(ref count) >= MaxCacheEntries;
            }
        }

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

            // 1. 先查缓存并校验其仍然有效。代理路径要确认集群仍然存在（服务可能已被删除或改名）；
            //    网关自身路径要确认首段仍然不是集群——启动或路由重载期间集群可能短暂缺失，
            //    当时写入的“未命中”结果必须在集群恢复后失效，否则该路径会被永久误判为网关自身接口。
            //    校验都是一次（不区分大小写的）字典查找，热路径上不产生分配。
            if (Volatile.Read(ref store).Entries.TryGetValue(rawPath, out var cached) && IsCacheValid(cached))
            {
                return cached.Info;
            }

            // 2. 只有首次出现的路径才做完整解析：取首段作为服务名，路由模板统一为 /{ServiceName}/{**restOfPath}
            var end = rawPath.IndexOf('/', 1);
            var serviceSegment = end < 0 ? rawPath[1..] : rawPath[1..end];

            // 3. 服务内相对路径（不含服务名，统一小写，不带尾部 /），鉴权与白名单沿用这个口径
            var relativePath = ToRelativePath(rawPath, end);

            ServicePathInfo info;
            bool isProxied;

            if (serviceSegment.Length > 0 && proxyState.TryGetCluster(serviceSegment, out var cluster))
            {
                // 4. 命中代理集群：集群 Id 就是服务名，无需再读元数据。
                //    服务名统一转小写，URL 的路径段大小写不敏感（/WebApiSample 与 /webapisample 命中同一个集群），
                //    不归一化会把同一个服务拆成多条指标
                isProxied = true;
                info = new ServicePathInfo(
                    ToLowerIfNeeded(cluster.Model.Config.ClusterId),
                    Normalize(end < 0 ? ReadOnlySpan<char>.Empty : rawPath.AsSpan(end)),
                    relativePath);
            }
            else
            {
                // 5. 未命中集群：网关自身接口（/api/... 管理接口、健康检查等）或直接返回 404 的路径，
                //    统一记到 api 服务下，路径保留完整请求路径
                isProxied = false;
                info = new ServicePathInfo(GatewayService, Normalize(rawPath.AsSpan()), relativePath);
            }

            Store(rawPath, new CacheEntry(info, serviceSegment, isProxied));
            return info;
        }

        /// <summary>
        /// 缓存条目是否仍然有效：代理服务要求集群仍然存在；网关自身接口要求路径首段仍然不是任何集群。
        /// 后者是修复“集群短暂缺失导致路径被永久误判为网关自身接口”的关键——集群一旦恢复，
        /// 下一次请求就会重新解析并覆盖旧结果。
        /// </summary>
        private bool IsCacheValid(CacheEntry entry)
        {
            if (entry.IsProxied)
            {
                return proxyState.TryGetCluster(entry.Info.ServiceName, out _);
            }

            return entry.ServiceSegment.Length == 0 || !proxyState.TryGetCluster(entry.ServiceSegment, out _);
        }

        /// <summary>
        /// 写入缓存；条目数达到上限时把整代缓存换成新字典。
        /// 轮换动作只会有一个线程生效，其余线程的 CompareExchange 失败即可，不需要额外加锁。
        /// </summary>
        private void Store(string rawPath, CacheEntry entry)
        {
            var current = Volatile.Read(ref store);
            if (current.Add(rawPath, entry))
            {
                Interlocked.CompareExchange(ref store, new CacheStore(), current);
            }
        }

        /// <summary>
        /// 逐段归一化路径：把数字、GUID、长十六进制串替换为占位符，避免高基数路径产生海量指标行，
        /// 最后按 <see cref="MaxPathLength"/> 截断。
        /// </summary>
        private static string Normalize(ReadOnlySpan<char> path)
        {
            // 结果最多 MaxPathLength 个字符，直接在栈上拼接：
            // 相比 string.Split + StringBuilder，省掉“段数组 + 每段子串 + StringBuilder 内部缓冲”三批临时分配
            Span<char> buffer = stackalloc char[MaxPathLength];
            var length = 0;
            var rest = path;

            while (true)
            {
                var slash = rest.IndexOf('/');
                if (slash < 0)
                {
                    AppendSegment(rest, buffer, ref length);
                    break;
                }

                // 连续 / 与首尾 / 产生空段，AppendSegment 直接跳过，等价于 RemoveEmptyEntries
                AppendSegment(rest[..slash], buffer, ref length);
                rest = rest[(slash + 1)..];
            }

            return length == 0 ? "/" : new string(buffer[..length]);
        }

        /// <summary>
        /// 追加单段路径：把“易变值”替换为占位符（12 位以内纯数字 → <c>{id}</c>，GUID → <c>{guid}</c>，
        /// 24 位以上十六进制串 → <c>{hash}</c>），其余按字符转小写。
        /// 普通段必须统一转小写：路径大小写不敏感（<c>/api/Test</c> 与 <c>/api/test</c> 是同一个接口），
        /// 而指标表的唯一索引区分不了大小写，混用大小写会让同一次落库出现重复键、整批数据丢失。
        /// 缓冲区写满后直接丢弃后续内容，与“先拼接再截断到 MaxPathLength”结果一致。
        /// </summary>
        private static void AppendSegment(ReadOnlySpan<char> segment, Span<char> buffer, ref int length)
        {
            if (segment.IsEmpty)
            {
                return;
            }

            Append(buffer, ref length, '/');

            if (segment.Length <= 12 && IsAllAsciiDigit(segment))
            {
                Append(buffer, ref length, "{id}".AsSpan());
            }
            else if (Guid.TryParse(segment, out _))
            {
                Append(buffer, ref length, "{guid}".AsSpan());
            }
            else if (segment.Length >= 24 && IsAllHex(segment))
            {
                Append(buffer, ref length, "{hash}".AsSpan());
            }
            else
            {
                // 含非 ASCII 字符时退回字符串小写映射：char.ToLowerInvariant 无法处理 'İ' 这类
                // 会扩展成两个字符的映射，直接逐字符转换会与原有结果不一致
                foreach (var c in segment)
                {
                    if (!char.IsAscii(c))
                    {
                        Append(buffer, ref length, segment.ToString().ToLowerInvariant().AsSpan());
                        return;
                    }
                }

                foreach (var c in segment)
                {
                    if (length >= buffer.Length)
                    {
                        return;
                    }

                    buffer[length++] = char.ToLowerInvariant(c);
                }
            }
        }

        private static void Append(Span<char> buffer, ref int length, char value)
        {
            if (length < buffer.Length)
            {
                buffer[length++] = value;
            }
        }

        private static void Append(Span<char> buffer, ref int length, ReadOnlySpan<char> value)
        {
            foreach (var c in value)
            {
                if (length >= buffer.Length)
                {
                    return;
                }

                buffer[length++] = c;
            }
        }

        private static bool IsAllAsciiDigit(ReadOnlySpan<char> value)
        {
            foreach (var c in value)
            {
                if (c is < '0' or > '9')
                {
                    return false;
                }
            }

            return true;
        }

        private static bool IsAllHex(ReadOnlySpan<char> value)
        {
            foreach (var c in value)
            {
                if (!Uri.IsHexDigit(c))
                {
                    return false;
                }
            }

            return true;
        }

        /// <summary>
        /// 取服务内相对路径：<paramref name="start"/> 起的部分转小写并去掉尾部 /，只分配一次字符串。
        /// 含非 ASCII 字符时退回 <see cref="string.ToLowerInvariant()"/>，避免逐字符映射与字符串映射的差异影响匹配结果。
        /// </summary>
        private static string ToRelativePath(string rawPath, int start)
        {
            if (start < 0)
            {
                return string.Empty;
            }

            var length = rawPath.Length - start;
            while (length > 0 && rawPath[start + length - 1] == '/')
            {
                length--;
            }

            if (length == 0)
            {
                return string.Empty;
            }

            var source = rawPath.AsSpan(start, length);
            foreach (var c in source)
            {
                if (!char.IsAscii(c))
                {
                    return source.ToString().ToLowerInvariant();
                }
            }

            return string.Create(length, (rawPath, start, length), static (span, state) =>
            {
                var input = state.rawPath.AsSpan(state.start, state.length);
                for (var i = 0; i < span.Length; i++)
                {
                    span[i] = char.ToLowerInvariant(input[i]);
                }
            });
        }

        /// <summary>
        /// 全为小写 ASCII 时直接复用原字符串，避免每次解析都多分配一个服务名字符串。
        /// 含非 ASCII 或大写字符时走 <see cref="string.ToLowerInvariant()"/>，保证与原有行为一致。
        /// </summary>
        private static string ToLowerIfNeeded(string value)
        {
            foreach (var c in value)
            {
                if (!char.IsAscii(c) || char.IsAsciiLetterUpper(c))
                {
                    return value.ToLowerInvariant();
                }
            }

            return value;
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
