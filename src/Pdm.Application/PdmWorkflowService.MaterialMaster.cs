using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

public sealed partial class PdmWorkflowService
{
    // Query-only consumers must not refresh attachment captures or write BOM metadata.
    public async Task<IReadOnlyList<BomItem>> GetReadOnlyBomAsync(Guid projectId, BomKind kind, string actor, UserRole role, CancellationToken ct)
    {
        if (!await repository.HasProjectContentReadAccessAsync(projectId, actor, role, ct))
            throw new UnauthorizedAccessException("当前用户没有该项目的读取权限。");
        return await BomDrawingRevision.CurrentAsync(repository, await ReadCurrentBomAsync(projectId, kind, ct), ct);
    }

    private async Task<IReadOnlyList<BomItem>> ReadCurrentBomAsync(Guid projectId, BomKind kind, CancellationToken ct,
        IReadOnlyList<BomItem>? source = null)
    {
        var items = source ?? await repository.GetBomAsync(projectId, kind, ct);
        if (materialRepository is null || kind is not (BomKind.Standard or BomKind.Electrical)) return items;

        // 料品引用使用当前已批准主档；CAD身份仍由图档对账处理，发布快照不走此入口。
        var codes = items.Where(MaterialService.UsesCurrentMaterialMaster)
            .Select(item => item.DrawingNumber.Trim()).Where(code => code.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (codes.Length == 0) return items;
        var materials = (await materialRepository.FindMaterialsByCodesAsync(codes, ct))
            .ToDictionary(material => material.MaterialCode, StringComparer.OrdinalIgnoreCase);
        return items.Select(item => MaterialService.WithCurrentMaterialMaster(item,
            materials.GetValueOrDefault(item.DrawingNumber.Trim()))).ToArray();
    }

    // Retain provenance across unrelated edits. Once a value is edited it belongs to the BOM.
    private static BomMasterFields RetainedMasterFields(BomItem? previous, BomItem next)
    {
        if (previous is null || previous.MasterFilledFields == BomMasterFields.None) return BomMasterFields.None;
        var fields = previous.MasterFilledFields;
        if (previous.Name != next.Name) fields &= ~BomMasterFields.Name;
        if (previous.Specification != next.Specification) fields &= ~BomMasterFields.Specification;
        if (previous.Brand != next.Brand) fields &= ~BomMasterFields.Brand;
        return fields;
    }

    // Only working rows participate. The raw CAD projection and released snapshots remain independent.
    private static BomItem FillStandardFromMaster(BomItem row, BomItem source, PdmMaterial? master)
    {
        if (row.Kind != BomKind.Standard || !row.SourceDocumentId.HasValue || row.CopiedFromBomItemId.HasValue
            || row.IsPendingClassification || row.IsManualUnmatched || row.IsPendingRemoval || row.IsManuallyExcluded
            || row.EngineeringKitReferenceId.HasValue || row.RelationMainBomItemId.HasValue
            || row.Source is not ("Auto" or "Summary")) return row;

        // A maintained total or an unrelated manual edit can keep the previous row across regeneration.
        // Remove only the old automatic values before consulting the new source and the current master.
        var previous = row.MasterFilledFields;
        if (previous != BomMasterFields.None)
            row = row with
            {
                Name = previous.HasFlag(BomMasterFields.Name) ? source.Name : row.Name,
                Specification = previous.HasFlag(BomMasterFields.Specification) ? source.Specification : row.Specification,
                Brand = previous.HasFlag(BomMasterFields.Brand) ? source.Brand : row.Brand,
                MasterFilledFields = BomMasterFields.None
            };

        if (master is null || master.Kind != MaterialKind.Standard || master.IsArchived || master.U9IsEffective == false
            || master.ApprovalStatus != MaterialApprovalStatus.Approved || string.IsNullOrWhiteSpace(row.DrawingNumber)
            || !string.Equals(master.MaterialCode.Trim(), row.DrawingNumber.Trim(), StringComparison.OrdinalIgnoreCase))
            return row;

        static bool Conflict(string? value, string? expected) =>
            !string.IsNullOrWhiteSpace(value) && !string.IsNullOrWhiteSpace(expected)
            && !string.Equals(value.Trim(), expected.Trim(), StringComparison.OrdinalIgnoreCase);
        if (Conflict(row.Specification, master.Specification) || Conflict(row.Brand, master.Brand)
            || Conflict(source.Specification, master.Specification) || Conflict(source.Brand, master.Brand)
            || Conflict(source.DrawingNumber, row.DrawingNumber)) return row;

        var filled = BomMasterFields.None;
        string? Fill(BomMasterFields field, string? value, string? cad, string? fallback)
        {
            if (!string.IsNullOrWhiteSpace(value) || !string.IsNullOrWhiteSpace(cad)
                || string.IsNullOrWhiteSpace(fallback)) return value;
            filled |= field;
            return fallback.Trim();
        }
        var name = Fill(BomMasterFields.Name, row.Name, source.Name, master.Name);
        var specification = Fill(BomMasterFields.Specification, row.Specification, source.Specification, master.Specification);
        var brand = Fill(BomMasterFields.Brand, row.Brand, source.Brand, master.Brand);
        return filled == BomMasterFields.None ? row : row with
        {
            Name = name ?? string.Empty, Specification = specification, Brand = brand, MasterFilledFields = filled
        };
    }
}
