using Upton.Pdm.Application;
using Upton.Pdm.Domain;
using Upton.Pdm.Infrastructure;
using Microsoft.Extensions.Options;
using MySqlConnector;
using Dapper;
using Microsoft.Extensions.Logging.Abstractions;

namespace Upton.Pdm.Domain.Tests;

public sealed class ReleaseReviewProgressTests
{
    private static readonly Guid TaskId = Guid.NewGuid();
    private static readonly DateTimeOffset Start = DateTimeOffset.Parse("2026-12-26T09:30:00+08:00");
    private static ReviewTarget Target(string key, string kind = "item", int ms = 2000) =>
        new(key, kind, Guid.NewGuid(), "零件", "机加工", ms);

    [Fact]
    public void FrozenRowsAndAllDrawingSheetsHaveSeparateMinimums()
    {
        var plan = new ReleaseReviewPlan(TaskId, new(), [Target("A","drawing",5000),Target("B"),Target("C")]);
        var data = new ReviewLedger();
        ReviewCursor? cursor = null;
        ReviewProgress Pulse(int time,string key,int page=1)
        {
            var update=plan.Pulse(cursor,data,new("one",key,page,key=="A"?3:1,plan.Revision),Start.AddMilliseconds(time));
            cursor=update.Cursor;
            return update.Result;
        }
        Assert.Equal(9000,plan.Describe(data).RemainingMs);
        Pulse(0,"A");
        for (var i=1;i<=7;i++) Pulse(i*1000,"A");
        Assert.Equal(8000,plan.Describe(data).RemainingMs);
        Pulse(8000,"A",2);
        Pulse(10000,"A",3);
        var next=Pulse(12000,"B");
        Assert.False(next.Complete);
        Assert.True(next.Delta);
        Assert.Equal(2,next.Entries.Count);
        Assert.Equal(4000,next.RemainingMs);
        Assert.False(Pulse(14000,"C").Complete);
        Assert.True(Pulse(16000,"C").Complete);
        Assert.Throws<PdmRuleException>(()=>plan.Pulse(cursor,data,new("one","A",2,1,plan.Revision),Start));
        Assert.Throws<PdmConflictException>(()=>plan.Pulse(cursor,data,new("one","A",1,1,plan.Revision),Start));
        Assert.Throws<PdmConflictException>(()=>plan.Pulse(cursor,data,new("one","C",Revision:"prior"),Start));
    }

    [Fact]
    public void SwitchingAccountWindowsPausingAndTimeoutNeverAccumulateInParallel()
    {
        var plan = new ReleaseReviewPlan(TaskId, new(), [Target("A"),Target("B")]);
        var data = new ReviewLedger();
        ReviewCursor? cursor = null;
        ReviewProgress Pulse(int seconds, string session, string? key)
        {
            var update=plan.Pulse(cursor,data,new(session,key,Revision:plan.Revision),Start.AddSeconds(seconds));
            cursor=update.Cursor;
            return update.Result;
        }
        Pulse(0,"web","A");
        Pulse(1,"desktop","A");
        Pulse(2,"web","B");
        Assert.Equal(0,Pulse(3,"desktop","B").ElapsedMs);
        Pulse(4,"desktop","B");
        Pulse(5,"desktop",null);
        Pulse(6,"desktop","A");
        Assert.Equal(1000,Pulse(240,"desktop","A").ElapsedMs);
        Assert.Equal(3000,Pulse(242,"desktop","B").ElapsedMs);
        Assert.False(Pulse(243,"desktop","node").Complete);
        Assert.True(Pulse(244,"desktop","node").Complete);
        Assert.Equal(5000,plan.Describe(data).ElapsedMs);
    }

    [Fact]
    public void OneHundredTwentySixRowsTakeAtLeastSixHundredThirtySecondsWithFiveSecondSetting()
    {
        var plan = new ReleaseReviewPlan(TaskId, new(ItemSeconds:5),
            Enumerable.Range(1,126).Select(n=>Target(n.ToString(),ms:5000)));
        var data = new ReviewLedger();
        ReviewCursor? cursor = null;
        var elapsed=0;
        foreach(var n in Enumerable.Range(1,126))
        {
            for(int j=0;j<5;j++)
            {
                var update=plan.Pulse(cursor,data,new("web",n.ToString(),Revision:plan.Revision),Start.AddSeconds(elapsed++));
                cursor=update.Cursor;
                Assert.False(update.Result.Complete);
            }
            if(n==50 || n==100) Assert.True(plan.Describe(data).RemainingMs>0);
        }
        var done=plan.Pulse(cursor,data,new("web","126",Revision:plan.Revision),Start.AddSeconds(elapsed)).Result;
        Assert.True(done.Complete);
        Assert.Equal(630000,done.ElapsedMs);
    }

    private sealed class Clock : TimeProvider
    {
        public int Seconds;
        public override DateTimeOffset GetUtcNow()=>Start.AddSeconds(Seconds);
    }

    [Fact]
    public async Task TwoReusedDrawingsThreeSummaryRowsAndTwoSignersAreIndependent()
    {
        var clock=new Clock();
        var repository=BusinessTestRepository.Create(clock);
        var service=new ReleaseReviewService(repository,clock);
        var project=Guid.NewGuid();
        var id=Guid.NewGuid();
        var row=new BomItem(Guid.NewGuid(),project,BomKind.NonStandard,1,"M01","支架",1,"001","45","规格","A",true);
        var rows=new[]{row,row with { Id=Guid.NewGuid() },row with {Id=Guid.NewGuid(),DrawingNumber="M02"},
            row with {Id=Guid.NewGuid(),DrawingNumber="",Material="SUS304",CopiedFromBomItemId=row.Id}};
        var docs=Enumerable.Range(1,2).Select(n=>new ReleaseDrawingReviewItem(Guid.NewGuid(),Guid.NewGuid(),"file","图"+n,"token"+n,
            [rows[n].Id],false,"Pending",[])).ToArray();
        var package=new ReleasePackage(id,project,"审核回归",ReleasePackageState.Approval,null,"","",
            [new(TaskId,id,ApprovalStage.Approval,"reviewer",null,null,null,null)],Start,null,null)
        {
            Scope=ReleaseScope.NonStandardWithDrawing,NonStandardBomSnapshot=rows,DrawingReview=new(1,docs){RoundId=Guid.NewGuid()}
        };
        var first=await service.PulseAsync(package,TaskId,"reviewer",new("browser"),default);
        Assert.Equal(5,first.Total);
        Assert.Equal(16000,first.RemainingMs);
        await Assert.ThrowsAsync<PdmRuleException>(()=>service.RequireDrawingAsync(package,TaskId,docs[0].DocumentId,"reviewer",default));
        await Assert.ThrowsAsync<PdmRuleException>(()=>service.RequireNodeAsync(package,TaskId,"reviewer",default));
        foreach(var item in first.Entries)
        {
            for(var n=0;n<=item.RequiredMs/1000;n++)
            {
                await service.PulseAsync(package,TaskId,"reviewer",new("browser",item.Key,Revision:first.Revision),default);
                if (n<item.RequiredMs/1000) clock.Seconds++;
            }
        }
        var resumed=await new ReleaseReviewService(repository,clock).StatusAsync(package,TaskId,"REVIEWER",default);
        Assert.True(resumed.Complete);
        Assert.Equal(16000,resumed.ElapsedMs);
        Assert.False((await service.StatusAsync(package,TaskId,"second",default)).Complete);
        await service.RequireDrawingAsync(package,TaskId,docs[0].DocumentId,"reviewer",default);
        await Assert.ThrowsAsync<PdmRuleException>(()=>service.RequireNodeAsync(package,TaskId,"reviewer",default));
        var signed=package with { DrawingReview=package.DrawingReview with
        {
            Items=docs.Select(doc=>doc with { Notes=[new ReleaseDrawingReviewNote("Confirmed","","reviewer","审核人",Start,doc.VersionId)
                { ApprovalTaskId=TaskId,RoundId=package.DrawingReview.RoundId,Token=doc.Token }] }).ToArray()
        }};
        Assert.True((await service.RequireNodeAsync(signed,TaskId,"reviewer",default)).Complete);
        await Assert.ThrowsAsync<PdmRuleException>(()=>service.RequireNodeAsync(signed,TaskId,"second",default));
        var updated=package with{NonStandardBomSnapshot=rows.Select(r=>r.Id==rows[3].Id?r with{Material="铜"}:r).ToArray()};
        Assert.Equal(2000,(await service.StatusAsync(updated,TaskId,"reviewer",default)).RemainingMs);
        await Assert.ThrowsAsync<PdmConflictException>(()=>service.PulseAsync(updated,TaskId,"reviewer",
            new("browser",first.Entries[0].Key,Revision:first.Revision),default));
    }

    [PrivateBomMySqlFact]
    public async Task MySqlReviewSessionSerializesConcurrentPulsesAndSurvivesReopen()
    {
        var pipe=Environment.GetEnvironmentVariable("UPLM_MV_TEST_PIPE");
        var builder=new MySqlConnectionStringBuilder
        {
            Server=".",ConnectionProtocol=MySqlConnectionProtocol.NamedPipe, PipeName=pipe,
            UserID="root",SslMode=MySqlSslMode.Disabled,GuidFormat=MySqlGuidFormat.Binary16,Pooling=false,AllowUserVariables=true
        };
        await using var server = new MySqlConnection(builder.ConnectionString);
        await server.OpenAsync();
        Assert.Equal(1, await server.QuerySingleAsync<int>("SELECT @@skip_networking"));
        var schema = $"review_qa_{Guid.NewGuid():N}";
        await server.ExecuteAsync($"CREATE DATABASE `{schema}`");
        try
        {
            builder.Database = schema;
            var options = Options.Create(new PdmDatabaseOptions { Provider = "MySql", ConnectionString = builder.ConnectionString });
            await new MySqlMigrationRunner(options, NullLogger<MySqlMigrationRunner>.Instance, TimeProvider.System).RunAsync(default);
            await VerifyReviewSession(() => new MySqlPdmRepository(options, TimeProvider.System));
        }
        finally
        {
            await server.ExecuteAsync($"DROP DATABASE `{schema}`");
        }
    }

    private static async Task VerifyReviewSession(Func<IReleaseReviewStore> open)
    {
        var plan=new ReleaseReviewPlan(TaskId,new(),[Target("A","drawing",5000)]);
        var actor=Guid.NewGuid().ToString();
        Task<ReviewProgress> Advance(int second)=>open().RecordReviewAsync(TaskId,actor,
            (prior,data)=>plan.Pulse(prior,data,new("desktop","A",Revision:plan.Revision),Start.AddSeconds(second)),default);
        await Advance(0);
        await Task.WhenAll(Enumerable.Range(0,4).Select(_=>Advance(1)));
        Assert.Equal(1000,plan.Describe(await open().ReadReviewAsync(TaskId,actor,default)).ElapsedMs);
        Assert.False((await Advance(3)).Complete);
        Assert.True((await Advance(5)).Complete);
        Assert.Equal(5000,(await open().ReadReviewAsync(TaskId,actor,default)).ElapsedMs);
        Assert.Equal(0,(await open().ReadReviewAsync(Guid.NewGuid(),actor,default)).ElapsedMs);
    }
}
