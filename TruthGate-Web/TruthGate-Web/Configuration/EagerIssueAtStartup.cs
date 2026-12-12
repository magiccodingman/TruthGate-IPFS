using TruthGate_Web.Services;

namespace TruthGate_Web.Configuration
{
    public sealed class EagerIssueAtStartup : IHostedService
    {
        private readonly IConfigService _config;
        private readonly LiveCertProvider _live;
        private readonly ILogger<EagerIssueAtStartup> _logger;

        public EagerIssueAtStartup(
            IConfigService config,
            LiveCertProvider live,
            ILogger<EagerIssueAtStartup> logger)
        {
            _config = config;
            _live = live;
            _logger = logger;
        }

        public async Task StartAsync(CancellationToken ct)
        {
            var hosts = _live.EnumerateDesiredHosts();

            try
            {
                await Parallel.ForEachAsync(hosts, new ParallelOptions
                {
                    MaxDegreeOfParallelism = 4,
                    CancellationToken = ct
                }, async (host, token) => await _live.WarmCacheAsync(host, token).ConfigureAwait(false));
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "[TLS] Failed to hydrate the certificate cache at startup");
            }
        }

        public Task StopAsync(CancellationToken ct) => Task.CompletedTask;
    }
}
