using R = Upton.Pdm.SolidWorks.Drawing.DrawingAnnotationRules;

namespace Upton.Pdm.Domain.Tests;

public class DrawingTemplateRailsTests
{
    [Fact]
    public void PaperRailCheckUsesBothExtremesAndEveryAdjacentGap()
    {
        var pitch=new R.LinearPitch(.010,.008);
        var band=new R.RailBand(.010).Include(.0098);
        Assert.True(band.Aligned);
        Assert.False(band.Include(.0102).Aligned);
        Assert.True(band.Include(.0105).OnFirst(pitch));
        Assert.False(band.Include(.01051).OnFirst(pitch));
        var placed=new Dictionary<int,R.RailBand>{{0,band}};
        Assert.False(R.FitsRail(placed,0,.0102,pitch));
        Assert.True(R.FitsRail(placed,1,.0183,pitch));
        Assert.False(R.FitsRail(placed,1,.0184,pitch));
        Assert.False(R.FitsRail(new Dictionary<int,R.RailBand>{{1,new R.RailBand(.0184)}},0,.0098,pitch));
    }

    [Fact]
    public void FirstAndStepFallbackAreReportedIndependently()
    {
        var first=new R.LinearPitch(double.NaN,.006);
        Assert.Equal(.010,first.First);
        Assert.Equal(.006,first.Step);
        Assert.Contains("首层距轮廓 10 mm",first.FallbackNotice);
        Assert.DoesNotContain("层间距",first.FallbackNotice);
        var step=new R.LinearPitch(.012,0);
        Assert.Equal(.012,step.First);
        Assert.Equal(.008,step.Step);
        Assert.Contains("层间距 8 mm",step.FallbackNotice);
        Assert.DoesNotContain("首层距轮廓",step.FallbackNotice);
        Assert.Null(new R.LinearPitch(.012,.006).FallbackNotice);
    }

    [Fact]
    public void ShortSpanRespectsArrowPositionAndUnknownInkCannotShare()
    {
        Assert.True(R.CanCenterLinear(.008,.006,.003,false));
        Assert.False(R.CanCenterLinear(.008,.006,.003,true));
        Assert.Equal(new[]{0,1},R.VisualLayers(new[]{(.0,.01),(.06,.08)},new[]{.004,0d},.002));
    }

    [Fact]
    public void RailGroupsKeepTouchingAndNestedSpansTogether()
    {
        var groups=R.IndependentRails(new[]{(.04,.06),(.0,.03),(.01,.02),(.06,.08)}).ToArray();
        Assert.Equal(2,groups.Length);
        Assert.Equal(new[]{1,2},groups[0]);
        Assert.Equal(new[]{0,3},groups[1]);
    }

    [Fact]
    public void ProjectionTipsMaySupplyLayoutOnlyWhenBothWitnessesAgree()
    {
        var left=new[]{.216,.182};
        var right=new[]{.235,.182};
        Assert.True(R.TryArrowRail(right,left,left,.019,out var h,out var lo,out var hi));
        Assert.True(h);
        Assert.Equal(left[0],lo);
        Assert.Equal(right[0],hi);
        Assert.False(R.TryArrowRail(right,left,left,.038,out _,out _,out _));
        Assert.False(R.TryArrowRail(right,left,new[]{.232,.17},.019,out _,out _,out _));
        Assert.False(R.TryArrowRail(new[]{.235,.186},left,left,.019,out _,out _,out _));
        Assert.False(R.TryArrowRail(null,left,left,.019,out _,out _,out _));
    }

    [Fact]
    public void CenteredSwitchCannotJustifyTextBeyondTheArrows()
    {
        Assert.False(R.CenteredOnSpan(.12439,.20239,.11604));
        Assert.False(R.CenteredOnSpan(.12439,.22439,.11604));
        Assert.True(R.CenteredOnSpan(.20239,.12439,.16339));
        Assert.True(R.CenteredOnSpan(.110376,.127626,.11928));
        Assert.False(R.CenteredOnSpan(.110376,.127626,double.NaN));
    }

    [Theory]
    [InlineData(.185399,.182713,.216,.235,.008)]
    [InlineData(.071,.073,.123,.140,.006)]
    [InlineData(.115,.114,.030,.031,.012)]
    public void UsePaperRailInsteadOfOffsetInsertionPoint(double marker,double rail,double start,double end,double step)
    {
        var lines=new[]{(rail,end,start),(rail,start,end)};
        Assert.Equal(rail-marker,R.RailOffset(lines,marker,start,end,step),8);
        Assert.Equal(0,R.RailOffset(lines,marker,start+.1,end+.1,step));
        Assert.Equal(0,R.RailOffset(lines.Append((marker,start,end)),marker,start,end,step));
        Assert.Equal(0,R.RailOffset(lines,marker+step*2,start,end,step));
    }

    [Theory]
    [InlineData(.012,.030,.035,.009,.006)]
    [InlineData(.170,.155,.141,.013,.008)]
    [InlineData(-.005,.018,.01,.007,.010)]
    public void ExternalClearanceTestsBothEndsUsingTemplatePitch(double center,double a,double b,double width,double step)
    {
        var pitch=new R.LinearPitch(.012,step);
        var trial=R.ExteriorCenters(center,a,b,width,pitch).ToArray();
        Assert.True((trial[0]-a)*(center-a)<0);
        Assert.All(trial,x=>Assert.True(x+width/2<Math.Min(a,b) || x-width/2>Math.Max(a,b)));
        Assert.Empty(R.ExteriorCenters((a+b)/2,a,b,width,pitch));
        Assert.Equal(trial.Length,trial.Distinct().Count());
        Assert.Equal(step,Math.Abs(trial[2]-trial[0]),8);
    }

    [Theory]
    [InlineData(.012,.028,.007,.008)]
    [InlineData(.153,.141,.005,.006)]
    [InlineData(.090,.092,.009,.010)]
    public void ObstructedMiddleNeedsTwoClearExteriorChoices(double a,double b,double width,double step)
    {
        var pitch=new R.LinearPitch(.010,step);
        var mid=(a+b)/2;
        Assert.Empty(R.ExteriorCenters(mid,a,b,width,pitch));
        var ends=R.ExteriorCenters(mid,a,b,width,pitch,true).Take(2).ToArray();
        Assert.Contains(ends,x=>x-width/2>Math.Max(a,b));
        Assert.Contains(ends,x=>x+width/2<Math.Min(a,b));
        Assert.Empty(R.ExteriorCenters(mid,a,a,width,pitch,true));
        Assert.Empty(R.ExteriorCenters(double.NaN,a,b,width,pitch,true));
    }

    [Fact]
    public void PreserveCenterUntilAdjacentProjectionHasMoved()
    {
        Assert.False(R.CheckBeforeProjectionFit(false,false));
        Assert.True(R.CheckBeforeProjectionFit(false,true));
        Assert.True(R.CheckBeforeProjectionFit(true,false));
        Assert.True(R.CheckBeforeProjectionFit(true,true));
    }

    [Theory]
    [InlineData(0.785398163, .025, -.031)]
    [InlineData(-0.523598776, .017, .038)]
    [InlineData(2.35619449, -.032, -.026)]
    public void ObliquePitchLineChangesSideWithoutChangingTheMeasuredAxis(double angle,double x,double y)
    {
        var pitch=new R.LinearPitch(.01,.008);
        var moves=R.PitchSideMoves(angle,x,y,pitch).ToArray();
        var nx=-Math.Sin(angle);
        var ny=Math.Cos(angle);
        var offset=x*nx+y*ny;
        Assert.NotEmpty(moves);
        foreach(var m in moves)
        {
            Assert.Equal(0,m.X*ny-m.Y*nx,8);
            Assert.True(((x+m.X)*nx+(y+m.Y)*ny)*offset<0);
        }
        foreach(var m in R.PitchSideMoves(angle,x,y,pitch,true))
        {
            Assert.Equal(0,m.X*ny-m.Y*nx,8);
            Assert.True(((x+m.X)*nx+(y+m.Y)*ny)*offset>offset*offset);
        }
        Assert.Empty(R.PitchSideMoves(angle,0,0,pitch));
    }

    [Fact]
    public void MovingLinearDiameterRequiresSameWitnessCoordinates()
    {
        Assert.True(R.RetainsWitnesses((.122,.158),(.122,.158)));
        Assert.False(R.RetainsWitnesses((.122,.158),(.121,.157)));
        Assert.False(R.RetainsWitnesses(null,(.122,.158)));
        Assert.False(R.RetainsWitnesses((.122,.158),null));
        Assert.False(R.RetainsWitnesses((.122,.122),(.122,.122)));
    }

    [Theory]
    [InlineData(1,-1)]
    [InlineData(-1,1)]
    [InlineData(-1,-1)]
    [InlineData(1,1)]
    public void ObliquePitchReadingClearsBothWitnessBandsWithoutUnboundedGrowth(int x,int y)
    {
        var pitch=new R.LinearPitch(.010,.008);
        var unit=Math.Sqrt(.5);
        var safe=R.PitchCornerReach(.042,x*unit,y*unit,.026,.026,.040,true,pitch,.0035);
        Assert.InRange(safe,.058,.066);
        Assert.Equal(.042,R.PitchCornerReach(.042,0,1,.026,.026,.040,true,pitch,.0035));
        Assert.Equal(.042,R.PitchCornerReach(.042,unit,unit,.12,.12,.040,true,pitch,.0035));
        Assert.Equal(safe,R.PitchCornerReach(safe,unit,unit,.026,.026,.040,true,pitch,.0035));
        Assert.Equal(.042,R.PitchCornerReach(.042,unit,unit,.026,.026,.040,true,pitch,0));
    }

    [Fact]
    public void DiameterUsesActualFontFactorAndLeadingSpaceOnlyOffsetsInk()
    {
        var padded=R.DiameterInk("  Ø 25 ",.0035,.7);
        var bare=R.DiameterInk("Ø 25",.0035,.7);
        Assert.Equal(bare.Width,padded.Width,10);
        Assert.True(padded.Offset>0 && bare.Offset==0);
        Assert.Equal(bare.Width*2,R.DiameterInk("Ø 25",.0035,1.4).Width,10);
        Assert.Equal((0d,R.InkWidth("  Ø 25",.0035)),R.DiameterInk("  Ø 25",.0035,double.NaN));
    }

    [Theory]
    [InlineData(.025,0)]
    [InlineData(0,.025)]
    public void BlockedBoreKeepsWholeReadingBetweenTipsBeforeTryingExterior(double start,double end)
    {
        var positions=R.InteriorCenters(start,end,.009).ToArray();
        Assert.NotEmpty(positions);
        Assert.Contains(positions,x=>x<.0125);
        Assert.Contains(positions,x=>x>.0125);
        Assert.All(positions,x=>Assert.InRange(x,.0045,.0205));
        Assert.Empty(R.InteriorCenters(start,end,.025));
    }

    [Fact]
    public void ReorderNestedSpansBeforeAnyPlacement()
    {
        var spans=new[]{(.0,.05375),(.0,.00375),(.0,.02875),(.0,.01725)};
        var widths=new[]{.0123,.00782,.01006,.01006};
        Assert.Equal(new[]{3,0,2,1},R.VisualLayers(spans,widths));
        Assert.Equal(new[]{true,false,true,true},spans.Select((s,i)=>R.CanCenterLinear(s.Item2,widths[i])));
        Assert.False(R.CanCenterLinear(.010,double.NaN));
    }

    [Fact]
    public void ShortExternalReadingsDoNotCompeteForTheSameRail()
    {
        Assert.Equal(new[]{0,1},R.VisualLayers(new[]{(.0,.0055),(.0055,.0135)},new[]{.008,.008}));
        Assert.Equal(new[]{0,0},R.VisualLayers(new[]{(.0,.0055),(.075,.083)},new[]{.008,.008}));
    }

    [Fact]
    public void SharedEndNeedsSpaceForBothArrowheads()
    {
        var spans=new[]{(.0,.012),(.012,.029)};
        Assert.Equal(new[]{0,1},R.VisualLayers(spans,new[]{.004,.006},.003));
        Assert.Equal(new[]{0,0},R.VisualLayers(spans,new[]{.004,.006},.001));
    }

    [Theory]
    [InlineData("<NUM_INST> x <hw-fstsze>深<hw-threaddepth>",false,"<NUM_INST> x <hw-fstsze>深<hw-threaddepth>")]
    [InlineData("<NUM_INST> x <MOD-DIAM><hw-diam> THRU",true,"<NUM_INST> x <MOD-DIAM><hw-diam> THRU 圆周均布")]
    [InlineData("<MOD-DIAM><hw-diam> 贯穿",false,"<MOD-DIAM><hw-diam> 贯穿")]
    [InlineData("4 x M4深8",true,"4 x M4深8")]
    public void EditOnlyVariableBoundCalloutLiterals(string input,bool circle,string result)
    {
        Assert.Equal(result,R.NativePrefix(input,circle));
        Assert.Equal(result,R.NativePrefix(result,circle));
    }

    [Theory]
    [InlineData(true,true,true,3,0,true)]
    [InlineData(false,true,true,3,0,false)]
    [InlineData(true,false,true,3,0,false)]
    [InlineData(true,true,false,3,0,false)]
    [InlineData(true,true,true,0,0,false)]
    [InlineData(true,true,true,3,1,false)]
    public void EmptyImportRequiresNewEvidenceAndVerifiedSession(bool current,bool config,bool rebuilt,int views,int existing,bool retry) =>
        Assert.Equal(retry,R.RetryEmptyImport(current,config,rebuilt,views,existing));

    [Fact]
    public void FaceSharingRequiresOneExitPerPhysicalHole()
    {
        double[] At(double x,double y)=>new[]{x,y,0d,0d,0d,1d,.0033};
        var exits=new[]{At(1,0),At(0,1),At(-1,0),At(0,-1)};
        Assert.True(R.SameRingExits(exits,exits.Reverse().ToArray()));
        Assert.False(R.SameRingExits(exits,exits.Take(3).ToArray()));
        Assert.False(R.SameRingExits(exits,new[]{exits[0],exits[0],exits[2],exits[3]}));
        Assert.False(R.CanShareOpenings(true,false,true,exits,exits));
        Assert.False(R.CanShareOpenings(true,true,false,exits,exits));
    }
}