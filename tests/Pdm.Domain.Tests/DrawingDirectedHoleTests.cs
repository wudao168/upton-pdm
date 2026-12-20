using Rules = Upton.Pdm.SolidWorks.Drawing.DrawingAnnotationRules;

namespace Upton.Pdm.Domain.Tests;

public sealed class DrawingDirectedHoleTests
{
    private static readonly double[] Shaft={0,0,0,0,0,1,.02};

    [Fact]
    public void H84_EntranceUsesPhysicalSideAndRejectsOffsetBore()
    {
        var axis=new[]{.002,0,.035,1,0,0,.003};
        Assert.True(Rules.RadialOpening(Shaft,axis,new[]{-.02,0,.038},out var rim,out var station));
        Assert.Equal(.035,station,8);
        Assert.Equal(-.02,rim[0],8);
        Assert.Equal(-1d,rim[3]);
        axis[1]=.001;
        Assert.False(Rules.RadialOpening(Shaft,axis,new[]{-.02,.001,.038},out _,out _));
    }

    [Fact]
    public void H85_IntersectionIsNotAProjectedOverlap()
    {
        var rim=new[]{.026,0,.035,1,0,0,.003};
        // 孔轴从内腔壁外进入。在壁面相切时不能证明两个孔确实贯通。
        Assert.False(Rules.CrossStation(new[]{.02,0,.035,1,0,0,.003},Shaft,out _));
        Assert.True(Rules.CrossStation(rim,Shaft,out var target));
        Assert.Equal(.035,target[2],8);
        rim[1]=.001;
        Assert.False(Rules.CrossStation(rim,Shaft,out _));
    }

    [Fact]
    public void H86_EntranceUsesAxisPlaneIntersection()
    {
        var axis=new[]{0d,0,0,.6,0,.8,.002};
        var plane=new[]{0d,0,1,0,0,.008};
        Assert.True(Rules.InclinedEntrance(axis,new[]{0d,0,1},plane,out var rim));
        Assert.Equal(.006,rim[0],8);
        Assert.Equal(.008,rim[2],8);
        Assert.False(Rules.InclinedEntrance(axis,new[]{0d,1,0},plane,out _));
    }

    [Fact]
    public void H87_CheckFullTurnStationAndDuplicateDirections()
    {
        double[] Rim(double x,double y)=>new[]{.02*x,.02*y,.025,x,y,0,.002};
        var row=new[]{Rim(1,0),Rim(-1,0),Rim(0,1),Rim(0,-1)};
        Assert.True(Rules.UniformRadialRow(Shaft,row));
        row[3][2]+=.005;
        Assert.False(Rules.UniformRadialRow(Shaft,row));
        row[3]=Rim(1,0);
        Assert.False(Rules.UniformRadialRow(Shaft,row));
        row[3]=Rim(.6,-.8);
        Assert.False(Rules.UniformRadialRow(Shaft,row));
    }
}
