using System.Text.Json.Serialization;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

public sealed record ProjectCopyOptions(
    bool CopyModels = true,
    bool CopyDrawings = true,
    bool CopyBom = true,
    bool CopyValidationItems = true,
    IReadOnlyList<Guid>? FolderIds = null,
    string? PlannedOutsideReviewToken = null,
    IReadOnlyList<ProjectCopyBomConfirmation?>? PlannedOutsideConfirmations = null,
    string? DesignReviewToken = null);

public sealed record ProjectCopyBomConfirmation(Guid SourceBomItemId, decimal? Quantity);

public sealed record ProjectCopyPlannedOutsideRow(
    Guid SourceBomItemId,
    [property: JsonConverter(typeof(JsonStringEnumConverter<BomKind>))] BomKind BomKind,
    int Sequence,
    string MaterialCode,
    string MaterialName,
    string? Specification,
    string? SourceConfiguration,
    string UnitCode,
    decimal CurrentQuantity,
    decimal? DesignQuantity,
    IReadOnlyList<PlannedOutsideReleaseEntry> Releases)
{
    public bool RequiresReview => DesignQuantity is null;
}

public sealed record ProjectCopyFolderOption(
    Guid Id,
    string Name,
    string Path,
    string TemplateKey,
    int FileCount,
    long TotalBytes,
    bool DefaultSelected);

public sealed record ProjectCopyPreview(
    Guid SourceProjectId,
    Guid TargetProjectId,
    int ModelCount,
    int DrawingCount,
    int BomItemCount,
    int ValidationItemCount,
    int ProjectFileCount,
    long TotalBytes,
    IReadOnlyList<ProjectCopyFolderOption> Folders,
    IReadOnlyList<string> BlockingReasons,
    IReadOnlyList<string> Warnings)
{
    public IReadOnlyList<string> DesignSources { get; init; } = [];
    public bool RequiresDesignConfirmation { get; init; }
    public string? DesignReviewToken { get; init; }
    public bool CanExecute => BlockingReasons.Count == 0;
    public IReadOnlyList<ProjectCopyPlannedOutsideRow> PlannedOutsideRows { get; init; } = [];
    public string? PlannedOutsideReviewToken { get; init; }
}

public sealed record ProjectCopyResult(
    Guid SourceProjectId,
    Guid TargetProjectId,
    int DocumentCount,
    int BomItemCount,
    int ValidationItemCount,
    int ProjectFileCount,
    long TotalBytes);
