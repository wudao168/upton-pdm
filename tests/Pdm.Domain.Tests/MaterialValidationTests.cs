using System.Diagnostics;
using Dapper;
using Microsoft.Extensions.Options;
using MySqlConnector;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;
using Upton.Pdm.Infrastructure;
using Xunit.Abstractions;

namespace Upton.Pdm.Domain.Tests;

public sealed class MaterialValidationTests(ITestOutputHelper output)
{
    [Fact]
    public void Initial_grant_survives_revocation_without_widening_other_roles()
    {
        var admin = new AuthorizationTemplate("administrator","管理员","",[],"Administrator");
        var engineer = admin with { RoleCode="Engineer" };
        var initial = AuthorizationMigration.EnableMaterialValidationDefaults(new AuthorizationSettings(1,[admin,engineer],[],[],DateTimeOffset.UtcNow));
        Assert.Contains(initial.Templates[0].Grants,g => g.Permission == PermissionCodes.MaterialValidationManage);
        Assert.Empty(initial.Templates[1].Grants);
        var revoked = initial with { Templates=[admin,engineer] };
        Assert.Same(revoked,AuthorizationMigration.EnableMaterialValidationDefaults(revoked));
    }

    [Fact]
    public async Task Direct_material_writes_require_current_grant_and_stay_in_the_selected_company()
    {
        var permissions = new InMemoryPdmRepository(TimeProvider.System);
        var materials = new InMemoryMaterialRepository(TimeProvider.System,permissions);
        var plans = new InMemoryValidationPlanRepository(permissions,materials);
        var service = new MaterialValidationLinkService(permissions,materials,new InMemoryStandardLibraryRepository(),plans);
        var now=DateTimeOffset.UtcNow;
        var firstCompany=Guid.NewGuid();
        var otherCompany=Guid.NewGuid();
        var category=await materials.FindCategoryAsync("0102",default);
        var master=await materials.CreateMaterialAsync(new(Guid.NewGuid(),"VAL-TEST","验收料品",MaterialKind.Standard,
            MaterialSupplyMode.Purchase,"001",null,null,null,null,null,null,null,null,MaterialApprovalStatus.Approved,
            "qa",now,"0102",null,null,MaterialSyncStatus.Succeeded,"qa",now,"qa",now,1,"0102"),category!,default);
        var group=await plans.CreateCategoryAsync(new(Guid.NewGuid(),"气动",1,true,null,0,0,"qa",now,"qa",now,1),default);
        var item=await plans.CreateItemAsync(new(Guid.NewGuid(),group.Id,"泄漏检查","内部评审",1,true,null,0,"qa",now,"qa",now,1),default);
        void Session(Guid company,params string[] codes) => TenantContext.Set(new(Guid.NewGuid(),company,company,"qa","Engineer",false,codes.ToHashSet())
            { Authorization=new AuthorizationSettings(1,[],[],[],now) });
        try
        {
            Session(firstCompany,PermissionCodes.MaterialView,PermissionCodes.MaterialValidationManage);
            Assert.Contains(item.Id,(await service.SaveAsync(master.Id,[],[item.Id],"qa",UserRole.Engineer,default)).ItemIds);
            Session(firstCompany,PermissionCodes.MaterialView);
            Assert.False((await service.ReadAsync(master.Id,"qa",UserRole.Engineer,default)).CanManage);
            await Assert.ThrowsAsync<UnauthorizedAccessException>(()=>service.SaveAsync(master.Id,[item.Id],[],"qa",UserRole.Engineer,default));
            Session(otherCompany,PermissionCodes.MaterialView,PermissionCodes.MaterialValidationManage);
            Assert.Empty((await service.ReadAsync(master.Id,"qa",UserRole.Engineer,default)).ItemIds);
            Session(firstCompany);
            await Assert.ThrowsAsync<UnauthorizedAccessException>(()=>service.ReadAsync(master.Id,"qa",UserRole.Engineer,default));
        }
        finally { TenantContext.Clear(); }
    }

    [PrivateMaterialValidationFact]
    public async Task Saved_bom_links_are_company_scoped_idempotent_and_preserve_plan_execution()
    {
        var pipe = Environment.GetEnvironmentVariable("UPLM_MV_TEST_PIPE")!;
        var config = new MySqlConnectionStringBuilder { Server=".", ConnectionProtocol=MySqlConnectionProtocol.NamedPipe,
            PipeName=pipe,AllowUserVariables=true,UserID="root",SslMode=MySqlSslMode.Disabled,GuidFormat=MySqlGuidFormat.Binary16,Pooling=false };
        await using var server = new MySqlConnection(config.ConnectionString);
        await server.OpenAsync();
        Assert.Equal(1,await server.ExecuteScalarAsync<int>("SELECT @@skip_networking"));
        var schema = "mv_qa_" + Guid.NewGuid().ToString("N");
        await server.ExecuteAsync($"CREATE DATABASE {schema} CHARACTER SET utf8mb4 COLLATE utf8mb4_0900_ai_ci");
        config.Database=schema;
        await using var db=new MySqlConnection(config.ConnectionString);
        await db.OpenAsync();
        await db.ExecuteAsync("""
            CREATE TABLE project(id BINARY(16) PRIMARY KEY,organization_id BINARY(16),is_active TINYINT NOT NULL DEFAULT 1);
            CREATE TABLE project_plan(project_id BINARY(16) PRIMARY KEY,current_stage VARCHAR(40),payload_json JSON);
            CREATE TABLE material_master(id BINARY(16) PRIMARY KEY,material_code VARCHAR(160) UNIQUE,u9_item_code VARCHAR(160),name VARCHAR(300),source_bom_item_id BINARY(16),created_at DATETIME(6),is_archived TINYINT DEFAULT 0,KEY(source_bom_item_id));
            CREATE TABLE bom_item(id BINARY(16) PRIMARY KEY,project_id BINARY(16),drawing_number VARCHAR(160),bom_kind VARCHAR(32) DEFAULT 'Standard',quantity INT DEFAULT 1,deleted_at DATETIME,is_manually_excluded TINYINT DEFAULT 0,is_pending_removal TINYINT DEFAULT 0,KEY(project_id,drawing_number));
            CREATE TABLE bom_material_link(bom_item_id BINARY(16) PRIMARY KEY,material_id BINARY(16));
            CREATE TABLE audit_entry(id BINARY(16) PRIMARY KEY,occurred_at DATETIME(6),actor VARCHAR(100),action_name VARCHAR(120),entity_type VARCHAR(120),entity_id VARCHAR(160),detail_json JSON);
            CREATE TABLE role_definition(role_code VARCHAR(50) PRIMARY KEY);
            CREATE TABLE role_permission(role_code VARCHAR(50),permission_code VARCHAR(80),updated_at DATETIME(6), PRIMARY KEY(role_code,permission_code));
            """);
        async Task Migrate(string name, string? stop = null)
        {
            var assembly=typeof(MySqlMigrationRunner).Assembly;
            using var stream=assembly.GetManifestResourceStream(assembly.GetManifestResourceNames().Single(n=>n.EndsWith(name)))!;
            using var reader=new StreamReader(stream);
            var sql=await reader.ReadToEndAsync();
            await db.ExecuteAsync(stop==null ? sql : sql[..sql.IndexOf(stop,StringComparison.Ordinal)]);
        }
        await Migrate("095_validation_plans.sql");
        await Migrate("097_validation_plan_approval_and_files.sql");
        await Migrate("098_validation_plan_execution_records.sql");
        await Migrate("099_validation_plan_manual_items.sql");
        await db.ExecuteAsync("ALTER TABLE validation_plan_approval_task ADD emergency_roles_json JSON, ADD participants_json JSON");
        await db.ExecuteAsync("ALTER TABLE project_validation_plan_item ADD reviewer VARCHAR(100), ADD validation_standard VARCHAR(1000), ADD source_adoption_id BINARY(16)");
        var a=Guid.NewGuid(); var b=Guid.NewGuid(); var company=Guid.NewGuid(); var p=Guid.NewGuid(); var other=Guid.NewGuid();
        await db.ExecuteAsync("INSERT INTO project(id,organization_id) VALUES(@p,@company),(@other,UUID_TO_BIN(UUID())); INSERT INTO material_master(id,material_code,name) VALUES(@a,'A','气缸'),(@b,'B','阀')",new {p,company,other,a,b});
        const string insert = """
            INSERT INTO bom_item(id,project_id,drawing_number)
            WITH RECURSIVE n AS (SELECT 1 i UNION ALL SELECT i+1 FROM n WHERE i<600)
            SELECT UUID_TO_BIN(UUID()),@project,IF(MOD(i,2)=0,'A','B') FROM n
            """;
        var timer=Stopwatch.StartNew();
        await db.ExecuteAsync(insert,new {project=other});
        output.WriteLine($"基线 600 行批量写入 {timer.Elapsed.TotalMilliseconds:F1} ms");
        await Migrate("237_material_validation_links.sql");
        var store=new MySqlValidationPlanRepository(Options.Create(new PdmDatabaseOptions { ConnectionString=config.ConnectionString }));
        var ids=(await db.QueryAsync<Guid>("SELECT id FROM validation_check_item ORDER BY id LIMIT 4")).ToArray();
        await store.SetLinksAsync(company,a,[],[ids[0]],"qa",default);
        timer.Restart();
        await using (var tx=await db.BeginTransactionAsync())
        {
            await db.ExecuteAsync(insert,new {project=p},tx);
            await MySqlValidationPlanRepository.QueueProjectAsync(db,tx,p,default);
            await tx.CommitAsync();
        }
        output.WriteLine($"启用关联后 600 行批量写入 {timer.Elapsed.TotalMilliseconds:F1} ms");
        Assert.Contains(p,await store.ListPendingProjectsAsync(default));
        timer.Restart();
        var first=await store.SynchronizeAsync(p,default);
        output.WriteLine($"首次匹配建草稿 {timer.Elapsed.TotalMilliseconds:F1} ms");
        Assert.Single(first);
        await store.SetLinksAsync(company,b,[],[ids[0],ids[1]],"qa",default);
        await Assert.ThrowsAsync<PdmConflictException>(()=>store.SetLinksAsync(company,b,[],[],"qa",default));
        Assert.Contains(p,await store.ListPendingProjectsAsync(default));
        timer.Restart();
        var syncs=await Task.WhenAll(store.SynchronizeAsync(p,default),store.SynchronizeAsync(p,default));
        output.WriteLine($"并发两次补项 {timer.Elapsed.TotalMilliseconds:F1} ms");
        Assert.All(syncs,result => Assert.Equal(2,result.Single(r=>r.CatalogItemId==ids[0]).Materials.Count));
        Assert.Equal(2,await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM project_validation_plan_item"));
        Assert.Empty(await store.SynchronizeAsync(other,default));
        await db.ExecuteAsync("UPDATE project_validation_plan_item SET result='通过',validation_standard='原标准'");
        var initialPlan = (await store.FindPlanAsync(p, default))!;
        var referencedRow = initialPlan.Items[0].Id;
        await db.ExecuteAsync("""
            INSERT INTO validation_plan_attachment(id,plan_id,attachment_kind,original_file_name,file_version,storage_relative_path,file_length,sha256,uploaded_by,uploaded_at)
            VALUES(@attachment,@plan,'Evidence','记录.png',1,'qa/记录.png',1,REPEAT('a',64),'qa',UTC_TIMESTAMP(6));
            INSERT INTO validation_plan_execution_record(id,plan_id,source_attachment_id,source_file_name,ocr_text,confirmed_by,confirmed_at)
            VALUES(@record,@plan,@attachment,'记录.png','合格','qa',UTC_TIMESTAMP(6));
            INSERT INTO validation_plan_execution_item(id,execution_record_id,plan_item_id,match_confidence,source_text,result)
            VALUES(UUID_TO_BIN(UUID()),@record,@referencedRow,1,'合格','合格')
            """, new { attachment=Guid.NewGuid(), record=Guid.NewGuid(), plan=initialPlan.Id, referencedRow });
        var now = DateTimeOffset.UtcNow;
        var review = new ValidationPlanApprovalTask(Guid.NewGuid(), initialPlan.Id, 1, ApprovalStage.Approval,
            "审核", "reviewer", null, null, null, now, null);
        var submitted = await store.SubmitAsync(initialPlan.Id, initialPlan.RowVersion, "qa", 1, [review], "qa", now, default);
        var pendingSummary = Assert.Single(await store.ListPlanSummariesAsync([p, other], default));
        Assert.Equal(submitted.Id, pendingSummary.Id);
        Assert.Equal(2, pendingSummary.ItemCount);
        Assert.Equal(review.Id, Assert.Single(pendingSummary.ApprovalTasks).Id);
        Assert.Equal("记录.png", Assert.Single(pendingSummary.Attachments).OriginalFileName);
        var selected = new[] { ids[0] };
        async Task CheckAutoAppend(ProjectValidationPlan before, Guid required, int count)
        {
            var updated = selected.Append(required).ToArray();
            await store.SetLinksAsync(company, a, selected, updated, "qa", default);
            selected = updated;
            // Recreate a match already observed by the previous release, after its worker drained the queue.
            await db.ExecuteAsync("""
                DELETE FROM material_validation_changed;
                INSERT INTO material_validation_history(project_id,catalog_item_id) VALUES(@p,@required);
                """, new { p, required });
            await Migrate("238_validation_plan_auto_append.sql");
            Assert.Contains(p, await store.ListPendingProjectsAsync(default));
            timer.Restart();
            await store.SynchronizeAsync(p, default);
            output.WriteLine($"{before.State} 同步 {timer.Elapsed.TotalMilliseconds:F1} ms");
            await Task.WhenAll(store.SynchronizeAsync(p, default), store.SynchronizeAsync(p, default));
            var after = (await store.FindPlanAsync(p, default))!;
            Assert.Equal(before.Id, after.Id);
            Assert.Equal(before.State, after.State);
            Assert.Equal(before.RevisionNumber, after.RevisionNumber);
            Assert.Equal(before.RowVersion + 1, after.RowVersion);
            Assert.Equal(before.SubmittedAt, after.SubmittedAt);
            Assert.Equal(before.EffectiveAt, after.EffectiveAt);
            Assert.Equal(before.EffectiveBy, after.EffectiveBy);
            Assert.Equal(before.ApprovalTasks.Select(t => (t.Id,t.Assignee,t.Decision,t.DecidedAt)),
                after.ApprovalTasks.Select(t => (t.Id,t.Assignee,t.Decision,t.DecidedAt)));
            Assert.Equal(count, after.Items.Count);
            Assert.Null(Assert.Single(after.Items, i => i.CatalogItemId == required).Result);
            Assert.Equal(before.Items.ToArray(), after.Items.Take(before.Items.Count).ToArray());
            var custom = after.Items[0] with { Id = Guid.NewGuid(), CatalogCategoryId = null, CatalogItemId = null,
                CategoryName = "自定义", ValidationContent = "现场追加检查", SortOrder = 100 };
            var manual = await store.SavePlanAsync(after with { Items = [..after.Items, custom] }, after.RowVersion, default);
            Assert.Equal(before.State, manual.State);
            Assert.Equal(before.EffectiveAt, manual.EffectiveAt);
            var edited = await store.SavePlanAsync(manual with { Items = [..after.Items, custom with { Result = "已确认" }] }, manual.RowVersion, default);
            Assert.Equal("已确认", Assert.Single(edited.Items, i => i.Id == custom.Id).Result);
            await Assert.ThrowsAsync<PdmConflictException>(() => store.SavePlanAsync(edited with
                { Items = edited.Items.Where(i => i.Id != referencedRow).ToArray() }, edited.RowVersion, default));
            await Assert.ThrowsAsync<PdmConflictException>(() => store.SavePlanAsync(manual, manual.RowVersion, default));
            await store.SavePlanAsync(edited with { Items = after.Items }, edited.RowVersion, default);
            await Migrate("238_validation_plan_auto_append.sql");
            Assert.DoesNotContain(p, await store.ListPendingProjectsAsync(default));
        }
        await CheckAutoAppend(submitted, ids[2], 3);
        var effective = await store.DecideAsync(review.Id, "reviewer", ApprovalDecision.Approved, "同意", now, default);
        Assert.Equal(ProjectValidationPlanState.Effective, effective.State);
        var effectiveSummary = Assert.Single(await store.ListPlanSummariesAsync([p], default));
        Assert.Equal(ProjectValidationPlanState.Effective, effectiveSummary.State);
        Assert.Empty(effectiveSummary.ApprovalTasks);
        await CheckAutoAppend(effective, ids[3], 4);
        var confirmed = (await store.FindPlanAsync(p, default))!;
        var draft=await store.CreateRevisionAsync(confirmed with {Id=Guid.NewGuid(), RevisionNumber=2, State=ProjectValidationPlanState.Draft,
            Items=confirmed.Items.Where(i=>i.CatalogItemId!=ids[3]).Select(i=>i with {Id=Guid.NewGuid()}).ToArray()},default);
        await store.SynchronizeAsync(p,default);
        Assert.Equal(4,(await store.FindPlanByIdAsync(draft.Id,default))!.Items.Count);
        Assert.Equal(4,(await store.FindPlanByIdAsync(effective.Id,default))!.Items.Count);
        await store.SetLinksAsync(company,a,selected,[],"qa",default);
        await using(var tx=await db.BeginTransactionAsync())
        {
            await db.ExecuteAsync("UPDATE bom_item SET is_manually_excluded=1 WHERE project_id=@p",new{p},tx);
            await tx.RollbackAsync();
        }
        Assert.Single((await store.SynchronizeAsync(p,default)).Single(r=>r.CatalogItemId==ids[0]).Materials);
        await db.ExecuteAsync("DELETE FROM bom_item WHERE project_id=@p",new{p});
        Assert.All(await store.SynchronizeAsync(p,default),r=>Assert.Empty(r.Materials));
        Assert.Equal(4,await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM project_validation_plan_item WHERE result='通过' AND validation_standard='原标准'"));

        var duplicate = Guid.NewGuid();
        var authorization = BusinessTestRepository.CreateWithDeveloper(TimeProvider.System);
        var fallbackProject = Assert.Single(await authorization.ListProjectsAsync(default)).Id;
        await db.ExecuteAsync("""
            INSERT INTO project(id,organization_id) VALUES(@fallbackProject,@company);
            INSERT INTO bom_item(id,project_id,drawing_number) VALUES(UUID_TO_BIN(UUID()),@fallbackProject,'A');
            UPDATE material_master SET u9_item_code='A' WHERE id=@a;
            INSERT INTO material_master(id,material_code,u9_item_code,name) VALUES(@duplicate,'C','A','重码料品');
            """, new { fallbackProject, company, a, duplicate });
        await store.SetLinksAsync(company, a, [], [ids[0]], "qa", default);
        Assert.Empty(await store.SynchronizeAsync(fallbackProject, default));
        await db.ExecuteAsync("DELETE FROM material_master WHERE id=@duplicate", new { duplicate });
        Assert.Equal(a, Assert.Single(Assert.Single(await store.SynchronizeAsync(fallbackProject, default)).Materials).MaterialId);

        var planBeforeLock = (await store.FindPlanAsync(fallbackProject, default))!;
        var service = new ValidationPlanService(store, authorization, null!, null!, null!, TimeProvider.System);
        await using (var lockProject = await db.BeginTransactionAsync())
        {
            await db.ExecuteScalarAsync<Guid>("SELECT id FROM project WHERE id=@fallbackProject FOR UPDATE", new { fallbackProject }, lockProject);
            using var snapshotBudget = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            var snapshot = (await service.GetStoredPlanSnapshotAsync(fallbackProject, "developer", UserRole.Administrator, snapshotBudget.Token))!;
            Assert.Equal(planBeforeLock.RowVersion, snapshot.RowVersion);
            Assert.Equal(planBeforeLock.Items, snapshot.Items);
            Assert.False(snapshot.BomSyncPending);
            var warnings = new List<Exception>();
            var saved = (await service.GetPlanAsync(fallbackProject, "developer", UserRole.Administrator, default,
                TimeSpan.FromMilliseconds(250), warnings.Add))!;
            Assert.True(saved.BomSyncPending);
            Assert.Equal(planBeforeLock.RowVersion, saved.RowVersion);
            Assert.Equal(planBeforeLock.Items, saved.Items);
            Assert.Single(warnings);
            await lockProject.RollbackAsync();
        }
        Assert.False((await service.GetPlanAsync(fallbackProject, "developer", UserRole.Administrator, default))!.BomSyncPending);
    }
}

internal sealed class PrivateMaterialValidationFactAttribute : FactAttribute
{
    public PrivateMaterialValidationFactAttribute()
    {
        if (!System.Text.RegularExpressions.Regex.IsMatch(Environment.GetEnvironmentVariable("UPLM_MV_TEST_PIPE") ?? "", "^UPLM_MV_QA_[a-f0-9]{32}$"))
            Skip="需要独立 MySQL 测试实例。";
    }
}
