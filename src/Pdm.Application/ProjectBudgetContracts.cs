using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

using System.Text.Json;
using System.Text.Json.Serialization;

public sealed record ProjectBudgetLine(string Category, decimal? BudgetAmount = null,
    decimal? ActualAmount = null, decimal? RemainingAmount = null,
    decimal? PlannedHours = null, decimal? HourlyRate = null,
    decimal? ActualHours = null, decimal? ActualHourlyRate = null, decimal? RemainingHours = null,
    string? Note = null, Guid? DepartmentId = null)
{
    [JsonIgnore] internal bool BudgetAmountOmitted { get; init; }
    [JsonIgnore] internal bool ActualAmountOmitted { get; init; }
    [JsonIgnore] internal bool PlannedHoursOmitted { get; init; }
    [JsonIgnore] internal bool HourlyRateOmitted { get; init; }
}

public sealed record ProjectBudget(Guid ProjectId, IReadOnlyList<ProjectBudgetLine> Lines,
    long RowVersion = 0, string? UpdatedBy = null, DateTimeOffset? UpdatedAt = null,
    IReadOnlyDictionary<string, string>? OrderCategories = null, bool ManualActualAmounts = false, IReadOnlyList<BudgetAssessmentGroup>? AssessmentGroups = null, string? AssessmentUpdatedBy = null, DateTimeOffset? AssessmentUpdatedAt = null, IReadOnlyDictionary<string, decimal?>? AssessmentLaborRates = null, IReadOnlyList<ProjectBudgetNote>? Notes = null, IReadOnlyList<ProjectSettlementLine>? SettlementLines = null, decimal BonusRate = .005m)
{
    public IReadOnlyList<BudgetAddition> Additions { get; init; } = [];
}
public sealed record ProjectSettlementLine(string Content, string? Unit = null, decimal? Quantity = null, decimal? UnitPrice = null, string? Note = null);
public sealed record SaveProjectSettlementCommand(IReadOnlyList<ProjectSettlementLine> Lines, long ExpectedRowVersion);
public sealed record SaveProjectBonusRateCommand(decimal Rate, long ExpectedRowVersion);
public sealed record ProjectBudgetNote(Guid Id, string Category, string Content, string? CreatedBy, DateTimeOffset? CreatedAt);
public sealed record AddProjectBudgetNoteCommand(string Category, string Content, long ExpectedRowVersion);
public sealed record SaveProjectBudgetCommand(
    [property: JsonConverter(typeof(ProjectBudgetSaveLinesConverter))] IReadOnlyList<ProjectBudgetLine> Lines, long ExpectedRowVersion,
    IReadOnlyDictionary<string, string>? OrderCategories = null, Guid? AdjustThroughId = null);

internal sealed class ProjectBudgetSaveLinesConverter : JsonConverter<IReadOnlyList<ProjectBudgetLine>>
{
    public override IReadOnlyList<ProjectBudgetLine> Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        using var document = JsonDocument.ParseValue(ref reader);
        string FieldName(string name) => options.PropertyNamingPolicy?.ConvertName(name) ?? name;
        var budget = FieldName(nameof(ProjectBudgetLine.BudgetAmount));
        var actual = FieldName(nameof(ProjectBudgetLine.ActualAmount));
        var plannedHours = FieldName(nameof(ProjectBudgetLine.PlannedHours));
        var hourlyRate = FieldName(nameof(ProjectBudgetLine.HourlyRate));
        var comparer = options.PropertyNameCaseInsensitive ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        if (document.RootElement.ValueKind != JsonValueKind.Array) throw new JsonException("预算分类必须为列表。");
        return document.RootElement.EnumerateArray().Select(item =>
        {
            var row = item.Deserialize<ProjectBudgetLine>(options) ?? throw new JsonException("预算分类数据无效。");
            var fields = item.EnumerateObject().Select(property => property.Name).ToHashSet(comparer);
            return row with
            {
                BudgetAmountOmitted = !fields.Contains(budget),
                ActualAmountOmitted = !fields.Contains(actual),
                PlannedHoursOmitted = !fields.Contains(plannedHours),
                HourlyRateOmitted = !fields.Contains(hourlyRate)
            };
        }).ToArray();
    }

    public override void Write(Utf8JsonWriter writer, IReadOnlyList<ProjectBudgetLine> value, JsonSerializerOptions options) =>
        JsonSerializer.Serialize(writer, value, options);
}
public sealed record ProjectBudgetOrder(string Key, string DocumentNumber, int LineNumber, string MaterialCode,
    string ItemName, decimal? Amount, string Category);
public sealed record ProjectBudgetDepartment(Guid Id, string Name);
public sealed record ProjectBudgetRow(ProjectBudgetLine Input, decimal? BudgetAmount, decimal? ActualAmount,
    decimal? OrderAmount, decimal? EstimatedAmount, decimal? Variance, string Alert)
{
    public decimal? OriginalBudgetAmount { get; init; }
}
public sealed record ProjectBudgetView(Guid ProjectId, IReadOnlyList<ProjectBudgetRow> Rows,
    decimal? BudgetAmount, decimal? ActualAmount, decimal? EstimatedAmount, decimal? OverrunAmount,
    bool CanEdit, bool CanViewReserve, long RowVersion, string? UpdatedBy, DateTimeOffset? UpdatedAt,
    IReadOnlyList<ProjectBudgetOrder> Orders, bool CanEditBudget = false, bool CanEditActual = false, IReadOnlyList<ProjectBudgetNote>? Notes = null, IReadOnlyList<ProjectSettlementLine>? SettlementLines = null, decimal? SettlementAmount = null, decimal? BonusRate = null, decimal? BonusAmount = null, bool CanEditSettlement = false, bool CanEditBonus = false, bool CanViewSettlement = false,
    bool CanViewBudget = false, bool CanViewActual = false, bool IsDepartmentScoped = false, IReadOnlyList<ProjectBudgetDepartment>? Departments = null)
{
    public IReadOnlyList<BudgetAddition> Additions { get; init; } = [];
    public bool CanCompleteAdjustment { get; init; }
    public bool BalanceReserve { get; init; }
    public bool CanAddNote { get; init; }
    public bool CanEditMaterialBudgetAmount { get; init; }
    public bool CanEditMaterialActualAmount { get; init; }
    public bool CanEditLaborBudgetAmount { get; init; }
    public bool CanEditLaborActualAmount { get; init; }
    public bool SettlementFromApplication { get; init; }
    public bool CanViewOriginalBudget { get; init; }
    public decimal? OriginalBudgetAmount { get; init; }
    public string? OriginalBudgetSourceProjectCode { get; init; }
}

public sealed record AssessmentLaborRateSettings(IReadOnlyDictionary<string, decimal?> Rates, long RowVersion = 0, string? UpdatedBy = null, DateTimeOffset? UpdatedAt = null);

public interface IProjectBudgetRepository
{
    Task<AssessmentLaborRateSettings?> FindLaborRatesAsync(CancellationToken cancellationToken);
    Task<AssessmentLaborRateSettings> SaveLaborRatesAsync(AssessmentLaborRateSettings settings, long expectedRowVersion, CancellationToken cancellationToken);
    Task<ProjectBudget?> FindAsync(Guid projectId, CancellationToken cancellationToken);
    Task<ProjectBudget> SaveAsync(ProjectBudget budget, long expectedRowVersion, CancellationToken cancellationToken,
        BudgetWorkChange? work = null);
    Task<IReadOnlyList<BudgetAdjustmentWork>> PendingAdjustmentsAsync(Guid companyId, CancellationToken ct);
    Task<byte[]?> AdditionAttachmentAsync(Guid projectId, Guid entryId, CancellationToken ct);
}

public static class ProjectBudgetCategories
{
    public const string Reserve = "RiskReserve";
    public static readonly string[] Material = ["Standard", "Nonstandard", "Equipment", Reserve, "Logistics", "Other"];
    public static readonly string[] Labor = ["MechanicalDesign", "ElectricalDesign", "InternalCommissioning", "SiteElectrical", "SiteCommissioning"];
    public static readonly string[] All = [.. Material, .. Labor];
}
