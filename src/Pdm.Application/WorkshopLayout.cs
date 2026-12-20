using System.Globalization;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

public sealed record WorkshopHall(string Id, string Name, decimal X, decimal Y, decimal Width, decimal Height);
public sealed record WorkshopFacilityType(string Id, string Name, string Color, string Kind, string? Appearance = null);
// 相对所属车间的网格坐标，从左上角起算。框选偶数行或列时中心可落在格线上。
public sealed record WorkshopAnnotation(string HallId, decimal X, decimal Y, string Text);
public sealed record WorkshopPlan(decimal CellWidth, decimal CellHeight, WorkshopHall[] Halls,
    Dictionary<string, string> Facilities, WorkshopFacilityType[] Custom, WorkshopFacilityType[]? Overrides = null,
    WorkshopAnnotation[]? Annotations = null)
{
    public static WorkshopPlan Initial() => new(2, 2,
        new[] { "A", "B", "C" }.Select((id, i) => new WorkshopHall(id, $"{id} 车间", 20 * i, 0, 20, 80)).ToArray(),
        Enumerable.Range(0, 40).ToDictionary(row => $"v:A.10.{row}", _ => "wall"), []);
}

public sealed record WorkshopPlanInput(long Version, WorkshopPlan Plan);
public sealed record WorkshopAllocationInput(long Version, Guid ProjectId, string[] Cells, string Color, DateOnly StartDate,
    DateOnly? ExpectedReleaseDate = null, string? Remark = null, string[]? ReplaceCells = null);
public sealed record WorkshopReleaseInput(long Version, Guid ProjectId, string[]? Cells, bool All, DateOnly? Date = null);
public sealed record WorkshopVersion(long Version);
public sealed record WorkshopProject(Guid Id, string Code, string Name, string ManagerName, DateOnly? DeliveryDate, bool CanAssign,
    Guid? RootProjectId, bool IsSubproject, string? CustomerName, string? ExecutionUnitName,
    string? MechanicalAssemblyName, string? ElectricalAssemblyName);
public sealed record WorkshopAllocation(Guid Id, Guid? ProjectId, string[] Cells, string Color, DateOnly StartDate,
    DateOnly? ExpectedReleaseDate, string Remark);
public sealed record WorkshopHistory(long Version, string Action, Guid? ProjectId, string? ProjectName, int CellCount,
    string[] Cells, string[] PreviousCells, DateTimeOffset At, string ActorName);
public sealed record WorkshopLayoutView(long Version, WorkshopPlan Plan, WorkshopProject[] Projects,
    WorkshopAllocation[] Allocations, WorkshopHistory[] History, bool CanManage, bool CanAssign, bool CanUndo, DateOnly Today,
    string[] ReservedCells);

// Each version has an immutable plan and the still-active allocations (including reservations).
// A release changes only the next version. Earlier layouts remain readable, even after a resize.
public sealed record WorkshopRevision(WorkshopPlan Plan, WorkshopAllocation[] Allocations, Guid ActorId,
    DateOnly BusinessDate, WorkshopHistory Change)
{
    public static WorkshopRevision Empty() => new(WorkshopPlan.Initial(), [], Guid.Empty, default,
        new(0, "", null, null, 0, [], [], default, ""));
}

public interface IWorkshopStore
{
    Task<WorkshopRevision?> LatestAsync(Guid company, DateOnly? through, CancellationToken ct);
    Task<IReadOnlyList<WorkshopHistory>> HistoryAsync(Guid company, long throughVersion, CancellationToken ct);
    Task<WorkshopRevision?> PreviousAsync(Guid company, long version, CancellationToken ct);
    Task<bool> AppendAsync(Guid company, WorkshopRevision revision, CancellationToken ct);
}

internal sealed class WorkshopGrid
{
    private const int MaxCells = 20_000;
    private readonly Dictionary<string, (WorkshopHall Hall, int Columns, int Rows)> bounds = new(StringComparer.Ordinal);
    private readonly WorkshopPlan plan;
    private static readonly Dictionary<string, (string Kind, string Name)> BuiltIn = new(StringComparer.Ordinal)
    {
        ["pass"] = ("cell", "过道"), ["block"] = ("cell", "障碍物"), ["column"] = ("cell", "格内立柱"),
        ["fire"] = ("cell", "消防栓"), ["machine"] = ("cell", "设备"), ["wall"] = ("line", "墙体"),
        ["gate"] = ("line", "大门"), ["pier"] = ("point", "边线立柱")
    };

    public WorkshopGrid(WorkshopPlan plan)
    {
        if (plan?.Halls is not { Length: > 0 } || plan.Facilities is null || plan.Custom is null ||
            !Dimension(plan.CellWidth) || !Dimension(plan.CellHeight))
            throw new PdmRuleException("请检查车间、设施清单和单元格尺寸。");
        this.plan = plan;
        var total = 0;
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var hall in plan.Halls)
        {
            if (hall is null || !ValidId(hall.Id) || !ValidName(hall.Name) ||
                !names.Add(hall.Name.Trim()) || bounds.ContainsKey(hall.Id))
                throw new PdmRuleException("请填写有效且不重复的车间名称和编号。");
            if (!Dimension(hall.Width) || !Dimension(hall.Height) || !Position(hall.X) || !Position(hall.Y))
                throw new PdmRuleException("车间尺寸需在 0.01 至 5000 米之间，坐标绝对值不超过 100000 米，最多四位小数。");
            var columns = (int)(hall.Width / plan.CellWidth);
            var rows = (int)(hall.Height / plan.CellHeight);
            if (columns == 0 || rows == 0) throw new PdmRuleException("每个车间至少要能容纳一个完整单元格。");
            if (total + (long)columns * rows > MaxCells) throw new PdmRuleException("总格数超过 20000，请增大单元格尺寸。");
            total += columns * rows;
            bounds.Add(hall.Id, (hall, columns, rows));
        }
        var active = new List<WorkshopHall>();
        foreach (var hall in plan.Halls.OrderBy(h => h.X))
        {
            active.RemoveAll(left => left.X + left.Width <= hall.X);
            if (active.Any(other => hall.Y < other.Y + other.Height && other.Y < hall.Y + hall.Height))
                throw new PdmRuleException("车间位置重叠，请调整后再保存。");
            active.Add(hall);
        }
        CheckFacilities();
        CheckAnnotations();
    }

    private static bool Dimension(decimal value) => value is >= .01m and <= 5000m && decimal.Round(value, 4) == value;
    private static bool Position(decimal value) => value is >= -100000m and <= 100000m && decimal.Round(value, 4) == value;
    private static bool ValidName(string? value) => !string.IsNullOrWhiteSpace(value) && value.Length <= 64 && !value.Any(char.IsControl);
    private static bool ValidId(string? value) => value is { Length: > 0 and <= 64 }
        && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');
    internal static bool ValidColor(string? value) => value is { Length: 7 } && value[0] == '#' && value.Skip(1).All(char.IsAsciiHexDigit);

    private static bool ValidAppearance(WorkshopFacilityType item) => item.Kind switch
    {
        "cell" => item.Appearance is null or "solid" or "hatch" or "ring" or "bar" or "frame",
        "line" => item.Appearance is null or "line" or "dashed" or "double" or "gate",
        "point" => item.Appearance is null or "pier" or "circle" or "square",
        _ => false
    };

    private void CheckAnnotations()
    {
        if (plan.Annotations is not { Length: > 0 } annotations) return;
        var anchors = new HashSet<(string, decimal, decimal)>();
        foreach (var note in annotations)
        {
            if (note is null || !ValidName(note.Text))
                throw new PdmRuleException("请填写有效的单行文字注释，最多 64 个字符。");
            if (!ValidId(note.HallId) || !bounds.TryGetValue(note.HallId, out var box) ||
                note.X <= 0 || note.X >= box.Columns || note.Y <= 0 || note.Y >= box.Rows ||
                note.X % .5m != 0 || note.Y % .5m != 0)
                throw new PdmRuleException("文字注释超出车间网格或位置无效，请先移动或删除相关注释。");
            if (!anchors.Add((note.HallId, note.X, note.Y)))
                throw new PdmRuleException("同一位置已有文字注释，请更换位置或编辑原注释。");
        }
    }

    private void CheckFacilities()
    {
        // Overrides belong to a single revision. They never change placement or ownership.
        var types = new Dictionary<string, (string Kind, string Name)>(BuiltIn, StringComparer.Ordinal);
        var edited = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in plan.Overrides ?? [])
        {
            if (item is null || !ValidId(item.Id) || !BuiltIn.TryGetValue(item.Id, out var original) ||
                original.Kind != item.Kind || !edited.Add(item.Id) || !ValidName(item.Name) ||
                !ValidColor(item.Color) || !ValidAppearance(item))
                throw new PdmRuleException("请核对内置设施的名称、颜色和外观，保留原有布置方式且每种设施只设置一次。");
            types[item.Id] = (item.Kind, item.Name);
        }
        foreach (var custom in plan.Custom)
        {
            if (custom is null || !ValidId(custom.Id) || !ValidName(custom.Name) || !ValidColor(custom.Color) ||
                !ValidAppearance(custom) || !types.TryAdd(custom.Id, (custom.Kind, custom.Name)))
                throw new PdmRuleException("自定义设施编号不能重复，请检查名称、颜色、外观和布置方式。");
        }
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (types.Values.Any(type => !names.Add(type.Name.Trim())))
            throw new PdmRuleException("设施名称不能重复，请核对内置设施和自定义设施的名称。");
        // The two owners of a shared edge may refer to one and the same physical segment.
        var points = new HashSet<(decimal X, decimal Y)>();
        var lines = new List<(char Direction, decimal Axis, decimal Offset)>();
        foreach (var (identifier, kind) in plan.Facilities)
        {
            var direction = identifier.Length > 1 && identifier[1] == ':' ? identifier[0] : 'c';
            var expected = direction switch { 'v' or 'h' => "line", 'p' => "point", _ => "cell" };
            if (direction is not ('v' or 'h' or 'p' or 'c') ||
                kind is null || !types.TryGetValue(kind, out var type) || type.Kind != expected)
                throw new PdmRuleException("设施类型与布置方式不符，请核对占格设施、线段和点位。");
            var seat = Locate(direction == 'c' ? identifier : identifier[2..], direction);
            if (direction == 'p' && !points.Add(seat))
                throw new PdmRuleException("同一位置已有边线立柱或其他点位，请调整后保存。");
            if (direction == 'h') lines.Add(('h', seat.Y, seat.X));
            if (direction == 'v') lines.Add(('v', seat.X, seat.Y));
        }
        foreach (var group in lines.GroupBy(line => (line.Direction, line.Axis)))
        {
            decimal? end = null;
            foreach (var segment in group.OrderBy(line => line.Offset))
            {
                if (segment.Offset < end) throw new PdmRuleException("边线设施重叠，请检查相邻车间的墙体和门。");
                end = segment.Offset + (segment.Direction == 'v' ? plan.CellHeight : plan.CellWidth);
            }
        }
    }

    private static bool Index(string part, out int index) =>
        int.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out index) && part == index.ToString(CultureInfo.InvariantCulture);

    private (decimal X, decimal Y) Locate(string? id, char direction)
    {
        if (id is not { Length: <= 80 } || id.Split('.') is not [var hallId, var column, var row] ||
            !bounds.TryGetValue(hallId, out var box) || !Index(column, out var x) || !Index(row, out var y) ||
            x > box.Columns - (direction is 'v' or 'p' ? 0 : 1) || y > box.Rows - (direction is 'h' or 'p' ? 0 : 1))
            throw new PdmRuleException("位置超出车间可用网格或编号无效，请核对车间尺寸和格子位置。");
        return (box.Hall.X + x * plan.CellWidth, box.Hall.Y + y * plan.CellHeight);
    }

    public void CheckCells(IEnumerable<string> cells)
    {
        foreach (var cell in cells)
        {
            Locate(cell, 'c');
            if (plan.Facilities.ContainsKey(cell)) throw new PdmRuleException("所选位置与过道或固定设施冲突，请调整范围。");
        }
    }

    // The input is a set, not an ordered list. Matching by physical displacement also works when a move
    // overlaps the original footprint or spans neighboring halls with different origins.
    public Dictionary<string, string>? Translation(string[] before, string[] after)
    {
        if (before.Length == 0 || before.Length != after.Length) return null;
        var source = before.ToDictionary(id => Locate(id, 'c'));
        var target = after.ToDictionary(id => Locate(id, 'c'));
        var (x, y) = source.Keys.Min();
        var (u, v) = target.Keys.Min();
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (point, cell) in source)
        {
            if (!target.TryGetValue((point.X + u - x, point.Y + v - y), out var destination)) return null;
            map.Add(cell, destination);
        }
        return map;
    }
}
