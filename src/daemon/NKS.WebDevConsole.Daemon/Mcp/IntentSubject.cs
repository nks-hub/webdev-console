using System.Globalization;
using System.Text.Json;
using Dapper;
using NKS.WebDevConsole.Core.Interfaces;
using NKS.WebDevConsole.Daemon.Cloudflare;
using NKS.WebDevConsole.Daemon.Data;
using NKS.WebDevConsole.Daemon.Plugin;

namespace NKS.WebDevConsole.Daemon.Mcp;

/// <summary>
/// What exactly an approval is for, where domain and host do not say it: the
/// SQL text, the deploy or group to roll back, the snapshot, the DNS record.
/// The subject is part of the signed intent, is shown to the operator and has
/// to match the request that spends the intent.
/// </summary>
public static class IntentSubject
{
    /// <summary>Longer SQL cannot be reviewed in an approval dialog.</summary>
    public const int MaxLength = 20_000;

    private static readonly HashSet<string> BoundKinds =
        new(["database_query", "rollback", "cancel", "restore", "dns_record_delete"], StringComparer.OrdinalIgnoreCase);

    public static bool IsRequired(string kind) => BoundKinds.Contains(kind);

    public static string Deploy(string deployId) => $"deploy:{deployId}";
    public static string Group(string groupId) => $"group:{groupId}";
    public static string Release(string host, string releaseId) => $"release:{host}:{releaseId}";
    public static string Snapshot(string snapshotId) => $"snapshot:{snapshotId}";
    public static string Branch(string branch) => $"branch:{branch}";
    public static string DnsRecord(string recordId) => $"record:{recordId}";

    /// <summary>
    /// Refusal to send when the intent was approved for something else than
    /// <paramref name="expected"/>, or null. Does not use the intent up. The
    /// MCP token always needs a bound intent; other callers may still spend an
    /// intent minted without a subject. A null <paramref name="expected"/> means the approval
    /// must not name anything.
    /// </summary>
    public static async Task<IResult?> CheckAsync(HttpContext ctx, string? token, string? expected)
    {
        // A missing or malformed token is the validator's business.
        if (string.IsNullOrEmpty(token)) return null;
        using var conn = ctx.RequestServices.GetRequiredService<Database>().CreateConnection();
        var row = await conn.QuerySingleOrDefaultAsync<(string Id, string? Subject)>(
            "SELECT id, subject FROM deploy_intents WHERE id = @Id", new { Id = token.Split('.')[0] });
        if (row.Id is null) return null;
        if (row.Subject is null && !McpCallerContext.IsMcpToken) return null;
        if (Matches(row.Subject, expected)) return null;
        return Results.Json(new
        {
            error = "intent_rejected", reason = "subject_mismatch",
            detail = "The user approved something else. Request a new confirmation with the exact subject of this call.",
        }, statusCode: StatusCodes.Status403Forbidden);
    }

    /// <summary>True when a standing rule, not the operator, approved the intent.</summary>
    public static async Task<bool> ApprovedByRuleAsync(HttpContext ctx, string token)
    {
        using var conn = ctx.RequestServices.GetRequiredService<Database>().CreateConnection();
        return await conn.QuerySingleOrDefaultAsync<string?>(
            "SELECT matched_grant_id FROM deploy_intents WHERE id = @Id", new { Id = token.Split('.')[0] }) is not null;
    }

    private static bool Matches(string? approved, string? expected) =>
        string.Equals(approved?.Trim(), expected?.Trim(), StringComparison.Ordinal);

    /// <summary>
    /// Describes the subject for the operator from the daemon's own data. An
    /// error means it does not exist; the label is null when it cannot be
    /// looked up right now (Cloudflare unreachable).
    /// </summary>
    public static async Task<(string? Label, string? Error)> DescribeAsync(
        IServiceProvider services, string kind, string domain, string subject, CancellationToken ct)
    {
        if (kind.Equals("database_query", StringComparison.OrdinalIgnoreCase)) return (null, null);

        var separator = subject.IndexOf(':');
        var (type, id) = separator < 0 ? ("", subject) : (subject[..separator], subject[(separator + 1)..]);
        switch (kind.ToLowerInvariant(), type)
        {
            case ("rollback" or "cancel", "deploy"):
            case ("restore", "snapshot"):
                var run = await services.GetRequiredService<IDeployRunsRepository>().GetByIdAsync(id, ct);
                return run is null || !Same(run.Domain, domain)
                    ? (null, $"{type} {id} was not found on {domain}")
                    : ($"{run.Host}, {run.ReleaseId ?? id}, {Local(run.StartedAt)}", null);
            case ("rollback", "group"):
                var group = await services.GetRequiredService<IDeployGroupsRepository>().GetByIdAsync(id, ct);
                return group is null || !Same(group.Domain, domain)
                    ? (null, $"group {id} was not found on {domain}")
                    : ($"{string.Join(", ", group.Hosts)}, {Local(group.StartedAt)}", null);
            case ("rollback", "release") when id.LastIndexOf(':') is > 0 and var at:
                return ($"{id[..at]}, {id[(at + 1)..]}", null);
            case ("dns_record_delete", "record"):
                return await DescribeDnsRecordAsync(services, zoneId: domain, id, ct);
            default:
                return (null, $"\"{subject}\" is not a valid subject for {kind}");
        }
    }

    private static async Task<(string? Label, string? Error)> DescribeDnsRecordAsync(
        IServiceProvider services, string zoneId, string recordId, CancellationToken ct)
    {
        JsonElement answer;
        try
        {
            var api = services.GetService<PluginLoader>() is { } plugins
                ? CloudflareEndpoints.ResolveServiceOrNull(plugins, services, "CloudflareApi")
                : null;
            if (api?.GetType().GetMethod("ListDnsRecordsAsync")?.Invoke(api, [zoneId, ct]) is not Task task) return (null, null);
            await task;
            answer = JsonSerializer.SerializeToElement(task.GetType().GetProperty("Result")?.GetValue(task));
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return (null, null);
        }
        return DescribeDnsRecord(answer, recordId);
    }

    internal static (string? Label, string? Error) DescribeDnsRecord(JsonElement answer, string recordId)
    {
        if (answer.ValueKind != JsonValueKind.Object || !answer.TryGetProperty("result", out var records)
            || records.ValueKind != JsonValueKind.Array) return (null, null);
        foreach (var record in records.EnumerateArray())
            if (Text(record, "id") == recordId)
                return ($"{Text(record, "type")} {Text(record, "name")} → {Text(record, "content")}", null);
        // The list is one page; a record missing from a full page may still exist.
        var total = answer.TryGetProperty("result_info", out var info) && info.TryGetProperty("total_count", out var count)
            && count.TryGetInt32(out var n) ? n : records.GetArrayLength();
        return total > records.GetArrayLength() ? (null, null) : (null, $"DNS record {recordId} was not found in the zone");
    }

    private static string? Text(JsonElement record, string name) =>
        record.TryGetProperty(name, out var value) ? value.ToString() : null;

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static string Local(DateTimeOffset at) => at.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
}
