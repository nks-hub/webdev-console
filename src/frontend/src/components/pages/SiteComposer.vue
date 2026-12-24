<template>
  <div class="site-composer">
    <el-alert
      v-if="composerMissing"
      :title="$t('composer.notInstalledTitle')"
      type="warning"
      show-icon
      :closable="false"
      class="composer-alert"
    >
      <p class="banner-description">{{ $t('composer.notInstalledHint') }}</p>
      <el-button size="small" type="primary" @click="router.push('/composer')">{{ $t('sites.composer.openComposerPage') }}</el-button>
    </el-alert>

    <!-- F75: loading skeleton now announces the current operation so users
         during multi-second composer calls (install / outdated fetch) know
         what they're waiting on instead of a silent skeleton. -->
    <div v-if="loading" class="composer-loading">
      <div class="composer-loading-label">
        <el-icon class="is-loading"><Loading /></el-icon>
        <span>{{ currentOperation }}</span>
      </div>
    </div>
    <div v-else-if="running && currentOperation" class="composer-running-banner">
      <el-icon class="is-loading"><Loading /></el-icon>
      <span>{{ currentOperation }}</span>
    </div>

    <!-- Error loading status -->
    <el-alert
      v-else-if="loadError"
      :title="loadError"
      type="error"
      show-icon
      :closable="false"
      class="composer-alert"
    >
      <el-button size="small" @click="loadStatus">{{ $t('common.retry') }}</el-button>
    </el-alert>

    <!-- The site folder itself is missing: nothing to initialise there. -->
    <div v-else-if="status && !status.hasComposerJson && status.docrootMissing" class="composer-empty">
      <el-empty :description="$t('sites.composer.docrootMissing')" />
    </div>

    <!-- No composer.json detected -->
    <div v-else-if="status && !status.hasComposerJson" class="composer-empty">
      <el-empty :description="$t('sites.composer.noProject')">
        <template #default>
          <p class="composer-empty-hint">{{ $t('sites.composer.initHint') }}</p>
          <el-button type="primary" @click="openInitDialog">
            {{ $t('sites.composer.initTitle') }}
          </el-button>
        </template>
      </el-empty>
    </div>

    <!-- Main composer panel -->
    <div v-else-if="status" class="composer-panel">
      <!-- Framework auto-install suggestion banner -->
      <el-alert
        v-if="status.installSuggestion && !isBannerDismissed"
        :title="$t('sites.composer.frameworkDetected', { framework: status.installSuggestion.framework })"
        type="warning"
        show-icon
        :closable="false"
        class="composer-framework-banner"
      >
        <template #default>
          <p class="banner-description">{{ $t('sites.composer.installPrompt') }}</p>
          <div class="banner-actions">
            <el-button type="primary" size="small" :loading="running" @click="runInstall">
              {{ $t('sites.composer.installNow') }}
            </el-button>
            <el-button size="small" @click="dismissBanner">
              {{ $t('sites.composer.dismiss') }}
            </el-button>
          </div>
        </template>
      </el-alert>

      <!-- Status summary -->
      <el-card class="composer-card" shadow="never">
        <template #header>
          <span class="card-title">{{ $t('sites.composer.tabLabel') }}</span>
        </template>

        <div class="status-row">
          <div class="status-item">
            <span class="status-label">composer.json</span>
            <el-tag type="success" size="small">
              <el-icon><Check /></el-icon> {{ $t('sites.composer.present') }}
            </el-tag>
          </div>

          <div class="status-item">
            <span class="status-label">{{ $t('sites.composer.lockStatus') }}</span>
            <el-tag :type="status.hasLock ? 'success' : 'warning'" size="small">
              <el-icon v-if="status.hasLock"><Check /></el-icon>
              <el-icon v-else><Warning /></el-icon>
              {{ $t(status.hasLock ? 'sites.composer.present' : 'sites.composer.missing') }}
            </el-tag>
          </div>

          <div class="status-item">
            <span class="status-label">PHP</span>
            <el-tag v-if="status.phpVersion" type="info" size="small">
              {{ status.phpVersion }}
            </el-tag>
            <span v-else class="status-na">—</span>
          </div>

          <div class="status-item">
            <span class="status-label">{{ $t('sites.composer.packageCount', { count: status.packages.length }) }}</span>
          </div>
        </div>

        <!-- Actions bar — directly below status row -->
        <div class="actions-row">
          <el-button
            type="primary"
            :loading="running"
            @click="runInstall"
          >
            {{ $t('sites.composer.install') }}
          </el-button>

          <el-button
            :loading="running"
            @click="showRequireDialog = true"
          >
            {{ $t('sites.composer.require') }}
          </el-button>

          <el-button
            :loading="diagnosing"
            @click="runDiagnose"
          >
            {{ $t('sites.composer.checkConflicts') }}
          </el-button>

          <el-button
            circle
            :icon="Refresh"
            :loading="loading"
            :title="$t('common.refresh')"
            :aria-label="$t('common.refresh')"
            @click="loadStatus"
          />
        </div>

        <!-- Packages table -->
        <el-table
          v-if="status.packages.length > 0"
          :data="tableRows"
          class="pkg-table"
          size="small"
          style="margin-top: var(--wdc-space-4)"
        >
          <!-- Name -->
          <el-table-column :label="$t('sites.composer.colName')" min-width="260" prop="name" sortable>
            <template #default="{ row }">
              <div class="pkg-name-cell">
                <span
                  class="pkg-outdated-dot"
                  :class="{ 'is-off': !outdatedMap[row.name] }"
                  :title="t('sites.composer.outdatedBadge')"
                />
                <el-popover
                  placement="right"
                  trigger="hover"
                  :show-after="400"
                  :hide-after="200"
                  width="360"
                  @show="loadPackageInfo(row.name)"
                >
                  <template #reference>
                    <span
                      class="pkg-name-link mono"
                      role="link"
                      tabindex="0"
                      :title="t('sites.composer.openOnPackagist', { name: row.name })"
                      @click.stop="openPackagist(row.raw)"
                      @keydown.enter="openPackagist(row.raw)"
                    >{{ row.name }}</span>
                  </template>
                  <div v-if="pkgInfoLoading[row.name]" class="pkg-info-loading">{{ $t('common.loading') }}</div>
                  <div v-else-if="pkgInfoCache[row.name]" class="pkg-info">
                    <div class="pkg-info-header mono">{{ row.name }}</div>
                    <div v-if="pkgInfoCache[row.name].abandoned" class="pkg-abandoned">
                      <el-icon><WarningFilled /></el-icon>
                      {{ abandonedLabel(pkgInfoCache[row.name].abandoned) }}
                    </div>
                    <p class="pkg-desc">{{ pkgInfoCache[row.name].description }}</p>
                    <div class="pkg-stats mono">
                      <span>⭐ {{ pkgInfoCache[row.name].favers }}</span>
                      <span>↓ {{ pkgInfoCache[row.name].downloads }}</span>
                    </div>
                    <div v-if="outdatedMap[row.name]" class="pkg-update-hint">
                      {{ t('sites.composer.updateAvailable', { latest: outdatedMap[row.name].latest }) }}
                    </div>
                    <a
                      v-if="pkgInfoCache[row.name].repository"
                      class="pkg-repo-link"
                      href="#"
                      @click.prevent="openExternal(pkgInfoCache[row.name].repository)"
                    >{{ t('sites.composer.openRepository') }}</a>
                  </div>
                  <div v-else class="pkg-info-loading">—</div>
                </el-popover>
              </div>
            </template>
          </el-table-column>

          <!-- Required constraint -->
          <el-table-column :label="$t('sites.composer.colRequired')" width="160" prop="required" sortable>
            <template #default="{ row }">
              <span class="mono">{{ row.constraint }}</span>
            </template>
          </el-table-column>

          <!-- Installed version -->
          <el-table-column :label="$t('sites.composer.colInstalled')" width="180" prop="installed" sortable>
            <template #default="{ row }">
              <span
                class="mono"
                :class="outdatedMap[row.name] ? 'version-outdated' : ''"
              >{{ versionMap[row.name]?.version ?? '—' }}</span>
            </template>
          </el-table-column>

          <!-- Latest version -->
          <el-table-column :label="$t('sites.composer.colLatest')" width="150" prop="latest" sortable>
            <template #default="{ row }">
              <span class="mono">{{ versionMap[row.name]?.latest ?? '—' }}</span>
              <el-tooltip
                v-if="outdatedMap[row.name] && isMajorJump(row.constraint, outdatedMap[row.name].latest)"
                :content="$t('sites.composer.majorJump')"
                placement="top"
              >
                <el-icon class="major-jump-icon"><Warning /></el-icon>
              </el-tooltip>
            </template>
          </el-table-column>

          <!-- Status -->
          <el-table-column :label="$t('sites.composer.colStatus')" width="120" prop="status" sortable>
            <template #default="{ row }">
              <el-tag
                v-if="pkgInfoCache[row.name]?.abandoned"
                type="danger"
                size="small"
              >{{ $t('sites.composer.statusAbandoned') }}</el-tag>
              <el-tag
                v-else-if="outdatedMap[row.name]"
                type="warning"
                size="small"
              >{{ $t('sites.composer.statusOutdated') }}</el-tag>
              <span v-else-if="!versionMap[row.name]?.version" class="mono">—</span>
              <el-tag
                v-else
                type="success"
                size="small"
              >{{ $t('sites.composer.statusOk') }}</el-tag>
            </template>
          </el-table-column>

          <!-- Actions -->
          <el-table-column :label="$t('common.actions')" width="100" align="right">
            <template #default="{ row }">
              <el-button
                size="small"
                :icon="Delete"
                circle
                type="danger"
                plain
                :title="t('sites.composer.removeTitle')" :aria-label="t('sites.composer.removeTitle')"
                @click="confirmRemove(row.raw)"
              />
            </template>
          </el-table-column>
        </el-table>
      </el-card>

      <!-- Last command output -->
      <el-card v-if="lastResult" class="composer-card composer-output" shadow="never">
        <template #header>
          <div class="output-header">
            <span class="card-title">{{ $t('sites.composer.lastOutput') }}</span>
            <el-tag
              :type="lastResult.exitCode === 0 ? 'success' : 'danger'"
              size="small"
            >
              {{ $t('sites.composer.exitCode') }}: {{ lastResult.exitCode }}
            </el-tag>
          </div>
        </template>

        <el-collapse v-model="outputOpen">
          <el-collapse-item v-if="lastResult.stdout" name="stdout" title="stdout">
            <pre class="output-pre">{{ lastResult.stdout }}</pre>
          </el-collapse-item>
          <el-collapse-item v-if="lastResult.stderr" name="stderr" title="stderr">
            <pre class="output-pre output-pre--err">{{ lastResult.stderr }}</pre>
          </el-collapse-item>
        </el-collapse>
      </el-card>
    </div>

    <!-- Init composer dialog -->
    <el-dialog
      v-model="showInitDialog"
      :title="$t('sites.composer.initTitle')"
      width="440px"
      :close-on-click-modal="!running"
    >
      <el-form label-position="top">
        <el-form-item :label="$t('sites.composer.initName')">
          <el-input v-model="initForm.name" :disabled="running" />
        </el-form-item>
        <el-form-item :label="$t('sites.composer.initDescription')">
          <el-input v-model="initForm.description" :disabled="running" />
        </el-form-item>
        <el-form-item :label="$t('sites.composer.initType')">
          <el-select v-model="initForm.type" :disabled="running" style="width: 100%">
            <el-option label="project" value="project" />
            <el-option label="library" value="library" />
          </el-select>
        </el-form-item>
        <el-form-item :label="$t('sites.composer.initStability')">
          <el-select v-model="initForm.stability" :disabled="running" style="width: 100%">
            <el-option label="stable" value="stable" />
            <el-option label="dev" value="dev" />
          </el-select>
        </el-form-item>
      </el-form>
      <template #footer>
        <el-button @click="showInitDialog = false" :disabled="running">
          {{ $t('common.cancel') }}
        </el-button>
        <el-button type="primary" :loading="running" @click="runInit">
          {{ $t('sites.composer.initTitle') }}
        </el-button>
      </template>
    </el-dialog>

    <!-- Diagnose / conflicts dialog -->
    <el-dialog
      v-model="showDiagnoseDialog"
      :title="$t('sites.composer.conflictsTitle')"
      width="520px"
    >
      <div v-if="diagnoseResult">
        <div v-if="diagnoseResult.errors.length === 0 && diagnoseResult.warnings.length === 0" class="diagnose-ok">
          <el-icon color="var(--el-color-success)"><Check /></el-icon>
          {{ $t('sites.composer.noConflicts') }}
        </div>
        <template v-else>
          <div v-for="e in diagnoseResult.errors" :key="e" class="diagnose-line diagnose-error">
            <el-icon><Warning /></el-icon> {{ e }}
          </div>
          <div v-for="w in diagnoseResult.warnings" :key="w" class="diagnose-line diagnose-warning">
            <el-icon><Warning /></el-icon> {{ w }}
          </div>
        </template>
      </div>
    </el-dialog>

    <!-- Require package dialog -->
    <el-dialog
      v-model="showRequireDialog"
      :title="$t('sites.composer.require')"
      width="480px"
      :close-on-click-modal="!running"
    >
      <el-form @submit.prevent>
        <el-form-item :label="$t('sites.composer.packageName')" @keydown.enter.capture="onPackageEnter">
          <el-autocomplete
            ref="packageInput"
            v-model="requirePackage"
            :fetch-suggestions="searchPackagist"
            :placeholder="$t('sites.composer.packageNameHint')"
            class="pkg-search"
            :disabled="running"
            :debounce="300"
            autofocus
            @select="onSelectPackage"
          >
            <template #default="{ item }">
              <div class="suggestion-row">
                <span class="suggestion-name mono">{{ item.value }}</span>
                <span class="suggestion-desc">{{ item.description?.slice(0, 60) }}</span>
              </div>
            </template>
          </el-autocomplete>
        </el-form-item>
        <el-form-item v-if="availableVersions.length" :label="$t('sites.composer.versionSelectPlaceholder')">
          <el-select
            v-model="selectedVersion"
            size="small"
            :placeholder="$t('sites.composer.versionSelectPlaceholder')"
            style="width: 200px"
          >
            <el-option :label="$t('sites.composer.versionAuto')" value="" />
            <el-option
              v-for="v in availableVersions"
              :key="v"
              :label="v"
              :value="v"
            />
          </el-select>
        </el-form-item>
      </el-form>

      <template #footer>
        <el-button @click="showRequireDialog = false" :disabled="running">
          {{ $t('common.cancel') }}
        </el-button>
        <el-button
          type="primary"
          :loading="running"
          :disabled="!requirePackage.trim()"
          @click="runRequire"
        >
          {{ $t('sites.composer.require') }}
        </el-button>
      </template>
    </el-dialog>
  </div>
</template>

<script setup lang="ts">
import { ref, computed, onMounted, watch } from 'vue'
import { Check, Warning, Refresh, WarningFilled, Delete, Loading } from '@element-plus/icons-vue'
import { ElMessage, ElMessageBox } from 'element-plus'
import { useI18n } from 'vue-i18n'
import { useRouter } from 'vue-router'
import { compareSemver } from '../../utils/semver'
import { composerErrorMessage, isComposerNotInstalled } from '../../utils/composerError'
import { composerStatus, composerInstall, composerRequire, composerRemove, composerOutdated, composerInit, composerDiagnose } from '../../api/daemon'
import type { ComposerStatus, ComposerCommandResult } from '../../api/types'

const props = defineProps<{ domain: string }>()

const { t } = useI18n()
const router = useRouter()

const loading = ref(false)
const loadError = ref<string | null>(null)
const status = ref<ComposerStatus | null>(null)

// F75: label describing the operation currently in flight — displayed
// next to the skeleton while loading and in a slim banner while running.
const currentOperation = ref<string>('')
const running = ref(false)
const lastResult = ref<ComposerCommandResult | null>(null)
const outputOpen = ref<string[]>(['stdout', 'stderr'])

const showRequireDialog = ref(false)
const requirePackage = ref('')
const removing = ref<string | null>(null)

const showInitDialog = ref(false)
const initForm = ref({ name: '', description: '', type: 'project', stability: 'stable' })

const diagnosing = ref(false)
const showDiagnoseDialog = ref(false)
const diagnoseResult = ref<{ warnings: string[]; errors: string[] } | null>(null)

const DISMISS_KEY = computed(() => `wdc-composer-dismiss-${props.domain}`)
const isBannerDismissed = ref(false)

// The daemon answers "outdated" without running anything when composer.phar is not installed, and
// refuses every action with 409 composer_not_installed.
const composerMissing = ref(false)

function reportError(err: unknown): void {
  if (isComposerNotInstalled(err)) composerMissing.value = true
  ElMessage.error(composerErrorMessage(err, t))
}

// Outdated map keyed by package name
const versionMap = ref<Record<string, { version?: string; latest: string; status: string; outdated: boolean }>>({})
// Only genuinely outdated packages
const outdatedMap = computed(() => Object.fromEntries(Object.entries(versionMap.value).filter(([, v]) => v.outdated)))

// Package info cache from packagist.org. `null` means "fetch failed, do not
// retry this session"; a PkgInfo means "loaded successfully".
// Typed as `any` here because the template's v-if narrowing doesn't flow
// through nested property access — tightening to a PkgInfo shape would force
// a wrapping computed/!-assertion on every `pkgInfoCache[row.name].field`
// read for zero runtime benefit.
// eslint-disable-next-line @typescript-eslint/no-explicit-any
const pkgInfoCache = ref<Record<string, any>>({})
const pkgInfoLoading = ref<Record<string, boolean>>({})

// Version picker state
const availableVersions = ref<string[]>([])
const selectedVersion = ref<string>('')

interface TableRow {
  raw: string
  name: string
  constraint: string
}

const tableRows = computed<TableRow[]>(() => {
  if (!status.value) return []
  return status.value.packages.map(pkg => {
    const parts = pkg.split(':')
    return {
      raw: pkg,
      name: parts[0],
      constraint: parts[1] ?? '',
    }
  })
})

function loadDismissState(): void {
  isBannerDismissed.value = localStorage.getItem(DISMISS_KEY.value) === '1'
}

function dismissBanner(): void {
  localStorage.setItem(DISMISS_KEY.value, '1')
  isBannerDismissed.value = true
}

async function loadOutdated(): Promise<void> {
  try {
    const result = await composerOutdated(props.domain)
    const map: typeof versionMap.value = {}
    // `composer show --latest` lists every direct package; only the ones where
    // latest differs from installed (ignoring a leading "v") are outdated.
    const norm = (v?: string | null) => (v ?? '').replace(/^v/i, '')
    for (const entry of result.installed) {
      // Offline, Composer reports no "latest": still show the installed version.
      if (entry.name) {
        map[entry.name] = {
          version: entry.version ?? undefined,
          latest: entry.latest ?? '',
          status: entry.latestStatus ?? '',
          outdated: !!entry.latest && entry.latestStatus !== 'up-to-date' && norm(entry.version) !== norm(entry.latest),
        }
      }
    }
    versionMap.value = map
    composerMissing.value = result.composerAvailable === false
  } catch {
    // Non-critical — silently ignore
  }
}

async function loadStatus(): Promise<void> {
  loading.value = true
  loadError.value = null
  currentOperation.value = t('sites.composer.loadingStatus')
  try {
    status.value = await composerStatus(props.domain)
    composerMissing.value = status.value.composerAvailable === false
    // Nothing to compare in a folder without composer.json.
    if (status.value.hasComposerJson) {
      currentOperation.value = t('sites.composer.checkingOutdated')
      await loadOutdated()
    }
  } catch (err: unknown) {
    loadError.value = err instanceof Error ? err.message : String(err)
  } finally {
    loading.value = false
    currentOperation.value = ''
  }
}

async function loadPackageInfo(name: string): Promise<void> {
  if (pkgInfoCache.value[name] !== undefined || pkgInfoLoading.value[name]) return
  pkgInfoLoading.value[name] = true
  try {
    const r = await fetch(`https://packagist.org/packages/${name}.json`)
    if (r.ok) {
      const d = await r.json()
      pkgInfoCache.value[name] = {
        description: d.package?.description ?? null,
        abandoned: d.package?.abandoned ?? null,
        favers: d.package?.favers ?? 0,
        downloads: d.package?.downloads?.total ?? 0,
        repository: d.package?.repository ?? null,
      }
    } else {
      pkgInfoCache.value[name] = null
    }
  } catch {
    pkgInfoCache.value[name] = null
  } finally {
    pkgInfoLoading.value[name] = false
  }
}

function abandonedLabel(v: boolean | string): string {
  if (v === true) return t('sites.composer.abandoned')
  if (typeof v === 'string') return t('sites.composer.abandonedReplacedBy', { name: v })
  return t('sites.composer.abandoned')
}

interface PackagistSuggestion {
  value: string
  description?: string
  downloads?: number
  favers?: number
}
interface PackagistHit {
  name: string
  description?: string
  downloads?: number
  favers?: number
}

async function searchPackagist(query: string, cb: (items: PackagistSuggestion[]) => void): Promise<void> {
  if (!query || query.length < 2) { cb([]); return }
  try {
    const r = await fetch(`https://packagist.org/search.json?q=${encodeURIComponent(query)}&per_page=10`)
    if (r.ok) {
      const d: { results?: PackagistHit[] } = await r.json()
      cb((d.results ?? []).map(p => ({
        value: p.name,
        description: p.description,
        downloads: p.downloads,
        favers: p.favers,
      })))
      return
    }
  } catch { /* silent */ }
  cb([])
}

const packageInput = ref<{ activated: boolean; highlightedIndex: number }>()

/** Enter takes the highlighted suggestion; only without one it installs what is typed. */
function onPackageEnter(e: KeyboardEvent): void {
  if (e.isComposing) return
  if (packageInput.value?.activated && packageInput.value.highlightedIndex >= 0) return
  void runRequire()
}

// The offered versions belong to the package they were read for.
watch(requirePackage, (name) => {
  if (name === versionsOf) return
  availableVersions.value = []
  selectedVersion.value = ''
})
let versionsOf = ''

async function onSelectPackage(item: PackagistSuggestion): Promise<void> {
  versionsOf = item.value
  requirePackage.value = item.value
  availableVersions.value = []
  selectedVersion.value = ''
  try {
    const r = await fetch(`https://packagist.org/packages/${item.value}.json`)
    if (r.ok) {
      const d = await r.json()
      const versions = Object.keys(d.package?.versions || {})
        // Stable tags only, "v3.7.0" and "3.7.0" alike; branches read "3.x-dev".
        .filter(v => /^v?\d+(\.\d+)*(-?(p|pl|patch)\d*)?$/i.test(v))
        .sort((a, b) => compareSemver(b.replace(/^v/i, ''), a.replace(/^v/i, '')))
        .slice(0, 8)
      if (requirePackage.value !== item.value) return
      availableVersions.value = versions
      selectedVersion.value = versions[0] ?? ''
    }
  } catch { /* silent */ }
}

function openExternal(url: string): void {
  if (window.electronAPI?.openExternal) {
    ;window.electronAPI.openExternal(url)
  } else {
    window.open(url, '_blank')
  }
}

async function runInstall(): Promise<void> {
  try {
    await ElMessageBox.confirm(
      t('sites.composer.install'),
      { type: 'info', confirmButtonText: t('common.apply'), cancelButtonText: t('common.cancel') }
    )
  } catch {
    return
  }

  running.value = true
  currentOperation.value = t('sites.composer.installing')
  try {
    const result = await composerInstall(props.domain)
    lastResult.value = result
    outputOpen.value = result.exitCode !== 0 ? ['stdout', 'stderr'] : ['stdout']
    if (result.exitCode === 0) {
      ElMessage.success(t('sites.composer.success'))
      dismissBanner()
      await loadStatus()
    } else {
      ElMessage.error(t('sites.composer.failed', { code: result.exitCode }))
    }
  } catch (err: unknown) {
    reportError(err)
  } finally {
    running.value = false
    currentOperation.value = ''
  }
}

async function runRequire(): Promise<void> {
  const basePkg = requirePackage.value.trim()
  if (!basePkg || running.value) return

  const pkg = selectedVersion.value
    ? `${basePkg}:^${selectedVersion.value}`
    : basePkg

  running.value = true
  try {
    const result = await composerRequire(props.domain, pkg)
    lastResult.value = result
    outputOpen.value = result.exitCode !== 0 ? ['stdout', 'stderr'] : ['stdout']
    if (result.exitCode === 0) {
      ElMessage.success(t('sites.composer.success'))
      showRequireDialog.value = false
      requirePackage.value = ''
      availableVersions.value = []
      selectedVersion.value = ''
      await loadStatus()
    } else {
      ElMessage.error(t('sites.composer.failed', { code: result.exitCode }))
    }
  } catch (err: unknown) {
    reportError(err)
  } finally {
    running.value = false
  }
}

function openPackagist(pkg: string): void {
  const name = pkg.split(':')[0]
  const url = `https://packagist.org/packages/${name}`
  openExternal(url)
}

async function confirmRemove(pkg: string): Promise<void> {
  const name = pkg.split(':')[0]
  try {
    await ElMessageBox.confirm(
      t('sites.composer.removeConfirm', { name }),
      t('sites.composer.removeTitle'),
      { type: 'warning', confirmButtonText: t('common.delete'), confirmButtonClass: 'el-button--danger' }
    )
  } catch {
    return
  }
  removing.value = name
  try {
    const result = await composerRemove(props.domain, name)
    lastResult.value = result
    outputOpen.value = result.exitCode !== 0 ? ['stdout', 'stderr'] : ['stdout']
    if (result.exitCode === 0) {
      ElMessage.success(t('sites.composer.removed', { name }))
      await loadStatus()
    } else {
      ElMessage.error(t('sites.composer.failed', { code: result.exitCode }))
    }
  } catch (err: unknown) {
    reportError(err)
  } finally {
    removing.value = null
  }
}

function openInitDialog(): void {
  initForm.value = {
    name: `local/${props.domain.replace(/\./g, '-')}`,
    description: '',
    type: 'project',
    stability: 'stable',
  }
  showInitDialog.value = true
}

async function runInit(): Promise<void> {
  running.value = true
  try {
    const result = await composerInit(props.domain, { ...initForm.value })
    lastResult.value = result
    outputOpen.value = result.exitCode !== 0 ? ['stdout', 'stderr'] : ['stdout']
    if (result.exitCode === 0) {
      ElMessage.success(t('sites.composer.success'))
      showInitDialog.value = false
      await loadStatus()
    } else {
      ElMessage.error(t('sites.composer.failed', { code: result.exitCode }))
    }
  } catch (err: unknown) {
    reportError(err)
  } finally {
    running.value = false
  }
}

async function runDiagnose(): Promise<void> {
  diagnosing.value = true
  try {
    diagnoseResult.value = await composerDiagnose(props.domain)
    showDiagnoseDialog.value = true
  } catch (err: unknown) {
    reportError(err)
  } finally {
    diagnosing.value = false
  }
}

function isMajorJump(requiredConstraint: string, latest: string | null): boolean {
  if (!latest) return false
  const reqMajor = parseInt(requiredConstraint.replace(/[\^~><=]/g, '').split('.')[0], 10)
  const latestMajor = parseInt(latest.split('.')[0], 10)
  return Number.isFinite(reqMajor) && Number.isFinite(latestMajor) && latestMajor > reqMajor
}

onMounted(() => {
  loadDismissState()
  loadStatus()
})
</script>

<style scoped>
.site-composer {
  padding: 0;
}

.composer-loading {
  padding: var(--wdc-space-7) var(--wdc-space-5);
  text-align: center;
  color: var(--el-text-color-secondary);
}
.composer-loading-label {
  display: inline-flex;
  align-items: center;
  gap: var(--wdc-space-2-5);
  font-size: 14px;
}
.composer-loading-label .el-icon {
  font-size: 16px;
}

.composer-alert {
  margin-bottom: var(--wdc-space-4);
}

.composer-empty {
  padding: var(--wdc-space-6-5) 0;
  text-align: center;
}

.composer-empty-hint {
  color: var(--el-text-color-secondary);
  margin: var(--wdc-space-2) 0;
  font-size: 13px;
}

.composer-init-cmd {
  font-family: monospace;
  font-size: 13px;
}

.composer-panel {
  display: flex;
  flex-direction: column;
  gap: var(--wdc-space-4);
}

.composer-card {
  border-radius: var(--wdc-radius-sm);
}

.card-title {
  font-weight: 600;
  font-size: 14px;
}

.status-row {
  display: flex;
  flex-wrap: wrap;
  gap: var(--wdc-space-4);
  align-items: center;
  margin-bottom: var(--wdc-space-3);
}

.status-item {
  display: flex;
  align-items: center;
  gap: var(--wdc-space-2);
}

.status-label {
  font-size: 13px;
  color: var(--el-text-color-secondary);
}

.status-na {
  color: var(--el-text-color-placeholder);
}

.actions-row {
  display: flex;
  gap: var(--wdc-space-2);
  align-items: center;
  margin-bottom: var(--wdc-space-1);
}

/* Package table */
.pkg-table :deep(.el-table__row) {
  cursor: default;
}

.pkg-name-cell {
  display: flex;
  align-items: center;
  gap: var(--wdc-space-1-5);
}

.pkg-outdated-dot {
  width: 6px;
  height: 6px;
  border-radius: 50%;
  background: var(--el-color-warning);
  flex-shrink: 0;
}

/* Keeps the name column aligned for rows without the dot. */
.pkg-outdated-dot.is-off {
  visibility: hidden;
}

.pkg-name-link {
  cursor: pointer;
  color: var(--el-color-primary);
  font-size: 12px;
}

.pkg-name-link:hover {
  text-decoration: underline;
}

.version-outdated {
  color: var(--el-color-warning);
}

.output-header {
  display: flex;
  align-items: center;
  gap: var(--wdc-space-3);
}

.output-pre {
  font-family: 'JetBrains Mono', monospace;
  font-size: 12px;
  white-space: pre-wrap;
  word-break: break-all;
  background: var(--wdc-surface-2);
  border: 1px solid var(--wdc-border);
  border-radius: var(--wdc-radius);
  padding: var(--wdc-space-3-5) var(--wdc-space-4);
  margin: 0;
  max-height: 300px;
  overflow-y: auto;
  line-height: 1.55;
  box-shadow: var(--wdc-shadow-sm);
}

.output-pre--err {
  background: var(--el-color-danger-light-9);
  color: var(--el-color-danger);
}

.composer-framework-banner {
  align-items: flex-start;
}

.banner-description {
  margin: 0 0 var(--wdc-space-2);
  font-size: 13px;
  color: var(--el-text-color-regular);
}

.banner-actions {
  display: flex;
  gap: var(--wdc-space-2);
}

/* Package info popover */
.pkg-info-loading {
  font-size: 13px;
  color: var(--el-text-color-secondary);
  padding: var(--wdc-space-1) 0;
}

.pkg-info {
  display: flex;
  flex-direction: column;
  gap: var(--wdc-space-1-5);
}

.pkg-info-header {
  font-size: 13px;
  font-weight: 600;
  color: var(--el-text-color-primary);
  word-break: break-all;
}

.pkg-abandoned {
  display: flex;
  align-items: center;
  gap: var(--wdc-space-1-5);
  font-size: 12px;
  color: var(--el-color-danger);
}

.pkg-desc {
  margin: 0;
  font-size: 12px;
  color: var(--el-text-color-regular);
  line-height: 1.5;
}

.pkg-stats {
  display: flex;
  gap: var(--wdc-space-3);
  font-size: 12px;
  color: var(--el-text-color-secondary);
}

.pkg-update-hint {
  font-size: 12px;
  color: var(--el-color-warning);
  font-weight: 500;
}

.pkg-repo-link {
  font-size: 12px;
  color: var(--el-color-primary);
  text-decoration: none;
}

.pkg-repo-link:hover {
  text-decoration: underline;
}

/* Autocomplete */
.pkg-search {
  width: 100%;
}

.suggestion-row {
  display: flex;
  flex-direction: column;
  gap: var(--wdc-space-0-5);
  padding: var(--wdc-space-0-5) 0;
}

.suggestion-name {
  font-size: 13px;
  font-weight: 500;
  color: var(--el-text-color-primary);
}

.suggestion-desc {
  font-size: 11px;
  color: var(--el-text-color-secondary);
  white-space: nowrap;
  overflow: hidden;
  text-overflow: ellipsis;
}

.mono {
  font-family: monospace;
}

.major-jump-icon {
  color: var(--el-color-warning);
  margin-left: var(--wdc-space-1);
  vertical-align: middle;
}

.diagnose-ok {
  display: flex;
  align-items: center;
  gap: var(--wdc-space-2);
  font-size: 14px;
  color: var(--el-color-success);
  padding: var(--wdc-space-2) 0;
}

.diagnose-line {
  display: flex;
  align-items: flex-start;
  gap: var(--wdc-space-1-5);
  font-size: 13px;
  padding: var(--wdc-space-1) 0;
  line-height: 1.4;
}

.diagnose-error {
  color: var(--el-color-danger);
}

.diagnose-warning {
  color: var(--el-color-warning);
}
</style>
