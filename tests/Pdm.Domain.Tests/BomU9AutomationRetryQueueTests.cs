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
    public async Task CheckFinishingAfterNewRequestCannotClearOrReplaceIt()
    {
        var queue = new BomU9AutomationRetryQueue();
        var projectId = Guid.NewGuid();
        const ProjectBomHeaderKind kind = ProjectBomHeaderKind.Standard;
        var now = DateTimeOffset.UtcNow;
        await queue.ScheduleAsync(projectId, kind, "新版发布", now.AddSeconds(2), default, immediate: true);
        await queue.ScheduleAsync(projectId, kind, "旧版检查", now, default);
        await queue.ClearAsync(projectId, kind, now, default);
        var next = Assert.Single(await queue.TakeDueAsync(now.AddSeconds(3), 1, default));
        Assert.Equal("新版发布", next.Message);
    }

    [Fact]
    public async Task StartupSeedDoesNotHideFailureOrSetTheUpdatedTimeInTheFuture()
    {
        var queue = new BomU9AutomationRetryQueue();
        var projectId = Guid.NewGuid();
        const ProjectBomHeaderKind kind = ProjectBomHeaderKind.Standard;
        var now = DateTimeOffset.UtcNow;
        await queue.ScheduleAsync(projectId, kind, "料号待确认", now, default);
        await queue.ScheduleAsync(projectId, kind, "启动自检", now.AddSeconds(15), default, seedDueAt: now.AddMinutes(3));
        Assert.Equal("料号待确认", Assert.Single(await queue.TakeDueAsync(now.AddMinutes(1), 1, default)).Message);
        await queue.ScheduleAsync(projectId, kind, "启动自检", now.AddMinutes(2), default, seedDueAt: now.AddMinutes(3));
        Assert.Empty(await queue.TakeDueAsync(now.AddMinutes(3), 1, default));
        var next = Assert.Single(await queue.TakeDueAsync(now.AddMinutes(6), 1, default));
        Assert.Equal(2, next.Attempt);
        Assert.Equal("料号待确认", next.Message);
        await queue.ClearAsync(projectId, kind, now.AddMinutes(7), default);
        await queue.ScheduleAsync(projectId, kind, "启动自检", now.AddMinutes(8), default, seedDueAt: now.AddMinutes(20));
        Assert.Empty(await queue.TakeDueAsync(now.AddMinutes(10), 1, default));
        await queue.ClearAsync(projectId, kind, now.AddMinutes(11), default);
        Assert.Empty(await queue.TakeDueAsync(now.AddMinutes(30), 1, default));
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
