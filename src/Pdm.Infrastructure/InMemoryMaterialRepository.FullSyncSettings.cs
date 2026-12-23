using Upton.Pdm.Domain;

namespace Upton.Pdm.Infrastructure;

public sealed partial class InMemoryMaterialRepository
{
    private U9MaterialFullSyncSettings fullSyncSettings = U9MaterialFullSyncSettings.Default;

    public Task<U9MaterialFullSyncSettings> GetU9MaterialFullSyncSettingsAsync(CancellationToken cancellationToken)
    {
        lock (gate) return Task.FromResult(fullSyncSettings);
    }

    public Task<U9MaterialFullSyncSettings> SaveU9MaterialFullSyncSettingsAsync(
        U9MaterialFullSyncSettings settings, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            fullSyncSettings = settings;
            return Task.FromResult(fullSyncSettings);
        }
    }
}
