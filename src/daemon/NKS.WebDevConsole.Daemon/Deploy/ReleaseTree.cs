using System.Collections.Concurrent;

namespace NKS.WebDevConsole.Daemon.Deploy;

/// <summary>
/// The folder layout of one deploy target: <c>releases/</c>, <c>shared/</c>, the
/// <c>current</c> link and the <c>.dep/</c> state files. Everything that changes which release
/// is live (deploy, rollback, file restore) goes through <see cref="SwitchTo"/>.
/// </summary>
internal sealed class ReleaseTree
{
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Locks =
        new(OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);

    public ReleaseTree(string target)
    {
        Root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(target));
    }

    public string Root { get; }
    public string Releases => Path.Combine(Root, "releases");
    public string Shared => Path.Combine(Root, "shared");
    public string Current => Path.Combine(Root, "current");
    private string StateDir => Path.Combine(Root, ".dep");
    private string CurrentState => Path.Combine(StateDir, "current_release");
    private string PreviousState => Path.Combine(StateDir, "previous_release");

    public void Create()
    {
        Directory.CreateDirectory(Releases);
        Directory.CreateDirectory(Shared);
        Directory.CreateDirectory(StateDir);
    }

    /// <summary>
    /// Folder of the live release, or null when nothing is deployed. Where links are not
    /// allowed <c>current</c> is a plain copy, so the state file says which release it holds.
    /// </summary>
    public string? ActiveRelease()
    {
        if (!Directory.Exists(Current)) return null;
        var link = new DirectoryInfo(Current).LinkTarget;
        return link is null ? ReadState(CurrentState) : Path.GetFullPath(link, Root);
    }

    /// <summary>The release that was live before the current one, when its folder still exists.</summary>
    public string? PreviousRelease() => ReadState(PreviousState);

    /// <summary>Folder of a release by its id, or null when it does not exist or is not a plain name.</summary>
    public string? FindRelease(string? releaseId)
    {
        if (string.IsNullOrWhiteSpace(releaseId) || releaseId is "." or ".."
            || releaseId.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
            || releaseId.Contains('/') || releaseId.Contains('\\'))
            return null;
        var dir = Path.Combine(Releases, releaseId);
        return Directory.Exists(dir) ? dir : null;
    }

    public static bool SamePath(string? a, string? b) =>
        a is not null && b is not null && string.Equals(
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(a)),
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(b)),
            OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Makes <paramref name="releaseDir"/> live. The new link is prepared next to
    /// <c>current</c> first and the old one is only moved aside, so when any step fails the
    /// previous release stays (or is put back) in place.
    /// </summary>
    public void SwitchTo(string releaseDir)
    {
        if (!Directory.Exists(releaseDir))
            throw new DirectoryNotFoundException($"Release folder does not exist: {releaseDir}");

        Directory.CreateDirectory(StateDir);
        var before = ActiveRelease();
        var staged = Current + ".new";
        var retired = Current + ".old";
        Remove(staged);
        Remove(retired);

        try
        {
            Directory.CreateSymbolicLink(staged, releaseDir);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            // Windows without Developer Mode or admin rights: serve a full copy instead.
            Remove(staged);
            CopyTree(releaseDir, staged);
        }

        var hadCurrent = Directory.Exists(Current);
        if (hadCurrent) Directory.Move(Current, retired);
        else Remove(Current);
        try
        {
            Directory.Move(staged, Current);
        }
        catch
        {
            if (hadCurrent) Directory.Move(retired, Current);
            Remove(staged);
            throw;
        }

        File.WriteAllText(CurrentState, releaseDir);
        if (before is not null && !SamePath(before, releaseDir)) File.WriteAllText(PreviousState, before);
        try { Remove(retired); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* next switch removes it */ }
    }

    /// <summary>
    /// Allows one change of a target at a time. Waits up to <paramref name="wait"/> for the
    /// running one.
    /// </summary>
    public async Task<IDisposable> LockAsync(TimeSpan wait, CancellationToken ct)
    {
        var gate = Locks.GetOrAdd(Root, _ => new SemaphoreSlim(1, 1));
        if (!await gate.WaitAsync(wait, ct))
            throw new TimeoutException(
                $"Another deploy or rollback is still running in {Root} (waited {(int)wait.TotalSeconds} s).");
        return new Release(gate);
    }

    /// <summary>Deletes a link without touching what it points to, or a real folder with its content.</summary>
    internal static void Remove(string path)
    {
        var info = new DirectoryInfo(path);
        if (info.LinkTarget is not null)
        {
            if (OperatingSystem.IsWindows()) Directory.Delete(path);
            else File.Delete(path);
        }
        else if (info.Exists)
        {
            Directory.Delete(path, recursive: true);
        }
    }

    private static void CopyTree(string source, string dest)
    {
        Directory.CreateDirectory(dest);
        foreach (var file in Directory.EnumerateFiles(source))
            File.Copy(file, Path.Combine(dest, Path.GetFileName(file)), overwrite: true);
        foreach (var dir in Directory.EnumerateDirectories(source))
            CopyTree(dir, Path.Combine(dest, Path.GetFileName(dir)));
    }

    private static string? ReadState(string file)
    {
        if (!File.Exists(file)) return null;
        var dir = File.ReadAllText(file).Trim();
        return dir.Length > 0 && Directory.Exists(dir) ? dir : null;
    }

    private sealed class Release(SemaphoreSlim gate) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0) gate.Release();
        }
    }
}
