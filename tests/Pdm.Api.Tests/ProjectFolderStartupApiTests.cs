using System.Reflection;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Upton.Pdm.Application;
using Upton.Pdm.Infrastructure;

namespace Upton.Pdm.Api.Tests;

public sealed class ProjectFolderStartupApiTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BootstrapRunsBeforeWorkersAndEnsuresOnlyPendingRoots(bool needsRepair)
    {
        var repository = DispatchProxy.Create<IPdmRepository, StartupRepositoryProxy>();
        var probe = (StartupRepositoryProxy)repository;
        probe.Pending = needsRepair ? [Guid.NewGuid()] : [];
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseContentRoot(AppContext.BaseDirectory);
            builder.UseEnvironment("Development");
            builder.ConfigureTestServices(services =>
            {
                var hosted = services.Where(item => item.ServiceType == typeof(IHostedService)).ToArray();
                var applicationServices = hosted.Select(item => item.ImplementationType ?? item.ImplementationFactory?.Method.ReturnType)
                    .Where(type => type?.Namespace == typeof(PdmBootstrapHostedService).Namespace).ToArray();
                Assert.Contains(typeof(DingTalkStreamService), applicationServices);
                Assert.Equal(typeof(PdmBootstrapHostedService), applicationServices.First());
                foreach (var worker in hosted.Where(item => item.ImplementationType != typeof(PdmBootstrapHostedService)))
                    services.Remove(worker);
                services.AddDataProtection().UseEphemeralDataProtectionProvider();
                services.RemoveAll<IPdmRepository>();
                services.AddSingleton(repository);
                services.PostConfigure<PdmDatabaseOptions>(options => options.Provider = "InMemory");
            });
        });

        Assert.False(factory.Services.GetRequiredService<IOptions<HostOptions>>().Value.ServicesStartConcurrently);
        Assert.Equal(1, probe.Checks);
        Assert.Equal(probe.Pending, probe.Ensured);
    }

    public class StartupRepositoryProxy : DispatchProxy
    {
        private readonly InMemoryPdmRepository repository = new(TimeProvider.System);
        public IReadOnlyList<Guid> Pending { get; set; } = [];
        public List<Guid> Ensured { get; } = [];
        public int Checks { get; private set; }

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            switch (method!.Name)
            {
                case nameof(IPdmRepository.CheckProjectFolderTreesAsync):
                    Checks++;
                    return Task.FromResult((3, Pending));
                case nameof(IPdmRepository.EnsureProjectFolderTreeAsync):
                    Ensured.Add((Guid)args![0]!);
                    return Task.CompletedTask;
                case nameof(IPdmRepository.ListProjectHeadersAsync):
                    throw new InvalidOperationException("批量检查后不应重复读取项目列表。");
                case nameof(IPdmRepository.CountUsersAsync):
                    return Task.FromResult(1);
                default:
                    return method.Invoke(repository, args);
            }
        }
    }
}
