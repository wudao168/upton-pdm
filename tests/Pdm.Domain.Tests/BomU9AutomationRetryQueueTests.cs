using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Domain.Tests;

public sealed class BomU9AutomationRetryQueueTests
{
    [Fact]
    public async Task SchedulesWaitingItemsWithBackoffUntilCleared()
    {
        var queue = new BomU9AutomationRetryQueue();
        var projectId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        await queue.ScheduleAsync(projectId, ProjectBomHeaderKind.Standard, "BOM表头料号尚未完成自动审批", now, default);
        Assert.Empty(await queue.TakeDueAsync(now, 50, default));

        var first = Assert.Single(await queue.TakeDueAsync(now.AddMinutes(1), 50, default));
        Assert.Equal(1, first.Attempt);
        Assert.Contains("表头料号", first.Message);

        Assert.Empty(await queue.TakeDueAsync(now.AddMinutes(2), 50, default));

        var second = Assert.Single(await queue.TakeDueAsync(now.AddMinutes(7), 50, default));
        Assert.Equal(2, second.Attempt);

        await queue.ClearAsync(projectId, ProjectBomHeaderKind.Standard, now.AddMinutes(8), default);
        Assert.Empty(await queue.TakeDueAsync(now.AddHours(4), 50, default));
    }

    [Fact]
    public async Task ImmediateScheduleIsDueRightAway()
    {
        var queue = new BomU9AutomationRetryQueue();
        var projectId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        await queue.ScheduleAsync(projectId, ProjectBomHeaderKind.Master, "重新评估U9C BOM自动创建", now, default, immediate: true);
        Assert.Equal(projectId, Assert.Single(await queue.TakeDueAsync(now, 50, default)).ProjectId);
    }
}
