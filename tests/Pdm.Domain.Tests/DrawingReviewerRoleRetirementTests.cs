using Upton.Pdm.Application;
using Upton.Pdm.Domain;
using Upton.Pdm.Infrastructure;

namespace Upton.Pdm.Domain.Tests;

public sealed class DrawingReviewerRoleRetirementTests
{
    private const string ReviewerRole = "DrawingReviewer";

    [Fact]
    public async Task RemovingUnusedDrawingReviewerPreservesOtherRoleTemplatesAndDirectoryEntries()
    {
        var repository = new InMemoryPdmRepository(TimeProvider.System);
        var current = await repository.GetAuthorizationSettingsAsync(default);
        var reviewer = Assert.Single(current.Templates, template => template.RoleCode == ReviewerRole);
        var otherTemplates = current.Templates.Where(template => template.Key != reviewer.Key).ToArray();

        var saved = await repository.SaveAuthorizationSettingsAsync(
            current with { Templates = otherTemplates }, current.Revision, default, updateRoles: true);

        Assert.Equal(current.Revision + 1, saved.Revision);
        Assert.Equal(otherTemplates, (await repository.GetAuthorizationSettingsAsync(default)).Templates);
        Assert.Equal(current.Assignments, saved.Assignments);
        var directory = await repository.GetRolePermissionDirectoryAsync(default);
        Assert.DoesNotContain(directory.Roles, role => role.Role == ReviewerRole);
        Assert.Contains(directory.Roles, role => role.Role == "platform_admin" && role.IsSystem);
    }

    [Fact]
    public async Task RoleDeletionStillRejectsProtectedRolesMembersAndSpecifiedGrants()
    {
        var repository = new InMemoryPdmRepository(TimeProvider.System);
        var current = await repository.GetAuthorizationSettingsAsync(default);
        var reviewer = Assert.Single(current.Templates, template => template.RoleCode == ReviewerRole);
        var remaining = current with { Templates = current.Templates.Where(template => template.Key != reviewer.Key).ToArray() };
        var specifiedGrant = new AuthorizationAssignment(Guid.NewGuid(), "reviewer", reviewer.Key, Guid.NewGuid(), "company");

        Assert.Throws<PdmRuleException>(() => AuthorizationPolicy.CheckRoleDeletion(current, remaining, "platform_admin", isSystem: true, hasMembers: false));
        Assert.Throws<PdmConflictException>(() => AuthorizationPolicy.CheckRoleDeletion(current, remaining, ReviewerRole, isSystem: true, hasMembers: true));
        Assert.Throws<PdmConflictException>(() => AuthorizationPolicy.CheckRoleDeletion(current, remaining with { Assignments = [specifiedGrant] }, ReviewerRole, isSystem: true, hasMembers: false));
    }
}
