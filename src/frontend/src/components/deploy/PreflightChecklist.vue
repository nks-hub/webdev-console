<template>
  <div class="preflight">
    <h4 class="preflight-title">
      {{ t('deploy.preflight.title') }}
      <el-button size="small" plain :loading="loading" @click="$emit('run')">
        {{ checks ? t('deploy.preflight.rerun') : t('deploy.preflight.run') }}
      </el-button>
    </h4>
    <p v-if="!checks && !error" class="preflight-msg">{{ t('deploy.preflight.lead') }}</p>
    <p v-if="error" class="preflight-msg preflight-msg--error" role="alert">{{ t('deploy.preflight.failed', { error }) }}</p>
    <p v-if="checks && branch" class="preflight-msg">{{ t('deploy.preflight.folderOnly', { branch }) }}</p>
    <ul v-if="checks" class="preflight-list" role="list">
      <li
        v-for="check in checks"
        :key="check.name"
        :class="['preflight-row', `preflight-row--${check.state}`]"
      >
        <span class="preflight-icon" role="img" :aria-label="t(`deploy.preflight.states.${check.state}`)">
          <el-icon v-if="check.state === 'pass'"><CircleCheck /></el-icon>
          <el-icon v-else-if="check.state === 'fail'"><CircleClose /></el-icon>
          <el-icon v-else-if="check.state === 'warn'"><WarningFilled /></el-icon>
          <span v-else class="preflight-pending-dot" />
        </span>
        <span class="preflight-name">{{ t(`deploy.preflight.checks.${check.name}`) }}</span>
        <span class="preflight-msg">{{ t(`deploy.preflight.results.${check.code}`, { n: check.count }, check.count) }}</span>
        <details v-if="check.output" class="preflight-output">
          <summary>{{ t('deploy.preflight.output') }}</summary>
          <pre class="mono" tabindex="0">{{ check.output }}</pre>
        </details>
      </li>
    </ul>
  </div>
</template>

<script setup lang="ts">
import { useI18n } from 'vue-i18n'
import { CircleCheck, CircleClose, WarningFilled } from '@element-plus/icons-vue'
import type { DeployCheck } from '../../api/deploy'

const { t } = useI18n()

defineProps<{
  /** Null until the user starts the checks. */
  checks: DeployCheck[] | null
  /** Branch the host deploys instead of the checked folder. */
  branch?: string | null
  loading?: boolean
  error?: string
}>()

defineEmits<{ run: [] }>()
</script>

<style scoped>
.preflight { display: flex; flex-direction: column; gap: 8px; }
.preflight-title {
  display: flex; align-items: center; justify-content: space-between;
  margin: 0; font-size: 13px; color: var(--el-text-color-regular);
}
.preflight-list { list-style: none; padding: 0; margin: 0; display: flex; flex-direction: column; gap: 4px; }
.preflight-row {
  display: grid; grid-template-columns: 24px minmax(120px, auto) minmax(0, 1fr); gap: 4px 10px;
  align-items: center; padding: 5px 8px;
  font-size: 13px;
}
.preflight-row--skip { color: var(--el-text-color-secondary); }
.preflight-row--pass .preflight-icon { color: var(--el-color-success); }
.preflight-row--warn .preflight-icon { color: var(--el-color-warning); }
.preflight-row--fail .preflight-icon { color: var(--el-color-danger); }
.preflight-pending-dot { display: inline-block; width: 7px; height: 7px; border-radius: 50%; background: var(--el-border-color); }
.preflight-name { font-weight: 600; }
.preflight-msg { margin: 0; color: var(--el-text-color-secondary); font-size: 12px; }
.preflight-msg.preflight-msg--error { color: var(--el-color-danger); }
.preflight-output { grid-column: 2 / -1; font-size: 12px; }
.preflight-output summary { cursor: pointer; color: var(--el-color-primary); }
.preflight-output pre { margin: 4px 0 0; max-height: 220px; overflow: auto; white-space: pre-wrap; overflow-wrap: anywhere; }
.mono { font-family: ui-monospace, 'JetBrains Mono', Consolas, monospace; }
</style>
