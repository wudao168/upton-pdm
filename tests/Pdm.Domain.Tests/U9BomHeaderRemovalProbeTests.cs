using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using Upton.Pdm.Application;
using Upton.Pdm.Infrastructure;

namespace Upton.Pdm.Domain.Tests;

public sealed class U9BomHeaderRemovalProbeTests
{
    private const string Code = "02011000000";
    private const string Org = "7";
    private const string Identity = "UFIDA.U9.CBO.SCM.Item.ItemMaster";
    private const string Components = "UFIDA.U9.CBO.MFG.BOM.BOMComponent";
    private const string Orders = "UFIDA.U9.PM.PO.POLine";
    private const string Issue = "UFIDA.U9.IssueNew.MaterialDeliveryDocBE.MaterialDeliveryDocLine";
    private const string Empty = """{"ResCode":0,"Success":true,"Data":[]}""";
    private static readonly string Found = Success(new { ID = 101, Code, Org = new { Code = Org } });
    private static string Success(params object[] rows) => JsonSerializer.Serialize(new { ResCode = 0, Success = true, Data = rows });

    [Fact]
    public async Task MasterHistoryReadsItemsInOneOrganizationWithoutReadingBomComponents()
    {
        using var stub = new ReadOnlyStub((_, _) => Success(new
        {
            ID = 101, Code = "03021000000", Org = new { Code = Org }, Name = "设备", SPECS = "P701791",
            MainItemCategory = new { Code = "0302" }, InventoryUOM = new { Code = "001" },
            Effective = new { IsEffective = true }
        }));
        using var http = new HttpClient(stub, disposeHandler: false);
        var api = new U9OpenApiClient(http, new(ReadOnly: true));
        var items = await api.ReadHistoricalHeaderItemsAsync(new("http://u9.invalid", "01", Org, "test", "test", "simulated"),
            ["P701791", "P701791-1"], default);
        Assert.Equal("03021000000", Assert.Single(items).U9ItemCode);
        Assert.Equal(1, stub.Logins);
        var request = Assert.Single(stub.Requests);
        Assert.Equal(Identity, request.Key);
        var filters = request.Payload.GetProperty("Filters").EnumerateArray().ToArray();
        Assert.Equal(Org, filters[0].GetProperty("Value").GetString());
        Assert.Equal("SPECS", filters[1].GetProperty("Field").GetString());
        Assert.Equal("P701791,P701791-1", filters[1].GetProperty("Value").GetString());
    }

    [Fact]
    public async Task MissingItemChecksAbsenceInSameOrganizationOnly()
    {
        using var stub = new ReadOnlyStub((_, _) => Empty);
        Assert.Empty((await ProbeAsync(stub, null)).References);
        Assert.Equal(Identity, Assert.Single(stub.Requests).Key);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MissingCodeAlsoChecksOriginalIdForRenumberedItems(bool renamed)
    {
        using var stub = new ReadOnlyStub((_, body) => renamed &&
            body.GetProperty("Filters")[1].GetProperty("Field").GetString() == "ID"
                ? Success(new { ID = 101, Code = "NEW", Org = new { Code = Org } }) : Empty);
        if (renamed)
            await Assert.ThrowsAsync<PdmRuleException>(() => ProbeAsync(stub, null, mappedId: "101"));
        else
            Assert.Empty((await ProbeAsync(stub, null, mappedId: "101")).References);
        Assert.Equal(2, stub.Requests.Count);
        var byId = stub.Requests.Last().Payload.GetProperty("Filters")[1];
        Assert.Equal("ID", byId.GetProperty("Field").GetString());
        Assert.Equal("101", byId.GetProperty("Value").GetString());
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("other-id")]
    [InlineData("other-item")]
    [InlineData("other-org")]
    [InlineData("duplicate")]
    [InlineData("unexpected")]
    public async Task NeverProceedsOnMismatchedOrAmbiguousIdentity(string invalid)
    {
        object item = new { ID = 101, Code, Org = new { Code = Org } };
        using var stub = new ReadOnlyStub((_, _) => invalid switch
        {
            "missing" => Empty,
            "other-id" => Success(new { ID = 999, Code, Org = new { Code = Org } }),
            "other-item" => Success(new { ID = 101, Code = Code + "1", Org = new { Code = Org } }),
            "other-org" => Success(new { ID = 101, Code, Org = new { Code = "8" } }),
            "duplicate" => Success(item, new { ID = 102, Code, Org = new { Code = Org } }),
            _ => Found
        });
        await Assert.ThrowsAsync<PdmRuleException>(() => ProbeAsync(stub, invalid == "unexpected" ? null : "101"));
        Assert.Single(stub.Requests);
    }

    [Fact]
    public async Task UnreferencedItemScopesAllReadsAndReusesAuthenticatedSession()
    {
        using var stub = new ReadOnlyStub((key, _) => key == Identity ? Found : Empty);
        Assert.Empty((await ProbeAsync(stub)).References);
        Assert.Equal(10, stub.Requests.Count);
        Assert.Equal(10, stub.Requests.Select(r => r.Key).Distinct().Count());
        Assert.InRange(stub.Peak, 1, 3);
        foreach (var (key, body) in stub.Requests)
        {
            if (key == U9BomContract.QueryPath)
            {
                Assert.Equal(Org, body[0].GetProperty("Org").GetProperty("Code").GetString());
                Assert.Equal(Code, body[0].GetProperty("ItemMaster").GetProperty("Code").GetString());
                Assert.False(body[0].TryGetProperty("BOMVersionCode", out _));
            }
            else if (key == U9MaterialContract.InventoryQueryPath)
            {
                Assert.Equal(Org, body.GetProperty("Org").GetString());
                Assert.Equal(Code, body.GetProperty("ItemCode").GetString());
            }
            else
            {
                var filters = body.GetProperty("Filters").EnumerateArray().ToArray();
                Assert.Equal(2, filters.Length);
                Assert.All(filters, f => Assert.Equal("eq", f.GetProperty("Operator").GetString()));
                Assert.Equal(Org, filters[0].GetProperty("Value").GetString());
                Assert.EndsWith("Org.Code", filters[0].GetProperty("Field").GetString());
                Assert.Equal(Code, filters[1].GetProperty("Value").GetString());
                if (key == Components) Assert.Equal("ItemMaster.Code", filters[1].GetProperty("Field").GetString());
            }
        }
    }

    [Fact]
    public async Task IncludesEmptyMotherOlderParentsInactiveOrdersInventoryAndIssueRecords()
    {
        using var stub = new ReadOnlyStub((key, _) => key switch
        {
            Identity => Found,
            U9BomContract.QueryPath => Success(new { m_itemMaster = new { m_iD = 101, m_code = Code },
                m_org = new { m_code = Org }, m_bOMVersionCode = "V9", m_bOMComponents = Array.Empty<object>() }),
            Components => Success(new { ID = 7, ItemMaster = new { Code }, IsEffective = false,
                BOMMaster = new { Org = new { Code = Org }, ItemMaster = new { Code = "03021000000" }, BOMVersionCode = "A2" } }),
            Orders => Success(new { ID = 12, PurchaseOrder = new { Org = new { Code = Org }, DocNo = "PO0003" },
                ItemInfo = new { ItemCode = Code }, Status = 5 }),
            Issue => Success(new { ID = 33, MaterialDeliveryDoc = new { Org = new { Code = Org }, DocNo = "LL0008" },
                ItemInfo = new { Code } }),
            U9MaterialContract.InventoryQueryPath => Success(new { m_itemCode = Code, m_orgCode = Org, m_whName = "主库", m_storeQty = 0 }),
            _ => Empty
        });
        var references = (await ProbeAsync(stub)).References;
        Assert.Equal(5, references.Count);
        foreach (var text in new[] { "V9", "03021000000（A2）", "PO0003", "LL0008", "主库" })
            Assert.Contains(references, r => r.Contains(text, StringComparison.Ordinal));
    }

    [Fact]
    public async Task PaginatesDocumentHistoryAndShowsDistinctDocumentsAcrossAllSources()
    {
        using var stub = new ReadOnlyStub((key, body) => key switch
        {
            Identity => Found,
            Orders when body.GetProperty("PageIndex").GetInt32() == 1 => Success(Enumerable.Range(1, 200)
                .Select(n => (object)new { ID = n, PurchaseOrder = new { Org = new { Code = Org }, DocNo = "PO0001" },
                    ItemInfo = new { ItemCode = Code } }).ToArray()),
            Orders => Success(new { ID = 201, PurchaseOrder = new { Org = new { Code = Org }, DocNo = "PO0002" },
                ItemInfo = new { ItemCode = Code } }),
            "UFIDA.U9.PR.PurchaseRequest.PRLine" => Success(new { ID = 1, PR = new { Org = new { Code = Org }, DocNo = "PR1" },
                ItemInfo = new { ItemCode = Code } }),
            "UFIDA.U9.PM.Rcv.RcvLine" => Success(new { ID = 1, Receivement = new { Org = new { Code = Org }, DocNo = "RC1" },
                ItemInfo = new { ItemCode = Code } }),
            "UFIDA.U9.InvDoc.MiscShip.MiscShipmentL" => Success(new { ID = 1, MiscShip = new { Org = new { Code = Org }, DocNo = "MS1" },
                ItemInfo = new { ItemCode = Code } }),
            "UFIDA.U9.InvDoc.TransferForm.TransferFormSL" => Success(new { ID = 1,
                TransferFormL = new { TransferForm = new { Org = new { Code = Org }, DocNo = "TF1" } }, ItemInfo = new { ItemCode = Code } }),
            _ => Empty
        });
        var references = (await ProbeAsync(stub)).References;
        Assert.Equal(5, references.Count);
        Assert.Equal(11, stub.Requests.Count);
        foreach (var label in new[] { "PO0001、PO0002", "PR1", "RC1", "MS1", "TF1" })
            Assert.Contains(references, r => r.Contains(label, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(Identity, """{"ResCode":0}""")]
    [InlineData(Components, """{"ResCode":402,"Message":"token expired"}""")]
    [InlineData(Orders, """{"ResCode":0,"Data":[{"ID":1}]}""")]
    [InlineData(U9MaterialContract.InventoryQueryPath, """{"ResCode":0,"Data":null}""")]
    [InlineData(U9MaterialContract.InventoryQueryPath, """{"ResCode":0,"Data":[{}]}""")]
    [InlineData(U9MaterialContract.InventoryQueryPath, """{"ResCode":0,"Data":[{"ItemCode":"02011000000","OrgCode":"8"}]}""")]
    [InlineData(U9BomContract.QueryPath, """{"ResCode":0,"Data":[]}""", true)]
    [InlineData(U9BomContract.QueryPath, """{"ResCode":0,"Success":false,"Data":[]}""")]
    [InlineData(U9BomContract.QueryPath, """{"ResCode":0,"Data":[{"Org":{"Code":"7"},"ItemMaster":{"Code":"other"}}]}""")]
    public async Task IncompleteOrMismatchedRowsBlockDeletion(string key, string json, bool httpError = false)
    {
        using var stub = new ReadOnlyStub((target, _) => target == key ? json : target == Identity ? Found : Empty,
            httpError ? key : null);
        var error = await Assert.ThrowsAsync<PdmRuleException>(() => ProbeAsync(stub));
        Assert.DoesNotContain("token expired", error.Message);
    }

    [Fact]
    public async Task CancellationStopsAdditionalChecks()
    {
        using var source = new CancellationTokenSource();
        using var stub = new ReadOnlyStub((_, _) => { source.Cancel(); return Found; });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ProbeAsync(stub, ct: source.Token));
        Assert.Single(stub.Requests);
    }

    private static async Task<U9BomHeaderReferences> ProbeAsync(ReadOnlyStub handler, string? id = "101", CancellationToken ct = default,
        string? mappedId = null)
    {
        using var http = new HttpClient(handler, disposeHandler: false);
        return await new U9OpenApiClient(http).QueryBomHeaderReferencesAsync("http://u9.invalid", "test-token", Org, Code, id, ct, mappedId);
    }

    private sealed class ReadOnlyStub(Func<string, JsonElement, string> read, string? httpFailure = null) : HttpMessageHandler
    {
        public readonly ConcurrentQueue<(string Key, JsonElement Payload)> Requests = new();
        public int Peak;
        public int Logins;
        private int active;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.RequestUri!.AbsolutePath == "/webapi/OAuth2/AuthLogin")
            {
                Assert.Equal(HttpMethod.Get, request.Method);
                Interlocked.Increment(ref Logins);
                return new(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"ResCode":0,"Data":{"Token":"test-token"}}""", Encoding.UTF8, "application/json")
                };
            }
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("test-token", request.Headers.GetValues("token").Single());
            var path = request.RequestUri!.AbsolutePath;
            Assert.Contains(path, new[] { "/webapi/CommonEntity/Query", U9BomContract.QueryPath, U9MaterialContract.InventoryQueryPath });
            using var document = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            var body = document.RootElement;
            var key = path == "/webapi/CommonEntity/Query" ? body.GetProperty("EntityFullName").GetString()! : path;
            Requests.Enqueue((key, body.Clone()));
            var count = Interlocked.Increment(ref active);
            lock (Requests) Peak = Math.Max(Peak, count);
            await Task.Yield();
            Interlocked.Decrement(ref active);
            return new(key == httpFailure ? HttpStatusCode.Forbidden : HttpStatusCode.OK)
            {
                Content = new StringContent(read(key, body), Encoding.UTF8, "application/json")
            };
        }
    }
}
