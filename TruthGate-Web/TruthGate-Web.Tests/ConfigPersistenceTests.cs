using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using TruthGate_Web.Models;
using TruthGate_Web.Services;
using Xunit;

namespace TruthGate_Web.Tests;

public sealed class ConfigPersistenceTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"truthgate-config-tests-{Guid.NewGuid():N}");

    [Fact]
    public void BootstrapRequiresAnExplicitSecretAndNeverOverwritesAnExistingAccount()
    {
        var fresh = new Config();
        Assert.False(ConfigService.InitializeAccounts(fresh, null));
        Assert.Empty(fresh.Users);
        Assert.True(ConfigService.InitializeAccounts(fresh, "fixture-first-credential"));
        var admin = Assert.Single(fresh.Users);
        Assert.Equal("admin", admin.UserName);
        Assert.True(TruthGate_Web.Utils.StringHasher.VerifyHash("fixture-first-credential", admin.PasswordHashed));
        Assert.False(ConfigService.InitializeAccounts(fresh, "unrelated-recovery-credential"));
        Assert.Same(admin, Assert.Single(fresh.Users));

        var legacy = new Config { Users = [new UserAccount { UserName = "operator", PasswordHashed = "existing" }] };
        Assert.False(ConfigService.InitializeAccounts(legacy, "unused-recovery-credential"));
        Assert.Equal("operator", Assert.Single(legacy.Users).UserName);
        legacy.Users.Add(new UserAccount { UserName = "admin", PasswordHashed = ConfigService.RetiredAdminHash });
        Assert.True(ConfigService.InitializeAccounts(legacy, null));
        Assert.Equal("operator", Assert.Single(legacy.Users).UserName);
    }

    [Fact]
    public void GeneratedCredentialRemainsRetrievableUntilPasswordRotation()
    {
        Directory.CreateDirectory(_directory);
        var path = Path.Combine(_directory, "bootstrap-admin-password");
        const string credential = "synthetic-generated-credential";
        File.WriteAllText(path, credential);
        var config = new Config();
        ConfigService.InitializeAccounts(config, credential);
        var reloaded = JsonSerializer.Deserialize<Config>(JsonSerializer.Serialize(config))!;
        ConfigService.RetireGeneratedPassword(reloaded, path);
        Assert.Equal(credential, File.ReadAllText(path));
        reloaded.Users[0].PasswordHashed = TruthGate_Web.Utils.StringHasher.HashString("rotated");
        ConfigService.RetireGeneratedPassword(reloaded, path);
        Assert.False(File.Exists(path));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedSaveOrUpdate_PreservesMemoryDiskAndVersion(bool update)
    {
        var persistence = new ControlledPersistence();
        var service = await CreateService(persistence);
        await service.SaveAsync(ConfigWithDomain("original.example"));
        var originalBytes = await File.ReadAllBytesAsync(service.ConfigPath);
        var originalVersion = service.Version;
        persistence.Failure = new IOException("Injected storage failure");

        await Assert.ThrowsAsync<IOException>(() => update
            ? service.UpdateAsync(config => config.Domains[0].Domain = "failed.example")
            : service.SaveAsync(ConfigWithDomain("failed.example")));

        Assert.Equal("original.example", service.Get().Domains[0].Domain);
        Assert.Equal(originalBytes, await File.ReadAllBytesAsync(service.ConfigPath));
        Assert.Equal(originalVersion, service.Version);

        persistence.Failure = null;
        await service.UpdateAsync(config => config.Domains[0].UseSSL = "true");
        var restarted = await CreateService(new AtomicConfigPersistence());
        Assert.Equal("original.example", restarted.Get().Domains[0].Domain);
        Assert.Equal("true", restarted.Get().Domains[0].UseSSL);
    }

    [Fact]
    public async Task CancelledWrite_DoesNotPublishAndReadersKeepSeeingCommittedSnapshot()
    {
        var persistence = new ControlledPersistence();
        var service = await CreateService(persistence);
        await service.SaveAsync(ConfigWithDomain("original.example"));
        var originalVersion = service.Version;
        persistence.Block = true;
        using var cancellation = new CancellationTokenSource();
        var saving = service.UpdateAsync(config => config.Domains[0].Domain = "cancelled.example", cancellation.Token);
        await persistence.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // A pending filesystem write must not block HTTP/TLS configuration readers.
        var snapshot = await Task.Run(service.Get).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("original.example", snapshot.Domains[0].Domain);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => saving);
        Assert.Equal(originalVersion, service.Version);
        Assert.Equal("original.example", service.Get().Domains[0].Domain);
        Assert.Equal("original.example", ReadDisk(service).Domains[0].Domain);
    }

    [Fact]
    public async Task CallerOwnedObjects_CannotMutateCommittedState()
    {
        var service = await CreateService(new AtomicConfigPersistence());
        var input = ConfigWithDomain("saved.example");
        await service.SaveAsync(input);
        input.Domains[0].Domain = "changed-outside-service.example";
        Assert.Equal("saved.example", service.Get().Domains[0].Domain);

        Config? escapedWorking = null;
        await service.UpdateAsync(config =>
        {
            escapedWorking = config;
            config.Domains[0].Domain = "updated.example";
        });
        escapedWorking!.Domains.Clear();
        service.Get().Domains.Clear();
        Assert.Equal("updated.example", service.Get().Domains[0].Domain);
        Assert.Equal("updated.example", ReadDisk(service).Domains[0].Domain);
    }

    [Fact]
    public async Task ConcurrentUpdates_AreSerializedWithoutLosingChanges()
    {
        var service = await CreateService(new AtomicConfigPersistence());
        await service.SaveAsync(new Config());
        await Task.WhenAll(Enumerable.Range(0, 20).Select(index => service.UpdateAsync(config =>
            config.Domains.Add(new EdgeDomain { Domain = $"site-{index}.example" }))));

        Assert.Equal(20, service.Get().Domains.Select(domain => domain.Domain).Distinct().Count());
        Assert.Equal(20, ReadDisk(service).Domains.Count);
        Assert.Empty(Directory.EnumerateFiles(_directory, "*.tmp"));
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(service.ConfigPath));
    }

    [Fact]
    public async Task AtomicWriter_CancellationAndRenameFailureCleanTemporaryFiles()
    {
        Directory.CreateDirectory(_directory);
        var path = Path.Combine(_directory, "config.json");
        var persistence = new AtomicConfigPersistence();
        var original = "{\"committed\":true}"u8.ToArray();
        await persistence.WriteAsync(path, original, CancellationToken.None);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => persistence.WriteAsync(path, "{}"u8.ToArray(), cancelled.Token));
        Assert.Equal(original, await File.ReadAllBytesAsync(path));

        var directoryDestination = Path.Combine(_directory, "is-a-directory");
        Directory.CreateDirectory(directoryDestination);
        await Assert.ThrowsAnyAsync<IOException>(() => persistence.WriteAsync(directoryDestination, "{}"u8.ToArray(), CancellationToken.None));
        Assert.True(Directory.Exists(directoryDestination));
        Assert.Empty(Directory.EnumerateFiles(_directory, "*.tmp"));
    }

    private async Task<ConfigService> CreateService(IConfigPersistence persistence)
    {
        var service = new ConfigService(NullLogger<ConfigService>.Instance, persistence, Path.Combine(_directory, "config.json"));
        await service.StartAsync(CancellationToken.None);
        return service;
    }

    private static Config ConfigWithDomain(string host) => new()
    {
        Domains = [new EdgeDomain { Domain = host }]
    };

    private static Config ReadDisk(ConfigService service)
        => JsonSerializer.Deserialize<Config>(File.ReadAllBytes(service.ConfigPath))!;

    private sealed class ControlledPersistence : IConfigPersistence
    {
        private readonly AtomicConfigPersistence _inner = new();
        public Exception? Failure { get; set; }
        public bool Block { get; set; }
        public TaskCompletionSource<bool> Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task WriteAsync(string path, ReadOnlyMemory<byte> json, CancellationToken ct)
        {
            if (Failure is not null)
                throw Failure;
            if (Block)
            {
                Entered.TrySetResult(true);
                await Task.Delay(Timeout.Infinite, ct);
            }
            await _inner.WriteAsync(path, json, ct);
        }
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory))
            Directory.Delete(_directory, recursive: true);
    }
}
