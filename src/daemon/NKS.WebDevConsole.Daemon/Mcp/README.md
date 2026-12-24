# MCP Module: Phase 8 Redesign

Operator reference for the redesigned Model Context Protocol module in
NKS WebDev Console (v0.3.0+). Consolidates the four pre-Phase-8 surfaces
(Hub / Intents / Grants / Kinds) into a single page with four tabs and a
brand-new **Activity** view that exposes 100 % of MCP traffic, not just
signed destructive intents.

## What changed at a glance

| Before (≤ v0.2.25)                                | After (v0.3.0+)                                            |
|---------------------------------------------------|------------------------------------------------------------|
| 4 separate routes (Hub, Intents, Grants, Kinds)   | 1 hub page, 4 tabs                                          |
| Audit only of *signed* destructive intents        | Full audit of every tool call (read + mutate + destructive) |
| Domain-heavy labels (intent / kind / grant)       | Plain language (Activity / Requests / Rules / Catalog)      |
| 30 s polling refresh                              | SSE `mcp:tool-call` real-time + 5 min safety net            |
| No actionable hints                               | Suggested grants from repeated manual approvals             |
| No first-run UX                                   | Onboarding panel with 4 trust profiles                      |
| No analytics                                      | 24 h timeline, top-tools panel, p50/p95/p99 latency, throughput, error rate |
| Approve-only via banner (queue, scroll-to-find)   | Inline corner toast + banner queue side-by-side             |
| No CSV export                                     | `Export CSV` (RFC 4180) with current filters                |
| Audit table grew unbounded                        | Hourly retention sweep (default 30 d, configurable 1–365)   |

## The four tabs

### 1. ⚡ Activity (default)
Every MCP tool call recorded by the MCP server is shown here as a
session-grouped feed. A "session" = one MCP client connection (UUID
generated at MCP server boot). Sessions break on a 5 min gap or a
sessionId change.

- **Stats banner**: total / reads / mutates / destructives / errors / sessions for the last 24 h.
- **Perf KPIs**: calls/min throughput, p50 / p95 / p99 latency, error rate. Yellow above 1 % errors or > 1 s p95; red above 5 % errors or > 5 s p99.
- **24 h timeline**: stacked-bar SVG, one bar per hour. Read = blue, mutate = yellow, destructive = red. Hover for hour totals.
- **Top tools 24 h**: top 10 most-called tools with horizontal bar, avg duration, error pill. Click → instant filter on the feed.
- **Session cards**: first expanded, rest collapsed. Click header to toggle. Header shows caller pill, session id, age, total + per-danger counts.
- **Read-collapse**: runs of ≥ 3 consecutive read calls within a session collapse to "N× read collapsed" (click to expand).
- **Per-call detail**: click any call row → expand inline with full id, calledAt, argsHash, intentId link, error, full args (copyable).
- **Filters**: danger level, tool name, session id (auto-set from pill click), sessions/flat view toggle.
- **Real-time**: `mcp:tool-call` SSE event refreshes feed within ~600 ms (throttled).

### 2. 🔒 Requests (formerly Intents)
Live queue of signed AI requests waiting for confirmation. Same as
before, plus the inline approve toast that pops in the lower-right
corner alongside the persistent banner.

### 3. 🔑 Rules (formerly Grants)
Auto-approve rules. Pattern: `kindPattern × targetPattern × scope (always
| session | api_key)` with optional cooldown. The hub header chip
"⚠️ N never matched" links here filtered by `usage=deadweight` so unused
rules can be cleaned up.

#### How a rule matches a caller
The MCP server sends three headers on every daemon request:

| Header              | Value                                                            | Rule scope |
|---------------------|------------------------------------------------------------------|------------|
| `X-Mcp-Session-Id`  | one UUID per MCP server process (= audit-log session id)          | `session`  |
| `X-Mcp-Instance-Id` | stable per-install UUID from `~/.wdc/mcp-instance-id`             | `instance` |
| `X-Mcp-Api-Key-Id`  | `client:<name>` from the MCP initialize `clientInfo.name`         | `api_key`  |

`always` rules match any request authenticated with the MCP token, with or
without these headers. The headers are caller-supplied and are not
authentication (the MCP token is), so session/instance/client scoping is a
convenience boundary, not a security boundary.

A rule is applied when the agent calls `POST /api/mcp/intents/confirm-request`:
if one matches, the intent is confirmed right there, no banner is shown, and
the response is `200 { confirmed: true, autoApproved: true, matchedGrantId }`
so the agent can proceed at once. Otherwise the banner is broadcast and the
response is `202 { confirmed: false, autoApproved: false }`. The same rule
check also runs when an unconfirmed intent is consumed.

### 4. 📚 Catalog (formerly Kinds)
Read-only inventory of every destructive operation kind plugins have
registered. Each row shows the wire-format id, the human label, the
plugin id, and the danger level.

## Hub-level surfaces

Banners that appear above the tabs based on state:

### Onboarding panel
Shown on first visit (zero grants AND `localStorage["mcp.onboarding.dismissed.v1"]` not set).
Five preset profiles. Strict (Minimal) is the default: nothing is
auto-approved until the operator picks another profile.

| Profile             | Grants created                                                        | Notes                                 |
|---------------------|-----------------------------------------------------------------------|---------------------------------------|
| 🛡️ Minimal (default) | none                                                                  | Every destructive op asks             |
| ⚖️ Balanced          | `deploy/*`, `rollback/*`                                              | Reversible auto, destructive asks     |
| 🧪 Local development | `service_restart/*`, `database_drop`/`database_query`/`database_import` on `*_dev` | Local services and dev databases only |
| 🚀 Full Trust        | `*/*`                                                                 | Test envs only, pair with Always-ask |
| 🎯 Manual            | none, opens Rules tab                                                | Build your own                        |

Grant target patterns accept `*` as a wildcard (`*_dev`), matched
case-insensitively. `hostPattern` limits a grant to one deploy host; `*` (the
default) covers every host.

A grant matches kind, target and host, not the subject of the request (the SQL
text, or the id of the deploy, snapshot or DNS record, stored in
`deploy_intents.subject` and covered by the signature). SQL that a grant let
through runs under an account limited to that database
(`Data/ScopedMySqlAccount.cs`), so a `*_dev` grant does not reach the others.

### Suggested grants
Yellow banner. Polls `/api/mcp/grants/suggested` (last 7 d, ≥ 3 manual
approvals on identical kind+domain+host, targets without a name left out).
"Approve automatically…" asks first, then mints a permanent grant for that
kind, domain and host, scoped to the AI client when all approvals came from
one (`clientId`), otherwise to every client.

### Inline approve toast
Element Plus `ElNotification` in `bottom-right`, 60 s duration, three
buttons: **Approve** / **Reject** / **Detail**. Toast and banner close on
`mcp:intent-changed` (`confirmed` / `revoked` / `consumed` / `expired`), so
both disappear when the intent is settled through any surface.

### Missed requests
`confirm-request` records `confirm_requested_at` and the agent's prompt on the
intent. On start and on every daemon reconnect the GUI loads
`GET /api/mcp/intents?pendingOnly=true` into the banner queue, so a request
that arrived while WDC was closed can still be approved, from the banner or
with **Approve** / **Reject** on the Requests tab.

## Daemon REST endpoints

All require Bearer auth; all gated by `mcp.enabled` setting.

| Method | Path                                       | Purpose                                                     |
|--------|--------------------------------------------|-------------------------------------------------------------|
| POST   | `/api/mcp/tool-calls`                      | Append audit row (called by MCP server, fire-and-forget)    |
| GET    | `/api/mcp/tool-calls`                      | List with `?limit&offset&dangerLevel&toolName&sessionId`    |
| GET    | `/api/mcp/tool-calls/stats`                | Aggregate + percentiles + throughput (`?withinMinutes`)     |
| GET    | `/api/mcp/tool-calls/timeline`             | Hourly buckets (`?withinHours`, default 24)                 |
| GET    | `/api/mcp/tool-calls/by-tool`              | Top-N grouped by toolName (`?withinHours&limit`)            |
| GET    | `/api/mcp/tool-calls/export.csv`           | Stream RFC 4180 CSV, capped 10 k rows, respects filters     |
| GET    | `/api/mcp/grants/suggested`                | Aggregated cleanup hints (`?withinDays&minOccurrences`)     |

## Settings keys

Settings → MCP section (gated on `mcp.enabled`):

| Key                                  | Default | Range  | Effect                                                        |
|--------------------------------------|---------|--------|---------------------------------------------------------------|
| `mcp.enabled`                        | false   | bool   | Master switch. Off: the MCP token gets 403 `mcp_disabled` on every route, `/api/mcp/*` lists answer 404 |
| `mcp.strict_kinds`                   | false   | bool   | Validator rejects intents for un-registered kinds             |
| `mcp.always_confirm_kinds`           | (empty) | csv    | Kinds that ALWAYS prompt the GUI banner regardless of grants  |
| `mcp.grant_expired_retention_days`   | 1       | 0–365  | Janitor delay before deleting expired grants                  |
| `mcp.grant_revoked_retention_days`   | 30      | 0–365  | Audit window before purging revoked grants                    |
| `mcp.toolCallRetentionDays`          | 30      | 1–365  | Hourly sweep of `mcp_tool_calls` audit table                  |

## Schema

Migration **017** introduced `mcp_tool_calls`:

```sql
CREATE TABLE mcp_tool_calls (
    id           TEXT    PRIMARY KEY,
    called_at    TEXT    NOT NULL,        -- ISO 8601 UTC
    session_id   TEXT,                    -- MCP server-generated UUID
    caller       TEXT    NOT NULL DEFAULT 'unknown',  -- e.g. 'claude-code'
    tool_name    TEXT    NOT NULL,
    args_summary TEXT,                    -- first 500 chars of args JSON, secrets redacted
    args_hash    TEXT,                    -- SHA-256 / 16 chars
    duration_ms  INTEGER NOT NULL DEFAULT 0,
    result_code  TEXT    NOT NULL DEFAULT 'ok',  -- 'ok' | 'error' | 'denied'
    error_message TEXT,
    danger_level TEXT    NOT NULL DEFAULT 'read',  -- 'read' | 'mutate' | 'destructive'
    intent_id    TEXT                     -- cross-link to deploy_intents when applicable
);
```

Indexes cover the four hot read paths: list (`called_at DESC`), session
group (`session_id, called_at`), danger filter (`danger_level, called_at DESC`),
per-tool history (`tool_name, called_at DESC`).

## MCP server side (services/mcp-server)

`src/auditLog.ts` exports `wrapHandler(toolName, originalHandler)` which:

1. Generates a per-process session UUID at module load time.
2. Classifies tools by static map (`DANGER_OVERRIDES`); anything not
   listed defaults to `read`.
3. After each call, fires-and-forgets `POST /api/mcp/tool-calls` with
   `{ toolName, sessionId, caller='mcp-server', dangerLevel,
     durationMs, resultCode, errorMessage, argsSummary, argsHash }`.

`index.ts` monkey-patches `server.registerTool` once at boot so every
tool registered by the 12 module files transparently gets wrapped.

## SSE events

| Event                  | Payload                                                              | Fired when                                               |
|------------------------|----------------------------------------------------------------------|----------------------------------------------------------|
| `mcp:tool-call`        | `{ id, toolName, sessionId, caller, dangerLevel, resultCode, durationMs }` | After every successful audit insert                |
| `mcp:intent-changed`   | `{ intentId, change }`                                               | Intent confirmed / revoked / consumed                    |
| `mcp:confirm-request`  | `{ intentId, prompt, kind, kindLabel, domain, host }`                | Daemon needs GUI to approve a destructive intent         |
| `mcp:grant-changed`    | `{ change, id }`                                                     | Grant created / updated / revoked / swept                |
| `mcp:settings-changed` | (none)                                                               | `mcp.*` setting saved                                    |

Activity feed throttles its `mcp:tool-call` reaction to one refresh
per 600 ms because read-heavy AI sessions can fire hundreds of events
per second.

## Tests

Three-layer pyramid (27 tests):

| Layer           | Suite                                                                       | Cases |
|-----------------|-----------------------------------------------------------------------------|-------|
| Daemon (C#)     | `tests/.../McpToolCallsRepositoryTests.cs`                                  | 13    |
| MCP server (TS) | `services/mcp-server/src/auditLog.test.ts` (vitest)                         | 7     |
| REST contract   | `src/frontend/tests/playwright/tests/mcp-tool-calls.spec.ts`                | 7     |

Daemon tests cover insert round-trip, default fallbacks, filters,
paging, ordering, count, stats with percentiles, prune, by-tool
aggregation, search LIKE, search trim, timeline buckets. All hermetic,
per-test SQLite file in `%TEMP%`, `File.Delete` wrapped in `try/catch`
(SQLite connection pool can hold the handle past the using-block on Windows).

MCP-server vitest covers `wrapHandler()`: result propagation, ok audit
row, danger classification (read default + destructive/mutate overrides),
error re-throw + audit, args truncation to 500 chars, audit-failure
resilience (relay down does NOT break the wrapped handler).

Playwright REST contract verifies all 6 new endpoints (`POST tool-calls`,
`GET tool-calls`, `stats`, `timeline`, `by-tool`, `export.csv`) plus
suggested-grants envelope shape and CSV header line.

## Operations

`tools/dev-daemon-rebuild.sh` is the local restart helper: `POST
/api/admin/restart` then `dotnet build` then respawn. When a previously
elevated daemon (or orphan crashed instance) holds bin DLL locks, the
script falls back to `tools/remote-cmd.sh` to issue an elevated
`Stop-Process` against the `wdc-restart-elevated` relay client. This
avoids the UAC popup that local `taskkill /F` would trigger when the
calling shell isn't admin.

`tools/remote-cmd.sh` is a thin curl wrapper around the relay HTTP API
at `https://localhost:7890`. The token is auto-discovered from the
running relay's command line via `wmic`, so it stays in sync if the
relay restarts with a different secret.

## What's deferred

- **Trust tiers (Sandbox / Standard / Privileged)**: would simplify
  configuration drastically but requires auth-token scope refactor.
  Marked for a separate session.
- **Per-session detail dialog**: nice-to-have modal showing full call
  list per session with copy buttons; current click-to-expand on rows
  covers 90 % of the use case.
- **Error-state heatmap**: chart highlighting error spikes; today
  errors are surfaced through the KPI strip and per-row red tags.

## Migration / rollback

Migration 017 is additive and idempotent (`CREATE TABLE IF NOT EXISTS`).
Rolling back the daemon to a pre-Phase-8 build leaves the table in
place; nothing else references it. The MCP server `auditLog.ts` is
fire-and-forget so a rolled-back daemon (no `/api/mcp/tool-calls`
endpoint) just produces stderr warnings without breaking tool calls.

## Commit chain (Phase 8)

```
be84c04  Phase 1+2 — DB + endpoints + middleware + 4-tab hub
4401c99  3a — inline approve toast
74a353b  3b — suggested grants banner
e437d6d  3d — onboarding panel
c8acdc4  Polish 1 — SSE mcp:tool-call + session click filter
c6029ab  Polish 2 — retention sweeper + CSV export
1909006  Polish 3 — 24 h timeline chart
542976b  Polish 4 — top tools panel
08d7d86  Polish 5 — CommandPalette + per-call detail
44ddfcc  Polish 6 — configurable retention (settings)
4bdc1a1  Polish 7 — perf KPIs (p50/p95/p99 + throughput + error rate)
164c83a  Polish 8 — McpToolCallsRepository unit tests (10×)
```
