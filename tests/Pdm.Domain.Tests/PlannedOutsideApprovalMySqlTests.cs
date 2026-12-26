using System.Diagnostics;
using System.Text.Json;
using Dapper;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MySqlConnector;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;
using Upton.Pdm.Infrastructure;
using Xunit.Abstractions;

namespace Upton.Pdm.Domain.Tests;

public sealed class PlannedOutsideApprovalMySqlTests(ITestOutputHelper output)
{
    private static MySqlConnectionStringBuilder PrivatePipe() => new()
    {
        Server = ".", ConnectionProtocol = MySqlConnectionProtocol.NamedPipe,
        PipeName = Environment.GetEnvironmentVariable("UPLM_MV_TEST_PIPE"), UserID = "root",
        AllowUserVariables = true, GuidFormat = MySqlGuidFormat.Binary16, SslMode = MySqlSslMode.Disabled, Pooling = false
    };

    [PrivateBomMySqlFact]
    public async Task OutsidePurchaseDraftSubmitWithdrawAndResubmitPreserveFrozenOriginsAndReplaceTasks()
    {
        var connectionString = PrivatePipe();
        await using var server = new MySqlConnection(connectionString.ConnectionString);
        await server.OpenAsync();
        Assert.Equal(1, await server.QuerySingleAsync<int>("SELECT @@skip_networking"));
        var existing = Environment.GetEnvironmentVariable("UPLM_MV_OUTSIDE_QA_REOPEN");
        var schema = existing ?? $"outside_approval_qa_{Guid.NewGuid():N}";
        Assert.Matches("^outside_approval_qa_[a-f0-9]{32}$", schema);
        if (existing is null) await server.ExecuteAsync($"CREATE DATABASE `{schema}`");
        connectionString.Database = schema;
        var options = Options.Create(new PdmDatabaseOptions { Provider = "MySql", ConnectionString = connectionString.ConnectionString });
        await new MySqlMigrationRunner(options, NullLogger<MySqlMigrationRunner>.Instance, TimeProvider.System).RunAsync(default);
        await using var db = new MySqlConnection(connectionString.ConnectionString);
        await db.OpenAsync();
        var repository = new MySqlPdmRepository(options, TimeProvider.System);
        var flows = (await repository.GetSystemSettingsAsync(default)).ApprovalWorkflows;
        if (existing is not null)
        {
            Assert.Equal(10, flows.Standard!.Version);
            Assert.Equal("新标准件审核", flows.Standard.Steps[1].Name);
            Assert.Equal(2, flows.ForPlannedOutsidePurchase().Version);
            Assert.Equal("独立计划外审核", flows.ForPlannedOutsidePurchase().Steps[1].Name);
            var access = await repository.GetAuthorizationSettingsAsync(default);
            Assert.True(access.BomPurchaseReleaseDefaultsApplied);
            Assert.DoesNotContain(access.Templates.SelectMany(t => t.Grants), g => g.Permission is "release.outside.create" or "release.finalize");
            output.WriteLine($"Reopened {schema} after MySQL restart. Independent flows V10/V2 and revocations verified.");
        }
        var projectId = Guid.NewGuid();
        await db.ExecuteAsync("""
            INSERT INTO project(id,code,name,owner,vault_location,release_location,is_active,row_version,created_at,updated_at)
            VALUES(@projectId,@code,'计划外购买验收','qa','vault','release',1,1,UTC_TIMESTAMP(6),UTC_TIMESTAMP(6))
            """, new { projectId, code = $"PW-{projectId:N}"[..14] });
        const string actor = "qa";
        BomItem Item(int index, BomKind kind, OutsidePurchaseOrigin origin) =>
            new(Guid.NewGuid(), projectId, kind, index, $"MAT-{index}", $"物料{index}", index, "件", "", "型号", "V1", true)
            { Brand = "品牌", Source = "PlannedOutsidePurchase", OutsidePurchaseOrigin = origin };
        var header = new OutsidePurchaseOrigin(null, Guid.NewGuid(), "customer", "客户备件", "客服", actor);
        var standard = Item(1, BomKind.Standard, header);
        var special = Item(2, BomKind.NonStandard, header with
        {
            BomItemId = Guid.NewGuid(), MaterialId = null, DrawingPackageId = Guid.NewGuid(), DrawingVersionId = Guid.NewGuid()
        });
        var electrical = Item(3, BomKind.Electrical, header with { MaterialId = Guid.NewGuid() });
        var packageId = Guid.NewGuid();
        var draft = new ReleasePackage(packageId, projectId, $"PW-{packageId:N}", ReleasePackageState.Draft,
            null, "", "", [], DateTimeOffset.UtcNow, null, null)
        {
            Scope = ReleaseScope.PlannedOutsidePurchase, CreatesManufacturingBaseline = false, LocksDocuments = false,
            ChangeReason = "计划外购买 · 客户备件", StandardBomSnapshot = [standard], SelectedBomItemIds = [standard.Id]
        };
        var timer = Stopwatch.StartNew();
        await repository.CreateReleasePackageAsync(draft, default);
        var saved = (await repository.FindReleasePackageAsync(packageId, default))!;
        Assert.Equal(header, Assert.Single(saved.StandardBomSnapshot).OutsidePurchaseOrigin);
        Assert.Equal(actor, saved.PlannedOutsidePurchase!.CreatedBy);
        output.WriteLine($"Create and read={timer.ElapsedMilliseconds}ms");
        timer.Restart();
        var edited = await repository.UpdateDraftReleasePackageAsync(saved with
        {
            StandardBomSnapshot = [standard with { Quantity = 8 }], NonStandardBomSnapshot = [special], ElectricalBomSnapshot = [electrical],
            SelectedBomItemIds = [standard.Id, special.Id, electrical.Id]
        }, default);
        Assert.True(edited.RowVersion > saved.RowVersion);
        await Assert.ThrowsAsync<PdmConflictException>(() => repository.UpdateDraftReleasePackageAsync(saved, default));
        output.WriteLine($"Edit, read and stale edit rejected={timer.ElapsedMilliseconds}ms");
        ApprovalTask[] Tasks(string assignee) => [
            new(Guid.NewGuid(), packageId, ApprovalStage.MechanicalEngineer, actor, null, null, null, null) { StepOrder = 1, StepName = "申请人自检" },
            new(Guid.NewGuid(), packageId, ApprovalStage.MainDesigner, assignee, null, null, null, null) { StepOrder = 2, StepName = "购买复核" }
        ];
        async Task<ReleasePackage> Submit(ReleasePackage package, string assignee)
        {
            var tasks = Tasks(assignee);
            await repository.SubmitReleasePackageAsync(packageId, actor, default, expectedPackage: package with
            {
                ApprovalTasks = tasks, WorkflowCode = flows.ForPlannedOutsidePurchase().Code, WorkflowVersion = 1
            });
            var submitted = (await repository.FindReleasePackageAsync(packageId, default))!;
            Assert.Equal(ReleasePackageState.Approval, submitted.State);
            Assert.Equal("planned-outside-purchase", submitted.WorkflowCode);
            Assert.Equal(1, submitted.WorkflowVersion);
            Assert.False(submitted.LocksDocuments);
            Assert.False(submitted.CreatesManufacturingBaseline);
            Assert.Equal(tasks.Select(t => t.Id), submitted.ApprovalTasks.Select(t => t.Id));
            Assert.Equal(ApprovalDecision.Approved, submitted.ApprovalTasks[0].Decision);
            Assert.Equal(actor, submitted.ApprovalTasks[0].DecisionBy);
            Assert.Null(submitted.ApprovalTasks[1].Decision);
            Assert.Equal(assignee, submitted.ApprovalTasks[1].Assignee);
            Assert.Equal("购买复核", submitted.ApprovalTasks[1].StepName);
            Assert.Equal(3, submitted.PlannedOutsidePurchase!.Items.Count);
            Assert.Equal(8m, submitted.PlannedOutsidePurchase.Items[0].Quantity);
            Assert.Equal(header, Assert.Single(submitted.StandardBomSnapshot).OutsidePurchaseOrigin);
            Assert.Equal(special.OutsidePurchaseOrigin, Assert.Single(submitted.NonStandardBomSnapshot).OutsidePurchaseOrigin);
            Assert.Equal(electrical.OutsidePurchaseOrigin, Assert.Single(submitted.ElectricalBomSnapshot).OutsidePurchaseOrigin);
            return submitted;
        }
        timer.Restart();
        var first = await Submit(edited, "approver1");
        output.WriteLine($"Submit and read={timer.ElapsedMilliseconds}ms");
        timer.Restart();
        var withdrawn = await repository.WithdrawReleasePackageAsync(packageId, actor, default);
        Assert.Equal(ReleasePackageState.Draft, withdrawn.State);
        Assert.All(withdrawn.ApprovalTasks, task => Assert.Null(task.Decision));
        await Assert.ThrowsAsync<PdmConflictException>(() => repository.SubmitReleasePackageAsync(packageId, actor, default, expectedPackage: first));
        output.WriteLine($"Withdraw and stale submit rejected={timer.ElapsedMilliseconds}ms");
        timer.Restart();
        var second = await Submit(withdrawn, "approver2");
        Assert.Empty(first.ApprovalTasks.Select(t => t.Id).Intersect(second.ApprovalTasks.Select(t => t.Id)));
        Assert.Equal(2, await db.QuerySingleAsync<int>("SELECT COUNT(*) FROM approval_task WHERE release_package_id=@packageId", new { packageId }));
        output.WriteLine($"Resubmit including task count={timer.ElapsedMilliseconds}ms");

        timer.Restart();
        Task<ReleasePackage> Decide(ApprovalTask task, string user, ApprovalDecision decision, string note) =>
            repository.DecideApprovalAsync(task.Id, user, decision, note, false, null, default);
        Task<int> CountEvents() => db.QuerySingleAsync<int>(
            "SELECT COUNT(*) FROM integration_outbox WHERE aggregate_id=@id AND event_type='ReleasePackageApproved'",
            new { id = packageId.ToString() });
        await Assert.ThrowsAsync<PdmRuleException>(() => Decide(second.ApprovalTasks[1], "approver1", ApprovalDecision.Rejected, "旧审批人"));
        Assert.Null((await repository.FindReleasePackageAsync(packageId, default))!.ApprovalTasks[1].Decision);
        var rejected = await Decide(second.ApprovalTasks[1], "approver2", ApprovalDecision.Rejected, "请核对备件数量");
        Assert.Equal(ReleasePackageState.Rejected, rejected.State);
        Assert.Equal(ApprovalDecision.Rejected, rejected.ApprovalTasks[1].Decision);
        Assert.Equal("请核对备件数量", rejected.ApprovalTasks[1].Comment);
        Assert.Equal("approver2", rejected.ApprovalTasks[1].DecisionBy);
        Assert.NotNull(rejected.ApprovalTasks[1].DecidedAt);
        Assert.Equal(0, await CountEvents());
        await Assert.ThrowsAsync<PdmConflictException>(() => repository.UpdateDraftReleasePackageAsync(rejected, default));
        await Assert.ThrowsAsync<PdmConflictException>(() => Decide(second.ApprovalTasks[1], "approver2", ApprovalDecision.Approved, "重复审批"));
        output.WriteLine($"Wrong reviewer, rejection and duplicate decision checks={timer.ElapsedMilliseconds}ms");

        // 同一包按实际提交人跳过本人复核，途中由他人签批后再跳过本人审核，最后仍须本人手动终审。
        var route = new[] { ApprovalStage.MechanicalEngineer, ApprovalStage.MainDesigner,
            ApprovalStage.MechanicalSupervisor, ApprovalStage.HardwareEngineer, ApprovalStage.HardwareSupervisor };
        var assigned = route.Select((stage, i) => new ApprovalTask(Guid.NewGuid(), packageId, stage,
            i == 2 ? "approver2" : actor, null, null, null, null) { StepOrder = i + 1, StepName = $"审核{i+1}" }).ToArray();
        timer.Restart();
        var same = await repository.SubmitReleasePackageAsync(packageId, actor, default,
            expectedPackage: rejected with { ApprovalTasks = assigned });
        output.WriteLine($"同人送审（5 节点，3 行）={timer.Elapsed.TotalMilliseconds:F2}ms");
        Assert.True(same.ApprovalTasks[1].IsSubmitterSkipped);
        Assert.Null(same.ApprovalTasks[1].DecisionBy);
        Assert.Null(same.ApprovalTasks[3].Decision);
        Assert.Equal(assigned[2].Id, Assert.Single(await repository.ListPendingApprovalTasksAsync(projectId, default)).Id);
        await Assert.ThrowsAsync<PdmConflictException>(() => Decide(assigned[1], actor, ApprovalDecision.Approved, "重复"));
        timer.Restart();
        var finalPending = await Decide(assigned[2], "approver2", ApprovalDecision.Approved, "已核对");
        output.WriteLine($"人工审核并跳过下一步={timer.Elapsed.TotalMilliseconds:F2}ms");
        Assert.True(finalPending.ApprovalTasks[3].IsSubmitterSkipped);
        Assert.Null(finalPending.ApprovalTasks[4].Decision);
        Assert.Equal(ReleasePackageState.Approval, finalPending.State);
        Assert.Equal(assigned[4].Id, Assert.Single(await repository.ListPendingApprovalTasksAsync(projectId, default)).Id);
        Assert.Equal(0, await CountEvents());
        var reset = await repository.WithdrawReleasePackageAsync(packageId, actor, default);
        Assert.All(reset.ApprovalTasks, task => Assert.False(task.IsSubmitterSkipped));
        var forRejection = await Submit(reset, "approver2");
        rejected = await Decide(forRejection.ApprovalTasks[1], "approver2", ApprovalDecision.Rejected, "核对后重提");

        // 退回后按新流程送审。审批中再改设置，已冻结的两个审批节点、版本与代批配置必须不变。
        timer.Restart();
        var before = await repository.GetSystemSettingsAsync(default);
        var changedFlow = before.ApprovalWorkflows.ForPlannedOutsidePurchase() with
        {
            Version = before.ApprovalWorkflows.ForPlannedOutsidePurchase().Version + 1, Layout = null, EmergencyRoleCodes = ["Approver"],
            Steps = [
                new(ApprovalStage.MechanicalEngineer, "申请人自检", ApprovalAssigneeSource.Submitter),
                new(ApprovalStage.MainDesigner, "采购复核", ApprovalAssigneeSource.FixedUser, "approver3"),
                new(ApprovalStage.MechanicalSupervisor, "主管批准", ApprovalAssigneeSource.FixedUser, "approver4")]
        };
        await repository.UpdateSystemSettingsAsync(before with
        {
            ApprovalWorkflows = before.ApprovalWorkflows with { PlannedOutsidePurchase = changedFlow }
        }, default);
        var template = (await repository.GetSystemSettingsAsync(default)).ApprovalWorkflows.ForPlannedOutsidePurchase();
        var thirdTasks = template.Steps.Select((step, i) =>
            new ApprovalTask(Guid.NewGuid(), packageId, step.Stage, step.FixedAssignee ?? actor, null, null, null, null)
            { StepOrder = i + 1, StepName = step.Name }).ToArray();
        var candidate = rejected with
        {
            ApprovalTasks = thirdTasks, WorkflowCode = template.Code, WorkflowVersion = template.Version,
            EmergencyRoleCodes = template.EmergencyRoleCodes
        };
        await Assert.ThrowsAsync<PdmConflictException>(() => repository.SubmitReleasePackageAsync(packageId, actor, default,
            expectedPackage: candidate with { ApprovalTasks = [thirdTasks[0]] }));
        var afterInvalid = (await repository.FindReleasePackageAsync(packageId, default))!;
        Assert.Equal(ReleasePackageState.Rejected, afterInvalid.State);
        Assert.Equal(rejected.RowVersion, afterInvalid.RowVersion);
        Assert.Equal(ApprovalDecision.Rejected, afterInvalid.ApprovalTasks[1].Decision);

        async Task<bool> Send()
        {
            try
            {
                await repository.SubmitReleasePackageAsync(packageId, actor, default, expectedPackage: candidate);
                return true;
            }
            catch (PdmConflictException) { return false; }
        }
        Assert.Single(await Task.WhenAll(Send(), Send()), succeeded => succeeded);
        var third = (await repository.FindReleasePackageAsync(packageId, default))!;
        Assert.Equal(ReleasePackageState.ProcessReview, third.State);
        Assert.Equal(3, third.ApprovalTasks.Count);
        Assert.Empty(second.ApprovalTasks.Select(t => t.Id).Intersect(third.ApprovalTasks.Select(t => t.Id)));
        Assert.Equal(template.Version, third.WorkflowVersion);
        Assert.Equal("approver3", third.ApprovalTasks[1].Assignee);
        Assert.Equal("approver4", third.ApprovalTasks[2].Assignee);
        Assert.Equal(8m, third.PlannedOutsidePurchase!.Items[0].Quantity);
        Assert.Equal(special.OutsidePurchaseOrigin, Assert.Single(third.NonStandardBomSnapshot).OutsidePurchaseOrigin);
        Assert.Equal(0, await CountEvents());
        await repository.UpdateSystemSettingsAsync(before, default);
        var frozen = (await new MySqlPdmRepository(options, TimeProvider.System).FindReleasePackageAsync(packageId, default))!;
        Assert.Equal(template.Version, frozen.WorkflowVersion);
        Assert.Equal(template.EmergencyRoleCodes, frozen.EmergencyRoleCodes);
        Assert.Equal(thirdTasks.Select(task => task.Id), frozen.ApprovalTasks.Select(task => task.Id));
        Assert.Equal(thirdTasks.Select(task => task.StepName), frozen.ApprovalTasks.Select(task => task.StepName));
        Assert.Equal(thirdTasks.Select(task => task.Assignee), frozen.ApprovalTasks.Select(task => task.Assignee));
        Assert.Equal(before.ApprovalWorkflows.ForPlannedOutsidePurchase().Version,
            (await repository.GetSystemSettingsAsync(default)).ApprovalWorkflows.ForPlannedOutsidePurchase().Version);
        output.WriteLine($"Changed workflow, invalid route rollback, concurrent resubmit, restore and reread={timer.ElapsedMilliseconds}ms");

        timer.Restart();
        await Assert.ThrowsAsync<PdmConflictException>(() => Decide(frozen.ApprovalTasks[2], "approver4", ApprovalDecision.Approved, "跳过复核"));
        var reviewed = await Decide(frozen.ApprovalTasks[1], "approver3", ApprovalDecision.Approved, "复核通过");
        Assert.Equal(ReleasePackageState.Approval, reviewed.State);
        Assert.Null(reviewed.ApprovalTasks[2].Decision);
        Assert.Equal(0, await CountEvents());
        var approved = await Decide(frozen.ApprovalTasks[2], "approver4", ApprovalDecision.Approved, "终审通过");
        Assert.Equal(ReleasePackageState.Publishing, approved.State);
        Assert.All(approved.ApprovalTasks, task => Assert.Equal(ApprovalDecision.Approved, task.Decision));
        await Assert.ThrowsAsync<PdmConflictException>(() => Decide(frozen.ApprovalTasks[2], "approver4", ApprovalDecision.Approved, "重复提交"));
        Assert.Equal(1, await CountEvents());
        Assert.Equal(3, await db.QuerySingleAsync<int>("SELECT COUNT(*) FROM approval_task WHERE release_package_id=@packageId", new { packageId }));
        output.WriteLine($"Ordered approval, skipped step denied, idempotency and outbox checks={timer.ElapsedMilliseconds}ms");
        output.WriteLine($"package={packageId} state={approved.State} workflow={approved.WorkflowCode} version={approved.WorkflowVersion} tasks={approved.ApprovalTasks.Count} rows={approved.PlannedOutsidePurchase!.Items.Count}");
    }

    [PrivateBomMySqlFact]
    public async Task FirstUpgradeKeepsCustomStandardAndLaterSavesAndRevocationsSurviveRestart()
    {
        var connectionString = PrivatePipe();
        await using var server = new MySqlConnection(connectionString.ConnectionString);
        await server.OpenAsync();
        Assert.Equal(1, await server.QuerySingleAsync<int>("SELECT @@skip_networking"));
        var schema = $"outside_approval_qa_{Guid.NewGuid():N}";
        await server.ExecuteAsync($"CREATE DATABASE `{schema}`");
        connectionString.Database = schema;
        var options = Options.Create(new PdmDatabaseOptions { Provider = "MySql", ConnectionString = connectionString.ConnectionString });
        MySqlMigrationRunner NewRunner() => new(options, NullLogger<MySqlMigrationRunner>.Instance, TimeProvider.System);
        MySqlPdmRepository NewRepository() => new(options, TimeProvider.System);
        var timer = Stopwatch.StartNew();
        await NewRunner().RunAsync(default);
        output.WriteLine($"schema={schema} fresh migrations={timer.ElapsedMilliseconds}ms");
        await using var db = new MySqlConnection(connectionString.ConnectionString);
        await db.OpenAsync();
        var repository = NewRepository();
        var settings = await repository.GetSystemSettingsAsync(default);
        var standard = settings.ApprovalWorkflows.Standard!;
        var initial = settings.ApprovalWorkflows.ForPlannedOutsidePurchase();
        Assert.Equal(standard.Steps, initial.Steps);
        Assert.Equal("planned-outside-purchase", initial.Code);
        var fresh = await repository.GetAuthorizationSettingsAsync(default);
        Assert.True(fresh.BomPurchaseReleaseDefaultsApplied);
        string[] permissions = ["release.outside.create", "release.finalize"];
        AssertDefaultGrants(fresh);

        var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var old = settings.ApprovalWorkflows with
        {
            Standard = standard with
            {
                Version = 9,
                EmergencyRoleCodes = ["Approver"],
                Steps = [standard.Steps[0], standard.Steps[1] with { Name = "已有定制审核" }],
                Layout = [
                    new("self", "Approval", "自检", standard.Steps[0].Stage),
                    new("condition", "Condition", "数量判断", Branches: [
                        new("large", "多行", new("All", [new("ItemCount", "Gt", "1")]),
                            [new("approve", "Approval", "已有定制审核", standard.Steps[1].Stage)]),
                        new("other", "其他", null, [])])]
            },
            PlannedOutsidePurchase = null
        };
        var prior = fresh with { BomPurchaseReleaseDefaultsApplied = false, Templates = WithoutNewGrants(fresh) };
        const string migration = "269_planned_outside_workflow";
        var history = await MySqlMigrationRunner.FindHistoryTableAsync(db);
        Assert.Equal("plm_schema_migration", history);
        Assert.Equal(1, await db.ExecuteAsync("DELETE FROM plm_schema_migration WHERE version=@migration", new { migration }));
        await db.ExecuteAsync("""
            INSERT INTO pdm_system_setting(setting_key,setting_value,updated_at) VALUES
            ('release_approval_workflows',JSON_REMOVE(@workflows,'$.plannedOutsidePurchase'),UTC_TIMESTAMP(6))
            ON DUPLICATE KEY UPDATE setting_value=JSON_REMOVE(@workflows,'$.plannedOutsidePurchase');
            UPDATE pdm_system_setting SET setting_value=JSON_REMOVE(@access,'$.bomPurchaseReleaseDefaultsApplied') WHERE setting_key='authorization_center_v1';
            """, new { workflows = JsonSerializer.Serialize(old, json), access = JsonSerializer.Serialize(prior, json) });
        timer.Restart();
        await Task.WhenAll(NewRunner().RunAsync(default), NewRunner().RunAsync(default));
        output.WriteLine($"Concurrent upgrades={timer.ElapsedMilliseconds}ms");
        var migrated = await NewRepository().GetSystemSettingsAsync(default);
        var copied = migrated.ApprovalWorkflows.ForPlannedOutsidePurchase();
        Assert.Equal("计划外购买审批", copied.Name);
        Assert.Equal(1, copied.Version);
        Assert.Equal(JsonSerializer.Serialize(old.Standard), JsonSerializer.Serialize(migrated.ApprovalWorkflows.Standard));
        Assert.Equal(JsonSerializer.Serialize(old.Standard with { Code = copied.Code, Name = copied.Name, Version = 1 }),
            JsonSerializer.Serialize(copied));
        Assert.Equal("planned-outside-purchase", await db.QuerySingleAsync<string>(
            "SELECT setting_value->>'$.plannedOutsidePurchase.code' FROM pdm_system_setting WHERE setting_key='release_approval_workflows'"));
        var upgraded = await Task.WhenAll(NewRepository().GetAuthorizationSettingsAsync(default), NewRepository().GetAuthorizationSettingsAsync(default));
        foreach (var authorization in upgraded)
        {
            AssertDefaultGrants(authorization);
            Assert.Equal(prior.Revision + 1, authorization.Revision);
            Assert.Equal(JsonSerializer.Serialize(prior.Templates), JsonSerializer.Serialize(WithoutNewGrants(authorization)));
        }
        var customized = migrated.ApprovalWorkflows with
        {
            Standard = old.Standard with { Version = 10, Steps = [standard.Steps[0], standard.Steps[1] with { Name = "新标准件审核" }], Layout = null },
            PlannedOutsidePurchase = copied with { Version = 2, Steps = [copied.Steps[0], copied.Steps[1] with { Name = "独立计划外审核" }], Layout = null }
        };
        await repository.UpdateSystemSettingsAsync(migrated with { ApprovalWorkflows = customized }, default);
        var revoked = await repository.SaveAuthorizationSettingsAsync(upgraded[0] with { Templates = WithoutNewGrants(upgraded[0]) }, upgraded[0].Revision, default);
        // 重启并模拟迁移记录丢失后重试，已保存的审批与撤销的权限均应保留。
        Assert.Equal(1, await db.ExecuteAsync("DELETE FROM plm_schema_migration WHERE version=@migration", new { migration }));
        timer.Restart();
        await NewRunner().RunAsync(default);
        var restarted = NewRepository();
        var afterRestart = (await restarted.GetSystemSettingsAsync(default)).ApprovalWorkflows;
        Assert.Equal(JsonSerializer.Serialize(customized.Standard), JsonSerializer.Serialize(afterRestart.Standard));
        Assert.Equal(JsonSerializer.Serialize(customized.PlannedOutsidePurchase), JsonSerializer.Serialize(afterRestart.PlannedOutsidePurchase));
        var actualGrants = await restarted.GetAuthorizationSettingsAsync(default);
        Assert.Equal(revoked.Revision, actualGrants.Revision);
        Assert.Equal(JsonSerializer.Serialize(revoked.Templates), JsonSerializer.Serialize(actualGrants.Templates));
        output.WriteLine($"Restart and settings reads={timer.ElapsedMilliseconds}ms, roles={actualGrants.Templates.Count}, settings bytes={JsonSerializer.SerializeToUtf8Bytes(afterRestart,json).Length}");

        AuthorizationTemplate[] WithoutNewGrants(AuthorizationSettings auth) => auth.Templates
            .Select(role => role with { Grants = role.Grants.Where(grant => !permissions.Contains(grant.Permission)).ToArray() }).ToArray();
        void AssertDefaultGrants(AuthorizationSettings auth)
        {
            Assert.True(auth.BomPurchaseReleaseDefaultsApplied);
            foreach (var permission in permissions)
            {
                var role = Assert.Single(auth.Templates, role => role.Grants.Any(grant => grant.Permission == permission));
                Assert.Equal(nameof(UserRole.Administrator), role.RoleCode);
                Assert.Single(role.Grants, grant => grant.Permission == permission);
            }
        }
    }
}
