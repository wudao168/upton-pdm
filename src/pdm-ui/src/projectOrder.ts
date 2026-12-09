const projectCodes = new Intl.Collator('zh-CN', { numeric: true, sensitivity: 'base' })

type ProjectCode = { code: string }
type ProjectChild = ProjectCode & { childSequence?: number | null }

export const compareProjectCodesAscending = (left: string, right: string) => projectCodes.compare(left, right)
export const compareProjectCodesDescending = (left: string, right: string) => compareProjectCodesAscending(right, left)
export const compareProjectsDescending = (left: ProjectCode, right: ProjectCode) => compareProjectCodesDescending(left.code, right.code)
export const compareProjectChildren = (left: ProjectChild, right: ProjectChild) =>
  (left.childSequence ?? 0) - (right.childSequence ?? 0) || compareProjectCodesAscending(left.code, right.code)

export function orderProjectList<T extends ProjectChild & { id: string; parentProjectId?: string | null; rootProjectId?: string | null }>(projects: T[]) {
  const byId = new Map(projects.map(project => [project.id, project]))
  return projects.map(project => ({
    project,
    root: byId.get(project.rootProjectId || project.parentProjectId || project.id) ?? project,
  })).sort((left, right) => compareProjectsDescending(left.root, right.root)
    || left.root.id.localeCompare(right.root.id)
    || Number(left.project !== left.root) - Number(right.project !== right.root)
    || compareProjectChildren(left.project, right.project))
    .map(({ project }) => project)
}
