using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

public sealed partial class PdmWorkflowService
{
    private static readonly IReadOnlyDictionary<string, string> AssessmentCategories = new Dictionary<string, string>
    {
        ["MaterialIssue"] = "物料问题",
        ["DrawingIssue"] = "图纸问题",
        ["DesignIssue"] = "设计问题",
        ["CustomerReason"] = "客户原因"
    };

    private static bool IsAssessmentReasonType(string key) =>
        AssessmentCategories.Values.Any(category => key.StartsWith(category + " / ", StringComparison.Ordinal));

    private static IReadOnlyList<string> NormalizeReleaseAssessmentReasons(IReadOnlyList<string>? input, IReadOnlyList<string> current,
        IReadOnlyList<string> configuredReasons)
    {
        var available = configuredReasons.Where(IsAssessmentReasonType).ToHashSet(StringComparer.Ordinal);
        if (input is not null && (input.Count > 100 || input.Any(key => string.IsNullOrWhiteSpace(key) || !available.Contains(key.Trim()))))
            throw new PdmRuleException("请选择有效的物料、图纸、设计或客户原因加入考核后保存。");
        return (input ?? current).Select(key => key.Trim()).Where(available.Contains).Distinct(StringComparer.Ordinal).ToArray();
    }

    public async Task<IReadOnlyList<ReleasePackage>> IncludeReleaseAssessmentAsync(IReadOnlyList<ReleasePackage> packages, CancellationToken cancellationToken)
    {
        static bool CanBeAssessed(ReleasePackage package) => package.State == ReleasePackageState.Published && IsSupplementScope(package.Scope);
        if (!packages.Any(CanBeAssessed)) return packages;
        var settings = await repository.GetSystemSettingsAsync(cancellationToken);
        if (settings.ReleaseAssessmentReasonTypes.Count == 0) return packages;

        var eligible = settings.ReleaseChangeReasonTypes.Where(IsAssessmentReasonType).ToArray();
        var selected = settings.ReleaseAssessmentReasonTypes.Intersect(eligible, StringComparer.Ordinal).ToHashSet(StringComparer.Ordinal);
        if (selected.Count == 0) return packages;

        // A renamed label can overlap another reason's key. Only classify legacy text with a unique match.
        var aliases = eligible.SelectMany(key => settings.ReleaseChangeReasonLabels.TryGetValue(key, out var label) && label.Trim().Length > 0
            ? new[] { (Alias: key, Key: key), (Alias: key[..key.IndexOf(" / ", StringComparison.Ordinal)] + " / " + label.Trim(), Key: key) }
            : new[] { (Alias: key, Key: key) })
            .ToLookup(item => item.Alias, item => item.Key, StringComparer.Ordinal);

        return packages.Select(package => CanBeAssessed(package) && IsSelected(package)
            ? package with { IncludedInAssessment = true } : package).ToArray();

        bool IsSelected(ReleasePackage package)
        {
            if (package.ChangeReasonSelections.Count > 0)
                return package.ChangeReasonSelections.Select(AssessmentReasonKey).Any(key => key is not null && selected.Contains(key));
            return (package.ChangeReason ?? "").Split('；', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Any(reason => aliases[reason].Distinct(StringComparer.Ordinal).Take(2).ToArray() is [var key] && selected.Contains(key));
        }
    }

    private static string? AssessmentReasonKey(ReleaseChangeReasonSelection selection)
    {
        if (!AssessmentCategories.TryGetValue(selection.CategoryCode, out var category)) return null;
        if (selection.ReasonCode.StartsWith("custom-", StringComparison.Ordinal)) return $"{category} / {selection.ReasonCode}";
        var item = ReleaseChangeReasonCatalog.FirstOrDefault(item => item.CategoryCode == selection.CategoryCode && item.ReasonCode == selection.ReasonCode);
        return item is null ? null : ReleaseChangeReasonDisplay(item);
    }
}
