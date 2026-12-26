using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Infrastructure;

public sealed partial class InMemoryPdmRepository : IBomHeaderRemovalStore
{
    private readonly SemaphoreSlim removalGate = new(1, 1);
    private readonly BomU9AutomationRetryQueue? headerRetries;
    internal object HeaderRemovalGate => gate;

    public InMemoryPdmRepository(IBomU9AutomationRetryStore retries, TimeProvider timeProvider,
        IProjectContactInformationRepository? projectContacts = null, IProductionTrackingStore? productionTracking = null,
        IProjectBudgetRepository? projectBudgets = null) : this(timeProvider, projectContacts, productionTracking, projectBudgets)
    {
        headerRetries = retries as BomU9AutomationRetryQueue;
    }

    internal int HeaderReferences(Guid materialId)
    {
        lock (gate) return projectBomHeaders.Values.Count(h => h.MaterialId == materialId)
            + bomVersions.Values.Count(v => v.MotherMaterialId == materialId);
    }

    public Task<string[]> CheckBomHeaderRemovalAsync(BomHeaderRemovalTarget target, IMaterialRepository materials,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(InspectAndApply(target, (InMemoryMaterialRepository)materials, null));
    }

    public async Task RemoveBomHeaderAsync(BomHeaderRemovalTarget target, IMaterialRepository materials, AuditEntry audit,
        Func<CancellationToken, Task> ensureU9Absent, CancellationToken ct)
    {
        await removalGate.WaitAsync(ct);
        try
        {
            var store = (InMemoryMaterialRepository)materials;
            BomHeaderRemovalChecks.RequireClear(InspectAndApply(target, store, null));
            ct.ThrowIfCancellationRequested();
            if (!target.UnlinkOnly) await ensureU9Absent(ct);
            // 网络等待期间不占用内存库的线程锁，提交前按原始版本复核所有引用。
            BomHeaderRemovalChecks.RequireClear(InspectAndApply(target, store, audit));
        }
        finally { removalGate.Release(); }
    }

    private string[] InspectAndApply(BomHeaderRemovalTarget target, InMemoryMaterialRepository store, AuditEntry? audit)
    {
        var id = target.ProjectId;
        var kind = target.Kind;
        var key = (id, kind);
        lock (gate)
        lock (store.HeaderRemovalGate)
        lock (bomLedgers)
        {
            if (!projects.TryGetValue(id, out var project) || !project.IsActive || project.OrganizationId != target.CompanyId ||
                !projectBomHeaders.TryGetValue(key, out var binding) || binding.MaterialId != target.MaterialId ||
                binding.RowVersion != target.BindingVersion)
                BomHeaderRemovalChecks.Stale();
            var upper = kind == ProjectBomHeaderKind.Master ? project!.ParentProjectId : id;
            var checks = store.CheckRemovalReferences(target);
            checks.OtherBinding = projectBomHeaders.Any(b => b.Key != key && b.Value.MaterialId == target.MaterialId);
            checks.UpperLevel = upper is Guid parent && projectBomHeaders.ContainsKey((parent, ProjectBomHeaderKind.Master));
            checks.BomVersion = bomVersions.Values.Any(v => v.MotherMaterialId == target.MaterialId ||
                v.ProjectId == id && (kind == ProjectBomHeaderKind.Master || v.Kind.ToString() == kind.ToString())
                    && v.State != BomVersionState.Draft);
            checks.BomItem |= bomItems.Any(row => string.Equals(row.DrawingNumber, target.MaterialCode, StringComparison.OrdinalIgnoreCase)
                || string.Equals(row.InventoryReplacementMaterialCode, target.MaterialCode, StringComparison.OrdinalIgnoreCase)
                || row.InventoryReplacementOriginalMaterialCodes?.Contains(target.MaterialCode, StringComparer.OrdinalIgnoreCase) == true);
            checks.Ledger = bomLedgers.Values.Any(ledger => ledger.Key.ProjectId == id && ledger.Key.Kind == kind
                || ledger.Key.ItemCode == target.MaterialCode || ledger.Identities.Any(item => item.MaterialId == target.MaterialId)
                || ledger.Rows.Any(row => row.ItemCode == target.MaterialCode)
                || ledger.Pending?.Identities.Any(item => item.MaterialId == target.MaterialId) == true
                || ledger.Pending?.Changes.Components.Any(row => row.ItemCode == target.MaterialCode) == true);
            var blocks = checks.Reasons(target, packages.Values.Where(p => p.ProjectId == id &&
                BomHeaderRemovalChecks.UsesHeader(p.Scope, kind)).OrderByDescending(p => p.CreatedAt).Select(p => p.Number));
            void Commit()
            {
                if (!target.UnlinkOnly) store.DetachAndDelete(target);
                projectBomHeaders.Remove(key);
                audits.Enqueue(audit!);
            }
            Action? commit = blocks.Length == 0 && audit is not null ? Commit : null;
            if (headerRetries is null) commit?.Invoke();
            else if (!headerRetries.TryRemoveHeader(id, kind, commit))
                return [.. blocks, BomHeaderRemovalChecks.PendingBom];
            return blocks;
        }
    }
}

public sealed partial class InMemoryMaterialRepository
{
    internal object HeaderRemovalGate => gate;

    internal BomHeaderRemovalChecks CheckRemovalReferences(BomHeaderRemovalTarget target)
    {
        var id = target.MaterialId;
        if (!materials.TryGetValue(id, out var m) || m.RowVersion != target.MaterialVersion || m.MaterialCode != target.MaterialCode ||
            target.UnlinkOnly != (m.SourceSystem == MaterialDataSource.U9C) ||
            !target.UnlinkOnly && m.MasterOwner != MaterialMasterOwner.Pdm)
            BomHeaderRemovalChecks.Stale();
        var work = tasks.Values.Where(t => t.MaterialId == id).ToDictionary(t => t.Id);
        return new()
        {
            OtherApplication = applications.Values.Any(a => a.MaterialId == id && (target.UnlinkOnly ||
                a.ProjectId != target.ProjectId || a.BomHeaderKind != target.Kind || a.BomItemId != null)),
            PendingApproval = applications.Values.Any(a => a.ProjectId == target.ProjectId && a.BomHeaderKind == target.Kind
                && a.Status == MaterialCodeApplicationStatus.Pending),
            SyncTask = work.Values.Any(t => t.Status is not (MaterialSyncStatus.Succeeded or MaterialSyncStatus.Superseded)) ||
                syncBatches.Values.Any(b => b.Items.Any(i => work.ContainsKey(i.TaskId)
                    && i.Status is MaterialSyncBatchItemStatus.Queued or MaterialSyncBatchItemStatus.Running)),
            BomItem = m!.SourceBomItemId.HasValue || bomLinks.Values.Contains(id),
            Attachment = attachments.Values.Any(a => a.MaterialId == id),
            Stock = stockPlans.Values.Any(p => p.IsStocked && p.MaterialCode == target.MaterialCode),
            Duplicate = materials.Values.Any(r => r.Id != id && r.U9ItemCode == target.MaterialCode)
        };
    }

    internal void DetachAndDelete(BomHeaderRemovalTarget target)
    {
        foreach (var application in applications.Values.Where(a => a.MaterialId == target.MaterialId))
        {
            if (application.Status == MaterialCodeApplicationStatus.Approved)
                applicationWorkflows[application.Id] = (MaterialCodeWorkflowState.Completed, BomHeaderRemovalChecks.ClosedApplication);
            applications[application.Id] = application with
            {
                MaterialId = null, MaterialCode = application.MaterialCode ?? target.MaterialCode, RowVersion = application.RowVersion + 1
            };
        }
        foreach (var task in tasks.Values.Where(t => t.MaterialId == target.MaterialId))
            tasks[task.Id] = task with { MaterialCode = target.MaterialCode };
        materials.TryRemove(target.MaterialId, out _);
    }
}
