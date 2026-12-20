using Rules = Upton.Pdm.SolidWorks.Drawing.DrawingAnnotationRules;

namespace Upton.Pdm.Domain.Tests;

public sealed class DrawingShaftFeatureTests
{
    [Fact]
    public void D232_WidthAloneDoesNotLocateGroove()
    {
        var edges=new[]{(.012,.015)};
        Assert.True(Rules.ProfilePath(.012,.015,1,edges));
        Assert.False(Rules.ProfilePath(0,.012,1,edges));
    }

    [Fact]
    public void D233_StraightPortionDoesNotCoverRoundEnds()
    {
        Assert.False(Rules.MeasuredExtremes(.004,.024,0,.028,2));
    }

    [Fact]
    public void D234_PairOnlyMatchingOppositeFlats()
    {
        Assert.True(Rules.PairedShaftFlats(-1,.007,.007,0,.01,0,.01));
        Assert.False(Rules.PairedShaftFlats(-1,.007,.007,0,.01,.01,.02));
        Assert.False(Rules.PairedShaftFlats(-1,.007,.006,0,.01,0,.01));
    }

    [Fact]
    public void D235_KeepPitchAndCaseSensitiveGrade()
    {
        Assert.True(Rules.ShaftThreadText("M12×1-6g","M12 x 1-6g"));
        Assert.False(Rules.ShaftThreadText("M12×1-6g","M12x1-6G"));
        Assert.False(Rules.ShaftThreadText("M12×1-6g","M12-6g"));
        Assert.False(Rules.ShaftThreadText("",""));
    }
}
