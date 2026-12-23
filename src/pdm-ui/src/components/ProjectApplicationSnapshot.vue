<script setup lang="ts">
import CompanyName from './CompanyName.vue'
import PersonName from './PersonName.vue'
import type { ProjectApplicationData } from '../projectApplications'
import ProjectApplicationBudget from './ProjectApplicationBudget.vue'
import ProjectApplicationSettlement from './ProjectApplicationSettlement.vue'
import ProjectApplicationContractFields from './ProjectApplicationContractFields.vue'
defineProps<{ data: ProjectApplicationData; informationOnly?: boolean }>()
</script>

<template>
  <dl class="application-snapshot">
    <dt>客户名称</dt><dd><CompanyName :name="data.input.customerName || '—'" /></dd>
    <dt>项目名称</dt><dd>{{ data.input.projectName || '—' }}</dd>
    <dt>立项方式</dt><dd>{{ data.input.isSpecial ? '特殊立项' : '正常立项' }}</dd>
    <dt>订单日期</dt><dd>{{ data.input.orderDate || '未填写' }}</dd>
    <dt>交货日期</dt><dd>{{ data.input.deliveryDate || '—' }}</dd>
    <dt>销售经理</dt><dd><PersonName :name="data.salesName || '—'" /></dd>
    <dt>售前工程师</dt><dd><PersonName :name="data.presalesPeople.map(x => x.displayName).join('、') || '—'" /></dd>
    <dt>备注</dt><dd>{{ data.input.remarks || '—' }}</dd>
  </dl>
  <ProjectApplicationContractFields :model-value="data.input.contract" readonly />
  <template v-if="!informationOnly">
    <ProjectApplicationSettlement :model-value="data.input.settlementLines" readonly />
    <ProjectApplicationBudget v-if="data.canViewBudget === true" :model-value="data.input.budgetAmounts" title="执行预算" readonly />
  </template>
</template>

<style scoped>
.application-snapshot{display:grid;grid-template-columns:95px 1fr 95px 1fr;border-top:1px solid var(--pdm-border-soft);border-left:1px solid var(--pdm-border-soft);font-size:12px}
dt,dd{margin:0;padding:9px;border-right:1px solid var(--pdm-border-soft);border-bottom:1px solid var(--pdm-border-soft);white-space:pre-wrap;overflow-wrap:anywhere}
dt{background:var(--pdm-table-header);color:var(--pdm-muted)}
@media(max-width:700px){.application-snapshot{grid-template-columns:90px 1fr}}
</style>
