using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

public sealed record SupplyNode(string Name, DateOnly Planned, DateOnly? Actual = null);
public sealed record SupplyEntry(Guid RequestId, string Kind, string Actor, DateTimeOffset At, string Text,
    string? Channel = null, DateOnly? Next = null, DateOnly? Before = null, DateOnly? After = null,
    string? Party = null, Guid? IssueId = null);
public sealed record SupplyLog(DateOnly? Original, string Category, SupplyNode[] Nodes, SupplyEntry[] Entries)
{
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
    Guid? IssueId = null, string? Category = null, SupplyNode[]? Nodes = null);

public static class SupplyRules
{
    public static readonly Dictionary<string, string[]> Templates = new()
    {
        ["机加工"] = ["图纸确认", "备料", "粗加工", "热处理", "精加工", "检验", "包装", "发货"],
        ["钣金"] = ["图纸确认", "备料", "粗加工", "精加工", "表面处理", "检验", "包装", "发货"],
        ["焊接"] = ["图纸确认", "备料", "焊接", "烤漆", "检验", "包装", "发货"],
        ["表面处理"] = ["图纸确认", "表面处理", "检验", "发货"],
        ["加急"] = ["图纸确认", "备料", "加工", "检验", "发货"],
        ["其他"] = ["图纸确认", "加工", "检验", "发货"]
    };
    public static readonly string[] Channels = ["电话", "微信", "邮件", "现场", "其他"];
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
            var archive = new SupplyArchive(lot.SupplierId, lot.Supplier, now, actor, lot.Supply ?? SupplyLog.Start(lot));
            return updated with { Supply = null, SupplyArchives = [..lot.SupplyArchives, archive] };
        }
        return updated.PromisedOn == lot.PromisedOn ? updated : updated with
        {
            Supply = (lot.Supply ?? SupplyLog.Start(lot)).Append(new(request, "Promise", actor, now,
                string.IsNullOrWhiteSpace(reason) ? "调整批次分配" : reason.Trim(), Before: lot.PromisedOn, After: updated.PromisedOn))
        };
    }

    public static ProductionLot Apply(ProductionLot lot, SupplyCommand input, string actor, DateTimeOffset now)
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
        SupplyEntry entry;
        switch (input.Kind)
        {
            case "Plan":
                if (input.Category is null || !Templates.ContainsKey(input.Category) || input.Nodes is not { Length: > 0 and <= 24 })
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
            case "Contact":
                if (!Channels.Contains(input.Channel) || input.Date < today)
                    throw new PdmRuleException("请选择催办方式，下次跟进日期不能早于今天。");
                entry = new(input.RequestId, input.Kind, actor, now, Required(input.Text, "催办内容"), input.Channel, input.Date);
                break;
            case "Issue":
                if (input.Date < today) throw new PdmRuleException("预计恢复日期不能早于今天。");
                entry = new(input.RequestId, input.Kind, actor, now, Required(input.Text, "异常说明"),
                    Next: input.Date, Party: Required(input.Party, "责任方", 60));
                break;
            case "Resolve":
                if (!log.OpenIssues().Any(e => e.RequestId == input.IssueId))
                    throw new PdmConflictException("该异常已解决或不属于当前批次，请刷新。");
                entry = new(input.RequestId, input.Kind, actor, now, Required(input.Text, "解决措施"), IssueId: input.IssueId);
                break;
            case "Promise":
                if (input.Date is null || input.Date == default(DateOnly) || input.Date == lot.PromisedOn)
                    throw new PdmRuleException("请选择新的承诺交期。");
                return RecordAllocation(lot, lot with { PromisedOn = input.Date }, input.RequestId, actor, now, Required(input.Text, "改期原因"));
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
        var next = last.Next ?? Day(last.At).AddDays(days);
        return next < promise ? next : promise.Value;
    }
}

public sealed record SupplyArchive(Guid? SupplierId, string? Supplier, DateTimeOffset At, string Actor, SupplyLog Log);
