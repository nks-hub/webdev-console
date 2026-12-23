<template>
  <div class="wizard">
    <el-steps :active="activeStep" finish-status="success" simple>
      <el-step :title="t('deploySettings.wizard.step1Title')" />
      <el-step :title="t('deploySettings.wizard.step2Title')" />
      <el-step :title="t('deploySettings.wizard.step3Title')" />
    </el-steps>

    <div class="wizard-body">
      <!-- Step 0: host details -->
      <div v-if="activeStep === 0" class="wizard-step">
        <el-form label-position="top" :model="form" size="default">
          <el-form-item :label="t('deploySettings.wizard.host')" required>
            <el-input v-model="form.name" placeholder="production" />
            <div class="field-hint" :class="{ 'field-error': form.name && !nameValid }">
              {{ form.name && !nameValid
                ? t('deploySettings.hostDialog.rules.nameFormat')
                : t('deploySettings.wizard.hostHint') }}
            </div>
          </el-form-item>
          <el-form-item :label="t('deploySettings.hostDialog.localSourcePath')" required>
            <el-input
              v-model="form.localSourcePath"
              :placeholder="t('deploySettings.hostDialog.localSourcePathPlaceholder')"
            />
            <div class="field-hint">{{ t('deploySettings.wizard.sourceHint') }}</div>
          </el-form-item>
          <el-form-item :label="t('deploySettings.hostDialog.localTargetPath')" required>
            <el-input
              v-model="form.localTargetPath"
              :placeholder="t('deploySettings.hostDialog.localTargetPathPlaceholder')"
            />
            <div class="field-hint">{{ t('deploySettings.wizard.targetHint') }}</div>
          </el-form-item>
        </el-form>
      </div>

      <!-- Step 1: strategy -->
      <div v-if="activeStep === 1" class="wizard-step">
        <el-form label-position="top" :model="form" size="default">
          <el-form-item>
            <el-checkbox v-model="form.composerInstall">{{ t('deploySettings.hostDialog.composerInstall') }}</el-checkbox>
            <el-checkbox v-model="form.runMigrations">{{ t('deploySettings.hostDialog.runMigrations') }}</el-checkbox>
          </el-form-item>
          <el-form-item :label="t('deploySettings.wizard.healthCheckUrl')">
            <el-input v-model="form.healthCheckUrl" placeholder="https://myapp.example.com/_health" />
            <div class="field-hint">{{ t('deploySettings.wizard.healthCheckHint') }}</div>
          </el-form-item>
          <el-form-item :label="t('deploySettings.wizard.keepReleases')">
            <el-input-number v-model="keepReleases" :min="2" :max="20" />
          </el-form-item>
          <el-form-item>
            <el-checkbox v-model="form.autoRollback">{{ t('deploySettings.wizard.autoRollback') }}</el-checkbox>
          </el-form-item>
        </el-form>
      </div>

      <!-- Step 2: verify -->
      <div v-if="activeStep === 2" class="wizard-step">
        <el-alert
          type="info"
          :closable="false"
          show-icon
          :title="t('deploySettings.wizard.reviewTitle')"
          :description="t('deploySettings.wizard.reviewBody')"
        />
        <el-descriptions :column="1" border class="wizard-summary">
          <el-descriptions-item :label="t('deploySettings.wizard.summary.target')">{{ form.name }}</el-descriptions-item>
          <el-descriptions-item :label="t('deploySettings.hostDialog.localSourcePath')"><span class="mono">{{ form.localSourcePath }}</span></el-descriptions-item>
          <el-descriptions-item :label="t('deploySettings.hostDialog.localTargetPath')"><span class="mono">{{ form.localTargetPath }}</span></el-descriptions-item>
          <el-descriptions-item :label="t('deploySettings.wizard.summary.healthCheck')">{{ form.healthCheckUrl || t('deploySettings.wizard.summary.healthCheckNone') }}</el-descriptions-item>
          <el-descriptions-item :label="t('deploySettings.wizard.summary.keepReleases')">{{ keepReleases }}</el-descriptions-item>
        </el-descriptions>
      </div>
    </div>

    <div class="wizard-actions">
      <el-button v-if="activeStep > 0" plain @click="prev">{{ t('deploySettings.wizard.back') }}</el-button>
      <el-button @click="$emit('cancel')">{{ t('deploySettings.wizard.cancel') }}</el-button>
      <el-button v-if="activeStep < 2" type="primary" :disabled="!canAdvance" @click="next">{{ t('deploySettings.wizard.next') }}</el-button>
      <el-button v-else type="primary" :loading="saving" @click="finish">{{ t('deploySettings.wizard.finish') }}</el-button>
    </div>
  </div>
</template>

<script setup lang="ts">
import { computed, reactive, ref } from 'vue'
import { useI18n } from 'vue-i18n'
import { defaultDeployHost, type DeployHostConfig } from '../../api/deploy'

const { t } = useI18n()
defineProps<{ saving?: boolean }>()
const emit = defineEmits<{
  done: [host: DeployHostConfig, keepReleases: number]
  cancel: []
}>()

const activeStep = ref(0)
const form = reactive({ ...defaultDeployHost(), name: 'production' })
const keepReleases = ref(5)

const nameValid = computed(() => /^[a-z0-9_-]+$/.test(form.name))
const canAdvance = computed(() =>
  activeStep.value !== 0
  || (nameValid.value && !!form.localSourcePath?.trim() && !!form.localTargetPath?.trim()))

function next(): void { if (activeStep.value < 2) activeStep.value++ }
function prev(): void { if (activeStep.value > 0) activeStep.value-- }
function finish(): void {
  emit('done', {
    ...form,
    localSourcePath: form.localSourcePath?.trim(),
    localTargetPath: form.localTargetPath?.trim(),
  }, keepReleases.value)
}
</script>

<style scoped>
.wizard { display: flex; flex-direction: column; gap: 20px; }
.wizard-body { padding: 16px 0; min-height: 220px; }
.wizard-step { max-width: 540px; }
.wizard-summary { margin-top: 12px; }
.wizard-actions { display: flex; gap: 8px; justify-content: flex-end; }
.mono { font-family: ui-monospace, 'JetBrains Mono', Consolas, monospace; }
.field-hint { font-size: 12px; color: var(--el-text-color-secondary); margin-top: 4px; line-height: 1.45; }
.field-hint.field-error { color: var(--el-color-danger); }
</style>
