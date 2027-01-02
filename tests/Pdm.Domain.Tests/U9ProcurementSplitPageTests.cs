using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Upton.Pdm.Application;
using Upton.Pdm.Infrastructure;

namespace Upton.Pdm.Domain.Tests;

public sealed partial class U9ProcurementBatchContinuationTests
{
    [Fact]
    public async Task Issue46ResumesOnlyTheMissingRowAndMatchesACompleteRead()
    {
        using var handler = new SplitFixture(105123, 1000, 46);
        using var http = new HttpClient(handler);
        var client = new U9OpenApiClient(http);
        var cycle = NewCycle();
        var codes = Enumerable.Range(1, 500).Select(n => $"P{n}").ToArray();
        var watch = Stopwatch.StartNew();
        var expected = (await Run(NewCycle())).Rows;
        Assert.Equal(105121, expected.Count);
        Report("control");

        handler.IssueFailure = true;
        handler.BadId = 45678;
        await Assert.ThrowsAsync<ProcurementBatchesPendingException>(() => Run(cycle));
        var sizes = handler.Requests.Where(r => r.Ids.Contains(45678)).Select(r => r.Size).ToArray();
        Assert.Contains(handler.Requests, r => r.Page == 106);
        Assert.Contains(handler.Requests, r => r.Entity == "TransferFormSL");
        Report("isolate");
        Assert.Equal([500, 100, 10, 1], sizes);

        var resumed = cycle with { Resuming = true, RunId = Guid.NewGuid() };
        await Assert.ThrowsAsync<ProcurementBatchesPendingException>(() => Run(resumed));
        AssertRetry();
        Report("still-unavailable");
        handler.BadId = null;
        var actual = (await Run(resumed with { RunId = Guid.NewGuid() })).Rows;
        AssertRetry();
        Report("backfill");
        Assert.Equal(expected.Count, actual.Count);
        Assert.Equal(expected.Count, actual.Select(r => r.LineId).Distinct().Count());
        Assert.Equal(expected.Sum(r => r.MovementQuantity), actual.Sum(r => r.MovementQuantity));
        for (var i = 0; i < expected.Count; i++) Assert.Equal(expected[i], actual[i]);

        void AssertRetry()
        {
            Assert.All(handler.Requests, r => Assert.True(r.Entity == "MaterialDeliveryDocLine" &&
                (r.Anchor && r.Page == 46 || r.Ids.SequenceEqual([45678]))));
            Assert.Single(handler.Requests, r => !r.Anchor);
        }
        void Report(string phase)
        {
            Console.WriteLine($"{phase}: {watch.ElapsedMilliseconds} ms, requests {handler.Requests.Count}, anchors {handler.Requests.Count(r => r.Anchor)}, groups {handler.Requests.Count(r => r.Ids.Length > 0)}");
            handler.Requests.Clear();
            watch.Restart();
        }
        Task<U9ProcurementQueryResult> Run(ProcurementReadCycle state) =>
            client.QueryProcurementAsync("https://fixture.invalid", "/webapi/CommonEntity/Query", "token", "7", codes, default, cycle: state);
    }

    [Theory]
    [InlineData(1005, true)]
    [InlineData(1000, false)]
    [InlineData(31, false)]
    public async Task SplitRestoresPageOrderEvenOnShortFinalPage(int total, bool http)
    {
        using var handler = new SplitFixture(total, 1000, 1) { IssueFailure = true, HttpFailure = http };
        using var client = new HttpClient(handler);
        var result = await Read(client, NewCycle());
        Assert.Equal(Enumerable.Range(1, total).Select(i => i.ToString()), result.Rows.Select(r => r.LineId));
        Assert.Equal(2, handler.AnchorCalls);
        Assert.Equal(total >= 1000 ? 2 : 1, handler.Requests.Count(r => r.Ids.Length > 0));
    }

    [Theory]
    [InlineData("duplicate")]
    [InlineData("omit")]
    [InlineData("version")]
    [InlineData("reorder")]
    [InlineData("anchor")]
    [InlineData("limit")]
    public async Task UnverifiedSplitNeverCompletesAndLaterStagesContinue(string fault)
    {
        using var handler = new SplitFixture(1003, 1000, 1)
        {
            IssueFailure = true, DuplicateRow = fault == "duplicate", OmitRow = fault == "omit",
            ChangeVersion = fault == "version", ChangeOrder = fault == "reorder",
            FailAnchor = fault == "anchor", FailAllDetails = fault == "limit"
        };
        using var client = new HttpClient(handler);
        var cycle = NewCycle();
        await Assert.ThrowsAsync<ProcurementBatchesPendingException>(() => Read(client, cycle, limit: 6));
        Assert.Contains(handler.Requests, r => r.Entity == "TransferFormSL");
        Assert.Contains(handler.Requests, r => r.Entity == "MaterialDeliveryDocLine" && r.Page == 2);
        var attempts = handler.Requests.Count(r => r.Anchor || r.Ids.Length > 0);
        Assert.InRange(attempts, 1, 6);
        if (handler.FailAnchor) Assert.Equal(2, attempts);
        if (handler.FailAllDetails) Assert.Equal(5, attempts);
        handler.IssueFailure = handler.DuplicateRow = handler.OmitRow = handler.ChangeVersion = handler.ChangeOrder = false;
        var result = await Read(client, cycle with { Resuming = true, RunId = Guid.NewGuid() });
        Assert.Equal(1003, result.Rows.Count);
    }

    [Fact]
    public async Task FullSizeIndex500UsesOnlyCorrespondingHalfPages()
    {
        using var handler = new SplitFixture(4613, 100, 46) { IssueFailure = true, FailFullIndex = true };
        using var http = new HttpClient(handler);
        var client = new U9OpenApiClient(http, procurementTuning: new() { PageSize = 100, SplitBatchSizes = [50, 10, 1] });
        var result = await client.QueryProcurementAsync("https://fixture.invalid", "/webapi/CommonEntity/Query", "token", "7",
            ["P1"], default, cycle: NewCycle());
        Assert.Equal(Enumerable.Range(1, 4613).Select(i => i.ToString()), result.Rows.Select(r => r.LineId));
        Assert.Equal([(46, 100), (91, 50), (92, 50), (91, 50), (92, 50)], handler.Requests.Where(r => r.Anchor).Select(r => (r.Page, r.Size)));
    }

    [Fact]
    public async Task ResumeRechecksChangedHeaderAndRejectsShiftedMembership()
    {
        using var handler = new SplitFixture(38, 1000, 1) { IssueFailure = true, BadId = 37 };
        using var http = new HttpClient(handler);
        var cycle = NewCycle();
        await Assert.ThrowsAsync<ProcurementBatchesPendingException>(() => Read(http, cycle));
        Assert.Equal([38, 8, 1], handler.Requests.Where(r => r.Ids.Contains(37)).Select(r => r.Size));
        handler.Requests.Clear();
        handler.CancelledId = 11;
        handler.BadId = null;
        var result = await Read(http, cycle with { Resuming = true, RunId = Guid.NewGuid() });
        Assert.Equal(37, result.Rows.Count);
        Assert.DoesNotContain(result.Rows, r => r.LineId == "11");
        Assert.Equal([11, 37], handler.Requests.SelectMany(r => r.Ids).Order());

        cycle = NewCycle();
        handler.BadId = 37;
        await Assert.ThrowsAsync<ProcurementBatchesPendingException>(() => Read(http, cycle));
        handler.BadId = null;
        handler.ChangeOrder = true;
        await Assert.ThrowsAsync<ProcurementBatchesPendingException>(() => Read(http, cycle with { Resuming = true, RunId = Guid.NewGuid() }));
        handler.ChangeOrder = false;
        Assert.Equal(37, (await Read(http, cycle with { Resuming = true, RunId = Guid.NewGuid() })).Rows.Count);
    }

    [Fact]
    public async Task CancellingAnInnerGroupPreservesPriorSuccessfulLevel()
    {
        using var stop = new CancellationTokenSource();
        using var handler = new SplitFixture(1003, 1000, 1) { IssueFailure = true, BadId = 812, StopDuringHundreds = stop };
        using var http = new HttpClient(handler);
        var cycle = NewCycle();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Read(http, cycle, stop.Token));
        handler.Requests.Clear();
        handler.BadId = null;
        handler.StopDuringHundreds = null;
        var actual = await Read(http, cycle with { Resuming = true, RunId = Guid.NewGuid() });
        Assert.Equal(1003, actual.Rows.Count);
        Assert.Equal(Enumerable.Range(501, 500), handler.Requests.SelectMany(r => r.Ids));
    }

    private static Task<U9ProcurementQueryResult> Read(HttpClient http, ProcurementReadCycle cycle,
        CancellationToken ct = default, int limit = 64) =>
        new U9OpenApiClient(http, procurementTuning: new() { SplitRequestLimit = limit })
            .QueryProcurementAsync("https://fixture.invalid", "/webapi/CommonEntity/Query", "token", "7", ["P1"], ct, cycle: cycle);

    private static ProcurementReadCycle NewCycle() => new(new CheckpointStore(), Guid.NewGuid(), Guid.NewGuid(), "split", null, true, false, 168)
    {
        CheckpointsEnabled = true, DeferUnavailableBatches = true
    };
}

internal sealed class SplitFixture(int count, int pageSize, int failedPage) : HttpMessageHandler
{
    public bool IssueFailure { get; set; }
    public int? BadId { get; set; }
    public bool HttpFailure { get; set; }
    public bool FailAnchor { get; set; }
    public bool FailFullIndex { get; set; }
    public bool FailAllDetails { get; set; }
    public bool ChangeOrder { get; set; }
    public bool ChangeVersion { get; set; }
    public bool OmitRow { get; set; }
    public bool DuplicateRow { get; set; }
    public int? CancelledId { get; set; }
    public int? RevisedId { get; set; }
    public int? MissingVersionId { get; set; }
    public int? ReorderPage { get; set; }
    public int Offset { get; set; }
    public long Bytes { get; private set; }
    public long IndexRows { get; private set; }
    public long DetailRows { get; private set; }
    public void ResetCounters()
    {
        Requests.Clear();
        Bytes = IndexRows = DetailRows = 0;
    }
    public CancellationTokenSource? StopDuringHundreds { get; set; }
    public int AnchorCalls { get; private set; }
    public ConcurrentQueue<(string Entity, int Page, int Size, bool Anchor, int[] Ids)> Requests { get; } = new();

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        if (request.RequestUri!.AbsolutePath == "/webapi/OAuth2/AuthLogin")
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { ResCode = 0, Data = "test-token" }) };
        Assert.Equal("/webapi/CommonEntity/Query", request.RequestUri.AbsolutePath);
        using var doc = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
        var body = doc.RootElement;
        var entity = body.GetProperty("EntityFullName").GetString()!.Split('.').Last();
        var filters = body.GetProperty("Filters").EnumerateArray().ToArray();
        var page = body.GetProperty("PageIndex").GetInt32();
        var size = body.GetProperty("PageSize").GetInt32();
        var fields = body.GetProperty("ReturnFields");
        var anchor = entity == "MaterialDeliveryDocLine" && !fields.EnumerateArray().Any(field => field.GetString() == "DocLineNo");
        var ids = filters.Where(f => f.GetProperty("Field").GetString() == "ID")
            .SelectMany(f => f.GetProperty("Value").GetString()!.Split(',')).Select(int.Parse).ToArray();
        Requests.Enqueue((entity, page, size, anchor, ids));
        if (entity != "MaterialDeliveryDocLine" || !filters.Any(f => f.GetProperty("Field").GetString() == "Project.Code"))
            return Reply([], 0);
        if (ids.Length > 0)
        {
            Assert.Equal(1, page);
            Assert.True(size == ids.Length || size == pageSize);
            Assert.Equal(2, filters.Length);
        }
        else if (!anchor) Assert.Equal(pageSize, size);
        if (anchor) AnchorCalls++;
        if (ids.Length == 100 && StopDuringHundreds is not null)
        {
            StopDuringHundreds.Cancel();
            ct.ThrowIfCancellationRequested();
        }
        if (IssueFailure && (anchor && (FailAnchor || FailFullIndex && size == pageSize) ||
            ids.Length == 0 && page == failedPage && !anchor ||
            ids.Length > 0 && (FailAllDetails || BadId.HasValue && ids.Contains(BadId.Value))))
            return HttpFailure ? new(HttpStatusCode.InternalServerError) : new(HttpStatusCode.OK)
                { Content = JsonContent.Create(new { ResCode = 500, ResMsg = "调用的目标发生了异常" }) };
        var first = (page - 1) * size;
        var members = ids.Length > 0 ? ids.Reverse().ToArray() : Enumerable.Range(first + 1 + Offset, Math.Clamp(count - first, 0, size)).ToArray();
        if (anchor && AnchorCalls > 1 && ChangeOrder) Array.Reverse(members);
        if (ids.Length == 0 && page == ReorderPage) Array.Reverse(members);
        if (ids.Length > 0 && OmitRow) members = members.Skip(1).ToArray();
        if (ids.Length > 1 && DuplicateRow) members[0] = members[1];
        if (anchor) IndexRows += members.Length;
        else DetailRows += members.Length;
        return Reply(members.Select(Row).ToArray(), ids.Length == 0 ? count : ids.Length);

        object Row(int id)
        {
            int? version = id == MissingVersionId ? null : id == RevisedId || ids.Length > 0 && ChangeVersion ? 2 : 1;
            const string date = "2027-01-01";
            if (fields.GetArrayLength() == 3) return new { ID = id, SysVersion = version, ModifiedOn = date };
            var header = new { Org = new { Code = "7" }, DocNo = $"CRKD-{id}", DocState = id == 45001 ? "开立" : "已审核",
                Cancel = new { Canceled = id == 45002 || id == CancelledId }, IssueType = "材料出库", ConfirmDate = date };
            var project = new { Code = "P1" };
            var item = new { Code = "M001", Name = "材料" };
            var unit = new { Name = "件" };
            if (anchor) return new { ID = id, SysVersion = version, ModifiedOn = date, MaterialDeliveryDoc = header,
                Project = project, ItemInfo = item, IssueUOM = unit };
            return new { ID = id, SysVersion = version, ModifiedOn = date, DocLineNo = 10, MaterialDeliveryDoc = header,
                Project = project, ItemInfo = item, IssueUOM = unit, IssuedQtyUOM = id == RevisedId ? 99 : 1 + id % 9 };
        }
    }
    private HttpResponseMessage Reply(object[] rows, int total)
    {
        var body = JsonSerializer.SerializeToUtf8Bytes(new { ResCode = 0, TotalCount = total, Data = rows });
        Bytes += body.Length;
        return new(HttpStatusCode.OK) { Content = new ByteArrayContent(body) };
    }
}
