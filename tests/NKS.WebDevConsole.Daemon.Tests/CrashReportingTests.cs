using System.Collections.Concurrent;
using System.Net.Http.Json;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NKS.WebDevConsole.Daemon.Services;
using Sentry.Extensibility;
using Sentry.Protocol.Envelopes;

namespace NKS.WebDevConsole.Daemon.Tests;

/// <summary>Reads what the crash reporter would put on the wire, through a transport that keeps it here.</summary>
[Collection("TelemetryConsent")]
public sealed class CrashReportingTests : IDisposable
{
    private const string Dsn = "https://key@o0.ingest.example.test/1";
    private readonly TelemetryConsent _consent = new();

    public void Dispose()
    {
        SentrySdk.Close();
        _consent.Revoke();
    }

    private sealed class Outbox : ITransport
    {
        public ConcurrentQueue<string> Sent { get; } = new();

        public async Task SendEnvelopeAsync(Envelope envelope, CancellationToken cancellationToken = default)
        {
            using var buffer = new MemoryStream();
            await envelope.SerializeAsync(buffer, null, cancellationToken);
            Sent.Enqueue(Encoding.UTF8.GetString(buffer.ToArray()));
        }
    }

    private async Task<(WebApplication App, Outbox Outbox, HttpClient Http)> StartAsync()
    {
        _consent.Save(enabled: true, crashReports: true, usageMetrics: false);
        var outbox = new Outbox();
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddSingleton(_consent);
        Assert.True(builder.AddCrashReporting(_consent, Dsn, pluginCount: 3, o => { o.Transport = outbox; o.TracesSampleRate = 1; }));
        var app = builder.Build();
        app.MapTelemetryEndpoints();
        app.MapGet("/api/sites/{domain}", (string domain, ILogger<CrashReportingTests> log) =>
        {
            log.LogInformation("Reading {Domain}", domain);
            try { throw new InvalidOperationException($"C:\\sites\\{domain} is broken"); }
            catch (Exception ex) { log.LogError(ex, "Reading {Domain} failed in {Path}", domain, $"C:\\sites\\{domain}"); }
            return Results.Ok();
        });
        await app.StartAsync();
        return (app, outbox, new HttpClient { BaseAddress = new Uri(app.Urls.First()) });
    }

    [Fact]
    public async Task Reports_leave_out_paths_domains_and_addresses()
    {
        var (app, outbox, http) = await StartAsync();
        await using var _ = app;
        using var __ = http;

        await http.GetAsync("/api/sites/shop.example?file=secret-file");
        await http.GetAsync("/no/such/shop.example");
        await SentrySdk.FlushAsync(TimeSpan.FromSeconds(5));

        var sent = string.Join("\n", outbox.Sent);
        Assert.DoesNotContain("shop.example", sent);
        Assert.DoesNotContain("secret-file", sent);
        Assert.DoesNotContain("127.0.0.1", sent);
        Assert.DoesNotContain(Environment.MachineName, sent, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain($"\"{Environment.UserName}\"", sent, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Reading {Domain} failed in {Path}", sent);
        Assert.Contains("System.InvalidOperationException", sent);
        Assert.Contains("plugin_count", sent);
        Assert.Single(outbox.Sent, e => e.Contains("\"type\":\"event\""));
        Assert.Single(outbox.Sent, e => e.Contains("{\"type\":\"transaction\",\"length\""));
    }

    [Fact]
    public async Task Withdrawing_consent_stops_the_reports_at_once()
    {
        var (app, outbox, http) = await StartAsync();
        await using var _ = app;
        using var __ = http;

        var saved = await http.PostAsJsonAsync("/api/telemetry/consent",
            new Dictionary<string, bool> { ["enabled"] = true, ["crashReports"] = false });
        saved.EnsureSuccessStatusCode();
        Assert.False(SentrySdk.IsEnabled);
        outbox.Sent.Clear();

        await http.GetAsync("/api/sites/shop.example");
        await SentrySdk.FlushAsync(TimeSpan.FromSeconds(2));

        Assert.Empty(outbox.Sent);
    }

    [Theory]
    [InlineData(false, false, Dsn)]
    [InlineData(true, false, Dsn)]
    [InlineData(true, true, "")]
    public void Nothing_is_registered_without_consent_or_a_dsn(bool enabled, bool crashReports, string dsn)
    {
        _consent.Save(enabled, crashReports, usageMetrics: false);

        Assert.False(WebApplication.CreateBuilder().AddCrashReporting(_consent, dsn, pluginCount: 0));
    }
}
