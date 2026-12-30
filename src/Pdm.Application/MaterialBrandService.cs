using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

public sealed record MaterialBrand(Guid Id, string Name, bool IsActive, long RowVersion, IReadOnlyList<string> PreviousNames);
public sealed record MaterialBrandSelection(string? Name, bool NeedsApproval);

public interface IMaterialBrandRepository
{
    Task<IReadOnlyList<MaterialBrand>> ListAsync(CancellationToken ct);
    Task<MaterialBrand> SaveAsync(MaterialBrand brand, long? expectedVersion, CancellationToken ct);
    Task<MaterialBrand?> FindAsync(string name, CancellationToken ct);
}

public sealed class MaterialBrandService(IMaterialBrandRepository brands, IPdmRepository pdm, TimeProvider clock)
{
    public async Task<IReadOnlyList<MaterialBrand>> ListAsync(string actor, UserRole role, CancellationToken ct)
    {
        if (!await pdm.HasUserPermissionAsync(actor, role, PermissionCodes.MaterialView, ct)
            && !await pdm.HasUserPermissionAsync(actor, role, PermissionCodes.MaterialManage, ct)
            && !await pdm.HasUserPermissionAsync(actor, role, PermissionCodes.MaterialApply, ct)
            && !await pdm.HasUserPermissionAsync(actor, role, PermissionCodes.BomEdit, ct)
            && !await pdm.HasUserPermissionAsync(actor, role, PermissionCodes.StandardLibraryView, ct)
            && !await pdm.HasUserPermissionAsync(actor, role, PermissionCodes.StandardLibraryManage, ct))
            throw new UnauthorizedAccessException("当前账号没有品牌库查看权限。");
        return await brands.ListAsync(ct);
    }

    public async Task<MaterialBrand> SaveAsync(Guid? id, string name, bool active, long? version, string actor, UserRole role, CancellationToken ct)
    {
        if (!await pdm.HasUserPermissionAsync(actor, role, PermissionCodes.MaterialManage, ct)) throw new UnauthorizedAccessException("当前账号没有品牌库维护权限。");
        name = CanonicalText(name) ?? "";
        if (name.Length is 0 or > 160) throw new PdmRuleException("品牌名称须为1至160个字符。");
        var catalog = await brands.ListAsync(ct);
        var current = id.HasValue ? catalog.FirstOrDefault(brand => brand.Id == id) ?? throw new PdmNotFoundException("品牌不存在，请刷新品牌库。") : null;
        if (current is not null && version is null) throw new PdmRuleException("更新品牌必须提供数据版本，请刷新后重试。");
        if (catalog.Any(brand => brand.Id != id && new[] { brand.Name }.Concat(brand.PreviousNames).Contains(name, StringComparer.OrdinalIgnoreCase)))
            throw new PdmConflictException("品牌名称或曾用名称已存在，请选择已有品牌。");
        var previous = (current?.PreviousNames ?? []).Concat(current is null || current.Name == name ? [] : new[] { current.Name })
            .Where(value => !string.Equals(value, name, StringComparison.OrdinalIgnoreCase)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var saved = await brands.SaveAsync(new(id ?? Guid.NewGuid(), name, active, current?.RowVersion ?? 0, previous), version, ct);
        await pdm.AppendAuditAsync(new(Guid.NewGuid(), clock.GetUtcNow(), actor, "material-brand.save", nameof(MaterialBrand), saved.Id.ToString(), $"{saved.Name} · {(active ? "启用" : "停用")}"), ct);
        return saved;
    }

    public static string? CanonicalText(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim().ToUpperInvariant();

    public async Task<MaterialBrandSelection> ResolveAsync(string? value, string? existing, bool canRequest, CancellationToken ct)
    {
        var text = CanonicalText(value);
        if (text is null) return new(null, false);
        if (text.Length > 160 || text.Any(char.IsControl)) throw new PdmRuleException("品牌名称须为1至160个字符，且不能包含控制符。");
        var brand = await brands.FindAsync(text, ct);
        if (!string.IsNullOrWhiteSpace(existing))
        {
            if (string.Equals(CanonicalText(existing), text, StringComparison.Ordinal))
                return new(existing, brand is null);
            if (brand is not null && (await brands.FindAsync(existing, ct))?.Id == brand.Id)
                return new(existing, false);
        }
        if (brand is { IsActive: true }) return new(brand.Name, false);
        if (brand is not null) throw new PdmRuleException("该品牌已停用，请选择启用的品牌。");
        if (canRequest) return new(text, true);
        throw new PdmRuleException("请选择已启用的品牌。新品牌请随料品草稿提交标准化审核。");
    }

    public async Task<string?> NormalizeAsync(string? value, string? existing, CancellationToken ct) =>
        (await ResolveAsync(value, existing, false, ct)).Name;
}
