<template>
  <div class="mcp-activity-page" role="region" :aria-label="t('mcpHub.tabs.activity')">
    <!-- Stats banner — moved to the very top so the six tiles (Celkem
         volání / Read / Mutating / Destruktivní / Chyby / Session) are
         the first thing the operator sees, before chart and KPIs.
         Tiles are clickable: clicking a danger-level tile filters the
         feed below to that level (or clears the filter when clicking
         the already-active one). -->
    <div v-if="stats" class="activity-stats">
      <div
        class="stat-tile clickable"
        :class="{ active: !dangerFilter }"
        role="button"
        tabindex="0"
        :aria-pressed="!dangerFilter"
        :aria-label="`${t('mcpActivity.stats.totalCalls')}: ${stats.total}`"
        @click="setDangerFilter(null)"
        @keydown.enter.prevent="setDangerFilter(null)"
        @keydown.space.prevent="setDangerFilter(null)"
        :title="t('mcpActivity.stats.clickToClear')"
      >
        <div class="stat-num">{{ stats.total }}</div>
        <div class="stat-label">{{ t('mcpActivity.stats.totalCalls') }}</div>
      </div>
      <div
        class="stat-tile read clickable"
        :class="{ active: dangerFilter === 'read' }"
        role="button"
        tabindex="0"
        :aria-pressed="dangerFilter === 'read'"
        :aria-label="`${t('mcpActivity.stats.reads')}: ${stats.reads}`"
        @click="setDangerFilter('read')"
        @keydown.enter.prevent="setDangerFilter('read')"
        @keydown.space.prevent="setDangerFilter('read')"
        :title="t('mcpActivity.stats.clickToFilter')"
      >
        <div class="stat-num">{{ stats.reads }}</div>
        <div class="stat-label">{{ t('mcpActivity.stats.reads') }}</div>
      </div>
      <div
        class="stat-tile mutate clickable"
        :class="{ active: dangerFilter === 'mutate' }"
        role="button"
        tabindex="0"
        :aria-pressed="dangerFilter === 'mutate'"
        :aria-label="`${t('mcpActivity.stats.mutates')}: ${stats.mutates}`"
        @click="setDangerFilter('mutate')"
        @keydown.enter.prevent="setDangerFilter('mutate')"
        @keydown.space.prevent="setDangerFilter('mutate')"
        :title="t('mcpActivity.stats.clickToFilter')"
      >
        <div class="stat-num">{{ stats.mutates }}</div>
        <div class="stat-label">{{ t('mcpActivity.stats.mutates') }}</div>
      </div>
      <div
        class="stat-tile destructive clickable"
        :class="{ active: dangerFilter === 'destructive' }"
        role="button"
        tabindex="0"
        :aria-pressed="dangerFilter === 'destructive'"
        :aria-label="`${t('mcpActivity.stats.destructives')}: ${stats.destructives}`"
        @click="setDangerFilter('destructive')"
        @keydown.enter.prevent="setDangerFilter('destructive')"
        @keydown.space.prevent="setDangerFilter('destructive')"
        :title="t('mcpActivity.stats.clickToFilter')"
      >
        <div class="stat-num">{{ stats.destructives }}</div>
        <div class="stat-label">{{ t('mcpActivity.stats.destructives') }}</div>
      </div>
      <div v-if="stats.errors > 0" class="stat-tile error">
        <div class="stat-num">{{ stats.errors }}</div>
        <div class="stat-label">{{ t('mcpActivity.stats.errors') }}</div>
      </div>
      <div class="stat-tile">
        <div class="stat-num">{{ stats.distinctSessions }}</div>
        <div class="stat-label">{{ t('mcpActivity.stats.sessions') }}</div>
      </div>
    </div>

    <!-- Visual analytics row — timeline + top tools (moved below tiles
         so primary KPIs are read first). -->
    <!-- Without calls the chart is an empty 240 px box above the empty state. -->
    <div v-if="stats && stats.total > 0" class="analytics-row">
      <McpActivityTimeline class="analytics-timeline" />
      <McpTopToolsPanel
        class="analytics-toptools"
        :within-hours="24"
        :limit="10"
        @select="onToolSelect"
      />
    </div>

    <!-- Perf KPI strip — latency percentiles + throughput + error rate -->
    <div v-if="stats && stats.total > 0" class="perf-kpis">
      <div class="kpi" :title="t('mcpActivity.kpi.callsPerMinHint')">
        <span class="kpi-num">{{ formatThroughput(stats.total / STATS_WINDOW_MINUTES).num }}</span>
        <span class="kpi-unit">{{ formatThroughput(stats.total / STATS_WINDOW_MINUTES).unit }}</span>
        <span class="kpi-label">{{ t('mcpActivity.kpi.throughput') }}</span>
      </div>
      <div class="kpi">
        <span class="kpi-num">{{ stats.p50DurationMs }}</span>
        <span class="kpi-unit">ms</span>
        <span class="kpi-label">{{ t('mcpActivity.kpi.latencyP50') }}</span>
      </div>
      <div class="kpi" :class="{ warn: stats.p95DurationMs > 1000 }">
        <span class="kpi-num">{{ stats.p95DurationMs }}</span>
        <span class="kpi-unit">ms</span>
        <span class="kpi-label">{{ t('mcpActivity.kpi.latencyP95') }}</span>
      </div>
      <div class="kpi" :class="{ warn: stats.p99DurationMs > 5000 }">
        <span class="kpi-num">{{ stats.p99DurationMs }}</span>
        <span class="kpi-unit">ms</span>
        <span class="kpi-label">{{ t('mcpActivity.kpi.latencyP99') }}</span>
      </div>
      <div class="kpi" :class="{ warn: stats.errorRatePercent > 1, danger: stats.errorRatePercent > 5 }">
        <span class="kpi-num">{{ formatNumber(stats.errorRatePercent, 1) }}</span>
        <span class="kpi-unit">%</span>
        <span class="kpi-label">{{ t('mcpActivity.kpi.errorRate') }}</span>
      </div>
    </div>

    <!-- Filters row -->
    <div class="activity-filters">
      <el-select v-model="dangerFilter" size="small" :placeholder="t('mcpActivity.filter.allDanger')" :aria-label="t('mcpActivity.filter.dangerAria')" clearable style="width: 160px">
        <el-option :label="t('mcpActivity.danger.read')" value="read" />
        <el-option :label="t('mcpActivity.danger.mutate')" value="mutate" />
        <el-option :label="t('mcpActivity.danger.destructive')" value="destructive" />
      </el-select>
      <el-input v-model="toolFilter" size="small" :placeholder="t('mcpActivity.filter.toolName')" clearable style="width: 200px" />
      <el-input v-model="searchQuery" size="small" :placeholder="t('mcpActivity.filter.search')" :prefix-icon="Search" clearable style="width: 280px" />
      <el-input v-if="sessionFilter" v-model="sessionFilter" size="small" disabled style="width: 180px">
        <template #prefix><el-icon><Lock /></el-icon></template>
        <template #append>
          <el-button
            :icon="Close"
            :aria-label="t('mcpActivity.filter.clearSession')"
            :title="t('mcpActivity.filter.clearSession')"
            @click="sessionFilter = ''"
          />
        </template>
      </el-input>
      <el-radio-group v-model="viewMode" size="small">
        <el-radio-button value="sessions">{{ t('mcpActivity.view.sessions') }}</el-radio-button>
        <el-radio-button value="flat">{{ t('mcpActivity.view.flat') }}</el-radio-button>
      </el-radio-group>
      <el-checkbox v-model="collapseReads" size="small">{{ t('mcpActivity.filter.collapseReads') }}</el-checkbox>
      <el-button size="small" :loading="loading" @click="refresh" :icon="Refresh">
        {{ t('mcpActivity.refresh') }}
      </el-button>
      <el-button size="small" :disabled="totalCount === 0" @click="exportCsv" :icon="Download">
        {{ t('mcpActivity.exportCsv') }}
      </el-button>
      <span v-if="totalCount" class="muted total-count">
        {{ t('mcpActivity.totalShown', { n: entries.length, total: totalCount }) }}
      </span>
    </div>

    <!-- Empty state: a failed load, a filter that matches nothing and a
         log with no calls at all are three different messages. -->
    <el-alert
      v-if="loadError"
      type="error"
      show-icon
      :closable="false"
      :title="t('mcpActivity.loadFailed', { error: loadError })"
    />
    <el-empty
      v-else-if="!loading && entries.length === 0"
      :description="filtersActive ? t('mcpActivity.emptyFiltered') : t('mcpActivity.empty')"
    >
      <el-button v-if="filtersActive" size="small" @click="clearFilters">{{ t('mcpActivity.filter.clear') }}</el-button>
    </el-empty>

    <!-- Session-grouped view -->
    <div v-else-if="viewMode === 'sessions'" class="sessions-list">
      <div
        v-for="session in sessionGroups"
        :key="session.key"
        class="session-card"
        :class="{ 'has-destructive': session.destructives > 0, 'has-error': session.errors > 0 }"
      >
        <!-- The whole header toggles on click; keyboard and screen-reader
             users get a real button, so the session-filter pill and the
             header actions are not nested inside another control. -->
        <div
          class="session-header"
          @click="toggleSession(session.key)"
        >
          <button
            type="button"
            class="session-toggle"
            :aria-expanded="!collapsedSessions.has(session.key)"
            :aria-label="t('mcpActivity.session.toggle', { caller: callerLabel(session.caller) })"
            @click.stop="toggleSession(session.key)"
          >
            <el-icon class="chev" :class="{ rotated: !collapsedSessions.has(session.key) }"><ArrowRight /></el-icon>
          </button>
          <code class="mono caller-pill" :title="session.caller">{{ callerLabel(session.caller) }}</code>
          <code
            v-if="session.sessionId"
            class="mono session-pill clickable"
            role="button"
            tabindex="0"
            :title="t('mcpActivity.filterBySession', { id: session.sessionId.slice(0, 8) })"
            :aria-label="t('mcpActivity.filterBySession', { id: session.sessionId.slice(0, 8) })"
            @click.stop="sessionFilter = session.sessionId!"
            @keydown.enter.stop.prevent="sessionFilter = session.sessionId!"
            @keydown.space.stop.prevent="sessionFilter = session.sessionId!"
          >
            {{ session.sessionId.slice(0, 8) }}
          </code>
          <span class="muted at">{{ formatRelative(session.startedAt) }}</span>
          <span class="muted dur-range" v-if="session.entries.length > 1">
            ({{ formatDuration(session.startedAt, session.endedAt) }})
          </span>
          <div class="session-counts">
            <span class="count-pill total">{{ t('mcpActivity.callsCount', { n: session.entries.length }, session.entries.length) }}</span>
            <span v-if="session.reads > 0" class="count-pill read">{{ t('mcpActivity.pill.reads', { n: session.reads }, session.reads) }}</span>
            <span v-if="session.mutates > 0" class="count-pill mutate">{{ t('mcpActivity.pill.mutates', { n: session.mutates }, session.mutates) }}</span>
            <span v-if="session.destructives > 0" class="count-pill destructive">{{ t('mcpActivity.pill.destructives', { n: session.destructives }, session.destructives) }}</span>
            <span v-if="session.errors > 0" class="count-pill error">{{ t('mcpActivity.pill.errors', { n: session.errors }, session.errors) }}</span>
            <el-button
              v-if="session.sessionId"
              size="small"
              link
              @click.stop="openSessionDetail(session.sessionId)"
              :title="t('mcpActivity.sessionDetail.openHint')"
            >
              {{ t('mcpActivity.sessionDetail.open') }} →
            </el-button>
          </div>
        </div>
        <div v-if="!collapsedSessions.has(session.key)" class="session-body">
          <div v-for="row in groupReads(session.entries, session.key)" :key="row.key">
            <div v-if="row.kind === 'collapsed-reads'" v-activate class="collapsed-reads-row" @click="expandReads(row.key)">
              <el-icon class="chev"><ArrowRight /></el-icon>
              <span class="muted">{{ t('mcpActivity.readsCollapsed', { n: row.count }) }}</span>
              <span class="time-range muted">{{ formatRelative(row.lastAt) }}</span>
            </div>
            <template v-else>
              <div
                v-activate
                class="call-row clickable-row"
                :class="[`danger-${row.entry.dangerLevel}`, { expanded: expandedRows.has(row.entry.id) }]"
                :aria-expanded="expandedRows.has(row.entry.id)"
                @click="toggleRow(row.entry.id)"
              >
                <HealthStatusDot :level="dangerToDotLevel(row.entry.dangerLevel)" />
                <code class="mono tool-name">{{ row.entry.toolName }}</code>
                <el-tag v-if="row.entry.dangerLevel === 'destructive'" type="danger" size="small" effect="plain">
                  {{ t('mcpActivity.danger.destructive') }}
                </el-tag>
                <el-tag v-else-if="row.entry.dangerLevel === 'mutate'" type="warning" size="small" effect="plain">
                  {{ t('mcpActivity.danger.mutate') }}
                </el-tag>
                <el-tag v-if="row.entry.resultCode !== 'ok'" type="danger" size="small">{{ row.entry.resultCode }}</el-tag>
                <span class="muted dur">{{ row.entry.durationMs }} ms</span>
                <span class="muted at">{{ formatRelative(row.entry.calledAt) }}</span>
                <code v-if="row.entry.argsSummary && row.entry.argsSummary !== '{}'" class="mono args-preview">
                  {{ row.entry.argsSummary.length > 60 ? row.entry.argsSummary.slice(0, 57) + '…' : row.entry.argsSummary }}
                </code>
              </div>
              <div v-if="expandedRows.has(row.entry.id)" class="row-detail">
                <div class="detail-grid">
                  <div class="detail-label">{{ t('mcpActivity.detail.id') }}</div>
                  <code class="mono detail-value">{{ row.entry.id }}</code>
                  <div class="detail-label">{{ t('mcpActivity.detail.calledAt') }}</div>
                  <code class="mono detail-value">{{ row.entry.calledAt }}</code>
                  <div class="detail-label">{{ t('mcpActivity.detail.argsHash') }}</div>
                  <code class="mono detail-value">{{ row.entry.argsHash || '-' }}</code>
                  <div v-if="row.entry.intentId" class="detail-label">{{ t('mcpActivity.detail.intentId') }}</div>
                  <code v-if="row.entry.intentId" class="mono detail-value clickable" @click.stop="goToIntent(row.entry.intentId)">
                    {{ row.entry.intentId }} →
                  </code>
                  <div v-if="row.entry.errorMessage" class="detail-label">{{ t('mcpActivity.detail.error') }}</div>
                  <code v-if="row.entry.errorMessage" class="mono detail-value detail-error">{{ row.entry.errorMessage }}</code>
                </div>
                <div v-if="row.entry.argsSummary" class="detail-args">
                  <div class="detail-label">{{ t('mcpActivity.detail.args') }}</div>
                  <pre class="mono args-full">{{ row.entry.argsSummary }}</pre>
                  <el-button size="small" link @click.stop="copyArgs(row.entry.argsSummary!)">
                    {{ t('mcpActivity.detail.copy') }}
                  </el-button>
                </div>
              </div>
            </template>
          </div>
        </div>
      </div>
    </div>

    <!-- Flat view (legacy / debugging) -->
    <div v-else class="activity-timeline">
      <div v-for="row in flatView" :key="row.key" class="activity-group" :class="{ collapsed: row.kind === 'collapsed-reads' }">
        <div v-if="row.kind === 'collapsed-reads'" v-activate class="collapsed-reads-row" @click="expandReads(row.key)">
          <el-icon class="chev"><ArrowRight /></el-icon>
          <span class="muted">{{ t('mcpActivity.readsCollapsed', { n: row.count }) }}</span>
          <span class="time-range muted">{{ formatRelative(row.lastAt) }}</span>
        </div>
        <div v-else class="call-row" :class="`danger-${row.entry.dangerLevel}`">
          <HealthStatusDot :level="dangerToDotLevel(row.entry.dangerLevel)" />
          <code class="mono tool-name">{{ row.entry.toolName }}</code>
          <el-tag v-if="row.entry.dangerLevel === 'destructive'" type="danger" size="small" effect="plain">
            {{ t('mcpActivity.danger.destructive') }}
          </el-tag>
          <el-tag v-else-if="row.entry.dangerLevel === 'mutate'" type="warning" size="small" effect="plain">
            {{ t('mcpActivity.danger.mutate') }}
          </el-tag>
          <el-tag v-if="row.entry.resultCode !== 'ok'" type="danger" size="small">{{ row.entry.resultCode }}</el-tag>
          <span class="muted dur">{{ row.entry.durationMs }} ms</span>
          <span class="muted at">{{ formatRelative(row.entry.calledAt) }}</span>
          <code v-if="row.entry.argsSummary && row.entry.argsSummary !== '{}'" class="mono args-preview" :title="row.entry.argsSummary">
            {{ row.entry.argsSummary.length > 60 ? row.entry.argsSummary.slice(0, 57) + '…' : row.entry.argsSummary }}
          </code>
          <code v-if="row.entry.sessionId" class="mono session-pill" :title="row.entry.sessionId">
            {{ row.entry.sessionId.slice(0, 8) }}
          </code>
          <code class="mono caller-pill" :title="row.entry.caller">{{ callerLabel(row.entry.caller) }}</code>
        </div>
      </div>
    </div>

    <!-- Per-session detail drawer (right-side, 60% width). Loads up to
         1000 entries for the chosen session id, breakdown by tool,
         copy-to-clipboard JSON of the whole session. -->
    <McpSessionDetailDrawer
      v-model="detailDrawerOpen"
      :session-id="detailSessionId"
    />

    <!-- Pagination -->
    <div v-if="totalCount > pageSize" class="activity-pagination">
      <el-pagination
        v-model:current-page="currentPage"
        v-model:page-size="pageSize"
        :total="totalCount"
        :page-sizes="[25, 50, 100, 200]"
        layout="total, sizes, prev, pager, next, jumper"
        background
        size="small"
        @current-change="refresh"
        @size-change="refresh"
      />
    </div>
  </div>
</template>

<script setup lang="ts">
import { computed, onBeforeUnmount, onMounted, ref, watch } from 'vue'
import { useI18n } from 'vue-i18n'
import { ElMessage } from 'element-plus'
import { Refresh, ArrowRight, Lock, Download, Search, Close } from '@element-plus/icons-vue'
import McpActivityTimeline from '../mcp/McpActivityTimeline.vue'
import McpTopToolsPanel from '../mcp/McpTopToolsPanel.vue'
import McpSessionDetailDrawer from '../mcp/McpSessionDetailDrawer.vue'
import HealthStatusDot from '../shared/HealthStatusDot.vue'
import {
  fetchMcpToolCalls,
  fetchMcpToolCallStats,
  subscribeEventsMap,
  type McpToolCallEntry,
  type McpToolCallStats,
} from '../../api/daemon'

const { t, locale } = useI18n()

// The stats cover the last 24 h. Throughput is worked out from the count:
// the daemon's callsPerMinute is rounded to 0.01, which turned 8 calls a
// day into 14.
const STATS_WINDOW_MINUTES = 1440

function formatNumber(n: number, digits: number): string {
  return n.toLocaleString(locale.value, { minimumFractionDigits: digits, maximumFractionDigits: digits })
}

const entries = ref<McpToolCallEntry[]>([])
const totalCount = ref(0)
const stats = ref<McpToolCallStats | null>(null)
const loading = ref(false)
const loadError = ref('')

const currentPage = ref(1)
const pageSize = ref(50)
const dangerFilter = ref<string | null>(null)
const toolFilter = ref('')
const sessionFilter = ref('')
const searchQuery = ref('')
const collapseReads = ref(true)
const viewMode = ref<'sessions' | 'flat'>('sessions')

// Track which session cards are collapsed (default: all but first).
const collapsedSessions = ref<Set<string>>(new Set())

// Track which collapsed-read groups the operator has expanded.
const expandedReadGroups = ref<Set<string>>(new Set())

// Click-to-expand per call row to show full args + intent link + error.
const expandedRows = ref<Set<string>>(new Set())
// Map MCP danger level → HealthStatusDot 4-level vocabulary.
// read = informational, mutate = warning, destructive = danger.
// The MCP server records the AI client as `client:<name>` (older servers
// wrote 'mcp-server' for every client).
function callerLabel(caller: string): string {
  return caller.startsWith('client:') ? caller.slice('client:'.length) : caller
}

function dangerToDotLevel(level: string | undefined): 'ok' | 'warn' | 'err' | 'muted' {
  if (level === 'destructive') return 'err'
  if (level === 'mutate') return 'warn'
  return 'muted'
}

function toggleRow(id: string): void {
  if (expandedRows.value.has(id)) expandedRows.value.delete(id)
  else expandedRows.value.add(id)
  expandedRows.value = new Set(expandedRows.value)
}
// The Requests search box also matches request ids.
function goToIntent(intentId: string | null): void {
  if (!intentId) return
  window.location.hash = `/mcp/intents?domain=${encodeURIComponent(intentId)}`
}
async function copyArgs(text: string): Promise<void> {
  try {
    await navigator.clipboard.writeText(text)
    ElMessage.success(t('mcpActivity.detail.copied'))
  } catch {
    ElMessage.warning(t('mcpConnect.copyFailed'))
  }
}

function expandReads(key: string): void {
  if (expandedReadGroups.value.has(key)) {
    expandedReadGroups.value.delete(key)
  } else {
    expandedReadGroups.value.add(key)
  }
  expandedReadGroups.value = new Set(expandedReadGroups.value)
}

function toggleSession(key: string): void {
  if (collapsedSessions.value.has(key)) {
    collapsedSessions.value.delete(key)
  } else {
    collapsedSessions.value.add(key)
  }
  collapsedSessions.value = new Set(collapsedSessions.value)
}

interface DisplayRow {
  key: string
  kind: 'call' | 'collapsed-reads'
  entry: McpToolCallEntry
  count: number
  lastAt: string
}

interface SessionGroup {
  key: string
  sessionId: string | null
  caller: string
  startedAt: string
  endedAt: string
  entries: McpToolCallEntry[]
  reads: number
  mutates: number
  destructives: number
  errors: number
}

// Group consecutive entries by sessionId (5 min gap = new group).
const sessionGroups = computed<SessionGroup[]>(() => {
  const groups: SessionGroup[] = []
  let current: SessionGroup | null = null
  for (const e of entries.value) {
    const breakHere = !current
      || e.sessionId !== current.sessionId
      || (current.endedAt && Math.abs(new Date(current.endedAt).getTime() - new Date(e.calledAt).getTime()) > 5 * 60 * 1000)
    if (breakHere) {
      current = {
        key: `${e.sessionId ?? 'none'}-${e.id}`,
        sessionId: e.sessionId,
        caller: e.caller,
        startedAt: e.calledAt,
        endedAt: e.calledAt,
        entries: [],
        reads: 0,
        mutates: 0,
        destructives: 0,
        errors: 0,
      }
      groups.push(current)
    }
    current!.entries.push(e)
    current!.endedAt = e.calledAt
    if (e.dangerLevel === 'read') current!.reads++
    else if (e.dangerLevel === 'mutate') current!.mutates++
    else if (e.dangerLevel === 'destructive') current!.destructives++
    if (e.resultCode !== 'ok') current!.errors++
  }
  return groups
})

// Group reads inside a session (when collapseReads is on).
function groupReads(sessionEntries: McpToolCallEntry[], _sessionKey: string): DisplayRow[] {
  const result: DisplayRow[] = []
  let i = 0
  while (i < sessionEntries.length) {
    const cur = sessionEntries[i]
    if (collapseReads.value && cur.dangerLevel === 'read') {
      let j = i + 1
      while (j < sessionEntries.length && sessionEntries[j].dangerLevel === 'read') {
        j++
      }
      const run = sessionEntries.slice(i, j)
      // A new read becomes the head of the run, so any opened call keeps it open.
      if (run.length >= 3 && !run.some((e) => expandedReadGroups.value.has(e.id))) {
        result.push({ key: cur.id, kind: 'collapsed-reads', entry: cur, count: run.length, lastAt: cur.calledAt })
      } else {
        for (const e of run) result.push({ key: e.id, kind: 'call', entry: e, count: 1, lastAt: e.calledAt })
      }
      i = j
    } else {
      result.push({ key: cur.id, kind: 'call', entry: cur, count: 1, lastAt: cur.calledAt })
      i++
    }
  }
  return result
}

// Flat-view grouping (legacy: all entries collapsed across sessions).
const flatView = computed<DisplayRow[]>(() => groupReads(entries.value, 'flat'))

// Only the newest session starts open. A group's key changes with every new call,
// so what the user opened or closed is carried over by the calls it contains.
watch(sessionGroups, (groups, before) => {
  const wasCollapsed = new Map<string, boolean>()
  for (const g of before) for (const e of g.entries) wasCollapsed.set(e.id, collapsedSessions.value.has(g.key))
  collapsedSessions.value = new Set(groups
    .filter((g, idx) => {
      const known = g.entries.find((e) => wasCollapsed.has(e.id))
      return known ? wasCollapsed.get(known.id) : idx > 0
    })
    .map((g) => g.key))
})

function formatRelative(iso: string): string {
  try {
    const dt = new Date(iso).getTime()
    if (!Number.isFinite(dt)) return ''
    const deltaSec = Math.max(0, Math.round((Date.now() - dt) / 1000))
    if (deltaSec < 60) return t('mcpActivity.justNow')
    if (deltaSec < 3600) return t('mcpActivity.minutesAgo', { n: Math.floor(deltaSec / 60) })
    if (deltaSec < 86400) return t('mcpActivity.hoursAgo', { n: Math.floor(deltaSec / 3600) })
    return t('mcpActivity.daysAgo', { n: Math.floor(deltaSec / 86400) })
  } catch { return '' }
}

function formatDuration(startIso: string, endIso: string): string {
  try {
    const ms = Math.max(0, new Date(startIso).getTime() - new Date(endIso).getTime())
    if (ms < 1000) return `${ms} ms`
    const s = Math.round(ms / 1000)
    if (s < 60) return `${s} s`
    return `${Math.round(s / 60)} min`
  } catch { return '' }
}

function onToolSelect(toolName: string): void {
  // TopTools click → instant filter on the feed below
  toolFilter.value = toolName
}

// Pick a sensible unit for the throughput KPI so a low-traffic backend
// doesn't show "0.0/min" when ~10 calls/day is plenty visible. Switches
// to /h or /day when /min rounds toward zero.
function formatThroughput(perMinute: number): { num: string; unit: string } {
  if (perMinute >= 1) return { num: formatNumber(perMinute, 1), unit: t('mcpActivity.kpi.perMinute') }
  const perHour = perMinute * 60
  if (perHour >= 1) return { num: formatNumber(perHour, 1), unit: t('mcpActivity.kpi.perHour') }
  const perDay = perHour * 24
  return { num: formatNumber(perDay, 0), unit: t('mcpActivity.kpi.perDay') }
}

function setDangerFilter(level: 'read' | 'mutate' | 'destructive' | null): void {
  // Click on already-active level clears, click on inactive switches.
  if (dangerFilter.value === level) {
    dangerFilter.value = null
  } else {
    dangerFilter.value = level
  }
}

const detailDrawerOpen = ref(false)
const detailSessionId = ref<string | null>(null)
function openSessionDetail(sessionId: string | null): void {
  if (!sessionId) return
  detailSessionId.value = sessionId
  detailDrawerOpen.value = true
}

async function exportCsv(): Promise<void> {
  // Stream from daemon directly; preserves Content-Disposition so the
  // browser saves it as `mcp-audit-{date}.csv`. Filters in URL match
  // current view so operator gets exactly what they're seeing.
  const params = new URLSearchParams()
  if (dangerFilter.value) params.set('dangerLevel', dangerFilter.value)
  if (toolFilter.value) params.set('toolName', toolFilter.value)
  if (sessionFilter.value) params.set('sessionId', sessionFilter.value)
  if (searchQuery.value) params.set('q', searchQuery.value)
  const url = `/api/mcp/tool-calls/export.csv${params.toString() ? '?' + params.toString() : ''}`
  // Use the same baseUrl + auth pattern as the json() helper. Easier to
  // ask the api module for a URL we can fetch with a Bearer header and
  // turn into a Blob → object URL → click.
  try {
    const { daemonBaseUrl, daemonAuthHeaders } = await import('../../api/daemon')
    const res = await fetch(daemonBaseUrl() + url, { headers: daemonAuthHeaders() })
    if (!res.ok) throw new Error(`HTTP ${res.status}`)
    const blob = await res.blob()
    const objUrl = URL.createObjectURL(blob)
    const a = document.createElement('a')
    a.href = objUrl
    a.download = `mcp-audit-${new Date().toISOString().slice(0, 10)}.csv`
    document.body.appendChild(a)
    a.click()
    document.body.removeChild(a)
    setTimeout(() => URL.revokeObjectURL(objUrl), 5_000)
  } catch (err) {
    ElMessage.error(t('mcpActivity.exportFailed', { error: err instanceof Error ? err.message : String(err) }))
  }
}

let refreshSeq = 0

async function refresh(): Promise<void> {
  const seq = ++refreshSeq
  loading.value = true
  try {
    const offset = (currentPage.value - 1) * pageSize.value
    const [list, s] = await Promise.all([
      fetchMcpToolCalls(pageSize.value, offset, dangerFilter.value, toolFilter.value || null, sessionFilter.value || null, searchQuery.value || null),
      fetchMcpToolCallStats(STATS_WINDOW_MINUTES),
    ])
    if (seq !== refreshSeq) return
    entries.value = list.entries
    totalCount.value = list.total
    stats.value = s
    loadError.value = ''
  } catch (err) {
    if (seq === refreshSeq) loadError.value = err instanceof Error ? err.message : String(err)
  } finally {
    if (seq === refreshSeq) loading.value = false
  }
}

const filtersActive = computed(() =>
  !!(dangerFilter.value || toolFilter.value || sessionFilter.value || searchQuery.value))

function clearFilters(): void {
  dangerFilter.value = null
  toolFilter.value = ''
  sessionFilter.value = ''
  searchQuery.value = ''
}

// Debounce search input by 300ms so typing doesn't burn requests.
let searchDebounce: ReturnType<typeof setTimeout> | null = null
watch([searchQuery, toolFilter], () => {
  if (searchDebounce) clearTimeout(searchDebounce)
  searchDebounce = setTimeout(() => {
    currentPage.value = 1
    void refresh()
  }, 300)
})

watch([dangerFilter, sessionFilter], () => {
  currentPage.value = 1
  void refresh()
})

let unsubscribe: (() => void) | null = null
let pollTimer: ReturnType<typeof setInterval> | null = null

// Throttle: SSE bursts during AI activity could fire 100+ events/s for
// chains of read calls. Coalesce to at most one refresh per 600ms to
// keep the page snappy without losing real-time feel.
let pendingRefresh: ReturnType<typeof setTimeout> | null = null
function throttledRefresh(): void {
  if (pendingRefresh) return
  pendingRefresh = setTimeout(() => {
    pendingRefresh = null
    void refresh()
  }, 600)
}

onMounted(() => {
  void refresh()
  unsubscribe = subscribeEventsMap({
    'mcp:tool-call': () => { throttledRefresh() },
    'mcp:intent-changed': () => { void refresh() },
    'mcp:confirm-request': () => { void refresh() },
  })
  // Slow safety-net poll (5min) in case SSE silently drops a connection
  // — far less aggressive than the original 30s tick now that real
  // updates flow through `mcp:tool-call`.
  pollTimer = setInterval(() => { void refresh() }, 300_000)
})

onBeforeUnmount(() => {
  if (unsubscribe) unsubscribe()
  if (pollTimer) clearInterval(pollTimer)
  // Clear pending timeouts so they don't fire after unmount and try to
  // mutate disposed reactive state.
  if (searchDebounce) clearTimeout(searchDebounce)
  if (pendingRefresh) clearTimeout(pendingRefresh)
})
</script>

<style scoped>
.mcp-activity-page { display: flex; flex-direction: column; gap: 12px; }
.analytics-row {
  display: grid;
  grid-template-columns: 2fr 1fr;
  gap: var(--wdc-space-3);
}
@media (max-width: 900px) {
  .analytics-row { grid-template-columns: 1fr; }
}
.analytics-timeline, .analytics-toptools { min-width: 0; }
.perf-kpis {
  display: flex; flex-wrap: wrap; gap: 8px;
  padding: var(--wdc-space-3) var(--wdc-space-4);
  background: var(--wdc-surface);
  border: 1px solid var(--wdc-border);
  border-radius: var(--wdc-radius);
  box-shadow: var(--wdc-shadow-sm);
}
.kpi {
  flex: 1 1 100px;
  min-width: 90px;
  padding: var(--wdc-space-1) var(--wdc-space-2-5);
  border-left: 2px solid var(--el-border-color);
  display: flex;
  align-items: baseline;
  gap: var(--wdc-space-1);
}
.kpi.warn { border-left-color: var(--el-color-warning); }
.kpi.danger { border-left-color: var(--el-color-danger); background: var(--el-color-danger-light-9); }
.kpi-num { font-size: 18px; font-weight: 600; }
.kpi-unit { font-size: 11px; color: var(--el-text-color-secondary); }
/* Label sits right after the unit; pushed to the far edge it read as a separate cell. */
.kpi-label {
  margin-left: var(--wdc-space-1);
  font-size: 11px;
  color: var(--el-text-color-secondary);
  letter-spacing: 0.3px;
  font-family: var(--wdc-font-display);
}
.activity-stats { display: flex; flex-wrap: wrap; gap: 12px; }
.stat-tile {
  flex: 1 1 120px; min-width: 100px;
  padding: var(--wdc-space-3-5) var(--wdc-space-4-5);
  background: var(--wdc-surface);
  border: 1px solid var(--wdc-border);
  border-radius: var(--wdc-radius);
  border-left: 3px solid var(--wdc-border-strong);
  box-shadow: var(--wdc-shadow-sm);
}
.stat-tile.read { border-left-color: var(--el-color-info); }
.stat-tile.mutate { border-left-color: var(--el-color-warning); }
.stat-tile.destructive { border-left-color: var(--el-color-danger); }
.stat-tile.error { border-left-color: var(--el-color-danger); background: var(--el-color-danger-light-9); }
.stat-tile.clickable {
  cursor: pointer;
  transition: transform 0.15s, box-shadow 0.15s;
  user-select: none;
}
.stat-tile.clickable:hover {
  transform: translateY(-2px);
  box-shadow: var(--wdc-shadow-card), 0 0 0 1px var(--wdc-accent-glow);
  border-color: var(--wdc-accent-glow);
}
.stat-tile.clickable.active {
  background: var(--el-color-primary-light-9);
  outline: 2px solid var(--el-color-primary-light-5);
}
.stat-tile.clickable:focus-visible,
.session-toggle:focus-visible,
.session-pill.clickable:focus-visible {
  outline: 2px solid var(--el-color-primary);
  outline-offset: 2px;
}
.stat-num { font-size: 20px; font-weight: 600; }
.stat-label { font-size: 0.82rem; color: var(--el-text-color-secondary);
  font-family: var(--wdc-font-display);
}
.activity-filters {
  display: flex; flex-wrap: wrap; gap: 12px; align-items: center;
  padding: var(--wdc-space-2) 0;
}
/* The gap spaces the buttons; Element's sibling margin indented a wrapped one. */
.activity-filters :deep(.el-button + .el-button) { margin-left: 0; }
.total-count { font-size: 12px; }

/* Sessions view — denser table-like layout instead of separate cards.
   Rule of thumb: a 13" laptop should fit at least ~12 collapsed
   sessions on screen. Each session is one compact row; only its
   highlight (left edge color, expanded body) sets it apart. */
.sessions-list {
  display: flex;
  flex-direction: column;
  border: 1px solid var(--wdc-border);
  border-radius: var(--wdc-radius);
  overflow: hidden;
  background: var(--wdc-surface);
  box-shadow: var(--wdc-shadow-sm);
}
.session-card {
  border-bottom: 1px solid var(--wdc-border);
  border-left: 3px solid transparent;
}
.session-card:last-child { border-bottom: none; }
.session-card.has-destructive { border-left-color: var(--el-color-danger); }
.session-card.has-error { border-left-color: var(--el-color-danger); background: var(--el-color-danger-light-9); }
.session-toggle {
  display: inline-grid;
  place-items: center;
  padding: 0;
  border: 0;
  background: none;
  color: inherit;
  cursor: pointer;
}
.session-header {
  display: flex; align-items: center; gap: 10px;
  padding: var(--wdc-space-2) var(--wdc-space-3-5);
  background: var(--wdc-surface-2);
  cursor: pointer;
  user-select: none;
  font-size: 12px;
  transition: background 0.12s;
}
.session-header:hover { background: var(--wdc-hover); }
.session-header .chev { transition: transform 0.15s; font-size: 12px; flex-shrink: 0; }
.session-header .chev.rotated { transform: rotate(90deg); }
.session-header .at { flex-shrink: 0; }
.session-header .dur-range { flex-shrink: 0; }
.session-counts {
  margin-left: auto;
  display: flex; gap: 4px;
  align-items: center;
  flex-shrink: 0;
}
.count-pill {
  padding: var(--wdc-space-0-5) var(--wdc-space-2-5);
  border-radius: var(--wdc-radius-full);
  font-size: 11px;
  font-weight: 700;
  background: var(--wdc-surface-2);
  border: 1px solid var(--wdc-border);
}
.count-pill.read { background: var(--el-color-info-light-7); color: var(--el-color-info); }
.count-pill.mutate { background: var(--el-color-warning-light-7); color: var(--el-color-warning); }
.count-pill.destructive { background: var(--el-color-danger-light-7); color: var(--el-color-danger); }
.count-pill.error { background: var(--el-color-danger); color: white; }
.session-body { background: var(--wdc-surface); }

/* Flat view & shared rows */
.activity-timeline {
  display: flex; flex-direction: column;
  border: 1px solid var(--wdc-border);
  border-radius: var(--wdc-radius);
  overflow: hidden;
  background: var(--wdc-surface);
  box-shadow: var(--wdc-shadow-sm);
}
.activity-group { border-bottom: 1px solid var(--wdc-border); }
.activity-group:last-child { border-bottom: none; }
.collapsed-reads-row {
  display: flex; align-items: center; gap: 10px;
  padding: var(--wdc-space-2) var(--wdc-space-3-5);
  background: var(--wdc-surface-2);
  cursor: pointer;
  font-size: 12px;
  transition: background 0.12s;
}
.collapsed-reads-row:hover { background: var(--wdc-hover); }
.collapsed-reads-row .chev { font-size: 10px; }
.call-row {
  display: flex; align-items: center; gap: 8px; flex-wrap: wrap;
  padding: var(--wdc-space-2-5) var(--wdc-space-3-5);
  font-size: 12px;
  border-top: 1px solid var(--wdc-border);
  transition: background 0.12s;
}
.session-body .call-row:first-child { border-top: none; }
.call-row:hover { background: var(--wdc-hover); }
.call-row.danger-destructive { background: var(--el-color-danger-light-9); }
.call-row.clickable-row { cursor: pointer; }
.call-row.expanded { background: var(--wdc-accent-dim); }
.row-detail {
  padding: var(--wdc-space-3) var(--wdc-space-4-5) var(--wdc-space-3-5) var(--wdc-space-6);
  background: var(--wdc-surface-2);
  border-top: 1px dashed var(--wdc-border);
  font-size: 12px;
}
.detail-grid {
  display: grid;
  grid-template-columns: 120px 1fr;
  gap: var(--wdc-space-1) var(--wdc-space-3);
}
.detail-label {
  color: var(--el-text-color-secondary);
  font-size: 10px;
  letter-spacing: 0.5px;
  padding-top: var(--wdc-space-0-5);
  font-family: var(--wdc-font-display);
}
.detail-value { word-break: break-all; }
.detail-value.clickable { cursor: pointer; color: var(--el-color-primary); }
.detail-error { color: var(--el-color-danger); }
.detail-args { margin-top: 8px; }
.args-full {
  background: var(--wdc-surface-2);
  border: 1px solid var(--wdc-border);
  border-radius: var(--wdc-radius-sm);
  padding: var(--wdc-space-2-5) var(--wdc-space-3);
  margin: var(--wdc-space-1) 0;
  font-size: 11px;
  max-height: 200px;
  overflow: auto;
  white-space: pre-wrap;
  word-break: break-all;
  font-family: 'JetBrains Mono', monospace;
}
/* Dot moved to HealthStatusDot shared primitive (plan §6). */
.tool-name { font-weight: 600; }
.args-preview { color: var(--el-text-color-secondary); }
.session-pill, .caller-pill {
  padding: var(--wdc-space-0-5) var(--wdc-space-2);
  background: var(--wdc-surface-2);
  border: 1px solid var(--wdc-border);
  border-radius: var(--wdc-radius-full);
  font-size: 10px;
  font-weight: 500;
}
.session-pill.clickable {
  cursor: pointer;
  user-select: none;
  transition: background 0.15s;
}
.session-pill.clickable:hover {
  background: var(--el-color-primary-light-7);
  color: var(--el-color-primary);
}
.dur, .at, .dur-range { font-size: 11px; }
.activity-pagination { display: flex; justify-content: flex-end; }
/* Light theme: small text on the pink destructive row needs >= 4.5:1. */
html:not(.dark) .call-row.danger-destructive .el-tag--danger { color: oklch(40% 0.17 27); }
html:not(.dark) .call-row .dur { color: var(--wdc-text-2); }
.mono { font-family: ui-monospace, 'JetBrains Mono', Consolas, monospace; }
.muted { color: var(--el-text-color-secondary); }
.time-range { margin-left: auto; }
/* Light theme: danger red on its light tint was 4.46:1, just under AA. */
html:not(.dark) .count-pill.destructive { color: oklch(40% 0.17 27); }
</style>
