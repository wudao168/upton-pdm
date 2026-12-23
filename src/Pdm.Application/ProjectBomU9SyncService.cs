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
    UpToDate
}

public sealed record ProjectBomU9SyncPreview(
    Guid ProjectId,
    [property: JsonConverter(typeof(JsonStringEnumConverter))] ProjectBomHeaderKind Kind,
    string ItemCode,
    int ComponentCount,
    [property: JsonConverter(typeof(JsonStringEnumConverter))] ProjectBomU9SyncState State,
    U9BomWritePreview? WritePreview);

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
    Modified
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
public sealed record U9SyncBlocker(int Sequence, string Category, string MaterialCode, string Name, string Reason);

public sealed class ProjectBomU9SyncService(
    IPdmRepository repository,
    IMaterialRepository materials,
    U9BomWriteService u9BomWriteService,
    TimeProvider timeProvider,
    IReleaseDeliveryObserver? releaseDeliveryObserver = null,
    IBomU9AutomationRetryStore? retryStore = null)
{
    private static readonly ConcurrentDictionary<(Guid ProjectId, ProjectBomHeaderKind Kind), SemaphoreSlim> AutomationLocks = new();
    private sealed record CommandBuild(U9BomWriteCommand Command, bool ComponentsApproved, U9ReleaseScope? SourceScope);
    private sealed record ApprovedComponents(bool Approved, IReadOnlyList<U9BomComponentCommand> Components, U9ReleaseScope? SourceScope = null);

    public async Task<ProjectBomU9SyncPreview> PreviewAsync(
        Guid projectId,
        ProjectBomHeaderKind kind,
        string actor,
        UserRole role,
        CancellationToken cancellationToken)
    {
        await DemandAccessAsync(projectId, actor, role, cancellationToken);
        var build = await BuildCommandAsync(projectId, kind, cancellationToken);
        var command = build.Command;
        var preview = await u9BomWriteService.PreviewUpsertAsync(command, cancellationToken);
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
        await DemandAccessAsync(projectId, actor, role, cancellationToken);
        var build = await BuildCommandAsync(projectId, kind, cancellationToken);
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
        if (releaseDeliveryObserver is not null && build.SourceScope is not null)
        {
            try
            {
                await releaseDeliveryObserver.U9ResultAsync(projectId, kind, build.SourceScope,
                    preview.Operation == U9BomWriteOperation.Create ? "Created" : "Modified", "手动同步已完成并回查确认。", cancellationToken);
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                await (retryStore ?? BomU9AutomationRetryQueue.Fallback).ScheduleAsync(projectId, kind,
                    "U9已处理，发布回执等待重新回查", timeProvider.GetUtcNow(), cancellationToken);
                await repository.AppendAuditAsync(new(Guid.NewGuid(), timeProvider.GetUtcNow(), actor, "release.u9-receipt.pending", "Project",
                    projectId.ToString(), "手动U9同步已完成，发布回执将在后台回查后补齐。"), cancellationToken);
            }
        }
        var state = preview.Operation == U9BomWriteOperation.Create
            ? ProjectBomU9SyncState.CreateRequired
            : ProjectBomU9SyncState.ModifyRequired;
        return new(new(projectId, kind, command.ItemCode, command.Components.Count, state, preview), execution);
    }

    public async Task<ProjectBomU9AutomaticResult> SynchronizeApprovedAsync(
        Guid projectId,
        ProjectBomHeaderKind kind,
        string actor,
        CancellationToken cancellationToken,
        DateTimeOffset? checkedAt = null)
    {
        if (kind != ProjectBomHeaderKind.Master && await HasDirectChildrenAsync(projectId, cancellationToken))
            return new(projectId, kind, ProjectBomU9AutomaticState.UpToDate, null,
                "主项目已有子项目，本级三类BOM不纳入U9C层级同步。");

        var syncLock = AutomationLocks.GetOrAdd((projectId, kind), _ => new SemaphoreSlim(1, 1));
        await syncLock.WaitAsync(cancellationToken);
        try
        {
            CommandBuild build;
            try
            {
                build = await BuildCommandAsync(projectId, kind, cancellationToken);
            }
            catch (PdmRuleException exception)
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
                    "U9C不接受零子件BOM；BOM料号已就绪，等待BOM审核产生首个正式子件后自动创建A1 BOM。",
                    SourceScope: build.SourceScope);
            if (!build.ComponentsApproved && preview.Operation == U9BomWriteOperation.Modify)
                return new(projectId, kind, ProjectBomU9AutomaticState.AwaitingApproval, command.ItemCode,
                    "U9C A1 BOM档案已存在；未写入工作区子件，等待BOM审核发布后再同步。");
            if (preview.Operation == U9BomWriteOperation.Modify
                && preview.AddedComponentCount == 0
                && preview.ModifiedComponentCount == 0
                && preview.DeletedComponentCount == 0)
                return new(projectId, kind, ProjectBomU9AutomaticState.UpToDate, command.ItemCode, "U9C A1 BOM已与PLM一致。", SourceScope: build.SourceScope);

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

    internal async Task<U9ReleaseScope?> FindApprovedSourceAsync(Guid projectId, ProjectBomHeaderKind kind, CancellationToken ct)
    {
        if (kind == ProjectBomHeaderKind.Master || await HasDirectChildrenAsync(projectId, ct)) return null;
        return (await ApprovedCategoryItemsAsync(projectId, kind, ct)).SourceScope;
    }

    private async Task<CommandBuild> BuildCommandAsync(
        Guid projectId,
        ProjectBomHeaderKind kind,
        CancellationToken cancellationToken)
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

        var approved = kind == ProjectBomHeaderKind.Master
            ? await BuildMasterComponentsAsync(project, bindings, cancellationToken)
            : await BuildCategoryComponentsAsync(projectId, kind, cancellationToken);
        var components = approved.Components;
        var effectiveDate = await ResolveHierarchyEffectiveDateAsync(project, headerMaterial, cancellationToken);
        var disableDate = new DateOnly(9999, 12, 31);
        components = components.Select(component => component with
        {
            EffectiveDate = effectiveDate,
            DisableDate = disableDate
        }).ToArray();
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
            PreviousApprovedComponents = kind == ProjectBomHeaderKind.Master ? null
                : await PreviousApprovedComponentsAsync(projectId, kind, cancellationToken)
        };
        return new(command, approved.Approved, approved.SourceScope);
    }

    private async Task<IReadOnlyList<U9BomComponentCommand>?> PreviousApprovedComponentsAsync(
        Guid projectId, ProjectBomHeaderKind kind, CancellationToken cancellationToken)
    {
        var previous = (await repository.ListReleasePackagesAsync(projectId, cancellationToken))
            .Where(package => package.State == ReleasePackageState.Published && package.PublishedAt.HasValue && PackageMatchesKind(package.Scope, kind))
            .OrderByDescending(package => package.PublishedAt).Skip(1).FirstOrDefault();
        if (previous is null) return null;
        var result = new List<U9BomComponentCommand>();
        foreach (var item in EffectiveItems(CategorySnapshot(previous, kind)))
        {
            var material = await materials.FindMaterialByCodeAsync(item.DrawingNumber.Trim(), cancellationToken);
            result.Add(new((result.Count + 1) * 10, material?.U9ItemCode?.Trim() ?? item.DrawingNumber.Trim(),
                item.Quantity * Math.Max(1, previous.WholeSetMultiplier), U9UnitCatalog.NormalizeBomUnit(item.Unit)));
        }
        return result;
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
        var items = category.Items
            .OrderBy(item => item.Sequence)
            .ThenBy(item => item.Id)
            .ToArray();
        var invalid = items.FirstOrDefault(item => item.IsPendingClassification || item.IsManualUnmatched || !item.IsComplete);
        if (invalid is not null)
            throw new PdmRuleException($"BOM子件 序号{invalid.Sequence} {invalid.Name} 尚未完成分类或料号确认，不能同步到U9C。");

        var result = new List<U9BomComponentCommand>(items.Length);
        foreach (var item in items)
        {
            var material = await materials.FindMaterialBySourceBomItemAsync(item.Id, cancellationToken)
                ?? await materials.FindMaterialByCodeAsync(item.DrawingNumber.Trim(), cancellationToken);
            if (material is null || string.IsNullOrWhiteSpace(material.MaterialCode))
                throw new PdmRuleException($"BOM子件 序号{item.Sequence} {item.Name} 尚未生成料品料号（缺料号），不能同步到U9C。");
            if (!material.U9SyncConfirmed || string.IsNullOrWhiteSpace(material.U9ItemCode))
                throw new PdmRuleException($"BOM子件 序号{item.Sequence} {item.Name}（{item.DrawingNumber}）尚未取得U9C正式料号。");
            result.Add(new(
                result.Count == 0 ? 10 : result[^1].Sequence + 10,
                OfficialCode(material),
                item.Quantity,
                U9UnitCatalog.NormalizeBomUnit(item.Unit),
                Remark: item.Remark));
        }
        return new(true, result, category.SourceScope);
    }

    /// <summary>
    /// 发布前提醒（不拦截发布）：列出发布后无法自动同步到U9C的BOM子件——尚未完成分类/料号确认，或尚未取得U9C正式料号。
    /// </summary>
    public async Task<IReadOnlyList<U9SyncBlocker>> ListU9SyncBlockersAsync(Guid projectId, CancellationToken cancellationToken)
    {
        var blockers = new List<U9SyncBlocker>();
        foreach (var kind in new[] { ProjectBomHeaderKind.Standard, ProjectBomHeaderKind.NonStandard, ProjectBomHeaderKind.Electrical })
        {
            var category = await ApprovedCategoryItemsAsync(projectId, kind, cancellationToken);
            if (!category.Approved) continue;
            var label = CategoryLabel(kind);
            foreach (var item in category.Items.OrderBy(item => item.Sequence).ThenBy(item => item.Id))
            {
                if (item.IsPendingClassification || item.IsManualUnmatched || !item.IsComplete)
                {
                    blockers.Add(new(item.Sequence, label, item.DrawingNumber, item.Name, "尚未完成分类或料号确认"));
                    continue;
                }
                var material = await materials.FindMaterialBySourceBomItemAsync(item.Id, cancellationToken)
                    ?? await materials.FindMaterialByCodeAsync(item.DrawingNumber.Trim(), cancellationToken);
                if (material is null || string.IsNullOrWhiteSpace(material.MaterialCode))
                    blockers.Add(new(item.Sequence, label, item.DrawingNumber, item.Name, "尚未生成料品料号（缺料号）"));
                else if (!material.U9SyncConfirmed || string.IsNullOrWhiteSpace(material.U9ItemCode))
                    blockers.Add(new(item.Sequence, label, item.DrawingNumber, item.Name, "尚未取得U9C正式料号"));
            }
        }
        return blockers;
    }

    private static string CategoryLabel(ProjectBomHeaderKind kind) => kind switch
    {
        ProjectBomHeaderKind.Standard => "标准件",
        ProjectBomHeaderKind.NonStandard => "非标件",
        _ => "电气件"
    };

    private async Task<(bool Approved, IReadOnlyList<BomItem> Items, U9ReleaseScope? SourceScope)> ApprovedCategoryItemsAsync(
        Guid projectId,
        ProjectBomHeaderKind kind,
        CancellationToken cancellationToken)
    {
        var released = await LatestReleasedAsync(projectId, kind, cancellationToken);
        var packages = await repository.ListReleasePackagesAsync(projectId, cancellationToken);
        var categoryPackage = packages
            .Where(package => package.State == ReleasePackageState.Published
                && package.PublishedAt.HasValue
                && PackageMatchesKind(package.Scope, kind))
            .OrderByDescending(package => package.PublishedAt ?? package.CreatedAt)
            .FirstOrDefault();
        var usePackage = categoryPackage is not null
            && (released?.ReleasedAt is null || categoryPackage.PublishedAt!.Value >= released.ReleasedAt.Value);
        var baseItems = usePackage
            ? EffectiveItems(CategorySnapshot(categoryPackage!, kind))
                .Select(item => item with { Quantity = item.Quantity * Math.Max(1, categoryPackage!.WholeSetMultiplier) })
                .ToArray()
            : released is null ? [] : EffectiveItems(released.Items).ToArray();
        var basePublishedAt = usePackage ? categoryPackage!.PublishedAt : released?.ReleasedAt;

        var longLeadScope = kind switch
        {
            ProjectBomHeaderKind.Standard => ReleaseScope.StandardLongLead,
            ProjectBomHeaderKind.NonStandard => ReleaseScope.NonStandardLongLead,
            ProjectBomHeaderKind.Electrical => ReleaseScope.ElectricalLongLead,
            _ => (ReleaseScope?)null
        };
        if (!longLeadScope.HasValue)
            return released is null && categoryPackage is null ? (false, [], null)
                : (true, baseItems, new(released?.Id, usePackage ? [categoryPackage!.Id] : []));
        var longLeadPackages = packages
            .Where(package => package.Scope == longLeadScope.Value
                && package.State == ReleasePackageState.Published
                && package.PublishedAt.HasValue
                && (!basePublishedAt.HasValue || package.PublishedAt.Value > basePublishedAt.Value))
            .OrderBy(package => package.PublishedAt ?? package.CreatedAt)
            .ToArray();
        if (released is null && categoryPackage is null && longLeadPackages.Length == 0) return (false, [], null);

        static string MaterialKey(BomItem item) => $"{item.DrawingNumber.Trim()}|{item.Unit.Trim()}";
        var merged = new Dictionary<string, BomItem>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in baseItems)
        {
            var key = MaterialKey(item);
            merged[key] = merged.TryGetValue(key, out var existing)
                ? existing with { Quantity = existing.Quantity + item.Quantity }
                : item;
        }
        foreach (var package in longLeadPackages)
        {
            foreach (var item in EffectiveItems(CategorySnapshot(package, kind)))
            {
                var releasedItem = item with { Quantity = item.Quantity * Math.Max(1, package.WholeSetMultiplier) };
                var key = MaterialKey(releasedItem);
                merged[key] = merged.TryGetValue(key, out var existing)
                    ? existing with { Quantity = existing.Quantity + releasedItem.Quantity }
                    : releasedItem;
            }
        }
        return (true, merged.Values.OrderBy(item => item.Sequence).ThenBy(item => item.Id).ToArray(),
            new(usePackage ? null : released?.Id, (usePackage ? new[] { categoryPackage!.Id } : [])
                .Concat(longLeadPackages.Select(package => package.Id)).ToArray()));
    }

    private static bool PackageMatchesKind(ReleaseScope scope, ProjectBomHeaderKind kind) => kind switch
    {
        ProjectBomHeaderKind.Standard => scope is ReleaseScope.StandardFormal or ReleaseScope.StandardSupplement,
        ProjectBomHeaderKind.NonStandard => scope is ReleaseScope.NonStandardWithDrawing or ReleaseScope.NonStandardSupplement,
        ProjectBomHeaderKind.Electrical => scope is ReleaseScope.ElectricalFormal or ReleaseScope.ElectricalSupplement,
        _ => false
    };

    private static IReadOnlyList<BomItem> CategorySnapshot(ReleasePackage package, ProjectBomHeaderKind kind) => kind switch
    {
        ProjectBomHeaderKind.Standard => package.StandardBomSnapshot,
        ProjectBomHeaderKind.NonStandard => package.NonStandardBomSnapshot,
        ProjectBomHeaderKind.Electrical => package.ElectricalBomSnapshot,
        _ => []
    };

    private async Task<BomVersion?> LatestReleasedAsync(
        Guid projectId,
        ProjectBomHeaderKind kind,
        CancellationToken cancellationToken) =>
        (await repository.ListBomVersionsAsync(projectId, BomKindFor(kind), cancellationToken))
            .Where(version => version.State == BomVersionState.Released)
            .OrderByDescending(version => version.VersionNumber)
            .FirstOrDefault();

    private async Task<bool> HasReleasedCategoryBomAsync(Guid projectId, CancellationToken cancellationToken) =>
        (await repository.ListBomVersionsAsync(projectId, null, cancellationToken))
            .Any(version => version.State == BomVersionState.Released
                && version.Kind is BomKind.Standard or BomKind.NonStandard or BomKind.Electrical)
        || (await repository.ListReleasePackagesAsync(projectId, cancellationToken))
            .Any(package => package.Scope is ReleaseScope.StandardLongLead or ReleaseScope.NonStandardLongLead or ReleaseScope.ElectricalLongLead
                && package.State == ReleasePackageState.Published);

    private async Task<bool> HasDirectChildrenAsync(Guid projectId, CancellationToken cancellationToken) =>
        (await repository.ListProjectsAsync(cancellationToken)).Any(project => project.ParentProjectId == projectId);

    private async Task<PdmMaterial> RequireOfficialMaterialAsync(Guid materialId, string label, CancellationToken cancellationToken)
    {
        var material = await materials.FindMaterialAsync(materialId, cancellationToken)
            ?? throw new PdmRuleException($"{label}对应的料品主档不存在。");
        if (!material.U9SyncConfirmed || string.IsNullOrWhiteSpace(material.U9ItemCode))
            throw new PdmRuleException($"{label}尚未同步为U9C正式料品，不能创建BOM。");
        return material;
    }

    private async Task DemandAccessAsync(Guid projectId, string actor, UserRole role, CancellationToken cancellationToken)
    {
        await ProjectPermissionPolicy.RequireAsync(repository, projectId, actor, role, PermissionCodes.BomEdit, cancellationToken);
    }

    private static IEnumerable<BomItem> EffectiveItems(IEnumerable<BomItem> items) =>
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
