using Dapper;
using MySqlConnector;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Infrastructure;

public sealed partial class MySqlPdmRepository : IBomHeaderRemovalStore
{
    public async Task<string[]> CheckBomHeaderRemovalAsync(BomHeaderRemovalTarget target, IMaterialRepository materials,
        CancellationToken ct)
    {
        await using var db = await OpenAsync(ct);
        return await InspectHeaderAsync(db, null, target, ct);
    }

    public async Task RemoveBomHeaderAsync(BomHeaderRemovalTarget target, IMaterialRepository materials, AuditEntry audit,
        Func<CancellationToken, Task> ensureU9Absent, CancellationToken ct)
    {
        await using var db = await OpenAsync(ct);
        await using var tx = await db.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, ct);
        if (target.ExpectedConfiguration is { } expected)
        {
            // 两边使用相同的 DB → UTC 映射。料品删除不涉及计量单位转换字典。
            var current = await MySqlMaterialRepository.ReadIntegrationConfigurationAsync(db, tx, ct);
            if ((current with { UnitCodeMappings = null }) != (expected with { UnitCodeMappings = null }))
                throw new PdmConflictException("U9C 接口设置已变化，请重新核对后再操作。");
        }
        BomHeaderRemovalChecks.RequireClear(await InspectHeaderAsync(db, tx, target, ct));
        var args = RemovalParameters(target);

        // 本绑定的评估任务已随核查锁定。失败重试和待回查任务在核查时阻止删除。
        await db.ExecuteAsync(new CommandDefinition("""
            DELETE FROM u9_bom_automation_retry WHERE project_id=@ProjectId AND bom_kind=@Kind
            """, args, tx, cancellationToken: ct));

        // 先在未提交的事务中验证外键和版本。即使新增了外键，也不能先删 U9C 再发现 PLM 无法删除。
        if (await db.ExecuteAsync(new CommandDefinition("""
            DELETE FROM project_bom_header WHERE project_id=@ProjectId AND bom_kind=@Kind
              AND material_id=@MaterialId AND row_version=@BindingVersion
            """, args, tx, cancellationToken: ct)) != 1) BomHeaderRemovalChecks.Stale();
        if (!target.UnlinkOnly)
        {
            await db.ExecuteAsync(new CommandDefinition("""
                INSERT INTO audit_entry(id,occurred_at,actor,action_name,entity_type,entity_id,detail_json)
                SELECT UUID_TO_BIN(UUID()),@At,@Actor,'material-code.application.workflow.completed',
                  'MaterialCodeApplication',BIN_TO_UUID(id),JSON_OBJECT('detail',@Note)
                FROM material_code_application
                WHERE material_id=@MaterialId AND project_id=@ProjectId AND bom_header_kind=@Kind
                  AND bom_item_id IS NULL AND status='Approved'
                """, new { target.MaterialId, target.ProjectId, Kind = target.Kind.ToString(), At = audit.OccurredAt.UtcDateTime,
                    audit.Actor, Note = BomHeaderRemovalChecks.ClosedApplication }, tx, cancellationToken: ct));
            await db.ExecuteAsync(new CommandDefinition("""
                UPDATE material_code_application
                SET material_id=NULL,material_code=COALESCE(material_code,@MaterialCode),row_version=row_version+1
                WHERE material_id=@MaterialId AND project_id=@ProjectId AND bom_header_kind=@Kind
                  AND bom_item_id IS NULL AND status IN ('Approved','Rejected','Withdrawn');
                UPDATE u9_material_sync_task
                SET removed_material_id=@MaterialId,removed_material_code=@MaterialCode,material_id=NULL
                WHERE material_id=@MaterialId AND status IN ('Succeeded','Superseded');
                """, args, tx, cancellationToken: ct));
            if (await db.ExecuteAsync(new CommandDefinition("""
                DELETE FROM material_master WHERE id=@MaterialId AND row_version=@MaterialVersion
                  AND material_code=@MaterialCode AND source_system='Pdm' AND master_owner='Pdm'
                """, args, tx, cancellationToken: ct)) != 1) BomHeaderRemovalChecks.Stale();
        }
        await InsertAuditAsync(db, tx, AuditParameters(audit), ct);
        ct.ThrowIfCancellationRequested();
        if (!target.UnlinkOnly) await ensureU9Absent(ct);
        // 远端已确认删除后，不能因请求方关闭页面而主动回滚。
        await tx.CommitAsync(CancellationToken.None);
    }

    private static object RemovalParameters(BomHeaderRemovalTarget target) => new
    {
        target.CompanyId, target.ProjectId, Kind = target.Kind.ToString(), target.MaterialId, target.MaterialVersion,
        target.MaterialCode, target.BindingVersion, target.UnlinkOnly
    };

    private static async Task<string[]> InspectHeaderAsync(MySqlConnection db, MySqlTransaction? tx,
        BomHeaderRemovalTarget target, CancellationToken ct)
    {
        // 仅在执行阶段锁定本次绑定和外键父行。按项目主键防止并发新增发布、申请、版本和回执。
        var readLock = tx is null ? "" : " FOR UPDATE";
        var sql = $$"""
            SELECT p.id FROM project p
            JOIN project_bom_header h ON h.project_id=p.id AND h.bom_kind=@Kind
            JOIN material_master m ON m.id=h.material_id
            WHERE p.id=@ProjectId AND p.organization_id=@CompanyId AND p.is_active=1
              AND h.material_id=@MaterialId AND h.row_version=@BindingVersion
              AND m.row_version=@MaterialVersion AND m.material_code=@MaterialCode
              AND ((@UnlinkOnly=1 AND m.source_system='U9C')
                   OR (@UnlinkOnly=0 AND m.source_system='Pdm' AND m.master_owner='Pdm')){{readLock}};
            SELECT package_number,release_scope FROM release_package
            WHERE project_id=@ProjectId ORDER BY created_at DESC{{readLock}};
            SELECT status FROM u9_material_sync_task WHERE material_id=@MaterialId{{readLock}};
            SELECT status FROM material_code_application WHERE project_id=@ProjectId AND bom_header_kind=@Kind{{readLock}};
            SELECT message FROM u9_bom_automation_retry WHERE project_id=@ProjectId AND bom_kind=@Kind{{readLock}};
            SELECT
              EXISTS(SELECT 1 FROM project_bom_header WHERE material_id=@MaterialId
                     AND (project_id<>@ProjectId OR bom_kind<>@Kind)) OtherBinding,
              EXISTS(SELECT 1 FROM project_bom_header h JOIN project p ON p.id=@ProjectId
                     WHERE h.bom_kind='Master' AND h.project_id=IF(@Kind='Master',p.parent_project_id,p.id)) UpperLevel,
              EXISTS(SELECT 1 FROM bom_version WHERE mother_material_id=@MaterialId
                     OR (project_id=@ProjectId AND (@Kind='Master' OR bom_kind=@Kind) AND state<>'Draft')) BomVersion,
              EXISTS(SELECT 1 FROM material_code_application WHERE material_id=@MaterialId
                     AND (project_id<>@ProjectId OR bom_header_kind IS NULL OR bom_header_kind<>@Kind OR bom_item_id IS NOT NULL
                       OR @UnlinkOnly)) OtherApplication,
              EXISTS(SELECT 1 FROM u9_material_sync_task t JOIN u9_material_sync_batch_item b ON b.task_id=t.id
                     WHERE t.material_id=@MaterialId AND b.status IN ('Queued','Running')) SyncTask,
              EXISTS(SELECT 1 FROM u9_bom_verified_baseline WHERE (project_id=@ProjectId AND bom_kind=@Kind)
                     OR item_code=@MaterialCode OR JSON_SEARCH(ledger_json,'one',BIN_TO_UUID(@MaterialId)) IS NOT NULL
                     OR JSON_SEARCH(ledger_json,'one',@MaterialCode,NULL,'$.Rows[*].ItemCode','$.Pending.Changes.Components[*].ItemCode') IS NOT NULL) Ledger,
              (EXISTS(SELECT 1 FROM bom_material_link WHERE material_id=@MaterialId)
                OR EXISTS(SELECT 1 FROM material_master WHERE id=@MaterialId AND source_bom_item_id IS NOT NULL)
                OR EXISTS(SELECT 1 FROM bom_item WHERE drawing_number=@MaterialCode OR inventory_replacement_material_code=@MaterialCode
                    OR JSON_CONTAINS(inventory_replacement_original_material_codes,JSON_QUOTE(@MaterialCode)))) BomItem,
              EXISTS(SELECT 1 FROM material_attachment WHERE material_id=@MaterialId) Attachment,
              (EXISTS(SELECT 1 FROM standard_library_membership WHERE material_id=@MaterialId)
                OR EXISTS(SELECT 1 FROM standard_library_material_note WHERE material_id=@MaterialId)) Library,
              (EXISTS(SELECT 1 FROM material_relation_template WHERE main_material_id=@MaterialId)
                OR EXISTS(SELECT 1 FROM material_relation_revision_main WHERE material_id=@MaterialId)
                OR EXISTS(SELECT 1 FROM material_relation_option WHERE material_id=@MaterialId)
                OR EXISTS(SELECT 1 FROM engineering_kit_component WHERE material_id=@MaterialId)) Relation,
              EXISTS(SELECT 1 FROM material_validation_link WHERE material_id=@MaterialId) Validation,
              (EXISTS(SELECT 1 FROM material_stock_plan WHERE material_code=@MaterialCode AND is_effective=1 AND safety_stock_quantity>0)
                OR EXISTS(SELECT 1 FROM u9_inventory_snapshot WHERE material_code=@MaterialCode
                    AND (stock_quantity<>0 OR available_quantity<>0 OR reserved_quantity<>0 OR unavailable_quantity<>0))) Stock,
              (EXISTS(SELECT 1 FROM u9_procurement_snapshot WHERE material_code=@MaterialCode)
                OR EXISTS(SELECT 1 FROM spare_part_purchase WHERE material_code=@MaterialCode)) Procurement,
              EXISTS(SELECT 1 FROM material_master WHERE id<>@MaterialId AND u9_item_code=@MaterialCode) Duplicate;
            """;
        using var result = await db.QueryMultipleAsync(new CommandDefinition(sql, RemovalParameters(target), tx, cancellationToken: ct));
        if (await result.ReadSingleOrDefaultAsync<Guid?>() is null) BomHeaderRemovalChecks.Stale();
        var releases = await result.ReadAsync<(string Number, string Scope)>();
        var tasks = await result.ReadAsync<string>();
        var applications = await result.ReadAsync<string>();
        var retries = await result.ReadAsync<string>();
        var checks = await result.ReadSingleAsync<BomHeaderRemovalChecks>();
        checks.SyncTask |= tasks.Any(status => status is not ("Succeeded" or "Superseded"));
        checks.PendingApproval = applications.Contains("Pending");
        checks.BomTask = retries.Any(message => !BomU9AutomationRetry.EvaluationOnly(message));
        return checks.Reasons(target, releases.Where(r => !Enum.TryParse<ReleaseScope>(r.Scope, out var scope)
            || BomHeaderRemovalChecks.UsesHeader(scope, target.Kind)).Select(r => r.Number));
    }
}
