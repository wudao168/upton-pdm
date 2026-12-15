using System.Text.Json;
using Dapper;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Infrastructure;

// 发布包 ID 全局唯一。公司和项目是不可变的校验项，不能因项目资料变动再选一台。
internal sealed record PreviewPackageHost(Guid ProjectId, Guid? CompanyId, string Url, string? AgentId,
    string? Machine, string? WorkerVersion)
{
    internal const string Local = "local";
    internal static PreviewPackageHost Parse(string json) =>
        JsonSerializer.Deserialize<PreviewPackageHost>(json) ?? throw new PdmConflictException("发布包转图归属记录无效，请核对转图记录。");

    internal void Check(PreviewPackageHost next)
    {
        if (ProjectId != next.ProjectId || CompanyId != next.CompanyId ||
            (string.IsNullOrEmpty(AgentId) && !string.Equals(Url, next.Url, StringComparison.OrdinalIgnoreCase)) ||
            (!string.IsNullOrEmpty(AgentId) && !string.Equals(AgentId, next.AgentId, StringComparison.OrdinalIgnoreCase)) ||
            (string.IsNullOrEmpty(AgentId) && !string.IsNullOrEmpty(Machine) && !string.Equals(Machine, next.Machine, StringComparison.OrdinalIgnoreCase)))
            throw new PreviewServerUnavailableException("发布包已绑定其他转图主机或主机身份已变化，等待原机恢复，请核对登记信息。");
        if (Version.TryParse(WorkerVersion, out var prior) && Version.TryParse(next.WorkerVersion, out var current) && prior.Major != current.Major)
            throw new PdmConflictException("发布包原转换程序与当前主版本不兼容，请核对后再补转。");
    }
}

public sealed partial class MySqlPdmRepository
{
    internal async Task<PreviewPackageHost?> PreviewHostAsync(Guid id, PreviewPackageHost? proposal, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct);
        if (proposal != null)
            await connection.ExecuteAsync(new CommandDefinition("""
                INSERT INTO preview_package_host(package_id,binding_json) VALUES (@id,@body)
                ON DUPLICATE KEY UPDATE package_id=package_id
                """, new { id, body = JsonSerializer.Serialize(proposal) }, cancellationToken: ct));
        var json = await connection.QuerySingleOrDefaultAsync<string>(new CommandDefinition(
            "SELECT binding_json FROM preview_package_host WHERE package_id=@id", new { id }, cancellationToken: ct));
        return json is null ? null : PreviewPackageHost.Parse(json);
    }
}

public sealed partial class SolidWorksServerPreviewConverter
{
    private async Task<PreviewPackageHost?> HostAsync(Project project, Guid package, PreviewPackageHost? proposal, CancellationToken ct)
    {
        PreviewPackageHost? owner;
        if (repository is MySqlPdmRepository db) owner = await db.PreviewHostAsync(package, proposal, ct);
        else
        {
            // 文件仓储和测试环境也按包独占创建，不将归属写入会被清理的临时目录。
            var folder = Path.Combine(StorageLocationPolicy.Normalize(project.VaultLocation), ".preview-bindings");
            var path = Path.Combine(folder, $"{package:N}.json");
            if (proposal != null)
            {
                Directory.CreateDirectory(folder);
                var temp = path + "." + Guid.NewGuid().ToString("N");
                try
                {
                    await File.WriteAllTextAsync(temp, JsonSerializer.Serialize(proposal), ct);
                    try { File.Move(temp, path); }
                    catch (IOException) when (File.Exists(path)) { }
                }
                finally { File.Delete(temp); }
            }
            owner = File.Exists(path) ? PreviewPackageHost.Parse(await File.ReadAllTextAsync(path, ct)) : null;
        }
        if (owner != null && (owner.ProjectId != project.Id || owner.CompanyId != project.OrganizationId))
            throw new PdmConflictException("发布包所属项目或公司已变化，请核对原转图记录。");
        if (proposal != null)
        {
            if (owner is null) throw new PdmConflictException("未能确认发布包转图归属，已暂停派发。");
            owner.Check(proposal);
        }
        return owner;
    }

    private async Task<PreviewConversionSettings> LimitToOwnerAsync(Project project, Guid package,
        PreviewConversionSettings conversion, CancellationToken ct)
    {
        var owner = await HostAsync(project, package, null, ct);
        if (owner == null)
        {
            // 老版本只记主机名。无法唯一核实时不自动猜测，也不改写历史。
            var names = PreviewDispatchHistory.Read(storage.ConversionWorkRoot, package)
                .Select(row => row.Server).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if (names.Length == 0) return conversion;
            var legacy = conversion.GetConfiguredServers().Where(s => names.Contains(s.Name, StringComparer.OrdinalIgnoreCase)).ToArray();
            if (names.Length != 1 || legacy.Length != 1 || conversion.Mode != PreviewConversionMode.Remote)
                throw new PreviewServerUnavailableException("历史派单无法唯一确认原转图主机，请核对历史记录及主机配置。");
            return conversion with { Servers = legacy };
        }
        if (owner.Url == PreviewPackageHost.Local && conversion.Mode == PreviewConversionMode.Local) return conversion;
        var servers = conversion.GetConfiguredServers();
        // 已核验的永久主机标识优先。旧记录只有原地址时不推测迁移关系。
        var matches = servers.Where(s => !string.IsNullOrEmpty(owner.AgentId) &&
            string.Equals(s.AgentId, owner.AgentId, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (matches.Length == 0)
            matches = servers.Where(s => (s.AgentId == null || owner.AgentId == null) &&
                PdmWorkflowService.PreviewServerAddressMatches(s.AgentUrl, owner.Url)).ToArray();
        if (conversion.Mode != PreviewConversionMode.Remote || matches.Length != 1)
            throw new PreviewServerUnavailableException("发布包原转图主机未启用或不适用于当前公司，等待恢复后自动重试。");
        return conversion with { Servers = matches };
    }
}
