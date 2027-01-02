using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;
using Upton.Pdm.Infrastructure;

namespace Upton.Pdm.Api.Tests;

public sealed class PurchaseCostTests
{
    [Fact]
    public async Task BatchesUseLatestValidUntaxedPriceAndRenewExpiredToken()
    {
        var source = new PurchaseSource();
        using var client = new HttpClient(source);
        var u9 = new U9OpenApiClient(client);
        var progress = new List<(int Processed, int Matched)>();
        var prices = await u9.QueryPurchaseCostsAsync(new("http://fixture.invalid", "TEST", "QA", "test", "test", "test"),
            "CNY", ["A", "B", "C", "D"], 2, DateTimeOffset.UtcNow,
            (processed, matched, _) => { progress.Add((processed, matched)); return Task.CompletedTask; }, default);
        Assert.Equal(2, source.Logins);
        Assert.Equal(3, source.Queries);
        Assert.Equal([(2, 2), (4, 2)], progress);
        Assert.Equal(100m, prices[0].UnitPrice);
        Assert.Equal("PO-2", prices[0].DocumentNumber);
        Assert.Equal(0m, prices[1].UnitPrice);
        Assert.Null(prices[2].UnitPrice);
        Assert.Equal("采购本位币待核对", prices[2].Issue);
        Assert.Null(prices[3].UnitPrice);
        Assert.Null(prices[3].Issue);
    }

    [Fact]
    public async Task SpareAndSystemRunsReuseOnlyCommittedPricesForTheSameSource()
    {
        await using var factory = new PdmApiFactory();
        using var client = factory.CreateClient();
        using var scope = factory.Services.CreateScope();
        var provider = scope.ServiceProvider;
        var repository = provider.GetRequiredService<IPdmRepository>();
        var materials = provider.GetRequiredService<IMaterialRepository>();
        var store = provider.GetRequiredService<IPurchaseCostStore>();
        var spares = (ISparePartStore)store;
        var protector = provider.GetRequiredService<IU9SecretProtector>();
        var config = await materials.GetIntegrationConfigurationAsync(default);
        await materials.SaveIntegrationConfigurationAsync(config with { BaseUrl = "http://fixture.invalid",
            ClientSecretCiphertext = protector.Protect("test") }, default);
        var company = Guid.NewGuid();
        var project = Guid.NewGuid();
        string[] codes = ["A", "B", "C", "D"];
        await spares.AddAsync(company, codes.Select(code => new SparePart(Guid.NewGuid(), project, code, code, code, null, null, "件", 1,
            "Spare", false, null, null, null, null, null, null, [])).ToArray(), default);
        await spares.SavePricingAsync(company, new(0, 1, [new(0, null, 1)], "QA", "CNY"), default);
        var settings = await store.SaveSettingsAsync(company, new(0, 1, "QA", "CNY", BatchSize: 2), default);
        var from = DateTimeOffset.UtcNow;

        var baselineSource = new PurchaseSource();
        using var baselineHttp = new HttpClient(baselineSource);
        var baseline = await new U9OpenApiClient(baselineHttp).QueryPurchaseCostsAsync(
            new("http://fixture.invalid", config.EnterpriseCode, "QA", config.UserCode, config.ClientId, "test"),
            "CNY", codes, 2, from, (_, _, _) => Task.CompletedTask, default);

        var combinedSource = new PurchaseSource();
        using var combinedHttp = new HttpClient(combinedSource);
        var clock = provider.GetRequiredService<TimeProvider>();
        var service = new PurchaseCostService(store, spares, provider.GetRequiredService<IStandardLibraryRepository>(), materials,
            repository, new U9OpenApiClient(combinedHttp), protector, clock);
        var first = new SparePurchaseCostRequest(Guid.NewGuid(), company, "first", "QA", "CNY", codes, from);
        var second = first with { Id = Guid.NewGuid(), Actor = "second", MaterialCodes = ["B", "C"] };
        foreach (var request in new[] { first, second }) await store.EnqueueSpareAsync(request, default);
        Assert.Null(await store.ReadSpareAsync(Guid.NewGuid(), first.Id, first.Actor, default));
        Assert.Null(await store.ReadSpareAsync(company, first.Id, second.Actor, default));
        var pending = await store.ListPendingSparesAsync(company, default);
        var ids = pending.Select(row => row.Id).ToArray();
        await store.StartSparesAsync(company, ids, default);
        await service.SynchronizeSparesAsync(company, pending, default);
        Assert.Equal(2, (await store.ReadSpareAsync(company, first.Id, first.Actor, default))!.Matched);
        Assert.Equal(1, (await store.ReadSpareAsync(company, second.Id, second.Actor, default))!.Matched);

        var saved = (await spares.PricesAsync(company, "QA", "CNY", codes, default)).OrderBy(price => price.MaterialCode).ToArray();
        Assert.Equal(baseline, saved.Select(price => price with { SynchronizedAt = from }).ToArray());
        await store.QueueAsync(company, "system-test", default);
        await store.StartAsync(company, settings, "system-test", from, default);
        await service.SynchronizeAsync(company, settings, from, default);
        Assert.Equal(3, combinedSource.Queries);
        Assert.Equal(2, combinedSource.Logins);
        Assert.Equal(2, (await store.ReadRunAsync(company, default))!.Matched);
        Assert.False(await store.HasPendingSparesAsync(company, default));
        Assert.Equal(saved, (await spares.PricesAsync(company, "QA", "CNY", codes, default)).OrderBy(price => price.MaterialCode).ToArray());
    }

    [Fact]
    public async Task FailedAndSupersededRunsLeaveLastSuccessfulPricingAvailable()
    {
        await using var factory = new PdmApiFactory();
        using var client = factory.CreateClient();
        using var scope = factory.Services.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IPurchaseCostStore>();
        var prices = (ISparePartStore)store;
        var company = Guid.NewGuid();
        var started = DateTimeOffset.UtcNow;
        var settings = new PurchaseCostSettings(0, 1.2m, "QA", "CNY");
        await store.QueueAsync(company, "one", default);
        await store.QueueAsync(company, "two", default);
        await store.StartAsync(company, settings, "scheduler", started, default);
        Assert.Equal("one", (await store.ReadRunAsync(company, default))!.Actor);
        var row = new SparePurchasePrice("A", 100m, "001", "件", "PO-1", started, started);
        await store.PublishAsync(company, settings, [row], started, started.AddSeconds(1), default);
        await store.StartAsync(company, settings, "scheduler", started.AddHours(1), default);
        await Assert.ThrowsAsync<PdmConflictException>(() => store.PublishAsync(company, settings, [row with { UnitPrice = 200m }],
            started, started.AddHours(1), default));
        await store.FailAsync(company, started.AddHours(1), started.AddHours(1).AddSeconds(1), "连接失败", default);
        var run = (await store.ReadRunAsync(company, default))!;
        Assert.Equal("Failed", run.Status);
        Assert.Equal(started.AddSeconds(1), run.LastSuccessAt);
        var saved = await prices.PricesAsync(company, "QA", "CNY", ["A"], default);
        Assert.Equal(100m, Assert.Single(saved).UnitPrice);
        var rows = new PurchaseCostRows(settings, run, saved.ToDictionary(price => price.MaterialCode), null);
        Assert.Equal(120m, rows.For("A", "001", true).Amount);
        Assert.Contains("上次同步未完成", rows.For("A", "001", true).Status);
        Assert.Empty(await prices.PricesAsync(Guid.NewGuid(), "QA", "CNY", ["A"], default));
    }

    private sealed class PurchaseSource : HttpMessageHandler
    {
        public int Logins { get; private set; }
        public int Queries { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method == HttpMethod.Get) return Response(new { ResCode = 0, Data = "session-" + ++Logins });
            if (++Queries == 1) return Response(new { ResCode = 402, Data = Array.Empty<string>() });
            Assert.Equal("session-2", Assert.Single(request.Headers.GetValues("token")));
            using var input = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            var codes = input.RootElement.GetProperty("Filters")[1].GetProperty("Value").GetString();
            var data = codes switch
            {
                "A,B" => new[] { Row(1, "A", 10, 5m), Row(2, "A", 11, 200m), Row(3, "A", 12, 2000m, canceled: true), Row(4, "B", 12, 0m) },
                "C,D" => [Row(5, "C", 12, 2m, currency: "USD")],
                _ => throw new InvalidOperationException("未按设置的批次查询。")
            };
            return Response(new { ResCode = 0, Data = data });
        }

        private static HttpResponseMessage Response(object data) => new(HttpStatusCode.OK) { Content = JsonContent.Create(data) };

        private static Dictionary<string, object> Row(int id, string item, int day, decimal amount, bool canceled = false, string currency = "C001") => new()
        {
            ["ID"] = id, ["CreatedOn"] = $"2026-12-{day}", ["ItemInfo"] = new { ItemCode = item },
            ["PurchaseOrder"] = new { Org = new { Code = "QA" }, DocNo = $"PO-{id}", BusinessDate = $"2026-12-{day}",
                DocumentType = new { ShortName = "PO01" }, Cancel = new { Canceled = canceled }, AC = new { Code = currency } },
            ["Status"] = 2, ["PurQtyTU"] = 2, ["NetMnyAC"] = amount, ["TradeUOM"] = new { Code = "001", Name = "件" }
        };
    }
}
