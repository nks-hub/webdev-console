/// <reference types="vite/client" />

/**
 * Ambient declarations for renderer-side globals injected by the Electron
 * main process (electron/main.ts) or the preload script
 * (electron/preload.ts). Keep this file in sync with those two sources —
 * each Window.* interface member below must mirror a real
 * contextBridge.exposeInMainWorld('<name>', …) block. Fields that exist
 * only in packaged Electron (not in `npm run dev` browser mode) are
 * marked optional so consumers are forced to guard access.
 *
 * ImportMetaEnv is synced against the `define` block in
 * electron.vite.config.ts — adding a new VITE_ env var means adding
 * both the define entry and the field here.
 */
interface ImportMetaEnv {
  /** Package version baked in at build time — surfaced in About + Settings. */
  readonly VITE_APP_VERSION?: string
}

/** electron-updater state from main (UpdaterState in electron/main.ts). */
interface AppUpdaterState {
  status: 'disabled' | 'idle' | 'checking' | 'downloading' | 'downloaded' | 'up-to-date' | 'error'
  disabledReason: 'portable' | 'dev' | null
  version: string | null
  percent: number | null
  transferred: number | null
  total: number | null
  error: string | null
  errorCode: string | null
  checkedAt: string | null
}

/** Result of electronAPI.getMcpServerInfo() (electron/main.ts 'mcp-server-info'). */
interface McpServerInfo {
  /** Absolute path of the MCP server entry (index.js) — expected path when missing. */
  serverPath: string
  serverExists: boolean
  packaged: boolean
  /** The daemon wrote nks-wdc-mcp.port (the MCP token the server reads). */
  portFilePresent: boolean
  /** WDC_INSTANCE of a portable copy, which the server needs to find its daemon. */
  instance: string | null
  /** `node --version` from PATH, null when Node.js is not installed. */
  nodeVersion: string | null
  /** WDC's own binary, which runs the server with ELECTRON_RUN_AS_NODE=1 when there is no Node.js. */
  appRuntimePath: string
  platform: string
}

// Global injected by the Electron main process into the renderer window
// at runtime (see electron/main.ts). Exists only after the main process
// has a chance to eval scripts on the BrowserWindow; consumers must
// null-check. Declared here so the useUpdatesStore readCurrent() helper
// doesn't need a `(window as any)` cast.
interface Window {
  __APP_VERSION__?: string

  /**
   * Port + token lookup exposed by electron/preload.ts so the renderer
   * can talk to the .NET daemon whose port is written to a rotating
   * file on disk. Declared here (not in api/daemon.ts) so pages can
   * access `window.daemonApi?.getPort()` without importing from the
   * API module just to pull in the type.
   */
  daemonApi: { getPort: () => number; getToken: () => string }

  /**
   * Context-bridge surface exposed by electron/preload.ts. Optional
   * because the renderer also loads in browser dev mode where the
   * preload never runs — consumers must guard access. Keep this in
   * sync with the `exposeInMainWorld('electronAPI', …)` block in
   * preload.ts.
   */
  electronAPI?: {
    /** Returns true if the URL was allowlisted + opened, false on rejection. */
    openExternal: (url: string) => Promise<boolean>
    restartApp?: () => Promise<boolean>
    /** Wipes the state after a factory reset of a daemon the app did not start. */
    finishFactoryReset?: () => Promise<boolean>
    showOpenDialog: (options?: {
      title?: string
      defaultPath?: string
      properties?: Array<'openFile' | 'openDirectory' | 'multiSelections' | 'showHiddenFiles' | 'createDirectory'>
    }) => Promise<{ canceled: boolean; filePaths: string[] }>
    onSsoCallback: (
      handler: (payload: { token: string; error: string }) => void,
    ) => () => void
    /** Reveal file/directory in the native file manager. */
    revealInFolder: (targetPath: string) => Promise<boolean>
    /** Main-process hard reload of the renderer (webContents.reloadIgnoringCache).
     * Use this after destructive DB operations instead of
     * `window.location.reload()` — the renderer-initiated reload under the
     * `app://` scheme can keep Pinia stores alive, leaving stale view state. */
    restartRenderer: () => Promise<boolean>
    /** Forward a renderer-side log line into electron-log's main sink. */
    rendererLog: (level: 'info' | 'warn' | 'error' | 'debug', args: unknown[]) => Promise<void>
    /** Cross-platform OS notification — main process applies the operator's
     * preferences and hands off to Electron's Notification API. */
    osNotify: (
      payload: import('./services/osNotificationShared').OsNotifyPayload,
    ) => Promise<import('./services/osNotificationShared').OsNotifyResult>
    /** Notification preferences persisted by main (userData JSON). */
    notifyPrefsGet?: () => Promise<import('./services/osNotificationShared').NotificationPrefs>
    notifyPrefsSet?: (
      patch: Partial<import('./services/osNotificationShared').NotificationPrefs>,
    ) => Promise<import('./services/osNotificationShared').NotificationPrefs>
    /** Notification click → main focuses the window and sends the app route. */
    onNavigate?: (handler: (route: string) => void) => () => void
    /** Phase 8 — runtime app version probe (reads main process app.getVersion
     * which resolves the bundled package.json, no rebuild needed for bumps). */
    getAppVersion: () => Promise<{ version: string; gitSha: string; full: string }>
    /** Bundled MCP server location + whether the daemon wrote nks-wdc-mcp.port. */
    getMcpServerInfo?: () => Promise<McpServerInfo>
    /** Starts the MCP server like an AI client and calls wdc_get_status ('mcp-server-selftest'). */
    testMcpServer?: (runtime: 'node' | 'app') => Promise<{ started: boolean; ok: boolean; message: string }>
    /** electron-updater state, check, install and live status events. */
    updaterGetStatus?: () => Promise<AppUpdaterState>
    updaterCheck?: () => Promise<AppUpdaterState>
    updaterInstall?: () => Promise<boolean>
    onUpdaterStatus?: (handler: (state: AppUpdaterState) => void) => () => void
    /** OS login item ("Run at startup"); supported=false in portable/dev builds. */
    autostartGet?: () => Promise<{ supported: boolean; enabled: boolean }>
    autostartSet?: (enabled: boolean) => Promise<{ supported: boolean; enabled: boolean }>
    /** Whether main started Sentry (only with crash-report consent). */
    crashReportsState?: () => Promise<{ active: boolean; consent: boolean }>
    /** Tell main the telemetry consent file changed. */
    telemetryConsentChanged?: () => Promise<{ active: boolean; consent: boolean }>
  }
}
