<script setup lang="ts">
import { incompleteOutsidePurchase, outsideKinds, outsideReasons } from '../outsidePurchase'
import { computed } from 'vue'
import type { ReleasePackageSummary } from '../types'
import { u9UnitName } from '../u9Units'

const props = defineProps<{ release: ReleasePackageSummary; embedded?: boolean }>()
const purchase = computed(() => props.release.plannedOutsidePurchase)
const revisions = computed(() => new Map(props.release.nonStandardBomSnapshot.map(item => [item.drawingNumber, item.revision])))
</script>

<template>
  <section class="outside-details" :class="{ 'is-embedded': embedded }" aria-label="计划外购买明细">
    <template v-if="purchase?.items.length">
      <strong v-if="embedded">购买清单 · {{ purchase.items.length }} 项</strong>
      <header v-else>
        <strong>计划外购买 · {{ outsideReasons[purchase.reasonCode] || '其他' }} · {{ purchase.items.length }} 项</strong>
        <span>费用归属　{{ purchase.costDepartment || '未填写' }}</span>
      </header>
      <p v-if="incompleteOutsidePurchase(release)" class="pdm-inline-warning" role="alert">仅显示有权查看的物料。请核对各分类 BOM 查看权限后再处理整单。</p>
      <p v-if="!embedded && purchase.detail">{{ purchase.detail }}</p>
      <div class="pdm-table-scroll">
        <table class="pdm-edit-table">
          <thead><tr><th>来源</th><th>分类</th><th>物料编码</th><th>物料名称</th><th>型号</th><th>品牌</th><th>额外数量</th><th>单位</th><th v-if="revisions.size">受控版本</th></tr></thead>
          <tbody>
            <tr v-for="row in purchase.items" :key="row.bomItemId || row.materialId" :data-review-item="row.bomItemId || row.materialId">
              <td>{{ row.bomItemId ? '项目 BOM' : '料品主档' }}</td><td>{{ outsideKinds[row.kind] }}</td>
              <td>{{ row.materialCode }}</td><td>{{ row.materialName }}</td><td>{{ row.model || '—' }}</td>
              <td>{{ row.brand || '—' }}</td><td><strong>{{ row.quantity }}</strong></td><td>{{ u9UnitName(row.unit) }}</td>
              <td v-if="revisions.size">{{ revisions.get(row.materialCode) || '—' }}</td>
            </tr>
          </tbody>
        </table>
      </div>
    </template>
    <p v-else class="pdm-inline-warning" role="alert">计划外购买明细不可用，请刷新或核对查看权限。</p>
  </section>
</template>

<style scoped>
.outside-details { min-width: 0; display: grid; gap: 8px; align-content: start; overflow-wrap: anywhere; }
.outside-details.is-embedded { display: flex; flex-direction: column; flex: 1 1 auto; min-height: 0; }
.outside-details.is-embedded > strong { font-size: var(--pdm-font-size-heading); }
.outside-details header { display: flex; flex-wrap: wrap; align-items: center; gap: 12px; }
.outside-details p { margin: 0; }
.outside-details table { min-width: 680px; width: 100%; }
.outside-details td { white-space: normal; overflow-wrap: anywhere; }
</style>
