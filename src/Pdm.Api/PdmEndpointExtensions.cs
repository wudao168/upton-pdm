using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.IO.Compression;
using System.Net.Mail;
using Microsoft.Extensions.Options;
using MySqlConnector;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;
using Upton.Pdm.Infrastructure;
using Upton.Pdm.Protocol;

namespace Upton.Pdm.Api;

public static class PdmEndpointExtensions
{
    private static bool IsBomEditor(HttpContext context) => context.Request.Headers["X-UPLM-Bom-Edit"] == "1";

    public static string ComputeArchiveRequestHash(ArchiveBatchRequest request)
    {
        var serialized = JsonSerializer.SerializeToNode(request)!;
        // 旧批次回执使用原请求结构的指纹；默认释放模式不能因新增可选字段改变指纹。
        foreach (var file in serialized["Files"]!.AsArray())
        {
            var input = file!["Request"]!.AsObject();
            if (input["KeepEditing"]?.GetValue<bool>() != true && string.IsNullOrWhiteSpace(input["HandoffTo"]?.GetValue<string>()))
            {
                input.Remove("KeepEditing");
                input.Remove("HandoffTo");
            }
        }
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(serialized.ToJsonString())));
    }

    public static void MapPdmEndpoints(this WebApplication app)
    {
        app.MapGet("/health", HealthAsync).AllowAnonymous();
        app.MapGet("/api/archive-capabilities", () => Results.Ok(new { referenceWarnings = true, contextReferences = true, unverifiedReferences = true })).RequireAuthorization();
        app.MapGet("/api/archive-batch-limits", async (IPdmRepository repository, CancellationToken ct) =>
        {
            var policy = await repository.GetArchiveWarningPolicyAsync(ct);
            return Results.Ok(new { maxRequestBytes = policy.GetMaxBatchRequestBytes(), revision = policy.Revision });
        }).RequireAuthorization();

        app.MapPost("/api/auth/login", async (
            LoginRequest request,
            IPdmRepository repository,
            IPasswordService passwords,
            ITokenIssuer tokenIssuer,
            IPersistentSessionTokenService persistentSessions,
            LoginSecurityService loginSecurity,
            CompanySessionService companySessions,
            IOptions<AuthenticationOptions> authenticationOptions,
            HttpContext context,
            TimeProvider timeProvider,
            CancellationToken cancellationToken) =>
        {
            var account = await repository.FindUserAsync(request.Username.Trim(), cancellationToken);
            if (account is null || !account.IsActive || !passwords.Verify(request.Password, account.PasswordHash))
            {
                return Results.Unauthorized();
            }

            if (account.RequiresPasswordChangeAtSignIn)
            {
                if (request.NewPassword is null) return InitialPasswordChange.Required(account.NextLoginPasswordChangeRequired);
                InitialPasswordChange.ValidateNewPassword(request.NewPassword);
                if (string.Equals(request.Password, request.NewPassword, StringComparison.Ordinal))
                    throw new PdmRuleException("新密码必须与当前密码不同。");
            }
            else if (request.NewPassword is not null)
            {
                return Results.Problem("该账号当前无需在登录时改密，请直接使用当前密码登录。", statusCode: StatusCodes.Status409Conflict);
            }

            var lifetime = TimeSpan.FromHours(authenticationOptions.Value.TokenLifetimeHours);
            var expiresAt = timeProvider.GetUtcNow().Add(lifetime);
            var company = await companySessions.ResolveAsync(account, context.Request.Headers["X-Company-Id"].FirstOrDefault(), cancellationToken);
            var peer = await loginSecurity.ResolvePeerAsync(context.Request, request.ClientInstanceId, request.ClientType, cancellationToken);
            var login = await loginSecurity.OpenAsync(account with { CompanyId = company.PrimaryCompanyId }, peer, null, false, cancellationToken);
            if (login.Error is not null) return Results.Problem(login.Error, statusCode: StatusCodes.Status409Conflict, title: "登录受限");
            if (request.NewPassword is not null)
            {
                var hash = passwords.Hash(request.NewPassword);
                if (!await repository.CompleteInitialPasswordChangeAsync(account.Id, account.TokenVersion, hash, cancellationToken))
                    return Results.Problem("账号状态已变化，请重新登录。", statusCode: StatusCodes.Status409Conflict);
                var scheduled = account.NextLoginPasswordChangeRequired;
                account = account with { PasswordHash = hash, InitialPasswordChangeRequired = false,
                    NextLoginPasswordChangeRequired = false, TokenVersion = account.TokenVersion + 1 };
                await repository.AppendAuditAsync(new AuditEntry(Guid.NewGuid(), timeProvider.GetUtcNow(), account.Username,
                    scheduled ? "user.password.scheduled-change" : "user.password.initial-change", nameof(UserAccount), account.Id.ToString(),
                    scheduled ? "用户完成下次登录改密" : "用户完成首次登录改密"), cancellationToken);
            }
            return Results.Ok(new LoginResponse(
                tokenIssuer.Issue(account, lifetime, login.SessionId),
                expiresAt,
                persistentSessions.Issue(account, login.SessionId),
                account.Username,
                account.DisplayName,
                account.EffectiveRoleCode,
                (await repository.GetUserPermissionsAsync(account.Username, account.Role, cancellationToken)).Order().ToArray(),
                company.PrimaryCompanyId,
                company.ActiveCompanyId,
                company.ActiveCompanyName,
                company.CrossCompanyView,
                company.AccessibleCompanies,
                account.EffectiveRoleCodes));
        }).AllowAnonymous();

        app.MapPost("/api/auth/resume", async (
            ResumeSessionRequest request,
            IPdmRepository repository,
            ITokenIssuer tokenIssuer,
            IPersistentSessionTokenService persistentSessions,
            LoginSecurityService loginSecurity,
            CompanySessionService companySessions,
            IOptions<AuthenticationOptions> authenticationOptions,
            HttpContext context,
            TimeProvider timeProvider,
            CancellationToken cancellationToken) =>
        {
            if (!persistentSessions.TryRead(request.ResumeToken, out var ticket)) return Results.Unauthorized();
            var account = await repository.FindUserAsync(ticket.Username, cancellationToken);
            if (account is null || !account.IsActive || account.TokenVersion != ticket.TokenVersion) return Results.Unauthorized();
            if (account.InitialPasswordChangeRequired) return InitialPasswordChange.Required(account.NextLoginPasswordChangeRequired, StatusCodes.Status401Unauthorized);
            if (account.NextLoginPasswordChangeRequired && (request.DesktopHandoff || ticket.SessionId is null))
                return InitialPasswordChange.Required(true, StatusCodes.Status401Unauthorized);

            var lifetime = TimeSpan.FromHours(authenticationOptions.Value.TokenLifetimeHours);
            var expiresAt = timeProvider.GetUtcNow().Add(lifetime);
            var company = await companySessions.ResolveAsync(account, context.Request.Headers["X-Company-Id"].FirstOrDefault(), cancellationToken);
            var peer = await loginSecurity.ResolvePeerAsync(context.Request, request.ClientInstanceId, request.ClientType, cancellationToken);
            LoginSecurityResult login;
            if (request.DesktopHandoff)
            {
                login = await loginSecurity.OpenAsync(account with { CompanyId = company.PrimaryCompanyId }, peer, null, false, cancellationToken, handoff: true, handoffFrom: ticket.SessionId);
            }
            else if (ticket.SessionId is null)
            {
                var policy = await loginSecurity.PolicyAsync(cancellationToken);
                if (policy.SingleSessionEnabled || policy.DeviceBindingEnabled)
                    return Results.Problem("登录安全规则已启用，请重新输入账号密码登录。", statusCode: 401, title: "请重新登录");
                login = await loginSecurity.OpenAsync(account with { CompanyId = company.PrimaryCompanyId }, peer, null, false, cancellationToken);
            }
            else login = await loginSecurity.OpenAsync(account with { CompanyId = company.PrimaryCompanyId }, peer, ticket.SessionId, true, cancellationToken,
                requireLiveSession: account.NextLoginPasswordChangeRequired);
            if (login.Error is not null) return Results.Problem(login.Error, statusCode: StatusCodes.Status401Unauthorized, title: "请重新登录");
            return Results.Ok(new LoginResponse(
                tokenIssuer.Issue(account, lifetime, login.SessionId),
                expiresAt,
                persistentSessions.Issue(account, login.SessionId),
                account.Username,
                account.DisplayName,
                account.EffectiveRoleCode,
                (await repository.GetUserPermissionsAsync(account.Username, account.Role, cancellationToken)).Order().ToArray(),
                company.PrimaryCompanyId,
                company.ActiveCompanyId,
                company.ActiveCompanyName,
                company.CrossCompanyView,
                company.AccessibleCompanies,
                account.EffectiveRoleCodes));
        }).AllowAnonymous();

        app.MapPost("/api/auth/password-reset-request", async (
            PasswordResetRequest request,
            IPdmRepository repository,
            TimeProvider timeProvider,
            CancellationToken cancellationToken) =>
        {
            var username = request.Username?.Trim() ?? string.Empty;
            var displayName = request.DisplayName?.Trim() ?? string.Empty;
            if (username.Length is < 1 or > 80 || displayName.Length is < 1 or > 80)
                throw new PdmRuleException("请输入账号和姓名。");

            var account = await repository.FindUserAsync(username, cancellationToken);
            if (account is not null && account.IsActive && string.Equals(account.DisplayName.Trim(), displayName, StringComparison.Ordinal))
                await repository.CreatePasswordResetRequestAsync(account, timeProvider.GetUtcNow(), cancellationToken);
            return Results.Ok(true);
        }).AllowAnonymous();

        var api = app.MapGroup("/api").RequireAuthorization();
        api.MapElectricalApprovals();
        api.MapElectricalDrawingReleases();
        api.MapBomFinalizations();
        api.MapAssignedApprovals();
        api.MapGet("/system-connections", async (SystemConnectionStatus status, CancellationToken cancellationToken) =>
            Results.Ok(await status.ReadAsync(cancellationToken)));

        api.MapGet("/auth/me", async (HttpContext context, IPdmRepository repository, CancellationToken cancellationToken) =>
        {
            var (actor, _) = CurrentUser(context.User);
            return Results.Ok(await repository.FindUserProfileAsync(actor, cancellationToken)
                ?? throw new PdmNotFoundException("用户不存在。"));
        });

        api.MapPut("/auth/profile", async (UpdateProfileRequest request, HttpContext context, IPdmRepository repository, TimeProvider timeProvider, CancellationToken cancellationToken) =>
        {
            var (actor, _) = CurrentUser(context.User);
            var nickname = TrimToNull(request.Nickname, 80, "昵称");
            var landline = TrimToNull(request.Landline, 40, "固定电话");
            var mobilePhone = TrimToNull(request.MobilePhone, 40, "移动电话");
            var email = TrimToNull(request.Email, 120, "邮箱");
            var gender = string.IsNullOrWhiteSpace(request.Gender) ? "unspecified" : request.Gender.Trim();
            if (gender is not ("male" or "female" or "unspecified")) throw new PdmRuleException("性别选项无效。");
            if (email is not null && !MailAddress.TryCreate(email, out _)) throw new PdmRuleException("邮箱格式不正确。");
            var theme = string.IsNullOrWhiteSpace(request.Theme) ? null : request.Theme.Trim();
            if (theme is not null && theme is not ("a" or "c" or "p" or "o" or "g")) throw new PdmRuleException("主题选项无效。");
            var profile = await repository.UpdateUserProfileAsync(actor, nickname, gender, landline, mobilePhone, email, theme, cancellationToken);
            await repository.AppendAuditAsync(new AuditEntry(Guid.NewGuid(), timeProvider.GetUtcNow(), actor, "user.profile.update", nameof(UserProfile), actor, "更新个人资料"), cancellationToken);
            return Results.Ok(profile);
        });

        api.MapPut("/auth/password", async (
            ChangePasswordRequest request,
            HttpContext context,
            IPdmRepository repository,
            IPasswordService passwords,
            ITokenIssuer tokenIssuer,
            IPersistentSessionTokenService persistentSessions,
            CompanySessionService companySessions,
            IOptions<AuthenticationOptions> authenticationOptions,
            TimeProvider timeProvider,
            CancellationToken cancellationToken) =>
        {
            var (actor, _) = CurrentUser(context.User);
            var account = await repository.FindUserAsync(actor, cancellationToken) ?? throw new PdmNotFoundException("用户不存在。");
            if (!passwords.Verify(request.CurrentPassword, account.PasswordHash)) throw new PdmRuleException("当前密码错误。");
            InitialPasswordChange.ValidateNewPassword(request.Password);
            if (string.Equals(request.CurrentPassword, request.Password, StringComparison.Ordinal))
                throw new PdmRuleException("新密码必须与当前密码不同。");
            var updatedAccount = await repository.UpdateUserPasswordAsync(account, passwords.Hash(request.Password), cancellationToken);
            await repository.AppendAuditAsync(new AuditEntry(Guid.NewGuid(), timeProvider.GetUtcNow(), actor, "user.password.change", nameof(UserAccount), account.Id.ToString(), "用户修改登录密码"), cancellationToken);
            var lifetime = TimeSpan.FromHours(authenticationOptions.Value.TokenLifetimeHours);
            var company = await companySessions.ResolveAsync(updatedAccount, TenantContext.CompanyId?.ToString(), cancellationToken);
            return Results.Ok(new LoginResponse(
                tokenIssuer.Issue(updatedAccount, lifetime, context.User.FindFirst("sid")?.Value),
                timeProvider.GetUtcNow().Add(lifetime),
                persistentSessions.Issue(updatedAccount, context.User.FindFirst("sid")?.Value),
                account.Username,
                account.DisplayName,
                updatedAccount.EffectiveRoleCode,
                (await repository.GetUserPermissionsAsync(updatedAccount.Username, updatedAccount.Role, cancellationToken)).Order().ToArray(),
                company.PrimaryCompanyId,
                company.ActiveCompanyId,
                company.ActiveCompanyName,
                company.CrossCompanyView,
                company.AccessibleCompanies,
                updatedAccount.EffectiveRoleCodes));
        });

        api.MapGet("/password-reset-requests", async (HttpContext context, IPdmRepository repository, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return !CanManagePasswordResetRequests(role)
                ? Results.Forbid()
                : Results.Ok(await repository.ListPasswordResetTasksAsync(cancellationToken));
        });

        api.MapPut("/password-reset-requests/{taskId:guid}/reset", async (Guid taskId, HttpContext context, IPdmRepository repository, IPasswordService passwords, TimeProvider timeProvider, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            if (!CanManagePasswordResetRequests(role)) return Results.Forbid();
            var now = timeProvider.GetUtcNow();
            await repository.CompletePasswordResetTaskAsync(taskId, passwords.Hash("11111111"), actor, now, cancellationToken);
            await repository.AppendAuditAsync(new AuditEntry(Guid.NewGuid(), now, actor, "user.password.reset", nameof(UserAccount), taskId.ToString(), "管理员将用户密码重置为初始密码"), cancellationToken);
            return Results.Ok(true);
        });

        api.MapGet("/projects", async (HttpContext context, IPdmRepository repository, IProjectApplicationRepository applications, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            var projects = await repository.ListProjectsForUserAsync(actor, role, cancellationToken);
            return Results.Ok(await ProjectProducts.WithFiltersAsync(projects, applications, cancellationToken));
        }).AddEndpointFilter<DatabaseReadFilter>();

        api.MapPost("/projects/details/export", ProjectDetailsExport.HandleAsync);

        api.MapGet("/project-numbering/options", async (IPdmRepository repository, CancellationToken cancellationToken) =>
        {
            var options = await repository.GetProjectNumberingOptionsAsync(cancellationToken);
            return Results.Ok(TenantContext.CompanyId is not Guid companyId
                ? options
                : options with { Organizations = options.Organizations.Where(item => item.Id == companyId).ToArray() });
        });

        api.MapGet("/customers", async (HttpContext context, IPdmRepository repository, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            var includeInactive = await repository.HasUserPermissionAsync(actor, role, PermissionCodes.CustomerSettingsManage, cancellationToken);
            return Results.Ok(await repository.ListCustomersAsync(includeInactive, cancellationToken));
        });

        api.MapGet("/crm-integration", async (HttpContext context, CrmCustomerIntegrationService service, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(await service.GetSettingsAsync(actor, role, cancellationToken));
        });

        api.MapPut("/crm-integration", async (UpdateCrmIntegrationRequest request, HttpContext context, CrmCustomerIntegrationService service, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(await service.UpdateSettingsAsync(request.BaseUrl, request.Username, request.Password, request.AutoSyncEnabled, request.AutoSyncIntervalMinutes, actor, role, cancellationToken));
        });

        api.MapPost("/crm-integration/test", async (HttpContext context, CrmCustomerIntegrationService service, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(await service.TestConnectionAsync(actor, role, cancellationToken));
        });

        api.MapPost("/crm-integration/sync", async (HttpContext context, CrmCustomerIntegrationService service, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(await service.SyncCustomersAsync(actor, role, cancellationToken));
        });

        api.MapGet("/users/management-access", async (Guid companyId, bool? rolesOnly, HttpContext context, IPdmRepository repository, CancellationToken ct) =>
        {
            var (actor, _) = CurrentUser(context.User);
            if (TenantContext.CompanyId != companyId && (rolesOnly != true || TenantContext.Current?.IsPlatformAdministrator != true)) return Results.Forbid();
            var accountsTask = repository.ListUsersAsync(ct);
            var settingsTask = repository.GetAuthorizationSettingsAsync(ct);
            await Task.WhenAll(accountsTask, settingsTask);
            var accounts = await accountsTask;
            var settings = await settingsTask;
            var access = new ManagedAccountAccess(settings, accounts, actor, companyId);
            if (TenantContext.CompanyId != companyId)
            {
                var origin = new ManagedAccountAccess(settings, accounts, actor, TenantContext.CompanyId);
                if (!origin.CanManagePlatform || !origin.CanManageCompany(companyId) || !access.CanCreateAccount || !access.CanManagePlatform)
                    return Results.Forbid();
            }
            var companiesTask = access.CanManagePlatform && access.CanCreateAccount ? repository.ListActiveProjectOrganizationsAsync(ct) : null;
            var roles = access.CanCreateAccount ? (await repository.GetRolePermissionDirectoryAsync(ct)).Roles : [];
            var companies = companiesTask is null ? [companyId] : (await companiesTask).Select(company => company.Id).ToArray();
            if (!companies.Contains(companyId)) throw new PdmRuleException("所属公司不存在或已停用。");
            var directory = access.Directory(accounts, roles, rolesOnly == true, companies);
            if (rolesOnly != true && access.CanSchedulePasswordChange(accounts))
                directory = directory with { PasswordChangeSchedule = await repository.GetCompanyPasswordChangeScheduleAsync(companyId, ct) };
            return Results.Ok(directory);
        });

        api.MapPut("/users/password-change-schedule", async (SetCompanyPasswordChangeScheduleRequest request,
            HttpContext context, IPdmRepository repository, CancellationToken ct) =>
        {
            if (request.CompanyId == Guid.Empty || TenantContext.CompanyId != request.CompanyId) return Results.Forbid();
            var (actor, _) = CurrentUser(context.User);
            return Results.Ok(await repository.SetCompanyPasswordChangeScheduleAsync(request.CompanyId, actor,
                request.Enabled, request.ExpectedVersion, ct));
        });

        api.MapGet("/users", async (bool? includeAccountOperations, bool? checkDeleteReferences, string? deletionUsername, HttpContext context, IPdmRepository repository, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            var companyId = TenantContext.Current?.IsPlatformAdministrator == true ? TenantContext.CompanyId : TenantContext.Current?.PrimaryCompanyId;
            var operationCompanyId = UserAccountAdministration.ManagedCompanyId;
            var accounts = await repository.ListUsersAsync(cancellationToken);
            var actorAccount = accounts.FirstOrDefault(user => string.Equals(user.Username, actor, StringComparison.OrdinalIgnoreCase));
            if (actorAccount is null) return Results.Forbid();
            var settings = await repository.GetAuthorizationSettingsAsync(cancellationToken);
            if (!await repository.HasUserPermissionAsync(actor, role, PermissionCodes.OrganizationSettingsManage, cancellationToken)
                && !await repository.HasUserPermissionAsync(actor, role, PermissionCodes.RoleSettingsView, cancellationToken)
                && !UserAccountAdministration.Allows(settings, actorAccount, operationCompanyId, PermissionCodes.UserDeactivate)
                && !UserAccountAdministration.Allows(settings, actorAccount, operationCompanyId, PermissionCodes.UserDelete)) return Results.Forbid();
            var management = new ManagedAccountAccess(settings, accounts, actor, companyId);
            var users = accounts.Where(user => (deletionUsername is null || string.Equals(user.Username, deletionUsername, StringComparison.OrdinalIgnoreCase))
                && management.For(user).CanViewAccount);
            var operations = includeAccountOperations == true
                ? await UserAccountAdministration.ListOperationsAsync(repository, settings, accounts, actorAccount,
                    operationCompanyId, checkDeleteReferences != false, cancellationToken, deletionUsername)
                : null;
            var mapped = new List<object>();
            foreach (var user in users)
            {
                mapped.Add(MapManagedUser(user, await repository.GetUserCompanyScopeAsync(user.Username, cancellationToken), operations?.GetValueOrDefault(user.Username)));
            }
            return Results.Ok(mapped);
        });

        api.MapPost("/users", async (CreateManagedUserRequest request, HttpContext context, PdmWorkflowService workflow, IPdmRepository repository, IPasswordService passwords, CancellationToken cancellationToken) =>
        {
            InitialPasswordChange.ValidateNewPassword(request.Password);
            var (actor, role) = CurrentUser(context.User);
            var saved = await workflow.CreateManagedUserAsync(new(request.Username, request.DisplayName, passwords.Hash(request.Password), request.Role, request.IsActive,
                request.CompanyId, request.CrossCompanyView, request.AccessibleCompanyIds, request.Roles), actor, role, cancellationToken);
            var scope = await repository.GetUserCompanyScopeAsync(saved.Username, cancellationToken);
            return Results.Created($"/api/users/{Uri.EscapeDataString(saved.Username)}", MapManagedUser(saved, scope));
        });

        api.MapPut("/users/{username}", async (string username, UpdateManagedUserRequest request, HttpContext context, PdmWorkflowService workflow, IPdmRepository repository, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            var saved = await workflow.UpdateManagedUserAsync(new(username, request.DisplayName, request.Role, request.IsActive,
                request.CompanyId, request.CrossCompanyView, request.AccessibleCompanyIds, request.Roles), actor, role, cancellationToken);
            var scope = await repository.GetUserCompanyScopeAsync(saved.Username, cancellationToken);
            return Results.Ok(MapManagedUser(saved, scope));
        });

        api.MapPut("/users/{username}/reset-password", async (string username, HttpContext context, PdmWorkflowService workflow, IPasswordService passwords, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            var saved = await workflow.ResetManagedUserPasswordAsync(username, passwords.Hash("11111111"), actor, role, cancellationToken);
            return Results.Ok(MapManagedUser(saved));
        });

        api.MapPut("/users/{username}/deactivate", async (string username, HttpContext context, IPdmRepository repository, CancellationToken cancellationToken) =>
        {
            var (actor, _) = CurrentUser(context.User);
            var saved = await repository.DeactivateManagedUserAsync(username, actor, UserAccountAdministration.ManagedCompanyId, cancellationToken);
            var scope = await repository.GetUserCompanyScopeAsync(saved.Username, cancellationToken);
            return Results.Ok(MapManagedUser(saved, scope));
        });

        api.MapDelete("/users/{username}", async (string username, Guid[]? detachUnitIds, HttpContext context, IPdmRepository repository, CancellationToken cancellationToken) =>
        {
            var (actor, _) = CurrentUser(context.User);
            await repository.DeleteUnreferencedUserAsync(username, actor, UserAccountAdministration.ManagedCompanyId, cancellationToken, detachUnitIds);
            return Results.NoContent();
        });

        api.MapGet("/role-permissions", async (HttpContext context, IPdmRepository repository, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return !await repository.HasUserPermissionAsync(actor, role, PermissionCodes.RoleSettingsView, cancellationToken)
                ? Results.Forbid()
                : Results.Ok(MapRolePermissionDirectory(await repository.GetRolePermissionDirectoryAsync(cancellationToken)));
        });

        api.MapPut("/role-permissions/{targetRole}", () => Results.Conflict(new { message = "角色权限已合并到权限中心，请刷新客户端后在权限中心维护岗位模板。" }));

        api.MapPost("/role-permissions", () => Results.Conflict(new { message = "角色权限已合并到权限中心，请刷新客户端后在权限中心维护岗位模板。" }));

        api.MapDelete("/role-permissions/{targetRole}", () => Results.Conflict(new { message = "角色权限已合并到权限中心，请刷新客户端后在权限中心维护岗位模板。" }));

        api.MapGet("/project-permissions", async (HttpContext context, IPdmRepository repository, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return !await repository.HasUserPermissionAsync(actor, role, PermissionCodes.ProjectPermissionSettingsView, cancellationToken)
                ? Results.Forbid()
                : Results.Ok(MapProjectPermissionDirectory(await repository.GetProjectPermissionSettingsAsync(cancellationToken), await repository.GetProjectPositionUsageAsync(cancellationToken)));
        });

        api.MapPut("/project-permissions", () => Results.Conflict(new { message = "项目权限已合并到权限中心，请刷新客户端后在权限中心维护。" }));

        api.MapGet("/function-permissions", () => Results.Ok(RolePermissionCatalog.Permissions));
        api.MapGet("/projects/{projectId:guid}/position-members", async (Guid projectId, HttpContext context, IPdmRepository repository, CancellationToken ct) =>
        {
            var (actor, role) = CurrentUser(context.User);
            if (!await repository.HasProjectContentReadAccessAsync(projectId, actor, role, ct)) return Results.Forbid();
            var project = await repository.FindProjectAsync(projectId, ct) ?? throw new PdmNotFoundException("项目不存在。");
            var settings = await repository.GetProjectPermissionSettingsAsync(ct);
            return Results.Ok(new { Positions = settings.CustomPositions ?? [], Members = project.CustomPositionMembers });
        });
        api.MapPut("/projects/{projectId:guid}/position-members", async (Guid projectId, SetProjectPositionMembersRequest request, HttpContext context, PdmWorkflowService workflow, CancellationToken ct) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(await workflow.SetCustomProjectPositionsAsync(projectId, request.Members, actor, role, ct));
        });

        api.MapGet("/organization-directory", async (IPdmRepository repository, CancellationToken cancellationToken) =>
        {
            var directory = ScopeOrganizationDirectory(await repository.GetOrganizationDirectoryAsync(cancellationToken));
            var authorization = await repository.GetAuthorizationSettingsAsync(cancellationToken);
            var accounts = (await repository.ListUsersAsync(cancellationToken)).ToDictionary(u => u.Username, StringComparer.OrdinalIgnoreCase);
            return Results.Ok(new
            {
                directory.Organizations,
                Units = directory.Units.Select(unit => new { unit.Id, unit.OrganizationId, unit.ParentUnitId, unit.Code, unit.Name, Kind = unit.Kind.ToString(), unit.CanManufacture, unit.CanArchiveStandardLibrary, unit.IsActive, unit.SortOrder }),
                directory.Memberships,
                directory.Managers,
                Users = directory.Users.Select(user => new
                {
                    user.Username,
                    user.DisplayName,
                    CanBeDesigner = accounts.TryGetValue(user.Username, out var account) && AuthorizationPolicy.GlobalAllows(authorization, account, account.CompanyId, AuthorizationActions.TechnicalCandidate),
                    Role = user.EffectiveRoleCode,
                    Roles = user.EffectiveRoleCodes,
                    user.IsActive,
                    user.CompanyId,
                    user.CrossCompanyView,
                    AccessibleCompanyIds = user.AccessibleCompanyIds ?? Array.Empty<Guid>()
                })
            });
        });

        api.MapPost("/organizations", async (SaveProjectOrganizationRequest request, HttpContext context, PdmWorkflowService workflow, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            var saved = await workflow.SaveProjectOrganizationAsync(new(null, request.Name, request.ProjectCompanyCode, request.ModelCompanyCode, request.IsActive), actor, role, cancellationToken);
            return Results.Created($"/api/organizations/{saved.Id}", saved);
        });

        api.MapPut("/organizations/{organizationId:guid}", async (Guid organizationId, SaveProjectOrganizationRequest request, HttpContext context, PdmWorkflowService workflow, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(await workflow.SaveProjectOrganizationAsync(new(organizationId, request.Name, request.ProjectCompanyCode, request.ModelCompanyCode, request.IsActive), actor, role, cancellationToken));
        });

        api.MapGet("/organizations/business-details", async (HttpContext context, PdmWorkflowService workflow, CancellationToken ct) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(await workflow.ListCompanyBusinessDetailsAsync(actor, role, ct));
        });

        api.MapGet("/organizations/{organizationId:guid}/business-details/{kind}", async (Guid organizationId, string kind, HttpContext context, PdmWorkflowService workflow, CancellationToken ct) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(await workflow.ReadCompanyBusinessDetailsAsync(organizationId, kind, actor, role, ct));
        });

        api.MapPut("/organizations/{organizationId:guid}/business-details/{kind}", async (Guid organizationId, string kind, CompanyBusinessDetails request, HttpContext context, PdmWorkflowService workflow, CancellationToken ct) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(await workflow.SaveCompanyBusinessDetailsAsync(organizationId, kind, request, actor, role, ct));
        });

        api.MapPost("/organization-units", async (SaveOrganizationUnitRequest request, HttpContext context, PdmWorkflowService workflow, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            var saved = await workflow.SaveOrganizationUnitAsync(new(null, request.OrganizationId, request.ParentUnitId, request.Code, request.Name, request.Kind, request.IsActive, request.SortOrder, request.CanManufacture, request.CanArchiveStandardLibrary), actor, role, cancellationToken);
            return Results.Created($"/api/organization-units/{saved.Id}", saved);
        });

        api.MapPut("/organization-units/{unitId:guid}", async (Guid unitId, SaveOrganizationUnitRequest request, HttpContext context, PdmWorkflowService workflow, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(await workflow.SaveOrganizationUnitAsync(new(unitId, request.OrganizationId, request.ParentUnitId, request.Code, request.Name, request.Kind, request.IsActive, request.SortOrder, request.CanManufacture, request.CanArchiveStandardLibrary), actor, role, cancellationToken));
        });

        api.MapPut("/organization-users/{username}/memberships", async (string username, UpdateOrganizationMembershipsRequest request, HttpContext context, PdmWorkflowService workflow, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(ScopeOrganizationDirectory(await workflow.SetOrganizationMembershipsAsync(username, request.UnitIds,
                request.PrimaryUnitId ?? Guid.Empty, actor, role, cancellationToken)));
        });

        api.MapGet("/organization-units/{unitId:guid}/deletion-readiness", async (Guid unitId, HttpContext context, PdmWorkflowService workflow, CancellationToken ct) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(await workflow.GetOrganizationUnitDeletionReadinessAsync(unitId, actor, role, ct));
        });

        api.MapDelete("/organization-units/{unitId:guid}", async (Guid unitId, HttpContext context, PdmWorkflowService workflow, CancellationToken ct) =>
        {
            var (actor, role) = CurrentUser(context.User);
            await workflow.DeleteOrganizationUnitAsync(unitId, actor, role, ct);
            return Results.NoContent();
        });

        api.MapPut("/organization-units/{unitId:guid}/managers", async (Guid unitId, UpdateOrganizationUnitManagersRequest request, HttpContext context, PdmWorkflowService workflow, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(await workflow.SetOrganizationUnitManagersAsync(unitId, request.PrimaryManager, request.CollaborativeManagers, actor, role, cancellationToken));
        });

        api.MapGet("/system-settings", async (HttpContext context, IPdmRepository repository, IOptions<PdmPreviewWorkerOptions> worker, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            if (!await repository.HasUserPermissionAsync(actor, role, PermissionCodes.StorageSettingsManage, cancellationToken)) return Results.Forbid();
            var settings = await repository.GetSystemSettingsAsync(cancellationToken);
            return Results.Ok(PreviewServerEndpoints.RedactSettings(settings, worker.Value.AllowLocalExecution));
        });

        api.MapPut("/system-settings", async (UpdateSystemSettingsRequest request, HttpContext context, PdmWorkflowService workflow, IPdmRepository repository, IOptions<PdmPreviewWorkerOptions> worker, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            var currentSettings = await repository.GetSystemSettingsAsync(cancellationToken);
            var validationRules = request.ValidationRules ?? currentSettings.ValidationRules;
            var settings = new PdmSystemSettings(request.VaultRoot, request.ReleaseRoot)
            {
                MaterialAttachmentRoot = request.MaterialAttachmentRoot ?? currentSettings.MaterialAttachmentRoot,
                CheckoutHeartbeatSeconds = request.CheckoutHeartbeatSeconds,
                CheckoutLeaseMinutes = request.CheckoutLeaseMinutes,
                CheckoutOfflineGraceMinutes = request.CheckoutOfflineGraceMinutes,
                CheckoutReminderHours = request.CheckoutReminderHours,
                CheckoutStrongReminderHours = request.CheckoutStrongReminderHours,
                CheckoutOverdueHours = request.CheckoutOverdueHours,
                CheckoutOverdueReleaseGraceHours = request.CheckoutOverdueReleaseGraceHours ?? currentSettings.CheckoutOverdueReleaseGraceHours,
                CheckoutForceReleaseHours = request.CheckoutForceReleaseHours,
                CheckoutAutoReleaseEnabled = request.CheckoutAutoReleaseEnabled ?? currentSettings.CheckoutAutoReleaseEnabled,
                CheckoutIdleReleaseMinutes = request.CheckoutIdleReleaseMinutes ?? currentSettings.CheckoutIdleReleaseMinutes,
                CheckoutReleaseCountdownSeconds = request.CheckoutReleaseCountdownSeconds ?? currentSettings.CheckoutReleaseCountdownSeconds,
                BomDrawingNumberProperty = request.BomDrawingNumberProperty,
                BomNameProperty = request.BomNameProperty,
                BomDescriptionProperty = request.BomDescriptionProperty,
                BomMaterialProperty = request.BomMaterialProperty,
                BomSpecificationProperty = request.BomSpecificationProperty,
                BomUnitProperty = request.BomUnitProperty,
                BomBrandProperty = request.BomBrandProperty,
                BomSurfaceTreatmentProperty = request.BomSurfaceTreatmentProperty,
                BomWeightProperty = request.BomWeightProperty,
                BomPropertyMappings = request.BomPropertyMappings ?? currentSettings.BomPropertyMappings,
                ValidationRules = validationRules,
                ApprovalWorkflows = request.ApprovalWorkflows ?? currentSettings.ApprovalWorkflows,
                MaterialCodeApproval = request.MaterialCodeApproval ?? currentSettings.MaterialCodeApproval,
                ReleaseChangeReasonTypes = request.ReleaseChangeReasonTypes ?? currentSettings.ReleaseChangeReasonTypes,
                ReleaseChangeReasonLabels = request.ReleaseChangeReasonLabels ?? currentSettings.ReleaseChangeReasonLabels,
                FormalSupplementPolicies = request.FormalSupplementPolicies ?? currentSettings.FormalSupplementPolicies,
                PdfTitleBlockFill = request.PdfTitleBlockFill ?? currentSettings.PdfTitleBlockFill
            };
            var saved = await workflow.UpdateSystemSettingsAsync(settings, actor, role, cancellationToken, preservePreviewConversion: true,
                releaseAssessmentReasonTypes: request.ReleaseAssessmentReasonTypes);
            return Results.Ok(PreviewServerEndpoints.RedactSettings(saved, worker.Value.AllowLocalExecution));
        });

        api.MapPost("/system-settings/preview-agent/register", async (PreviewAgentRegisterRequest request, HttpContext context, PdmWorkflowService workflow, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            await workflow.RegisterPreviewAgentAsync(request.AgentUrl, request.AgentToken, request.TimeoutMinutes, actor, role, cancellationToken, request.Name);
            var url = PdmWorkflowService.NormalizePreviewServerAddress(request.AgentUrl);
            return Results.Ok(new PreviewAgentRegisterResult(true, url, request.TimeoutMinutes,
                $"已登记为转图服务器：{url}"));
        });

        api.MapGet("/system-settings/preview-agent/queue", async (HttpContext context, PdmWorkflowService workflow, IPdmRepository repository, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            if (!await repository.HasUserPermissionAsync(actor, role, PermissionCodes.StorageSettingsManage, cancellationToken)) return Results.Forbid();
            var pending = new List<string>();
            foreach (var id in await repository.ListPublishingReleasePackageIdsAsync(100, cancellationToken))
            {
                var package = await repository.FindReleasePackageAsync(id, cancellationToken);
                if (package is not null) pending.Add($"{package.Number}：{ReleasePublishingProgress.Describe(id)}");
            }
            return Results.Ok(new { scheduling = PreviewAgentPool.Snapshot(), pendingPublishing = pending });
        });

        api.MapPost("/system-settings/preview-agent/unregister", async (PreviewAgentUnregisterRequest? request, HttpContext context, PdmWorkflowService workflow, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            var settings = await workflow.ClearPreviewAgentAsync(actor, role, cancellationToken, request?.AgentUrl);
            var remaining = settings.PreviewConversion.GetConfiguredServers().FirstOrDefault(server => server.IsAvailableForCompany(TenantContext.CompanyId));
            return Results.Ok(new PreviewAgentRegisterResult(true, remaining?.AgentUrl ?? string.Empty,
                remaining?.TimeoutMinutes ?? PreviewConversionSettings.Default.TimeoutMinutes,
                remaining is null ? "当前没有已登记的转图服务器。" : "已移除本机，其余转图服务器继续使用。"));
        });

        api.MapPreviewServerSettings(app.Logger);

        api.MapGet("/bom-validation-rules", async (IPdmRepository repository, CancellationToken cancellationToken) =>
            Results.Ok((await repository.GetSystemSettingsAsync(cancellationToken)).ValidationRules));

        api.MapGet("/bom-property-mappings", async (IPdmRepository repository, CancellationToken cancellationToken) =>
            Results.Ok((await repository.GetSystemSettingsAsync(cancellationToken)).BomPropertyMappings));

        api.MapGet("/drawing-qr-policy", () => Results.Ok(DrawingQrPolicy.Default));

        api.MapGet("/system-settings/equipment-types", async (HttpContext context, IPdmRepository repository, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            if (!await repository.HasUserPermissionAsync(actor, role, PermissionCodes.StorageSettingsManage, cancellationToken)) return Results.Forbid();
            return Results.Ok(await repository.ListEquipmentTypesAsync(true, cancellationToken));
        });

        api.MapPut("/system-settings/equipment-types/active-status", async (SetEquipmentTypesActiveRequest request,
            HttpContext context, PdmWorkflowService workflow, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(await workflow.SetEquipmentTypesActiveAsync(request.Codes, request.IsActive, actor, role, cancellationToken));
        });

        api.MapPut("/system-settings/equipment-types/{code:int}", async (int code, SaveEquipmentTypeRequest request, HttpContext context, PdmWorkflowService workflow, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(await workflow.SaveEquipmentTypeAsync(code, request.Name, request.IsActive, actor, role, cancellationToken));
        });

        api.MapPut("/project-numbering/organizations/{organizationId:guid}/counters", async (Guid organizationId, UpdateOrganizationCountersRequest request, HttpContext context, IPdmRepository repository, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            if (!await repository.HasUserPermissionAsync(actor, role, PermissionCodes.StorageSettingsManage, cancellationToken)) return Results.Forbid();
            if (request.CurrentProjectSequence is < 0 or > 99999 || request.CurrentSerialSequence is < 0 or > 9999999)
                throw new PdmRuleException("项目流水必须为0到99999，序列流水必须为0到9999999。");
            return Results.Ok(await repository.AdvanceOrganizationCountersAsync(
                organizationId, request.CurrentProjectSequence, request.CurrentSerialSequence, cancellationToken));
        });

        api.MapGet("/projects/numbering/preview", async (Guid organizationId, string projectTypeCode, int? childCount,
            HttpContext context, PdmWorkflowService workflow, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            context.Response.Headers.CacheControl = "no-store";
            return Results.Ok(await workflow.PreviewNewProjectCodesAsync(organizationId, projectTypeCode, childCount ?? 0,
                actor, role, cancellationToken));
        });

        api.MapGet("/projects/{projectId:guid}/children/numbering/preview", async (Guid projectId, int? childCount,
            HttpContext context, PdmWorkflowService workflow, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            context.Response.Headers.CacheControl = "no-store";
            return Results.Ok(await workflow.PreviewSubprojectCodesAsync(projectId, childCount ?? 0, actor, role, cancellationToken));
        });

        api.MapPost("/projects/history/import", async (Guid organizationId, bool? preview, IFormFile file, HttpContext context,
            PdmWorkflowService workflow, CancellationToken ct) =>
        {
            if (file.Length is < 1 or > HistoricalProjectImport.MaximumFileBytes ||
                !string.Equals(Path.GetExtension(file.FileName), ".xlsx", StringComparison.OrdinalIgnoreCase))
                throw new PdmRuleException("请选择不超过5 MB的Excel（.xlsx）文件。");
            var (actor, role) = CurrentUser(context.User);
            using var input = file.OpenReadStream();
            var result = await workflow.ImportHistoricalProjectsAsync(organizationId, () => HistoricalProjectWorkbook.Read(input, ct),
                preview != false, actor, role, ct);
            return Results.Ok(new
            {
                result.Created,
                Rows = result.Projects.Select(project => new
                {
                    project.Code, project.Name, project.ProjectAlias, project.DeviceModel, project.SerialNumbers,
                    project.CustomerName, project.SignedDate, project.DeliveryDate, project.HistoricalUpdatedDate, project.HistoricalRemarks,
                    IsSubproject = project.ParentProjectId.HasValue
                }).ToArray()
            });
        }).WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(HistoricalProjectImport.MaximumFileBytes + 65536))
          .DisableAntiforgery();

        api.MapPost("/projects", async (CreateProjectRequest request, HttpContext context, PdmWorkflowService workflow,
            DingTalkConfigurationService dingTalk, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            var project = await workflow.CreateNumberedProjectAsync(
                new CreateNumberedProjectCommand(
                    request.OrganizationId,
                    request.ProjectTypeCode,
                    request.EquipmentTypeCode,
                    request.CustomerId,
                    request.Name,
                    request.ProjectAlias,
                    request.SignedDate,
                    request.Quantity,
                    actor,
                    string.Empty,
                    string.Empty,
                    request.BomItemCategoryCode)
                {
                    Children = request.Children?.Select(item => item ?? new CreateSubprojectItem(string.Empty, null, 0)).ToArray() ?? []
                },
                actor,
                role,
                cancellationToken);
            await dingTalk.EnsureProjectBindingCommandAsync(project.Id, cancellationToken, project);
            return Results.Created($"/api/projects/{project.Id}", project);
        });

        api.MapPost("/projects/{projectId:guid}/copy-preview", async (
            Guid projectId,
            CopyProjectContentRequest request,
            HttpContext context,
            ProjectCopyService service,
            CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(await service.PreviewAsync(request.SourceProjectId, projectId,
                new(request.CopyModels, request.CopyDrawings, request.CopyBom, request.CopyValidationItems, request.FolderIds),
                actor, role, cancellationToken));
        });

        api.MapPost("/projects/{projectId:guid}/copy", async (
            Guid projectId,
            CopyProjectContentRequest request,
            HttpContext context,
            ProjectCopyService service,
            CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(await service.ExecuteAsync(request.SourceProjectId, projectId,
                new(request.CopyModels, request.CopyDrawings, request.CopyBom, request.CopyValidationItems, request.FolderIds,
                    request.PlannedOutsideReviewToken, request.PlannedOutsideConfirmations, request.DesignReviewToken),
                actor, role, cancellationToken));
        });

        api.MapPost("/projects/{projectId:guid}/children", async (Guid projectId, CreateSubprojectRequest request, HttpContext context, PdmWorkflowService workflow, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            if (request.Items is not null)
            {
                var items = request.Items.Select(item => item ?? new CreateSubprojectItem(string.Empty, null, 0)).ToArray();
                var children = await workflow.CreateSubprojectsAsync(new(projectId, items), actor, role, cancellationToken);
                return Results.Created($"/api/projects/{projectId}/children", children);
            }
            var project = await workflow.CreateSubprojectAsync(
                new CreateSubprojectCommand(projectId, request.Name ?? string.Empty, request.ProjectAlias, request.Quantity, EquipmentTypeCode: request.EquipmentTypeCode),
                actor,
                role,
                cancellationToken);
            return Results.Created($"/api/projects/{project.Id}", project);
        });

        api.MapPut("/projects/{projectId:guid}/details", async (Guid projectId, UpdateProjectDetailsRequest request, HttpContext context, PdmWorkflowService workflow, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(await workflow.UpdateProjectDetailsAsync(projectId, new(
                request.OrganizationId,
                request.ProjectTypeCode,
                request.EquipmentTypeCode,
                request.CustomerId,
                request.Name,
                request.ProjectAlias,
                request.SignedDate,
                request.Quantity) { Expected = request.Expected, Children = request.Children, NewChildren = request.NewChildren }, actor, role, cancellationToken));
        });

        api.MapDelete("/projects/{projectId:guid}", async (Guid projectId, HttpContext context, IPdmRepository repository, PdmWorkflowService workflow, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            if (!await repository.HasUserPermissionAsync(actor, role, PermissionCodes.ProjectDelete, cancellationToken)) return Results.Forbid();
            var project = await workflow.DeleteProjectAsync(projectId, actor, role, cancellationToken);
            return Results.Ok(new { project.Id, project.Code });
        });

        api.MapGet("/projects/{projectId:guid}", async (Guid projectId, HttpContext context, IPdmRepository repository, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            if (!await repository.HasUserPermissionAsync(actor, role, PermissionCodes.ProjectView, cancellationToken)) return Results.Forbid();
            var project = await repository.FindProjectForUserAsync(projectId, actor, role, cancellationToken);
            return project is null ? Results.NotFound() : Results.Ok(project);
        });

        api.MapPut("/projects/{projectId:guid}/execution-unit", async (Guid projectId, UpdateProjectExecutionUnitRequest request, HttpContext context, PdmWorkflowService workflow, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(await workflow.SetProjectExecutionUnitAsync(projectId, request.ExecutionUnitId, actor, role, cancellationToken));
        });

        api.MapPost("/projects/{projectId:guid}/staffing/claim", async (Guid projectId, HttpContext context, PdmWorkflowService workflow, CancellationToken cancellationToken) =>
        {
            var (actor, _) = CurrentUser(context.User);
            return Results.Ok(await workflow.ClaimMainProjectAsync(projectId, actor, cancellationToken));
        });

        api.MapPut("/projects/{projectId:guid}/staffing", async (Guid projectId, UpdateMainProjectStaffingRequest request, HttpContext context, PdmWorkflowService workflow, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            var designLeads = request.DesignLeads is { Count: > 0 }
                ? request.DesignLeads
                : string.IsNullOrWhiteSpace(request.DesignLead) ? [] : [request.DesignLead];
            return Results.Ok(await workflow.SetMainProjectStaffingAsync(projectId, new(request.PrimaryProjectManager, request.CollaborativeProjectManagers, designLeads), actor, role, cancellationToken));
        });

        api.MapPut("/projects/{projectId:guid}/designers", async (Guid projectId, UpdateChildProjectDesignersRequest request, HttpContext context, PdmWorkflowService workflow, IPdmRepository repository, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            var saved = await workflow.SetChildProjectDesignersAsync(projectId, request.Designers, actor, role, cancellationToken);
            return Results.Ok(await repository.FindProjectForUserAsync(projectId, actor, role, cancellationToken) ?? saved);
        });

        api.MapPut("/projects/{projectId:guid}/phase-owners/{phase?}", async (Guid projectId, string? phase, UpdateProjectPhaseOwnersRequest request, HttpContext context, PdmWorkflowService workflow, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(await workflow.SetProjectPhaseOwnersAsync(projectId, new(request.PhaseOwners, phase), actor, role, cancellationToken));
        });

        api.MapPatch("/projects/{projectId:guid}/phase-owners", async (Guid projectId, UpdateProjectPhaseOwnersRequest request,
            HttpContext context, PdmWorkflowService workflow, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(await workflow.SetProjectPhaseOwnersAsync(projectId, new(request.PhaseOwners, ModifySelected: true), actor, role, cancellationToken));
        });

        api.MapPut("/projects/{projectId:guid}/manager", async (Guid projectId, UpdateChildProjectManagerRequest request, HttpContext context, PdmWorkflowService workflow, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(await workflow.SetChildProjectManagerAsync(projectId, request.ProjectManager, actor, role, cancellationToken));
        });

        api.MapGet("/projects/{projectId:guid}/documents", async (Guid projectId, HttpContext context, IPdmRepository repository, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            if (!await repository.HasProjectContentReadAccessAsync(projectId, actor, role, cancellationToken)) return Results.Forbid();
            var folders = await repository.ListProjectFoldersAsync(projectId, actor, role, cancellationToken);
            var visibleFolderIds = folders.Where(folder => (folder.EffectiveAccess & FolderAccess.View) != 0).Select(folder => folder.Id).ToHashSet();
            var documents = await repository.ListDocumentsAsync(projectId, cancellationToken);
            var drawingReviewLockedIds = await repository.ListActiveDrawingReviewDocumentIdsAsync(projectId, cancellationToken);
            return Results.Ok(await new DocumentOperationAccessService(repository).ApplyAsync(projectId, documents
                .Where(document => document.FolderId is Guid folderId && visibleFolderIds.Contains(folderId))
                .Select(document => document with { DrawingReviewLocked = drawingReviewLockedIds.Contains(document.Id) }), actor, role, cancellationToken));
        });

        api.MapGet("/documents/{documentId:guid}", async (Guid documentId, HttpContext context, IPdmRepository repository, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            var document = await repository.FindDocumentAsync(documentId, cancellationToken);
            if (document is null) return Results.NotFound();
            if (!await repository.HasProjectContentReadAccessAsync(document.ProjectId, actor, role, cancellationToken)
                || !await repository.HasDocumentAccessAsync(documentId, actor, role, FolderAccess.View, cancellationToken)) return Results.Forbid();
            var drawingReviewLockedIds = await repository.ListActiveDrawingReviewDocumentIdsAsync(document.ProjectId, cancellationToken);
            document = document with { DrawingReviewLocked = drawingReviewLockedIds.Contains(document.Id) };
            context.Response.Headers.CacheControl = "no-store";
            return Results.Ok((await new DocumentOperationAccessService(repository).ApplyAsync(document.ProjectId, [document], actor, role, cancellationToken)).Single());
        });

        api.MapGet("/projects/{projectId:guid}/folders", async (Guid projectId, HttpContext context, IPdmRepository repository, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            if (!await repository.HasProjectContentReadAccessAsync(projectId, actor, role, cancellationToken)) return Results.Forbid();
            var folders = await repository.ListProjectFoldersAsync(projectId, actor, role, cancellationToken);
            return Results.Ok(await ProjectFileService.ApplyElectricalDrawingUploadCapabilityAsync(repository, folders, actor, role, cancellationToken));
        });

        api.MapGet("/projects/{projectId:guid}/folder-documents", async (Guid projectId, HttpContext context, IPdmRepository repository, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            if (!await repository.HasProjectContentReadAccessAsync(projectId, actor, role, cancellationToken)) return Results.Forbid();
            var folders = await repository.ListProjectFoldersAsync(projectId, actor, role, cancellationToken);
            var visibleFolderIds = folders.Where(folder => (folder.EffectiveAccess & FolderAccess.View) != 0).Select(folder => folder.Id).ToHashSet();
            var view = context.Request.Headers[PlmHttpContract.DocumentViewHeader].FirstOrDefault()
                ?? context.Request.Headers[PlmHttpContract.LegacyDocumentViewHeader].FirstOrDefault();
            var readableProjects = folders.Where(folder => folder.TargetProjectId.HasValue && visibleFolderIds.Contains(folder.Id))
                .Select(folder => folder.TargetProjectId!.Value).ToHashSet();
            if (view == "workspace")
                return Results.Ok(await WorkspaceDocumentRead.ReadAsync(projectId, visibleFolderIds, readableProjects, actor, role, repository, cancellationToken));
            if (view == "counts")
            {
                var counts = new Dictionary<Guid, long>();
                var readable = readableProjects.ToDictionary(id => id, _ => true);
                foreach (var item in await repository.ListFolderDocumentCountsAsync(projectId, cancellationToken))
                {
                    if (!visibleFolderIds.Contains(item.FolderId)) continue;
                    if (!readable.TryGetValue(item.ProjectId, out var allowed))
                        readable[item.ProjectId] = allowed = await repository.HasProjectReadAccessAsync(item.ProjectId, actor, role, cancellationToken);
                    if (allowed) counts[item.FolderId] = counts.GetValueOrDefault(item.FolderId) + item.Count;
                }
                return Results.Ok(new { documentCounts = counts });
            }
            var folderHeader = context.Request.Headers[PlmHttpContract.FolderIdHeader].FirstOrDefault()
                ?? context.Request.Headers[PlmHttpContract.LegacyFolderIdHeader].FirstOrDefault();
            Guid? selectedFolder = null;
            if (!string.IsNullOrWhiteSpace(folderHeader))
            {
                if (!Guid.TryParse(folderHeader, out var value)) return Results.BadRequest(new { message = "文件夹标识无效，请刷新页面后重试。" });
                if (!visibleFolderIds.Contains(value)) return Results.Forbid();
                selectedFolder = value;
            }
            var documents = selectedFolder.HasValue
                ? await repository.ListFolderDocumentsAsync(projectId, selectedFolder.Value, cancellationToken)
                : await repository.ListProjectTreeDocumentsAsync(projectId, cancellationToken);
            var visible = new List<PdmDocument>();
            var projectAccess = readableProjects.ToDictionary(id => id, _ => true);
            foreach (var document in documents)
            {
                if (document.FolderId is not Guid folderId || !visibleFolderIds.Contains(folderId)) continue;
                if (!projectAccess.TryGetValue(document.ProjectId, out var canRead))
                    projectAccess[document.ProjectId] = canRead = await repository.HasProjectReadAccessAsync(document.ProjectId, actor, role, cancellationToken);
                if (canRead) visible.Add(document);
            }
            return Results.Ok(visible);
        });

        api.MapPut("/projects/{projectId:guid}/folders/{folderId:guid}/permissions", async (Guid projectId, Guid folderId, SaveProjectFolderPermissionsRequest request, HttpContext context, IPdmRepository repository, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            if (!await repository.HasUserPermissionAsync(actor, role, PermissionCodes.FolderSettingsManage, cancellationToken)) return Results.Forbid();
            var permissions = request.Permissions.Select(item => new SaveFolderPermissionCommand(item.PrincipalType, item.PrincipalKey, item.Access)).ToArray();
            var folders = await repository.SetProjectFolderPermissionsAsync(projectId, folderId, permissions, actor, role, cancellationToken);
            return Results.Ok(await ProjectFileService.ApplyElectricalDrawingUploadCapabilityAsync(repository, folders, actor, role, cancellationToken));
        });

        api.MapGet("/folder-template", async (HttpContext context, IPdmRepository repository, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return !await repository.HasUserPermissionAsync(actor, role, PermissionCodes.FolderSettingsManage, cancellationToken) ? Results.Forbid() : Results.Ok(await repository.ListFolderTemplateAsync(cancellationToken));
        });

        api.MapPut("/folder-template", async (SaveFolderTemplateRequest request, HttpContext context, IPdmRepository repository, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            if (!await repository.HasUserPermissionAsync(actor, role, PermissionCodes.FolderSettingsManage, cancellationToken)) return Results.Forbid();
            var nodes = request.Nodes.Select(node => new SaveFolderTemplateNodeCommand(node.FolderKey, node.Name, node.SortOrder, node.InheritPermissions,
                node.Permissions.Select(item => new SaveFolderPermissionCommand(item.PrincipalType, item.PrincipalKey, item.Access)).ToArray())).ToArray();
            return Results.Ok(await repository.SaveFolderTemplateAsync(nodes, cancellationToken));
        });

        api.MapPost("/projects/{projectId:guid}/documents/register", async (Guid projectId, RegisterDocumentRequest request, HttpContext context, IPdmRepository repository, PdmWorkflowService workflow, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            if (!await repository.HasProjectContentReadAccessAsync(projectId, actor, role, cancellationToken)) return Results.Forbid();
            return Results.Ok(await workflow.RegisterDocumentAsync(
                new RegisterDocumentCommand(projectId, request.DrawingNumber, request.Name, request.FileName, request.Kind, request.FolderId, request.RelatedModelDocumentId, request.SourceSha256, request.AllowDuplicateContent, request.DuplicateReason),
                actor,
                role,
                cancellationToken));
        });

        api.MapPost("/projects/{projectId:guid}/documents/registration-preflight", async (Guid projectId, DocumentRegistrationPreflightRequest request, HttpContext context, PdmWorkflowService workflow, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            var candidates = (request.Candidates ?? Array.Empty<DocumentRegistrationCandidateRequest>())
                .Select(candidate => new DocumentRegistrationCandidate(candidate.CandidateKey, candidate.FileName, candidate.Kind, candidate.SourceSha256))
                .ToArray();
            return Results.Ok(await workflow.PreflightDocumentRegistrationAsync(projectId, candidates, actor, role, cancellationToken));
        });

        api.MapGet("/projects/{projectId:guid}/document-relations", async (Guid projectId, HttpContext context, IPdmRepository repository, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            if (!await repository.HasProjectContentReadAccessAsync(projectId, actor, role, cancellationToken)) return Results.Forbid();
            return Results.Ok(await repository.ListDocumentRelationsAsync(projectId, cancellationToken));
        });

        api.MapPost("/documents/version-verifications", async (DocumentVersionVerificationBatchRequest request,
            HttpContext context, PdmWorkflowService workflow, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            context.Response.Headers.CacheControl = "no-store";
            return Results.Ok(await workflow.VerifyDocumentVersionsAsync(request.Documents, actor, role, cancellationToken));
        });

        api.MapGet("/documents/{documentId:guid}/versions", async (Guid documentId, int? take, HttpContext context, IPdmRepository repository, PdmWorkflowService workflow, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            await workflow.AuditVersionReadAsync(documentId, Guid.Empty, actor, role, "document.version.list", cancellationToken);
            var versions = await repository.ListDocumentVersionsAsync(documentId, cancellationToken, take);
            return Results.Ok(versions);
        });

        api.MapPost("/documents/{documentId:guid}/assembly-preview", async (Guid documentId, HttpContext context,
            IPdmRepository repository, PdmWorkflowService workflow, IAssemblyPreviewConverter converter, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            var manifest = await workflow.CreateControlledOpenManifestAsync(documentId, null, false, false, actor, role, cancellationToken);
            var project = await repository.FindProjectAsync(manifest.ProjectId, cancellationToken)
                ?? throw new PdmNotFoundException("装配项目不存在。");
            var preview = await converter.GenerateAssemblyAsync(manifest, project, cancellationToken, actor);
            context.Response.Headers.CacheControl = "no-store";
            context.Response.Headers[PlmHttpContract.PreviewVersionHeader] = preview.VersionId.ToString("D");
            context.Response.Headers[PlmHttpContract.PreviewSha256Header] = preview.Sha256;
            context.Response.Headers[PlmHttpContract.LegacyPreviewVersionHeader] = context.Response.Headers[PlmHttpContract.PreviewVersionHeader];
            context.Response.Headers[PlmHttpContract.LegacyPreviewSha256Header] = context.Response.Headers[PlmHttpContract.PreviewSha256Header];
            return Results.File(preview.Path, "application/octet-stream", "preview.easm");
        });

        api.MapGet("/documents/{documentId:guid}/preview-source-version", async (Guid documentId, Guid? versionId, HttpContext context, IPdmRepository repository, PdmWorkflowService workflow, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            await workflow.AuditVersionReadAsync(documentId, Guid.Empty, actor, role, "document.version.preview-source", cancellationToken);
            var versions = await repository.ListDocumentVersionsAsync(documentId, cancellationToken);
            var version = versionId.HasValue
                ? versions.SingleOrDefault(item => item.Id == versionId.Value)
                : versions.OrderByDescending(item => item.CreatedAt).FirstOrDefault();
            if (version is null)
            {
                return Results.NotFound(new
                {
                    detail = versionId.HasValue
                        ? "图纸审核绑定的版本不存在，不能继续审核。"
                        : "该图档已登记，但尚未提交首个存档版本。装配体中可见的可能只是SolidWorks缓存几何，不是可下载的源文件；请从原始工作目录找回文件后完成首次存档。"
                });
            }

            return Results.Ok(new DocumentPreviewSourceVersionResponse(
                version.Id,
                version.FileLength,
                version.Sha256,
                version.CreatedAt));
        });

        api.MapGet("/documents/{documentId:guid}/versions/{versionId:guid}", async (Guid documentId, Guid versionId, HttpContext context, IPdmRepository repository, PdmWorkflowService workflow, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            var version = await repository.FindDocumentVersionAsync(documentId, versionId, cancellationToken);
            if (version is null) return Results.NotFound();
            await workflow.AuditVersionReadAsync(documentId, versionId, actor, role, "document.version.view", cancellationToken);
            return Results.Ok(version);
        });

        api.MapGet("/documents/{documentId:guid}/versions/{versionId:guid}/file", async (Guid documentId, Guid versionId, bool download, Guid? nativeIsolationSnapshotId, bool? preferNativeIsolation, HttpContext context, IPdmRepository repository, IFileStorage storage, PdmWorkflowService workflow, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            var document = await repository.FindDocumentAsync(documentId, cancellationToken);
            var version = await repository.FindDocumentVersionAsync(documentId, versionId, cancellationToken);
            if (document is null || version is null) return Results.NotFound();
            var project = await repository.FindProjectAsync(document.ProjectId, cancellationToken);
            if (project is null) return Results.NotFound();
            await workflow.AuditVersionReadAsync(documentId, versionId, actor, role, download ? "document.version.download" : "document.version.read", cancellationToken);
            var nativeFile = new StoredFile(version.StorageRelativePath, version.FileLength, version.Sha256, version.CreatedAt);
            if (!nativeIsolationSnapshotId.HasValue && preferNativeIsolation == true)
                nativeIsolationSnapshotId = (await repository.ListNativeReferenceIndexesAsync(project.Id, cancellationToken))
                    .Where(index => index.DocumentId == documentId).Select(index => index.NativeIsolation)
                    .FirstOrDefault(copy => copy != null && copy.SourceVersionId == version.Id
                        && string.Equals(copy.SourceSha256, version.Sha256, StringComparison.OrdinalIgnoreCase))?.ReferenceSnapshotId;
            if (nativeIsolationSnapshotId.HasValue)
            {
                var snapshot = await repository.FindReferenceSnapshotAsync(nativeIsolationSnapshotId.Value, cancellationToken);
                var isolated = snapshot?.Root.NativeIsolation;
                if (snapshot == null || snapshot.ProjectId != project.Id || snapshot.RootDocumentId != documentId || isolated == null
                    || isolated.ReferenceSnapshotId != snapshot.SnapshotId || isolated.SourceVersionId != version.Id
                    || isolated.PolicyVersion != 1 || !string.Equals(isolated.SourceSha256, version.Sha256, StringComparison.OrdinalIgnoreCase))
                    return Results.BadRequest(new { message = "独立原生副本与请求的项目、图档或来源版本不一致。" });
                nativeFile = new StoredFile(isolated.RelativePath, isolated.Length, isolated.Sha256, version.CreatedAt);
                context.Response.Headers["X-UPLM-Native-Source-Sha256"] = version.Sha256;
                context.Response.Headers["X-UPLM-Native-Source-Length"] = version.FileLength.ToString(System.Globalization.CultureInfo.InvariantCulture);
                context.Response.Headers["X-UPLM-Native-Content-Sha256"] = isolated.Sha256;
                context.Response.Headers["X-UPLM-Native-Content-Length"] = isolated.Length.ToString(System.Globalization.CultureInfo.InvariantCulture);
                context.Response.Headers["X-UPLM-Native-Snapshot-Id"] = snapshot.SnapshotId.ToString("D");
            }
            await storage.VerifyVersionReadAsync(project, nativeFile, cancellationToken);
            var path = StorageLocationPolicy.ResolveUnder(project.VaultLocation, nativeFile.RelativePath);
            var stream = await storage.OpenReadAsync(path, cancellationToken);
            return Results.File(stream, "application/octet-stream", download ? document.FileName : null, enableRangeProcessing: true);
        });

        api.MapGet("/documents/{documentId:guid}/versions/{versionId:guid}/preview", async (Guid documentId, Guid versionId, HttpContext context, IPdmRepository repository, IFileStorage storage, PdmWorkflowService workflow, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            var document = await repository.FindDocumentAsync(documentId, cancellationToken);
            var version = await repository.FindDocumentVersionAsync(documentId, versionId, cancellationToken);
            if (document is null || version?.Preview is null) return Results.NotFound();
            if (document.Kind == DocumentKind.Drawing && version.Status == DocumentVersionStatus.Released
                && version.SourceVersionId.HasValue)
            {
                var source = await repository.FindDocumentVersionAsync(documentId, version.SourceVersionId.Value, cancellationToken);
                var legacy = source is null || string.Equals(source.StorageRelativePath, version.StorageRelativePath, StringComparison.OrdinalIgnoreCase);
                if (!legacy && !string.Equals(version.Preview.SourceSha256, version.Sha256, StringComparison.OrdinalIgnoreCase))
                    return Results.NotFound();
            }
            var project = await repository.FindProjectAsync(document.ProjectId, cancellationToken);
            if (project is null) return Results.NotFound();
            await workflow.AuditVersionReadAsync(documentId, versionId, actor, role, "document.preview.read", cancellationToken);
            await storage.VerifyPreviewFileAsync(project, version.Preview, cancellationToken);
            var path = StorageLocationPolicy.ResolveUnder(project.VaultLocation, version.Preview.StorageRelativePath);
            var stream = await storage.OpenReadAsync(path, cancellationToken);
            var contentType = version.Preview.Format == DocumentPreviewFormat.Pdf ? "application/pdf" : "model/step";
            return Results.File(stream, contentType, enableRangeProcessing: true);
        });

        api.MapGet("/production-drawings", async (bool includeHistory, Guid? projectId, bool? indexOnly, bool? compact, HttpContext context, ProductionDrawingService drawings, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            if (indexOnly == true) return Results.Ok(await drawings.ListIndexAsync(actor, role, includeHistory, cancellationToken));
            var items = await drawings.ListAsync(actor, role, includeHistory, projectId, cancellationToken);
            if (compact == true) return Results.Ok(items.Select(item => item.ForTable()));
            return Results.Ok(items);
        });

        api.MapGet("/production-drawings/{versionId:guid}", async (Guid versionId, Guid? releasePackageId, Guid? deliveryId, HttpContext context, ProductionDrawingService drawings, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            var item = (await drawings.ListAsync(actor, role, true, null, cancellationToken))
                .FirstOrDefault(value => value.VersionId == versionId && value.MatchesDelivery(releasePackageId, deliveryId));
            return item is null ? Results.NotFound() : Results.Ok(item);
        });

        api.MapGet("/production-drawings/{documentId:guid}/versions/{versionId:guid}/preview", async (
            Guid documentId, Guid versionId, Guid? releasePackageId, Guid? deliveryId, Guid? modelDocumentId, Guid? modelVersionId, HttpContext context,
            ProductionDrawingService drawings, IPdmRepository repository, IFileStorage storage,
            PdmWorkflowService workflow, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            var document = await repository.FindDocumentAsync(documentId, cancellationToken);
            if (document?.Kind != DocumentKind.Drawing) return Results.BadRequest(new { detail = "请选择正式生产图纸。" });
            await drawings.RequireDownloadAsync(document.ProjectId, actor, cancellationToken);
            await workflow.AuditVersionReadAsync(documentId, versionId, actor, role, "document.production.download", cancellationToken);
            var version = await drawings.EnsureProductionUseAllowedAsync(documentId, versionId, cancellationToken);
            var project = await repository.FindProjectAsync(document.ProjectId, cancellationToken);
            if (project is null) return Results.NotFound();
            var item = (await drawings.ListAsync(actor, role, true, project.Id, cancellationToken))
                .FirstOrDefault(value => value.DocumentId == documentId && value.VersionId == versionId
                    && value.MatchesDelivery(releasePackageId, deliveryId));
            if (item is null) return Results.NotFound();
            ProductionDrawingService.RequireHistoryAcknowledgement(item, releasePackageId.HasValue &&
                context.Request.Query["historyConfirmed"] == "true");
            var deliveryPackage = await repository.FindReleasePackageAsync(item.ReleasePackageId, cancellationToken);
            if (deliveryPackage is null) throw new PdmConflictException("生产图纸的发布包已不存在，已停止下载。");
            version = ProductionDrawingService.DeliveryVersion(deliveryPackage, item, version);
            var expectedFormat = DocumentPreviewFormat.Pdf;
            if (modelDocumentId.HasValue || modelVersionId.HasValue)
            {
                var model = item.ModelFiles.FirstOrDefault(value => value.DocumentId == modelDocumentId && value.VersionId == modelVersionId);
                if (!modelDocumentId.HasValue || !modelVersionId.HasValue || model is null)
                    return Results.BadRequest(new { detail = "所选三维模型不属于该图纸的同一发布包。" });
                await workflow.AuditVersionReadAsync(modelDocumentId.Value, modelVersionId.Value, actor, role, "document.production.download", cancellationToken);
                version = await drawings.EnsureProductionModelAllowedAsync(item.ReleasePackageId, modelDocumentId.Value, modelVersionId.Value, cancellationToken);
                if (!model.StepReady)
                    throw new PdmConflictException("同包正式 STEP 尚未就绪或已经作废，下载已停止。");
                expectedFormat = DocumentPreviewFormat.Step;
            }
            else if (!item.PdfReady)
                throw new PdmConflictException("正式 PDF 尚未就绪，不能用旧版替代。");
            if (version.Preview?.Format != expectedFormat)
                throw new PdmConflictException("生产文件格式与正式版本不匹配，请刷新后重试。");
            await storage.VerifyPreviewFileAsync(project, version.Preview, cancellationToken);
            await drawings.EnsureProductionUseAllowedAsync(documentId, versionId, cancellationToken);
            if (modelDocumentId.HasValue)
                await drawings.EnsureProductionModelAllowedAsync(item.ReleasePackageId, modelDocumentId.Value, modelVersionId!.Value, cancellationToken);
            await drawings.RecheckDeliveryAsync([item], actor, role, project.Id, cancellationToken);
            var path = StorageLocationPolicy.ResolveUnder(project.VaultLocation, version.Preview.StorageRelativePath);
            var stream = await storage.OpenReadAsync(path, cancellationToken);
            context.Response.Headers.CacheControl = "no-store";
            return Results.File(stream, expectedFormat == DocumentPreviewFormat.Pdf ? "application/pdf" : "model/step", enableRangeProcessing: true);
        });

        api.MapPost("/projects/{projectId:guid}/production-drawings/archive", async (
            Guid projectId, ProductionDrawingArchiveRequest request, HttpContext context, ProductionDrawingService drawings,
            IPdmRepository repository, IFileStorage storage, PdmWorkflowService workflow,
            IOptions<PdmStorageOptions> storageOptions, TimeProvider timeProvider, StockedMaterialQueryService stockedMaterials, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            var project = await repository.FindProjectAsync(projectId, cancellationToken);
            if (project is null) return Results.NotFound();
            if (!await repository.HasProjectContentReadAccessAsync(projectId, actor, role, cancellationToken)) return Results.Forbid();
            await drawings.RequireDownloadAsync(projectId, actor, cancellationToken);
            var ids = (request.VersionIds ?? []).Where(id => id != Guid.Empty).Distinct().ToArray();
            var selections = (request.Items ?? []).Distinct().ToArray();
            var count = selections.Length > 0 ? selections.Length : ids.Length;
            if (count == 0 || count > 200) return Results.BadRequest(new { detail = "请选择 1–200 张正式图纸。" });
            if (request.Format is not ("Pdf" or "Step")) return Results.BadRequest(new { detail = "下载格式只能是 PDF 或正式 STEP。" });
            var available = await drawings.ListAsync(actor, role, true, projectId, cancellationToken);
            var chosen = selections.Length > 0
                ? selections.Select(selection => available.FirstOrDefault(item => item.MatchesDelivery(selection.ReleasePackageId, selection.DeliveryId)
                    && item.DocumentId == selection.DocumentId && item.VersionId == selection.VersionId)).ToArray()
                : ids.Select(id => available.FirstOrDefault(item => item.VersionId == id && !item.MaterialCopyBomItemId.HasValue)).ToArray();
            if (chosen.Any(item => item is null)) return Results.BadRequest(new { detail = "所选发布包图纸已作废、已删除或无法访问，不能用于生产。" });
            var items = chosen.Select(item => item!).ToArray();
            for (var i = 0; i < items.Length; i++)
                ProductionDrawingService.RequireHistoryAcknowledgement(items[i], selections.Length > 0 && selections[i].HistoryConfirmed);
            static string ArchivePackage(ProductionDrawingItem row) =>
                (row.IsCurrent ? "" : "历史版-") + SafeArchiveSegment(row.ReleasePackageNumber);
            var documentIds = items.Select(item => item.DocumentId);
            if (request.Format == "Step")
                documentIds = documentIds.Concat(items.SelectMany(item => item.ModelFiles.Select(model => model.DocumentId)));
            foreach (var batch in documentIds.Distinct().Chunk(100))
            {
                var accessible = await repository.GetReadableDocumentProjectsAsync(batch, actor, role, cancellationToken,
                    FolderAccess.View | FolderAccess.Download);
                if (accessible.Count != batch.Length) return Results.Forbid();
            }
            foreach (var item in items)
                await drawings.EnsureProductionUseAllowedAsync(item.DocumentId, item.VersionId, cancellationToken);
            var archiveEntries = new ProductionArchiveEntries();
            if (request.Format == "Pdf" && items.Any(item => !item.PdfReady))
                return Results.BadRequest(new { detail = "所选图纸中有 PDF 待转换，不能用旧版替代。" });
            if (request.Format == "Step" && items.Any(item => item.ModelFiles.Count == 0
                || item.ModelFiles.Any(model => !model.StepReady || !model.VersionId.HasValue)))
                return Results.BadRequest(new { detail = "所选图纸存在未关联同包三维模型或 STEP 待转换项，不能用 SolidWorks 源文件替代。" });

            var tempRoot = StorageLocationPolicy.Normalize(storageOptions.Value.UploadTempRoot);
            Directory.CreateDirectory(tempRoot);
            var archivePath = Path.Combine(tempRoot, $"production-drawings-{Guid.NewGuid():N}.zip");
            var stream = new FileStream(archivePath, FileMode.Create, FileAccess.ReadWrite, FileShare.None, 128 * 1024, FileOptions.DeleteOnClose);
            try
            {
                using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
                {
                    foreach (var packageItems in items.GroupBy(item => item.ReleasePackageId))
                    {
                        var bomItems = packageItems.SelectMany(item => item.BomItems).DistinctBy(item => item.Id).ToArray();
                        var quantities = packageItems.SelectMany(item => item.BomQuantities).DistinctBy(item => item.MaterialKey).ToArray();
                        if (bomItems.Length == 0)
                            throw new PdmRuleException("所选图纸缺少发布包冻结的BOM数据，无法下载对应BOM，请刷新后重试。");
                        var firstDrawing = packageItems.First();
                        var packageNumber = packageItems.Any(row => row.IsCurrent != firstDrawing.IsCurrent)
                            ? "含历史版-" + SafeArchiveSegment(firstDrawing.ReleasePackageNumber)
                            : ArchivePackage(firstDrawing);
                        var bomEntry = archive.CreateEntry($"{packageNumber}/{packageNumber}-BOM.xlsx", CompressionLevel.Fastest);
                        await using var bomTarget = bomEntry.Open();
                        var packageProject = await repository.FindProjectAsync(packageItems.First().ProjectId, cancellationToken) ?? project;
                        var main = await repository.FindProjectAsync(packageProject.RootProjectId ?? packageProject.ParentProjectId ?? packageProject.Id, cancellationToken) ?? packageProject;
                        var directory = await repository.GetOrganizationDirectoryAsync(cancellationToken);
                        var metadata = ProjectWorkbookMetadata.ForProject(packageProject, main, directory, "发布包BOM清单", "发布包版本", packageNumber,
                            timeProvider.GetUtcNow().ToOffset(TimeSpan.FromHours(8)), actor, "选中图纸 · 发布冻结BOM");
                        var package = (await repository.ListReleasePackagesAsync(packageProject.Id, cancellationToken)).FirstOrDefault(item => item.Id == packageItems.Key);
                        if (package is not null) metadata = metadata with {
                            Fields = metadata.Fields.Select(field => field.Key == "整套数量" ? new KeyValuePair<string, string>(field.Key, package.SetSelection?.Configuration is { } batch ? $"{batch.Name} · V{batch.Revision} · 本批{package.SetSelection.ReleaseSets}套" : package.SetSelection?.DemandQuantities is not null ? "按物料发布" : $"{Math.Max(1, package.WholeSetMultiplier)}套") : field).ToArray(),
                            Notes = $"发布日期：{package.PublishedAt?.ToOffset(TimeSpan.FromHours(8)).ToString("yyyy-MM-dd") ?? "未发布"}" };
                        var displayedItems = package is null ? bomItems : BomDrawingRevision.ForPackage(bomItems, package);
                        var stockPlans = await stockedMaterials.ListBusinessPlansAsync(packageProject.OrganizationId, cancellationToken);
                        await bomTarget.WriteAsync(MaterialStockWorkbook.Apply(ProjectWorkbookHeader.Apply(BomWorkbook.WriteProductionRelease(displayedItems, quantities), metadata), stockPlans), cancellationToken);
                    }
                    foreach (var item in items)
                    {
                        if (request.Format == "Pdf")
                        {
                            var version = await drawings.EnsureProductionUseAllowedAsync(item.DocumentId, item.VersionId, cancellationToken);
                            var deliveryPackage = await repository.FindReleasePackageAsync(item.ReleasePackageId, cancellationToken);
                            if (deliveryPackage is null) throw new PdmConflictException("生产图纸的发布包已不存在，已停止下载。");
                            version = ProductionDrawingService.DeliveryVersion(deliveryPackage, item, version);
                            var preview = version.Preview;
                            if (preview?.Format != DocumentPreviewFormat.Pdf)
                                throw new PdmRuleException("所选图纸中有 PDF 待转换，不能用旧版替代。");
                            await workflow.AuditVersionReadAsync(item.DocumentId, item.VersionId, actor, role, "document.production.download", cancellationToken);
                            await storage.VerifyPreviewFileAsync(project, preview, cancellationToken);
                            var entryName = archiveEntries.Add(item.ReleasePackageId, item.DeliveryId, item.VersionId,
                                $"{ArchivePackage(item)}/{SafeArchiveSegment(item.DrawingNumber)}", ".pdf");
                            if (entryName is null) continue;
                            var entry = archive.CreateEntry(entryName, CompressionLevel.Fastest);
                            await using var target = entry.Open();
                            await using var source = await storage.OpenReadAsync(StorageLocationPolicy.ResolveUnder(project.VaultLocation, preview.StorageRelativePath), cancellationToken);
                            await source.CopyToAsync(target, cancellationToken);
                            continue;
                        }

                        foreach (var model in item.ModelFiles)
                        {
                            var modelDocument = await repository.FindDocumentAsync(model.DocumentId, cancellationToken);
                            var modelVersion = model.VersionId.HasValue
                                ? await drawings.EnsureProductionModelAllowedAsync(item.ReleasePackageId, model.DocumentId, model.VersionId.Value, cancellationToken)
                                : null;
                            if (modelDocument is null || modelVersion is null)
                                throw new PdmConflictException($"三维模型 {model.DrawingNumber} 的正式 STEP 不存在，下载已停止。");
                            var preview = modelVersion.Preview;
                            if (modelDocument.Kind is not (DocumentKind.Assembly or DocumentKind.Part)
                                || preview?.Format != DocumentPreviewFormat.Step
                                || !string.Equals(preview.SourceSha256, modelVersion.Sha256, StringComparison.OrdinalIgnoreCase))
                                throw new PdmConflictException($"三维模型 {model.DrawingNumber} 的正式 STEP 与发布包不匹配，下载已停止。");

                            await workflow.AuditVersionReadAsync(model.DocumentId, model.VersionId!.Value, actor, role, "document.production.download", cancellationToken);
                            await storage.VerifyPreviewFileAsync(project, preview, cancellationToken);
                            var entryName = archiveEntries.Add(item.ReleasePackageId, model.DocumentId, model.VersionId.Value,
                                $"{ArchivePackage(item)}/{SafeArchiveSegment(model.DrawingNumber)}", ".step");
                            if (entryName is null) continue;
                            var entry = archive.CreateEntry(entryName, CompressionLevel.Fastest);
                            await using var target = entry.Open();
                            await using var source = await storage.OpenReadAsync(StorageLocationPolicy.ResolveUnder(project.VaultLocation, preview.StorageRelativePath), cancellationToken);
                            await source.CopyToAsync(target, cancellationToken);
                        }
                    }
                }
                await drawings.RequireDownloadAsync(projectId, actor, cancellationToken);
                await drawings.RecheckDeliveryAsync(items, actor, role, projectId, cancellationToken);
                // 打包期间可能有人作废图纸；交付前重新核对，避免发送已失效的整包。
                foreach (var item in items)
                {
                    await drawings.EnsureProductionUseAllowedAsync(item.DocumentId, item.VersionId, cancellationToken);
                    if (request.Format == "Step")
                        foreach (var model in item.ModelFiles)
                            await drawings.EnsureProductionModelAllowedAsync(item.ReleasePackageId, model.DocumentId, model.VersionId!.Value, cancellationToken);
                }
            }
            catch
            {
                await stream.DisposeAsync();
                throw;
            }
            stream.Position = 0;
            context.Response.Headers.CacheControl = "no-store";
            return Results.Stream(stream, "application/zip", $"生产图纸-{(request.Format == "Pdf" ? "PDF" : "STEP")}-{SafeArchiveSegment(project.Code)}-{timeProvider.GetLocalNow():yyyyMMdd-HHmmss}.zip");
        });

        api.MapPut("/production-drawings/{releasePackageId:guid}/{documentId:guid}/delivery", async (
            Guid releasePackageId, Guid documentId, UpdateDrawingDeliveryRequest request,
            HttpContext context, ProductionDrawingService drawings, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(await drawings.UpdateDeliveryAsync(releasePackageId, documentId,
                new DrawingDeliveryOverride(request.Priority, request.RequiredOn), actor, role, cancellationToken));
        });

        api.MapGet("/documents/{documentId:guid}/versions/{versionId:guid}/markup", async (Guid documentId, Guid versionId, HttpContext context, IPdmRepository repository, PdmWorkflowService workflow, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            var document = await repository.FindDocumentAsync(documentId, cancellationToken);
            var version = await repository.FindDocumentVersionAsync(documentId, versionId, cancellationToken);
            if (document is null || version is null) return Results.NotFound();
            if (!await repository.HasProjectContentReadAccessAsync(document.ProjectId, actor, role, cancellationToken)) return Results.Forbid();
            var project = await repository.FindProjectAsync(document.ProjectId, cancellationToken);
            if (project is null) return Results.NotFound();
            var path = StorageLocationPolicy.ResolveUnder(project.VaultLocation, Path.Combine(".markups", documentId.ToString("N"), versionId.ToString("N"), "review.markup"));
            if (!File.Exists(path)) return Results.NotFound();
            await workflow.AuditVersionReadAsync(documentId, versionId, actor, role, "document.markup.read", cancellationToken);
            return Results.File(path, "application/octet-stream", enableRangeProcessing: true);
        });

        api.MapPut("/documents/{documentId:guid}/versions/{versionId:guid}/markup", async (Guid documentId, Guid versionId, HttpRequest request, HttpContext context, IPdmRepository repository, TimeProvider timeProvider, CancellationToken cancellationToken) =>
        {
            const long maximumMarkupLength = 50L * 1024 * 1024;
            var (actor, role) = CurrentUser(context.User);
            var document = await repository.FindDocumentAsync(documentId, cancellationToken);
            var version = await repository.FindDocumentVersionAsync(documentId, versionId, cancellationToken);
            if (document is null || version is null) return Results.NotFound();
            if (!await repository.HasProjectContentReadAccessAsync(document.ProjectId, actor, role, cancellationToken)
                || !await repository.HasUserPermissionAsync(actor, role, PermissionCodes.DrawingReviewAnnotate, cancellationToken)) return Results.Forbid();
            if (request.ContentLength is > maximumMarkupLength) return Results.BadRequest(new { detail = "批注文件不能超过50MB。" });
            var project = await repository.FindProjectAsync(document.ProjectId, cancellationToken);
            if (project is null) return Results.NotFound();

            var path = StorageLocationPolicy.ResolveUnder(project.VaultLocation, Path.Combine(".markups", documentId.ToString("N"), versionId.ToString("N"), "review.markup"));
            var directory = Path.GetDirectoryName(path) ?? throw new InvalidOperationException("批注存储目录无效。");
            Directory.CreateDirectory(directory);
            var temporaryPath = Path.Combine(directory, $"review-{Guid.NewGuid():N}.upload");
            long length = 0;
            try
            {
                await using (var output = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 128 * 1024, FileOptions.Asynchronous))
                {
                    var buffer = new byte[128 * 1024];
                    int read;
                    while ((read = await request.Body.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken)) > 0)
                    {
                        length += read;
                        if (length > maximumMarkupLength) throw new PdmRuleException("批注文件不能超过50MB。");
                        await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                    }
                    await output.FlushAsync(cancellationToken);
                }
                if (length == 0) throw new PdmRuleException("批注文件不能为空。");
                File.Move(temporaryPath, path, true);
            }
            finally
            {
                if (File.Exists(temporaryPath)) File.Delete(temporaryPath);
            }

            await repository.AppendAuditAsync(new AuditEntry(Guid.NewGuid(), timeProvider.GetUtcNow(), actor, "document.markup.save", nameof(DocumentVersion), versionId.ToString(), $"保存图档批注：{document.FileName}；{length}字节"), cancellationToken);
            return Results.Ok(new { length });
        });

        api.MapPost("/documents/{documentId:guid}/open-manifest", async (Guid documentId, CreateControlledOpenManifestRequest request, HttpContext context, PdmWorkflowService workflow, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(await workflow.CreateControlledOpenManifestAsync(
                documentId,
                request.VersionId,
                request.ReleasedOnly,
                request.ForEdit,
                actor,
                role,
                cancellationToken,
                request.ResolveLegacyReferences,
                request.TreeScopeOnly,
                request.AllowMissingComponents,
                request.UseLatestModelReferences,
                request.IncludeReferenceScopeStamp));
        });

        api.MapGet("/documents/{documentId:guid}/versions/compare", async (Guid documentId, Guid left, Guid right, HttpContext context, PdmWorkflowService workflow, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(await workflow.CompareVersionsAsync(documentId, left, right, actor, role, cancellationToken));
        });

        api.MapPost("/documents/{documentId:guid}/versions/{versionId:guid}/restore", async (Guid documentId, Guid versionId, RestoreVersionRequest request, HttpContext context, PdmWorkflowService workflow, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            var result = await workflow.RestoreVersionAsync(documentId, versionId, actor, role, request.ChangeNote, cancellationToken,
                request.OperationId, request.ExpectedVersionId, request.CheckoutSessionId);
            return Results.Ok(new { document = result.Document, version = result.Version });
        });

        api.MapPost("/documents/{documentId:guid}/versions/publish", async (Guid documentId, PublishDocumentVersionRequest request, HttpContext context, PdmWorkflowService workflow, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(await workflow.PublishVersionAsync(documentId, request.SourceVersionId, request.ReleasePackageId, request.ApprovalTaskId, actor, role, cancellationToken));
        });

        api.MapGet("/projects/{projectId:guid}/reference-tree", async (Guid projectId, HttpContext context, IPdmRepository repository, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            if (!await repository.HasProjectContentReadAccessAsync(projectId, actor, role, cancellationToken)) return Results.Forbid();
            var tree = await repository.GetReferenceTreeAsync(projectId, cancellationToken);
            return tree is null ? Results.NoContent() : Results.Ok(tree);
        });

        api.MapGet("/projects/{projectId:guid}/boms/planned-outside", async (Guid projectId, HttpContext context, IPdmRepository repository, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            if (!await repository.HasProjectContentReadAccessAsync(projectId, actor, role, cancellationToken)) return Results.Forbid();
            var supplements = await repository.ListPublishedSupplementChangesAsync([projectId], cancellationToken);
            if (!supplements.Any(PlannedOutsideReleaseProjection.IsPlannedOutside)) return Results.Ok(Array.Empty<PlannedOutsideBomItem>());

            var access = await ProjectBomAccess.ReadAsync(repository, projectId, actor, cancellationToken);
            var kinds = new[] { BomKind.Standard, BomKind.NonStandard, BomKind.Electrical }.Where(access.CanView);
            var readHistory = repository.ListReleasePackagesAsync(projectId, cancellationToken);
            var boms = await Task.WhenAll(kinds.Select(kind => repository.GetBomAsync(projectId, kind, cancellationToken)));
            var items = boms.SelectMany(rows => rows).Where(item => item.DeletedAt is null).ToArray();
            return Results.Ok(PlannedOutsideReleaseProjection.Build(await readHistory, items)
                .Select(item => new { item.BomItemId, item.Releases }).ToArray());
        });

        api.MapGet("/projects/{projectId:guid}/boms/{kind}", async (Guid projectId, string kind, bool? summary, HttpContext context, IPdmRepository repository, PdmWorkflowService workflow, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            if (!Enum.TryParse<BomKind>(kind, true, out var bomKind))
            {
                return Results.BadRequest(new { message = "BOM类型必须是Standard、NonStandard、Unclassified或Electrical。" });
            }

            var access = await ProjectBomAccess.ReadAsync(repository, projectId, actor, cancellationToken);
            if (!access.CanView(bomKind)) return Results.Forbid();
            string? editBase = null;
            var items = await workflow.GetBomAsync(projectId, bomKind, actor, role, cancellationToken,
                includeFiles: true, captureEditBase: IsBomEditor(context) ? value => editBase = value : null,
                groupSummary: summary == true);
            if (editBase is not null) return Results.Ok(new { items, editBase });
            return Results.Ok(items);
        });

        api.MapPost("/projects/{projectId:guid}/boms/non-standard/copies", async (Guid projectId, CreateBomMaterialCopyRequest request,
            HttpContext context, PdmWorkflowService workflow, CancellationToken ct) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(await workflow.CopyNonStandardMaterialAsync(projectId, request, actor, role, ct));
        });

        api.MapGet("/projects/{projectId:guid}/release-packages/formal-issues/{kind}", async (Guid projectId, BomKind kind, Guid? draftId, bool? longLead,
            HttpContext context, PdmWorkflowService workflow, CancellationToken cancellationToken) =>
        {
            var (actor, _) = CurrentUser(context.User);
            return Results.Ok(await workflow.ReadFormalReleaseIssuesAsync(projectId, kind, draftId, actor, cancellationToken, longLead == true));
        });

        api.MapGet("/bom-entry-options/{projectId:guid}", async (Guid projectId, HttpContext context, IPdmRepository repository, CancellationToken ct) =>
        {
            var (actor, role) = CurrentUser(context.User);
            var companyId = await RequireBomEntryOptionsProjectAsync(repository, projectId, actor, ct);
            var options = await repository.ReadBomEntryOptionsAsync(companyId, ct);
            var canManage = await repository.HasUserPermissionAsync(actor, role, PermissionCodes.BomEntryOptionsManage, ct);
            return Results.Ok(new { options, canManage });
        });
        api.MapPut("/bom-entry-options/{projectId:guid}", async (Guid projectId, BomEntryOptions request, HttpContext context, IPdmRepository repository, CancellationToken ct) =>
        {
            var (actor, role) = CurrentUser(context.User);
            var companyId = await RequireBomEntryOptionsProjectAsync(repository, projectId, actor, ct);
            if (!await repository.HasUserPermissionAsync(actor, role, PermissionCodes.BomEntryOptionsManage, ct))
                throw new UnauthorizedAccessException("当前账号未获得BOM属性候选项维护权限。");
            if (request.Revision is < 0 or long.MaxValue) throw new PdmRuleException("候选项配置版本无效，请重新读取。");
            if (request.MaterialRules is null && request.Revision > 0)
            {
                var previous = await repository.ReadBomEntryOptionsAsync(companyId, ct);
                request = request with { MaterialRules = previous.MaterialRules };
            }
            var saved = await repository.SaveBomEntryOptionsAsync(companyId, BomEntryOptionsRules.Normalize(request), ct);
            await repository.AppendAuditAsync(new(Guid.NewGuid(), DateTimeOffset.UtcNow, actor, "bom.entry-options.update",
                "BomEntryOptions", companyId.ToString(), $"更新BOM属性候选项，配置版本 {saved.Revision}"), ct);
            return Results.Ok(saved);
        });

        api.MapGet("/projects/{projectId:guid}/bom-release-locks", async (Guid projectId, HttpContext context, IPdmRepository repository, CancellationToken ct) =>
        {
            var (actor, _) = CurrentUser(context.User);
            return await BomReviewAccess.ReadAsync(repository, projectId, actor, ct);
        });

        api.MapGet("/projects/{projectId:guid}/bom-classification-check", async (Guid projectId, Guid? rootDocumentId, HttpContext context, PdmWorkflowService workflow, CancellationToken ct) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(await workflow.CheckMechanicalClassificationAsync(projectId, rootDocumentId, actor, role, ct));
        });

        api.MapGet("/projects/{projectId:guid}/bom-source-data", async (Guid projectId, Guid? rootDocumentId, HttpContext context, IPdmRepository repository, PdmWorkflowService workflow, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            var items = await workflow.GetBomSourceDataAsync(projectId, actor, role, cancellationToken, rootDocumentId);
            return Results.Ok(await BomDrawingRevision.CurrentAsync(repository, items, cancellationToken));
        });

        api.MapPut("/projects/{projectId:guid}/boms/{kind}", async (Guid projectId, string kind, bool? includeDraft, bool? summary, ReplaceBomRequest request, HttpContext context, IPdmRepository repository, PdmWorkflowService workflow, MaterialRelationService relations, CancellationToken cancellationToken) =>
        {
            if (!Enum.TryParse<BomKind>(kind, true, out var bomKind) || bomKind is not (BomKind.Standard or BomKind.NonStandard or BomKind.Electrical)) return Results.BadRequest(new { message = "BOM类型必须是Standard、NonStandard或Electrical。" });
            var (actor, role) = CurrentUser(context.User);
            if (!await repository.HasProjectContentReadAccessAsync(projectId, actor, role, cancellationToken)) return Results.Forbid();
            var editor = IsBomEditor(context) || request.EditBase is not null;
            if (editor && string.IsNullOrWhiteSpace(request.EditBase))
                throw new PdmConflictException("缺少 BOM 工作版校验信息，请刷新后重试。");
            Guid[]? createdIds = null;
            BomConfigurationQuantityPreview? confirmedQuantityPreview=null;
            if (request.ConfigurationQuantities is { Count: > 0 })
            {
                if (request.ConfigurationQuantities.Any(change => !change.Confirmed)) throw new PdmRuleException("请先确认配件数量同步变化。");
                var quantitySources=request.ConfigurationQuantities.SelectMany(change=>change.Members.Select(member=>member.MainBomItemId)).ToHashSet();
                if(request.SummaryRows?.Any(edit=>edit.Fields.Any(field=>field is "drawingNumber" or "unit" or "kind" or "quantity")
                        && (edit.ItemIds.Any(quantitySources.Contains) || edit.Values.EngineeringKitReferenceId is Guid reference && quantitySources.Contains(reference)))==true)
                    throw new PdmConflictException("请先保存料号、分类或单位变更，再重新确认配件数量联动。");
                confirmedQuantityPreview=await relations.ChangeQuantitiesAsync(projectId, request.ConfigurationQuantities, actor, role, cancellationToken, previewOnly: true,validateConfirmation:true);
            }
            var summarySave = request.SummaryRows is null ? null : new BomSummarySave(
                request.SummaryRows, request.SummaryOrder,
                request.ConfigurationQuantities?.SelectMany(change => change.Members.Select(member => member.MainBomItemId)).ToHashSet());
            var saved = await workflow.ReplaceBomAsync(projectId, bomKind, request.Items, actor, role, cancellationToken,
                pendingQuantitySources:confirmedQuantityPreview?.Changes.Where(change=>change.BomItemId.HasValue).Select(change=>change.BomItemId!.Value).ToHashSet(),
                summarySave: summarySave, editBase: request.EditBase,
                captureCreatedIds: editor ? ids => createdIds = ids : null);
            string? editBase = null;
            var hasConfigurationChanges = request.ConfigurationQuantities is { Count: > 0 };
            var reuseEditorRows = editor && summary == true && !hasConfigurationChanges
                && saved.Count >= BomSummaryProjection.LargeEditorRowCount;
            if (request.ConfigurationQuantities is { Count: > 0 })
            {
                await relations.ChangeQuantitiesAsync(projectId, request.ConfigurationQuantities, actor, role, cancellationToken,validateConfirmation:true);
                saved = await workflow.GetBomAsync(projectId, bomKind, actor, role, cancellationToken,
                    captureEditBase: editor ? value => editBase = value : null);
            }
            else if (editor && !reuseEditorRows)
                editBase = BomSummaryProjection.EditBase(projectId, bomKind, BomSummaryProjection.Fingerprint(saved));
            if (summary == true)
            {
                var working = saved;
                saved = await BomDrawingRevision.CurrentAsync(repository, saved, cancellationToken);
                // 图纸版次投影不会更改摘要字段。配置数量路径可能回填主档或附件，沿用原来的两次计算。
                var projected = reuseEditorRows
                    ? BomSummaryProjection.GroupEditorRows(working, saved,
                        fingerprint => editBase = BomSummaryProjection.EditBase(projectId, bomKind, fingerprint))
                    : BomSummaryProjection.Group(saved);
                var summaryDraft = await repository.FindLatestBomVersionAsync(projectId, bomKind, BomVersionState.Draft, cancellationToken);
                var displayById = saved.ToDictionary(item => item.Id, item => item.DisplayRevision);
                return Results.Ok(new {
                    items = projected, editBase, createdIds,
                    draft = summaryDraft is null ? null : summaryDraft with { Items = BomSummaryProjection.Group(summaryDraft.Items
                        .Select(item => item with { DisplayRevision = displayById.GetValueOrDefault(item.Id) }).ToArray()) }
                });
            }
            if (includeDraft != true) return Results.Ok(saved);
            var draft = await repository.FindLatestBomVersionAsync(projectId, bomKind, BomVersionState.Draft, cancellationToken);
            var savedById = saved.ToDictionary(item => item.Id);
            // Reuse returned rows, but preserve any snapshot values that differ from the working BOM.
            static BomItem SnapshotValues(BomItem item) => item with { ReleaseReviewToken = null, ReleaseReviewTokens = null, ReleaseConfirmation = null };
            var overrides = draft?.Items.Where(item => !savedById.TryGetValue(item.Id, out var current) || SnapshotValues(current) != SnapshotValues(item)).ToArray() ?? [];
            return Results.Ok(new
            {
                items = saved, editBase, createdIds,
                draft = draft is null ? null : draft with { Items = [] },
                draftItemIds = draft?.Items.Select(item => item.Id).ToArray() ?? [],
                draftItemOverrides = overrides
            });
        });

        api.MapPost("/projects/{projectId:guid}/boms/{kind}/import", async (Guid projectId, string kind, bool? summary, bool? preview, bool? replace, string? version, IFormFile file, HttpContext context, IPdmRepository repository, PdmWorkflowService workflow, CancellationToken cancellationToken) =>
        {
            if (!Enum.TryParse<BomKind>(kind, true, out var bomKind) || bomKind is not (BomKind.Standard or BomKind.NonStandard or BomKind.Electrical)) return Results.BadRequest(new { message = "BOM类型必须是Standard、NonStandard或Electrical。" });
            var (actor, role) = CurrentUser(context.User);
            var access = await ProjectBomAccess.ReadAsync(repository, projectId, actor, cancellationToken);
            access.Require(bomKind, "view");
            access.Require(bomKind, "import");
            if (!string.Equals(Path.GetExtension(file.FileName), ".xlsx", StringComparison.OrdinalIgnoreCase)) return Results.BadRequest(new { message = "只支持标准XLSX格式的BOM文件。" });
            await using var input = file.OpenReadStream();
            var items = BomWorkbook.Read(input, out var columns);
            var existing = await repository.GetBomItemsForUpdateAsync(projectId, bomKind, cancellationToken);
            var plan = BomImportPlan.Create(projectId, bomKind, existing, items, columns, replace == true);
            if (preview == true) return Results.Ok(new { plan.Version, plan.Rows, plan.HasConflicts });
            if (version != plan.Version) throw new PdmConflictException("请先预览当前文件，确认变更后再导入。");
            if (plan.HasConflicts) throw new PdmRuleException("有冲突项，请处理后再导入。");
            if (plan.Rows.Any(row => row.Action == "删除")) access.Require(bomKind, "delete");
            if (plan.Rows.Any(row => row.Action == "修改")) access.Require(bomKind, "update");
            if (plan.Rows.Any(row => row.Action == "新增")) access.Require(bomKind, "create");
            var saved = await workflow.ReplaceBomAsync(projectId, bomKind, plan.Items, actor, role, cancellationToken,
                expectedFingerprint: plan.SourceVersion);
            var editBase = IsBomEditor(context) ? BomSummaryProjection.EditBase(projectId, bomKind, BomSummaryProjection.Fingerprint(saved)) : null;
            if (summary == true) saved = BomSummaryProjection.Group(await BomDrawingRevision.CurrentAsync(repository, saved, cancellationToken));
            if (editBase is not null) return Results.Ok(new { items = saved, editBase });
            return Results.Ok(saved);
        }).DisableAntiforgery();

        api.MapGet("/projects/{projectId:guid}/export-metadata", async (Guid projectId, Guid? releasePackageId, HttpContext context, IPdmRepository repository, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            if (!await repository.HasProjectContentReadAccessAsync(projectId, actor, role, cancellationToken)) return Results.Forbid();
            var project = await repository.FindProjectAsync(projectId, cancellationToken);
            if (project is null) return Results.NotFound();
            var main = await repository.FindProjectAsync(project.RootProjectId ?? project.ParentProjectId ?? project.Id, cancellationToken) ?? project;
            var directory = await repository.GetOrganizationDirectoryAsync(cancellationToken);
            var metadata = ProjectWorkbookMetadata.ForProject(project, main, directory, "项目资料", "资料版本", "—", DateTimeOffset.Now, actor);
            if (releasePackageId.HasValue)
            {
                var package = (await repository.ListReleasePackagesAsync(projectId, cancellationToken)).FirstOrDefault(item => item.Id == releasePackageId);
                if (package is null) return Results.NotFound();
                metadata = metadata with {
                    Fields = metadata.Fields.Select(field => field.Key == "整套数量" ? new KeyValuePair<string, string>(field.Key, package.SetSelection?.Configuration is { } batch ? $"{batch.Name} · V{batch.Revision} · 本批{package.SetSelection.ReleaseSets}套" : package.SetSelection?.DemandQuantities is not null ? "按物料发布" : $"{Math.Max(1, package.WholeSetMultiplier)}套") : field).ToArray(),
                    Notes = $"发布日期：{package.PublishedAt?.ToOffset(TimeSpan.FromHours(8)).ToString("yyyy-MM-dd") ?? "未发布"}" };
            }
            return Results.Ok(metadata);
        });
        api.MapGet("/projects/{projectId:guid}/boms/wear-parts/export", async (Guid projectId, bool? includeDrawings,
            HttpContext context, IPdmRepository repository, PdmWorkflowService workflow, StockedMaterialQueryService stockedMaterials,
            WearPartDrawingExport drawingExport, IOptions<PdmStorageOptions> storageOptions, TimeProvider timeProvider, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            var project = await repository.FindProjectAsync(projectId, cancellationToken);
            if (project is null) return Results.NotFound();
            var sourceItems = await workflow.GetWearPartBomAsync(projectId, actor, role, cancellationToken);
            var packages = includeDrawings == true && sourceItems.Count > 0
                ? await repository.ListReleasePackagesAsync(projectId, cancellationToken) : null;
            var items = await BomDrawingRevision.CurrentAsync(repository, sourceItems, cancellationToken,
                packages is null ? null : (projectId, packages));
            var mainProjectId = project.RootProjectId ?? project.ParentProjectId ?? project.Id;
            var mainProject = mainProjectId == project.Id ? project : await repository.FindProjectAsync(mainProjectId, cancellationToken) ?? project;
            var directory = await repository.GetOrganizationDirectoryAsync(cancellationToken);
            var exportedAt = timeProvider.GetUtcNow().ToOffset(TimeSpan.FromHours(8));
            var contextData = new BomWorkbookExportContext(
                "易损件BOM（统计）",
                mainProject.Code,
                mainProject.Name,
                project.Id == mainProject.Id ? "—" : project.Code,
                project.Id == mainProject.Id ? "—" : project.Name,
                "自动汇总，不用于发布",
                project.ExecutionUnitName ?? mainProject.ExecutionUnitName ?? "—",
                DisplayUserNames(
                    new[] { project.PrimaryProjectManager ?? mainProject.PrimaryProjectManager }
                        .Concat(project.CollaborativeProjectManagers.Count > 0 ? project.CollaborativeProjectManagers : mainProject.CollaborativeProjectManagers),
                    directory),
                DisplayUserNames(project.DesignLeads.Concat(project.Designers), directory),
                [],
                null,
                exportedAt);
            contextData = contextData with { Header = ProjectWorkbookMetadata.ForProject(project, mainProject, directory, "易损件BOM", "BOM版本", contextData.BomVersion, exportedAt, actor, project.Id == mainProject.Id ? "当前主项目 · 汇总导出" : "当前子项目 · 汇总导出") };
            var projectCode = string.IsNullOrWhiteSpace(project.Code) ? "无项目号" : SafeArchiveSegment(project.Code.Trim());
            var fileName = $"{projectCode}_易损件BOM_统计_{exportedAt:yyyy-MM-dd}.xlsx";
            var stockPlans = await stockedMaterials.ListBusinessPlansAsync(project.OrganizationId, cancellationToken);
            byte[] WriteWorkbook(IReadOnlyList<BomWorkbookDrawingEntry>? manifest = null) =>
                MaterialStockWorkbook.Apply(BomWorkbook.WriteExport(items, contextData, manifest), stockPlans);

            const string excelContentType = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";
            context.Response.Headers.CacheControl = "no-store";
            if (includeDrawings != true) return Results.File(WriteWorkbook(), excelContentType, fileName);

            var tempRoot = StorageLocationPolicy.Normalize(storageOptions.Value.UploadTempRoot);
            var stream = WearPartDrawingExport.TemporaryFile(tempRoot);
            try
            {
                bool hasDrawings;
                byte[] workbook;
                using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
                {
                    var manifest = await drawingExport.AddAsync(archive, tempRoot, project, items, packages ?? [], actor, role, cancellationToken);
                    hasDrawings = manifest.Any(row => row.PdfPath is not null);
                    workbook = WriteWorkbook(manifest);
                    if (hasDrawings)
                    {
                        await using var entry = archive.CreateEntry(fileName, CompressionLevel.NoCompression).Open();
                        await entry.WriteAsync(workbook, cancellationToken);
                    }
                }
                var authorizedKinds = await workflow.ReadWearPartBomExportKindsAsync(projectId, actor, cancellationToken);
                if (items.Any(row => !authorizedKinds.Contains(row.Kind)))
                    throw new UnauthorizedAccessException("导出期间 BOM 导出权限已变化，请重新导出。");
                if (!hasDrawings)
                {
                    await stream.DisposeAsync();
                    return Results.File(workbook, excelContentType, fileName);
                }
                stream.Position = 0;
                return Results.Stream(stream, "application/zip", $"{projectCode}_易损件BOM_含图纸_{exportedAt:yyyy-MM-dd}.zip");
            }
            catch
            {
                await stream.DisposeAsync();
                throw;
            }
        });

        api.MapGet("/projects/{projectId:guid}/boms/{kind}/export", async (Guid projectId, string kind, HttpContext context, IPdmRepository repository, StockedMaterialQueryService stockedMaterials, CancellationToken cancellationToken) =>
        {
            var (actor, _) = CurrentUser(context.User);
            if (!Enum.TryParse<BomKind>(kind, true, out var bomKind) || bomKind is not (BomKind.Standard or BomKind.NonStandard or BomKind.Electrical)) return Results.BadRequest(new { message = "BOM类型必须是Standard、NonStandard或Electrical。" });
            var access = await ProjectBomAccess.ReadAsync(repository, projectId, actor, cancellationToken);
            access.Require(bomKind, "export");
            var project = await repository.FindProjectAsync(projectId, cancellationToken);
            if (project is null) return Results.NotFound();
            // 页眉及明细仅使用已授权项目的工作行，不展示审批令牌和确认记录。
            // 发布版本仍在下方按历史、版本快照及当前图档重新计算。
            var source = await repository.GetBomItemsForUpdateAsync(projectId, bomKind, cancellationToken);
            var history = await repository.ListReleasePackagesAsync(projectId, cancellationToken);
            var allVersions = await repository.ListBomVersionsAsync(projectId, null, cancellationToken);
            var items = (await BomDrawingRevision.CurrentAsync(repository, source, cancellationToken,
                (projectId, history), (projectId, allVersions))).Where(item => !item.IsManuallyExcluded).ToArray();
            var mainProjectId = project.RootProjectId ?? project.ParentProjectId ?? project.Id;
            var mainProject = mainProjectId == project.Id ? project : await repository.FindProjectAsync(mainProjectId, cancellationToken) ?? project;
            var versions = allVersions.Where(version => version.Kind == bomKind);
            var latestVersion = versions.OrderByDescending(item => item.UpdatedAt).FirstOrDefault();
            var versionLabel = latestVersion?.Label
                ?? items.Select(item => item.Revision).FirstOrDefault(value => !string.IsNullOrWhiteSpace(value))
                ?? "—";
            var latestPackage = history
                .OrderByDescending(item => item.CreatedAt)
                .FirstOrDefault();
            var directory = await repository.GetOrganizationDirectoryAsync(cancellationToken);
            var bomName = BomExportName(bomKind);
            var exportedAt = DateTimeOffset.Now;
            var contextData = new BomWorkbookExportContext(
                bomName,
                mainProject.Code,
                mainProject.Name,
                project.Id == mainProject.Id ? "—" : project.Code,
                project.Id == mainProject.Id ? "—" : project.Name,
                versionLabel,
                project.ExecutionUnitName ?? mainProject.ExecutionUnitName ?? "—",
                DisplayUserNames(
                    new[] { project.PrimaryProjectManager ?? mainProject.PrimaryProjectManager }
                        .Concat(project.CollaborativeProjectManagers.Count > 0 ? project.CollaborativeProjectManagers : mainProject.CollaborativeProjectManagers),
                    directory),
                DisplayUserNames(project.DesignLeads.Concat(project.Designers), directory),
                ApprovalPeople(latestPackage, directory),
                latestVersion?.ReleasedAt,
                exportedAt);
            contextData = contextData with { Header = ProjectWorkbookMetadata.ForProject(project, mainProject, directory, bomName, "BOM版本", versionLabel, exportedAt, actor, project.Id == mainProject.Id ? "当前主项目 · 汇总导出" : "当前子项目 · 汇总导出") };
            var fileName = BomWorkbook.ExportFileName(project.Code, bomName, versionLabel, exportedAt);
            var stockPlans = await stockedMaterials.ListBusinessPlansAsync(project.OrganizationId, cancellationToken);
            return Results.File(MaterialStockWorkbook.Apply(BomWorkbook.WriteExport(items, contextData), stockPlans), "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", fileName);
        });

        api.MapPost("/projects/{projectId:guid}/boms/generate", async (Guid projectId, bool? apply, HttpContext context, PdmWorkflowService workflow, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(await workflow.GenerateMechanicalBomAsync(projectId, apply == true, actor, role, cancellationToken));
        });

        api.MapPost("/projects/{projectId:guid}/boms/items/{itemId:guid}/resolve", async (Guid projectId, Guid itemId, ResolveBomItemRequest request, HttpContext context, PdmWorkflowService workflow, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(await workflow.ResolveBomItemAsync(projectId, itemId, new ResolveBomItemCommand(request.Action, request.TargetKind, request.Reason, request.ExpectedToken), actor, role, cancellationToken));
        });

        api.MapPatch("/projects/{projectId:guid}/boms/items/batch", async (Guid projectId, BatchUpdateBomItemsRequest request, HttpContext context, PdmWorkflowService workflow, MaterialService materials, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            var command = new BatchUpdateBomItemsCommand(
                request.ItemIds, request.Fields, request.TargetKind, request.Unit, request.DrawingNumber, request.Name,
                request.Specification, request.Remark, request.Brand, request.Material, request.SurfaceTreatment,
                request.Weight, request.Quantity, request.Revision, request.Complete, HeatTreatment: request.HeatTreatment,
                ImpactStage: request.ImpactStage);
            var updated = await workflow.BatchUpdateBomItemsAsync(projectId, command, actor, role, cancellationToken);
            if (request.ItemIds.Count == 1
                && request.Fields.Contains("drawingNumber", StringComparer.OrdinalIgnoreCase)
                && (request.Fields.Contains("specification", StringComparer.OrdinalIgnoreCase) || request.Fields.Contains("brand", StringComparer.OrdinalIgnoreCase)))
                await materials.SetBomMaterialLinkByCodeAsync(projectId, request.ItemIds[0], request.DrawingNumber, actor, role, cancellationToken);
            return Results.Ok(updated);
        });

        api.MapPost("/projects/{projectId:guid}/boms/items/batch-delete", async (Guid projectId, BatchDeleteBomItemsRequest request, HttpContext context, PdmWorkflowService workflow, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(await workflow.BatchDeleteBomItemsAsync(projectId, new BatchDeleteBomItemsCommand(request.ItemIds, request.Reason, request.EditBases), actor, role, cancellationToken));
        });

        api.MapPost("/projects/{projectId:guid}/boms/items/batch-restore", async (Guid projectId, BatchRestoreBomItemsRequest request, HttpContext context, PdmWorkflowService workflow, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(await workflow.BatchRestoreBomItemsAsync(projectId, new BatchRestoreBomItemsCommand(request.ItemIds, request.Mode, request.EditBases), actor, role, cancellationToken));
        });

        api.MapPost("/projects/{projectId:guid}/boms/items/permanently-delete-manual", async (Guid projectId, PermanentlyDeleteManualBomItemsRequest request, HttpContext context, PdmWorkflowService workflow, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(await workflow.PermanentlyDeleteManualBomItemsAsync(projectId, new PermanentlyDeleteManualBomItemsCommand(request.ItemIds, request.EditBases), actor, role, cancellationToken));
        });

        api.MapPost("/projects/{projectId:guid}/boms/items/release-confirmation", async (Guid projectId, ConfirmBomReleaseRequest request, HttpContext context, PdmWorkflowService workflow, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            await workflow.ConfirmBomReleaseNotRequiredAsync(projectId, request.Tokens, request.Confirmed, request.Reason, actor, role, cancellationToken);
            return Results.Ok();
        });

        api.MapPost("/projects/{projectId:guid}/boms/items/release-exclusion", async (Guid projectId, SetBomReleaseExclusionRequest request, HttpContext context, PdmWorkflowService workflow, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(await workflow.SetBomReleaseExclusionAsync(
                projectId,
                new SetBomReleaseExclusionCommand(request.ItemIds, request.Excluded, request.Reason),
                actor,
                role,
                cancellationToken));
        });

        api.MapPost("/projects/{projectId:guid}/boms/items/restore-source", async (Guid projectId, RestoreBomItemsFromSourceRequest request, HttpContext context, PdmWorkflowService workflow, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(await workflow.RestoreBomItemsFromSourceAsync(projectId, new RestoreBomItemsFromSourceCommand(request.ItemIds), actor, role, cancellationToken));
        });

        api.MapPost("/projects/{projectId:guid}/boms/items/reclassify-source/preview", async (Guid projectId, ReclassifyBomItemsFromSourceRequest request, HttpContext context, PdmWorkflowService workflow, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(await workflow.PreviewBomSourceReclassificationAsync(projectId, new ReclassifyBomItemsFromSourceCommand(request.ItemIds, request.TargetKind), actor, role, cancellationToken));
        });

        api.MapPost("/projects/{projectId:guid}/boms/items/reclassify-source", async (Guid projectId, ReclassifyBomItemsFromSourceRequest request, HttpContext context, PdmWorkflowService workflow, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(await workflow.ReclassifyBomItemsFromSourceAsync(projectId, new ReclassifyBomItemsFromSourceCommand(request.ItemIds, request.TargetKind), actor, role, cancellationToken));
        });

        api.MapGet("/projects/{projectId:guid}/cad-property-writebacks", async (Guid projectId, bool? activeOnly, HttpContext context, PdmWorkflowService workflow, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(await workflow.ListCadPropertyWritebacksAsync(projectId, activeOnly ?? false, actor, role, cancellationToken));
        });

        api.MapGet("/projects/{projectId:guid}/cad-property-writeback-versions", async (Guid projectId, HttpContext context, PdmWorkflowService workflow, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(await workflow.ListCadPropertyWritebackVersionsAsync(projectId, actor, role, cancellationToken));
        });

        api.MapPost("/cad-property-writebacks/{id:guid}/start", async (Guid id, HttpContext context, PdmWorkflowService workflow, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(await workflow.StartCadPropertyWritebackAsync(id, actor, role, cancellationToken));
        });

        api.MapPost("/cad-property-writebacks/{id:guid}/complete", async (Guid id, CompleteCadPropertyWritebackRequest request, HttpContext context, PdmWorkflowService workflow, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(await workflow.CompleteCadPropertyWritebackAsync(id, request.ResultVersionId, actor, role, cancellationToken));
        });

        api.MapPost("/cad-property-writebacks/{id:guid}/fail", async (Guid id, FailCadPropertyWritebackRequest request, HttpContext context, PdmWorkflowService workflow, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(await workflow.FailCadPropertyWritebackAsync(id, request.Error, request.Conflict, actor, role, cancellationToken));
        });

        api.MapGet("/projects/{projectId:guid}/drawing-reviews", async (Guid projectId, HttpContext context, PdmWorkflowService workflow, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(await workflow.ListDrawingReviewPackagesAsync(projectId, actor, role, cancellationToken));
        });

        api.MapGet("/projects/{projectId:guid}/drawing-review-candidates", async (Guid projectId, HttpContext context, PdmWorkflowService workflow, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(await workflow.ListDrawingReviewCandidatesAsync(projectId, actor, role, cancellationToken));
        });

        api.MapGet("/projects/{projectId:guid}/drawing-reviewers", async (Guid projectId, HttpContext context, PdmWorkflowService workflow, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            var candidates = await workflow.ListDrawingReviewersAsync(projectId, actor, role, cancellationToken);
            return Results.Ok(candidates.Select(item => new ApprovalTransferCandidateResponse(item.Username, item.DisplayName)));
        });

        api.MapPost("/projects/{projectId:guid}/drawing-reviews", async (Guid projectId, HttpContext context, IPdmRepository repository, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            await ProjectPermissionPolicy.RequireAsync(repository,projectId,actor,role,PermissionCodes.DrawingReviewSubmit,cancellationToken);
            return Results.Conflict(new { message = "2D图纸审核已并入非标件发布流程，请在非标件BOM中发起发布；历史审核单仍可继续处理和查看。" });
        });

        api.MapPost("/drawing-reviews/{packageId:guid}/withdraw", async (Guid packageId, WithdrawDrawingReviewRequest request, HttpContext context, PdmWorkflowService workflow, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(await workflow.WithdrawDrawingReviewPackageAsync(packageId, request.Reason, actor, role, cancellationToken));
        });

        api.MapPost("/drawing-reviews/{packageId:guid}/abandon-writebacks", async (Guid packageId, AbandonDrawingReviewWritebacksRequest request, HttpContext context, PdmWorkflowService workflow, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(await workflow.AbandonDrawingReviewWritebacksAsync(packageId, request.Reason, actor, role, cancellationToken));
        });

        api.MapPost("/drawing-reviews/{packageId:guid}/markups", async (Guid packageId, AddDrawingReviewMarkupRequest request, HttpContext context, PdmWorkflowService workflow, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(await workflow.AddDrawingReviewMarkupAsync(packageId, new AddDrawingReviewMarkupCommand(request.ItemId, request.Target, request.ViewName, request.NormalizedX, request.NormalizedY, request.Text, request.Severity), actor, role, cancellationToken));
        });

        api.MapPost("/drawing-reviews/{packageId:guid}/markups/{markupId:guid}/resolve", async (Guid packageId, Guid markupId, HttpContext context, PdmWorkflowService workflow, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(await workflow.ResolveDrawingReviewMarkupAsync(packageId, markupId, actor, role, cancellationToken));
        });

        api.MapPost("/drawing-reviews/{packageId:guid}/items/{itemId:guid}/decision", async (Guid packageId, Guid itemId, DecideDrawingReviewTargetRequest request, HttpContext context, PdmWorkflowService workflow, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(await workflow.DecideDrawingReviewTargetAsync(packageId, itemId, new DecideDrawingReviewTargetCommand(request.Target, request.Decision, request.Comment), actor, role, cancellationToken));
        });

        api.MapPost("/drawing-reviews/{packageId:guid}/items/{itemId:guid}/resubmit", async (Guid packageId, Guid itemId, HttpContext context, PdmWorkflowService workflow, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(await workflow.ResubmitDrawingReviewItemAsync(packageId, itemId, actor, role, cancellationToken));
        });

        api.MapGet("/projects/{projectId:guid}/boms/empty-declarations", async (Guid projectId, HttpContext context, IPdmRepository repository, CancellationToken cancellationToken) =>
        {
            var (actor, _) = CurrentUser(context.User);
            var access = await ProjectBomAccess.ReadAsync(repository, projectId, actor, cancellationToken);
            return Results.Ok((await repository.GetBomEmptyDeclarationsAsync(projectId, cancellationToken)).Where(item => access.CanView(item.Kind)));
        });

        api.MapPut("/projects/{projectId:guid}/boms/{kind}/empty-declaration", async (Guid projectId, string kind, SetBomEmptyDeclarationRequest request, HttpContext context, PdmWorkflowService workflow, CancellationToken cancellationToken) =>
        {
            if (!Enum.TryParse<BomKind>(kind, true, out var bomKind)) return Results.BadRequest(new { message = "BOM类型必须是Standard、NonStandard或Electrical。" });
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(await workflow.SetBomEmptyDeclarationAsync(projectId, bomKind, request.DeclaredEmpty, actor, role, cancellationToken));
        });

        api.MapGet("/projects/{projectId:guid}/release-packages", async (Guid projectId, HttpContext context, IPdmRepository repository, PdmWorkflowService workflow, CancellationToken cancellationToken) =>
        {
            var (actor, _) = CurrentUser(context.User);
            var access = await ProjectBomAccess.ReadAsync(repository, projectId, actor, cancellationToken);
            var visible = (await repository.ListReleasePackagesAsync(projectId, cancellationToken)).Where(access.CanReadRelease).ToArray();
            var packages = await workflow.IncludeReleaseAssessmentAsync(visible, cancellationToken);
            return Results.Ok(packages.Select(access.VisibleSnapshot).Select(package => package.State == ReleasePackageState.Publishing
                ? package with { ExecutionPhase = ReleasePublishingProgress.Phase(package.Id) } : package));
        });

        api.MapGet("/projects/{projectId:guid}/boms/{kind}/set-configurations", async (Guid projectId, string kind,
            HttpContext context, PdmWorkflowService workflow, CancellationToken ct) =>
        {
            if (!Enum.TryParse<BomKind>(kind, true, out var bomKind)) return Results.BadRequest(new { message = "BOM 类型无效。" });
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(await workflow.ReadBomSetConfigurationsAsync(projectId, bomKind, actor, role, ct));
        });

        api.MapPut("/projects/{projectId:guid}/boms/{kind}/set-configurations", async (Guid projectId, string kind,
            BomSetConfigurations request, HttpContext context, PdmWorkflowService workflow, CancellationToken ct) =>
        {
            if (!Enum.TryParse<BomKind>(kind, true, out var bomKind)) return Results.BadRequest(new { message = "BOM 类型无效。" });
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(await workflow.SaveBomSetConfigurationsAsync(projectId, bomKind, request, actor, role, ct));
        });

        api.MapPut("/projects/{projectId:guid}/boms/{kind}/multiplier", async (Guid projectId, string kind, UpdateBomMultiplierRequest request,
            HttpContext context, PdmWorkflowService workflow, CancellationToken cancellationToken) =>
        {
            if (!Enum.TryParse<BomKind>(kind, true, out var bomKind)) return Results.BadRequest(new { message = "BOM类型无效。" });
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(await workflow.UpdateBomMultiplierAsync(projectId, bomKind, request.Multiplier, request.ExpectedMultiplier, actor, role, cancellationToken));
        });

        api.MapGet("/projects/{projectId:guid}/bom-versions", async (Guid projectId, string? kind, bool? summary, HttpContext context, IPdmRepository repository, CancellationToken cancellationToken) =>
        {
            var (actor, _) = CurrentUser(context.User);
            var access = await ProjectBomAccess.ReadAsync(repository, projectId, actor, cancellationToken);
            BomKind? bomKind = null;
            if (!string.IsNullOrWhiteSpace(kind))
            {
                if (!Enum.TryParse<BomKind>(kind, true, out var parsed) || parsed is not (BomKind.Standard or BomKind.NonStandard or BomKind.Electrical))
                    return Results.BadRequest(new { message = "BOM类型必须是Standard、NonStandard或Electrical。" });
                if (!access.CanView(parsed)) return Results.Forbid();
                bomKind = parsed;
            }
            var versions = (await repository.ListBomVersionsAsync(projectId, bomKind, cancellationToken))
                .Where(version => access.CanView(version.Kind));
            return Results.Ok(summary == true ? versions.Select(version => version with { Items = BomSummaryProjection.Group(version.Items) }) : versions);
        });

        api.MapGet("/projects/{projectId:guid}/bom-baselines", async (Guid projectId, HttpContext context, IPdmRepository repository, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return !await repository.HasProjectContentReadAccessAsync(projectId, actor, role, cancellationToken)
                ? Results.Forbid()
                : Results.Ok(await repository.ListManufacturingBomBaselinesAsync(projectId, cancellationToken));
        });

        api.MapGet("/edit-locks", async (string? documentId, HttpContext context, PdmWorkflowService workflow, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            Guid? selectedId = null;
            if (documentId is not null)
            {
                if (!Guid.TryParse(documentId, out var id) || id == Guid.Empty) return Results.Ok(Array.Empty<EditLockSummary>());
                selectedId = id;
            }
            else if (TenantContext.Current?.HasPermission(AuthorizationActions.BusinessNotifications) != true)
            {
                return Results.Ok(Array.Empty<EditLockSummary>());
            }
            var locks = await workflow.ListEditLocksAsync(actor, role, cancellationToken, selectedId);
            return Results.Ok(locks);
        });

        api.MapPost("/edit-sessions/{sessionId:guid}/heartbeat", async (Guid sessionId, EditSessionHeartbeatRequest request, HttpContext context, PdmWorkflowService workflow, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(await workflow.HeartbeatEditSessionAsync(sessionId, actor, role, request.MachineName, request.DocumentIds ?? [], cancellationToken));
        });

        api.MapPost("/documents/{documentId:guid}/checkout", async (Guid documentId, CheckoutRequest request, HttpContext context, PdmWorkflowService workflow, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(await workflow.CheckoutAsync(documentId, actor, role, request.SessionId, request.MachineName, cancellationToken, request.DrawingReviewWritebackId));
        });

        api.MapPost("/documents/{documentId:guid}/complete-edit", async (Guid documentId, CompleteEditRequest request, HttpContext context, PdmWorkflowService workflow, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(await workflow.CompleteEditWithoutChangesAsync(documentId, actor, role, request.CheckoutSessionId, request.Sha256, cancellationToken));
        });

        api.MapPost("/documents/{documentId:guid}/discard-checkout", async (Guid documentId, DiscardCheckoutRequest request, HttpContext context, PdmWorkflowService workflow, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(await workflow.DiscardCheckoutAsync(documentId, actor, role, request.CheckoutSessionId, cancellationToken));
        });

        api.MapPost("/documents/{documentId:guid}/close-edit", async (Guid documentId, CloseEditRequest request, HttpContext context, PdmWorkflowService workflow, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(await workflow.CloseEditAsync(documentId, actor, role, request.SessionId, request.CheckedOutAt, request.Sha256, request.DraftPreserved, cancellationToken));
        });

        api.MapPost("/documents/{documentId:guid}/request-release", async (Guid documentId, EditLockActionRequest request, HttpContext context, PdmWorkflowService workflow, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(await workflow.RequestEditLockReleaseAsync(documentId, actor, role, request.Reason, cancellationToken));
        });

        api.MapPost("/documents/{documentId:guid}/force-release", async (Guid documentId, ForceEditReleaseRequest request, HttpContext context, PdmWorkflowService workflow, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(await workflow.ForceReleaseEditLockAsync(documentId, actor, role, request.Reason, cancellationToken, request.SessionId, request.CheckedOutAt));
        });
        api.MapPost("/documents/{documentId:guid}/emergency-release", async (Guid documentId, EmergencyEditReleaseRequest request, HttpContext context, PdmWorkflowService workflow, CancellationToken ct) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(await workflow.EmergencyReleaseEditLockAsync(documentId, request.SessionId, request.CheckedOutAt, actor, role, request.Reason, ct));
        });
        api.MapPost("/documents/{documentId:guid}/auto-release", async (Guid documentId, AutoEditReleaseRequest request, HttpContext context, PdmWorkflowService workflow, CancellationToken ct) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(await workflow.AutoReleaseUnchangedEditAsync(documentId, request.SessionId, request.CheckedOutAt, request.BaseVersionId, request.Sha256, actor, role, ct));
        });

        api.MapGet("/documents/{documentId:guid}/where-used", async (Guid documentId, HttpContext context, PdmWorkflowService workflow, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(await workflow.ListWhereUsedAsync(documentId, actor, role, cancellationToken));
        });

        api.MapPost("/documents/{documentId:guid}/obsolete", async (Guid documentId, LifecycleActionRequest request, HttpContext context, PdmWorkflowService workflow, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(await workflow.ObsoleteDocumentAsync(documentId, actor, role, request.Comment, cancellationToken));
        });

        api.MapPost("/archive-batches", async (HttpContext context, PdmWorkflowService workflow, TimeProvider timeProvider, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            ArchiveBatchRequest request;
            try
            {
                request = await context.Request.ReadFromJsonAsync<ArchiveBatchRequest>(cancellationToken)
                    ?? throw new JsonException("整批提交数据为空。");
            }
            catch (JsonException)
            { return Results.BadRequest(new { message = "整批提交数据格式无效，本批尚未提交，请更新插件后重试。" }); }
            if (request.Files is null) return Results.BadRequest(new { message = "整批提交缺少图档清单，本批尚未提交。" });
            var requestHash = ComputeArchiveRequestHash(request);
            var inputs = request.Files.Select(file => new ArchiveBatchInput(file.DocumentId,
                new StoredFile(file.Request.StorageRelativePath, file.Request.FileLength, file.Request.Sha256, timeProvider.GetUtcNow()),
                file.Request.Properties ?? new Dictionary<string, string?>(),
                new CadReferenceSnapshot(Guid.NewGuid(), file.Request.ProjectId, file.DocumentId, timeProvider.GetUtcNow(), actor, file.Request.Root,
                    Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(file.Request.Root))))),
                file.Request.Comment, file.Request.IsProjectRoot, file.Request.ExpectedVersionId,
                file.Request.DrawingNumber, file.Request.Name, file.Request.FileName, file.Request.DrawingReviewWritebackId, file.Request.KeepEditing, file.Request.HandoffTo)).ToArray();
            return Results.Ok(await workflow.CheckInBatchAsync(request.BatchId, requestHash, actor, role, request.CheckoutSessionId, inputs, cancellationToken));
        }).WithMetadata(new ArchiveBatchPayloadLimit());
        api.MapGet("/archive-batches/{batchId:guid}", async (Guid batchId, HttpContext context, PdmWorkflowService workflow, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(await workflow.GetArchiveBatchAsync(batchId, actor, role, cancellationToken));
        });
        api.MapPost("/archive-batches/{batchId:guid}/projects/{projectId:guid}/registrations", async (Guid batchId, Guid projectId,
            ReserveArchiveDocumentRequest request, HttpContext context, PdmWorkflowService workflow, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            var r = request.Document;
            return Results.Ok(await workflow.RegisterDocumentAsync(new RegisterDocumentCommand(projectId, r.DrawingNumber, r.Name, r.FileName,
                r.Kind, r.FolderId, r.RelatedModelDocumentId, r.SourceSha256, r.AllowDuplicateContent, r.DuplicateReason), actor, role, cancellationToken,
                new ArchiveRegistrationContext(batchId, request.SessionId, request.MachineName)));
        });
        api.MapPost("/archive-batches/{batchId:guid}/cancel-registration", async (Guid batchId, CancelArchiveRegistrationRequest request,
            HttpContext context, IPdmRepository repository, PdmWorkflowService workflow, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            if (request.ProjectId is Guid projectId)
            {
                await workflow.AbandonPreparedArchiveAsync(batchId, projectId, actor, role, request.SessionId, cancellationToken);
                return Results.Ok(new { cancelled = true, abandoned = true });
            }
            await repository.CancelArchiveRegistrationAsync(batchId, actor, request.SessionId, cancellationToken);
            return Results.Ok(new { cancelled = true });
        });

        api.MapPost("/documents/{documentId:guid}/checkin/preflight", async (Guid documentId, CheckInPreflightRequest request, HttpContext context, PdmWorkflowService workflow, TimeProvider timeProvider, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            var rootJson = JsonSerializer.Serialize(request.Root, new JsonSerializerOptions(JsonSerializerDefaults.Web));
            var snapshot = new CadReferenceSnapshot(
                Guid.NewGuid(),
                request.ProjectId,
                documentId,
                timeProvider.GetUtcNow(),
                actor,
                request.Root,
                Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(rootJson))));
            await workflow.PreflightCheckInAsync(
                documentId,
                actor,
                role,
                request.CheckoutSessionId,
                request.Properties ?? new Dictionary<string, string?>(),
                snapshot,
                request.IsProjectRoot,
                cancellationToken,
                request.DrawingNumber,
                request.Name,
                request.FileName,
                request.DrawingReviewWritebackId,
                request.ExpectedVersionId,
                true,
                request.PlannedDocumentIds);
            await workflow.ValidateEditDispositionAsync(documentId, actor, request.KeepEditing, request.HandoffTo, request.DrawingReviewWritebackId, cancellationToken);
            return Results.Ok(new { valid = true });
        });

        api.MapPost("/drawing-reviews/{packageId:guid}/supervisor-decision", async (Guid packageId, DecideDrawingReviewSupervisorRequest request, HttpContext context, PdmWorkflowService workflow, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(await workflow.DecideDrawingReviewSupervisorAsync(packageId, new DecideDrawingReviewSupervisorCommand(request.Decision, request.Comment), actor, role, cancellationToken));
        });

        api.MapPost("/documents/{documentId:guid}/checkin", async (Guid documentId, CheckInRequest request, HttpContext context, PdmWorkflowService workflow, TimeProvider timeProvider, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            var rootJson = JsonSerializer.Serialize(request.Root, new JsonSerializerOptions(JsonSerializerDefaults.Web));
            var snapshot = new CadReferenceSnapshot(
                Guid.NewGuid(),
                request.ProjectId,
                documentId,
                timeProvider.GetUtcNow(),
                actor,
                request.Root,
                Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(rootJson))));
            var file = new StoredFile(request.StorageRelativePath, request.FileLength, request.Sha256, timeProvider.GetUtcNow());
            var result = await workflow.CheckInAsync(
                documentId,
                actor,
                role,
                request.CheckoutSessionId,
                file,
                request.Comment,
                request.Properties ?? new Dictionary<string, string?>(),
                snapshot,
                request.IsProjectRoot,
                request.ForceVersion,
                cancellationToken,
                request.DrawingNumber,
                request.Name,
                request.FileName,
                request.DrawingReviewWritebackId,
                request.ExpectedVersionId,
                true,
                request.DeferBomRefresh, request.KeepEditing, request.HandoffTo);
            return Results.Ok(new
            {
                document = result.Document,
                version = result.Version,
                versionCreated = result.VersionCreated,
                bomUpdate = result.BomUpdate,
                bomUpdateError = result.BomUpdateError,
                bomRefreshDeferred = result.BomRefreshDeferred,
                affectedAssemblies = result.AffectedAssemblies
            });
        });

        api.MapPost("/projects/{projectId:guid}/planned-outside-purchases", async (Guid projectId, OutsidePurchaseInput request,
            HttpContext context, PdmWorkflowService workflow, CancellationToken ct) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(await workflow.SaveOutsidePurchaseAsync(projectId, null, request, actor, role, ct));
        });
        api.MapPut("/projects/{projectId:guid}/planned-outside-purchases/{packageId:guid}", async (Guid projectId, Guid packageId,
            OutsidePurchaseInput request, HttpContext context, PdmWorkflowService workflow, CancellationToken ct) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(await workflow.SaveOutsidePurchaseAsync(projectId, packageId, request, actor, role, ct));
        });

        api.MapPost("/projects/{projectId:guid}/boms/{kind}/set-release-preview", async (Guid projectId, string kind,
            BomSetReleaseRequest request, HttpContext context, IPdmRepository repository, PdmWorkflowService workflow, CancellationToken ct) =>
        {
            if (!Enum.TryParse<BomKind>(kind, true, out var bomKind) || bomKind is not (BomKind.Standard or BomKind.NonStandard or BomKind.Electrical))
                return Results.BadRequest(new { detail = "请选择标准件、非标件或电气件 BOM。" });
            var (actor, role) = CurrentUser(context.User);
            if (!await repository.HasProjectContentReadAccessAsync(projectId, actor, role, ct)) return Results.Forbid();
            var access = await ProjectBomAccess.ReadAsync(repository, projectId, actor, ct);
            if (!access.CanView(bomKind)) return Results.Forbid();
            var result = await workflow.PreviewSetReleaseAsync(projectId, bomKind, request, actor, ct);
            return Results.Ok(new { scope = result.Scope.ToString(), result.Selection.Configuration!.PreviewKey,
                result.Selection.Configuration.Rows });
        });

        api.MapPost("/release-packages", async (CreateReleasePackageRequest request, HttpContext context, IPdmRepository repository, PdmWorkflowService workflow, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            if (!await repository.HasProjectContentReadAccessAsync(request.ProjectId, actor, role, cancellationToken)) return Results.Forbid();
            if (request.SetRequest is not null)
            {
                var access = await ProjectBomAccess.ReadAsync(repository, request.ProjectId, actor, cancellationToken);
                if (!access.CanView(ElectricalReleasePermissions.IsElectrical(request.Scope) ? BomKind.Electrical : BomKind.Standard))
                    return Results.Forbid();
            }
            if (request.Scope == ReleaseScope.LegacyCombined)
                return Results.BadRequest(new { detail = "新发布必须选择标准件、非标件或电气件，并明确勾选本次范围；历史发布包仍可继续查看和处理。" });
            if (request.Scope is (ReleaseScope.NonStandardWithDrawing or ReleaseScope.NonStandardSupplement) && request.DrawingRequiredOn is null)
                return Results.BadRequest(new { detail = "图纸发布必须填写生产需求日期。" });
            var result = await workflow.CreateScopedReleasePackageAsync(
                    request.ProjectId, request.ReferenceSnapshotId, string.Empty,
                    string.Empty,
                    request.ChangeReason ?? string.Empty,
                    "未指定", null,
                    request.Scope, request.SelectedBomItemIds,
                    actor, role, cancellationToken, request.SelectedBomItemQuantities, request.WholeSetMultiplier,
                    request.DrawingPriority, request.DrawingRequiredOn, request.DrawingDeliveryOverrides, request.BomItemDeliveryOverrides, request.RootDocumentId, request.ConfirmedRemovedBomItemIds, request.RelatedOplIssueIds,
                    request.ReleaseSets, request.ExpectedPublishedSets, request.SetRequest);
            return await ProjectBomAccess.ReleaseResultAsync(repository, actor, result, cancellationToken);
        });

        api.MapPut("/release-packages/{releasePackageId:guid}/draft", async (Guid releasePackageId, UpdateReleasePackageDraftRequest request, HttpContext context, IPdmRepository repository, PdmWorkflowService workflow, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            var package = await repository.FindReleasePackageAsync(releasePackageId, cancellationToken);
            if (package is null) return Results.NotFound();
            if (package.Scope is (ReleaseScope.NonStandardWithDrawing or ReleaseScope.NonStandardSupplement)
                && (request.DrawingRequiredOn ?? package.DrawingRequiredOn) is null)
                return Results.BadRequest(new { detail = "图纸发布必须填写生产需求日期。" });
            var result = await workflow.UpdateReleasePackageDraftAsync(
                releasePackageId,
                request.ChangeReason,
                request.SelectedBomItemIds,
                request.SelectedBomItemQuantities,
                actor,
                role,
                cancellationToken,
                request.WholeSetMultiplier,
                request.DrawingPriority,
                request.DrawingRequiredOn ?? package.DrawingRequiredOn,
                request.DrawingDeliveryOverrides,
                request.BomItemDeliveryOverrides,
                request.ConfirmedRemovedBomItemIds,
                request.RelatedOplIssueIds,
                request.ReleaseSets,
                request.ExpectedPublishedSets);
            return await ProjectBomAccess.ReleaseResultAsync(repository, actor, result, cancellationToken);
        });

        api.MapDelete("/release-packages/{releasePackageId:guid}/draft", async (Guid releasePackageId, HttpContext context, PdmWorkflowService workflow, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            await workflow.DeleteReleasePackageDraftAsync(releasePackageId, actor, role, cancellationToken);
            return Results.NoContent();
        });

        api.MapPost("/release-packages/{releasePackageId:guid}/u9-retry", async (Guid releasePackageId, HttpContext context, PdmWorkflowService workflow, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(await workflow.RetryLongLeadU9Async(releasePackageId, actor, role, cancellationToken));
        });

        api.MapGet("/projects/{projectId:guid}/u9-sync-blockers", async (Guid projectId, Guid? releasePackageId, HttpContext context, IPdmRepository repository, ProjectBomU9SyncService service, CancellationToken cancellationToken) =>
        {
            var (actor, _) = CurrentUser(context.User);
            var access = await ProjectBomAccess.ReadAsync(repository, projectId, actor, cancellationToken);
            if (!access.CanView(BomKind.Standard) && !access.CanView(BomKind.Electrical)) return Results.Forbid();
            return Results.Ok(await service.ListU9SyncBlockersAsync(projectId, cancellationToken, releasePackageId, access.CanView, access.CanReadRelease));
        });
        api.MapGet("/projects/{projectId:guid}/u9-sync-history", async (Guid projectId, HttpContext context, IPdmRepository repository, ProjectBomU9SyncService service, CancellationToken cancellationToken) =>
        {
            var (actor, _) = CurrentUser(context.User);
            var access = await ProjectBomAccess.ReadAsync(repository, projectId, actor, cancellationToken);
            if (!access.CanView(BomKind.Standard) && !access.CanView(BomKind.Electrical)) return Results.Forbid();
            return Results.Ok(await service.ReadHistoryAsync(projectId, access.CanView, cancellationToken));
        });

        api.MapPost("/release-packages/{releasePackageId:guid}/preview/retry", async (Guid releasePackageId, HttpContext context, PdmWorkflowService workflow, ReleasePreviewCoordinator coordinator, ReleasePublishingCoordinator publishingCoordinator, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            var package = await workflow.DemandReleasePreviewRetryAsync(releasePackageId, actor, role, cancellationToken);
            if (package.State == ReleasePackageState.Publishing)
            {
                publishingCoordinator.TryStart("ManualConversionRetry");
                return Results.Accepted($"/api/projects/{package.ProjectId}/release-packages", new { Message = "原发布单已重新排队，无需重新审批。" });
            }
            if (!coordinator.TryStart("Manual"))
                return Results.Ok(new { Message = "转图任务已在后台运行，本次重试已排队。", Package = package.Number });
            return Results.Accepted($"/api/projects/{package.ProjectId}/release-packages", new { Message = "转图任务已在后台启动。" });
        });

        api.MapGet("/projects/{projectId:guid}/release-preview-items", async (Guid projectId, Guid? releasePackageId, HttpContext context, IPdmRepository repository, ReleasePreviewService previewService, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            if (!await repository.HasProjectContentReadAccessAsync(projectId, actor, role, cancellationToken)) return Results.Forbid();
            var items = await previewService.ListProjectItemsAsync(projectId, releasePackageId, cancellationToken);
            return Results.Ok(items.Select(MapReleasePreviewItem).ToArray());
        });

        api.MapGet("/projects/{projectId:guid}/release-preview-items/{releasePackageId:guid}/{documentId:guid}/file", async (
            Guid projectId, Guid releasePackageId, Guid documentId, HttpContext context, IPdmRepository repository,
            ReleasePreviewService previewService, IFileStorage storage, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            if (!await repository.HasProjectContentReadAccessAsync(projectId, actor, role, cancellationToken)) return Results.Forbid();
            var project = await repository.FindProjectAsync(projectId, cancellationToken);
            if (project is null) return Results.NotFound();
            var item = (await previewService.ListProjectItemsAsync(projectId, releasePackageId, cancellationToken))
                .FirstOrDefault(value => value.DocumentId == documentId);
            if (item is null) return Results.NotFound();
            if (!item.Succeeded) return Results.Conflict(new { detail = "该发布文件尚未转出完成，请刷新列表后重试。" });
            await storage.VerifyPreviewFileAsync(project,
                new DocumentPreviewArtifact(item.Format, item.PreviewRelativePath, item.FileLength, item.Sha256, item.Sha256), cancellationToken);
            var path = StorageLocationPolicy.ResolveUnder(project.VaultLocation, item.PreviewRelativePath);
            var stream = await storage.OpenReadAsync(path, cancellationToken);
            return Results.File(stream, item.Format == DocumentPreviewFormat.Pdf ? "application/pdf" : "model/step", enableRangeProcessing: true);
        });

        api.MapPost("/release-packages/{releasePackageId:guid}/preview-items/{documentId:guid}/retry", async (Guid releasePackageId, Guid documentId, HttpContext context, PdmWorkflowService workflow, ReleasePreviewService previewService, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            await workflow.RequireReleasePreviewRetryAccessAsync(releasePackageId, actor, role, cancellationToken);
            var item = await previewService.RetryItemAsync(releasePackageId, documentId, actor, cancellationToken);
            return Results.Ok(new ReleasePreviewItemRetryResult(item.Succeeded, MapReleasePreviewItem(item),
                item.Succeeded ? "已重新转出该图档。" : "该图档转出失败，请查看该项说明；其他已成功图档不受影响。"));
        });

        // 批量重试：多个图档合成一次转换请求（引用树只下发一次），比逐条重试快得多。
        api.MapPost("/release-packages/{releasePackageId:guid}/preview-items/retry", async (Guid releasePackageId, ReleasePreviewRetryRequest request, HttpContext context, PdmWorkflowService workflow, ReleasePreviewService previewService, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            await workflow.RequireReleasePreviewRetryAccessAsync(releasePackageId, actor, role, cancellationToken);
            var documentIds = request.DocumentIds?.Where(id => id != Guid.Empty).Distinct().ToArray() ?? [];
            if (documentIds.Length == 0) return Results.BadRequest(new { detail = "请先选择要重试的图档。" });
            var items = await previewService.RetryItemsAsync(releasePackageId, documentIds, actor, cancellationToken, request.StampOnly);
            var retried = items.Where(item => documentIds.Contains(item.DocumentId)).Select(MapReleasePreviewItem).ToArray();
            var failed = retried.Count(item => !item.Succeeded);
            return Results.Ok(new ReleasePreviewItemsRetryResult(true, retried,
                failed == 0 ? $"已重新转出 {retried.Length} 项。" : $"重试完成：成功 {retried.Length - failed} 项，失败 {failed} 项。"));
        });

        api.MapPost("/projects/{projectId:guid}/release-preview-items/archive", async (Guid projectId, ReleasePreviewArchiveRequest request, HttpContext context, IPdmRepository repository, IFileStorage storage, ReleasePreviewService previewService, IOptions<PdmStorageOptions> storageOptions, TimeProvider timeProvider, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            if (!await repository.HasProjectContentReadAccessAsync(projectId, actor, role, cancellationToken)) return Results.Forbid();
            var project = await repository.FindProjectAsync(projectId, cancellationToken);
            if (project is null) return Results.NotFound();
            var items = (await previewService.ListProjectItemsAsync(projectId, request.ReleasePackageId, cancellationToken))
                .Where(item => item.Succeeded && !string.IsNullOrWhiteSpace(item.PreviewRelativePath))
                .Where(item => request.DocumentIds is not { Count: > 0 } || request.DocumentIds.Contains(item.DocumentId))
                .ToArray();
            if (items.Length == 0) return Results.BadRequest(new { detail = "所选图档还没有可下载的STEP/PDF文件。" });

            var vaultRoot = StorageLocationPolicy.Normalize(project.VaultLocation);
            var tempRoot = StorageLocationPolicy.Normalize(storageOptions.Value.UploadTempRoot);
            Directory.CreateDirectory(tempRoot);
            var archivePath = Path.Combine(tempRoot, $"release-preview-{Guid.NewGuid():N}.zip");
            var stream = new FileStream(archivePath, FileMode.Create, FileAccess.ReadWrite, FileShare.None, 128 * 1024, FileOptions.DeleteOnClose);
            try
            {
                using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
                {
                    foreach (var item in items)
                    {
                        await storage.VerifyPreviewFileAsync(project, new DocumentPreviewArtifact(item.Format, item.PreviewRelativePath, item.FileLength, item.Sha256, item.Sha256), cancellationToken);
                        var extension = item.Format == DocumentPreviewFormat.Pdf ? ".pdf" : ".step";
                        var entry = archive.CreateEntry($"{item.ReleasePackageNumber}/{item.DrawingNumber}{extension}", CompressionLevel.Fastest);
                        await using var target = entry.Open();
                        await using var source = await storage.OpenReadAsync(StorageLocationPolicy.ResolveUnder(vaultRoot, item.PreviewRelativePath), cancellationToken);
                        await source.CopyToAsync(target, cancellationToken);
                    }
                }
            }
            catch
            {
                await stream.DisposeAsync();
                throw;
            }
            stream.Position = 0;
            return Results.Stream(stream, "application/zip", $"图纸转出-{timeProvider.GetLocalNow():yyyyMMdd-HHmmss}.zip");
        });

        api.MapPost("/release-packages/{releasePackageId:guid}/submit", async (Guid releasePackageId, HttpContext context, IPdmRepository repository, PdmWorkflowService workflow, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            var result = await workflow.SubmitReleasePackageAsync(releasePackageId, actor, role, cancellationToken);
            return await ProjectBomAccess.ReleaseResultAsync(repository, actor, result, cancellationToken);
        });

        api.MapPost("/release-packages/{releasePackageId:guid}/withdraw", async (Guid releasePackageId, LifecycleActionRequest request, HttpContext context, IPdmRepository repository, PdmWorkflowService workflow, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            var result = await workflow.WithdrawReleasePackageAsync(releasePackageId, actor, role, request.Comment, cancellationToken);
            return await ProjectBomAccess.ReleaseResultAsync(repository, actor, result, cancellationToken);
        });

        api.MapGet("/projects/{projectId:guid}/release-drawing-reviews", async (Guid projectId, HttpContext context, IPdmRepository repository, CancellationToken ct) =>
        {
            var (actor, role) = CurrentUser(context.User);
            await ProjectPermissionPolicy.RequireAsync(repository,projectId,actor,role,"release.view",ct);
            var access = await ProjectBomAccess.ReadAsync(repository, projectId, actor, ct);
            return Results.Ok((await repository.ListReleasePackagesAsync(projectId, ct))
                .Where(p => p.DrawingReview is not null).Select(access.VisibleSnapshot));
        });
        api.MapReleaseReview();
        api.MapPost("/release-packages/{releasePackageId:guid}/drawing-review", async (Guid releasePackageId, ReleaseDrawingReviewDecision request, HttpContext context, ReleaseDrawingReviewService service, PdmWorkflowService workflow, ReleasePublishingCoordinator publishingCoordinator, CancellationToken ct) =>
        {
            var (actor, role) = CurrentUser(context.User);

            var result = await service.DecideAndAdvanceAsync(releasePackageId,request with { EmergencyReason=null },actor,role,workflow,ct);
            if (result.State == ReleasePackageState.Publishing) publishingCoordinator.TryStart("DrawingNodeApproval");
            return Results.Ok(result);
        });
        api.MapPost("/release-packages/{releasePackageId:guid}/drawing-review/emergency", async (Guid releasePackageId, ReleaseDrawingReviewDecision request, HttpContext context, ReleaseDrawingReviewService service, PdmWorkflowService workflow, ReleasePublishingCoordinator publishingCoordinator, CancellationToken ct) =>
        {
            var (actor, role) = CurrentUser(context.User);
            var result = await service.DecideAndAdvanceAsync(releasePackageId,request,actor,role,workflow,ct,emergencySubstitute:true);
            if (result.State == ReleasePackageState.Publishing) publishingCoordinator.TryStart("DrawingNodeApproval");
            return Results.Ok(result);
        });
        api.MapPost("/release-packages/{releasePackageId:guid}/drawing-review/node", async (Guid releasePackageId, ReleaseDrawingNodeDecision request, HttpContext context, ReleaseDrawingReviewService service, PdmWorkflowService workflow, ReleasePublishingCoordinator publishingCoordinator, CancellationToken ct) =>
        {
            var (actor, role) = CurrentUser(context.User);

            var result = await service.CompleteNodeAsync(releasePackageId,request with { EmergencyReason=null },actor,role,workflow,ct);
            if (result.State == ReleasePackageState.Publishing) publishingCoordinator.TryStart("DrawingNodeApproval");
            return Results.Ok(result);
        });
        api.MapPost("/release-packages/{releasePackageId:guid}/drawing-review/node/emergency", async (Guid releasePackageId, ReleaseDrawingNodeDecision request, HttpContext context, ReleaseDrawingReviewService service, PdmWorkflowService workflow, ReleasePublishingCoordinator publishingCoordinator, CancellationToken ct) =>
        {
            var (actor, role) = CurrentUser(context.User);
            if (request.Decision == ApprovalDecision.Rejected && string.IsNullOrWhiteSpace(request.EmergencyReason))
                throw new PdmRuleException("请填写退回原因。");
            var result = await service.CompleteNodeAsync(releasePackageId,request,actor,role,workflow,ct,emergencySubstitute:true);
            if (result.State == ReleasePackageState.Publishing) publishingCoordinator.TryStart("DrawingNodeApproval");
            return Results.Ok(result);
        });
        api.MapPost("/release-packages/{releasePackageId:guid}/drawing-review/{documentId:guid}/preview", async (Guid releasePackageId, Guid documentId, HttpContext context, ReleaseDrawingReviewService service, PdmWorkflowService workflow, CancellationToken ct) =>
        {
            var (actor, role) = CurrentUser(context.User);
            var (_,item) = await service.ReadAsync(releasePackageId,documentId,actor,role,ct);
            await workflow.AuditVersionReadAsync(documentId,item.VersionId,actor,role,"release.drawing-review.generate",ct);
            return Results.Ok(await service.GeneratePreviewAsync(releasePackageId,documentId,actor,role,ct));
        });
        api.MapGet("/release-packages/{releasePackageId:guid}/drawing-review/{documentId:guid}/preview", async (Guid releasePackageId, Guid documentId, HttpContext context, ReleaseDrawingReviewService service, IFileStorage storage, PdmWorkflowService workflow, CancellationToken ct) =>
        {
            var (actor, role) = CurrentUser(context.User);
            var (project,item) = await service.ReadAsync(releasePackageId,documentId,actor,role,ct);
            if (item.Preview is not { Format: DocumentPreviewFormat.Pdf } preview || preview.SourceSha256!=item.Sha256)
                throw new PdmRuleException("此冻结版本尚无PDF预览，请生成审核预览后查看。");
            await workflow.AuditVersionReadAsync(documentId,item.VersionId,actor,role,"release.drawing-review.read",ct);
            await storage.VerifyPreviewFileAsync(project,preview,ct);
            var stream = await storage.OpenReadAsync(StorageLocationPolicy.ResolveUnder(project.VaultLocation,preview.StorageRelativePath),ct);
            return Results.File(stream,"application/pdf",enableRangeProcessing:true);
        });

        api.MapGet("/release-packages/{releasePackageId:guid}/item-comments", async (Guid releasePackageId, HttpContext context, ReleaseItemCommentService comments, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(await comments.ListAsync(releasePackageId, actor, role, cancellationToken));
        });

        api.MapPost("/release-packages/{releasePackageId:guid}/item-comments", async (Guid releasePackageId, AddReleaseItemCommentRequest request, HttpContext context, ReleaseItemCommentService comments, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(await comments.AddAsync(releasePackageId, request.BomItemId, request.Comment, actor, role, cancellationToken));
        });

        api.MapPost("/approval-tasks/{taskId:guid}/decision", async (Guid taskId, ApprovalRequest request, HttpContext context, PdmWorkflowService workflow, ReleasePublishingCoordinator publishingCoordinator, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            var decided = await workflow.DecideAsync(taskId, actor, role, request.Decision, request.Comment, cancellationToken, publishImmediately: false, businessNote: request.BusinessNote);
            if (decided.State == ReleasePackageState.Publishing) publishingCoordinator.TryStart("FinalApproval");
            return Results.Ok(decided);
        });

        api.MapGet("/approval-tasks/{taskId:guid}/transfer-candidates", async (Guid taskId, HttpContext context, PdmWorkflowService workflow, CancellationToken cancellationToken) =>
        {
            var (actor, _) = CurrentUser(context.User);
            var candidates = await workflow.ListApprovalTransferCandidatesAsync(taskId, actor, cancellationToken);
            return Results.Ok(candidates.Select(item => new ApprovalTransferCandidateResponse(item.Username, item.DisplayName)));
        });

        api.MapPost("/approval-tasks/{taskId:guid}/transfer", async (Guid taskId, ApprovalTransferRequest request, HttpContext context, PdmWorkflowService workflow, CancellationToken cancellationToken) =>
        {
            var (actor, _) = CurrentUser(context.User);
            return Results.Ok(await workflow.TransferApprovalAsync(taskId, actor, request.TargetUsername, request.Comment, cancellationToken));
        });

        api.MapPost("/approval-tasks/{taskId:guid}/emergency-decision", async (Guid taskId, EmergencyApprovalRequest request, HttpContext context, PdmWorkflowService workflow, ReleasePublishingCoordinator publishingCoordinator, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            var decided = await workflow.EmergencyDecideAsync(taskId, actor, role, request.Decision, request.Reason, cancellationToken, publishImmediately: false);
            if (decided.State == ReleasePackageState.Publishing) publishingCoordinator.TryStart("EmergencyFinalApproval");
            return Results.Ok(decided);
        });

        api.MapGet("/approval-tasks/{taskId:guid}/emergency-capability", async (Guid taskId, HttpContext context, PdmWorkflowService workflow, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(new { CanDecide = await workflow.CanEmergencyDecideAsync(taskId, actor, role, cancellationToken) });
        });

        api.MapGet("/approval-tasks/mine", async (HttpContext context, IPdmRepository repository, PdmWorkflowService workflow, ProjectWorkGate workGate, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            var user = await repository.FindUserAsync(actor, cancellationToken);
            if (user is not { IsActive: true }) return Results.Ok(Array.Empty<MyApprovalTaskResponse>());
            var projects = (await repository.ListProjectHeadersAsync(cancellationToken))
                .Where(p => WorkflowApprovalPolicy.Eligible(user, p)).ToArray();
            var stopped = await workGate.ReadAsync(projects, cancellationToken);
            var releaseProjects = projects.Where(project => !stopped.ContainsKey(project.Id)).ToArray();
            var pending = await repository.ListPendingApprovalTasksByProjectAsync(releaseProjects.Select(p => p.Id).ToArray(), cancellationToken);
            var results = new List<MyApprovalTaskResponse>();
            await ElectricalApprovalEndpoints.AppendPendingAsync(repository, actor, releaseProjects, pending, results, cancellationToken);
            await AssignedApprovalEndpoints.AppendAsync(context.RequestServices, repository, user, projects, results, cancellationToken);
            var notifications = TenantContext.Current?.HasPermission(AuthorizationActions.BusinessNotifications) == true;
            var grants = await AuthorizationPolicy.ReadProjectGrantsAsync(repository,
                pending.Where(group => group.Any(t => !t.ElectricalApproval)).Select(group => group.Key).ToArray(), projects, actor, cancellationToken);
            foreach (var project in releaseProjects)
            {
                grants.TryGetValue(project.Id, out var grant);
                var regular = notifications && grant is not null && grant.Allows(PermissionCodes.ProjectView)
                    && grant.Allows(PermissionCodes.ProjectContentView) && grant.Allows(ProjectCenterPermissions.Write)
                    && grant.Allows(ProjectCenterPermissions.Tab("release"));
                foreach (var task in pending[project.Id])
                {
                    if (task.ElectricalApproval) continue;
                    var canDecide = task.Participants?.CanSign(actor) ?? string.Equals(task.Assignee, actor, StringComparison.OrdinalIgnoreCase);
                    if (!canDecide && (!regular || !grant!.Allows(PermissionCodes.ApprovalEmergencySubstitute)
                        || !await workflow.CanEmergencyDecideAsync(task.Id, actor, role, cancellationToken, businessInbox: true))) continue;
                    results.Add(new MyApprovalTaskResponse(
                        task.Id, project.Id, project.Code, project.Name, task.ReleasePackageId, task.ReleasePackageNumber,
                        task.Stage, task.PackageState, task.CreatedAt, canDecide)
                    {
                        Submitter = task.SubmittedBy,
                        AssignedKind = canDecide && (!regular || !WorkflowApprovalPolicy.Allows(grant!.Permissions, PermissionCodes.ReleaseNodeApprove)
                            || task.Scope == ReleaseScope.PlannedOutsidePurchase && (!grant.Allows("bom.mechanical.row.view")
                                || !grant.Allows("bom.electrical.row.view")))
                            ? "release" : null
                    });
                }
            }
            return Results.Ok(await AssignedApprovalEndpoints.WithInitiatorsAsync(repository, results, cancellationToken));
        }).AddEndpointFilter<DatabaseReadFilter>();

        api.MapGet("/project-activities/mine", async (HttpContext context, IPdmRepository repository, TimeProvider clock, CancellationToken ct) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return Results.Ok(await ProjectActivityFeed.ReadAsync(repository, actor, role, clock.GetUtcNow(), ct));
        });

        api.MapGet("/notifications/mine", async (int? take, bool? includePopups, bool? groupStockAlerts, bool? includePlanTodos, bool? includeWorkItems, bool? persistentPopups, ProjectPlanningService planning, HttpContext context, IPdmRepository repository, NotificationInboxService inbox, QualityReviewService quality, ProjectWorkGate workGate, NotificationReminderService reminders, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            var returnComments = includePopups == true ? new Dictionary<Guid, string>() : null;
            await inbox.ReconcileAsync(actor, cancellationToken, returnComments);
            var limit = Math.Clamp(take ?? 100, 1, 200);
            var notifications = await repository.ListUserNotificationsAsync(actor, limit, cancellationToken,
                excludeStockAlerts: includeWorkItems == true || groupStockAlerts == true && includePopups != true && TenantContext.CompanyId.HasValue);
            IReadOnlyList<StockAlertGroup>? stockAlerts = null;
            var canReceive = (includeWorkItems == true || includePlanTodos == true || groupStockAlerts == true)
                && await NotificationRecipientPolicy.CanReceiveAsync(repository, actor, cancellationToken);
            if (includeWorkItems == true)
            {
                stockAlerts = [];
                var services = context.RequestServices;
                var work = canReceive && TenantContext.CompanyId is Guid currentCompany
                    ? await InboxWork.ProjectAsync(repository, inbox, workGate, services.GetRequiredService<IProjectApplicationRepository>(),
                        services.GetRequiredService<IProjectPlanningRepository>(), services.GetRequiredService<IMaterialRepository>(),
                        services.GetRequiredService<IReleaseDeliveryStore>(), services.GetRequiredService<StockedMaterialService>(),
                        actor, role, currentCompany, cancellationToken, services.GetRequiredService<IProjectBudgetRepository>())
                    : TenantContext.CompanyId is Guid applicationCompany
                        ? await InboxWork.ApplicationsAsync(repository, services.GetRequiredService<IProjectApplicationRepository>(),
                            actor, role, applicationCompany, cancellationToken) : [];
                notifications = notifications.Where(InboxWork.IsNotice).Concat(work).ToArray();
            }
            else if (groupStockAlerts == true && TenantContext.CompanyId is Guid company && canReceive)
            {
                stockAlerts = await repository.ListStockAlertGroupsAsync(actor, company, limit, cancellationToken);
                // Raw reminders still drive configured popups. Keep their volume from crowding other messages out of the list.
                if (notifications.Count == limit && notifications.Any(StockAlertNotifications.IsStockAlert))
                {
                    var ordinary = await repository.ListUserNotificationsAsync(actor, limit, cancellationToken, excludeStockAlerts: true);
                    notifications = notifications.Where(StockAlertNotifications.IsStockAlert).Concat(ordinary).ToArray();
                }
            }
            notifications = await workGate.ExcludeStoppedNoticesAsync(notifications, cancellationToken);
            notifications = await quality.FilterNotificationsAsync(notifications, actor, cancellationToken);
            var reworkProjects = new HashSet<Guid>();
            foreach (var projectId in notifications.Where(item => ReleaseDrawingReworkNotifications.IsDrawingReworkCategory(item.Category))
                .Select(item => item.ProjectId).OfType<Guid>().Distinct())
                if (await ReleaseDrawingReworkNotifications.CanReadAsync(repository, projectId, actor, cancellationToken)) reworkProjects.Add(projectId);
            notifications = notifications.Where(item => !ReleaseDrawingReworkNotifications.IsDrawingReworkCategory(item.Category)
                || item.ProjectId is Guid projectId && reworkProjects.Contains(projectId)).ToArray();
            var oplProjects = new HashSet<Guid>();
            foreach (var projectId in notifications.Where(item => item.Category == ProjectOplService.AssignmentCategory)
                .Select(item => item.ProjectId).OfType<Guid>().Distinct())
                if (await ProjectOplService.CanRespondAsync(repository, projectId, actor, cancellationToken)) oplProjects.Add(projectId);
            notifications = await ApprovalCopyPresentation.EnrichAsync(repository, notifications.Where(item => item.Category != ProjectOplService.AssignmentCategory
                || item.ProjectId is Guid projectId && oplProjects.Contains(projectId)).ToArray(), actor, role, cancellationToken);
            var visible = notifications.Select(item => item.Category is "ExpenseApprovalPending" or "ExpenseApprovalResult" or "ExpenseApprovalCopy"
                ? item with { Content = "费用申请状态已更新，请进入费用申请查看并处理。金额按当前权限显示。" } : item).ToArray();
            if (returnComments is null && groupStockAlerts != true && includePlanTodos != true && includeWorkItems != true)
                return Results.Ok(await reminders.DisplayInboxAsync(TenantContext.Current, visible, cancellationToken));
            UserNotification[] materialTasks = [];
            if ((includeWorkItems == true || includePopups == true) && TenantContext.Current is { } tenant
                && repository is IMaterialWatchStore && (canReceive || includeWorkItems != true
                    && await NotificationRecipientPolicy.CanReceiveAsync(repository, actor, cancellationToken)))
            {
                materialTasks = await context.RequestServices.GetRequiredService<MaterialWatchService>().MineAsync(tenant, cancellationToken);
                visible = visible.Concat(materialTasks.Where(n => includeWorkItems == true || n.Category == UnreleasedMaterials.Category)).ToArray();
            }
            var popupInbox = returnComments is null
                ? new NotificationInboxWithPopups(await reminders.DisplayInboxAsync(TenantContext.Current, visible, cancellationToken), [])
                : persistentPopups == true
                    ? await reminders.PersistentPopupInboxAsync(TenantContext.Current, visible,
                        materialTasks.Where(item => item.Category == UnreleasedMaterials.Category).ToArray(), returnComments, cancellationToken)
                    : await reminders.PopupInboxAsync(TenantContext.Current, visible, returnComments, cancellationToken);
            var planTodos = includePlanTodos == true && canReceive
                ? await planning.ListMyPlanTodosAsync(actor, TenantContext.CompanyId, cancellationToken) : [];
            return Results.Ok(popupInbox with { StockAlertGroups = stockAlerts, PlanTodos = planTodos });
        });

        api.MapGet("/notifications/stock-alerts/{day}", async (DateOnly day, HttpContext context, IPdmRepository repository, CancellationToken ct) =>
        {
            var (actor, _) = CurrentUser(context.User);
            if (TenantContext.CompanyId is not Guid company || !await NotificationRecipientPolicy.CanReceiveAsync(repository, actor, ct))
                return Results.Forbid();
            if (day == DateOnly.MaxValue || day == DateOnly.MinValue) throw new PdmRuleException("提醒日期无效，请刷新消息后重试。");
            return Results.Ok(await repository.ListStockAlertsForDayAsync(actor, company, day, ct));
        }).AddEndpointFilter<DatabaseReadFilter>();

        api.MapPost("/notifications/stock-alerts/{day}/read", async (DateOnly day, StockAlertReadRequest request, HttpContext context,
            IPdmRepository repository, TimeProvider clock, CancellationToken ct) =>
        {
            var (actor, _) = CurrentUser(context.User);
            if (TenantContext.CompanyId is not Guid company || !await NotificationRecipientPolicy.CanReceiveAsync(repository, actor, ct))
                return Results.Forbid();
            var now = clock.GetUtcNow();
            if (day == DateOnly.MaxValue || day == DateOnly.MinValue || request.Through > now || StockAlertNotifications.Day(request.Through) != day
                || request.MaterialKey is { } key && (string.IsNullOrWhiteSpace(key) || key.Length > 400))
                throw new PdmRuleException("提醒记录已变化，请刷新消息后重试。");
            await repository.MarkStockAlertsReadAsync(actor, company, day, request.Through, request.MaterialKey, now, ct);
            return Results.Ok(await repository.ListStockAlertsForDayAsync(actor, company, day, ct));
        });

        api.MapPost("/notifications/{notificationId:guid}/complete", async (Guid notificationId, DateTimeOffset createdAt,
            HttpContext context, IPdmRepository repository, ProjectWorkGate gate, TimeProvider clock, CancellationToken ct) =>
        {
            if (TenantContext.CompanyId is not Guid company) return Results.Forbid();
            await InboxWork.CompleteAsync(repository, gate, notificationId, CurrentUser(context.User).Item1, company, createdAt, clock, ct);
            return Results.NoContent();
        });

        api.MapPost("/notifications/{notificationId:guid}/read", async (Guid notificationId, HttpContext context, IPdmRepository repository, TimeProvider timeProvider, CancellationToken cancellationToken) =>
        {
            var (actor, _) = CurrentUser(context.User);
            await repository.MarkUserNotificationReadAsync(notificationId, actor, timeProvider.GetUtcNow(), cancellationToken);
            return Results.NoContent();
        });

        api.MapPost("/notifications/read-all", async (HttpContext context, IPdmRepository repository, TimeProvider timeProvider, CancellationToken cancellationToken) =>
        {
            var (actor, _) = CurrentUser(context.User);
            await repository.MarkAllUserNotificationsReadAsync(actor, timeProvider.GetUtcNow(), cancellationToken);
            return Results.NoContent();
        });

        api.MapGet("/projects/{projectId:guid}/versions", async (Guid projectId, HttpContext context, IPdmRepository repository, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            if (!await repository.HasProjectContentReadAccessAsync(projectId, actor, role, cancellationToken)) return Results.Forbid();
            var folders = await repository.ListProjectFoldersAsync(projectId, actor, role, cancellationToken);
            var visibleFolderIds = folders.Where(folder => (folder.EffectiveAccess & FolderAccess.View) != 0).Select(folder => folder.Id).ToHashSet();
            var documents = (await repository.ListDocumentsAsync(projectId, cancellationToken))
                .Where(document => document.FolderId is Guid folderId && visibleFolderIds.Contains(folderId))
                .ToDictionary(document => document.Id);
            var headers = await repository.ListDocumentVersionHeadersAsync(documents.Keys, cancellationToken);
            var versions = headers.Select(version =>
            {
                var document = documents[version.DocumentId];
                return new ProjectVersionResponse(
                    version.Id, document.Id, document.DrawingNumber, document.Name, document.FileName,
                    version.Revision, version.Status, version.CreatedBy, version.CreatedAt, version.ChangeNote);
            });
            return Results.Ok(versions.OrderByDescending(item => item.CreatedAt));
        });

        api.MapGet("/projects/{projectId:guid}/overview-records", async (Guid projectId, HttpContext context, IPdmRepository repository, CancellationToken ct) =>
        {
            var (actor, role) = CurrentUser(context.User);
            var projects = await repository.ListProjectHeadersForUserAsync(actor, role, ct);
            var selected = projects.FirstOrDefault(project => project.Id == projectId);
            if (selected is null) return Results.Forbid();
            var rootId = selected.RootProjectId ?? selected.ParentProjectId ?? selected.Id;
            var ids = projects.Where(project => project.Id == rootId || project.ParentProjectId == rootId || project.RootProjectId == rootId)
                .Select(project => project.Id).ToArray();
            return Results.Ok(await repository.ListProjectOverviewRecordsAsync(ids, 200, ct));
        });

        api.MapGet("/projects/{projectId:guid}/audit", async (Guid projectId, int? take, HttpContext context, IPdmRepository repository, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            return !await repository.HasProjectReadAccessAsync(projectId, actor, role, cancellationToken)
                ? Results.Forbid()
                : Results.Ok(await repository.ListProjectRecordAuditAsync(projectId, take ?? 100, cancellationToken));
        });

        api.MapGet("/projects/{projectId:guid}/record-audits", ProjectRecordAuditRead.HandleAsync);

        api.MapPost("/projects/{projectId:guid}/manager-notes", async (Guid projectId, AddProjectManagerNoteRequest request, HttpContext context, IPdmRepository repository, TimeProvider timeProvider, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            var content = TrimToNull(request.Content, 1000, "备注");
            if (content is null) return Results.BadRequest(new { message = "请输入备注内容。" });
            var project = await repository.FindProjectAsync(projectId, cancellationToken);
            if (project is null) return Results.NotFound();
            var rootProjectId = project.RootProjectId ?? project.ParentProjectId ?? project.Id;
            var rootProject = rootProjectId == project.Id ? project : await repository.FindProjectAsync(rootProjectId, cancellationToken) ?? project;
            if (!await AuthorizationPolicy.CanAsync(repository, project.Id, actor, "project.record.manage", cancellationToken)) return Results.Forbid();
            var note = new AuditEntry(Guid.NewGuid(), timeProvider.GetUtcNow(), actor, "project.manager-note", nameof(Project), projectId.ToString(), content);
            await repository.AppendAuditAsync(note, cancellationToken);
            return Results.Ok(note);
        });

        api.MapPost("/projects/{projectId:guid}/todos", async (Guid projectId, CreateProjectTodoRequest request, HttpContext context, IPdmRepository repository, TimeProvider timeProvider, ProjectWorkGate workGate, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            var content = TrimToNull(request.Content, 1000, "待办内容");
            if (content is null) return Results.BadRequest(new { message = "请输入待办内容。" });
            var project = await repository.FindProjectAsync(projectId, cancellationToken);
            if (project is null) return Results.NotFound();
            var rootProjectId = project.RootProjectId ?? project.ParentProjectId ?? project.Id;
            var rootProject = rootProjectId == project.Id ? project : await repository.FindProjectAsync(rootProjectId, cancellationToken) ?? project;
            if (!await AuthorizationPolicy.CanAsync(repository, project.Id, actor, "project.record.manage", cancellationToken)) return Results.Forbid();

            await workGate.RequireRunningAsync(project.Id, cancellationToken);
            var recipients = (request.RecipientUsernames ?? [])
                .Select(username => username?.Trim())
                .Where(username => !string.IsNullOrWhiteSpace(username))
                .Select(username => username!)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            if (recipients.Length == 0) return Results.BadRequest(new { message = "请选择至少一名待办接收人。" });
            var users = (await repository.ListUsersAsync(cancellationToken)).ToDictionary(user => user.Username, StringComparer.OrdinalIgnoreCase);
            var unavailable = recipients.FirstOrDefault(username => !users.TryGetValue(username, out var user) || !user.IsActive);
            if (unavailable is not null) return Results.BadRequest(new { message = $"待办接收人不存在或已停用：{unavailable}" });
            if (request.SourceNoteId is Guid sourceNoteId && !await repository.MatchesProjectManagerNoteAsync(sourceNoteId, projectId, actor, content, cancellationToken))
                return Results.BadRequest(new { message = "无法关联当前项目的原日志，请刷新后重试。" });

            var now = timeProvider.GetUtcNow();
            var linked = request.SourceNoteId.HasValue;
            if (linked) now = now.AddTicks(-(now.Ticks % TimeSpan.TicksPerMicrosecond));
            var operationId = linked ? StableProjectTodoId(new
            {
                kind = "project-note-todo", request.SourceNoteId, request.DueDate,
                recipients = recipients.Select(username => users[username].Username.ToUpperInvariant()).Order(StringComparer.Ordinal).ToArray()
            }) : Guid.NewGuid();
            var sourceKey = $"project-todo:{projectId:N}:{operationId:N}";
            var title = $"{project.Code} 待办事项";
            var notifications = recipients.Select(recipient => new UserNotification(
                linked ? StableProjectTodoId(new { kind = "project-note-notification", operationId, recipient = users[recipient].Username.ToUpperInvariant() }) : Guid.NewGuid(),
                recipient, "ProjectTodo", title, content, projectId, null, sourceKey, now, null, request.DueDate)).ToArray();
            var recipientNames = recipients.Select(username => users[username].DisplayName).ToArray();
            var dueDateText = request.DueDate is DateOnly dueDate ? $"；截止 {dueDate:yyyy-MM-dd}" : string.Empty;
            var audit = new AuditEntry(linked ? operationId : Guid.NewGuid(), now, actor, "project.todo.create", nameof(Project), projectId.ToString(),
                $"创建待办并推送给 {string.Join("、", recipientNames)}{dueDateText}：{content}") { RelatedProjectNoteId = request.SourceNoteId };
            if (linked)
            {
                var committedAt = await repository.SaveLinkedProjectTodoAsync(audit, notifications, cancellationToken);
                return Results.Ok(notifications.Select(item => item with { CreatedAt = committedAt }).ToArray());
            }
            await repository.CreateUserNotificationsAsync(notifications, cancellationToken);
            await repository.AppendAuditAsync(audit, cancellationToken);
            return Results.Ok(notifications);

            static Guid StableProjectTodoId(object identity) => new(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(identity)).AsSpan(0, 16));
        });

        api.MapPost("/uploads/sessions", async (StartUploadRequest request, HttpContext context, PdmWorkflowService workflow, IFileStorage storage, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            await workflow.RequireProjectSubmissionAccessAsync(request.ProjectId, actor, role, "上传存档文件", cancellationToken);
            if (request.BatchId.HasValue || request.DocumentId.HasValue || request.CheckoutSessionId.HasValue)
            {
                if (request.BatchId is not Guid batchId || batchId == Guid.Empty || request.DocumentId is not Guid documentId || documentId == Guid.Empty
                    || request.CheckoutSessionId is not Guid sessionId || sessionId == Guid.Empty)
                    throw new PdmRuleException("整批上传需要完整的批次、图档和编辑会话编号，请刷新后重试。");
                return Results.Ok(await storage.StartArchiveUploadAsync(request.ProjectId, request.FileName, request.TotalLength, request.Sha256,
                    actor, new ArchiveUploadContext(batchId, documentId, sessionId), cancellationToken));
            }
            return Results.Ok(await storage.StartUploadAsync(request.ProjectId, request.FileName, request.TotalLength, request.Sha256, cancellationToken, actor));
        });

        api.MapGet("/uploads/sessions/{sessionId:guid}", async (Guid sessionId, HttpContext context, IPdmRepository repository, IFileStorage storage, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            var session = await storage.GetUploadSessionAsync(sessionId, cancellationToken);
            session.RequireOwner(actor);
            if (!await repository.HasProjectContentReadAccessAsync(session.ProjectId, actor, role, cancellationToken)) return Results.Forbid();
            return Results.Ok(session);
        });

        api.MapPut("/uploads/sessions/{sessionId:guid}/chunks/{chunkIndex:int}", async (Guid sessionId, int chunkIndex, HttpRequest request, HttpContext context, IPdmRepository repository, PdmWorkflowService workflow, IFileStorage storage, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            var session = await storage.GetUploadSessionAsync(sessionId, cancellationToken);
            session.RequireOwner(actor);
            if (session.Owner is null)
                await workflow.RequireProjectSubmissionAccessAsync(session.ProjectId, actor, role, "上传存档文件", cancellationToken);
            else if (!await repository.HasProjectContentReadAccessAsync(session.ProjectId, actor, role, cancellationToken))
                return Results.Forbid();
            return Results.Ok(await storage.WriteChunkAsync(sessionId, chunkIndex, request.Body, cancellationToken));
        });

        api.MapPost("/uploads/sessions/{sessionId:guid}/complete", async (Guid sessionId, CompleteUploadRequest request, HttpContext context, PdmWorkflowService workflow, IFileStorage storage, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            var session = await storage.GetUploadSessionAsync(sessionId, cancellationToken);
            session.RequireOwner(actor);
            await workflow.RequireProjectSubmissionAccessAsync(session.ProjectId, actor, role, "完成存档上传", cancellationToken);
            return Results.Ok(await storage.CompleteUploadAsync(sessionId, request.RelativeTargetPath, cancellationToken));
        });

        api.MapGet("/projects/{projectId:guid}/storage-status", async (Guid projectId, HttpContext context, IPdmRepository repository, IFileStorage storage, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            if (!await repository.HasProjectReadAccessAsync(projectId, actor, role, cancellationToken)) return Results.Forbid();
            var project = await repository.FindProjectAsync(projectId, cancellationToken);
            if (project is null)
            {
                return Results.NotFound();
            }

            var vaultAvailable = await storage.IsAvailableAsync(project.VaultLocation, cancellationToken);
            var releaseAvailable = await storage.IsAvailableAsync(project.ReleaseLocation, cancellationToken);
            return Results.Ok(new { projectId, vaultAvailable, releaseAvailable });
        });

        api.MapGet("/audit", async (int? take, HttpContext context, IPdmRepository repository, CancellationToken cancellationToken) =>
        {
            var (actor, role) = CurrentUser(context.User);
            if (!await repository.HasUserPermissionAsync(actor, role, PermissionCodes.AuditView, cancellationToken)) return Results.Forbid();
            return Results.Ok(await repository.ListAuditAsync(actor, role, take ?? 100, cancellationToken));
        });
    }

    private static async Task<IResult> HealthAsync(HttpContext context, IOptions<PdmDatabaseOptions> options, ILoggerFactory loggerFactory, CancellationToken cancellationToken)
    {
        if (context.RequestServices.GetRequiredService<U9RuntimePolicy>().ReadOnly)
            context.Response.Headers["X-UPLM-U9-Mode"] = "read-only";
        var provider = options.Value.Provider;
        var apiPort = context.Connection.LocalPort;
        if (!string.Equals(provider, "MySql", StringComparison.OrdinalIgnoreCase))
        {
            return Results.Ok(new { status = "ok", service = PlmHttpContract.ApiService, database = provider, apiPort, mysqlPort = 0 });
        }

        uint mysqlPort = 0;
        try
        {
            var connectionSettings = new MySqlConnectionStringBuilder(options.Value.ConnectionString);
            mysqlPort = connectionSettings.Port;
            await using var connection = new MySqlConnection(connectionSettings.ConnectionString);
            await connection.OpenAsync(cancellationToken);
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT DATABASE()";
            var databaseName = Convert.ToString(await command.ExecuteScalarAsync(cancellationToken));
            return Results.Ok(new { status = "ok", service = PlmHttpContract.ApiService, database = "MySql", databaseName, apiPort, mysqlPort });
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            loggerFactory.CreateLogger("PdmHealth").LogWarning(exception, "数据库健康检查失败。");
            return Results.Json(new { status = "degraded", service = PlmHttpContract.ApiService, database = "MySql", error = "数据库连接不可用，请查看服务端日志。", apiPort, mysqlPort }, statusCode: StatusCodes.Status503ServiceUnavailable);
        }
    }

    private static async Task<Guid> RequireBomEntryOptionsProjectAsync(IPdmRepository repository, Guid projectId, string actor, CancellationToken ct)
    {
        var project = await AuthorizationPolicy.CreateContextAsync(repository, projectId, actor, ct);
        if (TenantContext.CompanyId is not { } companyId || project is null || project.Project.OrganizationId != companyId
            || !AuthorizationPolicy.Decide(await repository.GetAuthorizationSettingsAsync(ct), project, ProjectCenterPermissions.Tab("bom")).Allowed)
            throw new UnauthorizedAccessException("当前账号无权访问该公司的项目BOM。");
        return companyId;
    }

    internal static (string Actor, UserRole Role) CurrentUser(ClaimsPrincipal principal)
    {
        var actor = principal.Identity?.Name ?? throw new UnauthorizedAccessException("登录信息无效。 ");
        var roleValue = principal.FindFirstValue(ClaimTypes.Role) ?? throw new UnauthorizedAccessException("角色信息无效。 ");
        return (actor, Enum.Parse<UserRole>(roleValue));
    }

    private static bool CanManagePasswordResetRequests(UserRole role) => TenantContext.Current?.HasPermission(PermissionCodes.OrganizationSettingsManage) == true;

    private static OrganizationDirectory ScopeOrganizationDirectory(OrganizationDirectory directory)
    {
        var tenant = TenantContext.Current;
        if (tenant is null || tenant.IsPlatformAdministrator) return directory;
        var unitIds = directory.Units.Where(item => item.OrganizationId == tenant.CompanyId).Select(item => item.Id).ToHashSet();
        return new OrganizationDirectory(
            directory.Organizations.Where(item => item.Id == tenant.CompanyId).ToArray(),
            directory.Units.Where(item => unitIds.Contains(item.Id)).ToArray(),
            directory.Memberships.Where(item => unitIds.Contains(item.UnitId)).ToArray(),
            directory.Managers.Where(item => unitIds.Contains(item.UnitId)).ToArray(),
            directory.Users.Where(item => item.CompanyId == tenant.CompanyId).ToArray());
    }

    private static ReleasePreviewItemResult MapReleasePreviewItem(ReleasePreviewItem item) =>
        new(item.ReleasePackageId, item.ReleasePackageNumber, item.DocumentId, item.DrawingNumber, item.FileName,
            item.Kind.ToString(), item.Format.ToString(), item.Succeeded, item.FileLength, item.Error);

    private static object MapManagedUser(UserAccount user, UserCompanyScope? scope = null, UserAccountOperations? operations = null) => new
    {
        user.Username,
        user.DisplayName,
        Role = user.EffectiveRoleCode,
        Roles = user.EffectiveRoleCodes,
        user.IsActive,
        user.InitialPasswordChangeRequired,
        CompanyId = scope?.PrimaryCompanyId ?? user.CompanyId,
        CrossCompanyView = scope?.CrossCompanyView ?? user.CrossCompanyView,
        AccessibleCompanyIds = scope?.AccessibleCompanyIds ?? Array.Empty<Guid>(),
        CanDeactivate = operations?.CanDeactivate ?? false,
        DeactivateReason = operations?.DeactivateReason,
        CanDelete = operations?.CanDelete ?? false,
        DeleteReason = operations?.DeleteReason,
        DeleteMemberships = operations?.DeleteMemberships,
        CanCheckDelete = operations?.CanCheckDelete ?? false
    };

    private static object MapRolePermissionDirectory(RolePermissionDirectory directory) => new
    {
        directory.Permissions,
        Roles = directory.Roles.Select(role => new
        {
            role.Role,
            role.Name,
            role.Description,
            BaseRole = role.BaseRole.ToString(),
            role.IsSystem,
            role.IsSystemAdministrator,
            Permissions = role.Permissions.Where(code => RolePermissionCatalog.Permissions.Any(item => item.Code == code && !item.Hidden)),
            role.UserCount
        })
    };

    private static object MapProjectPermissionDirectory(ProjectPermissionSettings settings, IReadOnlyDictionary<string, int> usage) => new
    {
        settings.Rules, settings.CustomPositions, settings.SchemaVersion,
        Positions = settings.Positions.Select(item => new { item.Key, item.Name, item.Description, item.Scope, item.IsSystem, item.IsActive, item.SortOrder, ProjectCount = usage.GetValueOrDefault(item.Key) }),
        Permissions = RolePermissionCatalog.Permissions.Where(item => item.Scope == "project" && !item.Hidden)
    };

    private static string? TrimToNull(string? value, int maxLength, string fieldName)
    {
        var normalized = value?.Trim();
        if (string.IsNullOrEmpty(normalized)) return null;
        if (normalized.Length > maxLength) throw new PdmRuleException($"{fieldName}不能超过{maxLength}个字符。");
        return normalized;
    }

    internal static string SafeArchiveSegment(string value)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var name = new string(value.Select(character => invalid.Contains(character) || character is '/' or '\\' ? '_' : character).ToArray());
        return name is "." or ".." ? "_" : name;
    }

    private static string BomExportName(BomKind kind) => kind switch
    {
        BomKind.Standard => "标准件BOM",
        BomKind.NonStandard => "非标件BOM",
        BomKind.Electrical => "电气件BOM",
        _ => "BOM"
    };

    private static string DisplayUserNames(IEnumerable<string?> usernames, OrganizationDirectory directory)
    {
        var names = directory.Users.ToDictionary(item => item.Username, item => item.DisplayName, StringComparer.OrdinalIgnoreCase);
        var values = usernames
            .Where(username => !string.IsNullOrWhiteSpace(username))
            .Select(username => names.TryGetValue(username!, out var displayName) && !string.IsNullOrWhiteSpace(displayName) ? displayName : username!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        return values.Length == 0 ? "—" : string.Join('、', values);
    }

    private static IReadOnlyList<BomWorkbookApprovalEntry> ApprovalPeople(ReleasePackage? package, OrganizationDirectory directory)
    {
        if (package is null || package.ApprovalTasks.Count == 0) return [];
        return package.ApprovalTasks
            .OrderBy(item => item.StepOrder)
            .Select(task => new BomWorkbookApprovalEntry(
                BomExportApprovalLabel(task),
                task.IsSubmitterSkipped ? "自动跳过" : DisplayUserNames([task.DecisionBy ?? task.Assignee], directory)))
            .ToArray();
    }

    private static string BomExportApprovalLabel(ApprovalTask task) => task.Stage switch
    {
        ApprovalStage.MechanicalEngineer or ApprovalStage.HardwareEngineer => "工程师",
        ApprovalStage.MainDesigner => "主设计",
        ApprovalStage.MechanicalSupervisor => "机械主管",
        ApprovalStage.HardwareSupervisor => "硬件主管",
        ApprovalStage.StandardizationSupervisor => "标准化主管",
        _ => string.IsNullOrWhiteSpace(task.StepName) ? task.Stage.ToString() : task.StepName
    };

}
