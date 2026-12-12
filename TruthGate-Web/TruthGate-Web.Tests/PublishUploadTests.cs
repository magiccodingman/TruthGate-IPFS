using System.Text;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TruthGate_Web.Models;
using TruthGate_Web.Services;
using Xunit;

namespace TruthGate_Web.Tests;

public sealed class PublishUploadTests
{
    [Fact]
    public async Task QuotedMultipartNamesAndRawAssetFolderSurvivePublication()
    {
        using var fixture = new Fixture();
        const string boundary = "truthgate-upload-test";
        var body = string.Join("", new[]
        {
            $"--{boundary}\r\nContent-Disposition: form-data; name=\"files[]\"; filename=\"index.html\"\r\nContent-Type: text/html\r\n\r\nsite\r\n",
            $"--{boundary}\r\nContent-Disposition: form-data; name=\"files[]\"; filename=\"raw/asset.txt\"\r\nContent-Type: text/plain\r\n\r\nasset\r\n",
            $"--{boundary}--\r\n"
        });
        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(body));
        var (jobId, count) = await fixture.Service.PublishFromMultipartStreamAsync(fixture.Domain, new MultipartReader(boundary, stream), CancellationToken.None);

        await fixture.Queue.ProcessAvailableOnceAsync(CancellationToken.None);

        Assert.Equal(2, count);
        Assert.Equal(PublishJobState.Succeeded, (await fixture.Queue.GetStatusAsync(jobId))!.State);
        Assert.Equal("asset", fixture.Kubo.Files[$"/production/sites/{fixture.Domain}/raw/asset.txt"]);
        Assert.DoesNotContain(fixture.Kubo.Directories, path => path.StartsWith($"/staging/uploads/{fixture.Domain}/", StringComparison.Ordinal));
    }

    [Fact]
    public async Task InvalidStreamedUploadCleansBothStagingTreesAndIsNeverAccepted()
    {
        using var fixture = new Fixture();
        const string boundary = "truthgate-upload-test";
        var body = $"--{boundary}\r\nContent-Disposition: form-data; name=\"files[]\"; filename=\"readme.txt\"\r\n\r\nno index\r\n--{boundary}--\r\n";
        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(body));

        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Service.PublishFromMultipartStreamAsync(
            fixture.Domain, new MultipartReader(boundary, stream), CancellationToken.None));

        Assert.Empty(await fixture.Queue.GetRecentAsync(fixture.Domain));
        Assert.DoesNotContain(fixture.Kubo.Directories, path => path.StartsWith($"/staging/uploads/{fixture.Domain}/", StringComparison.Ordinal));
        Assert.DoesNotContain(fixture.Kubo.Directories, path => path.StartsWith($"/staging/sites/{fixture.Domain}/", StringComparison.Ordinal));
    }

    [Fact]
    public async Task BrowserAdapterPreservesZeroLengthFiles()
    {
        using var fixture = new Fixture();
        var files = new (IBrowserFile File, string RelPath)[]
        {
            (new BrowserFile("index.html", "site"), "index.html"),
            (new BrowserFile("empty.txt", ""), "empty.txt")
        };
        var (jobId, count) = await fixture.Service.PublishFromBrowserFilesAsync(fixture.Domain, files, CancellationToken.None);

        await fixture.Queue.ProcessAvailableOnceAsync(CancellationToken.None);

        Assert.Equal(2, count);
        Assert.Equal(PublishJobState.Succeeded, (await fixture.Queue.GetStatusAsync(jobId))!.State);
        Assert.Equal("", fixture.Kubo.Files[$"/production/sites/{fixture.Domain}/empty.txt"]);
    }

    private sealed class BrowserFile(string name, string content) : IBrowserFile
    {
        public string Name => name;
        public long Size => Encoding.UTF8.GetByteCount(content);
        public DateTimeOffset LastModified => DateTimeOffset.UtcNow;
        public string ContentType => "application/octet-stream";
        public Stream OpenReadStream(long maxAllowedSize = 512000, CancellationToken cancellationToken = default)
            => new MemoryStream(Encoding.UTF8.GetBytes(content));
    }

    private sealed class Fixture : IDisposable
    {
        private readonly string _directory = Path.Combine(Path.GetTempPath(), "truthgate-upload-tests-" + Guid.NewGuid().ToString("N"));
        public string Domain { get; } = "upload-" + Guid.NewGuid().ToString("N") + ".example";
        public PublishingKubo Kubo { get; } = new();
        public PublishQueue Queue { get; }
        public TruthGatePublishService Service { get; }
        public Fixture()
        {
            var config = new PublishingConfig(new Config { Domains = [new EdgeDomain { Domain = Domain }] }, Path.Combine(_directory, "config.json"));
            var keys = new PublishingKeys();
            var options = Options.Create(new PublishQueueOptions { StorePath = _directory });
            var configuration = new ConfigurationBuilder().Build();
            Queue = new(Kubo, keys, config, NullLogger<PublishQueue>.Instance, new FilePublishJobStore(config, options), options, configuration);
            Service = new(config, Queue, Kubo, keys, configuration);
        }
        public void Dispose()
        {
            Queue.Dispose();
            Kubo.Dispose();
            if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
        }
    }
}
