<template>
  <el-drawer
    v-model="open"
    :title="t('mcpActivity.sessionDetail.title')"
    direction="rtl"
    size="60%"
    :destroy-on-close="false"
  >
    <div v-if="sessionId" class="session-detail">
      <!-- Header summary -->
      <div class="detail-summary">
        <div class="summary-row">
          <span class="muted">{{ t('mcpActivity.sessionDetail.sessionId') }}</span>
          <code class="mono">{{ sessionId }}</code>
        </div>
        <div v-if="entries.length > 0" class="summary-row">
          <span class="muted">{{ t('mcpActivity.sessionDetail.callCount') }}</span>
          <span>{{ total }}</span>
        </div>
        <div v-if="total > entries.length" class="summary-row muted">
          {{ t('mcpActivity.sessionDetail.truncated', { n: entries.length }) }}
        </div>
        <div v-if="totalDurationMs > 0" class="summary-row">
          <span class="muted">{{ t('mcpActivity.sessionDetail.totalDuration') }}</span>
          <span>{{ totalDurationMs }} ms</span>
        </div>
        <div v-if="errorCount > 0" class="summary-row error">
          <span class="muted">{{ t('mcpActivity.sessionDetail.errors') }}</span>
          <span>{{ errorCount }}</span>
        </div>
      </div>

      <!-- Per-tool breakdown -->
      <div v-if="byToolBreakdown.length > 0" class="by-tool">
        <div class="muted section-label">{{ t('mcpActivity.sessionDetail.byTool') }}</div>
        <div v-for="b in byToolBreakdown" :key="b.tool" class="tool-line">
          <code class="mono">{{ b.tool }}</code>
          <span class="muted">×{{ b.count }}</span>
          <span class="muted">{{ t('mcpActivity.sessionDetail.avgMs', { ms: Math.round(b.avgMs) }) }}</span>
        </div>
      </div>

      <!-- Actions -->
      <div class="detail-actions">
        <el-button size="small" @click="copyJson">
          {{ t('mcpActivity.sessionDetail.copyJson') }}
        </el-button>
      </div>

      <!-- Full call list (no read-collapse, ALL entries) -->
      <div class="call-list">
        <div class="muted section-label">{{ t('mcpActivity.sessionDetail.allCalls') }}</div>
        <div v-for="e in entries" :key="e.id" class="full-call-row" :class="`danger-${e.dangerLevel}`">
          <HealthStatusDot :level="dangerToDotLevel(e.dangerLevel)" />
          <code class="mono tool">{{ e.toolName }}</code>
          <span class="muted dur">{{ e.durationMs }} ms</span>
          <el-tag v-if="e.resultCode !== 'ok'" type="danger" size="small">{{ e.resultCode }}</el-tag>
          <span class="muted at">{{ formatTime(e.calledAt) }}</span>
          <code v-if="e.argsSummary && e.argsSummary !== '{}'" class="mono args">{{ shortArgs(e.argsSummary) }}</code>
        </div>
      </div>
    </div>
  </el-drawer>
</template>

<script setup lang="ts">
import { computed, onBeforeUnmount, ref, watch } from 'vue'
import { useI18n } from 'vue-i18n'
import { ElMessage } from 'element-plus'
import { fetchMcpToolCalls, subscribeEventsMap, type McpToolCallEntry } from '../../api/daemon'
import HealthStatusDot from '../shared/HealthStatusDot.vue'

function dangerToDotLevel(level: string | undefined): 'ok' | 'warn' | 'err' | 'muted' {
  if (level === 'destructive') return 'err'
  if (level === 'mutate') return 'warn'
  return 'muted'
}

const props = defineProps<{
  modelValue: boolean
  sessionId: string | null
}>()
const emit = defineEmits<{ (e: 'update:modelValue', value: boolean): void }>()

const { t } = useI18n()

const open = computed({
  get: () => props.modelValue,
  set: (v) => emit('update:modelValue', v),
})

const entries = ref<McpToolCallEntry[]>([])
const total = ref(0)

const totalDurationMs = computed(() =>
  entries.value.reduce((s, e) => s + e.durationMs, 0),
)
const errorCount = computed(() =>
  entries.value.filter(e => e.resultCode !== 'ok').length,
)

interface ToolBreakdown { tool: string; count: number; avgMs: number }
const byToolBreakdown = computed<ToolBreakdown[]>(() => {
  const map = new Map<string, { count: number; sum: number }>()
  for (const e of entries.value) {
    const cur = map.get(e.toolName) ?? { count: 0, sum: 0 }
    cur.count++
    cur.sum += e.durationMs
    map.set(e.toolName, cur)
  }
  return Array.from(map.entries())
    .map(([tool, v]) => ({ tool, count: v.count, avgMs: v.sum / v.count }))
    .sort((a, b) => b.count - a.count)
})

// The newest calls of the session; the counts below describe only these.
const MAX_CALLS = 1000

async function loadSession(sid: string): Promise<void> {
  try {
    const data = await fetchMcpToolCalls(MAX_CALLS, 0, null, null, sid)
    if (sid !== props.sessionId) return
    // Reverse so chronological (oldest first) — easier to follow.
    entries.value = [...data.entries].reverse()
    total.value = data.total
  } catch (err) {
    console.warn('[McpSessionDetailDrawer] load failed:', err)
    if (sid !== props.sessionId) return
    entries.value = []
    total.value = 0
  }
}

// Throttle: SSE bursts during a busy session could fire 100+ events/s
// for read-heavy AI activity. Coalesce reloads to at most once per
// 800 ms so the drawer stays responsive without thrashing the daemon.
let pendingRefresh: ReturnType<typeof setTimeout> | null = null
function throttledReload(): void {
  if (!props.modelValue || !props.sessionId || pendingRefresh) return
  pendingRefresh = setTimeout(() => {
    pendingRefresh = null
    if (props.modelValue && props.sessionId) {
      void loadSession(props.sessionId)
    }
  }, 800)
}

let unsubscribe: (() => void) | null = null

watch(
  () => [props.modelValue, props.sessionId],
  async ([visible, sid]) => {
    if (visible && sid) {
      await loadSession(sid as string)
      // Subscribe to live tool-call events so the drawer reflects new
      // calls landing in this session while it's open. Unsubscribe in
      // the else branch / unmount.
      if (!unsubscribe) {
        unsubscribe = subscribeEventsMap({
          'mcp:tool-call': (data) => {
            const evt = data as { sessionId?: string }
            // Only refresh when the event matches the open session.
            if (evt.sessionId && evt.sessionId === props.sessionId) {
              throttledReload()
            }
          },
        })
      }
    } else if (!visible) {
      // Clear on close so reopening on a different session re-fetches.
      entries.value = []
      if (unsubscribe) { unsubscribe(); unsubscribe = null }
    }
  },
  { immediate: true },
)

onBeforeUnmount(() => {
  if (unsubscribe) unsubscribe()
  if (pendingRefresh) clearTimeout(pendingRefresh)
})

function formatTime(iso: string): string {
  try {
    return new Date(iso).toLocaleTimeString()
  } catch { return iso }
}

function shortArgs(s: string): string {
  return s.length > 80 ? s.slice(0, 77) + '…' : s
}

async function copyJson(): Promise<void> {
  try {
    const json = JSON.stringify({ sessionId: props.sessionId, entries: entries.value }, null, 2)
    await navigator.clipboard.writeText(json)
    ElMessage.success(t('mcpActivity.sessionDetail.copied'))
  } catch (err) {
    console.warn('[McpSessionDetailDrawer] copy failed:', err)
  }
}
</script>

<style scoped>
.session-detail { display: flex; flex-direction: column; gap: 16px; padding: 0 8px; }
.detail-summary {
  background: var(--wdc-surface-2);
  border: 1px solid var(--wdc-border);
  border-radius: var(--wdc-radius);
  padding: var(--wdc-space-3-5) var(--wdc-space-4);
  display: flex; flex-direction: column; gap: 6px;
  box-shadow: var(--wdc-shadow-sm);
}
.summary-row {
  display: flex; gap: 12px; align-items: baseline;
  font-size: 13px;
}
.summary-row.error { color: var(--el-color-danger); }
.section-label {
  font-size: 11px;
  letter-spacing: 0.5px;
  margin-bottom: var(--wdc-space-1-5);
  font-family: var(--wdc-font-display);
}
.by-tool { display: flex; flex-direction: column; gap: 2px; }
.tool-line {
  display: flex; gap: 10px;
  padding: var(--wdc-space-1-5) var(--wdc-space-2-5);
  background: var(--wdc-surface);
  border: 1px solid var(--wdc-border);
  border-radius: var(--wdc-radius-sm);
  font-size: 12px;
}
.detail-actions { display: flex; gap: 8px; }
.call-list { display: flex; flex-direction: column; gap: 2px; }
.full-call-row {
  display: flex; align-items: center; gap: 8px; flex-wrap: wrap;
  padding: var(--wdc-space-2) var(--wdc-space-3);
  font-size: 12px;
  border-radius: var(--wdc-radius-sm);
  background: var(--wdc-surface);
  border: 1px solid var(--wdc-border);
}
.full-call-row.danger-destructive { background: var(--el-color-danger-light-9); }
.full-call-row.danger-mutate { border-left: 2px solid var(--el-color-warning); }
/* Dot moved to HealthStatusDot shared primitive (plan §6). */
.tool { font-weight: 600; }
.args { color: var(--el-text-color-secondary); flex: 1 1 200px; }
.dur, .at { font-size: 11px; }
.mono { font-family: ui-monospace, 'JetBrains Mono', Consolas, monospace; }
.muted { color: var(--el-text-color-secondary); }
</style>
