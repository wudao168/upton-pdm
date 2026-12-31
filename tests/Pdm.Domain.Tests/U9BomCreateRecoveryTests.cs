using System.Diagnostics;
using System.Text.Json;
using Upton.Pdm.Application;
using Upton.Pdm.Infrastructure;
using static Upton.Pdm.Domain.Tests.BomHeaderServiceTests;

namespace Upton.Pdm.Domain.Tests;

public sealed class U9BomCreateRecoveryTests(Xunit.Abstractions.ITestOutputHelper output)
{
    private const string Mother = "02011000003";
    private const ProjectBomHeaderKind Electrical = ProjectBomHeaderKind.Electrical;
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = DateTimeOffset.Parse("2026-12-31T12:57:11+08:00");
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Fixture
    {
        public readonly Clock Time = new();
        public readonly ApprovalAutomationClient Client = new();
        public readonly InMemoryPdmRepository Repo;
        public readonly InMemoryMaterialRepository Materials;
        public Guid Id;
        public Fixture()
        {
            Repo = BusinessTestRepository.Create(Time);
            Materials = new InMemoryMaterialRepository(Time);
        }
        public ProjectBomU9SyncService Service => new(Repo, Materials,
            new U9BomWriteService(Materials, Repo, Client, Client, new TestProtector(), Time), Time);
        public Task<ProjectBomU9AutomaticResult> Run() => Service.SynchronizeApprovedAsync(Id, Electrical, "admin", default);
        public Task<ProjectBomU9SyncPreview> Preview() => Service.PreviewAsync(Id, Electrical, "admin", UserRole.Administrator, default);
        public async Task<U9BomLedger> Ledger() => Assert.Single(await Repo.ReadBomLedgersAsync(Id, default));
        public async Task Seed()
        {
            Id = (await Repo.CreateProjectAsync(new("P702248", "9625拧紧设备", "admin", "vault", "release"), "admin", default)).Id;
            await Materials.SaveIntegrationConfigurationAsync(new("http://u9.example.test/U9", "01", "7", "pdm", "PDM", "protected:test-secret",
                U9MaterialContract.CreatePath, U9MaterialContract.QueryPath, true, "admin", Time.Now), default);
            var header = await AddMaterial(Materials, MaterialKind.Product, MaterialApprovalStatus.Approved, "0201", Mother, Mother, true,
                DateTimeOffset.Parse("2019-12-01T00:00:00+08:00"));
            await Repo.SaveProjectBomHeaderBindingAsync(Id, Electrical, header.Id, 0, "admin", default);
            var rows = new List<BomItem>();
            for (var i = 1; i <= 34; i++)
            {
                var code = $"0101{i:0000000}";
                await AddMaterial(Materials, MaterialKind.Standard, MaterialApprovalStatus.Approved, "0101", code, code, true);
                rows.Add(new(Guid.NewGuid(), Id, BomKind.Electrical, i, code, "电气件", 1, "001", null, null, "A", true));
            }
            await Repo.CreateReleasePackageAsync(new ReleasePackage(Guid.NewGuid(), Id, "RP-P702248-0-20261231-0002",
                ReleasePackageState.Published, Guid.NewGuid(), "BOM", "BOM", [], Time.Now, Time.Now, "test")
                { Scope = ReleaseScope.ElectricalFormal, ElectricalBomSnapshot = rows }, default);
        }
        public async Task Interrupt()
        {
            Client.DisconnectBeforeCreate = true;
            await Assert.ThrowsAsync<HttpRequestException>(Run);
            Client.DisconnectBeforeCreate = false;
            Time.Now = Time.Now.AddMinutes(3);
        }
    }

    [Fact]
    public async Task Approved34Rows_OneRecoveryThenNoMoreWrites()
    {
        var f = new Fixture();
        await f.Seed();
        var sw = Stopwatch.StartNew();
        await f.Interrupt();
        var first = sw.Elapsed.TotalMilliseconds;
        var before = await f.Ledger();
        var saved = JsonSerializer.Deserialize<U9BomLedger>(JsonSerializer.Serialize(before))!;
        await f.Repo.SaveBomLedgerAsync(saved with { Revision = saved.Revision + 1 }, saved.Revision, default);
        var preview = await f.Preview();
        sw.Restart();
        var queryStart = f.Client.BomQueryCount;
        var results = await Task.WhenAll(Enumerable.Range(0, 2).Select(async _ =>
        {
            try { return (await f.Run()).State.ToString(); }
            catch (U9BomReviewRequiredException) { return "Blocked"; }
        }));
        output.WriteLine($"34行 首次中断 {first:F2} ms 预览 {preview.State} 重试两次 {sw.Elapsed.TotalMilliseconds:F2} ms 结果 {string.Join('/',results)} 查询 {f.Client.BomQueryCount - queryStart} 次 含首次写入请求 {f.Client.BomWriteCount} 次");
        Assert.Equal("ReviewRequired", preview.State.ToString());
        Assert.Contains("Created", results);
        Assert.Contains("UpToDate", results);
        Assert.Equal(2, f.Client.BomWriteCount);
        Assert.Null((await f.Ledger()).Pending);
        Assert.Equal(34, (await f.Ledger()).Rows.Count);
    }

    [Fact]
    public async Task DelayedAcknowledgement_VerifiesWithoutRepeatingCreate()
    {
        var f = new Fixture();
        await f.Seed();
        f.Client.FailAfterNextBomWrite = true;
        await Assert.ThrowsAsync<PdmRuleException>(f.Run);
        Assert.Equal(ProjectBomU9AutomaticState.UpToDate, (await f.Run()).State);
        Assert.Null((await f.Ledger()).Pending);
        Assert.Equal(1, f.Client.BomWriteCount);
    }

    [Fact]
    public async Task RetryAfterRestart_IsBoundedAndKeepsFirstFailure()
    {
        var f = new Fixture();
        await f.Seed();
        await f.Interrupt();
        f.Time.Now = f.Time.Now.AddSeconds(-61);
        await Assert.ThrowsAsync<U9BomReviewRequiredException>(f.Run);
        Assert.Null((await f.Preview()).WritePreview);
        f.Time.Now = f.Time.Now.AddSeconds(62);
        f.Client.DisconnectBeforeCreate = true;
        await Assert.ThrowsAsync<HttpRequestException>(f.Run);
        f.Time.Now = f.Time.Now.AddHours(3);
        await Assert.ThrowsAsync<U9BomReviewRequiredException>(f.Run);
        var ledger = await f.Ledger();
        Assert.True(ledger.Pending!.AutomaticCreateBlocked);
        Assert.Equal(2, f.Client.BomWriteCount);
        var history = await f.Service.ReadHistoryAsync(f.Id, _ => true, default);
        Assert.Contains(history, row => row.Status == "Unknown" && row.PendingChanges.Count == 34 && row.Message.Contains("通信异常"));
        Assert.Empty(await f.Service.ReadHistoryAsync(f.Id, _ => false, default));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => f.Service.PreviewAsync(f.Id, Electrical, "no-access", UserRole.Engineer, default));
    }

    [Fact]
    public async Task LegacyPending_WithOriginalEvidenceUsesSingleApprovedRetry()
    {
        var f = new Fixture();
        await f.Seed();
        await f.Interrupt();
        var ledger = await f.Ledger();
        var p = ledger.Pending!;
        var legacy = JsonSerializer.Deserialize<U9BomPendingWrite>(JsonSerializer.Serialize(new
            { p.RequestHash, p.Changes, p.Before, p.Identities, p.Source, p.StartedAt, p.InheritDate, p.PreserveHistoricalHeader }))!;
        await f.Repo.SaveBomLedgerAsync(ledger with { Revision = ledger.Revision + 1, Pending = legacy }, ledger.Revision, default);
        var auto = new ApprovalU9AutomationService(f.Materials, f.Repo, null!, f.Service, f.Time, retryStore: new BomU9AutomationRetryQueue());
        var result = await auto.ContinueAfterMaterialSyncAsync(f.Id, "system", default, Electrical, 2);
        Assert.Equal(ProjectBomU9AutomaticState.Created, Assert.Single(result.Boms).State);
        Assert.Equal(2, f.Client.BomWriteCount);
        Assert.Null((await f.Ledger()).Pending);
    }

    [Fact]
    public async Task PartialReadback_DoesNotRecreateOrReplace()
    {
        var f = new Fixture();
        await f.Seed();
        f.Client.FailAfterNextBomWrite = true;
        await Assert.ThrowsAsync<PdmRuleException>(f.Run);
        f.Time.Now = f.Time.Now.AddMinutes(4);
        f.Client.TransformQuery = (_, result) => result with
            { Boms = result.Boms.Select(bom => bom with { Components = bom.Components.Take(1).ToArray() }).ToArray() };
        await Assert.ThrowsAsync<U9BomReviewRequiredException>(f.Run);
        Assert.Null((await f.Preview()).WritePreview);
        Assert.Equal(1, f.Client.BomWriteCount);
    }

    [Theory]
    [InlineData(403, false, "HTTP 403", true)]
    [InlineData(null, true, "超时", false)]
    [InlineData(null, false, "通信异常", false)]
    public async Task TransportDetails_AreSafeAndRejectionStopsReplay(int? status, bool timedOut, string detail, bool blocked)
    {
        var f = new Fixture();
        await f.Seed();
        f.Client.RequestFailure = new U9RequestException("内部诊断", status, timedOut);
        await Assert.ThrowsAsync<U9RequestException>(f.Run);
        f.Time.Now = f.Time.Now.AddMinutes(4);
        f.Client.RequestFailure = null;
        var preview = await f.Preview();
        Assert.Contains(detail, preview.Message);
        Assert.DoesNotContain("内部诊断", preview.Message);
        if (blocked) await Assert.ThrowsAsync<U9BomReviewRequiredException>(f.Run);
        else Assert.Equal(ProjectBomU9AutomaticState.Created, (await f.Run()).State);
        Assert.Equal(blocked ? 1 : 2, f.Client.BomWriteCount);
    }

    [Fact]
    public async Task RejectedByU9_DoesNotReplayAndShowsOriginalCode()
    {
        var f = new Fixture();
        await f.Seed();
        f.Client.RejectCreate = true;
        await Assert.ThrowsAsync<PdmRuleException>(f.Run);
        f.Time.Now = f.Time.Now.AddMinutes(4);
        var auto = new ApprovalU9AutomationService(f.Materials, f.Repo, null!, f.Service, f.Time, retryStore: new BomU9AutomationRetryQueue());
        var result = await auto.ContinueAfterMaterialSyncAsync(f.Id, "system", default, Electrical, 2);
        Assert.Contains("42", Assert.Single(result.Boms).Message);
        Assert.Contains("42", (await f.Preview()).Message);
        Assert.Equal(1, f.Client.BomWriteCount);
    }

    [Theory]
    [InlineData("package")]
    [InlineData("identity")]
    [InlineData("payload")]
    [InlineData("server")]
    [InlineData("manual")]
    public async Task ChangedEvidence_BlocksAutoCreate(string changed)
    {
        var f = new Fixture();
        await f.Seed();
        await f.Interrupt();
        var ledger = await f.Ledger();
        var pending = ledger.Pending!;
        pending = changed switch
        {
            "package" => pending with { Source = new(null, [Guid.NewGuid()]) },
            "identity" => pending with { Identities = pending.Identities.Skip(1).ToArray() },
            "payload" => pending with { RequestHash = "changed" },
            "server" => pending with { TargetFingerprint = "other" },
            _ => pending with { AutomaticCreateBlocked = true }
        };
        await f.Repo.SaveBomLedgerAsync(ledger with { Pending = pending, Revision = ledger.Revision + 1 }, ledger.Revision, default);
        await Assert.ThrowsAsync<U9BomReviewRequiredException>(f.Run);
        Assert.Equal(1, f.Client.BomWriteCount);
    }

    [Theory]
    [InlineData("A1", 1)]
    [InlineData("A2", 1)]
    [InlineData("A2", 3)]
    public async Task InconsistentOrConcurrentRecord_NeverCreates(string version, int read)
    {
        var f = new Fixture();
        await f.Seed();
        await f.Interrupt();
        var existing = new U9BomReference(null, Mother, null, version, "7", null, 0, 1, "001", null,
            null, null, 0, 0, 0, "P702248", null, null, false, 0, 0, []);
        var start = f.Client.BomQueryCount;
        f.Client.TransformQuery = (index, result) => index - start >= read ? result with { Boms = [existing] } : result;
        await Assert.ThrowsAsync<U9BomReviewRequiredException>(f.Run);
        var preview = await f.Preview();
        Assert.Equal(ProjectBomU9SyncState.ReviewRequired, preview.State);
        Assert.Null(preview.WritePreview);
        Assert.Equal(1, f.Client.BomWriteCount);
    }
}
