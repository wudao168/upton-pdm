<script setup lang="ts">
const date = defineModel<string>({ required: true })
defineProps<{ disabled: boolean }>()
defineEmits<{ change: [] }>()
</script>

<template>
  <label class="date-chip">
    日期 / Date
    <el-date-picker
      v-model="date"
      type="date"
      aria-label="测试日期"
      value-format="YYYY-MM-DD"
      format="YYYY-MM-DD"
      :clearable="false"
      :disabled="disabled"
      @change="$emit('change')"
    />
  </label>
</template>

<style scoped>
.date-chip :deep(.el-date-editor) { width: 136px; }
</style>
