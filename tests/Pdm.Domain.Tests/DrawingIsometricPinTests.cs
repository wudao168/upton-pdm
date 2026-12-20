using Rules = Upton.Pdm.SolidWorks.Drawing.DrawingAnnotationRules;
namespace Upton.Pdm.Domain.Tests;

public sealed class DrawingIsometricPinTests
{
    [Fact]
    public void RegistryIsComplete()
    {
        var views=Enumerable.Range(1,52).Concat(Enumerable.Range(63,4)).Select(i=>$"Z{i:00}");
        var pins=Enumerable.Range(1,39).Select(i=>$"X{i:00}").Concat(Enumerable.Range(1,6).Select(i=>$"K{i:00}"));
        Assert.Equal(views,Rules.IsometricRules.Select(s=>s.Split(' ')[0]));
        Assert.Equal(pins,Rules.PinAndOpeningRules.Select(s=>s.Split(' ')[0]));
    }

    [Theory]
    [InlineData(10.5,10.1,true)]
    [InlineData(55,25,true)]
    [InlineData(62.5,25,true)]
    [InlineData(100,25,false)]
    [InlineData(101,25,false)]
    [InlineData(80,12,false)]
    public void PreferTipNotLargeEnd(double length,double diameter,bool vertical)
    {
        var p=new Rules.MainOrientation(new[]{length/1000,diameter/1000,diameter/1000})
            {Shaft=1,WorkingDiameter=diameter/1000,LeadEnd=-1,LargeEnd=1,Pin=true,SingleBody=true};
        p.Select(.31,.18);
        Assert.Equal(vertical,Math.Abs(p.Up)==1);
        if(vertical)
        {
            Assert.Equal(-1,p.Up);
            Assert.Equal(p.Up,p.IsoDirection().Vertical);
        }
        else Assert.Equal(1,Math.Abs(p.Right));
    }

    [Fact]
    public void ExclusionsAndMountingHavePriority()
    {
        var p=new Rules.MainOrientation(new[]{55d,25d,25d}){Shaft=1,LeadEnd=1};
        p.IdentifyPin("法兰轴套");
        Assert.False(p.IsPin);
        p.IdentifyPin("定位销01");
        p.WorkUp=-1;
        p.Select(.31,.18);
        Assert.Equal(-1,p.Up);
    }

    [Fact]
    public void FacingRecessOnTheBottomUsesNativeBottomProjection()
    {
        var p=new Rules.MainOrientation(new[]{.055,.025,.025}){Shaft=1,LeadEnd=1,Pin=true,SingleBody=true,WorkingDiameter=.025};
        p.Select(.31,.18);
        double[] Ring(double x,double y,double d)=>new[]{x/1000,y/1000,0d,1d,0d,0d,d/2000};
        Assert.True(Rules.HasCounterboreDimensions(.011,.0066,.030));
        p.AddEndCircle(1,Ring(55,0,6.6),false);
        p.AddEndCircle(-1,Ring(0,0,11),true);
        Assert.Equal(-1,p.VerticalFace);
        Assert.True(p.EndMismatch(1));
        p.AddEndCircle(1,Ring(55,5,3),false);
        Assert.Equal(1,p.VerticalFace);
    }

    [Fact]
    public void BothRecessesDoNotForceAReversal()
    {
        var p=new Rules.MainOrientation(new[]{55d,25d,25d}){Shaft=1};
        p.Select(.31,.18);
        foreach(int side in new[]{1,-1}) p.AddEndCircle(side,new[]{side*.02,0d,0d,1d,0d,0d,.005},true);
        Assert.False(p.BetterRecess(1));
        Assert.False(p.BetterRecess(-1));
    }

    [Fact]
    public void ContiguousRegionControlsCenterAndIndependentScale()
    {
        var blocks=new[]{(0d,0d,.18,.2),(.19,0d,.30,.02),(.19,.18,.30,.2)};
        var p=Rules.PlanIsometric(0,0,.30,.20,.12,.09,1,1,default,blocks);
        Assert.Equal(.245,p.X,8);
        Assert.Equal(.10,p.Y,8);
        Assert.Equal(.11,p.Capacity,8);
        Assert.Equal(.60,p.Length/p.Capacity,8);
        Assert.Equal("",p.Review(p.Length,p.X,p.Y,.12));
        Assert.StartsWith("Z52",p.Review(.039,p.X,p.Y,.12));
        Assert.StartsWith("Z66",p.Review(p.Length,p.X,.16,.12));
        Assert.StartsWith("Z25",p.Review(.02,p.X,p.Y,.12));
        Assert.StartsWith("Z65",p.Review(.105,p.X,p.Y,.12));
    }

    [Theory]
    [InlineData(.16,.23)]
    [InlineData(.34,.17)]
    [InlineData(.72,.48)]
    public void LargeContinuousSpaceProtectsSmallPartAndKeepsMainDominant(double width,double height)
    {
        var p=Rules.PlanIsometric(0,0,width,height,.04,.035,.075,.04,default,
            new[]{(0d,0d,width/2,height)});
        Assert.InRange(p.Length,.04*.40,.04*.90+1e-9);
        Assert.Equal("",p.Review(p.Length,p.X,p.Y,.04));
        Assert.False(Rules.OversizedIsometric(.04,p.Length));
        Assert.True(Rules.OversizedIsometric(.04,.037));
        Assert.Equal(.90,Rules.IsoScale(1,1,1.5));
    }

    [Fact]
    public void ComplexityAndAspectMatterEvenWithIdenticalFreeSpace()
    {
        var blocked=new[]{(0d,0d,.30,.24)};
        Rules.IsoPlacement Plan(int count,double w,double h) =>
            Rules.PlanIsometric(0,0,.43,.24,.14,.12,w,h,new(count,0,0,0),blocked);
        var simple=Plan(3,1,1);
        var busy=Plan(60,1,1);
        Assert.InRange(busy.Length/.14,.40,.60+1e-9);
        Assert.True(busy.Length>=simple.Length);
        // 同一处净空不足时增加复杂度不会让轴测挤占加工视图。
        Assert.InRange(Plan(3,.2,1).Length,0,.14*.90);
        Assert.Equal(busy.Length,Plan(60,5,5).Length,8);
    }

    [Fact]
    public void FragmentedWhitespaceAndInvalidExtentsDoNotCreateReference()
    {
        var blocks=Enumerable.Range(1,9).Select(i=>(i*.02,0d,i*.02+.001,.24)).ToArray();
        Assert.Equal(0,Rules.PlanIsometric(0,0,.2,.24,.1,.1,1,1,default,blocks).Length);
        Assert.Equal(0,Rules.PlanIsometric(0,0,.2,.24,.1,.1,0,1,default,Array.Empty<(double,double,double,double)>()).Length);
    }

    [Fact]
    public void WidePlateAndThinShaftRespectAreaAndLongEdge()
    {
        var none=Array.Empty<(double,double,double,double)>();
        var plate=Rules.PlanIsometric(0,0,.30,.18,.22,.20,1,.6,default,none);
        Assert.InRange(plate.Length,.055,.165);
        Assert.InRange(plate.Length/.22,.40,.60);
        var shaft=Rules.PlanIsometric(0,0,.30,.18,.09,.01,1,.2,default,none);
        Assert.InRange(shaft.Length,.04,.09*.75);
    }

    [Fact]
    public void LargeRightHandObstacleDoesNotPreventMovingIntoLowerLeft()
    {
        var p=Rules.PlanIsometric(0,0,.30,.2,.1,.08,1,.8,default,
            new[]{(.12,0d,.3,.2),(0d,.12,.12,.2)});
        Assert.Equal(.055,p.X,7);
        Assert.Equal(.055,p.Y,7);
        Assert.True(p.Length>0);
    }

    [Fact]
    public void IrregularKeepOutAreasPreserveClearanceAndRoundTripOnDifferentSheets()
    {
        var random=new Random(5252);
        foreach(double edge in new[]{.148,.210,.297,.420,.594,.841})
        foreach(bool portrait in new[]{true,false})
        {
            double width=(portrait ? edge : edge*Math.Sqrt(2))*.85;
            double height=(portrait ? edge*Math.Sqrt(2) : edge)*.72;
            for(int i=0;i<30;i++)
            {
                double main=(.1+.45*random.NextDouble())*Math.Min(width,height);
                double sw=main*(.08+.92*random.NextDouble());
                double w=.05+random.NextDouble(),h=.05+random.NextDouble();
                var blocks=new List<(double L,double B,double R,double T)>
                {
                    (width*.05,height*.42,width*.05+main,height*.42+sw),
                    (width*.57,0,width,height*.15)
                };
                for(int k=0;k<i*2;k++)
                {
                    double x=width*.98*random.NextDouble(),y=height*.98*random.NextDouble();
                    blocks.Add((x,y,x+width*.08,y+height*.04));
                }
                var demand=new Rules.LayoutDemand(i*2,i/2,i/4,i*3);
                var p=Rules.PlanIsometric(0,0,width,height,main,sw,w,h,demand,blocks.ToArray());
                if(i==0) Assert.True(p.Length>0);
                if(p.Length==0) continue;
                var scale=Rules.IsoScale(main,Math.Max(w,h),p.Length/main);
                double dx=w*scale/2,dy=h*scale/2;
                Assert.InRange(p.X,dx,width-dx);
                Assert.InRange(p.Y,dy,height-dy);
                Assert.InRange(p.Length,main*.25-1e-9,main*.90+1e-9);
                foreach(var b in blocks)
                {
                    double xGap=Math.Max(b.L-p.X-dx,p.X-dx-b.R);
                    double yGap=Math.Max(b.B-p.Y-dy,p.Y-dy-b.T);
                    Assert.True(Math.Max(xGap,yGap)>=.010-1e-9);
                }
                // 复开时输入实际纸面宽高，障碍枚举顺序和投影单位不应影响判断。
                blocks.Reverse();
                var audit=Rules.PlanIsometric(0,0,width,height,main,sw,dx*2,dy*2,demand,blocks.ToArray());
                Assert.Equal(p.X,audit.X,8);
                Assert.Equal(p.Y,audit.Y,8);
                Assert.Equal("",audit.Review(Math.Max(dx,dy)*2,p.X,p.Y,main));
            }
        }
    }

    [Fact]
    public void SolidProjectionControlsSizeAndStyle()
    {
        Assert.InRange(Rules.IsoScale(.056,.03365,.42)*.03365/.056,.41999,.42);
        Assert.Equal(0,Rules.IsoScale(.056,.03,.24));
        Assert.Equal(.8,Rules.IsoScale(.056,.056,.80));
        Assert.True(Rules.IsIsometric(new[]{.7071,-.4082,.5774,.7071,.4082,-.5774,0,.8165,.5773}));
        Assert.False(Rules.IsIsometric(new[]{1d,0,0,0,1,0,0,0,1}));
        var plate=new Rules.MainOrientation(new[]{.05,.08,.01}){FaceCount=6,SingleBody=true};
        Assert.False(plate.SimpleReference);
        foreach(var direction in new[]{-3,-2,-1,1,2,3}) plate.RecordReferencePlane(direction,true);
        Assert.True(plate.SimpleReference);
    }
}
