import { defineStore } from 'pinia'
import { ref } from 'vue'
import { fetchSites, createSite, deleteSite, updateSite, daemonAuthHeaders } from '../api/daemon'
import type { SiteInfo } from '../api/types'

// The daemon reports a failed apply step as an English "<step>: <detail>" warning. The site page shows
// the same step translated and with a hint, so a toast would only repeat it in another language.
const APPLY_STEP_WARNING = /^(ssl|phpIni|vhost|php|reload|node|hosts|cloudflare): /
const withoutApplySteps = (warnings?: string[]) => (warnings ?? []).filter(w => !APPLY_STEP_WARNING.test(w))

// One alphabetical order for every list that shows sites (the daemon returns them unsorted).
const byDomain = (list: SiteInfo[]) => [...list].sort((a, b) => a.domain.localeCompare(b.domain))

export const useSitesStore = defineStore('sites', () => {
  const sites = ref<SiteInfo[]>([])
  const loading = ref(false)
  // Side-channel for the last create() — surfaces daemon's soft warnings
  // (bind IP not on any active NIC) and hints (framework auto-detect)
  // to the caller without changing the create() return type.
  const lastCreateWarnings = ref<string[]>([])
  const lastCreateHints = ref<string[]>([])
  const lastUpdateWarnings = ref<string[]>([])

  async function load() {
    loading.value = true
    try { sites.value = byDomain(await fetchSites()) } finally { loading.value = false }
  }

  async function create(data: Partial<SiteInfo>) {
    // The daemon may return either the raw SiteConfig (happy path) or a
    // wrapper `{ site, warnings, hints }` when soft validations fire
    // (bind IP not on any active NIC, framework detection hints, etc.).
    // Normalize here so callers always get the SiteInfo and the wrapper
    // payload as a side-channel they can surface to the user. The
    // SiteCreateResponse union in api/daemon.ts captures both shapes.
    const raw = await createSite(data)
    const site = (raw as { site?: SiteInfo }).site ?? (raw as SiteInfo)
    lastCreateWarnings.value = withoutApplySteps((raw as { warnings?: string[] }).warnings)
    lastCreateHints.value = (raw as { hints?: string[] }).hints ?? []
    // Optimistic push so the table updates instantly…
    sites.value = byDomain([...sites.value, site])
    // …and an immediate refetch so any daemon-side enrichment (framework
    // detection, resolved phpVersion, SSL cert result) lands in the list
    // without requiring the user to reload. Prior code only pushed the
    // POST response; if that response was missing fields (older daemon
    // builds, partial JSON, or a rename normalisation), the table showed
    // a half-blank row until the user manually refreshed.
    try { sites.value = byDomain(await fetchSites()) } catch { /* keep optimistic state */ }
    return site
  }

  async function update(domain: string, data: Partial<SiteInfo>) {
    // Daemon's PUT /api/sites/{domain} mirrors POST: returns the raw
    // SiteConfig when no warnings, or `{ site, warnings }` when bind-IP
    // NIC sanity flags something. SiteUpdateResponse captures both
    // shapes — unwrap then propagate warnings via the side-channel.
    const raw = await updateSite(domain, data)
    const updated = (raw as { site?: SiteInfo }).site ?? (raw as SiteInfo)
    lastUpdateWarnings.value = withoutApplySteps((raw as { warnings?: string[] }).warnings)
    const idx = sites.value.findIndex(s => s.domain === domain)
    if (idx >= 0) sites.value[idx] = updated
    return updated
  }

  /** Deletes the site; resolves to what the daemon could not clean up. */
  async function remove(domain: string): Promise<string[]> {
    const leftovers = await deleteSite(domain)
    sites.value = sites.value.filter(s => s.domain !== domain)
    return leftovers
  }

  // Delegates to the shared helper so the token resolution stays in one
  // place. Kept as a store method because 5 call-sites already reference
  // it via `sitesStore.authHeaders()` — swapping them all would be a
  // bigger churn than is warranted for this refactor.
  const authHeaders = daemonAuthHeaders

  return {
    sites, loading, load, create, update, remove, authHeaders,
    lastCreateWarnings, lastCreateHints,
    lastUpdateWarnings,
  }
})
