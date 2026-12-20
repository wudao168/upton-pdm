using Rules = Upton.Pdm.SolidWorks.Drawing.DrawingAnnotationRules;

namespace Upton.Pdm.Domain.Tests;

public sealed class HuPatternsTests
{
    [Fact]
    public void D228_D230_OnlyConnectedStationsAvoidClosingAContour()
    {
        var spans=new[]{(.01,.03),(.04,.03),(.05,.08)};
        Assert.True(Rules.ProfilePath(.01,.04,2,spans));
        Assert.False(Rules.ProfilePath(.01,.08,2,spans));
        Assert.False(Rules.ProfilePath(.01,.04001,2,spans));
    }

    [Fact]
    public void D231_SlopeRequiresLocationAndAnIndependentSpanOrBothEndpoints()
    {
        Assert.False(Rules.ProfileSlopeDefined(true,true,false,false,true,false,false));
        Assert.False(Rules.ProfileSlopeDefined(true,false,true,false,true,true,false));
        Assert.True(Rules.ProfileSlopeDefined(true,true,false,false,true,false,true));
        Assert.True(Rules.ProfileSlopeDefined(true,true,true,true,false,false,false));
    }

    [Fact]
    public void H80_OnlyControlledOverallCanReplaceSlotPitch()
    {
        var overall=new[]{.019};
        Assert.True(Rules.RequireSlotCenters(.009,.010,overall,false,false));
        Assert.False(Rules.RequireSlotCenters(.009,.010,overall,true,false));
        Assert.False(Rules.RequireSlotCenters(.009,.010,new[]{.010},false,false));
    }

    [Fact]
    public void H81_CenterRequiresSymmetryAndAxisOtherwiseUseOneEnd()
    {
        Assert.True(Rules.SlotCentered(.02,.04,.03,2,true,true));
        Assert.False(Rules.SlotCentered(.02,.04,.03,2,true,false));
        Assert.False(Rules.SlotCentered(.02,.04,.03,2,false,true));
        Assert.Equal(1,Rules.SlotDatumEnd(.04,.03,.01,.02,0,0));
    }

    [Fact]
    public void H82_H83_ReversingEndsKeepsDirectionButRotationAndDifferentPlanesDoNot()
    {
        double[] Rim(double x,double y,double z)=>new[]{x,y,z,0d,0d,1d,.003};
        var a=Rim(0,0,0);
        var b=Rim(.014,0,0);
        Assert.True(Rules.ParallelSlots(a,b,b,a));
        Assert.False(Rules.ParallelSlots(a,b,a,Rim(0,.014,0)));
        Assert.Equal(.007,Rules.SlotMiddle(a,b)![0]);
        Assert.Null(Rules.SlotMiddle(a,Rim(.014,0,.005)));
    }

    [Fact]
    public void HS01_ParallelRowsShareAZeroAndRetainCoincidentStationsOnBothSides()
    {
        var holes = new[] { (.01,.02),(.01,.04),(.03,.02),(.03,.04),(.06,.04) };
        Assert.Equal(new[] { -1,1,-1,1,1 },Rules.RowSides(holes));
        // 纵向镜像后每一个孔换侧，包括只在上排出现的末孔。
        Assert.Equal(new[] { 1,-1,1,-1,-1 },Rules.RowSides(holes.Select(p=>(p.Item1,-p.Item2)).ToArray()));
        Assert.All(Rules.RowSides(holes.Select(p=>(p.Item1,.02)).ToArray()),s=>Assert.Equal(0,s));
        Assert.All(Rules.RowSides(new[] { (.01,.01),(.02,.02),(.03,.03),(.04,.04) }),s=>Assert.Equal(0,s));
    }

    [Fact]
    public void HS02_SpecificationUsesFreeSideOrEndWhenBothSidesCarryReadings()
    {
        var holes=new[]{ (.02,.025),(.04,.025),(.06,.025),(.08,.025) };
        var row=new Rules.HoleRoute(holes,Rules.StationTolerance,new[]{(.02,.06)},0,0,.10,.05);
        Assert.True(row.Dense);
        Assert.True(row.Penalty(.02,.025,.02,-.01)<row.Penalty(.02,.025,.02,.06));
        var column=new Rules.HoleRoute(holes.Select(p=>(p.Item2,p.Item1)).ToArray(),Rules.StationTolerance,
            new[]{(.06,.02),(-.01,.02)},0,0,.05,.10);
        Assert.True(column.Penalty(.025,.02,.025,-.01)<column.Penalty(.025,.02,.06,.02));
        Assert.False(new Rules.HoleRoute(holes.Take(2).ToArray(),Rules.StationTolerance,holes,0,0,.10,.05).Dense);
    }

    [Fact]
    public void HS05_FoldedFacesMustBeNormalToViewAndDistinctFromOppositeOpenings()
    {
        double[] matrix={1,0,0,0,1,0,0,0,1};
        double[] front={0,0,1};
        double[] side={1,0,0};
        double[] back={0,0,-1};
        Assert.True(Rules.FacesOpening(front,matrix));
        Assert.False(Rules.FacesOpening(side,matrix));
        Assert.False(Rules.FacesOpening(back,matrix));
        Assert.False(Rules.FacesOpening(new[]{.02,0,Math.Sqrt(1-.02*.02)},matrix));
        Assert.False(Rules.SameMachiningPlane(new double[3],new double[3],front,side));
        Assert.False(Rules.SameMachiningPlane(new double[3],new[]{0,0,.01},front,front));
        Assert.True(Rules.BendSection(.002,.005,.003,Math.PI/2,Math.PI/2));
        Assert.False(Rules.BendSection(.002,.006,.003,Math.PI/2,Math.PI/2));
        Assert.False(Rules.BendSection(.002,.005,.003,Math.PI/2,Math.PI/3));
    }

    [Theory]
    [InlineData(0,false,true)]
    [InlineData(9,false,true)]
    [InlineData(10,false,false)]
    [InlineData(19,false,false)]
    [InlineData(0,true,false)]
    public void HS06_WidthPitchAndTolerancedOverallHaveDistinctRoles(double mm,bool bothFromDatum,bool expected)
    {
        const double pitch=(75d-65)/1000;
        var axial=mm==0 ? Array.Empty<double>() : new[]{mm/1000};
        Assert.Equal(expected,Rules.NeedsSlotPitch(.009,pitch,axial,bothFromDatum));
    }

    private static (double X,double Y)[] Ring(params double[] angles) =>
        angles.Select(a=>(.05*Math.Cos(Math.PI*a/180),.05*Math.Sin(Math.PI*a/180))).ToArray();

    [Fact]
    public void HS17_SixElementsInThreeGroupsHaveDifferentInnerAndOuterAngles()
    {
        var points=Ring(250,10,130,240,0,120);
        var groups=Assert.IsType<Rules.RingGroups>(Rules.GroupedRing(points));
        Assert.Equal(3,groups.Count);
        Assert.Equal(.1,groups.Diameter,8);
        Assert.Equal(0,groups.Start,8);
        Assert.Equal(2,groups.Offsets.Length);
        Assert.Equal(10,groups.Offsets[1],8);
        Assert.Contains("组间120°",groups.Description);
        Assert.False(Rules.EqualBoltCircle(points,out _,out _));
        Assert.False(Rules.InvalidGroupCount("6 槽"+groups.Description));
        Assert.True(Rules.MatchesGroupedRing("6 槽"+groups.Description,groups));
        Assert.True(Rules.MatchesGroupedRing("6×12（3 组圆周均布）",groups));
        Assert.False(Rules.MatchesGroupedRing("6×12（2 组圆周均布）",groups));
        Assert.False(Rules.MatchesGroupedRing("6 槽"+groups.Description.Replace("120°","60°"),groups));
        Assert.False(Rules.MatchesGroupedRing("6 槽"+groups.Description.Replace("10°","8°"),groups));
        Assert.True(Rules.InvalidGroupCount("4 槽"+groups.Description));
    }

    [Fact]
    public void HS17_IrregularMissingCoincidentOrUniformStationsNeverImplyGroups()
    {
        Assert.Null(Rules.GroupedRing(Ring(0,10,120,130,240,251)));
        Assert.Null(Rules.GroupedRing(Ring(0,10,120,130,240)));
        Assert.Null(Rules.GroupedRing(Ring(0,0,120,120,240,240)));
        Assert.Null(Rules.GroupedRing(Ring(0,60,120,180,240,300)));
        var moved=Ring(0,10,120,130,240,250);
        moved[0]=(.051,0);
        Assert.Null(Rules.GroupedRing(moved));
        var wrap=Assert.IsType<Rules.RingGroups>(Rules.GroupedRing(Ring(355,5,115,125,235,245)));
        Assert.Equal(115,wrap.Start,8);
        Assert.Equal(10,wrap.Offsets[1],8);
    }

    [Theory]
    [InlineData("6×12（3 组圆周均布）",false)]
    [InlineData("7×12（3 组圆周均布）",true)]
    [InlineData("6 孔（3组圆周均布，每组3处）",true)]
    [InlineData("6 孔（0组圆周均布）",true)]
    [InlineData("6 孔均布",false)]
    public void HS17_CountIsCheckedWithoutMistakingPitchForGroupCount(string text,bool expected) =>
        Assert.Equal(expected,Rules.InvalidGroupCount(text));
}
