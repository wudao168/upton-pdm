using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

public sealed partial class ValidationPlanService
{
    public async Task<ValidationCheckGroup> SaveCatalogGroupAsync(Guid? groupId, string name, long? expectedRowVersion,
        string actor, UserRole role, CancellationToken ct)
    {
        await RequirePermissionAsync(actor, role, PermissionCodes.ValidationCatalogManage, ct);
        var normalized = Required(name, 150, "一级分类名称");
        var saved = groupId is Guid existing
            ? await validationPlans.UpdateGroupAsync(existing, normalized, RequireGroupRowVersion(expectedRowVersion), ct)
            : await validationPlans.CreateGroupAsync(Guid.NewGuid(), normalized, ct);

        await AuditAsync(actor, groupId.HasValue ? "validation-catalog.group.update" : "validation-catalog.group.create",
            nameof(ValidationCheckGroup), saved.Id, $"一级分类：{saved.Name}", ct);
        return saved;
    }

    public async Task DeleteCatalogGroupAsync(Guid groupId, long expectedRowVersion, string actor, UserRole role, CancellationToken ct)
    {
        await RequirePermissionAsync(actor, role, PermissionCodes.ValidationCatalogManage, ct);
        await validationPlans.DeleteGroupAsync(groupId, RequireGroupRowVersion(expectedRowVersion), ct);
        await AuditAsync(actor, "validation-catalog.group.delete", nameof(ValidationCheckGroup), groupId, "删除验证一级分类", ct);
    }

    private static long RequireGroupRowVersion(long? expectedRowVersion) =>
        expectedRowVersion is > 0 ? expectedRowVersion.Value : throw new PdmRuleException("请提供一级分类的数据版本。");
}
