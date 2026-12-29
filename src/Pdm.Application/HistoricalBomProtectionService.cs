using System.Security.Cryptography;
using System.Text.Json;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

public sealed record HistoricalBomReview(Guid CompanyId, Guid ProjectId, string? Kind = null, string? Stamp = null, bool Confirmed = false);
public sealed record HistoricalBomReviewRow(string Kind, string State, string? CurrentCode, string? SourceCode, string Message, string? Stamp);

public interface IHistoricalBomReviews
{
    Task<AuditEntry[]> ReadHistoricalBomReviewsAsync(Guid[] ids, CancellationToken ct);
}

// 允许取新号的凭据须对应当前公司、账套、项目和表头。一级申请可在查询完整后自动记录无旧号。
// 切换组织、修改项目号或移除绑定都会使旧凭据失效。即使有凭据，每次取号仍要再查 U9C。
public sealed class HistoricalBomProtectionService(IPdmRepository repository, IMaterialRepository materials,
    HistoricalBomService history, IU9OpenApiClient client, IU9BomQueryClient query, IU9SecretProtector protector, TimeProvider clock)
{
    private const string Imported = "project.history.import";
    private const string Confirmed = "bom.header.history.absent";
    public static string[] ReviewActions => [Imported, Confirmed, "bom.header.remove", "bom.header.unlink"];
    private static readonly byte[] PreviewKey = RandomNumberGenerator.GetBytes(32);
    private IHistoricalBomReviews Reviews => (IHistoricalBomReviews)repository;
    private sealed record Row(ProjectBomHeaderKind Kind, HistoricalBomReviewRow View, string Proof, bool Managed,
        U9ItemReference? Candidate, PdmMaterial? LocalCandidate);
    private sealed record Inspection(HistoricalBomState State, U9MaterialIntegrationConfiguration Config, Row[] Rows);
    internal sealed record MasterHistoryDecision(string? Status, string? Message, HistoricalBomState? Before = null,
        U9MaterialIntegrationConfiguration? Config = null, HistoricalBomChange? Link = null, AuditEntry? Absence = null);
    private static string Proof(HistoricalBomState state, Guid company, U9MaterialIntegrationConfiguration config,
        IEnumerable<AuditEntry> audits, ProjectBomHeaderKind kind) =>
        Digest(new { company, state.ProjectId, state.Code, state.Category, state.Parent, kind,
            config.EnterpriseCode, config.OrganizationCode, config.BaseUrl,
            removed = audits.Where(a => a.Action is "bom.header.remove" or "bom.header.unlink"
                && a.Detail.Contains(" " + BomHeaderService.KindLabel(kind) + "，", StringComparison.Ordinal)).Select(a => a.Id).Order() });

    private static bool HasProof(IEnumerable<AuditEntry> audits, string proof) =>
        audits.Any(a => a.Action == Confirmed && a.Detail.EndsWith(proof, StringComparison.Ordinal));

    private static string Digest(object data) => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(data)));

    public async Task<HistoricalBomReviewRow[]> ReviewAsync(HistoricalBomReview request, bool confirm, string actor, UserRole role, CancellationToken ct)
    {
        var id = request.ProjectId;
        var projects = await history.AllowedAsync(request.CompanyId, actor, role, [id], ct);
        var check = (await InspectAsync(projects, actor, ct)).SingleOrDefault()
            ?? throw new PdmRuleException("仅历史导入项目可复核旧料号。");
        var result = check.Rows.Select(r => r.View).ToArray();
        if (!confirm) return result;
        var selected = check.Rows.SingleOrDefault(r => r.View.Kind == request.Kind);
        if (!request.Confirmed || selected is not { View.State: "missing", View.Stamp: not null } ||
            request.Stamp != selected.View.Stamp)
            throw new PdmConflictException("未明确确认该类无旧号，或核对结果已变化。请重新核对。");
        await history.AllowedAsync(request.CompanyId, actor, role, [id], ct);
        var current = (await ((IHistoricalBomStore)repository).HistoricalBomStatesAsync(request.CompanyId, [id], ct)).SingleOrDefault();
        if (current is null || Digest(current) != Digest(check.State)
            || !HistoricalBomService.SameSource(check.Config, await materials.GetIntegrationConfigurationAsync(ct)))
            throw new PdmConflictException("项目、料号绑定或 U9C 设置已变化，请重新核对。");
        await repository.AppendAuditAsync(new AuditEntry(Guid.NewGuid(), clock.GetUtcNow(), actor, Confirmed, nameof(Project), id.ToString(),
            $"{current.Code} {BomHeaderService.KindLabel(selected.Kind)} 已确认 U9C 账套 {check.Config.EnterpriseCode} 组织 {check.Config.OrganizationCode} 无历史料号，允许后续按流程生成。核对标识 {selected.Proof}")
            { ProjectScopeId = id }, ct);
        return result.Select(r => r == selected.View ? ConfirmedRow(r) : r).ToArray();
    }

    private static HistoricalBomReviewRow ConfirmedRow(HistoricalBomReviewRow row) =>
        row with { State = "confirmed", Stamp = null, Message = "已确认无旧号。后续生成前仍会复查 U9C。" };

    internal async Task RequireOrdinaryBindingAsync(Guid id, CancellationToken ct)
    {
        if ((await Reviews.ReadHistoricalBomReviewsAsync([id], ct)).Any(a => a.Action == Imported))
            throw new PdmRuleException("历史项目请在“同步历史项目 BOM 料号”中核对后关联，不可直接更换表头。");
    }

    private async Task<Inspection[]> InspectAsync(IReadOnlyList<Project> projects, string? actor, CancellationToken ct,
        ILookup<Guid, AuditEntry>? knownReviews = null)
    {
        var masterOnly = knownReviews is not null;
        var records = knownReviews ?? await ReadReviewsAsync(projects, ct);
        var imported = projects.Where(p => records[p.Id].Any(a => a.Action == Imported)).ToArray();
        if (imported.Length == 0) return [];
        if (imported[0].OrganizationId is not Guid company || projects.Any(p => !p.IsActive || p.OrganizationId != company)
            || TenantContext.CompanyId is Guid current && current != company)
            throw new PdmRuleException("历史项目公司、层级或启用状态异常，已停止处理。");
        var config = await materials.GetIntegrationConfigurationAsync(ct);
        var org = (await repository.ListActiveProjectOrganizationsAsync(ct)).SingleOrDefault(o => o.Id == company);
        if (org is null || org.ProjectCompanyCode != config.OrganizationCode || string.IsNullOrWhiteSpace(config.EnterpriseCode)
            || string.IsNullOrWhiteSpace(config.ClientSecretCiphertext))
            throw new PdmRuleException("历史项目与 U9C 组织不匹配或接口未配置，请核对系统接口。");
        var results = new List<Inspection>();
        foreach (var group in imported.Chunk(HistoricalBomService.BatchSize))
        {
            var states = await ((IHistoricalBomStore)repository).HistoricalBomStatesAsync(company, group.Select(p => p.Id).ToArray(), ct);
            if (states.Length != group.Length || states.Any(s => !HistoricalBomService.ValidKey(s.Code)))
                throw new PdmRuleException("历史项目发生变化或项目号异常，请重新核对。");
            HistoricalBomSnapshot source;
            try
            {
                var authentication = Authentication(config);
                var keys = states.Select(s => s.Code).ToArray();
                source = masterOnly
                    ? new(await client.ReadHistoricalHeaderItemsAsync(authentication, keys, ct), [])
                    : await client.ReadHistoricalHeadersAsync(authentication, keys, ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                System.Diagnostics.Trace.TraceError("历史 BOM 发布保护读取失败：{0}", ex);
                throw new PdmRuleException("未能完整核对 U9C 历史料号，已停止处理。请检查系统接口后重试。");
            }
            var codes = states.SelectMany(s => s.Current.Values).Concat(source.Items.Select(i => i.U9ItemCode!)).Distinct().ToArray();
            var local = (await materials.FindMaterialsByCodesAsync(codes, ct)).ToDictionary(x => x.MaterialCode, StringComparer.OrdinalIgnoreCase);
            var used = (await materials.FindBomHeaderMaterialLinksAsync(local.Values.Select(m => m.Id).ToArray(), ct)).ToLookup(l => l.MaterialId);
            var grouped = source.Items.ToLookup(i => i.U9Specification ?? "", StringComparer.OrdinalIgnoreCase);
            var edges = source.Edges.ToLookup(e => e.Master);
            foreach (var state in states)
            {
                var candidates = grouped[state.Code].OrderBy(i => i.U9ItemCode).ToArray();
                var audits = records[state.ProjectId];
                string RowProof(ProjectBomHeaderKind kind) => Proof(state, company, config, audits, kind);
                bool IsConfirmed(ProjectBomHeaderKind kind) => HasProof(audits, RowProof(kind));
                // 本系统确认后生成的表头可能仍在待审，或 U9C 尚未建立 A1。仅从“旧号”集合中排除这类当前绑定；
                // 所有其他候选仍按历史同步相同的规则匹配。
                var generated = state.Current.Where(p => IsConfirmed(p.Key)
                    && local.GetValueOrDefault(p.Value) is { SourceSystem: MaterialDataSource.Pdm })
                    .ToDictionary();
                var original = state with { Current = state.Current.Where(p => !generated.ContainsKey(p.Key)).ToDictionary() };
                var ownCodes = generated.Values.ToHashSet(StringComparer.OrdinalIgnoreCase);
                var originals = candidates.Where(i => !ownCodes.Contains(i.U9ItemCode!)
                    || !local.TryGetValue(i.U9ItemCode!, out var own) || !own.U9SyncConfirmed
                    || own.U9ItemId != i.U9ItemId || own.U9ItemCode != i.U9ItemCode
                    || own.CategoryCode != i.U9CategoryCode || U9MaterialContract.EffectiveState(i) != true).ToArray();
                var match = HistoricalBomService.MatchSource(original, originals, edges, masterOnly: masterOnly);
                var conflict = match.Conflict ?? (state.Category is not ("0301" or "0302") ? "项目缺少有效的主 BOM 料号分类。" : null);
                var rows = new List<Row>();
                foreach (var kind in Enum.GetValues<ProjectBomHeaderKind>())
                {
                    if ((state.Parent || masterOnly) && kind != ProjectBomHeaderKind.Master) continue;
                    var code = state.Current.GetValueOrDefault(kind);
                    var target = code is null ? null : local.GetValueOrDefault(code);
                    var proof = RowProof(kind);
                    var confirmed = IsConfirmed(kind);
                    var managed = generated.ContainsKey(kind);
                    var item = match.Mapped.GetValueOrDefault(kind);
                    var candidate = item?.U9ItemCode is string old ? local.GetValueOrDefault(old) : null;
                    bool Occupied(PdmMaterial? m) => m is not null && used[m.Id].Any(l => l.ProjectId != state.ProjectId || l.Kind != kind);
                    if (Occupied(target) || Occupied(candidate) || code is not null && (target is null || target.IsArchived
                        || target.Kind != MaterialKind.Product || target.U9IsEffective == false
                        || target.CategoryCode != (kind == ProjectBomHeaderKind.Master ? state.Category : "0201")
                        || !managed && (item is null || code != item.U9ItemCode || item.U9ItemId != target.U9ItemId
                            || !target.U9SyncConfirmed || target.U9ItemCode != code)
                        || managed && (item is not null || originals.Any(i => i.U9ItemCode == code))))
                        conflict ??= "历史料号、主 BOM 关系或本地绑定存在冲突，请核对分类、启用状态和跨项目占用。";
                    var view = new HistoricalBomReviewRow(kind.ToString(), "missing", code,
                        match.Codes.GetValueOrDefault(kind.ToString()), "未查到旧料号，请复核并逐项确认。", null);
                    if (code is not null)
                        view = view with { State = "linked", Message = managed ? "已按复核结果生成。" : "已关联历史料号，U9C 原明细受保护。" };
                    else if (item is not null)
                        view = view with { State = "existing", Message = "U9C 已有料号，请先关联，禁止重复生成。" };
                    else if (confirmed) view = ConfirmedRow(view);
                    else if (actor is not null)
                        view = view with { Stamp = Convert.ToHexString(HMACSHA256.HashData(PreviewKey,
                            JsonSerializer.SerializeToUtf8Bytes(new { actor, proof, state, candidates, match.Contents, config.UpdatedAt }))) };
                    rows.Add(new(kind, view, proof, managed, item, candidate));
                }
                if (conflict is not null)
                    rows = rows.Select(r => r with { View = r.View with { State = "conflict", Stamp = null,
                        Message = conflict } }).ToList();
                results.Add(new(state, config, rows.ToArray()));
            }
        }
        if (!HistoricalBomService.SameSource(config, await materials.GetIntegrationConfigurationAsync(ct)))
            throw new PdmConflictException("U9C 组织或账套已变化，请重新核对。");
        return results.ToArray();
    }

    private async Task<ILookup<Guid, AuditEntry>> ReadReviewsAsync(IReadOnlyList<Project> projects, CancellationToken ct) =>
        (await Reviews.ReadHistoricalBomReviewsAsync(projects.Select(p => p.Id).ToArray(), ct)).ToLookup(a => Guid.Parse(a.EntityId));

    private U9AuthenticationRequest Authentication(U9MaterialIntegrationConfiguration config) =>
        new(config.BaseUrl, config.EnterpriseCode, config.OrganizationCode, config.UserCode, config.ClientId,
            protector.Unprotect(config.ClientSecretCiphertext));

    internal const string ReadOnlyMessage = "已关联历史料号，仅供查阅，不自动写入或接管 U9C 原 BOM。";

    internal async Task<string?> ReadOnlyCodeAsync(Guid projectId, ProjectBomHeaderKind kind, CancellationToken ct)
    {
        var records = await Reviews.ReadHistoricalBomReviewsAsync([projectId], ct);
        if (!records.Any(a => a.Action == Imported)) return null;
        var binding = (await repository.ListProjectBomHeaderBindingsAsync(projectId, ct)).SingleOrDefault(b => b.Kind == kind);
        if (binding is null) return null;
        var material = await materials.FindMaterialAsync(binding.MaterialId, ct)
            ?? throw new PdmRuleException("历史 BOM 表头料品不存在，请核对绑定。");
        if (material.SourceSystem == MaterialDataSource.Pdm && records.Any(a => a.Action == Confirmed)
            && (await repository.FindProjectAsync(projectId, ct))?.OrganizationId is Guid company)
        {
            var state = (await ((IHistoricalBomStore)repository).HistoricalBomStatesAsync(company, [projectId], ct)).SingleOrDefault();
            if (state is not null && state.Current.GetValueOrDefault(kind) == material.MaterialCode
                && HasProof(records, Proof(state, company, await materials.GetIntegrationConfigurationAsync(ct), records, kind))
                && (await materials.ListMaterialCodeApplicationsAsync(projectId, null, ct)).Any(a =>
                    a.MaterialId == material.Id && a.BomHeaderKind == kind)) return null;
        }
        return material.U9ItemCode ?? material.MaterialCode;
    }

    public async Task CheckReleaseAsync(ReleasePackage package, CancellationToken ct)
    {
        var kinds = BomHeaderService.ReleasedHeaderKinds(package);
        if (kinds.Length == 0) return;
        var projects = new List<Project>();
        var seen = new HashSet<Guid>();
        Guid? id = package.ProjectId;
        while (id is Guid next)
        {
            if (!seen.Add(next)) throw new PdmRuleException("项目层级存在循环，无法核对历史 BOM。");
            var project = await repository.FindProjectAsync(next, ct) ?? throw new PdmNotFoundException("项目不存在。");
            projects.Add(project);
            id = project.ParentProjectId;
        }
        await CheckGenerationAsync(projects, [ProjectBomHeaderKind.Master, ..kinds], ct, package.ProjectId, package);
    }

    private static string? GenerationBlocker(Inspection check, IEnumerable<Row> required)
    {
        var blocked = check.Rows.FirstOrDefault(r => r.View.State is "conflict" or "existing")
            ?? required.FirstOrDefault(r => r.View.State == "missing");
        return blocked is null ? null
            : $"{check.State.Code} {BomHeaderService.KindLabel(blocked.Kind)}：{blocked.View.Message} 请在“同步历史项目 BOM 料号”中处理。";
    }

    internal async Task<Dictionary<Guid, MasterHistoryDecision>> ReviewMasterApplicationsAsync(
        IReadOnlyList<Project> projects, string actor, CancellationToken ct)
    {
        var decisions = new Dictionary<Guid, MasterHistoryDecision>();
        if (projects.Count == 0) return decisions;
        var reviews = await ReadReviewsAsync(projects, ct);
        var imported = projects.Where(p => reviews[p.Id].Any(a => a.Action == Imported)).ToArray();
        var categories = new Lazy<Task<IReadOnlyList<MaterialCategory>>>(() => materials.ListCategoriesAsync(true, ct));
        foreach (var project in imported.Where(p => !HistoricalBomService.ValidKey(p.Code)))
            decisions.Add(project.Id, new("NeedsReview", "项目号格式异常，请核对后重试。"));
        foreach (var group in imported.Where(p => !decisions.ContainsKey(p.Id)).Chunk(HistoricalBomService.BatchSize))
        {
            Inspection[] checks;
            try { checks = await InspectAsync(group, null, ct, reviews); }
            catch (Exception error) when (!ct.IsCancellationRequested)
            {
                System.Diagnostics.Trace.TraceError("一级 BOM 历史核对失败：{0}", error);
                var reason = error is PdmRuleException or PdmConflictException ? error.Message : "历史料号核对未完成，请稍后重试。";
                foreach (var project in group) decisions.Add(project.Id, new("VerificationFailed", reason));
                continue;
            }
            foreach (var check in checks)
                decisions.Add(check.State.ProjectId, await PlanMasterHistoryAsync(check, actor, categories));
        }
        return decisions;
    }

    private async Task<MasterHistoryDecision> PlanMasterHistoryAsync(Inspection check, string actor,
        Lazy<Task<IReadOnlyList<MaterialCategory>>> categories)
    {
        const ProjectBomHeaderKind kind = ProjectBomHeaderKind.Master;
        var row = check.Rows.Single();
        var state = check.State;
        var config = check.Config;
        if (row.View.State is "conflict")
            return new("NeedsReview", row.View.Message);
        if (row.View.State is "confirmed")
            return new(null, null, state, config);
        var now = clock.GetUtcNow();
        AuditEntry Audit(string action, string detail) =>
            new(Guid.NewGuid(), now, actor, action, nameof(Project), state.ProjectId.ToString(), detail) { ProjectScopeId = state.ProjectId };
        if (row.View.State is "missing")
        {
            var absence = Audit(Confirmed, $"{state.Code} {BomHeaderService.KindLabel(kind)} 一级申请已从 U9C 账套 {config.EnterpriseCode} 组织 {config.OrganizationCode} 自动确认无历史料号。核对标识 {row.Proof}");
            return new(null, null, state, config, Absence: absence);
        }
        if (row.View.State is "linked" && row.Managed)
            return new(null, null, state, config);
        if (row is not { View.State: "existing", Candidate: { } item } || state.Blocked)
            return new("NeedsReview", "项目已有绑定、发布或申请记录，请核对历史料号。");
        var category = (await categories.Value).SingleOrDefault(c => c.Code == item.U9CategoryCode && c.IsActive && c.PdmKind == MaterialKind.Product);
        if (category is null || row.LocalCandidate is { } existing && !HistoricalBomService.MatchesHistoricalMaterial(existing, item, state.Code))
            return new("NeedsReview", "历史料号的本地分类或料品资料不一致，请核对。");
        var draft = row.LocalCandidate ?? U9MaterialFullSyncService.FromU9(item, category, actor, now);
        var audit = Audit("bom.header.history.sync", $"{state.Code} 一级申请自动关联 U9C 组织 {config.OrganizationCode} 的项目主 BOM 料号 {draft.MaterialCode}。");
        return new("Linked", $"已关联历史料号 {draft.MaterialCode}。", state, config,
            new(state, [new(kind, draft, row.LocalCandidate is null)], audit));
    }

    internal async Task CommitMasterHistoryAsync(Project project, MasterHistoryDecision decision, CancellationToken ct)
    {
        var company = project.OrganizationId ?? throw new PdmConflictException("项目公司已变化，请重新申请。");
        if (decision.Config is null || decision.Before is null
            || !HistoricalBomService.SameSource(decision.Config, await materials.GetIntegrationConfigurationAsync(ct)))
            throw new PdmConflictException("U9C 设置已变化，请重新核对。");
        var store = (IHistoricalBomStore)repository;
        if (decision.Link is { } link)
        {
            await store.SaveHistoricalBomAsync(company, [link], materials, ct);
            return;
        }
        var current = (await store.HistoricalBomStatesAsync(company, [project.Id], ct)).SingleOrDefault();
        if (current is null || Digest(current) != Digest(decision.Before))
            throw new PdmConflictException("项目或料号绑定已变化，请刷新后重试。");
        if (decision.Absence is { } audit) await repository.AppendAuditAsync(audit, ct);
    }

    internal async Task CheckGenerationAsync(IReadOnlyList<Project> projects, ProjectBomHeaderKind[] kinds, CancellationToken ct,
        Guid? selected = null, ReleasePackage? package = null)
    {
        var checks = await InspectAsync(projects, null, ct);
        foreach (var check in checks)
        {
            var state = check.State;
            // 手动生成使用账号可见的层级，隐藏全部子项目时不能把实际有下级的主项目误当作叶子。
            if (state.Parent && selected is null && kinds.Length > 1
                && !projects.Any(p => p.ParentProjectId == state.ProjectId))
                throw new PdmRuleException("当前未能核对该历史主项目的下级范围，已停止生成。请核对项目可见范围。");
            if (state.Parent && state.ProjectId == selected && kinds.Any(k => k != ProjectBomHeaderKind.Master))
                throw new PdmRuleException("该历史主项目有下级项目，仅可关联主 BOM 料号，请从对应子项目发布。");
            var required = check.Rows.Where(r => kinds.Contains(r.Kind)
                && (selected is null || state.ProjectId == selected || r.Kind == ProjectBomHeaderKind.Master)).ToArray();
            if (GenerationBlocker(check, required) is string reason) throw new PdmRuleException(reason);
            if (package is null || state.ProjectId != selected) continue;
            var protectedRows = required.Where(r => !r.Managed && r.Candidate is not null && r.Kind != ProjectBomHeaderKind.Master).ToArray();
            if (protectedRows.Length > 0)
                throw new PdmRuleException(await CompareAsync(package, state.Code, check.Config, protectedRows, ct));
        }
    }

    // 读取历史 A1 只用于差异提示。相同料号或相同用量不构成接管既有行的依据。
    private async Task<string> CompareAsync(ReleasePackage package, string projectCode, U9MaterialIntegrationConfiguration config, Row[] rows, CancellationToken ct)
    {
        var messages = new List<string>();
        try
        {
            var token = (await query.AuthenticateAsync(Authentication(config), ct)).Token;
            foreach (var row in rows)
            {
                var code = row.Candidate!.U9ItemCode!;
                var read = await query.QueryBomsAsync(config.BaseUrl, config.BomQueryPath, token,
                    U9BomQueryService.BuildPayload(config.OrganizationCode, code, "A1"), ct);
                var label = $"{BomHeaderService.KindLabel(row.Kind)} {code}";
                if (read.ResponseCode != 0 || read.Boms.Count > 1 ||
                    read.Boms.Any(b => b.OrganizationCode != config.OrganizationCode || b.ItemCode != code
                        || b.ItemId != row.Candidate.U9ItemId || b.BomVersionCode != "A1"
                        || !string.IsNullOrWhiteSpace(b.ProjectMapNum) && b.ProjectMapNum != projectCode))
                    messages.Add($"{label} 的 U9C 组织、母件或 A1 版本无法唯一核实");
                else if (read.Boms.Count == 0) messages.Add($"{label} 未查到历史 A1，请复核，未自动新建");
                else
                {
                    var items = ProjectBomU9SyncService.EffectiveItems(ProjectBomU9SyncService.CategorySnapshot(package, row.Kind)).ToArray();
                    var resolved = new List<PdmMaterial>();
                    foreach (var group in items.Select(i => i.DrawingNumber.Trim()).Distinct().Chunk(500))
                        resolved.AddRange(await materials.FindMaterialsByCodesAsync(group, ct));
                    messages.Add($"{label} " + Differences(read.Boms[0],
                        items.Select(item => item with { Quantity = package.DemandQuantity(item) }).ToArray(), resolved, 1));
                }
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            System.Diagnostics.Trace.TraceError("核对历史 BOM 明细失败：{0}", ex);
            return "未能完整读取 U9C 历史 BOM 明细，已暂停发布。请检查系统接口后再试。";
        }
        return string.Join("；", messages) + "。历史 BOM 仅供查阅，未接管明细，已暂停发布。";
    }

    internal static string Differences(U9BomReference bom, BomItem[] items, IReadOnlyList<PdmMaterial> local, decimal multiplier)
    {
        var old = bom.Components.Where(c => c.IsDelete != true && c.IsEffective != false).ToArray();
        if (old.Any(c => string.IsNullOrWhiteSpace(c.ItemId) || string.IsNullOrWhiteSpace(c.ItemCode) ||
                string.IsNullOrWhiteSpace(c.IssueUomCode) || c.UsageQty is not > 0 || c.ParentQty is not > 0))
            return "历史子件标识、数量或单位不完整，请复核";
        var byCode = local.ToDictionary(m => m.MaterialCode, StringComparer.OrdinalIgnoreCase);
        var before = old.GroupBy(c => (Code: c.ItemCode!, Unit: U9UnitCatalog.NormalizeBomUnit(c.IssueUomCode!)))
            .ToDictionary(g => g.Key, g => g.Sum(c => c.UsageQty!.Value / c.ParentQty!.Value));
        var ids = old.ToLookup(c => c.ItemCode!, c => c.ItemId!);
        var after = new Dictionary<(string Code, string Unit), decimal>();
        foreach (var item in items)
        {
            if (!byCode.TryGetValue(item.DrawingNumber.Trim(), out var material) || !material.U9SyncConfirmed
                || string.IsNullOrWhiteSpace(material.U9ItemCode) || string.IsNullOrWhiteSpace(material.U9ItemId)
                || ids[material.U9ItemCode].Any(id => id != material.U9ItemId))
                return $"第 {item.Sequence} 行子件料号或 U9C 内部标识无法核实";
            var key = (material.U9ItemCode, U9UnitCatalog.NormalizeBomUnit(item.Unit));
            after[key] = after.GetValueOrDefault(key) + item.Quantity * multiplier;
        }
        var changes = before.Keys.Union(after.Keys).Where(k => before.GetValueOrDefault(k) != after.GetValueOrDefault(k)).ToArray();
        if (changes.Length == 0) return $"历史 {before.Count} 项，料号、单位和数量一致";
        var first = changes[0];
        return $"历史 {before.Count} 项，本次 {after.Count} 项，差异 {changes.Length} 项，例如 {first.Code}（{first.Unit}）历史 {before.GetValueOrDefault(first):G29}、本次 {after.GetValueOrDefault(first):G29}";
    }

    internal async Task CheckMaterialAsync(PdmMaterial material, CancellationToken ct, U9MaterialIntegrationConfiguration? session = null)
    {
        if (material.Kind != MaterialKind.Product) return;
        var links = await materials.FindBomHeaderMaterialLinksAsync([material.Id], ct);
        if (links.Count == 0) return;
        var ids = links.Select(l => l.ProjectId).Distinct().ToArray();
        if (!(await Reviews.ReadHistoricalBomReviewsAsync(ids, ct)).Any(a => a.Action == Imported)) return;
        if (links.Distinct().Count() != 1)
            throw new PdmRuleException("历史 BOM 表头存在多处引用，请核对项目和类型。");
        var link = links.First();
        var project = await repository.FindProjectAsync(link.ProjectId, ct) ?? throw new PdmNotFoundException("历史项目不存在。");
        var check = (await InspectAsync([project], null, ct)).Single();
        var row = check.Rows.SingleOrDefault(r => r.Kind == link.Kind);
        if (row is not { Managed: true, View.State: "linked" } || row.View.CurrentCode != material.MaterialCode
            || session is not null && !HistoricalBomService.SameSource(check.Config, session))
            throw new PdmRuleException("历史项目 BOM 料号未复核、绑定冲突或组织已变化，已停止处理。请核对并关联原料号。");
    }

    internal async Task CheckWriteAsync(U9BomWriteCommand command, U9BomQueryResult current, CancellationToken ct)
    {
        var local = await materials.FindMaterialsByCodesAsync([command.ItemCode], ct);
        var bindings = await materials.FindBomHeaderMaterialLinksAsync(local.Select(m => m.Id).ToArray(), ct);
        if (bindings.Count == 0) return;
        var ids = bindings.Select(b => b.ProjectId).Distinct().ToArray();
        if (!(await Reviews.ReadHistoricalBomReviewsAsync(ids, ct)).Any(a => a.Action == Imported)) return;
        if (command.Session is null || bindings.Distinct().Count() != 1)
            throw new U9BomReviewRequiredException("历史项目 BOM 只能在核准的项目流程中处理，禁止直接写入。");
        var link = bindings.First();
        await CheckMaterialAsync(local.Single(m => m.Id == link.MaterialId), ct);
        command.Session.ValidateHistoricalTarget(link, current);
    }
}
