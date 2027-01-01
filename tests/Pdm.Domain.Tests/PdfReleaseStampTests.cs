using System.Reflection;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging.Abstractions;
using PdfSharp.Drawing;
using PdfSharp.Fonts;
using PdfSharp.Pdf;
using PdfSharp.Pdf.IO;
using QRCoder;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;
using Upton.Pdm.Infrastructure;

namespace Upton.Pdm.Domain.Tests;

public sealed class PdfReleaseStampTests(Xunit.Abstractions.ITestOutputHelper output) : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "pdm-pdf-stamp", Guid.NewGuid().ToString("N"));

    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 2)]
    public async Task StampUsesFrozenPlmInformationAndReadableModelRevisionQrOnEveryPage(bool legacy, int pages)
    {
        var (service, source, project, package, path) = Fixture(legacy, pages);
        await service.ApplyAsync(package, project, source, path, default);
        var code = PdfReleaseIdentity.Display("NEW-MODEL-123", "B", package.Id);
        Assert.True(service.IsStamped(path, package.Id, source.SourceVersionId));
        lock (PdfReleasePageEditor.Gate)
        {
            for (var i = 0; i < pages; i++) Assert.Equal(code, PdfReleasePageEditor.DecodePage(path, i, 200));
            var texts = PdfReleasePageEditor.Texts(File.ReadAllBytes(path));
            Assert.Contains(texts, text => text.Value.Trim() == "NEW-MODEL-123");
            Assert.DoesNotContain(texts, text => text.Value.Contains("正式版次 A"));
            Assert.DoesNotContain(texts, text => text.Value.Contains("OLD-MODEL"));
            Assert.Contains(texts, text => text.Value.Trim() == "1.去毛刺、锐角倒钝；");
            var first = texts.Where(text => text.Value.Trim() is "图号" or "NEW-MODEL-123").Max(text => text.Bounds.Top);
            var last = texts.Where(text => text.Value.Trim() is "发布" or "2026-10-20 10:08").Min(text => text.Bounds.Bottom);
            Assert.Equal(195.4615, first, .06);
            Assert.Equal(155.4596, last, .06);
        }
        using var pdf = PdfReader.Open(path, PdfDocumentOpenMode.Import);
        Assert.Equal(pages, pdf.PageCount);
        Assert.Equal(1190.55, pdf.Pages[0].Width.Point, 2);
        Assert.Equal(833.386, pdf.Pages[0].Height.Point, 2);
        var hash = SHA256.HashData(await File.ReadAllBytesAsync(path));
        await service.ApplyAsync(package, project, source, path, default);
        Assert.Equal(hash, SHA256.HashData(await File.ReadAllBytesAsync(path)));
        Assert.Equal(source.Sha256, pdf.Info.Elements.GetString("/UPLMSourceSha256"));
        Assert.Equal(PdfReleaseIdentity.Encode(package.Id, source.SourceVersionId), pdf.Info.Elements.GetString("/UPLMReleaseIdentity"));
        Assert.Equal(code, pdf.Info.Elements.GetString("/UPLMQrContent"));
    }

    [Fact]
    public async Task FrozenPluginQrMarkerIdentifiesOldCodeWithoutAFormalNote()
    {
        var (service, source, project, package, path) = Fixture(true, 1, cadOnly: true);
        await service.ApplyAsync(package, project, source, path, default);
        lock (PdfReleasePageEditor.Gate)
            Assert.Equal(PdfReleaseIdentity.Display("NEW-MODEL-123", "B", package.Id), PdfReleasePageEditor.DecodePage(path, 0));
    }

    [Theory]
    [InlineData("1")]
    [InlineData("2")]
    public async Task PreviousStampFormatRequiresRetryFromRawPdfWithoutAddingAnotherStamp(string schema)
    {
        var (service, source, project, package, path) = Fixture(false, 1);
        await service.ApplyAsync(package, project, source, path, default);
        using (var pdf = PdfReader.Open(path, PdfDocumentOpenMode.Modify))
        {
            pdf.Info.Elements.SetString("/UPLMStampVersion", schema);
            pdf.Save(path);
        }
        var first = await File.ReadAllBytesAsync(path);
        Assert.False(service.IsStamped(path, package.Id, source.SourceVersionId));
        await Assert.ThrowsAsync<PdmRuleException>(() => service.ApplyAsync(package, project, source, path, default));
        Assert.Equal(first, await File.ReadAllBytesAsync(path));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task CopiedLegacyDrawingCodeUsesExactFrozenContentWithoutPluginPolicyVersion(bool frozenMatches, bool withoutNote)
    {
        var code = $"UPLM-DRAWING|OLD-MODEL|A|{Guid.NewGuid():N}";
        var recorded = frozenMatches ? code : $"UPLM-DRAWING|OLD-MODEL|A|{Guid.NewGuid():N}";
        var (service, source, project, package, path) = Fixture(true, 2, legacyCode: code, frozenCode: recorded, legacyNote: !withoutNote);
        var before = await File.ReadAllBytesAsync(path);
        if (!frozenMatches)
        {
            await Assert.ThrowsAsync<PdmRuleException>(() => service.ApplyAsync(package, project, source, path, default));
            Assert.Equal(before, await File.ReadAllBytesAsync(path));
            return;
        }
        await service.ApplyAsync(package, project, source, path, default);
        Assert.True(service.IsStamped(path, package.Id, source.SourceVersionId));
        lock (PdfReleasePageEditor.Gate)
        {
            for (var i = 0; i < 2; i++) Assert.Equal(PdfReleaseIdentity.Display("NEW-MODEL-123", "B", package.Id), PdfReleasePageEditor.DecodePage(path, i));
            Assert.DoesNotContain(PdfReleasePageEditor.Texts(File.ReadAllBytes(path)), t => t.Value.Contains("OLD-MODEL"));
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("THIRD-PARTY")]
    [InlineData("UPLM-DRAWING|OLD-MODEL|A|not-a-document-id")]
    public async Task UnknownCodeWithoutPolicyVersionCannotBeRemoved(string? code)
    {
        var frozenCode = code;
        code ??= $"UPLM-DRAWING|OLD-MODEL|A|{Guid.NewGuid():N}";
        var (service, source, project, package, path) = Fixture(true, 1, legacyCode: code, frozenCode: frozenCode);
        var before = await File.ReadAllBytesAsync(path);
        await Assert.ThrowsAsync<PdmRuleException>(() => service.ApplyAsync(package, project, source, path, default));
        Assert.Equal(before, await File.ReadAllBytesAsync(path));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task RequirementsStartingLeftOfLogoMoveTogetherOnlyWhenSpaceIsClear(bool crowded, bool split)
    {
        var code = $"UPLM-DRAWING|OLD-MODEL|A|{Guid.NewGuid():N}";
        var (service, source, project, package, path) = Fixture(true, 1, legacyCode: code, frozenCode: code, offsetRequirements: true, crowdedRequirements: crowded, split: split);
        var before = await File.ReadAllBytesAsync(path);
        if (crowded)
        {
            var error = await Assert.ThrowsAsync<PdmRuleException>(() => service.ApplyAsync(package, project, source, path, default));
            Assert.Contains("空间不足", error.Message);
            Assert.Equal(before, await File.ReadAllBytesAsync(path));
            return;
        }
        await service.ApplyAsync(package, project, source, path, default);
        lock (PdfReleasePageEditor.Gate)
        {
            var texts = PdfReleasePageEditor.Texts(File.ReadAllBytes(path));
            var original = PdfReleasePageEditor.Texts(before).Where(t => t.Value.Trim().StartsWith("技术要求") || t.Value.StartsWith("1.") || t.Value.StartsWith("2.") || t.Value.StartsWith("3.") || t.Value.StartsWith("所有尺寸")).ToArray();
            Assert.Equal(split ? 5 : 4, original.Length);
            foreach (var text in original)
            {
                var moved = Assert.Single(texts, t => t.Value == text.Value);
                Assert.Equal(text.Bounds.Left, moved.Bounds.Left, .01);
                Assert.Equal(text.Bounds.Bottom + 68, moved.Bounds.Bottom, .01);
            }
            Assert.Equal(PdfReleaseIdentity.Display("NEW-MODEL-123", "B", package.Id), PdfReleasePageEditor.DecodePage(path, 0));
        }
    }

    [Fact]
    public async Task ContentStreamsSplitInsideTextAndPathsRetainUnrelatedDrawingContent()
    {
        var (service, source, project, package, path) = Fixture(true, 1);
        lock (PdfReleasePageEditor.Gate)
        {
            using var pdf = PdfReader.Open(path, PdfDocumentOpenMode.Modify);
            var page = pdf.Pages[0];
            using (var graphics = XGraphics.FromPdfPage(page, XGraphicsPdfPageOptions.Append))
            {
                graphics.DrawString("保留的尺寸与图纸正文", new XFont("UPLM-YaHei", 10), XBrushes.Black, 100, 100);
                graphics.DrawLines(XPens.Black, [new(100,120),new(200,120),new(200,200),new(100,200)]);
            }
            var content = page.Contents.CreateSingleContent().Stream.Value;
            page.Contents.Elements.Clear();
            for (var start = 0; start < content.Length;)
            {
                var end = Array.IndexOf(content, (byte)'\n', Math.Min(start + 200, content.Length));
                if (end < 0) end = content.Length - 1;
                page.Contents.AppendContent().CreateStream(content[start..(end + 1)]);
                start = end + 1;
            }
            pdf.Save(path);
        }
        await service.ApplyAsync(package, project, source, path, default);
        lock (PdfReleasePageEditor.Gate)
        {
            var texts = PdfReleasePageEditor.Texts(File.ReadAllBytes(path));
            Assert.Contains(texts, t => t.Value == "保留的尺寸与图纸正文" && Math.Abs(t.Bounds.Left - 100) < 1);
            Assert.Contains(texts, t => t.Value.Contains("UPTON Automation Systems"));
            Assert.Equal(PdfReleaseIdentity.Display("NEW-MODEL-123", "B", package.Id), PdfReleasePageEditor.DecodePage(path, 0));
        }
    }

    [Fact]
    public async Task UnknownTitleBlockDoesNotModifyOrCoverAnyContent()
    {
        var (service, source, project, package, path) = Fixture(false, 1, logo: false);
        var original = await File.ReadAllBytesAsync(path);
        var error = await Assert.ThrowsAsync<PdmRuleException>(() => service.ApplyAsync(package, project, source, path, default));
        Assert.Contains("标题栏", error.Message);
        Assert.Equal(original, await File.ReadAllBytesAsync(path));
    }

    [Fact]
    public async Task StampCannotRebrandAnotherImmutableRelease()
    {
        var (service, source, project, package, path) = Fixture(false, 1);
        await service.ApplyAsync(package, project, source, path, default);
        var first = await File.ReadAllBytesAsync(path);
        await Assert.ThrowsAsync<PdmConflictException>(() => service.ApplyAsync(package with { Id = Guid.NewGuid() }, project, source, path, default));
        Assert.Equal(first, await File.ReadAllBytesAsync(path));
    }

    [Fact]
    public async Task FrozenCustomLabelLocatesReviewerCellAndChangesArtifactFingerprint()
    {
        var labels = new Dictionary<string, string> { ["reviewer"] = "复核签名", ["material"] = "原材料" };
        var (service, source, project, package, path) = Fixture(false, 1, titleBlock: true, drawingLabels: labels);
        var values = new Dictionary<string, string> { ["reviewer"] = "审图人员", ["material"] = "不锈钢" };
        var snapshot = new PdfTitleBlockSnapshot(["reviewer", "material"],
            new Dictionary<Guid, PdfDrawingTitleBlockSnapshot> { [source.DocumentId] = new(source.SourceVersionId, source.Sha256, values, []) }, true)
        {
            DrawingLabels = labels
        };
        package = package with { PdfTitleBlockSnapshot = snapshot };
        await service.ApplyAsync(package, project, source, path, default);
        lock (PdfReleasePageEditor.Gate)
        {
            var texts = PdfReleasePageEditor.Texts(File.ReadAllBytes(path), 0);
            Assert.Contains(texts, text => text.Value.Trim() == "复核签名");
            Assert.Contains(texts, text => text.Value.Trim() == "审图人员");
            Assert.DoesNotContain(texts, text => text.Value.Trim() == "旧值reviewer");
            Assert.Contains(texts, text => text.Value.Trim() == "原材料");
            Assert.Contains(texts, text => text.Value.Trim() == "不锈钢");
        }
        Assert.True(service.IsCurrent(path, package, source.SourceVersionId));
        Assert.False(service.IsCurrent(path, package with { PdfTitleBlockSnapshot = snapshot with { DrawingLabels = null } }, source.SourceVersionId));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SelectedTitleBlockCellsReplaceSearchableOldTextOnEveryPageAndRemainIdempotent(bool all)
    {
        var (service, source, project, package, path) = Fixture(false, 2, titleBlock: true);
        var keys = all ? PdfTitleBlockFields.All.Select(f => f.Key).ToArray() : new[] { "material", "weight", "quantity" };
        var values = keys.ToDictionary(key => key, key => key == "quantity" ? "4" : key == "weight" ? "2.5 kg" : "新值" + PdfTitleBlockFields.Get(key).Name);
        package = package with { PdfTitleBlockSnapshot = new(keys,
            new Dictionary<Guid, PdfDrawingTitleBlockSnapshot> { [source.DocumentId] = new(source.SourceVersionId, source.Sha256, values, []) }, true) };
        if (all)
        {
            using var pdf = PdfReader.Open(path, PdfDocumentOpenMode.Modify);
            foreach (var page in pdf.Pages)
            {
                var content = page.Contents.CreateSingleContent().Stream.Value;
                page.Contents.Elements.Clear();
                for (var start = 0; start < content.Length;)
                {
                    var end = Array.IndexOf(content, (byte)'\n', Math.Min(start + 200, content.Length));
                    if (end < 0) end = content.Length - 1;
                    page.Contents.AppendContent().CreateStream(content[start..(end + 1)]);
                    start = end + 1;
                }
            }
            pdf.Save(path);
        }
        var before = await File.ReadAllBytesAsync(path);
        await service.ApplyAsync(package, project, source, path, default);
        lock (PdfReleasePageEditor.Gate)
        {
            for (var pageIndex = 0; pageIndex < 2; pageIndex++)
            {
                var texts = PdfReleasePageEditor.Texts(File.ReadAllBytes(path), pageIndex);
                foreach (var key in keys)
                {
                    Assert.DoesNotContain(texts, text => text.Value.Trim() == "旧值" + key);
                    Assert.Contains(texts, text => text.Value.Trim() == values[key]);
                }
                if (!all) Assert.Contains(texts, text => text.Value.Trim() == "旧值name");
                Assert.Contains(texts, text => text.Value == "1.去毛刺、锐角倒钝；");
            }
        }
        var hash = SHA256.HashData(await File.ReadAllBytesAsync(path));
        await service.ApplyAsync(package, project, source, path, default);
        Assert.Equal(hash, SHA256.HashData(await File.ReadAllBytesAsync(path)));
        Assert.NotEqual(before, await File.ReadAllBytesAsync(path));
        var evidence = Environment.GetEnvironmentVariable("UPLM_PDF_TEST_EVIDENCE");
        if (all && !string.IsNullOrWhiteSpace(evidence)) File.Copy(path, evidence, true);
    }

    [Fact]
    public async Task PrinterCoordinateTransformDoesNotMoveTitleBlockValuesOnEitherPage()
    {
        var (service, source, project, package, path) = Fixture(false, 2, titleBlock: true);
        const string updated = "TEST-6061";
        var values = new Dictionary<string, string> { ["material"] = updated };
        package = package with { PdfTitleBlockSnapshot = new(["material"],
            new Dictionary<Guid, PdfDrawingTitleBlockSnapshot> { [source.DocumentId] = new(source.SourceVersionId, source.Sha256, values, []) }, true) };
        using (var input = PdfReader.Open(path, PdfDocumentOpenMode.Modify))
        {
            foreach (var page in input.Pages)
            {
                var flip = FormattableString.Invariant($"1 0 0 -1 0 {page.Height.Point} cm\n");
                var original = page.Contents.CreateSingleContent().Stream.Value;
                page.Contents.Elements.Clear();
                page.Contents.AppendContent().CreateStream(System.Text.Encoding.ASCII.GetBytes(flip + "q\n" + flip)
                    .Concat(original).Concat("\nQ\n"u8.ToArray()).ToArray());
            }
            input.Save(path);
        }
        var raw = await File.ReadAllBytesAsync(path);
        await service.ApplyAsync(package, project, source, path, default);
        var final = await File.ReadAllBytesAsync(path);
        lock (PdfReleasePageEditor.Gate)
        {
            for (var pageIndex = 0; pageIndex < 2; pageIndex++)
            {
                var before = Assert.Single(PdfReleasePageEditor.Texts(raw, pageIndex), item => item.Value.Trim() == "旧值material");
                var after = Assert.Single(PdfReleasePageEditor.Texts(final, pageIndex), item => item.Value.Trim() == updated);
                Assert.InRange(after.Bounds.Bottom, before.Bounds.Bottom - 12, before.Bounds.Bottom + 12);
                Assert.InRange(after.Bounds.Left, before.Bounds.Left - 30, before.Bounds.Left + 30);
            }
        }
    }

    [Fact]
    public async Task PrinterJoinedTitleLabelAndValueAreFilledWithoutLosingTheLabel()
    {
        var (service, source, project, package, path) = Fixture(false, 1, titleBlock: true, joinedMaterial: true);
        const string updated = "TEST-6061";
        package = package with { PdfTitleBlockSnapshot = new(["material"],
            new Dictionary<Guid, PdfDrawingTitleBlockSnapshot>
            { [source.DocumentId] = new(source.SourceVersionId, source.Sha256, new Dictionary<string, string> { ["material"] = updated }, []) }, true) };
        lock (PdfReleasePageEditor.Gate)
            Assert.Contains(PdfReleasePageEditor.Texts(File.ReadAllBytes(path)), text =>
                text.Value.StartsWith("材质", StringComparison.Ordinal) && text.Value.Contains("OLD-6061", StringComparison.Ordinal));
        await service.ApplyAsync(package, project, source, path, default);
        lock (PdfReleasePageEditor.Gate)
        {
            var result = PdfReleasePageEditor.Texts(File.ReadAllBytes(path));
            Assert.Contains(result, text => text.Value.Trim() == "材质");
            Assert.Contains(result, text => text.Value.Trim() == updated);
            Assert.DoesNotContain(result, text => text.Value.Contains("OLD-6061", StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task MissingMappedLabelSkipsOnlyThatFieldAndStillStampsPdf()
    {
        var (service, source, project, package, path) = Fixture(false, 2, titleBlock: true);
        var values = new Dictionary<string, string> { ["reviewer"] = "审图人员", ["material"] = "新材质" };
        package = package with { PdfTitleBlockSnapshot = new(["reviewer", "material"],
            new Dictionary<Guid, PdfDrawingTitleBlockSnapshot> { [source.DocumentId] = new(source.SourceVersionId, source.Sha256, values, []) }, true)
        {
            DrawingLabels = new Dictionary<string, string> { ["reviewer"] = "不存在的标签" }
        } };
        await service.ApplyAsync(package, project, source, path, default);
        Assert.True(service.IsCurrent(path, package, source.SourceVersionId));
        lock (PdfReleasePageEditor.Gate)
        {
            for (var page = 0; page < 2; page++)
            {
                var texts = PdfReleasePageEditor.Texts(File.ReadAllBytes(path), page);
                Assert.Contains(texts, text => text.Value.Trim() == "旧值reviewer");
                Assert.Contains(texts, text => text.Value.Trim() == "新材质");
                Assert.DoesNotContain(texts, text => text.Value.Trim() == "审图人员");
            }
        }
    }

    [Fact]
    public async Task OverlongValueLeavesEntireOriginalPdfUnchanged()
    {
        var (service, source, project, package, path) = Fixture(false, 1, titleBlock: true);
        var values = new Dictionary<string, string> { ["material"] = new string('材', 400) };
        package = package with { PdfTitleBlockSnapshot = new(["material"],
            new Dictionary<Guid, PdfDrawingTitleBlockSnapshot> { [source.DocumentId] = new(source.SourceVersionId, source.Sha256, values, []) }, true) };
        var original = await File.ReadAllBytesAsync(path);
        var error = await Assert.ThrowsAsync<PdmRuleException>(() => service.ApplyAsync(package, project, source, path, default));
        Assert.Contains("第1页", error.Message);
        Assert.Contains("材质", error.Message);
        Assert.Equal(original, await File.ReadAllBytesAsync(path));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task ReissuePublishedPdfChangesOnlyDeliveryFieldsWithoutCadConversionAndPreservesOriginal(int pages)
    {
        var (service, source, project, package, path) = Fixture(false, pages, titleBlock: true, alreadyReleased: true);
        PdfTitleBlockSnapshot Snapshot(string quantity) => new(["quantity"], new Dictionary<Guid, PdfDrawingTitleBlockSnapshot>
            { [source.DocumentId] = new(source.SourceVersionId, source.Sha256, new Dictionary<string, string> { ["quantity"] = quantity }, []) }, true);
        package = package with { PdfTitleBlockSnapshot = Snapshot("1") };
        await service.ApplyAsync(package, project, source, path, default);
        var original = await File.ReadAllBytesAsync(path);
        var secondPath = Path.Combine(root, "second.pdf");
        File.Copy(path, secondPath);
        var second = package with { Id = Guid.NewGuid(), PublishedAt = package.PublishedAt!.Value.AddMinutes(1), PdfTitleBlockSnapshot = Snapshot("2") };
        await service.ReissueAsync(second, project, source, secondPath, default);
        Assert.Equal(original, await File.ReadAllBytesAsync(path));
        Assert.True(service.IsCurrent(secondPath, second, source.SourceVersionId));
        lock (PdfReleasePageEditor.Gate)
            for (var page = 0; page < pages; page++)
            {
                var before = PdfReleasePageEditor.Texts(original, page).Where(text => text.Value.StartsWith("1.") || text.Value.StartsWith("2.") || text.Value.StartsWith("3.")).ToArray();
                var after = PdfReleasePageEditor.Texts(File.ReadAllBytes(secondPath), page);
                Assert.Contains(after, text => text.Value.Trim() == "2");
                foreach (var note in before) Assert.Contains(after, text => text.Value == note.Value && Math.Abs(text.Bounds.Bottom - note.Bounds.Bottom) < .1);
                Assert.Equal(PdfReleaseIdentity.Display("NEW-MODEL-123", "B", second.Id), PdfReleasePageEditor.DecodePage(secondPath, page));
            }
        var bytes = await File.ReadAllBytesAsync(secondPath);
        await service.ReissueAsync(second, project, source, secondPath, default);
        Assert.Equal(bytes, await File.ReadAllBytesAsync(secondPath));
        Assert.False(service.IsCurrent(secondPath, second with { PdfTitleBlockSnapshot = Snapshot("4") }, source.SourceVersionId));
    }

    private static Dictionary<string, string> CopyFields() => new()
    {
        ["material"] = "SUS304", ["surfaceTreatment"] = "钝化", ["heatTreatment"] = "无",
        ["materialCode"] = "0204-002", ["quantity"] = "37"
    };

    private static PdfTitleBlockSnapshot CopySnapshot(ReleasePreviewSource source, IReadOnlyDictionary<string, string> fields,
        params string[] enabled) => new(enabled, new Dictionary<Guid, PdfDrawingTitleBlockSnapshot>
        {
            [source.DocumentId] = new(source.SourceVersionId, source.Sha256, fields, []) { StrictMaterialCopy = true }
        }, true);

    [Fact]
    public async Task MaterialCopyReplacesRequiredCellsOnEveryPageEvenWithNoFieldsEnabled()
    {
        var labels = new Dictionary<string, string> { ["material"] = "原材料", ["quantity"] = "下发件数" };
        var (service, source, project, package, path) = Fixture(false, 2, titleBlock: true, drawingLabels: labels);
        var values = CopyFields();
        package = package with { PdfTitleBlockSnapshot = CopySnapshot(source, values) with { DrawingLabels = labels } };
        await service.ApplyAsync(package, project, source, path, default);
        Assert.True(service.IsCurrent(path, package, source.SourceVersionId));
        var bytes = await File.ReadAllBytesAsync(path);
        lock (PdfReleasePageEditor.Gate)
        {
            for (var page = 0; page < 2; page++)
            {
                var texts = PdfReleasePageEditor.Texts(bytes, page);
                foreach (var (key, value) in values)
                {
                    Assert.DoesNotContain(texts, text => text.Value.Trim() == "旧值" + key);
                    Assert.Contains(texts, text => text.Value.Trim() == value);
                }
                Assert.Contains(texts, text => text.Value.Trim() == "旧值name");
                Assert.Contains(texts, text => text.Value.Trim() == "旧值reviewer");
            }
        }
        await service.ApplyAsync(package, project, source, path, default);
        Assert.Equal(bytes, await File.ReadAllBytesAsync(path));
    }

    [Fact]
    public async Task MaterialCopyUsesReservedCellLeftOfDesignAndPreservesDrawingNumberAndQrOnEachPage()
    {
        var (service, source, project, package, path) = Fixture(false, 2, titleBlock: true, alreadyReleased: true, reservedCode: "");
        await service.ApplyAsync(package, project, source, path, default);
        var original = await File.ReadAllBytesAsync(path);
        var copyPath = Path.Combine(root, "副本.pdf");
        File.Copy(path, copyPath);
        var copy = package with { Id = Guid.NewGuid(), PdfTitleBlockSnapshot = CopySnapshot(source, CopyFields()) };
        await service.ReissueAsync(copy, project, source, copyPath, default);
        Assert.True(service.IsCurrent(copyPath, copy, source.SourceVersionId));
        var bytes = await File.ReadAllBytesAsync(copyPath);
        lock (PdfReleasePageEditor.Gate)
        {
            for (var i = 0; i < 2; i++)
            {
                var texts = PdfReleasePageEditor.Texts(bytes, i);
                var code = Assert.Single(texts, text => text.Value.Trim() == "0204-002");
                Assert.True(code.Bounds.Left > 600.9 + i * 10 && code.Bounds.Right < 691.7 + i * 10);
                Assert.True(code.Bounds.Bottom > 130.8 && code.Bounds.Top < 152.4);
                Assert.Contains(texts, text => text.Value.Trim() == "OLD-1234");
                Assert.Equal(PdfReleaseIdentity.Display("NEW-MODEL-123", "B", copy.Id), PdfReleasePageEditor.DecodePage(copyPath, i));
            }
        }
        await service.ReissueAsync(copy, project, source, copyPath, default);
        Assert.Equal(bytes, await File.ReadAllBytesAsync(copyPath));
        Assert.Equal(original, await File.ReadAllBytesAsync(path));
    }

    [Theory]
    [InlineData("物料编码")]
    [InlineData("料号")]
    public async Task MaterialCopyUsesExplicitCodeInsteadOfReservedCell(string codeLabel)
    {
        var (service, source, project, package, path) = Fixture(false, 1, titleBlock: true, reservedCode: "保留说明", explicitCode: true,
            drawingLabels: new Dictionary<string, string> { ["materialCode"] = codeLabel });
        package = package with { PdfTitleBlockSnapshot = CopySnapshot(source, CopyFields()) with
            { DrawingLabels = new Dictionary<string, string> { ["materialCode"] = "物料编码" } } };
        await service.ApplyAsync(package, project, source, path, default);
        Assert.True(service.IsCurrent(path, package, source.SourceVersionId));
        lock (PdfReleasePageEditor.Gate)
        {
            var texts = PdfReleasePageEditor.Texts(File.ReadAllBytes(path), 0);
            Assert.Contains(texts, text => text.Value.Trim() == "保留说明");
            Assert.DoesNotContain(texts, text => text.Value.Trim() == "旧值materialCode");
            Assert.Contains(texts, text => text.Value.Trim() == "0204-002");
        }
    }

    [Fact]
    public async Task OrdinaryDrawingDoesNotUseMaterialCopyReservedCell()
    {
        var (service, source, project, package, path) = Fixture(false, 1, titleBlock: true, reservedCode: "");
        var values = new Dictionary<string, string> { ["materialCode"] = "0204-001" };
        package = package with { PdfTitleBlockSnapshot = new(["materialCode"],
            new Dictionary<Guid, PdfDrawingTitleBlockSnapshot> { [source.DocumentId] = new(source.SourceVersionId, source.Sha256, values, []) }, true) };
        await service.ApplyAsync(package, project, source, path, default);
        Assert.True(service.IsCurrent(path, package, source.SourceVersionId));
        lock (PdfReleasePageEditor.Gate)
            Assert.DoesNotContain(PdfReleasePageEditor.Texts(File.ReadAllBytes(path), 0), text => text.Value.Trim() == "0204-001");
    }

    [Theory]
    [InlineData("保留说明", false, null, "已有内容")]
    [InlineData("", true, null, "无法唯一定位")]
    [InlineData("", false, "客户料号", "客户料号")]
    [InlineData("", false, "图号", "不能使用原图号格")]
    public async Task MaterialCopyBlocksUnsafeReservedCellOrMissingCustomLabel(string content, bool open, string? label, string message)
    {
        var (service, source, project, package, path) = Fixture(false, 1, titleBlock: true, reservedCode: content, openCodeCell: open);
        var snapshot = CopySnapshot(source, CopyFields());
        if (label != null) snapshot = snapshot with { DrawingLabels = new Dictionary<string, string> { ["materialCode"] = label } };
        package = package with { PdfTitleBlockSnapshot = snapshot };
        var original = await File.ReadAllBytesAsync(path);
        var error = await Assert.ThrowsAsync<PdmRuleException>(() => service.ApplyAsync(package, project, source, path, default));
        Assert.Contains(message, error.Message);
        Assert.Equal(original, await File.ReadAllBytesAsync(path));
    }

    [Fact]
    public async Task MaterialCopiesReissuedAcrossPackagesReplacePriorValuesAndKeepOriginal()
    {
        var (service, source, project, package, path) = Fixture(false, 2, titleBlock: true, alreadyReleased: true);
        await service.ApplyAsync(package, project, source, path, default);
        var original = await File.ReadAllBytesAsync(path);
        var first = Path.Combine(root, "首份副本.pdf");
        var second = Path.Combine(root, "第二份副本.pdf");
        File.Copy(path, first);
        var values = CopyFields();
        values["name"] = "导向件";
        values["specification"] = "X-01";
        values["reviewer"] = "审核人甲";
        var labels = new Dictionary<string, string> { ["reviewer"] = "不存在的标签" };
        var copy = package with { Id = Guid.NewGuid(), PdfTitleBlockSnapshot = CopySnapshot(source, values,
            "name", "specification", "reviewer") with { DrawingLabels = labels } };
        await service.ReissueAsync(copy, project, source, first, default);
        var firstBytes = await File.ReadAllBytesAsync(first);
        File.Copy(first, second);
        var revised = new Dictionary<string, string>(values) { ["material"] = "45钢", ["surfaceTreatment"] = "无",
            ["heatTreatment"] = "HRC 52", ["materialCode"] = "0204-003", ["quantity"] = "14" };
        var next = copy with { Id = Guid.NewGuid(), PdfTitleBlockSnapshot = CopySnapshot(source, revised,
            "name", "specification", "reviewer") with { DrawingLabels = labels } };
        await service.ReissueAsync(next, project, source, second, default);
        Assert.Equal(original, await File.ReadAllBytesAsync(path));
        Assert.Equal(firstBytes, await File.ReadAllBytesAsync(first));
        Assert.True(service.IsCurrent(first, copy, source.SourceVersionId));
        Assert.True(service.IsCurrent(second, next, source.SourceVersionId));
        Assert.False(service.IsCurrent(second, next with { PdfTitleBlockSnapshot = copy.PdfTitleBlockSnapshot }, source.SourceVersionId));
        lock (PdfReleasePageEditor.Gate)
        {
            var secondBytes = File.ReadAllBytes(second);
            for (var page = 0; page < 2; page++)
            {
                var texts = PdfReleasePageEditor.Texts(secondBytes, page);
                foreach (var (key, value) in revised.Where(pair => pair.Key != "reviewer"))
                    Assert.Contains(texts, text => text.Value.Trim() == value);
                Assert.DoesNotContain(texts, text => text.Value.Trim() is "SUS304" or "0204-002" or "钝化" or "37");
                Assert.Contains(texts, text => text.Value.Trim() == "旧值reviewer");
                Assert.Equal(PdfReleaseIdentity.Display("NEW-MODEL-123", "B", next.Id), PdfReleasePageEditor.DecodePage(second, page));
            }
        }
    }

    [Theory]
    [InlineData("material")]
    [InlineData("surfaceTreatment")]
    [InlineData("heatTreatment")]
    [InlineData("materialCode")]
    [InlineData("quantity")]
    [InlineData("name")]
    [InlineData("specification")]
    [InlineData("weight")]
    [InlineData("wearPart")]
    public async Task MissingMaterialCopyLabelOnLastPageBlocksEntireFile(string key)
    {
        var (service, source, project, package, path) = Fixture(false, 2, titleBlock: true, missingOnLastPage: key);
        var original = await File.ReadAllBytesAsync(path);
        var values = CopyFields();
        var required = values.ContainsKey(key);
        if (!required) values[key] = "已填写";
        package = package with { PdfTitleBlockSnapshot = CopySnapshot(source, values, required ? [] : [key]) };
        var error = await Assert.ThrowsAsync<PdmRuleException>(() => service.ApplyAsync(package, project, source, path, default));
        Assert.Contains("第2页", error.Message);
        Assert.Contains(PdfTitleBlockFields.Get(key).Name, error.Message);
        Assert.Equal(original, await File.ReadAllBytesAsync(path));
        Assert.Single(Directory.EnumerateFiles(root));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(" ")]
    public async Task MissingFrozenMaterialCopyValueBlocksOutput(string? value)
    {
        var (service, source, project, package, path) = Fixture(false, 1, titleBlock: true);
        var original = await File.ReadAllBytesAsync(path);
        var values = CopyFields();
        if (value is null) values.Remove("material");
        else values["material"] = value;
        package = package with { PdfTitleBlockSnapshot = CopySnapshot(source, values) };
        var error = await Assert.ThrowsAsync<PdmRuleException>(() => service.ApplyAsync(package, project, source, path, default));
        Assert.Contains("材质", error.Message);
        Assert.Equal(original, await File.ReadAllBytesAsync(path));
    }

    [Theory]
    [InlineData("40Cr ", "HRC 28-32", null)]
    [InlineData("40 Cr", "HRC 28-32", "材质")]
    [InlineData("40CR", "HRC 28-32", "材质")]
    [InlineData("45钢", "HRC 28-32", "材质")]
    [InlineData("40Cr ", "HRC28-32", "热处理")]
    public void MaterialCopyReadbackAllowsOnlyOneExtraTrailingSpace(string material, string heatTreatment, string? mismatch)
    {
        var (_, _, _, _, path) = Fixture(false, 1, titleBlock: true, reservedCode: "");
        var expected = CopyFields();
        expected["material"] = "40Cr";
        expected["heatTreatment"] = "HRC 28-32";
        var actual = new Dictionary<string, string>(expected) { ["material"] = material, ["heatTreatment"] = heatTreatment };
        var outputPath = Path.Combine(root, "回读.pdf");
        lock (PdfReleasePageEditor.Gate)
        {
            PdfReleasePageEditor.FillTitleBlock(path, outputPath, actual, strictMaterialCopy: true);
            // 直接核对 PDFium 读出的字串，避免测试数据中的尾空格被绘制或读取环节裁掉。
            var texts = PdfReleasePageEditor.Texts(File.ReadAllBytes(outputPath), 0);
            Assert.Contains(texts, text => text.Value == material);
            Assert.Contains(texts, text => text.Value == heatTreatment);
            void Verify() => PdfReleasePageEditor.VerifyMaterialCopy(outputPath, expected, null);
            if (mismatch is null) Verify();
            else
            {
                var error = Assert.Throws<PdmRuleException>(Verify);
                Assert.Contains($"“{mismatch}”与冻结物料不一致", error.Message);
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MaterialCopyChecksActualCellEvenWhenFingerprintMatches(bool reserved)
    {
        var (service, source, project, package, path) = Fixture(false, 2, titleBlock: true, reservedCode: reserved ? "" : null);
        package = package with { PdfTitleBlockSnapshot = CopySnapshot(source, CopyFields()) };
        await service.ApplyAsync(package, project, source, path, default);
        lock (PdfReleasePageEditor.Gate)
        {
            using var pdf = PdfReader.Open(path, PdfDocumentOpenMode.Modify);
            var page = pdf.Pages[1];
            var fieldIndex = PdfTitleBlockFields.All.ToList().FindIndex(field => field.Key == "material");
            using (var graphics = XGraphics.FromPdfPage(page, XGraphicsPdfPageOptions.Append))
                graphics.DrawString("残留", new XFont("UPLM-YaHei", 5.5), XBrushes.Blue,
                    reserved ? 618 : 680 + fieldIndex / 7 * 175, page.Height.Point - (reserved ? 138 : 15 + (6 - fieldIndex % 7) * 14));
            pdf.Save(path);
        }
        Assert.True(service.IsStamped(path, package.Id, source.SourceVersionId));
        Assert.False(service.IsCurrent(path, package, source.SourceVersionId));
        var before = await File.ReadAllBytesAsync(path);
        var error = await Assert.ThrowsAsync<PdmRuleException>(() => service.ApplyAsync(package, project, source, path, default));
        Assert.Contains("第2页", error.Message);
        Assert.Contains(reserved ? "物料编码" : "材质", error.Message);
        Assert.Equal(before, await File.ReadAllBytesAsync(path));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MaterialCopyPublicationRequiresRealPdfAndVerifiesExistingDirectoryOnRetry(bool missingLabel)
    {
        var repository = DispatchProxy.Create<IPdmRepository, FrozenRepository>();
        var data = (FrozenRepository)(object)repository;
        var (stamp, source, project, package, originalPath) = Fixture(false, 2, titleBlock: true, alreadyReleased: true,
            missingOnLastPage: missingLabel ? "heatTreatment" : null, repository: repository);
        var workId = Guid.NewGuid();
        // 原件经过增补时，选定的原件交付包可能与首次生成正式版本的包不同。
        data.Version = data.Version with { SourceVersionId = workId, ReleasePackageId = Guid.NewGuid() };
        var previous = package with { VersionBindings = [package.VersionBindings!.Single() with { VersionId = workId }] };
        await stamp.ApplyAsync(previous, project, source, originalPath, default);
        var originalBytes = await File.ReadAllBytesAsync(originalPath);
        var hash = Convert.ToHexString(SHA256.HashData(originalBytes));
        var preview = new DocumentPreviewArtifact(DocumentPreviewFormat.Pdf, "missing-vault-file.pdf", originalBytes.Length, hash, source.Sha256);
        var previousTarget = ReleaseDeliveryFiles.PreviewPath(previous.PublishedPath!, preview);
        Directory.CreateDirectory(Path.GetDirectoryName(previousTarget)!);
        File.Copy(originalPath, previousTarget);
        data.Previous = previous with { PdfDeliveryArtifacts = new Dictionary<Guid, DocumentPreviewArtifact> { [source.DocumentId] = preview } };

        var item = package.NonStandardBomSnapshot.Single();
        var copy = item with { Id = Guid.NewGuid(), CopiedFromBomItemId = item.Id, CopiedFromReleasePackageId = package.Id,
            DrawingNumber = "0204-002", Material = "SUS304", SurfaceTreatment = "钝化", HeatTreatment = "无", Quantity = 37 };
        var values = CopyFields();
        var drawing = new PdfDrawingTitleBlockSnapshot(source.SourceVersionId, source.Sha256, values, [copy.Id]) { StrictMaterialCopy = true };
        var batch = package with
        {
            Id = Guid.NewGuid(), Number = "RP-COPY", Scope = ReleaseScope.NonStandardSupplement,
            State = ReleasePackageState.Publishing, PublishedPath = null,
            NonStandardBomSnapshot = [item, copy], NonStandardBomVersionId = Guid.NewGuid(), SelectedBomItemIds = [copy.Id],
            VersionBindings = [package.VersionBindings!.Single() with { RequiresPromotion = false, DrawingModelDocumentId = item.SourceDocumentId }],
            PdfTitleBlockSnapshot = new([], new Dictionary<Guid, PdfDrawingTitleBlockSnapshot> { [source.DocumentId] = drawing }, true)
        };
        var publisher = new AtomicReleasePackagePublisher(TimeProvider.System, new NoCadConverter(), repository, stamp);
        await publisher.PrepareAsync(batch, project, default);
        await Assert.ThrowsAsync<PdmConflictException>(() => publisher.PublishAsync(batch, project, [], default));
        await Assert.ThrowsAsync<PdmConflictException>(() => publisher.PublishAsync(batch, project, [source with { AlreadyReleased = false }], default));
        var directory = Path.Combine(project.ReleaseLocation, batch.Number);
        Assert.False(Directory.Exists(directory));
        if (missingLabel)
        {
            var error = await Assert.ThrowsAsync<ReleaseConversionPendingException>(() => publisher.PublishAsync(batch, project, [source], default));
            Assert.Contains("热处理", error.InnerException!.Message);
            Assert.False(Directory.Exists(directory));
            Assert.Equal(originalBytes, await File.ReadAllBytesAsync(previousTarget));
            return;
        }
        var timer = System.Diagnostics.Stopwatch.StartNew();
        var publication = await publisher.PublishAsync(batch, project, [source], default);
        var delivery = timer.Elapsed;
        var delivered = Assert.Single(publication.Previews).Value;
        var target = ReleaseDeliveryFiles.PreviewPath(directory, delivered);
        Assert.EndsWith("_0204-002.pdf", target);
        Assert.True(stamp.IsCurrent(target, batch, source.SourceVersionId));
        Assert.Equal(originalBytes, await File.ReadAllBytesAsync(previousTarget));
        Assert.Null(data.Version.Preview);
        timer.Restart();
        var restored = await publisher.PublishAsync(batch, project, [source], default);
        output.WriteLine($"两页模拟 PDF，原件 {originalBytes.Length} 字节，副本 {delivered.FileLength} 字节，发布 {delivery.TotalMilliseconds:F1} 毫秒，已有目录恢复校验 {timer.Elapsed.TotalMilliseconds:F1} 毫秒。");
        Assert.Equal(delivered, Assert.Single(restored.Previews).Value);
        // 原目录与校验清单虽完整，碰到已变化的图签快照也不能恢复为成功。
        values["material"] = "铝合金";
        await Assert.ThrowsAsync<PdmConflictException>(() => publisher.PublishAsync(batch, project, [source], default));
        values["material"] = "SUS304";
        var manifestPath = Path.Combine(directory, "manifest.json");
        var manifest = System.Text.Json.Nodes.JsonNode.Parse(await File.ReadAllTextAsync(manifestPath))!;
        manifest["files"] = new System.Text.Json.Nodes.JsonArray();
        await File.WriteAllTextAsync(manifestPath, manifest.ToJsonString());
        await ReleaseDeliveryFiles.WriteChecksumsAsync(directory, default);
        var missing = await Assert.ThrowsAsync<PdmConflictException>(() => publisher.PublishAsync(batch, project, [source], default));
        Assert.Contains("清单", missing.Message);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LinkedMaterialCopyRevisionChecksBothPagesAndKeepsSeparateProductionFiles(bool omitRevision)
    {
        var repo = DispatchProxy.Create<IPdmRepository, FrozenRepository>();
        var (stamp, source, project, package, path) = Fixture(false, 2, titleBlock: true, reservedCode: "",
            missingOnLastPage: omitRevision ? "revision" : null, repository: repo);
        var original = package.NonStandardBomSnapshot.Single() with { SurfaceTreatment = "发黑", HeatTreatment = "调质" };
        var copy = original with
        {
            Id = Guid.NewGuid(), DrawingNumber = "0204-002", CopiedFromBomItemId = original.Id,
            CopiedFromReleasePackageId = Guid.NewGuid(), Material = "SUS304", SurfaceTreatment = "钝化", HeatTreatment = "无"
        };
        var copyKey = MaterialCopyDelivery.VariantId(source.DocumentId, copy.Id);
        var main = new Dictionary<string, string>
        {
            ["materialCode"] = original.DrawingNumber, ["quantity"] = "1", ["revision"] = "B",
            ["material"] = original.Material!, ["surfaceTreatment"] = original.SurfaceTreatment!, ["heatTreatment"] = original.HeatTreatment!
        };
        var other = CopyFields();
        other["revision"] = "B";
        other["quantity"] = "0";
        var drawings = new Dictionary<Guid, PdfDrawingTitleBlockSnapshot>
        {
            [source.DocumentId] = new(source.SourceVersionId, source.Sha256, main, [original.Id]) { LinkedOriginal = true },
            [copyKey] = new(source.SourceVersionId, source.Sha256, other, [copy.Id])
                { DrawingDocumentId = source.DocumentId, StrictMaterialCopy = true }
        };
        package = package with
        {
            Scope = ReleaseScope.NonStandardSupplement, State = ReleasePackageState.Publishing,
            NonStandardBomSnapshot = [original, copy], NonStandardBomVersionId = Guid.NewGuid(), SelectedBomItemIds = [original.Id, copy.Id],
            VersionBindings = [package.VersionBindings!.Single() with { RequiresPromotion = true, DrawingModelDocumentId = original.SourceDocumentId }],
            PdfTitleBlockSnapshot = new([], drawings, true)
        };
        ReleasePreviewService.RequireMaterialCopySources(package, [source]);
        var raw = await File.ReadAllBytesAsync(path);
        if (omitRevision)
        {
            var error = await Assert.ThrowsAsync<PdmRuleException>(() => stamp.ApplyAsync(package, project, source, path, default));
            Assert.Contains("版本", error.Message);
            Assert.Equal(raw, await File.ReadAllBytesAsync(path));
            return;
        }
        await stamp.ApplyAsync(package, project, source, path, default);
        var before = await File.ReadAllBytesAsync(path);
        var primary = new DocumentPreviewArtifact(DocumentPreviewFormat.Pdf, Path.GetFileName(path), before.Length,
            Convert.ToHexString(SHA256.HashData(before)), source.Sha256);
        var files = new Dictionary<Guid, DocumentPreviewArtifact> { [source.DocumentId] = primary };
        var service = new ReleasePreviewService(repo, new NoCadConverter(), TimeProvider.System, pdfReleaseStamp: stamp);
        await service.AddLinkedPdfsAsync(package, project, [source], files, root, default);
        var target = ReleaseDeliveryFiles.PreviewPath(root, files[copyKey]);
        var projection = MaterialCopyDelivery.ForDelivery(package, copyKey);
        Assert.NotEqual(primary.Sha256, files[copyKey].Sha256);
        Assert.True(stamp.IsCurrent(target, projection, source.SourceVersionId));
        Assert.False(stamp.IsCurrent(path, projection, source.SourceVersionId));
        Assert.False(stamp.IsCurrent(target, package, source.SourceVersionId));
        Assert.Equal(before, await File.ReadAllBytesAsync(path));
        lock (PdfReleasePageEditor.Gate)
            for (var page = 0; page < 2; page++)
            {
                Assert.Equal(PdfReleaseIdentity.Display("NEW-MODEL-123", "B", package.Id), PdfReleasePageEditor.DecodePage(path, page));
                Assert.Equal(PdfReleaseIdentity.Display("NEW-MODEL-123", "B", package.Id, copyKey), PdfReleasePageEditor.DecodePage(target, page));
            }
        var saved = new Dictionary<Guid, DocumentPreviewArtifact>();
        MaterialCopyDelivery.AttachVariants(package, files, saved);
        Assert.Equal(files[copyKey], saved[copyKey]);
        files[copyKey] = primary;
        Assert.Throws<PdmConflictException>(() => MaterialCopyDelivery.AttachVariants(package, files, saved));
        files.Remove(copyKey);
        Assert.Throws<PdmConflictException>(() => MaterialCopyDelivery.AttachVariants(package, files, saved));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task SameRevisionCopies_PublishIndependentPdfsAndCheckEveryFileOnRetry(bool includeOriginal, bool missingRevision)
    {
        var repo = DispatchProxy.Create<IPdmRepository, FrozenRepository>();
        var data = (FrozenRepository)(object)repo;
        var (stamp, source, project, previous, originalPath) = Fixture(false, 2, titleBlock: true, alreadyReleased: true,
            reservedCode: "", missingOnLastPage: missingRevision ? "revision" : null, repository: repo);
        data.Version = data.Version with { ReleasePackageId = previous.Id };
        data.Drawing = new(source.DocumentId, project.Id, source.DrawingNumber, "零件", source.FileName, DocumentKind.Drawing,
            DocumentLifecycleState.Released, data.Version.Revision, null, data.Version.CreatedAt);
        await stamp.ApplyAsync(previous, project, source, originalPath, default);
        var before = await File.ReadAllBytesAsync(originalPath);
        var originPdf = new DocumentPreviewArtifact(DocumentPreviewFormat.Pdf, Path.GetFileName(originalPath),
            before.Length, Convert.ToHexString(SHA256.HashData(before)), source.Sha256);
        data.Version = data.Version with { Preview = originPdf };
        data.Previous = previous with { PdfDeliveryArtifacts = new Dictionary<Guid, DocumentPreviewArtifact> { [source.DocumentId] = originPdf } };
        var main = previous.NonStandardBomSnapshot.Single() with { Quantity = includeOriginal ? 3 : 1, SurfaceTreatment = "发黑", HeatTreatment = "调质" };
        var one = main with
        {
            Id = Guid.NewGuid(), Sequence = 3, Quantity = 4, DrawingNumber = "0204-002", Material = "SUS304",
            SurfaceTreatment = "钝化", HeatTreatment = "无", CopiedFromBomItemId = main.Id, CopiedFromReleasePackageId = previous.Id
        };
        var two = one with { Id = Guid.NewGuid(), Sequence = 2, Quantity = 7, DrawingNumber = "0204-003", Material = "40Cr", HeatTreatment = "淬火" };
        var batch = previous with
        {
            Id = Guid.NewGuid(), Number = "RP-SAME", Scope = ReleaseScope.NonStandardSupplement, State = ReleasePackageState.Publishing,
            CreatedAt = previous.CreatedAt.AddDays(1), PublishedAt = previous.PublishedAt!.Value.AddDays(1), PublishedPath = null,
            NonStandardBomSnapshot = [main, one, two], NonStandardBomVersionId = Guid.NewGuid(),
            SelectedBomItemIds = includeOriginal ? [two.Id, main.Id, one.Id] : [two.Id, one.Id],
            VersionBindings = [previous.VersionBindings!.Single() with { RequiresPromotion = false, DrawingModelDocumentId = main.SourceDocumentId }]
        };
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var snapshot = await PdfTitleBlockSnapshotBuilder.BuildAsync(repo, batch, project, new(project.VaultLocation, project.ReleaseLocation), default);
        batch = batch with { PdfTitleBlockSnapshot = snapshot };
        snapshot = PdfTitleBlockSnapshotBuilder.FreezeQuantities(batch, [previous]);
        batch = batch with { PdfTitleBlockSnapshot = snapshot };
        var freeze = sw.ElapsedMilliseconds;
        Assert.Equal(includeOriginal ? 3 : 2, snapshot.Drawings.Count);
        Assert.Throws<PdmConflictException>(() => ReleasePreviewService.RequireMaterialCopySources(batch,
            [source with { ExpectedFormalRevision = "A" }]));
        Assert.Throws<PdmConflictException>(() => ReleasePreviewService.RequireMaterialCopySources(batch,
            [source with { SourceVersionId = Guid.NewGuid() }]));
        var publisher = new AtomicReleasePackagePublisher(TimeProvider.System, new NoCadConverter(), repo, stamp);
        await publisher.PrepareAsync(batch, project, default);
        var publication = await publisher.PublishAsync(batch, project, [source], default);
        var publish = sw.ElapsedMilliseconds - freeze;
        var directory = Path.Combine(project.ReleaseLocation, batch.Number);
        var keys = MaterialCopyDelivery.DeliveryIds(batch, source.DocumentId).ToArray();
        Assert.Equal(snapshot.Drawings.Count, keys.Length);
        Assert.Equal(keys.Order(), publication.Previews.Keys.Order());
        Assert.Equal(keys.Length, publication.Previews.Values.Select(p => p.Sha256).Distinct().Count());
        var manifestFiles = await ReleaseDeliveryFiles.ManifestFilesAsync(directory, default);
        foreach (var item in batch.NonStandardBomSnapshot.Where(item => batch.SelectedBomItemIds.Contains(item.Id)))
        {
            var mainDelivery = item == (includeOriginal ? main : one);
            var key = mainDelivery ? source.DocumentId : MaterialCopyDelivery.VariantId(source.DocumentId, item.Id);
            var drawing = snapshot.Drawings[key];
            Assert.Equal(item.Id, Assert.Single(drawing.SourceBomItemIds));
            Assert.Equal(item.DrawingNumber, drawing.Values["materialCode"]);
            Assert.Equal("B", drawing.Values["revision"]);
            Assert.Equal(item == main ? "2" : item == one ? "4" : "7", drawing.Values["quantity"]);
            var file = publication.Previews[key];
            var path = ReleaseDeliveryFiles.PreviewPath(directory, file);
            Assert.Contains(path, manifestFiles);
            if (item != main) Assert.EndsWith("_" + item.DrawingNumber + ".pdf", path);
            var projected = MaterialCopyDelivery.ForDelivery(batch, key);
            Assert.Equal(item.Id, Assert.Single(projected.SelectedBomItemIds));
            Assert.True(stamp.IsCurrent(path, projected, source.SourceVersionId));
            var expected = mainDelivery ? PdfReleaseIdentity.Display(item.Specification!, "B", batch.Id)
                : PdfReleaseIdentity.Display(item.Specification!, "B", batch.Id, key);
            lock (PdfReleasePageEditor.Gate)
                for (var page = 0; page < 2; page++)
                    Assert.Equal(expected, PdfReleasePageEditor.DecodePage(path, page));
        }
        Assert.Equal(before, await File.ReadAllBytesAsync(originalPath));
        if (missingRevision)
            await Assert.ThrowsAsync<PdmConflictException>(() => publisher.PublishAsync(batch with
            {
                PdfTitleBlockSnapshot = snapshot with { EnabledFields = ["revision"] }
            }, project, [source], default));
        sw.Restart();
        var restored = await publisher.PublishAsync(batch, project, [source], default);
        Assert.Equal(publication.Previews.OrderBy(p => p.Key), restored.Previews.OrderBy(p => p.Key));
        output.WriteLine($"同版 {keys.Length} 份双页 PDF，原图 {before.Length} 字节，交付 {publication.Previews.Values.Sum(p => p.FileLength)} 字节，冻结 {freeze} ms，准备及发布 {publish} ms，重试 {sw.ElapsedMilliseconds} ms。");
        data.PublishedProject = project;
        data.Batch = batch with { State = ReleasePackageState.Published, PublishedPath = directory, PdfDeliveryArtifacts = publication.Previews };
        data.Sources = [source];
        var previews = new ReleasePreviewService(repo, new NoCadConverter(), TimeProvider.System, pdfReleaseStamp: stamp);
        Assert.True(Assert.Single(await previews.ListItemsAsync(batch.Id, default)).Succeeded);
        var files = new InMemoryProjectFileRepository(TimeProvider.System);
        var archive = new ReleaseDeliveryArchiveService(repo, files, TimeProvider.System);
        Assert.True(await archive.ArchiveAsync(batch.Id, "admin", default) >= keys.Length);
        Assert.Equal(0, await archive.ArchiveAsync(batch.Id, "admin", default));
        var archived = await files.ListAsync(project.Id, data.Folders["mechanical.release"].Id, false, default);
        foreach (var preview in publication.Previews.Values)
        {
            var file = Assert.Single(archived, item => item.FileName == Path.GetFileName(preview.StorageRelativePath));
            var fileVersion = Assert.Single(await files.ListVersionsAsync(file.Id, default));
            Assert.True(await ReleaseDeliveryFiles.MatchesAsync(Path.Combine(fileVersion.StorageRoot, fileVersion.StorageRelativePath),
                preview.FileLength, preview.Sha256, default));
        }
        var damaged = ReleaseDeliveryFiles.PreviewPath(directory, publication.Previews[MaterialCopyDelivery.VariantId(source.DocumentId, two.Id)]);
        File.Copy(ReleaseDeliveryFiles.PreviewPath(directory, publication.Previews[source.DocumentId]), damaged, true);
        Assert.False(Assert.Single(await previews.ListItemsAsync(batch.Id, default)).Succeeded);
        await ReleaseDeliveryFiles.WriteChecksumsAsync(directory, default);
        await Assert.ThrowsAsync<PdmConflictException>(() => publisher.PublishAsync(batch, project, [source], default));
    }

    private sealed class NoCadConverter : IServerPreviewConverter
    {
        public Task<IReadOnlyDictionary<Guid, DocumentPreviewArtifact>> GenerateAsync(ReleasePackage package, Project project,
            IReadOnlyList<ReleasePreviewSource> sources, string stagingDirectory, CancellationToken ct)
            => throw new InvalidOperationException("复用正式图纸不能调用原图转换。");
    }

    private (PdfReleaseStampProcessor Service, ReleasePreviewSource Source, Project Project, ReleasePackage Package, string Path)
        Fixture(bool legacy, int pages, bool logo = true, bool cadOnly = false, string? legacyCode = null, string? frozenCode = null, bool legacyNote = true, bool offsetRequirements = false, bool crowdedRequirements = false, bool titleBlock = false, bool alreadyReleased = false, IReadOnlyDictionary<string, string>? drawingLabels = null, bool split = false, string? missingOnLastPage = null, IPdmRepository? repository = null,
            string? reservedCode = null, bool explicitCode = false, bool openCodeCell = false, bool joinedMaterial = false)
    {
        Directory.CreateDirectory(root);
        var drawingId = Guid.NewGuid(); var modelId = Guid.NewGuid(); var sourceId = Guid.NewGuid();
        var model = new DocumentReferenceNode(Guid.NewGuid(), modelId, "D/M", "M.SLDPRT", "模型", DocumentKind.Part,
            "", 1, ReferenceNodeStatus.Normal, RevisionLabel.InitialWork(), null, []);
        var drawing = model with { DocumentId = drawingId, Kind = DocumentKind.Drawing, Children = [model] };
        var sha = new string('A', 64);
        var properties = new Dictionary<string, string?> { ["型号"] = "OLD-MODEL" };
        if (cadOnly) { properties["UPLM_QR_CONTENT"] = "OLD-MODEL"; properties["UPLM_QR_RULE_VERSION"] = "1"; }
        if (frozenCode is not null) properties["全局/UPLM_QR_CONTENT"] = frozenCode;
        var version = new DocumentVersion(sourceId, drawingId, new('A', 1, false), DocumentVersionStatus.Work, "frozen.SLDDRW", 10, sha,
            "admin", DateTimeOffset.UtcNow, "", properties, drawing, [], [], null, null, null, null);
        if (alreadyReleased) version = version with { Status = DocumentVersionStatus.Released, Revision = RevisionLabel.Released('B') };
        repository ??= DispatchProxy.Create<IPdmRepository, FrozenRepository>();
        ((FrozenRepository)(object)repository).Version = version;
        var source = new ReleasePreviewSource(drawingId, sourceId, "OLD-MODEL", "frozen.SLDDRW", DocumentKind.Drawing,
            version.StorageRelativePath, 10, sha, sha, "B", alreadyReleased);
        var project = new Project(Guid.NewGuid(), "P700016-1", "测试", "admin", root, root, true);
        var bom = new BomItem(Guid.NewGuid(), project.Id, BomKind.NonStandard, 1, "0204-001", "零件", 1, "个", "钢",
            "NEW-MODEL-123", "B", true) { SourceDocumentId = modelId };
        var time = new DateTimeOffset(2026, 10, 20, 10, 8, 50, TimeSpan.FromHours(8));
        var package = new ReleasePackage(Guid.NewGuid(), project.Id, "RP-PDF", ReleasePackageState.Published,
            null, "", "", [], time, time, root)
        {
            Scope = ReleaseScope.NonStandardWithDrawing, NonStandardBomSnapshot = [bom],
            VersionBindings = [new(drawingId, sourceId, "A-W1", sha, true)]
        };
        var path = System.IO.Path.Combine(root, Guid.NewGuid().ToString("N") + ".pdf");
        lock (PdfReleasePageEditor.Gate)
        {
            GlobalFontSettings.FontResolver ??= new PdfReleaseFontResolver();
            using var pdf = new PdfDocument();
            for (var i = 0; i < pages; i++)
            {
                var page = pdf.AddPage(); page.Width = XUnit.FromPoint(1190.55); page.Height = XUnit.FromPoint(833.386);
                using var graphics = XGraphics.FromPdfPage(page);
                var font = new XFont("UPLM-YaHei", 8, XFontStyleEx.Regular);
                const double h = 833.386;
                if (logo)
                {
                    graphics.DrawRectangle(XPens.Black, 959.5, h - 152.4, 203.4, 40);
                    graphics.DrawString("UPTON Automation Systems (Kunshan) Co., Ltd.", new XFont("UPLM-YaHei", 5.3), XBrushes.Black, 965, h - 120);
                }
                foreach (var (text, y) in new[] { ("技术要求：", 212d), ("1.去毛刺、锐角倒钝；", 197d),
                    ("2.表面不允许有划痕、擦伤等缺陷；", 182d), ("3.所有尺寸除有特殊说明外，均为最终尺寸；", 167d) })
                {
                    if (split && text.StartsWith("3."))
                    {
                        graphics.DrawString("3.", font, XBrushes.Black, 873, h - y);
                        graphics.DrawString(text[2..], font, XBrushes.Black, 882, h - y);
                    }
                    else graphics.DrawString(text, font, XBrushes.Black, offsetRequirements ? 873 : 966, h - y);
                }
                if (crowdedRequirements) graphics.DrawString("保留的尺寸说明", font, XBrushes.Black, 873, h - 265);
                if (titleBlock)
                {
                    for (var fieldIndex = 0; fieldIndex < PdfTitleBlockFields.All.Count; fieldIndex++)
                    {
                        var field = PdfTitleBlockFields.All[fieldIndex];
                        if (reservedCode is not null && (field.Key is "designer" or "material" || field.Key == "materialCode" && !explicitCode)) continue;
                        var left = 600 + fieldIndex / 7 * 175;
                        var bottom = 9 + (6 - fieldIndex % 7) * 14;
                        graphics.DrawRectangle(XPens.Black, left, h - bottom - 14, 77, 14);
                        graphics.DrawRectangle(XPens.Black, left + 77, h - bottom - 14, 95, 14);
                        if (joinedMaterial && field.Key == "material")
                        {
                            var materialFont = new XFont("UPLM-YaHei", 6);
                            var label = field.Labels[0];
                            var minimum = 78 + graphics.MeasureString("O", materialFont).Width;
                            while (graphics.MeasureString(label + "O", materialFont).Width < minimum) label += " ";
                            graphics.DrawString(label + "OLD-6061", materialFont, XBrushes.Black, left + 3, h - bottom - 6);
                            continue;
                        }
                        if (i < pages - 1 || field.Key != missingOnLastPage)
                            graphics.DrawString(drawingLabels?.GetValueOrDefault(field.Key) ?? field.Labels[0], new XFont("UPLM-YaHei", 6), XBrushes.Black, left + 3, h - bottom - 6);
                        graphics.DrawString("旧值" + field.Key, new XFont("UPLM-YaHei", 5.5), XBrushes.Blue, left + 80, h - bottom - 6);
                    }
                    if (reservedCode is not null)
                    {
                        var dx = i * 10;
                        foreach (var x in new[] { 600.9, 691.7, 738.5, 779.5, 825.6, 872.4, 940.5 }.Skip(openCodeCell ? 1 : 0))
                            graphics.DrawLine(XPens.Black, x + dx, h - 152.4, x + dx, h - 130.8);
                        foreach (var y in new[] { 130.8, 152.4 })
                            graphics.DrawLine(XPens.Black, 600.9 + dx, h - y, 940.5 + dx, h - y);
                        if (reservedCode.Length != 0) graphics.DrawString(reservedCode, font, XBrushes.Black, 610 + dx, h - 138);
                        graphics.DrawString("设计", font, XBrushes.Black, 706 + dx, h - 138);
                        graphics.DrawString("图号", font, XBrushes.Black, 744 + dx, h - 138);
                        graphics.DrawString("OLD-1234", font, XBrushes.Black, 783 + dx, h - 138);
                        graphics.DrawString("材质", font, XBrushes.Black, 838 + dx, h - 138);
                        graphics.DrawString("旧值material", font, XBrushes.Black, 885 + dx, h - 138);
                    }
                }
                if (legacy)
                {
                    using var code = QRCodeGenerator.GenerateQrCode(legacyCode ?? "OLD-MODEL", QRCodeGenerator.ECCLevel.M);
                    using var bitmap = new BitmapByteQRCode(code);
                    using var stream = new MemoryStream(bitmap.GetGraphic(4));
                    using var image = XImage.FromStream(stream);
                    graphics.DrawImage(image, 1119, h - 198, 57, 57);
                    if (!cadOnly && legacyNote) graphics.DrawString("型号 OLD-MODEL · 正式版次 A", font, XBrushes.Blue, 1035, h - 193);
                }
            }
            pdf.Save(path);
        }
        return (new(repository, NullLogger<PdfReleaseStampProcessor>.Instance), source, project, package, path);
    }

    public class FrozenRepository : DispatchProxy
    {
        public DocumentVersion Version = null!;
        public ReleasePackage? Previous;
        public PdmDocument? Drawing;
        public Project? PublishedProject;
        public ReleasePackage? Batch;
        public IReadOnlyList<ReleasePreviewSource>? Sources;
        public Dictionary<string, ProjectFolder> Folders = [];
        private ProjectFolder GetFolder(string key)
        {
            if (!Folders.TryGetValue(key, out var folder))
                Folders[key] = folder = new(Guid.NewGuid(), PublishedProject!.Id, null, null, key, key, key, ProjectFolderPurpose.Release, 0, true, true);
            return folder;
        }
        protected override object? Invoke(MethodInfo? method, object?[]? args) => method!.Name switch
        {
            nameof(IPdmRepository.FindDocumentAsync) when Drawing is not null => Task.FromResult<PdmDocument?>(Drawing),
            nameof(IPdmRepository.ListDocumentVersionsAsync) when Drawing is not null => Task.FromResult<IReadOnlyList<DocumentVersion>>([Version]),
            nameof(IPdmRepository.ListNativeReferenceIndexesAsync) when Drawing is not null => Task.FromResult<IReadOnlyList<DocumentReferenceNode>>([]),
            nameof(IPdmRepository.FindDocumentVersionAsync) => Task.FromResult<DocumentVersion?>(Version),
            nameof(IPdmRepository.FindProjectAsync) => Task.FromResult(PublishedProject),
            nameof(IPdmRepository.FindProjectFolderByKeyAsync) when PublishedProject is not null => Task.FromResult<ProjectFolder?>(GetFolder((string)args![1]!)),
            nameof(IPdmRepository.ListReleasePreviewSourcesAsync) when Sources is not null => Task.FromResult(Sources),
            nameof(IPdmRepository.FindReleasePackageAsync) when Batch?.Id == (Guid)args![0]! => Task.FromResult(Batch),
            nameof(IPdmRepository.GetOrganizationDirectoryAsync) => Task.FromResult(new OrganizationDirectory([], [], [], [], [])),
            nameof(IPdmRepository.FindReleasePackageAsync) when Previous?.Id == (Guid)args![0]! => Task.FromResult(Previous),
            nameof(IPdmRepository.ListReleasePackagesAsync) => Task.FromResult<IReadOnlyList<ReleasePackage>>([]),
            _ => throw new InvalidOperationException("不应读取当前型号或当前结构：" + method.Name)
        };
    }

    public void Dispose() { if (Directory.Exists(root)) Directory.Delete(root, true); }
}
