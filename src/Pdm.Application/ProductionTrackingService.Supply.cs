using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

public sealed record SupplyQuery(string? Search = null, string? Supplier = null, string? Owner = null,
    string? Category = null, string? Metric = null, int Page = 1, string? Project = null);
public sealed record SupplyEvent(string Kind, DateOnly Date, decimal Quantity);
public sealed record SupplyRow(Guid ReleaseId, Guid LotId, long Version, string Project, string ProjectName,
    string Package, string MaterialCode, string Drawing, string Name, string Revision, string Unit,
    Guid? SupplierId, string Supplier, string Owner, string OwnerName, string Stage, bool Urgent,
    decimal Quantity, decimal Delivered, decimal Qualified, DateOnly? Required, DateOnly? Promise,
    DateOnly? DeliveredOn, DateOnly? Last, DateOnly? Next, string Alert, string Node, bool NodeLate,
    bool CanEdit, bool CanPromise, bool Active, int Issues, SupplyLog Log, SupplyArchive[] Archives)
{
    public SupplyEvent[] Events { get; init; } = [];
    public string? ChangeReason { get; init; }
    public bool Pending => Active && Delivered < Quantity;
    public bool Risk => Pending && (Promise > Required || NodeLate || Alert == "已延期");
    public bool Matches(string? metric, DateOnly today) => metric switch
    {
        "待交货" => Pending, "待跟进" => Pending && Next <= today, "未结异常" => Issues > 0,
        "加急" => Pending && Urgent, "风险" => Risk, "节点逾期" => NodeLate, "已交货" => Delivered >= Quantity,
        null or "" or "全部" => true, _ => Alert == metric
    };
}
public sealed record SupplyBoard(DateOnly Today, IReadOnlyDictionary<string, int> Counts, int Total, int Page,
    int PageSize, SupplyRow[] Rows, string[] Suppliers, ProductionScanUserOption[] Owners, string[] Projects,
    Dictionary<string,string[]> Templates, string[] Channels, int ReadyLines, int Lines);

public sealed partial class ProductionTrackingService
{
    private const int SupplyPageSize = 30;

    private static IEnumerable<SupplyRow> SupplyRows(ProductionTrackingRecord record, Project project,
        IReadOnlyDictionary<Guid, ProductionSupplier> directory, DateOnly today, bool history = false)
    {
        var state = record.State;
        if (!SupplyRules.NonStandard(state.Scope) || state.ProjectId != project.Id || state.CompanyId != project.OrganizationId
            || state.ReceivedAt is null || state.FlowStatus is "Offline" or "Cancelled") yield break;
        var edit = project.EffectiveProjectPermissions.Contains(ProductionCenterPermissions.SupplyFollow);
        var promise = edit && project.EffectiveProjectPermissions.Contains(PermissionCodes.ProductionAssign)
            && project.EffectiveProjectPermissions.Contains(PermissionCodes.ProjectContentView);
        var lines = state.Lines.ToDictionary(l => l.Id);
        var moves = state.Movements.ToLookup(m => m.LotId);
        foreach (var lot in state.Lots)
        {
            if (lot.Route != "External" || !lines.TryGetValue(lot.LineId, out var line) || line.NameplateContent is not null) continue;
            // 只遍历当前批次的流水，交货和合格沿用制造数量规则。
            var local = state with { Lots = [lot], Movements = moves[lot.Id].ToArray() };
            decimal Total(string kind) => ProductionTrackingRules.Total(local, lot.Id, kind);
            var quantity = lot.Quantity - Total("Cancelled") - Total("Transferred") - Total("TaskCancelled") - Total("Scrap");
            if (quantity <= 0 && !history) continue;
            var active = ProductionTrackingRules.IsActive(state) && !lot.Frozen && !lot.Paused && ProductionQuantityFlow.Paused(local, lot) == 0;
            var delivered = Math.Min(quantity, Total("ExternalDelivered"));
            var qualified = Math.Min(quantity, ProductionQuantityFlow.Qualified(local, lot));
            var pending = active && delivered < quantity;
            var log = lot.Supply ?? SupplyLog.Start(lot);
            var last = log.Entries.LastOrDefault(e => e.Kind == "Contact");
            var next = pending ? SupplyRules.Next(today, lot.PromisedOn, last, line.Priority == "Urgent") : (DateOnly?)null;
            var alert = !active ? (lot.Frozen ? "变更待处理" : "已暂停") : !pending ? "已交货" : SupplyRules.Alert(lot.PromisedOn, today);
            var supplier = directory.GetValueOrDefault(lot.SupplierId ?? Guid.Empty);
            var node = log.Nodes.FirstOrDefault(n => n.Actual is null);
            var events = ProductionFlowRules.ActiveMovements(local, lot.Id)
                .Where(m => m.Kind is "ExternalDelivered" or "QualityReceived" or "Pass" or "Scrap" or "Rework"
                    or "ReworkCompleted" or "StageScrap" or "Transferred" or "Cancelled" or "TaskCancelled" or "Pause" or "Resume")
                .Select(m => new SupplyEvent(m.Kind, SupplyRules.Day(m.OccurredAt), m.Quantity)).ToArray();
            var actual = events.Where(m => m.Kind == "ExternalDelivered").Select(m => (DateOnly?)m.Date).Max();
            yield return new(state.ReleasePackageId, lot.Id, record.RowVersion, project.Code, project.Name,
                state.PackageNumber, line.MaterialCode, line.DrawingNumber, line.Name,
                line.DisplayRevision ?? DrawingRevision.Display(line.Revision), line.Unit,
                lot.SupplierId, supplier?.Name ?? lot.Supplier ?? "供应商待补充", supplier?.Owner ?? "",
                supplier?.OwnerName ?? "未分管", ProductionFlowRules.Stage(local, lot), line.Priority == "Urgent",
                quantity, delivered, qualified, line.RequiredOn, lot.PromisedOn, actual,
                last is null ? null : SupplyRules.Day(last.At), next, alert,
                node?.Name ?? (log.Nodes.Length == 0 ? "未计划" : "节点完成"), pending && node?.Planned < today,
                edit && active, promise && pending, active, log.OpenIssues().Length, log, lot.SupplyArchives)
            { Events = events, ChangeReason = lot.FreezeReason };
        }
    }

    private async Task<(DateOnly Today, SupplyRow[] Rows)> SupplyDataAsync(string actor, UserRole role, CancellationToken ct,
        bool summary = false, bool history = false)
    {
        var company = TenantContext.CompanyId ?? throw new PdmRuleException("请先选择所属公司。");
        await RequirePermissionAsync(actor, role, ProductionCenterPermissions.SupplyView, ct);
        var projects = (await repository.ListProjectNavigationForUserAsync(actor, role, ct))
            .Where(p => p.OrganizationId == company && HasStatusPermission(p, ProductionCenterPermissions.SupplyView))
            .ToDictionary(p => p.Id);
        var records = projects.Count == 0 ? [] : await store.ListSupplyAsync(company, projects.Keys.ToArray(), ct);
        var directory = summary || suppliers is null || records.Count == 0 ? new Dictionary<Guid, ProductionSupplier>() :
            (await suppliers.SupplyCatalogAsync(company, ct)).Suppliers.ToDictionary(s => s.Id);
        var today = SupplyRules.Day(clock.GetUtcNow());
        var scoped = records.Where(r => r.State.CompanyId == company && projects.ContainsKey(r.State.ProjectId)).ToArray();
        if (!summary) await FillMissingRevisionsAsync(scoped, ct);
        return (today, scoped.SelectMany(r => SupplyRows(r, projects[r.State.ProjectId], directory, today, history)).ToArray());
    }

    public async Task<SupplyBoard> SupplyAsync(SupplyQuery filter, string actor, UserRole role, CancellationToken ct)
    {
        var (today, all) = await SupplyDataAsync(actor, role, ct);
        var search = filter.Search?.Trim();
        var rows = all.Where(r => (string.IsNullOrEmpty(filter.Supplier) || r.Supplier == filter.Supplier)
                && (string.IsNullOrEmpty(filter.Project) || r.Project == filter.Project)
                && (string.IsNullOrEmpty(filter.Owner) || (filter.Owner == "@mine" ? actor == r.Owner :
                    filter.Owner == "@none" ? r.Owner == "" : r.Owner == filter.Owner))
                && (string.IsNullOrEmpty(filter.Category) || r.Log.Category == filter.Category)
                && (string.IsNullOrEmpty(search) || $"{r.Project} {r.ProjectName} {r.Package} {r.MaterialCode} {r.Drawing} {r.Name} {r.Supplier} {r.OwnerName}"
                    .Contains(search, StringComparison.OrdinalIgnoreCase))).ToArray();
        string[] metrics = ["全部", "待交货", "待跟进", "已延期", "今日到期", "3天内到期", "7天内到期", "未结异常", "加急", "风险", "待确认", "节点逾期", "已交货"];
        var counts = metrics.ToDictionary(key => key, key => rows.Count(r => r.Matches(key, today)));
        var matched = rows.Where(r => r.Matches(filter.Metric, today))
            .OrderByDescending(r => r.Risk).ThenByDescending(r => r.Pending).ThenBy(r => r.Promise).ThenBy(r => r.LotId).ToArray();
        var page = Math.Clamp(filter.Page, 1, Math.Max(1, (matched.Length + SupplyPageSize - 1) / SupplyPageSize));
        return new(today, counts, matched.Length, page, SupplyPageSize,
            matched.Skip((page - 1) * SupplyPageSize).Take(SupplyPageSize).ToArray(),
            all.Select(r => r.Supplier).Distinct().Order().ToArray(),
            all.Where(r => r.Owner.Length > 0).DistinctBy(r => r.Owner).Select(r => new ProductionScanUserOption(r.Owner, r.OwnerName)).ToArray(),
            all.Select(r => r.Project).Distinct().Order().ToArray(), SupplyRules.Templates, SupplyRules.Channels,
            rows.Count(r => r.Qualified >= r.Quantity), rows.Length);
    }

    public async Task SaveSupplyAsync(Guid id, SupplyCommand[] commands, string actor, UserRole role, CancellationToken ct)
    {
        var company = TenantContext.CompanyId ?? throw new PdmRuleException("请先选择所属公司。");
        if (commands is not { Length: > 0 and <= SupplyPageSize } || commands.Any(c => c is null || c.RequestId == Guid.Empty)
            || commands.DistinctBy(c => c.LotId).Count() != commands.Length || commands.DistinctBy(c => c.RequestId).Count() != commands.Length
            || commands.Length > 1 && commands.Any(c => c.Kind != "Contact"))
            throw new PdmRuleException("请按发布包选择不同的外协批次，仅催办支持批量登记。");
        var package = await repository.FindReleasePackageAsync(id, ct) ?? throw new PdmNotFoundException("发布包不存在。");
        var project = await RequireReleaseReadAsync(package.ProjectId, actor, ReleaseReadAccess.Status, ct, ProductionCenterPermissions.SupplyView);
        if (project.OrganizationId != company || !project.EffectiveProjectPermissions.Contains(ProductionCenterPermissions.SupplyFollow))
            throw new UnauthorizedAccessException("当前账号无权办理此项目的外协跟单。");
        if (package.State != ReleasePackageState.Published || !SupplyRules.NonStandard(package.Scope))
            throw new PdmRuleException("仅支持已发布的非标件外协批次。");
        await EnsureProjectAsync(project, ct);
        var current = await store.FindAsync(id, ct) ?? throw new PdmNotFoundException("跟单批次不存在。");
        var state = current.State;
        if (state.CompanyId != company || state.ProjectId != project.Id || state.Scope != package.Scope || state.ReceivedAt is null)
            throw new PdmConflictException("发布包与跟单范围不一致，请刷新。");
        var now = clock.GetUtcNow();
        var lots = state.Lots.ToArray();
        var changed = false;
        foreach (var command in commands)
        {
            var index = Array.FindIndex(lots, l => l.Id == command.LotId && l.Route == "External");
            if (index < 0) throw new PdmConflictException("外协批次已变更，请刷新。");
            var lot = lots[index];
            var previous = lot.Supply?.Entries.FirstOrDefault(e => e.RequestId == command.RequestId);
            if (previous?.Kind == command.Kind) continue;
            if (previous is not null || current.RowVersion != command.ExpectedRowVersion)
                throw new PdmConflictException("生产或跟单记录已更新，请刷新后再办理。");
            ProductionTrackingRules.RequireActive(state);
            if (lot.Frozen || lot.Paused || ProductionQuantityFlow.Paused(state, lot) > 0
                || !state.Lines.Any(l => l.Id == lot.LineId && l.NameplateContent is null))
                throw new PdmConflictException("批次暂停或变更中，请先处理制造任务。");
            decimal Total(string kind) => ProductionTrackingRules.Total(state, lot.Id, kind);
            var quantity = lot.Quantity - Total("Cancelled") - Total("Transferred") - Total("TaskCancelled") - Total("Scrap");
            if (quantity <= 0 || (command.Kind is "Contact" or "Plan" or "Promise" && Total("ExternalDelivered") >= quantity))
                throw new PdmConflictException("该批次已交货或没有有效需求，请刷新。");
            if (command.Kind == "Promise")
            {
                if (!project.EffectiveProjectPermissions.Contains(PermissionCodes.ProductionAssign))
                    throw new UnauthorizedAccessException("调整交期需要制造分配权限。");
                await RequirePermissionAsync(actor, role, PermissionCodes.ProductionAssign, ct);
                await RequireProjectAsync(project.Id, actor, role, ct);
                await ProductionDocumentGuard.RequireAsync(repository, state, lot.LineId, ct);
                if (state.Movements.Any(m => m.RequestId == command.RequestId)) throw new PdmConflictException("操作编号重复，请刷新。");
                state = state with { Movements = [..state.Movements, new(Guid.NewGuid(), command.RequestId,
                    lot.Id, "PromiseChanged", 0, actor, now, command.Text?.Trim())] };
            }
            lots[index] = SupplyRules.Apply(lot, command, actor, now);
            changed = true;
        }
        if (changed && !await store.SaveAsync(new(state with { Lots = lots }, current.RowVersion + 1), current.RowVersion, ct))
            throw new PdmConflictException("生产或跟单记录已更新，本次未保存，请刷新后重试。");
    }
}
