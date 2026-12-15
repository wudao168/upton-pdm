using System.Net.Sockets;
using System.Transactions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Upton.Pdm.Infrastructure;

namespace Upton.Pdm.Domain.Tests;

public sealed class MySqlStartupConnectionTests
{
    private static MySqlMigrationRunner Runner(int retries = 2, int delay = 0) => new(
        Options.Create(new PdmDatabaseOptions
        {
            StartupConnectionRetryCount = retries,
            StartupConnectionRetryDelayMilliseconds = delay
        }), NullLogger<MySqlMigrationRunner>.Instance, TimeProvider.System);

    private static SocketException Reset() => new((int)SocketError.ConnectionReset);

    [Fact]
    public async Task DisconnectedStartupReadsRetryButTheCallerContinuesOnlyOnce()
    {
        var reads = 0;
        var result = await Runner().ReadStartupStateAsync(_ => (++reads) switch
        {
            1 => Task.FromException<int>(Reset()),
            2 => Task.FromException<int>(new IOException("读取中断", Reset())),
            _ => Task.FromResult(256)
        }, default);
        Assert.Equal(3, reads);
        Assert.Equal(256, result);
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(2, 3)]
    [InlineData(200, 4)]
    public async Task PersistentFailurePreservesLastExceptionAndHonorsLimit(int retries, int expectedCalls)
    {
        var reads = 0;
        var failure = Reset();
        var result = await Assert.ThrowsAsync<SocketException>(() => Runner(retries).ReadStartupStateAsync<int>(_ =>
        {
            reads++;
            return Task.FromException<int>(failure);
        }, default));
        Assert.Same(failure, result);
        Assert.Equal(expectedCalls, reads);
    }

    [Fact]
    public async Task InvalidLedgerOrPermissionsAndAmbientTransactionNeverRetry()
    {
        var calls = 0;
        Task<int> Read(Exception error) => Runner().ReadStartupStateAsync<int>(_ =>
        {
            calls++;
            return Task.FromException<int>(error);
        }, default);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Read(new InvalidOperationException("台账冲突")));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Read(new UnauthorizedAccessException()));
        await Assert.ThrowsAsync<TimeoutException>(() => Read(new TimeoutException()));
        using var tx = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled);
        await Assert.ThrowsAsync<SocketException>(() => Read(Reset()));
        Assert.Equal(4, calls);
    }

    [Fact]
    public async Task CancelDuringStartupBackoffStopsSubsequentReads()
    {
        using var cancel = new CancellationTokenSource();
        var calls = 0;
        var pending = Runner(delay: 2000).ReadStartupStateAsync<int>(_ =>
        {
            calls++;
            return Task.FromException<int>(Reset());
        }, cancel.Token);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Runner().ReadStartupStateAsync(_ => Task.FromResult(++calls), cancel.Token));
        Assert.Equal(1, calls);
    }
}
