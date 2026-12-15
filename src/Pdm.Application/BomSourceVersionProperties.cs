using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

public sealed record BomSourceVersionProperties(Guid DocumentId, RevisionLabel Revision, IReadOnlyDictionary<string, string?> PropertySnapshot)
{
    public Guid VersionId { get; init; }
    public string Sha256 { get; init; } = "";
    public static BomSourceVersionProperties From(DocumentVersion version) => new(version.DocumentId, version.Revision, version.PropertySnapshot)
        { VersionId = version.Id, Sha256 = version.Sha256 };
}
