using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Upton.Pdm.Api;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Api.Tests;

public sealed class BomQuantityReviewApiTests
{
    [Fact]
    public async Task BomPreviewAndWatchUseSameSupplementCreditAndRequireCategoryAccess()
    {
        using var factory = new PdmApiFactory();
        using var client = factory.CreateClient();
        using var scope = factory.Services.CreateScope();
        var repository = scope.ServiceProvider.GetRequiredService<IPdmRepository>();
        var workflow = scope.ServiceProvider.GetRequiredService<PdmWorkflowService>();
        var id = Guid.Parse("11111111-1111-1111-1111-111111111111");
        var project = (await repository.FindProjectAsync(id, default))!;
        var company = project.OrganizationId!.Value;
        const string username = "quantity-qa";
        var password = "QuantityQa1" + Guid.NewGuid().ToString("N");
        var hash = scope.ServiceProvider.GetRequiredService<IPasswordService>().Hash(password);
        var userId = Guid.NewGuid();
        await repository.CreateUserAsync(new(userId, username, "测试工程师", hash, UserRole.Engineer, true, CompanyId: company), default);
        await ApiTestAuthorization.GrantRoleAsync(repository, "Engineer", PermissionCodes.ProjectView,
            PermissionCodes.ProjectContentView, ProjectCenterPermissions.Tab("bom"), "bom.mechanical.row.view");
        var initial = await repository.GetAuthorizationSettingsAsync(default);
        await repository.SaveAuthorizationSettingsAsync(initial with
        {
            Templates = initial.Templates.Select(t => t.RoleCode == "Engineer" ? t with
            {
                Grants = t.Grants.Where(g => !g.Permission.StartsWith("bom.electrical.")).ToArray()
            } : t).ToArray()
        }, initial.Revision, default);
        await repository.SetMainProjectStaffingAsync(id, new(username, [], [username]), "admin", default);
        var a = new BomItem(Guid.NewGuid(), id, BomKind.Standard, 1, "A", "电机", 2, "001", null, null, "A", true);
        var b = a with { Id = Guid.NewGuid(), Sequence = 2, DrawingNumber = "B", Name = "线缆", Quantity = 4 };
        await repository.ReplaceBomAsync(id, BomKind.Standard, [a, b], default);
        var at = DateTimeOffset.UtcNow;
        var prior = new ReleasePackage(Guid.NewGuid(), id, "RP-Q1", ReleasePackageState.Published,
            null, "", "", [], at, at, null)
        {
            Scope = ReleaseScope.StandardFormal, SelectedBomItemIds = [a.Id,b.Id],
            StandardBomSnapshot = [a with { Quantity = 1 }, b with { Quantity = 3 }]
        };
        await repository.CreateReleasePackageAsync(prior, default);
        await repository.CreateReleasePackageAsync(prior with
        {
            Id = Guid.NewGuid(), Number = "RP-Q2", State = ReleasePackageState.Approval, PublishedAt = null,
            Scope = ReleaseScope.StandardSupplement, SelectedBomItemIds = [a.Id], StandardBomSnapshot = [a, b]
        }, default);

        var path = $"/api/projects/{id}/boms/Standard/set-quantities";
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(path)).StatusCode);
        using var login = await client.PostAsJsonAsync("/api/auth/login", new { username, password, clientType = "web", clientInstanceId = "qa-quantity" });
        login.EnsureSuccessStatusCode();
        client.DefaultRequestHeaders.Authorization = new("Bearer", (await login.Content.ReadFromJsonAsync<LoginResponse>())!.AccessToken);
        var lines = (await client.GetFromJsonAsync<BomSetReleaseLine[]>(path))!;
        Assert.Equal(2, lines.Length);
        var motor = Assert.Single(lines, row => row.MaterialCode == "A");
        var cable = Assert.Single(lines, row => row.MaterialCode == "B");
        Assert.Equal((2m, 1m, 1m, 0m), (motor.TargetQuantity, motor.PublishedQuantity, motor.InReviewQuantity, motor.Quantity));
        Assert.Equal((4m, 3m, 0m, 1m), (cable.TargetQuantity, cable.PublishedQuantity, cable.InReviewQuantity, cable.Quantity));

        var settings = await workflow.ReadBomSetConfigurationsAsync(id, BomKind.Standard, "admin", UserRole.Administrator, default);
        var request = new BomSetReleaseRequest(settings.Configurations.Single().Id, settings.Revision, 1, settings.BomFingerprint);
        var preview = await workflow.PreviewSetReleaseAsync(id, BomKind.Standard, request, "admin", default);
        var snapshot = preview.Selection.Configuration!;
        Assert.Equal(lines.Select(r => (r.MaterialKey, r.TargetQuantity, r.PublishedQuantity, r.InReviewQuantity, r.Quantity)),
            snapshot.Rows.Select(r => (r.MaterialKey, r.TargetQuantity, r.PublishedQuantity, r.InReviewQuantity, r.Quantity)));
        var before = (await repository.ListReleasePackagesAsync(id, default)).Select(p => p.Id).Order().ToArray();
        var blocked = await Assert.ThrowsAsync<PdmConflictException>(() => workflow.CreateScopedReleasePackageAsync(id,
            null, "", "", "设计问题 / 设计变更", "未指定", null, preview.Scope, [], "admin", UserRole.Administrator,
            default, setRequest: request with { PreviewKey = snapshot.PreviewKey }));
        Assert.Contains("审批", blocked.Message);
        Assert.Equal(before, (await repository.ListReleasePackagesAsync(id, default)).Select(p => p.Id).Order());
        var watch = (await client.GetFromJsonAsync<ProjectMaterials>($"/api/projects/{id}/unreleased-materials"))!;
        var totals = Assert.Single(watch.Totals, t => t.Kind.ToString() == "Standard");
        Assert.Equal((6m, 4m, 1m, 1m), (totals.TargetQuantity, totals.PublishedQuantity, totals.InReviewQuantity, totals.Quantity));
        Assert.Equal("B", Assert.Single(watch.Rows, r => r.Kind == "Standard").Code);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(path.Replace("/Standard/", "/Electrical/"))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync(path.Replace("/Standard/", "/Unknown/"))).StatusCode);
        var user = new CurrentTenant(userId, company, company, username, "Engineer", false, new HashSet<string>());
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => workflow.ReadBomSetQuantitiesAsync(
            id, BomKind.Standard, user with { CompanyId = Guid.NewGuid() }, default));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => workflow.ReadBomSetQuantitiesAsync(
            Guid.NewGuid(), BomKind.Standard, user, default));
        var auth = await repository.GetAuthorizationSettingsAsync(default);
        await repository.SaveAuthorizationSettingsAsync(auth with
        {
            Templates = auth.Templates.Select(t => t.RoleCode == "Engineer" ? t with
            {
                Grants = t.Grants.Where(g => !g.Permission.StartsWith("bom.") && g.Permission != ProjectCenterPermissions.Tab("bom")).ToArray()
            } : t).ToArray()
        }, auth.Revision, default);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(path)).StatusCode);
    }
}
