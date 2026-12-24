using System.ComponentModel;
using System.Text;
using CliWrap;
using CliWrap.Buffered;

namespace NKS.WebDevConsole.Daemon.Deploy;

/// <summary>Reads the git repository a site's source folder belongs to. Never changes it.</summary>
internal static class GitSource
{
    internal sealed record Head(string? Branch, string Commit);
    internal sealed record Commit(string Sha, string Message, string Author);

    private const int MaxCommits = 100;
    private static readonly TimeSpan QueryTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan CheckoutTimeout = TimeSpan.FromMinutes(30);

    /// <summary>What is checked out in the folder, or null when it is not in a git repository.</summary>
    public static async Task<Head?> HeadAsync(string source, CancellationToken ct)
    {
        if (!Directory.Exists(source)) return null;
        if (await LineAsync(source, ct, "rev-parse", "--verify", "--quiet", "HEAD") is not { } commit) return null;
        return new Head(await LineAsync(source, ct, "symbolic-ref", "--short", "--quiet", "HEAD"), commit);
    }

    /// <summary>Newest commit of a local branch, else of the same branch on origin; null when there is none.</summary>
    public static async Task<string?> FindBranchAsync(string source, string branch, CancellationToken ct) =>
        await LineAsync(source, ct, "rev-parse", "--verify", "--quiet", $"refs/heads/{branch}^{{commit}}")
        ?? await LineAsync(source, ct, "rev-parse", "--verify", "--quiet", $"refs/remotes/origin/{branch}^{{commit}}");

    /// <summary>
    /// Writes the files of a commit into <paramref name="target"/>. A temporary index keeps the
    /// repository's own index and working tree as they are.
    /// </summary>
    public static async Task ExportAsync(string source, string commit, string target, CancellationToken ct)
    {
        var root = await LineAsync(source, ct, "rev-parse", "--show-toplevel")
            ?? throw new InvalidOperationException($"{source} is not in a git repository.");
        var prefix = (await LineAsync(source, ct, "rev-parse", "--show-prefix"))?.TrimEnd('/') ?? "";
        var index = Path.Combine(Path.GetTempPath(), $"wdc-deploy-{Guid.NewGuid():N}.index");
        try
        {
            var tree = prefix.Length == 0 ? commit : $"{commit}:{prefix}";
            foreach (var arguments in new[]
            {
                new[] { "read-tree", tree },
                ["checkout-index", "--all", "--force", $"--prefix={target.Replace('\\', '/').TrimEnd('/')}/"],
            })
            {
                var result = await RunAsync(root, CheckoutTimeout, ct, arguments, index);
                if (result.ExitCode != 0)
                    throw new InvalidOperationException($"git {arguments[0]} failed: {result.StandardError.Trim()}");
            }
            if (File.Exists(Path.Combine(target, ".gitmodules")))
                throw new InvalidOperationException(
                    "The branch uses git submodules, which a deploy of a branch does not include. Deploy the folder instead.");
        }
        finally
        {
            File.Delete(index);
        }
    }

    /// <summary>
    /// Commits after <paramref name="from"/> up to <paramref name="to"/> that touch the folder,
    /// newest first; null when git does not know <paramref name="from"/> any more.
    /// </summary>
    public static async Task<IReadOnlyList<Commit>?> CommitsAsync(string source, string from, string to, CancellationToken ct)
    {
        var log = await RunAsync(source, QueryTimeout, ct,
            ["log", $"--max-count={MaxCommits}", "--format=%H%x1f%s%x1f%an", $"{from}..{to}", "--", "."]);
        return log.ExitCode != 0
            ? null
            : Lines(log.StandardOutput).Select(l => l.Split('\x1f'))
                .Where(p => p.Length == 3).Select(p => new Commit(p[0], p[1], p[2])).ToList();
    }

    /// <summary>Changed files with their git status letter, relative to the folder; null when git cannot compare.</summary>
    /// <param name="to">Null compares with the files on disk.</param>
    public static async Task<IReadOnlyList<(char Status, string File)>?> ChangedFilesAsync(
        string source, string from, string? to, CancellationToken ct)
    {
        string[] range = to is null ? [from] : [from, to];
        var diff = await RunAsync(source, QueryTimeout, ct,
            ["diff", "--name-status", "--no-renames", "--relative", "-z", .. range, "--", "."]);
        if (diff.ExitCode != 0) return null;
        var fields = diff.StandardOutput.Split('\0', StringSplitOptions.RemoveEmptyEntries);
        var files = new List<(char, string)>();
        for (var i = 0; i + 1 < fields.Length; i += 2) files.Add((fields[i][0], fields[i + 1]));
        if (to is null)
        {
            var untracked = await RunAsync(source, QueryTimeout, ct, ["ls-files", "--others", "--exclude-standard", "-z"]);
            files.AddRange(untracked.StandardOutput.Split('\0', StringSplitOptions.RemoveEmptyEntries).Select(f => ('A', f)));
        }
        return files;
    }

    private static async Task<string?> LineAsync(string dir, CancellationToken ct, params string[] arguments)
    {
        var result = await RunAsync(dir, QueryTimeout, ct, arguments);
        return result.ExitCode == 0 && result.StandardOutput.Trim() is { Length: > 0 } line ? line : null;
    }

    private static IEnumerable<string> Lines(string text) =>
        text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static async Task<BufferedCommandResult> RunAsync(
        string dir, TimeSpan timeout, CancellationToken ct, IReadOnlyList<string> arguments, string? index = null)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(timeout);
        try
        {
            return await Cli.Wrap("git").WithArguments(arguments).WithWorkingDirectory(dir)
                .WithEnvironmentVariables(e =>
                {
                    // Without it `git diff` may rewrite the index of the user's repository.
                    e.Set("GIT_OPTIONAL_LOCKS", "0").Set("GIT_TERMINAL_PROMPT", "0");
                    if (index is not null) e.Set("GIT_INDEX_FILE", index);
                })
                .WithValidation(CommandResultValidation.None)
                .ExecuteBufferedAsync(Encoding.UTF8, limit.Token);
        }
        catch (Win32Exception)
        {
            var now = DateTimeOffset.UtcNow;
            return new BufferedCommandResult(127, now, now, "", "git is not installed or not in PATH");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException($"git {arguments[0]} did not finish within {(int)timeout.TotalSeconds} s and was stopped");
        }
    }
}
