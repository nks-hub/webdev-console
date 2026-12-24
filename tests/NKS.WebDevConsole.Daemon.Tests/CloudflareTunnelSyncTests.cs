using System.Text.Json;
using NKS.WebDevConsole.Core.Models;
using NKS.WebDevConsole.Daemon.Cloudflare;
using NKS.WebDevConsole.Plugin.Cloudflare;

namespace NKS.WebDevConsole.Plugin.Cloudflare
{
    /// <summary>Same name and shape as the plugin's record, which the sync builds by reflection.</summary>
    public sealed record TunnelIngressRule(string Hostname, string Service, string? HttpHostHeader, string? OriginServerName, bool NoTLSVerify);
}

namespace NKS.WebDevConsole.Daemon.Tests
{
    public sealed class CloudflareTunnelSyncTests
    {
        private const string Ours = "tunnel-1.cfargotunnel.com";

        /// <summary>The plugin API's methods on an in-memory zone.</summary>
        public sealed class FakeApi
        {
            public List<(string Id, string Type, string Name, string Content)> Records { get; } = [];
            public List<TunnelIngressRule> Rules { get; private set; } = [];
            public string? RefuseUpsertOf { get; init; }
            public int Pages { get; init; } = 1;

            public Task<JsonElement> GetZoneAsync(string zoneId, CancellationToken ct) =>
                Task.FromResult(JsonSerializer.SerializeToElement(new { result = new { id = zoneId, name = "example.com" } }));

            public async Task UpsertCnameToTunnelAsync(string zoneId, string fullName, string tunnelId, CancellationToken ct)
            {
                await Task.Yield();
                if (fullName == RefuseUpsertOf) throw new InvalidOperationException("zone is read-only");
                Records.RemoveAll(r => r.Name == fullName);
                Records.Add(($"new-{fullName}", "CNAME", fullName, $"{tunnelId}.cfargotunnel.com"));
            }

            public Task<JsonElement> ListDnsRecordsAsync(string zoneId, CancellationToken ct) =>
                Task.FromResult(JsonSerializer.SerializeToElement(new
                {
                    result = Records.Select(r => new { id = r.Id, type = r.Type, name = r.Name, content = r.Content }),
                    result_info = new { total_pages = Pages },
                }));

            public Task<JsonElement> DeleteDnsRecordAsync(string zoneId, string recordId, CancellationToken ct)
            {
                Records.RemoveAll(r => r.Id == recordId);
                return Task.FromResult(default(JsonElement));
            }

            public Task<JsonElement> UpdateTunnelIngressAsync(string tunnelId, IReadOnlyList<TunnelIngressRule> rules, CancellationToken ct)
            {
                Rules = [.. rules];
                return Task.FromResult(default(JsonElement));
            }
        }

        private static SiteConfig Site(string domain, string subdomain, bool tunnel = true, bool enabled = true, bool ssl = false) => new()
        {
            Domain = domain,
            DocumentRoot = "C:/sites/" + domain,
            Enabled = enabled,
            SslEnabled = ssl,
            Cloudflare = new SiteCloudflareConfig { Enabled = tunnel, Subdomain = subdomain, ZoneId = "zone-1", ZoneName = "example.com" },
        };

        private static Task<CloudflareTunnelSync.Outcome> Sync(FakeApi api, params SiteConfig[] sites) =>
            CloudflareTunnelSync.RunAsync(api, "tunnel-1", sites, (80, 443), CancellationToken.None);

        [Fact]
        public void A_rule_from_the_configuration_route_leaves_the_other_parameters_at_their_defaults() =>
            Assert.Equal(new TunnelIngressRule("blog.example.com", "http://localhost:80", null, null, false),
                CloudflareEndpoints.NewRule(typeof(TunnelIngressRule).GetConstructors()[0], "blog.example.com", "http://localhost:80"));

        [Fact]
        public async Task TunnelTurnedOff_DeletesOurRecordButNotOnePointedElsewhere()
        {
            var api = new FakeApi();
            api.Records.Add(("1", "CNAME", "blog.example.com", Ours));
            api.Records.Add(("2", "CNAME", "shop.example.com", "hosting.example.net"));
            api.Records.Add(("3", "TXT", "blog.example.com", Ours));

            var outcome = await Sync(api, Site("blog.loc", "blog", tunnel: false), Site("shop.loc", "shop", tunnel: false));

            Assert.Equal(["2", "3"], api.Records.Select(r => r.Id));
            Assert.Equal("blog.example.com", Assert.Single(outcome.Deleted).Name);
        }

        [Fact]
        public async Task DeletedSite_AndARenamedAddress_LoseTheirRecords_AndAMissingZoneNameIsLookedUp()
        {
            var dir = Path.Combine(Path.GetTempPath(), "nks-tunnel-" + Guid.NewGuid().ToString("N"));
            try
            {
                var sites = new NKS.WebDevConsole.Daemon.Sites.SiteManager(
                    Microsoft.Extensions.Logging.Abstractions.NullLogger<NKS.WebDevConsole.Daemon.Sites.SiteManager>.Instance,
                    new NKS.WebDevConsole.Daemon.Config.TemplateEngine(), new NKS.WebDevConsole.Daemon.Config.AtomicWriter(),
                    Path.Combine(dir, "sites"), Path.Combine(dir, "generated"));
                var nameless = Site("new.loc", "new");
                nameless.Cloudflare!.ZoneName = "";
                await sites.CreateAsync(nameless);
                await sites.CreateAsync(Site("blog.loc", "blog"));
                await sites.CreateAsync(Site("shop.loc", "shop"));
                var api = new FakeApi();
                Task<CloudflareTunnelSync.Outcome> Run() => CloudflareTunnelSync.RunAsync(api, "tunnel-1", sites, (80, 443), CancellationToken.None);

                await Run();
                Assert.Equal(["blog.example.com", "new.example.com", "shop.example.com"], api.Records.Select(r => r.Name).Order());

                sites.Delete("blog.loc");
                await sites.UpdateAsync(Site("shop.loc", "store"));
                await Run();

                Assert.Equal(["new.example.com", "store.example.com"], api.Records.Select(r => r.Name).Order());
                Assert.Empty(sites.RetiredPublicHosts);
            }
            finally { Directory.Delete(dir, recursive: true); }
        }

        [Fact]
        public void RejectedToken_IsNotReportedAsAnOutage()
        {
            Assert.False(CloudflareEndpoints.IsUnreachable(new HttpRequestException("Cloudflare API: Authentication error")));
            Assert.False(CloudflareEndpoints.IsUnreachable(new HttpRequestException("403", null, System.Net.HttpStatusCode.Forbidden)));
            Assert.True(CloudflareEndpoints.IsUnreachable(new HttpRequestException("502", null, System.Net.HttpStatusCode.BadGateway)));
            Assert.True(CloudflareEndpoints.IsUnreachable(new HttpRequestException(HttpRequestError.NameResolutionError)));
            Assert.True(CloudflareEndpoints.IsUnreachable(new TaskCanceledException()));
        }

        [Fact]
        public async Task WhatTheSyncCannotDo_IsReported()
        {
            var incomplete = await Sync(new FakeApi(), Site("shop.loc", ""));
            Assert.Equal("shop.loc", Assert.Single(incomplete.Failures).Domain);

            // The record may be on a page the plugin does not return.
            var bigZone = await Sync(new FakeApi { Pages = 3 }, Site("blog.loc", "blog", tunnel: false));
            Assert.Equal("blog.example.com", Assert.Single(bigZone.Failures).Name);
        }

        [Fact]
        public async Task HostnameMovedToAnotherSite_StaysPublished()
        {
            var api = new FakeApi();
            var outcome = await Sync(api, Site("new.loc", "shop"), Site("old.loc", "SHOP", tunnel: false));

            Assert.Equal(Ours, Assert.Single(api.Records).Content);
            Assert.Empty(outcome.Deleted);
            Assert.Equal("new.loc", Assert.Single(api.Rules).HttpHostHeader);
        }

        [Fact]
        public async Task DisabledSite_IsTakenOffTheTunnel()
        {
            var api = new FakeApi();
            api.Records.Add(("1", "CNAME", "blog.example.com", Ours));

            await Sync(api, Site("blog.loc", "blog", enabled: false, ssl: true), Site("shop.loc", "shop", ssl: true));

            Assert.Equal("shop.example.com", Assert.Single(api.Records).Name);
            Assert.Equal(new TunnelIngressRule("shop.example.com", "https://localhost:443", "shop.loc", "shop.loc", true), Assert.Single(api.Rules));
        }

        [Theory]
        [InlineData(false, "", "http", "http://localhost:8080", null)]
        [InlineData(true, null, "http", "https://localhost:8443", "shop.loc")]
        // Written by default into every tunnel config, so neither is a choice of the user.
        [InlineData(true, "localhost:80", "http", "https://localhost:8443", "shop.loc")]
        [InlineData(false, "127.0.0.1:8080", "https", "http://localhost:8080", null)]
        [InlineData(true, "localhost:5173", "http", "http://localhost:5173", null)]
        [InlineData(false, "192.0.2.10:443", "https", "https://192.0.2.10:443", "shop.loc")]
        public void Rule_FollowsTheWebServerPorts_UnlessTheUserTypedAnotherService(
            bool ssl, string? localService, string protocol, string service, string? serverName)
        {
            var site = Site("shop.loc", "shop", ssl: ssl);
            site.Cloudflare!.LocalService = localService!;
            site.Cloudflare.Protocol = protocol;

            Assert.Equal(["shop.example.com", service, "shop.loc", serverName, serverName is not null],
                CloudflareTunnelSync.RuleArguments(site, (8080, 8443)));
        }

        [Fact]
        public async Task OneRefusedRecord_DoesNotStopTheOtherSites()
        {
            var api = new FakeApi { RefuseUpsertOf = "a.example.com" };
            var outcome = await Sync(api, Site("a.loc", "a"), Site("b.loc", "b"));

            Assert.Equal("zone is read-only", Assert.Single(outcome.Failures).Error);
            Assert.Equal("b.loc", Assert.Single(outcome.Published).Domain);
            Assert.Equal(2, api.Rules.Count);
        }
    }
}
