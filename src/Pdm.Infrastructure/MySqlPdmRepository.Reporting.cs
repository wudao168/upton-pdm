using System.Text.Json;
using Dapper;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;
namespace Upton.Pdm.Infrastructure;
public sealed partial class MySqlPdmRepository
{
    public async Task<IReadOnlyList<ReportDrawingVersion>> ListReportDrawingVersionsAsync(IReadOnlyCollection<Guid> projectIds, CancellationToken ct)
    {
        if (projectIds.Count == 0) return [];
        await using var connection = await OpenAsync(ct);
        var rows = await connection.QueryAsync<ReportDrawingVersionRow>(new CommandDefinition("""
            SELECT d.project_id,d.id AS DocumentId,d.drawing_number AS Name,v.revision_label AS Revision,p.id AS PackageId,
                   p.published_at,p.change_reason_selections_json AS ReasonsJson
            FROM release_package p
            STRAIGHT_JOIN document_version v ON v.release_package_id=p.id
            STRAIGHT_JOIN document d ON d.id=v.document_id
            STRAIGHT_JOIN project project ON project.id=d.project_id
            WHERE d.project_id IN @ProjectIds AND d.kind='Drawing' AND v.version_status='Released'
              AND p.published_at IS NOT NULL
              AND (@CompanyId IS NULL OR project.organization_id=@CompanyId)
            """, new { ProjectIds = projectIds, CompanyId = TenantContext.CompanyId }, cancellationToken: ct));
        var reasonsByPackage = new Dictionary<Guid, IReadOnlyList<ReleaseChangeReasonSelection>>();
        return rows.Select(row =>
        {
            if (!reasonsByPackage.TryGetValue(row.PackageId, out var reasons))
                reasonsByPackage[row.PackageId] = reasons = string.IsNullOrWhiteSpace(row.ReasonsJson) ? []
                    : JsonSerializer.Deserialize<List<ReleaseChangeReasonSelection>>(row.ReasonsJson, jsonOptions) ?? [];
            return new ReportDrawingVersion(row.ProjectId, row.DocumentId, row.Name, row.Revision,
                new DateTimeOffset(DateTime.SpecifyKind(row.PublishedAt, DateTimeKind.Utc)), reasons);
        }).ToArray();
    }
    private sealed class ReportDrawingVersionRow
    {
        public Guid ProjectId { get; init; }
        public Guid DocumentId { get; init; }
        public Guid PackageId { get; init; }
        public string Name { get; init; } = "";
        public string Revision { get; init; } = "";
        public DateTime PublishedAt { get; init; }
        public string? ReasonsJson { get; init; }
    }
}
