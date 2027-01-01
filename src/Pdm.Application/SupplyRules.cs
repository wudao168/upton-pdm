using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

public sealed record SupplyNode(string Name, DateOnly Planned, DateOnly? Actual = null);
public sealed record SupplyEntry(Guid RequestId, string Kind, string Actor, DateTimeOffset At, string Text,
    string? Channel = null, DateOnly? Next = null, DateOnly? Before = null, DateOnly? After = null,
    string? Party = null, Guid? IssueId = null, Guid? ReworkId = null)
{
    public string? Counterparty { get; init; }
    public DateOnly? ConfirmedOn { get; init; }
    public string? IssueType { get; init; }
    public string? Solution { get; init; }
    public bool Escalated { get; init; }
    public SupplyChange? Change { get; init; }
}

public sealed record SupplyMaterial(string? ModulePosition, string? ImpactStage);
public sealed record SupplyChange(string Number, decimal? PreviousQuantity, decimal? ProposedQuantity,
    DateOnly? PreviousPromise, DateOnly? ProposedPromise);
public sealed record SupplyLog(DateOnly? Original, string Category, SupplyNode[] Nodes, SupplyEntry[] Entries)
{
    public SupplyMaterial? Material { get; init; }
    public static SupplyLog Start(ProductionLot lot) => new(lot.PromisedOn, "", [], []);
    public SupplyLog Append(SupplyEntry entry) => this with { Entries = [..Entries, entry] };
    public SupplyEntry[] OpenIssues()
    {
        var closed = Entries.Where(e => e.Kind == "Resolve").Select(e => e.IssueId).ToHashSet();
        return Entries.Where(e => e.Kind == "Issue" && !closed.Contains(e.RequestId)).ToArray();
    }
}
public sealed record SupplyCommand(Guid RequestId, Guid LotId, long ExpectedRowVersion, string Kind,
    string? Text = null, string? Channel = null, DateOnly? Date = null, string? Party = null,
    Guid? IssueId = null, string? Category = null, SupplyNode[]? Nodes = null)
{
    public string? Counterparty { get; init; }
    public DateOnly? ConfirmedOn { get; init; }
    public string? IssueType { get; init; }
    public string? Solution { get; init; }
    public bool Escalated { get; init; }
    public SupplyMaterial? Material { get; init; }
    public string? ChangeNumber { get; init; }
    public decimal? ProposedQuantity { get; init; }
}

public static class SupplyRules
{
    public static readonly Dictionary<string, string[]> Templates = LoadTemplates();

    private static Dictionary<string, string[]> LoadTemplates()
    {
        using var resource = typeof(SupplyRules).Assembly.GetManifestResourceStream("SupplyNodeTemplates.json")
            ?? throw new InvalidOperationException("缺少外协工序计划模板配置。");
        return System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string[]>>(resource)
            ?? throw new InvalidOperationException("外协工序模板配置为空。");
    }

    public static bool PurchaseCategory(string category) => !category.StartsWith("加急-", StringComparison.Ordinal) && Templates.ContainsKey(category);
    public static readonly string[] Channels = ["电话", "微信", "邮件", "现场", "其他"];
    public static readonly string[] IssueTypes = ["产能不足", "材料延期", "工艺异常", "质量返工", "图纸变更", "物流异常", "其他"];
    public static readonly string[] Parties = ["供应商", "采购", "设计", "质量", "客户"];
    public static readonly string[] ImpactStages = ["机加", "装配", "电气", "检验", "交付", "其他"];
    public static bool NonStandard(ReleaseScope scope) => scope is ReleaseScope.NonStandardLongLead
        or ReleaseScope.NonStandardSupplement or ReleaseScope.NonStandardWithDrawing;
    public static DateOnly Day(DateTimeOffset time) => DateOnly.FromDateTime(time.ToOffset(TimeSpan.FromHours(8)).DateTime);

    public static ProductionLot RecordAllocation(ProductionLot lot, ProductionLot updated,
        Guid request, string actor, DateTimeOffset now, string? reason)
    {
        if (lot.Route != "External") return updated;
        if (updated.Route != lot.Route || lot.SupplierId != updated.SupplierId ||
            lot.SupplierId is null && lot.Supplier != updated.Supplier)
        {
            // 改派后另起跟单，保留旧供应商的记录，但不带入新任务。
            var archive = new SupplyArchive(lot.SupplierId, lot.Supplier, now, actor, lot.Supply ?? SupplyLog.Start(lot))
            { Detail = lot.SupplyDetail };
            return updated with { Supply = null, SupplyDetail = null, SupplyArchives = [..lot.SupplyArchives, archive] };
        }
        return updated.PromisedOn == lot.PromisedOn ? updated : updated with
        {
            Supply = (lot.Supply ?? SupplyLog.Start(lot)).Append(new(request, "Promise", actor, now,
                string.IsNullOrWhiteSpace(reason) ? "调整批次分配" : reason.Trim(), Before: lot.PromisedOn, After: updated.PromisedOn))
        };
    }

    public static ProductionLot Apply(ProductionLot lot, SupplyCommand input, string actor, DateTimeOffset now, Guid? reworkId = null)
    {
        var log = lot.Supply ?? SupplyLog.Start(lot);
        if (input.RequestId == Guid.Empty || input.LotId != lot.Id || lot.Route != "External")
            throw new PdmRuleException("请重新选择有效的外协批次。");
        if (log.Entries.Any(e => e.RequestId == input.RequestId)) return lot;
        var today = Day(now);
        string Required(string? value, string label, int limit = 500)
        {
            if (string.IsNullOrWhiteSpace(value) || value.Trim().Length > limit)
                throw new PdmRuleException($"请填写{label}，最多 {limit} 个字符。");
            return value.Trim();
        }
        string? Optional(string? value, string label, int limit) =>
            string.IsNullOrWhiteSpace(value) ? null : Required(value, label, limit);
        if (input.ConfirmedOn > today || input.ConfirmedOn == default(DateOnly))
            throw new PdmRuleException("确认日期不能晚于今天。");
        var counterparty = Optional(input.Counterparty, "确认对方姓名", 60);
        SupplyEntry entry;
        switch (input.Kind)
        {
            case "Material":
                if (input.Material is null || input.Category is null || !PurchaseCategory(input.Category))
                    throw new PdmRuleException("请选择采购类别。");
                var impact = Optional(input.Material.ImpactStage, "影响环节", 30);
                log = log with
                {
                    Material = new(Optional(input.Material.ModulePosition, "模块行位", 80), impact),
                    Category = input.Category
                };
                entry = new(input.RequestId, input.Kind, actor, now, "维护外协跟单资料");
                break;
            case "Change":
                if (input.ProposedQuantity is < 0 or > 999999999 || input.Date == default(DateOnly))
                    throw new PdmRuleException("请核对变更后的数量及交期。");
                var number = Required(input.ChangeNumber, "ECN 或图纸变更号", 80);
                entry = new(input.RequestId, input.Kind, actor, now, Required(input.Text, "变更说明"))
                {
                    Change = new(number, lot.Quantity, input.ProposedQuantity, lot.PromisedOn, input.Date)
                };
                break;
            case "Plan":
                if (input.Category is null || !PurchaseCategory(input.Category) || input.Nodes is not { Length: > 0 and <= 24 })
                    throw new PdmRuleException("请选择加工类别并填写 1 到 24 个节点。");
                var nodes = input.Nodes.Select(n => n is null ? throw new PdmRuleException("请补全节点。")
                    : n with { Name = Required(n.Name, "节点名称", 24) }).ToArray();
                if (nodes.Select(n => n.Name).Distinct().Count() != nodes.Length ||
                    nodes.Any(n => n.Planned == default || n.Actual == default(DateOnly) || n.Actual > today) ||
                    nodes.Zip(nodes.Skip(1)).Any(pair => pair.First.Planned > pair.Second.Planned))
                    throw new PdmRuleException("节点不能重名，计划日期须顺序排列，实际日期不能晚于今天。");
                if (log.Nodes.Any(n => n.Actual.HasValue && !nodes.Contains(n)))
                    throw new PdmRuleException("已完成节点不可删除或覆盖，请保留原记录。");
                log = log with { Nodes = nodes, Category = input.Category };
                entry = new(input.RequestId, input.Kind, actor, now,
                    $"{log.Category} · " + string.Join("、", nodes.Select(n => $"{n.Name} {n.Planned:MM-dd}" + (n.Actual.HasValue ? $"（完成 {n.Actual:MM-dd}）" : ""))));
                break;
            case "ReworkContact":
            case "Contact":
                if (!Channels.Contains(input.Channel) || input.Date < today)
                    throw new PdmRuleException("请选择催办方式，下次跟进日期不能早于今天。");
                entry = new(input.RequestId, input.Kind, actor, now, Required(input.Text, "催办内容"), input.Channel, input.Date, ReworkId: reworkId)
                { Counterparty = counterparty, ConfirmedOn = input.ConfirmedOn };
                break;
            case "Issue":
                if (input.Date < today) throw new PdmRuleException("预计恢复日期不能早于今天。");
                if (input.IssueType is not null && !IssueTypes.Contains(input.IssueType))
                    throw new PdmRuleException("请选择有效的异常类型。");
                entry = new(input.RequestId, input.Kind, actor, now, Required(input.Text, "临时措施"),
                    Next: input.Date, Party: Required(input.Party, "责任方", 60))
                { IssueType = input.IssueType, Solution = Optional(input.Solution, "解决方案", 500), Escalated = input.Escalated };
                break;
            case "Resolve":
                if (!log.OpenIssues().Any(e => e.RequestId == input.IssueId))
                    throw new PdmConflictException("该异常已解决或不属于当前批次，请刷新。");
                entry = new(input.RequestId, input.Kind, actor, now, Required(input.Text, "解决措施"), IssueId: input.IssueId);
                break;
            case "ReworkPromise":
                var before = log.Entries.LastOrDefault(e => e.Kind == input.Kind && e.ReworkId == reworkId)?.After;
                if (!reworkId.HasValue || !input.Date.HasValue || input.Date < today || input.Date == before)
                    throw new PdmRuleException("请选择新的返工承诺日期，不能早于今天。");
                entry = new(input.RequestId, input.Kind, actor, now, Required(input.Text, "返工交期说明"),
                    Before: before, After: input.Date, ReworkId: reworkId)
                { Counterparty = counterparty, ConfirmedOn = input.ConfirmedOn };
                break;
            case "Promise":
                if (input.Date is null || input.Date == default(DateOnly) || input.Date == lot.PromisedOn)
                    throw new PdmRuleException("请选择新的承诺交期。");
                entry = new(input.RequestId, input.Kind, actor, now, Required(input.Text, "改期原因"),
                    Before: lot.PromisedOn, After: input.Date)
                { Counterparty = counterparty, ConfirmedOn = input.ConfirmedOn };
                lot = lot with { PromisedOn = input.Date };
                break;
            default: throw new PdmRuleException("请选择有效的跟单操作。");
        }
        return lot with { Supply = log.Append(entry) };
    }

    public static string Alert(DateOnly? promise, DateOnly today) => (promise?.DayNumber - today.DayNumber) switch
    {
        null => "待确认", < 0 => "已延期", 0 => "今日到期", <= 3 => "3天内到期", <= 7 => "7天内到期", _ => "正常"
    };

    public static DateOnly Next(DateOnly today, DateOnly? promise, SupplyEntry? last, bool urgent)
    {
        if (last is null || !promise.HasValue || promise <= today) return today;
        int days = (promise.Value.DayNumber - today.DayNumber) switch { <= 3 => 1, <= 7 => 3, _ => urgent ? 2 : 5 };
        var next = last.Next ?? (last.ConfirmedOn ?? Day(last.At)).AddDays(days);
        return next < promise ? next : promise.Value;
    }
}

public sealed record SupplyArchive(Guid? SupplierId, string? Supplier, DateTimeOffset At, string Actor, SupplyLog Log)
{
    [System.Text.Json.Serialization.JsonIgnore] public SupplyDetailData? Detail { get; init; }
}
