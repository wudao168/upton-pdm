using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Infrastructure;

public sealed partial class InMemoryPdmRepository
{
    public Task<OrganizationUnitDeletionReadiness> GetOrganizationUnitDeletionReadinessAsync(Guid unitId, Guid? companyId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (gate) return Task.FromResult(GetOrganizationUnitDeletionReadiness(RequireOrganizationUnitForDeletion(unitId, companyId)));
    }

    public Task DeleteOrganizationUnitAsync(Guid unitId, Guid? companyId, string actor, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (gate)
        {
            var unit = RequireOrganizationUnitForDeletion(unitId, companyId);
            OrganizationUnitDeletion.RequireUnreferenced(GetOrganizationUnitDeletionReadiness(unit));
            organizationUnits.TryRemove(unitId, out _);
            audits.Enqueue(OrganizationUnitDeletion.Audit(unit, actor, timeProvider.GetUtcNow()));
            return Task.CompletedTask;
        }
    }

    private OrganizationUnit RequireOrganizationUnitForDeletion(Guid unitId, Guid? companyId)
    {
        var unit = organizationUnits.GetValueOrDefault(unitId) ?? throw new PdmNotFoundException("组织单元不存在，请刷新组织关系。");
        OrganizationUnitDeletion.RequireCompany(unit, companyId);
        return unit;
    }

    private OrganizationUnitDeletionReadiness GetOrganizationUnitDeletionReadiness(OrganizationUnit unit)
    {
        var managers = organizationManagers.GetValueOrDefault(unit.Id);
        var managerCount = (managers?.CollaborativeManagers.Count ?? 0) + (string.IsNullOrWhiteSpace(managers?.PrimaryManager) ? 0 : 1);
        return OrganizationUnitDeletion.Readiness(unit,
            organizationUnits.Values.Count(item => item.ParentUnitId == unit.Id),
            organizationMemberships.Values.Count(item => item.UnitIds.Contains(unit.Id)),
            managerCount,
            projects.Values.Count(item => item.ExecutionUnitId == unit.Id),
            OrganizationUnitDeletion.AuthorizationUnits(authorizationSettings).Count(id => id == unit.Id),
            OrganizationUnitDeletion.Workflows(systemSettings.ApprovalWorkflows)
                .Count(workflow => OrganizationUnitDeletion.WorkflowUnits(workflow).Contains(unit.Id)), 0, 0,
            (projectBudgets as InMemoryProjectBudgetRepository)?.CountDepartmentReferences(unit.Id) ?? 0, 0, 0, 0, 0);
    }
}
