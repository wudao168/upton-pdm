using Rules = Upton.Pdm.SolidWorks.Drawing.DrawingAnnotationRules;
namespace Upton.Pdm.Domain.Tests;

public sealed class DrawingReviewRulesTests
{
    [Fact]
    public void ChecklistHasOneDefinitionPerApprovedRule()
    {
        Assert.Equal(Enumerable.Range(1,12).Select(n=>"DC"+n.ToString("00")),
            Rules.CompletenessRules.Select(rule=>rule.Split(' ')[0]));
        Assert.False(Rules.MeasuredExtremes(.020,.060,.008,.072,2));
        Assert.True(Rules.MeasuredExtremes(.008,.072,.008,.072,2));
    }

    [Fact]
    public void OverallEndsShareOriginAndNeedRoomOnTheExistingRow()
    {
        Assert.Equal(.15,Rules.OverallChainEnd(.05,.15,.05,.000001));
        Assert.Equal(.05,Rules.OverallChainEnd(.05,.15,.15,.000001));
        Assert.Null(Rules.OverallChainEnd(.05,.15,.10,.000001));
        Assert.True(Rules.FitsOverallStation(.15,new[]{.056,.144}));
        Assert.False(Rules.FitsOverallStation(.15,new[]{.056,.149}));
        Assert.False(Rules.FitsOverallStation(.15,new[]{.056,.15}));
    }

    [Fact]
    public void SharedSketchDoesNotMergeDifferentOrdinateRails()
    {
        const string sketch = "草图2@样件.SLDDRW";
        var stations = new[]
        {
            (sketch, .10, .13, 0d, true), (sketch, .10, .136, .030, false),
            (sketch, .10, .224, .470, false), (sketch, .11, .13, 0d, true),
            (sketch, .11, .236, .500, false) // 末站折弯，箭尖位置不能替代读数
        };
        Assert.True(Rules.IsolatedOverallAtEdge(stations, .13, .10, .2));
        stations[3] = (sketch, .11, .14, 0d, true);
        Assert.False(Rules.IsolatedOverallAtEdge(stations, .13, .10, .2));
        stations[4] = (sketch, .10, .236, .500, false);
        Assert.False(Rules.IsolatedOverallAtEdge(stations, .13, .10, .2));
    }

    [Fact]
    public void IsolatedOverallIsNotACompleteChain()
    {
        Assert.True(Rules.IsolatedOverall(.1,new[]{new[]{.006,.094},new[]{.1}},.00001));
        Assert.False(Rules.IsolatedOverall(.1,new[]{new[]{.006,.094,.1}},.00001));
        Assert.False(Rules.IsolatedOverall(.1,new[]{new[]{.006,.094},new[]{.08}},.00001));
        Assert.False(Rules.IsolatedOverall(.1,new[]{new[]{.1}},.00001));
    }

    [Fact]
    public void DraftBatchRecoversBeforeSecondItemWithoutReplayingFirst()
    {
        var guard = new Rules.DraftSessionBoundary();
        var replacements = 0;
        var commits = new List<int>();
        var probes = 0;
        foreach (var index in Enumerable.Range(1, 20))
        {
            guard.Verify(() =>
            {
                if (++probes == 2) throw new System.Runtime.InteropServices.COMException("RPC",unchecked((int)0x800706BA));
            }, () => true, _ => replacements++, CancellationToken.None);
            commits.Add(index);
        }
        Assert.Equal(1, replacements);
        Assert.Equal(21, probes);
        Assert.Equal(Enumerable.Range(1,20), commits);
        Assert.Throws<System.Runtime.InteropServices.InvalidComObjectException>(() =>
            guard.Verify(() => throw new System.Runtime.InteropServices.InvalidComObjectException(),
                () => true, _ => replacements++, CancellationToken.None));
        Assert.Equal(1, replacements);
    }

    [Fact]
    public void LiveOrChangedDraftWindowDoesNotRestart()
    {
        var guard = new Rules.DraftSessionBoundary();
        var replacements = 0;
        Assert.Throws<System.Runtime.InteropServices.COMException>(() => guard.Verify(
            () => throw new System.Runtime.InteropServices.COMException(), () => false,
            _ => replacements++, CancellationToken.None));
        Assert.Throws<InvalidOperationException>(() => guard.Verify(
            () => throw new InvalidOperationException(), () => true,
            _ => replacements++, CancellationToken.None));
        Assert.Equal(0, replacements);
    }

    [Fact]
    public void CancelDuringDraftRecoveryPreventsFurtherProbes()
    {
        using var cancel = new CancellationTokenSource();
        var probes = 0;
        Assert.Throws<OperationCanceledException>(() => new Rules.DraftSessionBoundary().Verify(
            () => { probes++; throw new System.Runtime.InteropServices.InvalidComObjectException(); },
            () => true, _ => cancel.Cancel(), cancel.Token));
        Assert.Equal(1, probes);
        Assert.True(Rules.IsDraftDisconnect(unchecked((int)0x800706BA)));
        Assert.False(Rules.IsDraftDisconnect(unchecked((int)0x80004005)));
    }

    [Fact]
    public void FailedReplacementProbeDoesNotLoop()
    {
        var replacements = 0;
        Assert.Throws<System.Runtime.InteropServices.COMException>(() =>
            new Rules.DraftSessionBoundary().Verify(() => throw new System.Runtime.InteropServices.COMException(),
                () => true, _ => replacements++, CancellationToken.None));
        Assert.Equal(1, replacements);
    }

    [Fact]
    public void DraftReturnRequiresExclusiveVisibleReadOnlyPartAndKnownWindow()
    {
        for (var state=0; state<32; state++)
            Assert.Equal(state==31, Rules.CanReturnToDraftPart((state&1)!=0,(state&2)!=0,(state&4)!=0,
                (state&8)!=0,(state&16)!=0));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OutlineSequenceRestoresThePriorCommandState(bool alreadyActive)
    {
        var active=alreadyActive;
        var switches=new List<bool>();
        var thread=Environment.CurrentManagedThreadId;
        var result=Rules.RunDraftSequence(()=>active,value=>switches.Add(active=value),CancellationToken.None,()=>
        {
            Assert.True(active);
            Assert.Equal(thread,Environment.CurrentManagedThreadId);
            return 7;
        });
        Assert.Equal(7,result);
        Assert.Equal(alreadyActive,active);
        Assert.Equal(alreadyActive ? Array.Empty<bool>() : new[]{true,false},switches);
    }

    [Fact]
    public void OutlineSequenceRestoresOnFailureAndDoesNotStartWhenStopped()
    {
        using var cancel=new CancellationTokenSource();
        var active=false;
        var count=0;
        bool Run()=>Rules.RunDraftSequence(()=>active,value=>active=value,cancel.Token,()=>
        {
            count++;
            return count==1 ? throw new InvalidOperationException() : true;
        });
        Assert.Throws<InvalidOperationException>(()=>Run());
        Assert.False(active);
        cancel.Cancel();
        Assert.Throws<OperationCanceledException>(()=>Run());
        Assert.Equal(1,count);
        Assert.False(active);
    }

    [Fact]
    public void StopDuringOutlineReadRestoresCommandState()
    {
        using var cancel=new CancellationTokenSource();
        var active=false;
        Assert.Throws<OperationCanceledException>(()=>Rules.RunDraftSequence(()=>active,value=>active=value,cancel.Token,()=>
        {
            cancel.Cancel();
            cancel.Token.ThrowIfCancellationRequested();
            return false;
        }));
        Assert.False(active);
    }

    [Fact]
    public void BasePlateAndTwoEqualWallDimensionsHaveDifferentWitnesses()
    {
        // 原图复开 T099，单位为纸面米。侧视图底板、主视图上壁与右壁均为模型 15。
        double[] side={1,0,0,0,1,0,0,0,1,.22625655963242056,.12927976092979088,0,.5};
        double[] main={0,0,1,0,1,0,-1,0,0,.13912655963242054,.12927976092979088,0,.5};
        Assert.True(Rules.ProjectLinearStations(side,main,1,.10465476092979087,.11215476092979088,
            out var axis,out var bottom,out var shoulder));
        Assert.Equal(1,axis);
        Assert.Equal(15,(shoulder-bottom)*1000/main[12],7);
        Assert.Equal(.10465476092979087,bottom,8);
        Assert.False(Rules.SameLinearExtent(bottom,shoulder,.14640476092979088,.15390476092979088,Rules.StationTolerance));
        Assert.False(Rules.SameLinearExtent(bottom,shoulder,.15162655963242055,.15912655963242053,Rules.StationTolerance));
    }

    [Fact]
    public void AxialViewUsesModelTransformAndRejectsForeshortening()
    {
        double[] m={0,1,0,-1,0,0,0,0,1,.11,.12,0,2};
        Assert.True(Rules.AxialProjection(new[]{.002,.003,0,0,-1,0},m,out var horizontal,out var y));
        Assert.True(horizontal);
        Assert.Equal(.124,y,9);
        Assert.True(Rules.AxialProjection(new[]{.002,.003,0,1,0,0},m,out var other,out var x));
        Assert.False(other);
        Assert.Equal(.104,x,9);
        Assert.False(Rules.AxialProjection(new[]{.002,.003,0,1,0,.001},m,out _,out _));
        Assert.False(Rules.AxialProjection(new[]{.002,.003,0,0,0,1},m,out _,out _));
        Assert.False(Rules.AxialProjection(null,m,out _,out _));
    }

    [Fact]
    public void RepairedAxialLengthsMustShareBothModelReferences()
    {
        double[] start={0,.001,0}, end={0,.020,0};
        double[] rim={0,.020,0,0,1,0,.003};
        Assert.True(Rules.SameStationReferences(start,end,end,start));
        Assert.True(Rules.SameStationReferences(start,rim,new double[]{0,.020,0,0,-1,0,.003},start));
        Assert.False(Rules.SameStationReferences(start,end,start,rim));
        Assert.False(Rules.SameStationReferences(start,rim,start,new double[]{0,.020,0,0,1,0,.004}));
        Assert.False(Rules.SameStationReferences(start,end,start,new double[]{0,.020,.001}));
        Assert.False(Rules.SameStationReferences(start,start,start,start));
        Assert.False(Rules.SameStationReferences(start,null,start,null));
    }

    [Fact]
    public void ProjectionUsesSharedModelAxisEvenWhenReversed()
    {
        double[] source={1,0,0,0,1,0,0,0,1,.2,.3,0,2};
        double[] target={0,0,1,-1,0,0,0,-1,0,.1,.2,0,1};
        Assert.True(Rules.ProjectLinearStations(source,target,1,.3,.33,out var axis,out var low,out var high));
        Assert.Equal(0,axis);
        Assert.Equal(.085,low,8);
        Assert.Equal(.1,high,8);
        Assert.False(Rules.ProjectLinearStations(source,target,0,.2,.23,out _,out _,out _));
        Assert.False(Rules.ProjectLinearStations(source,target,1,.3,.3,out _,out _,out _));
        Assert.True(Rules.SlotWidthPreserved("5 H7 + 0.012 0 X -3 贯穿","5 H7 +0.012 0 贯穿"));
        Assert.False(Rules.SlotWidthPreserved("5 H7 + 0.012 0 X -3 贯穿","5 贯穿"));
        Assert.False(Rules.SlotWidthPreserved("5 H7 + 0.012 0 X -3 贯穿","5 H7 +0.012 0"));
    }

    [Fact]
    public void LinearViewRequiresAlignedDatumAndExposedShoulder()
    {
        bool Prefer(bool model=true,bool aligned=true,bool datum=true,bool visible=true,bool prior=false,bool main=true,bool oldMain=false,bool section=false) =>
            Rules.PreferLinearProjection(model,aligned,datum,visible,prior,main,oldMain,section);
        Assert.True(Prefer());
        Assert.False(Prefer(model:false));
        Assert.False(Prefer(aligned:false));
        Assert.False(Prefer(datum:false));
        Assert.False(Prefer(visible:false));
        Assert.True(Prefer(prior:true));
        Assert.False(Prefer(prior:true,main:false));
        Assert.True(Prefer(prior:true,main:false,oldMain:true,section:true));
    }

    [Fact]
    public void DiameterViewsRequireVerifiedAlternatives()
    {
        Assert.Equal(Rules.DiameterView.Profile,Rules.PreferDiameterView(true,false,true,true));
        Assert.Equal(Rules.DiameterView.Round,Rules.PreferDiameterView(true,true,true,true));
        Assert.Equal(Rules.DiameterView.Round,Rules.PreferDiameterView(true,false,false,true));
        Assert.Equal(Rules.DiameterView.Keep,Rules.PreferDiameterView(false,false,true,false));
        Assert.Equal(Rules.DiameterView.Section,Rules.PreferDiameterView(false,false,true,true,true,true));
        Assert.True(Rules.OuterLeaderTip(new[]{.03,.04},0,0,.05,2));
        Assert.False(Rules.OuterLeaderTip(new[]{.03,.04},0,0,.05,1));
        Assert.False(Rules.OuterLeaderTip(new[]{0d,.05},0,0,.05,2));
        Assert.True(Rules.ReliablePitch(true,.04,.04,false));
        Assert.False(Rules.ReliablePitch(true,.04,.04,true));
        Assert.False(Rules.ReliablePitch(false,.04,.04,false));
        Assert.False(Rules.ReliablePitch(true,.039,.04,false));
    }

    [Fact]
    public void ChamferMidpointIsIndependentOfEdgeOrder()
    {
        var a=new[]{.020,.015};
        var b=new[]{.022,.013};
        Assert.True(Rules.CenteredChamferTip(Rules.TipFraction(.021,.014,a,b)));
        Assert.True(Rules.CenteredChamferTip(Rules.TipFraction(.021,.014,b,a)));
        Assert.False(Rules.CenteredChamferTip(Rules.TipFraction(.020,.015,a,b)));
        Assert.False(Rules.CenteredChamferTip(Rules.TipFraction(.021,.014,a,a)));
        Assert.True(Rules.SlopedLeader(-.01,.01));
        Assert.False(Rules.SlopedLeader(.01,0));
        Assert.False(Rules.ChamferTipOnEdge(new[]{.01,.02,0,.020,.013,0},a,b,1));
    }

    [Fact]
    public void SmallCutAndCalloutUsePaperSpace()
    {
        Assert.True(Rules.ShortCutScale(1,.001,.030).Numerator>1);
        Assert.Equal(0,Rules.ShortCutScale(1,.001,.003).Numerator);
        Assert.Equal(0,Rules.ShortCutScale(2,.001,.030).Numerator);
        Assert.Equal(.018,Rules.FrameTranslation(.022,.287,.040,.400),7);
        Assert.Equal(-.012,Rules.FrameTranslation(.100,.412,.040,.400),7);
        Assert.Equal(0,Rules.FrameTranslation(.022,.412,.040,.400));
        Assert.True(Rules.ChamferWitnessEnd(.25439,.19488,.25789,.19438,.24189,.19438,.25389,.185,.29,.24));
    }

    [Fact]
    public void ChamferWitnessEndExcludesMidspanAndDiagonalCrossings()
    {
        Assert.True(Rules.ChamferWitnessEnd(.025,.03,.015,.0295,.0245,.0295));
        Assert.False(Rules.ChamferWitnessEnd(.025,.03,.015,.0295,.035,.0295));
        Assert.False(Rules.ChamferWitnessEnd(.025,.03,.015,.02,.0245,.0295));
        Assert.False(Rules.ChamferWitnessEnd(.025,.03,.015,.028,.0245,.028));
    }

    [Fact]
    public void LinkedChamferClearsNeighbourWithShorterExteriorDiagonal()
    {
        Assert.True(Rules.LinkedChamferText("C 1 "));
        Assert.True(Rules.LinkedChamferText("2-C0.5"));
        Assert.False(Rules.LinkedChamferText("C-C"));
        var moves=Rules.ChamferClearancePositions(.22,.16,.26,.20,-.707,-.707,.006,.008).ToArray();
        Assert.NotEmpty(moves);
        Assert.All(moves,m=>Assert.True(m.X+.006<.26 && m.Y<.20));
        Assert.True(moves[0].X>.22 && moves[0].Y>.16);
        var bent=Rules.ChamferClearancePositions(.22,.16,.26,.20,-.707,-.707,.006,.008,
            new[]{.22,.16,0,.235,.162,0,.26,.20,0}).First();
        Assert.Equal(.26-.707*.008-.015,bent.X,7);
        Assert.Equal(.20-.707*.008-.002,bent.Y,7);
    }

    [Fact]
    public void ShoulderTransferRequiresOriginalModelIdentityAndProjectedWitnesses()
    {
        const string id="D1@底板@模型";
        Assert.True(Rules.VerifiedShoulderReference(id,id,false,true,true));
        Assert.False(Rules.VerifiedShoulderReference(id,"D1@立壁@模型",false,true,true));
        Assert.False(Rules.VerifiedShoulderReference(id,id,false,true,false));
        Assert.False(Rules.VerifiedShoulderReference(id,id,true,true,true));
        Assert.False(Rules.VerifiedShoulderReference(id,id,false,false,true));
        Assert.False(Rules.VerifiedShoulderReference("","",false,true,true));
    }

    [Fact]
    public void CenteredBossUsesContinuousShouldersWithoutBridgingNotches()
    {
        const double tol=Rules.StationTolerance;
        Assert.True(Rules.CenteredFeatureSpan(0,.080,.015,.065,tol));
        Assert.False(Rules.CenteredFeatureSpan(0,.080,.015,.064,tol));
        var shoulders=new[]{(.015,.002),(.080,.078),(.002,0d),(.065,.078),(.002,.004)};
        Assert.True(Rules.ContinuousShoulder(0,.015,tol,shoulders));
        Assert.True(Rules.ContinuousShoulder(.080,.065,tol,shoulders));
        Assert.True(Rules.ContinuousShoulder(.015,0,tol,new[]{(0d,.015)}));
        Assert.False(Rules.ContinuousShoulder(.015,0,tol,new[]{(0d,.002),(.003,.015)}));
        Assert.False(Rules.ContinuousShoulder(0,.015,tol,new[]{(0d,.080)}));
        Assert.False(Rules.ContinuousShoulder(.080,.065,tol,new[]{(.065,.078)}));
    }

    [Fact]
    public void OnlySameNativeOrdinateRailOutsideTheTextBandUsesTemplateGap()
    {
        bool Clear(string group,double tip,double end)=>Rules.NativeOrdinateRail("a",group,.01,tip,.005,end,.0105,.015);
        Assert.True(Clear("a",.01,.01));
        Assert.False(Clear("a",.01,.0102));
        Assert.False(Clear("a",.01,.011));
        Assert.False(Clear("b",.01,.01));
        Assert.False(Clear("a",.012,.01));
        Assert.False(Rules.NativeOrdinateRail(null,null,.01,.01,.01,.01,.013,.018));
        Assert.False(Rules.NativeOrdinateRail("a","a",.01,.01,.01,.01,.009,.012));
        Assert.True(Rules.NativeOrdinateRail("a","a",.01,.01,.016,.01,.003,.009));
    }

    [Fact]
    public void OnlyTheMatchingMouthMayReceiveAProjectedDiameterTolerance()
    {
        double[] Ring(double z)=>new[]{.01,.02,z,0,0,1,.01};
        Assert.True(Rules.ToleranceRimMatches(true,true,true,Ring(.01),Ring(.01)));
        Assert.False(Rules.ToleranceRimMatches(true,false,false,Ring(.01),Ring(.01)));
        Assert.False(Rules.ToleranceRimMatches(false,true,true,Ring(.01),Ring(.006)));
        Assert.False(Rules.ToleranceRimMatches(true,true,false,Ring(.01),null));
    }

    [Fact]
    public void ClippedConeNeedsFullLegBeforeAnyPointSelection()
    {
        Assert.False(Rules.CanPickClippedCone(true,.001,.001,Math.PI/4,.001));
        Assert.False(Rules.CanPickClippedCone(false,.0005,.0005,Math.PI/4,.001));
        Assert.True(Rules.CanPickClippedCone(false,.001,.001,Math.PI/4,.001));
        Assert.False(Rules.CanPickClippedCone(false,.001,double.NaN,Math.PI/4,.001));
    }

    [Fact]
    public void ConeLegRequiresMatchingConfiguredSizeAndSlope()
    {
        Assert.True(Rules.ConeLegMatches(.0002,.0002,Math.PI/4,.0002));
        Assert.False(Rules.ConeLegMatches(.0002,.0002,Math.PI/4,.002));
        Assert.False(Rules.ConeLegMatches(.0002,.0003,Math.PI/4,.0002));
        Assert.True(Rules.ConeLegMatches(.003*Math.Tan(Math.PI/9),.003,Math.PI/9,.003));
        Assert.False(Rules.ConeLegMatches(double.NaN,.003,Math.PI/9,.003));
    }

    [Fact]
    public void TrimmedChamferRequiresTruePlaneAndFullConfiguredLeg()
    {
        Assert.True(Rules.TrimmedChamfer(.005,.005,0,.008));
        Assert.False(Rules.TrimmedChamfer(.005,.005,.001,.008));
        Assert.False(Rules.TrimmedChamfer(.005,.004,0,.008));
        Assert.False(Rules.TrimmedChamfer(.009,.009,0,.008));
    }

    [Fact]
    public void NearbyOrdinateStationsRespectPaperScaleIncludingZero()
    {
        var row=new[]{0d,.04,.040407,.09};
        Assert.True(Rules.NeedsStationJog(.04,row,.5,.008));
        Assert.False(Rules.NeedsStationJog(.09,row,.5,.008));
        Assert.True(Rules.NeedsStationJog(.09,row,.1,.008));
        Assert.True(Rules.NeedsStationJog(.09,row,0,.008));
    }

    [Theory]
    [InlineData(" M30 ",true)]
    [InlineData("M30 通孔",false)]
    [InlineData("M30 深90",false)]
    [InlineData("M30×1.5",false)]
    [InlineData("2-M30",false)]
    [InlineData("M3",false)]
    public void OnlyBareThreadCanUseItsOwnSectionDepth(string text,bool allowed)
    {
        Assert.Equal(allowed,Rules.CanUseThreadSection(text,"M30",.011,Rules.TapExtent.Depth));
        Assert.False(Rules.CanUseThreadSection(text,"M30",0,Rules.TapExtent.Depth));
        Assert.False(Rules.CanUseThreadSection(text,"M30",.011,Rules.TapExtent.Through));
    }

    [Fact]
    public void DenseOrdinatesRequireRoomAndActualNumericReadings()
    {
        Assert.True(Rules.NeedOrdinatePage(62,.300,.255,.42,.297));
        Assert.False(Rules.NeedOrdinatePage(8,.300,.255,.42,.297));
        Assert.False(Rules.NeedOrdinatePage(62,.300,.400,.42,.297));
        Assert.True(Rules.SuspectLinearText("4",.040));
        Assert.False(Rules.SuspectLinearText("40",.0404));
        Assert.False(Rules.SuspectLinearText("40,1",.0401));
        Assert.False(Rules.SuspectLinearText("2×Ø4",.008));
        Assert.True(Rules.SameStationReading(.045,.045));
        Assert.False(Rules.SameStationReading(.045,.005));
        Assert.False(Rules.SameStationReading(.5,.005));
        Assert.False(Rules.SameStationReading(.045,-.045));
        Assert.False(Rules.SameStationReading(.045,double.NaN));
        Assert.True(Rules.OrdinateReference(.12,.129,.2,new[]{.12,.129}));
        Assert.False(Rules.OrdinateReference(.12,.129,.2,new[]{.12,.134}));
        Assert.Null(Rules.OrdinateReference(.12,.129,.2,new[]{.12}));
        var row=new[]{.12,.129,.134};
        Assert.True(Rules.OrdinateReference(.12,.12,.2,row,row,.12));
        Assert.False(Rules.OrdinateReference(.12,.12,.2,row,row,.129));
        Assert.False(Rules.OrdinateReference(.12,.12,.2,new[]{.12,.15},row,.12));
        Assert.Null(Rules.OrdinateReference(.12,.12,.2,new[]{.129},row,.12));
        Assert.False(Rules.OrdinateReference(.12,.129,.2,new[]{.12,.134},row));
        Assert.Null(Rules.OrdinateReference(.12,.129,.2,row,row));
        Assert.Equal(.111765,Rules.OrdinateDisplay(" 111,765 "),8);
        Assert.True(double.IsNaN(Rules.OrdinateDisplay("Ø5")));
        Assert.True(double.IsNaN(Rules.OrdinateDisplay("")));
    }

    [Fact]
    public void ThreadLimitAndVariableMustAgreeWithTemplate()
    {
        Assert.Equal(Rules.TapExtent.Depth,Rules.ThreadLimit(true,true,true,.012,.012));
        Assert.Equal(Rules.TapExtent.Through,Rules.ThreadLimit(false,true,true,.012,.012));
        var tap=new Rules.NativeHole(6,.0042,Rules.ThroughLabel,"M5");
        var prefix="<NUM_INST> x <hw-fstsze>深<hw-threaddepth>";
        var file=new[]{"TAP-THRU(tt)=<hw-fstsze> 通孔"};
        Assert.Equal("<NUM_INST> x <hw-fstsze> 通孔",Rules.ThroughTapDefinition(prefix,tap,file));
        Assert.Equal(prefix,Rules.ThroughTapDefinition(prefix,tap,System.Array.Empty<string>()));
        Assert.Equal(prefix+" 特殊",Rules.ThroughTapDefinition(prefix+" 特殊",tap,file));
    }

    [Fact]
    public void VerifyOrdinateProjectionAndSeparateNearbyStations()
    {
        Assert.Equal("D9@草图2",Rules.OrdinateKey("D9@草图2@工程图15.SLDDRW"));
        Assert.Equal("D9@草图2@A.SLDPRT",Rules.OrdinateKey("D9@草图2@A.SLDPRT"));
        Assert.True(Rules.CompleteOrdinateAxis(new[]{.040,.040,.041},new[]{.041,.04}));
        Assert.False(Rules.CompleteOrdinateAxis(new[]{.040,.0400015},new[]{.0400008}));
        Assert.False(Rules.CompleteOrdinateAxis(new[]{.04},new[]{.04,.043}));
        Assert.False(Rules.CompleteOrdinateAxis(new[]{.04},new[]{double.NaN}));
    }

    [Fact]
    public void CrossHoleRequiresNativeSizeAndExactTermination()
    {
        var thread=new Rules.NativeHole(1,.0025,Rules.TapToIntersection,"M3");
        var old="<hw-fstsze>深<hw-threaddepth>";
        var formats=new[]{"TAP-DRILLTHRU(ct)="+old};
        Assert.Equal("<hw-fstsze> 攻至相交孔",Rules.IntersectionTapDefinition(old,thread,formats));
        Assert.Equal(old,Rules.IntersectionTapDefinition(old,thread,System.Array.Empty<string>()));
        Assert.Empty(thread.Conflict("M3 攻至相交孔"));
        Assert.NotEmpty(thread.Conflict("M3深10"));
        Assert.NotEmpty(thread.Conflict("M3 通孔"));
        Assert.NotEmpty(thread.Conflict("M3 攻至相交孔 深10"));
        Assert.NotEmpty(thread.Conflict("M4 攻至相交孔"));
    }

    [Fact]
    public void DenseOverviewKeepsOnePairPerAvailableRail()
    {
        var sites=new[]{.01,.03,.05,.07,.09,.11,.13,.15};
        Assert.Equal(Rules.ChainPair,Rules.MainStations(sites,i=>0,separateOrdinates:true).Length);
        Assert.True(Rules.MainStations(sites,i=>0,fillRail:true).Length>Rules.ChainPair);
    }

    [Fact]
    public void SupplementaryStationsPreferClearTextThenFewestCrossingsThenShortestRoute()
    {
        Assert.Equal(new[]{-1,1},Rules.ProfileRailOrder(new[]{(1,1,0,.01),(-1,0,2,.10)}));
        Assert.Equal(new[]{-1,1},Rules.ProfileRailOrder(new[]{(1,0,3,.01),(-1,0,2,.10)}));
        Assert.Equal(new[]{1,-1},Rules.ProfileRailOrder(new[]{(-1,0,0,.10),(1,0,0,.01)}));
    }

    [Fact]
    public void CoordinatePageCarriesForwardOccupiedSpaceForConsecutiveCloseReadings()
    {
        var row=new[]{(.001,.01),(.002,.01),(.003,.01),(.004,.01),(.008,.01),(.013,.01)};
        Assert.Equal(-1,Rules.SplitReadings(row,.02).Last());
        Assert.Equal(new[]{-1,1,-1,1,-1,1},Rules.SplitReadings(row,.02,packed:true));
        Assert.Equal(row.Length,Rules.PerimeterSides(row,.02,packed:true).Length);
    }

    [Fact]
    public void StalePopupRequiresConfirmedNonInteractiveContext()
    {
        Assert.True(Rules.PreviousPopupGone(true,true,true,false,true));
        Assert.False(Rules.PreviousPopupGone(false,true,true,false,true));
        Assert.False(Rules.PreviousPopupGone(true,false,true,false,true));
        Assert.False(Rules.PreviousPopupGone(true,true,false,false,true));
        Assert.False(Rules.PreviousPopupGone(true,true,true,true,true));
        Assert.False(Rules.PreviousPopupGone(true,true,true,false,false));
    }

    [Fact]
    public void OutlineReadingNeverEnablesAnExternalLock()
    {
        Assert.True(Rules.CanReadOutlineWithoutUnlock(true,true,true));
        Assert.False(Rules.CanReadOutlineWithoutUnlock(true,false,true));
        Assert.False(Rules.CanReadOutlineWithoutUnlock(true,true,false));
        Assert.False(Rules.CanReadOutlineWithoutUnlock(false,true,true));
    }

    [Fact]
    public void DraftCancellationDuringHostReadDoesNotEnterOrChangeTheHost()
    {
        using var cancel=new CancellationTokenSource();
        Assert.Throws<OperationCanceledException>(()=>Rules.RunDraftSequence(
            ()=>{cancel.Cancel();return false;}, _=>throw new InvalidOperationException(),
            cancel.Token,()=>true));
    }

    [Fact]
    public void CompleteChamfersPrecedeAngledPointSelections()
    {
        Assert.False(Rules.DeferChamferPick(Math.PI/4));
        Assert.False(Rules.DeferChamferPick(double.NaN));
        Assert.True(Rules.DeferChamferPick(Math.PI/12));
        Assert.True(Rules.DeferChamferPick(Math.PI/6));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(-1)]
    public void ConeProjectionUsesBothRingsAndActiveScale(int side)
    {
        var p=new[]{0.05,0.1,0.0};
        var q=new[]{0.052,0.1,0.0};
        Assert.True(Rules.ConeSideProjection(p,q,.003,.004,2,side,1e-6,out var a,out var b));
        Assert.Equal(.051,(a[0]+b[0])/2,9);
        Assert.Equal(.1+side*.007,(a[1]+b[1])/2,9);
        Assert.False(Rules.ConeSideProjection(p,p,.003,.004,2,side,1e-6,out _,out _));
        q[2]=.001;
        Assert.False(Rules.ConeSideProjection(p,q,.003,.004,2,side,1e-6,out _,out _));
        q[2]=0;
        Assert.False(Rules.ConeSideProjection(p,q,.003,double.NaN,2,side,1e-6,out _,out _));
    }

    [Fact]
    public void DenseVerticalChainUsesBothSidesEvenWithMostHolesNearRight()
    {
        var points=Enumerable.Range(1,41).Select(i=>(i*.0025,.070)).ToArray();
        var sides=Rules.BalancedVerticalSides(points,.05,.105);
        Assert.InRange(sides.Count(s=>s<0),20,21);
        Assert.InRange(sides.Count(s=>s>0),20,21);
        Assert.False(Rules.RailOverloaded(3,.001));
        Assert.False(Rules.RailOverloaded(10,.1));
        Assert.True(Rules.RailOverloaded(41,.105));
    }

    [Fact]
    public void PolylineIndexRejectsTruncationAndPreservesCurveSlots()
    {
        var data=new double[26];
        data[0]=1; data[1]=2; data[19]=2;
        Assert.Equal(new[]{-1,20},Rules.StraightSegments(data,2));
        Assert.Null(Rules.StraightSegments(data,1));
        Assert.Null(Rules.StraightSegments(data.Take(25).ToArray(),2));
        data[19]=double.NaN;
        Assert.Null(Rules.StraightSegments(data,2));
        var a=new[]{.01,.02}; var b=new[]{.011,.021};
        Assert.True(Rules.SameSegment(a,b,b,a,1e-6));
        Assert.False(Rules.SameSegment(a,b,b,new[]{.01,.024},1e-6));
    }

    [Fact]
    public void FailedNativePickPreventsAnotherProjectionAndKeepsPrimaryError()
    {
        Assert.True(Rules.AllowConePick(Math.PI/4,false,false));
        Assert.False(Rules.AllowConePick(Math.PI/4,false,true));
        Assert.False(Rules.AllowConePick(Math.PI/4,true,false));
        Assert.False(Rules.AllowConePick(Math.PI/12,false,false));
        var cause=new InvalidOperationException("原始错误");
        Assert.Same(cause,Assert.Throws<InvalidOperationException>(()=>
            Rules.RunDraftSequence<int>(()=>false,active=>{if(!active) throw new Exception("清理失败");},
                default,()=>throw cause)));
    }

    [Fact]
    public void EveryDecisionHasOneEntry()
    {
        var expected=new[]{('D',57,80),('Z',53,62),('H',7,18),('Q',1,10),('D',81,193),('C',1,42),('D',194,263),('H',28,87),('Q',11,46)}
            .SelectMany(g=>Enumerable.Range(g.Item2,g.Item3-g.Item2+1).Select(i=>$"{g.Item1}{i:00}"))
            .SelectMany(code => code == "D130" ? new[] { "D130", "D130a", "D130b", "D130c", "D130d", "D130e", "D130f" } : new[] { code });
        Assert.Equal(expected,Rules.DrawingReviewRules.Select(s=>s.Split(' ')[0]));
    }

    [Theory]
    [InlineData(null,true)]
    [InlineData("  ",true)]
    [InlineData(@"C:\标准\指定.sldstd",false)]
    public void InheritanceDoesNotDependOnTemplateFilename(string? standard,bool inherit) =>
        Assert.Equal(inherit,Rules.InheritDraftStyle(standard));

    [Fact]
    public void SharedSlotNeedsBothEndsAndCorrectDepthPlane()
    {
        static double[] Rim(double x,double y,double z)=>new[]{x,y,z,0,0,1,.0045};
        var a=Rim(0,0,0);
        var b=Rim(0,.016,0);
        var exit=Rim(0,0,.015);
        Assert.True(Rules.SameSlotEnds(a,b,exit,b,a));
        Assert.True(Rules.SameSlotEnds(a,b,exit,Rim(0,.016,.015),exit));
        Assert.False(Rules.SameSlotEnds(a,b,exit,Rim(0,.016,.012),Rim(0,0,.012)));
        Assert.False(Rules.SameSlotEnds(a,b,exit,exit,Rim(0,.012,.015)));
        Assert.False(Rules.SameSlotEnds(a,b,exit,Rim(.02,0,0),Rim(.02,.016,0)));
    }

    [Theory]
    [InlineData(true,true,.005,true)]
    [InlineData(true,true,0,false)]
    [InlineData(false,true,.015,false)]
    [InlineData(true,false,.015,false)]
    public void BothWitnessesMustReachSharedWalls(bool first,bool last,double span,bool expected) =>
        Assert.Equal(expected,Rules.SupportsBoreWalls(first,last,span,.0001));

    [Fact]
    public void TextPaddingCountedOnlyOnce()
    {
        Assert.Equal(.002,Rules.TextGap(true)+2*Rules.TextClearance,8);
        Assert.Equal(.005,Rules.TextGap(false)+2*Rules.TextClearance,8);
        Assert.Equal(.0015,Rules.LeaderTextClearance);
    }

    [Theory]
    [InlineData(0,false,false,.40,.90)]
    [InlineData(2,false,false,.40,.90)]
    [InlineData(4,false,false,.40,.90)]
    [InlineData(4,true,false,.40,.60)]
    [InlineData(4,false,true,.40,.70)]
    public void BalancedReferenceTargets(int band,bool plate,bool slender,double lo,double hi) =>
        Assert.Equal((lo,hi),Rules.ReferenceRange(band,plate,slender));

    [Theory]
    [InlineData("ProfileFeature",true,false,false,true)]
    [InlineData("3DProfileFeature",true,false,false,true)]
    [InlineData("Boss",false,true,false,false)]
    [InlineData("HoleWzd",true,false,true,false)]
    [InlineData(null,true,false,false,false)]
    public void OnlyModelSketchReferencesAreExcluded(string? owner,bool sketch,bool solid,bool native,bool expected)
        =>Assert.Equal(expected,Rules.SketchSource(owner,sketch,solid,native));

    [Fact]
    public void ShaftProfileAndRoundEndedPlateUseDifferentEvidence()
    {
        Assert.True(Rules.TangentEnd(Math.PI,0,.006,.025,0));
        Assert.False(Rules.TangentEnd(Math.PI,.003,.006,.025,0));
        Assert.False(Rules.TangentEnd(Math.PI*2,0,.006,.025,0));
        Assert.True(Rules.FullCylinderAxis(.01,.12,.008,.122,.05,.05,.05,.00001));
        Assert.False(Rules.FullCylinderAxis(.01,.12,.01,.095,.05,.05,.05,.00001));
        Assert.False(Rules.MeasuredExtremes(.02,.039,.019,.044,1));
    }

    [Fact]
    public void BothShouldersRequireOneCommonPilot()
    {
        Assert.True(Rules.CompletePairedSection(true,true,true));
        Assert.False(Rules.CompletePairedSection(true,false,true));
        Assert.False(Rules.CompletePairedSection(false,true,true));
        Assert.False(Rules.CompletePairedSection(true,true,false));
        Assert.True(Rules.RequireBoreSection(true,true,false,true));
    }

    [Fact]
    public void OuterCornerLeaderMustApproachFromExterior()
    {
        var n=Rules.ChamferNormal(.002,-.002,-.04,-.01);
        Assert.True(Rules.NormalChamferPath(n.X,n.Y,new[]{.01,.02,0d,.02,.03,0d}));
        Assert.False(Rules.NormalChamferPath(n.X,n.Y,new[]{.03,.04,0d,.02,.03,0d}));
    }
}
