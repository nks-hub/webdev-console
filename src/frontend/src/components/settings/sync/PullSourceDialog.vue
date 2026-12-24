<template>
  <el-dialog v-model="open" :title="$t('settings.sync.pullFromCloud')" width="520px" append-to-body>
    <p class="pull-lead">{{ $t('settings.sync.pullConfirm') }}</p>
    <el-form label-position="top" @submit.prevent>
      <el-form-item :label="$t('settings.sync.pullSource')">
        <el-select v-model="source">
          <el-option v-for="d in devices" :key="d.device_id" :value="d.device_id" :label="label(d)" />
        </el-select>
      </el-form-item>
    </el-form>
    <template #footer>
      <el-button @click="open = false">{{ $t('common.cancel') }}</el-button>
      <el-button type="primary" :disabled="!source" @click="confirm">{{ $t('settings.sync.pullFromCloud') }}</el-button>
    </template>
  </el-dialog>
</template>

<script setup lang="ts">
import { ref, watch } from 'vue'
import { useI18n } from 'vue-i18n'
import type { DeviceInfo } from '../../../api/daemon'

/** Asks which device's cloud copy to download. After a clean install that is the old device, not this one. */
const props = defineProps<{ devices: DeviceInfo[] }>()
const open = defineModel<boolean>({ required: true })
const emit = defineEmits<{ confirm: [deviceId: string] }>()

const { t, locale } = useI18n()
const source = ref('')

watch(open, (isOpen) => {
  if (!isOpen) return
  const newest = [...props.devices].sort((a, b) => (b.updated_at ?? '').localeCompare(a.updated_at ?? ''))
  const current = newest.find(d => d.is_current)
  // This computer's own copy, unless it is empty and another device has sites to offer.
  const preferred = current?.site_count ? current : newest.find(d => d.site_count) ?? current ?? newest[0]
  source.value = preferred?.device_id ?? ''
}, { immediate: true })

function label(d: DeviceInfo): string {
  const parts = [d.name || d.device_id.slice(0, 12)]
  if (d.is_current) parts[0] += ` (${t('settings.sync.thisDevice')})`
  if (d.site_count !== null) parts.push(t('settings.sync.siteCount', { n: d.site_count }, d.site_count))
  if (d.updated_at) parts.push(new Date(d.updated_at).toLocaleString(locale.value))
  return parts.join(' · ')
}

function confirm() {
  open.value = false
  emit('confirm', source.value)
}
</script>

<style scoped>
.pull-lead {
  margin: 0 0 var(--wdc-space-4);
  color: var(--wdc-text-2);
  line-height: 1.5;
}
</style>
