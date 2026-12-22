using R = Upton.Pdm.SolidWorks.Drawing.DrawingAnnotationRules;

namespace Upton.Pdm.Domain.Tests;

public class DrawingWitnessAndHoleTests
{
    [Fact]
    public void LaterBossPreventsAThroughTapEvenWhenWizardStillSaysThrough()
    {
        var extent=R.VerifiedTapExtent(true,false,.011,.011);
        Assert.Equal(R.TapExtent.Depth,extent);
        Assert.True(R.VerifiedThreadLabel("M30 深11","M30",.011,extent));
        Assert.False(R.VerifiedThreadLabel("M30 通孔","M30",.011,extent));
        Assert.False(R.VerifiedThreadLabel("M30 深11.5","M30",.011,extent));
        Assert.False(R.VerifiedThreadLabel("M30","M30",.011,extent));
        Assert.Equal(R.TapExtent.Through,R.VerifiedTapExtent(true,true,.011,.011));
        Assert.Equal(R.TapExtent.Depth,R.VerifiedTapExtent(true,true,.020,.011));
        Assert.Equal(R.TapExtent.Unverified,R.VerifiedTapExtent(true,false,.010,.011));
        Assert.Equal(R.TapExtent.Unverified,R.VerifiedTapExtent(true,false,.010,0));
    }

    [Theory]
    [InlineData(true,false,false,false,true,1,true)]
    [InlineData(false,true,false,false,true,2,true)]
    [InlineData(true,false,true,false,true,1,false)]
    [InlineData(true,false,false,true,true,1,false)]
    [InlineData(true,false,false,false,false,1,false)]
    [InlineData(true,false,false,false,true,0,false)]
    [InlineData(true,false,false,false,true,2,false)]
    [InlineData(false,true,false,false,true,1,false)]
    [InlineData(false,false,false,false,true,1,false)]
    [InlineData(true,true,false,false,true,1,false)]
    public void RingReviewFiltersUnrelatedReferencesBeforeReadingGeometry(bool diameter,bool linear,
        bool callout,bool overridden,bool visible,int references,bool expected)
    {
        Assert.Equal(expected,R.RingCandidate(diameter,linear,callout,overridden,visible,references));
    }

    [Theory]
    [InlineData("D1@凸台-拉伸1@板-1@工程图视图2","工程图视图2","D1@凸台-拉伸1",true)]
    [InlineData("RD5@工程图视图2","工程图视图2","RD5@工程图视图2",false)]
    [InlineData("RD5@工程图视图2","工程图视图1",null,false)]
    [InlineData("D1@草图1@板-1@装配体-1@正视图","正视图",null,false)]
    [InlineData("D1@@板-1@正视图","正视图",null,false)]
    [InlineData("D1@草图1@正视图","正视图",null,false)]
    [InlineData(null,"正视图",null,false)]
    public void ReadbackOnlyUsesQualifiedKeysOfTheCurrentView(string? selection,string view,
        string? expected,bool imported)
    {
        Assert.Equal(expected,R.ReadbackKey(selection,view,out var model));
        Assert.Equal(imported,model);
    }

    [Theory]
    [InlineData("D1@倒角1","倒角1","D1@倒角1")]
    [InlineData("壁厚@抽壳1@阀体.SLDPRT","抽壳1","壁厚@抽壳1")]
    [InlineData("D1@倒角12@零件1","倒角1",null)]
    [InlineData("D1@倒角1@零件1@工程图视图1","倒角1",null)]
    [InlineData("D1@倒角1@","倒角1",null)]
    [InlineData("RD5@工程图视图2","切除1",null)]
    [InlineData("@凸台1","凸台1",null)]
    [InlineData("D2@@零件","",null)]
    [InlineData(null,"拉伸1",null)]
    public void ModelParametersRequireTheExactFeatureOwner(string? selection,string feature,string? expected)
    {
        Assert.Equal(expected,R.FeatureParameterKey(selection,feature));
    }

    [Fact]
    public void CounterboreShouldersNeedAllStationsAndAClosingAngle()
    {
        var row=new[]{(0d,.01875),(.01623798,-.009375),(-.01623798,-.009375)};
        Assert.True(R.CompleteShoulderRing(3,true,row,out var diameter,out var angle));
        Assert.Equal(.0375,diameter,7);
        Assert.Equal(90,angle,5);
        Assert.False(R.CompleteShoulderRing(4,true,row,out _,out _));
        Assert.False(R.CompleteShoulderRing(3,false,row,out _,out _));
        row[1]=(.01875,0d);
        Assert.False(R.CompleteShoulderRing(3,true,row,out _,out _));
        row[1]=row[2];
        Assert.False(R.CompleteShoulderRing(3,true,row,out _,out _));
    }

    [Theory]
    [InlineData(true,true,true,true,true,false,true)]
    [InlineData(false,true,true,true,true,false,false)]
    [InlineData(true,false,true,true,true,false,false)]
    [InlineData(true,true,false,true,true,false,false)]
    [InlineData(true,true,true,false,true,false,false)]
    [InlineData(true,true,true,true,false,false,false)]
    [InlineData(true,true,true,true,true,true,false)]
    public void ProfilePriorityRequiresASingleVerifiedVisibleCylinder(bool same,bool pair,bool shoulder,
        bool length,bool space,bool internalFeature,bool expected)
    {
        Assert.Equal(expected,R.PreferMainProfile(same,pair,shoulder,length,space,internalFeature));
    }

    [Fact]
    public void WitnessMustStartAtTheFeatureNotMerelyCrossIt()
    {
        Assert.True(R.WitnessStartsAt(.1,.101,.249,.250,.260,.001));
        Assert.True(R.WitnessStartsAt(.1,.249,.101,.260,.250,.001));
        Assert.False(R.WitnessStartsAt(.1,.101,.249,.200,.230,.001));
        Assert.False(R.WitnessStartsAt(.1,.101,.249,.251,.260,.001));
    }
    [Fact]
    public void EqualDiameterAtAnotherStationIsNotTheTransferredRim()
    {
        var a=new[]{0d,0,0,1,0,0,.01};
        var b=new[]{0d,0,0,-1,0,0,.01};
        Assert.True(R.SameOpening(a,b));
        b[0]=.003;
        Assert.False(R.SameOpening(a,b));
        b[0]=0;
        b[1]=.001;
        Assert.False(R.SameOpening(a,b));
        b[1]=0;
        b[6]=.0225;
        Assert.False(R.SameOpening(a,b));
    }

    [Fact]
    public void OppositeOutlinesMustOverlapAndMatchTheRealCylinderAxis()
    {
        Assert.True(R.CylinderSpan(.05,.03,.04,.02,1,.003));
        Assert.False(R.CylinderSpan(.05,.03,.04,.02,1,-.003));
        Assert.False(R.CylinderSpan(.05,.03,.041,.02,1,.003));
        Assert.False(R.CylinderSpan(.05,.03,.04,.02,2,.003));
    }

    [Fact]
    public void SectionDepthNeedsBothAxialStationsNotJustTheSameValue()
    {
        Assert.True(R.SameLinearExtent(.125,.114,.114,.125,R.StationTolerance));
        Assert.False(R.SameLinearExtent(.125,.114,.115,.126,R.StationTolerance));
        Assert.False(R.VerifiedThreadLabel("M3深11","M30",.011,R.TapExtent.Depth));
        Assert.False(R.VerifiedThreadLabel("M30深11","M30",.011,R.TapExtent.Through));
    }
    [Fact]
    public void DepthRecoveryUsesTheWizardVariableOnlyOnASinglePlainThread()
    {
        var limited=new R.NativeHole(1,.005,"深12","M6");
        const string through="<hw-fstsze> 通孔";
        var formats=new[]{"TAP-DRILLTHRU(ct)=<hw-fstsze>深<hw-threaddepth>"};
        Assert.Equal("<hw-fstsze>深<hw-threaddepth>",R.TapDepthDefinition(through,limited,formats));
        Assert.Equal(through,R.TapDepthDefinition(through,limited,Array.Empty<string>()));
        Assert.Equal(through,R.TapDepthDefinition(through,limited,new[]{"TAP-DRILLTHRU(ct)=<hw-fstsze>深12"}));
        Assert.Equal(through,R.TapDepthDefinition(through,limited,formats.Append("TAP-DRILLTHRU(ct)=<hw-fstsze>↧<hw-threaddepth>")));
        Assert.Equal(through,R.TapDepthDefinition(through,new R.NativeHole(1,.005,"通孔","M6"),formats));
        Assert.Equal(through,R.TapDepthDefinition(through,new R.NativeHole(2,.005,"深12","M6"),formats));
        Assert.Equal(through+" 反面",R.TapDepthDefinition(through+" 反面",limited,formats));
    }
}
