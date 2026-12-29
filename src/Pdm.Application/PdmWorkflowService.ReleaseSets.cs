using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

public sealed partial class PdmWorkflowService
{
    private async Task<ReleaseSetSelection?> ReadReleaseSetSelectionAsync(Guid projectId, ReleaseScope scope,
        ReleasePackage? previous, int? releaseSets, int? expectedPublishedSets, CancellationToken ct)
    {
        if (releaseSets is not int count) return null;
        if (IsLongLeadScope(scope))
            throw new PdmRuleException("长交期发布按物料逐项填写本次数量。");
        var published = previous is null ? 0 : Math.Max(1, previous.WholeSetMultiplier);
        if (expectedPublishedSets != published)
            throw new PdmConflictException("已发布套数发生变化，请刷新后重新填写本次发布套数。");
        var demand = await CurrentBomMultiplierAsync(projectId, ReleaseScopeBomKind(scope), ct);
        ValidateReleaseSetCount(demand, published, count);
        return new ReleaseSetSelection(demand, published, count, previous?.Id);
    }

    private static void ValidateReleaseSetCount(int demand, int published, int count)
    {
        var minimum = published == 0 ? 1 : 0;
        var maximum = Math.Max(0, Math.Min(demand, 1000) - published);
        if (count < minimum || count > maximum)
            throw new PdmRuleException(maximum < minimum
                ? "当前需求数量不足 1 套，请先核对 BOM 需求数量。"
                : $"本次发布可填写 {minimum} 至 {maximum} 套。当前需求 {demand} 套，已发布 {published} 套。");
    }

    private async Task ValidateDraftReleaseSetsAsync(ReleasePackage package, ReleasePackage? previous, CancellationToken ct)
    {
        var kind = ReleaseScopeBomKind(package.Scope);
        if (package.SetSelection?.AdjustedSetRevision is not null)
            await RequireSetPreviewAsync(package, ct);
        if (package.SetSelection?.Configuration is not null)
        {
            await RequireSetPreviewAsync(package, ct);
            return;
        }
        if (package.SetSelection is not { } sets)
        {
            await RequireCurrentBomMultiplierAsync(package.ProjectId, kind, package.WholeSetMultiplier, ct);
            return;
        }
        if (sets.BaselineReleaseId != previous?.Id || sets.PublishedSets != (previous is null ? 0 : Math.Max(1, previous.WholeSetMultiplier)))
            throw new PdmConflictException("已发布记录发生变化，请重新编辑草稿并核对本次发布套数。");
        var demand = await CurrentBomMultiplierAsync(package.ProjectId, kind, ct);
        ValidateReleaseSetCount(demand, sets.PublishedSets, sets.ReleaseSets);
    }
}
