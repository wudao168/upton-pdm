namespace Upton.Pdm.Application;

// 非标外协按原批次流转。首次交货、首次收料和合格沿用原流水，返工交接不重复累计。
internal readonly record struct ExternalRework(decimal ToDeliver, decimal ToReceive, decimal ToInspect,
    Guid? Cycle, int Count, string? Reason, decimal ReceiptCredits)
{
    public const string Delivery = "ReworkDelivered";
    public const string Receipt = "ReworkReceived";
    public static bool Applies(ProductionTrackingState state, ProductionLot lot) =>
        lot.Route == "External" && SupplyRules.NonStandard(state.Scope)
        && state.Lines.Any(line => line.Id == lot.LineId && line.NameplateContent is null);

    public static bool Inspection(string kind) => kind is "Pass" or "Rework" or "Scrap";
    public static string Label(string kind) => kind switch
    {
        "Pass" => "复检合格", "Rework" => "复检返工", "Scrap" => "复检报废",
        _ => ProductionFlowRules.Labels[kind]
    };

    // 只读看板可同时收集事件。传入本次退回所属的承诺轮次，以及流转前两个队列的余额。
    internal delegate void Visit(ProductionMovement move, Guid? cycle, decimal receiving, decimal inspecting);

    public static ExternalRework Read(ProductionTrackingState state, ProductionLot lot, Visit? visit = null)
    {
        if (!Applies(state, lot)) return default;
        decimal deliver = 0, receive = 0, inspect = 0, credits = 0;
        Guid? cycle = null;
        string? reason = null;
        var count = 0;
        foreach (var move in ProductionFlowRules.ActiveMovements(state, lot.Id))
        {
            var q = move.Quantity;
            // 尚未交完的同批退件共用当前返工承诺，交完后再次退回须重新承诺。
            if (move.Kind == "Rework" && deliver <= 0) cycle = move.Id;
            visit?.Invoke(move, cycle, receive, inspect);
            if (move.SourceKind == Receipt && (Inspection(move.Kind) || ProductionQuantityFlow.IsRemoval(move.Kind)))
                inspect -= q;
            switch (move.Kind)
            {
                case "Rework":
                    deliver += q;
                    count++;
                    reason = move.Note;
                    break;
                case "ReworkCompleted": // 历史回交已直接转待检，不能重复收料。
                    deliver -= q;
                    break;
                case Delivery:
                    deliver -= q;
                    receive += q;
                    break;
                case Receipt:
                    receive -= q;
                    inspect += q;
                    credits += q;
                    break;
                default:
                    if (!ProductionQuantityFlow.IsRemoval(move.Kind)) break;
                    if (move.SourceKind == "Rework") deliver -= q;
                    if (move.SourceKind == Delivery) { receive -= q; credits += q; }
                    break;
            }
        }
        return new(Math.Max(0, deliver), Math.Max(0, receive), Math.Max(0, inspect), cycle, count, reason, credits);
    }

    public string? Stage => ToDeliver > 0 ? "返工待交货" : ToReceive > 0 ? "返工待收货" : ToInspect > 0 ? "待复检" : null;
}
