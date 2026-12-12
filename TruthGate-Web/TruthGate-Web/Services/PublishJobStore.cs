using System.Text.Json;
using Microsoft.Extensions.Options;
using TruthGate_Web.Models;

namespace TruthGate_Web.Services;

public sealed class PublishQueueOptions
{
    public string? StorePath { get; set; }
    public int MaxPendingJobs { get; set; } = 32;
    public int MaxRetainedJobs { get; set; } = 256;
    public TimeSpan HistoryRetention { get; set; } = TimeSpan.FromDays(30);
    public TimeSpan AbandonedStagingAge { get; set; } = TimeSpan.FromDays(1);
}

public interface IPublishJobStore
{
    Task<PublishJobRecord> CreateAsync(PublishJob job, CancellationToken ct = default);
    Task<PublishJobRecord?> GetAsync(string jobId, CancellationToken ct = default);
    Task<IReadOnlyList<PublishJobRecord>> ListAsync(CancellationToken ct = default);
    Task SaveAsync(PublishJobRecord record, CancellationToken ct = default);

    async Task<bool> HasQueuedAsync(CancellationToken ct = default)
        => (await ListAsync(ct)).Any(record => record.State == PublishJobState.Queued);
}

/// <summary>One atomically replaced journal per job, stored on the application's persistent volume.</summary>
public sealed class FilePublishJobStore(IConfigService config, IOptions<PublishQueueOptions> options) : IPublishJobStore
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    // The single appliance process owns the journal directory. Initialize from disk
    // on startup, and update after commit even when the channel wake is missed.
    private bool? _hasQueued;
    private readonly JsonSerializerOptions _json = new() { WriteIndented = true };
    private PublishQueueOptions Settings => options.Value;
    private string DirectoryPath
    {
        get
        {
            var path = Settings.StorePath;
            if (string.IsNullOrWhiteSpace(path))
            {
                var configPath = config.ConfigPath;
                if (string.IsNullOrWhiteSpace(configPath))
                    throw new InvalidOperationException("Configuration must be initialized before publication storage.");
                path = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(configPath))!, "state", "publications");
            }
            path = Path.GetFullPath(path);
            Directory.CreateDirectory(path);
            return path;
        }
    }

    public async Task<PublishJobRecord> CreateAsync(PublishJob job, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var records = await ReadAllAsync(ct);
            if (records.Count(r => !r.IsTerminal || !r.CleanupCompleted) >= Math.Max(1, Settings.MaxPendingJobs))
                throw new InvalidOperationException("The publication queue or staging cleanup backlog is full. Wait for jobs and cleanup to finish before uploading again.");
            var now = DateTimeOffset.UtcNow;
            var record = new PublishJobRecord { JobId = Guid.NewGuid().ToString("N"), Job = job, CreatedAt = now, UpdatedAt = now };
            await WriteAsync(record, ct);
            return record;
        }
        finally { _gate.Release(); }
    }

    public async Task<PublishJobRecord?> GetAsync(string jobId, CancellationToken ct = default)
    {
        if (!Guid.TryParseExact(jobId, "N", out _)) return null;
        await _gate.WaitAsync(ct);
        try { return await ReadAsync(Path.Combine(DirectoryPath, jobId + ".json"), ct); }
        finally { _gate.Release(); }
    }

    public async Task<IReadOnlyList<PublishJobRecord>> ListAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try { return await ReadAllAsync(ct); }
        finally { _gate.Release(); }
    }

    public async Task<bool> HasQueuedAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try { return _hasQueued ??= (await ReadAllAsync(ct)).Any(r => r.State == PublishJobState.Queued); }
        finally { _gate.Release(); }
    }

    public async Task SaveAsync(PublishJobRecord record, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            await WriteAsync(record with { UpdatedAt = DateTimeOffset.UtcNow }, ct);
            if (record.IsTerminal && record.CleanupCompleted) await PruneHistoryAsync(ct);
        }
        finally { _gate.Release(); }
    }

    private async Task<List<PublishJobRecord>> ReadAllAsync(CancellationToken ct)
    {
        var records = new List<PublishJobRecord>();
        foreach (var file in Directory.EnumerateFiles(DirectoryPath, "*.json"))
        {
            var record = await ReadAsync(file, ct);
            if (record is not null) records.Add(record);
        }
        _hasQueued = records.Any(r => r.State == PublishJobState.Queued);
        return records;
    }

    private async Task<PublishJobRecord?> ReadAsync(string path, CancellationToken ct)
    {
        if (!File.Exists(path)) return null;
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, true);
        PublishJobRecord? record;
        try { record = await JsonSerializer.DeserializeAsync<PublishJobRecord>(stream, _json, ct); }
        catch (JsonException ex) { throw new InvalidDataException($"Invalid publication journal: {Path.GetFileName(path)}.", ex); }
        if (record is null || record.Version != 1 || record.Job is null ||
            !Guid.TryParseExact(record.JobId, "N", out _) ||
            Path.GetFileNameWithoutExtension(path) != record.JobId || !Enum.IsDefined(record.State))
            throw new InvalidDataException($"Invalid publication journal: {Path.GetFileName(path)}. Restore or repair the record before proceeding.");
        try
        {
            PublishQueue.ValidateJob(record.Job);
            if (record.PublishAttempted && !record.Prepared) throw new InvalidOperationException("Publication intent has no checkpoint.");
            if (record.Prepared && (string.IsNullOrWhiteSpace(record.SiteTarget) ||
                !record.SiteTarget.StartsWith('/') || !record.SiteTarget.EndsWith('/' + record.Job.SiteLeaf, StringComparison.Ordinal) ||
                record.SiteTarget.Split('/').Any(segment => segment is "." or ".." || segment.Contains('\\')) ||
                record.TgpTarget != $"/production/pinned/{record.Job.TgpLeaf}" ||
                string.IsNullOrWhiteSpace(record.SiteCid) || string.IsNullOrWhiteSpace(record.TgpCid) ||
                string.IsNullOrWhiteSpace(record.KeyName) || string.IsNullOrWhiteSpace(record.PeerId)))
                throw new InvalidOperationException("Publication checkpoint is incomplete.");
        }
        catch (InvalidOperationException ex)
        { throw new InvalidDataException($"Invalid publication journal: {Path.GetFileName(path)}. Restore or repair the record before proceeding.", ex); }
        return record;
    }

    private async Task WriteAsync(PublishJobRecord record, CancellationToken ct)
    {
        if (!Guid.TryParseExact(record.JobId, "N", out _)) throw new ArgumentException("Invalid publication job ID.");
        var path = Path.Combine(DirectoryPath, record.JobId + ".json");
        var temporary = path + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096,
                FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await JsonSerializer.SerializeAsync(stream, record, _json, ct);
                await stream.FlushAsync(ct);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite: true);
            if (record.State == PublishJobState.Queued) _hasQueued = true;
            else if (_hasQueued == true) _hasQueued = null;
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    private async Task PruneHistoryAsync(CancellationToken ct)
    {
        var completed = (await ReadAllAsync(ct)).Where(r => r.IsTerminal && r.CleanupCompleted)
            .OrderByDescending(r => r.UpdatedAt).ToArray();
        var cutoff = DateTimeOffset.UtcNow - (Settings.HistoryRetention > TimeSpan.Zero ? Settings.HistoryRetention : TimeSpan.FromDays(30));
        for (var i = 0; i < completed.Length; i++)
        {
            if (i >= Math.Max(1, Settings.MaxRetainedJobs) || completed[i].UpdatedAt < cutoff)
                File.Delete(Path.Combine(DirectoryPath, completed[i].JobId + ".json"));
        }
    }
}

/// <summary>Prevents the sweeper from treating a still-uploading site as abandoned before it is queued.</summary>
internal static class PublishStagingRegistry
{
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> Active = new(StringComparer.Ordinal);
    internal static bool IsActive(string path) => Active.ContainsKey(path);
    internal static IDisposable Track(string path)
    {
        Active.TryAdd(path, 0);
        return new Lease(path);
    }
    private sealed class Lease(string path) : IDisposable
    {
        public void Dispose() => Active.TryRemove(path, out _);
    }
}

/// <summary>Serializes a site's promotion, queue admission, and UI rename/delete within this appliance.</summary>
internal static class PublishDomainLocks
{
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim> Gates = new(StringComparer.OrdinalIgnoreCase);
    internal static async Task<IDisposable> AcquireAsync(string domain, CancellationToken ct = default)
    {
        var gate = Gates.GetOrAdd(domain, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        return new Lease(gate);
    }
    private sealed class Lease(SemaphoreSlim gate) : IDisposable
    {
        public void Dispose() => gate.Release();
    }
}
