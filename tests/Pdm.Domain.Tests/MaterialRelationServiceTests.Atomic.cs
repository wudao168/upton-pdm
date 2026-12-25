using System.Reflection;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;
using Upton.Pdm.Infrastructure;

namespace Pdm.Domain.Tests;

public sealed partial class MaterialRelationServiceTests
{
    public class FailLastDraft : DispatchProxy
    {
        public IPdmRepository Target = null!;
        public bool Interrupt = true;
        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (Interrupt && method!.Name == nameof(IPdmRepository.ApplyBomBatchAsync) && args is not null)
            {
                var index = Array.FindIndex(args, value => value is MaterialRelationBomWrite);
                if (index >= 0 && args[index] is MaterialRelationBomWrite write)
                {
                    Interrupt = false;
                    args[index] = write with { Drafts = [.. write.Drafts, new(BomKind.Virtual, [], false)] };
                }
            }
            return method!.Invoke(Target, args);
        }
    }

    [Fact]
    public async Task DraftFailureRollsBackRetryIsIdempotentAndStaleBatchCannotOverride()
    {
        var pdm = global::Upton.Pdm.Domain.Tests.BusinessTestRepository.Create(TimeProvider.System);
        var proxy = DispatchProxy.Create<IPdmRepository,FailLastDraft>();
        ((FailLastDraft)proxy).Target = pdm;
        var materials = new InMemoryMaterialRepository(TimeProvider.System);
        var store = new InMemoryMaterialRelationRepository();
        var service = new MaterialRelationService(store, materials, proxy, TimeProvider.System);
        var project = await pdm.CreateProjectAsync(new($"ATOMIC-{Guid.NewGuid():N}", "选配回滚", "admin", "vault", "release"), "admin", default);
        await pdm.SetMainProjectStaffingAsync(project.Id, new("admin", [], ["engineer"]), "admin", default);
        await pdm.SetRolePermissionsAsync("Engineer", [PermissionCodes.BomEdit, PermissionCodes.BomMechanicalEdit,
            PermissionCodes.BomElectricalEdit, PermissionCodes.ProjectContentView, PermissionCodes.MaterialRelationView], default);
        var motor = await AddApprovedMaterialAsync(materials, MaterialKind.Standard, "0102", "MOTOR-A", "电机A");
        var a = await AddApprovedMaterialAsync(materials, MaterialKind.Electrical, "0101", "CTRL-A", "配件A");
        var template = await SaveAndPublishAsync(service, motor, a, autoSelectUnique: true);
        var main = new BomItem(Guid.NewGuid(), project.Id, BomKind.Standard, 1, motor.MaterialCode, motor.Name, 2,"001",null,null,"W1",true);
        var other = main with { Id = Guid.NewGuid(), Sequence = 2 };
        await pdm.ReplaceBomAsync(project.Id, BomKind.Standard, [main, other], default);
        var group = template.PublishedRevision!.Groups.Single();
        var state = await service.GetCompletenessAsync(project.Id, "admin", UserRole.Administrator, default);
        var old = await service.GetCompletenessAsync(project.Id, "engineer", UserRole.Engineer, default);
        var suggested = Assert.Single(state.MainMaterials.First().Groups);
        Assert.Equal(group.Options.Single().Id, suggested.SuggestedOptionId);
        Assert.Empty(suggested.SelectedOptionIds);
        Assert.False(suggested.IsComplete);
        var first = new ApplyMaterialRelationsCommand(main.Id, [new(group.Id, [group.Options.Single().Id])],
            ExpectedSelectionVersion: state.MainMaterials.First().SelectionVersion);
        var second = new ApplyMaterialRelationsCommand(other.Id, [new(group.Id, [], true, "现场已备件")],
            ExpectedSelectionVersion: old.MainMaterials.Last().SelectionVersion);
        var stale = second with { MainBomItemId = main.Id, ExpectedSelectionVersion = old.MainMaterials.First().SelectionVersion };
        var error = await Assert.ThrowsAsync<PdmRuleException>(() => service.ApplyAsync(project.Id, [first], "admin", UserRole.Administrator, default));
        Assert.Contains("独立版本控制", error.Message);
        Assert.Empty(await store.ListSelectionsAsync(project.Id, default));
        Assert.Empty(await store.ListReviewsAsync(project.Id, default));
        Assert.Empty(await pdm.ListBomVersionsAsync(project.Id, null, default));
        Assert.Empty(await pdm.GetBomAsync(project.Id, BomKind.Electrical, default));
        Assert.All(await pdm.GetBomAsync(project.Id, BomKind.Standard, default), row => Assert.Empty(row.RelationAllocations));
        await service.ApplyAsync(project.Id, [first], "admin", UserRole.Administrator, default);
        var count = pdm.BomBatchApplyCount;
        await service.ApplyAsync(project.Id, [first], "admin", UserRole.Administrator, default);
        Assert.Equal(count, pdm.BomBatchApplyCount);
        await Assert.ThrowsAsync<PdmConflictException>(() => service.ApplyAsync(project.Id, [second, stale], "engineer", UserRole.Engineer, default));
        Assert.Single(await store.ListReviewsAsync(project.Id, default));
        await service.ApplyAsync(project.Id, [second], "engineer", UserRole.Engineer, default);
        var row = Assert.Single(await pdm.GetBomAsync(project.Id, BomKind.Electrical, default));
        Assert.Equal(2, row.Quantity);
        await service.EnsureCompleteAsync(project.Id, default);
        var duplicate = row with { Id = Guid.NewGuid(), Sequence = 2 };
        await pdm.ReplaceBomAsync(project.Id, BomKind.Electrical, [row, duplicate], default);
        await Assert.ThrowsAsync<PdmRuleException>(() => service.EnsureCompleteAsync(project.Id, [main.Id], default));
        await Assert.ThrowsAsync<PdmRuleException>(() => service.EnsureCompleteAsync(project.Id, default));
        await pdm.ReplaceBomAsync(project.Id, BomKind.Electrical, [row, duplicate with { RelationMainBomItemId = null }], default);
        await Assert.ThrowsAsync<PdmRuleException>(() => service.EnsureCompleteAsync(project.Id, [main.Id], default));
        // 旧套件被移除后，配件仍指向已不存在的主料。新套件同类选配不能漏检这条重复需求。
        await pdm.ReplaceBomAsync(project.Id, BomKind.Electrical, [row, duplicate with { RelationMainBomItemId = Guid.NewGuid() }], default);
        await Assert.ThrowsAsync<PdmRuleException>(() => service.EnsureCompleteAsync(project.Id, [main.Id], default));
        await Assert.ThrowsAsync<PdmConflictException>(() => service.ApplyAsync(project.Id,
            [new(main.Id, [new(group.Id, [], true, "现场已备件")])], "admin", UserRole.Administrator, default));
        await pdm.ReplaceBomAsync(project.Id, BomKind.Electrical, [row, duplicate with { Source = "Manual", RelationMainBomItemId = null }], default);
        await service.EnsureCompleteAsync(project.Id, default);
    }
}
