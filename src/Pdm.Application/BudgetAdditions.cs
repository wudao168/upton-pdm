using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

public sealed record BudgetAddition(Guid Id, string Category, decimal Amount, string Reason, string ActorName,
    DateTimeOffset At, Guid? ReversesId, string? FileName, DateTimeOffset? HandledAt = null, string? HandledByName = null);
public sealed record BudgetAdditionView(long RowVersion, bool CanAdd, IReadOnlyList<BudgetAddition> Entries);
public sealed record AddBudgetCommand(long ExpectedRowVersion, string Category, decimal Amount, string Reason,
    Guid? ReversesId = null);
public sealed record BudgetAdjustmentWork(Guid CompanyId, Guid ProjectId, Guid ApplicationId, Guid LatestId,
    decimal Delta, decimal Total, string Reason, DateTimeOffset At, int Count, bool IncludesReserve);
public sealed record BudgetWorkChange(BudgetAdjustmentWork? Pending, byte[]? Attachment = null);

public static class BudgetAdditions
{
    public const int AttachmentLimit = 10 * 1024 * 1024;

    public static decimal Total(IReadOnlyDictionary<string, decimal?>? original, IEnumerable<BudgetAddition> entries) =>
        (original?.Values.Sum() ?? 0m) + entries.Sum(e => e.Amount);

    internal static bool CanAdjust(AuthorizationPolicy.ProjectGrantSnapshot grants, bool includesReserve)
    {
        var access = ProjectFinancialAccessPolicy.Read(grants);
        return grants.Allows(PermissionCodes.ProjectBudgetAdjustmentReceive)
            && grants.Allows(PermissionCodes.ProjectOriginalBudgetView)
            && grants.Allows(PermissionCodes.ProjectBudgetExecutionEdit)
            && grants.Allows(ProjectCenterPermissions.Tab("budget")) && grants.Allows(ProjectCenterPermissions.Write)
            && grants.Allows(PermissionCodes.ProjectBudgetView) && grants.Allows(PermissionCodes.ProjectContentView)
            && access.Budget && (!includesReserve || grants.Allows(PermissionCodes.ProjectBudgetReserve))
            && (grants.Allows(PermissionCodes.ProjectBudgetEdit)
                || grants.Allows(PermissionCodes.ProjectMaterialBudgetAmountEdit) && grants.Allows(PermissionCodes.ProjectLaborBudgetAmountEdit));
    }

    internal static async Task<(string FileName, byte[] Content)> DownloadAsync(IProjectBudgetRepository store,
        Guid projectId, IReadOnlyList<BudgetAddition> visible, Guid entryId, CancellationToken ct)
    {
        var entry = visible.SingleOrDefault(e => e.Id == entryId);
        if (entry?.FileName is null) throw new PdmNotFoundException("未找到可查看的追加预算附件。");
        var content = await store.AdditionAttachmentAsync(projectId, entryId, ct)
            ?? throw new PdmNotFoundException("未找到附件，请联系管理员核对。");
        return (entry.FileName, content);
    }
}

public sealed partial class ProjectApplicationService
{
    private async Task<Project?> BudgetProjectAsync(ProjectApplication value, CancellationToken ct)
    {
        if (!value.HasApprovedProject() || value.ProjectId is not Guid projectId) return null;
        var project = await repository.FindProjectAsync(projectId, ct);
        return project is { ParentProjectId: null } && project.SourceApplicationId == value.Id
            && project.OrganizationId == value.CompanyId ? project : null;
    }

    private async Task<BudgetAdditionView?> ReadBudgetChangesAsync(ProjectApplication value, string actor, UserRole role, CancellationToken ct)
    {
        if (await BudgetProjectAsync(value, ct) is not { } project) return null;
        var current = await budgets!.FindAsync(project.Id, ct);
        var canAdd = project.IsActive && await repository.HasUserPermissionAsync(actor, role, PermissionCodes.ProjectApplicationBudgetAdd, ct)
            && (workGate is null || !(await workGate.ReadAsync([project], ct)).ContainsKey(project.Id));
        return new(current?.RowVersion ?? 0, canAdd, current?.Additions ?? []);
    }

    private async Task<(ProjectApplication Application, Project Project)> RequireBudgetApplicationAsync(Guid id, string actor, UserRole role, CancellationToken ct)
    {
        var application = await Read(id, actor, role, ct);
        if (!(await GetBudgetAccessAsync(application, actor, ct)).View)
            throw new UnauthorizedAccessException("没有查看此立项预算的权限。");
        if (budgets is null || await BudgetProjectAsync(application, ct) is not { } project)
            throw new PdmRuleException("请在已批准并关联主项目的申请中操作。");
        return (application, project);
    }

    public async Task<BudgetAdditionView> AddBudgetAsync(Guid id, AddBudgetCommand input, string? fileName, byte[]? content,
        string actor, UserRole role, CancellationToken ct)
    {
        var (application, project) = await RequireBudgetApplicationAsync(id, actor, role, ct);
        var projectId = project.Id;
        if (!await repository.HasUserPermissionAsync(actor, role, PermissionCodes.ProjectApplicationBudgetAdd, ct))
            throw new UnauthorizedAccessException("没有追加立项预算的权限。");
        if (!project.IsActive) throw new PdmRuleException("项目已停用，无法追加预算。");
        if (workGate is not null) await workGate.RequireRunningAsync(projectId, ct);
        var current = await budgets!.FindAsync(projectId, ct) ??
            new ProjectBudget(projectId, ProjectBudgetCategories.All.Select(c => new ProjectBudgetLine(c)).ToArray());
        if (input.ExpectedRowVersion != current.RowVersion)
            throw new PdmConflictException("项目预算已更新，请重新打开申请核对后再提交。");
        var reason = input.Reason?.Trim();
        if (string.IsNullOrEmpty(reason) || reason.Length > 500) throw new PdmRuleException("请填写原因，最多500字。");
        var category = input.Category;
        var amount = input.Amount;
        if (input.ReversesId is Guid originalId)
        {
            var original = current.Additions.SingleOrDefault(e => e.Id == originalId && e.ReversesId is null);
            if (original is null || current.Additions.Any(e => e.ReversesId == originalId))
                throw new PdmConflictException("追加记录不存在或已经冲销，请刷新核对。");
            category = original.Category;
            amount = -original.Amount;
        }
        else if (!ProjectBudgetCategories.All.Contains(category) || amount is <= 0 or > 1_000_000_000m || decimal.Round(amount, 2) != amount)
            throw new PdmRuleException("请选择费用分类，追加金额应大于0、不超过10亿元，最多两位小数。");
        if (content is not null && (content.Length is 0 or > BudgetAdditions.AttachmentLimit ||
            string.IsNullOrWhiteSpace(fileName) || fileName.Length > 200 || fileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
            || fileName.Contains('/') || fileName.Contains('\\') || fileName.Any(char.IsControl)))
            throw new PdmRuleException("请检查附件名称，文件不能为空且不得超过10 MB。");

        var now = timeProvider.GetUtcNow();
        var entry = new BudgetAddition(Guid.NewGuid(), category, amount, reason, await Name(actor, ct), now,
            input.ReversesId, content is null ? null : fileName);
        BudgetAddition[] entries = [..current.Additions, entry];
        var baseline = application.Data.Input.BudgetAmounts;
        if ((baseline?.GetValueOrDefault(category) ?? 0m) + entries.Where(e => e.Category == category).Sum(e => e.Amount) > 1_000_000_000m)
            throw new PdmRuleException("该分类最新立项预算不能超过10亿元。");
        var pending = entries.Where(e => e.HandledAt is null).ToArray();
        var work = new BudgetAdjustmentWork(application.CompanyId, projectId, id, entry.Id, pending.Sum(e => e.Amount),
            BudgetAdditions.Total(baseline, entries), reason, now, pending.Length, pending.Any(e => e.Category == ProjectBudgetCategories.Reserve));
        // One concurrency check covers the signed entry, its attachment, the version snapshot and the shared task.
        var saved = await budgets.SaveAsync(current with { Additions = entries, UpdatedAt = now, UpdatedBy = actor },
            input.ExpectedRowVersion, ct, new(work, content));
        return new(saved.RowVersion, true, saved.Additions);
    }

    public async Task<(string FileName, byte[] Content)> DownloadBudgetAdditionAsync(Guid id, Guid entryId,
        string actor, UserRole role, CancellationToken ct)
    {
        var (_, project) = await RequireBudgetApplicationAsync(id, actor, role, ct);
        var projectId = project.Id;
        var current = await budgets!.FindAsync(projectId, ct);
        return await BudgetAdditions.DownloadAsync(budgets, projectId, current?.Additions ?? [], entryId, ct);
    }
}
