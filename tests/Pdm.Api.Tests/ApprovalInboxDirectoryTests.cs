using System.Collections.Concurrent;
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

public sealed class ApprovalInboxDirectoryTests
{
    [Fact]
    public async Task ApprovalInboxesUseCompanyHeadersWithoutDocumentStatistics()
    {
        var repository = new InMemoryPdmRepository(TimeProvider.System);
        IPdmRepository proxy = DispatchProxy.Create<IInboxRepository, DirectoryRepositoryProxy>();
        var requests = (DirectoryRepositoryProxy)proxy;
        requests.Repository = repository;
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseContentRoot(AppContext.BaseDirectory);
            builder.UseEnvironment("Development");
            builder.ConfigureLogging(logging => logging.ClearProviders().AddConsole());
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IPdmRepository>();
                services.AddSingleton(proxy);
                // 项目工作状态由同一套内存数据提供，不能将统计调用的代理强转为实体仓库。
                services.RemoveAll<IProjectPlanningRepository>();
                services.AddSingleton<IProjectPlanningRepository>(new InMemoryProjectPlanningRepository(repository));
                services.AddSingleton(repository.ProjectFiles);
                services.AddDataProtection().UseEphemeralDataProtectionProvider();
                services.RemoveAll<IPersistentSessionTokenService>();
                services.AddSingleton<IPersistentSessionTokenService, TestPersistentSessionTokenService>();
                foreach (var entry in services.Where(item => item.ServiceType == typeof(IHostedService)).ToArray()) services.Remove(entry);
            });
        });
        using var client = factory.CreateClient();
        var company = Guid.Parse("70000000-0000-0000-0000-000000000001");
        var projects = (ConcurrentDictionary<Guid, Project>)typeof(InMemoryPdmRepository)
            .GetField("projects", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(repository)!;
        var first = projects.Values.Single() with { Code = "P-QA-INBOX-1", OrganizationId = company };
        var second = first with { Id = Guid.NewGuid(), Code = "P-QA-INBOX-2" };
        var otherCompany = first with { Id = Guid.NewGuid(), OrganizationId = Guid.NewGuid(), Code = "P-QA-FOREIGN" };
        foreach (var project in new[] { first, second, otherCompany }) projects[project.Id] = project;

        var passwordHash = factory.Services.GetRequiredService<IPasswordService>().Hash("Password1");
        await repository.CreateUserAsync(new(Guid.NewGuid(), "qa-inbox", "待办授权验收", passwordHash, UserRole.Engineer, true,
            RoleCode: "developer", CompanyId: company), default);
        await ApiTestAuthorization.GrantRoleAsync(repository, "developer", PermissionCodes.ReleaseNodeApprove, AuthorizationActions.BusinessNotifications);
        await repository.CreateUserAsync(new(Guid.NewGuid(), "qa-system", "系统通知验收", passwordHash, UserRole.Administrator, true,
            CompanyId: company), default);

        var now = DateTimeOffset.UtcNow;
        PendingApprovalTask NewTask(string actor, DateTimeOffset at) => new(Guid.NewGuid(), Guid.NewGuid(), "QA", ApprovalStage.ProcessReview,
            ReleasePackageState.ProcessReview, actor, at);
        var later = NewTask("qa-inbox", now) with { SubmittedBy = "qa-inbox" };
        var earlier = NewTask("qa-inbox", now.AddMinutes(-1));
        await repository.AppendAuditAsync(new AuditEntry(Guid.NewGuid(), now, "qa-inbox", "release-package.resubmit", "ReleasePackage", earlier.ReleasePackageId.ToString(), ""), default);
        requests.Tasks[first.Id] = [later, NewTask("outside", now)];
        requests.Tasks[second.Id] = [earlier];
        requests.Tasks[otherCompany.Id] = [NewTask("qa-inbox", now.AddMinutes(-2))];

        async Task Authenticate(string username)
        {
            client.DefaultRequestHeaders.Authorization = null;
            using var reply = await client.PostAsJsonAsync("/api/auth/login", new {
                username, password = "Password1", clientInstanceId = Guid.NewGuid().ToString("N"), clientType = "web"
            });
            reply.EnsureSuccessStatusCode();
            client.DefaultRequestHeaders.Authorization = new("Bearer", (await reply.Content.ReadFromJsonAsync<LoginResponse>())!.AccessToken);
        }

        await Authenticate("qa-inbox");
        requests.FailFullRead = true;
        var inbox = await client.GetFromJsonAsync<JsonElement[]>("/api/approval-tasks/mine")
            ?? throw new InvalidOperationException("未收到待办列表。");
        Assert.All(inbox, row => {
            Assert.Equal("待办授权验收", row.GetProperty("initiatorName").GetString());
            Assert.False(row.TryGetProperty("submitter", out _));
        });
        Assert.Equal(new[] { earlier.Id, later.Id }, inbox.Select(item => item.GetProperty("id").GetGuid()));
        Assert.All(inbox, item => Assert.True(item.GetProperty("canDecide").GetBoolean()));
        Assert.Equal(new[] { second.Code, first.Code }, inbox.Select(item => item.GetProperty("projectCode").GetString()));
        Assert.Equal(new[] { first.Id, second.Id }.Order(), requests.VisitedProjects.Order());
        Assert.Equal(1, requests.PendingBatches);
        var validation = "/api/validation-plan-approval-tasks/mine";
        var quality = "/api/quality/validation-plan-approval-tasks/mine";
        Assert.Empty((await client.GetFromJsonAsync<JsonElement[]>(validation))!);
        Assert.Empty((await client.GetFromJsonAsync<JsonElement[]>(quality))!);
        // 发布待办按公司项目头核对签批人，验证和质量待办为空时不需要再查项目。
        Assert.Equal(1, requests.HeaderReads);
        Assert.Equal(0, requests.DirectoryReads);
        Assert.Equal(0, requests.FullReads);

        await Authenticate("qa-system");
        Assert.Empty((await client.GetFromJsonAsync<JsonElement[]>("/api/approval-tasks/mine"))!);
        Assert.Empty((await client.GetFromJsonAsync<JsonElement[]>(validation))!);
        Assert.Empty((await client.GetFromJsonAsync<JsonElement[]>(quality))!);
        Assert.Equal(2, requests.HeaderReads);
        Assert.Equal(0, requests.DirectoryReads);
        Assert.Equal(0, requests.FullReads);
        Assert.Equal(2, requests.PendingBatches);

        await Authenticate("qa-inbox");
        requests.FailFullRead = false;
        requests.ProjectErrors.Enqueue(new SocketException((int)SocketError.ConnectionReset));
        var loaded = await client.GetFromJsonAsync<JsonElement[]>("/api/projects");
        Assert.Equal(new[] { first.Id, second.Id }.Order(), loaded!.Select(project => project.GetProperty("id").GetGuid()).Order());
        Assert.Equal(2, requests.FullReads);
        requests.PendingErrors.Enqueue(DatabaseFailure(MySqlErrorCode.UnableToConnectToHost));
        var recovered = await client.GetFromJsonAsync<JsonElement[]>("/api/approval-tasks/mine");
        Assert.Equal(new[] { earlier.Id, later.Id }, recovered!.Select(item => item.GetProperty("id").GetGuid()));
        Assert.Equal(4, requests.PendingBatches);
        Assert.Equal(4, requests.HeaderReads);
        Assert.Equal(0, requests.DirectoryReads);
        Assert.DoesNotContain(otherCompany.Id, requests.VisitedProjects);

        requests.ProjectErrors.Enqueue(new SocketException((int)SocketError.ConnectionReset));
        requests.ProjectErrors.Enqueue(DatabaseFailure(MySqlErrorCode.UnableToConnectToHost));
        using var unavailable = await client.GetAsync("/api/projects");
        Assert.Equal(System.Net.HttpStatusCode.ServiceUnavailable, unavailable.StatusCode);
        var problem = await unavailable.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Contains("稍后刷新", problem.GetProperty("detail").GetString());
        Assert.DoesNotContain("raw-diagnostic", problem.ToString());
        Assert.Equal(4, requests.FullReads);

        requests.PendingErrors.Enqueue(DatabaseFailure(MySqlErrorCode.CommandTimeoutExpired));
        using var timeout = await client.GetAsync("/api/approval-tasks/mine");
        Assert.Equal(System.Net.HttpStatusCode.ServiceUnavailable, timeout.StatusCode);
        Assert.Equal(5, requests.PendingBatches);
        requests.PendingErrors.Enqueue(new UnauthorizedAccessException("权限已变化"));
        using var denied = await client.GetAsync("/api/approval-tasks/mine");
        Assert.Equal(System.Net.HttpStatusCode.Forbidden, denied.StatusCode);
        Assert.Equal(6, requests.PendingBatches);
    }

    private static MySqlException DatabaseFailure(MySqlErrorCode code) => (MySqlException)typeof(MySqlException)
        .GetConstructor(BindingFlags.Instance | BindingFlags.NonPublic, null, [typeof(MySqlErrorCode), typeof(string)], null)!
        .Invoke([code, "raw-diagnostic"]);

    public interface IInboxRepository : IPdmRepository, IReleaseReviewStore, IProjectApplicationRepository { }

    public class DirectoryRepositoryProxy : DispatchProxy
    {
        public IPdmRepository Repository { get; set; } = null!;
        public Dictionary<Guid, IReadOnlyList<PendingApprovalTask>> Tasks { get; } = [];
        public List<Guid> VisitedProjects { get; } = [];
        public bool FailFullRead { get; set; }
        public int FullReads { get; private set; }
        public int HeaderReads { get; private set; }
        public int DirectoryReads { get; private set; }
        public int PendingBatches { get; private set; }
        public Queue<Exception> ProjectErrors { get; } = new();
        public Queue<Exception> PendingErrors { get; } = new();

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (method!.Name == nameof(IPdmRepository.ListProjectsForUserAsync))
            {
                FullReads++;
                if (ProjectErrors.TryDequeue(out var error)) return Task.FromException<IReadOnlyList<Project>>(error);
                if (FailFullRead) return Task.FromException<IReadOnlyList<Project>>(new TimeoutException("隔离模拟全项目图档统计超时"));
            }
            if (method.Name == nameof(IPdmRepository.ListProjectHeadersAsync)) HeaderReads++;
            if (method.Name == nameof(IPdmRepository.ListProjectNavigationForUserAsync)) DirectoryReads++;
            if (method.Name == nameof(IPdmRepository.ListPendingApprovalTasksByProjectAsync))
            {
                PendingBatches++;
                var ids = (IReadOnlyCollection<Guid>)args![0]!;
                VisitedProjects.AddRange(ids);
                if (PendingErrors.TryDequeue(out var error)) return Task.FromException<ILookup<Guid, PendingApprovalTask>>(error);
                return Task.FromResult(ids.SelectMany(id => Tasks.GetValueOrDefault(id, Array.Empty<PendingApprovalTask>()),
                    (id, task) => (id, task)).ToLookup(x => x.id, x => x.task));
            }
            return method.Invoke(Repository, args);
        }
    }
}
