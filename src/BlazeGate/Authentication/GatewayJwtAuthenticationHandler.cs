using BlazeGate.JwtBearer;
using BlazeGate.Routing;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using Microsoft.Net.Http.Headers;
using System.IdentityModel.Tokens.Jwt;
using System.Text.Encodings.Web;

namespace BlazeGate.Authentication
{
    /// <summary>
    /// 网关 JWT 认证处理器。
    /// 校验参数按“请求所属服务”预先构建在公钥环快照里，每个请求取自己服务的那一份独立校验，
    /// 全程不修改任何进程级共享状态，所以并发请求之间不会互相影响（JwtBearerHandler 的
    /// TokenValidationParameters 是全局单例，做不到这一点）。
    /// 令牌来源：优先取 <c>Authorization</c> Cookie，其次取 <c>Authorization: Bearer</c> 请求头。
    /// </summary>
    public sealed class GatewayJwtAuthenticationHandler : AuthenticationHandler<AuthenticationSchemeOptions>
    {
        /// <summary>认证方案名称。</summary>
        public const string SchemeName = "GatewayJwt";

        /// <summary>令牌过期时回给前端的标记头，前端据此使用 refresh token 续期。</summary>
        private const string AccessTokenHeaderName = "x-access-token";

        /// <summary>与 JwtBearerHandler 使用的处理器一致，保证拿到的 Claim 类型完全相同。</summary>
        private static readonly JwtSecurityTokenHandler TokenHandler = new();

        private readonly ServiceKeyRingCache keyRingCache;
        private readonly ServicePathResolver pathResolver;

        public GatewayJwtAuthenticationHandler(
            IOptionsMonitor<AuthenticationSchemeOptions> options,
            ILoggerFactory logger,
            UrlEncoder encoder,
            ServiceKeyRingCache keyRingCache,
            ServicePathResolver pathResolver) : base(options, logger, encoder)
        {
            this.keyRingCache = keyRingCache;
            this.pathResolver = pathResolver;
        }

        protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            string token = Request.Cookies.GetAuthToken()?.AccessToken;
            if (string.IsNullOrEmpty(token))
            {
                var authorization = Request.Headers[HeaderNames.Authorization].ToString();
                if (authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
                {
                    token = authorization["Bearer ".Length..].Trim();
                }
            }

            // 没有令牌就是不认证（匿名请求会继续走后面的管道，由 [Authorize] 决定是否需要认证）
            if (string.IsNullOrEmpty(token)) return AuthenticateResult.NoResult();

            var audience = ResolveAudience();
            if (audience is null) return AuthenticateResult.NoResult();

            ServiceKeyRing keyRing;
            try
            {
                keyRing = await keyRingCache.GetOrRefreshAsync(audience, Context.RequestAborted);
            }
            catch (OperationCanceledException)
            {
                // 客户端已断开，没必要再算下去
                return AuthenticateResult.NoResult();
            }

            if (keyRing is null)
            {
                // 服务没配置公钥就无法校验，直接拒绝（fail-closed）
                Logger.LogWarning("服务未配置 RSA 公钥，认证失败。ServiceName: {ServiceName}", audience);
                return AuthenticateResult.NoResult();
            }

            try
            {
                var principal = TokenHandler.ValidateToken(token, keyRing.ValidationParameters, out _);
                return AuthenticateResult.Success(new AuthenticationTicket(principal, Scheme.Name));
            }
            catch (Exception ex)
            {
                // 验签用的公钥可能已经过期（刚改了公钥 / 刚轮换密钥）：强制刷新一次公钥环再验一次，
                // 生效时间从快照 TTL（60~91 秒）缩短到最迟 5 秒。
                // 带 kid 的令牌报签名不匹配，不带的旧令牌报找不到密钥，两种都要救；
                // 强制刷新全局按 5 秒节流，伪造令牌打不穿数据库。
                if (ex is SecurityTokenInvalidSignatureException or SecurityTokenSignatureKeyNotFoundException)
                {
                    ServiceKeyRing refreshed;
                    try
                    {
                        refreshed = await keyRingCache.ForceRefreshAsync(audience, Context.RequestAborted);
                    }
                    catch (OperationCanceledException)
                    {
                        return AuthenticateResult.NoResult();
                    }

                    if (refreshed is not null)
                    {
                        try
                        {
                            var principal = TokenHandler.ValidateToken(token, refreshed.ValidationParameters, out _);
                            return AuthenticateResult.Success(new AuthenticationTicket(principal, Scheme.Name));
                        }
                        catch (Exception retryException)
                        {
                            ex = retryException;
                        }
                    }
                }

                MarkAccessTokenExpired(ex);
                Logger.LogInformation(ex, "令牌校验失败，ServiceName: {ServiceName}", audience);
                return AuthenticateResult.Fail(ex);
            }
        }

        /// <summary>
        /// 解析本次请求的受众（令牌只能用于签发它的服务）：
        /// 反向代理请求取路径第一段（集群 Id 即服务名，不区分大小写）；
        /// 网关自身接口（登录后调用管理接口）取 serviceName 查询参数。
        /// </summary>
        private string ResolveAudience()
        {
            var serviceName = pathResolver.Resolve(Context).ServiceName;
            if (!ServicePathResolver.GatewayService.Equals(serviceName)) return serviceName;

            var value = Request.Query["serviceName"];
            return string.IsNullOrWhiteSpace(value) ? null : value.ToString();
        }

        /// <summary>标记 access token 已过期，与原有 JwtBearer 事件的行为保持一致。</summary>
        private void MarkAccessTokenExpired(Exception exception)
        {
            if (exception is not SecurityTokenExpiredException) return;

            // 只有加了 Authorize 特性的接口才回这个头
            if (Context.GetEndpoint()?.Metadata.GetMetadata<IAuthorizeData>() is null) return;

            if (!Response.Headers.ContainsKey(AccessTokenHeaderName))
            {
                Response.Headers.Append(AccessTokenHeaderName, "expired");
            }
        }
    }
}
