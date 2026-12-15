using System.Collections.Concurrent;
using Microsoft.Extensions.Caching.Memory;

namespace Upton.Pdm.Infrastructure;

internal readonly record struct ReferenceCountResult((int All, int Model, int Drawing) Counts, bool Cacheable = true);

// 只缓存由完整输入指纹确定的三个数值；不缓存用户权限、项目响应或引用树。
internal sealed class ProjectReferenceCountsCache : IDisposable
{
    private readonly MemoryCache completed = new(new MemoryCacheOptions { SizeLimit = 4096 });
    private readonly ConcurrentDictionary<string, Lazy<Task<ReferenceCountResult>>> pending = new();

    internal Task<ReferenceCountResult> GetAsync(string key, Func<CancellationToken, Task<ReferenceCountResult>> load, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (completed.TryGetValue(key, out ReferenceCountResult value)) return Task.FromResult(value);
        var shared = pending.GetOrAdd(key, static (id, state) =>
            new Lazy<Task<ReferenceCountResult>>(() => state.Cache.ReadAsync(id, state.Load)), (Cache: this, Load: load));
        return shared.Value.WaitAsync(ct);
    }

    private async Task<ReferenceCountResult> ReadAsync(string key, Func<CancellationToken, Task<ReferenceCountResult>> load)
    {
        try
        {
            // 首次检查与取得本轮任务之间，上一轮可能已写入结果并移除其任务。
            if (completed.TryGetValue(key, out ReferenceCountResult value)) return value;
            // 某个客户端离开页面不能取消其他客户端正在共用的读取。
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var result = await load(timeout.Token);
            if (result.Cacheable) completed.Set(key, result, new MemoryCacheEntryOptions { Size = 1, SlidingExpiration = TimeSpan.FromMinutes(30) });
            // 所有等待者都要据此判断能否更新各自的磁盘统计文件。
            return result;
        }
        finally { pending.TryRemove(key, out _); }
    }

    public void Dispose() => completed.Dispose();
}
