using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

public sealed partial class U9ProcurementService(
    IU9ProcurementRepository procurement,
    IMaterialRepository materials,
    IPdmRepository repository,
    IProjectPlanningRepository plans,
    IU9SecretProtector secretProtector,
    IU9OpenApiClient authenticationClient,
    IU9ProcurementClient procurementClient,
    TimeProvider timeProvider,
    ProductionTrackingService? production = null,
    BomFileService? bomFiles = null,
    U9ProcurementSyncTuning? tuning = null,
    IU9SyncPolicyStore? policies = null)
{
    public Task<IReadOnlyList<U9ProcurementSyncRun>> GetRecentRunsAsync(CancellationToken ct) =>
        procurement.ListRunsAsync(null, 12, ct);

    public async Task<string?> ReadManufacturingVersionAsync(Guid projectId, string actor, UserRole role, CancellationToken ct)
    {
        var project = await repository.FindProjectAsync(projectId, ct) ?? throw new PdmNotFoundException("项目不存在。");
        if (!await repository.HasProjectReadAccessAsync(projectId, actor, role, ct)
            || project.OrganizationId is not Guid company || TenantContext.CompanyId != company)
            throw new UnauthorizedAccessException("当前用户没有该项目的备料查看权限。");
        if (production is null) return null;
        var follow = await CanReadFollowupAsync(projectId, actor, ct);
        return (follow ? "1" : "0") + await production.ManufacturingStampAsync(projectId, company, SupplyRules.Day(timeProvider.GetUtcNow()), ct);
    }

    private async Task<bool> CanReadFollowupAsync(Guid projectId, string actor, CancellationToken ct)
    {
        var grant = await AuthorizationPolicy.ReadProjectGrantAsync(repository, projectId, actor, ct);
        return grant?.Allows(ProductionCenterPermissions.SupplyView) == true;
    }

    public Task<ProjectProcurementTrackingResult> ListProjectAsync(
        Guid projectId, string actor, UserRole role, CancellationToken cancellationToken) =>
        ReadProjectAsync(projectId, actor, role, cancellationToken, true);

    public Task<ProjectProcurementTrackingResult> ReadLiveListAsync(Guid projectId, string[]? materialCodes,
        string actor, UserRole role, CancellationToken ct)
    {
        var selected = (materialCodes ?? []).Select(Clean).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (selected.Count == 0) throw new PdmRuleException("当前清单没有可同步的采购物料。");
        return ReadProjectAsync(projectId, actor, role, ct, liveMaterialCodes: selected);
    }

    internal async Task<ProjectProcurementTrackingResult> ReadProjectAsync(
        Guid projectId,
        string actor,
        UserRole role,
        CancellationToken cancellationToken,
        bool checkReviewAccess = false,
        IReadOnlySet<string>? liveMaterialCodes = null)
    {
        var project = await repository.FindProjectAsync(projectId, cancellationToken)
            ?? throw new PdmNotFoundException("项目不存在。");
        if (!await repository.HasProjectReadAccessAsync(projectId, actor, role, cancellationToken))
            throw new UnauthorizedAccessException("当前用户没有项目查看权限。");
        if (liveMaterialCodes is not null && (project.OrganizationId is not Guid company || TenantContext.CompanyId != company))
            throw new UnauthorizedAccessException("当前用户没有该项目的备料查看权限。");

        var root = project.ParentProjectId is null
            ? project
            : await repository.FindProjectAsync(project.RootProjectId ?? project.ParentProjectId.Value, cancellationToken)
                ?? throw new PdmNotFoundException("主项目不存在。");
        var subprojectCode = project.ParentProjectId is null ? null : project.Code;
        var releases = await repository.ListReleasePackagesAsync(projectId, cancellationToken);
        var published = await ListPublishedBomAsync(projectId, releases, cancellationToken);
        var hasPurchased = published.Any(line => line.IsPurchase);
        var sourceRows = hasPurchased && liveMaterialCodes is null
            ? await procurement.ListForProjectAsync(root.Code, subprojectCode, cancellationToken) : [];
        var reviews = hasPurchased ? await procurement.ListReturnReviewsAsync(projectId, cancellationToken) : [];
        // 装配、调试起始日期取自项目计划对应阶段的主任务计划开始日期。
        var plan = await plans.FindPlanAsync(projectId, cancellationToken);
        var assemblyStartDate = StageStartDate(plan, ProjectPlanStage.Assembly);
        var commissioningStartDate = StageStartDate(plan, ProjectPlanStage.Commissioning);
        var latestRun = hasPurchased && liveMaterialCodes is null ? await GetLatestRunAsync(cancellationToken) : null;

        var output = new List<ProjectProcurementTrackingItem>(published.Count);
        foreach (var line in published.Where(line => line.IsPurchase).OrderBy(item => item.BomKind).ThenBy(item => item.Item.Sequence).ThenBy(item => item.Item.Id))
        {
            var material = line.IsDemandCanceled || line.Item.OutsidePurchaseOrigin is not null ? null : await materials.FindMaterialBySourceBomItemAsync(line.Item.Id, cancellationToken);
            var materialCode = Clean(material?.U9ItemCode) ?? Clean(material?.MaterialCode) ?? line.Item.DrawingNumber.Trim();
            // Project the BOM once. The material aggregation joins PRs, POs, receipts and reviews together.
            output.Add(new ProjectProcurementTrackingItem(
                output.Count + 1,
                root.Code,
                subprojectCode,
                materialCode,
                line.Item.Name,
                Clean(line.Item.Specification) ?? Clean(material?.Specification),
                Clean(line.Item.Remark),
                Clean(line.Item.Brand) ?? Clean(material?.Brand),
                line.Quantity,
                line.BomKind,
                line.PackageNumbers,
                [], "", null, [], "", 0, 0, null, null, null, 0, 0, [])
            {
                IsDemandCanceled = line.IsDemandCanceled,
                Files = line.Files,
                FilesFromCurrentBom = line.FilesFromCurrentBom,
                ImpactStage = line.Item.ImpactStage,
                AssemblyStartDate = assemblyStartDate,
                CommissioningStartDate = commissioningStartDate
            });
        }

        if (liveMaterialCodes is not null)
        {
            var allowed = output.Where(row => liveMaterialCodes.Contains(row.MaterialCode)).ToArray();
            if (allowed.Select(row => row.MaterialCode).Distinct(StringComparer.OrdinalIgnoreCase).Count() != liveMaterialCodes.Count)
                throw new PdmConflictException("清单中有物料已不属于当前项目的备料范围，请重新打开清单后再同步。");
            var configuration = await RequireConfigurationAsync(cancellationToken);
            var settings = await procurement.GetSettingsAsync(cancellationToken);
            var policy = policies is null ? null : await policies.ReadAsync("procurement", null, cancellationToken);
            using var requestTimeout = new U9SyncRequestTimeout(policy);
            var idleLimit = TimeSpan.FromMinutes(Math.Clamp(policy?.TimeoutMinutes ?? (tuning ?? new()).IdleMinutes, 1, 1440));
            using var idle = new CancellationTokenSource(idleLimit, timeProvider);
            using var read = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, idle.Token);
            var scope = new ProcurementListScope(root.Code, subprojectCode, liveMaterialCodes);
            var timings = new U9ProcurementTimings();
            var upstream = await QueryAsync(configuration, settings.QueryPath, [scope.QueryCode], read.Token,
                () => idle.CancelAfter(idleLimit), timings, null, scope);
            read.Token.ThrowIfCancellationRequested();
            EnsureSuccessful(upstream);
            if (!await repository.HasProjectReadAccessAsync(projectId, actor, role, cancellationToken))
                throw new UnauthorizedAccessException("当前用户没有该项目的备料查看权限。");
            var readAt = timeProvider.GetUtcNow();
            var liveRows = upstream.Rows.Select(row => ToLiveSnapshot(row, readAt)).ToArray();
            var items = ProcurementTrackingAggregation.Group(allowed, liveRows, reviews);
            return new(projectId, root.Code, subprojectCode, items, readAt, null, published.Count > 0);
        }

        var manufacturing = new List<ProjectProcurementTrackingItem>();
        var manufacturingDay = SupplyRules.Day(timeProvider.GetUtcNow());
        var records = production is not null && releases.Any(p => p.State == ReleasePackageState.Published
            && p.Scope is ReleaseScope.NonStandardWithDrawing or ReleaseScope.NonStandardLongLead or ReleaseScope.NonStandardSupplement)
            ? await production.ProcurementAsync(projectId, actor, role, cancellationToken) : [];
        var trackProgress = production is not null && project.OrganizationId.HasValue && TenantContext.CompanyId == project.OrganizationId;
        var follow = trackProgress && await CanReadFollowupAsync(projectId, actor, cancellationToken);
        var covered = new HashSet<Guid>();
        var coveredItems = new HashSet<Guid>();
        foreach (var record in records)
        {
            var package = releases.FirstOrDefault(p => p.Id == record.State.ReleasePackageId);
            if (package is null) continue;
            var frozen = ProductionDrawingQuantities.FrozenItems(package).ToDictionary(i => i.Id);
            foreach (var part in ManufacturingProcurementTracking.SplitByLine(record.State))
            {
                var line = part.Lines[0];
                covered.UnionWith(line.SourceTrackingIds);
                coveredItems.UnionWith(line.SourceBomItemIds);
                var item = line.SourceBomItemIds.Select(id => frozen.GetValueOrDefault(id)).OfType<BomItem>()
                    .MinBy(i => i.Sequence);
                manufacturing.Add(ManufacturingProcurementTracking.Row(root, project, package, line, part, item, assemblyStartDate, commissioningStartDate, manufacturingDay, follow));
            }
        }
        foreach (var line in published.Where(line => !line.IsPurchase && !covered.Contains(line.Item.ReleaseTrackingId) && !coveredItems.Contains(line.Item.Id)))
        {
            var package = releases.Where(p => p.State == ReleasePackageState.Published && line.PackageNumbers.Split('、').Contains(p.Number))
                .OrderByDescending(p => p.PublishedAt).First();
            var delivery = package.BomItemDeliveryOverrides.GetValueOrDefault(line.Item.Id);
            var pending = new ProductionLine(line.Item.Id, BomReleaseAggregation.MaterialKey(line.Item), [line.Item.Id],
                line.Item.Specification ?? "", line.Item.Name, line.Item.Revision, line.Item.Unit, line.Quantity,
                delivery?.Priority ?? package.DrawingPriority, delivery?.RequiredOn ?? package.DrawingRequiredOn,
                line.Item.Material, line.Item.SurfaceTreatment, line.Item.HeatTreatment, line.Item.SourceDocumentId) { MaterialCode = line.Item.DrawingNumber };
            manufacturing.Add(ManufacturingProcurementTracking.Row(root, project, package, pending, null, line.Item, assemblyStartDate, commissioningStartDate));
        }
        var rows = ProcurementTrackingAggregation.Group(output, sourceRows, reviews).Concat(manufacturing)
            .Select((row, index) => row with { Sequence = index + 1 }).ToArray();
        var canReview = checkReviewAccess && rows.Any(row => row.ReturnLines.Count > 0)
            && await CanReviewAsync(projectId, actor, cancellationToken);
        // 同项目中出完的行保留原时间，不能由排序后的第一行决定整个项目的刷新时间。
        var snapshotAt = sourceRows.Max(row => (DateTimeOffset?)row.RefreshedAt) ?? latestRun?.SnapshotAt;
        var purchasePackages = published.Where(line => line.IsPurchase)
            .SelectMany(line => line.PackageNumbers.Split('、')).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var lastPublication = releases.Where(package => purchasePackages.Contains(package.Number))
            .Max(package => package.PublishedAt);
        return new ProjectProcurementTrackingResult(
            projectId,
            root.Code,
            subprojectCode,
            rows,
            snapshotAt,
            latestRun?.Status is U9InventorySyncStatus.Failed or U9InventorySyncStatus.Interrupted
                ? latestRun.LastError ?? Interrupted : null,
            published.Count > 0 || manufacturing.Count > 0)
        {
            ManufacturingVersion = trackProgress && project.OrganizationId is Guid organization
                ? (follow ? "1" : "0") + ManufacturingRevision.Stamp(records.Where(r => r.State.CompanyId == organization)
                    .Select(r => new ManufacturingRevision(r.State.ReleasePackageId, r.RowVersion)), manufacturingDay) : null,
            ManufacturingReadAt = manufacturing.Count > 0 ? timeProvider.GetUtcNow() : null,
            ProcurementSyncStatus = latestRun?.Status.ToString(),
            SnapshotPredatesRelease = snapshotAt < lastPublication,
            CanConfirmReturns = canReview
        };
    }

    private async Task<bool> CanReviewAsync(Guid projectId, string actor, CancellationToken ct)
    {
        var grants = await AuthorizationPolicy.ReadProjectGrantAsync(repository, projectId, actor, ct);
        return grants is not null && grants.Allows(PermissionCodes.ProjectContentView)
            && grants.Allows(ProjectCenterPermissions.Tab("procurement")) && grants.Allows(ProjectCenterPermissions.Write)
            && grants.Allows(PermissionCodes.ProjectProcurementReturnEdit);
    }

    public async Task SaveReturnReviewAsync(Guid projectId, ProcurementReturnReviewRequest request,
        string actor, UserRole role, CancellationToken cancellationToken)
    {
        if (!await CanReviewAsync(projectId, actor, cancellationToken))
            throw new UnauthorizedAccessException("当前账号无权核实本项目的采购退货。");
        var view = await ReadProjectAsync(projectId, actor, role, cancellationToken);
        var item = view.Items.SingleOrDefault(row => row.ReturnLines.Count > 0
            && string.Equals(row.MaterialCode.Trim(), request.MaterialCode?.Trim(), StringComparison.OrdinalIgnoreCase));
        var line = item?.ReturnLines.SingleOrDefault(row =>
            string.Equals(row.OrganizationCode, request.OrganizationCode, StringComparison.OrdinalIgnoreCase)
            && string.Equals(row.PoLineId, request.PoLineId, StringComparison.OrdinalIgnoreCase));
        if (item is null || line is null)
            throw new PdmRuleException("本项目的当前需求中没有对应的有效采购行，请刷新后核对。");
        ProcurementReturnCoverage.Validate(request, line);
        var review = new ProcurementReturnReview(Guid.NewGuid(), projectId, line.OrganizationCode, item.MaterialCode.Trim(),
            line.PoLineId, line.EvidenceKey, request.Status, request.ReturnedQuantity, request.ConfirmedReplacementQuantity,
            request.Note?.Trim() ?? "", actor, timeProvider.GetUtcNow());
        if (!await procurement.SaveReturnReviewAsync(review, request.ReviewId, line.SnapshotRunId, cancellationToken))
            throw new PdmRuleException("采购快照或退货核实记录已更新，请刷新后重新核对。");
    }

    private static DateOnly? StageStartDate(ProjectPlan? plan, string stage)
    {
        var effective = plan?.ChangeDraftSource ?? plan;
        var starts = effective?.Tasks.Where(task => task.Stage == stage).Select(task => task.PlannedStart).ToArray() ?? [];
        return starts.Length == 0 ? null : starts.Min();
    }

    public async Task<U9ProcurementSyncSettings> GetSettingsAsync(
        string actor,
        UserRole role,
        CancellationToken cancellationToken)
    {
        await RequireManageAsync(actor, role, cancellationToken);
        var settings = await procurement.GetSettingsAsync(cancellationToken);
        return settings with { QueryPath = ProcurementQueryPath(settings.QueryPath) };
    }

    public async Task<U9ProcurementSyncRun?> GetLatestRunAsync(CancellationToken cancellationToken)
    {
        var run = await procurement.GetLatestRunAsync(cancellationToken);
        if (run?.Status == U9InventorySyncStatus.Interrupted) return run with { LastError = Interrupted };
        return run is not { Status: U9InventorySyncStatus.Failed, LastError: not null } ? run : run with { LastError = FailureHint(run.LastError) };
    }

    public async Task<U9ProcurementSyncSettings> UpdateSettingsAsync(
        bool autoSyncEnabled,
        int syncIntervalMinutes,
        string queryPath,
        string actor,
        UserRole role,
        CancellationToken cancellationToken)
    {
        await RequireManageAsync(actor, role, cancellationToken);
        if (syncIntervalMinutes is < 15 or > 1440)
            throw new PdmRuleException("项目采购与出入库自动同步间隔必须在15分钟到24小时之间。");
        var normalizedPath = ProcurementQueryPath(Required(queryPath, "采购查询接口路径"));
        if (!normalizedPath.StartsWith("/webapi/", StringComparison.OrdinalIgnoreCase))
            throw new PdmRuleException("采购查询接口路径必须以/webapi/开头。");
        var now = timeProvider.GetUtcNow();
        var current = await procurement.GetSettingsAsync(cancellationToken);
        var saved = await procurement.SaveSettingsAsync(current with
        {
            AutoSyncEnabled = autoSyncEnabled,
            SyncIntervalMinutes = syncIntervalMinutes,
            QueryPath = normalizedPath,
            UpdatedBy = actor,
            UpdatedAt = now
        }, cancellationToken);
        await repository.AppendAuditAsync(new AuditEntry(
            Guid.NewGuid(), now, actor, "u9.procurement.settings.update", nameof(U9ProcurementSyncSettings), "u9c",
            $"项目采购与出入库自动同步：{(autoSyncEnabled ? "启用" : "关闭")}；间隔：{syncIntervalMinutes}分钟；查询路径：{normalizedPath}。"), cancellationToken);
        return saved;
    }

    public async Task DemandProjectViewAsync(Guid projectId, string actor, UserRole role, CancellationToken cancellationToken)
    {
        _ = await repository.FindProjectAsync(projectId, cancellationToken)
            ?? throw new PdmNotFoundException("项目不存在。");
        if (!await repository.HasProjectReadAccessAsync(projectId, actor, role, cancellationToken))
            throw new UnauthorizedAccessException("当前用户没有项目查看权限。");
    }

    public async Task<IReadOnlyList<BomFileReference>> ListPublishedFilesAsync(Guid projectId, string materialCode, string actor, UserRole role, CancellationToken ct)
    {
        await DemandProjectViewAsync(projectId, actor, role, ct);
        var code = Clean(materialCode) ?? throw new PdmRuleException("请指定要查看图纸附件的物料编码。");
        var lines = await ListPublishedBomAsync(projectId, await repository.ListReleasePackagesAsync(projectId, ct), ct);
        var files = new List<BomFileReference>();
        foreach (var line in lines.Where(line => line.IsPurchase))
        {
            var material = line.IsDemandCanceled || line.Item.OutsidePurchaseOrigin is not null ? null : await materials.FindMaterialBySourceBomItemAsync(line.Item.Id, ct);
            var purchaseCode = Clean(material?.U9ItemCode) ?? Clean(material?.MaterialCode) ?? line.Item.DrawingNumber.Trim();
            if (string.Equals(code, purchaseCode, StringComparison.OrdinalIgnoreCase)) files.AddRange(line.Files);
        }
        return files.DistinctBy(file => file.Id).ToArray();
    }

    public async Task<MaterialAttachmentDownload> DownloadPublishedFileAsync(Guid projectId, string materialCode, Guid fileId, string actor, UserRole role, CancellationToken ct)
    {
        var reference = (await ListPublishedFilesAsync(projectId, materialCode, actor, role, ct)).FirstOrDefault(file => file.Id == fileId)
            ?? throw new PdmNotFoundException("该采购件的已发布BOM未引用此文件。");
        if (bomFiles is null) throw new PdmRuleException("图纸附件服务暂不可用，请联系管理员。");
        return await bomFiles.OpenReferenceAsync(projectId, reference, actor, ct);
    }

    public async Task<U9ProcurementSyncRun> SynchronizeAsync(
        string actor,
        string triggerKind,
        CancellationToken cancellationToken,
        U9ProcurementTimings? timings = null,
        string? projectCode = null,
        int? documentDays = null,
        int documentBand = 0)
    {
        timings ??= new U9ProcurementTimings();
        using var total = timings?.Measure("Total");
        var startedAt = timeProvider.GetUtcNow();
        var run = new U9ProcurementSyncRun(Guid.NewGuid(), Required(triggerKind, "触发方式"),
            U9InventorySyncStatus.Running, 0, 0, 0, null, startedAt, null) { DocumentBand = documentBand };
        if (timings is not null) timings.RunId = run.Id;
        using (timings?.Measure("Start"))
            await procurement.SaveRunAsync(run, cancellationToken);
        ProcurementReadCycle? cycle = null;
        try
        {
            U9MaterialIntegrationConfiguration configuration;
            U9ProcurementSyncSettings settings;
            using (timings?.Measure("Settings"))
            {
                configuration = await RequireConfigurationAsync(cancellationToken);
                settings = await procurement.GetSettingsAsync(cancellationToken);
            }
            var policy = policies is null ? null : await policies.ReadAsync("procurement", null, cancellationToken);
            using var requestTimeout = new U9SyncRequestTimeout(policy);
            var partitioned = policies is not null;
            string[] Codes(IReadOnlyList<Project> headers) => ProcurementSyncScope.Select(headers, startedAt,
                policy ?? new(), partitioned ? triggerKind : "Full", projectCode);
            IReadOnlyList<Project> projects;
            string[] projectCodes;
            using (timings?.Measure("Projects"))
            {
                projects = await repository.ListProjectHeadersAsync(cancellationToken);
                projectCodes = Codes(projects);
            }
            timings?.SetProjects(projectCodes.Length);
            if (projectCodes.Length == 0)
                throw new PdmRuleException(NoProjects);
            var sourceOptions = tuning ?? new U9ProcurementSyncTuning();
            var options = new U9ProcurementSyncTuning
            {
                IdleMinutes = policy?.TimeoutMinutes ?? sourceOptions.IdleMinutes,
                FullCheckHours = policy?.FullCheckHours ?? sourceOptions.FullCheckHours,
                Resume = policy?.Resume ?? sourceOptions.Resume,
                ReadSlot = triggerKind switch { "ScheduledActive" => 2, "ScheduledOrdinary" => 3, _ => 1 },
                UseVersionIndex = sourceOptions.UseVersionIndex, PageSize = sourceOptions.PageSize,
                ScopeBatchSize = sourceOptions.ScopeBatchSize, ShipmentBatchSize = sourceOptions.ShipmentBatchSize,
                SnapshotBatchSize = sourceOptions.SnapshotBatchSize, MaxConcurrentQueries = sourceOptions.MaxConcurrentQueries
            };
            if (procurement is IProcurementReadStore store &&
                ProcurementQueryPath(settings.QueryPath).TrimEnd('/').Equals("/webapi/CommonEntity/Query", StringComparison.OrdinalIgnoreCase))
            {
                using var prepare = timings?.Measure("Resume");
                var scope = ProcurementReadCycle.Scope(configuration, settings.QueryPath, projectCodes, options);
                cycle = await store.BeginReadAsync(run.Id, scope, settings.CurrentSnapshotRunId, startedAt, options, cancellationToken);
                if (cycle.Slot is 2 or 3 && triggerKind is "ScheduledActive" or "ScheduledOrdinary")
                {
                    var at = cycle.StartedAt ?? startedAt;
                    var last = cycle.Full ? null : await store.LastCompletedReviewAsync(triggerKind, cancellationToken);
                    var schedule = (policy ?? new()).CompletedDocumentSchedule;
                    // 未完成的轮次不推进复核时间。续传沿用原轮开始时间，跨过复核点后在下一轮复核。
                    var review = cycle.Full || last is null || schedule.Next(last, at) <= at;
                    cycle = cycle with { ReviewCompleted = review };
                    if (!review && cycle.Baseline is Guid baseline)
                        cycle = cycle with { ReuseIssuedAsync = (rows, ct) => ReuseIssuedAsync(store, baseline,
                            configuration.OrganizationCode.Trim(), projects, projectCodes, rows, ct) };
                }
                if (documentDays.HasValue)
                {
                    var today = DateOnly.FromDateTime((cycle.StartedAt ?? startedAt).ToOffset(U9SyncSchedule.BeijingOffset).DateTime);
                    cycle = cycle with { DocumentFrom = today.AddDays(1 - documentDays.Value), DocumentThrough = today,
                        PrioritizeOpenDocuments = policy?.TrackOpenDocuments ?? true };
                }
                timings?.SetCycle(cycle);
            }
            // 大项目和多批来源行可能持续超过一个调度周期。每页校验完成才重置空闲计时。
            var idleLimit = TimeSpan.FromMinutes(Math.Clamp(options.IdleMinutes, 1, 1440));
            using var idle = new CancellationTokenSource(idleLimit, timeProvider);
            using var read = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, idle.Token);
            U9ProcurementQueryResult result;
            using (timings?.Measure("Read"))
                result = await QueryAsync(configuration, settings.QueryPath, projectCodes, read.Token,
                    () => idle.CancelAfter(idleLimit), timings, cycle);
            read.Token.ThrowIfCancellationRequested();
            EnsureSuccessful(result);
            if (cycle is not null)
            {
                using var verify = timings?.Measure("Verify");
                var current = await procurement.GetSettingsAsync(cancellationToken);
                var source = await RequireConfigurationAsync(cancellationToken);
                if (current.CurrentSnapshotRunId != cycle.Baseline ||
                    ProcurementReadCycle.Scope(source, current.QueryPath,
                        Codes(await repository.ListProjectHeadersAsync(cancellationToken)), options) != cycle.ScopeKey)
                    throw new PdmRuleException(ScopeChanged);
            }
            var refreshedAt = timeProvider.GetUtcNow();
            run = run with
            {
                Status = U9InventorySyncStatus.Succeeded,
                SourceRowCount = result.Rows.Count,
                StoredRowCount = result.Rows.Count,
                ProjectCount = projectCodes.Length,
                DocumentBand = documentBand,
                CompletedAt = refreshedAt,
                SnapshotAt = refreshedAt,
                ReadCycle = cycle is null ? null : cycle with { ReuseIssuedAsync = null },
                SavedProgress = timings?.Progress(run.Id),
                // 日期只限制近期明细请求。旧行仍按全范围清单核对，补录、撤销和冲销也必须提交。
                RefreshScope = partitioned ? new(projectCodes, configuration.OrganizationCode, null, (policy ?? new()).TrackOpenDocuments) : null
            };
            using (timings?.Measure("Snapshot"))
                await procurement.ReplaceSnapshotAsync(run.Id, result.Rows, refreshedAt, cancellationToken, run);
            U9SyncTrace.MarkCommitted();
            if (timings is not null) timings.Committed = true;
        }
        catch (Exception exception)
        {
            using var failure = timings?.Measure("Failure");
            await procurement.SaveRunAsync(run with
            {
                Status = exception is OperationCanceledException ? U9InventorySyncStatus.Interrupted : U9InventorySyncStatus.Failed,
                LastError = exception switch
                {
                    OperationCanceledException => Interrupted,
                    HttpRequestException => Unavailable,
                    ProcurementBatchesPendingException pending => pending.Message,
                    _ => FailureHint(exception.Message)
                },
                CompletedAt = timeProvider.GetUtcNow(),
                SavedProgress = timings?.Progress(run.Id)
            }, CancellationToken.None);
            throw;
        }
        // 快照和成功状态已经提交。后续审计异常只报诊断，不能将该批次改为失败。
        using var audit = timings?.Measure("Audit");
        await repository.AppendAuditAsync(new AuditEntry(
            Guid.NewGuid(), run.CompletedAt!.Value, actor, run.ReadCycle?.Full == false ? "u9.procurement.incremental-sync" : "u9.procurement.full-sync", nameof(U9ProcurementSyncRun), run.Id.ToString(),
            $"U9C 项目采购与出入库{run.SavedProgress?.Mode ?? "全量核对"}，源明细{run.SourceRowCount}，项目范围{run.ProjectCount}，核对完成后已切换快照，未写入 U9C。"), CancellationToken.None);
        return run;
    }

    private const string ScopeChanged = "项目范围或连接配置已变更。已保留上次采购快照，下次同步将按最新范围重新核对。";
    private const string Interrupted = "采购刷新已中断或超时。请核对上次同步时间，稍后重新刷新。";
    private const string Unavailable = "暂时无法连接 U9C 采购服务。请检查网络和服务状态后重新刷新。";
    private const string NoProjects = "未读取到启用的项目号，本轮未更新采购快照。请核对项目范围后重新刷新。";
    private const string Authentication = "U9C 认证未通过。请联系管理员核对连接配置和账号状态。";
    private const string InvalidData = "U9C 采购明细读取不完整，未切换快照。请核对接口返回后重新刷新。";
    private const string SyncFailure = "采购同步未完成。请稍后刷新，若仍失败请联系管理员核对同步日志。";

    // 兼容旧记录。接口返回、原始网络和数据库异常仅供服务端诊断。
    private static string FailureHint(string detail) => detail switch
    {
        Interrupted or Unavailable or NoProjects or Authentication or InvalidData or SyncFailure or ScopeChanged => detail,
        _ when detail.StartsWith("有 ", StringComparison.Ordinal)
            && detail.EndsWith(ProcurementBatchesPendingException.MessageSuffix, StringComparison.Ordinal)
            && detail.Length > 2 + ProcurementBatchesPendingException.MessageSuffix.Length
            && int.TryParse(detail.AsSpan(2, detail.Length - 2 - ProcurementBatchesPendingException.MessageSuffix.Length), out var count)
            && count > 0 => detail,
        _ when detail.StartsWith("未读取到启用的项目号", StringComparison.Ordinal) => NoProjects,
        _ when detail.Contains("无法连接到已配置的U9C地址", StringComparison.Ordinal) => Unavailable,
        _ when detail.Contains("请求超时", StringComparison.Ordinal) => Interrupted,
        _ when detail.StartsWith("U9C认证", StringComparison.Ordinal) || detail.StartsWith("U9C连接尚未", StringComparison.Ordinal) => Authentication,
        _ when detail.StartsWith("U9C采购", StringComparison.Ordinal) || detail.StartsWith("U9C出入库", StringComparison.Ordinal) => InvalidData,
        _ => SyncFailure
    };

    private static PublishedBomLine[] PublishedDemand(IReadOnlyList<ReleasePackage> releases)
    {
        var packages = releases
            .Where(package => package.State == ReleasePackageState.Published && package.PublishedAt.HasValue)
            .OrderBy(package => package.PublishedAt ?? package.CreatedAt)
            .ToArray();
        var lines = new List<PublishedBomLine>();
        AddCategory(lines, packages, "标准件", package => package.Scope is ReleaseScope.StandardFormal or ReleaseScope.StandardSupplement or ReleaseScope.LegacyCombined,
            package => package.StandardBomSnapshot, ReleaseScope.StandardLongLead, retainCanceled: true);
        AddCategory(lines, packages, "非标件", package => package.Scope is ReleaseScope.NonStandardWithDrawing or ReleaseScope.NonStandardSupplement or ReleaseScope.LegacyCombined,
            package => package.NonStandardBomSnapshot, ReleaseScope.NonStandardLongLead);
        AddCategory(lines, packages, "电气件", package => package.Scope is ReleaseScope.ElectricalFormal or ReleaseScope.ElectricalSupplement or ReleaseScope.LegacyCombined,
            package => package.ElectricalBomSnapshot, ReleaseScope.ElectricalLongLead, retainCanceled: true);
        // 计划外单的数量已是本次购买总量，不乘整套数，也不受后续正式版本替换。
        foreach (var purchase in packages.Where(p => p.Scope == ReleaseScope.PlannedOutsidePurchase).DistinctBy(p => p.Id))
            foreach (var row in EffectiveItems(OutsidePurchaseDetails.Rows(purchase)))
                lines.Add(new(row, row.Kind == BomKind.Standard ? "标准件" : row.Kind == BomKind.Electrical ? "电气件" : "非标件",
                    purchase.Number, row.Quantity));
        return lines
            .GroupBy(line => (line.Item.Id, line.BomKind, Material: BomReleaseAggregation.MaterialKey(line.Item)))
            .Select(group => new PublishedBomLine(
                group.Last().Item,
                group.Key.BomKind,
                string.Join("、", group.Select(item => item.PackageNumbers).Distinct(StringComparer.OrdinalIgnoreCase)),
                group.Sum(item => item.Quantity))
                { IsDemandCanceled = group.All(line => line.IsDemandCanceled), Files = group.SelectMany(line => line.Files).DistinctBy(file => file.Id).ToArray() })
            .ToArray();
    }

    private async Task<IReadOnlyList<PublishedBomLine>> ListPublishedBomAsync(Guid projectId, IReadOnlyList<ReleasePackage> releases, CancellationToken cancellationToken)
    {
        var published = PublishedDemand(releases);
        var currentImpactStages = new Dictionary<Guid, string?>();
        var currentStandardItems = new List<BomItem>();
        foreach (var kind in new[] { BomKind.Standard, BomKind.NonStandard, BomKind.Electrical })
        {
            foreach (var item in await repository.GetBomAsync(projectId, kind, cancellationToken))
            {
                if (item.DeletedAt is null) currentImpactStages[item.Id] = item.ImpactStage;
                if (kind == BomKind.Standard && item.DeletedAt is null) currentStandardItems.Add(item);
            }
        }
        // 原发布记录为空时，备料补显当前项目BOM附件；已有发布引用和取消需求保持原快照。
        var missingFileCodes = published.Where(line => !line.IsDemandCanceled && line.BomKind == "标准件" && line.Files.Count == 0)
            .Select(line => line.Item.DrawingNumber.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (bomFiles is not null && missingFileCodes.Count > 0)
        {
            var currentFiles = await bomFiles.CaptureAsync(EffectiveItems(currentStandardItems)
                .Where(item => missingFileCodes.Contains(item.DrawingNumber.Trim())).ToArray(), cancellationToken, refreshCurrent: true);
            var filesByCode = currentFiles.GroupBy(item => item.DrawingNumber.Trim(), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(group => group.Key, group => group.SelectMany(item => item.Files ?? []).DistinctBy(file => file.Id).ToArray(), StringComparer.OrdinalIgnoreCase);
            published = published.Select(line => !line.IsDemandCanceled && line.BomKind == "标准件" && line.Files.Count == 0
                && filesByCode.TryGetValue(line.Item.DrawingNumber.Trim(), out var files) && files.Length > 0
                    ? line with { Files = files, FilesFromCurrentBom = true } : line).ToArray();
        }
        return published
            .Select(line => !line.IsDemandCanceled && currentImpactStages.TryGetValue(line.Item.Id, out var impactStage)
                ? line with { Item = line.Item with { ImpactStage = impactStage } }
                : line)
            .ToArray();
    }

    private static void AddCategory(
        ICollection<PublishedBomLine> target,
        IReadOnlyList<ReleasePackage> packages,
        string label,
        Func<ReleasePackage, bool> isBaseline,
        Func<ReleasePackage, IReadOnlyList<BomItem>> items,
        ReleaseScope? longLeadScope,
        bool retainCanceled = false)
    {
        var history = retainCanceled ? packages.Where(package => isBaseline(package) || package.Scope == longLeadScope)
            .SelectMany(package => EffectiveItems(items(package)).Where(item => item.Quantity > 0)
                .Select(item => (Package: package, Item: item))).ToArray() : [];
        var historicalIds = history.Select(value => value.Item.Id).ToHashSet();
        var baseline = packages.LastOrDefault(package => isBaseline(package) && (items(package).Count > 0
            || package.SetSelection?.DemandQuantities is not null
            || retainCanceled && (package.Scope != ReleaseScope.LegacyCombined
                || package.ConfirmedRemovedBomItemIds.Any(historicalIds.Contains))));
        var current = new List<PublishedBomLine>();
        if (baseline is not null)
        {
            foreach (var item in EffectiveItems(items(baseline)).Where(item => !retainCanceled || baseline.DemandQuantity(item) > 0))
                current.Add(new(item, label, baseline.Number, baseline.DemandQuantity(item)) { Files = item.Files ?? [] });
            foreach (var (early, item) in ReleaseQuantityComparison.DeferredLongLead(baseline, packages))
                current.Add(new(item, label, early.Number, early.DemandQuantity(item)) { Files = item.Files ?? [] });
        }
        var baselineAt = baseline?.PublishedAt;
        foreach (var package in packages.Where(package => longLeadScope.HasValue && package.Scope == longLeadScope.Value
                     && (!baselineAt.HasValue || package.PublishedAt > baselineAt)))
            foreach (var item in EffectiveItems(items(package)).Where(item => !retainCanceled || item.Quantity > 0))
                current.Add(new(item, label, package.Number, package.DemandQuantity(item)) { Files = item.Files ?? [] });
        foreach (var line in current) target.Add(line);
        if (!retainCanceled || baseline is null) return;
        var active = current.Select(line => BomReleaseAggregation.MaterialKey(line.Item)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var removed in history.GroupBy(value => BomReleaseAggregation.MaterialKey(value.Item), StringComparer.OrdinalIgnoreCase)
                     .Where(group => !active.Contains(group.Key)))
        {
            var previous = removed.Last();
            target.Add(new(previous.Item, label, baseline.Number, 0)
            {
                IsDemandCanceled = true,
                Files = removed.Where(value => value.Package.Id == previous.Package.Id)
                    .SelectMany(value => value.Item.Files ?? []).DistinctBy(file => file.Id).ToArray()
            });
        }
    }

    private async Task<U9ProcurementQueryResult> QueryAsync(
        U9MaterialIntegrationConfiguration configuration,
        string queryPath,
        IReadOnlyCollection<string> projectCodes,
        CancellationToken cancellationToken,
        Action? pageRead, U9ProcurementTimings? timings, ProcurementReadCycle? cycle, ProcurementListScope? listScope = null)
    {
        var secret = secretProtector.Unprotect(configuration.ClientSecretCiphertext);
        var authentication = new U9AuthenticationRequest(
            configuration.BaseUrl,
            configuration.EnterpriseCode,
            configuration.OrganizationCode,
            configuration.UserCode,
            configuration.ClientId,
            secret);
        async Task<string> Authenticate(CancellationToken ct) => (await authenticationClient.AuthenticateAsync(authentication, ct)).Token;
        string token;
        using (timings?.Measure("Auth"))
            token = await Authenticate(cancellationToken);
        return await procurementClient.QueryProcurementAsync(
            configuration.BaseUrl, ProcurementQueryPath(queryPath), token,
            configuration.OrganizationCode, projectCodes, cancellationToken, Authenticate, pageRead, timings, cycle, listScope,
            listScope is null ? authentication : null);
    }

    private static U9ProcurementSnapshotRow ToLiveSnapshot(U9ProcurementSourceRow row, DateTimeOffset readAt) =>
        new(Guid.Empty, row.OrganizationCode, row.RecordKind, row.LineId, row.SourcePrLineId, row.DocumentNumber,
            row.LineNumber, row.LineStatus, row.IsCanceled, row.BusinessDate, row.MaterialCode, row.ItemName, row.Specification,
            row.Brand, row.ProjectCode, row.ProjectName, row.Subproject, row.RequestedQuantity, row.ApprovedQuantity,
            row.PurchaseQuantity, row.ArrivedQuantity, row.PurchaseRemark, row.DeliveryDate, row.LatestDeliveryDate, readAt)
        {
            OrderNetAmount = row.OrderNetAmount, SourcePoLineId = row.SourcePoLineId, SourceCreatedAt = row.SourceCreatedAt,
            BuyerName = row.BuyerName, MovementDate = row.MovementDate, MovementQuantity = row.MovementQuantity,
            MovementUnit = row.MovementUnit
        };

    private static string ProcurementQueryPath(string path) =>
        path.TrimEnd('/').Equals("/webapi/QueryCommon/QueryInfoBySql", StringComparison.OrdinalIgnoreCase)
            ? "/webapi/CommonEntity/Query" : path;

    private async Task<U9MaterialIntegrationConfiguration> RequireConfigurationAsync(CancellationToken cancellationToken)
    {
        var configuration = await materials.GetIntegrationConfigurationAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(configuration.BaseUrl)
            || string.IsNullOrWhiteSpace(configuration.EnterpriseCode)
            || string.IsNullOrWhiteSpace(configuration.OrganizationCode)
            || string.IsNullOrWhiteSpace(configuration.UserCode)
            || string.IsNullOrWhiteSpace(configuration.ClientId)
            || string.IsNullOrWhiteSpace(configuration.ClientSecretCiphertext))
            throw new PdmRuleException("U9C连接尚未完整配置，不能刷新采购跟踪状态。");
        return configuration;
    }

    private async Task RequireManageAsync(string actor, UserRole role, CancellationToken cancellationToken)
    {
        if (!await repository.HasUserPermissionAsync(actor, role, PermissionCodes.StorageSettingsManage, cancellationToken))
            throw new UnauthorizedAccessException("当前用户无权维护 U9C 项目采购与出入库同步设置。");
    }

    internal static ProcurementDocumentDetail Detail(U9ProcurementSnapshotRow row, string kind, string matchKind) => new(
        kind,
        row.DocumentNumber,
        row.LineNumber,
        DescribeStatus(row.RecordKind, row.LineStatus, row.IsCanceled),
        row.LineStatus,
        row.IsCanceled,
        row.RecordKind == U9ProcurementRecordKinds.PurchaseRequisition ? row.RequestedQuantity : row.PurchaseQuantity,
        row.ArrivedQuantity,
        row.PurchaseRemark,
        row.BusinessDate,
        row.DeliveryDate,
        row.LatestDeliveryDate,
        matchKind);


    internal static string DescribeStatus(string recordKind, int status, bool canceled)
    {
        if (canceled) return "已取消";
        // U9 native enums: PRStatusEnum / PODOCStatusEnum (zh-CN, verified 2026-09-09).
        return recordKind == U9ProcurementRecordKinds.PurchaseRequisition
            ? status switch { 0 => "开立", 1 => "核准中", 2 => "已核准", 3 => "自然关闭", 4 => "短缺关闭", 5 => "超额关闭", _ => $"状态{status}" }
            : status switch { 0 => "开立", 1 => "审核中", 2 => "已核准", 3 => "自然关闭", 4 => "短缺关闭", 5 => "超额关闭", _ => $"状态{status}" };
    }

    private static IEnumerable<BomItem> EffectiveItems(IEnumerable<BomItem> items) =>
        items.Where(BomReleaseAggregation.IsDemandItem);

    private static void EnsureSuccessful(U9ProcurementQueryResult result)
    {
        if (result.ResponseCode != 0 || !result.Success)
            throw new PdmRuleException($"U9C采购跟踪查询失败（ResCode={result.ResponseCode}）：{result.ResponseMessage ?? "未返回错误说明"}。");
    }

    private static string Required(string? value, string field)
    {
        var normalized = value?.Trim();
        return string.IsNullOrWhiteSpace(normalized) ? throw new PdmRuleException($"{field}不能为空。") : normalized;
    }

    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private sealed record PublishedBomLine(BomItem Item, string BomKind, string PackageNumbers, decimal Quantity)
    {
        // 计划外非标件已带受控图纸和采购料号，直接跟踪请购，不生成第二批生产任务。
        public bool IsPurchase => Item.OutsidePurchaseOrigin is not null || BomKind != "非标件";
        public bool IsDemandCanceled { get; init; }
        public IReadOnlyList<BomFileReference> Files { get; init; } = [];
        public bool FilesFromCurrentBom { get; init; }
    }
}
