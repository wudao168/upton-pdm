using System.Diagnostics;
using System.Text.RegularExpressions;
using Dapper;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MySqlConnector;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;
using Upton.Pdm.Infrastructure;
using Xunit.Abstractions;

namespace Upton.Pdm.Domain.Tests;

public sealed class BomInventoryReplacementMySqlTests(ITestOutputHelper output)
{
    [PrivateBomMySqlFact]
    public async Task MigratedBomRoundTripsInventoryProvenanceThroughBothStoragePaths()
    {
        var connectionString = new MySqlConnectionStringBuilder
        {
            Server = ".", ConnectionProtocol = MySqlConnectionProtocol.NamedPipe,
            PipeName = Environment.GetEnvironmentVariable("UPLM_MV_TEST_PIPE"), UserID = "root",
            AllowUserVariables = true, GuidFormat = MySqlGuidFormat.Binary16, SslMode = MySqlSslMode.Disabled, Pooling = false
        };
        await using var server = new MySqlConnection(connectionString.ConnectionString);
        await server.OpenAsync();
        Assert.Equal(1, await server.QuerySingleAsync<int>("SELECT @@skip_networking"));
        var schema = $"bom_provenance_qa_{Guid.NewGuid():N}";
        await server.ExecuteAsync($"CREATE DATABASE `{schema}`");
        try
        {
            connectionString.Database = schema;
            var options = Options.Create(new PdmDatabaseOptions { Provider = "MySql", ConnectionString = connectionString.ConnectionString });
            var runner = new MySqlMigrationRunner(options, NullLogger<MySqlMigrationRunner>.Instance, TimeProvider.System);
            await runner.RunAsync(default);
            await using var db = new MySqlConnection(connectionString.ConnectionString);
            Assert.Equal("plm_schema_migration", await MySqlMigrationRunner.FindHistoryTableAsync(db));
            var columns = await db.QuerySingleAsync<int>("""
                SELECT COUNT(*) FROM information_schema.columns
                WHERE table_schema=DATABASE() AND table_name='bom_item' AND column_name='inventory_replacement_original_material_codes'
                  AND data_type='json' AND is_nullable='YES'
                """);
            Assert.Equal(1, columns);
            const string migration = "240_bom_inventory_replacement_original_material_codes";
            var firstApplied = await db.QuerySingleAsync<DateTime>("SELECT applied_at FROM plm_schema_migration WHERE version='001_initial'");
            await db.ExecuteAsync("RENAME TABLE plm_schema_migration TO pdm_schema_migration");
            Assert.Equal(1, await db.ExecuteAsync("DELETE FROM pdm_schema_migration WHERE version=@migration", new { migration }));
            await Task.WhenAll(runner.RunAsync(default), runner.RunAsync(default));
            Assert.Equal("pdm_schema_migration", await MySqlMigrationRunner.FindHistoryTableAsync(db));
            Assert.Equal(firstApplied, await db.QuerySingleAsync<DateTime>("SELECT applied_at FROM pdm_schema_migration WHERE version='001_initial'"));
            Assert.Equal(1, await db.QuerySingleAsync<int>("SELECT COUNT(*) FROM pdm_schema_migration WHERE version=@migration", new { migration }));

            var projectId = Guid.NewGuid();
            await db.ExecuteAsync("""
                INSERT INTO project(id,code,name,owner,vault_location,release_location,is_active,row_version,created_at,updated_at)
                VALUES(@projectId,'BOM-QA','库存替换验收','qa','vault','release',1,1,UTC_TIMESTAMP(6),UTC_TIMESTAMP(6))
                """, new { projectId });
            var repository = new MySqlPdmRepository(options, TimeProvider.System);
            var target = new U9BomLedgerKey(projectId, ProjectBomHeaderKind.Standard,"QA","Org","BOM-A","1");
            var receipt = new U9BomLedger(target, 1, [], [], null, DateTimeOffset.UtcNow, null);
            await repository.SaveBomLedgerAsync(receipt, 0, default);
            await Assert.ThrowsAsync<PdmConflictException>(()=>repository.SaveBomLedgerAsync(receipt, 0, default));
            await repository.SaveBomLedgerAsync(receipt with {Revision=2}, 1, default);
            Assert.Equal(2, Assert.Single(await repository.ReadBomLedgersAsync(projectId, default)).Revision);
            var rows = Enumerable.Range(1, 185).Select(i => new BomItem(Guid.NewGuid(), projectId, BomKind.Standard, i,
                $"STOCK-{i}", "库存料品", 1, "001", null, $"MODEL-{i}", "W1", true) { Remark = "业务备注" }).ToArray();
            var timer = Stopwatch.StartNew();
            await repository.ReplaceBomAsync(projectId, BomKind.Standard, rows, default);
            var baselineSaveMs = timer.Elapsed.TotalMilliseconds;
            // Reading includes review evidence in addition to the actual bom_item fields.
            // Saving the same snapshot must not change source row versions.
            async Task<long> RevisionSum() => await db.QuerySingleAsync<long>(
                "SELECT SUM(row_version) FROM bom_item WHERE project_id=@projectId AND bom_kind='Standard'", new { projectId });
            var referenceRows = (await repository.GetBomAsync(projectId, BomKind.Standard, default)).ToArray();
            var initialVersions = await RevisionSum();
            await repository.ReplaceBomAsync(projectId, BomKind.Standard, referenceRows, default);
            Assert.Equal(initialVersions, await RevisionSum());
            var allocation = new MaterialRelationAllocation(Guid.NewGuid(), "组合", 1, Guid.NewGuid(), 1,
                [new MaterialRelationAllocationGroup(Guid.NewGuid(), "附件", [Guid.NewGuid(), Guid.NewGuid()])]);
            referenceRows[0] = referenceRows[0] with { RelationAllocations = [allocation] };
            referenceRows[1] = referenceRows[1] with { EngineeringKitRelationAllocations = [allocation] };
            await repository.ReplaceBomAsync(projectId, BomKind.Standard, referenceRows, default);
            Assert.Equal(initialVersions + 2, await RevisionSum());
            var sameRows = (await repository.GetBomAsync(projectId, BomKind.Standard, default)).ToArray();
            var originalGroup = allocation.Groups[0];
            sameRows[0] = sameRows[0] with
            {
                RelationAllocations = [allocation with
                {
                    Groups = [originalGroup with { OptionIds = originalGroup.OptionIds.Reverse().ToArray() }]
                }]
            };
            await repository.ReplaceBomAsync(projectId, BomKind.Standard, sameRows, default);
            Assert.Equal(initialVersions + 3, await RevisionSum());
            var reloadedAllocations = await repository.GetBomAsync(projectId, BomKind.Standard, default);
            Assert.Equal(originalGroup.OptionIds.Reverse(), reloadedAllocations[0].RelationAllocations.Single().Groups.Single().OptionIds);
            var withRemarks = (await repository.GetBomItemsForUpdateAsync(projectId, BomKind.Standard, default)).ToArray();
            var remarkVersion = await RevisionSum();
            foreach (var remark in new string?[] { "备注 \"\\\r\n", "", null })
            {
                var expected = BomSummaryProjection.Fingerprint(withRemarks);
                await db.ExecuteAsync("DELETE FROM material_validation_work WHERE project_id=@projectId", new { projectId });
                withRemarks[0] = withRemarks[0] with { Remark = remark };
                await repository.ReplaceBomAsync(projectId, BomKind.Standard, withRemarks, default, expected);
                Assert.Equal(++remarkVersion, await RevisionSum());
                Assert.Equal(1, await db.QuerySingleAsync<int>(
                    "SELECT COUNT(*) FROM material_validation_work WHERE project_id=@projectId", new { projectId }));
                var updated = await repository.GetBomItemsForUpdateAsync(projectId, BomKind.Standard, default);
                Assert.Equal(remark, updated[0].Remark);
                Assert.Equal(BomSummaryProjection.Fingerprint(withRemarks), BomSummaryProjection.Fingerprint(updated));
                await Assert.ThrowsAsync<PdmConflictException>(() =>
                    repository.ReplaceBomAsync(projectId, BomKind.Standard, updated, default, expected));
                Assert.Equal(remarkVersion, await RevisionSum());
            }
            var beforeQuantity = BomSummaryProjection.Fingerprint(withRemarks);
            var changedQuantity = withRemarks.ToArray();
            changedQuantity[0] = changedQuantity[0] with { Quantity = changedQuantity[0].Quantity + 1 };
            await db.ExecuteAsync("""
                CREATE TRIGGER qa_validation_queue_failure
                BEFORE INSERT ON material_validation_work FOR EACH ROW
                SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT='QA validation queue failure'
                """);
            try
            {
                var failed = await Assert.ThrowsAsync<MySqlException>(() =>
                    repository.ReplaceBomAsync(projectId, BomKind.Standard, changedQuantity, default, beforeQuantity));
                Assert.Equal(1644, failed.Number);
                Assert.Equal(remarkVersion, await RevisionSum());
                Assert.Equal(beforeQuantity, BomSummaryProjection.Fingerprint(
                    await repository.GetBomItemsForUpdateAsync(projectId, BomKind.Standard, default)));
            }
            finally
            {
                await db.ExecuteAsync("DROP TRIGGER qa_validation_queue_failure");
            }
            await repository.ReplaceBomAsync(projectId, BomKind.Standard, changedQuantity, default, beforeQuantity);
            Assert.Equal(remarkVersion + 1, await RevisionSum());
            Assert.Equal(BomSummaryProjection.Fingerprint(changedQuantity), BomSummaryProjection.Fingerprint(
                await repository.GetBomItemsForUpdateAsync(projectId, BomKind.Standard, default)));
            await repository.ReplaceBomAsync(projectId, BomKind.Standard, rows, default);
            timer.Restart();
            var baseline = await repository.GetBomAsync(projectId, BomKind.Standard, default);
            var baselineReadMs = timer.Elapsed.TotalMilliseconds;
            var savedVersion = BomSummaryProjection.Fingerprint(baseline);
            rows[2] = rows[2] with {SourceQuantityState = new(4,0,6,"Keep","保留现场数量")};
            await repository.ReplaceBomAsync(projectId,BomKind.Standard,rows,default,savedVersion);
            var savedRows=await repository.GetBomItemsForUpdateAsync(projectId,BomKind.Standard,default);
            Assert.Equal(rows[2].SourceQuantityState,savedRows[2].SourceQuantityState);
            await Assert.ThrowsAsync<PdmConflictException>(()=>repository.ReplaceBomAsync(projectId, BomKind.Standard,rows,default,"outdated"));
            Assert.All(baseline, item => Assert.Null(item.InventoryReplacementOriginalMaterialCode));

            rows[0] = BomInventoryReplacement.WithOriginals(rows[0] with { InventoryReplacementMaterialCode = rows[0].DrawingNumber }, ["ORIGINAL-A", "ORIGINAL-B"]);
            rows[1] = BomInventoryReplacement.WithOriginals(rows[1] with { InventoryReplacementMaterialCode = rows[1].DrawingNumber }, ["ORIGINAL-C"]);
            timer.Restart();
            await repository.ReplaceBomAsync(projectId, BomKind.Standard, rows, default);
            var provenanceSaveMs = timer.Elapsed.TotalMilliseconds;
            timer.Restart();
            var current = await repository.GetBomAsync(projectId, BomKind.Standard, default);
            var provenanceReadMs = timer.Elapsed.TotalMilliseconds;
            output.WriteLine($"隔离 MySQL 8.4，185 行，空来源保存/读取 {baselineSaveMs:F1}/{baselineReadMs:F1} ms，两行来源保存/读取 {provenanceSaveMs:F1}/{provenanceReadMs:F1} ms");
            Assert.Equal(rows.Length, current.Count);
            Assert.Equal(new[] { "ORIGINAL-A", "ORIGINAL-B" }, current[0].InventoryReplacementOriginalMaterialCodes);
            Assert.Equal("ORIGINAL-C", current[1].InventoryReplacementOriginalMaterialCode);
            Assert.Equal(rows[0].Remark, current[0].Remark);

            await repository.ApplyBomBatchAsync(projectId, rows, [], [], [], [], [], [], [], default);
            var reloaded = await repository.FindBomItemAsync(projectId, rows[0].Id, default);
            Assert.Equal(new[] { "ORIGINAL-A", "ORIGINAL-B" }, reloaded!.InventoryReplacementOriginalMaterialCodes);
            var same = await repository.UpdateBomMaterialCodeAsync(projectId, rows[0].Id, " stock-1 ", default);
            Assert.Equal("ORIGINAL-A", same.InventoryReplacementOriginalMaterialCode);
            var changed = await repository.UpdateBomMaterialCodeAsync(projectId, rows[0].Id, "OTHER", default);
            Assert.Null(changed.InventoryReplacementMaterialCode);
            Assert.Null(changed.InventoryReplacementOriginalMaterialCode);
            Assert.Equal(rows[0].Remark, changed.Remark);
            Assert.Equal(0, await db.QuerySingleAsync<int>("""
                SELECT COUNT(*) FROM bom_item WHERE id=@id AND (inventory_replacement_material_code IS NOT NULL
                    OR inventory_replacement_original_material_codes IS NOT NULL)
                """, new { id = rows[0].Id }));
            await CheckMaterialCopyAsync(repository, db, projectId);
        }
        finally { await server.ExecuteAsync($"DROP DATABASE `{schema}`"); }
    }

    private async Task CheckMaterialCopyAsync(MySqlPdmRepository repository, MySqlConnection db, Guid projectId)
    {
        var rows = Enumerable.Range(1, 185).Select(i => new BomItem(Guid.NewGuid(), projectId, BomKind.NonStandard, i,
            $"MAT-{i}", "安装板", 2, "001", "6061", $"MODEL-{i}", "B", true)
            { Source = "SolidWorks", SourceDocumentId = Guid.NewGuid(), SourceConfiguration = "默认", SurfaceTreatment = "氧化" }).ToArray();
        var original = rows[0];
        var id = Guid.NewGuid();
        var copy = original with
        {
            Id = id, ReleaseTrackingId = id, Source = "MaterialCopy", SourceInstancePath = $"material-copy/{id:N}",
            DrawingNumber = "", HeatTreatment = "时效", CopiedFromBomItemId = original.Id, CopiedFromReleasePackageId = Guid.NewGuid()
        };
        await repository.ReplaceBomAsync(projectId, BomKind.NonStandard, rows, default);
        var timer = Stopwatch.StartNew();
        var added = await repository.AppendMaterialCopyAsync(copy, original, "qa", default);
        var appendMs = timer.Elapsed.TotalMilliseconds;
        Assert.Equal(186, added.Sequence);
        Assert.Equal(added.Id, (await repository.AppendMaterialCopyAsync(copy, original, "qa", default)).Id);
        await Assert.ThrowsAsync<PdmConflictException>(() => repository.ReplaceBomAsync(projectId, BomKind.NonStandard, rows, default));
        var all = rows.Append(added).ToArray();
        timer.Restart();
        await repository.ApplyBomBatchAsync(projectId, [], all, [], [], [], [], [], [], default, affectedKinds: new HashSet<BomKind> { BomKind.NonStandard });
        var applyMs = timer.Elapsed.TotalMilliseconds;
        var updated = await repository.UpdateBomMaterialCodeAsync(projectId, id, "COPY-1", default);
        Assert.NotEqual(CadPropertyWritebackStatus.Pending, updated.PropertyWritebackStatus);
        await Assert.ThrowsAsync<PdmConflictException>(() => repository.UpdateBomMaterialCodeAsync(projectId, id, "OTHER", default));
        all[^1] = updated with { Quantity = 4 };
        timer.Restart();
        await repository.ReplaceBomAsync(projectId, BomKind.NonStandard, all, default);
        var saveMs = timer.Elapsed.TotalMilliseconds;
        timer.Restart();
        var actual = (await repository.GetBomAsync(projectId, BomKind.NonStandard, default)).Last();
        output.WriteLine($"隔离 MySQL 8.4，185 行追加 {appendMs:F1} ms，186 行整批更新 {applyMs:F1} ms，单行变更保存/读取 {saveMs:F1}/{timer.Elapsed.TotalMilliseconds:F1} ms");
        Assert.Equal(copy.CopiedFromBomItemId, actual.CopiedFromBomItemId);
        Assert.Equal(copy.CopiedFromReleasePackageId, actual.CopiedFromReleasePackageId);
        Assert.Equal(copy.SourceInstancePath, actual.SourceInstancePath);
        Assert.Equal(copy.Source, actual.Source);
        Assert.Equal(copy.Id, actual.ReleaseTrackingId);
        Assert.Equal("COPY-1", actual.DrawingNumber);
        Assert.Equal(4, actual.Quantity);
        var drawing = Guid.NewGuid();
        var version = Guid.NewGuid();
        var hash = new string('a', 64);
        var package = new ReleasePackage(actual.CopiedFromReleasePackageId!.Value, projectId, "RP-COPY-1", ReleasePackageState.Published,
            null, "B", "B", [], DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, "release")
        {
            Scope = ReleaseScope.NonStandardWithDrawing,
            VersionBindings = [new(drawing, version, "B", hash, true, RequiresPromotion: false, DrawingModelDocumentId: original.SourceDocumentId)],
            NonStandardBomSnapshot = [original], SelectedBomItemIds = [original.Id]
        };
        await repository.CreateReleasePackageAsync(package, default);
        var supplement = package with
        {
            Id = Guid.NewGuid(), Number = "RP-COPY-2", Scope = ReleaseScope.NonStandardSupplement,
            NonStandardBomSnapshot = [original, actual], SelectedBomItemIds = [id], PublishedAt = DateTimeOffset.UtcNow.AddMinutes(1)
        };
        await repository.CreateReleasePackageAsync(supplement, default);
        var snapshot = new PdfTitleBlockSnapshot([], new Dictionary<Guid, PdfDrawingTitleBlockSnapshot>
        {
            [drawing] = new(version, hash, new Dictionary<string, string> { ["materialCode"] = actual.DrawingNumber }, [id]) { StrictMaterialCopy = true }
        }, true);
        await db.ExecuteAsync("""
            UPDATE release_package SET pdf_title_block_snapshot_json=@snapshot WHERE id=@supplement;
            INSERT INTO document(id,project_id,drawing_number,name,file_name,kind,lifecycle_state,revision_label,created_at,updated_at)
            VALUES(@drawing,@projectId,'DRW','安装板','DRW.SLDDRW','Drawing','Released','B',UTC_TIMESTAMP(6),UTC_TIMESTAMP(6));
            INSERT INTO document_version(id,document_id,revision_label,version_status,storage_relative_path,file_length,sha256,
                property_snapshot_json,reference_snapshot_json,mechanical_bom_snapshot_json,electrical_bom_snapshot_json,
                release_package_id,created_by,created_at)
            VALUES(@version,@drawing,'B','Released','DRW.SLDDRW',1,@hash,'{}','{}','[]','[]',@origin,'qa',UTC_TIMESTAMP(6));
            """, new { version, drawing, projectId, hash, origin = package.Id, supplement = supplement.Id,
                snapshot = System.Text.Json.JsonSerializer.Serialize(snapshot, System.Text.Json.JsonSerializerOptions.Web) });
        var loaded = Assert.Single(await repository.ListProductionDrawingPackagesAsync(projectId, default), p => p.Id == supplement.Id);
        Assert.Equal(id, Assert.Single(loaded.SelectedBomItemIds));
        Assert.Equal(id, MaterialCopyDelivery.CopyId(loaded, drawing));
        var company = (await repository.GetProjectNumberingOptionsAsync(default)).Organizations.First(item => item.IsActive).Id;
        await db.ExecuteAsync("UPDATE project SET organization_id=@company WHERE id=@projectId", new { company, projectId });
        await repository.CreateUserAsync(new(Guid.NewGuid(), "qa", "测试人员", "unused", UserRole.Administrator, true, CompanyId: company), default);
        await repository.SetRolePermissionsAsync("Administrator", [PermissionCodes.ProjectView, PermissionCodes.ProjectContentView,
            ProductionCenterPermissions.DrawingView, PermissionCodes.ProductionDrawingManage], default);
        var index = await repository.ListProductionDrawingIndexAsync("qa", UserRole.Administrator, false, default);
        Assert.Equal(2, index.Count);
        Assert.Equal("COPY-1", Assert.Single(index, row => row.MaterialCopyBomItemId == id).DrawingNumber);
        Assert.Equal("DRW", Assert.Single(index, row => row.MaterialCopyBomItemId == null).DrawingNumber);

        var variant = MaterialCopyDelivery.VariantId(drawing, id);
        var linkedSnapshot = snapshot with { Drawings = new Dictionary<Guid, PdfDrawingTitleBlockSnapshot>
        {
            [drawing] = new(version, hash, new Dictionary<string, string> { ["materialCode"] = original.DrawingNumber },
                [original.Id]) { LinkedOriginal = true },
            [variant] = snapshot.Drawings[drawing] with { DrawingDocumentId = drawing }
        } };
        await db.ExecuteAsync("""
            UPDATE release_package SET pdf_title_block_snapshot_json=@snapshot, selected_bom_item_ids_json=@selected WHERE id=@supplement
            """, new { supplement = supplement.Id,
                snapshot = System.Text.Json.JsonSerializer.Serialize(linkedSnapshot, System.Text.Json.JsonSerializerOptions.Web),
                selected = System.Text.Json.JsonSerializer.Serialize(new[] { original.Id, id }) });
        var linked = await repository.ListProductionDrawingIndexAsync("qa", UserRole.Administrator, false, default);
        Assert.Equal(2, linked.Count);
        Assert.All(linked, item => Assert.Equal(supplement.Id, item.ReleasePackageId));
        Assert.Equal(variant, Assert.Single(linked, item => item.MaterialCopyBomItemId == id).DeliveryId);
        Assert.Equal(drawing, Assert.Single(linked, item => item.MaterialCopyBomItemId == null).DeliveryId);
        var history = await repository.ListProductionDrawingIndexAsync("qa", UserRole.Administrator, true, default);
        Assert.Equal(3, history.Count);
        Assert.Equal(drawing, Assert.Single(history, item => item.ReleasePackageId == package.Id).DeliveryId);
        await CheckReviewReconciliationAsync(repository, db, projectId, drawing);
        await CheckDraftCleanupAsync(repository, supplement);
    }

    private async Task CheckDraftCleanupAsync(MySqlPdmRepository repository, ReleasePackage source)
    {
        var rows = await repository.GetBomAsync(source.ProjectId, BomKind.NonStandard, default);
        var draft = await repository.SaveBomDraftAsync(source.ProjectId, BomKind.NonStandard,
            source.NonStandardBomSnapshot, "qa", default);
        var version = await repository.UpdateBomVersionReleaseInfoAsync(draft.Id, draft.BaseVersionId,
            "ECN-QA", "设计问题 / 设计变更", "SN", null, ["material"], default);
        var package = source with
        {
            Id = Guid.NewGuid(), Number = "RP-DELETE", State = ReleasePackageState.Draft, PublishedAt = null,
            PublishedPath = null, NonStandardBomVersionId = version.Id, ChangeNumber = version.ChangeNumber!,
            ChangeReason = version.ChangeReason!
        };
        await repository.CreateReleasePackageAsync(package, default);
        var restore = new ReleaseDraftRestore(version, rows, rows.ToArray(), "qa");
        await Assert.ThrowsAsync<PdmConflictException>(() => repository.DeleteDraftReleasePackageAsync(
            package.Id, default, [restore with { Source = rows.Skip(1).ToArray() }]));
        Assert.NotNull(await repository.FindReleasePackageAsync(package.Id, default));
        var watch = Stopwatch.StartNew();
        await repository.DeleteDraftReleasePackageAsync(package.Id, default, [restore]);
        watch.Stop();
        Assert.Null(await repository.FindReleasePackageAsync(package.Id, default));
        var result = (await repository.FindBomVersionAsync(source.ProjectId, version.Id, default))!;
        Assert.Null(result.ChangeNumber);
        Assert.Null(result.ChangeReason);
        Assert.Null(result.EffectiveSerialFrom);
        Assert.Empty(result.ValidationRequiredFields);
        Assert.Equal(rows.Select(row => row.Id), result.Items.Select(row => row.Id));
        output.WriteLine($"恢复工作版 {rows.Count} 行，清理事务 {watch.ElapsedMilliseconds} 毫秒。");
    }

    private async Task CheckReviewReconciliationAsync(MySqlPdmRepository repository, MySqlConnection db, Guid projectId, Guid drawing)
    {
        var snapshot = Guid.NewGuid();
        await db.ExecuteAsync("""
            INSERT INTO reference_snapshot(id,project_id,root_document_id,captured_at,captured_by,sha256,root_json)
            VALUES(@snapshot,@projectId,@drawing,UTC_TIMESTAMP(6),'qa',@hash,'{}');
            INSERT INTO project_reference_root(project_id,reference_snapshot_id,updated_at)
            VALUES(@projectId,@snapshot,UTC_TIMESTAMP(6))
            """, new { projectId, drawing, snapshot, hash = new string('e', 64) });
        var initial = await repository.ReadArchiveBomSourceAsync(projectId, default);
        var standard = initial.Items.Where(row => row.Kind == BomKind.Standard).ToArray();
        var nonStandard = initial.Items.Where(row => row.Kind == BomKind.NonStandard).ToArray();
        var held = standard[3];
        var other = standard[4];
        var package = new ReleasePackage(Guid.NewGuid(), projectId, "RP-ACTIVE", ReleasePackageState.Approval,
            null, "C", "C", [], DateTimeOffset.UtcNow, null, null)
        {
            Scope = ReleaseScope.StandardSupplement,
            StandardBomSnapshot = standard, NonStandardBomSnapshot = nonStandard, SelectedBomItemIds = [held.Id]
        };
        var timer = Stopwatch.StartNew();
        await repository.ApplyBomBatchAsync(projectId, standard, nonStandard, [], [], [], [], [], [], default,
            archive: new(snapshot, initial, "qa", []));
        var baseline = timer.Elapsed.TotalMilliseconds;
        var source = await repository.ReadArchiveBomSourceAsync(projectId, default);
        await repository.CreateReleasePackageAsync(package, default);
        var active = Assert.Single(await repository.ListActiveBomLocksAsync(projectId, default));
        Assert.Equal(package.Id, active.PackageId);
        Assert.True(active.Contains(held));
        Assert.False(active.Contains(other));
        Assert.False(active.Contains(nonStandard[0]));
        const string message = "审批行已保留原值，等待自动重新对账。";
        var work = new ArchiveBatchFollowup(new(Guid.NewGuid(), projectId, "qa", "", [])
            { FollowupPending = true, BomUpdateError = message }, [])
            { ReconciliationOnly = true, HandoffsComplete = true, ReleaseWait = new([package.Id], message) };
        var write = new ArchiveBomWrite(snapshot, source, "qa", []) { DeferredFollowup = work };
        standard[3] = held with { Quantity = 8 };
        standard[4] = other with { Quantity = 9 };
        await Assert.ThrowsAsync<ArchiveBomDeferredException>(() =>
            repository.ApplyBomBatchAsync(projectId, standard, nonStandard, [], [], [], [], [], [], default, archive: write));
        Assert.Null(await repository.FindArchiveBomWarningAsync(projectId, default));
        Assert.Equal(other.Quantity, (await repository.FindBomItemAsync(projectId, other.Id, default))!.Quantity);
        standard[3] = held;
        timer.Restart();
        await repository.ApplyBomBatchAsync(projectId, standard, nonStandard, [], [], [], [], [], [], default, archive: write);
        output.WriteLine($"隔离 MySQL 8.4，{initial.Items.Length} 行，无审批提交 {baseline:F1} ms，保留审批行并排队 {timer.Elapsed.TotalMilliseconds:F1} ms");
        Assert.Equal(held.Quantity, (await repository.FindBomItemAsync(projectId, held.Id, default))!.Quantity);
        Assert.Equal(9, (await repository.FindBomItemAsync(projectId, other.Id, default))!.Quantity);
        Assert.Equal(message, await repository.FindArchiveBomWarningAsync(projectId, default));
        Assert.Empty(await repository.ListArchiveBatchFollowupsAsync(1, default));
        await db.ExecuteAsync("UPDATE release_package SET state='Rejected' WHERE id=@id", new { id = package.Id });
        var ready = Assert.Single(await repository.ListArchiveBatchFollowupsAsync(1, default));
        Assert.True(ready.ReconciliationOnly);
        Assert.Equal(work.Receipt.BatchId, ready.Receipt.BatchId);
        await repository.FinishArchiveBomFollowupsAsync([ready], null, default);
        Assert.Null(await repository.FindArchiveBomWarningAsync(projectId, default));
    }
}

public sealed class PrivateBomMySqlFactAttribute : FactAttribute
{
    public PrivateBomMySqlFactAttribute()
    {
        if (!Regex.IsMatch(Environment.GetEnvironmentVariable("UPLM_MV_TEST_PIPE") ?? "", "^UPLM_MV_QA_[a-f0-9]{32}$"))
            Skip = "需要隔离的本机 MySQL 命名管道。";
    }
}
