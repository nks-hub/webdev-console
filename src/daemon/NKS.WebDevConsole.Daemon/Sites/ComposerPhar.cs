using System.Security.Cryptography;

namespace NKS.WebDevConsole.Daemon.Sites;

/// <summary>Downloads the current stable composer.phar and puts it in place only once its checksum matches.</summary>
internal static class ComposerPhar
{
    // https://getcomposer.org/composer.phar is the development snapshot.
    internal const string StableUrl = "https://getcomposer.org/download/latest-stable/composer.phar";

    /// <summary>The download is unusable (server error, missing or different checksum); the installed phar is untouched.</summary>
    internal sealed class DownloadException(string message) : Exception(message);

    internal static async Task InstallAsync(HttpClient http, string pharPath, CancellationToken ct)
    {
        var partial = $"{pharPath}.{Guid.NewGuid():N}.partial";
        try
        {
            using (var response = await http.GetAsync(StableUrl, HttpCompletionOption.ResponseHeadersRead, ct))
            {
                EnsureOk(response, "composer.phar");
                await using var file = new FileStream(partial, FileMode.CreateNew, FileAccess.Write);
                await response.Content.CopyToAsync(file, ct);
            }

            string expected;
            using (var response = await http.GetAsync(StableUrl + ".sha256sum", ct))
            {
                EnsureOk(response, "composer.phar.sha256sum");
                // "<hex>  composer.phar"
                expected = (await response.Content.ReadAsStringAsync(ct))
                    .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
            }
            if (expected.Length != 64 || !expected.All(char.IsAsciiHexDigit))
                throw new DownloadException("getcomposer.org did not return a SHA-256 checksum for composer.phar");

            string actual;
            await using (var file = File.OpenRead(partial))
                actual = Convert.ToHexString(await SHA256.HashDataAsync(file, ct));
            if (!actual.Equals(expected, StringComparison.OrdinalIgnoreCase))
                throw new DownloadException($"composer.phar SHA-256 mismatch: expected {expected}, downloaded {actual.ToLowerInvariant()}");

            File.Move(partial, pharPath, overwrite: true);
        }
        finally
        {
            File.Delete(partial);
        }
    }

    private static void EnsureOk(HttpResponseMessage response, string file)
    {
        if (!response.IsSuccessStatusCode)
            throw new DownloadException($"HTTP {(int)response.StatusCode} from getcomposer.org for {file}");
    }
}
