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

public sealed class ProjectGalleryBatchMySqlTests(ITestOutputHelper output)
{
    [PrivateGalleryMySqlFact]
    public async Task BatchUsesActualScopeAndKeepsPinsReceiptsAndRecycleAuditAtomic()
    {
        var config = new MySqlConnectionStringBuilder
        {
            Server = ".", ConnectionProtocol = MySqlConnectionProtocol.NamedPipe, PipeName = Environment.GetEnvironmentVariable("UPLM_MV_TEST_PIPE"),
            UserID = "root", SslMode = MySqlSslMode.Disabled, GuidFormat = MySqlGuidFormat.Binary16, AllowUserVariables = true
        };
        await using var server = new MySqlConnection(config.ConnectionString);
        await server.OpenAsync();
        Assert.Equal(1, await server.QuerySingleAsync<int>("SELECT @@skip_networking"));
        var schema = $"gallery_batch_qa_{Guid.NewGuid():N}";
        await server.ExecuteAsync($"CREATE DATABASE `{schema}`");
        try
        {
            config.Database = schema;
            var options = Options.Create(new PdmDatabaseOptions { Provider = "MySql", ConnectionString = config.ConnectionString });
            var migrations = new MySqlMigrationRunner(options, NullLogger<MySqlMigrationRunner>.Instance, TimeProvider.System);
            await migrations.RunAsync(default);
            await using var db = new MySqlConnection(config.ConnectionString);
            await db.OpenAsync();
            var history = await MySqlMigrationRunner.FindHistoryTableAsync(db);
            Assert.True(history is "plm_schema_migration" or "pdm_schema_migration");
            const string version = "241_project_gallery_pins";
            await db.ExecuteAsync($"DELETE FROM {history} WHERE version=@version", new { version });
            await migrations.RunAsync(default);
            Assert.Equal(1, await db.QuerySingleAsync<int>($"SELECT COUNT(*) FROM {history} WHERE version=@version", new { version }));

            var project = Guid.NewGuid(); var gallery = Guid.NewGuid(); var restricted = Guid.NewGuid(); var outside = Guid.NewGuid(); var child = Guid.NewGuid();
            await SeedAsync(db, project, gallery, restricted, outside, child);
            var repository = new MySqlProjectFileRepository(options, TimeProvider.System);
            var photos = await db.QueryAsync<Guid>("SELECT id FROM project_file WHERE folder_id=@gallery AND file_name LIKE '%.png' ORDER BY file_name", new { gallery });
            var first = photos.First();
            var blocked = await db.QuerySingleAsync<Guid>("SELECT id FROM project_file WHERE folder_id=@restricted", new { restricted });
            var unrelated = await db.QueryFirstAsync<Guid>("SELECT id FROM project_file WHERE folder_id=@outside", new { outside });
            var folders = new Dictionary<Guid, Guid?> { [gallery] = null, [restricted] = gallery };
            var clock = Stopwatch.StartNew();
            for (var i = 0; i < 6; i++)
                await repository.ListGalleryMediaAsync(project, project, [gallery, restricted], ProjectGalleryMedia.Extensions(null), 0, 24, DateTimeOffset.UtcNow, default);
            var listBefore = clock.Elapsed.TotalMilliseconds / 6;

            var batch = new ProjectGalleryBatch(project, project, ProjectGalleryAction.Pin, [gallery, restricted], [gallery],
                ProjectGalleryMedia.Extensions("image"), [first, blocked, unrelated], [], null, Guid.NewGuid(), folders);
            var attempts = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => repository.ApplyGalleryBatchAsync(batch, "qa", UserRole.Administrator, default)));
            Assert.All(attempts, result => Assert.Equal(new ProjectGalleryBatchResult(1, 1, 2), result));
            Assert.Equal(1, await db.QuerySingleAsync<int>("SELECT COUNT(*) FROM project_gallery_pin"));
            var mainList = await repository.ListGalleryMediaAsync(project, project, [gallery, restricted], ProjectGalleryMedia.Extensions("image"), 0, 24, DateTimeOffset.UtcNow, default);
            Assert.Equal(first, mainList.Files[0].Id);
            Assert.Contains(first, mainList.PinnedFileIds);
            var childList = await repository.ListGalleryMediaAsync(child, project, [gallery, restricted], ProjectGalleryMedia.Extensions(null), 0, 24, DateTimeOffset.UtcNow, default);
            Assert.Empty(childList.PinnedFileIds);
            await Assert.ThrowsAsync<PdmConflictException>(() => repository.ApplyGalleryBatchAsync(batch with { Action = ProjectGalleryAction.Unpin }, "qa", UserRole.Administrator, default));

            var all = batch with { FileIds = null, SelectionAsOf = DateTimeOffset.UtcNow, ExcludedIds = [first], OperationId = Guid.NewGuid() };
            clock.Restart();
            var allPins = await repository.ApplyGalleryBatchAsync(all, "qa", UserRole.Administrator, default);
            var elapsedBatch = clock.Elapsed.TotalMilliseconds;
            Assert.Equal(new(184, 184, 1), allPins);
            clock.Restart();
            for (var i = 0; i < 6; i++)
                await repository.ListGalleryMediaAsync(project, project, [gallery, restricted], ProjectGalleryMedia.Extensions(null), 0, 24, DateTimeOffset.UtcNow, default);
            output.WriteLine($"C 盘隔离 MySQL 8.4，698 个文件，图库可见 198 个；6 次本地列表均值 无置顶/185 置顶 {listBefore:F2}/{clock.Elapsed.TotalMilliseconds / 6:F2} ms，184 项批量置顶 {elapsedBatch:F2} ms");
            await CompareListAsync(db, repository, project, gallery, restricted);

            var recycle = batch with { Action = ProjectGalleryAction.Recycle, FileIds = [first], OperationId = Guid.NewGuid() };
            await db.ExecuteAsync("CREATE TRIGGER reject_gallery_audit BEFORE INSERT ON audit_entry FOR EACH ROW SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT='private rollback test'");
            await Assert.ThrowsAsync<MySqlException>(() => repository.ApplyGalleryBatchAsync(recycle, "qa", UserRole.Administrator, default));
            await db.ExecuteAsync("DROP TRIGGER reject_gallery_audit");
            Assert.Null((await repository.FindAsync(first, default))!.DeletedAt);
            Assert.Equal(0, await db.QuerySingleAsync<int>("SELECT COUNT(*) FROM project_gallery_batch_receipt WHERE operation_id=@operation", new { operation = recycle.OperationId }));
            Assert.Equal(new(1, 1, 0), await repository.ApplyGalleryBatchAsync(recycle, "qa", UserRole.Administrator, default));
            Assert.NotNull((await repository.FindAsync(first, default))!.DeletedAt);
            Assert.Equal(1, await db.QuerySingleAsync<int>("SELECT COUNT(*) FROM audit_entry WHERE action_name='project.file.delete' AND entity_id=@id", new { id = first.ToString() }));
            await repository.SetDeletedAsync(first, false, "qa", default);
            Assert.Equal(new(1, 1, 0), await repository.ApplyGalleryBatchAsync(recycle, "qa", UserRole.Administrator, default));
            Assert.Null((await repository.FindAsync(first, default))!.DeletedAt);

            await db.ExecuteAsync("UPDATE project_folder SET parent_folder_id=@outside WHERE id=@restricted", new { outside, restricted });
            var staleDirectory = batch with { ActionFolders = [restricted], FileIds = [blocked], OperationId = null };
            Assert.Equal(new(0, 0, 1), await repository.ApplyGalleryBatchAsync(staleDirectory, "qa", UserRole.Administrator, default));

            var legacyVersion = (await repository.FindAsync(first, default))!.CurrentVersion!;
            await db.ExecuteAsync("""
                INSERT INTO project_application_presales_upload(id,company_id,applicant,uploaded_at,payload_json)
                VALUES(@id,@project,'qa',UTC_TIMESTAMP(6),JSON_OBJECT())
                """, new { legacyVersion.Id, project });
            // Simulate an existing application archive at the point this migration is first applied.
            const string downloadOnlyMigration = "251_project_file_download_only";
            await db.ExecuteAsync("ALTER TABLE project_file DROP COLUMN download_only");
            await db.ExecuteAsync($"DELETE FROM {history} WHERE version=@downloadOnlyMigration", new { downloadOnlyMigration });
            await migrations.RunAsync(default);
            Assert.True((await repository.FindVersionAsync(first, legacyVersion.Id, default))!.DownloadOnly);
            Assert.True((await repository.FindAsync(first, default))!.CurrentVersion!.DownloadOnly);
            var archived = await repository.AddVersionAsync(new(Guid.NewGuid(), project, gallery, "presales-fixture.png", "C:/fixture", "presales/content.bin",
                1, new string('A', 64), DateTimeOffset.UtcNow) { DownloadOnly = true }, "qa", null, default);
            Assert.True(archived.CurrentVersion!.DownloadOnly);
            var next = await repository.AddVersionAsync(new(Guid.NewGuid(), project, gallery, archived.FileName, "C:/fixture", "presales/later.bin",
                1, new string('B', 64), DateTimeOffset.UtcNow), "qa", null, default);
            Assert.True(next.CurrentVersion!.DownloadOnly);
            var downloadable = await repository.ListGalleryMediaAsync(project, project, [gallery], ProjectGalleryMedia.Extensions(null), 0, 24, DateTimeOffset.UtcNow, default);
            Assert.Equal(196, downloadable.Total);
            Assert.DoesNotContain(downloadable.Files, file => file.Id == archived.Id || file.Id == first);
            var excluded = batch with { FileIds = [first, archived.Id], OperationId = null };
            Assert.Equal(new(0, 0, 2), await repository.ApplyGalleryBatchAsync(excluded, "qa", UserRole.Administrator, default));
        }
        finally { await server.ExecuteAsync($"DROP DATABASE `{schema}`"); }
    }

    private async Task CompareListAsync(MySqlConnection db, MySqlProjectFileRepository repository, Guid project, Guid gallery, Guid restricted)
    {
        const string oldFilters = """
              WHERE f.root_project_id=@project AND f.folder_id IN @folders AND f.reset_snapshot_id IS NULL AND f.deleted_at IS NULL
                AND LOCATE('.',f.file_name)>0 AND LOWER(SUBSTRING_INDEX(f.file_name,'.',-1)) IN @extensions
            """;
        const string oldCount = "SELECT COUNT(*) FROM project_file f" + oldFilters
            + " AND EXISTS(SELECT 1 FROM project_file_version v WHERE v.project_file_id=f.id);";
        const string oldPage = """
            SELECT f.id,f.root_project_id,f.folder_id,f.file_name,f.description,f.created_by,f.created_at,f.updated_by,f.updated_at,f.deleted_at,f.deleted_by,
                v.id version_id,v.version_number,v.file_name version_file_name,v.storage_root,v.storage_relative_path,v.file_length,v.sha256,v.uploaded_by,v.uploaded_at,v.comment,v.upload_project_id
            FROM project_file f LEFT JOIN project_file_version v ON v.id=(SELECT v2.id FROM project_file_version v2
                WHERE v2.project_file_id=f.id ORDER BY v2.uploaded_at DESC,v2.version_number DESC LIMIT 1)
            """ + oldFilters + " AND v.id IS NOT NULL ORDER BY f.updated_at DESC,f.id DESC LIMIT 24;";
        var args = new { project, folders = new[] { gallery, restricted }, extensions = ProjectGalleryMedia.Extensions(null) };
        var old = new List<double>(); var updated = new List<double>();
        for (var i = 0; i < 20; i++)
        {
            if (i % 2 == 0) { await Before(i); await After(i); }
            else { await After(i); await Before(i); }
        }
        output.WriteLine($"同一隔离 MySQL 数据，交替预热各4次后每版本16次。旧列表 SQL/映射与新列表中位耗时 {Median(old):F2}/{Median(updated):F2} ms，均检查 198 条总数、返回 24 条。");

        async Task Before(int i)
        {
            var clock = Stopwatch.StartNew();
            using var result = await db.QueryMultipleAsync(oldCount + oldPage, args);
            Assert.Equal(198, await result.ReadSingleAsync<int>());
            Assert.Equal(24, (await result.ReadAsync()).Count());
            if (i >= 4) old.Add(clock.Elapsed.TotalMilliseconds);
        }
        async Task After(int i)
        {
            var clock = Stopwatch.StartNew();
            var page = await repository.ListGalleryMediaAsync(project, project, args.folders, args.extensions, 0, 24, DateTimeOffset.UtcNow, default);
            Assert.Equal(198, page.Total);
            Assert.Equal(24, page.Files.Count);
            if (i >= 4) updated.Add(clock.Elapsed.TotalMilliseconds);
        }
        static double Median(List<double> values)
        {
            values.Sort();
            return (values[7] + values[8]) / 2;
        }
    }

    private static Task SeedAsync(MySqlConnection db, Guid project, Guid gallery, Guid restricted, Guid outside, Guid child) => db.ExecuteAsync("""
        INSERT INTO project(id,code,name,owner,vault_location,release_location,is_active,row_version,created_at,updated_at)
        VALUES(@project,'GALLERY-BATCH-QA','图库测试','qa','vault','release',1,1,UTC_TIMESTAMP(6),UTC_TIMESTAMP(6));
        INSERT INTO project(id,code,name,owner,vault_location,release_location,is_active,row_version,created_at,updated_at,parent_project_id,root_project_id)
        VALUES(@child,'GALLERY-BATCH-QA-1','图库子项目','qa','vault','release',1,1,UTC_TIMESTAMP(6),UTC_TIMESTAMP(6),@project,@project);
        INSERT INTO project_folder(id,root_project_id,parent_folder_id,folder_key,template_key,name,purpose,sort_order,is_system,inherit_permissions,created_at,updated_at)
        VALUES(@gallery,@project,NULL,'media','media','照片视频','Standard',1,1,1,UTC_TIMESTAMP(6),UTC_TIMESTAMP(6)),
            (@restricted,@project,@gallery,'restricted','custom','受限','Standard',2,0,1,UTC_TIMESTAMP(6),UTC_TIMESTAMP(6)),
            (@outside,@project,NULL,'other','other','其他','Standard',3,1,1,UTC_TIMESTAMP(6),UTC_TIMESTAMP(6));
        INSERT INTO project_file(id,root_project_id,folder_id,file_name,created_by,created_at,updated_by,updated_at)
        WITH RECURSIVE numbers AS (SELECT 1 AS i UNION ALL SELECT i+1 FROM numbers WHERE i<698)
        SELECT UUID_TO_BIN(UUID()),@project,CASE WHEN i<=197 THEN @gallery WHEN i=198 THEN @restricted ELSE @outside END,
            CONCAT('TEST-',LPAD(i,3,'0'),CASE WHEN i<=185 OR i=198 THEN '.png' WHEN i<=197 THEN '.mp4' ELSE '.pdf' END),
            'qa',UTC_TIMESTAMP(6),'qa',UTC_TIMESTAMP(6) FROM numbers;
        INSERT INTO project_file_version(id,project_file_id,version_number,file_name,storage_root,storage_relative_path,file_length,sha256,uploaded_by,uploaded_at)
        SELECT UUID_TO_BIN(UUID()),id,1,file_name,'C:/fixture',file_name,65536,REPEAT('A',64),'qa',UTC_TIMESTAMP(6)
        FROM project_file WHERE root_project_id=@project;
        """, new { project, gallery, restricted, outside, child });
}

public sealed class PrivateGalleryMySqlFactAttribute : FactAttribute
{
    public PrivateGalleryMySqlFactAttribute()
    {
        if (!Regex.IsMatch(Environment.GetEnvironmentVariable("UPLM_MV_TEST_PIPE") ?? "", "^UPLM_MV_QA_[a-f0-9]{32}$"))
            Skip = "需要隔离的本机 MySQL 命名管道。";
    }
}
