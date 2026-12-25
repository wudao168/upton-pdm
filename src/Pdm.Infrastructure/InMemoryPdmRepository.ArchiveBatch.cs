using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Infrastructure;

public sealed partial class InMemoryPdmRepository
{
    private readonly Dictionary<Guid, ArchiveBatchReceipt> archiveBatchReceipts = new();
    private readonly HashSet<Guid> abandonedArchiveBatches = new();
    private readonly Dictionary<Guid, (ArchiveBatchFollowup Work, DateTimeOffset NextAttempt)> archiveBatchFollowups = new();

    public Task<ArchiveBatchReceipt?> FindArchiveBatchAsync(Guid batchId, CancellationToken cancellationToken)
    { lock (gate) return Task.FromResult(archiveBatchReceipts.GetValueOrDefault(batchId)); }

    public Task<ArchiveBatchReceipt> CheckInBatchVersionsAsync(Guid batchId, string requestHash, string actor, Guid sessionId,
        IReadOnlyList<ArchiveBatchFile> files, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            if (abandonedArchiveBatches.Contains(batchId))
                throw new PdmConflictException("原存档批次已结束，请按当前图档重新存档。");
            if (archiveBatchReceipts.TryGetValue(batchId, out var existing))
                return Task.FromResult(ArchiveBatchRules.RequireMatchingReceipt(existing, actor, requestHash));
            var oldDocuments = documents.ToDictionary(); var oldVersions = versions.ToDictionary();
            var oldSnapshots = referenceSnapshots.ToDictionary(); var oldRoots = referenceRoots.ToDictionary();
            var oldHistory = referenceSnapshotHistory.ToDictionary(); var oldFingerprints = documentSourceFingerprints.ToDictionary();
            var oldPending = pendingArchiveDocuments.ToDictionary(); var oldRelations = documentRelations.ToDictionary();
            var oldHandoffs = editHandoffs.ToDictionary();
            var oldPackages = packages.ToDictionary();
            try
            {
                var ordered = ArchiveBatchRules.Order(files);
        var planned = ordered.Select(file => file.DocumentId).ToHashSet();
                var projectId = ordered[0].Commit.ReferenceSnapshot.ProjectId;
                if (!projects.TryGetValue(projectId, out var project) || !project.IsActive)
                    throw new PdmConflictException("项目不存在或已停用，不能提交存档。");
                MaterializeArchiveRegistrations(batchId, projectId, actor, sessionId, ordered.Select(file => file.DocumentId).ToArray());
                var previousDocuments = new List<PdmDocument>();
                var results = new Dictionary<Guid, DocumentCheckInResult>();
                foreach (var file in ordered)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!documents.TryGetValue(file.DocumentId, out var owner) || owner.ProjectId != projectId)
                        throw new PdmRuleException("整批存档包含其他项目的图档，已取消提交。");
                    var commit = ArchiveBatchRules.BindCommittedReferences(file.Commit, results);
                    previousDocuments.Add(owner);
                    if (file.RestoreHistoricalVersion)
                    {
                        ArchiveBatchRules.ValidateRestoreSession(owner, actor, file.ExpectedCheckoutSessionId);
                        if (commit.SourceVersionId is not Guid sourceId || !versions.TryGetValue(sourceId, out var source) || source.DocumentId != file.DocumentId)
                            throw new PdmRuleException("恢复来源版本无效。");
                        if (owner.CheckoutSessionId is null)
                            documents[file.DocumentId] = owner with { CheckedOutBy = actor, CheckoutSessionId = sessionId };
                        commit = commit with { IsHistoricalRestore = true };
                    }
                    foreach (var node in ArchiveBatchRules.References(commit.ReferenceSnapshot.Root).Where(node => node.Status != ReferenceNodeStatus.Virtual))
                    {
                        if (node.DocumentId is not Guid id || !documents.TryGetValue(id, out var document)
                            || document.ProjectId != projectId || document.DeletedAt.HasValue || document.PurgedAt.HasValue
                            || document.Kind != node.Kind || !string.Equals(document.FileName, node.FileName, StringComparison.OrdinalIgnoreCase)
                            || (!(ArchiveDeferredReferences.IsDeferred(node) && planned.Contains(id))
                                && (node.Revision is null || !versions.Values.Any(version => version.DocumentId == id && version.Revision == node.Revision))))
                            throw new PdmRuleException("引用图档未完整存档，整批提交已取消：" + node.FileName);
                    }
                    results[file.DocumentId] = CheckInVersionCore(file.DocumentId, actor, sessionId, commit, file.DrawingReviewWritebackId, cancellationToken, batchId).GetAwaiter().GetResult();
                    if (commit.ReferenceSnapshot.Root.Kind == DocumentKind.Drawing)
                    {
                        var models = DrawingModelRelations.KnownModels(commit.ReferenceSnapshot.Root)
                            .Select(node => node.DocumentId!.Value).Distinct().ToArray();
                        // A partial read may add verified models, but cannot prove that an old relation was removed.
                        if (!commit.ReferenceSnapshot.Root.StructureIndexPending)
                            foreach (var key in documentRelations.Keys.Where(key => key.DrawingId == file.DocumentId).ToArray()) documentRelations.TryRemove(key, out _);
                        foreach (var modelId in models) documentRelations[(file.DocumentId, modelId)] = new(modelId, file.DocumentId);
                    }
                }
                foreach (var file in ordered)
                {
                    var result = results[file.DocumentId];
                    if (!result.VersionCreated || result.Version is null
                        || !ArchiveBatchRules.References(result.Version.ReferenceSnapshot).Any(node => node.IsContextReference || node.ReferenceTypeUnverified)) continue;
                    var root = ArchiveBatchRules.BindContextReferences(result.Version.ReferenceSnapshot, results);
                    var version = result.Version with { ReferenceSnapshot = root };
                    versions[version.Id] = version;
                    results[file.DocumentId] = result with { Version = version };
                    var snapshot = ArchiveSafety.Rehash(file.Commit.ReferenceSnapshot with { Root = root });
                    referenceSnapshotHistory[snapshot.SnapshotId] = snapshot;
                    if (file.Commit.IsProjectRoot) referenceRoots[(projectId, file.DocumentId)] = snapshot;
                }
                foreach (var result in results.Values.ToArray())
                {
                    if (!result.VersionCreated || result.Version is null || result.Document.Kind != DocumentKind.Drawing) continue;
                    var adopted = AdoptArchivedReviewDrawing(result.Document, result.Version);
                    documents[adopted.Id] = adopted;
                    results[adopted.Id] = result with { Document = adopted };
                }
                RefreshWorkingReferenceRoots(projectId, actor, timeProvider.GetUtcNow());
                var receipt = new ArchiveBatchReceipt(batchId, projectId, actor, requestHash, ordered.Select(file => results[file.DocumentId]).ToArray()) { FollowupPending = true };
                archiveBatchReceipts[batchId] = receipt;
                foreach (var result in receipt.Results.Where(result => result.VersionCreated && result.Version is not null))
                    foreach (var item in archiveUploads.Values.Where(item => item.Session.ArchiveContext!.DocumentId == result.Document.Id
                        && string.Equals(item.Session.TargetRelativePath!.Replace('\\','/'), result.Version!.StorageRelativePath.Replace('\\','/'), StringComparison.OrdinalIgnoreCase)).ToArray())
                        archiveUploads[item.Session.Id] = (item.Session, "Adopted");
                archiveBatchFollowups[batchId] = (ArchiveBatchFollowup.Create(receipt, previousDocuments), timeProvider.GetUtcNow());
                foreach (var file in ordered)
                    audits.Enqueue(new(Guid.NewGuid(), timeProvider.GetUtcNow(), actor,
                        file.RestoreHistoricalVersion ? "document.version.restore" : "document.checkin.batch", "PdmDocument", file.DocumentId.ToString(), "整批存档：" + batchId));
                return Task.FromResult(receipt);
            }
            catch
            {
                RestoreArchiveState(documents, oldDocuments); RestoreArchiveState(versions, oldVersions);
                RestoreArchiveState(referenceSnapshots, oldSnapshots); RestoreArchiveState(referenceRoots, oldRoots);
                RestoreArchiveState(referenceSnapshotHistory, oldHistory); RestoreArchiveState(documentSourceFingerprints, oldFingerprints);
                RestoreArchiveState(pendingArchiveDocuments, oldPending); RestoreArchiveState(documentRelations, oldRelations);
                RestoreArchiveState(editHandoffs, oldHandoffs);
                RestoreArchiveState(packages, oldPackages);
                throw;
            }
        }
    }

    private static void RestoreArchiveState<TKey, TValue>(IDictionary<TKey, TValue> target, IDictionary<TKey, TValue> source) where TKey : notnull
    { target.Clear(); foreach (var pair in source) target[pair.Key] = pair.Value; }

    private void QueueDeferredBom(ArchiveBatchFollowup item) =>
        archiveBatchFollowups[item.Receipt.BatchId] = (item, timeProvider.GetUtcNow());

    public Task<IReadOnlyList<ArchiveBatchFollowup>> ListArchiveBatchFollowupsAsync(int limit, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            bool Waiting(ArchiveBatchFollowup item) => item.ReleaseWait is { PackageIds.Length: > 0 } wait
                && wait.PackageIds.All(id => packages.TryGetValue(id, out var package)
                    && package.ProjectId == item.Receipt.ProjectId && BomReleaseLock.ActiveStates.Contains(package.State));
            var now = timeProvider.GetUtcNow();
            var claimedUntil = now.AddMinutes(5);
            var pending = archiveBatchFollowups.Values.Where(item => (item.NextAttempt <= now
                || item.NextAttempt == DateTimeOffset.MaxValue && !SameUnitInputs(item.Work))
                && (!item.Work.HandoffsComplete || !Waiting(item.Work)
                    || !referenceSnapshots.ContainsKey(item.Work.Receipt.ProjectId)))
                .OrderBy(item => item.NextAttempt).Take(Math.Clamp(limit, 1, 20))
                .Select(item => item.Work with { ClaimedUntil = claimedUntil }).ToArray();
            foreach (var work in pending) archiveBatchFollowups[work.Receipt.BatchId] = (work, claimedUntil);
            return Task.FromResult<IReadOnlyList<ArchiveBatchFollowup>>(pending);
        }
    }

    private bool SameUnitInputs(ArchiveBatchFollowup work) =>
        work.UnitWait is { } wait && referenceSnapshots.TryGetValue(work.Receipt.ProjectId, out var snapshot)
        && documents.TryGetValue(wait.SourceDocumentId, out var document) && document.ProjectId == work.Receipt.ProjectId
        && versions.TryGetValue(wait.SourceVersionId, out var version) && version.DocumentId == document.Id
        && wait.Matches(snapshot.SnapshotId, snapshot.Sha256, systemSettings.BomUnitProperty,
            version.Id, version.Revision.Display, version.Sha256, document.Revision.Display);

    public Task<ArchiveBomUnitWait?> FindArchiveBomUnitWaitAsync(Guid projectId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (gate)
            return Task.FromResult(archiveBatchFollowups.Values.Where(x => x.Work.Receipt.ProjectId == projectId)
                .Select(x => x.Work.UnitWait).FirstOrDefault(wait => wait is not null));
    }

    public Task<string?> FindArchiveBomWarningAsync(Guid projectId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (gate)
            return Task.FromResult(archiveBatchFollowups.Values.Where(x => x.Work.Receipt.ProjectId == projectId)
                .OrderByDescending(x => x.Work.UnitWait is not null)
                .Select(x => x.Work.UnitWait?.Message ?? x.Work.ReleaseWait?.Message).FirstOrDefault(value => value is not null));
    }

    public Task FinishArchiveBomFollowupsAsync(IReadOnlyList<ArchiveBatchFollowup> work, ArchiveBomUnitWait? wait, CancellationToken ct,
        ArchiveBomReleaseWait? releaseWait = null)
    {
        lock (gate)
        {
            ct.ThrowIfCancellationRequested();
            var active = work.Where(item => archiveBatchFollowups.TryGetValue(item.Receipt.BatchId, out var stored)
                && (item.ClaimedUntil is null || item.ClaimedUntil == stored.NextAttempt)).ToArray();
            if (active.Any(item => !item.ReconciliationOnly && !archiveBatchReceipts.ContainsKey(item.Receipt.BatchId)))
                throw new PdmConflictException("存档回执待核对，已保留后续任务。");
            foreach (var item in active)
            {
                var id = item.Receipt.BatchId;
                var next = archiveBatchFollowups[id].Work;
                var pending = wait is not null || releaseWait is not null;
                var receipt = (next.ReconciliationOnly ? next.Receipt : archiveBatchReceipts[id]) with
                    { FollowupPending = pending, BomUpdateError = wait?.Message ?? releaseWait?.Message };
                if (!next.ReconciliationOnly) archiveBatchReceipts[id] = receipt;
                if (!pending) archiveBatchFollowups.Remove(id);
                else archiveBatchFollowups[id] = (next with
                    { UnitWait = wait, ReleaseWait = releaseWait, Receipt = receipt, ClaimedUntil = null },
                    wait is not null ? DateTimeOffset.MaxValue : timeProvider.GetUtcNow());
            }
        }
        return Task.CompletedTask;
    }

    public Task MarkArchiveHandoffsCompleteAsync(Guid batchId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (gate)
        {
            if (archiveBatchFollowups.TryGetValue(batchId, out var item))
                archiveBatchFollowups[batchId] = (item.Work with { HandoffsComplete = true }, item.NextAttempt);
            return Task.CompletedTask;
        }
    }

    public Task CompleteArchiveBatchFollowupAsync(Guid batchId, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            archiveBatchFollowups.Remove(batchId);
            if (archiveBatchReceipts.TryGetValue(batchId, out var receipt)) archiveBatchReceipts[batchId] = receipt with { FollowupPending = false, BomUpdateError = null };
            return Task.CompletedTask;
        }
    }
}
