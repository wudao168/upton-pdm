namespace Upton.Pdm.Application;

/// <summary>每个非标外协批次各自收集有效流水。承诺、催办与交接共用退回事件标识。</summary>
internal sealed class SupplyHistory(bool includeTime = false)
{
    public List<SupplyEvent> Events { get; } = [];
    private Guid? receiving;
    private Guid? inspecting;

    // 同一队列混入不同轮次后，没有单件来源可供分摊。在队列清空前不猜测先后顺序。
    private static Guid? Merge(decimal balance, Guid? current, Guid? incoming) =>
        balance == 0 || current == incoming ? incoming : null;

    public void Add(ProductionMovement move, Guid? cycle, decimal toReceive, decimal toInspect)
    {
        var kind = move.Kind;
        if (kind is not ("ExternalDelivered" or "QualityReceived" or "Pass" or "Scrap" or "Rework"
            or "ReworkCompleted" or ExternalRework.Delivery or ExternalRework.Receipt or "StageScrap"
            or "Transferred" or "Cancelled" or "TaskCancelled" or "Pause" or "Resume")) return;

        var reinspection = move.SourceKind == ExternalRework.Receipt && ExternalRework.Inspection(kind);
        var round = kind switch
        {
            "Rework" or "ReworkCompleted" or ExternalRework.Delivery => cycle,
            ExternalRework.Receipt => toReceive >= move.Quantity ? receiving : null,
            _ when reinspection || ProductionQuantityFlow.IsRemoval(kind) => move.SourceKind switch
            {
                "Rework" => cycle,
                ExternalRework.Delivery => toReceive >= move.Quantity ? receiving : null,
                ExternalRework.Receipt => toInspect >= move.Quantity ? inspecting : null,
                _ => null
            },
            _ => null
        };
        Events.Add(new(kind, SupplyRules.Day(move.OccurredAt), move.Quantity)
        {
            Reason = kind is "Rework" or ExternalRework.Delivery or "Scrap" || move.Disposition is not null ? move.Note : null,
            Disposition = move.Disposition,
            OccurredAt = includeTime ? move.OccurredAt : null,
            Operator = includeTime || kind is "Rework" or ExternalRework.Delivery or ExternalRework.Receipt || move.SourceKind == ExternalRework.Receipt ? move.ActorName : null,
            Reinspection = reinspection,
            ReworkId = round,
            PreviousReworkId = reinspection && kind == "Rework" && toInspect >= move.Quantity ? inspecting : null
        });

        if (kind == ExternalRework.Delivery) receiving = Merge(toReceive, receiving, cycle);
        if (kind == ExternalRework.Receipt) inspecting = Merge(toInspect, inspecting, round);
    }
}
