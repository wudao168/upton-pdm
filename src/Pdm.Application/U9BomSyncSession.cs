using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

// One session per preview/execution. A CAS is committed before the first remote write.
// After a crash, only a readback proving the previous request can clear its intent.
internal sealed class U9BomSyncSession(IU9BomLedgerStore store, U9BomLedger initial,
    IReadOnlyList<U9BomIdentity> identities, U9ReleaseScope? source, HashSet<string> historical,
    TimeProvider clock, bool manual, bool preserveHistoricalHeader = false,
    HistoricalElectricalBomCreation? historicalCreation = null)
{
    private U9BomLedger ledger = initial;
    private U9BomQueryResult? current;
    private static readonly TimeSpan PendingGracePeriod = TimeSpan.FromMinutes(2);
    internal U9BomPendingWrite? Pending => ledger.Pending;
    internal bool PendingCreate => Pending?.Changes.Operation == U9BomWriteOperation.Create;
    internal bool PreservesHistoricalHeader => preserveHistoricalHeader;
    internal HistoricalElectricalBomCreation? HistoricalCreation => historicalCreation;
    public IReadOnlyList<U9BomComponentCommand> Previous => ledger.Rows.Select(row =>
        new U9BomComponentCommand(row.Sequence!.Value, row.ItemCode!, row.UsageQty!.Value,
            row.IssueUomCode!, row.ParentQty!.Value)).ToArray();

    private U9BomComponentReference[] Rows(U9BomQueryResult read) =>
        read.Boms.Where(b => string.Equals(b.ItemCode, ledger.Key.ItemCode, StringComparison.OrdinalIgnoreCase)
            && string.Equals(b.BomVersionCode, ledger.Key.Version, StringComparison.OrdinalIgnoreCase))
            .SelectMany(b => b.Components).Where(row => row.IsDelete != true).ToArray();

    internal void ValidateHistoricalTarget(BomHeaderMaterialLink binding, U9BomQueryResult read)
    {
        if (ledger.Key.ProjectId != binding.ProjectId || ledger.Key.Kind != binding.Kind)
            throw new U9BomReviewRequiredException("历史 BOM 表头与本次发布项目不一致。");
        if (historicalCreation is { } creation)
        {
            if (binding.Kind != ProjectBomHeaderKind.Electrical || ledger.Revision != 0 || read.Boms.Count != 0
                || source?.ReleasePackageIds is not [var packageId] || packageId != creation.Request.ReleasePackageId)
                throw new U9BomReviewRequiredException("目标料号已有 BOM、同步回执或补建依据已变化，已停止创建。");
            return;
        }
        if (preserveHistoricalHeader)
        {
            if (source is null || RowsForHeader(read).Count() != 1)
                throw new U9BomReviewRequiredException("未找到唯一的历史 A1 或本次审批发布依据，请核对原 BOM。");
            return;
        }
        if (read.Boms.Count != 0 && !ledger.VerifiedAt.HasValue)
            throw new U9BomReviewRequiredException("历史 A1 缺少本系统受控回执，已暂停接管原有明细。");
    }

    public void ReadCurrent(U9BomQueryResult read)
    {
        current = read;
        if (ledger.Pending is not { } pending) return;
        try
        {
            U9BomWriteService.VerifyResult(pending.Changes with { InheritEffectiveDateForNewRows = pending.InheritDate,
                    PreserveHistoricalHeader = pending.PreserveHistoricalHeader },
                pending.Before, read);
            ledger = Verified(read, pending.Identities, pending.Source, pending.Changes.Components);
        }
        catch (PdmRuleException)
        {
            if (clock.GetUtcNow() - pending.StartedAt < PendingGracePeriod)
                throw new U9BomReviewRequiredException(pending.ReviewMessage);
            if (U9BomWriteService.Fingerprint(read) != U9BomWriteService.Fingerprint(pending.Before)
                || (PendingCreate && read.Boms.Count != 0))
                throw new U9BomReviewRequiredException("U9C 当前记录与上次写入前后均不一致，已暂停写入，请人工复核。");
            if (!manual && (!PendingCreate || pending.AutomaticCreateBlocked || preserveHistoricalHeader ||
                historicalCreation is not null || pending.PreserveHistoricalHeader || ledger.VerifiedAt.HasValue ||
                ledger.Rows.Count != 0 || pending.Before.ResponseCode != 0 || pending.Before.Boms.Count != 0 ||
                pending.Changes.Components.Count == 0 || !pending.InheritDate || !pending.Identities.SequenceEqual(identities) ||
                pending.Source?.BomVersionId != source?.BomVersionId ||
                !(pending.Source?.ReleasePackageIds ?? []).SequenceEqual(source?.ReleasePackageIds ?? []) ||
                (ledger.Key.Kind != ProjectBomHeaderKind.Master &&
                    source?.BomVersionId is null && source?.ReleasePackageIds.Count is not > 0)))
                throw new U9BomReviewRequiredException("上次写入未核实或审批依据已变化，已暂停自动写入，请人工复核。");
        }
    }

    internal void CheckRetry(string requestHash, string target)
    {
        if (Pending is not { } pending) return;
        if ((pending.TargetFingerprint is not null && pending.TargetFingerprint != target) ||
            (!manual && (!PendingCreate || pending.RequestHash != requestHash)))
            throw new U9BomReviewRequiredException("U9C 接口配置或审批内容已变化，已停止补建，请人工复核。");
    }

    private IEnumerable<U9BomReference> RowsForHeader(U9BomQueryResult read) => read.Boms.Where(b =>
        string.Equals(b.ItemCode, ledger.Key.ItemCode, StringComparison.OrdinalIgnoreCase)
        && string.Equals(b.BomVersionCode, ledger.Key.Version, StringComparison.OrdinalIgnoreCase));

    public void ValidateRows(U9BomQueryResult read, string enterprise, string org)
    {
        if (ledger.Key.Enterprise != enterprise || ledger.Key.Organization != org)
            throw new U9BomReviewRequiredException("U9C 企业或组织已变化，请重新预览。");
        var rows = Rows(read);
        var indexed = rows.ToLookup(r => r.Sequence);
        var managed = ledger.Rows.Select(r => r.ItemCode!).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var sequences = ledger.Rows.Select(r => r.Sequence).ToHashSet();
        var desired = identities.Select(i => i.OfficialCode).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var old in ledger.Rows)
        {
            var matches = indexed[old.Sequence].ToArray();
            if (matches.Length != 1 || !U9BomWriteService.SameCore(old, matches[0]) ||
                !U9BomWriteService.SameAttributes(old, matches[0]))
                throw new U9BomReviewRequiredException($"U9C 子件 {old.ItemCode} 第 {old.Sequence} 行与上次回执不一致，请人工复核。");
        }
        foreach (var row in rows)
        {
            if (row.ItemCode is not { } code) continue;
            if (preserveHistoricalHeader)
            {
                if (!sequences.Contains(row.Sequence) && desired.Contains(code) && !historical.Contains(code))
                    throw new U9BomReviewRequiredException($"U9C 已有同号子件 {code}，但发布快照无法证明它是历史基线，请先复核。");
                continue;
            }
            if (ledger.VerifiedAt.HasValue && (managed.Contains(code) || desired.Contains(code)) && !sequences.Contains(row.Sequence))
                throw new U9BomReviewRequiredException($"U9C 子件 {code} 第 {row.Sequence} 行不属于上次核实的管理行，请人工复核。");
            if (historical.Contains(code) && !managed.Contains(code) && !desired.Contains(code))
                throw new U9BomReviewRequiredException($"U9C 仍有历史子件 {code}，缺少可验证的管理行归属，请人工复核。");
        }
        var oldIds = ledger.Identities.ToLookup(i => i.Code, StringComparer.OrdinalIgnoreCase);
        foreach (var identity in identities)
            if (oldIds[identity.Code].Any(i => i != identity))
                throw new U9BomReviewRequiredException($"料号 {identity.Code} 的主档、正式编码或单位已变更，请人工复核。");
    }

    public async Task BeginAsync(U9BomWriteCommand changes, U9BomQueryResult before, string hash, string target, CancellationToken ct)
    {
        CheckRetry(hash, target);
        var next = ledger with { Revision = ledger.Revision + 1,
            Pending = new(hash, changes with { Session = null }, before, identities, source, clock.GetUtcNow(),
                changes.InheritEffectiveDateForNewRows, changes.PreserveHistoricalHeader)
            {
                TargetFingerprint = target,
                AutomaticCreateBlocked = manual || Pending is not null || ledger.VerifiedAt.HasValue || preserveHistoricalHeader,
                FirstFailure = Pending?.FirstFailure
            } };
        if (historicalCreation is { } creation)
        {
            var request = creation.Request;
            var audit = new AuditEntry(Guid.NewGuid(), next.Pending.StartedAt, creation.Actor, "u9.bom.historical-electrical-create",
                nameof(ReleasePackage), request.ReleasePackageId.ToString(),
                $"已确认补建电气件 {request.ItemCode}/A1，保留主料号 {request.ProjectMotherCode} 第 {request.ProjectChildSequence} 项。冻结明细 {request.ExpectedLines} 项，总量 {request.ExpectedQuantity}。")
                { ProjectScopeId = ledger.Key.ProjectId };
            await store.BeginHistoricalElectricalCreationAsync(next, request.ReleasePackageId, creation.PackageRevision, audit, ct);
        }
        else
            await store.SaveBomLedgerAsync(next, ledger.Revision, ct);
        ledger = next;
    }

    internal async Task RecordCreateFailureAsync(string reason, bool rejected, CancellationToken ct)
    {
        if (Pending is not { } pending || !PendingCreate) return;
        var next = ledger with { Revision = ledger.Revision + 1, Pending = pending with
        {
            FirstFailure = pending.FirstFailure ?? reason,
            AutomaticCreateBlocked = pending.AutomaticCreateBlocked || rejected
        } };
        await store.SaveBomLedgerAsync(next, ledger.Revision, ct);
        ledger = next;
    }

    private U9BomLedger Verified(U9BomQueryResult read, IReadOnlyList<U9BomIdentity> ids, U9ReleaseScope? scope,
        IReadOnlyList<U9BomComponentCommand>? changes)
    {
        var codes = ids.Select(i => i.OfficialCode).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var managedSequences = preserveHistoricalHeader
            ? ledger.Rows.Select(row => row.Sequence).Concat((changes ?? []).Select(row => (int?)row.Sequence)).ToHashSet()
            : null;
        var rows = Rows(read).Where(row => row.ItemCode is not null && codes.Contains(row.ItemCode)
            && (managedSequences is null || managedSequences.Contains(row.Sequence))).ToArray();
        if (rows.Any(r => r.Sequence is null || r.ParentQty is null || r.IssueUomCode is null || r.UsageQty is null))
            throw new U9BomReviewRequiredException("U9C 回查子件信息不完整，请人工复核。");
        return ledger with { Rows = rows, Identities = ids, Source = scope, VerifiedAt = clock.GetUtcNow(), Pending = null };
    }

    public async Task ConfirmAsync(U9BomQueryResult? read, CancellationToken ct)
    {
        var next = Verified(read ?? current!, identities, source, ledger.Pending?.Changes.Components) with { Revision = ledger.Revision + 1 };
        await store.SaveBomLedgerAsync(next, ledger.Revision, ct);
        ledger = next;
    }
}
