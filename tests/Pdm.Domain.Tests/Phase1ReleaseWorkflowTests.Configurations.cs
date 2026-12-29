using Upton.Pdm.Application;
using Upton.Pdm.Infrastructure;

namespace Upton.Pdm.Domain.Tests;

public sealed partial class Phase1ReleaseWorkflowTests
{
    [Fact]
    public async Task BomSetConfigurationSurvivesReconciliationButStillRejectsStaleEditsAndChangedQuantities()
    {
        var repository = BusinessTestRepository.Create(TimeProvider.System);
        var workflow = new PdmWorkflowService(repository, new UnusedFileStorage(), new RecordingPublisher(), TimeProvider.System);
        var item = (await repository.GetBomAsync(ProjectId, BomKind.Standard, default)).First() with
        {
            Quantity = 2, ReconciliationStatus = "AutoAdded", ReconciliationNote = "图档新增"
        };
        Task<BomSetConfigurations> Read() => workflow.ReadBomSetConfigurationsAsync(ProjectId, BomKind.Standard,
            "admin", UserRole.Administrator, default);
        Task<BomSetConfigurations> Save(BomSetConfigurations request) => workflow.SaveBomSetConfigurationsAsync(
            ProjectId, BomKind.Standard, request, "admin", UserRole.Administrator, default);
        await repository.ReplaceBomAsync(ProjectId, BomKind.Standard, [item], default);
        var saved = await Save(await Read());
        var matched = item with
        {
            ReconciliationStatus = "SourceMatched", ReconciliationNote = "已核对",
            ReconciliationUpdatedBy = "admin", ReconciliationUpdatedAt = DateTimeOffset.UtcNow,
            PropertyWritebackStatus = CadPropertyWritebackStatus.Pending
        };
        await repository.ReplaceBomAsync(ProjectId, BomKind.Standard, [matched], default);
        var checkedSheet = await Read();
        Assert.False(checkedSheet.BomChanged);
        Assert.Equal(saved.Revision, checkedSheet.Revision);
        Assert.NotEqual(saved.BomFingerprint, checkedSheet.BomFingerprint);
        await Assert.ThrowsAsync<PdmConflictException>(() => Save(saved));
        foreach (var changed in new[] { matched with { Quantity = 3 }, matched with { Material = "新材料" },
                     matched with { ReconciliationStatus = "ManualOverrideMismatch" } })
        {
            await repository.ReplaceBomAsync(ProjectId, BomKind.Standard, [changed], default);
            Assert.True((await Read()).BomChanged);
        }
    }

    [Fact]
    public async Task BomSetConfigurationPersistsPerCategoryAndRejectsConcurrentOrInvalidEdits()
    {
        var repository = BusinessTestRepository.Create(TimeProvider.System);
        var workflow = new PdmWorkflowService(repository, new UnusedFileStorage(), new RecordingPublisher(), TimeProvider.System);
        var item = (await repository.GetBomAsync(ProjectId, BomKind.Standard, default)).First() with { Quantity = 2 };
        await repository.ReplaceBomAsync(ProjectId, BomKind.Standard, [item], default);
        await workflow.UpdateBomMultiplierAsync(ProjectId, BomKind.Standard, 4, 1, "admin", UserRole.Administrator, default);
        Task<BomSetConfigurations> Read() => workflow.ReadBomSetConfigurationsAsync(ProjectId, BomKind.Standard,
            "admin", UserRole.Administrator, default);
        Task<BomSetConfigurations> Save(BomSetConfigurations request) => workflow.SaveBomSetConfigurationsAsync(
            ProjectId, BomKind.Standard, request, "admin", UserRole.Administrator, default);
        var defaults = await Read();
        var standard = Assert.Single(defaults.Configurations);
        Assert.Equal("标准配置", standard.Name);
        Assert.Equal(4, standard.Sets);
        Assert.Equal(2, Assert.Single(standard.Items).Quantity);
        Assert.Equal(standard.Id, Assert.Single((await Read()).Configurations).Id);
        Assert.Equal(0, defaults.Revision);
        var special = new BomSetConfiguration(Guid.NewGuid(), "专用配置", 1, [new(item.Id, 3)]);
        await Assert.ThrowsAsync<PdmRuleException>(() => Save(defaults with { Configurations = [standard, special] }));
        await Assert.ThrowsAsync<PdmRuleException>(() => Save(defaults with
        {
            Configurations = [standard with { Items = [new(Guid.NewGuid(), 1)] }]
        }));
        await Assert.ThrowsAsync<PdmRuleException>(() => Save(defaults with
        {
            Configurations = [standard with { Items = [new(item.Id, 1.23456m)] }]
        }));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => workflow.ReadBomSetConfigurationsAsync(
            ProjectId, BomKind.Standard, "not-a-user", UserRole.Administrator, default));
        var saved = await Save(defaults with { Configurations = [standard with { Sets = 3 }, special] });
        Assert.Equal(1, saved.Revision);
        await Assert.ThrowsAsync<PdmConflictException>(() => Save(defaults));
        var retried = await Read();
        Assert.Equal(1, retried.Revision);
        Assert.Equal(3, Assert.Single(retried.Configurations[1].Items).Quantity);
        Assert.Equal(2, Assert.Single(retried.AvailableItems).Quantity);
        Assert.Equal(0, (await workflow.ReadBomSetConfigurationsAsync(ProjectId, BomKind.NonStandard,
            "admin", UserRole.Administrator, default)).Revision);
        await repository.ReplaceBomAsync(ProjectId, BomKind.Standard, [item with { Quantity = 4 }], default);
        await Assert.ThrowsAsync<PdmConflictException>(() => Save(saved));
        var changed = await Read();
        Assert.True(changed.BomChanged);
        Assert.Equal(2, Assert.Single(changed.Configurations[1].Items).BomQuantity);
        Assert.Equal(4, Assert.Single(changed.AvailableItems).Quantity);
        await Assert.ThrowsAsync<PdmConflictException>(() => workflow.PreviewSetReleaseAsync(ProjectId, BomKind.Standard,
            new(special.Id, changed.Revision, 1, changed.BomFingerprint), "admin", default));
        var accepted = await Save(changed);
        Assert.False(accepted.BomChanged);
        Assert.Equal(4, Assert.Single(accepted.Configurations[1].Items).BomQuantity);
        Assert.Equal(3, Assert.Single(accepted.Configurations[1].Items).Quantity);
    }

    [Fact]
    public async Task BomSetConfigurationRechecksPreviewAndPublishesConsecutiveBatchesWithEarlyCredit()
    {
        var repository = BusinessTestRepository.Create(TimeProvider.System);
        await ConfigureApprovalWorkflowsAsync(repository);
        var workflow = new PdmWorkflowService(repository, new UnusedFileStorage(), new RecordingPublisher(), TimeProvider.System);
        var first = (await repository.GetBomAsync(ProjectId, BomKind.Standard, default)).First() with { Quantity = 2 };
        var secondId = Guid.NewGuid();
        var second = first with { Id = secondId, ReleaseTrackingId = secondId, Sequence = 2, Quantity = 1 };
        await repository.ReplaceBomAsync(ProjectId, BomKind.Standard, [first, second], default);
        await workflow.UpdateBomMultiplierAsync(ProjectId, BomKind.Standard, 3, 1, "admin", UserRole.Administrator, default);
        Task<BomSetConfigurations> Read() => workflow.ReadBomSetConfigurationsAsync(ProjectId, BomKind.Standard, "admin", UserRole.Administrator, default);
        Task<BomSetConfigurations> Save(BomSetConfigurations request) => workflow.SaveBomSetConfigurationsAsync(ProjectId, BomKind.Standard, request, "admin", UserRole.Administrator, default);
        var early = await PublishThroughAllStepsAsync(workflow, await workflow.CreateScopedReleasePackageAsync(
            ProjectId, null, "", "", "", "未指定", null, ReleaseScope.StandardLongLead, [first.Id, second.Id],
            "admin", UserRole.Administrator, default, selectedBomItemQuantities: new Dictionary<Guid, decimal> { [first.Id] = 1m, [second.Id] = 1m }));
        var defaults = await Read();
        var standard = Assert.Single(defaults.Configurations);
        var special = new BomSetConfiguration(Guid.NewGuid(), "专用配置", 1, [new(first.Id, 5), new(second.Id, 1)]);
        var saved = await Save(defaults with { Configurations = [standard with { Sets = 2 }, special] });
        async Task<(ReleaseScope Scope, BomSetReleaseRequest Request)> Preview(BomSetConfigurations settings, Guid id)
        {
            var request = new BomSetReleaseRequest(id, settings.Revision, 1, settings.BomFingerprint);
            var preview = await workflow.PreviewSetReleaseAsync(ProjectId, BomKind.Standard, request, "admin", default);
            return (preview.Scope, request with { PreviewKey = preview.Selection.Configuration!.PreviewKey });
        }
        Task<ReleasePackage> Create((ReleaseScope Scope, BomSetReleaseRequest Request) preview) =>
            workflow.CreateScopedReleasePackageAsync(ProjectId, null, "", "",
                preview.Scope == ReleaseScope.StandardFormal ? "" : "设计问题 / 设计变更", "未指定", null,
                preview.Scope, [], "admin", UserRole.Administrator, default, setRequest: preview.Request);
        var outdated = await Preview(saved, standard.Id);
        saved = await Save(saved with { Configurations = [saved.Configurations[0], special with { Name = "特殊设备" }] });
        await Assert.ThrowsAsync<PdmConflictException>(() => Create(outdated));
        var firstDraft = await Create(await Preview(saved, standard.Id));
        var frozen = Assert.Single(firstDraft.SetSelection!.Configuration!.Rows);
        Assert.Equal(2, frozen.SourceBomItemIds.Count);
        Assert.Equal(2m, frozen.CreditedQuantity);
        Assert.Equal(1m, frozen.Quantity);
        var formal = await PublishThroughAllStepsAsync(workflow, firstDraft);
        Assert.Equal(ReleasePackageState.Published, formal.State);
        Assert.Equal(1m, Assert.Single(BomReleaseAggregation.BuildForHistory(formal, [early]).PurchaseDemand).Quantity);
        var afterFirst = await Read();
        Assert.Equal(1, afterFirst.Configurations[0].PublishedSets);
        Assert.Equal(0, afterFirst.Configurations[1].PublishedSets);
        var next = await PublishThroughAllStepsAsync(workflow, await Create(await Preview(afterFirst, special.Id)));
        Assert.Equal(ReleasePackageState.Published, next.State);
        Assert.Equal(6m, Assert.Single(BomReleaseAggregation.BuildForHistory(next, [early, formal]).PurchaseDemand).Quantity);
        var final = await Read();
        Assert.Equal(1, final.Configurations[0].PublishedSets);
        Assert.Equal(1, final.Configurations[1].PublishedSets);
        await Assert.ThrowsAsync<PdmRuleException>(() => Preview(final, special.Id));
        await Assert.ThrowsAsync<PdmRuleException>(() => Save(final with { Configurations = [standard] }));
        var last = await PublishThroughAllStepsAsync(workflow, await Create(await Preview(final, standard.Id)));
        Assert.Equal(3m, Assert.Single(BomReleaseAggregation.BuildForHistory(last, [early, formal, next]).PurchaseDemand).Quantity);
    }
}
