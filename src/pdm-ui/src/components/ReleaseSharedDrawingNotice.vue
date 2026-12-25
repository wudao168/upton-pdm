<script setup lang="ts">
import { isMaterialCopy } from '../materialCopy'
import type { selectedDrawingUpgrades } from '../sharedDrawingUpgrade'

defineProps<{ selection: ReturnType<typeof selectedDrawingUpgrades>; draft?: boolean }>()
</script>

<template>
  <section v-if="selection.active.length" class="shared-drawing" aria-label="共用图纸升版">
    <strong>共用图纸升版</strong>
    <span>原件与关联物料一并发布，各自保留料号和工艺，分别生成生产 PDF。</span>
    <p v-if="selection.incomplete" class="pdm-inline-error" role="alert">
      共用图纸的物料未选全，无法提交。{{ draft ? '请先编辑草稿，' : '请' }}勾选原件和所有需升版的复制件。需保留旧尺寸的物料请先分离，使用独立新图号。
    </p>
    <ul>
      <template v-for="group in selection.active" :key="group.key">
        <li v-for="(change, index) in group.changes" :key="index">
          <b>{{ isMaterialCopy(change.item) ? '复制件' : '原件' }} {{ change.item.drawingNumber || '待分配料号' }}</b>
          <span>{{ change.drawing }}{{ change.item.sourceConfiguration ? ' · ' + change.item.sourceConfiguration : '' }}　原版 {{ change.before }} → 新版 {{ change.after }}</span>
          <span>材质 {{ change.item.material || '—' }}</span>
          <span>表面处理 {{ change.item.surfaceTreatment || '—' }}</span>
          <span>热处理 {{ change.item.heatTreatment || '—' }}</span>
        </li>
      </template>
    </ul>
  </section>
</template>

<style scoped>
.shared-drawing { min-width:0; font-size:var(--pdm-font-size-body); overflow-wrap:anywhere; }
.shared-drawing strong { margin-inline-end:8px; font-size:var(--pdm-font-size-heading); }
.shared-drawing ul { margin:4px 0 0; padding:0; max-height:min(16vh, 128px); overflow:auto; list-style:none; }
.shared-drawing li { display:flex; flex-wrap:wrap; gap:2px 12px; padding:4px 0; border-top:1px solid var(--pdm-container-border,var(--pdm-border)); }
.shared-drawing p { margin:4px 0; }
</style>
