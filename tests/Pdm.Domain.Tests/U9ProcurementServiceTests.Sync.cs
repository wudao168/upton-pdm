using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;
using Upton.Pdm.Infrastructure;

namespace Upton.Pdm.Tests;

public sealed partial class U9ProcurementServiceTests
{
    [Fact]
    public async Task ProcurementProgressIdentifiesTheLiveBranchAndNeverReturnsAnotherBatch()
    {
        var timings = new U9ProcurementTimings();
        Assert.Null(timings.Progress(Guid.Empty));
        U9ProcurementProgress? first = null;
        using var fixture = await SyncFixture.CreateAsync((n, _) =>
        {
            if (n == 1) first = timings.Progress(timings.RunId);
            return Response(n == 3 ? Requisition : Empty);
        });
        var run = await fixture.RunAsync(timings: timings);
        Assert.NotNull(first);
        Assert.Equal(1, first.ProjectCount);
        Assert.Equal("领料申请", first.Stage);
        Assert.Equal(0, first.Pages);
        var page = Assert.Single(first.Pending);
        Assert.Equal("项目号", page.Scope);
        Assert.Equal(1, page.Page);
        Assert.Null(timings.Progress(Guid.NewGuid()));
        var final = Assert.IsType<U9ProcurementProgress>(timings.Progress(run.Id));
        Assert.True(final.Pages >= 14);
        Assert.Equal(1, final.Rows);
        Assert.Equal(final.Pages, final.Stages.Sum(s => s.Pages));
        Assert.Equal(final.Rows, final.Stages.Sum(s => s.Rows));
        Assert.Empty(final.Pending);
        Assert.Contains(final.Stages, s => s.Name == "采购入库");
        Assert.Contains(final.Stages, s => s.Name == "提交快照");
        Assert.DoesNotContain("P1", JsonSerializer.Serialize(final));
        Assert.Single(first.Pending);
    }

    [Fact]
    public async Task ProcurementRetryOnlyReissuesInterruptedPageAndReadsHeadersOnce()
    {
        var page = JsonSerializer.Serialize(new { ResCode = 0, Data = Enumerable.Range(1, new U9ProcurementSyncTuning().PageSize).Select(id => new { ID = id }) });
        using var fixture = await SyncFixture.CreateAsync((n, _) => n switch
        {
            1 => Response(page),
            2 => throw new HttpRequestException(HttpRequestError.ConnectionError, "test connection reset"),
            5 => Response(Requisition),
            _ => Response(Empty)
        });
        var timings = new U9ProcurementTimings();
        var run = await fixture.RunAsync(timings: timings);
        Assert.True(timings.Committed);
        Assert.Equal(run.Id, timings.RunId);
        using var summary = JsonDocument.Parse(timings.Summary());
        var stage = summary.RootElement.GetProperty("Apply.Project");
        Assert.Equal(2, stage.GetProperty("Pages").GetInt32());
        Assert.Equal(1, timings.Progress(run.Id)!.Retries);
        Assert.Equal(3, stage.GetProperty("Requests").GetInt32());
        Assert.Equal(1, stage.GetProperty("Retries").GetInt32());
        Assert.Equal(250, stage.GetProperty("BackoffMs").GetInt32());
        Assert.True(summary.RootElement.TryGetProperty("Snapshot", out _));
        Assert.True(summary.RootElement.TryGetProperty("Audit", out _));
        Assert.Equal(U9InventorySyncStatus.Succeeded, run.Status);
        Assert.Equal(run.Id, (await fixture.Store.GetSettingsAsync(default)).CurrentSnapshotRunId);
        Assert.Equal(run, await fixture.Service.GetLatestRunAsync(default));
        Assert.Equal(1, run.StoredRowCount);
        Assert.Equal(1, run.ProjectCount);
        Assert.Equal(1, fixture.Projects.Headers);
        Assert.Equal(1, fixture.Projects.Audits);
        Assert.Equal(1, fixture.Handler.LoginCount);
        Assert.Equal(17, fixture.Handler.Pages.Count);
        Assert.Equal(fixture.Handler.Pages[1], fixture.Handler.Pages[2]);
        using var retried = JsonDocument.Parse(fixture.Handler.Pages[2]);
        Assert.Equal(2, retried.RootElement.GetProperty("PageIndex").GetInt32());
        Assert.Equal("NEW", Assert.Single(await fixture.Store.ListForProjectAsync("P1", null, default)).MaterialCode);
    }

    [Theory]
    [InlineData(403, "", 1)]
    [InlineData(200, """{"ResCode":500,"ResMsg":"SQL: sensitive raw exception"}""", 1)]
    [InlineData(200, """{"ResCode":0}""", 1)]
    [InlineData(200, """{"ResCode":0,"Data":null}""", 1)]
    [InlineData(503, "", 3)]
    public async Task IncompleteOrDeniedReadKeepsSnapshotAndDoesNotRepeatSuccessfulPages(int status, string body, int attempts)
    {
        using var fixture = await SyncFixture.CreateAsync((n, _) => n switch
        {
            1 or 2 => Response(Empty),
            3 => Response(Requisition),
            _ => new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent(body) }
        });
        var timings = new U9ProcurementTimings();
        await Assert.ThrowsAsync<PdmRuleException>(() => fixture.RunAsync(timings: timings));
        Assert.False(timings.Committed);
        Assert.Contains("\"Failure\"", timings.Summary());
        Assert.DoesNotContain("sensitive", timings.Summary());
        Assert.DoesNotContain("\"Snapshot\"", timings.Summary());
        Assert.Equal(1, fixture.Handler.LoginCount);
        Assert.Equal(3 + attempts, fixture.Handler.Pages.Count);
        Assert.Single(fixture.Handler.Pages.Skip(3).Distinct());
        await fixture.AssertUnchangedAsync();
    }

    [Fact]
    public async Task AuthenticationFailureDoesNotRetryLoginOrIssueQueries()
    {
        using var fixture = await SyncFixture.CreateAsync((_, _) => Response(Empty));
        fixture.Handler.FailLogin = true;
        await Assert.ThrowsAsync<PdmRuleException>(() => fixture.RunAsync());
        Assert.Equal(1, fixture.Handler.LoginCount);
        Assert.Empty(fixture.Handler.Pages);
        await fixture.AssertUnchangedAsync();
    }

    [Fact]
    public async Task ShutdownDuringQueryStopsRetriesAndRetainsPreviousSnapshot()
    {
        using var cancel = new CancellationTokenSource();
        using var fixture = await SyncFixture.CreateAsync((_, _) =>
        {
            cancel.Cancel();
            throw new HttpRequestException(HttpRequestError.ResponseEnded, "test interruption");
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fixture.RunAsync(cancel.Token));
        Assert.Single(fixture.Handler.Pages);
        await fixture.AssertUnchangedAsync(U9InventorySyncStatus.Interrupted);
    }

    [Fact]
    public async Task NoProjectScopeCannotClearSnapshotWhileExplicitEmptyCollectionsCan()
    {
        using var fixture = await SyncFixture.CreateAsync((_, _) => Response(Empty));
        fixture.Projects.Enabled = false;
        await Assert.ThrowsAsync<PdmRuleException>(() => fixture.RunAsync());
        Assert.Equal(0, fixture.Handler.LoginCount);
        await fixture.AssertUnchangedAsync();
        fixture.Projects.Enabled = true;
        Assert.Equal(0, (await fixture.RunAsync()).StoredRowCount);
        Assert.Equal(14, fixture.Handler.Pages.Count);
        Assert.Empty(await fixture.Store.ListForProjectAsync("P1", null, default));
    }

    [Fact]
    public async Task AuditFailureDoesNotReclassifyCommittedSnapshotOrRetry()
    {
        using var fixture = await SyncFixture.CreateAsync((n, _) => Response(n == 3 ? Requisition : Empty));
        fixture.Projects.FailAudit = true;
        await Assert.ThrowsAsync<IOException>(() => fixture.RunAsync());
        var committed = Assert.IsType<U9ProcurementSyncRun>(await fixture.Service.GetLatestRunAsync(default));
        Assert.Equal(U9InventorySyncStatus.Succeeded, committed.Status);
        await fixture.Store.SaveRunAsync(committed with { Status = U9InventorySyncStatus.Failed }, default);
        Assert.Equal(committed, await fixture.Service.GetLatestRunAsync(default));
        Assert.Equal(committed.Id, (await fixture.Store.GetSettingsAsync(default)).CurrentSnapshotRunId);
        Assert.Equal(1, fixture.Projects.Audits);
        Assert.Equal(1, fixture.Handler.LoginCount);
    }

    [Fact]
    public async Task HistoricalDiagnosticIsNotAUserMessage()
    {
        using var fixture = await SyncFixture.CreateAsync((_, _) => Response(Empty));
        var now = DateTimeOffset.UtcNow;
        await fixture.Store.SaveRunAsync(new(Guid.NewGuid(), "Scheduled", U9InventorySyncStatus.Failed,
            0, 0, 0, "SQL: sensitive raw exception", now, now), default);
        var latest = await fixture.Service.GetLatestRunAsync(default);
        Assert.Contains("请稍后刷新", latest!.LastError);
        Assert.DoesNotContain("sensitive", latest.LastError);
    }

    [Fact]
    public async Task ExpiredSessionRenewsOnlyCurrentPageAndDoesNotLoseOtherEntities()
    {
        using var fixture = await SyncFixture.CreateAsync((n, _) => Response(n switch
        {
            3 => Requisition,
            4 => """{"ResCode":402}""",
            _ => Empty
        }));
        var run = await fixture.RunAsync();
        Assert.Equal(2, fixture.Handler.LoginCount);
        Assert.Equal(16, fixture.Handler.Pages.Count);
        Assert.Equal(fixture.Handler.Pages[3], fixture.Handler.Pages[4]);
        Assert.Equal("NEW", Assert.Single(await fixture.Store.ListForProjectAsync("P1", null, default)).MaterialCode);
        Assert.Equal(run.CompletedAt, (await fixture.Store.GetLatestRunAsync(default))!.SnapshotAt);
    }

    [Fact]
    public async Task RepeatedExpirationFailsClosedAndKeepsSuccessfulSnapshotTime()
    {
        using var fixture = await SyncFixture.CreateAsync((_, _) => Response("""{"ResCode":402}"""));
        await Assert.ThrowsAsync<PdmRuleException>(() => fixture.RunAsync());
        Assert.Equal(2, fixture.Handler.LoginCount);
        Assert.Equal(2, fixture.Handler.Pages.Count);
        await fixture.AssertUnchangedAsync();
    }

    [Fact]
    public async Task ActivePagingCanExceedFifteenMinutesButIdleReadIsInterrupted()
    {
        var clock = new PageClock();
        using var active = await SyncFixture.CreateAsync((n, _) =>
        {
            clock.Advance(3);
            return Response(n == 3 ? Requisition : Empty);
        }, clock);
        var completed = await active.RunAsync();
        Assert.Equal(TimeSpan.FromMinutes(45), completed.CompletedAt - completed.StartedAt);
        Assert.Equal(U9InventorySyncStatus.Succeeded, completed.Status);
        using var idle = await SyncFixture.CreateAsync((_, token) =>
        {
            clock.Advance(16);
            token.ThrowIfCancellationRequested();
            return Response(Empty);
        }, clock);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => idle.RunAsync());
        await idle.AssertUnchangedAsync(U9InventorySyncStatus.Interrupted);
    }

    [Theory]
    [InlineData("""{"ResCode":0,"Data":[]}""")]
    [InlineData("""{"ResCode":0,"Data":[{"ID":"999"}]}""")]
    [InlineData("""{"ResCode":0,"Data":[{"ID":"202","SrcDocInfo":{"SrcDocLine":{"EntityID":"999"}}}]}""")]
    public async Task MissingOrChangedSourceDetailCannotReplaceSnapshot(string detail)
    {
        using var fixture = await SyncFixture.CreateAsync((n, _) => Response(n switch
        {
            3 => Requisition,
            7 => """{"ResCode":0,"Data":[{"ID":"202"}]}""",
            8 => detail,
            _ => Empty
        }));
        await Assert.ThrowsAsync<PdmRuleException>(() => fixture.RunAsync());
        Assert.Equal(8, fixture.Handler.Pages.Count);
        await fixture.AssertUnchangedAsync();
    }

    [Fact]
    public async Task OutOfScopeReceiptCannotReplaceSnapshot()
    {
        const string outside = """
            {"ResCode":0,"Data":[{"ID":"21","DocLineNo":"1","Receivement":{"DocNo":"IN","Org":{"Code":"7"},"RcvDocType":{"Code":"RCV01"}},
              "Status":"已入库","Project":{"Code":"OTHER"},"ItemInfo":{"ItemCode":"M1"},"ConfirmDate":"2026-12-30","RcvQtyTU":2}]}
            """;
        using var fixture = await SyncFixture.CreateAsync((n, _) => Response(n == 7 ? outside : Empty));
        var error = await Assert.ThrowsAsync<PdmRuleException>(() => fixture.RunAsync());
        Assert.Contains("超出项目范围", error.Message);
        await fixture.AssertUnchangedAsync();
    }

    private sealed class PageClock : TimeProvider
    {
        private DateTimeOffset now = DateTimeOffset.UtcNow;
        private PageTimer? timer;
        public override DateTimeOffset GetUtcNow() => now;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
            => timer = new PageTimer(this, callback, state, now + dueTime);
        public void Advance(int minutes)
        {
            now = now.AddMinutes(minutes);
            timer?.Tick(now);
        }
        private sealed class PageTimer(PageClock clock, TimerCallback callback, object? state, DateTimeOffset due) : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) { due = clock.now + dueTime; return true; }
            public void Tick(DateTimeOffset time) { if (time >= due) callback(state); }
            public void Dispose() => due = DateTimeOffset.MaxValue;
            public ValueTask DisposeAsync() { Dispose(); return default; }
        }
    }

    private const string Empty = """{"ResCode":0,"Data":[]}""";
    private const string Requisition = """{"ResCode":0,"Data":[{"ID":"101","DocLineNo":"1","PR":{"DocNo":"PR1","Org":{"Code":"7"}},"Status":"已核准","ItemInfo":{"ItemCode":"NEW","ItemName":"备件"},"Project":{"Code":"P1"},"ReqQtyReqUOM":"4"}]}""";

    private static HttpResponseMessage Response(string body) =>
        new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private sealed class SyncFixture : IDisposable, IU9SecretProtector
    {
        public InMemoryU9ProcurementRepository Store { get; } = new();
        public SyncHandler Handler { get; }
        public ProjectReader Projects { get; }
        public U9ProcurementService Service { get; }
        private readonly Guid originalId = Guid.NewGuid();
        private readonly HttpClient http;

        private SyncFixture(SyncHandler handler, InMemoryMaterialRepository materials, ProjectReader reader, TimeProvider clock)
        {
            Handler = handler;
            Projects = reader;
            http = new HttpClient(handler);
            // 本组按请求序号模拟分页和重试。并发用例按实体匹配响应。
            var client = new U9OpenApiClient(http, procurementTuning: new() { MaxConcurrentQueries = 1 });
            Service = new(Store, materials, (IPdmRepository)reader, new InMemoryProjectPlanningRepository(),
                this, client, client, clock);
        }

        public static async Task<SyncFixture> CreateAsync(Func<int, CancellationToken, HttpResponseMessage> onPage, TimeProvider? clock = null)
        {
            var materials = new InMemoryMaterialRepository(TimeProvider.System);
            await materials.SaveIntegrationConfigurationAsync(new("https://fixture.invalid", "test", "7", "test",
                "test", "test", "", "", false, null, null), default);
            var reader = (ProjectReader)DispatchProxy.Create<IPdmRepository, ProjectReader>();
            reader.Project = Assert.Single(await new InMemoryPdmRepository(TimeProvider.System).ListProjectsAsync(default)) with { Code = "P1" };
            var fixture = new SyncFixture(new SyncHandler(onPage), materials, reader, clock ?? TimeProvider.System);
            await fixture.Store.ReplaceSnapshotAsync(fixture.originalId, [new("7", "PR", "1", null, "PR0", 1, 2, false,
                null, "OLD", "原明细", null, null, "P1", null, null, 1, 1, 0, 0, null, null, null)], DateTimeOffset.UtcNow, default);
            return fixture;
        }

        public Task<U9ProcurementSyncRun> RunAsync(CancellationToken token = default, U9ProcurementTimings? timings = null) =>
            Service.SynchronizeAsync("fixture", "Scheduled", token, timings);

        public async Task AssertUnchangedAsync(U9InventorySyncStatus expected = U9InventorySyncStatus.Failed)
        {
            Assert.Equal(originalId, (await Store.GetSettingsAsync(default)).CurrentSnapshotRunId);
            Assert.Equal("OLD", Assert.Single(await Store.ListForProjectAsync("P1", null, default)).MaterialCode);
            var run = Assert.IsType<U9ProcurementSyncRun>(await Service.GetLatestRunAsync(default));
            Assert.Equal(expected, run.Status);
            Assert.Equal(Assert.Single(await Store.ListForProjectAsync("P1", null, default)).RefreshedAt, run.SnapshotAt);
            Assert.DoesNotContain("sensitive", run.LastError);
            Assert.Matches("[\\u4e00-\\u9fff]", run.LastError);
            Assert.Equal(0, Projects.Audits);
        }

        public string Protect(string secret) => secret;
        public string Unprotect(string ciphertext) => ciphertext;
        public void Dispose() => http.Dispose();
    }

    public class ProjectReader : DispatchProxy
    {
        public Project Project { get; set; } = null!;
        public bool Enabled { get; set; } = true;
        public bool FailAudit { get; set; }
        public int Headers { get; private set; }
        public int Audits { get; private set; }
        protected override object Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            switch (targetMethod!.Name)
            {
                case nameof(IPdmRepository.ListProjectHeadersAsync):
                    Headers++;
                    return Task.FromResult<IReadOnlyList<Project>>([Project with { IsActive = Enabled }]);
                case nameof(IPdmRepository.AppendAuditAsync):
                    Audits++;
                    if (FailAudit) throw new IOException("fixture audit interruption");
                    return Task.CompletedTask;
                default: throw new InvalidOperationException("不应读取项目统计或重复发起业务请求。");
            }
        }
    }

    private sealed class SyncHandler(Func<int, CancellationToken, HttpResponseMessage> onPage) : HttpMessageHandler
    {
        public int LoginCount { get; private set; }
        public bool FailLogin { get; set; }
        public List<string> Pages { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.RequestUri!.AbsolutePath == "/webapi/OAuth2/AuthLogin")
            {
                LoginCount++;
                return FailLogin ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) : Response("""{"ResCode":0,"Data":"test"}""");
            }
            Assert.Equal("/webapi/CommonEntity/Query", request.RequestUri.AbsolutePath);
            Pages.Add(await request.Content!.ReadAsStringAsync(ct));
            return onPage(Pages.Count, ct);
        }
    }
}
