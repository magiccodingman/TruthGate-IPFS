using System.Text.Json.Serialization;

namespace TruthGate_Web.Models;

public sealed record PublishJob(string Domain, string SiteLeaf, string TgpLeaf, string StagingRoot, string Note);

[JsonConverter(typeof(JsonStringEnumConverter<PublishJobState>))]
public enum PublishJobState { Queued, Running, Succeeded, Failed, RecoveryRequired }

/// <summary>Safe administrative status; internal storage paths and key names stay in the journal.</summary>
public sealed record PublishJobStatus(
    string JobId, string Domain, PublishJobState State, DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt, int Attempts, string? ResultCid, string? TgpCid, string? Error);

/// <summary>Durable replay information. Immutable CIDs make every promotion repeatable after a crash.</summary>
public sealed record PublishJobRecord
{
    public int Version { get; init; } = 1;
    public required string JobId { get; init; }
    public required PublishJob Job { get; init; }
    public PublishJobState State { get; init; } = PublishJobState.Queued;
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; init; } = DateTimeOffset.UtcNow;
    public int Attempts { get; init; }
    public string? Error { get; init; }
    public bool Prepared { get; init; }
    public string? SiteTarget { get; init; }
    public string? TgpTarget { get; init; }
    public string? SiteCid { get; init; }
    public string? TgpCid { get; init; }
    public string? PreviousSiteCid { get; init; }
    public string? PreviousTgpCid { get; init; }
    public string? KeyName { get; init; }
    public string? PeerId { get; init; }
    // Set before publishing: after a lost response, replay instead of assuming the external record is unchanged.
    public bool PublishAttempted { get; init; }
    public bool CleanupCompleted { get; init; }

    [JsonIgnore] public bool IsTerminal => State is PublishJobState.Succeeded or PublishJobState.Failed;
    public PublishJobStatus ToStatus() => new(JobId, Job.Domain, State, CreatedAt, UpdatedAt, Attempts,
        State == PublishJobState.Succeeded ? SiteCid : null,
        State == PublishJobState.Succeeded ? TgpCid : null, Error);
}

public interface IPublishQueue
{
    ValueTask<string> EnqueueAsync(PublishJob job, CancellationToken ct = default);
    Task<PublishJobStatus?> GetStatusAsync(string jobId, CancellationToken ct = default);
    Task<IReadOnlyList<PublishJobStatus>> GetRecentAsync(string domain, CancellationToken ct = default);
    Task<PublishJobStatus> RetryAsync(string jobId, CancellationToken ct = default);
}

public interface IPublishRunner { }
