using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

public sealed record U9MaterialSyncCategoryOption(
    string Code, string Name, string? ParentCode, bool AllowCreate, bool IsVisible, bool IsActive, string? PdmKind,
    bool Selectable, bool Selected, int? U9Count, int PlmCount, int? DifferenceCount, DateTimeOffset? CheckedAt);

public sealed class U9MaterialFullSyncService(
    IMaterialRepository materials,
    IPdmRepository repository,
    IU9SecretProtector secretProtector,
    IU9OpenApiClient client,
    TimeProvider timeProvider)
{
    private const int FallbackReferencePageSize = 200;
    private const int MaximumReferenceRows = 1_000_000;
    private const int ExpiredTokenResponseCode = 402;

    public Task<U9MaterialFullSyncRun?> GetLatestRunAsync(CancellationToken cancellationToken) =>
        materials.GetLatestU9MaterialFullSyncRunAsync(cancellationToken);

    public async Task<U9MaterialFullSyncSettings> GetSettingsAsync(CancellationToken cancellationToken)
    {
        var categories = await ListAllCategoriesAsync(cancellationToken);
        return ResolveScope(await materials.GetU9MaterialFullSyncSettingsAsync(cancellationToken), categories);
    }

    public async Task<(U9MaterialFullSyncSettings Settings, U9MaterialSyncCategoryOption[] CategoryOptions, U9MaterialFullSyncRun? LatestRun)>
        GetStatusAsync(CancellationToken cancellationToken)
    {
        var categories = await ListAllCategoriesAsync(cancellationToken);
        var settings = ResolveScope(await materials.GetU9MaterialFullSyncSettingsAsync(cancellationToken), categories);
        var selected = settings.CategoryCodes!.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var latest = await GetLatestRunAsync(cancellationToken);
        // 运行中的结果不完整。只对照同一企业、组织最近结束一轮的成功分类，旧记录缺少独立统计时不推算。
        var completed = latest is { CompletedAt: null }
            ? await materials.GetLatestCompletedU9MaterialFullSyncRunAsync(cancellationToken)
            : latest;
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        if (completed?.CompletedAt is not null)
        {
            var configuration = await materials.GetIntegrationConfigurationAsync(cancellationToken);
            foreach (var result in completed.CategoryResults)
                if (result.Succeeded && result.U9Count is int count
                    && string.Equals(result.EnterpriseCode, configuration.EnterpriseCode, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(result.OrganizationCode, configuration.OrganizationCode, StringComparison.OrdinalIgnoreCase))
                    counts[result.CategoryCode] = count;
        }
        var plmCounts = await materials.CountMaterialsByCategoryAsync(cancellationToken);
        var options = categories.Select(category =>
        {
            var plmCount = plmCounts.GetValueOrDefault(category.Code);
            int? u9Count = counts.TryGetValue(category.Code, out var count) ? count : null;
            return new U9MaterialSyncCategoryOption(
                category.Code, category.Name, category.ParentCode, category.AllowCreate, category.IsVisible, category.IsActive,
                category.PdmKind?.ToString(), U9MaterialFullSyncSettings.IsSelectable(category), selected.Contains(category.Code),
                u9Count, plmCount, u9Count.HasValue ? Math.Abs(u9Count.Value - plmCount) : null,
                u9Count.HasValue ? completed?.CompletedAt?.ToUniversalTime() : null);
        }).ToArray();
        return (settings, options, latest);
    }

    public async Task<U9MaterialFullSyncSettings> SaveSettingsAsync(
        U9MaterialFullSyncSettings settings, string actor, CancellationToken cancellationToken)
    {
        if (settings.SyncIntervalHours is < 1 or > 24 || 24 % settings.SyncIntervalHours != 0)
            throw new PdmRuleException("同步间隔请选择 1、2、3、4、6、8、12 或 24 小时。");
        if (settings.ReferencePageSize is < 100 or > U9MaterialFullSyncSettings.MaximumReferencePageSize
            || settings.DetailBatchSize is < 1 or > U9MaterialFullSyncSettings.MaximumDetailBatchSize)
            throw new PdmRuleException("料号每页数量须为 100 至 1000，明细每批数量须为 1 至 50。");

        var categories = await ListAllCategoriesAsync(cancellationToken);
        // 旧客户端未传范围时，由仓储在同一事务内保留现有选择。显式 [] 表示清空。
        if (settings.CategoryCodes is not null) settings = ResolveScope(settings, categories, validate: true);
        var saved = ResolveScope(await materials.SaveU9MaterialFullSyncSettingsAsync(settings, cancellationToken), categories);
        await repository.AppendAuditAsync(new AuditEntry(Guid.NewGuid(), timeProvider.GetUtcNow(), actor,
            "u9.material.full-sync.settings", nameof(U9MaterialFullSyncSettings), "u9c",
            $"自动对账：{(saved.AutoSyncEnabled ? "启用" : "关闭")}，每日基准 {saved.ScheduleTime:HH:mm}，间隔 {saved.SyncIntervalHours} 小时，料号每页 {saved.ReferencePageSize}，明细每批 {saved.DetailBatchSize}，同步分类 {saved.CategoryCodes!.Count} 个（{string.Join("、", saved.CategoryCodes)}）。"), cancellationToken);
        return saved;
    }

    private async Task<MaterialCategory[]> ListAllCategoriesAsync(CancellationToken cancellationToken) =>
        (await materials.ListCategoriesAsync(true, cancellationToken))
        .OrderBy(category => category.SortOrder)
        .ThenBy(category => category.Code, StringComparer.OrdinalIgnoreCase)
        .ToArray();

    private static U9MaterialFullSyncSettings ResolveScope(
        U9MaterialFullSyncSettings settings, MaterialCategory[] categories, bool validate = false)
    {
        if (settings.CategoryCodes is null)
            return settings with { CategoryCodes = U9MaterialFullSyncSettings.LegacyCategoryCodes(categories) };

        var requested = settings.CategoryCodes.Select(code => code?.Trim() ?? "").ToHashSet(StringComparer.OrdinalIgnoreCase);
        var codes = categories.Where(category => requested.Contains(category.Code) && U9MaterialFullSyncSettings.IsSelectable(category))
            .Select(category => category.Code).ToArray();
        if (validate && codes.Length != requested.Count)
            throw new PdmRuleException("同步范围包含不存在、已停用、已隐藏或未映射物料类型的分类，请刷新后重新选择。");
        return settings with { CategoryCodes = codes };
    }

    public static void RequireScope(U9MaterialFullSyncSettings settings)
    {
        if (settings.CategoryCodes is not { Count: > 0 })
            throw new PdmRuleException("请先选择至少一个可同步的分类并保存同步范围。");
    }

    public async Task<U9MaterialFullSyncRun> SynchronizeAsync(
        string actor, string triggerKind, CancellationToken cancellationToken, U9MaterialFullSyncSettings? settings = null)
    {
        // 先读分类再取设置，避免首次维护分类时混用未冻结的旧设置和修改后的开放创建标记。
        var allCategories = await ListAllCategoriesAsync(cancellationToken);
        settings ??= await materials.GetU9MaterialFullSyncSettingsAsync(cancellationToken);
        settings = ResolveScope(settings, allCategories);
        RequireScope(settings);
        var selected = settings.CategoryCodes!.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var categories = allCategories.Where(category => selected.Contains(category.Code)).ToArray();
        var startedAt = timeProvider.GetUtcNow();
        var run = new U9MaterialFullSyncRun(
            Guid.NewGuid(), triggerKind.Trim(), U9MaterialFullSyncStatus.Running,
            categories.Select(category => category.Code).ToArray(), [], categories.Length,
            0, 0, 0, 0, 0, 0, null, startedAt, null);
        await materials.SaveU9MaterialFullSyncRunAsync(run, cancellationToken);

        try
        {
            var configuration = await RequireConfigurationAsync(cancellationToken);
            var clientSecret = secretProtector.Unprotect(configuration.ClientSecretCiphertext);

            var results = new List<U9MaterialFullSyncCategoryResult>(categories.Length);
            foreach (var category in categories)
            {
                U9MaterialFullSyncCategoryResult result;
                try
                {
                    var authentication = await client.AuthenticateAsync(new(
                        configuration.BaseUrl,
                        configuration.EnterpriseCode,
                        configuration.OrganizationCode,
                        configuration.UserCode,
                        configuration.ClientId,
                        clientSecret), cancellationToken);
                    result = await SynchronizeCategoryAsync(
                        configuration, authentication.Token, clientSecret, category, actor, settings, cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception exception)
                {
                    result = new(category.Code, category.Name, 0, 0, 0, 0, category.CurrentSequence, false, exception.Message);
                }
                results.Add(result);
                run = Aggregate(run, results, completed: false);
                await materials.SaveU9MaterialFullSyncRunAsync(run, cancellationToken);
            }

            var stockPlanToken = await AuthenticateAsync(configuration, clientSecret, cancellationToken);
            var priorStockPlans = await materials.ListStockedMaterialPlansAsync(configuration.EnterpriseCode, configuration.OrganizationCode, cancellationToken);
            var stockPlans = await client.QueryStockPlansAsync(configuration.BaseUrl, stockPlanToken,
                configuration.EnterpriseCode, configuration.OrganizationCode, timeProvider.GetUtcNow(), cancellationToken);
            if (stockPlans is not null)
            {
                await materials.SaveStockPlansAsync(stockPlans, cancellationToken);
                var observed = stockPlans.Select(plan => plan.MaterialCode).ToHashSet(StringComparer.OrdinalIgnoreCase);
                foreach (var missingCodes in priorStockPlans.Select(plan => plan.MaterialCode).Where(code => !observed.Contains(code)).Chunk(200))
                {
                    // 从非零列表消失不等于清零；回查到完整资料才取消标识，缺失/失败保留原值。
                    var clearedPlans = await client.QueryStockPlansAsync(configuration.BaseUrl, stockPlanToken,
                        configuration.EnterpriseCode, configuration.OrganizationCode, timeProvider.GetUtcNow(), cancellationToken, missingCodes);
                    if (clearedPlans is not null) await materials.SaveStockPlansAsync(clearedPlans, cancellationToken);
                }
            }
            run = Aggregate(run, results, completed: true);
            await materials.SaveU9MaterialFullSyncRunAsync(run, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await materials.SaveU9MaterialFullSyncRunAsync(run with
            {
                Status = U9MaterialFullSyncStatus.Interrupted,
                LastError = "本轮料品对账已中断或超时，已保留完成的分类记录。",
                CompletedAt = timeProvider.GetUtcNow()
            }, CancellationToken.None);
            throw;
        }
        catch (Exception exception)
        {
            run = run with
            {
                Status = U9MaterialFullSyncStatus.Failed,
                LastError = exception.Message,
                CompletedAt = timeProvider.GetUtcNow()
            };
            await materials.SaveU9MaterialFullSyncRunAsync(run, CancellationToken.None);
            throw;
        }
        await repository.AppendAuditAsync(new AuditEntry(
            Guid.NewGuid(), run.CompletedAt!.Value, actor, "u9.material.full-sync", nameof(U9MaterialFullSyncRun), run.Id.ToString(),
            $"U9C料品自动全量同步：分类{run.CategoryCount}，完成{run.CompletedCategoryCount}，失败{run.FailedCategoryCount}；" +
            $"发现{run.DiscoveredCount}，新建{run.CreatedCount}，刷新{run.RefreshedCount}，停用{run.CategoryResults.Sum(item => item.InactivatedCount)}，" +
            $"冲突{run.CategoryResults.Sum(item => item.ConflictCount)}，跳过{run.SkippedCount}；未执行U9C写入。"), CancellationToken.None);
        return run;
    }

    private async Task<U9MaterialFullSyncCategoryResult> SynchronizeCategoryAsync(
        U9MaterialIntegrationConfiguration configuration,
        string token,
        string clientSecret,
        MaterialCategory category,
        string actor,
        U9MaterialFullSyncSettings settings,
        CancellationToken cancellationToken)
    {
        var discovered = 0;
        var created = 0;
        var refreshed = 0;
        var skipped = 0;
        var conflicts = 0;
        var categorySyncStartedAt = timeProvider.GetUtcNow();
        var maximumSequence = category.CurrentSequence;
        var seenCodes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var referencePageSize = settings.ReferencePageSize;
        int? expectedCount = null;

        // 按组织与主分类顺序读取到空页，避免参照接口返回其它组织的料号。
        for (var pageIndex = 0; ; pageIndex++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Task<U9MaterialCodePage> ReadPageAsync() => client.QueryCategoryMaterialCodesAsync(
                configuration.BaseUrl, token, configuration.OrganizationCode, category.Code,
                pageIndex, referencePageSize, cancellationToken);
            U9MaterialCodePage page;
            try
            {
                page = await ReadPageAsync();
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                // 只有第一页可缩小页长。后续重试必须保持原偏移和页长。
                if (pageIndex == 0) referencePageSize = Math.Min(referencePageSize, FallbackReferencePageSize);
                token = await AuthenticateAsync(configuration, clientSecret, cancellationToken);
                page = await ReadPageAsync();
            }
            if (page.ResponseCode == ExpiredTokenResponseCode)
            {
                token = await AuthenticateAsync(configuration, clientSecret, cancellationToken);
                page = await ReadPageAsync();
            }
            if (page.ResponseCode != 0)
                throw new PdmRuleException($"U9C分类 {category.Code} 全量查询失败（ResCode={page.ResponseCode}）：{page.ResponseMessage ?? "未返回错误说明"}。");
            if (page.TotalCount is { } total)
            {
                if (expectedCount.HasValue && expectedCount != total)
                    throw new PdmRuleException($"U9C分类 {category.Code} 在分页期间数量发生变化，请重新对账。");
                expectedCount = total;
            }
            if (page.Codes.Count == 0)
            {
                if (expectedCount.HasValue && expectedCount != seenCodes.Count)
                    throw new PdmRuleException($"U9C分类 {category.Code} 应有 {expectedCount} 条，实际取得 {seenCodes.Count} 个料号，结果不完整，请重新对账。");
                break;
            }
            if (seenCodes.Count + page.Codes.Count > MaximumReferenceRows)
                throw new PdmRuleException($"U9C分类 {category.Code} 超过最大安全分页范围，已停止本次同步。");

            var pageCodes = page.Codes.Select(code => code.Trim()).ToArray();
            if (pageCodes.Any(code => code.Length == 0 || !seenCodes.Add(code)))
                throw new PdmRuleException($"U9C分类 {category.Code} 第 {pageIndex + 1} 页存在空白或重复料号，无法确认分页完整性，请重新对账。");

            discovered += pageCodes.Length;
            foreach (var code in pageCodes)
                if (TryParseSequence(code, category, out var sequence)) maximumSequence = Math.Max(maximumSequence, sequence);

            var existingByCode = (await materials.FindMaterialsByCodesAsync(pageCodes, cancellationToken))
                .ToDictionary(item => item.MaterialCode, StringComparer.OrdinalIgnoreCase);
            foreach (var codeBatch in pageCodes.Chunk(settings.DetailBatchSize))
            {
                var detailResult = await QueryDetailsAsync(
                    configuration, token, clientSecret, category.Code, codeBatch, cancellationToken);
                token = detailResult.Token;
                var details = detailResult.Items;
                // 库存规划是U9C只读属性，独立于料品主控权；缺失字段不覆盖上次成功结果。
                var stockPlans = details.Where(item => item.StockPlan is { SafetyStockQuantity: not null, IsEffective: not null } plan
                        && string.Equals(plan.OrganizationCode, configuration.OrganizationCode, StringComparison.OrdinalIgnoreCase)
                        && !string.IsNullOrWhiteSpace(item.U9ItemCode))
                    .Select(item => new MaterialStockPlan(configuration.EnterpriseCode, configuration.OrganizationCode, item.U9ItemCode!.Trim(),
                        item.StockPlan!.SafetyStockQuantity!.Value, item.StockPlan.ReorderQuantity, item.StockPlan.IsEffective!.Value,
                        item.StockPlan.UnitCode, item.StockPlan.UnitName, timeProvider.GetUtcNow())).ToArray();
                await materials.SaveStockPlansAsync(stockPlans, cancellationToken);
                var detailsByCode = details
                    .Where(item => !string.IsNullOrWhiteSpace(item.U9ItemCode))
                    .GroupBy(item => item.U9ItemCode!.Trim(), StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);

                foreach (var code in codeBatch)
                {
                    if (!detailsByCode.TryGetValue(code, out var item))
                    {
                        skipped++;
                        continue;
                    }
                    if (!string.Equals(item.U9CategoryCode, category.Code, StringComparison.OrdinalIgnoreCase)
                        || string.IsNullOrWhiteSpace(item.U9UnitCode))
                    {
                        skipped++;
                        continue;
                    }
                    existingByCode.TryGetValue(code, out var existing);
                    var saved = await materials.UpsertU9MaterialAsync(Incoming(item, category, actor), cancellationToken);
                    if (saved.U9ReconciliationMessage is not null) conflicts++;
                    if (existing is null) created++;
                    else refreshed++;
                }
            }
        }

        if (maximumSequence > category.CurrentSequence)
            await materials.AdvanceCategoryCounterAsync(category, maximumSequence, cancellationToken);
        // 参照列表可能漏料；逐号补充对账，不反向修改PLM研发资料或启停状态。
        var unobserved = (await materials.ListUnobservedU9MaterialsAsync(category.Code, categorySyncStartedAt, cancellationToken))
            .Where(item => !seenCodes.Contains(item.MaterialCode)).Select(item => item.MaterialCode).ToArray();
        foreach (var batch in unobserved.Chunk(settings.DetailBatchSize))
        {
            var verification = await QueryDetailsAsync(configuration, token, clientSecret, category.Code, batch, cancellationToken);
            token = verification.Token;
            foreach (var item in verification.Items.Where(item => !string.IsNullOrWhiteSpace(item.U9ItemCode)))
            {
                if (!string.Equals(item.U9CategoryCode, category.Code, StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(item.U9UnitCode)) continue;
                var saved = await materials.UpsertU9MaterialAsync(Incoming(item, category, actor), cancellationToken);
                seenCodes.Add(item.U9ItemCode!.Trim());
                refreshed++;
                if (saved.U9ReconciliationMessage is not null) conflicts++;
            }
        }
        await materials.MarkU9MaterialsObservedAsync(
            category.Code, seenCodes, categorySyncStartedAt, cancellationToken);
        var missing = await materials.RecordMissingU9MaterialsAsync(
            category.Code, categorySyncStartedAt, actor, timeProvider.GetUtcNow(), cancellationToken);
        return new(category.Code, category.Name, discovered, created, refreshed, skipped, maximumSequence, true, null,
            0, conflicts + missing, referencePageSize, settings.DetailBatchSize, seenCodes.Count,
            configuration.EnterpriseCode, configuration.OrganizationCode);
    }

    private PdmMaterial Incoming(U9ItemReference item, MaterialCategory category, string actor)
        => FromU9(item, category, actor, timeProvider.GetUtcNow());

    internal static PdmMaterial FromU9(U9ItemReference item, MaterialCategory category, string actor, DateTimeOffset at)
    {
        var code = item.U9ItemCode!.Trim();
        var weight = item.U9Weight is > 0 ? item.U9Weight : null;
        return new PdmMaterial(Guid.NewGuid(), code, (item.U9ItemName ?? code).Trim(), category.PdmKind!.Value,
            ResolveSupplyMode(item.U9ItemFormAttribute, category.DefaultSupplyMode), U9UnitCatalog.NormalizeInbound(item.U9UnitCode!),
            Clean(item.U9Specification), Clean(item.U9Material), Clean(item.U9Description), Clean(item.U9Brand), Clean(item.U9SurfaceTreatment),
            weight, weight is null ? null : Clean(item.U9WeightUnitCode), null, MaterialApprovalStatus.Approved, actor, at,
            category.Code, item.U9ItemId, code, MaterialSyncStatus.Succeeded, actor, at, actor, at, 1, category.Code,
            IsArchived: U9MaterialContract.EffectiveState(item) == false, U9SyncConfirmed: true, SourceSystem: MaterialDataSource.U9C,
            MasterOwner: MaterialMasterOwner.Pdm, LastU9SyncedAt: at, PurchaseLink: Clean(item.U9PurchaseLink))
        { U9IsEffective = U9MaterialContract.EffectiveState(item) };
    }

    private async Task<(IReadOnlyList<U9ItemReference> Items, string Token)> QueryDetailsAsync(
        U9MaterialIntegrationConfiguration configuration,
        string token,
        string clientSecret,
        string categoryCode,
        IReadOnlyList<string> materialCodes,
        CancellationToken cancellationToken)
    {
        var correlationId = $"pdm-u9-full-{categoryCode}-{Guid.NewGuid():N}";
        U9ItemQueryResult batch;
        try
        {
            batch = await QueryItemsWithTokenRefreshAsync(
                U9MaterialPayloadFactory.QueryPayload(materialCodes, correlationId));
        }
        catch (Exception exception) when (exception is not OperationCanceledException && materialCodes.Count > 1)
        {
            batch = new U9ItemQueryResult(-1, exception.Message, []);
        }
        if (batch.ResponseCode == ExpiredTokenResponseCode)
            throw new PdmRuleException($"U9C分类 {categoryCode} 料品明细续期后仍提示令牌过期，请检查应用授权后重新对账。");

        // 批量响应可能只缺少个别料号。保留已返回的资料，只为缺项逐号补查，
        // 不让接口额外返回的其它料号混入本分类的库存、补查结果或统计。
        var outstanding = materialCodes.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var items = new List<U9ItemReference>(materialCodes.Count);
        if (batch.ResponseCode == 0)
        {
            foreach (var item in batch.Items)
                if (item.U9ItemCode is { } code && outstanding.Remove(code.Trim())) items.Add(item);
        }
        foreach (var code in materialCodes)
        {
            if (!outstanding.Contains(code)) continue;
            var detail = await QueryItemsWithTokenRefreshAsync(
                U9MaterialPayloadFactory.QueryPayload(code, correlationId));
            if (detail.ResponseCode != 0)
                throw new PdmRuleException($"U9C料品 {code} 查询失败（ResCode={detail.ResponseCode}）：{detail.ResponseMessage ?? "未返回错误说明"}。");
            var item = detail.Items.FirstOrDefault(value => string.Equals(value.U9ItemCode?.Trim(), code, StringComparison.OrdinalIgnoreCase));
            if (item is not null) items.Add(item);
        }
        return (items, token);

        async Task<U9ItemQueryResult> QueryItemsWithTokenRefreshAsync(string payload)
        {
            var result = await client.QueryItemsAsync(
                configuration.BaseUrl, configuration.ItemQueryPath, token, payload, cancellationToken);
            if (result.ResponseCode != ExpiredTokenResponseCode) return result;

            token = await AuthenticateAsync(configuration, clientSecret, cancellationToken);
            return await client.QueryItemsAsync(
                configuration.BaseUrl, configuration.ItemQueryPath, token, payload, cancellationToken);
        }
    }

    private async Task<string> AuthenticateAsync(
        U9MaterialIntegrationConfiguration configuration,
        string clientSecret,
        CancellationToken cancellationToken)
    {
        var authentication = await client.AuthenticateAsync(new(
            configuration.BaseUrl,
            configuration.EnterpriseCode,
            configuration.OrganizationCode,
            configuration.UserCode,
            configuration.ClientId,
            clientSecret), cancellationToken);
        return authentication.Token;
    }

    private async Task<U9MaterialIntegrationConfiguration> RequireConfigurationAsync(CancellationToken cancellationToken)
    {
        var configuration = await materials.GetIntegrationConfigurationAsync(cancellationToken);
        if (!string.Equals(configuration.ItemQueryPath, U9MaterialContract.QueryPath, StringComparison.OrdinalIgnoreCase))
            throw new PdmRuleException("U9C料品Query路径与已冻结的官方合同不一致。");
        if (string.IsNullOrWhiteSpace(configuration.ClientSecretCiphertext))
            throw new PdmRuleException("U9C应用密钥尚未配置。");
        return configuration;
    }

    private U9MaterialFullSyncRun Aggregate(
        U9MaterialFullSyncRun run,
        IReadOnlyList<U9MaterialFullSyncCategoryResult> results,
        bool completed)
    {
        var failed = results.Count(result => !result.Succeeded);
        var status = completed
            ? failed == 0
                ? U9MaterialFullSyncStatus.Succeeded
                : failed == results.Count
                    ? U9MaterialFullSyncStatus.Failed
                    : U9MaterialFullSyncStatus.PartiallySucceeded
            : U9MaterialFullSyncStatus.Running;
        return run with
        {
            Status = status,
            CategoryResults = results.ToArray(),
            CompletedCategoryCount = results.Count,
            DiscoveredCount = results.Sum(result => result.DiscoveredCount),
            CreatedCount = results.Sum(result => result.CreatedCount),
            RefreshedCount = results.Sum(result => result.RefreshedCount),
            SkippedCount = results.Sum(result => result.SkippedCount),
            FailedCategoryCount = failed,
            LastError = results.LastOrDefault(result => !result.Succeeded)?.Error,
            CompletedAt = completed ? timeProvider.GetUtcNow() : null
        };
    }

    private static bool TryParseSequence(string materialCode, MaterialCategory category, out long sequence)
    {
        sequence = 0;
        if (!materialCode.StartsWith(category.NumberPrefix, StringComparison.OrdinalIgnoreCase)
            || materialCode.Length != category.NumberPrefix.Length + category.SequenceLength) return false;
        var suffix = materialCode[category.NumberPrefix.Length..];
        return suffix.All(char.IsDigit) && long.TryParse(suffix, out sequence);
    }

    private static MaterialSupplyMode ResolveSupplyMode(int? u9ItemFormAttribute, MaterialSupplyMode fallback) =>
        u9ItemFormAttribute switch
        {
            9 => MaterialSupplyMode.Purchase,
            2 => MaterialSupplyMode.Manufacture,
            _ => fallback
        };

    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
