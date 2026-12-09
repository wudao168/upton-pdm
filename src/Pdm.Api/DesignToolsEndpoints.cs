using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.Http.Features;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Api;

internal static class DesignToolsEndpoints
{
    internal const string PrintSuffix = "/print";
    private const int MaximumBatchRequestBytes = 128 * 1024;
    private const int MaximumPdfRequestBytes = 16 * 1024 * 1024;

    public static void MapDesignToolsEndpoints(this WebApplication app)
    {
        app.MapGet(DesignToolsPermissions.CycleTimeRoute, (HttpContext context) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            return Results.NoContent();
        }).RequireAuthorization();

        app.MapPost(DesignToolsPermissions.CycleTimeRoute + PrintSuffix, ExportReportAsync)
            .RequireAuthorization()
            .WithMetadata(DesignToolsPermissions.Definition);

        app.MapGet(CycleTimeSchemeRoutes.Collection, async (string? q, string? customer, string? page, string? pageSize, HttpContext context,
            IPdmRepository repository, CancellationToken ct) =>
        {
            var query = CycleTimeSchemeQuery.Create(q, PageNumber(page), PageNumber(pageSize), customer);
            var tenant = Tenant();
            var result = await repository.ListCycleTimeSchemesAsync(tenant.CompanyId, tenant.UserId, query, ct);
            context.Response.Headers.CacheControl = "no-store";
            return Results.Ok(result);
        }).RequireAuthorization();

        app.MapGet(CycleTimeSchemeRoutes.Detail, async (Guid id, HttpContext context, IPdmRepository repository, CancellationToken ct) =>
        {
            var tenant = Tenant();
            var result = await repository.FindCycleTimeSchemeAsync(tenant.CompanyId, tenant.UserId, id, ct)
                ?? throw new PdmNotFoundException("没有找到本人提交的节拍方案，请刷新记录。");
            var summary = result.Summary;
            context.Response.Headers.CacheControl = "no-store";
            return Results.Ok(new
            {
                summary.Id, summary.ProjectNumber, summary.ProjectName, summary.Customer,
                summary.ProductName, summary.RequiredCycleTime, summary.Author, summary.SavedAt,
                Scheme = JsonSerializer.Deserialize<JsonElement>(result.SchemeJson), summary.CanUpdate
            });
        }).RequireAuthorization();

        app.MapPost(CycleTimeSchemeRoutes.Collection, async (HttpContext context, IPdmRepository repository, TimeProvider clock, CancellationToken ct) =>
        {
            var tenant = Tenant();
            var request = await ReadRequestAsync<SaveCycleTimeSchemeRequest>(context, CycleTimeSchemes.MaximumRequestBytes,
                "节拍方案超过 16 MB，请减少工序或说明内容后重试。", "节拍方案格式无效，请核对后重试。", ct);
            var prepared = CycleTimeSchemes.Prepare(request, tenant, clock.GetUtcNow());
            var result = await repository.SaveCycleTimeSchemeAsync(tenant.CompanyId, prepared, request.ExpectedSavedAt, ct);
            context.Response.Headers.CacheControl = "no-store";
            return Results.Ok(result);
        }).RequireAuthorization();

        app.MapPatch(CycleTimeSchemeRoutes.Batch, async (HttpContext context, IPdmRepository repository, TimeProvider clock, CancellationToken ct) =>
        {
            var tenant = Tenant();
            var request = await ReadRequestAsync<EditCycleTimeSchemesRequest>(context, MaximumBatchRequestBytes,
                "批量编辑请求过大，请减少选中的方案或缩短节拍说明。", "批量编辑格式无效，请核对后重试。", ct);
            var batch = CycleTimeSchemes.PrepareBatch(request);
            var count = await repository.EditCycleTimeSchemesAsync(tenant.CompanyId, tenant.UserId, batch, clock.GetUtcNow(), ct);
            context.Response.Headers.CacheControl = "no-store";
            return Results.Ok(new { Updated = count });
        }).RequireAuthorization();

        app.MapDelete(CycleTimeSchemeRoutes.Detail, async (Guid id, string? expectedSavedAt, HttpContext context,
            IPdmRepository repository, CancellationToken ct) =>
        {
            if (id == Guid.Empty) throw new PdmRuleException("请提供有效的节拍方案编号。");
            if (!DateTimeOffset.TryParse(expectedSavedAt, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var expected))
                throw new PdmRuleException("节拍方案的保存版本无效，请刷新记录后重试。");
            CycleTimeSchemes.RequireRevision(expected);
            var tenant = Tenant();
            await repository.DeleteCycleTimeSchemeAsync(tenant.CompanyId, tenant.UserId, id, expected, ct);
            context.Response.Headers.CacheControl = "no-store";
            return Results.NoContent();
        }).RequireAuthorization();
    }

    private static CurrentTenant Tenant() => TenantContext.Current ?? throw new UnauthorizedAccessException("请先登录并选择公司。");

    internal static async Task<IResult> ExportReportAsync(HttpContext context, CalculatorPdfRenderer renderer, CancellationToken ct)
    {
        _ = Tenant();
        context.Response.Headers.CacheControl = "no-store";
        const string invalid = "报告内容格式无效，请刷新页面后重新导出。";
        var request = await ReadRequestAsync<CalculatorPdfExportRequest>(context, MaximumPdfRequestBytes,
            "报告内容超过 16 MB，请减少报告数据后重试。", invalid, ct);
        if (string.IsNullOrWhiteSpace(request.Markup)) throw new PdmRuleException(invalid);
        var bytes = await renderer.RenderAsync(request.Markup, ct);
        return Results.File(bytes, "application/pdf");
    }

    private sealed record CalculatorPdfExportRequest(string? Markup);

    private static int? PageNumber(string? value) => value is null ? null :
        int.TryParse(value, out var page) ? page : throw new PdmRuleException("分页参数须为整数。");

    private static async Task<T> ReadRequestAsync<T>(HttpContext context, int limit,
        string tooLarge, string invalid, CancellationToken ct) where T : class
    {
        var request = context.Request;
        if (request.ContentLength > limit) throw new PdmRuleException(tooLarge);
        if (!request.HasJsonContentType()) throw new PdmRuleException(invalid);
        if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } size)
            size.MaxRequestBodySize = limit;
        try { return await request.ReadFromJsonAsync<T>(ct) ?? throw new PdmRuleException(invalid); }
        catch (JsonException) { throw new PdmRuleException(invalid); }
        catch (BadHttpRequestException error) when (error.StatusCode == StatusCodes.Status413PayloadTooLarge)
        {
            throw new PdmRuleException(tooLarge);
        }
    }
}
