using System.Collections.Concurrent;
using System.Text.Json.Serialization;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

public enum ProjectBomU9SyncState
{
    Empty,
    CreateRequired,
    AwaitingApproval,
    ModifyRequired,
    UpToDate,
    HistoricalReadOnly,
    ReviewRequired
}

public sealed record ProjectBomU9SyncPreview(
    Guid ProjectId,
    [property: JsonConverter(typeof(JsonStringEnumConverter))] ProjectBomHeaderKind Kind,
    string ItemCode,
    int ComponentCount,
    [property: JsonConverter(typeof(JsonStringEnumConverter))] ProjectBomU9SyncState State,
    U9BomWritePreview? WritePreview,
    string? Message = null);

public sealed record ProjectBomU9SyncExecution(
    ProjectBomU9SyncPreview Preview,
    U9BomWriteExecution Execution);

public enum ProjectBomU9AutomaticState
{
    WaitingForDependencies,
    AwaitingApproval,
    Empty,
    UpToDate,
    Created,
    Modified,
    HistoricalReadOnly
}

public sealed record ProjectBomU9AutomaticResult(
    Guid ProjectId,
    [property: JsonConverter(typeof(JsonStringEnumConverter))] ProjectBomHeaderKind Kind,
    [property: JsonConverter(typeof(JsonStringEnumConverter))] ProjectBomU9AutomaticState State,
    string? ItemCode,
    string Message,
    U9BomWriteExecution? Execution = null,
    U9ReleaseScope? SourceScope = null);

public sealed record U9ReleaseScope(Guid? BomVersionId, IReadOnlyList<Guid> ReleasePackageIds);

/// <summary>发布前提醒项：某个BOM子件发布后无法自动同步到U9C的原因。</summary>
public sealed record U9SyncBlocker(int Sequence, string Category, string MaterialCode, string Name, string Reason,
    Guid? ReleasePackageId = null, Guid? BomItemId = null, string? Kind = null);

public sealed partial class ProjectBomU9SyncService(
    IPdmRepository repository,
    IMaterialRepository materials,
    U9BomWriteService u9BomWriteService,
    TimeProvider timeProvider,
    IReleaseDeliveryObserver? releaseDeliveryObserver = null,
    IBomU9AutomationRetryStore? retryStore = null,
    IReleaseDeliveryStore? deliveryStore = null,
    U9RuntimePolicy? u9Policy = null,
    HistoricalBomProtectionService? historyProtection = null)
{
    internal static readonly ConcurrentDictionary<(Guid ProjectId, ProjectBomHeaderKind Kind), SemaphoreSlim> AutomationLocks = new();
    private sealed record CommandBuild(U9BomWriteCommand Command, bool ComponentsApproved, U9ReleaseScope? SourceScope);
    private sealed record HistoricalWindow(DateTimeOffset FirstPublishedAt, IReadOnlySet<Guid> Packages, IReadOnlyList<ReleasePackage> History);
    private sealed class WaitingForBomException(string message, U9ReleaseScope? scope) : PdmRuleException(message)
    {
        public U9ReleaseScope? SourceScope { get; } = scope;
    }
    private sealed record ApprovedComponents(bool Approved, IReadOnlyList<U9BomComponentCommand> Components, U9ReleaseScope? SourceScope = null,
        IReadOnlyList<U9BomIdentity>? Identities = null, HashSet<string>? Historical = null);

    public async Task<ProjectBomU9SyncPreview> PreviewAsync(
        Guid projectId,
        ProjectBomHeaderKind kind,
        string actor,
        UserRole role,
        CancellationToken cancellationToken)
    {
        await DemandAccessAsync(projectId, kind, actor, role, cancellationToken);
        var historicalCode = await HistoricalCodeAsync(projectId, kind, cancellationToken);
        var window = historicalCode is null ? null : await HistoricalWindowAsync(projectId, kind, cancellationToken);
        if (historicalCode is not null && window is null)
            return new(projectId, kind, historicalCode, 0, ProjectBomU9SyncState.HistoricalReadOnly, null, HistoricalBomProtectionService.ReadOnlyMessage);
        var build = await BuildSyncCommandAsync(projectId, kind, cancellationToken, manual: true, window);
        var command = build.Command;
        U9BomWritePreview preview;
        try
        {
            preview = await u9BomWriteService.PreviewUpsertAsync(command, cancellationToken);
        }
        catch (U9BomReviewRequiredException error) when (command.Session?.Pending is not null)
        {
            return new(projectId, kind, command.ItemCode, command.Components.Count,
                ProjectBomU9SyncState.ReviewRequired, null, error.Message);
        }
        // A manual preview is not evidence that the background worker is queued or that the write succeeded.
        if (command.Session?.Pending is { } pending)
            return new(projectId, kind, command.ItemCode, command.Components.Count,
                ProjectBomU9SyncState.ReviewRequired, preview, pending.ReviewMessage);
        if (!build.ComponentsApproved)
            return preview.Operation == U9BomWriteOperation.Create
                ? new(projectId, kind, command.ItemCode, 0, ProjectBomU9SyncState.CreateRequired, preview)
                : new(projectId, kind, command.ItemCode, 0, ProjectBomU9SyncState.AwaitingApproval, null);
        var state = preview.Operation == U9BomWriteOperation.Create
            ? ProjectBomU9SyncState.CreateRequired
            : preview.AddedComponentCount + preview.ModifiedComponentCount + preview.DeletedComponentCount == 0
                ? ProjectBomU9SyncState.UpToDate
                : ProjectBomU9SyncState.ModifyRequired;
        return new(projectId, kind, command.ItemCode, command.Components.Count, state, preview);
    }

    public async Task<ProjectBomU9SyncExecution> ExecuteAsync(
        Guid projectId,
        ProjectBomHeaderKind kind,
        string requestSha256,
        string confirmation,
        string actor,
        UserRole role,
        CancellationToken cancellationToken)
    {
        await DemandAccessAsync(projectId, kind, actor, role, cancellationToken);
        var gate = AutomationLocks.GetOrAdd((projectId, kind), _ => new SemaphoreSlim(1, 1));
        if (u9Policy?.ReadOnly == true) throw new PdmRuleException(U9RuntimePolicy.PausedMessage);
        await gate.WaitAsync(cancellationToken);
        try
        {
            return await ExecuteLockedAsync(projectId, kind, requestSha256, confirmation, actor, cancellationToken);
        }
        finally { gate.Release(); }
    }

    private async Task<ProjectBomU9SyncExecution> ExecuteLockedAsync(Guid projectId, ProjectBomHeaderKind kind,
        string requestSha256, string confirmation, string actor, CancellationToken cancellationToken)
    {
        var historicalCode = await HistoricalCodeAsync(projectId, kind, cancellationToken);
        var window = historicalCode is null ? null : await HistoricalWindowAsync(projectId, kind, cancellationToken);
        if (historicalCode is not null && window is null) throw new PdmRuleException(HistoricalBomProtectionService.ReadOnlyMessage);
        var build = await BuildSyncCommandAsync(projectId, kind, cancellationToken, manual: true, window);
        var command = build.Command;
        var preview = await u9BomWriteService.PreviewUpsertAsync(command, cancellationToken);
        if (!build.ComponentsApproved && preview.Operation != U9BomWriteOperation.Create)
            throw new PdmRuleException("U9C BOM档案已创建；当前BOM尚未审核发布，不能同步工作区子件。");
        if (preview.Operation == U9BomWriteOperation.Modify && preview.AddedComponentCount + preview.ModifiedComponentCount + preview.DeletedComponentCount == 0)
            throw new PdmRuleException("U9C BOM已存在且PLM没有可追加的新子件，无需重复写入。");
        if (!string.Equals(preview.RequestSha256, requestSha256?.Trim(), StringComparison.OrdinalIgnoreCase))
            throw new PdmRuleException("BOM内容或U9C现状已变化，请重新生成预览后再确认。");

        command = command with { Operation = preview.Operation };
        var execution = await u9BomWriteService.ExecuteAuthorizedAsync(
            command, preview.RequestSha256, confirmation, actor, cancellationToken);
        await RecordManualDeliveryAsync(projectId, kind, build.SourceScope, preview.Operation, actor, cancellationToken);
        var state = preview.Operation == U9BomWriteOperation.Create
            ? ProjectBomU9SyncState.CreateRequired
            : ProjectBomU9SyncState.ModifyRequired;
        return new(new(projectId, kind, command.ItemCode, command.Components.Count, state, preview), execution);
    }

    private async Task RecordManualDeliveryAsync(Guid projectId, ProjectBomHeaderKind kind, U9ReleaseScope? source,
        U9BomWriteOperation operation, string actor, CancellationToken cancellationToken)
    {
        if (releaseDeliveryObserver is not null && source is not null)
        {
            try
            {
                await releaseDeliveryObserver.U9ResultAsync(projectId, kind, source,
                    operation == U9BomWriteOperation.Create ? "Created" : "Modified", "手动同步已完成并回查确认。", cancellationToken);
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                await (retryStore ?? BomU9AutomationRetryQueue.Fallback).ScheduleAsync(projectId, kind,
                    "U9已处理，发布回执等待重新回查", timeProvider.GetUtcNow(), cancellationToken);
                await repository.AppendAuditAsync(new(Guid.NewGuid(), timeProvider.GetUtcNow(), actor, "release.u9-receipt.pending", "Project",
                    projectId.ToString(), "手动U9同步已完成，发布回执将在后台回查后补齐。"), cancellationToken);
            }
        }
    }

    public async Task<ProjectBomU9AutomaticResult> SynchronizeApprovedAsync(
        Guid projectId,
        ProjectBomHeaderKind kind,
        string actor,
        CancellationToken cancellationToken,
        DateTimeOffset? checkedAt = null)
    {
        if (u9Policy?.ReadOnly == true) throw new PdmRuleException(U9RuntimePolicy.PausedMessage);
        if (kind != ProjectBomHeaderKind.Master && await HasDirectChildrenAsync(projectId, cancellationToken))
            return new(projectId, kind, ProjectBomU9AutomaticState.UpToDate, null,
                "主项目已有子项目，本级三类BOM不纳入U9C层级同步。");

        var syncLock = AutomationLocks.GetOrAdd((projectId, kind), _ => new SemaphoreSlim(1, 1));
        await syncLock.WaitAsync(cancellationToken);
        try
        {
            var historicalCode = await HistoricalCodeAsync(projectId, kind, cancellationToken);
            var window = historicalCode is null ? null : await HistoricalWindowAsync(projectId, kind, cancellationToken);
            if (historicalCode is not null && window is null)
                return new(projectId, kind, ProjectBomU9AutomaticState.HistoricalReadOnly, historicalCode, HistoricalBomProtectionService.ReadOnlyMessage);
            CommandBuild build;
            try
            {
                build = window is null ? await BuildCommandAsync(projectId, kind, cancellationToken)
                    : await BuildSyncCommandAsync(projectId, kind, cancellationToken, manual: false, window);
            }
            catch (WaitingForBomException waiting)
            {
                // Use the exact snapshot that failed the check, even if a new edition has just been published.
                return new(projectId, kind, ProjectBomU9AutomaticState.WaitingForDependencies, null, waiting.Message,
                    SourceScope: waiting.SourceScope);
            }
            catch (PdmRuleException exception) when (exception is not U9BomReviewRequiredException)
            {
                return new(projectId, kind, ProjectBomU9AutomaticState.WaitingForDependencies, null, exception.Message,
                    SourceScope: await FindApprovedSourceAsync(projectId, kind, cancellationToken));
            }

            var command = build.Command;
            if (releaseDeliveryObserver is not null && build.SourceScope is not null)
            {
                await (retryStore ?? BomU9AutomationRetryQueue.Fallback).ScheduleAsync(projectId, kind,
                    "U9C BOM同步已开始，等待写入及回查结果。", checkedAt ?? timeProvider.GetUtcNow(), cancellationToken);
                await releaseDeliveryObserver.U9ResultAsync(projectId, kind, build.SourceScope, "Running",
                    "表头料号已就绪，正在核对U9C已有BOM和子件。", cancellationToken);
            }
            var preview = await u9BomWriteService.PreviewUpsertAsync(command, cancellationToken);
            if (preview.Operation == U9BomWriteOperation.Create && command.Components.Count == 0)
                return new(projectId, kind, ProjectBomU9AutomaticState.WaitingForDependencies, command.ItemCode,
                    BomU9AutomationRetry.WaitingForFirstComponent,
                    SourceScope: build.SourceScope);
            if (!build.ComponentsApproved && preview.Operation == U9BomWriteOperation.Modify)
                return new(projectId, kind, ProjectBomU9AutomaticState.AwaitingApproval, command.ItemCode,
                    "U9C A1 BOM档案已存在；未写入工作区子件，等待BOM审核发布后再同步。");
            if (preview.Operation == U9BomWriteOperation.Modify
                && preview.AddedComponentCount == 0
                && preview.ModifiedComponentCount == 0
                && preview.DeletedComponentCount == 0)
            {
                await command.Session!.ConfirmAsync(null, cancellationToken);
                return new(projectId, kind, ProjectBomU9AutomaticState.UpToDate, command.ItemCode, "U9C A1 BOM已与PLM一致。", SourceScope: build.SourceScope);
            }

            command = command with { Operation = preview.Operation };
            var execution = await u9BomWriteService.ExecuteApprovalAutomationAsync(command, preview, actor, cancellationToken);
            var state = preview.Operation == U9BomWriteOperation.Create
                ? ProjectBomU9AutomaticState.Created
                : ProjectBomU9AutomaticState.Modified;
            return new(projectId, kind, state, command.ItemCode,
                preview.Operation == U9BomWriteOperation.Create
                    ? build.ComponentsApproved
                        ? "U9C A1 BOM已按审核发布版本创建并回查确认。"
                        : "U9C A1 BOM档案已创建并回查确认；未写入工作区子件，等待BOM审核发布。"
                    : $"U9C A1 BOM已自动同步新增{preview.AddedComponentCount}项、修改{preview.ModifiedComponentCount}项、删除{preview.DeletedComponentCount}项并回查确认。",
                execution, build.SourceScope);
        }
        finally
        {
            syncLock.Release();
        }
    }

    internal async Task<U9BomPendingWrite?> PendingWriteAsync(Guid projectId, ProjectBomHeaderKind kind, CancellationToken ct) =>
        (await ((IU9BomLedgerStore)repository).ReadBomLedgersAsync(projectId, ct)).FirstOrDefault(row => row.Key.Kind == kind && row.Pending is not null)?.Pending;

    internal async Task<U9ReleaseScope?> FindApprovedSourceAsync(Guid projectId, ProjectBomHeaderKind kind, CancellationToken ct)
    {
        if (kind == ProjectBomHeaderKind.Master || await HasDirectChildrenAsync(projectId, ct)) return null;
        if (await HistoricalCodeAsync(projectId, kind, ct) is not null)
        {
            var window = await HistoricalWindowAsync(projectId, kind, ct);
            return window is null ? null : (await ReadHistoricalReleaseAmountsAsync(projectId, kind, window, ct)).Scope;
        }
        return (await ApprovedCategoryItemsAsync(projectId, kind, ct)).SourceScope;
    }

    private Task<CommandBuild> BuildCommandAsync(Guid projectId, ProjectBomHeaderKind kind, CancellationToken ct) =>
        BuildSyncCommandAsync(projectId, kind, ct, manual: false, window: null);

    private async Task<CommandBuild> BuildSyncCommandAsync(Guid projectId, ProjectBomHeaderKind kind,
        CancellationToken cancellationToken, bool manual, HistoricalWindow? window,
        HistoricalElectricalBomCreation? historicalCreation = null)
    {
        var project = await repository.FindProjectAsync(projectId, cancellationToken)
            ?? throw new PdmNotFoundException("项目不存在。");
        if (kind != ProjectBomHeaderKind.Master && await HasDirectChildrenAsync(projectId, cancellationToken))
            throw new PdmRuleException("主项目已有子项目，本级三类BOM不纳入U9C层级同步。");
        var bindings = (await repository.ListProjectBomHeaderBindingsAsync(projectId, cancellationToken))
            .ToDictionary(binding => binding.Kind);
        if (!bindings.TryGetValue(kind, out var binding))
            throw new PdmRuleException("请先申请并绑定本级BOM料号。");
        var headerMaterial = await RequireOfficialMaterialAsync(binding.MaterialId, "本级BOM料号", cancellationToken);
        if (historicalCreation is { } creation &&
            (OfficialCode(headerMaterial) != creation.Request.ItemCode
                || !bindings.TryGetValue(ProjectBomHeaderKind.Master, out var parent)
                || OfficialCode(await RequireOfficialMaterialAsync(parent.MaterialId, "项目主BOM料号", cancellationToken))
                    != creation.Request.ProjectMotherCode))
            throw new U9BomReviewRequiredException("项目主 BOM 或电气件 BOM 的绑定已变化，已停止补建。");

        var approved = window is not null
            ? await BuildHistoricalCategoryAsync(projectId, kind, OfficialCode(headerMaterial), window, cancellationToken)
            : kind == ProjectBomHeaderKind.Master
            ? await BuildMasterComponentsAsync(project, bindings, cancellationToken)
            : await BuildCategoryComponentsAsync(projectId, kind, cancellationToken);
        // No prior release means no approved request to reconcile. Do not read the hierarchy
        // or the remote BOM on every retry. An approved empty revision still needs deletions.
        if (!manual && !approved.Approved)
            throw new WaitingForBomException(BomU9AutomationRetry.WaitingForFirstRelease, null);
        var components = approved.Components;
        var effectiveDate = historicalCreation?.Request.ParentEffectiveDate
            ?? await ResolveHierarchyEffectiveDateAsync(project, headerMaterial, cancellationToken);
        var disableDate = new DateOnly(9999, 12, 31);
        components = components.Select(component => component with
        {
            EffectiveDate = effectiveDate,
            DisableDate = disableDate
        }).ToArray();
        var key = await u9BomWriteService.LedgerKeyAsync(projectId, kind, OfficialCode(headerMaterial), cancellationToken);
        var store = (IU9BomLedgerStore)repository;
        var ledgers = await store.ReadBomLedgersAsync(projectId, cancellationToken);
        if (ledgers.Any(row => row.Key.Kind == kind && row.Key != key && row.Pending is not null))
            throw new U9BomReviewRequiredException("上次写入尚未核实，当前母件、账套或组织已变化，请先核对原同步记录。");
        var existing = ledgers.SingleOrDefault(row => row.Key == key)
            ?? new U9BomLedger(key, 0, [], [], null, null, null);
        var ids = approved.Identities ?? components.Select(row => new U9BomIdentity(Guid.Empty, row.ItemCode, row.ItemCode, row.IssueUomCode)).ToArray();
        var preserveHistoricalHeader = window is not null && historicalCreation is null;
        var session = new U9BomSyncSession(store, existing, ids, approved.SourceScope, approved.Historical ?? [], timeProvider, manual,
            preserveHistoricalHeader, historicalCreation);
        var command = new U9BomWriteCommand(
            U9BomWriteOperation.Create,
            OfficialCode(headerMaterial),
            "A1",
            U9UnitCatalog.NormalizeBomUnit(headerMaterial.UnitCode),
            1,
            components,
            effectiveDate,
            disableDate,
            ProjectMapNum: project.Code,
            Explain: $"{project.Code} · {project.Name} · {KindLabel(kind)}",
            AllowEmptyCreate: components.Count == 0,
            ReconcileComponentTotals: true)
        {
            InheritEffectiveDateForNewRows = true,
            Session = session,
            PreserveHistoricalHeader = preserveHistoricalHeader,
            PreviousApprovedComponents = session.Previous
        };
        return new(command, approved.Approved, approved.SourceScope);
    }

    private async Task<ApprovedComponents> BuildMasterComponentsAsync(
        Project project,
        IReadOnlyDictionary<ProjectBomHeaderKind, ProjectBomHeaderBinding> bindings,
        CancellationToken cancellationToken)
    {
        var result = new List<U9BomComponentCommand>();
        var approved = false;
        var projects = await repository.ListProjectsAsync(cancellationToken);
        var children = projects.Where(item => item.ParentProjectId == project.Id)
            .OrderBy(item => item.ChildSequence ?? 0)
            .ThenBy(item => item.Code)
            .ToArray();
        if (children.Length == 0)
        {
            foreach (var kind in new[] { ProjectBomHeaderKind.Standard, ProjectBomHeaderKind.NonStandard, ProjectBomHeaderKind.Electrical })
            {
                var category = await ApprovedCategoryItemsAsync(project.Id, kind, cancellationToken);
                if (!category.Approved) continue;
                HistoricalReleaseGuard.RequireAllowed(category.Items);
                approved = true;
                if (category.Items.Count == 0) continue;
                if (!bindings.TryGetValue(kind, out var binding))
                    throw new PdmRuleException($"{KindLabel(kind)}已有物料，但尚未申请独立BOM料号。");
                var material = await RequireOfficialMaterialAsync(binding.MaterialId, KindLabel(kind), cancellationToken);
                result.Add(Component((result.Count + 1) * 10, material, 1, $"{project.Code} · {KindLabel(kind)}"));
            }
        }
        else
        {
            foreach (var child in children)
            {
                var childReleased = await HasReleasedCategoryBomAsync(child.Id, cancellationToken);
                if (!childReleased) continue;
                approved = true;
                var childMaster = (await repository.ListProjectBomHeaderBindingsAsync(child.Id, cancellationToken))
                    .SingleOrDefault(item => item.Kind == ProjectBomHeaderKind.Master)
                    ?? throw new PdmRuleException($"子项目 {child.Code} 尚未申请项目主BOM料号。");
                var material = await RequireOfficialMaterialAsync(childMaster.MaterialId, $"子项目 {child.Code} 主BOM", cancellationToken);
                result.Add(Component((result.Count + 1) * 10, material, Math.Max(child.Quantity, 1), $"子项目 {child.Code} · {child.Name}"));
            }
        }
        return new(approved, result);
    }

    private async Task<ApprovedComponents> BuildCategoryComponentsAsync(
        Guid projectId,
        ProjectBomHeaderKind kind,
        CancellationToken cancellationToken)
    {
        var category = await ApprovedCategoryItemsAsync(projectId, kind, cancellationToken);
        if (!category.Approved) return new(false, []);
        var resolved = await ResolveRowsAsync(category.Items, kind, cancellationToken, category.Historical);
        if (resolved.Issues.Count > 0)
        {
            var issue = resolved.Issues[0];
            var remaining = resolved.Issues.Count > 1 ? $"，另有 {resolved.Issues.Count - 1} 行待核对" : "";
            throw new WaitingForBomException($"BOM子件 序号{issue.Sequence} {issue.Name}（{issue.MaterialCode}）{issue.Reason}{remaining}，不能同步到U9C。", category.SourceScope);
        }
        return new(true, resolved.Components, category.SourceScope, resolved.Identities, category.Historical);
    }

    private static string CategoryLabel(ProjectBomHeaderKind kind) => kind switch
    {
        ProjectBomHeaderKind.Standard => "标准件",
        ProjectBomHeaderKind.NonStandard => "非标件",
        _ => "电气件"
    };

    private async Task<(bool Approved, IReadOnlyList<BomItem> Items, U9ReleaseScope? SourceScope, HashSet<string> Historical)> ApprovedCategoryItemsAsync(
        Guid projectId,
        ProjectBomHeaderKind kind,
        CancellationToken cancellationToken)
    {
        var released = LatestReleased(await repository.ListBomVersionsAsync(projectId, BomKindFor(kind), cancellationToken));
        var packages = await repository.ListReleasePackagesAsync(projectId, cancellationToken);
        return SelectApprovedCategory(kind, released, packages);
    }

    private static (bool Approved, IReadOnlyList<BomItem> Items, U9ReleaseScope? SourceScope, HashSet<string> Historical) SelectApprovedCategory(
        ProjectBomHeaderKind kind, BomVersion? released, IReadOnlyList<ReleasePackage> packages, bool includeLegacy = false)
    {
        var categoryPackage = packages
            .Where(package => package.State == ReleasePackageState.Published
                && package.PublishedAt.HasValue
                && (PackageMatchesKind(package.Scope, kind) || includeLegacy && package.Scope == ReleaseScope.LegacyCombined
                    && (CategorySnapshot(package, kind).Count > 0 || package.EnablesHistoricalBomSync && (kind switch
                    {
                        ProjectBomHeaderKind.Standard => package.StandardBomVersionId.HasValue,
                        ProjectBomHeaderKind.NonStandard => package.NonStandardBomVersionId.HasValue,
                        ProjectBomHeaderKind.Electrical => package.ElectricalBomVersionId.HasValue,
                        _ => false
                    }))))
            .OrderByDescending(package => package.PublishedAt ?? package.CreatedAt)
            .FirstOrDefault();
        var usePackage = categoryPackage is not null
            && (released?.ReleasedAt is null || categoryPackage.PublishedAt!.Value >= released.ReleasedAt.Value);
        var baseItems = usePackage
            ? EffectiveItems(CategorySnapshot(categoryPackage!, kind))
                .Select(item => item with { Quantity = categoryPackage!.DemandQuantity(item) })
                .Where(item => categoryPackage!.SetSelection?.DemandQuantities is null || item.Quantity != 0)
                .ToArray()
            : released is null ? [] : EffectiveItems(released.Items).ToArray();
        var historical = packages.Where(p => p.State == ReleasePackageState.Published &&
                (PackageMatchesKind(p.Scope, kind) || IsLongLead(p.Scope, kind) || MatchesOutside(p, kind)))
            .SelectMany(p => EffectiveItems(CategorySnapshot(p, kind)))
            .Select(row => row.DrawingNumber.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var basePublishedAt = usePackage ? categoryPackage!.PublishedAt : released?.ReleasedAt;

        var longLeadScope = kind switch
        {
            ProjectBomHeaderKind.Standard => ReleaseScope.StandardLongLead,
            ProjectBomHeaderKind.NonStandard => ReleaseScope.NonStandardLongLead,
            ProjectBomHeaderKind.Electrical => ReleaseScope.ElectricalLongLead,
            _ => (ReleaseScope?)null
        };
        if (!longLeadScope.HasValue)
            return released is null && categoryPackage is null ? (false, [], null, historical)
                : (true, baseItems, new(released?.Id, usePackage ? [categoryPackage!.Id] : []), historical);
        // 只有提前发布会被正式版冲抵。计划外购买按单累加，后续发布仍须保留。
        var additionalPackages = packages
            .Where(package => package.State == ReleasePackageState.Published && package.PublishedAt.HasValue
                && (MatchesOutside(package, kind) || package.Scope == longLeadScope.Value
                    && (!basePublishedAt.HasValue || package.PublishedAt.Value > basePublishedAt.Value)))
            .DistinctBy(package => package.Id)
            .OrderBy(package => package.PublishedAt ?? package.CreatedAt)
            .ToArray();
        if (released is null && categoryPackage is null && additionalPackages.Length == 0) return (false, [], null, historical);

        // Validate every frozen occurrence before grouping, including later split deliveries.
        var deferred = ReleaseQuantityComparison.DeferredLongLead(usePackage ? categoryPackage : null, packages);
        var rows = baseItems.Concat(deferred.Select(entry => entry.Item with { Quantity = entry.Package.DemandQuantity(entry.Item) }))
            .Concat(additionalPackages.SelectMany(package =>
                EffectiveItems(CategorySnapshot(package, kind)).Select(item => item with
                { Quantity = package.DemandQuantity(item) })))
            .OrderBy(item => item.Sequence).ThenBy(item => item.Id).ToArray();
        return (true, rows,
            new(usePackage ? null : released?.Id, (usePackage ? new[] { categoryPackage!.Id } : [])
                .Concat(deferred.Select(entry => entry.Package.Id))
                .Concat(additionalPackages.Select(package => package.Id)).Distinct().ToArray()), historical);
    }

    private static bool MatchesOutside(ReleasePackage package, ProjectBomHeaderKind kind) =>
        package.Scope == ReleaseScope.PlannedOutsidePurchase && CategorySnapshot(package, kind).Count != 0;

    private static bool PackageMatchesKind(ReleaseScope scope, ProjectBomHeaderKind kind) => kind switch
    {
        ProjectBomHeaderKind.Standard => scope is ReleaseScope.StandardFormal or ReleaseScope.StandardSupplement,
        ProjectBomHeaderKind.NonStandard => scope is ReleaseScope.NonStandardWithDrawing or ReleaseScope.NonStandardSupplement,
        ProjectBomHeaderKind.Electrical => scope is ReleaseScope.ElectricalFormal or ReleaseScope.ElectricalSupplement,
        _ => false
    };

    internal static IReadOnlyList<BomItem> CategorySnapshot(ReleasePackage package, ProjectBomHeaderKind kind) => kind switch
    {
        ProjectBomHeaderKind.Standard => package.StandardBomSnapshot,
        ProjectBomHeaderKind.NonStandard => package.NonStandardBomSnapshot,
        ProjectBomHeaderKind.Electrical => package.ElectricalBomSnapshot,
        _ => []
    };

    private static BomVersion? LatestReleased(IEnumerable<BomVersion> versions) =>
        versions
            .Where(version => version.State == BomVersionState.Released)
            .OrderByDescending(version => version.VersionNumber)
            .FirstOrDefault();

    private async Task<bool> HasReleasedCategoryBomAsync(Guid projectId, CancellationToken cancellationToken) =>
        (await repository.ListBomVersionsAsync(projectId, null, cancellationToken))
            .Any(version => version.State == BomVersionState.Released
                && version.Kind is BomKind.Standard or BomKind.NonStandard or BomKind.Electrical)
        || (await repository.ListReleasePackagesAsync(projectId, cancellationToken))
            .Any(package => package.Scope is ReleaseScope.StandardLongLead or ReleaseScope.NonStandardLongLead or ReleaseScope.ElectricalLongLead or ReleaseScope.PlannedOutsidePurchase
                && package.State == ReleasePackageState.Published);

    private async Task<bool> HasDirectChildrenAsync(Guid projectId, CancellationToken cancellationToken) =>
        (await repository.ListProjectsAsync(cancellationToken)).Any(project => project.ParentProjectId == projectId);

    private async Task<PdmMaterial> RequireOfficialMaterialAsync(Guid materialId, string label, CancellationToken cancellationToken)
    {
        var material = await materials.FindMaterialAsync(materialId, cancellationToken)
            ?? throw new PdmRuleException($"{label}对应的料品主档不存在。");
        if (InactiveReason(material) is { } inactive)
            throw new PdmRuleException($"{label} {material.MaterialCode} 在 {inactive}，请核对料品主档后再同步。");
        if (material.ApprovalStatus != MaterialApprovalStatus.Approved || !material.U9SyncConfirmed || string.IsNullOrWhiteSpace(material.U9ItemCode))
            throw new PdmRuleException($"{label}尚未同步为U9C正式料品，不能创建BOM。");
        return material;
    }

    private async Task DemandAccessAsync(Guid projectId, ProjectBomHeaderKind kind, string actor, UserRole role, CancellationToken cancellationToken)
    {
        await ProjectPermissionPolicy.RequireAsync(repository, projectId, actor, role, PermissionCodes.BomEdit, cancellationToken);
        if (kind != ProjectBomHeaderKind.Master)
        {
            var category = kind == ProjectBomHeaderKind.Electrical ? "electrical" : "mechanical";
            foreach (var action in new[] { "view", "update" })
                await ProjectPermissionPolicy.RequireAsync(repository, projectId, actor, role, $"bom.{category}.row.{action}", cancellationToken);
        }
    }

    internal static IEnumerable<BomItem> EffectiveItems(IEnumerable<BomItem> items) =>
        items.Where(item => !item.IsManuallyExcluded && !item.IsReleaseExcluded && !item.IsPendingRemoval);

    private static U9BomComponentCommand Component(int sequence, PdmMaterial material, decimal quantity, string remark) =>
        new(sequence, OfficialCode(material), quantity, U9UnitCatalog.NormalizeBomUnit(material.UnitCode), Remark: remark);

    private async Task<DateOnly> ResolveHierarchyEffectiveDateAsync(Project project, PdmMaterial headerMaterial, CancellationToken cancellationToken)
    {
        var root = project;
        var visited = new HashSet<Guid> { root.Id };
        while (root.ParentProjectId is { } parentId)
        {
            if (!visited.Add(parentId)) throw new PdmRuleException("项目层级存在循环，无法确定主BOM生效日期。");
            root = await repository.FindProjectAsync(parentId, cancellationToken)
                ?? throw new PdmRuleException("主项目不存在，无法确定BOM生效日期。");
        }
        var binding = (await repository.ListProjectBomHeaderBindingsAsync(root.Id, cancellationToken))
            .SingleOrDefault(item => item.Kind == ProjectBomHeaderKind.Master);
        var material = binding is null ? headerMaterial
            : await RequireOfficialMaterialAsync(binding.MaterialId, "主项目BOM料号", cancellationToken);
        if (binding is not null)
        {
            var confirmed = await u9BomWriteService.GetEffectiveDateAsync(OfficialCode(material), cancellationToken);
            if (confirmed.HasValue) return confirmed.Value;
        }
        // 首次创建前使用根料品建档日，避免分日发布的子BOM使用各自当天日期。
        return DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(material.LastU9SyncedAt ?? material.CreatedAt, timeProvider.LocalTimeZone).DateTime);
    }

    private static string OfficialCode(PdmMaterial material) => material.U9ItemCode!.Trim();

    private static BomKind BomKindFor(ProjectBomHeaderKind kind) => kind switch
    {
        ProjectBomHeaderKind.Standard => BomKind.Standard,
        ProjectBomHeaderKind.NonStandard => BomKind.NonStandard,
        ProjectBomHeaderKind.Electrical => BomKind.Electrical,
        _ => throw new PdmRuleException("项目主BOM没有直接物料明细。")
    };

    private static string KindLabel(ProjectBomHeaderKind kind) => kind switch
    {
        ProjectBomHeaderKind.Master => "项目主BOM",
        ProjectBomHeaderKind.Standard => "标准件BOM",
        ProjectBomHeaderKind.NonStandard => "非标件BOM",
        ProjectBomHeaderKind.Electrical => "电气件BOM",
        _ => kind.ToString()
    };
}
