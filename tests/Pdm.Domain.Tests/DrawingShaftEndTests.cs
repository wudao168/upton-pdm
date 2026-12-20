using Rules = Upton.Pdm.SolidWorks.Drawing.DrawingAnnotationRules;

namespace Upton.Pdm.Domain.Tests;

public sealed class DrawingShaftEndTests
{
    [Fact]
    public void D236_LocalLengthConnectsToShoulderDatum()
    {
        var spans=new[]{(0d,.025),(.025,.04)};
        Assert.True(Rules.ProfilePath(0,.04,1,spans));
        Assert.False(Rules.ProfilePath(0,.05,1,spans));
    }

    [Fact]
    public void D237_CheckIncludedAngleAgainstActualCone()
    {
        Assert.True(Rules.ShaftConeAngle(.4,.2));
        Assert.False(Rules.ShaftConeAngle(.5,.2));
    }

    [Fact]
    public void D238_UseDistanceBetweenParallelAxesOnSameShoulder()
    {
        var a=new[]{0d,0,0,0,0,1,.015};
        var b=new[]{.003,.004,0,0,0,-1,.007};
        Assert.Equal(.005,Rules.EccentricOffset(a,b),9);
        b[2]=.01;
        Assert.Equal(0d,Rules.EccentricOffset(a,b));
    }

    [Fact]
    public void D239_CenterDrillNeedsExplicitIdentityAndMatchingSize()
    {
        Assert.False(Rules.CenterDrillDesignation("锥形沉孔"));
        Assert.True(Rules.CenterDrillDesignation("DIN 332 A"));
        Assert.True(Rules.ShaftCenterSpec("2-DIN 332 A2.5","A2.5",2));
        Assert.False(Rules.ShaftCenterSpec("2-DIN 332 A2.5","A2",2));
        Assert.False(Rules.ShaftCenterSpec("DIN 332 A2.5","A2.5",2));
    }
}
