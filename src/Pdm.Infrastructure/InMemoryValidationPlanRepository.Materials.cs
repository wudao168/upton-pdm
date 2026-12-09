using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Infrastructure;

public sealed partial class InMemoryPdmRepository
{
    internal readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, byte> ValidationWork = new();
    internal BomItem[] ValidationBom(Guid projectId)
    {
        lock (gate) return bomItems.Where(b => b.ProjectId == projectId && b.DeletedAt == null && !b.IsManuallyExcluded
            && !b.IsPendingRemoval && b.Quantity > 0 && b.Kind is not (BomKind.Virtual or BomKind.ComponentDrawing)).ToArray();
    }

    internal void QueueValidationForBomItems(IReadOnlyList<Guid> ids)
    {
        var keys = ids.ToHashSet();
        lock (gate)
            foreach (var project in bomItems.Where(b => keys.Contains(b.Id)).Select(b => b.ProjectId).Distinct())
                ValidationWork[project] = 0;
    }
}

public sealed partial class InMemoryMaterialRepository
{
    internal IReadOnlyList<PdmMaterial> ValidationMaterials(BomItem[] rows)
    {
        var masters = materials.Values.ToArray();
        var byOrigin = masters.Where(m => m.SourceBomItemId.HasValue).OrderBy(m => m.CreatedAt).ThenBy(m => m.Id)
            .ToLookup(m => m.SourceBomItemId!.Value);
        var byCode = masters.SelectMany(m => new[] { m.MaterialCode, m.U9ItemCode }.Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(code => !string.IsNullOrWhiteSpace(code)).Select(code => (Code: code!, Material: m)))
            .ToLookup(x => x.Code, x => x.Material, StringComparer.OrdinalIgnoreCase);
        var result = new Dictionary<Guid,PdmMaterial>();
        foreach (var row in rows)
        {
            var master = bomLinks.TryGetValue(row.Id, out var id) ? materials.GetValueOrDefault(id) : byOrigin[row.Id].FirstOrDefault();
            if (master == null)
            {
                var matches = byCode[row.DrawingNumber].Take(2).ToArray();
                if (matches.Length == 1) master = matches[0];
            }
            if (master != null) result[master.Id] = master;
        }
        return result.Values.ToArray();
    }
}

public sealed partial class InMemoryValidationPlanRepository : IMaterialValidationRepository
{
    private readonly Dictionary<(Guid Company, Guid Material), HashSet<Guid>> materialLinks = [];
    private readonly Dictionary<Guid, HashSet<Guid>> previousRequirements = [];
    private readonly InMemoryPdmRepository? projects;
    private readonly InMemoryMaterialRepository? materials;

    private readonly IProjectPlanningRepository? planning;
    public InMemoryValidationPlanRepository(IPdmRepository? projects = null, IMaterialRepository? materials = null,
        IProjectPlanningRepository? planning = null, bool qualityAcceptance = false)
    {
        this.planning = planning;
        this.projects = projects as InMemoryPdmRepository;
        this.materials = materials as InMemoryMaterialRepository;
        groups = qualityAcceptance ? [] : DefaultGroups.ToDictionary(group => group.Id);
    }

    public Task<IReadOnlyList<Guid>> ReadLinksAsync(Guid company, Guid material, CancellationToken ct)
    {
        lock (gate) return Task.FromResult<IReadOnlyList<Guid>>(materialLinks.GetValueOrDefault((company, material))?.ToArray() ?? []);
    }

    public async Task SetLinksAsync(Guid company, Guid material, IReadOnlyList<Guid> expected, IReadOnlyList<Guid> selected, string actor, CancellationToken ct)
    {
        var master = await materials!.FindMaterialAsync(material, ct) ?? throw new PdmNotFoundException("料品不存在。");
        if (master.IsArchived) throw new PdmRuleException("已停用料品不能修改验证关联。");
        var projectStore = projects!;
        var activeProjects = await projectStore.ListProjectsAsync(ct);
        lock (gate)
        {
            var current = materialLinks.GetValueOrDefault((company, material)) ?? [];
            MaterialValidationRules.CheckSelection(current, expected, selected, items.Values
                .Where(i => i.IsActive && categories[i.CategoryId].IsActive).Select(i => i.Id));
            if (current.SetEquals(selected)) return;
            materialLinks[(company, material)] = selected.ToHashSet();
        }
        foreach (var project in activeProjects.Where(p => p.IsActive && p.OrganizationId == company))
            if (materials.ValidationMaterials(projectStore.ValidationBom(project.Id)).Any(m => m.Id == material))
                projectStore.ValidationWork[project.Id] = 0;
    }

    public Task<IReadOnlyList<Guid>> ListPendingProjectsAsync(CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<Guid>>(projects?.ValidationWork.Keys.Take(64).ToArray() ?? []);

    public async Task<IReadOnlyList<BomValidationRequirement>> SynchronizeAsync(Guid projectId, CancellationToken ct)
    {
        if (projects == null || materials == null) return [];
        var project = await projects.FindProjectAsync(projectId, ct);
        if (project is null) return [];
        var stage = planning == null ? null : (await planning.FindPlanAsync(projectId, ct))?.CurrentStage;
        var activeProject = project.IsActive && stage is not ("Completed" or ProjectPlanStage.Cancelled or ProjectPlanStage.Terminated);
        projects.ValidationWork.TryRemove(projectId, out _);
        var masters = materials.ValidationMaterials(projects.ValidationBom(projectId));
        lock (gate)
        {
            var company = project.OrganizationId ?? Guid.Empty;
            var sources = masters.SelectMany(m => (materialLinks.GetValueOrDefault((company,m.Id)) ?? [])
                .Select(id => (Item: id, Source: new ValidationMaterialSource(m.Id,m.MaterialCode,m.Name))))
                .ToLookup(x => x.Item,x => x.Source);
            var history = previousRequirements.GetValueOrDefault(projectId) ?? [];
            if (activeProject) history.UnionWith(sources.Select(g => g.Key));
            previousRequirements[projectId] = history;
            var requirements = history.Where(items.ContainsKey).Select(id => items[id]).OrderBy(i => categories[i.CategoryId].SortOrder)
                .ThenBy(i => i.SortOrder).ThenBy(i => i.Id).Select(i => new BomValidationRequirement(i.Id,
                    categories[i.CategoryId].Name,i.Content,i.DefaultInformationSource, activeProject && i.IsActive && categories[i.CategoryId].IsActive
                    ? sources[i.Id].OrderBy(s => s.MaterialCode).ToArray() : [])).ToArray();
            var plan = plans.Values.Where(p => p.ProjectId == projectId).MaxBy(p => p.RevisionNumber);
            if (plan?.State != ProjectValidationPlanState.Superseded)
            {
                var additions = MaterialValidationRules.MissingItems(requirements, plan?.Items.Select(i => i.CatalogItemId).ToArray() ?? [],
                    plan?.Items.Select(i => i.SortOrder).DefaultIfEmpty().Max() ?? 0,items.ToDictionary(p => p.Key,p => p.Value.CategoryId));
                if (additions.Length > 0)
                {
                    var now = DateTimeOffset.UtcNow;
                    var draft = plan ?? new ProjectValidationPlan(Guid.NewGuid(),projectId,1,ProjectValidationPlanState.Draft,
                        null,null,[],[],[],MaterialValidationRules.Actor,now,MaterialValidationRules.Actor,now,1);
                    plans[draft.Id] = draft with { Items = [..draft.Items,..additions], UpdatedAt = now,
                        UpdatedBy = MaterialValidationRules.Actor, RowVersion = (plan?.RowVersion ?? 0)+1 };
                    RefreshCounts();
                }
            }
            return requirements;
        }
    }
}
