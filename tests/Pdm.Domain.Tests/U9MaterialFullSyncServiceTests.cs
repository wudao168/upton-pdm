using System.Text.Json;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;
using Upton.Pdm.Infrastructure;

namespace Pdm.Domain.Tests;

public sealed class U9MaterialFullSyncServiceTests
{
    [Fact]
    public async Task IndependentScope_CanSelectClosedCategoriesWithoutOpeningCreationAndBlocksEmptyRuns()
    {
        var clock = TimeProvider.System;
        var materials = new InMemoryMaterialRepository(clock);
        var client = new RecordingClient();
        var service = new U9MaterialFullSyncService(materials, new InMemoryPdmRepository(clock), new TestProtector(), client, clock);
        await materials.SaveIntegrationConfigurationAsync(new("http://u9.test", "01", "7", "pdm", "PDM",
            "protected:secret", U9MaterialContract.CreatePath, U9MaterialContract.QueryPath, false, "admin", clock.GetUtcNow()), default);
        var initial = await service.GetStatusAsync(default);
        Assert.Equal(U9MaterialFullSyncSettings.LegacyCategoryCodes(await materials.ListCategoriesAsync(true, default)), initial.Settings.CategoryCodes);
        Assert.All(initial.CategoryOptions, option =>
        {
            Assert.Null(option.U9Count);
            Assert.Null(option.DifferenceCount);
            Assert.Null(option.CheckedAt);
        });

        var category = (await materials.FindCategoryAsync("0102", default))!;
        await materials.SaveCategoryAsync(category with { AllowCreate = false }, category.RowVersion, default);
        var saved = await service.SaveSettingsAsync(initial.Settings with { CategoryCodes = [" 0102 ", "0102"] }, "admin", default);
        Assert.Equal(["0102"], saved.CategoryCodes);
        var legacySave = await service.SaveSettingsAsync(U9MaterialFullSyncSettings.Default, "admin", default);
        Assert.Equal(["0102"], legacySave.CategoryCodes);
        var run = await service.SynchronizeAsync("admin", "Manual", default);
        Assert.Equal(U9MaterialFullSyncStatus.Succeeded, run.Status);
        Assert.Equal(["0102"], client.QueriedCategories);
        Assert.Equal(2, Assert.Single(run.CategoryResults).U9Count);
        var status = await service.GetStatusAsync(default);
        var option = Assert.Single(status.CategoryOptions, entry => entry.Selected);
        Assert.True(option.Selectable);
        Assert.False(option.AllowCreate);
        Assert.Equal(2, option.PlmCount);
        Assert.Equal(2, option.U9Count);
        Assert.Equal(0, option.DifferenceCount);
        Assert.Equal(run.CompletedAt, option.CheckedAt);
        var authCount = client.AuthenticationCallCount;
        var empty = await service.SaveSettingsAsync(saved with { CategoryCodes = [] }, "admin", default);
        Assert.Empty(empty.CategoryCodes!);
        Assert.Null(empty.NextRunAt(null, clock.GetUtcNow()));
        await Assert.ThrowsAsync<PdmRuleException>(() => service.SynchronizeAsync("admin", "Manual", default));
        Assert.Equal(authCount, client.AuthenticationCallCount);
        Assert.Equal(run.Id, (await service.GetLatestRunAsync(default))?.Id);
    }

    [Fact]
    public async Task SynchronizeAsync_UsesScopeAndLimitsCapturedBeforeAnOverlappingSettingsChange()
    {
        var clock = TimeProvider.System;
        var materials = new InMemoryMaterialRepository(clock);
        var client = new RecordingClient();
        var service = new U9MaterialFullSyncService(materials, new InMemoryPdmRepository(clock), new TestProtector(), client, clock);
        await materials.SaveIntegrationConfigurationAsync(new("http://u9.test", "01", "7", "pdm", "PDM",
            "protected:secret", U9MaterialContract.CreatePath, U9MaterialContract.QueryPath, false, "admin", clock.GetUtcNow()), default);
        await service.SaveSettingsAsync(U9MaterialFullSyncSettings.Default with
        {
            CategoryCodes = ["0102"], ReferencePageSize = 150, DetailBatchSize = 1
        }, "admin", default);
        var scheduled = await service.GetSettingsAsync(default);
        await service.SaveSettingsAsync(U9MaterialFullSyncSettings.Default with { CategoryCodes = ["0101"] }, "admin", default);
        var first = await service.SynchronizeAsync("system:test", "Scheduled", default, scheduled);
        Assert.Equal(["0102"], first.CategoryCodes);
        Assert.Equal([150, 150], client.QueriedPageSizes["0102"]);
        Assert.Equal([1, 1], client.DetailBatchSizes);
        var second = await service.SynchronizeAsync("admin", "Manual", default);
        Assert.Equal(["0101"], second.CategoryCodes);
        Assert.Equal([1000], client.QueriedPageSizes["0101"]);
    }

    [Fact]
    public async Task IndependentScope_InvalidOrInactiveCategoriesCannotBeSelectedOrRun()
    {
        var clock = TimeProvider.System;
        var materials = new InMemoryMaterialRepository(clock);
        var client = new RecordingClient();
        var service = new U9MaterialFullSyncService(materials, new InMemoryPdmRepository(clock), new TestProtector(), client, clock);
        var settings = await service.SaveSettingsAsync(U9MaterialFullSyncSettings.Default with { CategoryCodes = ["0101", "0102"] }, "admin", default);
        var electrical = (await materials.FindCategoryAsync("0101", default))!;
        var standard = (await materials.FindCategoryAsync("0102", default))!;
        await materials.SaveCategoryAsync(electrical with { IsVisible = false }, electrical.RowVersion, default);
        await materials.SaveCategoryAsync(standard with { IsActive = false }, standard.RowVersion, default);
        foreach (var code in new[] { "", "0101", "0102", "missing" })
            await Assert.ThrowsAsync<PdmRuleException>(() => service.SaveSettingsAsync(settings with { CategoryCodes = ["0204", code] }, "admin", default));
        var status = await service.GetStatusAsync(default);
        Assert.Empty(status.Settings.CategoryCodes!);
        Assert.Empty((await service.GetSettingsAsync(default)).CategoryCodes!);
        Assert.All(status.CategoryOptions.Where(option => option.Code is "0101" or "0102"), option => Assert.False(option.Selectable));
        await Assert.ThrowsAsync<PdmRuleException>(() => service.SynchronizeAsync("admin", "Scheduled", default, settings));
        Assert.Equal(0, client.AuthenticationCallCount);
        Assert.Null(await service.GetLatestRunAsync(default));
    }

    [Fact]
    public async Task SynchronizeUnmappedCategoryAndSpecifiedCodes_KeepU9IdentityAndDoNotExpandExplicitScope()
    {
        var clock = TimeProvider.System;
        var materials = new InMemoryMaterialRepository(clock);
        var client = new RecordingClient();
        var service = new U9MaterialFullSyncService(materials, new InMemoryPdmRepository(clock), new TestProtector(), client, clock);
        await materials.SaveIntegrationConfigurationAsync(new("http://u9.test", "01", "7", "pdm", "PDM",
            "protected:secret", U9MaterialContract.CreatePath, U9MaterialContract.QueryPath, false, "admin", clock.GetUtcNow()), default);
        client.ExtraItems["01040000002"] = new("urn:two", "01040000002", "生产辅料", U9CategoryCode: "0104", U9UnitCode: "001");
        client.ExtraItems["0000123"] = new("urn:other", "0000123", "未知目录中的料品", U9CategoryCode: "AB50", U9UnitCode: "001");
        client.IncludeUnrequestedItem = true;

        var status = await service.GetStatusAsync(default);
        var unmapped = Assert.Single(status.CategoryOptions, item => item.Code == "0104");
        Assert.True(unmapped.Selectable);
        Assert.False(unmapped.AllowCreate);
        Assert.False(unmapped.Selected);
        Assert.Null(unmapped.PdmKind);
        var settings = await service.SaveSettingsAsync(status.Settings with { CategoryCodes = ["0104"] }, "admin", default);
        Assert.Equal(["0104"], settings.CategoryCodes);
        var run = await service.SynchronizeAsync("admin", "Manual", default, settings);
        Assert.Equal(1, run.CreatedCount);
        var stored = (await materials.FindMaterialByCodeAsync("01040000002", default))!;
        Assert.Equal(MaterialKind.Unclassified, stored.Kind);
        Assert.Equal("0104", stored.CategoryCode);
        Assert.Equal("urn:two", stored.U9ItemId);

        client.QueriedCategories.Clear();
        var results = await service.SynchronizeCodesAsync([" 0000123 ", "01040000002", "missing", "0000123"], "admin", default);
        Assert.Equal(["Imported", "Reconciled", "Skipped"], results.Select(row => row.Status));
        Assert.Empty(client.QueriedCategories);
        Assert.Equal(0, client.PostCallCount);
        Assert.Null(await materials.FindMaterialByCodeAsync("unrequested", default));
        Assert.Equal(run.Id, (await service.GetLatestRunAsync(default))?.Id);
        Assert.Equal(stored.Id, (await materials.FindMaterialByCodeAsync(stored.MaterialCode, default))!.Id);
        var unknown = (await materials.FindMaterialByCodeAsync("0000123", default))!;
        Assert.Equal("AB50", unknown.U9CategoryCode);
        Assert.Null(unknown.CategoryCode);
        Assert.Equal(MaterialKind.Unclassified, unknown.Kind);
        var repeated = Assert.Single(await service.SynchronizeCodesAsync(["0000123"], "admin", default));
        Assert.Equal("Reconciled", repeated.Status);
        Assert.DoesNotContain("分类", repeated.Message ?? "");
    }

    [Fact]
    public async Task Status_UsesLastCompletedObservedCountsAndNeverMixesOrganizationsOrGuessesFailedCounts()
    {
        var clock = TimeProvider.System;
        var materials = new InMemoryMaterialRepository(clock);
        var client = new RecordingClient();
        var service = new U9MaterialFullSyncService(materials, new InMemoryPdmRepository(clock), new TestProtector(), client, clock);
        var now = clock.GetUtcNow();
        var config = new U9MaterialIntegrationConfiguration("http://u9.test", "01", "7", "pdm", "PDM",
            "protected:secret", U9MaterialContract.CreatePath, U9MaterialContract.QueryPath, false, "admin", now);
        await materials.SaveIntegrationConfigurationAsync(config, default);
        var result = new U9MaterialFullSyncCategoryResult("0102", "机械外购件", 11, 0, 0, 0, 0, true, null,
            U9Count: 12, EnterpriseCode: "01", OrganizationCode: "7");
        var completed = new U9MaterialFullSyncRun(Guid.NewGuid(), "Manual", U9MaterialFullSyncStatus.Succeeded,
            ["0102", "0101", "0204", "0301"], [result, result with { CategoryCode = "0101", U9Count = 0 },
                result with { CategoryCode = "0204", Succeeded = false }, result with { CategoryCode = "0301", U9Count = null }],
            4, 4, 0, 0, 0, 0, 1, null, now.AddMinutes(-10), now.AddMinutes(-5));
        await materials.SaveU9MaterialFullSyncRunAsync(completed, default);
        await materials.SaveU9MaterialFullSyncRunAsync(completed with
        {
            Id = Guid.NewGuid(), StartedAt = now, CompletedAt = null, Status = U9MaterialFullSyncStatus.Running,
            CategoryResults = [result with { U9Count = 2 }]
        }, default);
        var status = await service.GetStatusAsync(default);
        Assert.Equal(U9MaterialFullSyncStatus.Running, status.LatestRun?.Status);
        var checkedOption = Assert.Single(status.CategoryOptions, item => item.Code == "0102");
        Assert.Equal(12, checkedOption.U9Count);
        Assert.Equal(12, checkedOption.DifferenceCount);
        Assert.Equal(completed.CompletedAt, checkedOption.CheckedAt);
        Assert.Equal(0, Assert.Single(status.CategoryOptions, item => item.Code == "0101").U9Count);
        Assert.All(status.CategoryOptions.Where(item => item.Code is "0204" or "0301"), option => Assert.Null(option.U9Count));
        foreach (var other in new[] { config with { EnterpriseCode = "02" }, config with { OrganizationCode = "8" } })
        {
            await materials.SaveIntegrationConfigurationAsync(other, default);
            Assert.All((await service.GetStatusAsync(default)).CategoryOptions, option =>
            {
                Assert.Null(option.U9Count);
                Assert.Null(option.DifferenceCount);
                Assert.Null(option.CheckedAt);
            });
        }
        Assert.Equal(0, client.AuthenticationCallCount);
    }

    [Fact]
    public void ConfiguredScheduleUsesBeijingTimeAndRetriesWithoutRepeatingSuccessfulSlots()
    {
        var settings = U9MaterialFullSyncSettings.Default with { ScheduleTime = new TimeOnly(4, 15), SyncIntervalHours = 6 };
        var first = new DateTimeOffset(2026, 12, 23, 4, 15, 0, TimeSpan.FromHours(8));
        var started = first.AddMinutes(1);
        var run = new U9MaterialFullSyncRun(Guid.NewGuid(), "Scheduled", U9MaterialFullSyncStatus.Succeeded,
            [], [], 0, 0, 0, 0, 0, 0, 0, null, started, started.AddMinutes(5));

        Assert.Equal(first, settings.NextRunAt(null, first.AddMinutes(-1).ToUniversalTime()));
        Assert.Equal(first, settings.NextRunAt(null, started.ToUniversalTime()));
        Assert.Equal(first.AddHours(6), settings.NextRunAt(run, started.AddMinutes(10).ToUniversalTime()));
        Assert.Equal(first.AddHours(6), settings.NextRunAt(run, first.AddHours(6).ToUniversalTime()));
        Assert.Equal(first.AddMinutes(36), settings.NextRunAt(run with { Status = U9MaterialFullSyncStatus.Failed }, started.AddMinutes(10)));
        Assert.Null((settings with { AutoSyncEnabled = false }).NextRunAt(run, started));
    }

    [Fact]
    public async Task SynchronizeAsyncUsesSavedPageAndBatchLimitsWithoutCappingFullRun()
    {
        var clock = TimeProvider.System;
        var materials = new InMemoryMaterialRepository(clock);
        await materials.SaveIntegrationConfigurationAsync(new("http://u9.test", "01", "7", "pdm", "PDM",
            "protected:secret", U9MaterialContract.CreatePath, U9MaterialContract.QueryPath, false, "admin", clock.GetUtcNow()), default);
        await materials.SaveU9MaterialFullSyncSettingsAsync(U9MaterialFullSyncSettings.Default with
        {
            AutoSyncEnabled = false, ReferencePageSize = 150, DetailBatchSize = 1
        }, default);
        var client = new RecordingClient(failFirstReferenceRequest: true);
        var service = new U9MaterialFullSyncService(materials, new InMemoryPdmRepository(clock), new TestProtector(), client, clock);
        var run = await service.SynchronizeAsync("admin", "Manual", default);
        Assert.Equal(U9MaterialFullSyncStatus.Succeeded, run.Status);
        Assert.Equal(2, run.CreatedCount);
        Assert.All(client.QueriedPageSizes.Values.SelectMany(sizes => sizes), size => Assert.Equal(150, size));
        Assert.Equal([1, 1], client.DetailBatchSizes);
        Assert.All(run.CategoryResults, result => Assert.Equal(1, result.DetailBatchSize));
    }

    [Fact]
    public async Task SynchronizeAsync_RechecksMissingCodesAndNeverChangesPlmAvailability()
    {
        var now=DateTimeOffset.UtcNow;var materials=new InMemoryMaterialRepository(TimeProvider.System);var repository=new InMemoryPdmRepository(TimeProvider.System);
        await materials.SaveIntegrationConfigurationAsync(new("http://u9.example.test/U9","01","7","pdm","PDM","protected:secret",U9MaterialContract.CreatePath,U9MaterialContract.QueryPath,false,"admin",now),default);
        await materials.SaveU9MaterialFullSyncSettingsAsync(U9MaterialFullSyncSettings.Default with { CategoryCodes = ["0102"] }, default);
        foreach(var code in new[]{"01020000148","01020000149"})
            await materials.UpsertU9MaterialAsync(new(Guid.NewGuid(),code,"同步漏料回查",MaterialKind.Standard,MaterialSupplyMode.Purchase,"001","MODEL-"+code,null,null,"U9品牌",null,null,null,null,
                MaterialApprovalStatus.Approved,"admin",now,"0102","u9-"+code,code,MaterialSyncStatus.Succeeded,"admin",now,"admin",now,1,"0102",
                U9SyncConfirmed:true,SourceSystem:MaterialDataSource.U9C,MasterOwner:MaterialMasterOwner.U9C,LastU9SyncedAt:now.AddDays(-2)),default);
        var client=new RecordingClient();
        foreach(var pair in new[]{("01020000148",false),("01020000149",true)})client.ExtraItems[pair.Item1]=new("u9-"+pair.Item1,pair.Item1,"同步漏料回查","MODEL-"+pair.Item1,"0102","机械外购件","001",9,"U9品牌")
            {CreationAttributes=new Dictionary<string,string?>{["Effective.IsEffective"]=pair.Item2?"true":"false"}};
        var run=await new U9MaterialFullSyncService(materials,repository,new TestProtector(),client,TimeProvider.System).SynchronizeAsync("admin","Test",default);
        Assert.Equal(U9MaterialFullSyncStatus.Succeeded,run.Status);Assert.Equal(0,client.PostCallCount);
        Assert.False((await materials.FindMaterialByCodeAsync("01020000149",default))!.IsArchived);
        Assert.False((await materials.FindMaterialByCodeAsync("01020000148",default))!.IsArchived);
        Assert.False((await materials.FindMaterialByCodeAsync("01020000148",default))!.U9IsEffective);
        Assert.Contains("启停", (await materials.FindMaterialByCodeAsync("01020000148",default))!.U9ReconciliationMessage);
        Assert.Equal(0,run.CategoryResults.Single(result=>result.CategoryCode=="0102").InactivatedCount);
        Assert.Equal(4, Assert.Single(run.CategoryResults).U9Count);
    }
    [Fact]
    public async Task StockPlanning_StillRefreshesWhenAllMaterialCreationCategoriesAreClosed()
    {
        var materials = new InMemoryMaterialRepository(TimeProvider.System);
        var now = DateTimeOffset.UtcNow;
        await materials.SaveIntegrationConfigurationAsync(new("http://u9.test", "01", "7", "pdm", "PDM", "protected:secret", U9MaterialContract.CreatePath, U9MaterialContract.QueryPath, false, "admin", now), default);
        foreach (var category in await materials.ListCategoriesAsync(true, default))
            await materials.SaveCategoryAsync(category with { AllowCreate = false }, category.RowVersion, default);
        var plan = new MaterialStockPlan("01", "7", "01020014079", 10, 30, true, "001", "个", now);
        var client = new RecordingClient { NonZeroStockPlans = [plan] };
        var run = await new U9MaterialFullSyncService(materials, new InMemoryPdmRepository(TimeProvider.System), new TestProtector(), client, TimeProvider.System).SynchronizeAsync("admin", "Test", default);
        Assert.Equal(U9MaterialFullSyncStatus.Succeeded, run.Status);
        Assert.Contains("0102", client.QueriedCategories);
        var plans = await materials.ListStockedMaterialPlansAsync("01", "7", default);
        Assert.Equal(["01020000150", "01020000151", plan.MaterialCode], plans.Select(item => item.MaterialCode).Order());
    }
    [Fact]
    public async Task StockPlanning_RechecksDisappearingCodesAndOnlyClearsConfirmedZeroOrInactive()
    {
        var materials = new InMemoryMaterialRepository(TimeProvider.System);
        var now = DateTimeOffset.UtcNow;
        await materials.SaveIntegrationConfigurationAsync(new("http://u9.test", "01", "7", "pdm", "PDM", "protected:secret", U9MaterialContract.CreatePath, U9MaterialContract.QueryPath, false, "admin", now), default);
        var prior = new MaterialStockPlan("01", "7", "clear", 10, 30, true, "001", "个", now.AddDays(-1));
        await materials.SaveStockPlansAsync([prior, prior with { MaterialCode = "missing" }, prior with { MaterialCode = "inactive" }, prior with { OrganizationCode = "8" }], default);
        var client = new RecordingClient { NonZeroStockPlans = [prior with { MaterialCode = "fresh", SyncedAt = now }] };
        client.RecheckedStockPlans["clear"] = prior with { SafetyStockQuantity = 0, SyncedAt = now };
        client.RecheckedStockPlans["inactive"] = prior with { MaterialCode = "inactive", IsEffective = false, SyncedAt = now };
        await new U9MaterialFullSyncService(materials, new InMemoryPdmRepository(TimeProvider.System), new TestProtector(), client, TimeProvider.System).SynchronizeAsync("admin", "Test", default);
        var plans = await materials.ListStockedMaterialPlansAsync("01", "7", default);
        Assert.Contains(plans, plan => plan.MaterialCode == "fresh");
        Assert.Contains(plans, plan => plan.MaterialCode == "missing");
        Assert.DoesNotContain(plans, plan => plan.MaterialCode is "clear" or "inactive");
        Assert.Single(await materials.ListStockedMaterialPlansAsync("01", "8", default));
        Assert.Contains(client.StockPlanQueries.SelectMany(codes => codes), code => code == "clear");
        Assert.DoesNotContain(client.StockPlanQueries.SelectMany(codes => codes), code => code == "fresh");
    }
    [Fact]
    public async Task SynchronizeAsync_UsesSavedScopeAndOnlyReadsU9()
    {
        var timeProvider = TimeProvider.System;
        var repository = new InMemoryPdmRepository(timeProvider);
        var materials = new InMemoryMaterialRepository(timeProvider);
        await materials.SaveIntegrationConfigurationAsync(new(
            "http://u9.example.test/U9", "01", "7", "pdm", "PDM", "protected:secret",
            U9MaterialContract.CreatePath, U9MaterialContract.QueryPath, false, "admin", timeProvider.GetUtcNow(),
            UnitCodeMappings: new Dictionary<string, string>()), default);

        var categories = await materials.ListCategoriesAsync(true, default);
        await materials.SaveU9MaterialFullSyncSettingsAsync(U9MaterialFullSyncSettings.Default with { CategoryCodes = ["0102"] }, default);
        var standardCategory = categories.Single(category => category.Code == "0102");
        var now = timeProvider.GetUtcNow();
        await materials.CreateMaterialAsync(new(
            Guid.NewGuid(), "01020000151", "PLM自有标准件", MaterialKind.Standard, MaterialSupplyMode.Purchase, "001",
            "PLM-151", null, null, "UPTON", null, null, null, null, MaterialApprovalStatus.Draft,
            null, null, "0102", null, null, MaterialSyncStatus.NotQueued,
            "admin", now, "admin", now, 1, "0102"), standardCategory, default);
        var previousSync = now.AddDays(-1);
        await materials.UpsertU9MaterialAsync(new(
            Guid.NewGuid(), "01020000149", "U9旧料品", MaterialKind.Standard, MaterialSupplyMode.Purchase, "001",
            "OLD-149", null, null, "U9品牌", null, null, null, null, MaterialApprovalStatus.Approved,
            "u9-sync", previousSync, "0102", "u9-149", "01020000149", MaterialSyncStatus.Succeeded,
            "u9-sync", previousSync, "u9-sync", previousSync, 1, "0102",
            U9SyncConfirmed: true, SourceSystem: MaterialDataSource.U9C, MasterOwner: MaterialMasterOwner.U9C,
            LastU9SyncedAt: previousSync), default);

        var client = new RecordingClient();
        var service = new U9MaterialFullSyncService(materials, repository, new TestProtector(), client, timeProvider);

        var run = await service.SynchronizeAsync("system:test", "Test", default);

        Assert.Equal(U9MaterialFullSyncStatus.Succeeded, run.Status);
        Assert.DoesNotContain("0101", client.QueriedCategories);
        Assert.Contains("0102", client.QueriedCategories);
        Assert.Equal(client.QueriedCategories.Count + 1, client.AuthenticationCallCount);
        Assert.Equal([0, 1], client.QueriedPages["0102"]);
        Assert.DoesNotContain("Code >", client.QueriedFilters["0102"][0]);
        Assert.Equal(client.QueriedFilters["0102"][0], client.QueriedFilters["0102"][1]);
        Assert.Equal(2, run.DiscoveredCount);
        Assert.Equal(1, run.CreatedCount);
        Assert.Equal(0, run.SkippedCount);
        Assert.Equal(2, run.CategoryResults.Single(result => result.CategoryCode == "0102").ConflictCount);
        Assert.Equal(0, run.CategoryResults.Single(result => result.CategoryCode == "0102").InactivatedCount);
        Assert.Equal(0, client.PostCallCount);
        Assert.Equal(MaterialMasterOwner.Pdm, (await materials.FindMaterialByCodeAsync("01020000150", default))?.MasterOwner);
        Assert.Equal(MaterialMasterOwner.Pdm, (await materials.FindMaterialByCodeAsync("01020000151", default))?.MasterOwner);
        Assert.False((await materials.FindMaterialByCodeAsync("01020000149", default))?.IsArchived);
        Assert.Contains("未找到同号", (await materials.FindMaterialByCodeAsync("01020000149", default))?.U9ReconciliationMessage);
        var imported = await materials.FindMaterialByCodeAsync("01020000150", default);
        Assert.Equal("SPEC-01020000150", imported?.Specification);
        Assert.Equal("U9品牌", imported?.Brand);
        Assert.Equal(151, (await materials.FindCategoryAsync("0102", default))?.CurrentSequence);
        Assert.Equal(run.Id, (await service.GetLatestRunAsync(default))?.Id);
        var comparison = Assert.Single((await service.GetStatusAsync(default)).CategoryOptions, option => option.Selected);
        Assert.Equal(3, comparison.PlmCount);
        Assert.Equal(2, comparison.U9Count);
        Assert.Equal(1, comparison.DifferenceCount);
        var stockPlans = await materials.ListStockedMaterialPlansAsync("01", "7", default);
        Assert.Equal(2, stockPlans.Count);
        Assert.Contains(stockPlans, plan => plan.MaterialCode == "01020000151"); // PLM主控也同步库存规划。
    }

    [Fact]
    public void NormalizeInbound_PreservesU9OwnedUnitCodesWithoutRelaxingManualCodes()
    {
        Assert.Equal("L007", U9UnitCatalog.NormalizeInbound(" L007 "));
        Assert.Equal("EA", U9UnitCatalog.NormalizeInbound("EA"));
        Assert.Throws<PdmRuleException>(() => U9UnitCatalog.Normalize("EA"));
        Assert.Throws<PdmRuleException>(() => U9UnitCatalog.Normalize("L007"));
    }

    [Fact]
    public async Task SynchronizeAsync_ReauthenticatesAndRetriesExpiredDetailToken()
    {
        var timeProvider = TimeProvider.System;
        var repository = new InMemoryPdmRepository(timeProvider);
        var materials = new InMemoryMaterialRepository(timeProvider);
        await materials.SaveIntegrationConfigurationAsync(new(
            "http://u9.example.test/U9", "01", "7", "pdm", "PDM", "protected:secret",
            U9MaterialContract.CreatePath, U9MaterialContract.QueryPath, false, "admin", timeProvider.GetUtcNow(),
            UnitCodeMappings: new Dictionary<string, string>()), default);
        await materials.SaveU9MaterialFullSyncSettingsAsync(U9MaterialFullSyncSettings.Default with { CategoryCodes = ["0102"] }, default);

        var client = new RecordingClient(expireFirstDetailToken: true);
        var service = new U9MaterialFullSyncService(materials, repository, new TestProtector(), client, timeProvider);

        var run = await service.SynchronizeAsync("system:test", "Test", default);

        Assert.Equal(U9MaterialFullSyncStatus.Succeeded, run.Status);
        Assert.Equal(3, client.AuthenticationCallCount);
        Assert.Equal(1, client.ExpiredDetailResponseCount);
        Assert.Equal(2, run.CreatedCount);
    }

    [Fact]
    public async Task SynchronizeAsync_RetriesFailedReferenceQueryWithSmallerFirstPage()
    {
        var timeProvider = TimeProvider.System;
        var repository = new InMemoryPdmRepository(timeProvider);
        var materials = new InMemoryMaterialRepository(timeProvider);
        await materials.SaveIntegrationConfigurationAsync(new(
            "http://u9.example.test/U9", "01", "7", "pdm", "PDM", "protected:secret",
            U9MaterialContract.CreatePath, U9MaterialContract.QueryPath, false, "admin", timeProvider.GetUtcNow(),
            UnitCodeMappings: new Dictionary<string, string>()), default);
        await materials.SaveU9MaterialFullSyncSettingsAsync(U9MaterialFullSyncSettings.Default with { CategoryCodes = ["0102"] }, default);

        var client = new RecordingClient(failFirstReferenceRequest: true);
        var service = new U9MaterialFullSyncService(materials, repository, new TestProtector(), client, timeProvider);

        var run = await service.SynchronizeAsync("system:test", "Test", default);

        Assert.Equal(U9MaterialFullSyncStatus.Succeeded, run.Status);
        Assert.Equal(3, client.AuthenticationCallCount);
        Assert.Equal([1000, 200, 200], client.QueriedPageSizes["0102"]);
        Assert.Equal(2, run.CreatedCount);
    }

    [Fact]
    public async Task SynchronizeAsync_DoesNotArchiveObservedMaterialWhenDetailIsTemporarilyMissing()
    {
        var timeProvider = TimeProvider.System;
        var repository = new InMemoryPdmRepository(timeProvider);
        var materials = new InMemoryMaterialRepository(timeProvider);
        await materials.SaveIntegrationConfigurationAsync(new(
            "http://u9.example.test/U9", "01", "7", "pdm", "PDM", "protected:secret",
            U9MaterialContract.CreatePath, U9MaterialContract.QueryPath, false, "admin", timeProvider.GetUtcNow(),
            UnitCodeMappings: new Dictionary<string, string>()), default);
        await materials.SaveU9MaterialFullSyncSettingsAsync(U9MaterialFullSyncSettings.Default with { CategoryCodes = ["0102"] }, default);

        var previousSync = timeProvider.GetUtcNow().AddDays(-1);
        await materials.UpsertU9MaterialAsync(new(
            Guid.NewGuid(), "01020000152", "U9暂缺明细料品", MaterialKind.Standard, MaterialSupplyMode.Purchase, "001",
            "OLD-152", null, null, "U9品牌", null, null, null, null, MaterialApprovalStatus.Approved,
            "u9-sync", previousSync, "0102", "u9-152", "01020000152", MaterialSyncStatus.Succeeded,
            "u9-sync", previousSync, "u9-sync", previousSync, 1, "0102",
            U9SyncConfirmed: true, SourceSystem: MaterialDataSource.U9C, MasterOwner: MaterialMasterOwner.U9C,
            LastU9SyncedAt: previousSync), default);

        var service = new U9MaterialFullSyncService(
            materials, repository, new TestProtector(), new RecordingClient(missingDetailCode: "01020000152"), timeProvider);

        var run = await service.SynchronizeAsync("system:test", "Test", default);

        Assert.Equal(U9MaterialFullSyncStatus.Succeeded, run.Status);
        Assert.Equal(1, run.DiscoveredCount);
        Assert.Equal(1, run.SkippedCount);
        Assert.Equal(0, run.CategoryResults.Single().InactivatedCount);
        var observed = await materials.FindMaterialByCodeAsync("01020000152", default);
        Assert.NotNull(observed);
        Assert.False(observed.IsArchived);
        Assert.True(observed.LastU9SyncedAt > previousSync);
    }

    [Fact]
    public async Task Checkpoint_RevalidatesSourceAndScope_AndDoesNotMarkReusedRowsMissing()
    {
        var clock = TimeProvider.System;
        var materials = new InMemoryMaterialRepository(clock);
        await materials.SaveIntegrationConfigurationAsync(new(
            "http://u9.example.test/U9", "01", "7", "pdm", "PDM", "protected:secret",
            U9MaterialContract.CreatePath, U9MaterialContract.QueryPath, false, "admin", clock.GetUtcNow()), default);
        var settings = U9MaterialFullSyncSettings.Default with { CategoryCodes = ["0102"], DetailBatchSize = 1 };
        await materials.SaveU9MaterialFullSyncSettingsAsync(settings, default);
        using var stop = new CancellationTokenSource();
        var client = new RecordingClient { Versions = new() { ["01020000150"] = "1", ["01020000151"] = "1" } };
        client.BeforeDetail = () => { if (client.DetailBatchSizes.Count == 1) stop.Cancel(); };
        var service = new U9MaterialFullSyncService(materials, new InMemoryPdmRepository(clock), new TestProtector(),
            client, clock, new U9MaterialSyncTuning { DetailConcurrency = 1 });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.SynchronizeAsync("qa", "Manual", stop.Token));
        var interrupted = (await service.GetLatestRunAsync(default))!;
        Assert.Equal(U9MaterialFullSyncStatus.Interrupted, interrupted.Status);
        Assert.Equal(1, interrupted.Progress!.Processed);
        Assert.Null(await materials.FindMaterialByCodeAsync("01020000151", default));
        client.BeforeDetail = null;
        var resumed = await service.SynchronizeAsync("qa", "Manual", default);
        Assert.True(resumed.Progress!.Resuming);
        Assert.Equal(interrupted.Progress.CycleId, resumed.Progress.CycleId);
        Assert.Equal(1, resumed.Progress.Reused);
        Assert.Equal(1, resumed.CreatedCount);
        var first = await materials.FindMaterialByCodeAsync("01020000150", default);
        Assert.NotEqual(MaterialMasterReconciliation.MissingItem, first!.U9ReconciliationMessage);
        client.Versions["01020000151"] = "2";
        var changed = await service.SynchronizeAsync("qa", "Scheduled", default);
        Assert.False(changed.Progress!.IsFull);
        Assert.Equal(1, changed.Progress.Reused);
        Assert.Equal(1, changed.RefreshedCount);
        Assert.Equal(resumed.Progress.LastFullAt, changed.Progress.LastFullAt);
        var unchanged = await service.SynchronizeAsync("qa", "Scheduled", default);
        Assert.Equal(2, unchanged.Progress!.Reused);
        Assert.Equal(0, unchanged.RefreshedCount);
        Assert.Equal(first, await materials.FindMaterialByCodeAsync(first.MaterialCode, default));
        await service.GetDifferencesAsync(unchanged.Id, default);
        var aged = unchanged with { Progress = unchanged.Progress with { LastFullAt = clock.GetUtcNow().AddDays(-8) } };
        await materials.SaveU9MaterialFullSyncRunAsync(aged, default);
        var periodic = await service.SynchronizeAsync("qa", "Scheduled", default);
        Assert.True(periodic.Progress!.IsFull);
        Assert.Equal(2, periodic.RefreshedCount);
        var config = await materials.GetIntegrationConfigurationAsync(default);
        await materials.SaveIntegrationConfigurationAsync(config with { OrganizationCode = "8" }, default);
        await Assert.ThrowsAsync<PdmConflictException>(() => service.GetDifferencesAsync(periodic.Id, default));
        var other = await service.SynchronizeAsync("qa", "Scheduled", default);
        Assert.True(other.Progress!.IsFull);
        Assert.Equal(0, other.Progress.Reused);
        Assert.Equal(0, client.PostCallCount);
    }

    [Fact]
    public async Task IncompletePage_LeavesPriorRecordsAlone_AndMissingDetailsAreExportable()
    {
        var clock = TimeProvider.System;
        var materials = new InMemoryMaterialRepository(clock);
        await materials.SaveIntegrationConfigurationAsync(new(
            "http://u9.example.test/U9", "01", "7", "pdm", "PDM", "protected:secret",
            U9MaterialContract.CreatePath, U9MaterialContract.QueryPath, false, "admin", clock.GetUtcNow()), default);
        await materials.SaveU9MaterialFullSyncSettingsAsync(U9MaterialFullSyncSettings.Default with { CategoryCodes = ["0102"] }, default);
        var repository = new InMemoryPdmRepository(clock);
        U9MaterialFullSyncService Service(RecordingClient client) => new(materials, repository, new TestProtector(), client, clock);
        await Service(new()).SynchronizeAsync("qa", "Manual", default);
        var original = await materials.FindMaterialByCodeAsync("01020000150", default);
        var broken = await Service(new() { Incomplete = true }).SynchronizeAsync("qa", "Manual", default);
        Assert.Equal(U9MaterialFullSyncStatus.Failed, broken.Status);
        Assert.Equal(original, await materials.FindMaterialByCodeAsync("01020000150", default));
        var incomplete = Service(new(missingDetailCode: "01020000152"));
        var skipped = await incomplete.SynchronizeAsync("qa", "Manual", default);
        Assert.NotEqual(skipped.CompletedAt, skipped.Progress!.LastFullAt);
        Assert.Contains((await incomplete.GetDifferencesAsync(skipped.Id, default)).Rows,
            x => x.Code == "01020000152" && x.Issue.Contains("明细"));
        Assert.NotEqual(MaterialMasterReconciliation.MissingItem, (await materials.FindMaterialByCodeAsync("01020000150", default))!.U9ReconciliationMessage);
    }

    [Fact]
    public async Task InterruptedFinalSave_DoesNotAdvanceFullTime_AndResumesCommittedRows()
    {
        var clock = TimeProvider.System;
        var materials = new InMemoryMaterialRepository(clock);
        await materials.SaveIntegrationConfigurationAsync(new(
            "http://u9.example.test/U9", "01", "7", "pdm", "PDM", "protected:secret",
            U9MaterialContract.CreatePath, U9MaterialContract.QueryPath, false, "admin", clock.GetUtcNow()), default);
        await materials.SaveU9MaterialFullSyncSettingsAsync(U9MaterialFullSyncSettings.Default with
            { CategoryCodes = ["0102"] }, default);
        using var stop = new CancellationTokenSource();
        var client = new RecordingClient
        {
            Versions = new() { ["01020000150"] = "1", ["01020000151"] = "1" },
            BeforeStockPlans = stop.Cancel
        };
        var service = new U9MaterialFullSyncService(materials, new InMemoryPdmRepository(clock), new TestProtector(), client, clock);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.SynchronizeAsync("qa", "Manual", stop.Token));
        var interrupted = (await service.GetLatestRunAsync(default))!;
        Assert.Equal(U9MaterialFullSyncStatus.Interrupted, interrupted.Status);
        Assert.Null(interrupted.Progress!.LastFullAt);
        Assert.Equal("核对库存规划", interrupted.Progress.Stage);
        client.BeforeStockPlans = null;
        var finished = await service.SynchronizeAsync("qa", "Scheduled", default);
        Assert.True(finished.Progress!.Resuming);
        Assert.Equal(2, finished.Progress.Reused);
        Assert.Equal(finished.CompletedAt, finished.Progress.LastFullAt);
    }

    [Fact]
    public async Task IdleTimeout_RenewsOnProgressPastTwoHours_AndPreservesLastFullOnStall()
    {
        var clock = new SyncClock();
        var materials = new InMemoryMaterialRepository(clock);
        await materials.SaveIntegrationConfigurationAsync(new(
            "http://u9.example.test/U9", "01", "7", "pdm", "PDM", "protected:secret",
            U9MaterialContract.CreatePath, U9MaterialContract.QueryPath, false, "admin", clock.GetUtcNow()), default);
        await materials.SaveU9MaterialFullSyncSettingsAsync(U9MaterialFullSyncSettings.Default with
            { CategoryCodes = ["0102"], DetailBatchSize = 1 }, default);
        var client = new RecordingClient { BeforeDetail = () => clock.Advance(61) };
        var service = new U9MaterialFullSyncService(materials, new InMemoryPdmRepository(clock), new TestProtector(),
            client, clock, new U9MaterialSyncTuning { IdleMinutes = 75, DetailConcurrency = 1 });
        var completed = await service.SynchronizeAsync("qa", "Manual", default);
        Assert.Equal(U9MaterialFullSyncStatus.Succeeded, completed.Status);
        Assert.True(completed.CompletedAt - completed.StartedAt > TimeSpan.FromHours(2));
        Assert.Equal(completed.CompletedAt, completed.Progress!.LastFullAt);

        clock.Advance(1);
        client.BeforeDetail = () => clock.Advance(76);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.SynchronizeAsync("qa", "Manual", default));
        var stalled = (await service.GetLatestRunAsync(default))!;
        Assert.Equal(U9MaterialFullSyncStatus.Interrupted, stalled.Status);
        Assert.Contains("75 分钟无进展", stalled.LastError);
        Assert.Equal(completed.CompletedAt, stalled.Progress!.LastFullAt);
        Assert.Equal("0102", stalled.Progress.CategoryCode);
        Assert.Equal(0, client.PostCallCount);
    }

    private sealed class SyncClock : TimeProvider
    {
        private DateTimeOffset now = DateTimeOffset.UtcNow;
        private readonly List<Deadline> deadlines = [];
        public override DateTimeOffset GetUtcNow() => now;

        public void Advance(int minutes)
        {
            now = now.AddMinutes(minutes);
            foreach (var deadline in deadlines.ToArray()) deadline.Tick();
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var deadline = new Deadline(this, callback, state);
            deadline.Change(dueTime, period);
            deadlines.Add(deadline);
            return deadline;
        }

        private sealed class Deadline(SyncClock clock, TimerCallback callback, object? state) : ITimer
        {
            private DateTimeOffset? end;
            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                Assert.Equal(Timeout.InfiniteTimeSpan, period);
                end = dueTime == Timeout.InfiniteTimeSpan ? null : clock.now + dueTime;
                return true;
            }
            public void Tick()
            {
                if (end is not { } due || due > clock.now) return;
                end = null;
                callback(state);
            }
            public void Dispose() => clock.deadlines.Remove(this);
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
        }
    }

    private sealed class RecordingClient : IU9OpenApiClient
    {
        public Dictionary<string,string>? Versions { get; init; }
        public Action? BeforeDetail { get; set; }
        public Action? BeforeStockPlans { get; set; }
        public bool Incomplete { get; init; }
        private readonly bool expireFirstDetailToken;
        private readonly bool failFirstReferenceRequest;
        private readonly string? missingDetailCode;
        private bool detailTokenExpired;
        private bool referenceRequestFailed;

        public RecordingClient(
            bool expireFirstDetailToken = false,
            bool failFirstReferenceRequest = false,
            string? missingDetailCode = null)
        {
            this.expireFirstDetailToken = expireFirstDetailToken;
            this.failFirstReferenceRequest = failFirstReferenceRequest;
            this.missingDetailCode = missingDetailCode;
        }

        public HashSet<string> QueriedCategories { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, List<int>> QueriedPages { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, List<string>> QueriedFilters { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, List<int>> QueriedPageSizes { get; } = new(StringComparer.OrdinalIgnoreCase);
        public int AuthenticationCallCount { get; private set; }
        public int PostCallCount { get; private set; }
        public int ExpiredDetailResponseCount { get; private set; }
        public List<int> DetailBatchSizes { get; } = [];
        public IReadOnlyList<MaterialStockPlan>? NonZeroStockPlans { get; init; }
        public Dictionary<string, MaterialStockPlan> RecheckedStockPlans { get; } = new();
        public Dictionary<string,U9ItemReference> ExtraItems { get; } = new(StringComparer.OrdinalIgnoreCase);
        public bool IncludeUnrequestedItem { get; set; }
        public List<string[]> StockPlanQueries { get; } = [];
        public Task<IReadOnlyList<MaterialStockPlan>?> QueryStockPlansAsync(string baseUrl, string token, string enterpriseCode,
            string organizationCode, DateTimeOffset syncedAt, CancellationToken cancellationToken, IReadOnlyList<string>? materialCodes = null)
        {
            BeforeStockPlans?.Invoke();
            if (materialCodes is null) return Task.FromResult(NonZeroStockPlans);
            StockPlanQueries.Add(materialCodes.ToArray());
            return Task.FromResult<IReadOnlyList<MaterialStockPlan>?>(materialCodes.Where(RecheckedStockPlans.ContainsKey).Select(code => RecheckedStockPlans[code]).ToArray());
        }

        public Task<U9AuthenticationResult> AuthenticateAsync(U9AuthenticationRequest request, CancellationToken cancellationToken)
        {
            AuthenticationCallCount++;
            return Task.FromResult(new U9AuthenticationResult($"token-{AuthenticationCallCount}"));
        }

        public Task<U9BusinessBatchResult> PostBatchAsync(string baseUrl, string path, string token, string payloadJson, CancellationToken cancellationToken)
        {
            PostCallCount++;
            throw new InvalidOperationException("Full synchronization must remain read-only.");
        }

        public Task<U9ItemQueryResult> QueryItemsAsync(string baseUrl, string path, string token, string payloadJson, CancellationToken cancellationToken)
        {
            BeforeDetail?.Invoke();
            cancellationToken.ThrowIfCancellationRequested();
            if (expireFirstDetailToken && !detailTokenExpired)
            {
                detailTokenExpired = true;
                ExpiredDetailResponseCount++;
                return Task.FromResult(new U9ItemQueryResult(402, "token已过期", []));
            }

            using var document = JsonDocument.Parse(payloadJson);
            DetailBatchSizes.Add(document.RootElement.GetArrayLength());
            var items = document.RootElement.EnumerateArray()
                .Select(element => element.GetProperty("ItemMaster").GetProperty("Code").GetString())
                .Where(code => !string.IsNullOrWhiteSpace(code)
                    && !string.Equals(code, missingDetailCode, StringComparison.OrdinalIgnoreCase)
                    && (code is "01020000150" or "01020000151" || ExtraItems.ContainsKey(code)))
                .Select(code => ExtraItems.GetValueOrDefault(code!) ?? new U9ItemReference(
                    $"u9-{code}", code, $"U9-{code}", $"SPEC-{code}", "0102", "机械外购件", "001",
                    9, "U9品牌", null, null, null, null, null, null)
                    { StockPlan = new("7", true, 10, 30, "001", "个") })
                .ToArray();
            return Task.FromResult(new U9ItemQueryResult(0, null, IncludeUnrequestedItem
                ? [.. items, new("urn:extra", "unrequested", U9CategoryCode: "0104", U9UnitCode: "001")] : items));
        }

        public Task<U9UomQueryResult> QueryUomsAsync(string baseUrl, string token, string payloadJson, CancellationToken cancellationToken) =>
            Task.FromResult(new U9UomQueryResult(0, null, []));

        public async Task<U9MaterialCodePage> QueryCategoryMaterialCodesAsync(string baseUrl, string token,
            string organizationCode, string categoryCode, int pageOffset, int pageSize, CancellationToken cancellationToken)
        {
            var page = await QueryCustomerReferencesAsync(baseUrl, U9MaterialContract.CustomerReferencePath, token,
                U9MaterialPayloadFactory.ReferencePayload(organizationCode,categoryCode,pageSize,pageOffset), cancellationToken);
            return new(page.ResponseCode, page.ResponseMessage, page.Customers.Select(row => row.Code).ToArray(), Incomplete ? 100 : page.TotalCount, Versions);
        }

        public Task<U9CustomerQueryResult> QueryCustomerReferencesAsync(
            string baseUrl, string path, string token, string payloadJson, CancellationToken cancellationToken)
        {
            using var document = JsonDocument.Parse(payloadJson);
            var filter = document.RootElement.GetProperty("ReferenceDefaultFilter").GetString() ?? string.Empty;
            var categoryCode = filter.Split('\'').Skip(1).FirstOrDefault() ?? string.Empty;
            var pageIndex = document.RootElement.GetProperty("PageIndex").GetInt32();
            var pageSize = document.RootElement.GetProperty("PageSize").GetInt32();
            QueriedCategories.Add(categoryCode);
            if (!QueriedPages.TryGetValue(categoryCode, out var pages))
            {
                pages = [];
                QueriedPages[categoryCode] = pages;
            }
            pages.Add(pageIndex);
            if (!QueriedFilters.TryGetValue(categoryCode, out var filters))
            {
                filters = [];
                QueriedFilters[categoryCode] = filters;
            }
            filters.Add(filter);
            if (!QueriedPageSizes.TryGetValue(categoryCode, out var pageSizes))
            {
                pageSizes = [];
                QueriedPageSizes[categoryCode] = pageSizes;
            }
            pageSizes.Add(pageSize);
            if (failFirstReferenceRequest && !referenceRequestFailed)
            {
                referenceRequestFailed = true;
                throw new PdmRuleException("U9C客户参照查询请求超时。");
            }
            IReadOnlyList<U9CustomerReference> rows = categoryCode == "0102" && pageIndex == 0
                ? missingDetailCode is null
                    ? [new("01020000150", "U9标准件150"), new("01020000151", "U9标准件151")]
                    : [new(missingDetailCode, "U9暂缺明细料品")]
                : [];
            if (categoryCode == "0104" && pageIndex == 0 && ExtraItems.ContainsKey("01040000002"))
                rows = [new("01040000002", "生产辅料")];
            return Task.FromResult(new U9CustomerQueryResult(0, null, rows, rows.Count));
        }
    }

    private sealed class TestProtector : IU9SecretProtector
    {
        public string Protect(string secret) => $"protected:{secret}";
        public string Unprotect(string ciphertext) => ciphertext["protected:".Length..];
    }
}
