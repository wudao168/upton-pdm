using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

public sealed partial class PdmWorkflowService
{
    private async Task<Project> UpdateProjectFamilyDetailsAsync(
        Project parent, UpdateProjectDetailsCommand command, string actor, CancellationToken ct)
    {
        if (parent.ParentProjectId is not null || command.Expected is null)
            throw new PdmRuleException("请从主项目重新打开编辑页面后统一保存。");
        if (command.CustomerId is not null || command.OrganizationId != parent.OrganizationId
            || !string.Equals(command.ProjectTypeCode, parent.ProjectTypeCode, StringComparison.OrdinalIgnoreCase)
            || command.EquipmentTypeCode != parent.EquipmentTypeCode)
            throw new PdmRuleException("主项目编号资料已变化，请刷新后重新编辑。");

        ProjectChildCreation.RequirePreviewCount(command.Children!.Count);
        var items = new Dictionary<Guid, ChildProjectDetailsEdit>();
        foreach (var child in command.Children)
        {
            if (child is null || child.Expected is null || child.ProjectId == parent.Id || !items.TryAdd(child.ProjectId, child))
                throw new PdmRuleException("子项目修改明细有重复或缺项，请刷新后重新编辑。");
        }
        var ids = items.Keys.ToArray();
        var resources = await repository.FindProjectsAsync(ids, ct);
        if (resources.Count != ids.Length || resources.Any(child =>
            child.ParentProjectId != parent.Id || child.OrganizationId != parent.OrganizationId))
            throw new PdmRuleException("只能修改当前主项目下的直接子项目，请刷新后重试。");

        var grants = await AuthorizationPolicy.ReadProjectGrantsAsync(repository, ids, resources.Append(parent).ToArray(), actor, ct);
        var children = new List<ChildProjectDetailsEdit>(ids.Length);
        var byId = resources.ToDictionary(child => child.Id);
        foreach (var item in items.Values)
        {
            var child = byId[item.ProjectId];
            if (!grants.TryGetValue(child.Id, out var grant) || !grant.Allows(PermissionCodes.ProjectEdit)
                || !grant.Allows(PermissionCodes.ProjectContentView) || !grant.Allows(ProjectCenterPermissions.Write))
                throw new UnauthorizedAccessException($"当前账号无权编辑子项目 {child.Code}。");
            try { ValidateProjectDetails(item.Name, item.ProjectAlias, item.Quantity); }
            catch (PdmRuleException exception) { throw new PdmRuleException($"子项目 {child.Code}：{exception.Message}"); }
            children.Add(item with { Name = item.Name.Trim(), ProjectAlias = NullIfWhiteSpace(item.ProjectAlias) });
        }
        var normalized = command with { Name = command.Name.Trim(), ProjectAlias = NullIfWhiteSpace(command.ProjectAlias) };
        return await repository.UpdateProjectFamilyDetailsAsync(new(parent, normalized, children), actor, ct);
    }
}
