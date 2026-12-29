using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;
using Upton.Pdm.Infrastructure;
using Xunit.Abstractions;

namespace Upton.Pdm.Domain.Tests;

[Collection("BomHeader automatic queue")]
public sealed class BomHeaderNameTests : IDisposable
{
    private static readonly Guid Company = Guid.Parse("70000000-0000-0000-0000-000000000001");
    private const string Name = "L0071设备兼容L0061工装项目";
    private const UserRole Admin = UserRole.Administrator;
    private readonly InMemoryPdmRepository repo = BusinessTestRepository.Create(TimeProvider.System);
    private readonly InMemoryMaterialRepository materials;
    private readonly BomHeaderService headers;
    private readonly MaterialService service;
    private readonly BomHeaderServiceTests.AvailableCodeClient source = new();
    private readonly BomHeaderServiceTests.TestProtector protector = new();

    private readonly ITestOutputHelper output;

    public BomHeaderNameTests(ITestOutputHelper output)
    {
        this.output = output;
        TenantContext.Set(new(Guid.NewGuid(), Company, Company, "admin", "Administrator", false, new HashSet<string>()));
        var time = TimeProvider.System;
        materials = new(time, repo);
        service = new(materials, repo, protector, source, time);
        headers = new(repo, materials, service, new(materials, repo, time), time);
    }
    public void Dispose() => TenantContext.Clear();

    private async Task<Project[]> Projects(int children)
    {
        var org = (await ((IPdmRepository)repo).ListActiveProjectOrganizationsAsync(default)).Single(o => o.Id == Company);
        var id = Guid.NewGuid();
        var project = new Project(id, "P702252", Name, "admin", "V", "R", true)
        {
            OrganizationId = Company, RootProjectId = id, BomItemCategoryCode = children == 0 ? "0302" : "0301",
            ResponsibleUsers = ["admin"], ProjectAlias = "别名不能代替品名"
        };
        var family = new[] { project }.Concat(Enumerable.Range(1, children).Select(n => project with
        {
            Id = Guid.NewGuid(), Code = $"{project.Code}-{n}", ParentProjectId = id, ChildSequence = n,
            Name = n == 1 ? Name : "同名子项目", BomItemCategoryCode = "0302"
        })).ToArray();
        await repo.ImportHistoricalProjectsAsync(family, org, false, default);
        await materials.SaveIntegrationConfigurationAsync(new("http://u9.invalid/U9", "01", "7", "pdm", "PDM",
            protector.Protect("test"), U9MaterialContract.CreatePath, U9MaterialContract.QueryPath, true, "admin",
            DateTimeOffset.UtcNow, UnitCodeMappings: new Dictionary<string, string>()), default);
        return family;
    }

    [Theory]
    [InlineData(0)]
    [InlineData(14)]
    public async Task MasterAndReleasedCollectionsKeepTheirOwnProjectInPlmAndU9(int children)
    {
        var projects = await Projects(children);
        var clock = Stopwatch.StartNew();
        var result = await headers.ApplyMasterAsync(projects[0].Id, children > 0, "admin", Admin, default);
        var apply = clock.Elapsed.TotalMilliseconds;
        Assert.Equal(projects.Length, result.Items.Count);
        Assert.All(result.Items, item => Assert.Equal("Queued", item.Status));
        Assert.True(await headers.ProcessAutomaticQueueAsync(default));
        var approved = clock.Elapsed.TotalMilliseconds;
        foreach (var project in projects.TakeLast(2))
            foreach (var kind in new[] { ProjectBomHeaderKind.Standard, ProjectBomHeaderKind.NonStandard, ProjectBomHeaderKind.Electrical })
                Assert.Equal(1, (await headers.EnsureApplicationsAfterBomApprovalAsync(project.Id, kind, "admin", default)).GeneratedCount);
        var release = clock.Elapsed.TotalMilliseconds;
        Assert.True(await headers.ProcessAutomaticQueueAsync(default));
        var total = clock.Elapsed.TotalMilliseconds;
        var tasks = (await materials.ListSyncTasksAsync(default)).ToDictionary(task => task.MaterialId);
        output.WriteLine($"projects={projects.Length} tasks={tasks.Count} bytes={tasks.Values.Sum(t => Encoding.UTF8.GetByteCount(t.PayloadJson))} checks={source.ReferenceQueryCount} apply={apply:F2} approval={approved-apply:F2} release={release-approved:F2} releaseApproval={total-release:F2} ms total={total:F2}");
        Assert.Equal(projects.Length + Math.Min(2, projects.Length) * 3, tasks.Count);
        var applications = await materials.ListMaterialCodeApplicationsAsync(null, null, default);
        Assert.Equal(tasks.Count, applications.Count);
        foreach (var application in applications)
        {
            var owner = projects.Single(p => p.Id == application.ProjectId);
            var label = application.BomHeaderKind switch
            {
                ProjectBomHeaderKind.Master => "项目主BOM",
                ProjectBomHeaderKind.Standard => "标准件BOM",
                ProjectBomHeaderKind.NonStandard => "非标件BOM",
                ProjectBomHeaderKind.Electrical => "电气件BOM",
                _ => throw new InvalidOperationException()
            };
            var master = application.BomHeaderKind == ProjectBomHeaderKind.Master;
            var expected = master ? owner.Name : label;
            var task = tasks[application.MaterialId!.Value];
            using var json = JsonDocument.Parse(task.PayloadJson);
            var row = json.RootElement[0];
            Assert.Equal(MaterialCodeApplicationStatus.Approved, application.Status);
            Assert.Equal(expected, application.ApplicationName);
            Assert.Equal(expected, task.MaterialName);
            Assert.Equal(owner.Code, task.Specification);
            Assert.Equal(expected, row.GetProperty("Name").GetString());
            Assert.Equal(owner.Code, row.GetProperty("SPECS").GetString());
            Assert.Equal($"{owner.Name} · {label}", row.GetProperty("Description").GetString());
            Assert.Equal(master ? owner.BomItemCategoryCode : "0201", row.GetProperty("MainItemCategory").GetProperty("Code").GetString());
            Assert.Equal(master ? 10 : 6, row.GetProperty("ItemFormAttribute").GetInt32());
            var remote = new BomHeaderServiceTests.ApprovalAutomationClient();
            var integration = new U9MaterialIntegrationService(materials, repo, protector, remote, TimeProvider.System);
            var saved = (await integration.ExecuteApprovedTaskAsync(task.Id, "admin", default)).Material;
            Assert.True(saved.U9SyncConfirmed);
            Assert.Equal(expected, saved.Name);
            Assert.Equal(owner.Code, saved.Specification);
            Assert.Equal(1, remote.ItemWriteCount);
        }
        var repeat = await headers.ApplyMasterAsync(projects[0].Id, true, "admin", Admin, default);
        Assert.All(repeat.Items, item => Assert.Equal("Existing", item.Status));
        Assert.Equal(0, (await headers.EnsureApplicationsAfterBomApprovalAsync(projects[^1].Id, ProjectBomHeaderKind.Electrical, "admin", default)).GeneratedCount);
        Assert.Equal(tasks.Count, (await materials.ListSyncTasksAsync(default)).Count);
        Assert.Equal(tasks.Count, (await materials.ListMaterialCodeApplicationsAsync(null, null, default)).Count);
    }

    [Fact]
    public async Task SameProjectAndKindBlocksNewNumbersEvenWithAnOlderName()
    {
        var project = Assert.Single(await Projects(0));
        await service.CreateApplicationDraftAsync(new(null, "设备旧名称", MaterialKind.Product, MaterialSupplyMode.Manufacture,
            "001", project.Code, null, null, null, null, null, null, CategoryCode: "0302"), "admin", Admin, default);
        var attempt = Assert.Single((await headers.ApplyMasterAsync(project.Id, false, "admin", Admin, default)).Items);
        Assert.Equal("Failed", attempt.Status);
        Assert.Contains("已有料品", attempt.Message);
        Assert.Empty(await materials.ListMaterialCodeApplicationsAsync(project.Id, null, default));
        Assert.Empty(await repo.ListProjectBomHeaderBindingsAsync(project.Id, default));
        Assert.Empty(await materials.ListSyncTasksAsync(default));
    }

    [Theory]
    [InlineData("机械外购件合集", ProjectBomHeaderKind.Standard)]
    [InlineData("P702252 非标件BOM", ProjectBomHeaderKind.NonStandard)]
    [InlineData("电气件BOM", ProjectBomHeaderKind.Electrical)]
    public async Task OnlyDuplicateCollectionIsBlocked(string name, ProjectBomHeaderKind kind)
    {
        var project = Assert.Single(await Projects(0));
        await service.CreateApplicationDraftAsync(new(null, name, MaterialKind.Product, MaterialSupplyMode.Manufacture,
            "001", project.Code, null, null, null, null, null, null, CategoryCode: "0201"), "admin", Admin, default);
        var other = kind == ProjectBomHeaderKind.Standard ? ProjectBomHeaderKind.Electrical : ProjectBomHeaderKind.Standard;
        Assert.Equal(2, (await headers.EnsureApplicationsAfterBomApprovalAsync(project.Id, other, "admin", default)).GeneratedCount);
        await Assert.ThrowsAsync<PdmConflictException>(() =>
            headers.EnsureApplicationsAfterBomApprovalAsync(project.Id, kind, "admin", default));
        Assert.DoesNotContain(await repo.ListProjectBomHeaderBindingsAsync(project.Id, default), b => b.Kind == kind);
        Assert.True(await headers.ProcessAutomaticQueueAsync(default));
        Assert.Equal(2, (await materials.ListSyncTasksAsync(default)).Count);
    }

    [Fact]
    public async Task OrdinaryProductsStillUseConfiguredDuplicateRules()
    {
        await Projects(0);
        var product = new SaveMaterialCommand(null, "普通产品", MaterialKind.Product, MaterialSupplyMode.Manufacture,
            "001", "型号甲", null, null, null, null, null, null, CategoryCode: "0302");
        await service.CreateApplicationDraftAsync(product, "admin", Admin, default);
        await Assert.ThrowsAsync<PdmConflictException>(() =>
            service.CreateApplicationDraftAsync(product with { Specification = "型号乙" }, "admin", Admin, default));
        await materials.SaveMaterialDuplicateRulesAsync([new("0302", ["Specification", "Brand"])], DateTimeOffset.UtcNow, default);
        await Assert.ThrowsAsync<PdmRuleException>(() =>
            service.CreateApplicationDraftAsync(product with { Name = "缺少品牌" }, "admin", Admin, default));
        var project = (await repo.ListProjectsAsync(default)).Single(p => p.Code == "P702252");
        Assert.Equal("Queued", Assert.Single((await headers.ApplyMasterAsync(project.Id, false, "admin", Admin, default)).Items).Status);
        Assert.True(await headers.ProcessAutomaticQueueAsync(default));
        Assert.Equal(Name, Assert.Single(await materials.ListSyncTasksAsync(default)).MaterialName);
    }

    [Fact]
    public async Task ExistingMasterCorrectionCreatesAnUpdateForTheSameItem()
    {
        var project = Assert.Single(await Projects(0));
        const string code = "03021000001";
        var seed = await BomHeaderServiceTests.AddMaterial(materials, MaterialKind.Product, MaterialApprovalStatus.Approved,
            "0302", "03021000002");
        var old = seed with
        {
            Id = Guid.NewGuid(), MaterialCode = code, U9ItemCode = code, U9ItemId = "existing-master",
            U9SyncConfirmed = true, SyncStatus = MaterialSyncStatus.Succeeded,
            Name = $"{project.Code} 项目主BOM", Remark = $"{project.Name} · 项目主BOM"
        };
        var category = (await materials.FindCategoryAsync("0302", default))!;
        await materials.CreateMaterialAsync(old, category, default);
        var binding = await repo.SaveProjectBomHeaderBindingAsync(project.Id, ProjectBomHeaderKind.Master, old.Id, 0, "admin", default);
        var changed = await service.ChangeApprovedAsync(old.Id, new(code, project.Name, old.Kind, old.SupplyMode, old.UnitCode,
            project.Code, old.Material, old.Remark, old.Brand, old.SurfaceTreatment, old.Weight, old.WeightUnit,
            old.RowVersion, old.CategoryCode), "admin", Admin, default);

        var task = Assert.IsType<MaterialSyncTask>(changed.Task);
        Assert.Equal(MaterialSyncOperation.Update, task.Operation);
        Assert.Equal(MaterialSyncStatus.PreviewReady, task.Status);
        Assert.Equal(old.Id, changed.Material.Id);
        Assert.Equal(code, changed.Material.MaterialCode);
        Assert.Equal(old.U9ItemId, changed.Material.U9ItemId);
        using var request = JsonDocument.Parse(task.PayloadJson);
        var updates = request.RootElement[0].GetProperty("Attributes").EnumerateArray()
            .ToDictionary(entry => entry.GetProperty("AttributeName").GetString()!, entry => entry.GetProperty("AttributeValue").GetString());
        Assert.Equal(new[] { "Name", "SPECS" }, updates.Keys.Order());
        Assert.Equal(project.Name, updates["Name"]);
        Assert.Equal(project.Code, updates["SPECS"]);
        Assert.Equal(binding, Assert.Single(await repo.ListProjectBomHeaderBindingsAsync(project.Id, default)));
        Assert.Empty(await materials.ListMaterialCodeApplicationsAsync(project.Id, null, default));
    }
}
