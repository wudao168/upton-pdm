using Dapper;
using Upton.Pdm.Application;

namespace Upton.Pdm.Infrastructure;

internal sealed class MaterialKeywordCandidate<T>
{
    public T Id { get; init; } = default!;
    public string? MaterialCode { get; init; }
    public string? Name { get; init; }
    public string? Specification { get; init; }
    public string? Brand { get; init; }
}

/// <summary>Finds lightweight candidates without narrowing the shared ranking rules.</summary>
internal static class MySqlMaterialKeywordSearch
{
    private const string Collation = " COLLATE utf8mb4_0900_as_ci";

    public static (T[] Ids, int Total) Page<T>(MaterialKeywordSearch search, IEnumerable<MaterialKeywordCandidate<T>> candidates,
        int page, int size, CancellationToken ct, Func<string?, bool>? acceptBrand = null, Func<string?, string?>? searchableBrand = null)
    {
        var matched = candidates.Select(item =>
        {
            ct.ThrowIfCancellationRequested();
            return (Item: item, Rank: Math.Max(search.Rank(item.MaterialCode, item.Name, item.Specification, item.Brand),
                searchableBrand is null ? MaterialKeywordSearch.NoMatch : search.Rank(item.MaterialCode, item.Name, item.Specification, searchableBrand(item.Brand))));
        }).Where(item => item.Rank != MaterialKeywordSearch.NoMatch && (acceptBrand?.Invoke(item.Item.Brand) ?? true))
            .OrderByDescending(item => item.Rank).ToArray();
        var offset = (int)Math.Min((long)(page - 1) * size, matched.Length);
        return (matched.Skip(offset).Take(size).Select(item => item.Item.Id).ToArray(), matched.Length);
    }

    public static string CandidateFilter(MaterialKeywordSearch search, DynamicParameters parameters,
        string code, string name, string model, string brand, string[]? aliasNames = null)
    {
        var formalCode = search.Terms.FirstOrDefault(term => term.IsFormalCode);
        if (formalCode is not null)
        {
            parameters.Add("KeywordCandidateCode", formalCode.Folded);
            return $"{code}=@KeywordCandidateCode";
        }

        // Every match must include this term. The model pattern only narrows
        // candidates cheaply. The rank still verifies the actual separators.
        var anchor = search.Terms.Where(term => term.Folded.Any(char.IsLetterOrDigit))
            .OrderByDescending(term => term.Folded.Length).FirstOrDefault() ?? search.Whole;
        parameters.Add("KeywordCandidate", anchor.Folded);
        var literal = Any([code, name, model, brand], field => $"LOCATE({Parameter("KeywordCandidate")},{Collated(field)})>0");
        if (aliasNames is { Length: > 0 })
        {
            parameters.Add("KeywordAliasNames", aliasNames);
            literal = $"({literal} OR UPPER(TRIM({brand})) COLLATE utf8mb4_0900_bin IN @KeywordAliasNames)";
        }
        var modelAnchor = anchor.Model.Replace("-", "", StringComparison.Ordinal);
        if (modelAnchor.Length == 0) return literal;

        var pattern = "%" + string.Join("%", modelAnchor.EnumerateRunes().Select(character =>
            character.Value is '!' or '%' or '_' ? "!" + character : character.ToString())) + "%";
        parameters.Add("KeywordCandidateModel", pattern);
        return $"({literal} OR {Collated(model)} LIKE {Parameter("KeywordCandidateModel")} ESCAPE '!')";
    }

    private static string Any(string[] fields, Func<string, string> test) => $"({string.Join(" OR ", fields.Select(test))})";

    private static string Collated(string field) => $"({field}{Collation})";

    private static string Parameter(string name) => Collated($"CONVERT(@{name} USING utf8mb4)");
}
