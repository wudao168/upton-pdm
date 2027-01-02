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
    [PrivateBomMySqlFact]
    public async Task IssuedMaterialsReopenOnReturnsReversalCancellationAndAdditionalDemand()
    {
        await WithIssuedDatabase(async (options, db, clock, projects, project) =>
        {
            using var handler = new IssuedHandler();
            using var fixture = await SyncFixture.CreateAsync((_, _) => Response(Empty));
            using var http = new HttpClient(handler);
            var store = new MySqlU9ProcurementRepository(options);
            var client = new U9OpenApiClient(http);
            var materials = new InMemoryMaterialRepository(clock);
            await materials.SaveIntegrationConfigurationAsync(new("https://fixture.invalid", "test", "7", "test",
                "test", "test", "", "", false, null, null), default);
            var policies = new U9SyncPolicyStore(options);
            await policies.SaveAsync("procurement", null, new() { FullCheckHours = 1,
                CompletedDocumentSchedule = new("Interval", 120) }, default);
            var service = new U9ProcurementService(store, materials, projects, new InMemoryProjectPlanningRepository(),
                fixture, client, client, clock, policies: policies);
            async Task<IReadOnlyList<U9ProcurementSnapshotRow>> Run(string trigger = "ScheduledActive")
            {
                handler.ShipIds.Clear();
                clock.Advance(1);
                var run = await service.SynchronizeAsync("qa", trigger, default, projectCode: trigger == "Project" ? "P1" : null);
                var rows = await store.ListForProjectAsync("P1", null, default);
                Assert.Equal(run.SourceRowCount, run.StoredRowCount);
                Assert.Equal(rows.Count, rows.DistinctBy(r => (r.RecordKind, r.LineId)).Count());
                Assert.All(rows, row => Assert.Equal(run.Id, row.SnapshotRunId));
                return rows;
            }
            // 同料号两条 BOM，冻结需求合计 5，另一物料仅部分出库；第三个料号没有发布需求。
            var first = await Run();
            Assert.Equal(["1", "2", "3"], handler.ShipIds.Order());
            var initial = first.Single(row => row.RecordKind == "PO" && row.LineId == "1");
            Assert.NotNull(initial.LatestDeliveryDate);
            Assert.Null(initial.ProjectCode);
            Assert.Equal("11", initial.SourcePrLineId);
            Assert.Contains(first, row => row.RecordKind == "PR" && row.LineId == "11");
            handler.PlanDay++;
            var retained = await Run();
            Assert.Equal(["2", "3"], handler.ShipIds);
            foreach (var row in retained.Where(r => r.MaterialCode == "M1"))
                Assert.Contains(row with { SnapshotRunId = initial.SnapshotRunId }, first);
            Assert.All(retained.Where(r => r.MaterialCode != "M1"), r => Assert.True(r.RefreshedAt > initial.RefreshedAt));

            handler.ReturnQuantity = -1;
            var returned = await Run();
            Assert.Contains("1", handler.ShipIds);
            Assert.Equal(4m, returned.Where(r => r.RecordKind == "ISSUE" && r.MaterialCode == "M1").Sum(r => r.MovementQuantity));
            Assert.NotEqual(initial.LatestDeliveryDate, returned.Single(r => r.RecordKind == "PO" && r.LineId == "1").LatestDeliveryDate);
            handler.ReturnQuantity = 0;
            await Run();
            Assert.DoesNotContain("1", handler.ShipIds);
            handler.Reverse = true;
            var reversed = await Run();
            Assert.Contains("1", handler.ShipIds);
            Assert.Contains(reversed, r => r.RecordKind == "MISC" && r.MovementQuantity == -5);
            handler.Reverse = false;
            handler.Cancel = true;
            await Run();
            Assert.Contains("1", handler.ShipIds);
            handler.Cancel = false;
            await Run();
            await Run();
            Assert.DoesNotContain("1", handler.ShipIds);

            // 变更采购金额不能被冻结。模拟快照切换中途失败，原快照仍须完整可用。
            handler.Amount++;
            var updated = await Run();
            Assert.Contains("1", handler.ShipIds);
            Assert.Equal(handler.Amount, updated.Single(r => r.RecordKind == "PO" && r.LineId == "1").OrderNetAmount);
            await db.ExecuteAsync("""
                CREATE TRIGGER block_issued_snapshot BEFORE UPDATE ON u9_procurement_sync_setting
                FOR EACH ROW SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT='fixture rollback'
                """);
            await Assert.ThrowsAsync<MySqlException>(() => Run());
            Assert.Equal(updated, await store.ListForProjectAsync("P1", null, default));
            await db.ExecuteAsync("DROP TRIGGER block_issued_snapshot");
            await Run();
            Assert.DoesNotContain("1", handler.ShipIds);
            foreach (var manual in new[] { "Manual", "Project", "Full" })
            {
                await Run(manual);
                Assert.Equal(["1", "2", "3"], handler.ShipIds.Order());
            }
            clock.Advance(61);
            await Run();
            Assert.Equal(["1", "2", "3"], handler.ShipIds.Order());
            await Run();
            Assert.DoesNotContain("1", handler.ShipIds);
            await projects.CreateReleasePackageAsync(IssuedPackage(project, clock.GetUtcNow(), 6), default);
            await Run();
            Assert.Contains("1", handler.ShipIds);
            await db.ExecuteAsync("UPDATE project SET signed_date=DATE_SUB(UTC_DATE(),INTERVAL 450 DAY) WHERE id=@project", new { project });
            await Run("ScheduledOrdinary");
            Assert.Contains("1", handler.ShipIds);
            handler.Quantity = 6;
            await Run("ScheduledOrdinary");
            Assert.DoesNotContain("1", handler.ShipIds);

            // 同料号分属主、子项目。主项目多出的数量不能抵扣子项目的电气件需求。
            var child = Guid.NewGuid();
            await db.ExecuteAsync("""
                INSERT INTO project(id,code,name,owner,vault_location,release_location,is_active,row_version,
                    created_at,updated_at,parent_project_id,root_project_id)
                VALUES(@child,'P1-1','电气','qa','vault','release',1,1,UTC_TIMESTAMP(6),UTC_TIMESTAMP(6),@project,@project)
                """, new { child, project });
            var electrical = new BomItem(Guid.NewGuid(), child, BomKind.Electrical, 1, "M1", "零件", 5, "件", null, null, "A", true);
            await projects.CreateReleasePackageAsync(new ReleasePackage(Guid.NewGuid(), child, "RP-E",
                ReleasePackageState.Published, null, "", "", [], clock.GetUtcNow(), clock.GetUtcNow(), "release")
                { Scope = ReleaseScope.ElectricalFormal, ElectricalBomSnapshot = [electrical] }, default);
            handler.ChildQuantity = 4;
            handler.Quantity = 9;
            await Run("ScheduledOrdinary");
            await Run("ScheduledOrdinary");
            Assert.Equal(["2", "3", "4"], handler.ShipIds);
            handler.ChildQuantity = 5;
            await Run("ScheduledOrdinary");
            Assert.Equal(["2", "3"], handler.ShipIds);
            handler.ChildQuantity = 3;
            await Run("ScheduledOrdinary");
            Assert.Equal(["2", "3", "4"], handler.ShipIds);
            Assert.Equal(3m, (await store.ListForProjectAsync("P1", "P1-1", default))
                .Single(row => row.RecordKind == "ISSUE").MovementQuantity);
        });
    }

    [PrivateBomMySqlFact]
    public async Task CompletedDocumentsReuseOnlyVerifiedLinesAndReviewEachLaneAfterSuccess()
    {
        await WithIssuedDatabase(async (options, db, clock, projects, project) =>
        {
            using var handler = new IssuedHandler { Closed = true, Quantity = 0 };
            using var fixture = await SyncFixture.CreateAsync((_, _) => Response(Empty));
            using var http = new HttpClient(handler);
            var store = new MySqlU9ProcurementRepository(options);
            var client = new U9OpenApiClient(http, procurementTuning: new() { ShipmentBatchSize = 1 });
            var materials = new InMemoryMaterialRepository(clock);
            await materials.SaveIntegrationConfigurationAsync(new("https://fixture.invalid", "test", "7", "test",
                "test", "test", "", "", false, null, null), default);
            var policies = new U9SyncPolicyStore(options);
            var schedule = new U9SyncSchedule("Interval", 60);
            await policies.SaveAsync("procurement", null, new() { CompletedDocumentSchedule = schedule }, default);
            Assert.Equal(schedule, (await policies.ReadAsync("procurement", null, default))!.CompletedDocumentSchedule);
            var service = new U9ProcurementService(store, materials, projects, new InMemoryProjectPlanningRepository(),
                fixture, client, client, clock, policies: policies);
            // 同一批源数据另走无断点、无旧快照的完整查询，逐行核对业务字段。
            static U9ProcurementSnapshotRow[] BusinessRows(IReadOnlyList<U9ProcurementSnapshotRow> rows)
                => rows.OrderBy(r => r.RecordKind).ThenBy(r => r.LineId)
                    .Select(r => r with { SnapshotRunId = default, RefreshedAt = default }).ToArray();

            async Task<U9ProcurementProgress> Run(bool reuse, string trigger = "ScheduledActive")
            {
                clock.Advance(1);
                var reference = new InMemoryU9ProcurementRepository();
                var unfiltered = new U9ProcurementService(reference, materials, projects, new InMemoryProjectPlanningRepository(),
                    fixture, client, client, clock);
                handler.ShipIds.Clear();
                await unfiltered.SynchronizeAsync("qa", "Full", default);
                Assert.Contains("1", handler.ShipIds);
                handler.ShipIds.Clear();
                var run = await service.SynchronizeAsync("qa", trigger, default);
                if (run.SavedProgress is { Resuming: true, CheckpointPages: > 0 })
                    Assert.Empty(handler.ShipIds);
                else
                {
                    Assert.Equal(reuse, !handler.ShipIds.Contains("1"));
                    Assert.Contains("2", handler.ShipIds);
                }
                var snapshot = await store.ListForProjectAsync("P1", null, default);
                Assert.Equal(run.SourceRowCount, snapshot.Count);
                Assert.Equal(snapshot.Count, snapshot.DistinctBy(x => (x.RecordKind, x.LineId)).Count());
                Assert.Equal(handler.Receipt + handler.Negative, snapshot.Where(r => r.RecordKind == "RCV").Sum(x => x.MovementQuantity));
                Assert.Equal(BusinessRows(await reference.ListForProjectAsync("P1", null, default)), BusinessRows(snapshot));
                return (await store.GetLatestRunAsync(default))!.SavedProgress!;
            }
            var full = await Run(false);
            Assert.True(full.ReviewCompleted);
            var initial = await store.ListForProjectAsync("P1", null, default);
            var fast = await Run(true);
            Assert.Equal(new ProcurementReuseStats(1, 1, 1, 0, 1, 1), fast.CompletedRows);
            Assert.True(fast.RequestCount < full.RequestCount);
            Assert.True(fast.Rows < full.Rows);
            Assert.True(handler.CompactReceipt);
            foreach (var row in await store.ListForProjectAsync("P1", null, default))
            {
                var prior = initial.Single(x => x.LineId == row.LineId && x.RecordKind == row.RecordKind);
                Assert.Equal(prior, row with { SnapshotRunId = prior.SnapshotRunId, RefreshedAt = prior.RefreshedAt });
            }
            handler.Reverse = true;
            await Run(false);
            handler.Reverse = false;
            await Run(true);
            handler.Negative = -1;
            await Run(false);
            handler.Negative = 0;
            handler.Receipt = 4;
            await Run(false);
            handler.Receipt = 5;
            await Run(false);
            await Run(true);
            handler.PoStatus = 2;
            await Run(false);
            handler.PoStatus = 3;
            await Run(false);
            await Run(true);
            handler.PrStatus = 2;
            await Run(false);
            handler.PrStatus = 3;
            await Run(false);
            await Run(true);
            handler.Receipt = 6;
            await Run(false);
            handler.Receipt = 5;
            await Run(false);
            await Run(true);
            await Run(false, "Manual");
            handler.PlanDay++;
            clock.Advance(61);
            var last = await store.LastCompletedReviewAsync("ScheduledActive", default);
            await db.ExecuteAsync("""
                CREATE TRIGGER block_completed_review BEFORE UPDATE ON u9_procurement_sync_setting
                FOR EACH ROW SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT='fixture rollback'
                """);
            await Assert.ThrowsAsync<MySqlException>(() => Run(false));
            Assert.Equal(last, await store.LastCompletedReviewAsync("ScheduledActive", default));
            await db.ExecuteAsync("DROP TRIGGER block_completed_review");
            Assert.False(handler.CompactReceipt);
            var resumed = await Run(false);
            Assert.True(resumed.ReviewCompleted && resumed.Resuming && resumed.CheckpointPages > 0);
            Assert.Null(await store.LastCompletedReviewAsync("ScheduledOrdinary", default));
            Assert.Equal(new DateTimeOffset(2027, 1, 2, 0, 0, 0, U9SyncSchedule.BeijingOffset),
                (await store.ListForProjectAsync("P1", null, default))
                    .Single(x => x.RecordKind == "PO" && x.LineId == "1").LatestDeliveryDate);
            await Run(true);
            await projects.CreateReleasePackageAsync(IssuedPackage(project, clock.GetUtcNow(), 6), default);
            await Run(false);
        });
    }

    private static ReleasePackage IssuedPackage(Guid project, DateTimeOffset now, int quantity)
    {
        BomItem Item(int id, string code) => new(Guid.NewGuid(), project, BomKind.Standard, id, code, "零件", 1, "件", null, null, "A", true);
        var items = new[] { Item(1, "M1"), Item(2, "M1"), Item(3, "M2") };
        return new(Guid.NewGuid(), project, $"RP-{quantity}", ReleasePackageState.Published, null, "", "", [], now, now, "release")
        {
            Scope = quantity == 5 ? ReleaseScope.StandardFormal : ReleaseScope.StandardSupplement,
            StandardBomSnapshot = items, SelectedBomItemIds = items.Select(item => item.Id).ToArray(),
            SetSelection = new(1, 0, 1, null) { DemandQuantities = new Dictionary<Guid, decimal>
                { [items[0].Id] = 2, [items[1].Id] = quantity - 2, [items[2].Id] = 6 } }
        };
    }

    private static async Task WithIssuedDatabase(Func<IOptions<PdmDatabaseOptions>, MySqlConnection, PageClock, MySqlPdmRepository, Guid, Task> run)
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
        connection.Database = $"procurement_issued_{Guid.NewGuid():N}";
        await server.ExecuteAsync($"CREATE DATABASE `{connection.Database}`");
        try
        {
            var options = Options.Create(new PdmDatabaseOptions { Provider = "MySql", ConnectionString = connection.ConnectionString });
            var clock = new PageClock();
            await new MySqlMigrationRunner(options, NullLogger<MySqlMigrationRunner>.Instance, clock).RunAsync(default);
            await using var db = new MySqlConnection(connection.ConnectionString);
            await db.OpenAsync();
            var project = Guid.NewGuid();
            await db.ExecuteAsync("""
                INSERT INTO project(id,code,name,owner,vault_location,release_location,is_active,row_version,created_at,updated_at)
                VALUES(@project,'P1','出库核对','qa','vault','release',1,1,UTC_TIMESTAMP(6),UTC_TIMESTAMP(6))
                """, new { project });
            var projects = new MySqlPdmRepository(options, clock);
            await projects.CreateReleasePackageAsync(IssuedPackage(project, clock.GetUtcNow(), 5), default);
            await run(options, db, clock, projects, project);
        }
        finally
        {
            await server.ExecuteAsync($"DROP DATABASE `{connection.Database}`");
        }
    }

    private sealed class IssuedHandler : HttpMessageHandler
    {
        public List<string> ShipIds { get; } = [];
        public int Quantity = 5, ReturnQuantity, PlanDay = 1, Amount = 20, ChildQuantity;
        public bool Cancel, Reverse, Closed, CompactReceipt;
        public int Receipt = 5, Negative, PoStatus = 3, PrStatus = 3;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.RequestUri!.AbsolutePath == "/webapi/OAuth2/AuthLogin") return Response("""{"ResCode":0,"Data":"test"}""");
            using var doc = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            var body = doc.RootElement;
            var entity = body.GetProperty("EntityFullName").GetString()!.Split('.').Last();
            var filters = body.GetProperty("Filters").EnumerateArray().ToDictionary(f => f.GetProperty("Field").GetString()!,
                f => f.GetProperty("Value").GetString()!.Split(','));
            var page = body.GetProperty("PageIndex").GetInt32();
            var size = body.GetProperty("PageSize").GetInt32();
            var org = new { Code = "7" };
            var project = new { Code = "P1" };
            const string date = "2027-01-01";
            var data = new List<object>();
            if (entity == "POShipLine")
            {
                var ids = filters["POLine.ID"];
                if (page == 1) ShipIds.AddRange(ids);
                foreach (var id in ids)
                    data.Add(new { ID = id, SysVersion = PlanDay, ModifiedOn = date, POLine = new { ID = id },
                        DeliveryDate = date, PlanArriveDate = $"2027-01-{PlanDay:00}" });
            }
            else if (entity == "POLine" && filters.ContainsKey("SrcDocInfo.SrcDocLine.EntityID"))
            {
                if (Closed) return Response(Empty);
                if (!filters.ContainsKey("ID")) data.Add(new { ID = 1 });
                else data.Add(new { ID = 1, SysVersion = Amount, ModifiedOn = date, DocLineNo = 10,
                    PurchaseOrder = new { DocNo = "PO-1", Org = org, DocumentType = new { ShortName = "PO01" } },
                    ItemInfo = new { ItemCode = "M1", ItemName = "零件" }, SrcDocInfo = new { SrcDocLine = new { EntityID = "11" } },
                    Status = 2, PurQtyTU = 4, TotalRecievedQtyTU = 2, NetMnyAC = Amount });
            }
            else if (!filters.ContainsKey("Project.Code")) return Response(Empty);
            else if (entity == "PRLine")
                data.Add(new { ID = 11, SysVersion = 1, ModifiedOn = date, DocLineNo = 10, PR = new { DocNo = "PR-11", Org = org },
                    ItemInfo = new { ItemCode = "M1", ItemName = "零件" }, Project = project, Status = Closed ? PrStatus : 2, ReqQtyReqUOM = Closed ? 5 : 4, ApprovedQtyReqUOM = 5 });
            else if (entity == "POLine")
            {
                if (Closed)
                    data.Add(new { ID = 1, SysVersion = 1, ModifiedOn = date, DocLineNo = 10,
                        PurchaseOrder = new { DocNo = "PO-1", Org = org, DocumentType = new { ShortName = "PO01" } },
                        ItemInfo = new { ItemCode = "M1", ItemName = "零件" }, Project = project,
                        SrcDocInfo = new { SrcDocLine = new { EntityID = "11" } },
                        Status = PoStatus, PurQtyTU = 5, TotalRecievedQtyTU = 5, NetMnyAC = Amount });
                for (var id = 2; id <= (ChildQuantity == 0 ? 3 : 4); id++)
                    data.Add(new { ID = id, SysVersion = 1, ModifiedOn = date, DocLineNo = 10,
                        PurchaseOrder = new { DocNo = $"PO-{id}", Org = org, DocumentType = new { ShortName = "PO01" } },
                        ItemInfo = new { ItemCode = id == 2 ? "M2" : id == 3 ? "M3" : "M1", ItemName = "零件" },
                        Project = project, SeiBanCode = id == 4 ? "P1-1" : null,
                        Status = 2, PurQtyTU = 4, TotalRecievedQtyTU = 2, NetMnyAC = 10 });
            }
            else if (entity == "RcvLine" && Closed)
            {
                CompactReceipt = !body.GetProperty("ReturnFields").EnumerateArray().Any(v => v.GetString() == "Project.ShortName");
                // 模拟来源关联数量变化而单据行版本未变，精简核对仍须发现变化。
                void Rcv(int id, int quantity) => data.Add(new { ID = id, SysVersion = 1, ModifiedOn = date,
                    DocLineNo = 10, Status = 5, ConfirmDate = date, RcvQtyTU = quantity, Project = project,
                    Receivement = new { DocNo = $"R-{id}", Org = org, RcvDocType = new { Code = "RCV01" } },
                    SrcPO = new { SrcDocLine = new { EntityID = "1", EntityType = "UFIDA.U9.PM.PO.POLine" } },
                    ItemInfo = new { ItemCode = "M1", ItemName = "零件" } });
                Rcv(11, Receipt);
                if (Negative != 0) Rcv(12, Negative);
            }
            else if (entity == "MaterialDeliveryDocLine")
            {
                void Issue(int id, string code, int quantity, bool cancel = false) => data.Add(new
                {
                    ID = id, SysVersion = Math.Abs(quantity), ModifiedOn = date, DocLineNo = 10,
                    MaterialDeliveryDoc = new { Org = org, DocNo = $"I-{id}", DocState = 2, IssueType = "材料出库",
                        ConfirmDate = date, Cancel = new { Canceled = cancel } },
                    ItemInfo = new { Code = code, Name = "零件" }, Project = id == 5 ? new { Code = "P1-1" } : project,
                    SeibanCode = id == 5 ? "其他制号" : null, IssuedQtyUOM = quantity
                });
                if (Quantity != 0) Issue(1, "M1", Quantity, Cancel);
                Issue(2, "M2", 5);
                Issue(3, "M3", 5);
                if (ReturnQuantity != 0) Issue(4, "M1", ReturnQuantity);
                if (ChildQuantity != 0) Issue(5, "M1", ChildQuantity);
            }
            else if (entity == "MiscShipmentL" && Reverse)
                data.Add(new { ID = 1, SysVersion = 1, ModifiedOn = date, DocLineNo = 10,
                    MiscShip = new { Org = org, DocNo = "MISC", Status = 2, BusinessDate = date },
                    ItemInfo = new { ItemCode = "M1" }, Project = project, StoreUOMQty = -5 });
            if (filters.TryGetValue("ID", out var requested))
                data = data.Where(item => requested.Contains(JsonSerializer.SerializeToElement(item).GetProperty("ID").ToString())).ToList();
            return Response(JsonSerializer.Serialize(new { ResCode = 0, TotalCount = data.Count, Data = data.Skip((page - 1) * size).Take(size) }));
        }
    }
}
