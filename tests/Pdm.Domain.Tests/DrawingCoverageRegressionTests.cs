using Upton.Pdm.SolidWorks.Drawing;
using Rules = Upton.Pdm.SolidWorks.Drawing.DrawingAnnotationRules;

namespace Upton.Pdm.Domain.Tests;

public sealed class DrawingCoverageRegressionTests
{
    [Theory]
    [InlineData(false,false,false)]
    [InlineData(false,true,true)]
    [InlineData(true,false,true)]
    [InlineData(true,true,true)]
    public void RequiredDimensionsAreCheckedWhenEitherOptionIsEnabled(bool annotation,bool review,bool required)
        => Assert.Equal(required,Rules.RequireCoverage(annotation,review));

    [Fact]
    public void ReopeningDoesNotClearAConfirmedMissingItemWithoutNewEvidence()
    {
        var preSave=new DrawingCoverage();
        preSave.Set("外圆柱 Ø12",false);
        preSave.Set("盲孔 Ø5 有效深度",false);
        var reopened=new DrawingCoverage();
        reopened.Set("外圆柱 Ø12",true);
        reopened.Set("盲孔 Ø5 有效深度",null);
        reopened.Set("其他面的 Ø5 孔深",true);
        reopened.Reconcile(preSave.Missing);

        Assert.Equal("盲孔 Ø5 有效深度",Assert.Single(reopened.Missing));
        Assert.Contains("已覆盖 · 外圆柱 Ø12",reopened.Details());
    }

    [Fact]
    public void BlindThreadRejectsIncorrectThroughStatusAndDisplayedDepth()
    {
        var specification=new Rules.NativeHole(1,.0265,"深11","M30");
        Assert.Empty(specification.CreationConflict("M30 深11"));
        Assert.True(specification.ProvenConflict("M30 通孔"));
        Assert.True(specification.ProvenConflict("M30 深90"));
        Assert.True(Rules.VerifiedThreadLabel("M30 深11","M30",.011,Rules.TapExtent.Depth));
        Assert.False(Rules.VerifiedThreadLabel("M30 深90","M30",.011,Rules.TapExtent.Depth));
        Assert.DoesNotContain("⌀26.5",Rules.ThreadCallout("M30","6H",false,"11"));
    }

    [Fact]
    public void CounterboreAnnotationMustKeepBothDiametersAndDepth()
    {
        var specification=new Rules.NativeHole(3,.0034,"通孔",mouth:.0065,recessDepth:.025);
        Assert.Empty(specification.CreationConflict("3 × ⌀3.4 通孔 ⌴ ⌀6.5 深25"));
        Assert.NotEmpty(specification.CreationConflict("3 × ⌀3.4 通孔 ⌴ ⌀6.5 深2.5"));
        Assert.NotEmpty(specification.CreationConflict("3 × ⌀6.5 通孔 ⌴ ⌀3.4 深25"));
    }

    [Fact]
    public void OrdinateMismatchUsesTheDisplayPrecisionAndMeasuredDirection()
    {
        Assert.False(Rules.RejectStation(.040407,.04041,2,false));
        Assert.False(Rules.RejectStation(.040407,.04040,2,true));
        Assert.True(Rules.RejectStation(.040407,.04040,2,false));
        Assert.True(Rules.RejectStation(.040407,.040,3,false));
        Assert.True(Rules.RejectStation(.040407,-.040407,3,false));
        Assert.False(Rules.RejectStation(.040407,.040407,-1,false));
    }

    [Fact]
    public void HoleTableRequiresTwoValidAxesAndUniqueCoordinatePairs()
    {
        Assert.True(Rules.VerifiedTableAxes(new[]{0d,0,.1,0,0,0,0,.1}));
        Assert.False(Rules.VerifiedTableAxes(new[]{0d,0,-.1,0,0,0,0,.1}));
        Assert.False(Rules.VerifiedTableAxes(new[]{0d,0,.1,0,0,0,0,0}));
        Assert.False(Rules.VerifiedTableAxes(new[]{0d,0,.1,0,0,0,0,double.PositiveInfinity}));

        var holes=new[]{(.012,.020),(.018,.027)};
        Assert.Equal(new[]{1,0},Rules.MatchTableRows(holes,new[]{holes[1],holes[0]}));
        Assert.Empty(Rules.MatchTableRows(holes,new[]{(.012,.027),(.018,.020)}));
        Assert.Empty(Rules.MatchTableRows(holes,new[]{holes[0],holes[0]}));
    }
}
