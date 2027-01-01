using Rules = Upton.Pdm.SolidWorks.Drawing.DrawingAnnotationRules;

namespace Upton.Pdm.Domain.Tests;

public class DrawingProjectionFamilyTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SplitHoleTableUsesEveryPhysicalDataRowOnce(bool bottom)
    {
        var physical=bottom ? new[]{(0,13),(14,49),(50,69)} : new[]{(0,14),(15,50),(51,69)};
        var ranges=physical.Select(p=>Rules.HoleDataRange(70,bottom,p.Item1,p.Item2)).ToArray();
        Assert.Equal(new[]{(1,14),(15,50),(51,69)},ranges);
        Assert.True(Rules.CoversRows(69,ranges));
        Assert.Equal(bottom?69:0,Rules.PhysicalHoleRow(70,bottom,0));
        var data=Enumerable.Range(1,69).Select(i=>Rules.PhysicalHoleRow(70,bottom,i)).ToArray();
        Assert.Equal(Enumerable.Range(bottom?0:1,69).ToArray(),data);
        Assert.Equal((-1,-1),Rules.HoleDataRange(70,bottom,0,70));
        Assert.False(Rules.CoversRows(69,[(1,14),(16,50),(51,69)]));
        Assert.False(Rules.CoversRows(69,[(1,14),(14,50),(51,69)]));
    }

    [Fact]
    public void PrintedHoleNumbersRequireUniqueCorrespondenceNotJustMatchingCounts()
    {
        var tags=Enumerable.Range(1,69).Select(i=>i.ToString()).ToArray();
        var printed=tags.ToHashSet();
        var notes=tags.Select(t=>Rules.HoleTagKey(" \u200B"+t+"\uFEFF ")).ToArray();
        Assert.True(Rules.CompleteCoordinateInventory(69,70,70,printed,notes));
        Assert.False(Rules.CompleteCoordinateInventory(69,70,70,printed,notes[..68]));
        notes[68]=notes[0];
        Assert.False(Rules.CompleteCoordinateInventory(69,70,70,printed,notes));
        Assert.NotEqual(Rules.HoleTagKey("01"),Rules.HoleTagKey("1"));
    }

    [Fact]
    public void OnlyConfirmedOverflowCanAppendOneLastSheetWithoutAlteringAnyTemplateSheet()
    {
        string[] original=["首页","加工详图"];
        string[] withTable=["首页","加工详图","孔表"];
        Assert.True(Rules.CanAppendHoleSheet(original,true,false));
        Assert.False(Rules.CanAppendHoleSheet(original,false,false));
        Assert.False(Rules.CanAppendHoleSheet(original,true,true));
        Assert.False(Rules.CanAppendHoleSheet(withTable,true,false));
        Assert.True(Rules.OutputSheetsMatch(original,original,false));
        Assert.True(Rules.OutputSheetsMatch(original,withTable,true));
        Assert.False(Rules.OutputSheetsMatch(original,withTable,false));
        Assert.False(Rules.OutputSheetsMatch(original,["首页","孔表","加工详图"],true));
        Assert.False(Rules.OutputSheetsMatch(original,["首页","加工详图","孔表","孔表2"],true));
        Assert.False(Rules.OutputSheetsMatch(original,original,true));
        Assert.True(Rules.OutputSheetsMatch(withTable,withTable,false));
        Assert.Equal("孔位及规格见第 3 页孔表",Rules.HolePageIndex(withTable.Length));
    }

    [Fact]
    public void CoordinatePairsAndOpeningGeometryMustMatchBeforeCreditingTheSourceView()
    {
        double[] first=[.02,.03,0,0,0,1,.004];
        double[] second=[.06,.04,0,0,0,1,.004];
        double[] sameCenterReverseFace=[.02,.03,.01,0,0,-1,.004];
        double[] anotherDiameter=[.02,.03,0,0,0,1,.006];
        var map=Rules.MatchTableRows([(.06,.04),(.02,.03),(.03,.02)],[(.02,.03),(.06,.04)]);
        Assert.Equal(new[]{1,0},map);
        var other=new[]{second,first,anotherDiameter};
        Assert.True(Rules.CorrespondingOpenings([first,second],map.Select(i=>other[i]).ToArray()));
        Assert.False(Rules.CorrespondingOpenings([first],[sameCenterReverseFace]));
        Assert.False(Rules.CorrespondingOpenings([first],[anotherDiameter]));
        Assert.False(Rules.CorrespondingOpenings([first,second],[first]));
        Assert.False(Rules.CorrespondingOpenings([],[]));
    }

    [Fact]
    public void WholeTableFitsBelowTheHeaderOnlyWhenEveryWrappedRowIsIncluded()
    {
        var sum=new double[71];
        sum[1]=.006;
        for(int r=1;r<=69;r++) sum[r+1]=sum[r]+(r%10==0?.010:.005);
        var empty=Array.Empty<(double,double,double,double)>();
        var plan=Rules.PlanTableColumns((0,0,.145,.20),empty,.070,sum);
        Assert.Equal(2,plan.Length);
        Assert.True(Rules.CoversRows(69,plan.Select(c=>(c.First,c.Last)).ToArray()));
        Assert.Equal(sum[70]+sum[1],plan.Sum(c=>c.Height),8);
        Assert.All(plan,c=>Assert.True(c.Height<=.20+1e-9));
        Assert.Empty(Rules.PlanTableColumns((0,0,.145,.19),empty,.070,sum));
        Assert.Empty(Rules.PlanTableColumns((0,0,.145,.20),empty,.070,sum,new[]{45,69}));
        Assert.Equal(2,Rules.PlanTableColumns((0,0,.145,.20),empty,.070,sum,new[]{35,69}).Length);
    }

    [Fact]
    public void SamePagePlannerCombinesShortSideColumnsAndProtectsReservedAreas()
    {
        var blocks=new[]{(0d,0d,.05,.054),(.108,0d,.16,.054)};
        var sum=Enumerable.Range(0,40).Select(i=>i*.006).ToArray();
        var plan=Rules.PlanTableColumns((0,0,.16,.12),blocks,.05,sum);
        Assert.Equal(3,plan.Length);
        Assert.True(Rules.CoversRows(38,plan.Select(c=>(c.First,c.Last)).ToArray()));
        Assert.True(plan[0].Top-plan[0].Height>=.054-1e-9);
        Assert.True(plan[2].Top-plan[2].Height>=.054-1e-9);
        Assert.True(plan[1].Left>=plan[0].Left+.05+Rules.CoordinateGap-1e-9);
        Assert.Empty(Rules.PlanTableColumns((0,0,.16,.12),blocks,.053,sum));
    }

    [Fact]
    public void OnlyProvenOrdinaryMarksCanBeOmittedFromTheAutomaticPass()
    {
        Assert.Equal(.0025,Rules.HoleTableMinimumText);
        Assert.Equal(4,Rules.PlannedModelMask(1,4,true,false));
        Assert.Equal(5,Rules.PlannedModelMask(1,4,true,null));
        Assert.Equal(5,Rules.PlannedModelMask(1,4,true,true));
        Assert.Equal(1,Rules.PlannedModelMask(1,4,false,false));
        Assert.Equal(1,Rules.PlannedModelMask(1,4,false,null));
    }

    [Fact]
    public void NewHoleTableRaisesOnlyInsufficientCoordinatePrecision()
    {
        var simple=new[]{(.02448,.04011)};
        Assert.Equal(2,Rules.NewTableDigits(2,simple));
        Assert.Equal(3,Rules.NewTableDigits(2,simple.Append((.024477,.04011)).ToArray()));
        Assert.Equal(3,Rules.NewTableDigits(2,simple.Append((.02448,.040407)).ToArray()));
        Assert.Equal(4,Rules.NewTableDigits(4,simple));
        Assert.Equal(5,Rules.NewTableDigits(5,new[]{(.024477,.040407)}));
    }

    [Fact]
    public void HoleTableMustDisplayTheRequiredValueEvenWhenNativePrecisionWasSet()
    {
        Assert.True(Rules.TableCoordinateMatches(.04040690,.040407,3));
        Assert.True(Rules.TableCoordinateMatches(-.04040690,-.040407,3));
        Assert.True(Rules.TableCoordinateMatches(.02448,.02448,2));
        Assert.False(Rules.TableCoordinateMatches(.0404091,.04041,3));
        Assert.False(Rules.TableCoordinateMatches(-.040407,.040407,3));
        Assert.False(Rules.TableCoordinateMatches(.040407,.040407,1));
    }

    [Fact]
    public void VerifiedTableReplacesOnlyAnUnsharedOrdinaryStationOnItsOwnDatum()
    {
        Assert.True(Rules.TableReplacesStation(.042,.01,.01,.042,1,true,false,false));
        Assert.False(Rules.TableReplacesStation(.042,.01,.02,.042,1,true,false,false));
        Assert.False(Rules.TableReplacesStation(.042,.01,.01,.042,1,false,false,false));
        Assert.False(Rules.TableReplacesStation(.042,.01,.01,.042,1,true,true,false));
        Assert.False(Rules.TableReplacesStation(.042,.01,.01,.042,1,true,false,true));
        Assert.False(Rules.TableReplacesStation(.01,.01,.01,.01,1,true,false,false));
    }

    [Fact]
    public void FaceTableUsesBothStrictThresholdsUnlessExplicitlySelected()
    {
        var front=new object();
        var back=new object();
        var twenty=Enumerable.Repeat(front,20).ToArray();
        var twentyOne=twenty.Append(front).ToArray();
        Assert.Empty(Rules.WholeFaceRows(twenty,"自动",_=>21));
        Assert.Empty(Rules.WholeFaceRows(twenty.Append(back).ToArray(),"自动",_=>21));
        Assert.Empty(Rules.WholeFaceRows(twentyOne,"自动",_=>20));
        Assert.Equal(Enumerable.Range(0,21),Rules.WholeFaceRows(twentyOne,"自动",_=>21));
        Assert.Empty(Rules.WholeFaceRows(twentyOne,"尺寸链",_=>throw new InvalidOperationException()));
        Assert.Equal(Enumerable.Range(0,19),Rules.WholeFaceRows(twenty.Take(19).ToArray(),"孔表",_=>throw new InvalidOperationException()));
        Assert.Empty(Rules.WholeFaceRows(new object[30],"自动",_=>21));
    }

    [Fact]
    public void SameSheetHoleTableAccountsForTheRepeatedHeaderAndWrappedSpecifications()
    {
        var heights=new[]{0d,.005,.009,.017,.021,.025};
        Assert.Equal(2,Rules.LastTableRow(heights,1,.017));
        Assert.Equal(4,Rules.LastTableRow(heights,3,.013));
        Assert.True(Rules.LastTableRow(heights,2,.012)<2);
        Assert.True(Rules.CoversRows(4,new[]{(0,2),(3,4)}));
        Assert.False(Rules.CoversRows(4,new[]{(0,2),(2,4)}));
        Assert.False(Rules.CoversRows(4,new[]{(0,2),(4,4)}));
    }

    [Fact]
    public void DatumRequiresRealScaledRimAndMirrorsModelStation()
    {
        Assert.False(Rules.DatumEdge(.0000005,.0000005,0,.1,.2));
        Assert.True(Rules.DatumEdge(0,0,0,.1,.2));
        var frame=new[]{1d,0,0,0,1,0,0,0,1,.1,.2,0,.5};
        var refs=new Rules.DatumSet();
        Assert.True(refs.Remember(frame,true,.12,"主视图"));
        frame[0]=-1;
        frame[8]=-1;
        frame[9]=.4;
        frame[12]=2;
        Assert.True(refs.TryProject(frame,true,out var at,out _));
        Assert.Equal(.32,at,9);
        Assert.False(refs.Remember(frame,true,.40,"翻转投影"));
    }

    [Fact]
    public void ProtectedSpansAndConfirmedSymmetryStayDirect()
    {
        Assert.True(Rules.KeepDirectSpan(-.015,.015,0,1,true,false));
        Assert.False(Rules.KeepDirectSpan(-.015,.015,0,1,false,false));
        Assert.False(Rules.KeepDirectSpan(-.015,.016,0,1,true,false));
        Assert.True(Rules.KeepDirectSpan(-.015,.016,0,1,false,true));
    }

    [Fact]
    public void ProfileWidthRequiresBothBoundariesFromSameOrigin()
    {
        var split=new[]{(.01,.02),(.05,.03)};
        Assert.False(Rules.SameDatumCoverage(.02,.03,null,split,.2));
        Assert.True(Rules.SameDatumCoverage(.01,.02,.01,split,.2));
        Assert.False(Rules.SameDatumCoverage(.02,.03,.05,split.Append((.01,.03)),.2));
        Assert.True(Rules.SameDatumCoverage(.02,.03,.01,split.Append((.01,.03)),.2));
    }

    [Fact]
    public void ChainCountsOnlyDistinctNonzeroLocationsAndExcludesOverallAtScale()
    {
        var stations=new[]{0d,.01,.01+.4e-6,.02,.03,.04,.05,.06,.07,.08};
        var count=Rules.CountLocations(stations,Rules.StationTolerance);
        Assert.Equal(8,count);
        Assert.False(Rules.PreferChain(count));
        Assert.True(Rules.PreferChain(Rules.CountLocations(stations.Append(-.01),Rules.StationTolerance)));
        Assert.False(Rules.LocationReading(.500,.100,.2));
        Assert.False(Rules.LocationReading(0,.100,.2));
        Assert.True(Rules.LocationReading(.470,.100,.2));
    }

    [Fact]
    public void ChainRoutingAllowsUnequalLoadsAndAvoidsAnObstructedSide()
    {
        var stations=Enumerable.Range(1,10).Select(i=>(i*.012,i<=7?.01:.09)).ToArray();
        var negative=stations.Select(p=>p.Item2).ToArray();
        var positive=stations.Select(p=>.1-p.Item2).ToArray();
        var plan=Rules.BalanceChainSides(stations,.05,.15,negative,positive);
        Assert.Equal(7,plan.Count(side=>side<0));
        negative[0]=double.PositiveInfinity;
        Assert.Equal(1,Rules.BalanceChainSides(stations,.05,.15,negative,positive)[0]);
    }

    [Fact]
    public void DenseTableIncludesOnlyAffectedRowsAtDrawingScale()
    {
        var holes=new[]{(.010,.012),(.0114,.022),(.0128,.032),(.110,.080),(.150,.120)};
        Assert.Equal(new[]{0,1,2},Rules.TableHoleIndices(holes,.5));
        Assert.Equal(new[]{0,1,2},Rules.TableHoleIndices(holes.Select(p=>(p.Item2,p.Item1)).ToArray(),.5));
        Assert.False(Rules.StationConflict(.0015,1));
        Assert.False(Rules.StationConflict(.0008,1,true));
        Assert.True(Rules.StationConflict(.00079,1,true));
        Assert.False(Rules.StationConflict(.0000004,.5));
        Assert.False(Rules.CloseHoleRun(new[]{.010,.010,.011},.5));
    }

    [Fact]
    public void PartialTablesNeedDistinctCoordinatePairsAndPreserveUnrelatedSides()
    {
        var holes=new[]{(.01,.04),(.02,.05),(.03,.06),(.04,.07)};
        Assert.Equal(new[]{2,0,1},Rules.MatchTableRows(holes,new[]{holes[2],holes[0],holes[1]}));
        Assert.Empty(Rules.MatchTableRows(holes,new[]{holes[0],holes[0]}));
        Assert.Empty(Rules.MatchTableRows(holes,new[]{(.01,.05)}));
        Assert.Empty(Rules.MatchTableRows(new[]{holes[1],holes[1]},new[]{holes[1]}));
        Assert.Equal(new[]{-1,1,-1},Rules.PreferNearSides(new[]{(.01,.01),(.011,.03),(.06,.07)},
            .025,1,new[]{1,1,-1}));
    }

    [Fact]
    public void SymmetricShouldersNeedBothContinuousSides()
    {
        var edges=new[]{(.000,.005),(.010,.005),(.040,.050)};
        Assert.True(Rules.CenteredFeatureSpan(0,.050,.010,.040,1e-6));
        Assert.True(Rules.ContinuousShoulder(0,.010,1e-6,edges));
        Assert.True(Rules.ContinuousShoulder(.050,.040,1e-6,edges));
        Assert.False(Rules.ContinuousShoulder(0,.010,1e-6,new[]{(.000,.004),(.005,.010)}));
    }

    [Fact]
    public void RealContourClarityPrecedesMainAndDetailCount()
    {
        Assert.False(Rules.PreferFirstProjection(1,2,true,false,50,2,false));
        Assert.True(Rules.PreferFirstProjection(2,2,true,false,2,50,false));
        Assert.True(Rules.PreferFirstProjection(2,2,false,false,5,5,true));
    }

    [Fact]
    public void ShortFeatureUsesTheNearSideOnlyWhenBothEndsAreNear()
    {
        Assert.Equal(-1,Rules.NearDetailSide(.001,.018));
        Assert.Equal(1,Rules.NearDetailSide(.018,.002));
        Assert.Equal(0,Rules.NearDetailSide(.018,.021));
        Assert.Equal(0,Rules.NearDetailSide(double.NaN,.002));
    }

    [Fact]
    public void DistributionTextCannotReplacePitchOrAngle()
    {
        Assert.Equal(2,Rules.DistributionCount(new[]{"4×⌀6.6 圆周均布 圆周均布"}));
        Assert.Equal(1,Rules.DistributionCount(new[]{"4×⌀6.6 圆周均布","⌀40","45°"}));
        Assert.False(Rules.RingLocation(true,false,true,true));
        Assert.False(Rules.RingLocation(true,true,false,true));
        Assert.False(Rules.RingLocation(false,true,true,true));
        Assert.True(Rules.RingLocation(true,true,true,true));
    }

    [Fact]
    public void ConcentricLeaderClearanceUsesTheActualArrowCountAndCentre()
    {
        var left=new Rules.DiameterRay(.12,.15,-.020,0,true);
        Assert.False(left.Crowds(new Rules.DiameterRay(.12,.15,.012,0,true)));
        Assert.True(left.Crowds(new Rules.DiameterRay(.12,.15,.012,0,false)));
        Assert.True(left.Crowds(new Rules.DiameterRay(.12,.15,-.012,0,true)));
        Assert.False(left.Crowds(new Rules.DiameterRay(.12,.15,0,.012,true)));
        Assert.False(left.Crowds(new Rules.DiameterRay(.14,.15,-.012,0,false)));
        Assert.True(left.SameSector(new Rules.DiameterRay(.12,.15,-.012,0,true)));
    }

    [Fact]
    public void MultipleViewsOfTheSameWallCountOnceAndDoNotJoinUnrelatedPlanes()
    {
        var edges=new[]{(1,10),(1,11),(2,10),(2,12),(3,13)};
        var sets=Rules.FilletGroups(edges,p=>p.Item1,p=>p.Item2).ToArray();
        Assert.Equal(2,sets.Length);
        Assert.Equal(3,sets[0].Select(p=>p.Item2).Distinct().Count());
        Assert.Single(sets[1]);
    }

    [Theory]
    [InlineData("3-",true)]
    [InlineData("3 × ",true)]
    [InlineData("3x",true)]
    [InlineData("13-",false)]
    [InlineData("3-精磨",false)]
    [InlineData("",false)]
    public void FilletQuantityMustBeCompleteAndPreserveSeparateRequirements(string prefix,bool valid)
    {
        Assert.Equal(valid,Rules.FilletCountMatches(prefix,3));
    }

    private static readonly double[] Front = {1,0,0,0,1,0,0,0,1,.16,.16,0,.5};

    [Fact]
    public void ChamferProjectionRequiresMatchingEdgesAndCompletePerimeter()
    {
        var front=new[]{(0d,2d,2d,0d),(63d,0d,65d,2d)};
        var edges=new[]{(0d,0d,65d,0d),(65d,0d,65d,10d),(65d,10d,0d,10d),(0d,10d,0d,0d),
            (2d,0d,2d,10d),(63d,10d,63d,0d)};
        bool Plain()=>Rules.RepeatedPlateOutline(edges,front,65,50,10,.01);
        Assert.True(Plain());
        edges[4]=(2,0,2,8);
        Assert.False(Plain());
        edges[4]=(4,0,4,10);
        Assert.False(Plain());
        edges[4]=(2,0,2,10);
        edges[0]=(0,0,63,0);
        Assert.False(Plain());
    }

    [Fact]
    public void PitchAngleMustStartOnTheDatumAndEndOnTheHoleRay()
    {
        var a=new[]{.12,.2};var b=new[]{.11,.21};
        Assert.True(Rules.PitchAngleArrows(a,b,.1,.2,Math.PI/4));
        Assert.True(Rules.PitchAngleArrows(b,a,.1,.2,Math.PI/4));
        Assert.False(Rules.PitchAngleArrows(a,new[]{.09,.19},.1,.2,Math.PI/4));
        Assert.False(Rules.PitchAngleArrows(a,b,.1,.2,Math.PI/3));
        Assert.False(Rules.PitchAngleArrows(a,b,.1,.19,Math.PI/4));
    }

    [Fact]
    public void CloseHoleCoordinatesUsePaperSpaceWithoutSacrificingPrecision()
    {
        var y=new[]{40d,40.111,40.34,40.407};
        var x=new[]{24.477,67.876,110.697,155d};
        var p=x.Select((u,i)=>(u/2000,y[i]/2000)).ToArray();
        Assert.True(Rules.TightHoleTable(p,.5));
        Assert.True(Rules.HasCrowdedHoleStations(p,.5));
        Assert.False(Rules.TightHoleTable(p.Select(r=>(r.Item1,.020)).ToArray(),.5));
        Assert.False(Rules.TightHoleTable(p.Select(r=>(r.Item1*50,r.Item2*50)).ToArray(),25));
        Assert.False(Rules.FitsTablePrecision(.040407));
        Assert.Equal(3,Rules.RequiredTableDigits(new[]{(.02447710,.04011136),(.11069667,.04040690)}));
        Assert.Equal(2,Rules.RequiredTableDigits(new[]{(.02448,.04011)}));
        Assert.False(Rules.CompleteHolePairs(p,p.Select(r=>(r.Item1,.020)).ToArray()));
        Assert.True(Rules.CompleteHolePairs(p,p.Reverse().ToArray()));
    }

    [Fact]
    public void NearPairsSplitAtActualStationAndKeepCommonDatum()
    {
        Assert.Equal(new[]{-1,1},Rules.NearStationSides(new[]{(.020,.002),(.0202,.055)},.03,.5));
        Assert.Equal(new[]{1,-1},Rules.NearStationSides(new[]{(.0202,.055),(.020,.002)},.03,.5));
        Assert.Equal(new[]{0,0},Rules.NearStationSides(new[]{(.020,.002),(.020,.055)},.03,.5));
        Assert.Equal(new[]{0,0},Rules.NearStationSides(new[]{(.020,.002),(.0215,.055)},.03,.5));
    }

    [Fact]
    public void SameThicknessNeedsTheSamePhysicalDirectionAndTwoPlanes()
    {
        var side=new[]{1d,0,0,0,1,0,0,0,1,.2,.1,0,.5};
        var top=new[]{0d,-1,0,1,0,0,0,0,1,.35,.25,0,1};
        Assert.True(Rules.MatchingOverall(side,top,true,false,.200,.214,.222,.250,1e-6));
        Assert.False(Rules.MatchingOverall(side,top,true,true,.200,.214,.222,.250,1e-6));
        Assert.False(Rules.MatchingOverall(side,top,true,false,.200,.214,.232,.260,1e-6));
    }

    [Fact]
    public void OnlyAmbiguousRepeatedRimsNeedNumbers()
    {
        Assert.False(Rules.NeedsRimMarks(1,4,.005,.005,1));
        Assert.False(Rules.NeedsRimMarks(4,2,.005,.010,1));
        Assert.True(Rules.NeedsRimMarks(4,2,.005,.005,1));
        Assert.All(Rules.GroupPositions(.10,.12,.006,.004,.0035,true,false),p=>
            Assert.True(Math.Abs(p.X-.10)>=.006 || Math.Abs(p.Y-.12)>=.006));
    }

    [Fact]
    public void SingleArrowThresholdCountsDistinctVisibleDiameters()
    {
        Assert.False(Rules.DenseCircularContours(new[]{.052,.052,.025,.025,double.NaN,0}));
        Assert.False(Rules.DenseCircularContours(new[]{.025,.025+Rules.StationTolerance/2,.052}));
        Assert.True(Rules.DenseCircularContours(new[]{.052,.025,.052,.020}));
        Assert.True(Rules.DenseCircularContours(new[]{.006,.025,.052,.020}));
    }

    [Fact]
    public void OppositeDiameterTextPositionsDoNotProveLeaderClearance()
    {
        Assert.False(Rules.SeparatedDiameterLeaders(16.519,-11.275,-20.09,16.508,.020,false));
        Assert.True(Rules.SeparatedDiameterLeaders(16.519,-11.275,-20.09,16.508,.020,true));
        Assert.False(Rules.SeparatedDiameterLeaders(16.519,-11.275,20.09,-16.508,.020,true));
        Assert.False(Rules.SeparateRays(16,-11.7,-21,15,.020));
        Assert.True(Rules.SeparateRays(6.145,19.033,-20.09,16.508,.020));
        Assert.False(Rules.SeparateRays(16.519,-11.275,-20.09,16.508,.020));
        Assert.False(Rules.SeparateRays(1,1,1,1,.020));
        Assert.True(Rules.SeparateRays(1,1,-1,1,.020));
        Assert.False(Rules.SeparateRays(0,0,1,0,.020));
    }

    [Fact]
    public void ApprovedProjectionRulesAreUniqueAndOrdered()
    {
        Assert.Equal(Enumerable.Range(1,52).Select(i=>$"F{i:00}"),Rules.ProjectionRules.Select(r=>r.Split(' ')[0]));
    }

    [Theory]
    [InlineData(-1,0, 1,1)]
    [InlineData( 1,0,-1,2)]
    [InlineData(0, 1,-2,0)]
    [InlineData(0,-1, 2,3)]
    public void StandardDirectionsFollowTheDrawingMethod(int x,int y,int ray,int order)
    {
        var n=new double[]{x,y,0};
        Assert.Equal(ray,Rules.ProjectionRay(Front,n,true));
        Assert.Equal(-ray,Rules.ProjectionRay(Front,n,false));
        Assert.Equal(order,Rules.DirectionPriority(Front,n));
        Assert.True(Rules.DirectionPriority(Front,new double[]{0,0,-1})>order);
    }

    [Fact]
    public void RotatedMainRequiresTheActualProjectionAndPhysicalDatum()
    {
        var top=new[]{1d,0,0,0,0,1,0,-1,0,.1567,.1807,0,.5};
        var bottom=new[]{1d,0,0,0,1,0,0,0,1,.1567,.237,0,.5};
        Assert.True(Rules.ProjectionMatches(top,bottom,true));
        Assert.False(Rules.ProjectionMatches(top,bottom,false));
        bottom[9]+=.001;
        Assert.False(Rules.ProjectionMatches(top,bottom,true));
        bottom[9]=top[9];
        bottom[12]=.25;
        Assert.False(Rules.ProjectionMatches(top,bottom,true));
        bottom[12]=.5;
        bottom[0]=-1;
        Assert.False(Rules.ProjectionMatches(top,bottom,true));
        Assert.False(Rules.ProjectionMatches(null,bottom,true));
    }

    [Fact]
    public void OnlyACompleteBlankFacePrefersTheOppositeDrilledEnd()
    {
        var part=new Rules.MainOrientation(new[]{.1,.08,.01});
        part.Select(.36,.2);
        var left=-part.Right;
        part.RecordEnd(-left,true,.8,2,9,false);
        Assert.False(part.NeedsEnd(-left));
        part.RecordEnd(-left,true,.8,2,9,true);
        part.RecordEnd(left,true,.8,1,4,false);
        Assert.False(part.PreferOpposite(left));
        part.RecordEnd(left,true,1,1,4,false);
        Assert.True(part.PreferOpposite(left));
        part.RecordEnd(left,true,.8,2,7,true);
        Assert.False(part.PreferOpposite(left));
        Assert.Equal(left,part.SideFace);
        Assert.Equal(part.Up,part.VerticalFace);
    }

    [Fact]
    public void OppositeViewsReserveLabelClearanceAlongsideTheTitle()
    {
        Assert.Equal(.133,Rules.TitleSafeColumn(.12,.21,.072,.009) ?? double.NaN,8);
        Assert.Equal(.16,Rules.TitleSafeColumn(.16,.21,.072,.009) ?? double.NaN,8);
        Assert.Null(Rules.TitleSafeColumn(.18,.21,.072,.009));
    }

    [Fact]
    public void ReverseProjectionKeepsUsableDimensionSpaceOnTheOtherSide()
    {
        Assert.Equal(.044,Rules.RetainProjectionGap(.155,.024,.247,.097,.022,.022,.044,-1),8);
        Assert.Equal(.03,Rules.RetainProjectionGap(.15,.03,.25,.10,.02,.022,.044,1),8);
        Assert.Equal(.022,Rules.RetainProjectionGap(.14,.07,.25,.10,.02,.022,.044,-1),8);
    }

    [Fact]
    public void SameScaleStaysInsideTheTwoOppositeProjectionBands()
    {
        Assert.Equal(.16,Rules.ReserveOpposite(.2,.04,.28,.12,.04,.02,1),8);
        Assert.Equal(.16,Rules.ReserveOpposite(.1,.04,.28,.12,.04,.02,-1),8);
        Assert.Equal(.19,Rules.ReserveOpposite(.19,.05,.27,.12,.04,.02,1));
        Assert.False(Rules.OnProjectionRay(1,-.04,0));
        Assert.False(Rules.OnProjectionRay(2,.02,.05));
        Assert.False(Rules.OnProjectionRay(0,0,0));
    }
}
