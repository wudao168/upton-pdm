using System.Text.Json.Serialization;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

public sealed record SupplyPrice(string? Status = null, string? TaxMode = null, decimal? TaxRate = null,
    decimal? Target = null, decimal? FirstQuote = null, decimal? FinalPrice = null, decimal? HistoricalPrice = null,
    decimal? Freight = null, string? PaymentTerms = null, string? ContractNumber = null,
    decimal? Advance = null, decimal? Arrival = null, decimal? Acceptance = null, decimal? Retention = null,
    bool DeferredPricing = false);

public sealed record SupplyFinanceEntry(Guid Id, string Reference, decimal Amount, DateOnly Date, string? Note,
    string Actor, DateTimeOffset RecordedAt);
public sealed record SupplyEvidence(Guid Id, string Name, string Kind, long Length, string Actor,
    DateTimeOffset RecordedAt, Guid? VisitId = null);
public sealed record SupplyVisit(Guid Id, DateOnly Date, string Place, string Note, string Actor, DateTimeOffset RecordedAt,
    string? Purpose = null, string? ApprovalRef = null, string? EditedBy = null, DateTimeOffset? EditedAt = null);
public sealed record SupplyPriceRevision(decimal? Previous, decimal? Current, string Actor, DateTimeOffset At,
    decimal? PreviousHistorical, decimal? CurrentHistorical);
public sealed record SupplyPriceChange(Guid Id, string Number, decimal? Previous, decimal Proposed, DateTimeOffset At);
public sealed record SupplyDetailData
{
    public SupplyPrice? Price { get; init; }
    public SupplyFinanceEntry[] Payments { get; init; } = [];
    public SupplyFinanceEntry[] Invoices { get; init; } = [];
    public SupplyEvidence[] Files { get; init; } = [];
    public SupplyVisit[] Visits { get; init; } = [];
    public SupplyPriceChange[] PriceChanges { get; init; } = [];
    public SupplyPriceRevision[] PriceHistory { get; init; } = [];
    public SupplyDetailReceipt[] Receipts { get; init; } = [];
}
public sealed record SupplyDetailReceipt(Guid RequestId, string Action, string Actor, DateTimeOffset At, string? Fingerprint = null);
public sealed record SupplyFinanceInput(string Reference, decimal Amount, DateOnly Date, string? Note);
public sealed record SupplyVisitInput(DateOnly Date, string Place, string Note, string? Purpose = null, string? ApprovalRef = null);
public sealed record SupplyDetailCommand(Guid RequestId, long Version, string Action, SupplyPrice? Price = null,
    SupplyFinanceInput? Finance = null, SupplyVisitInput? Visit = null, Guid? ItemId = null,
    SupplyCommand? Change = null, decimal? ProposedPrice = null);
public sealed record SupplyCommercial(SupplyPrice Price, SupplyFinanceEntry[] Payments, SupplyFinanceEntry[] Invoices,
    SupplyPriceChange[] Changes, decimal? Payable, decimal Paid, decimal Invoiced, string PaymentStatus,
    string InvoiceStatus, decimal? Savings, decimal? UnpricedAmount)
{
    public SupplyPriceRevision[] PriceHistory { get; init; } = [];
}
public sealed record SupplyDetailView(SupplyRow Batch, DateOnly Today, DateOnly DrawingIssuedOn, string? Material,
    string? Specification, decimal? Demand, string[] Permissions, SupplyCommercial? Commercial,
    SupplyEvidence[] Files, SupplyVisit[] Visits, string[] AttachmentKinds, string[] IssueTypes, string[] Parties, string[] ImpactStages,
    string[] PriceStatuses, string[] TaxModes, string[] PaymentTypes, decimal FirstReceipt, decimal FirstInspection);
public sealed record SupplyEvidenceDownload(SupplyEvidence File, Stream Content);

public static class SupplyDetailRules
{
    public const int MaxAttachmentBytes = 10 * 1024 * 1024;
    public static readonly string[] Statuses = ["采购申请", "询价", "报价", "比价", "定标", "审批", "已下单"];
    public static readonly string[] TaxModes = ["含税", "未税"];
    public static readonly string[] PaymentTypes = ["预付款", "到货款", "验收款", "质保金", "其他"];
    public static readonly string[] AttachmentKinds = ["报价单", "采购订单", "图纸", "交期回复", "送货单", "检验报告", "现场照片", "其他"];
    private static readonly HashSet<string> FileTypes = new(StringComparer.OrdinalIgnoreCase)
        { ".pdf", ".png", ".jpg", ".jpeg", ".xlsx", ".docx", ".txt", ".csv" };
    private static readonly HashSet<string> ImageTypes = new(StringComparer.OrdinalIgnoreCase) { ".png", ".jpg", ".jpeg" };

    internal static string Text(string? value, string field, int limit, bool required = true)
    {
        var text = value?.Trim() ?? "";
        if (text.Length > limit || required && text.Length == 0)
            throw new PdmRuleException($"请核对{field}，最多填写 {limit} 个字符。");
        return text;
    }

    internal static decimal? Number(decimal? value, string field, decimal max = 999999999m)
    {
        if (value < 0 || value > max || value is decimal n && decimal.Round(n, 6) != n)
            throw new PdmRuleException($"请核对{field}，必须为有效的非负数，最多六位小数。");
        return value;
    }

    internal static SupplyPrice Normalize(SupplyPrice price)
    {
        if (!string.IsNullOrEmpty(price.Status) && !Statuses.Contains(price.Status) ||
            !string.IsNullOrEmpty(price.TaxMode) && !TaxModes.Contains(price.TaxMode))
            throw new PdmRuleException("请选择有效的采购状态和含税方式。");
        if (price.FinalPrice.HasValue && (string.IsNullOrEmpty(price.TaxMode) || price.TaxMode == "未税" && !price.TaxRate.HasValue))
            throw new PdmRuleException("填写最终采购价后，请确认含税方式。未税价格还需填写税率。");
        return price with
        {
            TaxRate = Number(price.TaxRate, "税率", 1),
            Target = Number(price.Target, "目标价"),
            FirstQuote = Number(price.FirstQuote, "首次报价"),
            FinalPrice = Number(price.FinalPrice, "最终采购价"),
            HistoricalPrice = Number(price.HistoricalPrice, "历史采购价"),
            Freight = Number(price.Freight, "运费"),
            Advance = Number(price.Advance, "预付款"), Arrival = Number(price.Arrival, "到货款"),
            Acceptance = Number(price.Acceptance, "验收款"), Retention = Number(price.Retention, "质保金"),
            ContractNumber = Text(price.ContractNumber, "合同号", 80, false),
            PaymentTerms = Text(price.PaymentTerms, "付款条件", 500, false)
        };
    }

    private static decimal Money(decimal amount) => Math.Round(amount, 2, MidpointRounding.AwayFromZero);

    internal static SupplyCommercial Commercial(SupplyDetailData details, decimal quantity)
    {
        var price = details.Price ?? new();
        decimal? payable = price.FinalPrice is decimal unit
            ? Money(unit * quantity * (price.TaxMode == "未税" ? 1 + (price.TaxRate ?? 0) : 1) + (price.Freight ?? 0)) : null;
        var paid = details.Payments.Sum(row => row.Amount);
        var invoiced = details.Invoices.Sum(row => row.Amount);
        return new(price, details.Payments, details.Invoices, details.PriceChanges, payable, paid, invoiced,
            Status(paid, "付款"), Status(invoiced, "开票"),
            price.HistoricalPrice.HasValue && price.FinalPrice.HasValue ? Money((price.HistoricalPrice.Value - price.FinalPrice.Value) * quantity) : null,
            price.DeferredPricing && !price.FinalPrice.HasValue ? Money((price.Target ?? price.HistoricalPrice ?? 0) * quantity) : 0)
            { PriceHistory = details.PriceHistory };
        string Status(decimal total, string action) => total == 0 ? $"未{action}" : payable is null ? $"已登记{action}，应付待确认"
            : total < payable ? $"部分{action}" : total == payable ? $"已全额{action}" : $"{action}金额超出应付";
    }

    internal static void RequireBusinessDate(DateOnly date, DateOnly today, string label)
    {
        if (date == default || date > today) throw new PdmRuleException($"请填写有效的{label}，不能晚于今天。");
    }

    internal static string SafeFile(string fileName, string kind, long length, bool photo)
    {
        if (length <= 0 || length > MaxAttachmentBytes) throw new PdmRuleException("单个附件必须大于零且不超过 10 MB。");
        var name = Text(fileName, "文件名", 160);
        if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name.Contains('/') || name.Contains((char)92)
            || name.Any(char.IsControl) || !AttachmentKinds.Contains(kind))
            throw new PdmRuleException("请选择有效的文件名及附件类型。");
        if (!(photo || kind == "现场照片" ? ImageTypes : FileTypes).Contains(Path.GetExtension(name)))
            throw new PdmRuleException(photo || kind == "现场照片" ? "现场照片支持 JPG、PNG 文件。" : "请选择支持的文档或图片格式。");
        return name;
    }
}
