using Upton.Pdm.Application;
using Upton.Pdm.Domain;
using Upton.Pdm.Infrastructure;

namespace Upton.Pdm.Domain.Tests;

public sealed class InboxWorkTests
{
    private static UserNotification New(string source, string category = "ProjectTodo") =>
        new(Guid.NewGuid(), "engineer", category, "待核对", "事项", null, null, source, DateTimeOffset.UtcNow, null);

    [Fact]
    public async Task ReadAllDoesNotCompleteWorkAndOnlyOneConcurrentCompletionSucceeds()
    {
        var repo = new InMemoryPdmRepository(TimeProvider.System);
        var gate = new ProjectWorkGate(new InMemoryProjectPlanningRepository(), repo);
        var company = Guid.NewGuid();
        var n = New($"calendar-todo:{company:N}:{Guid.NewGuid():N}");
        await repo.CreateUserAsync(new(Guid.NewGuid(), n.Recipient, "测试工程师", "unused", UserRole.Engineer, true, CompanyId: company), default);
        var read = DateTimeOffset.UtcNow;
        await repo.CreateUserNotificationsAsync([n], default);
        await repo.MarkAllUserNotificationsReadAsync(n.Recipient, read, default);
        var item = Assert.Single(await repo.OpenInboxWorkAsync(n.Recipient, default));
        Assert.Equal(read, item.ReadAt);
        Assert.Equal("todo", InboxWork.Kind(item));
        Assert.False(InboxWork.IsNotice(item));
        Assert.False(InboxWork.OwnManual(item, "other", company));
        Assert.False(InboxWork.OwnManual(item, n.Recipient, Guid.NewGuid()));
        Assert.False(InboxWork.OwnManual(item with { IsSenderReceipt = true }, n.Recipient, company));
        Assert.False(InboxWork.OwnManual(item with { Category = "OplResponsePending" }, n.Recipient, company));
        await Assert.ThrowsAsync<PdmConflictException>(() =>
            InboxWork.CompleteAsync(repo, gate, n.Id, n.Recipient, company, n.CreatedAt.AddSeconds(-1), TimeProvider.System, default));
        var outcomes = await Task.WhenAll(Enumerable.Range(0, 2).Select(async i =>
        {
            try { await InboxWork.CompleteAsync(repo, gate, n.Id, n.Recipient, company, n.CreatedAt, TimeProvider.System, default); return true; }
            catch (PdmConflictException) { return false; }
        }));
        Assert.Single(outcomes, ok => ok);
        Assert.Empty(await repo.OpenInboxWorkAsync(n.Recipient, default));
        Assert.Empty(await repo.ListUserNotificationsAsync(n.Recipient, 100, default));
        var account = await repo.FindUserAsync(n.Recipient, default);
        TenantContext.Set(new(account!.Id, company, company, n.Recipient, account.EffectiveRoleCode, false, new HashSet<string>()));
        try
        {
            var done = Assert.Single(await repo.ListUserNotificationsAsync(n.Recipient, 100, default), row => row.Id == item.Id);
            Assert.Equal(read, done.ReadAt);
            Assert.NotNull(done.ResolvedAt);
            Assert.True(InboxWork.IsNotice(done));
        }
        finally { TenantContext.Clear(); }
    }

    [Theory]
    [InlineData("ReleaseApprovalRejected", "rework")]
    [InlineData("OplResponsePending", "todo")]
    [InlineData("ProjectStaffingPending", "todo")]
    [InlineData("ProjectBonusPending", "approval")]
    [InlineData("EditLockHandoff", "lock")]
    [InlineData("ReleaseManagementRisk", "exception")]
    public void WorkRemainsActiveAfterReading(string category, string kind)
    {
        var n = New("source", category) with { ReadAt = DateTimeOffset.UtcNow };
        Assert.Equal(kind, InboxWork.Kind(n));
        Assert.False(InboxWork.IsNotice(n));
        Assert.Null(InboxWork.Kind(n with { ResolvedAt = DateTimeOffset.UtcNow }));
    }

    [Theory]
    [InlineData("ApprovalNodeCopy")]
    [InlineData("ProjectAssigned")]
    [InlineData("WorkflowMaterialCode")]
    [InlineData("ProjectBonusResult")]
    [InlineData("ReleaseDepartment")]
    [InlineData("DrawingReviewWritebackTimedOut")]
    public void ResultsNeverBecomeActionable(string category)
    {
        var item = New("source", category);
        Assert.True(InboxWork.IsNotice(item));
        Assert.Null(InboxWork.Kind(item));
        Assert.False(NotificationReminderRules.IsPopupCandidate(item));
    }
}
