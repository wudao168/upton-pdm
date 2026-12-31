using System.Text.RegularExpressions;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

public sealed class MaterialFieldFilter
{
    public string? Name { get; }
    public string? Specification { get; }
    public string? Code { get; }
    public string? ExactCode => Code is { Length: 11 } && Code.All(char.IsAsciiDigit) ? Code : null;

    public MaterialFieldFilter(string? name, string? specification, string? code = null)
    {
        Name = Normalize(name);
        Specification = Normalize(specification);
        var normalizedCode = Normalize(code);
        Code = normalizedCode is null ? null : MaterialKeywordSearch.Fold(normalizedCode);
    }

    public bool Matches(PdmMaterial item) =>
        (Name is null || (item.Name?.Contains(Name, StringComparison.OrdinalIgnoreCase) ?? false))
        && (Specification is null || string.Equals(item.Specification?.Trim(), Specification, StringComparison.OrdinalIgnoreCase))
        && (Code is null || (ExactCode is { } exact ? MaterialKeywordSearch.Fold(item.MaterialCode) == exact
            : MaterialKeywordSearch.Fold(item.MaterialCode).Contains(Code, StringComparison.Ordinal)));

    private static string? Normalize(string? value)
    {
        var trimmed = value?.Trim();
        if (trimmed?.Length > MaterialKeywordSearch.MaximumLength)
            throw new PdmRuleException($"料号、名称或规格筛选最多可输入{MaterialKeywordSearch.MaximumLength}个字符。");
        return string.IsNullOrEmpty(trimmed) ? null : trimmed;
    }
}

/// <summary>Ranking and token rules for the four material lists and their database queries.</summary>
public sealed class MaterialKeywordSearch
{
    public const int MaximumLength = 128;
    public const int NoMatch = -1;
    public const int ContainsMatch = 10;
    public const int PrefixMatch = 20;
    public const int CombinedMatch = 25;
    public const int NormalizedMatch = 30;
    public const int ExactMatch = 40;

    // A divider between two digits remains a divider. Decimal points, fractions,
    // multiplication signs and units are significant.
    private static readonly Regex OptionalDividers = new(@"(?<![0-9_\-\s])[_\-\s]+|[_\-\s]+(?![0-9_\-\s])",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex RequiredDividers = new(@"[_\-\s]+", RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private readonly bool matchModels;

    public sealed record Term(string Text, string Folded, string Model, bool AllowsPartial, bool IsFormalCode);

    private MaterialKeywordSearch(Term whole, IReadOnlyList<Term> terms)
    {
        Whole = whole;
        Terms = terms;
        matchModels = whole.Model.Length > 0 || terms.Any(term => term.Model.Length > 0);
    }

    public Term Whole { get; }
    public IReadOnlyList<Term> Terms { get; }
    public bool IsEmpty => Whole.Text.Length == 0;
    public string? ExactMaterialCode => Whole.IsFormalCode ? Whole.Folded : null;

    public static MaterialKeywordSearch Parse(string? keyword)
    {
        var text = keyword?.Trim() ?? string.Empty;
        if (text.Length > MaximumLength)
            throw new PdmRuleException($"搜索关键词最多可输入{MaximumLength}个字符。");
        var whole = CreateTerm(text);
        var terms = whole.Folded.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Distinct(StringComparer.Ordinal).ToArray();
        if (terms.Length > 8) throw new PdmRuleException("每次最多搜索8个关键词，请缩短后重试。");
        return new(whole, terms.Length <= 1 ? [] : terms.Select(CreateTerm).ToArray());
    }

    public int Rank(PdmMaterial material) => Rank(material.MaterialCode, material.Name, material.Specification, material.Brand);

    public int Rank(string? code, string? name, string? model, string? brand)
    {
        if (IsEmpty) return 0;
        if (ExactMaterialCode is { } exact)
            return Fold(code) == exact ? ExactMatch : NoMatch;

        var values = new[] { code?.Trim() ?? "", name?.Trim() ?? "", model?.Trim() ?? "", brand?.Trim() ?? "" };
        if (Terms.Any(term => term.IsFormalCode && term.Folded != Fold(values[0]))) return NoMatch;
        if (values.Contains(Whole.Text, StringComparer.Ordinal)) return ExactMatch;
        var folded = values.Select(Fold).ToArray();
        var normalizedModel = matchModels ? NormalizeModel(folded[2]) : "";
        if (folded.Contains(Whole.Folded, StringComparer.Ordinal)
            || Whole.Model.Length > 0 && normalizedModel == Whole.Model) return NormalizedMatch;
        var wholeRank = RankTerm(Whole);
        if (Terms.Count == 0) return wholeRank;

        var score = CombinedMatch;
        foreach (var term in Terms)
        {
            score = Math.Min(score, RankTerm(term));
            if (score == NoMatch) break;
        }
        return Math.Max(wholeRank, score);

        int RankTerm(Term term)
        {
            if (term.IsFormalCode) return folded[0] == term.Folded ? NormalizedMatch : NoMatch;
            if (folded.Contains(term.Folded, StringComparer.Ordinal)
                || term.Model.Length > 0 && normalizedModel == term.Model) return NormalizedMatch;
            if (!term.AllowsPartial) return NoMatch;
            if (folded.Any(value => value.StartsWith(term.Folded, StringComparison.Ordinal))
                || term.Model.Length > 0 && normalizedModel.StartsWith(term.Model, StringComparison.Ordinal)) return PrefixMatch;
            return folded.Any(value => value.Contains(term.Folded, StringComparison.Ordinal))
                || term.Model.Length > 0 && normalizedModel.Contains(term.Model, StringComparison.Ordinal) ? ContainsMatch : NoMatch;
        }
    }

    private static Term CreateTerm(string text)
    {
        var folded = Fold(text);
        var han = 0;
        var alphanumeric = 0;
        foreach (var character in folded.EnumerateRunes())
        {
            if (character.Value is >= 0x3400 and <= 0x9FFF or >= 0xF900 and <= 0xFAFF or >= 0x20000 and <= 0x323AF)
                han++;
            else if (System.Text.Rune.IsLetterOrDigit(character)) alphanumeric++;
        }
        var model = folded.Any(char.IsAsciiLetterOrDigit) ? NormalizeModel(folded) : "";
        return new(text, folded, model, han >= 2 || alphanumeric >= 4,
            folded.Length == 11 && folded.All(char.IsAsciiDigit));
    }

    internal static string Fold(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "";
        var trimmed = value.Trim();
        return string.Create(trimmed.Length, trimmed, static (span, text) =>
        {
            for (var i = 0; i < text.Length; i++)
                span[i] = text[i] switch
                {
                    >= '\uFF01' and <= '\uFF5E' => char.ToUpperInvariant((char)(text[i] - 0xFEE0)),
                    '\u3000' => ' ',
                    _ => char.ToUpperInvariant(text[i])
                };
        });
    }

    private static string NormalizeModel(string value) =>
        RequiredDividers.Replace(OptionalDividers.Replace(value, ""), "-");
}
