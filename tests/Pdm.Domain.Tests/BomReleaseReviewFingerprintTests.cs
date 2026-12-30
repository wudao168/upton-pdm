using System.Security.Cryptography;
using System.Text.Json;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Domain.Tests;

public sealed class BomReleaseReviewFingerprintTests
{
    private static string Original(BomItem item, IReadOnlyDictionary<Guid, Guid> versions) => Convert.ToHexString(
        SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            item.Id, item.Kind, item.DrawingNumber, item.Name, item.Quantity, item.Unit,
            item.Material, item.Specification, item.Revision, item.Remark, item.Brand,
            item.SurfaceTreatment, item.HeatTreatment, item.Weight, item.IsWearPart, item.ImpactStage,
            item.SourceDocumentId, item.SourceConfiguration, item.SourceInstancePath,
            item.ParentDrawingNumber, Versions = versions.OrderBy(pair => pair.Key).ToArray()
        })));

    [Fact]
    public void BatchMatchesEachIndependentRowAndDoesNotReuseChangedDrawingVersions()
    {
        var model = Guid.NewGuid();
        var manual = new BomItem(Guid.NewGuid(), Guid.NewGuid(), BomKind.Standard, 1, "T1", "测试", 1.000m, "001", null, null, "W1", true)
        {
            IsWearPart = true, Brand = "品牌", SourceInstancePath = "A/01", Remark = "中文 \"\\\r\n<>+&"
        };
        var row = manual with { Id = Guid.NewGuid(), SourceDocumentId = model, SourceConfiguration = "配置1" };
        var versions = new Dictionary<Guid, Guid>();
        var source = new Dictionary<Guid, Dictionary<Guid, Guid>> { [model] = versions };
        using var empty = new BomReleaseReview.Batch(source);
        var without = empty.Token(row);
        Assert.Equal(Original(row, versions), without);
        versions[model] = Guid.NewGuid();
        using var single = new BomReleaseReview.Batch(source);
        Assert.Equal(Original(row, versions), single.Token(row));
        var drawing = Guid.NewGuid();
        versions[drawing] = Guid.NewGuid();
        var second = row with { Id = Guid.NewGuid(), SourceInstancePath = "A/02" };
        using var pair = new BomReleaseReview.Batch(source);
        Assert.Equal(Original(manual, new Dictionary<Guid, Guid>()), pair.Token(manual));
        Assert.Equal(Original(row, versions), pair.Token(row));
        Assert.Equal(BomReleaseReview.Token(second, versions), pair.Token(second));
        Assert.NotEqual(pair.Token(row), pair.Token(second));
        var previous = pair.Token(row);
        versions[drawing] = Guid.NewGuid();
        using var current = new BomReleaseReview.Batch(source);
        Assert.NotEqual(previous, current.Token(row));
        Assert.Equal(Original(row, versions), current.Token(row));
        Assert.Equal(previous, pair.Token(row));
        Assert.Equal(without, empty.Token(row));
    }

    [Fact]
    public async Task SingleRowReviewMapKeepsTheJsonContractAndSummaryContainsBothTokens()
    {
        var row = new BomItem(Guid.NewGuid(), Guid.NewGuid(), BomKind.Electrical,
            1, "P1", "端子", 1, "001", null, null, "W1", true) { Remark = "备注" };
        var second = row with { Id = Guid.NewGuid(), Sequence = 2 };
        var result = await BomReleaseReviewReader.AttachAsync(null!, row.ProjectId, [row, second],
            new Dictionary<Guid, BomReleaseConfirmation>(), default);

        var tokens = result[0].ReleaseReviewTokens!;
        var expected = result[0].ReleaseReviewToken!;
        Assert.Equal(expected, tokens[row.Id]);
        Assert.Equal(row.Id, Assert.Single(tokens.Keys));
        Assert.Equal(expected, Assert.Single(tokens.Values));
        Assert.False(tokens.TryGetValue(second.Id, out _));
        Assert.Throws<KeyNotFoundException>(() => tokens[second.Id]);
        Assert.Equal(JsonSerializer.Serialize(new Dictionary<Guid, string> { [row.Id] = expected }),
            JsonSerializer.Serialize(tokens));
        var summary = Assert.Single(BomSummaryProjection.Group(result));
        Assert.Equal(2, summary.ReleaseReviewTokens!.Count);
        Assert.Equal(expected, summary.ReleaseReviewTokens[row.Id]);
        Assert.Equal(result[1].ReleaseReviewToken, summary.ReleaseReviewTokens[second.Id]);
    }
}
