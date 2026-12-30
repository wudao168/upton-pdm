using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Api.Tests;

public sealed class MaterialApprovalAuthorizationApiTests
{
    [Theory]
    [InlineData(PermissionCodes.MaterialCodeApprove)]
    [InlineData(PermissionCodes.ApprovalDecide)]
    public async Task MaterialApprovalUsesCompanyAuthorityAndWorkflowSignsOnlyAssignedNode(string approvalCode)
    {
        await using var factory = new PdmApiFactory();
        using var client = factory.CreateClient();
        var repository = factory.Services.GetRequiredService<IPdmRepository>();
        var materials = factory.Services.GetRequiredService<IMaterialRepository>();
        var company = (await repository.FindUserAsync("admin", default))!.CompanyId!.Value;
        var foreignCompany = (await repository.GetOrganizationDirectoryAsync(default)).Organizations.First(item => item.Id != company).Id;
        var customer = Guid.Parse("c0046500-0000-0000-0000-000000000001");
        Task<Project> Project(Guid companyId, string name) => repository.CreateNumberedProjectAsync(
            new(companyId, "P", 2, customer, name, null, null, 1, "admin", Path.Combine(Path.GetTempPath(), "pdm-material-approval-vault"), Path.Combine(Path.GetTempPath(), "pdm-material-approval-release")), default);
        var project = await Project(company, "料号审批授权项目");
        var other = await Project(company, "范围外料号审批项目");
        var foreign = await Project(foreignCompany, "其他公司料号审批项目");
        const string actor = "material-assigned-approver";
        await repository.CreateUserAsync(new(Guid.NewGuid(), actor, "料号审批验收人", "unused", UserRole.Engineer, true,
            RoleCode: "material-approval-reader", CompanyId: company), default);
        var authorization = await repository.GetAuthorizationSettingsAsync(default);
        var reader = new AuthorizationTemplate("material-approval-reader", "料号审批读取", "",
            [new(PermissionCodes.ProjectView, ["company"]), new(PermissionCodes.ProjectContentView, ["company"]), new(PermissionCodes.MaterialView, ["company"])]) { RoleCode = "material-approval-reader" };
        var decider = new AuthorizationTemplate("material-approval-decider", "料号审批处理", "",
            [new(PermissionCodes.ProjectView, ["company"]), new(PermissionCodes.ProjectContentView, ["company"]), new(approvalCode, ["company"])]) { ProjectAssignable = true };
        await repository.SaveAuthorizationSettingsAsync(authorization with { Templates = [.. authorization.Templates, reader, decider] }, authorization.Revision, default);
        await ApiTestAuthorization.GrantRoleAsync(repository, reader.RoleCode!, PermissionCodes.MaterialManage);
        authorization = await repository.GetAuthorizationSettingsAsync(default);
        var token = new JwtSecurityToken("upton-pdm", "upton-pdm-clients", [new(ClaimTypes.Name, actor), new(ClaimTypes.Role, "Engineer")],
            expires: DateTime.UtcNow.AddMinutes(10), signingCredentials: new(new SymmetricSecurityKey(Encoding.UTF8.GetBytes("development-only-pdm-signing-key-2026")), SecurityAlgorithms.HmacSha256));
        client.DefaultRequestHeaders.Authorization = new("Bearer", new JwtSecurityTokenHandler().WriteToken(token));
        // 历史申请仍有料品维护和审批角色校验，项目授权不改变料号办理范围。
        var settings = await repository.GetSystemSettingsAsync(default);
        await repository.UpdateSystemSettingsAsync(settings with
        {
            MaterialCodeApproval = settings.MaterialCodeApproval with { ApproverRoleCodes = ["material-approval-reader"] }
        }, default);
        async Task<MaterialCodeApplication> Pending(Guid projectId, string? signer = null) => await materials.CreateMaterialCodeApplicationAsync(
            new(Guid.NewGuid(), projectId, Guid.NewGuid(), MaterialCodeApplicationStatus.Pending, "admin", DateTimeOffset.UtcNow, null, null, null, null, null, 1)
            { CompanyId = projectId == foreign.Id ? foreignCompany : company,
                ApprovalWorkflow = signer is null ? null : new("authorization-test", 1, [new(Guid.NewGuid(), 1, ApprovalStage.ProcessReview, "料号审批", [signer])], []) }, default);
        Task<HttpResponseMessage> Reject(MaterialCodeApplication application) => client.PostAsJsonAsync($"/api/material-code/applications/{application.Id}/decision",
            new { expectedRowVersion = 1, approved = false, comment = "隔离验收退回" });
        async Task AssertPending(MaterialCodeApplication application) => Assert.Equal(MaterialCodeApplicationStatus.Pending,
            (await materials.FindMaterialCodeApplicationAsync(application.Id, default))!.Status);
        var first = await Pending(project.Id);
        Assert.Equal(HttpStatusCode.Forbidden, (await Reject(first)).StatusCode);
        await AssertPending(first);
        var listed = (await client.GetFromJsonAsync<JsonElement[]>("/api/material-code/applications"))!;
        Assert.False(listed.Single(item => item.GetProperty("id").GetGuid() == first.Id).GetProperty("canDecide").GetBoolean());
        var assignment = new AuthorizationAssignment(Guid.NewGuid(), actor, decider.Key, company, "project", project.Id);
        authorization = await repository.SaveAuthorizationSettingsAsync(authorization with { Assignments = [.. authorization.Assignments, assignment] }, authorization.Revision, default);
        Assert.False(await WorkflowApprovalPolicy.CanAsync(repository, project.Id, actor, PermissionCodes.ProjectExpenseApprove, default));
        Assert.Equal(approvalCode == PermissionCodes.ApprovalDecide,
            await WorkflowApprovalPolicy.CanAsync(repository, project.Id, actor, PermissionCodes.ReleaseNodeApprove, default));
        Assert.True(await WorkflowApprovalPolicy.CanAsync(repository, project.Id, actor, PermissionCodes.MaterialCodeApprove, default), "项目料号审批授权应生效");
        Assert.True(await repository.HasUserPermissionAsync(actor, UserRole.Engineer, PermissionCodes.MaterialManage, default), "历史审批人应有料品维护权限");
        Assert.Contains(reader.RoleCode!, (await repository.GetSystemSettingsAsync(default)).MaterialCodeApproval.ApproverRoleCodes);
        Assert.Contains(reader.RoleCode!, (await repository.FindUserAsync(actor, default))!.EffectiveRoleCodes);
        Assert.Equal(HttpStatusCode.Forbidden, (await Reject(first)).StatusCode);
        await ApiTestAuthorization.GrantRoleAsync(repository, reader.RoleCode!, approvalCode);
        var allowed = await Reject(first);
        Assert.True(allowed.IsSuccessStatusCode, await allowed.Content.ReadAsStringAsync());
        Assert.Equal(MaterialCodeApplicationStatus.Rejected, (await materials.FindMaterialCodeApplicationAsync(first.Id, default))!.Status);
        Assert.Equal(HttpStatusCode.OK, (await Reject(await Pending(other.Id))).StatusCode);
        var foreignRequest = await Pending(foreign.Id);
        Assert.Equal(HttpStatusCode.Forbidden, (await Reject(foreignRequest)).StatusCode);
        await AssertPending(foreignRequest);
        authorization = await repository.GetAuthorizationSettingsAsync(default);
        var template = authorization.Templates.Single(item => item.Key == reader.Key);
        authorization = authorization with { Templates = authorization.Templates.Select(item => item.Key == reader.Key
            ? template with { Grants = template.Grants.Where(grant => grant.Permission != approvalCode).ToArray() } : item).ToArray() };
        authorization = await repository.SaveAuthorizationSettingsAsync(authorization with { Assignments = authorization.Assignments.Where(item => item.Id != assignment.Id).ToArray() }, authorization.Revision, default);
        var revoked = await Pending(project.Id);
        Assert.Equal(HttpStatusCode.Forbidden, (await Reject(revoked)).StatusCode);
        await AssertPending(revoked);

        // 明确指派仅允许处理同公司当前节点，不恢复项目级权限。
        var assigned = await Pending(Guid.NewGuid(), actor);
        var step = Assert.Single(assigned.ApprovalWorkflow!.Nodes);
        var inbox = (await client.GetFromJsonAsync<JsonElement[]>("/api/approval-tasks/mine"))!;
        Assert.Contains(inbox, item => item.TryGetProperty("assignedKind", out var kind) && kind.GetString() == "material"
            && item.GetProperty("releasePackageId").GetGuid() == assigned.Id);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync($"/api/assigned-approvals/material/{assigned.Id}/{step.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Reject(assigned)).StatusCode);
        Assert.Equal(MaterialCodeApplicationStatus.Rejected, (await materials.FindMaterialCodeApplicationAsync(assigned.Id, default))!.Status);
        Assert.False(await WorkflowApprovalPolicy.CanAsync(repository, project.Id, actor, PermissionCodes.MaterialCodeApprove, default));
        foreach (var blocked in new[] { await Pending(project.Id, "admin"), await Pending(foreign.Id, actor) })
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await Reject(blocked)).StatusCode);
            await AssertPending(blocked);
        }
    }
}
