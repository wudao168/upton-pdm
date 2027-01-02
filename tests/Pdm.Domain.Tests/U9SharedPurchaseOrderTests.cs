using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Upton.Pdm.Application;
using Upton.Pdm.Infrastructure;

namespace Upton.Pdm.Domain.Tests;

public sealed class U9SharedPurchaseOrderTests
{
    private static readonly DateOnly Day = new(2026, 12, 1);
    private static readonly U9AuthenticationRequest Authentication = new("https://fixture.invalid", "TEST", "7", "reader", "test", "test");

    [Theory]
    [InlineData(false, false, 1, 1)]
    [InlineData(true, false, 2, 0)]
    [InlineData(false, true, 2, 0)]
    public async Task ReusesOnlyCurrentRowsWithTheSameSourceAndAssociatedFields(bool moved, bool otherSource, int fullReads, int reused)
    {
        var baseline = await ReadAsync(false, moved, otherSource);
        var combined = await ReadAsync(true, moved, otherSource);
        Assert.Equal(baseline.Tracking, combined.Tracking);
        Assert.Equal(baseline.Analysis, combined.Analysis);
        Assert.Equal(2, combined.Analysis.Length);
        Assert.Equal(1, Assert.Single(combined.Tracking, row => row.RecordKind == "PO").PurchaseQuantity);
        Assert.Equal(2, baseline.FullReads);
        Assert.Equal(fullReads, combined.FullReads);
        Assert.Equal(reused, combined.Reused);
    }

    [Theory]
    [InlineData(30, 1)]
    [InlineData(61, 0)]
    public async Task StaggeredJobsCanReuseTheLastDatePartitionUntilItExpires(int delaySeconds, int reused)
    {
        var clock = new TestClock();
        var shared = new U9PurchaseOrderReadShare(new() { SharedPurchaseOrderSeconds = 60 }, clock);
        using var fixture = new Source(false);
        using var http = new HttpClient(fixture);
        fixture.CollectionDone.TrySetResult();
        var client = new U9OpenApiClient(http, purchaseOrders: shared);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = timeout.Token;
        Task<U9ProcurementQueryResult> TrackAsync() => client.QueryProcurementAsync(Authentication.BaseUrl,
            "/webapi/CommonEntity/Query", "token", "7", ["P1"], ct, purchaseOrderSource: Authentication);
        var initial = await TrackAsync();
        var collected = await client.QueryPurchaseAnalysisAsync(Authentication, Day, Day, ct);
        Assert.Equal(2, collected.Count);
        clock.AddSeconds(delaySeconds);
        using var trace = new U9SyncTrace(new());
        var after = await TrackAsync();
        Assert.Equal(initial.Rows, after.Rows);
        Assert.Equal(3 - reused, fixture.FullReads);
        Assert.Equal(reused, trace.Snapshot().SingleOrDefault(stage => stage.Name == "复用标准采购单明细")?.Rows ?? 0);
    }

    private static async Task<(U9ProcurementSourceRow[] Tracking, PurchaseAnalysisLine[] Analysis, int FullReads, long Reused)> ReadAsync(
        bool sharing, bool moved, bool otherSource)
    {
        var tuning = new U9ProcurementSyncTuning();
        var shared = sharing ? new U9PurchaseOrderReadShare(tuning, TimeProvider.System) : null;
        using var fixture = new Source(moved);
        using var http = new HttpClient(fixture);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = deadline.Token;
        using var trace = new U9SyncTrace(new());
        var tracking = new U9OpenApiClient(http, procurementTuning: tuning, purchaseOrders: shared)
            .QueryProcurementAsync(Authentication.BaseUrl, "/webapi/CommonEntity/Query", "token", "7", ["P1"], ct,
                purchaseOrderSource: Authentication);
        await fixture.TrackingStarted.Task.WaitAsync(ct);
        var analysisSource = otherSource ? Authentication with { EnterpriseCode = "OTHER" } : Authentication;
        var analysis = await new U9OpenApiClient(http, purchaseOrders: shared).QueryPurchaseAnalysisAsync(analysisSource, Day, Day, ct);
        fixture.CollectionDone.TrySetResult();
        var read = await tracking;
        return (read.Rows.ToArray(), analysis.ToArray(), fixture.FullReads,
            trace.Snapshot().SingleOrDefault(stage => stage.Name == "复用标准采购单明细")?.Rows ?? 0);
    }

    private sealed class Source(bool moved) : HttpMessageHandler
    {
        public TaskCompletionSource TrackingStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource CollectionDone { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int fullReads;
        public int FullReads => fullReads;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Method == HttpMethod.Get) return Response("token");
            using var input = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            var body = input.RootElement;
            var entity = body.GetProperty("EntityFullName").GetString()!;
            if (entity.EndsWith(".IssueApplyDocLine", StringComparison.Ordinal))
            {
                TrackingStarted.TrySetResult();
                await CollectionDone.Task.WaitAsync(ct);
            }
            if (!entity.EndsWith(".POLine", StringComparison.Ordinal)) return Response(Array.Empty<object>());
            var filters = body.GetProperty("Filters").EnumerateArray().Select(filter => filter.GetProperty("Field").GetString()).ToArray();
            var collection = filters.Contains("PurchaseOrder.BusinessDate");
            var project = filters.Contains("Project.Code");
            if (body.GetProperty("ReturnFields").EnumerateArray().Any(field => field.GetString() == "PurQtyTU") && (collection || project))
                Interlocked.Increment(ref fullReads);
            object[] rows = collection ? [Row(1, "P1", "A"), Row(2, "P2", "B")] : project ? [Row(1, "P1", moved ? "新的项目名称" : "A")] : [];
            return Response(rows);
        }

        private static HttpResponseMessage Response(object data) => new(HttpStatusCode.OK) { Content = JsonContent.Create(new { ResCode = 0, Data = data }) };

        private static object Row(int id, string project, string name) => new
        {
            ID = id, SysVersion = 1, ModifiedOn = "2026-12-01 09:00:00", CreatedOn = "2026-12-01 08:00:00", DocLineNo = 1,
            PurchaseOrder = new { ID = id, Org = new { Code = "7" }, DocNo = $"PO{id}", BusinessDate = "2026-12-01 00:00:00",
                DocumentType = new { ShortName = "PO01", Code = "PO01" }, PurOper = new { Name = "采购员" }, AC = new { Code = "CNY" } },
            Project = new { Code = project, ShortName = name }, SeiBanCode = "", Status = 2, PurQtyTU = 1, NetMnyAC = 123m,
            ItemInfo = new { ItemCode = "M1", ItemName = "样件" }, TradeUOM = new { Code = "001", Name = "件" }
        };
    }

    private sealed class TestClock : TimeProvider
    {
        private DateTimeOffset now = new(2026, 12, 1, 8, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => now;
        public void AddSeconds(int seconds) => now = now.AddSeconds(seconds);
    }
}
