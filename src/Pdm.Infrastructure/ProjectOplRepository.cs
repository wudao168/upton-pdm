using System.Text.Json;
using Dapper;
using Microsoft.Extensions.Options;
using MySqlConnector;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Infrastructure;

public sealed class InMemoryProjectOplRepository(IPdmRepository? projects = null) : IProjectOplRepository
{
    private readonly Dictionary<Guid, OplIssue> records = [];
    private readonly object gate = new();
    public Task<IReadOnlyList<OplIssue>> ListAsync(Guid projectId, CancellationToken ct)
    { lock (gate) return Task.FromResult<IReadOnlyList<OplIssue>>(records.Values.Where(x => x.ProjectId == projectId).ToArray()); }
    public Task<IReadOnlyDictionary<Guid, int>> CountOpenAsync(IReadOnlyCollection<Guid> projectIds, CancellationToken ct)
    {
        lock (gate) return Task.FromResult<IReadOnlyDictionary<Guid, int>>(records.Values
            .Where(issue => projectIds.Contains(issue.ProjectId) && issue.Status is not ("已完成" or "已作废"))
            .GroupBy(issue => issue.ProjectId).ToDictionary(group => group.Key, group => group.Count()));
    }
    public Task<OplIssue> SaveAsync(OplIssue issue, long expectedVersion, CancellationToken ct, UserNotification? assignment = null)
    {
        lock (gate)
        {
            var current = records.GetValueOrDefault(issue.Id);
            if ((current?.RowVersion ?? 0) != expectedVersion) throw new PdmConflictException("问题已被其他人修改，请关闭抽屉并刷新后重试。");
            var saved = issue with { Number = current?.Number ?? NextNumber(issue.ProjectId), RowVersion = expectedVersion + 1 };
            records[saved.Id] = saved;
            if (projects is InMemoryPdmRepository memory) memory.SyncOplAssignment(saved, assignment);
            return Task.FromResult(saved);
        }
    }
    public Task ImportAsync(Guid rootId, IReadOnlyList<OplImportWrite> rows, AuditEntry audit, CancellationToken ct)
    {
        lock (gate)
        {
            ct.ThrowIfCancellationRequested();
            var existing = rows.Count(row => records.ContainsKey(row.Issue.Id));
            if (existing == rows.Count) return Task.CompletedTask;
            if (existing > 0) throw new PdmConflictException("导入记录已变化，请重新预览。");
            var number = NextNumber(rootId);
            foreach (var row in rows)
            {
                var saved = row.Issue with { Number = number++, RowVersion = 1 };
                records.Add(saved.Id, saved);
                if (row.Assignment is not null && projects is InMemoryPdmRepository memory)
                    memory.SyncOplAssignment(saved, row.Assignment);
            }
            return projects?.AppendAuditAsync(audit, CancellationToken.None) ?? Task.CompletedTask;
        }
    }

    private int NextNumber(Guid projectId) => records.Values.Where(x => x.ProjectId == projectId)
        .Select(x => x.Number).DefaultIfEmpty().Max() + 1;

    internal void AddInspectionIssue(OplIssue issue, Action commitProfile)
    {
        lock (gate)
        {
            if (records.ContainsKey(issue.Id)) throw new PdmConflictException("检验问题已存在，请刷新记录后重试。");
            records.Add(issue.Id, issue with { Number = NextNumber(issue.ProjectId), RowVersion = 1 });
            commitProfile();
        }
    }
}
public sealed class MySqlProjectOplRepository(IOptions<PdmDatabaseOptions> options) : IProjectOplRepository
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    public async Task<IReadOnlyList<OplIssue>> ListAsync(Guid projectId, CancellationToken ct)
    {
        await using var connection = new MySqlConnection(options.Value.ConnectionString);
        var rows = await connection.QueryAsync<string>(new CommandDefinition("SELECT payload_json FROM project_opl_issue WHERE project_id=@projectId ORDER BY issue_number DESC", new { projectId }, cancellationToken: ct));
        return rows.Select(x => JsonSerializer.Deserialize<OplIssue>(x, JsonOptions)!).ToArray();
    }
    private sealed class OpenCountRow { public Guid ProjectId { get; set; } public int OpenCount { get; set; } }
    public async Task<IReadOnlyDictionary<Guid, int>> CountOpenAsync(IReadOnlyCollection<Guid> projectIds, CancellationToken ct)
    {
        if (projectIds.Count == 0) return new Dictionary<Guid, int>();
        await using var connection = new MySqlConnection(options.Value.ConnectionString);
        var rows = await connection.QueryAsync<OpenCountRow>(new CommandDefinition(
            "SELECT project_id AS ProjectId, COUNT(*) AS OpenCount FROM project_opl_issue WHERE project_id IN @ProjectIds AND JSON_UNQUOTE(JSON_EXTRACT(payload_json,'$.status')) NOT IN ('已完成','已作废') GROUP BY project_id",
            new { ProjectIds = projectIds.ToArray() }, cancellationToken: ct));
        return rows.ToDictionary(row => row.ProjectId, row => row.OpenCount);
    }
    public async Task<OplIssue> SaveAsync(OplIssue issue, long expectedVersion, CancellationToken ct, UserNotification? assignment = null)
    {
        await using var connection = new MySqlConnection(options.Value.ConnectionString);
        await connection.OpenAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        var saved = await WriteIssueAsync(connection, transaction, issue, expectedVersion, ct);
        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE user_notification SET resolved_at=@Now,read_at=COALESCE(read_at,@Now)
            WHERE source_key=@SourceKey AND resolved_at IS NULL AND (@Recipient IS NULL OR recipient_username<>@Recipient)
            """, new { SourceKey = ProjectOplService.AssignmentKey(saved.Id), Recipient = assignment?.Recipient, Now = saved.UpdatedAt.UtcDateTime }, transaction, cancellationToken: ct));
        if (assignment is not null)
            await MySqlPdmRepository.UpsertNotificationsAsync(connection, [assignment with { Title = $"OPL #{saved.Number} 待回填" }], transaction, ct);
        await transaction.CommitAsync(ct);
        return saved;
    }

    public async Task ImportAsync(Guid rootId, IReadOnlyList<OplImportWrite> rows, AuditEntry audit, CancellationToken ct)
    {
        await using var connection = new MySqlConnection(options.Value.ConnectionString);
        await connection.OpenAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        var projectVersion = await connection.ExecuteScalarAsync<long?>(new CommandDefinition(
            "SELECT row_version FROM project WHERE id=@RootId FOR UPDATE", new { RootId = rootId }, transaction, cancellationToken: ct));
        if (projectVersion is null) throw new PdmNotFoundException("主项目不存在。");

        var existing = await connection.ExecuteScalarAsync<int>(new CommandDefinition(
            "SELECT COUNT(*) FROM project_opl_issue WHERE project_id=@RootId AND id IN @Ids",
            new { RootId = rootId, Ids = rows.Select(row => row.Issue.Id).ToArray() }, transaction, cancellationToken: ct));
        if (existing == rows.Count) return;
        if (existing > 0) throw new PdmConflictException("导入记录已变化，请重新预览。");

        var number = await connection.ExecuteScalarAsync<int>(new CommandDefinition(
            "SELECT COALESCE(MAX(issue_number),0)+1 FROM project_opl_issue WHERE project_id=@RootId",
            new { RootId = rootId }, transaction, cancellationToken: ct));
        var parameters = new DynamicParameters(new { RootId = rootId });
        var values = new List<string>();
        var notifications = new List<UserNotification>();
        for (var i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            var saved = row.Issue with { Number = number++, RowVersion = 1 };
            parameters.Add($"Id{i}", saved.Id);
            parameters.Add($"Number{i}", saved.Number);
            parameters.Add($"Payload{i}", JsonSerializer.Serialize(saved, JsonOptions));
            values.Add($"(@Id{i},@RootId,@Number{i},1,@Payload{i})");
            if (row.Assignment is not null) notifications.Add(row.Assignment with { Title = $"OPL #{saved.Number} 待回填" });
        }
        await connection.ExecuteAsync(new CommandDefinition(
            "INSERT INTO project_opl_issue(id,project_id,issue_number,row_version,payload_json) VALUES " + string.Join(",", values),
            parameters, transaction, cancellationToken: ct));
        if (notifications.Count > 0) await MySqlPdmRepository.UpsertNotificationsAsync(connection, notifications, transaction, ct);
        await MySqlPdmRepository.InsertAuditAsync(connection, transaction, new
        {
            audit.Id, OccurredAt = audit.OccurredAt.UtcDateTime, audit.Actor, audit.Action, audit.EntityType, audit.EntityId,
            DetailJson = JsonSerializer.Serialize(new { detail = audit.Detail, projectId = audit.ProjectScopeId }, JsonOptions)
        }, ct);
        await transaction.CommitAsync(ct);
    }

    internal static async Task<OplIssue> WriteIssueAsync(MySqlConnection connection, MySqlTransaction transaction,
        OplIssue issue, long expectedVersion, CancellationToken ct)
    {
        await connection.ExecuteScalarAsync<long>(new CommandDefinition("SELECT row_version FROM project WHERE id=@ProjectId FOR UPDATE", new { issue.ProjectId }, transaction, cancellationToken: ct));
        var version = await connection.ExecuteScalarAsync<long?>(new CommandDefinition("SELECT row_version FROM project_opl_issue WHERE id=@Id AND project_id=@ProjectId FOR UPDATE", new { issue.Id, issue.ProjectId }, transaction, cancellationToken: ct));
        if ((version ?? 0) != expectedVersion) throw new PdmConflictException("问题已被其他人修改，请关闭抽屉并刷新后重试。");
        var number = version is null ? await connection.ExecuteScalarAsync<int>(new CommandDefinition("SELECT COALESCE(MAX(issue_number),0)+1 FROM project_opl_issue WHERE project_id=@ProjectId", new { issue.ProjectId }, transaction, cancellationToken: ct)) : issue.Number;
        var saved = issue with { Number = number, RowVersion = expectedVersion + 1 };
        await connection.ExecuteAsync(new CommandDefinition(version is null
            ? "INSERT INTO project_opl_issue(id,project_id,issue_number,row_version,payload_json) VALUES(@Id,@ProjectId,@Number,@RowVersion,@Payload)"
            : "UPDATE project_opl_issue SET row_version=@RowVersion,payload_json=@Payload WHERE id=@Id AND project_id=@ProjectId",
            new { saved.Id, saved.ProjectId, saved.Number, saved.RowVersion, Payload = JsonSerializer.Serialize(saved, JsonOptions) }, transaction, cancellationToken: ct));
        return saved;
    }
}
public sealed class LocalProjectOplStorage : IProjectOplStorage
{
    private static string FilePath(string root, Guid projectId, Guid id) => Path.Combine(root, "project-opl", projectId.ToString("N"), id.ToString("N"));
    public async Task WriteAsync(string vaultRoot, Guid projectId, Guid attachmentId, byte[] content, CancellationToken ct)
    {
        var path = FilePath(vaultRoot, projectId, attachmentId);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllBytesAsync(path, content, ct);
    }
    public Task<Stream> OpenAsync(string vaultRoot, Guid projectId, Guid attachmentId, CancellationToken ct)
    {
        var path = FilePath(vaultRoot, projectId, attachmentId);
        if (!File.Exists(path)) throw new PdmNotFoundException("附件文件缺失，请联系管理员检查文件库。");
        return Task.FromResult<Stream>(File.OpenRead(path));
    }
    public void Delete(string vaultRoot, Guid projectId, Guid attachmentId) => File.Delete(FilePath(vaultRoot, projectId, attachmentId));
}
