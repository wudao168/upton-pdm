namespace Upton.Pdm.Application;

public enum GageReportKind { Capability = 0, Grr = 1, Machine = 2, PressFit = 3, Helium = 4, Motion = 5 }

public static class GageReportKindExtensions
{
    public static string RecordPrefix(this GageReportKind kind) => kind switch
    {
        GageReportKind.Grr => "GRR-",
        GageReportKind.Machine => "CM-",
        GageReportKind.PressFit => "PF-",
        GageReportKind.Helium => "HE-",
        GageReportKind.Motion => "MS-",
        _ => "CG-"
    };
}

public record GageSummary(Guid Id, Guid? ProjectId, string Title, DateTime Saved, string Author);
public record GageRecord(GageSummary Summary, string Content);
public record GageHistoryRow(Guid Id, string Title, string Project, string ProjectName, string Customer, string Product, string Author, DateTime Saved);
public record GageHistoryPage(IReadOnlyList<GageHistoryRow> Items, long Total);
public record ProjectGageSummary(Guid OwnerId, Guid Id, string Title, DateTime Saved, string Author);
public interface IGageRecords
{
    Task<IReadOnlyList<Guid>> GageHistoryProjectIdsAsync(CurrentTenant owner, CancellationToken ct, GageReportKind kind = GageReportKind.Capability);
    Task<GageHistoryPage> QueryGageHistoryAsync(CurrentTenant owner, Guid[] visibleProjects, string keyword, string customer, int offset, int limit, CancellationToken ct, GageReportKind kind = GageReportKind.Capability);
    Task<IReadOnlyList<ProjectGageSummary>> ProjectGagesAsync(Guid companyId, Guid projectId, int offset, int limit, CancellationToken ct, GageReportKind kind = GageReportKind.Capability);
    Task<GageRecord?> ProjectGageAsync(Guid companyId, Guid projectId, Guid ownerId, Guid id, CancellationToken ct, GageReportKind kind = GageReportKind.Capability);
    Task SaveGageAsync(CurrentTenant owner, GageRecord record, CancellationToken ct, GageReportKind kind = GageReportKind.Capability);
    Task<GageRecord?> GageAsync(CurrentTenant owner, Guid id, CancellationToken ct, GageReportKind kind = GageReportKind.Capability);
    Task<IReadOnlyList<GageSummary>> GagesAsync(CurrentTenant owner, int offset, CancellationToken ct, GageReportKind kind = GageReportKind.Capability);
}
