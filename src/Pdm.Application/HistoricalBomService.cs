using System.Security.Cryptography;
using System.Text.Json;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

public sealed record HistoricalBomEdge(string Master, string BomId, string Component, bool Approved);
public sealed record HistoricalBomSnapshot(IReadOnlyList<U9ItemReference> Items, IReadOnlyList<HistoricalBomEdge> Edges);
public sealed record HistoricalBomTarget(Guid ProjectId, string ProjectCode)
{
    public string Name { get; init; } = "";
    public string Division { get; init; } = "";
    public DateOnly? Date { get; init; }
    public DateOnly? OrderDate { get; init; }
    public Guid? ParentProjectId { get; init; }
    public bool HasChildren { get; init; }
}
public sealed record HistoricalBomSelection(Guid ProjectId, string? Stamp = null, Dictionary<string, string>? Choices = null);
public sealed record HistoricalBomRequest(Guid CompanyId, HistoricalBomSelection[] Projects);
public sealed record HistoricalBomRow(Guid ProjectId, string ProjectCode, string Name, string State, string Message,
    Dictionary<string,string> Codes, Dictionary<string,string> Current, int Count, string? Stamp)
{
    public Dictionary<string, string[]> Candidates { get; init; } = [];
    public string[] MissingKinds { get; init; } = [];
}
public sealed record HistoricalBomState(Guid ProjectId, string Code, string? Category, bool Parent, bool Blocked,
    Dictionary<ProjectBomHeaderKind,string> Current)
{
    // 已有表头申请、母件或 U9C 核实基准时，缺失绑定不能当作新号处理。
    public ProjectBomHeaderKind[] ReservedKinds { get; init; } = [];
    // 手工补关联不能改写同类既有流程。没有分项依据的旧快照仍按原保护处理。
    public SortedDictionary<ProjectBomHeaderKind, string>? LinkConflicts { get; init; }

    public string? LinkConflict(ProjectBomHeaderKind kind) =>
        LinkConflicts is null && Blocked ? "项目已有历史记录，请重新核对各类占用。" :
        LinkConflicts?.GetValueOrDefault(kind) is { } reason ? $"{BomHeaderService.KindLabel(kind)}{reason}，请先核对。" : null;
}
public sealed record HistoricalBomLink(ProjectBomHeaderKind Kind, PdmMaterial Material, bool Insert);
public sealed record HistoricalBomChange(HistoricalBomState Before, IReadOnlyList<HistoricalBomLink> Links, AuditEntry Audit)
{
    public ProjectBomHeaderKind[]? ApprovedScope { get; init; }
    public AuditEntry[] AdditionalAudits { get; init; } = [];
}
public interface IHistoricalBomStore
{
    Task<Guid[]> HistoricalProjectIdsAsync(Guid company, CancellationToken ct);
    Task<HistoricalBomState[]> HistoricalBomStatesAsync(Guid company, Guid[] ids, CancellationToken ct);
    Task SaveHistoricalBomAsync(Guid company, HistoricalBomChange[] batch, IMaterialRepository materials, CancellationToken ct);
}

public sealed partial class HistoricalBomService(IPdmRepository repository, IMaterialRepository materials, IU9OpenApiClient client,
    IU9SecretProtector protector, TimeProvider clock)
{
    public const int BatchSize = 60;
    private IHistoricalBomStore Store => (IHistoricalBomStore)repository;
    public static bool ValidKey(string value) => value.Length is > 0 and <= 100 &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');

    internal async Task<Project[]> AllowedAsync(Guid company, string actor, UserRole role, Guid[]? selected, CancellationToken ct, bool details = false, Dictionary<Guid, AuthorizationPolicy.ProjectGrantSnapshot>? access = null)
    {
        var tenant = TenantContext.Current;
        if (company == Guid.Empty || tenant?.CompanyId != company || !string.Equals(tenant.Username, actor, StringComparison.OrdinalIgnoreCase))
            throw new UnauthorizedAccessException("当前公司已切换，请重新核对历史项目。");
        // 每次（含 U9C 返回后提交前）只读取一次最新授权，不复用跨越网络等待的请求快照。
        TenantContext.Set(tenant with { Authorization = null, ReadResourceAuthorization = null, ResourceAuthorizationComputedForRead = false });
        try
        {
            var user = await repository.FindUserAsync(actor, ct);
            if (user is not { IsActive: true } || user.RequiresPasswordChangeAtSignIn)
                throw new UnauthorizedAccessException("账号已失效或需重新登录，请核对账号状态。");
            var settings = await repository.GetAuthorizationSettingsAsync(ct);
            var permissions = AuthorizationPolicy.PotentialPermissions(settings, user, company);
            string[] required = details
                ? [PermissionCodes.HistoricalBomDetail, PermissionCodes.MaterialView, PermissionCodes.ProjectView, PermissionCodes.ProjectContentView]
                : [PermissionCodes.HistoricalBomSync, PermissionCodes.MaterialView, PermissionCodes.ProjectView,
                    PermissionCodes.ProjectContentView, PermissionCodes.BomEdit];
            if (!required.All(p => FunctionPermissionCatalog.Contains(permissions, p)))
                throw new UnauthorizedAccessException(details ? "当前账号没有同步历史项目 BOM 明细的权限。" : "当前账号没有同步历史项目 BOM 料号的权限。");
            if (user.CompanyId != company && !AuthorizationPolicy.GlobalAllows(settings, user, user.CompanyId, AuthorizationActions.PlatformManage))
            {
                var scope = await repository.GetUserCompanyScopeAsync(actor, ct);
                if (scope?.PrimaryCompanyId != company && (scope?.CrossCompanyView != true || !scope.AccessibleCompanyIds.Contains(company)))
                    throw new UnauthorizedAccessException("当前账号无权访问所选公司。");
            }
            TenantContext.Set(TenantContext.Current! with { Authorization = settings, Permissions = permissions });
            return await AllowedProjectsAsync(company, actor, selected, ct, details, access);
        }
        finally { TenantContext.Set(tenant); }
    }

    private async Task<Project[]> AllowedProjectsAsync(Guid company, string actor, Guid[]? selected, CancellationToken ct, bool details, Dictionary<Guid, AuthorizationPolicy.ProjectGrantSnapshot>? access)
    {
        // 与授权器批量取联系人保持同样的查询规模，跨批次只计算一次项目授权。
        async Task<IReadOnlyList<Project>> LoadAsync(Guid[] keys)
        {
            const int pageSize = 500;
            if (keys.Length <= pageSize) return await repository.FindProjectsAsync(keys, ct);
            var all = new List<Project>(keys.Length);
            foreach (var part in keys.Chunk(pageSize)) all.AddRange(await repository.FindProjectsAsync(part, ct));
            return all;
        }
        var ids = selected ?? await Store.HistoricalProjectIdsAsync(company, ct);
        var projects = await LoadAsync(ids);
        var missingRoots = projects.Where(p => p.ParentProjectId.HasValue).Select(p => p.RootProjectId ?? p.ParentProjectId!.Value)
            .Except(projects.Select(p => p.Id)).ToArray();
        var resources = missingRoots.Length == 0 ? projects :
            projects.Concat(await LoadAsync(missingRoots)).ToArray();
        var grants = await AuthorizationPolicy.ReadProjectGrantsAsync(repository, ids, resources, actor, ct);
        var allowed = projects.Where(p => p.IsActive && p.OrganizationId == company && grants.TryGetValue(p.Id, out var g)
            && g.Allows(PermissionCodes.ProjectView) && g.Allows(PermissionCodes.ProjectContentView) && (details ? HistoricalDetailService.Kinds.Any(k => HistoricalDetailService.Allows(g, k)) : g.Allows(PermissionCodes.BomEdit))).ToArray();
        if (selected is not null && allowed.Length != ids.Length)
            throw new UnauthorizedAccessException("所选项目不存在或已超出当前公司的 BOM 表头维护范围。");
        if (access is not null)
            foreach (var project in allowed) access[project.Id] = grants[project.Id];
        return allowed;
    }

    public async Task<HistoricalBomTarget[]> TargetsAsync(Guid company, Guid? projectId, string actor, UserRole role, CancellationToken ct)
    {
        var allowed = await AllowedAsync(company, actor, role, null, ct);
        if (projectId.HasValue && !allowed.Any(p => p.Id == projectId)) return [];
        var parents = allowed.Where(p => p.ParentProjectId.HasValue).Select(p => p.ParentProjectId!.Value).ToHashSet();
        var roots = allowed.Where(p => !p.ParentProjectId.HasValue).ToDictionary(p => p.Id);
        return allowed.Where(p => projectId is null || p.Id == projectId || p.RootProjectId == projectId || p.ParentProjectId == projectId)
            .OrderBy(p => p.Code, StringComparer.OrdinalIgnoreCase).Select(p =>
            {
                var root = roots.GetValueOrDefault(p.RootProjectId ?? p.ParentProjectId ?? p.Id);
                return new HistoricalBomTarget(p.Id, p.Code)
                {
                    Name = p.Name, Division = p.ExecutionUnitName ?? root?.ExecutionUnitName ?? "",
                    ParentProjectId = p.ParentProjectId, HasChildren = parents.Contains(p.Id),
                    Date = p.CreatedAt is { } created ? DateOnly.FromDateTime(created.ToOffset(TimeSpan.FromHours(8)).DateTime) : null,
                    OrderDate = p.SignedDate ?? root?.SignedDate
                };
            }).ToArray();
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
        var codes = source.Items.Select(i => i.U9ItemCode).OfType<string>().Where(ValidKey).Distinct().ToArray();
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
            var match = MatchSource(state, candidates, edges, selection.Choices);
            var current = state.Current.ToDictionary(x => x.Key.ToString(), x => x.Value);
            var missingKinds = state.Parent || match.Conflict is not null || match.MissingMaster ? []
                : CollectionKinds.Except(match.Mapped.Keys).Select(x => x.ToString()).ToArray();
            HistoricalBomRow Result(string status, string message, int count = 0, string? stamp = null) =>
                new(project.Id, state.Code, project.Name, status, message, match.Codes, current, count, stamp)
                { Candidates = match.Candidates, MissingKinds = missingKinds };
            HistoricalBomRow Match()
            {
                if (match.Conflict is { } conflict) return Result("conflict", conflict);
                if (match.MissingMaster) return Result(state.LinkConflict(ProjectBomHeaderKind.Master) is not null ? "conflict" : "missing", "未找到规格等于项目号的 U9C 主料号");
                var links = new List<HistoricalBomLink>();
                foreach (var (kind, item) in match.Mapped)
                {
                    var code = item.U9ItemCode!;
                    if (!categories.TryGetValue(item.U9CategoryCode!, out var category))
                        return Result("conflict", $"{code} 对应的本地分类不可用");
                    var found = local.TryGetValue(code, out var material);
                    if (material is not null && (!MatchesHistoricalMaterial(material, item, state.Code)
                        || used[material.Id].Any(l => l.ProjectId != project.Id || l.Kind != kind)))
                        return Result("conflict", $"{code} 本地资料不一致、已停用或另有占用");
                    if (!state.Current.ContainsKey(kind))
                        links.Add(new(kind, material ?? U9MaterialFullSyncService.FromU9(item, category, actor, now), !found));
                }
                if (links.Count == 0) return Result("same", "已关联，无需重复同步");
                foreach (var link in links)
                    if (state.LinkConflict(link.Kind) is { } reason)
                        return Result("conflict", reason + "其他类型可在「复核」中单独关联。");
                var stamp = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
                {
                    company, actor, config.EnterpriseCode, config.OrganizationCode, config.BaseUrl, state, candidates,
                    selected = match.Codes.OrderBy(pair => pair.Key), edges = match.Contents.OrderBy(e => e.Component), versions = links.Select(l => l.Insert ? null : new { l.Material.Id, l.Material.RowVersion })
                })));
                if (confirm)
                {
                    if (selection.Stamp != stamp) throw new PdmConflictException($"{state.Code} 的本地资料或 U9C 数据已变化，请重新核对。");
                    var detail = string.Join("、", links.Select(l => $"{l.Kind}={l.Material.MaterialCode}"));
                    batch.Add(new(state, links, new(Guid.NewGuid(), now, actor, "bom.header.history.sync", nameof(Project),
                        project.Id.ToString(), $"{state.Code} 关联 U9C 组织 {config.OrganizationCode} 已核准主 BOM {match.Contents[0].BomId}，{detail}")));
                    return Result("done", $"已关联 {links.Count} 个料号", links.Count);
                }
                if (missingKinds.Length > 0)
                    return Result("partial", $"仅匹配 {match.Mapped.Count} 个料号，可补齐 {links.Count} 个，缺失项保留空白", links.Count, stamp);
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

    internal static bool MatchesHistoricalMaterial(PdmMaterial material, U9ItemReference item, string projectCode) =>
        !material.IsArchived && material.U9IsEffective != false && material.U9SyncConfirmed
        && material.Kind == MaterialKind.Product && material.ApprovalStatus == MaterialApprovalStatus.Approved
        && material.CategoryCode == item.U9CategoryCode && material.U9ItemId == item.U9ItemId && material.U9ItemCode == item.U9ItemCode
        && string.Equals(material.Specification?.Trim(), projectCode, StringComparison.OrdinalIgnoreCase)
        && material.Name.Trim() == item.U9ItemName && material.UnitCode == U9UnitCatalog.NormalizeInbound(item.U9UnitCode);

    internal static bool SameSource(U9MaterialIntegrationConfiguration a, U9MaterialIntegrationConfiguration b) =>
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
