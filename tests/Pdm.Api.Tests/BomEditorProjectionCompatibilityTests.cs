using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Api.Tests;

public sealed class BomEditorProjectionCompatibilityTests
{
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
