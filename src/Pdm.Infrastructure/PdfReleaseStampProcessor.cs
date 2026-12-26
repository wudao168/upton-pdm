using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using PdfSharp.Drawing;
using PdfSharp.Fonts;
using PdfSharp.Pdf;
using PdfSharp.Pdf.IO;
using QRCoder;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Infrastructure;

public sealed class PdfReleaseStampProcessor(IPdmRepository repository, ILogger<PdfReleaseStampProcessor> logger) : IPdfReleaseStampProcessor
{
    private const string Schema = "4";
    private const double FontSize = 7.8;
    private sealed record Stamp(Guid PackageId, Guid SourceId, string SourceSha, string Model, string Project,
        string Revision, DateTimeOffset PublishedAt, Guid? DeliveryId)
    {
        public string Identity => PdfReleaseIdentity.Encode(PackageId, SourceId);
        public string Code => DeliveryId is Guid key ? PdfReleaseIdentity.Display(Model, Revision, PackageId, key)
            : PdfReleaseIdentity.Display(Model, Revision, PackageId);
        public string Time => PublishedAt.ToOffset(TimeSpan.FromHours(8)).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
    }

    public bool IsStamped(string path, Guid packageId, Guid sourceVersionId)
    {
        lock (PdfReleasePageEditor.Gate)
        {
            try
            {
                using var document = PdfReader.Open(path, PdfDocumentOpenMode.Import);
                return MatchesStamp(document, packageId, sourceVersionId);
            }
            catch (Exception error) when (error is IOException or PdfReaderException) { return false; }
        }
    }

    private static bool MatchesStamp(PdfDocument document, Guid packageId, Guid sourceVersionId) =>
        document.Info.Elements.GetString("/UPLMStampVersion") == Schema
        && document.Info.Elements.GetString("/UPLMReleaseIdentity") == PdfReleaseIdentity.Encode(packageId, sourceVersionId);

    public Task ApplyAsync(ReleasePackage package, Project project, ReleasePreviewSource source, string pdfPath, CancellationToken cancellationToken)
        => ApplyCoreAsync(package, project, source, pdfPath, false, cancellationToken);

    public Task ReissueAsync(ReleasePackage package, Project project, ReleasePreviewSource source, string pdfPath, CancellationToken cancellationToken)
    {
        if (!source.AlreadyReleased) throw new PdmRuleException("只有固定的正式图纸可以复用PDF交付件。");
        return ApplyCoreAsync(package, project, source, pdfPath, true, cancellationToken);
    }

    public bool IsCurrent(string path, ReleasePackage package, Guid sourceVersionId)
    {
        lock (PdfReleasePageEditor.Gate)
        {
            try
            {
                using var document = PdfReader.Open(path, PdfDocumentOpenMode.Import);
                if (!MatchesStamp(document, package.Id, sourceVersionId)) return false;
                var snapshot = package.PdfTitleBlockSnapshot;
                var frozen = snapshot?.Drawings.Values.FirstOrDefault(drawing => drawing.SourceVersionId == sourceVersionId
                    && (drawing.DrawingDocumentId is null || snapshot.ActiveDeliveryId.HasValue));
                if (frozen is { LinkedOriginal: true } || snapshot?.ActiveDeliveryId is not null
                    || frozen is { StrictMaterialCopy: true } && frozen.Values.ContainsKey("revision"))
                {
                    if (!PdfReleaseIdentity.TryDecodeBatch(document.Info.Elements.GetString("/UPLMQrContent"), out _, out var rev,
                        out var batch, out var key) || batch != package.Id || key != snapshot!.ActiveDeliveryId
                        || rev != frozen?.Values.GetValueOrDefault("revision")) return false;
                }
                var strict = frozen?.RequiresMaterialFields == true;
                if (snapshot is not null && (snapshot.EnabledFields.Count > 0 || strict)
                    && (!snapshot.QuantitiesFrozen || frozen is null || snapshot.EnabledFields.Any(key => !frozen.Values.ContainsKey(key))))
                    return false;
                var values = frozen is null ? new Dictionary<string, string>() : FieldsForDrawing(snapshot!, frozen);
                if (document.Info.Elements.GetString("/UPLMTitleBlockFingerprint") != Fingerprint(values, snapshot?.DrawingLabels, strict))
                    return false;
                if (!strict) return true;
                if (!string.Equals(document.Info.Elements.GetString("/UPLMSourceSha256"), frozen!.SourceSha256, StringComparison.OrdinalIgnoreCase))
                    return false;
                PdfReleasePageEditor.VerifyMaterialCopy(path, values, snapshot!.DrawingLabels, requireRevision: RequiresRevisionCell(package, frozen));
                return true;
            }
            catch (Exception error) when (error is IOException or PdfReaderException or PdmRuleException) { return false; }
        }
    }

    // 同版复用固定正式图时，未配置版本格的旧模板仍按冻结版本、来源和二维码核验。
    // 升版及显式启用版本填写的关联图，逐页要求版本格存在。
    private static bool RequiresRevisionCell(ReleasePackage package, PdfDrawingTitleBlockSnapshot? frozen)
    {
        if (frozen is not { RequiresMaterialFields: true }) return false;
        if (!frozen.Values.ContainsKey("revision"))
            return frozen.LinkedOriginal || package.PdfTitleBlockSnapshot?.ActiveDeliveryId is not null;
        return package.PdfTitleBlockSnapshot!.EnabledFields.Contains("revision")
            || package.VersionBindings?.SingleOrDefault(b => b.VersionId == frozen.SourceVersionId)
                is not { Publish: true, RequiresPromotion: false };
    }

    private static IReadOnlyDictionary<string, string> FieldsForDrawing(PdfTitleBlockSnapshot snapshot, PdfDrawingTitleBlockSnapshot frozen)
    {
        // 同一包的普通图按配置填写，独立料号的副本另有必须覆盖的物料字段。
        if (!frozen.RequiresMaterialFields) return snapshot.EnabledFields.ToDictionary(key => key, key => frozen.Values[key]);
        PdfReleasePageEditor.ValidateMaterialCopyValues(frozen.Values);
        return frozen.Values;
    }

    private async Task ApplyCoreAsync(ReleasePackage package, Project project, ReleasePreviewSource source, string pdfPath, bool reissue, CancellationToken cancellationToken)
    {
        try
        {
            var version = await repository.FindDocumentVersionAsync(source.DocumentId, source.SourceVersionId, cancellationToken)
                ?? throw new PdmConflictException("PDF发布标识找不到本次批准的图档来源，请核对发布记录。");
            if (reissue && version.Status != DocumentVersionStatus.Released)
                throw new PdmConflictException("PDF复用来源不是固定正式版本，已停止处理。");
            var binding = package.VersionBindings?.SingleOrDefault(item => item.DocumentId == source.DocumentId);
            var sourceId = binding?.VersionId ?? version.SourceVersionId ?? version.Id;
            if (!string.Equals(version.Sha256, source.Sha256, StringComparison.OrdinalIgnoreCase)
                || binding is not null && version.Id == binding.VersionId && !string.Equals(binding.Sha256, version.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new PdmConflictException("PDF发布标识的源文件指纹与本次冻结来源不一致，已保留原PDF。");
            if (binding is not null && version.Id != binding.VersionId && version.SourceVersionId != binding.VersionId)
                throw new PdmConflictException("PDF发布标识与本次冻结版本不一致，已保留原PDF。");
            var revision = source.ExpectedFormalRevision;
            if (string.IsNullOrWhiteSpace(revision)) revision = version.Status == DocumentVersionStatus.Released ? version.Revision.Display : version.Revision.Release().Display;
            var models = ReleaseBoundSourceReader.ModelDocumentIds(package, source.DocumentId, version.ReferenceSnapshot).ToHashSet();
            if (models.Count == 0) models.UnionWith((await repository.ListDocumentRelationsAsync(project.Id, cancellationToken))
                .Where(item => item.DrawingDocumentId == source.DocumentId).Select(item => item.ModelDocumentId));
            var model = ReleaseBoundSourceReader.DrawingModel(package, version, models, source.DrawingNumber);
            var stamp = new Stamp(package.Id, sourceId, source.Sha256, model, project.Code, revision,
                package.PublishedAt ?? throw new PdmRuleException("发布信息尚未确定发布时间，请在发布面板重试PDF标识。"),
                package.PdfTitleBlockSnapshot?.ActiveDeliveryId);
            var cadCode = version.PropertySnapshot.FirstOrDefault(item => item.Key.Split('/').Last() == "UPLM_QR_CONTENT").Value;
            var cadRule = version.PropertySnapshot.FirstOrDefault(item => item.Key.Split('/').Last() == "UPLM_QR_RULE_VERSION").Value;
            var cadCodes = new HashSet<string>(StringComparer.Ordinal);
            // The legacy release worker stored its formal code without the independent CAD plug-in's policy version.
            // Its frozen content still identifies the owned image after a drawing is copied or registered under a new id.
            var legacy = cadCode?.Split('|');
            var frozenFormalCode = legacy is { Length: 4 } && legacy[0] == "UPLM-DRAWING"
                && !string.IsNullOrWhiteSpace(legacy[1]) && legacy[2].Length == 1 && legacy[2][0] is >= 'A' and <= 'Z'
                && Guid.TryParseExact(legacy[3], "N", out var legacyDrawingId) && legacyDrawingId != Guid.Empty;
            if (!string.IsNullOrWhiteSpace(cadCode) && (!string.IsNullOrWhiteSpace(cadRule) || frozenFormalCode)) cadCodes.Add(cadCode);
            cancellationToken.ThrowIfCancellationRequested();
            var snapshot = package.PdfTitleBlockSnapshot;
            var frozen = snapshot?.Drawings.GetValueOrDefault(source.DocumentId);
            var strict = frozen?.RequiresMaterialFields == true;
            IReadOnlyDictionary<string, string> values = new Dictionary<string, string>();
            if (snapshot is not null && (snapshot.EnabledFields.Count > 0 || strict))
            {
                if (!snapshot.QuantitiesFrozen || frozen is null
                    || frozen.SourceVersionId != sourceId || !string.Equals(frozen.SourceSha256, source.Sha256, StringComparison.OrdinalIgnoreCase)
                    || snapshot.EnabledFields.Any(key => !frozen.Values.ContainsKey(key)))
                    throw new PdmConflictException("PDF属性填写快照不完整或与本次冻结来源不一致，请核对发布记录。");
                values = FieldsForDrawing(snapshot, frozen);
            }
            lock (PdfReleasePageEditor.Gate) Apply(stamp, source.DocumentId, pdfPath, cadCodes, values, snapshot?.DrawingLabels,
                reissue || snapshot?.ActiveDeliveryId is not null ? new HashSet<Guid> { version.Id, version.SourceVersionId ?? version.Id } : null,
                strict, cancellationToken, snapshot?.ReplacedMaterialCode, RequiresRevisionCell(package, frozen));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception error) when (error is not PdmRuleException and not PdmConflictException)
        {
            logger.LogError(error, "PDF release stamp failed for package {PackageId}, drawing {DrawingId}.", package.Id, source.DocumentId);
            throw new PdmRuleException("PDF发布标识生成失败，请重试；如仍失败，请检查图框、字体和存储权限。详细原因已记录到服务器日志。");
        }
    }

    private static string Fingerprint(IReadOnlyDictionary<string, string> values, IReadOnlyDictionary<string, string>? drawingLabels,
        bool strictMaterialCopy)
    {
        if (values.Count == 0) return "";
        var sortedValues = values.OrderBy(pair => pair.Key, StringComparer.Ordinal);
        var labels = drawingLabels?.Where(pair => values.ContainsKey(pair.Key)).OrderBy(pair => pair.Key, StringComparer.Ordinal).ToArray();
        var payload = strictMaterialCopy ? JsonSerializer.Serialize(new { StrictMaterialCopy = true, Values = sortedValues, Labels = labels })
            : labels is { Length: > 0 }
            ? JsonSerializer.Serialize(new { Values = sortedValues, Labels = labels })
            : JsonSerializer.Serialize(sortedValues);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payload)));
    }

    private void Apply(Stamp stamp, Guid drawingId, string path, IReadOnlySet<string> cadCodes, IReadOnlyDictionary<string, string> values,
        IReadOnlyDictionary<string, string>? drawingLabels, IReadOnlySet<Guid>? reuseSources, bool strictMaterialCopy,
        CancellationToken cancellationToken, string? replacedCode, bool requireRevision)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var fingerprint = Fingerprint(values, drawingLabels, strictMaterialCopy);
        var reuse = false;
        using (var existing = PdfReader.Open(path, PdfDocumentOpenMode.Import))
        {
            var identity = existing.Info.Elements.GetString("/UPLMReleaseIdentity");
            if (!string.IsNullOrEmpty(identity))
            {
                if (identity == stamp.Identity && existing.Info.Elements.GetString("/UPLMSourceSha256") == stamp.SourceSha && existing.Info.Elements.GetString("/UPLMStampVersion") == Schema
                    && existing.Info.Elements.GetString("/UPLMTitleBlockFingerprint") == fingerprint
                    && (!strictMaterialCopy || existing.Info.Elements.GetString("/UPLMQrContent") == stamp.Code))
                {
                    if (strictMaterialCopy) PdfReleasePageEditor.VerifyMaterialCopy(path, values, drawingLabels, cancellationToken, requireRevision);
                    return;
                }
                if (reuseSources is not null && PdfReleaseIdentity.TryDecode(identity, out _, out var oldSource)
                    && reuseSources.Contains(oldSource) && existing.Info.Elements.GetString("/UPLMSourceSha256") == stamp.SourceSha
                    && existing.Info.Elements.GetString("/UPLMReleaseRevision") == stamp.Revision
                    && existing.Info.Elements.GetString("/UPLMStampVersion") == Schema)
                    reuse = true;
                else if (identity != stamp.Identity || existing.Info.Elements.GetString("/UPLMSourceSha256") != stamp.SourceSha)
                    throw new PdmConflictException("PDF已属于其他发布来源，已停止重复叠加，请从原始转换结果重试。");
                else throw new PdmRuleException("PDF发布标识格式已更新，请从原始转换结果重试。");
            }
        }
        var prepared = path + $".{Guid.NewGuid():N}.prepared.pdf";
        var result = path + $".{Guid.NewGuid():N}.stamped.pdf";
        var filled = path + $".{Guid.NewGuid():N}.filled.pdf";
        var basePdf = path + $".{Guid.NewGuid():N}.base.pdf";
        try
        {
            if (reuse)
            {
                using var original = PdfReader.Open(path, PdfDocumentOpenMode.Modify);
                foreach (var page in original.Pages)
                {
                    if (page.Contents.Elements.Count < 2) throw new PdmRuleException("正式PDF的系统标识层无法单独核对，已停止复用，未调用转图。");
                    page.Contents.Elements.RemoveAt(page.Contents.Elements.Count - 1);
                }
                foreach (var key in original.Info.Elements.Keys.Where(key => key.StartsWith("/UPLM", StringComparison.Ordinal)).ToArray()) original.Info.Elements.Remove(key);
                original.Save(basePdf);
            }
            var layouts = PdfReleasePageEditor.Prepare(reuse ? basePdf : path, prepared, drawingId, cadCodes);
            GlobalFontSettings.FontResolver ??= new PdfReleaseFontResolver();
            var regular = new XFont("UPLM-YaHei", FontSize, XFontStyleEx.Regular);
            var bold = new XFont("UPLM-YaHei", FontSize, XFontStyleEx.Bold);
            var missing = values.Count > 0 ? PdfReleasePageEditor.FillTitleBlock(prepared, filled, values, drawingLabels, strictMaterialCopy, cancellationToken, reuse ? replacedCode : null, requireRevision) : [];
            using var document = PdfReader.Open(values.Count > 0 ? filled : prepared, PdfDocumentOpenMode.Modify);
            if (document.PageCount != layouts.Count) throw new PdmRuleException("PDF页数在标识处理时发生变化，请重新转换。");
            using var qr = QRCodeGenerator.GenerateQrCode(stamp.Code, QRCodeGenerator.ECCLevel.M);
            for (var i = 0; i < document.PageCount; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var layout = layouts[i];
                using var graphics = XGraphics.FromPdfPage(document.Pages[i], XGraphicsPdfPageOptions.Append);
                var textX = layout.Frame.Left + 3.5 + 18 * PdfReleasePageEditor.Mm + 6;
                var maxModelWidth = layout.Frame.Right - textX - 25;
                var modelSize = Math.Min(FontSize, FontSize * maxModelWidth / graphics.MeasureString(stamp.Model, bold).Width);
                if (modelSize < 5.5) throw new PdmRuleException("图号过长，当前标题栏标识放不下完整图号，请核对图框或图号后重试。");
                var modelFont = modelSize < FontSize ? new XFont("UPLM-YaHei", modelSize, XFontStyleEx.Bold) : bold;
                var metrics = TextMetrics(stamp, regular, modelFont);
                Draw(graphics, layout, stamp, qr, regular, bold, modelFont, metrics.Ascent, metrics.Descent);
            }
            document.Info.Elements.SetString("/UPLMTitleBlockFingerprint", fingerprint);
            document.Info.Elements.SetString("/UPLMStampVersion", Schema);
            document.Info.Elements.SetString("/UPLMReleaseIdentity", stamp.Identity);
            document.Info.Elements.SetString("/UPLMQrContent", stamp.Code);
            document.Info.Elements.SetString("/UPLMSourceSha256", stamp.SourceSha);
            document.Info.Elements.SetString("/UPLMReleaseModel", stamp.Model);
            document.Info.Elements.SetString("/UPLMReleaseRevision", stamp.Revision);
            document.Info.Elements.SetString("/UPLMProject", stamp.Project);
            document.Info.Elements.SetString("/UPLMPublishedAt", stamp.PublishedAt.ToString("O", CultureInfo.InvariantCulture));
            document.Save(result);
            if (strictMaterialCopy) PdfReleasePageEditor.VerifyMaterialCopy(result, values, drawingLabels, cancellationToken, requireRevision);
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(result, path, true);
            if (missing.Count > 0)
                logger.LogWarning("发布包 {PackageId} 图纸 {DrawingId} 跳过未找到图框标签的字段：{Fields}", stamp.PackageId, drawingId, string.Join("、", missing));
        }
        finally
        {
            if (File.Exists(prepared)) File.Delete(prepared);
            if (File.Exists(result)) File.Delete(result);
            if (File.Exists(filled)) File.Delete(filled);
            if (File.Exists(basePdf)) File.Delete(basePdf);
        }
    }

    private static (double Ascent, double Descent) TextMetrics(Stamp stamp, XFont regular, XFont modelFont)
    {
        using var probe = new PdfDocument();
        var page = probe.AddPage();
        page.Width = XUnit.FromPoint(500); page.Height = XUnit.FromPoint(200);
        using (var graphics = XGraphics.FromPdfPage(page))
        {
            graphics.DrawString("图号", regular, XBrushes.Black, 10, 100);
            graphics.DrawString(stamp.Model, modelFont, XBrushes.Black, 100, 100);
            graphics.DrawString("发布", regular, XBrushes.Black, 10, 150);
            graphics.DrawString(stamp.Time, regular, XBrushes.Black, 100, 150);
        }
        using var memory = new MemoryStream(); probe.Save(memory, false);
        var texts = PdfReleasePageEditor.Texts(memory.ToArray());
        return (texts.Where(text => text.Bounds.Bottom > 75).Max(text => text.Bounds.Top) - 100,
            texts.Where(text => text.Bounds.Top < 75).Min(text => text.Bounds.Bottom) - 50);
    }

    private static void Draw(XGraphics graphics, PdfReleasePageEditor.Layout layout, Stamp stamp, QRCodeData code,
        XFont regular, XFont bold, XFont modelFont, double ascent, double descent)
    {
        var frame = layout.Frame;
        var mm = PdfReleasePageEditor.Mm;
        var codeSize = PdfReleasePageEditor.CodeSize;
        var qrX = frame.Left + 3.5 + 18 * mm * 4 / 37;
        var qrY = frame.Bottom + mm + PdfReleasePageEditor.Stroke / 2;
        graphics.DrawRectangle(new XPen(XColors.Black, PdfReleasePageEditor.Stroke), XBrushes.White,
            frame.Left, layout.PageHeight - frame.Top, frame.Width, frame.Height);
        var count = code.ModuleMatrix.Count - 8;
        var unit = codeSize / count;
        for (var row = 0; row < count; row++)
        for (var column = 0; column < count; column++)
            if (code.ModuleMatrix[row + 4][column + 4])
                graphics.DrawRectangle(XBrushes.Black, qrX + column * unit, layout.PageHeight - qrY - codeSize + row * unit, unit, unit);
        var textX = frame.Left + 3.5 + 18 * mm + 6;
        var first = qrY + codeSize - ascent;
        var last = qrY - descent;
        void Pair(string label, string value, double x, double baseline, XFont font)
        {
            graphics.DrawString(label, regular, XBrushes.Black, x, layout.PageHeight - baseline);
            graphics.DrawString(value, font, XBrushes.Black, x + 22, layout.PageHeight - baseline);
        }
        Pair("图号", stamp.Model, textX, first, modelFont);
        Pair("项目", stamp.Project, textX, (first + last) / 2, regular);
        Pair("版本", stamp.Revision, textX + 96, (first + last) / 2, bold);
        Pair("发布", stamp.Time, textX, last, regular);
    }
}
