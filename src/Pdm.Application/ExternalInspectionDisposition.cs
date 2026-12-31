using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

internal static class ExternalInspectionDisposition
{
    public const string Concession = "ConcessionAccepted";
    public const string Return = "SupplierReturned";

    public static string? Permission(string requestedKind) => requestedKind switch
    {
        Concession => ProductionCenterPermissions.SupplyConcession,
        Return => ProductionCenterPermissions.SupplyReturn,
        _ => null
    };

    public static string Basis(string requestedKind) => requestedKind switch
    {
        Concession => "Pass", Return => "Rework", _ => requestedKind
    };

    public static string Label(string kind, bool reinspection) =>
        (reinspection ? "复检" : "") + (kind == Concession ? "让步接收" : "退货");

    public static decimal Conceded(ProductionTrackingState state, ProductionLot lot) =>
        Math.Min(ProductionQuantityFlow.Qualified(state, lot), ProductionFlowRules.ActiveMovements(state, lot.Id)
            .Where(move => move.Kind == "Pass" && move.Disposition == Concession).Sum(move => move.Quantity));
}
