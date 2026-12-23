using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Upton.Pdm.Application;

namespace Upton.Pdm.Api;

public sealed class DingTalkOplOptions
{
    public bool Enabled { get; set; }
    public string CorpId { get; set; } = "";
    public string AppKey { get; set; } = "";
    public string AppSecret { get; set; } = "";
    public string RobotCode { get; set; } = "";
    public Guid CompanyId { get; set; }
    public string PublicUrl { get; set; } = "";
    public string NotificationTemplate { get; set; } = DingTalkOplMessageTemplate.Default;
    public Dictionary<string, string> Users { get; set; } = [];
    public List<DingTalkEmployeeBinding> EmployeeBindings { get; set; } = [];
    public Dictionary<Guid, DingTalkOplGroup> Projects { get; set; } = [];
    public Dictionary<Guid, DingTalkOplGroup> Groups { get; set; } = [];
    public Dictionary<Guid, Guid> Bindings { get; set; } = [];
    public long RowVersion { get; set; }
}
public sealed class DingTalkOplGroup
{
    public string Name { get; set; } = "";
    public string AccessToken { get; set; } = "";
    public string SigningSecret { get; set; } = "";
    public string OpenConversationId { get; set; } = "";
}
public sealed record DingTalkLoginInput(Guid? ProjectId, string Code, Guid? CompanyId = null, Guid? GroupId = null);
public sealed record DingTalkNotificationResult(bool Sent, string Message);
public sealed record DingTalkVisitor(string UserId, string Name);

// 请求地址固定为钉钉官方域名；配置与响应中均不向浏览器暴露应用密钥或机器人密钥。
public sealed partial class DingTalkOplIntegration(HttpClient http, IOptions<DingTalkOplOptions> options, TimeProvider clock, DingTalkConfigurationService? configuration = null, IPdmRepository? projects = null, ILogger<DingTalkOplIntegration>? logger = null, IProjectOplStorage? storage = null, ProjectWorkGate? workGate = null)
{
    private DingTalkOplOptions? loaded;
    public DingTalkOplOptions Settings => loaded ?? options.Value;
    public async Task LoadAsync(Guid? companyId, CancellationToken ct)
    { if (configuration is not null) loaded = await configuration.LoadAsync(companyId, ct); }
    public bool ApplicationEnabled => Settings.Enabled && Settings.CompanyId != Guid.Empty
        && !string.IsNullOrWhiteSpace(Settings.CorpId) && !string.IsNullOrWhiteSpace(Settings.AppKey)
        && !string.IsNullOrWhiteSpace(Settings.AppSecret);
    private DingTalkOplGroup? Group(Guid projectId) => Settings.Bindings.TryGetValue(projectId, out var id)
        ? Settings.Groups.GetValueOrDefault(id) : Settings.Projects.GetValueOrDefault(projectId);
    public bool IsBoundToGroup(Guid projectId, Guid groupId) => Settings.Groups.TryGetValue(groupId, out var group)
        && !string.IsNullOrWhiteSpace(group.OpenConversationId) && Group(projectId)?.OpenConversationId == group.OpenConversationId;
    public bool SubmissionEnabled(Guid projectId) => ApplicationEnabled && Group(projectId) is not null;
    private bool ApplicationRobotEnabled(DingTalkOplGroup group) => ApplicationEnabled && !string.IsNullOrWhiteSpace(Settings.RobotCode) && !string.IsNullOrWhiteSpace(group.OpenConversationId);
    public bool NotificationEnabled(Guid projectId) => Settings.Enabled && Group(projectId) is { } group
        && ApplicationRobotEnabled(group)
        && Uri.TryCreate(Settings.PublicUrl, UriKind.Absolute, out var url) && url.Scheme is "http" or "https";
    public async Task<DingTalkVisitor> ResolveVisitorAsync(Guid? projectId, string code, CancellationToken ct)
    {
        if (!ApplicationEnabled || projectId is Guid id && !SubmissionEnabled(id)) throw new PdmRuleException("钉钉提交尚未配置，请联系管理员完成应用与项目绑定。");
        if (string.IsNullOrWhiteSpace(code) || code.Length > 512) throw new PdmRuleException("钉钉授权码无效，请重新打开群内入口。");
        const string tokenStep = "获取应用凭证";
        var step = tokenStep;
        try
        {
            using var tokenResponse = await http.PostAsJsonAsync("https://api.dingtalk.com/v1.0/oauth2/accessToken", new { appKey = Settings.AppKey, appSecret = Settings.AppSecret }, ct);
            tokenResponse.EnsureSuccessStatusCode();
            using var token = JsonDocument.Parse(await tokenResponse.Content.ReadAsStringAsync(ct));
            var accessToken = token.RootElement.GetProperty("accessToken").GetString();
            if (string.IsNullOrWhiteSpace(accessToken)) throw new JsonException();

            step = "验证免登授权码";
            using var userResponse = await http.PostAsJsonAsync("https://oapi.dingtalk.com/topapi/v2/user/getuserinfo?access_token=" + Uri.EscapeDataString(accessToken), new { code }, ct);
            userResponse.EnsureSuccessStatusCode();
            using var user = JsonDocument.Parse(await userResponse.Content.ReadAsStringAsync(ct));
            var userError = user.RootElement.GetProperty("errcode").GetInt32();
            if (userError != 0) throw IdentityRejected(step, userError, "钉钉授权已失效，请重新打开入口。");
            var identity = user.RootElement.GetProperty("result");
            var userId = identity.GetProperty("userid").GetString();
            var name = identity.TryGetProperty("name", out var nameValue) ? nameValue.GetString() : null;
            if (string.IsNullOrWhiteSpace(userId)) throw new PdmRuleException("未能识别钉钉账户，请重新打开群入口。");
            if (string.IsNullOrWhiteSpace(name))
            {
                step = "读取钉钉姓名";
                using var detailResponse = await http.PostAsJsonAsync("https://oapi.dingtalk.com/topapi/v2/user/get?access_token=" + Uri.EscapeDataString(accessToken), new { userid = userId }, ct);
                detailResponse.EnsureSuccessStatusCode();
                using var detail = JsonDocument.Parse(await detailResponse.Content.ReadAsStringAsync(ct));
                var detailError = detail.RootElement.GetProperty("errcode").GetInt32();
                if (detailError != 0) throw IdentityRejected(step, detailError, "未能读取钉钉姓名，请联系管理员检查应用的成员信息读取权限。");
                name = detail.RootElement.GetProperty("result").GetProperty("name").GetString();
            }
            if (string.IsNullOrWhiteSpace(name) || name.Length > 200) throw new PdmRuleException("未能读取有效钉钉姓名，请重新打开群入口。");
            return new(userId, name.Trim());
        }
        catch (HttpRequestException error)
        {
            logger?.LogWarning("钉钉身份验证失败，公司 {CompanyId}，步骤 {Step}，HTTP 状态 {StatusCode}，原因 {RequestError}。",
                Settings.CompanyId, step, (int?)error.StatusCode, error.HttpRequestError);
            var message = error.StatusCode switch
            {
                null => "UPLM 服务器无法连接钉钉，请联系管理员检查服务器的网络、代理和 HTTPS 出站设置。",
                HttpStatusCode.BadRequest when step == tokenStep => "钉钉应用凭证校验失败，请联系管理员核对 AppKey 和 AppSecret。",
                HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => "钉钉拒绝了身份验证请求，请联系管理员核对应用凭证、接口权限和服务器出口 IP 白名单。",
                _ => "钉钉身份接口暂时不可用，请稍后重试。"
            };
            throw new PdmRuleException(message);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            logger?.LogWarning("钉钉身份验证超时，公司 {CompanyId}，步骤 {Step}。", Settings.CompanyId, step);
            throw new PdmRuleException("UPLM 服务器连接钉钉超时，请稍后重试或联系管理员检查服务器网络。");
        }
        catch (Exception error) when (error is not PdmRuleException
            && error is (JsonException or KeyNotFoundException or InvalidOperationException or FormatException))
        {
            logger?.LogWarning("钉钉身份接口响应异常，公司 {CompanyId}，步骤 {Step}，原因类型 {ErrorType}。",
                Settings.CompanyId, step, error.GetType().Name);
            throw new PdmRuleException($"钉钉在「{step}」时返回异常，请联系管理员检查应用配置。");
        }
    }

    private PdmRuleException IdentityRejected(string step, int errorCode, string message)
    {
        logger?.LogWarning("钉钉拒绝了身份验证，公司 {CompanyId}，步骤 {Step}，错误码 {ErrorCode}。",
            Settings.CompanyId, step, errorCode);
        return new(errorCode == 60020
            ? "钉钉拒绝了服务器出口 IP，请联系管理员检查应用的服务器出口 IP 白名单。"
            : message);
    }
}
