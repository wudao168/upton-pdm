using Rules = Upton.Pdm.SolidWorks.Drawing.DrawingAnnotationRules;

namespace Upton.Pdm.Domain.Tests;

public sealed class DrawingNativeHoleTests
{
    [Theory]
    [InlineData(5,19.5,24.5,1,true)]
    [InlineData(19.5,19.5,0,-1,true)]
    [InlineData(5,19.5,24.16,1,false)]
    [InlineData(5,19.5,24.5,-1,false)]
    public void CrownTangentMustReachSolidExtreme(double c,double r,double end,int side,bool matches) =>
        Assert.Equal(matches,Rules.CrownContact(c,r,end,side,.001));

    [Fact]
    public void LineSnapshotNeedsTwoFiniteSeparateEndpoints()
    {
        var p=new double[11];
        Assert.False(Rules.LineCoordinates(p));
        p[5]=3;
        Assert.True(Rules.LineCoordinates(p));
        Assert.False(Rules.LineCoordinates(p.Take(5).ToArray()));
        p[1]=double.NaN;
        Assert.False(Rules.LineCoordinates(p));
    }

    [Fact]
    public void CrownCenterMayProjectBeyondTheOtherEnd()
    {
        Assert.False(Rules.CrownBeyondCenter(-5.5,0,24.5));
        Assert.True(Rules.CrownBeyondCenter(20,0,24.5));
        Assert.True(Rules.CrownBeyondCenter(4.5,24.5,0));
    }

    [Fact]
    public void DistributionKeepsEveryMachiningToken()
    {
        const string actual="3 x <MOD-DIAM>3.4 通孔 <HOLE-SPOT> <MOD-DIAM>6.5 <HOLE-DEPTH>25";
        Assert.True(Rules.ConfirmedPatternText(actual,actual+" 圆周均布"));
        Assert.False(Rules.ConfirmedPatternText(actual,"<HOLE-SPOT> <MOD-DIAM>6.5 <HOLE-DEPTH>25 圆周均布"));
        Assert.False(Rules.ConfirmedPatternText(actual,actual+" 圆周均布 圆周均布"));
        Assert.False(Rules.ConfirmedPatternText(actual,actual.Replace("25","2.5")+" 圆周均布"));
        Assert.False(Rules.ConfirmedPatternText(actual,actual));
    }

    [Theory]
    [InlineData(0,0,6,17,true)]
    [InlineData(5,5.5,11,22,true)]
    [InlineData(0,6,6,17,false)]
    [InlineData(0,0,6,6,false)]
    [InlineData(5,4,11,22,false)]
    public void BlindDepthFollowsActualMachiningDirection(double entry,double wall,double step,double bottom,bool valid) =>
        Assert.Equal(valid,Rules.BlindStations(entry,wall,step,bottom));

    [Theory]
    [InlineData(0,15,4,-4,true)]
    [InlineData(37,28,4,-4,true)]
    [InlineData(2,15,4,-4,false)]
    [InlineData(0,37,4,-4,false)]
    [InlineData(0,15,4,-3,false)]
    public void ShoulderNeedsActualEndAndOppositeFlats(double start,double stop,double upper,double lower,bool valid) =>
        Assert.Equal(valid,Rules.SolidShoulder(start,stop,0,37,0,upper,lower,.001));

    [Theory]
    [InlineData("2 x <MOD-DIAM>5.5 完全贯穿",true)]
    [InlineData("2-Ø5.5 通孔",true)]
    [InlineData("Ø5.5 通孔",false)]
    [InlineData("2-Ø5.5 单侧通孔",false)]
    [InlineData("2-Ø5.5 深 8",false)]
    [InlineData("2-Ø5.5 贯穿 ⌴ Ø10 深 5.7",false)]
    [InlineData("2-Ø5.55 贯穿",false)]
    [InlineData("2-Ø5.5",false)]
    public void NormalHoleRequiresMatchingScopeAndCount(string text,bool expected) =>
        Assert.Equal(expected,new Rules.NativeHole(2,.0055,"通孔").Conflict(text)=="");

    [Theory]
    [InlineData("M10x1.25-6H <HOLE-DEPTH> 15\n<MOD-DIAM>8.8 深 20",true)]
    [InlineData("M10×1.25 深 20 ⌀8.8 深 15",false)]
    [InlineData("M10×1.25 贯穿",false)]
    [InlineData("M10 深15",false)]
    [InlineData("Ø8.8 深15",false)]
    public void BlindThreadUsesPitchAndEffectiveThreadDepth(string text,bool expected) =>
        Assert.Equal(expected,new Rules.NativeHole(1,.0088,"深15","M10X1.25").Conflict(text)=="");

    [Theory]
    [InlineData("2 x <MOD-DIAM>5.5 完全贯穿\n<HOLE-SPOT><MOD-DIAM>10 <HOLE-DEPTH>5.7",true)]
    [InlineData("2-Ø5.5 通孔 ⌴ Ø10 深 5.7",true)]
    [InlineData("2-Ø5.5 通孔 ⌴ Ø10 深 7",false)]
    [InlineData("2-Ø5.5 通孔 反面⌴ Ø10 深 5.7",false)]
    [InlineData("2-Ø5.5 深 10 ⌴ Ø10 深 5.7",false)]
    [InlineData("2-Ø5.5 通孔",false)]
    public void CounterboreRequiresBothSteps(string text,bool expected) =>
        Assert.Equal(expected,new Rules.NativeHole(2,.0055,"通",mouth:.010,recessDepth:.0057).Conflict(text)=="");

    [Fact]
    public void MissingDistributionDoesNotRemoveVerifiedCounterbore()
    {
        const string original="3 x <MOD-DIAM> 3.4 通孔 <HOLE-SPOT> <MOD-DIAM> 6.5 <HOLE-DEPTH> 25";
        var ring=new Rules.NativeHole(3,.0034,"通",mouth:.0065,recessDepth:.025,uniform:true);
        Assert.Empty(ring.CreationConflict(original));
        Assert.NotEmpty(ring.Conflict(original));
        Assert.Empty(ring.Conflict(original+" 圆周均布"));
        foreach(var invalid in new[]{original.Replace("25","2.5"),original.Replace("3 x","2 x"),
            original.Replace("3.4","3.5"),original.Replace("6.5","6"),original+" 反面"})
            Assert.NotEmpty(ring.CreationConflict(invalid));
    }

    [Fact]
    public void RetainDistributionAndBlindHoleDepth()
    {
        var hole=new Rules.NativeHole(3,.008,"深10",uniform:true);
        Assert.NotEmpty(hole.Conflict("3-Ø8 深10"));
        Assert.Empty(hole.Conflict("3-Ø8 深10 圆周均布"));
        Assert.NotEmpty(hole.Conflict("3-Ø8 深11 圆周均布"));
    }
}
