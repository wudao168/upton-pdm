using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

public sealed partial class ProductionTrackingService
{
    // 仅准备同一批次的合格和异常流转，待实测、附件和生产版本核对后在一个事务中提交。
    internal async Task<(ProductionTrackingRecord Production, InspectionResult Inspection)> PrepareInspectionAsync(
        InspectionResult result, string actor, UserRole role, CancellationToken ct, string? sourceKind = null)
    {
        var record = await FindAsync(result.ReleasePackageId!.Value, actor, role, ct);
        var state = record.State;
        if (state.ProjectId != result.ProjectId || state.CompanyId != TenantContext.CompanyId)
            throw new UnauthorizedAccessException("生产批次与当前项目或公司不一致。");
        ProductionTrackingRules.RequireActive(state);
        var lot = state.Lots.SingleOrDefault(item => item.Id == result.LotId)
            ?? throw new PdmNotFoundException("未找到检验批次，请重新扫码。");
        var line = state.Lines.Single(item => item.Id == lot.LineId);
        if (state.Movements.Any(item => item.RequestId == result.Id) || state.ControlBatches.Any(item => item.RequestId == result.Id))
            throw new PdmConflictException("操作编号已被使用，请核对原检验结果。");
        await ProductionDocumentGuard.RequireAsync(repository, state, lot.LineId, ct);
        var options = await scanService.ActionsAsync(state, actor, role, ct, includeControls: false);
        var user = await repository.FindUserAsync(actor, ct);
        var reinspection = ExternalRework.Applies(state, lot) && (sourceKind == ExternalRework.Receipt
            || result.OriginalId.HasValue && options.Actions.Any(item => item.LotId == lot.Id && item.SourceKind == ExternalRework.Receipt));
        if (reinspection && result.Template is not null && !result.OriginalId.HasValue)
            throw new PdmRuleException("外协复检请先选择原不合格记录。");
        var first = true;
        foreach (var (kind, count) in new[] { ("Pass", result.Quantity - result.FailedQuantity),
            (result.Disposition == "rework" ? "Rework" : "Scrap", result.FailedQuantity) })
        {
            if (count == 0) continue;
            U9UnitCatalog.RequireWholeQuantity(count, line.Unit, "检验数量");
            var grant = options.Actions.SingleOrDefault(item => item.LotId == lot.Id && item.WorkstationId == result.WorkstationId && item.Kind == kind
                && item.SourceKind == (reinspection ? ExternalRework.Receipt : null))
                ?? throw new PdmRuleException("当前岗位、工位或批次状态不允许办理此项检验，请刷新待检列表。");
            var move = new RecordProductionMovement(lot.Id, kind, count, first ? result.Id : Guid.NewGuid(),
                result.Remark, WorkstationId: grant.WorkstationId, SourceKind: grant.SourceKind);
            state = ApplyMovement(state, move, grant, actor, role, user);
            first = false;
            result = result with { Station = grant.WorkstationName, DrawingNumber = line.DrawingNumber, PartName = line.Name,
                Revision = line.DisplayRevision ?? line.Revision, PackageNumber = state.PackageNumber, Route = lot.Route };
        }
        return (record with { State = state }, result);
    }
}
