using System.Security.Cryptography;
using System.Text.Json;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

public sealed record BomImportDifference(int Sequence, string Code, string Name, decimal? Before,
    decimal? After, string Action, string Detail);

public sealed record BomImportPlan(string Version, string SourceVersion, IReadOnlyList<BomItemInput> Items,
    IReadOnlyList<BomImportDifference> Rows)
{
    public bool HasConflicts => Rows.Any(r => r.Action == "冲突");

    public static void VerifyCurrent(string? expected, IEnumerable<BomItem> existing)
    {
        if (expected is not null && expected != BomSummaryProjection.Fingerprint(existing))
            throw new PdmConflictException("BOM 已被其他操作修改，请刷新后重试。导入时请重新预览。");
    }

    public static BomImportPlan Create(Guid projectId, BomKind kind, IReadOnlyList<BomItem> existing,
        IReadOnlyList<BomItemInput> workbook, IReadOnlySet<string> columns, bool replace)
    {
        var source = BomSummaryProjection.Fingerprint(existing);
        var rows = new List<BomImportDifference>();
        var active = existing.Where(x => !x.IsManuallyExcluded).OrderBy(x => x.Sequence).ToArray();
        var result = active.Select(BomSummaryProjection.Input).ToList();
        var lookup = active.Select((item,index) => (item,index)).ToLookup(x => x.item.DrawingNumber.Trim(), StringComparer.OrdinalIgnoreCase);
        var removed = existing.Where(x => x.IsManuallyExcluded).Select(x => x.DrawingNumber.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var incoming = workbook.ToLookup(x => x.DrawingNumber.Trim(), StringComparer.OrdinalIgnoreCase);
        var protectedIds = active.Where(x => x.Source != "Manual" || x.SourceDocumentId.HasValue || x.CopiedFromBomItemId.HasValue
            || x.IsPendingRemoval || x.EngineeringKitReferenceId.HasValue || x.RelationMainBomItemId.HasValue
            || x.RelationAllocations.Count > 0 || x.EngineeringKitRelationAllocations.Count > 0
            || !string.IsNullOrWhiteSpace(x.InventoryReplacementMaterialCode)).Select(x => x.Id).ToHashSet();
        protectedIds.UnionWith(active.Where(row => row.RelationMainBomItemId.HasValue)
            .Select(row => row.RelationMainBomItemId!.Value));
        if (workbook.Count == 0 || workbook.Any(x => x.Sequence <= 0) || workbook.DistinctBy(x => x.Sequence).Count() != workbook.Count)
            throw new PdmRuleException("请检查 Excel，序号必须是唯一的正整数。");
        foreach (var row in workbook.OrderBy(x => x.Sequence))
        {
            var code = row.DrawingNumber.Trim();
            var candidates = lookup[code].ToArray();
            void Conflict(string message) => rows.Add(new(row.Sequence, code, row.Name, null, row.Quantity, "冲突", message));
            if (row.Quantity <= 0 || string.IsNullOrWhiteSpace(row.Name) || string.IsNullOrWhiteSpace(row.Unit))
            { Conflict("名称、单位须填写，数量须大于零。删除请使用回收站操作。"); continue; }
            if (candidates.Length > 1 || incoming[code].Count() > 1 || (code.Length == 0 && candidates.Length != 0))
            { Conflict("料号为空或有多个来源实例，请在 BOM 中逐行核实。"); continue; }
            if (!U9UnitCatalog.TryNormalizeBomUnit(row.Unit, out var unit))
            { Conflict("计量单位无效，请使用 U9C 单位编码（001–013）或对应单位名称。"); continue; }
            // 原值未变的历史行仍可保留。新行和有改动的行在预览时就给出保存时的计件校验结果。
            bool InvalidQuantity()
            {
                try { U9UnitCatalog.RequireWholeQuantity(row.Quantity, unit, $"物料“{code}”的数量"); }
                catch (PdmRuleException error) { Conflict(error.Message); return true; }
                return false;
            }
            if (candidates.Length == 0)
            {
                if (code.Length == 0 || removed.Contains(code))
                { Conflict("请先补齐料号，或从回收站恢复原行。"); continue; }
                if (InvalidQuantity()) continue;
                result.Add(row with { Id = null, Unit = unit, Sequence = result.Count == 0 ? 1 : result[^1].Sequence + 1 });
                rows.Add(new(row.Sequence, code, row.Name, null, row.Quantity, "新增", "新增人工行"));
                continue;
            }

            var (item, index) = candidates[0];
            var old = result[index];
            string? Field(string header, string? next, string? prior) => columns.Contains(header) ? next : prior;
            var next = old with {
                Quantity = row.Quantity, Name = row.Name.Trim(), Unit = unit,
                Material = Field("材质", row.Material, old.Material), Specification = Field("型号", row.Specification, old.Specification),
                Remark = Field("备注信息", row.Remark, old.Remark), Brand = Field("品牌", row.Brand, old.Brand),
                SurfaceTreatment = Field("表面处理", row.SurfaceTreatment, old.SurfaceTreatment),
                HeatTreatment = Field("热处理", row.HeatTreatment, old.HeatTreatment), Weight = Field("重量", row.Weight, old.Weight),
                IsWearPart = columns.Contains("易损件") ? row.IsWearPart : old.IsWearPart,
                ImpactStage = Field("关键", row.ImpactStage, old.ImpactStage)
            };
            if (next == old) { rows.Add(new(row.Sequence, code, item.Name, item.Quantity, item.Quantity, "保留", "内容相同")); continue; }
            if (protectedIds.Contains(item.Id)) { Conflict("受控来源，请从图档、组合或原业务入口修改。"); continue; }
            if (InvalidQuantity()) continue;
            var changes = new List<string>();
            void Change(string label, object? before, object? after)
            {
                if (!Equals(before,after)) changes.Add($"{label} {before ?? "—"} → {after ?? "—"}");
            }
            Change("名称",old.Name,next.Name); Change("单位",old.Unit,next.Unit); Change("数量",old.Quantity,next.Quantity);
            Change("型号",old.Specification,next.Specification); Change("品牌",old.Brand,next.Brand); Change("备注",old.Remark,next.Remark);
            Change("材质",old.Material,next.Material); Change("表面处理",old.SurfaceTreatment,next.SurfaceTreatment);
            Change("热处理",old.HeatTreatment,next.HeatTreatment); Change("重量",old.Weight,next.Weight);
            Change("易损件",old.IsWearPart ? "是" : "否",next.IsWearPart ? "是" : "否"); Change("关键",old.ImpactStage,next.ImpactStage);
            result[index] = next;
            rows.Add(new(row.Sequence, code, item.Name, item.Quantity, next.Quantity, "修改", string.Join("，",changes)));
        }
        for (var i = 0; i < active.Length; i++)
        {
            var item = active[i];
            // 冲突行仍出现在文件中，不可在替换预览里同时列为缺行删除。
            if (incoming.Contains(item.DrawingNumber.Trim())) continue;
            var action = !replace ? "保留" : protectedIds.Contains(item.Id) ? "冲突" : "删除";
            if (action == "删除") result[i] = result[i] with {Quantity = 0};
            rows.Add(new(item.Sequence,item.DrawingNumber,item.Name,item.Quantity,action == "删除" ? 0 : item.Quantity,action,
                action switch { "删除" => "文件缺行，将移入回收站", "冲突" => "受控来源不可整表移除，请采用合并导入", _ => "文件缺行，保留现有记录" }));
        }
        var version = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { projectId, kind, source, replace, result, rows })));
        return new(version, source, result, rows);
    }
}
