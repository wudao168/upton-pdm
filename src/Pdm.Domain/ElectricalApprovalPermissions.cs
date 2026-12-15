namespace Upton.Pdm.Domain;

/// <summary>权限中心授予节点操作资格，任务归属和时效由审批服务逐单核验。</summary>
public static class ElectricalApprovalPermissions
{
    public const string Supervisor = "release.electrical.approve.supervisor";
    public const string Final = "release.electrical.approve.final";
    public static readonly string[] Codes = [Supervisor, Final];

    public static IReadOnlyList<PermissionDefinition> Definitions() =>
    [
        new(Supervisor, "审核本人待办的电气 BOM", "审批发布",
            "仅查看并通过或退回分给本人的电气主管审核单。同岗互审由一人办理，提交人不可自审。", Sensitive: true)
            { Scope = "company", Action = "edit" },
        new(Final, "终审本人待办的电气 BOM", "审批发布",
            "仅查看并通过或退回分给本人的电气终审单。通过后进入发布流程。", Sensitive: true)
            { Scope = "company", Action = "edit" }
    ];
}
