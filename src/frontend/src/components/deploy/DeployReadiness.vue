<template>
  <section v-if="localHosts.length > 0" class="readiness">
    <el-select
      v-if="localHosts.length > 1"
      v-model="host"
      class="readiness-host"
      :aria-label="t('deploy.quickBar.targetAria')"
    >
      <el-option v-for="h in localHosts" :key="h" :label="h" :value="h" />
    </el-select>
    <DiffSummary :changes="changes" :error="changesError" />
    <PreflightChecklist
      :checks="checks"
      :branch="checksBranch"
      :loading="checking"
      :error="checksError"
      @run="runChecks"
    />
  </section>
</template>

<script setup lang="ts">
import { computed, ref, watch } from 'vue'
import { fetchDeployChanges, runDeployChecks, type DeployChanges, type DeployCheck, type DeployHostConfig } from '../../api/deploy'
import { useI18n } from 'vue-i18n'
import DiffSummary from './DiffSummary.vue'
import PreflightChecklist from './PreflightChecklist.vue'

const props = defineProps<{
  domain: string
  hosts: DeployHostConfig[]
  /** Changes whenever the live release may have changed. */
  revision: unknown
}>()

const { t } = useI18n()

const localHosts = computed(() =>
  props.hosts.filter(h => h.localSourcePath && h.localTargetPath).map(h => h.name))
const host = ref('')
watch(localHosts, (names) => {
  if (!names.includes(host.value)) host.value = names[0] ?? ''
}, { immediate: true })

const changes = ref<DeployChanges | null>(null)
const changesError = ref('')
const checks = ref<DeployCheck[] | null>(null)
const checksBranch = ref<string | null>(null)
const checksError = ref('')
const checking = ref(false)

watch(host, () => {
  changes.value = null
  checks.value = null
  checksError.value = ''
})

watch([host, () => props.revision], async () => {
  const asked = host.value
  if (!asked) return
  try {
    const answer = await fetchDeployChanges(props.domain, asked)
    if (asked !== host.value) return
    changes.value = answer
    changesError.value = ''
  } catch (e) {
    if (asked === host.value) changesError.value = (e as Error).message
  }
}, { immediate: true })

async function runChecks(): Promise<void> {
  const asked = host.value
  checking.value = true
  checksError.value = ''
  try {
    const answer = await runDeployChecks(props.domain, asked)
    if (asked !== host.value) return
    checks.value = answer.checks
    checksBranch.value = answer.branch
  } catch (e) {
    if (asked === host.value) checksError.value = (e as Error).message
  } finally {
    checking.value = false
  }
}
</script>

<style scoped>
.readiness { display: flex; flex-direction: column; gap: 24px; }
.readiness-host { width: 220px; }
</style>
