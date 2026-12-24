using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using NKS.WebDevConsole.Daemon.Services;

namespace NKS.WebDevConsole.Daemon.Hosts;

internal enum HostsWriteOutcome { Written, Skipped, Failed }

/// <summary>
/// Single gate, reader and writer for the system hosts file.
///
/// The hosts editor (/api/hosts/apply, /api/hosts/restore) and the site
/// orchestrator (managed block refresh on every site apply) all do
/// read → modify → write on the same file. Without a shared gate, a site
/// apply running while the user saved the hosts editor could write back
/// content read before the editor's save, silently dropping it. And the
/// in-place truncate + write left an empty or partial hosts file if the
/// daemon died mid-write.
/// </summary>
public static class HostsFileWriter
{
    /// <summary>Held for the whole read-modify-write cycle by every hosts writer.</summary>
    public static readonly SemaphoreSlim Gate = new(1, 1);

    internal static string SystemPath => OperatingSystem.IsWindows()
        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "drivers", "etc", "hosts")
        : "/etc/hosts";

    // Without BOM: a BOM can break the first line for the resolver.
    private static readonly Encoding Utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    /// <summary>
    /// The file's text and the encoding to write it back in. A file that is not valid UTF-8 (an old
    /// ANSI code page) is read as Latin-1, which maps every byte to itself, so the user's lines survive.
    /// </summary>
    internal static async Task<(string Content, Encoding Encoding)> ReadAsync(string hostsPath, CancellationToken ct = default)
    {
        var bytes = await File.ReadAllBytesAsync(hostsPath, ct);
        var start = bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble) ? Encoding.UTF8.Preamble.Length : 0;
        try
        {
            return (new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(bytes, start, bytes.Length - start), Utf8);
        }
        catch (DecoderFallbackException)
        {
            return (Encoding.Latin1.GetString(bytes), Encoding.Latin1);
        }
    }

    /// <summary>
    /// Saves new hosts content: directly when this process may write the file, otherwise through the
    /// system's elevation prompt. The previous versions are kept as hosts.wdc-backup.1 to .5.
    /// </summary>
    internal static async Task<HostsWriteOutcome> SaveAsync(string hostsPath, string content, Encoding encoding, ILogger logger, CancellationToken ct = default)
    {
        // CI and e2e runs must not wait for somebody to answer an elevation prompt.
        if (EnvFlags.IsTruthy(Environment.GetEnvironmentVariable("NKS_WDC_SKIP_HOSTS_UAC")))
        {
            logger.LogWarning("NKS_WDC_SKIP_HOSTS_UAC=1 is set, hosts file write skipped. This is intended for CI/e2e tests only.");
            return HostsWriteOutcome.Skipped;
        }

        if (!OperatingSystem.IsWindows() || IsElevated())
        {
            try
            {
                RotateBackups(hostsPath);
                await WriteAsync(hostsPath, content, encoding, ct);
                await FlushDnsCacheAsync(logger, ct);
                return HostsWriteOutcome.Written;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogInformation("[hosts] direct write to {Path} failed ({Error}), asking for elevation", hostsPath, ex.Message);
            }
        }

        try
        {
            var written = OperatingSystem.IsWindows()
                ? await WriteThroughUacAsync(hostsPath, encoding.GetBytes(content), logger, ct)
                : await WriteThroughPromptAsync(hostsPath, encoding.GetBytes(content), logger, ct);
            return written ? HostsWriteOutcome.Written : HostsWriteOutcome.Failed;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            logger.LogWarning("[hosts] write through the elevation prompt failed: {Error}", ex.Message);
            return HostsWriteOutcome.Failed;
        }
    }

    /// <summary>
    /// Writes <paramref name="content"/> via a temp file in the same directory
    /// that replaces the original, keeping its access rights. Falls back to an
    /// in-place write when the file cannot be replaced (container bind mounts
    /// report EBUSY, Windows DNS client may hold it without delete sharing, or
    /// the directory is not writable while the file is).
    /// </summary>
    public static async Task WriteAsync(string hostsPath, string content, Encoding encoding, CancellationToken ct = default)
    {
        var dir = Path.GetDirectoryName(hostsPath);
        if (!string.IsNullOrEmpty(dir))
        {
            var tmp = Path.Combine(dir, $".{Path.GetFileName(hostsPath)}.wdc-{Guid.NewGuid():N}.tmp");
            try
            {
                var bytes = encoding.GetBytes(content);
                await using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, useAsync: true))
                {
                    await fs.WriteAsync(bytes, ct);
                    fs.Flush(flushToDisk: true);
                }
                if (OperatingSystem.IsWindows() && File.Exists(hostsPath))
                {
                    // A plain rename would give the file the folder's default rights and drop
                    // the ones an administrator added by hand.
                    File.Replace(tmp, hostsPath, null);
                    return;
                }
                if (!OperatingSystem.IsWindows() && File.Exists(hostsPath))
                {
                    try { File.SetUnixFileMode(tmp, File.GetUnixFileMode(hostsPath)); }
                    catch { /* keep default mode — still readable by the resolver */ }
                }
                File.Move(tmp, hostsPath, overwrite: true);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { /* best effort */ }
                ct.ThrowIfCancellationRequested();
            }
        }

        await File.WriteAllBytesAsync(hostsPath, encoding.GetBytes(content), ct);
    }

    private static void RotateBackups(string hostsPath)
    {
        if (!File.Exists(hostsPath)) return;
        for (var i = 4; i >= 1; i--)
        {
            var src = $"{hostsPath}.wdc-backup.{i}";
            if (File.Exists(src)) File.Move(src, $"{hostsPath}.wdc-backup.{i + 1}", overwrite: true);
        }
        File.Copy(hostsPath, $"{hostsPath}.wdc-backup.1", overwrite: true);
    }

    /// <summary>
    /// The script run after the UAC prompt. It carries the finished bytes, so nothing in the hosts
    /// file is ever interpreted by PowerShell, and it refuses when the file changed since it was read.
    /// </summary>
    internal static string ElevatedScript(string hostsPath, byte[] expected, byte[] content) => $$"""
        $ErrorActionPreference = 'Stop'
        $hostsPath = '{{hostsPath.Replace("'", "''")}}'
        $sha = [Security.Cryptography.SHA256]::Create()
        $current = [BitConverter]::ToString($sha.ComputeHash([IO.File]::ReadAllBytes($hostsPath))) -replace '-', ''
        if ($current -ne '{{Convert.ToHexString(SHA256.HashData(expected))}}') { exit 4 }
        for ($i = 4; $i -ge 1; $i--) {
            $src = "$hostsPath.wdc-backup.$i"
            if (Test-Path -LiteralPath $src) { Move-Item -LiteralPath $src "$hostsPath.wdc-backup.$($i + 1)" -Force }
        }
        Copy-Item -LiteralPath $hostsPath "$hostsPath.wdc-backup.1" -Force
        $file = Get-Item -LiteralPath $hostsPath -Force
        $readOnly = $file.IsReadOnly
        if ($readOnly) { $file.IsReadOnly = $false }
        [IO.File]::WriteAllBytes($hostsPath, [Convert]::FromBase64String('{{Convert.ToBase64String(content)}}'))
        if ($readOnly) { $file.IsReadOnly = $true }
        ipconfig /flushdns | Out-Null
        exit 0
        """;

    private static async Task<bool> WriteThroughUacAsync(string hostsPath, byte[] content, ILogger logger, CancellationToken ct)
    {
        var script = ElevatedScript(hostsPath, await File.ReadAllBytesAsync(hostsPath, ct), content);
        // Random name + CreateNew so nothing can pre-create or predict the path, and the file is
        // held open with read-only sharing while the elevated PowerShell runs, so another process
        // cannot swap its contents between the write and the approved execution.
        var scriptPath = Path.Combine(Path.GetTempPath(), $"nks-wdc-hosts-update-{Guid.NewGuid():N}.ps1");
        await NKS.WebDevConsole.Daemon.Config.SecretFile.WriteAllTextAsync(scriptPath, script, ct);
        var scriptLock = new FileStream(scriptPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            using var proc = Process.Start(new ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = $"-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{scriptPath}\"",
                UseShellExecute = true,
                Verb = "runas",
            });
            if (proc is null) return false;
            // Not cancellable: the script would be gone when the user agrees later.
            await proc.WaitForExitAsync(CancellationToken.None);
            if (proc.ExitCode != 0)
                logger.LogWarning("[hosts] elevated update exited with code {Code}{Reason}", proc.ExitCode,
                    proc.ExitCode == 4 ? " (the hosts file changed meanwhile)" : "");
            return proc.ExitCode == 0;
        }
        finally
        {
            scriptLock.Dispose();
            try { File.Delete(scriptPath); } catch { /* best effort */ }
        }
    }

    /// <summary>
    /// macOS: osascript's <c>with administrator privileges</c> (Touch ID or password). Linux: pkexec.
    /// Paths are passed as separate arguments, never through a shell string built here.
    /// </summary>
    private static async Task<bool> WriteThroughPromptAsync(string hostsPath, byte[] content, ILogger logger, CancellationToken ct)
    {
        var tmp = Path.Combine(Path.GetTempPath(), $"nks-wdc-hosts.{Guid.NewGuid():N}");
        try
        {
            await File.WriteAllBytesAsync(tmp, content, ct);
            var psi = new ProcessStartInfo { UseShellExecute = false, RedirectStandardError = true };
            if (OperatingSystem.IsMacOS())
            {
                psi.FileName = "/usr/bin/osascript";
                psi.ArgumentList.Add("-e");
                psi.ArgumentList.Add(
                    $"do shell script \"/bin/cp \" & quoted form of \"{AppleScriptString(tmp)}\" & \" \" & quoted form of \"{AppleScriptString(hostsPath)}\" " +
                    $"with prompt \"NKS WebDev Console needs permission to update {AppleScriptString(hostsPath)}.\" with administrator privileges");
            }
            else
            {
                psi.FileName = "pkexec";
                psi.ArgumentList.Add("/bin/cp");
                psi.ArgumentList.Add(tmp);
                psi.ArgumentList.Add(hostsPath);
            }

            using var p = Process.Start(psi);
            if (p is null) return false;
            var error = p.StandardError.ReadToEndAsync(CancellationToken.None);
            // Not cancellable: the file to copy would be gone when the user agrees later.
            await p.WaitForExitAsync(CancellationToken.None);
            if (p.ExitCode != 0)
            {
                logger.LogWarning("[hosts] {Tool} exited with {Code}: {Error}", psi.FileName, p.ExitCode, (await error).Trim());
                return false;
            }
            await FlushDnsCacheAsync(logger, ct);
            return true;
        }
        finally
        {
            try { File.Delete(tmp); } catch { /* best effort */ }
        }
    }

    // AppleScript strings use backslash escapes for " and \ only.
    private static string AppleScriptString(string value) => value.Replace("\\", "\\\\").Replace("\"", "\\\"");

    private static bool IsElevated()
    {
        if (!OperatingSystem.IsWindows()) return Environment.IsPrivilegedProcess;
        using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
        return new System.Security.Principal.WindowsPrincipal(identity)
            .IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
    }

    private static async Task FlushDnsCacheAsync(ILogger logger, CancellationToken ct)
    {
        (string File, string Args)[] commands =
            OperatingSystem.IsWindows() ? [("ipconfig", "/flushdns")]
            : OperatingSystem.IsMacOS() ? [("dscacheutil", "-flushcache"), ("killall", "-HUP mDNSResponder")]
            : [("resolvectl", "flush-caches"), ("systemd-resolve", "--flush-caches")];
        foreach (var (file, args) in commands)
        {
            try
            {
                using var process = Process.Start(new ProcessStartInfo { FileName = file, Arguments = args, UseShellExecute = false, CreateNoWindow = true });
                if (process is null) continue;
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(5));
                await process.WaitForExitAsync(timeout.Token);
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "DNS cache flush failed: {File} {Arguments}", file, args);
            }
        }
    }
}
