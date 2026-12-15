namespace Upton.Pdm.Domain;

public static class ProcessInspectionPermissions
{
    public const string Manage = "project.quality.inspection.templates";
    public const string Assemble = "project.quality.assembly.self";
    public const string ReportIssue = "project.quality.inspection.report";
    public static readonly string[] Codes = [Manage, Assemble, ReportIssue];

    public static IEnumerable<PermissionDefinition> Definitions()
    {
        yield return Entry(Manage, "管理过程检验模板", "维护当前项目的来料检验和装配自检标准、附件要求。", ProjectCenterPermissions.Tab("validation-plan"), ProjectCenterPermissions.Write);
        yield return Entry(Assemble, "提交装配自检", "在生产执行移动端按项目及工站登记装配自检、整改复检及附件。", ProductionMobilePermissions.Use);
        yield return Entry(ReportIssue, "从检验登记质量问题", "仅允许本人提交不合格检验时关联质量问题，不授予其他问题维护权限。");
    }

    private static PermissionDefinition Entry(string code, string name, string detail, params string[] requires) =>
        new(code, name, "过程检验", detail, Sensitive: true)
        {
            Scope = "project", Action = "edit", ProjectAuthorization = "role",
            Dependencies = [PermissionCodes.ProjectContentView, ..requires]
        };
}
