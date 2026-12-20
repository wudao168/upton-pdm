using Rules=Upton.Pdm.SolidWorks.Drawing.DrawingAnnotationRules;
namespace Upton.Pdm.Domain.Tests;

public class DrawingBalancedLayoutTests
{
    [Fact]
    public void FinalChainClearancePreservesCircleAndCrossings()
    {
        Assert.True(Rules.ClearChainText(true,true,2,1));
        Assert.True(Rules.ClearChainText(true,true,0,0));
        Assert.False(Rules.ClearChainText(false,true,2,1));
        Assert.False(Rules.ClearChainText(true,false,2,1));
        Assert.False(Rules.ClearChainText(true,true,1,2));
    }

    [Fact]
    public void RegistryKeepsLayoutSeparateFromLiusheng()
    {
        Assert.Equal(46,Rules.LayoutRules.Length);
        for(int i=0;i<Rules.LayoutRules.Length;i++) Assert.StartsWith($"BL{i+1:00} ",Rules.LayoutRules[i]);
    }

    [Theory]
    [InlineData(5,0)]
    [InlineData(6,1)]
    [InlineData(12,1)]
    [InlineData(13,2)]
    [InlineData(25,2)]
    [InlineData(26,3)]
    [InlineData(50,3)]
    [InlineData(51,4)]
    public void VisibleCountSetsLowerBound(int count,int band) =>
        Assert.Equal(band,new Rules.LayoutDemand(count,0,0,0).Band);

    [Fact]
    public void ComplexityAndSingleSideLoadCountSeparately()
    {
        Assert.Equal(0,new Rules.LayoutDemand(4,0,0,6).Band);
        Assert.Equal(3,new Rules.LayoutDemand(4,0,0,70).Band);
        Assert.Equal(4,new Rules.LayoutDemand(4,32,4,55).Band);
        Assert.Equal(2,new Rules.LayoutDemand(4,32,4,20,0,true).Band);
        Assert.Equal(1,new Rules.LayoutDemand(8,0,0,7,8).Band);
        Assert.Equal(3,new Rules.LayoutDemand(9,0,0,7,9).Band);
        Assert.False(Rules.PreferChain(8));
        Assert.True(Rules.PreferChain(9));
    }

    [Theory]
    [InlineData(4,.012,5,2)]
    [InlineData(10,.0105,5,5)]
    [InlineData(8,.055,2,1)]
    [InlineData(7,.045,2,1)]
    [InlineData(15,.045,2,2)]
    [InlineData(8,.003,20,10)]
    [InlineData(8,.0015,20,20)]
    [InlineData(8,.0015,6,5)]
    [InlineData(8,.0015,30,20)]
    public void ReadabilityControlsMagnification(int count,double length,double fits,double expected)
    {
        var demand=new Rules.LayoutDemand(count,0,0,0);
        var scale=demand.Choose(fits,length,length*1.4,length*1.3,.37,.22,.06);
        Assert.Equal((expected,1d),scale);
        Assert.False(demand.NeedsDetail(length,.15,false));
    }

    [Fact]
    public void DensityDoesNotEnlargeOnlyForVacantArea()
    {
        var demand=new Rules.LayoutDemand(11,1,0,16,0,true);
        Assert.Equal((5d,1d),demand.Choose(20,.003,.006,.006,.32,.2,.04));
        Assert.Equal((1d,5d),demand.Choose(.22,.525,.545,.52,.32,.2,.04));
        Assert.Equal(0,demand.Choose(.002,.525,.545,.52,.32,.2,.04).Denominator);
        Assert.True(demand.NeedsDetail(.006,.15,true));
        Assert.False(demand.NeedsDetail(.006,.15,false));
        Assert.True(Rules.LayoutGapTooSmall(.007));
        Assert.False(Rules.LayoutGapTooSmall(.008));
    }

    [Theory]
    [InlineData(5,30,50,35,55)]
    [InlineData(12,45,70,45,65)]
    [InlineData(25,65,95,55,75)]
    [InlineData(50,85,125,65,85)]
    [InlineData(51,105,160,75,90)]
    public void PaperTargets(int count,int min,int max,int low,int high)
    {
        var t=new Rules.LayoutDemand(count,0,0,0).Target;
        Assert.Equal(min/1000d,t.Readable);
        Assert.Equal(max/1000d,t.Upper);
        Assert.Equal(low/100d,t.Low);
        Assert.Equal(high/100d,t.High);
    }

    [Fact]
    public void RealContourAndLabelSpaceAreIndependent()
    {
        var normal=new Rules.LayoutDemand(7,0,0,0);
        Assert.True(normal.Improves(.032,.012,2,.6,false));
        Assert.False(normal.Improves(.032,.012,2,1.1,true));
        Assert.False(normal.Improves(.050,.040,2,.3,false));
        Assert.True(normal.Small(.052,.010));
        Assert.False(normal.Small(.052,.020));
        Assert.True(normal.NeedsDetail(.032,.62,true));
        Assert.False(normal.Improves(.034,.032,2.5,.62,false));
        Assert.True(new Rules.LayoutDemand(14,0,0,0).Improves(.034,.032,2.5,.7,false));
        Assert.Equal(2,new Rules.LayoutDemand(12,0,0,0,complexLabels:1).Band);
        Assert.True(Rules.ComplexLabel("Ø8 H7"));
        Assert.True(Rules.ComplexLabel("25 ±0.05"));
        Assert.False(Rules.ComplexLabel("25"));
    }

    [Fact]
    public void UpperAndLeftRegionsFitWithoutBreakingProjection()
    {
        (double L,double B,double R,double T)[] cells={(0,.12,.12,.22),(.14,.12,.25,.22),(0,0,.12,.10)};
        var fit=Rules.ProjectionOffset((0,0,.4,.24),(.19,.08),cells);
        Assert.NotNull(fit);
        Assert.InRange(fit.Value.X,.05,.06);
        foreach(var box in cells)
        {
            Assert.InRange(box.B+fit.Value.Y,0,.24);
            Assert.InRange(box.T+fit.Value.Y,0,.24);
            Assert.True(box.R+fit.Value.X<.19 || box.B+fit.Value.Y>.08);
        }
        Assert.Null(Rules.ProjectionOffset((0,0,.4,.24),(.10,.08),cells));
        Assert.Null(Rules.ProjectionOffset((0,0,.4,.19),null,cells));
        Assert.False(Rules.ComplexLabel("M6 贯穿"));
    }

    [Fact]
    public void KeyRingsExcludeCoincidentAndIntersectingEdges()
    {
        Assert.Equal(.0005,Rules.RingGap(0,.0035,.003),8);
        Assert.Equal(.0005,Rules.RingGap(.0065,.003,.003),8);
        Assert.True(double.IsPositiveInfinity(Rules.RingGap(0,.003,.003)));
        Assert.True(double.IsPositiveInfinity(Rules.RingGap(.002,.003,.003)));
        Assert.Equal(2.5,Rules.NextLayoutFactor(2,false,.034));
        Assert.Equal(1,Rules.NextLayoutFactor(5,true,.005));
        Assert.Equal(2,Rules.NextLayoutFactor(5,false,.005));
        Assert.Equal(5d/3,Rules.NextLayoutFactor(.2,false,.06),8);
    }
}
