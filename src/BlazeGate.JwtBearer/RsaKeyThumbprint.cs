using Microsoft.IdentityModel.Tokens;
using System.Security.Cryptography;
using System.Text;

namespace BlazeGate.JwtBearer
{
    /// <summary>
    /// RSA 公钥指纹（RFC 7638 JWK Thumbprint），用作 JWT 头部的 kid。
    /// 同一把密钥无论以公钥还是私钥 PEM 解析，算出的指纹都一致，签名方与校验方各自计算即可对齐。
    /// </summary>
    public static class RsaKeyThumbprint
    {
        /// <summary>
        /// 计算 RSA 公钥的 JWK 指纹（base64url 编码的 SHA-256）。
        /// </summary>
        public static string Compute(RSAParameters parameters)
        {
            // RFC 7638 要求：只取必需成员 e、kty、n，按字典序、无多余空白拼成 JSON
            string json = $"{{\"e\":\"{Base64UrlEncoder.Encode(parameters.Exponent)}\",\"kty\":\"RSA\",\"n\":\"{Base64UrlEncoder.Encode(parameters.Modulus)}\"}}";
            return Base64UrlEncoder.Encode(SHA256.HashData(Encoding.UTF8.GetBytes(json)));
        }
    }
}
