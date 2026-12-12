using System.Text.Json;
using System.Text.Json.Serialization;
using TruthGate_Web.Models;
using TruthGate_Web.Utils;

namespace TruthGate_Web.Services
{
    public interface IConfigService
    {
        /// <summary>Returns a deep copy snapshot of the current config.</summary>
        Config Get();

        /// <summary>Persists a detached snapshot, then publishes it to readers.</summary>
        Task SaveAsync(Config newConfig, CancellationToken ct = default);

        /// <summary>Mutates and persists one snapshot while serializing writers.</summary>
        Task UpdateAsync(Action<Config> mutator, CancellationToken ct = default);

        string ConfigPath { get; }
    }

    /// <summary>Lets derived read caches notice successful configuration changes.</summary>
    public interface IConfigVersionSource
    {
        long Version { get; }
    }

    /// <summary>
    /// The persistence boundary commits before returning. A failed write must leave the
    /// previously committed file intact; cancellation is honored before the rename.
    /// </summary>
    public interface IConfigPersistence
    {
        Task WriteAsync(string path, ReadOnlyMemory<byte> json, CancellationToken ct);
    }

    public sealed class AtomicConfigPersistence : IConfigPersistence
    {
        public async Task WriteAsync(string path, ReadOnlyMemory<byte> json, CancellationToken ct)
        {
            var directory = Path.GetDirectoryName(path)!;
            Directory.CreateDirectory(directory);
            var tempPath = Path.Combine(directory, $".{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");

            try
            {
                var options = new FileStreamOptions
                {
                    Mode = FileMode.CreateNew,
                    Access = FileAccess.Write,
                    Share = FileShare.None,
                    BufferSize = 16 * 1024,
                    Options = FileOptions.Asynchronous | FileOptions.WriteThrough
                };
                if (!OperatingSystem.IsWindows())
                    options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

                await using (var stream = new FileStream(tempPath, options))
                {
                    await stream.WriteAsync(json, ct).ConfigureAwait(false);
                    await stream.FlushAsync(ct).ConfigureAwait(false);
                    stream.Flush(flushToDisk: true);
                }

                ct.ThrowIfCancellationRequested();
                // Both paths are on the same filesystem. Never delete the last valid
                // file first, and never report a cancellation after the commit point.
                File.Move(tempPath, path, overwrite: true);
            }
            finally
            {
                try { File.Delete(tempPath); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }

    public sealed class ConfigService : IConfigService, IConfigVersionSource, IHostedService
    {
        // Retained solely to retire the old shared bootstrap credential from existing files.
        internal const string RetiredAdminHash = "/EUxvODjrpkTKnal6nVEAh2m+52H4OgXGEBLcE3xilcgZ8gbeE5ay/CfzYr9PCJ0";
        private const string EnvVarName = "TRUTHGATE_CONFIG_PATH";
        private readonly ILogger<ConfigService> _logger;
        private readonly SemaphoreSlim _mutex = new(1, 1);
        private readonly IConfigPersistence _persistence;
        private readonly string? _pathOverride;
        private readonly JsonSerializerOptions _jsonOptions = new()
        {
            WriteIndented = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            PropertyNamingPolicy = null
        };

        // JSON bytes are immutable after publication. Get never exposes a reference
        // retained by the service, and readers do not wait for slow filesystem writes.
        private sealed record Snapshot(long Version, byte[] Json);
        private Snapshot? _snapshot;
        private string? _configPath;

        public string ConfigPath => Volatile.Read(ref _configPath)
            ?? throw new InvalidOperationException("Configuration has not been loaded.");
        public long Version => CurrentSnapshot.Version;

        public ConfigService(ILogger<ConfigService> logger)
            : this(logger, new AtomicConfigPersistence())
        {
        }

        public ConfigService(
            ILogger<ConfigService> logger,
            IConfigPersistence persistence,
            string? configPath = null)
        {
            _logger = logger;
            _persistence = persistence;
            _pathOverride = configPath;
        }

        private Snapshot CurrentSnapshot => Volatile.Read(ref _snapshot)
            ?? throw new InvalidOperationException("Configuration has not been loaded.");

        public async Task StartAsync(CancellationToken cancellationToken)
        {
            await _mutex.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var path = _pathOverride
                    ?? Environment.GetEnvironmentVariable(EnvVarName)
                    ?? Environment.GetEnvironmentVariable(EnvVarName, EnvironmentVariableTarget.User)
                    ?? Environment.GetEnvironmentVariable(EnvVarName, EnvironmentVariableTarget.Machine);

                if (string.IsNullOrWhiteSpace(path))
                    throw new InvalidOperationException(
                        $"Environment variable '{EnvVarName}' is not set. " +
                        "Set it to the JSON config file path (supports ~ and relative paths).");

                path = ResolvePath(path);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);

                Config config;
                if (File.Exists(path))
                {
                    var json = await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false);
                    config = JsonSerializer.Deserialize<Config>(json, _jsonOptions) ?? new Config();
                }
                else
                {
                    _logger.LogInformation("Config file not found at '{Path}'. Starting with a new config.", path);
                    config = new Config();
                }

                var password = Environment.GetEnvironmentVariable(Config.BootstrapAdminPasswordEnvironmentVariable);
                var credentialsChanged = InitializeAccounts(config, password);
                if (config.Users.Count == 0)
                    _logger.LogWarning("No portal accounts are configured. Set {Variable} for one startup to provision an administrator.",
                        Config.BootstrapAdminPasswordEnvironmentVariable);
                var snapshot = new Snapshot((_snapshot?.Version ?? 0) + 1, Serialize(config));
                if (credentialsChanged)
                    await _persistence.WriteAsync(path, snapshot.Json, cancellationToken).ConfigureAwait(false);
                Volatile.Write(ref _configPath, path);
                Volatile.Write(ref _snapshot, snapshot);
                RetireGeneratedPassword(config);
            }
            finally { _mutex.Release(); }
        }

        internal static bool InitializeAccounts(Config config, string? bootstrapPassword)
        {
            var users = config.Users;
            var removed = users.RemoveAll(user => string.Equals(user.PasswordHashed, RetiredAdminHash, StringComparison.Ordinal));
            if (users.Count > 0 || string.IsNullOrWhiteSpace(bootstrapPassword)) return removed > 0;

            users.Add(new UserAccount { UserName = "admin", PasswordHashed = StringHasher.HashString(bootstrapPassword) });
            return true;
        }

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Config Get() => Deserialize(CurrentSnapshot.Json);

        public async Task SaveAsync(Config newConfig, CancellationToken ct = default)
        {
            ArgumentNullException.ThrowIfNull(newConfig);
            await _mutex.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                // Serialization detaches all caller-owned lists and objects before
                // either the disk file or the active snapshot can change.
                var next = new Snapshot(CurrentSnapshot.Version + 1, Serialize(newConfig));
                await _persistence.WriteAsync(ConfigPath, next.Json, ct).ConfigureAwait(false);
                Volatile.Write(ref _snapshot, next);
                RetireGeneratedPassword(Deserialize(next.Json));
            }
            finally { _mutex.Release(); }
        }

        public async Task UpdateAsync(Action<Config> mutator, CancellationToken ct = default)
        {
            ArgumentNullException.ThrowIfNull(mutator);
            await _mutex.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var current = CurrentSnapshot;
                var working = Deserialize(current.Json);
                mutator(working);
                var next = new Snapshot(current.Version + 1, Serialize(working));
                await _persistence.WriteAsync(ConfigPath, next.Json, ct).ConfigureAwait(false);
                Volatile.Write(ref _snapshot, next);
                RetireGeneratedPassword(working);
            }
            finally { _mutex.Release(); }
        }

        private void RetireGeneratedPassword(Config config)
        {
            var state = Environment.GetEnvironmentVariable("TRUTHGATE_STATE_PATH");
            if (string.IsNullOrWhiteSpace(state)) return;
            try { RetireGeneratedPassword(config, Path.Combine(state, "bootstrap-admin-password")); }
            catch (IOException) { _logger.LogWarning("Could not remove the retired bootstrap credential file."); }
            catch (UnauthorizedAccessException) { _logger.LogWarning("Could not remove the retired bootstrap credential file."); }
        }

        internal static void RetireGeneratedPassword(Config config, string file)
        {
            if (!File.Exists(file)) return;
            var password = File.ReadAllText(file);
            foreach (var user in config.Users.Where(user => user.UserName == "admin"))
            {
                try
                {
                    if (StringHasher.VerifyHash(password, user.PasswordHashed)) return;
                }
                catch (FormatException) { }
                catch (ArgumentException) { }
            }
            File.Delete(file);
        }

        private byte[] Serialize(Config config)
        {
            _ = config.Users;
            return JsonSerializer.SerializeToUtf8Bytes(config, _jsonOptions);
        }

        private Config Deserialize(byte[] json)
            => JsonSerializer.Deserialize<Config>(json, _jsonOptions)!;

        private static string ResolvePath(string raw)
        {
            var value = raw.Trim();
            if (value.StartsWith('~'))
            {
                var userDirectory = Environment.GetEnvironmentVariable("HOME")
                    ?? Environment.GetEnvironmentVariable("USERPROFILE")
                    ?? throw new InvalidOperationException("Cannot resolve '~' because HOME/USERPROFILE is not set.");
                value = Path.Combine(userDirectory,
                    value[1..].TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            }
            return Path.GetFullPath(value);
        }
    }
}
