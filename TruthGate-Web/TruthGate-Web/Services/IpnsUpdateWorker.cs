using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using TruthGate_Web.Endpoints;
using TruthGate_Web.Models;
using TruthGate_Web.Utils;

namespace TruthGate_Web.Services
{
    public sealed class IpnsUpdateOptions
    {
        /// <summary>Max number of IPNS entries processed in parallel (different keys).</summary>
        public int MaxConcurrency { get; set; } = 4;

        /// <summary>Minimum time between scheduled runs for the same key. Manual runs ignore this.</summary>
        public TimeSpan ScheduledPerKeyCooldown { get; set; } = TimeSpan.FromMinutes(10);

        /// <summary>Main scheduler wake interval. Concurrency happens inside each pass.</summary>
        public TimeSpan SchedulerInterval { get; set; } = TimeSpan.FromMinutes(30);
    }

    public interface IIpnsUpdateService
    {
        /// <summary>Runs the updater for a single IPNS name now (runs concurrently with others, but serialized for this key).</summary>
        Task RunOnceForAsync(string name, CancellationToken ct = default);

        /// <summary>Runs the updater for all IPNS entries now (up to MaxConcurrency in parallel).</summary>
        Task RunOnceAllAsync(CancellationToken ct = default);

        /// <summary>Applies retroactive KeepOld policy for the given name (e.g., after toggling).</summary>
        Task EnsureKeepOldPolicyAsync(string name, CancellationToken ct = default);
    }

    public sealed class IpnsUpdateWorker : BackgroundService, IIpnsUpdateService
    {
        private readonly IHttpClientFactory _http;
        private readonly IConfigService _config;
        private readonly IMemoryCache _cache;
        private readonly ILogger<IpnsUpdateWorker> _log;
        private readonly IpnsUpdateOptions _opts;
        private readonly IApiKeyProvider _keys;

        private const string ManagedRoot = "/production/pinned";
        private const string StagingRoot = "/production/.staging/ipns";
        private const string TgpPointerFile = "tgp.json";
        private const string LegacyTgpMetaFile = ".tgp-meta.json";

        // concurrency
        private readonly SemaphoreSlim _globalSlots;
        // Register before creating a staging path, so cleanup cannot remove another live update.
        private readonly ConcurrentDictionary<string, byte> _activeStages = new(StringComparer.Ordinal);

        private readonly ConcurrentDictionary<string, SemaphoreSlim> _perKeyLocks = new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, DateTimeOffset> _lastScheduledRun = new(StringComparer.OrdinalIgnoreCase);
        private readonly SemaphoreSlim _runAllOnce = new(1, 1);

        public IpnsUpdateWorker(
            IHttpClientFactory http,
            IConfigService config,
            IMemoryCache cache,
            ILogger<IpnsUpdateWorker> log,
            IApiKeyProvider keys,
            IOptions<IpnsUpdateOptions> opts)
        {
            _http = http;
            _config = config;
            _cache = cache;
            _log = log;
            _keys = keys;
            _opts = opts?.Value ?? new IpnsUpdateOptions();

            if (_opts.MaxConcurrency < 1) _opts.MaxConcurrency = 1;
            if (_opts.SchedulerInterval <= TimeSpan.Zero) _opts.SchedulerInterval = TimeSpan.FromMinutes(30);
            if (_opts.ScheduledPerKeyCooldown <= TimeSpan.Zero) _opts.ScheduledPerKeyCooldown = TimeSpan.FromMinutes(10);

            _globalSlots = new SemaphoreSlim(_opts.MaxConcurrency, _opts.MaxConcurrency);
        }
        private async Task<(IpnsVersionRetention.VersionEntry? Pointer, IpnsVersionRetention.VersionEntry? Connected)> GetLatestVersionPairAsync(
            string name,
            CancellationToken ct)
        {
            var children = await ListMfsChildrenAsync(ManagedRoot, ct);
            var latest = IpnsVersionRetention.GetLatestPointerPair(name, children);
            return (latest?.Pointer, latest?.Connected);
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            try { await CleanupStagingAsync(stoppingToken); } catch (Exception ex) { _log.LogWarning(ex, "Staging cleanup failed on startup."); }

            while (!stoppingToken.IsCancellationRequested)
            {
                try { await RunScheduledPassAsync(stoppingToken); }
                catch (OperationCanceledException) { }
                catch (Exception ex) { _log.LogError(ex, "IPNS scheduled pass failed."); }

                try { await Task.Delay(_opts.SchedulerInterval, stoppingToken); }
                catch (TaskCanceledException) { }
            }
        }

        private async Task RunScheduledPassAsync(CancellationToken ct)
        {
            await _runAllOnce.WaitAsync(ct);
            try
            {
                var cfg = _config.Get();
                var entries = (cfg.IpnsKeys ?? new List<IpnsKey>()).ToList();
                if (entries.Count == 0) { try { await CleanupStagingAsync(ct); } catch { } return; }

                var now = DateTimeOffset.UtcNow;
                var toProcess = new List<IpnsKey>();

                foreach (var e in entries)
                {
                    // Always enforce pruning policy even when AutoUpdate is off
                    if (!e.KeepOldCidPinned)
                        await EnsureKeepOldPolicyAsync(e.Name, ct);

                    if (!e.AutoUpdateToPin) continue;

                    if (_lastScheduledRun.TryGetValue(e.Name, out var last)
                        && now - last < _opts.ScheduledPerKeyCooldown)
                        continue;

                    toProcess.Add(e);
                    _lastScheduledRun[e.Name] = now;
                }

                if (toProcess.Count == 0) { try { await CleanupStagingAsync(ct); } catch { } return; }

                var tasks = toProcess.Select(k => ProcessOneAsync(k.Name, forceResolve: false, ct));
                await Task.WhenAll(tasks);

                try { await CleanupStagingAsync(ct); } catch { }
            }
            finally
            {
                _runAllOnce.Release();
            }
        }

        public async Task RunOnceForAsync(string name, CancellationToken ct = default)
        {
            await ProcessOneAsync(name, forceResolve: true, ct);
        }

        public async Task RunOnceAllAsync(CancellationToken ct = default)
        {
            await _runAllOnce.WaitAsync(ct);
            try
            {
                var cfg = _config.Get();
                var names = (cfg.IpnsKeys ?? new List<IpnsKey>()).Select(k => k.Name).ToList();
                var tasks = names.Select(n => ProcessOneAsync(n, forceResolve: true, ct));
                await Task.WhenAll(tasks);

                try { await CleanupStagingAsync(ct); } catch { }
            }
            finally
            {
                _runAllOnce.Release();
            }
        }

        public async Task EnsureKeepOldPolicyAsync(string name, CancellationToken ct = default)
        {
            var keyLock = GetKeyLock(name);
            await keyLock.WaitAsync(ct);
            try
            {
                var cfg = _config.Get();
                var entry = cfg.IpnsKeys?.FirstOrDefault(k => string.Equals(k.Name, name, StringComparison.OrdinalIgnoreCase));
                if (entry is null) return;

                if (!entry.KeepOldCidPinned)
                    await RemoveAllButLatestAsync(entry.Name, ct);
            }
            finally { keyLock.Release(); }
        }

        // -------- core per-key pipeline (now with TGP) --------
        private async Task ProcessOneAsync(string name, bool forceResolve, CancellationToken ct)
        {
            await _globalSlots.WaitAsync(ct);
            try
            {
                var keyLock = GetKeyLock(name);
                await keyLock.WaitAsync(ct);
                try
                {
                    var cfg = _config.Get();
                    var e = cfg.IpnsKeys?.FirstOrDefault(k => string.Equals(k.Name, name, StringComparison.OrdinalIgnoreCase));
                    if (e is null) return;

                    if (!forceResolve && !e.AutoUpdateToPin)
                    {
                        if (!e.KeepOldCidPinned)
                            await RemoveAllButLatestAsync(e.Name, ct);
                        return;
                    }

                    var ipnsKey = CanonicalizeIpnsKey(e.Key);

                    string pointerCid;
                    try
                    {
                        pointerCid = await ResolveIpnsAsync(ipnsKey, ct);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                    catch (Exception ex)
                    {
                        _log.LogWarning(ex, "IPNS resolve failed for '{Name}'.", e.Name);
                        if (!e.KeepOldCidPinned)
                            await RemoveAllButLatestAsync(e.Name, ct);
                        return;
                    }
                    if (string.IsNullOrWhiteSpace(pointerCid))
                    {
                        if (!e.KeepOldCidPinned)
                            await RemoveAllButLatestAsync(e.Name, ct);
                        return;
                    }

                    // Check TGP: see if /tgp.json exists under the pointer root and extract target CID
                    string? tgpTargetCid = await TryReadTgpTargetCidAsync(pointerCid, ct);

                    if (IpfsGateway.ToSafeLeaf(e.Name) != e.Name || e.Name == ".")
                        throw new InvalidOperationException("The watched IPNS name must be a single safe folder name.");

                    var (latestPointer, latestConnected) = await GetLatestVersionPairAsync(e.Name, ct);
                    if (latestPointer is not null && string.Equals(latestPointer.Cid, pointerCid, StringComparison.Ordinal))
                    {
                        // A matching pointer is not proof that its application was acquired or remains pinned.
                        await PinAddRecursiveAsync(pointerCid, ct);
                        if (!string.IsNullOrWhiteSpace(tgpTargetCid))
                            await EnsureConnectedAsync(e.Name, latestPointer.Version, tgpTargetCid, latestConnected, ct);
                    }
                    else
                    {
                        var version = await ComputeNextVersionAsync(e.Name, ct);
                        var versionFolder = $"{ManagedRoot}/{e.Name}-v{version:000}";
                        var stage = $"{StagingRoot}/{e.Name}/{Guid.NewGuid():N}";
                        _activeStages.TryAdd(stage, 0);
                        try
                        {
                            await EnsureFolderAsync(stage, ct);
                            await FilesCpFromIpfsAsync(pointerCid, $"{stage}/pointer", ct);
                            await PinAddRecursiveAsync(pointerCid, ct);
                            if (!string.IsNullOrWhiteSpace(tgpTargetCid))
                            {
                                await FilesCpFromIpfsAsync(tgpTargetCid, $"{stage}/connected", ct);
                                await PinAddRecursiveAsync(tgpTargetCid, ct);
                            }

                            // Both DAGs are complete before making a new pointer the latest managed version.
                            await EnsureFolderAsync(ManagedRoot, ct);
                            await FilesMvAsync($"{stage}/pointer", versionFolder, ct);
                            if (!string.IsNullOrWhiteSpace(tgpTargetCid))
                                await FilesMvAsync($"{stage}/connected", versionFolder + "-connected", ct);
                        }
                        finally
                        {
                            await CleanupOwnedStageAsync(stage);
                            _activeStages.TryRemove(stage, out _);
                        }
                    }

                    await _config.UpdateAsync(config =>
                    {
                        var target = config.IpnsKeys?.FirstOrDefault(k => string.Equals(k.Name, e.Name, StringComparison.OrdinalIgnoreCase));
                        if (target is not null) target.CurrentCID = pointerCid;
                    }, ct);

                    if (!e.KeepOldCidPinned)
                        await RemoveAllButLatestAsync(e.Name, ct);

                }
                finally { keyLock.Release(); }
            }
            finally { _globalSlots.Release(); }
        }

        private async Task EnsureConnectedAsync(
            string name, int version, string cid, IpnsVersionRetention.VersionEntry? connected, CancellationToken ct)
        {
            // Pinning verifies/fetches the whole DAG, even if a stale MFS reference already exists.
            await PinAddRecursiveAsync(cid, ct);
            if (connected is not null && string.Equals(connected.Cid, cid, StringComparison.Ordinal)) return;

            var target = $"{ManagedRoot}/{name}-v{version:000}-connected";
            var stage = $"{StagingRoot}/{name}/{Guid.NewGuid():N}";
            _activeStages.TryAdd(stage, 0);
            try
            {
                await EnsureFolderAsync(stage, ct);
                await FilesCpFromIpfsAsync(cid, $"{stage}/connected", ct);
                if (connected is not null) await FilesRmRecursiveAsync(target, ct);
                await FilesMvAsync($"{stage}/connected", target, ct);
            }
            finally
            {
                await CleanupOwnedStageAsync(stage);
                _activeStages.TryRemove(stage, out _);
            }
        }

        private async Task CleanupOwnedStageAsync(string stage)
        {
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            try { await FilesRmRecursiveAsync(stage, cleanup.Token); }
            catch (Exception ex) { _log.LogWarning(ex, "Could not clean IPNS staging path {Path}.", stage); }
        }

        private SemaphoreSlim GetKeyLock(string name)
            => _perKeyLocks.GetOrAdd(name ?? string.Empty, _ => new SemaphoreSlim(1, 1));

        // ---------- TGP helpers ----------
        private async Task<string?> TryReadTgpTargetCidAsync(string pointerCid, CancellationToken ct)
        {
            // Network failures must remain retryable; only an absent/unrelated metadata file means non-TGP.
            var tgpJson = await CatIpfsTextAsync($"{pointerCid}/tgp.json", ct);
            if (string.IsNullOrWhiteSpace(tgpJson)) return null;
            try
            {
                using var doc = JsonDocument.Parse(tgpJson);
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object) return null;

                // v1 requires tgp:1 and current
                if (!root.TryGetProperty("tgp", out var tgpVal) || tgpVal.ValueKind != JsonValueKind.Number || tgpVal.GetInt32() != 1)
                    return null;
                if (!root.TryGetProperty("current", out var cur) || cur.ValueKind != JsonValueKind.String)
                    return null;

                var s = cur.GetString()?.Trim() ?? "";
                if (string.IsNullOrWhiteSpace(s)) return null;

                // Normalize to bare CID
                if (s.StartsWith("/ipfs/", StringComparison.Ordinal))
                    s = s.Substring(6);
                return s;
            }
            catch (JsonException) { return null; }
            catch (FormatException) { return null; }
        }

        private async Task<string?> CatIpfsTextAsync(string pathOrCidRelative, CancellationToken ct)
        {
            // Support both "<cid>/tgp.json" and "/ipfs/<cid>/tgp.json" shapes; always call /api/v0/cat with /ipfs/
            var p = pathOrCidRelative;
            if (!p.StartsWith("/ipfs/", StringComparison.Ordinal))
                p = "/ipfs/" + p.TrimStart('/');
            var rest = $"/api/v0/cat?arg={Uri.EscapeDataString(p)}";
            using var res = await ApiProxyEndpoints.SendProxyApiRequest(rest, _http, _keys, ct: ct);
            if (!res.IsSuccessStatusCode)
            {
                var error = await res.Content.ReadAsStringAsync(ct);
                if (res.StatusCode == System.Net.HttpStatusCode.NotFound ||
                    error.Contains("no link named", StringComparison.OrdinalIgnoreCase) ||
                    error.Contains("file does not exist", StringComparison.OrdinalIgnoreCase)) return null;
                res.EnsureSuccessStatusCode();
            }
            return await res.Content.ReadAsStringAsync(ct);
        }

        // ---------- IPFS/MFS helpers ----------
        private static string CanonicalizeIpnsKey(string key)
        {
            var s = (key ?? "").Trim();
            if (s.StartsWith("/ipns/", StringComparison.OrdinalIgnoreCase))
                s = s.Substring(6);
            return s;
        }

        private async Task<string> ResolveIpnsAsync(string ipnsKey, CancellationToken ct)
        {
            var rest = $"/api/v0/name/resolve?arg={Uri.EscapeDataString($"/ipns/{ipnsKey}")}&recursive=false&nocache=false";
            using var res = await ApiProxyEndpoints.SendProxyApiRequest(rest, _http, _keys, ct: ct);
            if (!res.IsSuccessStatusCode) throw new InvalidOperationException($"name/resolve failed ({(int)res.StatusCode})");

            var el = await ReadLastJsonAsync(res, ct);
            var path = el?.GetProperty("Path").GetString();
            if (string.IsNullOrWhiteSpace(path) || !path.StartsWith("/ipfs/", StringComparison.Ordinal))
                throw new InvalidOperationException("IPNS resolution did not return /ipfs/<cid>.");
            return path.Substring("/ipfs/".Length);
        }

        private Task FilesCpFromIpfsAsync(string cid, string destPath, CancellationToken ct)
            => IpfsAdmin.FilesCpFromIpfsAsync(cid, destPath, _http, _keys, ct);

        private Task FilesRmRecursiveAsync(string mfsPath, CancellationToken ct)
            => IpfsAdmin.FilesRmTreeAsync(mfsPath, _http, _keys, ct);

        private Task FilesMvAsync(string from, string to, CancellationToken ct)
            => IpfsAdmin.FilesMvAsync(from, to, _http, _keys, ct);

 
        private async Task<string?> FilesReadAllTextAsync(string path, CancellationToken ct)
        {
            var rest = $"/api/v0/files/read?arg={Uri.EscapeDataString(path)}";
            using var res = await ApiProxyEndpoints.SendProxyApiRequest(rest, _http, _keys, ct: ct);
            if (!res.IsSuccessStatusCode)
            {
                var error = await res.Content.ReadAsStringAsync(ct);
                if (res.StatusCode == System.Net.HttpStatusCode.NotFound ||
                    error.Contains("no link named", StringComparison.OrdinalIgnoreCase) ||
                    error.Contains("file does not exist", StringComparison.OrdinalIgnoreCase)) return null;
                res.EnsureSuccessStatusCode();
            }
            return await res.Content.ReadAsStringAsync(ct);
        }

        private async Task EnsureFolderAsync(string mfsPath, CancellationToken ct)
        {
            await IpfsAdmin.FilesMkdirAsync(mfsPath, _http, _keys, ct);
            IpfsAdmin.InvalidateMfsPath(mfsPath);
        }

        private Task PinAddRecursiveAsync(string cid, CancellationToken ct)
            => IpfsAdmin.PinAddRecursiveAsync(cid, _http, _keys, ct);

        private async Task PinRmRecursiveAsync(string cid, CancellationToken ct)
        {
            var rest = $"/api/v0/pin/rm?arg={Uri.EscapeDataString(cid)}&recursive=true";
            using var res = await ApiProxyEndpoints.SendProxyApiRequest(rest, _http, _keys, ct: ct);
            if (!res.IsSuccessStatusCode) throw new InvalidOperationException($"pin/rm failed ({(int)res.StatusCode})");
            IpfsAdmin.InvalidateCid(cid);
        }

        private async Task<JsonElement?> ReadLastJsonAsync(HttpResponseMessage res, CancellationToken ct)
        {
            var text = await res.Content.ReadAsStringAsync(ct);
            if (string.IsNullOrWhiteSpace(text)) return null;

            try { using var doc = JsonDocument.Parse(text); return doc.RootElement.Clone(); }
            catch { }

            foreach (var line in text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).Reverse())
            {
                var t = line.Trim();
                if (!t.StartsWith("{") || !t.EndsWith("}")) continue;
                try { using var doc = JsonDocument.Parse(t); return doc.RootElement.Clone(); } catch { }
            }
            return null;
        }

        private async Task<int> ComputeNextVersionAsync(string name, CancellationToken ct)
        {
            var children = await ListMfsChildrenAsync(ManagedRoot, ct);
            return IpnsVersionRetention.ComputeNextVersion(name, children.Keys);
        }
        private async Task FilesWriteTextAsync(string mfsPath, string text, CancellationToken ct)
        {
            // /api/v0/files/write?arg=<path>&create=true&parents=true&truncate=true
            var path = IpfsGateway.NormalizeMfs(mfsPath);
            var rest = $"/api/v0/files/write?arg={Uri.EscapeDataString(path)}&create=true&parents=true&truncate=true";

            // For text you can use text/plain; IPFS doesn't care, but it's nicer.
            using var content = new StringContent(text, Encoding.UTF8, "text/plain");

            using var res = await ApiProxyEndpoints.SendProxyApiRequest(
                rest, _http, _keys, content: content, method: "POST", ct: ct);

            if (!res.IsSuccessStatusCode)
                throw new InvalidOperationException($"files/write failed '{path}' ({(int)res.StatusCode})");
        }
        private async Task RemoveAllButLatestAsync(string name, CancellationToken ct)
        {
            var children = await ListMfsChildrenAsync(ManagedRoot, ct);
            var pairs = IpnsVersionRetention.GroupVersions(name, children);
            if (pairs.Count == 0) return;

            var targetCidsByVersion = new Dictionary<int, string?>();
            foreach (var pair in pairs)
            {
                string? targetCid = null;
                if (pair.Pointer is not null)
                {
                    var tgpJson = await FilesReadAllTextAsync($"{pair.Pointer.Path}/{TgpPointerFile}", ct);
                    targetCid = IpnsVersionRetention.TryReadTgpCurrentCid(tgpJson);

                    if (string.IsNullOrWhiteSpace(targetCid))
                    {
                        var legacyJson = await FilesReadAllTextAsync($"{pair.Pointer.Path}/{LegacyTgpMetaFile}", ct);
                        targetCid = IpnsVersionRetention.TryReadLegacyTargetCid(legacyJson);
                    }
                }

                targetCidsByVersion[pair.Version] = targetCid;
            }

            // Never prune the last complete pair just because a newer pointer was partially promoted.
            IpnsVersionRetention.VersionPair? latestComplete = null;
            foreach (var pair in pairs.OrderByDescending(p => p.Version))
            {
                if (pair.Pointer is null) continue;
                targetCidsByVersion.TryGetValue(pair.Version, out var targetCid);
                if (!string.IsNullOrWhiteSpace(targetCid) &&
                    (pair.Connected is null || !string.Equals(pair.Connected.Cid, targetCid, StringComparison.Ordinal)))
                    continue;
                if (!await IsRecursivelyPinnedAsync(pair.Pointer.Cid, ct)) continue;
                if (!string.IsNullOrWhiteSpace(targetCid) && !await IsRecursivelyPinnedAsync(targetCid, ct)) continue;
                latestComplete = pair;
                break;
            }
            if (latestComplete is null) return;

            // Keep incomplete newer attempts available for repair; prune only strictly older versions.
            var safePairs = pairs.Where(p => p.Version <= latestComplete.Version).ToArray();
            var plan = IpnsVersionRetention.BuildPrunePlan(safePairs, latestComplete.Version, targetCidsByVersion);
            var newerCids = pairs.Where(p => p.Version > latestComplete.Version)
                .SelectMany(p => new[] { p.Pointer?.Cid, p.Connected?.Cid, targetCidsByVersion.GetValueOrDefault(p.Version) })
                .Where(cid => !string.IsNullOrWhiteSpace(cid)).ToHashSet(StringComparer.Ordinal);

            foreach (var path in plan.PathsToRemove)
            {
                try
                {
                    await FilesRmRecursiveAsync(path, ct);
                }
                catch (Exception ex)
                {
                    _log.LogWarning(ex, "Failed to remove old IPNS version path {Path} for {Name}.", path, name);
                }
            }

            foreach (var cid in plan.CidsToUnpin)
            {
                if (newerCids.Contains(cid)) continue;
                try
                {
                    await PinRmRecursiveAsync(cid, ct);
                }
                catch (Exception ex)
                {
                    _log.LogWarning(ex, "Failed to unpin old IPNS version CID {Cid} for {Name}.", cid, name);
                }
            }
        }

        private async Task<bool> IsRecursivelyPinnedAsync(string cid, CancellationToken ct)
        {
            var rest = $"/api/v0/pin/ls?arg={Uri.EscapeDataString(cid)}&type=recursive";
            using var res = await ApiProxyEndpoints.SendProxyApiRequest(rest, _http, _keys, ct: ct);
            if (!res.IsSuccessStatusCode) return false; // Fail closed: do not delete older complete content.
            using var json = JsonDocument.Parse(await res.Content.ReadAsStringAsync(ct));
            return json.RootElement.TryGetProperty("Keys", out var keys) && keys.EnumerateObject().Any();
        }

        private async Task CleanupStagingAsync(CancellationToken ct)
        {
            await EnsureFolderAsync(StagingRoot, ct);
            var names = await ListMfsChildrenAsync(StagingRoot, ct);
            foreach (var parent in names.Values)
            {
                var stages = await ListMfsChildrenAsync(parent.Path, ct);
                foreach (var stage in stages.Values)
                {
                    if (_activeStages.ContainsKey(stage.Path)) continue;
                    // All new stages are registered before creation. Unregistered GUID stages belong to
                    // an interrupted operation, never to a concurrent update in this worker instance.
                    if (Guid.TryParseExact(stage.Path.Split('/').Last(), "N", out _))
                        await FilesRmRecursiveAsync(stage.Path, ct);
                }
            }
        }

        private async Task<Dictionary<string, (string Cid, string Path)>> ListMfsChildrenAsync(string parent, CancellationToken ct)
        {
            parent = IpfsGateway.NormalizeMfs(parent);
            var rest = $"/api/v0/files/ls?arg={Uri.EscapeDataString(parent)}&long=true";
            using var res = await ApiProxyEndpoints.SendProxyApiRequest(rest, _http, _keys, ct: ct);
            var dict = new Dictionary<string, (string Cid, string Path)>(StringComparer.OrdinalIgnoreCase);
            if (!res.IsSuccessStatusCode)
            {
                var error = await res.Content.ReadAsStringAsync(ct);
                if (error.Contains("file does not exist", StringComparison.OrdinalIgnoreCase)) return dict;
                res.EnsureSuccessStatusCode();
            }

            var el = await ReadLastJsonAsync(res, ct);
            if (el is null) return dict;
            if (el.Value.TryGetProperty("Entries", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var e in arr.EnumerateArray())
                {
                    var name = e.TryGetProperty("Name", out var n) ? n.GetString() ?? "" : "";
                    var cid = e.TryGetProperty("Hash", out var h) ? h.GetString() ?? "" : "";
                    if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(cid)) continue;
                    var path = IpfsGateway.NormalizeMfs($"{parent}/{name}");
                    dict[name] = (cid, path);
                }
            }
            return dict;
        }

        private async Task TryProvideAsync(string cid, CancellationToken ct)
        {
            try
            {
                var rest = $"/api/v0/routing/provide?arg={Uri.EscapeDataString(cid)}";
                using var _ = await ApiProxyEndpoints.SendProxyApiRequest(rest, _http, _keys, ct: ct);
            }
            catch { /* ignore */ }
        }
    }
}
