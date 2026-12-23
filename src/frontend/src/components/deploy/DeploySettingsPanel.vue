<template>
  <div class="settings-panel">
    <!-- Phase 7.5+++ Settings redesign — sticky save bar at the top.
         Always visible while the operator scrolls; dirty indicator shows
         when there are pending changes; primary CTA saves all sections
         in one round-trip so individual section "Save" buttons aren't
         load-bearing anymore. -->
    <div class="settings-header">
      <div class="settings-header-left">
        <span class="settings-domain">{{ domain }}</span>
        <span class="settings-section-label">· {{ activeSectionLabel }}</span>
        <el-tag v-if="dirty" type="warning" size="small" effect="dark" class="dirty-tag">
          ● {{ t('deploySettings.unsavedChanges') }}
        </el-tag>
        <el-tag v-else type="success" size="small" effect="plain" class="dirty-tag">
          ✓ {{ t('deploySettings.allSaved') }}
        </el-tag>
        <!-- Phase 7.5+++ — MCP grants visibility per site. Surfaces how
             many active grants would let an AI fire destructive actions
             on this domain without confirmation. Click → /mcp/grants
             pre-filtered. Hidden when zero (no AI exposure on this site). -->
        <el-tooltip
          v-if="mcpGrantsCount > 0"
          :content="t('deploySettings.mcpGrantsTooltip', { n: mcpGrantsCount })"
          placement="bottom"
        >
          <el-tag
            type="info"
            size="small"
            effect="plain"
            class="mcp-grants-tag"
            @click="goToMcpGrants"
          >
            🔓 {{ t('deploySettings.mcpGrantsBadge', { n: mcpGrantsCount }) }}
          </el-tag>
        </el-tooltip>
        <!-- #109 — surface which backend the daemon will route deploys
             through. Today (host-native) it shows "built-in" so operators
             know the LocalDeployBackend is in charge; once the
             nks.wdc.deploy plugin is loaded after restart it flips to
             "plugin v<version>" so the migration progress is visible
             without reading the daemon log. Static text for now — a
             follow-up "Switch backend" CTA arrives in #109-D1. -->
        <!-- #109-D1+: badge becomes a popover trigger when readiness
             diagnostic is loaded. Click → see blockers + recommendation
             from /api/admin/plugin-readiness inline. Falls back to plain
             tooltip when readiness fetch failed (older daemons or net
             error). -->
        <el-popover
          v-if="deployBackendReadiness"
          placement="bottom"
          :width="380"
          trigger="click"
        >
          <template #reference>
            <el-tag
              :type="deployBackendIsPlugin ? 'success' : 'info'"
              size="small"
              effect="plain"
              class="deploy-backend-tag clickable-stat"
              :title="deployBackendTooltip"
            >
              {{ deployBackendBadge }}
              <span v-if="deployBackendReadiness.blockers.length > 0" style="margin-left: var(--wdc-space-1)">
                · {{ deployBackendReadiness.blockers.length }}⚠
              </span>
              <span v-else style="margin-left: var(--wdc-space-1)">· ✓</span>
              <!-- Iter 56 (#258) — surface restart-pending so operator
                   spots the "setting flipped but daemon hasn't restarted"
                   drift without having to open the popover. -->
              <span
                v-if="deployBackendReadiness.restartPending"
                style="margin-left: var(--wdc-space-1)"
                :title="t('deploySettings.restartPendingTooltip')"
              >· ↻</span>
            </el-tag>
          </template>
          <div style="font-size: 12px">
            <!-- Iter 56 (#258) — restart-pending banner appears when the
                 operator has flipped useLegacyHostHandlers but the daemon
                 still serves under the boot value. The conditional
                 registration block honours bootLegacyHostHandlers, so the
                 GUI must explicitly tell the operator a restart is
                 required to apply the new authority. -->
            <el-alert
              v-if="deployBackendReadiness.restartPending"
              :title="t('deploySettings.restartPendingTitle')"
              :description="t('deploySettings.restartPendingDescription')"
              type="warning"
              :closable="false"
              show-icon
              style="margin-bottom: var(--wdc-space-2)"
            />
            <div style="margin-bottom: var(--wdc-space-1-5)">
              <!-- Iter 23: localize recommendation from the same structured
                   fields (readyToFlip + blockers count) instead of relying
                   on the server-side English-only string. Fallback to the
                   server text if neither localization branch matches. -->
              <strong>
                {{ deployBackendReadiness.readyToFlip
                  ? t('deploySettings.readyToFlip')
                  : t('deploySettings.stayOnBuiltIn', { n: deployBackendReadiness.blockers.length }) }}
              </strong>
            </div>
            <div v-if="deployBackendReadiness.blockers.length > 0" style="margin-top: var(--wdc-space-2)">
              <div class="muted" style="margin-bottom: var(--wdc-space-1)">{{ t('deploySettings.blockersLabel') }}</div>
              <!-- Iter 21: shared component renders blockerDetails phase tag
                   + remediation when ?explain=true payload available; falls
                   back to summary-only rows for older daemons. -->
              <ReadinessBlockerList
                :blockers="deployBackendReadiness.blockers"
                :blocker-details="deployBackendReadiness.blockerDetails"
              />
            </div>
            <!-- Iter 63 (#258 followup) — gatedEndpoints[] list. Empty/missing
                 on older daemons → block hidden. Shows operator EXACTLY
                 which routes flip authority on next restart-with-legacy=false,
                 paired with cs/en label so operator knows what's at stake. -->
            <div
              v-if="deployBackendReadiness.gatedEndpoints && deployBackendReadiness.gatedEndpoints.length > 0"
              style="margin-top: var(--wdc-space-2-5)"
            >
              <div class="muted" style="margin-bottom: var(--wdc-space-1)">
                {{ t('deploySettings.gatedEndpointsLabel', { n: deployBackendReadiness.gatedEndpoints.length }) }}
              </div>
              <ul style="font-size: 11px; margin: 0; padding-left: var(--wdc-space-4-5); max-height: 140px; overflow-y: auto">
                <li v-for="ep in deployBackendReadiness.gatedEndpoints" :key="ep">
                  <code class="mono">{{ ep }}</code>
                </li>
              </ul>
            </div>
            <div class="muted" style="margin-top: var(--wdc-space-2); font-size: 11px; display: flex; align-items: center; justify-content: space-between; gap: var(--wdc-space-2); flex-wrap: wrap">
              <code class="mono">GET /api/admin/plugin-readiness</code>
              <div style="display: flex; gap: var(--wdc-space-1-5)">
                <el-button
                  size="small"
                  :loading="readinessRefreshing"
                  @click="refreshDeployBackendInfo"
                >
                  {{ t('deploySettings.recheckReadiness') }}
                </el-button>
                <el-button
                  size="small"
                  type="primary"
                  link
                  @click="openGlobalSettings"
                >
                  {{ t('deploySettings.openGlobalSettings') }} →
                </el-button>
              </div>
            </div>
          </div>
        </el-popover>
        <el-tooltip v-else :content="deployBackendTooltip" placement="bottom">
          <el-tag
            :type="deployBackendIsPlugin ? 'success' : 'info'"
            size="small"
            effect="plain"
            class="deploy-backend-tag"
          >
            {{ deployBackendBadge }}
          </el-tag>
        </el-tooltip>
      </div>
      <div class="settings-header-actions">
        <el-button :disabled="!dirty || saving" plain @click="discardChanges">
          {{ t('deploySettings.discard') }}
        </el-button>
        <el-button type="primary" :disabled="!dirty" :loading="saving" @click="saveSettings">
          {{ t('deploySettings.saveAll') }}
        </el-button>
      </div>
    </div>

    <el-tabs v-model="activeSection" tab-position="left" class="settings-tabs">

      <!-- ── A: Hosts ──────────────────────────────────────────── -->
      <el-tab-pane name="hosts" :label="t('deploySettings.tabs.hosts')">
        <div class="section-body">
          <div class="section-intro">
            <h2 class="section-h2">{{ t('deploySettings.hosts.title') }}</h2>
            <p class="section-lead">{{ t('deploySettings.hosts.lead') }}</p>
          </div>

          <!-- Empty state when no hosts configured: rich CTA panel. -->
          <div v-if="settings.hosts.length === 0" class="hosts-empty">
            <el-empty :image-size="100" :description="''">
              <template #description>
                <h3 class="empty-title">{{ t('deploySettings.hosts.emptyTitle') }}</h3>
                <p class="empty-lead">{{ t('deploySettings.hosts.empty') }}</p>
              </template>
              <el-button type="primary" size="large" @click="openAddHostModal">
                + {{ t('deploySettings.hosts.addFirstHost') }}
              </el-button>
            </el-empty>
          </div>

          <!-- Card grid when hosts exist — replaces the bare table. -->
          <div v-else>
            <div class="hosts-toolbar">
              <span class="hosts-count muted">
                {{ t('deploySettings.hosts.count', { n: settings.hosts.length }) }}
              </span>
              <el-button type="primary" size="default" @click="openAddHostModal">
                + {{ t('deploySettings.hosts.addHost') }}
              </el-button>
            </div>
            <div class="hosts-grid">
              <HostSettingsCard
                v-for="h in settings.hosts"
                :key="h.name"
                :host="h"
                @edit="openEditHostModal(h)"
                @remove="removeHost(h.name)"
              />
            </div>
          </div>
        </div>
      </el-tab-pane>

      <!-- ── B: Snapshots ──────────────────────────────────────── -->
      <el-tab-pane name="snapshots" :label="t('deploySettings.tabs.snapshots')">
        <div class="section-body">
          <h3 class="section-title">{{ t('deploySettings.snapshot.title') }}</h3>

          <el-form
            :model="settings.snapshot"
            label-position="top"
            size="default"
            class="settings-form"
          >
            <el-form-item>
              <template #label>
                <label :for="ids.snapshotEnabled">{{ t('deploySettings.snapshot.enabled') }}</label>
              </template>
              <el-switch
                :id="ids.snapshotEnabled"
                v-model="settings.snapshot.enabled"
                :active-text="t('deploySettings.snapshot.switchEnabled')"
                :inactive-text="t('deploySettings.snapshot.switchDisabled')"
                aria-describedby="snapshot-help"
              />
              <div id="snapshot-help" class="field-hint">
                {{ t('deploySettings.snapshot.enabledHint') }}
              </div>
            </el-form-item>

            <el-form-item v-if="settings.snapshot.enabled">
              <template #label>
                <label :for="ids.retentionDays">{{ t('deploySettings.snapshot.retentionDays') }}</label>
              </template>
              <el-input-number
                :id="ids.retentionDays"
                v-model="settings.snapshot.retentionDays"
                :min="1"
                :max="365"
                controls-position="right"
                aria-required="true"
                style="width: 140px"
              />
            </el-form-item>
          </el-form>

          <!-- Detection notice -->
          <el-alert
            type="info"
            :closable="false"
            show-icon
            class="snapshot-notice"
          >
            <template #title>
              {{ t('deploySettings.snapshot.detectionTitle') }}
            </template>
            {{ t('deploySettings.snapshot.detectionBody') }}
          </el-alert>

          <!-- On-demand snapshot trigger -->
          <div class="subsection">
            <div class="subsection-header">{{ t('deploySettings.snapshot.onDemandTitle') }}</div>
            <p class="muted">
              {{ t('deploySettings.snapshot.onDemandHint') }}
            </p>
            <el-button
              type="primary"
              :loading="snapshotting"
              :disabled="restoringId !== null"
              @click="onSnapshotNow"
            >
              {{ t('deploySettings.snapshot.snapshotNow') }}
            </el-button>
          </div>

          <!-- Phase 7.5+++ Snapshots timeline redesign — vertical chronological
               feed with kind badges + filter. Replaces the bare table for a
               more "audit log"-style view that's easier to scan. -->
          <div class="subsection">
            <div class="subsection-header snapshots-header">
              <span>{{ t('deploySettings.snapshot.recentTitle') }}</span>
              <el-radio-group
                v-if="snapshots.length > 0"
                v-model="snapshotsFilter"
                size="small"
                class="snapshots-filter"
              >
                <el-radio-button label="all">{{ t('deploySettings.snapshot.filterAll') }}</el-radio-button>
                <el-radio-button label="pre-deploy">{{ t('deploySettings.snapshot.filterPreDeploy') }}</el-radio-button>
                <el-radio-button label="manual">{{ t('deploySettings.snapshot.filterManual') }}</el-radio-button>
              </el-radio-group>
            </div>
            <div v-if="snapshots.length > 0" class="snapshots-summary muted">
              {{ t('deploySettings.snapshot.summaryCount', { n: snapshots.length }) }}
              ·
              {{ t('deploySettings.snapshot.summarySize', { size: formatBytes(snapshotsTotalBytes) }) }}
              <span v-if="snapshotsOldestAt" class="snapshots-oldest">
                · {{ t('deploySettings.snapshot.summaryOldest',
                       { when: formatDate(snapshotsOldestAt) }) }}
              </span>
            </div>
            <div v-if="snapshots.length === 0" class="muted">
              {{ t('deploySettings.snapshot.noneYet') }}
            </div>
            <div v-else-if="filteredSnapshots.length === 0" class="muted">
              {{ t('deploySettings.snapshot.filterNoMatch') }}
            </div>
            <ul v-else class="snapshots-timeline">
              <li v-for="snap in filteredSnapshots" :key="snap.id" class="timeline-item"
                  :class="`tl-${snapshotKind(snap)}`">
                <span class="timeline-dot"></span>
                <div class="timeline-content">
                  <div class="timeline-row">
                    <el-tag
                      :type="snapshotKind(snap) === 'pre-deploy' ? 'info' : 'warning'"
                      size="small" effect="plain"
                    >
                      {{ snapshotKind(snap) === 'pre-deploy'
                          ? t('deploySettings.snapshot.kindPreDeploy')
                          : t('deploySettings.snapshot.kindManual') }}
                    </el-tag>
                    <span class="timeline-when">{{ formatDate(snap.createdAt) }}</span>
                    <span class="muted">· {{ formatBytes(snap.sizeBytes) }}</span>
                    <el-button
                      size="small"
                      type="danger"
                      plain
                      class="timeline-restore"
                      :loading="restoringId === snap.id"
                      :disabled="(restoringId !== null && restoringId !== snap.id) || snapshotting"
                      :aria-label="t('deploySettings.snapshot.restoreTitle')"
                      @click="onRestoreSnapshot(snap)"
                    >
                      {{ t('deploySettings.snapshot.restore') }}
                    </el-button>
                  </div>
                  <div class="timeline-path mono muted">{{ snap.path }}</div>
                </div>
              </li>
            </ul>
          </div>

          <div class="section-footer">
            <el-button type="primary" :loading="saving" @click="saveSettings">
              {{ t('deploySettings.snapshot.saveSettings') }}
            </el-button>
          </div>
        </div>
      </el-tab-pane>

      <!-- ── C: Hooks (redesign #155 — card per hook) ─────────────── -->
      <el-tab-pane name="hooks" :label="t('deploySettings.tabs.hooks')">
        <div class="section-body">
          <div class="section-intro">
            <h2 class="section-h2">{{ t('deploySettings.hooks.title') }}</h2>
            <p class="section-lead">{{ t('deploySettings.hooks.intro') }}</p>
          </div>

          <div v-if="settings.hooks.length === 0" class="hosts-empty">
            <el-empty :image-size="80" :description="''">
              <template #description>
                <h3 class="empty-title">{{ t('deploySettings.hooks.emptyTitle') }}</h3>
                <p class="empty-lead">{{ t('deploySettings.hooks.empty') }}</p>
              </template>
              <el-button type="primary" size="default" @click="addHook">
                + {{ t('deploySettings.hooks.addHook') }}
              </el-button>
            </el-empty>
          </div>

          <div v-else>
            <div class="hosts-toolbar">
              <span class="hosts-count muted">
                {{ t('deploySettings.hooks.count', { n: settings.hooks.length }) }}
              </span>
              <el-button type="primary" size="default" @click="addHook">
                + {{ t('deploySettings.hooks.addHook') }}
              </el-button>
            </div>

            <div class="hooks-grid">
              <el-card
                v-for="(hook, idx) in settings.hooks"
                :key="idx"
                class="hook-card"
                :class="{ 'hook-disabled': hook.enabled === false }"
                shadow="hover"
              >
                <template #header>
                  <div class="hook-card-header">
                    <div class="hook-card-meta">
                      <el-tag :type="eventTagType(hook.event)" size="small" effect="dark">
                        {{ hook.event }}
                      </el-tag>
                      <el-tag size="small" effect="plain">{{ hook.type }}</el-tag>
                      <span class="hook-desc-text">
                        {{ hook.description || t('deploySettings.hooks.untitled') }}
                      </span>
                    </div>
                    <div class="hook-card-actions">
                      <el-switch
                        :model-value="hook.enabled !== false"
                        size="small"
                        :aria-label="t('deploySettings.hooks.enabledAria', { n: idx + 1 })"
                        @update:model-value="(v: any) => { hook.enabled = !!v }"
                      />
                      <el-button
                        size="small" text
                        :disabled="idx === 0"
                        :aria-label="t('deploySettings.hooks.moveUp', { n: idx + 1 })"
                        @click="moveHook(idx, -1)"
                      >&#8593;</el-button>
                      <el-button
                        size="small" text
                        :disabled="idx === settings.hooks.length - 1"
                        :aria-label="t('deploySettings.hooks.moveDown', { n: idx + 1 })"
                        @click="moveHook(idx, 1)"
                      >&#8595;</el-button>
                      <el-button
                        size="small" text type="primary"
                        :loading="testingHookIdx === idx"
                        :disabled="testingHookIdx !== null || !hook.command"
                        :aria-label="t('deploySettings.hooks.testAria', { n: idx + 1 })"
                        @click="onTestHook(idx, hook)"
                      >{{ t('deploySettings.hooks.test') }}</el-button>
                      <el-button
                        size="small" text type="danger"
                        :aria-label="t('deploySettings.hooks.removeAria', { n: idx + 1 })"
                        @click="removeHook(idx)"
                      >{{ t('deploySettings.hooks.remove') }}</el-button>
                    </div>
                  </div>
                </template>

                <div class="hook-card-body">
                  <el-form
                    :model="hook"
                    label-position="top"
                    size="small"
                    :aria-label="t('deploySettings.hooks.ariaForm', { n: idx + 1 })"
                  >
                    <el-form-item :label="t('deploySettings.hooks.description')">
                      <el-input
                        :id="`hook-desc-${idx}`"
                        v-model="hook.description"
                        :placeholder="t('deploySettings.hooks.descriptionPlaceholder')"
                        clearable
                      />
                    </el-form-item>

                    <div class="hook-row-flex">
                      <el-form-item :label="t('deploySettings.hooks.event')" required style="width: 170px">
                        <el-select :id="`hook-event-${idx}`" v-model="hook.event" aria-required="true">
                          <el-option label="pre_deploy" value="pre_deploy" />
                          <el-option label="post_fetch" value="post_fetch" />
                          <el-option label="pre_switch" value="pre_switch" />
                          <el-option label="post_switch" value="post_switch" />
                          <el-option label="on_failure" value="on_failure" />
                          <el-option label="on_rollback" value="on_rollback" />
                        </el-select>
                      </el-form-item>

                      <el-form-item :label="t('deploySettings.hooks.type')" required style="width: 110px">
                        <el-select :id="`hook-type-${idx}`" v-model="hook.type" aria-required="true">
                          <el-option label="shell" value="shell" />
                          <el-option label="http" value="http" />
                          <el-option label="php" value="php" />
                        </el-select>
                      </el-form-item>

                      <el-form-item :label="t('deploySettings.hooks.timeout')" style="width: 110px">
                        <el-input-number
                          :id="`hook-timeout-${idx}`"
                          v-model="hook.timeoutSeconds"
                          :min="1" :max="3600"
                          controls-position="right"
                          style="width: 100%"
                        />
                      </el-form-item>
                    </div>

                    <el-form-item required>
                      <template #label>
                        <label :for="`hook-cmd-${idx}`">
                          {{ hook.type === 'http' ? t('deploySettings.hooks.url') : t('deploySettings.hooks.command') }}
                        </label>
                      </template>
                      <el-input
                        :id="`hook-cmd-${idx}`"
                        v-model="hook.command"
                        :placeholder="hook.type === 'http'
                          ? t('deploySettings.hooks.urlPlaceholder')
                          : t('deploySettings.hooks.commandPlaceholder')"
                        type="textarea"
                        :rows="2"
                        aria-required="true"
                      />
                    </el-form-item>
                  </el-form>
                </div>
              </el-card>
            </div>
          </div>
        </div>
      </el-tab-pane>

      <!-- ── D: Notifications (redesign #156 — per-channel cards) ─── -->
      <el-tab-pane name="notifications" :label="t('deploySettings.tabs.notifications')">
        <div class="section-body">
          <div class="section-intro">
            <h2 class="section-h2">{{ t('deploySettings.notifications.title') }}</h2>
            <p class="section-lead">{{ t('deploySettings.notifications.lead') }}</p>
          </div>

          <div class="notify-grid">
            <!-- Slack channel card -->
            <el-card class="notify-card" shadow="hover">
              <template #header>
                <div class="notify-card-header">
                  <div class="notify-card-title">
                    <span class="notify-channel-icon" aria-hidden="true">#</span>
                    <span>{{ t('deploySettings.notifications.slackTitle') }}</span>
                  </div>
                  <el-tag
                    :type="settings.notifications.slackWebhook ? 'success' : 'info'"
                    size="small" effect="plain"
                  >
                    {{ settings.notifications.slackWebhook
                        ? t('deploySettings.notifications.statusOn')
                        : t('deploySettings.notifications.statusOff') }}
                  </el-tag>
                </div>
              </template>
              <p class="notify-card-lead muted">{{ t('deploySettings.notifications.slackLead') }}</p>
              <el-form-item :label="t('deploySettings.notifications.slackWebhook')">
                <el-input
                  :id="ids.slackWebhook"
                  v-model="settings.notifications.slackWebhook"
                  :placeholder="t('deploySettings.notifications.slackWebhookPlaceholder')"
                  clearable
                />
              </el-form-item>
              <el-button
                size="small" plain
                :loading="testingChannel === 'slack'"
                :disabled="testingChannel !== null || !settings.notifications.slackWebhook"
                @click="onTestChannel('slack')"
              >
                {{ t('deploySettings.notifications.testSlack') }}
              </el-button>
            </el-card>

            <!-- Email channel card -->
            <el-card class="notify-card" shadow="hover">
              <template #header>
                <div class="notify-card-header">
                  <div class="notify-card-title">
                    <span class="notify-channel-icon" aria-hidden="true">@</span>
                    <span>{{ t('deploySettings.notifications.emailTitle') }}</span>
                  </div>
                  <el-tag
                    :type="settings.notifications.emailRecipients.length > 0 ? 'success' : 'info'"
                    size="small" effect="plain"
                  >
                    {{ settings.notifications.emailRecipients.length > 0
                        ? t('deploySettings.notifications.statusCount',
                            { n: settings.notifications.emailRecipients.length })
                        : t('deploySettings.notifications.statusOff') }}
                  </el-tag>
                </div>
              </template>
              <p class="notify-card-lead muted">{{ t('deploySettings.notifications.emailLead') }}</p>
              <el-form-item :label="t('deploySettings.notifications.emailRecipients')">
                <div class="chip-input-wrap">
                  <el-tag
                    v-for="(email, i) in settings.notifications.emailRecipients"
                    :key="i"
                    closable
                    class="email-chip"
                    :aria-label="t('deploySettings.notifications.emailAriaChip', { email })"
                    @close="removeEmailRecipient(i)"
                  >
                    {{ email }}
                  </el-tag>
                  <el-input
                    :id="ids.emailInput"
                    v-model="emailInputValue"
                    size="small"
                    :placeholder="t('deploySettings.notifications.emailPlaceholder')"
                    class="chip-input"
                    :aria-label="t('deploySettings.notifications.emailAriaAdd')"
                    @keydown.enter.prevent="addEmailRecipient"
                    @keydown.tab.prevent="addEmailRecipient"
                    @blur="addEmailRecipient"
                  />
                </div>
              </el-form-item>
              <div class="form-row">
                <el-form-item :label="t('deploySettings.notifications.smtpHost')" style="flex: 1">
                  <el-input v-model="settings.notifications.smtpHost" placeholder="127.0.0.1" clearable />
                </el-form-item>
                <el-form-item :label="t('deploySettings.notifications.smtpPort')" style="width: 120px">
                  <el-input-number
                    v-model="settings.notifications.smtpPort"
                    :min="1" :max="65535" :controls="false"
                    :value-on-clear="null"
                    placeholder="1025"
                    style="width: 120px"
                  />
                </el-form-item>
              </div>
              <el-form-item :label="t('deploySettings.notifications.mailFrom')">
                <el-input
                  v-model="settings.notifications.mailFrom"
                  placeholder="deploy@webdevconsole.localhost"
                  clearable
                />
                <div class="field-hint">{{ t('deploySettings.notifications.smtpHint') }}</div>
              </el-form-item>
              <el-button
                size="small" plain
                :loading="testingChannel === 'email'"
                :disabled="testingChannel !== null || settings.notifications.emailRecipients.length === 0"
                @click="onTestChannel('email')"
              >
                {{ t('deploySettings.notifications.testEmail') }}
              </el-button>
            </el-card>

            <!-- Triggers card — applies across both channels -->
            <el-card class="notify-card notify-card-wide" shadow="hover">
              <template #header>
                <div class="notify-card-header">
                  <div class="notify-card-title">
                    <span class="notify-channel-icon" aria-hidden="true">★</span>
                    <span>{{ t('deploySettings.notifications.triggersTitle') }}</span>
                  </div>
                  <el-tag size="small" effect="plain">
                    {{ t('deploySettings.notifications.triggersCount',
                        { n: settings.notifications.notifyOn.length }) }}
                  </el-tag>
                </div>
              </template>
              <p class="notify-card-lead muted">{{ t('deploySettings.notifications.triggersLead') }}</p>
              <el-checkbox-group
                v-model="settings.notifications.notifyOn"
                aria-labelledby="notify-on-label"
                class="notify-triggers-group"
              >
                <el-checkbox value="success">{{ t('deploySettings.notifications.stateSuccess') }}</el-checkbox>
                <el-checkbox value="failure">{{ t('deploySettings.notifications.stateFailure') }}</el-checkbox>
                <el-checkbox value="awaiting_soak">{{ t('deploySettings.notifications.stateAwaitingSoak') }}</el-checkbox>
                <el-checkbox value="cancelled">{{ t('deploySettings.notifications.stateCancelled') }}</el-checkbox>
              </el-checkbox-group>
            </el-card>
          </div>
        </div>
      </el-tab-pane>

      <!-- ── E: Advanced (redesign #171 — grouped into Lifecycle + Env cards) ── -->
      <el-tab-pane name="advanced" :label="t('deploySettings.tabs.advanced')">
        <div class="section-body">
          <div class="section-intro">
            <h2 class="section-h2">{{ t('deploySettings.advanced.title') }}</h2>
            <p class="section-lead">{{ t('deploySettings.advanced.lead') }}</p>
          </div>

          <div class="advanced-grid">
            <!-- Lifecycle card — release retention, lock timeout, concurrency -->
            <el-card class="adv-card" shadow="hover">
              <template #header>
                <div class="adv-card-header">
                  <span class="adv-card-title">
                    <span class="adv-icon" aria-hidden="true">↻</span>
                    {{ t('deploySettings.advanced.lifecycleTitle') }}
                  </span>
                </div>
              </template>
              <p class="adv-card-lead muted">{{ t('deploySettings.advanced.lifecycleLead') }}</p>

              <el-form :model="settings.advanced" label-position="top" size="default">
                <el-form-item required>
                  <template #label>
                    <label :for="ids.keepReleases">{{ t('deploySettings.advanced.keepReleases') }}</label>
                  </template>
                  <el-input-number
                    :id="ids.keepReleases"
                    v-model="settings.advanced.keepReleases"
                    :min="1" :max="50"
                    controls-position="right"
                    aria-required="true"
                    style="width: 140px"
                  />
                  <div class="field-hint">{{ t('deploySettings.advanced.keepReleasesHint') }}</div>
                </el-form-item>

                <el-form-item required>
                  <template #label>
                    <label :for="ids.lockTimeout">{{ t('deploySettings.advanced.lockTimeout') }}</label>
                  </template>
                  <el-input-number
                    :id="ids.lockTimeout"
                    v-model="settings.advanced.lockTimeoutSeconds"
                    :min="30" :max="3600"
                    controls-position="right"
                    aria-required="true"
                    style="width: 140px"
                  />
                  <div class="field-hint">{{ t('deploySettings.advanced.lockTimeoutHint') }}</div>
                </el-form-item>

                <el-form-item>
                  <template #label>
                    <label :for="ids.allowConcurrent">{{ t('deploySettings.advanced.allowConcurrent') }}</label>
                  </template>
                  <el-switch
                    :id="ids.allowConcurrent"
                    v-model="settings.advanced.allowConcurrentHosts"
                    :active-text="t('deploySettings.advanced.switchAllowed')"
                    :inactive-text="t('deploySettings.advanced.switchSerialised')"
                  />
                </el-form-item>
              </el-form>
            </el-card>

            <!-- Environment vars card — key/value list + add row -->
            <el-card class="adv-card" shadow="hover">
              <template #header>
                <div class="adv-card-header">
                  <span class="adv-card-title">
                    <span class="adv-icon" aria-hidden="true">$</span>
                    {{ t('deploySettings.advanced.envVars') }}
                  </span>
                  <el-tag size="small" effect="plain">
                    {{ Object.keys(settings.advanced.envVars).length }}
                  </el-tag>
                </div>
              </template>
              <p class="adv-card-lead muted">{{ t('deploySettings.advanced.envLead') }}</p>

              <div class="env-vars-wrap">
                <div v-if="Object.keys(settings.advanced.envVars).length === 0" class="muted env-empty">
                  {{ t('deploySettings.advanced.envEmpty') }}
                </div>
                <div
                  v-for="(_, key) in settings.advanced.envVars"
                  :key="key"
                  class="env-var-row"
                >
                  <el-input
                    :value="key"
                    :placeholder="t('deploySettings.advanced.envKey')"
                    class="env-key"
                    :aria-label="t('deploySettings.advanced.envKeyAria', { key })"
                    readonly
                  />
                  <span class="env-sep">=</span>
                  <el-input
                    v-model="settings.advanced.envVars[key]"
                    :placeholder="t('deploySettings.advanced.envValue')"
                    class="env-val"
                    :aria-label="t('deploySettings.advanced.envValAria', { key })"
                  />
                  <el-button
                    size="small" text type="danger"
                    :aria-label="t('deploySettings.advanced.envRemoveAria', { key })"
                    @click="removeEnvVar(key)"
                  >
                    {{ t('deploySettings.advanced.envRemove') }}
                  </el-button>
                </div>

                <div class="env-var-row env-add-row">
                  <el-input
                    :id="ids.envKey"
                    v-model="newEnvKey"
                    :placeholder="t('deploySettings.advanced.envKey')"
                    class="env-key"
                    :aria-label="t('deploySettings.advanced.envKeyAriaNew')"
                    @keydown.enter.prevent="addEnvVar"
                  />
                  <span class="env-sep">=</span>
                  <el-input
                    :id="ids.envVal"
                    v-model="newEnvVal"
                    :placeholder="t('deploySettings.advanced.envValue')"
                    class="env-val"
                    :aria-label="t('deploySettings.advanced.envValAriaNew')"
                    @keydown.enter.prevent="addEnvVar"
                  />
                  <el-button
                    size="small" type="primary"
                    :disabled="!newEnvKey.trim()"
                    @click="addEnvVar"
                  >
                    + {{ t('deploySettings.advanced.envAdd') }}
                  </el-button>
                </div>
              </div>
            </el-card>
          </div>
        </div>
      </el-tab-pane>

    </el-tabs>

    <!-- ── Add / Edit Host Modal ──────────────────────────────── -->
    <el-dialog
      v-model="hostModalOpen"
      :title="editingHost ? t('deploySettings.hostDialog.editTitle') : t('deploySettings.hostDialog.addTitle')"
      width="580px"
      :close-on-click-modal="false"
      destroy-on-close
      @open="onHostModalOpen"
    >
      <el-form
        ref="hostFormRef"
        :model="hostForm"
        :rules="hostRules"
        label-position="top"
        size="default"
        :aria-label="t('deploySettings.hostDialog.addTitle')"
      >
        <el-form-item :label="t('deploySettings.hostDialog.name')" prop="name" required>
          <el-input
            id="host-name"
            v-model="hostForm.name"
            :placeholder="t('deploySettings.hostDialog.namePlaceholder')"
            :disabled="!!editingHost"
            aria-required="true"
            aria-describedby="host-name-help"
          />
          <div id="host-name-help" class="field-hint">
            {{ t('deploySettings.hostDialog.nameHelp') }}
          </div>
        </el-form-item>

        <!-- The built-in backend deploys between these two folders. The SSH fields
             below are for a deploy plugin. -->
        <el-divider content-position="left">
          {{ t('deploySettings.hostDialog.localPathsTitle') }}
        </el-divider>
        <div class="field-hint" style="margin-top: -8px; margin-bottom: var(--wdc-space-2)">
          {{ t('deploySettings.hostDialog.localPathsHelp') }}
        </div>
        <el-form-item :label="t('deploySettings.hostDialog.localSourcePath')" prop="localSourcePath">
          <el-input
            id="host-local-source"
            v-model="hostForm.localSourcePath"
            :placeholder="t('deploySettings.hostDialog.localSourcePathPlaceholder')"
            clearable
          />
        </el-form-item>
        <el-form-item :label="t('deploySettings.hostDialog.localTargetPath')" prop="localTargetPath">
          <el-input
            id="host-local-target"
            v-model="hostForm.localTargetPath"
            :placeholder="t('deploySettings.hostDialog.localTargetPathPlaceholder')"
            clearable
          />
        </el-form-item>

        <el-divider content-position="left">{{ t('deploySettings.hostDialog.sshTitle') }}</el-divider>
        <div class="form-row">
          <el-form-item :label="t('deploySettings.hostDialog.sshHost')" prop="sshHost" :required="!isLocalHost" style="flex: 1">
            <el-input
              id="host-ssh-host"
              v-model="hostForm.sshHost"
              :placeholder="t('deploySettings.hostDialog.sshHostPlaceholder')"
              aria-required="true"
            />
          </el-form-item>
          <el-form-item :label="t('deploySettings.hostDialog.sshUser')" prop="sshUser" :required="!isLocalHost" style="width: 140px">
            <el-input
              id="host-ssh-user"
              v-model="hostForm.sshUser"
              :placeholder="t('deploySettings.hostDialog.sshUserPlaceholder')"
              aria-required="true"
            />
          </el-form-item>
          <el-form-item :label="t('deploySettings.hostDialog.port')" prop="sshPort" style="width: 90px">
            <el-input-number
              id="host-ssh-port"
              v-model="hostForm.sshPort"
              :min="1"
              :max="65535"
              controls-position="right"
              style="width: 90px"
            />
          </el-form-item>
        </div>

        <el-form-item :label="t('deploySettings.hostDialog.remotePath')" prop="remotePath" :required="!isLocalHost">
          <el-input
            id="host-remote-path"
            v-model="hostForm.remotePath"
            :placeholder="t('deploySettings.hostDialog.remotePathPlaceholder')"
            aria-required="true"
          />
        </el-form-item>

        <el-form-item :label="t('deploySettings.hostDialog.branch')" prop="branch" required>
          <el-input
            id="host-branch"
            v-model="hostForm.branch"
            :placeholder="t('deploySettings.hostDialog.branchPlaceholder')"
            aria-required="true"
          />
        </el-form-item>

        <div class="form-row">
          <el-form-item :label="t('deploySettings.hostDialog.composerInstall')" style="flex: 1">
            <el-switch id="host-composer" v-model="hostForm.composerInstall" />
          </el-form-item>
          <el-form-item :label="t('deploySettings.hostDialog.runMigrations')" style="flex: 1">
            <el-switch id="host-migrations" v-model="hostForm.runMigrations" />
          </el-form-item>
          <el-form-item :label="t('deploySettings.hostDialog.soakSeconds')" style="width: 140px">
            <el-input-number
              id="host-soak"
              v-model="hostForm.soakSeconds"
              :min="0"
              :max="3600"
              controls-position="right"
              style="width: 120px"
            />
          </el-form-item>
        </div>

        <el-form-item :label="t('deploySettings.hostDialog.phpPath')">
          <el-input
            id="host-php"
            v-model="hostForm.phpBinaryPath"
            :placeholder="t('deploySettings.hostDialog.phpPathPlaceholder')"
            clearable
          />
        </el-form-item>

        <el-form-item :label="t('deploySettings.hostDialog.healthUrl')">
          <el-input
            id="host-health"
            v-model="hostForm.healthCheckUrl"
            :placeholder="t('deploySettings.hostDialog.healthUrlPlaceholder')"
            clearable
          />
        </el-form-item>
        <el-form-item v-if="hostForm.healthCheckUrl" :label="t('deploySettings.wizard.autoRollback')">
          <el-switch id="host-auto-rollback" v-model="hostForm.autoRollback" />
        </el-form-item>

        <!-- Phase 7.5+++ nksdeploy compat — shared dirs/files. Stored
             as comma-separated text in the form, parsed/joined on
             submit/load so the v-model stays a simple string. -->
        <el-form-item :label="t('deploySettings.hostDialog.sharedDirs')">
          <el-input
            id="host-shared-dirs"
            v-model="hostForm._sharedDirsCsv"
            :placeholder="t('deploySettings.hostDialog.sharedDirsPlaceholder')"
            clearable
          />
          <div class="field-hint">{{ t('deploySettings.hostDialog.sharedDirsHelp') }}</div>
        </el-form-item>
        <el-form-item :label="t('deploySettings.hostDialog.sharedFiles')">
          <el-input
            id="host-shared-files"
            v-model="hostForm._sharedFilesCsv"
            :placeholder="t('deploySettings.hostDialog.sharedFilesPlaceholder')"
            clearable
          />
          <div class="field-hint">{{ t('deploySettings.hostDialog.sharedFilesHelp') }}</div>
        </el-form-item>
      </el-form>

      <!-- Phase 7.5+++ — TCP probe button. Surfaces inline status next
           to the action so operators see the result without leaving
           the dialog. Disabled while no host is set or while in flight. -->
      <div v-if="hostForm.sshHost" class="test-conn-row">
        <el-button
          size="small" plain
          :loading="testingConnection"
          :disabled="!hostForm.sshHost || !hostForm.sshPort"
          @click="onTestConnection"
        >
          {{ t('deploySettings.hostDialog.testConnection') }}
        </el-button>
        <span v-if="testConnectionResult" class="test-conn-result"
              :class="{ ok: testConnectionResult.ok, fail: !testConnectionResult.ok }">
          <el-icon v-if="testConnectionResult.ok"><CircleCheck /></el-icon>
          <el-icon v-else><CircleClose /></el-icon>
          <span v-if="testConnectionResult.ok">
            {{ t('deploySettings.hostDialog.testConnectionOk',
                 { ms: testConnectionResult.latencyMs }) }}
          </span>
          <span v-else>{{ testConnectionResult.error }}</span>
        </span>
      </div>

      <template #footer>
        <el-button @click="hostModalOpen = false">{{ t('deploySettings.common.cancel') }}</el-button>
        <el-button type="primary" @click="submitHostForm">
          {{ editingHost ? t('deploySettings.common.edit') : t('deploySettings.hosts.addHost') }}
        </el-button>
      </template>
    </el-dialog>
  </div>
</template>

<script setup lang="ts">
import { onMounted, reactive, ref, computed, watch } from 'vue'
import { useI18n } from 'vue-i18n'
import { formatBytes as formatBytesLocale } from '../../utils/format'
import { useRouter } from 'vue-router'
import { ElMessage, ElMessageBox, ElNotification } from 'element-plus'
import type { FormInstance, FormItemRule, FormRules } from 'element-plus'
import { useDeploySettingsStore } from '../../stores/deploySettings'
import { CircleCheck, CircleClose } from '@element-plus/icons-vue'
import HostSettingsCard from './HostSettingsCard.vue'
import ReadinessBlockerList from './ReadinessBlockerList.vue'
import { listMcpGrants, subscribeEventsMap, fetchPlugins, daemonBaseUrl, daemonAuthHeaders } from '../../api/daemon'
import { onBeforeUnmount } from 'vue'
import {
  fetchDeploySnapshots,
  defaultDeployHost,
  defaultDeploySettings,
  restoreSnapshot,
  snapshotNow,
  testHostConnection,
  testHook,
  testNotification,
} from '../../api/deploy'
import type { DeployHostConfig, DeployHookConfig, DeploySnapshotEntry, DeploySettings, TestHostConnectionResult } from '../../api/deploy'

const { t, locale } = useI18n()
const props = defineProps<{ domain: string }>()

const store = useDeploySettingsStore()
const saving = ref(false)
const activeSection = ref('hosts')

// Phase 7.5+++ Settings redesign — dirty tracking by snapshotting the
// last-saved settings JSON on load + every save and comparing against
// the live reactive copy. Cheap O(n) JSON diff is plenty since the
// settings payload is small (~kilobytes).
const lastSavedSnapshot = ref<string>('')
const dirty = computed(() => JSON.stringify(settings) !== lastSavedSnapshot.value)

const SECTION_LABEL_KEYS: Record<string, string> = {
  hosts: 'deploySettings.tabs.hosts',
  snapshots: 'deploySettings.tabs.snapshots',
  hooks: 'deploySettings.tabs.hooks',
  notifications: 'deploySettings.tabs.notifications',
  advanced: 'deploySettings.tabs.advanced',
}
const activeSectionLabel = computed(() =>
  t(SECTION_LABEL_KEYS[activeSection.value] ?? 'deploySettings.tabs.hosts'))

async function discardChanges(): Promise<void> {
  try {
    await ElMessageBox.confirm(
      t('deploySettings.discardConfirmMessage'),
      t('deploySettings.discardConfirmTitle'),
      { type: 'warning' },
    )
  } catch { return }
  const snap = JSON.parse(lastSavedSnapshot.value || '{}') as DeploySettings
  Object.assign(settings, snap)
  ElMessage.success(t('deploySettings.discarded'))
}

// Deep-reactive local copy that we mutate freely; saved explicitly.
const settings = reactive<DeploySettings>(defaultDeploySettings())
const snapshots = ref<DeploySnapshotEntry[]>([])

// Phase 7.5+++ — disk impact aggregates over the loaded snapshot list.
// Drives the inline "12 snapshots · 240 MB" summary; cheap reduce so
// the operator sees impact without opening a new endpoint.
// Daemons that do not send `kind` still tell it by the folder of the file.
function snapshotKind(s: DeploySnapshotEntry): 'pre-deploy' | 'manual' {
  return s.kind ?? (/[\\/]pre-deploy[\\/]/.test(s.path) ? 'pre-deploy' : 'manual')
}

// Phase 7.5+++ Hooks redesign — color-code event tags by lifecycle
// position so an operator can scan a long hook list and see which
// stage each one fires at without reading the label.
function eventTagType(event: string): 'success' | 'warning' | 'danger' | 'info' | 'primary' {
  if (event === 'pre_deploy' || event === 'post_fetch') return 'info'
  if (event === 'pre_switch' || event === 'post_switch') return 'primary'
  if (event === 'on_failure' || event === 'on_rollback') return 'danger'
  return 'info'
}
const snapshotsFilter = ref<'all' | 'pre-deploy' | 'manual'>('all')
const filteredSnapshots = computed(() =>
  snapshotsFilter.value === 'all'
    ? snapshots.value
    : snapshots.value.filter(s => snapshotKind(s) === snapshotsFilter.value))

const snapshotsTotalBytes = computed<number>(() =>
  snapshots.value.reduce((sum, s) => sum + (s.sizeBytes ?? 0), 0))
const snapshotsOldestAt = computed<string | null>(() => {
  if (snapshots.value.length === 0) return null
  // Endpoint returns newest-first per current Program.cs ORDER BY, so
  // the LAST element is the oldest. Falls back to min() if order ever
  // changes — defensive against contract drift.
  let oldest = snapshots.value[snapshots.value.length - 1].createdAt
  for (const s of snapshots.value) {
    if (s.createdAt && s.createdAt < oldest) oldest = s.createdAt
  }
  return oldest
})
// In-flight restore deployId — disables the OTHER snapshots' Restore
// buttons while one is running so the user can't double-fire the
// destructive flow against a different row mid-restore.
const restoringId = ref<string | null>(null)
// In-flight on-demand snapshot — locks the button + the Restore actions
// so a snapshot-now and a restore can't race for the same site's DB.
const snapshotting = ref(false)

// Stable IDs for label/input associations (WCAG 1.3.1)
const ids = {
  snapshotEnabled: 'snap-enabled',
  retentionDays: 'snap-retention',
  slackWebhook: 'notif-slack',
  emailInput: 'notif-email-input',
  keepReleases: 'adv-keep',
  lockTimeout: 'adv-lock-timeout',
  allowConcurrent: 'adv-concurrent',
  envKey: 'adv-env-key',
  envVal: 'adv-env-val',
}

// Phase 7.5+++ — MCP grants visibility per site. Counts active grants
// where targetPattern matches this domain (exact or wildcard '*'). Best-
// effort: silently degrades to 0 if MCP is disabled or the request fails.
const router = useRouter()
const mcpGrantsCount = ref<number>(0)

async function loadMcpGrantsCount(): Promise<void> {
  try {
    const result = await listMcpGrants(false, 1, 500)
    const dom = props.domain.toLowerCase()
    mcpGrantsCount.value = result.entries.filter((g) => {
      const tp = (g.targetPattern || '').toLowerCase()
      return tp === '*' || tp === dom
    }).length
  } catch {
    mcpGrantsCount.value = 0
  }
}

function goToMcpGrants(): void {
  router.push({ path: '/mcp/grants', query: { target: props.domain } })
}

// #109 — deploy backend identity badge in the header. Two-source
// detection so the badge reflects the EFFECTIVE backend, not just
// plugin presence:
//   1. X-Wdc-Backend-Mode response header (#109-D1) — authoritative
//      "which handler ACTUALLY served this request" signal. Values:
//      "built-in" (default, host's Program.cs handlers) or "plugin"
//      (after the operator flips deploy.useLegacyHostHandlers=false
//      and plugin parity is proven).
//   2. /api/plugins — falls back to plugin-presence check if the header
//      isn't available (older daemon binaries that predate D1).
//
// `effectiveMode` wins — when both signals exist, the header is the
// truth: a plugin can be LOADED in /api/plugins but still
// host-handlers-win because of route-conflict guard, in which case the
// badge correctly shows "built-in".
//
// Best-effort: silently degrades to "built-in" if both signals fail —
// never blocks the settings panel from rendering.
const deployBackendVersion = ref<string | null>(null)
const deployBackendEffectiveMode = ref<'built-in' | 'plugin' | null>(null)
// #109-D1+: cached readiness payload from /api/admin/plugin-readiness.
// When non-null, the badge becomes a popover trigger showing blockers +
// recommendation inline. Null when fetch fails (old daemon binaries
// pre-D1 don't expose this endpoint) — UI falls back to plain tooltip.
interface DeployReadinessBlockerDetail {
  summary: string
  phase: string
  remediation: string
}
interface DeployReadiness {
  mode: 'built-in' | 'plugin'
  pluginLoaded: boolean
  pluginVersion: string | null
  useLegacyHostHandlers: boolean
  // Iter 56 (#258) — value baked at daemon boot. Conditional handler
  // registration honours bootLegacyHostHandlers, not the live setting,
  // so the GUI must show "restart pending" when these drift.
  bootLegacyHostHandlers?: boolean
  restartPending?: boolean
  readyToFlip: boolean
  blockers: string[]
  blockerDetails?: DeployReadinessBlockerDetail[]
  // Iter 62 — list of daemon endpoints wrapped in
  // `if (legacyHostHandlersAtBoot)` blocks. Empty when older daemon
  // doesn't expose the field (graceful degradation).
  gatedEndpoints?: string[]
  recommendation: string
}
const deployBackendReadiness = ref<DeployReadiness | null>(null)
const readinessRefreshing = ref<boolean>(false)
async function refreshDeployBackendInfo(): Promise<void> {
  readinessRefreshing.value = true
  try {
    await loadDeployBackendInfo()
  } finally {
    readinessRefreshing.value = false
  }
}

// Iter 16 — cross-navigation from per-site readiness popover to the
// global Settings deploy-subsystem section. Same readyToFlip state is
// authoritative on both pages; this saves the operator from having to
// navigate manually after diagnosing the lock state from the per-site
// popover. Anchor `deploy-subsystem` was added in Settings.vue alongside
// this commit.
function openGlobalSettings(): void {
  void router.push({ path: '/settings', query: { tab: 'advanced', scroll: 'deploy-subsystem' } })
}
const deployBackendIsPlugin = computed<boolean>(() =>
  // Header wins when present.
  deployBackendEffectiveMode.value === 'plugin'
  // Otherwise fall back to plugin-presence (legacy detection).
  || (deployBackendEffectiveMode.value === null && deployBackendVersion.value !== null))
const deployBackendBadge = computed<string>(() =>
  deployBackendIsPlugin.value
    ? (deployBackendVersion.value
        ? `🔌 plugin v${deployBackendVersion.value}`
        : '🔌 plugin')
    : `⚙ ${t('deploySettings.backendBuiltIn')}`)
const deployBackendTooltip = computed<string>(() =>
  deployBackendIsPlugin.value
    ? t('deploySettings.backendPluginTooltip', { v: deployBackendVersion.value ?? '?' })
    : t('deploySettings.backendBuiltInTooltip'))

async function loadDeployBackendInfo(): Promise<void> {
  // Plugin presence check via /api/plugins — gives us the version when
  // plugin is loaded (may or may not be the active backend).
  try {
    const plugins = await fetchPlugins()
    const deployPlugin = plugins.find((p) => p.id === 'nks.wdc.deploy')
    deployBackendVersion.value = deployPlugin?.version ?? null
  } catch {
    deployBackendVersion.value = null
  }
  // Authoritative effective-mode probe via X-Wdc-Backend-Mode header.
  // Cheap GET that the gate middleware always tags. Use raw fetch with
  // daemon auth headers (the json() helper in api/daemon.ts parses body
  // and discards Response — we need response.headers here). Falls back
  // silently if header is missing (pre-D1 daemon binary) — the plugin-
  // presence check above is the legacy signal.
  try {
    const probe = await fetch(
      `${daemonBaseUrl()}/api/nks.wdc.deploy/sites/${encodeURIComponent(props.domain)}/history?limit=1`,
      { method: 'GET', headers: daemonAuthHeaders() }
    )
    const mode = probe.headers.get('X-Wdc-Backend-Mode')
    if (mode === 'built-in' || mode === 'plugin') {
      deployBackendEffectiveMode.value = mode
    }
  } catch {
    // Probe failed — leave effectiveMode null so the version-based
    // fallback in deployBackendIsPlugin kicks in.
  }
  // Readiness diagnostic — feeds the click-popover with structured
  // blockers + recommendation. Optional (older daemons return 404),
  // graceful degrade leaves popover off and falls back to plain tooltip.
  try {
    // Iter 18: opt into ?explain=true so each blocker carries phase +
    // remediation. Older daemons without the explain branch return the
    // flat shape — type signature treats blockerDetails as optional so
    // the popover falls back to just summary lines for old payloads.
    const probe = await fetch(
      `${daemonBaseUrl()}/api/admin/plugin-readiness?explain=true`,
      { method: 'GET', headers: daemonAuthHeaders() }
    )
    if (probe.ok) {
      deployBackendReadiness.value = await probe.json()
    }
  } catch { /* graceful degrade */ }
}

// Phase 7.5+++ — also live-refresh the badge when grants change
// elsewhere (banner approve, McpGrants page bulk-revoke, plugin
// install). Cleaned up on unmount so EventSource count stays bounded.
let unsubscribeGrantSse: (() => void) | null = null

onMounted(async () => {
  const loaded = await store.loadForDomain(props.domain)
  Object.assign(settings, loaded)
  lastSavedSnapshot.value = JSON.stringify(settings)

  snapshots.value = await fetchDeploySnapshots(props.domain)
  void loadMcpGrantsCount()
  void loadDeployBackendInfo()
  unsubscribeGrantSse = subscribeEventsMap({
    'mcp:grant-changed': () => { void loadMcpGrantsCount() },
    // Iter 28: live-refresh readiness when deploy.* settings change in
    // another tab (e.g. operator flips useLegacyHostHandlers in global
    // Settings). Without this, popover info goes stale until manual
    // re-check or page reload.
    'deploy:settings-changed': () => { void loadDeployBackendInfo() },
  })
})

onBeforeUnmount(() => {
  if (unsubscribeGrantSse) { unsubscribeGrantSse(); unsubscribeGrantSse = null }
})

async function saveSettings(): Promise<void> {
  saving.value = true
  try {
    await store.save(props.domain, { ...settings })
    lastSavedSnapshot.value = JSON.stringify(settings)
    ElMessage.success(t('deploySettings.saveSuccess'))
  } catch (e) {
    const msg = e instanceof Error ? e.message : ''
    if (msg === 'PENDING_BACKEND') {
      lastSavedSnapshot.value = JSON.stringify(settings)
      ElMessage.info(t('deploySettings.saveLocalOnly'))
    } else if (msg === 'LOAD_FAILED') {
      ElMessage.error(t('deploySettings.saveBlockedLoadFailed'))
    } else {
      ElMessage.error(msg || t('deploySettings.saveFailed'))
    }
  } finally {
    saving.value = false
  }
}

// ── Hosts ─────────────────────────────────────────────────────────────────────

const hostModalOpen = ref(false)
const editingHost = ref<string | null>(null)
const hostFormRef = ref<FormInstance>()

// Phase 7.5+++ — TCP probe button state. Result is null until the
// operator clicks Test, then sticks until they change a field that
// invalidates it (handled via watch below) or close the dialog.
const testingConnection = ref(false)

const testingChannel = ref<'slack' | 'email' | null>(null)

/** Sends one test message with the values in the form, saved or not. */
async function onTestChannel(channel: 'slack' | 'email'): Promise<void> {
  testingChannel.value = channel
  try {
    const n = settings.notifications
    const r = await testNotification(props.domain, channel === 'slack'
      ? { channel, slackWebhook: n.slackWebhook }
      : {
          channel,
          emailRecipients: n.emailRecipients,
          smtpHost: n.smtpHost || undefined,
          smtpPort: n.smtpPort || undefined,
          mailFrom: n.mailFrom || undefined,
        })
    ElNotification(r.ok
      ? {
          title: t('deploySettings.notifications.testOkTitle'),
          message: t('deploySettings.notifications.testOkBody', { ms: r.durationMs }),
          type: 'success',
          duration: 4000,
        }
      : {
          title: t('deploySettings.notifications.testFailTitle'),
          message: r.error ?? t('deploySettings.notifications.testFailGeneric'),
          type: 'error',
          duration: 8000,
        })
  } catch (e) {
    ElMessage.error((e as Error).message || t('deploySettings.notifications.testFailGeneric'))
  } finally {
    testingChannel.value = null
  }
}

// Phase 7.5+++ — track which hook is currently being test-fired so the
// rest can be disabled (one fire at a time keeps the operator from
// stacking concurrent process launches that step on each other's
// stdout in the daemon log).
const testingHookIdx = ref<number | null>(null)
async function onTestHook(idx: number, hook: DeployHookConfig): Promise<void> {
  if (testingHookIdx.value !== null) return
  testingHookIdx.value = idx
  try {
    const r = await testHook(props.domain, {
      type: hook.type,
      command: hook.command,
      timeoutSeconds: hook.timeoutSeconds,
      description: hook.description,
    })
    if (r.ok) {
      ElNotification({
        title: t('deploySettings.hooks.testOkTitle'),
        message: t('deploySettings.hooks.testOkBody', { ms: r.durationMs }),
        type: 'success',
        duration: 4000,
      })
    } else {
      ElNotification({
        title: t('deploySettings.hooks.testFailTitle'),
        message: r.error ?? t('deploySettings.hooks.testFailGeneric'),
        type: 'error',
        duration: 8000,
      })
    }
  } catch (e) {
    ElMessage.error((e as Error).message || t('deploySettings.hooks.testFailGeneric'))
  } finally {
    testingHookIdx.value = null
  }
}
const testConnectionResult = ref<TestHostConnectionResult | null>(null)

async function onTestConnection(): Promise<void> {
  if (testingConnection.value) return
  testingConnection.value = true
  testConnectionResult.value = null
  try {
    testConnectionResult.value = await testHostConnection(
      hostForm.sshHost.trim(),
      hostForm.sshPort,
    )
  } catch (e) {
    testConnectionResult.value = {
      ok: false,
      error: t('deploySettings.hostDialog.testConnectionRequestFailed', {
        error: (e as Error).message,
      }),
    }
  } finally {
    testingConnection.value = false
  }
}

// Form-shape extends DeployHostConfig with two CSV fields backing
// sharedDirs/sharedFiles arrays. Conversion happens on open/submit.
type HostForm = DeployHostConfig & { _sharedDirsCsv: string; _sharedFilesCsv: string }

function emptyHostForm(): HostForm {
  return { ...defaultDeployHost(), _sharedDirsCsv: '', _sharedFilesCsv: '' }
}

const hostForm = reactive<HostForm>(emptyHostForm())

/** Local folders come as a pair; the SSH fields matter only to a host without them. */
const isLocalHost = computed(() => !!hostForm.localSourcePath || !!hostForm.localTargetPath)
const requiredForLocal = (field: 'localSourcePath' | 'localTargetPath', message: string): FormItemRule => ({
  validator: (_rule, _value, done) => done(isLocalHost.value && !hostForm[field] ? new Error(t(message)) : undefined),
  trigger: 'blur',
})
const requiredForSsh = (field: 'sshHost' | 'sshUser' | 'remotePath', message: string): FormItemRule => ({
  validator: (_rule, _value, done) => done(!isLocalHost.value && !hostForm[field] ? new Error(t(message)) : undefined),
  trigger: 'blur',
})

const hostRules: FormRules = {
  name: [
    { required: true, message: t('deploySettings.hostDialog.rules.nameRequired'), trigger: 'blur' },
    { pattern: /^[a-z0-9_-]+$/, message: t('deploySettings.hostDialog.rules.nameFormat'), trigger: 'blur' },
  ],
  localSourcePath: [requiredForLocal('localSourcePath', 'deploySettings.hostDialog.rules.localPathsRequired')],
  localTargetPath: [requiredForLocal('localTargetPath', 'deploySettings.hostDialog.rules.localPathsRequired')],
  sshHost: [requiredForSsh('sshHost', 'deploySettings.hostDialog.rules.sshHostRequired')],
  sshUser: [requiredForSsh('sshUser', 'deploySettings.hostDialog.rules.sshUserRequired')],
  remotePath: [requiredForSsh('remotePath', 'deploySettings.hostDialog.rules.remotePathRequired')],
  branch: [{ required: true, message: t('deploySettings.hostDialog.rules.branchRequired'), trigger: 'blur' }],
}

function openAddHostModal(): void {
  editingHost.value = null
  Object.assign(hostForm, emptyHostForm())
  hostModalOpen.value = true
}

function openEditHostModal(host: DeployHostConfig): void {
  editingHost.value = host.name
  Object.assign(hostForm, {
    ...emptyHostForm(),
    ...host,
    _sharedDirsCsv: (host.sharedDirs ?? []).join(', '),
    _sharedFilesCsv: (host.sharedFiles ?? []).join(', '),
  })
  hostModalOpen.value = true
}

function onHostModalOpen(): void {
  hostFormRef.value?.clearValidate()
  // Reset the TCP probe result every time the dialog opens — a probe
  // result from the last add/edit should NOT carry over to the next.
  testConnectionResult.value = null
}

async function submitHostForm(): Promise<void> {
  const valid = await hostFormRef.value?.validate().catch(() => false)
  if (!valid) return

  const payload: DeployHostConfig = {
    name: hostForm.name,
    sshHost: hostForm.sshHost,
    sshUser: hostForm.sshUser,
    sshPort: hostForm.sshPort,
    remotePath: hostForm.remotePath,
    branch: hostForm.branch,
    composerInstall: hostForm.composerInstall,
    runMigrations: hostForm.runMigrations,
    soakSeconds: hostForm.soakSeconds,
    autoRollback: hostForm.autoRollback,
  }
  if (hostForm.phpBinaryPath) payload.phpBinaryPath = hostForm.phpBinaryPath
  if (hostForm.healthCheckUrl) payload.healthCheckUrl = hostForm.healthCheckUrl
  if (hostForm.localSourcePath) payload.localSourcePath = hostForm.localSourcePath
  if (hostForm.localTargetPath) payload.localTargetPath = hostForm.localTargetPath
  const sharedDirs = hostForm._sharedDirsCsv.split(',').map(s => s.trim()).filter(Boolean)
  const sharedFiles = hostForm._sharedFilesCsv.split(',').map(s => s.trim()).filter(Boolean)
  if (sharedDirs.length > 0) payload.sharedDirs = sharedDirs
  if (sharedFiles.length > 0) payload.sharedFiles = sharedFiles

  if (editingHost.value) {
    store.updateHost(props.domain, editingHost.value, payload)
    const idx = settings.hosts.findIndex(h => h.name === editingHost.value)
    if (idx !== -1) settings.hosts.splice(idx, 1, { ...payload })
  } else {
    if (settings.hosts.some(h => h.name === payload.name)) {
      ElMessage.error(t('toast.hostExists', { name: payload.name }))
      return
    }
    store.addHost(props.domain, payload)
    settings.hosts.push({ ...payload })
  }
  hostModalOpen.value = false
  ElMessage.success(t(editingHost.value ? 'deploySettings.hosts.hostUpdated' : 'deploySettings.hosts.hostAdded'))
}

async function removeHost(name: string): Promise<void> {
  try {
    await ElMessageBox.confirm(
      t('deploySettings.hosts.removeConfirmMessage', { name }),
      t('deploySettings.hosts.removeConfirmTitle'),
      {
        type: 'warning',
        confirmButtonText: t('deploySettings.common.remove'),
        cancelButtonText: t('deploySettings.common.cancel'),
      },
    )
  } catch {
    return
  }
  store.removeHost(props.domain, name)
  const idx = settings.hosts.findIndex(h => h.name === name)
  if (idx !== -1) settings.hosts.splice(idx, 1)
  ElMessage.success(t('toast.hostRemoved', { name }))
}

// ── Hooks ─────────────────────────────────────────────────────────────────────

function defaultHook(): DeployHookConfig {
  // Phase 7.5+++ — explicitly enabled by default (matches the
  // `?? true` fallback we apply when reading legacy configs without
  // the field). Description starts empty so operators see the
  // placeholder hint rather than baked-in noise.
  return { event: 'post_switch', type: 'shell', command: '', timeoutSeconds: 30, enabled: true, description: '' }
}

function addHook(): void {
  settings.hooks.push(defaultHook())
}

function removeHook(idx: number): void {
  settings.hooks.splice(idx, 1)
}

function moveHook(idx: number, delta: -1 | 1): void {
  const target = idx + delta
  if (target < 0 || target >= settings.hooks.length) return
  const tmp = settings.hooks[idx]
  settings.hooks[idx] = settings.hooks[target]
  settings.hooks[target] = tmp
}

// ── Notifications ─────────────────────────────────────────────────────────────

const emailInputValue = ref('')

function addEmailRecipient(): void {
  const val = emailInputValue.value.trim()
  if (!val) return
  if (settings.notifications.emailRecipients.includes(val)) {
    emailInputValue.value = ''
    return
  }
  settings.notifications.emailRecipients.push(val)
  emailInputValue.value = ''
}

function removeEmailRecipient(idx: number): void {
  settings.notifications.emailRecipients.splice(idx, 1)
}

// ── Advanced / env vars ───────────────────────────────────────────────────────

const newEnvKey = ref('')
const newEnvVal = ref('')

function addEnvVar(): void {
  const key = newEnvKey.value.trim()
  if (!key) return
  settings.advanced.envVars[key] = newEnvVal.value
  newEnvKey.value = ''
  newEnvVal.value = ''
}

function removeEnvVar(key: string): void {
  delete settings.advanced.envVars[key]
  // Trigger reactivity — reassign the object
  settings.advanced.envVars = { ...settings.advanced.envVars }
}

// ── Snapshots ─────────────────────────────────────────────────────────────────

/**
 * Phase 6.6 — fire an on-demand snapshot. No type-to-confirm because
 * snapshot is non-destructive (READS the live DB; no DB writes). Refreshes
 * the snapshot list so the new entry appears immediately.
 */
async function onSnapshotNow(): Promise<void> {
  if (snapshotting.value) return
  snapshotting.value = true
  try {
    const result = await snapshotNow(props.domain)
    ElMessage.success(
      t('deploySettings.snapshot.snapshotDone', { size: formatBytes(result.sizeBytes) }),
    )
    snapshots.value = await fetchDeploySnapshots(props.domain)
  } catch (err) {
    const msg = err instanceof Error ? err.message : String(err)
    ElMessage.error(t('toast.snapshotFailed', { err: msg }))
  } finally {
    snapshotting.value = false
  }
}

/**
 * Phase 6.4 — operator-driven snapshot restore, confirmed via type-to-match
 * dialog (mirrors the destructive-deploy modal pattern).
 */
async function onRestoreSnapshot(snapshot: DeploySnapshotEntry): Promise<void> {
  if (restoringId.value !== null) return
  // Type-to-confirm so a stray click can't fire the destructive flow.
  // The deployId short-form is enough to cross-reference with the
  // archive path the daemon shows in error messages.
  const shortId = snapshot.id.slice(0, 8)
  try {
    await ElMessageBox.prompt(
      t('deploySettings.snapshot.restorePromptMessage', {
        id: shortId,
        domain: props.domain,
        date: formatDate(snapshot.createdAt),
      }),
      t('deploySettings.snapshot.restorePromptTitle'),
      {
        confirmButtonText: t('deploySettings.snapshot.restore'),
        confirmButtonClass: 'el-button--danger',
        cancelButtonText: t('deploySettings.common.cancel'),
        type: 'warning',
        inputPattern: new RegExp(`^${shortId}$`),
        inputErrorMessage: t('deploySettings.snapshot.restorePromptMismatch', { id: shortId }),
      },
    )
  } catch {
    return // user cancelled
  }

  restoringId.value = snapshot.id
  try {
    const result = await restoreSnapshot(props.domain, snapshot.id)
    if (result.swappedTo) {
      const releaseName = result.swappedTo.split(/[/\\]/).pop() ?? ''
      ElNotification({
        title: t('deploySettings.snapshot.restoreOkTitle'),
        message: t('deploySettings.snapshot.restoreOkBody',
          { release: releaseName, size: formatBytes(result.backupSizeBytes ?? 0) }),
        type: 'success',
        duration: 6000,
      })
    } else {
      ElMessage.success(t('deploySettings.snapshot.restoreOkGeneric'))
    }
    snapshots.value = await fetchDeploySnapshots(props.domain)
  } catch (err) {
    const msg = err instanceof Error ? err.message : String(err)
    ElMessage.error(t('toast.restoreFailed', { err: msg }))
  } finally {
    restoringId.value = null
  }
}

// ── Formatters ────────────────────────────────────────────────────────────────

function formatDate(iso: string): string {
  return new Date(iso).toLocaleString()
}

function formatBytes(bytes: number): string {
  return formatBytesLocale(bytes, locale.value)
}

// Expose for parent, if needed
defineExpose({ saveSettings })
</script>

<style scoped>
.settings-panel {
  display: flex;
  flex-direction: column;
  gap: 0;
}

/* Phase 7.5+++ Settings redesign — sticky save bar styling */
.settings-header {
  position: sticky;
  top: 0;
  z-index: 10;
  display: flex;
  align-items: center;
  justify-content: space-between;
  padding: var(--wdc-space-3-5) var(--wdc-space-4-5);
  background: var(--wdc-surface);
  border-bottom: 1px solid var(--wdc-border);
  margin-bottom: var(--wdc-space-4);
  gap: var(--wdc-space-3);
  backdrop-filter: blur(12px) saturate(1.2);
  -webkit-backdrop-filter: blur(12px) saturate(1.2);
}
.settings-header-left {
  display: flex;
  align-items: center;
  gap: var(--wdc-space-2);
  flex-wrap: wrap;
}
.settings-domain {
  font-weight: 700;
  font-size: 14px;
  font-family: ui-monospace, 'JetBrains Mono', Consolas, monospace;
}
.settings-section-label {
  color: var(--el-text-color-secondary);
  font-size: 13px;
}
.dirty-tag { margin-left: 4px; }
.mcp-grants-tag {
  margin-left: var(--wdc-space-1);
  cursor: pointer;
  user-select: none;
}
.mcp-grants-tag:hover {
  background: var(--el-color-info-light-7);
}
/* #109 — backend identity badge sits next to grants tag in the header.
   Static (no click), default cursor distinguishes it from clickable tags. */
.deploy-backend-tag {
  margin-left: var(--wdc-space-1);
}
.settings-header-actions {
  display: flex;
  gap: var(--wdc-space-2);
}

.section-intro {
  display: flex;
  flex-direction: column;
  gap: var(--wdc-space-1);
  margin-bottom: var(--wdc-space-1);
}
.section-h2 {
  margin: 0;
  font-size: 18px;
  font-weight: 700;
}
.section-lead {
  margin: 0;
  color: var(--el-text-color-secondary);
  font-size: 13px;
  line-height: 1.5;
}

/* Hosts grid */
.hosts-toolbar {
  display: flex;
  align-items: center;
  justify-content: space-between;
  margin-bottom: var(--wdc-space-3);
  gap: var(--wdc-space-3);
}
.hosts-count { font-size: 13px; }
.hosts-grid {
  display: grid;
  gap: var(--wdc-space-3);
  grid-template-columns: 1fr;
}
.hosts-empty {
  padding: var(--wdc-space-6-5) var(--wdc-space-4-5);
  background: var(--wdc-surface-2);
  border: 1px dashed var(--wdc-border-strong);
  border-radius: var(--wdc-radius);
  text-align: center;
}
.empty-title {
  margin: 0 0 var(--wdc-space-1);
  font-size: 16px;
  font-weight: 600;
  color: var(--el-text-color-primary);
}
.empty-lead {
  margin: 0 0 var(--wdc-space-4);
  color: var(--el-text-color-secondary);
  font-size: 13px;
  /* responsive: removed fixed cap */
}

/* Left-tab layout overrides */
.settings-tabs :deep(.el-tabs__header.is-left) {
  min-width: 140px;
}

.section-body {
  display: flex;
  flex-direction: column;
  gap: var(--wdc-space-4-5);
  padding: 0 var(--wdc-space-5) var(--wdc-space-5);
}

.section-header {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: var(--wdc-space-3);
}

.section-title {
  margin: 0;
  font-size: 15px;
  font-weight: 600;
}

.section-footer {
  padding-top: var(--wdc-space-2);
}

.settings-form {
  /* responsive: removed fixed cap */
}

.field-hint {
  margin-top: var(--wdc-space-1);
  font-size: 12px;
  line-height: 1.45;
  color: var(--el-text-color-secondary);
}

.hosts-table {
  width: 100%;
}

.mono {
  font-family: ui-monospace, 'JetBrains Mono', Consolas, monospace;
  font-size: 12px;
}

.muted {
  color: var(--el-text-color-secondary);
  font-size: 13px;
}

/* Snapshot section */
.snapshot-notice {
  /* responsive: removed fixed cap */
}

/* Phase 7.5+++ — snapshots timeline */
.snapshots-header {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: var(--wdc-space-3);
}
.snapshots-filter { margin-left: auto; }
.snapshots-summary { font-size: 12px; }
.snapshots-timeline {
  list-style: none;
  margin: var(--wdc-space-3) 0 0;
  padding: 0;
  position: relative;
}
.snapshots-timeline::before {
  content: '';
  position: absolute;
  left: 7px;
  top: 8px;
  bottom: 8px;
  width: 2px;
  background: var(--wdc-border);
}
.timeline-item {
  position: relative;
  padding: var(--wdc-space-2) 0 var(--wdc-space-2) var(--wdc-space-5);
}
.timeline-dot {
  position: absolute;
  left: 2px;
  top: 12px;
  width: 12px;
  height: 12px;
  border-radius: 50%;
  background: var(--el-color-primary);
  box-shadow: 0 0 0 2px var(--el-bg-color);
}
.tl-pre-deploy .timeline-dot { background: var(--el-color-info); }
.tl-manual    .timeline-dot { background: var(--el-color-warning); }
.timeline-content {
  display: flex;
  flex-direction: column;
  gap: var(--wdc-space-0-5);
}
.timeline-row {
  display: flex;
  align-items: center;
  gap: var(--wdc-space-2);
  flex-wrap: wrap;
}
.timeline-when { font-size: 13px; }
.timeline-path { font-size: 11px; word-break: break-all; }
.timeline-restore { margin-left: auto; }

.subsection {
  display: flex;
  flex-direction: column;
  gap: var(--wdc-space-2);
}

.subsection-header {
  font-weight: 600;
  font-size: 13px;
}

/* Advanced redesign #171 — Lifecycle + Env cards */
.advanced-grid {
  display: grid;
  gap: var(--wdc-space-3);
  grid-template-columns: 1fr;
}
.adv-card-header {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: var(--wdc-space-2);
}
.adv-card-title {
  display: inline-flex;
  align-items: center;
  gap: var(--wdc-space-2);
  font-weight: 600;
}
.adv-icon {
  display: inline-flex;
  align-items: center;
  justify-content: center;
  width: 28px;
  height: 28px;
  background: var(--wdc-accent-dim);
  border: 1px solid var(--wdc-accent-glow);
  border-radius: 50%;
  font-weight: 800;
  font-size: 12px;
  color: var(--wdc-accent);
  box-shadow: var(--wdc-shadow-sm);
}
.adv-card-lead {
  margin: 0 0 var(--wdc-space-3);
  font-size: 12px;
  line-height: 1.5;
}
.env-empty {
  padding: var(--wdc-space-2) 0;
  font-size: 12px;
}

/* Notifications redesign #156 — per-channel cards */
.notify-grid {
  display: grid;
  gap: var(--wdc-space-3);
  grid-template-columns: 1fr 1fr;
}
@media (max-width: 720px) {
  .notify-grid { grid-template-columns: 1fr; }
}
.notify-card-wide { grid-column: 1 / -1; }
.notify-card-header {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: var(--wdc-space-2);
}
.notify-card-title {
  display: flex;
  align-items: center;
  gap: var(--wdc-space-2);
  font-weight: 600;
}
.notify-channel-icon {
  display: inline-flex;
  align-items: center;
  justify-content: center;
  width: 28px;
  height: 28px;
  background: var(--wdc-accent-dim);
  border: 1px solid var(--wdc-accent-glow);
  border-radius: 50%;
  font-weight: 800;
  font-size: 12px;
  color: var(--wdc-accent);
  box-shadow: var(--wdc-shadow-sm);
}
.notify-card-lead {
  margin: 0 0 var(--wdc-space-3);
  font-size: 12px;
  line-height: 1.5;
}
.notify-triggers-group {
  display: flex;
  gap: var(--wdc-space-4);
  flex-wrap: wrap;
}

/* Hooks redesign #155 — card grid */
.hooks-grid {
  display: flex;
  flex-direction: column;
  gap: var(--wdc-space-3);
}
.hook-card.hook-disabled {
  opacity: 0.6;
  background: var(--wdc-surface-2);
}
.hook-card-header {
  display: flex;
  align-items: center;
  gap: var(--wdc-space-3);
  flex-wrap: wrap;
}
.hook-card-meta {
  display: flex;
  align-items: center;
  gap: var(--wdc-space-2);
  flex-wrap: wrap;
  flex: 1;
  min-width: 0;
}
.hook-desc-text {
  font-size: 14px;
  font-weight: 600;
  color: var(--el-text-color-primary);
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
}
.hook-card-actions {
  display: flex;
  align-items: center;
  gap: var(--wdc-space-1);
}
.hook-card-body { padding-top: 4px; }
.hook-row-flex {
  display: flex;
  flex-wrap: wrap;
  gap: var(--wdc-space-3);
  align-items: flex-start;
}

/* Legacy hook-row block — kept for any pages still using it */
.hook-row {
  display: flex;
  align-items: flex-start;
  gap: var(--wdc-space-2-5);
  padding: var(--wdc-space-3-5) var(--wdc-space-4);
  border: 1px solid var(--wdc-border);
  border-radius: var(--wdc-radius);
  transition: opacity 0.15s ease, box-shadow 0.15s, border-color 0.15s;
  box-shadow: var(--wdc-shadow-sm);
  background: var(--wdc-surface);
}
.hook-row:hover {
  border-color: var(--wdc-accent-glow);
  box-shadow: var(--wdc-shadow-card);
}
/* Phase 7.5+++ — visually de-emphasize disabled hooks but keep them
   readable so operators can see WHAT they disabled. */
.hook-row.hook-disabled {
  opacity: 0.55;
  background: var(--wdc-surface-2);
}
.hook-row.hook-disabled .hook-form {
  filter: grayscale(0.5);
}

.hook-order-btns {
  display: flex;
  flex-direction: column;
  gap: var(--wdc-space-0-5);
  padding-top: var(--wdc-space-5);
}

.hook-form {
  display: flex;
  flex-wrap: wrap;
  gap: var(--wdc-space-3);
  flex: 1;
}

.hook-form :deep(.el-form-item) {
  margin-bottom: 0;
}

.hook-remove {
  padding-top: var(--wdc-space-5-5);
}

.empty-state {
  padding: var(--wdc-space-5) 0;
  color: var(--el-text-color-secondary);
  font-size: 13px;
}

/* Notifications - email chips */
.chip-input-wrap {
  display: flex;
  flex-wrap: wrap;
  gap: var(--wdc-space-1-5);
  align-items: center;
  min-height: 36px;
  padding: var(--wdc-space-1-5) var(--wdc-space-2-5);
  border: 1px solid var(--wdc-border);
  border-radius: var(--wdc-radius-sm);
  background: var(--wdc-surface);
}

.email-chip {
  cursor: default;
}

.chip-input {
  flex: 1;
  min-width: 160px;
  border: none;
  outline: none;
}

.chip-input :deep(.el-input__wrapper) {
  box-shadow: none !important;
  background: transparent;
  padding: 0 var(--wdc-space-1);
}

/* Advanced - env vars */
.env-vars-wrap {
  display: flex;
  flex-direction: column;
  gap: var(--wdc-space-2);
  width: 100%;
  /* responsive: removed fixed cap */
}

.env-var-row {
  display: flex;
  align-items: center;
  gap: var(--wdc-space-2);
}

.env-key {
  width: 180px;
}

.env-val {
  flex: 1;
}

.env-sep {
  font-weight: 600;
  color: var(--el-text-color-secondary);
}

/* Form row helper */
.form-row {
  display: flex;
  gap: var(--wdc-space-3);
  flex-wrap: wrap;
  align-items: flex-start;
}

.form-row :deep(.el-form-item) {
  margin-bottom: 0;
}

/* Phase 7.5+++ — snapshots disk-impact summary. */
.snapshots-summary {
  font-size: 13px;
  margin: var(--wdc-space-1) 0 var(--wdc-space-2);
}
.snapshots-oldest { margin-left: 6px; }

/* Phase 7.5+++ — TCP probe row in host edit dialog. */
.test-conn-row {
  display: flex; align-items: center; gap: 12px; flex-wrap: wrap;
  margin-top: var(--wdc-space-2-5); padding: 10px 14px;
  background: var(--wdc-surface-2);
  border: 1px solid var(--wdc-border);
  border-radius: var(--wdc-radius-sm);
}
.test-conn-result {
  display: inline-flex; align-items: center; gap: 6px;
  font-size: 13px;
}
.test-conn-result.ok { color: var(--el-color-success); }
.test-conn-result.fail { color: var(--el-color-danger); }
</style>
