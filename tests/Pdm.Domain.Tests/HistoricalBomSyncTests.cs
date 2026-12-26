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
        await Assert.ThrowsAsync<UnauthorizedAccessException>(()=>Run(stamp));
    }
}
