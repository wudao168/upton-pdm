using Upton.Pdm.Application;

namespace Upton.Pdm.Infrastructure;

public sealed class InMemoryU9ProcurementRepository : IU9ProcurementRepository
{
    private readonly object gate = new();
    private U9ProcurementSyncSettings settings = new(true, 15, "/webapi/QueryCommon/QueryInfoBySql", null, null, null);
    private U9ProcurementSyncRun? latestRun;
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

    public Task<U9ProcurementSyncRun> SaveRunAsync(U9ProcurementSyncRun run, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            if (latestRun?.Id == run.Id && latestRun.Status == U9InventorySyncStatus.Succeeded
                && run.Status == U9InventorySyncStatus.Failed) return Task.FromResult(latestRun);
            latestRun = run;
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
            }).ToArray();
            cancellationToken.ThrowIfCancellationRequested();
            rows.Clear();
            rows.AddRange(next);
            snapshotAt = refreshedAt;
            settings = settings with { CurrentSnapshotRunId = snapshotRunId };
            if (completion is not null) latestRun = completion;
        }
        return Task.CompletedTask;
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
