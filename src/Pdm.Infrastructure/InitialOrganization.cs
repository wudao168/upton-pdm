using System.Text.Json;
using Dapper;
using MySqlConnector;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Infrastructure;

internal static class InitialOrganization
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    internal sealed record Template(Company[] Companies, Unit[] Units, Role[] Roles, AuthorizationSettings Authorization);
    internal sealed record Company(Guid Id, string Name, string ProjectCompanyCode, string ModelCompanyCode,
        string CrmCompanyName, bool IsActive);
    internal sealed record Unit(Guid Id, Guid OrganizationId, Guid? ParentUnitId, string Code, string Name, string Kind,
        bool IsActive, int SortOrder, bool CanManufacture, bool CanArchiveStandardLibrary);
    internal sealed record Role(string RoleCode, string RoleName, string Description, string BaseRole, bool IsSystem);

    internal static Template Read()
    {
        using var stream = typeof(InitialOrganization).Assembly.GetManifestResourceStream("InitialOrganization.json")
            ?? throw new PdmRuleException("缺少首装组织和权限模板。");
        var template = JsonSerializer.Deserialize<Template>(stream, Json)
            ?? throw new PdmRuleException("无法读取首装组织和权限模板。");
        var roles = template.Roles.Select(role => role.RoleCode).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (template.Authorization.Assignments.Count != 0 || !roles.Contains("platform_admin")
            || !roles.SetEquals(template.Authorization.Templates.Select(t => t.RoleCode ?? string.Empty)))
            throw new PdmRuleException("首装角色定义与权限模板不一致，或模板包含人员授权。");
        return template;
    }

    internal static async Task ApplyAsync(MySqlConnection db, MySqlTransaction transaction, DateTimeOffset now, CancellationToken ct)
    {
        var used = await db.ExecuteScalarAsync<bool>(new CommandDefinition("""
            SELECT EXISTS(SELECT 1 FROM pdm_user) OR EXISTS(SELECT 1 FROM project)
                OR EXISTS(SELECT 1 FROM organization_unit)
                OR EXISTS(SELECT 1 FROM pdm_system_setting WHERE setting_key='authorization_center_v1')
            """, transaction: transaction, cancellationToken: ct));
        if (used) throw new PdmConflictException("首装数据库已有业务或权限配置，已保留原配置，请核对数据库。");

        var template = Read();
        var settings = template.Authorization with { Revision = 1, MigratedAt = now };
        await db.ExecuteAsync(new CommandDefinition("""
            INSERT INTO project_organization(id,name,project_company_code,model_company_code,crm_company_name,is_active)
            VALUES(@Id,@Name,@ProjectCompanyCode,@ModelCompanyCode,@CrmCompanyName,@IsActive)
            ON DUPLICATE KEY UPDATE name=@Name,project_company_code=@ProjectCompanyCode,
                model_company_code=@ModelCompanyCode,crm_company_name=@CrmCompanyName,is_active=@IsActive
            """, template.Companies, transaction, cancellationToken: ct));

        // Insert parents before their children without disabling referential checks.
        var pending = template.Units.ToDictionary(unit => unit.Id);
        var parents = new HashSet<Guid>();
        while (pending.Count > 0)
        {
            var level = pending.Values.Where(unit => unit.ParentUnitId is not Guid parent || parents.Contains(parent)).ToArray();
            if (level.Length == 0) throw new PdmRuleException("首装组织树的上级部门缺失或存在循环。");
            await db.ExecuteAsync(new CommandDefinition("""
                INSERT INTO organization_unit(id,organization_id,parent_unit_id,code,name,kind,is_active,sort_order,
                    can_manufacture,can_archive_standard_library,created_at,updated_at)
                VALUES(@Id,@OrganizationId,@ParentUnitId,@Code,@Name,@Kind,@IsActive,@SortOrder,
                    @CanManufacture,@CanArchiveStandardLibrary,UTC_TIMESTAMP(6),UTC_TIMESTAMP(6))
                """, level, transaction, cancellationToken: ct));
            foreach (var unit in level)
            {
                pending.Remove(unit.Id);
                parents.Add(unit.Id);
            }
        }

        // Only a verified empty installation reaches here. Replace the historic migration seed as one transaction.
        await db.ExecuteAsync(new CommandDefinition("DELETE FROM role_permission; DELETE FROM role_definition",
            transaction: transaction, cancellationToken: ct));
        await db.ExecuteAsync(new CommandDefinition("""
            INSERT INTO role_definition(role_code,role_name,description,base_role,is_system,created_at,updated_at)
            VALUES(@RoleCode,@RoleName,@Description,@BaseRole,@IsSystem,UTC_TIMESTAMP(6),UTC_TIMESTAMP(6))
            """, template.Roles, transaction, cancellationToken: ct));
        await db.ExecuteAsync(new CommandDefinition("""
            INSERT INTO pdm_system_setting(setting_key,setting_value,updated_at)
            VALUES('authorization_center_v1',@Value,UTC_TIMESTAMP(6));
            INSERT INTO role_permission(role_code,permission_code,updated_at)
            SELECT DISTINCT grants_list.role_code,grants_list.permission_code,UTC_TIMESTAMP(6)
            FROM JSON_TABLE(@Value,'$.templates[*]' COLUMNS (
                role_code VARCHAR(40) PATH '$.roleCode', active_role INT PATH '$.isActive',
                NESTED PATH '$.grants[*]' COLUMNS (
                    permission_code VARCHAR(100) PATH '$.permission', has_scope INT EXISTS PATH '$.scopes[0]'
                )
            )) AS grants_list
            WHERE active_role=1 AND has_scope=1
            """, new { Value = JsonSerializer.Serialize(settings, Json) }, transaction, cancellationToken: ct));
    }
}
