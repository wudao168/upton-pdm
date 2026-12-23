using System.IdentityModel.Tokens.Jwt;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.IdentityModel.Tokens;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Api.Tests;

public sealed class StandardLibraryImportApiTests
{
    private static string Token(string name, string role) => new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken("upton-pdm", "upton-pdm-clients",
        [new(ClaimTypes.Name, name), new(ClaimTypes.Role, role)], expires: DateTime.UtcNow.AddMinutes(10),
        signingCredentials: new(new SymmetricSecurityKey(Encoding.UTF8.GetBytes("development-only-pdm-signing-key-2026")), SecurityAlgorithms.HmacSha256)));

    [Fact]
    public async Task CategoryReorderKeepsReservedAndOtherLevelsAndRejectsStaleVersions()
    {
        using var factory = new PdmApiFactory();
        using var client = factory.CreateClient();
        const string categories = "/api/standard-library/categories";
        client.DefaultRequestHeaders.Authorization = new("Bearer", Token("admin", "Administrator"));
        var first = await Create("排序测试甲", null, 1);
        var second = await Create("排序测试乙", null, 2);
        var child = await Create("排序测试子项", first.Id, 17);
        var initial = await Read();
        var reserved = Assert.Single(initial, StandardLibraryDefaults.IsUncategorized);
        var requested = new[] { second, first }.Concat(initial.Where(item => item.ParentId is null && item.Id != reserved.Id && item.Id != first.Id && item.Id != second.Id))
            .Select(item => new StandardLibraryCategoryOrder(item.Id, item.RowVersion)).ToArray();

        using var moved = await Update(requested);
        Assert.Equal(HttpStatusCode.NoContent, moved.StatusCode);
        var after = await Read();
        Assert.Equal(reserved, Assert.Single(after, StandardLibraryDefaults.IsUncategorized));
        Assert.Equal(child, Assert.Single(after, item => item.Id == child.Id));
        Assert.Equal(requested.Select(item => item.Id), after.Where(item => item.ParentId is null && item.Id != reserved.Id).Select(item => item.Id));
        Assert.Equal(first.RowVersion + 1, Assert.Single(after, item => item.Id == first.Id).RowVersion);

        using var stale = await Update(requested.Reverse().ToArray());
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        var current = after.Where(item => item.ParentId is null && item.Id != reserved.Id).Select(item => new StandardLibraryCategoryOrder(item.Id, item.RowVersion)).ToArray();
        var invalid = current.ToArray();
        invalid[^1] = new(reserved.Id, reserved.RowVersion);
        using var blocked = await Update(invalid);
        Assert.Equal(HttpStatusCode.Conflict, blocked.StatusCode);
        Assert.Equal(after, await Read());

        client.DefaultRequestHeaders.Authorization = new("Bearer", Token("engineer", "Engineer"));
        using var denied = await Update(current);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);

        async Task<StandardLibraryCategory[]> Read() => (await client.GetFromJsonAsync<StandardLibraryCategory[]>(categories + "?includeInactive=true"))!;
        Task<HttpResponseMessage> Update(StandardLibraryCategoryOrder[] order) => client.PutAsJsonAsync(categories + "/reorder", new { parentId = (Guid?)null, order });
        async Task<StandardLibraryCategory> Create(string name, Guid? parentId, int sortOrder)
        {
            using var created = await client.PostAsJsonAsync(categories, new { name, parentId, sortOrder, isActive = true });
            created.EnsureSuccessStatusCode();
            return (await created.Content.ReadFromJsonAsync<StandardLibraryCategory>())!;
        }
    }

    [Fact]
    public async Task ImportExcelAndErpCodesWorksThroughAuthorizedApiWithoutErpWrites()
    {
        using var root = new PdmApiFactory();
        var erp = new ReadOnlyErp();
        using var factory = root.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        { services.RemoveAll<IU9OpenApiClient>(); services.AddSingleton<IU9OpenApiClient>(erp); }));
        using var client = factory.CreateClient();
        var materials = factory.Services.GetRequiredService<IMaterialRepository>();
        var configuration = await materials.GetIntegrationConfigurationAsync(default);
        await materials.SaveIntegrationConfigurationAsync(configuration with { ClientSecretCiphertext = factory.Services.GetRequiredService<IU9SecretProtector>().Protect("test"), ItemQueryPath = U9MaterialContract.QueryPath, WriteEnabled = false }, default);
        client.DefaultRequestHeaders.Authorization = new("Bearer", Token("admin", "Administrator"));
        var categories = (await client.GetFromJsonAsync<StandardLibraryCategory[]>("/api/standard-library/categories"))!;
        var uncategorized = Assert.Single(categories, StandardLibraryDefaults.IsUncategorized);
        using var workbook = new MemoryStream();
        using (var archive = new ZipArchive(workbook, ZipArchiveMode.Create, true))
        {
            using var writer = new StreamWriter(archive.CreateEntry("xl/worksheets/sheet1.xml").Open());
            writer.Write("<worksheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\"><sheetData><row><c r=\"A1\" t=\"inlineStr\"><is><t>料号</t></is></c></row><row><c r=\"A2\" t=\"inlineStr\"><is><t>01020000001</t></is></c></row></sheetData></worksheet>");
        }
        using var form = new MultipartFormDataContent(); form.Add(new ByteArrayContent(workbook.ToArray()), "file", "料号.xlsx");
        var parsed = await client.PostAsync("/api/standard-library/imports/parse", form); parsed.EnsureSuccessStatusCode();
        Assert.Contains("01020000001", await parsed.Content.ReadAsStringAsync());
        var response = await client.PostAsJsonAsync("/api/standard-library/imports", new { materialCodes = new[] { "01020000001", "01020000001", "missing" } }); response.EnsureSuccessStatusCode();
        var result = (await response.Content.ReadFromJsonAsync<StandardLibraryImportResult>())!;
        Assert.Equal(1, result.ImportedCount); Assert.Equal(1, result.FailedCount);
        var page = await client.GetFromJsonAsync<JsonElement>($"/api/standard-library/materials?categoryId={uncategorized.Id}");
        Assert.Equal("ERP测试物料", page.GetProperty("items")[0].GetProperty("material").GetProperty("name").GetString());
        Assert.Equal(HttpStatusCode.BadRequest, (await client.DeleteAsync($"/api/standard-library/categories/{uncategorized.Id}?expectedRowVersion=1")).StatusCode);
        client.DefaultRequestHeaders.Authorization = new("Bearer", Token("engineer", "Engineer"));
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync("/api/standard-library/imports", new { materialCodes = new[] { "01020000001" } })).StatusCode);
        Assert.Equal(0, erp.Writes);
    }
    [Fact]
    public async Task CategoryIconPersistsAndFollowsExistingMaintenancePermission()
    {
        using var factory = new PdmApiFactory();
        using var client = factory.CreateClient();
        const string categoriesPath = "/api/standard-library/categories";
        client.DefaultRequestHeaders.Authorization = new("Bearer", Token("admin", "Administrator"));

        var catalog = (await client.GetFromJsonAsync<StandardLibraryCategory[]>(categoriesPath))!;
        Assert.Null(Assert.Single(catalog, StandardLibraryDefaults.IsUncategorized).IconKey);

        var name = $"图标验收分类-{Guid.NewGuid():N}";
        var create = await client.PostAsJsonAsync(categoriesPath, new { name, sortOrder = 10, isActive = true, iconKey = "wrench" });
        create.EnsureSuccessStatusCode();
        var created = (await create.Content.ReadFromJsonAsync<StandardLibraryCategory>())!;
        Assert.Equal("wrench", created.IconKey);
        var categoryPath = $"{categoriesPath}/{created.Id}";

        var move = await client.PutAsJsonAsync(categoryPath, new { name, sortOrder = 20, isActive = true, expectedRowVersion = created.RowVersion });
        move.EnsureSuccessStatusCode();
        var moved = (await move.Content.ReadFromJsonAsync<StandardLibraryCategory>())!;
        Assert.Equal(20, moved.SortOrder);
        Assert.Equal("wrench", moved.IconKey);

        var stale = await client.PutAsJsonAsync(categoryPath, new { name, sortOrder = 20, isActive = true, expectedRowVersion = created.RowVersion, iconKey = "tag" });
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        var invalid = await client.PutAsJsonAsync(categoryPath, new { name, sortOrder = 20, isActive = true, expectedRowVersion = moved.RowVersion, iconKey = "自定义图标" });
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        Assert.Contains("标准分类图标样式无效", await invalid.Content.ReadAsStringAsync());

        var save = await client.PutAsJsonAsync(categoryPath, new { name, sortOrder = 20, isActive = true, expectedRowVersion = moved.RowVersion, iconKey = "tag" });
        save.EnsureSuccessStatusCode();
        var saved = (await save.Content.ReadFromJsonAsync<StandardLibraryCategory>())!;
        Assert.Equal("tag", saved.IconKey);

        client.DefaultRequestHeaders.Authorization = new("Bearer", Token("engineer", "Engineer"));
        var categories = (await client.GetFromJsonAsync<StandardLibraryCategory[]>(categoriesPath))!;
        Assert.Equal("tag", Assert.Single(categories, item => item.Id == created.Id).IconKey);
        var denied = await client.PutAsJsonAsync(categoryPath, new { name, sortOrder = 20, isActive = true, expectedRowVersion = saved.RowVersion, iconKey = "wrench" });
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
    }

    [Fact]
    public async Task CategoryVisibilityHidesBranchesAndPreservesStandardLibraryMembership()
    {
        using var factory = new PdmApiFactory();
        using var admin = factory.CreateClient();
        using var viewer = factory.CreateClient();
        admin.DefaultRequestHeaders.Authorization = new("Bearer", Token("admin", "Administrator"));
        viewer.DefaultRequestHeaders.Authorization = new("Bearer", Token("engineer", "Engineer"));
        const string categoriesPath = "/api/standard-library/categories";
        var categories = factory.Services.GetRequiredService<IStandardLibraryRepository>();
        var materials = factory.Services.GetRequiredService<IMaterialRepository>();
        var now = DateTimeOffset.UtcNow;
        var parent = await categories.CreateCategoryAsync(new(Guid.NewGuid(), "待隐藏父分类", null, 10, false, "admin", now, "admin", now, 1), default);
        var child = await categories.CreateCategoryAsync(new(Guid.NewGuid(), "保留收录关系的子分类", parent.Id, 10, true, "admin", now, "admin", now, 1), default);
        var code = $"QA{Guid.NewGuid():N}"[..14];
        var material = await materials.CreateMaterialAsync(new(
            Guid.NewGuid(), code, "分类隐藏验收料品", MaterialKind.Electrical, MaterialSupplyMode.Purchase,
            "001", "M18", null, null, "TEST", null, null, null, null, MaterialApprovalStatus.Approved,
            "admin", now, "0101", $"u9-{code}", code, MaterialSyncStatus.Succeeded, "admin", now, "admin", now, 1,
            "0101", U9SyncConfirmed: true), (await materials.FindCategoryAsync("0101", default))!, default);
        await categories.AddMembershipsAsync([new(child.Id, material.Id, "admin", now)], default);

        using var denied = await ChangeVisibility(viewer, parent, true);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        using var hide = await ChangeVisibility(admin, parent, true);
        hide.EnsureSuccessStatusCode();
        var hiddenParent = (await hide.Content.ReadFromJsonAsync<StandardLibraryCategory>())!;
        Assert.True(hiddenParent.IsHidden);
        Assert.False(hiddenParent.IsActive);
        using var stale = await ChangeVisibility(admin, parent, false);
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        using var rename = await admin.PutAsJsonAsync($"{categoriesPath}/{parent.Id}", new
        {
            name = "隐藏期间更新名称", parent.SortOrder, parent.IsActive, expectedRowVersion = hiddenParent.RowVersion
        });
        rename.EnsureSuccessStatusCode();
        hiddenParent = (await rename.Content.ReadFromJsonAsync<StandardLibraryCategory>())!;
        Assert.True(hiddenParent.IsHidden);

        var visibleCatalog = (await viewer.GetFromJsonAsync<StandardLibraryCategory[]>(categoriesPath))!;
        Assert.DoesNotContain(visibleCatalog, category => category.Id == parent.Id);
        var hiddenChild = Assert.Single(visibleCatalog, category => category.Id == child.Id);
        Assert.True(hiddenChild.IsHiddenInNavigation);
        Assert.False(hiddenChild.IsHidden);
        var found = await viewer.GetFromJsonAsync<JsonElement>($"/api/standard-library/materials?query={code}");
        var row = Assert.Single(found.GetProperty("items").EnumerateArray());
        Assert.Equal(child.Id, Assert.Single(row.GetProperty("categories").EnumerateArray()).GetProperty("id").GetGuid());

        using var childHide = await ChangeVisibility(admin, child, true);
        childHide.EnsureSuccessStatusCode();
        using var restore = await ChangeVisibility(admin, hiddenParent, false);
        restore.EnsureSuccessStatusCode();
        var restoredCatalog = (await admin.GetFromJsonAsync<StandardLibraryCategory[]>(categoriesPath + "?includeInactive=true"))!;
        Assert.False(Assert.Single(restoredCatalog, category => category.Id == parent.Id).IsHiddenInNavigation);
        var explicitlyHiddenChild = Assert.Single(restoredCatalog, category => category.Id == child.Id);
        Assert.True(explicitlyHiddenChild.IsHiddenInNavigation);
        using var restoreChild = await ChangeVisibility(admin, explicitlyHiddenChild, false);
        restoreChild.EnsureSuccessStatusCode();
        var restoredChildCatalog = (await viewer.GetFromJsonAsync<StandardLibraryCategory[]>(categoriesPath))!;
        Assert.False(Assert.Single(restoredChildCatalog, category => category.Id == child.Id).IsHiddenInNavigation);
        Assert.Contains(await categories.ListMembershipsAsync(default), link => link.CategoryId == child.Id && link.MaterialId == material.Id);

        Task<HttpResponseMessage> ChangeVisibility(HttpClient client, StandardLibraryCategory category, bool hidden) =>
            client.PutAsJsonAsync($"{categoriesPath}/{category.Id}", new
            {
                category.Name, category.ParentId, category.SortOrder, category.IsActive,
                isHidden = hidden, expectedRowVersion = category.RowVersion
            });
    }

    [Fact]
    public async Task SpreadsheetPreviewsAndSavesSevenFieldsWithoutChangingErpMaster()
    {
        using var root = new PdmApiFactory();
        var erp = new ReadOnlyErp();
        using var factory = root.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.RemoveAll<IU9OpenApiClient>();
            services.AddSingleton<IU9OpenApiClient>(erp);
        }));
        using var client = factory.CreateClient();
        const string route = "/api/standard-library/imports/excel";
        var materials = factory.Services.GetRequiredService<IMaterialRepository>();
        var configuration = await materials.GetIntegrationConfigurationAsync(default);
        await materials.SaveIntegrationConfigurationAsync(configuration with
        {
            ClientSecretCiphertext = factory.Services.GetRequiredService<IU9SecretProtector>().Protect("test"),
            ItemQueryPath = U9MaterialContract.QueryPath, WriteEnabled = false
        }, default);
        client.DefaultRequestHeaders.Authorization = new("Bearer", Token("admin", "Administrator"));

        var template = await client.GetAsync(route + "/template");
        template.EnsureSuccessStatusCode();
        Assert.Matches(@"标准物料导入模板_\d{4}-\d{2}-\d{2}\.xlsx", template.Content.Headers.ContentDisposition!.FileNameStar);
        var bytes = await template.Content.ReadAsByteArrayAsync();
        var categories = factory.Services.GetRequiredService<IStandardLibraryRepository>();
        var at = DateTimeOffset.UtcNow;
        var parent = await categories.CreateCategoryAsync(new(Guid.NewGuid(), "一级", null, 0, true, "admin", at, "admin", at, 1), default);
        var child = await categories.CreateCategoryAsync(new(Guid.NewGuid(), "二级", parent.Id, 0, true, "admin", at, "admin", at, 1), default);

        async Task<StandardLibrarySpreadsheetPreview> Preview(params string[][] values)
        {
            using var form = new MultipartFormDataContent();
            form.Add(new ByteArrayContent(WithSheetRows(bytes, values)), "file", "标准物料.xlsx");
            var response = await client.PostAsync(route + "/preview", form);
            response.EnsureSuccessStatusCode();
            return (await response.Content.ReadFromJsonAsync<StandardLibrarySpreadsheetPreview>())!;
        }

        var pending = await Preview(
            ["一级/二级", "ERP测试物料", "01020000001", "型号", "品牌", "库内备注", "优先选用"],
            ["未知分类", "", "0002", "", "", "", ""]);
        Assert.Equal(["New", "Failed"], pending.Rows.Select(row => row.Status));
        Assert.Null(await materials.FindMaterialByCodeAsync("01020000001", default));

        var commitRoute = $"{route}/{pending.Id}/commit";
        client.DefaultRequestHeaders.Authorization = new("Bearer", Token("engineer", "Engineer"));
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(route + "/template")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsync(commitRoute, null)).StatusCode);
        client.DefaultRequestHeaders.Authorization = new("Bearer", Token("admin", "Administrator"));
        var commit = await client.PostAsync(commitRoute, null);
        commit.EnsureSuccessStatusCode();
        Assert.Equal(["Saved", "Failed"], (await commit.Content.ReadFromJsonAsync<StandardLibrarySpreadsheetResultRow[]>())!.Select(row => row.Status));
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsync(commitRoute, null)).StatusCode);

        var master = (await materials.FindMaterialByCodeAsync("01020000001", default))!;
        Assert.Equal("优先选用", master.SelectionAdvice);
        Assert.NotEqual("库内备注", master.Remark);
        var page = await client.GetFromJsonAsync<JsonElement>($"/api/standard-library/materials?categoryId={child.Id}");
        Assert.Equal("库内备注", page.GetProperty("items")[0].GetProperty("libraryRemark").GetString());
        Assert.Equal("Failed", Assert.Single((await Preview(["", "错误名称", "01020000001", "", "", "", ""])).Rows).Status);
        var duplicate = await Preview(["", "", "01020000001", "", "", "", ""], ["", "", "01020000001", "", "", "", ""]);
        Assert.All(duplicate.Rows, row => Assert.Equal("Failed", row.Status));

        var update = await Preview(["", "", "01020000001", "", "", "新备注", ""]);
        Assert.Equal("Update", Assert.Single(update.Rows).Status);
        var committed = await client.PostAsync($"{route}/{update.Id}/commit", null);
        committed.EnsureSuccessStatusCode();
        var updated = await materials.FindMaterialByCodeAsync(master.MaterialCode, default);
        Assert.Equal("优先选用", updated!.SelectionAdvice);
        Assert.Equal("新备注", Assert.Single(await categories.ListMaterialNotesAsync([master.Id], default)).Value);
        Assert.Contains(await categories.ListMembershipsAsync(default), item => item.MaterialId == master.Id && item.CategoryId == child.Id);
        Assert.Equal(0, erp.Writes);
    }

    [Fact]
    public async Task FullSpreadsheetBatchReusesErpLookupWhenSaving()
    {
        using var root = new PdmApiFactory();
        var codes = Enumerable.Range(1, StandardLibrarySpreadsheetRules.MaxRows).Select(index => $"0102{index:0000000}").ToArray();
        var erp = new ReadOnlyErp { Items = codes.Select(code => new U9ItemReference(code, code, "测试料品", "型号", "0102", "机械外购件", "001", 9, "品牌")).ToArray() };
        using var factory = root.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.RemoveAll<IU9OpenApiClient>();
            services.AddSingleton<IU9OpenApiClient>(erp);
        }));
        using var client = factory.CreateClient();
        const string route = "/api/standard-library/imports/excel";
        var materials = factory.Services.GetRequiredService<IMaterialRepository>();
        var configuration = await materials.GetIntegrationConfigurationAsync(default);
        await materials.SaveIntegrationConfigurationAsync(configuration with
        {
            ClientSecretCiphertext = factory.Services.GetRequiredService<IU9SecretProtector>().Protect("test"),
            ItemQueryPath = U9MaterialContract.QueryPath, WriteEnabled = false
        }, default);
        client.DefaultRequestHeaders.Authorization = new("Bearer", Token("admin", "Administrator"));
        var template = await client.GetByteArrayAsync(route + "/template");
        var workbook = WithSheetRows(template, codes.Select(code => new[] { "", "测试料品", code, "型号", "品牌", "测试备注", "" }).ToArray());
        using var form = new MultipartFormDataContent();
        form.Add(new ByteArrayContent(workbook), "file", "标准物料.xlsx");
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var response = await client.PostAsync(route + "/preview", form);
        response.EnsureSuccessStatusCode();
        var preview = (await response.Content.ReadFromJsonAsync<StandardLibrarySpreadsheetPreview>())!;
        var previewMs = watch.ElapsedMilliseconds;
        Assert.Equal(codes.Length, preview.Rows.Count(row => row.Status == "New"));
        Assert.Equal(4, erp.Reads);
        watch.Restart();
        var commit = await client.PostAsync($"{route}/{preview.Id}/commit", null);
        commit.EnsureSuccessStatusCode();
        var results = (await commit.Content.ReadFromJsonAsync<StandardLibrarySpreadsheetResultRow[]>())!;
        Assert.Equal(codes.Length, results.Count(row => row.Status == "Saved"));
        Assert.Equal(4, erp.Reads);
        Assert.Equal(0, erp.Writes);
        Console.WriteLine($"Excel {codes.Length} 行，{workbook.Length} 字节，预览 {previewMs} ms，提交 {watch.ElapsedMilliseconds} ms，ERP 查询 {erp.Reads} 次。");
    }

    private static byte[] WithSheetRows(byte[] template, IReadOnlyList<string[]> values)
    {
        using var output = new MemoryStream();
        output.Write(template);
        using (var archive = new ZipArchive(output, ZipArchiveMode.Update, true))
        {
            var entry = archive.GetEntry("xl/worksheets/sheet1.xml")!;
            System.Xml.Linq.XDocument document;
            using (var input = entry.Open()) document = System.Xml.Linq.XDocument.Load(input);
            var ns = document.Root!.Name.Namespace;
            var data = document.Root.Element(ns + "sheetData")!;
            for (var index = 0; index < values.Count; index++)
            {
                var line = index + 2;
                data.Add(new System.Xml.Linq.XElement(ns + "row", new System.Xml.Linq.XAttribute("r", line),
                    values[index].Select((value, column) => new System.Xml.Linq.XElement(ns + "c",
                        new System.Xml.Linq.XAttribute("r", $"{(char)('A' + column)}{line}"), new System.Xml.Linq.XAttribute("t", "inlineStr"),
                        new System.Xml.Linq.XElement(ns + "is", new System.Xml.Linq.XElement(ns + "t", value))))));
            }
            var path = entry.FullName;
            entry.Delete();
            using var stream = archive.CreateEntry(path).Open();
            document.Save(stream);
        }
        return output.ToArray();
    }

    private sealed class ReadOnlyErp : IU9OpenApiClient
    {
        public int Writes;
        public int Reads;
        public IReadOnlyList<U9ItemReference> Items { get; init; } = [new("test-id", "01020000001", "ERP测试物料", "型号", "0102", "机械外购件", "001", 9, "品牌")];
        public Task<U9AuthenticationResult> AuthenticateAsync(U9AuthenticationRequest request, CancellationToken ct) => Task.FromResult(new U9AuthenticationResult("test"));
        public Task<U9ItemQueryResult> QueryItemsAsync(string url, string path, string token, string payload, CancellationToken ct)
        {
            Reads++;
            return Task.FromResult(new U9ItemQueryResult(0, null, Items));
        }
        public Task<U9BusinessBatchResult> PostBatchAsync(string url, string path, string token, string payload, CancellationToken ct) { Writes++; throw new Exception("不应写ERP"); }
        public Task<U9UomQueryResult> QueryUomsAsync(string url, string token, string payload, CancellationToken ct) => throw new NotSupportedException();
        public Task<U9CustomerQueryResult> QueryCustomerReferencesAsync(string url, string path, string token, string payload, CancellationToken ct) => throw new NotSupportedException();
    }
}
