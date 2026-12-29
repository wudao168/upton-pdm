using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Api.Tests;

public sealed class ProjectMemberWorkloadApiTests
{
    [Fact]
    public async Task CountsFourSourcesAndLimitsDetailsToTheAuthorizedProjectRanges()
    {
        await using var factory = new PdmApiFactory();
        using var client = factory.CreateClient();
        var repository = factory.Services.GetRequiredService<IPdmRepository>();
        var admin = (await repository.FindUserAsync("admin", default))!;
        var directory = await repository.GetOrganizationDirectoryAsync(default);
        var company = admin.CompanyId!.Value;
        var customer = (await repository.ListCustomersAsync(true, default)).First().Id;
        const string viewer = "workload-reader";
        const string other = "workload-assignee";
        const string role = "qa-workload-reader";
        await repository.CreateUserAsync(new(Guid.NewGuid(), viewer, "待办查阅人", "unused", UserRole.Engineer, true, RoleCode: role, CompanyId: company), default);
        await repository.CreateUserAsync(new(Guid.NewGuid(), other, "任务负责甲", "unused", UserRole.Engineer, true, CompanyId: company), default);
        Task<Project> Create(string name) => repository.CreateNumberedProjectAsync(new(company, "P", 2, customer,
            name, null, null, 1, viewer, factory.VaultRoot, Path.Combine(factory.VaultRoot, "release")), default);
        var root = await Create("成员待办主项目");
        var child = await repository.CreateSubprojectAsync(new(root.Id, "有权查看的子项目", null, 1), default);
        var hidden = await repository.CreateSubprojectAsync(new(root.Id, "无权查看的子项目", null, 1), default);
        var outside = await Create("其他主项目");
        var now = DateTimeOffset.UtcNow;
        var due = DateOnly.FromDateTime(now.UtcDateTime).AddDays(2);
        var planTask = new ProjectPlanTask(Guid.NewGuid(), "完成装配检查", "Assembly", other, 1, due, due, null, null,
            null, null, 20, ProjectPlanTaskStatus.InProgress, [], 1, false, true, 1);
        var planning = factory.Services.GetRequiredService<IProjectPlanningRepository>();
        await planning.SavePlanAsync(new(Guid.NewGuid(), child.Id, Guid.NewGuid(), "项目计划验收", "Assembly", null, null,
            due, due, due, 1, [planTask, planTask with { Id = Guid.NewGuid(), Name = "已经完成的计划任务", Status = ProjectPlanTaskStatus.Completed }],
            viewer, now, viewer, now, 0) { ApprovalStatus = ProjectPlanApprovalStatus.Approved }, null, null, default);
        var opl = factory.Services.GetRequiredService<IProjectOplRepository>();
        var issue = new OplIssue(Guid.NewGuid(), root.Id, 0, "确认电机防护", "普通", "待处理", other, due,
            "", viewer, now, null, viewer, now, 0, [], RelatedProjectId: child.Id);
        await opl.SaveAsync(issue, 0, default);
        await opl.SaveAsync(issue with { Id = Guid.NewGuid(), Description = "无权查看的 OPL", RelatedProjectId = hidden.Id }, 0, default);
        await opl.SaveAsync(issue with { Id = Guid.NewGuid(), Description = "已经关闭的 OPL", Status = "已完成" }, 0, default);
        var packageId = Guid.NewGuid();
        await repository.CreateReleasePackageAsync(new(packageId, child.Id, "RP-QA-WORKLOAD", ReleasePackageState.Approval, null, "", "",
            [new(Guid.NewGuid(), packageId, ApprovalStage.StandardizationSupervisor, other, null, null, null, null)], now, null, null)
            { Scope = ReleaseScope.StandardFormal }, default);
        UserNotification Todo(Guid? project, string recipient, string content, string prefix = "project-todo:") => new(Guid.NewGuid(), recipient,
            "ProjectTodo", "项目待办", content, project, null, prefix + Guid.NewGuid(), now, null, due);
        await repository.CreateUserNotificationsAsync([
            Todo(child.Id, other, "核对工装反馈"),
            Todo(hidden.Id, other, "无权查看的子项目记录"), Todo(outside.Id, other, "外部项目记录"),
            Todo(null, other, "个人事项", "personal-todo:"),
            Todo(root.Id, other, "已读事项") with { ReadAt = now }, Todo(root.Id, other, "已结束事项") with { ResolvedAt = now }
        ], default);

        static string Route(Project project) => $"/api/projects/{project.Id}/member-workload";
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(Route(root))).StatusCode);
        var issuer = factory.Services.GetRequiredService<ITokenIssuer>();
        void SignIn(UserAccount user) => client.DefaultRequestHeaders.Authorization = new("Bearer", issuer.Issue(user, TimeSpan.FromMinutes(10)));
        SignIn(admin);
        var administrator = (await client.GetFromJsonAsync<ProjectMemberWorkloadRow[]>(Route(root)))!;
        Assert.Contains(administrator.Single(member => member.MemberId == other).Todos, todo => todo.Title == "核对工装反馈");

        var adminTodos = administrator.Single(member => member.MemberId == other).Todos;
        Assert.Contains(adminTodos, todo => todo.Title == "已读事项" && todo.ProjectId == root.Id);
        Assert.DoesNotContain(adminTodos, todo => todo.Title == "已结束事项");
        var initial = await repository.GetAuthorizationSettingsAsync(default);
        const string contentRole = "qa-workload-project-scope";
        const string detailRole = "qa-workload-detail-scope";
        var projectPermissions = new[] { PermissionCodes.ProjectView, PermissionCodes.ProjectContentView,
            ProjectCenterPermissions.Tab("overview"), ProjectCenterPermissions.Tab("project-plan"), "project.plan.view",
            ProjectCenterPermissions.Tab("opl"), "project.opl.view", ProjectCenterPermissions.Tab("release"), "release.view",
            ProjectCenterPermissions.Tab("records") };
        var detail = new AuthorizationAssignment(Guid.NewGuid(), viewer, detailRole, company, "project", child.Id);
        var contentAssignments = new[] { root.Id, child.Id }.Select(id =>
            new AuthorizationAssignment(Guid.NewGuid(), viewer, contentRole, company, "project", id)).ToArray();
        var settings = await repository.SaveAuthorizationSettingsAsync(initial with
        {
            Templates = [new(role, "查阅账号", "", [new(PermissionCodes.ProjectView, ["company"]),
                    new(AuthorizationActions.BusinessNotifications, ["company"])], role),
                new(contentRole, "项目待办范围", "", projectPermissions.Select(code => new AuthorizationGrant(code, ["company"])).ToArray(), ProjectAssignable: true),
                new(detailRole, "他人待办范围", "", [new(FunctionPermissionCatalog.ProjectMemberTodoView, ["company"])], ProjectAssignable: true)],
            Assignments = [..contentAssignments, detail]
        }, initial.Revision, default);
        await repository.CreateUserNotificationsAsync([Todo(root.Id, viewer, "我自己的项目待办")], default);
        SignIn((await repository.FindUserAsync(viewer, default))!);

        var members = (await client.GetFromJsonAsync<ProjectMemberWorkloadRow[]>(Route(child)))!;
        var assigned = members.First();
        Assert.Equal(other, assigned.MemberId);
        Assert.Equal("任务负责甲", assigned.Name);
        // 已读的项目待办在办结前仍计入工作量，详情授权只覆盖子项目。
        Assert.Equal(5, assigned.Count);
        Assert.DoesNotContain(assigned.Todos, todo => todo.Title == "已读事项");
        Assert.Equal(new[] { "OPL", "发布审批", "项目计划", "项目记录" }.Order(), assigned.Todos.Select(todo => todo.Source).Order());
        Assert.All(assigned.Todos, todo => Assert.Equal(child.Id, todo.ProjectId));
        Assert.Single(members.Single(member => member.MemberId == viewer).Todos);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(Route(hidden))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(Route(outside))).StatusCode);
        using var foreign = new HttpRequestMessage(HttpMethod.Get, Route(root));
        foreign.Headers.Add("X-Company-Id", directory.Organizations.First(item => item.Id != company).Id.ToString());
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.SendAsync(foreign)).StatusCode);

        await repository.SaveAuthorizationSettingsAsync(settings with { Assignments = contentAssignments }, settings.Revision, default);
        var redacted = (await client.GetFromJsonAsync<ProjectMemberWorkloadRow[]>(Route(root)))!.Single(member => member.MemberId == other);
        Assert.Equal(5, redacted.Count);
        Assert.False(redacted.CanViewDetails);
        Assert.Empty(redacted.Todos);
    }

    [Fact]
    public void GivesTheNewPermissionToExistingAdministratorsOnce()
    {
        var permission = FunctionPermissionCatalog.ProjectMemberTodoView;
        AuthorizationTemplate[] roles =
        [
            new("admin", "系统管理员", "", [], nameof(UserRole.Administrator)),
            new("engineer", "工程师", "", [], nameof(UserRole.Engineer))
        ];
        var initial = new AuthorizationSettings(0, roles, [], [], DateTimeOffset.UtcNow);
        var upgraded = AuthorizationMigration.EnableProjectMemberTodoDefaults(initial);
        Assert.True(upgraded.ProjectMemberTodoDefaultsApplied);
        Assert.Equal(permission, Assert.Single(upgraded.Templates[0].Grants).Permission);
        Assert.Empty(upgraded.Templates[1].Grants);
        var revoked = upgraded with { Templates = roles };
        Assert.Same(revoked, AuthorizationMigration.EnableProjectMemberTodoDefaults(revoked));
    }
}
