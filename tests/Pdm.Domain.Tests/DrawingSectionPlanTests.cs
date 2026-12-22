using Rules = Upton.Pdm.SolidWorks.Drawing.DrawingAnnotationRules;
using Kind = Upton.Pdm.SolidWorks.Drawing.DrawingAnnotationRules.CutKind;

namespace Upton.Pdm.Domain.Tests;

public sealed class DrawingSectionPlanTests
{
    [Fact]
    public void SectionSubstitutesOnlyAnEquivalentGeneratedProjection()
    {
        Assert.True(Rules.ReplaceableProjection(true,true,true,false,true,2,2));
        Assert.False(Rules.ReplaceableProjection(false,true,true,false,true,2,2));
        Assert.False(Rules.ReplaceableProjection(true,true,true,true,true,2,2));
        Assert.False(Rules.ReplaceableProjection(true,true,false,false,true,2,2));
        Assert.False(Rules.ReplaceableProjection(true,true,true,false,true,2,1));
        Assert.False(Rules.ReplaceableProjection(true,true,true,false,false,2,2));
        double[] basis={1,0,0,0,1,0,0,0,1,3,4,5};
        Assert.True(Rules.SameSectionDirection(basis,basis.Take(9).ToArray()));
        Assert.False(Rules.SameSectionDirection(basis,basis.Select(x=>-x).ToArray()));
        Assert.False(Rules.SameSectionDirection(basis,null));
    }

    [Theory]
    [InlineData(true,-1,2)]
    [InlineData(false,1,-2)]
    public void StandardSectionPositionsIncludeRightAndBottomInBothProjectionMethods(bool firstAngle,int right,int bottom)
    {
        double[] front={1,0,0,0,1,0,0,0,1};
        double[] rightView={0,0,1,0,1,0,-1,0,0};
        double[] bottomView={1,0,0,0,0,-1,0,1,0};
        Assert.Equal(2,Rules.SectionMotherPriority(front,rightView));
        Assert.Equal(3,Rules.SectionMotherPriority(front,bottomView));
        Assert.Equal(right,Rules.StandardSectionRay(front,rightView,firstAngle));
        Assert.Equal(bottom,Rules.StandardSectionRay(front,bottomView,firstAngle));
        Assert.True(Rules.OnProjectionRay(right,Math.Sign(right)*.08,0));
        Assert.False(Rules.OnProjectionRay(right,-Math.Sign(right)*.08,0));
        Assert.True(Rules.OnProjectionRay(bottom,0,Math.Sign(bottom)*.08));
        Assert.False(Rules.OnProjectionRay(bottom,.08,0));
        Assert.Equal(0,Rules.StandardSectionRay(front,front,firstAngle));
    }

    [Fact]
    public void RealContoursAreRequiredAfterSketchFiltering()
    {
        Assert.True(Rules.OpenEndOnly(false,true,true));
        Assert.False(Rules.OpenEndOnly(true,true,true));
        Assert.True(Rules.RebuildContourSpan(1,1,.012,.012));
        Assert.False(Rules.RebuildContourSpan(2,1,.012,.012));
        Assert.False(Rules.RebuildContourSpan(1,1,.012,.015));
    }

    [Fact]
    public void PairedHoleSpacingReservesRoomForNestedSlotWidths()
    {
        var widths=new[]{(-.0023,.0023,.013),(-.00165,.00165,.007)};
        Assert.Equal(.024,Rules.PairedHoleOffset(.014,-.026,.026,widths),8);
        Assert.Equal(.014,Rules.PairedHoleOffset(.014,0,.026,widths),8);
        Assert.Equal(.014,Rules.PairedHoleOffset(.014,-.026,.026,widths.Take(1)),8);
    }

    [Fact]
    public void SplitRimRequiresTwoOppositeExtremesAndCompatibleDatum()
    {
        bool Match(double? datum,double a=-1,double b=1,double sweep=1.78) =>
            Rules.SplitRimDatum(.118,.09,1,.073,.163,datum,a,1.78,b,sweep);
        Assert.True(Match(null));
        Assert.True(Match(.118));
        Assert.False(Match(.073));
        Assert.False(Match(null,1,1));
        Assert.False(Match(null,-.1,.1));
        Assert.False(Match(null,-1,1,1.5));
    }

    [Fact]
    public void OpposedSlotEndsMustBeAtOneStation()
    {
        var axis=new[]{.12,.01,-.01,0.0,-1.0,0.0};
        Assert.Equal(-.02,Rules.ProfileCoordinate(axis,new[]{.1353,.03,-.0081}),8);
        Assert.Equal(-.02,Rules.ProfileCoordinate(axis,new[]{.1047,.03,-.0119}),8);
        Assert.True(Rules.ProfileEnds(.03,.03,.0300001,.03));
        Assert.False(Rules.ProfileEnds(.03,.03,.04,.04));
        Assert.False(Rules.ProfileEnds(.03,.031,.03,.03));
        Assert.False(Rules.ProfileEnds(double.NaN,.03,.03,.03));
    }

    [Fact]
    public void BothWitnessesAndMeasuredValueMustExceedProfile()
    {
        Assert.True(Rules.BeyondBothEnds(.073,.163,.183,.053,.130,1,.0001));
        Assert.False(Rules.BeyondBothEnds(.073,.163,.183,.053,.090,1,.0001));
        Assert.False(Rules.BeyondBothEnds(.073,.163,.073,.203,.130,1,.0001));
        Assert.False(Rules.BeyondBothEnds(.073,.163,.073,.163,.180,.5,.0001));
    }

    [Fact]
    public void ReadOnlyProfileComparesCapturedArrowsAtViewScale()
    {
        var first = new[] { .053, .1 };
        var second = new[] { .183, .1 };
        var span = Rules.ArrowSpan(first,second,.5);
        Assert.True(Rules.BeyondBothEnds(.073,.163,.183,.053,span,.5,.0001));
        Assert.False(Rules.BeyondBothEnds(.073,.163,.183,.053,span,1,.0001));
        Assert.False(Rules.BeyondBothEnds(.073,.163,.183,.053,Rules.ArrowSpan(first,null,.5),.5,.0001));
    }

    [Fact]
    public void ClippedConeProbesUseActualFaceAxisAndRejectUnusableSamples()
    {
        var axis=new[]{.01,.02,.03,0.0,-2.0,0.0};
        var ring=Rules.ConeProbeRing(axis,new[]{.013,.015,.034,1.0,0.0,0.0});
        Assert.NotNull(ring);
        Assert.Equal(.01,ring[0],9);
        Assert.Equal(.015,ring[1],9);
        Assert.Equal(.03,ring[2],9);
        Assert.Equal(-1,ring[4]);
        Assert.Equal(.005,ring[6],9);
        Assert.Null(Rules.ConeProbeRing(new double[6],new double[3]));
        Assert.Null(Rules.ConeProbeRing(axis,new[]{.01,.015,.03}));
        Assert.Null(Rules.ConeProbeRing(axis,new[]{double.NaN,.015,.03}));
        Assert.Null(Rules.ConeProbeRing(axis,null));
    }

    [Fact]
    public void ApprovedPlanUsesUpperCenteredLabelAboveTheWholeGroup()
    {
        Assert.Equal(Enumerable.Range(1,14).Select(i=>$"P{i:00}"),Rules.SectionStandards.Select(p=>p.Id));
        Assert.Contains("上方居中",Rules.SectionStandards.Single(p=>p.Id=="P10").Requirement);
        var y=Rules.SectionTitleY(.18,.004,.001);
        Assert.True(Rules.SectionTitleMatches(.1,y-.002,.1,.18));
        Assert.False(Rules.SectionTitleMatches(.1,.179,.1,.18));
        Assert.False(Rules.SectionTitleMatches(.112,y-.002,.1,.18));
        Assert.False(Rules.SectionTitleMatches(.1,y-.002,.1,.182));
    }

    [Fact]
    public void IndependentEvidenceIsRequiredBeforeExtendingThePlan()
    {
        Assert.False(Rules.RequireBoreSection(false,true,false,true));
        Assert.True(Rules.RequireBoreSection(true,true,false,true));
        Assert.True(Rules.RequireBoreSection(false,false,false,true));
        Assert.True(Rules.RequireBoreSection(false,true,true,true));
        Assert.True(Rules.RequireBoreSection(false,true,false,false));
        Assert.True(Rules.CanAddSection(1,false));
        Assert.False(Rules.CanAddSection(2,false));
        Assert.True(Rules.CanAddSection(2,true));
        Assert.False(Rules.CanAddSection(3,true));
        Assert.Equal(Kind.None,Rules.SelectCut(true,local:true));
        Assert.Equal(Kind.Local,Rules.SelectCut(false,local:true));
        Assert.Equal(Kind.Half,Rules.SelectCut(false,longitudinal:true,symmetricExterior:true));
        Assert.Equal(Kind.Full,Rules.SelectCut(false,longitudinal:true));
        Assert.Equal(Kind.Removed,Rules.SelectCut(false,profileOnly:true));
        Assert.Equal(Kind.Oblique,Rules.SelectCut(false,inclined:true));
    }

    [Fact]
    public void RemovedSectionRequiresOpposingWallsWithCommonCutAndDistinctIdentity()
    {
        Assert.True(Rules.ProfileStation(.01,.05,.035,.005,.0153,-.0153,.0046,.0046,out var station));
        Assert.Equal(.0225,station,8);
        Assert.False(Rules.ProfileStation(.01,.02,.03,.04,.0153,-.0153,.0046,.0046,out _));
        Assert.False(Rules.ProfileStation(.01,.05,.035,.005,.0153,.0153,.0046,.0046,out _));
        Assert.False(Rules.ProfileStation(.01,.05,.035,.005,.0153,-.0153,.0046,.0033,out _));
        Assert.True(Rules.RemovedProfile("UPLM移出断面A"));
        Assert.False(Rules.RemovedProfile("剖面视图 A-A"));
        Assert.False(Rules.SectionDisplayMatches(true));
        Assert.True(Rules.SectionDisplayMatches(true,true));
        Assert.False(Rules.SectionDisplayMatches(false,true));
    }

    private static double[] Segments(double[][] p) => p.Zip(p.Skip(1),
        (a,b)=>new[]{a[0],a[1],0,b[0],b[1],0}).SelectMany(x=>x).ToArray();

    [Fact]
    public void JogIsNotSectionEvidenceAndTurnsAvoidSolidEdges()
    {
        var a=(.02,.03,.003);
        var b=(.08,.06,.004);
        var path=Rules.CompoundCut(a,b,(0,0,.1,.1),null,new[]{a,b},Array.Empty<(double,double,double,double)>(),.001);
        Assert.Equal(Kind.Stepped,Rules.SelectCut(false,path:path));
        var p=path.Path!;
        Assert.Equal(4,p.Length);
        var segments=Segments(p);
        Assert.True(Rules.CutThrough(segments,new[]{.02,.03}));
        Assert.True(Rules.CutThrough(segments,new[]{.08,.06}));
        Assert.False(Rules.CutThrough(segments,new[]{p[1][0],.045}));
        segments[6]+=.0005;
        Assert.False(Rules.CutThrough(segments,new[]{.02,.03}));
        var edges=new[]{(0d,.045,.1,.045),(.05,0d,.05,.1)};
        Assert.Null(Rules.CompoundCut(a,b,(0,0,.1,.1),null,new[]{a,b},edges,.001).Path);
        Assert.Null(Rules.CompoundCut(a,(.08,.03,.002),(0,0,.1,.1),null,new[]{a},edges,.001).Path);
    }

    [Fact]
    public void RotatedCutMustTraverseBothActualAxesAndHasNoVirtualChord()
    {
        var a=(.08,.05,.004);
        var b=(.05,.02,.003);
        var edges=Array.Empty<(double,double,double,double)>();
        var cut=Rules.CompoundCut(a,b,(0,0,.1,.1),(.05,.05),new[]{a,b},edges,.001);
        Assert.Equal(Kind.Rotated,Rules.SelectCut(false,path:cut));
        var segments=Segments(cut.Path!);
        Assert.True(Rules.CutThrough(segments,new[]{.08,.05}));
        Assert.True(Rules.CutThrough(segments,new[]{.05,.02}));
        Assert.False(Rules.CutThrough(segments,new[]{.065,.035}));
        Assert.Null(Rules.CompoundCut(a,b,(0,0,.1,.1),(.05,.05),new[]{a,b,(.077,.054,.005)},edges,.001).Path);
    }

    [Fact]
    public void RecessDepthStartsAtTheActualEntryAndRetainsDirectionAndQuantity()
    {
        var floor=new[]{.02,.03,.005};
        var normal=new[]{0d,0,1};
        var end=new[]{.02,.03,.0011};
        Assert.True(Rules.BlindShoulder(floor,normal,end,.0046,.0085));
        Assert.False(Rules.BlindShoulder(floor,normal,end,.0046,.0039));
        Assert.False(Rules.BlindShoulder(floor,normal,new[]{.0201,.03,.0011},.0046,.0085));
        var text=Rules.CounterboreCallout(2,.0045,.008,.0046,"深 8.5 mm",true,false);
        Assert.Equal("2-⌀4.5 ↧8.5\n反面⌴ ⌀8 ↧4.6",text);
        Assert.False(Rules.SameRecessCallout(text,text.Replace("反面","")));
        Assert.False(Rules.SameRecessCallout(text,text.Replace("2-","4-")));
        var front=Rules.CounterboreCallout(1,.0045,.008,.0046,"深 8.5",false,false);
        var pilot=Rules.RecessParts(front,.0045,true);
        Assert.True(Rules.SameRecessCallout(pilot.Prefix+"4.5"+pilot.Suffix,front));
        Assert.DoesNotContain("反面",pilot.Suffix);
    }

    [Fact]
    public void InPlaceDepthUsesTheModelEvenOnScaledViewsAndHatchingIsPeriodic()
    {
        var front=new[]{0d,0,.016};
        var rear=new[]{0d,0,-.002};
        var matrix=new[]{1d,0,0,0,1,0,0,0,1,0,0,0,2};
        var axis=new[]{.002,.003,.006,1,0,0};
        Assert.True(Rules.BreakoutDepth(axis,matrix,front,rear,out var depth));
        Assert.Equal(.01,depth,9);
        Assert.False(Rules.BreakoutDepth(axis,matrix,rear,front,out _));
        axis[5]=.1;
        Assert.False(Rules.BreakoutDepth(axis,matrix,front,rear,out _));
        axis[5]=double.NaN;
        Assert.False(Rules.BreakoutDepth(axis,matrix,front,rear,out _));
        axis[5]=0;
        front[2]=double.PositiveInfinity;
        Assert.False(Rules.BreakoutDepth(axis,matrix,front,rear,out _));
        Assert.True(Rules.SameHatching(Math.PI/4,1,Math.PI*1.25,1));
        Assert.False(Rules.SameHatching(Math.PI/4,1,-Math.PI/4,1));
        Assert.False(Rules.SameHatching(Math.PI/4,1,Math.PI/4,2));
    }
}
