export interface WorkshopHall {
  id: string
  name: string
  x: number
  y: number
  width: number
  height: number
}

export type FacilityAppearance = 'solid' | 'hatch' | 'ring' | 'bar' | 'frame' | 'line' | 'dashed' | 'double' | 'gate' | 'pier' | 'circle' | 'square'

export interface WorkshopFacilityType {
  id: string
  name: string
  color: string
  kind: 'cell' | 'line' | 'point'
  appearance?: FacilityAppearance | null
}

// 注释以所属车间左上角为原点，按网格坐标定位，不计入设施或占用。
export interface WorkshopAnnotation {
  hallId: string
  x: number
  y: number
  text: string
}
export const annotationTool = ':annotation'
export const annotationMaxLength = 64

export interface WorkshopPlan {
  cellWidth: number
  cellHeight: number
  halls: WorkshopHall[]
  facilities: Record<string, string>
  custom: WorkshopFacilityType[]
  overrides?: WorkshopFacilityType[] | null
  annotations?: WorkshopAnnotation[] | null
}

export type WorkshopMode = 'view' | 'assign' | 'arrange' | 'facility' | 'sizes'
export type WorkshopAction = 'add' | 'subtract' | 'erase' | 'paint' | 'move'
export type WorkshopPickKind = 'click' | 'box' | 'stroke' | 'context'
export interface WorkshopOccupant {
  projectId?: string
  color: string
  label: string
}

export function workshopKey(hallId: string, x: number, y: number) {
  return [hallId, x, y].join('.')
}

export function workshopCellKind(plan: WorkshopPlan, key: string): string | undefined {
  return !key.includes(':') ? plan.facilities[key] : undefined
}

export interface WorkshopProject {
  id: string
  code: string
  name: string
  canAssign: boolean
  managerName: string
  mechanicalAssemblyName?: string | null
  electricalAssemblyName?: string | null
  isSubproject?: boolean
  rootProjectId?: string | null
  customerName?: string | null
  executionUnitName?: string | null
  deliveryDate?: string | null
}

export interface WorkshopAllocation {
  id: string
  projectId: string | null
  cells: string[]
  color: string
  startDate: string
  expectedReleaseDate: string | null
  remark: string
}

export interface WorkshopEvent {
  version: number
  action: string
  projectId?: string | null
  projectName?: string | null
  cellCount: number
  at: string
  actorName: string
  cells: string[]
  previousCells: string[]
}

export interface WorkshopBoard {
  version: number
  plan: WorkshopPlan
  projects: WorkshopProject[]
  allocations: WorkshopAllocation[]
  reservedCells?: string[]
  history: WorkshopEvent[]
  canManage: boolean
  canAssign: boolean
  canUndo: boolean
  today: string
}
