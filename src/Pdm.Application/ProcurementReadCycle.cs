using System.Security.Cryptography;
using System.Text.Json;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

// 仅实体读取使用。同一轮可复用已完整读取的批次，未完批次先核对续读边界。
public interface IProcurementReadStore
{
    Task<ProcurementReadCycle> BeginReadAsync(Guid runId, string scopeKey, Guid? baseline,
        DateTimeOffset now, U9ProcurementSyncTuning tuning, CancellationToken ct);
    Task<ProcurementCachedPage?> FindPageAsync(ProcurementReadCycle cycle, string queryKey, int page, CancellationToken ct);
    Task<ProcurementCachedPage?> FindCheckpointPageAsync(ProcurementReadCycle cycle, string queryKey, int page, CancellationToken ct) =>
        Task.FromResult<ProcurementCachedPage?>(null);
    Task SavePageAsync(ProcurementReadCycle cycle, string queryKey, int page, ProcurementCachedPage data, CancellationToken ct);
    Task TouchPageAsync(ProcurementReadCycle cycle, string queryKey, int page, byte[] checksum, CancellationToken ct);
    Task ResetCheckpointAsync(ProcurementReadCycle cycle, string queryKey, CancellationToken ct) => Task.CompletedTask;
    Task InvalidateCheckpointsAsync(ProcurementReadCycle cycle, CancellationToken ct) => Task.CompletedTask;
}

public sealed record ProcurementCachedPage(byte[] Payload, byte[] Checksum);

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
    public static string Scope(U9MaterialIntegrationConfiguration source, string path, IReadOnlyList<string> codes,
        U9ProcurementSyncTuning tuning) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            Schema = 1, source.BaseUrl, source.EnterpriseCode, source.OrganizationCode, source.UserCode,
            source.ClientId, source.UpdatedAt, path, codes, tuning.PageSize, tuning.ScopeBatchSize,
            tuning.ShipmentBatchSize, tuning.UseVersionIndex
        })));
}
