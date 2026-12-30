using Upton.Pdm.Application;
using Upton.Pdm.Domain;
using Upton.Pdm.Infrastructure;

namespace Upton.Pdm.Domain.Tests;

public class BomRecycleWritePlanTests
{
    private static BomItem[] Rows(BomKind kind, int count)
    {
        var project = Guid.NewGuid();
        return Enumerable.Range(1, count).Select(n => new BomItem(
            Guid.NewGuid(), project, kind, n, $"PN-{n}", $"物料{n}", 1, "001", null, null, "V1", true)).ToArray();
    }

    [Theory]
    [InlineData(BomKind.Standard)]
    [InlineData(BomKind.NonStandard)]
    [InlineData(BomKind.Electrical)]
    public void RecycleAndRestoreLastRowOnlyWriteOneOf105(BomKind kind)
    {
        var original = Rows(kind, 105);
        var recycled = original.Select(row => row with { ReleaseReviewToken = "read-only" }).ToArray();
        recycled[^1] = recycled[^1] with { IsManuallyExcluded = true, DeleteReason = "移除", DeletedBy = "admin" };
        var delete = MySqlPdmRepository.PlanRecycleWrites(original, recycled);
        Assert.Equal(original[^1].Id, Assert.Single(delete.Changed).Id);
        Assert.Empty(delete.Reordered);
        var restore = MySqlPdmRepository.PlanRecycleWrites(recycled, original);
        Assert.Equal(original[^1].Id, Assert.Single(restore.Changed).Id);
        Assert.Empty(restore.Reordered);
        Assert.Empty(MySqlPdmRepository.PlanRecycleWrites(original, original).Changed);
    }

    [Fact]
    public void OnlyRowsThatMoveVacateTheirSequenceSlots()
    {
        var original = Rows(BomKind.Standard, 4);
        var incoming = new[] { original[0], original[2] with { Sequence = 2 },
            original[3] with { Sequence = 3 }, original[1] with { Sequence = 4, IsManuallyExcluded = true } };
        var (changed, reordered) = MySqlPdmRepository.PlanRecycleWrites(original, incoming);
        Assert.Equal(incoming.Skip(1).Select(row => row.Id), changed.Select(row => row.Id));
        Assert.Equal(changed.Select(row => row.Id), reordered);
    }

    [Fact]
    public void RecycleCannotInsertDropMoveOrReplaceAnotherProjectsRow()
    {
        var before = Rows(BomKind.NonStandard, 1);
        var row = before[0];
        foreach (var after in new[] { Array.Empty<BomItem>(), Rows(BomKind.NonStandard, 2),
            new[] { row with { Id = Guid.NewGuid() } }, new[] { row with { Kind = BomKind.Standard } },
            new[] { row with { ProjectId = Guid.NewGuid() } } })
            Assert.Throws<PdmConflictException>(() => MySqlPdmRepository.PlanRecycleWrites(before, after));
    }
}
