import { computed, inject, ref, watch } from 'vue'
import { ElMessageBox } from 'element-plus'
import { requestJson } from './api'
import { canAccessBomRows, projectCenterAccessKey } from './projectCenterAccess'
import { ElMessage } from './statusMessage'
import { userErrorMessage } from './userErrorMessage'
import type { ReleasePackageSummary } from './types'

type Kind = 'Standard' | 'NonStandard' | 'Electrical'
type Finalization = { id: string; projectId: string; kind: Kind; releasePackageId: string; number: string; finalizedAt: string }

export function canFinalizePackage(item: ReleasePackageSummary, kind: Kind) {
  if (item.state !== '已发布') return false
  const supplement = item.scope.endsWith('Supplement')
  if (supplement && (item.changeReasonSelections?.length
    ? item.changeReasonSelections.some(choice => choice.categoryCode === 'Other')
    : (item.changeReason ?? '').split(/[；;]/).some(value => /^(其他|计划外)(?: \/ |$)/.test(value.trim())))) return false
  const category = kind === 'Standard' ? item.standardBomSnapshot
    : kind === 'NonStandard' ? item.nonStandardBomSnapshot : item.electricalBomSnapshot
  return (item.scope === 'LegacyCombined' || item.scope === kind + 'Supplement'
    || item.scope === (kind === 'NonStandard' ? 'NonStandardWithDrawing' : kind + 'Formal'))
    && Boolean(category?.length || item.confirmedRemovedBomItemIds?.length)
}

export function useBomFinalizations(props: { projectId?: string; token?: string; releasePackages: ReleasePackageSummary[] }) {
  const grants = inject(projectCenterAccessKey, computed<readonly string[]>(() => []))
  const canRead = computed(() => grants.value.includes('release.view') && grants.value.includes('project.tab.release.view'))
  const canFinalize = (kind: Kind) => canRead.value && grants.value.includes('release.finalize')
    && grants.value.includes('project.content.write') && canAccessBomRows(grants.value, kind)
  const current = ref<Finalization[]>([])
  const ready = ref(false)
  const busy = ref(false)
  const failed = ref(false)
  let generation = 0

  async function refreshFinalizations() {
    const sequence = ++generation
    ready.value = failed.value = false
    current.value = []
    const { projectId, token } = props
    if (!canRead.value || !projectId || !token || !props.releasePackages.some(item => item.state === '已发布')) return
    try {
      const entries = await requestJson<Finalization[]>(`/api/projects/${projectId}/bom-finalizations`, {}, token)
      if (generation !== sequence) return
      current.value = entries?.filter(row => row.projectId === projectId) ?? []
      ready.value = true
    } catch {
      if (generation === sequence) failed.value = true
    }
  }
  watch([() => props.projectId, () => props.token, () => props.releasePackages, canRead], refreshFinalizations, { immediate: true })

  function isFinalized(item: ReleasePackageSummary, kind: Kind) {
    return current.value.some(row => row.kind === kind && row.releasePackageId === item.id)
  }

  async function finalize(item: ReleasePackageSummary, kind: Kind, label: string) {
    if (!ready.value || !canFinalize(kind) || busy.value || !canFinalizePackage(item, kind)) return
    const previous = current.value.find(row => row.kind === kind)
    const sequence = generation
    busy.value = true
    try {
      await ElMessageBox.confirm(
        `将「${item.number}」设为${label}定版${previous ? `，替换「${previous.number}」` : ''}？以后复制项目将采用此版，后续发布不会自动替换。本次操作不会重新审批或下单。`,
        '确认定版', { confirmButtonText: '设为定版', cancelButtonText: '取消', type: 'warning' })
      if (generation !== sequence || !canFinalize(kind)) return
      const saved = await requestJson<Finalization>(`/api/projects/${props.projectId}/bom-finalizations`, {
        method: 'POST', body: JSON.stringify({ kind, releasePackageId: item.id, expectedId: previous?.id ?? null }),
      }, props.token)
      if (generation !== sequence) return
      current.value = [...current.value.filter(row => row.kind !== kind), saved]
      ElMessage.success(`${label}已定版，复制项目时采用「${item.number}」。`)
    } catch (error) {
      if (error === 'cancel' || error === 'close' || generation !== sequence) return
      ElMessage.error(userErrorMessage(error instanceof Error ? error.message : '未能设置定版，请刷新发布记录后重试。'))
      await refreshFinalizations()
    } finally { busy.value = false }
  }

  return { canFinalize, ready, busy, failed, isFinalized, finalize, refreshFinalizations }
}
