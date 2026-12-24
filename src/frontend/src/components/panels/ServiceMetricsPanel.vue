<!-- Plugin panel "metrics-chart": CPU and memory of one service since the page was opened. -->
<template>
  <section class="panel">
    <template v-if="running">
      <div v-for="m in metrics" :key="m.title" class="metric">
        <div class="panel-head">
          <h2 class="panel-title">{{ m.title }}</h2>
          <span class="mono">{{ m.now }}</span>
        </div>
        <MetricsChart v-if="m.data.length > 2" :data="m.data" :tone="m.tone" :unit="m.unit" />
        <p v-else class="panel-note">{{ t('dashboard.metrics.collecting') }}</p>
      </div>
    </template>
    <p v-else class="panel-note">{{ t('services.card.notRunning') }}</p>
  </section>
</template>

<script setup lang="ts">
import { computed, ref, watch } from 'vue'
import { useI18n } from 'vue-i18n'
import { useDaemonStore } from '../../stores/daemon'
import { formatBytes, formatPercent } from '../../utils/format'
import { stateOf } from '../../utils/services'
import MetricsChart from '../shared/MetricsChart.vue'

const props = defineProps<{ serviceId: string }>()
const { t, locale } = useI18n()
const daemonStore = useDaemonStore()
const MAX_SAMPLES = 60
const cpu = ref<number[]>([])
const ram = ref<number[]>([])
const service = computed(() => daemonStore.services.find((s) => s.id === props.serviceId))
const running = computed(() => stateOf(service.value) === 'running')

const metrics = computed(() => [
  {
    title: t('dashboard.metrics.cpuUsage'), data: cpu.value, tone: 'accent' as const, unit: '%',
    now: formatPercent(service.value?.cpuPercent ?? 0, String(locale.value)),
  },
  {
    title: t('dashboard.metrics.memory'), data: ram.value, tone: 'success' as const, unit: 'MB',
    now: formatBytes(service.value?.memoryBytes ?? 0, String(locale.value)),
  },
])

watch([() => props.serviceId, running], () => { cpu.value = []; ram.value = [] })
// The store replaces the list with every poll, so each change is one sample.
watch(() => daemonStore.services, () => {
  if (!running.value) return
  cpu.value = [...cpu.value, service.value?.cpuPercent ?? 0].slice(-MAX_SAMPLES)
  ram.value = [...ram.value, (service.value?.memoryBytes ?? 0) / 1024 / 1024].slice(-MAX_SAMPLES)
})
</script>

<style scoped>
.panel {
  padding: var(--wdc-space-4-5);
  background: var(--wdc-surface);
  border: 1px solid var(--wdc-border);
  border-radius: var(--wdc-radius);
}
.panel-head { display: flex; align-items: center; justify-content: space-between; gap: var(--wdc-space-3); margin-bottom: var(--wdc-space-2); }
.panel-title { margin: 0; font-size: 1rem; }
.panel-list { margin: 0; padding: 0; list-style: none; }
.panel-list li { display: flex; flex-wrap: wrap; gap: var(--wdc-space-1) var(--wdc-space-3); padding: var(--wdc-space-2) 0; border-top: 1px solid var(--wdc-border); }
.panel-list code { color: var(--wdc-text-2); overflow-wrap: anywhere; }
.panel-note { margin: 0; color: var(--wdc-text-2); font-size: 0.87rem; }
.metric + .metric { margin-top: var(--wdc-space-4); }
</style>
