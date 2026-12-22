using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

public sealed partial class PdmWorkflowService
{
    public async Task<IReadOnlyDictionary<Guid, List<string>>> ReadFormalReleaseIssuesAsync(Guid projectId, BomKind kind,
        Guid? draftId, string actor, CancellationToken cancellationToken, bool longLead = false)
    {
        if (kind is not (BomKind.Standard or BomKind.NonStandard or BomKind.Electrical))
            throw new PdmRuleException("请选择标准件、非标件或电气件BOM。");

        var scope = !longLead ? FormalScopeForKind(kind) : kind switch
        {
            BomKind.Standard => ReleaseScope.StandardLongLead,
            BomKind.NonStandard => ReleaseScope.NonStandardLongLead,
            _ => ReleaseScope.ElectricalLongLead
        };
        var access = await RequireReleaseScopeAsync(projectId, scope, actor, draftId.HasValue ? "release.edit" : "release.create", cancellationToken);
        if (!access.Allows(PermissionCodes.ProjectContentView))
            throw new UnauthorizedAccessException("当前账号没有该项目的内容查看权限。");

        ReleasePackage? draft = null;
        if (draftId is Guid id)
        {
            draft = await repository.FindReleasePackageAsync(id, cancellationToken);
            if (draft is null || draft.ProjectId != projectId || draft.Scope != scope)
                throw new PdmNotFoundException("当前项目和发布类型下未找到该草稿。");
            if (draft.State != ReleasePackageState.Draft)
                throw new PdmConflictException("当前发布包已离开草稿状态，请刷新后重试。");
        }

        var settings = await repository.GetSystemSettingsAsync(cancellationToken);
        var rows = await ReadCurrentBomAsync(projectId, kind, cancellationToken);
        var issues = rows.ToDictionary(item => item.Id, _ => new List<string>());
        var included = rows.Where(IsPublishableBomItem).ToArray();
        var required = ReleaseRequiredFields(kind, settings.ValidationRules);
        foreach (var row in included)
        {
            var missing = BomValidationFieldCatalog.MissingFields(row, required);
            if (missing.Count > 0) AddFormalReleaseIssue(issues, row.Id, $"缺少{string.Join('、', missing.Select(BomValidationFieldCatalog.Label))}");
            if (row.IsPendingClassification) AddFormalReleaseIssue(issues, row.Id, "物料待分类");
            if (row.IsManualUnmatched) AddFormalReleaseIssue(issues, row.Id, "人工项没有对应的图档来源");
        }
        foreach (var row in rows.Where(row => !IsPublishableBomItem(row)))
        {
            if (row.IsManuallyExcluded || row.IsReleaseExcluded || row.ReleaseConfirmation is not null)
                AddFormalReleaseIssue(issues, row.Id, "已排除或确认本次不发布");
            if (row.IsPendingRemoval) AddFormalReleaseIssue(issues, row.Id, "来源已删除，待确认处理");
        }

        if (kind == BomKind.Standard)
            foreach (var (item, failures) in await ReadStandardMaterialMasterIssuesAsync(included, cancellationToken))
                foreach (var failure in failures) AddFormalReleaseIssue(issues, item.Id, failure);

        if (kind != BomKind.Electrical && included.Any(row => row.SourceDocumentId.HasValue))
        {
            var snapshot = draft?.RootDocumentId is Guid root
                ? await repository.GetProjectReferenceRootAsync(projectId, root, cancellationToken)
                : await repository.GetLatestReferenceSnapshotAsync(projectId, cancellationToken);
            await RequireReleaseSourceUnitsAsync(projectId, included, settings, cancellationToken, snapshot, releaseIssues: issues);
        }
        return issues;
    }

    private static void AddFormalReleaseIssue(Dictionary<Guid, List<string>> issues, Guid itemId, string issue)
    {
        if (!issues.TryGetValue(itemId, out var itemIssues)) issues[itemId] = itemIssues = [];
        if (!itemIssues.Contains(issue)) itemIssues.Add(issue);
    }
}
