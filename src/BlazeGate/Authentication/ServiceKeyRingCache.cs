using BlazeGate.Common.Autofac;
using BlazeGate.JwtBearer;
using BlazeGate.Model.EFCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using System.Collections.Immutable;
using System.Security.Cryptography;

namespace BlazeGate.Authentication
{
    /// <summary>
    /// 服务公钥环缓存（单例）：
    /// 1. 热路径只做一次不可变快照的字典查找，无锁、无分配、不等待 IO；
    /// 2. 快照每 60~90 秒（抖动）刷新一次，由发现过期的那个请求在后台触发，当前请求继续用旧快照，延迟不受影响；
    /// 3. 快照里没有这个服务（新上线、刚配置公钥），或者验签用的公钥已经过期（刚改公钥、刚轮换密钥）时，
    ///    同步强制刷新一次，保证最迟 5 秒生效；强制刷新全局按 5 秒节流且先做无锁预检，
    ///    失败令牌的请求既打不穿数据库，也不会堆在刷新闸门上；
    /// 4. 刷新失败保留旧快照（stale-on-error），数据库抖动时不会让全站令牌集体失效。
    /// </summary>
    public sealed class ServiceKeyRingCache : ISingletonDenpendency
    {
        private const int RefreshMinSeconds = 60;
        private const int RefreshMaxSeconds = 91;
        private const int ForceRefreshSeconds = 5;
        private const int RetrySeconds = 10;

        private static readonly ImmutableDictionary<string, ServiceKeyRing> EmptySnapshot =
            ImmutableDictionary.Create<string, ServiceKeyRing>(StringComparer.OrdinalIgnoreCase);

        private readonly IServiceScopeFactory scopeFactory;
        private readonly IOptionsMonitor<JwtOptions> jwtOptions;
        private readonly ILogger<ServiceKeyRingCache> logger;

        /// <summary>刷新闸门：同一时刻只允许一次刷新，等待者也复用这次刷新的结果。</summary>
        private readonly SemaphoreSlim refreshGate = new(1, 1);

        /// <summary>当前快照。整体替换、整体读取，绝不做局部修改。</summary>
        private ImmutableDictionary<string, ServiceKeyRing> snapshot = EmptySnapshot;

        /// <summary>下次允许刷新的时间点（UTC Ticks），0 表示立即刷新。</summary>
        private long nextRefreshTicks;

        /// <summary>下次允许“未命中刷新”的时间点（UTC Ticks），仅用于节流未知服务。</summary>
        private long nextForceRefreshTicks;

        public ServiceKeyRingCache(IServiceScopeFactory scopeFactory, IOptionsMonitor<JwtOptions> jwtOptions, ILogger<ServiceKeyRingCache> logger)
        {
            this.scopeFactory = scopeFactory;
            this.jwtOptions = jwtOptions;
            this.logger = logger;
        }

        /// <summary>
        /// 热路径：取服务公钥环，顺带检查快照是否到期（到期只在后台刷新，不阻塞请求）。
        /// 返回 null 表示该服务没有可用公钥，调用方按认证失败处理。
        /// </summary>
        public ServiceKeyRing Get(string serviceName)
        {
            TriggerRefreshIfExpired();
            return GetSnapshot(serviceName);
        }

        /// <summary>
        /// 未命中路径：等刷新结束后再查一次，新服务、新密钥立即生效；仍然没有就是真未知服务。
        /// </summary>
        public async ValueTask<ServiceKeyRing> GetOrRefreshAsync(string serviceName, CancellationToken cancellationToken)
        {
            var keyRing = Get(serviceName);
            if (keyRing != null || IsForceRefreshThrottled) return keyRing;

            await RefreshAsync(force: true, cancellationToken).ConfigureAwait(false);

            return GetSnapshot(serviceName);
        }

        /// <summary>
        /// 强制刷新后返回该服务最新的公钥环（服务已被删除时返回 null）。
        /// 只给“验签用的公钥已过期”的场景调用，同样受 <see cref="ForceRefreshSeconds"/> 秒节流保护。
        /// </summary>
        public async ValueTask<ServiceKeyRing> ForceRefreshAsync(string serviceName, CancellationToken cancellationToken)
        {
            // 先做节流预检：失败令牌的请求在这里直接返回，不会堆在信号量上
            if (IsForceRefreshThrottled) return GetSnapshot(serviceName);

            await RefreshAsync(force: true, cancellationToken).ConfigureAwait(false);

            return GetSnapshot(serviceName);
        }

        private ServiceKeyRing GetSnapshot(string serviceName)
        {
            return Volatile.Read(ref snapshot).TryGetValue(serviceName, out var keyRing) ? keyRing : null;
        }

        /// <summary>距离上次强制刷新不足 <see cref="ForceRefreshSeconds"/> 秒时为 true。</summary>
        private bool IsForceRefreshThrottled => DateTime.UtcNow.Ticks < Volatile.Read(ref nextForceRefreshTicks);

        /// <summary>快照到期后由第一个发现的请求在后台刷新，这里只有一次时间比较。</summary>
        private void TriggerRefreshIfExpired()
        {
            if (DateTime.UtcNow.Ticks < Volatile.Read(ref nextRefreshTicks)) return;

            _ = RefreshAsync(force: false, CancellationToken.None);
        }

        /// <param name="force">
        /// true：快照里没这个服务时强制刷新（只按 <see cref="ForceRefreshSeconds"/> 秒节流，保证新服务很快生效）；
        /// false：按快照 TTL 刷新，抢不到闸门或不到期直接返回。
        /// </param>
        private async ValueTask RefreshAsync(bool force, CancellationToken cancellationToken)
        {
            if (force)
            {
                await refreshGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            else if (!await refreshGate.WaitAsync(0, cancellationToken).ConfigureAwait(false))
            {
                return; // 已有刷新在跑，等它的结果即可
            }

            try
            {
                var now = DateTime.UtcNow;
                if (force)
                {
                    // 刚查过库就不再查：大量未知服务的请求会被这里挡住
                    if (now.Ticks < Volatile.Read(ref nextForceRefreshTicks)) return;
                    Interlocked.Exchange(ref nextForceRefreshTicks, now.AddSeconds(ForceRefreshSeconds).Ticks);
                }
                else if (now.Ticks < Volatile.Read(ref nextRefreshTicks))
                {
                    return; // 刚被别人刷新过，直接复用
                }

                using var scope = scopeFactory.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<BlazeGateContext>();
                var rows = await db.AuthRsaKeys.AsNoTracking()
                    .Select(x => new { x.ServiceName, x.PublicKey })
                    .ToListAsync(cancellationToken).ConfigureAwait(false);

                var issuer = jwtOptions.CurrentValue.Issuer;
                var builder = ImmutableDictionary.CreateBuilder<string, ServiceKeyRing>(StringComparer.OrdinalIgnoreCase);
                foreach (var group in rows.GroupBy(x => x.ServiceName, StringComparer.OrdinalIgnoreCase))
                {
                    var parameters = new List<RSAParameters>(group.Count());
                    foreach (var row in group)
                    {
                        try
                        {
                            parameters.Add(RsaParametersHelper.PemToRsaParameters(row.PublicKey));
                        }
                        catch (Exception ex)
                        {
                            logger.LogError(ex, "解析服务公钥失败，ServiceName: {ServiceName}", group.Key);
                        }
                    }

                    // 没有可用公钥的服务不进快照，认证时按失败处理（fail-closed）
                    if (parameters.Count > 0) builder[group.Key] = new ServiceKeyRing(group.Key, parameters, issuer);
                }

                Volatile.Write(ref snapshot, builder.ToImmutable());
                Interlocked.Exchange(ref nextRefreshTicks, DateTime.UtcNow.AddSeconds(Random.Shared.Next(RefreshMinSeconds, RefreshMaxSeconds)).Ticks);
            }
            catch (OperationCanceledException)
            {
                Interlocked.Exchange(ref nextRefreshTicks, 0); // 请求已取消，下次请求立即重试
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "刷新服务公钥失败，继续使用上一份快照");
                Interlocked.Exchange(ref nextRefreshTicks, DateTime.UtcNow.AddSeconds(RetrySeconds).Ticks);
            }
            finally
            {
                refreshGate.Release();
            }
        }
    }
}
