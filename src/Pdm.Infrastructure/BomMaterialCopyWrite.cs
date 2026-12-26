using Dapper;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Infrastructure;

// Both stores re-check the original and the request inside the project write lock.
internal static class BomMaterialCopyWrite
{
    public static void Protect(IEnumerable<BomItem> stored, IReadOnlyCollection<BomItem> incoming)
    {
        var copies = stored.Where(row => row.CopiedFromBomItemId.HasValue).ToDictionary(row => row.Id);
        var active = new Dictionary<(Guid?, string?), List<BomItem>>();
        var originals = copies.Count == 0 ? [] : incoming.Where(row => row.Kind == BomKind.NonStandard
            && !row.CopiedFromBomItemId.HasValue && row.SourceDocumentId.HasValue && !BomMaterialCodeApplicationRules.IsRemoved(row)).ToArray();
        var byModel = originals.ToLookup(row => (row.SourceDocumentId, row.SourceConfiguration));
        foreach (var row in incoming)
        {
            if (!row.CopiedFromBomItemId.HasValue && !row.CopiedFromReleasePackageId.HasValue && row.Source != "MaterialCopy"
                && row.SourceInstancePath?.StartsWith("material-copy/", StringComparison.OrdinalIgnoreCase) != true) continue;
            if (!copies.Remove(row.Id, out var existing) || row.ProjectId != existing.ProjectId
                || row.Kind != existing.Kind || row.Source != existing.Source || row.SourceInstancePath != existing.SourceInstancePath
                || row.CopiedFromBomItemId != existing.CopiedFromBomItemId || row.CopiedFromReleasePackageId != existing.CopiedFromReleasePackageId
                || row.SourceDocumentId != existing.SourceDocumentId || row.SourceConfiguration != existing.SourceConfiguration
                || row.DrawingNumber != existing.DrawingNumber
                || !string.IsNullOrWhiteSpace(existing.DrawingNumber) && !MaterialService.SameManufacturingProcess(row, existing))
                throw new PdmConflictException("非标件副本来源、工艺或料号已变化，请刷新后重试。不同工艺请复制为新物料。");
            if (BomMaterialCodeApplicationRules.IsRemoved(row)) continue;
            var key = (row.SourceDocumentId, row.SourceConfiguration);
            if (!active.TryGetValue(key, out var variants)) active[key] = variants = [];
            if (variants.Concat(byModel[key]).Any(other => MaterialService.SameManufacturingProcess(row, other)))
                throw new PdmConflictException(MaterialService.DuplicateProcessMessage);
            variants.Add(row);
        }
        if (copies.Count > 0) throw new PdmConflictException("非标件BOM有新增或遗漏的副本，请刷新后重试。删除副本请移入回收站。");
    }

    public static BomItem Apply(ReleasePackage package, BomItem item, IReadOnlyDictionary<Guid, string> codes)
    {
        if (!codes.TryGetValue(item.Id, out var code)) return item;
        if (item.CopiedFromBomItemId.HasValue && (package.State != ReleasePackageState.Publishing || string.IsNullOrWhiteSpace(code)
            || !package.SelectedBomItemIds.Contains(item.Id) || !string.IsNullOrWhiteSpace(item.DrawingNumber) && item.DrawingNumber != code))
            throw new PdmConflictException("非标件副本只能在本次发布终审后回填独立料号，且不能替换已有料号。");
        return item with { DrawingNumber = code };
    }

    public static BomItem? Check(BomItem copy, BomItem original, IReadOnlyList<BomItem> rows, IEnumerable<BomReleaseLock> locks)
    {
        if (copy.ProjectId != original.ProjectId || copy.Kind != BomKind.NonStandard || original.Kind != BomKind.NonStandard
            || copy.Id == Guid.Empty || copy.Id == original.Id || copy.CopiedFromBomItemId != original.Id
            || copy.CopiedFromReleasePackageId is null || copy.SourceDocumentId is null || copy.SourceDocumentId != original.SourceDocumentId
            || copy.SourceConfiguration != original.SourceConfiguration || copy.Source != "MaterialCopy"
            || copy.SourceInstancePath != $"material-copy/{copy.Id:N}" || copy.ReleaseTrackingId != copy.Id
            || copy.Quantity <= 0 || !string.IsNullOrWhiteSpace(copy.DrawingNumber))
            throw new PdmRuleException("复制非标件的来源或物料标识无效，请刷新后重试。");
        if (rows.FirstOrDefault(row => row.Id == copy.Id) is { } existing)
        {
            if (existing.ProjectId == copy.ProjectId && existing.CopiedFromBomItemId == original.Id
                && existing.CopiedFromReleasePackageId == copy.CopiedFromReleasePackageId
                && !BomMaterialCodeApplicationRules.IsRemoved(existing) && !existing.IsPendingRemoval
                && SameContent(existing, copy with { DrawingNumber = existing.DrawingNumber })) return existing;
            throw new PdmConflictException("本次复制请求已用于其他内容或副本已修改，请刷新非标件BOM。");
        }
        BomReleaseLock.EnsureAvailable(locks, [original]);
        var source = rows.FirstOrDefault(row => row.Id == original.Id);
        if (source is null || source.Kind != BomKind.NonStandard || source.ProjectId != copy.ProjectId
            || BomMaterialCodeApplicationRules.IsRemoved(source) || source.IsPendingRemoval || source.IsPendingClassification
            || source.IsManualUnmatched || source.IsReleaseExcluded || !SameContent(source, original))
            throw new PdmConflictException("原非标件已变化，请刷新BOM后重新复制。");
        if (MaterialService.SameManufacturingProcess(source, copy))
            throw new PdmRuleException(MaterialService.DuplicateProcessMessage);
        if (rows.Any(row => row.ProjectId == copy.ProjectId && row.CopiedFromBomItemId.HasValue
            && row.SourceDocumentId == copy.SourceDocumentId && row.SourceConfiguration == copy.SourceConfiguration
            && !BomMaterialCodeApplicationRules.IsRemoved(row) && MaterialService.SameManufacturingProcess(row, copy)))
            throw new PdmConflictException(MaterialService.DuplicateProcessMessage);
        return null;
    }

    // Do not compare generated view tokens, collection identities, sequence numbers or timestamps.
    private static bool SameContent(BomItem left, BomItem right) =>
        (left.Id, left.Kind, left.Source, left.SourceDocumentId, left.SourceConfiguration, left.SourceInstancePath,
            left.DrawingNumber, left.Name, left.Specification, left.Quantity, left.Unit, left.Revision, left.Material,
            left.SurfaceTreatment, left.HeatTreatment, left.Brand, left.Remark, left.Weight, left.ImpactStage, left.IsWearPart)
        == (right.Id, right.Kind, right.Source, right.SourceDocumentId, right.SourceConfiguration, right.SourceInstancePath,
            right.DrawingNumber, right.Name, right.Specification, right.Quantity, right.Unit, right.Revision, right.Material,
            right.SurfaceTreatment, right.HeatTreatment, right.Brand, right.Remark, right.Weight, right.ImpactStage, right.IsWearPart);

    public static AuditEntry Audit(BomItem copy, string actor, DateTimeOffset now) =>
        new(Guid.NewGuid(), now, actor, "bom.material-copy", nameof(BomItem), copy.ProjectId.ToString(),
            $"非标件复制为新物料，原件{copy.CopiedFromBomItemId}，来源发布包{copy.CopiedFromReleasePackageId}，新物料{copy.Id}。");
}

public sealed partial class InMemoryPdmRepository
{
    public async Task<BomItem> AppendMaterialCopyAsync(BomItem copy, BomItem original, string actor, CancellationToken ct)
    {
        using var projectGate = await BomMaterialCodeApplicationRules.EnterProjectAsync(copy.ProjectId, ct);
        lock (gate)
        {
            ct.ThrowIfCancellationRequested();
            if (!projects.TryGetValue(copy.ProjectId, out var project) || !project.IsActive)
                throw new PdmNotFoundException("项目不存在或已停用。");
            var locks = packages.Values.Where(p => p.ProjectId == copy.ProjectId && BomReleaseLock.ActiveStates.Contains(p.State))
                .Select(BomReleaseLock.From);
            if (BomMaterialCopyWrite.Check(copy, original, bomItems, locks) is { } retry) return retry;
            var last = bomItems.Where(row => row.ProjectId == copy.ProjectId && row.Kind == copy.Kind)
                .Select(row => row.Sequence).DefaultIfEmpty().Max();
            var saved = copy with { Sequence = checked(last + 1) };
            bomItems.Add(saved);
            ValidationWork[copy.ProjectId] = 0;
            audits.Enqueue(BomMaterialCopyWrite.Audit(saved, actor, timeProvider.GetUtcNow()));
            return saved;
        }
    }
}

public sealed partial class MySqlPdmRepository
{
    public async Task<BomItem> AppendMaterialCopyAsync(BomItem copy, BomItem original, string actor, CancellationToken ct)
    {
        var projectId = copy.ProjectId;
        using var projectGate = await BomMaterialCodeApplicationRules.EnterProjectAsync(projectId, ct);
        await using var connection = await OpenAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        var active = await connection.ExecuteScalarAsync<int>(new CommandDefinition(
            "SELECT COUNT(*) FROM project WHERE id=@projectId AND is_active=1 FOR UPDATE",
            new { projectId }, transaction, cancellationToken: ct));
        if (active != 1) throw new PdmNotFoundException("项目不存在或已停用。");
        var locks = await ReadBomLocksAsync(connection, [projectId], ct, transaction);
        var rows = await connection.QueryAsync<BomRow>(new CommandDefinition("""
            SELECT * FROM bom_item WHERE project_id=@projectId
            AND (id IN (@OriginalId,@CopyId) OR (source_document_id=@SourceDocumentId AND copied_from_bom_item_id IS NOT NULL)) FOR UPDATE
            """, new { projectId, OriginalId = original.Id, CopyId = copy.Id, copy.SourceDocumentId },
            transaction, cancellationToken: ct));
        if (BomMaterialCopyWrite.Check(copy, original, rows.Select(MapBomItem).ToArray(), locks) is { } retry)
        {
            await transaction.CommitAsync(ct);
            return retry;
        }
        var last = await connection.ExecuteScalarAsync<int>(new CommandDefinition(
            "SELECT COALESCE(MAX(sequence_no),0) FROM bom_item WHERE project_id=@projectId AND bom_kind='NonStandard' FOR UPDATE",
            new { projectId }, transaction, cancellationToken: ct));
        var saved = copy with { Sequence = checked(last + 1) };
        var now = timeProvider.GetUtcNow();
        await WriteBomItemAsync(connection, transaction, projectId, saved, now.UtcDateTime, false, ct);
        await InsertAuditEntriesAsync(connection, transaction, [BomMaterialCopyWrite.Audit(saved, actor, now)], ct);
        await MySqlValidationPlanRepository.QueueProjectAsync(connection, transaction, projectId, ct);
        await transaction.CommitAsync(ct);
        return saved;
    }
}
