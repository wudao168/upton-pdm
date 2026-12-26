using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Api.Tests;

public sealed class BomHeaderRemovalApiTests
{
    private const string Base = "/api/materials/bom-headers";
    private const string Master = "03021000000";
    private const string Standard = "02011000000";
    private static readonly Guid Company = Guid.Parse("70000000-0000-0000-0000-000000000001");
    private static readonly Guid ProjectId = Guid.NewGuid();

    private sealed class U9 : IU9OpenApiClient
    {
        public bool WritesPaused { get; set; }
        public readonly Dictionary<string, string> Items = new() { [Master] = "911", [Standard] = "922" };
        public readonly List<string> Deleted = [];
        public string[] References = [];
        public bool Refuse, FailReadback, FailQuery;
        public Func<Task>? OnSend, OnReference;

        public Task<U9AuthenticationResult> AuthenticateAsync(U9AuthenticationRequest request, CancellationToken ct)
            => Task.FromResult(new U9AuthenticationResult("isolated"));

        public Task<U9ItemQueryResult> QueryItemsAsync(string url, string path, string token, string payload, CancellationToken ct)
        {
            Assert.Equal(U9MaterialContract.QueryPath, path);
            using var json = JsonDocument.Parse(payload);
            var code = json.RootElement[0].GetProperty("ItemMaster").GetProperty("Code").GetString()!;
            if (FailQuery || FailReadback && Deleted.Count > 0) throw new HttpRequestException("test-only");
            return Task.FromResult(new U9ItemQueryResult(0, null,
                Items.TryGetValue(code, out var id) ? [new(id, code, U9CategoryCode: code[..4])] : []));
        }

        public async Task<U9BomHeaderReferences> QueryBomHeaderReferencesAsync(string url, string token, string organization,
            string code, string? id, CancellationToken ct, string? mappedItemId = null)
        {
            Assert.Equal("7", organization);
            Assert.Equal(Items.GetValueOrDefault(code), id);
            Assert.NotNull(mappedItemId);
            if (OnReference is not null) await OnReference();
            return new(References);
        }

        public async Task<U9BusinessBatchResult> PostBatchAsync(string url, string path, string token, string payload, CancellationToken ct)
        {
            Assert.Equal(U9MaterialContract.DeletePath, path);
            using var json = JsonDocument.Parse(payload);
            var row = json.RootElement[0];
            var code = row.GetProperty("Code").GetString()!;
            Assert.Equal(Items[code], row.GetProperty("ID").GetInt64().ToString());
            if (Refuse) return new(0, null, [new(false, "occupied", null, code)]);
            if (OnSend is not null) await OnSend();
            Deleted.Add(code);
            Items.Remove(code);
            return new(0, null, [new(true, null, null, code)]);
        }

        public Task<U9UomQueryResult> QueryUomsAsync(string url, string token, string payload, CancellationToken ct) => throw new NotSupportedException();
        public Task<U9CustomerQueryResult> QueryCustomerReferencesAsync(string url, string path, string token, string payload, CancellationToken ct) => throw new NotSupportedException();
    }

    private sealed class IsolatedKeys : Microsoft.AspNetCore.DataProtection.Repositories.IXmlRepository
    {
        private readonly System.Collections.Concurrent.ConcurrentBag<System.Xml.Linq.XElement> entries = new();
        public IReadOnlyCollection<System.Xml.Linq.XElement> GetAllElements() => entries.ToArray();
        public void StoreElement(System.Xml.Linq.XElement element, string friendlyName) => entries.Add(element);
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly PdmApiFactory app = new();
        public readonly U9 Remote = new();
        public HttpClient Client = null!;
        public IPdmRepository Repo = null!;
        public IMaterialRepository Materials = null!;
        public async Task<BomHeaderRemovalRequest> Start(bool history = false, bool write = true)
        {
            var isolated = app.WithWebHostBuilder(b => b.ConfigureServices(services =>
            {
                services.Configure<Microsoft.AspNetCore.DataProtection.KeyManagement.KeyManagementOptions>(o =>
                    o.XmlRepository = new IsolatedKeys());
                services.RemoveAll<IU9OpenApiClient>();
                services.AddSingleton<IU9OpenApiClient>(Remote);
            }));
            Client = isolated.CreateClient();
            Repo = isolated.Services.GetRequiredService<IPdmRepository>();
            Materials = isolated.Services.GetRequiredService<IMaterialRepository>();
            HistoricalProjectImportApiTests.Authenticate(Client, "admin", UserRole.Administrator);
            var org = (await Repo.ListActiveProjectOrganizationsAsync(default)).Single(o => o.Id == Company);
            var project = new Project(ProjectId, "P701791", "隔离测试", "admin", "V", "R", true)
            { OrganizationId = Company, RootProjectId = ProjectId, BomItemCategoryCode = "0302", ResponsibleUsers = ["admin"] };
            await Repo.ImportHistoricalProjectsAsync([project], org, false, default);
            await Materials.SaveIntegrationConfigurationAsync(new("http://u9.example.test/U9", "01", "7", "pdm", "PDM", "protected:test",
                U9MaterialContract.CreatePath, U9MaterialContract.QueryPath, write, "admin", DateTimeOffset.UtcNow), default);
            return await Bind(Master, ProjectBomHeaderKind.Master, history);
        }

        public async Task<BomHeaderRemovalRequest> Bind(string code, ProjectBomHeaderKind kind, bool history = false)
        {
            var category = await Materials.FindCategoryAsync(code[..4], default);
            var now = DateTimeOffset.UtcNow;
            var material = new PdmMaterial(Guid.NewGuid(), code, "表头", MaterialKind.Product, MaterialSupplyMode.Manufacture, "001",
                "P701791", null, null, null, null, null, null, null, MaterialApprovalStatus.Approved, "admin", now, code[..4],
                Remote.Items[code], code, MaterialSyncStatus.Succeeded, "admin", now, "admin", now, 1, code[..4], U9SyncConfirmed: true,
                SourceSystem: history ? MaterialDataSource.U9C : MaterialDataSource.Pdm,
                MasterOwner: history ? MaterialMasterOwner.U9C : MaterialMasterOwner.Pdm);
            await Materials.CreateMaterialAsync(material, category!, default);
            await Repo.SaveProjectBomHeaderBindingAsync(ProjectId, kind, material.Id, 0, "admin", default);
            return new(ProjectId, kind, material.Id);
        }

        public async Task<BomHeaderRemovalPreview> Preview(BomHeaderRemovalRequest r)
        {
            var response = await Client.PostAsJsonAsync(Base + "/removal-preview", r);
            Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
            return (await response.Content.ReadFromJsonAsync<BomHeaderRemovalPreview>())!;
        }
        public async Task<BomHeaderRemovalRequest> Confirm(BomHeaderRemovalRequest r, string expected = "DeleteBoth")
        {
            var p = await Preview(r);
            Assert.True(p.CanRemove, string.Join("，",p.Blockers));
            Assert.Equal(expected, p.Action);
            return r with { Stamp = p.Stamp, MaterialCode = p.MaterialCode };
        }
        public Task<HttpResponseMessage> Submit(BomHeaderRemovalRequest r) => Client.PostAsJsonAsync(Base + "/remove", r);
        public async Task Success(BomHeaderRemovalRequest r)
        {
            var response = await Submit(r);
            Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        }
        public ValueTask DisposeAsync()
        {
            Client?.Dispose();
            return app.DisposeAsync();
        }
    }

    [Fact]
    public async Task ReadOnlyRechecksBeforeHoldingMaterialAndPreservesQueue()
    {
        await using var f = new Fixture();
        var target = await f.Start();
        var confirmed = await f.Confirm(target);
        f.Remote.WritesPaused = true;
        var preview = await f.Preview(target);
        Assert.False(preview.CanRemove);
        Assert.Contains(U9RuntimePolicy.PausedMessage, preview.Blockers);
        Assert.False((await f.Submit(confirmed)).IsSuccessStatusCode);
        Assert.False((await f.Materials.FindMaterialAsync(target.MaterialId, default))!.IsArchived);
        Assert.Single(await f.Repo.ListProjectBomHeaderBindingsAsync(ProjectId, default));
        Assert.Empty(f.Remote.Deleted);
        f.Remote.Items.Clear();
        await f.Success(await f.Confirm(target, "DeleteLocal"));
        Assert.Empty(f.Remote.Deleted);
    }

    private sealed class NoNetwork : HttpMessageHandler
    {
        public int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            throw new InvalidOperationException("不允许发出请求");
        }
    }

    [Fact]
    public async Task ReadOnlyBlocksAllBusinessWritesAndApprovalRetriesBeforeSending()
    {
        var policy = new U9RuntimePolicy(true);
        var handler = new NoNetwork();
        using var client = new HttpClient(handler);
        IU9OpenApiClient u9 = new Upton.Pdm.Infrastructure.U9OpenApiClient(client, policy);
        Assert.True(u9.WritesPaused);
        foreach (var path in new[] { U9MaterialContract.DeletePath, U9MaterialContract.CreatePath, U9MaterialContract.ModifyPath, "/webapi/BOM/Delete" })
        {
            var error = await Assert.ThrowsAsync<PdmRuleException>(() =>
                u9.PostBatchAsync("http://u9.example.test", path, "test", "[]", default));
            Assert.Equal(U9RuntimePolicy.PausedMessage, error.Message);
        }
        Assert.Equal(0, handler.Calls);
        var queue = new BomU9AutomationRetryQueue();
        var now = DateTimeOffset.UtcNow;
        await queue.ScheduleAsync(ProjectId, ProjectBomHeaderKind.Master, "待确认", now, default);
        var automation = new ApprovalU9AutomationService(null!, null!, null!, null!, TimeProvider.System,
            retryStore: queue, u9Policy: policy);
        var result = await automation.ContinueAfterMaterialSyncAsync(ProjectId, "admin", default);
        Assert.Equal(ApprovalU9AutomationStage.NotRequested, result.Stage);
        Assert.Equal(ProjectId, Assert.Single(await queue.TakeDueAsync(now.AddHours(1), 1, default)).ProjectId);
    }

    [Fact]
    public async Task ParentFirst_ConfirmBoth_NoBypassOrReplay()
    {
        await using var f = new Fixture();
        var r = await f.Start();
        var child = await f.Bind(Standard, ProjectBomHeaderKind.Standard);
        var rows = await f.Client.GetFromJsonAsync<BomHeaderMaterialDirectoryItem[]>(Base);
        Assert.Equal(2, rows!.Count(row => row.ProjectId == ProjectId));
        Assert.All(rows!, row => Assert.True(row.CanInspectRemoval));
        Assert.Contains((await f.Preview(child)).Blockers, s => s.Contains("上级"));
        Assert.False((await f.Client.DeleteAsync($"/api/materials/{r.MaterialId}?expectedRowVersion=1")).IsSuccessStatusCode);
        Assert.False((await f.Submit(r)).IsSuccessStatusCode);
        var confirmed = await f.Confirm(r);
        Assert.False((await f.Submit(confirmed with { MaterialCode = Standard })).IsSuccessStatusCode);
        Assert.False((await f.Submit(confirmed with { ProjectId = Guid.NewGuid() })).IsSuccessStatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await f.Submit(confirmed with { Stamp = "1." + confirmed.Stamp!.Split('.')[1] })).StatusCode);
        f.Client.DefaultRequestHeaders.Add("X-Company-Id", Guid.NewGuid().ToString());
        Assert.False((await f.Submit(confirmed)).IsSuccessStatusCode);
        f.Client.DefaultRequestHeaders.Remove("X-Company-Id");
        Assert.Empty(f.Remote.Deleted);
        await f.Success(confirmed);
        Assert.False((await f.Submit(confirmed)).IsSuccessStatusCode);
        await f.Success(await f.Confirm(child));
        Assert.Equal([Master, Standard], f.Remote.Deleted);
        Assert.Empty(await f.Repo.ListProjectBomHeaderBindingsAsync(ProjectId, default));
        Assert.Null(await f.Materials.FindMaterialAsync(r.MaterialId, default));
        Assert.Null(await f.Materials.FindMaterialAsync(child.MaterialId, default));
        Assert.Equal(2, (await f.Repo.ListProjectAuditAsync(ProjectId, 500, default)).Count(a=>a.Action=="bom.header.remove"));
    }

    [Fact]
    public async Task ChangesAfterPreview_RequireFreshCheck()
    {
        await using var f = new Fixture();
        var r = await f.Start();
        var confirmed = await f.Confirm(r);
        f.Remote.References = ["上级 BOM 仍在使用"];
        Assert.False((await f.Submit(confirmed)).IsSuccessStatusCode);
        f.Remote.References = [];
        f.Remote.Items[Master] = "981";
        Assert.False((await f.Preview(r)).CanRemove);
        f.Remote.Items.Clear();
        Assert.False((await f.Submit(confirmed)).IsSuccessStatusCode);
        await f.Success(await f.Confirm(r, "DeleteLocal"));
        Assert.Empty(f.Remote.Deleted);
        Assert.Null(await f.Materials.FindMaterialAsync(r.MaterialId, default));
    }

    [Fact]
    public async Task HistoricalUnlink_DoesNotDeleteEitherMaster()
    {
        await using var f = new Fixture();
        var r = await f.Start(history: true, write: false);
        f.Remote.References = ["上级 BOM 仍在使用"];
        await f.Success(await f.Confirm(r, "UnlinkOnly"));
        Assert.Empty(f.Remote.Deleted);
        Assert.NotNull(await f.Materials.FindMaterialAsync(r.MaterialId, default));
        Assert.Empty(await f.Repo.ListProjectBomHeaderBindingsAsync(ProjectId, default));
    }

    [Fact]
    public async Task MissingReadOrWrite_BlocksDeletion()
    {
        await using var f = new Fixture();
        var r = await f.Start(write: false);
        Assert.False((await f.Preview(r)).CanRemove);
        f.Remote.Items.Clear();
        f.Remote.FailQuery = true;
        var p = await f.Preview(r);
        Assert.False(p.CanRemove);
        Assert.DoesNotContain("test-only", string.Join("",p.Blockers));
        f.Remote.FailQuery = false;
        await f.Success(await f.Confirm(r, "DeleteLocal"));
        Assert.Empty(f.Remote.Deleted);
    }

    [Fact]
    public async Task RefusalKeepsActive_UnknownResultHoldsAndCanRecover()
    {
        await using var f = new Fixture();
        var r = await f.Start();
        var confirmed = await f.Confirm(r);
        f.Remote.Refuse = true;
        Assert.False((await f.Submit(confirmed)).IsSuccessStatusCode);
        Assert.False((await f.Materials.FindMaterialAsync(r.MaterialId, default))!.IsArchived);
        f.Remote.Refuse = false;
        f.Remote.FailReadback = true;
        Assert.False((await f.Submit(await f.Confirm(r))).IsSuccessStatusCode);
        Assert.True((await f.Materials.FindMaterialAsync(r.MaterialId, default))!.IsArchived);
        Assert.Single(await f.Repo.ListProjectBomHeaderBindingsAsync(ProjectId, default));
        f.Remote.FailReadback = false;
        await f.Success(await f.Confirm(r, "DeleteLocal"));
        Assert.Single(f.Remote.Deleted);
    }

    [Fact]
    public async Task Anonymous_Revoked_AndWrongAccount_CannotRemove()
    {
        await using var f = new Fixture();
        var r = await f.Start();
        var confirmed = await f.Confirm(r);
        f.Client.DefaultRequestHeaders.Authorization = null;
        Assert.Equal(HttpStatusCode.Unauthorized, (await f.Submit(confirmed)).StatusCode);
        HistoricalProjectImportApiTests.Authenticate(f.Client, "viewer", UserRole.ProductionViewer);
        Assert.Equal(HttpStatusCode.Forbidden, (await f.Submit(confirmed)).StatusCode);
        HistoricalProjectImportApiTests.Authenticate(f.Client, "admin", UserRole.Administrator);
        var initial = await f.Repo.GetAuthorizationSettingsAsync(default);
        await f.Repo.SaveAuthorizationSettingsAsync(initial with
        {
            Templates = initial.Templates.Select(t=>t with {Grants=t.Grants.Where(g=>g.Permission!=PermissionCodes.MaterialManage).ToArray()}).ToArray()
        },initial.Revision,default);
        Assert.Equal(HttpStatusCode.Forbidden, (await f.Submit(confirmed)).StatusCode);
        Assert.Empty(f.Remote.Deleted);
    }

    [Fact]
    public async Task DisablingWritesWhileCheckingStopsBeforeDelete()
    {
        await using var f = new Fixture();
        var r = await f.Confirm(await f.Start());
        var config = await f.Materials.GetIntegrationConfigurationAsync(default);
        f.Remote.OnReference = async () => await f.Materials.SaveIntegrationConfigurationAsync(config with { WriteEnabled = false }, default);
        Assert.Equal(HttpStatusCode.Conflict, (await f.Submit(r)).StatusCode);
        Assert.Empty(f.Remote.Deleted);
        Assert.False((await f.Materials.FindMaterialAsync(r.MaterialId, default))!.IsArchived);
    }

    [Fact]
    public async Task MissingAfterReconciliation_PreservesHistory_BlocksReleaseAndReportsProblem()
    {
        await using var f = new Fixture();
        var r = await f.Start();
        var now = DateTimeOffset.UtcNow;
        await f.Materials.RecordMissingU9MaterialsAsync("0302", now, "admin", now, default);
        var row = Assert.Single((await f.Client.GetFromJsonAsync<BomHeaderMaterialDirectoryItem[]>(Base))!);
        Assert.Equal("Failed", row.AutomaticStatus);
        Assert.Contains("对账未找到", row.AutomaticMessage);
        Assert.NotNull(await f.Materials.FindMaterialAsync(r.MaterialId, default));
        var service = new BomHeaderService(f.Repo, f.Materials, null!, null!, TimeProvider.System);
        var error = await Assert.ThrowsAsync<PdmRuleException>(() => service.EnsureReleaseReadyAsync(ProjectId, ReleaseScope.StandardFormal, default));
        Assert.Contains("对账未找到", error.Message);
        Assert.Empty(f.Remote.Deleted);
    }

    [Fact]
    public async Task ConcurrentConfirmation_SendsOnlyOneDelete()
    {
        await using var f = new Fixture();
        var r = await f.Confirm(await f.Start());
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Remote.OnSend = async () => { entered.TrySetResult(); await release.Task.WaitAsync(TimeSpan.FromSeconds(12)); };
        var first = f.Submit(r);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(HttpStatusCode.Conflict, (await f.Submit(r)).StatusCode);
        }
        finally { release.TrySetResult(); }
        Assert.True((await first).IsSuccessStatusCode);
        Assert.Single(f.Remote.Deleted);
    }
}
