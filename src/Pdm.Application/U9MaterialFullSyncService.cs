using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

public sealed record U9MaterialSyncCategoryOption(
    string Code, string Name, string? ParentCode, bool AllowCreate, bool IsVisible, bool IsActive, string? PdmKind,
    bool Selectable, bool Selected, int? U9Count, int PlmCount, int? DifferenceCount, DateTimeOffset? CheckedAt);

public sealed record U9MaterialCodeSyncRow(string MaterialCode, string Status, string? CategoryCode, string? Message);

public sealed class U9MaterialSyncTuning
{
    public int IdleMinutes { get; init; } = 15;
    public int FullIntervalHours { get; init; } = 168;
    public int ProgressSeconds { get; init; } = 3;
    public int DetailConcurrency { get; init; } = 3;
}

public sealed class U9MaterialFullSyncService(
    IMaterialRepository materials,
    IPdmRepository repository,
    IU9SecretProtector secretProtector,
    IU9OpenApiClient client,
    TimeProvider timeProvider,
    U9MaterialSyncTuning? tuning = null,
    IU9SyncPolicyStore? policies = null)
{
    private readonly U9MaterialSyncTuning options = tuning ?? new();
    private const int FallbackReferencePageSize = 200;
    private const int MaximumReferenceRows = 1_000_000;
    private const int ExpiredTokenResponseCode = 402;

    public Task<U9MaterialFullSyncRun?> GetLatestRunAsync(CancellationToken cancellationToken) =>
        materials.GetLatestU9MaterialFullSyncRunAsync(cancellationToken);

    public async Task<(U9MaterialFullSyncRun Run, IReadOnlyList<U9MaterialDifference> Rows)> GetDifferencesAsync(
        Guid runId, CancellationToken ct)
    {
        var run = await GetLatestRunAsync(ct);
        if (run?.Id != runId || run.CompletedAt == null)
            throw new PdmConflictException("本轮对账尚未结束或记录已变化，请刷新后再导出。");
        var categories = await ListAllCategoriesAsync(ct);
        var selected = ResolveScope(await materials.GetU9MaterialFullSyncSettingsAsync(ct), categories).CategoryCodes!;
        var scope = categories.Where(c => selected.Contains(c.Code, StringComparer.OrdinalIgnoreCase)).ToArray();
        var config = await materials.GetIntegrationConfigurationAsync(ct);
        if (run.Progress?.Scope != ScopeKey(config, scope))
            throw new PdmConflictException("接口、组织或分类范围已变化，或该轮使用旧版对账。请先重新对账。");
        var rows = await materials.ListU9DifferencesAsync(selected, runId, ct);
        if ((await GetLatestRunAsync(ct))?.Id != runId)
            throw new PdmConflictException("已有新的对账任务，请刷新后重试。");
        return (run, rows);
    }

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
            throw new PdmRuleException("同步范围包含不存在、已停用或已隐藏的分类，请刷新后重新选择。");
        return settings with { CategoryCodes = codes };
    }

    public static void RequireScope(U9MaterialFullSyncSettings settings)
    {
        if (settings.CategoryCodes is not { Count: > 0 })
            throw new PdmRuleException("请先选择至少一个可同步的分类并保存同步范围。");
    }

    public async Task<IReadOnlyList<U9MaterialCodeSyncRow>> SynchronizeCodesAsync(
        IReadOnlyList<string>? requestedCodes, string actor, CancellationToken cancellationToken)
    {
        var codes = (requestedCodes ?? []).Select(code => code?.Trim() ?? "")
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (codes.Length is < 1 or > U9MaterialFullSyncSettings.MaximumDetailBatchSize
            || codes.Any(code => code.Length is < 1 or > 160 || code.Any(char.IsControl)))
            throw new PdmRuleException($"请输入 1 至 {U9MaterialFullSyncSettings.MaximumDetailBatchSize} 个有效料号。");

        var categories = (await ListAllCategoriesAsync(cancellationToken))
            .ToDictionary(category => category.Code, StringComparer.OrdinalIgnoreCase);
        var settings = await materials.GetU9MaterialFullSyncSettingsAsync(cancellationToken);
        var configuration = await RequireConfigurationAsync(cancellationToken);
        var clientSecret = secretProtector.Unprotect(configuration.ClientSecretCiphertext);
        var token = await AuthenticateAsync(configuration, clientSecret, cancellationToken);
        var results = new List<U9MaterialCodeSyncRow>(codes.Length);
        var counters = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        foreach (var batch in codes.Chunk(settings.DetailBatchSize))
        {
            var lookup = await QueryDetailsAsync(configuration, token, clientSecret, "指定料号", batch, cancellationToken);
            token = lookup.Token;
            var byCode = lookup.Items.ToDictionary(item => item.U9ItemCode!.Trim(), StringComparer.OrdinalIgnoreCase);
            foreach (var code in batch)
            {
                if (!byCode.TryGetValue(code, out var item))
                {
                    results.Add(new(code, "Skipped", null, "U9C 未返回唯一匹配的料品。"));
                    continue;
                }
                var categoryCode = Clean(item.U9CategoryCode);
                if (categoryCode is null || categoryCode.Length > 20 || string.IsNullOrWhiteSpace(item.U9UnitCode))
                {
                    results.Add(new(code, "Skipped", categoryCode, "U9C 未返回有效的分类或计量单位，请核对后重试。"));
                    continue;
                }
                var category = categories.GetValueOrDefault(categoryCode);
                var incoming = FromU9(item, category, actor, timeProvider.GetUtcNow());
                var saved = await materials.UpsertU9MaterialAsync(incoming, cancellationToken);
                results.Add(new(code, saved.Id == incoming.Id ? "Imported" : "Reconciled",
                    categoryCode, saved.U9ReconciliationMessage));
                if (category is not null && TryParseSequence(code, category, out var sequence) && sequence > category.CurrentSequence)
                    counters[category.Code] = Math.Max(counters.GetValueOrDefault(category.Code), sequence);
            }
        }
        foreach (var (categoryCode, sequence) in counters)
            await materials.AdvanceCategoryCounterAsync(categories[categoryCode], sequence, cancellationToken);

        await repository.AppendAuditAsync(new AuditEntry(Guid.NewGuid(), timeProvider.GetUtcNow(), actor,
            "u9.material.sync-codes", nameof(PdmMaterial), "u9c",
            $"按料号同步：{string.Join("、", codes)}。新建 {results.Count(row => row.Status == "Imported")}，"
            + $"已对账 {results.Count(row => row.Status == "Reconciled")}，跳过 {results.Count(row => row.Status == "Skipped")}。"), cancellationToken);
        return results;
    }

    public async Task<U9MaterialFullSyncRun> SynchronizeAsync(
        string actor, string triggerKind, CancellationToken cancellationToken, U9MaterialFullSyncSettings? settings = null)
    {
        // 先读分类再取设置，避免首次维护分类时混用未冻结的旧设置和修改后的开放创建标记。
        MaterialCategory[] allCategories;
        using (U9SyncTrace.Stage("读取配置"))
        {
            allCategories = await ListAllCategoriesAsync(cancellationToken);
            settings ??= await materials.GetU9MaterialFullSyncSettingsAsync(cancellationToken);
        }
        settings = ResolveScope(settings, allCategories);
        RequireScope(settings);
        var selected = settings.CategoryCodes!.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var categories = allCategories.Where(category => selected.Contains(category.Code)).ToArray();
        var previous = await GetLatestRunAsync(cancellationToken);
        var timing = policies is null ? null : await policies.ReadAsync("materials", null, cancellationToken);
        using var requestTimeout = new U9SyncRequestTimeout(timing);
        var idleLimit = TimeSpan.FromMinutes(Math.Clamp(timing?.TimeoutMinutes ?? options.IdleMinutes, 1, 1440));
        using var idle = new CancellationTokenSource(idleLimit, timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, idle.Token);
        cancellationToken = linked.Token;
        var startedAt = timeProvider.GetUtcNow();
        var run = new U9MaterialFullSyncRun(
            Guid.NewGuid(), triggerKind.Trim(), U9MaterialFullSyncStatus.Running,
            categories.Select(category => category.Code).ToArray(), [], categories.Length,
            0, 0, 0, 0, 0, 0, null, startedAt, null);
        var lastSaved = DateTimeOffset.MinValue;
        async Task Report(string? category, string stage, int processed, int? total, int reused, long? eta)
        {
            var progress = run.Progress!;
            var now = timeProvider.GetUtcNow();
            run = run with { Progress = progress with
            {
                CategoryCode = category, Stage = stage, Processed = processed, Total = total,
                Reused = reused, UpdatedAt = now, RemainingSeconds = eta
            }};
            cancellationToken.ThrowIfCancellationRequested();
            idle.CancelAfter(idleLimit);
            if (category == progress.CategoryCode && stage == progress.Stage
                && now - lastSaved < TimeSpan.FromSeconds(timing?.ProgressSeconds ?? Math.Clamp(options.ProgressSeconds, 1, 30))) return;
            await materials.SaveU9MaterialFullSyncRunAsync(run, cancellationToken);
            lastSaved = now;
        }

        try
        {
            var configuration = await RequireConfigurationAsync(cancellationToken);
            var scope = ScopeKey(configuration, categories);
            var prior = previous?.Progress?.Scope == scope ? previous.Progress : null;
            var unfinished = previous != null && (previous.Status != U9MaterialFullSyncStatus.Succeeded || previous.SkippedCount > 0);
            var full = triggerKind != "Scheduled" || unfinished && prior?.IsFull == true || prior?.LastFullAt is not { } lastFull
                || startedAt - lastFull >= TimeSpan.FromHours(timing?.FullCheckHours ?? Math.Clamp(options.FullIntervalHours, 1, 8760));
            var resume = (timing?.Resume ?? true) && unfinished && prior != null && prior.IsFull == full;
            var progress = new U9MaterialSyncProgress(scope, resume ? prior!.CycleId : Guid.NewGuid(),
                full, resume, prior?.LastFullAt, null, "准备对账", 0, null, 0, startedAt);
            if (unfinished && previous != null)
            {
                var done = previous.CategoryResults.Where(x => x.Succeeded && x.SkippedCount == 0)
                    .Select(x => x.CategoryCode).ToHashSet(StringComparer.OrdinalIgnoreCase);
                categories = categories.OrderBy(c => done.Contains(c.Code) ? 2 : c.Code == prior?.CategoryCode ? 0 : 1).ToArray();
            }
            run = run with { Progress = progress, CategoryCodes = categories.Select(c => c.Code).ToArray() };
            await materials.SaveU9MaterialFullSyncRunAsync(run, cancellationToken);
            var clientSecret = secretProtector.Unprotect(configuration.ClientSecretCiphertext);
            var results = new List<U9MaterialFullSyncCategoryResult>(categories.Length);
            var verifiedMissing = new List<U9MissingCheck>();
            foreach (var category in categories)
            {
                await Report(category.Code, "读取料号", 0, null, 0, null);
                U9MaterialFullSyncCategoryResult result;
                try
                {
                    var token = await AuthenticateAsync(configuration, clientSecret, cancellationToken);
                    result = await SynchronizeCategoryAsync(
                        configuration, token, clientSecret, category, actor, settings, run.Id, progress, Report, verifiedMissing, cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception exception)
                {
                    System.Diagnostics.Trace.TraceError("U9C material {0} {1}: {2}", run.Id, category.Code, exception);
                    result = new(category.Code, category.Name, run.Progress!.Total ?? 0, 0, 0, 0, category.CurrentSequence,
                        false, $"{category.Code} {run.Progress.Stage}已处理 {run.Progress.Processed} 条。{FailureReason(exception)}");
                }
                results.Add(result);
                run = Aggregate(run, results, completed: false);
                await materials.SaveU9MaterialFullSyncRunAsync(run, cancellationToken);
            }

            await Report(null, "核对库存规划", 0, null, 0, null);
            var stockPlanToken = await AuthenticateAsync(configuration, clientSecret, cancellationToken);
            using (U9SyncTrace.Stage("核对库存规划"))
            {
            var priorStockPlans = await materials.ListStockedMaterialPlansAsync(configuration.EnterpriseCode, configuration.OrganizationCode, cancellationToken);
            var stockPlans = await client.QueryStockPlansAsync(configuration.BaseUrl, stockPlanToken,
                configuration.EnterpriseCode, configuration.OrganizationCode, timeProvider.GetUtcNow(), cancellationToken);
            if (stockPlans is not null)
            {
                await materials.SaveStockPlansAsync(stockPlans, cancellationToken);
                await Report(null, "核对库存规划", stockPlans.Count, null, 0, null);
                var observed = stockPlans.Select(plan => plan.MaterialCode).ToHashSet(StringComparer.OrdinalIgnoreCase);
                foreach (var missingCodes in priorStockPlans.Select(plan => plan.MaterialCode).Where(code => !observed.Contains(code)).Chunk(200))
                {
                    // 从非零列表消失不等于清零；回查到完整资料才取消标识，缺失/失败保留原值。
                    var clearedPlans = await client.QueryStockPlansAsync(configuration.BaseUrl, stockPlanToken,
                        configuration.EnterpriseCode, configuration.OrganizationCode, timeProvider.GetUtcNow(), cancellationToken, missingCodes);
                    if (clearedPlans is not null) await materials.SaveStockPlansAsync(clearedPlans, cancellationToken);
                    await Report(null, "核对库存规划", run.Progress!.Processed + missingCodes.Length, null, 0, null);
                }
            }
            }
            // Finalization may still roll back. Retain the previous full-run timestamp in the failure path.
            var final = Aggregate(run, results, completed: true);
            var complete = final.Status == U9MaterialFullSyncStatus.Succeeded && final.SkippedCount == 0;
            final = final with { Progress = progress with
            {
                LastFullAt = complete && full ? final.CompletedAt : progress.LastFullAt,
                Stage = complete ? "对账完成" : "部分资料待核对", UpdatedAt = final.CompletedAt!.Value,
                Processed = final.DiscoveredCount, Reused = results.Sum(r => r.ReusedCount)
            }};
            // Persist verified absences only alongside the successful final run, never during an incomplete cycle.
            using (U9SyncTrace.Stage("提交对账结果"))
                run = await materials.SaveU9MaterialFullSyncRunAsync(final, cancellationToken, complete ? verifiedMissing : null);
            U9SyncTrace.Count("提交对账结果", final.DiscoveredCount);
            if (complete) U9SyncTrace.MarkCommitted();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await materials.SaveU9MaterialFullSyncRunAsync(run with
            {
                Status = U9MaterialFullSyncStatus.Interrupted,
                LastError = idle.IsCancellationRequested
                    ? $"连续 {idleLimit.TotalMinutes} 分钟无进展，已暂停。下一轮将核对已提交批次并续传。"
                    : "服务停止或任务中断。下一轮将核对已提交批次并续传。",
                CompletedAt = timeProvider.GetUtcNow()
            }, CancellationToken.None);
            throw;
        }
        catch (Exception exception)
        {
            run = run with
            {
                Status = U9MaterialFullSyncStatus.Failed,
                LastError = FailureReason(exception),
                CompletedAt = timeProvider.GetUtcNow()
            };
            await materials.SaveU9MaterialFullSyncRunAsync(run, CancellationToken.None);
            throw;
        }
        await repository.AppendAuditAsync(new AuditEntry(
            Guid.NewGuid(), run.CompletedAt!.Value, actor, "u9.material.full-sync", nameof(U9MaterialFullSyncRun), run.Id.ToString(),
            $"U9C料品{(run.Progress!.IsFull ? "全量" : "增量")}对账，复用{run.Progress.Reused}条，分类{run.CategoryCount}，完成{run.CompletedCategoryCount}，失败{run.FailedCategoryCount}；" +
            $"发现{run.DiscoveredCount}，新建{run.CreatedCount}，刷新{run.RefreshedCount}，停用{run.CategoryResults.Sum(item => item.InactivatedCount)}，" +
            $"冲突{run.CategoryResults.Sum(item => item.ConflictCount)}，跳过{run.SkippedCount}；未执行U9C写入。"), CancellationToken.None);
        return run;
    }

    // Version the matching rules, independent of paging, counters, refresh interval or display order.
    private static string ScopeKey(U9MaterialIntegrationConfiguration config, MaterialCategory[] categories)
    {
        var bytes = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new
        {
            Rules = 1, config.BaseUrl, config.EnterpriseCode, config.OrganizationCode, config.UserCode,
            config.ClientId, config.UpdatedAt, config.ItemQueryPath,
            Categories = categories.OrderBy(c => c.Code, StringComparer.Ordinal).Select(c => new
            {
                c.Code, c.PdmKind, c.U9CategoryId, c.DefaultSupplyMode, c.NumberPrefix, c.SequenceLength
            })
        });
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes));
    }

    private static PdmRuleException QueryFailure(string target, int code, string? message)
    {
        System.Diagnostics.Trace.TraceError("U9C {0} ResCode={1}: {2}", target, code, message);
        return new PdmRuleException($"U9C {target}查询失败（返回码 {code}），请检查接口配置和查询权限后重试。");
    }

    private static string FailureReason(Exception error) => error switch
    {
        PdmRuleException => error.Message,
        TimeoutException or OperationCanceledException => "请求超时，请检查接口响应后重试。",
        HttpRequestException => "无法访问 U9C，请检查服务连接和接口配置。",
        System.Data.Common.DbException { InnerException: TimeoutException } => "连接或访问 PLM 数据库超时，请检查数据库负载后重试。",
        System.Data.Common.DbException => "读写 PLM 对账数据失败，请查看服务日志后重试。",
        _ => "对账失败，请查看服务日志后重试。"
    };

    private async Task<U9MaterialFullSyncCategoryResult> SynchronizeCategoryAsync(
        U9MaterialIntegrationConfiguration configuration,
        string token,
        string clientSecret,
        MaterialCategory category,
        string actor,
        U9MaterialFullSyncSettings settings,
        Guid runId, U9MaterialSyncProgress progress,
        Func<string?, string, int, int?, int, long?, Task> report,
        List<U9MissingCheck> verifiedMissing,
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
        var versions = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var referencePageSize = settings.ReferencePageSize;
        int? expectedCount = null;

        // 按组织与主分类顺序读取到空页，避免参照接口返回其它组织的料号。
        for (var pageIndex = 0; ; pageIndex++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            async Task<U9MaterialCodePage> ReadPageAsync()
            {
                using var trace = U9SyncTrace.Stage("读取料号清单");
                U9SyncTrace.Count("读取料号清单", requests: 1);
                var result = await client.QueryCategoryMaterialCodesAsync(configuration.BaseUrl, token, configuration.OrganizationCode,
                    category.Code, pageIndex, referencePageSize, cancellationToken);
                U9SyncTrace.Count("读取料号清单", result.Codes.Count);
                return result;
            }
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
                throw QueryFailure($"分类 {category.Code} 清单", page.ResponseCode, page.ResponseMessage);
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

            foreach (var code in pageCodes)
                if (page.Versions?.GetValueOrDefault(code) is { Length: > 0 and <= 190 } stamp)
                    versions.Add(code, stamp);
            await report(category.Code, "读取料号", discovered, expectedCount, 0, null);
        }

        // Re-read the entire live list on resume. Never use an offset from a different catalog snapshot.
        var markers = (progress.Resuming || !progress.IsFull) && versions.Count != 0
            ? (await materials.ListU9SyncMarkersAsync(category.Code, progress.Scope,
                progress.IsFull ? progress.CycleId : null, cancellationToken))
                .ToDictionary(m => m.Code, StringComparer.OrdinalIgnoreCase)
            : null;
        var pending = new List<string>();
        var unresolved = new List<string>();
        foreach (var code in seenCodes)
        {
            if (markers?.GetValueOrDefault(code) is { } marker && marker.Version == versions.GetValueOrDefault(code))
            {
                if (marker.Conflict) conflicts++;
            }
            else pending.Add(code);
        }
        var reused = discovered - pending.Count;
        var started = timeProvider.GetTimestamp();
        var processed = 0;
        await report(category.Code, "核对明细", reused, discovered, reused, null);
        async Task SaveBatch(string[] codes, IReadOnlyList<U9ItemReference> items)
        {
            var details = items.ToDictionary(i => i.U9ItemCode!.Trim(), StringComparer.OrdinalIgnoreCase);
            var entries = new List<U9SyncEntry>(codes.Length);
            var plans = new List<MaterialStockPlan>();
            foreach (var code in codes)
            {
                var item = details.GetValueOrDefault(code);
                string? issue = item == null ? "U9C 未返回唯一明细"
                    : !string.Equals(item.U9CategoryCode, category.Code, StringComparison.OrdinalIgnoreCase) ? "U9C 分类不一致"
                    : string.IsNullOrWhiteSpace(item.U9UnitCode) ? "U9C 计量单位缺失" : null;
                if (issue != null)
                {
                    unresolved.Add(code);
                    entries.Add(new(code, null, null, issue));
                    continue;
                }
                entries.Add(new(code, versions.GetValueOrDefault(code), Incoming(item!, category, actor), null));
                if (item!.StockPlan is { SafetyStockQuantity: not null, IsEffective: not null } plan
                    && string.Equals(plan.OrganizationCode, configuration.OrganizationCode, StringComparison.OrdinalIgnoreCase))
                    plans.Add(new(configuration.EnterpriseCode, configuration.OrganizationCode, code,
                        plan.SafetyStockQuantity.Value, plan.ReorderQuantity, plan.IsEffective.Value,
                        plan.UnitCode, plan.UnitName, timeProvider.GetUtcNow()));
            }
            using var trace = U9SyncTrace.Stage("提交料品批次");
            var saved = await materials.ApplyU9BatchAsync(new(category.Code, progress.Scope, progress.CycleId,
                runId, entries, plans), cancellationToken);
            U9SyncTrace.Count("提交料品批次", entries.Count);
            created += saved.Created;
            refreshed += saved.Updated;
            conflicts += saved.Conflicts;
        }

        // Bound independent read requests. Apply each batch in order, with one database transaction at a time.
        foreach (var wave in pending.Chunk(settings.DetailBatchSize).Chunk(Math.Clamp(options.DetailConcurrency, 1, 4)))
        {
            var readToken = token;
            (IReadOnlyList<U9ItemReference> Items, string Token)[] replies;
            using (U9SyncTrace.Stage("读取料品明细"))
                replies = await Task.WhenAll(wave.Select(codes =>
                    QueryDetailsAsync(configuration, readToken, clientSecret, category.Code, codes, cancellationToken)));
            U9SyncTrace.Count("读取料品明细", replies.Sum(reply => reply.Items.Count), wave.Length);
            for (var i = 0; i < wave.Length; i++)
            {
                if (replies[i].Token != readToken) token = replies[i].Token;
                await SaveBatch(wave[i], replies[i].Items);
                processed += wave[i].Length;
                var seconds = timeProvider.GetElapsedTime(started).TotalSeconds;
                var eta = (long)Math.Ceiling(seconds * (pending.Count - processed) / processed);
                await report(category.Code, "核对明细", processed + reused, discovered, reused, eta);
            }
        }

        if (maximumSequence > category.CurrentSequence)
            await materials.AdvanceCategoryCounterAsync(category, maximumSequence, cancellationToken);
        await report(category.Code, "复核未返回料号", 0, null, reused, null);
        var unobserved = (await materials.ListUnobservedU9CodesAsync(category.Code, categorySyncStartedAt, cancellationToken))
            .Where(code => !seenCodes.Contains(code)).ToArray();
        var absent = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var checkedCount = 0;
        foreach (var batch in unobserved.Chunk(settings.DetailBatchSize))
        {
            var verification = await QueryDetailsAsync(configuration, token, clientSecret, category.Code, batch,
                cancellationToken, verifyAbsence: true);
            token = verification.Token;
            var found = verification.Items.Select(i => i.U9ItemCode!.Trim()).ToArray();
            if (found.Length > 0)
            {
                await SaveBatch(found, verification.Items);
                foreach (var item in verification.Items)
                    if (string.Equals(item.U9CategoryCode, category.Code, StringComparison.OrdinalIgnoreCase))
                        seenCodes.Add(item.U9ItemCode!.Trim());
            }
            absent.UnionWith(batch.Except(found, StringComparer.OrdinalIgnoreCase));
            checkedCount += batch.Length;
            await report(category.Code, "复核未返回料号", checkedCount, unobserved.Length, reused, null);
        }
        skipped = unresolved.Count;
        if (skipped != 0)
            await materials.MarkU9MaterialsObservedAsync(category.Code, unresolved, categorySyncStartedAt, cancellationToken);
        // Do not infer absence from an incomplete read or from the age of a checkpoint.
        if (skipped == 0 && absent.Count != 0)
            verifiedMissing.Add(new(category.Code, categorySyncStartedAt, absent));
        return new(category.Code, category.Name, discovered, created, refreshed, skipped, maximumSequence, true, null,
            0, conflicts, referencePageSize, settings.DetailBatchSize, seenCodes.Count,
            configuration.EnterpriseCode, configuration.OrganizationCode, reused);
    }

    private PdmMaterial Incoming(U9ItemReference item, MaterialCategory category, string actor)
        => FromU9(item, category, actor, timeProvider.GetUtcNow());

    internal static PdmMaterial FromU9(U9ItemReference item, MaterialCategory? category, string actor, DateTimeOffset at)
    {
        var code = item.U9ItemCode!.Trim();
        var weight = item.U9Weight is > 0 ? item.U9Weight : null;
        return new PdmMaterial(Guid.NewGuid(), code, (item.U9ItemName ?? code).Trim(), category?.PdmKind ?? MaterialKind.Unclassified,
            ResolveSupplyMode(item.U9ItemFormAttribute, category?.DefaultSupplyMode ?? MaterialSupplyMode.Purchase), U9UnitCatalog.NormalizeInbound(item.U9UnitCode!),
            Clean(item.U9Specification), Clean(item.U9Material), Clean(item.U9Description), Clean(item.U9Brand), Clean(item.U9SurfaceTreatment),
            weight, weight is null ? null : Clean(item.U9WeightUnitCode), null, MaterialApprovalStatus.Approved, actor, at,
            category?.Code ?? Clean(item.U9CategoryCode), item.U9ItemId, code, MaterialSyncStatus.Succeeded, actor, at, actor, at, 1, category?.Code,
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
        CancellationToken cancellationToken, bool verifyAbsence = false)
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
            foreach (var group in batch.Items.Where(item => !string.IsNullOrWhiteSpace(item.U9ItemCode))
                .GroupBy(item => item.U9ItemCode!.Trim(), StringComparer.OrdinalIgnoreCase))
                if (group.Count() == 1 && outstanding.Remove(group.Key)) items.Add(group.First());
        }
        foreach (var code in materialCodes)
        {
            if (!outstanding.Contains(code)) continue;
            var detail = await QueryItemsWithTokenRefreshAsync(
                U9MaterialPayloadFactory.QueryPayload(code, correlationId));
            if (detail.ResponseCode != 0)
                throw QueryFailure($"料品 {code} ", detail.ResponseCode, detail.ResponseMessage);
            var matches = detail.Items.Where(value => string.Equals(value.U9ItemCode?.Trim(), code, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
            if (matches.Length == 1) items.Add(matches[0]);
            else if (verifyAbsence && (detail.Items.Count != 0 || batch.Items.Any(i =>
                string.Equals(i.U9ItemCode?.Trim(), code, StringComparison.OrdinalIgnoreCase))))
                throw new PdmRuleException($"U9C 料号 {code} 复核结果不唯一，未标记缺失。");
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
