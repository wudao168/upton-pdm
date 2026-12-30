using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Api.Tests;

public sealed class BomEditorProjectionCompatibilityTests
{
    [Theory]
    [InlineData(6)]
    [InlineData(BomSummaryProjection.LargeEditorRowCount)]
    public async Task SummarySaveReturnsThePersistedEditBaseAndIndependentGroupFingerprints(int count)
    {
        await using var factory = new PdmApiFactory();
        var repository = factory.Services.GetRequiredService<IPdmRepository>();
        const string actor = "summarysavecheck";
        await ApiTestAuthorization.CreateUserAsync(repository, new(Guid.NewGuid(), actor, "汇总保存校验", "unused",
            UserRole.Administrator, true, CompanyId: Guid.Parse("70000000-0000-0000-0000-000000000001")), default);
        var project = await ApiTestAuthorization.CreateProjectAsync(repository, new("SUM-SAVE-CHECK", "汇总保存校验",
            "admin", "vault", "release"), "admin", default);
        using var client = factory.CreateClient();
        HistoricalProjectImportApiTests.Authenticate(client, actor, UserRole.Administrator);
        client.DefaultRequestHeaders.Add("X-UPLM-Bom-Edit", "1");
        const BomKind kind = BomKind.Electrical;
        var items = Enumerable.Range(1, count).Select(i => new BomItem(Guid.NewGuid(), project.Id, kind, i,
            $"MAT-{i / 2}", "端子", 1, "001", null, "PLC", "W1", true) { Source = "Manual" }).ToArray();
        await repository.ReplaceBomAsync(project.Id, kind, items, default);
        var url = $"/api/projects/{project.Id}/boms/{kind}?summary=true";
        var first = await client.GetFromJsonAsync<JsonElement>(url);
        var inputs = items.Select(BomSummaryProjection.Input).ToArray();
        inputs[0] = inputs[0] with { Remark = "已更改的备注" };

        using var response = await client.PutAsJsonAsync(url, new { editBase = first.GetProperty("editBase").GetString(), items = inputs });
        response.EnsureSuccessStatusCode();
        var actual = await response.Content.ReadFromJsonAsync<JsonElement>();
        var persisted = await repository.GetBomItemsForUpdateAsync(project.Id, kind, default);
        Assert.Equal("已更改的备注", persisted[0].Remark);
        var fingerprint = BomSummaryProjection.Fingerprint(persisted);
        Assert.Equal(BomSummaryProjection.EditBase(project.Id, kind, fingerprint), actual.GetProperty("editBase").GetString());
        var expectedGroups = BomSummaryProjection.Group(await BomDrawingRevision.CurrentAsync(repository, persisted, default));
        Assert.Equal(expectedGroups.Select(row => (row.Id, row.SummaryFingerprint)),
            actual.GetProperty("items").EnumerateArray().Select(row =>
                (row.GetProperty("id").GetGuid(), row.GetProperty("summaryFingerprint").GetString())));
    }

    [Theory]
    [InlineData(481)]
    [InlineData(1023)]
    [InlineData(1024)]
    [InlineData(3100)]
    public async Task EditorDigestAndSummariesMatchIndependentReadsIncludingCompletenessChangesAndLargeEscapedRows(int count)
    {
        await using var factory = new PdmApiFactory();
        var repository = factory.Services.GetRequiredService<IPdmRepository>();
        const string actor = "summaryeditor";
        await ApiTestAuthorization.CreateUserAsync(repository, new(Guid.NewGuid(), actor, "汇总校验", "unused",
            UserRole.Administrator, true, CompanyId: Guid.Parse("70000000-0000-0000-0000-000000000001")), default);
        var project = await ApiTestAuthorization.CreateProjectAsync(repository, new("SUM-CHECK", "汇总一致性", "admin", "vault", "release"), "admin", default);
        using var client = factory.CreateClient();
        HistoricalProjectImportApiTests.Authenticate(client, actor, UserRole.Administrator);
        const BomKind kind = BomKind.Electrical;
        var path = $"/api/projects/{project.Id}/boms/{kind}?summary=true";
        var rows = Enumerable.Range(0, count).Select(i => new BomItem(Guid.NewGuid(), project.Id, kind, i + 1,
            $"R-{i / 3:D4}", "端子", 1.00m, "001", null, "PLC", "W1", i % 5 != 0)
        {
            Source = "Manual", SourceInstancePath = "ROOT/" + i,
            Remark = "中文 \"\\\r\n<>+&" + new string('板', i == 361 ? 12000 : i % 27),
        }).ToArray();
        await repository.ReplaceBomAsync(project.Id, kind, rows, default);
        var working = await repository.GetBomAsync(project.Id, kind, default);
        var expected = BomSummaryProjection.EditBase(project.Id, kind, BomSummaryProjection.Fingerprint(working));
        var plain = await client.GetFromJsonAsync<JsonElement>(path);
        Assert.Equal(JsonValueKind.Array, plain.ValueKind);
        Assert.Equal((count + 2) / 3, plain.GetArrayLength());
        client.DefaultRequestHeaders.Add("X-UPLM-Bom-Edit", "1");
        var edited = await client.GetFromJsonAsync<JsonElement>(path);
        Assert.Equal(expected, edited.GetProperty("editBase").GetString());
        Assert.Equal(plain.GetRawText(), edited.GetProperty("items").GetRawText());

        var changed = working.Select((item, i) => i == 60 ? item with { Remark = "后续改动" } : item).ToArray();
        await repository.ReplaceBomAsync(project.Id, kind, changed, default);
        var again = await client.GetFromJsonAsync<JsonElement>(path);
        Assert.NotEqual(expected, again.GetProperty("editBase").GetString());
        Assert.Equal(BomSummaryProjection.EditBase(project.Id, kind, BomSummaryProjection.Fingerprint(
            await repository.GetBomAsync(project.Id, kind, default))), again.GetProperty("editBase").GetString());
        client.DefaultRequestHeaders.Remove("X-UPLM-Bom-Edit");
        Assert.Equal((await client.GetFromJsonAsync<JsonElement>(path)).GetRawText(), again.GetProperty("items").GetRawText());
    }
}
