import { i18n } from '../i18n'
import type {
  StatusResponse,
  SiteInfo,
  PhpVersion,
  PluginManifest,
  PluginUiDefinition,
  ProgressUpdate,
  MetricsUpdate,
  LogEntry,
  BinaryRelease,
  InstalledBinary,
  SiteErrorLogEntry,
  HistoricalMetrics,
  ComposerStatus,
  ComposerCommandResult,
  AccessLogEntry,
  ServiceInfo,
} from './types'

// Window.daemonApi is declared in src/env.d.ts alongside the other
// preload surfaces (electronAPI, __APP_VERSION__). Moved there so files
// that don't import from this module still see the global type.

// Exported so pages hitting ad-hoc daemon endpoints via raw fetch() (10+
// pages used to ship their own slightly-different copy of this) share
// the exact same port/token resolution logic as the typed API surface.
export function daemonBaseUrl(): string {
  // Priority: (1) preload getPort() — re-reads the port file on every call,
  // so daemon restarts (new port/token) are picked up live, and (2) URL query
  // param ONLY as a browser/dev fallback where preload isn't injected.
  // The URL param is intentionally NOT used in packaged Electron: the renderer
  // URL is frozen at window.loadURL time, so after a daemon restart it keeps
  // pointing at the old port and every fetch fails until the user reloads.
  // The preload value, by contrast, refreshes from disk on each call.
  const preloadPort = window.daemonApi?.getPort?.()
  if (typeof preloadPort === 'number' && preloadPort > 0) {
    return `http://localhost:${preloadPort}`
  }
  // Browser/dev fallback only — packaged renderer always has window.daemonApi
  // (preload runs before the page loads, so getPort()>0 for any live daemon).
  if (!window.daemonApi) {
    const urlPort = new URLSearchParams(window.location.search).get('port')
    if (urlPort && /^\d+$/.test(urlPort)) {
      return `http://localhost:${parseInt(urlPort, 10)}`
    }
  }
  // Final fallback. Matches the daemon's port-range base (Program.cs
  // PORT_BASE = 17280) so any early fetch before the port file lands
  // has a realistic chance of succeeding. Was `5199` historically — a
  // stale default from the pre-port-probing daemon config; every fetch
  // hitting it after daemon moved to 17280 lit Sentry FRONT-D ("Failed
  // to fetch localhost:5199"). If the fallback itself is unreachable
  // the fetch error becomes actionable ("daemon not running") instead
  // of silently chasing a dead port.
  return 'http://localhost:17280'
}

// Exported alongside daemonBaseUrl so pages can build their own raw
// fetch() calls without re-implementing the token resolution. Each page
// previously shipped its own version — some forgot to include
// Content-Type, some forgot the Bearer token prefix, some used
// `getToken()` without optional-chaining.
export function daemonAuthHeaders(extra?: HeadersInit): Record<string, string> {
  // daemonToken() handles the preload-first / query fallback — same logic.
  const token = daemonToken()
  const headers: Record<string, string> = { 'Content-Type': 'application/json' }
  if (token) headers['Authorization'] = `Bearer ${token}`
  if (extra) {
    // Normalise HeadersInit shapes to a [string, string][] list. The
    // Headers DOM iterator is typed as Iterator<[string, string]> in
    // lib.dom.d.ts but TypeScript's NoImplicitAny on `entries()` over
    // the iterator confuses tsc without an explicit cast.
    const entries: [string, string][] = extra instanceof Headers
      ? Array.from(extra as unknown as Iterable<[string, string]>)
      : Array.isArray(extra)
        ? extra as [string, string][]
        : Object.entries(extra) as [string, string][]
    for (const [k, v] of entries) headers[k] = v
  }
  return headers
}

/**
 * Raw token lookup — preload value first, then URL query fallback.
 * Exported for call-sites that need the token as a URL query parameter
 * (EventSource doesn't accept Authorization headers, image <img> src
 * needs ?token=… in the URL). For fetch() calls prefer
 * daemonAuthHeaders which builds the Authorization header directly.
 */
export function daemonToken(): string {
  // Same logic as daemonBaseUrl: preload value first (re-reads the port file
  // so a daemon restart's new token is picked up live), URL query string only
  // when preload is absent (browser/dev). In packaged Electron the URL token
  // goes stale across daemon restarts and any fetch using it 401s.
  const preloadToken = window.daemonApi?.getToken?.()
  if (preloadToken) return preloadToken
  if (!window.daemonApi) {
    return new URLSearchParams(window.location.search).get('token') || ''
  }
  return ''
}

/**
 * Non-2xx daemon answer. `code` is the machine-readable `code` field some
 * endpoints add to the JSON body so the UI can word the error itself.
 */
export class DaemonError extends Error {
  readonly code?: string
  constructor(
    message: string,
    readonly status: number,
    readonly detail: string,
    readonly body?: Record<string, unknown>,
  ) {
    super(message)
    this.code = typeof body?.code === 'string' ? body.code : undefined
  }
}

const PRELOAD_REFRESH_MS = 300 // a bit over preload.ts REFRESH_MS
const TOKEN_WAIT_MS = 20_000 // daemon cold start writes the port file in ~5-15 s

async function json<T>(path: string, init?: RequestInit, onResponse?: (r: Response) => void): Promise<T> {
  // In Electron the token comes only from the port file. Until the daemon has
  // written it, a request would carry no token and come back 401. A page that
  // mounts during daemon start waits for the token instead of showing an error;
  // only a daemon that stays down past TOKEN_WAIT_MS fails like an unreachable one.
  if (window.daemonApi && !daemonToken()) {
    const deadline = Date.now() + TOKEN_WAIT_MS
    while (!daemonToken() && Date.now() < deadline) {
      await new Promise(res => setTimeout(res, PRELOAD_REFRESH_MS))
    }
    if (!daemonToken()) throw new TypeError('Failed to fetch: daemon not ready (no port file yet)')
  }
  const send = () => fetch(`${daemonBaseUrl()}${path}`, {
    ...init,
    headers: daemonAuthHeaders(init?.headers),
  })
  let r = await send()
  // A 401 right after a daemon restart means our token is from the old port
  // file; once preload re-reads it the same request goes through.
  if (r.status === 401 && window.daemonApi) {
    const stale = daemonToken()
    await new Promise(res => setTimeout(res, PRELOAD_REFRESH_MS))
    if (daemonToken() !== stale) r = await send()
  }
  if (!r.ok) {
    // Extract the real error from the response body when available.
    // Daemon endpoints consistently return { error: "..." } or plain JSON
    // with a message/detail field — try all common shapes before falling
    // back to the generic HTTP status. Without this, any 400/500 from the
    // daemon renders as "HTTP 400 Bad Request" in the UI with zero context.
    let detail = ''
    let parsed: Record<string, unknown> | undefined
    try {
      const txt = await r.text()
      if (txt) {
        try {
          const body: unknown = JSON.parse(txt)
          if (typeof body === 'string') {
            detail = body
          } else if (body && typeof body === 'object') {
            const rec = body as Record<string, unknown>
            parsed = rec
            for (const key of ['error', 'message', 'detail', 'title']) {
              const v = rec[key]
              if (typeof v === 'string' && v) { detail = v; break }
            }
          }
          if (!detail) detail = txt.length < 300 ? txt : ''
        } catch {
          // non-JSON plain-text body
          if (txt.length < 300) detail = txt
        }
      }
    } catch { /* couldn't read body — fall through */ }
    const prefix = `HTTP ${r.status} ${r.statusText}`
    throw new DaemonError(detail ? `${prefix}: ${detail}` : prefix, r.status, detail, parsed)
  }
  onResponse?.(r)
  // DELETE endpoints (sites, binaries, …) answer 204 No Content. Calling
  // r.json() on an empty body throws, which made successful deletes surface
  // as "Delete failed" in the UI.
  if (r.status === 204) return undefined as T
  const body = await r.text()
  return (body ? JSON.parse(body) : undefined) as T
}

// Status
export const fetchStatus = (): Promise<StatusResponse> =>
  json('/api/status')

// MCP intent confirmation (Mode A hybrid flow). The wdc GUI calls this
// when the user clicks Approve on the McpConfirmBanner — flips
// deploy_intents.confirmed_at so the destructive route can fire.
// Returns 200 on success, 409 when already confirmed (banner double-click),
// 404 when the intent vanished (expired + swept by IntentSweeperService).
export interface ConfirmIntentResponse {
  intentId: string
  confirmedAt: string
}
export const confirmIntent = (intentId: string): Promise<ConfirmIntentResponse> =>
  json(`/api/mcp/intents/${encodeURIComponent(intentId)}/confirm`, { method: 'POST' })

/**
 * Phase 6.11b — admin inventory of all MCP-signed intents (read-only).
 * Returns newest-first up to `limit` (server caps at 500). Each entry
 * carries a derived `state` field: pending_confirmation | ready | consumed |
 * revoked | expired.
 */
export interface IntentInventoryEntry {
  intentId: string
  domain: string
  host: string
  releaseId: string | null
  /** What exactly is approved (SQL text, deploy, snapshot, DNS record) and the daemon's description of it. */
  subject?: string | null
  subjectLabel?: string | null
  /**
   * Phase 7.4a — open kind namespace; can be any plugin-defined id like
   * "nksbackup:restore", not just the four legacy core kinds.
   */
  kind: string
  /**
   * Phase 7.5+ — registry-resolved label / danger / owning plugin id,
   * surfaced by the inventory endpoint when the kind is registered.
   * Null when the daemon's IDestructiveOperationKinds doesn't know
   * the kind (post-uninstall, or pre-registration race).
   */
  kindLabel: string | null
  kindDanger: 'reversible' | 'destructive' | null
  kindPluginId: string | null
  expiresAt: string
  usedAt: string | null
  /** Set when the operator rejected (revoked) the intent; usedAt is set too. */
  revokedAt?: string | null
  confirmedAt: string | null
  createdAt: string
  // Phase 7.5+++ — id of the grant that auto-confirmed this intent,
  // or null when the operator confirmed manually via the GUI banner
  // (or used the allowUnconfirmed CI escape hatch).
  matchedGrantId?: string | null
  /**
   * Set when the agent asked the operator to approve this intent through
   * confirm-request (GUI/CI-minted intents never do), with the description
   * it gave. Absent on daemons that predate migration 019.
   */
  confirmRequestedAt?: string | null
  prompt?: string | null
  /** Kind is listed in mcp.always_confirm_kinds, so grants were skipped. */
  alwaysConfirm?: boolean
  /**
   * MCP session (one AI client process) and AI client id
   * (`client:<name>`) that asked for approval, as the MCP server reported
   * them. Null for intents that never asked, or from daemons before migration 020.
   */
  sessionId?: string | null
  clientId?: string | null
  state: 'consumed' | 'revoked' | 'expired' | 'pending_confirmation' | 'ready'
}

export interface IntentInventoryResponse {
  count: number
  entries: IntentInventoryEntry[]
}

export const fetchIntentInventory = (
  limit = 100,
  matchedGrantId?: string | null,
): Promise<IntentInventoryResponse> => {
  // Phase 7.5+++ — optional matchedGrantId filter for "show all
  // intents this grant approved" drilldown from McpGrants → McpIntents.
  const params = new URLSearchParams({ limit: String(limit) })
  if (matchedGrantId) params.set('matchedGrantId', matchedGrantId)
  return json(`/api/mcp/intents?${params.toString()}`)
}

/**
 * Requests still waiting for the operator: asked via confirm-request, not
 * confirmed, not used, not expired. The GUI loads these on start and on
 * daemon reconnect so a request that arrived while WDC was closed can
 * still be approved.
 */
export const fetchPendingIntents = (limit = 100): Promise<IntentInventoryResponse> =>
  json(`/api/mcp/intents?${new URLSearchParams({ limit: String(limit), pendingOnly: 'true' }).toString()}`)

export interface RevokeIntentResponse {
  intentId: string
  revokedAt: string
}

/**
 * Phase 6.12b — neuter an intent before an AI client fires it. Marks
 * used_at server-side without actually consuming, so the intent moves
 * to the consumed state and any subsequent ValidateAndConsumeAsync
 * returns already_used.
 */
export const revokeIntent = (intentId: string): Promise<RevokeIntentResponse> =>
  json(`/api/mcp/intents/${encodeURIComponent(intentId)}/revoke`, { method: 'POST' })

// ----------------------------------------------------------------------------
// Phase 8 — MCP tool call audit log. Records every MCP call (read + write),
// not just signed intents. Powers the unified Activity feed in McpHub.
// ----------------------------------------------------------------------------
export interface McpToolCallEntry {
  id: string
  calledAt: string
  sessionId: string | null
  caller: string
  toolName: string
  argsSummary: string | null
  argsHash: string | null
  durationMs: number
  resultCode: string
  errorMessage: string | null
  dangerLevel: 'read' | 'mutate' | 'destructive'
  intentId: string | null
}

export interface McpToolCallList {
  entries: McpToolCallEntry[]
  total: number
  limit: number
  offset: number
}

export interface McpToolCallStats {
  total: number
  reads: number
  mutates: number
  destructives: number
  errors: number
  lastCalledAt: string | null
  distinctSessions: number
  p50DurationMs: number
  p95DurationMs: number
  p99DurationMs: number
  callsPerMinute: number
  errorRatePercent: number
}

export const fetchMcpToolCalls = (
  limit = 50,
  offset = 0,
  dangerLevel?: string | null,
  toolName?: string | null,
  sessionId?: string | null,
  searchQuery?: string | null,
): Promise<McpToolCallList> => {
  const params = new URLSearchParams({ limit: String(limit), offset: String(offset) })
  if (dangerLevel) params.set('dangerLevel', dangerLevel)
  if (toolName) params.set('toolName', toolName)
  if (sessionId) params.set('sessionId', sessionId)
  if (searchQuery) params.set('q', searchQuery)
  return json(`/api/mcp/tool-calls?${params.toString()}`)
}

export const fetchMcpToolCallStats = (withinMinutes = 1440): Promise<McpToolCallStats> =>
  json(`/api/mcp/tool-calls/stats?withinMinutes=${withinMinutes}`)

export interface McpToolCallTimelineBucket {
  hour: string  // 'YYYY-MM-DDTHH'
  reads: number
  mutates: number
  destructives: number
  errors: number
  total: number
}

export const fetchMcpToolCallTimeline = (
  withinHours = 24,
): Promise<{ withinHours: number; buckets: McpToolCallTimelineBucket[] }> =>
  json(`/api/mcp/tool-calls/timeline?withinHours=${withinHours}`)

export interface McpToolCallByToolRow {
  toolName: string
  count: number
  avgDurationMs: number
  dangerLevel: string
  errors: number
}

export const fetchMcpToolCallsByTool = (
  withinHours = 24,
  limit = 10,
): Promise<{ withinHours: number; limit: number; rows: McpToolCallByToolRow[] }> =>
  json(`/api/mcp/tool-calls/by-tool?withinHours=${withinHours}&limit=${limit}`)

// Phase 8 — Suggested grants. Backend aggregates manually-approved
// intents over the last N days and surfaces (kind, domain, host) tuples
// the operator confirmed >= minOccurrences times without a matching
// grant — actionable hint to create an auto-approve rule.
export interface McpGrantSuggestion {
  kind: string
  kindLabel: string | null
  kindDanger: string | null
  domain: string
  host: string
  /** The one AI client that asked every time; null when there were more or it is unknown. */
  clientId?: string | null
  occurrences: number
  lastConfirmedAt: string | null
}

export interface McpGrantSuggestions {
  withinDays: number
  minOccurrences: number
  count: number
  suggestions: McpGrantSuggestion[]
}

export const fetchMcpSuggestedGrants = (
  withinDays = 7,
  minOccurrences = 3,
): Promise<McpGrantSuggestions> =>
  json(`/api/mcp/grants/suggested?withinDays=${withinDays}&minOccurrences=${minOccurrences}`)

// ----------------------------------------------------------------------------
// Phase 7.3 — MCP grants (persistent trust). Banner buttons + admin page
// hit these endpoints. Backend = /api/mcp/grants in Program.cs.
// ----------------------------------------------------------------------------
export type McpGrantScopeType = 'session' | 'instance' | 'api_key' | 'always'

export interface McpGrantRow {
  id: string
  scopeType: McpGrantScopeType
  scopeValue: string | null
  kindPattern: string
  targetPattern: string
  /** '*' or the one host the rule covers; absent from older daemons. */
  hostPattern?: string
  grantedAt: string
  expiresAt: string | null
  grantedBy: string
  revokedAt: string | null
  note: string | null
  // Phase 7.5+++ — match telemetry. matchCount=0 + lastMatchedAt=null
  // means the grant has never auto-confirmed an intent.
  matchCount?: number
  lastMatchedAt?: string | null
  // Phase 7.5+++ — rate limit. 0 = no cooldown (default behaviour).
  // After a match, validator skips this grant for N seconds.
  minCooldownSeconds?: number
}

export interface McpGrantCreateBody {
  scopeType: McpGrantScopeType
  scopeValue: string | null
  kindPattern?: string
  targetPattern?: string
  /** Defaults to '*', any host. */
  hostPattern?: string
  expiresAt?: string | null
  grantedBy?: string
  note?: string
  // Phase 7.5+++ — optional rate limit. 0 = no cooldown.
  minCooldownSeconds?: number
}

export interface McpGrantsListResult {
  count: number
  total?: number
  page?: number
  pageSize?: number
  totalPages?: number
  entries: McpGrantRow[]
}

export const listMcpGrants = (
  includeRevoked = false,
  page?: number,
  pageSize?: number,
): Promise<McpGrantsListResult> => {
  // Phase 7.5+++ — opt-in audit view + pagination. Defaults preserve
  // backward compat (single un-paged response when page/pageSize omitted
  // — daemon still applies its default 50-row page).
  const params = new URLSearchParams()
  if (includeRevoked) params.set('includeRevoked', 'true')
  if (page !== undefined) params.set('page', String(page))
  if (pageSize !== undefined) params.set('pageSize', String(pageSize))
  const qs = params.toString()
  return json(`/api/mcp/grants${qs ? `?${qs}` : ''}`)
}

/** Every rule; the daemon returns at most 500 per request. */
export async function listAllMcpGrants(includeRevoked = false): Promise<McpGrantRow[]> {
  const rows: McpGrantRow[] = []
  for (let page = 1; ; page++) {
    const { entries, totalPages } = await listMcpGrants(includeRevoked, page, 500)
    rows.push(...entries)
    if (entries.length === 0 || page >= (totalPages ?? 1)) return rows
  }
}

export interface McpGrantUpdateBody {
  minCooldownSeconds?: number
  expiresAt?: string | null  // null = make permanent
  note?: string
}

export const updateMcpGrant = (
  id: string,
  body: McpGrantUpdateBody,
): Promise<{ id: string; status: string }> =>
  json(`/api/mcp/grants/${encodeURIComponent(id)}`, {
    method: 'PATCH',
    body: JSON.stringify(body),
  })

// ----------------------------------------------------------------------------
// Phase 7.4b — registered destructive op kinds (deploy/restore/+ plugin-defined).
// Read-only discovery surface so the GUI + MCP clients see what they can mint.
// ----------------------------------------------------------------------------
export interface McpKindRow {
  id: string
  label: string
  pluginId: string
  danger: 'reversible' | 'destructive'
  // Phase 7.5+++ — lifetime intent count for this kind (all states).
  // Optional for backward compat with daemons that don't expose it yet.
  intentCount?: number
  // Phase 7.5+++ — true when this kind is in mcp.always_confirm_kinds,
  // i.e. the validator skips grant auto-approval for it. Optional for
  // backward compat with older daemons.
  alwaysConfirm?: boolean
  /** Capability-group kind: a grant with kind '*' never approves it. */
  ignoresWildcardGrants?: boolean
}

export const listMcpKinds = (): Promise<{ count: number; entries: McpKindRow[] }> =>
  json('/api/mcp/kinds')

export const createMcpGrant = (body: McpGrantCreateBody): Promise<{ id: string; status: string }> =>
  json('/api/mcp/grants', { method: 'POST', body: JSON.stringify(body) })

export const revokeMcpGrant = (id: string): Promise<{ id: string; status: string }> =>
  json(`/api/mcp/grants/${encodeURIComponent(id)}`, { method: 'DELETE' })

// Phase 7.5+++ — manual sweep trigger. Returns the count of grants
// the janitor deleted (expired past grace OR revoked past audit window).
export const sweepMcpGrantsNow = (): Promise<{ deleted: number }> =>
  json('/api/mcp/grants/sweep-now', { method: 'POST' })

// Phase 7.5+++ — bulk import from a previously-exported envelope.
// Server skips dup ids; payload is the raw text the user uploaded
// (we don't re-parse client-side so unknown fields pass through).
export interface McpGrantsImportResult {
  imported: number
  skipped: number
  errors: Array<{ index: number; error: string }>
}

export const importMcpGrants = (envelopeJson: string): Promise<McpGrantsImportResult> =>
  json('/api/mcp/grants/import', { method: 'POST', body: envelopeJson })

// Phase 7.5+++ — dry-run grant matching. Asks "would these caller
// identity slots + kind + target match an existing active grant?"
// without firing an intent. Returns the matching grant's metadata so
// operators can see WHY (e.g. "matched scope=always with kind=*").
export interface McpGrantTestMatchBody {
  sessionId?: string | null
  instanceId?: string | null
  apiKeyId?: string | null
  kind: string
  target: string
  host?: string | null
}

export interface McpGrantTestMatchResult {
  matched: boolean
  /** Why the request would still wait for the user although a rule fits it. */
  blockedBy?: 'always_confirm' | 'catch_all' | 'cooldown' | null
  grant?: {
    id: string
    scopeType: string
    scopeValue: string | null
    kindPattern: string
    targetPattern: string
    hostPattern?: string
    matchCount?: number
    lastMatchedAt?: string | null
  }
}

export const testMatchMcpGrant = (
  body: McpGrantTestMatchBody,
): Promise<McpGrantTestMatchResult> =>
  json('/api/mcp/grants/test-match', {
    method: 'POST',
    body: JSON.stringify(body),
  })

// Phase 7.5+++ — server-side aggregate stats. Single call returns
// counts the GUI would otherwise compute by walking the full grant
// list. Useful for the McpHub badge + Settings snapshot.
export interface McpGrantsStats {
  total: number
  active: number
  deadweight: number
  totalMatches: number
  lastMatchAt: string | null
}

export const fetchMcpGrantsStats = (): Promise<McpGrantsStats> =>
  json('/api/mcp/grants/stats')

// System info (os tag, arch tag, daemon version, counts, catalog status)
export interface SystemInfo {
  daemon: { version: string; uptime: number; pid: number }
  services: { running: number; total: number }
  sites: number
  plugins: number
  binaries: number
  /** Absolute daemon data root (WDC_DATA_DIR / portable.txt aware). */
  dataDir?: string
  os: {
    platform: string
    version: string
    /** "Windows 11 (build 26100)"; raw OS description elsewhere. */
    name?: string
    machine: string
    /** The user's home folder, where the new-site dialog suggests a site folder. */
    homeDir?: string
    tag: 'windows' | 'linux' | 'macos' | 'unknown'
    arch: 'x64' | 'x86' | 'arm64' | 'arm' | 'unknown'
  }
  runtime: { dotnet: string; arch: string }
  /** Catalog health snapshot — populated after CatalogClient.RefreshAsync. */
  catalog: {
    url: string
    cachedCount: number
    lastFetch: string | null
    reachable: boolean
  }
}
export const fetchSystem = (): Promise<SystemInfo> => json('/api/system')

export interface BindAddressOption {
  value: string
  label: string
  description: string
  wildcard: boolean
  loopback: boolean
  interfaceName?: string | null
}
export const fetchBindAddressOptions = (): Promise<BindAddressOption[]> =>
  json('/api/sites/bind-addresses')

// Settings store — flat "category.key" → string map the daemon persists
// in SQLite. Used by Settings.vue (read + write + sync compare) and by
// Login.vue (read-only, to pre-fill the catalog URL). Several pages and
// the sync flow re-fetch the same endpoint; keeping a single helper
// avoids drift between the raw fetch() call sites.
export const fetchSettings = (): Promise<Record<string, string>> =>
  json('/api/settings')

export const saveSettings = (patch: Record<string, string>): Promise<void> =>
  json('/api/settings', { method: 'PUT', body: JSON.stringify(patch) })

// Services
export const fetchServices = (): Promise<ServiceInfo[]> =>
  json('/api/services')

export const startService = (id: string) =>
  json<{ ok: boolean; message: string; pid?: number }>(`/api/services/${id}/start`, { method: 'POST' })

export const stopService = (id: string) =>
  json<{ ok: boolean; message: string }>(`/api/services/${id}/stop`, { method: 'POST' })

export const restartService = (id: string) =>
  json<{ ok: boolean }>(`/api/services/${id}/restart`, { method: 'POST' })

/** Last `lines` log lines of a service (plugin-managed log file). */
export const fetchServiceLogs = (id: string, lines = 30): Promise<string[]> =>
  json(`/api/services/${encodeURIComponent(id)}/logs?lines=${lines}`)

/** One step of a site apply — mirrors SiteApplyStep on the daemon. */
export interface SiteApplyStepDto {
  name: string
  status: 'ok' | 'skipped' | 'failed'
  detail?: string | null
}

/** Outcome of a site apply, from POST /api/sites/{domain}/apply or the site:applied event. */
export interface SiteApplyResultDto {
  domain: string
  success: boolean
  steps: SiteApplyStepDto[]
  /** When the daemon finished the apply (ms since epoch). */
  at?: number
}

/** Re-runs the apply pipeline for one site and returns the per-step result. */
export const applySite = (domain: string): Promise<SiteApplyResultDto> =>
  json(`/api/sites/${encodeURIComponent(domain)}/apply`, { method: 'POST' })

/** Last apply result of every site the daemon has applied since it started. */
export const fetchSiteApplyStatus = (): Promise<SiteApplyResultDto[]> =>
  json('/api/sites/apply-status')

// Sites
export const fetchSites = (): Promise<SiteInfo[]> =>
  json('/api/sites')

/**
 * Wrapper shape POST/PUT /api/sites may return when soft validations
 * fire (bind-IP not on any active NIC, framework auto-detect hint).
 * The daemon emits the raw SiteInfo on the happy path and the wrapper
 * only when warnings/hints exist — consumers must unwrap before using
 * `.domain` / `.bindAddresses` / etc.
 */
export type SiteCreateResponse = SiteInfo | { site: SiteInfo; warnings?: string[]; hints?: string[] }
export type SiteUpdateResponse = SiteInfo | { site: SiteInfo; warnings?: string[] }

export const createSite = (data: Partial<SiteInfo>) =>
  json<SiteCreateResponse>('/api/sites', { method: 'POST', body: JSON.stringify(data) })

/** Resolves to what the daemon could not clean up (empty when everything is gone). */
export const deleteSite = async (id: string): Promise<string[]> =>
  (await json<{ warnings?: string[] } | undefined>(`/api/sites/${encodeURIComponent(id)}`, { method: 'DELETE' }))?.warnings ?? []

/** Soft-enables or soft-disables a site (vhost removed, configuration kept). Resolves to the steps that failed. */
export const setSiteEnabled = async (id: string, enabled: boolean): Promise<string[]> =>
  (await json<SiteInfo | { site: SiteInfo; warnings?: string[] }>(
    `/api/sites/${encodeURIComponent(id)}/enabled`, { method: 'PATCH', body: JSON.stringify({ enabled }) },
  ) as { warnings?: string[] }).warnings ?? []

/** `existed` is true when the database was there before and nothing was created. */
export const createDatabase = (name: string): Promise<{ name: string; existed?: boolean }> =>
  json('/api/databases', { method: 'POST', body: JSON.stringify({ name }) })

export const updateSite = (id: string, data: Partial<SiteInfo>) =>
  json<SiteUpdateResponse>(`/api/sites/${encodeURIComponent(id)}`, { method: 'PUT', body: JSON.stringify(data) })

// Docker Compose detection — returns whether the site's document root
// contains a compose file. Phase 11 foothold (commit 2a92687).
export interface DockerComposeStatus {
  hasCompose: boolean
  composeFile: string | null
  fileName: string | null
}
export const fetchDockerComposeStatus = (domain: string): Promise<DockerComposeStatus> =>
  json(`/api/sites/${encodeURIComponent(domain)}/docker-compose`)

export const composeUp = (domain: string) =>
  json<{ ok: boolean; output: string }>(`/api/sites/${encodeURIComponent(domain)}/docker-compose/up`, { method: 'POST' })

export const composeDown = (domain: string) =>
  json<{ ok: boolean; output: string }>(`/api/sites/${encodeURIComponent(domain)}/docker-compose/down`, { method: 'POST' })

export const composeRestart = (domain: string) =>
  json<{ ok: boolean; output: string }>(`/api/sites/${encodeURIComponent(domain)}/docker-compose/restart`, { method: 'POST' })

export const composePs = (domain: string) =>
  json<{ ok: boolean; output: string }>(`/api/sites/${encodeURIComponent(domain)}/docker-compose/ps`)

// Backup management
export interface BackupEntry {
  path: string
  size: number
  createdUtc: string
  /** False for a damaged file, which holds nothing to restore. */
  readable?: boolean
}
export const fetchBackups = () =>
  json<{ count: number; backups: BackupEntry[] }>('/api/backup/list')

export const createBackup = () =>
  json<{
    path: string
    files: number
    size: number
    /** Asked-for content left out, e.g. Databases while MySQL is stopped. */
    skipped?: Array<{ content: string; detail: string }>
  }>('/api/backup', { method: 'POST' })

/**
 * Downloads a backup archive through an authenticated fetch and saves it
 * via a blob link. window.open was denied by the Electron window-open
 * handler, and a plain <a download> to the daemon carried no token.
 */
export async function downloadBackup(path?: string): Promise<void> {
  const qs = path ? `?path=${encodeURIComponent(path)}` : ''
  const r = await fetch(`${daemonBaseUrl()}/api/backup/download${qs}`, { headers: daemonAuthHeaders() })
  if (!r.ok) throw new Error(`HTTP ${r.status} ${r.statusText}`)
  const blob = await r.blob()
  const disposition = r.headers.get('content-disposition') ?? ''
  const fromHeader = /filename\*?=(?:UTF-8'')?"?([^";]+)"?/i.exec(disposition)?.[1]
  const name = fromHeader
    ? decodeURIComponent(fromHeader)
    : (path?.split(/[\\/]/).pop() || 'wdc-backup.zip')
  const url = URL.createObjectURL(blob)
  try {
    const a = document.createElement('a')
    a.href = url
    a.download = name
    document.body.appendChild(a)
    a.click()
    a.remove()
  } finally {
    setTimeout(() => URL.revokeObjectURL(url), 60_000)
  }
}

// Per-site metrics — Phase 11 performance monitoring foothold
export interface SiteMetrics {
  domain: string
  hasMetrics: boolean
  accessLog: {
    path: string
    sizeBytes: number
    requestCount: number
    lastWriteUtc: string
  } | null
}
export const fetchSiteMetrics = (domain: string): Promise<SiteMetrics> =>
  json(`/api/sites/${encodeURIComponent(domain)}/metrics`)

export const getHistoricalMetrics = (
  domain: string,
  opts?: { date?: string; granularity?: string },
): Promise<HistoricalMetrics> => {
  const params = new URLSearchParams()
  if (opts?.date) params.set('date', opts.date)
  if (opts?.granularity) params.set('granularity', opts.granularity)
  const qs = params.toString()
  return json(`/api/sites/${encodeURIComponent(domain)}/metrics/historical${qs ? '?' + qs : ''}`)
}

export const getErrorLogs = (
  domain: string,
  opts?: { lines?: number; since?: string },
): Promise<SiteErrorLogEntry[]> => {
  const params = new URLSearchParams()
  if (opts?.lines !== undefined) params.set('lines', String(opts.lines))
  if (opts?.since) params.set('since', opts.since)
  const qs = params.toString()
  return json(`/api/sites/${encodeURIComponent(domain)}/logs/errors${qs ? '?' + qs : ''}`)
}

export const getAccessLogs = (
  domain: string,
  opts?: { lines?: number; since?: string },
): Promise<AccessLogEntry[]> => {
  const params = new URLSearchParams()
  if (opts?.lines !== undefined) params.set('lines', String(opts.lines))
  if (opts?.since) params.set('since', opts.since)
  const qs = params.toString()
  return json(`/api/sites/${encodeURIComponent(domain)}/logs/access${qs ? '?' + qs : ''}`)
}

// PHP
export const fetchPhpVersions = (): Promise<PhpVersion[]> =>
  json('/api/php/versions')

/** The version new sites start with. */
export const setDefaultPhp = (version: string): Promise<{ version: string }> =>
  json('/api/php/default', { method: 'PUT', body: JSON.stringify({ version }) })

// Filesystem browse (folder picker dialog)
export interface FsEntry {
  name: string
  path: string
  isDir: boolean
  isFile: boolean
  size: number
}
export interface FsBrowseResponse {
  path: string
  parent: string | null
  entries: FsEntry[]
}
export const browseFolder = (path?: string): Promise<FsBrowseResponse> =>
  json(`/api/fs/browse${path ? `?path=${encodeURIComponent(path)}` : ''}`)

// ─── Cloudflare Tunnel plugin ─────────────────────────────────────────
export interface CloudflareConfig {
  cloudflaredPath?: string | null
  tunnelToken?: string | null
  tunnelName?: string | null
  tunnelId?: string | null
  apiToken?: string | null
  accountId?: string | null
  defaultZoneId?: string | null
  startupTimeoutSecs?: number
  subdomainTemplate?: string | null
}

export const fetchCloudflareConfig = (): Promise<CloudflareConfig> =>
  json('/api/cloudflare/config')

export const saveCloudflareConfig = (cfg: Partial<CloudflareConfig>): Promise<CloudflareConfig> =>
  json('/api/cloudflare/config', { method: 'PUT', body: JSON.stringify(cfg) })

/**
 * Cloudflare API v4 response envelope. The daemon proxies CF responses
 * through `/api/cloudflare/*` preserving this shape. Generic over the
 * payload so each endpoint can pin `result` to its own subtype instead
 * of stringly-typed `any` returns.
 */
export interface CfResponse<T> {
  success: boolean
  result?: T
  errors?: Array<{ code?: number; message?: string }>
  messages?: Array<{ code?: number; message?: string }>
}

export const verifyCloudflareToken = (): Promise<CfResponse<unknown>> =>
  json('/api/cloudflare/verify')

export const fetchCloudflareZones = (): Promise<CfResponse<Array<{ id: string; name: string }>>> =>
  json('/api/cloudflare/zones')

export const fetchCloudflareDns = (
  zoneId: string,
): Promise<CfResponse<Array<{ id: string; type: string; name: string; content: string; proxied: boolean }>>> =>
  json(`/api/cloudflare/zones/${zoneId}/dns`)

export interface CfDnsRecordCreate {
  type: string
  name: string
  content: string
  proxied?: boolean
  ttl?: number
}
export const createCloudflareDns = (zoneId: string, body: CfDnsRecordCreate): Promise<CfResponse<{ id: string }>> =>
  json(`/api/cloudflare/zones/${zoneId}/dns`, { method: 'POST', body: JSON.stringify(body) })

export const deleteCloudflareDns = (zoneId: string, recordId: string): Promise<CfResponse<{ id?: string }>> =>
  json(`/api/cloudflare/zones/${zoneId}/dns/${recordId}`, { method: 'DELETE' })

export const fetchCloudflareTunnels = (): Promise<CfResponse<Array<{ id: string; name: string }>>> =>
  json('/api/cloudflare/tunnels')

export interface CfIngressRule {
  hostname: string
  service: string
}

/**
 * Cloudflare v4 response envelope, trimmed to the fields we bind.
 * The full upstream shape has `success`, `errors`, `messages`, etc., but
 * pinning just `result.config.ingress` captures what the ingress tab
 * reads off the endpoint.
 */
export interface CfTunnelConfigResponse {
  result?: {
    config?: {
      ingress?: Array<Partial<CfIngressRule>>
    }
  }
}

export const fetchCloudflareTunnelConfig = (tunnelId: string): Promise<CfTunnelConfigResponse> =>
  json(`/api/cloudflare/tunnels/${tunnelId}/configuration`)

export const updateCloudflareTunnelIngress = (
  tunnelId: string,
  rules: CfIngressRule[],
): Promise<{ ok: boolean }> =>
  json(`/api/cloudflare/tunnels/${tunnelId}/configuration`, {
    method: 'PUT',
    body: JSON.stringify({ rules }),
  })

export interface CloudflareAutoSetupResult {
  ok: boolean
  account: { id: string; name: string }
  tunnel: { id: string; name: string }
  tokenFetched: boolean
}
export const cloudflareAutoSetup = (apiToken: string): Promise<CloudflareAutoSetupResult> =>
  json('/api/cloudflare/auto-setup', {
    method: 'POST',
    body: JSON.stringify({ apiToken }),
  })

export const cloudflareSync = (): Promise<{ ok: boolean; synced: number; sites: string[] }> =>
  json('/api/cloudflare/sync', { method: 'POST' })

// ─── Catalog API account + device management ──────────────────────────
// These call the catalog-api directly (not the daemon), using JWT auth.

/** The daemon's rule: https, or plain http to this computer. The account token and password go there. */
export function isCatalogUrlAllowed(catalogUrl?: string): boolean {
  if (!catalogUrl) return true
  try {
    const u = new URL(catalogUrl)
    return u.protocol === 'https:' || (u.protocol === 'http:' && /^(localhost|127(\.\d+){3}|\[::1\])$/.test(u.hostname))
  } catch { return false }
}

export function catalogBase(catalogUrl?: string): string {
  if (!isCatalogUrlAllowed(catalogUrl)) throw new Error(i18n.global.t('settings.advanced.catalogUrlNotAllowed'))
  return (catalogUrl || 'https://wdc.nks-hub.cz').replace(/\/$/, '')
}

function jwtHeaders(token: string): Record<string, string> {
  return {
    'Content-Type': 'application/json',
    'Authorization': `Bearer ${token}`,
  }
}

export interface CatalogTokenResponse {
  token: string
  email: string
}

/**
 * F91.9: authoritative identity lookup. The catalog-api answered the SSO
 * flow and knows exactly who's behind the token — it in turn inherits
 * that identity from its own NKS SSO session. We ask it back over
 * /api/v1/auth/me (with a couple of common fallbacks for older builds)
 * rather than decoding the JWT ourselves, because the token's claim set
 * may be minimal and the catalog's user profile is richer (display name,
 * org roles, avatar, etc.).
 */
export interface CatalogMeResponse {
  id?: string
  email?: string
  name?: string
  username?: string
  avatar_url?: string
  roles?: string[]
  // Keep extra fields — profile shape can grow without breaking callers.
  [k: string]: unknown
}

export async function catalogMe(
  catalogUrl: string, token: string,
): Promise<CatalogMeResponse> {
  const base = catalogBase(catalogUrl)
  // Try the canonical path first, fall back to older shapes. Any 2xx wins.
  const candidates = ['/api/v1/auth/me', '/api/v1/me', '/api/v1/user/me']
  let lastError = ''
  for (const path of candidates) {
    try {
      const r = await fetch(`${base}${path}`, { headers: jwtHeaders(token) })
      if (r.ok) return await r.json() as CatalogMeResponse
      if (r.status === 404) { lastError = `404 ${path}`; continue }
      throw new Error(await catalogErrorMessage(r))
    } catch (e) {
      lastError = e instanceof Error ? e.message : String(e)
      if (path === candidates[candidates.length - 1]) throw new Error(lastError)
    }
  }
  throw new Error(lastError || 'catalog /me unavailable')
}

export async function catalogRegister(
  catalogUrl: string, email: string, password: string,
): Promise<CatalogTokenResponse> {
  const r = await fetch(`${catalogBase(catalogUrl)}/api/v1/auth/register`, {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ email, password }),
  })
  if (!r.ok) throw new Error(await catalogErrorMessage(r))
  return r.json()
}

export async function catalogLogin(
  catalogUrl: string, email: string, password: string,
): Promise<CatalogTokenResponse> {
  const r = await fetch(`${catalogBase(catalogUrl)}/api/v1/auth/login`, {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ email, password }),
  })
  if (!r.ok) throw new Error(await catalogErrorMessage(r))
  return r.json()
}

export interface DeviceInfo {
  device_id: string
  name: string | null
  os: string | null
  arch: string | null
  site_count: number | null
  last_seen_at: string | null
  updated_at: string | null
  online: boolean
  is_current: boolean
}

// Shared helper: extract { detail: "..." } or raw text from a failed
// catalog-api response so thrown errors surface the actual cause (auth
// expired, device not found, validation error) instead of a bare status.
async function catalogErrorMessage(r: Response): Promise<string> {
  const body = await r.json().catch(() => null)
  if (body && typeof body === 'object' && 'detail' in body && body.detail) {
    // FastAPI's HTTP 422 ships `detail` as an ARRAY of validation objects —
    // `{loc, msg, type, input, url}[]`. Naively calling String() on that
    // yields the infamous "[object Object],[object Object]" because Array
    // #toString delegates to each element's toString. We flatten each item
    // to its `msg` (or JSON-stringify as a last resort) so the UI surfaces
    // a readable error like "value is not a valid email address".
    const d: unknown = (body as Record<string, unknown>).detail
    if (Array.isArray(d)) {
      return d.map(item => {
        if (item && typeof item === 'object') {
          const rec = item as Record<string, unknown>
          if (typeof rec.msg === 'string') {
            const loc = Array.isArray(rec.loc) ? rec.loc.join('.') : null
            return loc ? `${loc}: ${rec.msg}` : rec.msg
          }
          try { return JSON.stringify(item) } catch { return String(item) }
        }
        return String(item)
      }).join('; ') || `HTTP ${r.status}`
    }
    if (typeof d === 'string') return d
    if (d && typeof d === 'object') {
      try { return JSON.stringify(d) } catch { /* fall through */ }
    }
  }
  const text = await r.text().catch(() => '')
  return text || `HTTP ${r.status}`
}

export async function fetchDevices(
  catalogUrl: string,
  token: string,
  currentDeviceId?: string,
): Promise<DeviceInfo[]> {
  // Pass current device id so the server can flag `is_current=true` on
  // the row representing the caller. The UI uses this for the "this
  // device" badge in the Devices tab.
  const qs = currentDeviceId ? `?current_device_id=${encodeURIComponent(currentDeviceId)}` : ''
  const r = await fetch(`${catalogBase(catalogUrl)}/api/v1/devices${qs}`, {
    headers: jwtHeaders(token),
  })
  if (!r.ok) throw new Error(await catalogErrorMessage(r))
  return r.json()
}

export async function pushConfigToDevice(
  catalogUrl: string, token: string, targetDeviceId: string, sourceDeviceId: string,
): Promise<unknown> {
  const r = await fetch(`${catalogBase(catalogUrl)}/api/v1/devices/${targetDeviceId}/push-config`, {
    method: 'POST',
    headers: jwtHeaders(token),
    body: JSON.stringify({ source_device_id: sourceDeviceId }),
  })
  if (!r.ok) throw new Error(await catalogErrorMessage(r))
  return r.json()
}

export const suggestCloudflareSubdomain = (domain: string): Promise<{ suggestion: string; domain: string }> =>
  json(`/api/cloudflare/suggest-subdomain?domain=${encodeURIComponent(domain)}`)

// Install the local mkcert CA into the system trust store so self-signed
// site certificates become trusted in browsers + system HTTP clients.
// Used by both SslManager.vue (as an explicit action) and OnboardingWizard
// (as part of the first-run flow).
export const installSslCa = (): Promise<{ ok: boolean }> =>
  json('/api/ssl/install-ca', { method: 'POST' })

// Plugins
export const fetchPlugins = (): Promise<PluginManifest[]> =>
  json('/api/plugins')

export interface MarketplacePlugin {
  id: string
  name: string
  version: string
  description: string
  downloadUrl: string
  /** SHA-256 of the archive at downloadUrl; the daemon refuses remote installs without it. */
  sha256?: string | null
  author: string
  license: string
  installed: boolean
  /** F91.12: true when the plugin was bundled with the daemon (vs.
   *  downloaded from the marketplace). Built-in plugins can be
   *  uninstalled (blacklisted) but never removed from disk, so the UI
   *  shows a "Restore" button instead of "Install" when builtIn. */
  builtIn?: boolean
}
export interface MarketplaceResponse {
  source: string
  reachable: boolean
  plugins: MarketplacePlugin[]
  count?: number
  error?: string
}
export const fetchMarketplace = (): Promise<MarketplaceResponse> =>
  json('/api/plugins/marketplace')

export interface InstallPluginResponse {
  installed: boolean
  id: string
  path: string
  restartRequired: boolean
  message: string
}
export const installPluginFromMarketplace = (id: string, downloadUrl: string, sha256?: string | null): Promise<InstallPluginResponse> =>
  json<InstallPluginResponse>('/api/plugins/install', {
    method: 'POST',
    body: JSON.stringify(sha256 ? { id, downloadUrl, sha256 } : { id, downloadUrl }),
  })

// Onboarding
export interface OnboardingState {
  completed: boolean
  prerequisites: {
    apacheInstalled: boolean
    phpInstalled: boolean
    mysqlInstalled: boolean
    mkcertBinaryInstalled: boolean
    mkcertCaInstalled: boolean
  }
  /** Newest installed version per app, null when not installed. Absent on older daemons. */
  versions?: Partial<Record<'apache' | 'php' | 'mysql' | 'mkcert', string | null>>
}
export const fetchOnboardingState = (): Promise<OnboardingState> =>
  json('/api/onboarding/state')

export interface OnboardingCompletion {
  completed: boolean
  /** What happened to the sample localhost site; `error` also covers a site that was created but not fully applied. */
  site?: { state: 'created' | 'exists' | 'failed' | 'skipped'; error: string | null }
}

/** Marks the wizard as done and, unless told otherwise, creates the sample localhost site. */
export const completeOnboarding = (seedSite = true): Promise<OnboardingCompletion> =>
  json(`/api/onboarding/complete${seedSite ? '' : '?seedSite=false'}`, { method: 'POST' })

export const enablePlugin = (id: string) =>
  json<void>(`/api/plugins/${id}/enable`, { method: 'POST' })

export const disablePlugin = (id: string) =>
  json<void>(`/api/plugins/${id}/disable`, { method: 'POST' })

// F91.4: removes the plugin files on disk. Requires the plugin be
// disabled first and no enabled plugin to declare a hard dependency on it.
export const uninstallPlugin = (id: string) =>
  json<{
    uninstalled: boolean
    id: string
    restartRequired: boolean
    message?: string
    deletedFiles?: number
    lockedFiles?: number
  }>(`/api/plugins/${id}`, { method: 'DELETE' })

// F91.7: graceful daemon restart. Daemon exits with code 99, Electron
// main respawns. Returns a Promise that resolves when the new daemon
// answers on the port file; callers can wait to know when reload is safe.
export const restartDaemon = () =>
  json<void>('/api/admin/restart', { method: 'POST' })

// F91.12: restore an uninstalled built-in plugin. Removes it from the
// uninstall blacklist and restarts the daemon. Returns rebuildRequired=true
// when the plugin's files are not on disk and it has to be installed again.
export const restorePlugin = (id: string) =>
  json<{
    restored: boolean
    id: string
    restartRequired: boolean
    rebuildRequired: boolean
    message: string
  }>(`/api/plugins/restore/${id}`, { method: 'POST' })

/**
 * F91.12: poll the daemon `/healthz` endpoint until it responds 200, or
 * until the timeout expires. Used after a restart so the UI waits for the
 * new daemon to be ready before loading fresh state. The old daemon stops
 * its services first, which alone can take half a minute.
 */
/**
 * Polls /healthz until the daemon answers. Pass the token that was current
 * before a restart: the old process keeps answering /healthz for a moment
 * before it exits, so only a rotated token (a new port file) proves the
 * respawned daemon is the one answering. Without it callers reloaded data
 * from the dying daemon.
 */
export async function waitForDaemon(timeoutMs = 60000, previousToken?: string): Promise<boolean> {
  const start = Date.now()
  while (Date.now() - start < timeoutMs) {
    // Outside Electron the token comes from ?token= and never rotates.
    if (previousToken && window.daemonApi && daemonToken() === previousToken) {
      await new Promise(res => setTimeout(res, 400))
      continue
    }
    try {
      const r = await fetch(`${daemonBaseUrl()}/healthz`)
      if (r.ok) return true
    } catch { /* ECONNREFUSED while daemon is booting — keep polling */ }
    await new Promise(res => setTimeout(res, 400))
  }
  return false
}

export const fetchPluginUi = (id: string) =>
  json<PluginUiDefinition>(`/api/plugins/${id}/ui`)

export interface PluginNavEntry {
  pluginId: string
  category: string
  id: string
  label: string
  icon: string
  route: string
  order: number
}

export const fetchPluginNavEntries = () =>
  json<{ entries: PluginNavEntry[] }>('/api/plugins/ui')

// Binaries
// Daemon returns a FLAT BinaryRelease[] (each entry has .app) rather than the
// Record<app, BinaryRelease[]> the frontend used to assume. Group on the client
// so Binaries.vue keeps its existing shape without needing a daemon API change.
export const fetchBinaryCatalog = async (): Promise<Record<string, BinaryRelease[]>> => {
  const flat = await json<BinaryRelease[] | Record<string, BinaryRelease[]>>('/api/binaries/catalog')
  // If the daemon ever starts returning the grouped shape directly, pass it
  // through untouched (arrays have length, objects have keys).
  if (!Array.isArray(flat)) return flat
  const grouped: Record<string, BinaryRelease[]> = {}
  for (const entry of flat) {
    const app = entry.app ?? ''
    if (!app) continue
    if (!grouped[app]) grouped[app] = []
    grouped[app].push(entry)
  }
  return grouped
}

export const fetchInstalledBinaries = async (): Promise<InstalledBinary[]> => {
  // Daemon uses `installPath` + `executable` in its DTO while the frontend
  // type exposes `path`. Normalise at the API boundary so Binaries.vue can
  // keep using InstalledBinary.path without knowing about the naming clash.
  const raw = await json<any[]>('/api/binaries/installed')
  if (!Array.isArray(raw)) return []
  return raw.map(r => ({
    app: r.app,
    version: r.version,
    path: r.path ?? r.installPath ?? r.executable ?? '',
    isDefault: r.isDefault ?? false,
  }))
}

/**
 * Download + extract one binary. Progress arrives separately as
 * `binary:progress` SSE events ({ app, version, downloaded, total });
 * aborting `signal` cancels the download on the daemon side too.
 */
export const installBinary = (app: string, version: string, signal?: AbortSignal) =>
  json<{ ok: boolean; path?: string; message?: string }>('/api/binaries/install', {
    method: 'POST',
    body: JSON.stringify({ app, version }),
    signal,
  })

export interface BinaryProgressEvent {
  app: string
  version: string
  downloaded: number
  /** -1 when the server sent no Content-Length. */
  total: number
}

export interface LatestBinary {
  app: string
  version: string
  os: string
  arch: string
  url: string
}

/**
 * Ask the daemon for the latest release of {app} that's compatible with
 * the current OS+arch. Used by the onboarding wizard so we never hardcode
 * a version that doesn't exist on the user's platform. Returns null when
 * the catalog has no compatible binary (e.g. MySQL on macOS before the
 * catalog gains macOS arm64 builds).
 */
export const fetchLatestBinary = (app: string) =>
  json<LatestBinary>(`/api/binaries/catalog/${encodeURIComponent(app)}/latest`)

/** Asks the daemon to fetch the catalog again; `reached` says whether the server answered. */
export const refreshBinaryCatalog = () =>
  json<{ count: number; lastFetch: string; reached?: boolean }>('/api/binaries/catalog/refresh', { method: 'POST' })

export const uninstallBinary = (app: string, version: string) =>
  json<void>(`/api/binaries/${encodeURIComponent(app)}/${encodeURIComponent(version)}`, { method: 'DELETE' })

export const syncPluginCatalog = (): Promise<{ catalogCount?: number; installedThisCall?: number }> =>
  json('/api/plugins/catalog/sync', { method: 'POST' })

// Service config
export interface ConfigFile {
  name: string
  path: string
  content: string
  /** False when the service never reads the file. */
  usedByService?: boolean
}
export const fetchServiceConfig = (id: string): Promise<{ serviceId: string; files: ConfigFile[] }> =>
  json(`/api/services/${id}/config`)

export interface ConfigValidationResult {
  isValid: boolean
  output: string
}

export const validateServiceConfig = (
  serviceId: string,
  configPath: string,
  content?: string,
): Promise<ConfigValidationResult> =>
  json('/api/config/validate', {
    method: 'POST',
    body: JSON.stringify({ serviceId, configPath, content }),
  })

export interface SaveServiceConfigResult {
  saved: boolean
  applied: boolean
  restarted: boolean
  message: string
}

export const saveServiceConfig = (
  id: string,
  path: string,
  content: string,
): Promise<SaveServiceConfigResult> =>
  json(`/api/services/${id}/config`, {
    method: 'POST',
    body: JSON.stringify({ path, content }),
  })

// ── Node.js per-site process management ──────────────────────────────

export interface NodeSiteStatus {
  domain: string
  state: number // 0=Stopped, 1=Starting, 2=Running, 3=Stopping, 4=Crashed
  pid: number | null
  port: number
  startCommand: string
  cpuPercent: number
  memoryBytes: number
  uptime: string | null
}

export const fetchNodeSites = () =>
  json<NodeSiteStatus[]>('/api/node/sites')

export const startNodeSite = (domain: string) =>
  json<NodeSiteStatus>(`/api/node/sites/${encodeURIComponent(domain)}/start`, { method: 'POST' })

export const stopNodeSite = (domain: string) =>
  json<{ ok: boolean; domain: string }>(`/api/node/sites/${encodeURIComponent(domain)}/stop`, { method: 'POST' })

export const restartNodeSite = (domain: string) =>
  json<NodeSiteStatus>(`/api/node/sites/${encodeURIComponent(domain)}/restart`, { method: 'POST' })

// Composer
export const composerStatus = (domain: string): Promise<ComposerStatus> =>
  json(`/api/sites/${encodeURIComponent(domain)}/composer/status`)

export const composerInstall = (domain: string): Promise<ComposerCommandResult> =>
  json(`/api/sites/${encodeURIComponent(domain)}/composer/install`, { method: 'POST' })

export const composerRequire = (domain: string, pkg: string): Promise<ComposerCommandResult> =>
  json(`/api/sites/${encodeURIComponent(domain)}/composer/require`, {
    method: 'POST',
    body: JSON.stringify({ package: pkg }),
  })

export const composerRemove = (domain: string, pkg: string): Promise<ComposerCommandResult> =>
  json(`/api/sites/${encodeURIComponent(domain)}/composer/remove`, {
    method: 'POST',
    body: JSON.stringify({ package: pkg }),
  })

export interface ComposerOutdatedEntry {
  name: string
  version: string | null
  latest: string | null
  latestStatus: string | null
}

export const composerOutdated = (domain: string): Promise<{ installed: ComposerOutdatedEntry[]; composerAvailable?: boolean }> =>
  json(`/api/sites/${encodeURIComponent(domain)}/composer/outdated`)

export const composerInit = (domain: string, body: Record<string, string>): Promise<{ exitCode: number; stdout: string; stderr: string; composerRoot: string }> =>
  json(`/api/sites/${encodeURIComponent(domain)}/composer/init`, {
    method: 'POST',
    body: JSON.stringify(body),
  })

export const composerDiagnose = (domain: string): Promise<{ warnings: string[]; errors: string[] }> =>
  json(`/api/sites/${encodeURIComponent(domain)}/composer/diagnose`)

// ── Site duplication ──────────────────────────────────────────────────

export const duplicateSite = (
  domain: string,
  newDomain: string,
  copyFiles: 'all' | 'top' | 'empty' = 'all',
): Promise<{ domain: string; documentRoot: string; sourceDomain: string; copyFiles: string; warnings: string[] }> =>
  json(`/api/sites/${encodeURIComponent(domain)}/duplicate`, { method: 'POST', body: JSON.stringify({ newDomain, copyFiles }) })

// ── Hosts file management ─────────────────────────────────────────────

export interface HostEntry {
  enabled: boolean
  ip: string
  hostname: string
  source: 'wdc' | 'custom' | 'external'
  comment?: string | null
  lineNumber: number
}

export interface HostApplyEntry {
  enabled: boolean
  ip: string
  hostname: string
  source: 'wdc' | 'custom' | 'external'
  comment?: string | null
  /** Line the row was read from; null for a row added in the UI. */
  lineNumber?: number | null
}

/** `blank` says the file holds nothing at all, not even the comments Windows ships it with. */
export async function fetchHosts(): Promise<{ entries: HostEntry[]; blank: boolean }> {
  let blank = false
  const entries = await json<HostEntry[]>('/api/hosts', undefined, r => { blank = r.headers.get('X-Hosts-Blank') === 'true' })
  return { entries, blank }
}

/** `baseline` is the list as it was loaded; the daemon answers 409 when the file's WDC block has changed since. */
export const applyHosts = (
  entries: HostApplyEntry[],
  baseline: HostEntry[],
): Promise<{ applied: boolean; entryCount: number; added?: number; notApplied?: number }> =>
  json('/api/hosts/apply', { method: 'POST', body: JSON.stringify({ entries, baseline }) })

export const backupHosts = (): Promise<{ path: string; timestamp: string }> =>
  json('/api/hosts/backup', { method: 'POST' })

export const restoreHosts = (pathOrContent: { path?: string; content?: string }): Promise<{ restored: boolean }> =>
  json('/api/hosts/restore', { method: 'POST', body: JSON.stringify(pathOrContent) })

// One EventSource shared by every subscriber. The daemon speaks HTTP/1.1 and
// Chromium allows six connections per host, so one EventSource per caller
// (the MCP hub alone mounted eleven) left no connection for fetch() and the
// whole UI hung. Handlers are reference-counted per subscription; the
// connection opens with the first subscriber and closes with the last.
type SseHandler = (data: unknown) => void
const sseHandlers = new Map<string, Set<SseHandler>>()
const sseAttached = new Set<string>()
let sseSource: EventSource | null = null
let sseBackoffMs = 1000
let sseReconnectTimer: ReturnType<typeof setTimeout> | null = null
const SSE_MAX_BACKOFF = 15000
const sseReopenedListeners = new Set<() => void>()
let sseDropped = false

/** Calls back when the event stream is open again after a drop; whatever was sent in between is lost. */
export function onEventStreamReopened(listener: () => void): () => void {
  sseReopenedListeners.add(listener)
  return () => { sseReopenedListeners.delete(listener) }
}

function sseUrl(): string {
  // daemonToken() handles the preload-first / query-string fallback order.
  const token = daemonToken()
  return token
    ? `${daemonBaseUrl()}/api/events?token=${encodeURIComponent(token)}`
    : `${daemonBaseUrl()}/api/events`
}

function sseAttach(eventName: string): void {
  if (!sseSource || sseAttached.has(eventName)) return
  sseAttached.add(eventName)
  sseSource.addEventListener(eventName, (e: MessageEvent) => {
    let data: unknown
    try { data = JSON.parse(e.data) } catch { return /* malformed payload */ }
    for (const handler of [...(sseHandlers.get(eventName) ?? [])]) {
      try { handler(data) } catch (err) { console.error(`[sse] ${eventName} handler failed`, err) }
    }
  })
}

function sseClose(): void {
  if (sseSource) {
    try { sseSource.close() } catch { /* ignore */ }
    sseSource = null
  }
  sseAttached.clear()
}

function sseConnect(): void {
  if (sseSource || sseHandlers.size === 0) return
  // No token yet (daemon starting or restarting): an EventSource would only
  // collect a 401. Try again later, same as after a dropped stream.
  if (window.daemonApi && !daemonToken()) {
    sseScheduleReconnect()
    return
  }
  try {
    sseSource = new EventSource(sseUrl())
  } catch {
    sseScheduleReconnect()
    return
  }
  sseSource.addEventListener('open', () => {
    sseBackoffMs = 1000
    if (!sseDropped) return
    sseDropped = false
    for (const listener of [...sseReopenedListeners]) listener()
  })
  for (const eventName of sseHandlers.keys()) sseAttach(eventName)
  sseSource.onerror = () => {
    // EventSource would auto-reconnect with a stale URL; rebuild it so the
    // next attempt picks up a fresh port/token after a daemon restart.
    sseClose()
    sseDropped = true
    sseScheduleReconnect()
  }
}

function sseScheduleReconnect(): void {
  if (sseReconnectTimer !== null || sseHandlers.size === 0) return
  // ±20% jitter so several windows don't reconnect in lockstep.
  const delay = sseBackoffMs * (0.8 + Math.random() * 0.4)
  sseReconnectTimer = setTimeout(() => {
    sseReconnectTimer = null
    sseBackoffMs = Math.min(sseBackoffMs * 2, SSE_MAX_BACKOFF)
    sseConnect()
  }, delay)
}

/**
 * Map-shaped SSE subscription: pass any number of named event handlers.
 * All subscriptions share one EventSource to /api/events.
 *
 * Returns a cleanup function that removes this subscription's handlers.
 */
export function subscribeEventsMap(
  handlers: Record<string, (data: unknown) => void>,
): () => void {
  // Wrap each handler so two subscriptions passing the same function
  // reference stay independent when one of them unsubscribes.
  const registered: Array<[string, SseHandler]> = Object.entries(handlers)
    .map(([eventName, handler]) => [eventName, (data: unknown) => handler(data)])
  for (const [eventName, wrapper] of registered) {
    let set = sseHandlers.get(eventName)
    if (!set) {
      set = new Set()
      sseHandlers.set(eventName, set)
    }
    set.add(wrapper)
    sseAttach(eventName)
  }
  sseConnect()

  let unsubscribed = false
  return () => {
    if (unsubscribed) return
    unsubscribed = true
    for (const [eventName, wrapper] of registered) {
      const set = sseHandlers.get(eventName)
      set?.delete(wrapper)
      if (set && set.size === 0) sseHandlers.delete(eventName)
    }
    if (sseHandlers.size === 0) {
      if (sseReconnectTimer !== null) {
        clearTimeout(sseReconnectTimer)
        sseReconnectTimer = null
      }
      sseBackoffMs = 1000
      sseClose()
    }
  }
}

/**
 * Backwards-compatible handler-list overload of <see cref="subscribeEventsMap"/>.
 * Existing call sites (Sites view, ServiceCard, LogViewer, etc.) continue
 * to use this signature; new plugins (deploy, future) attach via the Map
 * variant. Implementation just builds a handler map and delegates.
 */
export function subscribeEvents(
  onService: (data: ServiceInfo) => void,
  onProgress: (data: ProgressUpdate) => void,
  onMetrics?: (data: MetricsUpdate) => void,
  onLog?: (data: LogEntry) => void,
): () => void {
  const handlers: Record<string, (data: unknown) => void> = {
    service: (d) => onService(d as ServiceInfo),
    progress: (d) => onProgress(d as ProgressUpdate),
  }
  if (onMetrics) handlers.metrics = (d) => onMetrics(d as MetricsUpdate)
  if (onLog) handlers.log = (d) => onLog(d as LogEntry)
  return subscribeEventsMap(handlers)
}
