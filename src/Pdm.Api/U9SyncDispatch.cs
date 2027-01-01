namespace Upton.Pdm.Api;

// 排程任务通过同一个入口错峰。手动任务继续使用各自已有的互斥锁。
internal sealed class U9SyncDispatch(TimeProvider clock)
{
    private readonly object gate = new();
    private readonly TimeProvider timeProvider = clock;
    private bool busy;
    private DateTimeOffset availableAt;

    public IDisposable? TryEnter(int staggerMinutes)
    {
        lock (gate)
        {
            if (busy || timeProvider.GetUtcNow() < availableAt) return null;
            busy = true;
            return new Lease(this, staggerMinutes);
        }
    }

    private sealed class Lease(U9SyncDispatch owner, int staggerMinutes) : IDisposable
    {
        public void Dispose()
        {
            lock (owner.gate)
            {
                owner.availableAt = owner.timeProvider.GetUtcNow().AddMinutes(staggerMinutes);
                owner.busy = false;
            }
        }
    }
}
