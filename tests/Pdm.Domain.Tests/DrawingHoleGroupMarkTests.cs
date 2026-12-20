using Xunit;
using R = Upton.Pdm.SolidWorks.Drawing.DrawingAnnotationRules;

namespace Upton.Pdm.Domain.Tests;

public class DrawingHoleGroupMarkTests
{
    [Theory]
    [InlineData("2-⌀5.5 通孔", "3-⌀5.5 通孔", true, false)]
    [InlineData("2-⌀5.5 通孔", "2-⌀5.5 单侧通孔", true, true)]
    [InlineData("⌀5深10", "⌀5深15", true, true)]
    [InlineData("⌀5H7", "⌀5H8", true, true)]
    [InlineData("M6深12", "M6深12", false, true)]
    [InlineData("M6深12", "M6×0.75深12", true, true)]
    public void CompareMachiningRequirements(string a, string b, bool sameFace, bool distinct)
        => Assert.Equal(distinct, R.DifferentGroup("", "", a, b, sameFace));

    [Fact]
    public void OnlyVerifiedQuantitiesAndNamedGroups()
    {
        Assert.True(R.GroupDescription("2-<MOD-DIAM>5.5 通孔", 2));
        Assert.False(R.GroupDescription("2-<MOD-DIAM>5.5 通孔", 3));
        Assert.False(R.GroupDescription("⌀5 待核对", 1));
        Assert.Equal(R.GroupDiameter(.0066, "通孔"), R.GroupDiameter(.0066, "swCounterSinkThru M6"));
        Assert.True(R.IsGroupMark("K10"));
        Assert.False(R.IsGroupMark("K0"));
        Assert.False(R.IsGroupMark("K1 通孔"));
        Assert.True(R.GroupOrder("通孔") < R.GroupOrder("单侧通孔"));
        Assert.Equal(R.GroupDiameter(.005, "M6"), R.GroupDiameter(.00525, "M6×0.75"));
    }
}
