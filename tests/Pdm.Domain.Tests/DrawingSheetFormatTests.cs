using Rules=Upton.Pdm.SolidWorks.Drawing.DrawingAnnotationRules;

namespace Upton.Pdm.Domain.Tests;

public class DrawingSheetFormatTests
{
    private const string Link="$PRPSHEET:\"材质\"";
    private static Rules.SheetFormat Frame(string path=@"C:\模板\A3.slddrt",int segments=226,int pictures=1,
        bool title=true,double width=.42,bool first=true,string[]? notes=null) =>
        new(path,width,.297,first,segments,pictures,title,notes??["公司标识",Link,Link]);

    [Fact]
    public void RegistersT01ToT23()
    {
        Assert.Equal(23,Rules.SheetFormatRules.Length);
        for(int i=1;i<=7;i++) Assert.StartsWith($"T{i:00} ",Rules.SheetFormatRules[i-1]);
    }

    [Fact]
    public void KeepsOriginalFormatAcrossScaleAndExtraAnnotations()
    {
        Assert.Null(Frame().Difference(Frame(path:@"c:\模板\a3.SLDDRT",notes:[Link,"附页孔位说明",Link,"公司标识 "])));
    }

    [Fact]
    public void DetectsBuiltInA3EvenWhenPaperAndProjectionMatch()
    {
        Assert.NotNull(Frame().Difference(Frame(path:@"C:\sw\a3 - landscape.slddrt",segments:57)));
        Assert.NotNull(Frame().Difference(Frame(segments:57)));
        Assert.Contains("410×297 毫米", Frame().Difference(Frame(width:.41)));
        Assert.Contains("第三角法", Frame().Difference(Frame(first:false)));
    }

    [Fact]
    public void ChecksRealGeometryEvenWithSameNumberOfLines()
    {
        var a=new double[12]; a[9]=.42;
        var b=new double[12]; b[10]=.297;
        var before=Rules.SheetFormat.Shape([..a,..b],null);
        Assert.Equal(before,Rules.SheetFormat.Shape([..b,..a],null));
        a[9]=.418;
        Assert.NotEqual(before,Rules.SheetFormat.Shape([..a,..b],null));
    }

    [Fact]
    public void RequiresLogoTitleAndAllRawPropertyLinks()
    {
        Assert.NotNull(Frame().Difference(Frame(pictures:0)));
        Assert.NotNull(Frame().Difference(Frame(title:false)));
        Assert.NotNull(Frame().Difference(Frame(notes:[Link,Link,"其他标识"])));
        Assert.NotNull(Frame().Difference(Frame(notes:["公司标识",Link,"45钢"])));
        Assert.NotNull(Frame().Difference(Frame(notes:["公司标识",Link,"$PRP:\"材质\""])));
    }
}
