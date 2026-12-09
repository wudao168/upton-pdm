using System.Data;
using Dapper;
using MySqlConnector;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Infrastructure;

public sealed partial class MySqlPdmRepository
{
    public async Task<OrganizationUnitDeletionReadiness> GetOrganizationUnitDeletionReadinessAsync(Guid unitId,
        Guid? companyId, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct);
        var unit = await RequireOrganizationUnitForDeletionAsync(connection, null, unitId, companyId, ct);
        return await ReadOrganizationUnitDeletionReferencesAsync(connection, null, unit, ct);
    }

    public async Task DeleteOrganizationUnitAsync(Guid unitId, Guid? companyId, string actor, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct);
        // As in user-account deletion, serialize the final check with concurrent
        // changes to soft references and lock the actual foreign-key target.
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        try
        {
            var authorization = await ReadAuthorizationSettingsAsync(connection, ct, transaction);
            var unit = await RequireOrganizationUnitForDeletionAsync(connection, transaction, unitId, companyId, ct);
            var readiness = await ReadOrganizationUnitDeletionReferencesAsync(connection, transaction, unit, ct, authorization);
            OrganizationUnitDeletion.RequireUnreferenced(readiness);
            await connection.ExecuteAsync(new CommandDefinition(
                "DELETE FROM organization_unit WHERE id=@Id", new { unit.Id }, transaction, cancellationToken: ct));
            await InsertAuditAsync(connection, transaction, AuditParameters(OrganizationUnitDeletion.Audit(unit, actor, timeProvider.GetUtcNow())), ct);
            await transaction.CommitAsync(ct);
        }
        catch (MySqlException error) when (error.Number is 1451 or 1205 or 1213)
        {
            throw new PdmConflictException("组织关系或业务记录刚刚发生变化，请刷新后重新核对。");
        }
    }

    private static async Task<OrganizationUnit> RequireOrganizationUnitForDeletionAsync(MySqlConnection connection,
        MySqlTransaction? transaction, Guid unitId, Guid? companyId, CancellationToken ct)
    {
        var row = await connection.QuerySingleOrDefaultAsync<OrganizationUnitRow>(new CommandDefinition(
            """
            SELECT id,organization_id,parent_unit_id,code,name,kind,is_active,sort_order,
                   can_manufacture CanManufacture,can_archive_standard_library CanArchiveStandardLibrary
            FROM organization_unit WHERE id=@UnitId
            """ + (transaction is null ? "" : " FOR UPDATE"), new { UnitId = unitId }, transaction, cancellationToken: ct))
            ?? throw new PdmNotFoundException("组织单元不存在，请刷新组织关系。");
        var unit = MapOrganizationUnit(row);
        OrganizationUnitDeletion.RequireCompany(unit, companyId);
        return unit;
    }

    internal static async Task LockOrganizationReferencesAsync(MySqlConnection connection, MySqlTransaction transaction,
        IEnumerable<Guid> references, CancellationToken ct)
    {
        var ids = references.Where(id => id != Guid.Empty).Distinct().ToArray();
        if (ids.Length == 0) return;
        try
        {
            var existing = (await connection.QueryAsync<Guid>(new CommandDefinition(
                "SELECT id FROM organization_unit WHERE id IN @Ids ORDER BY id FOR SHARE",
                new { Ids = ids }, transaction, cancellationToken: ct))).ToHashSet();
            var missing = ids.Where(id => !existing.Contains(id)).Select(id => id.ToString()).ToArray();
            // Workflows and financial records can contain old unmatched IDs. Preserve
            // those records, but prevent a stale form from recreating a deleted reference.
            if (missing.Length > 0 && await connection.QueryFirstOrDefaultAsync<int>(new CommandDefinition(
                    """
                    SELECT 1 FROM audit_entry
                    WHERE action_name='organization-unit.delete' AND entity_type='OrganizationUnit' AND entity_id IN @Ids
                    LIMIT 1 FOR SHARE
                    """, new { Ids = missing }, transaction, cancellationToken: ct)) == 1)
                throw new PdmConflictException("所选组织已经删除，请重新选择有效组织。");
        }
        catch (MySqlException error) when (error.Number is 1205 or 1213)
        {
            throw new PdmConflictException("所选组织正在变更，请刷新后重新提交。");
        }
    }

    private async Task<OrganizationUnitDeletionReadiness> ReadOrganizationUnitDeletionReferencesAsync(MySqlConnection connection,
        MySqlTransaction? transaction, OrganizationUnit unit, CancellationToken ct, AuthorizationSettings? authorization = null)
    {
        authorization ??= await ReadAuthorizationSettingsAsync(connection, ct, transaction);
        var configuredWorkflows = await connection.QuerySingleOrDefaultAsync<string>(new CommandDefinition(
            "SELECT setting_value FROM pdm_system_setting WHERE setting_key='release_approval_workflows'", transaction: transaction, cancellationToken: ct));
        var workflows = ReadApprovalWorkflows(configuredWorkflows is null
            ? new Dictionary<string, string>()
            : new Dictionary<string, string> { ["release_approval_workflows"] = configuredWorkflows });
        var counts = await connection.QuerySingleAsync<OrganizationReferenceCounts>(new CommandDefinition(
            OrganizationUnitReferenceSql, new { UnitId = unit.Id, UnitKey = unit.Id.ToString(), CompanyId = unit.OrganizationId },
            transaction, cancellationToken: ct));
        return OrganizationUnitDeletion.Readiness(unit, counts.Children, counts.Members, counts.Managers, counts.Projects,
            OrganizationUnitDeletion.AuthorizationUnits(authorization).Count(id => id == unit.Id),
            OrganizationUnitDeletion.Workflows(workflows).Count(workflow => OrganizationUnitDeletion.WorkflowUnits(workflow).Contains(unit.Id)),
            counts.Notifications, counts.WorkHours, counts.Budgets, counts.Expenses, counts.Bonus, counts.ReleaseDeliveries, counts.ApprovalTasks);
    }

    // Only authoritative configuration and business-record fields are inspected.
    // Historical copies are counted once per business record, regardless of revisions.
    internal const string OrganizationUnitReferenceSql = """
        SELECT
          (SELECT COUNT(*) FROM organization_unit WHERE parent_unit_id=@UnitId) Children,
          (SELECT COUNT(*) FROM organization_membership WHERE unit_id=@UnitId) Members,
          (SELECT COUNT(*) FROM organization_unit_manager WHERE unit_id=@UnitId) Managers,
          (SELECT COUNT(*) FROM project WHERE execution_unit_id=@UnitId) Projects,
          (SELECT COUNT(*) FROM workflow_notification_catalog WHERE company_id=@CompanyId
             AND JSON_SEARCH(payload_json,'one',@UnitKey,NULL,'$.assignments[*].departmentId','$.flows[*].recipients[*].departmentId') IS NOT NULL)
          + (SELECT COUNT(*) FROM workflow_notification_job WHERE company_id=@CompanyId
             AND JSON_SEARCH(payload_json,'one',@UnitKey,NULL,'$.submitterDepartmentId','$.rule.recipients[*].departmentId') IS NOT NULL) Notifications,
          (SELECT COUNT(*) FROM work_hours_management WHERE company_id=@CompanyId
             AND JSON_SEARCH(payload_json,'one',@UnitKey,NULL,'$.departments[*].unitId','$.grants[*].unitIds[*]') IS NOT NULL) WorkHours,
          (SELECT COUNT(*) FROM project_budget b JOIN project p ON p.id=b.project_id WHERE p.organization_id=@CompanyId
             AND (JSON_SEARCH(b.payload_json,'one',@UnitKey,NULL,'$.lines[*].departmentId','$.assessmentGroups[*].departmentId') IS NOT NULL
             OR EXISTS (SELECT 1 FROM project_budget_version v WHERE v.project_id=b.project_id
                 AND JSON_SEARCH(v.payload_json,'one',@UnitKey,NULL,'$.lines[*].departmentId','$.assessmentGroups[*].departmentId') IS NOT NULL))) Budgets,
          (SELECT COUNT(*) FROM project_expense_request e JOIN project p ON p.id=e.project_id WHERE p.organization_id=@CompanyId
             AND (JSON_SEARCH(e.payload_json,'one',@UnitKey,NULL,'$.departmentId','$.workflow.expenseDepartmentId',
                 '$.workflow.expenseDepartmentIds.*','$.workflow.steps[*].fixedUnitId','$.workflow.steps[*].parallelDepartments[*].unitId',
                 '$.workflow.steps[*].copyOnApproval.target','$.workflow.steps[*].copyOnApproval.recipients[*].target') IS NOT NULL
             OR EXISTS (SELECT 1 FROM project_expense_request_version v WHERE v.request_id=e.id
                 AND JSON_SEARCH(v.payload_json,'one',@UnitKey,NULL,'$.departmentId','$.workflow.expenseDepartmentId',
                     '$.workflow.expenseDepartmentIds.*','$.workflow.steps[*].fixedUnitId','$.workflow.steps[*].parallelDepartments[*].unitId',
                     '$.workflow.steps[*].copyOnApproval.target','$.workflow.steps[*].copyOnApproval.recipients[*].target') IS NOT NULL))) Expenses,
          (SELECT COUNT(*) FROM project_bonus_settings WHERE company_id=@CompanyId
             AND JSON_SEARCH(payload_json,'one',@UnitKey,NULL,'$.departments[*].unitId') IS NOT NULL)
          + (SELECT COUNT(*) FROM project_bonus_book b JOIN project p ON p.id=b.project_id WHERE p.organization_id=@CompanyId
             AND (JSON_SEARCH(b.payload_json,'one',@UnitKey,NULL,'$.applications[*].template.departments[*].unitId') IS NOT NULL
             OR EXISTS (SELECT 1 FROM project_bonus_history v WHERE v.project_id=b.project_id
                 AND JSON_SEARCH(v.payload_json,'one',@UnitKey,NULL,'$.applications[*].template.departments[*].unitId') IS NOT NULL))) Bonus,
          (SELECT COUNT(*) FROM release_delivery_state WHERE company_id=@CompanyId
             AND JSON_SEARCH(payload_json,'one',@UnitKey,NULL,'$.departments[*].departmentId','$.deliveries[*].departmentIds[*]',
                 '$.notificationRules[*].departmentIds[*]') IS NOT NULL) ReleaseDeliveries,
          (SELECT COUNT(*) FROM approval_task WHERE decision_value IS NULL
             AND JSON_SEARCH(participants_json,'one',@UnitKey,NULL,'$.Departments[*].UnitId') IS NOT NULL)
          + (SELECT COUNT(*) FROM validation_plan_approval_task WHERE decision IS NULL
             AND JSON_SEARCH(participants_json,'one',@UnitKey,NULL,'$.Departments[*].UnitId') IS NOT NULL)
          + (SELECT COUNT(*) FROM quality_validation_plan_approval_task WHERE decision IS NULL
             AND JSON_SEARCH(participants_json,'one',@UnitKey,NULL,'$.Departments[*].UnitId') IS NOT NULL) ApprovalTasks
        """;

    private sealed class OrganizationReferenceCounts
    {
        public long Children { get; init; }
        public long Members { get; init; }
        public long Managers { get; init; }
        public long Projects { get; init; }
        public long Notifications { get; init; }
        public long WorkHours { get; init; }
        public long Budgets { get; init; }
        public long Expenses { get; init; }
        public long Bonus { get; init; }
        public long ReleaseDeliveries { get; init; }
        public long ApprovalTasks { get; init; }
    }
}
