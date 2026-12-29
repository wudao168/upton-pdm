namespace Upton.Pdm.Domain;

// 配置引用工作 BOM 的实例，保留保存时的名称、规格及数量，便于核对已变化或移除的来源。
public sealed record BomSetConfigurationItem(Guid BomItemId, decimal Quantity)
{
    public decimal BomQuantity { get; init; }
    public string? DrawingNumber { get; init; }
    public string? Name { get; init; }
    public string? Specification { get; init; }
    public string? Brand { get; init; }
    public string? Unit { get; init; }
}

public sealed record BomSetConfiguration(Guid Id, string Name, int Sets, IReadOnlyList<BomSetConfigurationItem> Items)
{
    public int PublishedSets { get; init; }
}

public sealed record BomSetConfigurations(long Revision, int DemandSets,
    IReadOnlyList<BomSetConfiguration> Configurations, string BomFingerprint)
{
    public IReadOnlyList<BomItem> AvailableItems { get; init; } = [];
    public bool BomChanged { get; init; }
}
