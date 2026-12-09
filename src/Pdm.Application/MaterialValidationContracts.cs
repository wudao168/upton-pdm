using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

public interface IMaterialValidationRepository
{
    Task<IReadOnlyList<Guid>> ReadLinksAsync(Guid company, Guid material, CancellationToken ct);
    Task SetLinksAsync(Guid company, Guid material, IReadOnlyList<Guid> expected, IReadOnlyList<Guid> selected, string actor, CancellationToken ct);
    Task<IReadOnlyList<BomValidationRequirement>> SynchronizeAsync(Guid projectId, CancellationToken ct);
    Task<IReadOnlyList<Guid>> ListPendingProjectsAsync(CancellationToken ct);
}

public static class MaterialValidationRules
{
    public const string Actor = "BOM自动关联";
    public const int PlanCapacity = 500;

    public static void CheckSelection(IEnumerable<Guid> current, IReadOnlyList<Guid> expected,
        IReadOnlyList<Guid> selected, IEnumerable<Guid> active)
    {
        var saved = current.ToHashSet();
        if (!saved.SetEquals(expected)) throw new PdmConflictException("料品验证关联已变更，请重新载入后核对。");
        if (selected.Except(saved).Except(active).Any())
            throw new PdmRuleException("所选验证内容或分类已停用或删除，请刷新后重新选择。");
    }

    public static ProjectValidationPlanItem[] MissingItems(IEnumerable<BomValidationRequirement> requirements,
        IReadOnlyList<Guid?> existing, int lastOrder, IReadOnlyDictionary<Guid, Guid> categories)
    {
        var included = existing.ToHashSet();
        return requirements.Where(r => r.Materials.Count > 0 && included.Add(r.CatalogItemId))
            .Take(Math.Max(0, PlanCapacity - existing.Count))
            .Select(r => new ProjectValidationPlanItem(Guid.NewGuid(), categories[r.CatalogItemId], r.CatalogItemId,
                r.CategoryName, r.Content, r.InformationSource, null, null, null, null, null, ++lastOrder)).ToArray();
    }
}
