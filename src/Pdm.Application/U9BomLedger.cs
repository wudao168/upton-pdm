using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

// Keep the verified rows separate from the intent. A newer published package is
// never proof that the preceding package reached the ERP.
public sealed record U9BomLedgerKey(Guid ProjectId, ProjectBomHeaderKind Kind, string Enterprise,
    string Organization, string ItemCode, string Version);

public sealed record U9BomIdentity(Guid MaterialId, string Code, string OfficialCode, string Unit);

public sealed record U9BomPendingWrite(string RequestHash, U9BomWriteCommand Changes, U9BomQueryResult Before,
    IReadOnlyList<U9BomIdentity> Identities, U9ReleaseScope? Source, DateTimeOffset StartedAt, bool InheritDate,
    bool PreserveHistoricalHeader = false);

public sealed record U9BomLedger(U9BomLedgerKey Key, long Revision, IReadOnlyList<U9BomComponentReference> Rows,
    IReadOnlyList<U9BomIdentity> Identities, U9ReleaseScope? Source, DateTimeOffset? VerifiedAt,
    U9BomPendingWrite? Pending);

public interface IU9BomLedgerStore
{
    Task<IReadOnlyList<U9BomLedger>> ReadBomLedgersAsync(Guid projectId, CancellationToken ct);
    Task SaveBomLedgerAsync(U9BomLedger value, long expectedRevision, CancellationToken ct);
}

public sealed class U9BomReviewRequiredException(string message) : PdmRuleException(message);

public sealed record U9BomHistoryItem(int Sequence, string ItemCode, decimal Quantity, string Unit, bool IsDelete = false);

public sealed record U9BomHistoryRow(string Kind, string ItemCode, string Status, string Message,
    DateTimeOffset? VerifiedAt, IReadOnlyList<Guid> ReleasePackageIds, IReadOnlyList<Guid> PendingReleasePackageIds,
    string Organization, string Version)
{
    public IReadOnlyList<U9BomHistoryItem> ManagedRows { get; init; } = [];
    public IReadOnlyList<U9BomHistoryItem> PendingChanges { get; init; } = [];
    public IReadOnlyList<string> PackageNumbers { get; init; } = [];
}
