using Microsoft.AspNetCore.Http.Features;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Api;

public static partial class ProductionTrackingEndpoints
{
    private static void MapSupplyDetail(RouteGroupBuilder api)
    {
        api.MapGet("/status/releases/{releaseId:guid}/external-trace/{lotId:guid}",
            async (Guid releaseId, Guid lotId, HttpContext context, ProductionTrackingService service, CancellationToken ct) =>
                Results.Ok(await service.ReadSupplyTraceAsync(releaseId, lotId, User(context).Actor, ct)));
        var detail = api.MapGroup("/supply/{releaseId:guid}/lots/{lotId:guid}");
        detail.MapGet("", async (Guid releaseId, Guid lotId, HttpContext context, ProductionTrackingService service, CancellationToken ct) =>
            Results.Ok(await service.ReadSupplyDetailAsync(releaseId, lotId, User(context).Actor, ct)));
        detail.MapPost("", async (Guid releaseId, Guid lotId, SupplyDetailCommand input, HttpContext context, ProductionTrackingService service, CancellationToken ct) =>
        {
            await service.SaveSupplyDetailAsync(releaseId, lotId, input, User(context).Actor, ct);
            return Results.Ok(new { Saved = true });
        });
        detail.MapPost("/attachments", async (Guid releaseId, Guid lotId, HttpContext context, ProductionTrackingService service, CancellationToken ct) =>
        {
            if (!context.Request.HasFormContentType) throw new PdmRuleException("请选择需要上传的附件。");
            if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
                limit.MaxRequestBodySize = SupplyDetailRules.MaxAttachmentBytes + 65536;
            var form = await context.Request.ReadFormAsync(ct);
            var file = form.Files.Count == 1 ? form.Files.GetFile("file") : null;
            if (file is null || !Guid.TryParse(form["requestId"], out var request) || !long.TryParse(form["version"], out var version))
                throw new PdmRuleException("附件和批次信息不完整，请刷新后重试。");
            Guid? visitId = Guid.TryParse(form["visitId"], out var visit) ? visit : null;
            await using var stream = file.OpenReadStream();
            await service.UploadSupplyEvidenceAsync(releaseId, lotId, request, version, form["kind"].ToString(),
                file.FileName, file.Length, visitId, stream, User(context).Actor, ct);
            return Results.Ok(new { Saved = true });
        });
        detail.MapGet("/attachments/{fileId:guid}", async (Guid releaseId, Guid lotId, Guid fileId, HttpContext context, ProductionTrackingService service, CancellationToken ct) =>
        {
            var result = await service.DownloadSupplyEvidenceAsync(releaseId, lotId, fileId, User(context).Actor, ct);
            return Results.File(result.Content, "application/octet-stream", result.File.Name);
        });
    }
}
