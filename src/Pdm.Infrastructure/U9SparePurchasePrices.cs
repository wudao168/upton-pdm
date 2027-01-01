using System.Globalization;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Infrastructure;

public sealed partial class U9OpenApiClient
{
    public async Task<IReadOnlyList<SparePurchasePrice>> QuerySparePurchasePricesAsync(string baseUrl, string token,
        string organizationCode, IReadOnlyList<string> materialCodes, DateTimeOffset synchronizedAt, CancellationToken ct)
        => await ReadPurchasePricesAsync(baseUrl, new ProcurementReadSession(token), organizationCode, null, materialCodes, 75, synchronizedAt, null, ct);

    public async Task<IReadOnlyList<SparePurchasePrice>> QueryPurchaseCostsAsync(U9AuthenticationRequest authentication, string currency,
        IReadOnlyList<string> materialCodes, int batchSize, DateTimeOffset synchronizedAt,
        Func<int, int, CancellationToken, Task> progress, CancellationToken ct)
    {
        async Task<string> Authenticate(CancellationToken token) => (await AuthenticateAsync(authentication, token)).Token;
        var session = new ProcurementReadSession(await Authenticate(ct), Authenticate);
        return await ReadPurchasePricesAsync(authentication.BaseUrl, session, authentication.OrganizationCode, currency,
            materialCodes, batchSize, synchronizedAt, progress, ct);
    }

    private async Task<IReadOnlyList<SparePurchasePrice>> ReadPurchasePricesAsync(string baseUrl, ProcurementReadSession session,
        string organizationCode, string? currency, IReadOnlyList<string> materialCodes, int batchSize,
        DateTimeOffset synchronizedAt, Func<int, int, CancellationToken, Task>? progress, CancellationToken ct)
    {
        const string header = "PurchaseOrder";
        string[] fields = ["ID", "CreatedOn", "ItemInfo.ItemCode", "PurchaseOrder.Org.Code", "PurchaseOrder.DocNo",
            "PurchaseOrder.BusinessDate", "PurchaseOrder.DocumentType.ShortName", "PurchaseOrder.Cancel.Canceled",
            "Status", "Cancel.Canceled", "PurQtyTU", "NetMnyAC", "TradeUOM.Code", "TradeUOM.Name"];
        if (currency is not null) fields = [.. fields, "PurchaseOrder.AC.Code"];
        var output = new List<SparePurchasePrice>(materialCodes.Count);
        var matched = 0;
        foreach (var batch in materialCodes.Chunk(batchSize))
        {
            var candidates = await QueryProcurementEntityPagesAsync(baseUrl, session, "UFIDA.U9.PM.PO.POLine", fields,
                [new { Field = "PurchaseOrder.Org.Code", Operator = "eq", Value = organizationCode },
                 new { Field = "ItemInfo.ItemCode", Operator = "in", Value = string.Join(',', batch) }], ct, "读取未税采购价");
            var codes = batch.ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (currency is not null && candidates.Any(row =>
                    EntityText(row, "PurchaseOrder.Org.Code") != organizationCode || !codes.Contains(EntityText(row, "ItemInfo.ItemCode") ?? "")))
                throw new PdmRuleException("U9C 返回了本次范围外的采购组织或料号，本次保留上一次成功结果。");
            var valid = candidates.Where(row => EntityText(row, "PurchaseOrder.Org.Code") == organizationCode
                && EntityText(row, "PurchaseOrder.DocumentType.ShortName") == "PO01"
                && !Canceled(row, header) && ProcurementStatus("PO", EntityText(row, "Status")) is >= 2 and <= 5
                && Number(EntityText(row, "PurQtyTU")) > 0)
                .ToLookup(row => EntityText(row, "ItemInfo.ItemCode") ?? "", StringComparer.OrdinalIgnoreCase);
            foreach (var code in batch)
            {
                var latest = valid[code].OrderByDescending(row => EntityDate(row, "PurchaseOrder.BusinessDate"))
                    .ThenByDescending(row => EntityDate(row, "CreatedOn"))
                    .ThenByDescending(row => Number(EntityText(row, "ID"))).FirstOrDefault();
                if (latest.ValueKind == System.Text.Json.JsonValueKind.Undefined)
                {
                    output.Add(new(code, null, null, null, null, null, synchronizedAt));
                    continue;
                }
                // U9C uses transaction quantity and the untaxed accounting-currency line amount.
                // Dividing them yields the effective untaxed price per trade unit, including line discounts.
                var quantity = Number(EntityText(latest, "PurQtyTU"))!.Value;
                var net = Number(EntityText(latest, "NetMnyAC"));
                var date = EntityDate(latest, "PurchaseOrder.BusinessDate");
                var unit = EntityText(latest, "TradeUOM.Code");
                var number = EntityText(latest, "PurchaseOrder.DocNo");
                var unitName = EntityText(latest, "TradeUOM.Name");
                if (currency is not null && !string.Equals(PurchaseCurrency(EntityText(latest, "PurchaseOrder.AC.Code")), currency, StringComparison.OrdinalIgnoreCase))
                {
                    output.Add(new(code, null, unit, unitName, number, date, synchronizedAt, "采购本位币待核对"));
                    continue;
                }
                if (net is null or < 0 || date is null || string.IsNullOrWhiteSpace(unit))
                {
                    if (currency is not null)
                    {
                        output.Add(new(code, null, unit, unitName, number, date, synchronizedAt, "最近采购行的数据待核对"));
                        continue;
                    }
                    throw new PdmRuleException("U9C最新采购行缺少有效的未税金额、采购日期或计量单位。");
                }
                output.Add(new(code, net.Value / quantity, unit, unitName, number, date, synchronizedAt));
                matched++;
            }
            if (progress is not null) await progress(output.Count, matched, ct);
        }
        return output;
    }

    private static decimal? Number(string? value) =>
        decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed) ? parsed : null;

    private static string? PurchaseCurrency(string? code) => code?.Trim() switch
    {
        "C001" => "CNY",
        var value => value
    };
}
