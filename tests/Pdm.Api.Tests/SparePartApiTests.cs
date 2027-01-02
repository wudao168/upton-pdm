using System.IdentityModel.Tokens.Jwt;
using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;
using Xunit.Abstractions;

namespace Upton.Pdm.Api.Tests;

public sealed class SparePartApiTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData(ReleaseScope.StandardFormal, BomKind.Standard)]
    [InlineData(ReleaseScope.NonStandardWithDrawing, BomKind.NonStandard)]
    [InlineData(ReleaseScope.ElectricalFormal, BomKind.Electrical)]
    [InlineData(ReleaseScope.LegacyCombined, BomKind.Standard)]
    public async Task PublishedWearPartsUseFrozenRowsAndRetainPricing(ReleaseScope scope, BomKind kind)
    {
        await using var factory = new PdmApiFactory();
        using var client = factory.CreateClient();
        var repo = factory.Services.GetRequiredService<IPdmRepository>();
        var store = (ISparePartStore)repo;
        var company = (await repo.GetOrganizationDirectoryAsync(default)).Organizations.First().Id;
        var customer = (await repo.ListCustomersAsync(true, default)).First().Id;
        var storage = Path.Combine(AppContext.BaseDirectory, ".data", "wear", Guid.NewGuid().ToString("N"));
        var project = await repo.CreateNumberedProjectAsync(new(company, "P", 2, customer, "易损件同步", null,
            null, 1, "admin", storage, Path.Combine(storage, "release")), default);
        var item = new BomItem(Guid.NewGuid(), project.Id, kind, 1, "QA1", "滚轮", 2, "件", null, null, "A", true) { IsWearPart = true };
        var ordinary = item with { Id = Guid.NewGuid(), DrawingNumber = "QA2", IsWearPart = false };
        var unselected = item with { Id = Guid.NewGuid(), DrawingNumber = "QA3" };
        var now = DateTimeOffset.UtcNow;
        async Task Publish(ReleaseScope mode, BomItem row)
        {
            BomItem[] items = [row, ordinary, unselected];
            var package = new ReleasePackage(Guid.NewGuid(), project.Id, Guid.NewGuid().ToString("N"),
                ReleasePackageState.Publishing, null, "M1", "E1", [], now, null, null)
            {
                Scope = mode, StandardBomVersionId = Guid.NewGuid(), NonStandardBomVersionId = Guid.NewGuid(),
                ElectricalBomVersionId = Guid.NewGuid(), SelectedBomItemIds = [row.Id, ordinary.Id],
                StandardBomSnapshot = kind == BomKind.Standard ? items : [],
                NonStandardBomSnapshot = kind == BomKind.NonStandard ? items : [],
                ElectricalBomSnapshot = kind == BomKind.Electrical ? items : []
            };
            await repo.CreateReleasePackageAsync(package, default);
            if (mode == ReleaseScope.LegacyCombined)
                await repo.MarkPublishedWithBomBaselineAsync(package, storage, now, "admin", default);
            else await repo.MarkPublishedAsync(package.Id, storage, now, default);
        }
        await Publish(ReleaseScope.StandardLongLead, item);
        await Publish(ReleaseScope.StandardSupplement, item);
        Assert.Empty(await store.ListAsync(company, [project.Id], default));
        await Publish(scope, item);
        var part = Assert.Single(await store.ListAsync(company, [project.Id], default));
        Assert.Equal("Wear", part.Category);
        Assert.Equal(2m, part.QuantityPerSet);
        await store.SaveAsync(company, part with { ManualPrice = 23m, Note = "保留备注" }, default);
        await Publish(scope, item with { Quantity = 5, Revision = "B" });
        var updated = Assert.Single(await store.ListAsync(company, [project.Id], default));
        Assert.Equal(part.Id, updated.Id);
        Assert.Equal(23m, updated.ManualPrice);
        Assert.Equal("保留备注", updated.Note);
        Assert.Equal(5m, updated.QuantityPerSet);
        Assert.Empty(await store.ListAsync(Guid.NewGuid(), [project.Id], default));
    }

    [Fact]
    public async Task CompanyPricingAndProjectRelationsRespectDirectApiGrantsAndRevocation()
    {
        await using var factory = new PdmApiFactory();
        using var client = factory.CreateClient();
        const string prefix = "/api/spare-parts";
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(prefix)).StatusCode);
        var repository = factory.Services.GetRequiredService<IPdmRepository>();
        var directory = await repository.GetOrganizationDirectoryAsync(default);
        var company = directory.Organizations[0].Id;
        var otherCompany = directory.Organizations[1].Id;
        var customer = (await repository.ListCustomersAsync(true, default)).First().Id;
        var storage = Path.Combine(AppContext.BaseDirectory, ".data", "spare-part-tests", Guid.NewGuid().ToString("N"));
        var system = await repository.GetSystemSettingsAsync(default);
        await repository.UpdateSystemSettingsAsync(system with { VaultRoot = storage }, default);
        const string actor = "spare-qa";
        const string role = "spare-qa-role";
        await repository.CreateUserAsync(new(Guid.NewGuid(), actor, "备件验收", "unused", UserRole.Engineer, true, RoleCode: role, CompanyId: company), default);
        await repository.SetUserCompanyScopeAsync(actor, company, false, [], "admin", default);
        var project = await CreateProject(company, "本公司备件");
        var other = await CreateProject(otherCompany, "外公司备件");
        client.DefaultRequestHeaders.Add("X-Company-Id", company.ToString());
        Login(client, actor);

        var common = new[] { PermissionCodes.ProjectView, PermissionCodes.ProjectContentView, PermissionCodes.RoleSettingsView, PermissionCodes.StandardLibraryView };
        var settings = await repository.GetAuthorizationSettingsAsync(default);
        var template = new AuthorizationTemplate(role, "备件验收", "", Grants(common), role);
        settings = await repository.SaveAuthorizationSettingsAsync(settings with { Templates = [template] }, settings.Revision, default);
        var catalog = await client.GetFromJsonAsync<JsonElement>("/api/role-permissions");
        var permissions = RolePermissionCatalog.Permissions.Where(item => item.Module == "备品备件").ToArray();
        Assert.Contains(permissions, permission => permission.Code == SparePartPermissions.View);
        Assert.All(permissions, permission => Assert.Contains(catalog.GetProperty("permissions").EnumerateArray(),
            item => item.GetProperty("code").GetString() == permission.Code));
        Assert.DoesNotContain(SparePartPermissions.View, RolePermissionCatalog.InitialPermissions("Administrator", UserRole.Administrator));
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(prefix)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(prefix + "/categories")).StatusCode);
        const string costSettingsPath = "/api/purchase-cost/settings";
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(costSettingsPath)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsync("/api/purchase-cost/synchronize", null)).StatusCode);
        const string spareSyncPath = prefix + "/synchronize";
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsync(spareSyncPath + "?background=true", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(spareSyncPath + "/" + Guid.NewGuid())).StatusCode);
        var standardMaterials = await client.GetFromJsonAsync<JsonElement>("/api/standard-library/materials");
        Assert.False(standardMaterials.GetProperty("canViewPurchaseCost").GetBoolean());

        var allowed = common.Where(code => code != PermissionCodes.RoleSettingsView).Concat(permissions.Select(item => item.Code)).Concat([
            ProjectCenterPermissions.Tab("bom"), "bom.mechanical.row.view", "bom.electrical.row.view", "document.view",
            ProjectCenterPermissions.Download]).ToArray();
        settings = await repository.SaveAuthorizationSettingsAsync(settings with { Templates = [template with { Grants = Grants(allowed) }] }, settings.Revision, default);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/role-permissions")).StatusCode);
        var categoryPath = prefix + "/categories";
        var defaults = (await client.GetFromJsonAsync<SpareCategorySettings>(categoryPath))!;
        Assert.Equal(["易损件", "耗材", "备件", "其他"], defaults.Categories.Select(item => item.Name));
        var edited = defaults with { Categories = defaults.Categories.Select(item => item.Id == "Other" ? item with { IsActive = false } : item)
            .Append(new("", "保养件", true)).ToArray() };
        await Success(await client.PutAsJsonAsync(categoryPath, edited));
        Assert.Equal(HttpStatusCode.Conflict, (await client.PutAsJsonAsync(categoryPath, edited)).StatusCode);
        var categories = (await client.GetFromJsonAsync<SpareCategorySettings>(categoryPath))!;
        var custom = categories.Categories.Single(item => item.Name == "保养件");
        Assert.NotEmpty(custom.Id);
        var pricing = new SparePricing(0, 1.2m, [new(0, 120, 2), new(120, null, 1.8m)], "QA", "CNY");
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PutAsJsonAsync(prefix + "/pricing", pricing with { Bands = [new(0, 100, 2), new(120, null, 1.8m)] })).StatusCode);
        await Success(await client.PutAsJsonAsync(prefix + "/pricing", pricing));
        Assert.Equal(HttpStatusCode.Conflict, (await client.PutAsJsonAsync(prefix + "/pricing", pricing)).StatusCode);
        var manual = new SpareManualInput(project.Id, "QA-100", "测试备件", "规格", "品牌", "件", 1, custom.Id, true, null, null, null, 3);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync(prefix + "/manual", manual with { Category = "Other" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync(prefix + "/manual", manual with { QuantityPerSet = 1.5m })).StatusCode);
        await Success(await client.PostAsJsonAsync(prefix + "/manual", manual));
        await Success(await client.PostAsJsonAsync(prefix + "/manual", manual));
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync(prefix + "/manual", manual with { ProjectId = other.Id })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(prefix + "?projectId=" + other.Id)).StatusCode);
        var store = (ISparePartStore)repository;
        var now = DateTimeOffset.UtcNow;
        await store.SavePricesAsync(company, "QA", "CNY", [new("QA-100", 100m, "001", "件", "PO-QA", now, now)], default);
        var row = Assert.Single((await List()).Items);
        Assert.Equal("保养件", row.CategoryName);
        Assert.Equal(3, row.Part.QuantityPerSet);
        Assert.Equal(1, row.Part.Quantity);
        Assert.Equal(project.DeviceModel, row.Project.DeviceModel);
        Assert.Equal(project.SerialNumbers.ToArray(), row.Project.SerialNumbers.ToArray());
        Assert.Equal(defaults.Categories, (await store.CategoriesAsync(otherCompany, default)).Categories);
        Assert.Equal(120m, row.Cost);
        Assert.Equal(216m, row.Price);
        Assert.Equal(100m, row.RawCost);
        settings = await repository.SaveAuthorizationSettingsAsync(settings with
        {
            Templates = [template with { Grants = Grants(allowed.Append(PurchaseCostPermissions.Manage)) }]
        }, settings.Revision, default);
        var purchaseCost = (await client.GetFromJsonAsync<PurchaseCostSettingsView>(costSettingsPath))!.Settings;
        Assert.Equal(1.2m, purchaseCost.DisplayMultiplier);
        var legacyCost = await ((IPurchaseCostStore)repository).SaveSettingsAsync(company, purchaseCost with { DisplayMultiplier = 1.2001m }, default);
        purchaseCost = (await client.GetFromJsonAsync<PurchaseCostSettingsView>(costSettingsPath))!.Settings;
        Assert.Equal(1.20m, purchaseCost.DisplayMultiplier);
        Assert.Equal(legacyCost.RowVersion, purchaseCost.RowVersion);
        Assert.Equal(120m, Assert.Single((await List()).Items).Cost);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PutAsJsonAsync(costSettingsPath, purchaseCost with { DisplayMultiplier = 1.2001m })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PutAsJsonAsync(costSettingsPath, purchaseCost with { DisplayMultiplier = 0.001m })).StatusCode);
        await Success(await client.PutAsJsonAsync(costSettingsPath, purchaseCost with { DisplayMultiplier = 1.20m }));
        purchaseCost = (await client.GetFromJsonAsync<PurchaseCostSettingsView>(costSettingsPath))!.Settings;
        Assert.Equal(1.20m, purchaseCost.DisplayMultiplier);
        var updatedCost = purchaseCost with { DisplayMultiplier = 1.35m, BatchSize = 30, IntervalMinutes = 90 };
        await Success(await client.PutAsJsonAsync(costSettingsPath, updatedCost));
        Assert.Equal(HttpStatusCode.Conflict, (await client.PutAsJsonAsync(costSettingsPath, updatedCost)).StatusCode);
        var updatedRow = Assert.Single((await List()).Items);
        Assert.Equal(135m, updatedRow.Cost);
        Assert.Equal(216m, updatedRow.Price);
        Assert.Null(await ((IPurchaseCostStore)repository).ReadSettingsAsync(otherCompany, default));
        settings = await repository.SaveAuthorizationSettingsAsync(settings with { Templates = [template with { Grants = Grants(allowed) }] },
            settings.Revision, default);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(costSettingsPath)).StatusCode);
        await Success(await client.PutAsJsonAsync(prefix + "/" + row.Part.Id + "/price", new SparePriceInput(row.Part.RowVersion, 230m)));
        row = Assert.Single((await List()).Items);
        Assert.Equal(230m, row.Price);
        Assert.Equal("手动定价", row.PriceSource);
        await Success(await client.PutAsJsonAsync(prefix + "/" + row.Part.Id + "/price", new SparePriceInput(row.Part.RowVersion, null)));
        Assert.Equal(216m, Assert.Single((await List()).Items).Price);

        foreach (var kind in new[] { BomKind.Standard, BomKind.NonStandard, BomKind.Electrical })
        {
            var source = new BomItem(Guid.NewGuid(), project.Id, kind, 1, "BOM-" + kind, "关联备件", 2, "件", null, null, "A", true);
            var stored = Assert.Single(await repository.ReplaceBomAsync(project.Id, kind, [source], default));
            var request = new SpareBomInput(project.Id, kind, null, [stored.Id], "Wear");
            await Success(await client.PostAsJsonAsync(prefix + "/from-bom", request));
            await Success(await client.PostAsJsonAsync(prefix + "/from-bom", request));
        }
        var page = await List();
        Assert.True(page.CanViewPrice);
        Assert.True(page.CanPrice);
        Assert.True(page.CanManageCategories);
        Assert.Equal(4, page.Total);
        Assert.All(page.Items.Where(item => item.Part.SourceKind is not null), item => Assert.Equal(2, item.Part.QuantityPerSet));

        var selection = "ids=" + row.Part.Id;
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync(prefix + "/export?quotation=true")).StatusCode);
        await store.AddAsync(otherCompany, [row.Part with { Id = Guid.NewGuid(), ProjectId = other.Id, MaterialCode = "FOREIGN-QA" }], default);
        var foreign = Assert.Single(await store.ListAsync(otherCompany, [other.Id], default));
        var materials = factory.Services.GetRequiredService<IMaterialRepository>();
        var integration = await materials.GetIntegrationConfigurationAsync(default);
        await materials.SaveIntegrationConfigurationAsync(integration with { BaseUrl = "http://fixture.invalid", ClientSecretCiphertext = "protected:test" }, default);
        using var queued = await client.PostAsync(spareSyncPath + "?background=true", null);
        Assert.Equal(HttpStatusCode.Accepted, queued.StatusCode);
        var requestId = (await queued.Content.ReadFromJsonAsync<SparePurchaseCostStatus>())!.RequestId!.Value;
        var requestStore = (IPurchaseCostStore)repository;
        var spareRequest = Assert.Single(await requestStore.ListPendingSparesAsync(company, default));
        Assert.Equal(page.Items.Select(item => item.Part.MaterialCode).Distinct().Order(), spareRequest.MaterialCodes.Order());
        Assert.DoesNotContain(foreign.MaterialCode, spareRequest.MaterialCodes);
        var ownPath = spareSyncPath + "/" + requestId;
        Assert.Equal("Queued", (await client.GetFromJsonAsync<SparePurchaseCostStatus>(ownPath))!.Status);
        var another = spareRequest with { Id = Guid.NewGuid(), Actor = "admin" };
        await requestStore.EnqueueSpareAsync(another, default);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(spareSyncPath + "/" + another.Id)).StatusCode);
        var anotherCompany = spareRequest with { Id = Guid.NewGuid(), Company = otherCompany };
        await requestStore.EnqueueSpareAsync(anotherCompany, default);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(spareSyncPath + "/" + anotherCompany.Id)).StatusCode);
        settings = await repository.SaveAuthorizationSettingsAsync(settings with
        {
            Templates = [template with { Grants = Grants(allowed.Where(code => code != SparePartPermissions.Pricing)) }]
        }, settings.Revision, default);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(ownPath)).StatusCode);
        settings = await repository.SaveAuthorizationSettingsAsync(settings with { Templates = [template with { Grants = Grants(allowed) }] },
            settings.Revision, default);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(prefix + "/export?quotation=true&" + selection + "&ids=" + foreign.Id)).StatusCode);
        using (var zip = new ZipArchive(new MemoryStream(await client.GetByteArrayAsync(prefix + "/export?quotation=true&" + selection))))
        {
            Assert.NotNull(zip.GetEntry("xl/media/uplm-company-logo.png"));
            using var reader = new StreamReader(zip.GetEntry("xl/worksheets/sheet1.xml")!.Open());
            var sheet = await reader.ReadToEndAsync();
            Assert.Contains("未税售价", sheet);
            Assert.DoesNotContain("未税成本", sheet);
            Assert.DoesNotContain("PO-QA", sheet);
            Assert.Contains("QA-100", sheet);
            Assert.DoesNotContain("BOM-Standard", sheet);
            Assert.Contains("设备型号", sheet);
            Assert.Contains("设备序列号", sheet);
            Assert.Contains("单套数量", sheet);
        }
        using (var zip = new ZipArchive(new MemoryStream(await client.GetByteArrayAsync(prefix + "/export?" + selection))))
        {
            using var reader = new StreamReader(zip.GetEntry("xl/worksheets/sheet1.xml")!.Open());
            Assert.Contains("保养件", await reader.ReadToEndAsync());
        }

        var blank = manual with { Name = "待编码备件", MaterialCode = "" };
        await Success(await client.PostAsJsonAsync(prefix + "/manual", blank));
        var pending = (await List()).Items.Single(x => x.Part.Name == blank.Name);
        Assert.True(pending.CanFillMaterialCode);
        var resource = prefix + "/" + pending.Part.Id;
        var fill = new SpareDetailsInput(pending.Part.RowVersion, " QA-100 ", custom.Id, 1, "待补");
        Assert.Equal(HttpStatusCode.Conflict, (await client.PutAsJsonAsync(resource + "/details", fill)).StatusCode);
        Assert.Equal(pending.Part.RowVersion, (await store.FindAsync(company, pending.Part.Id, default))!.RowVersion);
        await Success(await client.PutAsJsonAsync(resource + "/price", new SparePriceInput(fill.RowVersion, 0m)));
        pending = (await List()).Items.Single(x => x.Part.Id == pending.Part.Id);
        Assert.False(pending.CanFillMaterialCode);
        fill = fill with { MaterialCode = "QA-101", RowVersion = pending.Part.RowVersion };
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PutAsJsonAsync(resource + "/details", fill)).StatusCode);
        Assert.Empty((await store.FindAsync(company, pending.Part.Id, default))!.MaterialCode);
        await Success(await client.PutAsJsonAsync(resource + "/price", new SparePriceInput(fill.RowVersion, null)));
        Assert.Equal(HttpStatusCode.Conflict, (await client.PutAsJsonAsync(resource + "/details", fill)).StatusCode);
        await Success(await client.PutAsJsonAsync(resource + "/details", fill with { RowVersion = fill.RowVersion + 1 }));
        await Success(await client.PostAsJsonAsync(prefix + "/manual", manual with { MaterialCode = "qa-101" }));
        Assert.Equal(pending.Part.Id, Assert.Single((await List()).Items, x =>
            x.Part.MaterialCode.Equals("QA-101", StringComparison.OrdinalIgnoreCase)).Part.Id);

        settings = await repository.SaveAuthorizationSettingsAsync(settings with
        {
            Templates = [template with { Grants = Grants(common.Concat([SparePartPermissions.View, SparePartPermissions.Export])
                .Concat(permissions.Where(permission => permission.Code == "spare-parts.price.view").Select(permission => permission.Code))) }]
        }, settings.Revision, default);
        page = await List();
        Assert.True(page.CanViewPrice);
        Assert.False(page.CanSeeCost);
        row = page.Items.Single(value => value.Part.MaterialCode == "QA-100");
        Assert.Null(row.Cost);
        Assert.Null(row.RawCost);
        Assert.Null(row.PurchaseDocument);
        Assert.Equal(216m, row.Price);
        await Success(await client.GetAsync(prefix + "/export?quotation=true&" + selection));

        settings = await repository.SaveAuthorizationSettingsAsync(settings with
        {
            Templates = [template with { Grants = Grants(allowed.Where(code => code != SparePartPermissions.PriceView)) }]
        }, settings.Revision, default);
        page = await List();
        Assert.False(page.CanViewPrice);
        Assert.True(page.CanSeeCost);
        Assert.False(page.CanPrice);
        Assert.Null(page.MissingPrice);
        row = page.Items.Single(value => value.Part.MaterialCode == "QA-100");
        Assert.Equal(135m, row.Cost);
        Assert.Null(row.Price);
        Assert.Empty(row.PriceSource);
        Assert.Null(row.Part.ManualPrice);
        Assert.Null(row.RawCost);
        Assert.Null(row.PurchaseDocument);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(prefix + "/export?quotation=true&" + selection)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(prefix + "/pricing")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsync(prefix + "/synchronize", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PutAsJsonAsync(prefix + "/" + row.Part.Id + "/price", new SparePriceInput(row.Part.RowVersion, 1))).StatusCode);
        using (var zip = new ZipArchive(new MemoryStream(await client.GetByteArrayAsync(prefix + "/export?" + selection))))
        {
            using var reader = new StreamReader(zip.GetEntry("xl/worksheets/sheet1.xml")!.Open());
            var sheet = await reader.ReadToEndAsync();
            Assert.Contains("未税成本", sheet);
            Assert.DoesNotContain("未税售价", sheet);
            Assert.DoesNotContain(">216<", sheet);
        }

        settings = await repository.SaveAuthorizationSettingsAsync(settings with
        {
            Templates = [template with { Grants = Grants(common.Concat([SparePartPermissions.View, SparePartPermissions.Export])) }]
        }, settings.Revision, default);
        page = await List();
        Assert.False(page.CanViewPrice);
        Assert.False(page.CanSeeCost);
        Assert.Null(page.MissingPrice);
        Assert.All(page.Items, item => { Assert.Null(item.Price); Assert.Null(item.Cost); });
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(prefix + "/export?" + selection)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(categoryPath)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PutAsJsonAsync(categoryPath, categories)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PutAsJsonAsync(prefix + "/" + row.Part.Id + "/price", new SparePriceInput(row.Part.RowVersion, 1))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(prefix + "/" + row.Part.Id + "/drawings/0/download")).StatusCode);
        await repository.SaveAuthorizationSettingsAsync(settings with { Templates = [template] }, settings.Revision, default);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(prefix)).StatusCode);

        async Task<Project> CreateProject(Guid companyId, string name) =>
            await repository.CreateNumberedProjectAsync(new(companyId, "P", 2, customer, name, null, null, 1, actor, storage, Path.Combine(storage, "release")), default);
        async Task<SparePartPage> List() => (await client.GetFromJsonAsync<SparePartPage>(prefix))!;
    }

    [Fact]
    public async Task SearchCombinesProjectEquipmentAndMaterialFieldsWithoutWideningScope()
    {
        await using var factory = new PdmApiFactory();
        using var client = factory.CreateClient();
        const string path = "/api/spare-parts";
        var repository = factory.Services.GetRequiredService<IPdmRepository>();
        var directory = await repository.GetOrganizationDirectoryAsync(default);
        var company = directory.Organizations[0].Id;
        var otherCompany = directory.Organizations[1].Id;
        var customer = (await repository.ListCustomersAsync(true, default)).First().Id;
        var store = (ISparePartStore)repository;
        const string actor = "spare-search-qa";
        const string role = "spare-search-qa-role";
        await repository.CreateUserAsync(new(Guid.NewGuid(), actor, "备件搜索验收", "unused", UserRole.Engineer, true,
            RoleCode: role, CompanyId: company), default);
        await repository.SetUserCompanyScopeAsync(actor, company, false, [], "admin", default);
        client.DefaultRequestHeaders.Add("X-Company-Id", company.ToString());
        Login(client, actor);

        var root = await CreateProject(company, "装配产线验收");
        var child = await repository.CreateSubprojectAsync(new(root.Id, "装载设备验收", null, 2), default);
        var alternate = await CreateProject(company, "检测项目验收");
        var foreign = await CreateProject(otherCompany, "外部项目验收");
        var childPart = Part(child, "QA-A100", "定位垫块", "MAT-SPEC-100", "Spare");
        var alternatePart = Part(alternate, "QA-B200", "导向垫块", "MAT-SPEC-200", "Wear");
        var foreignPart = Part(foreign, "QA-A100", "定位垫块", "MAT-SPEC-100", "Spare");
        await store.AddAsync(company, [childPart, alternatePart], default);
        await store.AddAsync(otherCompany, [foreignPart], default);

        var settings = await repository.GetAuthorizationSettingsAsync(default);
        var common = new[] { PermissionCodes.ProjectView, PermissionCodes.ProjectContentView };
        var template = new AuthorizationTemplate(role, "搜索验收", "", Grants(common), role);
        settings = await repository.SaveAuthorizationSettingsAsync(settings with { Templates = [template] }, settings.Revision, default);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(path + "?materialQuery=QA-A100")).StatusCode);
        const string priceView = "spare-parts.price.view";
        var permissions = RolePermissionCatalog.Permissions.Where(item => item.Module == "备品备件").Select(item => item.Code).ToArray();
        settings = await repository.SaveAuthorizationSettingsAsync(settings with
        {
            Templates = [template with { Grants = Grants(common.Concat(permissions)) }]
        }, settings.Revision, default);

        var all = await Search();
        Assert.Equal(2, all.Total);
        foreach (var term in new[] { root.Code, "装配产线", child.Code, "装载设备", child.DeviceModel!, child.SerialNumbers[1], "  装载设备  " })
            Assert.Equal(childPart.Id, Assert.Single((await Search(projectQuery: term)).Items).Part.Id);
        Assert.Empty((await Search(projectQuery: root.SerialNumbers[0])).Items);
        Assert.Empty((await Search(projectQuery: foreign.Name)).Items);
        Assert.Empty((await Search(projectQuery: childPart.MaterialCode)).Items);
        Assert.Empty((await Search(materialQuery: child.Code)).Items);
        Assert.Empty((await Search(materialQuery: childPart.Specification)).Items);
        Assert.Equal(childPart.Id, Assert.Single((await Search(query: childPart.Specification)).Items).Part.Id);
        Assert.Equal(childPart.Id, Assert.Single((await Search(materialQuery: " qa-a100 ")).Items).Part.Id);
        Assert.Equal(2, (await Search(materialQuery: "垫块")).Total);
        var scoped = await Search(projectQuery: child.Code, materialQuery: "垫块", category: "Spare");
        Assert.Equal(childPart.Id, Assert.Single(scoped.Items).Part.Id);
        Assert.Equal(all.Projects.Select(project => project.Id), scoped.Projects.Select(project => project.Id));
        Assert.Empty((await Search(projectQuery: child.Code, materialQuery: alternatePart.MaterialCode)).Items);
        Assert.Empty((await Search(projectQuery: child.Code, materialQuery: "垫块", category: "Wear")).Items);
        var paged = await Search(materialQuery: "垫块", pageSize: 1);
        Assert.Equal(2, paged.Total);
        Assert.Single(paged.Items);

        var export = path + "/export?quotation=true&ids=" + childPart.Id;
        await Success(await client.GetAsync(export + "&" + Parameters(projectQuery: child.Code, materialQuery: "垫块", category: "Spare")));
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(export + "&" + Parameters(materialQuery: alternatePart.MaterialCode))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(export + "&ids=" + foreignPart.Id)).StatusCode);
        if (Environment.GetEnvironmentVariable("PDM_SPARE_SEARCH_BENCHMARK") == "1")
        {
            const int projectCount = 235;
            const int samples = 20;
            for (var index = all.Projects.Count; index < projectCount; index++)
                await CreateProject(company, $"搜索性能样本 {index}");
            var benchmark = await Search();
            Assert.Equal(projectCount, benchmark.Projects.Count);
            await Measure(() => Search(query: child.Code));
            await Measure(() => Search(projectQuery: child.Code));
            var legacy = new List<double>(samples);
            var split = new List<double>(samples);
            for (var index = 0; index < samples; index++)
            {
                legacy.Add(await Measure(() => Search(query: child.Code)));
                split.Add(await Measure(() => Search(projectQuery: child.Code)));
            }
            output.WriteLine($"Warm in-memory HTTP, {benchmark.Projects.Count} projects / {benchmark.Total} parts, {samples} requests per filter, " +
                $"median {Median(legacy):F2} ms legacy and {Median(split):F2} ms split.");

            async Task<double> Measure(Func<Task<SparePartPage>> action)
            {
                var started = Stopwatch.GetTimestamp();
                var result = await action();
                var elapsed = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                Assert.Equal(childPart.Id, Assert.Single(result.Items).Part.Id);
                return elapsed;
            }
            static double Median(List<double> values)
            {
                values.Sort();
                return (values[values.Count / 2 - 1] + values[values.Count / 2]) / 2;
            }
        }
        if (permissions.Contains(priceView))
        {
            settings = await repository.SaveAuthorizationSettingsAsync(settings with
            {
                Templates = [template with { Grants = Grants(common.Concat(permissions.Where(code => code != priceView))) }]
            }, settings.Revision, default);
            var filtered = await client.GetFromJsonAsync<JsonElement>(path + "?materialQuery=QA-A100");
            Assert.False(filtered.GetProperty("canViewPrice").GetBoolean());
            Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(export + "&materialQuery=QA-A100")).StatusCode);
        }
        await repository.SaveAuthorizationSettingsAsync(settings with { Templates = [template] }, settings.Revision, default);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(path + "?projectQuery=" + child.Code)).StatusCode);

        Task<Project> CreateProject(Guid companyId, string name) => repository.CreateNumberedProjectAsync(new(companyId,
            "P", 2, customer, name, null, null, 1, actor, factory.VaultRoot, Path.Combine(factory.VaultRoot, "release")), default);
        static SparePart Part(Project project, string code, string name, string specification, string category) => new(
            Guid.NewGuid(), project.Id, code, code, name, specification, null, "件", 1, category, false, null, null, null, null, null, null, []);
        async Task<SparePartPage> Search(string? projectQuery = null, string? materialQuery = null, string? category = null,
            string? query = null, int? pageSize = null) =>
            (await client.GetFromJsonAsync<SparePartPage>(path + "?" + Parameters(projectQuery, materialQuery, category, query, pageSize)))!;
        static string Parameters(string? projectQuery = null, string? materialQuery = null, string? category = null,
            string? query = null, int? pageSize = null) => string.Join('&', new (string Name, string? Value)[]
            {
                ("projectQuery", projectQuery), ("materialQuery", materialQuery), ("category", category), ("query", query),
                ("pageSize", pageSize?.ToString())
            }.Where(parameter => parameter.Value is not null).Select(parameter => $"{parameter.Name}={Uri.EscapeDataString(parameter.Value!)}"));
    }

    private static AuthorizationGrant[] Grants(IEnumerable<string> codes) =>
        codes.Distinct().Select(code => new AuthorizationGrant(code, ["company"])).ToArray();

    private static async Task Success(HttpResponseMessage response)
    {
        Assert.True(response.IsSuccessStatusCode, $"{response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
    }

    private static void Login(HttpClient client, string actor)
    {
        var token = new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken("upton-pdm", "upton-pdm-clients",
            [new(ClaimTypes.Name, actor), new(ClaimTypes.Role, "Engineer")], expires: DateTime.UtcNow.AddMinutes(10),
            signingCredentials: new(new SymmetricSecurityKey(Encoding.UTF8.GetBytes("development-only-pdm-signing-key-2026")), SecurityAlgorithms.HmacSha256)));
        client.DefaultRequestHeaders.Authorization = new("Bearer", token);
    }
}
