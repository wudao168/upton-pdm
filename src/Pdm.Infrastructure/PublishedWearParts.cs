using System.Data.Common;
using System.Text.Json;
using Dapper;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Infrastructure;

internal static class PublishedWearParts
{
    internal static BomItem[] Select(ReleasePackage package)
    {
        IEnumerable<BomItem> rows = package.Scope switch
        {
            ReleaseScope.StandardFormal => package.StandardBomSnapshot,
            ReleaseScope.NonStandardWithDrawing => package.NonStandardBomSnapshot,
            ReleaseScope.ElectricalFormal => package.ElectricalBomSnapshot,
            ReleaseScope.LegacyCombined => (package.StandardBomSnapshot.Count + package.NonStandardBomSnapshot.Count > 0
                ? package.StandardBomSnapshot.Concat(package.NonStandardBomSnapshot)
                : package.MechanicalBomSnapshot).Concat(package.ElectricalBomSnapshot),
            _ => []
        };
        var selected = package.SelectedBomItemIds.ToHashSet();
        return rows.Where(item => item.ProjectId == package.ProjectId && item.IsWearPart && item.Quantity > 0
            && !item.IsManuallyExcluded && !item.IsReleaseExcluded && !item.IsPendingRemoval && !item.IsPendingClassification
            && (selected.Count == 0 || selected.Contains(item.Id))).DistinctBy(item => item.Id).ToArray();
    }

    internal static IEnumerable<SparePart> Merge(ReleasePackage package, BomItem[] items, string category,
        IReadOnlyDictionary<Guid,string> codes, IEnumerable<SpareDrawing> drawings, IEnumerable<SparePart> existing)
    {
        var byIdentity = existing.ToDictionary(part => part.Identity);
        var bySource = existing.SelectMany(part => (part.ReleasedSourceIds ?? []).Select(id => (id, part)))
            .ToLookup(pair => pair.id, pair => pair.part);
        var used = new HashSet<Guid>();
        var models = (package.VersionBindings ?? []).Where(binding => binding.DrawingModelDocumentId.HasValue)
            .ToLookup(binding => binding.DocumentId, binding => binding.DrawingModelDocumentId!.Value);
        var modelDrawings = drawings.SelectMany(d => models[d.DocumentId!.Value].Select(id => (id,d)))
            .ToLookup(pair => pair.id, pair => pair.d);
        var parts = items.Select(item =>
        {
            var label = item.Kind switch
            {
                BomKind.Standard => package.StandardBomRevision,
                BomKind.Electrical => package.ElectricalBomRevision,
                _ => package.NonStandardBomRevision
            };
            var files = SparePartService.Attachments(item);
            if (item.SourceDocumentId is Guid model) files.AddRange(modelDrawings[model].DistinctBy(d => d.VersionId));
            var code = codes.GetValueOrDefault(item.Id) ?? item.DrawingNumber;
            var part = SparePartService.FromBom(package.ProjectId, item.Kind, item, code.Trim(), label ?? package.Number, files, category);
            return (part, source: item.ReleaseTrackingId == Guid.Empty ? item.Id : item.ReleaseTrackingId);
        });
        foreach (var group in parts.GroupBy(row => row.part.Identity).OrderByDescending(group => byIdentity.ContainsKey(group.Key)))
        {
            var amount = group.Sum(row => row.part.Quantity);
            var sources = group.Select(row => row.source).Distinct().Order().ToArray();
            var next = group.First().part with { Quantity = amount, QuantityPerSet = amount, ReleasedSourceIds = sources };
            var previous = byIdentity.GetValueOrDefault(group.Key) ?? sources.SelectMany(id => bySource[id])
                .FirstOrDefault(part => !used.Contains(part.Id) && part.SourceKind == next.SourceKind);
            if (previous is not null)
            {
                used.Add(previous.Id);
                next = next with { Id = previous.Id, RowVersion = previous.RowVersion + 1, ManualPrice = previous.ManualPrice,
                    Category = previous.Category, Note = previous.Note,
                    Quantity = previous.Quantity == previous.QuantityPerSet ? amount : previous.Quantity };
            }
            yield return next;
        }
    }
}

public sealed partial class MySqlPdmRepository
{
    private static async Task SyncPublishedWearPartsAsync(DbConnection connection, DbTransaction transaction,
        ReleasePackage package, CancellationToken ct)
    {
        var items = PublishedWearParts.Select(package);
        if (items.Length == 0) return;
        var company = await connection.QuerySingleAsync<Guid?>(new CommandDefinition(
            "SELECT organization_id FROM project WHERE id=@ProjectId FOR UPDATE", new { package.ProjectId }, transaction, cancellationToken: ct));
        if (!company.HasValue) return;
        var args = new { Company = company.Value, package.ProjectId, PackageId = package.Id };
        var json = await connection.QuerySingleOrDefaultAsync<string>(new CommandDefinition(
            "SELECT payload_json FROM spare_part_categories WHERE company_id=@Company", args, transaction, cancellationToken: ct));
        var categories = json is null ? SpareCategorySettings.Default : SparePartPersistence.Read<SpareCategorySettings>(json);
        var codes = await MySqlMaterialRepository.ReadBomCodesAsync(connection, transaction, items.Select(item => item.Id).ToArray(), ct);
        var drawings = new List<SpareDrawing>();
        var bindings = (package.VersionBindings ?? []).Where(b => b.DrawingModelDocumentId.HasValue).ToArray();
        if (bindings.Length > 0)
        {
            var versions = await connection.QueryAsync<WearDrawingRow>(new CommandDefinition("""
                SELECT d.file_name,v.revision_label,v.document_id,v.id,v.preview_format,v.release_package_id
                FROM document_version v JOIN document d ON d.id=v.document_id
                WHERE d.project_id=@ProjectId AND d.kind='Drawing' AND v.version_status='Released'
                  AND (v.release_package_id=@PackageId OR v.id IN @Ids)
                """, new { package.ProjectId, PackageId = package.Id, Ids = bindings.Select(b => b.VersionId).ToArray() },
                transaction, cancellationToken: ct));
            drawings.AddRange(versions.GroupBy(row => row.DocumentId).Select(group =>
            {
                var row = group.OrderByDescending(v => v.ReleasePackageId == package.Id).First();
                return new SpareDrawing(row.FileName, row.RevisionLabel, row.DocumentId, row.Id, null, row.PreviewFormat == "Pdf");
            }));
        }
        var rows = await connection.QueryAsync<string>(new CommandDefinition(
            "SELECT payload_json FROM spare_part WHERE company_id=@Company AND project_id=@ProjectId FOR UPDATE",
            args, transaction, cancellationToken: ct));
        var existing = rows.Select(SparePartPersistence.Read<SparePart>).ToArray();
        var changes = PublishedWearParts.Merge(package, items, categories.Preferred("Wear"), codes, drawings, existing);
        foreach (var chunk in changes.Chunk(200))
        {
            var parameters = new DynamicParameters(args);
            var values = new List<string>();
            for (var index = 0; index < chunk.Length; index++)
            {
                var part = chunk[index];
                parameters.Add($"Id{index}", part.Id);
                parameters.Add($"Hash{index}", SparePartPersistence.Hash(part));
                parameters.Add($"Version{index}", part.RowVersion);
                parameters.Add($"Payload{index}", JsonSerializer.Serialize(part));
                values.Add($"(@Company,@Id{index},@ProjectId,@Hash{index},@Version{index},@Payload{index})");
            }
            await connection.ExecuteAsync(new CommandDefinition(
                "INSERT INTO spare_part(company_id,id,project_id,identity_hash,row_version,payload_json) VALUES "
                + string.Join(",",values) + " ON DUPLICATE KEY UPDATE identity_hash=VALUES(identity_hash),"
                + "row_version=VALUES(row_version),payload_json=VALUES(payload_json)", parameters, transaction, cancellationToken: ct));
        }
    }

    private sealed class WearDrawingRow
    {
        public Guid Id { get; init; }
        public Guid DocumentId { get; init; }
        public Guid? ReleasePackageId { get; init; }
        public string FileName { get; init; } = "";
        public string RevisionLabel { get; init; } = "";
        public string? PreviewFormat { get; init; }
    }
}

public sealed partial class InMemoryPdmRepository
{
    private void SyncPublishedWearParts(ReleasePackage package)
    {
        if (projects.GetValueOrDefault(package.ProjectId)?.OrganizationId is not Guid company) return;
        var items = PublishedWearParts.Select(package);
        if (items.Length == 0) return;
        var existing = spareParts.Where(x => x.Key.Company == company && x.Value.ProjectId == package.ProjectId).Select(x => x.Value).ToArray();
        var category = spareCategories.GetValueOrDefault(company, SpareCategorySettings.Default).Preferred("Wear");
        var drawings = (package.VersionBindings ?? []).Where(b => b.DrawingModelDocumentId.HasValue)
            .Select(b => versions.Values.FirstOrDefault(v => v.DocumentId == b.DocumentId && v.ReleasePackageId == package.Id)
                ?? versions.GetValueOrDefault(b.VersionId))
            .OfType<DocumentVersion>().Where(v => v.Status == DocumentVersionStatus.Released
                && documents.GetValueOrDefault(v.DocumentId)?.ProjectId == package.ProjectId)
            .Select(v => new SpareDrawing(documents[v.DocumentId].FileName, v.Revision.Display,
                v.DocumentId, v.Id, null, v.Preview?.Format == DocumentPreviewFormat.Pdf));
        foreach (var part in PublishedWearParts.Merge(package, items, category, new Dictionary<Guid,string>(), drawings, existing))
            spareParts[(company, part.Id)] = part;
    }
}
