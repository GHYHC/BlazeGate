using BlazeGate.Model.EFCore;
using BlazeGate.Routing;
using BlazeGate.SingleFlightMemoryCache;
using Microsoft.EntityFrameworkCore;

namespace BlazeGate.AuthWhiteList
{
    public class AuthWhiteListMiddleware
    {
        public const string WhiteListBypassAuthItemKey = "__AuthWhiteList.BypassAuthorization";

        /// <summary>
        /// 白名单缓存键：整表快照，所有服务共用一次查询。
        /// </summary>
        private const string WhiteListCacheKey = "AuthWhiteList-All";

        private static readonly Dictionary<string, List<string>> EmptyWhiteList = new(StringComparer.OrdinalIgnoreCase);

        private readonly RequestDelegate next;
        private readonly ServicePathResolver pathResolver;

        public AuthWhiteListMiddleware(RequestDelegate next, ServicePathResolver pathResolver)
        {
            this.next = next;
            this.pathResolver = pathResolver;
        }

        public async Task InvokeAsync(HttpContext context)
        {
            var singleFlightMemoryCache = context.RequestServices.GetRequiredService<ISingleFlightMemoryCache>();
            var scopeFactory = context.RequestServices.GetRequiredService<IServiceScopeFactory>();

            // 获取服务名和服务内相对路径
            var serviceInfo = pathResolver.Resolve(context);
            var serviceName = serviceInfo.ServiceName;
            var path = serviceInfo.RawPath;

            // 获取白名单：一次性读入所有服务的白名单并按服务名分组（与 ClientIpWhiteListCache 一致）。
            // 大小写归一和匹配全部放在 .NET 侧用 Ordinal 语义完成——数据库端的 LOWER() 依赖列排序规则
            // （如土耳其语排序规则下 I 会变成 ı），与请求路径使用的 ToLowerInvariant 口径不一致时白名单会静默失效；
            // 顺带避免 LOWER(ServiceName) 让 ServiceName 上的索引失效，以及每个服务各查一次库。
            var whiteLists = await singleFlightMemoryCache.GetOrCreateAsync(WhiteListCacheKey, async entry =>
            {
                // 缓存抖动：60~90秒随机，避免集群节点同时回源
                entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromSeconds(Random.Shared.Next(60, 91));

                using var scope = scopeFactory.CreateScope();
                var dbContext = scope.ServiceProvider.GetRequiredService<BlazeGateContext>();

                var rows = await dbContext.AuthWhiteLists.AsNoTracking()
                    .Select(s => new { s.ServiceName, s.Address })
                    .ToListAsync();

                var groups = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
                foreach (var row in rows)
                {
                    if (!groups.TryGetValue(row.ServiceName, out var addresses))
                    {
                        groups[row.ServiceName] = addresses = new List<string>();
                    }

                    addresses.Add(row.Address.ToLowerInvariant());
                }

                return groups;
            }, context.RequestAborted) ?? EmptyWhiteList;

            // 判断地址是否在白名单中(白名单后带有*则只匹配前面的)
            bool isWhiteList = whiteLists.TryGetValue(serviceName, out var addressList) && addressList.Any(address =>
                (address.EndsWith('*') && path.StartsWith(address.TrimEnd('*'), StringComparison.Ordinal)) ||
                string.Equals(address, path, StringComparison.Ordinal));

            // 如果在白名单中，则设置跳过授权标记
            if (isWhiteList)
            {
                context.Items[WhiteListBypassAuthItemKey] = true;
            }

            await next(context);
        }
    }

    public static class AuthWhiteListMiddlewareExtensions
    {
        public static IApplicationBuilder UseAuthWhiteList(this IApplicationBuilder builder)
        {
            return builder.UseMiddleware<AuthWhiteListMiddleware>();
        }
    }
}