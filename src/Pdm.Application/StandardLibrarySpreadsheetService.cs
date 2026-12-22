using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

public sealed class StandardLibrarySpreadsheetService(
    IStandardLibraryRepository library, IMaterialRepository materials, IPdmRepository permissions,
    StandardLibraryImportService erp, TimeProvider clock)
{
    public sealed record PreparedRow(StandardLibrarySpreadsheetResultRow Preview, PdmMaterial? Material = null,
        StandardLibraryCategory? Category = null, bool CreateMaster = false);
    public sealed record Batch(Guid Id, IReadOnlyList<PreparedRow> Rows);

    public async Task RequireManageAsync(string actor, UserRole role, CancellationToken ct)
    {
        if (!await permissions.HasUserPermissionAsync(actor, role, PermissionCodes.StandardLibraryManage, ct))
            throw new UnauthorizedAccessException("当前角色没有标准物料导入权限。");
    }

    public async Task<Batch> PreviewAsync(IReadOnlyList<StandardLibrarySpreadsheetRow> rows, string actor, UserRole role, CancellationToken ct)
    {
        await RequireManageAsync(actor, role, ct);
        var canEditAdvice = await permissions.HasUserPermissionAsync(actor, role, PermissionCodes.MaterialManage, ct);
        var categories = await library.ListCategoriesAsync(false, ct);
        var uncategorized = categories.FirstOrDefault(StandardLibraryDefaults.IsUncategorized)
            ?? throw new PdmRuleException("未分类目录尚未初始化。");
        var duplicates = rows.GroupBy(row => row.MaterialCode, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() > 1).Select(group => group.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var inputs = rows.Select(row =>
        {
            var error = Validate(row, duplicates, canEditAdvice);
            var category = error is null && row.Category.Length > 0 ? ResolveCategory(categories, row.Category) : null;
            if (error is null && row.Category.Length > 0 && category is null)
                error = "分类路径不存在、已停用或不唯一，请核对标准分类。";
            return (Row: row, Category: category, Error: error);
        }).ToArray();
        var codes = inputs.Where(input => input.Error is null).Select(input => input.Row.MaterialCode).ToArray();
        var existing = (await materials.FindMaterialsByCodesAsync(codes, ct)).ToDictionary(material => material.MaterialCode, StringComparer.OrdinalIgnoreCase);
        var missing = codes.Where(code => !existing.ContainsKey(code)).ToArray();
        var erpRows = new Dictionary<string, U9MaterialReadRow>(StringComparer.OrdinalIgnoreCase);
        IReadOnlyList<MaterialCategory> erpCategories = [];
        if (missing.Length > 0)
        {
            try
            {
                foreach (var erpRow in await erp.ReadForSynchronizationAsync(missing, ct)) erpRows.Add(erpRow.Code, erpRow);
                erpCategories = await materials.ListCategoriesAsync(true, ct);
            }
            catch (PdmRuleException error)
            {
                foreach (var code in missing) erpRows[code] = new(code, null, error.Message);
            }
        }

        var members = (await library.ListMembershipsAsync(ct)).ToLookup(link => link.MaterialId);
        var notes = await library.ListMaterialNotesAsync(existing.Values.Select(material => material.Id).ToArray(), ct);
        var prepared = new List<PreparedRow>();
        foreach (var input in inputs)
        {
            var row = input.Row;
            if (input.Error is not null)
            {
                prepared.Add(new(new(row, "Failed", input.Error)));
                continue;
            }
            try
            {
                var material = existing.GetValueOrDefault(row.MaterialCode);
                var createMaster = material is null;
                if (material is null)
                {
                    var erpRow = erpRows[row.MaterialCode];
                    if (erpRow.Item is not { } item) throw new PdmRuleException(erpRow.Error ?? "ERP料品读取失败。");
                    material = StandardLibraryImportService.BuildErpMaterial(row.MaterialCode, item, erpCategories, actor, clock.GetUtcNow());
                }
                StandardLibrarySpreadsheetRules.RequireEligible(material);
                AssertMatched(row, material);
                var links = members[material.Id].ToArray();
                var target = input.Category ?? (links.Length == 0 ? uncategorized : null);
                if (target is not null && StandardLibraryDefaults.IsUncategorized(target)
                    && links.Any(link => link.CategoryId != uncategorized.Id))
                    throw new PdmRuleException("已归类的料品不能通过导入退回未分类。");
                var addsCategory = target is not null && links.All(link => link.CategoryId != target.Id);
                var editsRemark = row.Remark.Length > 0 && row.Remark != notes.GetValueOrDefault(material.Id);
                var editsAdvice = row.SelectionAdvice.Length > 0 && row.SelectionAdvice != material.SelectionAdvice;
                var status = links.Length == 0 ? "New" : addsCategory || editsRemark || editsAdvice ? "Update" : "Unchanged";
                var changes = new List<string>();
                if (addsCategory) changes.Add($"加入「{(row.Category.Length > 0 ? row.Category : uncategorized.Name)}」");
                if (editsRemark) changes.Add("保存标准库备注");
                if (editsAdvice) changes.Add("保存选型建议");
                var displayRow = row with { Name = material.Name, Model = material.Specification ?? "", Brand = material.Brand ?? "" };
                prepared.Add(new(new(displayRow, status, changes.Count == 0 ? "与已有资料一致。" : string.Join("，", changes) + "。"),
                    material, target, createMaster));
            }
            catch (PdmRuleException error)
            {
                prepared.Add(new(new(row, "Failed", error.Message)));
            }
        }
        return new(Guid.NewGuid(), prepared);
    }

    public async Task<IReadOnlyList<StandardLibrarySpreadsheetResultRow>> CommitAsync(Batch batch, string actor, UserRole role, CancellationToken ct)
    {
        await RequireManageAsync(actor, role, ct);
        var canEditAdvice = await permissions.HasUserPermissionAsync(actor, role, PermissionCodes.MaterialManage, ct);
        var categories = await library.ListCategoriesAsync(false, ct);
        var result = new List<StandardLibrarySpreadsheetResultRow>();
        foreach (var plan in batch.Rows)
        {
            ct.ThrowIfCancellationRequested();
            if (plan.Material is null || plan.Preview.Status == "Unchanged")
            {
                result.Add(plan.Preview);
                continue;
            }
            try
            {
                var row = plan.Preview.Input;
                if (row.SelectionAdvice.Length > 0 && !canEditAdvice)
                    throw new PdmRuleException("当前账号没有维护选型建议的权限。");
                if (plan.Category is { } category && !categories.Any(value => value.Id == category.Id && value.RowVersion == category.RowVersion))
                    throw new PdmRuleException("分类已调整，请重新预览。");
                if (row.Category.Length > 0 && ResolveCategory(categories, row.Category)?.Id != plan.Category?.Id)
                    throw new PdmRuleException("分类路径已调整，请重新预览。");
                await library.ApplySpreadsheetRowAsync(new(plan.Material, plan.Category, Optional(row.Remark),
                    Optional(row.SelectionAdvice), actor, clock.GetUtcNow(), plan.CreateMaster), ct);
                result.Add(plan.Preview with { Status = "Saved" });
            }
            catch (PdmConflictException error) { result.Add(plan.Preview with { Status = "Failed", Message = error.Message }); }
            catch (PdmRuleException error) { result.Add(plan.Preview with { Status = "Failed", Message = error.Message }); }
        }
        await permissions.AppendAuditAsync(new(Guid.NewGuid(), clock.GetUtcNow(), actor, "standard-library.excel-import",
            nameof(PdmMaterial), batch.Id.ToString(),
            $"Excel标准物料导入：保存{result.Count(row => row.Status == "Saved")}行，失败{result.Count(row => row.Status == "Failed")}行。"), ct);
        return result;
    }

    private static string? Validate(StandardLibrarySpreadsheetRow row, HashSet<string> duplicates, bool canEditAdvice)
    {
        if (row.FileError is not null) return row.FileError;
        if (row.MaterialCode.Length is < 1 or > 100 || row.MaterialCode.Any(char.IsControl)) return "料号必填，最多100个字符。";
        if (duplicates.Contains(row.MaterialCode)) return "Excel中存在重复料号，请合并后重新导入。";
        if (row.Category.Length > 1100 || row.Name.Length > 300 || row.Model.Length > 500 || row.Brand.Length > 300
            || row.Remark.Length > 2000 || row.SelectionAdvice.Length > 1000) return "字段超过允许长度，请缩短内容后重试。";
        if (row.SelectionAdvice.Length > 0 && !canEditAdvice) return "当前账号没有维护选型建议的权限。";
        return null;
    }

    private static StandardLibraryCategory? ResolveCategory(IReadOnlyList<StandardLibraryCategory> categories, string path)
    {
        var names = path.Split(['/','／'], StringSplitOptions.TrimEntries);
        if (names.Length > 10 || names.Any(string.IsNullOrEmpty)) return null;
        Guid? parent = null;
        StandardLibraryCategory? result = null;
        foreach (var name in names)
        {
            var matches = categories.Where(category => category.ParentId == parent
                && category.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
            if (matches.Length != 1) return null;
            result = matches[0];
            parent = result.Id;
        }
        return result;
    }

    private static void AssertMatched(StandardLibrarySpreadsheetRow row, PdmMaterial material)
    {
        var mismatches = new[] { ("名称", row.Name, material.Name), ("型号", row.Model, material.Specification), ("品牌", row.Brand, material.Brand) }
            .Where(field => field.Item2.Length > 0 && !string.Equals(field.Item2, field.Item3?.Trim(), StringComparison.OrdinalIgnoreCase))
            .Select(field => field.Item1).ToArray();
        if (mismatches.Length > 0)
            throw new PdmRuleException($"Excel中的{string.Join("、", mismatches)}与该料号的主档资料不一致，请核对。");
    }

    private static string? Optional(string value) => value.Length == 0 ? null : value;
}
