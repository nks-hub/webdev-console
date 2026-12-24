<template>
  <div v-if="changes || error" class="diff">
    <h4 class="diff-title">{{ t('deploy.diff.title') }}</h4>
    <div v-if="!changes" class="diff-empty">
      <el-icon><WarningFilled /></el-icon>
      <span>{{ t('deploy.diff.failed', { error }) }}</span>
    </div>
    <div v-else-if="!changes.known || isEmpty" class="diff-empty">
      <el-icon><InfoFilled /></el-icon>
      <span>{{ changes.known ? t('deploy.diff.nothing') : t(`deploy.diff.unknown.${changes.reason}`, { branch: changes.branch }) }}</span>
    </div>
    <div v-else class="diff-rows">
      <div class="diff-row">
        <span class="muted">{{ t('deploy.diff.commits') }}</span>
        <span class="mono">{{ changes.commits.length }}</span>
        <span v-if="changes.branch" class="muted">{{ t('deploy.diff.onBranch', { branch: changes.branch }) }}</span>
      </div>
      <div class="diff-row">
        <span class="muted">{{ t('deploy.diff.files') }}</span>
        <span>{{ t('deploy.diff.filesValue', { added: changes.filesAdded, modified: changes.filesModified, removed: changes.filesRemoved }) }}</span>
      </div>
      <div v-if="changes.uncommitted > 0" class="diff-row diff-row--warn">
        <el-icon><WarningFilled /></el-icon>
        <span>{{ t('deploy.diff.uncommitted', { n: changes.uncommitted }, changes.uncommitted) }}</span>
      </div>
      <div v-if="changes.composerLockChanged" class="diff-row diff-row--warn">
        <el-icon><WarningFilled /></el-icon>
        <span>{{ t('deploy.diff.composerChanged') }}</span>
      </div>
      <details v-if="changes.commits.length" class="diff-commits">
        <summary>{{ t('deploy.diff.showCommits') }}</summary>
        <ul class="diff-commit-list">
          <li v-for="c in changes.commits" :key="c.sha" class="diff-commit-row">
            <code class="mono">{{ c.sha.slice(0, 7) }}</code>
            <span>{{ c.message }}</span>
            <span class="muted">{{ c.author }}</span>
          </li>
        </ul>
      </details>
    </div>
  </div>
</template>

<script setup lang="ts">
import { computed } from 'vue'
import { useI18n } from 'vue-i18n'
import { InfoFilled, WarningFilled } from '@element-plus/icons-vue'
import type { DeployChanges } from '../../api/deploy'

const { t } = useI18n()

const props = defineProps<{ changes: DeployChanges | null; error?: string }>()

const isEmpty = computed(() => {
  const c = props.changes
  return !c || (c.commits.length === 0 && c.filesAdded + c.filesModified + c.filesRemoved === 0)
})
</script>

<style scoped>
.diff { display: flex; flex-direction: column; gap: 8px; }
.diff-title { margin: 0; font-size: 13px; color: var(--el-text-color-regular); }
.diff-empty { display: flex; align-items: center; gap: 8px; color: var(--el-text-color-secondary); font-size: 13px; }
.diff-rows { display: flex; flex-direction: column; gap: 6px; font-size: 13px; }
.diff-row { display: flex; align-items: center; gap: 8px; }
.diff-row--warn { color: var(--el-color-warning); }
.muted { color: var(--el-text-color-secondary); }
.mono { font-family: ui-monospace, 'JetBrains Mono', Consolas, monospace; }
.diff-commits summary { cursor: pointer; color: var(--el-color-primary); font-size: 12px; }
.diff-commit-list { list-style: none; padding: 0; margin: 6px 0 0 0; display: flex; flex-direction: column; gap: 4px; max-height: 260px; overflow-y: auto; }
.diff-commit-row { display: grid; grid-template-columns: 60px minmax(0, 1fr) auto; gap: 8px; font-size: 12px; overflow-wrap: anywhere; }
</style>
