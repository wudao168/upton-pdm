using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

public sealed class MaterialValidationLinkService(IPdmRepository permissions, IMaterialRepository materials,
    IStandardLibraryRepository standards, IValidationPlanRepository plans)
{
    private IMaterialValidationRepository Links => (IMaterialValidationRepository)plans;

    private async Task<(Guid Company, bool CanManage)> AccessAsync(Guid id, string actor, UserRole role, CancellationToken ct)
    {
        var company = TenantContext.CompanyId ?? throw new UnauthorizedAccessException("请先选择所属公司。");
        var view = await permissions.HasUserPermissionAsync(actor,role,PermissionCodes.MaterialView,ct);
        if (!view && !(await permissions.HasUserPermissionAsync(actor,role,PermissionCodes.StandardLibraryView,ct)
            && (await standards.ListMembershipsAsync(ct)).Any(m => m.MaterialId == id)))
            throw new UnauthorizedAccessException("没有查看该料品验证关联的权限。");
        var material = await materials.FindMaterialAsync(id,ct) ?? throw new PdmNotFoundException("料品不存在。");
        return (company, view && !material.IsArchived && await permissions.HasUserPermissionAsync(actor,role,PermissionCodes.MaterialValidationManage,ct));
    }

    public async Task<MaterialValidationLinks> ReadAsync(Guid id, string actor, UserRole role, CancellationToken ct)
    {
        var (company, canManage) = await AccessAsync(id,actor,role,ct);
        var selected = (await Links.ReadLinksAsync(company,id,ct)).ToHashSet();
        var catalog = await plans.ListCatalogAsync(true,ct);
        var active = catalog.Categories.Where(c => c.IsActive).Select(c => c.Id).ToHashSet();
        var visible = catalog.Items.Where(i => selected.Contains(i.Id) || canManage && i.IsActive && active.Contains(i.CategoryId)).ToArray();
        var categories = visible.Select(i => i.CategoryId).ToHashSet();
        return new(selected.ToArray(),new(catalog.Categories.Where(c => categories.Contains(c.Id)).ToArray(),visible),canManage);
    }

    public async Task<MaterialValidationLinks> SaveAsync(Guid id, IReadOnlyList<Guid> expected, IReadOnlyList<Guid> selected,
        string actor, UserRole role, CancellationToken ct)
    {
        var (company, canManage) = await AccessAsync(id,actor,role,ct);
        if (!canManage) throw new UnauthorizedAccessException("当前账号无法维护该料品的验证关联。");
        await Links.SetLinksAsync(company,id,expected,selected.Distinct().ToArray(),actor,ct);
        return await ReadAsync(id,actor,role,ct);
    }
}
