using System.Formats.Tar;
using System.IO.Compression;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;

using NKS.WebDevConsole.Core.Models;

using XZStream = SharpCompress.Compressors.Xz.XZStream;

namespace NKS.WebDevConsole.Daemon.Binaries;

/// <summary>
/// Downloads a binary release from its source URL into a destination folder.
/// Supports zip, tar.gz and tar.xz extraction plus single-file binaries.
/// Reports progress via callback.
/// </summary>
public sealed class BinaryDownloader
{
    private readonly HttpClient _http;
    private readonly ILogger<BinaryDownloader> _logger;

    public BinaryDownloader(IHttpClientFactory httpClientFactory, ILogger<BinaryDownloader> logger)
    {
        _http = httpClientFactory.CreateClient("binary-downloader");
        _http.Timeout = TimeSpan.FromMinutes(15); // big binaries
        _logger = logger;
    }

    public async Task<string> DownloadAsync(
        BinaryRelease release,
        string destinationDir,
        IProgress<DownloadProgress>? progress = null,
        CancellationToken ct = default)
    {
        Directory.CreateDirectory(destinationDir);
        var fileName = Path.GetFileName(new Uri(release.Url).AbsolutePath);
        if (string.IsNullOrEmpty(fileName)) fileName = $"{release.App}-{release.Version}.{release.ArchiveType}";
        var archivePath = Path.Combine(destinationDir, fileName);

        if (File.Exists(archivePath) && !HasArchiveSignature(archivePath, release.ArchiveType))
        {
            // A broken mirror once served an HTML error page as the .zip; never reuse that.
            _logger.LogWarning("Cached {Path} is not a {Type} archive — downloading again", archivePath, release.ArchiveType);
            File.Delete(archivePath);
        }
        if (File.Exists(archivePath))
        {
            // The cache dir is user-writable, so a cached archive is only reused
            // when it still matches the catalog hash; otherwise re-download.
            if (string.IsNullOrWhiteSpace(release.Sha256))
            {
                _logger.LogInformation("Archive already cached: {Path}", archivePath);
                return archivePath;
            }
            var cachedHash = await ComputeSha256Async(archivePath, ct);
            if (cachedHash.Equals(release.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                _logger.LogInformation("Archive already cached and SHA256-verified: {Path}", archivePath);
                return archivePath;
            }
            _logger.LogWarning("Cached archive {Path} does not match the catalog SHA256 — downloading again", archivePath);
            File.Delete(archivePath);
        }

        _logger.LogInformation("Downloading {App} {Version} from {Url}", release.App, release.Version, release.Url);

        using var req = new HttpRequestMessage(HttpMethod.Get, release.Url);
        if (!string.IsNullOrEmpty(release.UserAgent))
            req.Headers.UserAgent.ParseAdd(release.UserAgent);
        else
            req.Headers.UserAgent.Add(new ProductInfoHeaderValue("NKS-WebDevConsole", "1.0"));

        using var response = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException(
                $"Download of {release.App} {release.Version} failed: {release.Url} answered " +
                $"{(int)response.StatusCode} {response.ReasonPhrase}. Try another version.",
                null, response.StatusCode);

        var totalBytes = response.Content.Headers.ContentLength ?? -1;
        var tempPath = archivePath + ".tmp";

        await using (var contentStream = await response.Content.ReadAsStreamAsync(ct))
        await using (var fileStream = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            var buffer = new byte[81920];
            long downloaded = 0;
            int read;
            while ((read = await contentStream.ReadAsync(buffer, ct)) > 0)
            {
                await fileStream.WriteAsync(buffer.AsMemory(0, read), ct);
                downloaded += read;
                progress?.Report(new DownloadProgress(release.App, release.Version, downloaded, totalBytes));
            }
        }

        if (!HasArchiveSignature(tempPath, release.ArchiveType))
        {
            var webPage = File.ReadAllText(tempPath).TrimStart().StartsWith('<');
            try { File.Delete(tempPath); } catch { /* best-effort cleanup */ }
            throw new BinaryInstallException("not_an_archive",
                $"{release.App} {release.Version}: {release.Url} returned " +
                (webPage ? "a web page" : "a file that is not a " + release.ArchiveType + " archive") +
                " instead of the download. The mirror for this version is broken; try another version.");
        }

        // Integrity check BEFORE publishing the archive under its final
        // name — otherwise a poisoned upstream CDN/mirror could swap the
        // binary underneath us and BinaryManager would cheerfully extract
        // and execute a backdoored mysqld/php-cgi/httpd. When the catalog
        // entry carries an Sha256 we MUST match it; if it doesn't, log a
        // WARN so support bundles surface the gap and the maintainer can
        // backfill the entry (current static catalog has many unhashed
        // legacy rows — once those are populated this should hard-fail
        // on missing Sha256 too, mirroring the plugin downloader).
        if (!string.IsNullOrWhiteSpace(release.Sha256))
        {
            var actual = await ComputeSha256Async(tempPath, ct);
            if (!actual.Equals(release.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                try { File.Delete(tempPath); } catch { /* best-effort cleanup */ }
                throw new BinaryInstallException("sha_mismatch",
                    $"SHA256 mismatch for {release.App} {release.Version}: " +
                    $"expected {release.Sha256}, got {actual}. Refusing to install.");
            }
            _logger.LogInformation("SHA256 verified for {App} {Version}", release.App, release.Version);
        }
        else
        {
            _logger.LogWarning(
                "No SHA256 in catalog for {App} {Version} — install proceeds without integrity check",
                release.App, release.Version);
        }

        File.Move(tempPath, archivePath, overwrite: true);
        _logger.LogInformation("Downloaded {App} {Version} ({Size} bytes)", release.App, release.Version, new FileInfo(archivePath).Length);
        return archivePath;
    }

    /// <summary>
    /// True when the file starts with the magic bytes of <paramref name="archiveType"/>
    /// (zip, tar.gz/tgz, tar.xz). Other types (exe, bin) have no fixed signature and pass.
    /// </summary>
    internal static bool HasArchiveSignature(string path, string? archiveType)
    {
        byte[]? magic = archiveType?.ToLowerInvariant() switch
        {
            "zip" => [0x50, 0x4B],
            "tar.gz" or "tgz" => [0x1F, 0x8B],
            "tar.xz" => [0xFD, 0x37, 0x7A, 0x58, 0x5A, 0x00],
            _ => null,
        };
        if (magic is null) return true;
        var head = new byte[magic.Length];
        using var fs = File.OpenRead(path);
        return fs.ReadAtLeast(head, head.Length, throwOnEndOfStream: false) == head.Length && head.AsSpan().SequenceEqual(magic);
    }

    private static async Task<string> ComputeSha256Async(string path, CancellationToken ct)
    {
        using var stream = File.OpenRead(path);
        using var sha = System.Security.Cryptography.SHA256.Create();
        var hash = await sha.ComputeHashAsync(stream, ct);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    /// <summary>Whether <see cref="ExtractAsync"/> can unpack the catalog's archive type; no type means zip.</summary>
    internal static bool Supports(string? archiveType) =>
        archiveType?.ToLowerInvariant() is null or "" or "zip" or "tar.gz" or "tgz" or "tar.xz" or "txz" or "exe" or "bin" or "binary";

    public async Task<string> ExtractAsync(
        string archivePath,
        string destinationDir,
        CancellationToken ct = default,
        string? archiveType = null)
    {
        if (!File.Exists(archivePath))
            throw new FileNotFoundException("Archive not found", archivePath);

        Directory.CreateDirectory(destinationDir);
        _logger.LogInformation("Extracting {Archive} to {Dir} (type={Type})", Path.GetFileName(archivePath), destinationDir, archiveType ?? "auto");

        var ext = Path.GetExtension(archivePath).ToLowerInvariant();
        var hint = (archiveType ?? "").ToLowerInvariant();

        // Single-file binaries (cloudflared, caddy releases that ship as a
        // bare .exe; mkcert macOS/Linux releases that ship as a bare binary
        // with no extension at all — Path.GetExtension on
        // "mkcert-v1.4.4-darwin-arm64" returns ".4-darwin-arm64", which is
        // why we also accept the explicit catalog hint "bin"/"exe").
        if (hint is "bin" or "binary" or "exe" || ext is ".exe" or ".bin" or "")
        {
            var guessedName = Path.GetFileName(archivePath);
            // Re-name single-file binaries to their canonical executable name so
            // ResolveExecutable in BinaryManager can find them by looking for
            // `{app}.exe` / `{app}` in the install dir. Guess from the filename
            // stem — cloudflared-windows-amd64.exe → cloudflared.exe. The plugin
            // looks for the name without .exe on macOS and Linux.
            var stem = Path.GetFileNameWithoutExtension(guessedName);
            var canonical = stem.Contains("cloudflared", StringComparison.OrdinalIgnoreCase)
                ? OperatingSystem.IsWindows() ? "cloudflared.exe" : "cloudflared"
                : guessedName;
            var dest = Path.Combine(destinationDir, canonical);
            await Task.Run(() => File.Copy(archivePath, dest, overwrite: true), ct);
            // Bare-binary downloads arrive from GitHub as 0644 — no executable
            // bit. Without this the `chmod +x` step every user would otherwise
            // need to do manually, mkcert / cloudflared etc. fail with
            // EACCES the first time the plugin tries to run them. Tar/zip
            // extractors already honour in-archive mode bits; this path had
            // nothing to copy the bit from, so set it explicitly.
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                try
                {
                    var current = File.GetUnixFileMode(dest);
                    File.SetUnixFileMode(dest,
                        current | UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute);
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Could not set executable bit on {Path}", dest);
                }
            }
            return destinationDir;
        }

        // Tar-family archives are the canonical distribution format for the
        // Linux/macOS binaries our CI produces (apache/nginx/php/redis/mailpit/
        // caddy all ship either tar.gz or tar.xz). Route before the zip path
        // since .tar.gz / .tar.xz have compound extensions that Path.GetExtension
        // only sees as .gz / .xz.
        var fileName = Path.GetFileName(archivePath).ToLowerInvariant();
        var isTarGz = hint is "tar.gz" or "tgz"
            || fileName.EndsWith(".tar.gz", StringComparison.Ordinal)
            || fileName.EndsWith(".tgz", StringComparison.Ordinal);
        var isTarXz = hint is "tar.xz" or "txz"
            || fileName.EndsWith(".tar.xz", StringComparison.Ordinal)
            || fileName.EndsWith(".txz", StringComparison.Ordinal);

        if (isTarGz || isTarXz)
        {
            _logger.LogInformation(
                "Extracting tar archive via {Path}: {Archive}",
                isTarGz ? "System.Formats.Tar+GZipStream" : "System.Formats.Tar+SharpCompress.XZ",
                Path.GetFileName(archivePath));
            await Task.Run(() => ExtractTar(archivePath, destinationDir, isTarXz, ct), ct);
            _logger.LogInformation("Extraction complete: {Dir}", destinationDir);
            return destinationDir;
        }

        if (ext != ".zip" && hint != "zip")
            throw new NotSupportedException($"Archive format not supported: ext='{ext}' hint='{hint}'");

        _logger.LogInformation("Extracting zip archive via System.IO.Compression: {Archive}", Path.GetFileName(archivePath));

        // Explicit zip-slip defense on top of .NET 9's built-in `ExtractRelativeToDirectory`
        // check — the managed binary catalog is network-sourced and mirrors Apache
        // Lounge / PHP.net / mysql.com, all of which are high-value targets. Better to
        // fail loudly on a suspicious entry than trust a single layer of defense.
        await Task.Run(() =>
        {
            var destFull = Path.GetFullPath(destinationDir).TrimEnd(Path.DirectorySeparatorChar)
                         + Path.DirectorySeparatorChar;
            using var zip = ZipFile.OpenRead(archivePath);
            foreach (var entry in zip.Entries)
            {
                ct.ThrowIfCancellationRequested();

                // Skip anything containing a parent-directory segment, regardless of
                // separator style. .NET 9 already does this, but we keep the guard
                // explicit for defense-in-depth and so the intent is obvious in code.
                if (entry.FullName.Contains(".."))
                {
                    _logger.LogWarning(
                        "Skipping suspicious zip entry with parent-dir segment: {Entry}",
                        entry.FullName);
                    continue;
                }

                var relative = entry.FullName.Replace('/', Path.DirectorySeparatorChar);
                var destPath = Path.GetFullPath(Path.Combine(destinationDir, relative));

                // Resolved path must live strictly inside the destination root.
                if (!NKS.WebDevConsole.Daemon.Config.PathContainment.IsUnder(destFull, destPath))
                {
                    _logger.LogWarning(
                        "Skipping zip entry that would escape destination root: {Entry} → {Path}",
                        entry.FullName, destPath);
                    continue;
                }

                if (string.IsNullOrEmpty(entry.Name))
                {
                    // Directory entry (trailing slash) — create it.
                    Directory.CreateDirectory(destPath);
                    continue;
                }

                Directory.CreateDirectory(Path.GetDirectoryName(destPath)!);
                entry.ExtractToFile(destPath, overwrite: true);
            }
        }, ct);

        _logger.LogInformation("Extraction complete: {Dir}", destinationDir);
        return destinationDir;
    }

    /// <summary>
    /// Extract a tar.gz or tar.xz archive using System.Formats.Tar. The
    /// decompression stream is GZipStream (BCL) for .tar.gz or SharpCompress
    /// <see cref="XZStream"/> for .tar.xz — xz is not in the BCL. Applies
    /// the same zip-slip defense as the zip path: any entry containing a
    /// parent-dir segment or resolving outside the destination root is
    /// skipped with a warning, never extracted. On Unix, executable bits
    /// from the tar header are preserved so the extracted binary is
    /// launchable without an explicit chmod +x.
    /// </summary>
    private void ExtractTar(string archivePath, string destinationDir, bool isXz, CancellationToken ct)
    {
        var destFull = Path.GetFullPath(destinationDir).TrimEnd(Path.DirectorySeparatorChar)
                     + Path.DirectorySeparatorChar;

        using var fileStream = new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        using Stream decompressed = isXz
            ? new XZStream(fileStream)
            : new GZipStream(fileStream, CompressionMode.Decompress);
        using var tar = new TarReader(decompressed, leaveOpen: false);

        TarEntry? entry;
        while ((entry = tar.GetNextEntry()) is not null)
        {
            ct.ThrowIfCancellationRequested();

            var name = entry.Name;

            if (name.Contains(".."))
            {
                _logger.LogWarning(
                    "Skipping suspicious tar entry with parent-dir segment: {Entry}",
                    name);
                continue;
            }

            var relative = name.Replace('/', Path.DirectorySeparatorChar);
            var destPath = Path.GetFullPath(Path.Combine(destinationDir, relative));

            if (!NKS.WebDevConsole.Daemon.Config.PathContainment.IsUnder(destFull, destPath))
            {
                _logger.LogWarning(
                    "Skipping tar entry that would escape destination root: {Entry} -> {Path}",
                    name, destPath);
                continue;
            }

            switch (entry.EntryType)
            {
                case TarEntryType.Directory:
                case TarEntryType.DirectoryList:
                    Directory.CreateDirectory(destPath);
                    break;

                case TarEntryType.RegularFile:
                case TarEntryType.V7RegularFile:
                case TarEntryType.ContiguousFile:
                    Directory.CreateDirectory(Path.GetDirectoryName(destPath)!);
                    // Use ExtractToFile with overwrite so reinstalling a binary
                    // over an existing installation succeeds.
                    entry.ExtractToFile(destPath, overwrite: true);
                    TrySetUnixExecutableBit(destPath, entry.Mode);
                    break;

                case TarEntryType.SymbolicLink:
                case TarEntryType.HardLink:
                    // Cross-platform symlink creation inside the zip-slip
                    // sandbox is a can of worms we don't need — none of our
                    // catalog binaries rely on intra-archive links. Log and
                    // skip so extraction doesn't abort on the first link.
                    _logger.LogDebug("Skipping tar link entry: {Entry} -> {Target}", name, entry.LinkName);
                    break;

                default:
                    _logger.LogDebug("Skipping tar entry of type {Type}: {Entry}", entry.EntryType, name);
                    break;
            }
        }
    }

    /// <summary>
    /// On Linux/macOS, preserve the Unix executable bits carried by the tar
    /// entry so the extracted binary is launchable without a subsequent
    /// chmod +x. No-op on Windows (NTFS has no Unix mode). We only honour
    /// the execute bits — setting arbitrary modes from a network-sourced
    /// archive is a foot-gun.
    /// </summary>
    private static void TrySetUnixExecutableBit(string path, UnixFileMode mode)
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            return;

        const UnixFileMode executeBits =
            UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;

        if ((mode & executeBits) == 0)
            return;

        try
        {
            var current = File.GetUnixFileMode(path);
            File.SetUnixFileMode(path, current | (mode & executeBits));
        }
        catch
        {
            // Best-effort — mismatched filesystem (e.g. tmpfs mounted noexec)
            // or permission errors shouldn't abort extraction.
        }
    }
}

public sealed record DownloadProgress(string App, string Version, long Downloaded, long Total)
{
    public double PercentComplete => Total > 0 ? (double)Downloaded / Total * 100 : 0;
}

/// <summary>
/// An install failure the UI can explain without parsing the message.
/// <see cref="Code"/> is one of <c>not_an_archive</c>, <c>sha_mismatch</c>,
/// <c>no_build_for_platform</c>.
/// </summary>
public sealed class BinaryInstallException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}
