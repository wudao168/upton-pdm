using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Infrastructure;

public sealed partial class U9OpenApiClient
{
    // 仅通过 CommonEntity 读取料品及主 BOM 的直接子件，不下钻整份明细，也不生成写入请求。
    public async Task<HistoricalBomSnapshot> ReadHistoricalHeadersAsync(U9AuthenticationRequest auth,
        IReadOnlyList<string> projects, CancellationToken ct)
    {
        var session = await OpenHistoryReadAsync(auth, projects, ct);
        var items = await ReadHistoricalItemsAsync(auth, projects, session, ct);
        var masters = items.Where(i => i.U9CategoryCode is "0301" or "0302").Select(i => i.U9ItemCode!).Distinct().ToArray();
        var edges = new List<HistoricalBomEdge>();
        foreach (var codes in masters.Chunk(HistoricalBomService.BatchSize))
        {
            var components = await QueryProcurementEntityPagesAsync(auth.BaseUrl, session, "UFIDA.U9.CBO.MFG.BOM.BOMComponent",
                ["ID", "BOMMaster.ID", "BOMMaster.ItemMaster.Code", "BOMMaster.BOMVersionCode", "BOMMaster.Status",
                 "BOMMaster.Org.Code", "ItemMaster.Code", "IsEffective"],
                [new { Field = "BOMMaster.Org.Code", Operator = "eq", Value = auth.OrganizationCode },
                 new { Field = "BOMMaster.ItemMaster.Code", Operator = "in", Value = string.Join(',', codes) },
                 new { Field = "BOMMaster.BOMVersionCode", Operator = "eq", Value = "A1" }], ct);
            foreach (var row in components)
            {
                var master = EntityText(row, "BOMMaster.ItemMaster.Code");
                if (EntityText(row, "BOMMaster.Org.Code") != auth.OrganizationCode || !codes.Contains(master)
                    || EntityText(row, "BOMMaster.BOMVersionCode") != "A1" || string.IsNullOrWhiteSpace(EntityText(row, "BOMMaster.ID")))
                    throw new PdmRuleException("U9C 返回的 BOM 组织、母件或版本不一致。");
                if (EntityText(row, "IsEffective") is "True" or "true" or "1")
                    edges.Add(new(master!, EntityText(row, "BOMMaster.ID")!, EntityText(row, "ItemMaster.Code") ?? "",
                        EntityText(row, "BOMMaster.Status") is "已核准" or "2"));
            }
        }
        return new(items, edges);
    }

    public async Task<IReadOnlyList<U9ItemReference>> ReadHistoricalHeaderItemsAsync(U9AuthenticationRequest auth,
        IReadOnlyList<string> projects, CancellationToken ct) =>
        await ReadHistoricalItemsAsync(auth, projects, await OpenHistoryReadAsync(auth, projects, ct), ct);

    private async Task<ProcurementReadSession> OpenHistoryReadAsync(U9AuthenticationRequest auth,
        IReadOnlyList<string> projects, CancellationToken ct)
    {
        if (projects.Count is < 1 or > HistoricalBomService.BatchSize || projects.Any(p => !HistoricalBomService.ValidKey(p)))
            throw new PdmRuleException("历史项目号或本次查询数量不正确。");
        async Task<string> Login(CancellationToken token) => (await AuthenticateAsync(auth, token)).Token;
        return new(await Login(ct), Login);
    }

    private async Task<IReadOnlyList<U9ItemReference>> ReadHistoricalItemsAsync(U9AuthenticationRequest auth,
        IReadOnlyList<string> projects, ProcurementReadSession session, CancellationToken ct)
    {
        var rows = await QueryProcurementEntityPagesAsync(auth.BaseUrl, session, "UFIDA.U9.CBO.SCM.Item.ItemMaster",
            ["ID", "Code", "Org.Code", "Name", "SPECS", "MainItemCategory.Code", "InventoryUOM.Code", "Effective.IsEffective", "Description"],
            [new { Field = "Org.Code", Operator = "eq", Value = auth.OrganizationCode },
             new { Field = "SPECS", Operator = "in", Value = string.Join(',', projects) }], ct);
        var allowed = projects.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var items = new List<U9ItemReference>();
        foreach (var row in rows)
        {
            var spec = EntityText(row, "SPECS")?.Trim();
            if (EntityText(row, "Org.Code") != auth.OrganizationCode || spec is null || !allowed.Contains(spec))
                throw new PdmRuleException("U9C 返回了所选公司或项目以外的料品。");
            var category = EntityText(row, "MainItemCategory.Code");
            if (category is not ("0301" or "0302" or "0201")) continue;
            var code = EntityText(row, "Code")?.Trim();
            // 合集按发布范围筛选后由 MatchSource 校验，主料号参与下一次查询，必须先校验。
            if (category != "0201" && (code is null || !HistoricalBomService.ValidKey(code)))
                throw new PdmRuleException("U9C 主料号格式异常。");
            items.Add(new(EntityText(row, "ID"), code, EntityText(row, "Name")?.Trim(), spec, category,
                U9UnitCode: EntityText(row, "InventoryUOM.Code"), U9Description: EntityText(row, "Description"))
            {
                CreationAttributes = new Dictionary<string, string?> { ["Effective.IsEffective"] = EntityText(row, "Effective.IsEffective") }
            });
        }
        return items;
    }
}
