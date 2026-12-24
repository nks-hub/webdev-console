/**
 * Typed REST client for the NksDeploy plugin endpoints (registered under
 * /api/nks.wdc.deploy/ via the plugin's RegisterEndpoints override). Bearer
 * auth is shared with the rest of the daemon via daemonAuthHeaders().
 *
 * Schemas mirror the SDK DTOs (Plugin.SDK/Deploy/DeployDtos.cs) so any
 * round-trip drift is caught at compile time on the frontend side.
 */
import { daemonBaseUrl, daemonAuthHeaders } from './daemon'

export type DeployPhase =
  | 'Queued'
  | 'PreflightChecks'
  | 'Fetching'
  | 'Building'
  | 'Migrating'
  | 'AboutToSwitch'
  | 'Switched'
  | 'HealthCheck'
  | 'AwaitingSoak'
  | 'Done'
  | 'Failed'
  | 'Cancelled'
  | 'RollingBack'
  | 'RolledBack'

/** One progress event broadcast over SSE under event-type "deploy:event". */
export interface DeployEventDto {
  deployId: string
  phase: DeployPhase
  step: string
  message: string
  timestamp: string
  isTerminal: boolean
  isPastPonr: boolean
}

/** Snapshot of a deploy's current or final state (GET status response). */
export interface DeployResultDto {
  deployId: string
  success: boolean
  errorMessage: string | null
  startedAt: string
  completedAt: string | null
  releaseId: string | null
  commitSha: string | null
  finalPhase: DeployPhase
  /** Phase 6.19a — set when this run is part of a multi-host group. */
  groupId?: string | null
  isPastPonr?: boolean
}

/** History entry returned by GET /sites/{domain}/history. */
export interface DeployHistoryEntryDto {
  deployId: string
  domain: string
  host: string
  branch: string
  finalPhase: DeployPhase
  startedAt: string
  completedAt: string | null
  commitSha: string | null
  releaseId: string | null
  error: string | null
  // Phase 7.5+++ — surface the trigger source ('gui' | 'mcp' | 'cli' | …).
  // Optional because older daemons / older history rows may not include it.
  triggeredBy?: string
  // Derived from finalPhase + error. Many UI components consume `success`
  // directly; the API doesn't include it server-side so consumers either
  // synthesize it (`finalPhase === 'done' && !error`) or fall back to
  // checking `error` directly. Optional so daemons that already populate
  // it server-side keep working.
  success?: boolean
  /** Which operation wrote the row: 'local' is a deploy, 'local-rollback' a rollback, … */
  backendId?: string
}

/** Rows of the history that are not a deploy and left no release folder of their own. */
const NON_RELEASE_BACKENDS = new Set(['local-rollback', 'local-rollback-to', 'manual-snapshot'])

/** True when the entry's release went live once, so the host can be switched back to it. */
export function isRestorableRelease(entry: DeployHistoryEntryDto): boolean {
  return !!entry.releaseId
    && !NON_RELEASE_BACKENDS.has(entry.backendId ?? '')
    && (entry.finalPhase === 'Done' || entry.finalPhase === 'RolledBack')
}

/** Response envelope from POST .../deploy. deployId may be null in the 1s
 *  grace window — caller subscribes to SSE to receive the real id. */
export interface StartDeployResponseDto {
  deployId: string | null
  idempotencyKey: string
  note?: string
}

const PREFIX = '/api/nks.wdc.deploy'

async function request<T>(path: string, init: RequestInit = {}): Promise<T> {
  const headers: Record<string, string> = {
    ...(daemonAuthHeaders() as Record<string, string>),
    ...(init.body ? { 'Content-Type': 'application/json' } : {}),
    ...((init.headers as Record<string, string>) ?? {}),
  }
  const r = await fetch(`${daemonBaseUrl()}${path}`, { ...init, headers })
  if (!r.ok) {
    let detail: unknown = null
    try { detail = await r.json() } catch { /* swallow */ }
    // The daemon explains a refused operation in `detail`; show that sentence, not raw JSON.
    const reason = (detail as { detail?: unknown } | null)?.detail
    if (typeof reason === 'string' && reason) throw new Error(reason)
    throw new Error(`HTTP ${r.status} ${r.statusText} ${detail ? JSON.stringify(detail) : ''}`)
  }
  // 202 may have an empty body for some daemon builds — guard the parse
  const text = await r.text()
  return (text ? JSON.parse(text) : {}) as T
}

export function startDeploy(
  domain: string,
  host: string,
  options?: {
    idempotencyKey?: string
    backendOptions?: Record<string, unknown>
    /** Phase 6.12c — Pre-deploy DB snapshot config (DeploySnapshotOptions). */
    snapshot?: { include: boolean; retentionDays?: number }
    /** Phase 7.5+++ — explicit local-loopback paths override settings. */
    localPaths?: { source: string; target: string }
    /** Git branch to deploy instead of what the host is set to. */
    branch?: string
  },
): Promise<StartDeployResponseDto> {
  // Daemon endpoint is /sites/{domain}/deploy — host travels in the body.
  // The 6.x-era /sites/{domain}/hosts/{host}/deploy URL was removed when
  // the real LocalDeployBackend landed; calling that 404'd silently.
  const body: Record<string, unknown> = {
    host,
    idempotencyKey: options?.idempotencyKey ?? crypto.randomUUID(),
    options: options?.backendOptions ?? {},
  }
  if (options?.snapshot !== undefined) body.snapshot = options.snapshot
  if (options?.branch) body.branch = options.branch
  if (options?.localPaths) body.localPaths = options.localPaths
  return request<StartDeployResponseDto>(
    `${PREFIX}/sites/${encodeURIComponent(domain)}/deploy`,
    { method: 'POST', body: JSON.stringify(body) },
  )
}

export async function getDeployStatus(domain: string, deployId: string): Promise<DeployResultDto> {
  // The built-in backend names the message `error`, the plugin contract `errorMessage`.
  const r = await request<DeployResultDto & { error?: string | null }>(
    `${PREFIX}/sites/${encodeURIComponent(domain)}/deploys/${encodeURIComponent(deployId)}`,
  )
  return { ...r, errorMessage: r.errorMessage ?? r.error ?? null }
}

export async function getDeployHistory(
  domain: string,
  limit = 50,
): Promise<{ domain: string; count: number; entries: DeployHistoryEntryDto[] }> {
  const data = await request<{ domain: string; count: number; entries: DeployHistoryEntryDto[] }>(
    `${PREFIX}/sites/${encodeURIComponent(domain)}/history?limit=${limit}`,
  )
  // Daemon doesn't currently emit `success` in the history payload — many
  // components consume it directly (HostCard, DeployConfirmModal, etc.).
  // Derive once here so every consumer gets the same definition: a deploy
  // is successful when it ran to terminal phase 'Done' without error.
  // Honour an existing `success` if a future daemon ever emits it.
  for (const e of data.entries) {
    if (typeof e.success !== 'boolean') {
      e.success = e.finalPhase === 'Done' && !e.error
    }
  }
  return data
}

export function rollbackDeploy(domain: string, deployId: string): Promise<{ sourceDeployId: string; status: string }> {
  return request(
    `${PREFIX}/sites/${encodeURIComponent(domain)}/deploys/${encodeURIComponent(deployId)}/rollback`,
    { method: 'POST' },
  )
}

/**
 * Phase 7.5+++ — rollback to an arbitrary historical release. Used by the
 * Releases sub-tab "Roll back to this" action when N-1 isn't enough (e.g.
 * the previous release was also broken). Daemon validates that
 * releases/{releaseId} exists before swapping the symlink.
 */
export function rollbackToRelease(
  domain: string,
  host: string,
  releaseId: string,
): Promise<{ status: string; host: string; releaseId: string; swappedTo: string }> {
  return request(
    `${PREFIX}/sites/${encodeURIComponent(domain)}/rollback-to`,
    { method: 'POST', body: JSON.stringify({ host, releaseId }) },
  )
}

export function cancelDeploy(domain: string, deployId: string): Promise<{ deployId: string; status: string }> {
  return request(
    `${PREFIX}/sites/${encodeURIComponent(domain)}/deploys/${encodeURIComponent(deployId)}`,
    { method: 'DELETE' },
  )
}

// ─── Deploy Settings types ────────────────────────────────────────────────────

export interface DeployHostConfig {
  name: string
  sshHost: string
  sshUser: string
  sshPort: number
  remotePath: string
  branch: string
  /** Deploy that branch as committed. Off or undefined deploys the source folder as it is. */
  deployFromBranch?: boolean
  phpBinaryPath?: string
  composerInstall: boolean
  runMigrations: boolean
  soakSeconds: number
  healthCheckUrl?: string
  // Phase 7.5+++ — local-loopback backend paths. When set, the GUI
  // deploy button doesn't have to send `localPaths` in the body — the
  // daemon falls back to these stored values for that host.
  localSourcePath?: string
  localTargetPath?: string
  // Phase 7.5+++ nksdeploy compat — shared dirs/files symlinked from
  // shared/ into each release. Defaults (log/, temp/) apply when empty.
  sharedDirs?: string[]
  sharedFiles?: string[]
  /** Go back to the previous release when the health check fails. On when undefined. */
  autoRollback?: boolean
}

export interface DeployHookConfig {
  event: 'pre_deploy' | 'post_fetch' | 'pre_switch' | 'post_switch' | 'on_failure' | 'on_rollback'
  type: 'shell' | 'http' | 'php'
  command: string
  timeoutSeconds: number
  // Phase 7.5+++ — per-hook on/off toggle. Optional + treated as TRUE
  // when undefined so existing configs stay enabled without migration.
  enabled?: boolean
  // Phase 7.5+++ — free-form name for the hook ("Notify Slack on prod
  // deploy"). Optional; row falls back to the command/URL when empty.
  description?: string
}

export interface DeploySnapshotConfig {
  enabled: boolean
  retentionDays: number
}

export interface DeployNotificationsConfig {
  slackWebhook?: string
  emailRecipients: string[]
  notifyOn: string[]
  /** Mail server; the managed Mailpit when empty. */
  smtpHost?: string
  smtpPort?: number
  mailFrom?: string
}

export interface DeployAdvancedConfig {
  keepReleases: number
  lockTimeoutSeconds: number
  allowConcurrentHosts: boolean
  envVars: Record<string, string>
}

export interface DeploySettings {
  hosts: DeployHostConfig[]
  snapshot: DeploySnapshotConfig
  hooks: DeployHookConfig[]
  notifications: DeployNotificationsConfig
  advanced: DeployAdvancedConfig
}

export interface DeploySnapshotEntry {
  id: string
  createdAt: string
  sizeBytes: number
  path: string
  kind?: 'pre-deploy' | 'manual'
}

/** A new host. Migrations change data, so they are off until the user asks for them. */
export function defaultDeployHost(): DeployHostConfig {
  return {
    name: '',
    sshHost: '',
    sshUser: '',
    sshPort: 22,
    remotePath: '',
    branch: 'main',
    phpBinaryPath: '',
    composerInstall: true,
    runMigrations: false,
    soakSeconds: 30,
    healthCheckUrl: '',
    localSourcePath: '',
    localTargetPath: '',
    sharedDirs: [],
    sharedFiles: [],
    autoRollback: true,
  }
}

export function defaultDeploySettings(): DeploySettings {
  return {
    hosts: [],
    snapshot: { enabled: false, retentionDays: 30 },
    hooks: [],
    notifications: { slackWebhook: undefined, emailRecipients: [], notifyOn: ['success', 'failure'] },
    advanced: {
      keepReleases: 5,
      lockTimeoutSeconds: 600,
      allowConcurrentHosts: true,
      envVars: {},
    },
  }
}

/**
 * GET /api/nks.wdc.deploy/sites/{domain}/settings
 * Returns 404 until Phase 6.3 backend lands — falls back to defaults so the
 * UI is always renderable.
 */
export async function fetchDeploySettings(domain: string): Promise<DeploySettings> {
  try {
    return await request<DeploySettings>(
      `${PREFIX}/sites/${encodeURIComponent(domain)}/settings`,
    )
  } catch (e) {
    // Only "no settings saved yet" means defaults. Any other failure (daemon
    // down, 500) must surface: the panel's Save writes the whole object, so
    // treating a failed load as defaults wiped the saved hosts.
    if (e instanceof Error && /HTTP 404\b/.test(e.message)) return defaultDeploySettings()
    throw e
  }
}

/**
 * PUT /api/nks.wdc.deploy/sites/{domain}/settings
 * Will 404 until Phase 6.3. Caller checks the thrown error and surfaces a
 * "persistence pending" toast — store catches and re-throws with a friendly
 * message.
 */
export async function saveDeploySettings(domain: string, settings: DeploySettings): Promise<void> {
  await request<void>(
    `${PREFIX}/sites/${encodeURIComponent(domain)}/settings`,
    { method: 'PUT', body: JSON.stringify(settings) },
  )
}

/**
 * GET /api/nks.wdc.deploy/sites/{domain}/snapshots
 * Returns an empty list when the endpoint does not exist yet.
 */
export async function fetchDeploySnapshots(domain: string): Promise<DeploySnapshotEntry[]> {
  try {
    // The daemon answers { domain, count, entries }; older builds returned a
    // bare array. Accept both so the list never iterates the wrapper's keys.
    const res = await request<DeploySnapshotEntry[] | { entries?: DeploySnapshotEntry[] }>(
      `${PREFIX}/sites/${encodeURIComponent(domain)}/snapshots`,
    )
    if (Array.isArray(res)) return res
    return Array.isArray(res?.entries) ? res.entries : []
  } catch {
    return []
  }
}

export interface RestoreSnapshotResult {
  // Legacy fields kept for backward compat with older daemons.
  deployId?: string
  domain?: string
  mode?: 'sqlite' | 'mysql' | 'pgsql' | 'files'
  bytesProcessed?: number
  durationMs?: number
  // Phase 7.5+++ — real local-loopback restore response.
  // mode 'files' = an older .zip snapshot became the live release swappedTo.
  // A restore that did not happen is an HTTP error, never a 200.
  restored?: boolean
  sourceDeployId?: string
  backupPath?: string
  backupSizeBytes?: number
  swappedTo?: string | null
  /** MySQL and MariaDB: tables the snapshot does not hold, left in the database. */
  keptTables?: string[]
}

/**
 * Phase 6.6 — on-demand DB snapshot WITHOUT a deploy. Useful before
 * manual schema migrations or ad-hoc DB ops. Creates a synthetic
 * deploy_runs row tagged backend_id=manual-snapshot so the result
 * shows up in the per-site snapshot inventory.
 */
export interface SnapshotNowResult {
  snapshotId: string
  domain: string
  path: string
  sizeBytes: number
  durationMs: number
}

export async function snapshotNow(domain: string): Promise<SnapshotNowResult> {
  return request<SnapshotNowResult>(
    `${PREFIX}/sites/${encodeURIComponent(domain)}/snapshot-now`,
    { method: 'POST' },
  )
}

/**
 * Phase 6.7 — DeployGroup history. Lists multi-host deploy fan-outs for
 * the site, newest first.
 */
export type DeployGroupPhase =
  | 'initializing'
  | 'preflight'
  | 'deploying'
  | 'awaiting_all_soak'
  | 'all_succeeded'
  | 'partial_failure'
  | 'rolling_back_all'
  | 'rolled_back'
  | 'group_failed'

export interface DeployGroupEntry {
  id: string
  domain: string
  hosts: string[]
  hostDeployIds: Record<string, string>
  /**
   * Phase 6.15b — per-host terminal status from deploy_runs.status.
   * Keyed by host name. Empty/missing keys = pre-fan-out or status not
   * recorded. Used for "replay only failed hosts" subset offer.
   */
  hostStatuses?: Record<string, string>
  phase: DeployGroupPhase
  startedAt: string
  completedAt: string | null
  errorMessage: string | null
  triggeredBy: 'gui' | 'mcp' | 'cli'
}

export interface DeployGroupHistoryResponse {
  domain: string
  count: number
  entries: DeployGroupEntry[]
}

export async function fetchDeployGroups(
  domain: string,
  limit = 50,
): Promise<DeployGroupHistoryResponse> {
  try {
    return await request<DeployGroupHistoryResponse>(
      `${PREFIX}/sites/${encodeURIComponent(domain)}/groups?limit=${limit}`,
    )
  } catch {
    return { domain, count: 0, entries: [] }
  }
}

export interface StartGroupResult {
  groupId: string
  idempotencyKey: string
  hostCount: number
}

export interface RollbackGroupResult {
  groupId: string
  status: string
  /** Hosts whose deploy never went live, so there was nothing to undo. */
  skippedHosts?: string[]
  /** One line per host that could not be rolled back. */
  error?: string | null
}

/**
 * Phase 6.13a — operator-driven group cascade rollback. Posts to the
 * plugin's POST /sites/{domain}/groups/{groupId}/rollback endpoint.
 * Like single-host rollback, GUI calls don't need an intent token —
 * the bearer-auth + GUI confirmation modal are sufficient gates.
 */
export async function rollbackDeployGroup(
  domain: string,
  groupId: string,
): Promise<RollbackGroupResult> {
  return request<RollbackGroupResult>(
    `${PREFIX}/sites/${encodeURIComponent(domain)}/groups/${encodeURIComponent(groupId)}/rollback`,
    { method: 'POST', body: '{}' },
  )
}

/**
 * Phase 6.10 — kick off a multi-host atomic deploy group from the GUI.
 * Posts to the plugin's POST /sites/{domain}/groups endpoint. Intent
 * gating is bypassed for GUI-originated requests (the bearer-auth on
 * /api/* + the trusted GUI surface are sufficient — the AI/MCP path
 * is what needs the X-Intent-Token gate).
 */
export async function startDeployGroup(
  domain: string,
  hosts: string[],
  options?: { snapshot?: boolean; branch?: string },
): Promise<StartGroupResult> {
  return request<StartGroupResult>(
    `${PREFIX}/sites/${encodeURIComponent(domain)}/groups`,
    {
      method: 'POST',
      body: JSON.stringify({ hosts, snapshot: options?.snapshot ?? false, branch: options?.branch }),
    },
  )
}

/**
 * Phase 7.5+++ — POST /api/nks.wdc.deploy/test-host-connection.
 * Pure TCP probe (5s timeout) to verify the SSH host is reachable
 * from the daemon's network position. Used by DeploySettingsPanel's
 * host edit dialog so operators get fast feedback before saving a
 * config that turns out to be unroutable. Always returns 200; the
 * `ok` flag in the body indicates success/failure.
 */
export interface TestHostConnectionResult {
  ok: boolean
  latencyMs?: number
  error?: string
  /** Stable enum: "timeout" | "socket_error" | "unexpected" */
  code?: string
}

/**
 * Phase 7.5+++ — fire one configured hook against the daemon's test
 * endpoint without doing a full deploy. Returns the same shape as the
 * `deploy:hook` SSE event so the GUI can show a consistent toast.
 */
export interface TestHookResult {
  ok: boolean
  durationMs: number
  error?: string | null
  workingDir?: string
}

export async function testHook(
  domain: string,
  hook: { type: string; command: string; timeoutSeconds?: number; description?: string },
): Promise<TestHookResult> {
  return request<TestHookResult>(
    `${PREFIX}/sites/${encodeURIComponent(domain)}/hooks/test`,
    { method: 'POST', body: JSON.stringify(hook) },
  )
}

/**
 * Sends one test message through the daemon. Values in the body win over the
 * saved settings, so a channel can be tried before saving.
 */
export interface TestNotificationResult {
  ok: boolean
  durationMs: number
  error?: string | null
}

export async function testNotification(
  domain: string,
  body: {
    channel?: 'slack' | 'email'
    slackWebhook?: string
    emailRecipients?: string[]
    smtpHost?: string
    smtpPort?: number
    mailFrom?: string
  },
): Promise<TestNotificationResult> {
  return request<TestNotificationResult>(
    `${PREFIX}/sites/${encodeURIComponent(domain)}/notifications/test`,
    { method: 'POST', body: JSON.stringify(body) },
  )
}

/** What a deploy of the host would change against its live release. */
export interface DeployChanges {
  /** False when there is nothing to compare; `reason` says why. */
  known: boolean
  reason: 'ok' | 'no_git' | 'branch_not_found' | 'nothing_to_compare' | 'commit_gone'
  branch: string | null
  commits: { sha: string; message: string; author: string }[]
  filesAdded: number
  filesRemoved: number
  filesModified: number
  uncommitted: number
  composerLockChanged: boolean
}

export interface DeployCheck {
  name: string
  state: 'pass' | 'warn' | 'fail' | 'skip'
  /** Key of the sentence in `deploy.preflight.results`. */
  code: string
  count: number
  output: string | null
}

const hostPath = (domain: string, host: string) =>
  `${PREFIX}/sites/${encodeURIComponent(domain)}/hosts/${encodeURIComponent(host)}`

export function fetchDeployChanges(domain: string, host: string): Promise<DeployChanges> {
  return request(`${hostPath(domain, host)}/changes`)
}

export function runDeployChecks(domain: string, host: string): Promise<{ checks: DeployCheck[]; branch: string | null }> {
  return request(`${hostPath(domain, host)}/checks`, { method: 'POST' })
}

/**
 * Phase 7.5+++ — dry-run preview of a deploy. Returns the resolved
 * plan (release id, hooks that would fire, retention impact, etc.)
 * WITHOUT executing anything. No DB write, no SSE, no copy.
 */
export interface DryRunDeployResult {
  dryRun: true
  deployId: null
  wouldRelease: string
  wouldExtractTo: string
  wouldCopyFrom: string | null
  wouldSwapCurrentFrom: string | null
  currentRelease: string | null
  sourceLastModified: string | null
  lastSuccessfulDeployAt: string | null
  sourceUnchangedSinceLastDeploy: boolean | null
  branch: string | null
  commit?: string | null
  /** True when the release is the branch as committed, false when it is a copy of the folder. */
  fromBranch?: boolean
  sharedDirs: string[]
  sharedFiles: string[]
  keepReleases: number
  existingReleaseCount: number
  wouldPruneCount: number
  hooksWillFire: Record<string, number>
  totalHooksEnabled: number
  healthCheckUrl: string | null
  soakSeconds: number
  slackEnabled: boolean
  // Phase 7.5+++ — true when "deploy" kind is in mcp.always_confirm_kinds.
  // GUI preview can hint the banner will fire even if a grant matches.
  alwaysConfirmKind?: boolean
}

export async function dryRunDeploy(
  domain: string,
  host: string,
  options?: { branch?: string; localPaths?: { source: string; target: string } },
): Promise<DryRunDeployResult> {
  const body: Record<string, unknown> = { host, dryRun: true }
  if (options?.branch) body.branch = options.branch
  if (options?.localPaths) body.localPaths = options.localPaths
  return request<DryRunDeployResult>(
    `${PREFIX}/sites/${encodeURIComponent(domain)}/deploy`,
    { method: 'POST', body: JSON.stringify(body) },
  )
}

export async function testHostConnection(
  host: string,
  port: number,
): Promise<TestHostConnectionResult> {
  return request<TestHostConnectionResult>(
    `${PREFIX}/test-host-connection`,
    {
      method: 'POST',
      body: JSON.stringify({ host, port }),
    },
  )
}

/**
 * POST /api/nks.wdc.deploy/sites/{domain}/snapshots/{deployId}/restore.
 * The GUI needs no intent token (only MCP callers do); the user has confirmed
 * by typing the snapshot id, which `confirm: true` tells the daemon.
 */
export async function restoreSnapshot(domain: string, deployId: string): Promise<RestoreSnapshotResult> {
  return request<RestoreSnapshotResult>(
    `${PREFIX}/sites/${encodeURIComponent(domain)}/snapshots/${encodeURIComponent(deployId)}/restore`,
    { method: 'POST', body: JSON.stringify({ confirm: true }) },
  )
}
