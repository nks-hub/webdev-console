import { app, BrowserWindow, Tray, Menu, nativeImage, shell, dialog, protocol, net, ipcMain, clipboard, screen, session } from 'electron'
import { basename, dirname, join, resolve, sep } from 'path'
import { pathToFileURL } from 'node:url'
import { spawn, execFile, ChildProcess } from 'child_process'
import { createHash } from 'crypto'
import { readFileSync, writeFileSync, existsSync, unlinkSync, rmSync, readdirSync, lstatSync, readlinkSync, statSync, copyFileSync, mkdirSync } from 'fs'
import { tmpdir, homedir } from 'os'
import http from 'http'
import { connect as tcpConnect } from 'node:net'
import * as Sentry from '@sentry/electron/main'
import log from 'electron-log/main'
// Static import of electron-updater so vite/rollup bundles the actual
// updater classes (MacUpdater, NsisUpdater, AppImageUpdater, …) into
// dist-electron/main.js. Previously loaded via `await import(...)` on
// demand, which the vite externalize plugin treated as external and
// left unresolved — packaged asar then threw ERR_MODULE_NOT_FOUND on
// every update probe and users never saw an update notification.
// Using a lazy getter (Proxy) keeps the graceful-degradation behaviour:
// the guarded call sites that check whether updater exists still work
// because the import itself is always available now.
import { autoUpdater as electronAutoUpdater } from 'electron-updater'
import {
  configureNotificationIdentity,
  getNotificationPrefs,
  menuText,
  notificationText,
  onLocaleChange,
  setNotificationWindowProvider,
  showOsNotification,
  updateNotificationPrefs,
} from './notifications'
import { defaultWindowState, MIN_WINDOW_HEIGHT, MIN_WINDOW_WIDTH, onConnectedDisplay, type WindowState } from './windowBounds'
import { autostartTaskEnabled, setAutostartTask } from './autostart'
import { runMcpSelftest } from './mcpSelftest'
import type { OsNotifyPayload } from '../src/services/osNotificationShared'

// Wire `console.log`/`console.warn`/`console.error` (and daemon stdout,
// which we currently forward via `console.log('[daemon]', ...)` below)
// into a rotating file under ~/.wdc/logs/electron/main.log — same tree
// as the daemon's own logs so factory reset wipes both in one shot.
// Before this, every `console.log` from main + the relayed `[daemon]`
// output disappeared the moment Electron was launched from Finder /
// tray — Sentry only captures exceptions + warn+ breadcrumbs, not the
// routine stdout that users need to debug "I saw X in the tray and
// then nothing happened". electron-log.initialize() hooks `console.*`
// and also exposes an explicit `log.info/warn/error` API.
log.initialize()
log.transports.file.level = 'info'
log.transports.file.format = '[{y}-{m}-{d} {h}:{i}:{s}.{ms}] [{level}] {text}'
// Route Electron logs into ~/.wdc/logs/electron/ so every log the app
// writes (daemon and main) sits under the same tree. Factory reset
// wipes ~/.wdc/ and logs go with it. Without this electron-log
// defaults to ~/Library/Logs/@nks-hub/webdev-console/ which survives
// factory reset and makes the log location inconsistent with the
// daemon side.
const wdcLogsDir = join(process.env.WDC_DATA_DIR || join(homedir(), '.wdc'), 'logs', 'electron')
try {
  require('fs').mkdirSync(wdcLogsDir, { recursive: true })
  log.transports.file.resolvePathFn = () => join(wdcLogsDir, 'main.log')
} catch { /* fall back to default path */ }
// Rotation + retention:
//   • 5 MB per file; when main.log crosses that, electron-log renames it
//     to main.old.log (keep the previous one) and starts a fresh main.log.
//   • archiveLogFn customised to keep the last 5 rotations instead of
//     the default 1 — gives users ~25 MB of recent history when
//     debugging without blowing up disk on long-running installs.
log.transports.file.maxSize = 5 * 1024 * 1024
log.transports.file.archiveLogFn = (oldLogFile) => {
  try {
    // electron-log v5 passes a LogFile object (v4 passed a string).
    // Normalize to the underlying path string either way.
    const oldLogPath = typeof oldLogFile === 'string' ? oldLogFile : (oldLogFile as { path: string }).path
    const base = oldLogPath.replace(/\.log$/, '')
    const fs = require('fs') as typeof import('fs')
    // Shift existing .old-N.log files up by one and drop the oldest.
    for (let i = 5; i >= 1; i--) {
      const from = i === 1 ? `${base}.old.log` : `${base}.old-${i - 1}.log`
      const to = `${base}.old-${i}.log`
      try { if (fs.existsSync(from)) {
        if (i === 5 && fs.existsSync(to)) fs.unlinkSync(to)   // drop oldest
        fs.renameSync(from, to)
      } } catch { /* ignore — next rotation tidies up */ }
    }
    fs.renameSync(oldLogPath, `${base}.old.log`)
  } catch (err) {
    // Fall back to electron-log's default archiver (single .old.log) so
    // logging itself doesn't crash on rotation failure.
    console.warn('[log-rotate] custom archiver failed:', err)
  }
}
Object.assign(console, log.functions) // forwards console.log/warn/error/info/debug

// Sentry crash reporting — resolution order:
//   1. Runtime env SENTRY_DSN / NKS_WDC_SENTRY_DSN (self-hosters, dev)
//   2. Build-time default from GitHub Secret SENTRY_DSN_FRONTEND baked
//      in via Vite's define config (process.env.SENTRY_DSN_DEFAULT)
// No DSN literal in git. Empty at every layer = SDK not initialised.
const sentryDsn = (
  process.env.SENTRY_DSN
  || process.env.NKS_WDC_SENTRY_DSN
  || process.env.SENTRY_DSN_DEFAULT  // Vite-injected CI secret fallback
  || ''
).trim()
// Backend DSN is passed to the daemon child process so the .NET app
// doesn't need its own env config.
const daemonSentryDsn = (
  process.env.SENTRY_DSN_BACKEND
  || process.env.SENTRY_DSN_BACKEND_DEFAULT
  || ''
).trim()
const sentryEnvironment = (
  process.env.SENTRY_ENVIRONMENT
  || process.env.SENTRY_ENVIRONMENT_DEFAULT
  || (app.isPackaged ? 'production' : 'development')
)
// Crash reports leave the machine only after the user opted in under
// Settings → General → Privacy. The daemon stores that choice in
// <data dir>/data/telemetry-consent.json (TelemetryConsent.cs). Read lazily:
// the portable data dir is only known after the portable block below.
let crashReportConsent: boolean | null = null
function hasCrashReportConsent(): boolean {
  if (crashReportConsent === null) {
    try {
      const file = join(process.env.WDC_DATA_DIR || join(homedir(), '.wdc'), 'data', 'telemetry-consent.json')
      const consent = JSON.parse(readFileSync(file, 'utf-8')) as { enabled?: unknown; crashReports?: unknown }
      crashReportConsent = consent.enabled === true && consent.crashReports === true
    } catch {
      crashReportConsent = false
    }
  }
  return crashReportConsent
}

// Started at most once, before app 'ready' (the SDK registers its IPC
// scheme then), so turning crash reports on applies from the next launch.
let sentryStarted = false
function startSentryIfConsented(): void {
  if (sentryStarted || !sentryDsn || !hasCrashReportConsent()) return
  sentryStarted = true
  Sentry.init({
    dsn: sentryDsn,
    // Release tag populated from CFBundleShortVersionString (macOS) /
    // FileVersion (Windows) — same source as the status bar version.
    release: `nks-wdc-electron@${app.getVersion()}`,
    environment: sentryEnvironment,
    tracesSampleRate: parseFloat(process.env.SENTRY_TRACES_SAMPLE_RATE || '0.1'),
    debug: process.env.SENTRY_DEBUG === '1',
    maxBreadcrumbs: 100,
    // Strip anything identifying. Runtime env can still override per-call
    // via Sentry.setUser if the user explicitly opts in.
    // The console carries the daemon's whole log, with site domains and paths.
    beforeBreadcrumb: (crumb) => (crumb.category === 'console' ? null : crumb),
    beforeSend(event) {
      if (!hasCrashReportConsent()) return null
      if (event.user) event.user = { id: undefined, email: undefined, username: undefined, ip_address: undefined }
      if (event.server_name) event.server_name = ''
      return event
    },
    beforeSendTransaction(event) {
      return hasCrashReportConsent() ? event : null
    },
    // Electron-specific extras: bundle native crash reports (minidump)
    // when the main process is killed by the OS, and preload renderer
    // crash handler via IPC so uncaught renderer errors reach us even
    // when devtools are closed.
    integrations: (defaultIntegrations) => defaultIntegrations,
    // Breadcrumb on every app lifecycle event for triage context.
    initialScope: {
      tags: {
        platform: process.platform,
        arch: process.arch,
        electron: process.versions.electron,
        node: process.versions.node,
      },
    },
  })
  // Breadcrumb on window lifecycle so crashes tell us whether the user
  // had the app focused, backgrounded, or was about to quit.
  app.on('ready', () => Sentry.addBreadcrumb({ category: 'app', message: 'ready', level: 'info' }))
  app.on('before-quit', () => Sentry.addBreadcrumb({ category: 'app', message: 'before-quit', level: 'info' }))
  app.on('window-all-closed', () => Sentry.addBreadcrumb({ category: 'app', message: 'window-all-closed', level: 'info' }))
}

// macOS knows this only once the app is ready, so it is completed at startup below.
let startedAtLogin = process.argv.includes('--hidden')
let win: BrowserWindow | null = null
let tray: Tray | null = null
let daemon: ChildProcess | null = null
let daemonConnected = false
// What the tray last rendered; can lag daemonConnected when /api/services failed.
let trayShowsConnected = false
let lastTraySummary = ''
let probeFailuresInRow = 0
let trayUpdatedAt = 0
let trayHiddenServices = new Set<string>()
let lastGoodTraySnapshot: TraySnapshot | null = null
let lastGoodTrayAt = 0
const TRAY_REFRESH_MS = 15_000
let daemonSpawnedAt = 0
let connectedSinceSpawn = false
let isQuitting = false
// Tray label of the updater: a key of mainMenu.updaterState plus its parameters.
let updaterStatus: { key: string; params: Record<string, string | number> } = { key: 'idle', params: {} }
function setUpdaterStatus(key: string, params: Record<string, string | number> = {}) {
  updaterStatus = { key, params }
}
let updateDownloaded = false
let checkingForUpdates = false

// electron-updater state for Settings → Update, pushed on every change over
// 'updater-status'. The tray keeps its own short `updaterStatus` label.
interface UpdaterState {
  status: 'disabled' | 'idle' | 'checking' | 'downloading' | 'downloaded' | 'up-to-date' | 'error'
  /** Why the updater is off: portable copies and dev runs update by hand. */
  disabledReason: 'portable' | 'dev' | null
  version: string | null
  percent: number | null
  transferred: number | null
  total: number | null
  error: string | null
  /** electron-updater's error code, e.g. ERR_UPDATER_INVALID_SIGNATURE. */
  errorCode: string | null
  /** When the feed last answered; the newest version it knows is `version`. */
  checkedAt: string | null
}
let updaterState: UpdaterState = {
  status: 'idle', disabledReason: null, version: null, percent: null, transferred: null, total: null, error: null, errorCode: null, checkedAt: null,
}
function setUpdaterState(patch: Partial<UpdaterState>) {
  updaterState = { ...updaterState, ...patch }
  if (win && !win.isDestroyed()) win.webContents.send('updater-status', updaterState)
}

// ── Daemon supervision ────────────────────────────────────────────────
// A daemon that crashed used to stay dead until the user restarted the
// whole app, and an adopted (CLI-started) or UAC-elevated daemon had no
// watcher at all because we hold no child-process handle for it.
//  - Crashed child  → respawn with exponential backoff, capped attempts.
//  - Adopted daemon → /healthz poll; after repeated failures, respawn.
//  - Deliberate stops (quit, elevation, update install) set
//    `expectedDaemonExit` so the exit handler doesn't fight them.
let expectedDaemonExit = false
let daemonSpawning = false
let crashRestarts = 0
let crashRestartTimer: NodeJS.Timeout | null = null
let crashStableTimer: NodeJS.Timeout | null = null
let healthMonitor: NodeJS.Timeout | null = null
let healthFailures = 0
let monitorPausedUntil = 0
let autoRestartSuspended = false
const CRASH_RESTART_MAX = 5
const CRASH_RESTART_BASE_MS = 1000
const CRASH_RESTART_CAP_MS = 30_000
// A daemon that stays up this long resets the crash counter.
const CRASH_STABLE_MS = 60_000
const HEALTH_INTERVAL_MS = 5000
const HEALTH_FAILURE_LIMIT = 3
// How long the monitor waits for an elevated daemon (UAC prompt + start)
// before assuming the prompt was declined and starting a normal one.
const ELEVATION_GRACE_MS = 90_000
// Factory wipe deletes ~/.wdc while no daemon runs; keep the monitor off it.
const FACTORY_WIPE_GRACE_MS = 120_000
// Daemon exit code contract (Program.cs): 3 = DB migration failed (fatal,
// respawning would loop), 98 = factory reset, 99 = restart requested.
const EXIT_MIGRATION_FAILED = 3

// Catalog source: the public NKS catalog at https://wdc.nks-hub.cz (baked
// into SettingsStore.CatalogUrl as the built-in default). The Electron
// shell no longer spawns a local catalog-api sidecar — production users
// must never see a 127.0.0.1:8765 dev stub showing up in their Binaries
// page. Developers who genuinely need a local catalog can run
// `services/catalog-api/run.cmd` manually and override via Settings.

function getUpdateFeedOverride(): string | null {
  const raw = process.env.NKS_WDC_UPDATE_FEED_URL?.trim()
  if (!raw) return null
  // Windows builds are not code-signed, so the feed's sha512 is the only
  // integrity check on an update; never take it over plain HTTP except from
  // a loopback test feed (scripts/serve-electron-update-feed.mjs).
  try {
    const u = new URL(raw)
    const loopback = ['localhost', '127.0.0.1', '[::1]'].includes(u.hostname)
    if (u.protocol !== 'https:' && !(u.protocol === 'http:' && loopback)) {
      console.warn(`[updates] ignoring NKS_WDC_UPDATE_FEED_URL ${raw}: HTTPS required`)
      return null
    }
  } catch {
    return null
  }
  return raw.endsWith('/') ? raw : `${raw}/`
}

// Schemes the shell may open for links coming from renderer content. file:
// is excluded on purpose: ShellExecute honours .exe/.lnk/.url associations,
// so file:// or UNC links would launch programs without a prompt.
function isSafeExternalUrl(url: string): boolean {
  // vscode://file/<path> opens a file in VS Code ("Edit hosts file"); other
  // vscode:// routes reach extension URI handlers and stay blocked.
  return /^(https?|mailto):/i.test(url) || /^vscode:\/\/file\//i.test(url)
}

// Portable mode: if portable.txt exists next to the app, redirect both
// Electron's userData AND the C# daemon's ~/.wdc tree to a local subfolder
// so a USB-stick install leaves no trace on the host machine.
// The daemon honors the WDC_DATA_DIR env var via Core/Services/WdcPaths.cs,
// which every service (SiteManager, BackupManager, TelemetryConsent,
// PluginState, PhpExtensionOverrides, BinaryManager, all plugins) consults.
const appInstallDir = app.isPackaged ? dirname(process.execPath) : app.getAppPath()
// The single-file portable .exe unpacks the app into a temporary folder that is
// deleted on exit; its launcher says where the .exe itself lies.
const portableExeDir = app.isPackaged ? process.env.PORTABLE_EXECUTABLE_DIR : undefined
const isPortable = !!portableExeDir
  || existsSync(join(appInstallDir, 'portable.txt'))
  || existsSync(join(process.cwd(), 'portable.txt'))

let portableWdcDir: string | null = null
if (isPortable) {
  // Store all user data next to the app binary instead of %APPDATA%
  const portableDir = join(portableExeDir ?? appInstallDir, 'data')
  app.setPath('userData', portableDir)
  portableWdcDir = join(portableDir, 'wdc')
  process.env.WDC_DATA_DIR = portableWdcDir
  // A portable copy runs next to an installed one with its own data, so its port
  // files need their own name; the daemon, CLI and MCP server inherit this.
  process.env.WDC_INSTANCE = createHash('sha1').update(portableWdcDir.toLowerCase()).digest('hex').slice(0, 8)
  console.log('[portable] mode enabled')
  console.log('[portable]   electron userData:', portableDir)
  console.log('[portable]   daemon WDC_DATA_DIR:', portableWdcDir)
}

startSentryIfConsented()

// OS notification identity (Windows AppUserModelID, app name for macOS /
// libnotify). Runs after the portable block because it pins the userData
// path, and before requestSingleInstanceLock() + the first notification.
configureNotificationIdentity()
setNotificationWindowProvider(() => win)

// Same names as WdcPaths.PortFile / McpPortFile in the daemon.
const instanceSuffix = /^[A-Za-z0-9-]{1,32}$/.test(process.env.WDC_INSTANCE ?? '') ? `-${process.env.WDC_INSTANCE}` : ''
const PORT_FILE = join(tmpdir(), `nks-wdc-daemon${instanceSuffix}.port`)
// No keep-alive for the daemon: the default agent drops idle sockets after 5 s,
// exactly the health-probe interval, so every few probes reused a socket that
// was being closed, failed, and flipped the tray to "Daemon unavailable".
const daemonAgent = new http.Agent({ keepAlive: false })

// See preload.ts: on Unix only a port file we own with no group/other
// permissions is trusted, so another local user cannot pre-create it.
function isTrustedPortFile(path: string): boolean {
  if (process.platform === 'win32' || typeof process.getuid !== 'function') return true
  try {
    const st = statSync(path)
    return st.uid === process.getuid() && (st.mode & 0o077) === 0
  } catch {
    return false
  }
}

function readPortFile(): { port: number; token: string } | null {
  try {
    if (!existsSync(PORT_FILE)) return null
    if (!isTrustedPortFile(PORT_FILE)) {
      console.warn(`[daemon] ignoring ${PORT_FILE}: not owned by this user or readable by others`)
      return null
    }
    const lines = readFileSync(PORT_FILE, 'utf-8').split('\n').filter(Boolean)
    if (lines.length >= 2) return { port: parseInt(lines[0], 10), token: lines[1] }
  } catch {}
  return null
}

function daemonGet<T>(path: string): Promise<T> {
  const info = readPortFile()
  if (!info) return Promise.reject(new Error('No port file'))
  return new Promise((resolve, reject) => {
    const req = http.get(
      `http://localhost:${info.port}${path}`,
      { agent: daemonAgent, headers: info.token ? { Authorization: `Bearer ${info.token}` } : {} },
      (res) => {
        let body = ''
        res.on('data', (chunk: Buffer) => (body += chunk.toString()))
        res.on('end', () => {
          try { resolve(JSON.parse(body) as T) } catch (e) { reject(e) }
        })
      }
    )
    req.on('error', reject)
    req.setTimeout(3000, () => { req.destroy(); reject(new Error('timeout')) })
  })
}

function daemonPost(path: string, timeoutMs = 5000): Promise<void> {
  const info = readPortFile()
  if (!info) return Promise.reject(new Error('No port file'))
  return new Promise((resolve, reject) => {
    const req = http.request(
      `http://localhost:${info.port}${path}`,
      { agent: daemonAgent, method: 'POST', headers: info.token ? { Authorization: `Bearer ${info.token}` } : {} },
      (res) => {
        let body = ''
        res.on('data', (chunk: Buffer) => (body += chunk.toString()))
        res.on('end', () => {
          const status = res.statusCode ?? 0
          if (status >= 200 && status < 300) resolve()
          else reject(new Error(daemonErrorText(body) || `HTTP ${status}`))
        })
      }
    )
    req.on('error', reject)
    req.setTimeout(timeoutMs, () => { req.destroy(); reject(new Error('timeout')) })
    req.end()
  })
}

/** The reason the daemon gives in an error answer ("port 80 is in use"). */
function daemonErrorText(body: string): string {
  try {
    const parsed = JSON.parse(body) as Record<string, unknown>
    return [parsed.detail, parsed.error, parsed.message, parsed.title].find((v): v is string => typeof v === 'string' && v !== '') ?? ''
  } catch { return '' }
}

function findPackagedDaemonExecutable(): string {
  const exeName = process.platform === 'win32'
    ? 'NKS.WebDevConsole.Daemon.exe'
    : 'NKS.WebDevConsole.Daemon'
  const candidates = [
    join(process.resourcesPath, 'daemon', exeName),
    join(appInstallDir, 'daemon', exeName),
    join(__dirname, '../../daemon/bin', exeName),
  ]

  for (const candidate of candidates) {
    if (existsSync(candidate)) return candidate
  }

  return candidates[0]
}

function findDaemonProject(): string {
  // electron-vite dev: __dirname = src/frontend/dist-electron/
  // Go up to repo root and find the daemon project
  const candidates = [
    join(__dirname, '../../daemon/NKS.WebDevConsole.Daemon'),
    join(__dirname, '../../../src/daemon/NKS.WebDevConsole.Daemon'),
    join(__dirname, '../../../../src/daemon/NKS.WebDevConsole.Daemon'),
  ]
  for (const c of candidates) {
    if (existsSync(join(c, 'NKS.WebDevConsole.Daemon.csproj'))) return c
  }
  return candidates[0] // fallback
}

/** True when the port file points at a responding WDC daemon. Unlike
 *  isDaemonAlive this never stops a version-skewed daemon — it's the
 *  cheap probe the supervision loop runs every few seconds. */
async function probeDaemonHealth(): Promise<boolean> {
  const info = readPortFile()
  if (!info) return false
  try {
    const body = await new Promise<string>((resolve, reject) => {
      const req = http.get(`http://localhost:${info.port}/healthz`, { agent: daemonAgent }, (res) => {
        let buf = ''
        res.on('data', (chunk: Buffer) => { buf += chunk.toString() })
        res.on('end', () => resolve(buf))
      })
      req.on('error', reject)
      req.setTimeout(2000, () => { req.destroy(); reject(new Error('timeout')) })
    })
    const parsed = JSON.parse(body) as { service?: string; ok?: boolean }
    return parsed.service === 'nks-wdc-daemon' && parsed.ok === true
  } catch (e) {
    if (daemonConnected) log.info(`[daemon] health probe failed: ${e instanceof Error ? e.message : String(e)}`)
    return false
  }
}

function scheduleCrashRestart(reason: string) {
  if (isQuitting || crashRestartTimer) return
  if (crashRestarts >= CRASH_RESTART_MAX) {
    autoRestartSuspended = true
    log.error(`[daemon] ${reason} — giving up after ${crashRestarts} restart attempts`)
    notifyDaemonDown('daemonGaveUpTitle', 'daemonGaveUpBody')
    void updateTray()
    return
  }
  const delay = Math.min(CRASH_RESTART_BASE_MS * 2 ** crashRestarts, CRASH_RESTART_CAP_MS)
  crashRestarts++
  log.warn(`[daemon] ${reason} — restart ${crashRestarts}/${CRASH_RESTART_MAX} in ${delay} ms`)
  crashRestartTimer = setTimeout(() => {
    crashRestartTimer = null
    void spawnDaemon().then(() => {
      // Tell the operator the supervisor had to step in. Normal urgency: the
      // daemon is back, so this respects "only in background".
      if (daemon || daemonConnected) {
        showOsNotification({
          channel: 'daemon',
          title: notificationText('daemonRestartedTitle'),
          body: notificationText('daemonRestartedBody'),
          urgency: 'normal',
          route: '/dashboard',
          key: 'daemon:restarted',
        })
      }
    }).catch((e) => {
      log.error('[daemon] respawn failed', e)
      scheduleCrashRestart('respawn failed')
    })
  }, delay)
}

/** Manual "Start daemon" from the tray: forget earlier failures. */
function restartDaemonManually() {
  crashRestarts = 0
  autoRestartSuspended = false
  if (crashRestartTimer) { clearTimeout(crashRestartTimer); crashRestartTimer = null }
  void spawnDaemon().catch((e) => {
    log.error('[daemon] manual start failed', e)
    notifyDaemonDown('daemonStartFailedTitle', 'daemonStartFailedBody', {
      error: String(e instanceof Error ? e.message : e),
    })
  })
}

/** Critical daemon-channel toast; honours the operator's notification
 *  preferences (master switch + "daemon" channel) like every other toast. */
function notifyDaemonDown(
  titleKey: Parameters<typeof notificationText>[0],
  bodyKey: Parameters<typeof notificationText>[0],
  params: Record<string, string> = {},
) {
  try {
    showOsNotification({
      channel: 'daemon',
      title: notificationText(titleKey, params),
      body: notificationText(bodyKey, params),
      urgency: 'critical',
      route: '/dashboard',
      key: `daemon:${titleKey}`,
    })
  } catch { /* notifications unavailable — the tray state still shows it */ }
}

function startHealthMonitor() {
  if (healthMonitor) return
  healthMonitor = setInterval(() => { void healthTick() }, HEALTH_INTERVAL_MS)
}

async function healthTick() {
  if (isQuitting || daemonSpawning || crashRestartTimer) return
  const healthy = await probeDaemonHealth()
  if (healthy) {
    // Also covers a daemon the user started again from the CLI after we
    // stopped auto-restarting.
    healthFailures = 0
    probeFailuresInRow = 0
    monitorPausedUntil = 0
    autoRestartSuspended = false
    // The tray is otherwise redrawn only on state changes; one whose last
    // snapshot failed (daemon still busy starting) kept saying "unavailable".
    // Also refresh a healthy tray now and then: the running count changes
    // while services start, and nothing else redraws it.
    if (!daemonConnected || !trayShowsConnected || Date.now() - trayUpdatedAt > TRAY_REFRESH_MS) {
      daemonConnected = true
      void updateTray()
    }
    return
  }
  // One slow /healthz (the daemon re-applies every site after a start and can
  // miss the 2 s budget) flipped the tray to "unavailable" every 15 s. Our own
  // child's death is reported by its exit event anyway.
  if (daemonConnected && ++probeFailuresInRow >= 2) {
    probeFailuresInRow = 0
    lastGoodTraySnapshot = null
    daemonConnected = false
    void updateTray()
  }
  // Our own child reports its exit directly; the restart path below only
  // covers daemons we adopted or launched elevated (no process handle).
  if (daemon || autoRestartSuspended || Date.now() < monitorPausedUntil) return
  if (++healthFailures >= HEALTH_FAILURE_LIMIT) {
    healthFailures = 0
    // A process that still holds its port is hung, not gone. A second daemon
    // would fight it over Apache and MySQL, so respawn only once the port is free.
    const port = readPortFile()?.port
    if (port && await portAcceptsConnections(port)) {
      log.warn(`[daemon] adopted daemon on port ${port} is not answering /healthz but still listens — not starting a second one`)
      return
    }
    scheduleCrashRestart('adopted daemon stopped responding')
  }
}

/** True when something accepts TCP connections on localhost:port (a timeout counts as yes). */
function portAcceptsConnections(port: number): Promise<boolean> {
  return new Promise((resolve) => {
    const socket = tcpConnect({ host: 'localhost', port })
    const done = (open: boolean) => { socket.destroy(); resolve(open) }
    socket.setTimeout(1500, () => done(true))
    socket.once('connect', () => done(true))
    socket.once('error', () => done(false))
  })
}

// The daemon gives its databases 30 s and its plugins another 15 s to stop
// (ShutdownCoordinator). Killing it earlier takes the databases down with it.
const DAEMON_STOP_MS = 50_000
const BUSY_DAEMON_WAIT_MS = 30_000

/** Resolves once `child` has exited, or after `timeoutMs`. */
function waitForChildExit(child: ChildProcess, timeoutMs: number): Promise<boolean> {
  if (child.exitCode !== null || child.signalCode !== null) return Promise.resolve(true)
  return new Promise((resolve) => {
    const onExit = () => { clearTimeout(t); resolve(true) }
    const t = setTimeout(() => { child.off('exit', onExit); resolve(false) }, timeoutMs)
    child.once('exit', onExit)
  })
}

const sleep = (ms: number) => new Promise<void>((done) => setTimeout(done, ms))

/** Waits until nothing listens on the port any more. */
async function waitForPortClosed(port: number, timeoutMs: number): Promise<boolean> {
  const deadline = Date.now() + timeoutMs
  while (await portAcceptsConnections(port)) {
    if (Date.now() >= deadline) return false
    await sleep(500)
  }
  return true
}

/**
 * A daemon rewriting its sites can miss the 2 s /healthz budget. It still owns
 * Apache and MySQL, so give it time before concluding that a new one is needed.
 */
async function isDaemonAlive(): Promise<boolean> {
  const deadline = Date.now() + BUSY_DAEMON_WAIT_MS
  for (;;) {
    const alive = await checkDaemon()
    if (alive !== 'no answer') return alive
    const port = readPortFile()?.port
    if (isQuitting || !port || !await portAcceptsConnections(port)) return false
    if (Date.now() >= deadline) {
      log.warn(`[daemon] port ${port} accepts connections but /healthz did not answer for ${BUSY_DAEMON_WAIT_MS / 1000} s`)
      return false
    }
    await sleep(1000)
  }
}

async function checkDaemon(): Promise<boolean | 'no answer'> {
  const info = readPortFile()
  if (!info) return false
  try {
    // Must match the `service` marker in our /healthz response. Before
    // this check we treated *any* HTTP 200 as "daemon up" — which meant
    // a stale port file pointing at e.g. macOS Control Center's AirPlay
    // receiver (port 5000) made us skip spawning the real daemon, leaving
    // the app with no backend for its entire lifetime. We verify the
    // marker and treat a mismatch as "port file is stale, spawn a new
    // daemon and let it pick a fresh port".
    const body = await new Promise<string>((resolve, reject) => {
      const req = http.get(`http://localhost:${info.port}/healthz`, { agent: daemonAgent }, (res) => {
        let buf = ''
        res.on('data', (chunk: Buffer) => { buf += chunk.toString() })
        res.on('end', () => resolve(buf))
      })
      req.on('error', reject)
      req.setTimeout(2000, () => { req.destroy(); reject(new Error('timeout')) })
    })
    try {
      const parsed = JSON.parse(body) as { service?: string; ok?: boolean; version?: string }
      if (parsed.service !== 'nks-wdc-daemon' || parsed.ok !== true) {
        console.warn('[daemon] /healthz signature mismatch, treating port file as stale:', body.slice(0, 120))
        return false
      }
      // Version skew check — auto-updated frontends used to attach to a
      // leftover older daemon process and show "frontend 0.2.18 + daemon
      // 0.2.2" mismatches in Settings > About. The daemon's binary can't
      // be hot-swapped while it's running, so the only correctness-preserving
      // option is to kill it and spawn the one bundled with this app.
      const appVersion = app.getVersion()
      const daemonVersion = (parsed.version || '').split('+')[0].trim()
      const daemonBaseVersion = daemonVersion.split('-')[0].trim()
      if (daemonBaseVersion && daemonBaseVersion !== appVersion) {
        console.warn(`[daemon] version skew — app=${appVersion} daemon=${daemonVersion} — stopping stale daemon`)
        try {
          await new Promise<void>((resolve) => {
            const req = http.request(
              `http://localhost:${info.port}/api/admin/shutdown`,
              {
                method: 'POST',
                headers: info.token ? { Authorization: `Bearer ${info.token}` } : {},
              },
              (res) => { res.on('data', () => {}); res.on('end', () => resolve()) },
            )
            req.on('error', () => resolve())
            req.setTimeout(2000, () => { req.destroy(); resolve() })
            req.end()
          })
          // It stops its services before it closes the port.
          await waitForPortClosed(info.port, DAEMON_STOP_MS)
        } catch { /* fall through — the spawn loop will pick a new port anyway */ }
        return false
      }
      return true
    } catch {
      console.warn('[daemon] /healthz returned non-JSON, treating port file as stale:', body.slice(0, 120))
      return false
    }
  } catch {
    return 'no answer'
  }
}

async function spawnDaemon() {
  if (daemonSpawning || isQuitting) return
  if (daemon && daemon.exitCode === null && daemon.signalCode === null) return
  daemonSpawning = true
  try {
    await spawnDaemonInner()
  } finally {
    daemonSpawning = false
  }
}

async function spawnDaemonInner() {
  // If a daemon is already running (e.g. started from CLI), reuse it
  if (await isDaemonAlive()) {
    console.log('[daemon] already running (port file exists and responds), reusing')
    daemonConnected = true
    probeFailuresInRow = 0
    healthFailures = 0
    updateTray()
    return
  }

  // A port file left by a daemon that is gone (killed, crashed) still holds its
  // token. The new daemon usually binds the same port, so until it rewrites the
  // file the renderer sends the dead daemon's token and gets 401s.
  try { if (existsSync(PORT_FILE)) unlinkSync(PORT_FILE) } catch { /* the next daemon overwrites it */ }

  const isDev = !app.isPackaged

  // Pass the portable data directory through explicitly so the daemon's
  // WdcPaths helper redirects ~/.wdc/* to the USB-stick-local folder.
  // Catalog URL intentionally NOT forced via env — daemon reads
  // SettingsStore (user pref) first, then env, then defaults to
  // https://wdc.nks-hub.cz (public production catalog). Shipped builds
  // must never auto-point at a local 127.0.0.1 dev catalog.
  const daemonEnv: NodeJS.ProcessEnv = { ...process.env }
  if (portableWdcDir) daemonEnv.WDC_DATA_DIR = portableWdcDir
  // Forward the backend Sentry DSN to the daemon. Runtime SENTRY_DSN from
  // user env always wins; only set the fallback from the Vite-baked CI
  // secret when nothing else is present. Backend gets its own DSN because
  // it's a separate Sentry project from the Electron one (27 vs 28).
  if (!daemonEnv.SENTRY_DSN && daemonSentryDsn && hasCrashReportConsent()) {
    daemonEnv.SENTRY_DSN = daemonSentryDsn
  }
  if (!daemonEnv.SENTRY_ENVIRONMENT) {
    daemonEnv.SENTRY_ENVIRONMENT = sentryEnvironment
  }

  if (isDev) {
    const projectDir = findDaemonProject()
    // Dev mode: pass CiBuild=true so the daemon builds with app.ci.manifest
    // (asInvoker, no requireAdministrator). Without this, `dotnet run`
    // fails on Windows with "Požadovaná operace vyžaduje zvýšená oprávnění"
    // because the prod manifest forces UAC and a non-elevated parent
    // (`npm run dev`) can't satisfy that. Side effect: dev daemon cannot
    // edit hosts/Apache, but UI iteration doesn't need that.
    const dotnetArgs = ['run', '-p:CiBuild=true', '--project', projectDir]
    log.info('[daemon] spawn (dev): dotnet', dotnetArgs.join(' '))
    daemon = spawn('dotnet', dotnetArgs, {
      stdio: 'pipe',
      detached: false,
      env: daemonEnv,
    })
  } else {
    const daemonExe = findPackagedDaemonExecutable()
    if (!existsSync(daemonExe)) {
      throw new Error(`Packaged daemon executable not found: ${daemonExe}`)
    }
    log.info('[daemon] spawn (packaged):', daemonExe)
    daemon = spawn(daemonExe, [], { stdio: 'pipe', detached: false, env: daemonEnv })
  }
  log.info(`[daemon] spawned pid=${daemon.pid}`)
  daemonSpawnedAt = Date.now()
  connectedSinceSpawn = false
  // A restart (exit 99) drew "unavailable" when the old child exited; say "starting" now.
  void updateTray()
  const child = daemon
  expectedDaemonExit = false
  if (crashStableTimer) clearTimeout(crashStableTimer)
  crashStableTimer = setTimeout(() => {
    crashStableTimer = null
    if (daemon === child) crashRestarts = 0
  }, CRASH_STABLE_MS)

  daemon.stdout?.on('data', (d) => {
    try { console.log('[daemon]', d.toString().trim()) } catch {}
  })
  daemon.stderr?.on('data', (d) => {
    try { console.error('[daemon err]', d.toString().trim()) } catch {}
  })
  daemon.on('error', (err) => {
    console.error('[daemon] process error:', err.message)
    // A process that never started reports only this, no 'exit'.
    if (daemon !== child || child.pid !== undefined) return
    daemon = null
    daemonConnected = false
    void updateTray()
    if (!isQuitting) scheduleCrashRestart(`daemon could not be started: ${err.message}`)
  })
  daemon.on('exit', (code, signal) => {
    console.log(`[daemon] exited code=${code} signal=${signal}`)
    // A replacement may already be running (elevation, manual restart);
    // only clear state that still belongs to this child.
    if (daemon !== child) return
    daemonConnected = false
    probeFailuresInRow = 0
    lastGoodTraySnapshot = null
    daemon = null
    if (crashStableTimer) { clearTimeout(crashStableTimer); crashStableTimer = null }
    const deliberate = expectedDaemonExit
    expectedDaemonExit = false
    updateTray()
    if (!isQuitting && !deliberate && code !== 98 && code !== 99) {
      if (code === EXIT_MIGRATION_FAILED) {
        autoRestartSuspended = true
        log.error('[daemon] database migration failed — not restarting')
        notifyDaemonDown('daemonMigrationFailedTitle', 'daemonMigrationFailedBody')
      } else if (code === 0) {
        // Clean exit we didn't ask for (e.g. `wdc daemon stop`): respect it,
        // the tray offers "Start daemon".
        log.info('[daemon] stopped cleanly outside the app — not restarting')
        autoRestartSuspended = true
      } else {
        scheduleCrashRestart(`daemon exited unexpectedly (code=${code} signal=${signal})`)
      }
    }
    // F91.7: exit code 99 = "restart me" contract from the daemon's
    // /api/admin/restart endpoint. Don't respawn while the whole app is
    // quitting — we'd keep the process alive past Electron's own exit.
    if (code === 99 && !isQuitting) {
      console.log('[daemon] restart requested (exit 99) — respawning…')
      // Short delay to let the port file disappear so the new daemon can
      // claim a fresh one cleanly.
      setTimeout(() => { void spawnDaemon() }, 400)
    }
    // Exit 98 = TRUE factory reset. Daemon has stopped all services and
    // wiped the DB before exiting. Electron must now nuke every piece of
    // persistent state — ~/.wdc/, Electron userData (localStorage token,
    // cookies, caches), macOS plist, PHP shim symlinks — before spawning
    // a fresh daemon. The daemon can't do this itself because it can't
    // delete its own running binary + its open SQLite handle. Cross-
    // platform: paths resolved via os.homedir() + app.getPath('userData')
    // so the same codepath works on Win/macOS/Linux.
    if (code === 98 && !isQuitting) {
      console.log('[daemon] FACTORY RESET signal (exit 98) — wiping all state')
      monitorPausedUntil = Date.now() + FACTORY_WIPE_GRACE_MS
      void performFactoryWipe().finally(() => {
        setTimeout(() => { void spawnDaemon() }, 500)
      })
    }
  })

  // Poll until port file appears. A cold start with many plugins and sites
  // takes 15-20 s before Kestrel binds; the health monitor covers anything slower.
  let attempts = 0
  const check = setInterval(() => {
    if (existsSync(PORT_FILE)) {
      daemonConnected = true
      probeFailuresInRow = 0
      updateTray()
      clearInterval(check)
    }
    if (++attempts > 120) clearInterval(check)
  }, 500)
}

async function waitForPortFile(maxWaitMs = 15000): Promise<{ port: number; token: string } | null> {
  const start = Date.now()
  while (Date.now() - start < maxWaitMs) {
    const info = readPortFile()
    if (info && info.token) return info
    await new Promise(r => setTimeout(r, 300))
  }
  return readPortFile()
}

// Window state persistence — per plan Phase 4 "remember size/position".
// Stored as a tiny JSON blob in app.getPath('userData')/window-state.json so
// it travels with the user profile (or with the portable.txt override).
// Defaults are used when the file is missing, corrupted, or off-screen.
function windowStateFile(): string {
  return join(app.getPath('userData'), 'window-state.json')
}

function loadWindowState(): WindowState {
  const defaults = defaultWindowState(screen.getPrimaryDisplay().workArea)
  try {
    const raw = readFileSync(windowStateFile(), 'utf-8')
    const parsed = JSON.parse(raw) as Partial<WindowState>
    if (typeof parsed.width === 'number' && typeof parsed.height === 'number'
      && parsed.width >= 400 && parsed.height >= 300
      && parsed.width <= 10000 && parsed.height <= 10000) {
      return onConnectedDisplay({
        width: parsed.width,
        height: parsed.height,
        x: typeof parsed.x === 'number' ? parsed.x : undefined,
        y: typeof parsed.y === 'number' ? parsed.y : undefined,
        maximized: !!parsed.maximized,
      }, screen.getAllDisplays().map((d) => d.workArea))
    }
  } catch { /* missing or malformed — use defaults */ }
  return defaults
}

function saveWindowState(state: WindowState): void {
  try {
    const dir = app.getPath('userData')
    if (!existsSync(dir)) return
    writeFileSync(windowStateFile(), JSON.stringify(state, null, 2))
  } catch { /* non-fatal — we'd rather lose window state than crash the app */ }
}

function installApplicationMenu() {
  Menu.setApplicationMenu(Menu.buildFromTemplate([
    {
      label: menuText('edit'),
      submenu: [
        { role: 'undo' },
        { role: 'redo' },
        { type: 'separator' },
        { role: 'cut' },
        { role: 'copy' },
        { role: 'paste' },
        { role: 'selectAll' },
      ],
    },
    {
      label: menuText('view'),
      submenu: [
        { role: 'reload' },
        { role: 'forceReload' },
        { role: 'toggleDevTools' },
        { type: 'separator' },
        { role: 'resetZoom' },
        { role: 'zoomIn' },
        { role: 'zoomOut' },
      ],
    },
  ]))
}

async function createWindow() {
  log.info('[window] creating main BrowserWindow')
  const saved = loadWindowState()
  win = new BrowserWindow({
    width: saved.width,
    height: saved.height,
    x: saved.x,
    y: saved.y,
    minWidth: MIN_WINDOW_WIDTH,
    minHeight: MIN_WINDOW_HEIGHT,
    backgroundColor: '#141620',
    show: false,
    webPreferences: {
      preload: join(__dirname, 'preload.js'),
      contextIsolation: true,
      // The preload only uses contextBridge/ipcRenderer; the daemon port
      // file is read here in main ('daemon-connection-info').
      sandbox: true
    }
  })

  // maximize() also shows the window, so it waits until there is a page to show
  // and, after a start at sign-in, until the user opens the window.
  let maximizeOnShow = !!saved.maximized
  win.once('show', () => {
    if (!maximizeOnShow) return
    maximizeOnShow = false
    win?.maximize()
  })

  // Minimize to tray on close instead of quitting. Registered before the wait
  // below: the tray can already show the window while the daemon starts.
  const created = win
  created.on('close', (e) => {
    if (isQuitting) return
    e.preventDefault()
    created.hide()
  })
  created.once('closed', () => { if (win === created) win = null })

  // Wait for daemon port file before loading renderer
  const info = await waitForPortFile()
  if (win !== created) return

  if (process.env.ELECTRON_RENDERER_URL) {
    const params = new URLSearchParams()
    if (info?.port) params.set('port', String(info.port))
    if (info?.token) params.set('token', info.token)
    const qs = params.toString()
    win.loadURL(`${process.env.ELECTRON_RENDERER_URL}${qs ? '?' + qs : ''}`)
  } else {
    // Production: load the bundled renderer via custom app:// protocol
    // so localStorage gets a stable origin instead of an opaque file:// origin.
    const params = new URLSearchParams()
    if (info?.port) params.set('port', String(info.port))
    if (info?.token) params.set('token', info.token)
    const qs = params.toString()
    win.loadURL(`app://nks-wdc/index.html${qs ? '?' + qs : ''}`)
  }

  // Remove default menu bar (File/Edit/View/Window/Help)
  win.setMenuBarVisibility(false)
  win.setAutoHideMenuBar(true)

  // Even with the menu bar hidden the application Menu still owns
  // the keyboard accelerators (Ctrl+C/V/X/A, Ctrl+Z/Y, etc.). Without
  // this template these shortcuts are inert in inputs because we
  // never call Menu.setApplicationMenu, so Electron falls back to "no
  // menu" which silently disables the roles. Incident 2026-05-07:
  // user reported copy/paste and right-click did nothing in WDC.
  installApplicationMenu()

  // Right-click context menu — Electron does NOT ship one by default.
  // We render a minimal Copy/Cut/Paste/Select-All menu so users can
  // operate inputs and copy text from anywhere in the app. Items are
  // enabled/disabled based on the focused element's editFlags so the
  // menu only offers actions that make sense at the click target.
  win.webContents.on('context-menu', (_evt, params) => {
    const hasSelection = Boolean(params.selectionText && params.selectionText.length > 0)
    const isEditable = params.isEditable === true
    const template: Electron.MenuItemConstructorOptions[] = []
    if (params.linkURL) {
      if (isSafeExternalUrl(params.linkURL)) {
        template.push({
          label: menuText('openLink'),
          click: () => { void shell.openExternal(params.linkURL) },
        })
      }
      template.push({
        label: menuText('copyLink'),
        click: () => { clipboard.writeText(params.linkURL) },
      })
      template.push({ type: 'separator' })
    }
    template.push({ role: 'cut', enabled: isEditable && hasSelection })
    template.push({ role: 'copy', enabled: hasSelection || isEditable })
    template.push({ role: 'paste', enabled: isEditable })
    template.push({ type: 'separator' })
    template.push({ role: 'selectAll' })
    Menu.buildFromTemplate(template).popup({ window: win ?? undefined })
  })

  // Hard-deny `window.open` and target=_blank links — the renderer never
  // legitimately opens new BrowserWindows. Anything that asks goes through
  // the explicit electronAPI.openExternal IPC (allowlisted to https/mailto)
  // instead. Without this an XSS in the renderer could spawn a child window
  // pointing at an attacker URL with the same preload bridge attached.
  // Never open a second Electron window. Links the renderer opens with
  // window.open (site URLs, Mailpit, Cloudflare dashboard, update downloads)
  // go to the system browser when their scheme is safe; everything else is
  // dropped. Previously every window.open was silently denied.
  win.webContents.setWindowOpenHandler(({ url }) => {
    if (isSafeExternalUrl(url)) void shell.openExternal(url)
    return { action: 'deny' }
  })

  // Lock the renderer to its own origin. The legitimate URL is either
  // app://nks-wdc/index.html (packaged) or the dev server (ELECTRON_RENDERER_URL).
  // Any will-navigate event to anything else — http(s) redirects from a
  // fetched page, javascript: links, file://, attacker domains via XSS — is
  // cancelled. The renderer keeps using router.push for in-app navigation
  // (no will-navigate fires for hash/HTML5 history changes).
  const allowedOrigins = new Set<string>(['app://nks-wdc'])
  if (process.env.ELECTRON_RENDERER_URL) {
    try { allowedOrigins.add(new URL(process.env.ELECTRON_RENDERER_URL).origin) } catch { /* ignore */ }
  }
  win.webContents.on('will-navigate', (evt, url) => {
    try {
      const target = new URL(url)
      if (!allowedOrigins.has(target.origin)) {
        console.warn('[security] blocked will-navigate to', target.origin)
        evt.preventDefault()
      }
    } catch {
      evt.preventDefault()
    }
  })

  // Launched by the login item: start in the tray, like after closing.
  win.once('ready-to-show', () => {
    if (startedAtLogin) return
    if (maximizeOnShow) win?.maximize()
    win?.show()
  })

  // Persist window state on resize/move/close so next launch restores the
  // exact same footprint. Debounced via a trailing timer so we don't thrash
  // the disk while the user is actively dragging / resizing.
  let saveTimer: NodeJS.Timeout | null = null
  const schedulePersist = () => {
    if (saveTimer) clearTimeout(saveTimer)
    saveTimer = setTimeout(() => {
      if (!win || win.isDestroyed()) return
      // getBounds() of a maximized window is the whole screen.
      const bounds = win.getNormalBounds()
      saveWindowState({
        width: bounds.width,
        height: bounds.height,
        x: bounds.x,
        y: bounds.y,
        maximized: win.isMaximized() || maximizeOnShow,
      })
    }, 500)
  }
  win.on('resize', schedulePersist)
  win.on('move', schedulePersist)
  win.on('maximize', schedulePersist)
  win.on('unmaximize', schedulePersist)
}

type TrayIconColor = 'green' | 'red' | 'yellow' | 'gray'
type TrayServiceAction = 'start' | 'stop' | 'restart'

interface RawTrayService {
  id: string
  name?: string
  displayName?: string
  status?: string
  state?: number
  pid?: number | null
  uptime?: string | number | null
}

interface TrayService {
  id: string
  label: string
  state: number
  stateLabel: string
  running: boolean
  transitioning: boolean
  failed: boolean
  disabled: boolean
  pid?: number | null
  uptime?: string | number | null
}

interface TraySnapshot {
  connected: boolean
  services: TrayService[]
  running: number
  failed: number
  transitioning: number
  stopped: number
  disabled: number
}

const TRAY_CORE_SERVICES = ['apache', 'php', 'mysql', 'postgresql'] as const
const TRAY_SERVICE_ORDER = ['apache', 'php', 'mysql', 'postgresql', 'redis', 'mailpit', 'cloudflare', 'nginx']

function serviceOrder(id: string): number {
  const index = TRAY_SERVICE_ORDER.indexOf(id)
  return index === -1 ? 100 : index
}

const SERVICE_STATE_KEYS = ['stopped', 'starting', 'running', 'stopping', 'crashed', 'disabled']

function serviceStateLabel(state: number, fallback?: string): string {
  const key = SERVICE_STATE_KEYS[state]
  if (key) return menuText(`state.${key}`)
  return fallback ? fallback.replace(/^\w/, c => c.toUpperCase()) : menuText('state.unknown')
}

function serviceState(raw: RawTrayService): number {
  if (typeof raw.state === 'number') return raw.state
  switch ((raw.status || '').toLowerCase()) {
    case 'starting': return 1
    case 'running': return 2
    case 'stopping': return 3
    case 'crashed':
    case 'error': return 4
    case 'disabled': return 5
    default: return 0
  }
}

function normalizeTrayService(raw: RawTrayService): TrayService {
  const state = serviceState(raw)
  return {
    id: raw.id,
    label: raw.displayName || raw.name || raw.id,
    state,
    stateLabel: serviceStateLabel(state, raw.status),
    running: state === 2,
    transitioning: state === 1 || state === 3,
    failed: state === 4,
    disabled: state === 5,
    pid: raw.pid,
    uptime: raw.uptime,
  }
}

async function loadTraySnapshot(): Promise<TraySnapshot> {
  if (!daemonConnected) {
    return { connected: false, services: [], running: 0, failed: 0, transitioning: 0, stopped: 0, disabled: 0 }
  }

  try {
    // Count only services of enabled plugins, like the Services page and the
    // status bar do ("7 of 7"), not the 11 the daemon knows about.
    // A failed or odd /api/plugins answer keeps the last known set, so the
    // total does not jump between "3 of 11" and "3 of 7".
    const plugins = await daemonGet<unknown>('/api/plugins').catch(() => null)
    if (Array.isArray(plugins)) {
      trayHiddenServices = new Set((plugins as Array<{ serviceId?: string | null; enabled?: boolean }>)
        .filter(p => p.serviceId && p.enabled === false).map(p => p.serviceId as string))
    }
    const services = (await daemonGet<RawTrayService[]>('/api/services'))
      .filter(s => !trayHiddenServices.has(s.id))
      .map(normalizeTrayService)
      .sort((a, b) => serviceOrder(a.id) - serviceOrder(b.id) || a.label.localeCompare(b.label))

    lastGoodTraySnapshot = {
      connected: true,
      services,
      running: services.filter(s => s.running).length,
      failed: services.filter(s => s.failed).length,
      transitioning: services.filter(s => s.transitioning).length,
      stopped: services.filter(s => s.state === 0).length,
      disabled: services.filter(s => s.disabled).length,
    }
    lastGoodTrayAt = Date.now()
    return lastGoodTraySnapshot
  } catch (error) {
    log.warn('[tray] unable to load service snapshot:', error instanceof Error ? error.message : String(error))
    // The health probe says the daemon is up; a slow /api/services (busy
    // re-applying sites) must not grey the tray out. Keep the last good view.
    // Only briefly, though: a daemon whose service list keeps failing must show it.
    if (lastGoodTraySnapshot && Date.now() - lastGoodTrayAt < 60_000) return lastGoodTraySnapshot
    return { connected: false, services: [], running: 0, failed: 0, transitioning: 0, stopped: 0, disabled: 0 }
  }
}

function trayIconColor(snapshot: TraySnapshot): TrayIconColor {
  if (!snapshot.connected) return 'gray'
  if (snapshot.failed > 0) return 'red'
  if (snapshot.running > 0 || snapshot.transitioning > 0) return 'green'
  return 'yellow'
}

function showMainWindow(route?: string) {
  if (isQuitting) return
  if (!win || win.isDestroyed()) {
    startedAtLogin = false
    void createWindow()
    return
  }
  if (win.isMinimized()) win.restore()
  win.show()
  win.focus()
  if (route) {
    const hash = route.startsWith('#') ? route : `#${route.startsWith('/') ? route : `/${route}`}`
    void win.webContents.executeJavaScript(`window.location.hash = ${JSON.stringify(hash)}`, true)
      .catch(error => log.warn('[tray] navigation failed:', error instanceof Error ? error.message : String(error)))
  }
}

async function runTrayServiceAction(serviceId: string, action: TrayServiceAction) {
  try {
    // A database can take a while to shut down or start; the daemon answers when it is done.
    await daemonPost(`/api/services/${serviceId}/${action}`, 120_000)
  } catch (error) {
    const message = error instanceof Error ? error.message : String(error)
    log.warn(`[tray] service ${serviceId} ${action} failed: ${message}`)
    void dialog.showMessageBox({
      type: 'error',
      title: menuText('actionFailedTitle'),
      message: `${serviceId}: ${message}`,
    })
  } finally {
    void updateTray()
  }
}

async function runTrayServiceBatch(serviceIds: string[], action: TrayServiceAction) {
  for (const serviceId of serviceIds) {
    await runTrayServiceAction(serviceId, action)
  }
}

function serviceActionItems(service: TrayService): Electron.MenuItemConstructorOptions[] {
  const canStart = !service.running && !service.transitioning && !service.disabled
  const canStop = service.running && !service.transitioning
  const canRestart = service.running && !service.transitioning
  return [
    {
      label: menuText('start'),
      enabled: canStart,
      click: () => { void runTrayServiceAction(service.id, 'start') },
    },
    {
      label: menuText('stop'),
      enabled: canStop,
      click: () => { void runTrayServiceAction(service.id, 'stop') },
    },
    {
      label: menuText('restart'),
      enabled: canRestart,
      click: () => { void runTrayServiceAction(service.id, 'restart') },
    },
  ]
}

function buildServiceMenuItems(snapshot: TraySnapshot): Electron.MenuItemConstructorOptions[] {
  if (!snapshot.connected) return [{ label: menuText('daemonOffline'), enabled: false }]
  if (snapshot.services.length === 0) return [{ label: menuText('noServices'), enabled: false }]

  const coreIds = new Set<string>(TRAY_CORE_SERVICES)
  const coreServices = snapshot.services.filter(service => coreIds.has(service.id))
  const runningCoreIds = coreServices.filter(service => service.running).map(service => service.id)
  const stoppedCoreIds = coreServices.filter(service => !service.running && !service.transitioning && !service.disabled).map(service => service.id)

  const items: Electron.MenuItemConstructorOptions[] = [
    {
      label: menuText('coreStack', { running: coreServices.filter(s => s.running).length, total: coreServices.length }),
      enabled: coreServices.length > 0,
      submenu: [
        {
          label: menuText('startCore'),
          enabled: stoppedCoreIds.length > 0,
          click: () => { void runTrayServiceBatch(stoppedCoreIds, 'start') },
        },
        {
          label: menuText('restartCore'),
          enabled: runningCoreIds.length > 0,
          click: () => { void runTrayServiceBatch(runningCoreIds, 'restart') },
        },
        {
          label: menuText('stopCore'),
          enabled: runningCoreIds.length > 0,
          click: () => { void runTrayServiceBatch(runningCoreIds, 'stop') },
        },
      ],
    },
    { type: 'separator' },
  ]

  for (const service of snapshot.services) {
    items.push({
      label: `${service.label} - ${service.stateLabel}`,
      submenu: serviceActionItems(service),
    })
  }

  return items
}

function copyTrayStatus(snapshot: TraySnapshot) {
  const lines = [
    menuText(snapshot.connected ? 'headerConnected' : 'headerOffline'),
    menuText('statusCopyServices', {
      running: snapshot.running, total: snapshot.services.length, failed: snapshot.failed, transitioning: snapshot.transitioning,
    }),
    '',
    ...snapshot.services.map(service => {
      const pid = service.pid ? ` pid=${service.pid}` : ''
      const uptime = service.uptime ? ` uptime=${service.uptime}` : ''
      return `${service.id}: ${service.stateLabel}${pid}${uptime}`
    }),
  ]
  clipboard.writeText(lines.join('\n').trim())
}

function buildDiagnosticsMenuItems(snapshot: TraySnapshot): Electron.MenuItemConstructorOptions[] {
  return [
    {
      label: menuText('refresh'),
      click: () => { void updateTray() },
    },
    {
      label: menuText('copyStatus'),
      enabled: snapshot.connected,
      click: () => copyTrayStatus(snapshot),
    },
    {
      label: menuText('openLogs'),
      click: async () => {
        const result = await shell.openPath(join(process.env.WDC_DATA_DIR || join(homedir(), '.wdc'), 'logs'))
        if (result) log.warn('[tray] open logs failed:', result)
      },
    },
  ]
}

function buildUpdaterMenuItems(): Electron.MenuItemConstructorOptions[] {
  if (!app.isPackaged || isPortable) {
    return [{ label: menuText('updatesDisabled'), enabled: false }]
  }

  return [
    {
      label: checkingForUpdates
        ? menuText('checkingForUpdates')
        : menuText('updaterStatus', { status: menuText(`updaterState.${updaterStatus.key}`, updaterStatus.params) }),
      enabled: false,
    },
    {
      label: updateDownloaded ? menuText('installUpdate') : menuText('checkUpdates'),
      enabled: !checkingForUpdates,
      click: async () => {
        if (updateDownloaded) {
          try {
            await installUpdateAndRestart()
          } catch (error) {
            const message = error instanceof Error ? error.message : String(error)
            void dialog.showMessageBox({
              type: 'error',
              title: menuText('updateFailedTitle'),
              message: menuText('updateFailedBody', { error: message }),
            })
          }
          return
        }

        void checkForAppUpdates(true)
      },
    },
  ]
}

async function updateTray() {
  // Guard against calls during teardown. Previously factory-reset +
  // webContents.reloadIgnoringCache() sequence could schedule an async
  // updateTray (after /api/services await) that resolved after the
  // Tray had already been destroyed → "TypeError: Object has been
  // destroyed" on `tray.setImage(...)`. isDestroyed() is false for a
  // freshly-created tray that isn't yet showing; we only short-circuit
  // when the native object is genuinely gone.
  if (!tray || tray.isDestroyed()) return

  const activeTray = tray
  // Stamp first: a snapshot slower than the 5 s tick must not start a second one.
  trayUpdatedAt = Date.now()
  const snapshot = await loadTraySnapshot()
  if (!activeTray || activeTray.isDestroyed()) return
  activeTray.setImage(createTrayIcon(trayIconColor(snapshot)))
  trayShowsConnected = snapshot.connected
  trayUpdatedAt = Date.now()

  const trayMenuLabel = menuText(snapshot.connected ? 'headerConnected' : 'headerOffline')
  if (snapshot.connected) connectedSinceSpawn = true
  // "Starting" only until the first successful snapshot of this child, and at
  // most 90 s: a hung child would otherwise claim to be starting forever.
  const starting = daemonSpawning || (daemon !== null && daemon.exitCode === null
    && !connectedSinceSpawn && Date.now() - daemonSpawnedAt < 90_000)
  const summary = snapshot.connected
    ? menuText(snapshot.services.length === 1 ? 'servicesRunningOne' : 'servicesRunningMany',
      { running: snapshot.running, total: snapshot.services.length })
    : menuText(starting ? 'daemonStarting' : 'daemonUnavailable')
  activeTray.setToolTip(menuText('tooltip', { summary }))
  if (summary !== lastTraySummary) {
    lastTraySummary = summary
    log.info(`[tray] ${summary}`)
  }

  const canStartDaemon = !snapshot.connected && !daemon && !daemonSpawning
  const trayMenu = Menu.buildFromTemplate([
    { label: trayMenuLabel, enabled: false },
    { label: summary, enabled: false },
    ...(canStartDaemon
      ? [{ label: menuText('startDaemon'), click: () => restartDaemonManually() }] as Electron.MenuItemConstructorOptions[]
      : []),
    { type: 'separator' },
    {
      label: menuText('openDashboard'),
      click: () => showMainWindow('/dashboard'),
    },
    {
      label: menuText('openSites'),
      click: () => showMainWindow('/sites'),
    },
    {
      label: menuText('openDatabases'),
      click: () => showMainWindow('/databases'),
    },
    {
      label: menuText('openSettings'),
      click: () => showMainWindow('/settings'),
    },
    {
      label: menuText(win?.isVisible() ? 'hideWindow' : 'showWindow'),
      click: () => {
        if (win?.isVisible()) {
          win.hide()
        } else {
          showMainWindow()
        }
        void updateTray()
      },
    },
    { type: 'separator' },
    {
      label: menuText('services'),
      submenu: buildServiceMenuItems(snapshot),
    },
    {
      label: menuText('diagnostics'),
      submenu: buildDiagnosticsMenuItems(snapshot),
    },
    { type: 'separator' },
    {
      label: menuText('updates'),
      submenu: buildUpdaterMenuItems(),
    },
    { type: 'separator' },
    {
      label: menuText('quit'),
      click: async () => {
        isQuitting = true
        await shutdownDaemon()
        app.quit()
      },
    },
  ])
  activeTray.setContextMenu(trayMenu)
  return
}

// Tray icon now uses pre-rendered NKS logo + state-color corner
// dot (green/red/yellow/gray). The old procedural colored-circle fallback
// is kept as an in-process failsafe if the asset files can't be located
// (e.g. custom build layouts).
function createTrayIcon(color: 'green' | 'red' | 'yellow' | 'gray'): Electron.NativeImage {
  // Resolve icon path — dev runs from src/frontend/electron, packaged
  // app places build/ under resources/. We try both so the same binary
  // works in both modes.
  const candidates = [
    join(__dirname, '..', 'build', `icon-tray-${color}.png`),
    join(__dirname, '..', '..', 'build', `icon-tray-${color}.png`),
    join(process.resourcesPath || '', 'build', `icon-tray-${color}.png`),
  ]
  for (const p of candidates) {
    try {
      const img = nativeImage.createFromPath(p)
      if (!img.isEmpty()) return img
    } catch { /* try next */ }
  }
  // Procedural fallback — original behavior, used when asset files
  // aren't found on disk (e.g. headless test harness).
  const size = 16
  const buf = Buffer.alloc(size * size * 4)
  const colors: Record<string, [number, number, number]> = {
    green:  [0x22, 0xc5, 0x5e],
    red:    [0xef, 0x44, 0x44],
    yellow: [0xf5, 0x9e, 0x0b],
    gray:   [0x64, 0x74, 0x8b],
  }
  const [r, g, b] = colors[color]
  const cx = size / 2, cy = size / 2, radius = 6
  for (let y = 0; y < size; y++) {
    for (let x = 0; x < size; x++) {
      const dist = Math.sqrt((x - cx) ** 2 + (y - cy) ** 2)
      const i = (y * size + x) * 4
      if (dist <= radius) {
        buf[i] = r; buf[i + 1] = g; buf[i + 2] = b; buf[i + 3] = 0xff
      }
    }
  }
  return nativeImage.createFromBuffer(buf, { width: size, height: size })
}

function createTray() {
  const icon = createTrayIcon(daemonConnected ? 'green' : 'gray')
  tray = new Tray(icon)
  log.info('[tray] created (daemonConnected=' + daemonConnected + ')')
  updateTray()
  tray.on('click', () => {
    if (win?.isVisible()) {
      log.info('[tray] click → hide window')
      win.hide()
    } else {
      log.info('[tray] click → show window')
      showMainWindow()
    }
    updateTray()
  })
}

async function checkForAppUpdates(showNoUpdateDialog = false) {
  if (!app.isPackaged || isPortable || checkingForUpdates) return

  checkingForUpdates = true
  setUpdaterStatus('checking')
  updateTray()

  try {
    const autoUpdater = electronAutoUpdater
    const result = await autoUpdater.checkForUpdates()
    if (!result?.isUpdateAvailable) {
      setUpdaterStatus('none')
      if (showNoUpdateDialog) {
        await dialog.showMessageBox({
          type: 'info',
          title: notificationText('noUpdateTitle'),
          message: notificationText('noUpdateBody'),
        })
      }
    }
  } catch (error) {
    setUpdaterStatus('checkFailed')
    const message = error instanceof Error ? error.message : String(error)
    console.error('[updater] check failed:', message)
    if (!updateDownloaded) setUpdaterState({ status: 'error', error: message, errorCode: (error as { code?: string } | null)?.code ?? null })
    if (showNoUpdateDialog) {
      await dialog.showMessageBox({
        type: 'error',
        title: notificationText('updateCheckFailedTitle'),
        message,
      })
    }
  } finally {
    checkingForUpdates = false
    updateTray()
  }
}

/** Stop the daemon before handing over to the installer. Setting
 *  isQuitting first made before-quit skip shutdownDaemon, so the old
 *  daemon kept its binary locked and the update failed or left a
 *  version-skewed daemon running. */
async function installUpdateAndRestart() {
  isQuitting = true
  await shutdownDaemon()
  // quitAndInstall() reports most failures through the 'error' event and returns
  // normally, and some not at all. When the app is still here after that, the
  // installer did not take over: keep the app usable instead of leaving it
  // quitting with no daemon.
  let settled = false
  const recover = (reason: unknown) => {
    if (settled) return
    settled = true
    clearTimeout(timer)
    electronAutoUpdater.removeListener('error', recover)
    log.error('[updater] the update was not installed', reason)
    process.env[INSTALL_ON_QUIT_ENV] = '1'
    if (process.platform === 'linux') app.requestSingleInstanceLock()
    isQuitting = false
    restartDaemonManually()
    dialog.showErrorBox(notificationText('updateInstallFailedTitle'), notificationText('updateInstallFailedBody'))
  }
  // Squirrel.Mac unpacks the update before it quits the app.
  const timer = setTimeout(() => recover('timed out'), process.platform === 'darwin' ? 120_000 : 20_000)
  electronAutoUpdater.on('error', recover)
  delete process.env[INSTALL_ON_QUIT_ENV]
  // The new AppImage starts before this process ends and would find the lock taken.
  if (process.platform === 'linux') app.releaseSingleInstanceLock()
  try {
    // Silent: the assisted NSIS installer otherwise walks the user through the
    // whole wizard again (install mode, directory, finish) on every update.
    // No force-run on Windows: build/installer.nsh restarts the app itself, because
    // the template's restart cannot start an app that requires elevation.
    electronAutoUpdater.quitAndInstall(true, process.platform !== 'win32')
  } catch (e) {
    recover(e)
  }
}

// Tells build/installer.nsh that the update runs because the user quit the app,
// so it must not open the app again. The installer inherits the environment.
const INSTALL_ON_QUIT_ENV = 'WDC_UPDATE_ON_QUIT'

const UPDATE_CHECK_INTERVAL_MS = 4 * 60 * 60 * 1000

async function setupAutoUpdater() {
  if (!app.isPackaged || isPortable) {
    setUpdaterStatus('disabled')
    setUpdaterState({ status: 'disabled', disabledReason: isPortable ? 'portable' : 'dev' })
    updateTray()
    return
  }

  try {
    const autoUpdater = electronAutoUpdater
    const feedOverride = getUpdateFeedOverride()
    if (feedOverride) {
      autoUpdater.setFeedURL({ provider: 'generic', url: feedOverride })
      console.log('[updater] using generic feed override:', feedOverride)
    }
    autoUpdater.autoDownload = true
    autoUpdater.autoInstallOnAppQuit = true
    process.env[INSTALL_ON_QUIT_ENV] = '1'

    autoUpdater.on('checking-for-update', () => {
      checkingForUpdates = true
      setUpdaterStatus('checking')
      // A finished download stays ready to install across later checks.
      if (!updateDownloaded) setUpdaterState({ status: 'checking', error: null })
      updateTray()
    })
    autoUpdater.on('update-available', (info) => {
      // The updater replaces the finished download with this one; if that fails,
      // nothing is left to install.
      updateDownloaded = false
      setUpdaterStatus('downloadingVersion', { version: info.version })
      setUpdaterState({ status: 'downloading', version: info.version, percent: 0, transferred: null, total: null, error: null, checkedAt: new Date().toISOString() })
      updateTray()
      console.log('[updater] Update available:', info.version)
      // Same key as the renderer's GitHub-release check, so whichever
      // notices the version first fires and the other one is a duplicate.
      showOsNotification({
        channel: 'updates',
        title: notificationText('updateAvailableTitle'),
        body: notificationText('updateAvailableBody', { version: info.version }),
        urgency: 'low',
        route: '/settings?tab=update',
        key: `update:${info.version.replace(/^v/, '')}`,
        once: true,
      })
    })
    autoUpdater.on('update-not-available', (info) => {
      checkingForUpdates = false
      setUpdaterStatus('upToDate')
      if (!updateDownloaded) setUpdaterState({ status: 'up-to-date', version: info.version, error: null, checkedAt: new Date().toISOString() })
      updateTray()
      console.log('[updater] No update available')
    })
    autoUpdater.on('download-progress', (progress) => {
      setUpdaterStatus('downloadingPercent', { percent: Math.round(progress.percent) })
      setUpdaterState({
        status: 'downloading',
        percent: Math.round(progress.percent),
        transferred: progress.transferred,
        total: progress.total,
      })
      updateTray()
    })
    autoUpdater.on('update-downloaded', async (info) => {
      checkingForUpdates = false
      updateDownloaded = true
      setUpdaterStatus('ready', { version: info.version })
      setUpdaterState({ status: 'downloaded', version: info.version, percent: 100, error: null })
      updateTray()
      console.log('[updater] Update downloaded:', info.version)

      const result = await dialog.showMessageBox({
        type: 'info',
        title: notificationText('updateReadyTitle'),
        message: notificationText('updateReadyBody', { version: info.version }),
        detail: notificationText('updateReadyDetail'),
        buttons: [notificationText('updateRestartButton'), notificationText('updateLaterButton')],
        defaultId: 0,
        cancelId: 1,
      })

      if (result.response === 0) {
        await installUpdateAndRestart()
      }
    })
    autoUpdater.on('error', (error) => {
      checkingForUpdates = false
      setUpdaterStatus('error')
      // Shown in Settings → Update; before, a broken latest.yml or a missing
      // installer only reached the log and updates failed silently.
      if (!updateDownloaded) setUpdaterState({ status: 'error', error: error?.message ?? String(error), errorCode: (error as { code?: string } | null)?.code ?? null })
      updateTray()
      console.error('[updater] error:', error?.message ?? error)
    })

    void checkForAppUpdates(false)
    // The app stays in the tray for days, and the first check may run offline.
    // A finished download would only be announced again.
    setInterval(() => { if (!updateDownloaded && !isQuitting) void checkForAppUpdates(false) }, UPDATE_CHECK_INTERVAL_MS)
  } catch (error) {
    setUpdaterStatus('unavailable')
    setUpdaterState({ status: 'error', error: error instanceof Error ? error.message : String(error) })
    updateTray()
    console.warn('[updater] electron-updater unavailable:', error)
  }
}

// The user started the app again while it was still stopping its services.
let openAgainAfterQuit = false

function relaunchApp() {
  // An AppImage and the portable .exe run from an unpacked copy that is gone after
  // the exit, so the file itself has to be started.
  const packedFile = process.env.APPIMAGE || process.env.PORTABLE_EXECUTABLE_FILE
  app.relaunch(app.isPackaged && packedFile ? { execPath: packedFile, args: process.argv.slice(1) } : undefined)
}

// macOS: a click on the Dock icon while the window sits in the tray.
app.on('activate', () => showMainWindow())

app.on('before-quit', async (event) => {
  if (!isQuitting) {
    // First quit trigger — pause the default quit so we can gracefully
    // stop the daemon process first, then re-emit quit. Without this,
    // macOS Cmd+Q from the menu bar would leave an orphan .NET process
    // that'd still hold ports + files; next launch would attach to it
    // and inherit its state instead of starting clean.
    isQuitting = true
    openAgainAfterQuit = false
    event.preventDefault()
    // Stopping the databases can take a while; the window is no use meanwhile.
    for (const w of BrowserWindow.getAllWindows()) w.hide()
    await shutdownDaemon()
    if (openAgainAfterQuit) relaunchApp()
    app.quit()
  }
})

/**
 * Stop the daemon regardless of whether we spawned it or adopted an
 * existing one via isDaemonAlive.
 *
 *  - HTTP shutdown reaches adopted daemons too (we only have `daemon` as
 *    a child_process handle when WE spawned it; for reused daemons it's
 *    null and `daemon?.kill()` would no-op).
 *  - The child_process.kill() afterwards catches cases where the HTTP
 *    call returned fast but the process is still finishing its own exit
 *    sequence — belt and suspenders.
 *
 * User requirement: "when quit from tray, kill backend". Before this the
 * tray-Quit only called `daemon?.kill()` which did nothing on an adopted
 * daemon, leaving a .NET process running after the user explicitly quit.
 */
/**
 * True factory reset — wipe every piece of WDC state the user accumulated.
 * Runs between a daemon exit(98) and the next spawnDaemon(). Cross-platform:
 * the same function resolves the right paths on Win/macOS/Linux via
 * os.homedir() + app.getPath('userData'). What we nuke, and why:
 *
 * 1. **~/.wdc/** (daemon data root — same path on all three OSes unless the
 *    user set WDC_DATA_DIR) — state.db, sites/, ssl/, logs/, generated/,
 *    plugins/, cloudflare/. Without this the daemon re-reads site TOMLs on
 *    next boot and "factory reset did nothing". binaries/ and backups/ stay,
 *    as the confirmation promises.
 *
 * 2. **Electron userData** (`app.getPath('userData')`) — Local Storage
 *    levelDB where authStore stashes `nks-wdc-sso-token` (user reported
 *    "stayed logged in" after reset). Also Cookies, Cache, Preferences,
 *    Session Storage, window-state.json. Crashpad dir is preserved so
 *    diagnostics survive the wipe.
 *
 * 3. **macOS plist** `~/Library/Preferences/com.nks-hub.webdev-console.plist`
 *    — Sparkle auto-update state, SUUpdateGroupIdentifier, window frames.
 *    Windows / Linux don't have an equivalent outside Electron userData
 *    which #2 already handles.
 *
 * 4. **PHP CLI shim symlinks** in `~/.local/bin/php<MM>` (macOS+Linux) —
 *    we created these; they point into the app bundle and would dangle
 *    after uninstall. Only delete ones whose `realpath` lands inside our
 *    managed shim dir so we don't clobber user-owned `php85` symlinks.
 *
 * 5. **Temp port file** — `$TMPDIR/nks-wdc-daemon.port` so the next spawn
 *    doesn't briefly reuse stale port + auth.
 *
 * We deliberately DO NOT touch:
 *   • mkcert's root CA (~/Library/Application Support/mkcert, etc.) — it's
 *     shared with other dev tools and re-installing it requires admin.
 *   • Windows/macOS Keychain entries — we don't write any from the daemon.
 *     (catalog SSO token is only in Electron userData, #2.)
 */
async function performFactoryWipe() {
  function safeRm(path: string, label: string) {
    try {
      if (existsSync(path)) {
        rmSync(path, { recursive: true, force: true })
        console.log(`[factory-reset] wiped ${label}: ${path}`)
      }
    } catch (err) {
      console.warn(`[factory-reset] could not wipe ${label}:`, err)
    }
  }

  // 1. Daemon data root — WDC_DATA_DIR takes precedence (portable mode),
  //    else default ~/.wdc which works the same on Win/macOS/Linux.
  //    Entry by entry, so one locked file does not keep the rest.
  function wipeContents(dir: string, keep: string[], label: string) {
    let names: string[] = []
    try { names = readdirSync(dir) } catch { return }
    for (const name of names) {
      if (!keep.includes(name.toLowerCase())) safeRm(join(dir, name), `${label}/${name}`)
    }
  }
  const wdcRoot = process.env.WDC_DATA_DIR || join(homedir(), '.wdc')
  wipeContents(wdcRoot, ['binaries', 'backups'], 'daemon data root')

  // 2. Electron userData. Sign-in and page settings go through Chromium first: it holds those
  //    files open, and on Windows an open file cannot be deleted.
  await session.defaultSession.clearStorageData().catch((err) => console.warn('[factory-reset] page storage:', err))
  await session.defaultSession.clearCache().catch(() => undefined)
  //    Then wipe the dir so the `@nks-hub/` parent
  //    wrapper also goes (user complained "v application support je stale
  //    @nks-hub"). We nuke the parent one level up, which gets @nks-hub/
  //    AND any sibling WDC-related trees Electron might have created.
  //    Crashpad sat under userData/ before — Electron auto-recreates it
  //    on next launch, so preserving it across a factory reset isn't
  //    worth keeping a partial artifact lying around.
  try {
    const userData = app.getPath('userData')           // .../Application Support/@nks-hub/webdev-console
    // A portable copy has the daemon data root inside userData.
    wipeContents(userData, portableWdcDir ? [basename(portableWdcDir)] : [], 'Electron userData')
    if (!portableWdcDir) safeRm(userData, 'Electron userData')
    // Also nuke the @nks-hub parent wrapper if it's now empty so the user
    // doesn't see a stray `@nks-hub/` folder in Application Support. We
    // resolve the parent dynamically — on macOS it's the @org wrapper;
    // on Win/Linux the userData path convention has no such wrapper so
    // the unlink becomes a harmless no-op.
    const parent = join(userData, '..')
    try {
      if (existsSync(parent) && readdirSync(parent).length === 0) {
        safeRm(parent, 'Electron userData parent (@nks-hub)')
      }
    } catch { /* harmless */ }
  } catch (err) {
    console.warn('[factory-reset] userData wipe failed:', err)
  }

  // 3. Platform-specific prefs & caches.
  if (process.platform === 'darwin') {
    const bundleId = 'com.nks-hub.webdev-console'
    const lib = join(homedir(), 'Library')
    safeRm(join(lib, 'Preferences', `${bundleId}.plist`),                 'macOS plist (Preferences)')
    safeRm(join(lib, 'Caches', bundleId),                                 'macOS Caches')
    safeRm(join(lib, 'WebKit', bundleId),                                 'macOS WebKit data')
    safeRm(join(lib, 'Saved Application State', `${bundleId}.savedState`),'macOS Saved Application State')
    safeRm(join(lib, 'HTTPStorages', `${bundleId}.binarycookies`),        'macOS HTTPStorages cookies')
    // ByHost per-machine plists (UUID-prefixed) — enumerate + delete any
    // that match our bundle id.
    try {
      const byHost = join(lib, 'Preferences', 'ByHost')
      if (existsSync(byHost)) {
        for (const name of readdirSync(byHost)) {
          if (name.startsWith(bundleId)) {
            safeRm(join(byHost, name), `macOS ByHost/${name}`)
          }
        }
      }
    } catch { /* harmless */ }
    // Defaults domain (in case something slipped past the plist delete
    // — `defaults delete` clears the in-memory registered copy too).
    try {
      const { spawnSync } = require('child_process') as typeof import('child_process')
      spawnSync('defaults', ['delete', bundleId], { stdio: 'ignore' })
      console.log(`[factory-reset] defaults domain ${bundleId} cleared`)
    } catch { /* harmless */ }
  } else if (process.platform === 'linux') {
    // Linux Electron userData is under ~/.config/@nks-hub/webdev-console,
    // already covered by step 2. Additionally clean the cache dir Electron
    // writes at ~/.cache/@nks-hub/webdev-console/.
    const xdgCache = process.env.XDG_CACHE_HOME || join(homedir(), '.cache')
    safeRm(join(xdgCache, '@nks-hub', 'webdev-console'), 'Linux XDG cache')
    safeRm(join(xdgCache, '@nks-hub'),                   'Linux XDG cache parent')
  }
  // Windows: Electron's userData already covers %APPDATA%\@nks-hub\webdev-console.
  // %LOCALAPPDATA% also has a copy for cache/GPU data — wipe that too.
  else if (process.platform === 'win32') {
    const local = process.env.LOCALAPPDATA
    if (local) {
      safeRm(join(local, '@nks-hub', 'webdev-console'), 'Windows LocalAppData')
      safeRm(join(local, '@nks-hub'),                   'Windows LocalAppData parent')
    }
  }

  // 4. PHP CLI shim symlinks from our managed shim dir (~/.local/bin on Unix).
  if (process.platform !== 'win32') {
    const localBin = join(homedir(), '.local', 'bin')
    if (existsSync(localBin)) {
      for (const name of readdirSync(localBin)) {
        if (!/^php\d+$/.test(name)) continue
        const linkPath = join(localBin, name)
        try {
          const st = lstatSync(linkPath)
          if (!st.isSymbolicLink()) continue
          const target = readlinkSync(linkPath)
          // Only remove symlinks we made — target must reference our app
          // bundle or the dev-build daemon/bin path. Don't clobber an
          // unrelated user-owned phpXX alias.
          if (target.includes('NKS WebDev Console') || target.includes('NKS.WebDevConsole') || target.includes('/.wdc/')) {
            unlinkSync(linkPath)
            console.log(`[factory-reset] removed shim symlink: ${linkPath}`)
          }
        } catch { /* not readable — skip */ }
      }
    }
  }

  // 5. Temp port file.
  try { if (existsSync(PORT_FILE)) unlinkSync(PORT_FILE) } catch { /* harmless */ }

  // Tell the renderer its session is done — blank it so the user sees a
  // fresh boot, not lingering Pinia state pointing at the dead daemon.
  try {
    const w = BrowserWindow.getAllWindows()[0]
    if (w) w.webContents.reloadIgnoringCache()
  } catch { /* window may have already closed */ }
}

async function shutdownDaemon() {
  expectedDaemonExit = true
  if (crashRestartTimer) { clearTimeout(crashRestartTimer); crashRestartTimer = null }
  const child = daemon
  const port = readPortFile()?.port
  const deadline = Date.now() + DAEMON_STOP_MS
  let asked = false
  // A daemon that is still starting has no port file yet; ask as soon as it does.
  const ask = async () => {
    if (!asked) asked = await daemonPost('/api/admin/shutdown').then(() => true, () => false)
  }
  await ask()
  if (child) {
    while (!await waitForChildExit(child, 500) && Date.now() < deadline) await ask()
    if (child.exitCode === null && child.signalCode === null) {
      log.warn('[daemon] graceful shutdown timed out — killing')
      try { child.kill() } catch { /* already dead */ }
      await waitForChildExit(child, 2000)
    }
  } else if (port && asked) {
    // Adopted/elevated daemon: it closes its port once the services are stopped.
    await waitForPortClosed(port, DAEMON_STOP_MS)
  }
  daemon = null
  daemonConnected = false
  // Best-effort port file cleanup so the next app launch sees a clean
  // slate instead of having to wait for its own isDaemonAlive probe.
  try {
    if (existsSync(PORT_FILE)) unlinkSync(PORT_FILE)
  } catch { /* harmless */ }
}

// Enable Chrome DevTools Protocol in dev mode so tooling/tests can read renderer console
protocol.registerSchemesAsPrivileged([
  { scheme: 'app', privileges: { standard: true, secure: true, supportFetchAPI: true, stream: true } }
])

// F83 SSO — register `wdc://` as the deep-link scheme used by catalog-api
// to hand a session token back to the desktop app after the OIDC
// redirect dance completes. `setAsDefaultProtocolClient` is idempotent
// on Windows (just writes registry on first call) and a no-op on Linux
// when the app is not yet installed via the desktop file. We also claim
// single-instance so a second `wdc://...` launch forwards the URL to
// the already-running window instead of opening a ghost process.
const gotSingleInstance = app.requestSingleInstanceLock()
if (!gotSingleInstance) {
  // app.quit() is asynchronous — emits before-quit and waits for the
  // app lifecycle, which leaves time for app.whenReady() handlers below
  // to fire (spawning a redundant daemon, creating a duplicate window,
  // and clobbering the original daemon's port file). app.exit(0) bails
  // out synchronously so the second-instance event in the original
  // process is the only thing the OS-level wdc:// launch triggers.
  app.exit(0)
} else {
  if (process.defaultApp) {
    // F91.5: dev-mode Electron is invoked as `electron.exe <app-path> …`,
    // where <app-path> is frequently `.` (relative to the spawning CWD).
    // When Windows' protocol handler later launches electron.exe from
    // system32, that relative `.` resolves to `C:\Windows\system32` and
    // we crash with "Cannot find module 'C:\Windows\system32'". Passing
    // path.resolve() freezes an absolute path into the registry entry so
    // the handler launch always finds our main.js regardless of CWD.
    if (process.argv.length >= 2) {
      const appPath = resolve(process.argv[1])
      app.setAsDefaultProtocolClient('wdc', process.execPath, [appPath])
    }
  } else {
    if (process.env.APPIMAGE) registerAppImage(process.env.APPIMAGE)
    app.setAsDefaultProtocolClient('wdc')
  }
}

/**
 * An AppImage installs no desktop entry, and Linux hands wdc:// links only to an
 * application that has one. Electron registers the entry named in CHROME_DESKTOP.
 */
function registerAppImage(file: string) {
  try {
    const dir = join(process.env.XDG_DATA_HOME || join(homedir(), '.local', 'share'), 'applications')
    const name = 'nks-webdev-console-appimage.desktop'
    const exec = file.replace(/["`$\\]/g, '\\$&').replace(/\\/g, '\\\\').replace(/%/g, '%%')
    const entry = `[Desktop Entry]\nType=Application\nName=NKS WebDev Console\nExec="${exec}" %u\nTerminal=false\nNoDisplay=true\nMimeType=x-scheme-handler/wdc;\n`
    mkdirSync(dir, { recursive: true })
    if (!existsSync(join(dir, name)) || readFileSync(join(dir, name), 'utf-8') !== entry) writeFileSync(join(dir, name), entry)
    process.env.CHROME_DESKTOP = name
  } catch (err) {
    log.warn('[sso] could not register the wdc:// links', err)
  }
}

/** Extracts a `wdc://auth-callback?token=...` URL from command-line args
 * (Windows second-instance) or a macOS 'open-url' event payload, and
 * forwards it to the renderer as a structured IPC event. Empty/unknown
 * inputs are ignored — we never trust the payload beyond shape. */
function forwardSsoCallback(rawUrl: string) {
  // F91.14: trace what the OS handed us — but NEVER log the URL search
  // string or rawUrl (token sits in plaintext in `?token=...`). Earlier
  // versions logged `rawUrl` and `u.search` directly into
  // ~/.wdc/logs/electron/main.log; on a multi-user box or a shipped log
  // bundle that token leaks for the JWT's full TTL. Log only structural
  // metadata (protocol/host/path/length) so support can still triage
  // "callback was malformed" vs "token missing" without exposing creds.
  console.log('[sso] forwardSsoCallback received deep-link (length=%d)', rawUrl.length)
  try {
    const u = new URL(rawUrl)
    console.log('[sso] parsed: protocol=%s hostname=%s pathname=%s hasQuery=%s',
      u.protocol, u.hostname, u.pathname, u.search.length > 0)
    if (u.protocol !== 'wdc:') {
      console.warn('[sso] protocol mismatch — ignoring')
      return
    }
    // STRICT match on BOTH hostname AND a normalized empty/root path.
    // Earlier `host !== X || path !== Y` (de-Morganed: `host !== X && path !== Y`)
    // was an OR-guard — `wdc://attacker//auth-callback?token=...` parses to
    // hostname='attacker' (FAIL first) and pathname='//auth-callback' (PASS
    // second), so the OR pulled it through. Demonstrated exploit forwarded
    // an attacker-chosen JWT to the renderer (session-fixation: victim's
    // localStorage gets attacker's token, victim's config-sync uploads land
    // on attacker's catalog account).
    const normalizedHost = u.hostname.toLowerCase()
    const normalizedPath = u.pathname === '' ? '/' : u.pathname
    if (normalizedHost !== 'auth-callback' || normalizedPath !== '/') {
      console.warn('[sso] host/path mismatch — ignoring (host=%s path=%s)',
        normalizedHost, normalizedPath)
      return
    }
    const token = u.searchParams.get('token') ?? ''
    const error = u.searchParams.get('error') ?? ''
    console.log('[sso] extracted token.length=%d error=%s hasWindow=%s',
      token.length, error || '—', Boolean(win))
    if (!win) {
      console.warn('[sso] no main window yet — dropping payload')
      return
    }
    win.webContents.send('sso-callback', { token, error })
    if (win.isMinimized()) win.restore()
    win.focus()
  } catch (e) {
    console.warn('[sso] URL parse failed:', e instanceof Error ? e.message : String(e))
  }
}

app.on('second-instance', (_evt, argv) => {
  // Don't log argv directly — on Windows the OS appends the full
  // `wdc://auth-callback?token=...` URL as an argv element, which means
  // the bare token would land in main.log. Log only argv length + flag
  // whether a wdc:// element was present.
  const deepLink = argv.find(a => a.startsWith('wdc://'))
  console.log('[sso] second-instance argv (len=%d, wdc=%s)', argv.length, Boolean(deepLink))
  if (isQuitting) {
    openAgainAfterQuit = true
    return
  }
  if (deepLink) forwardSsoCallback(deepLink)
  // A second launch while the window sits in the tray (after closing it,
  // or after a login-item start) should bring it back.
  showMainWindow()
})

// macOS delivers custom-scheme launches via 'open-url'; Windows/Linux
// use process argv and second-instance. Both feed the same forwarder.
app.on('open-url', (evt, url) => {
  evt.preventDefault()
  forwardSsoCallback(url)
})

if (!app.isPackaged) {
  app.commandLine.appendSwitch('remote-debugging-port', '9222')
}

// F79 + F72 IPC surface — exposed to the renderer via preload's
// contextBridge 'electronAPI'. Registered BEFORE whenReady runs handlers
// so any renderer call that lands while the window is still mounting
// doesn't miss the handler. Keep the list minimal; each handler is a
// capability the renderer is explicitly trusted to use.
ipcMain.handle('open-external', async (_evt, url: string) => {
  if (typeof url !== 'string') return false
  // Allowlist scheme to safe ones only. `file:` is explicitly EXCLUDED
  // here even though shell.openExternal accepts it: on Windows
  // shell.openExternal('file:///C:/Windows/System32/calc.exe') hands the
  // path to ShellExecute which honours .exe/.lnk/.url/.bat/.scr/.msi
  // associations and launches the binary with no prompt. UNC paths like
  // file://attacker.tld/share/payload.lnk also work. A renderer XSS that
  // reaches this IPC channel would otherwise have one-call RCE.
  // For "open in folder" use the dedicated revealInFolder handler.
  if (!isSafeExternalUrl(url)) return false
  await shell.openExternal(url)
  return true
})

ipcMain.handle('show-open-dialog', async (_evt, options: Electron.OpenDialogOptions | undefined) => {
  const safeOptions: Electron.OpenDialogOptions = {
    properties: options?.properties ?? ['openDirectory'],
    title: options?.title,
    defaultPath: options?.defaultPath,
    buttonLabel: options?.buttonLabel,
  }
  const result = await dialog.showOpenDialog(safeOptions)
  return { canceled: result.canceled, filePaths: result.filePaths }
})

// Reveal a file or directory in the user's native file manager (Explorer
// / Finder / Nautilus). Renderer calls this to open the "Show in folder"
// action from the sites list. Previously the renderer checked for
// `electronAPI.revealInFolder` which was never exposed, so the else
// branch `window.open('file://…')` always ran — which silently fails in
// packaged Electron because of the sandboxed renderer's file: policy.
ipcMain.handle('reveal-in-folder', async (_evt, targetPath: string) => {
  if (typeof targetPath !== 'string' || targetPath.length === 0) return false
  try {
    shell.showItemInFolder(targetPath)
    return true
  } catch {
    return false
  }
})

// Hard-reload the renderer from the main process. `window.location.reload()`
// called inside the renderer under the `app://` scheme was leaving Pinia
// stores intact — users clicked Factory Reset, daemon wiped the DB, toast
// flashed, but the UI kept the stale sites/settings/etc. webContents
// reload bypasses the cached module state and gives the component tree
// a fresh boot, which is what the user expects from a "reset + restart"
// action.
// Renderer → main log bridge. The renderer has its own electron-log
// instance writing to ~/.wdc/logs/electron/renderer.log, but for
// "user emailed screenshot of a Vue error" flows we want every
// frontend-side log line in the SAME main.log timeline too. Renderer
// posts `{ level, args }` via this channel; we fan it into the main
// logger at the matching level. Dropped messages fail-closed (return
// false) so the renderer doesn't block on unresponsive main.
// Cap on the serialized payload size — renderer XSS could otherwise dump
// the entire localStorage (including the daemon JWT) into main.log via a
// single rendererLog() call. 4 KiB is enough for a normal stack trace +
// a few breadcrumb objects but cuts off attacker dumps long before any
// useful credential material lands on disk.
const RENDERER_LOG_MAX_BYTES = 4096
// Substrings whose presence in a log argument signals likely credential
// material. Matched against each argument's JSON-stringified form; if a
// match hits we drop that argument entirely and replace with a redaction
// marker so the surrounding context still lands in the log.
const RENDERER_LOG_REDACT_PATTERNS = [
  /authorization\s*[:=]/i,
  /\btoken\s*[=:]/i,
  /bearer\s+[A-Za-z0-9._\-+/=]{16,}/i,
  /\bjwt\b/i,
  /password\s*[:=]/i,
]

function safeRendererLogArg(arg: unknown): unknown {
  let serialized: string
  try {
    // undefined, functions and symbols have no JSON form.
    serialized = typeof arg === 'string' ? arg : JSON.stringify(arg) ?? String(arg)
  } catch {
    return '[unserializable]'
  }
  for (const pat of RENDERER_LOG_REDACT_PATTERNS) {
    if (pat.test(serialized)) return '[redacted: contained credential-like pattern]'
  }
  if (serialized.length > RENDERER_LOG_MAX_BYTES) {
    return `${serialized.slice(0, RENDERER_LOG_MAX_BYTES)}…[truncated ${serialized.length - RENDERER_LOG_MAX_BYTES}B]`
  }
  return arg
}

ipcMain.handle('renderer-log', (_evt, payload: { level?: string; args?: unknown[] }) => {
  try {
    const level = (payload?.level ?? 'info').toLowerCase()
    const rawArgs = Array.isArray(payload?.args) ? payload.args : []
    const args = rawArgs.map(safeRendererLogArg)
    const fn = (log as unknown as Record<string, (...a: unknown[]) => void>)[level] ?? log.info
    fn('[renderer]', ...args)
    return true
  } catch {
    return false
  }
})

// Cross-platform OS notifications. The renderer sends
// {title, body, urgency, channel, route?, key?, once?, test?}; every gate
// (master switch, channel toggle, background-only, 60 s throttle, once per
// key), platform option and the click → focus + navigate wiring live in
// electron/notifications.ts so main-fired toasts behave the same way.
// The click route is validated there with isSafeAppRoute().
ipcMain.handle('os-notify', (_evt, payload: OsNotifyPayload) => {
  try {
    return showOsNotification(payload)
  } catch (err) {
    log.error('[os-notify] failed:', err)
    return 'failed'
  }
})

// Notification preferences live in userData/notification-prefs.json so the
// main process can honour them for daemon/updater toasts. The renderer reads
// and writes them here (Settings → Notifications).
ipcMain.handle('notify-prefs-get', () => getNotificationPrefs())
ipcMain.handle('notify-prefs-set', (_evt, patch: unknown) => updateNotificationPrefs(patch))

ipcMain.handle('restart-renderer', async (_evt) => {
  try {
    const w = BrowserWindow.getFocusedWindow() ?? BrowserWindow.getAllWindows()[0]
    if (!w) return false
    // reloadIgnoringCache so the asar-packed index.html + bundled JS
    // definitely re-evaluates (shouldn't ever be cached from a local
    // protocol, but guarantees a fresh module graph just in case).
    w.webContents.reloadIgnoringCache()
    return true
  } catch (err) {
    console.error('[restart-renderer] failed:', err)
    return false
  }
})

// Self-elevation: stop the current (asInvoker) daemon and re-spawn it
// under UAC. Triggered by the "Restart as admin" button surfaced when
// the renderer hits a 403 from an admin-required endpoint (hosts apply,
// hosts restore). PowerShell's `Start-Process -Verb RunAs` raises the
// UAC consent prompt; on accept we get an elevated daemon process whose
// IsElevated() check passes. On dev, we re-launch `dotnet run --project
// <daemon>` elevated — which loses the CiBuild=true asInvoker manifest
// override and gives us the real prod manifest with admin rights.
// Full restart for the boot-failure splash's "Restart app" button: a renderer
// reload is a no-op under the app:// scheme, and relaunching also brings a
// dead daemon back through the normal startup path.
ipcMain.handle('restart-app', async () => {
  log.info('[restart-app] relaunching')
  isQuitting = true
  await shutdownDaemon()
  relaunchApp()
  app.exit(0)
  return true
})

// A factory reset ends with exit code 98, which only our own child reports. For a
// daemon started elsewhere (elevated, CLI) the renderer asks for the wipe here.
ipcMain.handle('finish-factory-reset', async () => {
  if (daemon) return false
  const port = readPortFile()?.port
  monitorPausedUntil = Date.now() + DAEMON_STOP_MS + FACTORY_WIPE_GRACE_MS
  if (port && !await waitForPortClosed(port, DAEMON_STOP_MS)) {
    log.error('[factory-reset] the daemon is still running, nothing was wiped')
    return false
  }
  await performFactoryWipe()
  await spawnDaemon()
  return true
})

ipcMain.handle('elevate-daemon', async () => {
  if (process.platform !== 'win32') {
    return { ok: false, error: 'Self-elevation is only supported on Windows' }
  }
  try {
    log.info('[elevate-daemon] requested — stopping current daemon pid=' + (daemon?.pid ?? 'none'))
    // The elevated daemon is launched by PowerShell, so we never get a
    // handle to it; the health monitor watches it instead and starts a
    // normal daemon if the UAC prompt is declined.
    monitorPausedUntil = Date.now() + DAEMON_STOP_MS + ELEVATION_GRACE_MS
    healthFailures = 0
    await shutdownDaemon()
    monitorPausedUntil = Date.now() + ELEVATION_GRACE_MS

    let psArgs: string
    // Re-derive isDev here — the const on line 336 lives inside another
    // function's scope. Without this redeclaration vue-tsc errored
    // TS2304 ("Cannot find name 'isDev'") on every type-check across
    // the session.
    const isDev = !app.isPackaged
    if (isDev) {
      const projectDir = findDaemonProject()
      // -p:CiBuild=false forces the prod manifest (requireAdministrator),
      // matching what packaged WDC ships with.
      psArgs =
        `Start-Process -Verb RunAs -FilePath 'dotnet' ` +
        `-ArgumentList 'run','-p:CiBuild=false','--project','${projectDir.replace(/'/g, "''")}'`
    } else {
      const daemonExe = findPackagedDaemonExecutable()
      psArgs = `Start-Process -Verb RunAs -FilePath '${daemonExe.replace(/'/g, "''")}'`
    }
    const ps = spawn('powershell.exe', ['-NoProfile', '-Command', psArgs], {
      detached: true,
      stdio: 'ignore',
    })
    ps.unref()
    log.info('[elevate-daemon] UAC prompt dispatched via powershell pid=' + ps.pid)
    return { ok: true }
  } catch (err) {
    const msg = err instanceof Error ? err.message : String(err)
    log.error('[elevate-daemon] failed', msg)
    return { ok: false, error: msg }
  }
})

// Daemon port + token for the sandboxed preload (synchronous: the renderer's
// daemonApi.getPort()/getToken() are sync). Only the main window may ask, and
// only a trusted port file (see readPortFile) is returned.
ipcMain.on('daemon-connection-info', (event) => {
  try {
    if (!win || event.sender !== win.webContents) {
      event.returnValue = null
      return
    }
    const info = readPortFile()
    // No port file = no daemon right now (stopped, restarting). Say so with port 0
    // so the preload drops the old token instead of sending it to the next daemon.
    event.returnValue = info && Number.isInteger(info.port) && info.port > 0 && info.port <= 65535
      ? { port: info.port, token: info.token.trim() }
      : { port: 0, token: '' }
  } catch {
    event.returnValue = null
  }
})

// Where the bundled MCP server lives, for the MCP hub's "Connect an AI
// client" card. Packaged builds ship it as an extraResource
// (resources/mcp-server/index.js, built by `npm run stage:mcp`); dev runs
// use the repo's services/mcp-server bundle or tsc output. Also reports
// whether the daemon has written the MCP token file the server reads.
// An AppImage is mounted at a new /tmp/.mount_* path on every launch, so a
// path into its resources would break the AI client's config after the next
// restart. Copy the bundle to ~/.wdc/mcp-server and hand out that path.
function stableAppImageMcpServer(bundled: string): string {
  const targetDir = join(homedir(), '.wdc', 'mcp-server')
  for (const name of ['index.js', 'package.json']) {
    const from = join(dirname(bundled), name)
    const to = join(targetDir, name)
    const fresh = readFileSync(from)
    if (existsSync(to) && readFileSync(to).equals(fresh)) continue
    mkdirSync(targetDir, { recursive: true })
    copyFileSync(from, to)
  }
  return join(targetDir, 'index.js')
}

function findMcpServerEntry(): { path: string; exists: boolean } {
  const repoServer = resolve(app.getAppPath(), '..', '..', 'services', 'mcp-server')
  if (app.isPackaged && process.env.APPIMAGE) {
    const bundled = join(process.resourcesPath, 'mcp-server', 'index.js')
    if (existsSync(bundled)) {
      try {
        return { path: stableAppImageMcpServer(bundled), exists: true }
      } catch (err) {
        log.warn('[mcp-server-info] could not copy the MCP server out of the AppImage', err)
      }
    }
  }
  const candidates = app.isPackaged
    ? [join(process.resourcesPath, 'mcp-server', 'index.js')]
    : [
        join(repoServer, 'dist-bundle', 'index.js'),
        join(repoServer, 'dist', 'index.js'),
        join(app.getAppPath(), 'resources', 'mcp-server', 'index.js'),
      ]
  for (const candidate of candidates) {
    if (existsSync(candidate)) return { path: candidate, exists: true }
  }
  return { path: candidates[0], exists: false }
}

// `node --version` from this process's PATH, the same lookup an AI client
// does for `"command": "node"`; null when there is no Node.js.
function detectNodeVersion(): Promise<string | null> {
  return new Promise((done) => {
    execFile('node', ['--version'], { timeout: 5000, windowsHide: true }, (err, stdout) => {
      const version = String(stdout ?? '').trim()
      done(!err && /^v\d+/.test(version) ? version : null)
    })
  })
}

// Without Node.js the AI client can start the server with WDC's own binary
// in Node mode (ELECTRON_RUN_AS_NODE=1; the RunAsNode fuse is left on). An
// AppImage re-mounts on every launch, so it is started through its file.
const mcpAppRuntimePath = (): string => (app.isPackaged && process.env.APPIMAGE) || process.execPath

// Same env as the renderer's appLaunch() snippet (src/utils/mcpConnect.ts).
// The Windows binary is requireAdministrator, which an AI client cannot
// satisfy; RunAsInvoker starts it with the caller's rights.
function mcpAppRuntimeEnv(): NodeJS.ProcessEnv {
  const env: NodeJS.ProcessEnv = { ...process.env, ELECTRON_RUN_AS_NODE: '1' }
  if (process.platform === 'win32') env.__COMPAT_LAYER = 'RunAsInvoker'
  return env
}

ipcMain.handle('mcp-server-info', async () => {
  const entry = findMcpServerEntry()
  const portFile = join(tmpdir(), `nks-wdc-mcp${instanceSuffix}.port`)
  return {
    serverPath: entry.path,
    serverExists: entry.exists,
    packaged: app.isPackaged,
    portFilePresent: existsSync(portFile),
    instance: instanceSuffix.slice(1) || null,
    nodeVersion: await detectNodeVersion(),
    appRuntimePath: mcpAppRuntimePath(),
    platform: process.platform,
  }
})

// "Test the connection": start the server exactly like the copied snippet
// and call wdc_get_status. The renderer only picks the runtime; command and
// server path are decided here.
ipcMain.handle('mcp-server-selftest', async (_event, runtime: unknown) => {
  const entry = findMcpServerEntry()
  if (!entry.exists) return { started: false, ok: false, message: `MCP server not found: ${entry.path}` }
  if (runtime === 'app') return runMcpSelftest(mcpAppRuntimePath(), [entry.path], mcpAppRuntimeEnv())
  const env = { ...process.env }
  delete env.ELECTRON_RUN_AS_NODE
  return runMcpSelftest('node', [entry.path], env)
})

ipcMain.handle('app-get-version', async () => {
  // app.getVersion() resolves the bundled package.json at Electron startup,
  // so a version bump there is picked up on the very next launch — no renderer
  // rebuild required. gitSha is still baked at build time (it identifies the
  // artifact, not the runtime), full = `${version}-${gitSha}`.
  const version = app.getVersion()
  const gitSha = (import.meta.env.VITE_APP_GIT_SHA as string | undefined) ?? 'dev'
  return {
    version,
    gitSha,
    full: gitSha ? `${version}-${gitSha}` : version,
  }
})

ipcMain.handle('updater-get-status', () => updaterState)
ipcMain.handle('updater-check', () => {
  void checkForAppUpdates(false)
  return updaterState
})
ipcMain.handle('updater-install', async () => {
  if (!updateDownloaded) return false
  await installUpdateAndRestart()
  return true
})

// Renderer Sentry rides on the main-process client, so it starts only when
// main did. The Settings privacy switch reports changes here: switching off
// stops reporting at once, switching on applies from the next launch.
ipcMain.handle('crash-reports-state', () => ({ active: sentryStarted, consent: hasCrashReportConsent() }))
ipcMain.handle('telemetry-consent-changed', async () => {
  crashReportConsent = null
  if (sentryStarted && !hasCrashReportConsent()) {
    await Sentry.close().catch(() => false)
    sentryStarted = false
  }
  return { active: sentryStarted, consent: hasCrashReportConsent() }
})

// "Run at startup" is the OS login item (a sign-in task on Windows, see
// autostart.ts), not a stored setting. Portable copies move with their folder and
// dev runs launch electron.exe, so neither registers one; Linux has no login-item
// API in Electron.
const LOGIN_ITEM_ARGS = ['--hidden']
const autostartSupported = app.isPackaged && !isPortable && process.platform !== 'linux'
async function autostartState() {
  const enabled = autostartSupported && (process.platform === 'win32'
    ? await autostartTaskEnabled()
    : app.getLoginItemSettings().openAtLogin)
  return { supported: autostartSupported, enabled }
}
async function setAutostart(enabled: boolean) {
  if (process.platform !== 'win32') {
    app.setLoginItemSettings({ openAtLogin: enabled })
    return
  }
  await setAutostartTask(enabled, process.execPath, LOGIN_ITEM_ARGS)
  // Earlier versions wrote the Run registry key, which Windows ignores for this app.
  app.setLoginItemSettings({ openAtLogin: false, args: LOGIN_ITEM_ARGS })
}
ipcMain.handle('autostart-get', () => autostartState())
ipcMain.handle('autostart-set', async (_evt, enabled: unknown) => {
  try {
    if (autostartSupported) await setAutostart(enabled === true)
  } catch (err) {
    // The renderer compares the returned state with what it asked for.
    log.error('[autostart] could not change the sign-in task', err)
  }
  return autostartState()
})

/** Turns the ignored Run registry entry of an earlier version into the sign-in task. */
async function migrateLoginItem() {
  if (process.platform !== 'win32' || !autostartSupported) return
  if (!app.getLoginItemSettings({ args: LOGIN_ITEM_ARGS }).openAtLogin) return
  try {
    await setAutostart(true)
    log.info('[autostart] login item replaced by a sign-in task')
  } catch (err) {
    log.warn('[autostart] could not replace the login item', err)
  }
}

app.whenReady().then(async () => {
  if (process.platform === 'darwin') startedAtLogin ||= app.getLoginItemSettings().wasOpenedAtLogin
  void migrateLoginItem()
  // Banner: one line with every state a support ticket asks for.
  // Landing at INFO level so it's always in main.log regardless of
  // level filtering — makes "which version did they run" + "where
  // does its logs live" answerable without further back-and-forth.
  log.info(
    `[startup] version=${app.getVersion()} ` +
    `electron=${process.versions.electron} ` +
    `chrome=${process.versions.chrome} ` +
    `node=${process.versions.node} ` +
    `os=${process.platform}/${process.arch} ` +
    `packaged=${app.isPackaged} ` +
    `portable=${isPortable} ` +
    `logDir=${wdcLogsDir}`
  )
  protocol.handle('app', (request) => {
    const url = new URL(request.url)
    const relPath = url.pathname.startsWith('/') ? url.pathname.slice(1) : url.pathname
    const safePath = relPath === '' ? 'index.html' : relPath
    // F59 defense-in-depth: reject any path that traverses outside the
    // bundled renderer dir via `..` segments or an absolute root. Renderer
    // URLs are emitted by our own router today, but a single stray
    // navigation (third-party embed, typo'd href) would otherwise be
    // allowed to read arbitrary files off disk through app://.
    const rendererRoot = join(__dirname, 'renderer')
    const fullPath = join(rendererRoot, safePath)
    const resolved = resolve(fullPath)
    if (!resolved.startsWith(resolve(rendererRoot) + sep) && resolved !== resolve(rendererRoot)) {
      return new Response('forbidden', { status: 403 })
    }
    return net.fetch(pathToFileURL(resolved).toString())
  })
  // Catalog source is the public NKS catalog at https://wdc.nks-hub.cz
  // (SettingsStore default). No local sidecar — daemon fetches directly.
  // Not awaited: a busy daemon from an earlier run can take a while to answer.
  void spawnDaemon().catch((e) => {
    log.error('[daemon] initial start failed', e)
    scheduleCrashRestart('initial start failed')
  })
  startHealthMonitor()
  // An AI client starts the copied server on its own, so an updated AppImage
  // refreshes the copy even when nobody opens the MCP page.
  if (existsSync(join(homedir(), '.wdc', 'mcp-server', 'index.js'))) findMcpServerEntry()
  createWindow()
  createTray()
  // The renderer reports the UI language after it loads and on every change.
  onLocaleChange(() => {
    installApplicationMenu()
    void updateTray()
  })
  await setupAutoUpdater()
})

app.on('window-all-closed', () => { /* keep running — hide to tray on close */ })
