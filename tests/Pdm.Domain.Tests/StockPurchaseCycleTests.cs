using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Domain.Tests;

public sealed class StockPurchaseCycleTests
{
    private static readonly DateOnly Today = new(2026,12,15);
    private static PurchaseAnalysisLine Line(int offset, decimal quantity = 10, string unit = "001", string org = "A", string project = "") =>
        new(Guid.NewGuid().ToString(), org, Guid.NewGuid().ToString(), "PO", 1, Today.AddDays(-offset), "PO", "采购", "M1",
            "材料", "", "", "", "", "", "", "", "", project, "", unit, "个", quantity, "CNY", 1000);
    private static StockPurchaseCycles Engine(params PurchaseAnalysisLine[] lines) =>
        new(new(), Today, "A", new(new(LastSuccess: DateTimeOffset.UtcNow, From: Today.AddYears(-2), Through: Today), lines));

    [Theory]
    [InlineData(29,"veryFrequent")]
    [InlineData(30,"frequent")]
    [InlineData(59,"frequent")]
    [InlineData(60,"normal")]
    [InlineData(120,"normal")]
    [InlineData(121,"long")]
    [InlineData(180,"long")]
    [InlineData(181,"veryLong")]
    public void RatesValidPurchaseDays(int days, string expected)
    {
        var engine = Engine(Line(1),Line(1,5),Line(days+1),Line(days*2+1),Line(2,org:"B"),Line(3,-1),Line(-5));
        var c = engine.Evaluate("m1","001");
        Assert.Equal(15, c.History[0].Quantity); Assert.Equal(2,c.History[0].Orders);
        Assert.Equal(3,c.AnnualCount); Assert.Equal(1,c.DaysSince);
        Assert.Equal(days,c.LastInterval); Assert.Equal(days,c.AverageDays);
        Assert.Equal(expected,c.Rating);
        Assert.Equal(expected!="normal",c.Matches("review"));
        Assert.Equal(1,engine.Summary.Counts["all"]);
    }

    [Fact]
    public void SeparatesIdleAgeAndIntervalAndUsesLongerHistory()
    {
        var c = Engine(Line(180),Line(270),Line(460)).Evaluate("M1","001");
        Assert.True(c.Idle); Assert.Equal(24,c.SampleMonths); Assert.Equal(140,c.AverageDays);
        Assert.Equal(2,c.AnnualCount); Assert.Null(c.MonthlyEstimate);
        var rare = Engine(Line(12),Line(80)).Evaluate("M1","001");
        Assert.Equal("insufficient",rare.Rating); Assert.Null(rare.SuggestedQuantity);
        Assert.Contains("只有 2 个有效采购日期", rare.InsufficientReason);
        Assert.False(rare.Idle);
        var none = Engine().Evaluate("M1","001");
        Assert.True(none.Idle); Assert.Null(none.DaysSince);
        var other = Engine(Line(12),Line(45),Line(88),Line(46,unit:"BOX")).Evaluate("M1","001");
        Assert.Equal(1,other.DifferentUnitLines); Assert.Null(other.MonthlyEstimate);
        Assert.Equal("insufficient",other.Rating);
        Assert.Contains("1 行采购记录的单位与库存单位不一致", other.InsufficientReason);
    }

    [Fact]
    public void ProjectSpikeIsVisibleButNotIncludedInEstimate()
    {
        var c = Engine(Line(1,20),Line(30,20),Line(60,20),Line(90,500,project:"P1")).Evaluate("M1","001");
        Assert.Equal(500,c.History.Last().ExcludedQuantity);
        Assert.Equal(5,c.MonthlyEstimate); Assert.Equal(15,c.SuggestedQuantity);
        Assert.Equal(4,c.AnnualCount);
    }

    [Fact]
    public void DelayedSnapshotUsesCoveredPeriodAndShowsWarning()
    {
        var engine = new StockPurchaseCycles(new(), Today, "A", new(new(LastSuccess: DateTimeOffset.UtcNow.AddDays(-2),
            From: Today.AddYears(-2), Through: Today.AddDays(-2)), [Line(1), Line(5), Line(60), Line(120)]), stale: true);
        var c = engine.Evaluate("M1", "001");
        Assert.Contains("延迟", engine.Summary.Notice);
        Assert.Equal(5, c.DaysSince);
        Assert.Equal(3, c.AnnualCount);
        Assert.Equal(8, c.SuggestedQuantity);
    }

    [Fact]
    public void RejectsIncoherentThresholdsAndFailedSyncSuggestions()
    {
        Assert.Throws<PdmRuleException>(() => new StockCycleSettings(TargetMonths:5).Validate());
        Assert.Throws<PdmRuleException>(() => new StockCycleSettings(HistoryMonths:10).Validate());
        var c = new StockPurchaseCycles(new(),Today,"A",new(new(LastSuccess: DateTimeOffset.UtcNow,From:Today.AddYears(-2),Through:Today,Error:"同步中断"),
            [Line(1),Line(60),Line(120)]), stale:true).Evaluate("M1","001");
        Assert.Null(c.SuggestedQuantity); Assert.Equal("frequent", c.Rating);
    }
}
