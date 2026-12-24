using System.Data;
using System.Text.Json;
using Dapper;
using MySqlConnector;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Infrastructure;

public sealed partial class MySqlPdmRepository
{
    public async Task<CompanyPasswordChangeSchedule> GetCompanyPasswordChangeScheduleAsync(Guid companyId, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct);
        return await connection.QuerySingleOrDefaultAsync<CompanyPasswordChangeSchedule>(new CommandDefinition("""
            SELECT company.password_change_schedule_version Version, CAST(COUNT(account.id) AS SIGNED) AccountCount,
                   CAST(COUNT(CASE WHEN account.next_login_password_change_required=1 THEN 1 END) AS SIGNED) PendingCount
            FROM project_organization company LEFT JOIN pdm_user account ON account.company_id=company.id
            WHERE company.id=@CompanyId AND company.is_active=1
            GROUP BY company.id, company.password_change_schedule_version
            """, new { CompanyId = companyId }, cancellationToken: ct))
            ?? throw new PdmNotFoundException("当前公司不存在或已停用。");
    }

    public async Task<CompanyPasswordChangeSchedule> SetCompanyPasswordChangeScheduleAsync(
        Guid companyId, string actor, bool enabled, long expectedVersion, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        try
        {
            var (settings, accounts) = await ReadUserAdministrationStateAsync(connection, transaction, ct);
            new ManagedAccountAccess(settings, accounts, actor, companyId).RequirePasswordChangeSchedule(accounts);
            var version = await connection.QuerySingleOrDefaultAsync<long?>(new CommandDefinition("""
                SELECT password_change_schedule_version FROM project_organization WHERE id=@CompanyId AND is_active=1 FOR UPDATE
                """, new { CompanyId = companyId }, transaction, cancellationToken: ct))
                ?? throw new PdmNotFoundException("当前公司不存在或已停用。");
            var companyAccounts = accounts.Where(account => account.CompanyId == companyId).ToArray();
            var status = new CompanyPasswordChangeSchedule(version, companyAccounts.Length,
                companyAccounts.Count(account => account.NextLoginPasswordChangeRequired));
            if (!status.ShouldUpdate(enabled, expectedVersion)) return status;

            var changed = await connection.ExecuteAsync(new CommandDefinition("""
                UPDATE pdm_user SET next_login_password_change_required=@Enabled, row_version=row_version+1
                WHERE company_id=@CompanyId AND next_login_password_change_required<>@Enabled
                """, new { CompanyId = companyId, Enabled = enabled }, transaction, cancellationToken: ct));
            await connection.ExecuteAsync(new CommandDefinition("""
                UPDATE project_organization SET password_change_schedule_version=password_change_schedule_version+1 WHERE id=@CompanyId
                """, new { CompanyId = companyId }, transaction, cancellationToken: ct));
            await connection.ExecuteAsync(new CommandDefinition("""
                INSERT INTO audit_entry(id,occurred_at,actor,action_name,entity_type,entity_id,detail_json)
                VALUES(@Id,@OccurredAt,@Actor,'user.password.schedule',@EntityType,@EntityId,@Detail)
                """, new
            {
                Id = Guid.NewGuid(), OccurredAt = timeProvider.GetUtcNow().UtcDateTime, Actor = actor,
                EntityType = nameof(ProjectOrganization), EntityId = companyId.ToString(),
                Detail = JsonSerializer.Serialize(new { detail = enabled ? $"要求 {changed} 个已有账号下次登录改密" : $"取消 {changed} 个账号的下次登录改密要求" }, jsonOptions)
            }, transaction, cancellationToken: ct));
            await transaction.CommitAsync(ct);
            return new(version + 1, status.AccountCount, enabled ? status.AccountCount : 0);
        }
        catch (MySqlException error) when (error.Number is 1213 or 1205)
        {
            throw new PdmConflictException("账号或权限配置已变化，请核对后重试。");
        }
    }
}
