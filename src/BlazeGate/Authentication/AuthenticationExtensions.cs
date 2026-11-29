using BlazeGate.JwtBearer;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.IdentityModel.Tokens;

namespace BlazeGate.Authentication
{
    public static class AuthenticationExtensions
    {
        /// <summary>
        /// 添加认证：注册按请求所属服务校验公钥的认证方案。
        /// </summary>
        /// <param name="builder"></param>
        /// <param name="balidateAudience">登录、刷新、注销自建校验参数时是否校验受众</param>
        /// <returns></returns>
        public static IHostApplicationBuilder AddAuthentication(this IHostApplicationBuilder builder, bool balidateAudience = true)
        {
            //添加Swagger的JwtBearer认证
            builder.Services.AddJwtSwaggerGen();

            builder.Services.Configure<JwtOptions>(builder.Configuration.GetSection(JwtOptions.Name));
            var jwtOptions = builder.Configuration.GetSection(JwtOptions.Name).Get<JwtOptions>();

            // JwtBearerOptions 仅作为登录、刷新、注销（AuthTokenService）自建校验参数用的容器，不再注册 JwtBearer 认证方案：
            // JwtBearerHandler 的 TokenValidationParameters 是进程级单例，无法按请求所属服务区分公钥
            builder.Services.Configure<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme, options =>
            {
                options.TokenValidationParameters = new TokenValidationParameters
                {
                    ValidIssuer = jwtOptions.Issuer,
                    ValidAudience = jwtOptions.Audience,

                    //是否验证Audience
                    ValidateAudience = balidateAudience,

                    ValidateIssuerSigningKey = true,

                    ClockSkew = TimeSpan.Zero,
                };
            });

            builder.Services.AddAuthentication(GatewayJwtAuthenticationHandler.SchemeName)
                .AddScheme<AuthenticationSchemeOptions, GatewayJwtAuthenticationHandler>(GatewayJwtAuthenticationHandler.SchemeName, null);

            return builder;
        }
    }
}