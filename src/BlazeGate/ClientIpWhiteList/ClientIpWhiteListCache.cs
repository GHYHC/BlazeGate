using BlazeGate.Common.Autofac;
using BlazeGate.Model.EFCore;
using BlazeGate.Model.Network;
using BlazeGate.SingleFlightMemoryCache;
using Microsoft.EntityFrameworkCore;

namespace BlazeGate.ClientIpWhiteList
{
    /// <summary>
    /// 客户端 IP 白名单缓存。一次加载所有服务的白名单并编译成匹配器，整体缓存 60~90 秒，
    /// 请求热路径只做一次字典查找，不会按需触发数据库查询，也不会被任意路径撑大缓存。
    /// </summary>
    public sealed class ClientIpWhiteListCache : ISingletonDenpendency
    {
        private const string CacheKey = "ClientIpWhiteList-All";

        private readonly ISingleFlightMemoryCache cache;
        private readonly IServiceScopeFactory scopeFactory;

        public ClientIpWhiteListCache(ISingleFlightMemoryCache cache, IServiceScopeFactory scopeFactory)
        {
            this.cache = cache;
            this.scopeFactory = scopeFactory;
        }

        /// <summary>
        /// 获取服务的白名单匹配器；服务未配置白名单时返回 null（不限制访问）。
        /// </summary>
        public async Task<ClientIpWhitelistMatcher?> GetMatcherAsync(string serviceName, CancellationToken cancellationToken)
        {
            var matchers = await cache.GetOrCreateAsync(CacheKey, async entry =>
            {
                // 缓存抖动：60~90 秒随机，避免集群节点同时回源
                entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromSeconds(Random.Shared.Next(60, 91));

                using var scope = scopeFactory.CreateScope();
                var dbContext = scope.ServiceProvider.GetRequiredService<BlazeGateContext>();

                var rows = await dbContext.ClientIpWhiteLists.AsNoTracking()
                    .Select(b => new { b.ServiceName, b.Address })
                    .ToListAsync();

                var groups = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
                foreach (var row in rows)
                {
                    if (!groups.TryGetValue(row.ServiceName, out var addresses))
                    {
                        groups[row.ServiceName] = addresses = new List<string>();
                    }

                    addresses.Add(row.Address);
                }

                var result = new Dictionary<string, ClientIpWhitelistMatcher>(groups.Count, StringComparer.OrdinalIgnoreCase);
                foreach (var group in groups)
                {
                    // 只要该服务配置了条目就进入字典：即使条目全部非法也保留空匹配器，按“拒绝”处理
                    result[group.Key] = ClientIpWhitelistMatcher.Create(group.Value);
                }

                return result;
            }, cancellationToken);

            if (matchers != null && matchers.TryGetValue(serviceName, out var matcher))
            {
                return matcher;
            }

            return null;
        }
    }
}
