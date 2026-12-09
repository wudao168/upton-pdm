namespace Upton.Pdm.Application;

public record GageSummary(Guid Id, Guid? ProjectId, string Title, DateTime Saved, string Author);
public record GageRecord(GageSummary Summary, string Content);
public record GageHistoryRow(Guid Id, string Title, string Project, string ProjectName, string Customer, string Product, string Author, DateTime Saved);
public record GageHistoryPage(IReadOnlyList<GageHistoryRow> Items, long Total);
public record ProjectGageSummary(Guid OwnerId, Guid Id, string Title, DateTime Saved, string Author);
public interface IGageRecords
{
    Task<IReadOnlyList<Guid>> GageHistoryProjectIdsAsync(CurrentTenant owner, CancellationToken ct);
    Task<GageHistoryPage> QueryGageHistoryAsync(CurrentTenant owner, Guid[] visibleProjects, string keyword, string customer, int offset, int limit, CancellationToken ct);
    Task<IReadOnlyList<ProjectGageSummary>> ProjectGagesAsync(Guid companyId, Guid projectId, int offset, int limit, CancellationToken ct);
    Task<GageRecord?> ProjectGageAsync(Guid companyId, Guid projectId, Guid ownerId, Guid id, CancellationToken ct);
    Task SaveGageAsync(CurrentTenant owner, GageRecord record, CancellationToken ct);
    Task<GageRecord?> GageAsync(CurrentTenant owner, Guid id, CancellationToken ct);
    Task<IReadOnlyList<GageSummary>> GagesAsync(CurrentTenant owner, int offset, CancellationToken ct);
}
