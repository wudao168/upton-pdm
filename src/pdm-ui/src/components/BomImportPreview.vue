<script setup lang="ts">
import { computed, ref, shallowRef, watch } from 'vue'
import { previewBomImport, type BomImportReview, type BomImportConfirmation } from '../api'
import type { BomKind } from '../types'
const props = defineProps<{ file:File; kind:BomKind; token:string; projectId:string; allowReplace:boolean; blocked:boolean }>()
const emit = defineEmits<{ close:[]; confirm:[value:BomImportConfirmation] }>()
const replace=ref(false), acknowledged=ref(false), loading=ref(false), error=ref(''), filter=ref('')
const review=shallowRef<BomImportReview>()
const labels=['新增','修改','删除','保留','冲突']
const counts=computed(()=>Object.fromEntries(labels.map(label=>[label,review.value?.rows.filter(r=>r.action===label).length ?? 0])))
const visible=computed(()=>review.value?.rows.filter(r=>!filter.value || filter.value===r.action))
const allowed=computed(()=>review.value && !loading.value && !props.blocked && !review.value.hasConflicts &&
  (counts.value['新增'] || counts.value['修改'] || counts.value['删除']) &&
  (!replace.value || props.allowReplace && acknowledged.value))
let sequence=0
async function load() {
  const id=++sequence
  filter.value=''; loading.value=true; acknowledged.value=false; review.value=undefined; error.value=''
  try {
    const result=await previewBomImport(props.projectId,props.kind,props.file,props.token,replace.value)
    if (sequence===id) { review.value=result; if (result.hasConflicts) filter.value='冲突' }
  } catch (cause) {
    if (sequence===id) error.value=cause instanceof Error && /[\u4e00-\u9fff]/.test(cause.message) ? cause.message : '无法读取文件，请检查模板和网络后重试。'
  } finally { if(sequence===id) loading.value=false }
}
watch(replace,load,{immediate:true,flush:'sync'})
</script>
<template>
  <el-dialog :model-value="true" width="min(940px, 94vw)" title="BOM 导入预览" append-to-body @close="emit('close')">
    <div class="pdm-toolbar">
      <strong>{{ file.name }}</strong>
      <label><input type="checkbox" v-model="replace" :disabled="!allowReplace"> 整表替换</label>
      <span>{{ replace ? '文件缺少的人工行将移入回收站' : '合并导入，保留文件中未列出的物料' }}</span>
    </div>
    <p v-if="loading" role="status">正在核对当前 BOM…</p>
    <p v-else-if="error" role="alert">{{ error }} <button class="pdm-secondary-action" @click="load">重新预览</button></p>
    <template v-else-if="review">
      <nav class="pdm-tabs"><button v-for="label in ['', ...labels]" :key="label" type="button" :class="{'is-active': filter===label}" :aria-pressed="filter===label" @click="filter=label">{{ label || '全部' }} {{ label ? counts[label] : review.rows.length }}</button></nav>
      <div class="pdm-table-scroll" style="max-height:48vh">
        <table><thead><tr><th>处理</th><th>序号</th><th>物料编码</th><th>物料名称</th><th>原量</th><th>目标量</th><th>变更明细</th></tr></thead>
          <tbody><tr v-for="(row,index) in visible" :key="index"><td>{{ row.action }}</td><td>{{ row.sequence }}</td><td>{{ row.code }}</td><td>{{ row.name }}</td><td>{{ row.before ?? '—' }}</td><td>{{ row.after ?? '—' }}</td><td class="detail">{{ row.detail }}</td></tr></tbody>
        </table>
      </div>
      <p v-if="review.hasConflicts" role="alert">请处理冲突后重新导入，本次未写入任何数据。</p>
      <label v-else-if="replace"><input v-model="acknowledged" type="checkbox"> 我已核对整表替换范围，确认移入回收站 {{ counts['删除'] }} 行</label>
    </template>
    <template #footer>
      <button class="pdm-secondary-action" @click="emit('close')">取消</button>
      <button class="pdm-primary-action" :disabled="!allowed" @click="allowed && review && emit('confirm',{ version:review.version,replace })">确认导入</button>
    </template>
  </el-dialog>
</template>
<style scoped>
table{width:100%}.detail{max-width:320px;white-space:normal;overflow-wrap:anywhere}
</style>
