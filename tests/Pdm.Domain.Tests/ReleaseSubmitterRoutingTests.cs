using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Domain.Tests;

public class ReleaseSubmitterRoutingTests
{
    private static ReleasePackage Route(ReleaseScope scope, ApprovalGroup? group = null)
    {
        var id = Guid.NewGuid();
        ApprovalTask Step(int order, ApprovalStage stage, string person) =>
            new(Guid.NewGuid(), id, stage, person, null, null, null, null) { StepOrder = order };
        return new(id, Guid.NewGuid(), "QA", ReleasePackageState.Draft, null, "", "",
            [Step(1, ApprovalStage.MechanicalEngineer, "draft-owner"),
             Step(2, ApprovalStage.MainDesigner, "Sam") with { Participants = group },
             Step(3, ApprovalStage.MechanicalSupervisor, "sam"),
             Step(4, ApprovalStage.HardwareSupervisor, "SAM")], DateTimeOffset.UtcNow, null, null)
            { Scope = scope, DrawingReview = ReleaseDrawingReview.Supports(scope) ? new(1, []) : null };
    }

    private static IReadOnlyList<Guid> Submit(ReleasePackage package) =>
        ReleaseApprovalRouting.SkipsAfter(package, package.ApprovalTasks[0].Id, "sam");

    [Theory]
    [InlineData(ReleaseScope.StandardFormal)]
    [InlineData(ReleaseScope.StandardLongLead)]
    [InlineData(ReleaseScope.StandardSupplement)]
    [InlineData(ReleaseScope.NonStandardWithDrawing)]
    [InlineData(ReleaseScope.NonStandardLongLead)]
    [InlineData(ReleaseScope.NonStandardSupplement)]
    [InlineData(ReleaseScope.PlannedOutsidePurchase)]
    public void OnlyContiguousOrdinaryIntermediateStepsAreSkipped(ReleaseScope scope)
    {
        var package = Route(scope);
        var tasks = package.ApprovalTasks;
        Assert.Equal(new[] { tasks[1].Id, tasks[2].Id }, Submit(package));
        Assert.Empty(ReleaseApprovalRouting.SkipsAfter(package, tasks[0].Id, "draft-owner"));
        Assert.Empty(ReleaseApprovalRouting.SkipsAfter(package, tasks[1].Id));
        Assert.Empty(Submit(package with { ApprovalTasks = [tasks[0], tasks[1] with { Assignee = "reviewer" }, tasks[2], tasks[3]] }));
        var submitted = package with { ApprovalTasks = [
            tasks[0] with { DecisionBy = "sam", Decision = ApprovalDecision.Approved, Comment = "提交人自检" },
            tasks[1] with { Assignee = "reviewer" }, tasks[2], tasks[3]] };
        Assert.Equal(tasks[2].Id, Assert.Single(ReleaseApprovalRouting.SkipsAfter(submitted, tasks[1].Id)));
    }

    [Fact]
    public void ProtectedStepsStopTheChain()
    {
        foreach (var scope in new[] { ReleaseScope.LegacyCombined, ReleaseScope.Nameplate, ReleaseScope.ElectricalDrawing,
            ReleaseScope.ElectricalFormal, ReleaseScope.ElectricalLongLead, ReleaseScope.ElectricalSupplement })
            Assert.Empty(Submit(Route(scope)));
        var single = new ApprovalGroup(["sam"], false, []);
        Assert.Equal(2, Submit(Route(ReleaseScope.StandardFormal, single)).Count);
        foreach (var group in new[] {
            single with { Members = ["other"] },
            single with { Members = ["sam", "other"] },
            single with { Members = ["sam", "other"], RequireAll = true },
            single with { Departments = [new(Guid.NewGuid(), "机械", ["sam"], false, [])] },
            single with { Policy = new(RequireOpinion: true) },
            single with { ElectricalApproval = new("sam", [], true) }
        }) Assert.Empty(Submit(Route(ReleaseScope.StandardFormal, group)));
        var drawing = Route(ReleaseScope.NonStandardWithDrawing);
        Assert.Empty(Submit(drawing with { DrawingReview = null }));
        Assert.Empty(Submit(drawing with { DrawingReview = new(1, [
            new(Guid.NewGuid(), Guid.NewGuid(), "sha", "图纸", "v1", [], true, "Pending", [])]) }));
        Assert.Empty(Submit(drawing with { PdfTitleBlockSnapshot = new(["reviewer"],
            new Dictionary<Guid, PdfDrawingTitleBlockSnapshot>()) { UseReleaseApproval = true } }));
        var task = drawing.ApprovalTasks[1] with { Decision = ApprovalDecision.Approved, DecidedAt = DateTimeOffset.UtcNow,
            Comment = ApprovalTask.SubmitterSkipReason, DecisionBy = "sam" };
        Assert.False(task.IsSubmitterSkipped);
        Assert.True((task with { DecisionBy = null }).IsSubmitterSkipped);
    }
}
