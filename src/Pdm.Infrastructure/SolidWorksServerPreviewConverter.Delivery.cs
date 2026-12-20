using System.Text.Json;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Infrastructure;

public sealed partial class SolidWorksServerPreviewConverter
{
    private static string DeliveryEvidencePath(string outputPath) => outputPath + ".native-pages.json";

    private static async Task PersistWorkerDeliveryEvidenceAsync(PreviewWorkerResult result,
        IReadOnlyList<PreviewJob> jobs, IReadOnlyDictionary<Guid, string> errors, CancellationToken stop)
    {
        if (result.Items is null) return;
        var outputs = jobs.Where(job => job.Convert && job.Kind == DocumentKind.Drawing && !errors.ContainsKey(job.DocumentId))
            .ToDictionary(job => job.DocumentId);
        foreach (var item in result.Items)
        {
            stop.ThrowIfCancellationRequested();
            if (item.Delivery is not { Schema: 1 } evidence || !outputs.TryGetValue(item.DocumentId, out var job)) continue;
            await File.WriteAllTextAsync(DeliveryEvidencePath(job.OutputPath), JsonSerializer.Serialize(evidence, JsonOptions), stop);
        }
    }

    private static async Task<DrawingDeliveryEvidence?> ReadDeliveryEvidenceAsync(PreviewJob job, CancellationToken stop)
    {
        var path = DeliveryEvidencePath(job.OutputPath);
        if (!File.Exists(path)) return null;
        try
        {
            await using var input = File.OpenRead(path);
            var evidence = await JsonSerializer.DeserializeAsync<DrawingDeliveryEvidence>(input, JsonOptions, stop);
            if (evidence?.Schema != 1 ||
                !string.Equals(evidence.SourceSha256, job.SourceSha256, StringComparison.OrdinalIgnoreCase))
                throw new PdmRuleException("PDF 对应的原生图页清单与冻结源版本不一致，请重新转换。");
            return evidence;
        }
        catch (Exception error) when (error is JsonException or IOException or UnauthorizedAccessException)
        {
            System.Diagnostics.Trace.TraceWarning("读取原生图页清单 {0} · {1}", job.DocumentId, error);
            throw new PdmRuleException("PDF 对应的原生图页清单无法读取，请重新转换。");
        }
    }

    private static async Task WriteDeliveryReviewAsync(string output, ReleasePreviewSource source, string pdfHash,
        DrawingPdfDeliveryCheck.Report report, DrawingDeliveryEvidence? evidence, CancellationToken stop)
    {
        var path = Path.Combine(Path.GetDirectoryName(output)!, $".pdf-delivery-review-{source.DocumentId:N}-{source.SourceVersionId:N}.json");
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var notes = PdfReleasePageEditor.InspectDeliveryTextBounds(output, report.Pages, stop);
            var record = new
            {
                Source = new { source.DocumentId, source.SourceVersionId, source.DrawingNumber, source.FileName,
                    source.ExpectedFormalRevision, FrozenNativeSha256 = source.Sha256 },
                Output = new { FileName = Path.GetFileName(output), Sha256 = pdfHash, Generated = true },
                OriginalPageNames = report.NativePagesVerified ? evidence!.Sheets.Select(s => s.Name).ToArray() : [],
                report.NativePagesVerified,
                report.Pages,
                Findings = report.Findings.Concat(notes).Append(
                    "人工复核图签、尺寸、公差、字体、线型及标注遮挡。自动回读记录未改变发布审批结论。").ToArray()
            };
            await File.WriteAllTextAsync(temp, JsonSerializer.Serialize(record, JsonOptions), stop);
            File.Move(temp, path, overwrite: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            System.Diagnostics.Trace.TraceWarning("记录 PDF 交付审核 {0} · {1}", source.DocumentId, error);
            throw new PdmRuleException("PDF 已转出，交付核对记录未能写入，请检查存储后重试。");
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }

    private static async Task<(DrawingDeliveryEvidence? Evidence, string? Hash, DrawingPdfDeliveryCheck.Report Report)>
        ReadRawDeliveryAsync(PreviewJob job, string drawingNumber, CancellationToken stop)
    {
        var evidence = await ReadDeliveryEvidenceAsync(job, stop);
        var outputHash = evidence is null ? null : await ComputeSha256Async(job.OutputPath, stop);
        if (evidence is not null && !string.Equals(outputHash, evidence.OutputSha256, StringComparison.OrdinalIgnoreCase))
            throw new PdmRuleException("PDF 与原生图页清单的输出标识不一致，请重新转换。");
        return (evidence, outputHash, DrawingPdfDeliveryCheck.Read(job.OutputPath, drawingNumber, evidence));
    }
}
