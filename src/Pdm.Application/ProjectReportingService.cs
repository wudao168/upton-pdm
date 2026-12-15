using System.Security.Cryptography;
using System.Text.Json;
using Upton.Pdm.Domain;
namespace Upton.Pdm.Application;

public sealed record ReportDrawingVersion(Guid ProjectId, Guid DocumentId, string Name, string Revision, DateTimeOffset PublishedAt, IReadOnlyList<ReleaseChangeReasonSelection> Reasons);
public sealed record ReportDrawing(Guid Id, string Name, DateTimeOffset FirstPublishedAt, IReadOnlyList<ReportDrawingChange> Changes);
public sealed record ReportDrawingChange(DateTimeOffset At, string Revision, IReadOnlyList<string> Reasons);
public sealed record ReportFinance(decimal? Settlement, decimal? Budget, decimal? Actual, decimal? Estimated, IReadOnlyList<ReportExpense> Expenses);
public sealed record ReportExpense(string Category, decimal? Budget, decimal? Actual, decimal? Estimated);
public sealed record ReportProjectDetail(Guid ProjectId, ReportFinance? Finance, DateTimeOffset? StageEnteredAt, IReadOnlyList<ReportDrawing>? Drawings, IReadOnlyList<string> Warnings);
public sealed record ProjectReportingView(ProjectWorkbench Workbench, bool CanViewCompany, string ScopeLabel, IReadOnlyList<ReportProjectDetail> Details,
    DateTimeOffset? GeneratedAt = null, bool SnapshotRefreshing = false, bool SnapshotRefreshFailed = false);

/// <summary>经营报表仅组合已授权数据，不改变工作台和财务业务权限。</summary>
public sealed class ProjectReportingService(IPdmRepository repository, ProjectWorkbenchService workbench,
    ProjectBudgetService budgets, IProjectPlanningRepository planning)
{
    public static bool CompanyAccess(UserAccount user, UserRole role) => TenantContext.Current?.HasPermission(AuthorizationActions.CompanyReporting) == true;

    public static HashSet<Guid> AllowedUnits(OrganizationDirectory directory, string actor, Guid companyId)
    {
        var units = directory.Units.Where(unit => unit.IsActive && unit.OrganizationId == companyId).ToDictionary(unit => unit.Id);
        var roots = directory.Managers.Where(manager => units.ContainsKey(manager.UnitId)
            && (WorkbenchScope.Same(manager.PrimaryManager, actor) || manager.CollaborativeManagers.Any(user => WorkbenchScope.Same(user, actor))))
            .Select(manager => manager.UnitId).ToHashSet();
        if (roots.Count == 0)
            roots.UnionWith(directory.Memberships.Where(member => member.IsPrimary && units.ContainsKey(member.UnitId)
                && WorkbenchScope.Same(member.Username, actor)).Select(member => member.UnitId));

        var children = units.Values.ToLookup(unit => unit.ParentUnitId, unit => unit.Id);
        var pending = new Stack<Guid>(roots);
        while (pending.TryPop(out var unit))
        {
            foreach (var child in children[unit])
                if (roots.Add(child)) pending.Push(child);
        }
        return roots;
    }

    private static Project[] InScope(IEnumerable<Project> source, Guid company, bool companyAccess, IReadOnlySet<Guid> allowedUnits)
    {
        var projects = source.Where(project => project.IsActive && project.OrganizationId == company).ToArray();
        var roots = projects.Where(project => project.ParentProjectId is null &&
            (companyAccess || project.ExecutionUnitId is Guid unit && allowedUnits.Contains(unit))).Select(project => project.Id).ToHashSet();
        return projects.Where(project => roots.Contains(project.ParentProjectId is Guid parent ? project.RootProjectId ?? parent : project.Id)
            && (companyAccess || project.ExecutionUnitId is null || allowedUnits.Contains(project.ExecutionUnitId.Value))).ToArray();
    }

    public async Task<ProjectReportingView> GetAsync(string actor, UserRole role, CancellationToken ct)
        => await GenerateAsync(await ReadScopeAsync(actor, role, ct), actor, role, ct);

    public sealed record ReportScope(ProjectWorkbenchService.ReadAccess Workbench, Guid CompanyId, bool CompanyAccess,
        IReadOnlySet<Guid> AllowedUnits, string PermissionsKey);

    public async Task<ReportScope> ReadScopeAsync(string actor, UserRole role, CancellationToken ct)
    {
        if (!await repository.HasUserPermissionAsync(actor, role, AuthorizationActions.ProjectReporting, ct)
            || !await repository.HasUserPermissionAsync(actor, role, PermissionCodes.ProjectView, ct))
            throw new UnauthorizedAccessException("当前账号无权查看项目报表。");
        var company = TenantContext.CompanyId ?? (await repository.FindUserAsync(actor, ct))?.CompanyId
            ?? throw new UnauthorizedAccessException("请先选择所属公司。");
        var directory = await repository.GetOrganizationDirectoryAsync(ct);
        var companyAccess = await repository.HasUserPermissionAsync(actor, role, AuthorizationActions.CompanyReporting, ct);
        var allowed = companyAccess ? [] : AllowedUnits(directory, actor, company);
        var headers = !companyAccess && allowed.Count == 0 ? []
            : InScope(await repository.ListProjectHeadersAsync(ct), company, companyAccess, allowed);
        var access = await workbench.ReadAccessAsync(actor, role, ct, directory: directory, scopedHeaders: headers);
        var projects = InScope(access.Projects, company, companyAccess, allowed);
        // Compare the live scope before every reuse. Department membership and project assignments can
        // change without writing to the global permission configuration.
        var signature = new
        {
            Company = company, CompanyAccess = companyAccess, Units = allowed.Order(), access.Views,
            Projects = projects.OrderBy(p => p.Id).Select(p =>
            {
                var grant = access.Grants[p.Id];
                var finance = p.ParentProjectId is null && grant.Allows(PermissionCodes.ProjectBudgetView)
                    ? ProjectFinancialAccessPolicy.Read(grant) : null;
                return new { p.Id, p.ExecutionUnitId, p.ParentProjectId, p.RootProjectId, p.CanSubmitArchive, p.CanAssignExecutionUnit,
                    p.CanManageMainStaffing, p.CanReassignPrimaryManager, p.CanAssignDesigners, p.CanManagePhaseOwners, p.CanAssignChildProjectManager,
                    p.CanAssignCustomProjectPositions, Effective = p.EffectiveProjectPermissions.Order(StringComparer.Ordinal),
                    Granted = grant.Permissions.Order(StringComparer.Ordinal), Departments = finance?.Departments.Order() };
            })
        };
        var key = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(signature)));
        return new(access with { Projects = projects }, company, companyAccess, allowed, key);
    }

    public async Task<ProjectReportingView> GenerateAsync(ReportScope scope, string actor, UserRole role, CancellationToken ct)
    {
        var idsInScope = scope.Workbench.Projects.Select(project => project.Id).ToArray();
        var projects = InScope(await repository.FindProjectsAsync(idsInScope, ct, includeStatistics: true),
            scope.CompanyId, scope.CompanyAccess, scope.AllowedUnits)
            .Select(project =>
            {
                var grant = scope.Workbench.Grants[project.Id];
                return AuthorizationPolicy.ApplyCapabilities(grant with { Resource = grant.Resource with { Project = project } });
            }).ToArray();
        var source = await workbench.BuildAsync(scope.Workbench with { Projects = projects }, null, actor, role, ct, scope: "company", summaryOnly: true, reporting: true);
        var items = source.Projects;
        var roots = items.Where(p => p.Project.ParentProjectId is null).ToArray();
        var grants = scope.Workbench.Grants;
        var ids = items.Select(p => p.Project.Id).ToHashSet();
        var refreshFailed = items.Any(item => item.Warnings.Contains(ProjectWorkbenchService.OplCountUnavailable)) ? 1 : 0;
        IReadOnlyList<ReportDrawingVersion>? drawingHistory = null;
        try { drawingHistory = await repository.ListReportDrawingVersionsAsync(ids, ct); }
        catch (Exception ex) when (ex is not OperationCanceledException) { refreshFailed = 1; Console.Error.WriteLine($"报表图纸元数据读取失败: {ex}"); }
        var rootByProject = items.ToDictionary(item => item.Project.Id, item => item.Project.RootProjectId ?? item.Project.ParentProjectId ?? item.Project.Id);
        var drawingsByRoot = drawingHistory?.ToLookup(version => rootByProject[version.ProjectId]);
        IReadOnlyDictionary<Guid, IReadOnlyList<ProjectSettlementLine>> settlements = new Dictionary<Guid, IReadOnlyList<ProjectSettlementLine>>();
        try
        {
            settlements = await ProjectApplicationSettlements.ReadApprovedAsync(repository, roots.Select(item => item.Project).Where(project =>
                grants[project.Id].Allows(PermissionCodes.ProjectBudgetView) && grants[project.Id].Allows(PermissionCodes.ProjectBudgetSettlementView)), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { refreshFailed = 1; Console.Error.WriteLine($"报表立项结算明细读取失败: {ex}"); }
        var details = new List<ReportProjectDetail>(roots.Length);
        const int maxConcurrentProjectReads = 4;
        foreach (var batch in roots.Chunk(maxConcurrentProjectReads))
            details.AddRange(await Task.WhenAll(batch.Select(ReadDetailAsync)));
        async Task<ReportProjectDetail> ReadDetailAsync(WorkbenchProject root)
        {
            var warnings = new List<string>(); ReportFinance? finance = null; DateTimeOffset? entered = null;
            try
            {
                var value = await budgets.ReadReportBudgetAsync(grants.GetValueOrDefault(root.Project.Id), settlements, ct);
                // 部门局部成本不能伪装为整个项目的成本。
                if (value is not null)
                    finance = new(value.SettlementAmount, value.BudgetAmount, value.ActualAmount, value.EstimatedAmount,
                        value.Rows.Select(r => new ReportExpense(r.Input.Category, r.BudgetAmount, r.ActualAmount, r.EstimatedAmount)).ToArray());
                else warnings.Add("仅有部门费用权限，未计入项目预算汇总");
            }
            catch (UnauthorizedAccessException) { warnings.Add("金额或预算无查看权限"); }
            catch (Exception ex) when (ex is not OperationCanceledException) { Interlocked.Exchange(ref refreshFailed, 1); Console.Error.WriteLine($"报表预算读取失败 {root.Project.Id}: {ex}"); warnings.Add("金额或预算读取失败，请刷新重试"); }
            if (root.Plan is { ApprovalStatus: ProjectPlanApprovalStatus.Approved } plan)
            {
                try
                {
                    var history = (await planning.ListVersionsAsync(plan.Id, ct)).Where(v => v.Snapshot.ApprovalStatus == ProjectPlanApprovalStatus.Approved).OrderByDescending(v => v.CreatedAt).ToArray();
                    foreach (var version in history) { if (version.Snapshot.CurrentStage != plan.CurrentStage) break; entered = version.CreatedAt; }
                    // 无历史不使用更新时间冒充进入阶段的时间。
                }
                catch (Exception ex) when (ex is not OperationCanceledException) { Interlocked.Exchange(ref refreshFailed, 1); Console.Error.WriteLine($"报表阶段历史读取失败: {ex}"); warnings.Add("阶段历史读取失败，请刷新重试"); }
            }
            List<ReportDrawing>? drawings = drawingHistory is null ? null : [];
            if (drawingHistory is null) warnings.Add("正式图纸记录读取失败，请刷新重试");
            else
            {
                foreach (var group in drawingsByRoot![root.Project.Id].GroupBy(v => v.DocumentId))
                {
                    var formal = group.OrderBy(v => v.PublishedAt).DistinctBy(v => v.Revision).ToArray();
                    drawings!.Add(new(group.Key, formal[0].Name, formal[0].PublishedAt,
                        formal.Skip(1).Select(v => new ReportDrawingChange(v.PublishedAt, v.Revision,
                            v.Reasons.Select(r => string.IsNullOrWhiteSpace(r.Reason) ? "未填写" : r.Reason.Trim()).Distinct().DefaultIfEmpty("未填写").ToArray())).ToArray()));
                }
            }
            return new(root.Project.Id, finance, entered, drawings, warnings);
        }
        return new(source with { Scopes = scope.CompanyAccess ? ["company", "division"] : ["division"] },
            scope.CompanyAccess, scope.CompanyAccess ? "公司授权项目" : "部门授权项目", details, SnapshotRefreshFailed: refreshFailed != 0);
    }
}
