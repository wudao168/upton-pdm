using Rules = Upton.Pdm.SolidWorks.Drawing.DrawingAnnotationRules;

namespace Upton.Pdm.Domain.Tests;

public sealed class HuHoleScopeTests
{
    [Theory]
    [InlineData("15",false)]
    [InlineData("15±0.02（针对销孔）",true)]
    [InlineData("15（仅对反面销孔）",true)]
    [InlineData("反面定位销_孔距",true)]
    public void SameValueDoesNotDiscardPinScope(string text,bool protectedScope)
    {
        Assert.Equal(protectedScope,Rules.PinLocation(text));
        Assert.Equal(protectedScope,Rules.HasSpecialHoleScope(text));
    }

    [Theory]
    [InlineData("2×⌀5 单侧贯穿")]
    [InlineData("⌀10 穿一侧")]
    [InlineData("⌀10 单壁穿透")]
    [InlineData("6-30穿一侧")]
    public void OneWallCannotSatisfyWholePartOrInventDiameter(string text)
    {
        Assert.True(Rules.MatchesScopedEnd(text,Rules.HoleEnd.Through,.005,Rules.WallExtent.Single));
        Assert.False(Rules.MatchesEnd(text,Rules.HoleEnd.Through,.005));
        Assert.False(Rules.MentionsDiameter(text,.03));
    }

    [Fact]
    public void MissingOppositeWallEvidenceNeverBecomesThrough()
    {
        Assert.Equal(Rules.WallExtent.Unverified,Rules.WallTermination(.001,0,true));
        Assert.Equal(Rules.WallExtent.Unverified,Rules.WallTermination(0,.012,false));
        Assert.Equal(Rules.WallExtent.Single,Rules.WallTermination(0,.012,true));
        Assert.Equal(Rules.WallExtent.Through,Rules.WallTermination(0,0,false));
        Assert.Equal("",Rules.ScopedEndText(Rules.HoleEnd.Through,.01,Rules.WallExtent.Unverified));
        Assert.Equal("单侧通孔",Rules.ScopedEndText(Rules.HoleEnd.Through,.01,Rules.WallExtent.Single));
        Assert.True(Rules.MatchesScopedEnd("2-⌀5.5 单侧通孔",Rules.HoleEnd.Through,.01,Rules.WallExtent.Single));
        Assert.True(Rules.MatchesScopedEnd("2-⌀5.5 单侧贯穿",Rules.HoleEnd.Through,.01,Rules.WallExtent.Single));
        Assert.False(Rules.MatchesEnd("2-⌀5.5 单侧通孔",Rules.HoleEnd.Through,.01));
        Assert.True(Rules.InlineThrough(" 单侧通孔"));
        Assert.True(Rules.SeparateThrough("单侧通孔"));
        Assert.Equal("通孔",Rules.ScopedEndText(Rules.HoleEnd.Through,.01,Rules.WallExtent.Through));
        Assert.False(Rules.MatchesScopedEnd("⌀10 贯穿",Rules.HoleEnd.Through,.01,Rules.WallExtent.Single));
        Assert.False(Rules.MatchesScopedEnd("⌀10 单侧贯穿、两壁贯穿",Rules.HoleEnd.Through,.01,Rules.WallExtent.Single));
    }

    [Theory]
    [InlineData("12×⌀5.3 贯穿后配 M5 螺母","M5",false)]
    [InlineData("背面焊接螺母 M5","M5",false)]
    [InlineData("背面焊接 M5 六角螺母","M5",false)]
    [InlineData("M5机械螺纹孔后焊接M5螺母","M5",true)]
    [InlineData("M6×1 螺纹孔，背面焊接M5螺母","M6x1",true)]
    [InlineData("M6×1 螺纹孔，背面焊接M5螺母","M5",false)]
    public void NutSizeIsNotAPanelTap(string text,string size,bool matches) =>
        Assert.Equal(matches,Rules.HasThreadSize(text,size));

    [Theory]
    [InlineData("M5贯穿 嵌钢丝套")]
    [InlineData("M4安装螺套")]
    [InlineData("M4 牙套 有效长度 2D")]
    [InlineData("套钢丝")]
    public void InsertInstructionsCannotSupplyPilotDepth(string text)
    {
        Assert.True(Rules.InsertInstallation(text));
        Assert.True(Rules.HasSpecialHoleScope(text));
        Assert.False(Rules.InsertInstallation("M4-6H"));
        Assert.False(Rules.MatchesEnd(text,Rules.HoleEnd.Flat,.002));
    }

    [Fact]
    public void TwoIndependentDiagonalPairsRequireActualOppositeCorners()
    {
        Assert.True(Rules.OppositeHolePairs((0,0),(.03,.04),(.03,0),(0,.04)));
        Assert.True(Rules.OppositeHolePairs((0,.01),(.02,.01),(.01,0),(.01,.02)));
        Assert.False(Rules.OppositeHolePairs((0,0),(.03,.04),(.03,0),(0,.041)));
        Assert.False(Rules.OppositeHolePairs((0,0),(.03,.04),(.03,.04),(0,0)));
        Assert.False(Rules.OppositeHolePairs((0,0),(.03,.04),(.025,0),(.005,.04)));
        Assert.True(Rules.StatesDiagonalPair("2-⌀18 H7（对角）"));
        Assert.True(Rules.StatesDiagonalPair("2×⌀19（对角）深16"));
        Assert.False(Rules.StatesDiagonalPair("4-⌀18（对角）"));
        Assert.False(Rules.StatesDiagonalPair("12-⌀18（对角）"));
    }
}
