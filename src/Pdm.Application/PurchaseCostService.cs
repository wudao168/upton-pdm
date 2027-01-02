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
    IU9OpenApiClient u9, IU9SecretProtector secrets, TimeProvider clock, IU9SyncPolicyStore? policies = null)
{
    private static readonly StringComparer Codes = StringComparer.OrdinalIgnoreCase;
    // This instance belongs to one worker scope. Reuse only reads committed during that pass.
    private readonly Dictionary<PriceSource, Dictionary<string, SparePurchasePrice>> committed = [];

    private sealed record PriceSource(Guid Company, string Organization, string Currency, string BaseUrl,
        string Enterprise, string User, string Client, string Secret);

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
        var timing = policies is null ? null : await policies.ReadAsync("purchase-cost", company, ct);
        var now = clock.GetUtcNow();
        return new(settings, run, !settings.AutoSyncEnabled ? null : timing is null
            ? settings.NextRunAt(run?.StartedAt, now) : timing.Schedule.Next(run?.StartedAt, now));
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

    public async Task SynchronizeAsync(Guid company, PurchaseCostSettings settings, DateTimeOffset startedAt, CancellationToken ct,
        U9SyncTimingPolicy? scheduledTiming = null)
    {
        U9MaterialIntegrationConfiguration config;
        using (U9SyncTrace.Stage("读取配置")) config = await materials.GetIntegrationConfigurationAsync(ct);
        if (string.IsNullOrWhiteSpace(config.BaseUrl) || string.IsNullOrWhiteSpace(config.ClientSecretCiphertext))
            throw new PdmRuleException("请先在系统接口中配置 U9C 地址及凭据。");
        var memberships = await library.ListMembershipsAsync(ct);
        var standardItems = await materials.FindMaterialsByIdsAsync(memberships.Select(item => item.MaterialId).Distinct().ToArray(), ct);
        var codes = standardItems.Where(item => !item.IsArchived && item.U9SyncConfirmed && item.ApprovalStatus == MaterialApprovalStatus.Approved)
            .Select(item => item.MaterialCode).Concat(await spareParts.MaterialCodesAsync(company, ct))
            .Where(code => !string.IsNullOrWhiteSpace(code) && !code.Contains(',')).Distinct(Codes).Order(Codes).ToArray();
        if (scheduledTiming is not null && codes.Length > 0)
        {
            var previous = await spareParts.PricesAsync(company, settings.U9OrganizationCode, settings.Currency, codes, ct);
            codes = SelectDueCodes(codes, previous, startedAt, scheduledTiming);
        }
        await settingsStore.ProgressAsync(company, startedAt, codes.Length, 0, 0, ct);
        if (codes.Length == 0)
        {
            using (U9SyncTrace.Stage("提交未税成本"))
                await settingsStore.PublishAsync(company, settings, [], startedAt, clock.GetUtcNow(), ct);
            U9SyncTrace.MarkCommitted();
            return;
        }

        var source = Source(company, settings.U9OrganizationCode, settings.Currency, config);
        Task ReportAsync(int processed, int matched, CancellationToken token) =>
            settingsStore.ProgressAsync(company, startedAt, codes.Length, processed, matched, token);
        var read = await QueryAsync(source, codes, settings.BatchSize, startedAt, ReportAsync, ct);
        using (U9SyncTrace.Stage("核对范围"))
        {
            if (!settings.SameSource(await SettingsAsync(company, ct)))
                throw new PdmRuleException("同步期间采购组织或本位币已修改，请按新配置重新同步。");
            U9SyncTrace.Count("核对范围", codes.Length);
        }
        using (U9SyncTrace.Stage("提交未税成本"))
            await settingsStore.PublishAsync(company, settings, read.New, startedAt, clock.GetUtcNow(), ct);
        Remember(source, read.New);
        U9SyncTrace.Count("提交未税成本", read.New.Count);
        U9SyncTrace.MarkCommitted();
    }

    public async Task SynchronizeSparesAsync(Guid company, IReadOnlyList<SparePurchaseCostRequest> requests, CancellationToken ct)
    {
        var first = requests[0];
        var pricing = await spareParts.PricingAsync(company, ct);
        if (!SameSpareSource(pricing, first)) throw new PdmRuleException("备件采购组织或本位币已修改，请重新同步。");
        var settings = await SettingsAsync(company, ct, pricing);
        var config = await materials.GetIntegrationConfigurationAsync(ct);
        var source = Source(company, first.Organization, first.Currency, config);
        var codes = requests.SelectMany(request => request.MaterialCodes).Distinct(Codes).Order(Codes).ToArray();
        var read = await QueryAsync(source, codes, settings.BatchSize, clock.GetUtcNow(), (_, _, _) => Task.CompletedTask, ct);
        if (!SameSpareSource(await spareParts.PricingAsync(company, ct), first))
            throw new PdmRuleException("同步期间备件采购组织或本位币已修改，请重新同步。");
        var matched = requests.ToDictionary(request => request.Id,
            request => request.MaterialCodes.Count(code => read.Prices[code].UnitPrice.HasValue));
        using (U9SyncTrace.Stage("提交备件采购价"))
            await settingsStore.CompleteSparesAsync(company, first.Organization, first.Currency, read.New, matched, clock.GetUtcNow(), ct);
        Remember(source, read.New);
        U9SyncTrace.Count("提交备件采购价", read.New.Count);
        U9SyncTrace.MarkCommitted();
    }

    private static bool SameSpareSource(SparePricing pricing, SparePurchaseCostRequest request) =>
        Codes.Equals(pricing.U9OrganizationCode, request.Organization) && Codes.Equals(pricing.Currency, request.Currency);

    private static PriceSource Source(Guid company, string organization, string currency, U9MaterialIntegrationConfiguration config)
    {
        if (string.IsNullOrWhiteSpace(config.BaseUrl) || string.IsNullOrWhiteSpace(config.ClientSecretCiphertext))
            throw new PdmRuleException("请先在系统接口中配置 U9C 地址及凭据。");
        return new(company, organization, currency, config.BaseUrl,
            config.EnterpriseCode, config.UserCode, config.ClientId, config.ClientSecretCiphertext);
    }

    private async Task<(IReadOnlyDictionary<string, SparePurchasePrice> Prices, IReadOnlyList<SparePurchasePrice> New)> QueryAsync(
        PriceSource source, string[] codes, int batchSize, DateTimeOffset started,
        Func<int, int, CancellationToken, Task> progress, CancellationToken ct)
    {
        var known = committed.GetValueOrDefault(source);
        var prices = new Dictionary<string, SparePurchasePrice>(Codes);
        var missing = new List<string>();
        foreach (var code in codes)
            if (known is not null && known.TryGetValue(code, out var price)) prices.Add(code, price);
            else missing.Add(code);
        var reused = prices.Count;
        var matched = prices.Values.Count(price => price.UnitPrice.HasValue);
        if (reused > 0)
        {
            U9SyncTrace.Count("复用采购价", reused);
            await progress(reused, matched, ct);
        }
        if (missing.Count == 0) return (prices, []);

        var auth = new U9AuthenticationRequest(source.BaseUrl, source.Enterprise, source.Organization, source.User,
            source.Client, secrets.Unprotect(source.Secret));
        var fetched = await u9.QueryPurchaseCostsAsync(auth, source.Currency, missing, batchSize, started,
            (processed, found, token) => progress(reused + processed, matched + found, token), ct);
        if (fetched.Count != missing.Count || !missing.ToHashSet(Codes).SetEquals(fetched.Select(price => price.MaterialCode)))
            throw new PdmRuleException("U9C 返回的采购价范围不完整，本次保留上一次成功结果。");
        foreach (var price in fetched) prices.Add(price.MaterialCode, price);
        return (prices, fetched);
    }

    private void Remember(PriceSource source, IReadOnlyList<SparePurchasePrice> prices)
    {
        if (!committed.TryGetValue(source, out var known)) committed.Add(source, known = new(Codes));
        foreach (var price in prices) known[price.MaterialCode] = price;
    }

    internal static string[] SelectDueCodes(string[] codes, IReadOnlyList<SparePurchasePrice> prices,
        DateTimeOffset now, U9SyncTimingPolicy timing)
    {
        if (prices.Count == 0 || prices.Min(price => price.SynchronizedAt) <= now.AddHours(-timing.FullCheckHours))
            return codes;
        var cutoff = now.AddDays(-timing.RecentPurchaseDays);
        var recent = prices.ToDictionary(price => price.MaterialCode, Codes);
        return codes.Where(code => !recent.TryGetValue(code, out var price) || price.PurchasedAt >= cutoff).ToArray();
    }
}
