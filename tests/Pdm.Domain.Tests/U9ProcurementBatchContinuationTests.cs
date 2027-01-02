using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Upton.Pdm.Application;
using Upton.Pdm.Infrastructure;

namespace Upton.Pdm.Domain.Tests;

public sealed partial class U9ProcurementBatchContinuationTests
{
    [Theory]
    [InlineData("开立", false)]
    [InlineData("开立", true)]
    [InlineData("0", false)]
    [InlineData("0", true)]
    public async Task OpenIssueDoesNotCountAsPostedMovement(string status, bool currentListOnly)
    {
        using var handler = new IssueFixture { FailIssuePage = false, IssueStatusOverride = status };
        using var http = new HttpClient(handler);
        var client = new U9OpenApiClient(http, procurementTuning: new() { PageSize = 2, ScopeBatchSize = 1 });
        var cycle = currentListOnly ? null : new ProcurementReadCycle(new CheckpointStore(), Guid.NewGuid(), Guid.NewGuid(), "fixture", null, true, false, 168)
        {
            CheckpointsEnabled = true, DeferUnavailableBatches = true
        };
        var listScope = currentListOnly ? new ProcurementListScope("P1", null, ["M001"]) : null;

        var result = await client.QueryProcurementAsync("https://fixture.invalid", "/webapi/CommonEntity/Query", "token", "7",
            currentListOnly ? ["P1"] : ["P1", "P2"], default, cycle: cycle, listScope: listScope);

        Assert.True(result.Success);
        Assert.Equal(currentListOnly ? ["101", "102", "104", "105"] : new[] { "101", "102", "104", "105", "201" },
            result.Rows.Select(row => row.LineId));
        Assert.All(result.Rows, row => Assert.Equal(1m, row.MovementQuantity));
    }

    [Fact]
    public async Task InvalidIssueDataDoesNotInvalidateEarlierStages()
    {
        using var handler = new IssueFixture { FailIssuePage = false, IssueStatusOverride = "异常状态" };
        using var http = new HttpClient(handler);
        var client = new U9OpenApiClient(http, procurementTuning: new() { PageSize = 2, ScopeBatchSize = 1 });
        var cycle = new ProcurementReadCycle(new CheckpointStore(), Guid.NewGuid(), Guid.NewGuid(), "fixture", null, true, false, 168)
        {
            CheckpointsEnabled = true, DeferUnavailableBatches = true
        };

        await Assert.ThrowsAsync<ProcurementBatchesPendingException>(() => Run(cycle));
        Assert.Contains(handler.Requests, request => request.Entity == "IssueApplyDocLine");
        Assert.Contains(handler.Requests, request => request.Entity == "PRLine");
        Assert.Contains(handler.Requests, request => request.Entity == "TransferFormSL");

        handler.Requests.Clear();
        handler.IssueStatusOverride = null;
        var repaired = await Run(cycle with { RunId = Guid.NewGuid(), Resuming = true });
        Assert.Equal(6, repaired.Rows.Count);
        Assert.NotEmpty(handler.Requests);
        Assert.All(handler.Requests, request => Assert.Equal("MaterialDeliveryDocLine", request.Entity));

        Task<U9ProcurementQueryResult> Run(ProcurementReadCycle state) =>
            client.QueryProcurementAsync("https://fixture.invalid", "/webapi/CommonEntity/Query", "token", "7", ["P1", "P2"], default,
                cycle: state);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SkipsFailedPageAndContinuesThroughLaterPagesWithoutRecheckingSavedPages(bool failAgain)
    {
        using var handler = new IssueFixture();
        using var http = new HttpClient(handler);
        // 关闭拆分时仍允许整页跳过、逐页续传。
        var tuning = new U9ProcurementSyncTuning { PageSize = 2, ScopeBatchSize = 1, SplitRequestLimit = 0 };
        var client = new U9OpenApiClient(http, procurementTuning: tuning);
        var store = new CheckpointStore();
        var cycle = new ProcurementReadCycle(store, Guid.NewGuid(), Guid.NewGuid(), "fixture", null, true, false, 168)
        {
            CheckpointsEnabled = true, DeferUnavailableBatches = true
        };
        using (var trace = new U9SyncTrace(new()))
        {
            var error = await Assert.ThrowsAsync<ProcurementBatchesPendingException>(() => Run(cycle));
            Assert.Contains("1 个批次待补读", error.Message);
            Assert.Equal(1, trace.Snapshot().Single(stage => stage.Name == "待补读的采购批次").Rows);
        }
        Assert.Contains(handler.Requests, request => request.Entity == "MaterialDeliveryDocLine" && request.Scope == "Project.Code" && request.Project == "P2");
        Assert.Contains(handler.Requests, request => request.Entity == "MaterialDeliveryDocLine" && request.Project == "P1" && request.Page == 3);
        Assert.Contains(handler.Requests, request => request.Entity == "MiscShipmentL");
        Assert.Contains(handler.Requests, request => request.Entity == "TransferFormSL");

        var retry = cycle with { RunId = Guid.NewGuid(), Resuming = true };
        if (failAgain)
        {
            handler.Requests.Clear();
            await Assert.ThrowsAsync<ProcurementBatchesPendingException>(() => Run(retry));
            Assert.Equal(2, Assert.Single(handler.Requests).Page);
        }
        handler.Requests.Clear();
        handler.FailIssuePage = false;
        using var resumed = new U9SyncTrace(new());
        var result = await Run(retry);
        Assert.True(result.Success);
        Assert.Equal(["101", "102", "103", "104", "105", "201"], result.Rows.Select(row => row.LineId));
        Assert.Equal(("MaterialDeliveryDocLine", "Project.Code", "P1", 2, false), Assert.Single(handler.Requests));
        Assert.Contains(resumed.Snapshot(), stage => stage.Name == "直接续读已保存的采购页");
        Assert.DoesNotContain(resumed.Snapshot(), stage => stage.Name == "待补读的采购批次");

        Task<U9ProcurementQueryResult> Run(ProcurementReadCycle state) =>
            client.QueryProcurementAsync("https://fixture.invalid", "/webapi/CommonEntity/Query", "token", "7", ["P1", "P2"], default,
                cycle: state);
    }

    private sealed class CheckpointStore : IProcurementReadStore
    {
        private readonly ConcurrentDictionary<(Guid Cycle, string Query, int Page), ProcurementCachedPage> pages = new();

        public Guid DetachedOwner { get; } = Guid.NewGuid();
        public long StoredBytes => pages.Values.Sum(p => (long)p.Payload.Length);

        public int Detach(bool onlyLargest = false, int? corrupt = null, int fromPage = 1)
        {
            var largest = pages.Keys.GroupBy(k => k.Query).MaxBy(g => g.Count())!.Key;
            var count = 0;
            foreach (var key in pages.Keys.Where(k => k.Page >= fromPage && (!onlyLargest || k.Query == largest)))
            {
                if (!pages.TryRemove(key, out var data)) continue;
                pages[(DetachedOwner, key.Query, key.Page)] = key.Page == corrupt ? data with { Checksum = new byte[32] } : data;
                count++;
            }
            return count;
        }

        public Task<ProcurementReadCycle> BeginReadAsync(Guid runId, string scopeKey, Guid? baseline,
            DateTimeOffset now, U9ProcurementSyncTuning tuning, CancellationToken ct) => throw new NotSupportedException();

        public Task<ProcurementStoredPage?> FindPageAsync(ProcurementReadCycle cycle, string queryKey, int page, CancellationToken ct)
        {
            foreach (var owner in new[] { cycle.CycleId, DetachedOwner })
                if (pages.TryGetValue((owner, queryKey, page), out var data))
                    return Task.FromResult<ProcurementStoredPage?>(new(owner, data.Payload, data.Checksum));
            return Task.FromResult<ProcurementStoredPage?>(null);
        }

        public Task<ProcurementCachedPage?> FindCheckpointPageAsync(ProcurementReadCycle cycle, string queryKey, int page, CancellationToken ct) =>
            Task.FromResult(pages.TryGetValue((cycle.CycleId, queryKey, page), out var data) ? data : null);

        public Task SavePageAsync(ProcurementReadCycle cycle, string queryKey, int page, ProcurementCachedPage data, CancellationToken ct)
        {
            pages.TryRemove((DetachedOwner, queryKey, page), out _);
            pages[(cycle.CycleId, queryKey, page)] = data;
            return Task.CompletedTask;
        }

        public Task TouchPageAsync(ProcurementReadCycle cycle, string queryKey, int page, ProcurementStoredPage verified, CancellationToken ct)
        {
            Assert.True(pages.TryRemove((verified.CycleId, queryKey, page), out var data));
            Assert.Equal(verified.Checksum, data.Checksum);
            return SavePageAsync(cycle, queryKey, page, data, ct);
        }

        public Task ResetCheckpointAsync(ProcurementReadCycle cycle, string queryKey, CancellationToken ct)
        {
            foreach (var key in pages.Keys.Where(key => key.Cycle == cycle.CycleId && key.Query == queryKey)) pages.TryRemove(key, out _);
            return Task.CompletedTask;
        }
    }

    private sealed class IssueFixture : HttpMessageHandler
    {
        public bool FailIssuePage { get; set; } = true;
        public string? IssueStatusOverride { get; set; }
        public ConcurrentQueue<(string Entity, string Scope, string Project, int Page, bool IdsOnly)> Requests { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            using var document = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            var body = document.RootElement;
            var entity = body.GetProperty("EntityFullName").GetString()!.Split('.').Last();
            var filter = body.GetProperty("Filters").EnumerateArray().Last();
            var scope = filter.GetProperty("Field").GetString()!;
            var project = filter.GetProperty("Value").GetString()!;
            var page = body.GetProperty("PageIndex").GetInt32();
            var onlyIds = body.GetProperty("ReturnFields").GetArrayLength() == 1;
            Requests.Enqueue((entity, scope, project, page, onlyIds));
            if (entity != "MaterialDeliveryDocLine" || scope != "Project.Code") return Response([]);
            if (project == "P2") return Response([Row(201, "P2")]);
            if (page == 1) return Response([Row(101, "P1"), Row(102, "P1")]);
            if (page == 3) return Response([Row(105, "P1")]);
            return FailIssuePage ? new HttpResponseMessage(HttpStatusCode.InternalServerError) : Response([Row(103, "P1"), Row(104, "P1")]);
        }

        private static HttpResponseMessage Response(object[] rows) => new(HttpStatusCode.OK) { Content = JsonContent.Create(new { ResCode = 0, Data = rows }) };
        private object Row(int id, string project) => new
        {
            ID = id, SysVersion = 1, ModifiedOn = "2026-12-26 09:00:00", DocLineNo = 1,
            MaterialDeliveryDoc = new { Org = new { Code = "7" }, DocNo = $"ISSUE-{id}", DocState = id == 103 ? IssueStatusOverride ?? "2" : "2", IssueType = 0,
                ConfirmDate = "2026-12-26 09:00:00" },
            Project = new { Code = project }, ItemInfo = new { Code = "M001", Name = "测试材料" },
            IssueUOM = new { Name = "件" }, IssuedQtyUOM = 1
        };
    }
}
