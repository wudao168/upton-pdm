using System.Net.Http.Headers;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.DataProtection;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Api;

internal static partial class ProjectGalleryEndpoints
{
    private const string CookieName = "pdm-gallery";
    private static readonly TimeSpan PlaybackLifetime = TimeSpan.FromMinutes(20);
    private sealed record PlaybackTicket(Guid ProjectId, Guid? CompanyId, string Token);

    public static void MapProjectGalleryEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/api/projects/{projectId:guid}/gallery").RequireAuthorization();
        group.MapGet("", async (Guid projectId, int? page, int? pageSize, string? kind, HttpContext context,
            ProjectGalleryService service, IDataProtectionProvider protection, TimeProvider clock, CancellationToken ct) =>
        {
            var (actor, role) = Identity(context);
            var result = await service.ListAsync(projectId, page ?? 1, pageSize ?? 24, kind, actor, role, ct);
            ProtectResponse(context);
            if (result.Total > 0 && AuthenticationHeaderValue.TryParse(context.Request.Headers.Authorization, out var header)
                && header.Scheme.Equals("Bearer", StringComparison.OrdinalIgnoreCase) && header.Parameter is { Length: > 0 } token)
            {
                var expires = clock.GetUtcNow().Add(PlaybackLifetime);
                var ticket = new PlaybackTicket(projectId, TenantContext.CompanyId, token);
                context.Response.Cookies.Append(CookieName, Protector(protection).Protect(JsonSerializer.Serialize(ticket), expires),
                    new CookieOptions { HttpOnly = true, Secure = context.Request.IsHttps, SameSite = SameSiteMode.Strict,
                        MaxAge = PlaybackLifetime, Path = $"/api/projects/{projectId:D}/gallery/" });
                result = result with { MediaExpiresAt = expires };
            }
            return Results.Ok(result);
        });

        group.MapMethods("/{fileId:guid}/{versionId:guid}/media", [HttpMethods.Get, HttpMethods.Head], OpenOriginalAsync);
        foreach (var (route, action) in new[] { ("/pin", ProjectGalleryAction.Pin), ("/unpin", ProjectGalleryAction.Unpin), ("/recycle", ProjectGalleryAction.Recycle) })
            group.MapPost(route, async (Guid projectId, ProjectGallerySelection selection, HttpContext context, ProjectGalleryService service, CancellationToken ct) =>
            {
                var (actor, role) = Identity(context);
                ProtectResponse(context);
                return Results.Ok(await service.ApplyAsync(projectId, action, selection, actor, role, ct));
            });
        group.MapGet("/{fileId:guid}/{versionId:guid}/thumbnail", async (Guid projectId, Guid fileId, Guid versionId,
            HttpContext context, ProjectGalleryService service, CancellationToken ct) =>
        {
            var (actor, role) = Identity(context);
            ProtectResponse(context);
            var thumbnail = await service.ReadThumbnailAsync(projectId, fileId, versionId, actor, role, ct);
            return thumbnail is null ? Results.NotFound() : Results.File(thumbnail.Bytes, thumbnail.ContentType);
        });
    }

    public static Task ReadPlaybackTicketAsync(MessageReceivedContext context)
    {
        var request = context.Request;
        if ((!HttpMethods.IsGet(request.Method) && !HttpMethods.IsHead(request.Method)) || request.Headers.ContainsKey("Authorization")
            || !request.Cookies.TryGetValue(CookieName, out var value) || value.Length > 4096) return Task.CompletedTask;
        var route = MediaRoute().Match(request.Path.Value ?? "");
        if (!route.Success || !Guid.TryParse(route.Groups[1].Value, out var projectId)) return Task.CompletedTask;
        try
        {
            var service = context.HttpContext.RequestServices.GetRequiredService<IDataProtectionProvider>();
            var ticket = JsonSerializer.Deserialize<PlaybackTicket>(Protector(service).Unprotect(value));
            if (ticket is null || ticket.ProjectId != projectId) return Task.CompletedTask;
            if (request.Headers.TryGetValue("X-Company-Id", out var selectedCompany)
                && (!Guid.TryParse(selectedCompany, out var companyId) || companyId != ticket.CompanyId)) return Task.CompletedTask;
            if (ticket.CompanyId is Guid company) request.Headers["X-Company-Id"] = company.ToString();
            context.Token = ticket.Token;
        }
        catch (Exception error) when (error is CryptographicException or JsonException or FormatException) { }
        return Task.CompletedTask;
    }

    private static async Task<IResult> OpenOriginalAsync(Guid projectId, Guid fileId, Guid versionId, HttpContext context,
        ProjectGalleryService service, CancellationToken ct)
    {
        var (actor, role) = Identity(context);
        ProtectResponse(context);
        var media = await service.OpenOriginalAsync(projectId, fileId, versionId, actor, role, ct);
        return Results.File(media.Stream, media.ContentType, lastModified: media.Version.UploadedAt,
            entityTag: new Microsoft.Net.Http.Headers.EntityTagHeaderValue($"\"{media.Version.Sha256}\""), enableRangeProcessing: true);
    }

    private static (string Actor, UserRole Role) Identity(HttpContext context) =>
        context.User.Identity?.Name is { Length: > 0 } actor && Enum.TryParse<UserRole>(context.User.FindFirstValue(ClaimTypes.Role), out var role)
            ? (actor, role) : throw new UnauthorizedAccessException("登录信息无效，请重新登录。");

    private static void ProtectResponse(HttpContext context)
    {
        context.Response.Headers.CacheControl = "private, no-store";
        context.Response.Headers["X-Content-Type-Options"] = "nosniff";
        context.Response.Headers["Cross-Origin-Resource-Policy"] = "same-origin";
    }

    private static ITimeLimitedDataProtector Protector(IDataProtectionProvider provider) =>
        provider.CreateProtector("UPLM.ProjectGallery.Playback.v1").ToTimeLimitedDataProtector();

    [GeneratedRegex("^/api/projects/([0-9a-f-]{36})/gallery/[0-9a-f-]{36}/[0-9a-f-]{36}/(?:media|thumbnail)/?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex MediaRoute();
}
