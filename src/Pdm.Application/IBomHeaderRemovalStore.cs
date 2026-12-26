using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

public sealed record BomHeaderRemovalTarget(Guid CompanyId, Guid ProjectId, ProjectBomHeaderKind Kind,
    Guid MaterialId, long MaterialVersion, string MaterialCode, long BindingVersion, bool UnlinkOnly = false,
    [property: System.Text.Json.Serialization.JsonIgnore] U9MaterialIntegrationConfiguration? ExpectedConfiguration = null);

public interface IBomHeaderRemovalStore
{
    Task<string[]> CheckBomHeaderRemovalAsync(BomHeaderRemovalTarget target, IMaterialRepository materials,
        CancellationToken ct);

    // 执行时再次核对并锁定目标，在 U9C 确认前不提交任何本地删除。
    Task RemoveBomHeaderAsync(BomHeaderRemovalTarget target, IMaterialRepository materials, AuditEntry audit,
        Func<CancellationToken, Task> ensureU9Absent, CancellationToken ct);
}
