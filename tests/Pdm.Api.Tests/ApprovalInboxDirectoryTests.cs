using System.Collections.Concurrent;
using System.Net.Http.Json;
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
using Upton.Pdm.Api;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;
using Upton.Pdm.Infrastructure;

namespace Upton.Pdm.Api.Tests;

public sealed class ApprovalInboxDirectoryTests
{
    [Fact]
    public async Task ApprovalInboxesUseAuthorizedDirectoryWithoutDocumentStatistics()
    {
        var repository = new InMemoryPdmRepository(TimeProvider.System);
        var proxy = DispatchProxy.Create<IPdmRepository, DirectoryRepositoryProxy>();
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
        await ApiTestAuthorization.GrantRoleAsync(repository, "developer", PermissionCodes.ProjectView, AuthorizationActions.BusinessNotifications);
        await repository.CreateUserAsync(new(Guid.NewGuid(), "qa-system", "系统通知验收", passwordHash, UserRole.Administrator, true,
            CompanyId: company), default);

        var now = DateTimeOffset.UtcNow;
        PendingApprovalTask NewTask(string actor, DateTimeOffset at) => new(Guid.NewGuid(), Guid.NewGuid(), "QA", ApprovalStage.ProcessReview,
            ReleasePackageState.ProcessReview, actor, at);
        var later = NewTask("qa-inbox", now);
        var earlier = NewTask("qa-inbox", now.AddMinutes(-1));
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
        Assert.Equal(new[] { earlier.Id, later.Id }, inbox.Select(item => item.GetProperty("id").GetGuid()));
        Assert.Equal(new[] { second.Code, first.Code }, inbox.Select(item => item.GetProperty("projectCode").GetString()));
        Assert.Equal(new[] { first.Id, second.Id }.Order(), requests.VisitedProjects.Order());
        var validation = "/api/validation-plan-approval-tasks/mine";
        var quality = "/api/quality/validation-plan-approval-tasks/mine";
        Assert.Empty((await client.GetFromJsonAsync<JsonElement[]>(validation))!);
        Assert.Empty((await client.GetFromJsonAsync<JsonElement[]>(quality))!);
        Assert.Equal(3, requests.DirectoryReads);
        Assert.Equal(0, requests.FullReads);

        await Authenticate("qa-system");
        Assert.Empty((await client.GetFromJsonAsync<JsonElement[]>("/api/approval-tasks/mine"))!);
        Assert.Empty((await client.GetFromJsonAsync<JsonElement[]>(validation))!);
        Assert.Empty((await client.GetFromJsonAsync<JsonElement[]>(quality))!);
        Assert.Equal(3, requests.DirectoryReads);
        Assert.Equal(0, requests.FullReads);
    }

    public class DirectoryRepositoryProxy : DispatchProxy
    {
        public IPdmRepository Repository { get; set; } = null!;
        public Dictionary<Guid, IReadOnlyList<PendingApprovalTask>> Tasks { get; } = [];
        public List<Guid> VisitedProjects { get; } = [];
        public bool FailFullRead { get; set; }
        public int FullReads { get; private set; }
        public int DirectoryReads { get; private set; }

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (method!.Name == nameof(IPdmRepository.ListProjectsForUserAsync))
            {
                FullReads++;
                if (FailFullRead) return Task.FromException<IReadOnlyList<Project>>(new TimeoutException("隔离模拟全项目图档统计超时"));
            }
            if (method.Name == nameof(IPdmRepository.ListProjectNavigationForUserAsync)) DirectoryReads++;
            if (method.Name == nameof(IPdmRepository.ListPendingApprovalTasksAsync))
            {
                var id = (Guid)args![0]!;
                VisitedProjects.Add(id);
                return Task.FromResult(Tasks.GetValueOrDefault(id, Array.Empty<PendingApprovalTask>()));
            }
            return method.Invoke(Repository, args);
        }
    }
}
