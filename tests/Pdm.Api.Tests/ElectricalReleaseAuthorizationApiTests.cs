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

public sealed class ElectricalReleaseAuthorizationApiTests
{
    [Fact]
    public async Task Assigned_operator_can_manage_electrical_draft_only_and_must_still_obtain_approval()
    {
        const string actor = "electrical-release-operator";
        const string template = "HardwareEngineer";
        const string route = "/api/release-packages";
        await using var factory = new PdmApiFactory();
        using var client = factory.CreateClient();
        var repository = factory.Services.GetRequiredService<IPdmRepository>();
        var seed = (await repository.ListProjectsAsync(default)).First();
        var project = await repository.CreateNumberedProjectAsync(new(Guid.Parse("70000000-0000-0000-0000-000000000001"), "C", 2,
            Guid.Parse("c0046500-0000-0000-0000-000000000001"), "电气发布接口验收", null, new(2026, 10, 1), 1, "admin", factory.VaultRoot, Path.Combine(factory.VaultRoot, "release")), default);
        var child = await repository.CreateSubprojectAsync(new(project.Id, "子项目单独分配", null, 1), default);
        await ApiTestAuthorization.CreateUserAsync(repository, new(Guid.NewGuid(), actor, "电气发布人员", "unused", UserRole.Engineer, true,
            RoleCode: template, CompanyId: project.OrganizationId), default);
        var config = AuthorizationPolicy.UpdateRole(await repository.GetAuthorizationSettingsAsync(default), template, ElectricalReleasePermissions.Codes);
        await repository.SaveAuthorizationSettingsAsync(config with
        {
            Templates = config.Templates.Select(t => t.RoleCode != template ? t : t with
            {
                Grants = t.Grants.Select(g => g with { Scopes = ElectricalReleasePermissions.Codes.Contains(g.Permission) ? ["current-hardware"] : ["company"] }).ToArray()
            }).ToArray()
        }, config.Revision, default);
        await repository.SetProjectPhaseOwnersAsync(project.Id, new Dictionary<string, string> { ["ElectricalHardware"] = actor }, "admin", default);
        var settings = await repository.GetSystemSettingsAsync(default);
        await repository.UpdateSystemSettingsAsync(settings with { ApprovalWorkflows = settings.ApprovalWorkflows with
        {
            Electrical = settings.ApprovalWorkflows.Electrical with { Steps = [
                new(ApprovalStage.HardwareEngineer, "提交人自检", ApprovalAssigneeSource.Submitter),
                new(ApprovalStage.HardwareSupervisor, "电气批准", ApprovalAssigneeSource.FixedUser, FixedAssignee: "admin")] }
        } }, default);
        var token = new JwtSecurityToken("upton-pdm", "upton-pdm-clients", [new(ClaimTypes.Name, actor), new(ClaimTypes.Role, "Engineer")],
            expires: DateTime.UtcNow.AddMinutes(10), signingCredentials: new(new SymmetricSecurityKey(Encoding.UTF8.GetBytes("development-only-pdm-signing-key-2026")), SecurityAlgorithms.HmacSha256));
        client.DefaultRequestHeaders.Authorization = new("Bearer", new JwtSecurityTokenHandler().WriteToken(token));

        var item = (await repository.GetBomAsync(seed.Id, BomKind.Electrical, default)).First() with
        {
            Id = Guid.NewGuid(), ProjectId = project.Id, SourceDocumentId = null, Source = "Manual", Quantity = 2
        };
        await repository.ReplaceBomAsync(project.Id, BomKind.Electrical, [item], default);
        var mechanical = item with { Id = Guid.NewGuid(), Kind = BomKind.Standard, Name = "不可见的机械物料" };
        await repository.ReplaceBomAsync(project.Id, BomKind.Standard, [mechanical], default);
        var readinessUrl = $"/api/projects/{project.Id}/release-packages/formal-issues/Electrical";
        using var anonymous = factory.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync(readinessUrl)).StatusCode);
        using var readinessResponse = await client.GetAsync(readinessUrl);
        Assert.True(readinessResponse.IsSuccessStatusCode, await readinessResponse.Content.ReadAsStringAsync());
        var readiness = await readinessResponse.Content.ReadFromJsonAsync<Dictionary<Guid, string[]>>();
        Assert.Equal(item.Id, Assert.Single(readiness!).Key);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync($"/api/projects/{child.Id}/release-packages/formal-issues/Electrical")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync($"/api/projects/{project.Id}/release-packages/formal-issues/Standard")).StatusCode);
        var other = await repository.CreateReleasePackageAsync(new(Guid.NewGuid(), project.Id, "RP-STD", ReleasePackageState.Draft,
            null, "", "", [], DateTimeOffset.UtcNow, null, null) { Scope = ReleaseScope.StandardLongLead, SelectedBomItemIds = [mechanical.Id], StandardBomSnapshot = [mechanical] }, default);
        var command = new { projectId = project.Id, scope = "ElectricalLongLead", selectedBomItemIds = new[] { item.Id }, changeReason = "前期下发" };
        var check = $"/api/material-relations/projects/{project.Id}/completeness?releasePackageId=";
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync(route, command with { projectId = child.Id })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync(route, command with { scope = "StandardLongLead", selectedBomItemIds = new[] { mechanical.Id } })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PutAsJsonAsync($"{route}/{other.Id}/draft", command)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(check + other.Id)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.DeleteAsync($"{route}/{other.Id}/draft")).StatusCode);

        async Task<Guid> Success(HttpResponseMessage response)
        {
            var text = await response.Content.ReadAsStringAsync();
            Assert.True(response.IsSuccessStatusCode, text);
            Assert.DoesNotContain(mechanical.Id.ToString(), text);
            using var result = JsonDocument.Parse(text);
            var body = result.RootElement;
            Assert.Equal("", body.GetProperty("mechanicalBomRevision").GetString());
            Assert.Equal(1, body.GetProperty("electricalBomSnapshot").GetArrayLength());
            return body.GetProperty("id").GetGuid();
        }

        var id = await Success(await client.PostAsJsonAsync(route, command));
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync($"{readinessUrl}?draftId={id}&longLead=true")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"{readinessUrl}?draftId={id}")).StatusCode);
        var url = $"{route}/{id}";
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PutAsJsonAsync(url + "/draft", command with { selectedBomItemIds = new[] { mechanical.Id } })).StatusCode);
        Assert.Equal(id, await Success(await client.PutAsJsonAsync(url + "/draft", command with { changeReason = "电气长交期调整" })));
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync($"/api/material-relations/projects/{child.Id}/completeness?releasePackageId={id}")).StatusCode);
        var result = await client.GetFromJsonAsync<MaterialRelationCompleteness>(check + id);
        Assert.True(result!.IsComplete);
        Assert.Empty(result.MainMaterials);
        Assert.Equal(id, await Success(await client.PostAsync(url + "/submit", null)));
        var submitted = (await repository.FindReleasePackageAsync(id, default))!;
        Assert.Equal(ReleasePackageState.Approval, submitted.State);
        Assert.Equal(actor, submitted.ApprovalTasks[0].DecisionBy);
        Assert.Equal(ApprovalDecision.Approved, submitted.ApprovalTasks[0].Decision);
        var approval = submitted.ApprovalTasks[1];
        Assert.Null(approval.Decision);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync($"/api/approval-tasks/{approval.Id}/decision", new { decision = ApprovalDecision.Approved, comment = "确认" })).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await client.DeleteAsync(url + "/draft")).StatusCode);
        Assert.Equal(id, await Success(await client.PostAsJsonAsync(url + "/withdraw", new { comment = "需要调整" })));
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsync(url + "/u9-retry", null)).StatusCode);
        config = await repository.GetAuthorizationSettingsAsync(default);
        await repository.SaveAuthorizationSettingsAsync(config with
        {
            Templates = config.Templates.Select(t => t.RoleCode != template ? t : t with
            {
                Grants = t.Grants.Where(g => g.Permission != ElectricalReleasePermissions.Submit).ToArray()
            }).ToArray()
        }, config.Revision, default);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(check + id)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsync(url + "/submit", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync(url + "/draft")).StatusCode);
        Assert.Null(await repository.FindReleasePackageAsync(id, default));
        Assert.Equal(ReleasePackageState.Draft, (await repository.FindReleasePackageAsync(other.Id, default))!.State);
    }
}
