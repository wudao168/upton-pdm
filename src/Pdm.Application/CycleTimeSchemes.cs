using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

public sealed record CycleTimeSchemeSummary(Guid Id, string ProjectNumber, string ProjectName, string Customer,
    string ProductName, JsonElement RequiredCycleTime, string Author, DateTimeOffset SavedAt)
{
    public bool CanUpdate { get; init; } = true;
}

public sealed record CycleTimeSchemeRecord(CycleTimeSchemeSummary Summary, Guid SavedBy, byte[] ContentHash, string SchemeJson)
{
    public CycleTimeSchemeSummary Replay(CycleTimeSchemeRecord candidate, bool updating)
    {
        if (updating && SavedBy != candidate.SavedBy)
            throw new PdmNotFoundException("没有找到本人提交的节拍方案，请刷新记录。");
        if (SavedBy == candidate.SavedBy && ContentHash.AsSpan().SequenceEqual(candidate.ContentHash)) return Summary;
        throw new PdmConflictException(updating
            ? "此节拍方案已有更新。请从记录查询重新打开并核对最新内容。"
            : "此节拍方案已保存。请从记录查询重新打开并核对最新内容。");
    }
}

public sealed record CycleTimeSchemePage(IReadOnlyList<CycleTimeSchemeSummary> Items, long Total, int Page, int PageSize);

public sealed record CycleTimeSchemeQuery(string Search, int Page, int PageSize, string Customer = "")
{
    public const int MaximumSearchLength = 160;
    public int Offset => (Page - 1) * PageSize;

    public bool Matches(CycleTimeSchemeSummary scheme) =>
        (Customer.Length == 0 || CultureInfo.InvariantCulture.CompareInfo.IndexOf(scheme.Customer, Customer,
            CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace | CompareOptions.IgnoreWidth | CompareOptions.IgnoreKanaType) >= 0)
        && (Search.Length == 0 || new[]
        {
            scheme.ProjectNumber, scheme.ProjectName, scheme.Customer, scheme.ProductName, scheme.Author
        }.Any(value => value.Contains(Search, StringComparison.OrdinalIgnoreCase)));

    public static CycleTimeSchemeQuery Create(string? search, int? page, int? pageSize, string? customer = null)
    {
        var query = new CycleTimeSchemeQuery(search?.Trim() ?? "", page ?? 1, pageSize ?? 20, customer?.Trim() ?? "");
        if (query.Search.Length > MaximumSearchLength) throw new PdmRuleException($"方案搜索词不能超过 {MaximumSearchLength} 个字符。");
        if (query.Customer.Length > MaximumSearchLength) throw new PdmRuleException($"客户名称搜索词不能超过 {MaximumSearchLength} 个字符。");
        if (query.Page is < 1 or > 10000 || query.PageSize is < 1 or > 100)
            throw new PdmRuleException("页码须在 1 至 10000 之间，每页须在 1 至 100 条之间。");
        return query;
    }
}

public sealed record SaveCycleTimeSchemeRequest(Guid Id, JsonElement Scheme, bool Overwrite = false, DateTimeOffset? ExpectedSavedAt = null);

public static partial class CycleTimeSchemes
{
    public const int MaximumRequestBytes = 16 * 1024 * 1024;
    private const int MaximumSteps = 150_000;
    private const int MaximumProjectText = 255;
    private const int MaximumIdentifier = 160;
    private const int MaximumNumericText = 64;
    private static readonly DateTimeOffset MinimumSavedAt = new(1000, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly JsonElement EmptyValue = JsonSerializer.SerializeToElement("");
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        // The scheme is stored and sent as JSON. Preserve UTF-8 text within the file-size limit.
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static CycleTimeSchemeRecord Prepare(SaveCycleTimeSchemeRequest request, CurrentTenant tenant, DateTimeOffset savedAt)
    {
        if (request.Id == Guid.Empty) throw new PdmRuleException("请提供有效的方案保存编号。");
        if (request.ExpectedSavedAt is { } expected)
        {
            if (!request.Overwrite) throw new PdmRuleException("节拍方案的保存版本无效，请从记录查询重新打开。");
            RequireRevision(expected);
        }
        Scheme? input;
        try { input = request.Scheme.ValueKind == JsonValueKind.Object ? request.Scheme.Deserialize<Scheme>(JsonOptions) : null; }
        catch (JsonException) { throw new PdmRuleException("节拍方案字段格式无效，请核对后重试。"); }
        if (input is not { Version: 2, Project: { }, Steps: { Length: <= MaximumSteps } })
            throw new PdmRuleException("节拍方案须使用第 2 版格式，且包含项目信息和工序清单。");

        var project = new SchemeProject(
            Text(input.Project.Number, MaximumIdentifier), Text(input.Project.Name), Text(input.Project.Customer), "",
            Text(input.Project.Notes, 12000), Text(input.Project.ProductName), Numeric(input.Project.RequiredCycleTime, positive: true),
            ReferenceId(input.Project.ProjectId), ReferenceId(input.Project.CustomerId));
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var normalized = input with
        {
            Project = project,
            Resources = Names(input.Resources),
            SharedResources = Names(input.SharedResources),
            Quantity = Numeric(input.Quantity),
            Feed = Numeric(input.Feed),
            FeedQuantity = NormalizeFeedQuantity(input.FeedQuantity),
            Stations = Numeric(input.Stations),
            GanttRowOrder = NormalizeGanttRowOrder(input.GanttRowOrder),
            Steps = input.Steps.Select(step =>
            {
                if (step is null || string.IsNullOrWhiteSpace(step.Id) || !ids.Add(step.Id))
                    throw new PdmRuleException("工序编号不能为空或重复。");
                return new SchemeStep(Text(step.Id, MaximumIdentifier), Text(step.Name), Text(step.Resource),
                    Names(step.Resources), Numeric(step.Duration), Names(step.Preds, MaximumSteps, MaximumIdentifier),
                    Text(step.Sync, MaximumIdentifier), Text(step.Handoff, MaximumIdentifier), Text(step.Target, MaximumIdentifier), Text(step.Buffer));
            }).ToArray()
        };

        var name = tenant.UserDisplayName?.Trim();
        var author = string.IsNullOrEmpty(name) || string.Equals(name, tenant.Username, StringComparison.OrdinalIgnoreCase)
            ? "姓名待补充" : name;
        return BuildRecord(request.Id, normalized, project, author, tenant.UserId, savedAt, request.ExpectedSavedAt);
    }

    private static CycleTimeSchemeRecord BuildRecord(Guid id, Scheme normalized, SchemeProject project, string author,
        Guid owner, DateTimeOffset savedAt, DateTimeOffset? expectedSavedAt)
    {
        // Excluding the name from the hash keeps retries stable when the account's display name changes.
        var requestBytes = JsonSerializer.SerializeToUtf8Bytes(normalized, JsonOptions);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(normalized with { Project = project with { Author = author } }, JsonOptions);
        if (bytes.Length > MaximumRequestBytes) throw new PdmRuleException("节拍方案超过 16 MB，请减少工序或说明内容后重试。");
        var savedAtTicks = savedAt.UtcTicks / 10 * 10;
        // Use a strictly increasing revision even when two saves share a clock tick or the clock moves backwards.
        if (expectedSavedAt is { } previous) savedAtTicks = Math.Max(savedAtTicks, previous.UtcTicks + 10);
        var savedAtMicroseconds = new DateTimeOffset(savedAtTicks, TimeSpan.Zero);
        return new CycleTimeSchemeRecord(
            new CycleTimeSchemeSummary(id, project.Number!, project.Name!, project.Customer!, project.ProductName!,
                project.RequiredCycleTime, author, savedAtMicroseconds), owner, SHA256.HashData(requestBytes), Encoding.UTF8.GetString(bytes));
    }

    private static string Text(string? value, int limit = MaximumProjectText)
    {
        if (value?.Length > limit) throw new PdmRuleException($"节拍方案字段超过 {limit} 个字符，请精简后重试。");
        return value ?? "";
    }

    private static string[] Names(string[]? items, int limit = MaximumSteps, int width = MaximumProjectText)
    {
        if (items is null) return [];
        if (items.Length > limit || items.Any(item => item is null || item.Length > width))
            throw new PdmRuleException("节拍方案的模块或前序工序清单格式无效。");
        return items;
    }

    private static string ReferenceId(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "";
        if (!Guid.TryParse(value, out var id) || id == Guid.Empty)
            throw new PdmRuleException("节拍方案引用的项目或客户标识无效。");
        return id.ToString();
    }

    private static JsonElement Numeric(JsonElement value, bool positive = false)
    {
        if (value.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null) return EmptyValue;
        if (value.ValueKind == JsonValueKind.String && string.IsNullOrWhiteSpace(value.GetString())) return EmptyValue;
        double number = 0;
        var finite = value.ValueKind switch
        {
            JsonValueKind.Number => value.GetRawText().Length <= MaximumNumericText && value.TryGetDouble(out number),
            JsonValueKind.String => value.GetString() is { Length: <= MaximumNumericText } text &&
                double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out number),
            _ => false
        };
        if (!finite || !double.IsFinite(number) || (positive && number <= 0))
            throw new PdmRuleException(positive ? "要求节拍须填写有效的正数。" : "节拍方案里的数量、工位或时间格式无效。");
        return value.ValueKind == JsonValueKind.String ? JsonSerializer.SerializeToElement(value.GetString()) : value;
    }

    private static JsonElement NormalizeFeedQuantity(JsonElement value)
    {
        // Older schemes are already canonical at one piece per feed. Keep their hashes stable.
        if (value.ValueKind == JsonValueKind.Undefined) return default;
        var text = value.ValueKind switch
        {
            JsonValueKind.Number => value.GetRawText(),
            JsonValueKind.String => value.GetString(),
            _ => null
        };
        if (text is not { Length: <= MaximumNumericText } ||
            !decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var pieces) ||
            pieces < 1 || pieces > MaximumSteps || pieces != decimal.Truncate(pieces))
            throw new PdmRuleException($"投料数量须为 1 至 {MaximumSteps} 的整数。");
        return pieces == 1 ? default : JsonSerializer.SerializeToElement((int)pieces);
    }

    private static GanttRowOrder? NormalizeGanttRowOrder(GanttRowOrder? order)
    {
        if (order is null) return null;
        var modules = NormalizeGanttRows(order.Module);
        var steps = NormalizeGanttRows(order.Step);
        return modules.Length == 0 && steps.Length == 0 ? null : new GanttRowOrder(modules, steps);
    }

    private static string[] NormalizeGanttRows(string[]? rows)
    {
        if (rows is null) return [];
        const int maximumRowKeyLength = 512;
        if (rows.Length > MaximumSteps || rows.Any(row => row is null || row.Length > maximumRowKeyLength))
            throw new PdmRuleException("甘特图行顺序格式无效，请重新调整行顺序。");
        return rows.Where(row => !string.IsNullOrWhiteSpace(row)).Distinct(StringComparer.Ordinal).ToArray();
    }

    private sealed record Scheme(int Version, SchemeProject? Project, string[]? Resources, SchemeStep?[]? Steps,
        JsonElement Quantity, JsonElement Feed, JsonElement Stations, string[]? SharedResources, bool Draft,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] JsonElement FeedQuantity = default,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] GanttRowOrder? GanttRowOrder = null);
    private sealed record GanttRowOrder(string[]? Module, string[]? Step);
    private sealed record SchemeProject(string? Number, string? Name, string? Customer, string? Author, string? Notes,
        string? ProductName, JsonElement RequiredCycleTime, string? ProjectId, string? CustomerId);
    private sealed record SchemeStep(string? Id, string? Name, string? Resource, string[]? Resources, JsonElement Duration,
        string[]? Preds, string? Sync, string? Handoff, string? Target, string? Buffer);
}
