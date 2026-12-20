using Rules = Upton.Pdm.SolidWorks.Drawing.DrawingAnnotationRules;

namespace Upton.Pdm.Domain.Tests;

public sealed class HuDrawingScopeTests
{
    [Theory]
    [InlineData(1,1,0,45,true)]
    [InlineData(1,1,.1,45,false)]
    [InlineData(1,2,0,45,false)]
    [InlineData(0,1,0,45,false)]
    [InlineData(0.26794919243,1,0,15,true)]
    [InlineData(1,0.1763269807,0,10,true)]
    public void ConeEdgeMustShowTrueSlope(double x,double y,double z,double degrees,bool valid) =>
        Assert.Equal(valid, Rules.ConeGenerator(x/1000,y/1000,z/1000,degrees*Math.PI/180));

    [Theory]
    [InlineData(.01,.01,1,null,true)]
    [InlineData(.01,.01,1,.02,false)]
    [InlineData(.01,.01001,1,null,false)]
    [InlineData(.01,.010002,5,.01,true)]
    [InlineData(.01,.01,0,null,false)]
    public void OnlyCoincidentHoleStationsCanUseAxis(double point,double axis,double scale,double? origin,bool valid) =>
        Assert.Equal(valid,Rules.OnDatumAxis(point,axis,scale,origin));

    [Theory]
    [InlineData(.026,.052,1,0,.052,true)]
    [InlineData(.026,.052,1,0,.045,false)]
    [InlineData(.026,.052,1,.001,.053,false)]
    [InlineData(.02525,.0101,5,0,.0505,true)]
    public void DiameterCoversOnlyFullDirection(double center,double d,double scale,double low,double high,bool valid) =>
        Assert.Equal(valid,Rules.OverallCylinder(center,d,scale,low,high));

    [Theory]
    [InlineData(1,1,true)]
    [InlineData(-1,1,false)]
    [InlineData(0,Math.PI,true)]
    [InlineData(0,Math.PI/2,false)]
    [InlineData(1,0,false)]
    [InlineData(1.1,Math.PI,false)]
    public void TrimmedArcMustContainTarget(double cosine,double sweep,bool expected) =>
        Assert.Equal(expected,Rules.ContainsArcExtreme(cosine,sweep));

    [Fact]
    public void AcceptedHuRulesOnly()
    {
        var ids=Rules.HuDrawingStandards.Select(r=>r.Id).ToArray();
        Assert.Equal(Enumerable.Range(1,20).Except([8,9]).Select(i=>$"HS{i:D2}"),ids);
        Assert.All(Rules.HuDrawingStandards,r=>Assert.NotEmpty(r.Requirement));
    }

    [Theory]
    [InlineData(1,.002,.004,4,true,5)]
    [InlineData(.2,.004,.01,3,true,2)]
    [InlineData(1,.004,.005,3,true,2)]
    [InlineData(1,.002,.004,1,true,0)]
    [InlineData(1,.002,.004,3,false,0)]
    [InlineData(1,.002,.014,3,true,5)]
    [InlineData(1,.004,.014,3,true,0)]
    [InlineData(.5,.001,.003,8,true,0)]
    [InlineData(0,.002,.004,4,true,0)]
    public void DetailRequiresSpaceAndSameScope(double parent,double diameter,double pitch,int count,bool same,double expected)
    {
        var s=Rules.DetailScale(parent,diameter,pitch,count,same);
        Assert.Equal(expected,s.Denominator>0 ? s.Numerator/s.Denominator : 0);
    }

    [Theory]
    [InlineData("沿周倒角C1",true)]
    [InlineData("四周倒角 C0.5",true)]
    [InlineData("4-C2",false)]
    [InlineData("沿周倒角 4-C1",false)]
    [InlineData("其余边不沿周",false)]
    [InlineData("R0.5（四周）导向段均需倒圆角",false)]
    [InlineData("4-R0.2(全周）",false)]
    [InlineData("四个角 C2",false)]
    public void PerimeterRequiresConnectedActualBevel(string text,bool expected)
    {
        Assert.Equal(expected,Rules.CanExpressPerimeter(text,true,true,true,true));
        Assert.False(Rules.CanExpressPerimeter(text,false,true,true,true));
        Assert.False(Rules.CanExpressPerimeter(text,true,false,true,true));
        Assert.False(Rules.CanExpressPerimeter(text,true,true,false,true));
        Assert.False(Rules.CanExpressPerimeter(text,true,true,true,false));
    }

    [Fact]
    public void SectionVertexMustBeOnTheRequestedEndEvenWhenCurveOrderReverses()
    {
        // 原生剖视同一条母线的曲线起终点与拓扑顶点顺序可能相反。
        double[] mouth = [0,.00325,0,0,1,0,.0025];
        double[] shoulder = [0,.00035,0,0,1,0,.0025];
        Assert.True(Rules.SectionRimPoint([-.0025,.00325,0],mouth,.0025));
        Assert.True(Rules.SectionRimPoint([ .0025,.00325,0],mouth,.0025));
        Assert.False(Rules.SectionRimPoint([.0025,.00035,0],mouth,.0025));
        Assert.True(Rules.SectionRimPoint([.0025,.00035,0],shoulder,.0025));
        Assert.False(Rules.SectionRimPoint([.00145,.00035,0],shoulder,.0025));
    }

    [Theory]
    [InlineData(" 20- <MOD-DIAM> 2 贯穿 ",20,true)]
    [InlineData(" 20- <MOD-DIAM> 2 贯穿 ",2,false)]
    [InlineData("20-⌀2.5 贯穿",20,false)]
    [InlineData("⌀2 贯穿",20,false)]
    public void DetailQuantityAndApertureMustBothMatch(string text,int count,bool expected)
    {
        Assert.Equal(expected,Rules.DetailQuantity(text,count,.002));
    }

    [Fact]
    public void TranslatedTemporarySectionUsesTheTwoVerifiedEnds()
    {
        double[] start=[.0025,.00035,0], end=[.0025,.00325,0];
        double[] first=[.2251,.12619,0], second=[.2251,.12329,0];
        Assert.Equal(-1,Rules.SectionVertexOrder(first,second,start,end));
        Assert.Equal(1,Rules.SectionVertexOrder(second,first,start,end));
        Assert.Equal(0,Rules.SectionVertexOrder([.2251,.12719,0],second,start,end));
        Assert.Equal(0,Rules.SectionVertexOrder(first,first,end,end));
    }

    [Fact]
    public void NeverMatchByPageNameOrSizeAlone()
    {
        var model=Path.GetFullPath("反面.SLDPRT");
        string? Key(string config="默认",string scope="2-M6 深12",int type=1,string id="b") =>
            Rules.DimensionScope(model,config,["a",id],type,scope);
        Assert.NotNull(Key());
        Assert.Equal(Key(),Rules.DimensionScope(model,"默认",["b","a"],1,"2-M6 深12"));
        Assert.NotEqual(Key(),Key("背面"));
        Assert.NotEqual(Key(),Key(id:"e"));
        Assert.NotEqual(Key(),Key(scope:"2-M6 深 9"));
        Assert.NotEqual(Key(),Key(scope:"2-M6 深12（对角）"));
        Assert.NotEqual(Key(),Key(scope:"4-M6 深12"));
        Assert.NotEqual(Key(),Key(type:2));
        Assert.NotEqual(Key(),Rules.DimensionScope(Path.GetFullPath("同名/反面.SLDPRT"),"默认",["a","b"],1,"2-M6 深12"));
        Assert.Null(Key(config:""));
        Assert.Null(Key(id:""));
        Assert.Null(Key(scope:""));
        Assert.Null(Rules.DimensionScope("反面.SLDPRT","默认",["a"],1,"6"));
        Assert.Null(Rules.DimensionScope(model,"默认",[],1,"6"));
    }

    [Theory]
    [InlineData("仅定位孔")]
    [InlineData("仅销钉")]
    [InlineData("针对定位孔")]
    [InlineData("装螺纹护套")]
    public void PreserveQualifiedText(string text) => Assert.True(Rules.HasSpecialHoleScope(text));
}