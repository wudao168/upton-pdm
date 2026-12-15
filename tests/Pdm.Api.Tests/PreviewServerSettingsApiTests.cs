using System.Collections.Concurrent;
using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Upton.Pdm.Protocol;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;
using Upton.Pdm.Infrastructure;

namespace Upton.Pdm.Api.Tests;

public sealed class PreviewServerSettingsApiTests
{
    [Fact]
    public void PreviewDispatchKeepsRecoveryStepsAndOnlyTimingsForThisBatch()
    {
        var root = AppContext.BaseDirectory;
        var package = Guid.NewGuid();
        var id = Guid.NewGuid();
        var trace = PreviewDispatchHistory.Start(root, package, Guid.NewGuid(), "测试主机", [id]);
        trace.Step("回传中断，正在原机取回结果");
        trace.Durations(new Dictionary<Guid,long> { [id] = 1865, [Guid.NewGuid()] = 12 });
        trace.Finish(new Dictionary<Guid,string>());
        var item = Assert.Single(PreviewDispatchHistory.Read(root, package));
        Assert.Equal("准备文件", item.Events.First().Stage);
        Assert.Contains("原机", item.Events.Last().Stage);
        Assert.Equal(1865L, Assert.Single(item.DurationMs!).Value);
        Assert.NotNull(item.Finished);
        Assert.Empty(PreviewDispatchHistory.Read(root, Guid.NewGuid()));
    }

    private const string Route = "/api/system-settings/preview-servers";
    private const string SettingsRoute = "/api/system-settings";

    [Fact]
    public async Task ConnectionStatusChecksDisabledServersAndDistinguishesAgentReadinessFromOffline()
    {
        var probes = new ProbeClient(uri => uri.Host switch
        {
            "ready" => new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new { workerExists = true }) },
            "disabled" => new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new { workerExists = false }) },
            "unrelated-web-service" => new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new { other = true }) },
            _ => throw new HttpRequestException("simulated connection failure")
        });
        await using var factory = new PdmApiFactory().WithWebHostBuilder(builder =>
            builder.ConfigureServices(services => services.AddSingleton<IHttpClientFactory>(probes)));
        using var client = AuthenticatedClient(factory.CreateClient(), "admin", "Administrator");
        var repository = factory.Services.GetRequiredService<IPdmRepository>();
        var settings = await repository.GetSystemSettingsAsync(default);
        const string ready = "http://ready:5199";
        const string disabled = "http://disabled:5199";
        const string offline = "http://offline:5199";
        const string unrelatedService = "http://unrelated-web-service:5199";
        const string secret = "test-status-secret";
        await repository.UpdateSystemSettingsAsync(settings with
        {
            PreviewConversion = new()
            {
                Mode = PreviewConversionMode.Remote,
                Servers =
                [
                    new("可用", ready, ""),
                    new PreviewAgentServer("停用", disabled, secret) { Disabled = true },
                    new("离线", offline, ""),
                    new("其他服务", unrelatedService, "")
                ]
            }
        }, default);

        using var response = await client.GetAsync(Route + "/status");
        response.EnsureSuccessStatusCode();
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
        Assert.DoesNotContain(secret, await response.Content.ReadAsStringAsync());
        var statuses = (await response.Content.ReadFromJsonAsync<StatusView[]>())!.ToDictionary(status => status.AgentUrl);
        Assert.Equal(4, statuses.Count);
        Assert.True(statuses[ready].Connected);
        Assert.True(statuses[ready].WorkerReady);
        Assert.True(statuses[disabled].Connected);
        Assert.False(statuses[disabled].WorkerReady);
        Assert.False(statuses[offline].Connected);
        Assert.False(statuses[offline].WorkerReady);
        Assert.False(statuses[unrelatedService].Connected);
        Assert.All(statuses.Values, status => Assert.NotEqual(default, status.CheckedAt));
        Assert.Contains((disabled + "/health", secret), probes.Requests);
        Assert.True((await repository.GetSystemSettingsAsync(default)).PreviewConversion.Servers.Single(server => server.AgentUrl == disabled).Disabled);
    }

    [Fact]
    public async Task LegacySettingsBecomeIndependentRowsWithoutReturningTokens()
    {
        var probes = new ProbeClient();
        await using var factory = new PdmApiFactory().WithWebHostBuilder(builder =>
            builder.ConfigureServices(services => services.AddSingleton<IHttpClientFactory>(probes)));
        using var client = AuthenticatedClient(factory.CreateClient(), "admin", "Administrator");
        var repository = factory.Services.GetRequiredService<IPdmRepository>();
        var settings = await repository.GetSystemSettingsAsync(default);
        const string original = "http://pc-one:5199";
        const string updated = "http://pc-one-new:5299";
        const string second = "http://pc-two:5199";
        const string secret = "test-legacy-secret";
        await repository.UpdateSystemSettingsAsync(settings with
        {
            PreviewConversion = new() { Mode = PreviewConversionMode.Remote, AgentUrl = original + "/", AgentToken = secret, TimeoutMinutes = 45 }
        }, default);

        var legacy = Assert.Single((await client.GetFromJsonAsync<ServerView[]>(Route))!);
        Assert.Equal(new ServerView(original, original, true, 45, false), legacy);
        var stale = await client.GetFromJsonAsync<PdmSystemSettings>(SettingsRoute);
        Assert.Equal(string.Empty, stale!.PreviewConversion.AgentToken);
        var created = await client.PostAsJsonAsync(Route, new { name = "二号转图", agentUrl = second, agentToken = "test-second-secret", timeoutMinutes = 75, disabled = true });
        created.EnsureSuccessStatusCode();
        Assert.DoesNotContain("test-second-secret", await created.Content.ReadAsStringAsync());

        var duplicate = await client.PostAsJsonAsync(Route, new { name = "相同地址", agentUrl = second + "/", timeoutMinutes = 30 });
        Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);
        var edited = await client.PutAsJsonAsync(Route, new { originalUrl = original, name = "一号转图", agentUrl = updated, timeoutMinutes = 60, disabled = false });
        edited.EnsureSuccessStatusCode();
        Assert.DoesNotContain(secret, await edited.Content.ReadAsStringAsync());
        Assert.Equal(new ServerView("一号转图", updated, true, 60, false), (await edited.Content.ReadFromJsonAsync<ServerView>())!);
        var staleSave = await client.PutAsJsonAsync(SettingsRoute, stale);
        staleSave.EnsureSuccessStatusCode();
        Assert.DoesNotContain(secret, await staleSave.Content.ReadAsStringAsync());
        var rows = (await client.GetFromJsonAsync<ServerView[]>(Route))!;
        Assert.Equal(new[] { 60, 75 }, rows.Select(row => row.TimeoutMinutes));
        Assert.True(rows[1].Disabled);

        var test = await client.PostAsJsonAsync(Route + "/test", new { agentUrl = updated });
        test.EnsureSuccessStatusCode();
        Assert.True((await test.Content.ReadFromJsonAsync<PreviewAgentProbeResult>())!.Ok);
        Assert.Equal((updated + "/health", secret), Assert.Single(probes.Requests));
        var invalidProbe = await client.PostAsJsonAsync(Route + "/test", new { agentUrl = second, originalUrl = updated });
        Assert.Equal(HttpStatusCode.BadRequest, invalidProbe.StatusCode);
        Assert.Single(probes.Requests);

        (await client.PutAsJsonAsync(Route, new { originalUrl = updated, name = "一号转图", agentUrl = updated, agentToken = "", timeoutMinutes = 60, disabled = false })).EnsureSuccessStatusCode();
        (await client.PostAsJsonAsync(Route + "/test", new { agentUrl = updated })).EnsureSuccessStatusCode();
        Assert.Null(probes.Requests.Last().Token);
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync(Route + "?agentUrl=" + Uri.EscapeDataString(updated))).StatusCode);
        Assert.Equal(second, Assert.Single((await client.GetFromJsonAsync<ServerView[]>(Route))!).AgentUrl);
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync(Route + "?agentUrl=" + Uri.EscapeDataString(second))).StatusCode);
        Assert.Empty((await client.GetFromJsonAsync<ServerView[]>(Route))!);
        var conversion = (await repository.GetSystemSettingsAsync(default)).PreviewConversion;
        Assert.True(conversion.AwaitingRegistration);
        Assert.Equal(PreviewConversionMode.Remote, conversion.Mode);
        Assert.Empty(conversion.GetConfiguredServers());
    }

    [Fact]
    public async Task ManagementAndProbeRespectPermissionAndServerCompany()
    {
        await using var factory = new PdmApiFactory();
        using var admin = AuthenticatedClient(factory.CreateClient(), "admin", "Administrator");
        using var viewer = AuthenticatedClient(factory.CreateClient(), "viewer", "ProductionViewer");
        var repository = factory.Services.GetRequiredService<IPdmRepository>();
        var settings = await repository.GetSystemSettingsAsync(default);
        const string elsewhere = "http://other-company:5199";
        await repository.UpdateSystemSettingsAsync(settings with
        {
            PreviewConversion = new()
            {
                Mode = PreviewConversionMode.Remote, AgentUrl = elsewhere, AgentToken = "test-company-secret",
                Servers = [new("另一公司服务器", elsewhere, "test-company-secret", CompanyId: Guid.NewGuid())]
            }
        }, default);
        var row = new { originalUrl = elsewhere, name = "转图服务器", agentUrl = elsewhere, timeoutMinutes = 30 };
        var delete = Route + "?agentUrl=" + Uri.EscapeDataString(elsewhere);
        Assert.Empty((await admin.GetFromJsonAsync<ServerView[]>(Route))!);
        Assert.Empty((await admin.GetFromJsonAsync<StatusView[]>(Route + "/status"))!);
        Assert.DoesNotContain(elsewhere, await admin.GetStringAsync(SettingsRoute));
        Assert.Equal(HttpStatusCode.NotFound, (await admin.PutAsJsonAsync(Route, row)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.DeleteAsync(delete)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.PostAsJsonAsync(Route + "/test", row)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.GetAsync(Route)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.GetAsync(Route + "/status")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PostAsJsonAsync(Route, row)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PutAsJsonAsync(Route, row)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.DeleteAsync(delete)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PostAsJsonAsync(Route + "/test", row)).StatusCode);
        Assert.Equal(elsewhere, Assert.Single((await repository.GetSystemSettingsAsync(default)).PreviewConversion.Servers).AgentUrl);
    }

    [Fact]
    public async Task VerifiedAddressUpdatesAreScopedAndPreserveDisabledState()
    {
        var probes = new ProofHandler();
        await using var factory = new PdmApiFactory().WithWebHostBuilder(builder =>
            builder.ConfigureServices(services => services.AddSingleton<IHttpClientFactory>(probes)));
        using var admin = AuthenticatedClient(factory.CreateClient(), "admin", "Administrator");
        using var viewer = AuthenticatedClient(factory.CreateClient(), "viewer", "ProductionViewer");
        var repo = factory.Services.GetRequiredService<IPdmRepository>();
        var settings = await repo.GetSystemSettingsAsync(default);
        const string first = "http://10.0.0.31:5199", moved = "http://10.0.0.43:5299", other = "http://10.0.0.52:5199";
        await repo.UpdateSystemSettingsAsync(settings with { PreviewConversion=new() { Mode=PreviewConversionMode.Remote,
            Servers=[new PreviewAgentServer("原机",first,ProofHandler.Secret,60){ Disabled=true },
                new("他公司",other,"other", CompanyId:Guid.NewGuid())] } },default);
        var data=new { agentId=probes.Id, agentUrl=first, previousUrl=first, name="主机", agentToken="",
            timeoutMinutes=45, automatic=true };
        var path = Route + "/sync";
        Assert.Equal(HttpStatusCode.Forbidden,(await viewer.PostAsJsonAsync(path,data)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest,(await admin.PostAsJsonAsync(path,data with {agentUrl="http://127.0.0.1"})).StatusCode);
        Assert.Equal(0,probes.Count);
        Assert.Equal(HttpStatusCode.NotFound,(await admin.PostAsJsonAsync(path,data with {agentUrl=other,previousUrl=other})).StatusCode);
        probes.Wrong = true;
        Assert.Equal(HttpStatusCode.Conflict,(await admin.PostAsJsonAsync(path,data)).StatusCode);
        probes.Wrong = false;
        (await admin.PostAsJsonAsync(path,data)).EnsureSuccessStatusCode();
        var changed = await admin.PostAsJsonAsync(path,data with {agentUrl=moved});
        changed.EnsureSuccessStatusCode();
        Assert.DoesNotContain(ProofHandler.Secret,await changed.Content.ReadAsStringAsync());
        Assert.Equal(new ServerView("原机",moved,true,60,true),Assert.Single((await admin.GetFromJsonAsync<ServerView[]>(Route))!));
        Assert.Equal(HttpStatusCode.Conflict,(await admin.PostAsJsonAsync(path,data with {agentUrl="http://10.0.0.9:5199"})).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict,(await admin.PostAsJsonAsync(path,data with {agentUrl=other,previousUrl=moved})).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,(await viewer.PostAsJsonAsync(path,data with {agentUrl=moved})).StatusCode);
        (await admin.DeleteAsync(Route+"?agentUrl="+Uri.EscapeDataString(moved))).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.NotFound,(await admin.PostAsJsonAsync(path,data)).StatusCode);
        (await admin.PostAsJsonAsync(path,data with {automatic=false, agentToken=ProofHandler.Secret})).EnsureSuccessStatusCode();
        Assert.Equal(probes.Id,(await repo.GetSystemSettingsAsync(default)).PreviewConversion.Servers.Single(s=>s.AgentUrl==first).AgentId);
    }

    [Fact]
    public async Task WorkbenchOnlyReturnsAuthenticatedMetricsToManagersForVisibleEnabledHosts()
    {
        var probes = new MonitorHandler();
        await using var factory = new PdmApiFactory().WithWebHostBuilder(builder =>
            builder.ConfigureServices(services => services.AddSingleton<IHttpClientFactory>(probes)));
        using var admin = AuthenticatedClient(factory.CreateClient(), "admin", "Administrator");
        using var viewer = AuthenticatedClient(factory.CreateClient(), "viewer", "ProductionViewer");
        var repo = factory.Services.GetRequiredService<IPdmRepository>();
        var settings = await repo.GetSystemSettingsAsync(default);
        PreviewAgentServer Host(string name) => new(name, "http://" + name, ProofHandler.Secret) {AgentId=probes.Id};
        await repo.UpdateSystemSettingsAsync(settings with { PreviewConversion=new() { Mode=PreviewConversionMode.Remote,
            Servers=[Host("primary"),Host("tampered"), Host("old") with {AgentId=null}, Host("offline"),
                Host("disabled") with {Disabled=true},Host("other") with {CompanyId=Guid.NewGuid()}] } },default);
        const string path = "/api/preview-workbench";
        Assert.Equal(HttpStatusCode.Unauthorized,(await factory.CreateClient().GetAsync(path)).StatusCode);
        var response = await admin.GetStringAsync(path);
        Assert.DoesNotContain(ProofHandler.Secret,response);
        Assert.DoesNotContain("secret-file",response);
        var servers = JsonDocument.Parse(response).RootElement.GetProperty("servers").EnumerateArray()
            .ToDictionary(row=>row.GetProperty("name").GetString()!);
        Assert.Equal(5,servers.Count);
        Assert.Equal(27,servers["primary"].GetProperty("monitor").GetProperty("succeeded").GetInt32());
        Assert.Equal("已停用",servers["disabled"].GetProperty("state").GetString());
        Assert.Equal("离线",servers["offline"].GetProperty("state").GetString());
        foreach(var key in new[]{"old","tampered"})
            Assert.False(servers[key].TryGetProperty("monitor",out var value) && value.ValueKind != JsonValueKind.Null);
        Assert.Equal(4,probes.Count);
        Assert.Equal(3,probes.Signed);
        var basic = await viewer.GetStringAsync(path);
        Assert.DoesNotContain("succeeded",basic);
        Assert.DoesNotContain(servers["primary"].GetProperty("key").GetString()!,basic);
        Assert.Equal(8,probes.Count);
        Assert.Equal(3,probes.Signed);
    }

    private sealed class MonitorHandler : HttpMessageHandler, IHttpClientFactory
    {
        internal string Id = Guid.NewGuid().ToString("N");
        internal int Count, Signed;
        public HttpClient CreateClient(string name) => new(this,false);
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken token)
        {
            Interlocked.Increment(ref Count);
            Assert.DoesNotContain(ProofHandler.Secret, request.Headers.ToString());
            var host = request.RequestUri!.Host;
            Assert.DoesNotContain(host,new[]{"other","disabled"});
            var body = JsonSerializer.Serialize(new {Succeeded=27, File="secret-file"});
            string? signature = null;
            if(request.Headers.TryGetValues(PlmHttpContract.MonitorNonce,out var values))
            {
                var nonce=values.Single();
                var proof=request.Headers.GetValues(PlmHttpContract.MonitorAuth).Single();
                Assert.True(PlmHttpContract.MonitorRequestValid(ProofHandler.Secret,Id,nonce,proof,DateTimeOffset.UtcNow));
                Assert.False(PlmHttpContract.MonitorRequestValid(ProofHandler.Secret,Id,nonce,proof,DateTimeOffset.UtcNow.AddMinutes(2)));
                Interlocked.Increment(ref Signed);
                signature=PlmHttpContract.MonitorSignature(ProofHandler.Secret,Id,nonce,body);
            }
            if(host=="offline") throw new HttpRequestException();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) {Content=JsonContent.Create(new {
                workerExists=true, monitor=host=="tampered" ? body+" " : body, monitorSignature=signature })});
        }
    }

    [Fact]
    public async Task PasswordlessHostRequiresCompanyApprovalAndLiveProof()
    {
        var probes = new ProofHandler();
        await using var factory = new PdmApiFactory().WithWebHostBuilder(builder =>
            builder.ConfigureServices(services => services.AddSingleton<IHttpClientFactory>(probes)));
        using var admin = AuthenticatedClient(factory.CreateClient(), "admin", "Administrator");
        using var viewer = AuthenticatedClient(factory.CreateClient(), "viewer", "ProductionViewer");
        using var agent = factory.CreateClient();
        var repository = factory.Services.GetRequiredService<IPdmRepository>();
        const string inbox = Route + "/requests";
        const string endpoint = Route + "/enroll";
        const string address = "http://192.168.12.45:5199";
        var company = (await admin.GetFromJsonAsync<JsonElement>(inbox)).GetProperty("company").GetString()!;
        Assert.Equal(HttpStatusCode.Unauthorized, (await agent.GetAsync(inbox)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.GetAsync(inbox)).StatusCode);
        var attempt = Guid.NewGuid().ToString("N");
        var watch = System.Diagnostics.Stopwatch.StartNew();
        async Task<JsonElement> Send(string url, string scope, string? envelope = null)
        {
            var proof = PlmHttpContract.EnrollmentProof(ProofHandler.Secret, probes.Id, url, "免登录主机", 30, scope, attempt);
            var res = await agent.PostAsJsonAsync(endpoint, new { agentId = probes.Id, name = "免登录主机", agentUrl = url,
                timeoutMinutes = 30, company = scope, attempt, proof, envelope });
            res.EnsureSuccessStatusCode();
            return await res.Content.ReadFromJsonAsync<JsonElement>();
        }
        async Task<JsonElement[]> Requests()
        {
            var body = await admin.GetStringAsync(inbox);
            Assert.DoesNotContain(ProofHandler.Secret, body);
            Assert.DoesNotContain("envelope", body);
            return JsonSerializer.Deserialize<JsonElement>(body).GetProperty("requests").EnumerateArray().ToArray();
        }
        var key = await Send(address, company);
        Assert.Equal("key", key.GetProperty("state").GetString());
        using var rsa = System.Security.Cryptography.RSA.Create();
        rsa.ImportParameters(new System.Security.Cryptography.RSAParameters {
            Modulus = key.GetProperty("modulus").GetBytesFromBase64(), Exponent = key.GetProperty("exponent").GetBytesFromBase64() });
        string Seal() => Convert.ToBase64String(rsa.Encrypt(Encoding.UTF8.GetBytes(ProofHandler.Secret),
            System.Security.Cryptography.RSAEncryptionPadding.OaepSHA256));
        var other = Guid.NewGuid().ToString();
        await Send(address, other, Seal());
        Assert.Empty(await Requests());
        Assert.Equal("pending", (await Send(address, company, Seal())).GetProperty("state").GetString());
        await Send(address, company);
        Assert.Equal(0, probes.Count);
        var id = Assert.Single(await Requests()).GetProperty("id").GetGuid();
        Assert.DoesNotContain((await repository.GetSystemSettingsAsync(default)).PreviewConversion.GetConfiguredServers(), x => x.AgentId == probes.Id);
        string Decide(bool allow) => inbox + "/" + id + "?approve=" + allow;
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PostAsync(Decide(true), null)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await agent.PostAsync(Decide(true), null)).StatusCode);
        (await admin.PostAsync(Decide(false), null)).EnsureSuccessStatusCode();
        Assert.Equal("rejected", (await Send(address, company)).GetProperty("state").GetString());
        Assert.Empty(await Requests());
        attempt = Guid.NewGuid().ToString("N");
        await Send(address, company);
        id = Assert.Single(await Requests()).GetProperty("id").GetGuid();
        probes.Wrong = true;
        Assert.Equal(HttpStatusCode.Conflict, (await admin.PostAsync(Decide(true), null)).StatusCode);
        Assert.Single(await Requests());
        probes.Wrong = false;
        var results = await Task.WhenAll(admin.PostAsync(Decide(true), null), admin.PostAsync(Decide(true), null));
        Assert.Single(results, r => r.IsSuccessStatusCode);
        Assert.Empty(await Requests());
        Assert.Equal("approved", (await Send(address, company)).GetProperty("state").GetString());
        Assert.Equal("conflict", (await Send(address, other)).GetProperty("state").GetString());
        var approved = Assert.Single((await repository.GetSystemSettingsAsync(default)).PreviewConversion.GetConfiguredServers(), x => x.AgentId == probes.Id);
        Assert.Equal(Guid.Parse(company), approved.CompanyId);
        (await admin.PutAsJsonAsync(Route, new {originalUrl = address, agentUrl = address, name = "停用测试", timeoutMinutes = 30, disabled = true})).EnsureSuccessStatusCode();
        const string moved = "http://192.168.12.46:5199";
        Assert.Equal("disabled", (await Send(moved, company)).GetProperty("state").GetString());
        var current = (await repository.GetSystemSettingsAsync(default)).PreviewConversion;
        Assert.Equal(moved, Assert.Single(current.GetConfiguredServers(), x => x.AgentId == probes.Id).AgentUrl);
        Assert.DoesNotContain(current.GetEnabledServers(Guid.Parse(company)), x => x.AgentId == probes.Id);
        var before = watch.ElapsedMilliseconds;
        for (int i = 0; i < 30; ++i) await Send(moved, company);
        Console.WriteLine($"接入、驳回、重提、审批和迁移 {before} ms，30 次已登记核验 {watch.ElapsedMilliseconds - before} ms");
        (await admin.DeleteAsync(Route + "?agentUrl=" + Uri.EscapeDataString(moved))).EnsureSuccessStatusCode();
        Assert.Equal("key", (await Send(moved, company)).GetProperty("state").GetString());
        Assert.Empty(await Requests());
    }

    private sealed class ProofHandler : HttpMessageHandler, IHttpClientFactory
    {
        internal const string Secret="test-preview-only-32-characters-or-more";
        internal readonly string Id=Guid.NewGuid().ToString("N");
        internal bool Wrong;
        internal int Count;
        public HttpClient CreateClient(string name) => new(this,false);
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken token)
        {
            Count++;
            Assert.False(request.Headers.Contains(PreviewAgentProtocol.TokenHeader));
            Assert.Equal("/identity",request.RequestUri!.AbsolutePath);
            var nonce=request.Headers.GetValues(Upton.Pdm.Protocol.PlmHttpContract.AgentChallenge).Single();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) {Content=new StringContent(
                Upton.Pdm.Protocol.PlmHttpContract.PreviewProof(Secret,nonce,Wrong ? "other" : Id,request.RequestUri.GetLeftPart(UriPartial.Authority)))});
        }
    }

    private static HttpClient AuthenticatedClient(HttpClient client, string username, string role)
    {
        var token = new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken("upton-pdm", "upton-pdm-clients",
            [new Claim(ClaimTypes.Name, username), new Claim(ClaimTypes.Role, role)], expires: DateTime.UtcNow.AddMinutes(10),
            signingCredentials: new SigningCredentials(new SymmetricSecurityKey(Encoding.UTF8.GetBytes("development-only-pdm-signing-key-2026")), SecurityAlgorithms.HmacSha256)));
        client.DefaultRequestHeaders.Authorization = new("Bearer", token);
        return client;
    }

    private sealed record ServerView(string Name, string AgentUrl, bool HasToken, int TimeoutMinutes, bool Disabled);
    private sealed record StatusView(string AgentUrl, bool Connected, bool WorkerReady, DateTimeOffset CheckedAt, string Message);

    private sealed class ProbeClient(Func<Uri, HttpResponseMessage>? respond = null) : IHttpClientFactory
    {
        public ConcurrentQueue<(string Url, string? Token)> Requests { get; } = new();

        public HttpClient CreateClient(string name) => new(new ProbeHandler(Requests, respond));

        private sealed class ProbeHandler(ConcurrentQueue<(string Url, string? Token)> requests, Func<Uri, HttpResponseMessage>? respond) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                requests.Enqueue((request.RequestUri!.AbsoluteUri, request.Headers.TryGetValues(PreviewAgentProtocol.TokenHeader, out var tokens) ? tokens.Single() : null));
                return Task.FromResult(respond?.Invoke(request.RequestUri) ??
                    new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new { machine = "测试服务器", workerExists = true }) });
            }
        }
    }
}
