using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Infrastructure;

internal sealed class BomHeaderRemovalChecks
{
    public const string ClosedApplication = "表头料号已安全删除，保留原取号申请和审批记录。";
    public const string PendingBom = "存在待处理的 U9C 物料清单同步任务。";
    public bool OtherBinding { get; set; }
    public bool UpperLevel { get; set; }
    public bool BomVersion { get; set; }
    public bool OtherApplication { get; init; }
    public bool PendingApproval { get; set; }
    public bool SyncTask { get; set; }
    public bool BomTask { get; set; }
    public bool Ledger { get; set; }
    public bool BomItem { get; set; }
    public bool Attachment { get; init; }
    public bool Library { get; init; }
    public bool Relation { get; init; }
    public bool Validation { get; init; }
    public bool Stock { get; init; }
    public bool Procurement { get; init; }
    public bool Duplicate { get; init; }

    public static void Stale() => throw new PdmConflictException("项目、表头绑定或料品已变化，请刷新后重新核对。");

    public static void RequireClear(string[] blocks)
    {
        if (blocks.Length > 0) throw new PdmRuleException(string.Join(" ", blocks));
    }

    public string[] Reasons(BomHeaderRemovalTarget target, IEnumerable<string> packages)
    {
        var blocks = new List<string>();
        if (OtherBinding) blocks.Add("料号还绑定了其他项目或其他类型的 BOM。");
        if (UpperLevel) blocks.Add("存在上级 BOM 引用，请先核对并处理上级主 BOM。");
        if (BomVersion) blocks.Add("已有 BOM 工作版本或历史版本引用该料号。");
        var numbers = packages.Take(4).ToArray();
        if (numbers.Length > 0) blocks.Add("已关联发布包 " + string.Join("、", numbers.Take(3)) +
            (numbers.Length > 3 ? " 等，请保留发布历史。" : "，请保留发布历史。"));
        if (OtherApplication) blocks.Add("其他取号申请仍引用该料号。");
        if (PendingApproval) blocks.Add("还有待审批的表头取号申请。");
        if (SyncTask) blocks.Add("料品同步任务未结束，请先处理同步结果。");
        if (BomTask) blocks.Add(PendingBom);
        if (Ledger) blocks.Add("U9C 物料清单同步历史或待确认回执引用了该料号。");
        if (BomItem) blocks.Add("已有 BOM 明细引用或生成该料品。");
        if (!target.UnlinkOnly)
        {
            if (Duplicate) blocks.Add("相同的 U9C 料号还对应其他 PLM 主档，请先核对。");
            if (Attachment) blocks.Add("料品仍有关联附件。");
            if (Library) blocks.Add("标准物料库中仍有该料号的记录。");
            if (Relation) blocks.Add("关联配置或料品套件中仍使用该料号。");
            if (Validation) blocks.Add("该料品已关联质量检验项目。");
            if (Stock) blocks.Add("库存或常备件计划中仍有该料号的记录。");
            if (Procurement) blocks.Add("存在该料号的采购或备件采购记录。");
        }
        return blocks.ToArray();
    }

    public static bool UsesHeader(ReleaseScope scope, ProjectBomHeaderKind kind) => scope switch
    {
        ReleaseScope.Nameplate or ReleaseScope.ElectricalDrawing => false,
        ReleaseScope.LegacyCombined or ReleaseScope.PlannedOutsidePurchase => true,
        _ => kind == ProjectBomHeaderKind.Master || BomHeaderService.HeaderKind(scope) == kind
    };
}
