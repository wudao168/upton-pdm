using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;
using Upton.Pdm.Infrastructure;

namespace Upton.Pdm.Api;

internal static class StandardLibrarySpreadsheetEndpoints
{
    private const int MaxWorkbookBytes = 2 * 1024 * 1024;

    public static void Map(RouteGroupBuilder api, Func<System.Security.Claims.ClaimsPrincipal, (string Actor, UserRole Role)> currentUser)
    {
        const string route = "/imports/excel";
        api.MapGet(route + "/template", async (HttpContext context, StandardLibrarySpreadsheetService service, TimeProvider clock, CancellationToken ct) =>
        {
            var (actor, role) = currentUser(context.User);
            await service.RequireManageAsync(actor, role, ct);
            return Results.File(StandardLibrarySpreadsheet.Template(), "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
                $"标准物料导入模板_{clock.GetLocalNow():yyyy-MM-dd}.xlsx");
        });
        api.MapPost(route + "/preview", async (HttpContext context, StandardLibrarySpreadsheetService service, IMemoryCache cache, CancellationToken ct) =>
        {
            var (actor, role) = currentUser(context.User);
            await service.RequireManageAsync(actor, role, ct);
            if (!context.Request.HasFormContentType) throw new PdmRuleException("请选择Excel文件后上传。");
            var form = await context.Request.ReadFormAsync(ct);
            var file = form.Files.GetFile("file");
            if (file is null || file.Length is <= 0 or > MaxWorkbookBytes || !file.FileName.EndsWith(".xlsx", StringComparison.OrdinalIgnoreCase))
                throw new PdmRuleException("请选择不超过2MB的.xlsx文件。");
            IReadOnlyList<StandardLibrarySpreadsheetRow> rows;
            try
            {
                await using var stream = file.OpenReadStream();
                rows = StandardLibrarySpreadsheet.Read(stream);
            }
            catch (Exception error) when (error is InvalidDataException or System.Xml.XmlException or FormatException or OverflowException)
            {
                throw new PdmRuleException("Excel文件无法读取，请使用标准物料导入模板重新保存。");
            }
            var batch = await service.PreviewAsync(rows, actor, role, ct);
            lock (cache) cache.Set(CacheKey(actor), batch, TimeSpan.FromMinutes(10));
            return Results.Ok(new StandardLibrarySpreadsheetPreview(batch.Id, batch.Rows.Select(row => row.Preview).ToArray()));
        }).WithMetadata(new RequestSizeLimitAttribute(MaxWorkbookBytes + 65536));
        api.MapPost(route + "/{previewId:guid}/commit", async (Guid previewId, HttpContext context, StandardLibrarySpreadsheetService service,
            IMemoryCache cache, CancellationToken ct) =>
        {
            var (actor, role) = currentUser(context.User);
            await service.RequireManageAsync(actor, role, ct);
            StandardLibrarySpreadsheetService.Batch batch;
            lock (cache)
            {
                if (!cache.TryGetValue<StandardLibrarySpreadsheetService.Batch>(CacheKey(actor), out var pending) || pending?.Id != previewId)
                    throw new PdmConflictException("导入预览已失效，请重新上传文件并预览。");
                batch = pending;
                cache.Remove(CacheKey(actor));
            }
            return Results.Ok(await service.CommitAsync(batch, actor, role, ct));
        });
    }

    private static string CacheKey(string actor) => $"standard-library.excel-preview:{actor}";
}
