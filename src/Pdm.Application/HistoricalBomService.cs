using System.Security.Cryptography;
using System.Text.Json;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

public sealed record HistoricalBomEdge(string Master, string BomId, string Component, bool Approved);
public sealed record HistoricalBomSnapshot(IReadOnlyList<U9ItemReference> Items, IReadOnlyList<HistoricalBomEdge> Edges);
public sealed record HistoricalBomTarget(Guid ProjectId, string ProjectCode);
public sealed record HistoricalBomSelection(Guid ProjectId, string? Stamp = null);
public sealed record HistoricalBomRequest(Guid CompanyId, HistoricalBomSelection[] Projects);
public sealed record HistoricalBomRow(Guid ProjectId, string ProjectCode, string Name, string State, string Message,
    Dictionary<string,string> Codes, Dictionary<string,string> Current, int Count, string? Stamp);
public sealed record HistoricalBomState(Guid ProjectId, string Code, string? Category, bool Parent, bool Blocked,
    Dictionary<ProjectBomHeaderKind,string> Current);
public sealed record HistoricalBomLink(ProjectBomHeaderKind Kind, PdmMaterial Material, bool Insert);
public sealed record HistoricalBomChange(HistoricalBomState Before, IReadOnlyList<HistoricalBomLink> Links, AuditEntry Audit);
public interface IHistoricalBomStore
{
    Task<Guid[]> HistoricalProjectIdsAsync(Guid company, CancellationToken ct);
    Task<HistoricalBomState[]> HistoricalBomStatesAsync(Guid company, Guid[] ids, CancellationToken ct);
    Task SaveHistoricalBomAsync(Guid company, HistoricalBomChange[] batch, IMaterialRepository materials, CancellationToken ct);
}

public sealed class HistoricalBomService(IPdmRepository repository, IMaterialRepository materials, IU9OpenApiClient client,
    IU9SecretProtector protector, TimeProvider clock)
{
    public const int BatchSize = 60;
    private IHistoricalBomStore Store => (IHistoricalBomStore)repository;
    public static bool ValidKey(string value) => value.Length is > 0 and <= 100 &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');

    private async Task<Project[]> AllowedAsync(Guid company, string actor, UserRole role, Guid[]? selected, CancellationToken ct)
    {
        if (company == Guid.Empty || TenantContext.CompanyId != company)
            throw new UnauthorizedAccessException("当前公司已切换，请重新核对历史项目。");
        foreach (var permission in new[] { PermissionCodes.HistoricalBomSync, PermissionCodes.MaterialView, PermissionCodes.ProjectView, PermissionCodes.ProjectContentView, PermissionCodes.BomEdit })
            if (!await repository.HasUserPermissionAsync(actor, role, permission, ct))
                throw new UnauthorizedAccessException("当前账号没有同步历史项目 BOM 料号的权限。");
        var ids = selected ?? await Store.HistoricalProjectIdsAsync(company, ct);
        var projects = await repository.FindProjectsAsync(ids, ct);
        var missingRoots = projects.Where(p => p.ParentProjectId.HasValue).Select(p => p.RootProjectId ?? p.ParentProjectId!.Value)
            .Except(projects.Select(p => p.Id)).ToArray();
        var resources = missingRoots.Length == 0 ? projects :
            projects.Concat(await repository.FindProjectsAsync(missingRoots, ct)).ToArray();
        var grants = await AuthorizationPolicy.ReadProjectGrantsAsync(repository, ids, resources, actor, ct);
        var allowed = projects.Where(p => p.IsActive && p.OrganizationId == company && grants.TryGetValue(p.Id, out var g)
            && g.Allows(PermissionCodes.ProjectView) && g.Allows(PermissionCodes.ProjectContentView) && g.Allows(PermissionCodes.BomEdit)).ToArray();
        if (selected is not null && allowed.Length != ids.Length)
            throw new UnauthorizedAccessException("所选项目不存在或已超出当前公司的 BOM 表头维护范围。");
        return allowed;
    }

    public async Task<HistoricalBomTarget[]> TargetsAsync(Guid company, Guid? projectId, string actor, UserRole role, CancellationToken ct)
    {
        var allowed = await AllowedAsync(company, actor, role, null, ct);
        if (projectId.HasValue && !allowed.Any(p => p.Id == projectId)) return [];
        return allowed.Where(p => projectId is null || p.Id == projectId || p.RootProjectId == projectId)
            .OrderBy(p => p.Code, StringComparer.OrdinalIgnoreCase).Select(p => new HistoricalBomTarget(p.Id, p.Code)).ToArray();
    }

    public async Task<HistoricalBomRow[]> RunAsync(HistoricalBomRequest request, bool confirm, string actor, UserRole role, CancellationToken ct)
    {
        if (request.Projects is not { Length: > 0 and <= BatchSize } || request.Projects.Any(x => x is null || x.ProjectId == Guid.Empty
            || confirm && x.Stamp?.Length != 64) || request.Projects.DistinctBy(x => x.ProjectId).Count() != request.Projects.Length)
            throw new PdmRuleException($"每批请选择 1 至 {BatchSize} 个不同的历史项目，确认前须先核对。");
        var company = request.CompanyId;
        var ids = request.Projects.Select(s => s.ProjectId).ToArray();
        var projects = (await AllowedAsync(company, actor, role, ids, ct)).ToDictionary(x => x.Id);
        var states = (await Store.HistoricalBomStatesAsync(company, ids, ct)).ToDictionary(x => x.ProjectId);
        if (states.Count != ids.Length) throw new PdmRuleException("仅可同步当前公司的历史导入项目。");
        var config = await materials.GetIntegrationConfigurationAsync(ct);
        var org = (await repository.ListActiveProjectOrganizationsAsync(ct)).SingleOrDefault(o => o.Id == company);
        if (org is null || org.ProjectCompanyCode != config.OrganizationCode || string.IsNullOrWhiteSpace(config.ClientSecretCiphertext))
            throw new PdmRuleException("当前公司与 U9C 组织不匹配或接口未配置，请核对系统接口。");
        var keys = states.Values.Select(s => s.Code).Where(ValidKey).ToArray();
        HistoricalBomSnapshot source;
        try
        {
            source = keys.Length == 0 ? new([], []) : await client.ReadHistoricalHeadersAsync(new(config.BaseUrl, config.EnterpriseCode,
                config.OrganizationCode, config.UserCode, config.ClientId, protector.Unprotect(config.ClientSecretCiphertext)), keys, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            System.Diagnostics.Trace.TraceError("历史项目 BOM 核对失败，公司 {0}，项目数 {1}，{2}", company, keys.Length, ex);
            throw new PdmRuleException("未能完整读取 U9C 料品和主 BOM，请核对接口后重试。本批未写入。");
        }
        var byProject = source.Items.ToLookup(i => i.U9Specification ?? "", StringComparer.OrdinalIgnoreCase);
        var edges = source.Edges.ToLookup(e => e.Master);
        var codes = source.Items.Select(i => i.U9ItemCode!).Distinct().ToArray();
        var local = (await materials.FindMaterialsByCodesAsync(codes, ct)).ToDictionary(m => m.MaterialCode, StringComparer.OrdinalIgnoreCase);
        var used = (await materials.FindBomHeaderMaterialLinksAsync(local.Values.Select(m => m.Id).ToArray(), ct)).ToLookup(l => l.MaterialId);
        var categories = (await materials.ListCategoriesAsync(true, ct)).Where(c => c.IsActive && c.PdmKind == MaterialKind.Product)
            .ToDictionary(c => c.Code);
        var rows = new List<HistoricalBomRow>();
        var batch = new List<HistoricalBomChange>();
        var now = clock.GetUtcNow();
        foreach (var selection in request.Projects)
        {
            var state = states[selection.ProjectId];
            var project = projects[selection.ProjectId];
            var candidates = byProject[state.Code].OrderBy(i => i.U9ItemCode).ToArray();
            var proposed = new Dictionary<string,string>();
            var current = state.Current.ToDictionary(x => x.Key.ToString(), x => x.Value);
            HistoricalBomRow Result(string status, string message, int count = 0, string? stamp = null) =>
                new(project.Id, state.Code, project.Name, status, message, proposed, current, count, stamp);
            HistoricalBomRow Match()
            {
                if (!ValidKey(state.Code)) return Result("conflict", "项目号格式需人工核对");
                var masters = candidates.Where(i => i.U9CategoryCode is "0301" or "0302").ToArray();
                proposed["Master"] = string.Join("、", masters.Select(i => i.U9ItemCode));
                if (masters.Length == 0) return Result(state.Blocked || current.Count > 0 ? "conflict" : "missing", "未找到规格等于项目号的 U9C 主料号");
                if (masters.Length != 1 || masters[0].U9CategoryCode != state.Category) return Result("conflict", "主料号不唯一或分类与项目不符");
                var master = masters[0];
                var contents = edges[master.U9ItemCode!].ToArray();
                if (contents.Any(e => string.IsNullOrWhiteSpace(e.Component) || string.IsNullOrWhiteSpace(e.BomId)))
                    return Result("conflict", "主 BOM 关系不完整，请核对 U9C");
                if (contents.Length == 0 || contents.Any(e => !e.Approved) || contents.DistinctBy(e => e.BomId).Count() != 1)
                    return Result("conflict", "缺少唯一、已核准且有有效子件的 A1 主 BOM");
                var mapped = new Dictionary<ProjectBomHeaderKind,U9ItemReference> { [ProjectBomHeaderKind.Master] = master };
                if (!state.Parent)
                {
                    var children = candidates.Where(i => i.U9CategoryCode == "0201").ToArray();
                    foreach (var group in children.GroupBy(i => Classify(i.U9ItemName)))
                    {
                        if (group.Key is not { } kind) return Result("conflict", $"请核对合集 {group.First().U9ItemCode} 的用途或追加关系");
                        proposed[kind.ToString()] = string.Join("、", group.Select(i => i.U9ItemCode));
                        if (group.Count() != 1) return Result("conflict", "同一 BOM 类型存在多个料号");
                        mapped.Add(kind, group.Single());
                    }
                    var attached = contents.Select(e => e.Component).ToHashSet();
                    if (children.Any(i => !attached.Contains(i.U9ItemCode!)) ||
                        attached.Any(c => c.StartsWith("0201", StringComparison.Ordinal) && !children.Any(i => i.U9ItemCode == c)))
                        return Result("conflict", "主 BOM 的合集与项目号匹配结果不一致");
                }
                if (state.Blocked) return Result("conflict", "已有发布、料号申请、版本或 U9C 同步记录，请先核对");
                if (current.Any(kv => proposed.GetValueOrDefault(kv.Key) != kv.Value)) return Result("conflict", "现有绑定不同，不覆盖");
                var links = new List<HistoricalBomLink>();
                foreach (var (kind, item) in mapped)
                {
                    var code = item.U9ItemCode!;
                    if (U9MaterialContract.EffectiveState(item) != true || string.IsNullOrWhiteSpace(item.U9ItemName)
                        || string.IsNullOrWhiteSpace(item.U9UnitCode) || string.IsNullOrWhiteSpace(item.U9ItemId)
                        || !categories.TryGetValue(item.U9CategoryCode!, out var category))
                        return Result("conflict", $"{code} 已停用、分类不可用或资料不完整");
                    var found = local.TryGetValue(code, out var material);
                    if (material is not null && (material.IsArchived || material.U9IsEffective == false || !material.U9SyncConfirmed
                        || material.Kind != MaterialKind.Product || material.ApprovalStatus != MaterialApprovalStatus.Approved
                        || material.CategoryCode != item.U9CategoryCode || material.U9ItemId != item.U9ItemId || material.U9ItemCode != code
                        || !string.Equals(material.Specification?.Trim(), state.Code, StringComparison.OrdinalIgnoreCase)
                        || material.Name.Trim() != item.U9ItemName || material.UnitCode != U9UnitCatalog.NormalizeInbound(item.U9UnitCode)
                        || used[material.Id].Any(l => l.ProjectId != project.Id || l.Kind != kind)))
                        return Result("conflict", $"{code} 本地资料不一致、已停用或另有占用");
                    if (!state.Current.ContainsKey(kind))
                        links.Add(new(kind, material ?? U9MaterialFullSyncService.FromU9(item, category, actor, now), !found));
                }
                if (links.Count == 0) return Result("same", "已关联，无需重复同步");
                var stamp = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
                {
                    company, actor, config.EnterpriseCode, config.OrganizationCode, config.BaseUrl, state, candidates,
                    edges = contents.OrderBy(e => e.Component), versions = links.Select(l => l.Insert ? null : new { l.Material.Id, l.Material.RowVersion })
                })));
                if (confirm)
                {
                    if (selection.Stamp != stamp) throw new PdmConflictException($"{state.Code} 的本地资料或 U9C 数据已变化，请重新核对。");
                    var detail = string.Join("、", links.Select(l => $"{l.Kind}={l.Material.MaterialCode}"));
                    batch.Add(new(state, links, new(Guid.NewGuid(), now, actor, "bom.header.history.sync", nameof(Project),
                        project.Id.ToString(), $"{state.Code} 关联 U9C 组织 {config.OrganizationCode} 已核准主 BOM {contents[0].BomId}，{detail}")));
                    return Result("done", $"已关联 {links.Count} 个料号", links.Count);
                }
                return Result("ready", state.Parent ? "有子项目，仅关联主料号" : $"补齐 {links.Count} 个料号，缺失项保留空白", links.Count, stamp);
            }
            rows.Add(Match());
        }
        if (confirm)
        {
            if (rows.Any(r => r.State is not ("done" or "same"))) throw new PdmConflictException("项目匹配结果已变化，本批未写入，请重新核对。");
            if (batch.Count > 0)
            {
                // U9C 查询期间可能调整授权，提交前重新按当前公司及项目核验。
                await AllowedAsync(company, actor, role, ids, ct);
                if (!SameSource(config, await materials.GetIntegrationConfigurationAsync(ct)))
                    throw new PdmConflictException("U9C 组织或账套已变更，请重新核对。");
                await Store.SaveHistoricalBomAsync(company, batch.ToArray(), materials, ct);
            }
        }
        return rows.ToArray();
    }

    private static bool SameSource(U9MaterialIntegrationConfiguration a, U9MaterialIntegrationConfiguration b) =>
        a.BaseUrl == b.BaseUrl && a.EnterpriseCode == b.EnterpriseCode && a.OrganizationCode == b.OrganizationCode
        && a.ClientId == b.ClientId && a.UserCode == b.UserCode && a.ClientSecretCiphertext == b.ClientSecretCiphertext;

    internal static ProjectBomHeaderKind? Classify(string? name) => name switch
    {
        "机械外购件合集" or "标准件BOM" => ProjectBomHeaderKind.Standard,
        "非标机加件合集" or "非标件BOM" => ProjectBomHeaderKind.NonStandard,
        "电气外购件合集" or "电气件BOM" => ProjectBomHeaderKind.Electrical,
        _ => null
    };
}
