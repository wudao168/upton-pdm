namespace Upton.Pdm.Domain;

public static class ElectricalDrawingReleasePermissions
{
    public const string View = "release.electrical-drawing.view";
    public const string Submit = "release.electrical-drawing.submit";
    public const string Final = "release.electrical-drawing.approve";

    public static IReadOnlyList<PermissionDefinition> Definitions() =>
    [
        new(View, "查看电气图纸发布", "审批发布", "查看授权项目的电气图纸发布记录。", Sensitive: true)
        {
            Scope = "project", Action = "view", ProjectAuthorization = "role",
            Dependencies = [PermissionCodes.ProjectContentView, ProjectCenterPermissions.Tab("release")]
        },
        new(Submit, "提交电气图纸发布", "审批发布", "在授权项目选择电气图纸版本、维护草稿及提交发布自审。", Sensitive: true)
        {
            Scope = "project", Action = "edit", ProjectAuthorization = "role",
            Dependencies = [View, ProjectCenterPermissions.Write]
        },
        new(Final, "终审本人待办的电气图纸", "审批发布", "查看并终审本公司内分配给本人的电气图纸发布单。", Sensitive: true)
        { Scope = "company", Action = "edit" }
    ];
}
