using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Api;

internal static class ProjectShortTermGoalEndpoints
{
    internal sealed record SaveRequest(string Content, DateOnly? DueDate, long ExpectedRowVersion);

    internal static async Task<IResult> ReadAsync(Guid projectId, HttpContext context, IPdmRepository projects,
        IProjectShortTermGoalStore goals, CancellationToken ct)
    {
        var actor = context.User.Identity!.Name!;
        if (!await AuthorizationPolicy.CanAsync(projects, projectId, actor, PermissionCodes.ProjectContentView, ct)) return Results.Forbid();
        return Results.Ok(new { goal = await goals.ReadShortTermGoalAsync(projectId, ct) });
    }

    internal static async Task<IResult> SaveAsync(Guid projectId, SaveRequest input, HttpContext context, IPdmRepository projects,
        IProjectShortTermGoalStore goals, TimeProvider clock, CancellationToken ct)
    {
        var actor = context.User.Identity!.Name!;
        if (!await AuthorizationPolicy.CanAsync(projects, projectId, actor, PermissionCodes.ProjectContentView, ct)
            || !await AuthorizationPolicy.CanAsync(projects, projectId, actor, "project.record.manage", ct)) return Results.Forbid();
        var content = input.Content?.Trim() ?? "";
        if (content.Length is 0 or > 1000 || input.DueDate is null || input.DueDate.Value.Year < 1000)
            throw new PdmRuleException("请填写 1000 字以内的目标内容，并选择目标完成日期。");
        var project = await projects.FindProjectAsync(projectId, ct);
        if (project is not { IsActive: true }) return Results.NotFound();

        var authorization = await projects.GetAuthorizationSettingsAsync(ct);
        async Task<string?> ResolveRecipientAsync(string username)
        {
            var user = await projects.FindUserAsync(username, ct);
            if (user is not { IsActive: true } || !AuthorizationPolicy.GlobalAllows(authorization, user, user.CompanyId, AuthorizationActions.BusinessNotifications))
                return null;
            return await projects.HasProjectContentReadAccessAsync(projectId, user.Username, user.Role, ct) ? user.Username : null;
        }
        var manager = project.PrimaryProjectManager;
        var recipient = string.IsNullOrWhiteSpace(manager) ? null : await ResolveRecipientAsync(manager);
        if (recipient is null && !string.Equals(manager, actor, StringComparison.OrdinalIgnoreCase)) recipient = await ResolveRecipientAsync(actor);
        if (recipient is null) throw new PdmRuleException("当前项目没有可接收待办的项目经理，当前账号也没有待办接收权限。");

        var goal = new ProjectShortTermGoal(projectId, content, input.DueDate.Value, recipient, actor, clock.GetUtcNow(), 0);
        return Results.Ok(await goals.SaveShortTermGoalAsync(goal, project.Code, input.ExpectedRowVersion, ct));
    }
}
