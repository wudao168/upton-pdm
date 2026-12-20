using System.Security.Claims;
using System.Text.Json.Serialization;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;
using Upton.Pdm.Infrastructure;

namespace Upton.Pdm.Api;

public static class ValidationPlanEndpointExtensions
{
    public static void MapValidationPlanEndpoints(this WebApplication app)
    {
        Map(app, false);
        Map(app, true);
    }

    private static void Map(WebApplication app, bool qualityAcceptance)
    {
        var api = app.MapGroup(qualityAcceptance ? "/api/quality" : "/api").RequireAuthorization();

        api.MapGet("/validation-check-catalog", async (bool? includeInactive, HttpContext context, IServiceProvider services, CancellationToken cancellationToken) =>
        {
            var service = qualityAcceptance ? services.GetRequiredKeyedService<ValidationPlanService>("quality") : services.GetRequiredService<ValidationPlanService>();
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(await service.ListCatalogAsync(includeInactive ?? false, actor, role, cancellationToken));
        });

        api.MapPost("/validation-check-catalog/groups", async (SaveValidationCheckGroupRequest request,
            HttpContext context, IServiceProvider services, CancellationToken ct) =>
        {
            var service = qualityAcceptance ? services.GetRequiredKeyedService<ValidationPlanService>("quality") : services.GetRequiredService<ValidationPlanService>();
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(await service.SaveCatalogGroupAsync(null, request.Name, request.ExpectedRowVersion, actor, role, ct));
        });

        api.MapPut("/validation-check-catalog/groups/{groupId:guid}", async (Guid groupId, SaveValidationCheckGroupRequest request,
            HttpContext context, IServiceProvider services, CancellationToken ct) =>
        {
            var service = qualityAcceptance ? services.GetRequiredKeyedService<ValidationPlanService>("quality") : services.GetRequiredService<ValidationPlanService>();
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(await service.SaveCatalogGroupAsync(groupId, request.Name, request.ExpectedRowVersion, actor, role, ct));
        });

        api.MapDelete("/validation-check-catalog/groups/{groupId:guid}", async (Guid groupId, long? expectedRowVersion,
            HttpContext context, IServiceProvider services, CancellationToken ct) =>
        {
            var service = qualityAcceptance ? services.GetRequiredKeyedService<ValidationPlanService>("quality") : services.GetRequiredService<ValidationPlanService>();
            var (actor, role) = CurrentUser(context.User);
            await service.DeleteCatalogGroupAsync(groupId, expectedRowVersion ?? 0, actor, role, ct);
            return Results.NoContent();
        });

        api.MapPost("/validation-check-catalog/categories", async (SaveValidationCheckCategoryRequest request, HttpContext context, IServiceProvider services, CancellationToken cancellationToken) =>
        {
            var service = qualityAcceptance ? services.GetRequiredKeyedService<ValidationPlanService>("quality") : services.GetRequiredService<ValidationPlanService>();
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(await service.SaveCategoryAsync(null, request.ToCommand(), actor, role, cancellationToken));
        });

        api.MapPut("/validation-check-catalog/categories/{categoryId:guid}", async (Guid categoryId, SaveValidationCheckCategoryRequest request, HttpContext context, IServiceProvider services, CancellationToken cancellationToken) =>
        {
            var service = qualityAcceptance ? services.GetRequiredKeyedService<ValidationPlanService>("quality") : services.GetRequiredService<ValidationPlanService>();
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(await service.SaveCategoryAsync(categoryId, request.ToCommand(), actor, role, cancellationToken));
        });

        api.MapDelete("/validation-check-catalog/categories/{categoryId:guid}", async (Guid categoryId, long expectedRowVersion, HttpContext context, IServiceProvider services, CancellationToken cancellationToken) =>
        {
            var service = qualityAcceptance ? services.GetRequiredKeyedService<ValidationPlanService>("quality") : services.GetRequiredService<ValidationPlanService>();
            var (actor, role) = CurrentUser(context.User);
            await service.DeleteCategoryAsync(categoryId, expectedRowVersion, actor, role, cancellationToken);
            return Results.NoContent();
        });

        api.MapPost("/validation-check-catalog/items", async (SaveValidationCheckItemRequest request, HttpContext context, IServiceProvider services, CancellationToken cancellationToken) =>
        {
            var service = qualityAcceptance ? services.GetRequiredKeyedService<ValidationPlanService>("quality") : services.GetRequiredService<ValidationPlanService>();
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(await service.SaveItemAsync(null, request.ToCommand(), actor, role, cancellationToken));
        });

        api.MapPut("/validation-check-catalog/items/{itemId:guid}", async (Guid itemId, SaveValidationCheckItemRequest request, HttpContext context, IServiceProvider services, CancellationToken cancellationToken) =>
        {
            var service = qualityAcceptance ? services.GetRequiredKeyedService<ValidationPlanService>("quality") : services.GetRequiredService<ValidationPlanService>();
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(await service.SaveItemAsync(itemId, request.ToCommand(), actor, role, cancellationToken));
        });

        api.MapDelete("/validation-check-catalog/items/{itemId:guid}", async (Guid itemId, long expectedRowVersion, HttpContext context, IServiceProvider services, CancellationToken cancellationToken) =>
        {
            var service = qualityAcceptance ? services.GetRequiredKeyedService<ValidationPlanService>("quality") : services.GetRequiredService<ValidationPlanService>();
            var (actor, role) = CurrentUser(context.User);
            await service.DeleteItemAsync(itemId, expectedRowVersion, actor, role, cancellationToken);
            return Results.NoContent();
        });

        api.MapPost("/validation-plan-summaries", async (ReadProjectValidationPlanSummariesRequest request, HttpContext context, IServiceProvider services, CancellationToken cancellationToken) =>
        {
            var service = qualityAcceptance ? services.GetRequiredKeyedService<ValidationPlanService>("quality") : services.GetRequiredService<ValidationPlanService>();
            var (actor, _) = CurrentUser(context.User);
            return Results.Ok(await service.ListPlanSummariesAsync(request.ProjectIds, actor, cancellationToken));
        });

        api.MapGet("/projects/{projectId:guid}/validation-plan", async (Guid projectId, bool? snapshot, HttpContext context, IServiceProvider services, CancellationToken cancellationToken) =>
        {
            var service = qualityAcceptance ? services.GetRequiredKeyedService<ValidationPlanService>("quality") : services.GetRequiredService<ValidationPlanService>();
            var (actor, role) = CurrentUser(context.User);
            if (snapshot is true)
                return Results.Json(await service.GetStoredPlanSnapshotAsync(projectId, actor, role, cancellationToken));

            var configuration = services.GetRequiredService<IConfiguration>();
            var inlineWorkTimeout = TimeSpan.FromMilliseconds(Math.Clamp(configuration.GetValue("ValidationPlan:InlineReadWorkMilliseconds", 3000), 250, 10000));
            var logger = services.GetRequiredService<ILogger<ValidationPlanService>>();
            return Results.Json(await service.GetPlanAsync(projectId, actor, role, cancellationToken, inlineWorkTimeout,
                error => logger.LogWarning(error, "项目 {ProjectId} 的验证计划辅助处理失败，保留已保存内容。", projectId)));
        });

        api.MapPut("/projects/{projectId:guid}/validation-plan", async (Guid projectId, SaveProjectValidationPlanRequest request, HttpContext context, IServiceProvider services, CancellationToken cancellationToken) =>
        {
            var service = qualityAcceptance ? services.GetRequiredKeyedService<ValidationPlanService>("quality") : services.GetRequiredService<ValidationPlanService>();
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(await service.SavePlanAsync(projectId, request.ToCommand(), actor, role, cancellationToken));
        });

        api.MapPost("/projects/{projectId:guid}/validation-plan/items", async (Guid projectId, AppendProjectValidationPlanItemsRequest request, HttpContext context, IServiceProvider services, CancellationToken cancellationToken) =>
        {
            var service = qualityAcceptance ? services.GetRequiredKeyedService<ValidationPlanService>("quality") : services.GetRequiredService<ValidationPlanService>();
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(await service.AppendPlanItemsAsync(projectId, request.ToCommand(), actor, role, cancellationToken));
        });

        api.MapPut("/projects/{projectId:guid}/validation-plan/standards", async (Guid projectId, UpdateProjectValidationPlanStandardsRequest request, HttpContext context, IServiceProvider services, CancellationToken cancellationToken) =>
        {
            var service = qualityAcceptance ? services.GetRequiredKeyedService<ValidationPlanService>("quality") : services.GetRequiredService<ValidationPlanService>();
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(await service.UpdatePlanStandardsAsync(projectId, request.ToCommand(), actor, role, cancellationToken));
        });

        api.MapGet("/projects/{projectId:guid}/validation-plan/export", async (Guid projectId, string? format, HttpContext context, IServiceProvider services, CancellationToken cancellationToken) =>
        {
            var service = qualityAcceptance ? services.GetRequiredKeyedService<ValidationPlanService>("quality") : services.GetRequiredService<ValidationPlanService>();
            var (actor, role) = CurrentUser(context.User);
            var repository = services.GetRequiredService<IPdmRepository>();
            if (!qualityAcceptance && !await AuthorizationPolicy.CanAsync(repository, projectId, actor, PermissionCodes.ValidationPlanExport, cancellationToken))
                throw new UnauthorizedAccessException("当前账号无权导出或打印此项目的验证计划。");
            if (format is not null && (format != "print" || qualityAcceptance))
                return Results.BadRequest(new { detail = "不支持此验证计划输出格式。" });
            var export = await service.PrepareExportAsync(projectId, actor, role, cancellationToken);
            var mainId = export.Project.RootProjectId ?? export.Project.ParentProjectId ?? export.Project.Id;
            var main = await repository.FindProjectAsync(mainId, cancellationToken) ?? export.Project;
            var directory = await repository.GetOrganizationDirectoryAsync(cancellationToken);
            var header = ProjectWorkbookMetadata.ForProject(export.Project, main, directory, qualityAcceptance ? "项目质量验收计划" : "项目验证计划", "计划版本", $"R{export.Plan.RevisionNumber:D3}", export.ExportedAt, actor);
            var preparedBy = export.Plan.PreparedBy ?? export.Plan.UpdatedBy;
            var preparedName = directory.Users.FirstOrDefault(user => string.Equals(user.Username, preparedBy, StringComparison.OrdinalIgnoreCase))?.DisplayName;
            header = header with { Notes = $"编制：{(string.IsNullOrWhiteSpace(preparedName) ? "姓名待补充" : preparedName)}　审核：{export.ReviewPerson}　批准：{export.ApprovalPerson}　验证日期：{export.Plan.ValidationDate?.ToString("yyyy-MM-dd") ?? "待明确"}" };
            if (format == "print")
                return Results.Ok(new { header, items = export.Plan.Items.OrderBy(item => item.SortOrder).Select(item => new
                {
                    item.CategoryName, item.ValidationContent, item.ValidationStandard, item.InformationSource,
                    item.ValidationDate, item.Result, item.Reviewer, item.ResponsiblePerson, item.Remark
                }) });
            return Results.File(ProjectWorkbookHeader.Apply(ValidationPlanWorkbook.Write(export, qualityAcceptance ? "质量验收" : "验证计划"), header, 4, 5), "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", ValidationPlanWorkbook.FileName(export, qualityAcceptance ? "质量验收" : "验证计划"));
        });

        api.MapPost("/projects/{projectId:guid}/validation-plan/revisions", async (Guid projectId, long expectedRowVersion, HttpContext context, IServiceProvider services, CancellationToken cancellationToken) =>
        {
            var service = qualityAcceptance ? services.GetRequiredKeyedService<ValidationPlanService>("quality") : services.GetRequiredService<ValidationPlanService>();
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(await service.CreateRevisionAsync(projectId, expectedRowVersion, actor, role, cancellationToken));
        });

        api.MapPost("/projects/{projectId:guid}/validation-plan/submit", async (Guid projectId, long expectedRowVersion, HttpContext context, IServiceProvider services, CancellationToken cancellationToken) =>
        {
            var service = qualityAcceptance ? services.GetRequiredKeyedService<ValidationPlanService>("quality") : services.GetRequiredService<ValidationPlanService>();
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(await service.SubmitAsync(projectId, expectedRowVersion, actor, role, cancellationToken));
        });

        api.MapPost("/projects/{projectId:guid}/validation-plan/withdraw", async (Guid projectId, long expectedRowVersion, HttpContext context, IServiceProvider services, CancellationToken cancellationToken) =>
        {
            var service = qualityAcceptance ? services.GetRequiredKeyedService<ValidationPlanService>("quality") : services.GetRequiredService<ValidationPlanService>();
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(await service.WithdrawAsync(projectId, expectedRowVersion, actor, role, cancellationToken));
        });

        api.MapPost("/validation-plan-approval-tasks/{taskId:guid}/transfer", async (Guid taskId, ValidationPlanTransferRequest request, HttpContext context, IServiceProvider services, CancellationToken cancellationToken) =>
        {
            var service = qualityAcceptance ? services.GetRequiredKeyedService<ValidationPlanService>("quality") : services.GetRequiredService<ValidationPlanService>();
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(await service.TransferAsync(taskId, request.NewAssignee, actor, role, cancellationToken));
        });

        api.MapPost("/validation-plan-approval-tasks/{taskId:guid}/decision", async (Guid taskId, ApprovalRequest request, HttpContext context, IServiceProvider services, CancellationToken cancellationToken) =>
        {
            var service = qualityAcceptance ? services.GetRequiredKeyedService<ValidationPlanService>("quality") : services.GetRequiredService<ValidationPlanService>();
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(await service.DecideAsync(taskId, request.Decision, request.Comment, actor, role, cancellationToken, request.BusinessNote));
        });

        api.MapGet("/validation-plan-approval-tasks/{taskId:guid}/emergency-capability", async (Guid taskId, HttpContext context, IServiceProvider services, CancellationToken cancellationToken) =>
        {
            var service = qualityAcceptance ? services.GetRequiredKeyedService<ValidationPlanService>("quality") : services.GetRequiredService<ValidationPlanService>();
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(new { CanDecide = await service.CanEmergencyDecideAsync(taskId, actor, role, cancellationToken) });
        });
        api.MapPost("/validation-plan-approval-tasks/{taskId:guid}/emergency-decision", async (Guid taskId, EmergencyApprovalRequest request, HttpContext context, IServiceProvider services, CancellationToken cancellationToken) =>
        {
            var service = qualityAcceptance ? services.GetRequiredKeyedService<ValidationPlanService>("quality") : services.GetRequiredService<ValidationPlanService>();
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(await service.EmergencyDecideAsync(taskId, request.Decision, request.Reason, actor, role, cancellationToken));
        });

        api.MapGet("/validation-plan-approval-tasks/mine", async (HttpContext context, IPdmRepository repository, IServiceProvider services, CancellationToken cancellationToken) =>
        {
            var service = qualityAcceptance ? services.GetRequiredKeyedService<ValidationPlanService>("quality") : services.GetRequiredService<ValidationPlanService>();
            var (actor, role) = CurrentUser(context.User);
            var tasks = await service.ListMyApprovalTasksAsync(actor, role, cancellationToken, businessInbox: true);
            if (tasks.Count == 0) return Results.Ok(Array.Empty<ValidationPlanApprovalTaskResponse>());
            var user = await repository.FindUserAsync(actor, cancellationToken);
            var projects = (await repository.ListProjectHeadersAsync(cancellationToken)).Where(p => WorkflowApprovalPolicy.Eligible(user, p)).ToDictionary(p => p.Id);
            var notices = TenantContext.Current?.HasPermission(AuthorizationActions.BusinessNotifications) == true;
            var visible = tasks.Where(item => projects.ContainsKey(item.ProjectId) && (item.CanSign(actor) || notices)).ToArray();
            var name = await AssignedApprovalEndpoints.ResolveNamesAsync(repository, visible.Select(item => item.SubmittedBy), cancellationToken);
            return Results.Ok(visible
                .Select(item => new ValidationPlanApprovalTaskResponse(item.Id, item.PlanId, item.ProjectId, projects[item.ProjectId].Code,
                    projects[item.ProjectId].Name, item.RevisionNumber, item.Stage, item.StepName, item.CreatedAt)
                    { InitiatorName = name(item.SubmittedBy), AssignedKind = item.CanSign(actor) ? qualityAcceptance ? "quality" : "validation" : null }));
        });

        api.MapPost("/validation-plans/{planId:guid}/attachment-uploads", async (Guid planId, StartValidationPlanAttachmentUploadRequest request, HttpContext context, IServiceProvider services, CancellationToken cancellationToken) =>
        {
            var service = qualityAcceptance ? services.GetRequiredKeyedService<ValidationPlanService>("quality") : services.GetRequiredService<ValidationPlanService>();
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(await service.StartAttachmentUploadAsync(planId, request.Kind, request.FileName, request.TotalLength, request.Sha256, actor, role, cancellationToken));
        });

        api.MapPost("/validation-plans/{planId:guid}/attachment-uploads/{sessionId:guid}/complete", async (Guid planId, Guid sessionId, CompleteValidationPlanAttachmentUploadRequest request, HttpContext context, IServiceProvider services, CancellationToken cancellationToken) =>
        {
            var service = qualityAcceptance ? services.GetRequiredKeyedService<ValidationPlanService>("quality") : services.GetRequiredService<ValidationPlanService>();
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(await service.CompleteAttachmentUploadAsync(planId, request.Kind, sessionId, actor, role, cancellationToken));
        });

        api.MapGet("/validation-plan-attachments/{attachmentId:guid}/download", async (Guid attachmentId, HttpContext context, IServiceProvider services, CancellationToken cancellationToken) =>
        {
            var service = qualityAcceptance ? services.GetRequiredKeyedService<ValidationPlanService>("quality") : services.GetRequiredService<ValidationPlanService>();
            var (actor, role) = CurrentUser(context.User);
            var download = await service.PrepareAttachmentDownloadAsync(attachmentId, actor, role, cancellationToken);
            return Results.File(download.Content, "application/octet-stream", download.Attachment.OriginalFileName);
        });

        api.MapPost("/validation-plan-attachments/{attachmentId:guid}/recognize", async (Guid attachmentId, HttpContext context, IServiceProvider services, CancellationToken cancellationToken) =>
        {
            var service = qualityAcceptance ? services.GetRequiredKeyedService<ValidationPlanService>("quality") : services.GetRequiredService<ValidationPlanService>();
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(await service.RecognizeAttachmentAsync(attachmentId, actor, role, cancellationToken));
        });

        api.MapGet("/validation-plans/{planId:guid}/execution-records", async (Guid planId, HttpContext context, IServiceProvider services, CancellationToken cancellationToken) =>
        {
            var service = qualityAcceptance ? services.GetRequiredKeyedService<ValidationPlanService>("quality") : services.GetRequiredService<ValidationPlanService>();
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(await service.ListExecutionRecordsAsync(planId, actor, role, cancellationToken));
        });

        api.MapPost("/validation-plans/{planId:guid}/execution-records", async (Guid planId, ConfirmValidationPlanExecutionRequest request, HttpContext context, IServiceProvider services, CancellationToken cancellationToken) =>
        {
            var service = qualityAcceptance ? services.GetRequiredKeyedService<ValidationPlanService>("quality") : services.GetRequiredService<ValidationPlanService>();
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(await service.ConfirmExecutionRecordAsync(planId, request.ToCommand(), actor, role, cancellationToken));
        });
    }

    private static (string Actor, UserRole Role) CurrentUser(ClaimsPrincipal principal)
    {
        var actor = principal.Identity?.Name ?? throw new UnauthorizedAccessException("登录信息无效。");
        var roleValue = principal.FindFirstValue(ClaimTypes.Role) ?? throw new UnauthorizedAccessException("角色信息无效。");
        return (actor, Enum.Parse<UserRole>(roleValue));
    }
}

public sealed record SaveValidationCheckCategoryRequest(string Name, int SortOrder, bool IsActive, string? Note, long? ExpectedRowVersion)
{
    private Guid? groupId;
    [JsonIgnore] public bool SetGroup { get; private set; }
    public Guid? GroupId
    {
        get => groupId;
        init
        {
            groupId = value;
            SetGroup = true;
        }
    }

    public SaveValidationCheckCategoryCommand ToCommand() =>
        new(Name, SortOrder, IsActive, Note, ExpectedRowVersion) { GroupId = GroupId, SetGroup = SetGroup };
}

public sealed record SaveValidationCheckGroupRequest(string Name, long? ExpectedRowVersion = null);

public sealed record SaveValidationCheckItemRequest(Guid CategoryId, string Content, string? DefaultInformationSource, int SortOrder, bool IsActive, string? Note, long? ExpectedRowVersion)
{
    public SaveValidationCheckItemCommand ToCommand() => new(CategoryId, Content, DefaultInformationSource, SortOrder, IsActive, Note, ExpectedRowVersion);
}

public sealed record SaveProjectValidationPlanItemRequest(Guid? CatalogItemId, string? ValidationContent, string? InformationSource, DateOnly? ValidationDate, string? Result, string? Reviewer, string? ResponsiblePerson, string? Remark, int SortOrder, string? ValidationStandard = null, Guid? Id = null)
{
    public SaveProjectValidationPlanItemCommand ToCommand() => new(CatalogItemId, ValidationContent, InformationSource, ValidationDate, Result, Reviewer, ResponsiblePerson, Remark, SortOrder, ValidationStandard, Id);
}

public sealed record ReadProjectValidationPlanSummariesRequest(IReadOnlyList<Guid>? ProjectIds);

public sealed record SaveProjectValidationPlanRequest(string? PreparedBy, DateOnly? ValidationDate, IReadOnlyList<SaveProjectValidationPlanItemRequest> Items, long? ExpectedRowVersion)
{
    public SaveProjectValidationPlanCommand ToCommand() => new(PreparedBy, ValidationDate, Items.Select(item => item.ToCommand()).ToArray(), ExpectedRowVersion);
}

public sealed record AppendProjectValidationPlanItemsRequest(IReadOnlyList<SaveProjectValidationPlanItemRequest> Items, long ExpectedRowVersion)
{
    public AppendProjectValidationPlanItemsCommand ToCommand() => new(Items.Select(item => item.ToCommand()).ToArray(), ExpectedRowVersion);
}

public sealed record UpdateProjectValidationPlanStandardRequest(Guid ItemId, string? ValidationStandard)
{
    public UpdateProjectValidationPlanStandardCommand ToCommand() => new(ItemId, ValidationStandard);
}

public sealed record UpdateProjectValidationPlanStandardsRequest(IReadOnlyList<UpdateProjectValidationPlanStandardRequest> Items, long ExpectedRowVersion)
{
    public UpdateProjectValidationPlanStandardsCommand ToCommand() => new(Items.Select(item => item.ToCommand()).ToArray(), ExpectedRowVersion);
}

public sealed record StartValidationPlanAttachmentUploadRequest([property: JsonConverter(typeof(JsonStringEnumConverter))] ValidationPlanAttachmentKind Kind, string FileName, long TotalLength, string Sha256);

public sealed record CompleteValidationPlanAttachmentUploadRequest([property: JsonConverter(typeof(JsonStringEnumConverter))] ValidationPlanAttachmentKind Kind);

public sealed record ConfirmValidationPlanExecutionItemRequest(
    Guid PlanItemId,
    decimal MatchConfidence,
    string SourceText,
    string? RecognizedResult,
    DateOnly? RecognizedValidationDate,
    string? RecognizedResponsiblePerson,
    string? RecognizedRemark,
    string? Result,
    DateOnly? ValidationDate,
    string? ResponsiblePerson,
    string? Remark)
{
    public ConfirmValidationPlanExecutionItemCommand ToCommand() => new(PlanItemId, MatchConfidence, SourceText, RecognizedResult, RecognizedValidationDate, RecognizedResponsiblePerson, RecognizedRemark, Result, ValidationDate, ResponsiblePerson, Remark);
}

public sealed record ConfirmValidationPlanExecutionRequest(Guid SourceAttachmentId, string OcrText, IReadOnlyList<ConfirmValidationPlanExecutionItemRequest> Items)
{
    public ConfirmValidationPlanExecutionCommand ToCommand() => new(SourceAttachmentId, OcrText, Items.Select(item => item.ToCommand()).ToArray());
}

public sealed record ValidationPlanApprovalTaskResponse(Guid Id, Guid PlanId, Guid ProjectId, string ProjectCode, string ProjectName, int RevisionNumber, ApprovalStage Stage, string StepName, DateTimeOffset CreatedAt)
{
    public string? InitiatorName { get; init; }
    public string? AssignedKind { get; init; }
}
public sealed record ValidationPlanTransferRequest(string NewAssignee);
