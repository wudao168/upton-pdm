using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

public sealed partial class MaterialRelationService
{
    internal sealed record CopyPlan(IReadOnlyList<MaterialRelationSelection> Links, IReadOnlyList<MaterialRelationTemplate> Templates);

    internal static bool IsConfiguredRow(BomItem row) => row.Source == "MaterialRelation" || row.RelationMainBomItemId.HasValue
        || row.RelationAllocations.Count > 0 || row.EngineeringKitRelationAllocations.Count > 0;

    // Use only the chosen frozen snapshot for the actual choices. Today's editable
    // selections can belong to a different release or even a deleted kit.
    internal async Task<CopyPlan> PrepareCopyAsync(IReadOnlyList<BomItem> source, CancellationToken ct)
    {
        var rules = await LoadProjectRelationRulesAsync(source, [], [], ct);
        var mains = await RelationMainsAsync(source, rules.MainCodes, ct);
        var templates = new Dictionary<Guid, MaterialRelationTemplate>();
        var links = new List<MaterialRelationSelection>();
        var accessories = source.Where(row => row.Source == "MaterialRelation" || row.RelationMainBomItemId.HasValue).ToArray();
        var byOwner = accessories.ToLookup(row => row.RelationMainBomItemId);
        var used = new HashSet<Guid>();
        static PdmRuleException Invalid(BomItem item) =>
            new($"所选版本的“{item.DrawingNumber}”关联主料、组合或配件数量无法唯一核实。请核对源项目选配后重新发布并定版，或取消复制BOM。");
        foreach (var main in mains.Where(row => row.RelationAllocations.Count > 0))
        {
            var template = rules.For(main);
            if (template is not { IsArchived: false, PublishedRevision: { } revision }
                || main.RelationAllocations.Any(allocation => allocation.RevisionId != revision.Id || allocation.Quantity <= 0)
                || main.RelationAllocations.Sum(allocation => allocation.Quantity) != main.Quantity)
                throw Invalid(main);
            templates[template.Id] = template;
            var choices = main.RelationAllocations.SelectMany(allocation => allocation.Groups)
                .SelectMany(group => group.OptionIds.Select(optionId => (group.GroupId, OptionId: optionId))).Distinct();
            foreach (var (groupId, optionId) in choices)
            {
                var option = revision.Groups.SingleOrDefault(group => group.Id == groupId)?.Options.SingleOrDefault(entry => entry.Id == optionId)
                    ?? throw Invalid(main);
                var expected = AllocationQuantity(main.RelationAllocations, groupId, option);
                var matches = byOwner[main.Id].Where(row => row.Id != main.Id && row.Source == "MaterialRelation"
                    && row.Quantity == expected && string.Equals(row.DrawingNumber.Trim(), option.MaterialCode, StringComparison.OrdinalIgnoreCase)
                    && U9UnitCatalog.NormalizeBomUnit(row.Unit) == U9UnitCatalog.NormalizeBomUnit(option.UnitCode)).Take(2).ToArray();
                if (matches.Length != 1 || !used.Add(matches[0].Id)) throw Invalid(main);
                links.Add(new(main.ProjectId, main.Id, matches[0].Id, revision.Id, groupId, optionId, expected, "", default));
            }
        }
        if (accessories.FirstOrDefault(row => !used.Contains(row.Id)) is { } orphan) throw Invalid(orphan);
        return new(links, templates.Values.ToArray());
    }

    internal async Task CommitCopyAsync(Guid projectId, string actor, IReadOnlyList<BomItem> copied, IReadOnlyDictionary<Guid, Guid> ids,
        CopyPlan plan, CancellationToken ct)
    {
        var now = timeProvider.GetUtcNow();
        var links = plan.Links.Select(item => item with
        {
            ProjectId = projectId, MainBomItemId = ids[item.MainBomItemId], AccessoryBomItemId = ids[item.AccessoryBomItemId],
            UpdatedBy = actor, UpdatedAt = now
        }).ToArray();
        var selections = links.GroupBy(item => item.MainBomItemId).ToDictionary(group => group.Key,
            group => (IReadOnlyList<MaterialRelationSelection>)group.ToArray());
        var rows = ArchiveBomSource.Kinds.Append(BomKind.Electrical).ToDictionary(kind => kind,
            kind => copied.Where(row => row.Kind == kind).ToList());
        var audit = new AuditEntry(Guid.NewGuid(), now, actor, "bom.relation.copy", nameof(BomItem), projectId.ToString(),
            $"复制关联配件 {links.Length} 行，目标项目待重新核对。");
        // An empty preimage prevents overwriting a target populated after preview.
        // No old reviews or approval fingerprints can count as target confirmation.
        await SaveRelationBatchAsync(projectId, actor, audit, copied.Select(row => row.Kind).ToHashSet(),
            rows, [], [], [], selections, new Dictionary<Guid, IReadOnlyList<MaterialRelationReview>>(), plan.Templates, ct);
    }
}
