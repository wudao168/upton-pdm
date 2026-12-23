using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

public static class ProjectFamilyDetailsRules
{
    public sealed record Change(Project Original, string Name, string? ProjectAlias, int Quantity, DateOnly? SignedDate)
    {
        public bool QuantityChanged => Original.Quantity != Quantity;
        public bool QuantityReduced => Original.Quantity > Quantity;
    }

    public static IReadOnlyList<Change> Plan(Project parent, IReadOnlyDictionary<Guid, Project> children, ProjectFamilyDetailsEdit edit)
    {
        if (parent.ParentProjectId is not null || parent.OrganizationId != edit.Parent.OrganizationId
            || parent.ProjectTypeCode != edit.Parent.ProjectTypeCode || parent.EquipmentTypeCode != edit.Parent.EquipmentTypeCode)
            throw new PdmConflictException("主项目编号资料已变化，请刷新后重试。");
        RequireExpected(parent, edit.Details.Expected);
        var changes = new List<Change>(edit.Children.Count + 1);
        Add(parent, edit.Details.Name, edit.Details.ProjectAlias, edit.Details.Quantity, edit.Details.SignedDate);
        foreach (var item in edit.Children)
        {
            if (!children.TryGetValue(item.ProjectId, out var child) || child.ParentProjectId != parent.Id
                || child.OrganizationId != parent.OrganizationId)
                throw new PdmConflictException("子项目已移除或归属已变化，请刷新后重试。");
            RequireExpected(child, item.Expected);
            Add(child, item.Name, item.ProjectAlias, item.Quantity, child.SignedDate);
        }
        return changes;

        void Add(Project original, string name, string? alias, int quantity, DateOnly? date)
        {
            if (name != original.Name || (alias ?? "") != (original.ProjectAlias ?? "")
                || quantity != original.Quantity || date != original.SignedDate)
                changes.Add(new(original, name, alias, quantity, date));
        }
    }

    public static void RequireExpected(Project project, ProjectDetailsSnapshot? expected)
    {
        if (expected?.Matches(project) != true)
            throw new PdmConflictException($"项目 {project.Code} 的基本信息已被其他操作修改，请刷新后重新编辑。");
    }

    public static void RequireQuantityEditable(Change change, bool hasRelease, bool hasDocument)
    {
        if (change.QuantityChanged && hasRelease)
        {
            var scope = change.Original.ParentProjectId is null
                ? $"主项目 {change.Original.Code} 或其子项目"
                : $"子项目 {change.Original.Code}";
            throw new PdmConflictException($"{scope}已有审批或发布包，不能修改数量和序列号。");
        }
        if (change.QuantityReduced && hasDocument)
            throw new PdmConflictException($"项目 {change.Original.Code} 已有受控图档，不能减少数量和序列号。");
    }

    public static AuditEntry Audit(Change change, string actor, DateTimeOffset now) =>
        new(Guid.NewGuid(), now, actor, "project.details.update", nameof(Project), change.Original.Id.ToString(),
            $"{change.Original.Code}；数量 {change.Original.Quantity} → {change.Quantity}；{change.Original.Name} → {change.Name}；别名 {change.Original.ProjectAlias ?? "—"} → {change.ProjectAlias ?? "—"}");
}
