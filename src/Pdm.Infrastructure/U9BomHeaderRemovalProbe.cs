using System.Text.Json;
using Upton.Pdm.Application;

namespace Upton.Pdm.Infrastructure;

public sealed partial class U9OpenApiClient
{
    private const int MaxConcurrentRemovalReads = 3;

    // 仅通过已知的只读接口查证，先核实当前组织的内部 ID，不能把另一个组织的同号料品当成目标。
    public async Task<U9BomHeaderReferences> QueryBomHeaderReferencesAsync(string baseUrl, string token,
        string organizationCode, string itemCode, string? itemId, CancellationToken ct, string? mappedItemId = null)
    {
        ct.ThrowIfCancellationRequested();
        organizationCode = Required(organizationCode, "组织编码");
        itemCode = Required(itemCode, "料号");
        const string itemEntity = "UFIDA.U9.CBO.SCM.Item.ItemMaster";
        var identity = await ReadScopedAsync("料品身份", itemEntity, "Org.Code", "Code", itemCode);
        if (!string.IsNullOrEmpty(mappedItemId) && (!long.TryParse(mappedItemId, out var id) || id <= 0 ||
            itemId is not null && mappedItemId != itemId))
            throw new PdmRuleException("U9C 原始料品标识无效或与当前查询结果不符，请核对后重试。");
        if (itemId is null && identity.Count == 0)
        {
            // 按原编码未命中时，必须排除同一内部标识在 U9C 改码后仍存在的情况。
            if (!string.IsNullOrEmpty(mappedItemId) &&
                (await ReadScopedAsync("原始料品标识", itemEntity, "Org.Code", "ID", mappedItemId, "Code")).Count > 0)
                throw new PdmRuleException("U9C 原始料品标识仍存在，料号可能已变更，请先核对后再操作。");
            return new([]);
        }
        if (itemId is null || identity.Count != 1 || EntityText(identity[0], "ID") != itemId)
            throw new PdmRuleException("U9C 料号、组织或内部标识与查询结果不一致，请重新核对后再操作。");

        // 这里不限定 A1、已核准、有效期或业务日期。历史单据、停用的上级 BOM 也属于引用。
        var reads = new List<Func<Task<string?>>>
        {
            ReadMotherAsync,
            ReadParentsAsync,
            ReadStockAsync
        };
        foreach (var entity in ProcurementEntities) reads.Add(() => ReadDocumentsAsync(entity));

        var references = new List<string>();
        foreach (var batch in reads.Chunk(MaxConcurrentRemovalReads))
        {
            ct.ThrowIfCancellationRequested();
            var entries = await Task.WhenAll(batch.Select(read => read()));
            references.AddRange(entries.OfType<string>());
        }
        return new(references);

        async Task<IReadOnlyList<JsonElement>> ReadScopedAsync(string label, string entity,
            string orgField, string itemField, string expected, params string[] otherFields)
        {
            IReadOnlyList<JsonElement> rows;
            try
            {
                string[] fields = ["ID", orgField, itemField, ..otherFields];
                rows = await QueryProcurementEntityPagesAsync(baseUrl, token, entity, fields.Distinct().ToArray(),
                    [new { Field = orgField, Operator = "eq", Value = organizationCode },
                     new { Field = itemField, Operator = "eq", Value = expected }], ct);
            }
            catch (Exception error) when (error is PdmRuleException or HttpRequestException or JsonException or OperationCanceledException
                && !ct.IsCancellationRequested)
            {
                System.Diagnostics.Trace.TraceError("U9C 删除预检 {0}：{1}", label, error);
                throw new PdmRuleException($"U9C {label}未能完整核对，请检查组织、连接和查询权限后重试。");
            }
            if (rows.Any(row => EntityText(row, orgField) != organizationCode || EntityText(row, itemField) != expected))
                throw new PdmRuleException($"U9C {label}返回的组织或料号与本次核对不一致，已阻止删除。");
            return rows;
        }

        async Task<string?> ReadMotherAsync()
        {
            var payload = U9BomQueryService.BuildPayload(organizationCode, itemCode);
            var result = await QueryBomsCoreAsync(baseUrl, U9BomContract.QueryPath, token, payload, true, ct);
            if (result.Boms.Any(b => b.OrganizationCode != organizationCode || b.ItemCode != itemCode
                || (b.ItemId is not null && b.ItemId != itemId) || string.IsNullOrWhiteSpace(b.BomVersionCode)))
                throw new PdmRuleException("U9C 母件 BOM 的组织、料号或版本无法确认，已阻止删除。");
            return Summarize("母件 BOM", result.Boms.Select(b => b.BomVersionCode!));
        }

        async Task<string?> ReadParentsAsync()
        {
            var rows = await ReadScopedAsync("上级 BOM", "UFIDA.U9.CBO.MFG.BOM.BOMComponent",
                "BOMMaster.Org.Code", "ItemMaster.Code", itemCode, "BOMMaster.ItemMaster.Code", "BOMMaster.BOMVersionCode");
            return Summarize("上级 BOM", rows.Select(r =>
                $"{Required(EntityText(r, "BOMMaster.ItemMaster.Code"), "上级料号")}（{Required(EntityText(r, "BOMMaster.BOMVersionCode"), "上级 BOM 版本")}）"));
        }

        async Task<string?> ReadStockAsync()
        {
            var result = await QueryInventoryCoreAsync(baseUrl, U9MaterialContract.InventoryQueryPath,
                token, organizationCode, itemCode, true, ct);
            if (result.Rows.Any(r => r.OrganizationCode != organizationCode || r.MaterialCode != itemCode))
                throw new PdmRuleException("U9C 库存的组织或料号与本次核对不一致，已阻止删除。");
            // 数量已归零也可能存在库存业务记录，保留仓库明细作为阻止依据。
            return Summarize("库存记录", result.Rows.Select(r => r.WarehouseName));
        }

        async Task<string?> ReadDocumentsAsync(ProcurementEntity spec)
        {
            var label = spec.Kind switch
            {
                "PR" => "请购单", "PO" => "采购订单", "RCV" => "收货单",
                "ISSUE" => "生产领料单", "MISC" => "杂发单", "TRANSFER" => "调拨单", _ => "业务单据"
            };
            var docField = spec.Header + ".DocNo";
            var rows = await ReadScopedAsync(label, spec.Entity, spec.Header + ".Org.Code", spec.Item, itemCode, docField);
            return Summarize(label, rows.Select(r => Required(EntityText(r, docField), label + "号")));
        }

        static string? Summarize(string label, IEnumerable<string> values)
        {
            var entries = values.Distinct().Order(StringComparer.Ordinal).ToArray();
            return entries.Length == 0 ? null
                : $"U9C {label}（共 {entries.Length} 项）{string.Join("、", entries.Take(3))}{(entries.Length > 3 ? "等" : "")}";
        }
    }

    private static void RequireRemovalData(JsonElement root, string label)
    {
        if (ReadInt(root, "ResCode") != 0 || ReadBool(root, "Success") == false ||
            !TryGet(root, "Data", out var data) || data.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined ||
            data.ValueKind == JsonValueKind.String && string.IsNullOrWhiteSpace(data.GetString()))
            throw new PdmRuleException($"U9C {label}查询未返回有效明细，无法确认是否存在引用，已阻止删除。");
    }
}
