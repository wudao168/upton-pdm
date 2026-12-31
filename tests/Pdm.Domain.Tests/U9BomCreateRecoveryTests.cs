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
    private sealed class ValidityHandler(bool missing = false) : HttpMessageHandler
    {
        public int Calls { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            Assert.Equal("/U9/webapi/CommonEntity/Query", request.RequestUri!.AbsolutePath);
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            var filters = body.RootElement.GetProperty("Filters");
            Assert.Equal("Org.Code", filters[0].GetProperty("Field").GetString());
            Assert.Equal("7", filters[0].GetProperty("Value").GetString());
            Assert.Equal("Code", filters[1].GetProperty("Field").GetString());
            Assert.Equal("in", filters[1].GetProperty("Operator").GetString());
            var codes = filters[1].GetProperty("Value").GetString()!.Split(',');
            Assert.Equal(35, codes.Distinct().Count());
            Assert.Contains(Mother, codes);
            var rows = codes.Reverse().Where(code => !missing || code is not ("01020158086" or "01010005126"))
                .Select(code => new { Code = code, Org = new { Code = "7" }, Effective = new {
                    IsEffective = true, EffectiveDate = code == Mother ? "2020-01-01 00:00:00" : "2000-01-01 00:00:00",
                    DisableDate = "9999-12-31 23:59:59" } });
            return new(System.Net.HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(new { ResCode = 0, Data = rows })) };
        }
    }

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
        public async Task Seed(bool historicalRoot = false)
        {
            Id = (await Repo.CreateProjectAsync(new("P702248", "9625拧紧设备", "admin", "vault", "release"), "admin", default)).Id;
            await Materials.SaveIntegrationConfigurationAsync(new("http://u9.example.test/U9", "01", "7", "pdm", "PDM", "protected:test-secret",
                U9MaterialContract.CreatePath, U9MaterialContract.QueryPath, true, "admin", Time.Now), default);
            var header = await AddMaterial(Materials, MaterialKind.Product, MaterialApprovalStatus.Approved, "0201", Mother, Mother, true,
                DateTimeOffset.Parse("2019-12-01T00:00:00+08:00"));
            await Repo.SaveProjectBomHeaderBindingAsync(Id, Electrical, header.Id, 0, "admin", default);
            if (historicalRoot)
            {
                const string root = "03020006660";
                var master = await AddMaterial(Materials, MaterialKind.Product, MaterialApprovalStatus.Approved, "0302", root, root, true);
                await Repo.SaveProjectBomHeaderBindingAsync(Id, ProjectBomHeaderKind.Master, master.Id, 0, "admin", default);
                var inherited = DateTimeOffset.Parse("2019-12-01T00:00:00+08:00");
                U9BomComponentReference Old(int seq, string code) => new(seq, null, code, null, null, 1, "001", "个", 1, 0,
                    true, inherited, null, null, null, 0, 0, false, false);
                Client.RootBom = new(null, root, null, "A1", "7", null, 0, 1, "001", null, inherited,
                    null, 0, 0, 0, "P702248", "历史主清单", null, false, 0, 0, [Old(10, "02010010337"), Old(20, "02010010336")]);
                Client.ItemValidity[Mother] = new(new(2020, 1, 1), DateOnly.MaxValue);
            }
            var rows = new List<BomItem>();
            string[] codes = ["01010004426","01010004060","01010000156","01010000601","01010002494","01020158086",
                "01010000508","01010000530","01010001141","01020066646","01010000465","01010000485","01010005126",
                "01010000441","01010001645","01010000691","01010003523","01010002906","01010004560","01010001122",
                "01010000712","01010001133","0104070000365","01010000492","01010000406","01010002149","01010002150",
                "01010000394","01010000395","01010000399","01010000401","01010000405","01010002795","01010001144"];
            int[] amounts = [1,1,1,1,1,1,1,1,1,1,1,1,3,1,1,1,1,1,6,6,1,1,1,2,4,2,2,2,2,2,1,9,1,1];
            for (var i = 1; i <= 34; i++)
            {
                var code = historicalRoot ? codes[i - 1] : $"0101{i:0000000}";
                await AddMaterial(Materials, MaterialKind.Standard, MaterialApprovalStatus.Approved, "0101", code, code, true);
                rows.Add(new(Guid.NewGuid(), Id, BomKind.Electrical, i, code, "电气件", historicalRoot ? amounts[i - 1] : 1, "001", null, null, "A", true));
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task P702248_HistoricalRoot_CreatesOnlyElectricalOnce(bool manual)
    {
        var f = new Fixture();
        await f.Seed(historicalRoot: true);
        var handler = new ValidityHandler();
        using var http = new HttpClient(handler);
        f.Client.ValidityClient = new U9OpenApiClient(http);
        var root = JsonSerializer.Serialize(f.Client.RootBom);
        var clock = Stopwatch.StartNew();
        var preview = (await f.Preview()).WritePreview!;
        var elapsed = clock.Elapsed.TotalMilliseconds;
        Assert.Equal(new DateOnly(2020, 1, 1), preview.HierarchyEffectiveDate);
        Assert.Equal(34, preview.AddedComponentCount);
        Assert.Equal(63, preview.ComponentChanges.Sum(c => c.Quantity));
        Assert.Equal(0, f.Client.BomWriteCount);
        clock.Restart();
        if (manual)
            await f.Service.ExecuteAsync(f.Id, Electrical, preview.RequestSha256, preview.RequiredConfirmation,
                "admin", UserRole.Administrator, default);
        else
            Assert.Equal(ProjectBomU9AutomaticState.Created, (await f.Run()).State);
        var write = clock.Elapsed.TotalMilliseconds;
        Assert.Equal("2020-01-01", f.Client.LastBomEffectiveDate);
        Assert.Equal(34, f.Client.LastComponentEffectiveDates.Count);
        Assert.All(f.Client.LastComponentEffectiveDates, value => Assert.Equal("2020-01-01", value));
        var checks = f.Client.ValidityRequests.Count;
        Assert.All(f.Client.ValidityRequests, batch => Assert.Equal(35, batch.Distinct().Count()));
        clock.Restart();
        Assert.Equal(ProjectBomU9AutomaticState.UpToDate, (await f.Run()).State);
        Assert.Equal(ProjectBomU9SyncState.UpToDate, (await f.Preview()).State);
        Assert.Equal(checks, f.Client.ValidityRequests.Count);
        Assert.Equal(checks, handler.Calls);
        Assert.True(checks >= 2);
        Assert.Equal(root, JsonSerializer.Serialize(f.Client.RootBom));
        Assert.Equal(0, f.Client.ItemWriteCount);
        Assert.Equal(1, f.Client.BomWriteCount);
        var ledger = await f.Ledger();
        Assert.Equal(Mother, ledger.Key.ItemCode);
        Assert.Equal(63m, ledger.Rows.Sum(row => row.UsageQty));
        Assert.Null(ledger.Pending);
        output.WriteLine($"P702248 手动={manual} 34行/63件 日期={f.Client.LastBomEffectiveDate} 预览={elapsed:F2}ms 执行={write:F2}ms 重复核对={clock.Elapsed.TotalMilliseconds:F2}ms 料号写入=0 BOM写入=1 历史主表未变化");
    }

    [Fact]
    public async Task P702248_MissingChildValidity_BlocksBothPathsWithoutCreatingAnything()
    {
        var f = new Fixture();
        await f.Seed(historicalRoot: true);
        using var http = new HttpClient(new ValidityHandler(missing: true));
        f.Client.ValidityClient = new U9OpenApiClient(http);
        var root = JsonSerializer.Serialize(f.Client.RootBom);
        var manual = await Assert.ThrowsAsync<PdmRuleException>(f.Preview);
        var automatic = await Assert.ThrowsAsync<PdmRuleException>(f.Run);
        Assert.Equal(manual.Message, automatic.Message);
        Assert.Contains("01020158086", manual.Message);
        Assert.Contains("01010005126", manual.Message);
        Assert.Equal(0, f.Client.ItemWriteCount);
        Assert.Equal(0, f.Client.BomWriteCount);
        Assert.Equal(root, JsonSerializer.Serialize(f.Client.RootBom));
        Assert.Empty(await f.Repo.ReadBomLedgersAsync(f.Id, default));
    }

    [Fact]
    public async Task P702248_PriorDateRejection_NeedsFreshManualConfirmation()
    {
        var f = new Fixture();
        await f.Seed(historicalRoot: true);
        var original = JsonSerializer.Serialize(f.Client.RootBom);
        // Recreate the old, rejected payload, then restore the actual U9C validity information.
        f.Client.ItemValidity.Clear();
        var old = (await f.Preview()).WritePreview!;
        Assert.Equal(new DateOnly(2019, 12, 1), old.HierarchyEffectiveDate);
        f.Client.RejectCreate = true;
        await Assert.ThrowsAsync<PdmRuleException>(f.Run);
        Assert.True((await f.Ledger()).Pending!.AutomaticCreateBlocked);
        f.Time.Now = f.Time.Now.AddMinutes(4);
        f.Client.RejectCreate = false;
        f.Client.ItemValidity[Mother] = new(new(2020, 1, 1), DateOnly.MaxValue);
        await Assert.ThrowsAsync<U9BomReviewRequiredException>(f.Run);
        await Assert.ThrowsAsync<PdmRuleException>(() => f.Service.ExecuteAsync(f.Id, Electrical,
            old.RequestSha256, old.RequiredConfirmation, "admin", UserRole.Administrator, default));
        Assert.Equal(1, f.Client.BomWriteCount);
        var preview = await f.Preview();
        Assert.Equal(ProjectBomU9SyncState.ReviewRequired, preview.State);
        var corrected = preview.WritePreview!;
        Assert.Equal(new DateOnly(2020, 1, 1), corrected.HierarchyEffectiveDate);
        Assert.NotEqual(old.RequestSha256, corrected.RequestSha256);
        await f.Service.ExecuteAsync(f.Id, Electrical, corrected.RequestSha256, corrected.RequiredConfirmation,
            "admin", UserRole.Administrator, default);
        Assert.Equal(ProjectBomU9AutomaticState.UpToDate, (await f.Run()).State);
        Assert.Null((await f.Ledger()).Pending);
        Assert.Equal(2, f.Client.BomWriteCount); // One rejection, then one confirmed create.
        Assert.Equal(0, f.Client.ItemWriteCount);
        Assert.Equal(original, JsonSerializer.Serialize(f.Client.RootBom));
    }

    [Fact]
    public async Task P702248_ChildBoundsAndPreviewChanges_AreCheckedBeforeWriting()
    {
        var f = new Fixture();
        await f.Seed(historicalRoot: true);
        var preview = (await f.Preview()).WritePreview!;
        const string child = "01010004426";
        f.Client.ItemValidity[child] = new(new(2023, 4, 1), new(2031, 5, 1));
        await Assert.ThrowsAsync<PdmRuleException>(() => f.Service.ExecuteAsync(f.Id, Electrical,
            preview.RequestSha256, preview.RequiredConfirmation, "admin", UserRole.Administrator, default));
        Assert.Equal(0, f.Client.BomWriteCount);
        var refreshed = (await f.Preview()).WritePreview!;
        using var json = JsonDocument.Parse(refreshed.RequestPreview);
        var row = json.RootElement[0].GetProperty("BOMComponents").EnumerateArray()
            .Single(row => row.GetProperty("ItemMaster").GetProperty("Code").GetString() == child);
        Assert.Equal("2023-04-01", row.GetProperty("EffectiveDate").GetString());
        Assert.Equal("2031-05-01", row.GetProperty("DisableDate").GetString());
        Assert.Equal(ProjectBomU9AutomaticState.Created, (await f.Run()).State);
        Assert.Single(f.Client.LastComponentEffectiveDates, date => date == "2023-04-01");
        Assert.Equal(33, f.Client.LastComponentEffectiveDates.Count(date => date == "2020-01-01"));
    }

    [Fact]
    public async Task P702248_NoCommonValidity_BlocksManualAndAutomaticBeforeLedger()
    {
        var f = new Fixture();
        await f.Seed(historicalRoot: true);
        f.Client.ItemValidity[Mother] = new(new(2020, 1, 1), new(2028, 1, 1));
        f.Client.ItemValidity["01010004426"] = new(new(2029, 1, 1), DateOnly.MaxValue);
        Assert.Contains("01010004426", (await Assert.ThrowsAsync<PdmRuleException>(f.Preview)).Message);
        await Assert.ThrowsAsync<PdmRuleException>(f.Run);
        Assert.Empty(await f.Repo.ReadBomLedgersAsync(f.Id, default));
        Assert.Equal(0, f.Client.BomWriteCount);
        Assert.Equal(0, f.Client.ItemWriteCount);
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
