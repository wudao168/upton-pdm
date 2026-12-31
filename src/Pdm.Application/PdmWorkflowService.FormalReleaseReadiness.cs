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
        if (rows.Any(row => row.HistoricalOrigin is not null))
            return rows.ToDictionary(row => row.Id, row => new List<string> {
                row.IsHistoricalRestricted ? HistoricalReleaseGuard.Issue(row) : HistoricalReleaseGuard.SupplementOnly });
        var issues = rows.ToDictionary(item => item.Id, _ => new List<string>());
        var included = rows.Where(IsPublishableBomItem).ToArray();
        var required = ReleaseRequiredFields(kind, settings.ValidationRules);
        foreach (var row in included)
        {
            if (row.IsHistoricalRestricted)
                AddFormalReleaseIssue(issues, row.Id, HistoricalReleaseGuard.Issue(row));
            var missing = BomValidationFieldCatalog.MissingFields(row, required);
            if (missing.Count > 0) AddFormalReleaseIssue(issues, row.Id, $"缺少{string.Join('、', missing.Select(BomValidationFieldCatalog.Label))}");
            if (row.IsPendingClassification) AddFormalReleaseIssue(issues, row.Id, "物料待分类");
            if (row.IsManualUnmatched) AddFormalReleaseIssue(issues, row.Id, "人工项没有对应的图档来源");
        }
        foreach (var row in rows.Where(row => !IsPublishableBomItem(row)))
        {
            if (row.IsManuallyExcluded || row.IsReleaseExcluded || row.ReleaseConfirmation is not null)
                AddFormalReleaseIssue(issues, row.Id, "已排除或确认本次不发布");
            if (row.IsPendingRemoval)
                AddFormalReleaseIssue(issues, row.Id, IsBlockedAssemblyRow(row)
                    ? row.ReconciliationNote ?? "上级装配体停止展开，请先核对分类。"
                    : "来源已删除，待确认处理");
        }

        foreach (var item in await UnconfirmedApplicationRowsAsync(included, cancellationToken))
            AddFormalReleaseIssue(issues, item.Id, PendingApplicationSync);
        if (kind == BomKind.Standard)
            foreach (var (item, failures) in await ReadStandardMaterialMasterIssuesAsync(included, cancellationToken))
                foreach (var failure in failures) AddFormalReleaseIssue(issues, item.Id, failure);
        if (kind == BomKind.NonStandard && materialService is not null)
            foreach (var (itemId, issue) in await materialService.ReadReleaseMaterialIssuesAsync(
                draft is null ? included : NonStandardReleaseMaterialRows(draft), cancellationToken))
                AddFormalReleaseIssue(issues, itemId, $"准备非标件料号：{issue}");

        if (kind != BomKind.Electrical && included.Any(row => row.SourceDocumentId.HasValue))
        {
            var snapshot = draft?.RootDocumentId is Guid root
                ? await repository.GetProjectReferenceRootAsync(projectId, root, cancellationToken)
                : await repository.GetLatestReferenceSnapshotAsync(projectId, cancellationToken);
            await RequireReleaseSourceUnitsAsync(projectId, included, settings, cancellationToken, snapshot, releaseIssues: issues);
        }
        return issues;
    }

    private const string PendingApplicationSync = "料号已批准，须同步 U9C 成功后才能发布";

    private async Task<BomItem[]> UnconfirmedApplicationRowsAsync(IEnumerable<BomItem> rows, CancellationToken ct)
    {
        if (materialRepository is null) return [];
        var selected = rows.Where(row => row.Kind is (BomKind.Standard or BomKind.Electrical)
            && !row.IsPendingRemoval && !BomMaterialCodeApplicationRules.IsRemoved(row)
            && !string.IsNullOrWhiteSpace(row.DrawingNumber)).ToArray();
        if (selected.Length == 0) return [];
        var codes = selected.Select(row => row.DrawingNumber.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var blocked = (await materialRepository.FindUnconfirmedApplicationCodesAsync(codes, ct)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return selected.Where(row => blocked.Contains(row.DrawingNumber.Trim())).ToArray();
    }

    private async Task EnsureApprovedCodesSyncedAsync(IEnumerable<BomItem> rows, CancellationToken ct)
    {
        var blocked = await UnconfirmedApplicationRowsAsync(rows, ct);
        if (blocked.Length == 0) return;
        var codes = blocked.Select(row => row.DrawingNumber.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        throw new PdmRuleException($"{PendingApplicationSync}。请核对料号 {string.Join("、", codes.Take(10))}"
            + (codes.Length > 10 ? $" 等 {codes.Length} 项" : "") + " 的同步状态，成功后重试。");
    }

    private static void AddFormalReleaseIssue(Dictionary<Guid, List<string>> issues, Guid itemId, string issue)
    {
        if (!issues.TryGetValue(itemId, out var itemIssues)) issues[itemId] = itemIssues = [];
        if (!itemIssues.Contains(issue)) itemIssues.Add(issue);
    }

    internal static BomItem[] NonStandardReleaseMaterialRows(ReleasePackage package)
    {
        var selected = package.SelectedBomItemIds.ToHashSet();
        return package.NonStandardBomSnapshot.Where(row => row.Kind == BomKind.NonStandard && IsPublishableBomItem(row)
            && (selected.Count == 0 && package.ConfirmedRemovedBomItemIds.Count == 0 || selected.Contains(row.Id))).DistinctBy(row => row.Id).ToArray();
    }

    private async Task RequireNonStandardReleaseMaterialReadinessAsync(IReadOnlyList<BomItem> rows, CancellationToken ct)
    {
        if (materialService is null || rows.Count == 0) return;
        var issues = await materialService.ReadReleaseMaterialIssuesAsync(rows, ct);
        if (issues.Count == 0) return;
        var details = rows.Where(item => issues.ContainsKey(item.Id)).DistinctBy(item => item.Id)
            .Take(10).Select(item => $"第{item.Sequence}行「{item.Specification ?? item.Name}」{issues[item.Id]}");
        throw new PdmRuleException($"非标件料号预检有 {issues.Count} 项未通过。{string.Join("；", details)}");
    }
}
