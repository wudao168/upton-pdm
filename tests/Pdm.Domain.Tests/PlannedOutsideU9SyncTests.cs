using System.Diagnostics;
using System.Text.Json;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;
using Upton.Pdm.Infrastructure;
using Xunit.Abstractions;

namespace Upton.Pdm.Domain.Tests;

[Collection("BomHeader automatic queue")]
public sealed class PlannedOutsideU9SyncTests(ITestOutputHelper output)
{
    private static readonly Guid Project = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly TimeProvider Clock = TimeProvider.System;
    private sealed record Category(ProjectBomHeaderKind Header, BomKind Kind, MaterialKind Material, ReleaseScope Formal,
        ReleaseScope Early, int Factor, string Parent, string Code, string Extra);
    private static readonly Category[] Categories =
    [
        new(ProjectBomHeaderKind.Standard, BomKind.Standard, MaterialKind.Standard, ReleaseScope.StandardFormal, ReleaseScope.StandardLongLead, 1, "02010000101", "01021000007", "01021000008"),
        new(ProjectBomHeaderKind.NonStandard, BomKind.NonStandard, MaterialKind.NonStandard, ReleaseScope.NonStandardWithDrawing, ReleaseScope.NonStandardLongLead, 2, "02010000102", "02041000007", "02041000008"),
        new(ProjectBomHeaderKind.Electrical, BomKind.Electrical, MaterialKind.Electrical, ReleaseScope.ElectricalFormal, ReleaseScope.ElectricalLongLead, 3, "02010000103", "01011000007", "01011000008")
    ];

    // 现有建单模拟器支持增量写入。为减量补充 U9C 对 IsDelete 项次的实际回查语义。
    private sealed class SimulatedU9 : IU9OpenApiClient, IU9BomQueryClient
    {
        public Task<IReadOnlyDictionary<string, U9BomItemValidity>> QueryBomItemValidityAsync(
            string baseUrl, string token, string organizationCode, IReadOnlyList<string> itemCodes, CancellationToken ct) =>
            client.QueryBomItemValidityAsync(baseUrl, token, organizationCode, itemCodes, ct);

        private readonly BomHeaderServiceTests.ApprovalAutomationClient client = new();
        private readonly HashSet<int> removed = [];
        public int BomWriteCount => client.BomWriteCount;
        public int ItemWriteCount => client.ItemWriteCount;
        public Task<U9AuthenticationResult> AuthenticateAsync(U9AuthenticationRequest request, CancellationToken ct) =>
            client.AuthenticateAsync(request, ct);
        public Task<U9ItemQueryResult> QueryItemsAsync(string url, string path, string token, string payload, CancellationToken ct) =>
            client.QueryItemsAsync(url, path, token, payload, ct);
        public Task<U9UomQueryResult> QueryUomsAsync(string url, string token, string payload, CancellationToken ct) =>
            client.QueryUomsAsync(url, token, payload, ct);
        public Task<U9CustomerQueryResult> QueryCustomerReferencesAsync(string url, string path, string token, string payload, CancellationToken ct) =>
            client.QueryCustomerReferencesAsync(url, path, token, payload, ct);
        public Task<U9BomOperationReference?> QueryBomOperationAsync(string url, string path, string token, string org, string item, string version, string otherId, CancellationToken ct) =>
            client.QueryBomOperationAsync(url, path, token, org, item, version, otherId, ct);

        public async Task<U9BusinessBatchResult> PostBatchAsync(string url, string path, string token, string payload, CancellationToken ct)
        {
            var result = await client.PostBatchAsync(url, path, token, payload, ct);
            using var document = JsonDocument.Parse(payload);
            foreach (var row in document.RootElement[0].GetProperty("BOMComponents").EnumerateArray())
            {
                var sequence = row.GetProperty("Sequence").GetInt32();
                if (row.TryGetProperty("IsDelete", out var deleted) && deleted.GetBoolean()) removed.Add(sequence);
                else removed.Remove(sequence);
            }
            return result;
        }

        public async Task<U9BomQueryResult> QueryBomsAsync(string url, string path, string token, string payload, CancellationToken ct)
        {
            var result = await client.QueryBomsAsync(url, path, token, payload, ct);
            return result with { Boms = result.Boms.Select(bom => bom with
            {
                Components = bom.Components.Where(row => !removed.Contains(row.Sequence!.Value)).ToArray()
            }).ToArray() };
        }
    }

    [Fact]
    public async Task OutsideU9_MixedRepeatedPurchasesRemainAfterFormalAbsorbsEarlyAndRetriesDoNotWriteAgain()
    {
        var repository = BusinessTestRepository.Create(Clock);
        var materials = new InMemoryMaterialRepository(Clock);
        await materials.SaveIntegrationConfigurationAsync(new(
            "http://u9.example.test/U9", "01", "7", "pdm", "PDM", "protected:test-only",
            U9MaterialContract.CreatePath, U9MaterialContract.QueryPath, true, "admin", Clock.GetUtcNow()), default);
        var clients = Categories.ToDictionary(category => category.Header, _ => new SimulatedU9());
        var refs = new Dictionary<string, Guid>();
        var sources = Categories.ToDictionary(category => category.Header, _ => new HashSet<Guid>());
        var claimed = new List<Guid>();
        var rowCount = 0;
        var publishIndex = 0;
        var time = Clock.GetUtcNow().AddDays(-1);
        var sw = Stopwatch.StartNew();
        foreach (var category in Categories)
        {
            var parent = await Add(category.Parent, MaterialKind.Product);
            await repository.SaveProjectBomHeaderBindingAsync(Project, category.Header, parent.Id, 0, "admin", default);
            refs.Add(category.Code, (await Add(category.Code, category.Material)).Id);
            refs.Add(category.Extra, (await Add(category.Extra, category.Material)).Id);
        }
        output.WriteLine($"Fixture with 9 approved masters and 3 bindings={sw.ElapsedMilliseconds}ms");
        ProjectBomU9SyncService Service(Category category)
        {
            var client = clients[category.Header];
            return new(repository, materials, new U9BomWriteService(materials, repository, client, client, new BomHeaderServiceTests.TestProtector(), Clock), Clock);
        }
        async Task<PdmMaterial> Add(string code, MaterialKind kind)
        {
            var category = (await materials.FindCategoryAsync(code[..4], default))!;
            var now = Clock.GetUtcNow();
            var material = new PdmMaterial(Guid.NewGuid(), code, $"料品{code}", kind, MaterialSupplyMode.Manufacture,
                "001", null, null, null, null, null, null, null, null, MaterialApprovalStatus.Approved, "admin", now, code[..4],
                null, code, MaterialSyncStatus.NotQueued, "admin", now, "admin", now, 1, code[..4], U9SyncConfirmed: true, LastU9SyncedAt: now);
            return await materials.CreateMaterialAsync(material, category, default);
        }
        async Task<Guid> Publish(Category? only, ReleaseScope scope, int amount, int multiplier = 1,
            int extra = 0, ReleasePackageState state = ReleasePackageState.Published, bool invalidElectrical = false)
        {
            var id = Guid.NewGuid();
            var date = time.AddMinutes(++publishIndex);
            var seq = 0;
            var outside = scope == ReleaseScope.PlannedOutsidePurchase;
            var lines = new List<BomItem>();
            foreach (var category in Categories.Where(category => only is null || only == category))
            {
                BomItem Row(string code, int qty) => new(Guid.NewGuid(), Project, category.Kind, ++seq, code, $"料品{code}",
                    qty * category.Factor, "001", null, null, "V1", true)
                {
                    OutsidePurchaseOrigin = outside ? new(Guid.NewGuid(), null, "customer", "客户备件", "售后", "admin",
                        category.Kind == BomKind.NonStandard ? Guid.NewGuid() : null,
                        category.Kind == BomKind.NonStandard ? Guid.NewGuid() : null) : null
                };
                lines.Add(Row(invalidElectrical && category.Kind == BomKind.Electrical ? "01019999999" : category.Code, amount));
                if (extra > 0)
                {
                    var part = Row(category.Extra, extra);
                    if (category.Kind != BomKind.NonStandard) part = part with
                    {
                        OutsidePurchaseOrigin = part.OutsidePurchaseOrigin! with { BomItemId = null, MaterialId = refs[category.Extra] }
                    };
                    lines.Add(part);
                }
            }
            rowCount += lines.Count;
            if (outside && state == ReleasePackageState.Published) claimed.Add(id);
            await repository.CreateReleasePackageAsync(new ReleasePackage(id, Project, $"QA-{publishIndex:D3}", state, null,
                "", "", [], date, state == ReleasePackageState.Published ? date : null, null)
            {
                Scope = scope, WholeSetMultiplier = multiplier, CreatesManufacturingBaseline = !outside, LocksDocuments = false,
                SelectedBomItemIds = lines.Select(item => item.Id).ToArray(),
                StandardBomSnapshot = lines.Where(item => item.Kind == BomKind.Standard).ToArray(),
                NonStandardBomSnapshot = lines.Where(item => item.Kind == BomKind.NonStandard).ToArray(),
                ElectricalBomSnapshot = lines.Where(item => item.Kind == BomKind.Electrical).ToArray()
            }, default);
            return id;
        }
        async Task Check(string phase, int expectedFactor, int extraFactor, ProjectBomU9AutomaticState outcome)
        {
            var timer = Stopwatch.StartNew();
            var service = Service(Categories[0]);
            Assert.Empty(await service.ListU9SyncBlockersAsync(Project, default));
            Assert.Empty(await service.ListU9SyncBlockersAsync(Project, default, claimed[^1]));
            var preflight = timer.ElapsedMilliseconds;
            foreach (var category in Categories)
            {
                var client = clients[category.Header];
                var sync = Service(category);
                var previousWrites = client.BomWriteCount;
                var now = timer.ElapsedMilliseconds;
                var preview = await sync.PreviewAsync(Project, category.Header, "admin", UserRole.Administrator, default);
                Assert.Equal(category.Parent, preview.ItemCode);
                Assert.Equal(2, preview.ComponentCount);
                Assert.Equal(outcome == ProjectBomU9AutomaticState.Created ? ProjectBomU9SyncState.CreateRequired : ProjectBomU9SyncState.ModifyRequired, preview.State);
                Assert.Equal(previousWrites, client.BomWriteCount);
                var previewMs = timer.ElapsedMilliseconds - now;
                now = timer.ElapsedMilliseconds;
                var result = await sync.SynchronizeApprovedAsync(Project, category.Header, "admin", default);
                Assert.True(result.State == outcome, $"{phase}/{category.Kind}: {result.State} {result.Message}");
                var expectedSources = sources[category.Header].Concat(claimed).Order().ToArray();
                Assert.Equal(expectedSources, result.SourceScope!.ReleasePackageIds.Order().ToArray());
                var verified = Assert.Single(result.Execution!.Verification.Boms);
                Assert.Equal(category.Parent, verified.ItemCode);
                // U9C 增量写入可新增项次，同料号、同单位的各项次应合计一次。
                Assert.All(verified.Components, row =>
                {
                    Assert.True(row.ItemCode == category.Code || row.ItemCode == category.Extra);
                    Assert.Equal("001", row.IssueUomCode);
                    Assert.True(row.UsageQty > 0);
                });
                Assert.Equal(verified.Components.Count, verified.Components.Select(row => row.Sequence).Distinct().Count());
                var item = verified.Components.Where(row => row.ItemCode == category.Code).Sum(row => row.UsageQty);
                var addition = verified.Components.Where(row => row.ItemCode == category.Extra).Sum(row => row.UsageQty);
                Assert.Equal(expectedFactor * category.Factor, item);
                Assert.Equal(extraFactor * category.Factor, addition);
                var writeCount = client.BomWriteCount;
                Assert.True(writeCount > previousWrites);
                var syncMs = timer.ElapsedMilliseconds - now;
                now = timer.ElapsedMilliseconds;
                var retries = await Task.WhenAll(
                    Service(category).SynchronizeApprovedAsync(Project, category.Header, "admin", default),
                    Service(category).SynchronizeApprovedAsync(Project, category.Header, "admin", default));
                Assert.All(retries, retry =>
                {
                    Assert.Equal(ProjectBomU9AutomaticState.UpToDate, retry.State);
                    Assert.Equal(expectedSources, retry.SourceScope!.ReleasePackageIds.Order().ToArray());
                });
                var after = await Service(category).PreviewAsync(Project, category.Header, "admin", UserRole.Administrator, default);
                Assert.Equal(ProjectBomU9SyncState.UpToDate, after.State);
                Assert.Equal(writeCount, client.BomWriteCount);
                Assert.Equal(0, client.ItemWriteCount);
                output.WriteLine($"{phase}/{category.Kind}: header={verified.ItemCode} quantities={item}/{addition} sources={expectedSources.Length} writes={writeCount-previousWrites}, retry writes=0, preview={previewMs}ms sync={syncMs}ms retries+check={timer.ElapsedMilliseconds-now}ms payload={System.Text.Encoding.UTF8.GetByteCount(result.Execution.Preview.RequestPreview)}B");
            }
            output.WriteLine($"{phase}: packages={publishIndex} rows={rowCount}, preflight={preflight}ms total={timer.ElapsedMilliseconds}ms");
        }

        // 不存在正常 BOM 的计划外物料也应生成自己的明细。无效状态和未发布申请绝不贡献数量。
        await Publish(null, ReleaseScope.PlannedOutsidePurchase, 1, extra: 1);
        await Publish(null, ReleaseScope.PlannedOutsidePurchase, 2, extra: 2);
        foreach (var state in new[] { ReleasePackageState.Draft, ReleasePackageState.Approval, ReleasePackageState.Rejected })
            await Publish(null, ReleaseScope.PlannedOutsidePurchase, 100, state: state);
        await Check("outside only", 3, 3, ProjectBomU9AutomaticState.Created);
        foreach (var category in Categories)
        {
            sources[category.Header].Add(await Publish(category, category.Early, 2));
            sources[category.Header].Add(await Publish(category, category.Early, 3));
        }
        await Check("two early", 8, 3, ProjectBomU9AutomaticState.Modified);
        foreach (var category in Categories)
        {
            sources[category.Header].Clear();
            sources[category.Header].Add(await Publish(category, category.Formal, 4, multiplier: 2));
        }
        await Check("formal replaces early", 11, 3, ProjectBomU9AutomaticState.Modified);
        foreach (var category in Categories) sources[category.Header].Add(await Publish(category, category.Early, 4));
        await Publish(null, ReleaseScope.PlannedOutsidePurchase, 2);
        await Check("new early + new outside", 17, 3, ProjectBomU9AutomaticState.Modified);
        foreach (var category in Categories)
        {
            sources[category.Header].Clear();
            sources[category.Header].Add(await Publish(category, category.Formal, 5));
        }
        await Check("new formal reduction", 10, 3, ProjectBomU9AutomaticState.Modified);

        var blocked = await Publish(null, ReleaseScope.PlannedOutsidePurchase, 1, invalidElectrical: true);
        var denied = Service(Categories[0]);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => denied.ListU9SyncBlockersAsync(Project, default, blocked,
            canView: kind => kind != BomKind.Electrical));
        var blocker = Assert.Single(await denied.ListU9SyncBlockersAsync(Project, default, blocked));
        Assert.Equal(nameof(ProjectBomHeaderKind.Electrical), blocker.Kind);
        Assert.Equal(blocked, blocker.ReleasePackageId);
        var electrical = Categories[2];
        var writes = clients[electrical.Header].BomWriteCount;
        var waiting = await Service(electrical).SynchronizeApprovedAsync(Project, electrical.Header, "admin", default);
        Assert.Equal(ProjectBomU9AutomaticState.WaitingForDependencies, waiting.State);
        Assert.Contains(blocked, waiting.SourceScope!.ReleasePackageIds);
        Assert.Equal(writes, clients[electrical.Header].BomWriteCount);
        output.WriteLine($"Blocked electrical master: issues=1 writes=0; total={sw.ElapsedMilliseconds}ms; simulated only");
    }
}
