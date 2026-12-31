using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Api;

/// <summary>在同一项目授权快照上按 BOM 实际分类核验，汇总接口不能用项目页签代替分类授权。</summary>
internal sealed class ProjectBomAccess
{
    private readonly AuthorizationPolicy.ProjectGrantSnapshot grant;

    private ProjectBomAccess(AuthorizationPolicy.ProjectGrantSnapshot grant) => this.grant = grant;

    public static async Task<ProjectBomAccess> ReadAsync(IPdmRepository repository, Guid projectId, string actor, CancellationToken ct)
    {
        var access = await AuthorizationPolicy.ReadProjectGrantAsync(repository, projectId, actor, ct);
        if (access is null || !access.Allows(PermissionCodes.ProjectContentView))
            throw new UnauthorizedAccessException("当前账号无权查看该项目内容。");
        return new(access);
    }

    public bool CanView(BomKind kind) => grant.Allows(kind == BomKind.Electrical
        ? "bom.electrical.row.view" : "bom.mechanical.row.view");

    public void Require(BomKind kind, string action)
    {
        var category = kind == BomKind.Electrical ? "electrical" : "mechanical";
        if (!grant.Allows($"bom.{category}.row.{action}"))
            throw new UnauthorizedAccessException("当前账号没有该项目对应类别的 BOM 操作权限，请核对权限中心的授权和项目分工。");
    }

    public bool CanReadRelease(ReleasePackage package) => CanReadRelease(grant, package);

    internal static bool CanReadRelease(AuthorizationPolicy.ProjectGrantSnapshot grant, ReleasePackage package) =>
        package.Scope != ReleaseScope.ElectricalDrawing && package.ProjectId == grant.Resource.Project.Id && (grant.Allows("release.view")
            || ElectricalReleasePermissions.IsElectrical(package.Scope) && grant.Allows(ElectricalReleasePermissions.View));

    public static async Task<IResult> ReleaseResultAsync(IPdmRepository repository, string actor, ReleasePackage package, CancellationToken ct)
    {
        var access = await ReadAsync(repository, package.ProjectId, actor, ct);
        return access.CanReadRelease(package) ? Results.Ok(access.VisibleSnapshot(package)) : Results.Forbid();
    }

    // 电气发布包可能关联其他类别的历史基线。专用查看与写入回执均只返回电气内容。
    private static ReleasePackage ElectricalSnapshot(ReleasePackage package) => package with
    {
        MechanicalBomSnapshot = [], StandardBomSnapshot = [], NonStandardBomSnapshot = [],
        StandardBomVersionId = null, NonStandardBomVersionId = null, MechanicalBomRevision = "",
        StandardBomRevision = null, NonStandardBomRevision = null,
        ReferenceSnapshotId = null, RootDocumentId = null, VersionBindings = [], DrawingReview = null,
        DrawingDocumentCount = 0, PublishedPath = null, PdfTitleBlockSnapshot = null,
        PdfDeliveryArtifacts = new Dictionary<Guid, DocumentPreviewArtifact>(),
        ModelDeliveryArtifacts = new Dictionary<Guid, DocumentPreviewArtifact>(),
        DrawingDeliveryOverrides = new Dictionary<Guid, DrawingDeliveryOverride>()
    };

    // 发布页保留原有发布记录、审批流程和其他类型的交付资料，明细只返回当前可见的部分。
    public ReleasePackage VisibleSnapshot(ReleasePackage package)
    {
        if (!grant.Allows("release.view") && grant.Allows(ElectricalReleasePermissions.View))
            package = ElectricalSnapshot(package);
        if (!CanView(BomKind.Electrical) && package.ElectricalBomSnapshot.Count > 0)
            package = package with { ElectricalBomSnapshot = [] };
        if (!CanView(BomKind.Standard) && (package.MechanicalBomSnapshot.Count > 0 || package.StandardBomSnapshot.Count > 0
            || package.NonStandardBomSnapshot.Count > 0))
            package = package with
            {
                MechanicalBomSnapshot = [], StandardBomSnapshot = [],
                NonStandardBomSnapshot = package.NonStandardBomSnapshot.Where(item => item.NameplateContent is not null).ToArray()
            };
        if (package.SetSelection is not null && !CanView(ElectricalReleasePermissions.IsElectrical(package.Scope)
            ? BomKind.Electrical : BomKind.Standard))
            package = package with { SetSelection = null };
        return package;
    }
}
