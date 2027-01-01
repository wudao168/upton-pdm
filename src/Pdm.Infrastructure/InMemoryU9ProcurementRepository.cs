using Upton.Pdm.Application;

namespace Upton.Pdm.Infrastructure;

public sealed class InMemoryU9ProcurementRepository : IU9ProcurementRepository
{
    private readonly object gate = new();
    private U9ProcurementSyncSettings settings = new(true, 15, "/webapi/QueryCommon/QueryInfoBySql", null, null, null);
    private U9ProcurementSyncRun? latestRun;
    private readonly List<U9ProcurementSyncRun> history = [];
    private DateTimeOffset? snapshotAt;
    private readonly List<U9ProcurementSnapshotRow> rows = [];
    private readonly Dictionary<(Guid Project, string Org, string Material, string PoLine), ProcurementReturnReview> latestReviews = [];
    private readonly Dictionary<Guid, ProcurementReturnReview> reviewHistory = [];

    public Task<IReadOnlyList<ProcurementReturnReview>> ListReturnReviewsAsync(Guid projectId, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult<IReadOnlyList<ProcurementReturnReview>>(
                latestReviews.Values.Where(review => review.ProjectId == projectId).ToArray());
        }
    }

    public Task<bool> SaveReturnReviewAsync(ProcurementReturnReview review, Guid? expectedReviewId, Guid snapshotRunId,
        CancellationToken cancellationToken)
    {
        var key = (review.ProjectId, review.OrganizationCode.ToUpperInvariant(), review.MaterialCode.ToUpperInvariant(),
            review.PoLineId.ToUpperInvariant());
        lock (gate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (settings.CurrentSnapshotRunId != snapshotRunId || latestReviews.GetValueOrDefault(key)?.Id != expectedReviewId
                || !reviewHistory.TryAdd(review.Id, review)) return Task.FromResult(false);
            latestReviews[key] = review;
            return Task.FromResult(true);
        }
    }

    public Task<U9ProcurementSyncSettings> GetSettingsAsync(CancellationToken cancellationToken)
    {
        lock (gate) return Task.FromResult(settings);
    }

    public Task<U9ProcurementSyncSettings> SaveSettingsAsync(U9ProcurementSyncSettings value, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            settings = value with { CurrentSnapshotRunId = settings.CurrentSnapshotRunId };
            return Task.FromResult(settings);
        }
    }

    public Task<U9ProcurementSyncRun?> GetLatestRunAsync(CancellationToken cancellationToken)
    {
        lock (gate) return Task.FromResult(latestRun is null ? null : latestRun with { SnapshotAt = snapshotAt });
    }

    public Task<IReadOnlyList<U9ProcurementSyncRun>> ListRunsAsync(string? trigger, int limit, CancellationToken ct)
    {
        lock (gate) return Task.FromResult<IReadOnlyList<U9ProcurementSyncRun>>(
            history.Where(run => trigger is null || run.TriggerKind == trigger)
                .OrderByDescending(run => run.StartedAt).Take(limit).ToArray());
    }

    public Task<DateTimeOffset?> LastDocumentCheckAsync(string trigger, int band, CancellationToken ct)
    {
        lock (gate) return Task.FromResult(history.Where(run => run.TriggerKind == trigger &&
            run.Status == U9InventorySyncStatus.Succeeded && run.DocumentBand >= band)
            .Select(run => (DateTimeOffset?)run.StartedAt).Max());
    }

    private void RecordRun(U9ProcurementSyncRun run)
    {
        history.RemoveAll(previous => previous.Id == run.Id);
        history.Add(run);
        latestRun = run;
    }

    public Task<U9ProcurementSyncRun> SaveRunAsync(U9ProcurementSyncRun run, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            if (latestRun?.Id == run.Id && latestRun.Status == U9InventorySyncStatus.Succeeded
                && run.Status == U9InventorySyncStatus.Failed) return Task.FromResult(latestRun);
            RecordRun(run);
            return Task.FromResult(run);
        }
    }

    public Task ReplaceSnapshotAsync(Guid snapshotRunId, IReadOnlyList<U9ProcurementSourceRow> sourceRows, DateTimeOffset refreshedAt,
        CancellationToken cancellationToken, U9ProcurementSyncRun? completion = null)
    {
        lock (gate)
        {
            if (completion is not null && (completion.Id != snapshotRunId || completion.Status != U9InventorySyncStatus.Succeeded
                || latestRun?.Id != snapshotRunId || latestRun.Status != U9InventorySyncStatus.Running))
                throw new PdmRuleException("采购同步批次已变更，请刷新后核对同步状态。");
            var next = sourceRows.Select(row => new U9ProcurementSnapshotRow(
                snapshotRunId, row.OrganizationCode, row.RecordKind, row.LineId, row.SourcePrLineId,
                row.DocumentNumber, row.LineNumber, row.LineStatus, row.IsCanceled, row.BusinessDate,
                row.MaterialCode, row.ItemName, row.Specification, row.Brand, row.ProjectCode, row.ProjectName,
                row.Subproject, row.RequestedQuantity, row.ApprovedQuantity, row.PurchaseQuantity,
                row.ArrivedQuantity, row.PurchaseRemark, row.DeliveryDate, row.LatestDeliveryDate, refreshedAt)
            {
                OrderNetAmount = row.OrderNetAmount,
                SourcePoLineId = row.SourcePoLineId,
                SourceCreatedAt = row.SourceCreatedAt,
                BuyerName = row.BuyerName,
                MovementDate = row.MovementDate,
                MovementQuantity = row.MovementQuantity,
                MovementUnit = row.MovementUnit
            }).ToList();
            if (completion?.RefreshScope is { } scope)
                RetainPreviousProjects(next, snapshotRunId, scope);
            cancellationToken.ThrowIfCancellationRequested();
            rows.Clear();
            rows.AddRange(next);
            snapshotAt = refreshedAt;
            settings = settings with { CurrentSnapshotRunId = snapshotRunId };
            if (completion is not null) RecordRun(completion);
        }
        return Task.CompletedTask;
    }

    private void RetainPreviousProjects(List<U9ProcurementSnapshotRow> next, Guid runId, ProcurementSyncScope scope)
    {
        var codes = scope.Codes.ToHashSet(StringComparer.OrdinalIgnoreCase);
        bool Direct(U9ProcurementSnapshotRow row) => codes.Contains(row.ProjectCode ?? "") || codes.Contains(row.Subproject ?? "");
        string Identity(string value) => value.Trim().ToUpperInvariant();
        (string Org, string Kind, string Id) Key(U9ProcurementSnapshotRow row) =>
            (Identity(row.OrganizationCode), row.RecordKind is "DIRECT" ? "ISSUE" : row.RecordKind, Identity(row.LineId));
        bool Old(U9ProcurementSnapshotRow row) => scope.From.HasValue &&
            (row.BusinessDate ?? row.MovementDate ?? row.SourceCreatedAt) is { } date &&
            DateOnly.FromDateTime(date.ToOffset(U9SyncSchedule.BeijingOffset).DateTime) < scope.From.Value;
        bool Frozen(U9ProcurementSnapshotRow row) => Old(row) && !(scope.TrackOpen &&
            ProcurementSyncScope.Open(row.RecordKind, row.LineStatus, row.IsCanceled, row.PurchaseQuantity, row.ArrivedQuantity));
        var frozenKeys = rows.Where(Frozen).Select(Key).ToHashSet();
        next.RemoveAll(row => Old(row) && frozenKeys.Contains(Key(row)));
        var incoming = next.Select(Key).ToHashSet();
        var requisitions = rows.Where(row => row.RecordKind == "PR" && Direct(row)).Select(Key).ToHashSet();
        next.AddRange(rows.Where(row => !incoming.Contains(Key(row)) &&
            (!string.Equals(row.OrganizationCode, scope.Organization, StringComparison.OrdinalIgnoreCase) || Frozen(row) ||
             (!Direct(row) && !(row.RecordKind == "PO" &&
                 requisitions.Contains((Identity(row.OrganizationCode), "PR", Identity(row.SourcePrLineId ?? "")))))))
            .Select(row => row with { SnapshotRunId = runId }));
    }

    public Task<IReadOnlyList<U9ProcurementSnapshotRow>> ListForProjectAsync(string rootProjectCode, string? subprojectCode, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            bool Matches(U9ProcurementSnapshotRow row) => string.IsNullOrWhiteSpace(subprojectCode)
                ? string.Equals(row.ProjectCode, rootProjectCode, StringComparison.OrdinalIgnoreCase) && string.IsNullOrWhiteSpace(row.Subproject)
                : (string.Equals(row.ProjectCode, rootProjectCode, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(row.Subproject, subprojectCode, StringComparison.OrdinalIgnoreCase))
                  || string.Equals(row.ProjectCode, subprojectCode, StringComparison.OrdinalIgnoreCase);
            static (string Organization, string Line) PrKey(U9ProcurementSnapshotRow row, string? lineId) =>
                (row.OrganizationCode.Trim().ToUpperInvariant(), lineId?.Trim().ToUpperInvariant() ?? "");
            var requisitionIds = rows.Where(row => row.RecordKind == U9ProcurementRecordKinds.PurchaseRequisition && Matches(row))
                .Select(row => PrKey(row, row.LineId)).ToHashSet();
            bool MovementMatches(U9ProcurementSnapshotRow row) => !string.IsNullOrWhiteSpace(subprojectCode)
                && row.RecordKind is U9ProcurementRecordKinds.Receipt or U9ProcurementRecordKinds.MaterialIssue or U9ProcurementRecordKinds.MiscShipment or U9ProcurementRecordKinds.TransferReceipt or U9ProcurementRecordKinds.DirectStockIssue
                && string.IsNullOrWhiteSpace(row.ProjectCode)
                && string.Equals(row.Subproject, subprojectCode, StringComparison.OrdinalIgnoreCase);
            IReadOnlyList<U9ProcurementSnapshotRow> result = rows
                .Where(row => Matches(row)
                    || MovementMatches(row)
                    || (row.RecordKind == U9ProcurementRecordKinds.PurchaseOrder
                        && requisitionIds.Contains(PrKey(row, row.SourcePrLineId))))
                .ToArray();
            return Task.FromResult(result);
        }
    }
}
