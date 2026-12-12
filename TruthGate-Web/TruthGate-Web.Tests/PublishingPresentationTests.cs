using System.Diagnostics;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using TruthGate_Web.Models;
using TruthGate_Web.Services;
using TruthGate_Web.Utils;
using Xunit;

namespace TruthGate_Web.Tests;

public sealed class PublishingPresentationTests
{
    [Theory]
    [InlineData("renamed.example")]
    [InlineData("peer1.ipns.example")]
    public void RenamedAndWildcardHostsUseTheSamePersistedLeafAndConfiguredRoot(string host)
    {
        var domain = new EdgeDomain { Domain = "renamed.example", SiteFolderLeaf = "original.example", IpnsPeerId = "peer1" };
        var config = new PublishingConfig(new Config
        {
            Domains = [domain], IpnsWildCardSubDomain = new() { WildCardSubDomain = "ipns.example" }
        }, "/unused/config.json");
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        { ["SitesRootBasePath"] = "custom/websites" }).Build();
        using var services = new ServiceCollection().AddSingleton<IConfigService>(config)
            .AddSingleton<IConfiguration>(configuration)
            .AddSingleton<IWebHostEnvironment>(new PublishingHostEnvironment()).BuildServiceProvider();
        var context = new DefaultHttpContext { RequestServices = services };
        context.Request.Host = new HostString(host);

        Assert.Equal("/custom/websites/original.example", DomainHelpers.GetMappedDomain(context));
    }

    [Theory]
    [InlineData("https://app.example/", false)]
    [InlineData("https://peer1.ipns.example/", false)]
    [InlineData("https://app.example/?name='quoted'", false)]
    [InlineData("https://app.example/", true)]
    public async Task GeneratedTgpScriptProbesConfiguredOriginOrUsesCompanion(string origin, bool companion)
    {
        // Run the actual generated JavaScript. A missing helper was swallowed by its inner catch,
        // so string matching or a C# template compilation test cannot detect the broken branch.
        const string script = """
            const vm = require('node:vm');
            const assert = require('node:assert/strict');
            let input = '';
            process.stdin.setEncoding('utf8');
            process.stdin.on('data', value => input += value);
            process.stdin.on('end', async () => {
              try {
                const { html, origin, companion } = JSON.parse(input);
                const calls = [], mounted = [], navigated = [];
                const location = {
                  hostname: 'public-gateway.example', origin: 'https://public-gateway.example',
                  pathname: '/ipns/peer/index.html', href: 'https://public-gateway.example/ipns/peer/index.html',
                  replace: url => navigated.push(url)
                };
                const document = {
                  body: { replaceChildren: child => mounted.push(child) },
                  createTextNode: value => ({ text: value }),
                  createElement: tag => ({ tag, style: {}, setAttribute() {}, addEventListener() {} })
                };
                const context = {
                  location, document, window: companion ? { ipfsCompanion: {} } : {},
                  URL, URLSearchParams, AbortController,
                  setTimeout: () => 1, clearTimeout() {},
                  fetch: async (url, options = {}) => {
                    calls.push({ url, method: options.method || 'GET' });
                    return { ok: true, json: async () => ({ tgp: 1, current: 'bafy-application' }) };
                  }
                };
                const js = html.match(/<script>([\s\S]*?)<\/script>/)[1];
                await vm.runInNewContext(js, context, { timeout: 1000 });
                if (companion) {
                  assert.deepEqual(navigated, ['https://dweb.link/ipfs/bafy-application']);
                  assert.equal(calls.filter(call => call.method === 'HEAD').length, 0);
                } else {
                  assert.equal(calls.filter(call => call.method === 'HEAD').length, 1, 'configured origin must be probed');
                  assert.equal(mounted.length, 1);
                  assert.equal(mounted[0].tag, 'iframe');
                  assert.equal(mounted[0].src, new URL(origin).toString());
                }
              } catch (error) { console.error(error); process.exitCode = 1; }
            });
            """;
        var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("TRUTHGATE_TEST_NODE") ?? "node")
        {
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            UseShellExecute = false, CreateNoWindow = true
        };
        start.ArgumentList.Add("-e");
        start.ArgumentList.Add(script);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Node.js 20+ is required for generated JavaScript tests.");
        var error = process.StandardError.ReadToEndAsync();
        await process.StandardInput.WriteAsync(JsonSerializer.Serialize(new { html = TgpTemplates.IndexHtml(origin), origin, companion }));
        process.StandardInput.Close();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try { await process.WaitForExitAsync(timeout.Token); }
        catch { process.Kill(entireProcessTree: true); throw; }
        Assert.True(process.ExitCode == 0, await error);
    }

    [Fact]
    public void DevelopmentPreviewInputsCannotTurnManagementHostIntoMappedContent()
    {
        var config = new PublishingConfig(new Config { Domains = [new EdgeDomain { Domain = "site.example" }] }, "/unused/config.json");
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        { ["DevEmulateHost"] = "site.example" }).Build();
        using var services = new ServiceCollection().AddSingleton<IConfigService>(config)
            .AddSingleton<IConfiguration>(configuration)
            .AddSingleton<IWebHostEnvironment>(new PublishingHostEnvironment { EnvironmentName = "Development" }).BuildServiceProvider();
        var context = new DefaultHttpContext { RequestServices = services };
        context.Request.Host = new HostString("ADMIN.Example.");
        context.Request.QueryString = new QueryString("?__host=site.example");
        context.Request.Headers["X-Dev-Host"] = "site.example";

        Assert.Equal("admin.example", DomainHelpers.GetEffectiveHost(context));
        Assert.Null(DomainHelpers.GetMappedDomain(context));
    }
}
