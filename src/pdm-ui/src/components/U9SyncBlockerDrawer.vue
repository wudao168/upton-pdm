<script setup lang="ts">
import type { U9SyncBlocker } from '../api'

const props = withDefaults(defineProps<{
  modelValue: boolean
  blockers: U9SyncBlocker[]
  title?: string
  /** true=需要用户决定（取消/仍然发布）；false=只读提醒（关闭）。 */
  decision?: boolean
}>(), { title: '', decision: false })

const emit = defineEmits<{
  'update:modelValue': [value: boolean]
  decide: [confirmed: boolean]
}>()

function close() { emit('update:modelValue', false) }
function decide(confirmed: boolean) {
  emit('decide', confirmed)
  close()
}
</script>

<template>
  <el-drawer
    class="pdm-u9-blocker-drawer"
    direction="rtl"
    size="620px"
    :model-value="props.modelValue"
    :title="props.decision ? '发布前核对 · U9C 同步' : props.title || 'U9C 同步待核对'"
    @update:model-value="emit('update:modelValue', $event)"
  >
    <div v-if="props.modelValue" class="pdm-u9-blocker">
      <p class="pdm-u9-blocker__lead">
        {{ props.decision ? '本次发布包有以下问题，可继续提交内部审批。涉及的生产下发需等待 U9C 回查通过。' : '当前发布版本有以下同步问题，请核对原因并处理。' }}
      </p>
      <table class="pdm-u9-blocker__table">
        <thead>
          <tr><th>序号</th><th>分类</th><th>料号</th><th>名称</th><th>原因</th></tr>
        </thead>
        <tbody>
          <tr v-for="(item, index) in props.blockers" :key="`${item.category}-${item.sequence}-${item.materialCode}-${index}`">
            <td>{{ item.sequence || '—' }}</td>
            <td>{{ item.category }}</td>
            <td :class="{ 'is-muted': !item.materialCode }">{{ item.materialCode || '—' }}</td>
            <td>{{ item.name }}</td>
            <td>{{ item.reason }}</td>
          </tr>
        </tbody>
      </table>
      <p class="pdm-u9-blocker__path">
        请检查料品审批、正式料号与单位。若上次写入结果未确认，请点击多级总览中「U9C BOM」表头旁的同步记录图标。
      </p>
    </div>
    <template #footer>
      <div class="pdm-u9-blocker__actions">
        <template v-if="props.decision">
          <button type="button" class="pdm-secondary-action" @click="decide(false)">取消</button>
          <button type="button" class="pdm-primary-action" @click="decide(true)">继续送审</button>
        </template>
        <button v-else type="button" class="pdm-primary-action" @click="close">知道了</button>
      </div>
    </template>
  </el-drawer>
</template>

<style scoped>
.pdm-u9-blocker{display:flex;min-height:0;flex-direction:column;gap:12px}
.pdm-u9-blocker__lead{margin:0;color:var(--pdm-text-soft);line-height:1.6}
.pdm-u9-blocker__table{width:100%;border-collapse:collapse;table-layout:fixed}
.pdm-u9-blocker__table th,.pdm-u9-blocker__table td{padding:7px 8px;border-bottom:1px solid var(--pdm-border-soft);text-align:center;vertical-align:middle;line-height:1.5;overflow-wrap:anywhere}
.pdm-u9-blocker__table td:nth-child(4){text-align:left}
.pdm-u9-blocker__table th{background:var(--pdm-surface-muted);color:var(--pdm-muted);font-weight:600}
.pdm-u9-blocker__table th:nth-child(1){width:56px}
.pdm-u9-blocker__table th:nth-child(2){width:72px}
.pdm-u9-blocker__table th:nth-child(3){width:120px}
.pdm-u9-blocker__table th:nth-child(4){width:150px}
.pdm-u9-blocker__table td.is-muted{color:var(--pdm-muted)}
.pdm-u9-blocker__empty{padding:24px;text-align:center;color:var(--pdm-muted)}
.pdm-u9-blocker__path{margin:0;padding:9px 10px;border-radius:5px;background:var(--pdm-blue-soft);color:var(--pdm-text-soft);line-height:1.6}
.pdm-u9-blocker__actions{display:flex;justify-content:flex-end;gap:8px}
</style>
