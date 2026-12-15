using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Mvc;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;
using Upton.Pdm.Infrastructure;
using Upton.Pdm.Protocol;

namespace Upton.Pdm.Api;

// 待审记录只在内存中短暂保留。主机定期续报，API 重启后自动重建，永不作为调度输入。
internal sealed class PreviewEnrollment : IDisposable
{
    internal sealed record Request(string AgentId, string Name, string AgentUrl, int TimeoutMinutes,
        string? Company, string Attempt, string Proof, string? Envelope);
    private sealed record Pending(Guid Id, Guid Company, Request Data, string Token, DateTimeOffset Created)
    {
        public DateTimeOffset Seen { get; set; } = Created;
        public bool Rejected { get; set; }
        public bool Deciding { get; set; }
    }

    private readonly RSA rsa = RSA.Create(3072);
    private readonly Dictionary<Guid, Pending> items = new();
    private readonly SemaphoreSlim probes = new(8);
    private readonly SemaphoreSlim lookup = new(1);
    private DateTimeOffset directoryUntil;
    private Guid? singleCompany;

    public void Dispose() { rsa.Dispose(); probes.Dispose(); lookup.Dispose(); }

    private void Expire()
    {
        var cutoff = DateTimeOffset.UtcNow.AddMinutes(-10);
        foreach (var item in items.Values.Where(p => !p.Deciding && p.Seen < cutoff).ToArray()) items.Remove(item.Id);
    }

    private async Task<Guid?> DefaultCompany(IPdmRepository repository, CancellationToken ct)
    {
        await lookup.WaitAsync(ct);
        try
        {
            if (directoryUntil <= DateTimeOffset.UtcNow)
            {
                var ids = (await repository.GetOrganizationDirectoryAsync(ct)).Organizations.Where(o => o.IsActive).Select(o => o.Id).Take(2).ToArray();
                singleCompany = ids.Length == 1 ? ids[0] : null;
                directoryUntil = DateTimeOffset.UtcNow.AddMinutes(1);
            }
            return singleCompany;
        }
        finally { lookup.Release(); }
    }

    internal object List(Guid company)
    {
        lock (items)
        {
            Expire();
            return new { company, requests = items.Values.Where(p => !p.Rejected && p.Company == company)
                .Select(p => new { p.Id, p.Data.Name, p.Data.AgentId, p.Data.AgentUrl, p.Data.TimeoutMinutes, p.Created, p.Seen }).ToArray() };
        }
    }

    internal async Task<IResult> Decide(Guid company, Guid id, bool approve, HttpContext context, PdmWorkflowService workflow,
        IHttpClientFactory clients, CancellationToken ct)
    {
        Pending item;
        lock (items)
        {
            Expire();
            if (!items.TryGetValue(id, out var found) || found.Company != company || found.Rejected)
                return Results.NotFound(new { message = "申请已处理或过期，请刷新。" });
            if (found.Deciding) return Results.Conflict(new { message = "正在处理该申请，请稍后刷新。" });
            item = found;
            item.Deciding = true;
        }
        var r = item.Data;
        try
        {
            var (actor, role) = PdmEndpointExtensions.CurrentUser(context.User);
            if (approve)
            {
                await Verify(clients, r, item.Token, ct);
                await workflow.ApprovePreviewHostAsync(r.AgentId, r.Name, r.AgentUrl, item.Token, r.TimeoutMinutes, actor, role, ct);
            }
            else await workflow.RejectPreviewHostAsync(r.AgentId, r.AgentUrl, actor, role, ct);
            lock (items)
            {
                if (approve) items.Remove(id);
                else item.Rejected = true;
            }
            return Results.Ok(new { approved = approve });
        }
        finally { lock (items) item.Deciding = false; }
    }

    private async Task Verify(IHttpClientFactory clients, Request r, string token, CancellationToken ct)
    {
        await probes.WaitAsync(ct);
        try { await PreviewServerEndpoints.VerifyIdentityAsync(clients, r.AgentUrl, token, r.AgentId, ct); }
        finally { probes.Release(); }
    }

    private static bool Valid(Request r, string token) => !string.IsNullOrWhiteSpace(token) &&
        CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(r.Proof), Encoding.ASCII.GetBytes(
            PlmHttpContract.EnrollmentProof(token, r.AgentId, r.AgentUrl, r.Name, r.TimeoutMinutes, r.Company, r.Attempt)));

    internal async Task<IResult> Submit(Request r, IPdmRepository repository, PdmWorkflowService workflow,
        IHttpClientFactory clients, CancellationToken ct)
    {
        if (!Guid.TryParseExact(r.AgentId, "N", out var host) || host == Guid.Empty || r.AgentId != host.ToString("N") ||
            !Guid.TryParseExact(r.Attempt, "N", out _) || r.Proof?.Length != 44 ||
            string.IsNullOrWhiteSpace(r.Name) || r.Name.Length > 100 || r.Name.Any(char.IsControl) ||
            r.TimeoutMinutes is < 1 or > 120 || !Uri.TryCreate(r.AgentUrl, UriKind.Absolute, out var url) ||
            url.Scheme != "http" || url.Port < 1 || url.UserInfo.Length != 0 || url.GetLeftPart(UriPartial.Authority) != r.AgentUrl ||
            !IPAddress.TryParse(url.Host, out var ip) || !PlmHttpContract.IsPreviewLanAddress(ip))
            return Results.BadRequest(new { message = "请核对主机标识、名称、局域网地址和端口。" });
        Guid? company = null;
        if (!string.IsNullOrEmpty(r.Company))
        {
            if (!Guid.TryParse(r.Company, out var scope) || scope == Guid.Empty) return Results.BadRequest();
            company = scope;
        }
        var config = (await repository.GetSystemSettingsAsync(ct)).PreviewConversion;
        var rows = config.GetConfiguredServers();
        var existing = rows.FirstOrDefault(s => s.AgentId == r.AgentId) ??
            rows.FirstOrDefault(s => PdmWorkflowService.PreviewServerAddressMatches(s.AgentUrl, r.AgentUrl));
        if (existing != null)
        {
            if (existing.AgentId != null && existing.AgentId != r.AgentId || company.HasValue && !existing.IsAvailableForCompany(company) ||
                !Valid(r, existing.AgentToken)) return Results.Ok(new { state = "conflict" });
            if (existing.AgentUrl != r.AgentUrl || existing.AgentId == null)
            {
                await Verify(clients, r, existing.AgentToken, ct);
                existing = await workflow.MoveVerifiedPreviewHostAsync(existing, r.AgentId, r.AgentUrl, ct);
            }
            return Results.Ok(new { state = existing.Disabled ? "disabled" : "approved" });
        }
        company ??= await DefaultCompany(repository, ct);
        if (!company.HasValue) return Results.Ok(new { state = "company" });
        lock (items)
        {
            Expire();
            var pending = items.Values.FirstOrDefault(p => p.Company == company && p.Data.AgentId == r.AgentId);
            if (pending != null)
            {
                if (!Valid(r, pending.Token)) return Results.Ok(new { state = "conflict" });
                if (pending.Data.Proof == r.Proof || pending.Deciding)
                {
                    pending.Seen = DateTimeOffset.UtcNow;
                    return Results.Ok(new { state = pending.Rejected ? "rejected" : "pending" });
                }
                if (pending.Rejected && pending.Data.Attempt == r.Attempt) return Results.Ok(new { state = "rejected" });
                items.Remove(pending.Id);
                return Queue(company.Value, r, pending.Token);
            }
            if (items.Count >= 512 || items.Values.Count(p => p.Company == company) >= 128)
                return Results.StatusCode(429);
        }
        if (string.IsNullOrEmpty(r.Envelope))
        {
            var key = rsa.ExportParameters(false);
            return Results.Ok(new { state = "key", modulus = Convert.ToBase64String(key.Modulus!), exponent = Convert.ToBase64String(key.Exponent!) });
        }
        string token;
        try { token = Encoding.UTF8.GetString(rsa.Decrypt(Convert.FromBase64String(r.Envelope), RSAEncryptionPadding.OaepSHA256)); }
        catch (Exception e) when (e is FormatException or CryptographicException) { return Results.BadRequest(); }
        if (token.Length is < 32 or > 200 || token.Trim() != token || token.Any(char.IsControl) || !Valid(r, token))
            return Results.BadRequest();
        lock (items)
        {
            if (items.Count >= 512 || items.Values.Count(p => p.Company == company) >= 128) return Results.StatusCode(429);
            if (items.Values.Any(p => p.Company == company && p.Data.AgentId == r.AgentId)) return Results.Conflict();
            return Queue(company.Value, r, token);
        }
    }

    private IResult Queue(Guid company, Request r, string token)
    {
        var pending = new Pending(Guid.NewGuid(), company, r with { Envelope = null }, token, DateTimeOffset.UtcNow);
        items.Add(pending.Id, pending);
        return Results.Ok(new { state = "pending" });
    }
}

internal static class PreviewEnrollmentRoutes
{
    internal static void MapEnrollment(this RouteGroupBuilder servers)
    {
        servers.MapPost("/enroll", async (PreviewEnrollment.Request request, HttpContext context, PreviewEnrollment inbox,
            IPdmRepository repository, PdmWorkflowService workflow, IHttpClientFactory clients, CancellationToken ct) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            return await inbox.Submit(request, repository, workflow, clients, ct);
        }).AllowAnonymous().RequireRateLimiting("preview-enrollment").WithMetadata(new RequestSizeLimitAttribute(4096));
        servers.MapGet("/requests", async (HttpContext context, IPdmRepository repository, PreviewEnrollment inbox, CancellationToken ct) =>
        {
            if (TenantContext.CompanyId is not Guid company || !await PreviewServerEndpoints.CanManageAsync(context, repository, ct))
                return Results.Forbid();
            context.Response.Headers.CacheControl = "no-store";
            return Results.Ok(inbox.List(company));
        });
        servers.MapPost("/requests/{id:guid}", async (Guid id, bool approve, HttpContext context, IPdmRepository repository,
            PreviewEnrollment inbox, PdmWorkflowService workflow, IHttpClientFactory clients, CancellationToken ct) =>
        {
            if (TenantContext.CompanyId is not Guid company || !await PreviewServerEndpoints.CanManageAsync(context, repository, ct))
                return Results.Forbid();
            return await inbox.Decide(company, id, approve, context, workflow, clients, ct);
        });
    }
}
