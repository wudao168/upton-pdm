using Upton.Pdm.Application;
using Upton.Pdm.Domain;
using Upton.Pdm.Infrastructure;
using Xunit;

namespace Pdm.Domain.Tests;

public class BomImportPlanTests
{
    private readonly Guid project = Guid.NewGuid();
    private BomItem Item(int sequence, string code, int amount) =>
        new(Guid.NewGuid(), project, BomKind.Electrical, sequence, code, code, amount, "001", null, null, "W1", true) {Source="Manual"};
    private BomImportPlan Plan(BomItem[] current, BomItem[] import, bool replace = false)
    {
        using var bytes = new MemoryStream(BomWorkbook.Write(import));
        var inputs = BomWorkbook.Read(bytes, out var columns);
        return BomImportPlan.Create(project, BomKind.Electrical, current, inputs, columns, replace);
    }

    [Theory]
    [InlineData("未知单位", false)]
    [InlineData("001", true)]
    public void ReplaceDoesNotRecycleRowsWhoseWorkbookMatchConflicts(string unit, bool duplicate)
    {
        var row = Item(1, "EL-X", 3);
        var other = Item(2, "EL-Y", 5);
        var input = BomSummaryProjection.Input(row) with { Unit = unit };
        var preview = BomImportPlan.Create(project, row.Kind, [row, other],
            duplicate ? [input, input with { Sequence = 2 }] : [input], new HashSet<string>(), true);
        Assert.True(preview.HasConflicts);
        Assert.All(preview.Rows.Where(difference => difference.Code == "EL-X"),
            difference => Assert.Equal("冲突", difference.Action));
        Assert.Equal(3, preview.Items.Single(item => item.Id == row.Id).Quantity);
        Assert.Equal(0, preview.Items.Single(item => item.Id == other.Id).Quantity);
        Assert.Equal("EL-Y", Assert.Single(preview.Rows, difference => difference.Action == "删除").Code);
    }

    [Theory]
    [InlineData("件", true)]
    [InlineData("001", true)]
    [InlineData("PCS", true)]
    [InlineData("004", false)]
    public void FractionalQuantityIsCheckedInExcelPreviewForNewAndChangedRows(string unit, bool conflict)
    {
        var row = Item(1, "EL-X", 1) with { Unit = unit };
        foreach (var existing in new[] { Array.Empty<BomItem>(), new[] { row } })
        {
            var preview = Plan(existing, [row with { Quantity = 1.5m }]);
            Assert.Equal(conflict, preview.HasConflicts);
            if (conflict)
                Assert.Contains(preview.Rows, difference => difference.Code == "EL-X" && difference.Action == "冲突"
                    && difference.Detail.Contains("整数"));
            else
                Assert.Equal(1.5m, Assert.Single(preview.Items).Quantity);
        }
    }

    [Fact]
    public async Task ChangingSourceUnitToPiecesMustRecheckAnUnchangedFraction()
    {
        var repository = Upton.Pdm.Domain.Tests.BusinessTestRepository.Create(TimeProvider.System);
        var projectId = Assert.Single(await repository.ListProjectsAsync(default)).Id;
        var row = Item(1, "EL-X", 1) with { ProjectId = projectId, Source = "Auto",
            SourceDocumentId = Guid.NewGuid(), Unit = "004", Quantity = 1.5m };
        await repository.ReplaceBomAsync(projectId, row.Kind, [row], default);
        var service = new PdmWorkflowService(repository, null!, null!, TimeProvider.System);
        Task Save(string unit, decimal quantity) => service.ReplaceBomAsync(projectId, row.Kind,
            [BomSummaryProjection.Input(row) with { Unit = unit, Quantity = quantity }], "admin", UserRole.Administrator, default);
        var error = await Assert.ThrowsAsync<PdmRuleException>(() => Save("件", 1.5m));
        Assert.Contains("整数", error.Message);
        Assert.Equal("004", Assert.Single(await repository.GetBomAsync(projectId, row.Kind, default)).Unit);
        await Save("001", 2m);
        Assert.Equal(2m, Assert.Single(await repository.GetBomAsync(projectId, row.Kind, default)).Quantity);
    }

    [Fact]
    public void PartialImportKeepsBothIdentitiesAndReplacementRecyclesMissingRow()
    {
        var a = Item(1,"EL-A",3);
        var b = Item(2,"EL-B",5);
        var plan = Plan([a,b], [a]);
        Assert.False(plan.HasConflicts);
        Assert.Equal(a.Id,plan.Items[0].Id);
        Assert.Equal(b.Id,plan.Items[1].Id);
        Assert.Equal(5,plan.Items[1].Quantity);
        var replacement = Plan([a,b], [a],true);
        Assert.NotEqual(replacement.Version,plan.Version);
        Assert.Equal(b.Id,replacement.Items[1].Id);
        Assert.Equal(0,replacement.Items[1].Quantity);
        Assert.Contains(replacement.Rows,row=>row.Action=="删除");
        Assert.Throws<PdmConflictException>(()=>BomImportPlan.VerifyCurrent(plan.SourceVersion,[a,b with {Quantity=4}]));
    }

    [Fact]
    public void ChangesAreBoundToContentAndSourceInstancesCannotBeGuessed()
    {
        var a = Item(1,"EL-A",3);
        var b = Item(2,"EL-B",5);
        var plan=Plan([a],[a with {Quantity=4},b]);
        Assert.Equal(4,plan.Items[0].Quantity);
        Assert.Equal(a.Id,plan.Items[0].Id);
        Assert.Null(plan.Items[1].Id);
        Assert.NotEqual(plan.Version,Plan([a],[a,b]).Version);
        Assert.True(Plan([a,Item(2,"EL-A",6)],[a]).HasConflicts);
        Assert.True(Plan([a],[a,Item(2,"EL-A",6)]).HasConflicts);
        Assert.True(Plan([a,b with {Source="MaterialRelation"}],[a],true).HasConflicts);
        Assert.True(Plan([a,b with {SourceDocumentId=Guid.NewGuid()}],[a],true).HasConflicts);
    }

    [Fact]
    public void ImportRejectedWhenOnlyOwnershipOrSourceQuantityChanged()
    {
        var row=Item(1,"EL-S",3);
        var preview=Plan([row],[row]);
        Assert.Throws<PdmConflictException>(()=>BomImportPlan.VerifyCurrent(preview.SourceVersion,
            [row with { SourceQuantityState=new(2,3,4,"keep","工程调整") }]));
        Assert.Throws<PdmConflictException>(()=>BomImportPlan.VerifyCurrent(preview.SourceVersion,
            [row with { RelationMainBomItemId=Guid.NewGuid() }]));
        var child=Item(2,"EL-C",1) with { Source="MaterialRelation", RelationMainBomItemId=row.Id };
        var replace=Plan([row,child],[child],true);
        Assert.Contains(replace.Rows,x=>x.Code=="EL-S" && x.Action=="冲突");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RemovingMainAloneDoesNotOrphanOtherCategoryOrKit(bool kit)
    {
        var repository=new InMemoryPdmRepository(TimeProvider.System);
        var parent=Item(1,"MAIN",1) with { EngineeringKitReferenceId=kit ? Guid.NewGuid() : null };
        var child=Item(1,"PART",2) with { Kind=BomKind.Standard, Source="MaterialRelation",
            RelationMainBomItemId=parent.EngineeringKitReferenceId ?? parent.Id };
        await repository.ReplaceBomAsync(project,BomKind.Electrical,[parent],default);
        await repository.ReplaceBomAsync(project,BomKind.Standard,[child],default);
        var removed=parent with { IsManuallyExcluded=true };
        await Assert.ThrowsAsync<PdmRuleException>(()=>repository.ReplaceBomAsync(project,BomKind.Electrical,[removed],default));
        await Assert.ThrowsAsync<PdmRuleException>(()=>repository.ApplyBomBatchAsync(project,[child],[],[],[],[],[],[],[],default));
        Assert.False(Assert.Single(await repository.GetBomItemsForUpdateAsync(project,BomKind.Electrical,default)).IsManuallyExcluded);
        var removedChild=child with {IsManuallyExcluded=true};
        await repository.ApplyBomBatchAsync(project,[removedChild],[],[],[removed],[],[],[],[],default);
        await Assert.ThrowsAsync<PdmRuleException>(()=>repository.ReplaceBomAsync(project,BomKind.Standard,[child],default));
        await repository.ApplyBomBatchAsync(project,[child],[],[],[parent],[],[],[],[],default);
        Assert.False(Assert.Single(await repository.GetBomItemsForUpdateAsync(project,BomKind.Standard,default)).IsManuallyExcluded);
    }
}
