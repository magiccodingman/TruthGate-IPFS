using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using System.Net;
using TruthGate_Web.Security;
using TruthGate_Web.Security.Models;
using TruthGate_Web.Utils;

namespace TruthGate_Web.Services
{
    public static class RateLimiterConstants
    {
        public const string KeyValidationResultItem = "KeyValidationResult";
    }

    public enum KeyValidationResult { Valid = 0, Invalid = 1, Missing = 2 }

    public interface IRateLimiterService
    {
        Task<bool> BanIpAsync(
       string ip,
       TimeSpan duration,
       RateScope scope = RateScope.Public,
       bool isTrueBan = false,
       string reasonCode = "MANUAL_BAN");

        Task<bool> BanIpv6PrefixAsync(
            string ipv6Prefix64,
            TimeSpan duration,
            RateScope scope = RateScope.Gateway,
            bool isTrueBan = false,
            string reasonCode = "MANUAL_PREFIX_BAN");
        bool IsBanned(HttpContext context, string? apiKey = null, bool isAdminScope = false);
        bool IsBanned(string ip, string? apiKey = null, bool isAdminScope = false);
        Task RecordFailureAsync(HttpContext context, string? apiKey = null, bool isAdminScope = false);
        Task RecordSuccessAsync(HttpContext context, string? apiKey = null);

        Task<(IReadOnlyList<BanDto> Items, int Total)> GetBansAsync(int page, int pageSize,
            string? ipFilter = null, string? ipv6PrefixFilter = null,
            BanScopeFilter? scope = null, bool? isTrueBan = null,
            DateTimeOffset? createdFrom = null, DateTimeOffset? createdTo = null);

        Task<bool> UnbanIpAsync(
    string ip,
    int resetWindowMinutes = 60,
    bool cooldownWhitelist = false,
    TimeSpan? cooldown = null,
    bool alsoClearPrefixBan = false);
        Task<bool> UnbanIpv6PrefixAsync(string ipv6Prefix);
        Task<bool> UnbanByIdAsync(Guid banId, int resetWindowMinutes = 60);

        Task<bool> AddWhitelistIpAsync(string ip, string? reason = null, DateTimeOffset? expiresUtc = null, bool auto = false);
        Task<bool> AddWhitelistIpv6PrefixAsync(string ipv6Prefix, string? reason = null, DateTimeOffset? expiresUtc = null, bool auto = false);
        Task<bool> RemoveWhitelistIpAsync(string ip);
        Task<bool> RemoveWhitelistIpv6PrefixAsync(string ipv6Prefix);

        Task<bool> IsWhitelistedAsync(string ip);
        Task<bool> IsWhitelistedPrefixAsync(string ipv6Prefix);
    }

    public class RateLimiterService : IRateLimiterService
    {
        internal readonly IDbContextFactory<RateLimiterDbContext> _dbf;
        private readonly IOptions<RateLimiterOptions> _opt;
        private readonly ILogger<RateLimiterService> _log;
        private readonly TimeProvider _clock;
        private readonly object _stateLock = new();
        private readonly SemaphoreSlim _initialization = new(1, 1);
        private readonly SemaphoreSlim _writes = new(1, 1);
        private volatile bool _initialized;

        // Totals remain live for the enforcement window. A committed watermark tracks
        // which part is already persisted; concurrent increments never get drained away.
        private readonly Dictionary<(string Ip, string Minute), MinuteAccumulator> _ipMinute = new();
        private readonly Dictionary<string, GlobalAccumulator> _globalMinute = new();
        private readonly Dictionary<string, DateTimeOffset?> _whitelistIps = new(StringComparer.Ordinal);
        private readonly Dictionary<string, DateTimeOffset?> _whitelistPrefixes = new(StringComparer.Ordinal);
        private readonly Dictionary<string, DateTimeOffset> _banIp = new(StringComparer.Ordinal);
        private readonly Dictionary<string, DateTimeOffset> _banPrefix = new(StringComparer.Ordinal);
        private readonly Dictionary<(string Ip, string KeyHash), DateTimeOffset> _graceRefreshAfter = new();
        private readonly Dictionary<string, Dictionary<string, DateTimeOffset>> _connIdsByIp = new(StringComparer.Ordinal);
        private readonly Dictionary<(string Ip, long Second), (int NewConnections, int Requests)> _churnSec = new();
        private DateTimeOffset _nextCleanup = DateTimeOffset.MinValue;
        private long _fallbackConnectionId;

        private static readonly object AdminFailureRecorded = new();
        private static readonly object PublicFailureRecorded = new();
        private static readonly object SuccessRecorded = new();
        private static readonly object GlobalRecorded = new();

        public RateLimiterService(IMemoryCache cache, IDbContextFactory<RateLimiterDbContext> dbf,
            IOptions<RateLimiterOptions> opt, ILogger<RateLimiterService> log, TimeProvider? clock = null)
        {
            _dbf = dbf;
            _opt = opt;
            _log = log;
            _clock = clock ?? TimeProvider.System;
        }

        internal DateTimeOffset UtcNow => _clock.GetUtcNow();

        /// <summary>Call after database migration and before accepting requests.</summary>
        public async Task InitializeAsync(CancellationToken cancellationToken = default)
        {
            if (_initialized) return;
            await _initialization.WaitAsync(cancellationToken);
            try
            {
                if (_initialized) return;
                await using var db = await _dbf.CreateDbContextAsync(cancellationToken);
                var now = _clock.GetUtcNow();
                var dayStart = TimeUtils.MinuteBucketUtc(now.AddHours(-24));
                var hourStart = TimeUtils.MinuteBucketUtc(now.AddMinutes(-59));
                var rows = await db.IpMinuteCounters.AsNoTracking()
                    .Where(x => x.MinuteBucket.CompareTo(dayStart) >= 0).ToListAsync(cancellationToken);
                var globals = await db.GlobalMinuteCounters.AsNoTracking()
                    .Where(x => x.MinuteBucket.CompareTo(hourStart) >= 0).ToListAsync(cancellationToken);
                await ReloadPoliciesAsync(db, now, cancellationToken);
                lock (_stateLock)
                {
                    foreach (var row in rows)
                    {
                        if (!IpUtils.TryNormalizeIp(row.Ip, out var ip)) continue;
                        if (string.CompareOrdinal(row.MinuteBucket, hourStart) < 0 && row.AdminBadKeyCalls == 0) continue;
                        var counters = new CounterValues(row.PublicCalls, row.AdminBadKeyCalls,
                            row.AdminGoodKeyCalls, row.GatewayCalls, row.GatewayOverageUsed);
                        var acc = GetMinuteLocked(ip, row.MinuteBucket);
                        // Legacy IPv4/mapped-IPv4 rows can describe the same address.
                        acc.Total += counters;
                        acc.Persisted += counters;
                    }
                    foreach (var row in globals)
                        _globalMinute[row.MinuteBucket] = new GlobalAccumulator
                        { TotalCalls = row.TotalCalls, PersistedCalls = row.TotalCalls };
                    CleanupLocked(now);
                    _initialized = true;
                }
            }
            finally { _initialization.Release(); }
        }

        // Startup normally performs this await once. The fallback supports direct service
        // consumers without ever silently treating an uninitialized policy cache as empty.
        private void EnsureInitialized() => InitializeAsync().GetAwaiter().GetResult();

        public bool IsBanned(string ip, string? apiKey = null, bool isAdminScope = false)
        {
            EnsureInitialized();
            if (!IpUtils.TryNormalizeIp(ip, out var normalized)) return false;
            lock (_stateLock)
            {
                var now = _clock.GetUtcNow();
                if (IsWhitelistedLocked(normalized, now)) return false;
                if (TryActiveBanLocked(_banIp, normalized, now)) return true;
                return IpUtils.TryGetIpv6Prefix64(normalized, out var prefix)
                    && TryActiveBanLocked(_banPrefix, prefix, now);
            }
        }

        public bool IsBanned(HttpContext context, string? apiKey = null, bool isAdminScope = false)
            => IsBanned(IpUtils.GetClientIpString(context), apiKey, isAdminScope);

        public async Task RecordFailureAsync(HttpContext context, string? apiKey = null, bool isAdminScope = false)
        {
            await InitializeAsync();
            var marker = isAdminScope ? AdminFailureRecorded : PublicFailureRecorded;
            var ip = IpUtils.GetClientIpString(context);
            var now = _clock.GetUtcNow();
            var badCalls = 0;
            lock (_stateLock)
            {
                if (!MarkOnce(context, marker)) return;
                MaybeCleanupLocked(now);
                var acc = GetMinuteLocked(ip, TimeUtils.MinuteBucketUtc(now));
                acc.Total += isAdminScope ? new CounterValues(AdminBadKeyCalls: 1) : new CounterValues(PublicCalls: 1);
                CountGlobalLocked(now, context);
                if (isAdminScope) badCalls = GetAdminFailuresLocked(ip, now);
            }
            if (isAdminScope && badCalls >= _opt.Value.Admin.MaxBadKeyPerIpPer24h && !IsBanned(ip))
                await BanIpAsync(ip, _opt.Value.Admin.BanDurationSoft, RateScope.Admin,
                    reasonCode: "ADMIN_BAD_KEY_THRESHOLD");
        }

        public async Task RecordSuccessAsync(HttpContext context, string? apiKey = null)
        {
            await InitializeAsync();
            var ip = IpUtils.GetClientIpString(context);
            var now = _clock.GetUtcNow();
            lock (_stateLock)
            {
                if (!MarkOnce(context, SuccessRecorded)) return;
                MaybeCleanupLocked(now);
                GetMinuteLocked(ip, TimeUtils.MinuteBucketUtc(now)).Total += new CounterValues(AdminGoodKeyCalls: 1);
                CountGlobalLocked(now, context);
            }
            if (string.IsNullOrEmpty(apiKey)) return;

            var keyHash = HashUtils.Sha256Hex(apiKey);
            lock (_stateLock)
                if (_graceRefreshAfter.TryGetValue((ip, keyHash), out var next) && next > now) return;

            await _writes.WaitAsync();
            try
            {
                lock (_stateLock)
                    if (_graceRefreshAfter.TryGetValue((ip, keyHash), out var next) && next > now) return;
                await using var db = await _dbf.CreateDbContextAsync();
                var pair = await db.GracePairs.FindAsync(ip, keyHash);
                var expires = now.AddDays(_opt.Value.Admin.GraceDays);
                if (pair is null) db.GracePairs.Add(new GracePair { Ip = ip, KeyHash = keyHash, ExpiresUtc = expires });
                else pair.ExpiresUtc = expires;
                await db.SaveChangesAsync();
                // Grace bookkeeping does not need a write on every authenticated request.
                lock (_stateLock) _graceRefreshAfter[(ip, keyHash)] = now.AddHours(1);
            }
            finally { _writes.Release(); }
        }

        public async Task<bool> BanIpAsync(string ip, TimeSpan duration, RateScope scope = RateScope.Public,
            bool isTrueBan = false, string reasonCode = "MANUAL_BAN")
        {
            if (!IpUtils.TryNormalizeIp(ip, out var normalized) || duration <= TimeSpan.Zero) return false;
            await InitializeAsync();
            await using var db = await _dbf.CreateDbContextAsync();
            var now = _clock.GetUtcNow();
            await AddBanAsync(db, new Ban
            {
                Ip = normalized, Scope = scope, Type = isTrueBan ? BanType.True : BanType.Soft,
                IsTrueBan = isTrueBan, ReasonCode = reasonCode, CreatedUtc = now, ExpiresUtc = now.Add(duration)
            }, cacheOnly: false);
            return true;
        }

        public async Task<bool> BanIpv6PrefixAsync(string ipv6Prefix64, TimeSpan duration,
            RateScope scope = RateScope.Gateway, bool isTrueBan = false, string reasonCode = "MANUAL_PREFIX_BAN")
        {
            if (!IpUtils.TryNormalizeIpv6Prefix64(ipv6Prefix64, out var prefix) || duration <= TimeSpan.Zero) return false;
            await InitializeAsync();
            await using var db = await _dbf.CreateDbContextAsync();
            var now = _clock.GetUtcNow();
            await AddBanAsync(db, new Ban
            {
                IpV6Prefix = prefix, Scope = scope, Type = isTrueBan ? BanType.True : BanType.Soft,
                IsTrueBan = isTrueBan, ReasonCode = reasonCode, CreatedUtc = now, ExpiresUtc = now.Add(duration)
            }, cacheOnly: false);
            return true;
        }

        public async Task<(IReadOnlyList<BanDto> Items, int Total)> GetBansAsync(int page, int pageSize,
            string? ipFilter = null, string? ipv6PrefixFilter = null, BanScopeFilter? scope = null,
            bool? isTrueBan = null, DateTimeOffset? createdFrom = null, DateTimeOffset? createdTo = null)
        {
            await using var db = await _dbf.CreateDbContextAsync();
            var query = db.Bans.AsNoTracking();
            if (!string.IsNullOrWhiteSpace(ipFilter))
            {
                var aliases = IpAliases(ipFilter);
                query = query.Where(x => aliases.Contains(x.Ip!));
            }
            if (!string.IsNullOrWhiteSpace(ipv6PrefixFilter))
            {
                var prefix = IpUtils.TryNormalizeIpv6Prefix64(ipv6PrefixFilter, out var p) ? p : ipv6PrefixFilter;
                query = query.Where(x => x.IpV6Prefix == prefix);
            }
            if (scope.HasValue) query = query.Where(x => x.Scope == (RateScope)scope.Value);
            if (isTrueBan.HasValue) query = query.Where(x => x.IsTrueBan == isTrueBan.Value);
            if (createdFrom.HasValue) query = query.Where(x => x.CreatedUtc >= createdFrom.Value);
            if (createdTo.HasValue) query = query.Where(x => x.CreatedUtc <= createdTo.Value);
            var total = await query.CountAsync();
            pageSize = Math.Clamp(pageSize, 1, 1000);
            var items = await query.OrderByDescending(x => x.CreatedUtc)
                .Skip((Math.Max(1, page) - 1) * pageSize).Take(pageSize)
                .Select(x => new BanDto
                {
                    Id = x.Id, Ip = x.Ip, Ipv6Prefix = x.IpV6Prefix, Scope = x.Scope,
                    IsTrueBan = x.IsTrueBan, ReasonCode = x.ReasonCode, CreatedUtc = x.CreatedUtc, ExpiresUtc = x.ExpiresUtc
                }).ToListAsync();
            return (items, total);
        }

        public async Task<bool> UnbanIpAsync(string ip, int resetWindowMinutes = 60,
            bool cooldownWhitelist = false, TimeSpan? cooldown = null, bool alsoClearPrefixBan = false)
        {
            if (!IpUtils.TryNormalizeIp(ip, out var normalized)) return false;
            await InitializeAsync();
            var aliases = IpAliases(ip);
            var now = _clock.GetUtcNow();
            var cutoff = TimeUtils.MinuteBucketUtc(now.AddMinutes(-Math.Max(0, resetWindowMinutes)));
            await _writes.WaitAsync();
            try
            {
                await using var db = await _dbf.CreateDbContextAsync();
                await using var tx = await db.Database.BeginTransactionAsync();
                var removed = await db.Bans.Where(x => aliases.Contains(x.Ip!)).ExecuteDeleteAsync();
                if (alsoClearPrefixBan && IpUtils.TryGetIpv6Prefix64(normalized, out var prefix))
                    removed += await db.Bans.Where(x => x.IpV6Prefix == prefix).ExecuteDeleteAsync();
                await db.IpMinuteCounters.Where(x => aliases.Contains(x.Ip) && x.MinuteBucket.CompareTo(cutoff) >= 0).ExecuteDeleteAsync();
                if (cooldownWhitelist && cooldown.GetValueOrDefault() > TimeSpan.Zero)
                {
                    db.Whitelists.Add(new Whitelist
                    {
                        Ip = normalized, Reason = "Unban cooldown", CreatedUtc = now,
                        ExpiresUtc = now.Add(cooldown!.Value), Auto = true
                    });
                    await db.SaveChangesAsync();
                }
                await tx.CommitAsync();
                bool cached;
                lock (_stateLock)
                {
                    cached = _banIp.Remove(normalized);
                    ResetRecentActivityLocked(normalized, cutoff);
                }
                await ReloadPoliciesAsync(db, now);
                return removed > 0 || cached;
            }
            finally { _writes.Release(); }
        }

        public async Task<bool> UnbanIpv6PrefixAsync(string ipv6Prefix)
        {
            if (!IpUtils.TryNormalizeIpv6Prefix64(ipv6Prefix, out var prefix)) return false;
            await InitializeAsync();
            await _writes.WaitAsync();
            try
            {
                await using var db = await _dbf.CreateDbContextAsync();
                var rows = await db.Bans.Where(x => x.IpV6Prefix != null).ToListAsync();
                var matches = rows.Where(x => IpUtils.TryNormalizeIpv6Prefix64(x.IpV6Prefix, out var p) && p == prefix).ToArray();
                db.Bans.RemoveRange(matches);
                await db.SaveChangesAsync();
                bool cached;
                lock (_stateLock) cached = _banPrefix.Remove(prefix);
                await ReloadPoliciesAsync(db, _clock.GetUtcNow());
                return matches.Length > 0 || cached;
            }
            finally { _writes.Release(); }
        }

        public async Task<bool> UnbanByIdAsync(Guid banId, int resetWindowMinutes = 60)
        {
            await InitializeAsync();
            await _writes.WaitAsync();
            try
            {
                await using var db = await _dbf.CreateDbContextAsync();
                var ban = await db.Bans.FindAsync(banId);
                if (ban is null) return false;
                var now = _clock.GetUtcNow();
                var cutoff = TimeUtils.MinuteBucketUtc(now.AddMinutes(-Math.Max(0, resetWindowMinutes)));
                await using var tx = await db.Database.BeginTransactionAsync();
                db.Bans.Remove(ban);
                await db.SaveChangesAsync();
                if (IpUtils.TryNormalizeIp(ban.Ip, out var ip))
                {
                    var aliases = IpAliases(ban.Ip!);
                    await db.IpMinuteCounters.Where(x => aliases.Contains(x.Ip) && x.MinuteBucket.CompareTo(cutoff) >= 0).ExecuteDeleteAsync();
                }
                await tx.CommitAsync();
                if (IpUtils.TryNormalizeIp(ban.Ip, out ip))
                    lock (_stateLock) ResetRecentActivityLocked(ip, cutoff);
                // Other active rows for this address/prefix must continue to apply.
                await ReloadPoliciesAsync(db, now);
                return true;
            }
            finally { _writes.Release(); }
        }

        public Task<bool> AddWhitelistIpAsync(string ip, string? reason = null, DateTimeOffset? expiresUtc = null, bool auto = false)
            => IpUtils.TryNormalizeIp(ip, out var normalized)
                ? UpsertWhitelistAsync(normalized, false, reason, expiresUtc, auto) : Task.FromResult(false);

        public Task<bool> AddWhitelistIpv6PrefixAsync(string ipv6Prefix, string? reason = null, DateTimeOffset? expiresUtc = null, bool auto = false)
            => IpUtils.TryNormalizeIpv6Prefix64(ipv6Prefix, out var prefix)
                ? UpsertWhitelistAsync(prefix, true, reason, expiresUtc, auto) : Task.FromResult(false);

        private async Task<bool> UpsertWhitelistAsync(string key, bool prefix, string? reason, DateTimeOffset? expiry, bool auto)
        {
            await InitializeAsync();
            await _writes.WaitAsync();
            try
            {
                await using var db = await _dbf.CreateDbContextAsync();
                var rows = await db.Whitelists.Where(x => prefix ? x.Ipv6Prefix != null : x.Ip != null).ToListAsync();
                var matches = rows.Where(x => WhitelistKey(x, prefix) == key).ToArray();
                var row = matches.FirstOrDefault();
                if (row is null)
                {
                    row = new Whitelist { CreatedUtc = _clock.GetUtcNow() };
                    db.Whitelists.Add(row);
                }
                if (prefix) row.Ipv6Prefix = key; else row.Ip = key;
                row.ExpiresUtc = expiry;
                row.Reason = reason;
                row.Auto = auto;
                db.Whitelists.RemoveRange(matches.Skip(1));
                await db.SaveChangesAsync();
                await ReloadPoliciesAsync(db, _clock.GetUtcNow());
                return true;
            }
            finally { _writes.Release(); }
        }

        public Task<bool> RemoveWhitelistIpAsync(string ip)
            => IpUtils.TryNormalizeIp(ip, out var normalized) ? RemoveWhitelistAsync(normalized, false) : Task.FromResult(false);

        public Task<bool> RemoveWhitelistIpv6PrefixAsync(string ipv6Prefix)
            => IpUtils.TryNormalizeIpv6Prefix64(ipv6Prefix, out var prefix) ? RemoveWhitelistAsync(prefix, true) : Task.FromResult(false);

        private async Task<bool> RemoveWhitelistAsync(string key, bool prefix)
        {
            await InitializeAsync();
            await _writes.WaitAsync();
            try
            {
                await using var db = await _dbf.CreateDbContextAsync();
                var rows = await db.Whitelists.Where(x => prefix ? x.Ipv6Prefix != null : x.Ip != null).ToListAsync();
                var matches = rows.Where(x => WhitelistKey(x, prefix) == key).ToArray();
                db.Whitelists.RemoveRange(matches);
                await db.SaveChangesAsync();
                bool cached;
                lock (_stateLock) cached = (prefix ? _whitelistPrefixes : _whitelistIps).Remove(key);
                await ReloadPoliciesAsync(db, _clock.GetUtcNow());
                return matches.Length > 0 || cached;
            }
            finally { _writes.Release(); }
        }

        public async Task<bool> IsWhitelistedAsync(string ip)
        {
            await InitializeAsync();
            if (!IpUtils.TryNormalizeIp(ip, out var normalized)) return false;
            lock (_stateLock) return ActiveWhitelistLocked(_whitelistIps, normalized, _clock.GetUtcNow());
        }

        public async Task<bool> IsWhitelistedPrefixAsync(string ipv6Prefix)
        {
            await InitializeAsync();
            if (!IpUtils.TryNormalizeIpv6Prefix64(ipv6Prefix, out var prefix)) return false;
            lock (_stateLock) return ActiveWhitelistLocked(_whitelistPrefixes, prefix, _clock.GetUtcNow());
        }

        public async Task FlushAsync(CancellationToken cancellationToken = default)
        {
            await InitializeAsync(cancellationToken);
            await _writes.WaitAsync(cancellationToken);
            try
            {
                KeyValuePair<(string Ip, string Minute), CounterValues>[] ipSnapshot;
                KeyValuePair<string, int>[] globalSnapshot;
                lock (_stateLock)
                {
                    ipSnapshot = _ipMinute.Where(x => x.Value.Pending != default)
                        .Select(x => KeyValuePair.Create(x.Key, x.Value.Pending)).ToArray();
                    globalSnapshot = _globalMinute.Where(x => x.Value.Pending != 0)
                        .Select(x => KeyValuePair.Create(x.Key, x.Value.Pending)).ToArray();
                }
                if (ipSnapshot.Length > 0 || globalSnapshot.Length > 0)
                {
                    await using var db = await _dbf.CreateDbContextAsync(cancellationToken);
                    await using var tx = await db.Database.BeginTransactionAsync(cancellationToken);
                    foreach (var ((ip, minute), delta) in ipSnapshot)
                    {
                        var row = await db.IpMinuteCounters.FindAsync([ip, minute], cancellationToken);
                        if (row is null)
                        {
                            row = new IpMinuteCounter { Ip = ip, MinuteBucket = minute, Scope = RateScope.Global };
                            db.IpMinuteCounters.Add(row);
                        }
                        row.PublicCalls += delta.PublicCalls;
                        row.AdminBadKeyCalls += delta.AdminBadKeyCalls;
                        row.AdminGoodKeyCalls += delta.AdminGoodKeyCalls;
                        row.GatewayCalls += delta.GatewayCalls;
                        row.GatewayOverageUsed += delta.GatewayOverageUsed;
                    }
                    foreach (var (minute, delta) in globalSnapshot)
                    {
                        var row = await db.GlobalMinuteCounters.FindAsync([minute], cancellationToken);
                        if (row is null)
                        {
                            row = new GlobalMinuteCounter { MinuteBucket = minute };
                            db.GlobalMinuteCounters.Add(row);
                        }
                        row.TotalCalls += delta;
                    }
                    await db.SaveChangesAsync(cancellationToken);
                    await tx.CommitAsync(cancellationToken);
                    lock (_stateLock)
                    {
                        foreach (var (key, delta) in ipSnapshot) _ipMinute[key].Persisted += delta;
                        foreach (var (key, delta) in globalSnapshot) _globalMinute[key].PersistedCalls += delta;
                    }
                }
                lock (_stateLock) CleanupLocked(_clock.GetUtcNow());
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                // Nothing is acknowledged until commit. A later attempt retries the same
                // delta plus any new calls; enforcement totals are unaffected either way.
                _log.LogError(ex, "RateLimiter flush failed; retaining uncommitted counters for retry");
            }
            finally { _writes.Release(); }
        }

        internal async Task ApplyPragmasAsync(RateLimiterDbContext db)
        {
            await db.Database.ExecuteSqlRawAsync("PRAGMA journal_mode=WAL;");
            await db.Database.ExecuteSqlRawAsync("PRAGMA synchronous=NORMAL;");
            await db.Database.ExecuteSqlRawAsync("PRAGMA temp_store=MEMORY;");
        }

        internal async Task AddBanAsync(RateLimiterDbContext db, Ban ban, bool cacheOnly)
        {
            await InitializeAsync();
            if (IpUtils.TryNormalizeIp(ban.Ip, out var ip)) ban.Ip = ip;
            if (IpUtils.TryNormalizeIpv6Prefix64(ban.IpV6Prefix, out var prefix)) ban.IpV6Prefix = prefix;
            if (cacheOnly)
            {
                lock (_stateLock) CacheBanLocked(ban);
                return;
            }
            await _writes.WaitAsync();
            try
            {
                db.Bans.Add(ban);
                await db.SaveChangesAsync();
                lock (_stateLock) CacheBanLocked(ban);
            }
            finally { _writes.Release(); }
        }

        internal int GetGlobalLastHourTotal(DateTimeOffset now)
        {
            EnsureInitialized();
            lock (_stateLock) return GlobalLastHourLocked(now);
        }

        internal (int MinuteCount, int HourOverageUsed) GetGatewayUsage(string ip, DateTimeOffset now, int freePerMinute)
        {
            EnsureInitialized();
            ip = NormalizeRequired(ip);
            lock (_stateLock) return GatewayUsageLocked(ip, now);
        }

        internal int GetAdminBadKeyCalls(string ip, DateTimeOffset now)
        {
            EnsureInitialized();
            ip = NormalizeRequired(ip);
            lock (_stateLock) return GetAdminFailuresLocked(ip, now);
        }

        internal bool TryAcquireGateway(string ip, DateTimeOffset now, int freePerMinute, int hourlyOverage, HttpContext? context = null)
        {
            EnsureInitialized();
            ip = NormalizeRequired(ip);
            lock (_stateLock)
            {
                MaybeCleanupLocked(now);
                var usage = GatewayUsageLocked(ip, now);
                // HourOverageUsed already includes this minute. Subtracting this minute's
                // overage again cuts the configured allowance roughly in half.
                if (usage.MinuteCount >= Math.Max(0, freePerMinute) && usage.HourOverageUsed >= Math.Max(0, hourlyOverage))
                    return false;
                IncrementGatewayLocked(ip, now, freePerMinute, context);
                return true;
            }
        }

        internal bool TryAcquirePublic(string ip, DateTimeOffset now, HttpContext? context = null)
        {
            EnsureInitialized();
            ip = NormalizeRequired(ip);
            lock (_stateLock)
            {
                MaybeCleanupLocked(now);
                var global = GlobalLastHourLocked(now);
                var limit = _opt.Value.Public.PerIpPerMinute;
                foreach (var (threshold, perMinute) in _opt.Value.Public.GlobalTiers.OrderBy(x => x.Threshold))
                    if (global >= threshold) limit = perMinute;
                var acc = GetMinuteLocked(ip, TimeUtils.MinuteBucketUtc(now));
                if (acc.Total.PublicCalls >= Math.Max(0, limit)) return false;
                acc.Total += new CounterValues(PublicCalls: 1);
                CountGlobalLocked(now, context);
                return true;
            }
        }

        internal void IncGateway(string ip, DateTimeOffset now, int freePerMinute, ref int overageUsed)
        {
            EnsureInitialized();
            ip = NormalizeRequired(ip);
            lock (_stateLock)
            {
                MaybeCleanupLocked(now);
                IncrementGatewayLocked(ip, now, freePerMinute, null);
                overageUsed = GetMinuteLocked(ip, TimeUtils.MinuteBucketUtc(now)).Total.GatewayOverageUsed;
            }
        }

        internal async Task<bool> IsInGraceAsync(string ip, string keyHash)
        {
            ip = NormalizeRequired(ip);
            await using var db = await _dbf.CreateDbContextAsync();
            var pair = await db.GracePairs.FindAsync(ip, keyHash);
            return pair is not null && pair.ExpiresUtc > _clock.GetUtcNow();
        }

        internal async Task TrackTlsChurnAsync(HttpContext context)
        {
            if (!_opt.Value.TlsChurn.Enabled || context.Connection.RemoteIpAddress is null) return;
            await InitializeAsync();
            var ip = IpUtils.GetClientIpString(context);
            var connection = context.Connection.Id;
            if (string.IsNullOrEmpty(connection)) connection = $"request:{Interlocked.Increment(ref _fallbackConnectionId)}";
            var now = _clock.GetUtcNow();
            var second = now.ToUnixTimeSeconds();
            bool shouldBan;
            lock (_stateLock)
            {
                MaybeCleanupLocked(now);
                if (!_connIdsByIp.TryGetValue(ip, out var connections))
                    _connIdsByIp[ip] = connections = new(StringComparer.Ordinal);
                var isNew = !connections.ContainsKey(connection);
                connections[connection] = now;
                _churnSec.TryGetValue((ip, second), out var current);
                _churnSec[(ip, second)] = (current.NewConnections + (isNew ? 1 : 0), current.Requests + 1);
                var window = Math.Max(1, _opt.Value.TlsChurn.ObserveSeconds);
                var newConnections = 0;
                var requests = 0;
                for (var i = 0; i < window; i++)
                    if (_churnSec.TryGetValue((ip, second - i), out var count))
                    { newConnections += count.NewConnections; requests += count.Requests; }
                shouldBan = newConnections > _opt.Value.TlsChurn.NewConnectionsPerSec * window
                    && (double)requests / Math.Max(1, newConnections) <= _opt.Value.TlsChurn.MinReqPerConn;
            }
            if (shouldBan && !IsBanned(ip))
                await BanIpAsync(ip, TimeSpan.FromMinutes(15), RateScope.Gateway, reasonCode: "TLS_CONNECTION_CHURN");
        }

        private MinuteAccumulator GetMinuteLocked(string ip, string minute)
        {
            if (!_ipMinute.TryGetValue((ip, minute), out var value))
                _ipMinute[(ip, minute)] = value = new MinuteAccumulator();
            return value;
        }

        private void CountGlobalLocked(DateTimeOffset now, HttpContext? context)
        {
            if (context is not null && !MarkOnce(context, GlobalRecorded)) return;
            var minute = TimeUtils.MinuteBucketUtc(now);
            if (!_globalMinute.TryGetValue(minute, out var value)) _globalMinute[minute] = value = new GlobalAccumulator();
            value.TotalCalls++;
        }

        private static bool MarkOnce(HttpContext context, object marker)
        {
            if (context.Items.ContainsKey(marker)) return false;
            context.Items[marker] = true;
            return true;
        }

        private void IncrementGatewayLocked(string ip, DateTimeOffset now, int free, HttpContext? context)
        {
            var acc = GetMinuteLocked(ip, TimeUtils.MinuteBucketUtc(now));
            acc.Total += new CounterValues(GatewayCalls: 1,
                GatewayOverageUsed: acc.Total.GatewayCalls >= Math.Max(0, free) ? 1 : 0);
            CountGlobalLocked(now, context);
        }

        private (int MinuteCount, int HourOverageUsed) GatewayUsageLocked(string ip, DateTimeOffset now)
        {
            var minute = 0;
            var overage = 0;
            for (var i = 0; i < 60; i++)
                if (_ipMinute.TryGetValue((ip, TimeUtils.MinuteBucketUtc(now.AddMinutes(-i))), out var value))
                {
                    if (i == 0) minute = value.Total.GatewayCalls;
                    overage += value.Total.GatewayOverageUsed;
                }
            return (minute, overage);
        }

        private int GlobalLastHourLocked(DateTimeOffset now)
        {
            var total = 0;
            for (var i = 0; i < 60; i++)
                if (_globalMinute.TryGetValue(TimeUtils.MinuteBucketUtc(now.AddMinutes(-i)), out var value)) total += value.TotalCalls;
            return total;
        }

        private int GetAdminFailuresLocked(string ip, DateTimeOffset now)
        {
            var total = 0;
            for (var i = 0; i <= 24 * 60; i++)
                if (_ipMinute.TryGetValue((ip, TimeUtils.MinuteBucketUtc(now.AddMinutes(-i))), out var value))
                    total += value.Total.AdminBadKeyCalls;
            return total;
        }

        private async Task ReloadPoliciesAsync(RateLimiterDbContext db, DateTimeOffset now, CancellationToken cancellationToken = default)
        {
            var bans = await db.Bans.AsNoTracking().Where(x => x.ExpiresUtc > now).ToListAsync(cancellationToken);
            var whitelist = await db.Whitelists.AsNoTracking().Where(x => x.ExpiresUtc == null || x.ExpiresUtc > now).ToListAsync(cancellationToken);
            lock (_stateLock)
            {
                _banIp.Clear();
                _banPrefix.Clear();
                _whitelistIps.Clear();
                _whitelistPrefixes.Clear();
                foreach (var ban in bans) CacheBanLocked(ban);
                foreach (var row in whitelist)
                {
                    if (IpUtils.TryNormalizeIp(row.Ip, out var ip)) MergeWhitelistLocked(_whitelistIps, ip, row.ExpiresUtc);
                    if (IpUtils.TryNormalizeIpv6Prefix64(row.Ipv6Prefix, out var prefix)) MergeWhitelistLocked(_whitelistPrefixes, prefix, row.ExpiresUtc);
                }
            }
        }

        private void CacheBanLocked(Ban ban)
        {
            if (IpUtils.TryNormalizeIp(ban.Ip, out var ip))
                _banIp[ip] = _banIp.TryGetValue(ip, out var expires) && expires > ban.ExpiresUtc ? expires : ban.ExpiresUtc;
            if (IpUtils.TryNormalizeIpv6Prefix64(ban.IpV6Prefix, out var prefix))
                _banPrefix[prefix] = _banPrefix.TryGetValue(prefix, out var expires) && expires > ban.ExpiresUtc ? expires : ban.ExpiresUtc;
        }

        private static void MergeWhitelistLocked(Dictionary<string, DateTimeOffset?> values, string key, DateTimeOffset? expires)
        {
            if (!values.TryGetValue(key, out var current)) values[key] = expires;
            else if (current.HasValue && (!expires.HasValue || expires.Value > current.Value)) values[key] = expires;
        }

        private bool IsWhitelistedLocked(string ip, DateTimeOffset now)
            => ActiveWhitelistLocked(_whitelistIps, ip, now)
                || (IpUtils.TryGetIpv6Prefix64(ip, out var prefix) && ActiveWhitelistLocked(_whitelistPrefixes, prefix, now));

        private static bool ActiveWhitelistLocked(Dictionary<string, DateTimeOffset?> values, string key, DateTimeOffset now)
        {
            if (!values.TryGetValue(key, out var expiry)) return false;
            if (!expiry.HasValue || expiry > now) return true;
            values.Remove(key);
            return false;
        }

        private static bool TryActiveBanLocked(Dictionary<string, DateTimeOffset> values, string key, DateTimeOffset now)
        {
            if (!values.TryGetValue(key, out var expiry)) return false;
            if (expiry > now) return true;
            values.Remove(key);
            return false;
        }

        private static string? WhitelistKey(Whitelist row, bool prefix)
            => prefix
                ? (IpUtils.TryNormalizeIpv6Prefix64(row.Ipv6Prefix, out var p) ? p : null)
                : (IpUtils.TryNormalizeIp(row.Ip, out var ip) ? ip : null);

        private static string NormalizeRequired(string ip)
            => IpUtils.TryNormalizeIp(ip, out var value) ? value : throw new ArgumentException("Invalid IP address.", nameof(ip));

        private static string[] IpAliases(string ip)
        {
            if (!IpUtils.TryNormalizeIp(ip, out var normalized)) return [ip.Trim()];
            var address = IPAddress.Parse(normalized);
            return new[] { ip.Trim(), normalized, address.MapToIPv6().ToString() }.Distinct(StringComparer.Ordinal).ToArray();
        }

        private void ResetRecentActivityLocked(string ip, string cutoff)
        {
            foreach (var key in _ipMinute.Keys.Where(x => x.Ip == ip && string.CompareOrdinal(x.Minute, cutoff) >= 0).ToArray())
                _ipMinute.Remove(key);
            _connIdsByIp.Remove(ip);
            foreach (var key in _churnSec.Keys.Where(x => x.Ip == ip).ToArray()) _churnSec.Remove(key);
        }

        private void MaybeCleanupLocked(DateTimeOffset now)
        {
            if (now >= _nextCleanup) CleanupLocked(now);
        }

        private void CleanupLocked(DateTimeOffset now)
        {
            var hour = TimeUtils.MinuteBucketUtc(now.AddMinutes(-59));
            var day = TimeUtils.MinuteBucketUtc(now.AddHours(-24));
            foreach (var (key, value) in _ipMinute.ToArray())
            {
                var expired = string.CompareOrdinal(key.Minute, hour) < 0
                    && (value.Total.AdminBadKeyCalls == 0 || string.CompareOrdinal(key.Minute, day) < 0);
                // During an outage, dirty historical buckets remain until successfully
                // stored. Healthy persistence bounds live windows to 1h / 24h.
                if (expired && value.Pending == default) _ipMinute.Remove(key);
            }
            foreach (var (minute, value) in _globalMinute.ToArray())
                if (string.CompareOrdinal(minute, hour) < 0 && value.Pending == 0) _globalMinute.Remove(minute);
            foreach (var (ip, expiry) in _banIp.ToArray()) if (expiry <= now) _banIp.Remove(ip);
            foreach (var (prefix, expiry) in _banPrefix.ToArray()) if (expiry <= now) _banPrefix.Remove(prefix);
            foreach (var (ip, expiry) in _whitelistIps.ToArray()) if (expiry <= now) _whitelistIps.Remove(ip);
            foreach (var (prefix, expiry) in _whitelistPrefixes.ToArray()) if (expiry <= now) _whitelistPrefixes.Remove(prefix);
            foreach (var (key, expiry) in _graceRefreshAfter.ToArray()) if (expiry <= now) _graceRefreshAfter.Remove(key);
            var churnCutoff = now.ToUnixTimeSeconds() - Math.Max(1, _opt.Value.TlsChurn.ObserveSeconds);
            foreach (var key in _churnSec.Keys.Where(x => x.Second < churnCutoff).ToArray()) _churnSec.Remove(key);
            var connectionCutoff = now.AddSeconds(-Math.Max(60, _opt.Value.TlsChurn.ObserveSeconds * 2));
            foreach (var (ip, connections) in _connIdsByIp.ToArray())
            {
                foreach (var id in connections.Where(x => x.Value <= connectionCutoff).Select(x => x.Key).ToArray()) connections.Remove(id);
                if (connections.Count == 0) _connIdsByIp.Remove(ip);
            }
            _nextCleanup = now.AddMinutes(1);
        }
    }
}
