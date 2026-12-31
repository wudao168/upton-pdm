using Upton.Pdm.Application;
using Upton.Pdm.Domain;
using Upton.Pdm.Infrastructure;

namespace Upton.Pdm.Tests;

public sealed partial class U9ProcurementServiceTests
{
    [Fact]
    public async Task SettingsUpgradeRetiredSqlPathWithoutChangingSyncSchedule()
    {
        var time = TimeProvider.System;
        var procurement = new InMemoryU9ProcurementRepository();
        var original = await procurement.GetSettingsAsync(default);
        var service = new U9ProcurementService(procurement, new InMemoryMaterialRepository(time),
            global::Upton.Pdm.Domain.Tests.BusinessTestRepository.Create(time), new InMemoryProjectPlanningRepository(), null!, null!, null!, time);
        var settings = await service.GetSettingsAsync("admin", UserRole.Administrator, default);
        Assert.Equal("/webapi/CommonEntity/Query", settings.QueryPath);
        Assert.Equal(original.AutoSyncEnabled, settings.AutoSyncEnabled);
        Assert.Equal(original.SyncIntervalMinutes, settings.SyncIntervalMinutes);
    }

    [Fact]
    public async Task ListProjectUsesCurrentImpactStageWithoutChangingPublishedDemand()
    {
        var time = TimeProvider.System;
        var repository = global::Upton.Pdm.Domain.Tests.BusinessTestRepository.Create(time);
        var project = Assert.Single(await repository.ListProjectsAsync(default));
        var itemId = Guid.NewGuid();
        var publishedFile = new BomFileReference(Guid.NewGuid(), Guid.NewGuid(), "Drawing2D", "采购V01.pdf", 1, 10, new string('A',64), "标准化", time.GetUtcNow(), "标准物料", "图纸");
        var publishedItem = new BomItem(
            itemId, project.Id, BomKind.Standard, 1, "STD-001", "已发布名称", 2, "001", null, "M6", "A", true)
        {
            ImpactStage = ProjectPlanStage.Commissioning,
            Files = [publishedFile]
        };
        await repository.ReplaceBomAsync(project.Id, BomKind.Standard,
        [
            publishedItem with
            {
                Name = "当前名称",
                Quantity = 99,
                Files = [publishedFile with { Id = Guid.NewGuid(), FileName = "当前V02.pdf", VersionNumber = 2 }],
                ImpactStage = ProjectPlanStage.Assembly
            }
        ], default);
        await repository.CreateReleasePackageAsync(new ReleasePackage(
            Guid.NewGuid(), project.Id, "RP-IMPACT-001", ReleasePackageState.Published, Guid.NewGuid(),
            "A", "A", [], time.GetUtcNow().AddMinutes(-1), time.GetUtcNow(), "D:\\Release\\RP-IMPACT-001")
        {
            Scope = ReleaseScope.StandardFormal,
            StandardBomSnapshot = [publishedItem]
        }, default);

        var procurement = new InMemoryU9ProcurementRepository();
        var lastSuccess = time.GetUtcNow().AddDays(-8);
        await procurement.ReplaceSnapshotAsync(Guid.NewGuid(), [], lastSuccess, default);
        await procurement.SaveRunAsync(new(Guid.NewGuid(), "Scheduled", U9InventorySyncStatus.Interrupted,
            0, 0, 0, null, time.GetUtcNow().AddMinutes(-15), time.GetUtcNow()), default);
        var service = new U9ProcurementService(
            procurement,
            new InMemoryMaterialRepository(time),
            repository,
            new InMemoryProjectPlanningRepository(),
            null!,
            null!,
            null!,
            time);

        var result = await service.ListProjectAsync(project.Id, "admin", UserRole.Administrator, default);

        Assert.Equal(lastSuccess, result.LastSuccessfulRefreshAt);
        Assert.Equal("Interrupted", result.ProcurementSyncStatus);
        Assert.Contains("中断", result.LastRefreshError);
        Assert.True(result.SnapshotPredatesRelease);
        var row = Assert.Single(result.Items);
        Assert.Equal(ProjectPlanStage.Assembly, row.ImpactStage);
        Assert.Equal(2, row.Quantity);
        Assert.Equal("已发布名称", row.MaterialName);
        Assert.Equal(publishedFile, Assert.Single(row.Files));
        Assert.Equal(publishedFile, Assert.Single(await service.ListPublishedFilesAsync(project.Id, "STD-001", "admin", UserRole.Administrator, default)));
        Assert.Empty(await service.ListPublishedFilesAsync(project.Id, "其他料号", "admin", UserRole.Administrator, default));
    }

    [Fact]
    public async Task ListProjectTakesAssemblyAndCommissioningStartDatesFromPlanStageTasks()
    {
        var time = TimeProvider.System;
        var repository = global::Upton.Pdm.Domain.Tests.BusinessTestRepository.Create(time);
        var project = Assert.Single(await repository.ListProjectsAsync(default));
        await repository.ReplaceBomAsync(project.Id, BomKind.Standard,
        [
            new BomItem(Guid.NewGuid(), project.Id, BomKind.Standard, 1, "STD-002", "装配件", 1, "001", null, "M6", "A", true)
        ], default);
        await repository.CreateReleasePackageAsync(new ReleasePackage(
            Guid.NewGuid(), project.Id, "RP-STAGE-001", ReleasePackageState.Published, Guid.NewGuid(),
            "A", "A", [], time.GetUtcNow().AddMinutes(-1), time.GetUtcNow(), "D:\\Release\\RP-STAGE-001")
        {
            Scope = ReleaseScope.StandardFormal,
            StandardBomSnapshot = await repository.GetBomAsync(project.Id, BomKind.Standard, default)
        }, default);

        var plans = new InMemoryProjectPlanningRepository();
        ProjectPlanTask Task(string stage, string name, DateOnly start) =>
            new(Guid.NewGuid(), name, stage, null, 3, start, start.AddDays(2), null, null, null, null, 0,
                ProjectPlanTaskStatus.NotStarted, [], 1, false, true, 10);
        await plans.SavePlanAsync(new ProjectPlan(
            Guid.NewGuid(), project.Id, Guid.NewGuid(), "标准模板", ProjectPlanStage.Assembly, null, null,
            new DateOnly(2026, 9, 1), new DateOnly(2026, 10, 31), new DateOnly(2026, 10, 31), 0,
            [
                Task(ProjectPlanStage.Design, "机械设计与内部评审", new DateOnly(2026, 9, 1)),
                Task(ProjectPlanStage.Assembly, "设备装配", new DateOnly(2026, 9, 20)),
                Task(ProjectPlanStage.Assembly, "装配补件", new DateOnly(2026, 9, 24)),
                Task(ProjectPlanStage.Commissioning, "厂内调试", new DateOnly(2026, 10, 2))
            ],
            "admin", time.GetUtcNow(), "admin", time.GetUtcNow(), 0), null, null, default);

        var service = new U9ProcurementService(
            new InMemoryU9ProcurementRepository(),
            new InMemoryMaterialRepository(time),
            repository,
            plans,
            null!,
            null!,
            null!,
            time);

        var result = await service.ListProjectAsync(project.Id, "admin", UserRole.Administrator, default);

        var row = Assert.Single(result.Items);
        Assert.Equal(new DateOnly(2026, 9, 20), row.AssemblyStartDate);
        Assert.Equal(new DateOnly(2026, 10, 2), row.CommissioningStartDate);
    }
}
