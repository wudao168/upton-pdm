using Upton.Pdm.Application;
using Upton.Pdm.Domain;
using Upton.Pdm.Infrastructure;

namespace Upton.Pdm.Domain.Tests;

public sealed class ElectricalBomAuthorizationTests
{
    private const string Actor = "admin";
    private const UserRole Role = UserRole.Administrator;

    [Fact]
    public async Task Copy_denies_mixed_bom_before_writing_any_kind_without_target_electrical_create()
    {
        var repo = BusinessTestRepository.Create(TimeProvider.System);
        var path = Path.Combine(Path.GetTempPath(), "pdm-copy-bom", Guid.NewGuid().ToString("N"));
        var source = await repo.CreateProjectAsync(new("P-COPY-SRC", "复制源", Actor,
            Path.Combine(path, "source"), Path.Combine(path, "source-release")), Actor, default);
        var target = await repo.CreateProjectAsync(new("P-COPY-DST", "复制目标", Actor,
            Path.Combine(path, "target"), Path.Combine(path, "target-release")), Actor, default);
        var service = new ProjectCopyService(repo, null!, new InMemoryProjectFileRepository(TimeProvider.System), null!,
            new InMemoryValidationPlanRepository(), TimeProvider.System);
        var options = new ProjectCopyOptions(false, false, true, false, []);
        foreach (var kind in new[] { BomKind.Standard, BomKind.Electrical })
            await repo.ReplaceBomAsync(source.Id, kind, [new(Guid.NewGuid(), source.Id, kind, 1, "ABC", "ABC", 1, "001", null, null, "", true)], default);
        var now = DateTimeOffset.UtcNow;
        await repo.CreateReleasePackageAsync(new ReleasePackage(Guid.NewGuid(), source.Id, "MIXED-1", ReleasePackageState.Published,
            null, "", "", [], now, now, null)
        {
            Scope = ReleaseScope.LegacyCombined,
            StandardBomSnapshot = await repo.GetBomAsync(source.Id, BomKind.Standard, default),
            ElectricalBomSnapshot = await repo.GetBomAsync(source.Id, BomKind.Electrical, default)
        }, default);
        var preview = await service.PreviewAsync(source.Id, target.Id, options, Actor, Role, default);
        Assert.Equal(2, preview.BomItemCount);
        options = options with { DesignReviewToken = preview.DesignReviewToken };
        await PermissionTestUsers.Revoke(repo, "Administrator", "bom.electrical.row.create");
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.ExecuteAsync(source.Id, target.Id, options, Actor, Role, default));
        Assert.Empty(await repo.GetBomAsync(target.Id, BomKind.Standard, default));
        Assert.Empty(await repo.GetBomAsync(target.Id, BomKind.Electrical, default));
    }

    [Fact]
    public async Task Nameplate_draft_remains_outside_regular_bom_release_operations()
    {
        var repo = BusinessTestRepository.Create(TimeProvider.System);
        var workflow = new PdmWorkflowService(repo, null!, null!, TimeProvider.System);
        var project = Assert.Single(await repo.ListProjectsAsync(default));
        var package = new ReleasePackage(Guid.NewGuid(), project.Id, "NAMEPLATE", ReleasePackageState.Draft,
            null, "", "", [], DateTimeOffset.UtcNow, null, null) { Scope = ReleaseScope.Nameplate };
        await repo.CreateReleasePackageAsync(package, default);
        await Assert.ThrowsAsync<PdmRuleException>(() => workflow.UpdateReleasePackageDraftAsync(package.Id, "", [], null, Actor, Role, default));
        await Assert.ThrowsAsync<PdmRuleException>(() => workflow.DeleteReleasePackageDraftAsync(package.Id, Actor, Role, default));
        await Assert.ThrowsAsync<PdmRuleException>(() => workflow.SubmitReleasePackageAsync(package.Id, Actor, Role, default));
        Assert.Equal(ReleasePackageState.Draft, (await repo.FindReleasePackageAsync(package.Id, default))!.State);
    }

    [Theory]
    [InlineData(ReleaseScope.ElectricalLongLead)]
    [InlineData(ReleaseScope.ElectricalFormal)]
    [InlineData(ReleaseScope.ElectricalSupplement)]
    [InlineData(ReleaseScope.LegacyCombined)]
    public async Task Release_actions_require_current_electrical_edit_grant(ReleaseScope scope)
    {
        var repo = BusinessTestRepository.Create(TimeProvider.System);
        var workflow = new PdmWorkflowService(repo, null!, null!, TimeProvider.System);
        var project = Assert.Single(await repo.ListProjectsAsync(default));
        var package = new ReleasePackage(Guid.NewGuid(), project.Id, "E", ReleasePackageState.Draft,
            null, "", "", [], DateTimeOffset.UtcNow, null, null) { Scope = scope };
        await repo.CreateReleasePackageAsync(package, default);
        await PermissionTestUsers.Revoke(repo, "Administrator", "bom.electrical.row.update");
        Assert.True(await AuthorizationPolicy.CanAsync(repo, project.Id, Actor, "bom.electrical.row.view", default));
        Assert.True(await AuthorizationPolicy.CanAsync(repo, project.Id, Actor, "release.create", default));
        if (scope != ReleaseScope.LegacyCombined)
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => workflow.CreateScopedReleasePackageAsync(project.Id,
                null, "", "", "", "未指定", null, scope, [], Actor, Role, default));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => workflow.UpdateReleasePackageDraftAsync(package.Id, "", [], null, Actor, Role, default));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => workflow.DeleteReleasePackageDraftAsync(package.Id, Actor, Role, default));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => workflow.SubmitReleasePackageAsync(package.Id, Actor, Role, default));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => workflow.WithdrawReleasePackageAsync(package.Id, Actor, Role, "撤回", default));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => workflow.RetryLongLeadU9Async(package.Id, Actor, Role, default));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => workflow.DemandReleasePreviewRetryAsync(package.Id, Actor, Role, default));
        Assert.Equal(ReleasePackageState.Draft, (await repo.FindReleasePackageAsync(package.Id, default))!.State);
    }

    [Fact]
    public async Task Mechanical_batch_preserves_electrical_rows_and_exports_only_authorized_kinds()
    {
        var repo = BusinessTestRepository.Create(TimeProvider.System);
        var workflow = new PdmWorkflowService(repo, null!, null!, TimeProvider.System);
        var id = Assert.Single(await repo.ListProjectsAsync(default)).Id;
        BomItem Row(BomKind kind, int seq, string code) =>
            new(Guid.NewGuid(), id, kind, seq, code, code, 1, "001", null, null, "", true) { IsWearPart = true };
        var electrical = new[] { Row(BomKind.Electrical, 1, "ZZ"), Row(BomKind.Electrical, 2, "AA") };
        var mechanical = Row(BomKind.Standard, 1, "MM");
        await repo.ReplaceBomAsync(id, BomKind.Electrical, electrical, default);
        await repo.ReplaceBomAsync(id, BomKind.Standard, [mechanical], default);
        await PermissionTestUsers.Revoke(repo, "Administrator", "bom.electrical.row.export");
        await PermissionTestUsers.Revoke(repo, "Administrator", "bom.electrical.row.delete");
        Assert.DoesNotContain(await workflow.GetWearPartBomAsync(id, Actor, Role, default), row => row.Kind == BomKind.Electrical);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => workflow.BatchDeleteBomItemsAsync(id,
            new([mechanical.Id, electrical[0].Id], "混合删除"), Actor, Role, default));
        var original = await repo.GetBomAsync(id, BomKind.Electrical, default);
        await workflow.BatchDeleteBomItemsAsync(id, new([mechanical.Id], "机械删除"), Actor, Role, default);
        Assert.Equal(System.Text.Json.JsonSerializer.Serialize(original),
            System.Text.Json.JsonSerializer.Serialize(await repo.GetBomAsync(id, BomKind.Electrical, default)));
        await PermissionTestUsers.Revoke(repo, "Administrator", "bom.mechanical.row.export");
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => workflow.GetWearPartBomAsync(id, Actor, Role, default));
    }
}
