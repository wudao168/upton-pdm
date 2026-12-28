using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Api.Tests;

public sealed class ProjectPlanningApiTests : IClassFixture<PdmApiFactory>
{
    private readonly PdmApiFactory factory;
    public ProjectPlanningApiTests(PdmApiFactory factory) => this.factory = factory;

    [Fact]
    public async Task ProjectWorkStateSuppressesChildWorkAndRestoresOnlyInheritedStops()
    {
        await using var isolated = new PdmApiFactory();
        using var client = isolated.CreateClient();
        var repository = isolated.Services.GetRequiredService<IPdmRepository>();
        var planning = isolated.Services.GetRequiredService<IProjectPlanningRepository>();
        await ApiTestAuthorization.GrantRoleAsync(repository, "Administrator", AuthorizationActions.BusinessNotifications);
        var company = (await repository.FindUserAsync("admin", default))!.CompanyId!.Value;
        var customer = (await repository.ListCustomersAsync(true, default))[0];
        var root = await AssignProjectManager(repository, await repository.CreateNumberedProjectAsync(new(
            company, "P", 0, customer.Id, "项目停办验收", null, null, 1, "admin", @"C:\qa-vault", @"C:\qa-release"), default));
        var inherited = await repository.CreateSubprojectAsync(new(root.Id, "跟随主项目停办", null, 1), default);
        var independentlyPaused = await repository.CreateSubprojectAsync(new(root.Id, "已单独暂停", null, 1), default);
        var other = await AssignProjectManager(repository, await repository.CreateNumberedProjectAsync(new(
            company, "P", 0, customer.Id, "其他项目不受影响", null, null, 1, "admin", @"C:\qa-vault", @"C:\qa-release"), default));
        var now = DateTimeOffset.UtcNow;
        var date = DateOnly.FromDateTime(now.DateTime);
        var rootPlan = await AddPlan(root);
        var childPlan = await AddPlan(inherited);
        await AddPlan(independentlyPaused, ProjectPlanStage.Paused);
        var records = new[] { inherited, independentlyPaused, other }.Select(project => new UserNotification(
            Guid.NewGuid(), "admin", "ProjectTodo", "项目记录待办", project.Code, project.Id, null,
            $"project-todo:{project.Id:N}:{Guid.NewGuid():N}", now, null, date)).ToArray();
        await repository.CreateUserNotificationsAsync(records, default);
        var packageId = Guid.NewGuid();
        var approvalId = Guid.NewGuid();
        await repository.CreateReleasePackageAsync(new(packageId, inherited.Id, "QA-停办", ReleasePackageState.Approval, null, "", "",
            [new(approvalId, packageId, ApprovalStage.Approval, "admin", null, null, null, null) { StepOrder = 1 }], now, null, null)
        {
            Scope = ReleaseScope.StandardFormal,
            LocksDocuments = false
        }, default);

        var rootUrl = $"/api/projects/{root.Id}/plan";
        var childUrl = $"/api/projects/{inherited.Id}/plan";
        using var anonymous = isolated.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync($"{rootUrl}/stage-impact")).StatusCode);
        AuthorizeAdmin(client);
        var impact = (await client.GetFromJsonAsync<ProjectWorkImpact>($"{rootUrl}/stage-impact"))!;
        Assert.Equal(3, impact.Projects.Count);
        Assert.Contains(impact.Projects, item => item.Id == inherited.Id && item.RecordTasks == 1 && item.ApprovalTasks == 1);
        Assert.DoesNotContain(impact.Projects, item => item.Id == other.Id);
        var paused = await SetStage(ProjectPlanStage.Paused, rootPlan.RowVersion);
        Assert.Equal(ProjectPlanStage.Paused, (await client.GetFromJsonAsync<ProjectPlan>(childUrl))!.CurrentStage);
        Assert.Null((await planning.FindPlanAsync(inherited.Id, default))!.ManualStage);
        Assert.Equal(ReleasePackageState.Approval, (await repository.FindReleasePackageAsync(packageId, default))!.State);
        Assert.Contains(await Notices(), item => item.Id == records[2].Id);
        Assert.DoesNotContain(await Notices(), item => item.Id == records[0].Id || item.Id == records[1].Id);
        var activities = (await client.GetFromJsonAsync<ProjectActivityItem[]>("/api/project-activities/mine"))!;
        Assert.Single(activities, item => item.Title == "项目已暂停" && item.Content.Contains(inherited.Code));
        var denied = await client.PostAsJsonAsync($"/api/projects/{inherited.Id}/todos", new { content = "暂停期间派发", recipientUsernames = new[] { "admin" } });
        Assert.Equal(HttpStatusCode.Conflict, denied.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PutAsJsonAsync($"{rootUrl}/stage",
            new SetProjectPlanStageCommand(null, "过期版本恢复", rootPlan.RowVersion))).StatusCode);

        var restored = await SetStage(null, paused.RowVersion);
        Assert.Contains(await Notices(), item => item.Id == records[0].Id);
        Assert.DoesNotContain(await Notices(), item => item.Id == records[1].Id);
        Assert.Equal(childPlan.RowVersion, (await planning.FindPlanAsync(inherited.Id, default))!.RowVersion);
        await SetStage(ProjectPlanStage.Cancelled, restored.RowVersion);
        Assert.Equal(ReleasePackageState.Draft, (await repository.FindReleasePackageAsync(packageId, default))!.State);
        Assert.DoesNotContain(await Notices(), item => item.Id == records[0].Id);
        var cancelled = (await planning.FindPlanAsync(root.Id, default))!;
        Assert.False(cancelled.ClosePendingWork);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PutAsJsonAsync($"{rootUrl}/stage",
            new SetProjectPlanStageCommand(null, "尝试直接恢复旧任务", cancelled.RowVersion))).StatusCode);

        Task<ProjectPlan> AddPlan(Project project, string? stage = null) => planning.SavePlanAsync(new(
            Guid.NewGuid(), project.Id, Guid.NewGuid(), "停办验收", stage ?? ProjectPlanStage.Design, stage, null, date, date, date,
            1, [], "admin", now, "admin", now, 0) { ApprovalStatus = ProjectPlanApprovalStatus.Approved }, null, null, default);

        async Task<ProjectPlan> SetStage(string? stage, long version)
        {
            using var response = await client.PutAsJsonAsync($"{rootUrl}/stage", new SetProjectPlanStageCommand(stage, "停办验收", version));
            Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
            return (await response.Content.ReadFromJsonAsync<ProjectPlan>())!;
        }

        async Task<UserNotification[]> Notices() =>
            (await client.GetFromJsonAsync<UserNotification[]>("/api/notifications/mine?take=200"))!;
    }

    [Fact]
    public async Task SettingsStopUnplannedProjectsAndCloseUnapprovedChildPlans()
    {
        await using var isolated = new PdmApiFactory();
        using var client = isolated.CreateClient();
        var repository = isolated.Services.GetRequiredService<IPdmRepository>();
        var planning = isolated.Services.GetRequiredService<IProjectPlanningRepository>();
        await ApiTestAuthorization.GrantRoleAsync(repository, "Administrator", AuthorizationActions.BusinessNotifications);
        var company = (await repository.FindUserAsync("admin", default))!.CompanyId!.Value;
        var customer = (await repository.ListCustomersAsync(true, default))[0];
        var root = await AssignProjectManager(repository, await repository.CreateNumberedProjectAsync(new(
            company, "P", 0, customer.Id, "无计划项目停办", null, null, 1, "admin", @"C:\qa-vault", @"C:\qa-release"), default));
        var child = await repository.CreateSubprojectAsync(new(root.Id, "计划未生效", null, 1), default);
        var draftChild = await repository.CreateSubprojectAsync(new(root.Id, "计划草稿", null, 1), default);
        var now = DateTimeOffset.UtcNow;
        var date = DateOnly.FromDateTime(now.DateTime);
        await AddPlan(child.Id, ProjectPlanApprovalStatus.Pending);
        await AddPlan(draftChild.Id, ProjectPlanApprovalStatus.Draft);
        var record = new UserNotification(Guid.NewGuid(), "admin", "ProjectTodo", "未排期项目待办", child.Code, child.Id, null,
            $"project-todo:{child.Id:N}:{Guid.NewGuid():N}", now, null, date);
        await repository.CreateUserNotificationsAsync([record], default);
        var url = $"/api/projects/{root.Id}/work-control";
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(url)).StatusCode);
        AuthorizeAdmin(client);
        var preview = (await client.GetFromJsonAsync<ProjectWorkControlView>(url))!;
        Assert.Null(preview.Stage);
        Assert.Equal(3, preview.Impact.Projects.Count);
        Assert.Contains(preview.Impact.Projects, item => item.Id == child.Id && item.RecordTasks == 1);
        var paused = await Adjust(ProjectPlanStage.Paused, 0);
        Assert.Equal(ProjectPlanStage.Paused, paused.EffectiveStage);
        Assert.Null(await planning.FindPlanAsync(root.Id, default));
        Assert.Equal(ProjectPlanApprovalStatus.Pending, (await planning.FindPlanAsync(child.Id, default))!.ApprovalStatus);
        Assert.DoesNotContain((await client.GetFromJsonAsync<UserNotification[]>("/api/notifications/mine?take=200"))!, item => item.Id == record.Id);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PutAsJsonAsync(url,
            new SetProjectPlanStageCommand(null, "过期提交", 0))).StatusCode);
        var restored = await Adjust(null, paused.Impact.RowVersion);
        Assert.Null(restored.EffectiveStage);
        Assert.Contains((await client.GetFromJsonAsync<UserNotification[]>("/api/notifications/mine?take=200"))!, item => item.Id == record.Id);
        var cancelled = await Adjust(ProjectPlanStage.Cancelled, restored.Impact.RowVersion);
        Assert.Equal(ProjectPlanStage.Cancelled, cancelled.Stage);
        Assert.Null(await planning.FindPlanAsync(root.Id, default));
        Assert.Equal(ProjectPlanApprovalStatus.Rejected, (await planning.FindPlanAsync(child.Id, default))!.ApprovalStatus);
        Assert.Equal(ProjectPlanApprovalStatus.Draft, (await planning.FindPlanAsync(draftChild.Id, default))!.ApprovalStatus);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PutAsJsonAsync(url,
            new SetProjectPlanStageCommand(null, "尝试恢复已取消的项目", cancelled.Impact.RowVersion))).StatusCode);
        Assert.Empty(await planning.ListPendingWorkControlsAsync(default));
        var activities = (await client.GetFromJsonAsync<ProjectActivityItem[]>("/api/project-activities/mine"))!;
        Assert.Single(activities, item => item.Title == "项目已取消" && item.Content.Contains(child.Code));

        Task<ProjectPlan> AddPlan(Guid id, ProjectPlanApprovalStatus status) => planning.SavePlanAsync(new(
            Guid.NewGuid(), id, Guid.NewGuid(), "计划未生效验收", ProjectPlanStage.Design, null, null, date, date, date,
            0, [], "admin", now, "admin", now, 0) { ApprovalStatus = status }, null, null, default);

        async Task<ProjectWorkControlView> Adjust(string? stage, long version)
        {
            using var response = await client.PutAsJsonAsync(url, new SetProjectPlanStageCommand(stage, "执行状态验收", version));
            Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
            return (await response.Content.ReadFromJsonAsync<ProjectWorkControlView>())!;
        }
    }

    [Fact]
    public async Task CompletedPlanTaskAppearsInItsProjectsRecentAuditWindow()
    {
        await using var isolated = new PdmApiFactory();
        using var client = isolated.CreateClient();
        using var scope = isolated.Services.CreateScope();
        var repository = scope.ServiceProvider.GetRequiredService<IPdmRepository>();
        var planning = scope.ServiceProvider.GetRequiredService<IProjectPlanningRepository>();
        var service = scope.ServiceProvider.GetRequiredService<ProjectPlanningService>();
        var company = (await repository.FindUserAsync("admin", default))!.CompanyId!.Value;
        var customer = (await repository.ListCustomersAsync(true, default))[0];
        var project = await repository.CreateNumberedProjectAsync(new(company, "P", 0, customer.Id, "计划记录", null, null, 1, "admin", @"C:\qa-vault", @"C:\qa-release"), default);
        var other = await repository.CreateNumberedProjectAsync(new(company, "P", 0, customer.Id, "其他计划记录", null, null, 1, "admin", @"C:\qa-vault", @"C:\qa-release"), default);
        project = await AssignProjectManager(repository, project);
        var template = (await service.ListTemplatesAsync(false, "admin", UserRole.Administrator, default))[0];
        var draft = await service.GenerateAsync(project.Id, new(template.Id, new DateOnly(2026, 9, 10), 60, false, null), "admin", UserRole.Administrator, default);
        var plan = await planning.SavePlanAsync(draft with { ApprovalStatus = ProjectPlanApprovalStatus.Approved }, draft.RowVersion, null, default);
        var old = DateTimeOffset.UtcNow.AddDays(-1);
        for (var i = 0; i < 205; i++)
            await repository.AppendAuditAsync(new(Guid.NewGuid(), old.AddSeconds(i), "admin", "project.manager-note", nameof(Project), project.Id.ToString(), "较早记录"), default);
        AuthorizeAdmin(client);
        var task = plan.Tasks[0];
        var prefix = $"/api/projects/{project.Id}";
        using var progress = await client.PutAsJsonAsync($"{prefix}/plan/tasks/{task.Id}/progress", new { completionPercent = 100, expectedRowVersion = plan.RowVersion });
        Assert.True(progress.IsSuccessStatusCode, await progress.Content.ReadAsStringAsync());

        var records = await client.GetFromJsonAsync<AuditEntry[]>($"{prefix}/audit?take=200");
        Assert.Equal(200, records!.Length);
        var completed = Assert.Single(records, entry => entry.Action == "project-plan.progress");
        Assert.Equal(nameof(ProjectPlanTask), completed.EntityType);
        Assert.Equal(task.Id.ToString(), completed.EntityId);
        Assert.EndsWith("；100%", completed.Detail);
        Assert.Equal(completed.Id, Assert.Single((await client.GetFromJsonAsync<AuditEntry[]>($"{prefix}/audit?take=1"))!).Id);
        Assert.DoesNotContain((await client.GetFromJsonAsync<AuditEntry[]>($"/api/projects/{other.Id}/audit?take=200"))!, entry => entry.Id == completed.Id);
    }

    [Fact]
    public async Task HolidayOverridesUseScopedPlanEditPermissionAndPreserveApprovedSchedule()
    {
        await using var isolated = new PdmApiFactory();
        using var client = isolated.CreateClient();
        var repository = isolated.Services.GetRequiredService<IPdmRepository>();
        var planning = isolated.Services.GetRequiredService<IProjectPlanningRepository>();
        var company = (await repository.GetProjectNumberingOptionsAsync(default)).Organizations[0].Id;
        var customer = (await repository.ListCustomersAsync(true, default))[0];
        var project = await repository.CreateNumberedProjectAsync(new(company, "P", 0, customer.Id, "项目假期", null, null, 1, "holiday-editor", @"D:\PDM\Vault", @"D:\PDM\Release"), default);
        var outside = await repository.CreateNumberedProjectAsync(new(company, "P", 0, customer.Id, "其他项目", null, null, 1, "holiday-editor", @"D:\PDM\Vault", @"D:\PDM\Release"), default);
        await repository.CreateUserAsync(new(Guid.NewGuid(), "holiday-editor", "假期维护人", "unused", UserRole.Engineer, true, CompanyId: company), default);
        string[] permissions = [PermissionCodes.ProjectView, PermissionCodes.ProjectContentView, ProjectCenterPermissions.Tab("project-plan"),
            ProjectCenterPermissions.Write, PermissionCodes.ProjectPlanEdit, "project.plan.view", "project.plan.update"];
        var template = new AuthorizationTemplate("holiday-editor", "假期维护", "", permissions.Select(code => new AuthorizationGrant(code, ["company"])).ToArray()) { ProjectAssignable = true };
        var settings = await repository.GetAuthorizationSettingsAsync(default);
        settings = await repository.SaveAuthorizationSettingsAsync(settings with
        {
            Templates = settings.Templates.Append(template).ToArray(),
            Assignments = [new(Guid.NewGuid(), "holiday-editor", template.Key, company, "project", project.Id)]
        }, settings.Revision, default);
        var start = new DateOnly(2026, 11, 9);
        var now = DateTimeOffset.UtcNow;
        var plan = await planning.SavePlanAsync(new ProjectPlan(Guid.NewGuid(), project.Id, Guid.NewGuid(), "测试模板", "设计",
            null, null, start, start.AddDays(10), start.AddDays(10), 1, [], "holiday-editor", now, "holiday-editor", now, 0)
            { ApprovalStatus = ProjectPlanApprovalStatus.Approved }, null, null, default);
        var url = $"/api/projects/{project.Id}/plan";
        var holidays = new[] { new ProjectPlanHoliday(start.AddDays(2), "项目停工", true), new ProjectPlanHoliday(start.AddDays(6), "项目补班", false) };
        var input = new { holidays, expectedRowVersion = plan.RowVersion };
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PutAsJsonAsync($"{url}/holidays", input)).StatusCode);
        Authorize(client, "holiday-editor", "Engineer");
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PutAsJsonAsync($"/api/projects/{outside.Id}/plan/holidays", input)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync($"{url}/generate",
            new GenerateProjectPlanCommand(plan.TemplateId, start, 10, true, "覆盖"))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync($"{url}/stage-schedule",
            new { startDate = start, totalDurationDays = 10, expectedRowVersion = plan.RowVersion })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PutAsJsonAsync($"{url}/stage",
            new SetProjectPlanStageCommand(ProjectPlanStage.Paused, "测试", plan.RowVersion))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PutAsJsonAsync($"{url}/tasks/{Guid.NewGuid()}/progress",
            new UpdateProjectPlanTaskProgressCommand(50, start, null, plan.RowVersion))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync($"{url}/reuse",
            new ReuseProjectPlanCommand(outside.Id, [project.Id], true, "测试"))).StatusCode);
        using var response = await client.PutAsJsonAsync($"{url}/holidays", input);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        var saved = (await client.GetFromJsonAsync<ProjectPlan>(url))!;
        Assert.Equal(holidays, saved.HolidayOverrides);
        Assert.Equal(plan.ApprovalStatus, saved.ApprovalStatus);
        Assert.Equal(plan.BaselineVersion, saved.BaselineVersion);
        Assert.Equal(plan.PlannedFinish, saved.PlannedFinish);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PutAsJsonAsync($"{url}/holidays", input)).StatusCode);
        await repository.SaveAuthorizationSettingsAsync(settings with { Assignments = [] }, settings.Revision, default);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PutAsJsonAsync($"{url}/holidays", new { holidays, expectedRowVersion = saved.RowVersion })).StatusCode);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Generate_plan_accepts_post_delivery_dates_and_deferral_flags(bool deferred)
    {
        using var scope = factory.Services.CreateScope();
        var repository = scope.ServiceProvider.GetRequiredService<IPdmRepository>();
        var service = scope.ServiceProvider.GetRequiredService<ProjectPlanningService>();
        var numbering = await repository.GetProjectNumberingOptionsAsync(default);
        var customer = (await repository.ListCustomersAsync(true, default))[0];
        var project = await repository.CreateNumberedProjectAsync(new((await repository.FindUserAsync("admin", default))!.CompanyId!.Value, "P", 0, customer.Id, "交付后排期接口测试", null,
            new DateOnly(2026, 9, 10), 1, "admin", @"D:\PDM\Vault", @"D:\PDM\Release"), default);
        project = await AssignProjectManager(repository, project);
        var template = (await service.ListTemplatesAsync(false, "admin", UserRole.Administrator, default))[0];
        using var client = factory.CreateClient();
        AuthorizeAdmin(client);
        var start = new DateOnly(2026, 9, 10);
        var response = await client.PostAsJsonAsync($"/api/projects/{project.Id}/plan/generate", new
        {
            templateId = template.Id, startDate = start, totalDurationDays = 60, replaceExisting = false,
            independentStages = deferred ? Array.Empty<ProjectPlanStageSchedule>() : [new(ProjectPlanStage.ClientCommissioning, start.AddDays(60), 15), new(ProjectPlanStage.AcceptanceProgress, start.AddDays(75), 15)],
            deferredStages = deferred ? new[] { ProjectPlanStage.ClientCommissioning, ProjectPlanStage.AcceptanceProgress } : Array.Empty<string>()
        });
        response.EnsureSuccessStatusCode();
        using var result = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var tasks = result.RootElement.GetProperty("tasks").EnumerateArray().ToArray();
        if (deferred)
            Assert.DoesNotContain(tasks, task => task.GetProperty("stage").GetString() is ProjectPlanStage.ClientCommissioning or ProjectPlanStage.AcceptanceProgress);
        else
        {
            Assert.Equal("2026-11-09", tasks.Single(task => task.GetProperty("stage").GetString() == ProjectPlanStage.ClientCommissioning).GetProperty("plannedStart").GetString());
            Assert.Equal("2026-11-24", tasks.Single(task => task.GetProperty("stage").GetString() == ProjectPlanStage.AcceptanceProgress).GetProperty("plannedStart").GetString());
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Delete_plan_requires_auth_revision_and_removes_plan_content(bool isChild)
    {
        using var scope = factory.Services.CreateScope();
        var repository = scope.ServiceProvider.GetRequiredService<IPdmRepository>();
        var service = scope.ServiceProvider.GetRequiredService<ProjectPlanningService>();
        var planning = scope.ServiceProvider.GetRequiredService<IProjectPlanningRepository>();
        var numbering = await repository.GetProjectNumberingOptionsAsync(default);
        var customer = (await repository.ListCustomersAsync(true, default))[0];
        var root = await repository.CreateNumberedProjectAsync(new((await repository.FindUserAsync("admin", default))!.CompanyId!.Value, "P", 0, customer.Id, "删除计划接口测试", null,
            new DateOnly(2026, 9, 10), 1, "admin", @"D:\PDM\Vault", @"D:\PDM\Release"), default);
        root = await AssignProjectManager(repository, root);
        var child = isChild ? await repository.CreateSubprojectAsync(new(root.Id, "子项目", null, 1), default) : root;
        var template = (await service.ListTemplatesAsync(false, "admin", UserRole.Administrator, default))[0];
        var draft = await service.GenerateAsync(child.Id, new(template.Id, new DateOnly(2026, 9, 10), 100, false, null), "admin", UserRole.Administrator, default);
        using var client = factory.CreateClient();
        var url = $"/api/projects/{child.Id}/plan";
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.DeleteAsync($"{url}?expectedRowVersion={draft.RowVersion}")).StatusCode);
        await ApiTestAuthorization.EnsureUserAsync(repository, new(Guid.NewGuid(), "other-engineer", "未获授权人员", "unused", UserRole.Engineer, true), default);
        Authorize(client, "other-engineer", "Engineer");
        Assert.Equal(HttpStatusCode.Forbidden, (await client.DeleteAsync($"{url}?expectedRowVersion={draft.RowVersion}")).StatusCode);
        AuthorizeAdmin(client);
        Assert.Equal(HttpStatusCode.Conflict, (await client.DeleteAsync($"{url}?expectedRowVersion=0")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"{url}?expectedRowVersion={draft.RowVersion}")).StatusCode);
        Assert.Null(await planning.FindPlanAsync(child.Id, default));
        Assert.Empty(await planning.ListVersionsAsync(draft.Id, default));
    }

    [Fact]
    public async Task Supplement_stage_schedule_api_preserves_existing_tasks()
    {
        using var scope = factory.Services.CreateScope();
        var repository = scope.ServiceProvider.GetRequiredService<IPdmRepository>();
        var service = scope.ServiceProvider.GetRequiredService<ProjectPlanningService>();
        var planning = scope.ServiceProvider.GetRequiredService<IProjectPlanningRepository>();
        var numbering = await repository.GetProjectNumberingOptionsAsync(default);
        var customer = (await repository.ListCustomersAsync(true, default))[0];
        var project = await repository.CreateNumberedProjectAsync(new((await repository.FindUserAsync("admin", default))!.CompanyId!.Value, "P", 0, customer.Id, "补充阶段接口测试", null,
            new DateOnly(2026, 9, 10), 1, "admin", @"D:\PDM\Vault", @"D:\PDM\Release"), default);
        project = await AssignProjectManager(repository, project);
        var template = (await service.ListTemplatesAsync(false, "admin", UserRole.Administrator, default))[0];
        var plan = await service.GenerateAsync(project.Id, new(template.Id, new DateOnly(2026, 9, 10), 60, false, null), "admin", UserRole.Administrator, default);
        var legacy = await planning.SavePlanAsync(plan with { StageSchedules = [] }, plan.RowVersion, null, default);
        using var client = factory.CreateClient();
        AuthorizeAdmin(client);
        var response = await client.PostAsJsonAsync($"/api/projects/{project.Id}/plan/stage-schedule", new { startDate = "2026-09-10", totalDurationDays = 60, expectedRowVersion = legacy.RowVersion });
        response.EnsureSuccessStatusCode();
        var saved = (await planning.FindPlanAsync(project.Id, default))!;
        Assert.Equal(legacy.Tasks, saved.Tasks);
        Assert.Equal(60, saved.StageSchedules.Sum(stage => stage.DurationDays));
        Assert.Equal(legacy.RowVersion + 1, saved.RowVersion);
    }

    [Fact]
    public async Task Explicit_sync_api_creates_a_missing_follower_draft()
    {
        using var scope = factory.Services.CreateScope();
        var repository = scope.ServiceProvider.GetRequiredService<IPdmRepository>();
        var service = scope.ServiceProvider.GetRequiredService<ProjectPlanningService>();
        var planning = scope.ServiceProvider.GetRequiredService<IProjectPlanningRepository>();
        var numbering = await repository.GetProjectNumberingOptionsAsync(default);
        var customer = (await repository.ListCustomersAsync(true, default))[0];
        var root = await repository.CreateNumberedProjectAsync(new((await repository.FindUserAsync("admin", default))!.CompanyId!.Value, "P", 0, customer.Id, "显式同步接口测试", null,
            new DateOnly(2026, 9, 10), 1, "admin", @"D:\PDM\Vault", @"D:\PDM\Release"), default);
        root = await AssignProjectManager(repository, root);
        var template = (await service.ListTemplatesAsync(false, "admin", UserRole.Administrator, default))[0];
        var master = await service.GenerateAsync(root.Id, new(template.Id, new DateOnly(2026, 9, 10), 60, false, null), "admin", UserRole.Administrator, default);
        var lateChild = await repository.CreateSubprojectAsync(new(root.Id, "后建子项目", null, 1), default);
        using var client = factory.CreateClient();
        AuthorizeAdmin(client);

        var response = await client.PutAsJsonAsync($"/api/projects/{root.Id}/plan", new
        {
            tasks = master.Tasks,
            changeReason = "同步跟随项目",
            expectedRowVersion = master.RowVersion,
            createMissingFollowers = true
        });

        response.EnsureSuccessStatusCode();
        var follower = Assert.IsType<ProjectPlan>(await planning.FindPlanAsync(lateChild.Id, default));
        Assert.True(follower.FollowsParentPlan);
        Assert.Equal(master.Id, follower.ParentPlanId);
    }

    [Fact]
    public async Task Batch_child_schedule_edits_require_different_independent_plans_and_save_atomically()
    {
        await using var isolated = new PdmApiFactory();
        using var client = isolated.CreateClient();
        var repository = isolated.Services.GetRequiredService<IPdmRepository>();
        var planning = isolated.Services.GetRequiredService<IProjectPlanningRepository>();
        var company = (await repository.FindUserAsync("admin", default))!.CompanyId!.Value;
        var customer = (await repository.ListCustomersAsync(true, default))[0];
        var root = await AssignProjectManager(repository, await repository.CreateNumberedProjectAsync(new(
            company, "P", 0, customer.Id, "子项目排期批量验收", null, null, 1, "admin", @"D:\PDM\Vault", @"D:\PDM\Release"), default));
        var baseDay = new DateOnly(2027, 2, 1);
        var templateIds = new[] { Guid.NewGuid(), Guid.NewGuid() };
        var templateId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var master = await CreatePlan(root, 0);
        var first = await AddChild("单独调整一", 3);
        var second = await AddChild("单独调整二", 7);
        var same = await AddChild("独立但日期相同", 0);
        var follower = await AddChild("跟随主计划", 4, true);
        var pending = await AddChild("已送审", 9, status: ProjectPlanApprovalStatus.Pending);
        var approved = await AddChild("已生效", 10, status: ProjectPlanApprovalStatus.Approved);
        var url = $"/api/projects/{root.Id}/plan/child-schedules";
        var editFirst = new ChildPlanDateEdit(first.ProjectId, first.RowVersion, baseDay.AddDays(5));
        var editSecond = new ChildPlanDateEdit(second.ProjectId, second.RowVersion, null,
            [new(second.Tasks[0].Id, baseDay.AddDays(10), baseDay.AddDays(11))]);
        var command = new BatchEditChildPlanDatesCommand(master.RowVersion, [editFirst, editSecond]);
        AuthorizeAdmin(client);
        var portfolio = (await client.GetFromJsonAsync<ProjectPlanPortfolio>($"/api/projects/{root.Id}/plan/portfolio"))!;
        Assert.NotEmpty(Assert.Single(portfolio.Projects, item => item.ProjectId == first.ProjectId).ScheduleDifferences!);
        Assert.Empty(Assert.Single(portfolio.Projects, item => item.ProjectId == same.ProjectId).ScheduleDifferences!);
        Assert.Null(Assert.Single(portfolio.Projects, item => item.ProjectId == follower.ProjectId).ScheduleDifferences);
        Assert.Contains("正在审批", Assert.Single(portfolio.Projects, item => item.ProjectId == pending.ProjectId).BatchEditBlockedReason);
        Assert.Contains("已生效", Assert.Single(portfolio.Projects, item => item.ProjectId == approved.ProjectId).BatchEditBlockedReason);

        using var response = await client.PostAsJsonAsync(url + "/preview", command);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        var preview = (await response.Content.ReadFromJsonAsync<ChildPlanDatePreview[]>())!;
        Assert.Equal(baseDay.AddDays(5), preview[0].PlannedStart);
        Assert.Equal(baseDay.AddDays(12), preview[1].Tasks[1].PlannedStart);
        Assert.Equal(first.RowVersion, (await planning.FindPlanAsync(first.ProjectId, default))!.RowVersion);
        foreach (var rejected in new[] { same, follower })
        {
            Assert.Equal(HttpStatusCode.BadRequest, (await client.PutAsJsonAsync(url, command with
            {
                Projects = [editFirst, new(rejected.ProjectId, rejected.RowVersion, baseDay.AddDays(18))]
            })).StatusCode);
        }
        foreach (var locked in new[] { pending, approved })
        {
            Assert.Equal(HttpStatusCode.Conflict, (await client.PutAsJsonAsync(url, command with
            {
                Projects = [editFirst, new(locked.ProjectId, locked.RowVersion, baseDay.AddDays(18))]
            })).StatusCode);
        }
        var staleEdit = command with { Projects = [editFirst, editSecond with { ExpectedRowVersion = 0 }] };
        Assert.Equal(HttpStatusCode.Conflict, (await client.PutAsJsonAsync(url, staleEdit)).StatusCode);
        Assert.Equal(first.RowVersion, (await planning.FindPlanAsync(first.ProjectId, default))!.RowVersion);

        await repository.CreateUserAsync(new(Guid.NewGuid(), "child-schedule-reader", "子计划复核", "unused", UserRole.ProductionViewer,
            true, RoleCode: "child-schedule-reader", CompanyId: company), default);
        string[] read = [PermissionCodes.ProjectView, PermissionCodes.ProjectContentView, ProjectCenterPermissions.Tab("project-plan"), ProjectPlanPermissions.View];
        var reader = new AuthorizationTemplate("child-schedule-reader", "只读子计划", "", read.Select(code => new AuthorizationGrant(code, ["company"])).ToArray(), "child-schedule-reader");
        var editor = new AuthorizationTemplate("child-schedule-editor", "单项目排期编辑", "",
            read.Concat([ProjectCenterPermissions.Write, ProjectPlanPermissions.Update]).Select(code => new AuthorizationGrant(code, ["company"])).ToArray()) { ProjectAssignable = true };
        var settings = await repository.GetAuthorizationSettingsAsync(default);
        settings = await repository.SaveAuthorizationSettingsAsync(settings with
        {
            Templates = [.. settings.Templates, reader, editor],
            Assignments = [.. settings.Assignments, new(Guid.NewGuid(), "child-schedule-reader", editor.Key, company, "project", first.ProjectId)]
        }, settings.Revision, default);
        Authorize(client, "child-schedule-reader", "ProductionViewer");
        var single = command with { Projects = [editFirst] };
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync(url + "/preview", single)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PutAsJsonAsync(url, command)).StatusCode);
        await repository.SaveAuthorizationSettingsAsync(settings with { Assignments = settings.Assignments.Where(item => item.TemplateKey != editor.Key).ToArray() }, settings.Revision, default);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PutAsJsonAsync(url, single)).StatusCode);
        Assert.Equal(first.RowVersion, (await planning.FindPlanAsync(first.ProjectId, default))!.RowVersion);

        AuthorizeAdmin(client);
        using var save = await client.PutAsJsonAsync(url, command);
        Assert.True(save.IsSuccessStatusCode, await save.Content.ReadAsStringAsync());
        var results = (await save.Content.ReadFromJsonAsync<ProjectPlan[]>())!;
        Assert.Equal(2, results.Length);
        Assert.Equal(preview.Select(item => item.PlannedStart), results.Select(plan => plan.PlannedStart));
        Assert.Equal(first.Tasks[0].BaselineStart, results[0].Tasks[0].BaselineStart);
        Assert.Equal(first.Tasks[0].ActualStart, results[0].Tasks[0].ActualStart);
        Assert.Equal(master.RowVersion, (await planning.FindPlanAsync(root.Id, default))!.RowVersion);
        Assert.Equal(follower.RowVersion, (await planning.FindPlanAsync(follower.ProjectId, default))!.RowVersion);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PutAsJsonAsync(url, command)).StatusCode);
        var editable = await planning.SavePlanAsync(approved with
        {
            ChangeDraftSource = approved,
            ChangeRequest = new(Guid.NewGuid(), [], "独立排期调整", "admin", now, "admin", ProjectPlanApprovalStatus.Approved)
        }, approved.RowVersion, null, default);
        using var saveDraft = await client.PutAsJsonAsync(url, command with
        {
            Projects = [new(approved.ProjectId, editable.RowVersion, baseDay.AddDays(14))]
        });
        Assert.True(saveDraft.IsSuccessStatusCode, await saveDraft.Content.ReadAsStringAsync());
        var approvedResult = Assert.Single((await saveDraft.Content.ReadFromJsonAsync<ProjectPlan[]>())!);
        Assert.Equal(approved.PlannedStart, approvedResult.ChangeDraftSource!.PlannedStart);
        Assert.Equal(baseDay.AddDays(14), approvedResult.PlannedStart);

        async Task<ProjectPlan> AddChild(string name, int days, bool followed = false, ProjectPlanApprovalStatus status = ProjectPlanApprovalStatus.Draft)
            => await CreatePlan(await repository.CreateSubprojectAsync(new(root.Id, name, null, 1), default), days, followed ? master.Id : null, status);

        Task<ProjectPlan> CreatePlan(Project project, int days, Guid? parent = null, ProjectPlanApprovalStatus status = ProjectPlanApprovalStatus.Draft)
        {
            var start = baseDay.AddDays(days);
            var firstTask = new ProjectPlanTask(Guid.NewGuid(), "机械设计", ProjectPlanStage.Design, null, 2,
                start, start.AddDays(1), start, start.AddDays(1), null, null, 0, ProjectPlanTaskStatus.NotStarted, [], 1, false, true, 10)
                { TemplateTaskId = templateIds[0] };
            var secondTask = firstTask with
            {
                Id = Guid.NewGuid(), Name = "设计检查", PlannedStart = start.AddDays(2), PlannedFinish = start.AddDays(3),
                TemplateTaskId = templateIds[1], PredecessorTaskIds = [firstTask.Id], SortOrder = 20,
            };
            return planning.SavePlanAsync(new ProjectPlan(Guid.NewGuid(), project.Id, templateId, "测试排期", ProjectPlanStage.Design, null, null,
                start, start.AddDays(3), start.AddDays(3), 1, [firstTask, secondTask], "admin", now, "admin", now, 0)
                { FollowsParentPlan = parent.HasValue, ParentPlanId = parent, ApprovalStatus = status }, null, null, default);
        }
    }

    private static Task<Project> AssignProjectManager(IPdmRepository repository, Project project) =>
        repository.SetMainProjectStaffingAsync(project.Id, new("admin", [], []), "admin", default);

    private static void AuthorizeAdmin(HttpClient client) => Authorize(client, "admin", "Administrator");

    private static void Authorize(HttpClient client, string username, string role)
    {
        var jwt = new JwtSecurityToken("upton-pdm", "upton-pdm-clients",
            [new Claim(ClaimTypes.Name, username), new Claim(ClaimTypes.Role, role)], expires: DateTime.UtcNow.AddMinutes(10),
            signingCredentials: new SigningCredentials(new SymmetricSecurityKey(Encoding.UTF8.GetBytes("development-only-pdm-signing-key-2026")), SecurityAlgorithms.HmacSha256));
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", new JwtSecurityTokenHandler().WriteToken(jwt));
    }

    [Fact]
    public async Task Approved_plan_change_request_grants_draft_without_approval_step()
    {
        using var scope = factory.Services.CreateScope();
        var repository = scope.ServiceProvider.GetRequiredService<IPdmRepository>();
        var service = scope.ServiceProvider.GetRequiredService<ProjectPlanningService>();
        var planning = scope.ServiceProvider.GetRequiredService<IProjectPlanningRepository>();
        var numbering = await repository.GetProjectNumberingOptionsAsync(default);
        var customer = (await repository.ListCustomersAsync(true, default))[0];
        var project = await repository.CreateNumberedProjectAsync(new((await repository.FindUserAsync("admin", default))!.CompanyId!.Value, "P", 0, customer.Id, "计划变更申请接口测试", null,
            new DateOnly(2026, 9, 10), 1, "admin", @"D:\PDM\Vault", @"D:\PDM\Release"), default);
        project = await AssignProjectManager(repository, project);
        var template = (await service.ListTemplatesAsync(false, "admin", UserRole.Administrator, default))[0];
        var draft = await service.GenerateAsync(project.Id, new(template.Id, new DateOnly(2026, 9, 10), 60, false, null), "admin", UserRole.Administrator, default);
        var plan = await planning.SavePlanAsync(draft with { ApprovalStatus = ProjectPlanApprovalStatus.Approved, ApprovedBy = "admin" }, draft.RowVersion, null, default);
        using var client = factory.CreateClient();
        var change = new SubmitProjectPlanChangeCommand([], "客户调整", plan.RowVersion);
        var url = $"/api/projects/{project.Id}/plan";
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsJsonAsync($"{url}/change-request", change)).StatusCode);
        AuthorizeAdmin(client);
        Assert.False((await client.PutAsJsonAsync(url, new { tasks = plan.Tasks, changeReason = "直接修改", expectedRowVersion = plan.RowVersion })).IsSuccessStatusCode);
        (await client.PostAsJsonAsync($"{url}/change-request", change)).EnsureSuccessStatusCode();
        var pending = (await planning.FindPlanAsync(project.Id, default))!;
        // 变更权限提交即生效：申请直接为已批准并同时生成变更草稿，原计划在草稿完成前继续生效。
        Assert.Equal(plan.Tasks, pending.Tasks);
        Assert.Equal(ProjectPlanApprovalStatus.Approved, pending.ChangeRequest!.Status);
        Assert.Equal("admin", pending.ChangeRequest.DecidedBy);
        Assert.NotNull(pending.ChangeDraftSource);
        Assert.Equal(plan.Tasks, pending.ChangeDraftSource!.Tasks);
        // 免审批后不再有决策步骤：对已批准的变更申请再次决策会被拒绝。
        Assert.False((await client.PostAsJsonAsync($"{url}/decision", new { expectedRowVersion = pending.RowVersion, approve = true, comment = "同意" })).IsSuccessStatusCode);
        var editable = pending;
        Assert.Equal(plan.Tasks, editable.Tasks);
        var tasks = editable.Tasks.Select((task, index) => index == 0
            ? task with { PlannedStart = new(2026, 9, 12), PlannedFinish = new(2026, 9, 14), DurationDays = 3 }
            : task).ToArray();
        (await client.PutAsJsonAsync(url, new { tasks, changeReason = "保存草稿", expectedRowVersion = editable.RowVersion })).EnsureSuccessStatusCode();
        var savedDraft = (await planning.FindPlanAsync(project.Id, default))!;
        Assert.Equal(plan.Tasks[0].PlannedStart, savedDraft.ChangeDraftSource!.Tasks[0].PlannedStart);
        (await client.PostAsJsonAsync($"{url}/change-complete", new { expectedRowVersion = savedDraft.RowVersion })).EnsureSuccessStatusCode();
        var activated = (await planning.FindPlanAsync(project.Id, default))!;
        Assert.Null(activated.ChangeDraftSource);
        Assert.Equal(new DateOnly(2026, 9, 12), activated.Tasks[0].PlannedStart);
        Assert.Equal(ProjectPlanApprovalStatus.Approved, activated.ApprovalStatus);
    }
}
