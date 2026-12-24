<script setup lang="ts">
import { computed, onBeforeUnmount, ref, watch } from 'vue'
import { downloadMaterialAttachment, listMaterialAttachments, materialAttachmentObjectUrl } from '../api'
import { fileVersion } from '../bomFiles'
import { ElMessage } from '../statusMessage'
import type { MaterialAttachment } from '../types'
import { userErrorMessage } from '../userErrorMessage'

const props = defineProps<{
  modelValue: boolean
  materialId: string
  token: string
  initialId?: string
  attachments?: MaterialAttachment[]
}>()
const emit = defineEmits<{ 'update:modelValue': [value: boolean] }>()
const files = ref<MaterialAttachment[]>([])
const images = computed(() => files.value.filter(file => file.kind === 'CoverImage'))
const downloadKinds = [
  { kind: 'Drawing2D', label: '下载 2D' },
  { kind: 'Model3D', label: '下载 3D' },
  { kind: 'Document', label: '下载资料' },
] as const
const downloadGroups = computed(() => downloadKinds.map(group => ({
  ...group,
  files: files.value.filter(file => file.kind === group.kind)
    .sort((left, right) => Number(!!right.isEnabled) - Number(!!left.isEnabled)),
})))
const downloading = ref(false)
const index = ref(0)
const url = ref('')
const originalOpen = ref(false)
const loading = ref(false)
const errorMessage = ref('')
const current = computed(() => images.value[index.value])
let request = 0

function releaseImage() {
  originalOpen.value = false
  if (url.value.startsWith('blob:')) URL.revokeObjectURL(url.value)
  url.value = ''
}

async function loadImage() {
  const id = ++request
  releaseImage()
  errorMessage.value = ''
  loading.value = true
  try {
    if (!current.value) return
    const next = await materialAttachmentObjectUrl(props.materialId, current.value.id, props.token)
    if (id !== request) { URL.revokeObjectURL(next); return }
    url.value = next
  } catch (error) {
    if (id === request) errorMessage.value = userErrorMessage(error instanceof Error ? error.message : '图片加载失败，请重试。')
  } finally { if (id === request) loading.value = false }
}

async function openImages() {
  const id = ++request
  releaseImage()
  files.value = []
  errorMessage.value = ''
  loading.value = true
  try {
    const items = props.attachments ?? await listMaterialAttachments(props.materialId, props.token)
    if (id !== request) return
    files.value = items.filter(item => item.materialId === props.materialId)
    index.value = Math.max(0, images.value.findIndex(item => item.id === props.initialId))
    await loadImage()
  } catch (error) {
    if (id === request) errorMessage.value = userErrorMessage(error instanceof Error ? error.message : '图片列表加载失败，请重试。')
  } finally { if (id === request) loading.value = false }
}

async function download(attachmentId?: string) {
  const file = files.value.find(item => item.id === attachmentId && item.kind !== 'CoverImage')
  if (!file || downloading.value) return
  const { materialId, token } = props
  downloading.value = true
  try {
    await downloadMaterialAttachment(materialId, file, token)
  } catch (error) {
    if (props.modelValue && props.materialId === materialId && props.token === token)
      ElMessage.error(userErrorMessage(error instanceof Error ? error.message : '附件下载失败，请重试。'))
  } finally { downloading.value = false }
}

function move(offset: number) {
  index.value += offset
  void loadImage()
}

watch([() => props.modelValue, () => props.materialId, () => props.initialId, () => props.token], ([visible]) => {
  if (visible && props.materialId) void openImages()
  else { ++request; releaseImage(); files.value = []; loading.value = false }
}, { immediate: true })
onBeforeUnmount(() => { ++request; releaseImage() })
</script>

<template>
  <el-dialog :model-value="modelValue" class="material-image-dialog" modal-class="material-image-overlay" title="料品图片" width="532px" align-center append-to-body @update:model-value="emit('update:modelValue', $event)">
    <template #header="{ titleId, titleClass }">
      <div class="material-image-header">
        <span :id="titleId" :class="titleClass">料品图片</span>
        <div class="material-image-downloads" role="group" aria-label="料品附件下载">
          <template v-for="group in downloadGroups" :key="group.kind">
            <el-dropdown v-if="group.files.length > 1" trigger="click" placement="bottom-end" :disabled="downloading"
              popper-class="material-image-files-menu" @command="download(String($event))">
              <button type="button" class="pdm-secondary-action" :disabled="downloading">{{ group.label }}</button>
              <template #dropdown>
                <el-dropdown-menu>
                  <el-dropdown-item v-for="file in group.files" :key="file.id" :command="file.id">
                    <span :title="file.originalFileName">{{ file.originalFileName }}</span>
                    <small v-if="file.versionNumber">{{ fileVersion(file.versionNumber) }}{{ file.isEnabled ? ' · 已启用' : '' }}</small>
                  </el-dropdown-item>
                </el-dropdown-menu>
              </template>
            </el-dropdown>
            <button v-else type="button" class="pdm-secondary-action" :disabled="downloading || !group.files.length"
              @click="download(group.files[0]?.id)">{{ group.label }}</button>
          </template>
        </div>
      </div>
    </template>
    <div v-loading="loading" class="material-image-stage">
      <img v-if="url" :src="url" :alt="current?.originalFileName" title="点击查看原图，可缩放和旋转" role="button" tabindex="0" @click="originalOpen = true" @keydown.enter.prevent="originalOpen = true" @keydown.space.prevent="originalOpen = true" @error="errorMessage = '图片无法显示，请重新加载或检查图片文件。'" />
      <div v-if="errorMessage" role="alert" class="material-image-error"><span>{{ errorMessage }}</span><el-button @click="images.length ? loadImage() : openImages()">重新加载</el-button></div>
      <span v-else-if="!loading && !images.length">暂无图片</span>
    </div>
    <div class="material-image-navigation">
      <el-button :disabled="loading || index <= 0" @click="move(-1)">上一张</el-button>
      <span :title="current?.originalFileName">{{ images.length ? `${index + 1} / ${images.length} · ${current?.originalFileName}` : '0 / 0' }}</span>
      <el-button :disabled="loading || index >= images.length - 1" @click="move(1)">下一张</el-button>
    </div>
  </el-dialog>
  <el-image-viewer v-if="originalOpen && url" :url-list="[url]" teleported @close="originalOpen = false" />
</template>

<style scoped>
:global(.material-image-overlay .el-overlay-dialog){align-items:center;justify-content:center;padding:12px}
@layer pdm-button-sizing {
  :global(:root body .material-image-overlay .el-overlay-dialog > .el-dialog.material-image-dialog) { height: auto !important; align-self: center; }
}
:global(.material-image-overlay .el-overlay-dialog > .material-image-dialog) { padding: 0; }
:global(.material-image-dialog .el-dialog__body){display:flex;flex-direction:column;flex:0 1 auto;min-height:0}
.material-image-header{display:flex;flex:1;min-width:0;align-items:center;justify-content:space-between;flex-wrap:wrap;gap:8px}
.material-image-downloads{display:flex;flex-wrap:wrap;gap:var(--pdm-control-gap,5px)}
:global(.material-image-files-menu .el-dropdown-menu){max-width:min(420px, calc(100vw - 32px));max-height:40dvh;overflow:auto}
:global(.material-image-files-menu .el-dropdown-menu__item > span){overflow:hidden;text-overflow:ellipsis;white-space:nowrap}
:global(.material-image-files-menu .el-dropdown-menu__item > small){margin-inline-start:8px;white-space:nowrap}
.material-image-stage{position:relative;display:flex;width:100%;min-height:0;aspect-ratio:1;max-height:calc(100dvh - 168px);align-items:center;justify-content:center;overflow:hidden;background:var(--pdm-surface-muted);color:var(--pdm-muted)}
.material-image-stage>img{position:absolute;inset:0;width:100%;height:100%;object-fit:contain;cursor:zoom-in}
.material-image-error{position:absolute;inset:0;display:flex;align-items:center;justify-content:center;flex-direction:column;gap:12px;padding:20px;background:var(--pdm-surface);text-align:center}
.material-image-navigation{display:flex;flex:none;align-items:center;gap:8px;margin-top:10px}
.material-image-navigation>span{min-width:0;flex:1;overflow:hidden;text-overflow:ellipsis;white-space:nowrap;text-align:center}
</style>
