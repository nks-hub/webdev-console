using System.IO.Compression;
using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NKS.WebDevConsole.Daemon.Binaries;

namespace NKS.WebDevConsole.Daemon.Tests;

/// <summary>Whole installs from a local catalog, with archives served from memory.</summary>
public sealed class BinaryManagerInstallTests : IDisposable
{
    // The binaries root is process-wide, so every test uses its own version.
    private readonly string _version = "0.1." + Random.Shared.Next(100000, 999999);
    private readonly Server _server = new();
    private readonly CatalogClient _catalog;
    private readonly BinaryManager _bm;

    private sealed class Server : HttpMessageHandler
    {
        public string Catalog { get; set; } = "";
        public bool ModuleAvailable { get; set; }
        public int ArchiveRequests;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var url = request.RequestUri!.ToString();
            if (url.Contains("mod_fcgid"))
                return ModuleAvailable ? Bytes(Zip("mod_fcgid-2.3.10/mod_fcgid.so")) : new HttpResponseMessage(HttpStatusCode.NotFound);
            if (!url.EndsWith(".zip")) return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Catalog) };
            Interlocked.Increment(ref ArchiveRequests);
            await Task.Delay(50, ct);
            return Bytes(Zip("Apache24/bin/httpd.exe", "Apache24/bin/httpd", "Apache24/modules/mod_ssl.so"));
        }

        private static HttpResponseMessage Bytes(byte[] body) => new(HttpStatusCode.OK) { Content = new ByteArrayContent(body) };

        private static byte[] Zip(params string[] names)
        {
            using var ms = new MemoryStream();
            using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
                foreach (var name in names)
                {
                    using var writer = new StreamWriter(zip.CreateEntry(name).Open());
                    writer.Write(name);
                }
            return ms.ToArray();
        }
    }

    public BinaryManagerInstallTests()
    {
        var http = new Mock<IHttpClientFactory>();
        http.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(() => new HttpClient(_server, disposeHandler: false));
        var downloads = from os in new[] { "windows", "linux", "macos" }
                        from arch in new[] { "x64", "arm64" }
                        select new { url = $"https://example.com/{_version}-{os}-{arch}.zip", os, arch, archive_type = "zip" };
        _server.Catalog = JsonSerializer.Serialize(new
        {
            apps = new { apache = new { name = "apache", releases = new[] { new { version = _version, major_minor = "0.1", downloads } } } },
        });
        _catalog = new CatalogClient(http.Object, NullLogger<CatalogClient>.Instance, new CatalogClientOptions { BaseUrl = "http://127.0.0.1:9999" });
        _bm = new BinaryManager(new BinaryDownloader(http.Object, NullLogger<BinaryDownloader>.Instance), _catalog, NullLogger<BinaryManager>.Instance);
    }

    public void Dispose()
    {
        var dir = _bm.GetInstallPath("apache", _version);
        if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        var cache = Path.Combine(_bm.Root, ".cache");
        if (!Directory.Exists(cache)) return;
        foreach (var file in Directory.GetFiles(cache, "mod_fcgid*")) File.Delete(file);
    }

    private string Module => Path.Combine(_bm.GetInstallPath("apache", _version), "modules", "mod_fcgid.so");

    [Fact]
    public async Task Apache_without_its_fcgid_module_is_not_installed_and_a_retry_works()
    {
        if (!OperatingSystem.IsWindows()) return;
        await _catalog.RefreshAsync();

        var error = await Assert.ThrowsAsync<BinaryInstallException>(() => _bm.EnsureInstalledAsync("apache", _version));

        Assert.Equal("module_download_failed", error.Code);
        Assert.False(_bm.IsInstalled("apache", _version));
        Assert.Empty(Directory.GetDirectories(Path.Combine(_bm.Root, "apache"), _version + "*"));

        _server.ModuleAvailable = true;
        await _bm.EnsureInstalledAsync("apache", _version);
        Assert.True(File.Exists(Module));

        // An install left without the module by an older version is completed.
        File.Delete(Module);
        await _bm.EnsureInstalledAsync("apache", _version);
        Assert.True(File.Exists(Module));
    }

    [Fact]
    public async Task Two_requests_for_one_version_install_it_once()
    {
        _server.ModuleAvailable = true;
        await _catalog.RefreshAsync();

        var both = await Task.WhenAll(_bm.EnsureInstalledAsync("apache", _version), _bm.EnsureInstalledAsync("apache", _version));

        Assert.Equal(both[0].InstallPath, both[1].InstallPath);
        Assert.Equal(1, _server.ArchiveRequests);
    }
}
