using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;
using Xunit.Abstractions;

namespace Upton.Pdm.Api.Tests;

public sealed class ElectricalManagerFinalApiTests(ITestOutputHelper output)
{
    private const string Lead = "electrical-unit-lead", Author = "electrical-author", Job = "HardwareEngineer";
    private const string CopyMessage = "电气件 BOM 终审已通过";
    private const string Inbox = "/api/approval-tasks/mine";
    private static readonly Guid Company = Guid.Parse("70000000-0000-0000-0000-000000000001");

    private sealed record Fixture(IPdmRepository Store, Project Project, OrganizationUnit Unit, Guid[] Items)
    {
        public async Task Configure(ApprovalAssigneeSource source, string? reviewer = null)
        {
            var settings = await Store.GetSystemSettingsAsync(default);
            var flow = settings.ApprovalWorkflows.Electrical with
            {
                Layout = null, Steps = [
                    new(ApprovalStage.HardwareEngineer, "发布人员自审", ApprovalAssigneeSource.Submitter),
                    new(ApprovalStage.StandardizationSupervisor, "标准化主管终审", source, reviewer,
                        source == ApprovalAssigneeSource.FixedUnitManager ? Unit.Id : null)
                    { CopyOnApproval = new("Submitter", "", CopyMessage) }]
            };
            await Store.UpdateSystemSettingsAsync(settings with
            {
                ApprovalWorkflows = settings.ApprovalWorkflows with { Electrical = flow }
            }, default);
        }

        public async Task Permit(bool allow)
        {
            var settings = await Store.GetAuthorizationSettingsAsync(default);
            var assignments = settings.Assignments.Where(a => a.TemplateKey != "individual-final").ToList();
            if (allow) assignments.Add(new(Guid.NewGuid(), Lead, "individual-final", Company, "company"));
            await Store.SaveAuthorizationSettingsAsync(settings with
            {
                Templates = [.. settings.Templates.Where(t => t.Key != "individual-final"),
                    new("individual-final", "电气终审专项", "", [new(ElectricalApprovalPermissions.Final, ["company"])])],
                Assignments = assignments
            }, settings.Revision, default);
        }

        public Task<HttpResponseMessage> Draft(HttpClient client) => client.PostAsJsonAsync("/api/release-packages",
            new { projectId = Project.Id, scope = "ElectricalLongLead", selectedBomItemIds = Items, changeReason = "前期下发" });
    }

    private static async Task<Fixture> Prepare(PdmApiFactory factory, string actor)
    {
        var repo = factory.Services.GetRequiredService<IPdmRepository>();
        var seed = (await repo.ListProjectsAsync(default)).First();
        var project = await repo.CreateNumberedProjectAsync(new(Company, "C", 2,
            Guid.Parse("c0046500-0000-0000-0000-000000000001"), "电气终审验证", null, new(2026, 10, 1), 1, "admin",
            factory.VaultRoot, Path.Combine(factory.VaultRoot, "release")), default);
        var unit = await repo.SaveOrganizationUnitAsync(new(null, Company, null, "BZH-DQ", "电气标准化",
            OrganizationUnitKind.Department, true, 0), default);
        foreach (var person in new[] { Lead, Author })
        {
            await ApiTestAuthorization.CreateUserAsync(repo, new(Guid.NewGuid(), person, "同名测试", "unused",
                UserRole.Engineer, true, RoleCode: Job, CompanyId: Company), default);
            await repo.SetOrganizationMembershipsAsync(person, [unit.Id], unit.Id, default);
        }
        await repo.SetOrganizationUnitManagersAsync(unit.Id, Lead, [Author], default);
        await ApiTestAuthorization.GrantRoleAsync(repo, Job, [.. ElectricalReleasePermissions.Codes, AuthorizationActions.BusinessNotifications]);
        await repo.SetProjectPhaseOwnersAsync(project.Id, new Dictionary<string, string> { ["ElectricalHardware"] = actor }, "admin", default);
        var sample = (await repo.GetBomAsync(seed.Id, BomKind.Electrical, default)).First();
        var items = Enumerable.Range(1, 2).Select(i => sample with
        {
            Id = Guid.NewGuid(), ProjectId = project.Id, Sequence = i, DrawingNumber = $"EL-{i:000}",
            SourceDocumentId = null, Source = "Manual", Quantity = 2
        }).ToArray();
        await repo.ReplaceBomAsync(project.Id, BomKind.Electrical, items, default);
        var fixture = new Fixture(repo, project, unit, items.Select(item => item.Id).ToArray());
        await fixture.Configure(ApprovalAssigneeSource.FixedUnitManager);
        await fixture.Permit(true);
        return fixture;
    }

    private static HttpClient Client(PdmApiFactory factory, string actor)
    {
        var client = factory.CreateClient();
        HistoricalProjectImportApiTests.Authenticate(client, actor, UserRole.Engineer);
        return client;
    }

    private static async Task<Guid> ReadId(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, text);
        using var json = JsonDocument.Parse(text);
        return json.RootElement.GetProperty("id").GetGuid();
    }

    [Theory]
    [InlineData(Lead)]
    [InlineData(Author)]
    public async Task Only_current_manager_can_sign_and_both_manual_actions_are_preserved(string submitter)
    {
        await using var factory = new PdmApiFactory();
        using var applicant = Client(factory, submitter);
        using var lead = Client(factory, Lead);
        using var other = Client(factory, Author);
        var f = await Prepare(factory, submitter);
        var watch = Stopwatch.StartNew();
        var id = await ReadId(await f.Draft(applicant));
        var draftMs = watch.Elapsed.TotalMilliseconds;
        var route = $"/api/release-packages/{id}/submit";
        Assert.Equal(id, await ReadId(await applicant.PostAsync(route, null)));
        var sentMs = watch.Elapsed.TotalMilliseconds;
        var package = (await f.Store.FindReleasePackageAsync(id, default))!;
        Assert.Equal(ReleasePackageState.Approval, package.State);
        Assert.Equal(2, package.ApprovalTasks.Count);
        var self = package.ApprovalTasks[0];
        var final = package.ApprovalTasks[1];
        Assert.Equal(submitter, self.DecisionBy);
        Assert.Equal(ApprovalDecision.Approved, self.Decision);
        Assert.NotNull(self.DecidedAt);
        Assert.Equal(Lead, Assert.Single(final.Participants!.Members));
        Assert.Null(final.Decision);
        Assert.NotEqual(self.Id, final.Id);
        Assert.Equal(f.Unit.Id, final.Participants.ElectricalApproval!.Assignment!.FixedUnitId);
        Assert.Equal(submitter, Assert.Single(final.Participants.CopyOnApproval!.Recipients));
        Assert.DoesNotContain(await f.Store.ListUserNotificationsAsync(submitter, 50, default),
            notice => notice.ReleasePackageId == id && notice.Category == "ApprovalNodeCopy");
        var url = $"/api/electrical-approval-tasks/{final.Id}";
        async Task<bool> Visible(HttpClient user) =>
            (await user.GetFromJsonAsync<JsonElement[]>(Inbox))!.Any(task => task.GetProperty("id").GetGuid() == final.Id);
        Assert.True(await Visible(lead));
        var inboxMs = watch.Elapsed.TotalMilliseconds;
        output.WriteLine($"{f.Items.Length} 项 {submitter} 建单 {draftMs:F2} 送审 {sentMs-draftMs:F2} 待办 {inboxMs-sentMs:F2} 总计 {inboxMs:F2} ms");
        Assert.False(await Visible(other));
        var pending = (await f.Store.ListUnreadReleaseNotificationsAsync(null, default)).Where(n => n.Category == "ReleaseApprovalPending").ToArray();
        Assert.Equal(Lead, Assert.Single(pending).Recipient);
        Assert.Empty(await ReleaseManagementNotifications.ReviewLegacyAsync(f.Store, pending, default));
        var approve = new { decision = "Approved", comment = "逐项核对通过" };
        Assert.Equal(HttpStatusCode.Forbidden, (await other.GetAsync(url)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await other.PostAsJsonAsync(url+"/decision", approve)).StatusCode);
        await f.Permit(false);
        Assert.False(await Visible(lead));
        Assert.Equal(HttpStatusCode.Forbidden, (await lead.GetAsync(url)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await lead.PostAsJsonAsync(url+"/decision", approve)).StatusCode);
        await f.Permit(true);
        await f.Store.SetOrganizationUnitManagersAsync(f.Unit.Id, Author, [Lead], default);
        Assert.False(await Visible(lead));
        Assert.Equal(HttpStatusCode.Forbidden, (await lead.PostAsJsonAsync(url+"/decision", approve)).StatusCode);
        await f.Store.SetOrganizationUnitManagersAsync(f.Unit.Id, Lead, [Author], default);
        Assert.True(await Visible(lead));
        Assert.Equal(HttpStatusCode.OK, (await lead.GetAsync(url)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await lead.PostAsJsonAsync(url+"/decision", approve)).StatusCode);
        await ReleaseReviewTestClient.ViewAsync(lead, final.Id);
        var result = await lead.PostAsJsonAsync(url+"/decision", approve);
        Assert.True(result.StatusCode == HttpStatusCode.NoContent, await result.Content.ReadAsStringAsync());
        var done = (await f.Store.FindReleasePackageAsync(id, default))!;
        Assert.Equal(submitter, done.ApprovalTasks[0].DecisionBy);
        var signed = done.ApprovalTasks[1];
        Assert.Equal(Lead, signed.DecisionBy);
        Assert.Equal(ApprovalDecision.Approved, signed.Decision);
        Assert.Equal(approve.comment, signed.Comment);
        Assert.True(signed.DecidedAt >= self.DecidedAt);
        Assert.False(signed.IsSubmitterSkipped);
        Assert.False(await Visible(lead));
        Assert.False((await lead.PostAsJsonAsync(url+"/decision", approve)).IsSuccessStatusCode);
        Assert.Equal(CopyMessage, Assert.Single(await f.Store.ListUserNotificationsAsync(submitter, 50, default),
            notice => notice.ReleasePackageId == id && notice.Category == "ApprovalNodeCopy").Content);
    }

    [Fact]
    public async Task Missing_manager_missing_grant_and_same_named_fixed_user_have_distinct_failures()
    {
        await using var factory = new PdmApiFactory();
        using var lead = Client(factory, Lead);
        var f = await Prepare(factory, Lead);
        async Task<string> Failure()
        {
            var response = await f.Draft(lead);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            return await response.Content.ReadAsStringAsync();
        }
        await f.Store.SetOrganizationUnitManagersAsync(f.Unit.Id, "", [], default);
        var missing = await Failure();
        output.WriteLine(missing);
        Assert.Contains("主负责人", missing);
        Assert.Contains(f.Unit.Code, missing);
        await f.Store.SetOrganizationUnitManagersAsync(f.Unit.Id, Lead, [], default);
        await f.Permit(false);
        Assert.Contains("终审权限", await Failure());
        await f.Permit(true);
        await f.Configure(ApprovalAssigneeSource.FixedUser, Lead);
        Assert.Contains("提交人以外", await Failure());
        Assert.Empty(await f.Store.ListReleasePackagesAsync(f.Project.Id, default));
    }

    [Fact]
    public async Task Manager_self_signing_requires_the_correct_department_company_and_BOM_scope()
    {
        await using var factory = new PdmApiFactory();
        var f = await Prepare(factory, Lead);
        var lead = (await f.Store.FindUserAsync(Lead, default))!;
        var settings = await f.Store.GetAuthorizationSettingsAsync(default);
        var directory = await f.Store.GetOrganizationDirectoryAsync(default);
        var step = (await f.Store.GetSystemSettingsAsync(default)).ApprovalWorkflows.Electrical.Steps[1];
        var task = new PendingApprovalTask(Guid.NewGuid(), Guid.NewGuid(), "隔离核对",
            step.Stage, ReleasePackageState.Approval, Lead, DateTimeOffset.UtcNow)
        {
            Scope = ReleaseScope.ElectricalLongLead, ElectricalApproval = true,
            Participants = new([Lead], false, []) { ElectricalApproval = new(Lead, [], false) { Assignment = step } }
        };
        foreach (var scope in new[] { ReleaseScope.ElectricalLongLead, ReleaseScope.ElectricalFormal, ReleaseScope.ElectricalSupplement })
            Assert.True(ElectricalApprovalPolicy.CanDecide(task with { Scope = scope }, lead, settings, Company, directory));
        Assert.False(ElectricalApprovalPolicy.CanDecide(task with { Scope = ReleaseScope.ElectricalDrawing }, lead, settings, Company, directory));
        Assert.False(ElectricalApprovalPolicy.CanDecide(task, lead with { IsActive = false }, settings, Company, directory));
        Assert.False(ElectricalApprovalPolicy.CanDecide(task, lead, settings, Guid.NewGuid(), directory));
        Assert.False(ElectricalApprovalPolicy.CanDecide(task, lead, settings, Company));
        Assert.False(ElectricalApprovalPolicy.CanDecide(task, lead, settings, Company, directory with
        {
            Units = [f.Unit with { Code = "OTHER" }]
        }));
        Assert.False(ElectricalApprovalPolicy.CanDecide(task, lead, settings, Company, directory with
        {
            Units = [f.Unit with { IsActive = false }]
        }));
    }

    [Fact]
    public async Task Rejection_then_resubmission_keeps_the_original_nodes_and_rechecks_the_actual_submitter()
    {
        await using var factory = new PdmApiFactory();
        using var lead = Client(factory, Lead);
        using var other = Client(factory, Author);
        var f = await Prepare(factory, Lead);
        var id = await ReadId(await f.Draft(lead));
        var submit = $"/api/release-packages/{id}/submit";
        await ReadId(await lead.PostAsync(submit, null));
        var first = (await f.Store.FindReleasePackageAsync(id, default))!;
        var final = first.ApprovalTasks[1];
        var url = $"/api/electrical-approval-tasks/{final.Id}/decision";
        var reject = new { decision = "Rejected", comment = "调整物料" };
        Assert.Equal(HttpStatusCode.NoContent, (await lead.PostAsJsonAsync(url, reject)).StatusCode);
        var rejected = (await f.Store.FindReleasePackageAsync(id, default))!;
        Assert.Equal(ReleasePackageState.Rejected, rejected.State);
        Assert.Equal(Lead, rejected.ApprovalTasks[1].DecisionBy);
        Assert.Equal(reject.comment, rejected.ApprovalTasks[1].Comment);
        Assert.DoesNotContain(await f.Store.ListUserNotificationsAsync(Lead, 50, default),
            notice => notice.ReleasePackageId == id && notice.Category == "ApprovalNodeCopy");
        await f.Configure(ApprovalAssigneeSource.FixedUser, Author);
        await f.Store.SetProjectPhaseOwnersAsync(f.Project.Id, new Dictionary<string,string> { ["ElectricalHardware"] = Author }, "admin", default);
        await ReadId(await other.PostAsync(submit, null));
        var retry = (await f.Store.FindReleasePackageAsync(id, default))!;
        Assert.Equal(first.WorkflowVersion, retry.WorkflowVersion);
        Assert.Equal(first.ApprovalTasks.Select(t => t.Id), retry.ApprovalTasks.Select(t => t.Id));
        Assert.Equal(Author, retry.ApprovalTasks[0].DecisionBy);
        Assert.Equal(Lead, retry.ApprovalTasks[1].Assignee);
        Assert.Equal(Lead, Assert.Single(retry.ApprovalTasks[1].Participants!.CopyOnApproval!.Recipients));
        Assert.Null(retry.ApprovalTasks[1].Decision);
        Assert.Equal(HttpStatusCode.Forbidden, (await other.PostAsJsonAsync(url, reject)).StatusCode);
    }
}
