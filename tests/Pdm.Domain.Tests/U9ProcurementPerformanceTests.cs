using System.Text.Json;
using Dapper;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MySqlConnector;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;
using Upton.Pdm.Domain.Tests;
using Upton.Pdm.Infrastructure;

namespace Upton.Pdm.Tests;

public sealed partial class U9ProcurementServiceTests
{
    [Fact]
    public async Task ConcurrentReadsRenewOnceAndMatchSerialIncludingOrderLink()
    {
        const string order = """
            {"ResCode":0,"Data":[{"ID":"202","DocLineNo":"10","PurchaseOrder":{"DocNo":"PO1","Org":{"Code":"7"},"DocumentType":{"ShortName":"PO01"}},"Status":"已核准","ItemInfo":{"ItemCode":"M1","ItemName":"零件"},"Project":{"Code":"P1"},"PurQtyTU":"4","TotalRecievedQtyTU":"2"}]}
            """;
        const string receipt = """
            {"ResCode":0,"Data":[{"ID":"3","DocLineNo":"1","Receivement":{"DocNo":"IN","Org":{"Code":"7"},"RcvDocType":{"Code":"RCV01"}},"Status":"已入库","ItemInfo":{"ItemCode":"M1"},"Project":{"Code":"P1"},"SrcPO":{"SrcDocLine":{"EntityID":"202","EntityType":"UFIDA.U9.PM.PO.POLine"}},"ConfirmDate":"2026-12-30","RcvQtyTU":"2"}]}
            """;
        var renewals = 0;
        var expired = 0;
        var both = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var handler = new AsyncPageHandler(async (entity, token, ct) =>
        {
            if (token == "expired")
            {
                if (Interlocked.Increment(ref expired) == 2) both.SetResult();
                await both.Task.WaitAsync(ct);
                return Response("""{"ResCode":402}""");
            }
            Assert.Equal("current", token);
            return Response(entity switch { "POLine" => order, "RcvLine" => receipt, _ => Empty });
        });
        using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(5) };
        var timings = new U9ProcurementTimings();
        var result = await new U9OpenApiClient(http, procurementTuning: new() { MaxConcurrentQueries = 9 })
            .QueryProcurementAsync("https://fixture.invalid", "/webapi/CommonEntity/Query", "expired", "7", ["P1"], default,
                async _ => { Interlocked.Increment(ref renewals); await Task.Yield(); return "current"; }, timings: timings);
        Assert.Equal(2, expired);
        Assert.Equal(1, renewals);
        Assert.Equal(2, handler.MaxActive);
        Assert.Equal(0, handler.Active);
        Assert.Equal(new[] { "PO", "RCV" }, result.Rows.Select(r => r.RecordKind));
        Assert.Equal("202", result.Rows[1].SourcePoLineId);
        var serial = await new U9OpenApiClient(http, procurementTuning: new() { MaxConcurrentQueries = 1 })
            .QueryProcurementAsync("https://fixture.invalid", "/webapi/CommonEntity/Query", "current", "7", ["P1"], default);
        Assert.Equal(serial.Rows.ToArray(), result.Rows.ToArray());
        var summary = timings.Summary();
        Assert.DoesNotContain("expired", summary);
        Assert.DoesNotContain("current", summary);
        Assert.DoesNotContain("零件", summary);
        using var report = JsonDocument.Parse(summary);
        int Total(string key) => report.RootElement.EnumerateObject()
            .Sum(stage => stage.Value.TryGetProperty(key, out var value) ? value.GetInt32() : 0);
        Assert.Equal(1, Total("Renewals"));
        Assert.Equal(15, Total("Pages"));
        Assert.Equal(17, Total("Requests"));
        Assert.True(Total("Bytes") > 0);
    }

    [Fact]
    public async Task FailedReadCancelsAndDrainsOtherPendingRequest()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var canceled = false;
        var number = 0;
        using var handler = new AsyncPageHandler(async (_, _, ct) =>
        {
            if (Interlocked.Increment(ref number) == 1)
            {
                await started.Task.WaitAsync(ct);
                return Response("""{"ResCode":500}""");
            }
            started.SetResult();
            try { await Task.Delay(Timeout.Infinite, ct); }
            finally { canceled = ct.IsCancellationRequested; }
            return Response(Empty);
        });
        using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(5) };
        await Assert.ThrowsAsync<PdmRuleException>(() =>
            new U9OpenApiClient(http, procurementTuning: new() { MaxConcurrentQueries = 2 })
                .QueryProcurementAsync("https://fixture.invalid", "/webapi/CommonEntity/Query", "fixture", "7", ["P1"], default));
        Assert.True(canceled);
        Assert.Equal(0, handler.Active);
        Assert.Equal(2, number);
    }

    private sealed class AsyncPageHandler(Func<string, string, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        private int active;
        public int Active => active;
        public int MaxActive { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            var entity = body.RootElement.GetProperty("EntityFullName").GetString()!.Split('.')[^1];
            var count = Interlocked.Increment(ref active);
            MaxActive = Math.Max(MaxActive, count);
            try { return await respond(entity, request.Headers.GetValues("token").Single(), ct); }
            finally { Interlocked.Decrement(ref active); }
        }
    }

    [PrivateBomMySqlFact]
    public async Task SnapshotBatchesRollbackTogetherAndRetainLatestDuplicate()
    {
        var connection = new MySqlConnectionStringBuilder
        {
            Server = ".", ConnectionProtocol = MySqlConnectionProtocol.NamedPipe,
            PipeName = Environment.GetEnvironmentVariable("UPLM_MV_TEST_PIPE"), UserID = "root",
            AllowUserVariables = true, GuidFormat = MySqlGuidFormat.Binary16, SslMode = MySqlSslMode.Disabled, Pooling = false
        };
        await using var server = new MySqlConnection(connection.ConnectionString);
        await server.OpenAsync();
        Assert.Equal(1, await server.QuerySingleAsync<int>("SELECT @@skip_networking"));
        connection.Database = $"procurement_batch_qa_{Guid.NewGuid():N}";
        await server.ExecuteAsync($"CREATE DATABASE `{connection.Database}`");
        var options = Options.Create(new PdmDatabaseOptions { Provider = "MySql", ConnectionString = connection.ConnectionString });
        await new MySqlMigrationRunner(options, NullLogger<MySqlMigrationRunner>.Instance, TimeProvider.System).RunAsync(default);
        var store = new MySqlU9ProcurementRepository(options, new() { SnapshotBatchSize = 2 });
        var now = DateTimeOffset.UtcNow;
        var first = Guid.NewGuid();
        U9ProcurementSourceRow Line(int n) => new("7", "PR", n.ToString(), null, "PR1", n, 2, false, null,
            "M1", "测试", null, null, "P1", null, null, n, 1, 0, 0, null, null, null);
        await store.ReplaceSnapshotAsync(first, [Line(1)], now, default);
        var next = new U9ProcurementSyncRun(Guid.NewGuid(), "Scheduled", U9InventorySyncStatus.Succeeded,
            6, 6, 1, null, now, now);
        U9ProcurementSourceRow[] rows = [Line(1), Line(2), Line(3), Line(4), Line(5), Line(2) with { RequestedQuantity = 7.123m }];
        Task Replace() => store.ReplaceSnapshotAsync(next.Id, rows, now, default, next);
        // 故意缺少运行记录，在全批插入及删除旧行之后触发事务回滚。
        await Assert.ThrowsAsync<PdmRuleException>(Replace);
        Assert.Equal(first, (await store.GetSettingsAsync(default)).CurrentSnapshotRunId);
        Assert.Equal(first, Assert.Single(await store.ListForProjectAsync("P1", null, default)).SnapshotRunId);
        await store.SaveRunAsync(next with { Status = U9InventorySyncStatus.Running, CompletedAt = null }, default);
        await Replace();
        var saved = await store.ListForProjectAsync("P1", null, default);
        Assert.Equal(5, saved.Count);
        Assert.All(saved, row => Assert.Equal(next.Id, row.SnapshotRunId));
        Assert.Equal(7.123m, saved.Single(row => row.LineId == "2").RequestedQuantity);
        Assert.Equal(5, (await store.GetLatestRunAsync(default))!.StoredRowCount);
    }
}
