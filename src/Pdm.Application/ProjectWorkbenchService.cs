using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

public sealed record WorkbenchBudget(decimal? Budget, decimal? Actual, decimal? Ordered, decimal? Estimated, decimal? Variance);
public sealed record WorkbenchProcurement(bool Published, int PendingOrder, int Missing, int Delayed, DateTimeOffset? RefreshedAt, string? SyncError);
public sealed record WorkbenchQuality(string State, int Total, int Pending, int Failed, int Records, int Unconfirmed);
public sealed record WorkbenchProject(Project Project, ProjectPlan? Plan, string PlanState, WorkbenchBudget? Budget,
    WorkbenchProcurement? Procurement, WorkbenchQuality? Quality, IReadOnlyList<string> Warnings, bool CanRegisterRisk, int? CompletionPercent, bool CanMaintainRecord = false, int? OplOpenCount = null);
public sealed record ProjectRiskIdentity(Guid Id, string Code, string? BusinessStatus, DateOnly? DeliveryDate);
public sealed record ProjectRiskProcurement(int Delayed, IReadOnlyList<ProjectRiskMaterial> Items);
public sealed record ProjectRiskMaterial(int Sequence, string MaterialCode, string MaterialName, string? Specification,
    decimal? Quantity, DateOnly? RequiredOn, DateOnly? ExpectedOn, IReadOnlyList<string> PurchaseOrders, string? ReleasePackageNumber);
public sealed record ProjectRiskRelease(string State, string Scope, bool LocksDocuments, string PreviewState,
    Guid Id, string Number, DateTimeOffset CreatedAt, string? Failure);
public sealed record ProjectRiskTask(Guid Id, string Name, string Stage, DateOnly PlannedStart, DateOnly PlannedFinish, DateOnly? ActualFinish,
    string Status, IReadOnlyList<Guid> PredecessorTaskIds);
public sealed record ProjectRiskStage(string Code, bool? ParticipatesInDelivery);
public sealed record ProjectRiskPlan(string ApprovalStatus, DateOnly PlannedFinish, IReadOnlyList<ProjectRiskTask> Tasks, IReadOnlyList<ProjectRiskStage> Stages);
public sealed record ProjectRiskOverviewProject(ProjectRiskIdentity Project, ProjectRiskPlan? Plan, ProjectRiskProcurement? Procurement,
    IReadOnlyList<ProjectRiskRelease> Releases, bool Incomplete);

public sealed record WorkbenchView(string Key, string Label);
public sealed record ProjectWorkbench(IReadOnlyList<WorkbenchView> Views, string View, DateTimeOffset UpdatedAt,
    IReadOnlyList<WorkbenchProject> Projects, IReadOnlyList<ProjectWorkbenchRisk> Risks, IReadOnlyList<string>? Scopes = null);
public sealed record ProjectWorkbenchRisk(Guid Id, Guid ProjectId, string Title, string Impact, string Owner, DateOnly DueDate,
    string Severity, string CreatedBy, DateTimeOffset CreatedAt, bool Closed = false, string? ClosedBy = null, DateTimeOffset? ClosedAt = null, bool CanClose = false);
public interface IProjectWorkbenchRiskRepository
{
    Task<IReadOnlyList<ProjectWorkbenchRisk>> ListAsync(IReadOnlyList<Guid> projectIds, CancellationToken ct);
    Task<ProjectWorkbenchRisk?> FindAsync(Guid id, CancellationToken ct);
    Task SaveAsync(ProjectWorkbenchRisk risk, CancellationToken ct);
}

public static class WorkbenchScope
{
    public static readonly WorkbenchView[] Views = [new("division", "事业部经理"), new("manager", "项目经理"), new("engineer", "工程师"),
        new("procurement", "采购"), new("production", "生产"), new("sales", "销售"), new("quality", "质量")];
    public static bool Same(string? left, string right) => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
    public static bool Contains(string? users, string actor) => (users ?? "").Split(['、', ',', '，', ';', '；'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Any(user => Same(user, actor));
    public static bool Manager(Project project, string actor) => Same(project.PrimaryProjectManager, actor) || project.CollaborativeProjectManagers.Any(user => Same(user, actor));
    public static bool Engineer(Project project, string actor) => Same(project.DesignLead, actor) || project.DesignLeads.Concat(project.Designers).Any(user => Same(user, actor));
    public static HashSet<Guid> ManagedUnits(OrganizationDirectory directory, string actor)
    {
        var units = directory.Units.Where(unit => unit.IsActive && (TenantContext.CompanyId == null || unit.OrganizationId == TenantContext.CompanyId)).ToArray();
        var active = units.Select(unit => unit.Id).ToHashSet();
        var ids = directory.Managers.Where(item => active.Contains(item.UnitId)
            && (Same(item.PrimaryManager, actor) || item.CollaborativeManagers.Any(user => Same(user, actor)))).Select(item => item.UnitId).ToHashSet();
        bool changed;
        do { changed = false; foreach (var unit in units) if (unit.ParentUnitId is Guid parent && ids.Contains(parent)) changed |= ids.Add(unit.Id); } while (changed);
        return ids;
    }
    public static WorkbenchView[] Available(IReadOnlyCollection<string> permissions)
        => Views.Where(view => permissions.Contains("workbench.all") || permissions.Contains("workbench.view." + view.Key)).ToArray();

    public static bool Matches(string view, Project root, IReadOnlyList<Project> family, string actor, bool administrator,
        IReadOnlySet<Guid> managedUnits, IReadOnlyDictionary<Guid, ProjectPlan> plans, ProjectContactInformation? contacts)
    {
        if (administrator) return true;
        return view switch
        {
            "division" => root.ExecutionUnitId is Guid unit && managedUnits.Contains(unit),
            "manager" => family.Any(project => Manager(project, actor)),
            "engineer" => family.Any(project => Engineer(project, actor) || project.PhaseOwners.Values.Any(people => Contains(people, actor)) || plans.TryGetValue(project.Id, out var plan) && (plan.ChangeDraftSource ?? plan).Tasks.Any(task => Contains(task.Assignee, actor))) || Contains(contacts?.PresalesPeople, actor),
            "sales" => Contains(contacts?.SalesPeople, actor),
            "procurement" or "production" or "quality" => true, // Already restricted to authorized projects in the active company.
            _ => false
        };
    }
}

public sealed class ProjectWorkbenchService(IPdmRepository repository, IProjectPlanningRepository planning,
    ProjectBudgetService budgets, U9ProcurementService procurement,
    IValidationPlanRepository quality, IQualityInspectionRepository inspections, IProjectWorkbenchRiskRepository risks, TimeProvider clock, IProjectOplRepository? opl = null)
{
    internal const string OplCountUnavailable = "开口问题数量暂时无法读取";
    private const string AllViewsPermission = "workbench.all";
    private static string ViewPermission(string key) => "workbench.view." + key;

    public async Task<ProjectWorkbench> GetAsync(string? requestedView, string actor, UserRole role, CancellationToken ct, string? scope = null, bool summaryOnly = false, Guid? projectId = null, bool calendarOnly = false)
        => (await GetWithAuthorizationAsync(requestedView, actor, role, ct, scope, summaryOnly, projectId, calendarOnly)).View;

    internal async Task<(ProjectWorkbench View, IReadOnlyDictionary<Guid, AuthorizationPolicy.ProjectGrantSnapshot> Authorization)> GetWithAuthorizationAsync(
        string? requestedView, string actor, UserRole role, CancellationToken ct, string? scope = null, bool summaryOnly = false,
        Guid? projectId = null, bool calendarOnly = false, OrganizationDirectory? directory = null)
    {
        var access = await ReadAccessAsync(actor, role, ct, projectId, directory);
        var view = await BuildAsync(access, requestedView, actor, role, ct, scope, summaryOnly, projectId, calendarOnly);
        return (view, access.Grants);
    }

    public sealed record ReadAccess(Project[] Projects, IReadOnlyDictionary<Guid, AuthorizationPolicy.ProjectGrantSnapshot> Grants,
        WorkbenchView[] Views, OrganizationDirectory Directory, bool CanViewAll);

    internal async Task<ReadAccess> ReadAccessAsync(string actor, UserRole role, CancellationToken ct,
        Guid? projectId = null, OrganizationDirectory? directory = null, IReadOnlyList<Project>? scopedHeaders = null)
    {
        var headersOnly = scopedHeaders is not null;
        var resources = scopedHeaders ?? await repository.ListProjectsForUserAsync(actor, role, ct);
        var projects = resources.Where(project => project.IsActive && (headersOnly || project.CanReadContent)).ToArray();
        if (projectId is Guid requestedId)
        {
            if (!projects.Any(project => project.Id == requestedId)) throw new UnauthorizedAccessException("无权读取该项目详情。");
            projects = projects.Where(project => project.Id == requestedId || project.RootProjectId == requestedId || project.ParentProjectId == requestedId).ToArray();
        }
        directory ??= await repository.GetOrganizationDirectoryAsync(ct);
        var authorization = await AuthorizationPolicy.ReadProjectGrantsAsync(repository, projects.Select(project => project.Id).ToArray(), resources, actor, ct, directory);
        projects = projects.Where(project => authorization.TryGetValue(project.Id, out var grant)
            && grant.Allows(PermissionCodes.ProjectContentView) && (!headersOnly || grant.Allows(PermissionCodes.ProjectView))).ToArray();
        if (headersOnly)
            projects = projects.Select(project => AuthorizationPolicy.ApplyCapabilities(authorization[project.Id])).ToArray();
        var viewPermissions = await repository.GetUserPermissionsAsync(actor, role, ct);
        var administrator = viewPermissions.Contains(AllViewsPermission);
        var views = WorkbenchScope.Available(viewPermissions);
        return new(projects, authorization, views, directory, administrator);
    }

    internal async Task<ProjectWorkbench> BuildAsync(ReadAccess access, string? requestedView, string actor, UserRole role, CancellationToken ct,
        string? scope = null, bool summaryOnly = false, Guid? projectId = null, bool calendarOnly = false,
        bool reporting = false)
    {
        var views = access.Views;
        var explicitView = !string.IsNullOrWhiteSpace(requestedView);
        var selected = explicitView ? requestedView! : views.FirstOrDefault()?.Key ?? "";
        if (selected.Length > 0 && !views.Any(view => view.Key == selected)) throw new UnauthorizedAccessException("无权使用该岗位视角。");
        var managedUnits = WorkbenchScope.ManagedUnits(access.Directory, actor);
        var scopes = new List<string> { "personal", "company" };
        if (access.CanViewAll || managedUnits.Count > 0) scopes.Add("division");
        if (views.Any(view => view.Key == "sales")) scopes.Add("sales");
        if (!string.IsNullOrWhiteSpace(scope) && !scopes.Contains(scope)) throw new UnauthorizedAccessException("无权使用该项目范围。");

        // Potential grants decide which views can be selected. Only the project snapshot authorizes a row.
        var enforceViewPermissions = explicitView || !calendarOnly;
        var viewPermission = ViewPermission(selected);
        bool CanViewAll(Project project) => enforceViewPermissions ? access.Grants[project.Id].Allows(AllViewsPermission) : access.CanViewAll;
        bool CanUseView(Project project) => !enforceViewPermissions
            || CanViewAll(project) || access.Grants[project.Id].Allows(viewPermission);
        var roleOnly = string.IsNullOrWhiteSpace(scope);
        var projects = explicitView || roleOnly && enforceViewPermissions
            ? access.Projects.Where(CanUseView).ToArray() : access.Projects;
        var plans = (projects.Length == 0 ? [] : await planning.ListPlansAsync(projects.Select(project => project.Id).ToArray(), ct))
            .Where(plan => !plan.IsDeleted).ToDictionary(plan => plan.ProjectId);
        var propagatedTasks = calendarOnly ? plans.Values.Select(plan => plan.ChangeDraftSource ?? plan)
            .Where(plan => plan.ApprovalStatus == ProjectPlanApprovalStatus.Approved).SelectMany(plan => plan.Tasks)
            .Where(task => task.SourceTaskId.HasValue).Select(task => task.SourceTaskId!.Value).ToHashSet() : [];
        var result = new List<WorkbenchProject>();
        // A company filter must not bypass the user's authorized workbench views.
        // A report already passed its own live organization and project checks.
        var checkViews = !reporting && !calendarOnly && !roleOnly && views.Length > 0;
        var projectsById = projects.ToDictionary(project => project.Id);
        foreach (var group in projects.GroupBy(project => (project.RootProjectId ?? project.ParentProjectId) is Guid rootId
            && projectsById.ContainsKey(rootId) ? rootId : project.Id))
        {
            var root = projectsById[group.Key];
            var family = group.ToArray();
            var commercial = access.Grants[root.Id].Resource.Contacts;
            var eligibleViews = checkViews
                ? views.Where(view => (!explicitView || view.Key == selected)
                    && WorkbenchScope.Matches(view.Key, root, family, actor, false, managedUnits, plans, commercial))
                    .Select(view => ViewPermission(view.Key)).ToArray() : [];
            var included = scope switch
            {
                "company" => true, // projects already passed repository and content-read authorization.
                "division" => root.ExecutionUnitId is Guid unitId && managedUnits.Contains(unitId),
                "personal" => family.Any(project => WorkbenchScope.Manager(project, actor) || WorkbenchScope.Engineer(project, actor)
                    || project.PhaseOwners.Values.Any(people => WorkbenchScope.Contains(people, actor))
                    || plans.TryGetValue(project.Id, out var personalPlan) && (personalPlan.ChangeDraftSource ?? personalPlan).Tasks.Any(task => WorkbenchScope.Contains(task.Assignee, actor)))
                    || WorkbenchScope.Contains(commercial?.SalesPeople, actor) || WorkbenchScope.Contains(commercial?.PresalesPeople, actor),
                "sales" => WorkbenchScope.Contains(commercial?.SalesPeople, actor),
                _ => WorkbenchScope.Matches(selected, root, family, actor, false, managedUnits, plans, commercial)
            };
            foreach (var project in family)
            {
                var unrestricted = CanViewAll(project);
                if (!included && !(roleOnly && unrestricted)) continue;
                // The ordinary project list may still show readable rows without a view grant.
                // Never attach the selected view's details to those rows.
                if (checkViews && !unrestricted && eligibleViews.Length == 0) continue;
                plans.TryGetValue(project.Id, out var plan);
                var effective = plan?.ChangeDraftSource ?? plan;
                var needsDeliveryDetails = !calendarOnly || NeedsCalendarDeliveryDetails(effective, propagatedTasks);
                var canReadViewDetails = !summaryOnly && CanUseView(project)
                    && (!checkViews || unrestricted || eligibleViews.Contains(viewPermission));
                var warnings = new List<string>();
                WorkbenchBudget? budget = null;
                WorkbenchProcurement? purchasing = null;
                WorkbenchQuality? acceptance = null;
                if (canReadViewDetails && !calendarOnly && projectId is null && (selected is "division" or "manager"))
                {
                    try
                    {
                        var value = await budgets.ReadWorkbenchBudgetAsync(access.Grants[project.Id], ct);
                        budget = new(value.BudgetAmount, value.ActualAmount, value.Orders.Count > 0 && value.Orders.All(order => order.Amount.HasValue) ? value.Orders.Sum(order => order.Amount!.Value) : null, value.EstimatedAmount, value.EstimatedAmount - value.BudgetAmount);
                    }
                    catch (UnauthorizedAccessException) { warnings.Add("预算无查看权限"); }
                    catch (Exception ex) when (ex is not OperationCanceledException) { warnings.Add("预算暂时无法读取"); }
                }
                if (canReadViewDetails && needsDeliveryDetails && (selected is "division" or "manager" or "procurement" or "production"))
                {
                    try
                    {
                        purchasing = await ReadProcurementSummaryAsync(project.Id, actor, role, ct);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException) { warnings.Add("采购跟踪暂时无法读取"); }
                }
                if (canReadViewDetails && needsDeliveryDetails && (selected is "division" or "manager" or "production" or "quality"))
                {
                    try
                    {
                        var value = await quality.FindPlanAsync(project.Id, ct);
                        var records = await inspections.ListAsync(project.Id, ct);
                        acceptance = new(value?.State.ToString() ?? "Missing", value?.Items.Count ?? 0,
                            value?.Items.Count(item => string.IsNullOrWhiteSpace(item.Result)) ?? 0,
                            value?.Items.Count(item => IsFailedResult(item.Result)) ?? 0,
                            records.Count(record => record.Kind is "preAcceptance" or "finalAcceptance"),
                            value?.Items.Count(item => !string.IsNullOrWhiteSpace(item.Result) && !IsFailedResult(item.Result) && !IsPassedResult(item.Result)) ?? 0);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException) { warnings.Add("验收情况暂时无法读取"); }
                }
                result.Add(new(project, calendarOnly && effective is not null && plan is not null ? effective with { RowVersion = plan.RowVersion } : effective, plan?.ApprovalStatus.ToString() ?? "Missing", budget, purchasing, acceptance, warnings, false,
                    effective?.ApprovalStatus == ProjectPlanApprovalStatus.Approved && effective.Tasks.Count > 0 ? ProjectPlanningService.CompletionPercent(effective.Tasks, effective.Stages) : null,
                    project.EffectiveProjectPermissions.Contains("project.record.manage")));
            }
        }
        if (summaryOnly && opl is not null)
        {
            var rootIds = result.Where(item => item.Project.ParentProjectId is null).Select(item => item.Project.Id).ToArray();
            try
            {
                var counts = await opl.CountOpenAsync(rootIds, ct);
                for (var i = 0; i < result.Count; i++)
                    if (rootIds.Contains(result[i].Project.Id)) result[i] = result[i] with { OplOpenCount = counts.GetValueOrDefault(result[i].Project.Id) };
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Console.Error.WriteLine($"开口问题数量统计失败：{ex}");
                for (var i = 0; i < result.Count; i++) result[i] = result[i] with { Warnings = [.. result[i].Warnings, OplCountUnavailable] };
            }
        }
        var visibleRisks = await risks.ListAsync(result.Select(item => item.Project.Id).ToArray(), ct);
        return new(views, selected, clock.GetUtcNow(), result, visibleRisks, scopes);
    }

    public async Task<IReadOnlyList<ProjectRiskOverviewProject>> GetRiskOverviewAsync(Guid projectId, string actor, UserRole role, CancellationToken ct)
    {
        var visible = (await repository.ListProjectsForUserAsync(actor, role, ct))
            .Where(project => project.IsActive && project.CanReadContent && AllowsTab(project, "overview")).ToArray();
        var selected = visible.FirstOrDefault(project => project.Id == projectId)
            ?? throw new UnauthorizedAccessException("当前账号无权查看该项目风险。");
        var candidates = selected.ParentProjectId is null
            ? visible.Where(project => project.Id == projectId || project.RootProjectId == projectId || project.ParentProjectId == projectId)
                .ToArray()
            : [selected];
        var grants = await AuthorizationPolicy.ReadProjectGrantsAsync(repository, candidates.Select(project => project.Id).ToArray(), visible, actor, ct);
        var readable = candidates.Where(project => grants.TryGetValue(project.Id, out var grant) && grant.Allows(PermissionCodes.ProjectContentView)).ToArray();
        if (!readable.Any(project => project.Id == projectId))
            throw new UnauthorizedAccessException("当前账号无权查看该项目风险。");

        var planIds = readable.Where(project => AllowsTab(project, "project-plan")
            && project.EffectiveProjectPermissions.Contains("project.plan.view")).Select(project => project.Id).ToHashSet();
        var plans = (planIds.Count == 0 ? [] : await planning.ListPlansAsync(planIds.ToArray(), ct))
            .Where(plan => !plan.IsDeleted).ToDictionary(plan => plan.ProjectId);
        var result = new List<ProjectRiskOverviewProject>();
        foreach (var project in readable)
        {
            plans.TryGetValue(project.Id, out var plan);
            var incomplete = false;
            ProjectRiskProcurement? purchasing = null;
            IReadOnlyList<ProjectRiskRelease> releases = [];
            if (AllowsTab(project, "procurement"))
            {
                try
                {
                    var value = await procurement.ReadProjectAsync(project.Id, actor, role, ct);
                    var delayed = ProcurementDemandRows(value).Where(IsDelayedProcurement)
                        .Select(item => new ProjectRiskMaterial(item.Sequence, item.MaterialCode, item.MaterialName, item.Specification, item.Quantity,
                            item.Manufacturing?.RequiredOn ?? ToDate(item.PurchaseRequisitionDeliveryDate),
                            item.Manufacturing?.ForecastOn ?? ToDate(item.LatestDeliveryDate ?? item.PurchaseDeliveryDate),
                            item.PurchaseOrderNumbers, item.ReleasePackageNumber)).ToArray();
                    purchasing = new(delayed.Length, delayed);
                    incomplete = !string.IsNullOrWhiteSpace(value.LastRefreshError);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    Console.Error.WriteLine($"项目采购风险读取失败：{ex}");
                    incomplete = true;
                }
            }
            if (AllowsTab(project, "release") && project.EffectiveProjectPermissions.Contains("release.view") && project.HasReleaseAttention)
            {
                try
                {
                    releases = (await repository.ListReleasePackagesAsync(project.Id, ct))
                        .Where(item => item.State == ReleasePackageState.PublishFailed || item.PreviewState == ReleasePreviewState.Failed)
                        .Select(item => new ProjectRiskRelease(item.State.ToString(), item.Scope.ToString(), item.LocksDocuments, item.PreviewState,
                            item.Id, item.Number, item.CreatedAt, item.State == ReleasePackageState.PublishFailed ? item.PublishError : item.PreviewError)).ToArray();
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    Console.Error.WriteLine($"项目发布风险读取失败：{ex}");
                    incomplete = true;
                }
            }
            var effective = plan?.ChangeDraftSource ?? plan;
            var schedule = effective?.ApprovalStatus == ProjectPlanApprovalStatus.Approved
                ? new ProjectRiskPlan(effective.ApprovalStatus.ToString(), effective.PlannedFinish,
                    effective.Tasks.Select(task => new ProjectRiskTask(task.Id, task.Name, task.Stage, task.PlannedStart, task.PlannedFinish,
                        task.ActualFinish, task.Status.ToString(), task.PredecessorTaskIds)).ToArray(),
                    effective.Stages.Select(stage => new ProjectRiskStage(stage.Code, stage.ParticipatesInDelivery)).ToArray())
                : null;
            result.Add(new(new(project.Id, project.Code, project.BusinessStatus, planIds.Contains(project.Id) ? project.DeliveryDate : null),
                schedule, purchasing, releases, incomplete));
        }
        return result;

        static bool AllowsTab(Project project, string tab) => project.EffectiveProjectPermissions.Contains(ProjectCenterPermissions.Tab(tab));
    }

    private async Task<WorkbenchProcurement> ReadProcurementSummaryAsync(Guid projectId, string actor, UserRole role, CancellationToken ct)
    {
        var value = await procurement.ReadProjectAsync(projectId, actor, role, ct);
        var items = ProcurementDemandRows(value).ToArray();
        // The material gap appears once, even if that first row is the original refunded PO.
        var pending = value.Items.Count(item => !item.IsDemandCanceled && item.PurchaseGap > 0)
            + items.Count(item => !item.IsFullyReceived && item.Manufacturing is { } m && m.AssignedQuantity < item.Quantity);
        return new(value.HasPublishedBom, pending,
            items.Count(item => !item.IsFullyReceived), items.Count(IsDelayedProcurement),
            value.LastSuccessfulRefreshAt ?? value.ManufacturingReadAt, value.LastRefreshError);
    }

    // 待核实是料号汇总标记，可能落在已全额退款的首行。该行无需求时不再计入缺料。
    private static IEnumerable<ProjectProcurementTrackingItem> ProcurementDemandRows(ProjectProcurementTrackingResult value) =>
        value.Items.Where(item => !item.IsDemandCanceled && !item.IsWarehouseMovementRow && !item.IsOutsideDemand
            && (item.Quantity > 0 || item.Manufacturing is null && (item.EffectivePurchaseQuantity ?? item.PurchaseQuantity) > 0));

    private static bool IsDelayedProcurement(ProjectProcurementTrackingItem item) => item.HasDeliveryDelay && !item.IsFullyReceived;

    private static DateOnly? ToDate(DateTimeOffset? value) => value.HasValue ? DateOnly.FromDateTime(value.Value.Date) : null;

    private bool NeedsCalendarDeliveryDetails(ProjectPlan? plan, IReadOnlySet<Guid> propagatedTasks)
    {
        if (plan?.ApprovalStatus != ProjectPlanApprovalStatus.Approved) return false;
        var stages = plan.Stages.Where(stage => stage.ParticipatesInDelivery == true).Select(stage => stage.Code).ToHashSet();
        var tasks = plan.Tasks.Where(task => stages.Contains(task.Stage)).ToArray();
        // Filtering child projects can show propagated source tasks again; retain their delivery checks.
        if (tasks.Any(task => propagatedTasks.Contains(task.Id))) return true;
        var dates = tasks.Where(task => task.PlannedFinish > new DateOnly(1900, 1, 1)).Select(task => task.PlannedFinish).ToArray();
        if (dates.Length == 0) return false;
        var today = DateOnly.FromDateTime(clock.GetUtcNow().ToOffset(TimeSpan.FromHours(8)).DateTime);
        var finish = dates.Max();
        return finish <= today.AddDays(7) && (finish >= today || tasks.Any(task => task.Status != ProjectPlanTaskStatus.Completed));
    }

    private static bool IsFailedResult(string? value) => new[] { "NG", "不合格", "不通过", "未通过", "Fail", "Failed", "失败" }.Contains(value?.Trim(), StringComparer.OrdinalIgnoreCase);
    private static bool IsPassedResult(string? value) => new[] { "OK", "合格", "通过", "Pass", "Passed", "成功" }.Contains(value?.Trim(), StringComparer.OrdinalIgnoreCase);
}
