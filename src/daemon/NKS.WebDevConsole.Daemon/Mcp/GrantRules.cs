using NKS.WebDevConsole.Core.Interfaces;

namespace NKS.WebDevConsole.Daemon.Mcp;

/// <summary>
/// Why a grant whose patterns match still does not approve a request. Shared by
/// the validator and the "which rule would approve this?" test, so the test
/// cannot promise an approval the validator refuses.
/// </summary>
internal static class GrantRules
{
    /// <summary>The operator set the kind to "always ask".</summary>
    internal const string AlwaysConfirm = "always_confirm";
    /// <summary>An "any action" grant never covers a capability kind.</summary>
    internal const string CatchAll = "catch_all";
    /// <summary>The grant approved something less than its cooldown ago.</summary>
    internal const string Cooldown = "cooldown";

    internal static bool IsCatchAllForCapability(McpSessionGrantRow grant, string kind) =>
        grant.KindPattern == "*" && McpCapabilities.CapabilityIntentKinds.Contains(kind);

    /// <summary>The reason <paramref name="grant"/> does not approve <paramref name="kind"/> right now, or null when it does.</summary>
    internal static string? BlockedBy(McpSessionGrantRow grant, string kind, DateTimeOffset now)
    {
        if (IsCatchAllForCapability(grant, kind)) return CatchAll;
        return grant.MinCooldownSeconds > 0
            && DateTimeOffset.TryParse(grant.LastMatchedAt, out var lastMatched)
            && lastMatched.AddSeconds(grant.MinCooldownSeconds) > now
            ? Cooldown
            : null;
    }

    /// <summary>Whether the operator listed <paramref name="kind"/> in mcp.always_confirm_kinds.</summary>
    internal static bool AlwaysAsks(string? alwaysConfirmKinds, string kind) =>
        (alwaysConfirmKinds ?? "")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Contains(kind, StringComparer.OrdinalIgnoreCase);
}
