using Rules=Upton.Pdm.SolidWorks.Drawing.DrawingAnnotationRules;
using Site=Upton.Pdm.SolidWorks.Drawing.DrawingAnnotationRules.LeaderSite;
using Side=Upton.Pdm.SolidWorks.Drawing.DrawingAnnotationRules.LeaderBandSide;

namespace Upton.Pdm.Domain.Tests;

public sealed class DrawingLeaderAlignmentTests
{
    [Theory]
    [InlineData((int)Side.Left)]
    [InlineData((int)Side.Right)]
    [InlineData((int)Side.Top)]
    [InlineData((int)Side.Bottom)]
    public void MixedLeadersShareOneRailAndReserveFullBoxes(int sideValue)
    {
        var side=(Side)sideValue;
        var bent=new Site(side,true,.1,.05,.05,.014,.015,0);
        var direct=new Site(side,false,.102,.055,.053,.012,.01,.002);
        Assert.True(Rules.LeaderNeighbours(bent,direct,.008));
        var pitch=Rules.LeaderPitch(bent,direct,.008);
        Assert.Equal(.013+Rules.TextGap(true),pitch,9);
        var target=Rules.LeaderPairTarget(direct,bent,.008,1);
        Assert.Equal(direct.Shift(bent.Rail,target),Rules.LeaderTrials(direct,bent,target,.008).First());
        Assert.True(Rules.LeaderTooClose(bent,new Site(side,false,.1,target-.0001,.053,.012,.01,.002),.008));
    }

    [Fact]
    public void LeaderPlacementPrefersShortReachAndKeepsTheRadiusOnItsRay()
    {
        var peer=new Site(Side.Right,false,.100,.050,.050,.003,.01,0);
        var item=new Site(Side.Right,true,.105,.062,.058,.003,.01,.004);
        var shift=Rules.LeaderTrials(item,peer,.080,.008).First();
        Assert.True(shift.Y<=0);
        var radial=Rules.RadialAlignment(item,peer,.008);
        Assert.True(radial.HasValue);
        Assert.Equal(-.005,radial.Value.X,9);
        Assert.Equal(-.002,radial.Value.Y,9);
        Assert.True(Rules.KeepsRadialDirection(item,new Site(Side.Right,true,.1,.06,.058,.003,.005,.002)));
        Assert.False(Rules.KeepsRadialDirection(item,new Site(Side.Right,true,.1,.062,.058,.003,.005,.004)));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(-1)]
    public void PairedChamfersShortenAlongNormalAndKeepNativeArrow(int sign)
    {
        var side=sign>0?Side.Right:Side.Left;
        var outer=new Site(side,true,sign*.169385281,.021715,.0302,.0035,sign*.008485281,-.008485281);
        var inner=new Site(side,true,sign*.163763782,.039336,.0422,.0035,sign*.002863782,-.002863782);
        Assert.True(Rules.LeaderOffRail(outer,inner));
        var move=Rules.ChamferColumnShift(outer,inner,.008,.0035);
        Assert.True(move.HasValue);
        Assert.Equal(inner.Rail,outer.Rail+move.Value.X,9);
        Assert.Equal(-sign*move.Value.X,move.Value.Y,9);
        Assert.Null(Rules.ChamferColumnShift(inner,outer,.008,.0035));
        Assert.Null(Rules.ChamferColumnShift(outer,inner,.008,.005));
        Assert.Null(Rules.ChamferColumnShift(outer,inner,.008,0));
        var moved=new Site(side,true,outer.Rail+move.Value.X,outer.Along+move.Value.Y,outer.Tip,
            outer.Span,outer.Run+move.Value.X,outer.Rise+move.Value.Y);
        Assert.False(Rules.LeaderOffRail(moved,inner));
        Assert.False(Rules.LeaderTooClose(moved,inner,.008));
        Assert.False(Rules.LeaderReversed(moved,inner));
        Assert.True(Rules.KeepsChamferDirection(outer,moved));
    }

    [Fact]
    public void NearbyDiameterReservesRoomOnlyWithinActualSheetAndKeepsOppositeArrow()
    {
        var side=new Site(Side.Right,true,.19642,.17154,.18185,.005,.12007,-.01031);
        Assert.True(Rules.AcrossView(side,.05937,.18937));
        var space=Rules.NearLeaderShift(.01947,.102,.02346,.008,.004);
        Assert.True(space>0);
        Assert.Null(Rules.NearLeaderShift(.01947,.005,.02346,.008,.004));
        Assert.Null(Rules.NearLeaderShift(.07,.1,.02346,.008,.004));
        Assert.Null(Rules.NearLeaderShift(.01947,.1,.02346,0,.004));
        var left=new Site(Side.Left,true,.055,.190,.185,.005,-.012,.005);
        Assert.False(Rules.AcrossView(left,.05937,.18937));
    }

    [Fact]
    public void ThroughPilotDoesNotTurnFiniteThreadIntoThroughThread()
    {
        var extent=Rules.VerifiedTapExtent(true,true,.020,.012);
        Assert.Equal(Rules.TapExtent.Depth,extent);
        Assert.False(Rules.VerifiedThreadLabel("M6","M6",.012,extent));
        Assert.False(Rules.VerifiedThreadLabel("M6 通孔","M6",.012,extent));
        Assert.True(Rules.VerifiedThreadLabel("M6深12","M6",.012,extent));
    }

    [Theory]
    [InlineData((int)Side.Left,-1)]
    [InlineData((int)Side.Right,1)]
    [InlineData((int)Side.Top,1)]
    [InlineData((int)Side.Bottom,-1)]
    public void ClosePairsRespectTemplatePitchAndTheFullTextBox(int sideValue,int direction)
    {
        var side=(Side)sideValue;
        var anchor=new Site(side,true,.100,.045,.045,.010,.03,0);
        var item=new Site(side,true,.100,.045+direction*.005,.045+direction*.004,.014,.03,.001);
        Assert.True(Rules.LeaderTooClose(anchor,item,.008));
        var pitch=Rules.LeaderPitch(item,anchor,.008);
        Assert.True(pitch>.012);
        var target=Rules.LeaderPairTarget(item,anchor,.008,direction);
        Assert.Equal(.045+direction*pitch,target,9);
        var delta=Rules.LeaderTrials(item,anchor,target,.008).First();
        Assert.Equal(item.Shift(anchor.Rail,target),delta);
        Assert.False(Rules.LeaderTooClose(anchor,new Site(side,true,.1,target,item.Tip,item.Span,.03,0),.008));
    }

    [Fact]
    public void PairKeepsSafeSpacingAndReversesOnlyOutOfOrderText()
    {
        var anchor=new Site(Side.Right,false,.1,.045,.045,.003,.03,0);
        var item=new Site(Side.Right,false,.1,.061,.058,.003,.03,.003);
        Assert.Equal(item.Along,Rules.LeaderPairTarget(item,anchor,.008,1));
        var reversed=new Site(Side.Right,false,.1,.061,.035,.003,.03,.026);
        Assert.Equal(.037,Rules.LeaderPairTarget(reversed,anchor,.008,-1),9);
    }

    private static readonly (double,double,double,double) Body=(.1,.1,.2,.2);

    [Theory]
    [InlineData(.17,.185,.17)]
    [InlineData(.17,.198,.17)]
    public void FoldUsesActualJointRegardlessOfWordLengthOrEndpointOrder(double knee,double end,double expected)
    {
        var site=Rules.LeaderLocation((.10,.04,.168,.064),(knee,.054,end,.059),
            new[]{(end,.055,knee,.055),(.144,.058,.197,.054),(knee,.055,.144,.059)});
        Assert.True(site.HasValue && site.Value.Bent);
        Assert.Equal(Side.Right,site.Value.Side);
        Assert.Equal(expected,site.Value.Rail,8);
    }

    [Fact]
    public void TopBottomUseShoulderHeightAndStraightLeadersUseNearestTextEdge()
    {
        var top=Rules.LeaderLocation(Body,(.13,.22,.15,.24),new[]{(.15,.219,.13,.219),(.13,.219,.11,.17)});
        var bottom=Rules.LeaderLocation(Body,(.11,.07,.16,.08),new[]{(.12,.15,.14,.079),(.14,.079,.16,.079)});
        var straight=Rules.LeaderLocation(Body,(.04,.13,.08,.14),new[]{(.08,.13,.12,.16)});
        Assert.Equal(.219,top!.Value.Rail);
        Assert.Equal(.079,bottom!.Value.Rail);
        Assert.Equal((.01,.02),Round(top.Value.Shift(.239,.15)));
        Assert.Equal(.08,straight!.Value.Rail);
        Assert.False(straight.Value.Bent);
        Assert.False(Rules.LeaderNeighbours(top.Value,bottom.Value,.008));
        Assert.Null(Rules.LeaderLocation(Body,(.11,.11,.15,.13),new[]{(.12,.12,.15,.15)}));
        Assert.Null(Rules.LeaderLocation(Body,(.21,.12,.25,.14),new[]{(.17,.13,.2,.14),(.21,.14,.25,.14)}));
    }

    private static (double,double) Round((double X,double Y) p)=>(Math.Round(p.X,6),Math.Round(p.Y,6));

    [Fact]
    public void EvenSpacingUsesAvailableExtentAndRadialExtensionPreservesDirection()
    {
        Site Row(double y)=>new(Side.Right,true,.16,y,.12,.005,.01,.02);
        Assert.Equal(.006,Rules.LeaderExtra(new[]{Row(.025),Row(.045),Row(.053)},.008),7);
        Assert.Equal(0,Rules.LeaderExtra(new[]{Row(.025),Row(.031),Row(.036)},.008));
        Assert.Equal((.004,.008),Round(Rules.RadialExtensions(Row(.14),.008).First()));
        Assert.Empty(Rules.RadialExtensions(null,.008));
    }

    [Theory]
    [InlineData((int)Side.Right,.22,.135,true)]
    [InlineData((int)Side.Left,.065,-.02,false)]
    [InlineData((int)Side.Bottom,.065,-.115,true)]
    [InlineData((int)Side.Top,.21,.075,false)]
    public void FarSideTakesPrecedenceOverAlignment(int side,double rail,double run,bool expected)
    {
        var site=new Site((Side)side,true,rail,.12,.11,.005,run,.01);
        Assert.Equal(expected,Rules.AcrossView(site,.07,.20));
    }

    [Fact]
    public void OnlyCrossAnInteriorPointOfTheBoundaryWitnessAwayFromArrows()
    {
        bool Allowed(double x,double y,double u,double v)=>
            Rules.BoundaryWitness(.07,.11,.21,.118,.225,x,y,u,v);
        Assert.True(Allowed(.078,.17,.065,.18));
        Assert.False(Allowed(.071,.17,.065,.18));
        Assert.False(Allowed(.078,.211,.065,.218));
        Assert.False(Allowed(.078,.17,.065,.17));
        Assert.False(Allowed(.078,.118,.065,.119));
    }

    [Fact]
    public void ChamferWitnessOutsideTheCornerIsACrossingEvenWhenTheWitnessIsOnTheBoundary()
    {
        bool Conflict(double start,double end,double rail,bool reversed=false) =>
            Rules.LeaderWitnessConflict(.18937,start,end,rail,.05937,.124278,.18937,.224278,
                reversed?.195855:.18737,reversed?.230763:.222278,reversed?.18737:.195855,reversed?.222278:.230763);
        Assert.True(Conflict(.221278,.268278,.266278));
        Assert.True(Conflict(.268278,.221278,.266278,true));
        Assert.False(Conflict(.127278,.088278,.090278));
        Assert.False(Conflict(.221278,.268278,.090278)); // 与该尺寸线不相连
        Assert.False(Rules.LeaderWitnessConflict(.07,.118,.225,.223,.07,.11,.25,.21,
            .078,.17,.065,.18)); // V18 保留轮廓内中段穿出
        Assert.True(Rules.LeaderWitnessConflict(.07,.118,.225,.223,.05,.11,.25,.21,
            .078,.17,.065,.18));
    }

    [Fact]
    public void OppositeArrowOfSlotCannotPassThroughAnInteriorWitness()
    {
        bool Hits(double x,double y,double u,double v)=>
            Rules.LeaderWitnessConflict(.174278,.03937,.10187,.04137,.124278,.05937,.224278,.18937,
                y,x,v,u);
        Assert.True(Hits(.070399,.169183,.069092,.175785));
        Assert.True(Hits(.069092,.175785,.070399,.169183));
        Assert.False(Hits(.072341,.159373,.081415,.113541));
        Assert.False(Hits(.068426,.168320,.064464,.173759));
        Assert.False(Hits(.074314,.160237,.108326,.113541));
        var shift=Rules.MirrorOutsideText(.12075,.12899,.13737,.14737);
        Assert.NotNull(shift);
        Assert.Equal(.14737+.13737-.12899,.12075+shift.Value,9);
        Assert.Equal(-shift.Value,Rules.MirrorOutsideText(.12075+shift.Value,.12899+shift.Value,.13737,.14737)!.Value,9);
        Assert.Null(Rules.MirrorOutsideText(.135,.14,.13737,.14737));
        Assert.Null(Rules.MirrorOutsideText(.13,.135,.14737,.13737));
        Assert.Null(Rules.MirrorOutsideText(.13,double.NaN,.13737,.14737));
    }

    [Fact]
    public void IndependentDoubleArrowTrialsRemainBoundedByThePlacementBudget()
    {
        var forward=Enumerable.Range(1,Rules.PlacementAttempts).ToArray();
        Assert.Equal(forward,Rules.WitnessSteps(.07,.01,.41));
        Assert.Equal(forward.Select(i=>-i),Rules.WitnessSteps(.35,.01,.41));
        Assert.Empty(Rules.WitnessSteps(.35,.41,.01));
        Assert.Empty(Rules.WitnessSteps(double.NaN,.01,.41));
    }

    [Fact]
    public void OppositeOverallRailUsesTemplatePitchAndDoesNotMoveInsideDimensions()
    {
        var pitch=new Rules.LinearPitch(.010,.008);
        double? Target(double current,params double[] rails) =>
            Rules.OppositeOverallRail(.124278,.224278,current,rails,pitch);
        Assert.Equal(.090278,Target(.266278,.098278,.106278,.114278,.250278)!.Value,8);
        Assert.Equal(.234278,Target(.090278)!.Value,8);
        Assert.Null(Target(.18,.250278));
        Assert.Equal(.254278,Rules.OppositeOverallRail(.124278,.224278,.09,
            new[]{.248278},new Rules.LinearPitch(.012,.006))!.Value,8);
    }

    [Fact]
    public void AligningChamferMustPreserveTheOutsideApproach()
    {
        Site Ray(double dx,double dy)=>new(Side.Right,true,.18,.04,.05,.004,dx,dy);
        var start=Ray(.01,-.01);
        Assert.True(Rules.KeepsChamferDirection(start,Ray(.008,-.004)));
        Assert.False(Rules.KeepsChamferDirection(start,Ray(.001,-.01)));
        Assert.False(Rules.KeepsChamferDirection(start,Ray(.008,.004)));
    }

    [Fact]
    public void AlignHolePairWithoutReversingOrderAndSplitDistantBands()
    {
        var a=new Site(Side.Right,true,.17194,.06682,.05910,.005,.043,.00772);
        var b=new Site(Side.Right,true,.16909,.05682,.05875,.005,.025,-.00193);
        var far=new Site(Side.Right,true,.17,.101,.085,.005,.022,.016);
        Assert.Equal((-.00285,0d),Round(Rules.LeaderTrials(a,b,a.Along,.008).First()));
        Assert.False(Rules.LeaderReversed(a,b));
        Assert.Empty(Rules.LeaderTrials(a,far,a.Along,.008));
        var reversed=new Site(Side.Right,true,.174,.051,.069,.013,.02,-.018);
        Assert.True(Rules.LeaderReversed(reversed,b));
        Assert.True(Rules.LeaderPitch(reversed,b,.008)>.009);
        Assert.All(Rules.LeaderTrials(reversed,b,reversed.Along,.008),p=>Assert.True(p.Y+reversed.Along>b.Along));
    }
}
