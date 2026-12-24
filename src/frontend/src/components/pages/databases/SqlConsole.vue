<template>
  <div class="sql-console">
    <div class="console-toolbar">
      <span class="toolbar-title">
        <el-icon><Operation /></el-icon>
        <span>{{ t('databases.console.title') }}</span>
        <el-tag size="small" type="info" effect="plain" class="db-tag">{{ database || t('databases.console.noDb') }}</el-tag>
      </span>
      <div class="toolbar-actions">
        <el-button size="small" type="primary" :loading="running" :disabled="!database || !sql.trim()" @click="run">
          <el-icon><VideoPlay /></el-icon>
          <span style="margin-left: var(--wdc-space-1)">{{ t('databases.console.execute') }}</span>
          <span class="kbd">Ctrl+↵</span>
        </el-button>
        <el-button
          size="small"
          :disabled="running"
          :aria-label="t('databases.console.clearSql')"
          :title="t('databases.console.clearSql')"
          @click="clearSql"
        >
          <el-icon><Delete /></el-icon>
        </el-button>
        <el-dropdown size="small" trigger="click" @command="loadHistory">
          <el-button size="small" :disabled="history.length === 0">
            <el-icon><Clock /></el-icon>
            <span style="margin-left: var(--wdc-space-1)">{{ t('databases.console.history', { count: history.length }) }}</span>
          </el-button>
          <template #dropdown>
            <el-dropdown-menu>
              <el-dropdown-item v-for="(h, i) in history" :key="i" :command="i">
                <span class="mono history-item">{{ truncate(h, 80) }}</span>
              </el-dropdown-item>
              <el-dropdown-item v-if="history.length > 0" divided command="-1">
                <el-icon><Delete /></el-icon>
                <span style="margin-left: var(--wdc-space-1)">{{ t('databases.console.clearHistory') }}</span>
              </el-dropdown-item>
            </el-dropdown-menu>
          </template>
        </el-dropdown>
      </div>
    </div>

    <div class="console-editor">
      <MonacoEditor
        v-model="sql"
        language="sql"
        height="100%"
        @ready="onEditorReady"
      />
    </div>

    <div class="console-results">
      <el-alert v-if="error" type="error" :title="error" :closable="false" show-icon />

      <el-alert
        v-if="resultDatabase && resultDatabase !== database && (error || results.length > 0)"
        type="info"
        :title="t('databases.console.resultFrom', { db: resultDatabase })"
        :closable="false"
        show-icon
      />

      <div v-if="!error && results.length === 0 && !running" class="results-empty">
        <span>{{ t('databases.console.runHint') }}</span>
      </div>

      <el-tabs v-else-if="!error" v-model="activeResult" class="result-tabs" type="card">
        <el-tab-pane
          v-for="(r, i) in results"
          :key="i"
          :name="String(i)"
        >
          <template #label>
            <span class="result-label">
              <el-icon v-if="r.columns.length > 0"><Grid /></el-icon>
              <el-icon v-else><Check /></el-icon>
              <span>{{ resultLabel(r, i) }}</span>
            </span>
          </template>
          <div class="result-meta">
            <span class="meta-stmt mono">{{ r.statementText }}</span>
            <span class="meta-stat">{{ t('databases.console.rowsCount', { n: r.rows.length }) }}</span>
            <span class="meta-stat" v-if="r.rowsAffected > 0">{{ t('databases.console.affected', { count: r.rowsAffected }, r.rowsAffected) }}</span>
            <span class="meta-stat">{{ r.executionTimeMs }} ms</span>
            <span v-if="r.truncated" class="meta-cut">{{ t('databases.console.truncated', { n: truncatedAt }) }}</span>
          </div>
          <el-table
            v-if="r.columns.length > 0"
            :data="rowsForResult(r)"
            size="small"
            stripe
            border
            height="100%"
          >
            <el-table-column
              v-for="(col, ci) in r.columns"
              :key="ci"
              :prop="String(ci)"
              :label="col.name"
              min-width="120"
              show-overflow-tooltip
            >
              <template #header>
                <div class="col-header">
                  <span class="col-name">{{ col.name }}</span>
                  <span class="col-type">{{ col.type }}</span>
                </div>
              </template>
              <template #default="{ row }">
                <span v-if="row[ci] === null" class="cell-null">NULL</span>
                <span v-else class="cell-value">{{ row[ci] }}</span>
              </template>
            </el-table-column>
          </el-table>
          <div v-else class="result-affected">
            <el-icon><Check /></el-icon>
            <span>{{ t('databases.console.affected', { count: r.rowsAffected }, r.rowsAffected) }}</span>
          </div>
        </el-tab-pane>
      </el-tabs>
    </div>
  </div>
</template>

<script setup lang="ts">
import { ref, watch } from 'vue'
import { useI18n } from 'vue-i18n'
import { Operation, VideoPlay, Clock, Delete, Grid, Check } from '@element-plus/icons-vue'
import MonacoEditor from '../../shared/MonacoEditor.vue'
import type { QueryResultSet } from './types'
import type { editor as MonacoEditorTypes } from 'monaco-editor'

const HISTORY_KEY = 'wdc.dbconsole.history'
const HISTORY_MAX = 30

const props = defineProps<{
  database: string
  results: QueryResultSet[]
  running: boolean
  error: string
  /** Database the results came from; the selection may have moved on since. */
  resultDatabase: string
  truncatedAt: number
}>()

// Owned by the page, so the text survives a switch to another tab.
const sql = defineModel<string>('sql', { required: true })

const emit = defineEmits<{
  (e: 'execute', sql: string): void
}>()

const { t } = useI18n()

const activeResult = ref('0')
watch(() => props.results, () => { activeResult.value = '0' })

const history = ref<string[]>(loadHistoryStore())

function loadHistoryStore(): string[] {
  try {
    const raw = localStorage.getItem(HISTORY_KEY)
    if (!raw) return []
    const parsed: unknown = JSON.parse(raw)
    return Array.isArray(parsed) ? parsed.filter((s: unknown): s is string => typeof s === 'string') : []
  } catch { return [] }
}

function persistHistory() {
  try { localStorage.setItem(HISTORY_KEY, JSON.stringify(history.value)) } catch { /* quota */ }
}

function pushHistory(s: string) {
  const trimmed = s.trim()
  if (!trimmed) return
  history.value = [trimmed, ...history.value.filter(h => h !== trimmed)].slice(0, HISTORY_MAX)
  persistHistory()
}

function loadHistory(idx: number | string) {
  const i = Number(idx)
  if (i === -1) {
    history.value = []
    persistHistory()
    return
  }
  if (history.value[i]) sql.value = history.value[i]
}

function run() {
  const v = sql.value.trim()
  // The keyboard shortcut gets here past the disabled button.
  if (!v || props.running || !props.database) return
  pushHistory(v)
  emit('execute', v)
}

function clearSql() { sql.value = '' }

function onEditorReady(ed: MonacoEditorTypes.IStandaloneCodeEditor) {
  ed.addAction({
    id: 'wdc-run-query',
    label: t('databases.console.run'),
    keybindings: [2048 | 3], // CtrlCmd + Enter
    run: () => { run() },
  })
}

function resultLabel(r: QueryResultSet, i: number): string {
  if (r.columns.length === 0) {
    return t('databases.console.tabAffected', { n: i + 1, count: r.rowsAffected })
  }
  return t('databases.console.tabRows', { n: i + 1, count: r.rows.length })
}

// Keyed by position: a join can return two columns with the same name.
function rowsForResult(r: QueryResultSet) {
  return r.rows.map(arr => ({ ...arr }) as Record<number, unknown>)
}

function truncate(s: string, n: number) {
  return s.length <= n ? s : s.slice(0, n) + '…'
}

</script>

<style scoped>
.sql-console {
  display: flex;
  flex-direction: column;
  height: 100%;
  background: var(--wdc-bg);
}

.console-toolbar {
  display: flex;
  align-items: center;
  justify-content: space-between;
  padding: var(--wdc-space-3-5) var(--wdc-space-4-5);
  border-bottom: 1px solid var(--wdc-border);
  flex-shrink: 0;
  gap: var(--wdc-space-3);
  background: transparent;
}

.toolbar-title {
  display: flex;
  align-items: center;
  gap: var(--wdc-space-2-5);
  font-weight: 700;
  font-size: 1.05rem;
  color: var(--wdc-text);
  letter-spacing: -0.01em;
}
.toolbar-title :deep(.el-icon) { color: var(--wdc-accent); }

.db-tag { font-family: 'JetBrains Mono', monospace; }

.toolbar-actions { display: flex; align-items: center; gap: 6px; }

.kbd {
  font-family: 'JetBrains Mono', monospace;
  font-size: 0.66rem;
  margin-left: var(--wdc-space-1-5);
  color: var(--wdc-text-3);
  background: var(--wdc-surface-2);
  border: 1px solid var(--wdc-border);
  border-radius: var(--wdc-radius-sm);
  padding: 1px var(--wdc-space-1-5);
  box-shadow: 0 1px 0 var(--wdc-border-strong);
}

.console-editor {
  height: 35%;
  min-height: 180px;
  flex-shrink: 0;
  padding: var(--wdc-space-2) var(--wdc-space-3-5) 0;
}

.console-results {
  flex: 1;
  min-height: 0;
  padding: var(--wdc-space-2) var(--wdc-space-3-5) var(--wdc-space-3-5);
  display: flex;
  flex-direction: column;
}

.results-empty {
  flex: 1;
  display: flex;
  align-items: center;
  justify-content: center;
  color: var(--wdc-text-3);
  font-size: 0.85rem;
  border: 1px dashed var(--wdc-border);
  border-radius: var(--wdc-radius-sm);
  margin-top: var(--wdc-space-2);
}

.result-tabs { flex: 1; display: flex; flex-direction: column; min-height: 0; }
.result-tabs :deep(.el-tabs__content) { flex: 1; min-height: 0; display: flex; flex-direction: column; }
.result-tabs :deep(.el-tab-pane) { flex: 1; display: flex; flex-direction: column; min-height: 0; }

.result-label { display: flex; align-items: center; gap: 4px; }

.result-meta {
  display: flex;
  align-items: center;
  gap: var(--wdc-space-3-5);
  padding: var(--wdc-space-1-5) 0 var(--wdc-space-2);
  border-bottom: 1px solid var(--wdc-border);
  margin-bottom: var(--wdc-space-2);
  flex-shrink: 0;
}

.meta-stmt {
  font-size: 0.74rem;
  color: var(--wdc-text-3);
  flex: 1;
  min-width: 0;
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
}

.meta-cut {
  font-size: 0.72rem;
  color: var(--wdc-status-warning, var(--wdc-text));
}
.meta-stat {
  font-size: 0.72rem;
  color: var(--wdc-text-2);
  font-family: 'JetBrains Mono', monospace;
}

.col-header { display: flex; align-items: center; gap: 4px; }
.col-name { font-weight: 600; font-family: 'JetBrains Mono', monospace; }
.col-type { font-size: 0.66rem; color: var(--wdc-text-3); font-family: 'JetBrains Mono', monospace; }

.cell-null { color: var(--wdc-text-3); font-style: italic; font-size: 0.78rem; }
.cell-value { font-family: 'JetBrains Mono', monospace; font-size: 0.78rem; }

.result-affected {
  flex: 1;
  display: flex;
  align-items: center;
  justify-content: center;
  gap: var(--wdc-space-2);
  color: var(--el-color-success);
  font-size: 0.9rem;
}

.history-item {
  display: inline-block;
  max-width: 480px;
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
}

.mono { font-family: 'JetBrains Mono', monospace; }
</style>
