<template>
  <div class="site-tab">
    <!-- Loading state -->
    <div v-if="loading" class="site-tab-loading">
      <el-icon class="is-loading"><Loading /></el-icon>
      <span>{{ t('deploy.loading') }}</span>
    </div>

    <!-- Empty state: no host in the settings and nothing deployed yet. -->
    <div v-else-if="!hasConfig && !wizardOpen" class="site-tab-empty">
      <h3>{{ t('deploy.empty.title', { domain }) }}</h3>
      <p class="muted">{{ t('deploy.empty.description') }}</p>
      <ul class="site-tab-points">
        <li>{{ t('deploy.empty.bullets.zeroDowntime') }}</li>
        <li>{{ t('deploy.empty.bullets.autoRollback') }}</li>
        <li>{{ t('deploy.empty.bullets.multiHost') }}</li>
      </ul>
      <div class="site-tab-actions">
        <el-button type="primary" size="large" @click="wizardOpen = true">
          {{ t('deploy.empty.startWizard') }}
        </el-button>
      </div>
    </div>

    <DeploySetupWizard
      v-else-if="wizardOpen"
      :saving="wizardSaving"
      @done="onWizardDone"
      @cancel="wizardOpen = false"
    />

    <!-- Main view: Deploy + Settings sub-tabs -->
    <el-tabs
      v-else
      v-model="activeTab"
      class="deploy-sub-tabs"
    >
      <el-tab-pane name="deploy" :label="t('deploy.subTabs.deploy')">
        <DeployCommandCenter
          :domain="domain"
          :hosts="hosts"
          :history="history"
          :diff="diff"
          :checks="checks"
          :checks-loading="checksLoading"
          @rerun-preflight="rerunPreflight"
          @refresh-history="refreshHistory"
        />
      </el-tab-pane>

      <el-tab-pane name="releases" :label="t('deploy.subTabs.releases')">
        <DeployReleasesTable :domain="domain" :entries="history" @refresh="refreshHistory" />
      </el-tab-pane>

      <el-tab-pane name="groups" :label="t('deploy.subTabs.groups')">
        <DeployGroupHistoryTable :domain="domain" />
      </el-tab-pane>

      <el-tab-pane name="settings" :label="t('deploy.subTabs.settings')">
        <DeploySettingsPanel :domain="domain" />
      </el-tab-pane>
    </el-tabs>
  </div>
</template>

<script setup lang="ts">
import { onMounted, ref } from 'vue'
import { useI18n } from 'vue-i18n'
import { Loading } from '@element-plus/icons-vue'
import { ElMessage } from 'element-plus'
import { useDeployStore } from '../../stores/deploy'
import { useDeploySettingsStore } from '../../stores/deploySettings'

const { t } = useI18n()
import DeploySetupWizard from './DeploySetupWizard.vue'
import DeployCommandCenter from './DeployCommandCenter.vue'
import DeploySettingsPanel from './DeploySettingsPanel.vue'
import DeployGroupHistoryTable from './DeployGroupHistoryTable.vue'
import DeployReleasesTable from './DeployReleasesTable.vue'
import type { DeployHistoryEntryDto, DeployHostConfig } from '../../api/deploy'
import type { DeployDiff } from './DiffSummary.vue'
import type { PreflightCheck } from './PreflightChecklist.vue'

const props = defineProps<{ domain: string }>()

const deployStore = useDeployStore()
const settingsStore = useDeploySettingsStore()
const loading = ref(true)
const hasConfig = ref(false)
const wizardOpen = ref(false)
const wizardSaving = ref(false)

// Default tab is "deploy" to preserve existing UX
const activeTab = ref<'deploy' | 'releases' | 'groups' | 'settings'>('deploy')

const hosts = ref<string[]>([])
const history = ref<DeployHistoryEntryDto[]>([])
const diff = ref<DeployDiff | null>(null)
const checks = ref<PreflightCheck[]>([
  { name: 'git_status', state: 'pending', message: t('deploy.preflight.checks.git_status') },
  { name: 'php_lint', state: 'pending', message: t('deploy.preflight.checks.php_lint') },
  { name: 'di_container', state: 'pending', message: t('deploy.preflight.checks.di_container') },
  { name: 'schema_validate', state: 'pending', message: t('deploy.preflight.checks.schema_validate') },
  { name: 'manifest_check', state: 'pending', message: t('deploy.preflight.checks.manifest_check') },
])
const checksLoading = ref(false)

onMounted(async () => {
  await refreshAll()
})

async function refreshAll(): Promise<void> {
  loading.value = true
  try {
    const [entries, settings] = await Promise.all([
      deployStore.refreshHistory(props.domain, 50),
      settingsStore.loadForDomain(props.domain),
    ])
    history.value = entries
    // A manual snapshot is recorded in the history too, under a host that need not exist.
    const deployedTo = entries.filter(e => e.backendId !== 'manual-snapshot').map(e => e.host)
    hosts.value = Array.from(new Set([...settings.hosts.map(h => h.name), ...deployedTo]))
    hasConfig.value = entries.length > 0 || hosts.value.length > 0
  } catch (e) {
    // 404 is the empty-state path, NOT an error worth toasting. Same when the
    // entire deploy subsystem is disabled
    // (Phase 7.1a `deploy.enabled=false` → middleware 404s plugin routes).
    // Both cases land in the empty-state UI which has its own CTA.
    const msg = (e as Error).message
    if (msg.includes('HTTP 404') || msg.includes('deploy_disabled')) {
      hasConfig.value = false
    } else {
      ElMessage.warning(t('deploy.errors.loadFailed', { error: msg }))
    }
  } finally {
    loading.value = false
  }
}

async function refreshHistory(): Promise<void> {
  history.value = await deployStore.refreshHistory(props.domain, 50)
}

function rerunPreflight(): void {
  ElMessage.info(t('deploy.placeholders.preflightRerun'))
}

async function onWizardDone(host: DeployHostConfig, keepReleases: number): Promise<void> {
  wizardSaving.value = true
  try {
    const settings = await settingsStore.loadForDomain(props.domain)
    await settingsStore.save(props.domain, {
      ...settings,
      hosts: [...settings.hosts.filter(h => h.name !== host.name), host],
      advanced: { ...settings.advanced, keepReleases },
    })
  } catch (e) {
    // Keep the wizard open: the filled-in form must survive a failed save.
    ElMessage.error((e as Error).message === 'LOAD_FAILED'
      ? t('deploySettings.saveBlockedLoadFailed')
      : t('toast.saveFailed', { err: (e as Error).message }))
    return
  } finally {
    wizardSaving.value = false
  }
  ElMessage.success(t('deploySettings.saveSuccess'))
  wizardOpen.value = false
  await refreshAll()
}
</script>

<style scoped>
.site-tab { display: flex; flex-direction: column; gap: 24px; }
.site-tab-loading { display: flex; align-items: center; gap: 8px; padding: 32px; color: var(--el-text-color-secondary); }
.site-tab-empty { max-width: 640px; display: flex; flex-direction: column; gap: 12px; }
.site-tab-empty h3 { margin: 0; }
.site-tab-points { display: flex; flex-direction: column; gap: 6px; padding-left: 20px; }
.site-tab-actions { display: flex; gap: 12px; margin-top: 8px; }
.site-tab-foot { display: flex; align-items: center; gap: 6px; color: var(--el-text-color-secondary); font-size: 13px; }
.muted { color: var(--el-text-color-secondary); }
.mono { font-family: ui-monospace, 'JetBrains Mono', Consolas, monospace; }

.deploy-sub-tabs :deep(.el-tabs__content) {
  padding: var(--wdc-space-4) 0 0;
}
</style>
