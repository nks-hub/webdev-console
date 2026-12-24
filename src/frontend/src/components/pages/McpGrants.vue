<template>
  <div class="page mcp-grants-page">
    <div class="page-header">
      <h2>{{ t('mcpGrants.title') }}</h2>
      <div class="actions">
        <el-button :loading="loading" @click="refresh" :icon="Refresh">
          {{ t('mcpGrants.refresh') }}
        </el-button>
        <el-button @click="testMatchDialogOpen = true" :icon="Search">
          {{ t('mcpGrants.testMatch.button') }}
        </el-button>
        <el-button
          :disabled="grants.length === 0"
          :icon="Download"
          @click="onExportJson"
        >
          {{ t('mcpGrants.exportJson') }}
        </el-button>
        <el-button :loading="importing" @click="triggerImportPicker" :icon="Upload">
          {{ t('mcpGrants.importJson') }}
        </el-button>
        <input
          ref="importFileInput"
          type="file"
          accept="application/json,.json"
          style="display:none"
          @change="onImportFileChosen"
        />
        <el-button :loading="sweeping" @click="onSweepNow" :icon="Delete">
          {{ t('mcpGrants.sweepNow') }}
        </el-button>
        <el-button type="primary" @click="createDialogOpen = true" :icon="Plus">
          {{ t('mcpGrants.newGrant') }}
        </el-button>
      </div>
    </div>

    <p class="muted">{{ t('mcpGrants.description') }}</p>

    <!-- Phase 7.5+++ — usage filter built on match telemetry. Three
         buckets: All / In-use (matchCount>0) / Deadweight (never matched
         AND >7d old). Counts inline so operators see the breakdown
         without flipping. -->
    <div v-if="grants.length > 0" class="usage-toolbar">
      <el-radio-group v-model="usageFilter" size="small">
        <el-radio-button value="all">
          {{ t('mcpGrants.usage.all') }} ({{ grants.length }})
        </el-radio-button>
        <el-radio-button value="inuse">
          {{ t('mcpGrants.usage.inuse') }} ({{ inUseCount }})
        </el-radio-button>
        <el-radio-button value="deadweight">
          {{ t('mcpGrants.usage.deadweight') }} ({{ deadweightCount }})
        </el-radio-button>
      </el-radio-group>
      <!-- Phase 7.5+++ — scope_type narrowing. Hidden when only one
           scope type is present (common single-AI installs). Counts
           computed from current grants list so they reflect reality. -->
      <el-select
        v-if="scopeTypeOptions.length > 1"
        v-model="scopeTypeFilter"
        clearable size="small"
        :placeholder="t('mcpGrants.scopeFilter.placeholder')"
        class="scope-filter"
      >
        <el-option v-for="opt in scopeTypeOptions" :key="opt.value"
          :value="opt.value" :label="scopeLabel(opt.value)">
          <span>{{ scopeLabel(opt.value) }} <span class="muted">({{ opt.count }})</span></span>
        </el-option>
      </el-select>
      <span v-if="deadweightCount > 0" class="muted hint">
        {{ t('mcpGrants.usage.deadweightHint', { days: DEADWEIGHT_AGE_DAYS }) }}
      </span>
      <!-- Phase 7.5+++ — target= URL filter from the DeploySettings badge
           link. Inline removable tag so operators see why their list is
           narrowed and can clear it without touching the URL. -->
      <el-tag
        v-if="targetFilter"
        type="info"
        closable
        size="small"
        class="target-filter-tag"
        @close="clearTargetFilter"
      >
        {{ t('mcpGrants.targetFilterTag', { target: targetFilter }) }}
      </el-tag>
      <el-tag
        v-if="kindFilter"
        type="info"
        closable
        size="small"
        class="target-filter-tag"
        @close="clearKindFilter"
      >
        {{ t('mcpGrants.kindFilterTag', { kind: kindFilter }) }}
      </el-tag>
      <!-- Phase 7.5+++ — audit view toggle. Off by default; on flips
           the fetch to ?includeRevoked=true so operators see the full
           historical set including soft-revoked rows. -->
      <el-checkbox
        v-model="includeRevoked"
        size="small"
        @change="onIncludeRevokedChange"
      >
        {{ t('mcpGrants.includeRevokedLabel') }}
      </el-checkbox>
      <!-- One-click bulk revoke for the deadweight bucket. Surfaces only
           when the filter is on Deadweight AND there's something to act
           on, so it reads as a contextual action rather than a global
           danger button. -->
      <el-button
        v-if="usageFilter === 'deadweight' && deadweightCount > 0"
        type="danger" size="small" plain
        :loading="revokingDeadweight"
        @click="onRevokeAllDeadweight"
      >
        {{ t('mcpGrants.usage.revokeAllDeadweight', { n: deadweightCount }) }}
      </el-button>
    </div>

    <el-alert
      v-if="!loading && grants.length === 0"
      :title="t('mcpGrants.empty.title')"
      :description="t('mcpGrants.empty.description')"
      type="info"
      show-icon
      :closable="false"
    />

    <!-- Phase 7.5+++ — bulk revoke toolbar. Mirrors McpIntents pattern:
         hidden when nothing selected; shows count + clear + revoke. -->
    <div v-if="selectedGrants.length > 0" class="bulk-toolbar">
      <span class="muted">{{ t('mcpGrants.bulk.selected', { n: selectedGrants.length }) }}</span>
      <el-button size="small" @click="clearSelection">{{ t('mcpGrants.bulk.clear') }}</el-button>
      <el-button
        type="danger" size="small" plain
        :loading="bulkRevoking"
        @click="onBulkRevoke"
      >
        {{ t('mcpGrants.bulk.revokeBtn', { n: selectedGrants.length }) }}
      </el-button>
    </div>

    <el-alert
      v-if="grants.length > 0 && filteredGrants.length === 0"
      :title="t('mcpGrants.usage.emptyForFilter')"
      type="info"
      show-icon
      :closable="false"
    />

    <el-table
      v-if="filteredGrants.length > 0"
      ref="tableRef"
      :data="filteredGrants" stripe size="small" class="grants-table"
      :row-class-name="rowClassName"
      @selection-change="onSelectionChange"
    >
      <el-table-column type="selection" width="40" />
      <el-table-column prop="scopeType" :label="t('mcpGrants.col.scope')" min-width="190">
        <template #default="{ row }">
          <el-tag :type="scopeTagType(row.scopeType)" size="small">{{ scopeLabel(row.scopeType) }}</el-tag>
        </template>
      </el-table-column>
      <el-table-column prop="scopeValue" :label="t('mcpGrants.col.scopeValue')" min-width="210">
        <template #default="{ row }">
          <code v-if="row.scopeValue" class="mono" :title="row.scopeValue">{{ truncate(row.scopeValue, 22) }}</code>
          <span v-else class="muted">{{ t('mcpGrants.scope.everyClient') }}</span>
        </template>
      </el-table-column>
      <el-table-column prop="kindPattern" :label="t('mcpGrants.col.kind')" min-width="200">
        <template #default="{ row }">
          <!-- The human label first, the id the daemon matches below it.
               '*' has no single label. -->
          <template v-if="row.kindPattern === '*'">{{ t('mcpGrants.dialog.anyKind') }}</template>
          <template v-else>
            <div>{{ exactKindLabel(row.kindPattern) || row.kindPattern }}</div>
            <code v-if="exactKindLabel(row.kindPattern)" class="mono kind-id">{{ row.kindPattern }}</code>
          </template>
        </template>
      </el-table-column>
      <el-table-column prop="targetPattern" :label="t('mcpGrants.col.target')" min-width="160">
        <template #default="{ row }">
          <code class="mono">{{ row.targetPattern }}</code>
          <div v-if="ruleHasHost(row)" class="muted">{{ t('mcpGrants.onHost', { host: row.hostPattern }) }}</div>
        </template>
      </el-table-column>
      <el-table-column prop="grantedAt" :label="t('mcpGrants.col.grantedAt')" min-width="170">
        <template #default="{ row }">{{ formatDate(row.grantedAt) }}</template>
      </el-table-column>
      <el-table-column prop="expiresAt" :label="t('mcpGrants.col.expires')" min-width="200">
        <template #default="{ row }">
          <template v-if="row.expiresAt">
            <span :class="{ 'expires-soon': isExpiringSoon(row.expiresAt) }">
              {{ formatDate(row.expiresAt) }}
            </span>
            <span v-if="isExpiringSoon(row.expiresAt)"
                  class="expires-soon-badge"
                  :title="t('mcpGrants.expiringSoonTooltip')">
              ⏱ {{ formatExpiresIn(row.expiresAt) }}
            </span>
          </template>
          <el-tag v-else type="warning" size="small">{{ t('mcpGrants.permanent') }}</el-tag>
        </template>
      </el-table-column>
      <el-table-column v-if="hasAnyCooldown" prop="minCooldownSeconds"
        :label="t('mcpGrants.col.cooldown')" width="130" sortable>
        <template #default="{ row }">
          <span v-if="(row.minCooldownSeconds ?? 0) === 0" class="muted">—</span>
          <template v-else>
            <code class="mono">{{ formatCooldown(row.minCooldownSeconds) }}</code>
            <span v-if="cooldownActiveSec(row) > 0" class="cooldown-badge"
              :title="t('mcpGrants.cooldownActiveTooltip')">
              ⏸ {{ formatCooldown(cooldownActiveSec(row)) }}
            </span>
          </template>
        </template>
      </el-table-column>
      <el-table-column prop="matchCount" :label="t('mcpGrants.col.matchCount')" width="140" sortable>
        <template #default="{ row }">
          <el-tag v-if="isDeadweight(row)" type="warning" size="small" effect="dark"
            :title="t('mcpGrants.matches.deadweightTooltip', { days: DEADWEIGHT_AGE_DAYS })">
            {{ t('mcpGrants.matches.deadweight') }}
          </el-tag>
          <el-tag v-else-if="(row.matchCount ?? 0) === 0" type="info" size="small" effect="plain">
            {{ t('mcpGrants.matches.none') }}
          </el-tag>
          <!-- Phase 7.5+++ — clickable count drills down to McpIntents
               filtered by matchedGrantId. Cross-tab nav via router. -->
          <a v-else
            class="match-link"
            href="javascript:void(0)"
            :title="t('mcpGrants.matches.drilldownTooltip', { id: row.id })"
            @click="goToMatchedIntents(row.id)">
            <strong>{{ row.matchCount }}</strong>
            <span v-if="row.lastMatchedAt" class="muted last-match">
              · {{ formatRelative(row.lastMatchedAt) }}
            </span>
          </a>
        </template>
      </el-table-column>
      <el-table-column prop="note" :label="t('mcpGrants.col.note')" min-width="200">
        <template #default="{ row }"><span class="muted">{{ row.note || '—' }}</span></template>
      </el-table-column>
      <el-table-column :label="t('mcpGrants.col.actions')" width="120" fixed="right">
        <template #default="{ row }">
          <el-button type="danger" size="small" plain @click="revoke(row.id)">
            {{ t('mcpGrants.revoke') }}
          </el-button>
        </template>
      </el-table-column>
    </el-table>

    <!-- Phase 7.5+++ — pagination. Hidden when total fits on one page;
         shows when filtered set crosses pageSize. -->
    <el-pagination
      v-if="totalGrants > pageSize"
      v-model:current-page="currentPage"
      v-model:page-size="pageSize"
      :total="totalGrants"
      :page-sizes="[20, 50, 100, 200]"
      layout="total, sizes, prev, pager, next, jumper"
      class="grants-pagination"
      @current-change="refresh"
      @size-change="refresh"
    />

    <!-- Phase 7.5+++ — Test match dialog. Dry-run query that hits the
         same FindMatchingActiveAsync path the validator uses, so the
         result tells operators exactly which grant would auto-confirm
         (or that none would). -->
    <el-dialog v-model="testMatchDialogOpen" :title="t('mcpGrants.testMatch.title')" width="520">
      <p class="muted" style="margin-top: 0">{{ t('mcpGrants.testMatch.description') }}</p>
      <el-form :model="testMatchForm" label-width="200px" size="small">
        <el-form-item :label="t('mcpGrants.testMatch.sessionId')">
          <el-input v-model="testMatchForm.sessionId"
            :placeholder="t('mcpGrants.testMatch.sessionIdPlaceholder')" clearable />
        </el-form-item>
        <el-form-item :label="t('mcpGrants.testMatch.instanceId')">
          <el-input v-model="testMatchForm.instanceId"
            :placeholder="t('mcpGrants.testMatch.instanceIdPlaceholder')" clearable />
        </el-form-item>
        <el-form-item :label="t('mcpGrants.testMatch.apiKeyId')">
          <el-input v-model="testMatchForm.apiKeyId"
            :placeholder="t('mcpGrants.testMatch.apiKeyIdPlaceholder')" clearable />
        </el-form-item>
        <el-form-item :label="t('mcpGrants.testMatch.kind')" required>
          <el-input v-model="testMatchForm.kind"
            :placeholder="t('mcpGrants.testMatch.kindPlaceholder')" />
        </el-form-item>
        <el-form-item :label="t('mcpGrants.testMatch.target')" required>
          <el-input v-model="testMatchForm.target"
            :placeholder="t('mcpGrants.testMatch.targetPlaceholder')" />
        </el-form-item>
        <el-form-item :label="t('mcpGrants.dialog.host')">
          <el-input v-model="testMatchForm.host" :placeholder="t('mcpGrants.testMatch.hostPlaceholder')" clearable />
        </el-form-item>
      </el-form>

      <div v-if="testMatchResult !== null" class="test-match-result"
           :class="{ ok: testMatchResult.matched, none: !testMatchResult.matched }">
        <template v-if="testMatchResult.matched">
          <strong>✓ {{ t('mcpGrants.testMatch.resultMatch') }}</strong>
          <div class="muted" style="margin-top: var(--wdc-space-1); font-size: 12px">
            <div>{{ t('mcpGrants.testMatch.resultId') }} <code class="mono">{{ testMatchResult.grant?.id }}</code></div>
            <div>{{ t('mcpGrants.col.scope') }}: {{ scopeLabel(testMatchResult.grant?.scopeType ?? '') }}<code v-if="testMatchResult.grant?.scopeValue" class="mono"> = {{ testMatchResult.grant.scopeValue }}</code></div>
            <div>{{ t('mcpGrants.col.kind') }}: <code class="mono">{{ testMatchResult.grant?.kindPattern }}</code> · {{ t('mcpGrants.col.target') }}: <code class="mono">{{ testMatchResult.grant?.targetPattern }}</code><template v-if="testMatchResult.grant && ruleHasHost(testMatchResult.grant)"> · {{ t('mcpGrants.onHost', { host: testMatchResult.grant.hostPattern }) }}</template></div>
            <div>{{ t('mcpGrants.testMatch.previousMatches', { n: testMatchResult.grant?.matchCount ?? 0 }) }}</div>
          </div>
        </template>
        <template v-else>
          <strong>✗ {{ t(testMatchResult.blockedBy ? 'mcpGrants.testMatch.resultBlocked' : 'mcpGrants.testMatch.resultNoMatch') }}</strong>
          <div class="muted" style="margin-top: var(--wdc-space-1); font-size: 12px">
            {{ t(`mcpGrants.testMatch.${blockedKey(testMatchResult)}`) }}
            <div v-if="testMatchResult.grant">{{ t('mcpGrants.testMatch.resultId') }} <code class="mono">{{ testMatchResult.grant.id }}</code></div>
          </div>
        </template>
      </div>

      <template #footer>
        <el-button @click="testMatchDialogOpen = false">{{ t('common.close') }}</el-button>
        <el-button type="primary" :loading="testingMatch"
          :disabled="!testMatchForm.kind.trim() || !testMatchForm.target.trim()"
          @click="onRunTestMatch">
          {{ t('mcpGrants.testMatch.run') }}
        </el-button>
      </template>
    </el-dialog>

    <!-- Create grant dialog -->
    <el-dialog v-model="createDialogOpen" :title="t('mcpGrants.dialog.title')" width="520">
      <el-form :model="form" label-width="200px" size="small">
        <el-form-item :label="t('mcpGrants.dialog.scopeType')">
          <el-select v-model="form.scopeType" @change="onScopeTypeChange">
            <el-option v-for="s in SCOPE_TYPES" :key="s" :label="scopeLabel(s)" :value="s" />
          </el-select>
          <div class="hint">{{ t(`mcpGrants.scope.${scopeKey(form.scopeType)}Hint`) }}</div>
        </el-form-item>
        <!-- Session and client ids are random or derived by the MCP server,
             so offer the ones WDC has seen instead of asking to type them. -->
        <el-form-item v-if="form.scopeType !== 'always'" :label="t('mcpGrants.dialog.scopeValue')">
          <el-select
            v-model="form.scopeValue"
            filterable
            allow-create
            default-first-option
            :placeholder="scopeValuePlaceholder"
            :no-data-text="t('mcpGrants.dialog.noKnownValues')"
          >
            <el-option v-for="v in knownScopeValues" :key="v" :label="v" :value="v" />
          </el-select>
        </el-form-item>
        <el-form-item :label="t('mcpGrants.dialog.kindPattern')">
          <el-select v-model="form.kindPattern" filterable :placeholder="t('mcpGrants.dialog.kindInvalid')">
            <el-option :label="t('mcpGrants.dialog.anyKind')" value="*" />
            <el-option v-for="k in kindOptions" :key="k.id" :label="k.label" :value="k.id" />
          </el-select>
          <div v-if="form.kindPattern === '*'" class="hint">{{ t('mcpGrants.dialog.anyKindHint') }}</div>
        </el-form-item>
        <el-form-item :label="t('mcpGrants.dialog.targetPattern')">
          <el-input v-model="form.targetPattern"
            :placeholder="t('mcpGrants.dialog.targetPatternPlaceholder')" />
          <div class="hint">{{ t('mcpGrants.dialog.targetHint') }}</div>
        </el-form-item>
        <el-form-item :label="t('mcpGrants.dialog.host')">
          <el-input v-model="form.hostPattern" />
          <div class="hint">{{ t('mcpGrants.dialog.hostHint') }}</div>
        </el-form-item>
        <el-form-item :label="t('mcpGrants.dialog.expiry')">
          <el-radio-group v-model="form.expiryMode">
            <el-radio value="permanent">{{ t('mcpGrants.dialog.expiryPermanent') }}</el-radio>
            <el-radio value="30m">{{ t('mcpGrants.dialog.expiry30m') }}</el-radio>
            <el-radio value="2h">{{ t('mcpGrants.dialog.expiry2h') }}</el-radio>
            <el-radio value="24h">{{ t('mcpGrants.dialog.expiry24h') }}</el-radio>
          </el-radio-group>
        </el-form-item>
        <el-form-item :label="t('mcpGrants.dialog.cooldown')">
          <el-input-number v-model="form.minCooldownSeconds"
            :min="0" :max="86400" controls-position="right" style="width: 130px" />
          <span class="hint" style="margin-left: var(--wdc-space-2)">{{ t('mcpGrants.dialog.cooldownSuffix') }}</span>
          <div class="hint" style="margin-top: var(--wdc-space-1)">{{ t('mcpGrants.dialog.cooldownHint') }}</div>
        </el-form-item>
        <el-form-item :label="t('mcpGrants.dialog.note')">
          <el-input v-model="form.note" type="textarea" :rows="2" :placeholder="t('mcpGrants.dialog.notePlaceholder')" />
        </el-form-item>
      </el-form>
      <template #footer>
        <el-button @click="createDialogOpen = false">{{ t('common.cancel') }}</el-button>
        <el-button type="primary" :loading="creating" @click="submitCreate">
          {{ t('mcpGrants.dialog.create') }}
        </el-button>
      </template>
    </el-dialog>
  </div>
</template>

<script setup lang="ts">
import { computed, onActivated, onBeforeUnmount, onMounted, ref, watch } from 'vue'
import { useI18n } from 'vue-i18n'
import { useRoute, useRouter } from 'vue-router'
import { ElMessage, ElMessageBox } from 'element-plus'
import { Refresh, Plus, Delete, Search, Download, Upload } from '@element-plus/icons-vue'
import {
  listMcpGrants, createMcpGrant, revokeMcpGrant, sweepMcpGrantsNow,
  testMatchMcpGrant, importMcpGrants, subscribeEventsMap,
  listMcpKinds, fetchIntentInventory, fetchMcpToolCalls,
  type McpGrantRow, type McpGrantScopeType, type McpGrantTestMatchResult, type McpKindRow,
} from '../../api/daemon'
import { mcpKindLabel } from '../../utils/mcpKindLabel'

const { t, te } = useI18n()

// Broadest first: a grant for every AI client is the only scope an
// operator can set up before any AI client has connected.
const SCOPE_TYPES: McpGrantScopeType[] = ['always', 'api_key', 'session', 'instance']

function scopeKey(scope: string): string {
  return scope === 'api_key' ? 'apiKey' : scope
}

function scopeLabel(scope: string): string {
  const key = `mcpGrants.scope.${scopeKey(scope)}`
  return te(key) ? t(key) : scope
}
const router = useRouter()
const route = useRoute()
const loading = ref(false)
const grants = ref<McpGrantRow[]>([])

// Phase 7.5+++ — drilldown to McpIntents filtered by this grant id.
// Uses URL query so deep-links work + the back button restores state.
function goToMatchedIntents(grantId: string): void {
  void router.push({ path: '/mcp/intents', query: { matchedGrantId: grantId } })
}

// Phase 7.5+++ — bulk-revoke selection state. Mirrors McpIntents:
// el-table emits selection-change with FULL set; we mirror it as a
// reactive ref so the toolbar count + revoke button derive cleanly.
const selectedGrants = ref<McpGrantRow[]>([])
const bulkRevoking = ref(false)
const tableRef = ref<unknown>(null)

// Phase 7.5+++ — manual sweep trigger ("clean now" button).
const sweeping = ref(false)

// Phase 7.5+++ — pagination state. `totalGrants` comes from server's
// `total` field; `grants` is the current page only. Page changes
// trigger refresh. Default 50 to match daemon default.
const currentPage = ref(1)
const pageSize = ref(50)
const totalGrants = ref(0)

// Phase 7.5+++ — audit view: when on, fetches with ?includeRevoked=true
// so soft-revoked rows appear too (visually muted in the table).
const includeRevoked = ref<boolean>(route.query.audit === '1' || route.query.audit === 'true')
function onIncludeRevokedChange(): void {
  void refresh()
  // Phase 7.5+++ — sync audit toggle to URL ?audit=1 so deep-links land
  // in audit view and the recipient sees the same revoked rows.
  const desired = includeRevoked.value ? '1' : ''
  const current = (route.query.audit as string | undefined) ?? ''
  if (current === desired) return
  const { audit: _, ...rest } = route.query
  void router.replace({
    path: route.path,
    query: desired ? { ...rest, audit: desired } : rest,
  })
}
watch(() => route.query.audit, (q) => {
  const next = q === '1' || q === 'true'
  if (next !== includeRevoked.value) {
    includeRevoked.value = next
    void refresh()
  }
})

// Phase 7.5+++ — backup/migration export. Pure client-side Blob download
// of the currently-loaded grant set (respects the audit toggle: off →
// active only, on → full audit including revoked). Includes a small
// envelope header (timestamp + format version) so future imports can
// reject incompatible payloads.
// Phase 7.5+++ — bulk import from a previously-exported envelope.
// Skips dup ids server-side, so re-importing the same backup is safe.
const importing = ref(false)
const importFileInput = ref<HTMLInputElement | null>(null)

function triggerImportPicker(): void {
  importFileInput.value?.click()
}

async function onImportFileChosen(ev: Event): Promise<void> {
  const target = ev.target as HTMLInputElement
  const file = target.files?.[0]
  if (!file) return
  importing.value = true
  try {
    const text = await file.text()
    const r = await importMcpGrants(text)
    if (r.errors.length === 0) {
      ElMessage.success(t('mcpGrants.importToast', { imported: r.imported, skipped: r.skipped }))
    } else {
      ElMessage.warning(t('mcpGrants.importPartial', {
        imported: r.imported, skipped: r.skipped, failed: r.errors.length,
      }))
    }
    await refresh()
  } catch (e) {
    ElMessage.error(t('mcpGrants.importFailed', { error: (e as Error).message }))
  } finally {
    importing.value = false
    // Allow picking the same file again immediately.
    if (target) target.value = ''
  }
}

function onExportJson(): void {
  if (grants.value.length === 0) return
  const payload = {
    formatVersion: 1,
    exportedAt: new Date().toISOString(),
    includeRevoked: includeRevoked.value,
    count: grants.value.length,
    entries: grants.value,
  }
  const blob = new Blob([JSON.stringify(payload, null, 2)], { type: 'application/json' })
  const url = URL.createObjectURL(blob)
  const stamp = new Date().toISOString().replace(/[:.]/g, '-').slice(0, 19)
  const a = document.createElement('a')
  a.href = url
  a.download = `mcp-grants-${stamp}.json`
  document.body.appendChild(a)
  a.click()
  document.body.removeChild(a)
  URL.revokeObjectURL(url)
  ElMessage.success(t('mcpGrants.exportToast', { n: grants.value.length }))
}

// Phase 7.5+++ — dry-run test-match dialog state.
const testMatchDialogOpen = ref(false)
const testingMatch = ref(false)
const testMatchResult = ref<McpGrantTestMatchResult | null>(null)
const testMatchForm = ref({
  sessionId: '', instanceId: '', apiKeyId: '',
  kind: 'deploy', target: 'blog.loc', host: '',
})

const BLOCKED_KEYS = {
  always_confirm: 'blockedAlwaysConfirm', catch_all: 'blockedCatchAll', cooldown: 'blockedCooldown',
} as const
function blockedKey(result: McpGrantTestMatchResult): string {
  return result.blockedBy ? BLOCKED_KEYS[result.blockedBy] : 'resultNoMatchHint'
}

async function onRunTestMatch(): Promise<void> {
  if (testingMatch.value) return
  testingMatch.value = true
  try {
    testMatchResult.value = await testMatchMcpGrant({
      sessionId:  testMatchForm.value.sessionId.trim() || null,
      instanceId: testMatchForm.value.instanceId.trim() || null,
      apiKeyId:   testMatchForm.value.apiKeyId.trim() || null,
      kind:       testMatchForm.value.kind.trim(),
      target:     testMatchForm.value.target.trim(),
      host:       testMatchForm.value.host.trim() || null,
    })
  } catch (e) {
    ElMessage.error((e as Error).message)
    testMatchResult.value = null
  } finally {
    testingMatch.value = false
  }
}

// Phase 7.5+++ — usage filter built on telemetry. "Deadweight" =
// grant has never matched (matchCount=0) AND was minted >7 days ago.
// The 7-day window is hardcoded to match the operator-facing hint
// text; if it ever becomes settings-driven, change in both places.
const DEADWEIGHT_AGE_DAYS = 7
type UsageFilter = 'all' | 'inuse' | 'deadweight'
function parseUsageQuery(): UsageFilter {
  const q = typeof route.query.usage === 'string' ? route.query.usage : ''
  return q === 'inuse' || q === 'deadweight' ? q : 'all'
}
// Phase 7.5+++ — usage filter sourced from URL ?usage=. Lets the McpHub
// stats card click on deadweight count deep-link directly to the
// Deadweight slice. Bidirectional sync below.
const usageFilter = ref<UsageFilter>(parseUsageQuery())
watch(() => route.query.usage, () => { usageFilter.value = parseUsageQuery() })
watch(usageFilter, (next) => {
  const current = typeof route.query.usage === 'string' ? route.query.usage : ''
  const desired = next === 'all' ? '' : next
  if (current === desired) return
  const { usage: _, ...rest } = route.query
  void router.replace({
    path: route.path,
    query: desired ? { ...rest, usage: desired } : rest,
  })
})

// Phase 7.5+++ — row-class helper for the el-table. Greys out revoked
// rows in audit view so they're clearly historical, not active.
function rowClassName({ row }: { row: McpGrantRow }): string {
  return row.revokedAt ? 'grant-row-revoked' : ''
}

function isDeadweight(g: McpGrantRow): boolean {
  if ((g.matchCount ?? 0) > 0) return false
  try {
    const ageMs = Date.now() - new Date(g.grantedAt).getTime()
    return ageMs > DEADWEIGHT_AGE_DAYS * 86_400_000
  } catch { return false }
}

const inUseCount = computed(() =>
  grants.value.filter((g) => (g.matchCount ?? 0) > 0).length)
const deadweightCount = computed(() =>
  grants.value.filter(isDeadweight).length)

// Phase 7.5+++ — scope_type filter (combines with usage tri-state).
// Phase 7.5+++ — scopeType filter URL sync. Consistent with target/kind/usage.
const scopeTypeFilter = ref<string | null>(
  typeof route.query.scope === 'string' ? route.query.scope : null,
)
watch(() => route.query.scope, (q) => {
  scopeTypeFilter.value = typeof q === 'string' ? q : null
})
watch(scopeTypeFilter, (next) => {
  const current = (route.query.scope as string | undefined) ?? null
  const desired = next || null
  if (current === desired) return
  const { scope: _, ...rest } = route.query
  void router.replace({
    path: route.path,
    query: desired ? { ...rest, scope: desired } : rest,
  })
})

// Phase 7.5+++ — target filter sourced from URL ?target=. Driven by the
// per-site MCP grants badge in DeploySettings header. Matches grants
// where targetPattern is the exact target OR the wildcard '*' (which
// applies to all domains). Two-way bound back to the URL so the
// browser back/forward buttons work as expected.
// (route hoisted to top of script — earlier code paths in this same
// file referenced it before this declaration.)
const targetFilter = ref<string>(
  typeof route.query.target === 'string' ? route.query.target : '',
)
function clearTargetFilter(): void {
  targetFilter.value = ''
  const { target: _, ...rest } = route.query
  void router.replace({ path: route.path, query: rest })
}
watch(() => route.query.target, (q) => {
  targetFilter.value = typeof q === 'string' ? q : ''
})

// Phase 7.5+++ — symmetric ?kind= filter. Driven by the McpKinds page
// auto-approve column click. Matches grants where kindPattern is the
// exact kind id OR the wildcard '*'.
const kindFilter = ref<string>(
  typeof route.query.kind === 'string' ? route.query.kind : '',
)
function clearKindFilter(): void {
  kindFilter.value = ''
  const { kind: _, ...rest } = route.query
  void router.replace({ path: route.path, query: rest })
}
watch(() => route.query.kind, (q) => {
  kindFilter.value = typeof q === 'string' ? q : ''
})

const scopeTypeOptions = computed(() => {
  const counts = new Map<string, number>()
  for (const g of grants.value) {
    counts.set(g.scopeType, (counts.get(g.scopeType) ?? 0) + 1)
  }
  // Stable order matching the Create dialog: session, api_key, instance, always.
  const order = ['session', 'api_key', 'instance', 'always']
  return order
    .filter((s) => counts.has(s))
    .map((value) => ({ value, count: counts.get(value) ?? 0 }))
})

const filteredGrants = computed<McpGrantRow[]>(() => {
  let rows = grants.value
  if (scopeTypeFilter.value) {
    rows = rows.filter((g) => g.scopeType === scopeTypeFilter.value)
  }
  if (targetFilter.value) {
    const t = targetFilter.value.toLowerCase()
    rows = rows.filter((g) => {
      const tp = (g.targetPattern || '').toLowerCase()
      return tp === '*' || tp === t
    })
  }
  if (kindFilter.value) {
    const k = kindFilter.value.toLowerCase()
    rows = rows.filter((g) => {
      const kp = (g.kindPattern || '').toLowerCase()
      return kp === '*' || kp === k
    })
  }
  switch (usageFilter.value) {
    case 'inuse': return rows.filter((g) => (g.matchCount ?? 0) > 0)
    case 'deadweight': return rows.filter(isDeadweight)
    default: return rows
  }
})

const revokingDeadweight = ref(false)

async function onRevokeAllDeadweight(): Promise<void> {
  if (revokingDeadweight.value) return
  const targets = grants.value.filter(isDeadweight)
  if (targets.length === 0) return
  try {
    await ElMessageBox.confirm(
      t('mcpGrants.usage.revokeAllDeadweightConfirm', {
        n: targets.length, days: DEADWEIGHT_AGE_DAYS,
      }),
      t('mcpGrants.usage.revokeAllDeadweightTitle'),
      {
        type: 'warning',
        confirmButtonText: t('mcpGrants.bulk.confirmRevokeBtn'),
        cancelButtonText: t('common.cancel'),
      },
    )
  } catch { return }

  revokingDeadweight.value = true
  let ok = 0; let failed = 0
  // Serial — matches the bulk-revoke pattern. Daemon DELETEs are
  // cheap; serial keeps the failure surface deterministic.
  for (const target of targets) {
    try {
      await revokeMcpGrant(target.id)
      ok++
    } catch (e) {
      const msg = e instanceof Error ? e.message : String(e)
      if (msg.includes('not_found') || msg.includes('already')) ok++
      else failed++
    }
  }
  revokingDeadweight.value = false
  if (failed === 0) ElMessage.success(t('mcpGrants.bulk.toastOk', { n: ok }))
  else ElMessage.warning(t('mcpGrants.bulk.toastPartial', { ok, failed }))
  await refresh()
}

const createDialogOpen = ref(false)
const creating = ref(false)
const form = ref<{
  scopeType: McpGrantScopeType
  scopeValue: string
  kindPattern: string
  targetPattern: string
  hostPattern: string
  expiryMode: 'permanent' | '30m' | '2h' | '24h'
  note: string
  minCooldownSeconds: number
}>({
  scopeType: 'always',
  scopeValue: '',
  // Chosen by the user: a ready-made "any action, any target" was one click away.
  kindPattern: '',
  targetPattern: '*',
  hostPattern: '*',
  expiryMode: '30m',
  note: '',
  minCooldownSeconds: 0,
})

/** Whether the rule covers one host only. */
function ruleHasHost(rule: { hostPattern?: string }): boolean {
  return !!rule.hostPattern && rule.hostPattern !== '*'
}

const scopeValuePlaceholder = computed(() => {
  switch (form.value.scopeType) {
    case 'session':  return t('mcpGrants.dialog.scopeValuePlaceholder.session')
    case 'api_key':  return t('mcpGrants.dialog.scopeValuePlaceholder.apiKey')
    case 'instance': return t('mcpGrants.dialog.scopeValuePlaceholder.instance')
    default:         return ''
  }
})

// Options for the create dialog, loaded when it opens: registered kinds,
// and the AI clients and sessions WDC has seen (requests carry both,
// the activity log carries sessions).
const dialogKinds = ref<McpKindRow[]>([])
const seenClients = ref<string[]>([])
const seenSessions = ref<string[]>([])

const kindOptions = computed(() => dialogKinds.value
  .map((k) => ({ id: k.id, label: `${mcpKindLabel({ kind: k.id, kindLabel: k.label })} (${k.id})` }))
  .sort((a, b) => a.label.localeCompare(b.label)))

const knownScopeValues = computed(() =>
  form.value.scopeType === 'api_key' ? seenClients.value
    : form.value.scopeType === 'session' ? seenSessions.value
      : [])

async function loadDialogOptions(): Promise<void> {
  const [kinds, intents, calls] = await Promise.all([
    listMcpKinds().catch(() => ({ entries: [] as McpKindRow[] })),
    fetchIntentInventory(200).catch(() => ({ entries: [] })),
    fetchMcpToolCalls(200).catch(() => ({ entries: [] })),
  ])
  dialogKinds.value = kinds.entries
  const distinct = (values: Array<string | null | undefined>) => [...new Set(values.filter((v): v is string => !!v))]
  seenClients.value = distinct(intents.entries.map((e) => e.clientId))
  seenSessions.value = distinct([...intents.entries.map((e) => e.sessionId), ...calls.entries.map((c) => c.sessionId)])
}

watch(createDialogOpen, (open) => { if (open) void loadDialogOptions() })

// Same rule as the daemon's kind ids; '*' is any kind.
const KIND_PATTERN = /^(\*|[a-z][a-z0-9_:]{0,63})$/

// Phase 7.5+++ — subscribe to mcp:grant-changed SSE so the table
// auto-refreshes when ANY caller (banner button, admin dialog, MCP
// CLI, another open tab) creates or revokes a grant. Cleanup on
// unmount keeps EventSource count bounded.
let unsubscribeGrantSse: (() => void) | null = null

onMounted(() => {
  refresh()
  unsubscribeGrantSse = subscribeEventsMap({
    'mcp:grant-changed': () => { void refresh() },
  })
})

// The page is kept alive, so the link can arrive on any visit, not only the first.
onActivated(() => {
  // Quick-grant link from the kinds tab.
  // `?createForKind=database_drop` opens the create dialog with
  // kindPattern pre-filled. Saves a click for the operator who
  // jumped here from the kinds tab to grant a specific kind.
  const createForKind = typeof route.query.createForKind === 'string'
    ? route.query.createForKind.trim()
    : ''
  if (createForKind) {
    form.value.kindPattern = createForKind
    createDialogOpen.value = true
    // Clean the query so re-mount doesn't re-pop the dialog.
    const { createForKind: _, ...rest } = route.query
    void router.replace({ path: route.path, query: rest })
  }
})

onBeforeUnmount(() => {
  if (unsubscribeGrantSse) { unsubscribeGrantSse(); unsubscribeGrantSse = null }
})

async function refresh(): Promise<void> {
  loading.value = true
  try {
    // Phase 7.5+++ — pass includeRevoked + page/pageSize so audit view
    // sees full set and pagination works server-side.
    const r = await listMcpGrants(includeRevoked.value, currentPage.value, pageSize.value)
    grants.value = r.entries
    totalGrants.value = r.total ?? r.count
  } catch (e) {
    ElMessage.error(t('mcpGrants.toastLoadFailed', { error: (e as Error).message }))
  } finally {
    loading.value = false
  }
}

function onSelectionChange(rows: McpGrantRow[]): void {
  selectedGrants.value = rows
}

function clearSelection(): void {
  // Reach into the el-table instance to clear its checkbox state.
  // Element Plus exposes clearSelection() on the table ref.
  const tbl = tableRef.value as { clearSelection?: () => void } | null
  tbl?.clearSelection?.()
  selectedGrants.value = []
}

async function onBulkRevoke(): Promise<void> {
  const targets = selectedGrants.value.slice()
  if (targets.length === 0 || bulkRevoking.value) return
  try {
    const head = targets.slice(0, 5)
      .map((r) => `${r.kindPattern}@${r.targetPattern}`)
      .join(', ')
    const moreSuffix = targets.length > 5
      ? t('mcpGrants.bulk.confirmMore', { n: targets.length - 5 })
      : ''
    await ElMessageBox.confirm(
      t('mcpGrants.bulk.confirmMessage', { n: targets.length, targets: head + moreSuffix }),
      t('mcpGrants.bulk.confirmTitle'),
      {
        type: 'warning',
        confirmButtonText: t('mcpGrants.bulk.confirmRevokeBtn'),
        cancelButtonText: t('common.cancel'),
      },
    )
  } catch { return }

  bulkRevoking.value = true
  let ok = 0
  let failed = 0
  // Serial revoke — daemon writes are cheap and serial keeps the
  // failure surface deterministic (operator sees "5 ok, 2 failed"
  // rather than racing parallel DELETEs).
  for (const target of targets) {
    try {
      await revokeMcpGrant(target.id)
      ok++
    } catch (e) {
      const msg = e instanceof Error ? e.message : String(e)
      // 404 not_found / already_revoked is benign: end state reached.
      if (msg.includes('not_found') || msg.includes('already')) ok++
      else failed++
    }
  }
  bulkRevoking.value = false
  clearSelection()
  if (failed === 0) ElMessage.success(t('mcpGrants.bulk.toastOk', { n: ok }))
  else ElMessage.warning(t('mcpGrants.bulk.toastPartial', { ok, failed }))
  await refresh()
}

async function onSweepNow(): Promise<void> {
  if (sweeping.value) return
  sweeping.value = true
  try {
    const r = await sweepMcpGrantsNow()
    if (r.deleted > 0) {
      ElMessage.success(t('mcpGrants.sweepDone', { n: r.deleted }))
      // Janitor broadcasts mcp:grant-changed → SSE handler refreshes,
      // but call refresh() explicitly to cover the case where the SSE
      // round-trip is slower than the operator's eye.
      await refresh()
    } else {
      ElMessage.info(t('mcpGrants.sweepNothing'))
    }
  } catch (e) {
    ElMessage.error(t('mcpGrants.sweepFailed', { error: (e as Error).message }))
  } finally {
    sweeping.value = false
  }
}

async function revoke(id: string): Promise<void> {
  try {
    await ElMessageBox.confirm(
      t('mcpGrants.confirmRevoke.message'),
      t('mcpGrants.confirmRevoke.title'),
      { type: 'warning', confirmButtonText: t('mcpGrants.revoke'), cancelButtonText: t('common.cancel') },
    )
  } catch { return }
  try {
    await revokeMcpGrant(id)
    ElMessage.success(t('mcpGrants.toastRevoked'))
    await refresh()
  } catch (e) {
    ElMessage.error(t('mcpGrants.toastRevokeFailed', { error: (e as Error).message }))
  }
}

function onScopeTypeChange(): void {
  if (form.value.scopeType === 'always') form.value.scopeValue = ''
}

async function submitCreate(): Promise<void> {
  if (form.value.scopeType !== 'always' && !form.value.scopeValue.trim()) {
    ElMessage.warning(t('mcpGrants.dialog.scopeValueRequired'))
    return
  }
  // The daemon matches the kind exactly or '*'; "deploy*" would never match.
  if (!KIND_PATTERN.test(form.value.kindPattern.trim())) {
    ElMessage.warning(t('mcpGrants.dialog.kindInvalid'))
    return
  }
  if (!form.value.targetPattern.trim()) {
    ElMessage.warning(t('mcpGrants.dialog.targetRequired'))
    return
  }
  creating.value = true
  try {
    const expiresAt = form.value.expiryMode === 'permanent'
      ? null
      : new Date(Date.now() + expiryMs(form.value.expiryMode)).toISOString()
    await createMcpGrant({
      scopeType: form.value.scopeType,
      scopeValue: form.value.scopeType === 'always' ? null : form.value.scopeValue.trim(),
      kindPattern: form.value.kindPattern.trim(),
      targetPattern: form.value.targetPattern.trim(),
      hostPattern: form.value.hostPattern.trim() || '*',
      expiresAt,
      grantedBy: 'gui-admin',
      note: form.value.note || undefined,
      minCooldownSeconds: form.value.minCooldownSeconds || undefined,
    })
    ElMessage.success(t('mcpGrants.toastCreated'))
    createDialogOpen.value = false
    // Reset form for next entry
    form.value.kindPattern = ''
    form.value.scopeValue = ''
    form.value.note = ''
    await refresh()
  } catch (e) {
    ElMessage.error(t('mcpGrants.toastCreateFailed', { error: (e as Error).message }))
  } finally {
    creating.value = false
  }
}

function expiryMs(mode: '30m' | '2h' | '24h'): number {
  return mode === '30m' ? 30 * 60_000 : mode === '2h' ? 2 * 3_600_000 : 24 * 3_600_000
}

function scopeTagType(scope: string): 'success' | 'warning' | 'info' | 'danger' {
  switch (scope) {
    case 'session':  return 'info'
    case 'api_key':  return 'success'
    case 'instance': return 'warning'
    case 'always':   return 'danger'
    default:         return 'info'
  }
}

function truncate(s: string | null, n: number): string {
  if (!s) return ''
  return s.length > n ? s.slice(0, n) + '…' : s
}

function formatDate(iso: string): string {
  try { return new Date(iso).toLocaleString() } catch { return iso }
}

// Phase 7.5+++ — when kindPattern is a literal kind id (alphanumeric +
// underscores, no `*` or `,`), look up the operator-locale human label
// via mcpKinds.labels.<id> with daemon-fallback. Returns empty string
// for wildcard/composite patterns so the tooltip wrapper can skip
// rendering. Mirrors the helper in McpKinds.vue + McpConfirmBanner +
// Settings always-confirm picker — same 3-level fallback (i18n key →
// daemon-supplied label → bare id), but here the "bare id" case
// produces no tooltip since the visible code already shows it.
function exactKindLabel(pattern: string | null | undefined): string {
  if (!pattern) return ''
  if (!/^[a-z0-9_]+$/i.test(pattern)) return ''
  const key = `mcpKinds.labels.${pattern}`
  const localized = t(key)
  if (localized !== key) return localized
  // Fall back to daemon label via the kinds list if available.
  // kinds.value is populated alongside grants in McpHub but not in
  // McpGrants standalone. Skip — tooltip would just repeat the id.
  return ''
}

// Phase 7.5+++ — humanise lastMatchedAt for the inline "· 5m ago" annotation
// on the match column. Cheap relative-time without a date library.
function formatRelative(iso: string): string {
  try {
    const dt = new Date(iso).getTime()
    if (!Number.isFinite(dt)) return ''
    const deltaSec = Math.max(0, Math.round((Date.now() - dt) / 1000))
    if (deltaSec < 60) return t('mcpGrants.matches.justNow')
    if (deltaSec < 3600) return t('mcpGrants.matches.minutesAgo', { n: Math.floor(deltaSec / 60) })
    if (deltaSec < 86400) return t('mcpGrants.matches.hoursAgo', { n: Math.floor(deltaSec / 3600) })
    return t('mcpGrants.matches.daysAgo', { n: Math.floor(deltaSec / 86400) })
  } catch { return '' }
}

// Phase 7.5+++ — "expires soon" detection + relative formatter for the
// future direction. Threshold is 1 hour; under that the row gets the
// .expires-soon styling (bold orange) so operators see "this trust
// window is about to close" without parsing dates by hand.
const EXPIRES_SOON_THRESHOLD_SEC = 3600

function expiresInSeconds(iso: string): number {
  try {
    const dt = new Date(iso).getTime()
    if (!Number.isFinite(dt)) return Number.POSITIVE_INFINITY
    return Math.max(0, Math.round((dt - Date.now()) / 1000))
  } catch { return Number.POSITIVE_INFINITY }
}

function isExpiringSoon(iso: string | null | undefined): boolean {
  if (!iso) return false
  const s = expiresInSeconds(iso)
  return s > 0 && s <= EXPIRES_SOON_THRESHOLD_SEC
}

function formatExpiresIn(iso: string): string {
  const s = expiresInSeconds(iso)
  if (!Number.isFinite(s) || s <= 0) return t('mcpGrants.expiresIn.expired')
  if (s < 60) return t('mcpGrants.expiresIn.seconds', { n: s })
  if (s < 3600) return t('mcpGrants.expiresIn.minutes', { n: Math.floor(s / 60) })
  return t('mcpGrants.expiresIn.hours', { n: Math.floor(s / 3600) })
}

// Phase 7.5+++ — cooldown column visibility + value formatters. The
// column auto-hides when zero grants have a cooldown configured so
// single-AI installs don't see clutter. Active cooldown countdown
// reads `lastMatchedAt + cooldown - now` per row.
const hasAnyCooldown = computed(() =>
  grants.value.some((g) => (g.minCooldownSeconds ?? 0) > 0))

function formatCooldown(seconds: number): string {
  const s = Math.max(0, Math.floor(seconds))
  if (s < 60) return `${s} s`
  if (s < 3600) return `${Math.floor(s / 60)} min`
  if (s < 86400) return `${Math.floor(s / 3600)} h`
  return `${Math.floor(s / 86400)} d`
}

function cooldownActiveSec(g: McpGrantRow): number {
  const cd = g.minCooldownSeconds ?? 0
  if (cd <= 0 || !g.lastMatchedAt) return 0
  try {
    const last = new Date(g.lastMatchedAt).getTime()
    if (!Number.isFinite(last)) return 0
    const remainMs = (last + cd * 1000) - Date.now()
    return remainMs > 0 ? Math.ceil(remainMs / 1000) : 0
  } catch { return 0 }
}
</script>

<style scoped>
.page { padding: 0; display: flex; flex-direction: column; gap: var(--wdc-space-3); }
.page-header {
  display: flex;
  align-items: center;
  justify-content: space-between;
  flex-wrap: wrap;
  gap: var(--wdc-space-3);
  padding: 0 0 var(--wdc-space-4);
  border-bottom: 1px solid var(--wdc-border);
  background: transparent;
}
.actions { display: flex; flex-wrap: wrap; gap: var(--wdc-space-2); }
.kind-id { font-size: 11px; color: var(--el-text-color-secondary); }
.actions :deep(.el-button + .el-button) { margin-left: 0; }
.page-header h2 {
  margin: 0;
  font-size: 1.6rem;
  font-weight: 800;
  letter-spacing: -0.02em;
  color: var(--wdc-text);
}
.page-header .actions { display: flex; gap: 8px; }
.page > .page-header + * { padding-top: 16px; }
.muted { color: var(--el-text-color-secondary); }
/* Same intro size as the Requests tab. */
.page-header + .muted { font-size: 13px; max-width: 760px; }
.grants-table { margin-top: 8px; }
.mono { font-family: ui-monospace, 'JetBrains Mono', Consolas, monospace; font-size: 12px; }
.last-match { margin-left: 4px; font-size: 11px; }
.match-link {
  color: inherit;
  text-decoration: none;
  cursor: pointer;
  border-bottom: 1px dotted var(--el-color-info);
}
.match-link:hover {
  color: var(--el-color-primary);
  border-bottom-color: var(--el-color-primary);
}
.expires-soon {
  color: var(--el-color-warning);
  font-weight: 600;
}
.expires-soon-badge {
  display: inline-block;
  margin-left: var(--wdc-space-1-5);
  padding: 1px var(--wdc-space-2);
  font-size: 10px;
  font-weight: 600;
  background: var(--el-color-warning-light-9);
  border: 1px solid var(--el-color-warning-light-5);
  border-radius: var(--wdc-radius-full);
  color: var(--el-color-warning-dark-2);
}
.cooldown-badge {
  display: inline-block;
  margin-left: var(--wdc-space-1-5);
  padding: 1px var(--wdc-space-2);
  font-size: 10px;
  font-weight: 600;
  background: var(--el-color-info-light-9);
  border: 1px solid var(--el-color-info-light-5);
  border-radius: var(--wdc-radius-full);
  color: var(--el-color-info-dark-2);
}
.test-match-result {
  margin-top: var(--wdc-space-3); padding: 12px 16px;
  border-radius: var(--wdc-radius-sm);
  font-size: 13px;
  box-shadow: var(--wdc-shadow-sm);
}
.test-match-result.ok {
  background: var(--el-color-success-light-9);
  border-left: 3px solid var(--el-color-success);
}
.test-match-result.none {
  background: var(--el-color-info-light-9);
  border-left: 3px solid var(--el-color-info);
}
.bulk-toolbar {
  display: flex; align-items: center; gap: 12px;
  padding: var(--wdc-space-3) var(--wdc-space-4); margin-top: 8px;
  background: var(--wdc-surface-2);
  border: 1px solid var(--wdc-border);
  border-radius: var(--wdc-radius);
  box-shadow: var(--wdc-shadow-sm);
}
.usage-toolbar {
  display: flex; align-items: center; gap: 12px; flex-wrap: wrap;
}
.usage-toolbar .hint { font-size: 12px; }
.scope-filter { width: 180px; }
.target-filter-tag { font-family: var(--el-font-family-monospace, ui-monospace, monospace); }
/* Phase 7.5+++ — revoked rows visually de-emphasized in audit view. */
.grants-table :deep(.grant-row-revoked) {
  opacity: 0.5;
  background: var(--wdc-surface-2);
  text-decoration: line-through;
  text-decoration-color: var(--el-color-danger);
}
.grants-table :deep(.grant-row-revoked) code,
.grants-table :deep(.grant-row-revoked) .el-tag {
  text-decoration: none; /* don't strike through pills */
}
</style>
