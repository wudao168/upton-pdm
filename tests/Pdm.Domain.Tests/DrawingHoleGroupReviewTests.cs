using R = Upton.Pdm.SolidWorks.Drawing.DrawingAnnotationRules;

namespace Upton.Pdm.Domain.Tests;

public sealed class DrawingHoleGroupReviewTests
{
    [Fact]
    public void InterleavedOpeningsNeedOneLeaderPerRegion()
    {
        var row=new[]{(0d,0d),(4d,0d),(12d,0d)};
        Assert.Equal(new[]{0,0,1},R.HoleRegions(row,new[]{(8d,0d)},2));
        Assert.Equal(new[]{0,0,0},R.HoleRegions(row,new[]{(8d,10d)},2));
        Assert.Equal(new[]{1,0},R.HoleRegions(new[]{(0d,12d),(0d,0d)},new[]{(0d,6d)},2));
    }

    [Fact]
    public void TemplateSpacingDoesNotChangeTheOriginalFitClass()
    {
        Assert.True(R.PreservesFit("Ø8 H7","Ø8H 7 深10"));
        Assert.False(R.PreservesFit("Ø8H7","Ø8H8 深10"));
        Assert.False(R.PreservesFit("Ø8H7","Ø8 深10"));
        Assert.False(R.FitEvidence("4-Ø8 深10"));
    }

    [Fact]
    public void SectionTargetRequiresTwoCoplanarAxes()
    {
        var entry=new[]{0d,0d,0d,1d,0d,0d,.002};
        var bore=new[]{.02,0d,0d,0d,1d,0d,.005};
        Assert.True(R.CrossStation(entry,bore,out var junction));
        Assert.Equal(.02,junction[0]);
        bore[2]=.001;
        Assert.False(R.CrossStation(entry,bore,out _));
    }

    [Fact]
    public void GroupRequiresMatchingMachiningAndProtectsIndependentFits()
    {
        Assert.True(R.CompatibleMachining("钻孔","钻孔","","",false,false));
        Assert.False(R.CompatibleMachining("钻孔","铰孔","","",false,false));
        Assert.True(R.IndependentHoleRequirement("Ø8H7通孔"));
        Assert.False(R.CompatibleMachining("钻孔","钻孔","","",true,false));
        Assert.False(R.CompatibleMachining("钻孔","钻孔","销孔","",false,true));
    }

    [Fact]
    public void DrillPointCannotSupplyTheCylinderDepth()
    {
        bool Valid(string text)=>R.PlainHoleEvidence(text,1,.004,R.HoleEnd.DrillPoint,.012,R.WallExtent.Unverified);
        Assert.False(Valid("Ø4 钻尖深12"));
        Assert.False(Valid("Ø4 深10 钻尖深12"));
        Assert.True(Valid("Ø4 深12 钻尖深14"));
        Assert.False(Valid("Ø4 Ø5 深12"));
    }

    [Fact]
    public void ThreadGradeAndTerminationBelongToTheThreadLine()
    {
        bool Valid(string text)=>R.VerifiedThreadLabel(text,"M6",.012,R.TapExtent.Depth,"5H");
        Assert.True(Valid("2-M6-5H 深12\nØ5 通孔"));
        Assert.False(Valid("2-M6-6H 深12"));
        Assert.False(Valid("2-M6-5H 通孔\nØ5 深12"));
        Assert.False(Valid("2-M6-5H 深12 通孔"));
        Assert.False(Valid("2-M6-5H 深12 深15"));
    }

    [Fact]
    public void SectionDepthUsesOpeningAndEffectiveEndEvenOnReverseSide()
    {
        Assert.True(R.CumulativeDepth(.020,.024,.032,1,.004,.012));
        Assert.True(R.CumulativeDepth(.020,.012,-.004,2,.004,.012));
        Assert.False(R.CumulativeDepth(.020,.024,.032,1,.004,.008));
        Assert.False(R.CumulativeDepth(.020,.024,.008,1,.004,.012));
        Assert.False(R.CumulativeDepth(.020,.024,.024,1,.004,.004));
    }

    [Theory]
    [InlineData("2-⌀5.5 通孔",true)]
    [InlineData("2 x <MOD-DIAM>5.5 THRU",true)]
    [InlineData("2-⌀5.5 单侧通孔",false)]
    [InlineData("⌀5.5 通孔",false)]
    [InlineData("2-⌀5.5 深18",false)]
    [InlineData("2-⌀5.5 通孔 待核对",false)]
    [InlineData("2-⌀5.55 通孔",false)]
    [InlineData("2-⌀5.5 通孔 ⌴ ⌀10 深5",false)]
    [InlineData("3-⌀5.5 通孔",false)]
    [InlineData("2-2-⌀5.5 通孔",false)]
    public void GroupMustBindSizeCountAndScopeTogether(string text,bool ok)
    {
        Assert.Equal(ok,R.PlainHoleEvidence(text,2,.0055,R.HoleEnd.Through,.017,R.WallExtent.Through));
        Assert.Equal(ok,new R.NativeHole(2,.0055,"通孔").Conflict(text)=="");
    }

    [Fact]
    public void SideWallIsNotBlindOrFullThrough()
    {
        var spec=new R.NativeHole(2,.007,"单侧通孔");
        Assert.Empty(spec.Conflict("2-⌀7 单侧通孔"));
        Assert.NotEmpty(spec.Conflict("2-⌀7 单侧通孔 深8"));
        Assert.NotEmpty(spec.Conflict("2-⌀7 通孔"));
        Assert.False(R.PlainHoleEvidence("2-⌀7 通孔",2,.007,R.HoleEnd.Through,.01,R.WallExtent.Unverified));
        Assert.False(R.PlainHoleEvidence("2-⌀7 深10",2,.007,R.HoleEnd.Unknown,.01,R.WallExtent.Unverified));
    }

    [Theory]
    [InlineData("4-M8深16，底孔 ⌀6.8 深20",true)]
    [InlineData("4-M8 底孔深16",false)]
    [InlineData("4-M8深20，底孔 ⌀6.8 深16",false)]
    [InlineData("4-M8深16 深20",false)]
    [InlineData("4-M8 通孔",false)]
    [InlineData("M8深16",false)]
    [InlineData("4-M8×1.0深16",false)]
    public void ThreadGroupUsesEffectiveDepth(string text,bool expected) =>
        Assert.Equal(expected,new R.NativeHole(4,.0068,"深16","M8").Conflict(text)=="");

    [Fact]
    public void OppositeViewsRequireBijectionAndSameSource()
    {
        double[] A(double x)=>new[]{x,.02,.03,0,0,1,.003};
        var exits=new[]{A(.01),A(.04)};
        var other=new[]{A(.04),A(.01)};
        Assert.True(R.CanShareOpenings(true,true,true,exits,other));
        Assert.False(R.CanShareOpenings(false,true,true,exits,other));
        Assert.False(R.CanShareOpenings(true,false,true,exits,other));
        Assert.False(R.CanShareOpenings(true,true,false,exits,other));
        Assert.False(R.CanShareOpenings(true,true,true,exits,new[]{A(.01),A(.01)}));
        Assert.False(R.CanShareOpenings(true,true,true,exits,new[]{A(.01),A(.05)}));
    }

    [Fact]
    public void RecessRejectsWrongStageAndConflictingDepth()
    {
        var spec=new R.NativeHole(1,.0066,"深18",mouth:.011,recessDepth:.0068);
        Assert.Empty(spec.Conflict("⌀6.6 深18 ⌴ ⌀11 深6.8"));
        Assert.NotEmpty(spec.Conflict("⌀6.6 深6.8 ⌴ ⌀11 深18"));
        Assert.NotEmpty(spec.Conflict("⌀6.6 深18 ⌴ ⌀11 深6.8 深12"));
        Assert.NotEmpty(spec.Conflict("⌀6.6 深18 ⌴ ⌀11 通孔 深6.8"));
        Assert.NotEmpty(spec.Conflict("⌀6.6 深18"));
        Assert.False(R.CompleteRecess("⌀6.6 通孔 ⌵ ⌀12.8×90° 深3",true,true,.0066,.0128,Math.PI/2,0));
    }

    [Fact]
    public void PitchCannotFillMissingAxesInAnUnevenOrShiftedRow()
    {
        var row=new[]{.01,.02,.03};
        var y=new[]{.04,.04,.04};
        Assert.True(R.PitchStationsVerified(row,y,1e-6));
        Assert.True(R.PitchStationsVerified(row.Reverse().ToArray(),y,1e-6));
        Assert.False(R.PitchStationsVerified(row,new[]{.04,.05,.04},1e-6));
        Assert.False(R.PitchStationsVerified(new[]{.01,.02,.04},y,1e-6));
        Assert.False(R.PitchStationsVerified(y,y,1e-6));
        Assert.False(R.PitchStationsVerified(row,y,0));
        Assert.Contains("Y",R.MissingHole("螺纹孔",1,true,false));
        Assert.Contains("X",R.MissingHole("沉孔",1,false,true));
    }
    [Fact]
    public void NativeWordingAndSeparatorsRemainValidOnNewAndExistingSheets()
    {
        var through=new R.NativeHole(1,.020,"通孔");
        Assert.Empty(through.Conflict("⌀20 贯穿"));
        Assert.Empty(through.CreationConflict("⌀20 贯穿"));
        Assert.Empty(through.CreationConflict("⌀20 通孔"));
        var pattern=new R.NativeHole(3,.005,"深10","M6");
        Assert.Empty(pattern.Conflict("3 x M6深10"));
        Assert.Empty(pattern.CreationConflict("3 x M6深10"));
        Assert.Empty(pattern.CreationConflict("3-M6深10"));
        var tap=new R.NativeHole(1,.009,"深12","M10×1.0");
        Assert.Empty(tap.Conflict("M10x1.0深12"));
        Assert.Empty(tap.CreationConflict("M10x1.0深12"));
        Assert.Empty(tap.CreationConflict("M10×1.0深12"));
    }
}
