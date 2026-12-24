<!-- Plugin panel "version-switcher": installed versions of the service; changing them belongs to Binaries. -->
<template>
  <section class="panel">
    <div class="panel-head">
      <h2 class="panel-title">{{ t('panels.versions.title') }}</h2>
      <el-button size="small" @click="router.push({ path: '/binaries', query: { app: serviceId } })">
        {{ t('panels.versions.manage') }}
      </el-button>
    </div>
    <p v-if="error" class="panel-note" role="alert">{{ error }}</p>
    <p v-else-if="loaded && !versions.length" class="panel-note">{{ t('panels.versions.none') }}</p>
    <ul v-else class="panel-list">
      <li v-for="v in versions" :key="v">
        <span class="mono">{{ v }}</span>
        <el-tag v-if="v === service?.version" type="success" size="small">{{ t('versions.active') }}</el-tag>
      </li>
    </ul>
  </section>
</template>

<script setup lang="ts">
import { computed, onActivated, onMounted, ref } from 'vue'
import { useI18n } from 'vue-i18n'
import { useRouter } from 'vue-router'
import { fetchInstalledBinaries } from '../../api/daemon'
import type { InstalledBinary } from '../../api/types'
import { useDaemonStore } from '../../stores/daemon'
import { errorMessage } from '../../utils/errors'

const props = defineProps<{ serviceId: string }>()
const { t } = useI18n()
const router = useRouter()
const daemonStore = useDaemonStore()
const installed = ref<InstalledBinary[]>([])
const loaded = ref(false)
const error = ref('')
const versions = computed(() => installed.value.filter((b) => b.app === props.serviceId).map((b) => b.version))
const service = computed(() => daemonStore.services.find((s) => s.id === props.serviceId))

async function load() {
  try {
    installed.value = await fetchInstalledBinaries()
    error.value = ''
  } catch (e) {
    error.value = errorMessage(e)
  } finally {
    loaded.value = true
  }
}
onMounted(load)
onActivated(() => { if (loaded.value) void load() })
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
</style>
