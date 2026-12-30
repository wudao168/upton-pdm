using System.Text.Json.Serialization;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

public sealed record BomFinalization(Guid Id, Guid ProjectId,
    [property: JsonConverter(typeof(JsonStringEnumConverter<BomKind>))] BomKind Kind,
    Guid ReleasePackageId, string Number, DateTimeOffset FinalizedAt);

public interface IBomFinalizationStore
{
    Task<IReadOnlyList<ReleasePackage>> ReadCopyHistoryAsync(Guid projectId, CancellationToken ct);
    Task<IReadOnlyList<BomFinalization>> ReadFinalizationsAsync(Guid projectId, CancellationToken ct);
    Task<BomFinalization> SaveFinalizationAsync(BomFinalization next, Guid? expectedId, string actor, CancellationToken ct);
}

// 定版只追加指向不可变发布包的记录。不修改生产基线、下单数量、审批状态或图档版本。
public sealed class BomFinalizationService(IPdmRepository repository, TimeProvider clock)
{
    internal static readonly BomKind[] Kinds = [BomKind.Standard, BomKind.NonStandard, BomKind.Electrical];

    internal static string KindLabel(BomKind kind) => kind switch
    {
        BomKind.Standard => "标准件",
        BomKind.NonStandard => "非标件",
        BomKind.Electrical => "电气件",
        _ => throw new PdmRuleException("请选择标准件、非标件或电气件。")
    };

    internal static string ReadPermission(BomKind kind) =>
        kind == BomKind.Electrical ? "bom.electrical.row.view" : "bom.mechanical.row.view";

    internal static bool Covers(ReleasePackage package, BomKind kind) =>
        package.State == ReleasePackageState.Published && package.PublishedAt.HasValue
        && !PlannedOutsideReleaseProjection.IsPublishedPlannedOutside(package)
        && (package.Scope switch
        {
            ReleaseScope.StandardFormal or ReleaseScope.StandardSupplement => kind == BomKind.Standard,
            ReleaseScope.NonStandardWithDrawing or ReleaseScope.NonStandardSupplement => kind == BomKind.NonStandard,
            ReleaseScope.ElectricalFormal or ReleaseScope.ElectricalSupplement => kind == BomKind.Electrical,
            ReleaseScope.LegacyCombined => Kinds.Contains(kind) && ReleaseQuantityComparison.FrozenItems(package, kind).Count > 0,
            _ => false
        });

    // 旧式计划外增补按历史差量扣减。独立购买的来源标识只能存在于计划外包，不能混进设计快照。
    internal static string? SnapshotError(ReleasePackage package, BomKind kind, IReadOnlyList<BomItem> frozen)
    {
        var label = KindLabel(kind);
        if (frozen.Count == 0 && package.ConfirmedRemovedBomItemIds.Count == 0)
            return $"{label}发布记录缺少可核对的 BOM 快照，请核对后重新定版。";
        foreach (var row in frozen)
        {
            if (row.ProjectId != package.ProjectId || row.Kind != kind
                && !(row.Kind == BomKind.Mechanical && kind == BomKind.NonStandard))
                return $"{label}的发布快照与源项目或分类不一致，请联系管理员核对。";
            if (row.IsHistoricalRestricted) return HistoricalReleaseGuard.Issue(row);
            if (row.OutsidePurchaseOrigin is not null
                || string.Equals(row.Source?.Trim(), nameof(ReleaseScope.PlannedOutsidePurchase), StringComparison.OrdinalIgnoreCase))
                return $"{label}的发布快照混入了独立计划外购买明细，请核对并选择正确的正式版本。";
        }
        return null;
    }

    public async Task<IReadOnlyList<BomFinalization>> ReadAsync(Guid projectId, string actor, UserRole role, CancellationToken ct)
    {
        await ProjectPermissionPolicy.RequireAsync(repository, projectId, actor, role, "release.view", ct);
        return await ((IBomFinalizationStore)repository).ReadFinalizationsAsync(projectId, ct);
    }

    public async Task<BomFinalization> SetAsync(Guid projectId, BomKind kind, Guid packageId, Guid? expectedId,
        string actor, UserRole role, CancellationToken ct)
    {
        var access = await AuthorizationPolicy.ReadProjectGrantAsync(repository, projectId, actor, ct);
        if (access is null || !access.Allows("release.finalize") || !access.Allows("release.view") || !access.Allows(ReadPermission(kind)))
            throw new UnauthorizedAccessException("当前账号没有该项目的定版权限或对应分类的 BOM 查看权限。");
        var package = await repository.FindReleasePackageAsync(packageId, ct);
        if (package?.ProjectId != projectId) throw new PdmNotFoundException("在该项目中找不到指定的发布记录。");
        if (!Covers(package, kind))
            throw new PdmRuleException("只能选择该分类已发布的正式版或正常增补版进行定版。");
        if (SnapshotError(package, kind, ReleaseQuantityComparison.FrozenItems(package, kind)) is {} error)
            throw new PdmRuleException(error);
        return await ((IBomFinalizationStore)repository).SaveFinalizationAsync(
            new(Guid.NewGuid(), projectId, kind, package.Id, package.Number, clock.GetUtcNow()), expectedId, actor, ct);
    }

    public static AuditEntry Audit(BomFinalization next, BomFinalization? previous, string actor) =>
        new AuditEntry(next.Id, next.FinalizedAt, actor, "release.finalize", nameof(ReleasePackage), next.ReleasePackageId.ToString(),
            $"{KindLabel(next.Kind)} BOM 定版由「{previous?.Number ?? "未定版"}」变更为「{next.Number}」，仅用于项目复制。")
        { ProjectScopeId = next.ProjectId };

    public static void CheckExpected(BomFinalization? current, Guid? expectedId)
    {
        if (current?.Id != expectedId) throw new PdmConflictException("该分类的定版已变更，请刷新后重新确认。");
    }
}
