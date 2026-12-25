using System.Security.Cryptography;
using System.Text.Json;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

public sealed partial class MaterialRelationService
{
    private static string SelectionVersion(BomItem main, MaterialRelationRevision revision, IEnumerable<BomItem> rows,
        IEnumerable<MaterialRelationSelection> selections, IEnumerable<MaterialRelationReview> reviews)
    {
        var snapshot = new
        {
            Main = RelationContent(main), revision.Id, revision.RowVersion,
            Allocations = main.RelationAllocations.Select(FingerprintAllocation),
            Accessories = rows.Where(row => row.RelationMainBomItemId == main.Id || row.EngineeringKitReferenceId == main.Id)
                .OrderBy(row => row.Id).Select(RelationContent),
            Selections = selections.Where(row => row.MainBomItemId == main.Id).OrderBy(row => row.AccessoryBomItemId),
            Reviews = reviews.Where(row => row.MainBomItemId == main.Id).OrderBy(row => row.GroupId)
        };
        return Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(snapshot)));
    }

    private static bool IsReplay(BomItem main, MaterialRelationRevision revision,
        IReadOnlyList<MaterialRelationAllocation> requested, IReadOnlyList<BomItem> rows,
        IReadOnlyList<MaterialRelationSelection> links, IEnumerable<MaterialRelationReview> reviews)
    {
        if (main.RelationAllocations.Count == 0 || !JsonSerializer.SerializeToUtf8Bytes(requested.Select(FingerprintAllocation))
            .AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(main.RelationAllocations.Select(FingerprintAllocation)))) return false;
        var accessories = rows.Where(row => row.RelationMainBomItemId == main.Id).ToArray();
        var expected = requested.SelectMany(allocation => allocation.Groups.SelectMany(group => group.OptionIds.Select(option => (group.GroupId, option)))).ToHashSet();
        if (expected.Count != links.Count || accessories.Length != links.Count ||
            !expected.SetEquals(links.Select(link => (link.GroupId, link.OptionId))) ||
            !accessories.Select(row => row.Id).ToHashSet().SetEquals(links.Select(link => link.AccessoryBomItemId))) return false;
        var fingerprint = CalculateRelationFingerprint(main, accessories, revision.Id);
        var checkedGroups = reviews.Where(review => review.MainBomItemId == main.Id).ToArray();
        var reviewedCount = revision.Groups.Count(group => requested.All(allocation =>
            allocation.Groups.Any(choice => choice.GroupId == group.Id && (choice.OptionIds.Count > 0 || choice.ConfirmNoAccessory))));
        return checkedGroups.Length == reviewedCount && checkedGroups.All(review => review.BomFingerprint == fingerprint);
    }

    private async Task SaveRelationBatchAsync(Guid projectId, string actor, AuditEntry audit, IReadOnlySet<BomKind> kinds,
        Dictionary<BomKind,List<BomItem>> rows, IEnumerable<BomItem> before,
        IEnumerable<MaterialRelationSelection> beforeSelections, IEnumerable<MaterialRelationReview> beforeReviews,
        IReadOnlyDictionary<Guid,IReadOnlyList<MaterialRelationSelection>> selections,
        IReadOnlyDictionary<Guid,IReadOnlyList<MaterialRelationReview>> reviews,
        IEnumerable<MaterialRelationTemplate?> templates, CancellationToken ct)
    {
        var drafts = kinds.Where(kind => kind is BomKind.Standard or BomKind.NonStandard or BomKind.Electrical)
            .Select(kind => new ArchiveBomDraft(kind, rows[kind].Where(IsActive).ToArray(), rows[kind].Any(IsActive))).ToArray();
        var write = new MaterialRelationBomWrite(relations, actor, before.Where(row => kinds.Contains(row.Kind)).ToArray(),
            beforeSelections.Where(row => selections.ContainsKey(row.MainBomItemId)).ToArray(),
            beforeReviews.Where(row => reviews.ContainsKey(row.MainBomItemId)).ToArray(),
            templates.OfType<MaterialRelationTemplate>().DistinctBy(template => template.Id).ToDictionary(template => template.Id, template => template.RowVersion),
            selections, reviews, drafts);
        await repository.ApplyBomBatchAsync(projectId, rows[BomKind.Standard], rows[BomKind.NonStandard], rows[BomKind.Unclassified],
            rows[BomKind.Electrical], rows[BomKind.Virtual], rows[BomKind.ComponentDrawing], [], [audit], ct, affectedKinds: kinds, relationWrite: write);
    }

    private static bool MissingExceptionReason(string? reason) => string.IsNullOrWhiteSpace(reason)
        || reason.Trim() == "工程师确认本次无需配套";

    // Report historical generated rows without inferring ownership from an identical manual material.
    private static string[] IntegrityIssues(IReadOnlyList<BomItem> rows, IReadOnlyList<MaterialRelationSelection> links,
        IReadOnlySet<Guid>? scope, IEnumerable<MaterialRelationOption> options, bool checkMissing = false)
    {
        var ids = rows.Select(row => row.Id).Concat(rows.Where(row => row.EngineeringKitReferenceId.HasValue)
            .Select(row => row.EngineeringKitReferenceId!.Value)).ToHashSet();
        var byAccessory = links.ToLookup(link => link.AccessoryBomItemId);
        var candidates = options.ToArray();
        var codes = candidates.Select(option => option.MaterialCode).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var optionIds = candidates.Select(option => option.Id).ToHashSet();
        var issues = new List<string>();
        foreach (var row in rows.Where(row => row.Source == "MaterialRelation" || row.RelationMainBomItemId.HasValue))
        {
            var owner = row.RelationMainBomItemId;
            // A deleted kit can leave a non-null owner ID. Treat that as an orphan when
            // the replacement kit would generate the same accessory, but keep unrelated scopes independent.
            var validOwner = owner is Guid id && id != row.Id && ids.Contains(id);
            var matches = byAccessory[row.Id].ToArray();
            if (scope is not null && !scope.Contains(row.Id) && !(owner.HasValue && scope.Contains(owner.Value))
                && (validOwner || (matches.Length == 0 ? !codes.Contains(row.DrawingNumber.Trim())
                    : !matches.Any(match => optionIds.Contains(match.OptionId))))) continue;
            if (!validOwner || matches.Length != 1 || matches[0].MainBomItemId != owner)
                issues.Add($"系统配件“{row.DrawingNumber}”第{row.Sequence}行（数量{row.Quantity:0.####}）缺少唯一有效的主料选配记录，请先核对归属及数量。");
        }
        // Saving a confirmed choice can recreate a missing row. Submission cannot.
        if (!checkMissing) return issues.ToArray();
        foreach (var link in links)
        {
            if (scope is not null && !scope.Contains(link.MainBomItemId) && !scope.Contains(link.AccessoryBomItemId)) continue;
            if (ids.Contains(link.MainBomItemId) && !ids.Contains(link.AccessoryBomItemId))
            {
                var main = rows.FirstOrDefault(row => row.Id == link.MainBomItemId || row.EngineeringKitReferenceId == link.MainBomItemId);
                issues.Add($"主料“{main?.EngineeringKitCode ?? main?.DrawingNumber}”的已选配件行不存在或已被排除，请核实原记录。");
            }
        }
        return issues.ToArray();
    }
}
