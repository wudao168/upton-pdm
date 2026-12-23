using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

public static class ProjectApplicationBudgets
{
    private const decimal MaximumAmount = 1_000_000_000m;

    public static IReadOnlyDictionary<string, decimal?> Normalize(IReadOnlyDictionary<string, decimal?>? amounts, bool required)
    {
        if (amounts?.Keys.Any(key => !ProjectBudgetCategories.All.Contains(key)) == true)
            throw new PdmRuleException("预算费用分类无效，请刷新页面后重新填写。");
        if (amounts?.Values.Any(amount => amount is < 0 or > MaximumAmount || amount.HasValue && decimal.Round(amount.Value, 2) != amount.Value) == true)
            throw new PdmRuleException("预算金额应为0至10亿元，最多保留两位小数。");
        var result = ProjectBudgetCategories.All.ToDictionary(key => key, key => amounts?.GetValueOrDefault(key));
        if (required && result.Values.Any(amount => !amount.HasValue))
            throw new PdmRuleException("请补齐物料成本和人工成本预算；无费用的项目请填写0，也可先保存草稿。");
        return result;
    }

    public static IReadOnlyDictionary<string, decimal?>? BalanceApproval(IReadOnlyDictionary<string, decimal?>? submitted,
        IReadOnlyDictionary<string, decimal?>? adjusted)
    {
        if (submitted is null || adjusted is null ||
            !ProjectBudgetCategories.All.Any(category => submitted.GetValueOrDefault(category).HasValue))
            return adjusted;

        var baseline = ProjectBudgetCategories.All.Sum(category => submitted.GetValueOrDefault(category) ?? 0);
        var allocated = ProjectBudgetCategories.All.Where(category => category != ProjectBudgetCategories.Reserve)
            .Sum(category => adjusted.GetValueOrDefault(category) ?? 0);
        var reserve = baseline - allocated;
        if (reserve < 0)
            throw new PdmRuleException($"执行预算已超出原立项预算 {Math.Abs(reserve):N2} 元，请调整费用后再批准。");
        if (reserve > MaximumAmount)
            throw new PdmRuleException("自动计算的风险预留超过10亿元，请调整费用分配后再批准。");

        return new Dictionary<string, decimal?>(adjusted) { [ProjectBudgetCategories.Reserve] = reserve };
    }

    public static ProjectBudget? Create(Guid projectId, ProjectApplicationInput input, string actor, DateTimeOffset at)
    {
        var settlementLines = ProjectApplicationSettlements.Normalize(input.SettlementLines, required: true);
        if (input.BudgetAmounts?.Values.Any(amount => amount.HasValue) != true && settlementLines.Count == 0) return null;
        return new(projectId, ProjectBudgetCategories.All.Select(category => new ProjectBudgetLine(category, input.BudgetAmounts?.GetValueOrDefault(category))).ToArray(),
            RowVersion: 1, UpdatedBy: actor, UpdatedAt: at, ManualActualAmounts: true, SettlementLines: settlementLines);
    }
}
