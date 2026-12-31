using Upton.Pdm.Application;
using Upton.Pdm.Domain;
using Upton.Pdm.Infrastructure;

namespace Upton.Pdm.Domain.Tests;

public sealed class MaterialKeywordSearchTests
{
    [Theory]
    [InlineData("ADN-32", "ADN-32", "FESTO", MaterialKeywordSearch.ExactMatch)]
    [InlineData("adn32", "ＡＤＮ－３２", "FESTO", MaterialKeywordSearch.NormalizedMatch)]
    [InlineData("ADN 32", "ADN-32-25", "FESTO", MaterialKeywordSearch.PrefixMatch)]
    [InlineData("ADN-32", "XX-ADN-32", "FESTO", MaterialKeywordSearch.ContainsMatch)]
    [InlineData("FESTO ADN-32", "ADN-32-25", "FESTO", MaterialKeywordSearch.PrefixMatch)]
    [InlineData("FESTO ADN-32", "ADN-32-25", "SMC", MaterialKeywordSearch.NoMatch)]
    [InlineData("ADN-32-25", "ADN-32-50", "FESTO", MaterialKeywordSearch.NoMatch)]
    [InlineData("ADN-3-225", "ADN-32-25", "FESTO", MaterialKeywordSearch.NoMatch)]
    [InlineData("G1/2", "G12", "FESTO", MaterialKeywordSearch.NoMatch)]
    [InlineData("M8×1.25", "M8×125", "FESTO", MaterialKeywordSearch.NoMatch)]
    [InlineData("SMC", "SMC12345", null, MaterialKeywordSearch.NoMatch)]
    [InlineData("SMC", "SMC12345", "SMC", MaterialKeywordSearch.ExactMatch)]
    [InlineData("AD%", "ADN-32", "FESTO", MaterialKeywordSearch.NoMatch)]
    [InlineData("F620", "F-620", null, MaterialKeywordSearch.NormalizedMatch)]
    [InlineData("F620", "F6-20", null, MaterialKeywordSearch.NoMatch)]
    [InlineData("F620", "Ｆ６２０", null, MaterialKeywordSearch.NormalizedMatch)]
    [InlineData("F620-UPTON99", "F 620-UPTON99", null, MaterialKeywordSearch.NormalizedMatch)]
    [InlineData("F620-UPTON99", "F620-UPTON9_9", null, MaterialKeywordSearch.NoMatch)]
    [InlineData("F620-UPTON99", "F620-UPTON９９", null, MaterialKeywordSearch.NormalizedMatch)]
    public void RankingOnlyUsesAcceptedLiteralComparisons(string query, string model, string? brand, int expected) =>
        Assert.Equal(expected, MaterialKeywordSearch.Parse(query).Rank("01020000001", "双动气缸", model, brand));

    [Fact]
    public void ShortChineseAndCompleteCodeHaveRestrictedScopes()
    {
        Assert.Equal(MaterialKeywordSearch.NoMatch,
            MaterialKeywordSearch.Parse("气").Rank("01020000001", "气缸支座", null, null));
        Assert.Equal(MaterialKeywordSearch.PrefixMatch,
            MaterialKeywordSearch.Parse("气缸").Rank("01020000001", "气缸支座", null, null));
        var code = MaterialKeywordSearch.Parse("０１０２００００００１");
        Assert.Equal(MaterialKeywordSearch.ExactMatch, code.Rank("01020000001", "支座", null, null));
        Assert.Equal(MaterialKeywordSearch.NoMatch, code.Rank("01020000002", "01020000001 支座", "01020000001", null));
    }

    [Fact]
    public async Task MaterialPageRanksAcrossPagesEvenWhenColumnSortIsApplied()
    {
        var now = DateTimeOffset.UtcNow;
        var repo = new InMemoryMaterialRepository(TimeProvider.System);
        var category = (await repo.FindCategoryAsync("0102", default))!;
        var exact = Material("01020000888", "ADN-32", now.AddDays(-1));
        var prefix = Material("01020000777", "ADN-32-25", now);
        await repo.CreateMaterialAsync(prefix, category, default);
        await repo.CreateMaterialAsync(exact, category, default);

        var first = await repo.ListMaterialPageAsync("ADN-32", category.Code, "FESTO", false, 1, 1, default, sortBy: "createdAt", sortOrder: "desc");
        var second = await repo.ListMaterialPageAsync("ADN-32", category.Code, "FESTO", false, 2, 1, default, sortBy: "createdAt", sortOrder: "desc");
        var cleared = await repo.ListMaterialPageAsync(null, category.Code, "FESTO", false, 1, 1, default, sortBy: "createdAt", sortOrder: "desc");

        Assert.Equal(2, first.Total);
        Assert.Equal(exact.Id, Assert.Single(first.Items).Id);
        Assert.Equal(prefix.Id, Assert.Single(second.Items).Id);
        Assert.Equal(prefix.Id, Assert.Single(cleared.Items).Id);
    }

    [Fact]
    public async Task MaterialFieldsAreIndependentAndApplyBeforePaginationAndExactCode()
    {
        var now = DateTimeOffset.UtcNow;
        var repo = new InMemoryMaterialRepository(TimeProvider.System);
        var category = (await repo.FindCategoryAsync("0102", default))!;
        var first = Material("01020000101", " F620-UPTON99 ", now) with { Name = "泄漏测试仪" };
        var second = Material("01020000102", "F620-UPTON99", now) with { Name = "泄漏检测仪" };
        var otherModel = Material("01020000103", "F620-UPTON99-A", now) with { Name = "泄漏测试仪" };
        var modelInNameOnly = Material("01020000104", "F621", now) with { Name = "F620-UPTON99" };
        foreach (var item in new[] { first, second, otherModel, modelInNameOnly })
            await repo.CreateMaterialAsync(item, category, default);

        var byName = await repo.ListMaterialPageAsync(null, category.Code, null, false, 1, 50, default,
            fields: new("测试", null));
        Assert.Equal(2, byName.Total);
        var bySpecification = await repo.ListMaterialPageAsync(null, category.Code, null, false, 2, 1, default,
            sortBy: "materialCode", sortOrder: "asc", fields: new(null, " f620-upton99 "));
        Assert.Equal(2, bySpecification.Total);
        Assert.Equal(second.Id, Assert.Single(bySpecification.Items).Id);
        var both = await repo.ListMaterialPageAsync(null, category.Code, null, false, 1, 1, default,
            fields: new("测试", "F620-UPTON99"));
        Assert.Equal(first.Id, Assert.Single(both.Items).Id);
        var conflictingCode = await repo.ListMaterialPageAsync(otherModel.MaterialCode, null, null, false, 1, 1, default,
            fields: new("测试", "F620-UPTON99"));
        Assert.Equal(0, conflictingCode.Total);
        var byCode = await repo.ListMaterialPageAsync(null, category.Code, null, false, 1, 50, default,
            fields: new(null, null, "０１０２００００１０１"));
        Assert.Equal(first.Id, Assert.Single(byCode.Items).Id);
        var byCodeAndName = await repo.ListMaterialPageAsync(null, category.Code, null, false, 1, 50, default,
            fields: new("测试", null, "0010"));
        Assert.Equal(new[] { first.Id, otherModel.Id }, byCodeAndName.Items.OrderBy(item => item.MaterialCode).Select(item => item.Id));
    }

    [Fact]
    public async Task PickerFiltersEligibilityAndBrandBeforeRankingAndPaging()
    {
        var now = DateTimeOffset.UtcNow;
        var repo = new InMemoryMaterialRepository(TimeProvider.System);
        var standard = (await repo.FindCategoryAsync("0102", default))!;
        var electrical = (await repo.FindCategoryAsync("0101", default))!;
        var first = Material("01020000999", "ADN-32", now);
        var second = Material("01020000001", "ADN-32-25", now);
        var unconfirmed = Material("01020000002", "ADN-32", now) with { U9SyncConfirmed = false };
        var draft = Material("01020000003", "ADN-32", now) with { ApprovalStatus = MaterialApprovalStatus.Draft };
        var archived = Material("01020000004", "ADN-32", now) with { IsArchived = true };
        var otherBrand = Material("01020000005", "ADN-32", now) with { Brand = "SMC" };
        var otherKind = Material("01010000001", "ADN-32", now) with { Kind = MaterialKind.Electrical, Brand = "OMRON" };
        foreach (var item in new[] { first, second, unconfirmed, draft, archived, otherBrand })
            await repo.CreateMaterialAsync(item, standard, default);
        await repo.CreateMaterialAsync(otherKind, electrical, default);

        var stocked = new MaterialPickerFilter(null);
        var stockedFirst = await repo.ListMaterialPageAsync("ADN-32", null, "FESTO", true, 1, 1, default, picker: stocked);
        var stockedSecond = await repo.ListMaterialPageAsync("ADN-32", null, "FESTO", false, 2, 1, default, picker: stocked);
        Assert.Equal(2, stockedFirst.Total);
        Assert.Equal(first.Id, Assert.Single(stockedFirst.Items).Id);
        Assert.Equal(second.Id, Assert.Single(stockedSecond.Items).Id);
        Assert.Equal(new[] { "FESTO", "OMRON", "SMC" }, stockedFirst.BrandOptions);
        Assert.Empty((await repo.ListMaterialPageAsync("ADN-32", null, "FES", false, 1, 10, default, picker: stocked)).Items);

        var bom = new MaterialPickerFilter(MaterialKind.Standard);
        var bomPage = await repo.ListMaterialPageAsync("ADN-32", null, "fes", true, 1, 10, default, picker: bom);
        Assert.Equal(new[] { unconfirmed.Id, first.Id, second.Id }, bomPage.Items.Select(item => item.Id));
        Assert.Equal(new[] { "FESTO", "SMC" }, bomPage.BrandOptions);
        Assert.Empty((await repo.ListMaterialPageAsync(otherKind.MaterialCode, null, null, false, 1, 10, default, picker: bom)).Items);
    }

    internal static PdmMaterial Material(string code, string model, DateTimeOffset createdAt) =>
        new(Guid.NewGuid(), code, "双动气缸", MaterialKind.Standard, MaterialSupplyMode.Purchase, "001",
            model, null, null, "FESTO", null, null, null, null, MaterialApprovalStatus.Approved, "fixture", createdAt,
            "0102", null, code, MaterialSyncStatus.Succeeded, "fixture", createdAt, "fixture", createdAt, 1, "0102", U9SyncConfirmed: true);
}
