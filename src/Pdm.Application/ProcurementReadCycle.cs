using System.Security.Cryptography;
using System.Text.Json;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

// 同一轮直接复用已保存的页，缺页按原查询范围补读。
public interface IProcurementReadStore
{
    Task<DateTimeOffset?> LastCompletedReviewAsync(string trigger, CancellationToken ct) =>
        Task.FromResult<DateTimeOffset?>(null);
    Task<IReadOnlySet<string>> ReviewedOrderIdsAsync(string organization, CancellationToken ct) =>
        Task.FromResult<IReadOnlySet<string>>(new HashSet<string>());
    Task<IReadOnlyList<U9ProcurementSnapshotRow>> ReadIssuedBaselineAsync(Guid baseline, string organization,
        string kind, string[] lineIds, CancellationToken ct) => Task.FromResult<IReadOnlyList<U9ProcurementSnapshotRow>>([]);
    Task<ProcurementReadCycle> BeginReadAsync(Guid runId, string scopeKey, Guid? baseline,
        DateTimeOffset now, U9ProcurementSyncTuning tuning, CancellationToken ct);
    // 返回归属只用于区分同轮断点和需重新核对的候选页，不能凭查询键直接接管旧页。
    Task<ProcurementStoredPage?> FindPageAsync(ProcurementReadCycle cycle, string queryKey, int page, CancellationToken ct);
    Task<ProcurementCachedPage?> FindCheckpointPageAsync(ProcurementReadCycle cycle, string queryKey, int page, CancellationToken ct) =>
        Task.FromResult<ProcurementCachedPage?>(null);
    Task SavePageAsync(ProcurementReadCycle cycle, string queryKey, int page, ProcurementCachedPage data, CancellationToken ct);
    Task TouchPageAsync(ProcurementReadCycle cycle, string queryKey, int page, ProcurementStoredPage verified, CancellationToken ct);
    Task ResetCheckpointAsync(ProcurementReadCycle cycle, string queryKey, CancellationToken ct) => Task.CompletedTask;
    async Task ResetCheckpointsAsync(ProcurementReadCycle cycle, IReadOnlyCollection<string> queryKeys, CancellationToken ct)
    {
        foreach (var key in queryKeys) await ResetCheckpointAsync(cycle, key, ct);
    }
}

public record ProcurementCachedPage(byte[] Payload, byte[] Checksum);
public sealed record ProcurementStoredPage(Guid CycleId, byte[] Payload, byte[] Checksum) : ProcurementCachedPage(Payload, Checksum);

public sealed class ProcurementBatchesPendingException(int count) : PdmRuleException(
    $"有 {count}{MessageSuffix}")
{
    internal const string MessageSuffix = " 个批次待补读。其余批次已继续处理，完整快照将在补齐后更新。";
}

public sealed record ProcurementReadCycle(IProcurementReadStore Store, Guid RunId, Guid CycleId, string ScopeKey,
    Guid? Baseline, bool Full, bool Resuming, int FullCheckHours)
{
    public int Slot { get; init; } = 1;
    public DateTimeOffset? StartedAt { get; init; }
    public bool CheckpointsEnabled { get; init; }
    public bool DeferUnavailableBatches { get; init; }
    public DateOnly? DocumentFrom { get; init; }
    public DateOnly? DocumentThrough { get; init; }
    public bool PrioritizeOpenDocuments { get; init; } = true;
    public bool ReviewCompleted { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public Func<List<U9ProcurementSourceRow>, CancellationToken, Task>? ReuseIssuedAsync { get; init; }
    public static string Scope(U9MaterialIntegrationConfiguration source, string path, IReadOnlyList<string> codes,
        U9ProcurementSyncTuning tuning) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            Schema = 1, source.BaseUrl, source.EnterpriseCode, source.OrganizationCode, source.UserCode,
            source.ClientId, source.UpdatedAt, path, codes, tuning.PageSize, tuning.ScopeBatchSize,
            tuning.ShipmentBatchSize, tuning.UseVersionIndex
        })));
}
