using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Domain.Tests;

public sealed class NotificationPopupDetailsTests
{
    private static UserNotification Notice(string category, string title, string content, Guid? projectId = null) =>
        new(Guid.NewGuid(), "fixture", category, title, content, projectId, null, Guid.NewGuid().ToString("N"), DateTimeOffset.UtcNow, null);

    [Fact]
    public void OrdersHandoffsAndReturnsBeforeApprovalsAndBuildsSeparateRows()
    {
        var project = Guid.NewGuid();
        var handoff = Notice("EditLockHandoff", "请接收图档交接",
            "张三已将P100 支架.SLDPRT存档并交接给您，请在5分钟内从PLM获取最新版本并编辑。", project);
        var returned = Notice(ReleaseDrawingReworkNotifications.Category, "图档审核退回",
            "P100 · REL-1 · A.2 · 主轴.SLDDRW。点击查看审核意见，修改后提交存档生成新版本，系统自动安排复审。");
        var approval = Notice("ReleaseApprovalPending", "发布待审", "P100 · REL-1 待您审批，请查看发布包并处理。");
        var resubmitted = Notice(ReleaseDrawingReworkNotifications.ResubmittedCategory, "图档已提交复审",
            "P100 · REL-1 · A.2 · 主轴.SLDDRW · B02。请在图档页审核新版。");

        var details = NotificationPopupDetails.ForInbox([resubmitted, returned, handoff, approval],
            new Dictionary<Guid, string> { [project] = "P100" },
            new Dictionary<Guid, string> { [returned.Id] = "请补充公差\n复核孔径" });

        Assert.Equal(new[] { handoff.Id, returned.Id, approval.Id, resubmitted.Id }, details.Select(item => item.NotificationId));
        Assert.True(details[0].Important);
        Assert.Equal("5 分钟内", details[0].Emphasis);
        Assert.Equal("获取最新版本并编辑", details[0].Requirement);
        Assert.Equal(new[] { new NotificationPopupField("图档", "P100 支架.SLDPRT"), new("项目", "P100") }, details[0].Fields);
        Assert.Equal("修改后存档", details[1].Emphasis);
        Assert.Equal("请补充公差\n复核孔径", details[1].Requirement);
        Assert.Contains(new NotificationPopupField("图档", "A.2 · 主轴.SLDDRW"), details[1].Fields);
        Assert.False(details[2].Important);
        Assert.Equal("查看发布单", details[2].ViewLabel);
        Assert.Equal(new[] { new NotificationPopupField("项目", "P100"), new("发布单", "REL-1") }, details[2].Fields);
        Assert.Contains(new NotificationPopupField("版本", "B02"), details[3].Fields);
    }

    [Theory]
    [InlineData("ReleaseApprovalRejected", "P100 · REL-1 被 张三 退回：请补充公差", "发布单", null)]
    [InlineData("DrawingReviewChangesRequested", "P100 · DR-1 的 DW-10 被 张三 退回：请补充公差", "审核单", "DW-10")]
    [InlineData("DrawingReviewChangesRequested", "P100 · DR-1 被机械主管 张三 退回：请补充公差", "审核单", null)]
    public void ShowsTheRecordedReasonAndLinksToTheCorrespondingForm(string category, string content, string label, string? drawing)
    {
        var popup = Assert.Single(NotificationPopupDetails.ForInbox([Notice(category, "退回整改", content)],
            new Dictionary<Guid, string>(), new Dictionary<Guid, string>()));
        Assert.True(popup.Important);
        Assert.Equal("整改后重新提交", popup.Emphasis);
        Assert.Equal("请补充公差", popup.Requirement);
        Assert.Equal(label, popup.Fields[1].Label);
        Assert.Equal(drawing, popup.Fields.SingleOrDefault(field => field.Label == "图号")?.Value);
    }

    [Fact]
    public void KeepsTheDisplayableOriginalWhenLegacyMessagesHaveNoRecognizableFields()
    {
        var legacy = Notice("EditLockHandoff", "图档交接", "旧版交接提醒，请按通知处理。", Guid.NewGuid());
        var popup = Assert.Single(NotificationPopupDetails.ForInbox([legacy], new Dictionary<Guid, string>(), new Dictionary<Guid, string>()));
        Assert.True(popup.Important);
        Assert.Null(popup.Emphasis);
        Assert.Null(popup.Requirement);
        Assert.Empty(popup.Fields);
    }
}
