using System.Collections;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

public static class BomReleaseReviewReader
{
    public static async Task<IReadOnlyList<BomItem>> AttachAsync(IPdmRepository repository, Guid projectId,
        IReadOnlyList<BomItem> items, IReadOnlyDictionary<Guid, BomReleaseConfirmation> confirmations, CancellationToken cancellationToken)
    {
        if (items.Count == 0) return items;
        cancellationToken.ThrowIfCancellationRequested();
        var modelVersions = new Dictionary<Guid, Dictionary<Guid, Guid>>();
        foreach (var item in items)
            if (item.SourceDocumentId is Guid model && !modelVersions.ContainsKey(model))
                modelVersions.Add(model, []);

        if (modelVersions.Count > 0)
        {
            var relations = await repository.ListDocumentRelationsAsync(projectId, cancellationToken);
            var latest = await repository.LatestDocumentVersionIdsAsync(projectId, cancellationToken);
            foreach (var (model, versions) in modelVersions)
                versions[model] = latest.GetValueOrDefault(model);
            // Build once per read. Repeated occurrences of a model share the same version set.
            foreach (var relation in relations)
                if (modelVersions.TryGetValue(relation.ModelDocumentId, out var versions))
                    versions[relation.DrawingDocumentId] = latest.GetValueOrDefault(relation.DrawingDocumentId);
        }

        using var batch = new BomReleaseReview.Batch(modelVersions);
        var result = new BomItem[items.Count];
        for (var i = 0; i < items.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var item = items[i];
            var token = batch.Token(item);
            confirmations.TryGetValue(item.Id, out var confirmation);
            result[i] = item with
            {
                ReleaseReviewToken = token,
                ReleaseReviewTokens = new RowReviewToken(item.Id, token),
                ReleaseConfirmation = confirmation?.Token == token ? confirmation : null
            };
        }
        return result;
    }

    // 原始行只含一个令牌。汇总仍使用普通字典保留合并及重复令牌校验。
    private sealed class RowReviewToken(Guid id, string token) : IReadOnlyDictionary<Guid, string>
    {
        public int Count => 1;
        public IEnumerable<Guid> Keys { get { yield return id; } }
        public IEnumerable<string> Values { get { yield return token; } }
        public string this[Guid key] => key == id ? token : throw new KeyNotFoundException();

        public bool ContainsKey(Guid key) => key == id;

        public bool TryGetValue(Guid key, [System.Diagnostics.CodeAnalysis.MaybeNullWhen(false)] out string value)
        {
            value = key == id ? token : null;
            return value is not null;
        }

        public IEnumerator<KeyValuePair<Guid, string>> GetEnumerator()
        {
            yield return new(id, token);
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
