<!-- Plugin panel "service-status-card": the plugin names a service, the card needs its live data. -->
<template>
  <ServiceCard v-if="service" :service="service" />
</template>

<script setup lang="ts">
import { computed } from 'vue'
import { useDaemonStore } from '../../stores/daemon'
import ServiceCard from '../shared/ServiceCard.vue'

const props = defineProps<{ serviceId: string }>()
const daemonStore = useDaemonStore()
const service = computed(() => daemonStore.services.find((s) => s.id === props.serviceId))
</script>
