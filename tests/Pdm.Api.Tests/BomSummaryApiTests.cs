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

namespace Upton.Pdm.Api.Tests;

public sealed class BomSummaryApiTests : IClassFixture<PdmApiFactory>
{
    private static async Task<string> EditBaseAsync(IPdmRepository repository, Guid projectId, BomKind kind) =>
        BomSummaryProjection.EditBase(projectId, kind,
            BomSummaryProjection.Fingerprint(await repository.GetBomAsync(projectId, kind, default)));

    [Theory]
    [InlineData(BomKind.Standard, ReleaseScope.StandardFormal, "01021000258", "0102")]
    [InlineData(BomKind.NonStandard, ReleaseScope.NonStandardWithDrawing, "02041000318", "0204")]
    [InlineData(BomKind.Electrical, ReleaseScope.ElectricalFormal, "01010004984", "0101")]
    public async Task ReplacePublishedMaterialKeepsSnapshotAndRejectsStaleEdit(
        BomKind kind, ReleaseScope releaseScope, string originalCode, string category)
    {
        using var services = factory.Services.CreateScope();
        var provider = services.ServiceProvider;
        var repo = provider.GetRequiredService<IPdmRepository>();
        var brand = "替换验证" + Guid.NewGuid().ToString("N")[..8];
        await provider.GetRequiredService<IMaterialBrandRepository>().SaveAsync(new(Guid.NewGuid(), brand, true, 0, []), null, default);
        var replacement = await provider.GetRequiredService<MaterialService>().CreateAsync(new(null, "替换目标",
            Enum.Parse<MaterialKind>(kind.ToString()), MaterialSupplyMode.Purchase, "001", $"TEST-{Guid.NewGuid():N}",
            "P20", null, brand, null, null, null, CategoryCode: category), "admin", UserRole.Administrator, default);
        var project = await ApiTestAuthorization.CreateProjectAsync(repo,
            new($"REPLACE-{Guid.NewGuid():N}", "换料与并发", "admin", "vault", "release"), "admin", default);
        var old = new BomItem(Guid.NewGuid(), project.Id, kind, 1, originalCode, "原料品", 2, "001", null, "OLD", "W1", true)
            { Source = "Manual", Brand = brand };
        await repo.ReplaceBomAsync(project.Id, kind, [old], default);
        var now = DateTimeOffset.UtcNow;
        var package = new ReleasePackage(Guid.NewGuid(), project.Id, "RP-" + project.Code, ReleasePackageState.Published, null,
            "", "E-TEST-B01", [], now, now, null)
        {
            Scope = releaseScope, StandardBomRevision = "S-TEST-B01", NonStandardBomRevision = "N-TEST-B01",
            StandardBomSnapshot = kind == BomKind.Standard ? [old] : [],
            NonStandardBomSnapshot = kind == BomKind.NonStandard ? [old] : [],
            ElectricalBomSnapshot = kind == BomKind.Electrical ? [old] : []
        };
        await repo.CreateReleasePackageAsync(package, default);
        var url = $"/api/projects/{project.Id}/boms/{kind}?summary=true";
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Add("X-UPLM-Bom-Edit", "1");
        using var response = await client.SendAsync(request);
        response.EnsureSuccessStatusCode();
        var initial = await response.Content.ReadFromJsonAsync<JsonElement>();
        var group = initial.GetProperty("items")[0];
        Assert.True(group.GetProperty("isPublishedInBom").GetBoolean());
        var edit = new BomSummaryEdit([old.Id], group.GetProperty("summaryFingerprint").GetString()!,
            ["drawingNumber", "name", "specification", "material"],
            new(1, replacement.MaterialCode, replacement.Name, old.Quantity, old.Unit, replacement.Material,
                replacement.Specification, "W1", true, Brand: brand));
        var body = new { items = Array.Empty<BomItemInput>(), summaryRows = new[] { edit }, editBase = initial.GetProperty("editBase").GetString() };
        using var save = await client.PutAsJsonAsync(url, body);
        Assert.True(save.IsSuccessStatusCode, await save.Content.ReadAsStringAsync());
        using var stale = await client.PutAsJsonAsync(url, body);
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        var working = Assert.Single(await repo.GetBomAsync(project.Id, kind, default));
        Assert.Equal((old.Id, replacement.MaterialCode, old.Quantity), (working.Id, working.DrawingNumber, working.Quantity));
        var published = await repo.FindReleasePackageAsync(package.Id, default);
        Assert.NotNull(published);
        var frozen = Assert.Single(published.StandardBomSnapshot.Concat(published.NonStandardBomSnapshot).Concat(published.ElectricalBomSnapshot));
        Assert.Equal((old.Id, originalCode, old.Quantity, old.Specification), (frozen.Id, frozen.DrawingNumber, frozen.Quantity, frozen.Specification));
    }

    [Fact]
    public async Task ExcelPreviewRequiresMatchingSourceThenMergesOrRecyclesWithoutChangingIds()
    {
        using var scope = factory.Services.CreateScope();
        var repo = scope.ServiceProvider.GetRequiredService<IPdmRepository>();
        var project = await ApiTestAuthorization.CreateProjectAsync(repo, new($"XLSX-{Guid.NewGuid():N}", "导入预览验收", "admin","vault","release"),"admin",default);
        const BomKind kind = BomKind.Electrical;
        var a = new BomItem(Guid.NewGuid(),project.Id,kind,1,"EL-A","控制器",3,"001",null,"ABC","W1",true) {Source="Manual"};
        var b = a with {Id=Guid.NewGuid(),Sequence=2,DrawingNumber="EL-B",Name="继电器",Quantity=5};
        await repo.ReplaceBomAsync(project.Id,kind,[a,b],default);
        var bytes = Upton.Pdm.Infrastructure.BomWorkbook.Write([a with {Quantity=4}]);
        async Task<HttpResponseMessage> Post(string query)
        {
            using var body = new MultipartFormDataContent();
            body.Add(new ByteArrayContent(bytes),"file","bom.xlsx");
            return await client.PostAsync($"/api/projects/{project.Id}/boms/Electrical/import?{query}",body);
        }
        async Task<string> Preview(bool replace)
        {
            using var res=await Post($"preview=true&replace={replace}");
            Assert.True(res.IsSuccessStatusCode,await res.Content.ReadAsStringAsync());
            var json=await res.Content.ReadFromJsonAsync<JsonElement>();
            Assert.False(json.GetProperty("hasConflicts").GetBoolean());
            Assert.Contains(json.GetProperty("rows").EnumerateArray(),x=>x.GetProperty("action").GetString()==(replace?"删除":"保留"));
            return json.GetProperty("version").GetString()!;
        }
        var version = await Preview(false);
        Assert.Equal(HttpStatusCode.Conflict,(await Post("replace=true&version="+version)).StatusCode);
        Assert.Equal(3,(await repo.GetBomAsync(project.Id,kind,default)).Single(x=>x.Id==a.Id).Quantity);
        using var merged=await Post("version="+version);
        Assert.True(merged.IsSuccessStatusCode,await merged.Content.ReadAsStringAsync());
        var result=await repo.GetBomAsync(project.Id,kind,default);
        Assert.Equal(4,result.Single(x=>x.Id==a.Id).Quantity);
        Assert.Equal(5,result.Single(x=>x.Id==b.Id && !x.IsManuallyExcluded).Quantity);
        Assert.Equal(HttpStatusCode.Conflict,(await Post("version="+version)).StatusCode);
        using var replaced=await Post("replace=true&version="+await Preview(true));
        Assert.True(replaced.IsSuccessStatusCode,await replaced.Content.ReadAsStringAsync());
        Assert.Contains(await repo.GetBomAsync(project.Id,kind,default),x=>x.Id==b.Id && x.IsManuallyExcluded);
    }

    [Fact]
    public async Task PlannedOutsideStatusReturnsOnlyPublishedRowHistoryWithinTheProject()
    {
        using var scope = factory.Services.CreateScope();
        var repository = scope.ServiceProvider.GetRequiredService<IPdmRepository>();
        var project = await ApiTestAuthorization.CreateProjectAsync(repository,
            new("PLANOUT-" + Guid.NewGuid().ToString("N"), "计划外发布验收", "admin", "vault", "release"), "admin", default);
        var item = new BomItem(Guid.NewGuid(), project.Id, BomKind.Standard, 1, "PO-1", "定位件", 10, "001", null, "T", "W1", true);
        var current = item with { Quantity = 12 };
        var carried = item with { Id = Guid.NewGuid(), DrawingNumber = "PO-2" };
        await repository.ReplaceBomAsync(project.Id, BomKind.Standard, [current, carried], default);
        var now = DateTimeOffset.UtcNow;
        var reason = new ReleaseChangeReasonSelection("Other", "custom-loss-reorder", "其他", "丢失补订");
        await repository.CreateReleasePackageAsync(new(Guid.NewGuid(), project.Id, "RP-PO-BASE", ReleasePackageState.Published, null, "", "", [], now.AddDays(-1), now.AddDays(-1), "")
        { Scope = ReleaseScope.StandardFormal, StandardBomSnapshot = [item, carried] }, default);
        var supplement = new ReleasePackage(Guid.NewGuid(), project.Id, "RP-PO-1", ReleasePackageState.Published, null, "", "", [], now, now, "")
        { Scope = ReleaseScope.StandardSupplement, StandardBomSnapshot = [current, carried], SelectedBomItemIds = [item.Id], ChangeReasonSelections = [reason] };
        await repository.CreateReleasePackageAsync(supplement, default);
        await repository.CreateReleasePackageAsync(supplement with { Id = Guid.NewGuid(), Number = "RP-PO-DRAFT", State = ReleasePackageState.Draft }, default);

        var path = $"/api/projects/{project.Id}/boms/planned-outside";
        var rows = await client.GetFromJsonAsync<JsonElement>(path);
        var row = Assert.Single(rows.EnumerateArray());
        Assert.Equal(item.Id, row.GetProperty("bomItemId").GetGuid());
        var entry = Assert.Single(row.GetProperty("releases").EnumerateArray());
        Assert.Equal("丢失补订", entry.GetProperty("reason").GetString());
        Assert.Equal(2, entry.GetProperty("publishedQuantity").GetDecimal());
        Assert.Equal("RP-PO-1", entry.GetProperty("packageNumber").GetString());
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync($"/api/projects/{Guid.NewGuid()}/boms/planned-outside")).StatusCode);
        using var anonymous = factory.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync(path)).StatusCode);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SavingStandardBomReturnsTheSameAttachmentIndicatorsAsReload(bool summary)
    {
        using var scope = factory.Services.CreateScope();
        var services = scope.ServiceProvider;
        var repository = services.GetRequiredService<IPdmRepository>();
        var materials = services.GetRequiredService<IMaterialRepository>();
        var brand = "附件回填" + Guid.NewGuid().ToString("N")[..8];
        await services.GetRequiredService<IMaterialBrandRepository>().SaveAsync(new(Guid.NewGuid(), brand, true, 0, []), null, default);
        var material = await services.GetRequiredService<MaterialService>().CreateAsync(new(null, "保存附件回填", MaterialKind.Standard,
            MaterialSupplyMode.Purchase, "001", "FILE-" + Guid.NewGuid(), null, null, brand, null, null, null, CategoryCode: "0102"), "admin", UserRole.Administrator, default);
        var file = await materials.CreateMaterialAttachmentAsync(new(Guid.NewGuid(), material.Id, MaterialAttachmentKind.Document,
            "安装说明.pdf", Path.GetTempPath(), "attachment-display.pdf", 1, new string('A',64), "admin", DateTimeOffset.UtcNow), default);
        var project = await ApiTestAuthorization.CreateProjectAsync(repository, new("FILES-" + Guid.NewGuid().ToString("N"), "附件标记验收", "admin", "vault", "release"), "admin", default);
        var item = new BomItem(Guid.NewGuid(),project.Id,BomKind.Standard,1,material.MaterialCode,material.Name,1,"001",null,material.Specification,"W1",true)
            {Brand=brand,Source="Manual",Files=[]};
        await repository.ReplaceBomAsync(project.Id,BomKind.Standard,[item],default);
        var url=$"/api/projects/{project.Id}/boms/Standard"+(summary?"?summary=true":"?includeDraft=true");
        var initial=await client.GetFromJsonAsync<JsonElement>($"/api/projects/{project.Id}/boms/Standard?summary={summary.ToString().ToLowerInvariant()}");
        Assert.Equal(file.Id,Assert.Single(initial[0].GetProperty("files").EnumerateArray()).GetProperty("id").GetGuid());
        var values=new BomItemInput(1,material.MaterialCode,material.Name,2,"001",null,material.Specification,"W1",true,Brand:brand,Id:item.Id);
        var edits=summary?new[]{new BomSummaryEdit([item.Id],initial[0].GetProperty("summaryFingerprint").GetString()!,["quantity"],values)}:null;
        var response=await client.PutAsJsonAsync(url,new{editBase=await EditBaseAsync(repository, project.Id, BomKind.Standard),items=summary?Array.Empty<BomItemInput>():new[]{values},summaryRows=edits});
        Assert.True(response.IsSuccessStatusCode,await response.Content.ReadAsStringAsync());
        var saved=await response.Content.ReadFromJsonAsync<JsonElement>();
        var returned=saved.GetProperty("items")[0];
        Assert.Equal(file.Id,Assert.Single(returned.GetProperty("files").EnumerateArray()).GetProperty("id").GetGuid());
        Assert.Equal(2,returned.GetProperty("quantity").GetDecimal());
        var reloaded=await client.GetFromJsonAsync<JsonElement>($"/api/projects/{project.Id}/boms/Standard?summary={summary.ToString().ToLowerInvariant()}");
        Assert.Equal(returned.GetProperty("files").GetRawText(),reloaded[0].GetProperty("files").GetRawText());
    }

    private readonly PdmApiFactory factory;
    private readonly HttpClient client;
    public BomSummaryApiTests(PdmApiFactory factory)
    {
        this.factory = factory;
        client = factory.CreateClient();
        var token = new JwtSecurityToken("upton-pdm", "upton-pdm-clients",
            [new Claim(ClaimTypes.Name, "admin"), new Claim(ClaimTypes.Role, "Administrator")],
            expires: DateTime.UtcNow.AddMinutes(10), signingCredentials: new SigningCredentials(
                new SymmetricSecurityKey(Encoding.UTF8.GetBytes("development-only-pdm-signing-key-2026")), SecurityAlgorithms.HmacSha256));
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", new JwtSecurityTokenHandler().WriteToken(token));
    }

    [Theory]
    [InlineData(BomKind.Standard)]
    [InlineData(BomKind.Electrical)]
    public async Task NewSameMaterialStaysUnpublishedAndSeparateThroughSummarySave(BomKind kind)
    {
        using var scope = factory.Services.CreateScope();
        var services = scope.ServiceProvider;
        var repository = services.GetRequiredService<IPdmRepository>();
        var brand = "发布来源测试" + Guid.NewGuid().ToString("N")[..8];
        await services.GetRequiredService<IMaterialBrandRepository>().SaveAsync(new(Guid.NewGuid(), brand, true, 0, []), null, default);
        var material = await services.GetRequiredService<MaterialService>().CreateAsync(new(null, "同料号发布来源", kind == BomKind.Standard ? MaterialKind.Standard : MaterialKind.Electrical,
            MaterialSupplyMode.Purchase, "001", "MODEL-" + Guid.NewGuid(), null, null, brand, null, null, null,
            CategoryCode: kind == BomKind.Standard ? "0102" : "0101"), "admin", UserRole.Administrator, default);
        var project = await ApiTestAuthorization.CreateProjectAsync(repository, new("SOURCE-" + Guid.NewGuid().ToString("N"), "新增来源验收", "admin", "vault", "release"), "admin", default);
        var old = new BomItem(Guid.NewGuid(), project.Id, kind, 1, material.MaterialCode, material.Name, 1, "001", null, material.Specification, "W1", true) { Brand = brand, Source = "Manual" };
        var addedId = Guid.NewGuid();
        var added = old with { Id = addedId, ReleaseTrackingId = addedId, Sequence = 2, Quantity = 2 };
        await repository.ReplaceBomAsync(project.Id, kind, [old, added], default);
        var prefix = kind == BomKind.Standard ? "S" : "E";
        await repository.CreateReleasePackageAsync(new(Guid.NewGuid(), project.Id, "RP-SOURCE", ReleasePackageState.Published, null, "", "", [], DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, "")
            { Scope = kind == BomKind.Standard ? ReleaseScope.StandardFormal : ReleaseScope.ElectricalFormal,
                StandardBomRevision = "S-SOURCE-B07", ElectricalBomRevision = "E-SOURCE-B07",
                StandardBomSnapshot = kind == BomKind.Standard ? [old] : [], ElectricalBomSnapshot = kind == BomKind.Electrical ? [old] : [] }, default);
        var url = $"/api/projects/{project.Id}/boms/{kind}?summary=true";
        var initial = await client.GetFromJsonAsync<JsonElement>(url);
        Assert.Equal(2, initial.GetArrayLength());
        Assert.Equal($"{prefix}-SOURCE-V07", initial[0].GetProperty("displayRevision").GetString());
        Assert.Equal("未发布", initial[1].GetProperty("displayRevision").GetString());
        var group = initial[1];
        var edit = new BomSummaryEdit(group.GetProperty("summaryItemIds").EnumerateArray().Select(value => value.GetGuid()).ToArray(),
            group.GetProperty("summaryFingerprint").GetString()!, ["quantity"],
            new(2, material.MaterialCode, material.Name, 3, "001", null, material.Specification, "W1", true, Brand: brand));
        var response = await client.PutAsJsonAsync(url, new { editBase = await EditBaseAsync(repository, project.Id, kind), items = Array.Empty<BomItemInput>(), summaryRows = new[] { edit } });
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        var returned = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(2, returned.GetProperty("items").GetArrayLength());
        Assert.Equal("未发布", returned.GetProperty("items")[1].GetProperty("displayRevision").GetString());
        var reloaded = await client.GetFromJsonAsync<JsonElement>(url);
        Assert.Equal(1, reloaded[0].GetProperty("quantity").GetDecimal());
        Assert.Equal(3, reloaded[1].GetProperty("quantity").GetDecimal());
        Assert.Equal("未发布", reloaded[1].GetProperty("displayRevision").GetString());
    }

    [Theory]
    [InlineData(BomKind.Standard)]
    [InlineData(BomKind.Electrical)]
    public async Task InventoryReplacementMarker_SurvivesSaveReloadAndOlderClientSaves(BomKind kind)
    {
        using var scope = factory.Services.CreateScope();
        var repository = scope.ServiceProvider.GetRequiredService<IPdmRepository>();
        var materials = scope.ServiceProvider.GetRequiredService<IMaterialRepository>();
        var service = scope.ServiceProvider.GetRequiredService<MaterialService>();
        var project = await ApiTestAuthorization.CreateProjectAsync(repository, new CreateProjectCommand($"INV-{Guid.NewGuid():N}", "库存替换验收", "admin", "vault", "release"), "admin", default);
        var materialKind = kind == BomKind.Standard ? MaterialKind.Standard : MaterialKind.Electrical;
        async Task<PdmMaterial> AddStock()
        {
            var candidate = await service.CreateAsync(new(null, "库存物料", materialKind, MaterialSupplyMode.Purchase,
                "001", $"INV-{Guid.NewGuid():N}", null, null, "TEST", null, null, null, CategoryCode: kind == BomKind.Standard ? "0102" : "0101"), "admin", UserRole.Administrator, default);
            candidate = (await service.ApproveAsync(candidate.Id, candidate.RowVersion, "admin", UserRole.Administrator, default)).Material;
            return await materials.UpdateMaterialAsync(candidate with { U9SyncConfirmed = true, SyncStatus = MaterialSyncStatus.Succeeded }, candidate.RowVersion, default);
        }
        var material = await AddStock();
        var original = new BomItem(Guid.NewGuid(), project.Id, kind, 1, "ORIGINAL-001", "原物料", 2, "001", null, "OLD", "W1", true) { Remark = "业务备注" };
        await repository.ReplaceBomAsync(project.Id, kind, [original], default);
        var initial = await client.GetFromJsonAsync<JsonElement>($"/api/projects/{project.Id}/boms/{kind}?summary=true");
        var group = new { SummaryItemIds = initial[0].GetProperty("summaryItemIds").EnumerateArray().Select(value => value.GetGuid()).ToArray(),
            SummaryFingerprint = initial[0].GetProperty("summaryFingerprint").GetString()! };
        var values = new BomItemInput(1, material.MaterialCode, material.Name, 2, material.UnitCode, null, material.Specification, "W1", true,
            Remark: original.Remark, Brand: "TEST", InventoryReplacementMaterialCode: material.MaterialCode,
            InventoryReplacementOriginalMaterialCode: "CLIENT-SUPPLIED");
        var edit = new BomSummaryEdit(group.SummaryItemIds!, group.SummaryFingerprint!,
            ["drawingNumber", "name", "specification", "brand", "inventoryReplacementMaterialCode", "inventoryReplacementOriginalMaterialCode"], values);
        var saved = await client.PutAsJsonAsync($"/api/projects/{project.Id}/boms/{kind}?summary=true", new { editBase = await EditBaseAsync(repository, project.Id, kind), items = Array.Empty<BomItemInput>(), summaryRows = new[] { edit } });
        saved.EnsureSuccessStatusCode();
        var reloaded = await client.GetFromJsonAsync<JsonElement>($"/api/projects/{project.Id}/boms/{kind}?summary=true");
        Assert.Equal(material.MaterialCode, reloaded[0].GetProperty("inventoryReplacementMaterialCode").GetString());
        Assert.Equal(original.DrawingNumber, reloaded[0].GetProperty("inventoryReplacementOriginalMaterialCode").GetString());
        Assert.Equal(original.Remark, reloaded[0].GetProperty("remark").GetString());
        var olderClient = await client.PutAsJsonAsync($"/api/projects/{project.Id}/boms/{kind}", new { editBase = await EditBaseAsync(repository, project.Id, kind), items = new[] { values with { Id = original.Id,
            InventoryReplacementMaterialCode = null, InventoryReplacementOriginalMaterialCode = null } } });
        olderClient.EnsureSuccessStatusCode();
        var retained = Assert.Single(await repository.GetBomAsync(project.Id, kind, default));
        Assert.Equal(material.MaterialCode, retained.InventoryReplacementMaterialCode);
        Assert.Equal(original.DrawingNumber, retained.InventoryReplacementOriginalMaterialCode);
        var replacement = await AddStock();
        var second = values with { Id = original.Id, DrawingNumber = replacement.MaterialCode, Specification = replacement.Specification,
            InventoryReplacementMaterialCode = replacement.MaterialCode };
        var secondSave = await client.PutAsJsonAsync($"/api/projects/{project.Id}/boms/{kind}", new { editBase = await EditBaseAsync(repository, project.Id, kind), items = new[] { second } });
        secondSave.EnsureSuccessStatusCode();
        var replaced = Assert.Single(await repository.GetBomAsync(project.Id, kind, default));
        Assert.Equal(replacement.MaterialCode, replaced.InventoryReplacementMaterialCode);
        Assert.Equal(original.DrawingNumber, replaced.InventoryReplacementOriginalMaterialCode);
        var cleared = await client.PutAsJsonAsync($"/api/projects/{project.Id}/boms/{kind}", new { editBase = await EditBaseAsync(repository, project.Id, kind), items = new[] { values with { Id = original.Id, DrawingNumber = "", InventoryReplacementMaterialCode = null } } });
        cleared.EnsureSuccessStatusCode();
        var clearedItem = Assert.Single(await repository.GetBomAsync(project.Id, kind, default));
        Assert.Null(clearedItem.InventoryReplacementMaterialCode);
        Assert.Null(clearedItem.InventoryReplacementOriginalMaterialCode);
        Assert.Equal(original.Remark, clearedItem.Remark);

        var stagedCode = new string('A', 255);
        var staged = await client.PutAsJsonAsync($"/api/projects/{project.Id}/boms/{kind}",
            new { editBase = await EditBaseAsync(repository, project.Id, kind), items = new[] { values with { Id = original.Id, InventoryReplacementOriginalMaterialCode = stagedCode } } });
        staged.EnsureSuccessStatusCode();
        Assert.Equal(stagedCode, Assert.Single(await repository.GetBomAsync(project.Id, kind, default)).InventoryReplacementOriginalMaterialCode);
    }

    [Fact]
    public async Task SummaryQuantitySaveRetainsDistinctOriginalMaterialCodes()
    {
        using var scope = factory.Services.CreateScope();
        var repository = scope.ServiceProvider.GetRequiredService<IPdmRepository>();
        var project = await ApiTestAuthorization.CreateProjectAsync(repository, new($"INV-QTY-{Guid.NewGuid():N}", "库存汇总验收", "admin", "vault", "release"), "admin", default);
        var service = scope.ServiceProvider.GetRequiredService<MaterialService>();
        var stock = await service.CreateAsync(new(null, "汇总库存料", MaterialKind.Standard, MaterialSupplyMode.Purchase, "001", $"INV-QTY-{Guid.NewGuid():N}",
            null, null, "TEST", null, null, null, CategoryCode: "0102"), "admin", UserRole.Administrator, default);
        var first = new BomItem(Guid.NewGuid(), project.Id, BomKind.Standard, 1, stock.MaterialCode, stock.Name, 2, "001", null, stock.Specification, "W1", true)
        {
            Brand = "TEST", Remark = "业务备注", InventoryReplacementMaterialCode = stock.MaterialCode, InventoryReplacementOriginalMaterialCode = "ORIGINAL-A"
        };
        var second = first with { Id = Guid.NewGuid(), Sequence = 2, Quantity = 3, InventoryReplacementOriginalMaterialCode = "ORIGINAL-B" };
        await repository.ReplaceBomAsync(project.Id, BomKind.Standard, [first, second], default);
        var url = $"/api/projects/{project.Id}/boms/Standard?summary=true";
        var initial = Assert.Single((await client.GetFromJsonAsync<JsonElement>(url)).EnumerateArray());
        Assert.Equal(5, initial.GetProperty("quantity").GetDecimal());
        Assert.Equal(new[] { "ORIGINAL-A", "ORIGINAL-B" }, initial.GetProperty("inventoryReplacementOriginalMaterialCodes").EnumerateArray().Select(x => x.GetString()));
        var edit = new BomSummaryEdit(initial.GetProperty("summaryItemIds").EnumerateArray().Select(x => x.GetGuid()).ToArray(), initial.GetProperty("summaryFingerprint").GetString()!, ["quantity"],
            new(1, first.DrawingNumber, first.Name, 6, first.Unit, null, first.Specification, first.Revision, true));
        var response = await client.PutAsJsonAsync(url, new { editBase = await EditBaseAsync(repository, project.Id, BomKind.Standard), items = Array.Empty<BomItemInput>(), summaryRows = new[] { edit } });
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        var saved = Assert.Single(await repository.GetBomAsync(project.Id, BomKind.Standard, default));
        Assert.Equal(6, saved.Quantity);
        Assert.Equal(new[] { "ORIGINAL-A", "ORIGINAL-B" }, saved.InventoryReplacementOriginalMaterialCodes);
        Assert.Equal(first.Remark, saved.Remark);
        var reloaded = Assert.Single((await client.GetFromJsonAsync<JsonElement>(url)).EnumerateArray());
        Assert.Equal(new[] { "ORIGINAL-A", "ORIGINAL-B" }, reloaded.GetProperty("inventoryReplacementOriginalMaterialCodes").EnumerateArray().Select(x => x.GetString()));
    }

    [Fact]
    public async Task SummaryMaterialResolution_FillsEveryInstanceBeforeRelease()
    {
        using var scope = factory.Services.CreateScope();
        var repository = scope.ServiceProvider.GetRequiredService<IPdmRepository>();
        var materials = scope.ServiceProvider.GetRequiredService<IMaterialRepository>();
        var service = scope.ServiceProvider.GetRequiredService<MaterialService>();
        var workflow = new PdmWorkflowService(repository, scope.ServiceProvider.GetRequiredService<IFileStorage>(),
            new DraftPublisher(), TimeProvider.System, materialRepository: materials);
        var project = (await repository.FindProjectAsync(Guid.Parse("11111111-1111-1111-1111-111111111111"), default))!;
        var sourceId = (await repository.ListDocumentRelationsAsync(project.Id, default)).First().ModelDocumentId;
        var model = $"GROUP-{Guid.NewGuid():N}";
        var material = await service.CreateAsync(new(null, "汇总标准件", MaterialKind.Standard, MaterialSupplyMode.Purchase,
            "001", model, null, null, "TEST", null, null, null, CategoryCode: "0102"), "admin", UserRole.Administrator, default);
        material = (await service.ApproveAsync(material.Id, material.RowVersion, "admin", UserRole.Administrator, default)).Material;
        material = await materials.UpdateMaterialAsync(material with { U9SyncConfirmed = true, SyncStatus = MaterialSyncStatus.Succeeded }, material.RowVersion, default);
        var items = Enumerable.Range(0, 4).Select(index => new BomItem(Guid.NewGuid(), project.Id, BomKind.Standard,
            index + 1, index == 0 ? material.MaterialCode : "", "汇总标准件", 1, "001", null, model, "W1", true)
            { SourceDocumentId = sourceId, SourceInstancePath = $"ROOT/{index}", Brand = "TEST" }).ToArray();
        await repository.ReplaceBomAsync(project.Id, BomKind.Standard, items, default);
        var group = Assert.Single(BomSummaryProjection.Group(items));
        var blocked = await Assert.ThrowsAsync<PdmRuleException>(() => workflow.CreateScopedReleasePackageAsync(
            project.Id, null, "", "", "首次发布", "未指定", null, ReleaseScope.StandardLongLead, items.Select(item => item.Id).ToArray(), "admin", UserRole.Administrator, default));
        Assert.Contains("BOM实例尚未填写正式料号", blocked.Message);
        const string resolve = "/api/material-code/resolve";
        var previews = await Task.WhenAll(
            client.PostAsJsonAsync(resolve, new { projectId = project.Id, bomItemIds = group.SummaryItemIds }),
            client.PostAsJsonAsync(resolve, new { projectId = project.Id, bomItemIds = group.SummaryItemIds, applyMatches = false }));
        foreach (var preview in previews)
        {
            preview.EnsureSuccessStatusCode();
            var results = await preview.Content.ReadFromJsonAsync<JsonElement[]>();
            Assert.Equal(3, results!.Count(result => result.GetProperty("status").GetString() == "Matched"));
        }
        var afterPreview = await repository.GetBomAsync(project.Id, BomKind.Standard, default);
        Assert.Equal(group.SummaryFingerprint, Assert.Single(BomSummaryProjection.Group(afterPreview)).SummaryFingerprint);
        foreach (var item in items.Skip(1))
            Assert.Null(await materials.FindMaterialBySourceBomItemAsync(item.Id, default));
        Assert.DoesNotContain(await repository.ListCadPropertyWritebacksAsync(project.Id, default),
            writeback => group.SummaryItemIds!.Contains(writeback.BomItemId));

        var response = await client.PostAsJsonAsync(resolve, new { projectId = project.Id, bomItemIds = group.SummaryItemIds, applyMatches = true });
        response.EnsureSuccessStatusCode();
        var saved = await repository.GetBomAsync(project.Id, BomKind.Standard, default);
        Assert.Equal(4, saved.Count);
        Assert.All(saved, item => Assert.Equal(material.MaterialCode, item.DrawingNumber));
        Assert.Equal(items.Sum(item => item.Quantity), saved.Sum(item => item.Quantity));
        var settings = await repository.GetSystemSettingsAsync(default);
        if (await repository.FindUserAsync("admin", default) is null)
            await repository.CreateUserAsync(new UserAccount(Guid.NewGuid(), "admin", "测试管理员", "unused", UserRole.Administrator, true), default);
        await repository.UpdateSystemSettingsAsync(settings with { ApprovalWorkflows = settings.ApprovalWorkflows with {
            Standard = settings.ApprovalWorkflows.Standard! with { Steps = [new(ApprovalStage.MechanicalEngineer, "测试自检", ApprovalAssigneeSource.Submitter)] }
        } }, default);
        try
        {
            var package = await workflow.CreateScopedReleasePackageAsync(project.Id, null, "", "", "首次发布", "未指定", null,
                ReleaseScope.StandardLongLead, items.Select(item => item.Id).ToArray(), "admin", UserRole.Administrator, default);
            Assert.Equal(4, package.StandardBomSnapshot.Count);
            Assert.All(package.StandardBomSnapshot, item => Assert.Equal(material.MaterialCode, item.DrawingNumber));
        }
        finally { await repository.UpdateSystemSettingsAsync(settings, default); }
    }

    private sealed class DraftPublisher : IReleasePackagePublisher
    {
        public Task PrepareAsync(ReleasePackage package, Project project, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task DiscardDraftAsync(ReleasePackage package, Project project, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task ValidateAsync(ReleasePackage package, Project project, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task<ReleasePublication> PublishAsync(ReleasePackage package, Project project,
            IReadOnlyList<ReleasePreviewSource> sources, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    [Fact]
    public async Task UnsavedStandardRows_CheckUnknownCodesWithoutCreatingBomRows()
    {
        using var scope = factory.Services.CreateScope();
        var repository = scope.ServiceProvider.GetRequiredService<IPdmRepository>();
        var project = await ApiTestAuthorization.CreateProjectAsync(repository, new CreateProjectCommand($"CHECK-{Guid.NewGuid():N}", "未保存料号核对", "admin", "vault", "release"), "admin", default);
        var inputs = new[] { "01030000968", "01030000666" }.Select((code, index) =>
            new BomItemInput(index + 1, code, $"测试{index + 1}", 1, "001", null, "MODEL", "W1", false, Id: Guid.NewGuid())).ToArray();
        var response = await client.PostAsJsonAsync("/api/material-code/validate", new { projectId = project.Id, items = inputs });
        response.EnsureSuccessStatusCode();
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(2, json.RootElement.GetArrayLength());
        for (var index = 0; index < 2; index++)
        {
            Assert.Equal(inputs[index].Id, json.RootElement[index].GetProperty("bomItemId").GetGuid());
            Assert.Equal("CodeNotFound", json.RootElement[index].GetProperty("status").GetString());
        }
        Assert.Empty(await repository.GetBomAsync(project.Id, BomKind.Standard, default));
    }

    [Fact]
    public async Task ManualStandardCode_RejectsUnknownCodeBeforeSavingAndAllowsUncodedDraft()
    {
        using var scope = factory.Services.CreateScope();
        var repository = scope.ServiceProvider.GetRequiredService<IPdmRepository>();
        var project = await ApiTestAuthorization.CreateProjectAsync(repository, new CreateProjectCommand($"MANUAL-{Guid.NewGuid():N}", "人工料号验证", "admin", "vault", "release"), "admin", default);
        var input = new BomItemInput(1, $"ABSENT-{Guid.NewGuid():N}", "手动新增物料", 1, "001", null, "MODEL", "W1", true, Brand: "TEST");
        var rejected = await client.PutAsJsonAsync($"/api/projects/{project.Id}/boms/Standard", new { editBase = await EditBaseAsync(repository, project.Id, BomKind.Standard), items = new[] { input } });
        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        Assert.Contains("料号不存在于料品主档", await rejected.Content.ReadAsStringAsync());
        Assert.Empty(await repository.GetBomAsync(project.Id, BomKind.Standard, default));
        var saved = await client.PutAsJsonAsync($"/api/projects/{project.Id}/boms/Standard", new { editBase = await EditBaseAsync(repository, project.Id, BomKind.Standard), items = new[] { input with { DrawingNumber = "" } } });
        saved.EnsureSuccessStatusCode();
        var original = Assert.Single(await repository.GetBomAsync(project.Id, BomKind.Standard, default));
        rejected = await client.PutAsJsonAsync($"/api/projects/{project.Id}/boms/Standard", new { editBase = await EditBaseAsync(repository, project.Id, BomKind.Standard), items = new[] { input with { Id = original.Id } } });
        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        Assert.Equal("", Assert.Single(await repository.GetBomAsync(project.Id, BomKind.Standard, default)).DrawingNumber);
    }

    [Fact]
    public async Task SummaryReadAndSave_Transfer31RowsAndRetain3100Instances()
    {
        using var scope = factory.Services.CreateScope();
        var repository = scope.ServiceProvider.GetRequiredService<IPdmRepository>();
        var project = (await repository.ListProjectsAsync(default)).First();
        var items = Enumerable.Range(0, 3100).Select(index => new BomItem(Guid.NewGuid(), project.Id, BomKind.Electrical,
            index + 1, $"SUMMARY-{index % 31}", "测试物料", 1, "001", null, "MODEL", "W1", true)
            { SourceInstancePath = $"ROOT/{index}" }).ToArray();
        await repository.ReplaceBomAsync(project.Id, BomKind.Electrical, items, default);
        using var response = JsonDocument.Parse(await client.GetStringAsync($"/api/projects/{project.Id}/boms/Electrical?summary=true"));
        Assert.Equal(31, response.RootElement.GetArrayLength());
        var group = response.RootElement[0];
        Assert.Equal(100, group.GetProperty("summaryItemIds").GetArrayLength());
        var ids = group.GetProperty("summaryItemIds").EnumerateArray().Select(id => id.GetGuid()).ToArray();
        var values = new BomItemInput(1, group.GetProperty("drawingNumber").GetString()!, "测试物料", 100, "001", null, "UPDATED", "W1", true);
        var edit = new BomSummaryEdit(ids, group.GetProperty("summaryFingerprint").GetString()!, ["specification"], values);
        var savedResponse = await client.PutAsJsonAsync($"/api/projects/{project.Id}/boms/Electrical?summary=true", new { items = Array.Empty<BomItemInput>(), summaryRows = new[] { edit } });
        savedResponse.EnsureSuccessStatusCode();
        using var saved = JsonDocument.Parse(await savedResponse.Content.ReadAsStringAsync());
        Assert.Equal(31, saved.RootElement.GetProperty("items").GetArrayLength());
        var instances = await repository.GetBomAsync(project.Id, BomKind.Electrical, default);
        Assert.Equal(3100, instances.Count);
        Assert.Equal(3100, instances.Sum(item => item.Quantity));
        var originals = items.ToDictionary(item => item.Id);
        Assert.All(instances, item => {
            Assert.Equal(originals[item.Id].SourceInstancePath, item.SourceInstancePath);
            Assert.Equal(ids.Contains(item.Id) ? "UPDATED" : "MODEL", item.Specification);
        });
        var staleResponse = await client.PutAsJsonAsync($"/api/projects/{project.Id}/boms/Electrical?summary=true", new { items = Array.Empty<BomItemInput>(), summaryRows = new[] { edit } });
        Assert.Equal(HttpStatusCode.Conflict, staleResponse.StatusCode);
    }
}
