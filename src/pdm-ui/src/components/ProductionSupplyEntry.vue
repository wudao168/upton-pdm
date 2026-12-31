<script setup lang="ts">
import type { SupplyEntry } from '../productionSupply'
import { useUserDisplayName } from '../userDisplay'

defineProps<{ entry: SupplyEntry; label?: string; round?: string }>()
const displayName = useUserDisplayName()
</script>

<template>
  <article class="supply-line">
    <strong>{{ round ? round + ' · ' : '' }}{{ label }}</strong>　{{ displayName(entry.actor) }} · {{ new Date(entry.at).toLocaleString('zh-CN') }}
    <div>{{ entry.channel || entry.party }} {{ entry.after ? (entry.before ? entry.before + ' → ' : '') + entry.after : '' }} {{ entry.text }}</div>
    <div v-if="entry.next">{{ entry.kind === 'Issue' ? '预计恢复' : '下次跟进' }} {{ entry.next }}</div>
  </article>
</template>
