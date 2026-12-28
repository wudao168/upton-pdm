using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

// The review is cumulative for a single original PO line. A replacement is part
// of that line's coverage, never a second order or a receipt in its own right.
internal sealed class ProcurementReturnCoverage
{
    private readonly Dictionary<(string, string), ProcurementReturnLine> lines = [];
    private readonly Dictionary<(string, string), decimal> received = [];
    private readonly bool hasUnmatchedReturn;
    public bool Pending { get; }
    public IReadOnlyList<ProcurementReturnLine> Lines => lines.Values.ToArray();
    public decimal EffectiveQuantity => lines.Values.Sum(line => line.PurchaseQuantity - Deduct(line));

    public ProcurementReturnCoverage(IReadOnlyList<U9ProcurementSnapshotRow> orders,
        IEnumerable<U9ProcurementSnapshotRow> rows, IEnumerable<ProcurementReturnReview> reviews)
    {
        var receipts = rows.Where(row => !row.IsCanceled && row.RecordKind == U9ProcurementRecordKinds.Receipt)
            .ToLookup(row => Key(row.OrganizationCode, row.SourcePoLineId));
        var previous = reviews.ToDictionary(r => Key(r.OrganizationCode, r.PoLineId));
        var orderKeys = new HashSet<(string, string)>();
        foreach (var po in orders)
        {
            var key = Key(po.OrganizationCode, po.LineId);
            orderKeys.Add(key);
            if (po.IsCanceled) continue;
            var evidence = receipts[key].OrderBy(r => r.LineId, StringComparer.OrdinalIgnoreCase).ToArray();
            var positive = evidence.Sum(r => Math.Max(0, r.MovementQuantity ?? 0));
            var negative = evidence.Sum(r => Math.Max(0, -(r.MovementQuantity ?? 0)));
            var quantity = Math.Max(0, po.PurchaseQuantity);
            var version = Evidence(po, evidence);
            var last = previous.GetValueOrDefault(key);
            var valid = last?.EvidenceKey == version ? last : null;
            var status = valid?.Status ?? (last is not null || negative > 0 || po.ArrivedQuantity < 0 ? "Pending" : "None");
            var returned = valid?.ReturnedQuantity ?? negative;
            var replacement = valid?.ConfirmedReplacementQuantity ?? 0;
            var line = new ProcurementReturnLine(po.OrganizationCode, po.LineId, po.DocumentNumber, po.LineNumber,
                quantity, positive, returned, replacement, status, version, last?.Id, valid?.Note ?? "",
                quantity > 0 && key.Item1.Length > 0 && key.Item2.Length > 0) { SnapshotRunId = po.SnapshotRunId };
            lines.Add(key, line);
            // Positive receipts have not necessarily been reversed by U9 yet.
            // Never count the same return twice when the reversal does arrive.
            received[key] = positive - Math.Max(negative, status is "Refund" or "Exchange" ? returned : 0);
            Pending |= status == "Pending";
        }
        hasUnmatchedReturn = receipts.Any(group => (!orderKeys.Contains(group.Key) || group.Key.Item2.Length == 0)
            && group.Any(r => r.MovementQuantity < 0))
            || previous.Any(pair => !orderKeys.Contains(pair.Key) && pair.Value.Status != "NoReturn");
        Pending |= hasUnmatchedReturn;
    }

    private static (string, string) Key(string org, string? id) =>
        (org.Trim().ToUpperInvariant(), (id ?? "").Trim().ToUpperInvariant());

    private static decimal Deduct(ProcurementReturnLine line) =>
        line.Status is "Refund" or "Exchange" ? line.ReturnedQuantity - line.ConfirmedReplacementQuantity : 0;

    private ProcurementReturnLine Line(U9ProcurementSnapshotRow po) => lines[Key(po.OrganizationCode, po.LineId)];
    public decimal Deduction(U9ProcurementSnapshotRow po) => po.IsCanceled ? 0 : Deduct(Line(po));
    public decimal Ordered(U9ProcurementSnapshotRow po) => Math.Max(0, po.PurchaseQuantity - Deduction(po));
    public decimal Received(U9ProcurementSnapshotRow po) => received[Key(po.OrganizationCode, po.LineId)];
    // 无法定位原单的退货仍需整料复核。其余只影响对应采购行的齐套判断。
    public bool IsPending(U9ProcurementSnapshotRow? po) =>
        Pending && (hasUnmatchedReturn || po is null || po.IsCanceled || Line(po).Status == "Pending");
    public bool Adjusted(U9ProcurementSnapshotRow po) => Line(po).Status is "Refund" or "Exchange" or "Pending";
    public decimal Arrived(U9ProcurementSnapshotRow po) => Adjusted(po)
        ? Math.Clamp(Received(po), 0, Ordered(po)) : po.ArrivedQuantity;

    // 超购时先分配各有效采购行已核实的收货，再分配未到货的余额。
    // 排序只使用业务日期和行标识，改请购单号或调换显示顺序不会挤掉已收货的行。
    public Dictionary<U9ProcurementSnapshotRow, decimal> AllocateExcessOrders(
        IEnumerable<U9ProcurementSnapshotRow> orders, decimal demand)
    {
        var active = orders.Where(po => !po.IsCanceled && Ordered(po) > 0)
            .OrderBy(po => po.SourceCreatedAt ?? po.BusinessDate)
            .ThenBy(po => po.OrganizationCode, StringComparer.OrdinalIgnoreCase)
            .ThenBy(po => po.LineId, StringComparer.OrdinalIgnoreCase).ToArray();
        var allocated = new Dictionary<U9ProcurementSnapshotRow, decimal>();
        foreach (var po in active)
        {
            var receivedQuantity = IsPending(po) ? 0 : Math.Clamp(Received(po), 0, Ordered(po));
            allocated[po] = Math.Min(demand, receivedQuantity);
            demand -= allocated[po];
        }
        foreach (var po in active)
        {
            if (demand <= 0) break;
            var remaining = Math.Min(demand, Ordered(po) - allocated[po]);
            allocated[po] += remaining;
            demand -= remaining;
        }
        return allocated;
    }

    // A refresh with identical business facts must not expire a review. Conversely,
    // a changed receipt, reversal or order must never inherit an old decision.
    private static string Evidence(U9ProcurementSnapshotRow po, U9ProcurementSnapshotRow[] receipts)
    {
        static string? D(decimal? n) => n?.ToString("G29", CultureInfo.InvariantCulture);
        var facts = new
        {
            po.OrganizationCode, po.MaterialCode, po.ProjectCode, po.Subproject, po.LineId, po.SourcePrLineId,
            po.DocumentNumber, po.LineNumber, Ordered = D(po.PurchaseQuantity), Arrived = D(po.ArrivedQuantity),
            Receipts = receipts.Select(r => new { r.LineId, r.DocumentNumber, r.LineNumber, r.MovementUnit,
                Quantity = D(r.MovementQuantity), Date = r.MovementDate?.UtcTicks })
        };
        return Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(facts)));
    }

    public static void Validate(ProcurementReturnReviewRequest request, ProcurementReturnLine line)
    {
        if (!line.CanReview || request.ReviewId != line.ReviewId || request.EvidenceKey != line.EvidenceKey)
            throw new PdmRuleException("采购、入库或核实记录已变化，请刷新后重新核对。");
        var returned = request.ReturnedQuantity;
        var replacement = request.ConfirmedReplacementQuantity;
        if (returned < 0 || returned > line.PurchaseQuantity || replacement < 0 || replacement > returned
            || decimal.Round(returned, 9) != returned || decimal.Round(replacement, 9) != replacement)
            throw new PdmRuleException("退货数量不能超过原采购数量，确认补发数量不能超过退货数量，数量最多保留九位小数。");
        var valid = request.Status switch
        {
            "Refund" => returned > 0 && replacement == 0,
            "Exchange" => replacement > 0,
            "NoReturn" => returned == 0 && replacement == 0,
            "Pending" => replacement == 0,
            _ => false
        };
        if (!valid) throw new PdmRuleException("请核对退货处理方式、退货数量和确认补发数量。");
        if (request.Note?.Trim().Length > 500 || request.Status != "Pending" && string.IsNullOrWhiteSpace(request.Note))
            throw new PdmRuleException("请填写核实依据，最多 500 字。");
    }
}
