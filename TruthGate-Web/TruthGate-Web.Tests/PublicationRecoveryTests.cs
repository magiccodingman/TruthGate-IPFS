using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TruthGate_Web.Models;
using TruthGate_Web.Services;
using TruthGate_Web.Utils;
using Xunit;

namespace TruthGate_Web.Tests;

public sealed class PublicationRecoveryTests
{
    [Fact]
    public async Task AcceptedJobSurvivesStoreAndWorkerRecreationAndReportsTheFinalCid()
    {
        using var fixture = new Fixture();
        fixture.Kubo.Put(fixture.Stage + "/index.html", "first deployment");
        var jobId = await fixture.Queue().EnqueueAsync(fixture.Job);
        var restarted = fixture.Queue();
        Assert.Equal(PublishJobState.Queued, (await restarted.GetStatusAsync(jobId))!.State);

        await restarted.RecoverInterruptedAsync(CancellationToken.None);
        await restarted.ProcessAvailableOnceAsync(CancellationToken.None);

        var status = await restarted.GetStatusAsync(jobId);
        Assert.NotNull(status);
        Assert.Equal(PublishJobState.Succeeded, status.State);
        var actualCid = fixture.Kubo.Hash(fixture.Site);
        Assert.Equal(actualCid, status.ResultCid);
        Assert.Equal(actualCid, fixture.Config.Get().Domains[0].LastPublishedCid);
        using var pointer = JsonDocument.Parse(fixture.Kubo.Files[fixture.Pointer + "/tgp.json"]);
        Assert.Equal(actualCid, pointer.RootElement.GetProperty("current").GetString());
        Assert.Contains(actualCid, fixture.Kubo.Pins);
        Assert.Equal(status.TgpCid, Assert.Single(fixture.Kubo.Published));
        Assert.True(fixture.Kubo.Files.ContainsKey(fixture.Site + "/ipns-key.json"));
        Assert.DoesNotContain(fixture.Stage, fixture.Kubo.Directories);
        Assert.DoesNotContain("/staging/pointers/" + jobId, fixture.Kubo.Directories);
    }

    [Fact]
    public async Task FailedSitePromotionRestoresBothPreviousRootsBeforeReportingFailure()
    {
        using var fixture = new Fixture();
        fixture.Kubo.Put(fixture.Site + "/index.html", "working old site");
        fixture.Kubo.Put(fixture.Pointer + "/tgp.json", "old pointer");
        var oldSite = fixture.Kubo.Hash(fixture.Site);
        var oldPointer = fixture.Kubo.Hash(fixture.Pointer);
        fixture.Kubo.Put(fixture.Stage + "/index.html", "new upload");
        var failures = 1;
        fixture.Kubo.Fail = request => request.Command == "/api/v0/files/cp" && request.Args[1] == fixture.Site && failures-- > 0
            ? "injected new site copy failure" : null;
        var queue = fixture.Queue();
        var jobId = await queue.EnqueueAsync(fixture.Job);

        await queue.ProcessAvailableOnceAsync(CancellationToken.None);

        Assert.Equal(PublishJobState.Failed, (await queue.GetStatusAsync(jobId))!.State);
        Assert.Equal(oldSite, fixture.Kubo.Hash(fixture.Site));
        Assert.Equal(oldPointer, fixture.Kubo.Hash(fixture.Pointer));
        Assert.Contains(oldSite, fixture.Kubo.Pins);
        Assert.Contains(oldPointer, fixture.Kubo.Pins);
        Assert.Empty(fixture.Kubo.Published);
        Assert.DoesNotContain(fixture.Stage, fixture.Kubo.Directories);
    }

    [Fact]
    public async Task FailedPointerPromotionRestoresAlreadyReplacedSite()
    {
        using var fixture = new Fixture();
        fixture.Kubo.Put(fixture.Site + "/index.html", "old site");
        fixture.Kubo.Put(fixture.Pointer + "/tgp.json", "old pointer");
        var oldSite = fixture.Kubo.Hash(fixture.Site);
        var oldPointer = fixture.Kubo.Hash(fixture.Pointer);
        fixture.Kubo.Put(fixture.Stage + "/index.html", "new site");
        var failures = 1;
        fixture.Kubo.Fail = request => request.Command == "/api/v0/files/cp" && request.Args[1] == fixture.Pointer && failures-- > 0
            ? "injected pointer copy failure" : null;
        var queue = fixture.Queue();
        var jobId = await queue.EnqueueAsync(fixture.Job);

        await queue.ProcessAvailableOnceAsync(CancellationToken.None);

        Assert.Equal(PublishJobState.Failed, (await queue.GetStatusAsync(jobId))!.State);
        Assert.Equal(oldSite, fixture.Kubo.Hash(fixture.Site));
        Assert.Equal(oldPointer, fixture.Kubo.Hash(fixture.Pointer));
        Assert.Empty(fixture.Kubo.Published);
    }

    [Fact]
    public async Task UncertainIpnsPublishIsJournaledAndRestartReplaysTheExactPreparedRelease()
    {
        using var fixture = new Fixture();
        fixture.Kubo.Put(fixture.Site + "/index.html", "old site");
        fixture.Kubo.Put(fixture.Pointer + "/tgp.json", "old pointer");
        fixture.Kubo.Put(fixture.Stage + "/index.html", "new site");
        fixture.Kubo.Fail = request => request.Command == "/api/v0/name/publish" ? "response unavailable" : null;
        var queue = fixture.Queue();
        var jobId = await queue.EnqueueAsync(fixture.Job);

        await queue.ProcessAvailableOnceAsync(CancellationToken.None);
        var interrupted = await fixture.Store().GetAsync(jobId);
        Assert.NotNull(interrupted);
        Assert.Equal(PublishJobState.RecoveryRequired, interrupted.State);
        Assert.True(interrupted.PublishAttempted);
        Assert.True(interrupted.Prepared);
        Assert.Contains(fixture.Stage, fixture.Kubo.Directories);
        var preparedSite = interrupted.SiteCid;
        var preparedPointer = interrupted.TgpCid;

        // Restart uses immutable checkpoint CIDs, even if staging contents subsequently change.
        fixture.Kubo.Put(fixture.Stage + "/index.html", "must not replace the prepared release");
        fixture.Kubo.Fail = null;
        var restarted = fixture.Queue();
        await restarted.RecoverInterruptedAsync(CancellationToken.None);
        await restarted.ProcessAvailableOnceAsync(CancellationToken.None);

        var completed = await restarted.GetStatusAsync(jobId);
        Assert.Equal(PublishJobState.Succeeded, completed!.State);
        Assert.Equal(2, completed.Attempts);
        Assert.Equal(preparedSite, completed.ResultCid);
        Assert.Equal(preparedSite, fixture.Kubo.Hash(fixture.Site));
        Assert.Equal(preparedPointer, fixture.Kubo.Hash(fixture.Pointer));
        Assert.Equal(preparedPointer, Assert.Single(fixture.Kubo.Published));
    }

    [Fact]
    public async Task InterruptedRemovalResumesFromJournalWithoutOriginalStaging()
    {
        using var fixture = new Fixture();
        fixture.Kubo.Ipfs["new-site"] = new() { ["index.html"] = "new site", ["ipns-key.json"] = "{}" };
        fixture.Kubo.Ipfs["new-pointer"] = new() { ["tgp.json"] = "{\"tgp\":1,\"current\":\"new-site\"}" };
        fixture.Kubo.Put(fixture.Site + "/index.html", "old site");
        fixture.Kubo.Put(fixture.Pointer + "/tgp.json", "old pointer");
        var record = await fixture.Store().CreateAsync(fixture.Job);
        record = record with
        {
            State = PublishJobState.Running, Attempts = 1, Prepared = true,
            SiteTarget = fixture.Site, TgpTarget = fixture.Pointer,
            SiteCid = "new-site", TgpCid = "new-pointer",
            PreviousSiteCid = fixture.Kubo.Hash(fixture.Site), PreviousTgpCid = fixture.Kubo.Hash(fixture.Pointer),
            KeyName = "known-key", PeerId = "known-peer"
        };
        await fixture.Store().SaveAsync(record);
        fixture.Kubo.Remove(fixture.Site); // Simulates a crash immediately after live-path removal.

        var restarted = fixture.Queue();
        await restarted.RecoverInterruptedAsync(CancellationToken.None);
        await restarted.ProcessAvailableOnceAsync(CancellationToken.None);

        Assert.Equal(PublishJobState.Succeeded, (await restarted.GetStatusAsync(record.JobId))!.State);
        Assert.Equal("new-site", fixture.Kubo.Hash(fixture.Site));
        Assert.Equal("new-pointer", fixture.Kubo.Hash(fixture.Pointer));
        Assert.Equal("new-site", fixture.Config.Get().Domains[0].LastPublishedCid);
    }

    [Fact]
    public async Task FailedRollbackRemainsRecoverableAndBlocksLaterJobsForThatDomain()
    {
        using var fixture = new Fixture();
        fixture.Kubo.Put(fixture.Site + "/index.html", "old site");
        fixture.Kubo.Put(fixture.Pointer + "/tgp.json", "old pointer");
        fixture.Kubo.Put(fixture.Stage + "/index.html", "new site");
        fixture.Kubo.Fail = request => request.Command == "/api/v0/files/cp" && request.Args[1] == fixture.Site ? "copies unavailable" : null;
        var queue = fixture.Queue();
        var first = await queue.EnqueueAsync(fixture.Job);
        var second = await queue.EnqueueAsync(fixture.Job with { StagingRoot = fixture.Stage + "-second" });

        await queue.ProcessAvailableOnceAsync(CancellationToken.None);

        Assert.Equal(PublishJobState.RecoveryRequired, (await queue.GetStatusAsync(first))!.State);
        Assert.Equal(PublishJobState.Queued, (await queue.GetStatusAsync(second))!.State);
        Assert.Contains(fixture.Stage, fixture.Kubo.Directories);
        Assert.Empty(fixture.Kubo.Published);
        fixture.Kubo.Fail = null;
        await queue.RetryAsync(first);
        await queue.ProcessAvailableOnceAsync(CancellationToken.None);
        Assert.Equal(PublishJobState.Succeeded, (await queue.GetStatusAsync(first))!.State);
    }

    [Fact]
    public async Task ReplayPinFailureCannotReleaseDomainWithSplitMappings()
    {
        using var fixture = new Fixture();
        fixture.Kubo.Put(fixture.Site + "/index.html", "old site");
        fixture.Kubo.Put(fixture.Pointer + "/tgp.json", "old pointer");
        fixture.Kubo.Put(fixture.Stage + "/index.html", "new site");
        var stagedPointer = fixture.Stage + "-pointer";
        fixture.Kubo.Put(stagedPointer + "/tgp.json", "new pointer");
        var secondStage = fixture.Stage + "-second";
        fixture.Kubo.Put(secondStage + "/index.html", "later site");
        var original = await fixture.Store().CreateAsync(fixture.Job);
        var record = original with
        {
            State = PublishJobState.Running, Attempts = 1, Prepared = true,
            SiteTarget = fixture.Site, TgpTarget = fixture.Pointer,
            SiteCid = fixture.Kubo.Hash(fixture.Stage), TgpCid = fixture.Kubo.Hash(stagedPointer),
            PreviousSiteCid = fixture.Kubo.Hash(fixture.Site), PreviousTgpCid = fixture.Kubo.Hash(fixture.Pointer),
            KeyName = "known-key", PeerId = "known-peer"
        };
        await fixture.Store().SaveAsync(record);
        fixture.Kubo.Remove(fixture.Site);
        fixture.Kubo.Mount(record.SiteCid!, fixture.Site);
        var queue = fixture.Queue();
        var second = await queue.EnqueueAsync(fixture.Job with { StagingRoot = secondStage });

        fixture.Kubo.Fail = request => request.Command is "/api/v0/pin/add" or "/api/v0/files/cp" ? "temporarily unavailable" : null;
        await queue.RecoverInterruptedAsync(CancellationToken.None);
        await queue.ProcessAvailableOnceAsync(CancellationToken.None);

        Assert.Equal(PublishJobState.RecoveryRequired, (await queue.GetStatusAsync(original.JobId))!.State);
        Assert.Contains(fixture.Stage, fixture.Kubo.Directories);
        Assert.Equal(PublishJobState.Queued, (await queue.GetStatusAsync(second))!.State);
        Assert.Empty(fixture.Kubo.Published);

        fixture.Kubo.Fail = null;
        await queue.RetryAsync(original.JobId);
        await queue.ProcessAvailableOnceAsync(CancellationToken.None);
        Assert.Equal(PublishJobState.Succeeded, (await queue.GetStatusAsync(original.JobId))!.State);
        Assert.Equal(PublishJobState.Succeeded, (await queue.GetStatusAsync(second))!.State);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"Hash\":\"\"}")]
    public async Task MalformedSuccessfulStatCannotRecordAbsentPreviousMapping(string body)
    {
        using var fixture = new Fixture();
        fixture.Kubo.Put(fixture.Site + "/index.html", "old site");
        fixture.Kubo.Put(fixture.Stage + "/index.html", "new site");
        var old = fixture.Kubo.Hash(fixture.Site);
        fixture.Kubo.Respond = request => request.Command == "/api/v0/files/stat" && request.Args[0] == fixture.Site
            ? new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent(body) }
            : null;
        var queue = fixture.Queue();
        var jobId = await queue.EnqueueAsync(fixture.Job);
        await queue.ProcessAvailableOnceAsync(CancellationToken.None);
        Assert.Equal(PublishJobState.Failed, (await queue.GetStatusAsync(jobId))!.State);
        Assert.False((await fixture.Store().GetAsync(jobId))!.Prepared);
        Assert.Equal(old, fixture.Kubo.Hash(fixture.Site));
        Assert.Empty(fixture.Kubo.Published);
    }

    [Fact]
    public async Task IdleJournalIndexNoticesNewJobsWithoutAChannelWake()
    {
        using var fixture = new Fixture();
        var store = fixture.Store();
        Assert.False(await store.HasQueuedAsync());
        var record = await store.CreateAsync(fixture.Job);
        Assert.True(await store.HasQueuedAsync());
        await store.SaveAsync(record with { State = PublishJobState.Running });
        Assert.False(await store.HasQueuedAsync());
        await store.SaveAsync(record);
        Assert.True(await fixture.Store().HasQueuedAsync());
    }

    [Fact]
    public async Task SuccessfulPublicationInvalidatesPreviouslyCachedSiteCid()
    {
        using var fixture = new Fixture();
        using var cache = new MemoryCache(new MemoryCacheOptions());
        fixture.Kubo.Put(fixture.Site + "/index.html", "old cached site");
        var oldCid = await IpfsGateway.ResolveMfsFolderToCidCachedAsync(fixture.Site, fixture.Kubo, cache, TimeSpan.FromMinutes(10));
        fixture.Kubo.Put(fixture.Stage + "/index.html", "new site");
        var queue = fixture.Queue();
        var jobId = await queue.EnqueueAsync(fixture.Job);

        await queue.ProcessAvailableOnceAsync(CancellationToken.None);

        Assert.Equal(PublishJobState.Succeeded, (await queue.GetStatusAsync(jobId))!.State);
        var current = await IpfsGateway.ResolveMfsFolderToCidCachedAsync(fixture.Site, fixture.Kubo, cache, TimeSpan.FromMinutes(10));
        Assert.NotEqual(oldCid, current);
        Assert.Equal(fixture.Kubo.Hash(fixture.Site), current);
    }

    [Fact]
    public async Task DurableStoreBoundsPendingJobsAndCompletedHistory()
    {
        using var fixture = new Fixture(new PublishQueueOptions { MaxPendingJobs = 1, MaxRetainedJobs = 1 });
        var first = await fixture.Store().CreateAsync(fixture.Job);
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Store().CreateAsync(fixture.Job));
        await fixture.Store().SaveAsync(first with { State = PublishJobState.Failed, CleanupCompleted = false });
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Store().CreateAsync(fixture.Job));
        await fixture.Store().SaveAsync(first with { State = PublishJobState.Failed, CleanupCompleted = true });
        var second = await fixture.Store().CreateAsync(fixture.Job);
        await fixture.Store().SaveAsync(second with { State = PublishJobState.Succeeded, CleanupCompleted = true });

        Assert.Equal(second.JobId, Assert.Single(await fixture.Store().ListAsync()).JobId);
        Assert.Null(await fixture.Store().GetAsync("../../config"));
    }

    [Fact]
    public async Task IncompleteCheckpointFailsClosedWithoutPreventingApplicationStartup()
    {
        using var fixture = new Fixture();
        var record = await fixture.Store().CreateAsync(fixture.Job);
        await fixture.Store().SaveAsync(record with { State = PublishJobState.Running, Prepared = true });

        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Store().ListAsync());
        using var queue = fixture.Queue();
        await queue.StartAsync(CancellationToken.None);
        await queue.StopAsync(CancellationToken.None);
        Assert.Empty(fixture.Kubo.Requests);
    }

    private sealed class Fixture : IDisposable
    {
        private readonly string _directory = Path.Combine(Path.GetTempPath(), "truthgate-publication-tests-" + Guid.NewGuid().ToString("N"));
        private readonly PublishQueueOptions _options;
        public readonly PublishingKubo Kubo = new();
        public readonly PublishingConfig Config;
        public readonly IConfiguration Configuration = new ConfigurationBuilder().Build();
        public readonly string Leaf = "test-" + Guid.NewGuid().ToString("N") + ".example";
        public string Stage => $"/staging/sites/{Leaf}/upload";
        public string Site => $"/production/sites/{Leaf}";
        public string Pointer => $"/production/pinned/tgp-{Leaf}";
        public PublishJob Job => new(Leaf, Leaf, "tgp-" + Leaf, Stage, "test");

        public Fixture(PublishQueueOptions? options = null)
        {
            _options = options ?? new();
            _options.StorePath = _directory;
            Config = new(new Config { Domains = [new EdgeDomain { Domain = Leaf, SiteFolderLeaf = Leaf, TgpFolderLeaf = "tgp-" + Leaf }] }, Path.Combine(_directory, "config.json"));
        }
        public FilePublishJobStore Store() => new(Config, Options.Create(_options));
        public PublishQueue Queue() => new(Kubo, new PublishingKeys(), Config, NullLogger<PublishQueue>.Instance,
            Store(), Options.Create(_options), Configuration);
        public void Dispose()
        {
            Kubo.Dispose();
            if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
        }
    }
}
