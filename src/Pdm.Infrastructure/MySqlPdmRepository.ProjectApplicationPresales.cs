using System.Text.Json;
using System.Text.Json.Nodes;
using Dapper;
using MySqlConnector;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Infrastructure;

public sealed partial class MySqlPdmRepository
{
    private const string PresalesUploads = "SELECT company_id, applicant, application_id, payload_json FROM project_application_presales_upload";

    public async Task<ProjectApplicationPresalesUpload?> FindPresalesUploadAsync(Guid id, Guid companyId, string applicant, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct);
        var row = await connection.QuerySingleOrDefaultAsync<PresalesUploadRow>(new CommandDefinition(
            PresalesUploads + " WHERE id=@id AND company_id=@companyId AND applicant=@applicant",
            new { id, companyId, applicant }, cancellationToken: ct));
        return row is null ? null : MapPresalesUpload(row);
    }

    public async Task SavePresalesUploadAsync(ProjectApplicationPresalesUpload upload, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct);
        var payload = JsonSerializer.SerializeToNode(upload.File, jsonOptions)!.AsObject();
        if (upload.StagedForApplication is Guid scope) payload["stagedForApplication"] = scope.ToString("D");
        if (upload.UploadedBy is { } actor) payload["uploadedBy"] = actor;
        await connection.ExecuteAsync(new CommandDefinition(
            "INSERT INTO project_application_presales_upload(id,company_id,applicant,uploaded_at,payload_json) VALUES(@Id,@CompanyId,@Applicant,@UploadedAt,@Payload)",
            new { Id = upload.File.VersionId, upload.CompanyId, upload.Applicant, UploadedAt = upload.File.StoredAt.UtcDateTime, Payload = payload.ToJsonString(jsonOptions) },
            cancellationToken: ct));
    }

    public async Task<bool> RemoveUnboundPresalesUploadAsync(Guid id, Guid companyId, string applicant, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct);
        return await connection.ExecuteAsync(new CommandDefinition(
            "DELETE FROM project_application_presales_upload WHERE id=@id AND company_id=@companyId AND applicant=@applicant AND application_id IS NULL",
            new { id, companyId, applicant }, cancellationToken: ct)) != 0;
    }

    private async Task<ProjectApplicationPresalesUpload[]> LockPresalesUploadsAsync(MySqlConnection connection, MySqlTransaction transaction,
        ProjectApplication application, IReadOnlyList<Guid> ids, CancellationToken ct)
    {
        if (ids.Count == 0) return [];
        var rows = await connection.QueryAsync<PresalesUploadRow>(new CommandDefinition(
            PresalesUploads + " WHERE id IN @Ids AND company_id=@CompanyId AND applicant=@Applicant ORDER BY id FOR UPDATE",
            new { Ids = ids, application.CompanyId, application.Applicant }, transaction, cancellationToken: ct));
        return ProjectApplicationPresales.Resolve(application, ids, rows.Select(MapPresalesUpload));
    }

    private async Task ArchiveApplicationPresalesAsync(MySqlConnection connection, MySqlTransaction transaction,
        ProjectApplication application, Project project, CancellationToken ct)
    {
        if (application.PresalesFiles.Count == 0) return;
        var uploads = await LockPresalesUploadsAsync(connection, transaction, application, application.PresalesFiles.Select(file => file.Id).ToArray(), ct);
        await EnsureProjectFolderTreeAsync(connection, transaction, project.Id, ct);
        await WriteApplicationPresalesFilesAsync(connection, transaction, application, project.Id, uploads, application.Applicant, ct);
    }

    private async Task WriteApplicationPresalesFilesAsync(MySqlConnection connection, MySqlTransaction transaction,
        ProjectApplication application, Guid projectId, ProjectApplicationPresalesUpload[] uploads, string actor, CancellationToken ct,
        bool isSupplement = false)
    {
        var folderId = await connection.ExecuteScalarAsync<Guid?>(new CommandDefinition(
            "SELECT id FROM project_folder WHERE root_project_id=@ProjectId AND template_key=@TemplateKey AND is_system=1",
            new { ProjectId = projectId, TemplateKey = ProjectApplicationPresales.FolderKey }, transaction, cancellationToken: ct))
            ?? throw new PdmRuleException("主项目缺少售前资料目录，请检查标准目录模板后重试。");
        var files = projectFileRepository ?? throw new InvalidOperationException("未配置项目文件仓储。");
        if (isSupplement && uploads.Any(upload => upload.StagedForApplication != application.Id))
            throw new PdmConflictException("请从本申请的补件入口重新上传。");
        var archive = isSupplement ? ProjectApplicationPresales.ArchiveFiles(uploads, projectId, folderId)
            : ProjectApplicationPresales.ToProjectFiles(application, uploads, projectId, folderId);
        var comment = $"立项申请 {application.Number} {(isSupplement ? "补充资料" : "自动归档")}";
        foreach (var file in archive)
            await files.AddVersionInTransactionAsync(connection, transaction, file, actor, comment, ct);
    }

    private ProjectApplicationPresalesUpload MapPresalesUpload(PresalesUploadRow row)
    {
        using var json = JsonDocument.Parse(row.PayloadJson);
        var payload = json.RootElement;
        return new(row.CompanyId, row.Applicant, payload.Deserialize<StoredProjectFileUpload>(jsonOptions)!, row.ApplicationId,
            payload.TryGetProperty("stagedForApplication", out var scope) && scope.TryGetGuid(out var id) ? id : null,
            payload.TryGetProperty("uploadedBy", out var actor) ? actor.GetString() : null);
    }

    private sealed class PresalesUploadRow
    {
        public Guid CompanyId { get; init; }
        public string Applicant { get; init; } = "";
        public Guid? ApplicationId { get; init; }
        public string PayloadJson { get; init; } = "";
    }
}
