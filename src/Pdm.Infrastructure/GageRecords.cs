using Dapper;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Infrastructure;

public sealed partial class MySqlPdmRepository
{
    public async Task<IReadOnlyList<Guid>> GageHistoryProjectIdsAsync(CurrentTenant owner, CancellationToken ct)
    {
        await using var db = await OpenAsync(ct);
        return (await db.QueryAsync<Guid>(new CommandDefinition("SELECT DISTINCT project_id" + GageWhere + " AND project_id IS NOT NULL", owner, cancellationToken: ct))).AsList();
    }

    public async Task<GageHistoryPage> QueryGageHistoryAsync(CurrentTenant owner, Guid[] visibleProjects, string keyword, string customer, int offset, int limit, CancellationToken ct)
    {
        const string fields = """
            SELECT id Id, title Title, author Author, saved Saved,
              COALESCE(JSON_UNQUOTE(JSON_EXTRACT(content,'$.project')),'') Project,
              COALESCE(JSON_UNQUOTE(JSON_EXTRACT(content,'$.projectName')),'') ProjectName,
              COALESCE(JSON_UNQUOTE(JSON_EXTRACT(content,'$.customer')),'') Customer,
              COALESCE(JSON_UNQUOTE(JSON_EXTRACT(content,'$.product')),'') Product
            """;
        var scope = visibleProjects.Length == 0 ? " AND project_id IS NULL" : " AND (project_id IS NULL OR project_id IN @visibleProjects)";
        var source = " FROM (" + fields + GageWhere + scope + ") records WHERE 1=1";
        if (customer.Length > 0) source += " AND LOCATE(@customer, Customer)>0";
        if (keyword.Length > 0) source += " AND LOCATE(@keyword,CONCAT_WS(' ',CONCAT('CG-',BIN_TO_UUID(Id)),Title,Project,ProjectName,Customer,Product,Author))>0";
        var args = new { owner.CompanyId, owner.UserId, visibleProjects, keyword, customer, offset, limit };
        await using var db = await OpenAsync(ct);
        await using var tx = await db.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, ct);
        using var result = await db.QueryMultipleAsync(new CommandDefinition("SELECT COUNT(*)" + source +
            "; SELECT Id,Title,Project,ProjectName,Customer,Product,Author,Saved" + source + " ORDER BY Saved DESC,Id DESC LIMIT @limit OFFSET @offset", args, tx, cancellationToken: ct));
        var total = await result.ReadSingleAsync<long>();
        var rows = (await result.ReadAsync<GageHistoryRow>()).AsList();
        await tx.CommitAsync(ct);
        return new(rows, total);
    }
    public async Task<IReadOnlyList<ProjectGageSummary>> ProjectGagesAsync(Guid companyId, Guid projectId, int offset, int limit, CancellationToken ct)
    {
        await using var db = await OpenAsync(ct);
        return (await db.QueryAsync<ProjectGageSummary>(new CommandDefinition("""
            SELECT owner_id OwnerId, id Id, title Title, saved Saved, author Author FROM gage_study
            WHERE company_id=@companyId AND project_id=@projectId
            ORDER BY saved DESC,id DESC,owner_id DESC LIMIT @limit OFFSET @offset
            """,new { companyId,projectId,limit,offset },cancellationToken:ct))).AsList();
    }
    public async Task<GageRecord?> ProjectGageAsync(Guid companyId, Guid projectId, Guid ownerId, Guid id, CancellationToken ct)
    {
        await using var db = await OpenAsync(ct);
        return (await db.QueryAsync<GageSummary,string,GageRecord>(new CommandDefinition(
            GageSelect + ",content Content FROM gage_study WHERE company_id=@companyId AND project_id=@projectId AND owner_id=@ownerId AND id=@id",
            new { companyId,projectId,ownerId,id },cancellationToken:ct),(summary,content)=>new(summary,content),splitOn:"Content")).SingleOrDefault();
    }
    private const string GageWhere = " FROM gage_study WHERE company_id=@CompanyId AND owner_id=@UserId";
    private const string GageSelect = "SELECT id Id, project_id ProjectId, title Title, saved Saved, author Author";
    public async Task SaveGageAsync(CurrentTenant owner, GageRecord record, CancellationToken ct)
    {
        var s = record.Summary;
        await using var db = await OpenAsync(ct);
        await db.ExecuteAsync(new CommandDefinition("""
            INSERT INTO gage_study(company_id,owner_id,id,project_id,title,saved,author,content)
            VALUES(@CompanyId,@UserId,@Id,@ProjectId,@Title,@Saved,@Author,@Content)
            ON DUPLICATE KEY UPDATE id=id
            """, new { owner.CompanyId, owner.UserId, s.Id, s.ProjectId, s.Title, s.Saved, s.Author, record.Content }, cancellationToken: ct));
    }
    public async Task<GageRecord?> GageAsync(CurrentTenant owner, Guid id, CancellationToken ct)
    {
        await using var db = await OpenAsync(ct);
        return (await db.QueryAsync<GageSummary,string,GageRecord>(new CommandDefinition(
            GageSelect + ", content Content" + GageWhere + " AND id=@id", new {owner.CompanyId,owner.UserId,id}, cancellationToken: ct),
            (summary,content) => new(summary,content), splitOn: "Content")).SingleOrDefault();
    }
    public async Task<IReadOnlyList<GageSummary>> GagesAsync(CurrentTenant owner, int offset, CancellationToken ct)
    {
        await using var db = await OpenAsync(ct);
        return (await db.QueryAsync<GageSummary>(new CommandDefinition(GageSelect + GageWhere +
            " ORDER BY saved DESC,id DESC LIMIT 30 OFFSET @offset", new {owner.CompanyId,owner.UserId,offset}, cancellationToken: ct))).AsList();
    }
}

public sealed partial class InMemoryPdmRepository
{
    public Task<IReadOnlyList<Guid>> GageHistoryProjectIdsAsync(CurrentTenant owner, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<Guid>>(gageRecords.Where(p => p.Key.Company == owner.CompanyId && p.Key.Owner == owner.UserId)
            .Select(p => p.Value.Summary.ProjectId).OfType<Guid>().Distinct().ToArray());

    public Task<GageHistoryPage> QueryGageHistoryAsync(CurrentTenant owner, Guid[] visibleProjects, string keyword, string customer, int offset, int limit, CancellationToken ct)
    {
        var allowed = visibleProjects.ToHashSet();
        var rows = gageRecords.Where(p => p.Key.Company == owner.CompanyId && p.Key.Owner == owner.UserId &&
            (p.Value.Summary.ProjectId is not Guid id || allowed.Contains(id))).Select(p =>
        {
            using var content = System.Text.Json.JsonDocument.Parse(p.Value.Content);
            string Field(string k) => content.RootElement.TryGetProperty(k, out var v) && v.ValueKind == System.Text.Json.JsonValueKind.String ? v.GetString() ?? "" : "";
            var s = p.Value.Summary;
            return new GageHistoryRow(s.Id, s.Title, Field("project"), Field("projectName"), Field("customer"), Field("product"), s.Author, s.Saved);
        }).Where(r => r.Customer.Contains(customer, StringComparison.OrdinalIgnoreCase) &&
            string.Join(" ", "CG-" + r.Id, r.Title, r.Project, r.ProjectName, r.Customer, r.Product, r.Author).Contains(keyword, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(r => r.Saved).ThenByDescending(r => r.Id).ToArray();
        return Task.FromResult(new GageHistoryPage(rows.Skip(offset).Take(limit).ToArray(), rows.Length));
    }
    public Task<IReadOnlyList<ProjectGageSummary>> ProjectGagesAsync(Guid companyId, Guid projectId, int offset, int limit, CancellationToken ct)
    {
        var rows=gageRecords.Where(p=>p.Key.Company==companyId && p.Value.Summary.ProjectId==projectId)
            .Select(p=>new ProjectGageSummary(p.Key.Owner,p.Key.Id,p.Value.Summary.Title,p.Value.Summary.Saved,p.Value.Summary.Author))
            .OrderByDescending(r=>r.Saved).ThenByDescending(r=>r.Id).ThenByDescending(r=>r.OwnerId).Skip(offset).Take(limit).ToArray();
        return Task.FromResult<IReadOnlyList<ProjectGageSummary>>(rows);
    }
    public Task<GageRecord?> ProjectGageAsync(Guid companyId, Guid projectId, Guid ownerId, Guid id, CancellationToken ct)
    {
        var record=gageRecords.GetValueOrDefault((companyId,ownerId,id));
        return Task.FromResult(record?.Summary.ProjectId==projectId ? record : null);
    }
    private readonly System.Collections.Concurrent.ConcurrentDictionary<(Guid Company,Guid Owner,Guid Id),GageRecord> gageRecords = new();
    public Task SaveGageAsync(CurrentTenant owner, GageRecord record, CancellationToken ct)
    {
        gageRecords.TryAdd((owner.CompanyId,owner.UserId,record.Summary.Id),record);
        return Task.CompletedTask;
    }
    public Task<GageRecord?> GageAsync(CurrentTenant owner, Guid id, CancellationToken ct) =>
        Task.FromResult(gageRecords.GetValueOrDefault((owner.CompanyId,owner.UserId,id)));
    public Task<IReadOnlyList<GageSummary>> GagesAsync(CurrentTenant owner, int offset, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<GageSummary>>(gageRecords.Where(p => p.Key.Company == owner.CompanyId && p.Key.Owner == owner.UserId)
            .Select(p => p.Value.Summary).OrderByDescending(s => s.Saved).ThenByDescending(s => s.Id).Skip(offset).Take(30).ToArray());
}
