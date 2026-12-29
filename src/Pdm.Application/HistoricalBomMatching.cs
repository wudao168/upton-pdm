using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

internal sealed class HistoricalBomMatch
{
    public Dictionary<ProjectBomHeaderKind, U9ItemReference> Mapped { get; } = [];
    public Dictionary<string, string[]> Candidates { get; } = [];
    public Dictionary<string, string> Codes { get; } = [];
    public string? Conflict { get; private set; }
    public bool MissingMaster { get; set; }
    public HistoricalBomEdge[] Contents { get; set; } = [];

    public HistoricalBomMatch Block(string reason)
    {
        Conflict = reason;
        return this;
    }
}

public sealed partial class HistoricalBomService
{
    private static readonly ProjectBomHeaderKind[] CollectionKinds =
        [ProjectBomHeaderKind.Standard, ProjectBomHeaderKind.NonStandard, ProjectBomHeaderKind.Electrical];

    // PLM 生成的合集名称带项目号。仅接受完整项目号前缀，避免按关键字猜测用途。
    internal static ProjectBomHeaderKind? CollectionKind(U9ItemReference item) =>
        CollectionKind(item.U9ItemName, item.U9Specification);

    internal static ProjectBomHeaderKind? CollectionKind(string? itemName, string? projectCode)
    {
        var name = itemName?.Trim();
        var prefix = projectCode + " ";
        return Classify(name?.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) == true
            ? name[prefix.Length..].Trim() : name);
    }

    // 预览、确认以及发布前检查共用同一套母件和合集规则。手选不能改变组织、规格、类型或 A1 关系。
    internal static HistoricalBomMatch MatchSource(HistoricalBomState state, U9ItemReference[] items,
        ILookup<string, HistoricalBomEdge> edges, IReadOnlyDictionary<string, string>? choices = null, bool masterOnly = false,
        IReadOnlySet<ProjectBomHeaderKind>? scope = null, IReadOnlySet<string>? managedCodes = null)
    {
        var result = new HistoricalBomMatch();
        if (!ValidKey(state.Code)) return result.Block("项目号格式需人工核对");
        // 发布只排除明确属于其他分类的合集。未知用途、同类多号及未能辨认的 A1 子件仍需核实。
        var ignored = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (scope is not null)
        {
            masterOnly = scope.Count == 1 && scope.Contains(ProjectBomHeaderKind.Master);
            bool Other(U9ItemReference item) => item.U9CategoryCode == "0201"
                && (masterOnly || CollectionKind(item) is { } kind && !scope.Contains(kind));
            foreach (var item in items.Where(Other))
                if (item.U9ItemCode is { } code) ignored.Add(code);
            items = items.Where(i => !Other(i)).ToArray();
            if (items.Any(i => i.U9ItemCode is { } code && ignored.Contains(code)))
                return result.Block("同一料号对应多个分类，请核对 U9C");
            state = state with { Current = state.Current.Where(p => scope.Contains(p.Key)).ToDictionary() };
        }
        if (items.Any(i => !string.Equals(i.U9Specification, state.Code, StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(i.U9ItemCode) || !ValidKey(i.U9ItemCode))
            || items.DistinctBy(i => i.U9ItemCode, StringComparer.OrdinalIgnoreCase).Count() != items.Length)
            return result.Block("料号重复、格式异常或规格与项目号不符，请核对 U9C");

        var masters = items.Where(i => i.U9CategoryCode is "0301" or "0302").ToArray();
        var children = items.Where(i => i.U9CategoryCode == "0201").ToArray();
        if (masters.Length == 0)
        {
            result.MissingMaster = true;
            return children.Length == 0 && state.Current.Count == 0 && choices is not { Count: > 0 }
                ? result : result.Block("缺少对应的 U9C 主料号，存在孤立合集、现有绑定或过期选择，请复核");
        }

        U9ItemReference? Pick(ProjectBomHeaderKind kind, U9ItemReference[] group)
        {
            var key = kind.ToString();
            var codes = group.Select(i => i.U9ItemCode!).Order(StringComparer.Ordinal).ToArray();
            var current = state.Current.GetValueOrDefault(kind);
            var choice = choices?.GetValueOrDefault(key);
            if (group.Length > 1 && current is null) result.Candidates[key] = codes;
            var code = current ?? (group.Length == 1 ? codes[0] : choice);
            var selected = group.SingleOrDefault(i => i.U9ItemCode == code);
            result.Codes[key] = selected?.U9ItemCode ?? string.Join("、", codes);
            if (selected is not null) result.Mapped.Add(kind, selected);
            return selected;
        }

        var master = Pick(ProjectBomHeaderKind.Master, masters);
        if (master is null) return result.Block(state.Current.ContainsKey(ProjectBomHeaderKind.Master)
            ? "已有主料号与 U9C 不同，不覆盖" : "主料号不唯一，请选择后重新核对");
        if (master.U9CategoryCode != state.Category) return result.Block("主料号分类与项目不符");
        if (masterOnly || scope is not null && children.Length == 0 && !edges.Contains(master.U9ItemCode!)
            && state.Current.Keys.All(k => k == ProjectBomHeaderKind.Master))
            return EffectiveHeader(master) ? result : result.Block($"{master.U9ItemCode} 已停用或料品资料不完整");
        result.Contents = edges[master.U9ItemCode!].ToArray();
        if (result.Contents.Any(e => string.IsNullOrWhiteSpace(e.Component) || string.IsNullOrWhiteSpace(e.BomId)))
            return result.Block("主 BOM 关系不完整，请核对 U9C");
        if (result.Contents.Length == 0 || result.Contents.Any(e => !e.Approved) ||
            result.Contents.DistinctBy(e => e.BomId).Count() != 1)
            return result.Block("缺少唯一、已核准且有有效子件的 A1 主 BOM");

        if (!state.Parent)
        {
            var unresolved = false;
            var attached = result.Contents.Select(e => e.Component).ToHashSet(StringComparer.Ordinal);
            foreach (var group in children.GroupBy(i => scope is null ? Classify(i.U9ItemName) : CollectionKind(i)))
            {
                if (group.Key is not { } kind) return result.Block($"请核对合集 {group.First().U9ItemCode} 的用途或追加关系");
                var selected = Pick(kind, group.ToArray());
                if (selected is null) unresolved = true;
                else if (!attached.Contains(selected.U9ItemCode!))
                    return result.Block($"合集 {selected.U9ItemCode} 未挂在所选主 BOM 的 A1 版本下");
            }
            if (unresolved) return result.Block("同类合集存在多个料号或与已有绑定不同，请核对主 BOM 后选择");
            var selectedCodes = result.Mapped.Values.Select(i => i.U9ItemCode).ToHashSet();
            if (attached.Any(c => c.StartsWith("0201", StringComparison.Ordinal) && !selectedCodes.Contains(c)
                && !ignored.Contains(c) && managedCodes?.Contains(c) != true))
                return result.Block("主 BOM 存在其他合集或同类多条有效关系，请先核对 U9C");
        }

        if (choices is not null && choices.Any(c => (!result.Candidates.ContainsKey(c.Key)
            && !state.Current.Any(kv => kv.Key.ToString() == c.Key && kv.Value == c.Value))
            || string.IsNullOrWhiteSpace(c.Value) || result.Codes.GetValueOrDefault(c.Key) != c.Value))
            return result.Block("候选料号已变化或不在可选范围，请重新核对");
        if (state.Current.Any(kv => result.Codes.GetValueOrDefault(kv.Key.ToString()) != kv.Value))
            return result.Block("现有绑定不同，不覆盖");
        foreach (var item in result.Mapped.Values)
            if (!EffectiveHeader(item))
                return result.Block($"{item.U9ItemCode} 已停用或料品资料不完整");
        return result;
    }

    private static bool EffectiveHeader(U9ItemReference item) =>
        U9MaterialContract.EffectiveState(item) == true && !string.IsNullOrWhiteSpace(item.U9ItemName)
        && !string.IsNullOrWhiteSpace(item.U9UnitCode) && !string.IsNullOrWhiteSpace(item.U9ItemId);
}
