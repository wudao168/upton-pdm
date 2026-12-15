using Upton.Pdm.Infrastructure;

namespace Upton.Pdm.Domain.Tests;

public sealed class ProjectReferenceCountsCacheTests
{
    [Fact]
    public async Task ConcurrentReadersShareOneCalculationAndCompletedValues()
    {
        using var cache = new ProjectReferenceCountsCache();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        async Task<ReferenceCountResult> Load(CancellationToken ct)
        {
            Interlocked.Increment(ref calls); await gate.Task.WaitAsync(ct);
            return new((12, 8, 4));
        }
        var readers = Enumerable.Range(0, 50).Select(_ => cache.GetAsync("company/project/snapshot/documents", Load, default)).ToArray();
        Assert.Equal(1, calls);
        gate.SetResult();
        var expected = new ReferenceCountResult((12, 8, 4));
        Assert.All(await Task.WhenAll(readers), value => Assert.Equal(expected, value));
        Assert.Equal(expected, await cache.GetAsync("company/project/snapshot/documents", Load, default));
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task ConcurrentImmediateCompletionsLoadOncePerKey()
    {
        using var cache = new ProjectReferenceCountsCache();
        var calls = 0;
        var expected = new ReferenceCountResult((3, 2, 1));
        Task<ReferenceCountResult> Load(CancellationToken _)
        {
            Interlocked.Increment(ref calls);
            return Task.FromResult(expected);
        }
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var readers = Enumerable.Range(0, 32).Select(async _ =>
        {
            await start.Task;
            for (var key = 0; key < 64; key++)
                Assert.Equal(expected, await cache.GetAsync($"snapshot-{key}", Load, default));
        }).ToArray();
        start.SetResult();
        await Task.WhenAll(readers);
        Assert.Equal(64, calls);
    }

    [Fact]
    public async Task SnapshotOrDocumentFingerprintChangesCannotReuseAnotherResult()
    {
        using var cache = new ProjectReferenceCountsCache();
        async Task Check(string key, ReferenceCountResult expected) =>
            Assert.Equal(expected, await cache.GetAsync(key, _ => Task.FromResult(expected), default));
        await Check("company/project/snapshot-1/documents-1", new((1, 1, 0)));
        await Check("company/project/snapshot-2/documents-1", new((2, 1, 1)));
        await Check("company/project/snapshot-2/documents-2", new((3, 1, 2)));
    }

    [Fact]
    public async Task OneCancelledClientDoesNotCancelOtherReaders()
    {
        using var cache = new ProjectReferenceCountsCache();
        using var cancelled = new CancellationTokenSource();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<ReferenceCountResult> Load(CancellationToken ct) { await gate.Task.WaitAsync(ct); return new((5, 3, 2)); }
        var first = cache.GetAsync("shared", Load, cancelled.Token);
        var second = cache.GetAsync("shared", Load, default);
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        gate.SetResult();
        Assert.Equal(new ReferenceCountResult((5, 3, 2)), await second);
    }

    [Fact]
    public async Task FailedOrChangedSnapshotReadsDoNotPoisonTheCache()
    {
        using var cache = new ProjectReferenceCountsCache();
        await Assert.ThrowsAsync<InvalidOperationException>(() => cache.GetAsync("failure", _ => Task.FromException<ReferenceCountResult>(new InvalidOperationException("读取失败")), default));
        var retry = new ReferenceCountResult((2, 2, 0));
        Assert.Equal(retry, await cache.GetAsync("failure", _ => Task.FromResult(retry), default));
        var changed = new ReferenceCountResult((1, 1, 0), Cacheable: false);
        Assert.Equal(changed, await cache.GetAsync("changed", _ => Task.FromResult(changed), default));
        Assert.Equal(retry, await cache.GetAsync("changed", _ => Task.FromResult(retry), default));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SharedInterruptedReadsNotifyEveryWaiterAndAllowRetry(bool cancelLoad)
    {
        using var cache = new ProjectReferenceCountsCache();
        using var leaving = new CancellationTokenSource();
        var pending = new TaskCompletionSource<ReferenceCountResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = cache.GetAsync("same", _ => pending.Task, leaving.Token);
        var readers = Enumerable.Range(0, 8).Select(_ => cache.GetAsync("same",
            token => throw new InvalidOperationException("并发请求不应重复读取"), default)).ToArray();
        leaving.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        if (cancelLoad)
        {
            pending.SetCanceled();
            foreach (var read in readers) await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read);
        }
        else
        {
            var changed = new ReferenceCountResult((7, 5, 2), Cacheable: false);
            pending.SetResult(changed);
            Assert.All(await Task.WhenAll(readers), result => Assert.Equal(changed, result));
        }
        var stable = new ReferenceCountResult((8, 5, 3));
        Assert.Equal(stable, await cache.GetAsync("same", _ => Task.FromResult(stable), default));
        Assert.Equal(stable, await cache.GetAsync("same", _ => throw new InvalidOperationException("应复用重试结果"), default));
    }
}
