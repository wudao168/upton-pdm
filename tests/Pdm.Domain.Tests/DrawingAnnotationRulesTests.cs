using Upton.Pdm.SolidWorks.Drawing;

namespace Upton.Pdm.Domain.Tests;

public sealed class DrawingAnnotationRulesTests
{
    [Fact]
    public void D56PhysicalStationsUseScaledModelToleranceAndRequireVisibleGeometry()
    {
        double[] stations={.01,.05,.07};
        Assert.False(DrawingAnnotationRules.UnprojectedStation(.0500001,0,.1,.2,stations));
        Assert.True(DrawingAnnotationRules.UnprojectedStation(.0505,0,.1,.2,stations));
        Assert.False(DrawingAnnotationRules.UnprojectedStation(.0505,0,.1,.2,Array.Empty<double>()));
        Assert.False(DrawingAnnotationRules.UnprojectedStation(.12,0,.1,.2,stations));
    }

    [Fact]
    public void D56UnresolvedRealOrProtectedMeasurementsAreNotDropped()
    {
        Assert.True(DrawingAnnotationRules.SketchOnlyStation(true,true,true,true,false));
        Assert.False(DrawingAnnotationRules.SketchOnlyStation(true,true,true,false,false));
        Assert.False(DrawingAnnotationRules.SketchOnlyStation(false,true,true,true,true));
        Assert.False(DrawingAnnotationRules.SketchOnlyStation(true,false,true,true,true));
        Assert.False(DrawingAnnotationRules.SketchOnlyStation(true,true,false,true,true));
    }

    [Fact]
    public void D55LastRailKeepsOffsetFromRealOutlineOnBothSides()
    {
        Assert.Equal(.126,DrawingAnnotationRules.FirstChainRail(.130,-1,.006),8);
        Assert.Equal(.134,DrawingAnnotationRules.FirstChainRail(.130,1,.006),8);
    }

    [Fact]
    public void D53UseTheClosestWallEndOnTheFinalRailSide()
    {
        Assert.True(DrawingAnnotationRules.ChainEdgeRank(100,95,true)<DrawingAnnotationRules.ChainEdgeRank(10,90,true));
        Assert.True(DrawingAnnotationRules.ChainEdgeRank(5,12,false)<DrawingAnnotationRules.ChainEdgeRank(90,10,false));
    }

    [Fact]
    public void D41OnlyUniqueStationsOnOneSideTriggerAndTotalsFollow()
    {
        var a=Enumerable.Range(1,8).Select(i=>(true,true,0d,(double)i,0d,false)).ToList();
        a.Add((true,true,0,20,0,true));
        a.Add((true,true,0,8,0,false));
        a.Add((true,false,0,9,0,false));
        a.Add((false,true,0,10,0,false));
        Assert.False(DrawingAnnotationRules.ViewChainRequired(0,false,a,.001));
        Assert.True(DrawingAnnotationRules.ViewChainRequired(2,false,a,.001));
        a.Add((true,true,8,9,0,false));
        Assert.True(DrawingAnnotationRules.ViewChainRequired(0,false,a,.001));
    }

    [Fact]
    public void D45BothSlotWallsAndOppositeStationsMustBeVerified()
    {
        Assert.False(DrawingAnnotationRules.ChainSpanCovered(110,390,0,new[]{110d,500d},.001));
        Assert.True(DrawingAnnotationRules.ChainSpanCovered(110,390,0,new[]{110d,390d},.001));
        Assert.True(DrawingAnnotationRules.ChainSpanCovered(0,500,0,new[]{500d},.001));
        Assert.False(DrawingAnnotationRules.ChainSpanCovered(-14,14,0,new[]{14d},.001));
        Assert.True(DrawingAnnotationRules.CenterWidthReference(-14,14,0,true,.001));
        Assert.False(DrawingAnnotationRules.CenterWidthReference(-14,14,0,false,.001));
        Assert.False(DrawingAnnotationRules.CenterWidthReference(0,28,0,true,.001));
    }

    [Theory]
    [InlineData("功能_定位",true)]
    [InlineData("关键尺寸@草图1",true)]
    [InlineData("CTQ_1",true)]
    [InlineData("总长@草图1",false)]
    [InlineData("D1@草图1",false)]
    public void D50ProtectOnlyDesignatedControls(string name,bool expected) =>
        Assert.Equal(expected,DrawingAnnotationRules.PreserveChainControl(name));

    [Fact]
    public void D39TextClearanceIdentifiesThePeerWithoutClaimingInkOverlap()
    {
        var warning=DrawingAnnotationRules.TextContactFinding("11-<MOD-DIAM>11 通孔\r\n<HOLE-SPOT>⌀18 <HOLE-DEPTH>11");
        Assert.Contains("11-⌀11 通孔 ⌴⌀18 深 11",warning);
        Assert.Contains("净空可能不足",warning);
        Assert.DoesNotContain("相交",warning);
        Assert.DoesNotContain("<",warning);
    }

    [Fact]
    public void D20ClosedChainRequiresContinuousSegmentsAndOverall()
    {
        Assert.True(DrawingAnnotationRules.ClosedSegments(new[]{(.0,.12),(.08,.12),(.02,.08),(.0,.02)},.000001));
        Assert.False(DrawingAnnotationRules.ClosedSegments(new[]{(.0,.12),(.08,.12),(.021,.08),(.0,.02)},.000001));
        Assert.False(DrawingAnnotationRules.ClosedSegments(new[]{(.0,.12),(.0,.12),(.0,.02)},.000001));
        Assert.False(DrawingAnnotationRules.ClosedSegments(new[]{(.0,.12),(.0,.04),(.0,.02)},.000001));
    }

    [Fact]
    public void D34ShortAdjacentArrowsNeedAFullFreeRail()
    {
        var levels=DrawingAnnotationRules.VisualLayers(new[]{(.008,.034),(.008,.010),(.0,.001)});
        Assert.Equal(3,levels.Distinct().Count());
        Assert.False(DrawingAnnotationRules.SeparateShortRails(.0,.001,.010,.020));
        Assert.False(DrawingAnnotationRules.SeparateShortRails(.0,.010,.010,.020));
    }

    [Fact]
    public void BlindThreadDepthIsIndependentOfDrillDepth()
    {
        Assert.True(DrawingAnnotationRules.ConflictingTapDepth("M10x1.25深20","M10x1.25",.015));
        Assert.True(DrawingAnnotationRules.ConflictingTapDepth("4-M4 ↧ 11","M4",.008));
        Assert.False(DrawingAnnotationRules.ConflictingTapDepth("M10×1.25深15，底孔深26.25","M10x1.25",.015));
        Assert.False(DrawingAnnotationRules.ConflictingTapDepth("M4 底孔深11","M4",.008));
        Assert.False(DrawingAnnotationRules.ConflictingTapDepth("M4深0.5IN","M4",.008));
        Assert.False(DrawingAnnotationRules.ConflictingTapDepth("M4 通孔","M4",.008));
    }

    [Fact]
    public void HoleLayerOnlyRestoredOnNewVerifiedVisibleReferences()
    {
        bool Match(bool fresh=true,bool attached=true,bool visible=true,bool print=true,string layer="",string expected="孔标注",int overrides=0) =>
            DrawingAnnotationRules.CanRestoreHoleLayer(fresh,attached,visible,print,layer,expected,overrides);
        Assert.True(Match());
        Assert.True(Match(expected:"CUSTOM"));
        Assert.False(Match(fresh:false));
        Assert.False(Match(attached:false));
        Assert.False(Match(visible:false));
        Assert.False(Match(print:false));
        Assert.False(Match(expected:""));
        Assert.False(Match(layer:"用户指定"));
        Assert.False(Match(overrides:1));
    }

    [Theory]
    [InlineData("5 X -3 贯穿",.005,.002,true)]
    [InlineData("8 × −2 通孔",.008,.006,true)]
    [InlineData("5 X -3 贯穿",.005,.006,false)]
    [InlineData("5 X -3 贯穿",.006,.002,false)]
    [InlineData("5 X 2 贯穿",.005,.002,false)]
    [InlineData("5 X -3 深10",.005,.002,false)]
    public void NativeSlotLengthOnlyChangesWithExactBoundGeometry(string text,double width,double pitch,bool match)
    {
        const string original="<hw-diam> X <hw-slot-length> <hw-thru>";
        Assert.Equal(match,DrawingAnnotationRules.SlotWidthOnly(original,text,width,pitch,out var def));
        Assert.Equal(match?"<hw-diam> <hw-thru>":original,def);
        Assert.False(DrawingAnnotationRules.SlotWidthOnly("5 X -3 贯穿",text,width,pitch,out _));
    }

    [Fact]
    public void CompanyTemplateWinsWithoutResettingOtherDrawingTemplates()
    {
        var fixture = Directory.CreateTempSubdirectory("drawing-template-test-");
        try
        {
            var pack = fixture.CreateSubdirectory("企业套件");
            var templates = pack.CreateSubdirectory("01-文件模板");
            var other = fixture.CreateSubdirectory("独立模板");
            pack.CreateSubdirectory(DrawingAnnotationRules.TableDirectory);
            File.WriteAllText(Path.Combine(templates.FullName, "工程图.drwdot"), "company");
            File.WriteAllText(Path.Combine(templates.FullName, "工程图-第三角法.drwdot"), "company");
            File.WriteAllText(Path.Combine(other.FullName, "工程图.drwdot"), "standalone");
            Assert.True(DrawingAnnotationRules.CompanyDrawingTemplate(Path.Combine(templates.FullName, "工程图.drwdot")));
            Assert.True(DrawingAnnotationRules.CompanyDrawingTemplate(Path.Combine(templates.FullName, "工程图-第三角法.drwdot")));
            Assert.False(DrawingAnnotationRules.CompanyDrawingTemplate(Path.Combine(other.FullName, "工程图.drwdot")));
        }
        finally
        {
            fixture.Delete(recursive: true);
        }
        Assert.Equal(.010,DrawingAnnotationRules.FirstDimensionOffset);
        Assert.Equal(.008,DrawingAnnotationRules.VisualRowStep);
    }

    [Fact]
    public void D17ZeroIsNotAReadingAndTheNinthLocationTriggers()
    {
        var readings=Enumerable.Range(0,10).Select(i=>i*.005)
            .Where(v=>DrawingAnnotationRules.EffectiveStation(v,DrawingAnnotationRules.StationTolerance)).ToArray();
        Assert.Equal(9,readings.Length);
        Assert.False(DrawingAnnotationRules.EffectiveStation(double.NaN,.000001));
        Assert.False(DrawingAnnotationRules.LocationGroup(1));
        Assert.False(DrawingAnnotationRules.LinkPerimeter(readings.Length-1,0));
        Assert.True(DrawingAnnotationRules.LinkPerimeter(readings.Length,0));
        Assert.True(DrawingAnnotationRules.LinkPerimeter(2,2));
    }

    [Fact]
    public void D129ThreeNearStationsDoNotRequireAnotherCluster()
    {
        var small=new[]{(.010,.010),(.011,.010),(.012,.010)};
        Assert.True(DrawingAnnotationRules.OverfullStations(small.Select(h=>h.Item1).ToArray()));
        Assert.True(DrawingAnnotationRules.HasCrowdedHoleStations(small));
        Assert.True(DrawingAnnotationRules.HasCrowdedHoleStations(small.Concat(small.Select(h=>(h.Item1+.04,h.Item2))).ToArray()));
        Assert.False(DrawingAnnotationRules.HasCrowdedHoleStations(small.Select(h=>(h.Item1*5,h.Item2)).ToArray()));
        Assert.True(DrawingAnnotationRules.FitsTablePrecision(.02733));
        Assert.False(DrawingAnnotationRules.FitsTablePrecision(.027331));
    }

    [Fact]
    public void D22ToD25KeepThroughAndBlindTerminationAndExplicitSpecialGrades()
    {
        Assert.Equal("M6深12",DrawingAnnotationRules.ThreadCallout("M6","6H",false,"12"));
        Assert.Equal("M6 通孔",DrawingAnnotationRules.ThreadCallout("M6","",true,""));
        Assert.Equal("M10×1.0-5H深14",DrawingAnnotationRules.ThreadCallout("M10x1.0","5H",false,"14"));
        Assert.Equal("M10×1.25深15",DrawingAnnotationRules.ThreadCallout("M10X1.25","6H",false,"15"));
        Assert.Equal("4-M4深8",DrawingAnnotationRules.RepeatedSizePrefix(4)+DrawingAnnotationRules.ThreadCallout("M4","6H",false,"8"));
        Assert.Equal("深15",DrawingAnnotationRules.EndText(DrawingAnnotationRules.HoleEnd.Flat,.015));
        Assert.Equal("通孔",DrawingAnnotationRules.EndText(DrawingAnnotationRules.HoleEnd.Through,.015));
        Assert.True(DrawingAnnotationRules.InlineThrough(" 通孔"));
        Assert.True(DrawingAnnotationRules.InlinePlainDepth("深8.5"));
        Assert.False(DrawingAnnotationRules.InlinePlainDepth("深8 反面"));
        Assert.False(DrawingAnnotationRules.InlinePlainDepth("深度待核实"));
        Assert.True(DrawingAnnotationRules.SeparateThrough("通孔"));
        Assert.True(DrawingAnnotationRules.MatchesEnd("⌀8 贯穿",DrawingAnnotationRules.HoleEnd.Through,.015));
        Assert.False(DrawingAnnotationRules.MatchesEnd("⌀8 通孔",DrawingAnnotationRules.HoleEnd.Flat,.015));
    }
    [Fact]
    public void ProjectedChamferNeedsTheActualLineAtBothRimsAndTheTipOnTheFiniteEdge()
    {
        var matrix=new double[]{0,1,0,-1,0,0,0,0,1,.3,.2,0,2};
        var a=new[]{.29,.2,0};
        var b=new[]{.289,.201,0};
        Assert.True(DrawingAnnotationRules.SupportsConeSide(new[]{.001,.006,0,-1,-1,0},matrix,a,b));
        Assert.False(DrawingAnnotationRules.SupportsConeSide(new[]{.001,.006,.0001,-1,-1,0},matrix,a,b));
        Assert.False(DrawingAnnotationRules.SupportsConeSide(new[]{0,.005,0,1,-1,0},matrix,a,b));
        Assert.False(DrawingAnnotationRules.SupportsConeSide(new[]{0,.005,0,0,0,0},matrix,a,b));
        Assert.False(DrawingAnnotationRules.SupportsConeSide(null,matrix,a,b));
        int reads=0;
        bool WrongFeature(){reads++;return false;}
        Assert.False(DrawingAnnotationRules.ConfirmConeSide(new[]{0,.005,0,1,-1,0},matrix,a,b,WrongFeature));
        Assert.Equal(0,reads);
        Assert.False(DrawingAnnotationRules.ConfirmConeSide(new[]{.001,.006,0,-1,-1,0},matrix,a,b,WrongFeature));
        Assert.Equal(1,reads);
        Assert.True(DrawingAnnotationRules.ConfirmConeSide(new[]{.001,.006,0,-1,-1,0},matrix,a,b,()=>true));
        Assert.True(DrawingAnnotationRules.ChamferTipOnEdge(new[]{.28,.2,0,.2895,.2005,0},a,b,2));
        Assert.False(DrawingAnnotationRules.ChamferTipOnEdge(new[]{.28,.2,0,.288,.202,0},a,b,2));
        Assert.False(DrawingAnnotationRules.ChamferTipOnEdge(new[]{.28,.2,0,.2895,.2008,0},a,b,2));
        Assert.False(DrawingAnnotationRules.ChamferTipOnEdge(null,a,b,2));
    }

    [Theory]
    [InlineData(.184,.225891,1)]
    [InlineData(.220,.020,-1)]
    public void ShortChamferCanMoveEnclosingTotalOnlyOutward(double length,double rail,int sign)
    {
        var targets=DrawingAnnotationRules.OuterRailTargets(length-.0005,length,0,length,rail,rail,.04,.21).ToArray();
        Assert.Equal(2,targets.Length);
        Assert.Equal(rail+sign*DrawingAnnotationRules.VisualRowStep,targets[0],8);
        Assert.Empty(DrawingAnnotationRules.OuterRailTargets(length-.0005,length,0,length,rail,rail+.003,.04,.21));
        Assert.Empty(DrawingAnnotationRules.OuterRailTargets(length-.0005,length,0,length-.0002,rail,rail,.04,.21));
        Assert.Empty(DrawingAnnotationRules.OuterRailTargets(length-.0005,length,0,length,.12,.12,.04,.21));
        Assert.Empty(DrawingAnnotationRules.OuterRailTargets(0,length,0,length,rail,rail,.04,.21));
    }

    [Fact]
    public void ConcentricDoubleDiametersRetainConflictButDifferentCentersNeedRouting()
    {
        var a=(.34248,.20501,.008);
        Assert.True(DrawingAnnotationRules.CommonDiameterCenter(a,(.34248,.20501,.006)));
        Assert.False(DrawingAnnotationRules.CommonDiameterCenter(a,(.34248,.20502,.006)));
        Assert.False(DrawingAnnotationRules.CommonDiameterCenter(a,(.34248,.20501,0)));
        Assert.False(DrawingAnnotationRules.CommonDiameterCenter(a,a));
        Assert.True(DrawingAnnotationRules.LeadersCross(-.008,0,.008,0,0,-.006,0,.006));
        Assert.True(DrawingAnnotationRules.CrossAtCenter(-.008,0,.008,0,0,-.006,0,.006,0,0));
        Assert.False(DrawingAnnotationRules.CrossAtCenter(-.008,0,.008,0,.001,-.006,.001,.006,0,0));
        Assert.False(DrawingAnnotationRules.CrossAtCenter(-.008,0,.008,0,0,0,0,.006,0,0));
    }

    [Fact]
    public void UnchangedSheetScaleDoesNotRequireANativeWrite()
    {
        Assert.True(DrawingAnnotationRules.SameSheetScale(new double[]{12,13,1,2},1,2));
        Assert.False(DrawingAnnotationRules.SameSheetScale(new double[]{12,13,2,4},1,2));
        Assert.False(DrawingAnnotationRules.SameSheetScale(null,1,2));
    }

    [Fact]
    public void LineBoundsRetainCrossingHorizontalAndVerticalLines()
    {
        Assert.True(DrawingAnnotationRules.LineBoundsMeet(0,.01,.02,.01,.01,0,.01,.03));
        Assert.False(DrawingAnnotationRules.LineBoundsMeet(0,.01,.02,.01,.03,0,.03,.03));
    }

    [Fact]
    public void AVerifiedArrowCanTrialATiedRouteOnlyWithTextClearance()
    {
        Assert.True(DrawingAnnotationRules.TrialLeaderRoute(4,0,4,true));
        Assert.False(DrawingAnnotationRules.TrialLeaderRoute(4,0,4,false));
        Assert.False(DrawingAnnotationRules.TrialLeaderRoute(4,4,4,true));
        Assert.False(DrawingAnnotationRules.TrialLeaderRoute(4,0,5,true));
        Assert.False(DrawingAnnotationRules.RoutePreservesCrossings(2,9));
        Assert.True(DrawingAnnotationRules.RoutePreservesCrossings(2,1));
    }

    [Fact]
    public void NestedShortDimensionsStayInsideTheLongDimension()
    {
        Assert.Equal(new[]{-.008,-.016},DrawingAnnotationRules.ShortRailOffsets(true,false));
        Assert.Equal(new[]{.008,-.008,.016,-.016},DrawingAnnotationRules.ShortRailOffsets(false,true,commonEnd:true));
        Assert.Equal(new[]{.008,.016,-.008,-.016},DrawingAnnotationRules.ShortRailOffsets(false,true));
        Assert.True(DrawingAnnotationRules.CanTrialShortRail(.004,1));
        Assert.False(DrawingAnnotationRules.CanTrialShortRail(.020,1));
        Assert.False(DrawingAnnotationRules.CanTrialShortRail(.004,DrawingAnnotationRules.ExtraShortRailTrials));
    }

    [Theory]
    [InlineData(.150735,.156735,.156735,.186735,true)]
    [InlineData(.150735,.158735,.156735,.186735,false)]
    [InlineData(.150735,.154735,.156735,.186735,false)]
    public void NativeLinearArrowSpansMustActuallyShareAnEnd(
        double start,double end,double otherStart,double otherEnd,bool expected)
    {
        Assert.Equal(expected,DrawingAnnotationRules.CommonLinearEnd(start,end,otherStart,otherEnd));
        Assert.Equal(expected,DrawingAnnotationRules.CommonLinearEnd(otherStart,otherEnd,start,end));
    }

    [Theory]
    [InlineData(4,4,false,true)]
    [InlineData(2,4,true,true)]
    [InlineData(2,4,false,false)]
    [InlineData(5,4,true,false)]
    public void APartialSlotProjectionNeedsTheSameOpeningPlane(int visible,int total,bool samePlane,bool expected)
    {
        Assert.Equal(expected,DrawingAnnotationRules.SlotGroupCanLabel(visible,total,samePlane));
        Assert.True(DrawingAnnotationRules.SlotStationOnPlane(new[]{.012,.030,.1},new[]{.0,.0,.1},new[]{.0,.0,1d}));
        Assert.False(DrawingAnnotationRules.SlotStationOnPlane(new[]{.012,.030,.13},new[]{.0,.0,.1},new[]{.0,.0,1d}));
    }

    [Fact]
    public void CurvedEntryShouldersRequireOneMatchingStartPerBore()
    {
        var normal=new[]{1d,0d,0d};
        var first=new[]{.0073,.007,.014};
        var second=new[]{.0073,.032,.014};
        var floors=new[]{(first,normal),(second,normal)};
        var points=new[]{new[]{.020,.032,.014},new[]{.020,.007,.014}};
        Assert.True(DrawingAnnotationRules.ShoulderStations(2,.0127,points,floors));
        Assert.Equal("2-⌀5.5 通孔\n⌴ ⌀10 ↧12.7",DrawingAnnotationRules.CounterboreCallout(2,.0055,.010,.0127,"通",false,false));
        Assert.False(DrawingAnnotationRules.ShoulderStations(1,.0127,points,floors));
        Assert.False(DrawingAnnotationRules.ShoulderStations(2,.012,points,floors));
        Assert.False(DrawingAnnotationRules.ShoulderStations(2,.0127,points,new[]{(first,normal),(first,normal)}));
        Assert.False(DrawingAnnotationRules.ShoulderStations(2,.0127,new[]{points[0],points[0]},floors));
        Assert.False(DrawingAnnotationRules.ShoulderStations(2,.0127,points,new[]{(first,normal),(second,new[]{-1d,0d,0d})}));
        points[0][2]+=.0001;
        Assert.False(DrawingAnnotationRules.ShoulderStations(2,.0127,points,floors));
    }

    [Fact]
    public void ConcentricTapRequiresAnIndependentSmallerOpeningBehindTheShoulder()
    {
        var pilot=new[]{.0073,.007,.014,1d,0d,0d,.00275};
        var normal=new[]{1d,0d,0d};
        var tap=new[]{-.001,.007,.014,-1d,0d,0d,.0021};
        Assert.True(DrawingAnnotationRules.TapBehindShoulder(pilot,normal,tap));
        Assert.False(DrawingAnnotationRules.TapBehindShoulder(pilot,normal,pilot));
        Assert.False(DrawingAnnotationRules.TapBehindShoulder(pilot,new[]{-1d,0d,0d},tap));
        Assert.False(DrawingAnnotationRules.TapBehindShoulder(pilot,normal,null));
        tap[6]=pilot[6];
        Assert.False(DrawingAnnotationRules.TapBehindShoulder(pilot,normal,tap));
        tap[6]=.0021;
        tap[2]+=.0002;
        Assert.False(DrawingAnnotationRules.TapBehindShoulder(pilot,normal,tap));
    }

    [Fact]
    public void SingleShoulderCanFaceEitherDirectionButNotAnotherConcentricThread()
    {
        var floor=new[]{.00449,.005,.0129};
        var normal=new[]{0d,0d,-1d};
        var points=new[]{new[]{.00449,.005,.0083}};
        Assert.True(DrawingAnnotationRules.ShoulderStations(1,.0046,points,new[]{(floor,normal)}));
        Assert.False(DrawingAnnotationRules.ShoulderStations(1,.0046,points,new[]{(floor,new[]{0d,0d,1d})}));
        Assert.False(DrawingAnnotationRules.ShoulderStations(1,.0046,points,new[]{(floor,new[]{0d,0d,0d})}));
        Assert.False(DrawingAnnotationRules.ShoulderStations(1,.0046,new[]{Array.Empty<double>()},new[]{(floor,normal)}));
        Assert.False(DrawingAnnotationRules.ShoulderStations(1,double.NaN,points,new[]{(floor,normal)}));
        Assert.False(DrawingAnnotationRules.ShoulderStations(0,.0046,points,new[]{(floor,normal)}));
    }

    [Fact]
    public void PatternSlotCountRequiresCompleteDistinctTwoLevelEvidence()
    {
        var slots=new (double X,double Y,bool Seed,bool Verified)[]
        {
            (.030,.015,true,true),(.030,.085,true,true),
            (.120,.015,false,true),(.120,.085,false,true)
        };
        var count=DrawingAnnotationRules.VerifiedPatternSlotCount(2,slots);
        Assert.Equal(4,count);
        Assert.True(DrawingAnnotationRules.CompleteThroughSlotRecessForModel(
            "4 x 9 X 15 完全贯穿 <HOLE-SPOT> 15 <HOLE-DEPTH> 50",count,.009,.015,.015,.050));
        Assert.False(DrawingAnnotationRules.CompleteThroughSlotRecessForModel(
            "2 x 9 X 15 完全贯穿 <HOLE-SPOT> 15 <HOLE-DEPTH> 50",count,.009,.015,.015,.050));
        Assert.False(DrawingAnnotationRules.CompleteThroughSlotRecessForModel(
            "4 x 9 X 15 完全贯穿 <HOLE-SPOT> 15 <HOLE-DEPTH> 5",count,.009,.015,.015,.050));
        Assert.Equal(0,DrawingAnnotationRules.VerifiedPatternSlotCount(3,slots));
        Assert.Equal(0,DrawingAnnotationRules.VerifiedPatternSlotCount(0,slots));
        slots[3].Verified=false;
        Assert.Equal(0,DrawingAnnotationRules.VerifiedPatternSlotCount(2,slots));
        slots[3]=(.120,.0150001,false,true);
        Assert.Equal(0,DrawingAnnotationRules.VerifiedPatternSlotCount(2,slots));
        slots[3]=(double.NaN,.085,false,true);
        Assert.Equal(0,DrawingAnnotationRules.VerifiedPatternSlotCount(2,slots));
    }

    [Theory]
    [InlineData(1,1,true)]
    [InlineData(1,0,false)]
    [InlineData(1,2,false)]
    [InlineData(2,1,false)]
    public void OnlyOneVerifiedPilotMayJoinASingleThreadCallout(int holes,int pilots,bool expected)
    {
        Assert.Equal(expected,DrawingAnnotationRules.CombineThreadPilot(holes,pilots));
    }

    [Fact]
    public void AutoReferenceUsesResidualSpaceAndDoesNotSetPlateScale()
    {
        Assert.InRange(DrawingAnnotationRules.UpperRailLimit(.294),.260,.263);
        Assert.True(DrawingAnnotationRules.ExcessOutline(0,.070,.009,.061,.1));
        Assert.False(DrawingAnnotationRules.ExcessOutline(0,.052,-.001,.051,.1));
        Assert.False(DrawingAnnotationRules.ExcessOutline(0,.052,0,.052,.1));
        Assert.True(DrawingAnnotationRules.OversizedIsometric(.104,.1386));
        Assert.False(DrawingAnnotationRules.OversizedIsometric(.104,.0693));
        Assert.False(DrawingAnnotationRules.OversizedIsometric(.104,.052));
    }

    [Fact]
    public void SlotWidthAndPitchBothDetermineRepeatedSize()
    {
        var a=DrawingAnnotationRules.SlotSize(.0066,.006);
        Assert.Equal(a,DrawingAnnotationRules.SlotSize(.0066000001,.006));
        Assert.NotEqual(a,DrawingAnnotationRules.SlotSize(.005,.006));
        Assert.NotEqual(a,DrawingAnnotationRules.SlotSize(.0066,.002));
        Assert.Equal("4-",DrawingAnnotationRules.RepeatedSizePrefix(4));
        Assert.Empty(DrawingAnnotationRules.RepeatedSizePrefix(1));
        double[][] lines={new[]{.0355,.006,0,.0355,-.01,0}};
        Assert.True(DrawingAnnotationRules.StationTouches(lines,true,.0355,.006,1,.0033,.002));
        Assert.False(DrawingAnnotationRules.StationTouches(lines,true,.0355,.0235,1,.0025,.002));
        Assert.False(DrawingAnnotationRules.StationTouches(lines,true,.0415,.006,1,.0033,.002));
    }

    [Fact]
    public void VisualRulesAlignAdjacentSpansAndKeepOverallOutside()
    {
        Assert.Equal(52, DrawingAnnotationRules.VisualRules.Length);
        for(int i=0;i<DrawingAnnotationRules.VisualRules.Length;i++)
            Assert.StartsWith($"V{i+1:00} ",DrawingAnnotationRules.VisualRules[i]);
        Assert.Equal(new[] {2,0,1,0,0}, DrawingAnnotationRules.VisualLayers(
            new[] {(.01,.09),(.01,.02),(.01,.05),(.02,.05),(.06,.08)}));
        Assert.False(DrawingAnnotationRules.IrregularGap(.008));
        Assert.True(DrawingAnnotationRules.IrregularGap(.006));
        Assert.True(DrawingAnnotationRules.IrregularGap(.003));
        Assert.True(DrawingAnnotationRules.ColumnCandidate(false,true,false,0,.026));
        Assert.False(DrawingAnnotationRules.ColumnCandidate(true,false,false,Math.PI/2,.026));
        Assert.False(DrawingAnnotationRules.ColumnCandidate(true,true,true,0,.026));
    }

    [Fact]
    public void CompactFromInsideAndExpandFromOutside()
    {
        double[] offsets={10,16,26.88,33.88,40.88,47.88,52.714};
        var order=Enumerable.Range(0,offsets.Length).OrderBy(i=>
            DrawingAnnotationRules.VisualMoveOrder(i,offsets[i],10+6*i));
        foreach(var i in order)
        {
            var to=10+6*i;
            Assert.DoesNotContain(Enumerable.Range(0,offsets.Length),j=>j!=i && Math.Abs(offsets[j]-to)<6);
            offsets[i]=to;
        }
        Assert.Equal(new double[]{10,16,22,28,34,40,46},offsets);
        Assert.True(DrawingAnnotationRules.VisualMoveOrder(3,22,28)<DrawingAnnotationRules.VisualMoveOrder(2,17,22));
    }

    [Fact]
    public void ProjectionClearanceDoesNotMoveSeparatedViewsOrCrossTheTitle()
    {
        Assert.Empty(DrawingAnnotationRules.ProjectionClearance(.0008,.022));
        Assert.Empty(DrawingAnnotationRules.ProjectionClearance(-.02,.022));
        var offsets=DrawingAnnotationRules.ProjectionClearance(.205522-.182605,.022).ToArray();
        Assert.Equal(3,offsets.Length);
        Assert.Equal(.182605-.022,.205522-offsets[0],6);
        Assert.True(.099836-offsets[0]>.294*.08);
        Assert.Equal(.008,.182605-(.205522-offsets[2]),6);
    }

    [Fact]
    public void OverflowingCalloutsSlideInsideFrameOnly()
    {
        var points=DrawingAnnotationRules.InsideFrame(.418,.176,.055,.009,.391,.279).ToArray();
        Assert.Equal((.391,.176),points[0]);
        Assert.True(points.Length>2);
        Assert.All(points,p=>{ Assert.Equal(.391,p.X); Assert.InRange(p.Y,.009,.279); });
        Assert.Empty(DrawingAnnotationRules.InsideFrame(.2,.176,.055,.009,.391,.279));
        Assert.Empty(DrawingAnnotationRules.InsideFrame(.41,.17,.42,.01,.39,.27));
    }

    [Fact]
    public void OffSheetBoreLabelsCanRetractTowardsTheOriginalArrow()
    {
        const double x=.280345,y=.3069227714621274,ax=.19894991272464682,ay=.22552997836585642;
        var points=DrawingAnnotationRules.ShorterLeaderPositions(x,y,ax,ay,.055,.011,.391,.279).ToArray();
        Assert.InRange(points.Length,2,DrawingAnnotationRules.PlacementAttempts);
        Assert.Equal(.279,points[0].Y,8);
        Assert.All(points,p=>
        {
            Assert.InRange(p.X,ax,x);
            Assert.InRange(p.Y,ay,.279);
            Assert.Equal((p.X-ax)*(y-ay),(p.Y-ay)*(x-ax),10);
        });
        Assert.True(points.Zip(points.Skip(1),(a,b)=>a.Y>b.Y).All(v=>v));
        Assert.Empty(DrawingAnnotationRules.ShorterLeaderPositions(ax,ay,ax,ay,.055,.011,.391,.279));
        Assert.Empty(DrawingAnnotationRules.ShorterLeaderPositions(x,y,ax,ay,.055,.011,.391,.211));
        Assert.Empty(DrawingAnnotationRules.ShorterLeaderPositions(.23,.25,ax,ay,.055,.011,.391,.279));
        Assert.All(DrawingAnnotationRules.ShorterLeaderPositions(-.2,.5,ax,ay,.055,.011,.391,.279),p=>
        {
            Assert.InRange(p.X,.055,.391);
            Assert.InRange(p.Y,.011,.279);
        });
    }

    [Fact]
    public void LinkFourSidesOnlyAfterSingleSideTriggerOrExistingChain()
    {
        Assert.Equal(new[]{3d,7d},DrawingAnnotationRules.AlternatePenPositions(1,9));
        Assert.Equal(new[]{7d,3d},DrawingAnnotationRules.AlternatePenPositions(9,1));
        Assert.False(DrawingAnnotationRules.LinkPerimeter(8,1));
        Assert.True(DrawingAnnotationRules.LinkPerimeter(9,0));
        Assert.True(DrawingAnnotationRules.LinkPerimeter(0,2));
        Assert.True(DrawingAnnotationRules.RailCoversSpan(true,false,true));
        Assert.True(DrawingAnnotationRules.RailCoversSpan(false,true,true));
        Assert.False(DrawingAnnotationRules.RailCoversSpan(false,false,true));
        Assert.False(DrawingAnnotationRules.RailCoversSpan(true,false,false));
        Assert.False(DrawingAnnotationRules.MixedPerimeter(1,true));
        Assert.False(DrawingAnnotationRules.MixedPerimeter(6,false));
        Assert.True(DrawingAnnotationRules.MixedPerimeter(6,true));
    }

    [Fact]
    public void RejectUnsafeSilhouetteCurveRanges()
    {
        Assert.True(DrawingAnnotationRules.ValidOutlineRange(true,false,false,0,.002));
        Assert.False(DrawingAnnotationRules.ValidOutlineRange(false,false,false,0,.002));
        Assert.False(DrawingAnnotationRules.ValidOutlineRange(true,true,false,0,.002));
        Assert.False(DrawingAnnotationRules.ValidOutlineRange(true,false,true,0,.002));
        Assert.False(DrawingAnnotationRules.ValidOutlineRange(true,false,false,0,double.PositiveInfinity));
        Assert.False(DrawingAnnotationRules.ValidOutlineRange(true,false,false,double.NaN,1));
    }

    [Fact]
    public void HoleDefinitionsAreNotReusedAfterClosingOrFailedRead()
    {
        Assert.False(DrawingAnnotationRules.ReadActiveWizard(true,null));
        Assert.False(DrawingAnnotationRules.ReadActiveWizard(true,new[]{true}));
        Assert.False(DrawingAnnotationRules.ReadActiveWizard(false,new[]{false}));
        Assert.True(DrawingAnnotationRules.ReadActiveWizard(true,new[]{false}));
        var cache=new DrawingAnnotationRules.DefinitionReads<object,object>();
        var a=new object();
        var b=new object();
        var value=new object();
        Assert.Null(cache.Get(a,_=>null));
        Assert.Same(value,cache.Get(a,_=>value));
        Assert.Same(value,cache.Get(a,_=>throw new InvalidOperationException()));
        Assert.NotSame(value,cache.Get(b,_=>new object()));
        Assert.Equal(3,cache.Reads);
        Assert.Equal(1,cache.Reused);
        cache.Clear();
        Assert.NotSame(value,cache.Get(a,_=>new object()));
    }

    [Fact]
    public void ProjectedDatumsAndSplitEdgesRequirePhysicalSupport()
    {
        Assert.True(DrawingAnnotationRules.ProjectedBoundary(false,false,.05,.02,.05,1));
        Assert.False(DrawingAnnotationRules.ProjectedBoundary(false,true,.05,.02,.05,1));
        Assert.False(DrawingAnnotationRules.ProjectedBoundary(true,false,.02,.02,.05,1));
        Assert.False(DrawingAnnotationRules.ProjectedBoundary(false,false,.03,.02,.05,1));
        var edges=new[]{(1d,0d,2d,0d),(0d,0d,1d,0d),(0d,1d,2d,1d),(0d,0d,0d,1d),(2d,1d,2d,0d)};
        bool IsPlate((double,double,double,double)[] values)=>
            DrawingAnnotationRules.RectanglePerimeter(values,0,0,2,1,.00001);
        Assert.True(IsPlate(edges));
        Assert.False(IsPlate(edges.Append((1d,0d,1d,1d)).ToArray()));
        edges[0]=(1.001,0d,2d,0d);
        Assert.False(IsPlate(edges));
        Assert.True(DrawingAnnotationRules.RetryHoleEdge(false,true,true));
        Assert.False(DrawingAnnotationRules.RetryHoleEdge(true,true,true));
        Assert.False(DrawingAnnotationRules.RetryHoleEdge(false,false,true));
        Assert.False(DrawingAnnotationRules.RetryHoleEdge(false,true,false));
        Assert.True(DrawingAnnotationRules.RouteCost(true,false)>DrawingAnnotationRules.RouteCost(false,true));
    }

    [Fact]
    public void LiuShengFullRunRequiresRealEvidence()
    {
        for(int i=0;i<64;i++)
        {
            bool Bit(int n)=>(i&(1<<n))!=0;
            Assert.Equal(i==55,DrawingAnnotationRules.ReuseThroughLocation(Bit(0),Bit(1),Bit(2),Bit(3),Bit(4),Bit(5)));
            Assert.Equal(i==31,DrawingAnnotationRules.PlainPlateProjection(Bit(0),Bit(1),Bit(2),Bit(3),Bit(4),Bit(5)));
        }
        Assert.True(DrawingAnnotationRules.ConfirmSlotDatum(true,true,.012,.02,.026,.5));
        Assert.False(DrawingAnnotationRules.ConfirmSlotDatum(true,false,.012,.02,.026,.5));
        Assert.False(DrawingAnnotationRules.ConfirmSlotDatum(true,true,.012,.022,.026,.5));
        Assert.False(DrawingAnnotationRules.ConfirmSlotDatum(false,true,.012,.02,.026,.5));
        Assert.True(DrawingAnnotationRules.NeedsSlotLocation(true,false,false,true));
        Assert.False(DrawingAnnotationRules.NeedsSlotLocation(true,true,false,true));
        Assert.True(DrawingAnnotationRules.NeedsSlotLocation(false,true,false,true));
        Assert.True(DrawingAnnotationRules.RequireBoreSection(false,true,false,false));
        Assert.True(DrawingAnnotationRules.RequireBoreSection(false,false,false,true));
        Assert.False(DrawingAnnotationRules.RequireBoreSection(false,true,false,true));
        Assert.Equal(5,DrawingAnnotationRules.ModelDimensionMask(1,4,true));
        Assert.Equal(1,DrawingAnnotationRules.ModelDimensionMask(1,4,false));
        Assert.True(DrawingAnnotationRules.RouteAgain(false,true,true));
        Assert.False(DrawingAnnotationRules.RouteAgain(false,false,true));
    }

    [Fact]
    public void LiuShengRulesKeepSharedDatumAndSectionConstraints()
    {
        Assert.Equal(new[]{"L01","L02","L03","L04","L05","L06"},
            DrawingAnnotationRules.LiuShengDrawingStandards.Select(x=>x.Id));
        Assert.False(DrawingAnnotationRules.SectionDisplayMatches(true));
        Assert.True(DrawingAnnotationRules.SectionDisplayMatches(false));
        for(int i=0;i<8;i++) Assert.Equal(i==7,DrawingAnnotationRules.RetryProjection((i&1)!=0,(i&2)!=0,(i&4)!=0));
        Assert.Equal(new[]{0,1,2,3}, new[]{
            DrawingAnnotationRules.DatumViewOrder(true,false,false),
            DrawingAnnotationRules.DatumViewOrder(false,true,false),
            DrawingAnnotationRules.DatumViewOrder(false,false,true),
            DrawingAnnotationRules.DatumViewOrder(false,false,false)});
        Assert.False(DrawingAnnotationRules.StartsViewChain(8,8));
        Assert.True(DrawingAnnotationRules.StartsViewChain(9,2));
        Assert.False(DrawingAnnotationRules.DatumCorner(.0006,0,0,0,.2));
        Assert.False(DrawingAnnotationRules.DatumCorner(0,.0006,0,0,.2));
        Assert.True(DrawingAnnotationRules.DatumCorner(0,0,0,0,.2));
    }
    [Fact]
    public void SeparateRecessFamiliesCanUseOneCalloutEachOnlyWithKnownDepthAndEnd()
    {
        Assert.True(DrawingAnnotationRules.SimpleRecessGroup(false,true,.011,.0066,.0068,6));
        Assert.False(DrawingAnnotationRules.SimpleRecessGroup(true,true,.011,.0066,.0068,6));
        Assert.False(DrawingAnnotationRules.SimpleRecessGroup(false,false,.011,.0066,.0068,6));
        Assert.False(DrawingAnnotationRules.SimpleRecessGroup(false,true,.011,.0066,0,6));
    }
    [Fact]
    public void ImportedHoleAxisMustSpanTheVisibleOpeningAtTheProjectedCenter()
    {
        Assert.True(DrawingAnnotationRules.TwoHoleAxes(true,false,false,true));
        Assert.True(DrawingAnnotationRules.TwoHoleAxes(false,true,true,false));
        Assert.False(DrawingAnnotationRules.TwoHoleAxes(false,true,false,true));
        Assert.False(DrawingAnnotationRules.TwoHoleAxes(true,true,false,true));
        Assert.False(DrawingAnnotationRules.TwoHoleAxes(true,false,false,false));
        var a=new[]{.227295,.218735};
        var b=new[]{.253295,.218735};
        bool Match(bool x,double cx,double cy,double diameter)=>DrawingAnnotationRules.HoleSketchAxis(a,b,x,cx,cy,diameter,2);
        Assert.True(Match(false,.240295,.218735,.008));
        Assert.False(Match(true,.240295,.218735,.008));
        Assert.False(Match(false,.240295,.218735,.014));
        Assert.False(Match(false,.241295,.218735,.008));
        Assert.False(Match(false,.240295,.218715,.008));
        Assert.True(DrawingAnnotationRules.HoleSketchAxis(new[]{.1,.01},new[]{.1,.03},true,.1,.02,.02,1));
    }
    [Fact]
    public void DenseProjectionCanReclaimUnusedWidthButCannotClipTheSideView()
    {
        var end=DrawingAnnotationRules.ProjectionColumnRight(.04,.296,.176,.075,.21);
        Assert.True(end-.04>=.176);
        Assert.True(DrawingAnnotationRules.DenseProjection(50,.5,1,end-.075,.21));
        Assert.Equal(.296,DrawingAnnotationRules.ProjectionColumnRight(.04,.296,.250,.075,.21));
        Assert.Equal(.26,DrawingAnnotationRules.ProjectionColumnRight(.04,.26,.176,.075,.21));
    }
    [Fact]
    public void PartialNativeRowsKeepOnlyTheUnwrittenStationsForRetry()
    {
        var targets=new[]{.03875,.08525,.28075};
        Assert.Equal(new[]{2},DrawingAnnotationRules.MissingRow(targets,new[]{0,1},1));
        Assert.Equal(new[]{0},DrawingAnnotationRules.MissingRow(targets,new[]{1,2},1));
        Assert.Empty(DrawingAnnotationRules.MissingRow(targets,new[]{2,1,0},1));
    }
    [Fact]
    public void SavedHoleHeightRequiresBothWitnessesAndAnActualHole()
    {
        var lines=new[]{new[]{.11,.12,0,.14,.12,0},new[]{.11,.148,0,.1335,.148,0}};
        bool Check(double origin=.12,double at=.148,double cross=.14,int refs=2)=>
            DrawingAnnotationRules.HoleWitness(lines,false,origin,at,cross,1,.004,.0025,refs);
        Assert.True(Check());
        Assert.False(Check(origin:.155));
        Assert.False(Check(at:.147));
        Assert.False(Check(cross:.16));
        Assert.False(Check(refs:1));
        Assert.False(DrawingAnnotationRules.HoleWitness(lines,true,.12,.148,.14,1,.004,.0025,2));
    }
    [Fact]
    public void DenseTableRailsFavorClearStationsWithoutDroppingAnAxis()
    {
        Assert.Equal(6,DrawingAnnotationRules.MainRailTarget(8));
        Assert.Equal(2,DrawingAnnotationRules.MainRailTarget(2));
        var x=Enumerable.Range(1,8).Select(i=>i*.01).ToArray();
        Assert.Equal(6,DrawingAnnotationRules.MainStations(x,i=>i<6?0:3).Length);
        Assert.Equal(8,DrawingAnnotationRules.MainStations(x,i=>i<6?0:3,fillRail:true).Length);
        Assert.Equal(8,DrawingAnnotationRules.MainStations(x,i=>0).Length);
        Assert.False(DrawingAnnotationRules.NeedsTextMove(true,0,false));
        Assert.True(DrawingAnnotationRules.NeedsTextMove(true,0,true));
        Assert.True(DrawingAnnotationRules.NeedsTextMove(false,0,false));
        Assert.True(DrawingAnnotationRules.NeedsTextMove(true,1,false));
    }
    [Fact]
    public void RouteWithFewerCrossingsKeepsBothRails()
    {
        var sides=DrawingAnnotationRules.RouteSides(new[]{1,1,1,-1,-1},new[]{0d,0,0,0,0},new[]{1d,4,2,1,1});
        Assert.Equal(new[]{1,-1,1,-1,-1},sides);
        var rim=new[]{.1,.2,.3,0,0,1,.005};
        Assert.True(DrawingAnnotationRules.SameOpening(rim,new[]{.1,.2,.3,0,0,-1,.005}));
        Assert.False(DrawingAnnotationRules.SameOpening(rim,new[]{.1,.2,.31,0,0,-1,.005}));
        Assert.False(DrawingAnnotationRules.SameOpening(rim,new[]{.1,.2,.3,0,0,-1,.003}));
        Assert.False(DrawingAnnotationRules.SameOpening(rim,null));
        Assert.True(DrawingAnnotationRules.UniqueExit(new[]{rim},rim));
        Assert.False(DrawingAnnotationRules.UniqueExit(new[]{rim,rim},rim));
        var lines=new[]{new[]{.11,.12,0,.17,.12,0}};
        Assert.True(DrawingAnnotationRules.RailWitness(lines,false,.12,.5));
        Assert.False(DrawingAnnotationRules.RailWitness(lines,true,.11,.5));
        Assert.False(DrawingAnnotationRules.RailWitness(lines,false,.121,.5));
    }

    [Fact]
    public void BothAxesKeepReadableStationsAndSearchInwardsFromEachEdge()
    {
        foreach(int side in new[]{-1,1})
        {
            var rails=DrawingAnnotationRules.ChainRails(.1,side,.007).ToArray();
            Assert.Equal(4,rails.Length);
            Assert.All(rails,r=>Assert.True(side*(r-.1)>0));
            Assert.True(Math.Abs(rails.Last()-.1)<Math.Abs(rails.First()-.1));
        }
        Assert.Empty(DrawingAnnotationRules.RetryRows(2));
        foreach(int size in new[]{3,4,7,8})
        {
            var rows=DrawingAnnotationRules.RetryRows(size).ToArray();
            Assert.Equal(Enumerable.Range(0,size),rows.SelectMany(row=>row).Distinct());
            Assert.All(rows,row=>Assert.InRange(row.Length,2,size-1));
        }
        var offsets=new[]{.006,.014,.022,.030,.038};
        Assert.Equal(new[]{0,1,2,3},DrawingAnnotationRules.MainStations(offsets,i=>i==4?double.PositiveInfinity:i%2));
        Assert.True(DrawingAnnotationRules.StationMatches(.114,.1,.028,.5));
        Assert.False(DrawingAnnotationRules.StationMatches(.114,.095,.028,.5));
        Assert.False(DrawingAnnotationRules.StationMatches(.114,.1,.028,0));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(5)]
    public void AxialLengthAndShiftedDiameterCannotCoverAnInternalStep(double scale)
    {
        const double axis=.120, tolerance=.0001;
        var r=.005*scale;
        bool Covers(double a,double b) => DrawingAnnotationRules.AcrossBore(a,b,axis,.010,scale,tolerance);
        Assert.True(Covers(axis-r,axis+r));
        Assert.True(Covers(axis+r,axis-r));
        Assert.False(Covers(axis-r-.010*scale,axis+r-.010*scale));
        Assert.False(Covers(axis-.004*scale,axis+.004*scale));
        Assert.False(Covers(axis,axis+.010*scale));
        Assert.False(Covers(axis-r,axis+r-.0005));
        Assert.False(DrawingAnnotationRules.OutsideProfile(axis-.007*scale,axis+.007*scale,axis-r,axis+r,tolerance));
        Assert.True(DrawingAnnotationRules.OutsideProfile(axis-.007*scale,axis+.007*scale,
            axis-r-.010*scale,axis+r-.010*scale,tolerance));
    }

    [Fact]
    public void ShoulderDepthNeedsBothWitnessesAtTheWall()
    {
        const double wall=.113, floor=.0825, opening=.080;
        bool Linked(double a,double b) => DrawingAnnotationRules.SectionContacts(
            new[]{new[]{a,opening,0d,.09,opening,0d},new[]{b,floor,0d,.09,floor,0d}},
            false,opening,floor,wall,.002,.0001);
        Assert.True(Linked(.112,.112));
        Assert.False(Linked(.112,.101));
        Assert.False(Linked(.101,.101));
        Assert.False(DrawingAnnotationRules.SectionContacts(Array.Empty<double[]>(),false,
            opening,floor,wall,.002,.0001));
        Assert.Equal("⌀8 通孔\n反面⌴ ⌀10 ↧2.5",DrawingAnnotationRules.CounterboreCallout(1,.008,.010,.0025,"通",true,false));
    }

    [Fact]
    public void SectionsKeepVisibleGeometryBeyondTheCut()
    {
        Assert.True(DrawingAnnotationRules.SectionDisplayMatches(false));
        Assert.False(DrawingAnnotationRules.SectionDisplayMatches(true));
        Assert.Contains("横截剖面",DrawingAnnotationRules.SectionSurfaceFinding);
    }

    [Theory]
    [InlineData(37,31,6)]
    [InlineData(29.5,22.5,7)]
    [InlineData(35,28,7)]
    public void SharedBottomRejectsOnlyOppositeHoleOffsets(double height,double location,double opposite)
    {
        foreach(var scale in new[]{.5,1,2,5})
        {
            const double bottom=.120;
            var top=bottom+height*scale/1000;
            var center=bottom+location*scale/1000;
            bool Reverse(double a,double b,double measured,double datum=bottom) =>
                DrawingAnnotationRules.OppositeHoleDatum(bottom,top,datum,center,a,b,scale,measured/1000,.0001);
            Assert.True(Reverse(center,top,opposite));
            Assert.True(Reverse(top,center,opposite));
            Assert.False(Reverse(bottom,center,location));
            Assert.False(Reverse(bottom,top,height));
            Assert.False(Reverse(center,top,opposite+.5));
            Assert.False(Reverse(center,top,opposite,center));
            Assert.False(Reverse(center-.001,top,opposite));
            Assert.True(Reverse(bottom,center,location,top));
            Assert.True(DrawingAnnotationRules.LinkedHoleHeight(bottom,center,scale,location/1000));
        }
    }

    [Theory]
    [InlineData(.055,.045,.056,false)]
    [InlineData(.055,.031,.056,true)]
    [InlineData(.055,.056,.030,true)]
    [InlineData(-.010,-.011,0,false)]
    [InlineData(-.010,-.011,.014,true)]
    [InlineData(.055,.030,.030,false)]
    public void OverallWitnessMustReachTheActualBoss(double marker,double a,double b,bool expected)
    {
        Assert.Equal(expected,DrawingAnnotationRules.SolidWitness(marker,a,b,.015,.030,.002));
    }

    [Fact]
    public void RecessUsesRealDiameterWithoutUnitText()
    {
        var text=DrawingAnnotationRules.CounterboreCallout(2,.0055,.010,.0057," 通",false,false);
        Assert.Equal("2-⌀5.5 通孔\n⌴ ⌀10 ↧5.7",text);
        Assert.Equal(("2-<MOD-DIAM>5.5 通孔\n<HOLE-SPOT> <MOD-DIAM>"," <HOLE-DEPTH>5.7"),
            DrawingAnnotationRules.RecessParts(text,.010,false));
        Assert.Equal(("",""),DrawingAnnotationRules.RecessParts(text,.0055,false));
        var reverse=DrawingAnnotationRules.CounterboreCallout(2,.0055,.010,.0057,"深 16MM",true,false);
        Assert.Equal(("2-<MOD-DIAM>"," <HOLE-DEPTH>16\n反面<HOLE-SPOT> <MOD-DIAM>10 <HOLE-DEPTH>5.7"),
            DrawingAnnotationRules.RecessParts(reverse,.0055,true));
        Assert.Equal(("",""),DrawingAnnotationRules.RecessParts(text+" mm",.010,false));
    }

    [Fact]
    public void RecessArrowsMustSpanOppositePointsOfTheMeasuredRim()
    {
        var a=new[]{.003,.004};
        var b=new[]{-.003,-.004};
        Assert.True(DrawingAnnotationRules.RecessArrows(a,b,0,0,.010,1));
        Assert.True(DrawingAnnotationRules.RecessArrows(a,b,0,0,.005,2));
        Assert.False(DrawingAnnotationRules.RecessArrows(a,b,.001,0,.010,1));
        Assert.False(DrawingAnnotationRules.RecessArrows(a,b,0,0,.0055,1));
        Assert.False(DrawingAnnotationRules.RecessArrows(a,null,0,0,.010,1));
    }

    [Theory]
    [InlineData(false,false,"缺 X、Y")]
    [InlineData(true,false,"缺 Y")]
    [InlineData(false,true,"缺 X")]
    [InlineData(true,true,"")]
    public void HoleReportKeepsBothDirections(bool x,bool y,string reason)
    {
        foreach(var type in new[]{"孔","螺纹孔","沉孔","腰形孔"})
            Assert.Equal(reason=="" ? "" : type+" 4 "+reason+" 定位",DrawingAnnotationRules.MissingHole(type,4,x,y));
    }

    [Fact]
    public void MainPlanRequiresEveryStationEvenWithFullTable()
    {
        double[] xs={.11325,.225,.290,.361,.42675};
        Assert.Equal(new[]{1,2,3},DrawingAnnotationRules.PendingLocations(xs,new[]{.11325,.42675},1));
        Assert.Equal(new[]{1},DrawingAnnotationRules.PendingLocations(new[]{.175642,.2625,.356},new[]{.175642,.356},1));
        // 打印文字已舍入，不能当作模型测量值参与定位核验。
        Assert.Equal(new[]{0},DrawingAnnotationRules.PendingLocations(new[]{.175642},new[]{.17564},1));
        Assert.Equal(new[]{1},DrawingAnnotationRules.PendingLocations(new[]{.01,-.01},new[]{.01},.2));
        Assert.Empty(DrawingAnnotationRules.PendingLocations(xs,xs,1));
    }

    [Fact]
    public void LocationDetailIncludesOriginalDatumAndFullRim()
    {
        var area=DrawingAnnotationRules.LocationDetail(.2,.018,.005);
        Assert.True(area.Den>0 && area.Num/area.Den>.2);
        Assert.True(area.Radius>.009+.0025);
        Assert.Equal(0,DrawingAnnotationRules.LocationDetail(.2,.018,0).Den);
        Assert.Equal(0,DrawingAnnotationRules.LocationDetail(.2,double.NaN,.005).Den);
    }

    [Fact]
    public void RingAndRowExemptOnlyWhenFullyConstrained()
    {
        for(int i=0;i<16;i++)
        {
            bool Flag(int bit)=>(i & bit)!=0;
            Assert.Equal(i==15,DrawingAnnotationRules.RingLocation(Flag(1),Flag(2),Flag(4),Flag(8)));
            Assert.Equal((i&7)==7,DrawingAnnotationRules.RowLocation(Flag(1),Flag(2),Flag(4)));
        }
        Assert.True(DrawingAnnotationRules.ConfirmedPhase("分度 90°，首孔自右向逆时针 45°",4,45,.040));
        Assert.False(DrawingAnnotationRules.ConfirmedPhase("分度 90°，首孔自右向逆时针 45°",4,30,.040));
        Assert.False(DrawingAnnotationRules.ConfirmedPhase("分度 90°，首孔待核对",4,45,.040));
    }

    [Fact]
    public void KeepTemplateViewsDependenciesAndUniqueDimensions()
    {
        for(int i=0;i<64;i++)
        {
            bool Flag(int bit)=>(i & bit)!=0;
            Assert.Equal(i==15,DrawingAnnotationRules.RedundantProjection(Flag(1),Flag(2),Flag(4),Flag(8),Flag(16),Flag(32)));
            Assert.Equal((i&15)==14,DrawingAnnotationRules.PreferRecessNote(Flag(1),Flag(2),Flag(4),Flag(8)));
        }
    }

    [Fact]
    public void SingleAndDoubleRecessPreserveBothDepths()
    {
        Assert.Equal("⌀8 通孔\n⌴ ⌀14 ↧8",DrawingAnnotationRules.CounterboreCallout(1,.008,.014,.008,"通",false,false));
        var text=DrawingAnnotationRules.DoubleRecess(.0024,.005,.0052,.0043,.0023);
        Assert.Equal("⌀2.4 通孔\n⌴ ⌀5 ↧5.2\n反面⌴ ⌀4.3 ↧2.3",text);
        Assert.Equal(DrawingAnnotationRules.NoteText(text),DrawingAnnotationRules.NoteText(
            "<MOD-DIAM>2.4 通孔\n<HOLE-SPOT> <MOD-DIAM>5 <HOLE-DEPTH>5.2\n反面<HOLE-SPOT> <MOD-DIAM>4.3 <HOLE-DEPTH>2.3"));
        Assert.Empty(DrawingAnnotationRules.DoubleRecess(.0024,.005,.0052,.0043,0));
        Assert.Empty(DrawingAnnotationRules.DoubleRecess(.0024,.005,.0052,.0024,.0023));
    }

    [Theory]
    [InlineData(.010,0,.091,.010,0,.0325,true)]
    [InlineData(.010,.091,0,.010,.0325,0,true)]
    [InlineData(.010,0,.091,.0101,.012,.0445,true)]
    [InlineData(.010,0,.091,.016,0,.0325,false)]
    [InlineData(.010,0,.0325,.010,.0325,.091,false)]
    [InlineData(.010,0,.0325,.010,.040,.091,false)]
    [InlineData(.010,0,.0325,.010,.030,.091,true)]
    public void OnlySharedEndpointsCanUseSameDimensionLine(double rail,double start,double end,
        double otherRail,double first,double last,bool conflict) =>
        Assert.Equal(conflict,DrawingAnnotationRules.LinearRailOverlap(rail,start,end,otherRail,first,last));

    [Fact]
    public void OuterDimensionMovesAwayFromTheView()
    {
        Assert.Equal(-.006,DrawingAnnotationRules.RailShift(false,true,.006));
        Assert.Equal(.006,DrawingAnnotationRules.RailShift(false,false,.006));
        Assert.Equal(.006,DrawingAnnotationRules.RailShift(true,true,.006));
        Assert.Equal(-.006,DrawingAnnotationRules.RailShift(true,false,.006));
    }

    [Theory]
    [InlineData(0,80,1,79,true,true,true)]
    [InlineData(0,80,0,80,true,true,false)]
    [InlineData(0,80,1,79,false,false,false)]
    [InlineData(0,80,1,79,true,false,false)]
    [InlineData(0,80,0,79,false,true,true)]
    [InlineData(0,80,2,80,true,false,true)]
    [InlineData(0,80,15,65,false,false,false)]
    [InlineData(0,80,-1,79,true,true,false)]
    [InlineData(20,36,20.2,35.8,true,true,true)]
    public void ChamferNetWidthNeedsProofAtEachInset(double low,double high,double start,double end,
        bool first,bool last,bool expected) =>
        Assert.Equal(expected,DrawingAnnotationRules.ChamferNetSpan(low,high,start,end,.001,first,last));

    [Fact]
    public void NetWidthNeverReplacesOverallOrProtectedDimensions()
    {
        Assert.True(DrawingAnnotationRules.SuppressChamferSpan(true,true,true,false));
        Assert.False(DrawingAnnotationRules.SuppressChamferSpan(true,false,true,false));
        Assert.False(DrawingAnnotationRules.SuppressChamferSpan(true,true,false,false));
        Assert.False(DrawingAnnotationRules.SuppressChamferSpan(true,true,true,true));
        Assert.False(DrawingAnnotationRules.SuppressChamferSpan(false,true,true,false));
    }

    [Theory]
    [InlineData(.0505, .0455, .030, 0, 0, true)]
    [InlineData(.0101, .0091, .006, 0, 0, true)]
    [InlineData(.0101, .0091, .006, .002, 0, false)]
    [InlineData(.0101, .0091, .006, 0, -.002, false)]
    [InlineData(.0101, .0091, .001, 0, 0, false)]
    [InlineData(.0101, .0091, .015, 0, 0, false)]
    [InlineData(0, .0091, .006, 0, 0, false)]
    public void CenteredBossNeedsModelAxisAtTheCenterOfTheEndProjection(
        double width, double height, double diameter, double dx, double dy, bool expected) =>
        Assert.Equal(expected, DrawingAnnotationRules.CenteredBossProfile(width,height,diameter,dx,dy));

    [Theory]
    [InlineData(true, false, null, true)]
    [InlineData(false, true, "", true)]
    [InlineData(false, false, "2-<MOD-DIAM>", false)]
    [InlineData(false, false, "4-M6", true)]
    [InlineData(false, false, "M8", true)]
    [InlineData(false, false, "C", false)]
    [InlineData(false, false, "MM", false)]
    public void DiameterAndThreadTextIsHorizontal(bool diameter, bool callout, string? prefix, bool expected) =>
        Assert.Equal(expected, DrawingAnnotationRules.HorizontalDiameter(diameter, callout, prefix));

    [Fact]
    public void LinearDiameterRetainsLinearOrientationAndVirtualCutDepthIsNotAContour()
    {
        Assert.True(DrawingAnnotationRules.DiameterPrefix("<MOD-DIAM>"));
        Assert.False(DrawingAnnotationRules.HorizontalDiameter(true,false,"⌀",true));
        Assert.False(DrawingAnnotationRules.HorizontalDiameter(false,false,"⌀"));
        Assert.True(DrawingAnnotationRules.HorizontalDiameter(true,false,"⌀"));
        Assert.True(DrawingAnnotationRules.UnsupportedCut(true,false,false,true));
        Assert.False(DrawingAnnotationRules.UnsupportedCut(true,false,true,true));
        Assert.False(DrawingAnnotationRules.UnsupportedCut(false,false,true,false));
        Assert.False(DrawingAnnotationRules.UnsupportedCut(true,true,true,false));
    }

    [Fact]
    public void SameCutOnCoplanarLedgesUsesOnePairOfCountedDiameters()
    {
        double[] a={.009,.016,0,0,1,0,.0075};
        double[] b={.055,.016,0,0,-1,0,.0075};
        Assert.True(DrawingAnnotationRules.SameSectionPlane(a,b,.046,0,1));
        Assert.False(DrawingAnnotationRules.SameSectionPlane(a,b,.046,.002,1));
        b[1]+=.002;
        Assert.False(DrawingAnnotationRules.SameSectionPlane(a,b,.046,0,1));
        Assert.Equal("2-<MOD-DIAM>",DrawingAnnotationRules.SectionDiameterPrefix(2));
        Assert.Equal("<MOD-DIAM>",DrawingAnnotationRules.SectionDiameterPrefix(1));
    }

    [Fact]
    public void BottomToShoulderIsEvidenceButOverallAndTopOnlyAreNot()
    {
        Assert.True(DrawingAnnotationRules.MainBottomDatum(0,.035,0,.016,.0001));
        Assert.False(DrawingAnnotationRules.MainBottomDatum(0,.035,0,.035,.0001));
        Assert.False(DrawingAnnotationRules.MainBottomDatum(0,.035,.028,.035,.0001));
        Assert.True(DrawingAnnotationRules.LinkedHoleHeight(.1,.128,1,.028));
        Assert.True(DrawingAnnotationRules.LinkedHoleHeight(.1,.086,.5,.028));
        Assert.False(DrawingAnnotationRules.LinkedHoleHeight(.1,.128,1,.007));
        Assert.False(DrawingAnnotationRules.LinkedHoleHeight(.1,.128,0,.028));
    }

    [Fact]
    public void BentChamferChecksTheLastLegAndAllowsForLeftAlignedTextWidth()
    {
        var normal=DrawingAnnotationRules.ChamferNormal(.268,1,-1,1);
        var path=new[]{.080,.230,0,.086,.230,0,.102,.234,0};
        Assert.True(DrawingAnnotationRules.ExternalChamferPath(normal.X,normal.Y,path));
        path[3]=.106;
        Assert.False(DrawingAnnotationRules.ExternalChamferPath(normal.X,normal.Y,path));
        Assert.False(DrawingAnnotationRules.ExternalChamferPath(normal.X,normal.Y,null));
        Assert.Equal(.060,DrawingAnnotationRules.ChamferTextLeft(.080,normal.X,.020),8);
        Assert.Equal(.080,DrawingAnnotationRules.ChamferTextLeft(.080,-normal.X,.020),8);
    }

    [Fact]
    public void RearViewMustProveEachExitOfTheSameRing()
    {
        double[] a={0,.02,0,0,0,1,.0033}, b={.02,0,0,0,0,1,.0033}, c={-.02,0,0,0,0,1,.0033};
        var exits=new[]{a,b,c};
        Assert.True(DrawingAnnotationRules.SameRingExits(exits,new[]{b,c,a}));
        Assert.False(DrawingAnnotationRules.SameRingExits(exits,new[]{b,a,a}));
        Assert.False(DrawingAnnotationRules.SameRingExits(exits,new[]{a,b,new[]{-.02,0,.01,0,0,1,.0033}}));
    }

    [Theory]
    [InlineData(81.391,91.962,97.891,114.391,128.751,false)]
    [InlineData(114.391,97.891,97.891,114.391,128.751,true)]
    [InlineData(95.891,87.961,114.391,97.891,128.751,true)]
    [InlineData(95.891,87.961,114.391,97.891,138.751,false)]
    public void WitnessMustReachActualProjectedWall(double a,double b,double low,double high,double station,bool valid)
    {
        Assert.Equal(valid,DrawingAnnotationRules.WitnessReachesEdge(.128751,station/1000,
            a/1000,b/1000,low/1000,high/1000,.002));
    }

    [Theory]
    [InlineData("D1@切除@零件", " 13 ", true)]
    [InlineData("D1@草图", "10.50", true)]
    [InlineData("功能_高度@草图", "13", false)]
    [InlineData("参考@草图", "13", false)]
    [InlineData("D1@切除", "13 +0.1", false)]
    [InlineData("D1@切除", "<MOD-DIAM>13", false)]
    [InlineData("D1@切除", "", false)]
    public void ReadOnlyLinearCheckUsesPlainVisibleMeasurements(string name,string text,bool expected) =>
        Assert.Equal(expected,DrawingAnnotationRules.PlainLinearForAudit(name,text));

    [Fact]
    public void AnnotationDisplayRestoresOnlyTheRefreshItSuspended()
    {
        Assert.True(DrawingAnnotationRules.SectionAnchorReached(new[]{.110,.081,0},.110,.081));
        Assert.False(DrawingAnnotationRules.SectionAnchorReached(new[]{.110,.081,0},.110,.088));
        Assert.False(DrawingAnnotationRules.SectionAnchorReached(null,.110,.081));
        var y=DrawingAnnotationRules.SectionTitleY(.165,.005,0);
        Assert.True(DrawingAnnotationRules.SectionTitleMatches(.11,y-.0025,.11,.165));
        Assert.False(DrawingAnnotationRules.SectionTitleMatches(.11,.082,.11,.165));
        Assert.False(DrawingAnnotationRules.SectionTitleMatches(.14,y-.0025,.11,.165));
        Assert.True(DrawingAnnotationRules.SectionTitleY(.165,.005,.007)>y);
        Assert.True(DrawingAnnotationRules.DeferAnnotationDisplay(true,true));
        Assert.False(DrawingAnnotationRules.DeferAnnotationDisplay(true,false));
        Assert.False(DrawingAnnotationRules.DeferAnnotationDisplay(false,true));
    }

    [Fact]
    public void LocalExitRequiresClearanceAcrossTheWholeBore()
    {
        var rim = new[] { .007,.006,.01,0,0,1,.004 };
        var far = new[] { .007,.006,-.01,0,0,-1,.004 };
        Assert.True(DrawingAnnotationRules.SameBoreStation(rim,far,2));
        Assert.True(DrawingAnnotationRules.SameThroughOpenings(new[]{far},new[]{far}));
        Assert.False(DrawingAnnotationRules.SameThroughOpenings(new[]{far},new[]{rim}));
        Assert.False(DrawingAnnotationRules.SameThroughOpenings(new[]{far,far},new[]{far,far}));
        far[6]=.003;
        Assert.False(DrawingAnnotationRules.SameBoreStation(rim,far,2));
        far[6]=.004;
        far[1]=.005;
        Assert.False(DrawingAnnotationRules.SameBoreStation(rim,far,2));
        Assert.True(DrawingAnnotationRules.ClearStation(.005*.005,.004,.002));
        Assert.False(DrawingAnnotationRules.ClearStation(.0041*.0041,.004,.002));
        Assert.False(DrawingAnnotationRules.ClearStation(double.NaN,.004,.002));
        var line=new[]{0d,0,0,0,.002,.003,0,.003,.003,0};
        Assert.True(DrawingAnnotationRules.RadiusCenterMatch(line,new[]{.002,.003},.001,.00001));
        Assert.False(DrawingAnnotationRules.RadiusCenterMatch(line,new[]{.002,.004},.001,.00001));
    }

    [Fact]
    public void AuxiliaryLocationMustConnectTheActualCenterAndTheCommonDatum()
    {
        Assert.True(DrawingAnnotationRules.LocatedFromDatum(.003,.010,.003,.010,2,.00001));
        Assert.True(DrawingAnnotationRules.LocatedFromDatum(.003,.010,.010,.003,2,.00001));
        Assert.False(DrawingAnnotationRules.LocatedFromDatum(.003,.010,.003,.011,2,.00001));
        Assert.False(DrawingAnnotationRules.LocatedFromDatum(.003,.010,.003,.010,1,.00001));
    }

    [Fact]
    public void RadiusMustLandOnTheVisibleSweepAndFitNotesKeepTheirSuffix()
    {
        Assert.True(DrawingAnnotationRules.TipOnArc(.001,.001,1,Math.PI/2,.00001));
        Assert.False(DrawingAnnotationRules.TipOnArc(.001,.001,-1,Math.PI/2,.00001));
        Assert.False(DrawingAnnotationRules.TipOnArc(.001,.002,1,Math.PI/2,.00001));
        Assert.True(DrawingAnnotationRules.MayAppendEnd("⌀20 H7","","通"));
        Assert.True(DrawingAnnotationRules.InlineThrough("贯穿"));
        Assert.True(DrawingAnnotationRules.InlineThrough("单侧贯穿"));
        Assert.False(DrawingAnnotationRules.InlineThrough("深 8"));
        Assert.True(DrawingAnnotationRules.SeparateThrough("贯穿"));
        Assert.False(DrawingAnnotationRules.SeparateThrough("⌀8 +0.03 +0.01 贯穿"));
        Assert.False(DrawingAnnotationRules.MayAppendEnd("⌀20 H7","配磨","通"));
        Assert.False(DrawingAnnotationRules.MayAppendEnd("⌀20 H7 通","","通"));
        Assert.False(DrawingAnnotationRules.MayAppendEnd("⌀20 H7","",""));
    }

    [Fact]
    public void DenseFrontUsesFreeRoomAndEqualStationsOnly()
    {
        Assert.True(DrawingAnnotationRules.DenseProjection(50,.1,.2,.185,.210));
        Assert.False(DrawingAnnotationRules.DenseProjection(50,.1,.2,.211,.210));
        Assert.False(DrawingAnnotationRules.DenseProjection(10,.1,.2,.185,.210));
        Assert.False(DrawingAnnotationRules.DenseProjection(50,.2,.2,.185,.210));
        Assert.Equal(new[]{-1,1,1},DrawingAnnotationRules.SplitReadings(new[]{(.01,.01),(.011,.01),(.03,.04)},.02));
        Assert.Equal(new[]{0,3,4,5,6,7},DrawingAnnotationRules.SpreadLocations(new[]{.01,.011,.012,.02,.03,.04,.05,.06}));
        static bool Same(double a,double b)=>System.Math.Abs(a-b)<.00002;
        Assert.True(DrawingAnnotationRules.OrdinateRowMatches(new[]{-.05,0,.03},new[]{.03,.05},Same));
        Assert.False(DrawingAnnotationRules.OrdinateRowMatches(new[]{.05,0,.03},new[]{.03,.06},Same));
        Assert.False(DrawingAnnotationRules.OrdinateRowMatches(new[]{0d,0,.03},new[]{.03,.05},Same));
        Assert.False(DrawingAnnotationRules.RailClear(.008,new[]{.004375,.00875},.004375));
        Assert.True(DrawingAnnotationRules.RailClear(.008,new[]{.004375,.014},.004375));
        Assert.Equal("D1@草图2",DrawingAnnotationRules.OrdinateKey("D1@草图2@工程图1.Drawing"));
        Assert.Equal("D1@草图2",DrawingAnnotationRules.OrdinateKey("D1@草图2@.UPLM-test.Drawing"));
        Assert.Equal("RD1@工程图视图1",DrawingAnnotationRules.OrdinateKey("RD1@工程图视图1"));
        var dense=Enumerable.Range(0,22).Select(i=>.010+.0021*i).ToArray();
        Assert.Equal(new[]{0,3,6,9,12,15,18,21},DrawingAnnotationRules.AutomaticStations(dense,_=>0));
        Assert.Equal(new[]{1,4,7,10,13,16,19},DrawingAnnotationRules.AutomaticStations(dense,i=>i==0 ? double.PositiveInfinity : 0));
        Assert.Equal(new[]{1,4,7,10,13,16,19},DrawingAnnotationRules.AutomaticStations(dense,i=>i==0 ? double.PositiveInfinity : i%3==1 ? 0 : 1));
        Assert.Equal(new[]{0,3,6,9,12,15,18,21},DrawingAnnotationRules.AutomaticStations(dense,i=>i<3 ? 0 : 1));
        Assert.Empty(DrawingAnnotationRules.AutomaticStations(dense,i=>double.PositiveInfinity));
        Assert.Equal(22,DrawingAnnotationRules.AutomaticStations(Enumerable.Range(0,22).Select(i=>.010+.009*i).ToArray(),_=>0).Length);
        var pairs=new[]{(.004,.008),(.010,.014)};
        Assert.True(DrawingAnnotationRules.CompleteHolePairs(pairs,pairs.Reverse().ToArray()));
        Assert.Equal(new[]{.375,.25,.125,.5},DrawingAnnotationRules.PositiveTableAxes(
            new[]{.125,.25,-.125,.25,.125,.25,.125,0.0}));
        Assert.Null(DrawingAnnotationRules.PositiveTableAxes(new[]{.125,.25,.375,.25,.125,.25,.125,.5}));
        Assert.Null(DrawingAnnotationRules.PositiveTableAxes(new[]{.125,.25,.375,.20,.125,.25,.125,.5}));
        Assert.False(DrawingAnnotationRules.CompleteHolePairs(new[]{(.006,.020),(.51051315,.59625379)},
            new[]{(-.006,-.020),(-.510513,-.596254)}));
        Assert.True(DrawingAnnotationRules.CompleteHolePairs(new[]{(.006,.020),(.51051315,.59625379)},
            new[]{(.006,.020),(.510513,.596254)}));
        Assert.False(DrawingAnnotationRules.CompleteHolePairs(pairs,new[]{pairs[0],pairs[0]}));
        Assert.False(DrawingAnnotationRules.CompleteHolePairs(pairs,new[]{pairs[1]}));
        Assert.False(DrawingAnnotationRules.CompleteHolePairs(pairs,new[]{(.004,.014),(.010,.008)}));
        Assert.True(DrawingAnnotationRules.HasCrowdedHoleStations(dense.Select(v=>(v,.02)).ToArray()));
        Assert.Equal((1,4),Assert.Single(DrawingAnnotationRules.EqualRuns(new[]{.001,.010,.020,.030,.040,.067})));
        Assert.Empty(DrawingAnnotationRules.EqualRuns(new[]{.001,.010,.023,.040}));
    }

    [Fact]
    public void PlateFaceNeedsTwoLargeSpansAndActualPlanarEdges()
    {
        Assert.Equal(1,DrawingAnnotationRules.PlateAxis(new[]{.5,.02,.525}));
        Assert.Equal(-1,DrawingAnnotationRules.PlateAxis(new[]{.5,.02,.025}));
        Assert.Equal(-1,DrawingAnnotationRules.PlateAxis(new[]{.5,.0,.525}));
        Assert.True(DrawingAnnotationRules.BroadFace(.2,.5*.525,4));
        Assert.False(DrawingAnnotationRules.BroadFace(.2,.5*.525,0));
        Assert.False(DrawingAnnotationRules.BroadFace(.02,.5*.525,4));
    }

    [Fact]
    public void ReverseSectionNeedsSameMouthAndOppositeTrueProjection()
    {
        double[] mouth={0,0,.02,0,0,1,.0155};
        double[] matrix={1,0,0,0,1,0,0,0,1};
        double[] back={0,0,-1};
        Assert.True(DrawingAnnotationRules.SectionFromPilot(mouth,mouth,back,matrix));
        Assert.False(DrawingAnnotationRules.SectionFromPilot(mouth,mouth,new[]{0d,0,1},matrix));
        Assert.False(DrawingAnnotationRules.SectionFromPilot(mouth,mouth,new[]{0d,1,0},matrix));
        Assert.False(DrawingAnnotationRules.SectionFromPilot(mouth,new[]{0d,0,.015,0,0,1,.0155},back,matrix));
    }

    [Theory]
    [InlineData("⌀40 圆周均布",true)]
    [InlineData("⌀40 PCD",true)]
    [InlineData("4-⌀6.6 贯穿",false)]
    public void PitchCircleIsNotHoleSize(string value,bool expected) =>
        Assert.Equal(expected,DrawingAnnotationRules.PitchCircleLabel(value));

    [Fact]
    public void ProfileWitnessAndArrowTextUseProjectionEvidence()
    {
        Assert.True(DrawingAnnotationRules.IsHorizontalText(2*Math.PI));
        Assert.False(DrawingAnnotationRules.IsHorizontalText(.35));
        Assert.False(DrawingAnnotationRules.IsHorizontalText(double.NaN));
        Assert.True(DrawingAnnotationRules.RimSpansStation(0));
        Assert.False(DrawingAnnotationRules.RimSpansStation(-1));
        Assert.True(DrawingAnnotationRules.OverallRange(.10,.1525,.10,.1525));
        Assert.False(DrawingAnnotationRules.OverallRange(.12,.1525,.10,.1525));
        Assert.False(DrawingAnnotationRules.OverallRange(.1,.1525,.1,.151));
    }

    [Theory]
    [InlineData(.211151, .207735, .211151, .195735, false)]
    [InlineData(.211151, .195835, .211151, .195735, true)]
    [InlineData(.211151, .195735, .221151, .195735, false)]
    public void ProjectedParallelEdgeNeedsActualWitnessAtItsEndpoint(double axis,double cross,
        double endAxis,double endCross,bool valid) =>
        Assert.Equal(valid,DrawingAnnotationRules.WitnessAtEndpoint(axis,cross,endAxis,endCross,.0007));

    [Fact]
    public void NativeDrawingVerticesAreProjectedOnlyOnceAndBothCoordinatesAreChecked()
    {
        var raw = new[] {.13,.23,0};
        var projected = new[] {.72,1.28,0};
        double[]? Point(double[] a,double[] b) => DrawingAnnotationRules.VisibleVertex(a,b,.09,.18,.15,.24);
        // 纸面候选保持对象身份，只用于总尺寸读回复核。不能定位到倒角前的虚交点。
        Assert.Same(raw,Point(raw,projected));
        var virtualCorner = new[] {.201151,.209511,0};
        Assert.Same(virtualCorner,DrawingAnnotationRules.VisibleVertex(virtualCorner,projected,
            .201151,.209511,.241151,.224511));
        Assert.Same(raw,Point(projected,raw));
        Assert.Null(Point(new[] {.13,.26,0},projected));
        Assert.Null(Point(raw,new[] {.14,.23,0}));
        Assert.True(DrawingAnnotationRules.MeasuredExtremes(.18,.2325,.18,.2325,5));
        Assert.False(DrawingAnnotationRules.MeasuredExtremes(.18,.2125,.18,.2325,5));
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("", true)]
    [InlineData("   ", true)]
    [InlineData("企业制图.sldstd", false)]
    public void NewDraftInheritsTemplateUnlessAnExternalStandardWasChosen(string? file, bool inherit)
    {
        Assert.Equal(inherit,DrawingAnnotationRules.InheritDraftStyle(file));
        Assert.Null(DrawingAnnotationRules.StandardFinding("GB", file));
        Assert.Null(DrawingAnnotationRules.StandardFinding("ISO",file));
        Assert.Equal(inherit, DrawingAnnotationRules.StandardFinding(null,file) != null);
    }

    [Fact]
    public void ExistingDrawingRetainsItsStandard()
    {
        Assert.Null(DrawingAnnotationRules.StandardFinding("ISO",null));
        Assert.Null(DrawingAnnotationRules.StandardFinding("自定义",null));
        Assert.Contains("未能读取",DrawingAnnotationRules.StandardFinding(null,null));
        Assert.Equal("留空沿用当前模板",DrawingAnnotationRules.DefaultStandardHint);
    }

    [Theory]
    [InlineData(8, false)]
    [InlineData(9, true)]
    [InlineData(10, true)]
    [InlineData(11, true)]
    [InlineData(6, false)]
    [InlineData(5, false)]
    public void CountDimensionsPerOutsideSide(int count, bool expected) =>
        Assert.Equal(expected,DrawingAnnotationRules.PreferChain(count));

    [Theory]
    [InlineData("D1@草图1@零件-04-1@主视",true)]
    [InlineData("D2@草图1@零件-04-1@主视",false)]
    [InlineData("D1@草图2@零件-04-1@主视",false)]
    [InlineData("D1@草图1@零件-05-1@主视",false)]
    [InlineData("D1@草图1@零件-04-2@俯视",false)]
    [InlineData("RD1@主视",false)]
    public void PinCopiesOnlySameModelSize(string target,bool matches) =>
        Assert.Equal(matches,DrawingAnnotationRules.SamePinDimension("D1@草图1@零件-04-2@俯视",target,"主视"));

    [Theory]
    [InlineData(1.0)]
    [InlineData(5.0)]
    public void PinUsesRealTipsAndNotExtensionOfClippedCircle(double scale)
    {
        double center=.120, diameter=.0101, half=.0091*scale/2, low=center-half, high=center+half;
        Assert.True(DrawingAnnotationRules.OpposedTips(low,high,center,.1,.1,.1,diameter,scale));
        Assert.False(DrawingAnnotationRules.OpposedTips(low,high,center,.1,.11,.1,diameter,scale));
        Assert.False(DrawingAnnotationRules.OpposedTips(low,high,center,.1,.1,.1,.0091,scale));
        Assert.True(DrawingAnnotationRules.VirtualTipOffset(center-diameter*scale/2,low,low,high,center,diameter,scale,1e-6));
        Assert.True(DrawingAnnotationRules.VirtualTipOffset(high,center+diameter*scale/2,low,high,center,diameter,scale,1e-6));
        Assert.False(DrawingAnnotationRules.VirtualTipOffset(low,low+.0005*scale,low,high,center,diameter,scale,1e-6));
        Assert.False(DrawingAnnotationRules.VirtualTipOffset(low,high,low,high,center,diameter,scale,1e-6));
    }

    [Fact]
    public void SectionLettersAreOutsideOnTheAxisPerpendicularToTheirArrows()
    {
        double[] horizontal={.1,.2,0,.112,.2,0,.1,.1,0,.112,.1,0};
        double[] vertical={.1,.1,0,.1,.088,0,.2,.1,0,.2,.088,0};
        Assert.True(DrawingAnnotationRules.SectionLettersOutside(horizontal,new[]{.1,.098,0,.1,.207,0},.004,1));
        Assert.True(DrawingAnnotationRules.SectionLettersOutside(vertical,new[]{.094,.1,0,.202,.1,0},.004,1));
        Assert.False(DrawingAnnotationRules.SectionLettersOutside(horizontal,new[]{.1,.202,0,.1,.102,0},.004,1));
        Assert.False(DrawingAnnotationRules.SectionLettersOutside(vertical,new[]{.098,.1,0,.199,.1,0},.004,1));
        Assert.False(DrawingAnnotationRules.SectionLettersOutside(horizontal,Array.Empty<double>(),.004,1));
    }

    [Fact]
    public void OnlyMoreThanEightOnOneSideStartsChainsAroundThisView()
    {
        foreach(var count in new[]{0,1,2,3,7,8,9,12})
        {
            Assert.Equal(count>8,DrawingAnnotationRules.StartsViewChain(count,0));
            Assert.Equal(count>8,DrawingAnnotationRules.StartsViewChain(0,count));
            Assert.Equal(count>8,DrawingAnnotationRules.UseHoleCoordinates(count,true,false));
        }
        Assert.False(DrawingAnnotationRules.StartsViewChain(8,8));
        Assert.Equal(new[]{true,true,true,true},new[]{9,2,4,8}.Select(n=>DrawingAnnotationRules.PreferSideChain(n,true)));
        Assert.False(DrawingAnnotationRules.PreferSideChain(1,true));
        Assert.False(DrawingAnnotationRules.PreferSideChain(8,false));
        Assert.True(DrawingAnnotationRules.UseHoleCoordinates(2,true,false,true));
        Assert.False(DrawingAnnotationRules.UseHoleCoordinates(2,false,false,true));
        Assert.False(DrawingAnnotationRules.UseHoleCoordinates(2,true,true,true));
    }

    [Fact]
    public void DatumWitnessMustFollowTheModelEvenWhenTheViewIsReversed()
    {
        Assert.True(DrawingAnnotationRules.VerifiedDatumTarget(.13,.13,.13,.118,.118,2));
        Assert.False(DrawingAnnotationRules.VerifiedDatumTarget(.106,.13,.13,.118,.118,2));
        Assert.False(DrawingAnnotationRules.VerifiedDatumTarget(.13,.13,.13,.118,.119,2));
        Assert.False(DrawingAnnotationRules.VerifiedDatumTarget(.13,.13,.13,.13,.13,2));
    }

    [Fact]
    public void TwoBoresNeedOnePitchOnlyWhenMirroredAboutProjectedCenter()
    {
        double[] front={1,0,0,0,1,0,0,0,1,.13,.18,0,2};
        double[] top={1,0,0,0,0,1,0,-1,0,.24,.1,0,1};
        var datums=new DrawingAnnotationRules.DatumSet();
        Assert.True(datums.Remember(front,true,.175,"主视图"));
        Assert.True(datums.TryProject(top,true,out var center,out _));
        Assert.Equal(.2625,center,9);
        bool Pair(double b,double y,double d)=>DrawingAnnotationRules.MirrorStations(.24625,b,.106,y,.0055,d,center,1);
        Assert.True(Pair(.27875,.106,.0055));
        Assert.False(Pair(.278,.106,.0055));
        Assert.False(Pair(.27875,.107,.0055));
        Assert.False(Pair(.27875,.106,.0066));
        Assert.False(datums.TryProject(top,false,out _,out _));
    }

    [Fact]
    public void PerimeterAndAuxiliaryRulesRespectSingleViewAndVisibleReferences()
    {
        var sides=DrawingAnnotationRules.PerimeterSides(new[]{(.05,.02),(.01,.01),(.03,.02),(.06,.01)},.04);
        Assert.Equal(2,sides.Count(i=>i==1));
        Assert.Equal(2,sides.Count(i=>i==-1));
        Assert.True(DrawingAnnotationRules.ReducedIsometric(true,.2,1d/3));
        Assert.Equal(new[]{.25},DrawingAnnotationRules.LayoutScales(.25,.25,false));
        Assert.Equal(new[]{.25,.2,.1,.05},DrawingAnnotationRules.LayoutScales(.25,.25,true));
        Assert.Equal(new[]{.125,.1,.05},DrawingAnnotationRules.LayoutScales(.125,.25,true));
        Assert.True(DrawingAnnotationRules.OmitIsometric(true,false,false,.25,.25));
        Assert.False(DrawingAnnotationRules.OmitIsometric(false,false,false,.25,.25));
        Assert.False(DrawingAnnotationRules.OmitIsometric(true,true,false,.25,.25));
        Assert.False(DrawingAnnotationRules.OmitIsometric(true,false,true,.25,.25));
        Assert.False(DrawingAnnotationRules.OmitIsometric(true,false,false,.1,.25));
        Assert.False(DrawingAnnotationRules.ReducedIsometric(true,1d/3,1d/3));
        Assert.False(DrawingAnnotationRules.ReducedIsometric(false,.2,1d/3));
        Assert.True(DrawingAnnotationRules.UnsupportedMidpoint(.020,.025,.015,.0001,false));
        Assert.False(DrawingAnnotationRules.UnsupportedMidpoint(.020,.025,.015,.0001,true));
        Assert.False(DrawingAnnotationRules.UnsupportedMidpoint(.015,.025,.015,.0001,false));
    }

    [Fact]
    public void MainViewAndAsymmetricHoleLocationsRespectGeometry()
    {
        Assert.Equal(1,DrawingAnnotationRules.MainProjectionAxis(new[]{.080,.012,.020}));
        Assert.Equal(1,DrawingAnnotationRules.MainProjectionAxis(new[]{.056,.025,.056}));
        Assert.Equal(2,DrawingAnnotationRules.MainProjectionAxis(new[]{.08,.03,.03}));
        Assert.Equal(-1,DrawingAnnotationRules.MainProjectionAxis(new[]{.08,0,.02}));
        Assert.Equal(.080*.020,DrawingAnnotationRules.ProjectionArea(.040,.010,.5),9);
        Assert.Equal(.068,.080-.012-DrawingAnnotationRules.LowerDatum(true,0,.003,null),9);
        Assert.Equal(.003,DrawingAnnotationRules.LowerDatum(false,.01,.003,null));
        Assert.Equal(.02,DrawingAnnotationRules.LowerDatum(true,0,.003,.02));
    }

    [Fact]
    public void StandardCounterboreAndMainDiameterUseActualMeasurements()
    {
        var plain=DrawingAnnotationRules.CounterboreCallout(1,.008,.014,.008," 通",false,false);
        Assert.Equal("⌀8 通孔\n⌴ ⌀14 ↧8",plain);
        var ring=DrawingAnnotationRules.CounterboreCallout(3,.0055,.010,.0057," 通",false,true);
        Assert.Equal("3-⌀5.5 通孔\n⌴ ⌀10 ↧5.7 圆周均布",ring);
        Assert.Equal("3-<MOD-DIAM>5.5 通孔\n<HOLE-SPOT> <MOD-DIAM>10 <HOLE-DEPTH>5.7 圆周均布",DrawingAnnotationRules.NativeNote(ring));
        Assert.Equal(DrawingAnnotationRules.NoteText(ring),DrawingAnnotationRules.NoteText(DrawingAnnotationRules.NativeNote(ring)));
        Assert.False(DrawingAnnotationRules.MatchesIndex(ring,4,30,.024));
        Assert.Equal("2-⌀8 ↧16\n反面⌴ ⌀14 ↧8",DrawingAnnotationRules.CounterboreCallout(2,.008,.014,.008," 深 16 mm",true,true));
        Assert.Contains("待核对",DrawingAnnotationRules.CounterboreCallout(1,.008,.014,.008,"",false,false));
        Assert.Empty(DrawingAnnotationRules.CounterboreCallout(1,.014,.008,.008," 通",false,false));
        Assert.True(DrawingAnnotationRules.MainProfileSpan(.112,2,.056));
        Assert.False(DrawingAnnotationRules.MainProfileSpan(.112,2,.035));
    }

    [Fact]
    public void ThreeCounterboresRequireCompleteRingAtActualFeatureCenter()
    {
        var points=new[]{(-.01875,0d),(.009375,.016237976),(.009375,-.016237976),(.007,0d)};
        Assert.False(DrawingAnnotationRules.EqualBoltCircle(points,out _,out _));
        Assert.False(DrawingAnnotationRules.EqualBoltCircle(new[]{(-.008,-.015),(.008,-.015),(.008,.015),(-.008,.015)},out _,out _));
        Assert.True(DrawingAnnotationRules.EqualBoltCircle(new[]{(-.008,-.008),(.008,-.008),(.008,.008),(-.008,.008)},out _,out _));
        Assert.False(DrawingAnnotationRules.LocationCovered(.068,new[]{.012,.024},1));
        Assert.True(DrawingAnnotationRules.LocationCovered(.068,new[]{.004,.068},1));
        Assert.True(DrawingAnnotationRules.RedundantHalfWidth(0,.028,0,.014,.00001));
        Assert.True(DrawingAnnotationRules.RedundantHalfWidth(0,.028,.014,.028,.00001));
        Assert.False(DrawingAnnotationRules.RedundantHalfWidth(0,.028,.003,.017,.00001));
        Assert.True(DrawingAnnotationRules.EqualBoltCircle(points.Take(3).ToArray(),out var diameter,out var first));
        Assert.Equal(.0375,diameter,6);
        Assert.Equal(60d,first,3);
        points[1]=(.01875,0d);
        Assert.False(DrawingAnnotationRules.EqualBoltCircle(points.Take(3).ToArray(),out _,out _));
    }

    [Fact]
    public void MainStationsAvoidConflictsAndKeepBothAxesReadable()
    {
        var offsets=new[]{.050,.009,.010,.025,.070,.002};
        Assert.Equal(new[]{2,3,0},DrawingAnnotationRules.MainStations(offsets,i=>i==4?1:i==1?.4:0));
        Assert.Empty(DrawingAnnotationRules.MainStations(offsets,i=>double.PositiveInfinity));
        Assert.Equal(new[]{0,1},DrawingAnnotationRules.MainStations(new[]{.01,.03,.05},i=>i==2?double.PositiveInfinity:i));
    }

    [Fact]
    public void QuarterTurnOrdinateDirectionsFollowTheSheetAndKeepTheMeasuredRow()
    {
        foreach(var degrees in new[]{90,-90,270,-270,450})
            Assert.True(DrawingAnnotationRules.SwapOrdinateAxes(degrees*Math.PI/180));
        foreach(var degrees in new[]{0,180,360,45,89.9,90.1})
            Assert.False(DrawingAnnotationRules.SwapOrdinateAxes(degrees*Math.PI/180));
        Assert.False(DrawingAnnotationRules.SwapOrdinateAxes(double.NaN));
        // S0620 的 323 读数与零点箭尖同高，实测距离沿纸面 X。S0302 同样保留 170 和 216。
        double[] zero={.11172,.256724213054086}, tip={.219386666666666,.256724213054086};
        Assert.True(DrawingAnnotationRules.StationMatches(tip[0],zero[0],.323,1d/3));
        Assert.False(DrawingAnnotationRules.StationMatches(tip[1],zero[1],.323,1d/3));
        bool Same(double x,double y)=>Math.Abs(x-y)<=DrawingAnnotationRules.StationTolerance;
        Assert.True(DrawingAnnotationRules.OrdinateRowMatches(new[]{0,.170,.216},new[]{.170,.216},Same));
        Assert.False(DrawingAnnotationRules.OrdinateRowMatches(new[]{0,.170,.216},new[]{.170,.218},Same));
        Assert.False(DrawingAnnotationRules.OrdinateRowMatches(new[]{.170,.216},new[]{.170,.216},Same));
    }

    [Fact]
    public void DenseFiveColumnTableReservesTitleAndMovesOnlyItsMap()
    {
        const double top=.27048,header=.0102,title=.076;
        var limit=DrawingAnnotationRules.CoordinateHeightLimit(top,title+DrawingAnnotationRules.CoordinateGap,header,38);
        Assert.InRange(limit,DrawingAnnotationRules.CoordinateMinHeight,DrawingAnnotationRules.CoordinateRowHeight);
        Assert.True(top-header-38*limit>=title+.00199);
        var center=DrawingAnnotationRules.CoordinateMapCenter(.2947,.411,.28588,.39764);
        Assert.True(center.HasValue);
        Assert.True(center.Value-.05588>=.2967 && center.Value+.05588<=.411);
        Assert.Null(DrawingAnnotationRules.CoordinateMapCenter(.2947,.411,.297,.409));
        Assert.Null(DrawingAnnotationRules.CoordinateMapCenter(.310,.411,.28588,.39764));
        Assert.Equal(0d,DrawingAnnotationRules.CoordinateHeightLimit(.270,.150,.010,38));
        Assert.Equal(0d,DrawingAnnotationRules.CoordinateHeightLimit(.270,.060,.010,0));
    }

    [Fact]
    public void ReopenedHoleTableNeedsEveryRowAndEveryVisibleTag()
    {
        var tags=Enumerable.Range(1,115).Select(n=>n.ToString()).ToArray();
        foreach(var (expected,visible) in new[]{(114,92),(115,81)})
        {
            var rows=tags.Take(visible).ToHashSet();
            var shown=tags.Take(expected).Where(t=>DrawingAnnotationRules.CoordinateTag(t,rows)).ToArray();
            Assert.Equal(expected,shown.Length);
            Assert.False(DrawingAnnotationRules.CompleteCoordinateInventory(expected,visible+1,visible+1,rows,shown));
            Assert.False(DrawingAnnotationRules.CompleteCoordinateInventory(expected,visible+1,expected+1,rows,shown));
            Assert.False(DrawingAnnotationRules.CompleteCoordinateInventory(expected,expected+1,expected+2,shown.ToHashSet(),shown));
            Assert.True(DrawingAnnotationRules.CompleteCoordinateInventory(expected,expected+1,expected+1,shown.ToHashSet(),shown.Reverse().ToArray()));
        }
        var ids=new System.Collections.Generic.HashSet<string>{"A1","A2"};
        Assert.True(DrawingAnnotationRules.CoordinateTag("A1",ids));
        Assert.False(DrawingAnnotationRules.CoordinateTag("技术要求",ids));
        Assert.False(DrawingAnnotationRules.CompleteCoordinateInventory(2,3,3,ids,new[]{"A1","A1"}));
        Assert.False(DrawingAnnotationRules.CompleteCoordinateInventory(2,3,3,ids,new[]{"A1","A2","3"}));
    }

    [Fact]
    public void CoordinateTableUsesPhysicalSpaceAndCompleteRowRanges()
    {
        var plan=DrawingAnnotationRules.CoordinateLayout(71,.420,.294,.5,.525);
        Assert.Equal((4,19,1d,3d),plan);
        Assert.True(DrawingAnnotationRules.TagTouchesRim(.003,-.001,.006,.001,0,0,.003));
        Assert.False(DrawingAnnotationRules.TagTouchesRim(.004,-.001,.006,.001,0,0,.003));
        Assert.True(DrawingAnnotationRules.CoversRows(71,new[]{(25,48),(0,24),(49,71)}));
        Assert.True(DrawingAnnotationRules.CoversRows(1,new[]{(0,1)}));
        Assert.False(DrawingAnnotationRules.CoversRows(71,new[]{(0,24),(24,48),(49,71)}));
        Assert.False(DrawingAnnotationRules.CoversRows(71,new[]{(0,24),(26,48),(49,71)}));
        Assert.False(DrawingAnnotationRules.CoversRows(71,new[]{(0,24),(25,48)}));
        Assert.Equal(0d,DrawingAnnotationRules.CoordinateLayout(71,.04,.04,.5,.525).Den);
        Assert.False(DrawingAnnotationRules.HasCrowdedHoleStations(Enumerable.Range(0,40).Select(i=>(i*.009,.01)).ToArray()));
        Assert.False(DrawingAnnotationRules.HasCrowdedHoleStations(Enumerable.Range(0,40).Select(i=>((i%5)*.009,(i/5)*.009)).ToArray()));
        Assert.False(DrawingAnnotationRules.CompleteHolePairs(new[]{(.001,.015)},new[]{(double.NaN,.015)}));
    }

    [Fact]
    public void SerialAuditRequiresUnambiguousRealHoleStations()
    {
        double[] row={12,25,39,54};
        Assert.True(DrawingAnnotationRules.ConsecutiveHoleStations(row,row,.01));
        Assert.False(DrawingAnnotationRules.ConsecutiveHoleStations(row,new double[]{12,25,39},.01));
        Assert.False(DrawingAnnotationRules.ConsecutiveHoleStations(row,new double[]{12,25,25,39,54},.01));
        Assert.False(DrawingAnnotationRules.ConsecutiveHoleStations(new double[]{12,25,39},row,.01));
    }

    [Fact]
    public void AlignOnlyIndependentLinearSpansAndKeepNestedLayers()
    {
        Assert.True(DrawingAnnotationRules.ShareLinearRail(.01,.02,.02,.03));
        Assert.True(DrawingAnnotationRules.ShareLinearRail(.05,.06,.01,.03));
        Assert.False(DrawingAnnotationRules.ShareLinearRail(.01,.03,.01,.02));
        Assert.False(DrawingAnnotationRules.ShareLinearRail(.01,.03,.02,.04));
        Assert.False(DrawingAnnotationRules.ShareLinearRail(.02,.02,.03,.05));
        Assert.True(DrawingAnnotationRules.KeepDimensionLayer(.010,.012,.020,.006));
        Assert.True(DrawingAnnotationRules.KeepDimensionLayer(-.010,-.012,-.020,.006));
        Assert.False(DrawingAnnotationRules.KeepDimensionLayer(.010,.017,.020,.006));
        Assert.False(DrawingAnnotationRules.KeepDimensionLayer(.010,.030,.020,.006));
        Assert.False(DrawingAnnotationRules.KeepDimensionLayer(.010,.020,.020,.006));
        Assert.False(DrawingAnnotationRules.KeepDimensionLayer(.020,.013,.020,.006));
        Assert.True(DrawingAnnotationRules.KeepDimensionLayer(.020,.013,.020,.006,separateInside:true));
        Assert.False(DrawingAnnotationRules.KeepDimensionLayer(.020,.018,.020,.006,separateInside:true));
        Assert.False(DrawingAnnotationRules.KeepDimensionLayer(.021,.013,.020,.006,separateInside:true));
    }

    [Fact]
    public void AlignNearbyLeaderLabelsButKeepDifferentBandsSeparate()
    {
        Assert.True(DrawingAnnotationRules.NearbyLabel(.012097,.006,.006));
        Assert.True(DrawingAnnotationRules.NearbyLabel(-.012097,-.006,.006));
        Assert.False(DrawingAnnotationRules.NearbyLabel(.012,.001,.006));
        Assert.False(DrawingAnnotationRules.NearbyLabel(.06,.006,.006));
        Assert.False(DrawingAnnotationRules.NearbyLabel(.01,.03,.006));
    }

    [Fact]
    public void DiameterNoteUsesTheNativeLibrarySymbol()
    {
        const string text="4-底孔 ⌀6.6 通，沉孔 ⌀11 深 6.8 mm";
        var native=DrawingAnnotationRules.NativeNote(text);
        Assert.Equal("4-底孔 <MOD-DIAM>6.6 通，沉孔 <MOD-DIAM>11 <HOLE-DEPTH>6.8 mm",native);
        Assert.Equal(text,DrawingAnnotationRules.NoteText(native));
        Assert.Contains(DrawingAnnotationRules.TemplateAnnotationRules,rule=>rule.StartsWith("SW31 "));
    }

    [Fact]
    public void UnattachedTapCanOnlySuggestOneCompatibleThreadFeatureForReview()
    {
        var features = new Dictionary<string,(string Rule,string Size)>
        {
            ["沉孔"] = ("R02","M4"), ["小孔"] = ("R03","M4"), ["细牙"] = ("R03","M4×0.5")
        };
        Assert.Equal("小孔", DrawingAnnotationRules.UniqueTapForReview("M 4",features));
        Assert.Equal("细牙", DrawingAnnotationRules.UniqueTapForReview("M4×0.5",features));
        Assert.Null(DrawingAnnotationRules.UniqueTapForReview("M40",features));
        features["反面孔"] = ("R03","M4");
        Assert.Null(DrawingAnnotationRules.UniqueTapForReview("M4",features));
    }

    [Fact]
    public void EqualScaleWithoutAnActualLinkIsNotEnough()
    {
        Assert.True(DrawingAnnotationRules.NeedsScaleLink(false,false));
        Assert.False(DrawingAnnotationRules.NeedsScaleLink(true,false));
        Assert.False(DrawingAnnotationRules.NeedsScaleLink(detail:false,isometric:true));
        Assert.False(DrawingAnnotationRules.ScaleLinked(false,.1,.1));
        Assert.False(DrawingAnnotationRules.ScaleLinked(true,.1,.2));
        Assert.True(DrawingAnnotationRules.ScaleLinked(true,.2,.2));
        Assert.False(DrawingAnnotationRules.ScaleLinked(true,0,0));
        Assert.True(DrawingAnnotationRules.FrontRimArrows(new[]{.1505,.04},new[]{.1,.04},.1,.1505,5,.0101));
        Assert.False(DrawingAnnotationRules.FrontRimArrows(new[]{.1515,.04},new[]{.101,.04},.1,.1505,5,.0101));
        Assert.False(DrawingAnnotationRules.FrontRimArrows(null,null,.1,.1505,5,.0101));
        Assert.Equal(.015,DrawingAnnotationRules.ArrowSpan(new[]{.1,.04},new[]{.1,.07},2),9);
        Assert.True(double.IsNaN(DrawingAnnotationRules.ArrowSpan(new[]{.1,.04},new[]{.2,.07},2)));
        Assert.True(double.IsNaN(DrawingAnnotationRules.ArrowSpan(null,new[]{.2,.07},2)));
        Assert.True(DrawingAnnotationRules.CylinderSpan(-.02525,.02525,0,.01010,5,.0025));
        Assert.False(DrawingAnnotationRules.CylinderSpan(-.02525,.02525,0,.01010,5,0));
        Assert.False(DrawingAnnotationRules.CylinderSpan(-.02525,.02525,0,.005,5,.0025));
        Assert.Equal(2,DrawingAnnotationRules.ProjectionAlignments(.00005,.00005));
        Assert.Equal(1,DrawingAnnotationRules.ProjectionAlignments(.025,.00005));
        Assert.Equal(0,DrawingAnnotationRules.ProjectionAlignments(.025,.032));
    }

    [Fact]
    public void SameFeatureAndSymmetryDoNotDependOnTextPosition()
    {
        Assert.True(DrawingAnnotationRules.SameLinearExtent(0,15,15,0,.001));
        Assert.False(DrawingAnnotationRules.SameLinearExtent(0,15,15,30,.001));
        Assert.True(DrawingAnnotationRules.CenteredFeatureSpan(0,80,15,65,.001));
        Assert.False(DrawingAnnotationRules.CenteredFeatureSpan(0,80,15,64,.001));
        Assert.False(DrawingAnnotationRules.CenteredFeatureSpan(0,80,40,40,.001));
    }

    [Fact]
    public void SectionAndChamferDirectionsUseRealGeometry()
    {
        Assert.True(DrawingAnnotationRules.PreferFullSection(.03,.055,.022));
        Assert.False(DrawingAnnotationRules.PreferFullSection(.11,.055,.022));
        Assert.True(DrawingAnnotationRules.SectionDirectionPenalty(0,-1,0,-1) <
                    DrawingAnnotationRules.SectionDirectionPenalty(0,1,0,-1));
        var n=DrawingAnnotationRules.ChamferNormal(2,2,-2,2);
        Assert.Equal(0,n.X*2+n.Y*2,8);
        Assert.True(n.Y>0 && n.X<0);
        Assert.Equal((0d,0d),DrawingAnnotationRules.ChamferNormal(0,0,1,2));
        Assert.Equal("2-M8深16",DrawingAnnotationRules.NativeNote("2-M8 螺纹深 16"));
        Assert.Equal("M8 贯穿",DrawingAnnotationRules.NativeNote("M8 贯穿"));
    }

    [Fact]
    public void ThreadQuantityPreservesInstancesAndClass()
    {
        Assert.Equal("4-M6",DrawingAnnotationRules.ThreadQuantity(4,4,"M6"));
        Assert.Equal("4-M6-6H（共4组，合计16孔）",DrawingAnnotationRules.ThreadQuantity(4,16,"M6-6H"));
        Assert.Empty(DrawingAnnotationRules.ThreadQuantity(4,13,"M6"));
        Assert.Empty(DrawingAnnotationRules.ThreadQuantity(0,0,"M6"));
        Assert.True(DrawingAnnotationRules.SameThroughTap("M6","M6","6H","6H",.02,.02,.005,.005));
        Assert.False(DrawingAnnotationRules.SameThroughTap("M6","M6","6H","6H",.01,.02,.005,.005));
        Assert.False(DrawingAnnotationRules.SameThroughTap("M6","M6×0.75","6H","6H",.02,.02,.005,.005));
        Assert.False(DrawingAnnotationRules.SameThroughTap("M6","M6","5H","6H",.02,.02,.005,.005));
    }

    [Fact]
    public void DiameterOfEachBoltCircleRequiresOpposingStations()
    {
        Assert.True(DrawingAnnotationRules.OppositeHoles(.326,0,-.326,0,.652));
        Assert.False(DrawingAnnotationRules.OppositeHoles(.326,0,-.344,0,.670));
        Assert.False(DrawingAnnotationRules.OppositeHoles(.326,0,0,-.326,.652));
    }

    [Fact]
    public void RecessSectionFacesTheActualMouth()
    {
        Assert.True(DrawingAnnotationRules.RecessSides(.05,.058,.038,.08));
        Assert.True(DrawingAnnotationRules.RecessSides(.05,.042,.08,.038));
        Assert.False(DrawingAnnotationRules.RecessSides(.05,.042,.038,.08));
        Assert.False(DrawingAnnotationRules.RecessSides(.05,.042,.08,.07));
        Assert.False(DrawingAnnotationRules.RecessSides(.05,.042,.08,double.NaN));
        Assert.True(DrawingAnnotationRules.FreeWallEnd(.04,.04,.1));
        Assert.False(DrawingAnnotationRules.FreeWallEnd(.04,.05,.1));
    }

    [Fact]
    public void NeverAlternateHolesBetweenStaggeredRows()
    {
        double[] stations = {12,25,39,54,70,87,103,118,132,145,159};
        Assert.False(DrawingAnnotationRules.EqualStations(stations,out _));
        Assert.True(DrawingAnnotationRules.UseHoleCoordinates(stations.Length,true,false));
        Assert.False(DrawingAnnotationRules.UseHoleCoordinates(stations.Length,false,false));
        Assert.False(DrawingAnnotationRules.UseHoleCoordinates(stations.Length,true,true));
        Assert.False(DrawingAnnotationRules.UseHoleCoordinates(2,true,false));
        Assert.True(DrawingAnnotationRules.ChainNeighbors(.01,.02,.02,.04,.0001));
        Assert.False(DrawingAnnotationRules.ChainNeighbors(.01,.02,.021,.04,.0001));
    }

    [Fact]
    public void SameDatumSurvivesReversalAxisSwapTranslationAndScale()
    {
        var datums=new DrawingAnnotationRules.DatumSet();
        double[] front={1,0,0, 0,1,0, 0,0,1, .13,.25,0, .5};
        double[] back={-1,0,0, 0,1,0, 0,0,-1, .38,.1,0, 2};
        double[] side={0,1,0, 0,0,1, 1,0,0, .15,.3,0, 1};
        Assert.True(datums.Remember(front,true,.12,"主视图"));
        Assert.True(datums.TryProject(back,true,out var mirrored,out var source));
        Assert.Equal("主视图",source);
        Assert.Equal(.42,mirrored,9);
        Assert.True(datums.TryProject(side,false,out var swapped,out _));
        Assert.Equal(.28,swapped,9);
        Assert.False(datums.TryProject(side,true,out _,out _));
        Assert.False(datums.Remember(back,true,.34,"背视图"));
        Assert.False(datums.TryProject(Array.Empty<double>(),true,out _,out _));
        Assert.False(new DrawingAnnotationRules.DatumSet().TryProject(back,true,out _,out _));
    }

    [Fact]
    public void RequireRealThicknessAndTrueSection()
    {
        Assert.True(DrawingAnnotationRules.WallSection(.002,.0002,0,.1));
        Assert.False(DrawingAnnotationRules.WallSection(.002,.00019,.00005,.1));
        Assert.False(DrawingAnnotationRules.WallSection(.002,.002,.001,1));
        Assert.False(DrawingAnnotationRules.WallSection(.002,.015,0,1));
        Assert.False(DrawingAnnotationRules.WallSection(0,0,0,1));
    }

    [Fact]
    public void ALocalCenterMarkDoesNotCoverACylindricalProfile()
    {
        Assert.True(DrawingAnnotationRules.FullCylinderAxis(.02,.08,.018,.082,.12,.12,.12,.0001));
        Assert.True(DrawingAnnotationRules.FullCylinderAxis(.02,.08,.08,.02,.12,.12,.12,.0001));
        Assert.False(DrawingAnnotationRules.FullCylinderAxis(.02,.08,.03,.07,.12,.12,.12,.0001));
        Assert.False(DrawingAnnotationRules.FullCylinderAxis(.02,.08,.018,.082,.13,.13,.12,.0001));
        Assert.False(DrawingAnnotationRules.FullCylinderAxis(.02,.08,.018,.082,.12,.125,.12,.0001));
        Assert.Equal(.002,DrawingAnnotationRules.AxisExtension(.06));
        Assert.Equal(.0003,DrawingAnnotationRules.AxisExtension(.003),8);
    }

    [Theory]
    [InlineData(true,false,false,true,false)]
    [InlineData(true,true,false,true,false)]
    [InlineData(false,true,false,true,true)]
    [InlineData(false,false,false,false,false)]
    [InlineData(false,false,true,false,true)]
    public void AnnotationModesRestoreWithoutTurningOnQualityChecks(bool supplement,bool import,
        bool restore,bool enabled,bool importOnly)
    {
        var options=new DrawingToolOptions { AutoDimension=supplement, ImportDimensions=import, RestoreImportOnly=restore };
        Assert.True(options.CheckAfter);
        foreach (var check in new[] { false,true })
        {
            options.CheckAfter=check;
            Assert.Equal(enabled,options.AnnotationsEnabled);
            Assert.Equal(importOnly,options.ImportOnly);
        }
    }

    [Fact]
    public void CountOnlyEqualTrueShapeChamferLegs()
    {
        Assert.Equal("4-C2", DrawingAnnotationRules.ChamferPrefix(4)+"C2");
        Assert.True(DrawingAnnotationRules.MatchesChamfer(.002,Math.PI/4,.002));
        Assert.True(DrawingAnnotationRules.MatchesChamfer(Math.PI/4,.002,.002));
        Assert.False(DrawingAnnotationRules.MatchesChamfer(Math.PI/4,.001,.002));
        Assert.False(DrawingAnnotationRules.MatchesChamfer(.002,Math.PI/6,.002));
        Assert.Equal("",DrawingAnnotationRules.ChamferPrefix(1));
        Assert.True(DrawingAnnotationRules.SameChamfer(.002,.002,0,.002));
        Assert.False(DrawingAnnotationRules.SameChamfer(.002,.001,0,.002));
        Assert.False(DrawingAnnotationRules.SameChamfer(.002,.002,.0005,.002));
        Assert.False(DrawingAnnotationRules.SameChamfer(.002,.002,0,.001));
        Assert.False(DrawingAnnotationRules.SameChamfer(0,0,0,0));
    }

    [Fact]
    public void PreferParentAxisForSectionAndEitherAxisForAuxiliary()
    {
        Assert.Equal(0,DrawingAnnotationRules.AlignmentDistance(0,.1,true));
        Assert.Equal(.1,DrawingAnnotationRules.AlignmentDistance(-.1,0,true));
        Assert.Equal(0,DrawingAnnotationRules.AlignmentDistance(-.1,0,false));
        Assert.Equal(.02,DrawingAnnotationRules.AlignmentDistance(.1,-.02,false));
    }

    [Theory]
    [InlineData("4 x <MOD-DIAM> 5.50 完全贯穿<HOLE-SINK><MOD-DIAM> 11.20 X 90°",true)]
    [InlineData("4-⌀5.5 通 ⌵⌀11.2×90°",true)]
    [InlineData("4-⌀5.5 通 ⌵⌀11.2×89°",false)]
    [InlineData("4-⌀5.5 深 8 ⌵⌀11.2×90°",false)]
    [InlineData("4-⌀5.5 通 ⌵⌀11.2",false)]
    [InlineData("4-⌀11.2 通 ⌵⌀5.5×90°",false)]
    [InlineData("4-⌀5.5 通 ⌵⌀11.2 深90",false)]
    public void CheckRecessFieldsAgainstReferencedWizard(string text,bool expected) =>
        Assert.Equal(expected,DrawingAnnotationRules.CompleteRecess(text,true,true,.0055,.0112,Math.PI/2,0));

    [Theory]
    [InlineData("8-⌀6.6 通 ⌴⌀11 深6.8",true,true)]
    [InlineData("8-⌀6.6 深 14.5 ⌴⌀11 深 6.8",false,true)]
    [InlineData("8-⌀6.6 深 6.8 ⌴⌀11 深 14.5",false,false)]
    [InlineData("8-⌀6.6 深 14.5 ⌴⌀11",false,false)]
    [InlineData("8-⌀6.6 通 ⌴⌀11 深6.8",false,false)]
    [InlineData("8-⌀6.6 通 ⌴⌀11 6.8",true,false)]
    public void CounterboreDepthMustBelongToMouth(string text,bool through,bool expected) =>
        Assert.Equal(expected,DrawingAnnotationRules.CompleteRecess(text,false,through,.0066,.011,.0068,.0145));

    [Fact]
    public void InclinedRowRequiresActualAlignedCenters()
    {
        Assert.True(DrawingAnnotationRules.RowPitch(new[]{(0d,0d),(.03,.04),(.06,.08),(.09,.12)},out var pitch));
        Assert.Equal(.05,pitch,8);
        Assert.False(DrawingAnnotationRules.RowPitch(new[]{(0d,0d),(.03,.041),(.06,.08),(.09,.12)},out _));
        Assert.False(DrawingAnnotationRules.RowPitch(new[]{(0d,0d),(.03,.04),(.06,.08),(.12,.16)},out _));
    }

    [Fact]
    public void OnlyAlignedOuterEdgesProvideALinearDatum()
    {
        Assert.True(DrawingAnnotationRules.DatumCorner(.0720702,.12091,.07207,.12091,.2));
        Assert.False(DrawingAnnotationRules.DatumCorner(.07267,.12091,.07207,.12091,.2));
        Assert.False(DrawingAnnotationRules.DatumCorner(.07207,.12151,.07207,.12091,.2));
        Assert.False(DrawingAnnotationRules.DatumEdge(.07227,.07227,.07207,.08,.2));
        Assert.False(DrawingAnnotationRules.DatumEdge(.07232,.07232,.07207,.120,.05));
        Assert.True(DrawingAnnotationRules.DatumEdge(.07207,.07207,.07207,.006,.05));
        Assert.True(DrawingAnnotationRules.DatumEdge(.05,.05,.05,.08,.5));
        Assert.False(DrawingAnnotationRules.DatumEdge(.05,.06,.05,.08,.5));
        Assert.False(DrawingAnnotationRules.DatumEdge(.07,.07,.05,.08,.5));
        Assert.False(DrawingAnnotationRules.DatumEdge(.05,.05,.05,0,.5));
        Assert.False(DrawingAnnotationRules.DatumEdge(.05,.05,.05,.08,0));
    }

    [Fact]
    public void NonFortyFiveDegreeChamferUsesActualAngle()
    {
        Assert.Equal("1.5×10°",DrawingAnnotationRules.CurvedChamfer(.0015,Math.PI/18));
        Assert.Empty(DrawingAnnotationRules.CurvedChamfer(.0015,Math.PI/4));
        Assert.Empty(DrawingAnnotationRules.CurvedChamfer(.0015,double.NaN));
        Assert.Empty(DrawingAnnotationRules.CurvedChamfer(0,Math.PI/18));
    }

    [Theory]
    [InlineData(0,0,1,true)]
    [InlineData(0,0,-1,false)]
    [InlineData(1,0,0,false)]
    [InlineData(.01,0,.99995,false)]
    public void OpeningMustFaceViewer(double x,double y,double z,bool expected)
    {
        double[] matrix = {1,0,0,0,1,0,0,0,1,.2,.1,0,.5};
        Assert.Equal(expected,DrawingAnnotationRules.FacesOpening(new[]{x,y,z},matrix));
        Assert.False(DrawingAnnotationRules.FacesOpening(null,matrix));
        Assert.False(DrawingAnnotationRules.FacesOpening(new[]{x,y,z},Array.Empty<double>()));
    }

    [Theory]
    [InlineData("底孔 ⌀11 通",true)]
    [InlineData("底孔 ⌀11 深 15 mm",true)]
    [InlineData("底孔 ⌀11 通，沉孔 ⌀18 深 11 mm",false)]
    [InlineData("底孔 ⌀11 mm（通盲待核对）",false)]
    [InlineData("⌀11",false)]
    public void SplitPilotRequiresIndependentSectionEvidence(string text,bool expected) =>
        Assert.Equal(expected,DrawingAnnotationRules.SplitPilot(text));

    [Fact]
    public void OrdinatePaddingIsNotPrintedInk()
    {
        const double labelStart=.16309, baseline=.17030, font=.0035;
        var ink = DrawingAnnotationRules.InkWidth(" 11 ",font);
        Assert.True(labelStart+ink+DrawingAnnotationRules.TextClearance < baseline);
        Assert.Equal(ink,DrawingAnnotationRules.InkWidth(" 11",font),9);
        Assert.True(DrawingAnnotationRules.InkWidth(" 110 ",font)+labelStart > baseline);
        Assert.True(DrawingAnnotationRules.InkWidth("孔深",font) > DrawingAnnotationRules.InkWidth("11",font));
    }

    [Fact]
    public void SplitFacesNeedMatchingDirectionAndPlane()
    {
        double[] origin = {0,0,0}, normal = {0,0,1};
        Assert.True(DrawingAnnotationRules.SameMachiningPlane(origin,new[]{.12,.2,0},normal,normal));
        Assert.False(DrawingAnnotationRules.SameMachiningPlane(origin,new[]{.12,.2,.002},normal,normal));
        Assert.False(DrawingAnnotationRules.SameMachiningPlane(origin,origin,normal,new[]{0d,0,-1}));
    }

    [Fact]
    public void ObliqueViewUsesTheSignedOpeningAndActualScale()
    {
        var u = Math.Cos(25*Math.PI/180);
        var v = Math.Sin(25*Math.PI/180);
        double[] matrix = {v,0,u,0,1,0,-u,0,v,.2,.1,0,.1};
        Assert.True(DrawingAnnotationRules.FacesOpening(new[]{u,0,v},matrix));
        Assert.False(DrawingAnnotationRules.FacesOpening(new[]{-u,0,-v},matrix));
        var point = DrawingAnnotationRules.ProjectPoint(new[]{u,.25,v},matrix)!;
        Assert.Equal(.2,point[0],10);
        Assert.Equal(.125,point[1],10);
        Assert.Equal(.1,point[2],10);
        Assert.Null(DrawingAnnotationRules.ProjectPoint(point,null));
    }

    [Fact]
    public void CoaxialBottomAndUnrelatedEqualDiameterRimsDoNotCountAsOpenings()
    {
        double[] rim = {.055,.016,0,1,0,0,.009};
        Assert.True(DrawingAnnotationRules.SameOpening(rim,new[]{.055,.016,0,-1,0,0,.009}));
        Assert.False(DrawingAnnotationRules.SameOpening(rim,new[]{.005,.016,0,1,0,0,.009}));
        Assert.False(DrawingAnnotationRules.SameOpening(rim,new[]{.055,.016,.028,1,0,0,.009}));
        Assert.False(DrawingAnnotationRules.SameOpening(rim,new[]{.055,.016,0,1,0,0,.01}));
        Assert.False(DrawingAnnotationRules.SameOpening(rim,null));
        Assert.True(DrawingAnnotationRules.UniqueExit(new[]{rim},rim));
        Assert.False(DrawingAnnotationRules.UniqueExit(new[]{rim,rim},rim));
        var lines=new[]{new[]{.11,.12,0,.17,.12,0}};
        Assert.True(DrawingAnnotationRules.RailWitness(lines,false,.12,.5));
        Assert.False(DrawingAnnotationRules.RailWitness(lines,true,.11,.5));
        Assert.False(DrawingAnnotationRules.RailWitness(lines,false,.121,.5));
    }

    [Theory]
    [InlineData("5 x <MOD-DIAM> 4.20 完全贯穿 M5 - 6H 完全贯穿",5,true)]
    [InlineData("5-M5-6H",5,true)]
    [InlineData("5-M50",5,false)]
    [InlineData("5-⌀4.2",5,false)]
    [InlineData("5-M5",2,false)]
    [InlineData("15-M5",5,false)]
    [InlineData("M5",5,false)]
    public void OnlyVerifiedThreadCountsMayCoverSplitFaces(string text,int count,bool expected) =>
        Assert.Equal(expected,DrawingAnnotationRules.CoversThreadGroup(text,"M5",count));

    [Theory]
    [InlineData(1,0,0,1,true)]
    [InlineData(0,4,1,0,false)]
    [InlineData(0,4,0,3,true)]
    [InlineData(0,4,0,4,false)]
    public void PlacementPrioritizesReadableDimensions(int overlaps,int lines,int nextOverlaps,int nextLines,bool expected) =>
        Assert.Equal(expected,DrawingAnnotationRules.AcceptPlacement(overlaps,lines,nextOverlaps,nextLines));

    [Fact]
    public void ExistingPitchOrderNeedsActualStationsAndSlotOffsetIsNotForeshortened()
    {
        var original = DrawingAnnotationRules.PitchExpression.Match("18 x 3 = 54");
        Assert.True(DrawingAnnotationRules.MatchesExistingRow(original,4,.018,.054));
        Assert.False(DrawingAnnotationRules.MatchesExistingRow(original,4,.003,.054));
        Assert.False(DrawingAnnotationRules.MatchesExistingRow(original,4,.018,.055));
        var u = Math.Sqrt(.5);
        Assert.True(DrawingAnnotationRules.SlotStation(.005*u,-.005*u,u,u,out var pitch));
        Assert.Equal(.005,pitch,9);
        Assert.False(DrawingAnnotationRules.SlotStation(.005*u,.005*u,u,u,out _));
        Assert.Equal("3×18=",DrawingAnnotationRules.PitchPrefix(4,.018));
        Assert.Equal("均布 (3×18=54)",DrawingAnnotationRules.ReferencePitch(4,.018));
        Assert.True(DrawingAnnotationRules.MentionsDiameter("2- <MOD-DIAM> 18 深 20",.018));
        Assert.False(DrawingAnnotationRules.MentionsDiameter("2- ⌀18 深 20",.020));
        Assert.False(DrawingAnnotationRules.MentionsDiameter("2- ⌀18.2 深 20",.018));
    }

    [Fact]
    public void EqualBoltCircleRequiresVerifiedCenterCompleteAnglesAndClocking()
    {
        var holes = Enumerable.Range(0,8).Select(i => (.024*Math.Cos(i*Math.PI/4),.024*Math.Sin(i*Math.PI/4))).ToArray();
        Assert.True(DrawingAnnotationRules.EqualBoltCircle(holes.Reverse().ToArray(),out var diameter,out var start));
        Assert.Equal(.048,diameter,9);
        Assert.Equal(0,start,9);
        Assert.True(DrawingAnnotationRules.MatchesIndex("8 孔均布，⌀48 PCD，分度 45°，首孔自右向逆时针 0°",8,start,diameter));
        Assert.False(DrawingAnnotationRules.MatchesIndex("8 孔均布，⌀6.6 PCD",8,start,diameter));
        Assert.False(DrawingAnnotationRules.MatchesIndex("8 孔均布，分度 40°",8,start,diameter));
        Assert.False(DrawingAnnotationRules.MatchesIndex("8 孔均布，首孔自右向逆时针 12°",8,start,diameter));
        Assert.False(DrawingAnnotationRules.EqualBoltCircle(holes.Take(7).ToArray(),out _,out _));
        holes[0]=holes[1];
        Assert.False(DrawingAnnotationRules.EqualBoltCircle(holes,out _,out _));
        holes[0]=(.025,0);
        Assert.False(DrawingAnnotationRules.EqualBoltCircle(holes,out _,out _));
    }

    [Theory]
    [InlineData("两端4-M10",true)]
    [InlineData("正反两面各4-M10",false)]
    [InlineData("两侧合计6-⌀8",false)]
    [InlineData("反面 ⌴ ⌀11 深6.8",false)]
    [InlineData("正反两面M12 DEP20",false)]
    public void PreserveFaceScopeAndSeparatePerSideCount(string text,bool ambiguous)
    {
        Assert.True(DrawingAnnotationRules.HasFaceScope(text));
        Assert.Equal(ambiguous,DrawingAnnotationRules.AmbiguousFaceCount(text));
    }

    [Fact]
    public void PlainBoreNeedsVerifiedEndAndCylinderDepth()
    {
        const DrawingAnnotationRules.HoleEnd flat = DrawingAnnotationRules.HoleEnd.Flat;
        const DrawingAnnotationRules.HoleEnd drill = DrawingAnnotationRules.HoleEnd.DrillPoint;
        const DrawingAnnotationRules.HoleEnd through = DrawingAnnotationRules.HoleEnd.Through;
        Assert.True(DrawingAnnotationRules.MatchesEnd("2-⌀18 深20",flat,.02));
        Assert.False(DrawingAnnotationRules.MatchesEnd("2-⌀18 深20",drill,.05));
        Assert.True(DrawingAnnotationRules.MatchesEnd("⌀18 深50",drill,.05));
        Assert.False(DrawingAnnotationRules.MatchesEnd("⌀18 深50",through,.05));
        Assert.True(DrawingAnnotationRules.MatchesEnd("⌀5 完全贯穿",through,.05));
        Assert.Empty(DrawingAnnotationRules.EndText(flat,double.NaN));
        Assert.Empty(DrawingAnnotationRules.EndText(DrawingAnnotationRules.HoleEnd.Unknown,.02));
    }

    [Fact]
    public void AuxiliaryRequiresTrueShape()
    {
        Assert.True(DrawingAnnotationRules.TrueShape(-1));
        Assert.True(DrawingAnnotationRules.TrueShape(1));
        Assert.False(DrawingAnnotationRules.TrueShape(Math.Cos(Math.PI/180)));
        Assert.False(DrawingAnnotationRules.TrueShape(double.NaN));
    }

    [Theory]
    [InlineData(9,.005,"8*5=40")]
    [InlineData(19,.003,"18 x 3 =54")]
    [InlineData(9,.005,"8×5＝40")]
    public void PitchUsesActualIntervalsAndNativeSpan(int count,double step,string text)
    {
        var stations=Enumerable.Range(1,count).Select(i => .015+i*step).ToArray();
        Assert.True(DrawingAnnotationRules.EqualStations(stations,out var pitch));
        var expression=DrawingAnnotationRules.PitchExpression.Match(text);
        var length=stations.Last()-stations.First();
        Assert.True(DrawingAnnotationRules.MatchesPitch(expression,count,pitch,length));
        Assert.False(DrawingAnnotationRules.MatchesPitch(expression,count-1,pitch,length));
        Assert.False(DrawingAnnotationRules.MatchesPitch(expression,count,pitch,length+.001));
        Assert.False(DrawingAnnotationRules.MatchesPitch(DrawingAnnotationRules.PitchExpression.Match("8×5=45"),0,0,0));
        Assert.False(DrawingAnnotationRules.HasNestedQuantity(DrawingAnnotationRules.PitchPrefix(count,pitch)));
        stations[2]=stations[1];
        Assert.False(DrawingAnnotationRules.EqualStations(stations,out _));
        stations[2]=stations[3]-.5*step;
        Assert.False(DrawingAnnotationRules.EqualStations(stations,out _));
    }

    [Fact]
    public void ReuseRecessEvidenceOnlyForTheSameGroupAndShoulder()
    {
        Assert.True(DrawingAnnotationRules.SameRecessCallout(
            "4- <MOD-DIAM> 5.5  <HOLE-SPOT> <MOD-DIAM> 10 <HOLE-DEPTH>5.4 圆周均布",
            "4-⌀5.5 ⌴ ⌀10 ↧5.4 圆周均布"));
        Assert.False(DrawingAnnotationRules.SameRecessCallout("2-⌀5.5 ⌴ ⌀10 ↧5.4","4-⌀5.5 ⌴ ⌀10 ↧5.4"));
        Assert.False(DrawingAnnotationRules.SameRecessCallout("4-⌀5.5 反面⌴ ⌀10 ↧5.4","4-⌀5.5 ⌴ ⌀10 ↧5.4"));
        Assert.False(DrawingAnnotationRules.SameRecessCallout("⌀5 5 ⌴ ⌀60 ↧9","⌀55 ⌴ ⌀60 ↧9"));
        var mouth=new[]{0d,0,.012,0,0,1,.005};
        var floor=new[]{0d,0,.0066,0,0,1,.005};
        var wrongFloor=new[]{0d,0,.006,0,0,1,.005};
        Assert.True(DrawingAnnotationRules.SameRecessWalls(mouth,floor,mouth,floor));
        Assert.False(DrawingAnnotationRules.SameRecessWalls(mouth,floor,mouth,wrongFloor));
    }

    [Theory]
    [InlineData("4x4.50X1.50通⌴8↧4.60",true)]
    [InlineData("4 x 4.5 × 1.5 THRU <HOLE-SPOT> 8 <HOLE-DEPTH> 4.6",true)]
    [InlineData("2x4.5X1.5通⌴8↧4.6",false)]
    [InlineData("4x4.5X1.5⌴8↧4.6",false)]
    [InlineData("4x4.5X1.5通⌴8↧5.6",false)]
    public void NativeCounterboreSlotPreservesQuantityPitchAndDepth(string label,bool expected)
    {
        Assert.Equal(expected,DrawingAnnotationRules.CompleteThroughSlotRecess(label,4,.0045,.0015,.008,.0046));
        Assert.Equal(expected,DrawingAnnotationRules.CompleteThroughSlotRecessForModel(label,4,.0045,.006,.008,.0046));
        Assert.True(DrawingAnnotationRules.WizardSlotPitch(.006,.0045,.0015));
        Assert.True(DrawingAnnotationRules.WizardSlotPitch(.0015,.0045,.0015));
        Assert.False(DrawingAnnotationRules.WizardSlotPitch(.006,.0045,.003));
    }


    [Theory]
    [InlineData("6.60 X 13.40 完全贯穿 <HOLE-SINK>  12 X 90°",1,true)]
    [InlineData("5 × 6,60 x 13,4 贯穿 ⌵ Ø12 × 90°",5,true)]
    [InlineData("5-6.6 × 13.4 THRU <HOLE-SINK> 12 X 90°",5,true)]
    [InlineData("6.60 X 13.40 完全贯穿 <HOLE-SINK>  12 X 90°",5,false)]
    [InlineData("6.60 X 20 贯穿 ⌵ 12 X 90°",1,false)]
    [InlineData("6.60 X 13.40 贯穿 ⌴ 12 ↧ 90",1,false)]
    [InlineData("6.60 X 13.40 贯穿 ⌵ 12 X 82°",1,false)]
    [InlineData("6.60 X 13.40 贯穿 ⌵ 11 X 90°",1,false)]
    [InlineData("6.60 X 13.40 ⌵ 12 X 90°",1,false)]
    [InlineData("6.60 X 13.40 贯穿 ⌵ 12 X 90° mm",1,false)]
    public void ConeSlotCalloutMustMatchPhysicalPitchAndIncludedAngle(string label,int count,bool expected)
    {
        Assert.Equal(expected,DrawingAnnotationRules.CompleteThroughConeSlot(label,count,.0066,.0134,.012,Math.PI/2));
        Assert.False(DrawingAnnotationRules.CompleteThroughSlotRecess(label,count,.0066,.0134,.012,.0027));
    }

    [Fact]
    public void LeaderTrialsCanUseAllFourSidesOfTheView()
    {
        Assert.Equal(0,DrawingAnnotationRules.LeaderSide(-.01,.045,0,0,.12,.09));
        Assert.Equal(1,DrawingAnnotationRules.LeaderSide(.13,.045,0,0,.12,.09));
        Assert.Equal(2,DrawingAnnotationRules.LeaderSide(.06,-.01,0,0,.12,.09));
        Assert.Equal(3,DrawingAnnotationRules.LeaderSide(.06,.1,0,0,.12,.09));
    }


    [Fact]
    public void CounterboreUsesTheSourceOfItsVerifiedWalls()
    {
        Assert.Equal("反面沉孔",DrawingAnnotationRules.RecessOwner(null,"反面沉孔"));
        Assert.Equal("沉孔1",DrawingAnnotationRules.RecessOwner("沉孔1","沉孔1"));
        Assert.Null(DrawingAnnotationRules.RecessOwner("沉孔1","沉孔2"));
        Assert.Null(DrawingAnnotationRules.RecessOwner(null,null));
        Assert.Equal(4,DrawingAnnotationRules.SectionQuantity(0,"4- <MOD-DIAM>"));
        Assert.Equal(4,DrawingAnnotationRules.SectionQuantity(4,"4- <MOD-DIAM>"));
        Assert.Equal(-1,DrawingAnnotationRules.SectionQuantity(4,"2- <MOD-DIAM>"));
        Assert.Equal(-1,DrawingAnnotationRules.SectionQuantity(-1,"4- <MOD-DIAM>"));
    }

    [Fact]
    public void OuterDimensionStaysOutsideTheShorterDimension()
    {
        Assert.False(DrawingAnnotationRules.DimensionsKeepOrder(0,.05,.005,.021,-.006));
        Assert.True(DrawingAnnotationRules.DimensionsKeepOrder(0,.05,.005,.021,.008));
    }


    [Fact]
    public void OrdinateLeaderReviewIgnoresSharedEndsAndParallelWitnesses()
    {
        var offsets=DrawingAnnotationRules.NoteOffsets(.18,.26,.15,.18,.06,.12,.16,.24,.065,.006);
        Assert.Contains(offsets,p=>p.Y<-.14 && Math.Abs(p.X+.03)<.00001);
        Assert.True(DrawingAnnotationRules.CompareLeaders(true,true,true,false));
        Assert.False(DrawingAnnotationRules.CompareLeaders(true,true,true,true));
        Assert.False(DrawingAnnotationRules.CompareLeaders(false,true,true,false));
        Assert.False(DrawingAnnotationRules.CompareLeaders(true,false,true,false));
        Assert.True(DrawingAnnotationRules.LeadersCross(0,0,.01,.01,0,.01,.01,0));
        Assert.False(DrawingAnnotationRules.LeadersCross(0,0,.01,.01,.01,.01,.01,0));
        Assert.False(DrawingAnnotationRules.LeadersCross(0,0,.01,0,0,.01,.01,.01));
    }

    [Fact]
    public void SectionAuditRequiresTwoDistinctArrowsAndARealCut()
    {
        double[] arrows = { 0,0,0,0,.005,0,.02,0,0,.02,.005,0 };
        double[] cut = { 0,0,0,.02,0,0 };
        Assert.Null(DrawingAnnotationRules.SectionArrowIssue(arrows, cut, false));
        Assert.NotNull(DrawingAnnotationRules.SectionArrowIssue(null,cut,false));
        Assert.NotNull(DrawingAnnotationRules.SectionArrowIssue(arrows,new double[6],false));
        arrows[10] = -.005;
        Assert.NotNull(DrawingAnnotationRules.SectionArrowIssue(arrows,cut,false));
        Assert.Null(DrawingAnnotationRules.SectionArrowIssue(arrows,cut,true));
        arrows[10] = 0;
        Assert.NotNull(DrawingAnnotationRules.SectionArrowIssue(arrows,cut,true));
    }

    [Fact]
    public void SectionProjectionChecksBothCorrectAndReversedReadingDirections()
    {
        double[] parent = { 1,0,0,0,1,0,0,0,1 };
        double[] child = { 1,0,0,0,0,1,0,-1,0 };
        double[] arrows = { 0,.005,0,0,0,0,.02,.005,0,.02,0,0 };
        Assert.True(DrawingAnnotationRules.ArrowsFaceSection(arrows,parent,child));
        arrows[4]=.01;
        Assert.False(DrawingAnnotationRules.ArrowsFaceSection(arrows,parent,child));
        Assert.Null(DrawingAnnotationRules.ArrowsFaceSection(arrows,parent,parent));
    }

    [Theory]
    [InlineData(45, true)]
    [InlineData(135, true)]
    [InlineData(15, false)]
    [InlineData(46, false)]
    public void ChamferNotationUsesVerifiedFortyFiveDegreeAngle(double degrees, bool expected)
    {
        Assert.Equal(expected, DrawingAnnotationRules.IsFortyFiveDegreeChamfer(degrees * Math.PI / 180));
    }

    [Fact]
    public void ScaleOptionsAndFittingShareTheApprovedSteps()
    {
        Assert.Equal(new[] {"自动适配","按模板","1:1","1:2","1:3","1:5","1:10","2:1","5:1"},
            DrawingAnnotationRules.ScaleOptions());
        Assert.Equal((1d,2d),DrawingAnnotationRules.FitScale(.5));
        Assert.Equal((1d,3d),DrawingAnnotationRules.FitScale(.4999));
        Assert.Equal((1d,3d),DrawingAnnotationRules.FitScale(1d/3));
        Assert.Equal((1d,5d),DrawingAnnotationRules.FitScale(.3333));
        Assert.Equal((1d,20d),DrawingAnnotationRules.FitScale(.05));
        Assert.Equal(0d,DrawingAnnotationRules.FitScale(.009).Denominator);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("模板", false)]
    [InlineData("按模板", false)]
    [InlineData("自动适配", true)]
    [InlineData("1:1", false)]
    [InlineData("1:2", false)]
    [InlineData("1:3", false)]
    public void FixedScalesAreDistinctFromLegacyAndCurrentAutomaticPreferences(string? scale, bool expected)
    {
        Assert.Equal(expected, DrawingAnnotationRules.IsAutomaticScale(scale));
    }

    [Fact]
    public void NestedLongDimensionIsOutsideButIdenticalOrCrossingIntervalsAreSeparate()
    {
        Assert.True(DrawingAnnotationRules.StrictlyContainsDimension(0, 0.0105, 0.004, 0.0105, 0.0001));
        Assert.False(DrawingAnnotationRules.StrictlyContainsDimension(0.004, 0.0105, 0.004, 0.0105, 0.0001));
        Assert.False(DrawingAnnotationRules.StrictlyContainsDimension(0, 0.0105, -0.001, 0.0055, 0.0001));
    }

    [Fact]
    public void BossWidthAndHoleLocationUseActualDatumCoordinates()
    {
        Assert.True(DrawingAnnotationRules.SymmetricFeatureWidth(-0.01, 0.01, 0, 0.0001));
        Assert.False(DrawingAnnotationRules.SymmetricFeatureWidth(-0.01, 0, 0, 0.0001));
        Assert.Equal(0.028, DrawingAnnotationRules.DistanceFromBottom(0.01, 0.038), 8);
    }

    [Fact]
    public void CounterboreRequiresDistinctConcentricSizesAndPositiveFiniteDepth()
    {
        Assert.True(DrawingAnnotationRules.HasCounterboreDimensions(0.012, 0.006, 0.008));
        Assert.False(DrawingAnnotationRules.HasCounterboreDimensions(0.006, 0.006, 0.008));
        Assert.False(DrawingAnnotationRules.HasCounterboreDimensions(0.012, 0.006, 0));
        Assert.False(DrawingAnnotationRules.HasCounterboreDimensions(0.012, 0.006, double.PositiveInfinity));
    }

    [Theory]
    [InlineData("2-3 × ⌀8", true)]
    [InlineData("6-⌀8", false)]
    [InlineData("6-M10×1.5", false)]
    [InlineData("2 × 3-<MOD-DIAM>8", true)]
    public void DoubleQuantityRequiresGroupReview(string text, bool review) =>
        Assert.Equal(review, DrawingAnnotationRules.HasNestedQuantity(text));

    [Theory]
    [InlineData("REF_宽度", true)]
    [InlineData("参考_余量", true)]
    [InlineData("D1@草图1", false)]
    [InlineData("PREFORM", false)]
    public void ExplicitReferenceIntentIsPreserved(string name, bool reference) =>
        Assert.Equal(reference, DrawingAnnotationRules.ReferenceDesignation(name));

    [Theory]
    [InlineData("4 x M8 - 6H", "M8", true)]
    [InlineData("2-M60×2-6H", "M60x2", true)]
    [InlineData("M60×2.5", "M60×2", false)]
    [InlineData("G1/2", "G1/2", true)]
    [InlineData("Rc1/2", "G1/2", false)]
    public void ThreadCalloutPreservesPitchAndFamily(string label, string design, bool matches) =>
        Assert.Equal(matches, DrawingAnnotationRules.HasThreadSize(label, design));

    [Theory]
    [InlineData("局部 C 2∶15", 2.0 / 15, true)]
    [InlineData("局部 C 1:15", 2.0 / 15, false)]
    public void DetailLabelMustGiveActualViewRatio(string label, double scale, bool matches) =>
        Assert.Equal(matches, DrawingAnnotationRules.ShowsViewScale(label, scale));

    [Theory]
    [InlineData("REF.", "", true)]
    [InlineData("", "（仅供参考）", true)]
    [InlineData("", "REFER TO NOTE 3", false)]
    public void ReferenceDesignationCanComeFromTheDrawingText(string prefix, string suffix, bool expected) =>
        Assert.Equal(expected, DrawingAnnotationRules.ReferenceText(prefix, suffix));

    [Fact]
    public void IntermediateDimensionNeedsItsOwnStage()
    {
        Assert.True(DrawingAnnotationRules.StageNeedsQualification("毛坯_长", ""));
        Assert.False(DrawingAnnotationRules.StageNeedsQualification("毛坯_长", "毛坯"));
        Assert.False(DrawingAnnotationRules.StageNeedsQualification("总长", ""));
    }

    [Fact]
    public void SlotEndArcsHaveOpposingOutwardMidpoints()
    {
        Assert.True(DrawingAnnotationRules.IsSemicircle(Math.PI));
        Assert.True(DrawingAnnotationRules.FormsStraightSlot(0, 0, -0.002, 0, 0.01, 0, 0.012, 0));
        Assert.False(DrawingAnnotationRules.FormsStraightSlot(0, 0, 0.002, 0, 0.01, 0, 0.012, 0));
    }
}
