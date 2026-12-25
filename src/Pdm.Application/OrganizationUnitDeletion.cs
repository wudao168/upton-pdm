using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

public sealed record OrganizationUnitDeletionBlocker(string Code, string Label, long Count);

public sealed record OrganizationUnitDeletionReadiness(Guid UnitId, string UnitName, bool CanDelete,
    IReadOnlyList<OrganizationUnitDeletionBlocker> Blockers);

public sealed partial class PdmWorkflowService
{
    public async Task<OrganizationUnitDeletionReadiness> GetOrganizationUnitDeletionReadinessAsync(Guid unitId,
        string actor, UserRole role, CancellationToken ct)
    {
        await RequireOrganizationUnitDeletionPermissionAsync(actor, role, ct);
        return await repository.GetOrganizationUnitDeletionReadinessAsync(unitId, TenantContext.Current?.PrimaryCompanyId, ct);
    }

    public async Task DeleteOrganizationUnitAsync(Guid unitId, string actor, UserRole role, CancellationToken ct)
    {
        await RequireOrganizationUnitDeletionPermissionAsync(actor, role, ct);
        await repository.DeleteOrganizationUnitAsync(unitId, TenantContext.Current?.PrimaryCompanyId, actor, ct);
    }

    private async Task RequireOrganizationUnitDeletionPermissionAsync(string actor, UserRole role, CancellationToken ct)
    {
        await RequirePermissionAsync(actor, role, PermissionCodes.OrganizationSettingsManage, ct);
        await RequirePermissionAsync(actor, role, PermissionCodes.OrganizationDelete, ct);
    }
}

public static class OrganizationUnitDeletion
{
    public static void RequireCompany(OrganizationUnit unit, Guid? companyId)
    {
        if (companyId is Guid scopedCompany && scopedCompany != unit.OrganizationId)
            throw new UnauthorizedAccessException("只能删除本公司的组织单元。");
    }

    public static IEnumerable<Guid> AuthorizationUnits(AuthorizationSettings? settings) =>
        (settings?.Assignments ?? []).Where(item => item.Scope == "department" && item.TargetId.HasValue)
            .Select(item => item.TargetId!.Value);

    public static IEnumerable<Guid> WorkflowUnits(ApprovalWorkflowTemplate workflow) =>
        workflow.Steps.SelectMany(step => Optional(step.FixedUnitId)
                .Concat((step.ParallelDepartments ?? []).Select(branch => branch.UnitId))
                .Concat(CopyUnits(step.CopyOnApproval)))
            .Concat(Optional(workflow.ExpenseDepartmentId))
            .Concat(workflow.ExpenseDepartmentIds?.Values ?? []);

    public static IEnumerable<ApprovalWorkflowTemplate> Workflows(ReleaseApprovalSettings settings)
    {
        ApprovalWorkflowTemplate?[] workflows = [settings.Mechanical, settings.Electrical, settings.ValidationPlan,
            settings.Standard, settings.NonStandard, settings.PlannedOutsidePurchase, settings.MaterialCodeApplication, settings.Expense,
            settings.ExpenseProcurement, settings.ExpenseSupplyChain];
        return workflows.OfType<ApprovalWorkflowTemplate>();
    }

    public static IEnumerable<Guid> BudgetUnits(ProjectBudget budget) =>
        budget.Lines.SelectMany(line => Optional(line.DepartmentId))
            .Concat((budget.AssessmentGroups ?? []).SelectMany(group => Optional(group.DepartmentId)));

    public static IEnumerable<Guid> ExpenseUnits(ExpenseRequest request) =>
        Optional(request.DepartmentId).Concat(request.Workflow is null ? [] : WorkflowUnits(request.Workflow));

    public static IEnumerable<Guid> WorkHoursUnits(WorkHoursCatalog catalog) =>
        catalog.Departments.Select(item => item.UnitId).Concat(catalog.Grants.SelectMany(item => item.UnitIds));

    public static IEnumerable<Guid> WorkflowNoticeUnits(WorkflowNotificationCatalog catalog) =>
        catalog.Assignments.Select(item => item.DepartmentId)
            .Concat(catalog.Flows.SelectMany(flow => flow.Recipients).SelectMany(item => Optional(item.DepartmentId)));

    public static IEnumerable<Guid> BonusUnits(ProjectBonusSettings settings) =>
        settings.Departments.SelectMany(item => Optional(item.UnitId));

    public static OrganizationUnitDeletionReadiness Readiness(OrganizationUnit unit, long children, long members,
        long managers, long projects, long authorization, long approvals, long notifications,
        long workHours, long budgets, long expenses, long bonus, long releaseDeliveries, long approvalTasks)
    {
        OrganizationUnitDeletionBlocker[] blockers =
        [
            new("children", "下级组织", children),
            new("members", "人员组织关系", members),
            new("managers", "组织负责人", managers),
            new("projects", "项目执行部门", projects),
            new("authorization", "权限中心部门授权", authorization),
            new("approvals", "审批部门配置", approvals),
            new("notifications", "流程通知及部门岗位", notifications),
            new("work-hours", "工时部门设置及授权", workHours),
            new("budgets", "项目预算及考核记录", budgets),
            new("expenses", "费用申请记录", expenses),
            new("bonus", "项目奖金部门配置及记录", bonus),
            new("release-deliveries", "发布签收及执行记录", releaseDeliveries),
            new("approval-tasks", "待处理审批", approvalTasks)
        ];
        var referenced = blockers.Where(item => item.Count > 0).ToArray();
        return new(unit.Id, unit.Name, referenced.Length == 0, referenced);
    }

    public static void RequireUnreferenced(OrganizationUnitDeletionReadiness readiness)
    {
        if (!readiness.CanDelete)
            throw new PdmConflictException("该组织仍有关联，无法删除。请先处理：" +
                string.Join("、", readiness.Blockers.Select(item => $"{item.Label}（{item.Count}）")) + "。");
    }

    public static AuditEntry Audit(OrganizationUnit unit, string actor, DateTimeOffset now) =>
        new(Guid.NewGuid(), now, actor, "organization-unit.delete", nameof(OrganizationUnit), unit.Id.ToString(),
            $"删除未被引用的组织单元 · {unit.Name}（{unit.Code}），所属公司：{unit.OrganizationId}");

    private static IEnumerable<Guid> Optional(Guid? unitId) => unitId is Guid value ? [value] : [];

    private static IEnumerable<Guid> CopyUnits(ApprovalCopyRule? rule)
    {
        if (rule is null) yield break;
        if (rule.Source is "Department" or "FixedManager" && Guid.TryParse(rule.Target, out var legacyId))
            yield return legacyId;
        foreach (var recipient in rule.Recipients ?? [])
            if (recipient.Source is "Department" or "FixedManager" && Guid.TryParse(recipient.Target, out var id))
                yield return id;
    }
}
