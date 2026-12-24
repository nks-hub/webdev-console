using System.Text.Json;
using NKS.WebDevConsole.Core.Services;

namespace NKS.WebDevConsole.Daemon.Deploy;

/// <summary>One target of a site's deploy settings.</summary>
internal sealed record DeployHostSettings(
    string Name,
    string? LocalSourcePath,
    string? LocalTargetPath,
    IReadOnlyList<string>? SharedDirs,
    IReadOnlyList<string>? SharedFiles,
    string? PhpBinaryPath,
    bool ComposerInstall,
    bool RunMigrations,
    string? HealthCheckUrl,
    int SoakSeconds,
    bool AutoRollback,
    string? Branch)
{
    public bool HasLocalPaths => !string.IsNullOrWhiteSpace(LocalSourcePath) && !string.IsNullOrWhiteSpace(LocalTargetPath);
}

/// <summary>
/// The per-site deploy settings the GUI saves to <c>{DataRoot}/deploy-settings/{domain}.json</c>,
/// parsed once so a single deploy, a group deploy, a rollback and a snapshot all follow the same values.
/// </summary>
internal sealed record DeploySiteSettings(
    IReadOnlyList<DeployHostSettings> Hosts,
    bool SnapshotEnabled,
    int SnapshotRetentionDays,
    IReadOnlyList<LocalDeployBackend.HookSpec> Hooks,
    LocalDeployBackend.NotificationsConfig Notifications,
    int? KeepReleases,
    int LockTimeoutSeconds,
    bool AllowConcurrentHosts,
    IReadOnlyDictionary<string, string> EnvVars)
{
    private const int DefaultRetentionDays = 30;
    private const int DefaultLockTimeoutSeconds = 600;
    private const int DefaultSoakSeconds = 30;

    public static string PathFor(string domain)
    {
        var dir = Path.Combine(WdcPaths.DataRoot, "deploy-settings");
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, DeployRestHelpers.SanitiseDomainForFilename(domain) + ".json");
    }

    /// <summary>Settings of a site, or the defaults when none are saved yet.</summary>
    /// <exception cref="InvalidDataException">The file exists but is not a valid settings object.</exception>
    public static DeploySiteSettings Load(string domain)
    {
        var path = PathFor(domain);
        if (!File.Exists(path)) return Parse("{}");
        try
        {
            return Parse(File.ReadAllText(path));
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"Deploy settings of {domain} are not valid JSON: {ex.Message}", ex);
        }
    }

    public DeployHostSettings? FindHost(string? name) =>
        Hosts.FirstOrDefault(h => string.Equals(h.Name, name, StringComparison.OrdinalIgnoreCase));

    internal static DeploySiteSettings Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var snapshot = Child(root, "snapshot");
        var notifications = Child(root, "notifications");
        var advanced = Child(root, "advanced");

        var env = new Dictionary<string, string>();
        if (Child(advanced, "envVars") is { ValueKind: JsonValueKind.Object } vars)
            foreach (var p in vars.EnumerateObject())
                if (p.Value.ValueKind == JsonValueKind.String) env[p.Name] = p.Value.GetString()!;

        return new DeploySiteSettings(
            Hosts: Items(root, "hosts").Select(ParseHost).Where(h => h.Name.Length > 0).ToList(),
            SnapshotEnabled: Flag(snapshot, "enabled", false),
            SnapshotRetentionDays: Number(snapshot, "retentionDays") is > 0 and var days ? days : DefaultRetentionDays,
            Hooks: Items(root, "hooks").Select(ParseHook).OfType<LocalDeployBackend.HookSpec>().ToList(),
            Notifications: new LocalDeployBackend.NotificationsConfig(
                SlackWebhook: Text(notifications, "slackWebhook"),
                EmailRecipients: Strings(notifications, "emailRecipients"),
                NotifyOn: Strings(notifications, "notifyOn"),
                SmtpHost: Text(notifications, "smtpHost"),
                SmtpPort: Number(notifications, "smtpPort"),
                MailFrom: Text(notifications, "mailFrom")),
            KeepReleases: Number(advanced, "keepReleases"),
            LockTimeoutSeconds: Number(advanced, "lockTimeoutSeconds") is > 0 and var wait ? wait : DefaultLockTimeoutSeconds,
            AllowConcurrentHosts: Flag(advanced, "allowConcurrentHosts", true),
            EnvVars: env);
    }

    private static DeployHostSettings ParseHost(JsonElement h) => new(
        Name: Text(h, "name") ?? "",
        LocalSourcePath: Text(h, "localSourcePath"),
        LocalTargetPath: Text(h, "localTargetPath"),
        SharedDirs: Strings(h, "sharedDirs"),
        SharedFiles: Strings(h, "sharedFiles"),
        PhpBinaryPath: Text(h, "phpBinaryPath"),
        ComposerInstall: Flag(h, "composerInstall", false),
        RunMigrations: Flag(h, "runMigrations", false),
        HealthCheckUrl: Text(h, "healthCheckUrl"),
        SoakSeconds: Number(h, "soakSeconds") ?? DefaultSoakSeconds,
        AutoRollback: Flag(h, "autoRollback", true),
        // Every saved host has a branch, "main" by default, so on its own it does not mean the
        // user wants that branch instead of the folder.
        Branch: Flag(h, "deployFromBranch", false) ? Text(h, "branch") : null);

    private static LocalDeployBackend.HookSpec? ParseHook(JsonElement h)
    {
        if (Text(h, "event") is not { } evt || Text(h, "command") is not { } command) return null;
        return new LocalDeployBackend.HookSpec(
            Event: evt,
            Type: Text(h, "type") ?? "shell",
            Command: command,
            TimeoutSeconds: Number(h, "timeoutSeconds") ?? 60,
            Enabled: Flag(h, "enabled", true),
            Description: Text(h, "description"));
    }

    private static JsonElement? Child(JsonElement? parent, string name) =>
        parent is { ValueKind: JsonValueKind.Object } p && p.TryGetProperty(name, out var v) ? v : null;

    private static IEnumerable<JsonElement> Items(JsonElement parent, string name) =>
        Child(parent, name) is { ValueKind: JsonValueKind.Array } a
            ? a.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.Object).ToList()
            : [];

    private static string? Text(JsonElement? parent, string name) =>
        Child(parent, name) is { ValueKind: JsonValueKind.String } v && !string.IsNullOrWhiteSpace(v.GetString())
            ? v.GetString()
            : null;

    private static int? Number(JsonElement? parent, string name) =>
        Child(parent, name) is { ValueKind: JsonValueKind.Number } v && v.TryGetInt32(out var n) ? n : null;

    private static bool Flag(JsonElement? parent, string name, bool fallback) =>
        Child(parent, name)?.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => fallback,
        };

    internal static IReadOnlyList<string>? Strings(JsonElement? parent, string name) =>
        Child(parent, name) is { ValueKind: JsonValueKind.Array } a
            ? a.EnumerateArray()
                .Where(e => e.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(e.GetString()))
                .Select(e => e.GetString()!)
                .ToList()
            : null;
}
