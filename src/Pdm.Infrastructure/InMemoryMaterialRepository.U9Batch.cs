using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Infrastructure;

public sealed partial class InMemoryMaterialRepository
{
    private readonly Dictionary<(string,string),(string Scope,Guid Cycle,Guid RunId,U9SyncEntry Entry)> markers = new();

    public Task<IReadOnlyList<U9SyncMarker>> ListU9SyncMarkersAsync(string category, string scope, Guid? cycle, CancellationToken ct)
    {
        lock(gate)
        {
            var result = new List<U9SyncMarker>();
            foreach (var (key, mark) in markers)
            {
                if (key.Item1 != category || mark.Scope != scope || cycle.HasValue && mark.Cycle != cycle ||
                    mark.Entry.Version is not string stamp || mark.Entry.Material is not {} m) continue;
                if (materials.TryGetValue(m.Id,out var current) && current == m)
                    result.Add(new(m.MaterialCode,stamp,m.U9ReconciliationMessage != null));
            }
            return Task.FromResult<IReadOnlyList<U9SyncMarker>>(result);
        }
    }

    public Task<U9BatchResult> ApplyU9BatchAsync(U9SyncBatch batch,CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock(gate)
        {
            var prior = materials.Values.ToDictionary(x=>x.MaterialCode,StringComparer.OrdinalIgnoreCase);
            var saved = batch.Entries.Select(e=>e.Material == null ? e : e with
            {
                Material=MaterialMasterReconciliation.Merge(prior.GetValueOrDefault(e.Code),e.Material)
            }).ToArray();
            int added=0,updated=0,conflicts=0;
            foreach (var e in saved)
            {
                if (e.Material is {} value)
                {
                    materials[value.Id]=value;
                    if (prior.ContainsKey(e.Code)) updated++; else added++;
                    if (value.U9ReconciliationMessage!=null) conflicts++;
                }
                markers[(batch.Category,e.Code)]=(batch.Scope,batch.Cycle,batch.RunId,e);
            }
            _ = SaveStockPlansAsync(batch.Plans,ct);
            return Task.FromResult(new U9BatchResult(added,updated,conflicts));
        }
    }

    public Task<IReadOnlyList<U9MaterialDifference>> ListU9DifferencesAsync(IReadOnlyList<string> categories,Guid runId,CancellationToken ct)
    {
        lock(gate)
        {
            var rows = materials.Values.Where(x=>x.CategoryCode != null && categories.Contains(x.CategoryCode)
                && (x.U9ReconciliationMessage!=null || x.IsArchived==x.U9IsEffective || !x.U9SyncConfirmed))
                .Select(x=>MaterialMasterReconciliation.Difference(x.CategoryCode!,x.MaterialCode,x.U9ReconciliationMessage,x.IsArchived,x.U9IsEffective,x.U9ReconciledAt));
            return Task.FromResult<IReadOnlyList<U9MaterialDifference>>(rows.Concat(markers
                .Where(x=>x.Value.RunId==runId && x.Value.Entry.Issue!=null && categories.Contains(x.Key.Item1))
                .Select(x=>new U9MaterialDifference(x.Key.Item1,x.Key.Item2,x.Value.Entry.Issue!,null,null))).ToArray());
        }
    }
}
