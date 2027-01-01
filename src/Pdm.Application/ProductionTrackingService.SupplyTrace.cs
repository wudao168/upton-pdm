using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

public sealed record SupplyBatchTrace(Guid LotId, string Project, string ProjectName, string Package,
    string Drawing, string Revision, string Name, string Supplier, string Unit, string Stage,
    decimal Quantity, decimal Delivered, decimal Received, decimal Qualified, decimal Conceded,
    IReadOnlyList<ProductionQuantityPool> Pools, IReadOnlyList<SupplyEvent> Events,
    IReadOnlyList<SupplyEvent> PreviousEvents, IReadOnlyList<SupplyEntry> ReworkEntries, bool CanOpenFollowUp);

public sealed partial class ProductionTrackingService
{
    public async Task<SupplyBatchTrace> ReadSupplyTraceAsync(Guid releaseId, Guid lotId, string actor, CancellationToken ct)
    {
        var company = TenantContext.CompanyId ?? throw new PdmRuleException("请先选择所属公司。");
        var package = await repository.FindReleasePackageAsync(releaseId, ct) ?? throw new PdmNotFoundException("发布包不存在。");
        var project = await RequireReleaseReadAsync(package.ProjectId, actor, ReleaseReadAccess.Status, ct, ProductionCenterPermissions.ExternalView);
        if (project.OrganizationId != company)
            throw new UnauthorizedAccessException("当前账号无权查看该公司的外协追溯。");
        if (package.State != ReleasePackageState.Published || !SupplyRules.NonStandard(package.Scope))
            throw new PdmNotFoundException("没有可追溯的非标外协批次。");
        var record = await store.FindAsync(releaseId, ct) ?? throw new PdmNotFoundException("外协批次不存在。");
        var state = record.State;
        if (state.CompanyId != company || state.ProjectId != project.Id || state.Scope != package.Scope)
            throw new PdmNotFoundException("发布包不在当前外协追溯范围。");
        var lot = state.Lots.FirstOrDefault(item => item.Id == lotId && item.Route == "External");
        var line = state.Lines.FirstOrDefault(item => item.Id == lot?.LineId && item.NameplateContent is null);
        if (lot is null || line is null)
            throw new PdmNotFoundException("非标外协批次不存在。");

        var scoped = WithDrawingRevisions(record with
        {
            State = state with { Lines = [line], Lots = [lot], Movements = state.Movements.Where(item => item.LotId == lotId).ToArray() }
        }, package).State;
        // 分配及旧流水有时只保存了账号。限定在本次已获授权的原批次，缺失姓名一次批量补齐。
        static bool Known(string? name, string? account) =>
            !string.IsNullOrWhiteSpace(name) && name.Trim() != "姓名待补充"
            && !name.Trim().Equals(account?.Trim(), StringComparison.OrdinalIgnoreCase);
        var missing = scoped.Movements.Where(m => !Known(m.ActorName, m.Actor) && !string.IsNullOrWhiteSpace(m.Actor))
            .Select(m => m.Actor).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (missing.Length > 0)
        {
            var names = await repository.ApprovalDisplayNamesAsync(missing, ct);
            scoped = scoped with
            {
                Movements = scoped.Movements.Select(m =>
                {
                    if (Known(m.ActorName, m.Actor)) return m;
                    var name = string.IsNullOrWhiteSpace(m.Actor) ? null : names.GetValueOrDefault(m.Actor);
                    return m with { ActorName = Known(name, m.Actor) ? name!.Trim() : "姓名待补充" };
                }).ToArray()
            };
        }
        var history = new SupplyHistory(includeTime: true, includeAudit: true);
        ExternalRework.Read(scoped, lot, history.Add);
        var conceded = ExternalInspectionDisposition.Conceded(scoped, lot);
        var canFollow = project.EffectiveProjectPermissions.Contains(ProductionCenterPermissions.SupplyView);
        var log = canFollow ? lot.Supply?.Entries.Where(item => item.Kind is "ReworkPromise" or "ReworkContact").ToArray() ?? [] : [];
        var canOpen = canFollow && SupplyEffectiveQuantity(scoped, lot) > 0
            && state.ReceivedAt.HasValue && state.FlowStatus is not ("Offline" or "Cancelled");
        var reset = Array.FindLastIndex(scoped.Movements.ToArray(), item => item.ResetsFlow);
        var previous = scoped.Movements.Take(reset + 1).Select(item => new SupplyEvent(item.Kind, SupplyRules.Day(item.OccurredAt), item.Quantity)
        {
            Id = item.Id, OccurredAt = item.OccurredAt, Reason = item.Note, Operator = item.ActorName,
            SourceKind = item.SourceKind, Disposition = item.Disposition
        }).ToArray();
        return new(lotId, state.ProjectCode, state.ProjectName, state.PackageNumber, line.DrawingNumber,
            scoped.Lines[0].DisplayRevision ?? DrawingRevision.Display(line.Revision), line.Name, lot.Supplier ?? "供应商待补充",
            line.Unit, ProductionFlowRules.Stage(scoped, lot), lot.Quantity,
            ProductionTrackingRules.Total(scoped, lotId, "ExternalDelivered"),
            ProductionTrackingRules.Total(scoped, lotId, "QualityReceived"),
            ProductionQuantityFlow.Qualified(scoped, lot) - conceded, conceded,
            ProductionQuantityFlow.Pools(scoped, lot), history.Events, previous, log, canOpen);
    }
}
