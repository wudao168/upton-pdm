using Upton.Pdm.Domain;

namespace Upton.Pdm.Infrastructure;

public sealed partial class InMemoryMaterialRepository
{
    private U9MaterialFullSyncSettings fullSyncSettings = U9MaterialFullSyncSettings.Default;
    private U9MaterialFullSyncRun? latestCompletedFullSyncRun;

    private void FreezeLegacySyncScope()
    {
        if (fullSyncSettings.CategoryCodes is null)
            fullSyncSettings = fullSyncSettings with
            {
                CategoryCodes = Array.AsReadOnly(U9MaterialFullSyncSettings.LegacyCategoryCodes(categories.Values))
            };
    }

    public Task<IReadOnlyDictionary<string, int>> CountMaterialsByCategoryAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in materials.Values)
            if (!string.IsNullOrWhiteSpace(item.CategoryCode))
                counts[item.CategoryCode] = counts.GetValueOrDefault(item.CategoryCode) + 1;
        return Task.FromResult<IReadOnlyDictionary<string, int>>(counts);
    }

    public Task<U9MaterialFullSyncRun?> GetLatestCompletedU9MaterialFullSyncRunAsync(CancellationToken cancellationToken)
    {
        lock (gate) return Task.FromResult(latestCompletedFullSyncRun);
    }

    public Task<U9MaterialFullSyncSettings> GetU9MaterialFullSyncSettingsAsync(CancellationToken cancellationToken)
    {
        lock (gate) return Task.FromResult(fullSyncSettings);
    }

    public Task<U9MaterialFullSyncSettings> SaveU9MaterialFullSyncSettingsAsync(
        U9MaterialFullSyncSettings settings, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            fullSyncSettings = settings with
            {
                CategoryCodes = settings.CategoryCodes is null
                    ? fullSyncSettings.CategoryCodes
                    : Array.AsReadOnly(settings.CategoryCodes.ToArray())
            };
            return Task.FromResult(fullSyncSettings);
        }
    }
}
