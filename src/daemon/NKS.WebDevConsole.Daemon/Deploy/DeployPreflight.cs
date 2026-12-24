using CliWrap;
using CliWrap.Buffered;

namespace NKS.WebDevConsole.Daemon.Deploy;

/// <summary>What a deploy of a host would change, and whether the project looks ready for it.</summary>
internal static class DeployPreflight
{
    /// <summary>
    /// <paramref name="State"/> is pass, warn, fail or skip; <paramref name="Code"/> names the
    /// sentence the GUI shows, with <paramref name="Count"/> in it. <paramref name="Output"/> is
    /// the text the tool printed.
    /// </summary>
    internal sealed record Check(string Name, string State, string Code, int Count = 0, string? Output = null);

    internal sealed record Changes(
        bool Known, string Reason, string? Branch, string? Commit, string? DeployedCommit,
        IReadOnlyList<GitSource.Commit> Commits, int FilesAdded, int FilesRemoved, int FilesModified,
        int Uncommitted, bool ComposerLockChanged)
    {
        public static Changes Unknown(string reason, string? branch = null, string? commit = null) =>
            new(false, reason, branch, commit, null, [], 0, 0, 0, 0, false);
    }

    private const int MaxLintFiles = 400;
    private const int MaxOutput = 2000;
    private static readonly TimeSpan LintTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ConsoleTimeout = TimeSpan.FromMinutes(2);
    private static readonly string[] NotOurCode = ["vendor", "node_modules", "temp", "log", "var", ".git", "storage"];
    private static readonly string[] ViteConfigs =
        ["vite.config.js", "vite.config.ts", "vite.config.mjs", "vite.config.mts", "vite.config.cjs", "vite.config.cts"];

    /// <param name="branch">Branch the host deploys, or null when it deploys the folder as it is.</param>
    /// <param name="deployed">Commit of the last successful deploy, if it was recorded.</param>
    public static async Task<Changes> ChangesAsync(string source, string? branch, string? deployed, CancellationToken ct)
    {
        if (await GitSource.HeadAsync(source, ct) is not { } head) return Changes.Unknown("no_git");
        var commit = branch is null ? head.Commit : await GitSource.FindBranchAsync(source, branch, ct);
        if (commit is null) return Changes.Unknown("branch_not_found", branch);
        var name = branch ?? head.Branch;
        if (deployed is null) return Changes.Unknown("nothing_to_compare", name, commit);

        var commits = await GitSource.CommitsAsync(source, deployed, commit, ct);
        var files = await GitSource.ChangedFilesAsync(source, deployed, branch is null ? null : commit, ct);
        if (commits is null || files is null) return Changes.Unknown("commit_gone", name, commit);
        var uncommitted = branch is null ? await GitSource.ChangedFilesAsync(source, "HEAD", null, ct) : [];
        return new Changes(true, "ok", name, commit, deployed, commits,
            files.Count(f => f.Status == 'A'), files.Count(f => f.Status == 'D'), files.Count(f => f.Status is not ('A' or 'D')),
            uncommitted?.Count ?? 0, files.Any(f => f.File == "composer.lock"));
    }

    /// <summary>Runs every check over the source folder. Starts the project's own console, so only on request.</summary>
    public static async Task<IReadOnlyList<Check>> RunAsync(
        string source, string php, string? deployed, IReadOnlyDictionary<string, string> envVars, CancellationToken ct)
    {
        if (!Directory.Exists(source)) return [new Check("source", "fail", "source_missing", Output: source)];

        var git = GitStatusAsync(source, ct);
        var lint = LintAsync(source, php, deployed, ct);
        var console = ConsoleAsync(source, php, envVars, ct);
        await Task.WhenAll(git, lint, console);
        return [await git, await lint, .. await console, Manifest(source)];
    }

    private static async Task<Check> GitStatusAsync(string source, CancellationToken ct)
    {
        if (await GitSource.HeadAsync(source, ct) is null) return new Check("git_status", "skip", "git_none");
        var files = await GitSource.ChangedFilesAsync(source, "HEAD", null, ct) ?? [];
        return files.Count == 0
            ? new Check("git_status", "pass", "git_clean")
            : new Check("git_status", "warn", "git_dirty", files.Count, Shorten(string.Join('\n', files.Select(f => $"{f.Status} {f.File}"))));
    }

    /// <summary>php -l over the files changed since the last deploy, or over the whole project when that is not known.</summary>
    private static async Task<Check> LintAsync(string source, string php, string? deployed, CancellationToken ct)
    {
        var changed = deployed is null ? null : await GitSource.ChangedFilesAsync(source, deployed, null, ct);
        var files = (changed is null
                ? PhpFiles(source)
                : changed.Where(f => f.Status != 'D').Select(f => Path.Combine(source, f.File))
                    .Where(f => f.EndsWith(".php", StringComparison.OrdinalIgnoreCase) && File.Exists(f)))
            .Take(MaxLintFiles).ToList();
        if (files.Count == 0) return new Check("php_lint", "skip", "lint_nothing");

        var errors = new System.Collections.Concurrent.ConcurrentBag<string>();
        try
        {
            await Parallel.ForEachAsync(files, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct },
                async (file, token) =>
                {
                    try
                    {
                        var result = await ExecuteAsync(php, ["-l", file], source, null, LintTimeout, token);
                        if (result.ExitCode != 0) errors.Add(Text(result));
                    }
                    catch (TimeoutException ex)
                    {
                        errors.Add(ex.Message);
                    }
                });
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return new Check("php_lint", "fail", "php_missing", Output: php);
        }
        return errors.IsEmpty
            ? new Check("php_lint", "pass", files.Count == MaxLintFiles ? "lint_ok_capped" : "lint_ok", files.Count)
            : new Check("php_lint", "fail", "lint_errors", errors.Count, Shorten(string.Join('\n', errors)));
    }

    /// <summary>Starting the console builds the DI container; its command list also says whether Doctrine can be asked.</summary>
    private static async Task<Check[]> ConsoleAsync(
        string source, string php, IReadOnlyDictionary<string, string> envVars, CancellationToken ct)
    {
        var script = File.Exists(Path.Combine(source, "bin", "console")) ? "bin/console"
            : File.Exists(Path.Combine(source, "artisan")) ? "artisan" : null;
        if (script is null)
            return [new Check("di_container", "skip", "console_none"), new Check("schema_validate", "skip", "schema_none")];
        try
        {
            var list = await ExecuteAsync(php, [script, "list", "--raw"], source, envVars, ConsoleTimeout, ct);
            if (list.ExitCode != 0)
                return [new Check("di_container", "fail", "console_failed", Output: Text(list)), new Check("schema_validate", "skip", "schema_none")];

            var started = new Check("di_container", "pass", "console_ok");
            var commands = list.StandardOutput.Split('\n').Select(l => l.Trim().Split(' ')[0]);
            var validate = commands.FirstOrDefault(c => c is "orm:validate-schema" or "doctrine:schema:validate");
            if (validate is null) return [started, new Check("schema_validate", "skip", "schema_none")];
            var schema = await ExecuteAsync(php, [script, validate, "--no-interaction"], source, envVars, ConsoleTimeout, ct);
            return [started, schema.ExitCode == 0
                ? new Check("schema_validate", "pass", "schema_ok")
                : new Check("schema_validate", "warn", "schema_differs", Output: Text(schema))];
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return [new Check("di_container", "fail", "php_missing", Output: php), new Check("schema_validate", "skip", "schema_none")];
        }
        catch (TimeoutException ex)
        {
            return [new Check("di_container", "fail", "console_failed", Output: ex.Message), new Check("schema_validate", "skip", "schema_none")];
        }
    }

    private static Check Manifest(string source)
    {
        if (!ViteConfigs.Any(f => File.Exists(Path.Combine(source, f)))) return new Check("manifest_check", "skip", "manifest_none");
        return Files(source, "manifest.json", depth: 5).FirstOrDefault(IsViteManifest) is { } found
            ? new Check("manifest_check", "pass", "manifest_ok", Output: Path.GetRelativePath(source, found))
            : new Check("manifest_check", "warn", "manifest_missing");
    }

    /// <summary>A web app manifest has the same file name; only Vite's maps sources to built files.</summary>
    private static bool IsViteManifest(string path)
    {
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(path));
            return doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object
                && doc.RootElement.EnumerateObject().Any(p =>
                    p.Value.ValueKind == System.Text.Json.JsonValueKind.Object && p.Value.TryGetProperty("file", out _));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            return false;
        }
    }

    private static IEnumerable<string> PhpFiles(string source) => Files(source, "*.php", depth: 20);

    private static IEnumerable<string> Files(string dir, string pattern, int depth)
    {
        var plain = new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
        foreach (var file in Directory.EnumerateFiles(dir, pattern, plain)) yield return file;
        if (depth == 0) yield break;
        foreach (var sub in Directory.EnumerateDirectories(dir, "*", plain))
        {
            if (NotOurCode.Contains(Path.GetFileName(sub), StringComparer.OrdinalIgnoreCase)) continue;
            foreach (var file in Files(sub, pattern, depth - 1)) yield return file;
        }
    }

    private static async Task<BufferedCommandResult> ExecuteAsync(
        string exe, string[] arguments, string dir, IReadOnlyDictionary<string, string>? envVars, TimeSpan timeout, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(timeout);
        var command = Cli.Wrap(exe).WithArguments(arguments).WithWorkingDirectory(dir).WithValidation(CommandResultValidation.None);
        if (envVars is not null) command = command.WithEnvironmentVariables(envVars.ToDictionary(p => p.Key, p => (string?)p.Value));
        try
        {
            return await command.ExecuteBufferedAsync(System.Text.Encoding.UTF8, limit.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException($"{string.Join(' ', arguments)} did not finish within {(int)timeout.TotalSeconds} s and was stopped");
        }
    }

    private static string Text(BufferedCommandResult result) =>
        Shorten(result.StandardError.Trim() is { Length: > 0 } error ? error : result.StandardOutput.Trim());

    private static string Shorten(string text) => text.Length <= MaxOutput ? text : text[..MaxOutput] + " …";
}
