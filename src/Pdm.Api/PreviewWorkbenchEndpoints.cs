using System.Text.Json;
using Microsoft.Extensions.Options;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;
using Upton.Pdm.Infrastructure;
using Upton.Pdm.Protocol;

namespace Upton.Pdm.Api;

internal static class PreviewWorkbenchEndpoints
{
    internal static void MapPreviewWorkbench(this WebApplication app)
    {
        var group = app.MapGroup("/api/preview-workbench").RequireAuthorization();
        group.MapGet("", async (HttpContext context, IPdmRepository repository, IHttpClientFactory clients, CancellationToken ct) =>
        {
            var (actor, role) = PdmEndpointExtensions.CurrentUser(context.User);
            var projects = (await repository.ListProjectNavigationForUserAsync(actor, role, ct)).Where(p => p.CanReadContent).ToDictionary(p => p.Id);
            var headers = await repository.ListPreviewPackageHeadersAsync(projects.Keys.ToArray(), ct);
            var conversion = (await repository.GetSystemSettingsAsync(ct)).PreviewConversion;
            var configured = conversion.GetConfiguredServers();
            context.Response.Headers.CacheControl = "no-store";
            var canManageServers = await repository.HasUserPermissionAsync(actor, role, PermissionCodes.StorageSettingsManage, ct);
            using var http = clients.CreateClient("preview-workbench");
            var servers = await Task.WhenAll(configured.Where(s => s.IsAvailableForCompany(TenantContext.CompanyId))
                .Select(s => ReadServerAsync(http, s, canManageServers, ct)));
            return Results.Ok(new { servers,
                canManageServers,
                canRetry = await repository.HasUserPermissionAsync(actor, role, PermissionCodes.ReleaseManage, ct),
                packages = headers.Select(p => new { p.Id, p.ProjectId, p.Number, p.State, p.PreviewState, p.DrawingCount, p.CreatedAt, projectCode = projects[p.ProjectId].Code }) });
        });
        group.MapGet("/{packageId:guid}/history", History);
        app.MapGet("/api/projects/{projectId:guid}/release-preview-items/{packageId:guid}/progress", History).RequireAuthorization();

        static async Task<IResult> History(Guid packageId, HttpContext context, IPdmRepository repository, PdmWorkflowService workflow, IOptions<PdmStorageOptions> storage, IHttpClientFactory clients, CancellationToken ct)
        {
            var (actor, role) = PdmEndpointExtensions.CurrentUser(context.User);
            var package = await repository.FindReleasePackageAsync(packageId, ct);
            if (package is null) return Results.NotFound();
            var details = context.Request.RouteValues.TryGetValue("projectId", out var rawProject);
            if (details && (!Guid.TryParse(rawProject?.ToString(), out var expected) || expected != package.ProjectId))
                return Results.NotFound();
            context.Response.Headers.CacheControl = "no-store";
            if (!await repository.HasProjectContentReadAccessAsync(package.ProjectId, actor, role, ct)) return Results.Forbid();
            var canRetry = await workflow.CanRetryVisiblePreviewItemsAsync(package, actor, role, ct);
            context.Response.Headers["X-UPLM-Preview-Retry"] = canRetry ? "1" : "0";
            var entries = PreviewDispatchHistory.Read(storage.Value.ConversionWorkRoot, packageId);
            var active = entries.FirstOrDefault();
            if (active?.Finished != null || active?.Started < DateTimeOffset.UtcNow.AddHours(-2) ||
                package.PreviewState != ReleasePreviewState.Running && package.State != ReleasePackageState.Publishing) active = null;
            if (active is not null)
            {
                var conversion = (await repository.GetSystemSettingsAsync(ct)).PreviewConversion;
                var matching = conversion.GetConfiguredServers().Where(s => !s.Disabled && s.Name == active.Server && s.IsAvailableForCompany(TenantContext.CompanyId)).Take(2).ToArray();
                var host = matching.Length == 1 ? matching[0] : null;
                if (host is not null && !string.IsNullOrWhiteSpace(host.AgentToken))
                {
                    try
                    {
                        using var client = clients.CreateClient("preview-workbench");
                        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        timeout.CancelAfter(TimeSpan.FromSeconds(3));
                        using var request = new HttpRequestMessage(HttpMethod.Get, host.AgentUrl.TrimEnd('/') + "/health");
                        PreviewAgentProtocol.AddToken(request, host.AgentToken);
                        request.Headers.Add("X-UPLM-Workbench","1");
                        using var response = await client.SendAsync(request,timeout.Token);
                        response.EnsureSuccessStatusCode();
                        using var data = JsonDocument.Parse(await response.Content.ReadAsStringAsync(timeout.Token));
                        if (data.RootElement.TryGetProperty("dispatchId",out var key) && key.GetString() == active.Id.ToString("N")
                            && data.RootElement.TryGetProperty("progressFiles",out var files) && files.ValueKind == JsonValueKind.Array)
                        {
                            var states = new Dictionary<Guid,string>();
                            var allowed = active.Documents.ToHashSet();
                            var timings = new Dictionary<Guid,long>();
                            foreach (var file in files.EnumerateArray())
                            {
                                if (!file.TryGetProperty("DocumentId",out var document) || !document.TryGetGuid(out var id) || !allowed.Contains(id)) continue;
                                if (file.TryGetProperty("Status",out var status) && status.GetString() is "待处理" or "成功" or "失败" or "处理中")
                                    states[id] = status.GetString()!;
                                if (file.TryGetProperty("DurationMs", out var ms) && ms.ValueKind == JsonValueKind.Number &&
                                    ms.TryGetInt64(out var duration) && duration is >= 0 and <= 86400000) timings[id] = duration;
                            }
                            var stage = data.RootElement.TryGetProperty("conversionStage",out var step) &&
                                step.GetString()?.StartsWith("启动或连接",StringComparison.Ordinal) == true ? "启动中" :
                                states.Count > 0 && states.Values.All(s => s is "成功" or "失败") ? "等待回传" : "转换中";
                            entries = entries.Select(e => e.Id == active.Id ? e with { Progress = states, Stage = stage, DurationMs = timings } : e).ToArray();
                        }
                    }
                    catch (Exception e) when (!ct.IsCancellationRequested && e is HttpRequestException or OperationCanceledException or JsonException or InvalidOperationException) { }
                }
            }
            entries = entries.Select(e => e with {
                Server = HostLabel(e.Server),
                Message = SafeReason(e.Message) ?? "请核对派单记录",
                Errors = e.Errors?.ToDictionary(pair => pair.Key, pair => SafeReason(pair.Value) ?? "该图纸转换异常，请核对图档和主机记录。")
            }).ToArray();
            var first = package.ApprovalTasks.MinBy(task => task.StepOrder);
            var submitter = first?.DecisionBy ?? first?.Assignee;
            var person = string.IsNullOrWhiteSpace(submitter) ? null : await repository.FindUserAsync(submitter, ct);
            var submitterName = string.IsNullOrWhiteSpace(person?.DisplayName) || person.DisplayName == person.Username
                ? "姓名待补充" : person.DisplayName;
            if (!details)
            {
                if (entries.Count != 0) entries = [entries[0] with { SubmitterName = submitterName }, ..entries.Skip(1)];
                return Results.Ok(entries);
            }
            return Results.Ok(new
            {
                package.Id, package.Number, package.ProjectId, submitterName, previewState = package.PreviewState.ToString(), package.PreviewUpdatedAt,
                package.PreviewAttempts, package.PublishedAt, canRetry,
                canExport = await AuthorizationPolicy.CanAsync(repository, package.ProjectId, actor, ProjectCenterPermissions.Export, ct),
                maxAttempts = ReleasePreviewService.MaxAttempts,
                nextAttempt = ReleasePreviewService.NextPreviewAttempt(package),
                waitingSince = ReleasePreviewService.ObservedWait(package), reason = SafeReason(package.PreviewError), entries
            });
        }
    }

    internal static string HostLabel(string value) =>
        Uri.TryCreate(value, UriKind.Absolute, out _) || value.Contains('\\') ? "已登记转图主机" : value;

    internal static string? SafeReason(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        if (!value.Any(c => c is >= '\u4e00' and <= '\u9fff') || value.Contains("Exception") ||
            value.Contains("://") || value.Contains('\\') || value.Contains("token",StringComparison.OrdinalIgnoreCase))
            return "请检查图档、主机连接及转换日志。";
        return value.Length > 320 ? value[..320] + "…" : value;
    }

    internal sealed record HostStatus(string Name, string State, string? Key, PreviewHostMetrics? Monitor);
    private static readonly SemaphoreSlim MonitorSlots = new(8);

    internal static async Task<HostStatus> ReadServerAsync(HttpClient http, PreviewAgentServer server, bool manage, CancellationToken ct)
    {
        var name = HostLabel(server.Name);
        string state;
        PreviewHostMetrics? monitor = null;
        var key = manage ? Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes($"{TenantContext.CompanyId}|{server.AgentId ?? server.AgentUrl}"))) : null;
        if (server.Disabled) return new(name, "已停用", key, null);
        var acquired = false;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(3));
            using var request = new HttpRequestMessage(HttpMethod.Get, server.AgentUrl.TrimEnd('/') + "/health");
            var nonce = $"{DateTimeOffset.UtcNow.ToUnixTimeSeconds()}.{Guid.NewGuid():N}";
            var signed = manage && !string.IsNullOrWhiteSpace(server.AgentToken) && !string.IsNullOrWhiteSpace(server.AgentId);
            if (signed)
            {
                request.Headers.Add(PlmHttpContract.MonitorNonce, nonce);
                request.Headers.Add(PlmHttpContract.MonitorAuth, PlmHttpContract.MonitorSignature(server.AgentToken, server.AgentId!, nonce));
            }
            await MonitorSlots.WaitAsync(timeout.Token);
            acquired = true;
            using var response = await http.SendAsync(request, timeout.Token);
            response.EnsureSuccessStatusCode();
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(timeout.Token));
            var data = json.RootElement;
            bool Flag(string key, bool fallback = false) => data.TryGetProperty(key, out var value) ? value.ValueKind == JsonValueKind.True : fallback;
            if (signed && data.TryGetProperty("monitor", out var body) && body.ValueKind == JsonValueKind.String &&
                body.GetString() is { Length: <= 2048 } payload && data.TryGetProperty("monitorSignature", out var signature) &&
                signature.ValueKind == JsonValueKind.String &&
                signature.GetString() == PlmHttpContract.MonitorSignature(server.AgentToken, server.AgentId!, nonce, payload))
            {
                try { monitor = JsonSerializer.Deserialize<PreviewHostMetrics>(payload); }
                catch (JsonException) { /* 统计格式不兼容时仍显示基本状态。 */ }
            }
            state = !data.TryGetProperty("workerExists", out _) ? "响应异常" :
                Flag("processing") ? "处理中" : Flag("updating") ? "更新中" :
                PreviewAgentPool.IsCooling(server.AgentUrl) ? "故障隔离" : !Flag("workerExists") ? "缺少转换程序" :
                !Flag("accepting", true) ? "暂停接单" : Flag("busy") ? "处理中" : "空闲";
        }
        catch (Exception e) when (!ct.IsCancellationRequested && e is HttpRequestException or OperationCanceledException or JsonException or InvalidOperationException)
        { state = acquired ? "离线" : "等待检测"; }
        finally { if (acquired) MonitorSlots.Release(); }
        return new(name, state, key, monitor);
    }
}
