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

        var noVersions = new Dictionary<Guid, Guid>();
        var result = new List<BomItem>(items.Count);
        foreach (var item in items)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var token = BomReleaseReview.Token(item, item.SourceDocumentId is Guid model ? modelVersions[model] : noVersions);
            confirmations.TryGetValue(item.Id, out var confirmation);
            result.Add(item with { ReleaseReviewToken = token, ReleaseReviewTokens = new Dictionary<Guid, string> { [item.Id] = token },
                ReleaseConfirmation = confirmation?.Token == token ? confirmation : null });
        }
        return result;
    }
}
