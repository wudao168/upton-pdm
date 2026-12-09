using System.Globalization;
using System.Text;
using System.Text.Json;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Api;

public sealed partial class DingTalkConfigurationService
{
    private const string BindProjectCommand = "绑定项目";
    private const string RobotMention = "@UPLM";
    private const int MaximumGroupCommandLength = 1024;

    private static string CallbackText(JsonElement value, string key) => value.ValueKind == JsonValueKind.Object
        && value.TryGetProperty(key, out var item) && item.ValueKind == JsonValueKind.String ? item.GetString() ?? "" : "";

    private static string? GroupCallbackFailure(JsonElement message, string corpId, string robotCode)
    {
        if (message.ValueKind != JsonValueKind.Object || !message.TryGetProperty("conversationType", out var type)) return "缺少群聊类型";
        var isGroup = type.ValueKind == JsonValueKind.Number ? type.TryGetInt32(out var number) && number == 2
            : type.ValueKind == JsonValueKind.String && type.ValueEquals("2");
        if (!isGroup) return "群聊类型不匹配";
        if (CallbackText(message, "chatbotCorpId") != corpId) return "企业标识不匹配";
        if (CallbackText(message, "robotCode") != robotCode) return "机器人标识不匹配";
        return null;
    }

    private static string ReadGroupCommand(JsonElement message)
    {
        if (message.ValueKind != JsonValueKind.Object) return "";
        if (message.TryGetProperty("msgtype", out var messageType) && messageType.ValueKind != JsonValueKind.String) return "";
        var type = CallbackText(message, "msgtype");
        string content;
        if ((type is "" or "text") && message.TryGetProperty("text", out var text))
            content = CallbackText(text, "content");
        else if (type == "richText" && message.TryGetProperty("content", out var body) && body.ValueKind == JsonValueKind.Object
            && body.TryGetProperty("richText", out var segments) && segments.ValueKind == JsonValueKind.Array)
        {
            var buffer = new StringBuilder();
            foreach (var segment in segments.EnumerateArray())
            {
                if (segment.ValueKind != JsonValueKind.Object || segment.EnumerateObject().Any(property => property.Name is not ("text" or "type"))
                    || (segment.TryGetProperty("type", out var segmentType) && (segmentType.ValueKind != JsonValueKind.String || !segmentType.ValueEquals("text")))
                    || !segment.TryGetProperty("text", out var value)
                    || value.ValueKind != JsonValueKind.String) return "";
                var fragment = value.GetString()!;
                if (fragment.Length > MaximumGroupCommandLength - buffer.Length) return "";
                buffer.Append(fragment);
            }
            content = buffer.ToString();
        }
        else return "";

        var start = SkipCommandSeparators(content, 0);
        if (content.AsSpan(start).StartsWith(RobotMention, StringComparison.Ordinal)
            && start + RobotMention.Length < content.Length && IsCommandSeparator(content[start + RobotMention.Length]))
            start = SkipCommandSeparators(content, start + RobotMention.Length);
        return content[start..].TrimEnd();
    }

    private static bool IsCommandSeparator(char value) => char.IsWhiteSpace(value) || value == '\uFFFC'
        || char.GetUnicodeCategory(value) == UnicodeCategory.Format;

    private static int SkipCommandSeparators(string content, int index)
    {
        while (index < content.Length && IsCommandSeparator(content[index])) index++;
        return index;
    }

    private void LogBindingCallbackOutcome(Guid companyId, string outcome) =>
        logger.LogInformation("钉钉项目绑定回调：公司 {CompanyId}，处理结果 {Outcome}。", companyId, outcome);

    private static string BindingCommand(DingTalkProjectBindingTicket ticket) => $"{BindProjectCommand} {ticket.ProjectCode} {ticket.Code}";

    private static bool BindingCommandEnabled(DingTalkOplOptions value, Guid companyId) =>
        value.CompanyId == companyId && value.Enabled && !string.IsNullOrWhiteSpace(value.AppKey)
        && !string.IsNullOrWhiteSpace(value.AppSecret) && !string.IsNullOrWhiteSpace(value.RobotCode);

    private static bool CanBindProject(Project root, Guid companyId) =>
        root.OrganizationId == companyId && root.ParentProjectId is null && root.IsActive;

    private static Guid? BoundGroup(DingTalkOplOptions value, Guid rootId) =>
        value.Bindings.TryGetValue(rootId, out var id) && value.Groups.TryGetValue(id, out var group) && !string.IsNullOrWhiteSpace(group.OpenConversationId)
            ? id : null;

    private static bool HasBoundGroup(DingTalkOplOptions value, Guid rootId) => BoundGroup(value, rootId) is not null
        || value.Projects.TryGetValue(rootId, out var legacyGroup) && !string.IsNullOrWhiteSpace(legacyGroup.OpenConversationId);

    private async Task<DingTalkProjectBindingTicket?> ReadOrIssueBindingCommandAsync(DingTalkOplOptions value, Project root, bool canManage, CancellationToken ct)
    {
        var tenant = TenantContext.Current;
        if (!canManage || tenant is null || !BindingCommandEnabled(value, tenant.CompanyId) || !CanBindProject(root, tenant.CompanyId)
            || HasBoundGroup(value, root.Id)) return null;

        var ticket = bindingCodes.GetOrIssue(root.Id, root.Code, tenant, value.AppKey, value.RobotCode);
        if (ticket?.Issuer is not { } recordedIssuer) return null;
        if (recordedIssuer.UserId == tenant.UserId) return ticket;

        var issuer = await projects.FindUserAsync(recordedIssuer.Username, ct);
        if (issuer is { IsActive: true } && issuer.Id == recordedIssuer.UserId
            && await projects.HasProjectContentReadAccessAsync(root.Id, issuer.Username, issuer.Role, ct)
            && await AuthorizationPolicy.CanAsync(projects, root.Id, issuer.Username, AuthorizationActions.ProjectDingTalkBindingManage, ct)) return ticket;

        // 发起人调离或权限撤销时轮换该指令，避免重新授权已经发出的旧代码。
        return bindingCodes.GetOrIssue(root.Id, root.Code, tenant, value.AppKey, value.RobotCode, ticket.Code);
    }

    internal async Task EnsureProjectBindingCommandAsync(Guid projectId, CancellationToken ct, Project? createdProject = null)
    {
        if (TenantContext.CompanyId is not Guid companyId) return;
        try
        {
            var value = await LoadAsync(companyId, ct);
            if (!BindingCommandEnabled(value, companyId) || HasBoundGroup(value, projectId)) return;
            var root = createdProject ?? await projects.FindProjectAsync(projectId, ct);
            if (root is null || !CanBindProject(root, companyId)) return;
            // 建项只预分配指令。首次有权查看项目设置时签发，之前机器人不能消费。
            bindingCodes.Prepare(root.Id, root.Code, companyId, value.AppKey, value.RobotCode);
        }
        catch (Exception error) when (!ct.IsCancellationRequested)
        {
            // 建项已经提交。可选的钉钉配置故障不改变建项结果，下次查看项目设置时可补发。
            logger.LogWarning("项目已创建，自动准备钉钉绑定指令失败：项目 {ProjectId}，原因类型 {ErrorType}", projectId, error.GetType().Name);
        }
    }

    public async Task<object> CreateBindingCommandAsync(Guid projectId, string actor, UserRole role, CancellationToken ct)
    {
        var root = await RequireProjectBindingManageAsync(projectId, actor, role, ct);
        var value = await LoadAsync(TenantContext.CompanyId, ct);
        if (TenantContext.Current is not { } tenant || !BindingCommandEnabled(value, tenant.CompanyId) || !CanBindProject(root, tenant.CompanyId))
            throw new PdmRuleException("请先启用钉钉企业应用并配置机器人，再生成项目绑定指令。");
        var ticket = bindingCodes.Issue(root.Id, root.Code, tenant, value.AppKey, value.RobotCode);
        return new { command = BindingCommand(ticket), ticket.ExpiresAt };
    }
    public async Task<Guid?> BindProjectGroupAsync(Guid companyId, string expectedCorpId, string expectedAppKey, string expectedRobotCode, JsonElement message, CancellationToken ct)
    {
        var content = ReadGroupCommand(message);
        if (!content.StartsWith(BindProjectCommand, StringComparison.Ordinal)
            || content.Length > BindProjectCommand.Length && !IsCommandSeparator(content[BindProjectCommand.Length])) return null;
        if (GroupCallbackFailure(message, expectedCorpId, expectedRobotCode) is { } groupFailure)
        {
            LogBindingCallbackOutcome(companyId, groupFailure);
            return null;
        }
        if (content.Length > MaximumGroupCommandLength)
        {
            LogBindingCallbackOutcome(companyId, "指令格式错误");
            return null;
        }
        var parts = content.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 3 || parts[0] != BindProjectCommand)
        {
            LogBindingCallbackOutcome(companyId, "指令格式错误");
            return null;
        }
        var conversation = CallbackText(message, "conversationId");
        var name = CallbackText(message, "conversationTitle").Trim();
        if (string.IsNullOrWhiteSpace(conversation) || conversation.Length > 500 || name.Length is 0 or > 100)
        {
            LogBindingCallbackOutcome(companyId, "群信息缺失或格式错误");
            return null;
        }
        var ticket = bindingCodes.Take(companyId, parts[1], parts[2]);
        if (ticket?.Issuer is not { } issuer)
        {
            LogBindingCallbackOutcome(companyId, "未找到当前有效的绑定码");
            return null;
        }
        var previous = TenantContext.Current;
        TenantContext.Clear();
        try
        {
            var user = await projects.FindUserAsync(issuer.Username, ct);
            if (user is null || !user.IsActive || user.Id != issuer.UserId)
                throw new PdmRuleException("生成指令的账号已失效，请由具备绑定权限的人员重新生成。");
            var company = await companySessions.ResolveAsync(user, ticket.CompanyId.ToString(), ct);
            TenantContext.Set(new CurrentTenant(user.Id, company.ActiveCompanyId, company.PrimaryCompanyId, user.Username,
                user.EffectiveRoleCode, company.CrossCompanyView, new HashSet<string>(), user.EffectiveRoleCodes));
            for (var attempt = 0; attempt < 3; attempt++)
            {
                var root = await RequireProjectBindingManageAsync(ticket.ProjectId, user.Username, user.Role, ct);
                if (root.Id != ticket.ProjectId || !root.IsActive || !string.Equals(root.Code, ticket.ProjectCode, StringComparison.OrdinalIgnoreCase))
                    throw new PdmRuleException("项目已停用或归属已变更，不能绑定钉钉群。");
                var value = await LoadAsync(companyId, ct);
                if (!value.Enabled || value.CorpId != expectedCorpId || value.AppKey != expectedAppKey || value.RobotCode != expectedRobotCode || ticket.AppKey != expectedAppKey || ticket.RobotCode != expectedRobotCode)
                    throw new PdmRuleException("企业应用配置已变更，请重新生成项目绑定指令。");
                var existing = value.Bindings.GetValueOrDefault(ticket.ProjectId);
                if (existing != Guid.Empty && value.Groups.TryGetValue(existing, out var current) && !string.IsNullOrWhiteSpace(current.OpenConversationId) && current.OpenConversationId != conversation
                    || value.Projects.TryGetValue(ticket.ProjectId, out var legacyGroup) && !string.IsNullOrWhiteSpace(legacyGroup.OpenConversationId) && legacyGroup.OpenConversationId != conversation)
                    throw new PdmRuleException("当前项目已绑定其他群，请先在项目设置中解除原绑定，再生成新指令。");
                var found = value.Groups.FirstOrDefault(group => group.Value.OpenConversationId == conversation);
                var groupId = existing != Guid.Empty && value.Groups.GetValueOrDefault(existing)?.OpenConversationId == conversation ? existing : found.Value is null ? Guid.NewGuid() : found.Key;
                value.Groups[groupId] = new() { Name = name, OpenConversationId = conversation };
                var active = await ActiveRootIdsAsync(value, ct);
                if (BoundProjectIds(value, groupId).Any(id => id != ticket.ProjectId && active.Contains(id))) throw new PdmRuleException("该钉钉群已绑定其他主项目，请先解除原绑定。");
                value.Bindings[ticket.ProjectId] = groupId; value.Projects.Remove(ticket.ProjectId);
                try
                {
                    await PersistAsync(value, value.RowVersion, user.Username, "project.dingtalk.bind.command", ct);
                    bindingCodes.Complete(ticket, $"已将项目 {root.Code} 直接绑定到钉钉群“{name}”。");
                    LogBindingCallbackOutcome(companyId, "绑定完成");
                    return groupId;
                }
                catch (PdmConflictException) when (attempt < 2) { }
            }
            return null;
        }
        catch (Exception error) when (error is PdmRuleException or PdmNotFoundException or UnauthorizedAccessException)
        {
            bindingCodes.Complete(ticket, error.Message);
            LogBindingCallbackOutcome(companyId, "业务校验未通过");
            return null;
        }
        catch { bindingCodes.Retry(ticket); throw; }
        finally { if (previous is null) TenantContext.Clear(); else TenantContext.Set(previous); }
    }
}
