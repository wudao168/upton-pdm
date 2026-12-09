namespace Upton.Pdm.Domain;

public static class ProjectListOrder
{
    public static IReadOnlyList<Project> Sort(IReadOnlyList<Project> projects)
    {
        if (projects.Count < 2) return projects;
        var ids = projects.Select(project => project.Id).ToHashSet();
        var byParent = projects.ToLookup(project => project.ParentProjectId is Guid parentId && ids.Contains(parentId)
            ? project.ParentProjectId : null);
        var ordered = new List<Project>(projects.Count);
        foreach (var project in byParent[null].OrderBy(project => project.Code, ProjectCodeOrder.Descending))
            AddFamily(project);

        // Keep any legacy rows with cyclic parent links visible.
        if (ordered.Count < projects.Count)
        {
            var included = ordered.Select(project => project.Id).ToHashSet();
            ordered.AddRange(projects.Where(project => !included.Contains(project.Id))
                .OrderBy(project => project.Code, ProjectCodeOrder.Descending));
        }
        return ordered;

        void AddFamily(Project project)
        {
            ordered.Add(project);
            if (!byParent.Contains(project.Id)) return;
            foreach (var child in byParent[project.Id].OrderBy(child => child.ChildSequence ?? 0)
                .ThenBy(child => child.Code, ProjectCodeOrder.Ascending))
                AddFamily(child);
        }
    }
}
