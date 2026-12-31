using System.Text.Json;
using Upton.Pdm.SolidWorks;
using Xunit;

namespace Upton.Pdm.Tests;

public sealed class ArchiveMainDrawingReviewTests
{
    private readonly Guid projectId = Guid.NewGuid();
    private readonly Guid documentId = Guid.NewGuid();

    private ArchiveMainDrawingReview Review(string name = "主装配", string file = "A.00.SLDASM")
    {
        var review = ArchiveMainDrawingReview.ForSource(file, "默认", documentId, name)
            .ForProject(projectId, "测漏机", ["0012"]);
        review.DocumentLoaded = true;
        review.MaterialName = "测漏机";
        review.DrawingNumber = "";
        review.Model = "0012.00";
        return review;
    }

    [Theory]
    [InlineData("A.00.SLDASM")]
    [InlineData("A.00.SLDPRT")]
    [InlineData("A.00.SLDDRW")]
    public void RecheckingUsesTheRegisteredNameEvenWhenItDiffersFromTheFileStem(string file)
    {
        var confirmed = Review(file: file);
        var rescanned = Review(" 主装配 ", file.ToLowerInvariant());
        Assert.Equal("主装配", rescanned.Name);
        Assert.True(confirmed.SameAs(rescanned));
        Assert.Equal("A.00", ArchiveMainDrawingReview.ForSource(file, "默认", null, "显示名").Name);
        Assert.Equal("A.00", ArchiveMainDrawingReview.ForSource(file, "默认", documentId, " ").Name);
    }

    [Fact]
    public void ActualChangesAreReportedByFieldEvenIfTheWarningStateIsIdentical()
    {
        var before = Review();
        var after = Review("新名称");
        after.MaterialName = "另一物料";
        after.DrawingNumber = "0012.01";
        after.Model = "0012.02";
        after.Configuration = "机型二";
        Assert.Equal(new[] { "主图名称", "主图物料名称", "主图图号", "主图型号" },
            before.AdvisoryDifferences(after));
        Assert.Equal(new[] { "主图配置" }, before.Differences(after));
        Assert.False(before.SameAs(after));
        Assert.False(before.SameAs(Review(file: "B.00.SLDASM")));
        Assert.False(before.SameAs(before.ForProject(Guid.NewGuid(), "测漏机", ["0012"])));
        var renamed = before.ForProject(projectId, "其他项目", ["0013"]);
        Assert.True(before.SameAs(renamed));
        Assert.Equal(new[] { "项目名称", "项目序列号" }, before.AdvisoryDifferences(renamed));
    }

    [Theory]
    [InlineData("A.SLDPRT")]
    [InlineData("A.SLDASM")]
    [InlineData("A.SLDDRW")]
    public void MissingOrChangedComparisonValuesDoNotCancelConfirmation(string path)
    {
        var before = Review(file: path);
        var after = Review("新的主图名称", path).ForProject(projectId, null, ["0013", "0014"]);
        after.MaterialName = null;
        after.DrawingNumber = "其他";
        after.Model = "";
        Assert.True(after.HasWarning);
        Assert.True(before.SameAs(after));
        Assert.Empty(before.DifferencesForResume(after, documentId));
        Assert.Equal(new[] { "项目名称", "项目序列号", "主图名称", "主图物料名称", "主图图号", "主图型号" },
            before.AdvisoryDifferences(after));
        after.IdentityOnly = true;
        after.HasComparisonFields = false;
        Assert.Empty(after.AdvisoryDifferences(before));
        Assert.True(before.SameAs(after));
        Assert.Empty(before.DifferencesForResume(after, documentId));
        Assert.Empty(after.DifferencesForResume(before, documentId));
        Assert.NotEmpty(before.AdvisoryDifferences(after));
    }

    [Fact]
    public void ConfirmedWarningsAreNotAnAutomaticFailure()
    {
        var review = Review();
        review.Model = "00123.00";
        review.MaterialName = "非项目名";
        Assert.True(review.UsesModelForNumber);
        Assert.True(review.HasWarning);
        Assert.False(review.NumberMatches);
        var saved = JsonSerializer.Deserialize<ArchiveMainDrawingReview>(JsonSerializer.Serialize(review))!;
        Assert.True(review.SameAs(saved));
        saved.DocumentLoaded = false;
        Assert.False(review.SameAs(saved));
        saved.DocumentLoaded = true;
        saved.RegisteredDocumentId = Guid.NewGuid();
        Assert.False(review.SameAs(saved));
        Assert.NotEmpty(review.DifferencesForResume(saved, documentId));
    }

    [Theory]
    [InlineData("", "0012.00", true, true)]
    [InlineData(null, "0012.00", false, false)]
    [InlineData("00120-01", "0012.00", false, false)]
    [InlineData("0012-01", "", false, true)]
    [InlineData("X0012", "0012-00", false, false)]
    public void ModelOnlySubstitutesForAnEmptyDrawingNumber(string? number, string model, bool fallback, bool matches)
    {
        var review = Review();
        review.DrawingNumber = number;
        review.Model = model;
        Assert.Equal(fallback, review.UsesModelForNumber);
        Assert.Equal(matches, review.NumberMatches);
    }

    [Fact]
    public void PreparedBatchesKeepOriginalChecksAndUseAvailableRootEvidence()
    {
        var previous = Review();
        previous.RegisteredDocumentId = null;
        var current = Review();
        Assert.False(current.SameAs(previous));
        Assert.Empty(current.DifferencesForResume(previous, null));
        Assert.Empty(current.DifferencesForResume(previous, documentId));
        Assert.NotEmpty(current.DifferencesForResume(previous, Guid.NewGuid()));
        previous.Model = "0012.01";
        Assert.Empty(current.DifferencesForResume(previous, documentId));
        Assert.Equal(new[] { "主图型号" }, current.AdvisoryDifferences(previous));
        Assert.NotEmpty(current.DifferencesForResume(null, null));
        previous.HasComparisonFields = false;
        Assert.Empty(current.DifferencesForResume(previous, null));
        Assert.NotEmpty(current.AdvisoryDifferences(previous));
        previous.RegisteredDocumentId = documentId;
        Assert.NotEmpty(current.DifferencesForResume(previous, Guid.NewGuid()));
        previous.Configuration = "其他";
        Assert.NotEmpty(current.DifferencesForResume(previous, documentId));
        previous.Configuration = current.Configuration;
        previous.DocumentLoaded = false;
        Assert.NotEmpty(current.DifferencesForResume(previous, documentId));
    }
}
