using Upton.Pdm.Application;
using Upton.Pdm.Domain;
using Upton.Pdm.Infrastructure;

namespace Pdm.Domain.Tests;

public sealed partial class MaterialRelationServiceTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CopyFrozenLinksUsesNewOwnersAndRequiresFreshReview(bool broken)
    {
        var now = DateTimeOffset.UtcNow;
        var clock = TimeProvider.System;
        var pdm = global::Upton.Pdm.Domain.Tests.BusinessTestRepository.Create(clock);
        var materials = new InMemoryMaterialRepository(clock);
        var store = new InMemoryMaterialRelationRepository();
        var service = new MaterialRelationService(store, materials, pdm, clock);
        var motor = await AddApprovedMaterialAsync(materials, MaterialKind.Standard, "0102", "MOTOR-COPY", "电机");
        var accessory = await AddApprovedMaterialAsync(materials, MaterialKind.Standard, "0102", "CTRL-COPY", "配件");
        var template = await SaveAndPublishAsync(service, motor, accessory);
        var source = await pdm.CreateProjectAsync(new("LINK-A", "源项目", "admin", "vault-a", "release-a"), "admin", default);
        var target = await pdm.CreateProjectAsync(new("LINK-B", "目标项目", "admin", "vault-b", "release-b"), "admin", default);
        var main = new BomItem(Guid.NewGuid(), source.Id, BomKind.Standard, 1, motor.MaterialCode, motor.Name, 2, "001", null, null, "W1", true);
        await pdm.ReplaceBomAsync(source.Id, BomKind.Standard, [main], default);
        var group = template.PublishedRevision!.Groups.Single();
        ApplyMaterialRelationsCommand Select(Guid id) => new(id, [new(group.Id, [group.Options.Single().Id])]);
        const UserRole role = UserRole.Administrator;
        await service.ApplyAsync(source.Id, [Select(main.Id)], "admin", role, default);
        var frozen = await pdm.GetBomAsync(source.Id, BomKind.Standard, default);
        var old = frozen.Single(row => row.Source == "MaterialRelation");
        var package = new ReleasePackage(Guid.NewGuid(), source.Id, "S1", ReleasePackageState.Published, null, "", "", [], now, now, null)
        {
            Scope = ReleaseScope.StandardFormal,
            StandardBomSnapshot = broken ? [old] : frozen, CreatesManufacturingBaseline = false
        };
        await pdm.CreateReleasePackageAsync(package, default);
        // Editing the source after release must not change the copy.
        await service.ApplyAsync(source.Id, [new(main.Id, [new(group.Id, [], true, "内部已备件")])], "admin", role, default);
        var copy = new ProjectCopyService(pdm, null!, new InMemoryProjectFileRepository(clock), null!,
            new InMemoryValidationPlanRepository(), clock, service);
        var options = new ProjectCopyOptions(false, false, true, false, []);
        var preview = await copy.PreviewAsync(source.Id, target.Id, options, "admin", role, default);
        options = options with { DesignReviewToken = preview.DesignReviewToken };
        if (broken)
        {
            Assert.Contains(preview.BlockingReasons, text => text.Contains("无法唯一核实"));
            await Assert.ThrowsAsync<PdmConflictException>(() => copy.ExecuteAsync(source.Id, target.Id, options, "admin", role, default));
            Assert.Empty(await pdm.GetBomAsync(target.Id, BomKind.Standard, default));
            Assert.Empty(await store.ListSelectionsAsync(target.Id, default));
            return;
        }
        Assert.True(preview.CanExecute, string.Join(",", preview.BlockingReasons));
        await copy.ExecuteAsync(source.Id, target.Id, options, "admin", role, default);
        var rows = await pdm.GetBomAsync(target.Id, BomKind.Standard, default);
        var link = Assert.Single(await store.ListSelectionsAsync(target.Id, default));
        var copied = rows.Single(item => item.Source == "MaterialRelation");
        Assert.NotEqual(old.Id, copied.Id);
        Assert.Equal(copied.Id, link.AccessoryBomItemId);
        Assert.Equal(link.MainBomItemId, copied.RelationMainBomItemId);
        Assert.NotEqual(main.Id, link.MainBomItemId);
        Assert.Equal(old.Quantity, copied.Quantity);
        Assert.Empty(await store.ListReviewsAsync(target.Id, default));
        var pending = await service.GetCompletenessAsync(target.Id, "admin", role, default);
        Assert.Empty(pending.IntegrityIssues);
        Assert.False(pending.IsComplete);
        await Assert.ThrowsAsync<PdmRuleException>(() => service.EnsureCompleteAsync(target.Id, [copied.Id], default));
        await service.ApplyAsync(target.Id, [Select(link.MainBomItemId)], "admin", role, default);
        await service.EnsureCompleteAsync(target.Id, default);
        Assert.Single(await pdm.GetBomAsync(target.Id, BomKind.Standard, default), row => row.Source == "MaterialRelation");
        Assert.Empty(await store.ListSelectionsAsync(source.Id, default));
    }

    [Fact]
    public async Task CopiedKitReferencesAreIndependentAndStaleKitSelectionCannotEscapeScopedCheck()
    {
        var pdm = global::Upton.Pdm.Domain.Tests.BusinessTestRepository.Create(TimeProvider.System);
        var materials = new InMemoryMaterialRepository(TimeProvider.System);
        var kits = new InMemoryEngineeringKitRepository();
        var store = new InMemoryMaterialRelationRepository();
        var service = new MaterialRelationService(store, materials, pdm, TimeProvider.System, kits: kits);
        var a = await AddApprovedMaterialAsync(materials, MaterialKind.Standard, "0102", "KIT-A", "子料甲");
        var b = await AddApprovedMaterialAsync(materials, MaterialKind.Standard, "0102", "KIT-B", "子料乙");
        var accessory = await AddApprovedMaterialAsync(materials, MaterialKind.Standard, "0102", "KIT-ACC", "外接配件");
        var now = DateTimeOffset.UtcNow;
        var kitId = Guid.NewGuid(); var revisionId = Guid.NewGuid();
        var components = new[] { new EngineeringKitComponent(Guid.NewGuid(), revisionId, a.Id, a.MaterialCode, a.Name, 2, "001", false, 1),
            new EngineeringKitComponent(Guid.NewGuid(), revisionId, b.Id, b.MaterialCode, b.Name, 3, "001", false, 2) };
        var draft = new EngineeringKitRevision(revisionId, kitId, 1, EngineeringKitRevisionState.Draft, "初版", components, "admin", now, null, null);
        var kit = await kits.SaveDraftAsync(new(kitId, null, null, "HMI组合", "UPTON", null, null, [draft], "admin", now, "admin", now, 1), draft, null, default);
        Assert.DoesNotContain(await service.SearchMainOptionsAsync("HMI", "admin", UserRole.Administrator, default), row => row.MaterialId == kitId);
        kit = await kits.PublishAsync(kitId, kit.RowVersion, "admin", now, "UTJ-12", default);
        Assert.True(Assert.Single(await service.SearchMainOptionsAsync(kit.Model, "admin", UserRole.Administrator, default)).IsEngineeringKit);
        var relation = await service.SaveDraftAsync(null, new(kitId, "套件配套", null, null,
            [new("外接配件", true, MaterialRelationSelectionMode.Single, 1, 1, false, 1, [new(accessory.Id, MaterialRelationQuantityMode.PerMainQuantity, 2, false, 1)])], [kitId, a.Id]), "admin", UserRole.Administrator, default);
        var published = await service.PublishAsync(relation.Id, relation.DraftRevision!.Id, relation.DraftRevision.RowVersion, "admin", UserRole.Administrator, default);
        // Keep the ordinary material out of this BOM: the kit itself is configured once per reference.
        var project = await pdm.CreateProjectAsync(new("KIT-RELATION-QA", "套件关联验证", "admin", "vault", "release"), "admin", default);
        var reference = Guid.NewGuid();
        var rows = components.Select((component, index) => new BomItem(Guid.NewGuid(), project.Id, BomKind.Standard, index + 1,
            component.MaterialCode, component.MaterialName, component.Quantity * 3, "001", null, null, "W1", true) {
                EngineeringKitReferenceId = reference, EngineeringKitId = kitId, EngineeringKitRevisionId = revisionId,
                EngineeringKitCode = kit.Code, EngineeringKitComponentId = component.Id }).ToArray();
        // This test shares with another main without giving that component its own rule.
        relation = await service.SaveDraftAsync(relation.Id, new(kitId, "套件配套", null, null,
            [new("外接配件", true, MaterialRelationSelectionMode.Single, 1, 1, false, 1, [new(accessory.Id, MaterialRelationQuantityMode.PerMainQuantity, 2, false, 1)])], [kitId]), "admin", UserRole.Administrator, default);
        published = await service.PublishAsync(relation.Id, relation.DraftRevision!.Id, relation.DraftRevision.RowVersion, "admin", UserRole.Administrator, default);
        await pdm.ReplaceBomAsync(project.Id, BomKind.Standard, rows, default);
        var check = Assert.Single((await service.GetCompletenessAsync(project.Id, "admin", UserRole.Administrator, default)).MainMaterials);
        Assert.Equal(reference, check.MainBomItemId); Assert.Equal(3, check.MainQuantity);
        var group = published.PublishedRevision!.Groups.Single();
        var pending = await Assert.ThrowsAsync<PdmRuleException>(() => service.EnsureCompleteAsync(project.Id, default));
        Assert.Contains(kit.Code!, pending.Message);
        Assert.Contains(group.Name, pending.Message);
        await Assert.ThrowsAsync<PdmRuleException>(() => service.EnsureCompleteAsync(project.Id, [rows[0].Id], default));
        var applied = await service.ApplyAsync(project.Id, [new(reference, [new(group.Id, [group.Options.Single().Id])])], "admin", UserRole.Administrator, default);
        Assert.True(applied.IsComplete);
        var frozen = await pdm.GetBomAsync(project.Id, BomKind.Standard, default);
        var target = await pdm.CreateProjectAsync(new("NEW-KIT", "套件复制目标", "admin", "vault-b", "release-b"), "admin", default);
        await pdm.CreateReleasePackageAsync(new ReleasePackage(Guid.NewGuid(), project.Id, "S1", ReleasePackageState.Published,
            null, "", "", [], now, now, null) { Scope = ReleaseScope.StandardFormal, StandardBomSnapshot = frozen }, default);
        var copy = new ProjectCopyService(pdm, null!, new InMemoryProjectFileRepository(TimeProvider.System), null!,
            new InMemoryValidationPlanRepository(), TimeProvider.System, service);
        var options = new ProjectCopyOptions(false, false, true, false, []);
        var preview = await copy.PreviewAsync(project.Id, target.Id, options, "admin", UserRole.Administrator, default);
        Assert.True(preview.CanExecute, string.Join(",", preview.BlockingReasons));
        await copy.ExecuteAsync(project.Id, target.Id, options with { DesignReviewToken = preview.DesignReviewToken }, "admin", UserRole.Administrator, default);
        var link = Assert.Single(await store.ListSelectionsAsync(target.Id, default));
        var copied = await pdm.GetBomAsync(target.Id, BomKind.Standard, default);
        var members = copied.Where(item => item.EngineeringKitReferenceId.HasValue).ToArray();
        Assert.Equal(2, members.Length);
        Assert.All(members, row => Assert.Equal(link.MainBomItemId, row.EngineeringKitReferenceId));
        Assert.NotEqual(reference, link.MainBomItemId);
        await service.ApplyAsync(target.Id, [new(link.MainBomItemId, [new(group.Id, [link.OptionId])])], "admin", UserRole.Administrator, default);
        await service.EnsureCompleteAsync(target.Id, [members[0].Id], default);
        var current = await pdm.GetBomItemsForUpdateAsync(target.Id, BomKind.Standard, default);
        var stray = current.Single(item => item.Source == "MaterialRelation") with
            { Id = Guid.NewGuid(), Sequence = 4, RelationMainBomItemId = reference, Quantity = 2 };
        await pdm.ReplaceBomAsync(target.Id, BomKind.Standard, [.. current, stray], default);
        await store.ReplaceSelectionsAsync(target.Id, reference, [link with
            { MainBomItemId = reference, AccessoryBomItemId = stray.Id, ExpectedQuantity = stray.Quantity }], default);
        var issue = await Assert.ThrowsAsync<PdmRuleException>(() => service.EnsureCompleteAsync(target.Id, [members[0].Id], default));
        Assert.Contains("缺少唯一有效", issue.Message);
        Assert.Contains("数量2", issue.Message);
    }
}
