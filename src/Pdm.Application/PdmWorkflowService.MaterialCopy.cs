using System.Security.Cryptography;
using System.Text;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

public sealed record CreateBomMaterialCopyRequest(Guid SourceBomItemId, string Name, string Specification,
    string Material, string SurfaceTreatment, string HeatTreatment, decimal Quantity, Guid RequestId,
    bool ProcessConfirmed = false);

public sealed partial class PdmWorkflowService
{
    public async Task<BomItem> CopyNonStandardMaterialAsync(Guid projectId, CreateBomMaterialCopyRequest request,
        string actor, UserRole role, CancellationToken ct)
    {
        const BomKind kind = BomKind.NonStandard;
        var grant = await AuthorizationPolicy.ReadProjectGrantAsync(repository, projectId, actor, ct);
        if (grant is null || !grant.Allows(PermissionCodes.ProjectContentView) || !grant.Allows(BomEditPermission(kind))
            || !grant.Allows("bom.mechanical.row.view") || !grant.Allows("bom.mechanical.row.create"))
            throw new UnauthorizedAccessException("当前账号没有此项目非标件BOM的查看、维护或新增权限。");
        await RequireProjectWorkAsync(projectId, ct);
        if (request.RequestId == Guid.Empty || request.SourceBomItemId == Guid.Empty)
            throw new PdmRuleException("复制请求或原件标识无效，请重新选择原件。");
        var original = await repository.FindBomItemAsync(projectId, request.SourceBomItemId, ct);
        if (original is null || original.ProjectId != projectId || original.Kind != kind)
            throw new PdmNotFoundException("当前项目中未找到所选非标件。");
        await EnsureBomRowsAvailableAsync(projectId, [original], ct);
        if (!IsPublishableBomItem(original) || original.CopiedFromBomItemId.HasValue || original.IsPendingClassification
            || original.IsManualUnmatched || original.DeletedAt.HasValue || original.EngineeringKitReferenceId.HasValue || original.NameplateContent is not null
            || string.IsNullOrWhiteSpace(original.DrawingNumber) || original.SourceDocumentId is not Guid modelId
            || await repository.FindDocumentAsync(modelId, ct) is not { Kind: DocumentKind.Part } model || model.ProjectId != projectId)
            throw new PdmRuleException("请选择已正式发布、有来源零件和工程图的非标原件。");

        if (!request.ProcessConfirmed && !MaterialService.SameProcessValue(original.Material, request.Material))
            throw new PdmRuleException("材质已变更，请重新确认表面处理和热处理要求后再保存。");

        var history = (await repository.ListProductionDrawingPackagesAsync(projectId, ct))
            .Where(p => p.ProjectId == projectId && p.State == ReleasePackageState.Published && IsDrawingBomRelease(p.Scope))
            .OrderByDescending(p => p.PublishedAt ?? p.CreatedAt).ThenByDescending(p => p.CreatedAt).ThenByDescending(p => p.Number, StringComparer.Ordinal).ToArray();
        bool Original(BomItem row) => !row.CopiedFromBomItemId.HasValue && row.SourceDocumentId == modelId
            && row.SourceConfiguration == original.SourceConfiguration && BomDrawingRevision.SamePublishedSource(original, row);
        var origin = history.FirstOrDefault(p => p.NonStandardBomSnapshot.Any(row => row.Id == original.Id && Original(row)
                && (p.SelectedBomItemIds.Count == 0 || p.SelectedBomItemIds.Contains(row.Id)))
            && p.VersionBindings?.Any(b => b.Publish && b.DrawingModelDocumentId == modelId) == true);
        if (origin is null || !history[0].NonStandardBomSnapshot.Any(Original))
            throw new PdmRuleException("当前物料未在正式基线中找到可追溯的原件和已发布工程图，请先核对原件发布记录。");

        var id = new Guid(SHA256.HashData(Encoding.UTF8.GetBytes($"material-copy/{projectId:N}/{request.RequestId:N}")).AsSpan(0, 16));
        // 实际序号由仓储在项目写锁内分配。
        var copy = new BomItem(id, projectId, kind, 0, "", request.Name?.Trim() ?? "",
            request.Quantity, original.Unit, NullIfWhiteSpace(request.Material), NullIfWhiteSpace(request.Specification), original.Revision, false)
        {
            CopiedFromBomItemId = original.Id, CopiedFromReleasePackageId = origin.Id,
            Source = "MaterialCopy", SourceInstancePath = $"material-copy/{id:N}", SourceDocumentId = modelId,
            SourceConfiguration = original.SourceConfiguration, IsManuallyRetained = true,
            SurfaceTreatment = NullIfWhiteSpace(request.SurfaceTreatment), HeatTreatment = NullIfWhiteSpace(request.HeatTreatment),
            Brand = original.Brand, IsWearPart = original.IsWearPart, ImpactStage = original.ImpactStage,
            ParentDrawingNumber = original.ParentDrawingNumber
        };
        RequireCopyValues(copy);
        if (origin.NonStandardBomSnapshot.Any(row => Original(row) && MaterialService.SameManufacturingProcess(row, copy)))
            throw new PdmRuleException(MaterialService.DuplicateProcessMessage);
        var rules = (await repository.GetSystemSettingsAsync(ct)).ValidationRules;
        var saved = await repository.AppendMaterialCopyAsync(copy with { IsComplete = HasRequiredBomValues(copy, kind, rules) }, original, actor, ct);
        await SyncBomDraftAsync(projectId, kind, actor, ct);
        return saved;
    }

    private static void RequireCopyValues(BomItem copy)
    {
        if (new[] { copy.Name, copy.Specification, copy.Material, copy.SurfaceTreatment, copy.HeatTreatment }
            .Any(value => string.IsNullOrWhiteSpace(value) || value is "-" or "—" || value.Any(char.IsControl))
            || copy.Material == "无")
            throw new PdmRuleException("请填写名称、型号、材质、表面处理和热处理，无相应处理时填写“无”。");
        if (copy.Name.Length > 300 || copy.Specification?.Length > 300 || copy.Material?.Length > 160
            || copy.SurfaceTreatment?.Length > 300 || copy.HeatTreatment?.Length > 500)
            throw new PdmRuleException("名称、型号和表面处理最多300字，材质最多160字，热处理最多500字。");
        if (copy.Quantity >= 100_000_000_000_000m) throw new PdmRuleException("单套数量超出允许范围。");
        if (copy.Quantity <= 0 || decimal.Round(copy.Quantity, 4) != copy.Quantity)
            throw new PdmRuleException("复制件单套数量须大于零，最多保留四位小数。");
        U9UnitCatalog.RequireWholeQuantity(copy.Quantity, copy.Unit, "复制件单套数量");
    }

    private static void ValidateCopyEdit(BomItem? old, BomItem next)
    {
        if (old?.CopiedFromBomItemId is null) return;
        RequireCopyValues(next);
        if (next.Kind != old.Kind || U9UnitCatalog.NormalizeBomUnit(next.Unit) != U9UnitCatalog.NormalizeBomUnit(old.Unit) || next.DrawingNumber != old.DrawingNumber
            || next.SourceDocumentId != old.SourceDocumentId || next.SourceConfiguration != old.SourceConfiguration
            || next.SourceInstancePath != old.SourceInstancePath || next.Revision != old.Revision
            || next.EngineeringKitReferenceId.HasValue || BomInventoryReplacement.IsActive(next)
            || !string.IsNullOrWhiteSpace(old.DrawingNumber) && (next.Name != old.Name || next.Specification != old.Specification
                || next.Brand != old.Brand || !MaterialService.SameManufacturingProcess(next, old)))
            throw new PdmRuleException("复制件不能更改来源、单位或自行指定料号。已分配料号的物料如需更改工艺，请从原件重新复制。");
    }

    private async Task ValidateCopyBindingsAsync(ReleasePackage package, CancellationToken ct)
    {
        var copies = MaterialCopyDelivery.Selected(package);
        if (!IsDrawingBomRelease(package.Scope) && copies.Length == 0) return;
        var selected = package.SelectedBomItemIds.ToHashSet();
        var promoted = (package.VersionBindings ?? []).Where(b => b.Publish && b.RequiresPromotion
            && b.DrawingModelDocumentId.HasValue).Select(b => b.DrawingModelDocumentId!.Value).ToHashSet();
        // 累计基线不含本次未勾选的新副本。首次冻结及各审批阶段都要核对当前有效行。
        if (promoted.Count > 0 && IsDrawingBomRelease(package.Scope))
        {
            var current = await ReadCurrentBomAsync(package.ProjectId, BomKind.NonStandard, ct);
            var active = current.Where(row => row.SourceDocumentId.HasValue && promoted.Contains(row.SourceDocumentId.Value)
                && IsPublishableBomItem(row) && !row.IsPendingClassification && !row.IsManualUnmatched
                && !BomMaterialCodeApplicationRules.IsRemoved(row)).ToArray();
            foreach (var group in active.GroupBy(row => row.SourceDocumentId))
            {
                var related = group.Where(row => row.CopiedFromBomItemId.HasValue).ToArray();
                if (related.Length == 0) continue;
                foreach (var copy in related)
                    if (!selected.Contains(copy.Id) || !group.Any(row => !row.CopiedFromBomItemId.HasValue
                        && row.SourceConfiguration == copy.SourceConfiguration && selected.Contains(row.Id)))
                        throw new PdmRuleException($"同图号升版须同时选择原件及关联物料（{copy.DrawingNumber} {copy.Name}）。需要保留原尺寸时，请先分离设计并分配新图号。");
            }
        }
        if (copies.Length == 0) return;
        if (package.Scope != ReleaseScope.NonStandardSupplement)
            throw new PdmRuleException("复制件须从非标件增补/变更发布，以单独生成生产图纸。");
        var rows = package.NonStandardBomSnapshot.ToLookup(row => row.SourceDocumentId);
        var origins = new Dictionary<Guid, ReleasePackage>();
        var versions = new Dictionary<Guid, DocumentVersion>();
        var selectedOriginals = package.NonStandardBomSnapshot
            .Where(row => selected.Contains(row.Id) && !row.CopiedFromBomItemId.HasValue)
            .ToLookup(row => row.SourceDocumentId, row => row.SourceConfiguration);
        foreach (var copy in copies)
        {
            RequireCopyValues(copy);
            if (copy.CopiedFromReleasePackageId is not Guid originId || copy.SourceDocumentId is not Guid model)
                throw new PdmRuleException("复制件未绑定原件正式发布包或来源零件。");
            var originals = selectedOriginals[model];
            var linked = originals.Contains(copy.SourceConfiguration);
            if (!linked && promoted.Contains(model))
                throw new PdmRuleException("共用图纸升版请同时选择原件和关联物料。");
            if (!linked && originals.Any())
                throw new PdmRuleException("共图原件与复制件的来源配置不一致，请核对所选物料。");
            if (!origins.TryGetValue(originId, out var origin))
            {
                origin = await repository.FindReleasePackageAsync(originId, ct);
                if (origin is null || origin.ProjectId != package.ProjectId || origin.State != ReleasePackageState.Published || !IsDrawingBomRelease(origin.Scope))
                    throw new PdmConflictException("无法核实复制件的原始发布包。");
                origins.Add(originId, origin);
            }
            var original = origin.NonStandardBomSnapshot.FirstOrDefault(row => row.Id == copy.CopiedFromBomItemId
                && row.SourceDocumentId == model && row.SourceConfiguration == copy.SourceConfiguration && !row.CopiedFromBomItemId.HasValue);
            if (original is null) throw new PdmRuleException("未找到对应的已发布原件，请核对复制件的来源和配置。");
            if (MaterialService.SameManufacturingProcess(original, copy)
                || rows[model].Any(row => row.Id != copy.Id && row.SourceConfiguration == copy.SourceConfiguration && MaterialService.SameManufacturingProcess(row, copy)))
                throw new PdmRuleException(MaterialService.DuplicateProcessMessage);
            var previous = (origin.VersionBindings ?? []).Where(b => b.Publish && b.DrawingModelDocumentId == model).ToDictionary(b => b.DocumentId);
            var drawings = (package.VersionBindings ?? []).Where(b => b.Publish && b.DrawingModelDocumentId == model).ToArray();
            if (previous.Count == 0 || drawings.Length != previous.Count)
                throw new PdmConflictException("复制件的关联图纸已变化，请核对原件的正式发布记录。");
            if (drawings.Any(binding => !previous.ContainsKey(binding.DocumentId)))
                throw new PdmConflictException("复制件的关联图纸已变化，请核对原件的正式发布记录。");
            if (!linked)
                await MaterialCopyDelivery.EffectiveOriginAsync(repository, package, copy, origin, ct, versions);
        }
    }
}
