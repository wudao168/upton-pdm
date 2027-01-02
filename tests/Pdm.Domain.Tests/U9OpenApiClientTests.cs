using System.Net;
using System.Text;
using System.Text.Json;
using Upton.Pdm.Application;
using Upton.Pdm.Infrastructure;

namespace Upton.Pdm.Domain.Tests;

public sealed class U9OpenApiClientTests
{
    [Fact]
    public async Task BomValidity_ReadsUniqueCodesInBatchesWithinOrganization()
    {
        var codes = Enumerable.Range(1, 51).Select(i => i.ToString("D11")).ToArray();
        string Page(IEnumerable<string> items) => JsonSerializer.Serialize(new
        {
            ResCode = 0,
            Data = items.Select(code => new { Code = code, Org = new { Code = "7" },
                Effective = new { IsEffective = true, EffectiveDate = "2020-01-01 00:00:00", DisableDate = "9999-12-31 23:59:59" } })
        });
        var handler = new SequenceHandler(Page(codes.Take(50)), Page(codes.Skip(50)));
        using var http = new HttpClient(handler);
        var result = await new U9OpenApiClient(http).QueryBomItemValidityAsync(
            "http://u9.example.test/U9", "token", "7", [.. codes, codes[0]], default);
        Assert.Equal(51, result.Count);
        Assert.Equal(2, handler.Requests.Count);
        Assert.All(result.Values, item => Assert.Equal(new U9BomItemValidity(new(2020, 1, 1), DateOnly.MaxValue), item));
        Assert.All(handler.Requests, (request, index) =>
        {
            Assert.EndsWith("/webapi/CommonEntity/Query", request.Url);
            using var json = JsonDocument.Parse(request.Body);
            var filters = json.RootElement.GetProperty("Filters");
            Assert.Equal(2, filters.GetArrayLength());
            Assert.Equal("Org.Code", filters[0].GetProperty("Field").GetString());
            Assert.Equal("7", filters[0].GetProperty("Value").GetString());
            Assert.Equal("Code", filters[1].GetProperty("Field").GetString());
            Assert.Equal(index == 0 ? "in" : "eq", filters[1].GetProperty("Operator").GetString());
            Assert.Equal(string.Join(',', codes.Skip(50 * index).Take(50)), filters[1].GetProperty("Value").GetString());
        });
    }

    [Fact]
    public async Task BomValidity_DelimiterInCodeIsNotAList()
    {
        string Page(string code) => JsonSerializer.Serialize(new { ResCode = 0, Data = new[] { new {
            Code = code, Org = new { Code = "7" }, Effective = new { IsEffective = true,
                EffectiveDate = "2000-01-01 00:00:00", DisableDate = "9999-12-31 00:00:00" } } } });
        var handler = new SequenceHandler(Page("A,B"), Page("C"));
        using var http = new HttpClient(handler);
        var result = await new U9OpenApiClient(http).QueryBomItemValidityAsync(
            "http://u9.example.test/U9", "token", "7", ["A,B", "C"], default);
        Assert.Equal(2, result.Count);
        using var body = JsonDocument.Parse(handler.Requests.First().Body);
        var filter = body.RootElement.GetProperty("Filters")[1];
        Assert.Equal("eq", filter.GetProperty("Operator").GetString());
        Assert.Equal("A,B", filter.GetProperty("Value").GetString());
    }

    [Theory]
    [InlineData(null, "7", 1, "缺少料号")]
    [InlineData("OTHER", "7", 1, "查询范围外")]
    [InlineData("02011000003", "8", 1, "与组织 7 不符")]
    [InlineData("02011000003", null, 1, "组织缺失")]
    [InlineData("02011000003", "7", 2, "重复返回料号 02011000003")]
    [InlineData("02011000003", "7", 0, "未返回料号 02011000003")]
    public async Task BomValidity_ExplainsWhyTheBatchIsRejected(string? code, string? org, int count, string reason)
    {
        var row = new { Code = code, Org = new { Code = org }, Effective = new { IsEffective = true,
            EffectiveDate = "2020-01-01", DisableDate = "9999-12-31" } };
        using var http = new HttpClient(new RecordingHandler(JsonSerializer.Serialize(new {
            ResCode = 0, TotalCount = count, Data = Enumerable.Repeat(row, count) })));
        var error = await Assert.ThrowsAsync<PdmRuleException>(() => new U9OpenApiClient(http)
            .QueryBomItemValidityAsync("http://u9.example.test/U9", "token", "7", ["02011000003"], default));
        Assert.Contains(reason, error.Message);
    }

    [Theory]
    [InlineData("8", true, "2020-01-01", "9999-12-31", 1)]
    [InlineData("7", false, "2020-01-01", "9999-12-31", 1)]
    [InlineData("7", true, "", "9999-12-31", 1)]
    [InlineData("7", true, "2020-01-01", "2019-12-31", 1)]
    [InlineData("7", true, "2020-01-01", "9999-12-31", 0)]
    [InlineData("7", true, "2020-01-01", "9999-12-31", 2)]
    public async Task BomValidity_IncompleteAmbiguousOrInactiveStopsWrite(string org, bool enabled, string start, string end, int count)
    {
        var row = new { Code = "02011000003", Org = new { Code = org },
            Effective = new { IsEffective = enabled, EffectiveDate = start, DisableDate = end } };
        using var http = new HttpClient(new RecordingHandler(JsonSerializer.Serialize(new { ResCode = 0, Data = Enumerable.Repeat(row, count) })));
        await Assert.ThrowsAsync<PdmRuleException>(() => new U9OpenApiClient(http)
            .QueryBomItemValidityAsync("http://u9.example.test/U9", "token", "7", ["02011000003"], default));
    }

    [Theory]
    [InlineData("""{"ResCode":0}""")]
    [InlineData("""{"ResCode":0,"Data":null}""")]
    [InlineData("""{"ResCode":0,"Data":" "}""")]
    [InlineData("""{"ResCode":0,"Success":false,"Data":[]}""")]
    public async Task BomQuery_MissingDataDoesNotProveAbsence(string response)
    {
        var client = new U9OpenApiClient(new HttpClient(new RecordingHandler(response)));
        await Assert.ThrowsAsync<U9BomReviewRequiredException>(() =>
            client.QueryBomsAsync("http://u9.example.test/U9", U9BomContract.QueryPath, "token", "[]", default));
    }

    [Fact]
    public async Task StockPlanningReadsChineseAndNumericOptionsAndDistinguishesBlankFromMissing()
    {
        var handler = new SequenceHandler("""
            {"ResCode":0,"Data":[
            {"ID":"1","Code":"stocked","Org":{"Code":"7"},"Effective":{"IsEffective":true},"InventoryInfo":{"SafetyStockQty":10,"InventoryPlanningMethod":"再订货点法","InventoryPlanTime":"即时规划","IsRequiredShipperSupply":"True","SupplyMethod":"按需求和上限/再订货量的较大量补货"}},
            {"ID":"2","Code":"mrp","Org":{"Code":"7"},"Effective":{"IsEffective":true},"InventoryInfo":{"SafetyStockQty":0,"InventoryPlanningMethod":"MRP规划","InventoryPlanTime":"","IsRequiredShipperSupply":false,"SupplyMethod":""}},
            {"ID":"3","Code":"numeric","Org":{"Code":"7"},"Effective":{"IsEffective":true},"InventoryInfo":{"SafetyStockQty":10,"InventoryPlanningMethod":1,"InventoryPlanTime":0,"IsRequiredShipperSupply":"1","SupplyMethod":2}},
            {"ID":"4","Code":"missing","Org":{"Code":"7"},"Effective":{"IsEffective":true},"InventoryInfo":{"SafetyStockQty":0,"InventoryPlanningMethod":null,"InventoryPlanTime":null}}
            ]}
            """, "{\"ResCode\":0,\"Data\":[]}");
        var rows = (await new U9OpenApiClient(new HttpClient(handler)).QueryStockPlansAsync("http://u9.test", "token", "01", "7", DateTimeOffset.UtcNow, default))!;
        foreach (var code in new[] { "stocked", "numeric" })
        {
            var plan = rows.Single(item => item.MaterialCode == code);
            Assert.Equal(1, plan.InventoryPlanningMethod); Assert.Equal(0, plan.InventoryPlanTime);
            Assert.True(plan.IsRequiredShipperSupply); Assert.Equal(2, plan.SupplyMethod);
        }
        var mrp = rows.Single(item => item.MaterialCode == "mrp");
        Assert.Equal(4, mrp.InventoryPlanningMethod); Assert.Equal(-1, mrp.InventoryPlanTime);
        Assert.False(mrp.IsRequiredShipperSupply); Assert.Equal(-1, mrp.SupplyMethod);
        var missing = rows.Single(item => item.MaterialCode == "missing");
        Assert.Null(missing.InventoryPlanningMethod); Assert.Null(missing.InventoryPlanTime);
        Assert.Null(missing.IsRequiredShipperSupply); Assert.Null(missing.SupplyMethod);
        Assert.Contains("InventoryInfo.InventoryPlanTime", handler.Requests[0].Body);
        Assert.Contains("InventoryInfo.IsRequiredShipperSupply", handler.Requests[0].Body);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StockedPurchasesReadsRequisitionDatesAndLinksOrdersWithoutCountingCanceledOtherMaterialsOrOrganizations(bool unrelatedDelivery)
    {
        var handler = new SequenceHandler(
            """
            {"ResCode":0,"Data":[
            {"ID":"1","PR":{"Org":{"Code":"7"},"BusinessDate":"2026-10-26 00:00:00"},"ItemInfo":{"ItemCode":"M1"},"ReqQtyReqUOM":"400","ReqUOM":{"Code":"001"},"Status":"自然关闭"},
            {"ID":"2","PR":{"Org":{"Code":"7"},"BusinessDate":"2026-07-26 00:00:00"},"ItemInfo":{"ItemCode":"M2"},"ReqQtyReqUOM":"25","ReqUOM":{"Code":"001"},"Status":"已核准"},
            {"ID":"3","PR":{"Org":{"Code":"7"},"BusinessDate":"2026-07-25 00:00:00"},"ItemInfo":{"ItemCode":"M1"},"ReqQtyReqUOM":"99","Status":"已核准"},
            {"ID":"4","PR":{"Org":{"Code":"8"},"BusinessDate":"2026-10-26 00:00:00"},"ItemInfo":{"ItemCode":"M1"}},
            {"ID":"5","PR":{"Org":{"Code":"7"},"BusinessDate":"2026-10-26 00:00:00"},"ItemInfo":{"ItemCode":"M1"},"Cancel":{"Canceled":"True"},"Status":"已核准"}] }
            """,
            """
            {"ResCode":0,"Data":[
            {"ID":"10","PurchaseOrder":{"Org":{"Code":"7"}},"ItemInfo":{"ItemCode":"M1"},"SrcDocInfo":{"SrcDocLine":{"EntityID":"1"}},"PurQtyTU":"100","TotalRecievedQtyTU":"100","TradeUOM":{"Code":"001"},"Status":"自然关闭"},
            {"ID":"11","PurchaseOrder":{"Org":{"Code":"7"}},"ItemInfo":{"ItemCode":"M1"},"SrcDocInfo":{"SrcDocLine":{"EntityID":"1"}},"PurQtyTU":"300","TotalRecievedQtyTU":"20","TradeUOM":{"Code":"001"},"Status":"已核准"},
            {"ID":"12","PurchaseOrder":{"Org":{"Code":"8"}},"ItemInfo":{"ItemCode":"M1"},"SrcDocInfo":{"SrcDocLine":{"EntityID":"1"}},"Status":"已核准"},
            {"ID":"13","PurchaseOrder":{"Org":{"Code":"7"}},"ItemInfo":{"ItemCode":"M2"},"SrcDocInfo":{"SrcDocLine":{"EntityID":"1"}},"Status":"已核准"},
            {"ID":"14","PurchaseOrder":{"Org":{"Code":"7"}},"ItemInfo":{"ItemCode":"M1"},"SrcDocInfo":{"SrcDocLine":{"EntityID":"1"}},"Cancel":{"Canceled":"True"},"Status":"已核准"}] }
            """,
            unrelatedDelivery ? """{"ResCode":0,"Data":[{"ID":"102","POLine":{"ID":"10"},"PlanArriveDate":"2030-12-01 00:00:00"}]}""" :
            """
            {"ResCode":0,"Data":[
            {"ID":"100","POLine":{"ID":"11"},"PlanArriveDate":"2026-11-01 00:00:00","DeliveryDate":"2026-10-30 00:00:00"},
            {"ID":"101","POLine":{"ID":"11"},"DeliveryDate":"2026-11-03 00:00:00"}]}
            """);
        using var http = new HttpClient(handler);
        var read = new U9OpenApiClient(http).QueryStockedPurchasesAsync("http://u9.example.test/U9", "token", "7",
            ["M1", "M2"], new(2026, 7, 26), new(2026, 10, 26), default);
        if (unrelatedDelivery)
        {
            var error = await Assert.ThrowsAsync<PdmRuleException>(() => read);
            Assert.Contains("交期查询返回范围外", error.Message);
            return;
        }
        var rows = (await read)!;
        using var shipment = JsonDocument.Parse(handler.Requests[2].Body);
        Assert.Equal("11", shipment.RootElement.GetProperty("Filters")[0].GetProperty("Value").GetString());
        Assert.Equal(2, rows.Count); Assert.Equal(400, rows[0].PurchaseQuantity); Assert.Equal(120, rows[0].ArrivedQuantity);
        Assert.Equal(25, rows[1].RequestedQuantity); Assert.Equal(0, rows[1].PurchaseQuantity);
        Assert.Equal(new DateOnly(2026, 11, 3), rows[0].ExpectedArrivalDate); Assert.Null(rows[1].ExpectedArrivalDate);
        using var request = JsonDocument.Parse(handler.Requests[0].Body);
        var dates = request.RootElement.GetProperty("Filters")[1]; Assert.Equal("in", dates.GetProperty("Operator").GetString());
        Assert.StartsWith("2026-07-26 00:00:00,", dates.GetProperty("Value").GetString());
        Assert.EndsWith("2026-10-26 00:00:00", dates.GetProperty("Value").GetString());
        Assert.All(handler.Requests, item => Assert.DoesNotContain("SqlString", item.Body));
    }

    [Fact]
    public async Task StockPlans_ReadsAllPagesIncludingZeroAndInactive_ButRejectsOtherOrganizationsAndMissingFields()
    {
        var rows = new[] {
            new { ID = "1", Code = "positive", Org = new { Code = "7" }, Effective = new { IsEffective = "True" }, InventoryInfo = new { SafetyStockQty = "15.000", ReorderQty = "50" } },
            new { ID = "2", Code = "zero", Org = new { Code = "7" }, Effective = new { IsEffective = "True" }, InventoryInfo = new { SafetyStockQty = "0", ReorderQty = "50" } },
            new { ID = "3", Code = "inactive", Org = new { Code = "7" }, Effective = new { IsEffective = "False" }, InventoryInfo = new { SafetyStockQty = "15", ReorderQty = "50" } },
            new { ID = "4", Code = "positive", Org = new { Code = "8" }, Effective = new { IsEffective = "True" }, InventoryInfo = new { SafetyStockQty = "99", ReorderQty = "50" } },
            new { ID = "5", Code = "missing", Org = new { Code = "7" }, Effective = new { IsEffective = "True" }, InventoryInfo = new { SafetyStockQty = "", ReorderQty = "50" } }
        };
        var handler = new SequenceHandler(JsonSerializer.Serialize(new { ResCode = 0, Data = rows }), "{\"ResCode\":0,\"Data\":[]}");
        var result = (await new U9OpenApiClient(new HttpClient(handler)).QueryStockPlansAsync("http://u9.test", "token", "01", "7", DateTimeOffset.UtcNow, default))!;
        Assert.Equal(3, result.Count);
        Assert.Single(result, plan => plan.IsStocked);
        Assert.Equal(15, result.Single(plan => plan.MaterialCode == "positive").SafetyStockQuantity);
        Assert.All(handler.Requests, request => { Assert.Contains("Org.Code", request.Body); Assert.DoesNotContain("\"gt\"", request.Body); });
    }

    [Fact]
    public async Task StockPlans_FailedOrRepeatedPagesDoNotReturnPartialSnapshot()
    {
        const string page = "{\"ResCode\":0,\"Data\":[{\"ID\":\"1\",\"Code\":\"A\",\"Org\":{\"Code\":\"7\"},\"Effective\":{\"IsEffective\":true},\"InventoryInfo\":{\"SafetyStockQty\":10}}]}";
        foreach (var last in new[] { page, "{\"ResCode\":500,\"Data\":\"secret must not escape\"}" })
        {
            var client = new U9OpenApiClient(new HttpClient(new SequenceHandler(page, last)));
            var error = await Assert.ThrowsAsync<PdmRuleException>(() => client.QueryStockPlansAsync("http://u9.test", "token", "01", "7", DateTimeOffset.UtcNow, default));
            Assert.DoesNotContain("secret", error.Message);
        }
    }
    [Fact]
    public async Task Authenticate_UsesOneStepOAuthAndReturnsDataToken()
    {
        var handler = new RecordingHandler("""{"ResCode":0,"Data":"token-123"}""");
        var client = new U9OpenApiClient(new HttpClient(handler));

        var result = await client.AuthenticateAsync(new(
            "http://u9.example.test/U9", "01", "7", "00004", "PDM", "secret-value"), default);

        Assert.Equal("token-123", result.Token);
        Assert.Equal(HttpMethod.Get, handler.RequestMethod);
        Assert.Contains("/U9/webapi/OAuth2/AuthLogin", handler.RequestUri);
        Assert.Contains("userCode=00004", handler.RequestUri);
        Assert.Contains("entcode=01", handler.RequestUri);
        Assert.Contains("orgcode=7", handler.RequestUri);
        Assert.Contains("clientid=PDM", handler.RequestUri);
    }

    [Fact]
    public async Task PostBatch_SendsTokenHeaderAndParsesSerializedPerRowResults()
    {
        var rows = JsonSerializer.Serialize<object[]>(
        [
            new { m_isSucess = true, ItemID = "1001", ItemCode = "EL-001" },
            new { m_isSucess = false, m_errorMsg = "单位不存在" }
        ]);
        var response = JsonSerializer.Serialize(new { ResCode = 0, Data = rows });
        var handler = new RecordingHandler(response);
        var client = new U9OpenApiClient(new HttpClient(handler));

        var result = await client.PostBatchAsync(
            "http://u9.example.test/U9", "/webapi/ItemMaster/Create", "token-123", "[{\"Code\":\"EL-001\"}]", default);

        Assert.Equal(0, result.ResponseCode);
        Assert.Equal("token-123", handler.Token);
        Assert.Equal(HttpMethod.Post, handler.RequestMethod);
        Assert.Collection(result.Rows,
            row => Assert.Equal((true, "1001", "EL-001"), (row.IsSuccess, row.U9ItemId, row.U9ItemCode)),
            row => Assert.Equal((false, "单位不存在"), (row.IsSuccess, row.ErrorMessage)));
    }

    [Fact]
    public async Task Authenticate_DoesNotExposeSecretWhenU9RejectsTheRequest()
    {
        var handler = new RecordingHandler("""{"ResCode":503,"ResMsg":"登录失败"}""");
        var client = new U9OpenApiClient(new HttpClient(handler));

        var exception = await Assert.ThrowsAsync<PdmRuleException>(() => client.AuthenticateAsync(new(
            "http://u9.example.test/U9", "01", "7", "00004", "PDM", "never-log-this"), default));

        Assert.Contains("ResCode=503", exception.Message);
        Assert.DoesNotContain("never-log-this", exception.Message);
    }

    [Fact]
    public async Task QueryItems_ParsesOfficialItemMasterDtoFields()
    {
        var rows = JsonSerializer.Serialize<object[]>(
        [
            new
            {
                m_iD = 1001L, m_code = "010100001", m_name = "气缸", m_sPECS = "CDQ2B32-100",
                MainItemCategory = new { Code = "0101", Name = "电气外购件" },
                InventoryUOM = new { Code = "001", Name = "个" },
                TradeMark = new { Code = "OMRON", Name = "欧姆龙" },
                Description = "测试备注",
                Weight = 0.15m,
                WeightUom = new { Code = "KG", Name = "千克" },
                DescFlexField = new { PubDescSeg1 = "https://shop.example.test/item/010100001" },
                ItemFormAttribute = 9
            }
        ]);
        var handler = new RecordingHandler(JsonSerializer.Serialize(new { ResCode = 0, Data = rows }));
        var client = new U9OpenApiClient(new HttpClient(handler));

        var result = await client.QueryItemsAsync(
            "http://u9.example.test/U9",
            U9MaterialContract.QueryPath,
            "token-123",
            "[{\"ItemMaster\":{\"Code\":\"010100001\"}}]",
            default);

        Assert.Equal(0, result.ResponseCode);
        var item = Assert.Single(result.Items);
        Assert.Equal(("1001", "010100001"), (item.U9ItemId, item.U9ItemCode));
        Assert.Equal(("气缸", "CDQ2B32-100"), (item.U9ItemName, item.U9Specification));
        Assert.Equal(("0101", "电气外购件", "001", 9),
            (item.U9CategoryCode, item.U9CategoryName, item.U9UnitCode, item.U9ItemFormAttribute));
        Assert.Equal("欧姆龙", item.U9Brand);
        Assert.Equal("测试备注", item.U9Description);
        Assert.Equal((0.15m, "KG", "https://shop.example.test/item/010100001"),
            (item.U9Weight, item.U9WeightUnitCode, item.U9PurchaseLink));
        Assert.Equal("token-123", handler.Token);
        Assert.Contains(U9MaterialContract.QueryPath, handler.RequestUri);
    }

    [Fact]
    public async Task QueryInventory_ParsesWarehouseProjectAndQuantityFields()
    {
        var rows = JsonSerializer.Serialize<object[]>(
        [
            new
            {
                m_orgCode = "7",
                m_itemCode = "01020141559",
                m_itemName = "LED背光板",
                m_itemSPECS = "60W5件套",
                m_whCode = "01",
                m_whName = "1号常备仓",
                m_binCode = "A-01",
                m_binName = "A区01位",
                m_storageType = "可用",
                m_projectCode = "P700005",
                m_projectName = "测试项目",
                m_seiBanNo = "P700005-6",
                m_storeQty = 16m,
                m_canUseQty = 15m,
                m_reservQty = 1m,
                m_notUseQty = 0m
            }
        ]);
        var handler = new RecordingHandler(JsonSerializer.Serialize(new { ResCode = 0, Success = true, Data = rows }));
        var client = new U9OpenApiClient(new HttpClient(handler));

        var result = await client.QueryInventoryAsync(
            "http://u9.example.test/U9",
            "/webapi/Invtrans/QueryQohAndAvailable",
            "token-123",
            "7",
            "01020141559",
            default);

        Assert.True(result.Success);
        var row = Assert.Single(result.Rows);
        Assert.Equal(("01", "1号常备仓", "01020141559", "LED背光板", "60W5件套"),
            (row.WarehouseCode, row.WarehouseName, row.MaterialCode, row.ItemName, row.Specification));
        Assert.Equal(("P700005", "测试项目", "P700005-6"),
            (row.ProjectCode, row.ProjectName, row.Subproject));
        Assert.Equal((16m, 15m, 1m, 0m),
            (row.StockQuantity, row.AvailableQuantity, row.ReservedQuantity, row.UnavailableQuantity));
        Assert.Equal("token-123", handler.Token);
        Assert.Contains("/webapi/Invtrans/QueryQohAndAvailable", handler.RequestUri);
    }

    [Fact]
    public async Task QueryProcurement_ParsesPrAndPoRows_WithoutFinancialFields()
    {
        var rows = JsonSerializer.Serialize<object[]>(
        [
            new
            {
                OrganizationCode = "7", RecordKind = "pr", LineId = "101", SourcePrLineId = "101",
                DocumentNumber = "PR2601130042", LineNumber = 10, LineStatus = 2, IsCanceled = false,
                BusinessDate = "2026-01-13", MaterialCode = "01020000089", ItemName = "接头",
                SourceCreatedAt = "2026-01-12T09:30:00+08:00",
                Specification = "HG-10-16MM", Brand = "UPTON", ProjectCode = "P701911",
                ProjectName = "88扁管手动封堵工装", Subproject = "P701911-1",
                RequestedQuantity = 4m, ApprovedQuantity = 4m, PurchaseQuantity = 0m, ArrivedQuantity = 0m,
                DeliveryDate = "2026-01-20"
            },
            new
            {
                OrganizationCode = "7", RecordKind = "po", LineId = "202", SourcePrLineId = "101",
                DocumentNumber = "PO2601130099", LineNumber = 10, LineStatus = 3, IsCanceled = false,
                BusinessDate = "2026-01-14", MaterialCode = "01020000089", ItemName = "接头",
                BuyerName = "孟丹",
                Specification = "HG-10-16MM", Brand = "UPTON", ProjectCode = "P701911",
                ProjectName = "88扁管手动封堵工装", Subproject = "P701911-1",
                RequestedQuantity = 0m, ApprovedQuantity = 0m, PurchaseQuantity = 4m, ArrivedQuantity = 2m,
                PurchaseRemark = "分批到货", DeliveryDate = "2026-01-25", LatestDeliveryDate = "2026-01-28"
            }
        ]);
        var handler = new RecordingHandler(JsonSerializer.Serialize(new { ResCode = 0, Success = true, Data = rows }));
        var client = new U9OpenApiClient(new HttpClient(handler));

        var result = await client.QueryProcurementAsync(
            "http://u9.example.test/U9", "/webapi/QueryCommon/QueryInfoBySql", "token-123", "7",
            ["P701911", "P701911-1"], default);

        Assert.True(result.Success);
        Assert.Collection(result.Rows,
            requisition => Assert.Equal(("PR", "101", "PR2601130042", 4m),
                (requisition.RecordKind, requisition.LineId, requisition.DocumentNumber, requisition.RequestedQuantity)),
            order =>
            {
                Assert.Equal(("PO", "101", "PO2601130099", 4m, 2m),
                    (order.RecordKind, order.SourcePrLineId, order.DocumentNumber, order.PurchaseQuantity, order.ArrivedQuantity));
                Assert.Equal("分批到货", order.PurchaseRemark);
                Assert.Equal(new DateTime(2026, 1, 28), order.LatestDeliveryDate?.DateTime);
            });
        Assert.Contains("PM_POShipLine", handler.RequestBody);
        Assert.Equal(DateTimeOffset.Parse("2026-01-12T09:30:00+08:00"), result.Rows[0].SourceCreatedAt);
        Assert.Equal("孟丹", result.Rows[1].BuyerName);
        Assert.Contains("line.CreatedOn AS SourceCreatedAt", handler.RequestBody);
        using var sqlRequest = JsonDocument.Parse(handler.RequestBody!);
        Assert.Contains("buyer.ID=po.PurOper", sqlRequest.RootElement.GetProperty("SqlString").GetString());
        Assert.Contains("SrcDocInfo_SrcDocLine_EntityID", handler.RequestBody);
        Assert.DoesNotContain("OrderPrice", handler.RequestBody, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("TaxRate", handler.RequestBody, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("TotalMny", handler.RequestBody, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("line.ConfirmDate,line.RcvQtyTU,unit.Name", sqlRequest.RootElement.GetProperty("SqlString").GetString());
        Assert.Contains("issue.ConfirmDate,line.IssuedQtyUOM,unit.Name", sqlRequest.RootElement.GetProperty("SqlString").GetString());
        Assert.Contains("misc.BusinessDate,line.StoreUOMQty,unit.Name", sqlRequest.RootElement.GetProperty("SqlString").GetString());
        Assert.Contains("issue.IssueType=0", sqlRequest.RootElement.GetProperty("SqlString").GetString());
        Assert.Contains("misc.Status=2", sqlRequest.RootElement.GetProperty("SqlString").GetString());
        Assert.Contains("receiptType.Code='RCV01'", sqlRequest.RootElement.GetProperty("SqlString").GetString());
        Assert.Contains("receiptPoLine.ID=line.SrcPO_SrcDocLine_EntityID", sqlRequest.RootElement.GetProperty("SqlString").GetString());
        Assert.Contains("receiptPo.Org=receipt.Org", sqlRequest.RootElement.GetProperty("SqlString").GetString());
        Assert.Contains("InvDoc_TransferFormSL child ON child.TransferFormL=parent.ID", sqlRequest.RootElement.GetProperty("SqlString").GetString());
        Assert.Contains("parent.TransferFormType=0 AND child.TransferFormType=1", sqlRequest.RootElement.GetProperty("SqlString").GetString());
        Assert.Contains("COALESCE(parent.Project,0)<>COALESCE(child.Project,0)", sqlRequest.RootElement.GetProperty("SqlString").GetString());
        Assert.Contains("COALESCE(parent.SeibanCode,'')<>COALESCE(child.SeibanCode,'')", sqlRequest.RootElement.GetProperty("SqlString").GetString());
        Assert.Contains("transfer.Status=2 AND COALESCE(transfer.Cancel_Canceled,0)=0", sqlRequest.RootElement.GetProperty("SqlString").GetString());
        Assert.Contains("transfer.BusinessDate,child.StoreUOMQty,unit.Name", sqlRequest.RootElement.GetProperty("SqlString").GetString());
        Assert.Contains("project.ID=child.Project", sqlRequest.RootElement.GetProperty("SqlString").GetString());
        Assert.Contains("applyLine.ID=line.SourceDoc_SrcDocLine_EntityID", sqlRequest.RootElement.GetProperty("SqlString").GetString());
        Assert.Contains("applyLine.ItemInfo=line.ItemInfo", sqlRequest.RootElement.GetProperty("SqlString").GetString());
        Assert.Contains("applyDoc.Org=issue.Org", sqlRequest.RootElement.GetProperty("SqlString").GetString());
        Assert.Contains("THEN applyLine.IssueOrgSeibanNo ELSE line.SeibanCode", sqlRequest.RootElement.GetProperty("SqlString").GetString());
        Assert.Contains("THEN 'DIRECT' ELSE 'ISSUE'", sqlRequest.RootElement.GetProperty("SqlString").GetString());
    }

    [Theory]
    [InlineData("RCV")]
    [InlineData("ISSUE")]
    [InlineData("MISC")]
    [InlineData("TRANSFER")]
    [InlineData("DIRECT")]
    public async Task QueryProcurement_ParsesWarehouseDateAndQuantityWithoutChangingTimezone(string kind)
    {
        var json = JsonSerializer.Serialize(new { ResCode = 0, Success = true, Data = new[] {
            new { RecordKind = kind, LineId = "123", DocumentNumber = "DOC1", MaterialCode = "00123",
                MovementDate = "2026-09-09T11:28:38", MovementQuantity = 2.5m, MovementUnit = "米", SourcePoLineId = "1002912015526078" }
        } });
        var client = new U9OpenApiClient(new HttpClient(new RecordingHandler(json)));
        var row = Assert.Single((await client.QueryProcurementAsync("http://u9.example.test/U9", "/webapi/QueryCommon/QueryInfoBySql", "token", "7", ["P1"], default)).Rows);
        Assert.Equal(DateTimeOffset.Parse("2026-09-09T11:28:38+08:00"), row.MovementDate);
        Assert.Equal(2.5m, row.MovementQuantity);
        Assert.Equal("米", row.MovementUnit);
        Assert.Equal("1002912015526078", row.SourcePoLineId);
    }

    [Fact]
    public async Task QueryItems_ParsesU9InternalNestedEntityNames()
    {
        var rows = JsonSerializer.Serialize<object[]>(
        [
            new
            {
                m_iD = 1002L, m_code = "01010000002", m_name = "按钮",
                m_mainItemCategory = new { m_code = "0101", m_name = "电气外购件" },
                m_inventoryUOM = new { m_code = "001", m_name = "个" },
                m_org = new { m_code = "7" },
                m_effective = new { m_isEffective = true },
                m_inventoryInfo = new { m_safetyStockQty = 15m, m_reorderQty = 50m },
                m_weight = 1.25m,
                m_weightUom = new { m_code = "KG" },
                m_descFlexField = new
                {
                    m_pubDescSeg1 = "https://shop.example.test/item/01010000002",
                    m_pubDescSeg3 = "施耐德",
                    m_privateDescSeg2 = "铝合金",
                    m_privateDescSeg3 = "阳极氧化"
                }
            }
        ]);
        var handler = new RecordingHandler(JsonSerializer.Serialize(new { ResCode = 0, Data = rows }));
        var client = new U9OpenApiClient(new HttpClient(handler));

        var result = await client.QueryItemsAsync(
            "http://u9.example.test/U9",
            U9MaterialContract.QueryPath,
            "token-123",
            "[{}]",
            default);

        var item = Assert.Single(result.Items);
        Assert.Equal(("0101", "电气外购件", "001"),
            (item.U9CategoryCode, item.U9CategoryName, item.U9UnitCode));
        Assert.Equal("施耐德", item.U9Brand);
        Assert.Equal(("铝合金", "阳极氧化", 1.25m, "KG"),
            (item.U9Material, item.U9SurfaceTreatment, item.U9Weight, item.U9WeightUnitCode));
        Assert.Equal("https://shop.example.test/item/01010000002", item.U9PurchaseLink);
        Assert.Equal(new U9ItemStockPlan("7", true, 15m, 50m, "001", "个"), item.StockPlan);
    }

    [Fact]
    public async Task QueryCustomerReferences_ParsesCodeAndNameFromNestedReferenceData()
    {
        var response = JsonSerializer.Serialize(new
        {
            ResCode = 0,
            Data = new
            {
                Data = new object[]
                {
                    new { Code = "C00001", Name = "客户甲" },
                    new { Code = "C00002", Name = "客户乙" },
                    new { Code = "C00002", Name = "重复客户" },
                    new { Code = "C00003" }
                }
            }
        });
        var handler = new RecordingHandler(response);
        var client = new U9OpenApiClient(new HttpClient(handler));

        var result = await client.QueryCustomerReferencesAsync(
            "http://u9.example.test/U9",
            U9MaterialContract.CustomerReferencePath,
            "token-123",
            "{\"ReferenceCode\":\"Customer\",\"PageIndex\":0,\"PageSize\":1000}",
            default);

        Assert.Equal(0, result.ResponseCode);
        Assert.Equal(4, result.RawCount);
        Assert.Collection(result.Customers,
            customer => Assert.Equal(("C00001", "客户甲"), (customer.Code, customer.Name)),
            customer => Assert.Equal(("C00002", "客户乙"), (customer.Code, customer.Name)));
        Assert.Equal("token-123", handler.Token);
        Assert.Contains(U9MaterialContract.CustomerReferencePath, handler.RequestUri);
    }

    [Fact]
    public async Task QueryCustomerReferences_RepairsControlCharactersAndLegacyBackslashesInSerializedData()
    {
        const string nested = "{\"Data\":[{\"Code\":\"01020000001\",\"Name\":\"阀\\组件\n测试\"}]}";
        var handler = new RecordingHandler(JsonSerializer.Serialize(new { ResCode = 0, Data = nested }));
        var client = new U9OpenApiClient(new HttpClient(handler));

        var result = await client.QueryCustomerReferencesAsync(
            "http://u9.example.test/U9",
            U9MaterialContract.CustomerReferencePath,
            "token-123",
            "{\"ReferenceCode\":\"ItemMaster\",\"PageIndex\":0,\"PageSize\":1000}",
            default);

        var item = Assert.Single(result.Customers);
        Assert.Equal("01020000001", item.Code);
        Assert.Equal("阀\\组件\n测试", item.Name);
    }

    [Fact]
    public async Task QueryCustomerReferences_UnescapesEntireNestedPayloadReturnedByU9()
    {
        const string overEscaped = "{\\\"Data\\\":[{\\\"Code\\\":\\\"02010000001\\\",\\\"Name\\\":\\\"夹具\\\"}]}";
        var handler = new RecordingHandler(JsonSerializer.Serialize(new { ResCode = 0, Data = overEscaped }));
        var client = new U9OpenApiClient(new HttpClient(handler));

        var result = await client.QueryCustomerReferencesAsync(
            "http://u9.example.test/U9", U9MaterialContract.CustomerReferencePath, "token-123",
            "{\"ReferenceCode\":\"ItemMaster\"}", default);

        var item = Assert.Single(result.Customers);
        Assert.Equal(("02010000001", "夹具"), (item.Code, item.Name));
    }

    [Fact]
    public async Task QueryItems_UsesSameNestedPayloadCompatibilityAsReferenceQuery()
    {
        const string overEscaped = "[{\\\"m_iD\\\":1001,\\\"m_code\\\":\\\"01020000001\\\",\\\"m_name\\\":\\\"阀\\\",\\\"m_mainItemCategory\\\":{\\\"m_code\\\":\\\"0102\\\"},\\\"m_inventoryUOM\\\":{\\\"m_code\\\":\\\"L007\\\"}}]";
        var handler = new RecordingHandler(JsonSerializer.Serialize(new { ResCode = 0, Data = overEscaped }));
        var client = new U9OpenApiClient(new HttpClient(handler));

        var result = await client.QueryItemsAsync(
            "http://u9.example.test/U9", U9MaterialContract.QueryPath, "token-123", "[{}]", default);

        var item = Assert.Single(result.Items);
        Assert.Equal(("01020000001", "L007"), (item.U9ItemCode, item.U9UnitCode));
    }

    [Fact]
    public async Task QueryCustomerReferences_TreatsEmptySerializedDataAsNoRows()
    {
        var handler = new RecordingHandler(JsonSerializer.Serialize(new { ResCode = 0, Data = "" }));
        var client = new U9OpenApiClient(new HttpClient(handler));

        var result = await client.QueryCustomerReferencesAsync(
            "http://u9.example.test/U9", U9MaterialContract.CustomerReferencePath, "token-123",
            "{\"ReferenceCode\":\"ItemMaster\"}", default);

        Assert.Empty(result.Customers);
        Assert.Equal(0, result.RawCount);
    }

    [Fact]
    public async Task QueryItems_TreatsEmptySerializedDataAsNoRows()
    {
        var handler = new RecordingHandler(JsonSerializer.Serialize(new { ResCode = 0, Data = " " }));
        var client = new U9OpenApiClient(new HttpClient(handler));

        var result = await client.QueryItemsAsync(
            "http://u9.example.test/U9", U9MaterialContract.QueryPath, "token-123", "[{}]", default);

        Assert.Empty(result.Items);
    }

    [Fact]
    public async Task QueryBoms_ParsesOfficialPrefixedMasterAndComponentFields()
    {
        var response = JsonSerializer.Serialize(new
        {
            ResCode = 0,
            Data = new object[]
            {
                new
                {
                    m_itemMaster = new { m_iD = 1001L, m_code = "03010000001", m_name = "测试设备" },
                    m_bOMVersionCode = "V1",
                    m_org = new { m_code = "7", m_name = "昆山工厂" },
                    m_productUOM = new { m_code = "001", m_name = "个" },
                    m_lot = 1,
                    m_status = 2,
                    m_bOMType = 1,
                    m_bOMSort = 0,
                    m_projectMapNum = "ASM-001",
                    m_explain = "测试BOM",
                    m_bOMComponents = new object[]
                    {
                        new
                        {
                            m_sequence = 10,
                            m_operationNum = "10",
                            m_itemMaster = new { m_iD = 2001L, m_code = "01020000057", m_name = "阀岛" },
                            m_itemVersionCode = "10",
                            m_usageQty = 2.5m,
                            m_issueUOM = new { m_code = "001", m_name = "个" },
                            m_parentQty = 1m,
                            m_isEffective = true,
                            m_remark = "装配备注",
                            m_isPhantomPart = false
                        }
                    }
                }
            }
        });
        var handler = new RecordingHandler(response);
        var client = new U9OpenApiClient(new HttpClient(handler));

        var result = await client.QueryBomsAsync(
            "http://u9.example.test/U9", U9BomContract.QueryPath, "token-123",
            "[{\"Org\":{\"Code\":\"7\"},\"ItemMaster\":{\"Code\":\"03010000001\"}}]", default);

        Assert.Equal(0, result.ResponseCode);
        var bom = Assert.Single(result.Boms);
        Assert.Equal(("03010000001", "测试设备", "V1", "7", "001", 1),
            (bom.ItemCode, bom.ItemName, bom.BomVersionCode, bom.OrganizationCode, bom.ProductUomCode, bom.Lot));
        Assert.Equal((2, 1, 0, "ASM-001", "测试BOM"),
            (bom.Status, bom.BomType, bom.BomSort, bom.ProjectMapNum, bom.Explain));
        var component = Assert.Single(bom.Components);
        Assert.Equal("10", component.OperationNum);
        Assert.Equal((10, "01020000057", "阀岛", "10", 2.5m, "001", 1m, true, "装配备注", false),
            (component.Sequence, component.ItemCode, component.ItemName, component.ItemVersionCode,
                component.UsageQty, component.IssueUomCode, component.ParentQty, component.IsEffective,
                component.Remark, component.IsPhantomPart));
        Assert.Equal("token-123", handler.Token);
        Assert.Contains("/webapi/CommonEntity/Query", handler.RequestUri);
        Assert.Contains("BOMMaster.ItemMaster.ID", handler.RequestBody);
        Assert.Contains("1001", handler.RequestBody);
        Assert.Null(component.IsIssueOrgFixed); // A missing supplemental row must not be treated as checked.
    }

    [Fact]
    public async Task QueryBomOperation_ParsesNestedSerializedBipPageRecord()
    {
        const string otherId = "pdm-bom-1234567890abcdef12345678";
        var records = JsonSerializer.Serialize(new
        {
            RecordList = new object[]
            {
                new { m_iD = 9876543210L, m_sysVersion = 12L, m_otherID = otherId }
            }
        });
        var handler = new RecordingHandler(JsonSerializer.Serialize(new { ResCode = 0, Data = records }));
        var client = new U9OpenApiClient(new HttpClient(handler));

        var result = await client.QueryBomOperationAsync(
            "http://u9.example.test/U9", U9BomContract.BipQueryPagePath, "token-123", "7",
            "03010000001", "A9", otherId, default);

        Assert.NotNull(result);
        Assert.Equal((9876543210L, 12L, otherId), (result.Id, result.CurrentSysVersion, result.OtherId));
        Assert.Equal("token-123", handler.Token);
        Assert.Contains(U9BomContract.BipQueryPagePath, handler.RequestUri);
    }

    [Fact]
    public async Task QueryBomOperation_AcceptsSingleFilteredRecordWhenU9OmitsOtherId()
    {
        const string otherId = "pdm-bom-1234567890abcdef12345678";
        var response = JsonSerializer.Serialize(new
        {
            ResCode = 0,
            Data = new
            {
                RecordCount = 1,
                RecordList = new object[]
                {
                    new
                    {
                        ID = 321L,
                        CurrentSysVersion = 8L,
                        BOMVersionCode = "A9",
                        ItemMaster = new { Code = "03010000001" }
                    }
                }
            }
        });
        var handler = new RecordingHandler(response);
        var client = new U9OpenApiClient(new HttpClient(handler));

        var result = await client.QueryBomOperationAsync(
            "http://u9.example.test/U9", U9BomContract.BipQueryPagePath, "token-123", "7",
            "03010000001", "A9", otherId, default);

        Assert.NotNull(result);
        Assert.Equal((321L, 8L, otherId), (result.Id, result.CurrentSysVersion, result.OtherId));
    }

    [Fact]
    public async Task QueryItems_ReadsManufacturingFlagsThroughFilteredCommonEntityQuery()
    {
        var handler = new SequenceHandler(
            """{"ResCode":0,"Data":[{"ID":"1001","Code":"02011000009","MfgInfo":{"DesignationRule":1}}]}""",
            """{"ResCode":0,"Data":[{"ID":"1001","MfgInfo":{"IsExpandByOrder":"True"}}]}""");
        var client = new U9OpenApiClient(new HttpClient(handler));
        var result = await client.QueryItemsAsync("http://u9.example.test/U9", "/webapi/ItemMaster/Query", "token", "[]", default);
        Assert.Equal("true", Assert.Single(result.Items).CreationAttributes["MfgInfo.IsExpandByOrder"]);
        var query = handler.Requests[1];
        Assert.EndsWith("/webapi/CommonEntity/Query", query.Url);
        using var json = JsonDocument.Parse(query.Body);
        Assert.Equal("UFIDA.U9.CBO.SCM.Item.ItemMaster", json.RootElement.GetProperty("EntityFullName").GetString());
        var filter = json.RootElement.GetProperty("Filters")[0].GetProperty("Filters")[0];
        Assert.Equal("ID", filter.GetProperty("Field").GetString());
        Assert.Equal("1001", filter.GetProperty("Value").GetString());
    }

    [Fact]
    public async Task QueryBoms_PaginatesSupplementalFlagsAndMatchesNestedBomIdentity()
    {
        var firstPage = Enumerable.Range(1, 200).Select(sequence => new {
            BOMMaster = new { ItemMaster = new { ID = "1001" }, BOMVersionCode = "A1", Lot = "1" },
            Sequence = sequence.ToString(), IsIssueOrgFixed = "True", IsCharge = "True", CostElement = new { Code = "No101" }
        }).ToArray();
        var secondPage = new[] { new { BOMMaster = new { ItemMaster = new { ID = "1001" }, BOMVersionCode = "A1", Lot = "1" }, Sequence = "201", IsIssueOrgFixed = "True", IsCharge = "False", CostElement = new { Code = "No102" } } };
        var handler = new SequenceHandler(
            """{"ResCode":0,"Data":[{"ID":"5001","ItemMaster":{"ID":"1001","Code":"02011000008"},"BOMVersionCode":"A1","Lot":1,"BOMComponents":[{"Sequence":201,"ItemMaster":{"Code":"01020000001"}}]}]}""",
            JsonSerializer.Serialize(new { ResCode=0, Data=firstPage }),
            JsonSerializer.Serialize(new { ResCode=0, Data=secondPage }));
        var client = new U9OpenApiClient(new HttpClient(handler));
        var result = await client.QueryBomsAsync("http://u9.example.test/U9", U9BomContract.QueryPath, "token", "[]", default);
        var component = Assert.Single(Assert.Single(result.Boms).Components);
        Assert.True(component.IsIssueOrgFixed);
        Assert.False(component.IsCharge);
        Assert.Equal("No102", component.CostElementCode);
        Assert.Equal(3, handler.Requests.Count);
        using var last = JsonDocument.Parse(handler.Requests[2].Body);
        Assert.Equal(2, last.RootElement.GetProperty("PageIndex").GetInt32());
    }

    [Fact]
    public async Task QueryItems_PreservesSupplementalQueryFailureReason()
    {
        var handler = new SequenceHandler(
            """{"ResCode":0,"Data":[{"ID":"1001","MfgInfo":{"DesignationRule":1}}]}""",
            """{"ResCode":500,"ResMsg":"实体查询暂不可用"}""");
        var client = new U9OpenApiClient(new HttpClient(handler));
        var error = await Assert.ThrowsAsync<PdmRuleException>(() => client.QueryItemsAsync("http://u9.example.test/U9", "/webapi/ItemMaster/Query", "token", "[]", default));
        Assert.Contains("ResCode=500", error.Message);
        Assert.Contains("实体查询暂不可用", error.Message);
    }

    [Fact]
    public async Task QueryProcurement_CommonEntityMapsNestedRowsAndPurchaseDeliveryDates()
    {
        const string empty = """{"ResCode":0,"Success":true,"Data":[]}""";
        var handler = new SequenceHandler(empty, empty,
            """{"ResCode":0,"Data":[{"ID":"101","DocLineNo":"10","PR":{"DocNo":"PR1","Org":{"Code":"7"}},"Status":"已核准","ItemInfo":{"ItemCode":"M1","ItemName":"Part"},"Project":{"Code":"P1"},"ReqQtyReqUOM":"4","ApprovedQtyReqUOM":"4"}]}""",
            empty, empty, empty,
            """{"ResCode":0,"Data":[{"ID":"202"}]}""",
            """{"ResCode":0,"Data":[{"ID":"202","DocLineNo":"10","PurchaseOrder":{"DocNo":"PO1","Org":{"Code":"7"},"DocumentType":{"ShortName":"PO01"},"PurOper":{"Name":"Buyer"}},"Status":"自然关闭","ItemInfo":{"ItemCode":"M1","ItemName":"Part"},"SrcDocInfo":{"SrcDocLine":{"EntityID":"101"}},"PurQtyTU":"4","TotalRecievedQtyTU":"2"}]}""",
            empty, empty, empty, empty, empty, empty, empty, empty,
            """{"ResCode":0,"Data":[{"ID":"303","POLine":{"ID":"202"},"DeliveryDate":"2026-10-02 00:00:00","PlanArriveDate":"2026-10-03 00:00:00"}]}""");
        var result = await new U9OpenApiClient(new HttpClient(handler)).QueryProcurementAsync(
            "http://u9.example.test/U9", "/webapi/CommonEntity/Query", "token", "7", ["P1"], default);
        Assert.Equal(2, result.Rows.Count);
        Assert.Equal(2, result.Rows[0].LineStatus);
        Assert.Equal(4m, result.Rows[0].RequestedQuantity);
        Assert.Equal("101", result.Rows[1].SourcePrLineId);
        Assert.Equal("Buyer", result.Rows[1].BuyerName);
        Assert.Equal(new DateTime(2026, 10, 3), result.Rows[1].LatestDeliveryDate?.Date);
        Assert.All(handler.Requests, request => {
            Assert.EndsWith("/webapi/CommonEntity/Query", request.Url);
            Assert.DoesNotContain("SqlString", request.Body);
            Assert.DoesNotContain("OrderPrice", request.Body);
        });
        using var sourceLookup = JsonDocument.Parse(handler.Requests[6].Body);
        Assert.Equal("ID", Assert.Single(sourceLookup.RootElement.GetProperty("ReturnFields").EnumerateArray()).GetString());
        Assert.Equal("SrcDocInfo.SrcDocLine.EntityID", sourceLookup.RootElement.GetProperty("Filters")[0].GetProperty("Field").GetString());
        using var detail = JsonDocument.Parse(handler.Requests[7].Body);
        var filters = detail.RootElement.GetProperty("Filters");
        Assert.Equal("ID", filters[0].GetProperty("Field").GetString());
        Assert.Equal("202", filters[0].GetProperty("Value").GetString());
        Assert.Equal(sourceLookup.RootElement.GetProperty("Filters")[0].GetRawText(), filters[1].GetRawText());
    }

    [Fact]
    public async Task QueryProcurement_CommonEntityFailureDoesNotReturnPartialSnapshot()
    {
        var handler = new SequenceHandler("""{"ResCode":0,"Data":[]}""",
            """{"ResCode":500,"ResMsg":"实体查询失败"}""");
        var error = await Assert.ThrowsAsync<PdmRuleException>(() => new U9OpenApiClient(new HttpClient(handler))
            .QueryProcurementAsync("http://u9.example.test/U9", "/webapi/CommonEntity/Query", "token", "7", ["P1"], default));
        Assert.Contains("实体查询失败", error.Message);
    }

    [Fact]
    public async Task QueryProcurement_LiveListFiltersEveryEntityByMaterialAndKeepsLinkedOrders()
    {
        const string empty = """{"ResCode":0,"Data":[]}""";
        var handler = new SequenceHandler(empty, empty,
            """
            {"ResCode":0,"Data":[
                {"ID":"1","Status":"已核准","PR":{"DocNo":"PR1","Org":{"Code":"7"}},"Project":{"Code":"P1"},"ItemInfo":{"ItemCode":"M1"}},
                {"ID":"2","Status":"已核准","PR":{"DocNo":"PR2","Org":{"Code":"7"}},"Project":{"Code":"P1"},"SeiBanCode":"P1-2","ItemInfo":{"ItemCode":"M1"}}
            ]}
            """, empty, empty, empty,
            """{"ResCode":0,"Data":[{"ID":"3"}]}""",
            """
            {"ResCode":0,"Data":[{"ID":"3","Status":"已核准","PurchaseOrder":{"DocNo":"PO3","Org":{"Code":"7"},"DocumentType":{"ShortName":"PO01"}},"ItemInfo":{"ItemCode":"M1"},"SrcDocInfo":{"SrcDocLine":{"EntityID":"1"}}}]}
            """,
            """
            {"ResCode":0,"Data":[{"ID":"4","Receivement":{"DocNo":"RCV4","Org":{"Code":"7"},"RcvDocType":{"Code":"RCV01"}},"Status":"已入库","Project":{"Code":"P1"},"ItemInfo":{"ItemCode":"M1"},"RcvQtyTU":-2,"ConfirmDate":"2026-12-30","SrcPO":{"SrcDocLine":{"EntityID":"3","EntityType":"UFIDA.U9.PM.PO.POLine"}}}]}
            """, empty, empty, empty, empty, empty, empty, empty, empty);
        var client = new U9OpenApiClient(new HttpClient(handler), procurementTuning: new() { MaxConcurrentQueries = 1 });

        var result = await client.QueryProcurementAsync("http://u9.example.test/U9", "/webapi/CommonEntity/Query", "token", "7", ["P1"], default,
            listScope: new("P1", null, ["M1"]));

        Assert.Equal(new[] { "1", "3", "4" }, result.Rows.Select(row => row.LineId));
        Assert.Equal("3", result.Rows[2].SourcePoLineId);
        Assert.Equal(-2, result.Rows[2].MovementQuantity);
        foreach (var request in handler.Requests.Take(16))
        {
            using var document = JsonDocument.Parse(request.Body);
            Assert.Contains(document.RootElement.GetProperty("Filters").EnumerateArray(), filter =>
                filter.GetProperty("Field").GetString() is "ItemInfo.Code" or "ItemInfo.ItemCode"
                && filter.GetProperty("Value").GetString() == "M1");
        }
        using var linked = JsonDocument.Parse(handler.Requests[6].Body);
        Assert.Contains(linked.RootElement.GetProperty("Filters").EnumerateArray(), filter =>
            filter.GetProperty("Field").GetString() == "SrcDocInfo.SrcDocLine.EntityID"
            && filter.GetProperty("Value").GetString() == "1");
    }

    [Fact]
    public async Task QueryProcurement_BatchesUseProjectOrSubprojectAndVerifyWarehouseSources()
    {
        const string empty = """{"ResCode":0,"Data":[]}""";
        var handler = new SequenceHandler(
            """{"ResCode":0,"Data":[{"ID":"1","IssueApplyDoc":{"ID":"70","Org":{"Code":"7"}},"Project":{"Code":"P1"},"ItemInfo":{"ID":"8"}}]}""",
            empty, empty, empty,
            """{"ResCode":0,"Data":[{"ID":"202","DocLineNo":"10","PurchaseOrder":{"DocNo":"PO1","Org":{"Code":"7"},"DocumentType":{"ShortName":"PO01"}},"Status":"已核准","ItemInfo":{"ItemCode":"M1","ItemName":"零件"},"Project":{"Code":"P1"},"PurQtyTU":"4","TotalRecievedQtyTU":"2"}]}""",
            empty,
            """
            {"ResCode":0,"Data":[
              {"ID":"3","DocLineNo":"1","Receivement":{"DocNo":"IN","Org":{"Code":"7"},"RcvDocType":{"Code":"RCV01"}},"Status":"已入库","ItemInfo":{"ItemCode":"M1"},"Project":{"Code":"P1"},"SrcPO":{"SrcDocLine":{"EntityID":"202","EntityType":"UFIDA.U9.PM.PO.POLine"}},"ConfirmDate":"2026-12-30","RcvQtyTU":"2"},
              {"ID":"4","Receivement":{"Org":{"Code":"7"},"RcvDocType":{"Code":"RCV01"}},"Status":"已入库","Cancel":{"Canceled":"1"}},
              {"ID":"5","Receivement":{"Org":{"Code":"8"}}}
            ]}
            """,
            empty,
            """
            {"ResCode":0,"Data":[
              {"ID":"6","DocLineNo":"1","MaterialDeliveryDoc":{"DocNo":"DL","Org":{"Code":"7"},"DocState":"已审核","IssueType":"材料出库","ConfirmDate":"2026-12-30"},"ItemInfo":{"ID":"8","Code":"M1"},"IssuedQtyUOM":3,"SourceDoc":{"SrcDocLine":{"EntityID":"1","EntityType":"UFIDA.U9.IssueNew.IssueApplyBE.IssueApplyDocLine"},"SrcDoc":{"EntityID":"70"}}},
              {"ID":"7","DocLineNo":"2","MaterialDeliveryDoc":{"DocNo":"DL","Org":{"Code":"7"},"DocState":"已关闭","IssueType":"0","ConfirmDate":"2026-12-30"},"ItemInfo":{"Code":"M1"},"Project":{"Code":"P2"},"IssuedQtyUOM":1},
              {"ID":"8","MaterialDeliveryDoc":{"Org":{"Code":"7"},"DocState":"已关闭","IssueType":"0","Cancel":{"Canceled":"true"}}}
            ]}
            """,
            empty, """{"ResCode":0,"Data":[{"ID":"6"}]}""",
            """{"ResCode":0,"Data":[{"ID":"9","DocLineNo":"1","MiscShip":{"DocNo":"MS","Org":{"Code":"7"},"Status":"已核准","BusinessDate":"2026-12-30"},"ItemInfo":{"ItemCode":"M1"},"Project":{"Code":"P2"},"StoreUOMQty":1}]}""",
            empty,
            """
            {"ResCode":0,"Data":[
              {"ID":"10","DocLineNo":"1","TransferFormL":{"TransferForm":{"DocNo":"TF","Org":{"Code":"7"},"Status":"已核准","BusinessDate":"2026-12-30"},"Project":{"ID":"12"},"TransferFormType":0},"TransferFormType":1,"Project":{"ID":"13","Code":"P2"},"ItemInfo":{"ItemCode":"M1"},"StoreUOMQty":4},
              {"ID":"11","TransferFormL":{"TransferForm":{"Org":{"Code":"7"},"Status":"已核准"},"Project":{"ID":"13"},"TransferFormType":0},"TransferFormType":1,"Project":{"ID":"13","Code":"P2"}}
            ]}
            """, empty, empty);
        var result = await new U9OpenApiClient(new HttpClient(handler)).QueryProcurementAsync(
            "http://u9.example.test/U9", "/webapi/CommonEntity/Query", "token", "7", ["P1","P2","p1"], default);
        Assert.Equal(new[] { "PO", "RCV", "DIRECT", "ISSUE", "MISC", "TRANSFER" }, result.Rows.Select(row => row.RecordKind));
        Assert.Equal("202", result.Rows[1].SourcePoLineId);
        Assert.Equal("P1", result.Rows[2].ProjectCode);
        Assert.Equal(new decimal?[] { 2, 3, 1, 1, 4 }, result.Rows.Skip(1).Select(row => row.MovementQuantity));
        Assert.Equal(16, handler.Requests.Count); // 已读的出库行 6 只核对标识，不再次读取明细。
        foreach (var request in handler.Requests.Take(15))
        {
            using var parsed = JsonDocument.Parse(request.Body);
            var filter = AssertProcurementScopeFilter(parsed.RootElement, "7");
            if (filter.GetProperty("Field").GetString() == "SourceDoc.SrcDocLine.EntityID")
            {
                Assert.Equal("1", filter.GetProperty("Value").GetString());
                Assert.Equal("ID", Assert.Single(parsed.RootElement.GetProperty("ReturnFields").EnumerateArray()).GetString());
                continue;
            }
            Assert.Contains(filter.GetProperty("Field").GetString(), new[] { "Project.Code", "IssueOrgSeibanNo", "SeiBanCode", "SeibanCode" });
            Assert.Equal("in", filter.GetProperty("Operator").GetString());
            Assert.Equal("P1,P2", filter.GetProperty("Value").GetString());
        }
    }

    [Fact]
    public async Task LinkedIssueRequiresProjectOrVerifiedApplicationEvenIfU9FiltersBySource()
    {
        const string empty = """{"ResCode":0,"Data":[]}""";
        var handler = new SequenceHandler(
            """{"ResCode":0,"Data":[{"ID":"1","IssueApplyDoc":{"ID":"70","Org":{"Code":"7"}},"Project":{"Code":"P1"},"ItemInfo":{"ID":"8"}}]}""",
            empty, empty, empty, empty, empty, empty, empty, empty, empty,
            """{"ResCode":0,"Data":[{"ID":"6"},{"ID":"7"}]}""",
            """
            {"ResCode":0,"Data":[
              {"ID":"6","DocLineNo":"1","MaterialDeliveryDoc":{"DocNo":"DL","Org":{"Code":"7"},"DocState":"已审核","IssueType":"材料出库","ConfirmDate":"2026-12-30"},"ItemInfo":{"ID":"8","Code":"M1"},"IssuedQtyUOM":3,"SourceDoc":{"SrcDocLine":{"EntityID":null,"EntityType":null},"SrcDoc":{"EntityID":null}}},
              {"ID":"7","DocLineNo":"2","MaterialDeliveryDoc":{"DocNo":"DL","Org":{"Code":"7"},"DocState":"已审核","IssueType":"材料出库","ConfirmDate":"2026-12-30"},"ItemInfo":{"ID":"8","Code":"M1"},"IssuedQtyUOM":1,"SourceDoc":{"SrcDocLine":{"EntityID":"1","EntityType":"UFIDA.U9.IssueNew.IssueApplyBE.IssueApplyDocLine"},"SrcDoc":{"EntityID":"70"}}}
            ]}
            """, empty, empty, empty, empty);
        var result = await new U9OpenApiClient(new HttpClient(handler)).QueryProcurementAsync(
            "http://u9.example.test/U9", "/webapi/CommonEntity/Query", "token", "7", ["P1"], default);
        var direct = Assert.Single(result.Rows);
        Assert.Equal("DIRECT", direct.RecordKind);
        Assert.Equal("7", direct.LineId);
        Assert.Equal("P1", direct.ProjectCode);
        using var request = JsonDocument.Parse(handler.Requests[11].Body);
        var filters = request.RootElement.GetProperty("Filters");
        Assert.Equal("6,7", filters[0].GetProperty("Value").GetString());
        Assert.Equal("SourceDoc.SrcDocLine.EntityID", filters[1].GetProperty("Field").GetString());
        Assert.Equal("1", filters[1].GetProperty("Value").GetString());
    }

    private static JsonElement AssertProcurementScopeFilter(JsonElement payload, string organization)
    {
        var filters = payload.GetProperty("Filters");
        if (payload.GetProperty("EntityFullName").GetString() != "UFIDA.U9.PM.Rcv.RcvLine")
            return Assert.Single(filters.EnumerateArray());

        Assert.Equal(3, filters.GetArrayLength());
        Assert.Equal("Receivement.Org.Code", filters[0].GetProperty("Field").GetString());
        Assert.Equal(organization, filters[0].GetProperty("Value").GetString());
        Assert.Equal("Receivement.RcvDocType.Code", filters[1].GetProperty("Field").GetString());
        Assert.Equal("RCV01", filters[1].GetProperty("Value").GetString());
        Assert.All(filters.EnumerateArray().Take(2), filter => Assert.Equal("eq", filter.GetProperty("Operator").GetString()));
        return filters[2];
    }

    [Fact]
    public async Task ProcurementReceiptsKeepBothScopesAcrossPagesAndRecheckReturnedRows()
    {
        const string empty = """{"ResCode":0,"Data":[]}""";
        static object Receipt(string id, string project, string subproject, int quantity, object status,
            string type = "RCV01", bool canceled = false) => new
        {
            ID = id, DocLineNo = id, Project = new { Code = project }, SeiBanCode = subproject,
            Receivement = new { Org = new { Code = "7" }, RcvDocType = new { Code = type }, DocNo = "IN", Cancel = new { Canceled = canceled } },
            Status = status, ItemInfo = new { ItemCode = "M1" }, ConfirmDate = "2022-06-02", RcvQtyTU = quantity
        };
        static string Page(params object[] rows) => JsonSerializer.Serialize(new { ResCode = 0, Data = rows });
        var common = Receipt("1", "P1", "P2", 3, "已入库");
        var handler = new SequenceHandler(empty, empty, empty, empty, empty, empty,
            Page(common, Receipt("2", "P1", "", 2, 4), Receipt("3", "P1", "", 10, 5, "RCV02")),
            Page(Receipt("4", "P1", "", 10, 4, canceled: true), Receipt("5", "P1", "", 10, 1)),
            Page(common, Receipt("6", "", "P2", -1, "业务关闭"), Receipt("7", "", "P2", 0, 4)),
            empty, empty, empty, empty, empty, empty, empty);
        var result = await new U9OpenApiClient(new HttpClient(handler), procurementTuning: new() { PageSize = 3 })
            .QueryProcurementAsync("http://u9.example.test/U9", "/webapi/CommonEntity/Query", "token", "7", ["P1", "P2"], default);
        Assert.Equal(new[] { "1", "2", "6" }, result.Rows.Select(row => row.LineId));
        Assert.Equal(new decimal?[] { 3, 2, -1 }, result.Rows.Select(row => row.MovementQuantity));
        Assert.All(result.Rows, row => Assert.Null(row.SourcePoLineId));
        var scopes = handler.Requests.Skip(6).Take(4).Select(request =>
        {
            using var parsed = JsonDocument.Parse(request.Body);
            var filter = AssertProcurementScopeFilter(parsed.RootElement, "7");
            Assert.Equal("P1,P2", filter.GetProperty("Value").GetString());
            return filter.GetProperty("Field").GetString() + ":" + parsed.RootElement.GetProperty("PageIndex").GetInt32();
        });
        Assert.Equal(new[] { "Project.Code:1", "Project.Code:2", "SeiBanCode:1", "SeiBanCode:2" }, scopes);
    }

    [Fact]
    public async Task ProcurementScopeCoversAllCodesAndKeepsCommaCodesIntact()
    {
        var handler = new SequenceHandler(Enumerable.Repeat("""{"ResCode":0,"Data":[]}""", 42).ToArray());
        var client = new U9OpenApiClient(new HttpClient(handler), procurementTuning: new() { ScopeBatchSize = 2 });
        var result = await client.QueryProcurementAsync("http://u9.example.test/U9", "/webapi/CommonEntity/Query",
            "token", "23", [" P1 ", "P2", "p1", "P3", "P,4"], default);
        Assert.Empty(result.Rows);
        Assert.Equal(42, handler.Requests.Count);
        foreach (var group in handler.Requests.Chunk(6))
        {
            var values = group.Select(request =>
            {
                using var parsed = JsonDocument.Parse(request.Body);
                var filter = AssertProcurementScopeFilter(parsed.RootElement, "23");
                return filter.GetProperty("Operator").GetString() + ":" + filter.GetProperty("Value").GetString();
            });
            Assert.Equal(new[] { "in:P1,P2", "in:P1,P2", "eq:P3", "eq:P3", "eq:P,4", "eq:P,4" }, values);
        }
    }

    [Fact]
    public async Task QueryProcurement_CommonEntityRejectsRepeatedPagination()
    {
        var page = JsonSerializer.Serialize(new { ResCode = 0, Data = Enumerable.Range(1, 200).Select(id => new { ID = id.ToString() }) });
        var handler = new SequenceHandler("""{"ResCode":0,"Data":[]}""", page, page);
        var error = await Assert.ThrowsAsync<PdmRuleException>(() => new U9OpenApiClient(new HttpClient(handler),
            procurementTuning: new() { PageSize = 200 })
            .QueryProcurementAsync("http://u9.example.test/U9", "/webapi/CommonEntity/Query", "token", "7", ["P1"], default));
        Assert.Contains("重复ID", error.Message);
        using var request = JsonDocument.Parse(handler.Requests[2].Body);
        Assert.Equal(2, request.RootElement.GetProperty("PageIndex").GetInt32());
    }

    private sealed class SequenceHandler(params string[] responses) : HttpMessageHandler
    {
        public List<(string Url, string Body)> Requests { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = responses[Requests.Count];
            Requests.Add((request.RequestUri!.ToString(), await request.Content!.ReadAsStringAsync(cancellationToken)));
            return new(HttpStatusCode.OK) { Content = new StringContent(response, Encoding.UTF8, "application/json") };
        }
    }

    private sealed class RecordingHandler(string responseJson) : HttpMessageHandler
    {
        public HttpMethod? RequestMethod { get; private set; }
        public string RequestUri { get; private set; } = string.Empty;
        public string? Token { get; private set; }
        public string RequestBody { get; private set; } = string.Empty;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestMethod = request.Method;
            RequestUri = request.RequestUri?.ToString() ?? string.Empty;
            Token = request.Headers.TryGetValues("token", out var values) ? values.SingleOrDefault() : null;
            RequestBody = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(responseJson, Encoding.UTF8, "application/json")
            };
        }
    }
}
