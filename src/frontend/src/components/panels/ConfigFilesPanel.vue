<!-- Plugin panel "config-editor": the service's config files, edited on the service's config page. -->
<template>
  <section class="panel">
    <div class="panel-head">
      <h2 class="panel-title">{{ t('panels.config.title') }}</h2>
      <el-button v-if="files.length" size="small" @click="router.push(`/service/${encodeURIComponent(serviceId)}/config`)">
        {{ t('panels.config.edit') }}
      </el-button>
    </div>
    <p v-if="error" class="panel-note" role="alert">{{ t('serviceConfig.loadFailed', { err: error }) }}</p>
    <p v-else-if="loaded && !files.length" class="panel-note">{{ t('panels.config.none') }}</p>
    <ul v-else class="panel-list">
      <li v-for="file in files" :key="file.path"><span>{{ file.name }}</span><code class="mono">{{ file.path }}</code></li>
    </ul>
  </section>
</template>

<script setup lang="ts">
import { onActivated, ref, watch } from 'vue'
import { useI18n } from 'vue-i18n'
import { useRouter } from 'vue-router'
import { fetchServiceConfig, type ConfigFile } from '../../api/daemon'
import { cleanError } from '../../utils/services'

const props = defineProps<{ serviceId: string }>()
const { t } = useI18n()
const router = useRouter()
const files = ref<ConfigFile[]>([])
const loaded = ref(false)
const error = ref('')

async function load(id: string) {
  try {
    const data = await fetchServiceConfig(id)
    if (id !== props.serviceId) return
    files.value = data.files
    error.value = ''
  } catch (e) {
    if (id === props.serviceId) error.value = cleanError(e)
  } finally {
    loaded.value = true
  }
}
watch(() => props.serviceId, (id) => { files.value = []; loaded.value = false; void load(id) }, { immediate: true })
onActivated(() => { if (loaded.value) void load(props.serviceId) })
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
