using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;
using static Upton.Pdm.Api.ProjectReportBoards;

namespace Upton.Pdm.Api.Tests;

public sealed partial class ProjectReportingApiTests
{
    private const string Boards = "/api/project-report/boards";
    private static readonly DateTimeOffset BoardNow = new(2026, 12, 11, 16, 10, 0, TimeSpan.Zero);
    private static readonly DateOnly Today = new(2026, 12, 12);

    private static ProjectPlanTask Work(int start, int finish, string? person = "private-person") =>
        new(Guid.NewGuid(), "private-task", ProjectPlanStage.Design, person, finish - start + 1,
            Today.AddDays(start), Today.AddDays(finish), null, null, null, null, 0, ProjectPlanTaskStatus.NotStarted,
            [], 1, false, true, 1) { WorkflowKey = ProjectPlanWorkflowTask.MechanicalDesign };

    private static WorkbenchProject BoardProject(params ProjectPlanTask[] tasks)
    {
        var project = new Project(Guid.NewGuid(), "private-code", "private-project", "private-owner", "", "", true)
        {
            CustomerName = "private-customer", CanReadContent = true,
            EffectiveProjectPermissions = ["project.plan.view", ProjectCenterPermissions.Tab("project-plan"),
                "project.opl.view", ProjectCenterPermissions.Tab("opl")]
        };
        var plan = new ProjectPlan(Guid.NewGuid(), project.Id, Guid.NewGuid(), "private-plan", ProjectPlanStage.Design,
            null, null, Today, Today, Today, 1, tasks, "private-person", BoardNow, "private-person", BoardNow, 1)
        {
            ApprovalStatus = ProjectPlanApprovalStatus.Approved,
            Stages = [new(ProjectPlanStage.Design, "private-stage") { ParticipatesInDelivery = true }]
        };
        return new(project, plan, "Approved", null, null, null, ["private-warning"], false, 35, OplOpenCount: 3);
    }

    private static ProjectReportingView BoardSnapshot(params WorkbenchProject[] projects) => new(
        new([], "private-view", BoardNow, projects, []), false, "private-scope",
        projects.Select(item => new ReportProjectDetail(item.Project.Id, new(12345678, null, null, null, []),
            BoardNow.AddDays(-5), [], ["private-warning"])).ToArray(), BoardNow);

    [Fact]
    public void BoardProjectionWhitelistsStagesAndRespectsPerProjectPermissions()
    {
        var original = BoardProject(Work(-2, -1));
        var custom = BoardProject(Work(0, 2) with { Stage = "private-stage", WorkflowKey = "private-workflow" });
        custom = custom with { Plan = custom.Plan! with { CurrentStage = "private-stage" } };
        var denied = original with
        {
            Project = original.Project with { EffectiveProjectPermissions = ["project.opl.view"], DeliveryDate = Today }
        };
        var hidden = BoardProject(Work(-2, -1));
        var report = BoardSnapshot(denied, custom, hidden with { Project = hidden.Project with { CanReadContent = false } });
        var result = Build(report, BoardNow);
        Assert.Equal([0, 0, 0, 0, 0, 2], result.Project.Stages);
        Assert.Null(result.Design);
        Assert.Null(result.Project.Due);
        Assert.Equal(1, result.Project.Other.Sum());
        Assert.Equal(1, result.Project.AgeUnknown);
        var noPlan = Build(BoardSnapshot(denied), BoardNow);
        Assert.False(noPlan.Project.HasPlans);
        Assert.Null(noPlan.Project.Blocked);
        Assert.Equal(0, noPlan.Project.Warned.Sum());
        var json = JsonSerializer.Serialize(result, JsonSerializerOptions.Web);
        Assert.DoesNotContain("private-", json);
        Assert.DoesNotContain("12345678", json);
        Assert.DoesNotContain("assignee", json);
        Assert.DoesNotContain("projectId", json);
        Assert.All(report.Workbench.Projects, item => Assert.DoesNotContain(item.Project.Id.ToString(), json));
    }

    [Fact]
    public void BoardsOnlyCountOpenEffectiveTasksOnceAndUseInclusiveSevenDayWindow()
    {
        var first = Work(-3, -1);
        var blocked = Work(0, 0, "A、b") with
        {
            PredecessorTaskIds = [first.Id], WorkflowKey = ProjectPlanWorkflowTask.DrawingReview
        };
        var root = BoardProject(first, blocked, Work(0, 6, "a"), Work(7, 7));
        var child = BoardProject(first with { Id = Guid.NewGuid(), SourceTaskId = first.Id });
        child = child with { Project = child.Project with { ParentProjectId = root.Project.Id } };
        var other = BoardProject(Work(0, 0, "A;b") with { WorkflowKey = ProjectPlanWorkflowTask.ElectricalBom });
        var draft = BoardProject(Work(0, 0, "a"));
        var paused = BoardProject(Work(-1, 3, "a"));
        var report = BoardSnapshot(root, child, other,
            draft with { Plan = draft.Plan! with { ApprovalStatus = ProjectPlanApprovalStatus.Draft } },
            paused with { Project = paused.Project with { BusinessStatus = "Paused" } });
        var risk = new ProjectWorkbenchRisk(Guid.NewGuid(), child.Project.Id, "private-risk", "", "", Today, "", "", BoardNow);
        var result = Build(report with { Workbench = report.Workbench with { Risks = [risk, risk with { Closed = true }] } }, BoardNow);
        Assert.Equal(3, result.Project.Stages.Sum());
        Assert.Equal(1, result.Project.Blocked!.Sum());
        Assert.Equal(1, result.Project.Due!.Sum());
        Assert.Equal(1, result.Project.Opened[5]);
        Assert.Equal(result.Project.Primary.Sum(), result.Project.Warned.Sum());
        var design = Assert.IsType<DesignSummary>(result.Design);
        Assert.Equal([3, 1, 0, 0, 1, 0], design.Tasks);
        Assert.Equal([1, 1, 0, 0, 1, 0], design.Projects);
        Assert.Equal([1, 1, 0, 0], design.Parallel);
        Assert.Equal(1, design.LateProjects);
        Assert.Equal(1, design.Late.Sum());
        Assert.Equal(2, design.DueProjects);
        Assert.Equal([2, 0, 0, 0, 0, 0, 1], design.Due);
        Assert.Equal([1, 1, 0, 0, 1, 0], design.Overlap);
        Assert.Equal(2, design.OverlapProjects);
        Assert.Equal(3, design.Scheduled);
        Assert.Equal([0, 2, 0, 0], design.Staff);
        var own = Build(BoardSnapshot(root, child), BoardNow);
        Assert.Equal(0, own.Design!.Overlap.Sum());
    }

    [Fact]
    public void BoardsSeparateLateCompletedFromUnfinishedAndExcludeCancelledAndUnknownFromRates()
    {
        var late = BoardProject(Work(-4, -2) with { ActualFinish = Today });
        var onTime = BoardProject(Work(-31, -30) with { ActualFinish = Today.AddDays(-30) });
        var cancelled = BoardProject(Work(-3, -1));
        var result = Build(BoardSnapshot(late,
            onTime with { Project = onTime.Project with { BusinessStatus = "Completed" } },
            cancelled with { Project = cancelled.Project with { BusinessStatus = "Cancelled" } },
            BoardProject(Work(-30, -29)), BoardProject(Work(-60, -60)), BoardProject()), BoardNow);
        Assert.Equal(4, result.Project.Stages.Sum());
        Assert.Equal(2, result.Project.Late!.Sum());
        Assert.Equal(new Sample(0, 2), result.Project.DeliveryTrend[5]);
        Assert.Equal(new Sample(1, 3), result.Project.DeliveryTrend[4]);
        Assert.Null(result.Project.DeliveryTrend[6]);
        Assert.Equal(result.Project.DeliveryTrend, result.Project.DesignTrend);
    }

    [Fact]
    public void PortfolioUsesSelectedCalendarWeekForEventsButNeverInventsPastProjectStates()
    {
        var p = BoardProject(Work(-15, -8) with { ActualFinish = Today.AddDays(-7) }, Work(-1, 1), Work(1, 1))
            with { OplOpenCount = 0 };
        var risk = new ProjectWorkbenchRisk(Guid.NewGuid(), p.Project.Id, "private", "", "", Today, "", "",
            BoardNow.AddDays(-9), Closed: true, ClosedAt: BoardNow);
        var source = BoardSnapshot(p);
        var report = source with { Workbench = source.Workbench with { Risks = [risk] } };
        var current = Build(report, BoardNow);
        var previous = Build(report, BoardNow, previous: true);
        Assert.Equal(Today.AddDays(-5), current.WeekStart);
        Assert.Equal(Today.AddDays(-12), previous.WeekStart);
        Assert.Equal(Today, previous.AsOf);
        Assert.Equal(current.Project.Stages, previous.Project.Stages);
        Assert.Equal(current.Project.Due, previous.Project.Due);
        Assert.Equal(1, previous.Project.Opened[3]);
        Assert.Equal(1, current.Project.Closed[5]);
        Assert.Null(current.Project.Opened[6]);
        Assert.Equal(1, previous.Design!.Planned[4]);
        Assert.Equal(1, previous.Design.Completed[5]);
        Assert.Equal(2, current.Design!.Planned[6]);
        Assert.Null(current.Design.Completed[6]);
        Assert.Equal(1, current.Design.Active[0][6]);
        Assert.Equal(2, current.Design.Tasks.Sum());
        Assert.Equal(1, current.Design.Projects.Sum());
    }

    [Fact]
    public void PortfolioCountsOnePrimaryRiskPerProjectAndKeepsIndependentFlags()
    {
        var previous = Work(-7, -5);
        var blocked = Work(-4, -2) with { PredecessorTaskIds = [previous.Id] };
        var late = BoardProject(previous, blocked);
        var due = BoardProject(Work(0, 6)) with { OplOpenCount = 0 };
        var result = Build(BoardSnapshot(late, due), BoardNow).Project;
        Assert.Equal(2, result.Stages.Sum());
        Assert.Equal(1, result.Warned.Sum());
        Assert.Equal([1, 0, 0], result.Primary);
        Assert.Equal(1, result.Blocked!.Sum());
        Assert.Equal(1, result.Other.Sum());
        Assert.Equal([1, 0, 0, 0], result.RiskAge);
        Assert.Equal(1, result.Due![6]);
        Assert.Equal(0, result.DueWarned!.Sum());
    }

    [Fact]
    public async Task BoardEndpointRechecksReportPermissionAndCompanyScopeEvenOnCacheHits()
    {
        await using var factory = new PdmApiFactory();
        using var client = factory.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(Boards)).StatusCode);
        await Initialize(factory, "engineer", UserRole.Engineer);
        client.DefaultRequestHeaders.Authorization = new("Bearer", Token("engineer", "Engineer"));
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(Boards)).StatusCode);
        var repository = factory.Services.GetRequiredService<IPdmRepository>();
        var initial = await repository.GetAuthorizationSettingsAsync(default);
        await ApiTestAuthorization.GrantRoleAsync(repository, "Engineer", AuthorizationActions.ProjectReporting);
        var limited = await client.GetFromJsonAsync<View>(Boards + "?scope=company&view=division");
        Assert.NotNull(limited);
        Assert.False(limited.CanViewCompany);
        Assert.Equal(0, limited.Project.Stages.Sum());
        Assert.Null(limited.Design);
        Assert.All(limited.Project.Opened, item => Assert.Null(item));
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync(Boards + "?period=invalid")).StatusCode);
        var company = (await repository.FindUserAsync("engineer", default))!.CompanyId;
        var directory = await repository.GetOrganizationDirectoryAsync(default);
        using var foreign = new HttpRequestMessage(HttpMethod.Get, Boards);
        foreign.Headers.Add("X-Company-Id", directory.Organizations.First(item => item.Id != company).Id.ToString());
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.SendAsync(foreign)).StatusCode);
        var granted = await repository.GetAuthorizationSettingsAsync(default);
        await repository.SaveAuthorizationSettingsAsync(granted with { Templates = initial.Templates }, granted.Revision, default);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(Boards)).StatusCode);
    }

    [Fact]
    public async Task BoardAndReportShareAReauthorizedSnapshotAndBoardPayloadIsSmaller()
    {
        await using var factory = new PdmApiFactory();
        using var client = factory.CreateClient();
        await Initialize(factory, "admin", UserRole.Administrator);
        client.DefaultRequestHeaders.Authorization = new("Bearer", Token("admin", "Administrator"));
        var repository = factory.Services.GetRequiredService<IPdmRepository>();
        var planning = factory.Services.GetRequiredService<IProjectPlanningRepository>();
        var company = (await repository.FindUserAsync("admin", default))!.CompanyId!.Value;
        var customer = Guid.Parse("c0046500-0000-0000-0000-000000000001");
        for (var index = 1; index <= 47; index++)
        {
            var project = await repository.CreateNumberedProjectAsync(new(company, "P", 2, customer,
                $"private-project-{index}", null, Today, 1, "admin", factory.VaultRoot, factory.VaultRoot), default);
            var stages = ProjectPlanStage.Defaults;
            var gates = new[] { ProjectPlanWorkflowTask.MechanicalDesign, ProjectPlanWorkflowTask.DrawingReview,
                ProjectPlanWorkflowTask.StandardBom, ProjectPlanWorkflowTask.NonStandardBom, ProjectPlanWorkflowTask.ElectricalBom, null };
            var plan = BoardProject(Enumerable.Range(0, 8).Select(i =>
            {
                int finish = index % 24 - 16 + i;
                var task = Work(finish - 2, finish, $"private-user-{(index + i) % 17}") with { WorkflowKey = gates[(i + index) % 6] };
                return finish < 0 && index % 7 != 0 ? task with { ActualFinish = Today.AddDays(finish + (index % 9 == 0 ? 1 : 0)) } : task;
            }).ToArray()).Plan! with { CurrentStage = stages[index % stages.Count].Code };
            await planning.SavePlanAsync(plan with { ProjectId = project.Id }, null, null, default);
        }
        var baseline = await ReadReport(client);
        var warm = await client.GetFromJsonAsync<View>(Boards);
        Assert.NotNull(warm);
        Assert.True(warm.CanViewCompany);
        Assert.NotNull(warm.GeneratedAt);
        Assert.Equal(baseline.GeneratedAt, warm.GeneratedAt);
        Assert.True(warm.Project.Stages.Sum() >= 47);
        Assert.NotNull(warm.Design);
        var previous = await client.GetFromJsonAsync<View>(Boards + "?period=previous");
        Assert.NotNull(previous);
        Assert.Equal("previous", previous.Period);
        Assert.Equal(warm.GeneratedAt, previous.GeneratedAt);
        Assert.Equal(warm.WeekStart.AddDays(-7), previous.WeekStart);
        for (var i = 0; i < 3; i++)
        {
            var started = Stopwatch.GetTimestamp();
            var full = await client.GetByteArrayAsync("/api/project-report");
            var elapsed = Stopwatch.GetElapsedTime(started);
            started = Stopwatch.GetTimestamp();
            using var response = await client.GetAsync(Boards);
            response.EnsureSuccessStatusCode();
            var bytes = await response.Content.ReadAsByteArrayAsync();
            var projected = Stopwatch.GetElapsedTime(started);
            Assert.True(response.Headers.CacheControl?.NoStore);
            Assert.True(bytes.Length < full.Length);
            Assert.DoesNotContain("private-", System.Text.Encoding.UTF8.GetString(bytes));
            Assert.Equal(warm.GeneratedAt, JsonSerializer.Deserialize<View>(bytes, JsonSerializerOptions.Web)!.GeneratedAt);
            Console.WriteLine($"Board comparison: {warm.Project.Stages.Sum()} roots, full {full.Length} B / {elapsed.TotalMilliseconds:F1} ms, boards {bytes.Length} B / {projected.TotalMilliseconds:F1} ms.");
        }
    }
}
