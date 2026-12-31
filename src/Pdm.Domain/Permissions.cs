namespace Upton.Pdm.Domain;

public static class PermissionCodes
{
    public const string WorkHoursReportView = "work-hours.report.view";
    public const string WorkHoursSettingsManage = "work-hours.settings.manage";
    public const string NotificationRemindersManage = "notifications.reminders.manage";
    public const string ProjectBudgetView = "project.budget.view";
    public const string ProjectOriginalBudgetView = "project.budget.original.view";
    public const string ProjectGalleryPin = "project.gallery.pin";
    public const string ProjectMaterialBudgetAmountEdit = "project.budget.summary.material.budget.edit";
    public const string ProjectMaterialActualAmountEdit = "project.budget.summary.material.actual.edit";
    public const string ProjectLaborBudgetAmountEdit = "project.budget.summary.labor.budget.edit";
    public const string ProjectLaborActualAmountEdit = "project.budget.summary.labor.actual.edit";
    public const string ProjectBudgetActualEdit = "project.budget.actual.edit";
    public const string ProjectBudgetEdit = "project.budget.edit";
    public const string ProjectBudgetExecutionEdit = "project.budget.execution.edit";
    public const string ProjectBudgetAssessmentEdit = "project.budget.assessment.edit";
    public const string ProjectBudgetPurchaseCorrectionEdit = "project.budget.assessment.purchase-correction.edit";
    public const string ProjectProcurementReturnEdit = "project.procurement.return.edit";
    public const string ProjectExpenseView = "project.expense.view";
    public const string ProjectExpenseSubmit = "project.expense.submit";
    public const string ProjectExpenseApprove = "project.expense.approve";
    public const string ProjectBonusView = "project.bonus.view";
    public const string ProjectBonusManage = "project.bonus.manage";
    public const string ProjectBonusHistoryView = "project.bonus.history.view";
    public const string ProjectBonusScore = "project.bonus.score";
    public const string ProjectBonusApprove = "project.bonus.approve";
    public const string ProjectBonusPay = "project.bonus.pay";
    public const string StockView = "stock.view";
    public const string StockPurchaseCycleView = "stock.purchase-cycle.view";
    public const string StockManage = "stock.manage";
    public const string StockSettingsManage = "stock.settings.manage";
    public const string StockLowInventoryNotify = "stock.low-inventory.notify";
    public const string ProjectBudgetReserve = "project.budget.reserve";
    public const string ProjectBudgetSettlementView = "project.budget.settlement.view";
    public const string ProjectBudgetSettlementEdit = "project.budget.settlement.edit";
    public const string ProjectBudgetBonusRateEdit = "project.budget.bonus-rate.edit";
    public const string ProjectPlanEdit = "project.plan.edit";
    public const string ProjectPlanTemplateManage = "project.plan-template.manage";
    public const string ProjectContactEdit = "project.contact.edit";
    public const string ProjectNameplateEdit = "project.nameplate.edit";
    public const string NameplateTemplateManage = "nameplate.template.manage";
    public const string QualityIncomingUpload = "quality.incoming.upload";
    public const string QualityAssemblyUpload = "quality.assembly.upload";
    public const string QualityInspectionUpload = "quality.inspection.upload";
    public const string QualityPreAcceptanceUpload = "quality.pre-acceptance.upload";
    public const string QualityFinalAcceptanceUpload = "quality.final-acceptance.upload";
    public const string ProjectView = "project.view";
    public const string ProjectCreate = "project.create";
    public const string ProjectHistoricalImport = "project.history.import";
    public const string ProjectApplicationSubmit = "project.application.submit";
    public const string ProjectApplicationPresalesConfirm = "project.application.presales.confirm";
    public const string ProjectApplicationPresalesMaintain = "project.application.presales.maintain";
    public const string ProductCategoryManage = "project.application.product-category.manage";
    public const string ProjectApplicationApprove = "project.application.approve";
    public const string ProjectApplicationBudgetView = "project.application.budget.view";
    public const string ProjectApplicationBudgetAdd = "project.application.budget.add";
    public const string ProjectBudgetAdjustmentReceive = "project.budget.adjustment.receive";
    public const string ProjectApplicationBudgetEdit = "project.application.budget.edit";

    public static bool IsProjectApplicationBudget(string permission) =>
        permission is ProjectApplicationBudgetView or ProjectApplicationBudgetEdit;

    public const string ProjectEdit = "project.edit";
    public const string ProjectChildCreate = "project.child.create";
    public const string ProjectDelete = "project.delete";
    public const string ProjectExecutionAssign = "project.execution.assign";
    public const string ProjectManagerClaim = "project.staffing.claim-self";
    public const string ProjectStaffingManage = "project.staffing.manage";
    public const string ProjectDesignerAssign = "project.designer.assign";
    public const string ProjectChildManagerAssign = "project.staffing.child.assign";
    public const string ProjectCustomPositionAssign = "project.staffing.custom.assign";
    public const string ProjectContentView = "project.content.view";
    public const string ProjectContentReset = "project.content.reset";
    public const string DocumentEdit = "document.edit";
    public const string DocumentRecycle = "document.recycle";
    public const string DocumentLockRequestRelease = "document.lock.request-release";
    public const string DocumentLockForceRelease = "document.lock.force-release";
    public const string DocumentLockEmergencyRelease = "document.lock.emergency-release";
    public const string HistoricalBomSync = "material.bom-history.sync";
    public const string HistoricalBomDetail = "bom.history-detail.sync";
    public const string BomEdit = "bom.edit";
    public const string BomMasterApply = "bom.master.apply";
    public const string BomEntryOptionsManage = "bom.entry-options.manage";
    public const string BomMechanicalEdit = "bom.mechanical.edit";
    public const string ElectricalDrawingUpload = "project.file.electrical-drawing.upload";
    public const string BomElectricalEdit = "bom.electrical.edit";
    public const string ValidationPlanEdit = "validation-plan.edit";
    public const string ValidationPlanExport = "validation-plan.export";
    public const string ValidationCatalogManage = "validation-catalog.manage";
    public const string MaterialView = "material.view";
    public const string MaterialNotify = "material.notify";
    public const string MaterialApply = "material.apply";
    public const string MaterialManage = "material.manage";
    public const string DrawingReviewSubmit = "drawing-review.submit";
    public const string DrawingReviewAnnotate = "drawing-review.annotate";
    public const string DrawingReviewDecide = "drawing-review.decide";
    public const string ReleaseManage = "release.manage";
    public const string ProductionDrawingManage = "production.drawing.manage";
    public const string ProductionAssign = "production.assign";
    public const string ProductionStatusView = "production.status.view";
    public const string ProductionFlowControl = "production.flow.control";
    public const string ProductionTrackingManage = "production.tracking.manage";
    public const string ProductionPackageCancel = "production.package.cancel";
    public const string ProductionTrackingSettings = "production.tracking.settings";
    public const string ProductionSupplierView = "production.supplier.view";
    public const string ProductionSupplierManage = "production.supplier.manage";
    public const string ProductionExecute = "production.execute";
    public const string ProductionInspect = "production.inspect";
    public const string ProductionIssue = "production.issue";
    public const string ProductionSchedule = "production.schedule";
    public const string ProductionCapacityManage = "production.capacity.manage";
    public const string ProductionScanManage = "production.scan.manage";
    public const string ApprovalDecide = "approval.decide";
    public const string MaterialCodeApprove = "material.code.approve";
    public const string ReleaseNodeApprove = "release.node.approve";
    public const string ApprovalEmergencySubstitute = "approval.emergency-substitute";
    public const string ProgramTemplateView = "program-template.view";
    public const string ProgramTemplateSubmit = "program-template.submit";
    public const string ProgramTemplateReview = "program-template.review";
    public const string ProgramTemplateApprove = "program-template.approve";
    public const string ProgramTemplateManage = "program-template.manage";
    public const string StandardLibraryView = "standard-library.view";
    public const string StandardLibraryManage = "standard-library.manage";
    public const string MaterialRelationView = "material-relation.view";
    public const string MaterialRelationManage = "material-relation.manage";
    public const string MaterialRelationActivity = "material-relation.activity";
    public const string MaterialValidationManage = "material.validation-links.manage";
    public const string MaterialRelationDelete = "material-relation.delete";
    public const string EngineeringKitDelete = "engineering-kit.delete";
    public const string MaterialRelationPublish = "material-relation.publish";
    public const string CustomerSettingsManage = "settings.customer.manage";
    public const string OrganizationSettingsManage = "settings.organization.manage";
    public const string OrganizationDelete = "settings.organization.delete";
    public const string FolderSettingsManage = "settings.folder.manage";
    public const string StorageSettingsManage = "settings.storage.manage";
    public const string DingTalkSelfBind = "account.dingtalk.bind";
    public const string RoleSettingsView = "system.role.view";
    public const string RoleSettingsEdit = "system.role.edit";
    public const string UserDeactivate = "system.user.deactivate";
    public const string UserDelete = "system.user.delete";
    public const string ProjectPermissionSettingsView = "system.project-permission.view";
    public const string ProjectPermissionSettingsEdit = "system.project-permission.edit";
    public const string AuditView = "audit.view";
}

public static class RolePermissionCatalog
{
    public static IReadOnlyList<PermissionDefinition> Permissions { get; } = FunctionPermissionCatalog.Build(
    [
        new(PermissionCodes.WorkHoursReportView, "查看公司工时汇总", "工时管理", "查看当前公司员工的工时明细与汇总；不包含代填或修改他人工时。", Sensitive: true),
        new(PermissionCodes.ProjectBudgetView, "查看项目预算", "项目预算", "预算金额和实际成本按财务数据范围显示。"),
        new(PermissionCodes.ProjectMaterialBudgetAmountEdit, "预算汇总 · 编辑物料预算金额", "项目预算", "在授权项目的预算汇总中查看和编辑物料预算金额。", Sensitive: true),
        new(PermissionCodes.ProjectMaterialActualAmountEdit, "预算汇总 · 编辑物料实际金额", "项目预算", "在授权项目的预算汇总中查看和编辑物料实际金额。", Sensitive: true),
        new(PermissionCodes.ProjectLaborBudgetAmountEdit, "预算汇总 · 编辑人工预算金额", "项目预算", "在授权项目的预算汇总中查看和编辑人工预算金额。", Sensitive: true),
        new(PermissionCodes.ProjectLaborActualAmountEdit, "预算汇总 · 编辑人工实际金额", "项目预算", "在授权项目的预算汇总中查看和编辑人工实际金额。", Sensitive: true),
        new(PermissionCodes.ProjectBudgetActualEdit, "维护实际成本及工时", "项目预算", "登记实际金额和工时，需要在当前项目范围内获得实际成本维护权限。", Sensitive: true),
        new(PermissionCodes.ProjectBudgetEdit, "预算汇总 · 修改并保存", "项目预算", "修改「预算汇总」里的预算金额和剩余成本预估。", Sensitive: true),
        new(PermissionCodes.ProjectBudgetExecutionEdit, "维护执行预算", "项目预算", "允许在授权项目的预算汇总中维护执行预算。具体可编辑的分类由预算汇总和金额编辑权限决定。", Sensitive: true),
        new(PermissionCodes.ProjectBudgetAssessmentEdit, "维护预算评估", "项目预算", "新增及保存项目预算评估明细，需要在当前项目范围内获得预算金额查看和维护权限。", Sensitive: true),
        new(PermissionCodes.ProjectBudgetPurchaseCorrectionEdit, "维护采购纠偏价", "项目预算", "在授权项目内填写或清除物料评估的采购纠偏未税单价。", Sensitive: true),
        new(PermissionCodes.ProjectOriginalBudgetView, "查看立项申请金额", "项目预算", "按授权项目和财务数据范围查看立项申请时填写的各项金额。", Sensitive: true),
        new(PermissionCodes.ProjectBudgetReserve, "查看及维护风险预留", "项目预算", Sensitive: true) { ReadOnlyOverride = false },
        new(PermissionCodes.ProjectBudgetSettlementView, "查看项目结算", "项目预算"),
        new(PermissionCodes.ProjectBudgetSettlementEdit, "历史项目结算写入（已停用）", "系统内部", Sensitive: true) { Hidden = true },
        new(PermissionCodes.ProjectBudgetBonusRateEdit, "维护奖金比例", "项目预算", Sensitive: true),
        new(PermissionCodes.ProjectPlanEdit, "维护项目计划", "项目计划", Sensitive: true),
        new(PermissionCodes.ProjectPlanTemplateManage, "维护系统计划模板", "项目计划", Sensitive: true),
        new(PermissionCodes.ProjectContactEdit, "维护客户及发货信息", "项目内容", Sensitive: true),
        new(PermissionCodes.ProjectNameplateEdit, "维护项目铭牌", "项目内容", Sensitive: true),
        new(PermissionCodes.NameplateTemplateManage, "维护铭牌模板", "项目内容", Sensitive: true),
        new(PermissionCodes.QualityIncomingUpload, "上传来料检验资料", "质量资料", Sensitive: true),
        new(PermissionCodes.QualityAssemblyUpload, "上传装配检验资料", "质量资料", Sensitive: true),
        new(PermissionCodes.QualityInspectionUpload, "上传质量检验资料", "质量资料", Sensitive: true),
        new(PermissionCodes.QualityPreAcceptanceUpload, "上传预验收资料", "质量资料", Sensitive: true),
        new(PermissionCodes.QualityFinalAcceptanceUpload, "上传终验收资料", "质量资料", Sensitive: true),
        new(PermissionCodes.ProjectView, "查看项目清单", "项目管理", "查看当前公司项目元数据；项目图档与业务内容仍按内容权限和项目分工控制。"),
        new(PermissionCodes.ProjectCreate, "创建主项目", "项目管理"),
        new(PermissionCodes.ProjectApplicationSubmit, "发起立项申请", "立项申请", "填写、提交及撤回本人立项申请，上传售前资料并补齐本人特殊立项的合同资料。查看或修改立项预算需单独授权。")
        {
            Scope = "company",
            Routes = [new("PUT", "/api/project-applications/{id}/contract")]
        },
        new(PermissionCodes.ProjectApplicationApprove, "审批立项申请", "立项申请", "查看本公司申请，批准他人申请并创建主项目，或退回修改。本人发起的申请不得自行批准或退回。", Sensitive: true)
            { Scope = "company" },
        new(PermissionCodes.ProjectApplicationPresalesConfirm, "协同确认售前资料", "立项申请",
            "在本人被指定协同的立项申请中逐项确认、上传资料，并在建项后补件。仅可访问对应清单和附件。", Sensitive: true) { Scope = "company" },
        new(PermissionCodes.ProjectApplicationPresalesMaintain, "维护售前资料", "立项申请",
            "在授权公司内查看、确认可维护的立项申请售前清单和附件，建项后可补件。待审批期间由申请人修改并重新提交。", Sensitive: true) { Scope = "company" },
        new(PermissionCodes.ProductCategoryManage, "维护产品分类", "立项申请",
            "在授权公司内新增、改名、停用或启用产品分类。该权限不授予立项资料的访问权。", Sensitive: true)
        {
            Scope = "company", Routes = [new("PUT", "/api/project-applications/product-categories")]
        },
        new(PermissionCodes.ProjectApplicationBudgetView, "查看立项预算", "立项申请", "在有权访问的立项申请及历史记录中查看预算。", Sensitive: true),
        new(PermissionCodes.ProjectApplicationBudgetAdd, "追加立项预算", "立项申请", "在有权查看预算的已建项申请中追加或冲销预算，保留原始快照。", Sensitive: true),
        new(PermissionCodes.ProjectBudgetAdjustmentReceive, "接收立项预算调整待办", "项目预算", "接收授权项目的预算调整待办，需能查看立项金额并维护执行预算。", Sensitive: true),
        new(PermissionCodes.ProjectApplicationBudgetEdit, "维护立项预算", "立项申请", "在申请可填写或可审批时维护预算金额。", Sensitive: true),
        new(PermissionCodes.ProjectEdit, "编辑项目基本信息", "项目管理", "可修改创建项目时填写的业务信息；涉及编号字段时由系统校验并重新生成。"),
        new(PermissionCodes.ProjectChildCreate, "创建子项目", "项目管理"),
        new(PermissionCodes.ProjectDelete, "删除空项目", "项目管理", "仅可删除无子项目、图档、BOM、结构快照及审批发布包的项目；成功删除后释放系统编号。", Sensitive: true),
        new(PermissionCodes.ProjectExecutionAssign, "分配执行事业部", "项目分工", "仅可分配本人所属公司的项目。"),
        new(PermissionCodes.ProjectStaffingManage, "配置项目经理与设计负责人", "项目分工", "在授权范围内维护主项目的项目经理、协同经理及主设计。转让本人职务须另获转让权限，协同经理不能仅凭协同身份更换主经理。", Sensitive: true),
        new(PermissionCodes.ProjectChildManagerAssign, "分配子项目负责人", "项目分工", "仅调整获授权子项目的负责人，不含主项目经理和设计人员。", Sensitive: true) { Scope = "project" },
        new(PermissionCodes.ProjectCustomPositionAssign, "分配自定义岗位", "项目分工", "在项目信息页维护已指定执行单位的项目自定义岗位人员，不含设计人员和阶段负责人。", Sensitive: true) { Scope = "project" },
        new(PermissionCodes.ProjectDesignerAssign, "分配设计人员", "项目分工", "在授权范围内分配项目设计人员，须有项目写入权限且主项目已分配执行事业部。"),
        new(PermissionCodes.ProjectContentView, "查看项目图档与业务内容", "项目内容", "拥有此权限的角色可查看所属公司内项目的图档、BOM、发布和版本内容。"),
        new(PermissionCodes.ProjectContentReset, "重置项目内容", "项目内容", "仅管理员可在项目从未发布且未同步外部系统时，将项目内容整体重置并保留30天恢复快照。", Sensitive: true),
        new(PermissionCodes.DocumentEdit, "登记、签出和存档图档", "项目内容", Sensitive: true),
        new(PermissionCodes.DocumentRecycle, "管理受控图档回收站", "项目内容", "将未发布且无受控引用的图档移入回收站，并可在30天内恢复；已发布图档只能作废。", Sensitive: true),
        new(PermissionCodes.DocumentLockRequestRelease, "催办并申请释放编辑权限", "项目内容"),
        new(PermissionCodes.DocumentLockForceRelease, "强制释放超时编辑权限", "项目内容", "仅限本人负责项目，系统管理员不受项目岗位限制。", Sensitive: true),
        new(PermissionCodes.DocumentLockEmergencyRelease, "紧急接管在线图档", "项目内容", "在权限中心授权范围内释放其他人员的在线或离线编辑权限，须填写原因。存档处理中及审核锁不可释放。", Sensitive: true),
        new(PermissionCodes.BomEdit, "维护BOM相关数据", "项目内容", "料品、BOM表头料号与关联配置维护；三类BOM明细的编辑权限见下面两个分类权限。"),
        new(PermissionCodes.BomMechanicalEdit, "维护标准件与非标件BOM", "项目内容", "维护项目标准件BOM和非标件BOM明细（默认给机械工程师、机械经理、技术助理、调试工程师）。", Sensitive: true),
        new(PermissionCodes.BomElectricalEdit, "维护电气件BOM", "项目内容", "维护项目电气件BOM明细（默认给电气工程师、硬件工程师）。", Sensitive: true),
        new(PermissionCodes.ValidationPlanEdit, "维护项目验证计划", "项目内容"),
        new(PermissionCodes.ValidationPlanExport, "导出与打印验证计划", "项目内容", Sensitive: true),
        new(PermissionCodes.ValidationCatalogManage, "管理验证检查项库", "标准库", "维护全局验证分类和检查项；已被项目引用的内容只能停用，不能删除。", Sensitive: true),
        new(PermissionCodes.MaterialView, "查看料品管理", "料品管理", "查看料品主档、审批状态和U9C同步结果。"),
        new(PermissionCodes.MaterialNotify, "接收料品管理消息提示", "料品管理", "接收料品管理和料号审批的待处理角标、审批及同步待办提示；系统管理角色按兼任业务角色的消息权限接收。"),
        new(PermissionCodes.MaterialApply, "申请新增料品", "料品管理", "新建或批量导入待标准化审批的料品草稿；不包含批准、停用、删除或U9C同步。"),
        new(PermissionCodes.MaterialManage, "维护料品主档", "料品管理", "新增、修改、批准、停用或删除料品，并执行U9C料品同步。", Sensitive: true),
        new(PermissionCodes.DrawingReviewSubmit, "发起图纸审核", "图纸审核", "按当前非标件BOM冻结关联的2D工程图版本。", Sensitive: true),
        new(PermissionCodes.DrawingReviewAnnotate, "添加和处理图纸批注", "图纸审核"),
        new(PermissionCodes.DrawingReviewDecide, "审核2D图纸", "图纸审核", "设计者不能审核自己生成的2D图纸版本。", Sensitive: true),
        new(PermissionCodes.ReleaseManage, "创建并提交发布包", "审批发布", Sensitive: true),
        new(PermissionCodes.ProductionDrawingManage, "调整生产图纸发图信息", "审批发布", "仅调整紧急程度和需求日期，不改变图纸版本。", Sensitive: true),
        new(PermissionCodes.ProductionAssign, "分配非标件自制与外协", "生产跟踪", "供应链接收发布包并分配自制或外协批次。", Sensitive: true),
        new(PermissionCodes.ProductionSupplierView, "查看供应商库", "供应商库", "查看当前公司的供应商分类及完整台账。") { Routes = [new("GET", "/api/production-suppliers")] },
        new(PermissionCodes.ProductionSupplierManage, "维护供应商库", "供应商库", "新增、编辑及停用供应商和分类。", Sensitive: true) { Routes = [new("GET", "/api/production-suppliers/owners"), new("PUT", "/api/production-suppliers/{id}"), new("PUT", "/api/production-suppliers/categories/{id}")] },
        new(PermissionCodes.ProductionExecute, "登记自制加工进度", "生产跟踪", "按授权批次记录内部加工与交检数量。", Sensitive: true),
        new(PermissionCodes.ProductionInspect, "登记生产质量检验", "生产跟踪", "记录质量收料、合格、返工和报废数量。", Sensitive: true),
        new(PermissionCodes.ProductionIssue, "登记项目领料", "生产跟踪", "记录质量放行后的实际领料人和数量。", Sensitive: true),
        new(PermissionCodes.ProductionSchedule, "安排自制生产", "生产跟踪", "安排内部资源组、日期和预计工时。", Sensitive: true),
        new(PermissionCodes.ProductionScanManage, "配置生产扫码岗位", "生产跟踪", "维护账号、角色与生产岗位、工位的绑定。", Sensitive: true),
        new(PermissionCodes.ProductionCapacityManage, "维护生产资源可用工时", "生产跟踪", "维护资源组每日可用工时。", Sensitive: true),
        new(PermissionCodes.ApprovalDecide, "处理业务审批", "审批发布", "处理发布、料号等业务审批及发布包内的图纸确认、问题登记；仍须满足实际项目范围和当前流程节点条件。", Sensitive: true),
        new(PermissionCodes.ApprovalEmergencySubstitute, "紧急代批当前节点", "审批发布", "仅在紧急情况下替代当前审批人，必须填写原因，后续节点仍正常流转。", Sensitive: true),
        new(PermissionCodes.ProgramTemplateView, "查看和下载程序模板", "程序模板", "查看集团已发布的PLC、HMI程序模板。"),
        new(PermissionCodes.ProgramTemplateSubmit, "上传和提交程序模板", "程序模板", "维护本人创建的草稿并提交审核。", Sensitive: true),
        new(PermissionCodes.ProgramTemplateReview, "审核程序模板", "程序模板", "仅能处理分配给本人的电气组织审核任务。", Sensitive: true),
        new(PermissionCodes.ProgramTemplateApprove, "批准程序模板", "程序模板", "处理集团标准化主管池中的最终批准任务。", Sensitive: true),
        new(PermissionCodes.ProgramTemplateManage, "管理程序模板", "程序模板", "停用、恢复和维护集团程序模板。", Sensitive: true),
        new(PermissionCodes.StandardLibraryView, "查看标准库", "标准库", "浏览推荐料品并下载受控的3D和产品资料。"),
        new(PermissionCodes.StandardLibraryManage, "管理标准库", "标准库", "维护标准分类及顺序、成员、封面和推荐属性。", Sensitive: true)
        { Routes = [new("PUT", "/api/standard-library/categories/reorder")] },
        new(PermissionCodes.MaterialRelationView, "查看关联物料", "料品管理", "查看已生效的主物料关联配置及BOM完整性。"),
        new(PermissionCodes.MaterialRelationManage, "维护关联物料", "料品管理", "由标准化部门按具体物料维护配件组和候选物料。", Sensitive: true),
        new(PermissionCodes.MaterialRelationPublish, "发布关联配置", "料品管理", "发布关联物料配置并使其对工程师生效。", Sensitive: true),
        new(PermissionCodes.CustomerSettingsManage, "配置U9C客户同步", "系统设置", "复用U9C OAuth配置并定期同步客户编码和名称。", Sensitive: true),
        new(PermissionCodes.OrganizationSettingsManage, "维护公司与组织结构", "系统设置", Sensitive: true),
        new(PermissionCodes.FolderSettingsManage, "维护文件夹模板与目录权限", "系统设置", Sensitive: true),
        new(PermissionCodes.StorageSettingsManage, "维护编号、设备类型和存储位置", "系统设置", Sensitive: true),
        new(PermissionCodes.DingTalkSelfBind, "自助绑定本人钉钉", "个人设置", "当前公司内已登录员工绑定本人的钉钉账号。须通过企业应用验证并由本人确认，不能替他人绑定或覆盖已有绑定。", Sensitive: true)
        { Scope = "company", Action = "edit" },
        new(PermissionCodes.RoleSettingsView, "查看权限中心", "权限中心"),
        new(PermissionCodes.RoleSettingsEdit, "维护权限中心", "权限中心", Sensitive: true),
        new(PermissionCodes.ProjectPermissionSettingsView, "查看历史项目岗位目录", "项目分工", "供计划模板引用已有自定义项目岗位，不包含权限配置。"),
        new(PermissionCodes.ProjectPermissionSettingsEdit, "历史项目权限写入（已停用）", "系统内部", Sensitive: true) { Hidden = true },
        new(PermissionCodes.AuditView, "查看全局审计", "系统审计", Sensitive: true)
    ]);

    // 只索引进程内固定的权限定义。人员、角色、范围与前置权限仍按当前请求判定。
    public static IReadOnlyDictionary<string, PermissionDefinition> ByCode { get; } =
        Permissions.ToDictionary(permission => permission.Code, StringComparer.Ordinal).AsReadOnly();

    public static PermissionDefinition? Find(string? code) => code is null ? null : ByCode.GetValueOrDefault(code);

    public static IReadOnlyDictionary<UserRole, IReadOnlySet<string>> Defaults { get; } =
        new Dictionary<UserRole, IReadOnlySet<string>>
        {
            [UserRole.Engineer] = Set(
                PermissionCodes.ProjectPlanEdit,
                PermissionCodes.ProjectView,
                PermissionCodes.ProjectCreate,
                PermissionCodes.ProjectEdit,
                PermissionCodes.ProjectChildCreate,
                PermissionCodes.ProjectStaffingManage,
                PermissionCodes.ProjectDesignerAssign,
                PermissionCodes.ProjectContentView,
                PermissionCodes.DocumentEdit,
                PermissionCodes.DocumentLockRequestRelease,
                PermissionCodes.DocumentLockForceRelease,
                PermissionCodes.BomEdit,
                PermissionCodes.BomMechanicalEdit,
                PermissionCodes.ValidationPlanEdit,
                PermissionCodes.MaterialView,
                PermissionCodes.MaterialApply,
                PermissionCodes.DrawingReviewSubmit,
                PermissionCodes.DrawingReviewAnnotate,
                PermissionCodes.ReleaseManage,
                PermissionCodes.ProgramTemplateView,
                PermissionCodes.StandardLibraryView,
                PermissionCodes.MaterialRelationView),
            [UserRole.PlanningManager] = Set(PermissionCodes.ProjectStaffingManage, PermissionCodes.ProjectBudgetView, PermissionCodes.ProjectBudgetEdit, PermissionCodes.ProjectView, PermissionCodes.ProjectExecutionAssign, PermissionCodes.ProjectContentView, PermissionCodes.ProgramTemplateView),
            [UserRole.ProcessReviewer] = Set(PermissionCodes.ProjectView, PermissionCodes.ProjectContentView, PermissionCodes.DrawingReviewAnnotate, PermissionCodes.DrawingReviewDecide, PermissionCodes.ApprovalDecide, PermissionCodes.ProgramTemplateView, PermissionCodes.StandardLibraryView, PermissionCodes.MaterialView, PermissionCodes.MaterialManage, PermissionCodes.MaterialRelationView, PermissionCodes.MaterialRelationManage, PermissionCodes.ValidationCatalogManage),
            [UserRole.Approver] = Set(PermissionCodes.ProjectView, PermissionCodes.ProjectContentView, PermissionCodes.DrawingReviewAnnotate, PermissionCodes.DrawingReviewDecide, PermissionCodes.ApprovalDecide, PermissionCodes.ProgramTemplateView, PermissionCodes.ProgramTemplateApprove, PermissionCodes.StandardLibraryView, PermissionCodes.MaterialView, PermissionCodes.MaterialManage, PermissionCodes.MaterialRelationView, PermissionCodes.MaterialRelationManage, PermissionCodes.MaterialRelationPublish, PermissionCodes.ValidationCatalogManage),
            [UserRole.ProductionViewer] = Set(PermissionCodes.ProjectView, PermissionCodes.ProjectContentView, PermissionCodes.ProgramTemplateView),
            [UserRole.BusinessUnitManager] = Set(PermissionCodes.ProjectView, PermissionCodes.ProjectContentView, PermissionCodes.ValidationPlanEdit, PermissionCodes.DrawingReviewAnnotate, PermissionCodes.DrawingReviewDecide, PermissionCodes.ApprovalDecide, PermissionCodes.ApprovalEmergencySubstitute, PermissionCodes.ProgramTemplateView, PermissionCodes.ProgramTemplateReview),
            [UserRole.Administrator] = Set(Permissions.Select(permission => permission.Code)
                .Where(code => code != PermissionCodes.ProjectBudgetSettlementEdit && !FunctionPermissionCatalog.RequiresExplicitGrant(code))
                .Concat([FunctionPermissionCatalog.ProjectMemberTodoView, PermissionCodes.StockPurchaseCycleView]).ToArray()),
            [UserRole.PlatformAdministrator] = Set(
                PermissionCodes.ProjectPlanTemplateManage,
                PermissionCodes.CustomerSettingsManage,
                PermissionCodes.OrganizationSettingsManage,
                PermissionCodes.FolderSettingsManage,
                PermissionCodes.StorageSettingsManage,
                PermissionCodes.RoleSettingsView,
                PermissionCodes.RoleSettingsEdit,
                PermissionCodes.ProjectPermissionSettingsView,
                PermissionCodes.ProjectPermissionSettingsEdit,
                PermissionCodes.AuditView)
        };

    public static IReadOnlyList<RoleDefinition> Roles { get; } =
    [
        new(UserRole.Engineer.ToString(), "机械工程师", "负责机械图档、BOM及发布资料准备。", UserRole.Engineer, true),
        new("ElectricalEngineer", "电气工程师", "负责电气图档、BOM及发布资料准备。", UserRole.Engineer, true),
        new("CommissioningEngineer", "调试工程师", "负责调试图档、问题记录及相关BOM维护。", UserRole.Engineer, true),
        new("HardwareEngineer", "硬件工程师", "负责硬件图档、BOM及发布资料准备。", UserRole.Engineer, true),
        new("MechanicalManager", "机械经理", "负责机械专业复核、发布准备及受控编辑协调。", UserRole.Approver, true),
        new("DrawingReviewer", "审图员", "负责机械图纸审核，可由任意具备审图权限的人员并行处理。", UserRole.ProcessReviewer, true),
        new("TechnicalAssistant", "技术助理", "协助维护技术图档、BOM和项目资料。", UserRole.Engineer, true),
        new("StandardizationAssistant", "标准化助理", "维护标准物料与常备件库存规划，接收低库存提醒。", UserRole.Engineer, true),
        new(UserRole.BusinessUnitManager.ToString(), "事业部经理", "负责事业部项目分工、审批及紧急代批。", UserRole.Approver, true),
        new(UserRole.ProcessReviewer.ToString(), "标准化工程师", "负责标准化检查并处理分配的审批任务。", UserRole.ProcessReviewer, true),
        new("ProjectManager", "项目经理", "负责项目建立、人员分工及发布组织。", UserRole.Engineer, true),
        new("SalesAssistant", "销售助理", "查看项目预算并维护项目结算明细。", UserRole.ProductionViewer, true),
        new("PresalesEngineer", "售前工程师", "负责项目前期资料的提供，参与评审。", UserRole.ProductionViewer, true),
        new("SalesManager", "销售经理", "查看自己当前项目的状态。", UserRole.ProductionViewer, true),
        new("Finance", "财务", "登记项目实际成本及实际工时。", UserRole.ProductionViewer, true),
        new("CompanyExecutive", "公司高管", "查看所属公司授权项目的实际成本；不自动获得预算金额权限。", UserRole.ProductionViewer, true),
        new("SupplyChain", "供应链", "查看负责范围内的项目、BOM和生产资料。", UserRole.ProductionViewer, true),
        new("ProcurementSpecialist", "采购专员", "查看负责范围内的项目、BOM和采购资料。", UserRole.ProductionViewer, true),
        new("ProcurementManager", "采购经理", "查看采购资料并处理分配的审批任务。", UserRole.Approver, true),
        new("ProductionManager", "生产经理", "查看生产资料并处理分配的审批任务。", UserRole.Approver, true),
        new("QualityManager", "质量经理", "管理和查看项目质量检验、过程检验及客户验收资料。", UserRole.ProductionViewer, true),
        new("QualityInspector", "质检员", "上传、维护和查看项目质量相关检验及验收资料。", UserRole.ProductionViewer, true),
        new("ProductionAssistant", "生产助理", "协助查看和组织负责范围内的生产资料。", UserRole.ProductionViewer, true),
        new("MachiningSupervisor", "机加主管", "查看负责范围内的机加图档和生产资料。", UserRole.ProductionViewer, true),
        new("MachiningOperator", "机加人员", "查看分配给本人的机加图档和生产资料。", UserRole.ProductionViewer, true),
        new("AssemblySupervisor", "装配主管", "查看负责范围内的装配图档和生产资料。", UserRole.ProductionViewer, true),
        new("AssemblyFitter", "装配钳工", "查看分配给本人的装配图档和生产资料。", UserRole.ProductionViewer, true),
        new("ElectricalSupervisor", "电工主管", "查看负责范围内的电气装配图档和生产资料。", UserRole.ProductionViewer, true),
        new("AssemblyElectrician", "装配电工", "查看分配给本人的电气装配图档和生产资料。", UserRole.ProductionViewer, true),
        new(UserRole.PlanningManager.ToString(), "计划管理", "按所属公司分配项目执行事业部。", UserRole.PlanningManager, true),
        new(UserRole.ProductionViewer.ToString(), "生产物料员", "查看负责范围内的BOM和生产物料资料。", UserRole.ProductionViewer, true),
        new(UserRole.Approver.ToString(), "标准化主管", "负责标准化审批和批准结论。", UserRole.Approver, true),
        new(UserRole.Administrator.ToString(), "系统管理员", "管理所属公司并在公司范围内拥有完整业务权限。", UserRole.Administrator, true, true),
        new("platform_admin", "平台管理员", "跨公司维护平台设置；不自动获得项目、图档和BOM业务权限。", UserRole.PlatformAdministrator, true, true),
        new("developer", "开发者", "跨公司访问全部业务数据并拥有全部系统权限。", UserRole.Administrator, true, true)
    ];

    private static IReadOnlyDictionary<string, IReadOnlySet<string>> InitialRoleDefaults { get; } =
        new Dictionary<string, IReadOnlySet<string>>(StringComparer.OrdinalIgnoreCase)
        {
            ["StandardizationAssistant"] = Set(PermissionCodes.MaterialView, PermissionCodes.StandardLibraryView, PermissionCodes.StandardLibraryManage),
            [UserRole.Engineer.ToString()] = Set(PermissionCodes.ProjectView, PermissionCodes.ProjectDesignerAssign, PermissionCodes.ProjectContentView, PermissionCodes.DocumentEdit, PermissionCodes.DocumentLockRequestRelease, PermissionCodes.BomEdit, PermissionCodes.BomMechanicalEdit, PermissionCodes.ValidationPlanEdit, PermissionCodes.MaterialView, PermissionCodes.MaterialApply, PermissionCodes.DrawingReviewSubmit, PermissionCodes.DrawingReviewAnnotate, PermissionCodes.ReleaseManage, PermissionCodes.ProgramTemplateView, PermissionCodes.StandardLibraryView, PermissionCodes.MaterialRelationView),
            ["ElectricalEngineer"] = Set(PermissionCodes.ProjectView, PermissionCodes.ProjectContentView, PermissionCodes.DocumentEdit, PermissionCodes.DocumentLockRequestRelease, PermissionCodes.BomEdit, PermissionCodes.BomElectricalEdit, PermissionCodes.ValidationPlanEdit, PermissionCodes.MaterialView, PermissionCodes.MaterialApply, PermissionCodes.ReleaseManage, PermissionCodes.ProgramTemplateView, PermissionCodes.ProgramTemplateSubmit, PermissionCodes.StandardLibraryView, PermissionCodes.MaterialRelationView),
            ["CommissioningEngineer"] = Set(PermissionCodes.ProjectView, PermissionCodes.ProjectContentView, PermissionCodes.DocumentEdit, PermissionCodes.DocumentLockRequestRelease, PermissionCodes.BomEdit, PermissionCodes.BomMechanicalEdit, PermissionCodes.ValidationPlanEdit, PermissionCodes.MaterialView, PermissionCodes.MaterialApply, PermissionCodes.ProgramTemplateView, PermissionCodes.ProgramTemplateSubmit, PermissionCodes.StandardLibraryView, PermissionCodes.MaterialRelationView),
            ["HardwareEngineer"] = Set(PermissionCodes.ProjectView, PermissionCodes.ProjectContentView, PermissionCodes.DocumentEdit, PermissionCodes.DocumentLockRequestRelease, PermissionCodes.BomEdit, PermissionCodes.BomElectricalEdit, PermissionCodes.ValidationPlanEdit, PermissionCodes.MaterialView, PermissionCodes.MaterialApply, PermissionCodes.ReleaseManage, PermissionCodes.ProgramTemplateView, PermissionCodes.ProgramTemplateSubmit, PermissionCodes.StandardLibraryView, PermissionCodes.MaterialRelationView),
            ["MechanicalManager"] = Set(PermissionCodes.ProjectView, PermissionCodes.ProjectDesignerAssign, PermissionCodes.ProjectContentView, PermissionCodes.DocumentEdit, PermissionCodes.DocumentLockRequestRelease, PermissionCodes.DocumentLockForceRelease, PermissionCodes.BomEdit, PermissionCodes.BomMechanicalEdit, PermissionCodes.ValidationPlanEdit, PermissionCodes.DrawingReviewAnnotate, PermissionCodes.DrawingReviewDecide, PermissionCodes.ReleaseManage, PermissionCodes.ApprovalDecide, PermissionCodes.ProgramTemplateView, PermissionCodes.StandardLibraryView, PermissionCodes.MaterialRelationView),
            ["DrawingReviewer"] = Set(PermissionCodes.ProjectView, PermissionCodes.ProjectContentView, PermissionCodes.DrawingReviewAnnotate, PermissionCodes.DrawingReviewDecide),
            ["TechnicalAssistant"] = Set(PermissionCodes.ProjectView, PermissionCodes.ProjectContentView, PermissionCodes.DocumentEdit, PermissionCodes.DocumentLockRequestRelease, PermissionCodes.BomEdit, PermissionCodes.BomMechanicalEdit, PermissionCodes.ValidationPlanEdit, PermissionCodes.MaterialView, PermissionCodes.MaterialApply, PermissionCodes.ProgramTemplateView, PermissionCodes.StandardLibraryView, PermissionCodes.MaterialRelationView),
            [UserRole.BusinessUnitManager.ToString()] = Set(PermissionCodes.ProjectView, PermissionCodes.ProjectStaffingManage, PermissionCodes.ProjectDesignerAssign, PermissionCodes.ProjectContentView, PermissionCodes.ValidationPlanEdit, PermissionCodes.ApprovalDecide, PermissionCodes.ApprovalEmergencySubstitute, PermissionCodes.ProgramTemplateView, PermissionCodes.ProgramTemplateReview),
            [UserRole.ProcessReviewer.ToString()] = Defaults[UserRole.ProcessReviewer],
            ["ProjectManager"] = Set(PermissionCodes.ProjectView, PermissionCodes.ProjectCreate, PermissionCodes.ProjectEdit, PermissionCodes.ProjectChildCreate, PermissionCodes.ProjectStaffingManage, PermissionCodes.ProjectDesignerAssign, PermissionCodes.ProjectContentView, PermissionCodes.ValidationPlanEdit, PermissionCodes.MaterialView, PermissionCodes.ReleaseManage, PermissionCodes.ProgramTemplateView),
            ["SalesAssistant"] = Set(PermissionCodes.ProjectView, PermissionCodes.ProjectContentView, PermissionCodes.ProjectBudgetView),
            ["PresalesEngineer"] = Set(PermissionCodes.ProjectView, PermissionCodes.ProjectContentView),
            ["SalesManager"] = Set(PermissionCodes.ProjectView, PermissionCodes.ProjectContentView),
            ["Finance"] = Set(PermissionCodes.ProjectView, PermissionCodes.ProjectContentView, PermissionCodes.ProjectBudgetView, PermissionCodes.ProjectBudgetActualEdit),
            ["CompanyExecutive"] = Set(PermissionCodes.ProjectView, PermissionCodes.ProjectContentView, PermissionCodes.ProjectBudgetView),
            ["SupplyChain"] = Defaults[UserRole.ProductionViewer],
            ["ProcurementSpecialist"] = Defaults[UserRole.ProductionViewer],
            ["ProcurementManager"] = Set(PermissionCodes.ProjectView, PermissionCodes.ProjectContentView, PermissionCodes.DrawingReviewAnnotate, PermissionCodes.DrawingReviewDecide, PermissionCodes.ApprovalDecide, PermissionCodes.ProgramTemplateView, PermissionCodes.ProgramTemplateApprove, PermissionCodes.StandardLibraryView),
            ["ProductionManager"] = Set(PermissionCodes.ProjectView, PermissionCodes.ProjectContentView, PermissionCodes.DrawingReviewAnnotate, PermissionCodes.DrawingReviewDecide, PermissionCodes.ApprovalDecide, PermissionCodes.ProductionDrawingManage, PermissionCodes.ProgramTemplateView, PermissionCodes.ProgramTemplateApprove, PermissionCodes.StandardLibraryView),
            ["QualityManager"] = Set(PermissionCodes.ProjectView, PermissionCodes.ProjectContentView, PermissionCodes.ValidationPlanEdit),
            ["QualityInspector"] = Set(PermissionCodes.ProjectView, PermissionCodes.ProjectContentView, PermissionCodes.ValidationPlanEdit),
            ["ProductionAssistant"] = Set(PermissionCodes.ProjectView, PermissionCodes.ProjectContentView, PermissionCodes.ProductionDrawingManage, PermissionCodes.ProgramTemplateView),
            ["MachiningSupervisor"] = Defaults[UserRole.ProductionViewer],
            ["MachiningOperator"] = Defaults[UserRole.ProductionViewer],
            ["AssemblySupervisor"] = Defaults[UserRole.ProductionViewer],
            ["AssemblyFitter"] = Defaults[UserRole.ProductionViewer],
            ["ElectricalSupervisor"] = Defaults[UserRole.ProductionViewer],
            ["AssemblyElectrician"] = Defaults[UserRole.ProductionViewer],
            [UserRole.PlanningManager.ToString()] = Defaults[UserRole.PlanningManager],
            [UserRole.ProductionViewer.ToString()] = Defaults[UserRole.ProductionViewer],
            [UserRole.Approver.ToString()] = Defaults[UserRole.Approver],
            [UserRole.Administrator.ToString()] = Defaults[UserRole.Administrator],
            ["platform_admin"] = Defaults[UserRole.PlatformAdministrator],
            ["developer"] = Defaults[UserRole.Administrator]
        };

    private static readonly string[] BudgetViewerRoles = ["BusinessUnitManager", "MechanicalManager", "ProjectManager", "SupplyChain", "ProcurementSpecialist", "ProcurementManager", "ProductionManager", "MachiningSupervisor", "AssemblySupervisor", "ElectricalSupervisor"];

    public static IReadOnlySet<string> InitialPermissions(string roleCode, UserRole baseRole)
    {
        if (ProjectCenterPermissions.AssemblyRoles.Contains(roleCode, StringComparer.OrdinalIgnoreCase)) return ProjectCenterPermissions.AssemblyReadOnly();
        var permissions = InitialRoleDefaults.GetValueOrDefault(roleCode, Defaults[baseRole])
            .Concat(BudgetViewerRoles.Contains(roleCode, StringComparer.OrdinalIgnoreCase) ? [PermissionCodes.ProjectBudgetView] : [])
            .ToHashSet(StringComparer.Ordinal);
        if (roleCode is "Engineer" or "ElectricalEngineer" or "CommissioningEngineer" or "HardwareEngineer" or "MechanicalManager" or "TechnicalAssistant" or "ProjectManager" or "developer") permissions.Add(PermissionCodes.ProjectPlanEdit);
        if (roleCode is "ProcessReviewer" or "Approver" or "StandardizationAssistant") permissions.Add(PermissionCodes.MaterialNotify);
        if (roleCode is "ProjectManager" or "developer") permissions.Add(PermissionCodes.ProjectContactEdit);
        if (roleCode is "Administrator" or "developer" or "platform_admin") permissions.Add(PermissionCodes.ProjectPlanTemplateManage);
        if (roleCode is "Administrator" or "developer") permissions.Add(PermissionCodes.NameplateTemplateManage);
        if (roleCode is "Engineer" or "ElectricalEngineer" or "CommissioningEngineer" or "HardwareEngineer" or "MechanicalManager" or "ProcessReviewer" or "Approver" or "ProjectManager" or "developer") permissions.Add(PermissionCodes.ProjectNameplateEdit);
        if (roleCode is "ProductionManager" or "ProductionAssistant" or "QualityManager" or "QualityInspector" or "TechnicalAssistant" or "ProjectManager")
        {
            if (roleCode is "ProductionManager" or "ProductionAssistant" or "QualityManager" or "QualityInspector") { permissions.Add(PermissionCodes.QualityIncomingUpload); permissions.Add(PermissionCodes.QualityAssemblyUpload); }
            if (roleCode is "QualityManager" or "QualityInspector") permissions.Add(PermissionCodes.QualityInspectionUpload);
            if (roleCode is "TechnicalAssistant" or "ProjectManager" or "QualityManager" or "QualityInspector") { permissions.Add(PermissionCodes.QualityPreAcceptanceUpload); permissions.Add(PermissionCodes.QualityFinalAcceptanceUpload); }
        }
        if (roleCode is "PlanningManager") { permissions.Add(PermissionCodes.ProjectBudgetReserve); permissions.Add(PermissionCodes.ProjectBudgetBonusRateEdit); }
        if (roleCode is "SalesAssistant") permissions.Add(PermissionCodes.ProjectApplicationSubmit);
        if (roleCode is "PlanningManager") { permissions.Add(PermissionCodes.ProjectApplicationApprove); permissions.Add(PermissionCodes.ProjectStaffingManage); }
        if (roleCode is "SupplyChain" or "ProcurementManager") permissions.Add(PermissionCodes.ProductionAssign);
        if (roleCode is "ProductionManager" or "ProductionAssistant" or "MachiningSupervisor" or "MachiningOperator") permissions.Add(PermissionCodes.ProductionExecute);
        if (roleCode is "ProductionManager" or "ProductionAssistant" or "MachiningSupervisor") permissions.Add(PermissionCodes.ProductionSchedule);
        if (roleCode is "ProductionManager") { permissions.Add(PermissionCodes.ProductionCapacityManage); permissions.Add(PermissionCodes.ProductionScanManage); }
        if (roleCode is "QualityManager" or "QualityInspector") permissions.Add(PermissionCodes.ProductionInspect);
        if (roleCode is "QualityManager" or "QualityInspector" or "ProductionViewer" or "AssemblyFitter") permissions.Add(PermissionCodes.ProductionIssue);
        if (roleCode is "PlanningManager" or "SalesAssistant" or "BusinessUnitManager" or "Finance") permissions.Add(PermissionCodes.ProjectBudgetSettlementView);
        return permissions;
    }

    public static bool IsKnown(string code) => Find(code) is not null;

    public static IReadOnlySet<string> Normalize(UserRole role, IEnumerable<string> codes)
    {
        if (role == UserRole.Administrator) return Defaults[UserRole.Administrator];
        if (role == UserRole.PlatformAdministrator) return Defaults[UserRole.PlatformAdministrator];
        var source = codes.ToHashSet(StringComparer.Ordinal);
        var normalized = FunctionPermissionCatalog.Expand(source).Where(IsKnown).Where(code => !Permissions.Single(item => item.Code == code).Hidden).ToHashSet(StringComparer.Ordinal);
        var pending = new Queue<string>(normalized);
        while (pending.TryDequeue(out var code))
            foreach (var dependency in Permissions.Single(item => item.Code == code).Dependencies)
                if (normalized.Add(dependency)) pending.Enqueue(dependency);
        if (!source.Contains(FunctionPermissionCatalog.SchemaMarker)) normalized.UnionWith(FunctionPermissionCatalog.Expand(normalized).Where(code => !Permissions.Single(item => item.Code == code).Hidden));
        if (!source.Contains(ProjectCenterPermissions.SchemaMarker)) ProjectCenterPermissions.ExpandLegacy(normalized);
        normalized.Add(FunctionPermissionCatalog.SchemaMarker);
        normalized.Add(ProjectCenterPermissions.SchemaMarker);
        return normalized;
    }

    private static IReadOnlySet<string> Set(params string[] codes) => codes.ToHashSet(StringComparer.Ordinal);
}
