using System;

namespace Upton.Pdm.Domain;

// SOLIDWORKS 转图进程只传原生页名、图幅和输出对应关系。审核状态仍取发布流程中的人工结论。
public sealed class DrawingDeliveryEvidence
{
    public int Schema { get; set; }
    public DrawingDeliverySheet[] Sheets { get; set; } = Array.Empty<DrawingDeliverySheet>();
    public string SourceSha256 { get; set; } = "";
    public string OutputSha256 { get; set; } = "";
}

public sealed class DrawingDeliverySheet
{
    public string Name { get; set; } = "";
    public double WidthMm { get; set; }
    public double HeightMm { get; set; }
}
