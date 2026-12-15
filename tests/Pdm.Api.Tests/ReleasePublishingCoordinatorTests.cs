using System.Net.Sockets;
using System.Reflection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Upton.Pdm.Api;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Api.Tests;

public sealed class ReleasePublishingCoordinatorTests
{
    [Fact]
    public async Task StartupRecoveryJoinsScheduledRunInsteadOfPublishingTwice()
    {
        var repository = DispatchProxy.Create<IPdmRepository, WaitingRepository>();
        var waiting = (WaitingRepository)(object)repository;
        var services = new ServiceCollection();
        services.AddSingleton(repository);
        services.AddSingleton(new PdmWorkflowService(repository, null!, null!, TimeProvider.System));
        await using var provider = services.BuildServiceProvider();
        var coordinator = new ReleasePublishingCoordinator(provider.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<ReleasePublishingCoordinator>.Instance, new Lifetime());

        Assert.True(coordinator.TryStart("Scheduled"));
        Assert.False(coordinator.TryStart("StartupRecovery"));
        Assert.False(coordinator.TryStart("Approval"));
        Assert.Equal(1, waiting.Reads);
        waiting.Completion.SetResult([]);
        Assert.Equal(1, waiting.Reads);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!coordinator.TryStart("NextRun")) await Task.Delay(10, timeout.Token);
        Assert.Equal(2, waiting.Reads);
    }

    public class WaitingRepository : DispatchProxy
    {
        public int Reads;
        public TaskCompletionSource<IReadOnlyList<Guid>> Completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (method!.Name == nameof(IPdmRepository.GetSystemSettingsAsync))
                return Task.FromResult(new PdmSystemSettings("", ""));
            if (method!.Name != nameof(IPdmRepository.ListPublishingReleasePackageIdsAsync))
                throw new InvalidOperationException(method.Name);
            Interlocked.Increment(ref Reads);
            return Completion.Task;
        }
    }

    [Fact]
    public async Task ScheduledScanContinuesWhilePackageIsBusyAndDoesNotStartItTwice()
    {
        var repository = DispatchProxy.Create<IPdmRepository, BusyPackageRepository>();
        var busy = (BusyPackageRepository)(object)repository;
        var services = new ServiceCollection();
        services.AddSingleton(repository);
        services.AddSingleton(new PdmWorkflowService(repository, null!, null!, TimeProvider.System));
        await using var provider = services.BuildServiceProvider();
        var coordinator = new ReleasePublishingCoordinator(provider.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<ReleasePublishingCoordinator>.Instance, new Lifetime());
        Assert.True(coordinator.TryStart("Scheduled"));
        Assert.True(coordinator.TryStart("NextScheduledScan"));
        Assert.Equal(1, busy.FindReads);
        busy.Completion.SetResult(null);
        await Task.Delay(20);
    }

    public class BusyPackageRepository : DispatchProxy
    {
        public int FindReads;
        public Guid PackageId = Guid.NewGuid();
        public TaskCompletionSource<ReleasePackage?> Completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (method!.Name == nameof(IPdmRepository.ListPublishingReleasePackageIdsAsync))
                return Task.FromResult<IReadOnlyList<Guid>>([PackageId]);
            if (method.Name == nameof(IPdmRepository.FindReleasePackageAsync)) { Interlocked.Increment(ref FindReads); return Completion.Task; }
            throw new InvalidOperationException(method.Name);
        }
    }

    [Theory]
    [InlineData(0, false, 1)]
    [InlineData(1, false, 2)]
    [InlineData(8, false, 3)]
    [InlineData(1, true, 1)]
    public async Task BackgroundRecoveryRetriesOnlyTransientFailuresWithOneStartupBoundary(
        int failures, bool permanent, int expectedCalls)
    {
        var repository = DispatchProxy.Create<IPdmRepository, RecoveryProbe>();
        var probe = (RecoveryProbe)(object)repository;
        probe.Failures = failures;
        probe.Permanent = permanent;
        await using var provider = RecoveryServices(repository);
        var cutoff = probe.Clock.GetUtcNow();
        using var service = NewRecovery(provider, probe.Clock);
        probe.Clock.Now = cutoff.AddMinutes(1);
        await service.StartAsync(default).WaitAsync(TimeSpan.FromSeconds(5));
        await probe.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(service.ExecuteTask!.IsCompleted);
        probe.Continue.SetResult();
        await service.ExecuteTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(expectedCalls, probe.Cutoffs.Count);
        Assert.All(probe.Cutoffs, item => Assert.Equal(cutoff, item));
        Assert.Equal(1, probe.Reconciliations);
        Assert.Equal(1, probe.PublishingScans);
    }

    [Fact]
    public async Task StoppingDuringRecoveryDoesNotResumePublishingOrTouchFiles()
    {
        var repository = DispatchProxy.Create<IPdmRepository, RecoveryProbe>();
        var probe = (RecoveryProbe)(object)repository;
        await using var provider = RecoveryServices(repository);
        using var service = NewRecovery(provider, probe.Clock);
        await service.StartAsync(default);
        await probe.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await service.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Single(probe.Cutoffs);
        Assert.Equal(0, probe.Reconciliations);
        Assert.Equal(0, probe.PublishingScans);
    }

    private static ServiceProvider RecoveryServices(IPdmRepository repository) =>
        new ServiceCollection().AddSingleton(repository)
            .AddScoped(_ => new ReleasePreviewService(repository, null!, TimeProvider.System))
            .BuildServiceProvider();

    private static PublishRecoveryHostedService NewRecovery(ServiceProvider services, TimeProvider clock)
    {
        var factory = services.GetRequiredService<IServiceScopeFactory>();
        var publishing = new ReleasePublishingCoordinator(factory, NullLogger<ReleasePublishingCoordinator>.Instance, new Lifetime());
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Plm:PublishRecovery:RetryDelayMilliseconds"] = "1",
            ["Plm:PublishRecovery:RetryCount"] = "2"
        }).Build();
        return new PublishRecoveryHostedService(factory, publishing, clock, config, NullLogger<PublishRecoveryHostedService>.Instance);
    }

    public sealed class RecoveryClock : TimeProvider
    {
        public DateTimeOffset Now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    public class RecoveryProbe : DispatchProxy
    {
        public readonly RecoveryClock Clock = new();
        public readonly List<DateTimeOffset> Cutoffs = [];
        public readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Continue = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Failures, Reconciliations, PublishingScans;
        public bool Permanent;

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            switch (method!.Name)
            {
                case nameof(IPdmRepository.RecoverInterruptedPreviewRunsAsync):
                    return RecoverAsync((DateTimeOffset)args![1]!, (CancellationToken)args[2]!);
                case nameof(IPdmRepository.ListRecentPublishedReleasePackageIdsAsync):
                    Reconciliations++;
                    return Task.FromResult<IReadOnlyList<Guid>>([]);
                case nameof(IPdmRepository.ListPublishingReleasePackageIdsAsync):
                    PublishingScans++;
                    return Task.FromResult<IReadOnlyList<Guid>>([]);
                default: throw new InvalidOperationException(method.Name);
            }
        }

        private async Task<int> RecoverAsync(DateTimeOffset cutoff, CancellationToken token)
        {
            Cutoffs.Add(cutoff);
            Entered.TrySetResult();
            await Continue.Task.WaitAsync(token);
            if (Cutoffs.Count > Failures) return 1;
            Clock.Now = Clock.Now.AddSeconds(1);
            if (Permanent) throw new UnauthorizedAccessException();
            throw new SocketException((int)SocketError.ConnectionReset);
        }
    }

    private sealed class Lifetime : IHostApplicationLifetime
    {
        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => CancellationToken.None;
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public void StopApplication() { }
    }
}
