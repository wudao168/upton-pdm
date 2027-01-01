using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;
using Upton.Pdm.Infrastructure;

namespace Upton.Pdm.Api.Tests;

public sealed class ProductionSupplierPermissionApiTests(PdmApiFactory factory) : IClassFixture<PdmApiFactory>
{
    [Fact]
    public async Task SupplyBoardUsesExternalLotsAndKeepsFollowupOutOfScanData()
    {
        var repo = factory.Services.GetRequiredService<IPdmRepository>();
        var store = factory.Services.GetRequiredService<IProductionTrackingStore>();
        var company = (await repo.FindUserAsync("admin", default))!.CompanyId!.Value;
        using var admin = Client("admin", UserRole.Administrator);
        admin.DefaultRequestHeaders.Add("X-Company-Id", company.ToString());
        var service = new ProductionTrackingService(repo, store, TimeProvider.System, new ProductionDrawingService(repo));
        var project = await ApiTestAuthorization.CreateProjectAsync(repo, new("GYL" + Guid.NewGuid().ToString("N"), "独立跟单验收", "admin", "vault", "release"), "admin", default);
        var item = new BomItem(Guid.NewGuid(), project.Id, BomKind.NonStandard, 1, "NS-12", "测试支架", 12, "件", "钢", "DO-01", "B", true);
        var package = new ReleasePackage(Guid.NewGuid(), project.Id, "GYL-RP", ReleasePackageState.Published, null,
            "B", "B", [], DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, "release") {
            Scope = ReleaseScope.NonStandardWithDrawing, NonStandardBomSnapshot = [item], SelectedBomItemIds = [item.Id] };
        await repo.CreateReleasePackageAsync(package, default);
        var received = await service.ReceiveAsync(package.Id, Guid.NewGuid(), "admin", UserRole.Administrator, default);
        var today = SupplyRules.Day(DateTimeOffset.UtcNow);
        var line = received.State.Lines.Single();
        foreach (var supplier in new[] { "甲厂", "乙厂", "" })
            await service.AssignAsync(package.Id, new(line.Id, supplier == "" ? "Self" : "External", 4, supplier, null, today.AddDays(2), Guid.NewGuid()),
                "admin", UserRole.Administrator, default);
        const string path = "/api/production-tracking/supply";
        var post = path + "/" + package.Id;
        async Task<SupplyBoard> Board()
        {
            var result = await admin.GetAsync(path + "?project=" + project.Code);
            Assert.True(result.IsSuccessStatusCode, result.StatusCode + " " + (result.IsSuccessStatusCode ? "" : await result.Content.ReadAsStringAsync()));
            return (await result.Content.ReadFromJsonAsync<SupplyBoard>())!;
        }
        var board = await Board();
        Assert.All(board.Rows, r => Assert.True(r.CanPromise));
        Assert.Equal(2, board.Total);
        Assert.Equal(2, board.Counts["3天内到期"]);
        Assert.True(board.CanReadVisits);
        Assert.All(board.Rows, r => Assert.Equal(-2, r.Progress!.VarianceDays));
        var range = $"{path}?project={project.Code}&sort=due&dueFrom={today.AddDays(2):yyyy-MM-dd}&dueTo={today.AddDays(2):yyyy-MM-dd}";
        Assert.Equal(2, (await admin.GetFromJsonAsync<SupplyBoard>(range))!.Total);
        Assert.Equal(0, (await admin.GetFromJsonAsync<SupplyBoard>(range + "&supplierKey=" + Guid.NewGuid()))!.Total);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.GetAsync($"{path}?dueFrom={today:yyyy-MM-dd}&dueTo={today.AddDays(-1):yyyy-MM-dd}")).StatusCode);
        var commands = board.Rows.Select(r => new SupplyCommand(Guid.NewGuid(), r.LotId, r.Version, "Contact", "催办验收", "电话", today.AddDays(1))).ToArray();
        var failed = await admin.PostAsJsonAsync(post, new[] { commands[0], commands[1] with { LotId = Guid.NewGuid() } });
        Assert.Equal(HttpStatusCode.Conflict, failed.StatusCode);
        Assert.All((await Board()).Rows, r => Assert.Empty(r.Log.Entries));
        var saved = await admin.PostAsJsonAsync(post, commands);
        Assert.True(saved.IsSuccessStatusCode, await saved.Content.ReadAsStringAsync());
        Assert.True((await admin.PostAsJsonAsync(post, commands)).IsSuccessStatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await admin.PostAsJsonAsync(post, new[] { commands[0] with { RequestId = Guid.NewGuid() } })).StatusCode);
        board = await Board();
        Assert.All(board.Rows, r => { Assert.Single(r.Log.Entries); Assert.Equal(today.AddDays(1), r.Next); });
        var first = board.Rows[0];
        var progressPath = $"/api/projects/{project.Id}/procurement-tracking";
        async Task<string> Revision()
        {
            using var response = await admin.GetAsync(progressPath + "?manufacturingVersionOnly=true");
            response.EnsureSuccessStatusCode();
            Assert.True(response.Headers.CacheControl?.NoStore);
            return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("manufacturingVersion").GetString()!;
        }
        var baseline = await Revision();
        Assert.Equal(baseline, await Revision());
        var issue = new SupplyCommand(Guid.NewGuid(), first.LotId, first.Version, "Issue", "待补料", Party: "供应商");
        Assert.True((await admin.PostAsJsonAsync(post, new[] { issue })).IsSuccessStatusCode);
        board = await Board();
        Assert.Equal(1, board.Counts["未结异常"]);
        var changed = await Revision();
        Assert.NotEqual(baseline, changed);
        var snapshot = (await admin.GetFromJsonAsync<ProjectProcurementTrackingResult>(progressPath))!;
        Assert.Equal(changed, snapshot.ManufacturingVersion);
        var batches = Assert.Single(snapshot.Items, i => i.Manufacturing is not null).Manufacturing!.Batches;
        Assert.Equal(1, Assert.Single(batches, b => b.Id == first.LotId).External!.Issues);
        Assert.Null(Assert.Single(batches, b => b.Route == "Self").External);
        Assert.DoesNotContain("待补料", JsonSerializer.Serialize(snapshot));
        Assert.True((await admin.PostAsJsonAsync(post, new[] { new SupplyCommand(Guid.NewGuid(), first.LotId, board.Rows[0].Version,
            "Resolve", "到料", IssueId: issue.RequestId) })).IsSuccessStatusCode);
        board = await Board();
        Assert.Equal(0, board.Counts["未结异常"]);
        Assert.NotEqual(changed, await Revision());
        Assert.True((await admin.PostAsJsonAsync(post, new[] { new SupplyCommand(Guid.NewGuid(), first.LotId, board.Rows[0].Version,
            "Promise", "生产调整", Date: today.AddDays(5)) })).IsSuccessStatusCode);
        var updated = (await Board()).Rows.Single(r => r.LotId == first.LotId);
        Assert.Equal(today.AddDays(2), updated.Log.Original);
        Assert.Equal(today.AddDays(5), updated.Promise);
        var record = (await store.FindAsync(package.Id, default))!;
        Assert.DoesNotContain("Contact", JsonSerializer.Serialize(record));
        Assert.Single(record.State.Movements.Where(m => m.Kind == "PromiseChanged").ToArray());
        using var denied = Client("engineer");
        denied.DefaultRequestHeaders.Add("X-Company-Id", company.ToString());
        Assert.Equal(HttpStatusCode.Forbidden, (await denied.GetAsync(path)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await denied.PostAsJsonAsync(post, commands)).StatusCode);

        var other = await ApiTestAuthorization.CreateProjectAsync(repo, new("OTHER" + Guid.NewGuid().ToString("N"),
            "未授权项目", "admin", "vault", "release"), "admin", default);
        var second = package with { Id = Guid.NewGuid(), ProjectId = other.Id, NonStandardBomSnapshot = [item with { ProjectId = other.Id }] };
        await repo.CreateReleasePackageAsync(second, default);
        var lineB = (await service.ReceiveAsync(second.Id, Guid.NewGuid(), "admin", UserRole.Administrator, default)).State.Lines.Single();
        await service.AssignAsync(second.Id, new(lineB.Id, "External", 4, "丙厂", null, today.AddDays(2), Guid.NewGuid()),
            "admin", UserRole.Administrator, default);
        var actor = "follow-" + Guid.NewGuid().ToString("N");
        var settings = await repo.GetAuthorizationSettingsAsync(default);
        var viewer = new AuthorizationTemplate(actor, "跟单验证", "隔离", [new(PermissionCodes.ProjectView, ["company"])]) { RoleCode = actor };
        var scoped = new AuthorizationTemplate(actor + "-project", "跟单验证项目", "隔离",
            [new(PermissionCodes.ProjectView, ["company"]), new(ProductionCenterPermissions.SupplyView, ["company"])]) { ProjectAssignable = true };
        settings = await repo.SaveAuthorizationSettingsAsync(settings with { Templates = [.. settings.Templates, viewer, scoped] }, settings.Revision, default);
        await repo.CreateUserAsync(new(Guid.NewGuid(), actor, "项目跟单员", "unused", UserRole.Engineer, true, RoleCode: actor, CompanyId: company), default);
        var assignment = new AuthorizationAssignment(Guid.NewGuid(), actor, scoped.Key, company, "project", project.Id);
        settings = await repo.SaveAuthorizationSettingsAsync(settings with { Assignments = [.. settings.Assignments, assignment] }, settings.Revision, default);
        using var follower = Client(actor);
        follower.DefaultRequestHeaders.Add("X-Company-Id", company.ToString());
        var detailPath = post + "/lots/" + updated.LotId;
        async Task<SupplyDetailView> ReadDetail(HttpClient client) =>
            (await client.GetFromJsonAsync<SupplyDetailView>(detailPath))!;
        var detail = await ReadDetail(admin);
        Assert.Contains(ProductionCenterPermissions.SupplyPriceEdit, detail.Permissions);
        var price = new SupplyDetailCommand(Guid.NewGuid(), detail.Batch.Version, "Price",
            Price: new(TaxMode: "未税", TaxRate: 0.13m, Target: 14m, FinalPrice: 10m, HistoricalPrice: 15m, Freight: 1m));
        var priced = await admin.PostAsJsonAsync(detailPath, price);
        Assert.True(priced.IsSuccessStatusCode, await priced.Content.ReadAsStringAsync());
        Assert.True((await admin.PostAsJsonAsync(detailPath, price)).IsSuccessStatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await admin.PostAsJsonAsync(detailPath, price with
        { Price = price.Price! with { FinalPrice = 11m } })).StatusCode);
        detail = await ReadDetail(admin);
        Assert.Equal(detail.Batch.Quantity * 11.3m + 1m, detail.Commercial!.Payable);
        Assert.Equal(10m, Assert.Single(detail.Commercial.PriceHistory).Current);
        Assert.Equal(15m, detail.Commercial.PriceHistory.Single().CurrentHistorical);
        var historical = price with { RequestId = Guid.NewGuid(), Version = detail.Batch.Version,
            Price = price.Price! with { HistoricalPrice = 16m } };
        (await admin.PostAsJsonAsync(detailPath, historical)).EnsureSuccessStatusCode();
        detail = await ReadDetail(admin);
        Assert.Equal(15m, detail.Commercial!.PriceHistory.Last().PreviousHistorical);
        Assert.Equal(16m, detail.Commercial.PriceHistory.Last().CurrentHistorical);
        (await admin.PostAsJsonAsync(detailPath, historical with
            { RequestId = Guid.NewGuid(), Version = detail.Batch.Version })).EnsureSuccessStatusCode();
        detail = await ReadDetail(admin);
        Assert.Equal(2, detail.Commercial!.PriceHistory.Length);
        var payment = new SupplyDetailCommand(Guid.NewGuid(), detail.Batch.Version, "Payment",
            Finance: new("预付款", 8m, today, "测试登记"));
        Assert.True((await admin.PostAsJsonAsync(detailPath, payment)).IsSuccessStatusCode);
        detail = await ReadDetail(admin);
        Assert.Equal("部分付款", detail.Commercial!.PaymentStatus);
        Assert.Equal(8m, detail.Commercial.Paid);
        var invoice = new SupplyDetailCommand(Guid.NewGuid(), detail.Batch.Version, "Invoice",
            Finance: new("模拟发票", detail.Commercial.Payable!.Value, today, null));
        Assert.True((await admin.PostAsJsonAsync(detailPath, invoice)).IsSuccessStatusCode);
        detail = await ReadDetail(admin);
        Assert.Equal("已全额开票", detail.Commercial!.InvoiceStatus);
        Assert.DoesNotContain("模拟发票", await admin.GetStringAsync(path));
        Assert.DoesNotContain("模拟发票", JsonSerializer.Serialize(await store.FindAsync(package.Id, default)));
        var limitedDetail = await ReadDetail(follower);
        Assert.Null(limitedDetail.Commercial);
        var tracePath = $"/api/production-tracking/status/releases/{package.Id}/external-trace/{updated.LotId}";
        Assert.Equal(HttpStatusCode.Forbidden, (await follower.GetAsync(tracePath)).StatusCode);
        var traceBody = await admin.GetStringAsync(tracePath);
        Assert.DoesNotContain("模拟发票", traceBody);
        Assert.DoesNotContain("commercial", traceBody, StringComparison.OrdinalIgnoreCase);
        var visitId = Guid.NewGuid();
        var visit = new SupplyDetailCommand(visitId, detail.Batch.Version, "Visit",
            Visit: new(today, "模拟现场", "核对返工进度"));
        Assert.True((await admin.PostAsJsonAsync(detailPath, visit)).IsSuccessStatusCode);
        detail = await ReadDetail(admin);
        Assert.Equal(visitId, Assert.Single(detail.Visits).Id);
        var firstVisit = detail.Visits.Single();
        var edit = new SupplyDetailCommand(Guid.NewGuid(), detail.Batch.Version, "Visit",
            Visit: new(today, "模拟现场", "复核进度", "现场验收", "模拟审批001"), ItemId: visitId);
        Assert.True((await admin.PostAsJsonAsync(detailPath, edit)).IsSuccessStatusCode);
        Assert.True((await admin.PostAsJsonAsync(detailPath, edit)).IsSuccessStatusCode);
        detail = await ReadDetail(admin);
        Assert.Equal(firstVisit.RecordedAt, Assert.Single(detail.Visits).RecordedAt);
        Assert.NotNull(detail.Visits.Single().EditedAt);
        var uploadId = Guid.NewGuid();
        byte[] photo = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+j1lEAAAAASUVORK5CYII=");
        using var attachment = new MultipartFormDataContent();
        attachment.Add(new StringContent(uploadId.ToString()), "requestId");
        attachment.Add(new StringContent(detail.Batch.Version.ToString()), "version");
        attachment.Add(new StringContent(visitId.ToString()), "visitId");
        attachment.Add(new StringContent("现场照片"), "kind");
        attachment.Add(new ByteArrayContent(photo), "file", "模拟验收.png");
        var uploaded = await admin.PostAsync(detailPath + "/attachments", attachment);
        Assert.True(uploaded.IsSuccessStatusCode, await uploaded.Content.ReadAsStringAsync());
        Assert.True((await admin.PostAsync(detailPath + "/attachments", attachment)).IsSuccessStatusCode);
        detail = await ReadDetail(admin);
        var file = Assert.Single(detail.Files);
        Assert.Equal(visitId, file.VisitId);
        var visits = $"{path}/visits?project={project.Id}&month={today:yyyy-MM}-01";
        var report = (await admin.GetFromJsonAsync<SupplyVisitReport>(visits + "&page=999&search=模拟审批001"))!;
        Assert.Equal(1, report.Page);
        Assert.Equal(1, Assert.Single(report.ByMonth).Photos);
        Assert.Equal(1, Assert.Single(report.ByOwner).Days);
        Assert.Equal(1, Assert.Single(report.BySupplier).Visits);
        Assert.Equal(1, report.Totals.Projects);
        Assert.Equal(updated.LotId, Assert.Single(report.Rows).LotId);
        Assert.Equal("现场验收", report.Rows.Single().Visit.Purpose);
        Assert.Empty((await admin.GetFromJsonAsync<SupplyVisitReport>(visits + "&owner=other"))!.Rows);
        Assert.Empty((await admin.GetFromJsonAsync<SupplyVisitReport>(visits + "&supplier=" + Guid.NewGuid()))!.Rows);
        Assert.DoesNotContain("priceHistory", await admin.GetStringAsync(visits));
        Assert.Equal(HttpStatusCode.Forbidden, (await follower.GetAsync(visits)).StatusCode);
        var withVisits = scoped with { Grants = [.. scoped.Grants, new(ProductionCenterPermissions.SupplyEvidenceView, ["company"])] };
        settings = await repo.SaveAuthorizationSettingsAsync(settings with
        {
            Templates = settings.Templates.Select(t => t.Key == scoped.Key ? withVisits : t).ToArray()
        }, settings.Revision, default);
        Assert.True((await follower.GetFromJsonAsync<SupplyBoard>(path))!.CanReadVisits);
        Assert.Equal(visitId, Assert.Single((await follower.GetFromJsonAsync<SupplyVisitReport>(visits))!.Rows).Visit.Id);
        Assert.Empty((await follower.GetFromJsonAsync<SupplyVisitReport>(path + "/visits?project=" + second.ProjectId))!.Rows);
        Assert.Null((await ReadDetail(follower)).Commercial);
        Assert.Equal(HttpStatusCode.Forbidden, (await follower.PostAsJsonAsync(detailPath, edit)).StatusCode);
        settings = await repo.SaveAuthorizationSettingsAsync(settings with
        {
            Templates = settings.Templates.Select(t => t.Key == scoped.Key ? scoped : t).ToArray()
        }, settings.Revision, default);
        Assert.Equal(HttpStatusCode.Forbidden, (await follower.GetAsync(visits)).StatusCode);
        var downloadPath = detailPath + "/attachments/" + file.Id;
        Assert.Equal(photo, await admin.GetByteArrayAsync(downloadPath));
        Assert.Equal(HttpStatusCode.Forbidden, (await follower.GetAsync(downloadPath)).StatusCode);
        Assert.Empty((await ReadDetail(follower)).Visits);
        Assert.Empty((await ReadDetail(follower)).Files);
        var removeVisit = new SupplyDetailCommand(Guid.NewGuid(), detail.Batch.Version, "RemoveVisit", ItemId: visitId);
        Assert.True((await admin.PostAsJsonAsync(detailPath, removeVisit)).IsSuccessStatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync(downloadPath)).StatusCode);
        Assert.Empty((await ReadDetail(admin)).Visits);
        Assert.Empty((await admin.GetFromJsonAsync<SupplyVisitReport>(visits))!.Rows);
        Assert.Equal(HttpStatusCode.Forbidden, (await follower.PostAsJsonAsync(detailPath, invoice)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await follower.GetAsync(path + "/" + second.Id + "/lots/" + updated.LotId)).StatusCode);
        var limited = (await follower.GetFromJsonAsync<SupplyBoard>(path))!;
        Assert.False(limited.CanReadVisits);
        Assert.Equal(2, limited.Total);
        var totals = Assert.Single((await follower.GetFromJsonAsync<SupplyProjectSummary[]>(path + "/summary"))!);
        Assert.Equal(project.Code, totals.Project);
        Assert.Equal(1, totals.Drawings);
        Assert.Equal(8m, Assert.Single(totals.Totals).Required);
        var overview = Assert.IsType<SupplyDeliveryOverview>(totals.Overview);
        Assert.Equal(2, overview.Counts.Batches);
        Assert.Equal(2, overview.Bottlenecks.Length);
        Assert.DoesNotContain(overview.Bottlenecks, row => row.Supplier == "丙厂");
        Assert.DoesNotContain("模拟发票", await follower.GetStringAsync(path + "/summary"));
        var monthly = path + "/monthly?month=" + SupplyRules.Day(DateTimeOffset.UtcNow).ToString("yyyy-MM-01");
        var monthView = (await follower.GetFromJsonAsync<SupplyMonthReport>(monthly))!.Summary!;
        Assert.Equal(project.Id.ToString(), Assert.Single(monthView.Filters.Projects).Key);
        Assert.False(monthView.Filters.DirectoryVisible);
        Assert.DoesNotContain("模拟发票", await follower.GetStringAsync(monthly));
        Assert.Equal(HttpStatusCode.Forbidden, (await denied.GetAsync(monthly)).StatusCode);
        var monthDetails = (await follower.GetFromJsonAsync<SupplyMonthReport>(monthly + "&metric=batches"))!.Details!;
        Assert.Equal(2, monthDetails.Total);
        Assert.All(monthDetails.Rows, r => { Assert.False(r.CanTrace); Assert.Equal(project.Code, r.Project); });
        Assert.Empty((await follower.GetFromJsonAsync<SupplyMonthReport>(monthly + "&metric=batches&project=" + second.ProjectId))!.Details!.Rows);
        Assert.Equal(HttpStatusCode.Forbidden, (await denied.GetAsync(path + "/summary")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await follower.GetAsync("/api/production-tracking/quality")).StatusCode);
        const string selfPath = "/api/production-tracking/self-board";
        Assert.Equal(HttpStatusCode.Forbidden, (await follower.GetAsync(selfPath)).StatusCode);
        var boardTemplate = scoped with { Grants = [.. scoped.Grants, new(ProductionCenterPermissions.SelfView, ["company"]),
            new(ProductionCenterPermissions.SelfBoardView, ["company"])] };
        settings = await repo.SaveAuthorizationSettingsAsync(settings with {
            Templates = settings.Templates.Select(t => t.Key == scoped.Key ? boardTemplate : t).ToArray() }, settings.Revision, default);
        var scopedBoard = (await follower.GetFromJsonAsync<SelfBoardReport>(selfPath))!;
        Assert.Null(scopedBoard.Capacity);
        Assert.NotEmpty(scopedBoard.Lots);
        Assert.All(scopedBoard.Lots, lot => Assert.Equal(project.Id, lot.ProjectId));
        settings = await repo.SaveAuthorizationSettingsAsync(settings with {
            Templates = settings.Templates.Select(t => t.Key == scoped.Key ? scoped : t).ToArray() }, settings.Revision, default);
        Assert.Equal(HttpStatusCode.Forbidden, (await follower.GetAsync(selfPath)).StatusCode);
        Assert.DoesNotContain("丙厂", limited.Suppliers);
        Assert.All(limited.Rows, r => { Assert.Equal(project.Code, r.Project); Assert.False(r.CanEdit); });
        Assert.Equal(HttpStatusCode.Forbidden, (await follower.PostAsJsonAsync(post, commands)).StatusCode);
        scoped = scoped with { Grants = [.. scoped.Grants, new(ProductionCenterPermissions.SupplyFollow, ["company"]),
            new(ProductionCenterPermissions.ExternalView, ["company"])] };
        settings = await repo.SaveAuthorizationSettingsAsync(settings with {
            Templates = settings.Templates.Select(t => t.Key == scoped.Key ? scoped : t).ToArray()
        }, settings.Revision, default);
        Assert.Equal(HttpStatusCode.Forbidden, (await follower.PostAsJsonAsync(path + "/" + second.Id, commands)).StatusCode);
        Assert.NotNull(await follower.GetFromJsonAsync<SupplyBatchTrace>(tracePath));
        Assert.All((await follower.GetFromJsonAsync<SupplyMonthReport>(monthly + "&metric=batches"))!.Details!.Rows,
            r => Assert.True(r.CanTrace));
        Assert.Equal(HttpStatusCode.Forbidden, (await follower.GetAsync($"/api/production-tracking/status/releases/{second.Id}/external-trace/{updated.LotId}")).StatusCode);
        using var outside = Client(actor);
        outside.DefaultRequestHeaders.Add("X-Company-Id", Guid.NewGuid().ToString());
        Assert.Equal(HttpStatusCode.Unauthorized, (await outside.GetAsync(path)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await outside.GetAsync(tracePath)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await outside.GetAsync(monthly)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await outside.GetAsync(visits)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await outside.PostAsJsonAsync(post, commands)).StatusCode);
        var row = (await follower.GetFromJsonAsync<SupplyBoard>(path))!.Rows.First();
        Assert.True(row.CanEdit);
        Assert.False(row.CanPromise);
        var change = new SupplyCommand(Guid.NewGuid(), row.LotId, row.Version, "Promise", "协商延期", Date: today.AddDays(6));
        Assert.Equal(HttpStatusCode.Forbidden, (await follower.PostAsJsonAsync(post, new[] { change })).StatusCode);
        var contacts = new[] { "第一次", "第二次" }.Select(text =>
            new SupplyCommand(Guid.NewGuid(), row.LotId, row.Version, "Contact", text, "电话")).ToArray();
        var concurrent = await Task.WhenAll(contacts.Select(command => follower.PostAsJsonAsync(post, new[] { command })));
        Assert.Single(concurrent.Where(r => r.IsSuccessStatusCode).ToArray());
        Assert.Single(concurrent.Where(r => r.StatusCode == HttpStatusCode.Conflict).ToArray());
        var winning = contacts[Array.FindIndex(concurrent, r => r.IsSuccessStatusCode)];
        Assert.Equal(row.Version + 1, (await store.FindAsync(package.Id, default))!.RowVersion);
        await repo.SaveAuthorizationSettingsAsync(settings with {
            Assignments = settings.Assignments.Where(x => x.Id != assignment.Id).ToArray()
        }, settings.Revision, default);
        Assert.Equal(HttpStatusCode.Forbidden, (await follower.PostAsJsonAsync(post, new[] { winning })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await follower.GetAsync(path)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await follower.GetAsync(path + "/summary")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await follower.GetAsync(tracePath)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await follower.GetAsync(monthly + "&metric=batches")).StatusCode);
    }

    [Fact]
    public async Task MixedLotsConvergeByLotAndKeepMonthlyAndProjectQuantitiesSeparate()
    {
        var repo = factory.Services.GetRequiredService<IPdmRepository>();
        var store = factory.Services.GetRequiredService<IProductionTrackingStore>();
        var company = (await repo.FindUserAsync("admin", default))!.CompanyId!.Value;
        using var admin = Client("admin", UserRole.Administrator);
        admin.DefaultRequestHeaders.Add("X-Company-Id", company.ToString());
        var service = new ProductionTrackingService(repo, store, TimeProvider.System, new ProductionDrawingService(repo));
        var project = await ApiTestAuthorization.CreateProjectAsync(repo, new("MIX" + Guid.NewGuid().ToString("N"),
            "混合分批验收", "admin", "vault", "release"), "admin", default);
        var item = new BomItem(Guid.NewGuid(), project.Id, BomKind.NonStandard, 1, "NS-10", "支架", 10, "件", "钢", "NS-01", "B", true);
        var package = new ReleasePackage(Guid.NewGuid(), project.Id, "MIX-RP", ReleasePackageState.Published, null,
            "B", "B", [], DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, "release") {
            Scope = ReleaseScope.NonStandardWithDrawing, NonStandardBomSnapshot = [item], SelectedBomItemIds = [item.Id] };
        await repo.CreateReleasePackageAsync(package, default);
        var record = await service.ReceiveAsync(package.Id, Guid.NewGuid(), "admin", UserRole.Administrator, default);
        var line = record.State.Lines.Single();
        foreach (var (supplier, count) in new[] { ("", 6), ("甲厂", 3), ("乙厂", 1) })
            await service.AssignAsync(package.Id, new(line.Id, supplier == "" ? "Self" : "External", count, supplier,
                null, SupplyRules.Day(DateTimeOffset.UtcNow).AddDays(2), Guid.NewGuid()), "admin", UserRole.Administrator, default);
        const string api = "/api/production-tracking/";
        async Task<QualityLot[]> Quality() => (await admin.GetFromJsonAsync<QualityLot[]>(api + "quality"))!
            .Where(r => r.ReleaseId == package.Id).ToArray();
        async Task<SupplyProjectSummary> Summary(string query = "") => (await admin
            .GetFromJsonAsync<SupplyProjectSummary[]>(api + "supply/summary" + query))!.Single(r => r.Project == project.Code);
        Assert.Empty(await Quality());
        record = (await store.FindAsync(package.Id, default))!;
        var moves = new List<ProductionMovement>();
        var at = new DateTimeOffset(2026, 12, 31, 15, 59, 0, TimeSpan.Zero);
        void Add(ProductionLot lot, string kind, decimal qty) => moves.Add(new(Guid.NewGuid(), Guid.NewGuid(), lot.Id, kind, qty, "admin", at));
        async Task Persist()
        {
            var next = record with { RowVersion = record.RowVersion + 1, State = record.State with { Movements = moves.ToArray() } };
            Assert.True(await store.SaveAsync(next, record.RowVersion, default));
            record = (await store.FindAsync(package.Id, default))!;
        }
        foreach (var lot in record.State.Lots)
        {
            if (lot.Route == "Self") { Add(lot, "PackingStarted", 6); Add(lot, "Packed", 6); }
            else if (lot.Quantity == 3) Add(lot, "ExternalDelivered", 2);
        }
        await Persist();
        Assert.Equal(8, (await Quality()).Sum(r => r.ToReceive));
        at = at.AddMinutes(2);
        foreach (var lot in record.State.Lots)
        {
            if (lot.Route == "External") Add(lot, "ExternalDelivered", 1);
            Add(lot, "QualityReceived", lot.Quantity);
            if (lot.Quantity > 1) Add(lot, "Pass", lot.Quantity);
        }
        await Persist();
        var rows = await Quality();
        Assert.Equal(3, rows.Length);
        Assert.Equal(10, rows.Sum(r => r.Received));
        Assert.Equal(9, rows.Sum(r => r.Qualified));
        var self = (await admin.GetFromJsonAsync<SelfBoardReport>(api + "self-board"))!;
        var batch = Assert.Single(self.Lots, l => l.ReleaseId == package.Id);
        Assert.Equal(record.State.Lots.Single(l => l.Route == "Self").Id, batch.LotId);
        Assert.Equal(6, batch.Quantity);
        Assert.Equal(6, batch.Qualified);
        Assert.Equal(new DateOnly(2027, 1, 1), batch.Received);
        Assert.Equal(batch.Received, batch.Passed);
        Assert.Equal("first", Assert.Single(batch.Decisions).Source);
        Assert.NotNull(self.Capacity);
        Assert.Equal(1, Assert.Single(rows, r => r.Supplier == "乙厂").ToInspect);
        var summary = await Summary();
        Assert.Equal(1, summary.Drawings);
        Assert.Equal(0, summary.Ready);
        Assert.Equal(4, Assert.Single(summary.Totals).Delivered);
        Assert.Equal(2, Assert.Single((await Summary("?month=2026-12-01")).Totals).Delivered);
        var january = Assert.Single((await Summary("?month=2027-01-01")).Totals);
        Assert.Equal(2, january.Delivered);
        Assert.Equal(3, january.Qualified);
        var last = record.State.Lots.Single(l => l.Quantity == 1);
        Add(last, "Rework", 1);
        await Persist();
        Assert.Equal(0, (await Quality()).Sum(r => r.ToInspect));
        var path = api + "supply?search=" + project.Code;
        async Task<SupplyRow> SupplierRow() => (await admin.GetFromJsonAsync<SupplyBoard>(path))!.Rows.Single(r => r.LotId == last.Id);
        var waiting = await SupplierRow();
        Assert.True(waiting.Returning);
        Assert.True(waiting.Rework!.CanPromise);
        Assert.False(waiting.CanPromise);
        var day = SupplyRules.Day(DateTimeOffset.UtcNow);
        var date = new SupplyCommand(Guid.NewGuid(), last.Id, waiting.Version, "ReworkPromise", "返工承诺", Date: day.AddDays(3));
        var savePath = api + "supply/" + package.Id;
        (await admin.PostAsJsonAsync(savePath, new[] { date })).EnsureSuccessStatusCode();
        var agreed = await SupplierRow();
        Assert.Equal(day.AddDays(3), agreed.Rework!.Promise);
        Assert.Equal(waiting.Promise, agreed.Promise);
        var follow = new SupplyCommand(Guid.NewGuid(), last.Id, agreed.Version, "ReworkContact", "返工催办", "其他", day.AddDays(1));
        (await admin.PostAsJsonAsync(savePath, new[] { follow })).EnsureSuccessStatusCode();
        Assert.Equal(day.AddDays(1), (await SupplierRow()).Rework!.Next);
        record = (await store.FindAsync(package.Id, default))!;
        moves = record.State.Movements.ToList();
        Add(last, "ReworkDelivered", 1);
        await Persist();
        var returned = (await Quality()).Single(r => r.LotId == last.Id);
        Assert.Equal(1, returned.ToReceiveAgain);
        Assert.Equal(0, returned.ToInspect);
        Add(last, "ReworkReceived", 1);
        await Persist();
        Assert.Equal(1, (await Quality()).Sum(r => r.ToReinspect));

        // 首次复检再退回，同一批次的新一轮不能沿用上一轮承诺和催办。
        var firstLogs = (await SupplierRow()).Log.Entries;
        var firstCycle = moves.Last(m => m.Kind == "Rework").Id;
        Assert.Equal(2, firstLogs.Length);
        Assert.All(firstLogs, entry => Assert.Equal(firstCycle, entry.ReworkId));
        Add(last, "Rework", 1);
        moves[^1] = moves[^1] with { SourceKind = "ReworkReceived", Note = "再次返工" };
        var secondCycle = moves[^1].Id;
        await Persist();
        var again = await SupplierRow();
        Assert.True(again.Returning);
        Assert.Equal(2, again.Rework!.Count);
        Assert.Equal("再次返工", again.Rework.Reason);
        Assert.Null(again.Rework.Promise);
        Assert.Equal(day, again.Rework.Next);
        Assert.Equal(0, (await Quality()).Sum(r => r.ToReinspect));
        var later = date with { RequestId = Guid.NewGuid(), Text = "第二轮交期", Date = day.AddDays(5) };
        Assert.Equal(HttpStatusCode.Conflict, (await admin.PostAsJsonAsync(savePath, new[] { later })).StatusCode);
        later = later with { ExpectedRowVersion = again.Version };
        (await admin.PostAsJsonAsync(savePath, new[] { later })).EnsureSuccessStatusCode();
        var remind = follow with { RequestId = Guid.NewGuid(), ExpectedRowVersion = (await SupplierRow()).Version,
            Text = "第二轮催办", Date = day.AddDays(2) };
        (await admin.PostAsJsonAsync(savePath, new[] { remind })).EnsureSuccessStatusCode();
        (await admin.PostAsJsonAsync(savePath, new[] { remind })).EnsureSuccessStatusCode();
        var confirmed = await SupplierRow();
        Assert.Equal(waiting.Promise, confirmed.Promise);
        Assert.Equal(later.Date, confirmed.Rework!.Promise);
        Assert.Equal(remind.Date, confirmed.Rework.Next);
        Assert.Equal(4, confirmed.Log.Entries.Length);
        (await admin.PostAsJsonAsync(savePath, new[] { follow })).EnsureSuccessStatusCode();
        Assert.Equal(confirmed.Version, (await SupplierRow()).Version);
        Assert.Equal(firstLogs, confirmed.Log.Entries[..2]);
        Assert.All(confirmed.Log.Entries[2..], entry => Assert.Equal(secondCycle, entry.ReworkId));
        record = (await store.FindAsync(package.Id, default))!;
        moves = record.State.Movements.ToList();
        Add(last, "ReworkDelivered", 1);
        await Persist();
        var pendingReceipt = (await Quality()).Single(r => r.LotId == last.Id);
        Assert.Equal(1, pendingReceipt.ToReceiveAgain);
        Assert.Equal(0, pendingReceipt.ToInspect);
        Add(last, "ReworkReceived", 1);
        await Persist();
        Assert.Equal(1, (await Quality()).Sum(r => r.ToReinspect));
        Add(last, "Pass", 1);
        moves[^1] = moves[^1] with { SourceKind = "ReworkReceived" };
        await Persist();
        var procurement = (await admin.GetFromJsonAsync<ProjectProcurementTrackingResult>(
            $"/api/projects/{project.Id}/procurement-tracking"))!;
        var resultLine = Assert.Single(procurement.Items, i => i.Manufacturing is not null).Manufacturing!;
        var resultBatch = Assert.Single(resultLine.Batches, b => b.Id == last.Id);
        var ext = resultBatch.External!;
        Assert.Equal(1, resultBatch.QualifiedQuantity);
        Assert.Equal(0, resultBatch.IssuedQuantity);
        Assert.Equal(0, ext.PendingInspection + ext.PendingReentry + ext.PendingReinspection + ext.PendingResubmit);
        Assert.Equal(2, ext.Rounds.Length);
        Assert.All(ext.Rounds, round => { Assert.Equal(1, round.Delivered); Assert.Equal(1, round.Received); Assert.Equal(1, round.Inspected); });
        Assert.Equal(later.Date, ext.Rounds[1].Promise);
        Assert.All(resultLine.Batches.Where(b => b.Route == "Self"), b => Assert.Null(b.External));
        var finished = await SupplierRow();
        Assert.False(finished.Returning);
        Assert.Equal(1, finished.Delivered);
        Assert.Equal(1, finished.Qualified);
        Assert.Null(finished.Rework!.Next);
        Assert.Equal(1, (await Summary()).Ready);
        var finalTotals = Assert.Single((await Summary("?month=2027-01-01")).Totals);
        Assert.Equal(2, finalTotals.Rework);
        Assert.Equal(january.Delivered, finalTotals.Delivered);
        Assert.Equal(january.Received, finalTotals.Received);
        Assert.Equal(january.Qualified + 1, finalTotals.Qualified);
        Assert.Equal(confirmed.Log.Entries, finished.Log.Entries);
        var trace = finished.Events.Where(e => e.ReworkId.HasValue).ToArray();
        Assert.Equal(new[] { "Rework", "ReworkDelivered", "ReworkReceived", "Rework", "ReworkDelivered", "ReworkReceived", "Pass" },
            trace.Select(e => e.Kind));
        Assert.All(trace[..3], e => Assert.Equal(firstCycle, e.ReworkId));
        Assert.All(trace[3..], e => Assert.Equal(secondCycle, e.ReworkId));
        Assert.Equal(firstCycle, Assert.Single(trace, e => e.PreviousReworkId != null).PreviousReworkId);
        Assert.True(trace[3].Reinspection);
        Assert.True(trace[^1].Reinspection);
        string TracePath(Guid id) => api + $"status/releases/{package.Id}/external-trace/{id}";
        var detail = (await admin.GetFromJsonAsync<SupplyBatchTrace>(TracePath(last.Id)))!;
        Assert.Equal(record.RowVersion, (await store.FindAsync(package.Id, default))!.RowVersion);
        Assert.Equal(1, detail.Quantity);
        Assert.Equal(1, detail.Received);
        var operatorName = (await repo.FindUserAsync("admin", default))!.DisplayName;
        Assert.False(string.IsNullOrWhiteSpace(operatorName) || operatorName == "admin");
        Assert.Equal(operatorName, Assert.Single(detail.Events, e => e.Kind == "ExternalDelivered").Operator);
        Assert.Null(record.State.Movements.Single(m => m.LotId == last.Id && m.Kind == "ExternalDelivered").ActorName);
        Assert.Equal(1, detail.Qualified);
        Assert.Equal(2, detail.Events.Count(e => e.Kind == "ReworkDelivered"));
        Assert.Equal(firstCycle, Assert.Single(detail.Events, e => e.Id == secondCycle).PreviousReworkId);
        Assert.Equal(confirmed.Log.Entries, detail.ReworkEntries);
        Assert.True(detail.CanOpenFollowUp);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync(TracePath(record.State.Lots.Single(l => l.Route == "Self").Id))).StatusCode);
        var exact = (await admin.GetFromJsonAsync<SupplyBoard>(api + "supply?search=" + last.Id))!;
        Assert.Equal(last.Id, Assert.Single(exact.Rows).LotId);
        var shortId = (await admin.GetFromJsonAsync<SupplyBoard>(api + "supply?search=" + last.Id.ToString()[..8]))!;
        Assert.Equal(last.Id, Assert.Single(shortId.Rows).LotId);

        // 独立的三件批次。同轮分次退回合用承诺，两轮同时待收后不能推测每件来源。
        var other = record.State.Lots.Single(l => l.Quantity == 3);
        moves.RemoveAll(m => m.LotId == other.Id && m.Kind == "Pass");
        Add(other, "Rework", 1);
        var shared = moves[^1].Id;
        Add(other, "Rework", 1);
        Add(other, "ReworkDelivered", 2);
        Add(other, "Rework", 1);
        var separate = moves[^1].Id;
        Add(other, "ReworkDelivered", 1);
        Add(other, "ReworkReceived", 3);
        Add(other, "Rework", 1);
        moves[^1] = moves[^1] with { SourceKind = "ReworkReceived" };
        var recovered = moves[^1].Id;
        Add(other, "ReworkDelivered", 1);
        Add(other, "ReworkReceived", 1);
        await Persist();
        var rowsAfter = (await admin.GetFromJsonAsync<SupplyBoard>(path))!.Rows;
        Assert.Equal(finished.Events, rowsAfter.Single(r => r.LotId == last.Id).Events);
        var mixed = rowsAfter.Single(r => r.LotId == other.Id).Events
            .Where(e => e.Kind.StartsWith("Rework", StringComparison.Ordinal)).ToArray();
        Assert.Equal(new Guid?[] { shared, shared, shared, separate, separate, null, recovered, recovered, recovered },
            mixed.Select(e => e.ReworkId));
        Assert.Null(mixed[6].PreviousReworkId);
        var uncertain = (await admin.GetFromJsonAsync<SupplyBatchTrace>(TracePath(other.Id)))!;
        var bulkReceipt = Assert.Single(uncertain.Events, e => e.Kind == "ReworkReceived" && e.Quantity == 3);
        Assert.Null(bulkReceipt.ReworkId);
        Assert.Null(Assert.Single(uncertain.Events, e => e.Id == recovered).PreviousReworkId);

        // 旧版直接返工回交与首检共池。清空后新到货可恢复明确的首检归属。
        moves.RemoveAll(m => m.LotId == other.Id);
        Add(other, "ExternalDelivered", 2);
        Add(other, "QualityReceived", 2);
        Add(other, "Pass", 1);
        Add(other, "Rework", 1);
        Add(other, "ReworkCompleted", 1);
        Add(other, "Pass", 1);
        var legacy = moves[^1].Id;
        Add(other, "ExternalDelivered", 1);
        Add(other, "QualityReceived", 1);
        Add(other, "Pass", 1);
        var nextFirst = moves[^1].Id;
        await Persist();
        var legacyTrace = (await admin.GetFromJsonAsync<SupplyBatchTrace>(TracePath(other.Id)))!;
        Assert.True(Assert.Single(legacyTrace.Events, e => e.Id == legacy).SourceUnclear);
        Assert.False(Assert.Single(legacyTrace.Events, e => e.Id == nextFirst).SourceUnclear);

        const string suppliersPath = "/api/production-suppliers";
        var directory = (await admin.GetFromJsonAsync<ProductionSupplierCatalog>(suppliersPath))!;
        var category = Guid.NewGuid();
        var supplierId = Guid.NewGuid();
        (await admin.PutAsJsonAsync(suppliersPath + "/categories/" + category,
            new SaveProductionSupplierCategory("混合验证", true, directory.RowVersion))).EnsureSuccessStatusCode();
        var profile = new SaveProductionSupplier("QUALITY-01", "改名后供应商", "质检关联验证有限公司",
            [category], false, directory.RowVersion + 1);
        (await admin.PutAsJsonAsync(suppliersPath + "/" + supplierId, profile)).EnsureSuccessStatusCode();
        // 该批和另一批快照供应商名称相同，只有已记录相同 ID 的批次可归入该供应商。
        var linked = record with { RowVersion = record.RowVersion + 1, State = record.State with
        {
            Lots = record.State.Lots.Select(lot => lot.Id == last.Id
                ? lot with { SupplierId = supplierId } : lot.Id == other.Id ? lot with { Supplier = last.Supplier } : lot).ToArray()
        } };
        Assert.True(await store.SaveAsync(linked, record.RowVersion, default));
        var byId = (await admin.GetFromJsonAsync<SupplyBoard>(api + "supply?supplierKey=" + supplierId))!;
        Assert.Equal(last.Id, Assert.Single(byId.Rows).LotId);
        Assert.Contains(byId.SupplierOptions, x => x.Key == supplierId.ToString() && x.Label.Contains(profile.Name));
        Assert.Equal(1, byId.Rows.Single().Progress!.Received);
        var profilePath = suppliersPath + "/records?supplierId=" + supplierId;
        var deliveries = (await admin.GetFromJsonAsync<SupplierRecordsPage>(profilePath + "&view=delivery"))!;
        var delivery = Assert.Single(deliveries.Rows);
        Assert.Equal(last.Id, delivery.LotId);
        Assert.Equal(profile.Name, delivery.Supplier);
        Assert.Equal(1, delivery.Delivery!.FirstReceived);
        var quality = Assert.Single((await admin.GetFromJsonAsync<SupplierRecordsPage>(profilePath + "&view=quality"))!.Rows);
        Assert.Equal(last.Id, quality.LotId);
        Assert.Equal(2, quality.Quality!.Rounds);
        Assert.Equal(1, quality.Quality.First.Rework);
        Assert.Equal(1, quality.Quality.Reinspection.OrdinaryPass);
        Assert.DoesNotContain(quality.LotId.ToString(),
            await admin.GetStringAsync(suppliersPath + "/records?view=quality"));
    }

    private HttpClient Client(string username, UserRole role = UserRole.Engineer)
    {
        var client = factory.CreateClient();
        var token = new JwtSecurityToken("upton-pdm", "upton-pdm-clients",
            [new Claim(ClaimTypes.Name, username), new Claim(ClaimTypes.Role, role.ToString())], expires: DateTime.UtcNow.AddMinutes(10),
            signingCredentials: new SigningCredentials(new SymmetricSecurityKey(Encoding.UTF8.GetBytes("development-only-pdm-signing-key-2026")), SecurityAlgorithms.HmacSha256));
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", new JwtSecurityTokenHandler().WriteToken(token));
        return client;
    }

    [Fact]
    public async Task SupplierViewManageAndAllocationChoicesHaveSeparatePermissions()
    {
        var repository = (InMemoryPdmRepository)factory.Services.GetRequiredService<IPdmRepository>();
        var company = (await repository.GetProjectNumberingOptionsAsync(default)).Organizations.First(item => item.IsActive).Id;
        if (await repository.FindUserAsync("admin", default) is null)
            await repository.CreateUserAsync(new(Guid.NewGuid(), "admin", "管理员", "unused", UserRole.Administrator, true), default);
        await repository.SetUserCompanyScopeAsync("admin", company, false, [], "admin", default);
        async Task<HttpClient> Account(string name, params string[] permissions)
        {
            var label = name + Guid.NewGuid().ToString("N");
            var directory = await ApiTestAuthorization.CreateRoleAsync(repository, label, "供应商权限回归", "Engineer", default);
            var definition = directory.Roles.Single(item => item.Name == label);
            await repository.SetRolePermissionsAsync(definition.Role, permissions, default);
            await repository.CreateUserAsync(new(Guid.NewGuid(), label, name, "unused", UserRole.Engineer, true, CompanyId: company, RoleCode: definition.Role), default);
            await repository.SetUserCompanyScopeAsync(label, company, false, [], "admin", default);
            return Client(label);
        }
        using var admin = Client("admin", UserRole.Administrator);
        using var viewer = await Account("供应商只读", PermissionCodes.ProductionSupplierView);
        using var manager = await Account("供应商维护", PermissionCodes.ProductionSupplierView, PermissionCodes.ProductionSupplierManage);
        using var allocator = await Account("仅分配", PermissionCodes.ProductionAssign);
        using var denied = await Account("无供应商权限");
        var categoryId = Guid.NewGuid();
        var before = (await admin.GetFromJsonAsync<ProductionSupplierCatalog>("/api/production-suppliers"))!;
        var saved = await admin.PutAsJsonAsync($"/api/production-suppliers/categories/{categoryId}", new SaveProductionSupplierCategory("机加", true, before.RowVersion));
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        var supplierId = Guid.NewGuid();
        var input = new SaveProductionSupplier("S-PRIVATE", "可选供应商", "完整公司名称", [categoryId], true, before.RowVersion + 1, Contact: "受限联系人", ContactPhone: "私有联系电话", Remarks: "内部备注");
        Assert.Equal(HttpStatusCode.OK, (await admin.PutAsJsonAsync($"/api/production-suppliers/{supplierId}", input)).StatusCode);
        var catalog = (await viewer.GetFromJsonAsync<ProductionSupplierCatalog>("/api/production-suppliers"))!;
        Assert.Equal("受限联系人", Assert.Single(catalog.Suppliers, item => item.Id == supplierId).Contact);
        input = input with { ExpectedRowVersion = catalog.RowVersion };
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PutAsJsonAsync($"/api/production-suppliers/{supplierId}", input)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PutAsJsonAsync($"/api/production-suppliers/categories/{categoryId}", new SaveProductionSupplierCategory("不能修改", true, catalog.RowVersion))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await allocator.GetAsync("/api/production-suppliers")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await allocator.PutAsJsonAsync($"/api/production-suppliers/{supplierId}", input)).StatusCode);
        var choicesResponse = await allocator.GetAsync("/api/production-suppliers/choices");
        Assert.Equal(HttpStatusCode.OK, choicesResponse.StatusCode);
        using var choices = JsonDocument.Parse(await choicesResponse.Content.ReadAsStringAsync());
        var supplier = Assert.Single(choices.RootElement.GetProperty("suppliers").EnumerateArray(), item => item.GetProperty("id").GetGuid() == supplierId);
        Assert.Equal("可选供应商", supplier.GetProperty("name").GetString());
        Assert.False(supplier.TryGetProperty("fullName", out _)); Assert.False(supplier.TryGetProperty("contact", out _)); Assert.False(supplier.TryGetProperty("remarks", out _));
        Assert.Equal(HttpStatusCode.Forbidden, (await denied.GetAsync("/api/production-suppliers")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await denied.GetAsync("/api/production-suppliers/choices")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await manager.PutAsJsonAsync($"/api/production-suppliers/{supplierId}", input with { Name = "已维护供应商" })).StatusCode);
        const string owners = "/api/production-suppliers/owners";
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.GetAsync(owners)).StatusCode);
        var people = (await manager.GetFromJsonAsync<ProductionScanUserOption[]>(owners))!;
        var person = Assert.Single(people.Where(p => p.Username == "admin").ToArray());
        var current = (await viewer.GetFromJsonAsync<ProductionSupplierCatalog>("/api/production-suppliers"))!;
        var assign = input with { ExpectedRowVersion = current.RowVersion, Owner = person.Username };
        Assert.Equal(HttpStatusCode.BadRequest, (await manager.PutAsJsonAsync($"/api/production-suppliers/{supplierId}",
            assign with { Owner = "nonexistent" })).StatusCode);
        var assigned = await manager.PutAsJsonAsync($"/api/production-suppliers/{supplierId}", assign);
        Assert.Equal(HttpStatusCode.OK, assigned.StatusCode);
        var updated = (await viewer.GetFromJsonAsync<ProductionSupplierCatalog>("/api/production-suppliers"))!;
        Assert.Equal(person.DisplayName, Assert.Single(updated.Suppliers, item => item.Id == supplierId).OwnerName);
        Assert.Equal(person.Username, Assert.Single(updated.Suppliers, item => item.Id == supplierId).Owner);
        var teammate = people.First(p => p.Username != person.Username);
        var activateRecord = assign with { ExpectedRowVersion = updated.RowVersion,
            CollaboratorAccounts = [teammate.Username, teammate.Username] };
        var teamResponse = await manager.PutAsJsonAsync($"/api/production-suppliers/{supplierId}", activateRecord);
        Assert.Equal(HttpStatusCode.OK, teamResponse.StatusCode);
        var team = (await teamResponse.Content.ReadFromJsonAsync<ProductionSupplierCatalog>())!;
        var teamSupplier = Assert.Single(team.Suppliers, item => item.Id == supplierId);
        Assert.Equal(teammate.Username, Assert.Single(teamSupplier.Collaborators).Username);
        Assert.Equal(2, teamSupplier.OwnerChanges.Count);
        Assert.Equal(HttpStatusCode.BadRequest, (await manager.PutAsJsonAsync($"/api/production-suppliers/{supplierId}",
            activateRecord with { ExpectedRowVersion = team.RowVersion, CollaboratorAccounts = [person.Username] })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await manager.PutAsJsonAsync($"/api/production-suppliers/{supplierId}",
            activateRecord with { ExpectedRowVersion = team.RowVersion, CollaboratorAccounts = ["another-company"] })).StatusCode);
        var recordsPath = $"/api/production-suppliers/records?supplierId={supplierId}&view=delivery";
        var empty = (await viewer.GetFromJsonAsync<SupplierRecordsPage>(recordsPath))!;
        Assert.False(empty.CanRead);
        Assert.Empty(empty.Rows);
        Assert.Equal(HttpStatusCode.Forbidden, (await denied.GetAsync(recordsPath)).StatusCode);
        var permission = RolePermissionCatalog.Permissions.Single(item => item.Code == PermissionCodes.ProductionSupplierManage);
        Assert.Equal("system", permission.Scope); Assert.Contains(PermissionCodes.ProductionSupplierView, permission.Dependencies);
    }
}
