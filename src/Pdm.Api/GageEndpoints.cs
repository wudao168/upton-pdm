using System.Text.Json;
using System.Text.Json.Nodes;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Api;

internal static class GageEndpoints
{
    private static CurrentTenant Tenant() => TenantContext.Current
        ?? throw new UnauthorizedAccessException("请先登录并选择公司。");
    private static async Task<bool> Visible(IPdmRepository db, CurrentTenant owner, Guid? id, CancellationToken ct) =>
        id is null || await AuthorizationPolicy.CanAsync(db,id.Value,owner.Username,"project.view",ct)
            && (await db.FindProjectAsync(id.Value,ct))?.OrganizationId == owner.CompanyId;

    private static async Task<Guid> RequireAcceptanceRead(Guid projectId,HttpContext context,IPdmRepository db,CancellationToken ct)
    {
        var user=Tenant();
        if (!Enum.TryParse<UserRole>(context.User.FindFirst(System.Security.Claims.ClaimTypes.Role)?.Value,out var role)
            || !await db.HasProjectContentReadAccessAsync(projectId,user.Username,role,ct)
            || (await db.FindProjectAsync(projectId,ct))?.OrganizationId != user.CompanyId)
            throw new UnauthorizedAccessException("无权查看当前公司的项目验收报告。");
        return user.CompanyId;
    }
    public static void MapGage(this WebApplication app)
    {
        // The project center middleware enforces the quality tab grant for this route.
        var projectReports=app.MapGroup("/api/projects/{projectId:guid}/quality-acceptance/gage-records").RequireAuthorization();
        projectReports.MapGet("", async (Guid projectId, int? offset, HttpContext context, IPdmRepository db, CancellationToken ct) =>
        {
            var companyId=await RequireAcceptanceRead(projectId,context,db,ct);
            const int pageSize=15;
            var rows=await db.ProjectGagesAsync(companyId,projectId,Math.Max(0,offset??0),pageSize+1,ct);
            return Results.Ok(new {items=rows.Take(pageSize),more=rows.Count>pageSize});
        });
        projectReports.MapGet("/{ownerId:guid}/{id:guid}", async (Guid projectId, Guid ownerId, Guid id, HttpContext context, IPdmRepository db, CancellationToken ct) =>
        {
            var companyId=await RequireAcceptanceRead(projectId,context,db,ct);
            var record=await db.ProjectGageAsync(companyId,projectId,ownerId,id,ct);
            return record is null ? Results.NotFound() : Results.Ok(record);
        });
        var api = app.MapGroup(DesignToolsPermissions.GageRoute).RequireAuthorization();
        api.MapGet("", () => Results.NoContent());
        api.MapGet(DesignToolsEndpoints.PrintSuffix, () => Results.NoContent());
        api.MapPost(DesignToolsEndpoints.PrintSuffix, DesignToolsEndpoints.ExportReportAsync)
            .WithMetadata(DesignToolsPermissions.Definition);
        api.MapGet("/records", async (int? offset, int? page, int? pageSize, string? q, string? customer, IPdmRepository db, CancellationToken ct) =>
        {
            var user = Tenant();
            if (page is int current && pageSize is int size)
            {
                if (size is not (20 or 50 or 100) || current < 1 || current > int.MaxValue / size ||
                    q?.Length > 160 || customer?.Length > 160)
                    throw new PdmRuleException("请检查查询条件和分页范围。");
                var allowed = new List<Guid>();
                foreach (var projectId in await db.GageHistoryProjectIdsAsync(user, ct))
                    if (await Visible(db, user, projectId, ct)) allowed.Add(projectId);
                return Results.Ok((object)await db.QueryGageHistoryAsync(user, allowed.ToArray(), q?.Trim() ?? "", customer?.Trim() ?? "",
                    (current - 1) * size, size, ct));
            }
            var rows = await db.GagesAsync(user,Math.Max(0,offset??0),ct);
            var visible = new HashSet<Guid?> { null };
            foreach (var id in rows.Select(s => s.ProjectId).OfType<Guid>().Distinct())
                if (await Visible(db,user,id,ct)) visible.Add(id);
            return Results.Ok((object)new { items = rows.Where(s => visible.Contains(s.ProjectId)), more = rows.Count == 30 });
        });
        api.MapGet("/records/{id:guid}", async (Guid id, IPdmRepository db, CancellationToken ct) =>
        {
            var user = Tenant();
            var record = await db.GageAsync(user,id,ct);
            if (record == null || !await Visible(db,user,record.Summary.ProjectId,ct))
                throw new PdmNotFoundException("记录不存在或关联项目不可访问。");
            return Results.Ok(record);
        });
        api.MapPost("/records", async (Guid id, JsonElement data, HttpContext context, IPdmRepository db, CancellationToken ct) =>
        {
            var user = Tenant();
            string Field(string key) => data.TryGetProperty(key,out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()!.Trim() : "";
            var content = data.GetRawText();
            if (id == Guid.Empty || data.ValueKind != JsonValueKind.Object || content.Length > 128000 ||
                !data.TryGetProperty("values",out var values) || values.ValueKind != JsonValueKind.Array || values.GetArrayLength() is < 10 or > 1000 ||
                values.EnumerateArray().Any(x => x.ValueKind != JsonValueKind.String || !double.TryParse(x.GetString(),System.Globalization.NumberStyles.Float,System.Globalization.CultureInfo.InvariantCulture,out var number) || !double.IsFinite(number)) ||
                Field("decision") is not ("" or "同意" or "不同意"))
                throw new PdmRuleException("请检查样本数据和确认意见。");
            GageInput.Validate(data,id);
            Guid? project = Field("projectId") == "" ? null : Guid.TryParse(Field("projectId"),out var pid) ? pid : throw new PdmRuleException("项目编号无效。");
            if (!await Visible(db,user,project,ct)) throw new UnauthorizedAccessException("关联项目不可访问。");
            var title = string.Join(" · ",new[]{Field("code"),Field("product"),Field("item")}.Where(v => v != ""));
            if (title.Length == 0) title = "量具能力分析";
            if (title.Length > 255) throw new PdmRuleException("报告名称过长，请精简产品信息。");
            var company = context.Features.Get<ResolvedCompanySession>();
            if (company?.ActiveCompanyId != user.CompanyId) throw new UnauthorizedAccessException("请重新选择当前公司。");
            var author = user.UserDisplayName?.Trim();
            if (string.IsNullOrEmpty(author) || string.Equals(author,user.Username,StringComparison.OrdinalIgnoreCase))
                author = "姓名待补充";
            var snapshot = JsonNode.Parse(content)!.AsObject();
            snapshot["company"] = company.ActiveCompanyName;
            snapshot["tester"] = author;
            content = snapshot.ToJsonString();
            var summary = new GageSummary(id,project,title,DateTime.UtcNow,author);
            await db.SaveGageAsync(user,new(summary,content),ct);
            var stored = await db.GageAsync(user,id,ct);
            if (stored == null) throw new PdmRuleException("保存结果未确认，请重试。");
            if (stored.Content != content)
            {
                // A retried save retains the original company and tester names even after a rename.
                var original = JsonNode.Parse(stored.Content)!.AsObject();
                foreach (var field in new[]{"company","tester"}) { original.Remove(field); snapshot.Remove(field); }
                if (!JsonNode.DeepEquals(original,snapshot)) throw new PdmRuleException("记录已存在，请重新打开记录后另存。");
            }
            return Results.Ok(stored.Summary);
        }).WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(512000));
    }
}
