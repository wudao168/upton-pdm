using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

public sealed partial class PdmWorkflowService
{
    private async Task NotifyPendingReleaseApprovalAsync(ReleasePackage package, bool resubmitted, CancellationToken ct)
    {
        if (package.State is not (ReleasePackageState.ProcessReview or ReleasePackageState.Approval)) return;
        var steps = package.ApprovalTasks.OrderBy(item => item.StepOrder).ToArray();
        var task = steps.FirstOrDefault(item => item.Decision is null);
        if (task is null || string.IsNullOrWhiteSpace(task.Assignee)) return;
        var project = await repository.FindProjectAsync(package.ProjectId, ct)
            ?? throw new PdmNotFoundException("发布包对应的项目不存在。");
        var title = resubmitted ? "BOM发布已重新提交审批" : "BOM发布待审批";
        // 退回重提会复用任务ID；成功流转使用独立事件键，保留旧消息并生成新一轮未读提醒。
        var recipients = task.Participants?.Remaining() ?? [task.Assignee];
        await repository.CreateUserNotificationsAsync(recipients.Select(recipient => new UserNotification(
            Guid.NewGuid(), recipient, "ReleaseApprovalPending", title,
            $"{project.Code} · {package.Number} 待您审批，请查看发布包并处理。",
            project.Id, package.Id, $"release-package:{package.Id:N}:approval:{task.Id:N}:{Guid.NewGuid():N}",
            timeProvider.GetUtcNow(), null)).ToArray(), ct);
        // 抄送与待办独立。仅处理本次流转越过的连续节点，保留原抄送人和消息去重键。
        var end = Array.IndexOf(steps, task);
        var start = end;
        while (start > 0 && steps[start - 1].IsSubmitterSkipped) start--;
        for (var i = start; i < end; i++)
        {
            var skipped = steps[i];
            await ApprovalNodeCopies.NotifyAsync(repository, skipped.Participants?.CopyOnApproval, package.ProjectId,
                package.Id, skipped.Id, skipped.StepName ?? "发布审批", skipped.DecidedAt, ct);
        }
    }
}
