namespace Upton.Pdm.Domain;

public enum DrawingReviewPackageState
{
    InReview,
    PendingSupervisorApproval,
    ChangesRequested,
    WritingProperties,
    Approved,
    Stale,
    Withdrawn
}

public enum DrawingReviewCandidateState
{
    Ready,
    InReview,
    ApprovedCurrent,
    Unavailable
}

public enum DrawingReviewTarget
{
    Model3D,
    Drawing2D
}

public enum DrawingReviewTargetState
{
    Pending,
    ChangesRequested,
    Approved,
    Marked,
    NotRequired
}

public enum DrawingReviewDecision
{
    Approve,
    RequestChanges,
    Revoke
}

public enum DrawingReviewMarkupSeverity
{
    Note,
    Blocking
}

public enum DrawingReviewMarkupState
{
    Open,
    Resolved
}

public sealed record DrawingReviewPackage
{
    public required Guid Id { get; init; }

    public required Guid ProjectId { get; init; }

    public required string Number { get; init; }

    public required DrawingReviewPackageState State { get; init; }

    public required string CreatedBy { get; init; }

    public required DateTimeOffset CreatedAt { get; init; }

    public IReadOnlyList<string> AssignedReviewers { get; init; } = [];

    public IReadOnlyList<string> AssignedReviewerNames { get; init; } = [];

    public string? AssignedReviewer => AssignedReviewers.FirstOrDefault();

    public string? AssignedReviewerName => AssignedReviewerNames.FirstOrDefault();

    public string? Supervisor { get; init; }

    public string? SupervisorName { get; init; }

    public string? SupervisorReviewedBy { get; init; }

    public string? SupervisorReviewedByName { get; init; }

    public DateTimeOffset? SupervisorReviewedAt { get; init; }

    public string? SupervisorComment { get; init; }

    public DateTimeOffset? ApprovedAt { get; init; }

    public string? WithdrawnBy { get; init; }

    public DateTimeOffset? WithdrawnAt { get; init; }

    public string? WithdrawalReason { get; init; }

    public IReadOnlyList<DrawingReviewItem> Items { get; init; } = [];

    public IReadOnlyList<DrawingReviewMarkup> Markups { get; init; } = [];

    /// <summary>
    /// 第一级图纸审核为并行节点：新审核单必须指定审核人，指定人员任意一人通过即可；空列表仅兼容历史未指定审核人的在途单据。
    /// </summary>
    public bool AllowsReviewer(string username) =>
        AssignedReviewers.Count == 0
        || AssignedReviewers.Contains(username, StringComparer.OrdinalIgnoreCase);
}

public sealed record DrawingReviewCandidate
{
    public required Guid CandidateId { get; init; }

    public Guid? BomItemId { get; init; }

    public Guid? ModelDocumentId { get; init; }

    public Guid? DrawingDocumentId { get; init; }

    public Guid? DrawingVersionId { get; init; }

    public Guid? DrawingReleasedFromVersionId { get; init; }

    public Guid? DrawingReleasedPackageId { get; init; }

    public required string DrawingNumber { get; init; }

    public required string Name { get; init; }

    public string? Configuration { get; init; }

    public IReadOnlyList<BomKind> BomKinds { get; init; } = [];

    public required string ModelRevision { get; init; }

    public string? DrawingRevision { get; init; }

    public bool CurrentDrawingApproved { get; init; }

    public bool HasUnreleasedDrawingChanges { get; init; }

    public required DrawingReviewCandidateState State { get; init; }

    public string? Reason { get; init; }

    public bool IsReferenceOnly { get; init; }

    public bool Selectable => State is DrawingReviewCandidateState.Ready or DrawingReviewCandidateState.ApprovedCurrent;
}

public sealed record DrawingReviewItem
{
    public required Guid Id { get; init; }

    public required Guid PackageId { get; init; }

    public required Guid BomItemId { get; init; }

    public required string DrawingNumber { get; init; }

    public required string Name { get; init; }

    public string? Configuration { get; init; }

    public required Guid ModelDocumentId { get; init; }

    public required Guid ModelVersionId { get; init; }

    public required string ModelRevision { get; init; }

    public required string ModelSha256 { get; init; }

    public required string ModelCreatedBy { get; init; }

    public required Guid? DrawingDocumentId { get; init; }

    public required Guid? DrawingVersionId { get; init; }

    public required string? DrawingRevision { get; init; }

    public required string? DrawingSha256 { get; init; }

    public required string? DrawingCreatedBy { get; init; }

    public DrawingReviewTargetState ModelState { get; init; } = DrawingReviewTargetState.Pending;

    public string? ModelReviewer { get; init; }

    public string? ModelReviewerName { get; init; }

    public DateTimeOffset? ModelReviewedAt { get; init; }

    public string? ModelComment { get; init; }

    public DrawingReviewTargetState DrawingState { get; init; } = DrawingReviewTargetState.Pending;

    public string? DrawingReviewer { get; init; }

    public string? DrawingReviewerName { get; init; }

    public DateTimeOffset? DrawingReviewedAt { get; init; }

    public string? DrawingComment { get; init; }

    public Guid? ModelWritebackId { get; init; }

    public Guid? DrawingWritebackId { get; init; }

    public Guid? ModelResultVersionId { get; init; }

    public Guid? DrawingResultVersionId { get; init; }

    public Guid EffectiveModelVersionId => ModelResultVersionId ?? ModelVersionId;

    public Guid? EffectiveDrawingVersionId => DrawingResultVersionId ?? DrawingVersionId;

    public bool RequiresDrawingReview => DrawingDocumentId.HasValue;

    // 一张工程图可以关联多个模型；审核结论和回写按冻结的工程图版本共享。
    public bool ReviewsSameDrawing(DrawingReviewItem other) => PackageId == other.PackageId
        && DrawingDocumentId.HasValue && DrawingDocumentId == other.DrawingDocumentId
        && DrawingVersionId.HasValue && DrawingVersionId == other.DrawingVersionId;
}

public sealed record DrawingReviewMarkup
{
    public required Guid Id { get; init; }

    public required Guid PackageId { get; init; }

    public required Guid ItemId { get; init; }

    public required DrawingReviewTarget Target { get; init; }

    public string? ViewName { get; init; }

    public decimal? NormalizedX { get; init; }

    public decimal? NormalizedY { get; init; }

    public required string Text { get; init; }

    public required DrawingReviewMarkupSeverity Severity { get; init; }

    public required DrawingReviewMarkupState State { get; init; }

    public required string CreatedBy { get; init; }

    public required DateTimeOffset CreatedAt { get; init; }

    public string? ResolvedBy { get; init; }

    public DateTimeOffset? ResolvedAt { get; init; }
}

public sealed record DrawingReviewWritebackRequest(
    Guid ItemId,
    CadPropertyWriteback Drawing);
