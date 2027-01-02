using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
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
    public async Task SyncProgressAndSettingsFollowExistingManageGrantAndRevocation()
    {
        var clock = TimeProvider.System;
        var repository = BusinessTestRepository.Create(clock);
        var store = new InMemoryU9ProcurementRepository();
        var service = new U9ProcurementService(store, new InMemoryMaterialRepository(clock), repository,
            new InMemoryProjectPlanningRepository(), null!, null!, null!, clock);
        Task<U9ProcurementSyncSettings> Read() => service.GetSettingsAsync("engineer", UserRole.Engineer, default);
        var before = await store.GetSettingsAsync(default);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(Read);
        await PermissionTestUsers.Grant(repository, "Engineer", PermissionCodes.StorageSettingsManage);
        var granted = await Read();
        Assert.Equal(before.CurrentSnapshotRunId, granted.CurrentSnapshotRunId);
        await PermissionTestUsers.Revoke(repository, "Engineer", PermissionCodes.StorageSettingsManage);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(Read);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.UpdateSettingsAsync(false, 60,
            granted.QueryPath, "engineer", UserRole.Engineer, default));
        Assert.Equal(before, await store.GetSettingsAsync(default));
    }

    [Fact]
    public async Task ProjectAndSeibanBatchesCoverEveryEnabledCodeForAllSevenEntities()
    {
        var codes = Enumerable.Range(1, 1263).Select(i => $"P{i:000000}")
            .Concat(Enumerable.Range(1, 1700).Select(i => $"P{1 + i % 1263:000000}-{1 + i / 1263}")).ToArray();
        using var handler = new SyncHandler((_, _) => Response(Empty));
        using var http = new HttpClient(handler);
        var tuning = new U9ProcurementSyncTuning { MaxConcurrentQueries = 1 };
        var client = new U9OpenApiClient(http, procurementTuning: tuning);
        var result = await client.QueryProcurementAsync("https://fixture.invalid", "/webapi/CommonEntity/Query",
            "test", "7", codes, default);
        Assert.True(result.Success);
        var requests = handler.Pages.Select(page => JsonNode.Parse(page)!).ToArray();
        var entities = requests.GroupBy(r => r["EntityFullName"]!.ToString()).ToArray();
        Assert.Equal(7, entities.Length);
        foreach (var entity in entities)
        {
            var filters = entity.Select(r => r["Filters"]!.AsArray().Last()!).GroupBy(f => f["Field"]!.ToString()).ToArray();
            Assert.Equal(2, filters.Length);
            Assert.Contains(filters, group => group.Key == "Project.Code");
            foreach (var group in filters)
            {
                var batches = group.Select(f => f["Value"]!.ToString().Split(',')).ToArray();
                Assert.All(batches, b => Assert.InRange(b.Length, 1, tuning.ScopeBatchSize));
                Assert.Equal(codes, batches.SelectMany(b => b));
            }
        }
    }

    [PrivateBomMySqlFact]
    public async Task ResumeAndReconcileAgainstCurrentMembershipWithoutPublishingPartialRows()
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
        connection.Database = $"procurement_resume_qa_{Guid.NewGuid():N}";
        await server.ExecuteAsync($"CREATE DATABASE `{connection.Database}`");
        try
        {
            var options = Options.Create(new PdmDatabaseOptions { Provider = "MySql", ConnectionString = connection.ConnectionString });
            var clock = new PageClock();
            await new MySqlMigrationRunner(options, NullLogger<MySqlMigrationRunner>.Instance, clock).RunAsync(default);
            var materials = new InMemoryMaterialRepository(clock);
            await materials.SaveIntegrationConfigurationAsync(new("https://fixture.invalid", "test", "7", "test",
                "test", "test", "", "", false, null, null), default);
            using var fixture = await SyncFixture.CreateAsync((_, _) => Response(Empty));
            using var handler = new RevisionHandler();
            using var http = new HttpClient(handler);
            var tuning = new U9ProcurementSyncTuning { FullCheckHours = 1, PageSize = 4 };
            var client = new U9OpenApiClient(http, procurementTuning: tuning);
            var store = new MySqlU9ProcurementRepository(options);
            async Task<U9ProcurementProgress> Run(int? documentDays = null, IU9SyncPolicyStore? policies = null)
            {
                clock.Advance(1);
                var service = new U9ProcurementService(new MySqlU9ProcurementRepository(options), materials,
                    (IPdmRepository)fixture.Projects, new InMemoryProjectPlanningRepository(), fixture, client, client, clock,
                    tuning: tuning, policies: policies);
                var timings = new U9ProcurementTimings();
                var run = await service.SynchronizeAsync("fixture", "Scheduled", default, timings, documentDays: documentDays);
                return timings.Progress(run.Id)!;
            }
            fixture.Projects.Enabled = false;
            await Assert.ThrowsAsync<PdmRuleException>(() => Run());
            Assert.Null((await store.GetSettingsAsync(default)).CurrentSnapshotRunId);
            fixture.Projects.Enabled = true;
            handler.FailAfterPr = true;
            await Assert.ThrowsAsync<ProcurementBatchesPendingException>(() => Run());
            Assert.Null((await store.GetSettingsAsync(default)).CurrentSnapshotRunId);
            Assert.True((await store.GetLatestRunAsync(default))!.SavedProgress!.DeferredBatches > 0);
            handler.FailAfterPr = false;
            var resume = await Run();
            Assert.True(resume.Resuming);
            Assert.Equal("全量核对", resume.Mode);
            Assert.Equal(5, resume.ReusedRows);
            Assert.Equal(5, (await store.GetLatestRunAsync(default))!.SavedProgress!.ReusedRows);
            Assert.Equal(5, (await store.ListForProjectAsync("P1", null, default)).Count);
            var baseline = (await store.GetSettingsAsync(default)).CurrentSnapshotRunId;
            handler.EmptyIndex = true;
            await Assert.ThrowsAsync<PdmRuleException>(() => Run());
            Assert.Equal(baseline, (await store.GetSettingsAsync(default)).CurrentSnapshotRunId);
            handler.EmptyIndex = false;
            handler.Changed = true;
            handler.OmitDetail = true;
            await Assert.ThrowsAsync<ProcurementBatchesPendingException>(() => Run());
            Assert.True((await store.GetLatestRunAsync(default))!.SavedProgress!.DeferredBatches > 0);
            Assert.Equal(baseline, (await store.GetSettingsAsync(default)).CurrentSnapshotRunId);
            Assert.Equal(5, (await store.ListForProjectAsync("P1", null, default)).Count);
            handler.OmitDetail = false;
            var increment = await Run();
            Assert.True(increment.Resuming);
            Assert.Equal("增量核对", increment.Mode);
            Assert.True(increment.ReusedRows > 0);
            var actual = await store.ListForProjectAsync("P1", null, default);
            Assert.Equal(4, actual.Count);
            Assert.Equal(12, actual.Single(x => x.LineId == "1").RequestedQuantity);
            Assert.True(actual.Single(x => x.LineId == "2").IsCanceled);
            Assert.Contains(actual, x => x.LineId == "6");
            Assert.DoesNotContain(actual, x => x.LineId is "3" or "5");
            Assert.DoesNotContain("P1", JsonSerializer.Serialize(increment));
            handler.MissingVersion = true;
            Assert.True((await Run()).FallbackPages > 0);
            handler.MissingVersion = false;
            clock.Advance(61);
            var forced = await Run();
            Assert.Equal("全量核对", forced.Mode);
            Assert.Equal(0, forced.ReusedRows);
            var after = await store.ListForProjectAsync("P1", null, default);
            Assert.Equal(actual.OrderBy(x => x.LineId).Select(Normalize), after.OrderBy(x => x.LineId).Select(Normalize));
            static U9ProcurementSnapshotRow Normalize(U9ProcurementSnapshotRow r) => r with { SnapshotRunId = default, RefreshedAt = default };
            await using var sql = new MySqlConnection(connection.ConnectionString);
            await sql.ExecuteAsync("UPDATE u9_procurement_read_page SET checksum=UNHEX(REPEAT('00',32))");
            var repaired = await Run();
            Assert.Equal(0, repaired.ReusedRows);
            Assert.True(repaired.FallbackPages > 0);
            baseline = (await store.GetSettingsAsync(default)).CurrentSnapshotRunId;
            handler.BeforeFinish = () => fixture.Projects.Enabled = false;
            await Assert.ThrowsAsync<PdmRuleException>(() => Run());
            Assert.Equal(baseline, (await store.GetSettingsAsync(default)).CurrentSnapshotRunId);
            handler.BeforeFinish = null;
            var noProjects = await Assert.ThrowsAsync<PdmRuleException>(() => Run());
            Assert.Contains("未读取到启用的项目号", noProjects.Message);
            Assert.Equal(baseline, (await store.GetSettingsAsync(default)).CurrentSnapshotRunId);
            fixture.Projects.Enabled = true;
            fixture.Projects.Project = fixture.Projects.Project with { Code = "P2" };
            var scopeChange = await Run();
            Assert.False(scopeChange.Resuming);
            Assert.Equal("全量核对", scopeChange.Mode);
            Assert.Empty(await store.ListForProjectAsync("P1", null, default));

            fixture.Projects.Project = fixture.Projects.Project with { Code = "P1" };
            handler.WindowDate = DateOnly.FromDateTime(clock.GetUtcNow().ToOffset(U9SyncSchedule.BeijingOffset).DateTime);
            var schedulerPolicies = new U9SyncPolicyStore(Options.Create(new PdmDatabaseOptions { Provider = "InMemory" }));
            handler.Changed = false;
            await Run(30, schedulerPolicies);
            handler.Changed = true;
            using var trace = new U9SyncTrace(new());
            await Run(30, schedulerPolicies);
            Assert.True(handler.DateReads > 0);
            var revised = await store.ListForProjectAsync("P1", null, default);
            Assert.Equal(12, revised.Single(row => row.RecordKind == "PR" && row.LineId == "1").RequestedQuantity);
            var oldCancelled = revised.Single(row => row.RecordKind == "PR" && row.LineId == "2");
            Assert.True(oldCancelled.IsCanceled);
            Assert.True(oldCancelled.BusinessDate < clock.GetUtcNow().AddDays(-30));
            var backfill = revised.Single(row => row.RecordKind == "PR" && row.LineId == "6");
            Assert.True(backfill.BusinessDate < clock.GetUtcNow().AddDays(-30));
            Assert.True(backfill.SourceCreatedAt > clock.GetUtcNow().AddDays(-3));
            Assert.Equal(-2, revised.Single(row => row.RecordKind == "RCV").MovementQuantity);
            handler.RejectWindow = true;
            await Run(30, schedulerPolicies);
            revised = await store.ListForProjectAsync("P1", null, default);
            Assert.Equal(13, revised.Single(row => row.RecordKind == "PR" && row.LineId == "1").RequestedQuantity);
            clock.Advance(61);
            await Run(30, schedulerPolicies);
            var complete = await store.ListForProjectAsync("P1", null, default);
            Assert.Equal(revised.Select(Normalize).OrderBy(row => row.RecordKind).ThenBy(row => row.LineId),
                complete.Select(Normalize).OrderBy(row => row.RecordKind).ThenBy(row => row.LineId));
        }
        finally
        {
            await server.ExecuteAsync($"DROP DATABASE `{connection.Database}`");
        }
    }

    private sealed class RevisionHandler : HttpMessageHandler
    {
        public bool Changed, OmitDetail, EmptyIndex, MissingVersion, FailAfterPr, RejectWindow;
        public DateOnly? WindowDate;
        public int DateReads;
        public Action? BeforeFinish;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.RequestUri!.AbsolutePath == "/webapi/OAuth2/AuthLogin") return Response("""{"ResCode":0,"Data":"test"}""");
            Assert.Equal("/webapi/CommonEntity/Query", request.RequestUri.AbsolutePath);
            var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(ct))!;
            var entity = body["EntityFullName"]!.ToString().Split('.').Last();
            if (entity == "POLine" && FailAfterPr) throw new OperationCanceledException();
            if (entity == "TransferFormSL") BeforeFinish?.Invoke();
            var filters = body["Filters"]!.AsArray();
            if (WindowDate is { } receiptDate && entity == "RcvLine" &&
                filters.Any(filter => filter!["Field"]!.ToString() == "Project.Code" && filter["Value"]!.ToString() == "P1"))
            {
                var receipt = JsonNode.Parse("""
                    {"ID":"IN1","DocLineNo":"1","Receivement":{"DocNo":"R1","Org":{"Code":"7"},"RcvDocType":{"Code":"RCV01"}},
                     "Status":"已入库","ItemInfo":{"ItemCode":"NEW"},"Project":{"Code":"P1"},"RcvQtyTU":2}
                    """)!;
                receipt["Receivement"]!["BusinessDate"] = receiptDate.AddDays(-90).ToString("yyyy-MM-dd");
                receipt["ConfirmDate"] = receiptDate.AddDays(-90).ToString("yyyy-MM-dd");
                receipt["SysVersion"] = Changed ? 2 : 1;
                receipt["ModifiedOn"] = receiptDate.ToString("yyyy-MM-dd");
                receipt["RcvQtyTU"] = Changed ? -2 : 2;
                return Response(JsonSerializer.Serialize(new { ResCode = 0, TotalCount = 1, Data = new[] { receipt } }));
            }
            if (entity != "PRLine" || filters[0]!["Field"]!.ToString() != "Project.Code" ||
                filters[0]!["Value"]!.ToString() != "P1") return Response(Empty);
            var selected = filters.SingleOrDefault(f => f!["Field"]!.ToString() == "ID");
            int[] ids = Changed ? WindowDate.HasValue ? [1, 2, 3, 4, 5, 6] : [1, 2, 4, 6] : [1, 2, 3, 4, 5];
            if (selected is not null)
            {
                if (OmitDetail) return Response(Empty);
                ids = selected["Value"]!.ToString().Split(',').Select(int.Parse).ToArray();
            }
            var columns = body["ReturnFields"]!.AsArray().Select(x => x!.ToString()).ToHashSet();
            var dateFilter = filters.SingleOrDefault(f => f!["Field"]!.ToString() == "PR.BusinessDate");
            if (dateFilter is not null)
            {
                DateReads++;
                if (RejectWindow) return Response("""{"ResCode":500,"ResMsg":"日期条件不可用"}""");
                var dates = dateFilter["Value"]!.ToString().Split(',').ToHashSet();
                ids = ids.Where(id => dates.Contains(DateFor(id).ToString("yyyy-MM-dd") + " 00:00:00")).ToArray();
            }
            if (EmptyIndex && !columns.Contains("ReqQtyReqUOM")) return Response(Empty);
            var page = body["PageIndex"]!.GetValue<int>();
            var data = new JsonArray();
            foreach (var id in ids.Skip((page - 1) * 4).Take(4))
            {
                var row = JsonNode.Parse(Requisition)!["Data"]![0]!.DeepClone();
                row["ID"] = id.ToString();
                if (!MissingVersion) row["SysVersion"] = Changed && id == 1 ? RejectWindow ? 3 : 2 : 1;
                row["ModifiedOn"] = "2026-12-31T00:00:00";
                if (WindowDate is { } now)
                {
                    row["PR"]!["BusinessDate"] = DateFor(id).ToString("yyyy-MM-dd");
                    row["CreatedOn"] = (id == 6 ? now : DateFor(id)).ToString("yyyy-MM-dd");
                }
                if (Changed && id == 1) row["ReqQtyReqUOM"] = RejectWindow ? "13" : "12";
                if (Changed && id == 2) row["PR"]!["Cancel"] = new JsonObject { ["Canceled"] = true };
                if (!columns.Contains("ReqQtyReqUOM")) row.AsObject().Remove("ReqQtyReqUOM");
                data.Add(row);
            }
            return Response(JsonSerializer.Serialize(new { ResCode = 0, TotalCount = ids.Length, Data = data }));

            DateOnly DateFor(int id) => id is 1 or 3 or 4 ? WindowDate!.Value : WindowDate!.Value.AddDays(-90);
        }
    }
}
