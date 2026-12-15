namespace Upton.Pdm.Domain;

/// <summary>项目计划操作使用权限中心的单项授权，不能用汇总的维护权限代替。</summary>
public static class ProjectPlanPermissions
{
    public const string View = "project.plan.view";
    public const string Create = "project.plan.create";
    public const string Update = "project.plan.update";
    public const string Delete = "project.plan.delete";
    public const string Baseline = "project.plan.baseline";
    public const string Submit = "project.plan.submit";
    public const string Progress = "project.plan.progress";
    public const string Stage = "project.plan.stage";
    public const string Reuse = "project.plan.reuse";
    public const string Schedule = "project.plan.schedule";
    public const string Change = "project.plan.change";
    public const string ChangeComplete = "project.plan.change-complete";
    public const string ChangeAbandon = "project.plan.change-abandon";
}
