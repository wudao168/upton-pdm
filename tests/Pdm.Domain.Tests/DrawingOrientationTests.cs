using Rules = Upton.Pdm.SolidWorks.Drawing.DrawingAnnotationRules;

namespace Upton.Pdm.Domain.Tests;

public sealed class DrawingOrientationTests
{
    [Theory]
    [InlineData(.09499,3)]
    [InlineData(.095,-2)]
    [InlineData(.096,-2)]
    public void MachiningFaceMustReachNinetyFivePercentOfLargestEnvelope(double depth,int expected)
    {
        var plan=new Rules.MainOrientation(new[]{.2,.1,depth});
        plan.AddMouth(-2,new[]{0d,-.05,.02},true,false);
        plan.Select(.3,.2);
        Assert.Equal(expected,plan.Face);
        Assert.Equal(expected==-2,Rules.MainAreaEligible(.2*depth,.2*.1));
    }

    [Fact]
    public void StepsAndHoleStationsAreComparedWithinEachCandidateProjection()
    {
        var plan=new Rules.MainOrientation(new[]{.2,.1,.096});
        plan.Select(.3,.2);
        Assert.Equal(3,plan.Face);
        plan.AddMouth(2,new[]{0d,.05,.02},false,false);
        plan.AddMouth(2,new[]{0d,.05,-.02},false,false);
        Assert.Equal(2,plan.Counts(2).Count);
        plan.AddMouth(3,new[]{0d,.01,.048},false,false);
        plan.Select(.3,.2);
        Assert.Equal(2,plan.Face);
        plan.AddStep(3,1,.04);
        plan.Select(.3,.2);
        Assert.Equal(3,plan.Face);
        var cube=new Rules.MainOrientation(new[]{.1,.1,.1});
        cube.Select(.3,.2);
        Assert.Equal(3,cube.Face);
        cube.WorkUp=3;
        cube.Select(.3,.2);
        Assert.Equal(3,cube.Up);
    }

    [Fact]
    public void PreserveSpareLeftOnlyWithClearanceAndPreferVerifiedTopThickness()
    {
        Assert.True(Rules.AllowSpareLeftView(true,true,true,.15,.1,.3,.2));
        Assert.False(Rules.AllowSpareLeftView(true,true,true,.16,.1,.3,.2));
        Assert.False(Rules.AllowSpareLeftView(true,true,false,.1,.1,.3,.2));
        Assert.False(Rules.AllowSpareLeftView(false,true,true,.1,.1,.3,.2));
        Assert.True(Rules.KeepTopForThickness(true,true,false,false));
        Assert.False(Rules.KeepTopForThickness(true,false,false,false));
        Assert.False(Rules.KeepTopForThickness(true,true,false,true));
    }

    [Fact]
    public void LocalBreakoutIsLimitedToIsolatedBlindStepsWithoutASafeStandardSlot()
    {
        Assert.True(Rules.PreferLocalShoulder(false,true,false,false,1,1,false));
        Assert.False(Rules.PreferLocalShoulder(true,true,false,false,1,1,false));
        Assert.False(Rules.PreferLocalShoulder(false,true,true,false,1,1,false));
        Assert.False(Rules.PreferLocalShoulder(false,true,false,false,1,2,false));
        Assert.False(Rules.PreferLocalShoulder(false,true,false,false,1,1,true));
    }

    [Fact]
    public void RoundCountersinksWinTiedFaceCountsOnlyWithTheRealOpeningDirection()
    {
        var plan=new Rules.MainOrientation(new[]{.060,.040,.008});
        var normal=new[]{0d,0d,-1d};
        foreach(var (x,y) in new[]{(-.025,.01),(-.025,-.01),(-.0013,0d),(.02,.015),(.02,-.015)})
        {
            var tapped=x>0;
            var rim=new[]{x,y,-.004,0,0,1,tapped ? .0025 : .0033};
            var throat=new[]{x,y,-.0024,0,0,-1,.0017};
            var recessed=Rules.ConeMouth(rim,throat,normal,.0034,.0066,Math.PI/2);
            Assert.Equal(!tapped,recessed);
            Assert.False(Rules.ConeMouth(throat,rim,new[]{0d,0d,1d},.0034,.0066,Math.PI/2));
            plan.AddMouth(-3,rim,recessed,false);
            plan.AddMouth(3,new[]{x,y,.004},false,false);
        }
        plan.Select(.3,.2);
        Assert.Equal((5,3,0),plan.Counts(-3));
        Assert.Equal((5,0,0),plan.Counts(3));
        Assert.Equal(-3,plan.Face);
        Assert.True(Rules.WholeConeRim(-2*Math.PI));
        Assert.False(Rules.WholeConeRim(Math.PI));
        Assert.False(Rules.WholeConeRim(6.2));
        Assert.False(Rules.WholeConeRim(double.NaN));
    }

    [Fact]
    public void ConicalSlotMouthWinsWhenBothSidesHaveTheSameFiveStations()
    {
        var p=new Rules.MainOrientation(new[]{.8,.19,.055});
        var normal=new[]{0d,0d,1d};
        foreach(var x in new[]{-.38,-.19,0,.19,.38})
        {
            bool End(double y) => Rules.ConeMouth(new[]{x,y,.0275,0,0,1,.006},
                new[]{x,y,.0248,0,0,-1,.0033},normal,.0066,.012,Math.PI/2);
            var front=End(.0700) && End(.0834);
            p.AddMouth(3,new[]{x,.0767,.0275},front,true);
            p.AddMouth(-3,new[]{x,.0767,.0245},false,true);
        }
        p.Select(.3,.2);
        Assert.Equal((5,5,5),p.Counts(3));
        Assert.Equal((5,0,5),p.Counts(-3));
        Assert.Equal(3,p.Face);
    }

    [Fact]
    public void ConicalSlotRejectsExitDifferentAxesWrongAngleAndDifferentThroat()
    {
        var rim=new[]{.02,.025,-.003,0,0,1,.006};
        var inner=new[]{.02,.025,-.0003,0,0,-1,.0033};
        var normal=new[]{0d,0d,-1d};
        bool End(double[]? throat) => Rules.ConeMouth(rim,throat,normal,.0066,.012,Math.PI/2);
        Assert.True(End(inner));
        Assert.False(End(null));
        Assert.False(End(rim));
        Assert.False(Rules.ConeMouth(rim,inner,new[]{0d,0d,1d},.0066,.012,Math.PI/2));
        Assert.False(Rules.ConeMouth(rim,inner,normal,.0066,.012,Math.PI/3));
        Assert.False(Rules.ConeMouth(rim,inner,normal,.0065,.012,Math.PI/2));
        inner[0]+=.0001;
        Assert.False(End(inner));
        inner[0]=.02;
        inner[5]=0;
        Assert.False(End(inner));
        inner[5]=-1;
        inner[1]=double.NaN;
        Assert.False(End(inner));
    }

    [Fact]
    public void ViewBorderIsIncludedInFirstClearanceAndCenterRowDoesNotReplaceADesignDatum()
    {
        const double border=.00588;
        Assert.Equal(.010,Rules.LocationOffset(1,.010,border)+border,8);
        Assert.Equal(.010+3*Rules.VisualRowStep,Rules.LocationOffset(4,.010,border)+border,8);
        Assert.True(Rules.CenterRowDatum(new[]{.07,.07,.07},.07,.5,null));
        Assert.False(Rules.CenterRowDatum(new[]{.07,.07,.07},.07,.5,.02));
        Assert.False(Rules.CenterRowDatum(new[]{.07,.071},.07,.5,null));
        Assert.False(Rules.CenterRowDatum(Array.Empty<double>(),.07,.5,null));
    }

    [Fact]
    public void EquivalentCoveragePrefersTheMachiningFaceIncludingItsRecesses()
    {
        var p = new Rules.MainOrientation(new[]{.2,.12,.01});
        p.AddMouth(3,new[]{.04,0,.005},false,false);
        p.AddMouth(3,new[]{-.04,0,.005},false,false);
        p.AddMouth(-3,new[]{.04,0,-.005},true,false);
        p.AddDetail(-3);
        p.Select(.3,.2);
        Assert.Equal(-3,p.Face);
        p.AddMouth(-3,new[]{-.04,0,-.005},false,false);
        p.AddMouth(-3,new[]{.04,0,-.002},false,false);
        p.AddDetail(3);
        p.AddDetail(3);
        p.Select(.3,.2);
        Assert.Equal((2,1,1),p.Counts(-3));
        Assert.Equal(3,p.Face);
    }

    [Fact]
    public void ShoulderAndRecessAtTheSameStationAreOneOpening()
    {
        var p = new Rules.MainOrientation(new[]{.1,.02,.09});
        p.AddMouth(2,new[]{0,.004,.02},false,false);
        p.AddMouth(2,new[]{0,.01,.02},true,false);
        p.AddMouth(-2,new[]{0,-.01,.02},true,false);
        p.Select(.3,.2);
        Assert.Equal((1,1,0),p.Counts(2));
        Assert.Equal(2,p.Face);
        p.AddDetail(-2);
        p.Select(.3,.2);
        Assert.Equal(-2,p.Face);
    }

    [Theory]
    [InlineData("+Y",0,1,2)]
    [InlineData("X",1,-2,1)]
    [InlineData("-Y",2,-1,-2)]
    [InlineData("-x",3,2,-1)]
    public void WorkPoseBeatsContactAndLandscape(string direction,int turns,int right,int up)
    {
        var p=new Rules.MainOrientation(new[]{.1,.23,.02}) { WorkUp=Rules.DirectedAxis(direction),MountNormal=-1 };
        p.AddContact(2,1);
        p.Select(.36,.16);
        Assert.Equal((turns,right,up),(p.Turns,p.Right,p.Up));
    }

    [Fact]
    public void TallPlateLiesHorizontallyButUBracketOpensUp()
    {
        var p = new Rules.MainOrientation(new[]{.12,.18,.015});
        p.Select(.3,.2);
        Assert.Equal(2,Math.Abs(p.Right));
        p.AddContact(2,.99);
        p.AddContact(-2,.25);
        p.AddContact(1,1);
        p.AddContact(-1,1);
        p.Select(.3,.2);
        Assert.Equal(-2,p.Up);
        p.MountNormal=-2;
        p.Select(.3,.2);
        Assert.Equal(2,p.Up);
    }

    [Fact]
    public void ShaftAndPinDistinguishLargeEnd()
    {
        var p = new Rules.MainOrientation(new[]{.012,.08,.012}) {Shaft=2,LargeEnd=-2};
        p.Select(.31,.18);
        Assert.Equal(2,p.Right);
        p.Pin=true;
        p.Select(.31,.18);
        Assert.Equal(2,p.Right);
        var shortPin=new Rules.MainOrientation(new[]{.012,.025,.012}) {Shaft=2,LargeEnd=-2,LeadEnd=-2,Pin=true,SingleBody=true,WorkingDiameter=.012};
        shortPin.Select(.31,.18);
        Assert.Equal(-2,shortPin.Up);
    }

    [Fact]
    public void NativeFitRequiresOriginalQuantityDiameterAndDepth()
    {
        const string label="2 x  <MOD-DIAM>  6  H7  +   0.01 0.00   <HOLE-DEPTH>  15";
        Assert.True(Rules.NativeBlindFit(label,2,.006,.015));
        Assert.False(Rules.NativeBlindFit(label,1,.006,.015));
        Assert.False(Rules.NativeBlindFit(label,2,.008,.015));
        Assert.False(Rules.NativeBlindFit(label,2,.006,.014));
        Assert.False(Rules.NativeBlindFit("2-⌀6 ↧15",2,.006,.015));
    }

    [Fact]
    public void AddedProjectionOnlyImportsToleranceInSelectedViewAndPitchRequiresAnOrigin()
    {
        Assert.Equal(0,Rules.OpeningDimensionMask(2,4,false));
        Assert.Equal(Rules.ModelDimensionMask(2,4,true),Rules.OpeningDimensionMask(2,4,true));
        Assert.True(Rules.CanContinuePitch(true,.30,.0001));
        Assert.False(Rules.CanContinuePitch(false,.30,.0001));
        Assert.False(Rules.CanContinuePitch(true,0,.0001));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(-1)]
    [InlineData(2)]
    [InlineData(-2)]
    [InlineData(3)]
    [InlineData(-3)]
    public void EveryStandardFrameIsRightHandedAndAudited(int face)
    {
        var span=new[]{.08,.08,.08};
        span[Math.Abs(face)-1]=.01;
        var p=new Rules.MainOrientation(span);
        p.AddMouth(face,new double[3],false,false);
        p.Select(.3,.2);
        Assert.Equal(face,p.Face);
        var m=new double[13];
        int r=(Math.Abs(p.Right)-1)*3;
        int u=(Math.Abs(p.Up)-1)*3+1;
        int n=(Math.Abs(p.Face)-1)*3+2;
        m[r]=Math.Sign(p.Right);
        m[u]=Math.Sign(p.Up);
        m[n]=Math.Sign(p.Face);
        var det=m[0]*(m[4]*m[8]-m[5]*m[7])-m[1]*(m[3]*m[8]-m[5]*m[6])+m[2]*(m[3]*m[7]-m[4]*m[6]);
        Assert.Equal(1d,det);
        Assert.Null(p.Difference(m));
        var table=(double[])m.Clone();
        table[9]=.33;
        table[12]=.25;
        Assert.True(Rules.SameDrawingOrientation(table,m));
        m[r]*=-1;
        Assert.False(Rules.SameDrawingOrientation(table,m));
        Assert.Equal(Rules.MainRotationRule,p.Difference(m));
        m[n]*=-1;
        Assert.Equal(Rules.MainFaceRule,p.Difference(m));
    }
}
