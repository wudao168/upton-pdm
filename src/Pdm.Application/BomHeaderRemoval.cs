using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

public sealed record BomHeaderRemovalRequest(Guid ProjectId,
    [property: JsonRequired, JsonConverter(typeof(JsonStringEnumConverter))] ProjectBomHeaderKind Kind, Guid MaterialId,
    string? Stamp = null, string? MaterialCode = null);
public sealed record BomHeaderRemovalPreview(string MaterialCode, string? Stamp, bool CanRemove, string Action,
    string[] PlmChecks, string[] U9Checks, string[] Blockers);
public sealed record BomHeaderRemovalResult(string Message);

public sealed partial class BomHeaderService
{
    private static readonly byte[] RemovalKey = RandomNumberGenerator.GetBytes(32);
    private static readonly TimeSpan PreviewLifetime = TimeSpan.FromMinutes(5);
    private sealed record RemovalRights(HashSet<Guid> Projects, bool History)
    {
        public bool Allows(Guid project, PdmMaterial material) =>
            Projects.Contains(project) && (material.SourceSystem == MaterialDataSource.Pdm || History);
    }

    // 复用料品删除、表头绑定及历史关联权限。目录批量计算，提交时按真实资源重新授权。
    private async Task<RemovalRights> RemovalRightsAsync(Project[] resources, Guid[] ids, string actor, UserRole role, CancellationToken ct)
    {
        if (TenantContext.CompanyId is not Guid company || company == Guid.Empty || ids.Length == 0)
            return new([], false);
        foreach (var permission in new[] { PermissionCodes.MaterialView, PermissionCodes.MaterialManage,
                     PermissionCodes.ProjectView, PermissionCodes.ProjectContentView, PermissionCodes.BomEdit })
            if (!await repository.HasUserPermissionAsync(actor, role, permission, ct)) return new([], false);
        var grants = await AuthorizationPolicy.ReadProjectGrantsAsync(repository, ids, resources, actor, ct);
        return new(resources.Where(p => p.OrganizationId == company && p.IsActive && grants.TryGetValue(p.Id, out var g)
            && g.Allows(PermissionCodes.ProjectView) && g.Allows(PermissionCodes.ProjectContentView) && g.Allows(PermissionCodes.BomEdit))
            .Select(p => p.Id).ToHashSet(), await repository.HasUserPermissionAsync(actor, role, PermissionCodes.HistoricalBomSync, ct));
    }

    private async Task<Project> RequireRemovalProjectAsync(Guid id, string actor, UserRole role, CancellationToken ct)
    {
        var project = await repository.FindProjectAsync(id, ct);
        if (project is null || project.OrganizationId != TenantContext.CompanyId || !project.IsActive)
            throw new UnauthorizedAccessException("当前公司没有该项目的操作权限。");
        var root = project.RootProjectId ?? project.ParentProjectId ?? id;
        var rights = await RemovalRightsAsync(root == id ? [project] : (await repository.FindProjectsAsync([root, id], ct)).ToArray(),
            [id], actor, role, ct);
        if (!rights.Projects.Contains(id))
            throw new UnauthorizedAccessException("请核对料品管理权限及该项目的 BOM 编辑范围。");
        return project;
    }

    private sealed record RemovalPlan(BomHeaderRemovalTarget Target, PdmMaterial Material,
        MaterialService.RemovalLookup? Lookup, BomHeaderRemovalPreview Preview);

    private static string SignRemoval(BomHeaderRemovalTarget target, string actor, DateTimeOffset issued,
        string action, MaterialService.RemovalLookup remote) =>
        Convert.ToHexString(HMACSHA256.HashData(RemovalKey, JsonSerializer.SerializeToUtf8Bytes(new
        {
            target, actor, TenantContext.Current!.UserId, issued, action,
            remote.Configuration.BaseUrl, remote.Configuration.EnterpriseCode, remote.Configuration.OrganizationCode,
            remote.Configuration.ClientId, remote.Configuration.UpdatedAt, remote.Configuration.WriteEnabled,
            id = remote.Item?.U9ItemId, remote.References
        })));

    public async Task<BomHeaderRemovalPreview> PreviewRemovalAsync(BomHeaderRemovalRequest request, string actor, UserRole role, CancellationToken ct)
    {
        var project = await RequireRemovalProjectAsync(request.ProjectId, actor, role, ct);
        return (await InspectHeaderAsync(project, request, actor, role, timeProvider.GetUtcNow().ToUnixTimeSeconds(), ct)).Preview;
    }

    private async Task<RemovalPlan> InspectHeaderAsync(Project project, BomHeaderRemovalRequest request, string actor,
        UserRole role, long issued, CancellationToken ct)
    {
        if (!Enum.IsDefined(request.Kind) || request.MaterialId == Guid.Empty)
            throw new PdmRuleException("请从 BOM 料号列表选择要核对的记录。");
        var binding = (await repository.ListProjectBomHeaderBindingsAsync(project.Id, ct)).SingleOrDefault(b => b.Kind == request.Kind);
        if (binding is null || binding.MaterialId != request.MaterialId)
            throw new PdmConflictException("本行仅有历史记录或当前绑定已变化，无法安全删除。请刷新并核对项目 BOM。");
        var item = await materials.FindMaterialAsync(request.MaterialId, ct) ?? throw new PdmNotFoundException("该料品已不存在，请刷新列表。");
        var history = item.SourceSystem == MaterialDataSource.U9C;
        if (history && !await repository.HasUserPermissionAsync(actor, role, PermissionCodes.HistoricalBomSync, ct))
            throw new UnauthorizedAccessException("解除历史关联需要历史项目 BOM 料号同步权限。");
        var target = new BomHeaderRemovalTarget(project.OrganizationId!.Value, project.Id, binding.Kind, item.Id,
            item.RowVersion, item.MaterialCode, binding.RowVersion, history);
        var local = new List<string> { history ? "U9C 历史料号，仅核对能否解除当前绑定。" : "核对 PLM 料品、项目绑定和历史记录。" };
        var u9 = new List<string>();
        var errors = new List<string>();
        if (item.IsArchived) local.Add("该料品已停用。删除结果待确认时请以本次 U9C 实时核对为准。");
        if (string.IsNullOrWhiteSpace(item.MaterialCode) || item.Kind != MaterialKind.Product ||
            item.CategoryCode != RequiredCategoryCode(project, request.Kind) || !history && item.MasterOwner != MaterialMasterOwner.Pdm ||
            !string.IsNullOrWhiteSpace(item.U9ItemCode) && item.U9ItemCode != item.MaterialCode)
            errors.Add("料号、产品分类或主档归属与当前 BOM 不符，请先核对绑定。");
        var blockers = await ((IBomHeaderRemovalStore)repository).CheckBomHeaderRemovalAsync(target, materials, ct);
        errors.AddRange(blockers);
        if (errors.Count == 0) local.Add("当前绑定可解除，未发现阻止操作的其他引用、发布历史或在途任务。");
        else local.Add("本地检查未通过，请核对下方原因。");

        var config = await materials.GetIntegrationConfigurationAsync(ct);
        var org = (await repository.ListActiveProjectOrganizationsAsync(ct)).SingleOrDefault(o => o.Id == project.OrganizationId);
        MaterialService.RemovalLookup? lookup = null;
        if (org is null || string.IsNullOrWhiteSpace(config.OrganizationCode) || org.ProjectCompanyCode != config.OrganizationCode
            || string.IsNullOrWhiteSpace(config.EnterpriseCode) || string.IsNullOrWhiteSpace(config.ClientSecretCiphertext)
            || !string.Equals(config.BomQueryPath, U9BomContract.QueryPath, StringComparison.OrdinalIgnoreCase))
            errors.Add("当前公司与 U9C 组织不符或查询配置不完整，请检查系统接口。");
        else
        {
            u9.Add($"企业 {config.EnterpriseCode} · 组织 {config.OrganizationCode}");
            try
            {
                lookup = await materialService.LookupRemovalAsync(item, config, true, ct);
                if (lookup.Item is null)
                    u9.Add("料品查询和组织核对均未找到该料号，不发送 U9C 删除请求。");
                else
                {
                    u9.Add($"已核实料号 {item.MaterialCode} 和内部标识 {lookup.Item.U9ItemId}。");
                    if (lookup.References.Count == 0)
                        u9.Add("未查到母子 BOM、库存或已核对的业务单据引用。其他业务引用由 U9C 删除接口最终校验。");
                    else if (history) u9.AddRange(lookup.References);
                    else errors.AddRange(lookup.References);
                    if (!history && materialService.U9WritesPaused)
                        errors.Add(U9RuntimePolicy.PausedMessage);
                    else if (!history && (!config.WriteEnabled || !string.Equals(config.ItemDeletePath, U9MaterialContract.DeletePath, StringComparison.OrdinalIgnoreCase)))
                        errors.Add("U9C 料品写入未启用或删除接口配置不符，不允许只删除 PLM 料品。");
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                System.Diagnostics.Trace.TraceError("BOM 料号删除预检 {0}：{1}", item.Id, ex);
                errors.Add(ex is PdmRuleException && ex.Message.StartsWith("U9C ", StringComparison.Ordinal) && !ex.Message.Contains("ResCode")
                    ? ex.Message : "未能完整核实 U9C 料品身份或引用，请核对组织、连接及接口权限后重试。");
            }
        }
        var action = errors.Count > 0 || lookup is null ? "Blocked" : history ? "UnlinkOnly" : lookup.Item is null ? "DeleteLocal" : "DeleteBoth";
        var stamp = action == "Blocked" ? null : $"{issued}.{SignRemoval(target, actor, DateTimeOffset.FromUnixTimeSeconds(issued), action, lookup!)}";
        return new(target, item, lookup, new(item.MaterialCode, stamp, stamp != null, action, [..local], [..u9], [..errors]));
    }

    public async Task<BomHeaderRemovalResult> RemoveHeaderAsync(BomHeaderRemovalRequest request, string actor, UserRole role, CancellationToken ct)
    {
        var project = await RequireRemovalProjectAsync(request.ProjectId, actor, role, ct);
        var parts = request.Stamp?.Split('.');
        var now = timeProvider.GetUtcNow().ToUnixTimeSeconds();
        if (parts is not [_, { Length: 64 }] || !long.TryParse(parts[0], out var issued)
            || issued > now || issued < now - PreviewLifetime.TotalSeconds || string.IsNullOrWhiteSpace(request.MaterialCode))
            throw new PdmConflictException("请先重新核对两端引用，并输入完整料号确认。");
        var gate = AutomaticApplicationLocks.GetOrAdd(project.RootProjectId ?? project.Id, static _ => new SemaphoreSlim(1, 1));
        if (!await gate.WaitAsync(0, ct)) throw new PdmConflictException("该项目正在处理 BOM 料号，请稍后重新核对。");
        var syncGate = ProjectBomU9SyncService.AutomationLocks.GetOrAdd((project.Id, request.Kind), static _ => new SemaphoreSlim(1, 1));
        var syncHeld = false;
        try
        {
            syncHeld = await syncGate.WaitAsync(0, ct);
            if (!syncHeld) throw new PdmConflictException("该 BOM 正在与 U9C 同步，请在任务结束后重新核对。");
            var plan = await InspectHeaderAsync(project, request, actor, role, issued, ct);
            if (!plan.Preview.CanRemove) throw new PdmRuleException(string.Join(" ", plan.Preview.Blockers));
            if (request.Stamp != plan.Preview.Stamp || request.MaterialCode != plan.Material.MaterialCode ||
                timeProvider.GetUtcNow().ToUnixTimeSeconds() - issued > PreviewLifetime.TotalSeconds)
                throw new PdmConflictException("料号、绑定或 U9C 状态与确认时不一致，或核对已过期，请重新核对。");

            var target = plan.Target;
            var lookup = plan.Lookup!;
            var message = plan.Preview.Action switch
            {
                "UnlinkOnly" => $"已解除项目与历史料号 {target.MaterialCode} 的绑定，保留 PLM 和 U9C 料品。",
                "DeleteBoth" => $"已删除 U9C 料品 {target.MaterialCode} 并回查确认，已删除 PLM 料品和项目绑定。",
                "DeleteLocal" => $"已核实 U9C 不存在料品 {target.MaterialCode}，已删除 PLM 料品和项目绑定。",
                _ => throw new PdmRuleException("核对结果无效，请重新核对。")
            };
            var audit = new AuditEntry(Guid.NewGuid(), timeProvider.GetUtcNow(), actor,
                target.UnlinkOnly ? "bom.header.unlink" : "bom.header.remove", nameof(Project), project.Id.ToString(),
                $"{project.Code} {KindLabel(target.Kind)}，主档 {target.MaterialId}，U9C 组织 {lookup.Configuration.OrganizationCode}，" +
                $"内部标识 {plan.Material.U9ItemId ?? "无"}。{message}") { ProjectScopeId = project.Id };
            // 不持有数据库锁进行批量预检。重新鉴权后由仓库锁定目标，复查并预演本地清理，
            // 仅在该操作已可提交时执行最终的 U9C 删除与回查。
            await RequireRemovalProjectAsync(project.Id, actor, role, ct);
            if (target.UnlinkOnly && !await repository.HasUserPermissionAsync(actor, role, PermissionCodes.HistoricalBomSync, ct))
                throw new UnauthorizedAccessException("当前账号无权解除历史关联。");
            var fresh = await materials.GetIntegrationConfigurationAsync(ct);
            if (!SameRemovalConfiguration(lookup.Configuration, fresh))
                throw new PdmConflictException("核对期间 U9C 配置已变化，请重新核对。");
            target = target with { ExpectedConfiguration = fresh };

            // 跨系统没有共同事务。先持久化本地停用状态，进程意外退出也不能继续使用待确认的料号。
            // 已停用的料品保持原状，明确拒绝时只恢复本次操作临时停用的版本。
            bool uncertain = false;
            var heldHere = !target.UnlinkOnly && lookup.Item is not null && !plan.Material.IsArchived;
            if (heldHere)
            {
                ct.ThrowIfCancellationRequested();
                var held = await materials.ArchiveMaterialAsync(target.MaterialId, target.MaterialVersion, actor,
                    timeProvider.GetUtcNow(), CancellationToken.None);
                if (held.RowVersion != target.MaterialVersion + 1 || !held.IsArchived)
                    throw new PdmConflictException("料品在临时停用期间已变化，已阻止删除，请重新核对。");
                target = target with { MaterialVersion = held.RowVersion };
            }
            try
            {
                await ((IBomHeaderRemovalStore)repository).RemoveBomHeaderAsync(target, materials, audit, async token =>
                {
                    if (lookup.Item is null) return;
                    await materialService.DeleteAndVerifyRemovalAsync(plan.Material, lookup, state => uncertain = state, token);
                }, ct);
            }
            catch (Exception ex)
            {
                if (!uncertain && heldHere)
                    await materials.ReactivateMaterialAsync(target.MaterialId, target.MaterialVersion, actor,
                        timeProvider.GetUtcNow(), CancellationToken.None);
                if (!uncertain) throw;
                System.Diagnostics.Trace.TraceError("BOM 料号删除结果待核实 {0}：{1}", target.MaterialId, ex);
                var current = await materials.FindMaterialAsync(target.MaterialId, CancellationToken.None);
                if (current is null) throw new PdmConflictException("本地提交结果待确认，请刷新并核对项目绑定和删除审计。");
                await repository.AppendAuditAsync(audit with
                {
                    Id = Guid.NewGuid(), Action = "bom.header.remove.unconfirmed",
                    Detail = $"料号 {target.MaterialCode} 删除结果待核实，已保留绑定，请重新核对。"
                }, CancellationToken.None);
                throw new PdmRuleException("删除结果未能确认，已保留本地记录。请刷新并重新核对两端状态后处理。");
            }
            return new(message);
        }
        finally
        {
            if (syncHeld) syncGate.Release();
            gate.Release();
        }
    }

    private static bool SameRemovalConfiguration(U9MaterialIntegrationConfiguration previous, U9MaterialIntegrationConfiguration current) =>
        previous with { UnitCodeMappings = null } == current with { UnitCodeMappings = null };
}
