using System.Diagnostics;
using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;
using Xunit.Abstractions;

namespace Upton.Pdm.Api.Tests;

public class WorkshopLayoutApiTests(ITestOutputHelper output)
{
    private const string Path = "/api/workshop-layout";
    private static readonly Guid ProjectId = Guid.Parse("11111111-1111-1111-1111-111111111111");

    private static HttpClient Client(PdmApiFactory factory, string username = "admin", UserRole role = UserRole.Administrator)
    {
        var client = factory.CreateClient();
        var token = new JwtSecurityToken("upton-pdm", "upton-pdm-clients",
            [new Claim(ClaimTypes.Name, username), new Claim(ClaimTypes.Role, role.ToString())], expires: DateTime.UtcNow.AddMinutes(10),
            signingCredentials: new SigningCredentials(new SymmetricSecurityKey(Encoding.UTF8.GetBytes("development-only-pdm-signing-key-2026")), SecurityAlgorithms.HmacSha256));
        client.DefaultRequestHeaders.Authorization = new("Bearer", new JwtSecurityTokenHandler().WriteToken(token));
        return client;
    }

    private static async Task<WorkshopLayoutView> Read(HttpClient client, DateOnly? date = null) =>
        (await client.GetFromJsonAsync<WorkshopLayoutView>(date.HasValue ? $"{Path}?date={date:yyyy-MM-dd}" : Path))!;

    private static async Task<long> Ok(Task<HttpResponseMessage> task)
    {
        using var response = await task;
        Assert.True(response.IsSuccessStatusCode, $"{response.StatusCode} {await response.Content.ReadAsStringAsync()}");
        return (await response.Content.ReadFromJsonAsync<WorkshopVersion>())!.Version;
    }

    private static WorkshopAllocationInput Allocate(long version, DateOnly date, params string[] cells) =>
        new(version, ProjectId, cells, "#289279", date, date.AddDays(3), "待调试");

    [Fact]
    public async Task OnlyMainProjectsAcceptNewAllocationsAndChildOnlyGrantsNeverExposeRootMetadata()
    {
        await using var factory = new PdmApiFactory();
        using var admin = Client(factory);
        var repo = factory.Services.GetRequiredService<IPdmRepository>();
        var company = (await repo.FindUserAsync("admin", default))!.CompanyId!.Value;
        var numbering = await repo.GetProjectNumberingOptionsAsync(default);
        var customer = (await repo.ListCustomersAsync(false, default)).First();
        var root = await repo.CreateNumberedProjectAsync(new(company, numbering.ProjectTypes.First().Code,
            numbering.EquipmentTypes.First().Code, customer.Id, "整线项目", null, new(2026, 10, 1), 1, "admin",
            factory.VaultRoot, factory.VaultRoot), default);
        var child = await repo.CreateSubprojectAsync(new(root.Id, "独立工位", null, 1), default);
        var unit = await repo.SaveOrganizationUnitAsync(new(null, company, null, "WS", "自动化事业部",
            OrganizationUnitKind.BusinessDivision, true, 1, true), default);
        await repo.SetProjectExecutionUnitAsync(root.Id, unit.Id, "admin", default);
        await repo.SetMainProjectStaffingAsync(root.Id, new("admin", [], []), "admin", default);
        foreach (var (account, name) in new[] { ("ws-fit", "许林"), ("ws-fit-two", "林岩"), ("ws-wire", "陈青") })
            await repo.CreateUserAsync(new(Guid.NewGuid(), account, name, "unused", UserRole.Engineer, true, CompanyId: company), default);
        await repo.SetProjectPhaseOwnersAsync(root.Id, new Dictionary<string, string>
        {
            ["MechanicalAssembly"] = "ws-fit、 ws-fit-two、WS-FIT",
            ["ElectricalAssembly"] = "ws-wire"
        }, "admin", default);
        await repo.SetProjectPhaseOwnersAsync(child.Id, new Dictionary<string, string>
        {
            ["MechanicalAssembly"] = "ws-wire"
        }, "admin", default);
        var initial = await Read(admin);
        var main = initial.Projects.Single(p => p.Id == root.Id);
        var sub = initial.Projects.Single(p => p.Id == child.Id);
        Assert.False(main.IsSubproject);
        Assert.True(sub.IsSubproject);
        Assert.Equal(root.Id, main.RootProjectId);
        Assert.Equal(root.Id, sub.RootProjectId);
        Assert.Equal(customer.Name, main.CustomerName);
        Assert.Equal(unit.Name, main.ExecutionUnitName);
        Assert.Equal(main.CustomerName, sub.CustomerName);
        Assert.Equal(main.ExecutionUnitName, sub.ExecutionUnitName);
        Assert.Equal("许林、林岩", main.MechanicalAssemblyName);
        Assert.Equal("陈青", main.ElectricalAssemblyName);
        Assert.Equal(main.MechanicalAssemblyName, sub.MechanicalAssemblyName);
        Assert.Equal(main.ElectricalAssemblyName, sub.ElectricalAssemblyName);
        var unstaffed = initial.Projects.Single(p => p.Id == ProjectId);
        Assert.Null(unstaffed.MechanicalAssemblyName);
        Assert.Null(unstaffed.ElectricalAssemblyName);

        var request = Allocate(0, initial.Today, "C.3.2") with { ProjectId = child.Id };
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync(Path + "/allocations", request)).StatusCode);
        // Previously saved child allocations keep their original owner even after the upgrade.
        var store = factory.Services.GetRequiredService<IWorkshopStore>();
        Assert.True(await store.AppendAsync(company, new(initial.Plan,
            [new(Guid.NewGuid(), child.Id, ["B.1.1", "B.1.2"], "#176543", initial.Today, null, "原有工位")],
            Guid.NewGuid(), initial.Today, new(1, "分配场地", child.Id, child.Name, 2, ["B.1.1", "B.1.2"], [], DateTimeOffset.UtcNow, "验收人员")), default));
        Assert.Equal(2, await Ok(admin.PostAsJsonAsync(Path + "/allocations", request with { ProjectId = root.Id, Version = 1 })));

        var roles = await ApiTestAuthorization.CreateRoleAsync(repo, "场地受限查看", "仅查看场地", "Engineer", default);
        var role = roles.Roles.Single(r => r.Name == "场地受限查看").Role;
        await repo.SetRolePermissionsAsync(role, [WorkshopPermissions.View], default);
        await repo.CreateUserAsync(new(Guid.NewGuid(), "cell-editor", "工位负责人", "unused", UserRole.Engineer, true,
            CompanyId: company, RoleCode: role), default);
        roles = await ApiTestAuthorization.CreateRoleAsync(repo, "指定工位分配", "仅授权子项目", "Engineer", default);
        var scoped = roles.Roles.Single(r => r.Name == "指定工位分配").Role;
        await repo.SetRolePermissionsAsync(scoped, [PermissionCodes.ProjectView, WorkshopPermissions.Assign], default);
        var settings = await repo.GetAuthorizationSettingsAsync(default);
        var key = settings.Templates.Single(t => t.RoleCode == scoped).Key;
        await repo.SaveAuthorizationSettingsAsync(settings with
        {
            Assignments = [.. settings.Assignments, new(Guid.NewGuid(), "cell-editor", key, company, "project", child.Id)]
        }, settings.Revision, default);
        using var editor = Client(factory, "cell-editor", UserRole.Engineer);
        var view = await Read(editor);
        var limited = Assert.Single(view.Projects);
        Assert.Equal(child.Id, limited.Id);
        Assert.True(limited.CanAssign);
        Assert.True(limited.IsSubproject);
        Assert.Null(limited.RootProjectId);
        Assert.Null(limited.CustomerName);
        Assert.Null(limited.ExecutionUnitName);
        Assert.Null(limited.DeliveryDate);
        Assert.Null(limited.MechanicalAssemblyName);
        Assert.Null(limited.ElectricalAssemblyName);
        Assert.Equal("姓名待补充", limited.ManagerName);
        Assert.DoesNotContain(view.History, h => h.ProjectId == root.Id);
        Assert.Contains(view.Allocations, a => a.ProjectId is null && a.Cells.Contains("C.3.2"));
        var move = request with { Version = 2, ReplaceCells = ["B.1.1", "B.1.2"], Cells = ["A.2.1", "A.2.2"] };
        Assert.Equal(HttpStatusCode.Forbidden, (await editor.PostAsJsonAsync(Path + "/allocations", move with { ProjectId = root.Id })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await editor.PostAsJsonAsync(Path + "/allocations",
            move with { ReplaceCells = ["B.1.1", "B.1.1"] })).StatusCode);
        Assert.Equal(3, await Ok(editor.PostAsJsonAsync(Path + "/allocations", move)));
        var moved = (await Read(admin)).Allocations.Single(a => a.ProjectId == child.Id);
        Assert.Equal(move.Cells, moved.Cells);
        Assert.Equal("原有工位", moved.Remark);
        Assert.Equal(4, await Ok(editor.PostAsJsonAsync(Path + "/release", new WorkshopReleaseInput(3, child.Id, [], true))));
        Assert.Equal(root.Id, Assert.Single((await Read(admin)).Allocations).ProjectId);
    }

    [Fact]
    public async Task TextAnnotationsAreVersionedWithoutReservingCellsOrReplacingFacilities()
    {
        await using var factory = new PdmApiFactory();
        using var client = Client(factory);
        var initial = await Read(client);
        var note = new WorkshopAnnotation("A", 2.5m, 3.5m, "机加工区");
        var plan = initial.Plan with { Facilities = new(initial.Plan.Facilities) { ["A.0.0"] = "pass" } };
        Task<HttpResponseMessage> Save(long version, WorkshopAnnotation[]? annotations) =>
            client.PutAsJsonAsync(Path + "/plan", new WorkshopPlanInput(version, plan with { Annotations = annotations }));
        foreach (var bad in new[] { note with { HallId = "missing" }, note with { X = 10 }, note with { Y = -.5m },
            note with { X = .25m }, note with { Text = "  " }, note with { Text = "甲\n乙" }, note with { Text = new string('字', 65) } })
            Assert.Equal(HttpStatusCode.BadRequest, (await Save(0, [bad])).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Save(0, [note, note])).StatusCode);
        WorkshopAnnotation[] labels = [note, new("A", .5m, .5m, "过道"), new("B", 3, 4, "办公区")];
        Assert.Equal(1, await Ok(Save(0, labels)));
        Assert.Equal(HttpStatusCode.Conflict, (await Save(0, [])).StatusCode);
        Assert.Equal(2, await Ok(client.PostAsJsonAsync(Path + "/allocations", Allocate(1, initial.Today, "A.2.3"))));
        Assert.Equal(3, await Ok(Save(2, null)));
        Assert.Equal(labels, (await Read(client)).Plan.Annotations);
        Assert.Equal(4, await Ok(Save(3, [])));
        Assert.Empty((await Read(client)).Plan.Annotations!);
        Assert.Equal(5, await Ok(client.PostAsJsonAsync(Path + "/undo", new WorkshopVersion(4))));
        using var reopened = Client(factory);
        var after = await Read(reopened);
        Assert.Equal(labels, after.Plan.Annotations);
        Assert.Equal("pass", after.Plan.Facilities["A.0.0"]);
        Assert.Equal("A.2.3", Assert.Single(Assert.Single(after.Allocations).Cells));
    }

    [Fact]
    public async Task FacilityAppearanceSurvivesReloadAndUndoWithoutMovingFacilitiesOrAllocations()
    {
        await using var factory = new PdmApiFactory();
        using var client = Client(factory);
        var initial = await Read(client);
        var plan = initial.Plan with
        {
            Facilities = new(initial.Plan.Facilities)
            {
                ["A.0.1"] = "pass", ["p:B.10.3"] = "pier", ["B.7.5"] = "bench",
                ["h:B.4.0"] = "fence", ["p:C.3.7"] = "socket"
            },
            Custom = [new("bench", "操作台", "#278395", "cell", "frame"),
                new("fence", "护栏", "#9273EA", "line", "dashed"), new("socket", "电源点", "#6D417C", "point", "square")],
            Overrides = [new("pass", "物流通道", "#AD6513", "cell", "hatch"),
                new("wall", "隔离墙", "#3C587A", "line", "double"), new("pier", "分隔立柱", "#134688", "point", "circle")]
        };
        Task<HttpResponseMessage> Save(long version, WorkshopPlan p) => client.PutAsJsonAsync(Path + "/plan", new WorkshopPlanInput(version, p));
        Assert.Equal(1, await Ok(Save(0, plan)));
        Assert.Equal(HttpStatusCode.BadRequest,
            (await client.PostAsJsonAsync(Path + "/allocations", Allocate(1, initial.Today, "A.0.1"))).StatusCode);
        Assert.Equal(2, await Ok(client.PostAsJsonAsync(Path + "/allocations", Allocate(1, initial.Today, "C.2.6"))));
        var restored = plan with { Overrides = [], Custom = [plan.Custom[0] with { Appearance = "ring" }, .. plan.Custom.Skip(1)] };
        Assert.Equal(HttpStatusCode.Conflict, (await Save(1, restored)).StatusCode);
        Assert.Equal(3, await Ok(Save(2, restored)));
        var after = await Read(client);
        Assert.Empty(after.Plan.Overrides ?? []);
        Assert.Equal("ring", after.Plan.Custom[0].Appearance);
        Assert.Equal(4, await Ok(client.PostAsJsonAsync(Path + "/undo", new WorkshopVersion(3))));
        using var reopened = Client(factory);
        var current = await Read(reopened);
        Assert.Equal(plan.Custom, current.Plan.Custom);
        Assert.Equal(plan.Overrides, current.Plan.Overrides);
        Assert.Equal(plan.Facilities, current.Plan.Facilities);
        Assert.Equal(["C.2.6"], Assert.Single(current.Allocations).Cells);
    }

    [Fact]
    public async Task FacilityAppearanceRejectsInvalidOverridesAndNameConflictsBeforeCommit()
    {
        await using var factory = new PdmApiFactory();
        using var client = Client(factory);
        var initial = await Read(client);
        var plan = initial.Plan;
        var aisle = new WorkshopFacilityType("pass", "作业通道", "#279047", "cell", "solid");
        WorkshopPlan[] invalid =
        [
            plan with { Overrides = [aisle with { Id = "missing" }] },
            plan with { Overrides = [aisle with { Kind = "line", Appearance = "line" }] },
            plan with { Overrides = [aisle, aisle with { Name = "另一通道" }] },
            plan with { Overrides = [aisle with { Appearance = "circle" }] },
            plan with { Overrides = [aisle with { Name = "墙体" }] },
            plan with { Overrides = [aisle with { Color = "#FF" }] },
            plan with { Custom = [aisle] },
            plan with { Custom = [aisle with { Id = "other", Name = "过道" }] },
            plan with { Custom = [aisle with { Id = "other" }], Overrides = [aisle] },
            plan with { Custom = [new("chain", "链条", "#274479", "line", "ring")] },
            plan with { Custom = [new("lamp", "照明灯", "#274479", "point", "hatch")] },
            plan with { Custom = [new("shelf", "料架", "#274479", "cell", "unknown")] }
        ];
        foreach (var candidate in invalid)
        {
            using var response = await client.PutAsJsonAsync(Path + "/plan", new WorkshopPlanInput(initial.Version, candidate));
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        }
        var current = await Read(client);
        Assert.Equal(initial.Version, current.Version);
        Assert.Empty(current.History);
        Assert.Equal(plan.Facilities, current.Plan.Facilities);
    }

    [Fact]
    public async Task LegacyFacilityPayloadWithoutAppearanceCanBeUpgradedWithLayoutPermissionOnly()
    {
        await using var factory = new PdmApiFactory();
        using var client = Client(factory);
        var initial = await Read(client);
        var layout = initial.Plan;
        var legacy = new
        {
            layout.CellWidth, layout.CellHeight, layout.Halls,
            Facilities = new Dictionary<string, string>(layout.Facilities) { ["B.3.2"] = "shelf" },
            Custom = new[] { new { Id = "shelf", Name = "料架", Color = "#275387", Kind = "cell" } }
        };
        Assert.Equal(1, await Ok(client.PutAsJsonAsync(Path + "/plan", new { version = initial.Version, plan = legacy })));
        var saved = (await Read(client)).Plan;
        Assert.Equal("shelf", saved.Facilities["B.3.2"]);
        Assert.Empty(saved.Overrides ?? []);
        var updated = saved with
        {
            Custom = [Assert.Single(saved.Custom) with { Appearance = "bar" }],
            Overrides = [new("wall", "车间隔墙", "#214578", "line", "dashed")]
        };
        var repo = factory.Services.GetRequiredService<IPdmRepository>();
        await ApiTestAuthorization.GrantRoleAsync(repo, "Engineer", WorkshopPermissions.View);
        using var viewer = Client(factory, "engineer", UserRole.Engineer);
        var update = new WorkshopPlanInput(1, updated);
        Assert.False((await Read(viewer)).CanManage);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PutAsJsonAsync(Path + "/plan", update)).StatusCode);
        Assert.Equal(2, await Ok(client.PutAsJsonAsync(Path + "/plan", update)));
        var readOnly = await Read(viewer);
        Assert.Equal(updated.Custom, readOnly.Plan.Custom);
        Assert.Equal(updated.Overrides, readOnly.Plan.Overrides);
        Assert.Equal(legacy.Facilities, readOnly.Plan.Facilities);
    }

    [Fact]
    public async Task PlanValidatesGeometryFacilitiesAndPreventsOccupiedCellsBeingLost()
    {
        await using var factory = new PdmApiFactory();
        using var client = Client(factory);
        var initial = await Read(client);
        Assert.Equal(3, initial.Plan.Halls.Length);
        Assert.Equal(40, initial.Plan.Facilities.Count);
        Assert.Empty(initial.Allocations);
        Assert.True(initial.CanManage);
        Assert.True(initial.CanAssign);
        var plan = initial.Plan with
        {
            Halls = [.. initial.Plan.Halls, new("hall-4", "调试", 20, 80, 21, 31)],
            Custom = [new("guard", "护栏", "#268AEC", "line"), new("source", "气源", "#00678A", "point"),
                new("cart", "推车区", "#45678B", "cell")]
        };
        plan.Facilities["p:B.10.9"] = "pier";
        plan.Facilities["v:B.10.9"] = "guard";
        plan.Facilities["h:hall-4.1.0"] = "gate";
        plan.Facilities["p:hall-4.4.4"] = "source";
        plan.Facilities["C.3.3"] = "cart";
        plan.Facilities["hall-4.0.0"] = "pass";
        Task<HttpResponseMessage> Save(long version, WorkshopPlan p) => client.PutAsJsonAsync(Path + "/plan", new WorkshopPlanInput(version, p));
        Assert.Equal(1, await Ok(Save(0, plan)));
        var invalid = plan with { Facilities = new(plan.Facilities) { ["p:C.0.9"] = "pier" } };
        Assert.Equal(HttpStatusCode.BadRequest, (await Save(1, invalid)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Save(1, plan with { Facilities = new() { ["q:C.0.9"] = "pass" } })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Save(1, plan with { Halls = [.. plan.Halls, new("X", "重叠", 1, 2, 3, 5)] })).StatusCode);
        foreach (var cell in new[] { "C.3.3", "hall-4.0.0", "hall-4.10.0", "B.010.0", "C.-1.3", "B.1.00" })
            Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync(Path + "/allocations", Allocate(1, initial.Today, cell))).StatusCode);
        Assert.Equal(2, await Ok(client.PostAsJsonAsync(Path + "/allocations", Allocate(1, initial.Today, "hall-4.3.1", "C.0.9"))));
        Assert.Equal(HttpStatusCode.BadRequest, (await Save(2, initial.Plan with { Facilities = [] })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Save(2, plan with { CellHeight = 1 })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Save(2, plan with { Facilities = new(plan.Facilities) { ["C.0.9"] = "fire" } })).StatusCode);
        var moved = plan with { Halls = plan.Halls.Select(h => h.Id == "hall-4" ? h with { X = -33.25m } : h).ToArray() };
        Assert.Equal(3, await Ok(Save(2, moved)));
        Assert.Equal("source", (await Read(client)).Plan.Facilities["p:hall-4.4.4"]);
        Assert.Equal(4, await Ok(client.PostAsJsonAsync(Path + "/undo", new WorkshopVersion(3))));
        Assert.Equal(20, (await Read(client)).Plan.Halls[3].X);
    }

    [Fact]
    public async Task MoveReleaseUndoAndReservationsKeepProjectHistoryAndRealAvailability()
    {
        await using var factory = new PdmApiFactory();
        using var client = Client(factory);
        var today = (await Read(client)).Today;
        var first = Allocate(0, today, "A.0.1", "A.0.2", "B.8.3", "B.8.3");
        Assert.Equal(1, await Ok(client.PostAsJsonAsync(Path + "/allocations", first)));
        Assert.Empty((await Read(client, today.AddDays(-1))).Allocations);
        Assert.Equal(3, Assert.Single((await Read(client, today.AddDays(10))).Allocations).Cells.Length);
        var conflict = Allocate(1, today.AddDays(5), "B.8.3");
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync(Path + "/allocations", conflict)).StatusCode);
        var move = Allocate(1, today.AddDays(5), "B.8.3", "C.4.5") with { ReplaceCells = ["B.8.3"], Remark = "" };
        Assert.Equal(2, await Ok(client.PostAsJsonAsync(Path + "/allocations", move)));
        var moved = Assert.Single((await Read(client)).Allocations);
        Assert.Equal(first.StartDate, moved.StartDate);
        Assert.Equal(first.ExpectedReleaseDate, moved.ExpectedReleaseDate);
        Assert.Equal(first.Remark, moved.Remark);
        Assert.Equal(4, moved.Cells.Length);
        var future = Allocate(2, today.AddDays(5), "A.0.3") with { Color = "#7744AA" };
        Assert.Equal(3, await Ok(client.PostAsJsonAsync(Path + "/allocations", future)));
        var reserved = await Read(client, future.StartDate);
        Assert.Equal(["A.0.3"], (await Read(client)).ReservedCells);
        Assert.Empty(reserved.ReservedCells);
        Assert.Equal(2, reserved.Allocations.Length);
        Assert.All(reserved.Allocations, a => Assert.Equal(future.Color, a.Color));
        var release = new WorkshopReleaseInput(3, ProjectId, ["A.0.1", "A.0.3"], false);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync(Path + "/release", release)).StatusCode);
        Assert.Equal(4, await Ok(client.PostAsJsonAsync(Path + "/release", release with { Cells = ["A.0.1", "B.8.3"] })));
        Assert.Equal(["A.0.2", "C.4.5"], Assert.Single((await Read(client)).Allocations).Cells);
        Assert.Equal(5, await Ok(client.PostAsJsonAsync(Path + "/undo", new WorkshopVersion(4))));
        Assert.Equal(4, Assert.Single((await Read(client)).Allocations).Cells.Length);
        Assert.False((await Read(client)).CanUndo);
        Assert.Equal(6, await Ok(client.PostAsJsonAsync(Path + "/release", new WorkshopReleaseInput(5, ProjectId, [], true))));
        var empty = await Read(client);
        Assert.Empty(empty.Allocations);
        Assert.Equal("全部释放", empty.History.First().Action);
        Assert.Equal(6, empty.History.Length);
        Assert.Single((await Read(client, future.StartDate)).Allocations);
        Assert.Equal(7, await Ok(client.PostAsJsonAsync(Path + "/release", new WorkshopReleaseInput(6, ProjectId, [], true, future.StartDate))));
        Assert.Empty((await Read(client, future.StartDate)).Allocations);
    }

    [Fact]
    public async Task OverlappingTranslationPreservesTheOriginalDateAndRemarkOfEachMovedCell()
    {
        await using var factory = new PdmApiFactory();
        using var client = Client(factory);
        var day = (await Read(client)).Today;
        var current = Allocate(0, day, "A.0.0");
        var future = Allocate(1, day.AddDays(3), "A.1.0") with { Remark = "待进场" };
        Assert.Equal(1, await Ok(client.PostAsJsonAsync(Path + "/allocations", current)));
        Assert.Equal(2, await Ok(client.PostAsJsonAsync(Path + "/allocations", future)));
        var translate = Allocate(2, day, "A.2.0", "A.1.0") with { ReplaceCells = ["A.0.0", "A.1.0"] };
        Assert.Equal(3, await Ok(client.PostAsJsonAsync(Path + "/allocations", translate)));
        Assert.Equal(["A.1.0"], Assert.Single((await Read(client)).Allocations).Cells);
        var plan = await Read(client, future.StartDate);
        Assert.Equal(["A.2.0"], Assert.Single(plan.Allocations, a => a.Remark == future.Remark).Cells);
        Assert.Equal(["A.1.0"], Assert.Single(plan.Allocations, a => a.Remark == current.Remark).Cells);
    }

    [Fact]
    public async Task HiddenProjectIsMaskedAndPermissionsAreRecheckedForWritesAndUndo()
    {
        await using var factory = new PdmApiFactory();
        using var admin = Client(factory);
        using var engineer = Client(factory, "engineer", UserRole.Engineer);
        using var anonymous = factory.CreateClient();
        var repo = factory.Services.GetRequiredService<IPdmRepository>();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync(Path)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await engineer.GetAsync(Path)).StatusCode);
        var initial = await Read(admin);
        var first = Allocate(0, initial.Today, "C.1.1");
        Assert.Equal(1, await Ok(admin.PostAsJsonAsync(Path + "/allocations", first)));
        var company = (await repo.FindUserAsync("admin", default))!.CompanyId!.Value;
        var other = (await repo.GetOrganizationDirectoryAsync(default)).Organizations.First(c => c.Id != company).Id;
        await repo.CreateUserAsync(new(Guid.NewGuid(), "external-workshop", "其他公司", "unused", UserRole.Administrator, true, CompanyId: other), default);
        using var external = Client(factory, "external-workshop");
        Assert.Empty((await Read(external)).Allocations);
        Assert.Equal(HttpStatusCode.Forbidden, (await external.PostAsJsonAsync(Path + "/allocations", first)).StatusCode);
        var directory = await ApiTestAuthorization.CreateRoleAsync(repo, "只读场地", "测试", "Engineer", default);
        var code = directory.Roles.Single(r => r.Name == "只读场地").Role;
        await repo.SetRolePermissionsAsync(code, [WorkshopPermissions.View], default);
        await repo.CreateUserAsync(new(Guid.NewGuid(), "observer", "观察人员", "unused", UserRole.Engineer, true, CompanyId: company, RoleCode: code), default);
        using var viewer = Client(factory, "observer", UserRole.Engineer);
        var masked = await Read(viewer);
        Assert.Empty(masked.History);
        Assert.Empty(masked.Projects);
        var area = Assert.Single(masked.Allocations);
        Assert.Null(area.ProjectId);
        Assert.Equal("", area.Remark);
        Assert.Equal(["C.1.1"], area.Cells);
        Assert.False(masked.CanUndo);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PostAsJsonAsync(Path + "/release", new WorkshopReleaseInput(1, ProjectId, [], true))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PutAsJsonAsync(Path + "/plan", new WorkshopPlanInput(1, initial.Plan))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PostAsJsonAsync(Path + "/undo", new WorkshopVersion(1))).StatusCode);
        var settings = await repo.GetAuthorizationSettingsAsync(default);
        var revoked = settings with
        {
            Templates = settings.Templates.Select(t => t with
                { Grants = t.Grants.Where(g => g.Permission != WorkshopPermissions.Assign).ToArray() }).ToArray()
        };
        await repo.SaveAuthorizationSettingsAsync(revoked, settings.Revision, default);
        Assert.False((await Read(admin)).CanUndo);
        Assert.Equal(HttpStatusCode.Forbidden, (await admin.PostAsJsonAsync(Path + "/undo", new WorkshopVersion(1))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await admin.PostAsJsonAsync(Path + "/release", new WorkshopReleaseInput(1, ProjectId, [], true))).StatusCode);
        Assert.Equal(2, await Ok(admin.PutAsJsonAsync(Path + "/plan", new WorkshopPlanInput(1, initial.Plan))));
        settings = await repo.GetAuthorizationSettingsAsync(default);
        await repo.SaveAuthorizationSettingsAsync(settings with
        {
            Templates = settings.Templates.Select(t => t with
                { Grants = t.Grants.Where(g => g.Permission != WorkshopPermissions.Manage).ToArray() }).ToArray()
        }, settings.Revision, default);
        Assert.False((await Read(admin)).CanUndo);
        Assert.Equal(HttpStatusCode.Forbidden, (await admin.PostAsJsonAsync(Path + "/undo", new WorkshopVersion(2))).StatusCode);
    }

    [Fact]
    public async Task ProjectScopedEditorCannotReleaseAnotherProjectOrClaimItsCells()
    {
        await using var factory = new PdmApiFactory();
        using var admin = Client(factory);
        var repo = factory.Services.GetRequiredService<IPdmRepository>();
        var company = (await repo.FindUserAsync("admin", default))!.CompanyId!.Value;
        var other = await ApiTestAuthorization.CreateProjectAsync(repo, new("WS-B", "其他项目", "admin", "workspace", "release"), "admin", default);
        await ApiTestAuthorization.GrantRoleAsync(repo, "Engineer", WorkshopPermissions.View);
        var directory = await ApiTestAuthorization.CreateRoleAsync(repo, "项目场地分配员", "项目授权测试", "Engineer", default);
        var role = directory.Roles.Single(r => r.Name == "项目场地分配员").Role;
        await repo.SetRolePermissionsAsync(role, [WorkshopPermissions.Assign], default);
        var settings = await repo.GetAuthorizationSettingsAsync(default);
        var template = settings.Templates.Single(r => r.RoleCode == role);
        await repo.SaveAuthorizationSettingsAsync(settings with
        {
            Assignments = [.. settings.Assignments, new(Guid.NewGuid(), "engineer", template.Key, company, "project", ProjectId)]
        }, settings.Revision, default);
        using var editor = Client(factory, "engineer", UserRole.Engineer);
        var scoped = await Read(editor);
        Assert.True(scoped.Projects.Single(p => p.Id == ProjectId).CanAssign);
        Assert.DoesNotContain(scoped.Projects, p => p.Id == other.Id && p.CanAssign);
        var request = Allocate(0, scoped.Today, "A.6.1") with { ProjectId = other.Id };
        var allocations = Path + $"/allocations?projectId={ProjectId}";
        Assert.Equal(HttpStatusCode.Forbidden, (await editor.PostAsJsonAsync(allocations, request)).StatusCode);
        Assert.Equal(1, await Ok(admin.PostAsJsonAsync(allocations, request)));
        Assert.Equal(HttpStatusCode.Forbidden, (await editor.PostAsJsonAsync(Path + $"/release?projectId={ProjectId}",
            new WorkshopReleaseInput(1, other.Id, [], true))).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await editor.PostAsJsonAsync(allocations, Allocate(1, scoped.Today, "A.6.1"))).StatusCode);
        Assert.Equal(2, await Ok(editor.PostAsJsonAsync(allocations, Allocate(1, scoped.Today, "C.1.1"))));
        Assert.Equal(HttpStatusCode.Conflict, (await editor.PostAsJsonAsync(Path + "/release",
            new WorkshopReleaseInput(2, ProjectId, ["C.1.1", "A.6.1"], false))).StatusCode);
        Assert.Equal(3, await Ok(editor.PostAsJsonAsync(Path + "/undo", new WorkshopVersion(2))));
        Assert.Equal(other.Id, Assert.Single((await Read(admin)).Allocations).ProjectId);
    }

    [Fact]
    public async Task CanceledWriteLeavesVersionIntactAndHistoricalDayKeepsLastCommittedLayout()
    {
        var store = new Upton.Pdm.Infrastructure.InMemoryWorkshopStore();
        var company = Guid.NewGuid();
        var day = new DateOnly(2026, 12, 12);
        var empty = WorkshopRevision.Empty();
        var first = empty with { BusinessDate = day, Change = empty.Change with { Version = 1 } };
        var second = first with { Change = first.Change with { Version = 2 } };
        var third = first with { BusinessDate = day.AddDays(1), Change = first.Change with { Version = 3 } };
        Assert.True(await store.AppendAsync(company, first, default));
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => store.AppendAsync(company, second, canceled.Token));
        Assert.Equal(1, (await store.LatestAsync(company, null, default))!.Change.Version);
        Assert.True(await store.AppendAsync(company, second, default));
        Assert.True(await store.AppendAsync(company, third, default));
        Assert.Equal(2, (await store.LatestAsync(company, day, default))!.Change.Version);
        Assert.Equal(3, (await store.LatestAsync(company, null, default))!.Change.Version);
        Assert.Null(await store.LatestAsync(Guid.NewGuid(), day, default));
    }

    [Fact]
    public async Task OneVersionWinsConcurrentWritersAndBatchingSavesRequests()
    {
        await using var factory = new PdmApiFactory();
        using var client = Client(factory);
        var board = await Read(client);
        var conflict = Allocate(0, board.Today, "A.0.0");
        var attempts = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => client.PostAsJsonAsync(Path + "/allocations", conflict)));
        Assert.Single(attempts, a => a.StatusCode == HttpStatusCode.OK);
        Assert.Equal(3, attempts.Count(a => a.StatusCode == HttpStatusCode.Conflict));
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync(Path + "/allocations", conflict)).StatusCode);
        var cells = Enumerable.Range(0, 48).Select(i => $"B.{i % 6}.{i / 6}").ToArray();
        var timer = Stopwatch.StartNew();
        long version = 1;
        foreach (var cell in cells)
            version = await Ok(client.PostAsJsonAsync(Path + "/allocations", Allocate(version, board.Today, cell)));
        var singleMs = timer.Elapsed.TotalMilliseconds;
        version = await Ok(client.PostAsJsonAsync(Path + "/release", new WorkshopReleaseInput(version, ProjectId, cells, false)));
        timer.Restart();
        version = await Ok(client.PostAsJsonAsync(Path + "/allocations", Allocate(version, board.Today, cells)));
        var batchMs = timer.Elapsed.TotalMilliseconds;
        timer.Restart();
        var read = await Read(client);
        var readMs = timer.Elapsed.TotalMilliseconds;
        Assert.Equal(49, read.Allocations.Sum(a => a.Cells.Length));
        timer.Restart();
        await Ok(client.PostAsJsonAsync(Path + "/release", new WorkshopReleaseInput(version, ProjectId, cells, false)));
        output.WriteLine($"1200 cells, 48 selected, API in memory warm, 48 requests {singleMs:F2} ms, batch {batchMs:F2} ms, read {readMs:F2} ms, release {timer.Elapsed.TotalMilliseconds:F2} ms");
    }
}
