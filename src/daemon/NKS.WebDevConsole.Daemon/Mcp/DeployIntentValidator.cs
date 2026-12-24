using Dapper;
using NKS.WebDevConsole.Core.Interfaces;
using NKS.WebDevConsole.Daemon.Data;

namespace NKS.WebDevConsole.Daemon.Mcp;

/// <summary>
/// SQLite-backed implementation of <see cref="IDeployIntentValidator"/>
/// (migration 006 — <c>deploy_intents</c> table). Stamps <c>used_at</c>
/// in the same statement that reads the row to make replay impossible
/// even under concurrent callers — SQLite serialises writes, so the
/// "second" updater sees rowcount=0 and gets <c>already_used</c>.
///
/// Token format (exchanged with the MCP server) is:
/// <code>
///     {intentId}.{nonce}.{base64UrlSignature}
/// </code>
/// All three fields are URL-safe; the signature covers the canonical
/// payload built by <see cref="IntentSigner.Canonicalize"/>.
/// </summary>
public sealed class DeployIntentValidator : IDeployIntentValidator
{
    private readonly Database _db;
    private readonly IntentSigner _signer;
    private readonly IMcpSessionGrantsRepository _grants;
    private readonly IDestructiveOperationKinds _kinds;
    private readonly Func<bool> _strictKindsLookup;
    private readonly Func<IReadOnlySet<string>> _alwaysConfirmKindsLookup;

    /// <summary>
    /// Phase 7.4e ctor — adds the kinds registry and a strict-mode lookup.
    /// The lookup is a delegate so the validator picks up live setting
    /// flips without singleton recreation; daemon Program.cs wires it to
    /// <c>SettingsStore.GetBool("mcp", "strict_kinds", false)</c>.
    /// </summary>
    public DeployIntentValidator(
        Database db,
        IntentSigner signer,
        IMcpSessionGrantsRepository grants,
        IDestructiveOperationKinds kinds,
        Func<bool> strictKindsLookup)
        : this(db, signer, grants, kinds, strictKindsLookup,
              () => (IReadOnlySet<string>)new HashSet<string>(StringComparer.OrdinalIgnoreCase))
    { }

    /// <summary>
    /// Phase 7.5+++ ctor — adds an "always confirm" kinds lookup. When a
    /// kind appears in the returned set, the validator skips grant
    /// auto-approval and forces operator confirmation through the GUI
    /// banner. Override knob for the user's "trvale povoleni" surface
    /// when an operator wants to ring-fence the riskiest ops (e.g.
    /// restore, group rollback) regardless of session/instance grants.
    /// </summary>
    public DeployIntentValidator(
        Database db,
        IntentSigner signer,
        IMcpSessionGrantsRepository grants,
        IDestructiveOperationKinds kinds,
        Func<bool> strictKindsLookup,
        Func<IReadOnlySet<string>> alwaysConfirmKindsLookup)
    {
        _db = db;
        _signer = signer;
        _grants = grants;
        _kinds = kinds;
        _strictKindsLookup = strictKindsLookup;
        _alwaysConfirmKindsLookup = alwaysConfirmKindsLookup;
    }

    /// <summary>
    /// Backwards-compat ctor — pre-7.4e callers (existing tests + DI before
    /// 7.4e wire-up). Defaults to lenient kind validation (no strict mode)
    /// and a null-object kinds registry. Should NOT be used in new code.
    /// </summary>
    public DeployIntentValidator(
        Database db,
        IntentSigner signer,
        IMcpSessionGrantsRepository grants)
        : this(db, signer, grants, NullKinds.Instance, () => false,
              () => (IReadOnlySet<string>)new HashSet<string>(StringComparer.OrdinalIgnoreCase))
    { }

    private IDeployEventBroadcaster? _events;

    /// <summary>
    /// Attach the SSE bus so a consumed intent is announced as
    /// <c>mcp:intent-changed {change:"consumed"}</c> and any banner or toast
    /// still showing it in the GUI goes away. Wired once at startup in
    /// Program.cs; tests leave it unset.
    /// </summary>
    public void AttachEvents(IDeployEventBroadcaster events) => _events = events;

    /// <summary>Empty kinds registry for the legacy ctor — every Get returns null.</summary>
    private sealed class NullKinds : IDestructiveOperationKinds
    {
        public static readonly NullKinds Instance = new();
        public void Register(DestructiveOperationKind kind) { }
        public void Register(string id, string label, string pluginId) { }
        public void UnregisterPlugin(string pluginId) { }
        public DestructiveOperationKind? Get(string id) => null;
        public IReadOnlyList<DestructiveOperationKind> List() => Array.Empty<DestructiveOperationKind>();
    }

    public async Task<IntentValidationResult> ValidateAndConsumeAsync(
        string intentToken,
        string kind,
        string domain,
        string host,
        bool allowUnconfirmed,
        CancellationToken ct)
    {
        // X-Allow-Unconfirmed is the CI/headless escape hatch for the GUI
        // token. An MCP-token caller (an AI agent) must never self-confirm.
        if (McpCallerContext.IsMcpToken) allowUnconfirmed = false;

        if (string.IsNullOrWhiteSpace(intentToken))
            return IntentValidationResult.Deny("missing_token");

        var parts = intentToken.Split('.');
        if (parts.Length != 3)
            return IntentValidationResult.Deny("malformed_token");

        var (intentId, nonce, signature) = (parts[0], parts[1], parts[2]);

        using var conn = _db.CreateConnection();
        await conn.OpenAsync(ct);
        var row = await conn.QuerySingleOrDefaultAsync<IntentRow>(
            "SELECT id AS Id, domain AS Domain, host AS Host, release_id AS ReleaseId, " +
            "kind AS Kind, nonce AS Nonce, expires_at AS ExpiresAtRaw, " +
            "hmac_signature AS HmacSignature, used_at AS UsedAt, " +
            "confirmed_at AS ConfirmedAt, subject AS Subject " +
            "FROM deploy_intents WHERE id = @Id",
            new { Id = intentId });

        if (row is null) return IntentValidationResult.Deny("not_found");
        if (row.Nonce != nonce) return IntentValidationResult.Deny("nonce_mismatch");
        if (!string.IsNullOrEmpty(row.UsedAt)) return IntentValidationResult.Deny("already_used");
        if (!string.Equals(row.Kind, kind, StringComparison.OrdinalIgnoreCase))
            return IntentValidationResult.Deny("kind_mismatch");

        // Phase 7.4e — strict kind mode. When mcp.strict_kinds=true the
        // validator refuses any kind not currently in IDestructiveOperationKinds.
        // Useful when an operator wants belt-and-braces: only kinds plugins
        // have explicitly registered (and which therefore have human labels +
        // danger metadata for the banner) can fire. Default false so existing
        // intent flows minted before plugins migrate keep working.
        if (_strictKindsLookup() && _kinds.Get(row.Kind) is null)
            return IntentValidationResult.Deny("kind_unknown");
        if (!string.Equals(row.Domain, domain, StringComparison.OrdinalIgnoreCase))
            return IntentValidationResult.Deny("domain_mismatch");
        if (!string.Equals(row.Host, host, StringComparison.OrdinalIgnoreCase))
            return IntentValidationResult.Deny("host_mismatch");

        DateTimeOffset expiresAt;
        try { expiresAt = DateTimeOffset.Parse(row.ExpiresAtRaw); }
        catch { return IntentValidationResult.Deny("malformed_expiry"); }
        if (expiresAt < DateTimeOffset.UtcNow) return IntentValidationResult.Deny("expired");

        var canonical = IntentSigner.Canonicalize(
            row.Id, row.Domain, row.Host, row.Kind, row.Nonce, expiresAt, row.ReleaseId, row.Subject);

        // Compare against both the persisted signature (defence-in-depth)
        // and the freshly recomputed HMAC (catches a row that was tampered
        // with at the SQLite layer). Both must match.
        if (!_signer.Verify(canonical, signature))
            return IntentValidationResult.Deny("signature_mismatch");
        if (!string.Equals(row.HmacSignature, signature, StringComparison.Ordinal))
            return IntentValidationResult.Deny("signature_mismatch");

        // Phase 5.5 Mode A gate: refuse to consume an intent that the GUI
        // hasn't approved yet. The HTTP route layer translates this reason
        // to 425 Too Early; CI / headless callers bypass the gate by
        // passing allowUnconfirmed=true (which pre-stamps confirmed_at
        // BEFORE the gate check, so the gate trivially passes).
        //
        // Phase 7.3 — BEFORE returning pending_confirmation, check the
        // persistent grants table. If the calling MCP context (session id /
        // api-key id / instance id, set by middleware from X-Mcp-* headers)
        // matches an active grant for this kind+domain, auto-stamp
        // confirmed_at and proceed without bothering the operator. This is
        // the "trust this session for 30 min" / "always trust this AI"
        // story — the grant survives daemon restarts; X-Allow-Unconfirmed
        // had to be re-asserted on every request.
        if (string.IsNullOrEmpty(row.ConfirmedAt))
        {
            string? matchedGrantId = null;
            if (!allowUnconfirmed)
            {
                var (grant, alwaysConfirm) = await FindAutoApprovingGrantAsync(row.Kind, row.Domain, row.Host, ct);
                if (grant is null)
                    // Phase 7.5+++ — when the always-confirm override forced the
                    // skip (rather than no-grant-found), tag the deny with
                    // detail="always_confirm" so the GUI banner can explain
                    // "operator marked this kind as always-confirm" rather
                    // than the generic "needs confirmation".
                    return alwaysConfirm
                        ? IntentValidationResult.DenyWithDetail("pending_confirmation", "always_confirm")
                        : IntentValidationResult.Deny("pending_confirmation");
                matchedGrantId = string.IsNullOrEmpty(grant.Id) ? null : grant.Id;
            }
            // Pre-stamp via single UPDATE — no-op if a concurrent GUI click
            // already stamped (rowcount=0 is fine, the row is now
            // confirmed either way and the next read will see it).
            // Phase 7.5+++ — also stamp `matched_grant_id` (NULL when this
            // confirm came from allowUnconfirmed/CI rather than a grant
            // pre-check), giving the inventory page a clean audit chain.
            await conn.ExecuteAsync(
                "UPDATE deploy_intents SET confirmed_at = @Now, matched_grant_id = @GrantId " +
                "WHERE id = @Id AND confirmed_at IS NULL",
                new
                {
                    Id = intentId,
                    Now = DateTimeOffset.UtcNow.ToString("o"),
                    GrantId = matchedGrantId,
                });
        }

        // Atomic single-use stamp. The `used_at IS NULL` predicate guards
        // against a concurrent validator winning the race — only one of
        // the two callers will get rowcount=1.
        var rows = await conn.ExecuteAsync(
            "UPDATE deploy_intents SET used_at = @UsedAt WHERE id = @Id AND used_at IS NULL",
            new { Id = intentId, UsedAt = DateTimeOffset.UtcNow.ToString("o") });
        if (rows == 0) return IntentValidationResult.Deny("already_used");

        if (_events is { } events)
        {
            try { await events.BroadcastAsync("mcp:intent-changed", new { change = "consumed", intentId }); }
            catch { /* SSE failure is non-fatal; the operation proceeds */ }
        }

        return IntentValidationResult.Allow();
    }

    /// <summary>
    /// Confirm a pending intent up front when a persistent grant covers it,
    /// so <c>POST /api/mcp/intents/confirm-request</c> can skip the GUI
    /// banner and tell the agent it may proceed immediately. Uses the same
    /// grant rules as <see cref="ValidateAndConsumeAsync"/> (always-confirm
    /// override, caller eligibility, cooldown, match telemetry), so an
    /// intent is auto-approved at confirm-request time exactly when it
    /// would have been auto-approved at consume time.
    /// </summary>
    public async Task<IntentAutoApproval> TryAutoApproveAsync(string intentId, CancellationToken ct)
    {
        using var conn = _db.CreateConnection();
        await conn.OpenAsync(ct);
        var row = await conn.QuerySingleOrDefaultAsync<IntentRow>(
            "SELECT id AS Id, domain AS Domain, host AS Host, kind AS Kind, " +
            "expires_at AS ExpiresAtRaw, used_at AS UsedAt, confirmed_at AS ConfirmedAt " +
            "FROM deploy_intents WHERE id = @Id",
            new { Id = intentId });

        if (row is null) return IntentAutoApproval.Unavailable("not_found");
        if (!string.IsNullOrEmpty(row.UsedAt)) return IntentAutoApproval.Unavailable("already_used");
        if (DateTimeOffset.TryParse(row.ExpiresAtRaw, out var exp) && exp < DateTimeOffset.UtcNow)
            return IntentAutoApproval.Unavailable("expired");
        if (!string.IsNullOrEmpty(row.ConfirmedAt)) return IntentAutoApproval.WasConfirmed();

        var (grant, alwaysConfirm) = await FindAutoApprovingGrantAsync(row.Kind, row.Domain, row.Host, ct);
        if (grant is null) return IntentAutoApproval.NeedsOperator(alwaysConfirm);

        var grantId = string.IsNullOrEmpty(grant.Id) ? null : grant.Id;
        var rows = await conn.ExecuteAsync(
            "UPDATE deploy_intents SET confirmed_at = @Now, matched_grant_id = @GrantId " +
            "WHERE id = @Id AND confirmed_at IS NULL AND used_at IS NULL",
            new { Id = intentId, Now = DateTimeOffset.UtcNow.ToString("o"), GrantId = grantId });
        if (rows == 0)
        {
            // Lost a race with a GUI approve (fine — it is confirmed) or a
            // revoke (it is used). Re-read to tell which.
            var confirmed = await conn.QuerySingleOrDefaultAsync<string?>(
                "SELECT confirmed_at FROM deploy_intents WHERE id = @Id AND used_at IS NULL",
                new { Id = intentId });
            return string.IsNullOrEmpty(confirmed)
                ? IntentAutoApproval.Unavailable("already_used")
                : IntentAutoApproval.WasConfirmed();
        }
        return IntentAutoApproval.FromGrant(grantId);
    }

    /// <summary>
    /// The single grant pre-check shared by consume-time and
    /// confirm-request-time auto-approval. Returns the matching grant (and
    /// records the match) or null, plus whether the operator's
    /// always-confirm override is what blocked it.
    /// <para>
    /// Eligibility is <see cref="McpCallerContext.CanUseGrants"/>: an
    /// MCP-token caller always qualifies, so scope_type='always' grants
    /// apply even when the MCP server sent no X-Mcp-* identity headers.
    /// Session/instance/api-key grants additionally need the matching
    /// header. Those headers are caller-supplied, so scoped grants are a
    /// convenience boundary, not authentication (see McpCallerContext).
    /// </para>
    /// </summary>
    private async Task<(McpSessionGrantRow? Grant, bool AlwaysConfirm)> FindAutoApprovingGrantAsync(
        string kind, string domain, string host, CancellationToken ct)
    {
        // Phase 7.5+++ — always-confirm override. When the operator
        // marks a kind as always-confirm via Settings, skip grant
        // auto-approval entirely so the GUI banner is mandatory even
        // for grants that would otherwise match.
        var alwaysConfirm = false;
        try
        {
            alwaysConfirm = _alwaysConfirmKindsLookup().Contains(kind);
        }
        catch { /* best-effort, fall back to grant matching */ }
        if (alwaysConfirm || !McpCallerContext.CanUseGrants) return (null, alwaysConfirm);

        var grant = await _grants.FindMatchingActiveAsync(
            McpCallerContext.SessionId,
            McpCallerContext.InstanceId,
            McpCallerContext.ApiKeyId,
            kind,
            domain,
            host,
            ct);
        // A catch-all grant (e.g. the onboarding Full Trust preset) predates the
        // capability groups; it must not silently approve their operator kinds.
        if (grant is not null && grant.KindPattern == "*" && McpCapabilities.CapabilityIntentKinds.Contains(kind))
            grant = null;
        // Phase 7.5+++ — cooldown check. If the grant has a positive
        // min_cooldown_seconds AND last_matched_at + cooldown is in
        // the future, treat the grant as a non-match → falls back to
        // GUI banner. Real safety knob for AI rate-limiting.
        if (grant is not null && grant.MinCooldownSeconds > 0
            && !string.IsNullOrEmpty(grant.LastMatchedAt)
            && DateTimeOffset.TryParse(grant.LastMatchedAt, out var lastMatched)
            && lastMatched.AddSeconds(grant.MinCooldownSeconds) > DateTimeOffset.UtcNow)
        {
            grant = null; // skip — cooldown active
        }
        // Phase 7.5+++ — bump match telemetry so operators can spot
        // dead vs heavily-used grants. Best-effort; never blocks
        // the auth path (RecordMatchAsync swallows DB errors).
        if (grant is not null && !string.IsNullOrEmpty(grant.Id))
            await _grants.RecordMatchAsync(grant.Id, ct);
        return (grant, false);
    }

    /// <summary>Internal Dapper row.</summary>
    private sealed class IntentRow
    {
        public string Id { get; set; } = "";
        public string Domain { get; set; } = "";
        public string Host { get; set; } = "";
        public string? ReleaseId { get; set; }
        public string? Subject { get; set; }
        public string Kind { get; set; } = "";
        public string Nonce { get; set; } = "";
        public string ExpiresAtRaw { get; set; } = "";
        public string HmacSignature { get; set; } = "";
        public string? UsedAt { get; set; }
        /// <summary>NULL until the GUI banner is approved (Mode A).</summary>
        public string? ConfirmedAt { get; set; }
    }
}

/// <summary>
/// Outcome of <see cref="DeployIntentValidator.TryAutoApproveAsync"/>.
/// <see cref="Confirmed"/> means the agent may fire the intent now (no
/// banner needed); <see cref="AutoApproved"/> narrows that to "a grant
/// approved it just now". <see cref="Reason"/> is set when the intent can
/// no longer be approved at all (not_found / already_used / expired).
/// </summary>
public sealed record IntentAutoApproval(
    bool Confirmed,
    bool AutoApproved,
    string? MatchedGrantId,
    bool AlwaysConfirm,
    string? Reason)
{
    public static IntentAutoApproval FromGrant(string? grantId) => new(true, true, grantId, false, null);
    public static IntentAutoApproval WasConfirmed() => new(true, false, null, false, null);
    public static IntentAutoApproval NeedsOperator(bool alwaysConfirm) => new(false, false, null, alwaysConfirm, null);
    public static IntentAutoApproval Unavailable(string reason) => new(false, false, null, false, reason);
}
