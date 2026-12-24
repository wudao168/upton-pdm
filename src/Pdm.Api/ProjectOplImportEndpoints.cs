using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;
using Upton.Pdm.Infrastructure;

namespace Upton.Pdm.Api;

public static partial class ProjectOplEndpointExtensions
{
    private const int MaxImportFileBytes = 5 * 1024 * 1024;
    private sealed class PendingImport(Guid id, OplImportWorkbook workbook, ProjectOplService.OplImportBatch batch)
    {
        public Guid Id { get; } = id;
        public OplImportWorkbook Workbook { get; } = workbook;
        public ProjectOplService.OplImportBatch Batch { get; } = batch;
        public SemaphoreSlim CommitGate { get; } = new(1, 1);
    }

    private static void MapImports(RouteGroupBuilder api)
    {
        api.MapPost("/import/preview", async (Guid projectId, HttpContext context, ProjectOplService service, IMemoryCache cache, CancellationToken ct) =>
        {
            if (!context.Request.HasFormContentType) throw new PdmRuleException("请选择 Excel 文件后上传。");
            var form = await context.Request.ReadFormAsync(ct);
            var file = form.Files.GetFile("file");
            if (file is null || file.Length is <= 0 or > MaxImportFileBytes || !file.FileName.EndsWith(".xlsx", StringComparison.OrdinalIgnoreCase))
                throw new PdmRuleException("请选择不超过 5 MB 的 .xlsx 文件。");
            OplImportWorkbook workbook;
            try
            {
                await using var input = file.OpenReadStream();
                workbook = ProjectOplWorkbook.Read(input);
            }
            catch (Exception error) when (error is InvalidDataException or System.Xml.XmlException or FormatException or OverflowException)
            {
                throw new PdmRuleException("Excel 文件无法读取，请使用 OPL 模板重新保存。");
            }
            var actor = Actor(context);
            var batch = await service.PreviewImportAsync(projectId, workbook, actor, Role(context), ct);
            var pending = new PendingImport(Guid.NewGuid(), workbook, batch);
            ct.ThrowIfCancellationRequested();
            cache.Set(ImportKey(actor, projectId), pending, TimeSpan.FromMinutes(10));
            return Results.Ok(new { PreviewId = pending.Id, Rows = batch.Preview, batch.CanCommit });
        }).WithMetadata(new RequestSizeLimitAttribute(MaxImportFileBytes + 65536));

        api.MapPost("/import/{previewId:guid}/commit", async (Guid projectId, Guid previewId, HttpContext context,
            ProjectOplService service, IMemoryCache cache, CancellationToken ct) =>
        {
            var actor = Actor(context);
            var key = ImportKey(actor, projectId);
            if (!cache.TryGetValue<PendingImport>(key, out var pending) || pending?.Id != previewId)
                throw new PdmConflictException("导入预览已失效，请重新上传并预览。");
            await pending.CommitGate.WaitAsync(ct);
            try
            {
                var added = await service.CommitImportAsync(projectId, pending.Workbook, pending.Batch, pending.Id, actor, Role(context), ct);
                return Results.Ok(new { Added = added, Skipped = pending.Batch.Preview.Count(row => row.State == "skip") });
            }
            finally { pending.CommitGate.Release(); }
        });
    }

    private static string ImportKey(string actor, Guid projectId) => $"opl-import:{TenantContext.CompanyId}:{actor}:{projectId}";
}
