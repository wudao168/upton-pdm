using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Upton.Pdm.Api;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;
using static Upton.Pdm.Application.UnreleasedMaterials;

namespace Upton.Pdm.Api.Tests;

public sealed class UnreleasedMaterialsTests
{
    private static readonly Guid Id = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Project Project = new(Id, "P1", "物料测试", "工程师", "", "", true);
    private static readonly DateOnly Today = new(2026, 12, 29);
    private static BomItem Item(BomKind kind) => new(Guid.NewGuid(), Id, kind, 1, "M-1", "传感器", 2, "001", null, null, "A", true);
    private static ReleasePackage Package(BomItem row, ReleaseScope scope, ReleasePackageState state) =>
        new ReleasePackage(Guid.NewGuid(), Id, "RP1", state, null, "", "", [], DateTimeOffset.UtcNow,
            state == ReleasePackageState.Published ? DateTimeOffset.UtcNow : null, null)
        {
            Scope = scope, SelectedBomItemIds = [row.Id],
            StandardBomSnapshot = row.Kind == BomKind.Standard ? [row] : [],
            NonStandardBomSnapshot = row.Kind == BomKind.NonStandard ? [row] : [],
            ElectricalBomSnapshot = row.Kind == BomKind.Electrical ? [row] : []
        };
    private sealed class Calendar : IWorkHoursCalendar
    {
        public bool IsWorkingDay(DateOnly date) => date.DayOfWeek != DayOfWeek.Sunday && date != new DateOnly(2027,1,1);
    }

    [Theory]
    [InlineData(BomKind.Standard, ReleaseScope.StandardFormal, ReleaseScope.StandardLongLead)]
    [InlineData(BomKind.NonStandard, ReleaseScope.NonStandardWithDrawing, ReleaseScope.NonStandardLongLead)]
    [InlineData(BomKind.Electrical, ReleaseScope.ElectricalFormal, ReleaseScope.ElectricalLongLead)]
    public void RespectsBatchesApprovalsAndChanges(BomKind kind, ReleaseScope formal, ReleaseScope early)
    {
        var row = Item(kind);
        MaterialChange[] Rows(BomItem r, params ReleasePackage[] history) => Compare(Project, kind, [r], [], history, Today, false).ToArray();
        var published = Package(row, formal, ReleasePackageState.Published);
        var advance = Package(row with { Quantity = 1 }, early, ReleasePackageState.Published);
        Assert.Single(Rows(row));
        Assert.Empty(Rows(row, published));
        Assert.Empty(Rows(row, advance, published));
        Assert.Equal(1, Assert.Single(Rows(row, advance)).Remaining);
        Assert.Empty(Rows(row, advance, advance with { Id = Guid.NewGuid() }));
        Assert.Empty(Rows(row with { Remark = "变更" }, published));
        Assert.Empty(Rows(row with { Quantity = 1 }, published, Package(row, formal, ReleasePackageState.PublishFailed)));
        Assert.Empty(Rows(row with { Quantity = 1 }, published, Package(row, formal, ReleasePackageState.Rejected)));
        Assert.Empty(Rows(row with { IsWearPart = true }, published));
        Assert.Empty(Rows(row with { IsPendingRemoval = true }));
        Assert.Empty(Rows(row with { IsReleaseExcluded = true }));
        Assert.Empty(Rows(row with { ReleaseConfirmation = new("t","a",DateTimeOffset.UtcNow,"") }));
        Assert.Equal("草稿未提交", Assert.Single(Rows(row, Package(row, formal, ReleasePackageState.Draft))).Reason);
        foreach (var state in BomReleaseLock.ActiveStates)
            Assert.True(Assert.Single(Rows(row, Package(row, formal, state))).Locked);
        foreach (var state in new[]{ReleasePackageState.Rejected,ReleasePackageState.PublishFailed})
            Assert.True(Assert.Single(Rows(row, Package(row, formal, state))).Urgent);
        var partial = Assert.Single(Compare(Project with { Quantity = 3 }, kind, [row], [], [published], Today, false));
        Assert.Equal(4,partial.Remaining);
    }

    [Fact]
    public void ApprovalReservesOnlyItsIncrementAndRetainsTheClockUntilPublished()
    {
        var item = Item(BomKind.NonStandard) with { Quantity = 6 };
        var released = Package(item with { Quantity = 2 }, ReleaseScope.NonStandardLongLead, ReleasePackageState.Published);
        var review = Package(item with { Quantity = 4 }, ReleaseScope.NonStandardSupplement, ReleasePackageState.Approval);
        var partial = Assert.Single(Compare(Project, item.Kind, [item], [], [released, review], Today, true));
        Assert.True(partial.Locked);
        Assert.Equal((6m, 2m, 2m, 2m), (partial.TargetQuantity, partial.PublishedQuantity, partial.InReviewQuantity, partial.Remaining));
        var delay = new MaterialDelay("等待选型", Today.AddDays(4), "qa", DateTimeOffset.Now);
        var old = new MaterialWatch(Today, false, "old", [partial with { Delay = delay }]);
        var full = review with { NonStandardBomSnapshot = [item] };
        var reserved = Advance(old, Today.AddDays(1), false, "approval",
            Compare(Project, item.Kind, [item], [], [released, full], Today.AddDays(1), false), new Calendar());
        var locked = Assert.Single(reserved.Rows);
        Assert.True(locked.Locked);
        Assert.Equal(0, locked.Remaining);
        Assert.Equal(4, locked.InReviewQuantity);
        Assert.Equal(0, Level(locked, 30, Today, new(), false, true, true, true));
        foreach (var state in new[] { ReleasePackageState.Rejected, ReleasePackageState.PublishFailed, ReleasePackageState.Draft })
        {
            var resumed = Advance(reserved, Today.AddDays(2), false, "resumed",
                Compare(Project, item.Kind, [item], [], [released, full with { State = state }], Today.AddDays(2), false), new Calendar());
            var row = Assert.Single(resumed.Rows);
            Assert.Equal((Today, true, false, 0m, 4m), (row.Since, row.Historical, row.Locked, row.InReviewQuantity, row.Remaining));
            Assert.Equal(state == ReleasePackageState.Draft ? delay : null, row.Delay);
        }
        var done = full with { State = ReleasePackageState.Published, PublishedAt = DateTimeOffset.UtcNow };
        Assert.Empty(Compare(Project, item.Kind, [item], [], [released, done], Today, false));
    }

    [Fact]
    public void ConfiguredDemandUsesFrozenConsumptionAndCoversOnlyRemainingSets()
    {
        var row = Item(BomKind.Standard);
        var extra = row with { Id = Guid.NewGuid(), DrawingNumber = "M-2", Sequence = 2 };
        var id = Guid.NewGuid();
        var history = Package(row, ReleaseScope.StandardFormal, ReleasePackageState.Published) with
        {
            SetSelection = new ReleaseSetSelection(5, 0, 1, null)
            {
                Configuration = new BomSetReleaseSnapshot(id, "甲", 1, "BOM", "预览", [],
                    BomSetReleaseCalculator.Calculate(Id, BomKind.Standard, [row], 1, [])),
                DemandQuantities = new Dictionary<Guid, decimal> { [row.Id] = 2 }
            }
        };
        var settings = new BomSetConfigurations(2, 5, [
            new(id, "甲", 3, [new(row.Id, 3)]),
            new(Guid.NewGuid(), "乙", 2, [new(row.Id, 4), new(extra.Id, 1)])], "BOM");
        MaterialChange[] Review(BomSetConfigurations sheet) => Compare(Project with { Quantity = sheet.DemandSets },
            BomKind.Standard, [row,extra], [], [history], Today, false, sheet).ToArray();
        var pending = Review(settings);
        Assert.Equal(14, Assert.Single(pending, r => r.Code == "M-1").Remaining);
        Assert.Equal(2, Assert.Single(pending, r => r.Code == "M-2").Remaining);
        Assert.All(Review(settings with { BomChanged = true }), r => { Assert.Equal("单套配置待更新", r.Reason); Assert.True(r.Remaining > 0); });
        var closed = Review(settings with { DemandSets = 1, Configurations = [new(id,"甲",1,[new(row.Id, 2)])] });
        Assert.Empty(closed);
    }

    [Theory]
    [InlineData(BomKind.Standard, ReleaseScope.StandardLongLead)]
    [InlineData(BomKind.NonStandard, ReleaseScope.NonStandardLongLead)]
    [InlineData(BomKind.Electrical, ReleaseScope.ElectricalLongLead)]
    public void ConfigurationsShareCreditOnlyWithinTheSameMaterialAndUnit(BomKind kind, ReleaseScope early)
    {
        var a = Item(kind);
        var duplicate = a with { Id = Guid.NewGuid(), Sequence = 2 };
        var otherUnit = a with { Id = Guid.NewGuid(), Sequence = 3, Unit = "002" };
        var unused = a with { Id = Guid.NewGuid(), Sequence = 4 };
        var pending = a with { Id = Guid.NewGuid(), IsPendingClassification = true };
        var sheet = new BomSetConfigurations(4, 3, [
            new(Guid.NewGuid(), "基础", 2, [new(a.Id, 2), new(otherUnit.Id, 3)]),
            new(Guid.NewGuid(), "扩展", 1, [new(a.Id, 1), new(duplicate.Id, 4), new(pending.Id, 8)])], "旧版本");
        MaterialChange[] Run(decimal delivered) => Compare(Project with { Quantity = 3 }, kind,
            [a, duplicate, otherUnit, unused, pending], [], [
                Package(a with { Quantity = delivered }, early, ReleasePackageState.Published),
                Package(otherUnit with { Quantity = 6 }, early, ReleasePackageState.Published),
                Package(a with { Quantity = 99 }, early, ReleasePackageState.Published) with { ProjectId = Guid.NewGuid() }
            ], Today, false, sheet).ToArray();
        var line = Assert.Single(Run(7));
        Assert.Equal(2, line.Remaining);
        Assert.Equal(new[] { a.Id, duplicate.Id }.Order(), line.ItemIds);
        Assert.Empty(Run(9));
        Assert.Empty(Run(10));
    }

    [Fact]
    public void HistoricalVersionAndAdvanceCoverTheSameUnitsOnce()
    {
        var row = Item(BomKind.Standard);
        var now = DateTimeOffset.UtcNow;
        var previous = new BomVersion(Guid.NewGuid(), Id, row.Kind, 1, "V01", BomVersionState.Released,
            null, null, null, null, null, [row], "qa", now, "qa", now, now) { WholeSetMultiplier = 2 };
        var early = Package(row, ReleaseScope.StandardLongLead, ReleasePackageState.Published);
        var config = new BomSetConfigurations(1, 1, [new(Guid.NewGuid(), "标准", 1, [new(row.Id, 5)])], "旧版");
        var line = Assert.Single(Compare(Project, row.Kind, [row], [previous], [early], Today, false, config));
        Assert.Equal(1, line.Remaining);
        Assert.Empty(Compare(Project, row.Kind, [row], [previous], [early], Today, false));
    }

    [Fact]
    public void DefaultConfigurationKeepsEarlierConsumptionWhenBomChanges()
    {
        var row = Item(BomKind.Standard);
        var key = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes($"bom-set:{Id:N}:{row.Kind}"));
        var issued = Package(row, ReleaseScope.StandardFormal, ReleasePackageState.Published) with
        {
            SetSelection = new ReleaseSetSelection(3, 0, 1, null)
            {
                Configuration = new BomSetReleaseSnapshot(new Guid(key.AsSpan(0, 16)), "标准配置", 0, "", "", [],
                    BomSetReleaseCalculator.Calculate(Id, row.Kind, [row], 1, [])),
                DemandQuantities = new Dictionary<Guid, decimal> { [row.Id] = 2 }
            }
        };
        var line = Assert.Single(Compare(Project with { Quantity = 3 }, row.Kind, [row with { Quantity = 5 }],
            [], [issued], Today, false));
        Assert.Equal(10, line.Remaining);
        var twoSets = issued with { SetSelection = issued.SetSelection! with
        {
            ReleaseSets = 2,
            DemandQuantities = new Dictionary<Guid, decimal> { [row.Id] = 4 },
            Configuration = issued.SetSelection.Configuration! with
            {
                Rows = BomSetReleaseCalculator.Calculate(Id, row.Kind, [row], 2, [])
            }
        }};
        Assert.Empty(Compare(Project with { Quantity = 1 }, row.Kind, [row], [], [twoSets], Today, false));
    }

    [Fact]
    public void RegroupingAndUpgradeRetainTheActivationClockWithoutPromotingFreshRows()
    {
        var cal = new Calendar();
        var first = Item(BomKind.NonStandard) with { DrawingNumber = "" };
        var second = first with { Id = Guid.NewGuid(), Sequence = 2 };
        var lines = Compare(Project, BomKind.NonStandard, [first, second], [], [], Today, true).ToArray();
        Assert.Equal(2, lines.Length);
        var old = new MaterialWatch(Today, false, "legacy", [lines[0] with { Key = "legacy", ItemIds = [first.Id, second.Id] }]);
        var fresh = lines[0] with { Key = "fresh", ItemIds = [Guid.NewGuid()], Historical = false, Since = Today.AddDays(1) };
        var regrouped = Advance(old, Today.AddDays(1), false, "new",
            lines.Select(row => row with { Historical = false, Since = Today.AddDays(1) }).Append(fresh), cal);
        Assert.Equal(2, regrouped.Rows.Count(row => row.Historical && row.Since == Today));
        Assert.False(regrouped.Rows.Single(row => row.Key == "fresh").Historical);
        var misclassified = old with { Rows = [lines[0] with { Historical = false, Since = Today.AddDays(1) }] };
        var repaired = Advance(misclassified, Today.AddDays(2), false, "new", lines, cal);
        Assert.All(repaired.Rows, row => { Assert.True(row.Historical); Assert.Equal(Today, row.Since); });
        Assert.True(repaired.HistoryVersion > old.HistoryVersion);
        Assert.Equal(repaired.Rows, Advance(repaired, Today.AddDays(3), false, "new", lines, cal).Rows);
    }

    [Fact]
    public void RepeatedSavesPauseAndGraceAreIndependentOfReminderState()
    {
        var cal = new Calendar();
        var row = Assert.Single(Compare(Project, BomKind.Standard, [Item(BomKind.Standard)], [], [], Today, true));
        var delay = new MaterialDelay("等待选型", Today.AddDays(2), "a", DateTimeOffset.Now);
        var watch = new MaterialWatch(Today, true, "", [row with { Delay = delay }]);
        var resumed = Advance(watch, Today.AddDays(7), false, "", [row with { Since = Today.AddDays(7), Historical = false }], cal);
        var next = Assert.Single(resumed.Rows);
        Assert.Equal(5, next.PausedDays);
        Assert.True(next.Historical);
        Assert.Equal(Today, next.Since);
        Assert.Equal(delay, next.Delay);
        Assert.Null(Assert.Single(Advance(watch, Today, false, "", [row with { Revision = "edited" }], cal).Rows).Delay);
        Assert.Equal(0, Level(row, 6, Today, new(), false, true, true, true));
        Assert.Equal(3, Level(row, 7, Today, new(), false, true, false, false));
        Assert.Equal(0, Level(next, 20, Today, new(), false, false, false, false));
        var fresh = row with { Historical = false };
        foreach (var pair in new[]{(0,0),(2,0),(3,1),(4,1),(5,2),(6,2),(7,3)})
            Assert.Equal(pair.Item2, Level(fresh, pair.Item1, Today, new(), false, false, false, false));
        Assert.Equal(0, Level(fresh, 20, Today, new(), true, true, false, false));
        Assert.Equal(2, Level(fresh with { Reason = "发布失败" }, 0, Today, new(), false, false, false, false));
        Assert.Equal(3, Level(fresh, 0, Today, new(), false, true, false, false));
        Assert.Equal(2, Level(fresh, 0, Today, new(), false, false, true, false));
        Assert.Equal(3, Level(fresh, 0, Today, new(), false, false, false, true));
        Assert.Throws<PdmRuleException>(() => new MaterialReminderPolicy(5,5,7).Validate());
    }

    [Fact]
    public async Task SignedInEngineerCanOpenSingleGroupedReminderAndDefer()
    {
        using var factory = new PdmApiFactory();
        using var client = factory.CreateClient();
        using var scope = factory.Services.CreateScope();
        var repository = scope.ServiceProvider.GetRequiredService<IPdmRepository>();
        var company = (await repository.FindProjectAsync(Id, default))!.OrganizationId!.Value;
        var passwordService = scope.ServiceProvider.GetRequiredService<IPasswordService>();
        var password = "WatchQa1" + Guid.NewGuid().ToString("N");
        const string username = "pending-qa";
        await repository.CreateUserAsync(new(Guid.NewGuid(),username,"测试工程师",passwordService.Hash(password),UserRole.Engineer,true,CompanyId:company),default);
        await ApiTestAuthorization.GrantRoleAsync(repository,"Engineer",PermissionCodes.ProjectView, PermissionCodes.ProjectContentView,
            ProjectCenterPermissions.Write,ProjectCenterPermissions.Tab("bom"),"bom.mechanical.row.update","bom.mechanical.row.view",
            AuthorizationActions.BusinessNotifications,AuthorizationActions.ProjectReporting,AuthorizationActions.CompanyReporting);
        await repository.SetMainProjectStaffingAsync(Id,new(username,[],[username]),"admin",default);
        var rows = new [] {Item(BomKind.Standard),Item(BomKind.Standard) with {DrawingNumber="M-2",Sequence=2}};
        await repository.ReplaceBomAsync(Id,BomKind.Standard,rows,default);
        var delivered = Item(BomKind.NonStandard) with { DrawingNumber = "N-1", Quantity = 58 };
        var reserved = Item(BomKind.NonStandard) with { DrawingNumber = "N-2", Sequence = 2 };
        var balance = Item(BomKind.NonStandard) with { DrawingNumber = "N-3", Sequence = 3, Quantity = 1 };
        await repository.ReplaceBomAsync(Id, BomKind.NonStandard, [delivered, reserved, balance,
            balance with { Id = Guid.NewGuid(), DrawingNumber = "N-4", Sequence = 4 }], default);
        await repository.CreateReleasePackageAsync(Package(delivered, ReleaseScope.NonStandardWithDrawing, ReleasePackageState.Published), default);
        await repository.CreateReleasePackageAsync(Package(reserved, ReleaseScope.NonStandardSupplement, ReleasePackageState.Approval), default);
        using var login = await client.PostAsJsonAsync("/api/auth/login",new {username,password,clientType="web",clientInstanceId="qa-pending"});
        login.EnsureSuccessStatusCode();
        client.DefaultRequestHeaders.Authorization = new("Bearer",(await login.Content.ReadFromJsonAsync<LoginResponse>())!.AccessToken);
        var url = $"/api/projects/{Id}/unreleased-materials";
        var view = (await client.GetFromJsonAsync<ProjectMaterials>(url))!;
        Assert.Equal(2,view.Rows.Count(r=>r.Kind=="Standard"));
        // 复制到副计划的同名节点仍会产生个人待办，但不能提前主计划的备料预警。
        var planning = scope.ServiceProvider.GetRequiredService<IProjectPlanningRepository>();
        var past = DateOnly.FromDateTime(DateTime.Today).AddDays(-30);
        var auxiliaryTask = new ProjectPlanTask(Guid.NewGuid(), "标准件BOM", ProjectPlanStage.Assembly, username, 1,
            past, past, null, null, past, past, 0, ProjectPlanTaskStatus.NotStarted, [], 1, false, false, 1);
        await planning.SavePlanAsync(new(Guid.NewGuid(), Id, Guid.Empty, "工装整改", ProjectPlanStage.Assembly, null, null,
            past, past, past, 1, [auxiliaryTask], username, DateTimeOffset.UtcNow, username, DateTimeOffset.UtcNow, 0)
            { ApprovalStatus = ProjectPlanApprovalStatus.Approved, Auxiliary = new("工装整改", username, null) }, null, null, default);
        Assert.Contains(await planning.ListPlanTodoSourcesAsync(default), source => source.AuxiliaryId.HasValue);
        var afterExtra = (await client.GetFromJsonAsync<ProjectMaterials>(url))!;
        Assert.Equal(view.Rows.Select(row => (row.Key, row.Deadline, row.Level)).OrderBy(r => r.Key),
            afterExtra.Rows.Select(row => (row.Key, row.Deadline, row.Level)).OrderBy(r => r.Key));
        var expected = new MaterialQuantityTotals(BomKind.NonStandard, 62, 58, 2, 2);
        Assert.Contains(expected, view.Totals);
        var gaps = view.Rows.Where(row => row.Kind == "NonStandard").OrderBy(row => row.Code).ToArray();
        Assert.Equal(new[] { "N-3", "N-4" }, gaps.Select(row => row.Code));
        Assert.All(gaps, r => Assert.Equal((1m, 0m, 0m, 1m), (r.TargetQuantity, r.PublishedQuantity, r.InReviewQuantity, r.Quantity)));
        var store = (IMaterialWatchStore)repository;
        var document = (await store.LoadWatchAsync("project",[Id],default)).Single();
        var state=System.Text.Json.JsonSerializer.Deserialize<MaterialWatch>(document.Body,System.Text.Json.JsonSerializerOptions.Web)!;
        Assert.Contains(expected, state.Totals!);
        Assert.Equal(0, Assert.Single(state.Rows, row => row.Code == reserved.DrawingNumber).Remaining);
        var changed = state with { Rows = state.Rows.Select(r=>r with { Since = DateOnly.FromDateTime(DateTime.Now).AddDays(-15) }).ToArray() };
        Assert.True(await store.WriteWatchAsync("project",Id,document.Version,System.Text.Json.JsonSerializer.Serialize(changed,System.Text.Json.JsonSerializerOptions.Web),default));
        const string inbox = "/api/notifications/mine?includeWorkItems=true&includePopups=true";
        var work = (await client.GetFromJsonAsync<NotificationInboxWithPopups>(inbox))!;
        var notice = Assert.Single(work.Notifications,n=>n.Category==Category && n.ProjectId==Id);
        Assert.Contains("审批中数量 0", notice.Content);
        Assert.Contains("待发布数量", notice.Content);
        Assert.Contains(notice.Id,work.PopupNotificationIds);
        Assert.Equal(notice.Id,Assert.Single((await client.GetFromJsonAsync<NotificationInboxWithPopups>(inbox))!.Notifications,n=>n.Category==Category && n.ProjectId==Id).Id);
        var current = (await client.GetFromJsonAsync<ProjectMaterials>(url))!;
        Assert.Contains("测试工程师",current.Rows.First(r=>r.Kind=="Standard").Engineers);
        Assert.Equal(username, Assert.Single(current.Rows.First(r=>r.Kind=="Standard").EngineerIds));
        var report = await client.GetFromJsonAsync<ProjectMaterials[]>("/api/project-reports/unreleased-materials");
        Assert.Contains(expected, Assert.Single(report!,p=>p.ProjectId==Id).Totals);
        var cmd = new MaterialDeferral(current.Rows.Where(r=>r.CanDefer).Select(r=>r.Key).ToArray(),"计划分批发布",DateOnly.FromDateTime(DateTime.Now).AddDays(5),current.Version);
        Assert.Equal(HttpStatusCode.NoContent,(await client.PostAsJsonAsync(url+"/defer",cmd)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict,(await client.PostAsJsonAsync(url+"/defer",cmd)).StatusCode);
        Assert.DoesNotContain((await client.GetFromJsonAsync<NotificationInboxWithPopups>(inbox))!.Notifications,n=>n.Category==Category && n.ProjectId==Id && n.Content.Contains("标准件"));

        // 直接修改配置和生效发布包，无需手动打开 BOM 或等待定时扫描。
        var source = await repository.GetBomAsync(Id, BomKind.Standard, default);
        var project = (await repository.FindProjectAsync(Id, default))!;
        var settings = new BomSetConfigurations(0, project.Quantity, [new(Guid.NewGuid(), "甲", project.Quantity,
            [new(rows[0].Id, 3)])], BomSummaryProjection.Fingerprint(source));
        await repository.SaveBomSetConfigurationsAsync(Id, BomKind.Standard, settings, BomSummaryProjection.Fingerprint(source), username, default);
        report = await client.GetFromJsonAsync<ProjectMaterials[]>("/api/project-reports/unreleased-materials");
        var pending = Assert.Single(Assert.Single(report!, p => p.ProjectId == Id).Rows, r => r.Kind == "Standard");
        Assert.Equal(project.Quantity * 3, pending.Remaining);
        Assert.Equal(rows[0].DrawingNumber, pending.Code);
        await repository.CreateReleasePackageAsync(Package(rows[0] with { Quantity = project.Quantity * 3 },
            ReleaseScope.StandardLongLead, ReleasePackageState.Published), default);
        work = (await client.GetFromJsonAsync<NotificationInboxWithPopups>(inbox))!;
        Assert.DoesNotContain(work.Notifications, n => n.ProjectId == Id && n.Category.StartsWith("BomUnreleased") && n.Content.Contains("标准件"));
        report = await client.GetFromJsonAsync<ProjectMaterials[]>("/api/project-reports/unreleased-materials");
        Assert.DoesNotContain(report!, p => p.ProjectId == Id && p.Rows.Any(r => r.Kind == "Standard"));
        var settled = (await client.GetFromJsonAsync<ProjectMaterials>(url))!;
        Assert.DoesNotContain(settled.Rows, r => r.Kind == "Standard");
        Assert.Contains(new MaterialQuantityTotals(BomKind.Standard, project.Quantity * 3, project.Quantity * 3, 0, 0), settled.Totals);
    }

    [Fact]
    public async Task ProjectionChecksCategoryCompanyRevocationDeferralAndRaces()
    {
        using var factory = new PdmApiFactory();
        using var client = factory.CreateClient();
        using var scope = factory.Services.CreateScope();
        var repository = scope.ServiceProvider.GetRequiredService<IPdmRepository>();
        var service = scope.ServiceProvider.GetRequiredService<MaterialWatchService>();
        var account = (await repository.FindUserAsync("engineer",default))!;
        var company = (await repository.FindProjectAsync(Id, default))!.OrganizationId!.Value;
        var user = new CurrentTenant(account.Id,company,company,account.Username,"Engineer",false,new HashSet<string>());
        const string path = "/api/projects/11111111-1111-1111-1111-111111111111/unreleased-materials";
        Assert.Equal(HttpStatusCode.Unauthorized,(await client.GetAsync(path)).StatusCode);
        var standard = Item(BomKind.Standard);
        await repository.ReplaceBomAsync(Id,BomKind.Standard,[standard],default);
        await repository.ReplaceBomAsync(Id,BomKind.Electrical,[Item(BomKind.Electrical)],default);
        await ApiTestAuthorization.GrantRoleAsync(repository,"Engineer",PermissionCodes.ProjectView,PermissionCodes.ProjectContentView,
            ProjectCenterPermissions.Write,ProjectCenterPermissions.Tab("bom"),"bom.mechanical.row.update","bom.mechanical.row.view");
        var read = await service.ProjectAsync(Id,user,default);
        var target = Assert.Single(read.Rows,r=>r.Kind=="Standard");
        Assert.True(target.CanDefer);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(()=>service.ProjectAsync(Id,user with { CompanyId = Guid.NewGuid() },default));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(()=>service.SavePolicyAsync(new(company,0,new()),user,default));
        var until=DateOnly.FromDateTime(DateTime.Now).AddDays(4);
        var cmd=new MaterialDeferral([target.Key],"等待选型",until,read.Version);
        await Assert.ThrowsAsync<PdmRuleException>(()=>service.DelayAsync(Id,cmd with { Reason=" " },user,default));
        await Assert.ThrowsAsync<PdmRuleException>(()=>service.DelayAsync(Id,cmd with { Until=until.AddDays(-5) },user,default));
        await service.DelayAsync(Id,cmd,user,default);
        await Assert.ThrowsAsync<PdmConflictException>(()=>service.DelayAsync(Id,cmd,user,default));
        var current=await service.ProjectAsync(Id,user,default);
        Assert.Equal(until,current.Rows.Single(r=>r.Key==target.Key).DeferredUntil);
        var store = (IMaterialWatchStore)repository;
        var document = Assert.Single(await store.LoadWatchAsync("project", [Id], default));
        var legacy = System.Text.Json.Nodes.JsonNode.Parse(document.Body)!.AsObject();
        legacy.Remove("totals");
        foreach (var row in legacy["rows"]!.AsArray())
            foreach (var field in new[] { "targetQuantity", "publishedQuantity", "inReviewQuantity" }) row!.AsObject().Remove(field);
        Assert.True(await store.WriteWatchAsync("project", Id, document.Version, legacy.ToJsonString(), default));
        var previous = Assert.Single(await store.LoadWatchAsync("project", [Id], default));
        var restored = await service.RefreshAsync((await repository.FindProjectAsync(Id, default))!, false, previous,
            legacy["stamp"]!.GetValue<string>(), await service.ActivationAsync(default), default);
        var upgraded = System.Text.Json.JsonSerializer.Deserialize<MaterialWatch>(restored.Body, System.Text.Json.JsonSerializerOptions.Web)!;
        Assert.Contains(new MaterialQuantityTotals(BomKind.Standard, 2, 0, 0, 2), upgraded.Totals!);
        Assert.Equal(until, upgraded.Rows.Single(r=>r.Key==target.Key).Delay?.Until);
        await repository.CreateReleasePackageAsync(Package(standard with { Quantity = 1 }, ReleaseScope.StandardLongLead, ReleasePackageState.Approval), default);
        var partial = await service.ProjectAsync(Id, user, default);
        var locked = Assert.Single(partial.Rows, row => row.Key == target.Key);
        Assert.True(locked.Locked);
        Assert.False(locked.CanDefer);
        Assert.Equal((2m, 0m, 1m, 1m, 0), (locked.TargetQuantity, locked.PublishedQuantity, locked.InReviewQuantity, locked.Quantity, locked.Level));
        await Assert.ThrowsAsync<PdmConflictException>(() => service.DelayAsync(Id, cmd with { Version = partial.Version }, user, default));
        var race = await Task.WhenAll(Enumerable.Range(1,8).Select(_ => Task.Run(()=>store.WriteWatchAsync("race",Id,0,"{}",default))));
        Assert.Single(race,x=>x);
        var auth=await repository.GetAuthorizationSettingsAsync(default);
        await repository.SaveAuthorizationSettingsAsync(auth with { Templates=auth.Templates.Select(t=>t.RoleCode=="Engineer"
            ? t with { Grants=t.Grants.Where(g=>!g.Permission.StartsWith("bom.electrical.")).ToArray() } : t).ToArray() },auth.Revision,default);
        var mechanical = await service.ProjectAsync(Id, user, default);
        Assert.DoesNotContain(mechanical.Totals, row => row.Kind == BomKind.Electrical);
        Assert.DoesNotContain(mechanical.Rows, row => row.Kind == "Electrical");
        Assert.Contains(new MaterialQuantityTotals(BomKind.Standard, 2, 0, 1, 1), mechanical.Totals);
        auth=await repository.GetAuthorizationSettingsAsync(default);
        await repository.SaveAuthorizationSettingsAsync(auth with { Templates=auth.Templates.Select(t=>t.RoleCode=="Engineer"
            ? t with { Grants=t.Grants.Where(g=>!g.Permission.StartsWith("bom.") && g.Permission!=ProjectCenterPermissions.Tab("bom")).ToArray() } : t).ToArray() },auth.Revision,default);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(()=>service.ProjectAsync(Id,user,default));
    }
}
