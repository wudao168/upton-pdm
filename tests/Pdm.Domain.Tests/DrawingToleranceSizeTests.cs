using Rules=Upton.Pdm.SolidWorks.Drawing.DrawingAnnotationRules;

namespace Upton.Pdm.Domain.Tests;

public sealed class DrawingToleranceSizeTests
{
    [Fact]
    public void OnlyEqualChamfersReportDocumentConventionWithoutForcingText()
    {
        var angle=System.Math.PI/4;
        Assert.Null(Rules.ChamferConventionFinding(angle,true));
        Assert.Null(Rules.ChamferConventionFinding(System.Math.PI/12,false));
        Assert.Null(Rules.ChamferConventionFinding(double.NaN,null));
        Assert.Contains("未采用 C 格式",Rules.ChamferConventionFinding(angle,false));
        Assert.Contains("未能读取",Rules.ChamferConventionFinding(angle,null));
    }

    [Fact]
    public void NativeCategoriesKeepIndependentFontHeightAndWidth()
    {
        Assert.Equal(Enumerable.Range(29,6).Append(36).Select(n=>"SW"+n),Rules.TemplateAnnotationRules.Select(s=>s.Split(' ')[0]));
        Assert.True(Rules.MatchesDocumentFont("宋体",.005,.8,"宋体",.005,.8));
        Assert.False(Rules.MatchesDocumentFont("宋体",.005,.8,"宋体",.0035,.8));
        Assert.False(Rules.MatchesDocumentFont("宋体",.005,.8,"宋体",.005,.7));
        Assert.False(Rules.MatchesDocumentFont(null,.005,.8,null,.005,.8));
    }

    [Fact]
    public void SettingsAreReadFromTheDocumentAndNotFromWidthFactor()
    {
        Assert.Equal(Enumerable.Range(25,4).Append(35).Select(n=>"SW"+n),Rules.ToleranceSizeRules.Select(s=>s.Split(' ')[0]));
        var scale=new Rules.ToleranceSize(false,true,.7);
        Assert.True(scale.Matches(.0035,.00245));
        Assert.False(scale.Matches(.0035,.0035));
        Assert.True(new Rules.ToleranceSize(false,true,.6).Matches(.005,.003));
        Assert.True(new Rules.ToleranceSize(false,false,.002).Matches(.004,.002));
        Assert.True(new Rules.ToleranceSize(true,false,.7).Matches(.004,.004));
        Assert.False(new Rules.ToleranceSize(false,true,double.NaN).Valid);
        Assert.False(default(Rules.ToleranceSize).Matches(.0035,0));
    }

    [Fact]
    public void ChamferCommandRequiresTrueSharedEndpointAndPicksInsideAdjacentEdge()
    {
        double[] a={.160165,.14103,.006},b={.158165,.14303,.006},c={.158165,.15903,.006};
        var lead=Rules.ChamferLeadPick(a,b,b,c,1);
        Assert.NotNull(lead);
        Assert.Equal(.158165,lead.Value.X,8);
        Assert.Equal(.14603,lead.Value.Y,8);
        Assert.Equal(lead,Rules.ChamferLeadPick(b,a,c,b,1));
        Assert.Null(Rules.ChamferLeadPick(a,b,new[]{b[0],b[1],0},c,1));
        Assert.Null(Rules.ChamferLeadPick(a,b,c,c,1));
        Assert.Null(Rules.ChamferLeadPick(a,b,a,b,1));
        Assert.Null(Rules.ChamferLeadPick(a,b,b,c,0));
        Assert.Null(Rules.ChamferLeadPick(a,b,b,new[]{.158165,double.NaN,.006},1));
    }

    [Fact]
    public void OuterCornerGuardExcludesSteps()
    {
        bool Allowed(double[] p,double[] q)=>Rules.ExternalChamferCorner(p,q,.05937,.124278,.18937,.224278,2);
        double[] a={.18537,.224278},b={.18937,.220278};
        Assert.True(Allowed(a,b));
        Assert.True(Allowed(b,a));
        Assert.True(Allowed(new[]{.05937,.128278},new[]{.06337,.124278}));
        Assert.False(Allowed(b,new[]{.18537,.216278}));
        Assert.False(Allowed(new[]{.05937,.224278},b));
        Assert.False(Allowed(new[]{double.NaN,.224278},b));
        Assert.False(Rules.ExternalChamferCorner(new[]{.1614,.0429},new[]{.1604,.0419},
            .0814,.0297,.1614,.0617,1)); // 05-01 中段台阶
    }

    [Fact]
    public void ChamferCommandNeedsOwnedInputLockAndBothPopupChecks()
    {
        Assert.True(Rules.CanReblockForChamfer(false,true,true));
        Assert.False(Rules.CanReblockForChamfer(false,true,false));
        Assert.False(Rules.CanReblockForChamfer(false,false,true));
        Assert.False(Rules.CanReblockForChamfer(true,true,true));
        Assert.True(Rules.CanStartChamferPick(true,true,true));
        Assert.False(Rules.CanStartChamferPick(false,true,true));
        Assert.False(Rules.CanStartChamferPick(true,false,true));
        Assert.False(Rules.CanStartChamferPick(true,true,false));
    }

    [Fact]
    public void StepRequiresAnInwardShoulderAndARealMidpoint()
    {
        double[] p={.1614,.0427,.0395},q={.1604,.0417,.0395},r={.1614,.0607,.0395};
        bool Allowed(double[] a,double[] b,double[] c,double[] d)=>
            Rules.ExposedStepChamfer(a,b,c,d,.0814,.0297,.1614,.0617,1);
        double[] s={.0824,.0417,.0395};
        Assert.True(Allowed(p,q,q,s));
        Assert.True(Allowed(q,p,s,q));
        Assert.False(Allowed(p,q,p,r)); // 与外轮廓重叠的竖边
        Assert.False(Allowed(p,q,q,new[]{.1614,.0417,.0395}));
        Assert.False(Allowed(p,q,q,new[]{.1604,.031,.0395}));
        Assert.False(Allowed(p,q,p,new[]{.1414,.0427,.0395}));
        Assert.False(Allowed(p,q,new[]{.1604,.0417,.039},s));
        Assert.False(Allowed(p,q,q,new[]{.1514,.0417,.039}));
        var offset=new[]{.18,.023,0,.1615,.0428,0};
        Assert.False(Rules.CenteredChamferRoute(offset,p,q,1));
        Assert.Equal(.848528,1000*Rules.ChamferMidpointOffset(offset,p,q)!.Value,6);
        Assert.Null(Rules.ChamferMidpointOffset(null,p,q));
        Assert.True(Rules.CenteredChamferRoute(new[]{.18,.0231,0,.1609,.0422,0},p,q,1));
    }

    [Fact]
    public void NormalStepLeaderCanEndBeforeTheFirstOrdinateWithoutClippingItsArrow()
    {
        var normal=Math.Sqrt(.5);
        double[] path={.166556854,.036543146,0,.1609,.0422,0};
        var width=Rules.ChamferArrowWidth(new[]{path[3],path[4],0,normal,-normal,0,.0035,.00108,1,0,0,1});
        Assert.Equal(.0035,width);
        Assert.Equal(0,Rules.ChamferArrowWidth(path));
        Assert.Equal(0,Rules.ChamferArrowWidth(null));
        var sites=Rules.ChamferClearancePositions(path[0],path[1],path[3],path[4],normal,-normal,
            .006,.008,path,width);
        Assert.Contains(sites,s=>s.Y>.0372+Rules.LeaderTextClearance &&
            (s.X-path[3])/normal>.0035 &&
            Rules.NormalChamferPath(normal,-normal,new[]{s.X,s.Y,0,path[3],path[4],0}));
    }

    [Fact]
    public void RebuiltChamferCannotUseAnExtensionOrANonNormalElbow()
    {
        double[] route={.213643149,.239655739,0,.18737,.222278038,0};
        double[] a={.18537,.224278038},b={.18937,.220278038};
        var n=Rules.ChamferNormal(b[0]-a[0],b[1]-a[1],.063,.048);
        Assert.True(Rules.CenteredChamferRoute(route,a,b,2));
        Assert.False(Rules.NormalChamferPath(n.X,n.Y,route));
        var site=Rules.ChamferClearancePositions(route[0]+.00285,route[1]+.002,.18737,.222278038,
            n.X,n.Y,.006,.008,route).First();
        var moved=new[]{site.X-.00285,site.Y-.002,0,route[3],route[4],0};
        Assert.True(Rules.NormalChamferPath(n.X,n.Y,moved));
        Assert.True(Rules.CenteredChamferRoute(moved,a,b,2));
        var start=new[]{.160165,.14103};
        var end=new[]{.158165,.14303};
        Assert.True(Rules.CenteredChamferRoute(new[]{.15,.13,0,.159165,.14203,0},start,end,1));
        Assert.False(Rules.CenteredChamferRoute(new[]{.15,.13,0,.160365,.14083,0},start,end,1));
        Assert.False(Rules.CenteredChamferRoute(new[]{.15,.13,0,.159265,.14213,0},start,end,1));
    }

    [Fact]
    public void FixedNativeExtensionCanMoveTextButDoesNotPassMidpointAudit()
    {
        var from=new[]{.160165,.14103};
        var to=new[]{.158165,.14303};
        var path=new[]{.186638,.158208,0,.160365,.14083,0};
        var moved=new[]{.142849,.121963,0,.160365,.14083,0};
        Assert.True(Rules.CanMoveChamferText(path,moved,from,to,1));
        Assert.False(Rules.ChamferTipOnEdge(moved,from,to,1));
        var sites=Rules.ChamferClearancePositions(.189487,.160245,.159165,.14203,-.707,-.707,.006,.008,path).ToArray();
        // 左侧竖向尺寸界线位于 148.165 mm，文字肩要完整落在界线右侧。
        Assert.Contains(sites,s=>s.X-.002849>.148165 && s.Y+.002037<.14103);
        var p=sites.First();
        Assert.True(Rules.NormalChamferPath(-.707,-.707,new[]{p.X+.002849,p.Y-.002037,0,path[3],path[4],0}));
        moved[3]+=.00001;
        Assert.False(Rules.CanMoveChamferText(path,moved,from,to,1));
        path[3]=moved[3];
        Assert.False(Rules.CanMoveChamferText(path,moved,from,to,1));
        path[3]=moved[3]=.161165;
        path[4]=moved[4]=.14003;
        Assert.False(Rules.CanMoveChamferText(path,moved,from,to,1));
    }

    [Fact]
    public void FitCodeHasItsOwnRunAndDocumentSize()
    {
        Assert.Equal(new[]{2},Rules.FitRuns(new[]{"<MOD-DIAM>","5 ","H7 ","+"," ","0.012","0"," 通孔"}));
        Assert.Equal(new[]{1},Rules.FitRuns(new[]{"5 ","H7 ","+"," ","0.012","0"," X -3 贯穿"}));
        Assert.Equal(new[]{1},Rules.FitRuns(new[]{"25","H8/f7"}));
        Assert.Empty(Rules.FitRuns(new[]{"M6","4-C2","R3.3","M10x1.0深12","2 x ","M6"}));
        var fit=new Rules.ToleranceSize(false,true,.5);
        Assert.True(fit.Matches(.0035,.00175));
        Assert.False(fit.Matches(.0035,.00245));
    }

    [Fact]
    public void BothDeviationsAndZeroAreMeasuredIndependentlyOfFitText()
    {
        Assert.Equal(new[]{5,6},Rules.DeviationDigits(new[]{"2 x ","<MOD-DIAM>","5 ","+"," ","0.012","0"," 通孔"}));
        Assert.Equal(new[]{5,6},Rules.DeviationDigits(new[]{"<MOD-DIAM>","7.9 ","H7 ","+"," ","0.015","0"}));
        Assert.Equal(new[]{1,3},Rules.DeviationDigits(new[]{"10","0","−","0.03"}));
        Assert.Equal(new[]{2,4},Rules.DeviationDigits(new[]{"10","+","0,01","-","0,02"}));
        Assert.Equal(new[]{1},Rules.DeviationDigits(new[]{"10","±0.01"}));
        Assert.Empty(Rules.DeviationDigits(new[]{"6 x ","<MOD-DIAM>","3.4 通孔","<HOLE-SPOT>","6","<HOLE-DEPTH>","3.4"}));
        Assert.Empty(Rules.DeviationDigits(new[]{"4-C2","2-M6","H7","12"}));
    }
}
