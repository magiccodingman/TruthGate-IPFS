using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Extensions.Options;
using TruthGate_Web.Endpoints;
using TruthGate_Web.Models;
using TruthGate_Web.Utils;

namespace TruthGate_Web.Services;

/// <summary>A bounded durable publication journal, with a single promotion worker and restart replay.</summary>
public sealed class PublishQueue : BackgroundService, IPublishQueue, IPublishRunner
{
    // This channel is only a wake-up signal. Accepted work is always in the persistent journal first.
    private readonly Channel<bool> _wake = Channel.CreateBounded<bool>(new BoundedChannelOptions(1)
    { SingleReader = true, FullMode = BoundedChannelFullMode.DropWrite });
    private readonly IHttpClientFactory _http;
    private readonly IApiKeyProvider _keys;
    private readonly IConfigService _config;
    private readonly ILogger<PublishQueue> _log;
    private readonly IPublishJobStore _store;
    private readonly PublishQueueOptions _options;
    private readonly IConfiguration _configuration;
    private DateTimeOffset _lastSweep = DateTimeOffset.MinValue;

    public PublishQueue(IHttpClientFactory http, IApiKeyProvider keys, IConfigService cfg, ILogger<PublishQueue> log,
        IPublishJobStore store, IOptions<PublishQueueOptions> options, IConfiguration configuration)
        => (_http, _keys, _config, _log, _store, _options, _configuration) =
           (http, keys, cfg, log, store, options.Value, configuration);

    public async ValueTask<string> EnqueueAsync(PublishJob job, CancellationToken ct = default)
    {
        ValidateJob(job);
        using var domainLock = await PublishDomainLocks.AcquireAsync(job.Domain, ct);
        RequireDomain(job);
        var record = await _store.CreateAsync(job, ct);
        _wake.Writer.TryWrite(true);
        return record.JobId;
    }

    public async Task<PublishJobStatus?> GetStatusAsync(string jobId, CancellationToken ct = default)
        => (await _store.GetAsync(jobId, ct))?.ToStatus();

    public async Task<IReadOnlyList<PublishJobStatus>> GetRecentAsync(string domain, CancellationToken ct = default)
        => (await _store.ListAsync(ct)).Where(r => r.Job.Domain.Equals(domain, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(r => r.CreatedAt).Take(50).Select(r => r.ToStatus()).ToArray();

    public async Task<PublishJobStatus> RetryAsync(string jobId, CancellationToken ct = default)
    {
        var record = await _store.GetAsync(jobId, ct) ?? throw new InvalidOperationException("Publication not found.");
        using var domainLock = await PublishDomainLocks.AcquireAsync(record.Job.Domain, ct);
        record = await _store.GetAsync(jobId, ct) ?? throw new InvalidOperationException("Publication not found.");
        if (record.State != PublishJobState.RecoveryRequired)
            throw new InvalidOperationException("Only a publication awaiting recovery can be retried. Upload again after a terminal failure.");
        if ((await _store.ListAsync(ct)).Any(r => r.CreatedAt > record.CreatedAt &&
            r.Job.Domain.Equals(record.Job.Domain, StringComparison.OrdinalIgnoreCase) && r.State == PublishJobState.Succeeded))
            throw new InvalidOperationException("A newer publication has already completed for this domain.");
        record = record with { State = PublishJobState.Queued, Error = null, UpdatedAt = DateTimeOffset.UtcNow };
        await _store.SaveAsync(record, ct);
        _wake.Writer.TryWrite(true);
        return record.ToStatus();
    }

    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        try { await RecoverInterruptedAsync(cancellationToken); }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            // A damaged publication journal pauses publishing, while the existing gateway and admin UI remain available.
            _log.LogError(ex, "Could not recover publication journals. Repair the reported file and restart to resume publishing.");
        }
        await base.StartAsync(cancellationToken);
    }

    internal async Task RecoverInterruptedAsync(CancellationToken ct)
    {
        foreach (var record in await _store.ListAsync(ct))
        {
            if (record.State is PublishJobState.Running or PublishJobState.RecoveryRequired)
                await _store.SaveAsync(record with { State = PublishJobState.Queued,
                    Error = "Resuming an interrupted publication from its durable checkpoint." }, ct);
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (await _store.HasQueuedAsync(stoppingToken))
                    await ProcessAvailableOnceAsync(stoppingToken);
                if (DateTimeOffset.UtcNow - _lastSweep > TimeSpan.FromMinutes(10))
                {
                    await CleanupStagingAsync(stoppingToken);
                    _lastSweep = DateTimeOffset.UtcNow;
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex) { _log.LogError(ex, "Publication worker needs attention; durable work remains recorded."); }

            // Periodic polling also recovers a lost wake-up after the record was committed to disk.
            try
            {
                using var poll = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                poll.CancelAfter(TimeSpan.FromSeconds(15));
                try { await _wake.Reader.ReadAsync(poll.Token); }
                catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested) { }
                while (_wake.Reader.TryRead(out _)) { }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
        }
    }

    internal async Task ProcessAvailableOnceAsync(CancellationToken ct)
    {
        var records = await _store.ListAsync(ct);
        var blockedDomains = records.Where(r => r.State == PublishJobState.RecoveryRequired)
            .Select(r => r.Job.Domain).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var record in records.Where(r => r.State == PublishJobState.Queued).OrderBy(r => r.CreatedAt).ThenBy(r => r.JobId))
        {
            ct.ThrowIfCancellationRequested();
            if (blockedDomains.Contains(record.Job.Domain)) continue;
            var result = await ProcessOneAsync(record, ct);
            if (result.State == PublishJobState.RecoveryRequired) blockedDomains.Add(result.Job.Domain);
        }
    }

    private async Task<PublishJobRecord> ProcessOneAsync(PublishJobRecord initial, CancellationToken ct)
    {
        using var domainLock = await PublishDomainLocks.AcquireAsync(initial.Job.Domain, ct);
        initial = await _store.GetAsync(initial.JobId, ct) ?? throw new InvalidOperationException("Publication journal disappeared.");
        if (initial.State != PublishJobState.Queued) return initial;
        var record = initial with { State = PublishJobState.Running, Attempts = initial.Attempts + 1, Error = null };
        await _store.SaveAsync(record, ct);
        // A prepared journal from an earlier attempt may already have changed one mapping.
        var promotionStarted = initial.Prepared && initial.Attempts > 0;
        var canRestoreMappings = false;
        try
        {
            ValidateJob(record.Job);
            var domain = RequireDomain(record.Job);
            if (!record.Prepared) record = await PrepareAsync(record, domain, ct);
            else if (DomainHelpers.GetSiteMfsPath(domain, _configuration) != record.SiteTarget)
                throw new InvalidOperationException("The domain storage mapping changed while this publication was pending.");

            canRestoreMappings = true;

            // Preserve both the new and previous immutable roots before changing their mutable MFS names.
            foreach (var cid in new[] { record.SiteCid, record.TgpCid, record.PreviousSiteCid, record.PreviousTgpCid }
                .Where(c => !string.IsNullOrWhiteSpace(c)).Distinct(StringComparer.Ordinal))
                await IpfsAdmin.PinAddRecursiveAsync(cid!, _http, _keys, ct);

            promotionStarted = true;
            await ReplaceMappingAsync(record.SiteTarget!, record.SiteCid, ct);
            await ReplaceMappingAsync(record.TgpTarget!, record.TgpCid, ct);

            // Persist intent before an external mutation: a lost IPNS response must be replayed, not rolled back blindly.
            record = record with { PublishAttempted = true };
            await _store.SaveAsync(record, ct);
            await IpfsAdmin.NamePublishAsync(record.KeyName!, record.TgpCid!, _http, _keys, ct);

            await _config.UpdateAsync(cfg =>
            {
                var current = cfg.Domains?.FirstOrDefault(d => d.Domain.Equals(record.Job.Domain, StringComparison.OrdinalIgnoreCase))
                    ?? throw new InvalidOperationException("The domain was removed while publication was in progress.");
                current.SiteFolderLeaf = record.Job.SiteLeaf;
                current.TgpFolderLeaf = record.Job.TgpLeaf;
                current.IpnsKeyName = record.KeyName!;
                current.IpnsPeerId = record.PeerId!;
                current.LastPublishedCid = record.SiteCid;
                current.LastPublishedAt = DateTimeOffset.UtcNow;
            }, ct);

            IpfsAdmin.InvalidateMfsPath(record.SiteTarget!);
            IpfsAdmin.InvalidateMfsPath(record.TgpTarget!);
            record = record with { State = PublishJobState.Succeeded, Error = null };
            await _store.SaveAsync(record, ct);
            record = await CleanupFinishedAsync(record);
            _log.LogInformation("Publish {JobId} for {Domain} completed with {Cid}", record.JobId, record.Job.Domain, record.SiteCid);
            return record;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Keep the journal nonterminal. Startup replays the exact immutable desired roots.
            _log.LogInformation("Publish {JobId} interrupted; it will resume after restart.", record.JobId);
            throw;
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Publish {JobId} for {Domain} failed", record.JobId, record.Job.Domain);
            var restored = !promotionStarted && !record.PublishAttempted;
            if (canRestoreMappings && promotionStarted && record.Prepared && !record.PublishAttempted)
            {
                using var recovery = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                try
                {
                    await ReplaceMappingAsync(record.SiteTarget!, record.PreviousSiteCid, recovery.Token);
                    await ReplaceMappingAsync(record.TgpTarget!, record.PreviousTgpCid, recovery.Token);
                    restored = true;
                }
                catch (Exception rollbackError)
                {
                    restored = false;
                    _log.LogError(rollbackError, "Rollback for publication {JobId} failed; keeping its replay journal.", record.JobId);
                }
            }
            var message = ex.Message.Length > 600 ? ex.Message[..600] : ex.Message;
            record = record with
            {
                State = restored ? PublishJobState.Failed : PublishJobState.RecoveryRequired,
                Error = restored ? message + " Previous mappings were retained or restored; upload again to retry."
                    : message + " Finalization is incomplete. Retry this job or restart to resume its recorded release."
            };
            await _store.SaveAsync(record, CancellationToken.None);
            if (record.IsTerminal) record = await CleanupFinishedAsync(record);
            return record;
        }
    }

    private async Task<PublishJobRecord> PrepareAsync(PublishJobRecord record, EdgeDomain domain, CancellationToken ct)
    {
        var job = record.Job;
        if (await IpfsAdmin.FilesStatHashAsync(job.StagingRoot + "/index.html", _http, _keys, ct) is null)
            throw new InvalidOperationException("Staged index.html is missing; upload the complete site again.");
        var keyName = string.IsNullOrWhiteSpace(domain.IpnsKeyName) ? $"tg-{job.SiteLeaf}" : domain.IpnsKeyName;
        var (name, peerId) = await IpfsAdmin.EnsureKeyAsync(keyName, _http, _keys, ct);
        await WriteTextAsync(job.StagingRoot + "/ipns-key.json", JsonSerializer.Serialize(new IpnsSiteKey { IpnsKey = peerId }), "application/json", ct);
        var siteCid = await IpfsAdmin.FilesStatHashAsync(job.StagingRoot, _http, _keys, ct)
            ?? throw new InvalidOperationException("The completed staged site could not be read.");

        var tgpStage = PointerStage(record);
        await IpfsAdmin.FilesMkdirAsync(tgpStage, _http, _keys, ct);
        await WriteTextAsync(tgpStage + "/tgp.json", TgpTemplates.TgpJson(siteCid, job.Domain), "application/json", ct);
        await WriteTextAsync(tgpStage + "/index.html", TgpTemplates.IndexHtml(BuildTgpOverrideBaseUrl(domain, peerId)), "text/html", ct);
        await WriteTextAsync(tgpStage + "/legal.md", TgpTemplates.LegalMd(job.Domain), "text/markdown", ct);
        var tgpCid = await IpfsAdmin.FilesStatHashAsync(tgpStage, _http, _keys, ct)
            ?? throw new InvalidOperationException("The staged TGP bundle could not be read.");
        var siteTarget = DomainHelpers.GetSiteMfsPath(domain, _configuration);
        var tgpTarget = IpfsGateway.NormalizeMfs($"/production/pinned/{job.TgpLeaf}");
        record = record with
        {
            Prepared = true, SiteTarget = siteTarget, TgpTarget = tgpTarget,
            SiteCid = siteCid, TgpCid = tgpCid, KeyName = name, PeerId = peerId,
            PreviousSiteCid = await IpfsAdmin.FilesStatHashAsync(siteTarget, _http, _keys, ct),
            PreviousTgpCid = await IpfsAdmin.FilesStatHashAsync(tgpTarget, _http, _keys, ct)
        };
        await _store.SaveAsync(record, ct); // Commit rollback/replay information before any live-path mutation.
        return record;
    }

    private EdgeDomain RequireDomain(PublishJob job)
    {
        var domain = _config.Get().Domains?.FirstOrDefault(d => d.Domain.Equals(job.Domain, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException("The domain no longer exists.");
        if (!string.IsNullOrWhiteSpace(domain.SiteFolderLeaf) && domain.SiteFolderLeaf != job.SiteLeaf)
            throw new InvalidOperationException("The domain's site folder changed after this upload was accepted.");
        if (!string.IsNullOrWhiteSpace(domain.TgpFolderLeaf) && domain.TgpFolderLeaf != job.TgpLeaf)
            throw new InvalidOperationException("The domain's TGP folder changed after this upload was accepted.");
        domain.SiteFolderLeaf = job.SiteLeaf;
        return domain;
    }

    private async Task ReplaceMappingAsync(string path, string? cid, CancellationToken ct)
    {
        var existing = await IpfsAdmin.FilesStatHashAsync(path, _http, _keys, ct);
        if (string.Equals(existing, cid, StringComparison.Ordinal)) return;
        await IpfsAdmin.FilesRmTreeAsync(path, _http, _keys, ct);
        if (cid is not null)
        {
            await IpfsAdmin.FilesCpFromIpfsAsync(cid, path, _http, _keys, ct);
            var actual = await IpfsAdmin.FilesStatHashAsync(path, _http, _keys, ct);
            if (!string.Equals(actual, cid, StringComparison.Ordinal))
                throw new InvalidOperationException("The promoted MFS path does not match the prepared content CID.");
        }
        IpfsAdmin.InvalidateMfsPath(path);
    }

    private async Task WriteTextAsync(string path, string text, string contentType, CancellationToken ct)
    {
        await using var bytes = new MemoryStream(Encoding.UTF8.GetBytes(text));
        await IpfsAdmin.FilesWriteAsync(path, bytes, _http, _keys, contentType, ct);
    }

    private static string PointerStage(PublishJobRecord record) => $"/staging/pointers/{record.JobId}";

    private async Task<PublishJobRecord> CleanupFinishedAsync(PublishJobRecord record)
    {
        using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try
        {
            await IpfsAdmin.FilesRmTreeAsync(record.Job.StagingRoot, _http, _keys, cleanup.Token);
            await IpfsAdmin.FilesRmTreeAsync(PointerStage(record), _http, _keys, cleanup.Token);
            record = record with { CleanupCompleted = true };
            await _store.SaveAsync(record, cleanup.Token);
        }
        catch (Exception ex) { _log.LogWarning(ex, "Publication {JobId} staging cleanup will be retried.", record.JobId); }
        return record;
    }

    private async Task CleanupStagingAsync(CancellationToken ct)
    {
        var records = await _store.ListAsync(ct);
        foreach (var record in records.Where(r => r.IsTerminal && !r.CleanupCompleted))
            await CleanupFinishedAsync(record);
        var protectedPaths = records.Where(r => !r.IsTerminal).SelectMany(r => new[] { r.Job.StagingRoot, PointerStage(r) })
            .ToHashSet(StringComparer.Ordinal);
        var age = _options.AbandonedStagingAge > TimeSpan.Zero ? _options.AbandonedStagingAge : TimeSpan.FromDays(1);
        foreach (var root in new[] { "/staging/sites", "/staging/uploads" })
        foreach (var domain in await ListFoldersAsync(root, ct))
        foreach (var stage in await ListFoldersAsync(domain, ct))
        {
            if (protectedPaths.Contains(stage) || PublishStagingRegistry.IsActive(stage)) continue;
            var leaf = stage.Split('/').Last();
            var legacy = Guid.TryParseExact(leaf, "N", out _);
            var stamped = leaf.Length > 18 && DateTimeOffset.TryParseExact(leaf[..17], "yyyyMMddHHmmssfff",
                CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var created) && DateTimeOffset.UtcNow - created > age;
            if (legacy || stamped) await IpfsAdmin.FilesRmTreeAsync(stage, _http, _keys, ct);
        }
        foreach (var stage in await ListFoldersAsync("/staging/pointers", ct))
        {
            if (!protectedPaths.Contains(stage) && Guid.TryParseExact(stage.Split('/').Last(), "N", out _))
                await IpfsAdmin.FilesRmTreeAsync(stage, _http, _keys, ct);
        }
    }

    private async Task<IReadOnlyList<string>> ListFoldersAsync(string path, CancellationToken ct)
    {
        using var response = await ApiProxyEndpoints.SendProxyApiRequest($"/api/v0/files/ls?arg={Uri.EscapeDataString(path)}&long=true", _http, _keys, ct: ct);
        if (!response.IsSuccessStatusCode)
        {
            await IpfsAdmin.EnsureSuccessOrMissingAsync(response, ct);
            return Array.Empty<string>();
        }
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        if (!document.RootElement.TryGetProperty("Entries", out var entries) || entries.ValueKind != JsonValueKind.Array)
            return Array.Empty<string>();
        return entries.EnumerateArray().Where(e => !e.TryGetProperty("Type", out var type) || type.GetInt32() == 1)
            .Select(e => e.GetProperty("Name").GetString()).Where(n => n is not null && n != "." && IpfsGateway.ToSafeLeaf(n) == n)
            .Select(n => path + "/" + n).ToArray();
    }

    internal static void ValidateJob(PublishJob job)
    {
        if (string.IsNullOrWhiteSpace(job.Domain) || string.IsNullOrWhiteSpace(job.SiteLeaf) || string.IsNullOrWhiteSpace(job.TgpLeaf) ||
            string.IsNullOrWhiteSpace(job.StagingRoot) ||
            IpfsGateway.ToSafeLeaf(job.SiteLeaf) != job.SiteLeaf || IpfsGateway.ToSafeLeaf(job.TgpLeaf) != job.TgpLeaf ||
            job.SiteLeaf == "." || job.TgpLeaf == ".") throw new InvalidOperationException("Invalid publication domain/folder names.");
        var expectedPrefix = $"/staging/sites/{job.SiteLeaf}/";
        if (!job.StagingRoot.StartsWith(expectedPrefix, StringComparison.Ordinal) ||
            job.StagingRoot[expectedPrefix.Length..].Contains('/') || job.StagingRoot[expectedPrefix.Length..].Contains('\\') ||
            job.StagingRoot[expectedPrefix.Length..] is "" or "." or "..")
            throw new InvalidOperationException("Publication staging must be one dedicated directory under the site's staging root.");
    }

    private string BuildTgpOverrideBaseUrl(EdgeDomain domain, string peerId)
    {
        var wildcard = _config.Get().IpnsWildCardSubDomain;
        if (!string.IsNullOrWhiteSpace(wildcard?.WildCardSubDomain))
            return $"{(bool.TryParse(wildcard.UseSSL, out var ssl) && ssl ? "https" : "http")}://{peerId}.{wildcard.WildCardSubDomain.Trim().TrimStart('.')}";
        return $"{(bool.TryParse(domain.UseSSL, out var https) && https ? "https" : "http")}://{domain.Domain.Trim()}";
    }
}
