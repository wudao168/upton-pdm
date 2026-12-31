using System.Text.Json;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Domain.Tests;

public sealed partial class Phase1ReleaseWorkflowTests
{
    [Fact]
    public async Task ReleaseReviewTimingSettings_PersistWithApprovalRulesWithoutChangingTheWorkflowOrLosingLegacyUpdates()
    {
        var repository = BusinessTestRepository.Create(TimeProvider.System);
        await ConfigureApprovalWorkflowsAsync(repository);
        var workflow = new PdmWorkflowService(repository, new UnusedFileStorage(), new RecordingPublisher(), TimeProvider.System);
        var original = await repository.GetSystemSettingsAsync(default);
        var options = JsonSerializerOptions.Web;
        var oldPayload = JsonSerializer.SerializeToNode(original.ApprovalWorkflows, options)!.AsObject();
        oldPayload.Remove("reviewTiming");
        var legacy = oldPayload.Deserialize<ReleaseApprovalSettings>(options)!;
        Assert.Equal(new ReleaseReviewTiming(5, 2, 5, 2, 60), legacy.ReviewTiming);

        var timing = new ReleaseReviewTiming(0.125m, 0.5m, 0, 0.001m, 0);
        var input = original with { ApprovalWorkflows = legacy with { ReviewTiming = timing } };
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            workflow.UpdateSystemSettingsAsync(input, "mechanical-supervisor", UserRole.Approver, default));
        Assert.Equal(legacy.ReviewTiming, (await repository.GetSystemSettingsAsync(default)).ApprovalWorkflows.ReviewTiming);

        var saved = await workflow.UpdateSystemSettingsAsync(input, "admin", UserRole.Administrator, default);
        Assert.Equal(legacy.Standard!.Version, saved.ApprovalWorkflows.Standard!.Version);
        Assert.Equal(legacy.NonStandard!.Version, saved.ApprovalWorkflows.NonStandard!.Version);
        var payload = JsonSerializer.Serialize(saved.ApprovalWorkflows, options);
        Assert.Equal(timing, ReleaseApprovalSettings.UseOrganizationHierarchy(
            JsonSerializer.Deserialize<ReleaseApprovalSettings>(payload, options)).ReviewTiming);
        Assert.Contains(await repository.ListAuditAsync("admin", UserRole.Administrator, 40, default),
            entry => entry.Action == "system.approval-workflows.update" && entry.Detail.Contains("每张图纸0.125秒、每条明细0.5秒"));

        // 旧版管理端仍能修改其他设置，提交不含计时字段的审批模板时应保留最新时长。
        await workflow.UpdateSystemSettingsAsync(saved with { ApprovalWorkflows = legacy }, "admin", UserRole.Administrator, default);
        Assert.Equal(timing, (await repository.GetSystemSettingsAsync(default)).ApprovalWorkflows.ReviewTiming);
    }

    [Fact]
    public async Task ReleaseReviewTimingSettings_RejectInvalidSecondsAndKeepStoredRules()
    {
        var repository = BusinessTestRepository.Create(TimeProvider.System);
        await ConfigureApprovalWorkflowsAsync(repository);
        var workflow = new PdmWorkflowService(repository, new UnusedFileStorage(), new RecordingPublisher(), TimeProvider.System);
        var original = await repository.GetSystemSettingsAsync(default);
        var timing = original.ApprovalWorkflows.ReviewTiming;
        foreach (var invalid in new[] { timing with { DrawingSeconds = -0.001m }, timing with { ItemSeconds = -1 },
            timing with { NodeSeconds = 3601 }, timing with { SheetSeconds = 0.0001m }, timing with { IdleSeconds = 1.0001m },
            timing with { IdleSeconds = int.MaxValue } })
        {
            var value = original with { ApprovalWorkflows = original.ApprovalWorkflows with { ReviewTiming = invalid } };
            var error = await Assert.ThrowsAsync<PdmRuleException>(() =>
                workflow.UpdateSystemSettingsAsync(value, "admin", UserRole.Administrator, default));
            Assert.Contains("发布审核时长", error.Message);
        }
        Assert.Equal(timing, (await repository.GetSystemSettingsAsync(default)).ApprovalWorkflows.ReviewTiming);
    }
}
