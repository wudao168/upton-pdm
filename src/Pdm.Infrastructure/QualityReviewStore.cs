using System.Text.Json;
using Dapper;
using Microsoft.Extensions.Options;
using MySqlConnector;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Infrastructure;

public sealed class InMemoryQualityReviewStore(IValidationPlanRepository? plans = null) : IQualityReviewStore
{
    private readonly object gate = new();
    private readonly Dictionary<Guid, QualityReviewCatalog> data = [];
    internal static QualityReviewCatalog Empty(Guid company) => new(company, 0, [], [], [], [], [], []);
    private static QualityReviewCatalog Copy(QualityReviewCatalog value) => JsonSerializer.Deserialize<QualityReviewCatalog>(JsonSerializer.Serialize(value))!;
    public Task<QualityReviewCatalog> ReadAsync(Guid companyId, CancellationToken ct)
    {
        lock (gate) return Task.FromResult(Copy(data.GetValueOrDefault(companyId) ?? Empty(companyId)));
    }
    public Task<bool> SaveAsync(QualityReviewCatalog catalog, long expectedVersion, CancellationToken ct)
    {
        lock (gate)
        {
            if ((data.GetValueOrDefault(catalog.CompanyId)?.RowVersion ?? 0) != expectedVersion) return Task.FromResult(false);
            data[catalog.CompanyId] = Copy(catalog with { RowVersion = expectedVersion + 1 });
            return Task.FromResult(true);
        }
    }
    public Task<bool> SaveWithPlanAsync(QualityReviewCatalog catalog, ProjectValidationPlan? previous,
        ProjectValidationPlan plan, CancellationToken ct)
    {
        var validationPlans = plans as InMemoryValidationPlanRepository
            ?? throw new PdmRuleException("验证计划存储暂不可用。");
        lock (gate)
        {
            ct.ThrowIfCancellationRequested();
            if ((data.GetValueOrDefault(catalog.CompanyId)?.RowVersion ?? 0) != catalog.RowVersion)
                return Task.FromResult(false);
            var saved = Copy(catalog with { RowVersion = catalog.RowVersion + 1 });
            validationPlans.WriteExperienceDraft(previous, plan, () => data[catalog.CompanyId] = saved);
            return Task.FromResult(true);
        }
    }

    public Task<bool> SaveWithInspectionIssueAsync(QualityReviewCatalog catalog, IProjectOplRepository issues,
        OplIssue issue, CancellationToken ct)
    {
        var memory = issues as InMemoryProjectOplRepository ?? throw new PdmRuleException("检验问题存储暂不可用。");
        lock (gate)
        {
            ct.ThrowIfCancellationRequested();
            if ((data.GetValueOrDefault(catalog.CompanyId)?.RowVersion ?? 0) != catalog.RowVersion)
                return Task.FromResult(false);
            var saved = Copy(catalog with { RowVersion = catalog.RowVersion + 1 });
            memory.AddInspectionIssue(issue, () => data[catalog.CompanyId] = saved);
            return Task.FromResult(true);
        }
    }
}

public sealed class MySqlQualityReviewStore(IOptions<PdmDatabaseOptions> options, IValidationPlanRepository plans) : IQualityReviewStore
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    public async Task<QualityReviewCatalog> ReadAsync(Guid companyId, CancellationToken ct)
    {
        await using var db = new MySqlConnection(options.Value.ConnectionString);
        var row = await db.QuerySingleOrDefaultAsync<Row>(new CommandDefinition(
            "SELECT payload_json PayloadJson,row_version RowVersion FROM quality_review_catalog WHERE company_id=@companyId",
            new { companyId }, cancellationToken: ct));
        return row is null ? InMemoryQualityReviewStore.Empty(companyId)
            : JsonSerializer.Deserialize<QualityReviewCatalog>(row.PayloadJson, Json)! with { CompanyId = companyId, RowVersion = row.RowVersion };
    }
    public async Task<bool> SaveAsync(QualityReviewCatalog catalog, long expectedVersion, CancellationToken ct)
    {
        await using var db = new MySqlConnection(options.Value.ConnectionString);
        return await WriteCatalogAsync(db, null, catalog, expectedVersion, ct);
    }

    public async Task<bool> SaveWithInspectionIssueAsync(QualityReviewCatalog catalog, IProjectOplRepository issues,
        OplIssue issue, CancellationToken ct)
    {
        if (issues is not MySqlProjectOplRepository) throw new PdmRuleException("检验问题存储暂不可用。");
        await using var db = new MySqlConnection(options.Value.ConnectionString);
        await db.OpenAsync(ct);
        await using var transaction = await db.BeginTransactionAsync(ct);
        try
        {
            if (!await WriteCatalogAsync(db, transaction, catalog, catalog.RowVersion, ct)) return false;
            await MySqlProjectOplRepository.WriteIssueAsync(db, transaction, issue, 0, ct);
            await transaction.CommitAsync(ct);
            return true;
        }
        catch (MySqlException error) when (error.Number is 1062 or 1213)
        {
            throw new PdmConflictException("质检问题已被其他人更新，请刷新后重试。");
        }
    }

    public async Task<bool> SaveWithPlanAsync(QualityReviewCatalog catalog, ProjectValidationPlan? previous,
        ProjectValidationPlan plan, CancellationToken ct)
    {
        var validationPlans = plans as MySqlValidationPlanRepository
            ?? throw new PdmRuleException("验证计划存储暂不可用。");
        await using var db = new MySqlConnection(options.Value.ConnectionString);
        await db.OpenAsync(ct);
        await using var transaction = await db.BeginTransactionAsync(ct);
        try
        {
            if (!await WriteCatalogAsync(db, transaction, catalog, catalog.RowVersion, ct)) return false;
            await validationPlans.WriteExperienceDraftAsync(db, transaction, previous, plan, ct);
            await transaction.CommitAsync(ct);
            return true;
        }
        catch (MySqlException error) when (error.Number is 1062 or 1213)
        {
            throw new PdmConflictException("经验采用或验证计划已被其他人更新，请刷新后重试。");
        }
    }

    private static async Task<bool> WriteCatalogAsync(MySqlConnection db, MySqlTransaction? transaction,
        QualityReviewCatalog catalog, long expectedVersion, CancellationToken ct) =>
        await db.ExecuteAsync(new CommandDefinition(expectedVersion == 0
            ? "INSERT IGNORE INTO quality_review_catalog(company_id,payload_json,row_version) VALUES(@CompanyId,@Payload,1)"
            : "UPDATE quality_review_catalog SET payload_json=@Payload,row_version=row_version+1 WHERE company_id=@CompanyId AND row_version=@expectedVersion",
            new { catalog.CompanyId, Payload = JsonSerializer.Serialize(catalog, Json), expectedVersion }, transaction, cancellationToken: ct)) == 1;
    private sealed class Row { public string PayloadJson { get; set; } = ""; public long RowVersion { get; set; } }
}
