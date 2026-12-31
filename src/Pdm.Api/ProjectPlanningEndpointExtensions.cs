using System.Security.Claims;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Api;

public static class ProjectPlanningEndpointExtensions
{
    public static void MapProjectPlanningEndpoints(this WebApplication app)
    {
        var api = app.MapGroup("/api").RequireAuthorization();

        api.MapGet("/project-plan-templates", async (bool? includeInactive, Guid? projectId, HttpContext context, ProjectPlanningService service, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(await service.ListTemplatesAsync(includeInactive ?? false, actor, role, cancellationToken, projectId));
        });

        api.MapPost("/project-plan-templates", async (SaveProjectPlanTemplateRequest request, HttpContext context, ProjectPlanningService service, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(await service.SaveTemplateAsync(null, request.ToCommand(), actor, role, cancellationToken));
        });

        api.MapPut("/project-plan-templates/{templateId:guid}", async (Guid templateId, SaveProjectPlanTemplateRequest request, HttpContext context, ProjectPlanningService service, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(await service.SaveTemplateAsync(templateId, request.ToCommand(), actor, role, cancellationToken));
        });

        api.MapPost("/project-plan-templates/{templateId:guid}/replace-system-default", async (Guid templateId, ReplaceSystemDefaultProjectPlanTemplateRequest request, HttpContext context, ProjectPlanningService service, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(await service.ReplaceSystemDefaultTemplateAsync(templateId, request.ExpectedSourceRowVersion, actor, role, cancellationToken));
        });

        api.MapPost("/projects/{projectId:guid}/plan/auxiliary", async (Guid projectId, CreateAuxiliaryPlanCommand request,
            HttpContext context, ProjectPlanningService service, CancellationToken ct) =>
            Results.Ok(await service.CreateAuxiliaryAsync(projectId, request, CurrentUser(context.User).Actor, ct)));
        var auxiliary = api.MapGroup("/projects/{projectId:guid}/plan/auxiliary/{auxiliaryId:guid}");
        auxiliary.MapPut("/details", async (Guid projectId, Guid auxiliaryId, UpdateAuxiliaryPlanCommand request,
            HttpContext context, ProjectPlanningService service, CancellationToken ct) =>
            Results.Ok(await service.UpdateAuxiliaryAsync(projectId, auxiliaryId, request, CurrentUser(context.User).Actor, ct)));

        auxiliary.MapGet("", async (Guid projectId, Guid auxiliaryId, HttpContext context, ProjectPlanningService service, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Json(await service.GetPlanAsync(projectId, actor, role, cancellationToken,
                LoginSecurityService.ClientType(context) == "solidworks", auxiliaryId));
        });

        api.MapGet("/projects/{projectId:guid}/plan", async (Guid projectId, HttpContext context, ProjectPlanningService service, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Json(await service.GetPlanAsync(projectId, actor, role, cancellationToken,
                LoginSecurityService.ClientType(context) == "solidworks"));
        });

        api.MapGet("/projects/{projectId:guid}/plan/portfolio", async (Guid projectId, HttpContext context, ProjectPlanningService service, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(await service.GetPortfolioAsync(projectId, actor, role, cancellationToken));
        });

        api.MapGet("/projects/{projectId:guid}/plan/assignees", async (Guid projectId, bool? forCreation, HttpContext context, ProjectPlanningService service, CancellationToken ct) =>
            Results.Ok(await service.ListAssigneesAsync(projectId, CurrentUser(context.User).Actor, ct, forCreation == true)));

        auxiliary.MapGet("/versions", async (Guid projectId, Guid auxiliaryId, HttpContext context, ProjectPlanningService service, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(await service.ListVersionsAsync(projectId, actor, role, cancellationToken, auxiliaryId));
        });

        api.MapGet("/projects/{projectId:guid}/plan/versions", async (Guid projectId, HttpContext context, ProjectPlanningService service, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(await service.ListVersionsAsync(projectId, actor, role, cancellationToken));
        });

        api.MapPost("/projects/{projectId:guid}/plan/generate", async (Guid projectId, GenerateProjectPlanRequest request, HttpContext context, ProjectPlanningService service, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(await service.GenerateAsync(projectId, request.ToCommand(), actor, role, cancellationToken));
        });

        api.MapPost("/projects/{projectId:guid}/plan/stage-schedule", async (Guid projectId, SupplementStageScheduleRequest request, HttpContext context, ProjectPlanningService service, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(await service.SupplementStageScheduleAsync(projectId, request.StartDate, request.TotalDurationDays, request.ExpectedRowVersion, actor, role, cancellationToken));
        });

        auxiliary.MapDelete("", async (Guid projectId, Guid auxiliaryId, long expectedRowVersion, HttpContext context, ProjectPlanningService service, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            await service.DeleteDraftAsync(projectId, expectedRowVersion, actor, role, cancellationToken, false, auxiliaryId);
            return Results.NoContent();
        });

        api.MapDelete("/projects/{projectId:guid}/plan", async (Guid projectId, long expectedRowVersion, bool? includeIndependentChildren, HttpContext context, ProjectPlanningService service, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            await service.DeleteDraftAsync(projectId, expectedRowVersion, actor, role, cancellationToken, includeIndependentChildren ?? false);
            return Results.NoContent();
        });

        auxiliary.MapPut("", async (Guid projectId, Guid auxiliaryId, SaveProjectPlanRequest request, HttpContext context, ProjectPlanningService service, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(await service.SaveAsync(projectId, request.ToCommand(), actor, role, cancellationToken, auxiliaryId));
        });

        api.MapPut("/projects/{projectId:guid}/plan", async (Guid projectId, SaveProjectPlanRequest request, HttpContext context, ProjectPlanningService service, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(await service.SaveAsync(projectId, request.ToCommand(), actor, role, cancellationToken));
        });
        api.MapPost("/projects/{projectId:guid}/plan/child-schedules/preview", async (Guid projectId,
            BatchEditChildPlanDatesCommand request, HttpContext context, ProjectPlanningService service, CancellationToken ct) =>
            Results.Ok(await service.PreviewChildPlanDatesAsync(projectId, request, CurrentUser(context.User).Actor, ct)));
        api.MapPut("/projects/{projectId:guid}/plan/child-schedules", async (Guid projectId,
            BatchEditChildPlanDatesCommand request, HttpContext context, ProjectPlanningService service, CancellationToken ct) =>
            Results.Ok(await service.SaveChildPlanDatesAsync(projectId, request, CurrentUser(context.User).Actor, ct)));
        auxiliary.MapPut("/holidays", async (Guid projectId, Guid auxiliaryId, SaveProjectPlanHolidaysRequest request, HttpContext context, ProjectPlanningService service, CancellationToken ct) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(await service.SaveHolidaysAsync(projectId, request.Holidays, request.ExpectedRowVersion, actor, role, ct, auxiliaryId));
        });

        api.MapPut("/projects/{projectId:guid}/plan/holidays", async (Guid projectId, SaveProjectPlanHolidaysRequest request, HttpContext context, ProjectPlanningService service, CancellationToken ct) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(await service.SaveHolidaysAsync(projectId, request.Holidays, request.ExpectedRowVersion, actor, role, ct));
        });

        auxiliary.MapPost("/submit-baseline", async (Guid projectId, Guid auxiliaryId, SetProjectPlanBaselineRequest request,
            HttpContext context, ProjectPlanningService service, CancellationToken ct) =>
            Results.Ok(await service.SubmitBaselineAsync(projectId, request.ExpectedRowVersion, CurrentUser(context.User).Actor, ct, auxiliaryId)));

        api.MapPost("/projects/{projectId:guid}/plan/submit-baseline", async (Guid projectId, SetProjectPlanBaselineRequest request,
            HttpContext context, ProjectPlanningService service, CancellationToken ct) =>
            Results.Ok(await service.SubmitBaselineAsync(projectId, request.ExpectedRowVersion, CurrentUser(context.User).Actor, ct)));

        foreach (var action in new[] { "baseline", "submit", "decision" })
            api.MapPost($"/projects/{{projectId:guid}}/plan/{action}", (HttpContext _) =>
                Results.Conflict(new { message = "请刷新项目计划，使用「提交基线」使计划生效。" }));

        auxiliary.MapPost("/change-request", async (Guid projectId, Guid auxiliaryId, SubmitProjectPlanChangeCommand request, HttpContext context, ProjectPlanningService service, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(await service.SubmitChangeAsync(projectId, request, actor, role, cancellationToken, auxiliaryId));
        });

        api.MapPost("/projects/{projectId:guid}/plan/change-request", async (Guid projectId, SubmitProjectPlanChangeCommand request, HttpContext context, ProjectPlanningService service, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(await service.SubmitChangeAsync(projectId, request, actor, role, cancellationToken));
        });

        api.MapPost("/projects/{projectId:guid}/plan/change-complete", async (Guid projectId, CompleteProjectPlanChangeCommand request, HttpContext context, ProjectPlanningService service, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(await service.CompleteChangeAsync(projectId, request.ExpectedRowVersion, actor, role, cancellationToken));
        });

        auxiliary.MapPost("/change-abandon", async (Guid projectId, Guid auxiliaryId, CompleteProjectPlanChangeCommand request, HttpContext context, ProjectPlanningService service, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(await service.AbandonChangeAsync(projectId, request.ExpectedRowVersion, actor, role, cancellationToken, auxiliaryId));
        });

        api.MapPost("/projects/{projectId:guid}/plan/change-abandon", async (Guid projectId, CompleteProjectPlanChangeCommand request, HttpContext context, ProjectPlanningService service, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(await service.AbandonChangeAsync(projectId, request.ExpectedRowVersion, actor, role, cancellationToken));
        });

        auxiliary.MapPut("/tasks/{taskId:guid}/progress", async (Guid projectId, Guid auxiliaryId, Guid taskId, UpdateProjectPlanTaskProgressRequest request, HttpContext context, ProjectPlanningService service, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(await service.UpdateProgressAsync(projectId, taskId, request.ToCommand(), actor, role, cancellationToken, auxiliaryId));
        });

        api.MapPut("/projects/{projectId:guid}/plan/tasks/{taskId:guid}/progress", async (Guid projectId, Guid taskId, UpdateProjectPlanTaskProgressRequest request, HttpContext context, ProjectPlanningService service, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(await service.UpdateProgressAsync(projectId, taskId, request.ToCommand(), actor, role, cancellationToken));
        });

        api.MapGet("/projects/{projectId:guid}/plan/stage-impact", async (Guid projectId, HttpContext context, ProjectPlanningService service, CancellationToken ct) =>
        {
            var (actor, _) = CurrentUser(context.User);
            return Results.Ok(await service.PreviewWorkImpactAsync(projectId, actor, ct));
        });

        api.MapGet("/projects/{projectId:guid}/work-control", async (Guid projectId, HttpContext context, ProjectPlanningService service, CancellationToken ct) =>
        {
            var (actor, _) = CurrentUser(context.User);
            return Results.Ok(await service.GetWorkControlAsync(projectId, actor, ct));
        });

        api.MapPut("/projects/{projectId:guid}/work-control", async (Guid projectId, SetProjectPlanStageRequest request, HttpContext context,
            ProjectPlanningService service, PdmWorkflowService workflow, IPdmRepository repository, DingTalkOplIntegration dingTalk,
            ILogger<ProjectPlanningService> logger, CancellationToken ct) =>
        {
            var (actor, _) = CurrentUser(context.User);
            var saved = await service.SetWorkControlAsync(projectId, request.ToCommand(), actor, ct);
            string? notice = null;
            if (request.NotifyGroup && saved.RowVersion != request.ExpectedRowVersion &&
                await repository.FindProjectAsync(projectId, ct) is { } project)
            {
                var result = await dingTalk.NotifyProjectStageAsync(project, ProjectPlanningService.StageNoticeTitle(saved.Stage), request.Reason, ct);
                notice = result.Message;
            }
            if (saved.ClosePendingWork || saved.PendingNotice is not null)
            {
                try { await service.CompleteWorkControlAsync(saved, workflow, ct); }
                catch (Exception error) when (!ct.IsCancellationRequested)
                {
                    logger.LogWarning(error, "项目 {ProjectId} 的停办收尾将继续处理。", projectId);
                    notice = string.Join(" ", new[] { notice, "项目状态已保存，待办及通知将在后台继续处理。" }.Where(message => !string.IsNullOrEmpty(message)));
                }
            }
            return Results.Ok((await service.GetWorkControlAsync(projectId, actor, ct)) with { Notice = notice });
        });

        api.MapPut("/projects/{projectId:guid}/plan/stage", async (Guid projectId, SetProjectPlanStageRequest request, HttpContext context,
            ProjectPlanningService service, PdmWorkflowService workflow, IPdmRepository repository, DingTalkOplIntegration dingTalk,
            ILogger<ProjectPlanningService> logger, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            var saved = await service.SetStageAsync(projectId, request.ToCommand(), actor, role, cancellationToken);
            string? notice = null;
            if (request.NotifyGroup && saved.RowVersion != request.ExpectedRowVersion &&
                await repository.FindProjectAsync(projectId, cancellationToken) is { } project)
            {
                var result = await dingTalk.NotifyProjectStageAsync(project, ProjectPlanningService.StageNoticeTitle(saved.ManualStage), request.Reason, cancellationToken);
                notice = result.Message;
            }
            if (saved.ClosePendingWork || saved.PendingWorkNotice is not null)
            {
                try { saved = await service.CompleteWorkClosureAsync(saved, workflow, cancellationToken); }
                catch (Exception error) when (!cancellationToken.IsCancellationRequested)
                {
                    logger.LogWarning(error, "项目 {ProjectId} 停办后仍有发布单待撤回。", projectId);
                    var pending = saved.ClosePendingWork ? "未完成审批将在后台继续撤回。" : "站内知会将在后台继续发送。";
                    notice = string.Join(" ", new[] { notice, "项目状态已保存，" + pending }.Where(message => !string.IsNullOrEmpty(message)));
                }
            }
            return Results.Ok(saved with { WorkNoticeMessage = notice, PendingWorkNotice = null });
        });

        api.MapPost("/projects/{projectId:guid}/plan/reuse", async (Guid projectId, ReuseProjectPlanRequest request, HttpContext context, ProjectPlanningService service, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(await service.ReuseAsync(projectId, request.ToCommand(), actor, role, cancellationToken));
        });
    }

    private static (string Actor, UserRole Role) CurrentUser(ClaimsPrincipal principal)
    {
        var actor = principal.Identity?.Name ?? throw new UnauthorizedAccessException("登录信息无效。");
        var roleValue = principal.FindFirstValue(ClaimTypes.Role) ?? throw new UnauthorizedAccessException("角色信息无效。");
        return (actor, Enum.Parse<UserRole>(roleValue));
    }
}

public sealed record SaveProjectPlanTemplateRequest(string Name, string? ProjectTypeCode, bool IsActive, IReadOnlyList<ProjectPlanTemplateTask> Tasks, long? ExpectedRowVersion, IReadOnlyList<ProjectPlanStageDefinition>? Stages = null,
    ProjectPlanTemplateScope Scope = ProjectPlanTemplateScope.System, Guid? BaseSystemTemplateId = null, Guid? ProjectId = null)
{
    public SaveProjectPlanTemplateCommand ToCommand() => new(Name, ProjectTypeCode, IsActive, Tasks, ExpectedRowVersion, Stages, Scope, BaseSystemTemplateId, ProjectId);
}

public sealed record ReplaceSystemDefaultProjectPlanTemplateRequest(long ExpectedSourceRowVersion);

public sealed record GenerateProjectPlanRequest(Guid TemplateId, DateOnly StartDate, int TotalDurationDays, bool ReplaceExisting, string? ChangeReason)
{
    public IReadOnlyList<ProjectPlanStageSchedule>? IndependentStages { get; init; }
    public IReadOnlyList<string>? DeferredStages { get; init; }
    public GenerateProjectPlanCommand ToCommand() => new(TemplateId, StartDate, TotalDurationDays, ReplaceExisting, ChangeReason, IndependentStages, DeferredStages);
}

public sealed record SupplementStageScheduleRequest(DateOnly StartDate, int TotalDurationDays, long ExpectedRowVersion);
public sealed record SaveProjectPlanHolidaysRequest(IReadOnlyList<ProjectPlanHoliday>? Holidays, long ExpectedRowVersion);

public sealed record SaveProjectPlanRequest(IReadOnlyList<ProjectPlanTask> Tasks, string ChangeReason, long ExpectedRowVersion, IReadOnlyList<ProjectPlanStageDefinition>? Stages = null, bool CreateMissingFollowers = false)
{
    public SaveProjectPlanCommand ToCommand() => new(Tasks, ChangeReason, ExpectedRowVersion, Stages, CreateMissingFollowers);
}

public sealed record SetProjectPlanBaselineRequest(long ExpectedRowVersion);

public sealed record UpdateProjectPlanTaskProgressRequest(int CompletionPercent, DateOnly? ActualStart, DateOnly? ActualFinish, long ExpectedRowVersion)
{
    public UpdateProjectPlanTaskProgressCommand ToCommand() => new(CompletionPercent, ActualStart, ActualFinish, ExpectedRowVersion);
}

public sealed record SetProjectPlanStageRequest(string? Stage, string Reason, long ExpectedRowVersion, bool NotifyGroup = false)
{
    public SetProjectPlanStageCommand ToCommand() => new(Stage, Reason, ExpectedRowVersion);
}

public sealed record ReuseProjectPlanRequest(Guid SourceProjectId, IReadOnlyList<Guid> TargetProjectIds, bool ReplaceExisting, string ChangeReason)
{
    public ReuseProjectPlanCommand ToCommand() => new(SourceProjectId, TargetProjectIds, ReplaceExisting, ChangeReason);
}
