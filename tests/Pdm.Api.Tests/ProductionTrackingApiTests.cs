using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;
using Upton.Pdm.Infrastructure;

namespace Upton.Pdm.Api.Tests;

public sealed class ProductionTrackingApiTests(PdmApiFactory factory) : IClassFixture<PdmApiFactory>
{
    private static void Authorize(HttpClient client, string username, string role)
    {
        var token = new JwtSecurityToken("upton-pdm", "upton-pdm-clients",
            [new Claim(ClaimTypes.Name, username), new Claim(ClaimTypes.Role, role)],
            expires: DateTime.UtcNow.AddMinutes(10),
            signingCredentials: new SigningCredentials(
                new SymmetricSecurityKey(Encoding.UTF8.GetBytes("development-only-pdm-signing-key-2026")),
                SecurityAlgorithms.HmacSha256));
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer",
            new JwtSecurityTokenHandler().WriteToken(token));
    }

    [Fact]
    public async Task ViewingStandaloneProductionStatusUsesOnlyGrantedProjectsAndRevocationPreservesProcurement()
    {
        await using var isolated = new PdmApiFactory();
        using var client = isolated.CreateClient();
        var repository = isolated.Services.GetRequiredService<IPdmRepository>();
        var store = isolated.Services.GetRequiredService<IProductionTrackingStore>();
        var company = (await repository.FindUserAsync("admin", default))!.CompanyId!.Value;
        const string actor = "production-status-reader";
        const string list = "/api/production-tracking/projects";
        await repository.CreateUserAsync(new(Guid.NewGuid(), actor, "生产状态查看人员", "unused", UserRole.ProductionViewer, true,
            RoleCode: actor, CompanyId: company), default);
        var projectRead = new AuthorizationTemplate(actor, "项目资料查看", "", [
            new(PermissionCodes.ProjectView, ["company"]), new(PermissionCodes.ProjectContentView, ["company"])]) { RoleCode = actor };
        var status = new AuthorizationTemplate("qa-status", "生产状态查看", "", [new(PermissionCodes.ProductionStatusView, ["company"])], ProjectAssignable: true);
        var operation = new AuthorizationTemplate("qa-operation", "生产批次控制", "", [new(PermissionCodes.ProductionFlowControl, ["company"])], ProjectAssignable: true);
        var trackingOnly = new AuthorizationTemplate("qa-tracking-only", "发布跟踪查看", "", [new(ProductionCenterPermissions.TrackingView, ["company"])], ProjectAssignable: true);
        var external = new AuthorizationTemplate("qa-external", "外协只读", "", [new(ProductionCenterPermissions.ExternalView, ["company"])], ProjectAssignable: true);

        async Task<ReleasePackage> SeedRelease(string name)
        {
            var project = await ApiTestAuthorization.CreateProjectAsync(repository, new("STATUS-" + name, name, "admin", "vault", "release"), "admin", default);
            var item = new BomItem(Guid.NewGuid(), project.Id, BomKind.NonStandard, 1, "QA-STATUS", "验收件", 10, "件", "钢", "MODEL-STATUS", "B", true);
            var now = DateTimeOffset.UtcNow;
            var package = new ReleasePackage(Guid.NewGuid(), project.Id, "STATUS-" + name, ReleasePackageState.Published, null, "B", "B", [], now, now, "release")
                { Scope = ReleaseScope.NonStandardWithDrawing, NonStandardBomSnapshot = [item], SelectedBomItemIds = [item.Id] };
            await repository.CreateReleasePackageAsync(package, default);
            var line = new ProductionLine(Guid.NewGuid(), "STATUS", [item.Id], item.DrawingNumber, item.Name, "B", "件", 10, "Normal", null, "钢", null, null, null);
            await store.CreateAsync(new(package.Id, project.Id, company, project.Code, project.Name, package.Number, package.Scope, now, [line], [
                new(Guid.NewGuid(), line.Id, "Self", 5, null, null, null, null, null, 0),
                new(Guid.NewGuid(), line.Id, "External", 5, null, null, null, null, null, 0)], [], "admin", now), default);
            return package;
        }

        var inside = await SeedRelease("范围内");
        var outside = await SeedRelease("范围外");
        string StatusUrl(ReleasePackage package) => $"/api/production-tracking/status/releases/{package.Id}";
        string SharedUrl(ReleasePackage package) => $"/api/production-tracking/releases/{package.Id}";
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(StatusUrl(inside))).StatusCode);
        var settings = await repository.GetAuthorizationSettingsAsync(default);
        var statusGrant = new AuthorizationAssignment(Guid.NewGuid(), actor, status.Key, company, "project", inside.ProjectId);
        settings = await repository.SaveAuthorizationSettingsAsync(settings with
        {
            Templates = [.. settings.Templates, projectRead, status, operation, external, trackingOnly], Assignments = [.. settings.Assignments, statusGrant]
        }, settings.Revision, default);
        Authorize(client, actor, nameof(UserRole.ProductionViewer));
        foreach (var suffix in new[] { "", "?selfOnly=true", "?externalOnly=true" })
        {
            var row = Assert.Single((await client.GetFromJsonAsync<ProductionTrackingProject[]>(list + suffix))!);
            Assert.Equal(inside.ProjectId, row.Id);
            Assert.Equal(inside.Id, Assert.Single(row.Packages).ReleasePackageId);
        }
        var detail = (await client.GetFromJsonAsync<ProductionTrackingRecord>(StatusUrl(inside)))!;
        Assert.Equal(2, detail.State.Lots.Count);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(StatusUrl(inside) + "/external-suppliers")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync($"{StatusUrl(outside)}?projectId={inside.ProjectId}")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(StatusUrl(outside) + "/external-suppliers")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync(SharedUrl(inside) + "/receive", new { requestId = Guid.NewGuid() })).StatusCode);

        var externalGrant = new AuthorizationAssignment(Guid.NewGuid(), actor, external.Key, company, "project", inside.ProjectId);
        settings = await repository.SaveAuthorizationSettingsAsync(settings with
        {
            Assignments = [.. settings.Assignments.Where(item => item.Id != statusGrant.Id), externalGrant]
        }, settings.Revision, default);
        Assert.Empty((await client.GetFromJsonAsync<ProductionTrackingProject[]>(list))!);
        Assert.Empty((await client.GetFromJsonAsync<ProductionTrackingProject[]>(list + "?selfOnly=true"))!);
        Assert.Equal(inside.ProjectId, Assert.Single((await client.GetFromJsonAsync<ProductionTrackingProject[]>(list + "?externalOnly=true"))!).Id);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(StatusUrl(inside))).StatusCode);
        var externalDetail = await client.GetFromJsonAsync<ProductionTrackingRecord>(StatusUrl(inside) + "?externalOnly=true");
        Assert.Equal("External", Assert.Single(externalDetail!.State.Lots).Route);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(StatusUrl(outside) + "?externalOnly=true")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync(SharedUrl(inside) + "/receive", new { requestId = Guid.NewGuid() })).StatusCode);

        var trackingOnlyGrant = new AuthorizationAssignment(Guid.NewGuid(), actor, trackingOnly.Key, company, "project", inside.ProjectId);
        settings = await repository.SaveAuthorizationSettingsAsync(settings with
        {
            Assignments = [.. settings.Assignments.Where(item => item.Id != externalGrant.Id), trackingOnlyGrant]
        }, settings.Revision, default);
        Assert.Equal(inside.ProjectId, Assert.Single((await client.GetFromJsonAsync<ProductionTrackingProject[]>(list))!).Id);
        Assert.Empty((await client.GetFromJsonAsync<ProductionTrackingProject[]>(list + "?selfOnly=true"))!);
        Assert.Empty((await client.GetFromJsonAsync<ProductionTrackingProject[]>(list + "?externalOnly=true"))!);

        var procurement = projectRead with { Grants = [.. projectRead.Grants, new(ProjectCenterPermissions.Tab("procurement"), ["company"])] };
        settings = await repository.SaveAuthorizationSettingsAsync(settings with
        {
            Templates = settings.Templates.Select(item => item.Key == projectRead.Key ? procurement : item).ToArray(),
            Assignments = settings.Assignments.Where(item => item.Id != trackingOnlyGrant.Id).ToArray()
        }, settings.Revision, default);
        Assert.Empty((await client.GetFromJsonAsync<ProductionTrackingProject[]>(list))!);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(StatusUrl(inside))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(SharedUrl(inside))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(SharedUrl(inside) + "/actions")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(SharedUrl(inside) + "/external-suppliers")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync($"/api/projects/{inside.ProjectId}/procurement-tracking")).StatusCode);

        await repository.SaveAuthorizationSettingsAsync(settings with
        {
            Assignments = [.. settings.Assignments, new(Guid.NewGuid(), actor, operation.Key, company, "project", inside.ProjectId)]
        }, settings.Revision, default);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(SharedUrl(inside))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(SharedUrl(inside) + "/actions")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(SharedUrl(outside))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(StatusUrl(inside))).StatusCode);
        var otherCompany = (await repository.GetProjectNumberingOptionsAsync(default)).Organizations.First(item => item.IsActive && item.Id != company).Id;
        using var crossCompany = new HttpRequestMessage(HttpMethod.Get, StatusUrl(inside));
        crossCompany.Headers.Add("X-Company-Id", otherCompany.ToString());
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.SendAsync(crossCompany)).StatusCode);
    }

    [Fact]
    public async Task BatchScanKeepsItsIdentityAndActionsExposePublishedSameRevisionIncrement()
    {
        using var client = factory.CreateClient();
        Authorize(client, "admin", "Administrator");
        var repository = (InMemoryPdmRepository)factory.Services.GetRequiredService<IPdmRepository>();
        var company = (await repository.GetProjectNumberingOptionsAsync(default)).Organizations.First(item => item.IsActive).Id;
        if (await repository.FindUserAsync("admin", default) is null)
            await repository.CreateUserAsync(new(Guid.NewGuid(), "admin", "管理员", "unused", UserRole.Administrator, true), default);
        await repository.SetUserCompanyScopeAsync("admin", company, false, [], "admin", default);
        var project = await ApiTestAuthorization.CreateProjectAsync(repository, new("SCAN-INCREMENT-" + Guid.NewGuid().ToString("N"), "扫码增量接口", "admin", "vault", "release"), "admin", default);
        var item = new BomItem(Guid.NewGuid(), project.Id, BomKind.NonStandard, 1, "NS-INCREMENT", "接口模拟件", 10, "件", "钢", "MODEL-INCREMENT", "B", true);
        var original = new ReleasePackage(Guid.NewGuid(), project.Id, "ORIGINAL-10", ReleasePackageState.Published, null, "B", "B", [], DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, "release")
            { Scope = ReleaseScope.NonStandardWithDrawing, NonStandardBomSnapshot = [item], SelectedBomItemIds = [item.Id] };
        await repository.CreateReleasePackageAsync(original, default);
        var initial = (await (await client.PostAsJsonAsync($"/api/production-tracking/releases/{original.Id}/receive", new { requestId = Guid.NewGuid() })).Content.ReadFromJsonAsync<ProductionTrackingRecord>())!;
        var allocation = await client.PostAsJsonAsync($"/api/production-tracking/releases/{original.Id}/lots",
            new AssignProductionLot(initial.State.Lines[0].Id, "Self", 10, null, null, null, Guid.NewGuid()));
        Assert.Equal(HttpStatusCode.OK, allocation.StatusCode);
        var lot = (await allocation.Content.ReadFromJsonAsync<ProductionTrackingRecord>())!.State.Lots.Single();
        var supplement = original with { Id = Guid.NewGuid(), Number = "ADD-2", Scope = ReleaseScope.NonStandardSupplement,
            PublishedAt = original.PublishedAt!.Value.AddMinutes(1), NonStandardBomSnapshot = [item with { Quantity = 12 }] };
        await repository.CreateReleasePackageAsync(supplement, default);
        var code = Uri.EscapeDataString($"UPLM-PRODUCTION|{original.Id}|{lot.Id}");
        var scan = Assert.Single((await client.GetFromJsonAsync<ProductionScanResult[]>($"/api/production-tracking/scan?code={code}"))!);
        Assert.Equal(lot.Id, scan.LotId);
        Assert.Equal(10, scan.LotQuantity);
        var context = (await client.GetFromJsonAsync<ProductionScanContext>($"/api/production-tracking/releases/{original.Id}/actions"))!;
        var extra = Assert.Single(context.RelatedDemands);
        Assert.Equal(supplement.Id, extra.ReleasePackageId);
        Assert.Equal(initial.State.Lines[0].Id, extra.RelatedToLineId);
        Assert.True(extra.IsSupplement);
        Assert.Equal(2, extra.RequiredQuantity);
        Assert.Equal(2, extra.UnassignedQuantity);
        var target = (await client.GetFromJsonAsync<ProductionTrackingRecord>($"/api/production-tracking/releases/{extra.ReleasePackageId}"))!;
        Assert.Equal(extra.LineId, target.State.Lines.Single().Id);
        Assert.Empty(target.State.Lots);
    }

    [Fact]
    public async Task PublishedReleaseCanBeReceivedAndAssignedButEngineerCannotAllocate()
    {
        using var client = factory.CreateClient();
        Authorize(client, "admin", "Administrator");
        var repository = (InMemoryPdmRepository)factory.Services.GetRequiredService<IPdmRepository>();
        var company = (await repository.GetProjectNumberingOptionsAsync(default)).Organizations.First(item => item.IsActive).Id;
        foreach (var (username, role) in new[] { ("admin", UserRole.Administrator), ("engineer", UserRole.Engineer) })
        {
            if (await repository.FindUserAsync(username, default) is null)
                await repository.CreateUserAsync(new(Guid.NewGuid(), username, username, "unused", role, true), default);
            await repository.SetUserCompanyScopeAsync(username, company, false, [], "admin", default);
        }
        var project = await ApiTestAuthorization.CreateProjectAsync(repository, new("PROD-API-" + Guid.NewGuid().ToString("N"),
            "生产接口", "admin", "vault", "release"), "admin", default);
        var item = new BomItem(Guid.NewGuid(), project.Id, BomKind.NonStandard, 1,
            "NS-API-1", "夹持座", 2, "件", "45钢", "7002541.00-02", "B", true);
        var release = new ReleasePackage(Guid.NewGuid(), project.Id, "FB-API",
            ReleasePackageState.Published, null, "B", "B", [], DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow, "release")
        { Scope = ReleaseScope.NonStandardWithDrawing, NonStandardBomSnapshot = [item], SelectedBomItemIds = [item.Id] };
        await repository.CreateReleasePackageAsync(release, default);

        var pending = (await client.GetFromJsonAsync<ProductionTrackingProject[]>("/api/production-tracking/projects?selfOnly=true"))!;
        Assert.True(pending.SelectMany(entry => entry.Packages).Single(entry => entry.ReleasePackageId == release.Id).HasUnscheduledProduction);

        var received = await client.PostAsJsonAsync($"/api/production-tracking/releases/{release.Id}/receive",
            new { requestId = Guid.NewGuid() });
        Assert.Equal(HttpStatusCode.OK, received.StatusCode);
        var initial = await received.Content.ReadFromJsonAsync<ProductionTrackingRecord>();
        Assert.NotNull(initial?.State.ReceivedAt);
        var line = Assert.Single(initial.State.Lines);
        Assert.Equal("7002541.00-02", line.DrawingNumber);
        Assert.Equal("NS-API-1", line.MaterialCode);
        Assert.Equal("夹持座", line.Name);
        var projectSummaries = (await client.GetFromJsonAsync<ProductionTrackingProject[]>("/api/production-tracking/projects"))!;
        Assert.Equal(2, projectSummaries.SelectMany(entry => entry.Packages).Single(entry => entry.ReleasePackageId == release.Id).TotalQuantity);
        var supplierCatalog = (await client.GetFromJsonAsync<ProductionSupplierCatalog>("/api/production-suppliers"))!;
        var categoryId = Guid.NewGuid();
        var categorySaved = await client.PutAsJsonAsync($"/api/production-suppliers/categories/{categoryId}",
            new SaveProductionSupplierCategory("接口外协分类", true, supplierCatalog.RowVersion));
        Assert.Equal(HttpStatusCode.OK, categorySaved.StatusCode);
        supplierCatalog = (await categorySaved.Content.ReadFromJsonAsync<ProductionSupplierCatalog>())!;
        var supplierId = Guid.NewGuid();
        var supplierSaved = await client.PutAsJsonAsync($"/api/production-suppliers/{supplierId}",
            new SaveProductionSupplier("API-SUP", "供应商A", "接口供应商有限公司", [categoryId], true, supplierCatalog.RowVersion, Contact: "私有联系人"));
        Assert.Equal(HttpStatusCode.OK, supplierSaved.StatusCode);
        var allocated = await client.PostAsJsonAsync($"/api/production-tracking/releases/{release.Id}/lots",
            new { lineId = line.Id, route = "External", quantity = 2, supplier = "供应商A",
                supplierId,
                assignee = "供应链", promisedOn = DateOnly.FromDateTime(DateTime.UtcNow.AddDays(2)),
                requestId = Guid.NewGuid() });
        Assert.Equal(HttpStatusCode.OK, allocated.StatusCode);
        var allocationRecord = (await allocated.Content.ReadFromJsonAsync<ProductionTrackingRecord>())!;
        var lot = Assert.Single(allocationRecord.State.Lots);
        var procurement = (await client.GetFromJsonAsync<ProjectProcurementTrackingResult>($"/api/projects/{project.Id}/procurement-tracking"))!;
        var tracked = Assert.Single(procurement.Items);
        Assert.Empty(tracked.PurchaseOrderNumbers);
        Assert.Equal("B", tracked.Manufacturing!.Revision);
        Assert.Equal(2, tracked.Manufacturing.AssignedQuantity);
        Assert.Equal(0, tracked.Manufacturing.QualifiedQuantity);
        Assert.Equal("供应商A", Assert.Single(tracked.Manufacturing.Batches).Supplier);
        Assert.NotNull(procurement.ManufacturingReadAt);
        supplierCatalog = (await supplierSaved.Content.ReadFromJsonAsync<ProductionSupplierCatalog>())!;
        Assert.Equal(HttpStatusCode.OK, (await client.PutAsJsonAsync($"/api/production-suppliers/{Guid.NewGuid()}",
            new SaveProductionSupplier("API-UNUSED", "未使用供应商", "未使用供应商有限公司", [categoryId], true, supplierCatalog.RowVersion))).StatusCode);
        await ApiTestAuthorization.GrantRoleAsync(repository, "Engineer", PermissionCodes.ProductionStatusView);
        Authorize(client, "engineer", "Engineer");
        var traceOptions = await client.GetAsync($"/api/production-tracking/status/releases/{release.Id}/external-suppliers");
        Assert.Equal(HttpStatusCode.OK, traceOptions.StatusCode);
        var traceChoices = (await traceOptions.Content.ReadFromJsonAsync<ProductionSupplierChoices>())!;
        Assert.Equal(supplierId, Assert.Single(traceChoices.Suppliers).Id);
        Assert.Equal(categoryId, Assert.Single(traceChoices.Categories).Id);
        Assert.DoesNotContain("私有联系人", await traceOptions.Content.ReadAsStringAsync());
        Assert.DoesNotContain("contact", await traceOptions.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/production-suppliers")).StatusCode);
        var blockedRoleName = "无项目内容" + Guid.NewGuid().ToString("N");
        var blockedRole = (await ApiTestAuthorization.CreateRoleAsync(repository, blockedRoleName, "追溯权限验证", "Engineer", default)).Roles.Single(item => item.Name == blockedRoleName);
        await repository.SetRolePermissionsAsync(blockedRole.Role, [], default);
        var blockedUser = "blocked-" + Guid.NewGuid().ToString("N");
        await repository.CreateUserAsync(new(Guid.NewGuid(), blockedUser, "无项目内容", "unused", UserRole.Engineer, true, CompanyId: company, RoleCode: blockedRole.Role), default);
        await repository.SetUserCompanyScopeAsync(blockedUser, company, false, [], "admin", default);
        Authorize(client, blockedUser, "Engineer");
        var visibleToBlockedUser = (await client.GetFromJsonAsync<ProductionTrackingProject[]>("/api/production-tracking/projects?selfOnly=true"))!;
        Assert.DoesNotContain(visibleToBlockedUser, entry => entry.Id == project.Id);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync($"/api/production-tracking/releases/{release.Id}/external-suppliers")).StatusCode);
        Authorize(client, "admin", "Administrator");
        var update = new UpdateProductionLotAllocation(lot.Id, "Self", 2, null, "机加", null, "改为内部加工", Guid.NewGuid(), allocationRecord.RowVersion);
        var edited = await client.PutAsJsonAsync($"/api/production-tracking/releases/{release.Id}/lot-allocation", update);
        Assert.Equal(HttpStatusCode.OK, edited.StatusCode);
        var editedRecord = (await edited.Content.ReadFromJsonAsync<ProductionTrackingRecord>())!;
        var editedLot = Assert.Single(editedRecord.State.Lots);
        Assert.Equal(lot.Id, editedLot.Id);
        Assert.Equal("Self", editedLot.Route);
        Assert.Null(editedLot.SupplierId);
        var selfOnly = (await client.GetFromJsonAsync<ProductionTrackingProject[]>("/api/production-tracking/projects?selfOnly=true"))!;
        Assert.Equal(2, selfOnly.SelectMany(project => project.Packages).Single(package => package.ReleasePackageId == release.Id).TotalQuantity);
        var outsource = update with { Route = "External", Supplier = "客户端不可信名称", SupplierId = supplierId,
            PromisedOn = DateOnly.FromDateTime(DateTime.UtcNow.AddDays(2)), RequestId = Guid.NewGuid(), ExpectedRowVersion = editedRecord.RowVersion };
        var outsourced = await client.PutAsJsonAsync($"/api/production-tracking/releases/{release.Id}/lot-allocation", outsource);
        Assert.Equal(HttpStatusCode.OK, outsourced.StatusCode);
        var outsourcedRecord = (await outsourced.Content.ReadFromJsonAsync<ProductionTrackingRecord>())!;
        Assert.Equal("供应商A", Assert.Single(outsourcedRecord.State.Lots).Supplier);
        Assert.Equal(lot.Id, Assert.Single(outsourcedRecord.State.Lots).Id);
        selfOnly = (await client.GetFromJsonAsync<ProductionTrackingProject[]>("/api/production-tracking/projects?selfOnly=true"))!;
        Assert.DoesNotContain(selfOnly.SelectMany(project => project.Packages), package => package.ReleasePackageId == release.Id);
        var externalOnly = (await client.GetFromJsonAsync<ProductionTrackingProject[]>("/api/production-tracking/projects?externalOnly=true"))!;
        Assert.Equal(2, externalOnly.SelectMany(project => project.Packages).Single(package => package.ReleasePackageId == release.Id).TotalQuantity);
        var replay = await client.PutAsJsonAsync($"/api/production-tracking/releases/{release.Id}/lot-allocation", outsource);
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.Equal(outsourcedRecord.RowVersion, (await replay.Content.ReadFromJsonAsync<ProductionTrackingRecord>())!.RowVersion);
        var bulk = new { lineIds = new[] { line.Id }, route = "Self", quantity = 999, requestId = Guid.NewGuid(), expectedRowVersion = outsourcedRecord.RowVersion };
        var batched = await client.PutAsJsonAsync($"/api/production-tracking/releases/{release.Id}/lot-allocations", bulk);
        Assert.Equal(HttpStatusCode.OK, batched.StatusCode);
        var batchRecord = (await batched.Content.ReadFromJsonAsync<ProductionTrackingRecord>())!;
        Assert.Equal(lot.Id, Assert.Single(batchRecord.State.Lots).Id);
        Assert.Equal(2, Assert.Single(batchRecord.State.Lots).Quantity);
        Assert.Equal("Self", Assert.Single(batchRecord.State.Lots).Route);
        var batchReplay = await client.PutAsJsonAsync($"/api/production-tracking/releases/{release.Id}/lot-allocations", bulk);
        Assert.Equal(batchRecord.RowVersion, (await batchReplay.Content.ReadFromJsonAsync<ProductionTrackingRecord>())!.RowVersion);
        using var qr = await client.GetAsync($"/api/production-tracking/releases/{release.Id}/lots/{lot.Id}/card-qr");
        Assert.Equal(HttpStatusCode.OK, qr.StatusCode);
        Assert.Equal("image/svg+xml", qr.Content.Headers.ContentType?.MediaType);
        Assert.Contains("<svg", await qr.Content.ReadAsStringAsync());

        Authorize(client, "engineer", "Engineer");
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PutAsJsonAsync($"/api/production-tracking/releases/{release.Id}/lot-allocations", bulk)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PutAsJsonAsync($"/api/production-tracking/releases/{release.Id}/lot-allocation", update)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/production-suppliers")).StatusCode);
        var forbidden = await client.PostAsJsonAsync($"/api/production-tracking/releases/{release.Id}/lots",
            new { lineId = line.Id, route = "Self", quantity = 1, requestId = Guid.NewGuid() });
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
    }
}
