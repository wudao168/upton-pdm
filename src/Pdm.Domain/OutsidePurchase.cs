namespace Upton.Pdm.Domain;

// 仅存在于计划外单的冻结明细中。来源行只用于追溯，不能作为工作 BOM 的锁或复制标识。
public sealed record OutsidePurchaseOrigin(Guid? BomItemId, Guid? MaterialId, string ReasonCode, string Detail,
    string CostDepartment, string CreatedBy, Guid? DrawingPackageId = null, Guid? DrawingVersionId = null);

public sealed record OutsidePurchaseLine(Guid? BomItemId, Guid? MaterialId, BomKind Kind, decimal Quantity,
    string MaterialCode, string MaterialName, string? Model, string? Brand, string Unit, Guid? DrawingPackageId, Guid? DrawingVersionId);

public sealed record OutsidePurchaseDetails(string ReasonCode, string Detail, string CostDepartment, string CreatedBy,
    IReadOnlyList<OutsidePurchaseLine> Items)
{
    public static IEnumerable<BomItem> Rows(ReleasePackage package) => package.StandardBomSnapshot
        .Concat(package.NonStandardBomSnapshot).Concat(package.ElectricalBomSnapshot);

    public static OutsidePurchaseDetails? From(ReleasePackage package)
    {
        var rows = Rows(package).OrderBy(item => item.Sequence).ToArray();
        if (rows.FirstOrDefault()?.OutsidePurchaseOrigin is not { } header) return null;
        return new(header.ReasonCode, header.Detail, header.CostDepartment, header.CreatedBy,
            rows.Select(item => new OutsidePurchaseLine(item.OutsidePurchaseOrigin?.BomItemId, item.OutsidePurchaseOrigin?.MaterialId,
                item.Kind, item.Quantity, item.DrawingNumber, item.Name, item.Specification, item.Brand, item.Unit,
                item.OutsidePurchaseOrigin?.DrawingPackageId, item.OutsidePurchaseOrigin?.DrawingVersionId)).ToArray());
    }
}
