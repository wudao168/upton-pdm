using System.Text.Json;
using System.Text.Json.Serialization;
using Dapper;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using MySqlConnector;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Infrastructure;

public sealed class MySqlProjectPlanningRepository : IProjectPlanningRepository
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };
    private readonly string connectionString;

    private readonly IMemoryCache? cache;
    private readonly PdmDatabaseOptions database;

    public MySqlProjectPlanningRepository(IOptions<PdmDatabaseOptions> options, IMemoryCache? cache = null)
    {
        this.cache = cache;
        database = options.Value;
        connectionString = options.Value.ConnectionString;
        DefaultTypeMap.MatchNamesWithUnderscores = true;
    }

    public async Task<IReadOnlyList<ProjectPlanTemplate>> ListTemplatesAsync(bool includeInactive, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var rows = await connection.QueryAsync<PayloadRow>(new CommandDefinition(
            "SELECT payload_json,row_version FROM project_plan_template WHERE (@IncludeInactive OR is_active=1) ORDER BY name",
            new { IncludeInactive = includeInactive }, cancellationToken: cancellationToken));
        return rows.Select(row => Deserialize<ProjectPlanTemplate>(row) with { RowVersion = row.RowVersion }).ToArray();
    }

    public async Task<ProjectPlanTemplate?> FindTemplateAsync(Guid templateId, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var row = await connection.QuerySingleOrDefaultAsync<PayloadRow>(new CommandDefinition(
            "SELECT payload_json,row_version FROM project_plan_template WHERE id=@TemplateId",
            new { TemplateId = templateId }, cancellationToken: cancellationToken));
        return row is null ? null : Deserialize<ProjectPlanTemplate>(row) with { RowVersion = row.RowVersion };
    }

    public async Task<ProjectPlanTemplate> SaveTemplateAsync(ProjectPlanTemplate template, long? expectedRowVersion, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var currentVersion = await connection.ExecuteScalarAsync<long?>(new CommandDefinition(
            "SELECT row_version FROM project_plan_template WHERE id=@Id FOR UPDATE", new { template.Id }, transaction, cancellationToken: cancellationToken));
        if (currentVersion is null && expectedRowVersion is not null) throw new PdmConflictException("计划模板已不存在，请刷新后重试。");
        if (currentVersion is not null && currentVersion != expectedRowVersion) throw new PdmConflictException("计划模板已被其他用户修改，请刷新后重试。");
        var saved = template with { RowVersion = (currentVersion ?? 0) + 1 };
        if (currentVersion is null)
        {
            await connection.ExecuteAsync(new CommandDefinition(
                "INSERT INTO project_plan_template(id,name,project_type_code,is_active,payload_json,updated_at,row_version) VALUES(@Id,@Name,@ProjectTypeCode,@IsActive,@Payload,@UpdatedAt,1)",
                new { saved.Id, saved.Name, saved.ProjectTypeCode, saved.IsActive, Payload = Serialize(saved), UpdatedAt = saved.UpdatedAt.UtcDateTime }, transaction, cancellationToken: cancellationToken));
        }
        else
        {
            await connection.ExecuteAsync(new CommandDefinition(
                "UPDATE project_plan_template SET name=@Name,project_type_code=@ProjectTypeCode,is_active=@IsActive,payload_json=@Payload,updated_at=@UpdatedAt,row_version=@RowVersion WHERE id=@Id",
                new { saved.Id, saved.Name, saved.ProjectTypeCode, saved.IsActive, Payload = Serialize(saved), UpdatedAt = saved.UpdatedAt.UtcDateTime, saved.RowVersion }, transaction, cancellationToken: cancellationToken));
        }
        await transaction.CommitAsync(cancellationToken);
        return saved;
    }

    public async Task<ProjectPlan?> FindPlanAsync(Guid projectId, CancellationToken cancellationToken, bool includeDeleted = false)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var row = await connection.QuerySingleOrDefaultAsync<PayloadRow>(new CommandDefinition(
            "SELECT payload_json,row_version FROM project_plan WHERE project_id=@ProjectId",
            new { ProjectId = projectId }, cancellationToken: cancellationToken));
        var plan = row is null ? null : ReadCurrentPlan(row);
        return includeDeleted || plan is { IsDeleted: false } ? plan : null;
    }

    public async Task<IReadOnlyList<ProjectPlan>> ListPlansAsync(IReadOnlyCollection<Guid>? projectIds, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var rows = projectIds is null
            ? await connection.QueryAsync<PayloadRow>(new CommandDefinition("SELECT payload_json,row_version FROM project_plan", cancellationToken: cancellationToken))
            : projectIds.Count == 0
                ? []
                : await connection.QueryAsync<PayloadRow>(new CommandDefinition("SELECT payload_json,row_version FROM project_plan WHERE project_id IN @ProjectIds", new { ProjectIds = projectIds.ToArray() }, cancellationToken: cancellationToken));
        return rows.Select(ReadCurrentPlan).Where(plan => !plan.IsDeleted).ToArray();
    }

    public async Task<ProjectPlan?> FindAuxiliaryPlanAsync(Guid projectId, Guid planId, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct);
        var row = await connection.QuerySingleOrDefaultAsync<PayloadRow>(new CommandDefinition(
            "SELECT payload_json,row_version FROM project_auxiliary_plan WHERE project_id=@ProjectId AND id=@PlanId",
            new { ProjectId = projectId, PlanId = planId }, cancellationToken: ct));
        return row is not null && ReadCurrentPlan(row) is { IsDeleted: false, Auxiliary: not null } plan
            && plan.Id == planId && plan.ProjectId == projectId ? plan : null;
    }

    public async Task<IReadOnlyList<ProjectPlan>> ListAuxiliaryPlansAsync(IReadOnlyCollection<Guid>? projectIds, CancellationToken ct)
    {
        if (projectIds is { Count: 0 }) return [];
        await using var connection = await OpenAsync(ct);
        var rows = await connection.QueryAsync<PayloadRow>(new CommandDefinition(
            "SELECT payload_json,row_version FROM project_auxiliary_plan" + (projectIds is null ? "" : " WHERE project_id IN @Ids"),
            new { Ids = projectIds?.ToArray() }, cancellationToken: ct));
        return rows.Select(ReadCurrentPlan).Where(p => !p.IsDeleted && p.Auxiliary is not null).ToArray();
    }

    private static ProjectPlan ReadCurrentPlan(PayloadRow row) =>
        ProjectPlanBaseline.RestorePendingDraft(Deserialize<ProjectPlan>(row) with { RowVersion = row.RowVersion });

    public async Task<IReadOnlyList<PlanTodoSource>> ListPlanTodoSourcesAsync(CancellationToken ct)
    {
        // 收件箱频繁刷新，只查版本清单。按库、计划和行版本复用解析结果，不缓存权限或个人待办。
        await using var connection = await OpenAsync(ct);
        var versions = await connection.QueryAsync<(Guid Id, Guid ProjectId, long Version)>(new CommandDefinition(
            "SELECT id, project_id, row_version FROM project_plan UNION ALL SELECT id, project_id, row_version FROM project_auxiliary_plan", cancellationToken: ct));
        var sources = new List<PlanTodoSource>();
        var missing = new List<Guid>();
        foreach (var (id, projectId, version) in versions)
        {
            if (cache?.Get<PlanTodoSource>((database, typeof(PlanTodoSource), id, version)) is { } hit && hit.ProjectId == projectId)
            {
                if (hit.Tasks.Count > 0) sources.Add(hit);
            }
            else missing.Add(id);
        }
        foreach (var batch in missing.Chunk(256))
        {
            var rows = await connection.QueryAsync<PayloadRow>(new CommandDefinition(
                "SELECT payload_json,row_version FROM project_plan WHERE id IN @Ids UNION ALL SELECT payload_json,row_version FROM project_auxiliary_plan WHERE id IN @Ids",
                new { Ids = batch }, cancellationToken: ct));
            foreach (var row in rows)
            {
                var plan = Deserialize<ProjectPlan>(row);
                var source = PlanTodoSource.From(plan);
                cache?.Set((database, typeof(PlanTodoSource), plan.Id, row.RowVersion), source,
                    new MemoryCacheEntryOptions { SlidingExpiration = TimeSpan.FromMinutes(5), Size = 1 + source.Tasks.Count });
                if (source.Tasks.Count > 0) sources.Add(source);
            }
        }
        return sources;
    }

    public async Task<IReadOnlyDictionary<Guid, string>> ListStoppedStagesAsync(IReadOnlyCollection<Guid> projectIds, CancellationToken ct)
    {
        if (projectIds.Count == 0) return new Dictionary<Guid, string>();
        await using var connection = await OpenAsync(ct);
        var rows = await connection.QueryAsync<(Guid ProjectId, string Stage)>(new CommandDefinition("""
            SELECT project_id, stage FROM project_work_control WHERE project_id IN @ProjectIds AND stage IN @Stages
            UNION ALL
            SELECT plan.project_id, plan.current_stage FROM project_plan plan
            WHERE plan.project_id IN @ProjectIds AND plan.current_stage IN @Stages
              AND NOT EXISTS (SELECT 1 FROM project_work_control control WHERE control.project_id = plan.project_id)
              AND COALESCE(JSON_UNQUOTE(JSON_EXTRACT(plan.payload_json, '$.isDeleted')), 'false') = 'false'
            """, new
            {
                ProjectIds = projectIds.ToArray(),
                Stages = new[] { ProjectPlanStage.Paused, ProjectPlanStage.Cancelled, ProjectPlanStage.Terminated }
            }, cancellationToken: ct));
        return rows.ToDictionary(row => row.ProjectId, row => row.Stage);
    }

    public async Task<ProjectWorkControl?> FindWorkControlAsync(Guid projectId, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct);
        var row = await connection.QuerySingleOrDefaultAsync<PayloadRow>(new CommandDefinition(
            "SELECT payload_json, row_version FROM project_work_control WHERE project_id=@ProjectId", new { ProjectId = projectId }, cancellationToken: ct));
        return row is null ? null : Deserialize<ProjectWorkControl>(row) with { RowVersion = row.RowVersion };
    }

    public async Task<ProjectWorkControl> SaveWorkControlAsync(ProjectWorkControl control, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct);
        var saved = control with { RowVersion = control.RowVersion + 1 };
        var sql = control.RowVersion == 0
            ? "INSERT INTO project_work_control(project_id, stage, row_version, effects_pending, payload_json) VALUES(@ProjectId, @Stage, @Version, @Pending, @Payload)"
            : """
              UPDATE project_work_control SET stage=@Stage, row_version=@Version, effects_pending=@Pending, payload_json=@Payload
              WHERE project_id=@ProjectId AND row_version=@ExpectedVersion
              """;
        var args = new { saved.ProjectId, saved.Stage, Version = saved.RowVersion, ExpectedVersion = control.RowVersion,
            Pending = saved.ClosePendingWork || saved.PendingNotice is not null, Payload = Serialize(saved) };
        try
        {
            if (await connection.ExecuteAsync(new CommandDefinition(sql, args, cancellationToken: ct)) == 1) return saved;
        }
        catch (MySqlException error) when (error.Number == 1062 && control.RowVersion == 0) { }
        throw new PdmConflictException("项目执行状态已更新，请刷新后重新确认。");
    }

    public async Task<IReadOnlyList<ProjectWorkControl>> ListPendingWorkControlsAsync(CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct);
        var rows = await connection.QueryAsync<PayloadRow>(new CommandDefinition(
            "SELECT payload_json, row_version FROM project_work_control WHERE effects_pending=1", cancellationToken: ct));
        return rows.Select(row => Deserialize<ProjectWorkControl>(row) with { RowVersion = row.RowVersion }).ToArray();
    }

    public async Task CompleteWorkControlEffectsAsync(Guid projectId, long rowVersion, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct);
        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE project_work_control SET effects_pending=0, payload_json=JSON_REMOVE(payload_json, '$.pendingNotice', '$.closePendingWork')
            WHERE project_id=@ProjectId AND row_version=@RowVersion AND effects_pending=1
            """, new { ProjectId = projectId, RowVersion = rowVersion }, cancellationToken: ct));
    }

    public async Task<IReadOnlyList<ProjectPlan>> ListPendingWorkClosuresAsync(CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct);
        var rows = await connection.QueryAsync<PayloadRow>(new CommandDefinition("""
            SELECT payload_json, row_version FROM project_plan
            WHERE (JSON_UNQUOTE(JSON_EXTRACT(payload_json, '$.closePendingWork')) = 'true'
                OR JSON_TYPE(JSON_EXTRACT(payload_json, '$.pendingWorkNotice')) = 'OBJECT')
              AND COALESCE(JSON_UNQUOTE(JSON_EXTRACT(payload_json, '$.isDeleted')), 'false') = 'false'
            """, cancellationToken: ct));
        return rows.Select(row => Deserialize<ProjectPlan>(row) with { RowVersion = row.RowVersion }).ToArray();
    }

    public async Task<ProjectPlan> SavePlanAsync(ProjectPlan plan, long? expectedRowVersion, ProjectPlanVersion? version, CancellationToken cancellationToken)
        => (await SavePlansAsync([new(plan, expectedRowVersion, version)], cancellationToken))[0];

    public async Task<IReadOnlyList<ProjectPlan>> SavePlansAsync(IReadOnlyList<ProjectPlanWrite> writes, CancellationToken cancellationToken,
        ProjectPlanReadGuard? readGuard = null)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var byProject = writes.ToDictionary(item => item.Plan.ProjectId);
        var lockOrder = readGuard is null ? byProject.Keys.AsEnumerable() : byProject.Keys.Append(readGuard.ProjectId);
        var saved = new Dictionary<Guid, ProjectPlan>();
        foreach (var projectId in lockOrder.Order())
        {
            if (projectId == readGuard?.ProjectId)
            {
                var row = await connection.QuerySingleOrDefaultAsync<PayloadRow>(new CommandDefinition(
                    "SELECT payload_json,row_version FROM project_plan WHERE project_id=@ProjectId FOR UPDATE",
                    new { ProjectId = projectId }, transaction, cancellationToken: cancellationToken));
                if (row is null || row.RowVersion != readGuard.RowVersion
                    || Deserialize<ProjectPlan>(row) is not { IsDeleted: false } master || master.Id != readGuard.PlanId)
                    throw new PdmConflictException("主项目计划已更新，请刷新后重新比对。");
                continue;
            }
            var write = byProject[projectId];
            try
            {
                saved[projectId] = await SavePlanCoreAsync(connection, transaction, write.Plan, write.ExpectedRowVersion, write.Version, cancellationToken);
            }
            catch (PdmConflictException) when (readGuard is not null)
            {
                throw new PdmConflictException($"子项目 {write.ProjectCode} 的计划在保存时已更新，本批未保存，请刷新后重试。");
            }
        }
        var notifications = writes.SelectMany(write => write.Notifications ?? []).ToArray();
        if (notifications.Length > 0)
            await MySqlPdmRepository.InsertUserNotificationsAsync(connection, transaction, notifications, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return writes.Select(write => saved[write.Plan.ProjectId]).ToArray();
    }

    public async Task DeletePlansAsync(IReadOnlyDictionary<Guid, long> expectedRowVersions, CancellationToken cancellationToken)
    {
        if (expectedRowVersions.Count == 0) return;
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var projectIds = expectedRowVersions.Keys.ToArray();
        var rows = (await connection.QueryAsync<PlanRevisionRow>(new CommandDefinition(
            "SELECT project_id,row_version FROM project_plan WHERE project_id IN @ProjectIds FOR UPDATE",
            new { ProjectIds = projectIds }, transaction, cancellationToken: cancellationToken))).ToArray();
        if (rows.Length != projectIds.Length) throw new PdmConflictException("计划已不存在，请刷新后重试。");
        if (rows.Any(row => expectedRowVersions[row.ProjectId] != row.RowVersion))
            throw new PdmConflictException("计划数据已更新，请重新确认后操作。");
        await connection.ExecuteAsync(new CommandDefinition("DELETE FROM project_plan WHERE project_id IN @ProjectIds",
            new { ProjectIds = projectIds }, transaction, cancellationToken: cancellationToken));
        await transaction.CommitAsync(cancellationToken);
    }

    private static async Task<ProjectPlan> SavePlanCoreAsync(MySqlConnection connection, MySqlTransaction transaction, ProjectPlan plan, long? expectedRowVersion, ProjectPlanVersion? version, CancellationToken cancellationToken)
    {
        var auxiliary = plan.Auxiliary is not null;
        var currentRow = await connection.QuerySingleOrDefaultAsync<PayloadRow>(new CommandDefinition(
            auxiliary ? "SELECT payload_json,row_version FROM project_auxiliary_plan WHERE id=@Id FOR UPDATE"
                : "SELECT payload_json,row_version FROM project_plan WHERE project_id=@ProjectId FOR UPDATE", new { plan.ProjectId, plan.Id }, transaction, cancellationToken: cancellationToken));
        var current = currentRow is null ? null : Deserialize<ProjectPlan>(currentRow);
        var currentVersion = currentRow?.RowVersion;
        if (!auxiliary && current is { IsDeleted: true } && expectedRowVersion is null)
        {
            // Reuse the archived container, preserving history and rejecting stale edits through its revision.
            plan = plan with { Id = current.Id };
            expectedRowVersion = currentVersion;
        }
        else if (current is not null && (current.Id != plan.Id || current.IsDeleted)) throw new PdmConflictException("计划已不存在或已被替换，请刷新后重试。");
        if (currentVersion is null && expectedRowVersion is not null) throw new PdmConflictException("计划已不存在，请刷新后重试。");
        if (currentVersion is not null && currentVersion != expectedRowVersion) throw new PdmConflictException("计划数据已更新，请重新确认后操作。");
        var saved = plan with { RowVersion = (currentVersion ?? 0) + 1 };
        if (currentVersion is null)
        {
            await connection.ExecuteAsync(new CommandDefinition(
                auxiliary ? "INSERT INTO project_auxiliary_plan(id,project_id,current_stage,planned_start,planned_finish,forecast_finish,payload_json,updated_at,row_version) VALUES(@Id,@ProjectId,@CurrentStage,@PlannedStart,@PlannedFinish,@ForecastFinish,@Payload,@UpdatedAt,1)"
                    : "INSERT INTO project_plan(id,project_id,template_id,current_stage,planned_start,planned_finish,forecast_finish,payload_json,updated_at,row_version) VALUES(@Id,@ProjectId,@TemplateId,@CurrentStage,@PlannedStart,@PlannedFinish,@ForecastFinish,@Payload,@UpdatedAt,1)",
                PlanParameters(saved), transaction, cancellationToken: cancellationToken));
        }
        else
        {
            await connection.ExecuteAsync(new CommandDefinition(
                auxiliary ? "UPDATE project_auxiliary_plan SET project_id=@ProjectId,current_stage=@CurrentStage,planned_start=@PlannedStart,planned_finish=@PlannedFinish,forecast_finish=@ForecastFinish,payload_json=@Payload,updated_at=@UpdatedAt,row_version=@RowVersion WHERE id=@Id"
                    : "UPDATE project_plan SET template_id=@TemplateId,current_stage=@CurrentStage,planned_start=@PlannedStart,planned_finish=@PlannedFinish,forecast_finish=@ForecastFinish,payload_json=@Payload,updated_at=@UpdatedAt,row_version=@RowVersion WHERE id=@Id",
                PlanParameters(saved), transaction, cancellationToken: cancellationToken));
        }
        if (version is not null)
        {
            var versionTable = auxiliary ? "project_auxiliary_plan_version" : "project_plan_version";
            var number = await connection.ExecuteScalarAsync<int>(new CommandDefinition($"SELECT COALESCE(MAX(version_number),0)+1 FROM {versionTable} WHERE plan_id=@PlanId", new { PlanId = plan.Id }, transaction, cancellationToken: cancellationToken));
            var numbered = version with { VersionNumber = number };
            await connection.ExecuteAsync(new CommandDefinition(
                $"INSERT INTO {versionTable}(id,plan_id,version_number,change_reason,snapshot_json,created_by,created_at) VALUES(@Id,@PlanId,@VersionNumber,@ChangeReason,@Snapshot,@CreatedBy,@CreatedAt)",
                new { numbered.Id, numbered.PlanId, numbered.VersionNumber, numbered.ChangeReason, Snapshot = Serialize(numbered.Snapshot), numbered.CreatedBy, CreatedAt = numbered.CreatedAt.UtcDateTime }, transaction, cancellationToken: cancellationToken));
        }
        return saved;
    }

    public async Task<IReadOnlyList<ProjectPlanVersion>> ListVersionsAsync(Guid planId, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var rows = await connection.QueryAsync<VersionRow>(new CommandDefinition(
            "SELECT id,plan_id,version_number,change_reason,snapshot_json,created_by,created_at FROM project_plan_version WHERE plan_id=@PlanId UNION ALL SELECT id,plan_id,version_number,change_reason,snapshot_json,created_by,created_at FROM project_auxiliary_plan_version WHERE plan_id=@PlanId ORDER BY version_number DESC",
            new { PlanId = planId }, cancellationToken: cancellationToken));
        return rows.Select(row => new ProjectPlanVersion(row.Id, row.PlanId, row.VersionNumber, row.ChangeReason, JsonSerializer.Deserialize<ProjectPlan>(row.SnapshotJson, JsonOptions)!, row.CreatedBy, new DateTimeOffset(DateTime.SpecifyKind(row.CreatedAt, DateTimeKind.Utc)))).ToArray();
    }

    private static object PlanParameters(ProjectPlan plan) => new
    {
        plan.Id,
        plan.ProjectId,
        plan.TemplateId,
        CurrentStage = plan.CurrentStage.ToString(),
        PlannedStart = plan.PlannedStart.ToDateTime(TimeOnly.MinValue),
        PlannedFinish = plan.PlannedFinish.ToDateTime(TimeOnly.MinValue),
        ForecastFinish = plan.ForecastFinish.ToDateTime(TimeOnly.MinValue),
        Payload = Serialize(plan),
        UpdatedAt = plan.UpdatedAt.UtcDateTime,
        plan.RowVersion
    };

    private static string Serialize<T>(T value) => JsonSerializer.Serialize(value, JsonOptions);
    private static T Deserialize<T>(PayloadRow row) => JsonSerializer.Deserialize<T>(row.PayloadJson, JsonOptions) ?? throw new InvalidOperationException("项目计划数据无法解析。");
    private async Task<MySqlConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var connection = new MySqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        return connection;
    }

    private sealed class PayloadRow
    {
        public string PayloadJson { get; init; } = string.Empty;
        public long RowVersion { get; init; }
    }

    private sealed class VersionRow
    {
        public Guid Id { get; init; }
        public Guid PlanId { get; init; }
        public int VersionNumber { get; init; }
        public string ChangeReason { get; init; } = string.Empty;
        public string SnapshotJson { get; init; } = string.Empty;
        public string CreatedBy { get; init; } = string.Empty;
        public DateTime CreatedAt { get; init; }
    }

    private sealed class PlanRevisionRow
    {
        public Guid ProjectId { get; init; }
        public long RowVersion { get; init; }
    }
}
