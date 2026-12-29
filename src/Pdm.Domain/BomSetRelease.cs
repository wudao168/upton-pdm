namespace Upton.Pdm.Domain;

public sealed record BomSetReleaseRequest(
    Guid ConfigurationId, long Revision, int Sets, string BomFingerprint, string? PreviewKey = null);

public sealed record BomSetReleaseLine(
    string MaterialKey, string MaterialCode, string Name, string Unit,
    decimal TargetQuantity, decimal CreditedQuantity, decimal Quantity,
    decimal BatchQuantity, decimal PublishedQuantity, IReadOnlyList<Guid> SourceBomItemIds);

public sealed record BomSetReleaseSnapshot(
    Guid ConfigurationId, string Name, long Revision, string BomFingerprint, string PreviewKey,
    IReadOnlyList<BomSetConfigurationItem> Items, IReadOnlyList<BomSetReleaseLine> Rows);
