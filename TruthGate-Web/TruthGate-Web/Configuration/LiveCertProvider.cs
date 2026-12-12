using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using TruthGate_Web.Models;
using System.Security.Cryptography.X509Certificates;
using TruthGate_Web.Services;

namespace TruthGate_Web.Configuration
{
    public enum SslDecisionKind
    {
        SelfSigned,
        NoneFailTls,
        RealIfPresent
    }

    public interface IAcmeIssuerLabel
    {
        string Label { get; }
    }

    public readonly record struct SslDecision(SslDecisionKind Kind);

    public sealed record CertificateLifecycleStatus(
        string Host,
        CertificateState State,
        DateTimeOffset? NotBefore,
        DateTimeOffset? NotAfter,
        bool CurrentlyServable,
        bool IssuanceInFlight,
        int FailureCount,
        DateTimeOffset? NextRetry,
        DateTimeOffset? LastSuccessfulIssuance,
        string? LastError);

    public sealed class LiveCertProvider
    {
        private static readonly TimeSpan RenewalWindow = TimeSpan.FromDays(30);

        private readonly SemaphoreSlim _throttle = new(2);
        private readonly object _admissionLock = new();
        private readonly object _policyLock = new();
        private readonly int _maxPendingIssuance;
        private readonly HashSet<string> _managementHosts;
        private readonly ConcurrentDictionary<string, IssuanceFlight> _inflight =
            new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, RetryState> _cooldown =
            new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, CachedCertificate> _issuedCache =
            new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, CertificateLifecycleStatus> _status =
            new(StringComparer.OrdinalIgnoreCase);

        private readonly SelfSignedCertCache _self;
        private readonly ICertificateStore _store;
        private readonly IAcmeIssuer _acme;
        private readonly IConfigService _config;
        private readonly ILogger<LiveCertProvider>? _log;
        private readonly string _acmeLabel;
        private readonly TimeProvider _timeProvider;
        private HostPolicy? _hostPolicy;
        private CertificateBundle? _fallbackBundle;

        private sealed record CachedCertificate(CertificateBundle Bundle, string? StoreVersion);

        private sealed class IssuanceFlight(CancellationToken cancellationToken)
        {
            public CancellationToken CallerCancellation { get; } = cancellationToken;
            public CancellationTokenSource Cancellation { get; } = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            public TaskCompletionSource Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        private sealed record HostPolicy(
            long? Version,
            Dictionary<string, SslDecisionKind> Domains,
            HashSet<string> IpnsHosts,
            HashSet<string> DesiredHosts);

        public int PendingIssuanceCount => _inflight.Count;
        public int MaxPendingIssuance => _maxPendingIssuance;

        private readonly record struct RetryState(
            DateTimeOffset Until,
            int Failures,
            string LastError);

        public LiveCertProvider(
            SelfSignedCertCache self,
            ICertificateStore store,
            IAcmeIssuer acme,
            IConfigService config,
            ILogger<LiveCertProvider>? log = null,
            TimeProvider? timeProvider = null,
            int maxPendingIssuance = 64,
            IReadOnlyCollection<string>? managementHosts = null)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxPendingIssuance);
            _maxPendingIssuance = maxPendingIssuance;
            _managementHosts = (managementHosts ?? [])
                .Select(CertificateInspector.NormalizeHost)
                .Where(IsDnsName)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            _self = self;
            _store = store;
            _acme = acme;
            _config = config;
            _log = log;
            _timeProvider = timeProvider ?? TimeProvider.System;
            _acmeLabel = (acme as IAcmeIssuerLabel)?.Label ?? "unknown";
        }

        public X509Certificate2 GetSelfSigned() => _self.Get();

        /// <summary>Returns a complete, cached TLS context for this exact SNI name.</summary>
        public SslStreamCertificateContext GetServerCertificateContext(string? serverName)
        {
            var key = CertificateInspector.NormalizeHost(serverName ?? string.Empty);
            if (key.Length != 0 && !IPAddress.TryParse(key, out _) && IsAuthorized(key))
            {
                var bundle = TryLoadIssuedBundle(key);
                if (bundle is not null)
                    return bundle.Context;
                TryQueueIssueIfMissing(key);
            }

            var fallback = _self.Get();
            var current = Volatile.Read(ref _fallbackBundle);
            if (current is not null && ReferenceEquals(current.Certificate, fallback))
                return current.Context;
            lock (_policyLock)
            {
                current = _fallbackBundle;
                if (current is null || !ReferenceEquals(current.Certificate, fallback))
                    Volatile.Write(ref _fallbackBundle, current = new CertificateBundle(fallback));
            }
            return current.Context;
        }

        public X509Certificate2? TryLoadIssued(string exactHostKey)
            => TryLoadIssuedBundle(exactHostKey)?.Certificate;

        public CertificateBundle? TryLoadIssuedBundle(string exactHostKey)
        {
            var key = CertificateInspector.NormalizeHost(exactHostKey);
            if (key.Length == 0 || !IsAuthorized(key) || !_issuedCache.TryGetValue(key, out var cached))
                return null;

            var inspection = Inspect(cached.Bundle, key);
            if (inspection.CanServe)
            {
                UpdateStatus(key, inspection, currentlyServable: true, lastError: null);
                return cached.Bundle;
            }

            _issuedCache.TryRemove(key, out _);
            UpdateStatus(key, inspection, currentlyServable: false, lastError: inspection.Detail);
            return null;
        }

        public async Task WarmCacheAsync(string exactHostKey, CancellationToken ct = default)
        {
            var key = CertificateInspector.NormalizeHost(exactHostKey);
            if (key.Length == 0 || !IsAuthorized(key))
                return;
            var (_, inspection) = await LoadAndInspectAsync(key, quarantineCorrupt: true, ct)
                .ConfigureAwait(false);
            UpdateStatus(key, inspection, inspection.CanServe,
                inspection.CanServe ? null : inspection.Detail);
        }

        public Task ReconcileAsync(string exactHostKey, CancellationToken ct = default)
        {
            var (task, _) = GetOrStartReconciliation(exactHostKey, ct);
            return task;
        }

        public bool TryQueueIssueIfMissing(string exactHostKey)
        {
            var (_, started) = GetOrStartReconciliation(exactHostKey, CancellationToken.None);
            return started;
        }

        public void QueueIssueIfMissing(string host) => TryQueueIssueIfMissing(host);

        public bool IsInFlight(string host)
        {
            var key = CertificateInspector.NormalizeHost(host);
            return key.Length != 0 && _inflight.ContainsKey(key);
        }

        public IReadOnlyCollection<CertificateLifecycleStatus> GetStatusSnapshot()
        {
            var desired = GetHostPolicy().DesiredHosts;
            return _status.Values.Where(status => desired.Contains(status.Host))
                .OrderBy(status => status.Host, StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }

        public object GetCooldownSnapshot(string host)
        {
            var key = CertificateInspector.NormalizeHost(host);
            if (_cooldown.TryGetValue(key, out var retry))
            {
                return new
                {
                    host = key,
                    coolingDown = _timeProvider.GetUtcNow() < retry.Until,
                    until = retry.Until,
                    failures = retry.Failures,
                    lastError = retry.LastError
                };
            }

            return new { host = key, coolingDown = false, failures = 0 };
        }

        private (Task Task, bool Started) GetOrStartReconciliation(
            string exactHostKey,
            CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var key = CertificateInspector.NormalizeHost(exactHostKey);
            if (key.Length == 0 || !IsAuthorized(key))
                return (Task.CompletedTask, false);

            IssuanceFlight flight;
            lock (_admissionLock)
            {
                if (_inflight.TryGetValue(key, out var existing))
                    return (existing.Completion.Task, false);
                if (_cooldown.TryGetValue(key, out var retry) && _timeProvider.GetUtcNow() < retry.Until)
                    return (Task.CompletedTask, false);
                // Count both running and waiting work. Invalid names never allocate
                // a task, per-host retry entry or certificate status.
                if (_inflight.Count >= _maxPendingIssuance)
                    return (Task.CompletedTask, false);
                flight = new IssuanceFlight(ct);
                _inflight[key] = flight;
            }
            _ = RunFlightAsync(key, flight);
            return (flight.Completion.Task, true);
        }

        private async Task RunFlightAsync(string key, IssuanceFlight flight)
        {
            Exception? failure = null;
            var cancellationToken = flight.Cancellation.Token;
            try
            {
                await ReconcileCoreAsync(key, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) { failure = ex; }
            finally
            {
                lock (_admissionLock)
                {
                    if (_inflight.TryGetValue(key, out var current) && ReferenceEquals(current, flight))
                        _inflight.TryRemove(key, out _);
                    flight.Cancellation.Dispose();
                }
                RefreshInFlightStatus(key, false);
            }

            if (failure is OperationCanceledException && cancellationToken.IsCancellationRequested)
            {
                if (flight.CallerCancellation.IsCancellationRequested)
                    flight.Completion.TrySetCanceled(flight.CallerCancellation);
                else
                    // Removing a host is a completed no-op, not a failure of the
                    // entire background reconciliation pass waiting on this task.
                    flight.Completion.TrySetResult();
            }
            else if (failure is not null)
                flight.Completion.TrySetException(failure);
            else
                flight.Completion.TrySetResult();
        }

        private async Task ReconcileCoreAsync(string key, CancellationToken ct)
        {
            _issuedCache.TryGetValue(key, out var previous);
            var lastKnownServable = previous?.Bundle;

            try
            {
                if (!IsAuthorized(key))
                    return;
                var (existing, inspection) = await LoadAndInspectAsync(
                    key,
                    quarantineCorrupt: true,
                    ct).ConfigureAwait(false);

                if (inspection.CanServe)
                    lastKnownServable = existing;

                UpdateStatus(
                    key,
                    inspection,
                    currentlyServable: inspection.CanServe,
                    lastError: inspection.CanServe ? null : inspection.Detail);

                if (!inspection.NeedsIssuance)
                {
                    _cooldown.TryRemove(key, out _);
                    return;
                }

                await _throttle.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    // Configuration can change while a permitted host waits its turn.
                    ct.ThrowIfCancellationRequested();
                    if (!IsAuthorized(key))
                        return;
                    var (latest, latestInspection) = await LoadAndInspectAsync(
                        key,
                        quarantineCorrupt: true,
                        ct).ConfigureAwait(false);

                    if (latestInspection.CanServe)
                        lastKnownServable = latest;

                    UpdateStatus(
                        key,
                        latestInspection,
                        currentlyServable: latestInspection.CanServe,
                        lastError: latestInspection.CanServe ? null : latestInspection.Detail);

                    if (!latestInspection.NeedsIssuance)
                    {
                        _cooldown.TryRemove(key, out _);
                        return;
                    }

                    _log?.LogInformation(
                        "[TLS] [{Label}] {State} certificate for {Host}; issuing/renewing",
                        _acmeLabel,
                        latestInspection.State,
                        key);

                    var issued = await _acme.IssueOrRenewBundleAsync(key, ct).ConfigureAwait(false);
                    ct.ThrowIfCancellationRequested();
                    if (!IsAuthorized(key))
                        return;
                    if (issued is null)
                        throw new InvalidOperationException(
                            $"ACME issuer returned no certificate for '{key}'.");

                    var issuedInspection = Inspect(issued, key);

                    if (!issuedInspection.CanServe)
                    {
                        throw new InvalidOperationException(
                            $"ACME returned an unusable certificate for '{key}': " +
                            $"{issuedInspection.State}. {issuedInspection.Detail}");
                    }

                    await _store.SaveBundleAsync(key, issued, ct).ConfigureAwait(false);
                    if (!IsAuthorized(key))
                        return;

                    var (persisted, persistedInspection) = await LoadAndInspectAsync(
                        key,
                        quarantineCorrupt: false,
                        ct,
                        forceReload: true).ConfigureAwait(false);

                    if (persisted is null || !persistedInspection.CanServe)
                    {
                        throw new InvalidOperationException(
                            $"The persisted replacement certificate for '{key}' failed validation: " +
                            $"{persistedInspection.State}. {persistedInspection.Detail}");
                    }

                    if (!IsAuthorized(key))
                        return;
                    _cooldown.TryRemove(key, out _);

                    var now = _timeProvider.GetUtcNow();
                    _status[key] = new CertificateLifecycleStatus(
                        key,
                        persistedInspection.State,
                        persistedInspection.NotBefore,
                        persistedInspection.NotAfter,
                        CurrentlyServable: true,
                        IssuanceInFlight: true,
                        FailureCount: 0,
                        NextRetry: null,
                        LastSuccessfulIssuance: now,
                        LastError: null);

                    _log?.LogInformation(
                        "[TLS] [{Label}] installed certificate for {Host}, valid until {NotAfter}",
                        _acmeLabel,
                        key,
                        persistedInspection.NotAfter);
                }
                finally
                {
                    _throttle.Release();
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                if (!IsAuthorized(key))
                    return;
                if (lastKnownServable is not null && Inspect(lastKnownServable, key).CanServe)
                    _issuedCache[key] = new CachedCertificate(lastKnownServable, StoreVersion: null);
                else
                    _issuedCache.TryRemove(key, out _);

                _log?.LogError(
                    ex,
                    "[TLS] [{Label}] reconciliation failed for {Host}",
                    _acmeLabel,
                    key);

                RegisterFailure(key, ex.Message);
            }
        }

        private CertificateInspection Inspect(CertificateBundle? bundle, string key)
            => CertificateInspector.InspectBundle(bundle, key, _timeProvider.GetUtcNow(), RenewalWindow);

        private async Task<(CertificateBundle? Certificate, CertificateInspection Inspection)>
            LoadAndInspectAsync(
                string key,
                bool quarantineCorrupt,
                CancellationToken ct,
                bool forceReload = false)
        {
            try
            {
                ct.ThrowIfCancellationRequested();
                var versioned = _store as IVersionedCertificateStore;
                var versionBefore = versioned?.GetVersion(key);
                if (!forceReload && versionBefore is not null &&
                    _issuedCache.TryGetValue(key, out var cached) && cached.StoreVersion == versionBefore)
                    return (cached.Bundle, Inspect(cached.Bundle, key));

                var bundle = await _store.LoadBundleAsync(key, ct).ConfigureAwait(false);
                var inspection = Inspect(bundle, key);
                if (inspection.CanServe && bundle is not null && IsAuthorized(key))
                {
                    // Build the complete context off the handshake path. Retired
                    // bundles are not disposed while connections may still reference
                    // their context; X509 handles are reclaimed when references end.
                    _ = bundle.Context;
                    var versionAfter = versioned?.GetVersion(key);
                    _issuedCache[key] = new CachedCertificate(bundle,
                        versionBefore == versionAfter ? versionAfter : null);
                }
                else
                    _issuedCache.TryRemove(key, out _);
                return (bundle, inspection);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _issuedCache.TryRemove(key, out _);
                _log?.LogWarning(ex, "[TLS] Stored certificate for {Host} could not be loaded and will be repaired", key);
                if (quarantineCorrupt && _store is ICertificateStoreMaintenance maintenance)
                {
                    try { await maintenance.QuarantineAsync(key, ex.Message, ct).ConfigureAwait(false); }
                    catch (Exception quarantineException) when (quarantineException is not OperationCanceledException)
                    {
                        _log?.LogWarning(quarantineException, "[TLS] Could not quarantine the broken certificate for {Host}", key);
                    }
                }
                return (null, new CertificateInspection(CertificateState.Corrupt, null, null, ex.Message));
            }
        }

        private void RegisterFailure(string key, string error)
        {
            if (!IsAuthorized(key))
                return;
            var now = _timeProvider.GetUtcNow();
            var retry = _cooldown.AddOrUpdate(
                key,
                _ => new RetryState(now.AddMinutes(1), 1, error),
                (_, previous) =>
                {
                    var failures = Math.Min(previous.Failures + 1, 5);
                    var delay = failures switch
                    {
                        1 => TimeSpan.FromMinutes(1),
                        2 => TimeSpan.FromMinutes(5),
                        3 => TimeSpan.FromMinutes(15),
                        4 => TimeSpan.FromMinutes(30),
                        _ => TimeSpan.FromHours(1)
                    };

                    return new RetryState(now + delay, failures, error);
                });

            var existing = _status.TryGetValue(key, out var status)
                ? status
                : new CertificateLifecycleStatus(
                    key,
                    CertificateState.Missing,
                    null,
                    null,
                    CurrentlyServable: false,
                    IssuanceInFlight: true,
                    FailureCount: 0,
                    NextRetry: null,
                    LastSuccessfulIssuance: null,
                    LastError: null);

            _status[key] = existing with
            {
                IssuanceInFlight = true,
                FailureCount = retry.Failures,
                NextRetry = retry.Until,
                LastError = error
            };

            _log?.LogWarning(
                "[TLS] {Host} retry scheduled for {Until} after {Failures} failure(s)",
                key,
                retry.Until,
                retry.Failures);
        }

        private void UpdateStatus(
            string key,
            CertificateInspection inspection,
            bool currentlyServable,
            string? lastError)
        {
            if (!IsAuthorized(key))
                return;
            var retry = _cooldown.TryGetValue(key, out var existingRetry)
                ? existingRetry
                : (RetryState?)null;

            var previous = _status.TryGetValue(key, out var existing)
                ? existing
                : null;

            _status[key] = new CertificateLifecycleStatus(
                key,
                inspection.State,
                inspection.NotBefore,
                inspection.NotAfter,
                currentlyServable,
                IsInFlight(key),
                retry?.Failures ?? 0,
                retry?.Until,
                previous?.LastSuccessfulIssuance,
                lastError ?? retry?.LastError);
        }

        private void RefreshInFlightStatus(string key, bool inFlight)
        {
            if (!_status.TryGetValue(key, out var existing))
                return;

            _status[key] = existing with { IssuanceInFlight = inFlight };
        }

        public SslDecision DecideForHostIncludingStarish(string host)
        {
            var key = CertificateInspector.NormalizeHost(host);
            var policy = GetHostPolicy();
            if (policy.Domains.TryGetValue(key, out var decision))
                return new SslDecision(decision);
            return new SslDecision(policy.IpnsHosts.Contains(key)
                ? SslDecisionKind.RealIfPresent : SslDecisionKind.SelfSigned);
        }

        public SslDecision DecideForHost(string host)
        {
            var key = CertificateInspector.NormalizeHost(host);
            return new SslDecision(GetHostPolicy().Domains.TryGetValue(key, out var decision)
                ? decision : SslDecisionKind.SelfSigned);
        }

        public IEnumerable<string> EnumerateAuthorizedIpnsHosts()
        {
            var policy = GetHostPolicy();
            return policy.IpnsHosts.Where(policy.DesiredHosts.Contains).ToArray();
        }

        public IReadOnlyCollection<string> EnumerateDesiredHosts()
            => GetHostPolicy().DesiredHosts.ToArray();

        private bool IsAuthorized(string key) => GetHostPolicy().DesiredHosts.Contains(key);

        private HostPolicy GetHostPolicy()
        {
            var version = (_config as IConfigVersionSource)?.Version;
            var policy = Volatile.Read(ref _hostPolicy);
            if (version is not null && policy is not null && policy.Version == version)
                return policy;

            lock (_policyLock)
            {
                version = (_config as IConfigVersionSource)?.Version;
                policy = _hostPolicy;
                if (version is not null && policy is not null && policy.Version == version)
                    return policy;
                policy = BuildHostPolicy(_config.Get(), version);
                Volatile.Write(ref _hostPolicy, policy);
            }
            PruneRemovedHosts();
            return policy;
        }

        private HostPolicy BuildHostPolicy(Config config, long? version)
        {
            var domains = new Dictionary<string, SslDecisionKind>(StringComparer.OrdinalIgnoreCase);
            var ipnsHosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var wildcard = config.IpnsWildCardSubDomain;
            var baseHost = CertificateInspector.NormalizeHost(wildcard?.WildCardSubDomain ?? string.Empty);
            var ipnsEnabled = IsDnsName(baseHost) && bool.TryParse(wildcard?.UseSSL, out var enabled) && enabled;
            foreach (var domain in config.Domains ?? [])
            {
                var host = CertificateInspector.NormalizeHost(domain.Domain ?? string.Empty);
                var useSsl = bool.TryParse(domain.UseSSL, out var ssl) && ssl;
                if (IsDnsName(host))
                    domains.TryAdd(host, useSsl ? SslDecisionKind.RealIfPresent : SslDecisionKind.NoneFailTls);
                if (!ipnsEnabled || !useSsl)
                    continue;
                foreach (var identifier in new[] { domain.IpnsPeerId, domain.IpnsKeyName })
                {
                    var label = CertificateInspector.NormalizeHost(identifier ?? string.Empty);
                    if (IsDnsLabel(label) && label.Length + 1 + baseHost.Length <= 253)
                        ipnsHosts.Add($"{label}.{baseHost}");
                }
            }
            // Management hosts are explicitly allowed for issuance, not content
            // mappings. The configured domain's policy retains precedence if an
            // operator mistakenly lists the same host in both sets.
            foreach (var host in _managementHosts)
                domains.TryAdd(host, SslDecisionKind.RealIfPresent);
            var desired = domains.Where(pair => pair.Value == SslDecisionKind.RealIfPresent)
                .Select(pair => pair.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
            desired.UnionWith(ipnsHosts.Where(host => !domains.TryGetValue(host, out var value) || value == SslDecisionKind.RealIfPresent));
            return new HostPolicy(version, domains, ipnsHosts, desired);
        }

        private static bool IsDnsName(string host)
            => host.Length is > 0 and <= 253 && !IPAddress.TryParse(host, out _) && host.Split('.').All(IsDnsLabel);

        private static bool IsDnsLabel(string label)
            => label.Length is > 0 and <= 63 && label[0] != '-' && label[^1] != '-' &&
               label.All(character => char.IsAsciiLetterOrDigit(character) || character == '-');

        private void PruneRemovedHosts()
        {
            var desired = Volatile.Read(ref _hostPolicy)!.DesiredHosts;
            foreach (var key in _status.Keys.Where(key => !desired.Contains(key)))
                _status.TryRemove(key, out _);
            foreach (var key in _cooldown.Keys.Where(key => !desired.Contains(key)))
                _cooldown.TryRemove(key, out _);
            foreach (var key in _issuedCache.Keys.Where(key => !desired.Contains(key)))
                _issuedCache.TryRemove(key, out _);
            foreach (var flight in _inflight.Where(pair => !desired.Contains(pair.Key)).Select(pair => pair.Value))
            {
                try { flight.Cancellation.Cancel(); }
                catch (ObjectDisposedException) { }
            }
        }
    }
}
