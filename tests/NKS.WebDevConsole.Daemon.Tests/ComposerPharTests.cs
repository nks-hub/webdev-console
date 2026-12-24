using System.Net;
using System.Security.Cryptography;
using System.Text;
using NKS.WebDevConsole.Daemon.Sites;

namespace NKS.WebDevConsole.Daemon.Tests;

public sealed class ComposerPharTests : IDisposable
{
    private const string Phar = "new phar";
    private readonly string _dir = Directory.CreateTempSubdirectory("wdc-phar-test-").FullName;
    private string Target => Path.Combine(_dir, "composer.phar");

    public ComposerPharTests() => File.WriteAllText(Target, "old phar");
    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private sealed class Server(HttpStatusCode pharStatus, HttpStatusCode sumStatus, string sum) : HttpMessageHandler
    {
        public List<string> Urls { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Urls.Add(request.RequestUri!.ToString());
            var isSum = Urls[^1].EndsWith(".sha256sum");
            return Task.FromResult(new HttpResponseMessage(isSum ? sumStatus : pharStatus) { Content = new StringContent(isSum ? sum : Phar) });
        }
    }

    private static string Sum(string content) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(content))).ToLowerInvariant() + "  composer.phar\n";

    [Fact]
    public async Task VerifiedStableDownload_ReplacesThePhar()
    {
        var server = new Server(HttpStatusCode.OK, HttpStatusCode.OK, Sum(Phar));
        await ComposerPhar.InstallAsync(new HttpClient(server), Target, CancellationToken.None);

        Assert.Equal(Phar, File.ReadAllText(Target));
        Assert.All(server.Urls, u => Assert.Contains("/download/latest-stable/", u));
        Assert.Single(Directory.GetFiles(_dir));
    }

    public static TheoryData<HttpStatusCode, HttpStatusCode, string> Unusable => new()
    {
        { HttpStatusCode.OK, HttpStatusCode.OK, Sum("something else") },
        { HttpStatusCode.OK, HttpStatusCode.OK, "<html>maintenance</html>" },
        { HttpStatusCode.OK, HttpStatusCode.NotFound, "" },
        { HttpStatusCode.BadGateway, HttpStatusCode.OK, Sum(Phar) },
    };

    [Theory, MemberData(nameof(Unusable))]
    public async Task UnusableDownload_KeepsTheInstalledPhar(HttpStatusCode phar, HttpStatusCode sum, string text)
    {
        await Assert.ThrowsAsync<ComposerPhar.DownloadException>(() =>
            ComposerPhar.InstallAsync(new HttpClient(new Server(phar, sum, text)), Target, CancellationToken.None));

        Assert.Equal("old phar", File.ReadAllText(Target));
        Assert.Single(Directory.GetFiles(_dir));
    }
}
