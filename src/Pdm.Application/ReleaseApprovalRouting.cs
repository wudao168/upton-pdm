using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

public static class ReleaseApprovalRouting
{
    // 提交时使用本轮提交人。后续只从首步自检取回身份，不能使用草稿创建人或上一节点签批人。
    public static IReadOnlyList<Guid> SkipsAfter(ReleasePackage package, Guid completedId, string? submitting = null)
    {
        if (package.Scope is not (ReleaseScope.StandardFormal or ReleaseScope.StandardSupplement or ReleaseScope.StandardLongLead
            or ReleaseScope.NonStandardWithDrawing or ReleaseScope.NonStandardSupplement or ReleaseScope.NonStandardLongLead
            or ReleaseScope.PlannedOutsidePurchase) || package.ApprovalTasks.Count < 3) return [];

        var steps = package.ApprovalTasks.OrderBy(t => t.StepOrder).ToArray();
        var first = steps[0];
        var index = Array.FindIndex(steps, t => t.Id == completedId);
        if (index < 0 || index >= steps.Length - 2 || steps[index].ReleasePackageId != package.Id) return [];
        if (submitting is not null && index != 0) return [];
        if (submitting is null && (first.Decision != ApprovalDecision.Approved || first.Comment != "提交人自检")) return [];
        var submitter = submitting ?? first.DecisionBy;
        if (string.IsNullOrWhiteSpace(submitter)) return [];

        var skipped = new List<Guid>();
        // 只推进刚刚到达的连续节点。保留最后一人手动终审，包括本人兼任终审的情况。
        for (var i = index + 1; i < steps.Length - 1; i++)
        {
            var task = steps[i];
            if (task.ReleasePackageId != package.Id || task.StepOrder <= steps[i - 1].StepOrder
                || task.StepOrder >= steps[^1].StepOrder || !Same(task.Assignee, submitter)
                || submitting is null && (task.Decision.HasValue || task.Participants?.Signatures.Count > 0)) break;
            if (task.Participants is { } group && (group.ElectricalApproval is not null || group.Departments.Count != 0
                || group.RequireAll || group.Members.Count != 1 || !Same(group.Members[0], submitter)
                || group.Policy?.RequireOpinion == true)) break;
            if (RequiresDrawingReview(package, task)) break;
            skipped.Add(task.Id);
        }
        return skipped;
    }

    private static bool Same(string? a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static bool RequiresDrawingReview(ReleasePackage package, ApprovalTask task)
    {
        if (!ReleaseDrawingReview.Supports(package.Scope)) return false;
        var review = package.DrawingReview;
        if (review is null) return true; // 旧版没有逐图快照，保留原审核。
        if (review.Items.Count > 0 && (review.NodeDriven || ReleaseDrawingReview.ReviewTask(package)?.Id == task.Id)) return true;
        if (package.PdfTitleBlockSnapshot is not { UseReleaseApproval: true } pdf) return false;
        return ReleaseDrawingReview.ReviewTask(package)?.Id == task.Id && pdf.EnabledFields.Any(key => key is "reviewer" or "reviewedOn")
            || task.Stage == ApprovalStage.MechanicalSupervisor && pdf.EnabledFields.Any(key => key is "approver" or "approvedOn");
    }
}
