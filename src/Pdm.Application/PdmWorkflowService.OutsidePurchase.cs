using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

public sealed record OutsidePurchaseInput(string ReasonCode, string? Detail, string? CostDepartment,
    IReadOnlyList<OutsidePurchaseInputLine> Items);

public sealed record OutsidePurchaseInputLine(Guid? BomItemId, Guid? MaterialId, BomKind Kind, decimal Quantity);

public sealed partial class PdmWorkflowService
{
    private const string OutsidePermission = "release.outside.create";

    private static string OutsideReasonLabel(string? code) => code switch
    {
        "repair" => "维修", "loss" => "丢失补购", "scrap" => "报废补购", "commissioning" => "调试",
        "customer" => "客户备件", "aftersales" => "售后", "tooling" => "工装", "trial" => "试验",
        "other" => "其他", _ => throw new PdmRuleException("请选择计划外购买原因。")
    };

    private static void RequireOutsideOwner(ReleasePackage package, string actor)
    {
        if (package.Scope == ReleaseScope.PlannedOutsidePurchase
            && !string.Equals(package.PlannedOutsidePurchase?.CreatedBy, actor, StringComparison.OrdinalIgnoreCase))
            throw new UnauthorizedAccessException("只能操作本人创建的计划外购买申请。");
    }

    public async Task<ReleasePackage> SaveOutsidePurchaseAsync(Guid projectId, Guid? packageId, OutsidePurchaseInput input,
        string actor, UserRole role, CancellationToken ct)
    {
        var grant = await RequireReleaseScopeAsync(projectId, ReleaseScope.PlannedOutsidePurchase, actor, OutsidePermission, ct);
        await RequireProjectWorkAsync(projectId, ct);
        var project = await repository.FindProjectAsync(projectId, ct) ?? throw new PdmNotFoundException("项目不存在。");
        ReleasePackage? prior = null;
        if (packageId.HasValue)
        {
            prior = await repository.FindReleasePackageAsync(packageId.Value, ct);
            if (prior?.ProjectId != projectId || prior.Scope != ReleaseScope.PlannedOutsidePurchase)
                throw new PdmNotFoundException("当前项目中没有此计划外购买申请。");
            RequireOutsideOwner(prior, actor);
            if (prior.State != ReleasePackageState.Draft) throw new PdmConflictException("仅能修改草稿，请先撤回申请。");
            RequireOutsideRows(grant, OutsidePurchaseDetails.Rows(prior).Select(row => row.Kind));
        }
        var label = OutsideReasonLabel(input.ReasonCode);
        var detail = input.Detail?.Trim() ?? "";
        var department = input.CostDepartment?.Trim() ?? "";
        if (input.ReasonCode == "other" && detail.Length == 0) throw new PdmRuleException("选择其他原因时，请填写购买说明。");
        if (detail.Length > 500 || department.Length > 100) throw new PdmRuleException("购买说明不能超过500字，费用归属不能超过100字。");
        var rows = await ResolveOutsideRowsAsync(projectId, input with { Detail = detail, CostDepartment = department },
            grant, actor, role, ct);
        var now = timeProvider.GetUtcNow();
        var number = prior?.Number ?? await repository.ReserveBusinessNumberAsync(
            $"PW-{ProjectNumberPolicy.BusinessCode(project)}-{now.ToOffset(TimeSpan.FromHours(8)):yyyyMMdd}-", ct);
        var draft = (prior ?? new ReleasePackage(Guid.NewGuid(), projectId, number, ReleasePackageState.Draft,
            null, "", "", [], now, null, null)) with
        {
            Scope = ReleaseScope.PlannedOutsidePurchase, CreatesManufacturingBaseline = false, LocksDocuments = false,
            ChangeNumber = number, ChangeReason = string.Join(" · ", new[] { "计划外购买", label, department, detail }.Where(x => x.Length > 0)),
            StandardBomSnapshot = rows.Where(item => item.Kind == BomKind.Standard).ToArray(),
            NonStandardBomSnapshot = rows.Where(item => item.Kind == BomKind.NonStandard).ToArray(),
            ElectricalBomSnapshot = rows.Where(item => item.Kind == BomKind.Electrical).ToArray(),
            SelectedBomItemIds = rows.Select(item => item.Id).ToArray()
        };
        if (historyProtection is not null) await historyProtection.CheckReleaseAsync(draft, ct);
        var saved = prior is null ? await repository.CreateReleasePackageAsync(draft, ct)
            : await repository.UpdateDraftReleasePackageAsync(draft, ct);
        await AuditAsync(actor, prior is null ? "outside-purchase.create" : "outside-purchase.edit",
            nameof(ReleasePackage), saved.Id.ToString(), $"{number}；{label}；{rows.Length}项", ct);
        return saved;
    }

    private static void RequireOutsideRows(AuthorizationPolicy.ProjectGrantSnapshot grant, IEnumerable<BomKind> kinds)
    {
        foreach (var kind in kinds.Distinct())
        {
            if (kind is not (BomKind.Standard or BomKind.NonStandard or BomKind.Electrical))
                throw new PdmRuleException("计划外购买仅支持标准件、非标件和电气件。");
            if (!grant.Allows(kind == BomKind.Electrical ? "bom.electrical.row.view" : "bom.mechanical.row.view"))
                throw new UnauthorizedAccessException("当前账号无权查看本项目中对应类别的 BOM 明细。");
        }
    }

    // 计划外申请既可引用 BOM 行，也可直接引用料品。按当前项目和类别核对历史原号、现号和来源行，
    // 避免改号或切换引用入口后丢失限制。临近终审、发布时也重新读取，不能依赖草稿中的显示状态。
    private sealed class OutsidePurchaseBom
    {
        public Dictionary<Guid, BomItem> Selectable { get; } = [];
        private readonly Dictionary<(BomKind, Guid), BomItem> restricted = [];
        private readonly Dictionary<(BomKind, string), BomItem> restrictedCodes = [];

        public void Add(BomItem row, bool selectable)
        {
            if (row.HistoricalOrigin is { IsRestricted: true } origin)
            {
                restricted[(row.Kind, row.Id)] = row;
                foreach (var code in new[] { origin.Code, row.DrawingNumber })
                    if (!string.IsNullOrWhiteSpace(code)) restrictedCodes[(row.Kind, code.Trim().ToUpperInvariant())] = row;
            }
            else if (selectable && row.DeletedAt is null && IsPublishableBomItem(row) && !row.IsPendingClassification && !row.IsManualUnmatched)
                Selectable[row.Id] = row;
        }

        public void RequireAllowed(int sequence, BomKind kind, Guid? sourceId, string? code)
        {
            var row = sourceId.HasValue ? restricted.GetValueOrDefault((kind, sourceId.Value)) : null;
            if (row is null && !string.IsNullOrWhiteSpace(code))
                row = restrictedCodes.GetValueOrDefault((kind, code.Trim().ToUpperInvariant()));
            if (row is not null)
                throw new PdmRuleException($"第{sequence}项：{HistoricalReleaseGuard.Issue(row)}");
        }
    }

    private async Task<OutsidePurchaseBom> ReadOutsidePurchaseBomAsync(Guid projectId, IEnumerable<BomKind> kinds,
        IReadOnlySet<BomKind>? referenced, CancellationToken ct)
    {
        var result = new OutsidePurchaseBom();
        foreach (var kind in kinds.Distinct())
        {
            var selectable = referenced?.Contains(kind) == true;
            var rows = selectable ? await repository.GetBomAsync(projectId, kind, ct)
                : await repository.GetBomItemsForUpdateAsync(projectId, kind, ct);
            foreach (var row in rows)
                if (row.ProjectId == projectId && row.Kind == kind) result.Add(row, selectable);
        }
        return result;
    }

    private async Task<BomItem[]> ResolveOutsideRowsAsync(Guid projectId, OutsidePurchaseInput input,
        AuthorizationPolicy.ProjectGrantSnapshot grant, string actor, UserRole role, CancellationToken ct)
    {
        if (input.Items is not { Count: > 0 } || input.Items.Any(row => row is null))
            throw new PdmRuleException("请至少选择一项购买物料。");
        RequireOutsideRows(grant, input.Items.Select(row => row.Kind));
        var materialIds = input.Items.Where(row => row.MaterialId.HasValue).Select(row => row.MaterialId!.Value).Distinct().ToArray();
        var masters = materialRepository ?? throw new PdmRuleException("料品主档服务不可用，请联系管理员。");
        if (materialIds.Length > 0 && !await repository.HasUserPermissionAsync(actor, role, PermissionCodes.MaterialView, ct)
            && !await repository.HasUserPermissionAsync(actor, role, PermissionCodes.BomEdit, ct)
            && !await repository.HasUserPermissionAsync(actor, role, PermissionCodes.StandardLibraryView, ct))
            throw new UnauthorizedAccessException("当前账号没有引用料品主档的权限。");
        var byId = materialIds.Length == 0 ? new Dictionary<Guid, PdmMaterial>()
            : (await masters.FindMaterialsByIdsAsync(materialIds, ct)).ToDictionary(m => m.Id);
        var working = await ReadOutsidePurchaseBomAsync(projectId, input.Items.Select(row => row.Kind),
            input.Items.Where(row => row.BomItemId.HasValue).Select(row => row.Kind).ToHashSet(), ct);
        var bom = working.Selectable;
        var nonStandardIds = input.Items.Where(row => row.Kind == BomKind.NonStandard && row.BomItemId.HasValue
            && bom.ContainsKey(row.BomItemId.Value)).Select(row => row.BomItemId!.Value).Distinct().ToArray();
        var linkedCodes = nonStandardIds.Length > 0
            ? await masters.FindMaterialCodesBySourceBomItemsAsync(nonStandardIds, ct) : new Dictionary<Guid, string>();
        string MasterCode(BomItem row) => linkedCodes.GetValueOrDefault(row.Id) ?? row.DrawingNumber.Trim();
        var codes = input.Items.Where(row => row.BomItemId.HasValue).Select(row => bom.GetValueOrDefault(row.BomItemId!.Value))
            .OfType<BomItem>().Select(MasterCode).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var byCode = codes.Length == 0 ? new Dictionary<string, PdmMaterial>()
            : (await masters.FindMaterialsByCodesAsync(codes, ct)).ToDictionary(m => m.MaterialCode, StringComparer.OrdinalIgnoreCase);
        var drawings = new Dictionary<(Guid Model, string Code), (Guid Package, Guid Version, string Revision)>();
        if (input.Items.Any(row => row.Kind == BomKind.NonStandard))
        {
            var history = await repository.ListReleasePackagesAsync(projectId, ct);
            foreach (var released in history.Where(p => p.ProjectId == projectId && p.State == ReleasePackageState.Published
                && IsDrawingBomRelease(p.Scope)).OrderByDescending(p => p.PublishedAt))
            {
                var bindings = (released.VersionBindings ?? []).Where(binding => binding.Publish
                    && binding.DrawingModelDocumentId.HasValue).ToLookup(binding => binding.DrawingModelDocumentId!.Value);
                foreach (var frozen in released.NonStandardBomSnapshot)
                {
                    if (frozen.SourceDocumentId is not Guid model || !IsPublishableBomItem(frozen)) continue;
                    var key = (model, frozen.DrawingNumber.Trim().ToUpperInvariant());
                    if (drawings.ContainsKey(key)) continue;
                    var matches = bindings[model].DistinctBy(binding => binding.VersionId).Take(2).ToArray();
                    if (matches.Length == 1)
                        drawings.Add(key, (released.Id, matches[0].VersionId, matches[0].Revision));
                    else if (matches.Length > 1) drawings.Add(key, (Guid.Empty, Guid.Empty, ""));
                }
            }
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<BomItem>(input.Items.Count);
        foreach (var line in input.Items)
        {
            var seq = result.Count + 1;
            if (line.Quantity <= 0 || decimal.Round(line.Quantity, 6) != line.Quantity || line.Quantity > 999999999999m)
                throw new PdmRuleException($"第{seq}项购买数量须为正数，最多保留6位小数，整数部分最多12位。");
            if (line.BomItemId.HasValue == line.MaterialId.HasValue)
                throw new PdmRuleException($"第{seq}项请从项目 BOM 或料品主档中选择一个来源。");
            var source = line.BomItemId is Guid rowId ? bom.GetValueOrDefault(rowId) : null;
            var master = source is null ? byId.GetValueOrDefault(line.MaterialId ?? Guid.Empty)
                : byCode.GetValueOrDefault(MasterCode(source));
            working.RequireAllowed(seq, line.Kind, line.BomItemId, master?.MaterialCode);
            if (line.BomItemId.HasValue && (source is null || source.Kind != line.Kind))
                throw new PdmConflictException($"第{seq}项已移除、分类不符或不属于当前项目，请重新选择。");
            var expected = line.Kind switch { BomKind.Standard => MaterialKind.Standard, BomKind.Electrical => MaterialKind.Electrical,
                _ => MaterialKind.NonStandard };
            if (master is not { ApprovalStatus: MaterialApprovalStatus.Approved, IsArchived: false } || master.Kind != expected
                || string.IsNullOrWhiteSpace(master.MaterialCode) || string.IsNullOrWhiteSpace(master.UnitCode))
                throw new PdmRuleException($"第{seq}项未找到分类相符且有效的正式料号，请核对料品主档。");
            if (master.U9IsEffective == false || !master.U9SyncConfirmed || string.IsNullOrWhiteSpace(master.U9ItemCode))
                throw new PdmRuleException($"第{seq}项料品已停用或尚未取得 U9C 正式料号，请先核对料品同步。");
            U9UnitCatalog.RequireWholeQuantity(line.Quantity, master.UnitCode, $"第{seq}项购买数量");
            if (!seen.Add(master.MaterialCode.Trim())) throw new PdmRuleException($"料号 {master.MaterialCode} 重复，请合并本次购买数量。");
            Guid? drawingPackage = null, drawingVersion = null;
            var revision = source?.Revision ?? "";
            if (line.Kind == BomKind.NonStandard)
            {
                if (source?.SourceDocumentId is not Guid model || !drawings.TryGetValue(
                    (model, master.MaterialCode.Trim().ToUpperInvariant()), out var frozen) || frozen.Version == Guid.Empty)
                    throw new PdmRuleException($"第{seq}项为非标件，请从项目 BOM 选择有受控发布图纸的物料。");
                (drawingPackage, drawingVersion, revision) = frozen;
            }
            result.Add(new BomItem(Guid.NewGuid(), projectId, line.Kind, seq, master.MaterialCode, master.Name,
                line.Quantity, master.UnitCode, master.Material, master.Specification, revision, true)
            {
                Brand = master.Brand, Source = "PlannedOutsidePurchase", SourceDocumentId = source?.SourceDocumentId,
                OutsidePurchaseOrigin = new(line.BomItemId, line.MaterialId, input.ReasonCode, input.Detail ?? "",
                    input.CostDepartment ?? "", actor, drawingPackage, drawingVersion)
            });
        }
        return result.ToArray();
    }

    private async Task CheckOutsideMasterStatusAsync(ReleasePackage package, CancellationToken ct)
    {
        var rows = OutsidePurchaseDetails.Rows(package).ToArray();
        var working = await ReadOutsidePurchaseBomAsync(package.ProjectId, rows.Select(row => row.Kind), null, ct);
        var masters = materialRepository ?? throw new PdmRuleException("料品主档服务不可用，请联系管理员。");
        var current = (await masters.FindMaterialsByCodesAsync(rows.Select(row => row.DrawingNumber).ToArray(), ct))
            .ToLookup(master => master.MaterialCode, StringComparer.OrdinalIgnoreCase);
        foreach (var row in rows)
        {
            working.RequireAllowed(row.Sequence, row.Kind, row.OutsidePurchaseOrigin?.BomItemId, row.DrawingNumber);
            var matches = current[row.DrawingNumber].ToArray();
            if (matches.Length != 1 || matches[0] is not { ApprovalStatus: MaterialApprovalStatus.Approved, IsArchived: false,
                    U9SyncConfirmed: true } || matches[0].U9IsEffective == false || string.IsNullOrWhiteSpace(matches[0].U9ItemCode)
                || matches[0].UnitCode != row.Unit || matches[0].Kind.ToString() != row.Kind.ToString()
                || row.OutsidePurchaseOrigin?.MaterialId is Guid masterId && matches[0].Id != masterId)
                throw new PdmConflictException($"第{row.Sequence}项料号或单位已变化，请退回并重新核对计划外购买申请。");
        }
    }

    private async Task<ReleasePackage> SubmitOutsidePurchaseAsync(ReleasePackage package, Project project, string actor,
        UserRole role, AuthorizationPolicy.ProjectGrantSnapshot grant, CancellationToken ct)
    {
        RequireOutsideOwner(package, actor);
        var purchase = package.PlannedOutsidePurchase ?? throw new PdmConflictException("计划外购买明细缺失，请重新保存草稿。");
        var current = await ResolveOutsideRowsAsync(project.Id, new(purchase.ReasonCode, purchase.Detail, purchase.CostDepartment,
            purchase.Items.Select(row => new OutsidePurchaseInputLine(row.BomItemId, row.MaterialId, row.Kind, row.Quantity)).ToArray()),
            grant, actor, role, ct);
        var snapshot = OutsidePurchaseDetails.Rows(package).OrderBy(row => row.Sequence);
        if (!snapshot.Zip(current).All(pair => pair.First.DrawingNumber == pair.Second.DrawingNumber
                && pair.First.Name == pair.Second.Name && pair.First.Brand == pair.Second.Brand
                && pair.First.Specification == pair.Second.Specification && pair.First.Unit == pair.Second.Unit
                && pair.First.OutsidePurchaseOrigin == pair.Second.OutsidePurchaseOrigin))
            throw new PdmConflictException("购买物料或受控图纸已变化，请重新核对并保存草稿。");
        var template = (await repository.GetSystemSettingsAsync(ct)).ApprovalWorkflows.ForPlannedOutsidePurchase();
        var tasks = await BuildApprovalTasksAsync(package.Id, template, project, actor, ct,
            new Dictionary<string, object?> { ["ReleaseScope"] = package.Scope.ToString(),
                ["ChangeReason"] = package.ChangeReason, ["ItemCount"] = current.Length });
        if (tasks.Count < 2 || tasks[0].Assignee != actor) throw new PdmRuleException("请配置计划外购买的提交人自检及后续审批节点。");
        package = package with { WorkflowCode = template.Code, WorkflowVersion = template.Version,
            EmergencyRoleCodes = template.EmergencyRoleCodes, ApprovalTasks = tasks };
        var submitted = await repository.SubmitReleasePackageAsync(package.Id, actor, ct, expectedPackage: package);
        await AuditAsync(actor, "outside-purchase.submit", nameof(ReleasePackage), package.Id.ToString(), package.Number, ct);
        await NotifyPendingReleaseApprovalAsync(submitted, package.State == ReleasePackageState.Rejected, ct);
        if (workflowNotifications is not null) await workflowNotifications.CaptureReleaseAsync(submitted, ct, restart: true);
        return submitted;
    }
}
