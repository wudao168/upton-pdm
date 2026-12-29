using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

internal readonly record struct ProjectBudgetAmountAccess(bool MaterialBudget, bool MaterialActual, bool LaborBudget, bool LaborActual)
{
    public bool Any => MaterialBudget || MaterialActual || LaborBudget || LaborActual;
    public bool BudgetFor(string category) => ProjectBudgetCategories.Labor.Contains(category) ? LaborBudget : MaterialBudget;
    public bool ActualFor(string category) => ProjectBudgetCategories.Labor.Contains(category) ? LaborActual : MaterialActual;

    public static ProjectBudgetAmountAccess Read(AuthorizationPolicy.ProjectGrantSnapshot grants, bool legacyBudget, bool legacyActual) =>
        new(legacyBudget || grants.Allows(PermissionCodes.ProjectMaterialBudgetAmountEdit),
            legacyActual || grants.Allows(PermissionCodes.ProjectMaterialActualAmountEdit),
            legacyBudget || grants.Allows(PermissionCodes.ProjectLaborBudgetAmountEdit),
            legacyActual || grants.Allows(PermissionCodes.ProjectLaborActualAmountEdit));
}

public sealed record ProjectFinancialAccess(bool Budget, bool Actual, IReadOnlySet<Guid> Departments,
    bool? BudgetMaintenance = null, bool? ActualMaintenance = null, bool CanMaintainAssessment = false)
{
    public bool CanMaintainBudget => BudgetMaintenance ?? Budget;
    public bool CanMaintainActual => ActualMaintenance ?? Actual;
    public bool CanAddNote { get; init; }
    public bool CanEditLaborRates { get; init; }
    public bool CanCorrectPurchasePrices { get; init; }
    public bool HasDepartmentReadGrant { get; init; }
    public bool IsDepartmentScoped => !Budget && !Actual && Departments.Count > 0;
    public bool BudgetFor(Guid? department) => Budget || department.HasValue && Departments.Contains(department.Value);
    public bool ActualFor(Guid? department) => Actual || department.HasValue && Departments.Contains(department.Value);
    public bool IsOriginalBudgetDepartmentScoped => !Budget && (HasDepartmentReadGrant || Departments.Count > 0);
    public bool OriginalBudgetFor(Guid? department) => !IsOriginalBudgetDepartmentScoped || BudgetFor(department);

    public ProjectBudgetView Filter(ProjectBudgetView value) => Filter(value, default);

    internal ProjectBudgetView Filter(ProjectBudgetView value, ProjectBudgetAmountAccess amounts)
    {
        var rows = value.Rows.Where(row => BudgetFor(row.Input.DepartmentId) || ActualFor(row.Input.DepartmentId)
            || amounts.BudgetFor(row.Input.Category) || amounts.ActualFor(row.Input.Category)
            || value.CanViewOriginalBudget && OriginalBudgetFor(row.Input.DepartmentId)).Select(row =>
        {
            var budget = BudgetFor(row.Input.DepartmentId);
            var actual = ActualFor(row.Input.DepartmentId);
            return row with {
                Input = row.Input with {
                    BudgetAmount = budget || amounts.BudgetFor(row.Input.Category) ? row.Input.BudgetAmount : null,
                    PlannedHours = budget ? row.Input.PlannedHours : null,
                    HourlyRate = budget ? row.Input.HourlyRate : null,
                    ActualAmount = actual || amounts.ActualFor(row.Input.Category) ? row.Input.ActualAmount : null,
                    ActualHours = actual ? row.Input.ActualHours : null,
                    ActualHourlyRate = actual ? row.Input.ActualHourlyRate : null,
                    RemainingAmount = actual ? row.Input.RemainingAmount : null,
                    RemainingHours = actual ? row.Input.RemainingHours : null,
                    Note = budget && actual ? row.Input.Note : null,
                    DepartmentId = budget || actual ? row.Input.DepartmentId : null
                },
                BudgetAmount = budget || amounts.BudgetFor(row.Input.Category) ? row.BudgetAmount : null,
                OriginalBudgetAmount = value.CanViewOriginalBudget && OriginalBudgetFor(row.Input.DepartmentId) ? row.OriginalBudgetAmount : null,
                ActualAmount = actual ? row.ActualAmount : amounts.ActualFor(row.Input.Category) ? row.Input.ActualAmount : null,
                OrderAmount = actual ? row.OrderAmount : null,
                EstimatedAmount = actual ? row.EstimatedAmount : null,
                Variance = budget && actual ? row.Variance : null,
                Alert = budget && actual ? row.Alert : "Incomplete"
            };
        }).ToArray();
        var actualCategories = rows.Where(row => ActualFor(row.Input.DepartmentId)).Select(row => row.Input.Category).ToHashSet();
        var originalCategories = value.Rows.Where(row => value.CanViewOriginalBudget && OriginalBudgetFor(row.Input.DepartmentId))
            .Select(row => row.Input.Category).ToHashSet();
        var originalAmounts = rows.Select(row => row.OriginalBudgetAmount).OfType<decimal>().ToArray();
        return value with {
            Rows = rows,
            Additions = value.Additions.Where(e => originalCategories.Contains(e.Category)).ToArray(),
            BudgetAmount = Sum(rows.Select(row => row.BudgetAmount)),
            OriginalBudgetAmount = originalAmounts.Length > 0 ? originalAmounts.Sum() : null,
            ActualAmount = Sum(rows.Select(row => row.ActualAmount)),
            EstimatedAmount = Sum(rows.Select(row => row.EstimatedAmount)),
            OverrunAmount = Budget && Actual ? value.OverrunAmount : null,
            Orders = value.Orders.Where(order => actualCategories.Contains(order.Category)).ToArray(),
            Notes = Budget && Actual ? value.Notes : [],
            CanEditBudget = value.CanEditBudget && CanMaintainBudget,
            CanEditActual = value.CanEditActual && CanMaintainActual,
            CanEdit = amounts.Any || value.CanEditBudget && CanMaintainBudget || value.CanEditActual && CanMaintainActual,
            CanEditMaterialBudgetAmount = amounts.MaterialBudget,
            CanEditMaterialActualAmount = amounts.MaterialActual,
            CanEditLaborBudgetAmount = amounts.LaborBudget,
            CanEditLaborActualAmount = amounts.LaborActual,
            CanViewBudget = Budget || Departments.Count > 0,
            CanViewActual = Actual || Departments.Count > 0,
            IsDepartmentScoped = IsDepartmentScoped && !amounts.Any,
            Departments = Budget ? value.Departments : []
        };
    }

    private static decimal? Sum(IEnumerable<decimal?> values)
    {
        var items = values.ToArray();
        return items.Length > 0 && items.All(value => value.HasValue) ? items.Sum(value => value!.Value) : null;
    }
}

public static class ProjectFinancialAccessPolicy
{
    public sealed record Context(UserAccount? User, OrganizationDirectory Directory);
    public static async Task<Context> CreateContextAsync(IPdmRepository repository, string actor, CancellationToken ct) =>
        new(await repository.FindUserAsync(actor, ct), await repository.GetOrganizationDirectoryAsync(ct));

    public static async Task<ProjectFinancialAccess> ReadAsync(IPdmRepository repository, Project project, string actor, UserRole role, CancellationToken ct, Context? context = null)
    {
        var denied = new ProjectFinancialAccess(false, false, new HashSet<Guid>());
        if (!await repository.HasProjectContentReadAccessAsync(project.Id, actor, role, ct)) return denied;
        var user = context is null ? await repository.FindUserAsync(actor, ct) : context.User;
        if (user is null || !user.IsActive) return denied;
        var root = project.ParentProjectId is null ? project : await repository.FindProjectAsync(project.RootProjectId ?? project.ParentProjectId.Value, ct);
        if (root is null || root.OrganizationId != project.OrganizationId) return denied;
        var directory = context?.Directory ?? await repository.GetOrganizationDirectoryAsync(ct);
        var authorization = await AuthorizationPolicy.CreateContextAsync(repository, project.Id, actor, ct);
        if (authorization is null) return denied;
        var settings = await repository.GetAuthorizationSettingsAsync(ct);
        var allowed = AuthorizationPolicy.Decisions(settings, authorization).Where(decision => decision.Allowed).Select(decision => decision.Permission).ToHashSet();
        return Read(project, actor, directory, allowed);
    }

    internal static ProjectFinancialAccess Read(AuthorizationPolicy.ProjectGrantSnapshot grants) =>
        Read(grants.Resource.Project, grants.Resource.User.Username, grants.Resource.Directory, grants.Permissions);

    private static ProjectFinancialAccess Read(Project project, string actor, OrganizationDirectory directory, IReadOnlySet<string> allowed)
    {
        var departments = new HashSet<Guid>();
        var hasDepartmentReadGrant = allowed.Contains(AuthorizationActions.FinancialDepartmentRead);
        if (hasDepartmentReadGrant)
        {
            var companyUnits = directory.Units.Where(unit => unit.IsActive && unit.OrganizationId == project.OrganizationId).ToDictionary(unit => unit.Id);
            foreach (var membership in directory.Memberships.Where(member => Same(member.Username, actor)))
            {
                Guid? current = membership.UnitId;
                var visited = new HashSet<Guid>();
                while (current.HasValue && visited.Add(current.Value) && companyUnits.TryGetValue(current.Value, out var unit))
                {
                    if (unit.Kind == OrganizationUnitKind.Department) { departments.Add(unit.Id); break; }
                    current = unit.ParentUnitId;
                }
            }
        }
        var budget = allowed.Contains(AuthorizationActions.FinancialBudgetRead);
        var actual = allowed.Contains(AuthorizationActions.FinancialActualRead);
        var canMaintainExecutionBudget = allowed.Contains(PermissionCodes.ProjectBudgetExecutionEdit);
        var canMaintainDesignBudget = allowed.Contains(AuthorizationActions.FinancialBudgetMaintain);
        var canWriteBudgetTab = allowed.Contains(PermissionCodes.ProjectBudgetView) && allowed.Contains(ProjectCenterPermissions.Tab("budget"))
            && allowed.Contains(ProjectCenterPermissions.Write);
        return new(budget, actual, departments, canMaintainExecutionBudget, allowed.Contains(AuthorizationActions.FinancialActualMaintain), allowed.Contains(PermissionCodes.ProjectBudgetAssessmentEdit))
        {
            HasDepartmentReadGrant = hasDepartmentReadGrant,
            CanCorrectPurchasePrices = allowed.Contains(PermissionCodes.ProjectBudgetPurchaseCorrectionEdit),
            CanAddNote = canWriteBudgetTab && (budget || actual),
            CanEditLaborRates = canWriteBudgetTab && canMaintainDesignBudget && allowed.Contains(AuthorizationActions.LaborRatesManage)
        };
    }

    private static bool Same(string? left, string right) => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
}
