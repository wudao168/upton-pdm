using Rules = Upton.Pdm.SolidWorks.Drawing.DrawingAnnotationRules;

namespace Upton.Pdm.Domain.Tests;

public sealed class DrawingChamferPlacementTests
{
    [Fact]
    public void C40_ClearanceBeforeDensityAndLength()
    {
        Assert.True(Rules.ChamferSiteCost(0,0,.024,.008)<Rules.ChamferSiteCost(0,3,.008,.008));
        Assert.True(Rules.ChamferSiteCost(0,8,.024,.008)<Rules.ChamferSiteCost(1,0,.008,.008));
        Assert.True(Rules.ChamferCrowded(3,1));
        Assert.False(Rules.ChamferCrowded(2,1));
    }

    [Fact]
    public void C41_TrueProjectionNeedsTheControlledAxisAndAngle()
    {
        double theta=System.Math.Atan2(.003,.005);
        Assert.True(Rules.ChamferProjection(.003,.005,0,.005,theta));
        Assert.False(Rules.ChamferProjection(.003,.005,.001,.005,theta));
        Assert.False(Rules.ChamferIncline(.003,.005,0,.005,theta,true));
        Assert.True(Rules.ChamferProjection(.001,.001,0,.001,System.Math.PI/4));
    }

    [Fact]
    public void C39_C42_SameValueAloneCannotRetireAnotherRequirement()
    {
        Assert.False(Rules.ChamferRepeat(false,true,true,.002,.002,false));
        Assert.False(Rules.ChamferRepeat(true,false,true,.002,.002,false));
        Assert.False(Rules.ChamferRepeat(true,true,false,.002,.002,false));
        Assert.False(Rules.ChamferRepeat(true,true,true,.002,.003,false));
        Assert.True(Rules.ChamferRepeat(true,true,true,.785,.785,true));
    }
}
