using System.Globalization;
using System.Text.Json;
using Upton.Pdm.Application;

namespace Upton.Pdm.Infrastructure;

public sealed partial class U9OpenApiClient
{
    private static string[] SharedOrderFields => SharedOrderProjection.Value;
    private static readonly Lazy<string[]> SharedOrderProjection = new(() =>
        TrackingOrderFields.Concat(CollectionOrderFields).Concat(["SysVersion", "ModifiedOn"]).Distinct().ToArray());

    private async Task<JsonElement[]> ReadOrderDetailPageAsync(string baseUrl, ProcurementReadSession session,
        ProcurementPageQuery query, string[] fields, object[] filters, int page, string operation,
        U9ProcurementTimings.Measurement? timing, CancellationToken ct, bool versioned)
    {
        if (query.StandardOrders && !session.SharedOrderProjectionUnsupported && session.PurchaseOrders is { } reader &&
            (reader.HasPeer || session.LeaveOrderHandoff && reader.CanHandOff))
        {
            var observedAt = reader.Now;
            try
            {
                using var stage = U9SyncTrace.Stage("读取共用标准采购单明细");
                var rows = await FetchPageAsync(baseUrl, session, query, SharedOrderFields, filters, page, operation, timing, ct, true);
                foreach (var row in rows)
                    if (HasVersion(row) && EntityText(row, "PurchaseOrder.Org.Code") == reader.Organization &&
                        EntityText(row, "PurchaseOrder.DocumentType.ShortName") == "PO01")
                        reader.Remember(EntityText(row, "ID")!, row, observedAt);
                U9SyncTrace.Count("读取共用标准采购单明细", rows.Length, 1);
                return query.Fields == TrackingOrderFields ? rows.Select(row => ProjectOrderRow(row, fields)).ToArray() : rows;
            }
            catch (Exception error) when (!ct.IsCancellationRequested && error is (PdmRuleException or UnsupportedVersionFieldsException))
            {
                // An optional projection cannot take down the original read for this consumer.
                session.SharedOrderProjectionUnsupported = true;
                U9SyncTrace.Count("共用采购字段回退", requests: 1);
            }
        }
        return await FetchPageAsync(baseUrl, session, query, fields, filters, page, operation, timing, ct, versioned);
    }

    private async Task<JsonElement[]?> TryReadSharedOrderPageAsync(string baseUrl, ProcurementReadSession session,
        ProcurementPageQuery query, int page, U9ProcurementTimings.Measurement? timing, CancellationToken ct)
    {
        if (!query.StandardOrders || !query.CanFilterIds || !query.ProbeSharedOrders || session.PurchaseOrders is not { } reader ||
            session.SharedOrderProjectionUnsupported) return null;
        if (page == 1 && !reader.Any(CachedScope(query.Filters))) return null;
        if (page > 1 && !query.SharedPageMatched) return null;
        try
        {
            using var stage = U9SyncTrace.Stage("核对共用采购单范围");
            var index = await FetchPageAsync(baseUrl, session, query, query.Index, query.Filters, page, "核对共用明细", timing, ct, true);
            U9SyncTrace.Count("核对共用采购单范围", index.Length, 1);
            if (index.Length == 0) return null;
            var rows = new JsonElement[index.Length];
            for (var i = 0; i < index.Length; i++)
            {
                var item = index[i];
                if (TrySharedOrder(reader, query, EntityText(item, "ID")!, item, out rows[i])) continue;
                // A partial page is reread under its original predicates and projection.
                query.ProbeSharedOrders = false;
                return null;
            }
            query.SharedPageMatched = true;
            RecordSharedOrders(rows.Length);
            return rows;
        }
        catch (Exception error) when (!ct.IsCancellationRequested && error is (PdmRuleException or UnsupportedVersionFieldsException))
        {
            session.SharedOrderProjectionUnsupported = true;
            return null;
        }
    }

    private static bool TrySharedOrder(U9PurchaseOrderReadShare.Reader reader, ProcurementPageQuery query, string id,
        JsonElement index, out JsonElement row)
    {
        if (reader.TryRead(id, out var candidate) && MatchesIndex(candidate, index, query.Index))
        {
            row = query.Fields == TrackingOrderFields ? ProjectOrderRow(candidate, query.Details) : candidate;
            return true;
        }
        row = default;
        return false;
    }

    // This only avoids unnecessary probes. The source response to the original filters determines page membership.
    private static Func<JsonElement, bool> CachedScope(object[] filters)
    {
        var terms = filters.OfType<ProcurementCondition>().Select(term => (term.Field,
            Values: (term.Operator == "eq" ? new[] { term.Value } : term.Value.Split(',')).ToHashSet(StringComparer.Ordinal))).ToArray();
        return row => terms.All(term => term.Values.Contains(term.Field == "PurchaseOrder.BusinessDate"
            ? EntityDate(row, term.Field)?.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) ?? ""
            : EntityText(row, term.Field) ?? ""));
    }

    private static JsonElement ProjectOrderRow(JsonElement row, string[] fields)
    {
        var output = new Dictionary<string, object>();
        foreach (var field in fields)
        {
            var path = field.Split('.');
            var value = row;
            foreach (var key in path)
                if (!TryGet(value, key, out value)) break;
            if (value.ValueKind == JsonValueKind.Undefined) continue;
            var branch = output;
            foreach (var key in path.AsSpan(0, path.Length - 1))
            {
                if (!branch.TryGetValue(key, out var child)) branch.Add(key, child = new Dictionary<string, object>());
                branch = (Dictionary<string, object>)child;
            }
            branch[path[^1]] = value;
        }
        return JsonSerializer.SerializeToElement(output);
    }

    private static void RecordSharedOrders(int count)
    {
        if (count > 0) U9SyncTrace.Count("复用标准采购单明细", count);
    }
}
