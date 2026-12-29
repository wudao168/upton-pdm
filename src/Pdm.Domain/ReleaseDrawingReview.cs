namespace Upton.Pdm.Domain;

/// <summary>本发布包的图纸审核资料；旧在途包为空，继续原流程。</summary>
public sealed record ReleaseDrawingReview(int Revision, IReadOnlyList<ReleaseDrawingReviewItem> Items)
{
    public Guid RoundId { get; init; }
    public bool NodeDriven { get; init; } = true;
    public IReadOnlyList<ReleaseDrawingReviewItem> ArchivedItems { get; init; } = [];
    public IReadOnlyDictionary<Guid, IReadOnlyList<string>> PreservedConfirmations { get; init; }
        = new Dictionary<Guid, IReadOnlyList<string>>();

    public bool HasPreservedConfirmation(Guid taskId, string drawingToken) =>
        PreservedConfirmations.TryGetValue(taskId, out var tokens) && tokens.Contains(drawingToken, StringComparer.Ordinal);
    public static bool HasIssue(ReleaseDrawingReview review, ReleaseDrawingReviewItem item, Guid taskId) =>
        ActiveIssue(review, item, taskId) is not null;

    public static ReleaseDrawingReviewNote? ActiveIssue(ReleaseDrawingReview review, ReleaseDrawingReviewItem item, Guid taskId) =>
        item.Notes.Where(note => note.ApprovalTaskId == taskId && note.RoundId == review.RoundId && note.Token == item.Token)
            .GroupBy(note => note.Actor, StringComparer.OrdinalIgnoreCase)
            .Select(notes => notes.Last()).Where(note => note.Status == "Issue")
            .MaxBy(note => note.At);

    public static bool Supports(ReleaseScope scope) => scope is ReleaseScope.NonStandardWithDrawing
        or ReleaseScope.NonStandardLongLead or ReleaseScope.NonStandardSupplement;
    // 仅删除的增补包仍携带未变更的正式基线，但没有本次送审、转图或下发的新图纸。
    public static bool IsRemovalOnly(ReleasePackage package) =>
        package.Scope == ReleaseScope.NonStandardSupplement
        && package.SelectedBomItemIds.Count == 0 && package.ConfirmedRemovedBomItemIds.Count > 0;

    public static ApprovalTask? ReviewTask(ReleasePackage package) => package.ApprovalTasks.OrderBy(t => t.StepOrder)
        .FirstOrDefault(t => t.Stage == ApprovalStage.MainDesigner)
        ?? package.ApprovalTasks.OrderBy(t => t.StepOrder).FirstOrDefault(t => t.Stage != ApprovalStage.MechanicalEngineer)
        ?? package.ApprovalTasks.OrderBy(t => t.StepOrder).FirstOrDefault();
}

public sealed record ReleaseDrawingReviewItem(Guid DocumentId, Guid VersionId, string Sha256, string FileName,
    string Token, IReadOnlyList<Guid> BomItemIds, bool Required, string Status,
    IReadOnlyList<ReleaseDrawingReviewNote> Notes)
{
    public DocumentPreviewArtifact? Preview { get; init; }
}

public sealed record ReleaseDrawingReviewNote(string Status, string Comment, string Actor, string ActorName,
    DateTimeOffset At, Guid VersionId)
{
    public Guid ApprovalTaskId { get; init; }
    public Guid RoundId { get; init; }
    public string? Token { get; init; }
}

public sealed record ReleaseDrawingReviewDecision(Guid DocumentId, string Token, string Status, string Comment)
{
    public string? EmergencyReason { get; init; }
    public Guid? ApprovalTaskId { get; init; }
    public Guid? RoundId { get; init; }
    public string? BusinessNote { get; init; }
}

public sealed record ReleaseDrawingNodeDecision(Guid ApprovalTaskId, ApprovalDecision Decision, string Comment)
{
    public Guid? RoundId { get; init; }
    public string? EmergencyReason { get; init; }
    public string? BusinessNote { get; init; }
}
