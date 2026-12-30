using Upton.Pdm.Application;
using Upton.Pdm.Domain;
using Upton.Pdm.Infrastructure;

namespace Upton.Pdm.Domain.Tests;

public sealed partial class HistoricalBomProtectionTests
{
    private async Task<(HistoricalDetailService Service, Project Project, HistoryDetailRequest Request)> PrepareDetails(BomKind kind)
    {
        var project = (await Seed()).Single();
        source.History = new([Item("03020004716", "气检机"), Item("02010007092", kind switch {
            BomKind.Standard => "机械外购件合集", BomKind.NonStandard => "非标机加件合集", _ => "电气件BOM" })],
            [new("03020004716", "1", "02010007092", true)]);
        var now = DateTimeOffset.UtcNow;
        var material = new PdmMaterial(Guid.NewGuid(), "01010000123", "气缸", MaterialKind.Standard, MaterialSupplyMode.Purchase,
            "001", "D20", null, null, null, null, null, null, null, MaterialApprovalStatus.Approved, "admin", now,
            "0101", "part-1", "01010000123", MaterialSyncStatus.Succeeded, "admin", now, "admin", now, 1,
            "0101", U9SyncConfirmed: true, SourceSystem: MaterialDataSource.U9C) { U9IsEffective = true };
        await materials.UpsertU9MaterialAsync(material, default);
        return (new(repo, materials, sync, guard, remote, source, TimeProvider.System), project with { Quantity = 3 }, new(Company, id, [kind]));
    }

    private static HistoryDetailRequest Choose(HistoryDetailRequest request, HistoryDetailPreview view) =>
        request with { Choices = [new(view.Kind, view.Stamp!, view.Rows.Where(row => row.Action == "新增").Select(row => row.Code).ToArray())] };

    [Theory]
    [InlineData(BomKind.Standard)]
    [InlineData(BomKind.NonStandard)]
    [InlineData(BomKind.Electrical)]
    public async Task DetailsAreTotalsAndOnlyAdditionalDemandIsPurchased(BomKind kind)
    {
        var (service, project, request) = await PrepareDetails(kind);
        Assert.Single(await service.TargetsAsync(Company, id, "admin", Admin, default));
        var view = Assert.Single(await service.RunAsync(request, "admin", Admin, false, default));
        Assert.Null(view.Issue);
        var previewRow = Assert.Single(view.Rows);
        Assert.Equal("新增", previewRow.Action);
        Assert.DoesNotContain("图纸", previewRow.Message);
        Assert.Empty(await repo.GetBomAsync(id, kind, default));
        var confirm = Choose(request, view);
        var result = Assert.Single(await service.RunAsync(confirm, "admin", Admin, true, default));
        Assert.NotNull(result.LastBatchId);
        await Assert.ThrowsAsync<PdmConflictException>(() => service.RunAsync(confirm, "admin", Admin, true, default));
        var row = Assert.Single(await repo.GetBomAsync(id, kind, default));
        Assert.Equal(2, row.TotalDemand(3));
        Assert.Equal(2, row.HistoricalOrigin!.Total);
        Assert.Null(row.SourceDocumentId);
        Assert.Null(row.SourceConfiguration);
        Assert.Null(row.SourceInstancePath);
        Assert.Empty(row.Files ?? []);
        Assert.True(HistoricalDetailService.IsUnpublishedRecord(row));
        Assert.False(HistoricalDetailService.IsUnpublishedRecord(row with { IsPublishedInBom = true }));
        Assert.True(HistoricalDetailService.Unchanged(row));
        Assert.Empty(UnreleasedMaterials.Compare(project, kind, [row], [], [], new(2026,12,30), false));
        var updated = row with { Quantity = 5 };
        Assert.Equal(3, Assert.Single(UnreleasedMaterials.Compare(project, kind, [updated], [], [], new(2026,12,30), false)).Remaining);
        var package = Package() with { WholeSetMultiplier = 3,
            Scope = kind switch { BomKind.Standard => ReleaseScope.StandardFormal, BomKind.Electrical => ReleaseScope.ElectricalFormal, _ => ReleaseScope.NonStandardWithDrawing },
            StandardBomSnapshot = kind == BomKind.Standard ? [updated] : [],
            NonStandardBomSnapshot = kind == BomKind.NonStandard ? [updated] : [],
            ElectricalBomSnapshot = kind == BomKind.Electrical ? [updated] : [] };
        Assert.Equal(5, package.DemandQuantity(updated));
        Assert.Equal(3, Assert.Single(ReleaseQuantityComparison.Build(package, kind, [])).NewDemand);
        Assert.Equal(3, Assert.Single(BomReleaseAggregation.BuildForHistory(package, []).PurchaseDemand).Quantity);
        Assert.Empty(await repo.ListProjectBomHeaderBindingsAsync(id, default));
        Assert.Empty(await repo.ListReleasePackagesAsync(id, default));
        Assert.Equal(0, remote.BomWriteCount);
        await repo.ReplaceBomAsync(id, kind, [updated], default);
        var repeated = Assert.Single(await service.RunAsync(request, "admin", Admin, false, default));
        Assert.Equal("保留", Assert.Single(repeated.Rows).Action);
        await Assert.ThrowsAsync<PdmConflictException>(() => service.UndoAsync(request with { BatchId = result.LastBatchId }, "admin", Admin, default));
    }

    [Fact]
    public async Task DetailUndoAndRevocationProtectTheEntireProject()
    {
        var (service, _, request) = await PrepareDetails(BomKind.Standard);
        Assert.False(new HistoryDetailSchedule().Ready);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.TargetsAsync(Guid.NewGuid(), id, "admin", Admin, default));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.RunAsync(request with { CompanyId = Guid.NewGuid() }, "admin", Admin, false, default));
        var input = Choose(request, (await service.RunAsync(request, "admin", Admin, false, default)).Single());
        var result = Assert.Single(await service.RunAsync(input, "admin", Admin, true, default));
        await service.UndoAsync(request with { BatchId = result.LastBatchId }, "admin", Admin, default);
        Assert.Empty(await repo.GetBomAsync(id, BomKind.Standard, default));
        var fresh = Choose(request, (await service.RunAsync(request, "admin", Admin, false, default)).Single());
        await PermissionTestUsers.Revoke(repo, "Administrator", PermissionCodes.HistoricalBomDetail);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.RunAsync(fresh, "admin", Admin, true, default));
        Assert.Empty(await repo.GetBomAsync(id, BomKind.Standard, default));
    }

    [Theory]
    [InlineData("manual")]
    [InlineData("check")]
    [InlineData("auto")]
    public async Task DetailWorkerRequiresOptInAndRespectsManualPause(string mode)
    {
        var (service, _, request) = await PrepareDetails(BomKind.Standard);
        var user = (await repo.FindUserAsync("admin", default))!;
        Task<CurrentTenant> Resolve(UserAccount account, Guid company, CancellationToken ct) =>
            Task.FromResult(new CurrentTenant(account.Id, company, Company, account.Username, account.EffectiveRoleCode, false, new HashSet<string>()));
        TenantContext.Set(await Resolve(user, Company, default));
        var worker = new HistoricalBomJobs(repo, sync, TimeProvider.System, service, new());
        Assert.False(await worker.ProcessNextAsync(Resolve, default));
        if (mode == "manual")
        {
            var view = Assert.Single(await service.RunAsync(request, "admin", Admin, false, default));
            var queued = await worker.StartDetailsAsync(Company, [Choose(request, view)], default);
            Assert.Equal("paused", (await worker.DetailProgressAsync(Company, queued.Id, "pause", default))!.Status);
            Assert.False(await worker.ProcessNextAsync(Resolve, default));
            Assert.Equal("queued", (await worker.DetailProgressAsync(Company, queued.Id, "resume", default))!.Status);
        }
        else
        {
            worker = new HistoricalBomJobs(repo, sync, TimeProvider.System, service, new HistoryDetailSchedule
            {
                Enabled = true, CheckOnly = mode == "check", ActorId = user.Id, Actor = user.Username, CompanyId = Company, Projects = [id]
            });
            Assert.True(await worker.ProcessNextAsync(Resolve, default));
        }
        Assert.Empty(await repo.GetBomAsync(id, BomKind.Standard, default));
        Assert.True(await worker.ProcessNextAsync(Resolve, default));
        var result = await worker.DetailProgressAsync(Company, null, null, default);
        Assert.Equal("completed", result!.Status);
        var saved = await repo.GetBomAsync(id, BomKind.Standard, default);
        if (mode == "check") Assert.Empty(saved);
        else
        {
            var local = Assert.Single(saved) with { Quantity = 7 };
            await repo.ReplaceBomAsync(id, BomKind.Standard, [local], default);
            Assert.Empty(await service.RunAsync(request, "admin", Admin, true, default, automatic: true));
            Assert.Equal(7, Assert.Single(await repo.GetBomAsync(id, BomKind.Standard, default)).Quantity);
        }
        Assert.False(await worker.ProcessNextAsync(Resolve, default));
        Assert.Equal(0, remote.BomWriteCount);
    }

    [Fact]
    public async Task DetailDefaultsAreAppliedOnlyOnceAndOnlyToAdministrator()
    {
        var settings = await repo.GetAuthorizationSettingsAsync(default);
        var upgrade = AuthorizationMigration.EnableHistoricalBomDetailDefaults(settings with
        {
            HistoricalBomDetailDefaultsApplied = false,
            Templates = settings.Templates.Select(t => t with
                { Grants = t.Grants.Where(g => g.Permission != PermissionCodes.HistoricalBomDetail).ToArray() }).ToArray()
        });
        var role = Assert.Single(upgrade.Templates, t => t.Grants.Any(g => g.Permission == PermissionCodes.HistoricalBomDetail));
        Assert.Equal("Administrator", role.RoleCode);
        Assert.True(upgrade.HistoricalBomDetailDefaultsApplied);
        await PermissionTestUsers.Revoke(repo, "Administrator", PermissionCodes.HistoricalBomDetail);
        var revoked = await repo.GetAuthorizationSettingsAsync(default);
        Assert.True(revoked.HistoricalBomDetailDefaultsApplied);
        Assert.DoesNotContain(AuthorizationMigration.EnableHistoricalBomDetailDefaults(revoked).Templates
            .Single(t => t.RoleCode == "Administrator").Grants, g => g.Permission == PermissionCodes.HistoricalBomDetail);
    }


    [Theory]
    [InlineData(BomKind.Standard, true, false, "已归档")]
    [InlineData(BomKind.NonStandard, false, true, "虚拟件")]
    [InlineData(BomKind.Electrical, true, true, "已归档、虚拟件")]
    public async Task HistoricalRestrictionsStayOnSourceSummaryAndDraft(BomKind kind, bool archived, bool phantom, string label)
    {
        var (service, _, request) = await PrepareDetails(kind);
        var old = Choose(request, Assert.Single(await service.RunAsync(request, "admin", Admin, false, default)));
        var master = Assert.Single(await materials.FindMaterialsByCodesAsync(["01010000123"], default));
        if (archived) master = await materials.ArchiveMaterialAsync(master.Id, master.RowVersion, "admin", DateTimeOffset.UtcNow, default);
        var bom = remote.RootBom!;
        var first = Assert.Single(bom.Components);
        if (phantom)
            remote.RootBom = bom with { Components = [first, first with { Sequence = 20, UsageQty = 7, IsPhantomPart = true }] };
        await Assert.ThrowsAsync<PdmConflictException>(() => service.RunAsync(old, "admin", Admin, true, default));
        Assert.Empty(await repo.GetBomAsync(id, kind, default));
        var view = Assert.Single(await service.RunAsync(request, "admin", Admin, false, default));
        var info = Assert.Single(view.Rows);
        Assert.Equal(label, info.HistoricalRestrictionLabel);
        Assert.Contains("禁止采购和正式发布", info.Message);
        var saved = Assert.Single(await service.RunAsync(Choose(request, view), "admin", Admin, true, default));
        var row = Assert.Single(await repo.GetBomAsync(id, kind, default));
        var summary = Assert.Single(BomSummaryProjection.Group([row]));
        var draft = await ((IPdmRepository)repo).FindLatestBomVersionAsync(id, kind, BomVersionState.Draft, default);
        foreach (var entry in new[] { row, summary, Assert.Single(draft!.Items) })
        {
            Assert.Equal(phantom ? 9m : 2m, entry.TotalDemand(12));
            Assert.Equal(label, entry.HistoricalRestrictionLabel);
            Assert.True(entry.IsHistoricalRestricted);
            Assert.Equal(archived, entry.HistoricalOrigin!.IsArchived);
            Assert.Equal(phantom, entry.HistoricalOrigin.IsPhantomPart);
            Assert.Equal(phantom ? 2 : 1, System.Text.Json.JsonDocument.Parse(entry.HistoricalOrigin.SourceRows).RootElement.GetArrayLength());
        }
        var repeated = Assert.Single(await service.RunAsync(request, "admin", Admin, false, default));
        Assert.Equal("一致", Assert.Single(repeated.Rows).Action);
        Assert.Equal(archived, (await materials.FindMaterialAsync(master.Id, default))!.IsArchived);
        remote.RootBom = bom with { Components = [first with { ItemId = "wrong-id", IsPhantomPart = true }] };
        Assert.Equal("异常", Assert.Single(Assert.Single(await service.RunAsync(request, "admin", Admin, false, default)).Rows).Action);
        Assert.Equal(0, remote.BomWriteCount);
        await service.UndoAsync(request with { BatchId = saved.LastBatchId }, "admin", Admin, default);
        Assert.Empty(await repo.GetBomAsync(id, kind, default));
    }

    [Fact]
    public async Task HistoricalArchiveChangesRequireExplicitResyncAndEditsPreserveTheRestriction()
    {
        var (service, _, request) = await PrepareDetails(BomKind.Standard);
        async Task<HistoryDetailPreview> Preview() => Assert.Single(await service.RunAsync(request, "admin", Admin, false, default));
        await service.RunAsync(Choose(request, await Preview()), "admin", Admin, true, default);
        var master = Assert.Single(await materials.FindMaterialsByCodesAsync(["01010000123"], default));
        await materials.ArchiveMaterialAsync(master.Id, master.RowVersion, "admin", DateTimeOffset.UtcNow, default);
        var change = await Preview();
        Assert.Equal("变化", Assert.Single(change.Rows).Action);
        Assert.Empty(await service.RunAsync(request, "admin", Admin, true, default, automatic: true));
        await service.RunAsync(request with { Choices = [new(change.Kind, change.Stamp!, [master.MaterialCode])] }, "admin", Admin, true, default);
        var row = Assert.Single(await repo.GetBomAsync(id, BomKind.Standard, default));
        var flow = new PdmWorkflowService(repo, null!, null!, TimeProvider.System, materialRepository: materials);
        var edit = BomSummaryProjection.Input(row) with { Quantity = 12 };
        await flow.ReplaceBomAsync(id, BomKind.Standard, [edit], "admin", Admin, default);
        var edited = Assert.Single(await repo.GetBomAsync(id, BomKind.Standard, default));
        Assert.True(edited.IsHistoricalRestricted);
        Assert.Equal(2, edited.HistoricalOrigin!.Total);
        Assert.Equal(12, edited.TotalDemand(5));
        Assert.Equal("保留", Assert.Single((await Preview()).Rows).Action);
    }

    [Fact]
    public async Task DetailChangesRequireNewPreviewAndAnExplicitChoice()
    {
        var (service, _, request) = await PrepareDetails(BomKind.Standard);
        async Task<HistoryDetailPreview> Preview() => Assert.Single(await service.RunAsync(request, "admin", Admin, false, default));
        var initial = Choose(request, await Preview());
        var bom = remote.RootBom!;
        var first = bom.Components.Single();
        remote.RootBom = bom with { Components = [first with { ParentQty = 3, UsageQty = 5 }, first with { Sequence = 20, ParentQty = 3, UsageQty = 6 }] };
        await Assert.ThrowsAsync<PdmConflictException>(() => service.RunAsync(initial, "admin", Admin, true, default));
        Assert.Empty(await repo.GetBomAsync(id, BomKind.Standard, default));
        var combined = await Preview();
        Assert.Equal(11, Assert.Single(combined.Rows).Total);
        await service.RunAsync(Choose(request, combined), "admin", Admin, true, default);
        var saved = Assert.Single(await repo.GetBomAsync(id, BomKind.Standard, default));
        Assert.Equal(11, saved.TotalDemand(3));
        Assert.Empty(BomSupplementSnapshot.ChangedItems([saved], [saved], 4, 3));
        remote.RootBom = bom;
        var changed = await Preview();
        Assert.Equal("变化", Assert.Single(changed.Rows).Action);
        Assert.Empty(await service.RunAsync(request, "admin", Admin, true, default, automatic: true));
        var input = request with { Choices = [new(changed.Kind, changed.Stamp!, [saved.DrawingNumber])] };
        var write = Assert.Single(await service.RunAsync(input, "admin", Admin, true, default));
        Assert.Equal(2, Assert.Single(await repo.GetBomAsync(id, BomKind.Standard, default)).TotalDemand(3));
        await service.UndoAsync(request with { BatchId = write.LastBatchId }, "admin", Admin, default);
        Assert.Equal(11, Assert.Single(await repo.GetBomAsync(id, BomKind.Standard, default)).TotalDemand(3));
        remote.RootBom = bom with { Components = [first, first with { Sequence = 20, IssueUomCode = "unknown" }] };
        Assert.Equal("异常", Assert.Single((await Preview()).Rows).Action);
        Assert.Equal(0, remote.BomWriteCount);
    }
}
