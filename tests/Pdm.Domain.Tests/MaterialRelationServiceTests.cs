using Upton.Pdm.Application;
using Upton.Pdm.Domain;
using Upton.Pdm.Infrastructure;

namespace Pdm.Domain.Tests;

public sealed partial class MaterialRelationServiceTests
{
    [Fact]
    public async Task MechanicalGrantCannotAddElectricalAccessoriesWithoutElectricalProjectPermission()
    {
        var clock = TimeProvider.System;
        var pdm = global::Upton.Pdm.Domain.Tests.BusinessTestRepository.CreateWithDeveloper(clock);
        await PermissionTestUsers.Ensure(pdm, ("admin", UserRole.Administrator), ("engineer", UserRole.Engineer));
        var materials = new InMemoryMaterialRepository(clock);
        var relations = new InMemoryMaterialRelationRepository();
        var service = new MaterialRelationService(relations, materials, pdm, clock);
        var project = await pdm.CreateProjectAsync(new(
            $"PERM-REL-{Guid.NewGuid():N}", "配件权限验证", "admin", @"D:\PDM\PermissionRelation", @"D:\PDM\PermissionRelease"), "admin", default);
        await pdm.SetMainProjectStaffingAsync(project.Id, new("admin", [], ["engineer"]), "admin", default);
        await pdm.SetRolePermissionsAsync("Engineer", [PermissionCodes.BomEdit, PermissionCodes.BomMechanicalEdit, PermissionCodes.ProjectContentView], default);
        var motor = await AddApprovedMaterialAsync(materials, MaterialKind.Standard, "0102", "MOTOR", "电机");
        var controller = await AddApprovedMaterialAsync(materials, MaterialKind.Electrical, "0101", "CTRL", "控制器");
        var template = await SaveAndPublishAsync(service, motor, controller);
        var main = new BomItem(Guid.NewGuid(), project.Id, BomKind.Standard, 1, motor.MaterialCode, motor.Name, 1, "001", null, null, "W1", true);
        await pdm.ReplaceBomAsync(project.Id, BomKind.Standard, [main], default);
        var originalElectrical = await pdm.GetBomAsync(project.Id, BomKind.Electrical, default);
        var group = template.PublishedRevision!.Groups.Single();
        var commands = new[] { new ApplyMaterialRelationsCommand(main.Id, [new(group.Id, [group.Options.Single().Id])]) };
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.ApplyAsync(project.Id, commands, "engineer", UserRole.Engineer, default));
        Assert.Equal(originalElectrical, await pdm.GetBomAsync(project.Id, BomKind.Electrical, default));
        Assert.Empty(await relations.ListSelectionsAsync(project.Id, default));
        await pdm.SetRolePermissionsAsync("Engineer", [PermissionCodes.BomEdit, PermissionCodes.BomMechanicalEdit, PermissionCodes.BomElectricalEdit, PermissionCodes.ProjectContentView], default);
        await service.ApplyAsync(project.Id, commands, "engineer", UserRole.Engineer, default);
        Assert.Contains(await pdm.GetBomAsync(project.Id, BomKind.Electrical, default), item => item.Source == "MaterialRelation");
    }

    [Fact]
    public async Task UniqueAccessory_RequiresExplicitSelectionAndKeepsEachMainRowIndependent()
    {
        var clock = TimeProvider.System;
        var pdm = global::Upton.Pdm.Domain.Tests.BusinessTestRepository.CreateWithDeveloper(clock);
        var materials = new InMemoryMaterialRepository(clock);
        var relations = new InMemoryMaterialRelationRepository();
        var service = new MaterialRelationService(relations, materials, pdm, clock);
        var project = await pdm.CreateProjectAsync(new(
            $"REL-{Guid.NewGuid():N}", "配套物料测试", "admin", @"D:\PDM\RelationTest", @"D:\PDM\RelationRelease"), "admin", default);
        var motorA = await AddApprovedMaterialAsync(materials, MaterialKind.Standard, "0102", "MOTOR-A", "电机A");
        var motorB = await AddApprovedMaterialAsync(materials, MaterialKind.Standard, "0102", "MOTOR-B", "电机B");
        var controller = await AddApprovedMaterialAsync(materials, MaterialKind.Electrical, "0101", "CTRL-01", "共用控制器");

        var publishedA = await SaveAndPublishAsync(service, motorA, controller);
        var publishedB = await SaveAndPublishAsync(service, motorB, controller);
        Assert.NotEqual(publishedA.PublishedRevision!.Id, publishedB.PublishedRevision!.Id);
        Assert.Equal("适配 750W 电机", publishedA.PublishedRevision.Groups.Single().Options.Single().SelectionAdvice);
        Assert.Equal("CTRL-750", publishedA.PublishedRevision.Groups.Single().Options.Single().Specification);
        Assert.Equal("UPTON", publishedA.PublishedRevision.Groups.Single().Options.Single().Brand);

        var mainA = new BomItem(Guid.NewGuid(), project.Id, BomKind.Standard, 1, motorA.MaterialCode, motorA.Name, 2, "001", null, null, "W1", true);
        var mainB = new BomItem(Guid.NewGuid(), project.Id, BomKind.Standard, 2, motorB.MaterialCode, motorB.Name, 3, "001", null, null, "W1", true);
        await pdm.ReplaceBomAsync(project.Id, BomKind.Standard, [mainA, mainB], default);

        var incomplete = await service.GetCompletenessAsync(project.Id, "admin", UserRole.Administrator, default);
        Assert.False(incomplete.IsComplete);
        Assert.All(incomplete.MainMaterials.SelectMany(item => item.Groups), group => Assert.Equal("待核对", group.Status));
        var blocked = await Assert.ThrowsAsync<PdmRuleException>(() => service.EnsureCompleteAsync(project.Id, default));
        Assert.Contains(motorA.MaterialCode, blocked.Message);
        Assert.Contains(motorB.MaterialCode, blocked.Message);
        Assert.Contains("第1行", blocked.Message);
        Assert.Contains("第2行", blocked.Message);
        Assert.Contains("控制器", blocked.Message);

        var unchanged = await service.ApplyAsync(project.Id,
        [
            new ApplyMaterialRelationsCommand(mainA.Id, []),
            new ApplyMaterialRelationsCommand(mainB.Id, [])
        ], "admin", UserRole.Administrator, default);
        Assert.False(unchanged.IsComplete);
        Assert.DoesNotContain(await pdm.GetBomAsync(project.Id, BomKind.Electrical, default), item => item.Source == "MaterialRelation");

        var groupA = publishedA.PublishedRevision!.Groups.Single();
        var groupB = publishedB.PublishedRevision!.Groups.Single();
        var result = await service.ApplyAsync(project.Id,
        [
            new ApplyMaterialRelationsCommand(mainA.Id, [new MaterialRelationChoice(groupA.Id, [groupA.Options.Single().Id])]),
            new ApplyMaterialRelationsCommand(mainB.Id, [new MaterialRelationChoice(groupB.Id, [groupB.Options.Single().Id])])
        ], "admin", UserRole.Administrator, default);

        Assert.True(result.IsComplete);
        Assert.Equal(2, result.MainMaterialCount);
        var accessoryRows = (await pdm.GetBomAsync(project.Id, BomKind.Electrical, default))
            .Where(item => item.Source == "MaterialRelation" && item.DrawingNumber == controller.MaterialCode)
            .OrderBy(item => item.Quantity)
            .ToArray();
        Assert.Equal(2, accessoryRows.Length);
        Assert.Equal(new[] { mainA.Id, mainB.Id }.Order(), accessoryRows.Select(item => item.RelationMainBomItemId!.Value).Order());
        Assert.Equal(2, BomSummaryProjection.Group(accessoryRows).Count);
        Assert.Equal([2m, 3m], accessoryRows.Select(item => item.Quantity).ToArray());
        Assert.Equal(2, accessoryRows.Select(item => item.Id).Distinct().Count());
        Assert.Equal(2, (await relations.ListSelectionsAsync(project.Id, default)).Count);
        await service.EnsureCompleteAsync(project.Id, default);

        // 只有主物料自身的内容变化才要求重新核对，且只影响该行。
        await pdm.ReplaceBomAsync(project.Id, BomKind.Standard, [mainA with { Brand = "UPTON" }, mainB], default);
        var stale = await service.GetCompletenessAsync(project.Id, "admin", UserRole.Administrator, default);
        Assert.False(stale.IsComplete);
        Assert.False(stale.MainMaterials.Single(item => item.MainBomItemId == mainA.Id).IsComplete);
        Assert.Contains("重新核对", stale.MainMaterials.Single(item => item.MainBomItemId == mainA.Id).Groups.Single().Status);
        Assert.True(stale.MainMaterials.Single(item => item.MainBomItemId == mainB.Id).IsComplete);
        await Assert.ThrowsAsync<PdmRuleException>(() => service.EnsureCompleteAsync(project.Id, default));
        var rechecked = await service.ApplyAsync(project.Id,
        [
            new ApplyMaterialRelationsCommand(mainA.Id, [new MaterialRelationChoice(groupA.Id, [groupA.Options.Single().Id])]),
            new ApplyMaterialRelationsCommand(mainB.Id, [new MaterialRelationChoice(groupB.Id, [groupB.Options.Single().Id])])
        ], "admin", UserRole.Administrator, default);
        Assert.True(rechecked.IsComplete);
        Assert.True((await service.GetCompletenessAsync(project.Id, "admin", UserRole.Administrator, default)).IsComplete);
        Assert.Equal(2, (await pdm.GetBomAsync(project.Id, BomKind.Electrical, default)).Count);

        await pdm.ReplaceBomAsync(project.Id, BomKind.Standard, [mainA with { Brand = "UPTON", Quantity = 2.0000m, ReconciliationUpdatedAt = DateTimeOffset.UtcNow }, mainB], default);
        Assert.True((await service.GetCompletenessAsync(project.Id, "admin", UserRole.Administrator, default)).IsComplete);
        // 普通保存不允许删除主料 B 却单独保留其生成配件。
        BomItem[] keepA = [mainA with { Brand = "UPTON", Remark = "设计备注变更" }];
        await Assert.ThrowsAsync<PdmRuleException>(() => pdm.ReplaceBomAsync(project.Id, BomKind.Standard, keepA, default));
        Assert.Equal(2, (await pdm.GetBomAsync(project.Id, BomKind.Standard, default)).Count);
        // 模拟升级前的孤立配件。项目级应拦截，A 是不同配置且选配明确，独立送审可继续。
        var historical = await pdm.GetBomItemsForUpdateAsync(project.Id, BomKind.Electrical, default);
        await pdm.ReplaceBomAsync(project.Id, BomKind.Electrical, [], default);
        await pdm.ReplaceBomAsync(project.Id, BomKind.Standard, keepA, default);
        await pdm.ReplaceBomAsync(project.Id, BomKind.Electrical, historical, default);
        var orphan = await service.GetCompletenessAsync(project.Id, "admin", UserRole.Administrator, default);
        Assert.False(orphan.IsComplete);
        Assert.Single(orphan.IntegrityIssues);
        Assert.True(Assert.Single(orphan.MainMaterials).IsComplete);
        await service.EnsureCompleteAsync(project.Id, [mainA.Id], default);

        var extra = mainB with { Id = Guid.NewGuid(), DrawingNumber = "UNRELATED", Sequence = 3 };
        await pdm.ReplaceBomAsync(project.Id, BomKind.Standard, [mainA with { Brand = "UPTON", Remark = "设计备注变更" }, mainB, extra], default);
        Assert.True((await service.GetCompletenessAsync(project.Id, "admin", UserRole.Administrator, default)).IsComplete);

        // 主物料数量变化会让已选配件的数量失效，必须重新核对。
        await pdm.ReplaceBomAsync(project.Id, BomKind.Standard, [mainA with { Brand = "UPTON", Remark = "设计备注变更", Quantity = 3.0000m }, mainB, extra], default);
        var quantityChanged = await service.GetCompletenessAsync(project.Id, "admin", UserRole.Administrator, default);
        Assert.False(quantityChanged.IsComplete);
        Assert.Contains("数量不匹配", quantityChanged.MainMaterials.Single(item => item.MainBomItemId == mainA.Id).Groups.Single().Status);
    }

    [Fact]
    public async Task LegacyProjectWideFingerprintReview_IsNotTreatedAsPending()
    {
        var clock = TimeProvider.System;
        var pdm = global::Upton.Pdm.Domain.Tests.BusinessTestRepository.CreateWithDeveloper(clock);
        var materials = new InMemoryMaterialRepository(clock);
        var relations = new InMemoryMaterialRelationRepository();
        var service = new MaterialRelationService(relations, materials, pdm, clock);
        var project = await pdm.CreateProjectAsync(new(
            $"REL-{Guid.NewGuid():N}", "旧指纹兼容测试", "admin", @"D:\PDM\RelationTest", @"D:\PDM\RelationRelease"), "admin", default);
        var motor = await AddApprovedMaterialAsync(materials, MaterialKind.Standard, "0102", "MOTOR-A", "电机A");
        var controller = await AddApprovedMaterialAsync(materials, MaterialKind.Electrical, "0101", "CTRL-01", "控制器");
        var published = await SaveAndPublishAsync(service, motor, controller);
        var main = new BomItem(Guid.NewGuid(), project.Id, BomKind.Standard, 1, motor.MaterialCode, motor.Name, 2, "001", null, null, "W1", true);
        await pdm.ReplaceBomAsync(project.Id, BomKind.Standard, [main], default);
        var group = published.PublishedRevision!.Groups.Single();

        var applied = await service.ApplyAsync(project.Id,
            [new ApplyMaterialRelationsCommand(main.Id, [new MaterialRelationChoice(group.Id, [group.Options.Single().Id])])],
            "admin", UserRole.Administrator, default);
        Assert.True(applied.IsComplete);
        Assert.StartsWith("R2-", Assert.Single(await relations.ListReviewsAsync(project.Id, default)).BomFingerprint);

        // 历史review保存的是整个项目BOM的指纹（无前缀），升级后不应被判定为待核对。
        var legacy = (await relations.ListReviewsAsync(project.Id, default))
            .Select(review => review with { BomFingerprint = new string('A', 64) }).ToArray();
        await relations.ReplaceReviewsAsync(project.Id, main.Id, legacy, default);
        Assert.True((await service.GetCompletenessAsync(project.Id, "admin", UserRole.Administrator, default)).IsComplete);
    }

    [Fact]
    public async Task NoAccessoryConfirmation_IsRecordedAndQuantityChangeReturnsToPending()
    {
        var clock = TimeProvider.System;
        var pdm = global::Upton.Pdm.Domain.Tests.BusinessTestRepository.CreateWithDeveloper(clock);
        var materials = new InMemoryMaterialRepository(clock);
        var relations = new InMemoryMaterialRelationRepository();
        var service = new MaterialRelationService(relations, materials, pdm, clock);
        var project = await pdm.CreateProjectAsync(new(
            $"REL-{Guid.NewGuid():N}", "无需配套测试", "admin", @"D:\PDM\RelationTest", @"D:\PDM\RelationRelease"), "admin", default);
        var motor = await AddApprovedMaterialAsync(materials, MaterialKind.Standard, "0102", "MOTOR-A", "电机A");
        var controller = await AddApprovedMaterialAsync(materials, MaterialKind.Electrical, "0101", "CTRL-01", "控制器");
        var published = await SaveAndPublishAsync(service, motor, controller);
        var main = new BomItem(Guid.NewGuid(), project.Id, BomKind.Standard, 1, motor.MaterialCode, motor.Name, 2, "001", null, null, "W1", true);
        await pdm.ReplaceBomAsync(project.Id, BomKind.Standard, [main], default);
        var group = published.PublishedRevision!.Groups.Single();

        var reviewed = await service.ApplyAsync(project.Id,
            [new ApplyMaterialRelationsCommand(main.Id, [new MaterialRelationChoice(group.Id, [], true, "仅补充主物料")])],
            "admin", UserRole.Administrator, default);

        var groupCheck = Assert.Single(Assert.Single(reviewed.MainMaterials).Groups);
        Assert.True(groupCheck.IsComplete);
        Assert.Equal("已确认无需", groupCheck.Status);
        Assert.Equal(MaterialRelationReviewDecision.NoAccessory, groupCheck.ReviewDecision);
        Assert.Equal("仅补充主物料", groupCheck.ReviewReason);
        Assert.Empty(await relations.ListSelectionsAsync(project.Id, default));
        await service.EnsureCompleteAsync(project.Id, default);

        await pdm.ReplaceBomAsync(project.Id, BomKind.Standard, [main with { Quantity = 3 }], default);
        var changed = await service.GetCompletenessAsync(project.Id, "admin", UserRole.Administrator, default);
        var changedGroup = Assert.Single(Assert.Single(changed.MainMaterials).Groups);
        Assert.False(changedGroup.IsComplete);
        Assert.Equal("待核对", changedGroup.Status);
        await Assert.ThrowsAsync<PdmRuleException>(() => service.EnsureCompleteAsync(project.Id, default));
    }

    private static async Task<MaterialRelationTemplate> SaveAndPublishAsync(MaterialRelationService service, PdmMaterial main, PdmMaterial accessory, bool autoSelectUnique = false)
    {
        var draft = await service.SaveDraftAsync(null, new(
            main.Id,
            $"{main.Name}标准配套",
            "初版",
            null,
            [new SaveMaterialRelationGroupCommand(
                "控制器", true, MaterialRelationSelectionMode.Single, 1, 1, autoSelectUnique, 1,
                [new SaveMaterialRelationOptionCommand(accessory.Id, MaterialRelationQuantityMode.PerMainQuantity, 1, false, 1, " 适配 750W 电机 ")])]),
            "admin", UserRole.Administrator, default);
        return await service.PublishAsync(draft.Id, draft.DraftRevision!.Id, draft.DraftRevision.RowVersion, "admin", UserRole.Administrator, default);
    }

    private static async Task<PdmMaterial> AddApprovedMaterialAsync(
        InMemoryMaterialRepository repository,
        MaterialKind kind,
        string categoryCode,
        string code,
        string name)
    {
        var category = await repository.FindCategoryAsync(categoryCode, default) ?? throw new InvalidOperationException();
        var now = DateTimeOffset.UtcNow;
        var material = new PdmMaterial(
            Guid.NewGuid(), code, name, kind, MaterialSupplyMode.Purchase, "001", code == "CTRL-01" ? "CTRL-750" : null, null, null, code == "CTRL-01" ? "UPTON" : null, null,
            null, null, null, MaterialApprovalStatus.Approved, "admin", now, categoryCode, null, code,
            MaterialSyncStatus.Succeeded, "admin", now, "admin", now, 1, categoryCode, U9SyncConfirmed: true);
        return await repository.CreateMaterialAsync(material, category, default);
    }
}
