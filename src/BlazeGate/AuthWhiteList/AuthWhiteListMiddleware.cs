using BlazeGate.Model.EFCore;
using BlazeGate.Routing;
using BlazeGate.SingleFlightMemoryCache;
using Microsoft.EntityFrameworkCore;

namespace BlazeGate.AuthWhiteList
{
    public class AuthWhiteListMiddleware
    {
        public const string WhiteListBypassAuthItemKey = "__AuthWhiteList.BypassAuthorization";

        private readonly RequestDelegate next;
        private readonly ServicePathResolver pathResolver;

        public AuthWhiteListMiddleware(RequestDelegate next, ServicePathResolver pathResolver)
        {
            this.next = next;
            this.pathResolver = pathResolver;
        }

        public async Task InvokeAsync(HttpContext context)
        {
            var singleFlightMemoryCache = context.RequestServices.GetService<ISingleFlightMemoryCache>();
            var dbContext = context.RequestServices.GetRequiredService<BlazeGateContext>();

            // 获取服务名和服务内相对路径
            var serviceInfo = pathResolver.Resolve(context);
            var serviceName = serviceInfo.ServiceName;
            var path = serviceInfo.RawPath;

            // 获取白名单
            List<string> addressList = await singleFlightMemoryCache.GetOrCreateAsync($"AuthWhiteList-{serviceName}", async entry =>
              {
                  // 缓存抖动：60~90秒随机
                  entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromSeconds(Random.Shared.Next(60, 91));
                  return await dbContext.AuthWhiteLists.Where(s => s.ServiceName.ToLower() == serviceName).Select(s => s.Address.ToLower()).ToListAsync();
              }, context.RequestAborted) ?? new List<string>();

            // 判断地址是否在白名单中(白名单后带有*则只匹配前面的)
            bool isWhiteList = addressList.Any(address => (address.EndsWith('*') && path.StartsWith(address.TrimEnd('*'))) || address == path);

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