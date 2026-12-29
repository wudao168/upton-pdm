using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

public sealed class ProjectBudgetService(IPdmRepository repository, IProjectBudgetRepository budgets,
    IU9ProcurementRepository procurement, TimeProvider timeProvider, IMaterialRepository materials, ProjectWorkGate? workGate = null)
{
    public async Task<ProjectBudgetView> GetAsync(Guid projectId, string actor, UserRole role, CancellationToken ct)
    {
        var project = await repository.FindProjectAsync(projectId, ct) ?? throw new PdmNotFoundException("项目不存在。");
        var grants = await AuthorizationPolicy.ReadProjectGrantsAsync(repository, [projectId], [project], actor, ct,
            includeApplicationRootForPermission: PermissionCodes.ProjectOriginalBudgetView);
        var permission = RequireBudgetRead(grants.GetValueOrDefault(projectId));
        var access = ProjectFinancialAccessPolicy.Read(permission);
        var originalBudget = await ReadOriginalBudgetAsync(permission, grants.GetValueOrDefault(permission.Resource.Root.Id), ct);
        return await ReadBudgetAsync(permission, access, ct, originalBudget, includeSummaryAmountAccess: true);
    }

    internal Task<ProjectBudgetView> ReadWorkbenchBudgetAsync(AuthorizationPolicy.ProjectGrantSnapshot grants, CancellationToken ct)
    {
        var permission = RequireBudgetRead(grants);
        if (!permission.Allows(ProjectCenterPermissions.Tab("budget")))
            throw new UnauthorizedAccessException("当前账号没有该项目预算页的查看权限。");
        return ReadBudgetAsync(permission, ProjectFinancialAccessPolicy.Read(permission), ct);
    }

    internal async Task<ProjectBudgetView?> ReadReportBudgetAsync(AuthorizationPolicy.ProjectGrantSnapshot? grants,
        IReadOnlyDictionary<Guid, IReadOnlyList<ProjectSettlementLine>> settlements, CancellationToken ct)
    {
        var permission = RequireBudgetRead(grants);
        var access = ProjectFinancialAccessPolicy.Read(permission);
        return access.IsDepartmentScoped ? null : await ReadBudgetAsync(permission, access, ct, approvedSettlements: settlements);
    }

    private static AuthorizationPolicy.ProjectGrantSnapshot RequireBudgetRead(AuthorizationPolicy.ProjectGrantSnapshot? grants)
    {
        if (grants is null || !grants.Allows(PermissionCodes.ProjectContentView)) throw new UnauthorizedAccessException("当前账号没有项目内容查看权限。");
        if (!grants.Allows(PermissionCodes.ProjectBudgetView)) throw new UnauthorizedAccessException("当前账号没有预算查看权限。");
        return grants;
    }

    private async Task<bool> CanSupplementSettlementAsync(AuthorizationPolicy.ProjectGrantSnapshot grants, CancellationToken ct) =>
        grants.Allows(ProjectCenterPermissions.Tab("budget")) && grants.Allows(PermissionCodes.ProjectBudgetSettlementView)
        && await repository.HasUserPermissionAsync(grants.Resource.User.Username, grants.Resource.User.Role, PermissionCodes.ProjectApplicationSubmit, ct);

    private async Task<ProjectBudgetView> ReadBudgetAsync(AuthorizationPolicy.ProjectGrantSnapshot grants, ProjectFinancialAccess access,
        CancellationToken ct, OriginalBudget? originalBudget = null, bool includeSummaryAmountAccess = false,
        IReadOnlyDictionary<Guid, IReadOnlyList<ProjectSettlementLine>>? approvedSettlements = null)
    {
        var project = grants.Resource.Project;
        var projectId = project.Id;
        var root = grants.Resource.Root;
        var budget = await budgets.FindAsync(projectId, ct) ?? new(projectId, ProjectBudgetCategories.All.Select(category => new ProjectBudgetLine(category)).ToArray());
        var reserve = grants.Allows(PermissionCodes.ProjectBudgetReserve);
        var canWrite = grants.Allows(ProjectCenterPermissions.Write);
        var canEditActual = canWrite && grants.Allows(PermissionCodes.ProjectBudgetActualEdit);
        var canEdit = canWrite && grants.Allows(PermissionCodes.ProjectBudgetEdit);
        var amountAccess = includeSummaryAmountAccess
            ? ProjectBudgetAmountAccess.Read(grants, canEdit, canEditActual && access.Actual)
            : default;
        var sources = access.Actual || access.Departments.Count > 0
            ? await procurement.ListForProjectAsync(root.Code, project.ParentProjectId is null ? null : project.Code, ct) : [];
        var purchaseOrders = sources.Where(row => row.RecordKind == U9ProcurementRecordKinds.PurchaseOrder && !row.IsCanceled).ToArray();
        var nonstandard = purchaseOrders.Length > 0 ? await repository.GetBomAsync(projectId, BomKind.NonStandard, ct) : [];
        var materialCodes = await materials.FindMaterialCodesBySourceBomItemsAsync(nonstandard.Select(item => item.Id).ToArray(), ct);
        var nonstandardCodes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in nonstandard)
        {
            nonstandardCodes.Add(materialCodes.GetValueOrDefault(item.Id) ?? item.DrawingNumber);
        }
        var orders = purchaseOrders
            .DistinctBy(row => (row.OrganizationCode, row.LineId)).Select(row =>
            {
                var key = $"{row.OrganizationCode}:{row.LineId}";
                var category = budget.OrderCategories?.GetValueOrDefault(key)
                    ?? (nonstandardCodes.Contains(row.MaterialCode) ? "Nonstandard" : "Standard");
                return new ProjectBudgetOrder(key, row.DocumentNumber, row.LineNumber, row.MaterialCode, row.ItemName, row.OrderNetAmount, category);
            }).ToArray();
        var visibleLines = budget.Lines;
        if (amountAccess.Any && visibleLines.Count < ProjectBudgetCategories.All.Length)
        {
            var present = visibleLines.Select(line => line.Category).ToHashSet(StringComparer.Ordinal);
            visibleLines = [..visibleLines, ..ProjectBudgetCategories.All.Where(category => !present.Contains(category))
                .Select(category => new ProjectBudgetLine(category))];
        }
        var rows = visibleLines.Select(line => NormalizeLegacyActual(NormalizeLegacyBudget(line), budget.ManualActualAmounts)).Where(line => reserve || line.Category != ProjectBudgetCategories.Reserve).Select(line =>
        {
            var matching = orders.Where(order => order.Category == line.Category).ToArray();
            decimal? orderAmount = matching.Length == 0 ? null : matching.All(order => order.Amount.HasValue) ? matching.Sum(order => order.Amount!.Value) : null;
            return Calculate(line, orderAmount, matching.Any(order => order.Amount is null)) with
            {
                OriginalBudgetAmount = originalBudget?.Amounts?.GetValueOrDefault(line.Category)
            };
        }).ToArray();
        var additions = originalBudget?.Amounts is null ? [] : originalBudget.RootAdditions ?? budget.Additions;
        var canViewSettlement = grants.Allows(PermissionCodes.ProjectBudgetSettlementView);
        IReadOnlyList<ProjectSettlementLine> settlementLines = [];
        if (canViewSettlement)
        {
            approvedSettlements ??= await ProjectApplicationSettlements.ReadApprovedAsync(repository, [project], ct);
            settlementLines = ProjectApplicationSettlements.ProjectLines(project, budget, approvedSettlements);
        }
        var settlementAmount = ProjectApplicationSettlements.Total(settlementLines);
        var canViewBonusRate = grants.Allows(PermissionCodes.ProjectBudgetBonusRateEdit);
        var canEditBonusRate = canWrite && canViewBonusRate;
        var result = new ProjectBudgetView(projectId, rows, Total(rows.Select(row => row.BudgetAmount)), Total(rows.Select(row => row.ActualAmount)),
            Total(rows.Select(row => row.EstimatedAmount)), Overrun(rows), canEdit || canEditActual, reserve,
            budget.RowVersion, budget.UpdatedBy, budget.UpdatedAt, orders, canEdit && access.Budget, canEditActual, ReadNotes(budget).Where(note => reserve || note.Category != ProjectBudgetCategories.Reserve).ToArray(), settlementLines, settlementAmount, canViewBonusRate ? budget.BonusRate : null,
            ProjectApplicationSettlements.BonusAmount(settlementAmount, budget.BonusRate), CanEditBonus: canEditBonusRate, CanViewSettlement: canViewSettlement)
        {
            CanAddNote = access.CanAddNote,
            SettlementFromApplication = canViewSettlement && approvedSettlements?.GetValueOrDefault(projectId)?.Count > 0,
            CanEditSettlement = includeSummaryAmountAccess && canViewSettlement && settlementLines.Count == 0
                && approvedSettlements?.GetValueOrDefault(projectId)?.Count == 0
                && await CanSupplementSettlementAsync(grants, ct),
            CanViewOriginalBudget = originalBudget is not null,
            OriginalBudgetSourceProjectCode = originalBudget?.SourceProjectCode,
            Additions = additions,
            BalanceReserve = originalBudget is { SourceProjectCode: null, Amounts: not null } && reserve && access.Budget
                && (originalBudget.Amounts.Values.Any(v => v.HasValue) || additions.Count != 0),
            CanCompleteAdjustment = project.IsActive && project.ParentProjectId is null && additions.Any(e => e.HandledAt is null)
                && BudgetAdditions.CanAdjust(grants, additions.Any(e => e.HandledAt is null && e.Category == ProjectBudgetCategories.Reserve))
                && (workGate is null || !(await workGate.ReadAsync([project], ct)).ContainsKey(projectId))
        };
        if (access.CanMaintainBudget && canEdit)
            result = result with { Departments = grants.Resource.Directory.Units
                .Where(unit => unit.IsActive && unit.OrganizationId == project.OrganizationId && unit.Kind == OrganizationUnitKind.Department)
                .OrderBy(unit => unit.SortOrder).Select(unit => new ProjectBudgetDepartment(unit.Id, unit.Name)).ToArray() };
        return access.Filter(result, amountAccess);
    }

    private sealed record OriginalBudget(IReadOnlyDictionary<string, decimal?>? Amounts, string? SourceProjectCode = null,
        IReadOnlyList<BudgetAddition>? RootAdditions = null);

    private async Task<OriginalBudget?> ReadOriginalBudgetAsync(AuthorizationPolicy.ProjectGrantSnapshot grants,
        AuthorizationPolicy.ProjectGrantSnapshot? rootGrants, CancellationToken ct)
    {
        if (!grants.Allows(PermissionCodes.ProjectOriginalBudgetView)) return null;

        var project = grants.Resource.Project;
        var root = grants.Resource.Root;
        if (root.OrganizationId is not Guid companyId || project.OrganizationId != companyId) return null;
        if (root.SourceApplicationId is not Guid applicationId || root.ParentProjectId is not null
            || repository is not IProjectApplicationRepository applications)
            return new OriginalBudget(null);

        if (rootGrants is null || !rootGrants.Allows(PermissionCodes.ProjectOriginalBudgetView)) return null;

        var application = await applications.FindApplicationAsync(applicationId, companyId, ct);
        if (application is null || application.ProjectId != root.Id || !application.HasApprovedProject())
            return new OriginalBudget(null);
        var submitted = application.Data.Input.BudgetAmounts ?? new Dictionary<string, decimal?>();

        if (root.Id == project.Id) return new OriginalBudget(submitted);

        var rootAccess = ProjectFinancialAccessPolicy.Read(rootGrants);
        var rootBudget = await budgets.FindAsync(root.Id, ct);
        HashSet<string>? departmentCategories = null;
        if (rootAccess.IsOriginalBudgetDepartmentScoped)
        {
            departmentCategories = (rootBudget?.Lines ?? [])
                .Where(line => rootAccess.OriginalBudgetFor(line.DepartmentId))
                .Select(line => line.Category).ToHashSet(StringComparer.Ordinal);
        }

        var rootReserve = rootGrants.Allows(PermissionCodes.ProjectBudgetReserve);
        var visible = submitted.Where(pair => (rootReserve || pair.Key != ProjectBudgetCategories.Reserve)
                && (departmentCategories is null || departmentCategories.Contains(pair.Key)))
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
        return new OriginalBudget(visible, root.Code, (rootBudget?.Additions ?? [])
            .Where(e => (rootReserve || e.Category != ProjectBudgetCategories.Reserve)
                && (departmentCategories is null || departmentCategories.Contains(e.Category))).ToArray());
    }

    public async Task<(string FileName, byte[] Content)> DownloadBudgetAdditionAsync(Guid projectId, Guid entryId,
        string actor, UserRole role, CancellationToken ct)
    {
        var view = await GetAsync(projectId, actor, role, ct);
        var rootId = view.OriginalBudgetSourceProjectCode is null ? projectId
            : ProjectWorkGate.RootId(await repository.FindProjectAsync(projectId, ct) ?? throw new PdmNotFoundException("项目不存在。"));
        return await BudgetAdditions.DownloadAsync(budgets, rootId, view.Additions, entryId, ct);
    }

    public async Task<ProjectBudgetView> SaveAsync(Guid projectId, SaveProjectBudgetCommand command, string actor, UserRole role, CancellationToken ct)
    {
        var project = await repository.FindProjectAsync(projectId, ct) ?? throw new PdmNotFoundException("项目不存在。");
        var projectGrants = await AuthorizationPolicy.ReadProjectGrantsAsync(repository, [projectId], [project], actor, ct);
        var grants = RequireBudgetRead(projectGrants.GetValueOrDefault(projectId));
        var access = ProjectFinancialAccessPolicy.Read(grants);
        var canEdit = access.CanMaintainBudget && grants.Allows(PermissionCodes.ProjectBudgetEdit);
        var canEditDetails = canEdit && access.Budget;
        var canEditActual = access.CanMaintainActual && grants.Allows(PermissionCodes.ProjectBudgetActualEdit);
        var separateAmounts = ProjectBudgetAmountAccess.Read(grants, legacyBudget: false, legacyActual: false);
        var amountAccess = ProjectBudgetAmountAccess.Read(grants, canEdit, canEditActual && access.Actual);
        if (!canEdit && !canEditActual && !amountAccess.Any)
            throw new UnauthorizedAccessException("当前账号无法维护本项目的预算或实际成本。请在权限中心按项目检查「项目预算」和「财务数据范围」。");
        if (command.Lines is null || command.Lines.Count == 0 || command.Lines.Select(line => line.Category).Distinct().Count() != command.Lines.Count
            || command.Lines.Any(line => !ProjectBudgetCategories.All.Contains(line.Category)))
            throw new PdmRuleException("预算分类无效或重复。");
        var reserve = grants.Allows(PermissionCodes.ProjectBudgetReserve);
        if (!reserve && command.Lines.Any(line => line.Category == ProjectBudgetCategories.Reserve))
            throw new UnauthorizedAccessException("当前账号没有本项目的风险预留维护权限。");
        if (!separateAmounts.Any && ProjectBudgetCategories.All
                .Any(category => (reserve || category != ProjectBudgetCategories.Reserve) && !command.Lines.Any(line => line.Category == category)))
            throw new PdmRuleException("请填写完整的预算分类。");

        var current = await budgets.FindAsync(projectId, ct);
        var stored = (current?.Lines ?? []).ToDictionary(line => line.Category, StringComparer.Ordinal);
        var lines = ProjectBudgetCategories.All.ToDictionary(category => category, category =>
            NormalizeLegacyActual(NormalizeLegacyBudget(stored.GetValueOrDefault(category) ?? new ProjectBudgetLine(category)),
                current?.ManualActualAmounts ?? true), StringComparer.Ordinal);
        var departmentChanges = new List<Guid>();
        foreach (var submitted in command.Lines)
        {
            var previous = lines[submitted.Category];
            var line = PrepareSummaryLine(submitted, previous, access, amountAccess, canEdit, canEditActual);
            if (line.DepartmentId != previous.DepartmentId)
            {
                if (!canEditDetails) throw new UnauthorizedAccessException("仅有预算维护权限的负责人可调整费用归属部门。");
                if (line.DepartmentId is Guid departmentId) departmentChanges.Add(departmentId);
            }
            lines[submitted.Category] = line with { Note = previous.Note };
        }
        if (departmentChanges.Count > 0)
        {
            var directory = await repository.GetOrganizationDirectoryAsync(ct);
            if (departmentChanges.Any(department => !directory.Units.Any(unit => unit.Id == department
                && unit.OrganizationId == project.OrganizationId && unit.Kind == OrganizationUnitKind.Department && unit.IsActive)))
                throw new PdmRuleException("费用归属部门必须是当前公司内的启用部门。");
        }
        if (command.OrderCategories?.Any(pair => pair.Value is not ("Standard" or "Nonstandard" or "Equipment")) == true)
            throw new PdmRuleException("采购订单只能归入标准件、非标件或外购设备。");
        if (!canEditDetails && command.OrderCategories is { Count: > 0 } orderChanges)
        {
            var view = await ReadBudgetAsync(grants, access, ct);
            if (orderChanges.Any(pair => view.Orders.FirstOrDefault(order => order.Key == pair.Key)?.Category != pair.Value))
                throw new UnauthorizedAccessException("当前账号没有采购订单分类维护权限。");
        }
        var updatedLines = lines.Values.Select(line =>
        {
            if (!canEditDetails && !amountAccess.BudgetFor(line.Category) && stored.TryGetValue(line.Category, out var previous))
                return line with { BudgetAmount = previous.BudgetAmount, PlannedHours = previous.PlannedHours, HourlyRate = previous.HourlyRate };
            return ProjectBudgetCategories.Labor.Contains(line.Category) ? line with { PlannedHours = null } : line;
        }).ToArray();
        var now = timeProvider.GetUtcNow();
        var next = (current ?? new ProjectBudget(projectId, [])) with
        {
            Lines = updatedLines, UpdatedBy = actor, UpdatedAt = now, ManualActualAmounts = true,
            OrderCategories = canEditDetails ? command.OrderCategories : current?.OrderCategories
        };
        var completing = command.AdjustThroughId.HasValue;
        if (completing)
        {
            var pending = next.Additions.Where(e => e.HandledAt is null).ToArray();
            if (!BudgetAdditions.CanAdjust(grants, pending.Any(e => e.Category == ProjectBudgetCategories.Reserve)))
                throw new UnauthorizedAccessException("没有办理本项目预算调整待办的权限。");
            if (!project.IsActive || project.ParentProjectId is not null || pending.Length == 0
                || pending[^1].Id != command.AdjustThroughId || current?.RowVersion != command.ExpectedRowVersion)
                throw new PdmConflictException("待调整预算已变更，请刷新核对。");
            if (workGate is not null) await workGate.RequireRunningAsync(projectId, ct);
            var name = grants.Resource.User.DisplayName;
            next = next with { Additions = next.Additions.Select(e => e.HandledAt is null
                ? e with { HandledAt = now, HandledByName = string.IsNullOrWhiteSpace(name) ? "姓名待补充" : name } : e).ToArray() };
        }
        var updatingAmounts = updatedLines.Any(line => line.BudgetAmount !=
            NormalizeLegacyBudget(stored.GetValueOrDefault(line.Category) ?? new(line.Category)).BudgetAmount);
        if ((updatingAmounts || completing) && project.ParentProjectId is null && project.SourceApplicationId is Guid applicationId
            && project.OrganizationId is Guid company && repository is IProjectApplicationRepository applications)
        {
            var source = await applications.FindApplicationAsync(applicationId, company, ct);
            if (source?.ProjectId != project.Id || !source.HasApprovedProject())
                throw new PdmConflictException("无法核对主项目的立项预算，请检查立项关联后重试。");
            var baseline = source.Data.Input.BudgetAmounts;
            if (baseline?.Values.Any(v => v.HasValue) == true || next.Additions.Count != 0)
            {
                var remaining = BudgetAdditions.Total(baseline, next.Additions)
                    - updatedLines.Where(l => l.Category != ProjectBudgetCategories.Reserve).Sum(l => l.BudgetAmount ?? 0m);
                if (remaining < 0) throw new PdmRuleException("分配的执行预算超过最新立项总额，请调减金额后保存。");
                if (remaining > 1_000_000_000m) throw new PdmRuleException("风险预留超过10亿元，请调整费用分配。");
                next = next with { Lines = updatedLines.Select(l => l.Category == ProjectBudgetCategories.Reserve
                    ? l with { BudgetAmount = remaining } : l).ToArray() };
            }
        }
        else if (completing || updatingAmounts && next.Additions.Count > 0)
            throw new PdmConflictException("请核对主项目的立项关联后重试。");
        await budgets.SaveAsync(next, command.ExpectedRowVersion, ct, completing ? new(Pending: null) : null);
        return await GetAsync(projectId, actor, role, ct);
    }

    private static ProjectBudgetLine PrepareSummaryLine(ProjectBudgetLine line, ProjectBudgetLine previous,
        ProjectFinancialAccess access, ProjectBudgetAmountAccess amounts, bool canEdit, bool canEditActual)
    {
        line = line with
        {
            BudgetAmount = line.BudgetAmountOmitted ? previous.BudgetAmount : line.BudgetAmount,
            ActualAmount = line.ActualAmountOmitted ? previous.ActualAmount : line.ActualAmount,
            PlannedHours = line.PlannedHoursOmitted ? previous.PlannedHours : line.PlannedHours,
            HourlyRate = line.HourlyRateOmitted ? previous.HourlyRate : line.HourlyRate,
            BudgetAmountOmitted = false,
            ActualAmountOmitted = false,
            PlannedHoursOmitted = false,
            HourlyRateOmitted = false
        };
        var budgetAmount = amounts.BudgetFor(line.Category);
        // Preserve the existing broad reserve behavior in addition to the independently granted actual amount.
        var actualAmount = amounts.ActualFor(line.Category) || canEdit && access.Actual && line.Category == ProjectBudgetCategories.Reserve;
        if (!access.Budget)
        {
            if (!budgetAmount && ChangedVisibleAmount(line.BudgetAmount, previous.BudgetAmount)
                || ChangedVisibleAmount(line.PlannedHours, previous.PlannedHours) || ChangedVisibleAmount(line.HourlyRate, previous.HourlyRate))
                throw new UnauthorizedAccessException("当前账号不能提交此分类的预算金额或工时数据。");
            line = line with { BudgetAmount = budgetAmount ? line.BudgetAmount : previous.BudgetAmount,
                PlannedHours = previous.PlannedHours, HourlyRate = previous.HourlyRate };
        }
        if (!access.Actual)
        {
            if (!actualAmount && ChangedVisibleAmount(line.ActualAmount, previous.ActualAmount)
                || ChangedVisibleAmount(line.ActualHours, previous.ActualHours) || ChangedVisibleAmount(line.ActualHourlyRate, previous.ActualHourlyRate)
                || ChangedVisibleAmount(line.RemainingAmount, previous.RemainingAmount) || ChangedVisibleAmount(line.RemainingHours, previous.RemainingHours))
                throw new UnauthorizedAccessException("当前账号不能提交此分类的实际成本、预计成本或工时数据。");
            line = line with { ActualAmount = actualAmount ? line.ActualAmount : previous.ActualAmount,
                ActualHours = previous.ActualHours, ActualHourlyRate = previous.ActualHourlyRate,
                RemainingAmount = previous.RemainingAmount, RemainingHours = previous.RemainingHours };
        }
        if (line.DepartmentId is null && !access.BudgetFor(previous.DepartmentId) && !access.ActualFor(previous.DepartmentId))
            line = line with { DepartmentId = previous.DepartmentId };
        if (line.Note is null && (!access.BudgetFor(previous.DepartmentId) || !access.ActualFor(previous.DepartmentId)))
            line = line with { Note = previous.Note };

        if (!budgetAmount && line.BudgetAmount != previous.BudgetAmount)
            throw new UnauthorizedAccessException("当前账号没有此分类的预算金额编辑权限。");
        if (!actualAmount && line.ActualAmount != previous.ActualAmount)
            throw new UnauthorizedAccessException("当前账号没有此分类的实际金额编辑权限。");
        if (!canEditActual && line.Category != ProjectBudgetCategories.Reserve && line.ActualHours != previous.ActualHours)
            throw new UnauthorizedAccessException("当前账号没有实际工时维护权限。");
        if (!(canEdit && access.Budget) && (line with { BudgetAmount = previous.BudgetAmount, ActualAmount = previous.ActualAmount, ActualHours = previous.ActualHours }) != previous)
            throw new UnauthorizedAccessException("当前账号没有其他预算字段的维护权限。");

        decimal?[] values = [line.BudgetAmount, line.ActualAmount, line.RemainingAmount, line.PlannedHours, line.HourlyRate,
            line.ActualHours, line.ActualHourlyRate, line.RemainingHours];
        if (values.Any(value => value < 0 || value > 1_000_000_000m)) throw new PdmRuleException("金额和工时应在0至10亿之间。");
        if (line.Note?.Length > 500) throw new PdmRuleException("备注最多500字。");
        return line;
    }

    private static bool ChangedVisibleAmount(decimal? submitted, decimal? current) => submitted.HasValue && submitted != current;

    public async Task<ProjectBudgetView> AddNoteAsync(Guid projectId, AddProjectBudgetNoteCommand command, string actor, UserRole role, CancellationToken ct)
    {
        var project = await RequireReadAsync(projectId, actor, role, ct);
        var access = await ProjectFinancialAccessPolicy.ReadAsync(repository, project, actor, role, ct);
        if (!access.CanAddNote)
            throw new UnauthorizedAccessException("当前账号没有项目财务备注维护权限。");
        if (command.Category != "Assessment" && !ProjectBudgetCategories.All.Contains(command.Category)) throw new PdmRuleException("预算分类无效。");
        if (command.Category == ProjectBudgetCategories.Reserve && !await AuthorizationPolicy.CanAsync(repository, projectId, actor, PermissionCodes.ProjectBudgetReserve, ct))
            throw new UnauthorizedAccessException("当前账号没有本项目的风险预留权限。");
        var content = command.Content?.Trim();
        if (string.IsNullOrEmpty(content) || content.Length > 500) throw new PdmRuleException("备注内容应为1至500字。");
        var current = await budgets.FindAsync(projectId, ct) ?? new(projectId, ProjectBudgetCategories.All.Select(category => new ProjectBudgetLine(category)).ToArray(), ManualActualAmounts: true);
        var notes = ReadNotes(current).Append(new ProjectBudgetNote(Guid.NewGuid(), command.Category, content, actor, timeProvider.GetUtcNow())).ToArray();
        await budgets.SaveAsync(current with { Notes = notes, UpdatedBy = actor, UpdatedAt = timeProvider.GetUtcNow() }, command.ExpectedRowVersion, ct);
        return await GetAsync(projectId, actor, role, ct);
    }

    private static IEnumerable<ProjectBudgetNote> ReadNotes(ProjectBudget budget) =>
        (budget.Notes ?? []).Concat(budget.Lines.Where(line => !string.IsNullOrWhiteSpace(line.Note)
            && !(budget.Notes ?? []).Any(note => note.Category == line.Category && note.Id == Guid.Empty))
            .Select(line => new ProjectBudgetNote(Guid.Empty, line.Category, line.Note!, null, null)));

    public async Task<ProjectBudgetView> SaveSettlementAsync(Guid projectId, SaveProjectSettlementCommand command, string actor, UserRole role, CancellationToken ct)
    {
        var project = await RequireReadAsync(projectId, actor, role, ct);
        if (command.Lines is not { Count: > 0 }) throw new PdmRuleException("请填写结算明细，已确认的结算不能清空。");
        var grants = RequireBudgetRead((await AuthorizationPolicy.ReadProjectGrantsAsync(repository, [projectId], [project], actor, ct)).GetValueOrDefault(projectId));
        if (!await CanSupplementSettlementAsync(grants, ct))
            throw new UnauthorizedAccessException("需要立项申请权限及当前项目的预算、结算查看权限。");
        var approved = await ProjectApplicationSettlements.ReadApprovedAsync(repository, [project], ct);
        if (!approved.TryGetValue(projectId, out var original) || original.Count != 0)
            throw new PdmRuleException("仅可为立项时尚未填写结算的主项目补录结算。");
        var current = await budgets.FindAsync(projectId, ct) ?? new(projectId,
            ProjectBudgetCategories.All.Select(category => new ProjectBudgetLine(category)).ToArray(), ManualActualAmounts: true);
        if (current.SettlementLines is { Count: > 0 }) throw new PdmConflictException("项目结算已确认，请刷新后查看。");
        var lines = ProjectApplicationSettlements.Normalize(command.Lines, required: true);
        await budgets.SaveAsync(current with { SettlementLines = lines, UpdatedBy = actor, UpdatedAt = timeProvider.GetUtcNow() }, command.ExpectedRowVersion, ct);
        return await GetAsync(projectId, actor, role, ct);
    }

    public async Task<ProjectBudgetView> SaveBonusRateAsync(Guid projectId, SaveProjectBonusRateCommand command, string actor, UserRole role, CancellationToken ct)
    {
        await RequireReadAsync(projectId, actor, role, ct);
        if (!await AuthorizationPolicy.CanAsync(repository, projectId, actor, PermissionCodes.ProjectBudgetBonusRateEdit, ct)) throw new UnauthorizedAccessException("当前账号没有项目奖金比例维护权限。");
        if (command.Rate is < 0 or > .01m) throw new PdmRuleException("奖金比例应在0%至1%之间。");
        var current = await budgets.FindAsync(projectId, ct) ?? new(projectId, ProjectBudgetCategories.All.Select(category => new ProjectBudgetLine(category)).ToArray(), ManualActualAmounts: true);
        await budgets.SaveAsync(current with { BonusRate = command.Rate, UpdatedBy = actor, UpdatedAt = timeProvider.GetUtcNow() }, command.ExpectedRowVersion, ct);
        return await GetAsync(projectId, actor, role, ct);
    }

    internal async Task<Project> RequireReadAsync(Guid projectId, string actor, UserRole role, CancellationToken ct)
    {
        var project = await repository.FindProjectAsync(projectId, ct) ?? throw new PdmNotFoundException("项目不存在。");
        if (!await repository.HasProjectContentReadAccessAsync(projectId, actor, role, ct)) throw new UnauthorizedAccessException("当前账号没有项目内容查看权限。");
        if (!await AuthorizationPolicy.CanAsync(repository, projectId, actor, PermissionCodes.ProjectBudgetView, ct))
            throw new UnauthorizedAccessException("当前账号没有预算查看权限。");
        return project;
    }

    public static ProjectBudgetRow Calculate(ProjectBudgetLine line, decimal? orderAmount = null, bool missingOrderAmount = false)
    {
        var labor = ProjectBudgetCategories.Labor.Contains(line.Category);
        decimal? budget = line.BudgetAmount;
        decimal? actual = line.ActualAmount;
        decimal? remaining = labor ? Product(line.RemainingHours, line.ActualHourlyRate) : line.RemainingAmount;
        decimal? estimated = actual.HasValue && remaining.HasValue && !missingOrderAmount
            ? Math.Max(actual.Value, orderAmount ?? 0m) + remaining.Value : null;
        if (line.Category == ProjectBudgetCategories.Reserve) estimated = actual;
        decimal? variance = budget.HasValue && estimated.HasValue ? estimated.Value - budget.Value : null;
        var alert = budget.HasValue && (actual > budget || orderAmount > budget || estimated > budget) ? "Overrun"
            : !budget.HasValue || !estimated.HasValue ? "Incomplete"
            : budget > 0 && estimated >= budget * .9m ? "Warning" : "Normal";
        return new(line, budget, actual, orderAmount, estimated, variance, alert);
    }
    private static ProjectBudgetLine NormalizeLegacyBudget(ProjectBudgetLine line) => ProjectBudgetCategories.Labor.Contains(line.Category) && line.PlannedHours.HasValue
        ? line with { BudgetAmount = line.BudgetAmount ?? Product(line.PlannedHours, line.HourlyRate), PlannedHours = null }
        : line;
    private static ProjectBudgetLine NormalizeLegacyActual(ProjectBudgetLine line, bool manual) => !manual && ProjectBudgetCategories.Labor.Contains(line.Category)
        ? line with { ActualAmount = line.ActualAmount ?? Product(line.ActualHours, line.ActualHourlyRate) } : line;
    private static decimal? Product(decimal? hours, decimal? rate) => hours.HasValue && rate.HasValue ? decimal.Round(hours.Value * rate.Value, 2) : null;
    private static decimal? Total(IEnumerable<decimal?> values) { var items = values.ToArray(); return items.All(value => value.HasValue) ? items.Sum(value => value!.Value) : null; }
    private static decimal? Overrun(ProjectBudgetRow[] rows)
    {
        var budget = Total(rows.Select(row => row.BudgetAmount));
        var estimate = Total(rows.Select(row => row.EstimatedAmount));
        return budget.HasValue && estimate.HasValue ? Math.Max(estimate.Value - budget.Value, 0) : null;
    }
}
