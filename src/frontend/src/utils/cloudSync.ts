import { daemonAuthHeaders, daemonBaseUrl, fetchSettings, saveSettings } from '../api/daemon'
import { pickSyncableSettings } from './settingsSync'

/**
 * Site fields that are the same on every computer. The folder and the ports
 * are left out: they belong to one machine and never leave it.
 */
const SITE_SYNC_FIELDS = [
  'domain', 'phpVersion', 'sslEnabled', 'aliases', 'framework',
  'environment', 'cloudflare', 'nodeUpstreamPort', 'nodeStartCommand',
]

type SyncSite = { domain: string } & Record<string, unknown>

const portableSite = (site: SyncSite): SyncSite =>
  Object.fromEntries(SITE_SYNC_FIELDS.filter(f => f in site).map(f => [f, site[f]])) as SyncSite

async function fetchSites(): Promise<SyncSite[]> {
  const r = await fetch(`${daemonBaseUrl()}/api/sites`, { headers: daemonAuthHeaders() })
  if (!r.ok) throw new Error(`HTTP ${r.status}`)
  return r.json()
}

/** This computer's id in the cloud, created and stored on first use. */
export async function ensureDeviceId(): Promise<string> {
  const stored = (await fetchSettings())['sync.deviceId']
  if (stored) return stored
  const id = crypto.randomUUID()
  await saveSettings({ 'sync.deviceId': id })
  return id
}

/** Portable settings, sites and system info, as sent to the cloud and written to an export file. */
export async function buildSyncPayload(version: string, deviceName?: string): Promise<Record<string, unknown>> {
  const [settings, sites, system] = await Promise.all([
    fetchSettings(),
    fetchSites(),
    fetch(`${daemonBaseUrl()}/api/system`, { headers: daemonAuthHeaders() }).then(r => (r.ok ? r.json() : null)),
  ])
  // No device id: the push request names the device separately, and an exported
  // file must not carry this machine's identity to another one.
  return {
    exportedAt: new Date().toISOString(),
    version,
    deviceName: deviceName ?? settings['sync.deviceName'] ?? '',
    settings: pickSyncableSettings(settings),
    sites: sites.map(portableSite),
    system,
  }
}

/** Stores this computer's configuration in the cloud; returns the time of the copy. */
export async function pushConfig(token: string, deviceId: string, payload: Record<string, unknown>): Promise<string> {
  const r = await fetch(`${daemonBaseUrl()}/api/sync/push`, {
    method: 'POST',
    headers: { ...daemonAuthHeaders(), ...(token ? { 'X-Catalog-Token': token } : {}) },
    body: JSON.stringify({ device_id: deviceId, payload }),
  })
  if (!r.ok) throw new Error((await r.text().catch(() => '')) || `HTTP ${r.status}`)
  const at = new Date().toISOString()
  await saveSettings({ 'sync.lastSyncTime': at })
  return at
}

/**
 * Puts this computer on the account's device list right after signing in: the
 * catalog creates the device with its first push. Returns null on failure; the
 * sign-in itself went through and the next push tries again.
 */
export async function registerDevice(token: string, version: string): Promise<string | null> {
  if (!token) return null
  try {
    return await pushConfig(token, await ensureDeviceId(), await buildSyncPayload(version))
  } catch (e) {
    console.warn('[sync] device registration failed:', e)
    return null
  }
}

/**
 * Applies a copy from the cloud. Settings outside the allowlist and the folder
 * and ports of existing sites stay as they are. A site that is missing here is
 * created with a temporary folder the user replaces in the site detail.
 */
export async function applySyncPayload(payload: unknown): Promise<{ created: number; failed: string[] }> {
  const { settings, sites } = (payload ?? {}) as { settings?: Record<string, string>; sites?: SyncSite[] }
  if (settings && typeof settings === 'object') {
    const portable = pickSyncableSettings(settings)
    if (Object.keys(portable).length > 0) await saveSettings(portable)
  }

  let created = 0
  const failed: string[] = []
  if (!Array.isArray(sites) || sites.length === 0) return { created, failed }

  const local = new Map((await fetchSites()).map(s => [s.domain, s]))
  for (const remote of sites) {
    if (!remote?.domain) continue
    const existing = local.get(remote.domain)
    const folder = navigator.platform?.startsWith('Win')
      ? `C:\\pending-sync\\${remote.domain}`
      : `/tmp/pending-sync/${remote.domain}`
    try {
      const r = await fetch(`${daemonBaseUrl()}/api/sites${existing ? `/${encodeURIComponent(remote.domain)}` : ''}`, {
        method: existing ? 'PUT' : 'POST',
        headers: daemonAuthHeaders(),
        body: JSON.stringify({ ...(existing ?? { documentRoot: folder }), ...portableSite(remote) }),
      })
      if (!r.ok) failed.push(remote.domain)
      else if (!existing) created++
    } catch {
      failed.push(remote.domain)
    }
  }
  return { created, failed }
}
