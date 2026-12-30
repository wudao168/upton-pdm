using Upton.Pdm.Domain;
namespace Upton.Pdm.Application;

public sealed class MaterialCodeApprovalWorkflow(IPdmRepository repository, TimeProvider timeProvider)
{
    public async Task<MaterialCodeApprovalSnapshot> CreateAsync(Guid? companyId, string actor, ApprovalWorkflowTemplate template, CancellationToken ct, IReadOnlyDictionary<string, object?>? fields = null)
    {
        var users = (await repository.ListUsersAsync(ct)).Where(user => user.IsActive).ToArray();
        var directory = await repository.GetOrganizationDirectoryAsync(ct);
        template = ApprovalNodeRules.ResolveRoute(template, users.FirstOrDefault(user => user.Username.Equals(actor, StringComparison.OrdinalIgnoreCase)),
            fields: ApprovalConditionRules.Context(null, actor, directory, fields));
        var primaryId = directory.Memberships.FirstOrDefault(item => item.IsPrimary && item.Username.Equals(actor, StringComparison.OrdinalIgnoreCase))?.UnitId;
        var primary = directory.Units.FirstOrDefault(unit => unit.Id == primaryId && unit.IsActive);
        string? Manager(Guid? id) => directory.Units.Any(unit => unit.Id == id && unit.IsActive)
            ? directory.Managers.FirstOrDefault(item => item.UnitId == id)?.PrimaryManager : null;
        var nodes = new List<MaterialCodeApprovalNode>();
        foreach (var (step, index) in template.Steps.Select((step, index) => (step, index)))
        {
            var person = step.AssigneeSource switch {
                ApprovalAssigneeSource.Submitter => actor,
                ApprovalAssigneeSource.ProjectDesignLead => throw new PdmRuleException("料号申请独立审批，请在流程设置中将项目主设改为指定人员、角色或部门。"),
                ApprovalAssigneeSource.FixedUser => step.FixedAssignee,
                ApprovalAssigneeSource.FixedUnitManager => Manager(step.FixedUnitId),
                ApprovalAssigneeSource.PrimaryUnitManager => Manager(primary?.Id),
                ApprovalAssigneeSource.ParentUnitManager => Manager(primary?.ParentUnitId),
                _ => null
            };
            var self = index == 0 && step.AssigneeSource == ApprovalAssigneeSource.Submitter;
            var group = await ApprovalNodeRules.ResolveCompanyGroupAsync(repository, step, companyId, users, ct);
            var assignees = group?.Members.ToList() ?? [];
            if (group is null && users.FirstOrDefault(user => user.Username.Equals(person, StringComparison.OrdinalIgnoreCase)) is { } candidate
                && WorkflowApprovalPolicy.EligibleInCompany(candidate, companyId))
                assignees.Add(candidate.Username);
            if (assignees.Count == 0) throw new PdmRuleException($"料号申请审批的“{step.Name}”没有有效审批人，请检查流程中的人员和部门。");
            nodes.Add(new MaterialCodeApprovalNode(Guid.NewGuid(), index + 1, step.Stage, step.Name, assignees,
                self ? ApprovalDecision.Approved : null, self ? actor : null, self ? "提交申请即完成申请人自检" : null, self ? timeProvider.GetUtcNow() : null)
                { Departments = group?.Departments ?? [], RequireAllApprovers = group?.RequireAll ?? step.RequireAllApprovers, Policy = step.Policy, CopyOnApproval = await ApprovalNodeCopies.ResolveCompanyAsync(repository, step, companyId, actor, users, ct) });
        }
        return new(template.Code, template.Version, nodes, template.EmergencyRoleCodes ?? []);
    }
}
