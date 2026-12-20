using R = Upton.Pdm.SolidWorks.Drawing.DrawingAnnotationRules;

namespace Upton.Pdm.Domain.Tests;

public class DrawingProjectionFitTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void CrowdedTwoViewGroupCanUseOneFreeAxis(bool horizontal)
    {
        var axes=new[]{(0,0),horizontal?(1,0):(0,1)};
        var b=new[]{(0,.020,.020,.080,.080),
            horizontal?(1,.085,.020,.160,.080):(1,.020,.085,.080,.160)};
        var fit=R.FitFacingRails((0,0,.18,.18),null,axes,b);
        Assert.NotNull(fit);
        var gap=.005+(horizontal?fit[1].X-fit[0].X:fit[1].Y-fit[0].Y);
        Assert.False(R.LayoutGapTooSmall(gap));
        Assert.Equal(0,horizontal?fit[1].Y:fit[1].X);
    }

    [Fact]
    public void FacingDimensionsRecoverFrameSpaceWithoutLosingTheOppositeGap()
    {
        var axes=new[]{(0,0),(0,-1),(0,1)};
        var b=new[]{(0,.05,.13,.21,.22),(1,.05,.055,.21,.125),(2,.05,.213,.21,.275)};
        var fit=R.FitFacingRails((.04,.024,.40,.255),null,axes,b);
        Assert.NotNull(fit);
        Assert.True(fit[2].Y<0);
        Assert.True(.055+fit[1].Y>=.024-1e-8);
        Assert.False(R.LayoutGapTooSmall(.213+fit[2].Y-.22-fit[0].Y));
        Assert.False(R.LayoutGapTooSmall(.13+fit[0].Y-.125-fit[1].Y));
        Assert.Null(R.FitFacingRails((0,0,.4,.3),null,axes,new[]{(0,.05,.13,.21,.22),(1,.05,.05,.21,.12),(2,.05,.23,.21,.29)}));
    }

    [Theory]
    [InlineData(false,false,true)]
    [InlineData(true,false,false)]
    [InlineData(false,true,false)]
    [InlineData(true,true,false)]
    public void LinearStationsCannotReplacePlannedOrdinates(bool plan,bool rail,bool ok) =>
        Assert.Equal(ok,R.LinearOverviewAllowed(plan,rail));

    [Theory]
    [InlineData(1,1)]
    [InlineData(-1,1)]
    [InlineData(1,-1)]
    [InlineData(-1,-1)]
    public void FitKeepsProjectionDirectionAndMovesWitnesses(int x,int y)
    {
        var b=new[]{(0,.10,.10,.20,.15),(0,.09,.09,.21,.16),
            (1,.10+.105*x,.10,.20+.105*x,.15),(2,.10,.10+.055*y,.20,.15+.055*y)};
        var shifts=R.FitProjectionGroup((.04,.02,.40,.27),(.23,.08),new[]{(0,0),(x,0),(0,y)},b);
        Assert.NotNull(shifts);
        Assert.Equal(shifts[0].Y,shifts[1].Y);
        Assert.Equal(shifts[0].X,shifts[2].X);
        Assert.True(x*(shifts[1].X-shifts[0].X)>=.013-1e-8);
        Assert.True(y*(shifts[2].Y-shifts[0].Y)>=.013-1e-8);
        foreach(var (v,l,d,r,t) in b)
        {
            var (dx,dy)=shifts[v];
            Assert.True(l+dx>=.04-1e-8 && r+dx<=.4+1e-8 && d+dy>=.02-1e-8 && t+dy<=.27+1e-8);
            Assert.True(r+dx<=.23-R.LayoutTitleGap || d+dy>=.08+R.LayoutTitleGap);
        }
    }

    [Fact]
    public void ImpossibleAndObliqueLayoutsAreNotForced()
    {
        var b=new[]{(0,.0,.0,.1,.1),(1,.12,.0,.22,.1)};
        Assert.Null(R.FitProjectionGroup((0,0,.2,.2),null,new[]{(0,0),(1,0)},b));
        Assert.Null(R.FitProjectionGroup((0,0,.4,.2),null,new[]{(0,0),(1,1)},b));
        Assert.Null(R.FitProjectionGroup((0,0,.4,.2),(.05,.15),new[]{(0,0),(1,0)},b));
    }

    [Fact]
    public void TemplateOffsetsStayConstantEvenWhenTheLastRailNeedsMoreSpace()
    {
        var rail=new R.LinearPitch(.010,.008);
        Assert.Equal(.058,rail.At(6),7);
        Assert.Equal(.034,rail.At(3),7);
        Assert.Equal(.033,new R.LinearPitch(.012,.007).At(3),7);
        Assert.Equal(.018,new R.LinearPitch(double.NaN,0).At(1),7);
    }
    [Fact]
    public void ReserveUsesVisibleSizeAndProtectsSmallOrLocalViews()
    {
        Assert.True(R.NeedsRailReserve(.115,.165,.165,.17,.15,7,4,false));
        Assert.False(R.NeedsRailReserve(.115,.165,.165,.17,.15,7,4,true));
        Assert.False(R.NeedsRailReserve(.115,.165,.165,.24,.15,7,4,false));
        Assert.False(R.NeedsRailReserve(.115,.165,.165,.17,.22,7,4,false));
        Assert.False(R.NeedsRailReserve(.085,.11,.11,.12,.10,7,4,false));
        Assert.False(R.NeedsRailReserve(.115,.165,.165,.17,.15,1,1,false));
    }

    [Fact]
    public void VerticalPressureNeverReducesTheAuditThreshold()
    {
        var boxes=new[]{(0,.02,.02,.09,.09),(1,.02,.09,.09,.16)};
        var shift=R.FitProjectionGroup((0,0,.16,.147),null,new[]{(0,0),(0,1)},boxes);
        Assert.NotNull(shift);
        var gap=shift[1].Y-shift[0].Y;
        Assert.InRange(gap,.0059,.0061);
        Assert.True(R.LayoutGapTooSmall(gap));
    }
    [Fact]
    public void FacingLayersCanSpreadVerticallyWithoutMovingLeftOrAcrossTheTitle()
    {
        var axes=new[]{(0,0),(0,-1),(1,0),(-1,0),(0,1)};
        var b=new[]{(0,.09,.125,.17,.22),(1,.09,.062,.19,.12),(2,.21,.13,.25,.22),
            (3,.035,.13,.086,.22),(4,.09,.215,.18,.274)};
        var shift=R.FitFacingRails((.04,.024,.40,.27),(.21,.09),axes,b);
        Assert.NotNull(shift);
        // BL42 在原有 4 mm 横向净距不足时也应腾出空间，并收回左边界超出量。
        Assert.Equal(.04,.035+shift[3].X,7);
        Assert.False(R.LayoutGapTooSmall(.004+shift[0].X-shift[3].X));
        Assert.Equal(shift[0].X,shift[1].X);
        var tight=(ValueTuple<int,double,double,double,double>[])b.Clone();
        tight[3]=(3,.035,.13,.089,.22);
        var both=R.FitFacingRails((.04,.024,.40,.27),(.21,.09),axes,tight);
        Assert.NotNull(both);
        Assert.InRange(both[3].X,0,.005);
        Assert.False(R.LayoutGapTooSmall(.001+both[0].X-both[3].X));
        Assert.True(both[0].X>=.007 && both[1].X<=.01000001);
        Assert.Equal(both[0].X,both[1].X);
        Assert.Equal(both[0].Y,both[3].Y);
        var limited=R.FitFacingRails((.04,.024,.40,.27),(.2025,.09),axes,tight);
        Assert.NotNull(limited);
        Assert.Equal(.0025,limited[0].X,7);
        Assert.Equal(0,limited[3].X,7);
        Assert.True(R.LayoutGapTooSmall(.001+limited[0].X));
        Assert.Equal(shift[0].Y,shift[2].Y);
        Assert.Equal(shift[0].Y,shift[3].Y);
        Assert.True(shift[4].Y<=0 && shift[1].Y>=-.038);
        Assert.False(R.LayoutGapTooSmall(.215+shift[4].Y-.22-shift[0].Y));
        Assert.False(R.LayoutGapTooSmall(.125+shift[0].Y-.12-shift[1].Y));
        Assert.Null(R.FitFacingRails((.04,.024,.40,.27),(.15,.09),axes,b));
    }

    [Fact]
    public void LeaderShorteningIsLimitedByBothBodyAndNeighbour()
    {
        Assert.Empty(R.InwardSteps(.01,-.001));
        Assert.Empty(R.InwardSteps(-.001,.01));
        Assert.Equal(new[]{.002},R.InwardSteps(.002,.012));
        Assert.All(R.InwardSteps(.012,.006),d=>Assert.InRange(d,R.AlignmentTolerance,.006));
    }
}
