using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using Upton.Pdm.Application;
using Upton.Pdm.Infrastructure;

namespace Upton.Pdm.Domain.Tests;

public sealed class U9PurchaseAnalysisTokenTests
{
    private const string Expired = """{"ResCode":402,"Success":false,"ResMsg":"token 已过期"}""";
    private const string OtherError = """{"ResCode":403,"Success":false,"ResMsg":"读取失败"}""";
    private static readonly U9AuthenticationRequest Authentication = new("http://u9.test/U9", "test", "7", "buyer", "test-app", "test-secret");

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RetryRepeatsOnlyTheFailedPageAndKeepsTheNewTokenForLaterWindows(bool expires)
    {
        var firstPage = Page(1, 200, "2026-11-01");
        var secondPage = Page(201, 1, "2026-11-01");
        var nextWindow = Page(202, 1, "2026-12-02");
        using var handler = new PurchaseHandler(expires
            ? [Auth("first"), firstPage, Expired, Auth("fresh"), secondPage, nextWindow]
            : [Auth("first"), firstPage, secondPage, nextWindow]);
        using var http = new HttpClient(handler);
        var watch = Stopwatch.StartNew();
        var result = await new U9OpenApiClient(http).QueryPurchaseAnalysisAsync(Authentication,
            new(2026, 11, 1), new(2026, 12, 2), default);
        watch.Stop();

        Assert.Equal(Enumerable.Range(1, 202).Select(id => id.ToString()), result.Select(row => row.Id));
        var queries = handler.Requests.Where(request => request.Page.HasValue).ToArray();
        Assert.Equal(expires ? new int?[] { 1, 2, 2, 1 } : [1, 2, 1], queries.Select(request => request.Page));
        if (expires)
        {
            Assert.Equal(["first", "first", "fresh", "fresh"], queries.Select(request => request.Token));
            Assert.Equal(queries[1].Body, queries[2].Body);
            Assert.Equal(2, handler.Requests.Count(request => request.Page is null));
        }
        else
        {
            Assert.All(queries, query => Assert.Equal("first", query.Token));
            Assert.Single(handler.Requests, request => request.Page is null);
        }

        Console.WriteLine($"Purchase analysis fixture: {result.Count} lines, {Encoding.UTF8.GetByteCount(firstPage + secondPage + nextWindow)} bytes, {handler.Requests.Count} HTTP calls, expiry={expires}, {watch.Elapsed.TotalMilliseconds:F1} ms.");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FailsAfterOneRenewalOrWhenTheResponseIsNotTokenExpiry(bool expires)
    {
        using var handler = new PurchaseHandler(expires
            ? [Auth("first"), Expired, Auth("fresh"), Expired]
            : [Auth("first"), OtherError]);
        using var http = new HttpClient(handler);
        var error = await Assert.ThrowsAsync<PdmRuleException>(() => new U9OpenApiClient(http)
            .QueryPurchaseAnalysisAsync(Authentication, new(2026, 11, 1), new(2026, 11, 1), default));
        Assert.Contains(expires ? "令牌续期后仍然过期" : "ResCode=403", error.Message);
        Assert.Equal(expires ? 4 : 2, handler.Requests.Count);
        if (expires) Assert.Equal(handler.Requests[1].Body, handler.Requests[3].Body);
    }

    private static string Auth(string token) => JsonSerializer.Serialize(new { ResCode = 0, Data = token });

    private static string Page(int start, int count, string date) => JsonSerializer.Serialize(new {
        ResCode = 0,
        Data = Enumerable.Range(start, count).Select(id => new
        {
            ID = id.ToString(),
            PurchaseOrder = new { ID = "PO" + id, Org = new { Code = "7" }, BusinessDate = date + " 00:00:00" },
            Status = "已核准",
            ItemInfo = new { ItemCode = "M1" },
            PurQtyTU = 2,
            TradeUOM = new { Code = "001" }
        })
    });

    private sealed class PurchaseHandler(string[] responses) : HttpMessageHandler
    {
        public List<(int? Page, string? Token, string? Body)> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var response = responses[Requests.Count];
            if (request.Method == HttpMethod.Get)
            {
                Assert.EndsWith("/webapi/OAuth2/AuthLogin", request.RequestUri!.AbsolutePath);
                Assert.Contains("orgcode=7", request.RequestUri.Query);
                Requests.Add((null, null, null));
            }
            else
            {
                Assert.Equal(HttpMethod.Post, request.Method);
                Assert.EndsWith("/webapi/CommonEntity/Query", request.RequestUri!.AbsolutePath);
                var body = await request.Content!.ReadAsStringAsync(ct);
                using var json = JsonDocument.Parse(body);
                Requests.Add((json.RootElement.GetProperty("PageIndex").GetInt32(), request.Headers.GetValues("token").Single(), body));
            }
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(response, Encoding.UTF8, "application/json") };
        }
    }
}
