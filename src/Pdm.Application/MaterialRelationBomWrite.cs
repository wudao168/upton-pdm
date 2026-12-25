using System.Text.Json;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

/// <summary>关联选配和组合改量共享提交边界。读取后到提交期间，同类清单有变化时不能按旧清单覆盖。</summary>
public sealed record MaterialRelationBomWrite(
    IMaterialRelationRepository Store,
    string Actor,
    IReadOnlyList<BomItem> Before,
    IReadOnlyList<MaterialRelationSelection> BeforeSelections,
    IReadOnlyList<MaterialRelationReview> BeforeReviews,
    IReadOnlyDictionary<Guid,long> Templates,
    IReadOnlyDictionary<Guid,IReadOnlyList<MaterialRelationSelection>> Selections,
    IReadOnlyDictionary<Guid,IReadOnlyList<MaterialRelationReview>> Reviews,
    IReadOnlyList<ArchiveBomDraft> Drafts)
{
    public void CheckBom(IEnumerable<BomItem> current)
    {
        var expected = Before.ToDictionary(item => item.Id);
        foreach (var row in current)
            if (!expected.Remove(row.Id, out var old) || (old != row &&
                !JsonSerializer.SerializeToUtf8Bytes(old).AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(row))))
                throw Conflict();
        if (expected.Count != 0) throw Conflict();
    }

    public void CheckRelations(IEnumerable<MaterialRelationSelection> currentSelections,
        IEnumerable<MaterialRelationReview> currentReviews, IReadOnlyDictionary<Guid,long> currentTemplates)
    {
        if (Templates.Any(pair => !currentTemplates.TryGetValue(pair.Key, out var version) || version != pair.Value)
            || !BeforeSelections.OrderBy(row => row.AccessoryBomItemId)
                .SequenceEqual(currentSelections.Where(row => Selections.ContainsKey(row.MainBomItemId)).OrderBy(row => row.AccessoryBomItemId))
            || !BeforeReviews.OrderBy(row => row.MainBomItemId).ThenBy(row => row.GroupId)
                .SequenceEqual(currentReviews.Where(row => Reviews.ContainsKey(row.MainBomItemId)).OrderBy(row => row.MainBomItemId).ThenBy(row => row.GroupId)))
            throw Conflict();
    }

    public static PdmConflictException Conflict() => new("提交期间BOM、选配或关联模板已变化。本次未保存，请刷新并核对差异后重试。");
}
