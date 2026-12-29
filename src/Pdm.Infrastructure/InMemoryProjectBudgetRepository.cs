using Upton.Pdm.Application;

namespace Upton.Pdm.Infrastructure;

public sealed class InMemoryProjectBudgetRepository : IProjectBudgetRepository
{
    private readonly Dictionary<Guid, ProjectBudget> budgets = new();
    private readonly Dictionary<Guid, BudgetAdjustmentWork> pending = [];
    private readonly Dictionary<(Guid, Guid), byte[]> attachments = [];
    private readonly object gate = new();
    private AssessmentLaborRateSettings? laborRates;
    internal int CountDepartmentReferences(Guid unitId)
    {
        lock (gate) return budgets.Values.Count(budget => OrganizationUnitDeletion.BudgetUnits(budget).Contains(unitId));
    }

    public Task<AssessmentLaborRateSettings?> FindLaborRatesAsync(CancellationToken cancellationToken)
    {
        lock (gate) return Task.FromResult(laborRates);
    }
    public Task<AssessmentLaborRateSettings> SaveLaborRatesAsync(AssessmentLaborRateSettings settings, long expectedRowVersion, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            if ((laborRates?.RowVersion ?? 0) != expectedRowVersion) throw new PdmConflictException("工时单价已被修改，请刷新后重试。");
            laborRates = settings with { RowVersion = expectedRowVersion + 1 };
            return Task.FromResult(laborRates);
        }
    }
    public Task<ProjectBudget?> FindAsync(Guid projectId, CancellationToken cancellationToken)
    {
        lock (gate) return Task.FromResult(budgets.GetValueOrDefault(projectId));
    }
    public Task<IReadOnlyList<BudgetAdjustmentWork>> PendingAdjustmentsAsync(Guid companyId, CancellationToken ct)
    {
        lock (gate) return Task.FromResult<IReadOnlyList<BudgetAdjustmentWork>>(pending.Values.Where(w => w.CompanyId == companyId).ToArray());
    }
    public Task<byte[]?> AdditionAttachmentAsync(Guid projectId, Guid entryId, CancellationToken ct)
    {
        lock (gate) return Task.FromResult(attachments.GetValueOrDefault((projectId, entryId))?.ToArray());
    }
    public Task<ProjectBudget> SaveAsync(ProjectBudget budget, long expectedRowVersion, CancellationToken cancellationToken,
        BudgetWorkChange? work = null)
    {
        lock (gate)
        {
            if ((budgets.GetValueOrDefault(budget.ProjectId)?.RowVersion ?? 0) != expectedRowVersion)
                throw new PdmConflictException("预算已被其他用户修改，请刷新后重试。");
            var saved = budget with { RowVersion = expectedRowVersion + 1 };
            if (work?.Pending is { } item)
            {
                if (work.Attachment is { } bytes) attachments.Add((budget.ProjectId, item.LatestId), bytes.ToArray());
                pending[budget.ProjectId] = item;
            }
            else if (work is not null) pending.Remove(budget.ProjectId);
            budgets[budget.ProjectId] = saved;
            return Task.FromResult(saved);
        }
    }
}
