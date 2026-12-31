using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

public static class BomDrawingRevision
{
    public static bool SamePublishedSource(BomItem item, BomItem frozen) => !frozen.IsManuallyExcluded && !frozen.IsReleaseExcluded && !frozen.IsPendingClassification
        && BomReleaseAggregation.MaterialKey(item) == BomReleaseAggregation.MaterialKey(frozen)
        && (item.Id==frozen.Id || item.ReleaseTrackingId!=Guid.Empty && (item.ReleaseTrackingId==frozen.Id || item.ReleaseTrackingId==frozen.ReleaseTrackingId)
            || frozen.ReleaseTrackingId!=Guid.Empty && item.Id==frozen.ReleaseTrackingId
            || (item.SummaryItemIds ?? []).Append(item.Id).Intersect((frozen.SummaryItemIds ?? []).Append(frozen.Id)).Any());

    // 每次读取或确认仅索引该项目本次取得的历史。索引只缩小候选范围，最终仍按真实来源和料号/单位核对。
    internal sealed class PublicationHistory
    {
        internal sealed record Match(int Order, BomItem Frozen, ReleasePackage? Package, BomVersion? Version, string Label);
        private readonly Dictionary<(BomKind, Guid), List<Match>> candidates = new();

        public PublicationHistory(IReadOnlyList<ReleasePackage> packages, IReadOnlyList<BomVersion> versions)
        {
            var byId = versions.DistinctBy(v => v.Id).ToDictionary(v => v.Id);
            var order = 0;
            static string Label(string value) => System.Text.RegularExpressions.Regex.Replace(value.Trim(), @"-B(?=\d+$)", "-V");
            void Add(BomKind kind, IReadOnlyList<BomItem> rows, ReleasePackage? package, Guid? versionId, string? revision)
            {
                if (rows.Count == 0) return;
                var version = versionId.HasValue ? byId.GetValueOrDefault(versionId.Value) : null;
                var label = !string.IsNullOrWhiteSpace(revision) ? Label(revision)
                    : version is not null ? Label(version.Label) : "待核对:" + package!.Id;
                foreach (var frozen in rows)
                {
                    if (frozen.IsManuallyExcluded || frozen.IsReleaseExcluded || frozen.IsPendingClassification) continue;
                    var match = new Match(order++, frozen, package, version, label);
                    void Index(Guid id)
                    {
                        if (!candidates.TryGetValue((kind, id), out var list)) candidates[(kind, id)] = list = [];
                        if (list.Count == 0 || list[^1] != match) list.Add(match);
                    }
                    Index(frozen.Id);
                    if (frozen.ReleaseTrackingId != Guid.Empty) Index(frozen.ReleaseTrackingId);
                    if (frozen.SummaryItemIds is { } members)
                        foreach (var member in members) Index(member);
                }
            }
            foreach (var package in packages.Where(p => p.State == ReleasePackageState.Published)
                         .OrderByDescending(p => p.PublishedAt ?? p.CreatedAt))
            {
                Add(BomKind.Standard, package.StandardBomSnapshot, package, package.StandardBomVersionId, package.StandardBomRevision);
                Add(BomKind.NonStandard, package.NonStandardBomSnapshot, package, package.NonStandardBomVersionId, package.NonStandardBomRevision);
                Add(BomKind.Electrical, package.ElectricalBomSnapshot, package, package.ElectricalBomVersionId, package.ElectricalBomRevision);
            }
            foreach (var version in versions.Where(v => v.State == BomVersionState.Released).OrderByDescending(v => v.VersionNumber))
                Add(version.Kind, version.Items, null, version.Id, version.Label);
        }

        public Match? Find(BomItem item)
        {
            if (item.Kind is not (BomKind.Standard or BomKind.NonStandard or BomKind.Electrical)) return null;
            Match? best = null;
            void Consider(Guid id)
            {
                if (!candidates.TryGetValue((item.Kind, id), out var list)) return;
                foreach (var candidate in list)
                {
                    if (best is not null && best.Order <= candidate.Order) break;
                    if (!SamePublishedSource(item, candidate.Frozen)) continue;
                    best = candidate;
                    break;
                }
            }
            Consider(item.Id);
            if (item.ReleaseTrackingId != Guid.Empty && item.ReleaseTrackingId != item.Id) Consider(item.ReleaseTrackingId);
            if (item.SummaryItemIds is { } members)
                foreach (var member in members) Consider(member);
            return best;
        }
    }

    public static string? PublishedBomVersion(BomItem item, IReadOnlyList<ReleasePackage> packages, IReadOnlyList<BomVersion> versions)
        => new PublicationHistory(packages, versions).Find(item)?.Label;
    public static void ValidateDrawingProperties(DocumentVersion version, string targetRevision, string fileName)
    {
        foreach (var property in version.PropertySnapshot.Where(property =>
                     !property.Key.StartsWith(CadPropertyCardSnapshot.ScopePrefix, StringComparison.Ordinal)
                     && property.Key.Split('/').Last() is "版次" or "版本"))
            if (!string.IsNullOrWhiteSpace(property.Value)
                // 历史图框的Rev01等数字标记属于图框版本，不参与UPLM的A/B发布版次校验。
                && !System.Text.RegularExpressions.Regex.IsMatch(property.Value.Trim(), @"^REV[0-9]+$",
                    System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant)
                && !string.Equals(property.Value.Trim(), targetRevision, StringComparison.OrdinalIgnoreCase))
                throw new PdmConflictException($"工程图{fileName}的标题栏版次属性为{property.Value}，与本次发布版本{targetRevision}不一致。请核对历史发布记录，在SolidWorks中修正后重新存档并审核，再创建发布包。");
    }

    public static string ForPackage(BomItem item, ReleasePackage package, bool preparingPublication = false)
    {
        var standard = item.Kind == BomKind.Standard || package.Scope is ReleaseScope.StandardLongLead or ReleaseScope.StandardFormal or ReleaseScope.StandardSupplement;
        var material = standard || item.Kind == BomKind.Electrical || package.Scope is ReleaseScope.ElectricalLongLead or ReleaseScope.ElectricalFormal or ReleaseScope.ElectricalSupplement;
        var bomRevision = standard ? package.StandardBomRevision : package.ElectricalBomRevision;
        var unavailable = material
            ? !string.IsNullOrWhiteSpace(bomRevision)
                ? System.Text.RegularExpressions.Regex.Replace(bomRevision.Trim(), @"-B(?=\d+$)", "-V")
                : package.State == ReleasePackageState.Published || preparingPublication ? "BOM发布版本待核对" : "待发布"
            : "未发布";
        var binding = item.SourceDocumentId.HasValue
            ? package.VersionBindings?.SingleOrDefault(value => value.DocumentId == item.SourceDocumentId)
            : null;
        if (binding is not null)
        {
            if ((package.State == ReleasePackageState.Published || preparingPublication)
                && binding.Publish)
                return DrawingRevision.Display(string.IsNullOrWhiteSpace(binding.TargetRevision)
                    ? DrawingRevision.Letter(binding.Revision) : binding.TargetRevision);
            return DrawingRevision.IsWork(binding.Revision)
                ? string.IsNullOrWhiteSpace(binding.PreviousReleasedRevision) ? unavailable : binding.PreviousReleasedRevision
                : binding.Revision;
        }
        if (!material && item.SourceDocumentId.HasValue && DrawingRevision.IsWork(item.Revision)
            && package.State == ReleasePackageState.Published
            && package.Scope is ReleaseScope.NonStandardWithDrawing or ReleaseScope.NonStandardSupplement or ReleaseScope.LegacyCombined)
            return "历史版次待核对";
        return DrawingRevision.IsWork(item.Revision) || material && string.IsNullOrWhiteSpace(item.Revision)
            ? unavailable : DrawingRevision.Display(item.Revision);
    }

    public static IReadOnlyList<BomItem> ForPackage(IEnumerable<BomItem> items, ReleasePackage package, bool preparingPublication = false) =>
        items.Select(item => item with { DisplayRevision = ForPackage(item, package, preparingPublication) }).ToArray();

    public static async Task<IReadOnlyList<BomItem>> CurrentAsync(IPdmRepository repository,
        IReadOnlyList<BomItem> items, CancellationToken ct,
        (Guid ProjectId, IReadOnlyList<ReleasePackage> Packages)? loadedReleaseHistory = null,
        (Guid ProjectId, IReadOnlyList<BomVersion> Versions)? loadedVersions = null)
    {
        var publishedIds = new HashSet<Guid>();
        var histories = new Dictionary<Guid, PublicationHistory>();
        foreach (var projectId in items.Select(item => item.ProjectId).Distinct())
        {
            var history = loadedReleaseHistory is { } loaded && loaded.ProjectId == projectId
                ? loaded.Packages : await repository.ListReleasePackagesAsync(projectId, ct);
            foreach (var package in history)
                if (package.State == ReleasePackageState.Published) publishedIds.Add(package.Id);
            var allVersions = loadedVersions is { } cached && cached.ProjectId == projectId
                ? cached.Versions : await repository.ListBomVersionsAsync(projectId, null, ct);
            var versions = allVersions.Where(version => version.State == BomVersionState.Released).ToArray();
            histories[projectId] = new PublicationHistory(history, versions);
        }
        var documentIds = items.Where(item => item.SourceDocumentId.HasValue).Select(item => item.SourceDocumentId!.Value).Distinct().ToArray();
        var revisions = await repository.PublishedDocumentRevisionsAsync(documentIds, publishedIds, ct);
        return items.Select(item =>
        {
            var match = histories[item.ProjectId].Find(item);
            BomItem Display(string value) => item with
            {
                DisplayRevision = value,
                IsPublishedInBom = match is not null,
                HistoricalBaselineUnchanged = item.HistoricalOrigin is null ? null : HistoricalDetailService.Unchanged(item),
                BomPublishedVersion = match?.Label
            };
            var label = item.SourceDocumentId is Guid id ? revisions.GetValueOrDefault(id) ?? "未发布" : ForHistory(item, []);
            if (match is null || item.Kind is not (BomKind.Standard or BomKind.Electrical)
                || !string.IsNullOrWhiteSpace(label) && label is not ("未发布" or "—"))
                return Display(label);
            var frozen = match.Frozen;
            if (match.Package is { } package)
            {
                var versionLabel = match.Version?.Label;
                var standard = item.Kind == BomKind.Standard;
                var needsVersion = standard ? string.IsNullOrWhiteSpace(package.StandardBomRevision)
                    : string.IsNullOrWhiteSpace(package.ElectricalBomRevision);
                var resolved = !needsVersion || string.IsNullOrWhiteSpace(versionLabel) ? package : package with {
                    StandardBomRevision = !string.IsNullOrWhiteSpace(package.StandardBomRevision) ? package.StandardBomRevision : item.Kind == BomKind.Standard ? versionLabel : null,
                    ElectricalBomRevision = !string.IsNullOrWhiteSpace(package.ElectricalBomRevision) ? package.ElectricalBomRevision : item.Kind == BomKind.Electrical ? versionLabel ?? "" : ""
                };
                return Display(ForPackage(frozen.Kind == item.Kind ? frozen : frozen with { Kind = item.Kind }, resolved));
            }
            label = DrawingRevision.IsWork(frozen.Revision) || string.IsNullOrWhiteSpace(frozen.Revision)
                ? System.Text.RegularExpressions.Regex.Replace(match.Version!.Label, @"-B(?=\d+$)", "-V") : DrawingRevision.Display(frozen.Revision);
            return Display(label);
        }).ToArray();
    }

    public static string ForHistory(BomItem item, IReadOnlyList<DocumentVersion> history)
    {
        if (!item.SourceDocumentId.HasValue) return DrawingRevision.IsWork(item.Revision) ? "未发布" : item.Revision;
        var released = history.Where(version => version.DocumentId == item.SourceDocumentId
                && version.Status == DocumentVersionStatus.Released)
            .OrderByDescending(version => version.Revision.BaseRevision).FirstOrDefault();
        return released?.Revision.Display ?? "未发布";
    }
}
