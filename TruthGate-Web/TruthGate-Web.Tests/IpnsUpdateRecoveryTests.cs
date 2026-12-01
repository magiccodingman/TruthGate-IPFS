using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TruthGate_Web.Models;
using TruthGate_Web.Services;
using Xunit;

namespace TruthGate_Web.Tests;

public sealed class IpnsUpdateRecoveryTests
{
    [Theory]
    [InlineData("copy")]
    [InlineData("pin")]
    public async Task ConnectedAcquisitionFailureDoesNotCommitAndTheSamePointerIsRetried(string failureKind)
    {
        using var kubo = CreateKubo();
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var config = Config(keepOld: false);
        var failures = 1;
        kubo.Fail = request => ((failureKind == "copy" && request.Command == "/api/v0/files/cp" && request.Args[0] == "/ipfs/target1") ||
                               (failureKind == "pin" && request.Command == "/api/v0/pin/add" && request.Args[0] == "target1")) && failures-- > 0
            ? "connected DAG temporarily unavailable" : null;
        var firstWorker = Worker(kubo, config, cache);

        await Assert.ThrowsAsync<HttpRequestException>(() => firstWorker.RunOnceForAsync("watch"));

        Assert.Equal("old-pointer", config.Get().IpnsKeys[0].CurrentCID);
        Assert.Contains("/production/pinned/watch-v001", kubo.Directories);
        Assert.Contains("/production/pinned/watch-v001-connected", kubo.Directories);
        Assert.DoesNotContain("/production/pinned/watch-v002", kubo.Directories);
        Assert.Contains("old-target", kubo.Pins);

        // A fresh worker resolves exactly the same pointer after the transient target failure.
        await Worker(kubo, config, cache).RunOnceForAsync("watch");

        Assert.Equal("pointer1", config.Get().IpnsKeys[0].CurrentCID);
        Assert.Equal("pointer1", kubo.Hash("/production/pinned/watch-v002"));
        Assert.Equal("target1", kubo.Hash("/production/pinned/watch-v002-connected"));
        Assert.Contains("target1", kubo.Pins);
        Assert.DoesNotContain("/production/pinned/watch-v001", kubo.Directories);
        Assert.DoesNotContain("/production/pinned/watch-v001-connected", kubo.Directories);
    }

    [Fact]
    public async Task ExistingPointerWithoutConnectedFolderIsRepairedEvenWhenConfigAlreadyMatches()
    {
        using var kubo = CreateKubo();
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var config = Config(keepOld: true);
        await config.UpdateAsync(value => value.IpnsKeys[0].CurrentCID = "pointer1");
        kubo.Mount("pointer1", "/production/pinned/watch-v002");
        kubo.Pins.Add("pointer1");

        await Worker(kubo, config, cache).RunOnceForAsync("watch");

        Assert.Equal("target1", kubo.Hash("/production/pinned/watch-v002-connected"));
        Assert.Contains("target1", kubo.Pins);
        Assert.Contains("/production/pinned/watch-v001-connected", kubo.Directories);
    }

    [Fact]
    public async Task IncompleteNewerPairNeverPrunesPreviousCompletePair()
    {
        using var kubo = CreateKubo();
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var config = Config(keepOld: false);
        kubo.Mount("pointer1", "/production/pinned/watch-v002");
        kubo.Pins.Add("pointer1");

        await Worker(kubo, config, cache).EnsureKeepOldPolicyAsync("watch");

        Assert.Contains("/production/pinned/watch-v001", kubo.Directories);
        Assert.Contains("/production/pinned/watch-v001-connected", kubo.Directories);
        Assert.Contains("/production/pinned/watch-v002", kubo.Directories);
        Assert.Contains("old-target", kubo.Pins);
        Assert.DoesNotContain(kubo.Requests, r => r.Command == "/api/v0/pin/rm");
    }

    [Fact]
    public async Task ConnectedFolderWithoutRecursivePinCannotTriggerPruning()
    {
        using var kubo = CreateKubo();
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var config = Config(keepOld: false);
        kubo.Mount("pointer1", "/production/pinned/watch-v002");
        kubo.Mount("target1", "/production/pinned/watch-v002-connected");
        kubo.Pins.Add("pointer1");

        await Worker(kubo, config, cache).EnsureKeepOldPolicyAsync("watch");

        Assert.Contains("/production/pinned/watch-v001", kubo.Directories);
        Assert.Contains("old-target", kubo.Pins);
        Assert.DoesNotContain(kubo.Requests, r => r.Command == "/api/v0/pin/rm");
    }

    [Fact]
    public async Task MetadataReadFailureCannotCommitAnApparentlyNonTgpPointer()
    {
        using var kubo = CreateKubo();
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var config = Config(keepOld: false);
        kubo.Fail = request => request.Command == "/api/v0/cat" ? "routing timed out" : null;

        await Assert.ThrowsAsync<HttpRequestException>(() => Worker(kubo, config, cache).RunOnceForAsync("watch"));

        Assert.Equal("old-pointer", config.Get().IpnsKeys[0].CurrentCID);
        Assert.Contains("/production/pinned/watch-v001-connected", kubo.Directories);
        Assert.DoesNotContain(kubo.Requests, r => r.Command == "/api/v0/pin/rm");
    }

    private static PublishingKubo CreateKubo()
    {
        var kubo = new PublishingKubo();
        kubo.Ipfs["pointer1"] = new() { ["tgp.json"] = "{\"tgp\":1,\"current\":\"target1\"}", ["index.html"] = "new pointer" };
        kubo.Ipfs["target1"] = new() { ["index.html"] = "new app" };
        kubo.Ipfs["old-pointer"] = new() { ["tgp.json"] = "{\"tgp\":1,\"current\":\"old-target\"}", ["index.html"] = "old pointer" };
        kubo.Ipfs["old-target"] = new() { ["index.html"] = "old app" };
        kubo.Mount("old-pointer", "/production/pinned/watch-v001");
        kubo.Mount("old-target", "/production/pinned/watch-v001-connected");
        kubo.Pins.UnionWith(["old-pointer", "old-target"]);
        return kubo;
    }

    private static PublishingConfig Config(bool keepOld) => new(new Config
    {
        IpnsKeys = [new IpnsKey { Name = "watch", Key = "peer-watch", AutoUpdateToPin = true,
            CurrentCID = "old-pointer", KeepOldCidPinned = keepOld }]
    }, "/unused/config.json");

    private static IpnsUpdateWorker Worker(PublishingKubo kubo, PublishingConfig config, IMemoryCache cache)
        => new(kubo, config, cache, NullLogger<IpnsUpdateWorker>.Instance, new PublishingKeys(), Options.Create(new IpnsUpdateOptions()));
}
