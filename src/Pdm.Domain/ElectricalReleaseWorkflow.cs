namespace Upton.Pdm.Domain;

public static class ElectricalReleaseWorkflow
{
    public const string BomCode = "electrical-release";
    public const string DrawingCode = "electrical-drawing-release";

    internal static ApprovalWorkflowStepTemplate DefaultFinal => new(ApprovalStage.StandardizationSupervisor,
        "标准化主管终审", ApprovalAssigneeSource.Role, RoleCodes: [nameof(UserRole.Approver)]);

    public static bool IsTwoStep(ApprovalWorkflowTemplate workflow) =>
        workflow.Code is BomCode or DrawingCode
        && workflow.Steps is [{ Stage: ApprovalStage.HardwareEngineer, AssigneeSource: ApprovalAssigneeSource.Submitter },
            { Stage: ApprovalStage.StandardizationSupervisor }];

    public static ApprovalWorkflowTemplate Simplify(ApprovalWorkflowTemplate workflow)
    {
        if (IsTwoStep(workflow)) return workflow;
        var final = workflow.Steps.FirstOrDefault(step => step.Stage == ApprovalStage.StandardizationSupervisor
            && step.AssigneeSource is not (ApprovalAssigneeSource.Submitter or ApprovalAssigneeSource.ParentUnitManager or ApprovalAssigneeSource.PrimaryUnitManager))
            ?? DefaultFinal;
        return workflow with
        {
            Version = workflow.Version + 1,
            Layout = null,
            Steps = [new(ApprovalStage.HardwareEngineer, "发布人员自审", ApprovalAssigneeSource.Submitter),
                final with { Name = "标准化主管终审", Conditions = null, ConditionRole = null, AmountGreaterThan = null, SelfReviewRoleCodes = null }]
        };
    }
}

public sealed record ElectricalDrawingReleaseFile(Guid FileId, Guid VersionId, int VersionNumber,
    string FileName, long FileLength, string Sha256);
