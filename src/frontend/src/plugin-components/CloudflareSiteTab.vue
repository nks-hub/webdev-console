<template>
  <!-- F91.6 + 2026-05-07 rewrite: per-site Cloudflare Tunnel tab.
       Previously a 30-line stub that only deep-linked to /cloudflare and
       relied on the page-level Save & Apply to persist anything. That
       made the toggle feel broken: flip on → no fields → no immediate
       feedback → user had to remember to click Save & Apply at the very
       top of the page. The fields edit the page's copy of the site, so its
       save bar covers them too; the "Apply" button saves only this block
       and syncs the Cloudflare CNAME + ingress rules right away. -->
  <el-tab-pane :name="name" lazy>
    <template #label>
      <span class="tab-label"><el-icon><Link /></el-icon> {{ label }}</span>
    </template>
    <div class="tab-content">
      <section class="edit-card">
        <header class="edit-card-header">
          <span class="edit-card-title">{{ $t('cloudflareSite.title') }}</span>
          <span class="edit-card-hint">{{ $t('cloudflareSite.subtitle') }}</span>
        </header>
        <div class="edit-card-body">
          <!-- Account or tunnel missing: say so first, the rest of the tab cannot work without them. -->
          <div v-if="metaLoaded && !hasCloudflareSetup" class="setup-warning">
            <el-alert type="warning" :closable="false" show-icon>
              <template #title>{{ $t('cloudflareSite.notConfiguredTitle') }}</template>
              <div>{{ $t('cloudflareSite.notConfiguredBody') }}</div>
              <el-button size="small" type="primary" @click="goToCloudflarePage">
                {{ $t('cloudflareSite.openSetup') }}<template v-if="uiMode.isSimple">{{ ' ' + $t('common.inAdvanced') }}</template>
              </el-button>
            </el-alert>
          </div>
          <div v-else-if="metaLoaded && !cfHasDefaultZone" class="setup-warning">
            <el-alert type="warning" :closable="false" show-icon>
              <template #title>{{ $t('siteEdit.zoneNotConfigured') }}</template>
              <el-button size="small" type="primary" @click="goToCloudflarePage">
                {{ $t('cloudflareSite.openSetup') }}<template v-if="uiMode.isSimple">{{ ' ' + $t('common.inAdvanced') }}</template>
              </el-button>
            </el-alert>
          </div>

          <div class="ssl-toggle-row">
            <div class="ssl-toggle-meta">
              <div class="ssl-toggle-title">{{ $t('cloudflareSite.exposeTitle') }}</div>
              <div class="ssl-toggle-desc">{{ $t('cloudflareSite.exposeDesc') }}</div>
            </div>
            <el-switch
              :model-value="enabled"
              size="large"
              :disabled="metaLoaded && (!hasCloudflareSetup || !cfHasDefaultZone) && !enabled"
              @update:model-value="onToggle"
            />
          </div>

          <!-- Inline config — only when the per-site toggle is ON. The
               full DNS / tunnel-ingress editor is still on /cloudflare;
               this is the "set the public host" minimum surface. -->
          <div v-if="enabled && hasCloudflareSetup" class="cf-config">
              <el-form label-position="top" class="cf-form" @submit.prevent>
                <el-form-item :label="$t('cloudflareSite.subdomainLabel')">
                  <div class="subdomain-row">
                    <el-input :model-value="cf.subdomain ?? ''" placeholder="myapp" @update:model-value="(v: string) => patch({ subdomain: v.trim() })" />
                    <span class="subdomain-zone">.{{ activeZoneName || $t('cloudflareSite.zoneFallback') }}</span>
                    <el-button
                      v-if="props.site?.domain"
                      size="small"
                      :loading="suggesting"
                      @click="suggest"
                    >{{ $t('cloudflareSite.suggest') }}</el-button>
                  </div>
                  <div class="hint">{{ $t('cloudflareSite.subdomainHint') }}</div>
                </el-form-item>

                <el-form-item :label="$t('cloudflareSite.zoneLabel')">
                  <el-select
                    :model-value="cf.zoneId || undefined"
                    filterable
                    :placeholder="$t('cloudflareSite.zonePlaceholder')"
                    :loading="loadingZones"
                    style="width: 100%"
                    @update:model-value="pickZone"
                  >
                    <el-option
                      v-for="z in zoneOptions"
                      :key="z.id"
                      :label="z.name"
                      :value="z.id"
                    />
                  </el-select>
                </el-form-item>

                <!-- "Local service" was a confusing power-user field —
                     the user shouldn't have to type localhost:80 to
                     expose THIS site. We derive it from the site's own
                     port + sslEnabled config and hide it under an
                     Advanced disclosure. -->
                <details class="advanced">
                  <summary>{{ $t('cloudflareSite.advancedLabel') }}</summary>
                  <el-form-item :label="$t('cloudflareSite.localServiceLabel')">
                    <div class="local-service-row">
                      <el-select
                        :model-value="customService ? cf.protocol || 'http' : derivedProtocol"
                        :disabled="!customService"
                        :aria-label="$t('cloudflareSite.localServiceLabel')"
                        style="width: 110px"
                        @update:model-value="(v: 'http' | 'https') => patch({ protocol: v })"
                      >
                        <el-option label="http" value="http" />
                        <el-option label="https" value="https" />
                      </el-select>
                      <el-input
                        :model-value="serviceText"
                        :placeholder="derivedLocalService"
                        clearable
                        @update:model-value="setLocalService"
                        @focus="serviceFocused = true"
                        @blur="serviceFocused = false"
                      />
                    </div>
                    <div class="hint">{{ $t('cloudflareSite.localServiceHint') }}</div>
                  </el-form-item>
                </details>
              </el-form>

              <div v-if="publicUrl" class="public-url">
                <span class="public-label">{{ $t('cloudflareSite.publicUrl') }}:</span>
                <!-- Plain <a target=_blank> is blocked by the Electron
                     setWindowOpenHandler('deny') guard. Route through
                     electronAPI.openExternal so the URL opens in the
                     user's default browser instead of being silently
                     swallowed (incident 2026-05-07). -->
                <a href="#" class="public-link mono" @click.prevent="openPublicUrl">
                  {{ publicUrl }}
                </a>
                <el-button size="small" text @click="copyPublicUrl">
                  <el-icon><DocumentCopy /></el-icon>
                </el-button>
              </div>
          </div>

          <div v-if="hasCloudflareSetup" class="cf-actions">
            <el-button
              :type="enabled && !applied ? 'primary' : 'default'"
              :loading="applying"
              :disabled="!enabled || !canApply"
              @click="applyNow"
            >
              {{ enabled
                  ? (applied ? $t('cloudflareSite.applyAgain') : $t('cloudflareSite.applyNow'))
                  : $t('cloudflareSite.applyNow') }}
            </el-button>
            <el-button v-if="cfHasDefaultZone" size="default" @click="goToCloudflarePage">
              {{ $t('siteEdit.openCloudflare') }}<template v-if="uiMode.isSimple">{{ ' ' + $t('common.inAdvanced') }}</template>
            </el-button>
            <span v-if="applyStatus" class="apply-status" :class="applyStatus.kind">
              {{ applyStatus.message }}
            </span>
          </div>
          <div v-if="hasCloudflareSetup" class="hint" style="margin-top: var(--wdc-space-2)">
            {{ applyBlockedReason || $t('cloudflareSite.applyHint') }}
          </div>
        </div>
      </section>
    </div>
  </el-tab-pane>
</template>

<script setup lang="ts">
import { Link, DocumentCopy } from '@element-plus/icons-vue'
import { computed, ref, watch } from 'vue'
import { useRouter } from 'vue-router'
import { ElMessage } from 'element-plus'
import {
  fetchCloudflareConfig,
  fetchCloudflareZones,
  suggestCloudflareSubdomain,
  cloudflareSync,
} from '../api/daemon'
import type { CloudflareSiteConfig, SiteInfo } from '../api/types'
import { useDaemonStore } from '../stores/daemon'
import { useSiteApplyStore } from '../stores/siteApply'
import { useSitesStore } from '../stores/sites'
import { useUiModeStore } from '../stores/uiMode'
import { useI18n } from 'vue-i18n'

const { t } = useI18n()

const props = defineProps<{
  name: string
  label: string
  site?: SiteInfo | null
  /** Name of the tab the page shows; nothing is fetched before this one has been opened. */
  activeTab?: string
}>()

const emit = defineEmits<{
  (e: 'update:site', site: Partial<SiteInfo>): void
}>()

const router = useRouter()
const uiMode = useUiModeStore()
const daemonStore = useDaemonStore()
const siteApplyStore = useSiteApplyStore()
const sitesStore = useSitesStore()

// ── State ────────────────────────────────────────────────────────────

const zones = ref<Array<{ id: string; name: string }>>([])
const loadingZones = ref(false)
const cfHasAccount = ref(false)
const cfHasTunnel = ref(false)
const cfHasDefaultZone = ref(false)
const metaLoaded = ref(false)
const opened = ref(false)

// The page owns the values: every edit goes straight into its copy of the site.
const cf = computed<Partial<CloudflareSiteConfig>>(() => props.site?.cloudflare ?? {})
function patch(change: Partial<CloudflareSiteConfig>) {
  emit('update:site', { cloudflare: change as CloudflareSiteConfig })
}

const enabled = computed(() => Boolean(cf.value.enabled))

const hasCloudflareSetup = computed(() => cfHasAccount.value && cfHasTunnel.value)

// Zones are loaded late or not at all; the stored one must still show its name.
const zoneOptions = computed(() => {
  const { zoneId, zoneName } = cf.value
  return !zoneId || zones.value.some(z => z.id === zoneId)
    ? zones.value
    : [{ id: zoneId, name: zoneName || zoneId }, ...zones.value]
})
const activeZoneName = computed(() => zones.value.find(z => z.id === cf.value.zoneId)?.name ?? cf.value.zoneName ?? '')
function pickZone(id: string) {
  patch({ zoneId: id, zoneName: zones.value.find(z => z.id === id)?.name ?? '' })
}

// Where the tunnel leads unless the user types another address.
const derivedProtocol = computed<'http' | 'https'>(() => (props.site?.sslEnabled ? 'https' : 'http'))
const derivedLocalService = computed(() => `localhost:${daemonStore.webPorts[derivedProtocol.value]}`)

/**
 * The address the user typed, or empty. Same rule as the daemon: the field used to be stored with
 * the web server's own address filled in, which is no choice of the user.
 */
const customService = computed(() => {
  const service = cf.value.localService ?? ''
  const own = /^(localhost|127\.0\.0\.1|\[::1\])(?::(\d+))?$/i.exec(service.trim())
  const { http, https } = daemonStore.webPorts
  const webServer = [80, 443, http, https, props.site?.httpPort, props.site?.httpsPort]
  return own && webServer.includes(Number(own[2] ?? 80)) ? '' : service
})
// The text while it is being typed: "localhost" on the way to "localhost:3000" is no override yet.
const serviceText = ref('')
const serviceFocused = ref(false)
watch([customService, serviceFocused], () => {
  if (!serviceFocused.value) serviceText.value = customService.value
}, { immediate: true })
function setLocalService(v: string) {
  serviceText.value = v
  patch({ localService: v.trim(), protocol: customService.value ? cf.value.protocol : 'http' })
}

const canApply = computed(() => Boolean(cf.value.subdomain && cf.value.zoneId))

// Says why the apply button is greyed out instead of leaving it unexplained.
const applyBlockedReason = computed(() => {
  if (!enabled.value) return t('cloudflareSite.applyBlockedOff')
  if (!canApply.value) return t('cloudflareSite.applyBlockedMissing')
  return ''
})

const publicUrl = computed(() =>
  cf.value.subdomain && activeZoneName.value ? `https://${cf.value.subdomain}.${activeZoneName.value}` : '')

// "applied" = the fields match what is stored for the site, so the button
// can say "Apply again".
const stored = computed(() => sitesStore.sites.find(s => s.domain === props.site?.domain))
const applied = computed(() => {
  const saved = stored.value?.cloudflare
  return !!saved?.enabled && (['subdomain', 'zoneId', 'localService', 'protocol'] as const)
    .every(k => (saved[k] ?? '') === (cf.value[k] ?? ''))
})

const applying = ref(false)
const suggesting = ref(false)
const applyStatus = ref<{ kind: 'success' | 'error'; message: string } | null>(null)

// ── Load + sync form ────────────────────────────────────────────────

async function loadCfMeta() {
  try {
    const cfg = await fetchCloudflareConfig()
    cfHasAccount.value = Boolean(cfg.accountId && cfg.apiToken)
    cfHasTunnel.value = Boolean(cfg.tunnelId && cfg.tunnelToken)
    cfHasDefaultZone.value = Boolean(cfg.defaultZoneId)
  } catch {
    cfHasAccount.value = false
    cfHasTunnel.value = false
  } finally {
    metaLoaded.value = true
  }
}

async function loadZones() {
  loadingZones.value = true
  try {
    const r = await fetchCloudflareZones()
    if (r.success && Array.isArray(r.result)) {
      zones.value = r.result.map(z => ({ id: z.id, name: z.name }))
      // Default zone if none selected and only one zone exists.
      if (!cf.value.zoneId && zones.value.length === 1) pickZone(zones.value[0]!.id)
    }
  } catch {
    /* daemon offline / no token — surfaced via hasCloudflareSetup */
  } finally {
    loadingZones.value = false
  }
}

// The tab costs the page nothing until it is opened; then the account state is read, and the zones only
// when the tunnel is on for the site and an account with a token exists (without one Cloudflare answers 400).
watch(() => props.activeTab, (tab) => { if (tab === props.name) opened.value = true }, { immediate: true })
watch([opened, enabled], async () => {
  if (!opened.value) return
  if (!metaLoaded.value) await loadCfMeta()
  if (hasCloudflareSetup.value && enabled.value && zones.value.length === 0 && !loadingZones.value) await loadZones()
}, { immediate: true })

// ── Actions ──────────────────────────────────────────────────────────

async function suggest() {
  if (!props.site?.domain) return
  suggesting.value = true
  try {
    const r = await suggestCloudflareSubdomain(props.site.domain)
    if (r?.suggestion) patch({ subdomain: r.suggestion })
  } catch (e) {
    ElMessage.warning(t('toast.suggestSubdomainFailed', { err: e instanceof Error ? e.message : '' }))
  } finally {
    suggesting.value = false
  }
}

function onToggle(v: unknown) {
  patch({ enabled: Boolean(v) })
  // Auto-suggest subdomain on first enable when none stored.
  if (v && !cf.value.subdomain) void suggest()
}

// Saves the tunnel block on top of the stored site, so other unsaved edits on
// the page stay unsaved, then pushes the CNAME and ingress rule to Cloudflare.
async function applyNow() {
  const saved = stored.value
  if (!saved || !canApply.value) return
  applying.value = true
  applyStatus.value = null
  const url = publicUrl.value
  let isSaved = false
  try {
    const cloudflare = { ...cf.value, enabled: true, zoneName: activeZoneName.value } as CloudflareSiteConfig
    await siteApplyStore.track(saved.domain, () => sitesStore.update(saved.domain, { ...saved, cloudflare }))
    isSaved = true
    const sync = await cloudflareSync()
    applyStatus.value = {
      kind: 'success',
      message: t('cloudflareSite.syncedStatus', { n: sync.synced ?? 0, url }),
    }
    ElMessage.success(t('toast.tunnelApplied', { url }))
  } catch (e) {
    const err = e instanceof Error ? e.message : String(e)
    const message = isSaved ? t('cloudflareSite.savedOnly', { err }) : t('toast.applyFailed', { err })
    applyStatus.value = { kind: 'error', message }
    ElMessage.error(message)
  } finally {
    applying.value = false
  }
}

function goToCloudflarePage() {
  uiMode.setUiMode('advanced')
  void router.push('/cloudflare')
}

function openPublicUrl() {
  if (!publicUrl.value) return
  const api = (window as unknown as {
    electronAPI?: { openExternal?: (url: string) => Promise<unknown> }
  }).electronAPI
  if (api?.openExternal) {
    void api.openExternal(publicUrl.value)
  } else {
    window.open(publicUrl.value, '_blank', 'noopener')
  }
}

async function copyPublicUrl() {
  if (!publicUrl.value) return
  try {
    await navigator.clipboard.writeText(publicUrl.value)
    ElMessage.success(t('toast.copied', { url: publicUrl.value }))
  } catch {
    ElMessage.warning(t('toast.clipboardUnavailable', { url: publicUrl.value }))
  }
}
</script>

<style scoped>
.tab-content { padding: 16px 0; }
.edit-card { background: var(--wdc-surface); border: 1px solid var(--wdc-border); border-radius: var(--wdc-radius-lg); margin-bottom: 16px; box-shadow: var(--wdc-shadow-sm); }
.edit-card-header { padding: 14px 18px; border-bottom: 1px solid var(--wdc-border); display: flex; justify-content: space-between; align-items: baseline; background: transparent; border-radius: var(--wdc-radius-lg) var(--wdc-radius-lg) 0 0; }
.edit-card-title { font-weight: 700; color: var(--wdc-text); font-size: 0.95rem; }
.edit-card-hint { font-size: 0.78rem; color: var(--wdc-text-3); }
.edit-card-body { padding: 14px 18px; }
.ssl-toggle-row { display: flex; align-items: center; justify-content: space-between; gap: 16px; padding: 10px 0; border-bottom: 1px solid var(--wdc-border); }
.ssl-toggle-title { font-weight: 600; color: var(--wdc-text); }
.ssl-toggle-desc { font-size: 0.82rem; color: var(--wdc-text-3); margin-top: 2px; }
.cf-config { padding: 14px 0; border-bottom: 1px solid var(--wdc-border); }
.cf-form { max-width: 640px; }
.subdomain-row { display: flex; align-items: center; gap: 8px; }
.subdomain-zone { color: var(--wdc-text-3); font-size: 0.85rem; white-space: nowrap; }
.local-service-row { display: flex; gap: 8px; }
.cf-actions { display: flex; align-items: center; gap: 12px; padding: 10px 0 0; }
.hint { font-size: 0.78rem; color: var(--wdc-text-3); margin-top: 4px; }
.tab-label { display: inline-flex; align-items: center; gap: 6px; }
.public-url { margin: 8px 0 0; font-size: 0.85rem; }
.public-label { color: var(--wdc-text-3); margin-right: 6px; }
.public-link { color: var(--wdc-accent, #5b8cff); text-decoration: none; }
.public-link:hover { text-decoration: underline; }
.mono { font-family: 'Cascadia Code', 'Consolas', monospace; }
.setup-warning { padding: 8px 0; }
.apply-status { font-size: 0.82rem; }
.apply-status.success { color: var(--wdc-status-running); }
.apply-status.error { color: var(--wdc-status-error); }
</style>
