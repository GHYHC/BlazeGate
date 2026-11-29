using BlazeGate.JwtBearer;
using Microsoft.IdentityModel.Tokens;
using System.Security.Cryptography;

namespace BlazeGate.Authentication
{
    /// <summary>
    /// 单个服务的公钥环（不可变快照）：内含按 kid 建立索引的公钥，以及该服务专属的令牌校验参数。
    /// 快照创建后不再修改，请求线程只做只读访问，不需要任何锁，并发请求之间也不会互相影响。
    /// </summary>
    public sealed class ServiceKeyRing
    {
        /// <summary>允许的签名算法：令牌一律使用 RS256。</summary>
        private static readonly string[] AllowedAlgorithms = { SecurityAlgorithms.RsaSha256 };

        private readonly SecurityKey[] keys;

        /// <summary>kid → 只含这一把公钥的数组，命中 kid 时验签零分配。</summary>
        private readonly Dictionary<string, SecurityKey[]> keysByKid;

        /// <param name="serviceName">服务名称，同时作为令牌受众。</param>
        /// <param name="publicKeys">该服务的全部 RSA 公钥（可多把，用于密钥轮换）。</param>
        /// <param name="issuer">令牌签发者。</param>
        public ServiceKeyRing(string serviceName, IEnumerable<RSAParameters> publicKeys, string issuer)
        {
            keys = publicKeys
                .Select(parameters => new RsaSecurityKey(parameters) { KeyId = RsaKeyThumbprint.Compute(parameters) })
                .DistinctBy(key => key.KeyId)
                .ToArray();
            keysByKid = keys.ToDictionary(key => key.KeyId, key => new SecurityKey[] { key }, StringComparer.Ordinal);

            // 校验参数只和这个服务有关：受众必须是本服务，签名密钥只能取自本服务的公钥环。
            // 每个快照各有一份，互不共享，避免了 JwtBearerOptions 全局参数被并发改写的问题
            ValidationParameters = new TokenValidationParameters
            {
                ValidateIssuer = true,
                ValidIssuer = issuer,

                // 令牌只能在签发它的服务下使用：跨服务使用、受众为空的令牌一律拒绝
                ValidateAudience = true,
                AudienceValidator = (audiences, _, _) => audiences.Any(audience => string.Equals(audience, serviceName, StringComparison.OrdinalIgnoreCase)),

                ValidateLifetime = true,
                RequireExpirationTime = true,
                ValidateIssuerSigningKey = true,
                ValidAlgorithms = AllowedAlgorithms,
                IssuerSigningKeyResolver = (_, _, kid, _) => Resolve(kid),

                ClockSkew = TimeSpan.Zero,
            };
        }

        /// <summary>该服务专属的令牌校验参数（只读使用）。</summary>
        public TokenValidationParameters ValidationParameters { get; }

        /// <summary>
        /// 按 kid 返回候选公钥：kid 命中时只有一把公钥参与验签；
        /// kid 缺失或不认识（未带 kid 的存量令牌、轮换后下线的密钥）时退回用该服务的全部公钥试一遍。
        /// </summary>
        private IEnumerable<SecurityKey> Resolve(string kid)
            => !string.IsNullOrEmpty(kid) && keysByKid.TryGetValue(kid, out var key) ? key : keys;
    }
}
