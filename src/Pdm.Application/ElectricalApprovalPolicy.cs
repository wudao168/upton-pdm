using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

/// <summary>电气互审只认发布单冻结的节点和候选人。当前公司、岗位及节点签批资格在办理时复核。</summary>
public static class ElectricalApprovalPolicy
{
    private static readonly ApprovalStage[] Stages =
        [ApprovalStage.HardwareEngineer, ApprovalStage.HardwareSupervisor, ApprovalStage.StandardizationSupervisor];
    private static readonly ApprovalAssigneeSource[] Sources =
        [ApprovalAssigneeSource.Submitter, ApprovalAssigneeSource.PrimaryUnitManager, ApprovalAssigneeSource.ParentUnitManager];

    private static bool Same(string? left, string? right) => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    public static bool IsManaged(ReleasePackage package) => (ElectricalReleasePermissions.IsElectrical(package.Scope) || package.Scope == ReleaseScope.ElectricalDrawing)
        && package.ApprovalTasks.Any(task => task.Participants?.ElectricalApproval is not null);

    internal static IReadOnlyList<string>? Validate(ApprovalWorkflowTemplate workflow)
    {
        if (ElectricalReleaseWorkflow.IsTwoStep(workflow))
        {
            if (workflow.Steps.Any(step => step.Conditions is not null || step.ConditionRole is not null || step.AmountGreaterThan.HasValue
                    || step.SelfReviewRoleCodes is { Count: > 0 })
                || workflow.Layout is { } route && (route.Any(node => node.Kind != "Approval")
                    || !route.Select(node => node.Stage).SequenceEqual(workflow.Steps.Select(step => (ApprovalStage?)step.Stage))))
                throw new PdmRuleException("电气发布的自审和终审均为必经节点，请移除条件分支。");
            return null;
        }
        if (workflow.Code == ElectricalReleaseWorkflow.DrawingCode)
            throw new PdmRuleException("电气图纸发布须依次配置发布人员自审和标准化主管终审。");
        if (!workflow.Steps.Any(step => step.SelfReviewRoleCodes is { Count: > 0 })) return null;
        if (workflow.Code != "electrical-release"
            || !workflow.Steps.Select(step => step.Stage).SequenceEqual(Stages)
            || !workflow.Steps.Select(step => step.AssigneeSource).SequenceEqual(Sources)
            || workflow.Steps.Any(step => step.Conditions is not null || step.ConditionRole is not null || step.AmountGreaterThan.HasValue
                || step.Stage != ApprovalStage.HardwareSupervisor && step.SelfReviewRoleCodes is { Count: > 0 })
            || workflow.Layout is { } layout && (layout.Any(node => node.Kind != "Approval")
                || !layout.Select(node => node.Stage).SequenceEqual(Stages.Select(stage => (ApprovalStage?)stage))))
            throw new PdmRuleException("同岗互审只能用于电气发布的主管审核节点。请依次保留提交人自检、主部门负责人审核、上级部门负责人批准，不设条件分支。");
        return workflow.Steps[1].SelfReviewRoleCodes;
    }

    internal static bool UsesAssignedNodes(ApprovalWorkflowTemplate workflow) =>
        ElectricalReleaseWorkflow.IsTwoStep(workflow)
        || workflow.Code == "electrical-release" && workflow.Steps.Select(s => s.Stage).SequenceEqual(Stages)
        && workflow.Steps[0].AssigneeSource == ApprovalAssigneeSource.Submitter
        && workflow.Steps[1].AssigneeSource == ApprovalAssigneeSource.DepartmentMembers
        && workflow.Steps[2].AssigneeSource == ApprovalAssigneeSource.FixedUser;

    // 首装组织中的电气标准化部门编码。审批模板仍须明确绑定本公司该部门的 ID。
    // 不能因为提交人是其他部门的主管、协同负责人或流程中指定的个人就允许自签。
    private const string ElectricalStandardizationCode = "BZH-DQ";

    private static bool IsManagerNode(ApprovalWorkflowStepTemplate? step) => step is
        { Stage: ApprovalStage.StandardizationSupervisor, AssigneeSource: ApprovalAssigneeSource.FixedUnitManager, FixedUnitId: not null };

    internal static bool UsesManagerFinal(ApprovalWorkflowTemplate workflow) =>
        workflow.Code == ElectricalReleaseWorkflow.BomCode && ElectricalReleaseWorkflow.IsTwoStep(workflow)
        && IsManagerNode(workflow.Steps[1]);

    public static bool NeedsManagerCheck(PendingApprovalTask task) =>
        ElectricalReleasePermissions.IsElectrical(task.Scope) && task.Stage == ApprovalStage.StandardizationSupervisor
        && IsManagerNode(task.Participants?.ElectricalApproval?.Assignment);

    private static bool CurrentManager(OrganizationDirectory? directory, ApprovalWorkflowStepTemplate step,
        Guid company, string account, bool self)
    {
        var unit = directory?.Units.FirstOrDefault(u => u.Id == step.FixedUnitId && u.IsActive && u.OrganizationId == company);
        return unit is not null && (!self || Same(unit.Code, ElectricalStandardizationCode))
            && Same(directory!.Managers.FirstOrDefault(m => m.UnitId == unit.Id)?.PrimaryManager?.Trim(), account);
    }

    internal static ApprovalGroup AssignedManager(ApprovalWorkflowStepTemplate step, UserAccount manager, string actor,
        Guid? company, OrganizationDirectory directory, AuthorizationSettings settings)
    {
        if (company is not Guid id || manager.CompanyId != id || !manager.IsActive
            || !CurrentManager(directory, step, id, manager.Username, Same(manager.Username, actor)))
            throw new PdmRuleException("请核对电气件审批的终审部门和主负责人。仅电气标准化主负责人可终审本人提交的电气件 BOM。");
        if (!AuthorizationPolicy.GlobalAllows(settings, manager, id, ElectricalApprovalPermissions.Final))
            throw new PdmRuleException("指定部门的主负责人缺少电气 BOM 终审权限，请在权限中心核对“终审本人待办的电气 BOM”。");
        return new ApprovalGroup([manager.Username], false, []) { ElectricalApproval = new(actor, [], false) { Assignment = step } };
    }

    internal static ApprovalGroup AssignedGroup(ApprovalWorkflowStepTemplate step, ApprovalGroup? group, string assignee, string actor)
    {
        var members = (group?.Members ?? [assignee]).Where(m => !Same(m, actor)).ToArray();
        if (members.Length == 0) throw new PdmRuleException($"“{step.Name}”缺少提交人以外的有效审批人，请检查流程配置。");
        return new ApprovalGroup(members, group?.RequireAll ?? false, [])
        {
            ElectricalApproval = new(actor, [], group is not null) { Assignment = step }
        };
    }

    // 重提保留原模板版本、抄送和业务策略，仅按本次提交人重新确定办理人。
    internal static ApprovalWorkflowTemplate FrozenTemplate(ReleasePackage package)
    {
        var tasks = package.ApprovalTasks.OrderBy(task => task.StepOrder).ToArray();
        if (tasks is [{ Stage: ApprovalStage.HardwareEngineer }, { Stage: ApprovalStage.StandardizationSupervisor }]
            && tasks[1].Participants?.ElectricalApproval?.Assignment is { } terminal)
            return new(package.WorkflowCode ?? ElectricalReleaseWorkflow.BomCode, "电气发布审批", package.WorkflowVersion,
                [new(tasks[0].Stage, tasks[0].StepName ?? "发布人员自审", ApprovalAssigneeSource.Submitter), terminal]);
        if (tasks.Length == 3 && tasks[1].Participants?.ElectricalApproval?.Assignment is { } review
            && tasks[2].Participants?.ElectricalApproval?.Assignment is { } final)
            return new("electrical-release", "电气发布审批", package.WorkflowVersion,
                [new(tasks[0].Stage, tasks[0].StepName ?? "提交自检", ApprovalAssigneeSource.Submitter), review, final]);
        if (!tasks.Select(task => task.Stage).SequenceEqual(Stages)
            || tasks[1].Participants?.ElectricalApproval?.SelfReviewRoleCodes is not { Count: > 0 } roles)
            throw new PdmConflictException("电气发布单的审批节点快照不完整，请核对审批记录。");
        return new("electrical-release", "电气发布审批", package.WorkflowVersion,
            tasks.Select((task, index) => new ApprovalWorkflowStepTemplate(task.Stage, task.StepName ?? "", Sources[index])
            {
                SelfReviewRoleCodes = index == 1 ? roles : null,
                Policy = task.Participants?.Policy
            }).ToArray());
    }

    internal static ApprovalGroup Resolve(ApprovalStage stage, string manager, string submitter, Guid? company,
        IReadOnlyList<string> roles, IReadOnlyList<UserAccount> users, AuthorizationSettings settings)
    {
        if (company is not Guid companyId || companyId == Guid.Empty)
            throw new PdmRuleException("电气发布单缺少所属公司，无法确定审核人。");
        var peers = stage == ApprovalStage.HardwareSupervisor && Same(manager, submitter);
        var snapshot = new ElectricalApprovalSnapshot(submitter, roles.ToArray(), peers);
        var members = users.Where(user => (peers || Same(manager, user.Username))
                && Eligible(stage, snapshot, user, settings, companyId))
            .Select(user => user.Username).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToArray();
        if (members.Length == 0)
            throw new PdmRuleException(peers
                ? "主管本人提交时须由本公司其他同岗人员审核。当前没有符合条件的人员，请核对互审角色和人员状态。"
                : stage == ApprovalStage.HardwareSupervisor
                    ? "主部门负责人不具备电气主管审核资格，请核对所属公司和人员状态。"
                    : "上级部门负责人不能办理本单终审，请核对所属公司、人员状态和提交人。");
        return new ApprovalGroup(members, false, []) { ElectricalApproval = snapshot };
    }

    private static bool Eligible(ApprovalStage stage, ElectricalApprovalSnapshot snapshot, UserAccount actor,
        AuthorizationSettings settings, Guid companyId)
    {
        if (!actor.IsActive || actor.CompanyId != companyId || string.IsNullOrWhiteSpace(snapshot.Submitter)
            || Same(actor.Username, snapshot.Submitter)) return false;
        if (stage is not (ApprovalStage.HardwareSupervisor or ApprovalStage.StandardizationSupervisor)) return false;
        if (snapshot.Assignment is { } step)
            return step.Stage == stage && (step.AssigneeSource != ApprovalAssigneeSource.Role
                || (step.RoleCodes ?? []).Any(code => actor.HasRole(code)
                    && settings.Templates.Any(template => template.IsActive && Same(template.RoleCode, code))));
        return !snapshot.PeerReview || stage == ApprovalStage.HardwareSupervisor
            && snapshot.SelfReviewRoleCodes.Any(code => actor.HasRole(code)
                && settings.Templates.Any(template => template.IsActive && Same(template.RoleCode, code)));
    }

    public static bool CanDecide(PendingApprovalTask task, UserAccount actor, AuthorizationSettings settings, Guid companyId,
        OrganizationDirectory? directory = null)
    {
        if (!task.ElectricalApproval || task.PackageState is not (ReleasePackageState.ProcessReview or ReleasePackageState.Approval)
            || (TenantContext.CompanyId is not null && TenantContext.CompanyId != companyId)
            || task.Participants?.ElectricalApproval is not { } snapshot || !task.Participants.CanSign(actor.Username)
            || (!snapshot.PeerReview && !Same(task.Assignee, actor.Username))) return false;
        if (NeedsManagerCheck(task))
        {
            return !snapshot.PeerReview && task.Participants.Members.Count == 1 && actor.IsActive && actor.CompanyId == companyId
                && !string.IsNullOrWhiteSpace(snapshot.Submitter)
                && CurrentManager(directory, snapshot.Assignment!, companyId, actor.Username, Same(snapshot.Submitter, actor.Username))
                && AuthorizationPolicy.GlobalAllows(settings, actor, companyId, ElectricalApprovalPermissions.Final);
        }
        return (task.Scope != ReleaseScope.ElectricalDrawing
                || AuthorizationPolicy.GlobalAllows(settings, actor, companyId, ElectricalDrawingReleasePermissions.Final))
            && Eligible(task.Stage, snapshot, actor, settings, companyId);
    }

    internal static PendingApprovalTask? Current(ReleasePackage package)
    {
        if (!IsManaged(package) || package.State is not (ReleasePackageState.ProcessReview or ReleasePackageState.Approval)) return null;
        var current = package.ApprovalTasks.OrderBy(task => task.StepOrder).FirstOrDefault(task => task.Decision is null);
        var self = package.ApprovalTasks.FirstOrDefault(task => task.Stage == ApprovalStage.HardwareEngineer);
        if (current?.Participants?.ElectricalApproval is not { } snapshot || self?.Decision != ApprovalDecision.Approved
            || !Same(self.DecisionBy, snapshot.Submitter)) return null;
        return new(current.Id, package.Id, package.Number, current.Stage, package.State, current.Assignee, package.CreatedAt)
            { Participants = current.Participants, ElectricalApproval = true, Scope = package.Scope };
    }

    public static async Task<bool> CanDecideAsync(IPdmRepository repository, ReleasePackage package, Guid taskId,
        string actor, CancellationToken ct) => await ReadPendingProjectAsync(repository, package, taskId, actor, ct) is not null;

    public static async Task<Project?> ReadPendingProjectAsync(IPdmRepository repository, ReleasePackage package, Guid taskId,
        string actor, CancellationToken ct)
    {
        var task = Current(package);
        if (task?.Id != taskId || task.Participants?.CanSign(actor) != true) return null;
        var account = await repository.FindUserAsync(actor, ct);
        if (account?.IsActive != true) return null;
        var project = await repository.FindProjectAsync(package.ProjectId, ct);
        if (project?.OrganizationId is not Guid companyId || !WorkflowApprovalPolicy.Eligible(account, project)) return null;
        var directory = NeedsManagerCheck(task) ? await repository.GetOrganizationDirectoryAsync(ct) : null;
        return CanDecide(task, account, await repository.GetAuthorizationSettingsAsync(ct), companyId, directory) ? project : null;
    }
}
