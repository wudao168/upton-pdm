using Upton.Pdm.Application;
using Upton.Pdm.Domain;
using Upton.Pdm.Infrastructure;

namespace Upton.Pdm.Domain.Tests;

public sealed class ProjectApplicationServiceTests
{
    private static SaveProjectApplicationInput ApplicationRequest(ProjectApplicationInput input, long version, bool submit = false) =>
        new(input, version, submit)
        {
            PresalesReviewed = true,
            PresalesItems = ProjectApplicationPresalesChecklist.NewItems()
                .Select(item => new ProjectApplicationPresalesItemInput(item.Key, item.Name, ProjectApplicationPresalesChecklist.NotApplicable, "测试无此项资料"))
                .ToArray()
        };

    private static readonly Guid Customer = Guid.Parse("c0046500-0000-0000-0000-000000000001");
    private Guid categoryId;
    private ProjectApplicationInput Input(bool special = true) => new(null, "未签合同客户", "提前立项设备", null,
        new(2026, 12, 30), "sales", ["pre1", "pre2"], "合同未签，先启动设计", special)
        { Products = [new("水泵", "", categoryId, ["测试"])], BudgetAmounts = null, Contract = special ? null : new("HT-2026-01", "交付设备及技术文件") };
    private static ProjectApplicationApprovalInput Approval(ProjectApplication value) => new(value.RowVersion, Customer, "P", 2, 1, "0301", "审批补充别名", "同意提前启动");

    private async Task<(InMemoryPdmRepository Repository, ProjectApplicationService Service, InMemoryProjectContactInformationRepository Contacts)> Setup(TimeProvider? clock = null, IProjectBudgetRepository? budgets = null, bool budgetLeaders = false)
    {
        clock ??= TimeProvider.System;
        var contacts = new InMemoryProjectContactInformationRepository();
        var repository = new InMemoryPdmRepository(clock, contacts, projectBudgets: budgets);
        var companyId = (await repository.GetProjectNumberingOptionsAsync(default)).Organizations.First().Id;
        var catalog = await repository.SaveCategoriesAsync(companyId, new(0, [new(Guid.Empty, "设备", true)]), default);
        categoryId = catalog.Categories.Single().Id;
        foreach (var (username, role, name) in new[] { ("assistant", "SalesAssistant", "销售助理甲"), ("assistant2", "SalesAssistant", "销售助理乙"),
            ("planner", "PlanningManager", "计划管理甲"), ("sales", "SalesManager", "销售甲"), ("sales2", "SalesManager", "销售乙"),
            ("pre1", "PresalesEngineer", "售前甲"), ("pre2", "PresalesEngineer", "售前乙"), ("pre3", "PresalesEngineer", "售前丙") })
            await repository.CreateUserAsync(new(Guid.NewGuid(), username, name, "unused", role == "PlanningManager" ? UserRole.PlanningManager : UserRole.ProductionViewer,
                true, RoleCode: role, CompanyId: companyId), default);
        if (budgetLeaders)
        {
            var division = await repository.SaveOrganizationUnitAsync(new(null, companyId, null, "QA-BUDGET", "预算测试事业部", OrganizationUnitKind.BusinessDivision, true, 0), default);
            await repository.SetOrganizationUnitManagersAsync(division.Id, "planner", ["assistant"], default);
            var settings = await repository.GetAuthorizationSettingsAsync(default);
            var permissions = settings.Templates.Select(role => role.RoleCode is "SalesAssistant" or "PlanningManager"
                ? role with
                {
                    Grants = [.. role.Grants,
                        new(PermissionCodes.ProjectApplicationBudgetView, [AuthorizationActions.CompanyDivisionManager]),
                        new(PermissionCodes.ProjectApplicationBudgetEdit, [AuthorizationActions.CompanyDivisionManager])]
                }
                : role).ToArray();
            await repository.SaveAuthorizationSettingsAsync(settings with { Templates = permissions }, settings.Revision, default);
        }
        var workflow = new PdmWorkflowService(repository, null!, null!, clock);
        return (repository, new(repository, repository, workflow, clock), contacts);
    }

    [Fact]
    public async Task DualGrantCannotDecideOwnRequestOrSmuggleApprovalIntoProjectCreation()
    {
        var (repository, service, _) = await Setup();
        await PermissionTestUsers.Grant(repository, "SalesAssistant", PermissionCodes.ProjectApplicationApprove, AuthorizationActions.BusinessNotifications);
        var own = await service.SaveAsync(null, ApplicationRequest(Input(), 0, true), "assistant", UserRole.ProductionViewer, default);
        Assert.False(own.CanApprove);
        Assert.False(Assert.Single((await service.GetAsync("assistant", UserRole.ProductionViewer, default)).Applications).CanApprove);
        Assert.True(Assert.Single((await service.GetAsync("planner", UserRole.PlanningManager, default)).Applications).CanApprove);
        Assert.DoesNotContain(await repository.ListUserNotificationsAsync("assistant", 100, default), item => item.Category == "project-application");
        var before = await service.DetailAsync(own.Id, "assistant", UserRole.ProductionViewer, default);
        Assert.True(before.CanWithdraw);
        Assert.False(before.CanApprove);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.ApproveAsync(own.Id, Approval(own), "ASSISTANT", UserRole.Administrator, default));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.ReturnAsync(own.Id, new(own.RowVersion, "退回"), "assistant", UserRole.Administrator, default));

        var command = new CreateNumberedProjectCommand(own.CompanyId, "P", 2, Customer, "不应建项", null, null, 1, "assistant", "", "")
        {
            ApplicationApproval = new(own.Id, own.RowVersion, new(Guid.NewGuid(), own.Revision, "批准并创建主项目",
                "assistant", "申请人", DateTimeOffset.UtcNow, own.Data, Approval: Approval(own)))
        };
        var workflow = new PdmWorkflowService(repository, null!, null!, TimeProvider.System);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            workflow.CreateNumberedProjectAsync(command, "assistant", UserRole.ProductionViewer, default));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => repository.CreateNumberedProjectAsync(command, default));
        Assert.DoesNotContain(await repository.ListProjectsAsync(default), project => project.SourceApplicationId == own.Id);
        var unchanged = await service.DetailAsync(own.Id, "assistant", UserRole.ProductionViewer, default);
        Assert.Equal(own.RowVersion, unchanged.Application.RowVersion);
        Assert.Single(unchanged.History);
        var withdrawn = await service.WithdrawAsync(own.Id, new(own.RowVersion), "assistant", UserRole.ProductionViewer, default);
        Assert.Equal(ProjectApplicationService.Withdrawn, withdrawn.Status);
    }

    [Fact]
    public async Task BudgetDraftSubmissionApprovalAndHistoryKeepSeparateSnapshots()
    {
        var budgets = new InMemoryProjectBudgetRepository();
        var (repository, service, _) = await Setup(budgets: budgets, budgetLeaders: true);
        var partial = Input() with { BudgetAmounts = new Dictionary<string, decimal?> { ["Standard"] = 120.25m } };
        var draft = await service.SaveAsync(null, ApplicationRequest(partial, 0), "assistant", UserRole.ProductionViewer, default);
        Assert.Equal(120.25m, draft.Data.Input.BudgetAmounts!["Standard"]);
        Assert.Null(draft.Data.Input.BudgetAmounts.GetValueOrDefault("MechanicalDesign"));
        var planned = partial with { BudgetAmounts = new Dictionary<string, decimal?> { ["Standard"] = 120.25m, ["MechanicalDesign"] = 700m } };
        var submitted = await service.SaveAsync(draft.Id, ApplicationRequest(planned, draft.RowVersion, true), "assistant", UserRole.ProductionViewer, default);
        Assert.Equal(120.25m, submitted.Data.Input.BudgetAmounts!["Standard"]);
        Assert.Equal(700m, submitted.Data.Input.BudgetAmounts["MechanicalDesign"]);
        var final = submitted.Data.Input.BudgetAmounts.ToDictionary(pair => pair.Key, pair => pair.Value);
        final["Standard"] = 150.25m;
        final["MechanicalDesign"] = 600m;
        var overBudget = new Dictionary<string, decimal?>(final) { ["MechanicalDesign"] = 700m };
        await Assert.ThrowsAsync<PdmRuleException>(() => service.ApproveAsync(submitted.Id,
            Approval(submitted) with { ProjectData = submitted.Data.Input with { BudgetAmounts = overBudget } }, "planner", UserRole.PlanningManager, default));
        var approved = await service.ApproveAsync(submitted.Id, Approval(submitted) with { ProjectData = submitted.Data.Input with { BudgetAmounts = final } }, "planner", UserRole.PlanningManager, default);
        var division = (await repository.GetOrganizationDirectoryAsync(default)).Units.Single(unit => unit.Code == "QA-BUDGET");
        await repository.SetProjectExecutionUnitAsync(approved.ProjectId!.Value, division.Id, "planner", default);
        var saved = (await budgets.FindAsync(approved.ProjectId!.Value, default))!;
        Assert.Equal(820.25m, saved.Lines.Sum(line => line.BudgetAmount));
        Assert.Equal(70m, saved.Lines.Single(line => line.Category == ProjectBudgetCategories.Reserve).BudgetAmount);
        Assert.Equal(150.25m, saved.Lines.Single(line => line.Category == "Standard").BudgetAmount);
        var history = (await service.DetailAsync(submitted.Id, "assistant", UserRole.ProductionViewer, default)).History;
        Assert.Equal(120.25m, history[1].Data.Input.BudgetAmounts!["Standard"]);
        Assert.Equal(150.25m, history.Last().ApprovedData!.Input.BudgetAmounts!["Standard"]);
        await service.ApproveAsync(submitted.Id, Approval(submitted), "planner", UserRole.PlanningManager, default);
        Assert.Equal(1, (await budgets.FindAsync(approved.ProjectId.Value, default))!.RowVersion);

        var project = (await repository.FindProjectAsync(approved.ProjectId.Value, default))!;
        var child = await repository.CreateSubprojectAsync(new(project.Id, "预算子项目", null, 1), default);
        var defaults = await repository.GetAuthorizationSettingsAsync(default);
        Assert.Equal("PlanningManager", Assert.Single(defaults.Templates, template =>
            template.Grants.Any(grant => grant.Permission == PermissionCodes.ProjectOriginalBudgetView)).RoleCode);
        var budgetService = new ProjectBudgetService(repository, budgets, new InMemoryU9ProcurementRepository(), TimeProvider.System, new InMemoryMaterialRepository(TimeProvider.System));
        await budgets.SaveAsync(saved with { Lines = saved.Lines.Select(line =>
            line.Category == "Standard" ? line with { BudgetAmount = 300m } : line).ToArray() }, saved.RowVersion, default);

        var mainBudget = await budgetService.GetAsync(project.Id, "planner", UserRole.PlanningManager, default);
        Assert.True(mainBudget.CanViewOriginalBudget);
        Assert.Null(mainBudget.OriginalBudgetSourceProjectCode);
        Assert.Equal(820.25m, mainBudget.OriginalBudgetAmount);
        Assert.Equal(120.25m, mainBudget.Rows.Single(row => row.Input.Category == "Standard").OriginalBudgetAmount);
        var childBudget = await budgetService.GetAsync(child.Id, "planner", UserRole.PlanningManager, default);
        Assert.True(childBudget.CanViewOriginalBudget);
        Assert.Equal(project.Code, childBudget.OriginalBudgetSourceProjectCode);
        Assert.Equal(mainBudget.OriginalBudgetAmount, childBudget.OriginalBudgetAmount);

        await PermissionTestUsers.Revoke(repository, "PlanningManager", PermissionCodes.ProjectOriginalBudgetView);
        await repository.GetAuthorizationSettingsAsync(default);
        var revoked = await budgetService.GetAsync(child.Id, "planner", UserRole.PlanningManager, default);
        Assert.False(revoked.CanViewOriginalBudget);
        Assert.Null(revoked.OriginalBudgetAmount);
        Assert.Null(revoked.OriginalBudgetSourceProjectCode);
        Assert.All(revoked.Rows, row => Assert.Null(row.OriginalBudgetAmount));

        var settings = await repository.GetAuthorizationSettingsAsync(default);
        var scoped = new AuthorizationTemplate("qa-application-budget", "测试立项金额授权", "", [new(PermissionCodes.ProjectOriginalBudgetView, ["company"])]);
        var childAssignment = new AuthorizationAssignment(Guid.NewGuid(), "planner", scoped.Key, project.OrganizationId!.Value, "project", child.Id);
        settings = await repository.SaveAuthorizationSettingsAsync(settings with
        {
            Templates = [..settings.Templates, scoped],
            Assignments = [..settings.Assignments, childAssignment]
        }, settings.Revision, default);
        var childOnly = await budgetService.GetAsync(child.Id, "planner", UserRole.PlanningManager, default);
        Assert.False(childOnly.CanViewOriginalBudget);
        Assert.Null(childOnly.OriginalBudgetAmount);
        await repository.SaveAuthorizationSettingsAsync(settings with
        {
            Assignments = [..settings.Assignments, childAssignment with { Id = Guid.NewGuid(), TargetId = project.Id }]
        }, settings.Revision, default);
        Assert.Equal(820.25m, (await budgetService.GetAsync(child.Id, "planner", UserRole.PlanningManager, default)).OriginalBudgetAmount);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(1000000001)]
    [InlineData(1.234)]
    public async Task InvalidBudgetAmountsCannotBeSaved(double invalid)
    {
        var (_, service, _) = await Setup(budgetLeaders: true);
        var input = Input() with { BudgetAmounts = new Dictionary<string, decimal?> { ["Standard"] = (decimal)invalid } };
        await Assert.ThrowsAsync<PdmRuleException>(() => service.SaveAsync(null, ApplicationRequest(input, 0), "assistant", UserRole.ProductionViewer, default));
    }

    [Fact]
    public async Task UnauthorizedApplicantCanCompleteLifecycleWithoutReadingOrErasingStoredBudget()
    {
        var (repository, service, _) = await Setup();
        var draft = await service.SaveAsync(null, ApplicationRequest(Input(), 0), "assistant", UserRole.ProductionViewer, default);
        var secret = draft.Data with { Input = draft.Data.Input with { BudgetAmounts = ProjectBudgetCategories.All.ToDictionary(key => key, _ => (decimal?)125m) } };
        var stored = await repository.SaveApplicationAsync(draft with { Data = secret, RowVersion = draft.RowVersion + 1 },
            new(Guid.NewGuid(), 0, "历史预算", "old-leader", "历史负责人", DateTimeOffset.UtcNow, secret), draft.RowVersion, default);
        var detail = await service.DetailAsync(draft.Id, "assistant", UserRole.ProductionViewer, default);
        Assert.False(detail.Application.Data.CanViewBudget);
        Assert.Null(detail.Application.Data.Input.BudgetAmounts);
        Assert.All(detail.History, entry => Assert.Null(entry.Data.Input.BudgetAmounts));
        var submitted = await service.SaveAsync(draft.Id, ApplicationRequest(Input(), stored.RowVersion, true), "assistant", UserRole.ProductionViewer, default);
        Assert.Null(submitted.Data.Input.BudgetAmounts);
        Assert.All((await repository.FindApplicationAsync(draft.Id, draft.CompanyId, default))!.Data.Input.BudgetAmounts!.Values, amount => Assert.Equal(125m, amount));
        var withdrawn = await service.WithdrawAsync(draft.Id, new(submitted.RowVersion), "assistant", UserRole.ProductionViewer, default);
        Assert.Null(withdrawn.Data.Input.BudgetAmounts);
        submitted = await service.SaveAsync(draft.Id, ApplicationRequest(Input(), withdrawn.RowVersion, true), "assistant", UserRole.ProductionViewer, default);
        var approved = await service.ApproveAsync(draft.Id, Approval(submitted), "planner", UserRole.PlanningManager, default);
        Assert.Null(approved.Data.Input.BudgetAmounts);
        await PermissionTestUsers.Scope(repository, "PlanningManager", AuthorizationActions.FinancialBudgetRead, "company");
        Assert.True(await AuthorizationPolicy.CanAsync(repository, approved.ProjectId!.Value, "planner", AuthorizationActions.FinancialBudgetRead, default));
        detail = await service.DetailAsync(draft.Id, "planner", UserRole.PlanningManager, default);
        Assert.False(detail.Application.Data.CanViewBudget);
        Assert.Null(detail.Application.Data.Input.BudgetAmounts);
        Assert.All(detail.History, entry => {
            Assert.Null(entry.Data.Input.BudgetAmounts);
            Assert.Null(entry.ApprovedData?.Input.BudgetAmounts);
            Assert.Null(entry.Approval?.ProjectData?.BudgetAmounts);
        });
        Assert.All((await service.GetAsync("assistant", UserRole.ProductionViewer, default)).Applications, app => Assert.Null(app.Data.Input.BudgetAmounts));
    }

    [Fact]
    public async Task ApplicantAndApproverCannotInjectBudgetWithoutFinancialPosition()
    {
        var (_, service, _) = await Setup();
        var secret = Input() with { BudgetAmounts = new Dictionary<string, decimal?> { ["Standard"] = 999m } };
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.SaveAsync(null, ApplicationRequest(secret, 0), "assistant", UserRole.ProductionViewer, default));
        var submitted = await service.SaveAsync(null, ApplicationRequest(Input(), 0, true), "assistant", UserRole.ProductionViewer, default);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.ApproveAsync(submitted.Id, Approval(submitted) with { ProjectData = secret }, "planner", UserRole.PlanningManager, default));
        Assert.Equal(ProjectApplicationService.Pending, (await service.DetailAsync(submitted.Id, "assistant", UserRole.ProductionViewer, default)).Application.Status);
    }

    [Fact]
    public async Task SettlementDraftKeepsUnfinishedRowsButSubmissionAndApprovalRequireCompleteRows()
    {
        var (_, service, _) = await Setup();
        var partial = Input() with { SettlementLines = [new("  设备款  ", Quantity: 2), new("")] };
        var draft = await service.SaveAsync(null, ApplicationRequest(partial, 0), "assistant", UserRole.ProductionViewer, default);
        Assert.Equal(2, draft.Data.Input.SettlementLines!.Count);
        Assert.Equal("设备款", draft.Data.Input.SettlementLines[0].Content);
        Assert.Null(draft.Data.Input.SettlementAmount);
        var error = await Assert.ThrowsAsync<PdmRuleException>(() => service.SaveAsync(draft.Id, ApplicationRequest(partial, draft.RowVersion, true), "assistant", UserRole.ProductionViewer, default));
        Assert.Contains("第1行", error.Message);

        var submitted = await service.SaveAsync(draft.Id, ApplicationRequest(Input() with { SettlementLines = [new("免费配件", Quantity: 1, UnitPrice: 0)] }, draft.RowVersion, true), "assistant", UserRole.ProductionViewer, default);
        Assert.Equal(0m, submitted.Data.Input.SettlementAmount);
        await Assert.ThrowsAsync<PdmRuleException>(() => service.ApproveAsync(submitted.Id, Approval(submitted) with { ProjectData = partial }, "planner", UserRole.PlanningManager, default));
        Assert.Equal(ProjectApplicationService.Pending, (await service.DetailAsync(submitted.Id, "assistant", UserRole.ProductionViewer, default)).Application.Status);
    }

    [Fact]
    public async Task ApprovedSettlementInitializesBudgetAndRetryKeepsLaterEditsAndFrozenSnapshots()
    {
        var budgets = new InMemoryProjectBudgetRepository();
        var (repository, service, _) = await Setup(budgets: budgets);
        var original = new[] { new ProjectSettlementLine("设备款", "台", 2, 123.45m, "申请明细"), new ProjectSettlementLine("免费配件", "套", 1, 0) };
        var submitted = await service.SaveAsync(null, ApplicationRequest(Input() with { SettlementLines = original }, 0, true), "assistant", UserRole.ProductionViewer, default);
        original[0] = original[0] with { UnitPrice = 999m };
        Assert.Equal(246.90m, submitted.Data.Input.SettlementAmount);
        var final = new[] { new ProjectSettlementLine("最终设备款", "台", 3, 120.25m, "审批明细"), submitted.Data.Input.SettlementLines![1] };
        var command = Approval(submitted) with { ProjectData = submitted.Data.Input with { SettlementLines = final } };
        var approved = await service.ApproveAsync(submitted.Id, command, "planner", UserRole.PlanningManager, default);
        final[0] = final[0] with { UnitPrice = 999m };
        var saved = (await budgets.FindAsync(approved.ProjectId!.Value, default))!;
        Assert.Equal(360.75m, ProjectApplicationSettlements.Total(saved.SettlementLines));
        Assert.Equal("审批明细", saved.SettlementLines![0].Note);
        Assert.Equal("台", saved.SettlementLines[0].Unit);
        Assert.Equal(3m, saved.SettlementLines[0].Quantity);
        Assert.Equal(120.25m, saved.SettlementLines[0].UnitPrice);
        Assert.All(saved.Lines, line => Assert.Null(line.BudgetAmount));

        var budgetService = new ProjectBudgetService(repository, budgets, new InMemoryU9ProcurementRepository(), TimeProvider.System, new InMemoryMaterialRepository(TimeProvider.System));
        var view = await budgetService.GetAsync(saved.ProjectId, "planner", UserRole.PlanningManager, default);
        Assert.Equal(360.75m, view.SettlementAmount);
        Assert.True(view.SettlementFromApplication);
        Assert.False(view.CanEditSettlement);
        await budgets.SaveAsync(saved with { SettlementLines = [new("建项后调整", "台", 1, 800m)] }, saved.RowVersion, default);
        await service.ApproveAsync(submitted.Id, command, "planner", UserRole.PlanningManager, default);
        var edited = (await budgets.FindAsync(saved.ProjectId, default))!;
        Assert.Equal(2, edited.RowVersion);
        Assert.Equal(800m, ProjectApplicationSettlements.Total(edited.SettlementLines));
        var currentView = await budgetService.GetAsync(saved.ProjectId, "planner", UserRole.PlanningManager, default);
        Assert.Equal(360.75m, currentView.SettlementAmount);
        Assert.Equal("最终设备款", currentView.SettlementLines![0].Content);
        var history = (await service.DetailAsync(submitted.Id, "assistant", UserRole.ProductionViewer, default)).History;
        Assert.Equal(2, history.Count);
        Assert.All(history, entry => Assert.Equal(246.90m, entry.Data.Input.SettlementAmount));
        Assert.Equal(360.75m, history.Last().ApprovedData!.Input.SettlementAmount);
    }

    private sealed class NumberClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 10, 19, 15, 59, 59, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public async Task ApplicationNumbersUseFourDigitsResetAtChinaMidnightAndNeverChangeWhenEditing()
    {
        var clock = new NumberClock();
        var (repository, service, _) = await Setup(clock);
        await Assert.ThrowsAsync<PdmRuleException>(() => service.SaveAsync(null, ApplicationRequest(Input() with { ProjectName = "" }, 0, true), "assistant", UserRole.ProductionViewer, default));
        var first = await service.SaveAsync(null, ApplicationRequest(Input(), 0, true), "assistant", UserRole.ProductionViewer, default);
        var second = await service.SaveAsync(null, ApplicationRequest(Input(), 0, true), "assistant", UserRole.ProductionViewer, default);
        Assert.Equal("LX20261019-0001", first.Number);
        Assert.Equal("LX20261019-0002", second.Number);
        var edited = await service.SaveAsync(first.Id, ApplicationRequest(Input() with { Remarks = "修改后重新提交" }, first.RowVersion), "assistant", UserRole.ProductionViewer, default);
        Assert.Equal(first.Number, edited.Number);
        Assert.Equal(2, (await service.DetailAsync(first.Id, "assistant", UserRole.ProductionViewer, default)).History.Count);
        var legacy = first with { Id = Guid.NewGuid(), Number = "LX20261019-AFCFEA92BA69", Status = ProjectApplicationService.Draft };
        await repository.SaveApplicationAsync(legacy, new(Guid.NewGuid(), legacy.Revision, "保存草稿", "assistant", "销售助理甲", clock.Now, legacy.Data), 0, default);
        var oldEdited = await service.SaveAsync(legacy.Id, ApplicationRequest(Input(), legacy.RowVersion), "assistant", UserRole.ProductionViewer, default);
        Assert.Equal(legacy.Number, oldEdited.Number);
        clock.Now = clock.Now.AddSeconds(2);
        var nextDay = await service.SaveAsync(null, ApplicationRequest(Input(), 0, true), "assistant", UserRole.ProductionViewer, default);
        Assert.Equal("LX20261020-0001", nextDay.Number);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OptionalOrderDateCreatesProjectAndChildrenWithoutInventingDate(bool special)
    {
        var (repository, service, contacts) = await Setup();
        var app = await service.SaveAsync(null, ApplicationRequest(Input(special), 0, true), "assistant", UserRole.ProductionViewer, default);
        Assert.Equal("待审批", app.Status);
        Assert.Null(app.Data.Input.OrderDate);
        var approved = await service.ApproveAsync(app.Id, Approval(app), "planner", UserRole.PlanningManager, default);
        Assert.Equal(special ? ProjectApplicationService.PendingContract : ProjectApplicationService.Approved, approved.Status);
        var project = (await repository.FindProjectAsync(approved.ProjectId!.Value, default))!;
        Assert.Equal(special, project.IsSpecialInitiation);
        Assert.Null(project.SignedDate);
        Assert.Equal(app.Id, project.SourceApplicationId);
        Assert.Equal(Input().DeliveryDate, project.DeliveryDate);
        Assert.Equal("提前立项设备", project.Name);
        Assert.Equal("审批补充别名", project.ProjectAlias);
        var child = await repository.CreateSubprojectAsync(new(project.Id, "设备子项目", null, 1), default);
        Assert.Null(child.SignedDate);
        Assert.Equal(special, child.IsSpecialInitiation);
        Assert.Equal("sales", (await contacts.FindAsync(project.Id, default))!.SalesPeople);
        Assert.Equal("pre1、pre2", (await contacts.FindAsync(project.Id, default))!.PresalesPeople);
        var history = (await service.DetailAsync(app.Id, "assistant", UserRole.ProductionViewer, default)).History;
        Assert.Equal(["提交申请", "批准并创建主项目"], history.Select(x => x.Action));
        Assert.Equal("未签合同客户", history[0].Data.Input.CustomerName);
        Assert.Equal(approved.ProjectId, history[1].ProjectId);
        Assert.Contains(await repository.ListUserNotificationsAsync("planner", 20, default), x => x.Category == "project-application");
        Assert.Contains(await repository.ListUserNotificationsAsync("assistant", 20, default), x => x.Title == "立项申请已批准");
    }

    [Fact]
    public async Task HistoricalApprovalWithoutContractUsesTheApprovedInitiationType()
    {
        var (repository, service, _) = await Setup();
        var application = await service.SaveAsync(null, ApplicationRequest(Input(false), 0, true), "assistant", UserRole.ProductionViewer, default);
        var approved = await service.ApproveAsync(application.Id, Approval(application) with { ProjectData = Input() with { Contract = new("", "") } },
            "planner", UserRole.PlanningManager, default);
        var legacy = await repository.SaveApplicationAsync(approved with { Status = ProjectApplicationService.Approved, Contract = null, RowVersion = approved.RowVersion + 1 },
            new(Guid.NewGuid(), approved.Revision, "历史记录", "planner", "计划管理甲", approved.UpdatedAt, approved.Data), approved.RowVersion, default);
        var detail = await service.DetailAsync(legacy.Id, "assistant", UserRole.ProductionViewer, default);
        Assert.Equal(ProjectApplicationService.PendingContract, detail.Application.Status);
        Assert.True(detail.CanSupplementContract);
        var saved = await service.SupplementContractAsync(legacy.Id, new(legacy.RowVersion, new("HT-OLD-01", "补齐原约定")), "assistant", UserRole.ProductionViewer, default);
        Assert.Equal(ProjectApplicationService.Approved, saved.Status);
        Assert.Equal(legacy.ProjectId, saved.ProjectId);
        Assert.Equal(application.Data.Input.Contract, saved.Data.Input.Contract);
    }

    [Fact]
    public async Task ReturnAndResubmitKeepEverySubmittedSnapshotAndDecision()
    {
        var (_, service, _) = await Setup();
        var first = await service.SaveAsync(null, ApplicationRequest(Input(), 0, true), "assistant", UserRole.ProductionViewer, default);
        await Assert.ThrowsAsync<PdmRuleException>(() => service.ReturnAsync(first.Id, new(first.RowVersion, ""), "planner", UserRole.PlanningManager, default));
        var returned = await service.ReturnAsync(first.Id, new(first.RowVersion, "交货日期需延后"), "planner", UserRole.PlanningManager, default);
        var second = await service.SaveAsync(first.Id, ApplicationRequest(Input() with { ProjectName = "调整后的设备", DeliveryDate = new(2027, 1, 20) }, returned.RowVersion, true), "assistant", UserRole.ProductionViewer, default);
        var approved = await service.ApproveAsync(first.Id, Approval(second), "planner", UserRole.PlanningManager, default);
        var detail = await service.DetailAsync(first.Id, "assistant", UserRole.ProductionViewer, default);
        Assert.Equal(2, approved.Revision);
        Assert.Equal(["提交申请", "退回修改", "提交申请", "批准并创建主项目"], detail.History.Select(x => x.Action));
        Assert.Equal("提前立项设备", detail.History[0].Data.Input.ProjectName);
        Assert.Equal(new DateOnly(2026, 12, 30), detail.History[0].Data.Input.DeliveryDate);
        Assert.Equal("交货日期需延后", detail.History[1].Comment);
        Assert.Equal("调整后的设备", detail.History[2].Data.Input.ProjectName);
        Assert.False(detail.CanEdit);
        await Assert.ThrowsAsync<PdmConflictException>(() => service.SaveAsync(first.Id, ApplicationRequest(Input(), approved.RowVersion), "assistant", UserRole.ProductionViewer, default));
    }

    [Fact]
    public async Task RepeatedAndConcurrentApprovalsCreateExactlyOneProjectAndApprovalEvent()
    {
        var (repository, service, _) = await Setup();
        var app = await service.SaveAsync(null, ApplicationRequest(Input(), 0, true), "assistant", UserRole.ProductionViewer, default);
        var command = Approval(app);
        var results = await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => Task.Run(() => service.ApproveAsync(app.Id, command, "planner", UserRole.PlanningManager, default))));
        Assert.Single(results.Select(x => x.ProjectId).Distinct());
        Assert.Single(await repository.ListProjectsAsync(default), x => x.SourceApplicationId == app.Id);
        Assert.Single(await repository.ListApplicationHistoryAsync(app.Id, default), x => x.Action == "批准并创建主项目");
    }

    [Fact]
    public async Task InvalidApprovalDoesNotChangeApplicationOrAllocateProject()
    {
        var (repository, service, _) = await Setup();
        var app = await service.SaveAsync(null, ApplicationRequest(Input(), 0, true), "assistant", UserRole.ProductionViewer, default);
        var before = (await repository.ListProjectsAsync(default)).Count;
        await Assert.ThrowsAsync<PdmRuleException>(() => service.ApproveAsync(app.Id, Approval(app) with { CustomerId = Guid.NewGuid() }, "planner", UserRole.PlanningManager, default));
        var detail = await service.DetailAsync(app.Id, "assistant", UserRole.ProductionViewer, default);
        Assert.Equal("待审批", detail.Application.Status);
        Assert.Single(detail.History);
        Assert.Equal(before, (await repository.ListProjectsAsync(default)).Count);
    }

    [Fact]
    public async Task FillingOrderDateAndEditingProjectDoNotAlterOriginalApplication()
    {
        var (repository, service, _) = await Setup();
        var app = await service.SaveAsync(null, ApplicationRequest(Input(), 0, true), "assistant", UserRole.ProductionViewer, default);
        var approved = await service.ApproveAsync(app.Id, Approval(app), "planner", UserRole.PlanningManager, default);
        var project = await service.UpdateOrderDateAsync(approved.ProjectId!.Value, new(new(2026, 11, 1), null), "planner", UserRole.PlanningManager, default);
        Assert.Equal(new DateOnly(2026, 11, 1), project.SignedDate);
        await Assert.ThrowsAsync<PdmConflictException>(() => service.UpdateOrderDateAsync(project.Id, new(new(2026, 11, 2), null), "planner", UserRole.PlanningManager, default));
        await repository.UpdateProjectDetailsAsync(project.Id, new(project.OrganizationId, project.ProjectTypeCode, project.EquipmentTypeCode, null, "执行期改名", null, project.SignedDate, 1), default);
        var detail = await service.DetailAsync(app.Id, "assistant", UserRole.ProductionViewer, default);
        Assert.Null(detail.Application.Data.Input.OrderDate);
        Assert.Equal("提前立项设备", detail.Application.Data.Input.ProjectName);
        Assert.All(detail.History, entry => Assert.Null(entry.Data.Input.OrderDate));
        Assert.Equal(2, detail.History.Count);
    }

    [Fact]
    public async Task ApplicantOwnershipRolesTenantIsolationAndStaleWritesAreEnforced()
    {
        var (repository, service, _) = await Setup();
        var app = await service.SaveAsync(null, ApplicationRequest(Input(), 0, true), "assistant", UserRole.ProductionViewer, default);
        Assert.Empty((await service.GetAsync("assistant2", UserRole.ProductionViewer, default)).Applications);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.DetailAsync(app.Id, "assistant2", UserRole.ProductionViewer, default));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.ApproveAsync(app.Id, Approval(app), "assistant", UserRole.ProductionViewer, default));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.SaveAsync(null, ApplicationRequest(Input(), 0, true), "planner", UserRole.PlanningManager, default));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.SaveAsync(app.Id, ApplicationRequest(Input(), app.RowVersion), "assistant2", UserRole.ProductionViewer, default));
        var withdrawn = await service.WithdrawAsync(app.Id, new(app.RowVersion), "assistant", UserRole.ProductionViewer, default);
        Assert.Equal("已撤回", withdrawn.Status);
        await Assert.ThrowsAsync<PdmConflictException>(() => service.ApproveAsync(app.Id, Approval(app), "planner", UserRole.PlanningManager, default));
        await Assert.ThrowsAsync<PdmConflictException>(() => service.SaveAsync(app.Id, ApplicationRequest(Input(), app.RowVersion, true), "assistant", UserRole.ProductionViewer, default));
        var second = await service.SaveAsync(app.Id, ApplicationRequest(Input(), withdrawn.RowVersion, true), "assistant", UserRole.ProductionViewer, default);
        Assert.Equal(2, second.Revision);
        Assert.Null(await repository.FindApplicationAsync(app.Id, Guid.NewGuid(), default));
    }

    [Fact]
    public async Task DraftMayBeIncompleteButSubmittedDatesAndPeopleAreValidated()
    {
        var (_, service, _) = await Setup();
        var draft = await service.SaveAsync(null, ApplicationRequest(Input() with { ProjectName = "", CustomerName = "", DeliveryDate = null, SalesUsername = "", PresalesUsernames = [] }, 0), "assistant", UserRole.ProductionViewer, default);
        Assert.Equal("草稿", draft.Status);
        Assert.Equal(0, draft.Revision);
        await Assert.ThrowsAsync<PdmRuleException>(() => service.SaveAsync(draft.Id, ApplicationRequest(draft.Data.Input, draft.RowVersion, true), "assistant", UserRole.ProductionViewer, default));
        await Assert.ThrowsAsync<PdmRuleException>(() => service.SaveAsync(null, ApplicationRequest(Input() with { OrderDate = new(2027, 1, 1) }, 0, true), "assistant", UserRole.ProductionViewer, default));
        await Assert.ThrowsAsync<PdmRuleException>(() => service.SaveAsync(null, ApplicationRequest(Input() with { PresalesUsernames = ["missing-person"] }, 0, true), "assistant", UserRole.ProductionViewer, default));
    }

    [Fact]
    public async Task ApplicantCanRevisePendingApplicationWithoutLosingEarlierSubmissionOrApprovingStaleVersion()
    {
        var (_, service, _) = await Setup();
        var first = await service.SaveAsync(null, ApplicationRequest(Input(), 0, true), "assistant", UserRole.ProductionViewer, default);
        Assert.True((await service.DetailAsync(first.Id, "assistant", UserRole.ProductionViewer, default)).CanEdit);
        var changed = Input() with { ProjectName = "申请人修改的项目", OrderDate = new(2026, 11, 1), SalesUsername = "sales2", PresalesUsernames = ["pre3"], Remarks = "更新交期及人员" };
        var revised = await service.SaveAsync(first.Id, ApplicationRequest(changed, first.RowVersion), "assistant", UserRole.ProductionViewer, default);
        Assert.Equal("待审批", revised.Status);
        Assert.Equal(2, revised.Revision);
        var history = (await service.DetailAsync(first.Id, "assistant", UserRole.ProductionViewer, default)).History;
        Assert.Equal("提前立项设备", history[0].Data.Input.ProjectName);
        Assert.Null(history[0].Data.Input.OrderDate);
        Assert.Equal("修改并重新提交", history[1].Action);
        Assert.Equal("申请人修改的项目", history[1].Data.Input.ProjectName);
        Assert.Equal("销售乙", history[1].Data.SalesName);
        await Assert.ThrowsAsync<PdmConflictException>(() => service.ApproveAsync(first.Id, Approval(first), "planner", UserRole.PlanningManager, default));
        await Assert.ThrowsAsync<PdmConflictException>(() => service.SaveAsync(first.Id, ApplicationRequest(changed, first.RowVersion, true), "assistant", UserRole.ProductionViewer, default));
        var approved = await service.ApproveAsync(first.Id, Approval(revised), "planner", UserRole.PlanningManager, default);
        Assert.Equal(ProjectApplicationService.PendingContract, approved.Status);
        await Assert.ThrowsAsync<PdmConflictException>(() => service.SaveAsync(first.Id, ApplicationRequest(changed, approved.RowVersion, true), "assistant", UserRole.ProductionViewer, default));
    }

    [Fact]
    public async Task ApproverCanEditProjectFieldsAndKeepsOriginalAndFinalSnapshotsSeparately()
    {
        var (repository, service, contacts) = await Setup();
        var app = await service.SaveAsync(null, ApplicationRequest(Input(), 0, true), "assistant", UserRole.ProductionViewer, default);
        var finalInput = Input() with { ProjectName = "审批后确定的项目", OrderDate = new(2026, 11, 2), DeliveryDate = new(2027, 2, 1),
            SalesUsername = "sales2", PresalesUsernames = ["pre3", "pre1"], Remarks = "审批调整客户交期及人员", IsSpecial = false,
            Contract = new("HT-2026-02", "交付设备及现场调试") };
        var approved = await service.ApproveAsync(app.Id, Approval(app) with { ProjectData = finalInput, Quantity = 2 }, "planner", UserRole.PlanningManager, default);
        var project = (await repository.FindProjectAsync(approved.ProjectId!.Value, default))!;
        Assert.Equal(finalInput.ProjectName, project.Name);
        Assert.Equal(finalInput.OrderDate, project.SignedDate);
        Assert.Equal(finalInput.DeliveryDate, project.DeliveryDate);
        Assert.False(project.IsSpecialInitiation);
        Assert.Equal(2, project.Quantity);
        var staff = (await contacts.FindAsync(project.Id, default))!;
        Assert.Equal("sales2", staff.SalesPeople);
        Assert.Equal("pre3、pre1", staff.PresalesPeople);
        var detail = await service.DetailAsync(app.Id, "assistant", UserRole.ProductionViewer, default);
        Assert.Equal("提前立项设备", detail.Application.Data.Input.ProjectName);
        Assert.Null(detail.Application.Data.Input.OrderDate);
        Assert.True(detail.Application.Data.Input.IsSpecial);
        var approvalEvent = detail.History.Last();
        Assert.Equal("提前立项设备", approvalEvent.Data.Input.ProjectName);
        Assert.Equal(finalInput.ProjectName, approvalEvent.ApprovedData!.Input.ProjectName);
        Assert.Equal("销售乙", approvalEvent.ApprovedData.SalesName);
        Assert.Equal(["售前丙", "售前甲"], approvalEvent.ApprovedData.PresalesPeople.Select(x => x.DisplayName));
        Assert.Equal(project.CustomerName, approvalEvent.ApprovedData.Input.CustomerName);
        Assert.Equal(finalInput.Remarks, approvalEvent.Approval!.ProjectData!.Remarks);
    }

    [Fact]
    public async Task EditedApprovalFieldsAreValidatedBeforeProjectCreation()
    {
        var (repository, service, _) = await Setup();
        var app = await service.SaveAsync(null, ApplicationRequest(Input(), 0, true), "assistant", UserRole.ProductionViewer, default);
        foreach (var invalid in new[] { Input() with { ProjectName = "" }, Input() with { DeliveryDate = null }, Input() with { SalesUsername = "" },
            Input() with { SalesUsername = "missing-person" }, Input() with { OrderDate = new(2027, 1, 1) } })
            await Assert.ThrowsAsync<PdmRuleException>(() => service.ApproveAsync(app.Id, Approval(app) with { ProjectData = invalid }, "planner", UserRole.PlanningManager, default));
        Assert.Equal("待审批", (await service.DetailAsync(app.Id, "assistant", UserRole.ProductionViewer, default)).Application.Status);
        Assert.Single(await repository.ListApplicationHistoryAsync(app.Id, default));
        Assert.DoesNotContain(await repository.ListProjectsAsync(default), x => x.SourceApplicationId == app.Id);
    }
}
