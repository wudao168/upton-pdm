<script setup lang="ts">
import { computed } from 'vue'
import { frozenBomChanges, previousReleaseBaseline } from '../frozenBomChanges'
import type { BomItem, ReleasePackageSummary } from '../types'
const props=defineProps<{release:ReleasePackageSummary; history:ReleasePackageSummary[]; items:BomItem[]; baseline?:BomItem[]; previousMultiplier?:number}>()
const exceptions=computed(()=>{
  const lines=new Set<string>()
  for(const row of props.items) {
    for(const config of [...(row.relationAllocations??[]),...(row.engineeringKitRelationAllocations??[])]) {
      for(const group of config.groups) if(group.confirmNoAccessory)
        lines.add(`${row.engineeringKitCode || row.drawingNumber || row.name} · ${config.name} · ${group.groupName}（${config.quantity}） · ${group.noAccessoryReason || '历史记录未提供原因'}`)
    }
  }
  return [...lines]
})
const changes=computed(()=>{
  const release=props.release
  if(!release.scope.endsWith('Supplement')) return []
  const kind=release.scope.startsWith('Electrical')?'Electrical':release.scope.startsWith('NonStandard')?'NonStandard':'Standard'
  const previous=previousReleaseBaseline(kind,release,props.history)
  const items=props.baseline??(kind==='Electrical'?previous?.electricalBomSnapshot:kind==='Standard'?previous?.standardBomSnapshot:previous?.nonStandardBomSnapshot)
  if(!items?.length) return null
  return frozenBomChanges(release,props.items,items,props.previousMultiplier??previous?.wholeSetMultiplier??1, previous?.setSelection?.demandQuantities)
})
</script>
<template>
  <section v-if="exceptions.length" class="pdm-inline-info" aria-label="无需配套明细">
    <strong>无需配套（{{ exceptions.length }}）</strong><div v-for="line in exceptions" :key="line">{{ line }}</div>
  </section>
  <p v-if="!changes" role="alert">缺少上一版明细，无法核实变更差异。</p>
  <details v-else-if="changes.length" open class="approval-change-list">
    <summary>本次增补差异（{{ changes.length }} 项，含删除 {{ changes.filter(row=>row.change==='删除').length }} 项）</summary>
    <div v-for="(row,i) in changes" :key="i">
      {{ row.change }} · {{ row.item.drawingNumber }} {{ row.item.name }} · {{ row.previousItem?.quantity ?? 0 }} → {{ row.change === '删除' ? 0 : row.item.quantity }}
      <small>{{ row.details.join('，') }}</small>
    </div>
  </details>
</template>
<style scoped>
.approval-change-list{max-height:155px;overflow:auto;overflow-wrap:anywhere}.approval-change-list summary{cursor:pointer;font-weight:600}.approval-change-list small{margin-left:8px;color:var(--pdm-muted)}
</style>
