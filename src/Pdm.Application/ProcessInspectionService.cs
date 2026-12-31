using System.Security.Cryptography;
using System.Text.Json;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

public sealed class ProcessInspectionService(IPdmRepository repository, IProductionTrackingStore trackingStore,
    ProductionTrackingService tracking, ProductionScanService scan, QualityReviewService quality, TimeProvider clock)
{
    private readonly IProcessInspectionStore store = (IProcessInspectionStore)trackingStore;

    private static Guid Company(string actor) =>
        TenantContext.Current is { } current && current.Username.Equals(actor, StringComparison.OrdinalIgnoreCase)
            ? current.CompanyId : throw new UnauthorizedAccessException("请选择当前公司的登录账号。");

    private async Task<AuthorizationPolicy.ProjectGrantSnapshot> Access(Guid project, string actor, bool mobile, CancellationToken ct)
    {
        var grant = await AuthorizationPolicy.ReadProjectGrantAsync(repository, project, actor, ct);
        if (grant == null || grant.Resource.Project.OrganizationId != Company(actor)
            || !grant.Allows(PermissionCodes.ProjectContentView)
            || !grant.Allows(mobile ? ProductionMobilePermissions.Use : ProjectCenterPermissions.Tab("validation-plan")))
            throw new UnauthorizedAccessException("当前账号无权访问此项目的检验记录。");
        return grant;
    }

    private async Task<Project[]> Projects(string actor, UserRole role, CancellationToken ct)
    {
        var company = Company(actor);
        if (!await repository.HasUserPermissionAsync(actor, role, ProductionMobilePermissions.Use, ct))
            throw new UnauthorizedAccessException("没有使用生产执行 App 的权限。");
        return (await repository.ListProjectNavigationForUserAsync(actor, role, ct))
            .Where(p => p.IsActive && p.OrganizationId == company && p.CanReadContent
                && p.EffectiveProjectPermissions.Contains(ProductionMobilePermissions.Use)).ToArray();
    }

    public async Task<InspectionProject[]> AssemblyProjectsAsync(string actor, UserRole role, CancellationToken ct) =>
        (await Projects(actor, role, ct)).Where(p => p.EffectiveProjectPermissions.Contains(ProcessInspectionPermissions.Assemble))
            .Select(p => new InspectionProject(p.Id, p.Code, p.Name)).OrderBy(p => p.Code).ToArray();

    public async Task<List<InspectionPending>> PendingAsync(string actor, UserRole role, CancellationToken ct)
    {
        var company = Company(actor);
        if (!await repository.HasUserPermissionAsync(actor, role, PermissionCodes.ProductionInspect, ct))
            throw new UnauthorizedAccessException("当前账号没有登记生产质量检验权限。");
        var projects = (await Projects(actor, role, ct)).Select(p => p.Id).ToHashSet();
        var list = new List<InspectionPending>();
        if (projects.Count == 0) return list;
        var catalog = await trackingStore.ScanCatalogAsync(company, ct);
        var user = await repository.FindUserAsync(actor, ct);
        var permissions = await repository.GetUserPermissionsAsync(actor, role, ct);
        foreach (var record in (await trackingStore.ListCompanyAsync(company, ct)).Where(r => projects.Contains(r.State.ProjectId)
            && r.State.ReceivedAt.HasValue && r.State.Lots.Count > 0).OrderByDescending(r => r.State.PublishedAt))
        {
            ct.ThrowIfCancellationRequested();
            var state = record.State;
            var actions = await scan.ActionsAsync(state, actor, role, ct, false, catalog, user, permissions);
            foreach (var action in actions.Actions.Where(a => a.Kind == "Pass"))
            {
                var lot = state.Lots.Single(l => l.Id == action.LotId);
                var line = state.Lines.Single(l => l.Id == lot.LineId);
                list.Add(new(state.ProjectId, state.ProjectCode, line.DrawingNumber, line.Name, lot.Route,
                    state.ReleasePackageId, lot.Id, action.WorkstationId, action.WorkstationName, action.RemainingQuantity,
                    line.Unit, line.DisplayRevision ?? line.Revision, state.PackageNumber, action.SourceKind));
            }
        }
        return list;
    }

    public async Task<InspectionPage> PageAsync(Guid project, bool mobile, string actor, UserRole role, CancellationToken ct)
    {
        var grant = await Access(project, actor, mobile, ct);
        var assemble = grant.Allows(ProcessInspectionPermissions.Assemble);
        var incoming = await repository.HasUserPermissionAsync(actor, role, PermissionCodes.ProductionInspect, ct);
        if (mobile && !assemble && !incoming) throw new UnauthorizedAccessException("没有来料检验或装配自检权限。");
        bool Visible(string kind) => !mobile || (kind == "assembly" ? assemble : incoming);
        var catalog = await store.CatalogAsync(project, ct);
        var history = await store.HistoryAsync(project, ct);
        return new(!mobile && grant.Allows(ProcessInspectionPermissions.Manage), assemble, incoming,
            grant.Allows(ProcessInspectionPermissions.ReportIssue), catalog.Templates.Where(t => Visible(t.Kind)).ToArray(),
            history.Where(r => Visible(r.Kind)).ToArray());
    }

    public async Task<InspectionTemplate> SaveTemplateAsync(Guid project, InspectionTemplate input, string actor, CancellationToken ct)
    {
        var grant = await Access(project, actor, false, ct);
        if (!grant.Allows(ProcessInspectionPermissions.Manage)) throw new UnauthorizedAccessException("没有管理该项目过程检验模板的权限。");
        var catalog = await store.CatalogAsync(project, ct);
        var existing = catalog.Templates.SingleOrDefault(t => t.Id == input.Id);
        if (input.Id.HasValue && existing == null || input.Version != (existing?.Version ?? 0)
            || existing != null && existing.Kind != input.Kind) throw new PdmConflictException("原模板已变化，请刷新后再编辑。");
        var next = InspectionValidation.Normalize(input);
        if (catalog.Templates.Any(t => t.Id != next.Id && t.Kind == next.Kind && t.Station == next.Station && t.Name == next.Name))
            throw new PdmRuleException("相同工站已有同名检验模板，请更换名称。");
        var templates = catalog.Templates.Where(t => t.Id != next.Id).Append(next).ToArray();
        if (!await store.CommitInspectionAsync(project, catalog, templates, null, [], null, ct))
            throw new PdmConflictException("检验内容已更新，请刷新后重试。");
        return next;
    }

    private async Task<AuthorizationPolicy.ProjectGrantSnapshot> RequireOperator(Guid project, string kind, string actor, UserRole role, CancellationToken ct)
    {
        var grant = await Access(project, actor, true, ct);
        if (kind == "assembly" ? !grant.Allows(ProcessInspectionPermissions.Assemble)
            : kind != "incoming" || !await repository.HasUserPermissionAsync(actor, role, PermissionCodes.ProductionInspect, ct))
            throw new UnauthorizedAccessException("当前账号无权在此项目提交该类检验。");
        return grant;
    }

    public async Task<InspectionResult> SubmitAsync(Guid project, SubmitInspection input, string actor, UserRole role, CancellationToken ct)
    {
        var grant = await RequireOperator(project, input.Kind, actor, role, ct);
        var hash = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(input)));
        async Task<InspectionResult> Replay(InspectionEntry found)
        {
            if (found.Actor != actor || found.Hash != hash) throw new PdmConflictException("此操作编号已提交过其他内容，请刷新后核对。");
            return await LinkAsync(found.Result, actor, ct);
        }
        if (await store.EntryAsync(project, input.RequestId, ct) is { } saved) return await Replay(saved);
        try
        {
            return await SubmitNewAsync(project, input, actor, role, grant.Resource.User.DisplayName, hash, ct);
        }
        catch (Exception ex) when (ex is PdmConflictException or PdmRuleException)
        {
            // A concurrent retry can observe the new lot quantity before reaching the versioned commit.
            if (await store.EntryAsync(project, input.RequestId, ct) is { } duplicate) return await Replay(duplicate);
            throw;
        }
    }

    private async Task<InspectionResult> SubmitNewAsync(Guid project, SubmitInspection input, string actor, UserRole role,
        string? display, string hash, CancellationToken ct)
    {
        var catalog = await store.CatalogAsync(project, ct);
        InspectionResult? original = null;
        InspectionResult[] history = [];
        if (input.OriginalId is Guid prior)
        {
            original = (await store.EntryAsync(project, prior, ct))?.Result ?? throw new PdmNotFoundException("找不到本项目原检验记录。");
            if (original.IssuePending) throw new PdmRuleException("请先由原检验人重试关联质量问题，再进行复检。");
            history = await store.HistoryAsync(project, ct);
            var checkedCount = history.Where(r => r.OriginalId == prior).Sum(r => r.Quantity);
            if (checkedCount + (input.Kind == "assembly" ? 1 : input.Quantity) > original.FailedQuantity)
                throw new PdmConflictException("复检数量超过原记录剩余返工数量，请刷新核对。");
        }
        var template = original == null ? catalog.Templates.SingleOrDefault(t => t.Id == input.TemplateId) : original.Template;
        if (original == null && template == null && catalog.Templates.Any(t => t.Kind == input.Kind))
            throw new PdmRuleException("请先选择当前项目的检验模板。");
        var blobs = new Dictionary<Guid, byte[]>();
        var result = InspectionValidation.Evaluate(project, input, template, original, string.IsNullOrWhiteSpace(display) ? "姓名待补充" : display, clock.GetUtcNow(), blobs);
        if (!result.Qualified) await quality.RequireInspectionIssueAsync(project, actor, ct);
        ProductionTrackingRecord? release = null;
        if (result.Kind == "incoming")
        {
            (release, result) = await tracking.PrepareInspectionAsync(result, actor, role, ct, input.SourceKind);
            if (original != null)
            {
                var moves = ProductionFlowRules.ActiveMovements(release.State, result.LotId!.Value);
                var available = moves.Where(m => m.Kind is "ReworkCompleted" or ExternalRework.Receipt && m.OccurredAt >= original.CreatedAt).Sum(m => m.Quantity);
                var used = history.Where(r => r.LotId == result.LotId && r.OriginalId.HasValue && r.CreatedAt >= original.CreatedAt).Sum(r => r.Quantity);
                if (result.Quantity + used > available) throw new PdmRuleException("请先完成返工交接，外协件需重新收货后才能复检。");
            }
        }
        var entry = new InspectionEntry(result, actor, hash);
        if (!await store.CommitInspectionAsync(project, catalog, null, entry, blobs, release, ct))
        {
            throw new PdmConflictException("检验模板、批次或复检记录已更新，请刷新后核对再提交。");
        }
        return await LinkAsync(result, actor, ct);
    }

    public async Task<InspectionResult> RetryLinkAsync(Guid project, Guid id, string actor, UserRole role, CancellationToken ct)
    {
        var entry = await store.EntryAsync(project, id, ct);
        if (entry == null || entry.Actor != actor) throw new UnauthorizedAccessException("仅原提交人可以重试关联质量问题。");
        await RequireOperator(project, entry.Result.Kind, actor, role, ct);
        return await LinkAsync(entry.Result, actor, ct);
    }

    private async Task<InspectionResult> LinkAsync(InspectionResult result, string actor, CancellationToken ct)
    {
        if (!result.IssuePending) return result;
        var source = result.Kind == "assembly" ? $"装配自检 · {result.Template?.Name}" : $"来料检验 · {result.DrawingNumber} {result.PartName} · {result.PackageNumber} · 批次 {result.LotId}";
        var detail = result.Values.Select((v,i) => v.Qualified ? null : $"{result.Template!.Items[i].Name} {string.Join("、",v.Numbers)}{result.Template.Items[i].Unit} 不合格");
        var description = $"{source} · {result.Station} · 不合格 {result.FailedQuantity}/{result.Quantity} · {(result.Disposition == "scrap" ? "报废" : "返工")} · {result.Remark} "
            + $"（检验记录 {result.Id}，附件 {result.Attachments().Count()} 份）" + string.Join("，", detail.OfType<string>());
        try
        {
            var id = await quality.EnsureInspectionIssueAsync(result.ProjectId, result.Id, description, actor, ct);
            await store.LinkIssueAsync(result.ProjectId, result.Id, id, ct);
            return result with { IssueId = id };
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            System.Diagnostics.Trace.TraceError("检验记录 {0} 已保存，质量问题待关联。{1}", result.Id, e);
            return result;
        }
    }

    public async Task<(byte[] Bytes, string Name)> DownloadAsync(Guid project, Guid recordId, Guid fileId, string actor, CancellationToken ct)
    {
        var grant = await Access(project, actor, false, ct);
        if (!grant.Allows(ProjectCenterPermissions.Download)) throw new UnauthorizedAccessException("没有下载此项目检验附件的权限。");
        var entry = await store.EntryAsync(project, recordId, ct);
        var file = entry?.Result.Attachments().FirstOrDefault(f => f.Id == fileId)
            ?? throw new PdmNotFoundException("检验记录中没有此附件。");
        var bytes = await store.FileAsync(project, fileId, ct) ?? throw new PdmNotFoundException("检验附件不存在。");
        return (bytes, file.Name);
    }
}
