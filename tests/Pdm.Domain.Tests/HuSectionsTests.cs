using Rules = Upton.Pdm.SolidWorks.Drawing.DrawingAnnotationRules;

namespace Upton.Pdm.Domain.Tests;

public sealed class HuSectionsTests
{
    [Fact]
    public void F41_ChoosesTheCutThatAvoidsOffAxisOpenings()
    {
        var cut=Rules.CommonCut(.1,.1,2,new[]
        {
            (.1,.1,.012,.006,.005), (.1,.15,.008,0d,0d), (.1,.2,.012,.006,.005), (.1,.25,.008,0d,0d),
            (.15,.1,.012,.006,.005), (.2,.1,.012,.006,.005), (.25,.1,.012,.006,.005), (.3,.1,.012,.006,.005),
            (.10002,.32,.009,0d,0d)
        });
        // 竖切会偏切 Y=.32 的孔。横切能同时覆盖主列的沉孔和同一条轴线上的四个沉孔。
        Assert.False(cut.Vertical);
        Assert.Equal(1,cut.Types);
        Assert.Equal(5,cut.Count);
        Assert.Equal(.088,cut.Start,8);
        Assert.Equal(.312,cut.End,8);
    }

    [Fact]
    public void Hs03_DoesNotUseAnOffAxisCutOrInventAConnectionAcrossAJog()
    {
        var line=new[] { .03,0d,0d,.03,.01,0d,.03,.12,0d,.03,.11,0d };
        Assert.True(Rules.CutThrough(line,new[] { .03,.096 }));
        Assert.False(Rules.CutThrough(line,new[] { .03002,.096 }));
        Assert.False(Rules.CutThrough(line,new[] { .03,.13 }));
        line[9]=.04;
        Assert.False(Rules.CutThrough(line,new[] { .03,.096 }));
        Assert.False(Rules.CutThrough(null,new[] { .03,.096 }));
    }

    [Theory]
    [InlineData(true,true,.018,.025,.035,true)]
    [InlineData(false,true,.018,.025,.035,false)]
    [InlineData(true,false,.018,.025,.035,false)]
    [InlineData(true,true,.017,.025,.035,false)]
    [InlineData(true,true,.018,.026,.035,false)]
    [InlineData(true,true,.018,.060,0,false)]
    public void Hs04_OnlySharedThroughPilotCanBeDeduplicated(bool sameWall,bool opposing,double otherBore,
        double otherDepth,double length,bool shared) =>
        Assert.Equal(shared,Rules.SharedPilot(sameWall,opposing,.018,otherBore,.08,.02,otherDepth,length));

    [Theory]
    [InlineData(0,"")]
    [InlineData(360,"")]
    [InlineData(31.25,"逆时针旋转 31.25°")]
    [InlineData(315,"顺时针旋转 45°")]
    [InlineData(-60,"顺时针旋转 60°")]
    public void Hs11_UsesActualSectionRotationAndKeepsNaturalProjectionUnmarked(double degrees,string text)
    {
        var radians=degrees*Math.PI/180;
        Assert.Equal(text,Rules.RotationCaption(radians));
        Assert.True(Rules.RotationMatches("A-A  "+text,radians));
        if (text.Length>0) Assert.False(Rules.RotationMatches("A-A  15°",radians));
    }

    [Theory]
    [InlineData(1,0,true,-1,0)]
    [InlineData(-1,0,true,1,0)]
    [InlineData(0,1,false,0,1)]
    [InlineData(0,-1,true,0,1)]
    public void Hs12_EndProjectionUsesTheSheetConvention(double nx,double ny,bool firstAngle,double x,double y)
    {
        Assert.Equal(0,Rules.EndProjectionRank(x,y,nx,ny,firstAngle));
        Assert.True(Rules.EndProjectionRank(-x,-y,nx,ny,firstAngle)>0);
        Assert.True(Rules.EndProjectionRank(x+.1,y+.1,nx,ny,firstAngle)>0);
    }
}
