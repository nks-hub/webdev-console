import { defineStore } from 'pinia'
import { ref, computed } from 'vue'
import { fetchStatus, fetchServices, onEventStreamReopened, subscribeEvents } from '../api/daemon'
import type { StatusResponse, ServiceInfo, ValidationUpdate } from '../api/types'
import { isRunning } from '../utils/serviceState'
import { needsAttention } from '../utils/services'
import { usePluginsStore } from './plugins'

type OnConnectListener = () => void | Promise<void>
const onConnectListeners = new Set<OnConnectListener>()

export const useDaemonStore = defineStore('daemon', () => {
  const status = ref<StatusResponse | null>(null)
  const services = ref<ServiceInfo[]>([])
  const connected = ref(false)
  // True only after the very first successful /api/status. Distinguishes
  // "boot — backend still starting" (show splash spinner) from "runtime
  // offline" (show inline offline badge). Never flips back to false.
  const hasEverConnected = ref(false)
  // Boot-phase telemetry consumed by the splash overlay so it can show
  // WHAT is being waited on instead of a generic "Waiting for backend…"
  // label. bootStartedAt is wall-clock ms of the first poll attempt,
  // pollAttempts counts total /api/status calls (successful or not),
  // consecutiveFailuresPublic mirrors the private counter for UI.
  const bootStartedAt = ref<number | null>(null)
  const pollAttempts = ref(0)
  const consecutiveFailuresPublic = ref(0)
  const lastErrorKind = ref<'network' | 'auth' | 'server' | 'unknown' | null>(null)
  // Terminal boot-failure state: flips true when the FIRST connection never
  // succeeds within BOOT_DEADLINE_MS. Lets the splash stop the infinite
  // spinner and show an actionable error card instead of polling forever
  // (the "pokus 584 / 74 min" hang). Resets on any successful poll so a
  // daemon that eventually binds still recovers the UI automatically.
  const bootFailed = ref(false)
  const BOOT_DEADLINE_MS = 75_000
  // Per-service validation state broadcast by the daemon on /api/config/validate
  // so ValidationBadge can show Validating/Passed/Failed without the parent
  // component needing to imperatively call startValidation()/setResult().
  const validation = ref<Record<string, ValidationUpdate>>({})
  let pollTimer: ReturnType<typeof setInterval> | null = null
  let sseCleanup: (() => void) | null = null
  let reopenedCleanup: (() => void) | null = null

  // Rolling metrics history (60 samples = 5 min at 5s interval)
  const MAX_HISTORY = 60
  const cpuHistory = ref<number[]>([])
  const ramHistory = ref<number[]>([])

  // One source of truth for "which services count": every counter in the
  // shell (menu badge, status bar, Overview, metrics history) reads these, so
  // a service of a disabled plugin is hidden or counted everywhere alike.
  const pluginsStore = usePluginsStore()
  const visibleServices = computed(() =>
    services.value.filter(s => pluginsStore.isServiceVisible(s.id))
  )
  const runningServices = computed(() => visibleServices.value.filter(isRunning))
  // Crashed, switched off after repeated crashes, or the last start failed: the
  // test the Services page uses, so badge, status bar and Overview agree with it.
  // A failed start of something that is not installed is "not installed", not a fault.
  const problemServices = computed(() => visibleServices.value.filter(s => s.installed !== false && needsAttention(s)))

  // Every site is served on the web server's ports; the ones in a site record are not used by it.
  const webPorts = computed(() => {
    const server = services.value.find(s => ['apache', 'httpd', 'nginx', 'caddy'].includes(s.id.toLowerCase()))
    return { http: server?.ports?.http ?? 80, https: server?.ports?.https ?? 443 }
  })

  const allRunning = computed(() =>
    visibleServices.value.length > 0 && visibleServices.value.every(isRunning)
  )

  let retryCount = 0
  let consecutiveFailures = 0
  let fastRetryTimer: ReturnType<typeof setTimeout> | null = null
  // How many consecutive poll failures before flipping the badge to Offline.
  // A single transient failure (network blip, EventSource reconnection,
  // Vite HMR pause) must NOT flicker the badge — the flicker reported by the
  // user came from the previous code setting connected=false on the first
  // failure, then the fast-retry cascade setting it back to true ~300ms
  // later, producing a visible Offline flash on every heartbeat blip.
  const OFFLINE_THRESHOLD = 3

  function notifyConnected() {
    for (const l of onConnectListeners) {
      try { void l() } catch { /* ignore listener failures */ }
    }
  }

  async function poll() {
    if (bootStartedAt.value === null) bootStartedAt.value = Date.now()
    pollAttempts.value++
    try {
      status.value = await fetchStatus()
      services.value = await fetchServices()
      const wasConnected = connected.value
      connected.value = true
      retryCount = 0
      consecutiveFailures = 0
      consecutiveFailuresPublic.value = 0
      lastErrorKind.value = null
      bootFailed.value = false
      // Fire onConnect listeners: either on the very first successful poll
      // OR on any transition from offline→online (daemon restart scenario).
      if (!hasEverConnected.value || !wasConnected) {
        hasEverConnected.value = true
        notifyConnected()
      }
      // Clear any pending fast retry — we're back online
      if (fastRetryTimer) { clearTimeout(fastRetryTimer); fastRetryTimer = null }

      // Track aggregate metrics
      const totalCpu = visibleServices.value.reduce((sum, s) => sum + (s.cpuPercent ?? 0), 0)
      const totalRam = visibleServices.value.reduce((sum, s) => sum + (s.memoryBytes ?? 0), 0) / 1024 / 1024
      cpuHistory.value.push(totalCpu)
      ramHistory.value.push(totalRam)
      if (cpuHistory.value.length > MAX_HISTORY) cpuHistory.value.shift()
      if (ramHistory.value.length > MAX_HISTORY) ramHistory.value.shift()
    } catch (err) {
      consecutiveFailures++
      consecutiveFailuresPublic.value = consecutiveFailures
      // Classify the failure so the splash overlay can show a specific
      // label (network refused vs auth vs server error) instead of a
      // generic spinner. Best-effort — errors from fetch() often only
      // expose a message string.
      const msg = String(err instanceof Error ? err.message : err ?? '').toLowerCase()
      if (msg.includes('failed to fetch') || msg.includes('econnrefused') || msg.includes('network')) {
        lastErrorKind.value = 'network'
      } else if (msg.includes('401') || msg.includes('403') || msg.includes('unauthor')) {
        lastErrorKind.value = 'auth'
      } else if (msg.includes('500') || msg.includes('502') || msg.includes('503')) {
        lastErrorKind.value = 'server'
      } else {
        lastErrorKind.value = 'unknown'
      }
      // Terminal boot deadline: if the very first connection still hasn't
      // landed after BOOT_DEADLINE_MS, stop pretending and let the splash
      // surface an actionable error instead of an endless spinner.
      if (!hasEverConnected.value && bootStartedAt.value !== null
          && Date.now() - bootStartedAt.value > BOOT_DEADLINE_MS) {
        bootFailed.value = true
      }
      // Only flip to Offline after the retry cascade actually exhausts itself.
      // Until then the badge STAYS in its last state (almost always
      // connected=true) so brief failures don't flash the header.
      if (consecutiveFailures >= OFFLINE_THRESHOLD) {
        connected.value = false
        status.value = null
        services.value = []
      }
      // Fast-retry cascade after a failure so the UI recovers quickly from a
      // daemon restart (when the token changed). Previous version only retried
      // on the 5-second interval tick, leaving the "Offline" pill visible for
      // up to 5s even though the new token was already in the port file.
      if (retryCount < 5 && !fastRetryTimer) {
        retryCount++
        // Base delay scales linearly; ±20% jitter so multiple renderer
        // windows don't synchronise their fast-retry probes on the same
        // instant after a daemon restart (same rationale as subscribeEvents
        // jitter added in e4efb49).
        const base = Math.min(300 * retryCount, 1500)
        const delay = base * (0.8 + Math.random() * 0.4)
        fastRetryTimer = setTimeout(() => {
          fastRetryTimer = null
          void poll()
        }, delay)
      }
    }
  }

  function startPolling() {
    void poll()
    // The 5-second interval always resets the fast-retry counter BEFORE polling
    // so that successive daemon restarts (each of which may need a fresh retry
    // cascade) keep getting rescued. Without this, once retryCount hits the cap
    // the UI stayed Offline until a manual window reload.
    pollTimer = setInterval(() => {
      retryCount = 0
      if (fastRetryTimer) { clearTimeout(fastRetryTimer); fastRetryTimer = null }
      void poll()
    }, 5000)

    // A quick daemon restart never reaches OFFLINE_THRESHOLD, because polls wait for the new
    // port file and then succeed. Events sent while the stream was down are lost, so reload.
    reopenedCleanup = onEventStreamReopened(() => { if (connected.value) notifyConnected() })
    sseCleanup = subscribeEvents(
      (service) => {
        const idx = services.value.findIndex(s => s.id === service.id)
        // Merge: the push payload may lack fields the poll adds (installed, version).
        if (idx >= 0) services.value[idx] = { ...services.value[idx], ...service }
        else services.value.push(service)
      },
      () => {},
      undefined, // onMetrics
      undefined, // onLog
      (update) => {
        // Record latest validation phase per serviceId. Components bind to
        // `daemonStore.validation[serviceId]` for live updates.
        validation.value = { ...validation.value, [update.serviceId]: update }
      },
    )
  }

  function stopPolling() {
    if (pollTimer) { clearInterval(pollTimer); pollTimer = null }
    if (fastRetryTimer) { clearTimeout(fastRetryTimer); fastRetryTimer = null }
    sseCleanup?.()
    reopenedCleanup?.()
  }

  /** Register a callback fired on first connect + every reconnect.
   *  Returns an unsubscribe function. Used by other stores (sites, plugins,
   *  services) to refetch whenever the daemon comes online, so Electron's
   *  startup window or a mid-session daemon restart doesn't leave the
   *  UI showing stale / empty data. */
  function onConnect(listener: OnConnectListener): () => void {
    onConnectListeners.add(listener)
    // If we are already connected at registration time, fire immediately so
    // callers that mount AFTER the first connection don't miss the event.
    if (hasEverConnected.value && connected.value) {
      try { void listener() } catch { /* ignore */ }
    }
    return () => { onConnectListeners.delete(listener) }
  }

  // F91.14: explicit "daemon is rebooting itself" flag. Set to true when
  // the UI initiates a daemon restart (plugin uninstall, plugin restore,
  // etc.), cleared when the daemon answers /healthz again. App.vue uses
  // it to show the full-screen splash across the restart window instead
  // of two racing toast notifications.
  const isReloading = ref(false)
  const reloadReason = ref<string>('')
  function beginReload(reason: string) {
    isReloading.value = true
    reloadReason.value = reason
  }
  function endReload() {
    isReloading.value = false
    reloadReason.value = ''
  }

  // Re-arm the boot sequence after a terminal failure. The splash error
  // card calls this instead of forcing a full window reload, so polling +
  // SSE keep their existing subscriptions.
  function retryBoot() {
    bootFailed.value = false
    bootStartedAt.value = Date.now()
    pollAttempts.value = 0
    consecutiveFailuresPublic.value = 0
    retryCount = 0
    consecutiveFailures = 0
    void poll()
  }

  return {
    status, services, connected, hasEverConnected, validation,
    visibleServices, runningServices, problemServices, webPorts, allRunning, cpuHistory, ramHistory,
    bootStartedAt, pollAttempts, bootFailed,
    consecutiveFailures: consecutiveFailuresPublic, lastErrorKind,
    isReloading, reloadReason, beginReload, endReload,
    startPolling, stopPolling, poll, onConnect, retryBoot,
  }
})
