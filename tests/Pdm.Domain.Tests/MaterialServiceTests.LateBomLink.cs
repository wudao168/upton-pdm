using Upton.Pdm.Application;
using Upton.Pdm.Domain;
using Upton.Pdm.Infrastructure;

namespace Upton.Pdm.Domain.Tests;

public sealed partial class MaterialServiceTests
{
    [Theory]
    [InlineData(BomKind.Standard)]
    [InlineData(BomKind.NonStandard)]
    [InlineData(BomKind.Electrical)]
    public async Task LateBomLinkRejectsChangedCodeAndClearedCodeWithoutOverwritingNewerLink(BomKind kind)
    {
        var service = CreateService(out var materials, out var repository, out _);
        async Task<PdmMaterial> Approved(string name)
        {
            var draft = await service.CreateAsync(new(null, name, MaterialKind.Standard, MaterialSupplyMode.Purchase,
                "001", "QA-LINK-" + name, null, null, "QA", null, null, null, CategoryCode: "0102"),
                "admin", UserRole.Administrator, default);
            return (await service.ApproveAsync(draft.Id, draft.RowVersion, "admin", UserRole.Administrator, default)).Material;
        }
        var first = await Approved("换料前");
        var second = await Approved("换料后");
        var before = new BomItem(Guid.NewGuid(), ProjectId, kind, 1, first.MaterialCode, first.Name, 3, "001",
            null, first.Specification, "W1", true) { Brand = first.Brand };
        var after = before with { DrawingNumber = second.MaterialCode, Name = second.Name, Specification = second.Specification };
        var other = before with { Id = Guid.NewGuid(), Sequence = 2 };
        await repository.ReplaceBomAsync(ProjectId, kind, [after, other], default);
        await service.LinkBomMaterialsAsync(ProjectId, [after.Id], second.Id, "admin", UserRole.Administrator, default, true);
        await Assert.ThrowsAsync<PdmConflictException>(() => service.LinkBomMaterialsAsync(ProjectId, [other.Id, before.Id],
            first.Id, "admin", UserRole.Administrator, default, true));
        await Assert.ThrowsAsync<PdmConflictException>(() => service.LinkBomMaterialAsync(
            new(ProjectId, before.Id, first.Id, true), "admin", UserRole.Administrator, default));
        await Assert.ThrowsAsync<PdmConflictException>(() => service.SetBomMaterialLinkByCodeAsync(
            ProjectId, before.Id, null, "admin", UserRole.Administrator, default));
        Assert.Equal(second.Id, (await materials.FindMaterialBySourceBomItemAsync(before.Id, default))?.Id);
        Assert.Null(await materials.FindMaterialBySourceBomItemAsync(other.Id, default));
        await repository.ReplaceBomAsync(ProjectId, kind, [after with { DrawingNumber = "" }, other], default);
        await service.SetBomMaterialLinkByCodeAsync(ProjectId, after.Id, "", "admin", UserRole.Administrator, default);
        await Assert.ThrowsAsync<PdmConflictException>(() => service.LinkBomMaterialAsync(
            new(ProjectId, before.Id, second.Id, true), "admin", UserRole.Administrator, default));
        Assert.Null(await materials.FindMaterialBySourceBomItemAsync(before.Id, default));
        Assert.Equal(3, (await repository.FindBomItemAsync(ProjectId, after.Id, default))!.Quantity);
    }

    [Fact]
    public async Task LateBomLinkRepositoryRechecksWholeBatchAfterValidation()
    {
        var repository = BusinessTestRepository.CreateWithDeveloper(TimeProvider.System);
        var materials = new InMemoryMaterialRepository(TimeProvider.System, repository);
        var before = new BomItem(Guid.NewGuid(), ProjectId, BomKind.Electrical, 1, "A", "已发布件", 2, "001", null, "QA", "W1", true);
        var other = before with { Id = Guid.NewGuid(), Sequence = 2 };
        var after = before with { DrawingNumber = "B" };
        await repository.ReplaceBomAsync(ProjectId, before.Kind, [after, other], default);
        var ids = new[] { before.Id, other.Id };
        await Assert.ThrowsAsync<PdmConflictException>(() => materials.LinkBomItemsAsync(ids, Guid.NewGuid(),
            "admin", DateTimeOffset.UtcNow, default, [before, other]));
        await Assert.ThrowsAsync<PdmConflictException>(() => materials.UnlinkBomItemAsync(before.Id, default, before));
        await materials.LinkBomItemsAsync([after.Id], Guid.NewGuid(), "admin", DateTimeOffset.UtcNow, default, [after]);
        await repository.ReplaceBomAsync(ProjectId, before.Kind, [after with { IsManuallyExcluded = true }, other], default);
        await Assert.ThrowsAsync<PdmConflictException>(() => materials.LinkBomItemsAsync(ids, Guid.NewGuid(),
            "admin", DateTimeOffset.UtcNow, default, [after, other]));
    }
}
