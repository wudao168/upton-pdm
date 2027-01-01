using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Upton.Pdm.Application;
using Upton.Pdm.Infrastructure;

namespace Upton.Pdm.Domain.Tests;

public sealed class U9ProcurementShipmentBatchTests
{
    private const int OrderCount = 1201;

    [Theory]
    [InlineData(false, 100, 13)]
    [InlineData(true, 100, 13)]
    [InlineData(false, 500, 3)]
    [InlineData(true, 999, 3)]
    public async Task ShipmentDatesUseBoundedFiltersAndRequireEveryBatch(bool failLastBatch, int batchSize, int batches)
    {
        using var handler = new ShipmentHandler(failLastBatch);
        using var http = new HttpClient(handler);
        var client = new U9OpenApiClient(http, procurementTuning: new() { ShipmentBatchSize = batchSize });
        Task<U9ProcurementQueryResult> RunAsync() =>
            client.QueryProcurementAsync("http://u9.example.test/U9", "/webapi/CommonEntity/Query", "token", "7", ["P1"], default);

        if (failLastBatch)
        {
            var error = await Assert.ThrowsAsync<PdmRuleException>(RunAsync);
            Assert.Contains("ResCode=500", error.Message);
        }
        else
        {
            var result = await RunAsync();
            Assert.Equal(OrderCount, result.Rows.Count);
            Assert.All(result.Rows, row =>
            {
                Assert.Equal(new DateTime(2026, 12, 22), row.DeliveryDate?.Date);
                Assert.Equal(new DateTime(2027, 1, 3), row.LatestDeliveryDate?.Date);
            });
        }

        Assert.Equal(batches, handler.ShipmentBatches.Count);
        Assert.All(handler.ShipmentBatches, batch => Assert.InRange(batch.Length, 1, Math.Min(500, batchSize)));
        Assert.Equal(OrderCount, handler.ShipmentBatches.SelectMany(batch => batch).Distinct().Count());
    }

    private sealed class ShipmentHandler(bool failLastBatch) : HttpMessageHandler
    {
        public List<string[]> ShipmentBatches { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            using var document = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            var query = document.RootElement;
            var entity = query.GetProperty("EntityFullName").GetString();
            var page = query.GetProperty("PageIndex").GetInt32();
            var pageSize = query.GetProperty("PageSize").GetInt32();
            if (entity == "UFIDA.U9.PM.PO.POLine")
            {
                var orders = Enumerable.Range(1, OrderCount).Skip((page - 1) * pageSize).Take(pageSize)
                    .Select(i => new
                    {
                        ID = i.ToString(),
                        DocLineNo = "10",
                        Status = "已核准",
                        PurchaseOrder = new { DocNo = $"PO{i}", Org = new { Code = "7" }, DocumentType = new { ShortName = "PO01" } },
                        ItemInfo = new { ItemCode = "M1", ItemName = "测试料品" },
                        PurQtyTU = "4",
                        TotalRecievedQtyTU = "2"
                    }).ToArray();
                return Reply(new { ResCode = 0, Data = orders });
            }
            if (entity != "UFIDA.U9.PM.PO.POShipLine")
                return Reply(new { ResCode = 0, Data = Array.Empty<object>() });

            var filter = Assert.Single(query.GetProperty("Filters").EnumerateArray());
            Assert.Equal("POLine.ID", filter.GetProperty("Field").GetString());
            Assert.Equal("in", filter.GetProperty("Operator").GetString());
            var ids = filter.GetProperty("Value").GetString()!.Split(',');
            if (page == 1) ShipmentBatches.Add(ids);
            if (failLastBatch && ids.Contains(OrderCount.ToString()))
                return Reply(new { ResCode = 500, ResMsg = "交期查询失败" });

            var shipments = ids.SelectMany(id => new[]
            {
                new { ID = id + "a", POLine = new { ID = id }, DeliveryDate = "2026-12-22 00:00:00", PlanArriveDate = "2027-01-02 00:00:00" },
                new { ID = id + "b", POLine = new { ID = id }, DeliveryDate = "2026-12-21 00:00:00", PlanArriveDate = "2027-01-03 00:00:00" }
            }).Skip((page - 1) * pageSize).Take(pageSize).ToArray();
            return Reply(new { ResCode = 0, Data = shipments });
        }

        private static HttpResponseMessage Reply<T>(T payload) => new(HttpStatusCode.OK) { Content = JsonContent.Create(payload) };
    }
}
