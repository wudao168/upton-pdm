using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;
using Upton.Pdm.Infrastructure;

namespace Upton.Pdm.Api.Tests;

public sealed class OutsidePurchaseSimulationApiTests(Xunit.Abstractions.ITestOutputHelper output)
{
    private const string ReleasePath = "/api/release-packages";

    private static HttpClient Actor(PdmApiFactory factory, string username, UserRole role)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", ApiSmokeTests.CreateFixtureToken(factory, username, role.ToString()));
        return client;
    }

    private static async Task<JsonElement> Success(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"{response.RequestMessage?.RequestUri} {response.StatusCode} {text[..Math.Min(text.Length, 540)]}");
        return JsonSerializer.Deserialize<JsonElement>(text);
    }

    private static async Task Rejected(HttpResponseMessage response)
    {
        var message = await response.Content.ReadAsStringAsync();
        Assert.True((int)response.StatusCode is 400 or 403 or 409 or 404 or 422, $"应拒绝操作，实际为 {response.StatusCode} {message[..Math.Min(message.Length, 220)]}");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MixedPurchase_RealRoutes_CheckAccessRejectionResubmissionAndPublication(bool interrupt)
    {
        await using var factory = new PdmApiFactory();
        using var owner = Actor(factory, "admin", UserRole.Administrator);
        using var reader = Actor(factory, "viewer", UserRole.ProductionViewer);
        using var reviewer = Actor(factory, "outside-review", UserRole.Approver);
        using var director = Actor(factory, "outside-approve", UserRole.Approver);
        var repo = Assert.IsType<InMemoryPdmRepository>(factory.Services.GetRequiredService<IPdmRepository>());
        var master = Assert.IsType<InMemoryMaterialRepository>(factory.Services.GetRequiredService<IMaterialRepository>());
        var settings = await repo.GetSystemSettingsAsync(default);
        var project = await ApiTestAuthorization.CreateProjectAsync(repo, new CreateProjectCommand(
            "SIM-PW-01", "计划外接口验收", "admin", settings.VaultRoot, settings.ReleaseRoot), "admin", default);
        var projectId = project.Id;
        var projectPath = $"/api/projects/{projectId}";
        Assert.StartsWith(AppContext.BaseDirectory, project.VaultLocation);
        Assert.StartsWith(AppContext.BaseDirectory, project.ReleaseLocation);
        var templates = settings.ApprovalWorkflows;
        var flow = templates.ForPlannedOutsidePurchase() with
        {
            Steps = [new(ApprovalStage.MechanicalEngineer, "采购自检", ApprovalAssigneeSource.Submitter),
                new(ApprovalStage.MainDesigner, "需求复核", ApprovalAssigneeSource.FixedUser, "outside-review"),
                new(ApprovalStage.MechanicalSupervisor, "采购终审", ApprovalAssigneeSource.FixedUser, "outside-approve")],
            Layout = null
        };
        await repo.UpdateSystemSettingsAsync(settings with { ApprovalWorkflows = templates with { PlannedOutsidePurchase = flow } }, default);
        var now = DateTimeOffset.UtcNow;
        var standard = new BomItem(Guid.NewGuid(), projectId, BomKind.Standard, 1, "01020031234", "加购轴承", 5, "001", "", "220", "01", true);
        var custom = standard with { Id = Guid.NewGuid(), Kind = BomKind.NonStandard, DrawingNumber = "02040031234",
            Name = "备用夹爪", SourceDocumentId = Guid.NewGuid() };
        await repo.ReplaceBomAsync(projectId, standard.Kind, [standard], default);
        await repo.ReplaceBomAsync(projectId, custom.Kind, [custom], default);
        var baseline = await repo.CreateReleasePackageAsync(new ReleasePackage(Guid.NewGuid(), projectId, "NS-01",
            ReleasePackageState.Published, null, "A", "", [], now, now, null)
        {
            Scope = ReleaseScope.NonStandardWithDrawing, NonStandardBomSnapshot = [custom],
            VersionBindings = [new(Guid.NewGuid(), Guid.NewGuid(), "01", "test", true, DrawingModelDocumentId: custom.SourceDocumentId)]
        }, default);
        async Task<Guid> Add(string code, string name, MaterialKind kind, Guid? source = null)
        {
            var id = Guid.NewGuid();
            var category = (await master.FindCategoryAsync(code[..4], default))!;
            await master.CreateMaterialAsync(new PdmMaterial(id, code, name, kind, MaterialSupplyMode.Purchase, "001",
                "220", null, null, "TEST", null, null, null, null, MaterialApprovalStatus.Approved, "admin", now,
                code[..4], null, code, MaterialSyncStatus.Succeeded, "admin", now, "admin", now, 1, code[..4],
                U9SyncConfirmed: true) with { SourceBomItemId = source }, category, default);
            return id;
        }
        await Add(standard.DrawingNumber, standard.Name, MaterialKind.Standard);
        await Add(custom.DrawingNumber, custom.Name, MaterialKind.NonStandard, custom.Id);
        var contactor = await Add("01010031234", "加购接触器", MaterialKind.Electrical);
        var request = new OutsidePurchaseInput("repair", "额外更换", "售后",
            [new(null, contactor, BomKind.Electrical, 3), new(custom.Id, null, BomKind.NonStandard, 1), new(standard.Id, null, BomKind.Standard, 2)]);
        var path = $"{projectPath}/planned-outside-purchases";
        var finals = $"{projectPath}/bom-finalizations";
        var stamp = Stopwatch.StartNew();
        void Measure(string action) { output.WriteLine($"{action} {stamp.ElapsedMilliseconds} ms"); stamp.Restart(); }
        Assert.Equal(HttpStatusCode.Forbidden, (await reader.PostAsJsonAsync(path, request)).StatusCode);
        var pick = new { kind = "NonStandard", releasePackageId = baseline.Id };
        Assert.Equal(HttpStatusCode.Forbidden, (await reader.PostAsJsonAsync(finals, pick)).StatusCode);
        await Success(await owner.PostAsJsonAsync(finals, pick));
        var chosen = await Success(await owner.GetAsync(finals));
        Assert.Contains(baseline.Id.ToString(), chosen.ToString());
        Measure("权限和设为定版");
        var draft = await Success(await owner.PostAsJsonAsync(path, request));
        var id = draft.GetProperty("id").GetGuid();
        Assert.StartsWith("PW-", draft.GetProperty("number").GetString());
        Assert.Equal(3, draft.GetProperty("plannedOutsidePurchase").GetProperty("items").GetArrayLength());
        var root = $"{ReleasePath}/{id}";
        await Rejected(await owner.PostAsJsonAsync(finals, new { kind = "Standard", releasePackageId = id }));
        await Rejected(await reader.PutAsJsonAsync($"{path}/{id}", request));
        await Rejected(await reader.PostAsync(root + "/submit", null));
        await Rejected(await owner.PostAsJsonAsync(root + "/withdraw", new { comment = "未送审" }));
        Measure("三类混合建单和异常请求");
        async Task<ReleasePackage> Current() => (await repo.FindReleasePackageAsync(id, default))!;
        async Task<string> Submit()
        {
            await Success(await owner.PostAsync(root + "/submit", null));
            var submitted = await Current();
            Assert.Equal("planned-outside-purchase", submitted.WorkflowCode);
            var task = submitted.ApprovalTasks.First(t => t.Decision == null);
            Assert.Equal("outside-review", task.Assignee);
            return $"/api/assigned-approvals/release/{id}/{task.Id}";
        }
        async Task Decide(HttpClient client, string url, bool approve, string note)
        {
            var sheet = await Success(await client.GetAsync(url));
            Assert.Equal(3, sheet.GetProperty("rows").GetArrayLength());
            Assert.Equal(3, sheet.GetProperty("release").GetProperty("plannedOutsidePurchase").GetProperty("items").GetArrayLength());
            var version = sheet.GetProperty("version").GetInt64();
            if (approve)
            {
                await Rejected(await client.PostAsJsonAsync(url + "/decision", new { approve, version, comment = note }));
                await ReleaseReviewTestClient.ViewAsync(client, Guid.Parse(url.Split('/')[^1]), assigned: true);
            }
            var response = await client.PostAsJsonAsync(url + "/decision", new { approve, version, comment = note });
            Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        }
        var first = await Submit();
        await Rejected(await owner.PostAsync(root + "/submit", null));
        await Rejected(await owner.PutAsJsonAsync($"{path}/{id}", request));
        await Rejected(await owner.DeleteAsync(root + "/draft"));
        await Rejected(await director.GetAsync(first));
        await Rejected(await reader.PostAsJsonAsync(root + "/withdraw", new { comment = "不能代为撤回" }));
        await Rejected(await owner.PostAsJsonAsync(root + "/withdraw", new { comment = "  " }));
        await Success(await owner.PostAsJsonAsync(root + "/withdraw", new { comment = "调整数量" }));
        Assert.Equal(ReleasePackageState.Draft, (await Current()).State);
        await Rejected(await reviewer.GetAsync(first));
        Measure("送审、重复送审、越权、撤回");
        await Success(await owner.PutAsJsonAsync($"{path}/{id}", request with
            { Items = [request.Items[0] with { Quantity = 4 }, request.Items[1], request.Items[2]] }));
        var second = await Submit();
        Assert.NotEqual(first, second);
        await Rejected(await reviewer.PostAsJsonAsync(second + "/decision", new { approve = false, version = (await Current()).RowVersion, comment = "" }));
        await Decide(reviewer, second, false, "请复核");
        Assert.Equal(ReleasePackageState.Rejected, (await Current()).State);
        await Rejected(await reviewer.GetAsync(second));
        Measure("编辑、重提、驳回");
        var last = await Submit();
        await Decide(reviewer, last, true, "通过");
        await Rejected(await reviewer.GetAsync(last));
        async Task<ReleasePackage> Finish()
        {
            var final = (await Current()).ApprovalTasks.Single(t => t.Decision == null);
            Assert.Equal("outside-approve", final.Assignee);
            await Decide(director, $"/api/assigned-approvals/release/{id}/{final.Id}", true, "批准");
            var timeout = Stopwatch.StartNew();
            while ((await Current()).State == ReleasePackageState.Publishing && timeout.Elapsed < TimeSpan.FromSeconds(15))
                await Task.Delay(25);
            return await Current();
        }
        if (interrupt)
        {
            var staging = Path.Combine(project.VaultLocation, ".release-staging");
            Directory.CreateDirectory(project.VaultLocation);
            await File.WriteAllTextAsync(staging, "模拟暂存路径被文件占用");
            var failed = await Finish();
            Assert.Equal(ReleasePackageState.PublishFailed, failed.State);
            Assert.False(Directory.Exists(Path.Combine(project.ReleaseLocation, failed.Number)));
            Assert.False(string.IsNullOrEmpty(failed.PublishError));
            File.Move(staging, staging + ".blocked");
            await Success(await owner.PostAsJsonAsync(root + "/withdraw", new { comment = "修复暂存目录后重新送审" }));
            Assert.Equal(ReleasePackageState.Draft, (await Current()).State);
            await Decide(reviewer, await Submit(), true, "重新核对");
            Measure("暂存冲突、恢复和重审");
        }
        var result = await Finish();
        Assert.True(result.State == ReleasePackageState.Published, $"{result.State} {result.PublishError}");
        var file = Assert.Single(Directory.GetFiles(result.PublishedPath!, "*.xlsx"));
        using (var xlsx = System.IO.Compression.ZipFile.OpenRead(file))
        using (var stream = xlsx.GetEntry("xl/worksheets/sheet1.xml")!.Open())
        {
            var sheet = System.Xml.Linq.XDocument.Load(stream);
            var rows = sheet.Descendants().Where(e => e.Name.LocalName == "row")
                .Select(row => row.Elements().Select(cell => cell.Value.Trim()).ToArray()).ToList();
            var header = rows.Single(row => row.Contains("物料编码"));
            var code = Array.IndexOf(header, "物料编码");
            var quantity = Array.IndexOf(header, "数量");
            var kind = Array.IndexOf(header, "物料分类");
            foreach (var (materialCode, label, value) in new[] { ("01010031234", "电气件", "4"),
                (custom.DrawingNumber, "非标件", "1"), (standard.DrawingNumber, "标准件", "2") })
            {
                var row = Assert.Single(rows, row => row.ElementAtOrDefault(code) == materialCode);
                Assert.Equal(label, row[kind]);
                Assert.Equal(value, row[quantity]);
            }
        }
        Assert.Equal(4, Assert.Single(result.ElectricalBomSnapshot).Quantity);
        Assert.Equal(1, Assert.Single(result.NonStandardBomSnapshot).Quantity);
        Assert.Equal(2, Assert.Single(result.StandardBomSnapshot).Quantity);
        Assert.Equal(5, Assert.Single(await repo.GetBomAsync(projectId, BomKind.Standard, default)).Quantity);
        Measure("重送、分人复核、终审及后台发包");
        await Rejected(await owner.PostAsJsonAsync(root + "/withdraw", new { comment = "已批准" }));
        await Rejected(await owner.DeleteAsync(root + "/draft"));
        await Rejected(await owner.PostAsJsonAsync(finals, new { kind = "NonStandard", releasePackageId = id }));
        Assert.Equal(chosen.ToString(), (await Success(await owner.GetAsync(finals))).ToString());
        Assert.Contains(id.ToString(), (await Success(await owner.GetAsync($"{projectPath}/release-packages"))).ToString());
        Measure("终态保护、定版及发布列表");
    }
}
