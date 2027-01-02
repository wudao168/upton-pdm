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
    public async Task MixedCyclesNeverPublishAHeadDeletionAsASilentGapAtThePageBoundary()
    {
        using var handler = new SplitFixture(2012, 1000, 46);
        using var http = new HttpClient(handler);
        var cycle = NewCycle();
        await Read(http, cycle);
        Assert.Equal(2, ((CheckpointStore)cycle.Store).Detach(onlyLargest: true, fromPage: 2));
        // 第 1 行被移除，末尾补录一行。总数相同，也没有重复 ID，但第 1001 行移动到了第 1 页。
        handler.Offset = 1;
        var resume = cycle with { RunId = Guid.NewGuid(), Resuming = true };
        await Assert.ThrowsAsync<ProcurementBatchesPendingException>(() => Read(http, resume));
        handler.ResetCounters();
        var result = await Read(http, resume with { RunId = Guid.NewGuid() });
        Assert.Equal(Enumerable.Range(2, 2012).Select(x => x.ToString()), result.Rows.Select(r => r.LineId));
        Assert.All(handler.Requests, item => Assert.Equal("MaterialDeliveryDocLine", item.Entity));
    }

    [Fact]
    public async Task ReconcileEveryEntityAndShipmentIncludingSeibanAndSourceLookups()
    {
        using var handler = new StagesFixture();
        using var http = new HttpClient(handler);
        var cycle = NewCycle();
        var expected = await Read(http, cycle);
        Assert.Equal(["PR", "PO", "RCV", "ISSUE", "DIRECT", "MISC", "TRANSFER"], expected.Rows.Select(row => row.RecordKind));
        Assert.NotNull(expected.Rows.Single(r => r.RecordKind == "PO").LatestDeliveryDate);
        ((CheckpointStore)cycle.Store).Detach();
        handler.Calls.Clear();
        var retry = cycle with { Resuming = true, RunId = Guid.NewGuid() };
        using var trace = new U9SyncTrace(new());
        var actual = await Read(http, retry);
        Assert.Equal(expected.Rows, actual.Rows);
        Assert.Equal(8, handler.Calls.Select(r => r.Entity).Distinct().Count());
        Assert.All(handler.Calls, r => Assert.False(r.Full));
        Assert.Equal(2, handler.Calls.Count(r => r.SourceList));
        Assert.Equal(9, trace.Snapshot().Single(t => t.Name == "核对后复用旧备料明细").Rows);
        handler.Calls.Clear();
        Assert.Equal(expected.Rows, (await Read(http, retry with { RunId = Guid.NewGuid() })).Rows);
        Assert.Empty(handler.Calls);
    }

    private sealed class StagesFixture : HttpMessageHandler
    {
        public ConcurrentQueue<(string Entity, bool Full, bool SourceList)> Calls { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            using var document = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            var body = document.RootElement;
            var entity = body.GetProperty("EntityFullName").GetString()!.Split('.').Last();
            var fields = body.GetProperty("ReturnFields").EnumerateArray().Select(f => f.GetString()).ToArray();
            var filters = body.GetProperty("Filters").EnumerateArray().Select(f => f.GetProperty("Field").GetString()).ToArray();
            var sourceList = fields.Length == 1;
            var project = filters.Contains("Project.Code");
            var missing = filters.Contains("ID");
            var code = new { Code = "P1", ID = "11" };
            var org = new { Code = "7" };
            var item = new { ItemCode = "A" };
            const string day = "2027-01-01";
            const int version = 1;
            object[] rows = entity switch
            {
                "IssueApplyDocLine" when project => [new { ID = 1, SysVersion = version, ModifiedOn = day,
                    IssueApplyDoc = new { ID = 10, Org = org }, Project = code, ItemInfo = new { ID = 7 } }],
                "PRLine" when project => [new { ID = 2, SysVersion = version, ModifiedOn = day, PR = new { DocNo = "PR", Org = org },
                    Project = code, Status = 2, ItemInfo = item, ReqQtyReqUOM = 3 }],
                "POLine" when sourceList => [new { ID = 3 }],
                "POLine" when project => [new { ID = 3, SysVersion = version, ModifiedOn = day, Status = 2, Project = code,
                    PurchaseOrder = new { DocNo = "PO", Org = org, DocumentType = new { ShortName = "PO01" } },
                    SrcDocInfo = new { SrcDocLine = new { EntityID = 2 } }, ItemInfo = item, PurQtyTU = 3, TotalRecievedQtyTU = 1 }],
                "RcvLine" when project => [new { ID = 4, SysVersion = version, ModifiedOn = day, Status = 4, Project = code,
                    Receivement = new { DocNo = "R", Org = org, RcvDocType = new { Code = "RCV01" } },
                    ConfirmDate = day, ItemInfo = item, RcvQtyTU = -2 }],
                "MaterialDeliveryDocLine" when sourceList => [new { ID = 6 }],
                "MaterialDeliveryDocLine" when project || missing => [new { ID = project ? 5 : 6, SysVersion = version, ModifiedOn = day,
                    MaterialDeliveryDoc = new { DocNo = "D", Org = org, IssueType = 0, DocState = 2, ConfirmDate = day },
                    SourceDoc = new { SrcDocLine = new { EntityID = 1, EntityType = "UFIDA.U9.IssueNew.IssueApplyBE.IssueApplyDocLine" },
                        SrcDoc = new { EntityID = 10 } }, ItemInfo = new { ID = 7, Code = "A" }, IssuedQtyUOM = 2, Project = project ? code : null }],
                "MiscShipmentL" when !project => [new { ID = 7, SysVersion = version, ModifiedOn = day,
                    MiscShip = new { DocNo = "M", Org = org, Status = 2, BusinessDate = day }, SeibanCode = "P1", ItemInfo = item, StoreUOMQty = 1 }],
                "TransferFormSL" when project => [new { ID = 8, SysVersion = version, ModifiedOn = day, TransferFormType = 1,
                    TransferFormL = new { TransferForm = new { DocNo = "T", Org = org, Status = 2, BusinessDate = day },
                        TransferFormType = 0, Project = new { ID = "12" } }, Project = code, ItemInfo = item, StoreUOMQty = 1 }],
                "POShipLine" => [new { ID = 9, SysVersion = version, ModifiedOn = day, POLine = new { ID = 3 }, DeliveryDate = day }],
                _ => []
            };
            if (rows.Length > 0)
                Calls.Enqueue((entity, fields.Contains("DocLineNo") || fields.Contains("IssueOrgSeibanNo") || fields.Contains("DeliveryDate") && entity == "POShipLine", sourceList));
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { ResCode = 0, TotalCount = rows.Length, Data = rows }) };
        }
    }

    [Fact]
    public async Task OldPagesRequireCurrentVersionsHeadersAndOrderAndNeverOverrideCurrentCheckpoints()
    {
        using var handler = new SplitFixture(4012, 1000, 46);
        using var http = new HttpClient(handler);
        var cycle = NewCycle();
        await Read(http, cycle);
        var store = (CheckpointStore)cycle.Store;
        Assert.Equal(5, store.Detach(onlyLargest: true, corrupt: 2));
        handler.ResetCounters();
        handler.RevisedId = 8;
        handler.CancelledId = 9;
        handler.MissingVersionId = 2001;
        handler.ReorderPage = 4;
        var resumed = cycle with { RunId = Guid.NewGuid(), Resuming = true };
        var actual = await Read(http, resumed);
        Assert.Equal([8, 9], handler.Requests.SelectMany(r => r.Ids).Order());
        Assert.Equal([2, 3], handler.Requests.Where(r => !r.Anchor && r.Ids.Length == 0).Select(r => r.Page));
        Assert.Equal(99, actual.Rows.Single(r => r.LineId == "8").MovementQuantity);
        Assert.DoesNotContain(actual.Rows, r => r.LineId == "9");
        handler.ResetCounters();
        var retry = await Read(http, resumed with { RunId = Guid.NewGuid() });
        Assert.Empty(handler.Requests);
        var expected = await Read(http, NewCycle());
        Assert.Equal(expected.Rows, actual.Rows);
        Assert.Equal(expected.Rows, retry.Rows);
    }

    [Fact]
    public async Task ChangedRowMissingDuringVerificationCannotPromoteAnOldPage()
    {
        using var handler = new SplitFixture(1002, 1000, 46);
        using var http = new HttpClient(handler);
        var cycle = NewCycle();
        await Read(http, cycle);
        ((CheckpointStore)cycle.Store).Detach();
        handler.RevisedId = 8;
        handler.OmitRow = true;
        handler.ResetCounters();
        var resumed = cycle with { RunId = Guid.NewGuid(), Resuming = true };
        await Assert.ThrowsAsync<ProcurementBatchesPendingException>(() => Read(http, resumed));
        Assert.Contains(handler.Requests, r => r.Entity == "TransferFormSL");
        handler.OmitRow = false;
        handler.ResetCounters();
        var retry = await Read(http, resumed with { RunId = Guid.NewGuid() });
        Assert.Equal(1002, retry.Rows.Count);
        Assert.Equal(99, retry.Rows.Single(r => r.LineId == "8").MovementQuantity);
        Assert.Equal(1, Assert.Single(handler.Requests, r => r.Anchor).Page);
        Assert.Equal([8], Assert.Single(handler.Requests, r => !r.Anchor).Ids);
    }

    [Theory]
    [InlineData(false, true, 1, "split")]
    [InlineData(true, false, 1, "split")]
    [InlineData(true, true, 2, "split")]
    [InlineData(true, true, 1, "different")]
    public async Task NewFullReadOrDifferentScopeDoesNotTrustOldCheckpoints(bool resume, bool enabled, int slot, string scope)
    {
        using var handler = new SplitFixture(19, 1000, 46);
        using var http = new HttpClient(handler);
        var cycle = NewCycle();
        await Read(http, cycle);
        ((CheckpointStore)cycle.Store).Detach();
        handler.ResetCounters();
        var result = await Read(http, cycle with { RunId = Guid.NewGuid(), ScopeKey = scope, Slot = slot,
            Resuming = resume, CheckpointsEnabled = enabled });
        Assert.Equal(19, result.Rows.Count);
        Assert.Equal(0, handler.IndexRows);
        Assert.Equal(19, handler.DetailRows);
    }

    [Fact]
    public async Task Detached105PagesAreReconciledOnceAroundSplitPage46()
    {
        using var handler = new SplitFixture(105123, 1000, 46);
        using var http = new HttpClient(handler);
        var cycle = NewCycle();
        var store = (CheckpointStore)cycle.Store;
        var codes = Enumerable.Range(1, 500).Select(n => $"P{n}").ToArray();
        var clock = Stopwatch.StartNew();
        var expected = (await Run(NewCycle())).Rows;
        Assert.Equal(105121, expected.Count);
        Report("control");

        handler.IssueFailure = true;
        handler.BadId = 45678;
        await Assert.ThrowsAsync<ProcurementBatchesPendingException>(() => Run(cycle, 0));
        Assert.Equal(105, store.Detach(onlyLargest: true));
        Report("seed");
        var resumed = cycle with { Resuming = true, RunId = Guid.NewGuid() };
        await Assert.ThrowsAsync<ProcurementBatchesPendingException>(() => Run(resumed));
        var indexes = handler.Requests.Where(r => r.Anchor && r.Page != 46).Select(r => r.Page).ToArray();
        var details = handler.DetailRows;
        Report("restore");
        handler.BadId = null;
        var actual = (await Run(resumed with { RunId = Guid.NewGuid() })).Rows;
        Report("fill");
        Assert.Equal(expected.Count, actual.Count);
        Assert.Equal(expected.Count, actual.Select(r => r.LineId).Distinct().Count());
        Assert.Equal(expected.Sum(r => r.MovementQuantity), actual.Sum(r => r.MovementQuantity));
        for (var i = 0; i < actual.Count; i++) Assert.Equal(expected[i], actual[i]);
        Console.WriteLine($"matched {actual.Count} rows, unique, total {actual.Sum(r => r.MovementQuantity)}");
        Assert.Equal(Enumerable.Range(1, 106).Where(i => i != 46), indexes);
        Assert.Equal(999, details);

        Task<U9ProcurementQueryResult> Run(ProcurementReadCycle state, int limit = 64) =>
            new U9OpenApiClient(http, procurementTuning: new() { SplitRequestLimit = limit })
                .QueryProcurementAsync("https://fixture.invalid", "/webapi/CommonEntity/Query", "token", "7", codes, default, cycle: state);

        void Report(string phase)
        {
            Console.WriteLine($"{phase}: {clock.ElapsedMilliseconds} ms, calls {handler.Requests.Count}, indexRows {handler.IndexRows}, detailRows {handler.DetailRows}, responseBytes {handler.Bytes}, cacheBytes {store.StoredBytes}");
            handler.ResetCounters();
            clock.Restart();
        }
    }
}
