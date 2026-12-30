using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

public sealed record HistoryDetailTarget(Guid ProjectId, string Code, string Name, BomKind[] Kinds);
public sealed record HistoryDetailRequest(Guid CompanyId, Guid ProjectId, BomKind[]? Kinds = null,
    HistoryDetailChoice[]? Choices = null, Guid? BatchId = null);
public sealed record HistoryDetailChoice(BomKind Kind, string Stamp, string[] Codes);
public sealed record HistoryDetailLine(string Code, string Name, string Unit, decimal? Local, decimal? Total,
    string Action, string Message, string Sequences, string? Specification = null, string? Brand = null,
    string? Material = null, string? Remark = null, string? SurfaceTreatment = null, decimal? Original = null,
    string? HistoricalRestrictionLabel = null);
public sealed record HistoryDetailPreview(BomKind Kind, string? Mother, int LocalCount, int SourceCount,
    string? Stamp, HistoryDetailLine[] Rows, string? Issue, Guid? LastBatchId, DateTimeOffset? LastSync);
public sealed record HistoryDetailJournal(Guid Id, Guid Company, Guid ProjectId, BomKind Kind, DateTimeOffset At,
    string Mother, string SourceJson, BomItem[] Before, string After, Guid? UndoOf = null);
public sealed record HistoryDetailWrite(HistoricalBomState State, HistoricalBomLink[] Materials,
    HistoryDetailJournal Journal, AuditEntry Audit, string Expected, BomItem[] Items, IMaterialRepository Catalog)
{
    public void Verify(HistoricalBomState? current)
    {
        var kind = Enum.Parse<ProjectBomHeaderKind>(Journal.Kind.ToString());
        if (current is null || current.Code != State.Code || current.Category != State.Category || current.Parent
            || current.Current.GetValueOrDefault(kind) != State.Current.GetValueOrDefault(kind)
            || current.Current.GetValueOrDefault(ProjectBomHeaderKind.Master) != State.Current.GetValueOrDefault(ProjectBomHeaderKind.Master)
            || current.LinkConflict(kind) != State.LinkConflict(kind))
            throw new PdmConflictException("项目、表头或发布状态已变化，请重新核对。");
    }
    public BomItem[] Active => Items.Where(row => !row.IsManuallyExcluded && !row.IsPendingRemoval && !row.IsReleaseExcluded).ToArray();
}
public interface IHistoricalDetailStore
{
    Task<HistoryDetailJournal?> LatestDetailAsync(Guid company, Guid project, BomKind kind, CancellationToken ct);
    Task SaveDetailsAsync(HistoryDetailWrite[] writes, CancellationToken ct);
}

public sealed class HistoricalDetailService(IPdmRepository repository, IMaterialRepository materials,
    HistoricalBomService history, HistoricalBomProtectionService protection, IU9BomQueryClient boms,
    IU9OpenApiClient client, TimeProvider clock)
{
    public static readonly BomKind[] Kinds = [BomKind.Standard, BomKind.NonStandard, BomKind.Electrical];
    private IHistoricalDetailStore Store => (IHistoricalDetailStore)repository;
    private IHistoricalBomStore Projects => (IHistoricalBomStore)repository;
    private static readonly StringComparer Codes = StringComparer.OrdinalIgnoreCase;
    private static string Digest(object value) => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value)));
    private static string Fields(BomItem row) => Digest(new { row.DrawingNumber, row.Name, row.Unit,
        quantity = row.Quantity.ToString("G29", CultureInfo.InvariantCulture), row.Material, row.Specification,
        row.Remark, row.Brand, row.SurfaceTreatment, row.HeatTreatment, row.Weight, row.IsWearPart, row.ImpactStage, row.Revision });
    public static bool Unchanged(BomItem row) => row.HistoricalOrigin is { } origin && origin.Fields == Fields(row);
    public static bool IsUnpublishedRecord(BomItem row) => row.HistoricalOrigin is not null && row.IsPublishedInBom != true;
    private static string Prefix(BomKind kind) => kind == BomKind.Electrical ? "bom.electrical.row." : "bom.mechanical.row.";
    internal static bool Allows(AuthorizationPolicy.ProjectGrantSnapshot grant, BomKind kind) =>
        grant.Allows(kind == BomKind.Electrical ? PermissionCodes.BomElectricalEdit : PermissionCodes.BomMechanicalEdit)
        && grant.Allows(Prefix(kind) + "view") && grant.Allows(Prefix(kind) + "import");

    internal async Task<Dictionary<Guid, (Project Project, AuthorizationPolicy.ProjectGrantSnapshot Grant)>> AccessAsync(
        Guid company, Guid[]? ids, string actor, UserRole role, CancellationToken ct)
    {
        var grants = new Dictionary<Guid, AuthorizationPolicy.ProjectGrantSnapshot>();
        var projects = await history.AllowedAsync(company, actor, role, ids, ct, true, grants);
        return projects.ToDictionary(p => p.Id, p => (p, grants[p.Id]));
    }

    public async Task<HistoryDetailTarget[]> TargetsAsync(Guid company, Guid? projectId, string actor, UserRole role, CancellationToken ct)
    {
        var allowed = await AccessAsync(company, projectId is Guid id ? [id] : null, actor, role, ct);
        var targets = new List<HistoryDetailTarget>();
        foreach (var batch in allowed.Keys.Chunk(500))
            foreach (var state in await Projects.HistoricalBomStatesAsync(company, batch, ct))
            {
                if (state.Parent) continue;
                var (p, grant) = allowed[state.ProjectId];
                targets.Add(new(p.Id, p.Code, p.Name, Kinds.Where(kind => Allows(grant, kind)).ToArray()));
            }
        return targets.OrderBy(t => t.Code).ToArray();
    }

    private static BomKind[] Require(AuthorizationPolicy.ProjectGrantSnapshot grant, BomKind[]? requested)
    {
        var selection = requested ?? Kinds.Where(kind => Allows(grant, kind)).ToArray();
        if (selection.Length is < 1 or > 3 || selection.Distinct().Count() != selection.Length ||
            selection.Any(kind => !Kinds.Contains(kind) || !Allows(grant, kind)))
            throw new UnauthorizedAccessException("当前账号无权导入所选专业的历史 BOM 明细。");
        return selection;
    }

    private sealed record Plan(HistoryDetailPreview View, Dictionary<string, BomItem> Incoming, BomItem[] Before,
        Dictionary<string, HistoricalBomLink> Masters, Guid BatchId, string Raw);

    // 只接收项目、分类和预览选择。数量、单位、主档及来源全部重新从服务端取得。
    public async Task<HistoryDetailPreview[]> RunAsync(HistoryDetailRequest request, string actor, UserRole role,
        bool confirm, CancellationToken ct, bool automatic = false)
    {
        var company = request.CompanyId;
        var id = request.ProjectId;
        var (project, grant) = (await AccessAsync(company, [id], actor, role, ct))[id];
        var choices = request.Choices;
        if (confirm && !automatic && (choices is not { Length: > 0 and <= 3 }
            || choices.Any(c => c is null || c.Codes is not { Length: > 0 } || c.Codes.Any(string.IsNullOrWhiteSpace))))
            throw new PdmRuleException("请预览后选择要同步的明细。");
        var kinds = Require(grant, confirm && !automatic ? choices!.Select(c => c.Kind).ToArray() : request.Kinds);
        var (state, config, sources) = await protection.DetailSourcesAsync(project, kinds, actor, ct);
        var now = clock.GetUtcNow();
        var headers = new Dictionary<BomKind, U9BomReference>();
        var issues = new Dictionary<BomKind, string>();
        var masters = new Dictionary<string, HistoricalBomLink>(Codes);
        try
        {
            if (sources.Values.Any(s => s.Code is not null))
            {
                var auth = await boms.AuthenticateAsync(protection.Authentication(config), ct);
                foreach (var kind in kinds)
                {
                    if (sources[kind].Code is not { } mother) continue;
                    var result = await boms.QueryHistoricalDetailsAsync(config.BaseUrl, config.BomQueryPath, auth.Token,
                        U9BomQueryService.BuildPayload(config.OrganizationCode, mother, "A1"), ct);
                    if (result.ResponseCode != 0 || result.Boms.Count != 1 || result.Boms[0] is not { Status: 2, BomVersionCode: "A1" } bom
                        || bom.ItemCode != mother || bom.OrganizationCode != config.OrganizationCode || bom.EffectiveDate > now
                        || bom.DisableDate <= now || bom.Components.Count == 0 || bom.Components.Any(r => r.Sequence is null or <= 0)
                        || bom.Components.DistinctBy(r => r.Sequence).Count() != bom.Components.Count)
                    {
                        issues[kind] = "未取得唯一、有效且已核准的 A1 明细，或项次缺失、重复。请核对 U9C。";
                        continue;
                    }
                    headers[kind] = bom;
                }
                var keys = headers.Values.SelectMany(bom => bom.Components).Where(row => Active(row, now))
                    .Select(row => row.ItemCode?.Trim()).OfType<string>().Where(HistoricalBomService.ValidKey).Distinct(Codes).ToArray();
                masters = await MastersAsync(config, auth.Token, keys, actor, now, ct);
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            System.Diagnostics.Trace.TraceError("历史 BOM 明细查询失败：{0}", ex);
            throw new PdmRuleException("未能完整读取 U9C 明细或料品，请核对接口及网络后重新预览。");
        }
        var rules = (await repository.GetSystemSettingsAsync(ct)).ValidationRules;
        var plans = new List<Plan>();
        foreach (var kind in kinds)
        {
            var existing = (await repository.GetBomItemsForUpdateAsync(id, kind, ct)).ToArray();
            var last = await Store.LatestDetailAsync(company, id, kind, ct);
            var issue = sources[kind].Issue ?? issues.GetValueOrDefault(kind);
            var hk = Enum.Parse<ProjectBomHeaderKind>(kind.ToString());
            if (state.LinkConflicts?.GetValueOrDefault(hk) is { } conflict && conflict != "已有受控版本或母件")
                issue ??= conflict + "，本类仅供核对。";
            if (await repository.FindLatestBomVersionAsync(id, kind, BomVersionState.Released, ct) is not null)
                issue ??= "已有正式版本，本类仅供核对。";
            var bom = headers.GetValueOrDefault(kind);
            plans.Add(Build(state, company, config, kind, bom, existing, masters, rules, actor, grant, now, last, issue));
        }
        if (!confirm) return plans.Select(p => p.View).ToArray();
        var writes = new List<HistoryDetailWrite>();
        foreach (var plan in plans)
        {
            var view = plan.View;
            var choice = choices?.SingleOrDefault(c => c.Kind == view.Kind);
            if (automatic && (view.Issue is not null || view.LocalCount > 0 || view.Rows.Any(r => r.Action != "新增"))) continue;
            if (view.Stamp is null || !automatic && choice?.Stamp != view.Stamp)
                throw new PdmConflictException("明细、主档或项目状态已变化，请重新预览。");
            var selected = automatic ? plan.Incoming.Keys.ToArray() : choice!.Codes;
            if (selected.Length == 0 || selected.Distinct(Codes).Count() != selected.Length || selected.Any(code => !plan.Incoming.ContainsKey(code)))
                throw new PdmRuleException("所选明细已失效或需人工复核。");
            var next = plan.Before.ToDictionary(row => row.Id);
            var sequence = plan.Before.Select(r => r.Sequence).DefaultIfEmpty().Max();
            foreach (var code in selected)
            {
                var item = plan.Incoming[code];
                if (!next.ContainsKey(item.Id)) item = item with { Sequence = ++sequence };
                next[item.Id] = item;
            }
            var journal = new HistoryDetailJournal(plan.BatchId, company, id, view.Kind, now, view.Mother!, plan.Raw, plan.Before, "");
            var audit = Audit(journal, actor, "同步", selected.Length);
            writes.Add(new(state, selected.Select(code => plan.Masters[code]).ToArray(), journal, audit,
                BomSummaryProjection.Fingerprint(plan.Before), next.Values.OrderBy(row => row.Sequence).ToArray(), materials));
        }
        if (writes.Count == 0) return [];
        if (!HistoricalBomService.SameSource(config, await materials.GetIntegrationConfigurationAsync(ct)))
            throw new PdmConflictException("U9C 来源已变化，请重新预览。");
        var fresh = (await AccessAsync(company, [id], actor, role, ct))[id].Grant;
        foreach (var write in writes)
        {
            Require(fresh, [write.Journal.Kind]);
            var before = write.Journal.Before.ToDictionary(row => row.Id);
            foreach (var row in write.Items.Where(row => row.HistoricalOrigin?.BatchId == write.Journal.Id))
                if (!fresh.Allows(Prefix(row.Kind) + (before.ContainsKey(row.Id) ? "update" : "create")))
                    throw new UnauthorizedAccessException("对应专业的新增或修改权限已失效。");
        }
        await Store.SaveDetailsAsync(writes.ToArray(), ct);
        return plans.Where(p => writes.Any(w => w.Journal.Id == p.BatchId))
            .Select(p => p.View with { LastBatchId = p.BatchId, LastSync = now, Stamp = null }).ToArray();
    }

    private static bool Active(U9BomComponentReference row, DateTimeOffset now) =>
        row.IsDelete != true && row.IsEffective == true && !(row.EffectiveDate > now || row.DisableDate <= now);

    private async Task<Dictionary<string, HistoricalBomLink>> MastersAsync(U9MaterialIntegrationConfiguration config,
        string token, string[] keys, string actor, DateTimeOffset now, CancellationToken ct)
    {
        var result = new Dictionary<string, HistoricalBomLink>(Codes);
        var found = new HashSet<string>(Codes);
        foreach (var part in keys.Chunk(500))
            foreach (var group in (await materials.FindMaterialsByCodesAsync(part, ct)).GroupBy(m => m.MaterialCode, Codes))
            {
                found.Add(group.Key);
                var m = group.First();
                if (group.Count() == 1 && m.U9SyncConfirmed && Codes.Equals(m.U9ItemCode, m.MaterialCode)
                    && m.ApprovalStatus == MaterialApprovalStatus.Approved && m.U9IsEffective != false
                    && MaterialMasterReconciliation.UsageBlocker(m) is null)
                    result[group.Key] = new(default, m, false);
            }
        var missing = keys.Except(found, Codes).ToArray();
        if (missing.Length == 0) return result;
        var categories = (await materials.ListCategoriesAsync(true, ct)).Where(c => c.IsActive).ToLookup(c => c.Code);
        foreach (var part in missing.Chunk(50))
        {
            var response = await client.QueryItemsAsync(config.BaseUrl, config.ItemQueryPath, token,
                U9MaterialPayloadFactory.QueryPayload(part, Guid.NewGuid().ToString("N")), ct);
            if (response.ResponseCode != 0) throw new PdmRuleException("料品读取不完整。");
            foreach (var group in response.Items.GroupBy(item => item.U9ItemCode?.Trim(), Codes))
            {
                var item = group.First();
                if (group.Key is not { } code || !part.Contains(code, Codes) || group.Count() != 1 ||
                    string.IsNullOrWhiteSpace(item.U9ItemId) || string.IsNullOrWhiteSpace(item.U9ItemName)
                    || !U9UnitCatalog.TryNormalizeBomUnit(item.U9UnitCode, out _) || U9MaterialContract.EffectiveState(item) != true
                    || item.U9CategoryCode is not { } category || categories[category].Count() != 1) continue;
                result[code] = new(default, U9MaterialFullSyncService.FromU9(item, categories[category].Single(), actor, now), true);
            }
        }
        return result;
    }

    private static Plan Build(HistoricalBomState state, Guid company, U9MaterialIntegrationConfiguration config, BomKind kind,
        U9BomReference? bom, BomItem[] before, Dictionary<string, HistoricalBomLink> masters, BomValidationRules rules,
        string actor, AuthorizationPolicy.ProjectGrantSnapshot grant, DateTimeOffset now, HistoryDetailJournal? last, string? issue)
    {
        var batch = Guid.NewGuid();
        var incoming = new Dictionary<string, BomItem>(Codes);
        var display = new List<HistoryDetailLine>();
        var raw = JsonSerializer.Serialize(bom);
        var existing = before.ToLookup(r => r.DrawingNumber.Trim(), Codes);
        var byOriginal = before.Where(r => r.HistoricalOrigin is not null).ToLookup(r => r.HistoricalOrigin!.Code, Codes);
        var seen = new HashSet<string>(Codes);
        foreach (var group in (bom?.Components ?? []).OrderBy(r => r.Sequence).GroupBy(r => r.ItemCode?.Trim() ?? "", Codes))
        {
            var code = group.Key;
            seen.Add(code);
            var seq = string.Join("、", group.Select(r => r.Sequence));
            var rows = group.Where(r => Active(r, now)).ToArray();
            var local = existing[code].Concat(byOriginal[code]).DistinctBy(row => row.Id).ToArray();
            var old = local.FirstOrDefault();
            void Skip(string reason, string action = "异常") => display.Add(new(code, group.First().ItemName ?? "", group.First().IssueUomCode ?? "",
                old?.Quantity, rows.Length == 0 ? null : rows.Sum(r => r.UsageQty), action, reason, seq, Original: old?.HistoricalOrigin?.Total,
                HistoricalRestrictionLabel: old?.HistoricalRestrictionLabel));
            if (rows.Length == 0) { Skip("删除、未生效或有效状态不明，保留本地数据。", "跳过"); continue; }
            if (!masters.TryGetValue(code, out var link)) { Skip("主档缺失、停用或无法唯一核实。"); continue; }
            var m = link.Material;
            if (!U9UnitCatalog.TryNormalizeBomUnit(m.UnitCode, out var unit)
                || rows.Any(r => r.ParentQty is null or <= 0 || r.UsageQty is null or <= 0
                    || r.ComponentType is not (null or 0)
                    || !U9UnitCatalog.TryNormalizeBomUnit(r.IssueUomCode, out var u) || u != unit
                    || !string.IsNullOrEmpty(r.ItemId) && r.ItemId != m.U9ItemId)
                || rows.DistinctBy(r => (r.ParentQty, r.ItemVersionCode, r.OperationNum, r.UsageQtyType)).Count() != 1)
            { Skip("请核对料品身份、单位、母件底数、版本、工序和用量。"); continue; }
            var total = rows.Sum(r => r.UsageQty!.Value);
            if (decimal.Round(total, 4) != total || U9UnitCatalog.RequiresWholeQuantity(unit) && decimal.Truncate(total) != total)
            { Skip("原始数量精度或计件数量不符合规则，未自动取整。"); continue; }
            var first = rows[0];
            var name = string.IsNullOrWhiteSpace(first.ItemName) ? m.Name : first.ItemName.Trim();
            var notes = string.Join("；", rows.Select(r => r.Remark?.Trim()).Where(t => !string.IsNullOrWhiteSpace(t)).Distinct());
            var next = new BomItem(old?.Id ?? Guid.NewGuid(), state.ProjectId, kind, old?.Sequence ?? 0, code, name, total, unit,
                m.Material, m.Specification, string.IsNullOrWhiteSpace(first.ItemVersionCode) ? "A1" : first.ItemVersionCode, false)
            {
                Source = "U9History", IsManuallyRetained = true, IsSummaryQuantity = true, Brand = m.Brand,
                Remark = notes.Length == 0 ? null : notes, SurfaceTreatment = m.SurfaceTreatment,
                Weight = m.Weight?.ToString("G29", CultureInfo.InvariantCulture),
                HeatTreatment = old?.HeatTreatment, IsWearPart = old?.IsWearPart ?? false, ImpactStage = old?.ImpactStage,
                ReconciliationNote = "U9 历史同步，按原始总量维护。"
            };
            var origin = new HistoricalBomOrigin(batch, config.EnterpriseCode, config.OrganizationCode, bom!.ItemCode!, "A1",
                bom.Lot, code, unit, total, JsonSerializer.Serialize(rows), Fields(next), now)
            {
                IsArchived = m.IsArchived,
                // 同号多项沿用汇总规则。任一有效来源为虚拟件时，整行按受限处理，原项次仍逐项留存。
                IsPhantomPart = rows.Any(row => row.IsPhantomPart == true)
            };
            next = next with { SourceQuantityState = new(null, total, null) { History = origin },
                IsComplete = BomValidationFieldCatalog.IsComplete(next, kind, rules) };
            var note = next.IsComplete ? "" : "资料待完善。";
            if (link.Insert) note += "同步时补入缺失主档。";
            string action;
            if (old is null) action = "新增";
            else if (local.Length != 1 || old.HistoricalOrigin is not { } original || old.IsManuallyExcluded
                || old.IsReleaseExcluded || old.IsPendingRemoval || old.RelationMainBomItemId.HasValue || old.RelationAllocations.Count > 0
                || old.EngineeringKitReferenceId.HasValue || old.SourceDocumentId.HasValue || !Unchanged(old)
                || original.Mother != origin.Mother || original.Enterprise != origin.Enterprise || original.Organization != origin.Organization
                || original.Lot != origin.Lot || original.Unit != unit)
            {
                action = "保留";
                note = "已有本地来源、人工维护、回收记录或来源不一致，保留本地内容。";
            }
            else if (original.Fields == origin.Fields && original.SourceRows == origin.SourceRows
                && original.IsArchived == origin.IsArchived && original.IsPhantomPart == origin.IsPhantomPart) action = "一致";
            else { action = "变化"; note = "需勾选确认后更新历史基线。" + note; }
            if (action is "变化" or "新增")
            {
                if (!grant.Allows(Prefix(kind) + (old is null ? "create" : "update")))
                { action = "保留"; note = "无对应专业的新增或修改权限。"; }
                else incoming.Add(code, next);
            }
            var label = action == "保留" ? old?.HistoricalRestrictionLabel : origin.RestrictionLabel;
            if (label is not null) note += $"历史基线（{label}），禁止采购和正式发布。";
            display.Add(new(code, name, unit, old?.Quantity, total, action, note, seq, m.Specification, m.Brand,
                m.Material, next.Remark, m.SurfaceTreatment, old?.HistoricalOrigin?.Total, label));
        }
        if (bom is not null)
            foreach (var row in before.Where(row => row.HistoricalOrigin is { } origin && !seen.Contains(origin.Code)))
                display.Add(new(row.DrawingNumber, row.Name, row.Unit, row.Quantity, null, "来源缺行",
                    "U9C 已无此行，请人工核对，未自动删除。", "", Original: row.HistoricalOrigin!.Total,
                    HistoricalRestrictionLabel: row.HistoricalRestrictionLabel));
        var stamp = issue is not null || incoming.Count == 0 ? null : Digest(new {
            company, state.ProjectId, state.Code, state.Current, kind, actor, config.EnterpriseCode, config.OrganizationCode,
            config.BaseUrl, config.UpdatedAt, raw, display, rules, last = last?.Id, before = BomSummaryProjection.Fingerprint(before),
            evidence = incoming.Keys.Select(k => new { k, masters[k].Insert, masters[k].Material.U9ItemId, masters[k].Material.RowVersion,
                incoming[k].HistoricalOrigin!.Fields })
        });
        return new(new(kind, bom?.ItemCode, before.Length, bom?.Components.Count ?? 0, stamp, display.ToArray(),
            issue, last?.UndoOf is null ? last?.Id : null, last?.At), incoming, before, masters, batch, raw);
    }

    private static AuditEntry Audit(HistoryDetailJournal journal, string actor, string action, int count) =>
        new(Guid.NewGuid(), journal.At, actor, journal.UndoOf is null ? "bom.history.detail.import" : "bom.history.detail.undo",
            nameof(Project), journal.ProjectId.ToString(),
            $"{action}历史 BOM 明细，{BomHeaderService.KindLabel(Enum.Parse<ProjectBomHeaderKind>(journal.Kind.ToString()))}，母件 {journal.Mother}，{count} 行，批次 {journal.Id}，U9C 只读。")
            { ProjectScopeId = journal.ProjectId };

    public async Task UndoAsync(HistoryDetailRequest request, string actor, UserRole role, CancellationToken ct)
    {
        var company = request.CompanyId;
        var id = request.ProjectId;
        var grant = (await AccessAsync(company, [id], actor, role, ct))[id].Grant;
        if (request.Kinds is not { Length: 1 }) throw new PdmRuleException("请指定一个专业分类。");
        var kind = Require(grant, request.Kinds).Single();
        var last = await Store.LatestDetailAsync(company, id, kind, ct);
        if (last is null || last.Id != request.BatchId || last.UndoOf is not null)
            throw new PdmConflictException("只能撤销最近一次有效同步。");
        var state = (await Projects.HistoricalBomStatesAsync(company, [id], ct)).SingleOrDefault();
        if (state is null || state.Parent || state.LinkConflicts?.GetValueOrDefault(Enum.Parse<ProjectBomHeaderKind>(kind.ToString()))
                is not (null or "已有受控版本或母件")
            || await repository.FindLatestBomVersionAsync(id, kind, BomVersionState.Released, ct) is not null)
            throw new PdmConflictException("项目或发布状态已变化，不能撤销。");
        var rows = (await repository.GetBomItemsForUpdateAsync(id, kind, ct)).ToArray();
        BomImportPlan.VerifyCurrent(last.After, rows);
        var ids = last.Before.Select(row => row.Id).ToHashSet();
        var affected = rows.Where(row => row.HistoricalOrigin?.BatchId == last.Id).ToArray();
        if (affected.Length == 0 || affected.Any(row => !grant.Allows(Prefix(kind) + (ids.Contains(row.Id) ? "update" : "delete"))))
            throw new UnauthorizedAccessException("缺少本次撤销所需的明细修改或删除权限。");
        var journal = last with { Id = Guid.NewGuid(), At = clock.GetUtcNow(), Before = rows, UndoOf = last.Id };
        await Store.SaveDetailsAsync([new(state, [], journal, Audit(journal, actor, "撤销", affected.Length),
            last.After, last.Before, materials)], ct);
    }
}
