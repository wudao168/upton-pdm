using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

public sealed record PurchaseCostRows(PurchaseCostSettings Settings, PurchaseCostRun? Run,
    IReadOnlyDictionary<string, SparePurchasePrice> Prices, IReadOnlyDictionary<string, string>? UnitMappings)
{
    public PurchaseCostDetail For(string code, string unit, bool showSource)
    {
        var purchase = Prices.GetValueOrDefault(code);
        var resolved = SparePartService.NormalizePurchaseUnit(purchase, unit, UnitMappings);
        var source = Run?.Status is "Failed" or "Interrupted" ? "上次同步未完成" : null;
        var status = code.Length == 0 ? "待补料号" : Settings.U9OrganizationCode.Length == 0 ? "待配置采购组织"
            : purchase is null ? source ?? "待同步" : purchase.Issue is { } issue ? issue
            : purchase.UnitPrice is null ? "无采购记录" : resolved is null ? "采购单位待核对" : "已同步";
        if (purchase is not null && source is not null) status += $" · {source}";
        return new(Settings.Display(resolved), Settings.Currency, status, showSource ? purchase?.UnitPrice : null,
            showSource ? purchase?.UnitName ?? purchase?.UnitCode : null, showSource ? purchase?.DocumentNumber : null,
            purchase?.PurchasedAt, purchase?.SynchronizedAt);
    }
}

public sealed class PurchaseCostService(IPurchaseCostStore settingsStore, ISparePartStore spareParts,
    IStandardLibraryRepository library, IMaterialRepository materials, IPdmRepository repository,
    IU9OpenApiClient u9, IU9SecretProtector secrets, TimeProvider clock)
{
    private static readonly StringComparer Codes = StringComparer.OrdinalIgnoreCase;

    public async Task<PurchaseCostSettings> SettingsAsync(Guid company, CancellationToken ct, SparePricing? pricing = null)
    {
        var settings = await settingsStore.ReadSettingsAsync(company, ct)
            ?? PurchaseCostSettings.FromPricing(pricing ?? await spareParts.PricingAsync(company, ct));
        return settings.WithCurrentDisplayPrecision();
    }

    public async Task<PurchaseCostSettingsView> ReadAsync(Guid company, CancellationToken ct)
    {
        var settings = await SettingsAsync(company, ct);
        var run = await settingsStore.ReadRunAsync(company, ct);
        if (run is not null && !run.SameSource(settings) && run.Status != "Queued") run = null;
        return new(settings, run, settings.AutoSyncEnabled ? settings.NextRunAt(run?.StartedAt, clock.GetUtcNow()) : null);
    }

    public async Task<PurchaseCostSettingsView> SaveAsync(Guid company, PurchaseCostSettings input, string actor, CancellationToken ct)
    {
        var value = await settingsStore.SaveSettingsAsync(company, input.Normalize(), ct);
        await repository.AppendAuditAsync(new(Guid.NewGuid(), clock.GetUtcNow(), actor, "purchase-cost.settings", nameof(PurchaseCostSettings),
            company.ToString(), $"U9C 采购组织 {value.U9OrganizationCode}；本位币 {value.Currency}；成本显示倍率 {value.DisplayMultiplier}；同步间隔 {value.IntervalMinutes} 分钟；每批 {value.BatchSize} 个料号。"), ct);
        return await ReadAsync(company, ct);
    }

    public async Task<PurchaseCostRows> ReadRowsAsync(Guid company, IReadOnlyCollection<string> codes, CancellationToken ct,
        SparePricing? pricing = null, PurchaseCostSettings? settings = null)
    {
        settings ??= await SettingsAsync(company, ct, pricing);
        var run = await settingsStore.ReadRunAsync(company, ct);
        if (run is not null && !run.SameSource(settings)) run = null;
        var prices = settings.U9OrganizationCode.Length == 0 || codes.Count == 0 ? []
            : await spareParts.PricesAsync(company, settings.U9OrganizationCode, settings.Currency, codes, ct);
        var mapping = prices.Count > 0 ? (await materials.GetIntegrationConfigurationAsync(ct)).UnitCodeMappings : null;
        return new(settings, run, prices.ToDictionary(item => item.MaterialCode, Codes), mapping);
    }

    public async Task SynchronizeAsync(Guid company, PurchaseCostSettings settings, DateTimeOffset startedAt, CancellationToken ct)
    {
        var config = await materials.GetIntegrationConfigurationAsync(ct);
        if (string.IsNullOrWhiteSpace(config.BaseUrl) || string.IsNullOrWhiteSpace(config.ClientSecretCiphertext))
            throw new PdmRuleException("请先在系统接口中配置 U9C 地址及凭据。");
        var memberships = await library.ListMembershipsAsync(ct);
        var standardItems = await materials.FindMaterialsByIdsAsync(memberships.Select(item => item.MaterialId).Distinct().ToArray(), ct);
        var codes = standardItems.Where(item => !item.IsArchived && item.U9SyncConfirmed && item.ApprovalStatus == MaterialApprovalStatus.Approved)
            .Select(item => item.MaterialCode).Concat(await spareParts.MaterialCodesAsync(company, ct))
            .Where(code => !string.IsNullOrWhiteSpace(code) && !code.Contains(',')).Distinct(Codes).Order(Codes).ToArray();
        await settingsStore.ProgressAsync(company, startedAt, codes.Length, 0, 0, ct);
        if (codes.Length == 0)
        {
            await settingsStore.PublishAsync(company, settings, [], startedAt, clock.GetUtcNow(), ct);
            return;
        }

        var auth = new U9AuthenticationRequest(config.BaseUrl, config.EnterpriseCode, settings.U9OrganizationCode,
            config.UserCode, config.ClientId, secrets.Unprotect(config.ClientSecretCiphertext));
        var prices = await u9.QueryPurchaseCostsAsync(auth, settings.Currency, codes, settings.BatchSize, startedAt,
            (processed, matched, token) => settingsStore.ProgressAsync(company, startedAt, codes.Length, processed, matched, token), ct);
        if (prices.Count != codes.Length || !codes.ToHashSet(Codes).SetEquals(prices.Select(price => price.MaterialCode)))
            throw new PdmRuleException("U9C 返回的采购价范围不完整，本次保留上一次成功结果。");
        if (!settings.SameSource(await SettingsAsync(company, ct)))
            throw new PdmRuleException("同步期间采购组织或本位币已修改，请按新配置重新同步。");
        await settingsStore.PublishAsync(company, settings, prices, startedAt, clock.GetUtcNow(), ct);
    }
}
