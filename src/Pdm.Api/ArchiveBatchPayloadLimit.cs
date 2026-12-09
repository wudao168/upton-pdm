using Microsoft.AspNetCore.Http.Features;
using Upton.Pdm.Application;

namespace Upton.Pdm.Api;

internal sealed class ArchiveBatchPayloadLimit
{
    private static readonly object AppliedMaximum = new();

    internal static async Task ApplyAsync(HttpContext context, IPdmRepository repository)
    {
        if (context.GetEndpoint()?.Metadata.GetMetadata<ArchiveBatchPayloadLimit>() is null) return;
        var policy = await repository.GetArchiveWarningPolicyAsync(context.RequestAborted);
        var maximumBytes = policy.GetMaxBatchRequestBytes();
        context.Items[AppliedMaximum] = maximumBytes;
        if (context.Request.ContentLength > maximumBytes)
            throw new BadHttpRequestException(DescribeExceeded(context, maximumBytes), StatusCodes.Status413PayloadTooLarge);

        // Resource authorization can read the JSON before the archive endpoint runs.
        if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } feature)
            feature.MaxRequestBodySize = maximumBytes;
    }

    internal static string? RejectionMessage(HttpContext context, Exception? exception)
        => exception is BadHttpRequestException { StatusCode: StatusCodes.Status413PayloadTooLarge }
            && context.Items.TryGetValue(AppliedMaximum, out var value) && value is long maximumBytes
            ? DescribeExceeded(context, maximumBytes)
            : null;

    private static string DescribeExceeded(HttpContext context, long maximumBytes)
    {
        const double bytesPerMiB = 1024 * 1024;
        var size = context.Request.ContentLength is long bytes ? $"为 {bytes / bytesPerMiB:F2} MiB，" : "";
        return $"整批提交数据{size}超过存档警告策略的 {maximumBytes / bytesPerMiB:F0} MiB 上限，本批尚未提交。";
    }
}
