using System.Collections.Concurrent;
using System.Security.Cryptography;
using Upton.Pdm.Application;

namespace Upton.Pdm.Api;

public sealed record DingTalkProjectBindingIssuer(Guid UserId, string Username);
public sealed record DingTalkProjectBindingTicket(string Code, Guid ProjectId, string ProjectCode, Guid CompanyId, DingTalkProjectBindingIssuer? Issuer,
    string AppKey, string RobotCode, DateTimeOffset ExpiresAt);

// 短时绑定授权按公司和主项目保留。读取复用当前指令，消费期间不会另发指令。
public sealed class DingTalkProjectBindingCodes(TimeProvider clock)
{
    private sealed record PendingCommand(DingTalkProjectBindingTicket Ticket, bool Claimed = false);
    private static readonly TimeSpan TicketLifetime = TimeSpan.FromMinutes(15);
    private const string IssuedMessage = "已生成本项目专用绑定指令，请在目标钉钉群内 @UPLM 发送，收到后将直接绑定。";
    private readonly object commandLock = new();
    private readonly Dictionary<(Guid Company, Guid Project), PendingCommand> pending = new();
    private readonly Dictionary<string, (Guid Company, Guid Project)> projectsByCode = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<(Guid Company, Guid Project), string> messages = new();
    private DateTimeOffset nextCleanup;

    public DingTalkProjectBindingTicket Issue(Guid projectId, string projectCode, CurrentTenant tenant, string appKey, string robotCode)
        => FindOrIssue(projectId, projectCode, tenant.CompanyId, appKey, robotCode, new(tenant.UserId, tenant.Username), true, null)
            ?? throw new PdmConflictException("正在处理当前项目的绑定指令，请稍后刷新。");

    public DingTalkProjectBindingTicket? Prepare(Guid projectId, string projectCode, Guid companyId, string appKey, string robotCode)
        => FindOrIssue(projectId, projectCode, companyId, appKey, robotCode, null, false, null);

    public DingTalkProjectBindingTicket? GetOrIssue(Guid projectId, string projectCode, CurrentTenant tenant, string appKey, string robotCode,
        string? replacedCode = null) => FindOrIssue(projectId, projectCode, tenant.CompanyId, appKey, robotCode,
            new(tenant.UserId, tenant.Username), false, replacedCode);

    private DingTalkProjectBindingTicket? FindOrIssue(Guid projectId, string projectCode, Guid companyId, string appKey, string robotCode,
        DingTalkProjectBindingIssuer? issuer, bool replace, string? replacedCode)
    {
        lock (commandLock)
        {
            var key = (companyId, projectId);
            var now = clock.GetUtcNow();
            if (pending.TryGetValue(key, out var current))
            {
                if (current.Claimed) return null;
                var ticket = current.Ticket;
                if (!replace && ticket.ExpiresAt > now && ticket.Code != replacedCode && ticket.ProjectCode == projectCode
                    && ticket.AppKey == appKey && ticket.RobotCode == robotCode)
                {
                    if (issuer is not null && ticket.Issuer is null)
                    {
                        ticket = ticket with { Issuer = issuer, ExpiresAt = now + TicketLifetime };
                        pending[key] = current with { Ticket = ticket };
                        messages.TryAdd(key, IssuedMessage);
                    }
                    return ticket;
                }
                RemoveCommand(key);
            }
            if (now >= nextCleanup)
            {
                foreach (var expired in pending.Where(item => !item.Value.Claimed && item.Value.Ticket.ExpiresAt <= now).Select(item => item.Key).ToArray())
                    RemoveCommand(expired);
                nextCleanup = now + TicketLifetime;
            }
            string code;
            do { code = Convert.ToHexString(RandomNumberGenerator.GetBytes(8)); } while (projectsByCode.ContainsKey(code));
            var issued = new DingTalkProjectBindingTicket(code, projectId, projectCode, companyId, issuer,
                appKey, robotCode, now + TicketLifetime);
            pending[key] = new(issued);
            projectsByCode.Add(issued.Code, key);
            if (replace) messages[key] = IssuedMessage;
            else if (issuer is not null) messages.TryAdd(key, IssuedMessage);
            return issued;
        }
    }

    public DingTalkProjectBindingTicket? Take(Guid companyId, string projectCode, string code)
    {
        lock (commandLock)
        {
            if (!projectsByCode.TryGetValue(code, out var key) || key.Company != companyId || !pending.TryGetValue(key, out var current)
                || current.Claimed || current.Ticket.Issuer is null
                || !string.Equals(current.Ticket.ProjectCode, projectCode, StringComparison.OrdinalIgnoreCase)) return null;
            var ticket = current.Ticket;
            if (ticket.ExpiresAt <= clock.GetUtcNow())
            {
                RemoveCommand(key);
                messages[key] = "绑定指令已过期，请刷新项目设置后复制新指令。";
                return null;
            }
            pending[key] = current with { Claimed = true };
            return ticket;
        }
    }

    public void Retry(DingTalkProjectBindingTicket ticket)
    {
        lock (commandLock)
        {
            var key = (ticket.CompanyId, ticket.ProjectId);
            if (pending.TryGetValue(key, out var current) && current.Ticket.Code == ticket.Code)
            {
                if (ticket.ExpiresAt <= clock.GetUtcNow()) RemoveCommand(key);
                else pending[key] = current with { Claimed = false };
            }
        }
    }

    public void Complete(DingTalkProjectBindingTicket ticket, string message)
    {
        lock (commandLock)
        {
            var key = (ticket.CompanyId, ticket.ProjectId);
            if (pending.TryGetValue(key, out var current) && current.Ticket.Code == ticket.Code)
            {
                RemoveCommand(key);
                messages[key] = message;
            }
        }
    }

    public void Cancel(Guid companyId, Guid projectId)
    {
        lock (commandLock)
        {
            RemoveCommand((companyId, projectId));
            messages.TryRemove((companyId, projectId), out _);
        }
    }

    private void RemoveCommand((Guid Company, Guid Project) key)
    {
        if (pending.Remove(key, out var removed)) projectsByCode.Remove(removed.Ticket.Code);
    }

    public string? Message(Guid companyId, Guid projectId) => messages.GetValueOrDefault((companyId, projectId));
}
