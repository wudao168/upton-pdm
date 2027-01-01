namespace Upton.Pdm.Domain;

public static class ProductionCenterPermissions
{
    public const string SupplyView = "production.supply.view";
    public const string SupplyFollow = "production.supply.follow";
    public const string SupplyPriceView = "production.supply.price.view";
    public const string SupplyPriceEdit = "production.supply.price.edit";
    public const string SupplySettlement = "production.supply.settlement";
    public const string SupplyEvidenceView = "production.supply.evidence.view";
    public const string SupplyEvidenceEdit = "production.supply.evidence.edit";
    public const string SupplyChange = "production.supply.change";
    public const string SupplyConcession = "production.supply.concession";
    public const string SupplyReturn = "production.supply.return";
    public const string TrackingView = "production.tracking.view";
    public const string ExternalView = "production.external.view";
    public const string SelfBoardView = "production.self.board.view";
    public const string SelfView = "production.self.view";
    public const string CapacityView = "production.capacity.view";
    public const string ExecutionView = "production.execution.view";
    public const string DrawingView = "production.drawing.view";
    public const string DrawingDownload = "production.drawing.download";

    public static readonly string[] NewCodes = [TrackingView, ExternalView, SelfView, CapacityView, ExecutionView, DrawingView, DrawingDownload];
    public static readonly string[] SupplyDetailCodes = [SupplyPriceView, SupplyPriceEdit, SupplySettlement,
        SupplyEvidenceView, SupplyEvidenceEdit, SupplyChange, SupplyConcession, SupplyReturn];

    public static bool CanViewDrawings(IReadOnlyCollection<string> permissions) =>
        permissions.Contains(DrawingView) || permissions.Contains(PermissionCodes.ProductionDrawingManage);

    public static IReadOnlyList<PermissionDefinition> Definitions() =>
    [
        new(SupplyView, "查看非标外协跟单", "供应链看板", "查看授权项目的非标件外协批次、节点、催办和异常。", Sensitive: true)
        {
            Scope = "project", Action = "view", ProjectAuthorization = "role", Dependencies = [PermissionCodes.ProjectView],
            Routes = [new("GET", "/api/production-tracking/supply") { ProjectAuthorizedByHandler = true },
                new("GET", "/api/production-tracking/supply/monthly") { ProjectAuthorizedByHandler = true }]
        },
        new(SupplyFollow, "办理非标外协跟单", "供应链看板", "维护节点、记录催办和处理异常。改期还需制造分配权限。", Sensitive: true)
        {
            Scope = "project", Action = "edit", ProjectAuthorization = "role", Dependencies = [SupplyView, PermissionCodes.ProjectView],
            Routes = [new("POST", "/api/production-tracking/supply/{id:guid}") { ProjectAuthorizedByHandler = true }]
        },
        SupplyOperation(SupplyPriceView, "查看外协价格", "view", [SupplyView]),
        SupplyOperation(SupplyPriceEdit, "维护外协价格", "edit", [SupplyFollow, SupplyPriceView]),
        SupplyOperation(SupplySettlement, "登记外协付款和发票", "edit", [SupplyFollow, SupplyPriceView]),
        SupplyOperation(SupplyEvidenceView, "查看外协附件和现场记录", "view", [SupplyView]),
        SupplyOperation(SupplyEvidenceEdit, "维护外协附件和现场记录", "edit", [SupplyFollow, SupplyEvidenceView]),
        SupplyOperation(SupplyChange, "登记外协变更影响", "edit", [SupplyFollow]),
        SupplyOperation(SupplyConcession, "办理外协让步接收", "edit", [PermissionCodes.ProductionInspect]),
        SupplyOperation(SupplyReturn, "办理外协退货", "edit", [PermissionCodes.ProductionInspect]),
        ProjectView(TrackingView, "查看发布跟踪", "发布跟踪"),
        ProjectView(ExternalView, "查看外协追溯", "外协追溯"),
        new(SelfBoardView, "查看自制生产看板", "生产看板", "只读查看授权项目的自制进度、交付、质量和资源组统计。产能另行授权。", Sensitive: true)
        {
            Scope = "project", Action = "view", ProjectAuthorization = "role",
            Dependencies = [PermissionCodes.ProjectView, SelfView],
            Routes = [new("GET", "/api/production-tracking/self-board") { ProjectAuthorizedByHandler = true }]
        },
        ProjectView(SelfView, "查看自制追溯", "自制追溯"),
        new(CapacityView, "查看产能分析", "产能分析", "查看当前公司的可用工时和已排工时。") { Scope = "company", Action = "view" },
        ProjectView(ExecutionView, "查看生产执行", "生产执行"),
        ProjectView(DrawingView, "查看生产图纸资料", "图纸资料"),
        new(DrawingDownload, "下载生产图纸资料", "图纸资料", "下载已正式发布的 PDF、STEP 和批量生产资料。", Sensitive: true)
        {
            Scope = "project", Action = "download", ProjectAuthorization = "role",
            Dependencies = [DrawingView]
        }
    ];

    private static PermissionDefinition SupplyOperation(string code, string name, string action, string[] prerequisites) =>
        new(code, name, "供应链看板", "仅适用于授权项目的非标外协批次。", Sensitive: true)
        { Scope = "project", Action = action, ProjectAuthorization = "role", Dependencies = [PermissionCodes.ProjectView, ..prerequisites] };

    private static PermissionDefinition ProjectView(string code, string name, string module) =>
        new(code, name, module, "查看授权项目的生产记录。业务操作及文件下载分别授权。", Sensitive: true)
        {
            Scope = "project", Action = "view", ProjectAuthorization = "role",
            Dependencies = [PermissionCodes.ProjectView]
        };
}
