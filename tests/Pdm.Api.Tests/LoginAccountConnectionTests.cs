using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Reflection;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using MySqlConnector;
using Upton.Pdm.Api;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;
using Upton.Pdm.Infrastructure;

namespace Upton.Pdm.Api.Tests;

public sealed class LoginAccountConnectionTests
{
    [Fact]
    public async Task AccountLookupConnectionTimeoutIsRetryableAndDoesNotChangeSessionOrPermissions()
    {
        using var stalledHandshake = new TcpListener(IPAddress.Loopback, 0);
        stalledHandshake.Start();
        var port = ((IPEndPoint)stalledHandshake.LocalEndpoint).Port;
        var repository = new InMemoryPdmRepository(TimeProvider.System);
        var proxy = DispatchProxy.Create<IPdmRepository, AccountLookupProxy>();
        var injection = (AccountLookupProxy)proxy;
        injection.Repository = repository;
        injection.Port = port;
        await using var factory = CreateFactory(proxy);
        using var client = factory.CreateClient();
        var passwords = factory.Services.GetRequiredService<IPasswordService>();
        const string username = "account-lookup-qa";
        const string password = "Password1";
        var user = new UserAccount(Guid.NewGuid(), username, "身份数据库故障验收", passwords.Hash(password), UserRole.Engineer, true);
        await repository.CreateUserAsync(user, default);
        var browser = Guid.NewGuid().ToString("N");
        using var denied = await client.PostAsJsonAsync("/api/auth/login", new { username, password = "wrong", clientInstanceId = browser, clientType = "web" });
        Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);
        using var login = await client.PostAsJsonAsync("/api/auth/login", new { username, password, clientInstanceId = browser, clientType = "web" });
        login.EnsureSuccessStatusCode();
        var session = (await login.Content.ReadFromJsonAsync<LoginResponse>())!;
        client.DefaultRequestHeaders.Authorization = new("Bearer", session.AccessToken);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/auth/me")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/login-security")).StatusCode);

        injection.TimedOutUser = username;
        injection.FailuresRemaining = 1;
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/auth/me")).StatusCode);
        Assert.Equal(1, injection.Timeouts);
        injection.FailuresRemaining = 2;
        using var unavailable = await client.GetAsync("/api/auth/me");
        Assert.Equal(3, injection.Timeouts);
        var response = await unavailable.Content.ReadAsStringAsync();
        Assert.True(unavailable.StatusCode == HttpStatusCode.ServiceUnavailable,
            $"HTTP {(int)unavailable.StatusCode}; driver={injection.ErrorCode}, transient={injection.IsTransient}; {response}");
        using var message = JsonDocument.Parse(response);
        Assert.Equal("PLM暂时无法核对登录会话，请稍后重试。", message.RootElement.GetProperty("title").GetString());
        Assert.DoesNotContain("Connect Timeout", response);
        Assert.False(unavailable.Headers.Contains("X-UPLM-Session-Final"));
        injection.TransportFailure = () => new SocketException((int)SocketError.ConnectionReset);
        injection.FailuresRemaining = 1;
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/auth/me")).StatusCode);
        Assert.Equal(0, injection.FailuresRemaining);
        injection.TransportFailure = () => new IOException("read failure", new SocketException((int)SocketError.ConnectionReset));
        injection.FailuresRemaining = 2;
        using var disconnected = await client.GetAsync("/api/auth/me");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, disconnected.StatusCode);
        Assert.Equal(0, injection.FailuresRemaining);
        using var detail = JsonDocument.Parse(await disconnected.Content.ReadAsStringAsync());
        Assert.Equal("PLM暂时无法核对登录会话，请稍后重试。", detail.RootElement.GetProperty("title").GetString());
        Assert.False(disconnected.Headers.Contains("X-UPLM-Session-Final"));
        injection.TimedOutUser = null;
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/auth/me")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/login-security")).StatusCode);
        await repository.UpdateUserAsync(username, user.DisplayName, user.Role, user.EffectiveRoleCode, user.EffectiveRoleCodes, false, default);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/auth/me")).StatusCode);
    }

    [Fact]
    public async Task CompanyScopeReadTimeoutReturnsRetryableChinese503AndNeverRunsTheRoleDirectoryBeforeValidation()
    {
        using var stalled = new TcpListener(IPAddress.Loopback, 0);
        stalled.Start();
        var repo = new InMemoryPdmRepository(TimeProvider.System);
        var proxy = DispatchProxy.Create<IPdmRepository, AccountLookupProxy>();
        var injection = (AccountLookupProxy)proxy;
        injection.Repository = repo;
        injection.Port = ((IPEndPoint)stalled.LocalEndpoint).Port;
        await using var factory = CreateFactory(proxy);
        using var client = factory.CreateClient();
        var passwords = factory.Services.GetRequiredService<IPasswordService>();
        const string username = "company-scope-qa", password = "Password1";
        var org = (await repo.GetOrganizationDirectoryAsync(default)).Organizations.First(o => o.IsActive).Id;
        var actor = new UserAccount(Guid.NewGuid(), username, "公司范围核对验收", passwords.Hash(password), UserRole.Engineer, true, CompanyId: org);
        await repo.CreateUserAsync(actor, default);
        await ApiTestAuthorization.GrantRoleAsync(repo, actor.EffectiveRoleCode, PermissionCodes.RoleSettingsView);
        using var login = await client.PostAsJsonAsync("/api/auth/login", new { username, password, clientInstanceId = Guid.NewGuid().ToString("N"), clientType = "web" });
        login.EnsureSuccessStatusCode();
        client.DefaultRequestHeaders.Authorization = new("Bearer", (await login.Content.ReadFromJsonAsync<LoginResponse>())!.AccessToken);
        const string path = "/api/role-permissions";
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(path)).StatusCode);
        var reads = injection.RoleDirectoryReads;
        injection.ScopeUser = username;
        foreach (var method in new[] { HttpMethod.Get, HttpMethod.Head })
        {
            var attempts = injection.ScopeAttempts;
            using var request = new HttpRequestMessage(method, path);
            using var unavailable = await client.SendAsync(request);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, unavailable.StatusCode);
            if (method == HttpMethod.Get)
            {
                using var body = JsonDocument.Parse(await unavailable.Content.ReadAsStringAsync());
                Assert.Equal("暂时无法读取当前公司的权限范围，请稍后重试。", body.RootElement.GetProperty("title").GetString());
            }
            Assert.Equal(attempts + 1, injection.ScopeAttempts);
            Assert.Equal(reads, injection.RoleDirectoryReads);
            Assert.False(unavailable.Headers.Contains("X-UPLM-Session-Final"));
        }
        using (var cancellation = new CancellationTokenSource())
        {
            var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            injection.ScopeStarted = pending;
            var attempts = injection.ScopeAttempts;
            var request = client.GetAsync(path, cancellation.Token);
            await pending.Task.WaitAsync(TimeSpan.FromSeconds(10));
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request);
            Assert.Equal(attempts + 1, injection.ScopeAttempts);
            Assert.Equal(reads, injection.RoleDirectoryReads);
        }
        injection.TransportFailure = () => new SocketException((int)SocketError.ConnectionReset);
        using var reset = await client.GetAsync(path);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, reset.StatusCode);
        using var detail = JsonDocument.Parse(await reset.Content.ReadAsStringAsync());
        Assert.Equal("暂时无法读取当前公司的权限范围，请稍后重试。", detail.RootElement.GetProperty("title").GetString());
        Assert.Equal(reads, injection.RoleDirectoryReads);
        Assert.False(reset.Headers.Contains("X-UPLM-Session-Final"));
        injection.TransportFailure = null;
        var beforeWrite = injection.ScopeAttempts;
        var profile = new { nickname = "隔离测试", gender = "unspecified" };
        using var blockedWrite = await client.PutAsJsonAsync("/api/auth/profile", profile);
        Assert.False(blockedWrite.IsSuccessStatusCode);
        Assert.NotEqual(HttpStatusCode.ServiceUnavailable, blockedWrite.StatusCode);
        Assert.Equal(beforeWrite + 1, injection.ScopeAttempts);
        Assert.Equal(0, injection.ProfileWrites);
        injection.ScopeUser = null;
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(path)).StatusCode);
        Assert.Equal(reads + 1, injection.RoleDirectoryReads);
        using var ownProfile = await client.PutAsJsonAsync("/api/auth/profile", profile);
        Assert.Equal(HttpStatusCode.OK, ownProfile.StatusCode);
        Assert.Equal(1, injection.ProfileWrites);
        client.DefaultRequestHeaders.Add("X-Company-Id", Guid.NewGuid().ToString());
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(path)).StatusCode);
        client.DefaultRequestHeaders.Remove("X-Company-Id");
        var previous = await repo.GetAuthorizationSettingsAsync(default);
        await repo.SaveAuthorizationSettingsAsync(previous with { Templates = previous.Templates.Select(t => t.RoleCode == actor.EffectiveRoleCode
            ? t with { Grants = t.Grants.Where(g => g.Permission != PermissionCodes.RoleSettingsView).ToArray() } : t).ToArray() }, previous.Revision, default);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(path)).StatusCode);
        await repo.UpdateUserAsync(username, actor.DisplayName, actor.Role, actor.EffectiveRoleCode, actor.EffectiveRoleCodes, false, default);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(path)).StatusCode);
    }

    private static WebApplicationFactory<Program> CreateFactory(IPdmRepository proxy) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseContentRoot(AppContext.BaseDirectory);
            builder.UseEnvironment("Development");
            builder.ConfigureLogging(logging => logging.ClearProviders().AddConsole());
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IPdmRepository>();
                services.AddSingleton(proxy);
                services.AddDataProtection().UseEphemeralDataProtectionProvider();
                services.RemoveAll<IPersistentSessionTokenService>();
                services.AddSingleton<IPersistentSessionTokenService, TestPersistentSessionTokenService>();
                foreach (var entry in services.Where(item => item.ServiceType == typeof(IHostedService)).ToArray())
                    services.Remove(entry);
            });
        });

    public class AccountLookupProxy : DispatchProxy
    {
        public IPdmRepository Repository { get; set; } = null!;
        public int Port { get; set; }
        public string? TimedOutUser { get; set; }
        public int FailuresRemaining { get; set; }
        public int Timeouts { get; private set; }
        public MySqlErrorCode ErrorCode { get; private set; }
        public bool IsTransient { get; private set; }
        public string? ScopeUser { get; set; }
        public int ScopeAttempts { get; private set; }
        public int RoleDirectoryReads { get; private set; }
        public int ProfileWrites { get; private set; }
        public TaskCompletionSource? ScopeStarted { get; set; }
        public Func<Exception>? TransportFailure { get; set; }

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (method!.Name == nameof(IPdmRepository.FindUserAsync) && args![0] is string username && username == TimedOutUser && FailuresRemaining > 0)
            {
                FailuresRemaining--;
                return WaitForConnectionTimeoutAsync<UserAccount>((CancellationToken)args[1]!);
            }
            if (method.Name == nameof(IPdmRepository.GetUserCompanyScopeAsync) && args![0] is string scopeUsername && scopeUsername == ScopeUser)
            {
                ScopeAttempts++;
                ScopeStarted?.TrySetResult();
                return WaitForConnectionTimeoutAsync<UserCompanyScope>((CancellationToken)args[1]!);
            }
            if (method.Name == nameof(IPdmRepository.GetRolePermissionDirectoryAsync)) RoleDirectoryReads++;
            if (method.Name == nameof(IPdmRepository.UpdateUserProfileAsync)) ProfileWrites++;
            return method.Invoke(Repository, args);
        }

        private async Task<T?> WaitForConnectionTimeoutAsync<T>(CancellationToken ct) where T : class
        {
            if (TransportFailure is { } failure) throw failure();
            await using var connection = new MySqlConnection($"Server=127.0.0.1;Port={Port};User ID=qa;SslMode=None;Pooling=false;Connection Timeout=1");
            try { await connection.OpenAsync(ct); }
            catch (MySqlException error)
            {
                Timeouts++;
                ErrorCode = error.ErrorCode;
                IsTransient = error.IsTransient;
                throw;
            }
            throw new InvalidOperationException("隔离握手等待意外连通。");
        }
    }
}
