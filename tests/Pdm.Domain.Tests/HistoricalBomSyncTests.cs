using Upton.Pdm.Application;
using Upton.Pdm.Domain;
using Upton.Pdm.Infrastructure;

namespace Upton.Pdm.Domain.Tests;

public sealed class HistoricalBomSyncTests : IDisposable
{
    private static readonly Guid Company = Guid.Parse("70000000-0000-0000-0000-000000000001");
    private readonly InMemoryPdmRepository repo = BusinessTestRepository.Create(TimeProvider.System);
    private readonly BomHeaderServiceTests.AvailableCodeClient client = new();
    private readonly InMemoryMaterialRepository materials;
    private readonly HistoricalBomService service;
    private readonly Guid id = Guid.NewGuid();

    public HistoricalBomSyncTests()
    {
        materials = new(TimeProvider.System, repo);
        service = new(repo, materials, client, new BomHeaderServiceTests.TestProtector(), TimeProvider.System);
    }
    public void Dispose() => TenantContext.Clear();

    [Fact]
    public void BatchAndFirstReleaseReviewUseTheExistingSensitivePermission()
    {
        var entry = Assert.Single(RolePermissionCatalog.Permissions, p => p.Code == PermissionCodes.HistoricalBomSync);
        Assert.True(entry.Sensitive);
        Assert.Equal("company", entry.Scope);
        Assert.True(FunctionPermissionCatalog.RequiresExplicitGrant(entry.Code));
        Assert.Contains(PermissionCodes.BomEdit, entry.Dependencies);
        foreach (var suffix in new[] { "targets", "preview", "confirm", "jobs", "jobs/latest", "jobs/{id}",
            "jobs/{id}/pause", "jobs/{id}/resume", "jobs/{id}/retry", "protection/preview", "protection/confirm" })
            Assert.Contains(new FunctionRoute("POST", "/api/materials/bom-headers/history/" + suffix), entry.Routes);
    }

    private static U9ItemReference Item(string code, string name, string spec = "P701791", bool active = true) =>
        new(code,code,name,spec,code[..4],U9UnitCode:"001")
        { CreationAttributes = new Dictionary<string,string?> { ["Effective.IsEffective"] = active.ToString() } };

    private async Task Prepare(bool parent = false)
    {
        var org = (await ((IPdmRepository)repo).ListActiveProjectOrganizationsAsync(default)).Single(x => x.Id == Company);
        var project = new Project(id,"P701791","设备","admin","V","R",true)
            { OrganizationId = Company, RootProjectId = id, BomItemCategoryCode = "0302", ResponsibleUsers = ["admin"] };
        var projects = new List<Project> { project };
        if (parent) projects.Add(project with { Id = Guid.NewGuid(), Code = "P701791-1", ParentProjectId = id });
        await repo.ImportHistoricalProjectsAsync(projects,org,false,default);
        await materials.SaveIntegrationConfigurationAsync(new("http://u9.example.test/U9", "01", "7", "pdm", "PDM", "protected:test-secret",
            U9MaterialContract.CreatePath, U9MaterialContract.QueryPath, false, "admin", DateTimeOffset.UtcNow,
            UnitCodeMappings:new Dictionary<string,string>()), default);
        client.History = new([Item("03020004716","设备"),Item("02010007092","机械外购件合集"),
            Item("02010007489","非标机加件合集"),Item("02010007494","电气外购件合集")],
            new[] {"02010007092","02010007489","02010007494"}.Select(code => new HistoricalBomEdge("03020004716","A1",code,true)).ToArray());
    }

    private Task<HistoricalBomRow[]> Run(string? stamp = null) => service.RunAsync(new(Company,[new(id, stamp)]),stamp != null,"admin",UserRole.Administrator,default);

    [Theory]
    [InlineData(false,4)]
    [InlineData(true,1)]
    public async Task PreviewConfirmAndRepeat(bool parent, int count)
    {
        TenantContext.Set(new(Guid.NewGuid(), Company, Company, "admin", "Administrator", false, new HashSet<string>()));
        await Prepare(parent);
        var list = await service.TargetsAsync(Company,id,"admin",UserRole.Administrator,default);
        Assert.Equal(parent ? 2 : 1, list.Length);
        Assert.Equal(parent, list[0].HasChildren);
        Assert.Equal("设备", list[0].Name);
        if (parent) Assert.Equal(id, list[1].ParentProjectId);
        var result = Assert.Single(await Run());
        Assert.True(result.State == "ready",result.Message);
        Assert.Empty(await repo.ListProjectBomHeaderBindingsAsync(id,default));
        Assert.Equal(count,Assert.Single(await Run(result.Stamp)).Count);
        Assert.Equal(count,(await repo.ListProjectBomHeaderBindingsAsync(id,default)).Count);
        Assert.Equal("same",Assert.Single(await Run(result.Stamp)).State);
        Assert.Empty(await materials.ListMaterialCodeApplicationsAsync(id,null,default));
        Assert.Single(await repo.ListProjectAuditAsync(id,500,default),a => a.Action=="bom.header.history.sync");
    }

    [Fact]
    public async Task AmbiguousDisabledMissingAndStaleNeverBind()
    {
        TenantContext.Set(new(Guid.NewGuid(), Company, Company, "admin", "Administrator", false, new HashSet<string>()));
        await Prepare();
        var before = Assert.Single(await Run());
        var original = client.History;
        foreach(var changed in new[] {
            original with { Items = [..original.Items, Item("03029999999","重复主件")] },
            original with { Items = [..original.Items.Skip(1),Item("03020004716","已停用",active:false)] },
            original with { Edges = [..original.Edges.Skip(1)] },
            original with { Edges = original.Edges.Select(e=>e with { Approved=false }).ToArray() }
        })
        {
            client.History = changed;
            Assert.Equal("conflict",Assert.Single(await Run()).State);
            await Assert.ThrowsAsync<PdmConflictException>(()=>Run(before.Stamp));
        }
        client.History = original with { Items = [..original.Items.Skip(1),Item("03020004716","名称已更新")] };
        await Assert.ThrowsAsync<PdmConflictException>(()=>Run(before.Stamp));
        Assert.Empty(await repo.ListProjectBomHeaderBindingsAsync(id,default));
    }

    [Fact]
    public async Task RechecksCompanyProjectAndRevocation()
    {
        TenantContext.Set(new(Guid.NewGuid(), Company, Company, "admin", "Administrator", false, new HashSet<string>()));
        await Prepare();
        var initial = await repo.GetAuthorizationSettingsAsync(default);
        Assert.Equal("Administrator",Assert.Single(initial.Templates,t=>t.Grants.Any(g=>g.Permission==PermissionCodes.HistoricalBomSync)).RoleCode);
        var stamp = Assert.Single(await Run()).Stamp;
        await Assert.ThrowsAsync<UnauthorizedAccessException>(()=>service.TargetsAsync(Guid.NewGuid(),id,"admin",UserRole.Administrator,default));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(()=>service.RunAsync(new(Company,[new(Guid.NewGuid())]),false,"admin",UserRole.Administrator,default));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(()=>service.TargetsAsync(Company,null,"engineer",UserRole.Engineer,default));
        var revoked = await repo.SaveAuthorizationSettingsAsync(initial with
        {
            Templates = initial.Templates.Select(t=>t with {Grants=t.Grants.Where(g=>g.Permission!=PermissionCodes.HistoricalBomSync).ToArray()}).ToArray()
        },initial.Revision,default);
        Assert.Same(revoked,AuthorizationMigration.EnableHistoricalBomSyncDefaults(revoked));
        var stale = TenantContext.Current! with
        {
            Authorization = initial,
            Permissions = new HashSet<string> { PermissionCodes.HistoricalBomSync, PermissionCodes.MaterialView,
                PermissionCodes.ProjectView, PermissionCodes.ProjectContentView, PermissionCodes.BomEdit }
        };
        TenantContext.Set(stale);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(()=>Run(stamp));
        Assert.Same(stale, TenantContext.Current);
        Assert.Empty(await repo.ListProjectBomHeaderBindingsAsync(id, default));
    }

    [Fact]
    public async Task PartialRequiresExplicitSelectionAndMissingKindsStayUnbound()
    {
        SetCompany();
        await Prepare();
        client.History = new(client.History.Items.Take(2).ToArray(), client.History.Edges.Take(1).ToArray());
        var row = Assert.Single(await Run());
        Assert.Equal("partial", row.State);
        Assert.Equal(new[] { "NonStandard", "Electrical" }, row.MissingKinds);
        Assert.Equal(2, row.Count);
        Assert.Empty(await repo.ListProjectBomHeaderBindingsAsync(id, default));
        await Assert.ThrowsAsync<PdmRuleException>(() =>
            service.RunAsync(new(Company, [new(id)]), true, "admin", UserRole.Administrator, default));
        Assert.Equal("done", Assert.Single(await Run(row.Stamp)).State);
        Assert.Equal("same", Assert.Single(await Run()).State);
        Assert.Equal(2, (await repo.ListProjectBomHeaderBindingsAsync(id, default)).Count);
        Assert.Empty(await materials.ListMaterialCodeApplicationsAsync(id, null, default));
    }

    [Fact]
    public async Task CandidateMustBeReviewedAgainAndMustBeAttachedToTheApprovedMaster()
    {
        SetCompany();
        await Prepare();
        var source = client.History;
        client.History = source with { Items = [..source.Items, Item("02019999999", "标准件BOM")] };
        var conflict = Assert.Single(await Run());
        Assert.Equal("conflict", conflict.State);
        Assert.Equal(new[] { "02010007092", "02019999999" }, conflict.Candidates["Standard"]);
        Assert.Null(conflict.Stamp);
        var selected = new Dictionary<string,string> { ["Standard"] = "02010007092" };
        var invalid = new Dictionary<string,string> { ["Standard"] = "02019999999" };
        Assert.Equal("conflict", (await Choose(invalid)).State);
        var row = await Choose(selected);
        Assert.Equal("ready", row.State);
        Assert.Equal("02010007092",row.Codes["Standard"]);
        Assert.Empty(await repo.ListProjectBomHeaderBindingsAsync(id, default));
        await Assert.ThrowsAsync<PdmConflictException>(() => Choose(invalid, row.Stamp));
        await Assert.ThrowsAsync<PdmConflictException>(() => Run(row.Stamp));
        client.History = client.History with { Edges = [..source.Edges, new("03020004716","A1","02019999999",true)] };
        Assert.Equal("conflict", (await Choose(selected)).State);
        client.History = client.History with { Edges = source.Edges };
        Assert.Equal("done", (await Choose(selected, row.Stamp)).State);
        Assert.Equal("same", (await Choose(selected, row.Stamp)).State);
        Assert.Equal("same", Assert.Single(await Run()).State);
        Assert.Equal(4, (await repo.ListProjectBomHeaderBindingsAsync(id, default)).Count);
    }

    [Fact]
    public async Task TwoValidMastersNeedAChoiceAndStampBindsTheSelectedMaster()
    {
        SetCompany();
        await Prepare();
        var source = client.History;
        client.History = new([..source.Items, Item("03020077777", "另一设备")],
            [..source.Edges, ..source.Edges.Select(e => e with { Master = "03020077777", BomId = "other" })]);
        var unresolved = Assert.Single(await Run());
        Assert.Equal(2, unresolved.Candidates["Master"].Length);
        var first = await Choose(new() { ["Master"] = "03020004716" });
        var other = await Choose(new() { ["Master"] = "03020077777" });
        Assert.Equal("ready",first.State);
        Assert.Equal("ready",other.State);
        Assert.NotEqual(first.Stamp,other.Stamp);
        await Assert.ThrowsAsync<PdmConflictException>(() => Choose(new() { ["Master"] = "03020077777" }, first.Stamp));
        Assert.Equal("conflict", (await Choose(new() { ["Master"] = "03020004716", ["Unknown"] = "1" })).State);
        Assert.Empty(await repo.ListProjectBomHeaderBindingsAsync(id, default));
    }

    [Fact]
    public async Task MissingIsDistinctFromOrphanedOrMismatchedHeaders()
    {
        SetCompany();
        await Prepare();
        var source = client.History;
        client.History = new([], []);
        Assert.Equal("missing", Assert.Single(await Run()).State);
        client.History = new(source.Items.Skip(1).ToArray(), []);
        Assert.Equal("conflict", Assert.Single(await Run()).State);
        client.History = source with { Items = [..source.Items,Item("02010001002","未知合集")] };
        Assert.Equal("conflict", Assert.Single(await Run()).State);
        client.History = source with { Edges = [..source.Edges,new("03020004716","A1","02010001999",true)] };
        Assert.Equal("conflict", Assert.Single(await Run()).State);
        client.History = source;
        await Run(Assert.Single(await Run()).Stamp);
        client.History = new([..source.Items.Skip(1), Item("03020088888","其他主料号")],
            source.Edges.Select(e => e with { Master = "03020088888" }).ToArray());
        Assert.Equal("conflict", Assert.Single(await Run()).State);
        Assert.Equal(4,(await repo.ListProjectBomHeaderBindingsAsync(id, default)).Count);
    }

    private void SetCompany() =>
        TenantContext.Set(new(Guid.NewGuid(), Company, Company, "admin", "Administrator", false, new HashSet<string>()));

    private async Task<HistoricalBomRow> Choose(Dictionary<string, string> choices, string? stamp = null) =>
        Assert.Single(await service.RunAsync(new(Company, [new(id, stamp, choices)]), stamp is not null, "admin", UserRole.Administrator, default));
}
