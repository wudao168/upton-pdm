namespace Upton.Pdm.Domain;

public static class MechanicalBomRules
{
    public static BomKind? Kind(DocumentReferenceNode node, string? classification) =>
        MechanicalBomClassification.Normalize(classification, node.Status == ReferenceNodeStatus.Virtual) switch
        {
            "标准件" => BomKind.Standard,
            "非标件" => BomKind.NonStandard,
            "虚拟件" => BomKind.Virtual,
            "部件图" => BomKind.ComponentDrawing,
            _ => null
        };

    public static string Label(BomKind? kind) => kind switch
    {
        BomKind.Standard => "标准件",
        BomKind.NonStandard => "非标件",
        BomKind.Virtual => "虚拟件",
        BomKind.ComponentDrawing => "部件图",
        _ => "待分类"
    };

    public static bool StopAt(BomKind? kind) => MechanicalBomClassification.StopAt(Label(kind));

    public static bool Excluded(DocumentReferenceNode node) =>
        node.Kind is not (DocumentKind.Assembly or DocumentKind.Part)
        || node.Role == ReferenceRole.ExternalFileDependency
        || node.IsSuppressed || node.IsExcludedFromBom || node.Status == ReferenceNodeStatus.Suppressed;

    public static bool Skip(DocumentReferenceNode node) =>
        Excluded(node) || node.BomExclusionPending || node.Status == ReferenceNodeStatus.Missing;
}
