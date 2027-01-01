using System.Security.Cryptography;
using System.Text.Json;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

// 仅实体读取使用。缓存页不可直接作为快照，续读前仍须重新核对当前来源。
public interface IProcurementReadStore
{
    Task<ProcurementReadCycle> BeginReadAsync(Guid runId, string scopeKey, Guid? baseline,
        DateTimeOffset now, U9ProcurementSyncTuning tuning, CancellationToken ct);
    Task<ProcurementCachedPage?> FindPageAsync(ProcurementReadCycle cycle, string queryKey, int page, CancellationToken ct);
    Task SavePageAsync(ProcurementReadCycle cycle, string queryKey, int page, ProcurementCachedPage data, CancellationToken ct);
    Task TouchPageAsync(ProcurementReadCycle cycle, string queryKey, int page, byte[] checksum, CancellationToken ct);
}

public sealed record ProcurementCachedPage(byte[] Payload, byte[] Checksum);

public sealed record ProcurementReadCycle(IProcurementReadStore Store, Guid RunId, Guid CycleId, string ScopeKey,
    Guid? Baseline, bool Full, bool Resuming, int FullCheckHours)
{
    public int Slot { get; init; } = 1;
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
