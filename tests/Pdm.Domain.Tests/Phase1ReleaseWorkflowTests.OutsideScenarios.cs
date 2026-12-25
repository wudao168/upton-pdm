using Upton.Pdm.Application;
using Upton.Pdm.Domain;
using Upton.Pdm.Infrastructure;

namespace Upton.Pdm.Domain.Tests;

public sealed partial class Phase1ReleaseWorkflowTests
{
    private sealed record OutsideScenario(InMemoryPdmRepository Repo, InMemoryMaterialRepository Masters,
        PdmWorkflowService Service, OutsidePurchaseInputLine Row, PdmMaterial Master);

    private static async Task<OutsideScenario> PrepareOutsideAsync(BomKind kind, bool fromMaster = false)
    {
        var (repo, _, items) = await SelectionFixtureAsync();
        var masters = new InMemoryMaterialRepository(TimeProvider.System);
        var item = items[0];
        await AddApprovedStandardMaterialAsync(masters, item.DrawingNumber, "M1", "TEST");
        var material = Assert.Single(await masters.FindMaterialsByCodesAsync([item.DrawingNumber], default));
        if (kind != BomKind.Standard)
        {
            var custom = kind == BomKind.NonStandard;
            var code = custom ? "02040987654" : "01010987654";
            item = item with { Id = Guid.NewGuid(), DrawingNumber = code, Kind = kind, SourceDocumentId = Guid.NewGuid() };
            if (!fromMaster) await repo.ReplaceBomAsync(ProjectId, kind, [item], default);
            material = material with { Id = Guid.NewGuid(), MaterialCode = code, U9ItemCode = code, SourceBomItemId = custom ? item.Id : null,
                Kind = custom ? MaterialKind.NonStandard : MaterialKind.Electrical };
            await masters.CreateMaterialAsync(material, (await masters.FindCategoryAsync(code[..4], default))!, default);
            if (custom)
            {
                await repo.CreateReleasePackageAsync(new ReleasePackage(Guid.NewGuid(), ProjectId, "NS01",
                    ReleasePackageState.Published, null, "A", "", [], DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null)
                {
                    Scope = ReleaseScope.NonStandardWithDrawing, NonStandardBomSnapshot = [item],
                    VersionBindings = [new(Guid.NewGuid(), Guid.NewGuid(), "V01", "file", true, DrawingModelDocumentId: item.SourceDocumentId)]
                }, default);
            }
        }
        var service = new PdmWorkflowService(repo, new UnusedFileStorage(), new RecordingPublisher(),
            TimeProvider.System, materialRepository: masters);
        return new(repo, masters, service,
            new(fromMaster ? null : item.Id, fromMaster ? material.Id : null, kind, 2), material);
    }

    public static IEnumerable<object[]> OutsideReasons()
    {
        foreach (var reason in new[] { "repair", "loss", "scrap", "commissioning", "customer", "aftersales", "tooling", "trial", "other" })
            foreach (var kind in new[] { BomKind.Standard, BomKind.NonStandard, BomKind.Electrical })
                yield return [reason, kind];
    }

    [Theory]
    [MemberData(nameof(OutsideReasons))]
    public async Task OutsidePurchase_ReasonAndCategoryShareOneFlow(string reason, BomKind kind)
    {
        var x = await PrepareOutsideAsync(kind, kind != BomKind.NonStandard && reason is "loss" or "customer" or "repair");
        var before = System.Text.Json.JsonSerializer.Serialize(await x.Repo.GetBomAsync(ProjectId, kind, default));
        var input = new OutsidePurchaseInput(reason, "  验证数量  ", " 生产 ", [x.Row]);
        var draft = await x.Service.SaveOutsidePurchaseAsync(ProjectId, null, input, "admin", UserRole.Administrator, default);
        var approved = await PublishThroughAllStepsAsync(x.Service, draft);
        Assert.Equal(ReleasePackageState.Published, approved.State);
        Assert.Equal("planned-outside-purchase", approved.WorkflowCode);
        Assert.All(approved.ApprovalTasks, task => Assert.Equal(ApprovalDecision.Approved, task.Decision));
        Assert.False(approved.CreatesManufacturingBaseline);
        Assert.False(approved.LocksDocuments);
        var detail = approved.PlannedOutsidePurchase!;
        Assert.Equal(reason, detail.ReasonCode);
        Assert.Equal("验证数量", detail.Detail);
        Assert.Equal("生产", detail.CostDepartment);
        var line = Assert.Single(detail.Items);
        Assert.Equal(kind, line.Kind);
        Assert.Equal(2, line.Quantity);
        Assert.Equal(x.Row.BomItemId, line.BomItemId);
        Assert.Equal(x.Row.MaterialId, line.MaterialId);
        Assert.Equal(before, System.Text.Json.JsonSerializer.Serialize(await x.Repo.GetBomAsync(ProjectId, kind, default)));
        var tracking = new U9ProcurementService(new InMemoryU9ProcurementRepository(), x.Masters, x.Repo,
            new InMemoryProjectPlanningRepository(), null!, null!, null!, TimeProvider.System);
        var row = Assert.Single((await tracking.ListProjectAsync(ProjectId, "admin", UserRole.Administrator, default)).Items,
            r => r.ReleasePackageNumber == approved.Number);
        Assert.Equal(2, row.Quantity);
        Assert.Null(row.Manufacturing);
    }

    [Fact]
    public async Task OutsidePurchase_InvalidUnitsDuplicateOriginsAndUncontrolledSourcesDoNotLeaveDrafts()
    {
        var x = await PrepareOutsideAsync(BomKind.Standard);
        var before = (await x.Repo.ListReleasePackagesAsync(ProjectId, default)).Count;
        var input = new OutsidePurchaseInput("other", "更换", "", [x.Row]);
        var byMaster = x.Row with { BomItemId = null, MaterialId = x.Master.Id };
        Task<ReleasePackage> Save(OutsidePurchaseInput payload) =>
            x.Service.SaveOutsidePurchaseAsync(ProjectId, null, payload, "admin", UserRole.Administrator, default);
        foreach (var invalid in new[] { -1m, 0m, 1.5m, 1.0000001m, 1000000000000m })
            await Assert.ThrowsAsync<PdmRuleException>(() => Save(input with { Items = [x.Row with { Quantity = invalid }] }));
        foreach (var kind in new[] { BomKind.Virtual, BomKind.ComponentDrawing, BomKind.Unclassified, BomKind.Mechanical, (BomKind)42 })
            await Assert.ThrowsAsync<PdmRuleException>(() => Save(input with { Items = [byMaster with { Kind = kind }] }));
        foreach (var invalid in new[] { input with { Items = [x.Row, byMaster] }, input with { Items = [x.Row with { BomItemId = null }] },
            input with { Items = [byMaster with { Kind = BomKind.Electrical }] }, input with { Detail = " " },
            input with { ReasonCode = "unknown" }, input with { CostDepartment = new string('甲', 101) },
            input with { Detail = new string('乙', 501) } })
            await Assert.ThrowsAsync<PdmRuleException>(() => Save(invalid));
        Assert.Equal(before, (await x.Repo.ListReleasePackagesAsync(ProjectId, default)).Count);
        var y = await PrepareOutsideAsync(BomKind.NonStandard, true);
        await Assert.ThrowsAsync<PdmRuleException>(() => y.Service.SaveOutsidePurchaseAsync(ProjectId, null,
            input with { Items = [y.Row] }, "admin", UserRole.Administrator, default));
        var measured = await x.Masters.UpdateMaterialAsync(x.Master with { UnitCode = "004" }, x.Master.RowVersion, default);
        var fractional = await Save(input with { Items = [byMaster with { Quantity = 0.123456m }] });
        Assert.Equal(0.123456m, Assert.Single(fractional.StandardBomSnapshot).Quantity);
        Assert.Equal(measured.UnitCode, Assert.Single(fractional.StandardBomSnapshot).Unit);
    }

    [Theory]
    [InlineData(BomKind.Standard)]
    [InlineData(BomKind.NonStandard)]
    [InlineData(BomKind.Electrical)]
    public async Task OutsidePurchase_RevokedMaterialCannotPassSubmissionOrFinalApproval(BomKind kind)
    {
        var x = await PrepareOutsideAsync(kind);
        var input = new OutsidePurchaseInput("loss", "", "", [x.Row]);
        var draft = await x.Service.SaveOutsidePurchaseAsync(ProjectId, null, input, "admin", UserRole.Administrator, default);
        var inactive = await x.Masters.UpdateMaterialAsync(x.Master with { U9IsEffective = false }, x.Master.RowVersion, default);
        Task<ReleasePackage> Submit() => x.Service.SubmitReleasePackageAsync(draft.Id, "admin", UserRole.Administrator, default);
        await Assert.ThrowsAsync<PdmRuleException>(Submit);
        var restored = await x.Masters.UpdateMaterialAsync(inactive with { U9IsEffective = true }, inactive.RowVersion, default);
        var pending = await Submit();
        var tasks = pending.ApprovalTasks.Where(row => row.Decision is null).OrderBy(t => t.StepOrder).ToArray();
        Task<ReleasePackage> Approve(ApprovalTask task) =>
            x.Service.DecideAsync(task.Id, task.Assignee, UserRole.Approver, ApprovalDecision.Approved, "确认", default);
        foreach (var task in tasks.SkipLast(1)) await Approve(task);
        await x.Masters.UpdateMaterialAsync(restored with { U9SyncConfirmed = false }, restored.RowVersion, default);
        await Assert.ThrowsAsync<PdmConflictException>(() => Approve(tasks[^1]));
        var active = (await x.Repo.FindReleasePackageAsync(draft.Id, default))!;
        Assert.Null(active.PublishedAt);
        Assert.Null(active.ApprovalTasks.Single(task => task.Id == tasks[^1].Id).Decision);
        await x.Service.WithdrawReleasePackageAsync(draft.Id, "admin", UserRole.Administrator, "核实料号", default);
        await x.Service.DeleteReleasePackageDraftAsync(draft.Id, "admin", UserRole.Administrator, default);
        Assert.Null(await x.Repo.FindReleasePackageAsync(draft.Id, default));
    }

    [Fact]
    public async Task OutsidePurchase_OnlyOwnerMayChangeOrWithdrawAndStaleLinesMustBeReselected()
    {
        var x = await PrepareOutsideAsync(BomKind.Standard);
        await PermissionTestUsers.Ensure(x.Repo, ("second-owner", UserRole.Administrator));
        var input = new OutsidePurchaseInput("tooling", "临时采购", "", [x.Row]);
        var draft = await x.Service.SaveOutsidePurchaseAsync(ProjectId, null, input, "admin", UserRole.Administrator, default);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => x.Service.SaveOutsidePurchaseAsync(ProjectId, draft.Id, input,
            "second-owner", UserRole.Administrator, default));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => x.Service.DeleteReleasePackageDraftAsync(draft.Id,
            "second-owner", UserRole.Administrator, default));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => x.Service.SubmitReleasePackageAsync(draft.Id,
            "second-owner", UserRole.Administrator, default));
        await x.Service.SubmitReleasePackageAsync(draft.Id, "admin", UserRole.Administrator, default);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => x.Service.WithdrawReleasePackageAsync(draft.Id,
            "second-owner", UserRole.Administrator, "不能代撤", default));
        await x.Service.WithdrawReleasePackageAsync(draft.Id, "admin", UserRole.Administrator, "修正", default);
        await x.Repo.ReplaceBomAsync(ProjectId, BomKind.Standard, [], default);
        await Assert.ThrowsAsync<PdmConflictException>(() => x.Service.SubmitReleasePackageAsync(draft.Id, "admin", UserRole.Administrator, default));
        Assert.Equal(ReleasePackageState.Draft, (await x.Repo.FindReleasePackageAsync(draft.Id, default))!.State);
    }
}
