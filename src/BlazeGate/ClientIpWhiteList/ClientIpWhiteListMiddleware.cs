using BlazeGate.Routing;

namespace BlazeGate.ClientIpWhiteList
{
    /// <summary>
    /// 客户端 IP 白名单中间件：服务配置了白名单时，只有白名单内的 IP 才能访问该服务。
    /// 必须在 UseForwardedHeaders 之后执行，否则取到的是反向代理的地址。
    /// </summary>
    public sealed class ClientIpWhiteListMiddleware
    {
        private readonly RequestDelegate next;
        private readonly ServicePathResolver pathResolver;

        public ClientIpWhiteListMiddleware(RequestDelegate next, ServicePathResolver pathResolver)
        {
            this.next = next;
            this.pathResolver = pathResolver;
        }

        public async Task InvokeAsync(HttpContext context)
        {
            var serviceName = pathResolver.Resolve(context).ServiceName;

            var cache = context.RequestServices.GetRequiredService<ClientIpWhiteListCache>();
            var matcher = await cache.GetMatcherAsync(serviceName, context.RequestAborted);

            // 未配置白名单的服务不限制访问
            if (matcher != null && !matcher.IsMatch(context.Connection.RemoteIpAddress))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }

            await next(context);
        }
    }

    public static class ClientIpWhiteListMiddlewareExtensions
    {
        public static IApplicationBuilder UseClientIpWhiteList(this IApplicationBuilder builder)
        {
            return builder.UseMiddleware<ClientIpWhiteListMiddleware>();
        }
    }
}
