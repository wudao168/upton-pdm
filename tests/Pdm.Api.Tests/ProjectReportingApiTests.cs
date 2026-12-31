using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Upton.Pdm.Domain;
using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.IdentityModel.Tokens;
using Upton.Pdm.Application;
using Upton.Pdm.Infrastructure;
namespace Upton.Pdm.Api.Tests;

// Keep the report's own concurrent requests and deadlines, but don't race other
// test hosts for the thread pool while waiting for the snapshot barriers.
[CollectionDefinition(nameof(ProjectReportingApiTests), DisableParallelization = true)]
public sealed class ReportTimingCollection { }

[Collection(nameof(ProjectReportingApiTests))]
public sealed partial class ProjectReportingApiTests
{
 [Fact] public async Task ReportRequiresAuthenticationAndProvidesScopedContract()
 {
  await using var factory=new PdmApiFactory();using var client=factory.CreateClient();
  Assert.Equal(HttpStatusCode.Unauthorized,(await client.GetAsync("/api/project-report")).StatusCode);
  await Initialize(factory,"admin",UserRole.Administrator);
  client.DefaultRequestHeaders.Authorization=new("Bearer",Token("admin","Administrator"));
  var response=await client.GetAsync("/api/project-report");Assert.True(response.IsSuccessStatusCode,await response.Content.ReadAsStringAsync());
  var view=(await response.Content.ReadFromJsonAsync<ProjectReportingView>())!;Assert.True(view.CanViewCompany);
  Assert.All(view.Details,d=>Assert.Contains(view.Workbench.Projects,p=>p.Project.Id==d.ProjectId));
 }
 [Fact] public async Task ScopeQueryCannotPromoteEngineerToCompanyAccess()
 {
  await using var factory=new PdmApiFactory();using var client=factory.CreateClient();
  await Initialize(factory,"engineer",UserRole.Engineer);
  client.DefaultRequestHeaders.Authorization=new("Bearer",Token("engineer","Engineer"));
  var repository=factory.Services.GetRequiredService<IPdmRepository>();
  Assert.Equal(HttpStatusCode.Forbidden,(await client.GetAsync("/api/project-report?scope=company&view=division")).StatusCode);
  await ApiTestAuthorization.GrantRoleAsync(repository,"Engineer",AuthorizationActions.ProjectReporting);
  var response=await client.GetAsync("/api/project-report?scope=company&view=division");Assert.True(response.IsSuccessStatusCode,await response.Content.ReadAsStringAsync());
  var view=(await response.Content.ReadFromJsonAsync<ProjectReportingView>())!;Assert.False(view.CanViewCompany);Assert.DoesNotContain("company",view.Workbench.Scopes!);
  Assert.Empty(view.Workbench.Projects);Assert.Empty(view.Details);Assert.Empty(view.Workbench.Risks);

  var settings=await repository.GetAuthorizationSettingsAsync(default);
  await repository.SaveAuthorizationSettingsAsync(settings with
  {
   Templates=settings.Templates.Select(template=>template.RoleCode=="Engineer"
    ? template with { Grants=template.Grants.Where(grant=>grant.Permission!=AuthorizationActions.ProjectReporting).ToArray() }
    : template).ToArray()
  },settings.Revision,default);
  Assert.Equal(HttpStatusCode.Forbidden,(await client.GetAsync("/api/project-report")).StatusCode);
 }
 [Fact]
 public async Task CachedReportIsReauthorizedWhenCompanyReportingGrantIsRevoked()
 {
    await using var factory = new PdmApiFactory();
    using var client = factory.CreateClient();
    await Initialize(factory, "admin", UserRole.Administrator);
    client.DefaultRequestHeaders.Authorization = new("Bearer", Token("admin", "Administrator"));

    var initial = await ReadReport(client);
    Assert.True(initial.CanViewCompany);
    Assert.NotEmpty(initial.Workbench.Projects);
    Assert.NotNull(initial.GeneratedAt);
    Assert.Equal(initial.GeneratedAt, (await ReadReport(client)).GeneratedAt);

    var repository = factory.Services.GetRequiredService<IPdmRepository>();
    var settings = await repository.GetAuthorizationSettingsAsync(default);
    var grantsWithoutCompanyReport = settings.Templates.Select(template => template with
    {
        Grants = template.Grants.Where(grant => grant.Permission != AuthorizationActions.CompanyReporting).ToArray()
    }).ToArray();
    await repository.SaveAuthorizationSettingsAsync(settings with { Templates = grantsWithoutCompanyReport }, settings.Revision, default);

    var restricted = await ReadReport(client);
    Assert.False(restricted.CanViewCompany);
    Assert.DoesNotContain("company", restricted.Workbench.Scopes!);
    Assert.Empty(restricted.Workbench.Projects);
    Assert.Empty(restricted.Details);
    Assert.Empty(restricted.Workbench.Risks);
 }

 [Fact]
 public async Task CachedBudgetAmountsAreRemovedWhenFinancePermissionIsRevoked()
 {
    await using var factory = new PdmApiFactory();
    using var client = factory.CreateClient();
    await Initialize(factory, "admin", UserRole.Administrator);
    client.DefaultRequestHeaders.Authorization = new("Bearer", Token("admin", "Administrator"));

    var repository = factory.Services.GetRequiredService<IPdmRepository>();
    var project = (await repository.ListProjectsAsync(default)).First();
    var budget = factory.Services.GetRequiredService<IProjectBudgetRepository>();
    await ApiTestAuthorization.GrantRoleAsync(repository, "Administrator", PermissionCodes.ProjectBudgetView, AuthorizationActions.FinancialBudgetRead);
    await budget.SaveAsync(new(project.Id, [new ProjectBudgetLine("Standard", BudgetAmount: 12345m)]), 0, default);

    var initial = await ReadReport(client);
    Assert.Equal(12345m, Assert.Single(initial.Details, detail => detail.ProjectId == project.Id).Finance?.Budget);

    var settings = await repository.GetAuthorizationSettingsAsync(default);
    var grantsWithoutBudget = settings.Templates.Select(template => template with
    {
        Grants = template.Grants.Where(grant => grant.Permission != AuthorizationActions.FinancialBudgetRead).ToArray()
    }).ToArray();
    await repository.SaveAuthorizationSettingsAsync(settings with { Templates = grantsWithoutBudget }, settings.Revision, default);

    var restricted = await ReadReport(client);
    Assert.True(restricted.CanViewCompany);
    Assert.Contains(restricted.Workbench.Projects, row => row.Project.Id == project.Id);
    var finance = Assert.Single(restricted.Details, detail => detail.ProjectId == project.Id).Finance;
    Assert.Null(finance?.Budget);
    Assert.All(finance?.Expenses ?? [], expense => Assert.Null(expense.Budget));
 }

 [Fact]
 public async Task ParallelReadsShareOneBuildAndFailedManualRefreshKeepsTheCompleteReport()
 {
    await using var factory = new ReportPlanningFactory();
    using var client = factory.CreateClient();
    await Initialize(factory, "admin", UserRole.Administrator);
    client.DefaultRequestHeaders.Authorization = new("Bearer", Token("admin", "Administrator"));

    var pause = factory.Planning.PauseNextRead();
    using var disconnected = new CancellationTokenSource();
    var canceledRequest = client.GetAsync("/api/project-report", disconnected.Token);
    Task<ProjectReportingView>[] requests;
    try
    {
        await pause.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        requests = Enumerable.Range(0, 8).Select(_ => ReadReport(client)).ToArray();
        disconnected.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => canceledRequest);
    }
    finally { pause.Resume.TrySetResult(); }
    var responses = await Task.WhenAll(requests);
    var initial = responses[0];
    Assert.NotEmpty(initial.Workbench.Projects);
    Assert.NotNull(initial.GeneratedAt);
    Assert.All(responses, view => Assert.Equal(initial.GeneratedAt, view.GeneratedAt));
    Assert.Equal(1, factory.Planning.ReadCount);

    factory.Clock.Advance(TimeSpan.FromMinutes(1));
    var failure = factory.Planning.PauseNextRead();
    failure.ShouldFail = true;
    try
    {
        var refresh = await ReadReport(client, "?refresh=true");
        await failure.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(refresh.SnapshotRefreshing);
        Assert.Equal(initial.GeneratedAt, refresh.GeneratedAt);
    }
    finally { failure.Resume.TrySetResult(); }

    var afterFailure = await WaitForReport(client, view => view.SnapshotRefreshFailed && !view.SnapshotRefreshing);
    Assert.Equal(initial.GeneratedAt, afterFailure.GeneratedAt);
    Assert.Equal(initial.Workbench.Projects.Select(item => item.Project.Id), afterFailure.Workbench.Projects.Select(item => item.Project.Id));
    Assert.Equal(initial.Details.Select(item => item.ProjectId), afterFailure.Details.Select(item => item.ProjectId));
    Assert.Equal(2, factory.Planning.ReadCount);

    factory.Clock.Advance(TimeSpan.FromMinutes(1));
    await ReadReport(client, "?refresh=true");
    var recovered = await WaitForReport(client, view => view.GeneratedAt > initial.GeneratedAt && !view.SnapshotRefreshing);
    Assert.False(recovered.SnapshotRefreshFailed);
    Assert.Equal(3, factory.Planning.ReadCount);
 }

 [Fact]
 public async Task ActiveReportRefreshesOnTheBackgroundScheduleWithoutARequest()
 {
    await using var factory = new ReportPlanningFactory();
    factory.Clock.AccelerateSnapshotTimer = true;
    using var client = factory.CreateClient();
    await Initialize(factory, "admin", UserRole.Administrator);
    client.DefaultRequestHeaders.Authorization = new("Bearer", Token("admin", "Administrator"));

    var initial = await ReadReport(client);
    Assert.NotNull(initial.GeneratedAt);
    var refresh = factory.Planning.PauseNextRead();
    factory.Clock.Advance(TimeSpan.FromMinutes(16));
    try { await refresh.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10)); }
    finally { refresh.Resume.TrySetResult(); }

    var completed = await WaitForReport(client, report => report.GeneratedAt > initial.GeneratedAt && !report.SnapshotRefreshing);
    Assert.False(completed.SnapshotRefreshFailed);
    Assert.Equal(2, factory.Planning.ReadCount);
 }

 [Fact]
 public async Task TwoAccountsWithEquivalentScopeShareOneBuildAndReadHistoricalRisks()
 {
    await using var factory = new ReportPlanningFactory();
    using var ownerClient = factory.CreateClient();
    using var readerClient = factory.CreateClient();
    const string owner = "report-risk-owner";
    const string reader = "report-risk-reader";
    await Initialize(factory, owner, UserRole.Administrator);
    await Initialize(factory, reader, UserRole.Administrator);
    ownerClient.DefaultRequestHeaders.Authorization = new("Bearer", Token(owner, "Administrator"));
    readerClient.DefaultRequestHeaders.Authorization = new("Bearer", Token(reader, "Administrator"));

    var repository = factory.Services.GetRequiredService<IPdmRepository>();
    var project = (await repository.ListProjectsAsync(default)).First();
    var risk = new ProjectWorkbenchRisk(Guid.NewGuid(), project.Id, "项目报表验收风险", "交付", owner,
        new DateOnly(2026, 12, 20), "warning", owner, factory.Clock.GetUtcNow());
    await factory.Services.GetRequiredService<IProjectWorkbenchRiskRepository>().SaveAsync(risk, default);

    var paused = factory.Planning.PauseNextRead();
    var ownerReport = ReadReport(ownerClient);
    var readerReport = ReadReport(readerClient);
    try
    {
        // 先暴露请求本身的错误，避免把错误状态或空项目范围误报成等待计划读取超时。
        var first = await Task.WhenAny(paused.Entered.Task, ownerReport, readerReport)
            .WaitAsync(TimeSpan.FromSeconds(30));
        await first;
        Assert.True(paused.Entered.Task.IsCompletedSuccessfully, "请求在读取计划前已结束，请检查测试账号的项目范围。");
    }
    finally { paused.Resume.TrySetResult(); }
    var reports = await Task.WhenAll(ownerReport, readerReport);
    Assert.Equal(1, factory.Planning.ReadCount);
    Assert.NotNull(reports[0].GeneratedAt);
    Assert.Equal(reports[0].GeneratedAt, reports[1].GeneratedAt);
    Assert.False(Assert.Single(reports[0].Workbench.Risks, item => item.Id == risk.Id).CanClose);
    Assert.False(Assert.Single(reports[1].Workbench.Risks, item => item.Id == risk.Id).CanClose);
 }

 [Fact]
 public async Task CompanySwitchUsesOnlyTheSelectedCompanySnapshot()
 {
    await using var factory = new ReportPlanningFactory();
    using var firstCompany = factory.CreateClient();
    using var secondCompany = factory.CreateClient();
    await Initialize(factory, "admin", UserRole.Administrator);
    firstCompany.DefaultRequestHeaders.Authorization = new("Bearer", Token("admin", "Administrator"));
    secondCompany.DefaultRequestHeaders.Authorization = new("Bearer", Token("admin", "Administrator"));

    var repository = factory.Services.GetRequiredService<IPdmRepository>();
    var initial = (await repository.ListProjectsAsync(default)).First();
    var foreign = (await repository.ListActiveProjectOrganizationsAsync(default)).First(company => company.Id != initial.OrganizationId);
    var customer = (await repository.ListCustomersAsync(true, default)).First();
    var otherProject = await repository.CreateNumberedProjectAsync(new(foreign.Id, "P", 0, customer.Id, "另一公司报表试验项目",
        null, null, 1, "admin", factory.VaultRoot, factory.VaultRoot), default);
    secondCompany.DefaultRequestHeaders.Add("X-Company-Id", foreign.Id.ToString());

    var first = await ReadReport(firstCompany);
    var second = await ReadReport(secondCompany);
    var firstAgain = await ReadReport(firstCompany);
    Assert.Contains(first.Workbench.Projects, row => row.Project.Id == initial.Id);
    Assert.DoesNotContain(first.Workbench.Projects, row => row.Project.Id == otherProject.Id);
    Assert.Contains(second.Workbench.Projects, row => row.Project.Id == otherProject.Id);
    Assert.DoesNotContain(second.Workbench.Projects, row => row.Project.Id == initial.Id);
    Assert.Equal(first.GeneratedAt, firstAgain.GeneratedAt);
    Assert.Equal(2, factory.Planning.ReadCount);
 }

 private static async Task<ProjectReportingView> ReadReport(HttpClient client, string query = "")
 {
    using var response = await client.GetAsync("/api/project-report" + query);
    Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
    return (await response.Content.ReadFromJsonAsync<ProjectReportingView>())!;
 }

 private static async Task<ProjectReportingView> WaitForReport(HttpClient client, Func<ProjectReportingView, bool> condition)
 {
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
    while (true)
    {
        var view = await ReadReport(client);
        if (condition(view)) return view;
        await Task.Delay(25, timeout.Token);
    }
 }

 private sealed class ReportPlanningFactory : PdmApiFactory
 {
    public ReportPlanningProbe Planning { get; } = new();
    public AdjustableClock Clock { get; } = new();
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IProjectPlanningRepository>();
            services.AddSingleton<IProjectPlanningRepository>(Planning);
            services.RemoveAll<TimeProvider>();
            services.AddSingleton<TimeProvider>(Clock);
        });
    }
 }

 private sealed class AdjustableClock : TimeProvider
 {
    private long clockOffsetTicks;
    public bool AccelerateSnapshotTimer { get; set; }
    public void Advance(TimeSpan duration) => Interlocked.Add(ref clockOffsetTicks, duration.Ticks);
    public override DateTimeOffset GetUtcNow() => DateTimeOffset.UtcNow.AddTicks(Interlocked.Read(ref clockOffsetTicks));
    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        if (AccelerateSnapshotTimer && dueTime == TimeSpan.FromSeconds(15) && period == dueTime)
            return base.CreateTimer(callback, state, TimeSpan.FromMilliseconds(20), TimeSpan.FromMilliseconds(20));
        return base.CreateTimer(callback, state, dueTime, period);
    }
 }

 private sealed class ReportPlanningProbe : IProjectPlanningRepository
 {
    private readonly InMemoryProjectPlanningRepository inner = new();
    private int readCount;
    private PausedRead? next;
    public Task<IReadOnlyList<ProjectPlan>> ListAuxiliaryPlansAsync(IReadOnlyCollection<Guid>? ids, CancellationToken ct) => inner.ListAuxiliaryPlansAsync(ids, ct);
    public Task<ProjectPlan?> FindAuxiliaryPlanAsync(Guid projectId, Guid planId, CancellationToken ct) => inner.FindAuxiliaryPlanAsync(projectId, planId, ct);
    public int ReadCount => Volatile.Read(ref readCount);

    public sealed class PausedRead
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool ShouldFail { get; set; }
    }

    public PausedRead PauseNextRead()
    {
        var pause = new PausedRead();
        Assert.Null(Interlocked.Exchange(ref next, pause));
        return pause;
    }

    public async Task<IReadOnlyList<ProjectPlan>> ListPlansAsync(IReadOnlyCollection<Guid>? projectIds, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref readCount);
        if (Interlocked.Exchange(ref next, null) is { } pause)
        {
            pause.Entered.TrySetResult();
            await pause.Resume.Task.WaitAsync(cancellationToken);
            if (pause.ShouldFail) throw new IOException("模拟项目计划读取中断");
        }
        return await inner.ListPlansAsync(projectIds, cancellationToken);
    }

    public Task<IReadOnlyList<ProjectPlanTemplate>> ListTemplatesAsync(bool includeInactive, CancellationToken ct) => inner.ListTemplatesAsync(includeInactive, ct);
    public Task<ProjectPlanTemplate?> FindTemplateAsync(Guid id, CancellationToken ct) => inner.FindTemplateAsync(id, ct);
    public Task<ProjectPlanTemplate> SaveTemplateAsync(ProjectPlanTemplate template, long? expected, CancellationToken ct) => inner.SaveTemplateAsync(template, expected, ct);
    public Task<ProjectPlan?> FindPlanAsync(Guid projectId, CancellationToken ct, bool includeDeleted = false) => inner.FindPlanAsync(projectId, ct, includeDeleted);
    public Task<IReadOnlyDictionary<Guid, string>> ListStoppedStagesAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct) => inner.ListStoppedStagesAsync(ids, ct);
    public Task<ProjectWorkControl?> FindWorkControlAsync(Guid projectId, CancellationToken ct) => inner.FindWorkControlAsync(projectId, ct);
    public Task<ProjectWorkControl> SaveWorkControlAsync(ProjectWorkControl control, CancellationToken ct) => inner.SaveWorkControlAsync(control, ct);
    public Task<IReadOnlyList<ProjectWorkControl>> ListPendingWorkControlsAsync(CancellationToken ct) => inner.ListPendingWorkControlsAsync(ct);
    public Task CompleteWorkControlEffectsAsync(Guid projectId, long rowVersion, CancellationToken ct) => inner.CompleteWorkControlEffectsAsync(projectId, rowVersion, ct);
    public Task<ProjectPlan> SavePlanAsync(ProjectPlan plan, long? expected, ProjectPlanVersion? version, CancellationToken ct) => inner.SavePlanAsync(plan, expected, version, ct);
    public Task<IReadOnlyList<ProjectPlan>> SavePlansAsync(IReadOnlyList<ProjectPlanWrite> writes, CancellationToken ct,
        ProjectPlanReadGuard? readGuard = null) => inner.SavePlansAsync(writes, ct, readGuard);
    public Task DeletePlansAsync(IReadOnlyDictionary<Guid, long> expected, CancellationToken ct) => inner.DeletePlansAsync(expected, ct);
    public Task<IReadOnlyList<ProjectPlanVersion>> ListVersionsAsync(Guid planId, CancellationToken ct) => inner.ListVersionsAsync(planId, ct);
 }

 private static async Task Initialize(PdmApiFactory factory,string actor,UserRole role)
 {
  var repository=factory.Services.GetRequiredService<IPdmRepository>();
  var project=(await repository.ListProjectsAsync(default)).First();
  await ApiTestAuthorization.EnsureUserAsync(repository,new(Guid.NewGuid(),actor,actor,"unused",role,true),default);
  if(project.OrganizationId is Guid company)await repository.SetUserCompanyScopeAsync(actor,company,true,[company],"admin",default);
 }

 [Fact]
 public async Task DivisionScopedReportAppearsInMyPermissionsAndReadsOnlyAssignedDivision()
 {
  await using var factory = new PdmApiFactory();
  using var client = factory.CreateClient();
  var repository = factory.Services.GetRequiredService<IPdmRepository>();
  const string actor = "report-division-fixture";
  var company = (await repository.FindUserAsync("admin", default))!.CompanyId!.Value;
  await ApiTestAuthorization.EnsureUserAsync(repository,
   new(Guid.NewGuid(), actor, "事业部报表测试", "unused", UserRole.Approver, true, RoleCode: "BusinessUnitManager", CompanyId: company), default);
  var own = await repository.SaveOrganizationUnitAsync(new(null, company, null, "RPT-OWN", "报表所属事业部", OrganizationUnitKind.BusinessDivision, true, 1), default);
  var sibling = await repository.SaveOrganizationUnitAsync(new(null, company, null, "RPT-OTHER", "报表其他事业部", OrganizationUnitKind.BusinessDivision, true, 2), default);
  await repository.SetOrganizationUnitManagersAsync(own.Id, actor, [], default);
  await repository.SetOrganizationMembershipsAsync(actor, [sibling.Id], sibling.Id, default);
  var customer = Guid.Parse("c0046500-0000-0000-0000-000000000001");
  var visible = await repository.CreateNumberedProjectAsync(new(company, "P", 2, customer, "报表可见项目", null,
   new(2026, 12, 11), 1, "admin", @"D:\test-vault", @"D:\test-release"), default);
  var hidden = await repository.CreateNumberedProjectAsync(new(company, "P", 2, customer, "报表不可见项目", null,
   new(2026, 12, 11), 1, "admin", @"D:\test-vault", @"D:\test-release"), default);
  await repository.SetProjectExecutionUnitAsync(visible.Id, own.Id, "admin", default);
  await repository.SetProjectExecutionUnitAsync(hidden.Id, sibling.Id, "admin", default);
  var visibleChild = await repository.CreateSubprojectAsync(new(visible.Id, "范围内子项目", null, 1), default);
  var hiddenChild = await repository.CreateSubprojectAsync(new(hidden.Id, "另一个事业部子项目", null, 1), default);

  var settings = await repository.GetAuthorizationSettingsAsync(default);
  settings = await repository.SaveAuthorizationSettingsAsync(settings with
  {
   Templates = settings.Templates.Select(template => template.RoleCode == "BusinessUnitManager"
    ? template with { Grants = [.. template.Grants.Where(grant => grant.Permission is not (PermissionCodes.ProjectView or PermissionCodes.ProjectContentView)),
       new(PermissionCodes.ProjectView, ["division-manager", "division-member"]),
       new(PermissionCodes.ProjectContentView, ["division-manager", "division-member"])] }
    : template).ToArray()
  }, settings.Revision, default);
  client.DefaultRequestHeaders.Authorization = new("Bearer", Token(actor, "Approver"));
  var mine = await client.GetFromJsonAsync<JsonElement>("/api/authorization-center/mine");
  Assert.Contains(mine.GetProperty("permissions").EnumerateArray(), code => code.GetString() == AuthorizationActions.ProjectReporting);
  var response = await client.GetAsync("/api/project-report?scope=company&view=division");
  Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
  var report = (await response.Content.ReadFromJsonAsync<ProjectReportingView>())!;
  Assert.False(report.CanViewCompany);
  Assert.Equal("部门授权项目", report.ScopeLabel);
  Assert.Equal(new[] { visible.Id, visibleChild.Id }.Order(), report.Workbench.Projects.Select(row => row.Project.Id).Order());
  Assert.Equal(visible.Id, Assert.Single(report.Details).ProjectId);
  Assert.Equal(report.GeneratedAt, (await ReadReport(client)).GeneratedAt);
  var boards = await client.GetFromJsonAsync<ProjectReportBoards.View>(Boards + "?scope=company");
  Assert.NotNull(boards);
  Assert.False(boards.CanViewCompany);
  Assert.Equal(report.GeneratedAt, boards.GeneratedAt);
  Assert.Equal(1, boards.Project.Stages.Sum());

  await repository.SetOrganizationUnitManagersAsync(own.Id, "admin", [actor], default);
  Assert.Equal(visible.Id, Assert.Single((await ReadReport(client)).Details).ProjectId);

  await repository.SetOrganizationUnitManagersAsync(own.Id, "admin", [], default);
  var moved = await ReadReport(client, "?refresh=true&scope=company");
  Assert.False(moved.CanViewCompany);
  Assert.Equal(new[] { hidden.Id, hiddenChild.Id }.Order(), moved.Workbench.Projects.Select(row => row.Project.Id).Order());
  Assert.Equal(hidden.Id, Assert.Single(moved.Details).ProjectId);

  await repository.SaveAuthorizationSettingsAsync(settings with
  {
   Templates = settings.Templates.Select(template => template.RoleCode == "BusinessUnitManager"
    ? template with { Grants = template.Grants.Where(grant => grant.Permission != PermissionCodes.ProjectView).ToArray() }
    : template).ToArray()
  }, settings.Revision, default);
  Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/project-report")).StatusCode);
  Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(Boards)).StatusCode);
 }

 private static string Token(string actor,string role)=>new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken("upton-pdm","upton-pdm-clients",[new Claim(ClaimTypes.Name,actor),new Claim(ClaimTypes.Role,role)],expires:DateTime.UtcNow.AddMinutes(10),signingCredentials:new(new SymmetricSecurityKey(Encoding.UTF8.GetBytes("development-only-pdm-signing-key-2026")),SecurityAlgorithms.HmacSha256)));
}
