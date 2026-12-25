import { computed, onMounted, ref, shallowRef, watch, type ComputedRef } from 'vue'
import { requestJson } from '../api'
import type { ConfigurationRow } from '../bomConfigurationGroups'
import type { ProjectSummary, ReleasePackageSummary } from '../types'

type Lock = {
  itemIds: string[]
  kind: 'Standard' | 'NonStandard' | 'Electrical'
  number?: string
  scope?: string
  state?: string
  nodeName?: string
  approverNames?: string[]
  locksAll?: boolean
}
type Row = ConfigurationRow & { _sourceItemIds?: string[] }
const releaseType: Record<string, string> = {
  LegacyCombined: '合并发布',
  StandardLongLead: '标准件长交期', StandardFormal: '标准件正式发布', StandardSupplement: '标准件增补',
  ElectricalLongLead: '电气件长交期', ElectricalFormal: '电气件正式发布', ElectricalSupplement: '电气件增补',
  NonStandardLongLead: '非标件长交期', NonStandardWithDrawing: '非标件及图纸发布', NonStandardSupplement: '非标件增补',
}

export function releaseLockHint(lock?: Lock) {
  if (!lock) return ''
  const reason = '该物料或其部分来源正在审批或发布，暂不可修改。'
  if (!lock.number) return reason
  const node = lock.nodeName || (lock.state === 'Publishing' ? '发布中' : lock.state === 'ProcessReview' ? '工艺审核' : '审批中')
  return [
    reason, '发布单号 ' + lock.number, '发布类型 ' + (releaseType[lock.scope ?? ''] || 'BOM发布'),
    '当前节点 ' + node, '审批人员 ' + (lock.approverNames?.join('、') || '—'),
  ].join('\n')
}

export function useBomReleaseLocks(
  props: { projectId?: string; token?: string; project?: ProjectSummary; releasePackages?: ReleasePackageSummary[] },
  visible: ComputedRef<boolean>,
) {
  const locks = shallowRef<Lock[]>([])
  const unavailable = ref(false)
  const mounted = ref(false)
  onMounted(() => { mounted.value = true })
  const enabled = computed(() => mounted.value && visible.value)
  let request = 0
  async function refresh() {
    const current = ++request
    const { projectId, token } = props
    if (!enabled.value || !projectId || !token) return
    try {
      const data = await requestJson<Lock[]>(`/api/projects/${projectId}/bom-release-locks`, {}, token)
      if (request !== current) return
      if (!Array.isArray(data) || data.some(lock => !Array.isArray(lock.itemIds))) {
        unavailable.value = true
        return
      }
      locks.value = data.filter(lock => !lock.state || ['ProcessReview', 'Approval', 'Publishing'].includes(lock.state))
      unavailable.value = false
    } catch {
      if (request === current) unavailable.value = true
    }
  }
  watch([enabled, () => props.projectId, () => props.token, () => props.project?.effectiveProjectPermissions?.join('|')],
    ([active, projectId, token], _, onCleanup) => {
      locks.value = []
      unavailable.value = false
      if (!active || !projectId || !token) return
      void refresh()
      const listen = () => { if (!document.hidden) void refresh() }
      const timer = window.setInterval(listen, 45000)
      window.addEventListener('pdm-refresh-current-bom', listen)
      document.addEventListener('visibilitychange', listen)
      onCleanup(() => {
        request++
        window.clearInterval(timer)
        window.removeEventListener('pdm-refresh-current-bom', listen)
        document.removeEventListener('visibilitychange', listen)
      })
    }, { immediate: true })
  watch(() => props.releasePackages, refresh)

  // 一次索引所有在审来源。相同料号在另一个实例上仍允许单独维护。
  const index = computed(() => {
    const byId = new Map<string, Lock>()
    const all = new Map<string, Lock>()
    for (const lock of locks.value) {
      if (lock.locksAll) all.set(lock.kind, lock)
      for (const id of lock.itemIds) byId.set(id, lock)
    }
    return { byId, all }
  })
  function lookup(row: Row) {
    if (!locks.value.length) return
    const { byId, all } = index.value
    const direct = row.id && (all.get(row.kind ?? '') ?? byId.get(row.id) ?? byId.get(row.releaseTrackingId ?? ''))
    if (direct) return direct
    for (const id of row.summaryItemIds ?? row._sourceItemIds ?? []) {
      if (byId.has(id)) return byId.get(id)
    }
    for (const member of row._quantityMembers ?? []) {
      if (byId.has(member.mainBomItemId)) return byId.get(member.mainBomItemId)
    }
  }
  return {
    lookup, unavailable, refresh,
    lockedId: (id: string) => index.value.byId.has(id),
    hasKind: (kind: string) => locks.value.some(lock => lock.kind === kind),
  }
}
