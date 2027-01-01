using System.Security.Cryptography;
using System.Text.Json;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

public sealed partial class ProductionTrackingService
{
    private sealed record SupplyTarget(Project Project, ReleasePackage Package, ProductionTrackingRecord Record,
        ProductionLot Lot, ProductionLine Line)
    {
        public bool Can(string code) => Project.EffectiveProjectPermissions.Contains(code);
        public SupplyDetailData Detail => Lot.SupplyDetail ?? new();
    }

    private async Task<SupplyTarget> RequireSupplyTargetAsync(Guid releaseId, Guid lotId, string actor, CancellationToken ct)
    {
        var company = TenantContext.CompanyId ?? throw new PdmRuleException("请先选择所属公司。");
        var package = await repository.FindReleasePackageAsync(releaseId, ct) ?? throw new PdmNotFoundException("发布包不存在。");
        var project = await RequireReleaseReadAsync(package.ProjectId, actor, ReleaseReadAccess.Status, ct, ProductionCenterPermissions.SupplyView);
        if (project.OrganizationId != company || !project.EffectiveProjectPermissions.Contains(ProductionCenterPermissions.SupplyView))
            throw new UnauthorizedAccessException("当前账号无权查看该项目的外协跟单。");
        if (package.State != ReleasePackageState.Published || !SupplyRules.NonStandard(package.Scope))
            throw new PdmNotFoundException("没有可查看的非标外协批次。");
        var record = await store.FindAsync(releaseId, ct) ?? throw new PdmNotFoundException("跟单批次不存在。");
        var state = record.State;
        if (state.CompanyId != company || state.ProjectId != package.ProjectId || state.Scope != package.Scope
            || !state.ReceivedAt.HasValue || state.FlowStatus is "Offline" or "Cancelled")
            throw new PdmNotFoundException("发布包不在可查看的外协范围。");
        var lot = state.Lots.SingleOrDefault(x => x.Id == lotId && x.Route == "External")
            ?? throw new PdmNotFoundException("外协批次不存在。");
        var line = state.Lines.SingleOrDefault(x => x.Id == lot.LineId && x.NameplateContent is null)
            ?? throw new PdmNotFoundException("非标件不存在。");
        return new(project, package, record, lot, line);
    }

    private static void RequireSupplyChange(SupplyTarget target, string code)
    {
        if (!target.Can(ProductionCenterPermissions.SupplyFollow) || !target.Can(code))
            throw new UnauthorizedAccessException("当前账号无权办理此项目的外协操作。");
        ProductionTrackingRules.RequireActive(target.Record.State);
        if (target.Lot.Frozen || target.Lot.Paused || ProductionQuantityFlow.Paused(target.Record.State, target.Lot) != 0)
            throw new PdmConflictException("批次暂停或变更中，请先处理制造任务。");
    }

    public async Task<SupplyDetailView> ReadSupplyDetailAsync(Guid releaseId, Guid lotId, string actor, CancellationToken ct)
    {
        var target = await RequireSupplyTargetAsync(releaseId, lotId, actor, ct);
        var state = target.Record.State;
        var record = WithDrawingRevisions(target.Record with
        {
            State = state with { Lots = [target.Lot], Lines = [target.Line], Movements = state.Movements.Where(m => m.LotId == lotId).ToArray() }
        }, target.Package);
        var today = SupplyRules.Day(clock.GetUtcNow());
        var directory = suppliers is null ? new Dictionary<Guid, ProductionSupplier>() :
            (await suppliers.SupplyCatalogAsync(state.CompanyId, ct)).Suppliers.ToDictionary(s => s.Id);
        var batch = SupplyRows(record, target.Project, directory, today,
            target.Can(PermissionCodes.ProductionAssign), history: true, includeTime: true).Single();
        var details = target.Detail;
        var allowed = ProductionCenterPermissions.SupplyDetailCodes.Append(PermissionCodes.ProductionInspect).Where(target.Can).ToArray();
        var evidence = target.Can(ProductionCenterPermissions.SupplyEvidenceView);
        var quality = target.Can(PermissionCodes.ProductionInspect) ? QualityRows(record.State).FirstOrDefault() : null;
        // 制造快照将图号作为规格索引。无法取得独立规格时保持空值。
        return new(batch, today, SupplyRules.Day(state.PublishedAt), target.Line.Material, null, target.Line.RequiredQuantity,
            allowed, target.Can(ProductionCenterPermissions.SupplyPriceView) ? SupplyDetailRules.Commercial(details, target.Lot.Quantity) : null,
            evidence ? details.Files : [], evidence ? details.Visits : [], SupplyDetailRules.AttachmentKinds, SupplyRules.IssueTypes, SupplyRules.Parties, SupplyRules.ImpactStages,
            SupplyDetailRules.Statuses, SupplyDetailRules.TaxModes, SupplyDetailRules.PaymentTypes,
            (quality?.ToReceive ?? 0) - (quality?.ToReceiveAgain ?? 0), (quality?.ToInspect ?? 0) - (quality?.ToReinspect ?? 0));
    }

    private static string SupplyDetailPermission(string action) => action switch
    {
        "Price" => ProductionCenterPermissions.SupplyPriceEdit,
        "Payment" or "Invoice" => ProductionCenterPermissions.SupplySettlement,
        "Visit" or "RemoveVisit" or "RemoveFile" or "Upload" => ProductionCenterPermissions.SupplyEvidenceEdit,
        "Change" => ProductionCenterPermissions.SupplyChange,
        _ => throw new PdmRuleException("请选择有效的外协跟单操作。")
    };

    private static string SupplyFingerprint<T>(T value) => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value)));

    private static bool CheckSupplyDetailVersion(SupplyTarget target, Guid request, long version, string action, string actor, string fingerprint)
    {
        if (request == Guid.Empty) throw new PdmRuleException("请先取得有效的操作编号。");
        if (target.Detail.Receipts.FirstOrDefault(x => x.RequestId == request) is { } original)
        {
            if (original.Action != action || original.Actor != actor || original.Fingerprint != fingerprint)
                throw new PdmConflictException("操作编号已被使用，请刷新。");
            return false;
        }
        if (target.Record.RowVersion != version || target.Record.State.Movements.Any(x => x.RequestId == request)
            || (target.Lot.Supply?.Entries.Any(e => e.RequestId == request) ?? false))
            throw new PdmConflictException("外协记录已变化，请刷新后重试。");
        return true;
    }

    private async Task SaveSupplyDetailCoreAsync(SupplyTarget target, ProductionLot lot, SupplyDetailData details,
        Guid request, string action, string actor, DateTimeOffset now, string fingerprint, CancellationToken ct)
    {
        lot = lot with { SupplyDetail = details with { Receipts = [..details.Receipts, new(request, action, actor, now, fingerprint)] } };
        var record = target.Record;
        var state = record.State with { Lots = record.State.Lots.Select(x => x.Id == lot.Id ? lot : x).ToArray() };
        if (!await store.SaveAsync(new(state, record.RowVersion + 1), record.RowVersion, ct))
            throw new PdmConflictException("外协记录已更新，本次未保存，请刷新后重试。");
    }

    public async Task SaveSupplyDetailAsync(Guid releaseId, Guid lotId, SupplyDetailCommand input, string actor, CancellationToken ct)
    {
        var target = await RequireSupplyTargetAsync(releaseId, lotId, actor, ct);
        RequireSupplyChange(target, SupplyDetailPermission(input.Action));
        if (input.Action is "Price" or "Payment" or "Invoice" && !target.Can(ProductionCenterPermissions.SupplyPriceView))
            throw new UnauthorizedAccessException("当前账号无权查看本批外协价格。");
        if (input.Action is "Visit" or "RemoveVisit" or "RemoveFile" && !target.Can(ProductionCenterPermissions.SupplyEvidenceView))
            throw new UnauthorizedAccessException("当前账号无权查看本批外协附件和现场记录。");
        var fingerprint = SupplyFingerprint(input);
        if (!CheckSupplyDetailVersion(target, input.RequestId, input.Version, input.Action, actor, fingerprint)) return;
        var account = await repository.FindUserAsync(actor, ct);
        var name = string.IsNullOrWhiteSpace(account?.DisplayName) || account.DisplayName.Equals(actor, StringComparison.OrdinalIgnoreCase)
            ? "姓名待补充" : account.DisplayName;
        var now = clock.GetUtcNow();
        var today = SupplyRules.Day(now);
        var details = target.Detail;
        var lot = target.Lot;
        switch (input.Action)
        {
            case "Price" when input.Price is not null:
                var price = SupplyDetailRules.Normalize(input.Price);
                if (price.FinalPrice != details.Price?.FinalPrice || price.HistoricalPrice != details.Price?.HistoricalPrice)
                    details = details with { PriceHistory = [..details.PriceHistory,
                        new(details.Price?.FinalPrice, price.FinalPrice, name, now, details.Price?.HistoricalPrice, price.HistoricalPrice)] };
                details = details with { Price = price };
                break;
            case "Payment" or "Invoice" when input.Finance is not null:
                var finance = input.Finance;
                var payment = input.Action == "Payment";
                SupplyDetailRules.RequireBusinessDate(finance.Date, today, payment ? "付款日期" : "开票日期");
                var reference = SupplyDetailRules.Text(finance.Reference, payment ? "付款类型" : "发票号", 100);
                if (payment && !SupplyDetailRules.PaymentTypes.Contains(reference))
                    throw new PdmRuleException("请选择有效的付款类型。");
                if (!payment && details.Invoices.Any(x => x.Reference.Equals(reference, StringComparison.OrdinalIgnoreCase)))
                    throw new PdmConflictException("该批次已登记此发票号。");
                if (finance.Amount <= 0 || finance.Amount > 99999999999m || decimal.Round(finance.Amount, 2) != finance.Amount)
                    throw new PdmRuleException("登记金额必须大于零且最多两位小数。");
                var money = new SupplyFinanceEntry(input.RequestId, reference, finance.Amount, finance.Date,
                    SupplyDetailRules.Text(finance.Note, "备注", 500, false), name, now);
                details = payment ? details with { Payments = [..details.Payments, money] }
                    : details with { Invoices = [..details.Invoices, money] };
                break;
            case "Visit" when input.Visit is not null:
                SupplyDetailRules.RequireBusinessDate(input.Visit.Date, today, "现场日期");
                var original = details.Visits.FirstOrDefault(x => x.Id == input.ItemId);
                if (input.ItemId.HasValue && original is null)
                    throw new PdmNotFoundException("该现场记录不存在。");
                var visit = new SupplyVisit(input.ItemId ?? input.RequestId, input.Visit.Date,
                    SupplyDetailRules.Text(input.Visit.Place, "现场地点", 120),
                    SupplyDetailRules.Text(input.Visit.Note, "现场进度", 500), original?.Actor ?? name, original?.RecordedAt ?? now,
                    SupplyDetailRules.Text(input.Visit.Purpose, "出差事由", 500, false),
                    SupplyDetailRules.Text(input.Visit.ApprovalRef, "审批单号", 100, false),
                    original is null ? null : name, original is null ? null : now);
                details = details with { Visits = [..details.Visits.Where(x => x.Id != visit.Id), visit] };
                break;
            case "RemoveVisit" when input.ItemId.HasValue && details.Visits.Any(x => x.Id == input.ItemId):
                details = details with { Visits = details.Visits.Where(x => x.Id != input.ItemId).ToArray(),
                    Files = details.Files.Where(x => x.VisitId != input.ItemId).ToArray() };
                break;
            case "RemoveFile" when input.ItemId.HasValue && details.Files.Any(x => x.Id == input.ItemId):
                details = details with { Files = details.Files.Where(x => x.Id != input.ItemId).ToArray() };
                break;
            case "Change" when input.Change is not null:
                if (input.ProposedPrice.HasValue)
                {
                    if (!target.Can(ProductionCenterPermissions.SupplyPriceView) || !target.Can(ProductionCenterPermissions.SupplyPriceEdit))
                        throw new UnauthorizedAccessException("登记价格影响需要外协价格维护权限。");
                    SupplyDetailRules.Number(input.ProposedPrice, "变更价格");
                    details = details with { PriceChanges = [..details.PriceChanges, new(input.RequestId,
                        SupplyDetailRules.Text(input.Change.ChangeNumber, "变更号", 80), details.Price?.FinalPrice, input.ProposedPrice.Value, now)] };
                }
                if (!input.ProposedPrice.HasValue && !input.Change.ProposedQuantity.HasValue && !input.Change.Date.HasValue)
                    throw new PdmRuleException("请填写至少一项变更影响。");
                if (input.Change.ProposedQuantity.HasValue)
                    U9UnitCatalog.RequireWholeQuantity(input.Change.ProposedQuantity.Value, target.Line.Unit, "变更数量");
                lot = SupplyRules.Apply(lot, input.Change with
                {
                    RequestId = input.RequestId, ExpectedRowVersion = input.Version, LotId = lot.Id, Kind = "Change"
                }, actor, now);
                break;
            default: throw new PdmRuleException("请补齐操作所需内容，或刷新记录后重试。");
        }
        await SaveSupplyDetailCoreAsync(target, lot, details, input.RequestId, input.Action, actor, now, fingerprint, ct);
    }

    private async Task<string> SupplyVaultAsync(CancellationToken ct)
    {
        var root = (await repository.GetSystemSettingsAsync(ct)).VaultRoot;
        if (string.IsNullOrWhiteSpace(root)) throw new PdmRuleException("请先配置项目文件库。");
        return Path.Combine(root, "production-supply");
    }

    public async Task UploadSupplyEvidenceAsync(Guid releaseId, Guid lotId, Guid request, long version, string kind,
        string fileName, long length, Guid? visitId, Stream content, string actor, CancellationToken ct)
    {
        var target = await RequireSupplyTargetAsync(releaseId, lotId, actor, ct);
        RequireSupplyChange(target, ProductionCenterPermissions.SupplyEvidenceEdit);
        if (!target.Can(ProductionCenterPermissions.SupplyEvidenceView))
            throw new UnauthorizedAccessException("当前账号无权查看本批外协附件。");
        if (visitId.HasValue && (!target.Detail.Visits.Any(x => x.Id == visitId) || kind != "现场照片"))
            throw new PdmRuleException("请选择本批现有现场记录并上传照片。");
        var storage = supplyFiles ?? throw new PdmRuleException("外协文件库暂不可用。");
        fileName = SupplyDetailRules.SafeFile(fileName, kind, length, visitId.HasValue);
        var bytes = new byte[checked((int)length)];
        await content.ReadExactlyAsync(bytes, ct);
        var fingerprint = SupplyFingerprint(new { fileName, kind, visitId, version, Content = Convert.ToHexString(SHA256.HashData(bytes)) });
        if (!CheckSupplyDetailVersion(target, request, version, "Upload", actor, fingerprint)) return;
        var now = clock.GetUtcNow();
        var person = await repository.FindUserAsync(actor, ct);
        var id = Guid.NewGuid();
        var file = new SupplyEvidence(id, fileName, kind, length,
            string.IsNullOrWhiteSpace(person?.DisplayName) ? "姓名待补充" : person.DisplayName, now, visitId);
        var vault = await SupplyVaultAsync(ct);
        var path = target.Project.Id;
        try
        {
            await storage.WriteAsync(vault, path, id, bytes, ct);
            await SaveSupplyDetailCoreAsync(target, target.Lot,
                target.Detail with { Files = [..target.Detail.Files, file] }, request, "Upload", actor, now, fingerprint, ct);
        }
        catch (PdmConflictException)
        {
            storage.Delete(vault, path, id);
            throw;
        }
    }

    public async Task<SupplyEvidenceDownload> DownloadSupplyEvidenceAsync(Guid releaseId, Guid lotId, Guid fileId, string actor, CancellationToken ct)
    {
        var target = await RequireSupplyTargetAsync(releaseId, lotId, actor, ct);
        if (!target.Can(ProductionCenterPermissions.SupplyEvidenceView))
            throw new UnauthorizedAccessException("当前账号无权查看本批外协附件。");
        var file = target.Detail.Files.SingleOrDefault(x => x.Id == fileId)
            ?? throw new PdmNotFoundException("该批次没有此附件。");
        var storage = supplyFiles ?? throw new PdmRuleException("外协文件库暂不可用。");
        return new(file, await storage.OpenAsync(await SupplyVaultAsync(ct), target.Project.Id, file.Id, ct));
    }
}
