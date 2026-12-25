using System.Reflection;
using Upton.Pdm.Application;
using Upton.Pdm.Infrastructure;
using static Upton.Pdm.Domain.Tests.ArchiveBatchTests;

namespace Upton.Pdm.Domain.Tests;

public sealed class BomMasterFillTests
{
    [Theory]
    [InlineData(null, null, null, 7)]
    [InlineData("设计名称", null, "得发", 2)]
    [InlineData(null, "MODEL", null, 5)]
    [InlineData(null, null, "其他品牌", 0)]
    [InlineData(null, "OTHER", null, 0)]
    public async Task WorkingBomFillsOnlyMissingFieldsAndNeverChangesRawCad(string? name, string? model, string? brand, int mask)
    {
        const string code = "01020001234";
        const string actor = "admin";
        const UserRole role = UserRole.Administrator;
        var repo = BusinessTestRepository.Create(TimeProvider.System);
        var project = await repo.CreateProjectAsync(new("FILL-" + Guid.NewGuid().ToString("N"), "主档补齐",
            actor, "vault", "release"), actor, default);
        var materials = new InMemoryMaterialRepository(TimeProvider.System);
        var workflow = new PdmWorkflowService(repo, DispatchProxy.Create<IFileStorage, ArchiveBatchReadReuseTests.Files>(),
            null!, TimeProvider.System, materialRepository: materials);
        var session = Guid.NewGuid();
        var doc = await Register(repo, project, code, DocumentKind.Part, session);
        var tree = Node(doc);
        var part = await repo.CheckInVersionAsync(doc.Id, actor, session,
            Commit(project, doc, tree, 'A', false) with { Properties = new Dictionary<string, string?>
            {
                ["全局/物料分类"] = "标准件", ["全局/物料编码"] = code, ["全局/物料名称"] = name,
                ["全局/单位"] = "个", ["全局/型号"] = model, ["全局/品牌"] = brand
            } }, default);
        var root = await Register(repo, project, "ROOT", DocumentKind.Assembly, session);
        await repo.CheckInVersionAsync(root.Id, actor, session, Commit(project, root,
            Node(root) with { Children = [tree with { Revision = part.Version!.Revision }] }, 'B', true)
            with { Properties = new Dictionary<string, string?> { ["全局/物料分类"] = "部件图", ["全局/物料编码"] = "ROOT" } }, default);

        async Task<BomItem> Generate() =>
            Assert.Single((await workflow.GenerateMechanicalBomAsync(project.Id, true, actor, role, default)).StandardItems);
        var original = await Generate();
        Assert.Equal(BomMasterFields.None, original.MasterFilledFields);
        var master = new PdmMaterial(Guid.NewGuid(), code, "端面连接件", MaterialKind.Standard,
            MaterialSupplyMode.Purchase, "001", "MODEL", null, null, "得发", null, null, null, null,
            MaterialApprovalStatus.Approved, actor, DateTimeOffset.UtcNow, "0102", "u9-source", code,
            MaterialSyncStatus.Failed, actor, DateTimeOffset.UtcNow, actor, DateTimeOffset.UtcNow, 1, "0102",
            U9SyncConfirmed: true, SourceSystem: MaterialDataSource.U9C, MasterOwner: MaterialMasterOwner.U9C);
        master = await materials.UpsertU9MaterialAsync(master, default);
        var row = await Generate();
        Assert.Equal((BomMasterFields)mask, row.MasterFilledFields);
        Assert.Equal((mask & 1) != 0 ? master.Name : original.Name, row.Name);
        Assert.Equal((mask & 2) != 0 ? master.Specification : original.Specification, row.Specification);
        Assert.Equal((mask & 4) != 0 ? master.Brand : original.Brand, row.Brand);
        Assert.Equal(original.Id, row.Id);
        Assert.Equal(original.Quantity, row.Quantity);
        if (mask == 0) Assert.Equal("ManualOverrideMismatch", row.ReconciliationStatus);
        Assert.Equal(row.MasterFilledFields, (await Generate()).MasterFilledFields);
        var raw = Assert.Single(await workflow.GetBomSourceDataAsync(project.Id, actor, role, default), x => x.DrawingNumber == code);
        Assert.Equal((original.Name, original.Specification, original.Brand), (raw.Name, raw.Specification, raw.Brand));
        Assert.Equal(BomMasterFields.None, raw.MasterFilledFields);
        Assert.Empty(await repo.ListCadPropertyWritebacksAsync(project.Id, default));
        if (mask != 7) return;
        await workflow.BatchUpdateBomItemsAsync(project.Id, new([row.Id], ["remark"], Remark: "采购备注"), actor, role, default);
        var updated = await Generate();
        Assert.Equal(row.MasterFilledFields, updated.MasterFilledFields);
        Assert.All(await repo.ListCadPropertyWritebacksAsync(project.Id, default), request =>
            Assert.DoesNotContain(request.Properties.Keys, k => k is "物料名称" or "名称" or "型号" or "品牌"));

        master = await materials.UpdateMaterialAsync(master with { Brand = "新品牌" }, master.RowVersion, default);
        Assert.Equal("新品牌", (await Generate()).Brand);
        foreach (var invalid in new[] { master with { IsArchived = true }, master with { U9IsEffective = false },
            master with { Kind = MaterialKind.Electrical }, master with { ApprovalStatus = MaterialApprovalStatus.Draft } })
        {
            master = await materials.UpdateMaterialAsync(invalid, master.RowVersion, default);
            var blocked = await Generate();
            Assert.Equal(BomMasterFields.None, blocked.MasterFilledFields);
            Assert.True(string.IsNullOrWhiteSpace(blocked.Brand));
            Assert.Equal("ManualOverrideMismatch", blocked.ReconciliationStatus);
        }
    }
}
