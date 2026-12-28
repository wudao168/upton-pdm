using System.Net;
using System.Text;
using System.Text.Json;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;
using Upton.Pdm.Infrastructure;

namespace Pdm.Domain.Tests;

internal sealed class MaterialReferenceFixture(int count, string scenario = "normal") : HttpMessageHandler
{
    public List<(int Page, int Size)> Requests { get; } = [];
    public List<string> Details { get; } = [];
    public int Logins { get; private set; }
    private bool failed;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        static HttpResponseMessage Respond(object value) => new(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json")
        };

        switch (request.RequestUri!.AbsolutePath)
        {
            case "/webapi/OAuth2/AuthLogin":
                return Respond(new { ResCode = 0, Data = new { Token = $"qa-{++Logins}" } });
            case "/webapi/CommonEntity/Query":
            {
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
                var query = body.RootElement;
                var filters = query.GetProperty("Filters").EnumerateArray().ToDictionary(
                    filter => filter.GetProperty("Field").GetString()!, filter => filter.GetProperty("Value").GetString());
                if (filters.ContainsKey("InventoryInfo.SafetyStockQty"))
                    return Respond(new { ResCode = 0, Data = Array.Empty<object>() });
                if (filters.GetValueOrDefault("Org.Code") != "7" || filters.GetValueOrDefault("MainItemCategory.Code") != "0101")
                    throw new InvalidOperationException("组织或分类不匹配");
                int page = query.GetProperty("PageIndex").GetInt32() - 1, size = query.GetProperty("PageSize").GetInt32();
                Requests.Add((page, size));
                if (page == 1 && !failed)
                {
                    failed = true;
                    if (scenario == "timeout") throw new HttpRequestException("模拟超时");
                    if (scenario == "expired") return Respond(new { ResCode = 402 });
                }
                if (scenario == "bad-data") return Respond(new { ResCode = 0, Data = new { } });
                if (scenario == "repeat" && page == 1) page = 0;
                if (scenario == "limited") size = Math.Min(80, size);
                // 使用逆序料号，清单不依赖名称字段。
                var rows = Enumerable.Range(1, count).Reverse().Skip(page * size).Take(size)
                    .Select(i => new {
                        ID = i, Code = $"0101{i:D7}", Org = new { Code = scenario == "wrong-org" ? "8" : "7" },
                        MainItemCategory = new { Code = "0101" }
                    }).ToArray();
                int? total = scenario == "limited" ? null : scenario == "incomplete" ? count + 1 : count;
                return Respond(new { ResCode = 0, Data = JsonSerializer.Serialize(rows), TotalCount = total });
            }
            case "/webapi/ItemMaster/Query":
            {
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
                var codes = body.RootElement.EnumerateArray().Select(item => item.GetProperty("ItemMaster").GetProperty("Code").GetString()!).ToArray();
                Details.AddRange(codes);
                if (scenario == "partial" && codes.Length > 1)
                    codes = [.. codes.Skip(1), "01019999999"];
                return Respond(new { ResCode = 0, Data = codes.Select(code => new {
                    ID = code, Code = code, Name = $"电气件{code}", MainItemCategory = new { Code = "0101" },
                    InventoryUOM = new { Code = "001" }, Effective = new { IsEffective = true }
                }) });
            }
            default:
                throw new InvalidOperationException("隔离测试禁止其他调用");
        }
    }
}

public sealed class U9MaterialPagingTests
{
    private sealed class TestProtector : IU9SecretProtector
    {
        public string Protect(string value) => value;
        public string Unprotect(string value) => value;
    }

    [Theory]
    [InlineData(5155, "expired")]
    [InlineData(1010, "timeout")]
    [InlineData(202, "limited")]
    [InlineData(0, "normal")]
    [InlineData(1000, "normal")]
    [InlineData(4, "partial")]
    [InlineData(4, "incomplete")]
    [InlineData(4, "repeat")]
    [InlineData(4, "bad-data")]
    [InlineData(4, "wrong-org")]
    public async Task FullSyncCountsDistinctItemCodesWithinTheTargetOrganization(int count, string scenario)
    {
        var clock = TimeProvider.System;
        var materials = new InMemoryMaterialRepository(clock);
        using var handler = new MaterialReferenceFixture(count, scenario);
        using var http = new HttpClient(handler);
        var service = new U9MaterialFullSyncService(materials, new InMemoryPdmRepository(clock),
            new TestProtector(), new U9OpenApiClient(http), clock);
        await materials.SaveIntegrationConfigurationAsync(new("http://u9.invalid", "01", "7", "fixture", "fixture",
            "fixture", U9MaterialContract.CreatePath, U9MaterialContract.QueryPath, false, "fixture", clock.GetUtcNow()), default);
        await service.SaveSettingsAsync(U9MaterialFullSyncSettings.Default with { CategoryCodes = ["0101"] }, "fixture", default);

        var run = await service.SynchronizeAsync("fixture", "Manual", default);
        var result = Assert.Single(run.CategoryResults);
        var category = (await service.GetStatusAsync(default)).CategoryOptions.Single(c => c.Code == "0101");
        if (scenario is "incomplete" or "repeat" or "bad-data" or "wrong-org")
        {
            Assert.False(result.Succeeded);
            Assert.Null(category.U9Count);
            Assert.Null(category.DifferenceCount);
            Assert.Null(category.CheckedAt);
            return;
        }

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal(count, result.DiscoveredCount);
        Assert.Equal(count, run.CreatedCount);
        Assert.Equal(count, category.U9Count);
        Assert.Equal(count, category.PlmCount);
        Assert.Equal(0, category.DifferenceCount);
        Assert.Equal(count + (scenario == "partial" ? 1 : 0), handler.Details.Count);
        if (scenario == "partial") Assert.Equal("01010000004", handler.Details.Last());
        Assert.Equal(count, handler.Details.Distinct().Count());
        if (count >= 4947)
            Assert.Equal("0101", (await materials.FindMaterialByCodeAsync("01010004947", default))?.CategoryCode);
        var pageCount = (int)Math.Ceiling(count / (scenario == "limited" ? 80.0 : 1000.0));
        var expected = Enumerable.Range(0, pageCount + 1).ToList();
        if (scenario is "expired" or "timeout") expected.Insert(1, 1);
        Assert.Equal(expected, handler.Requests.Select(request => request.Page));
        Assert.All(handler.Requests, request => Assert.Equal(1000, request.Size));
        Assert.Equal(scenario is "expired" or "timeout" ? 3 : 2, handler.Logins);
    }
}
