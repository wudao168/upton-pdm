using System.Text.Json;
using Dapper;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Infrastructure;

internal static class HistoricalBomWriteTarget
{
    public static bool Matches(HistoricalBomOrigin? origin, string code, string enterprise, string organization,
        string mother, string version, IReadOnlySet<string> codes) =>
        origin is { IsRestricted: true } && origin.Enterprise == enterprise && origin.Organization == organization
        && origin.Mother.Equals(mother, StringComparison.OrdinalIgnoreCase) && origin.Version == version
        && (codes.Contains(origin.Code) || codes.Contains(code.Trim()));
}

public sealed partial class MySqlPdmRepository : IHistoricalBomWriteRestrictions
{
    public async Task<bool> ContainsRestrictedComponentsAsync(string enterprise, string organization, string mother,
        string version, IReadOnlySet<string> codes, CancellationToken ct)
    {
        // 一个母件可有多次增量同步或撤销。按批次锁定来源项目，检查仍保存在工作行的限制；
        // 工作行使用默认 JSON 命名，批次使用 Web JSON 命名。只返回是否冲突，不向调用人暴露项目资料。
        await using var db = await OpenAsync(ct);
        var rows = await db.QueryAsync<(string Code, string State)>(new CommandDefinition(
            """
            SELECT b.drawing_number,b.source_quantity_state_json
            FROM (SELECT DISTINCT company_id,project_id,bom_kind FROM bom_history_detail_batch
                  WHERE mother_code=@mother) h
            JOIN project p ON p.id=h.project_id AND p.organization_id=h.company_id
            JOIN bom_item b ON b.project_id=h.project_id AND b.bom_kind=h.bom_kind
            WHERE b.source_quantity_state_json IS NOT NULL
              AND JSON_UNQUOTE(JSON_EXTRACT(b.source_quantity_state_json,'$.History.Enterprise'))=@enterprise
              AND JSON_UNQUOTE(JSON_EXTRACT(b.source_quantity_state_json,'$.History.Organization'))=@organization
              AND JSON_CONTAINS_PATH(b.source_quantity_state_json,'one','$.History.IsArchived','$.History.IsPhantomPart')
            """, new { mother, enterprise, organization }, cancellationToken: ct));
        return rows.Any(row => HistoricalBomWriteTarget.Matches(
            JsonSerializer.Deserialize<BomSourceQuantityState>(row.State)?.History, row.Code,
            enterprise, organization, mother, version, codes));
    }
}

public sealed partial class InMemoryPdmRepository : IHistoricalBomWriteRestrictions
{
    public Task<bool> ContainsRestrictedComponentsAsync(string enterprise, string organization, string mother,
        string version, IReadOnlySet<string> codes, CancellationToken ct)
    {
        lock (gate)
        {
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(bomItems.Any(row => HistoricalBomWriteTarget.Matches(row.HistoricalOrigin,
                row.DrawingNumber, enterprise, organization, mother, version, codes)));
        }
    }
}
