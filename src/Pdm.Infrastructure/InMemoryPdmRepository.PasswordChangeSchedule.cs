using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Infrastructure;

public sealed partial class InMemoryPdmRepository
{
    private readonly Dictionary<Guid, long> passwordChangeScheduleVersions = [];

    public Task<CompanyPasswordChangeSchedule> GetCompanyPasswordChangeScheduleAsync(Guid companyId, CancellationToken ct)
    {
        lock (gate)
        {
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(ReadPasswordChangeSchedule(companyId, users.Values.Where(account => account.CompanyId == companyId).ToArray()));
        }
    }

    public async Task<CompanyPasswordChangeSchedule> SetCompanyPasswordChangeScheduleAsync(
        Guid companyId, string actor, bool enabled, long expectedVersion, CancellationToken ct)
    {
        await GetAuthorizationSettingsAsync(ct);
        lock (gate)
        {
            ct.ThrowIfCancellationRequested();
            var accounts = users.Values.ToArray();
            new ManagedAccountAccess(authorizationSettings!, accounts, actor, companyId).RequirePasswordChangeSchedule(accounts);
            var companyAccounts = accounts.Where(account => account.CompanyId == companyId).ToArray();
            var status = ReadPasswordChangeSchedule(companyId, companyAccounts);
            if (!status.ShouldUpdate(enabled, expectedVersion)) return status;
            foreach (var account in companyAccounts.Where(account => account.NextLoginPasswordChangeRequired != enabled))
                users[account.Id] = account with { NextLoginPasswordChangeRequired = enabled };
            passwordChangeScheduleVersions[companyId] = status.Version + 1;
            audits.Enqueue(new AuditEntry(Guid.NewGuid(), timeProvider.GetUtcNow(), actor, "user.password.schedule",
                nameof(ProjectOrganization), companyId.ToString(), enabled
                    ? $"要求 {status.AccountCount} 个已有账号下次登录改密" : $"取消 {status.PendingCount} 个账号的下次登录改密要求"));
            return new(status.Version + 1, status.AccountCount, enabled ? status.AccountCount : 0);
        }
    }

    private CompanyPasswordChangeSchedule ReadPasswordChangeSchedule(Guid companyId, UserAccount[] companyAccounts)
    {
        if (!organizations.TryGetValue(companyId, out var company) || !company.IsActive)
            throw new PdmNotFoundException("当前公司不存在或已停用。");
        return new(passwordChangeScheduleVersions.GetValueOrDefault(companyId), companyAccounts.Length,
            companyAccounts.Count(account => account.NextLoginPasswordChangeRequired));
    }
}
