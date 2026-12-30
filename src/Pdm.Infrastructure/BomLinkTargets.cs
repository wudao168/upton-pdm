using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Infrastructure;

internal static class BomLinkTargets
{
    // Recheck just the fields that identify the authorized link. Quantity and ordering may change independently.
    internal static void Verify(int count, IReadOnlyList<BomItem> expected, IReadOnlyList<BomItem> current)
    {
        var byId = current.ToDictionary(item => item.Id);
        if (expected.Count != count || byId.Count != count || expected.Any(row =>
                !byId.Remove(row.Id, out var actual) || actual.ProjectId != row.ProjectId || actual.Kind != row.Kind
                || actual.IsManuallyExcluded || actual.IsPendingRemoval || actual.CopiedFromBomItemId.HasValue
                || actual.DrawingNumber != row.DrawingNumber || actual.Specification != row.Specification || actual.Brand != row.Brand))
            throw new PdmConflictException("BOM物料已变更或移除，未修改料品关联，请刷新后核对。");
    }
}

public sealed partial class InMemoryPdmRepository
{
    internal void WithBomLinkTargets(IReadOnlyList<Guid> ids, IReadOnlyList<BomItem> expected, Action write)
    {
        lock (gate)
        {
            var projectId = expected[0].ProjectId;
            var selected = ids.ToHashSet();
            var current = bomItems.Where(row => row.ProjectId == projectId && selected.Contains(row.Id)).ToArray();
            BomReleaseLock.EnsureAvailable(ActiveBomLocks(projectId), current);
            BomLinkTargets.Verify(selected.Count, expected, current);
            write();
        }
    }
}
