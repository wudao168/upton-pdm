using System.Text.Json;
using Dapper;
using Microsoft.Extensions.Options;
using MySqlConnector;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Infrastructure;

public sealed partial class MySqlValidationPlanRepository : IValidationPlanRepository
{
    private const int PlanItemInsertBatchSize = 50;
    private static readonly string[] PlanItemParameterNames = ["Id", "CategoryId", "ItemId", "Category", "Content", "Standard",
        "Source", "Date", "Result", "Reviewer", "Owner", "Remark", "Sort", "Adoption"];
    private readonly string connectionString;
    private readonly string tablePrefix;

    public MySqlValidationPlanRepository(IOptions<PdmDatabaseOptions> options, bool qualityAcceptance = false)
    {
        tablePrefix = qualityAcceptance ? "quality_" : "";
        connectionString = options.Value.ConnectionString;
        DefaultTypeMap.MatchNamesWithUnderscores = true;
    }

    public async Task<ValidationCheckCatalog> ListCatalogAsync(bool includeInactive, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        using var results = await connection.QueryMultipleAsync(new CommandDefinition(
            GroupSelect + " ORDER BY g.name;" +
            CategorySelect + " WHERE (@IncludeInactive OR c.is_active=1) ORDER BY c.sort_order,c.name;" +
            ItemSelect + $" INNER JOIN {tablePrefix}validation_check_category c ON c.id=i.category_id" +
            " WHERE (@IncludeInactive OR (c.is_active=1 AND i.is_active=1)) ORDER BY i.sort_order,i.content;",
            new { IncludeInactive = includeInactive }, cancellationToken: cancellationToken));
        var groups = (await results.ReadAsync<ValidationCheckGroup>()).AsList();
        var categories = (await results.ReadAsync<CategoryRow>()).Select(row => MapCategory(row)!).ToArray();
        var items = (await results.ReadAsync<ItemRow>()).Select(row => MapItem(row)!).ToArray();
        return new(categories, items) { Groups = groups };
    }

    public async Task<ValidationCheckCategory> CreateCategoryAsync(ValidationCheckCategory category, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await WriteCatalogCategoryAsync(connection,
            $"INSERT INTO {tablePrefix}validation_check_category(id,group_id,name,sort_order,is_active,note,created_by,created_at,updated_by,updated_at,row_version) VALUES(@Id,@GroupId,@Name,@SortOrder,@IsActive,@Note,@CreatedBy,@CreatedAt,@UpdatedBy,@UpdatedAt,1)",
            ToCategoryParameters(category), cancellationToken);
        return await FindCategoryAsync(connection, category.Id, cancellationToken) ?? throw new PdmNotFoundException("验证分类保存失败。");
    }

    public async Task<ValidationCheckCategory> UpdateCategoryAsync(ValidationCheckCategory category, long expectedRowVersion, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var affected = await WriteCatalogCategoryAsync(connection,
            $"UPDATE {tablePrefix}validation_check_category SET group_id=@GroupId,name=@Name,sort_order=@SortOrder,is_active=@IsActive,note=@Note,updated_by=@UpdatedBy,updated_at=@UpdatedAt,row_version=row_version+1 WHERE id=@Id AND row_version=@ExpectedRowVersion",
            new { category.Id, category.GroupId, category.Name, category.SortOrder, category.IsActive, category.Note, category.UpdatedBy, UpdatedAt = category.UpdatedAt.UtcDateTime, ExpectedRowVersion = expectedRowVersion }, cancellationToken);
        if (affected == 0) throw new PdmConflictException("验证分类已被其他用户修改，请刷新后重试。");
        return await FindCategoryAsync(connection, category.Id, cancellationToken) ?? throw new PdmNotFoundException("验证分类不存在。");
    }

    public async Task DeleteCategoryAsync(Guid categoryId, long expectedRowVersion, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var affected = await connection.ExecuteAsync(new CommandDefinition(
            $"DELETE FROM {tablePrefix}validation_check_category WHERE id=@CategoryId AND row_version=@ExpectedRowVersion",
            new { CategoryId = categoryId, ExpectedRowVersion = expectedRowVersion }, cancellationToken: cancellationToken));
        if (affected == 0) throw new PdmConflictException("验证分类已变化，请刷新后重试。");
    }

    public async Task<ValidationCheckItem> CreateItemAsync(ValidationCheckItem item, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await connection.ExecuteAsync(new CommandDefinition(
            $"INSERT INTO {tablePrefix}validation_check_item(id,category_id,content,default_information_source,sort_order,is_active,note,created_by,created_at,updated_by,updated_at,row_version) VALUES(@Id,@CategoryId,@Content,@DefaultInformationSource,@SortOrder,@IsActive,@Note,@CreatedBy,@CreatedAt,@UpdatedBy,@UpdatedAt,1)",
            ToItemParameters(item), cancellationToken: cancellationToken));
        return await FindItemAsync(connection, item.Id, cancellationToken) ?? throw new PdmNotFoundException("检查项保存失败。");
    }

    public async Task<ValidationCheckItem> UpdateItemAsync(ValidationCheckItem item, long expectedRowVersion, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var affected = await connection.ExecuteAsync(new CommandDefinition(
            $"UPDATE {tablePrefix}validation_check_item SET category_id=@CategoryId,content=@Content,default_information_source=@DefaultInformationSource,sort_order=@SortOrder,is_active=@IsActive,note=@Note,updated_by=@UpdatedBy,updated_at=@UpdatedAt,row_version=row_version+1 WHERE id=@Id AND row_version=@ExpectedRowVersion",
            new { item.Id, item.CategoryId, item.Content, item.DefaultInformationSource, item.SortOrder, item.IsActive, item.Note, item.UpdatedBy, UpdatedAt = item.UpdatedAt.UtcDateTime, ExpectedRowVersion = expectedRowVersion }, cancellationToken: cancellationToken));
        if (affected == 0) throw new PdmConflictException("检查项已被其他用户修改，请刷新后重试。");
        return await FindItemAsync(connection, item.Id, cancellationToken) ?? throw new PdmNotFoundException("检查项不存在。");
    }

    public async Task DeleteItemAsync(Guid itemId, long expectedRowVersion, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var affected = await connection.ExecuteAsync(new CommandDefinition(
            $"DELETE FROM {tablePrefix}validation_check_item WHERE id=@ItemId AND row_version=@ExpectedRowVersion",
            new { ItemId = itemId, ExpectedRowVersion = expectedRowVersion }, cancellationToken: cancellationToken));
        if (affected == 0) throw new PdmConflictException("检查项已变化，请刷新后重试。");
    }

    public async Task<IReadOnlyList<ProjectValidationPlanSummary>> ListPlanSummariesAsync(IReadOnlyCollection<Guid> projectIds, CancellationToken cancellationToken)
    {
        if (projectIds.Count == 0) return [];
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, isReadOnly: true, cancellationToken);
        var plans = (await connection.QueryAsync<PlanSummaryRow>(new CommandDefinition($"""
            SELECT p.id,p.project_id,p.revision_number,p.state,p.prepared_by,p.validation_date,p.updated_at,p.row_version,
                (SELECT COUNT(*) FROM {tablePrefix}project_validation_plan_item i WHERE i.plan_id=p.id) item_count
            FROM {tablePrefix}project_validation_plan p
            INNER JOIN project pr ON pr.id=p.project_id
            WHERE p.project_id IN @ProjectIds
                AND (@CompanyId IS NULL OR pr.organization_id=@CompanyId)
                AND p.id=(SELECT d.id FROM {tablePrefix}project_validation_plan d WHERE d.project_id=p.project_id ORDER BY d.revision_number DESC LIMIT 1)
            """, new { ProjectIds = projectIds, CompanyId = TenantContext.CompanyId }, transaction, cancellationToken: cancellationToken))).AsList();
        if (plans.Count == 0) return [];

        using var related = await connection.QueryMultipleAsync(new CommandDefinition($"""
            SELECT id,plan_id,step_order,stage,step_name,assignee,decision,decision_by,decision_comment,created_at,decided_at,emergency_roles_json,participants_json
            FROM {tablePrefix}validation_plan_approval_task WHERE plan_id IN @PendingPlanIds AND decision IS NULL ORDER BY step_order;
            SELECT id,plan_id,attachment_kind,original_file_name,file_version,storage_relative_path,file_length,sha256,uploaded_by,uploaded_at
            FROM {tablePrefix}validation_plan_attachment WHERE plan_id IN @PlanIds ORDER BY uploaded_at DESC;
            """, new
            {
                PendingPlanIds = plans.Where(plan => plan.State == nameof(ProjectValidationPlanState.PendingApproval)).Select(plan => plan.Id).ToArray(),
                PlanIds = plans.Select(plan => plan.Id).ToArray()
            }, transaction, cancellationToken: cancellationToken));
        var tasks = (await related.ReadAsync<ApprovalTaskRow>()).GroupBy(task => task.PlanId)
            .ToDictionary(group => group.Key, group => MapApprovalTask(group.First()));
        var attachments = (await related.ReadAsync<AttachmentRow>()).ToLookup(row => row.PlanId, MapAttachment);
        await transaction.CommitAsync(cancellationToken);
        return plans.Select(plan => new ProjectValidationPlanSummary(plan.Id, plan.ProjectId, plan.RevisionNumber,
            Enum.Parse<ProjectValidationPlanState>(plan.State), plan.PreparedBy, ToDateOnly(plan.ValidationDate), plan.ItemCount,
            tasks.TryGetValue(plan.Id, out var task) ? [task] : [], attachments[plan.Id].ToArray(), Utc(plan.UpdatedAt), plan.RowVersion)).ToArray();
    }

    public async Task<ProjectValidationPlan?> FindPlanAsync(Guid projectId, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var id = await connection.ExecuteScalarAsync<Guid?>(new CommandDefinition(
            $"SELECT id FROM {tablePrefix}project_validation_plan WHERE project_id=@ProjectId ORDER BY revision_number DESC LIMIT 1",
            new { ProjectId = projectId }, cancellationToken: cancellationToken));
        return id is null ? null : await FindPlanByIdAsync(connection, null, id.Value, cancellationToken);
    }

    public async Task<ProjectValidationPlan?> FindPlanByIdAsync(Guid planId, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        return await FindPlanByIdAsync(connection, null, planId, cancellationToken);
    }

    public async Task<ProjectValidationPlan> SavePlanAsync(ProjectValidationPlan plan, long? expectedRowVersion, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var currentVersion = await connection.ExecuteScalarAsync<long?>(new CommandDefinition(
            $"SELECT row_version FROM {tablePrefix}project_validation_plan WHERE id=@Id FOR UPDATE",
            new { plan.Id }, transaction, cancellationToken: cancellationToken));
        if (currentVersion is null)
        {
            if (expectedRowVersion is not null) throw new PdmConflictException("验证计划状态已变化，请刷新后重试。");
            try { await InsertPlanAsync(connection, transaction, plan, cancellationToken); }
            catch (MySqlException error) when (error.Number == 1062)
            { throw new PdmConflictException("项目验证计划已建立，请刷新后重试。"); }
        }
        else
        {
            if (expectedRowVersion != currentVersion) throw new PdmConflictException("验证计划已被其他用户修改，请刷新后重试。");
            var affected = await connection.ExecuteAsync(new CommandDefinition(
                $"UPDATE {tablePrefix}project_validation_plan SET prepared_by=@PreparedBy,validation_date=@ValidationDate,updated_by=@UpdatedBy,updated_at=@UpdatedAt,row_version=row_version+1 WHERE id=@Id AND (state IN ('Draft','Rejected') OR (@EditCurrent AND state IN ('PendingApproval','Effective'))) AND row_version=@ExpectedRowVersion",
                new { plan.Id, plan.PreparedBy, ValidationDate = ToDateTime(plan.ValidationDate), plan.UpdatedBy, UpdatedAt = plan.UpdatedAt.UtcDateTime, ExpectedRowVersion = expectedRowVersion, EditCurrent = tablePrefix.Length == 0 }, transaction, cancellationToken: cancellationToken));
            if (affected == 0) throw new PdmConflictException("验证计划已被其他用户修改，请刷新后重试。");
            try
            {
                await connection.ExecuteAsync(new CommandDefinition($"DELETE FROM {tablePrefix}project_validation_plan_item WHERE plan_id=@PlanId AND id NOT IN @Kept",
                    new { PlanId = plan.Id, Kept = plan.Items.Select(i => i.Id).ToArray() }, transaction, cancellationToken: cancellationToken));
            }
            catch (MySqlException e) when (e.Number == 1451)
            {
                throw new PdmConflictException("检查项已有执行记录，请保留该项后再保存。");
            }
        }

        await InsertItemsAsync(connection, transaction, plan.Id, plan.Items, cancellationToken, updateExisting: currentVersion.HasValue);

        await transaction.CommitAsync(cancellationToken);
        return await FindPlanByIdAsync(connection, null, plan.Id, cancellationToken) ?? throw new PdmNotFoundException("验证计划保存失败。");
    }

    public async Task<ProjectValidationPlan> AppendPlanItemsAsync(Guid planId, IReadOnlyList<ProjectValidationPlanItem> items, long expectedRowVersion, string actor, DateTimeOffset updatedAt, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var affected = await connection.ExecuteAsync(new CommandDefinition(
            $"UPDATE {tablePrefix}project_validation_plan SET updated_by=@Actor,updated_at=@UpdatedAt,row_version=row_version+1 WHERE id=@PlanId AND (state='Effective' OR (@AllowPending AND state='PendingApproval')) AND row_version=@ExpectedRowVersion",
            new { AllowPending = tablePrefix.Length == 0, PlanId = planId, ExpectedRowVersion = expectedRowVersion, Actor = actor, UpdatedAt = updatedAt.UtcDateTime }, transaction, cancellationToken: cancellationToken));
        if (affected == 0) throw new PdmConflictException("验证计划状态已变化，请刷新后重试。");
        await InsertItemsAsync(connection, transaction, planId, items, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return await FindPlanByIdAsync(connection, null, planId, cancellationToken) ?? throw new PdmNotFoundException("验证计划不存在。");
    }

    public async Task<ProjectValidationPlan> CreateRevisionAsync(ProjectValidationPlan plan, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var latestRevision = await connection.ExecuteScalarAsync<int?>(new CommandDefinition(
            $"SELECT MAX(revision_number) FROM {tablePrefix}project_validation_plan WHERE project_id=@ProjectId FOR UPDATE",
            new { plan.ProjectId }, transaction, cancellationToken: cancellationToken));
        if ((latestRevision ?? 0) >= plan.RevisionNumber) throw new PdmConflictException("验证计划版本已变化，请刷新后重试。");
        await InsertPlanAsync(connection, transaction, plan, cancellationToken);
        await InsertItemsAsync(connection, transaction, plan.Id, plan.Items, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return await FindPlanByIdAsync(connection, null, plan.Id, cancellationToken) ?? throw new PdmNotFoundException("验证计划新版本创建失败。");
    }

    internal async Task WriteExperienceDraftAsync(MySqlConnection connection, MySqlTransaction transaction,
        ProjectValidationPlan? previous, ProjectValidationPlan plan, CancellationToken ct)
    {
        var latest = await connection.QuerySingleOrDefaultAsync<PlanRow>(new CommandDefinition(
            $"SELECT id,row_version,state FROM {tablePrefix}project_validation_plan WHERE project_id=@ProjectId ORDER BY revision_number DESC LIMIT 1 FOR UPDATE",
            new { plan.ProjectId }, transaction, cancellationToken: ct));
        if (latest?.Id != previous?.Id || latest?.RowVersion != previous?.RowVersion || latest?.State != previous?.State.ToString())
            throw new PdmConflictException("验证计划已变化，请刷新后重试。");

        if (previous?.Id != plan.Id)
        {
            await InsertPlanAsync(connection, transaction, plan, ct);
            await InsertItemsAsync(connection, transaction, plan.Id, plan.Items, ct);
            return;
        }

        var affected = await connection.ExecuteAsync(new CommandDefinition(
            $"UPDATE {tablePrefix}project_validation_plan SET updated_by=@UpdatedBy,updated_at=@UpdatedAt,row_version=row_version+1 WHERE id=@Id AND state IN ('Draft','Rejected') AND row_version=@ExpectedVersion",
            new { plan.Id, plan.UpdatedBy, UpdatedAt = plan.UpdatedAt.UtcDateTime, ExpectedVersion = previous.RowVersion }, transaction, cancellationToken: ct));
        if (affected != 1) throw new PdmConflictException("验证计划已变化，请刷新后重试。");
        await InsertItemsAsync(connection, transaction, plan.Id, plan.Items.Skip(previous.Items.Count).ToArray(), ct);
    }

    public async Task<ProjectValidationPlan> SubmitAsync(Guid planId, long expectedRowVersion, string workflowCode, int workflowVersion, IReadOnlyList<ValidationPlanApprovalTask> tasks, string actor, DateTimeOffset submittedAt, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var affected = await connection.ExecuteAsync(new CommandDefinition(
            $"UPDATE {tablePrefix}project_validation_plan SET state='PendingApproval',workflow_code=@WorkflowCode,workflow_version=@WorkflowVersion,submitted_by=@Actor,submitted_at=@SubmittedAt,effective_by=NULL,effective_at=NULL,updated_by=@Actor,updated_at=@SubmittedAt,row_version=row_version+1 WHERE id=@PlanId AND state IN ('Draft','Rejected') AND row_version=@ExpectedRowVersion",
            new { PlanId = planId, ExpectedRowVersion = expectedRowVersion, WorkflowCode = workflowCode, WorkflowVersion = workflowVersion, Actor = actor, SubmittedAt = submittedAt.UtcDateTime }, transaction, cancellationToken: cancellationToken));
        if (affected == 0) throw new PdmConflictException("验证计划状态已变化，请刷新后重试。");
        await connection.ExecuteAsync(new CommandDefinition($"DELETE FROM {tablePrefix}validation_plan_approval_task WHERE plan_id=@PlanId", new { PlanId = planId }, transaction, cancellationToken: cancellationToken));
        await connection.ExecuteAsync(new CommandDefinition(
            $"INSERT INTO {tablePrefix}validation_plan_approval_task(id,plan_id,step_order,stage,step_name,assignee,decision,decision_by,decision_comment,created_at,decided_at,emergency_roles_json,participants_json) VALUES(@Id,@PlanId,@StepOrder,@Stage,@StepName,@Assignee,@Decision,@DecisionBy,@DecisionComment,@CreatedAt,@DecidedAt,@EmergencyRolesJson,@ParticipantsJson)",
            tasks.Select(task => new { task.Id, task.PlanId, task.StepOrder, Stage = task.Stage.ToString(), task.StepName, task.Assignee, ParticipantsJson = ApprovalGroupJson.Write(task.Participants), EmergencyRolesJson = task.EmergencyRoleCodes is null ? null : JsonSerializer.Serialize(task.EmergencyRoleCodes), Decision = task.Decision?.ToString(), task.DecisionBy, task.DecisionComment, CreatedAt = task.CreatedAt.UtcDateTime, DecidedAt = task.DecidedAt?.UtcDateTime }), transaction, cancellationToken: cancellationToken));
        await transaction.CommitAsync(cancellationToken);
        return await FindPlanByIdAsync(connection, null, planId, cancellationToken) ?? throw new PdmNotFoundException("验证计划不存在。");
    }

    public async Task<ProjectValidationPlan> DecideAsync(Guid taskId, string actor, ApprovalDecision decision, string? comment, DateTimeOffset decidedAt, CancellationToken cancellationToken, bool emergencySubstitute = false, string? businessNote = null)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var task = await connection.QuerySingleOrDefaultAsync<ApprovalTaskRow>(new CommandDefinition(
            $"SELECT id,plan_id,step_order,stage,step_name,assignee,decision,decision_by,decision_comment,created_at,decided_at,emergency_roles_json,participants_json FROM {tablePrefix}validation_plan_approval_task WHERE id=@TaskId FOR UPDATE",
            new { TaskId = taskId }, transaction, cancellationToken: cancellationToken)) ?? throw new PdmNotFoundException("验证计划审批任务不存在。");
        var plan = await connection.QuerySingleAsync<PlanRow>(new CommandDefinition(PlanSelect + " WHERE id=@PlanId FOR UPDATE", new { PlanId = task.PlanId }, transaction, cancellationToken: cancellationToken));
        if (plan.State != ProjectValidationPlanState.PendingApproval.ToString() || task.Decision is not null) throw new PdmConflictException("验证计划审批状态已变化。");
        var earlierPending = await connection.ExecuteScalarAsync<int>(new CommandDefinition(
            $"SELECT COUNT(*) FROM {tablePrefix}validation_plan_approval_task WHERE plan_id=@PlanId AND step_order<@StepOrder AND decision IS NULL",
            new { task.PlanId, task.StepOrder }, transaction, cancellationToken: cancellationToken));
        if (earlierPending > 0) throw new PdmConflictException("当前尚未到达该审批节点。");
        var signed = ApprovalNodeRules.Sign(ApprovalGroupJson.Read(task.ParticipantsJson), actor, decision, comment, decidedAt, emergencySubstitute, out var waiting, businessNote);
        if (signed is not null)
            await connection.ExecuteAsync(new CommandDefinition($"UPDATE {tablePrefix}validation_plan_approval_task SET participants_json=@Json WHERE id=@TaskId",
                new { Json = ApprovalGroupJson.Write(signed), TaskId = taskId }, transaction, cancellationToken: cancellationToken));
        if (waiting)
        {
            var pending = await FindPlanByIdAsync(connection, transaction, task.PlanId, cancellationToken) ?? throw new PdmNotFoundException("验证计划不存在。");
            await transaction.CommitAsync(cancellationToken);
            return pending;
        }
        await connection.ExecuteAsync(new CommandDefinition(
            $"UPDATE {tablePrefix}validation_plan_approval_task SET decision=@Decision,decision_by=@Actor,decision_comment=@Comment,decided_at=@DecidedAt WHERE id=@TaskId AND decision IS NULL",
            new { TaskId = taskId, Decision = decision.ToString(), Actor = actor, Comment = comment, DecidedAt = decidedAt.UtcDateTime }, transaction, cancellationToken: cancellationToken));
        var remaining = decision == ApprovalDecision.Approved
            ? await connection.ExecuteScalarAsync<int>(new CommandDefinition($"SELECT COUNT(*) FROM {tablePrefix}validation_plan_approval_task WHERE plan_id=@PlanId AND decision IS NULL", new { PlanId = task.PlanId }, transaction, cancellationToken: cancellationToken))
            : 1;
        var nextState = decision == ApprovalDecision.Rejected ? "Rejected" : remaining == 0 ? "Effective" : "PendingApproval";
        if (nextState == "Effective")
            await connection.ExecuteAsync(new CommandDefinition($"UPDATE {tablePrefix}project_validation_plan SET state='Superseded',row_version=row_version+1 WHERE project_id=@ProjectId AND state='Effective' AND id<>@PlanId", new { plan.ProjectId, PlanId = task.PlanId }, transaction, cancellationToken: cancellationToken));
        var updated = await connection.ExecuteAsync(new CommandDefinition(
            $"UPDATE {tablePrefix}project_validation_plan SET state=@State,updated_by=@Actor,updated_at=@DecidedAt,effective_by=@EffectiveBy,effective_at=@EffectiveAt,row_version=row_version+1 WHERE id=@PlanId AND state='PendingApproval'",
            new { PlanId = task.PlanId, State = nextState, Actor = actor, DecidedAt = decidedAt.UtcDateTime, EffectiveBy = nextState == "Effective" ? actor : null, EffectiveAt = nextState == "Effective" ? decidedAt.UtcDateTime : (DateTime?)null }, transaction, cancellationToken: cancellationToken));
        if (updated != 1) throw new PdmConflictException("验证计划审批状态已变化。");
        await transaction.CommitAsync(cancellationToken);
        return await FindPlanByIdAsync(connection, null, task.PlanId, cancellationToken) ?? throw new PdmNotFoundException("验证计划不存在。");
    }

    public async Task<IReadOnlyList<PendingValidationPlanApprovalTask>> ListPendingApprovalTasksAsync(string actor, bool includeAll, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var rows = await connection.QueryAsync<PendingTaskRow>(new CommandDefinition(
            $"""
            SELECT task.id,task.plan_id,plan.project_id,plan.revision_number,plan.submitted_by,task.stage,task.step_name,task.assignee,task.participants_json,task.created_at
            FROM {tablePrefix}validation_plan_approval_task task
            JOIN {tablePrefix}project_validation_plan plan ON plan.id=task.plan_id
            WHERE plan.state='PendingApproval' AND task.decision IS NULL
              AND (@IncludeAll OR task.assignee=@Actor OR task.participants_json IS NOT NULL)
              AND NOT EXISTS (SELECT 1 FROM {tablePrefix}validation_plan_approval_task earlier WHERE earlier.plan_id=task.plan_id AND earlier.step_order<task.step_order AND earlier.decision IS NULL)
            ORDER BY task.created_at
            """, new { Actor = actor, IncludeAll = includeAll }, cancellationToken: cancellationToken));
        return rows.Select(row => new PendingValidationPlanApprovalTask(row.Id, row.PlanId, row.ProjectId, row.RevisionNumber, Enum.Parse<ApprovalStage>(row.Stage), row.StepName, row.Assignee, Utc(row.CreatedAt)) { SubmittedBy = row.SubmittedBy, Participants = ApprovalGroupJson.Read(row.ParticipantsJson) }).Where(task => includeAll || task.CanSign(actor)).ToArray();
    }

    public async Task<ProjectValidationPlan> WithdrawAsync(Guid planId, long expectedRowVersion, string actor, DateTimeOffset at, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var affected = await connection.ExecuteAsync(new CommandDefinition(
            $"UPDATE {tablePrefix}project_validation_plan SET state='Draft',updated_by=@Actor,updated_at=@At,row_version=row_version+1 WHERE id=@PlanId AND state='PendingApproval' AND row_version=@ExpectedRowVersion",
            new { PlanId = planId, Actor = actor, At = at.UtcDateTime, ExpectedRowVersion = expectedRowVersion }, cancellationToken: cancellationToken));
        if (affected != 1) throw new PdmConflictException("验证计划审批状态已变化。");
        return await FindPlanByIdAsync(planId, cancellationToken) ?? throw new PdmNotFoundException("验证计划不存在。");
    }

    public async Task<ProjectValidationPlan> TransferAsync(Guid taskId, string currentAssignee, string newAssignee, DateTimeOffset at, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var task = await connection.QuerySingleOrDefaultAsync<ApprovalTaskRow>(new CommandDefinition(
            $"SELECT id,plan_id,step_order,stage,step_name,assignee,decision,decision_by,decision_comment,created_at,decided_at,emergency_roles_json,participants_json FROM {tablePrefix}validation_plan_approval_task WHERE id=@TaskId FOR UPDATE",
            new { TaskId = taskId }, transaction, cancellationToken: cancellationToken)) ?? throw new PdmNotFoundException("验证计划审批任务不存在。");
        var plan = await connection.QuerySingleAsync<PlanRow>(new CommandDefinition(PlanSelect + " WHERE id=@PlanId FOR UPDATE", new { PlanId = task.PlanId }, transaction, cancellationToken: cancellationToken));
        var earlierPending = await connection.ExecuteScalarAsync<int>(new CommandDefinition(
            $"SELECT COUNT(*) FROM {tablePrefix}validation_plan_approval_task WHERE plan_id=@PlanId AND step_order<@StepOrder AND decision IS NULL",
            new { task.PlanId, task.StepOrder }, transaction, cancellationToken: cancellationToken));
        if (plan.State != "PendingApproval" || task.Decision is not null || earlierPending > 0 || !string.Equals(task.Assignee, currentAssignee, StringComparison.OrdinalIgnoreCase))
            throw new PdmConflictException("验证计划审批任务已变化。");
        await connection.ExecuteAsync(new CommandDefinition(
            $"UPDATE {tablePrefix}validation_plan_approval_task SET assignee=@NewAssignee,participants_json=JSON_SET(participants_json,'$.Members',JSON_ARRAY(@NewAssignee)) WHERE id=@TaskId",
            new { TaskId = taskId, NewAssignee = newAssignee }, transaction, cancellationToken: cancellationToken));
        await connection.ExecuteAsync(new CommandDefinition(
            $"UPDATE {tablePrefix}project_validation_plan SET updated_by=@Actor,updated_at=@At,row_version=row_version+1 WHERE id=@PlanId",
            new { PlanId = task.PlanId, Actor = currentAssignee, At = at.UtcDateTime }, transaction, cancellationToken: cancellationToken));
        await transaction.CommitAsync(cancellationToken);
        return await FindPlanByIdAsync(task.PlanId, cancellationToken) ?? throw new PdmNotFoundException("验证计划不存在。");
    }

    public async Task<ValidationPlanAttachment> AddAttachmentAsync(ValidationPlanAttachment attachment, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await connection.ExecuteAsync(new CommandDefinition(
            $"INSERT INTO {tablePrefix}validation_plan_attachment(id,plan_id,attachment_kind,original_file_name,file_version,storage_relative_path,file_length,sha256,uploaded_by,uploaded_at) VALUES(@Id,@PlanId,@Kind,@OriginalFileName,@FileVersion,@StorageRelativePath,@FileLength,@Sha256,@UploadedBy,@UploadedAt)",
            new { attachment.Id, attachment.PlanId, Kind = attachment.Kind.ToString(), attachment.OriginalFileName, attachment.FileVersion, attachment.StorageRelativePath, attachment.FileLength, attachment.Sha256, attachment.UploadedBy, UploadedAt = attachment.UploadedAt.UtcDateTime }, transaction, cancellationToken: cancellationToken));
        await connection.ExecuteAsync(new CommandDefinition($"UPDATE {tablePrefix}project_validation_plan SET row_version=row_version+1 WHERE id=@PlanId", new { attachment.PlanId }, transaction, cancellationToken: cancellationToken));
        await transaction.CommitAsync(cancellationToken);
        return attachment;
    }

    public async Task<IReadOnlyList<ValidationPlanExecutionRecord>> ListExecutionRecordsAsync(Guid planId, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var records = (await connection.QueryAsync<ExecutionRecordRow>(new CommandDefinition(
            $"SELECT id,plan_id,source_attachment_id,source_file_name,ocr_text,confirmed_by,confirmed_at FROM {tablePrefix}validation_plan_execution_record WHERE plan_id=@PlanId ORDER BY confirmed_at DESC",
            new { PlanId = planId }, cancellationToken: cancellationToken))).ToArray();
        if (records.Length == 0) return [];
        var ids = records.Select(item => item.Id).ToArray();
        var items = (await connection.QueryAsync<ExecutionItemRow>(new CommandDefinition(
            $"SELECT id,execution_record_id,plan_item_id,match_confidence,source_text,recognized_result,recognized_validation_date,recognized_responsible_person,recognized_remark,result,validation_date,responsible_person,remark FROM {tablePrefix}validation_plan_execution_item WHERE execution_record_id IN @Ids ORDER BY execution_record_id,id",
            new { Ids = ids }, cancellationToken: cancellationToken))).ToLookup(item => item.ExecutionRecordId);
        return records.Select(record => MapExecutionRecord(record, items[record.Id])).ToArray();
    }

    public async Task<ValidationPlanExecutionRecord> AddExecutionRecordAsync(ValidationPlanExecutionRecord record, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await connection.ExecuteAsync(new CommandDefinition(
            $"INSERT INTO {tablePrefix}validation_plan_execution_record(id,plan_id,source_attachment_id,source_file_name,ocr_text,confirmed_by,confirmed_at) VALUES(@Id,@PlanId,@SourceAttachmentId,@SourceFileName,@OcrText,@ConfirmedBy,@ConfirmedAt)",
            new { record.Id, record.PlanId, record.SourceAttachmentId, record.SourceFileName, record.OcrText, record.ConfirmedBy, ConfirmedAt = record.ConfirmedAt.UtcDateTime }, transaction, cancellationToken: cancellationToken));
        if (record.Items.Count > 0)
        {
            await connection.ExecuteAsync(new CommandDefinition(
                $"INSERT INTO {tablePrefix}validation_plan_execution_item(id,execution_record_id,plan_item_id,match_confidence,source_text,recognized_result,recognized_validation_date,recognized_responsible_person,recognized_remark,result,validation_date,responsible_person,remark) VALUES(@Id,@ExecutionRecordId,@PlanItemId,@MatchConfidence,@SourceText,@RecognizedResult,@RecognizedValidationDate,@RecognizedResponsiblePerson,@RecognizedRemark,@Result,@ValidationDate,@ResponsiblePerson,@Remark)",
                record.Items.Select(item => new { item.Id, item.ExecutionRecordId, item.PlanItemId, item.MatchConfidence, item.SourceText, item.RecognizedResult, RecognizedValidationDate = ToDateTime(item.RecognizedValidationDate), item.RecognizedResponsiblePerson, item.RecognizedRemark, item.Result, ValidationDate = ToDateTime(item.ValidationDate), item.ResponsiblePerson, item.Remark }),
                transaction, cancellationToken: cancellationToken));
        }
        await transaction.CommitAsync(cancellationToken);
        return record;
    }

    private string CategorySelect =>
        "SELECT c.id,c.group_id,c.name,c.sort_order,c.is_active,c.note,c.created_by,c.created_at,c.updated_by,c.updated_at,c.row_version," +
        $"(SELECT COUNT(*) FROM {tablePrefix}validation_check_item i WHERE i.category_id=c.id) item_count," +
        $"(SELECT COUNT(*) FROM {tablePrefix}project_validation_plan_item p WHERE p.catalog_category_id=c.id) reference_count FROM {tablePrefix}validation_check_category c";

    private string ItemSelect =>
        "SELECT i.id,i.category_id,i.content,i.default_information_source,i.sort_order,i.is_active,i.note,i.created_by,i.created_at,i.updated_by,i.updated_at,i.row_version," +
        $"(SELECT COUNT(*) FROM {tablePrefix}project_validation_plan_item p WHERE p.catalog_item_id=i.id) + {(tablePrefix.Length == 0 ? "(SELECT COUNT(*) FROM material_validation_link v WHERE v.catalog_item_id=i.id)" : "0")} reference_count FROM {tablePrefix}validation_check_item i";

    private async Task<ValidationCheckCategory?> FindCategoryAsync(MySqlConnection connection, Guid id, CancellationToken cancellationToken) =>
        MapCategory(await connection.QuerySingleOrDefaultAsync<CategoryRow>(new CommandDefinition(CategorySelect + " WHERE c.id=@Id", new { Id = id }, cancellationToken: cancellationToken)));

    private async Task<ValidationCheckItem?> FindItemAsync(MySqlConnection connection, Guid id, CancellationToken cancellationToken) =>
        MapItem(await connection.QuerySingleOrDefaultAsync<ItemRow>(new CommandDefinition(ItemSelect + " WHERE i.id=@Id", new { Id = id }, cancellationToken: cancellationToken)));

    private async Task<ProjectValidationPlan?> FindPlanByIdAsync(MySqlConnection connection, MySqlTransaction? transaction, Guid planId, CancellationToken cancellationToken)
    {
        var row = await connection.QuerySingleOrDefaultAsync<PlanRow>(new CommandDefinition(
            PlanSelect + " WHERE id=@PlanId",
            new { PlanId = planId }, transaction, cancellationToken: cancellationToken));
        if (row is null) return null;
        var itemRows = await connection.QueryAsync<PlanItemRow>(new CommandDefinition(
            $"SELECT id,catalog_category_id,catalog_item_id,category_name,validation_content,validation_standard,information_source,validation_date,result,reviewer,responsible_person,remark,sort_order,source_adoption_id FROM {tablePrefix}project_validation_plan_item WHERE plan_id=@PlanId ORDER BY sort_order,id",
            new { PlanId = row.Id }, transaction, cancellationToken: cancellationToken));
        var taskRows = await connection.QueryAsync<ApprovalTaskRow>(new CommandDefinition(
            $"SELECT id,plan_id,step_order,stage,step_name,assignee,decision,decision_by,decision_comment,created_at,decided_at,emergency_roles_json,participants_json FROM {tablePrefix}validation_plan_approval_task WHERE plan_id=@PlanId ORDER BY step_order",
            new { PlanId = row.Id }, transaction, cancellationToken: cancellationToken));
        var attachmentRows = await connection.QueryAsync<AttachmentRow>(new CommandDefinition(
            $"SELECT id,plan_id,attachment_kind,original_file_name,file_version,storage_relative_path,file_length,sha256,uploaded_by,uploaded_at FROM {tablePrefix}validation_plan_attachment WHERE plan_id=@PlanId ORDER BY uploaded_at DESC",
            new { PlanId = row.Id }, transaction, cancellationToken: cancellationToken));
        return new(row.Id, row.ProjectId, row.RevisionNumber, Enum.Parse<ProjectValidationPlanState>(row.State), row.PreparedBy, ToDateOnly(row.ValidationDate), itemRows.Select(MapPlanItem).ToArray(),
            taskRows.Select(MapApprovalTask).ToArray(), attachmentRows.Select(MapAttachment).ToArray(), row.CreatedBy, Utc(row.CreatedAt), row.UpdatedBy, Utc(row.UpdatedAt), row.RowVersion)
        {
            WorkflowCode = row.WorkflowCode,
            WorkflowVersion = row.WorkflowVersion,
            SubmittedBy = row.SubmittedBy,
            SubmittedAt = row.SubmittedAt is null ? null : Utc(row.SubmittedAt.Value),
            EffectiveBy = row.EffectiveBy,
            EffectiveAt = row.EffectiveAt is null ? null : Utc(row.EffectiveAt.Value)
        };
    }

    private Task InsertPlanAsync(MySqlConnection connection, MySqlTransaction transaction, ProjectValidationPlan plan, CancellationToken cancellationToken) =>
        connection.ExecuteAsync(new CommandDefinition(
            $"INSERT INTO {tablePrefix}project_validation_plan(id,project_id,revision_number,state,prepared_by,validation_date,workflow_code,workflow_version,submitted_by,submitted_at,effective_by,effective_at,created_by,created_at,updated_by,updated_at,row_version) VALUES(@Id,@ProjectId,@RevisionNumber,@State,@PreparedBy,@ValidationDate,@WorkflowCode,@WorkflowVersion,@SubmittedBy,@SubmittedAt,@EffectiveBy,@EffectiveAt,@CreatedBy,@CreatedAt,@UpdatedBy,@UpdatedAt,1)",
            new { plan.Id, plan.ProjectId, plan.RevisionNumber, State = plan.State.ToString(), plan.PreparedBy, ValidationDate = ToDateTime(plan.ValidationDate), plan.WorkflowCode, plan.WorkflowVersion, plan.SubmittedBy, SubmittedAt = plan.SubmittedAt?.UtcDateTime, plan.EffectiveBy, EffectiveAt = plan.EffectiveAt?.UtcDateTime, plan.CreatedBy, CreatedAt = plan.CreatedAt.UtcDateTime, plan.UpdatedBy, UpdatedAt = plan.UpdatedAt.UtcDateTime }, transaction, cancellationToken: cancellationToken));

    private async Task InsertItemsAsync(MySqlConnection connection, MySqlTransaction transaction, Guid planId,
        IReadOnlyList<ProjectValidationPlanItem> items, CancellationToken ct, bool updateExisting = false)
    {
        foreach (var batch in items.Chunk(PlanItemInsertBatchSize))
        {
            var parameters = new DynamicParameters();
            parameters.Add("planId", planId);
            var values = new string[batch.Length];
            for (var index = 0; index < batch.Length; index++)
            {
                var item = batch[index];
                object?[] data = [item.Id, item.CatalogCategoryId, item.CatalogItemId, item.CategoryName,
                    item.ValidationContent, item.ValidationStandard, item.InformationSource, ToDateTime(item.ValidationDate),
                    item.Result, item.Reviewer, item.ResponsiblePerson, item.Remark, item.SortOrder, item.SourceAdoptionId];
                for (var column = 0; column < PlanItemParameterNames.Length; column++)
                    parameters.Add(PlanItemParameterNames[column] + index, data[column]);
                values[index] = $"(@planId,{string.Join(",", PlanItemParameterNames.Select(name => $"@{name}{index}"))})";
            }
            var statement = $"INSERT INTO {tablePrefix}project_validation_plan_item(plan_id,id,catalog_category_id,catalog_item_id,category_name,validation_content,validation_standard,information_source,validation_date,result,reviewer,responsible_person,remark,sort_order,source_adoption_id) VALUES {string.Join(",", values)}";
            if (updateExisting)
                statement += " ON DUPLICATE KEY UPDATE validation_content=VALUES(validation_content),validation_standard=VALUES(validation_standard),information_source=VALUES(information_source),validation_date=VALUES(validation_date),result=VALUES(result),reviewer=VALUES(reviewer),responsible_person=VALUES(responsible_person),remark=VALUES(remark),sort_order=VALUES(sort_order)";
            await connection.ExecuteAsync(new CommandDefinition(statement, parameters, transaction, cancellationToken: ct));
        }
    }

    private static object ToCategoryParameters(ValidationCheckCategory category) => new { category.Id, category.GroupId, category.Name, category.SortOrder, category.IsActive, category.Note, category.CreatedBy, CreatedAt = category.CreatedAt.UtcDateTime, category.UpdatedBy, UpdatedAt = category.UpdatedAt.UtcDateTime };
    private static object ToItemParameters(ValidationCheckItem item) => new { item.Id, item.CategoryId, item.Content, item.DefaultInformationSource, item.SortOrder, item.IsActive, item.Note, item.CreatedBy, CreatedAt = item.CreatedAt.UtcDateTime, item.UpdatedBy, UpdatedAt = item.UpdatedAt.UtcDateTime };
    private static ValidationCheckCategory? MapCategory(CategoryRow? row) => row is null ? null :
        new ValidationCheckCategory(row.Id, row.Name, row.SortOrder, row.IsActive, row.Note, row.ItemCount, row.ReferenceCount,
            row.CreatedBy, Utc(row.CreatedAt), row.UpdatedBy, Utc(row.UpdatedAt), row.RowVersion) { GroupId = row.GroupId };
    private static ValidationCheckItem? MapItem(ItemRow? row) => row is null ? null : new(row.Id, row.CategoryId, row.Content, row.DefaultInformationSource, row.SortOrder, row.IsActive, row.Note, row.ReferenceCount, row.CreatedBy, Utc(row.CreatedAt), row.UpdatedBy, Utc(row.UpdatedAt), row.RowVersion);
    private static ProjectValidationPlanItem MapPlanItem(PlanItemRow row) => new(row.Id, row.CatalogCategoryId, row.CatalogItemId, row.CategoryName, row.ValidationContent, row.InformationSource, ToDateOnly(row.ValidationDate), row.Result, row.Reviewer, row.ResponsiblePerson, row.Remark, row.SortOrder, row.ValidationStandard) { SourceAdoptionId = row.SourceAdoptionId };
    private static ValidationPlanApprovalTask MapApprovalTask(ApprovalTaskRow row) => new(row.Id, row.PlanId, row.StepOrder, Enum.Parse<ApprovalStage>(row.Stage), row.StepName, row.Assignee,
        row.Decision is null ? null : Enum.Parse<ApprovalDecision>(row.Decision), row.DecisionBy, row.DecisionComment, Utc(row.CreatedAt), row.DecidedAt is null ? null : Utc(row.DecidedAt.Value)) { Participants = ApprovalGroupJson.Read(row.ParticipantsJson), EmergencyRoleCodes = row.EmergencyRolesJson is null ? null : JsonSerializer.Deserialize<string[]>(row.EmergencyRolesJson) };
    private static ValidationPlanAttachment MapAttachment(AttachmentRow row) => new(row.Id, row.PlanId, Enum.Parse<ValidationPlanAttachmentKind>(row.AttachmentKind), row.OriginalFileName, row.FileVersion, row.StorageRelativePath, row.FileLength, row.Sha256, row.UploadedBy, Utc(row.UploadedAt));
    private static ValidationPlanExecutionRecord MapExecutionRecord(ExecutionRecordRow row, IEnumerable<ExecutionItemRow> items) =>
        new(row.Id, row.PlanId, row.SourceAttachmentId, row.SourceFileName, row.OcrText, items.Select(MapExecutionItem).ToArray(), row.ConfirmedBy, Utc(row.ConfirmedAt));
    private static ValidationPlanExecutionItem MapExecutionItem(ExecutionItemRow row) =>
        new(row.Id, row.ExecutionRecordId, row.PlanItemId, row.MatchConfidence, row.SourceText, row.RecognizedResult, ToDateOnly(row.RecognizedValidationDate), row.RecognizedResponsiblePerson, row.RecognizedRemark, row.Result, ToDateOnly(row.ValidationDate), row.ResponsiblePerson, row.Remark);
    private static DateTimeOffset Utc(DateTime value) => new(DateTime.SpecifyKind(value, DateTimeKind.Utc));
    private static DateTime? ToDateTime(DateOnly? value) => value?.ToDateTime(TimeOnly.MinValue);
    private static DateOnly? ToDateOnly(DateTime? value) => value is null ? null : DateOnly.FromDateTime(value.Value);

    private async Task<MySqlConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var connection = new MySqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        return connection;
    }

    private sealed class CategoryRow
    {
        public Guid Id { get; init; }
        public Guid? GroupId { get; init; }
        public string Name { get; init; } = string.Empty;
        public int SortOrder { get; init; }
        public bool IsActive { get; init; }
        public string? Note { get; init; }
        public int ItemCount { get; init; }
        public int ReferenceCount { get; init; }
        public string CreatedBy { get; init; } = string.Empty;
        public DateTime CreatedAt { get; init; }
        public string UpdatedBy { get; init; } = string.Empty;
        public DateTime UpdatedAt { get; init; }
        public long RowVersion { get; init; }
    }

    private sealed class ItemRow
    {
        public Guid Id { get; init; }
        public Guid CategoryId { get; init; }
        public string Content { get; init; } = string.Empty;
        public string DefaultInformationSource { get; init; } = string.Empty;
        public int SortOrder { get; init; }
        public bool IsActive { get; init; }
        public string? Note { get; init; }
        public int ReferenceCount { get; init; }
        public string CreatedBy { get; init; } = string.Empty;
        public DateTime CreatedAt { get; init; }
        public string UpdatedBy { get; init; } = string.Empty;
        public DateTime UpdatedAt { get; init; }
        public long RowVersion { get; init; }
    }

    private sealed class PlanSummaryRow
    {
        public Guid Id { get; init; }
        public Guid ProjectId { get; init; }
        public int RevisionNumber { get; init; }
        public string State { get; init; } = string.Empty;
        public string? PreparedBy { get; init; }
        public DateTime? ValidationDate { get; init; }
        public int ItemCount { get; init; }
        public DateTime UpdatedAt { get; init; }
        public long RowVersion { get; init; }
    }

    private sealed class PlanRow
    {
        public Guid Id { get; init; }
        public Guid ProjectId { get; init; }
        public int RevisionNumber { get; init; }
        public string State { get; init; } = string.Empty;
        public string? PreparedBy { get; init; }
        public DateTime? ValidationDate { get; init; }
        public string? WorkflowCode { get; init; }
        public int? WorkflowVersion { get; init; }
        public string? SubmittedBy { get; init; }
        public DateTime? SubmittedAt { get; init; }
        public string? EffectiveBy { get; init; }
        public DateTime? EffectiveAt { get; init; }
        public string CreatedBy { get; init; } = string.Empty;
        public DateTime CreatedAt { get; init; }
        public string UpdatedBy { get; init; } = string.Empty;
        public DateTime UpdatedAt { get; init; }
        public long RowVersion { get; init; }
    }

    private sealed class PlanItemRow
    {
        public Guid? SourceAdoptionId { get; set; }
        public Guid Id { get; init; }
        public Guid? CatalogCategoryId { get; init; }
        public Guid? CatalogItemId { get; init; }
        public string CategoryName { get; init; } = string.Empty;
        public string ValidationContent { get; init; } = string.Empty;
        public string? ValidationStandard { get; init; }
        public string? InformationSource { get; init; }
        public DateTime? ValidationDate { get; init; }
        public string? Result { get; init; }
        public string? Reviewer { get; init; }
        public string? ResponsiblePerson { get; init; }
        public string? Remark { get; init; }
        public int SortOrder { get; init; }
    }

    private sealed class ApprovalTaskRow
    {
        public string? ParticipantsJson { get; init; }
        public string? EmergencyRolesJson { get; init; }
        public Guid Id { get; init; }
        public Guid PlanId { get; init; }
        public int StepOrder { get; init; }
        public string Stage { get; init; } = string.Empty;
        public string StepName { get; init; } = string.Empty;
        public string Assignee { get; init; } = string.Empty;
        public string? Decision { get; init; }
        public string? DecisionBy { get; init; }
        public string? DecisionComment { get; init; }
        public DateTime CreatedAt { get; init; }
        public DateTime? DecidedAt { get; init; }
    }

    private sealed class AttachmentRow
    {
        public Guid Id { get; init; }
        public Guid PlanId { get; init; }
        public string AttachmentKind { get; init; } = string.Empty;
        public string OriginalFileName { get; init; } = string.Empty;
        public int FileVersion { get; init; }
        public string StorageRelativePath { get; init; } = string.Empty;
        public long FileLength { get; init; }
        public string Sha256 { get; init; } = string.Empty;
        public string UploadedBy { get; init; } = string.Empty;
        public DateTime UploadedAt { get; init; }
    }

    private sealed class PendingTaskRow
    {
        public string? SubmittedBy { get; init; }
        public string? ParticipantsJson { get; init; }
        public Guid Id { get; init; }
        public Guid PlanId { get; init; }
        public Guid ProjectId { get; init; }
        public int RevisionNumber { get; init; }
        public string Stage { get; init; } = string.Empty;
        public string StepName { get; init; } = string.Empty;
        public string Assignee { get; init; } = string.Empty;
        public DateTime CreatedAt { get; init; }
    }

    private sealed class ExecutionRecordRow
    {
        public Guid Id { get; init; }
        public Guid PlanId { get; init; }
        public Guid SourceAttachmentId { get; init; }
        public string SourceFileName { get; init; } = string.Empty;
        public string OcrText { get; init; } = string.Empty;
        public string ConfirmedBy { get; init; } = string.Empty;
        public DateTime ConfirmedAt { get; init; }
    }

    private sealed class ExecutionItemRow
    {
        public Guid Id { get; init; }
        public Guid ExecutionRecordId { get; init; }
        public Guid PlanItemId { get; init; }
        public decimal MatchConfidence { get; init; }
        public string SourceText { get; init; } = string.Empty;
        public string? RecognizedResult { get; init; }
        public DateTime? RecognizedValidationDate { get; init; }
        public string? RecognizedResponsiblePerson { get; init; }
        public string? RecognizedRemark { get; init; }
        public string? Result { get; init; }
        public DateTime? ValidationDate { get; init; }
        public string? ResponsiblePerson { get; init; }
        public string? Remark { get; init; }
    }

    private string PlanSelect => $"SELECT id,project_id,revision_number,state,prepared_by,validation_date,workflow_code,workflow_version,submitted_by,submitted_at,effective_by,effective_at,created_by,created_at,updated_by,updated_at,row_version FROM {tablePrefix}project_validation_plan";
}
