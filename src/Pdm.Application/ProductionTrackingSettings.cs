using System.Text.Json;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

public sealed record ProductionTrackingSettings(bool Enabled, long RowVersion);
public sealed record SaveProductionTrackingSettings(bool? Enabled, long? ExpectedRowVersion);
public sealed record ProductionTrackingSettingChange(bool Enabled, long RowVersion, DateTimeOffset EffectiveAt, string Actor);

public partial interface IProductionTrackingStore
{
    Task<IReadOnlyList<ProductionTrackingSettingChange>> TrackingHistoryAsync(Guid companyId, CancellationToken ct);
    Task<bool> AppendTrackingSettingAsync(Guid companyId, ProductionTrackingSettingChange change, CancellationToken ct);
}

public static class ProductionTrackingPolicy
{
    // 按生效时间升序，同一微秒按版本取最后一次。第一次更改前沿用原有的自动跟踪。
    public static Func<DateTimeOffset, bool> ForReleases(IReadOnlyList<ProductionTrackingSettingChange> history)
    {
        if (history.Count == 0) return static _ => true;
        return publishedAt =>
        {
            int left = 0, right = history.Count;
            while (left < right)
            {
                var middle = left + (right - left) / 2;
                if (history[middle].EffectiveAt <= publishedAt) left = middle + 1;
                else right = middle;
            }
            return left == 0 || history[left - 1].Enabled;
        };
    }
}

public sealed partial class ProductionTrackingService
{
    private async Task<Func<DateTimeOffset, bool>> TrackingPolicyAsync(Guid companyId, CancellationToken ct) =>
        ProductionTrackingPolicy.ForReleases(await store.TrackingHistoryAsync(companyId, ct));

    private async Task<Guid> TrackingSettingsCompanyAsync(string actor, UserRole role, CancellationToken ct)
    {
        var company = TenantContext.CompanyId ?? throw new PdmRuleException("请先选择所属公司。");
        if (!await repository.HasUserPermissionAsync(actor, role, PermissionCodes.ProductionTrackingSettings, ct))
            throw new UnauthorizedAccessException("当前账号没有设置该公司制造流程跟踪的权限，请在权限中心核对授权。");
        return company;
    }

    public async Task<ProductionTrackingSettings> ReadTrackingSettingsAsync(string actor, UserRole role, CancellationToken ct)
    {
        var company = await TrackingSettingsCompanyAsync(actor, role, ct);
        var last = (await store.TrackingHistoryAsync(company, ct)).LastOrDefault();
        return new(last?.Enabled ?? true, last?.RowVersion ?? 0);
    }

    public async Task<ProductionTrackingSettings> SaveTrackingSettingsAsync(
        SaveProductionTrackingSettings input, string actor, UserRole role, CancellationToken ct)
    {
        const string conflict = "制造流程跟踪设置已变更，请刷新后重试。";
        var company = await TrackingSettingsCompanyAsync(actor, role, ct);
        if (input.Enabled is not bool enabled || input.ExpectedRowVersion is not long expectedVersion || expectedVersion < 0)
            throw new PdmRuleException("请指定制造流程跟踪的启用状态和当前设置版本，刷新后重试。");
        var last = (await store.TrackingHistoryAsync(company, ct)).LastOrDefault();
        if ((last?.RowVersion ?? 0) != expectedVersion) throw new PdmConflictException(conflict);
        if ((last?.Enabled ?? true) == enabled) return new(enabled, expectedVersion);
        // 与发布记录的 DATETIME(6) 精度一致，避免重启后边界变化。
        var ticks = clock.GetUtcNow().UtcTicks;
        var at = new DateTimeOffset(ticks - ticks % TimeSpan.TicksPerMicrosecond, TimeSpan.Zero);
        if (last is not null && at < last.EffectiveAt)
            throw new PdmConflictException("服务器时间早于上次设置时间，请核对系统时间后重试。");
        var change = new ProductionTrackingSettingChange(enabled, expectedVersion + 1, at, actor);
        if (!await store.AppendTrackingSettingAsync(company, change, ct)) throw new PdmConflictException(conflict);
        await repository.AppendAuditAsync(new(Guid.NewGuid(), at, actor, "production.tracking-settings.save",
            "ProductionTrackingSettings", company.ToString(), JsonSerializer.Serialize(new
            {
                Before = last?.Enabled ?? true, After = enabled, change.RowVersion, change.EffectiveAt
            })), ct);
        return new(change.Enabled, change.RowVersion);
    }
}
