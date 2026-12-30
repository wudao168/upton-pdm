using Dapper;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MySqlConnector;
using Upton.Pdm.Application;
using Upton.Pdm.Infrastructure;

namespace Upton.Pdm.Domain.Tests;

public sealed class BomSetReleaseMySqlTests
{
    [PrivateBomMySqlFact]
    public async Task FrozenSetSelectionSurvivesDetailListDraftUpdateAndProductionDrawingReads()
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
        var schema = $"bom_set_release_{Guid.NewGuid():N}";
        await server.ExecuteAsync($"CREATE DATABASE `{schema}`");
        try
        {
            connection.Database = schema;
            var options = Options.Create(new PdmDatabaseOptions { Provider = "MySql", ConnectionString = connection.ConnectionString });
            await new MySqlMigrationRunner(options, NullLogger<MySqlMigrationRunner>.Instance, TimeProvider.System).RunAsync(default);
            await using var db = new MySqlConnection(connection.ConnectionString);
            await db.OpenAsync();
            var projectId = Guid.NewGuid();
            await db.ExecuteAsync("""
                INSERT INTO project(id,code,name,owner,vault_location,release_location,is_active,row_version,quantity,created_at,updated_at)
                VALUES(@projectId,'SET-QA','按套发布验收','qa','vault','release',1,1,3,UTC_TIMESTAMP(6),UTC_TIMESTAMP(6))
                """, new { projectId });
            var repository = new MySqlPdmRepository(options, TimeProvider.System);
            var draft = Package(projectId, BomKind.Standard);
            await repository.CreateReleasePackageAsync(draft, default);
            VerifyFrozen(draft, Assert.Single(await repository.ListReleasePackagesAsync(projectId, default)));
            var detail = Assert.IsType<ReleasePackage>(await repository.FindReleasePackageAsync(draft.Id, default));
            VerifyFrozen(draft, detail);

            // 仅更改紧急程度。若按 ID 读取漏掉配置，这次保存会把库中的冻结快照置空。
            var edited = await repository.UpdateDraftReleasePackageAsync(detail with { DrawingPriority = "Urgent" }, default);
            Assert.Equal("Urgent", edited.DrawingPriority);
            Assert.True(edited.RowVersion > detail.RowVersion);
            VerifyFrozen(draft, edited);
            await Assert.ThrowsAsync<PdmConflictException>(() => repository.UpdateDraftReleasePackageAsync(detail, default));
            var reopened = new MySqlPdmRepository(options, TimeProvider.System);
            VerifyFrozen(draft, Assert.IsType<ReleasePackage>(await reopened.FindReleasePackageAsync(draft.Id, default)));
            VerifyFrozen(draft, Assert.Single(await reopened.ListReleasePackagesAsync(projectId, default)));

            // 生产图纸按已发布非标件单独投影，不能依赖完整发布列表恰好包含该字段。
            var drawing = Package(projectId, BomKind.NonStandard) with
            {
                State = ReleasePackageState.Published, PublishedAt = DateTimeOffset.UtcNow, PublishedPath = "release"
            };
            await repository.CreateReleasePackageAsync(drawing, default);
            VerifyFrozen(drawing, Assert.Single(await reopened.ListProductionDrawingPackagesAsync(projectId, default)));

            // 旧发布包沿用默认保护。只有实际完成发布事务的包具备历史 BOM 同步依据。
            Assert.False((await reopened.FindReleasePackageAsync(drawing.Id, default))!.EnablesHistoricalBomSync);
            Assert.False((await reopened.FindReleasePackageAsync(draft.Id, default))!.EnablesHistoricalBomSync);
            await db.ExecuteAsync("UPDATE release_package SET state='Publishing' WHERE id=@Id", new { draft.Id });
            await repository.MarkPublishedAsync(draft.Id, "release", DateTimeOffset.UtcNow, default);
            var published = await reopened.ListReleasePackagesAsync(projectId, default);
            Assert.True(published.Single(package => package.Id == draft.Id).EnablesHistoricalBomSync);
            Assert.False(published.Single(package => package.Id == drawing.Id).EnablesHistoricalBomSync);

            var electrical = Package(projectId, BomKind.Electrical) with
            {
                Number = "RP-ELECTRICAL-LEGACY", Scope = ReleaseScope.ElectricalFormal,
                State = ReleasePackageState.Published, PublishedAt = DateTimeOffset.UtcNow, PublishedPath = "release"
            };
            await repository.CreateReleasePackageAsync(electrical, default);
            var locked = (await repository.FindReleasePackageAsync(electrical.Id, default))!;
            var key = new U9BomLedgerKey(projectId, ProjectBomHeaderKind.Electrical, "01", "7", "02010010361", "A1");
            var ledger = new U9BomLedger(key, 1, [], [], null, null, null);
            await repository.SaveBomLedgerAsync(ledger, 0, default);
            var audit = new AuditEntry(Guid.NewGuid(), DateTimeOffset.UtcNow, "qa", "u9.bom.historical-electrical-create",
                nameof(ReleasePackage), locked.Id.ToString(), "隔离验证") { ProjectScopeId = projectId };
            await Assert.ThrowsAsync<PdmConflictException>(() => repository.BeginHistoricalElectricalCreationAsync(
                ledger, locked.Id, locked.RowVersion, audit, default));
            Assert.False((await reopened.FindReleasePackageAsync(locked.Id, default))!.EnablesHistoricalBomSync);
            Assert.DoesNotContain(await reopened.ListProjectAuditAsync(projectId, 50, default), entry => entry.Id == audit.Id);
            var allowed = ledger with { Key = key with { ItemCode = "02010010362" } };
            await repository.BeginHistoricalElectricalCreationAsync(allowed, locked.Id, locked.RowVersion, audit, default);
            Assert.True((await reopened.FindReleasePackageAsync(locked.Id, default))!.EnablesHistoricalBomSync);
            Assert.Contains(await reopened.ReadBomLedgersAsync(projectId, default), entry => entry.Key == allowed.Key);
            Assert.Contains(await reopened.ListProjectAuditAsync(projectId, 50, default), entry => entry.Id == audit.Id);
        }
        finally
        {
            await server.ExecuteAsync($"DROP DATABASE `{schema}`");
        }
    }

    private static ReleasePackage Package(Guid projectId, BomKind kind)
    {
        var item = new BomItem(Guid.NewGuid(), projectId, kind, 1, "QA-01", "测试支架", 2, "件", null, "A", "V1", true);
        // 工程单耗 2，配置单耗 3，本次 1 套，提前发布 1 件，需补发 2 件。回退到工程单耗会算错目标量。
        var configuration = new BomSetReleaseSnapshot(Guid.NewGuid(), "加强配置", 7, "bom-7", "preview-7",
            [new(item.Id, 3) { BomQuantity = 2, DrawingNumber = item.DrawingNumber }],
            [new("QA-01", item.DrawingNumber, item.Name, item.Unit, 3, 1, 2, 3, 1, [item.Id])]);
        return new ReleasePackage(Guid.NewGuid(), projectId, $"RP-SET-{kind}", ReleasePackageState.Draft,
            null, "", "", [], DateTimeOffset.UtcNow, null, null)
        {
            Scope = kind == BomKind.Standard ? ReleaseScope.StandardFormal : ReleaseScope.NonStandardWithDrawing,
            StandardBomSnapshot = kind == BomKind.Standard ? [item] : [],
            NonStandardBomSnapshot = kind == BomKind.NonStandard ? [item] : [],
            SelectedBomItemIds = [item.Id], WholeSetMultiplier = 1,
            SetSelection = new ReleaseSetSelection(3, 0, 1, null)
            {
                Configuration = configuration, DemandQuantities = new Dictionary<Guid, decimal> { [item.Id] = 3 }
            }
        };
    }

    private static void VerifyFrozen(ReleasePackage original, ReleasePackage actual)
    {
        Assert.Equal(original.Id, actual.Id);
        var selection = Assert.IsType<ReleaseSetSelection>(actual.SetSelection);
        Assert.Equal((3, 0, 1), (selection.DemandSets, selection.PublishedSets, selection.ReleaseSets));
        var frozen = Assert.IsType<BomSetReleaseSnapshot>(selection.Configuration);
        Assert.Equal(original.SetSelection!.Configuration!.ConfigurationId, frozen.ConfigurationId);
        Assert.Equal(("加强配置", 7L, "bom-7", "preview-7"), (frozen.Name, frozen.Revision, frozen.BomFingerprint, frozen.PreviewKey));
        var item = Assert.Single(original.Scope == ReleaseScope.StandardFormal ? actual.StandardBomSnapshot : actual.NonStandardBomSnapshot);
        Assert.Equal(Assert.Single(original.SelectedBomItemIds), item.Id);
        Assert.Equal(3m, actual.DemandQuantity(item));
        Assert.Equal(Assert.Single(original.SetSelection.Configuration.Items), Assert.Single(frozen.Items));
        var line = Assert.Single(frozen.Rows);
        Assert.Equal(item.Id, Assert.Single(line.SourceBomItemIds));
        Assert.Equal((3m, 1m, 2m, 3m, 1m),
            (line.TargetQuantity, line.CreditedQuantity, line.Quantity, line.BatchQuantity, line.PublishedQuantity));
    }
}
