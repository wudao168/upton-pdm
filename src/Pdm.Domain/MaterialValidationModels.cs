namespace Upton.Pdm.Domain;

public sealed record ValidationMaterialSource(Guid MaterialId, string MaterialCode, string Name);
public sealed record BomValidationRequirement(Guid CatalogItemId, string CategoryName, string Content,
    string InformationSource, IReadOnlyList<ValidationMaterialSource> Materials);
public sealed record MaterialValidationLinks(IReadOnlyList<Guid> ItemIds, ValidationCheckCatalog Catalog, bool CanManage);
