using System.Text.Json;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;
using Upton.Pdm.Infrastructure;

namespace Upton.Pdm.Tests;

public sealed class ProjectBudgetServiceTests
{
    [Fact]
    public async Task FreshExecutionBudgetDefaultsApplyOnlyToPlanningAndAdministratorsAndCanBeRevoked()
    {
        var repository = global::Upton.Pdm.Domain.Tests.BusinessTestRepository.Create(TimeProvider.System);
        var project = await CreateCompanyProjectAsync(repository);
        await PermissionTestUsers.Ensure(repository, ("planner", UserRole.PlanningManager), ("admin", UserRole.Administrator), ("engineer", UserRole.Engineer));
        var settings = await repository.GetAuthorizationSettingsAsync(default);
        Assert.True(settings.ProjectBudgetExecutionEditDefaultsApplied);
        var defaults = settings.Templates.Where(template => template.Grants.Any(grant => grant.Permission == PermissionCodes.ProjectBudgetExecutionEdit)).OrderBy(template => template.RoleCode).ToArray();
        Assert.Equal(new[] { nameof(UserRole.Administrator), nameof(UserRole.PlanningManager) }, defaults.Select(template => template.RoleCode));
        Assert.All(defaults, template => Assert.Equal(new[] { "company" }, template.Grants.Single(grant => grant.Permission == PermissionCodes.ProjectBudgetExecutionEdit).Scopes));

        var store = new InMemoryProjectBudgetRepository();
        await store.SaveAsync(new(project.Id, ProjectBudgetCategories.All.Select(category => new ProjectBudgetLine(category, 100m)).ToArray()), 0, default);
        var service = new ProjectBudgetService(repository, store, new InMemoryU9ProcurementRepository(), TimeProvider.System, new InMemoryMaterialRepository(TimeProvider.System));
        foreach (var (username, role) in new[] { ("planner", UserRole.PlanningManager), ("admin", UserRole.Administrator) })
        {
            var view = await service.GetAsync(project.Id, username, role, default);
            Assert.True(view.CanEditMaterialBudgetAmount);
            Assert.True(view.CanEditLaborBudgetAmount);
            Assert.Equal(100m, view.Rows.Single(row => row.Input.Category == "Standard").Input.BudgetAmount);
            Assert.True(await AuthorizationPolicy.CanAsync(repository, project.Id, username, PermissionCodes.ProjectBudgetExecutionEdit, default));
        }
        Assert.False(await AuthorizationPolicy.CanAsync(repository, project.Id, "engineer", PermissionCodes.ProjectBudgetExecutionEdit, default));

        var saved = await repository.SaveAuthorizationSettingsAsync(settings with
        {
            Templates = settings.Templates.Select(template => template.RoleCode == nameof(UserRole.PlanningManager)
                ? template with { Grants = template.Grants.Where(grant => grant.Permission != PermissionCodes.ProjectBudgetExecutionEdit).ToArray() }
                : template).ToArray()
        }, settings.Revision, default);
        Assert.Same(saved, AuthorizationMigration.EnableProjectBudgetExecutionEditDefaults(saved));
        Assert.False(await AuthorizationPolicy.CanAsync(repository, project.Id, "planner", PermissionCodes.ProjectBudgetExecutionEdit, default));
    }

    [Fact]
    public async Task LegacyExecutionGrantsCannotBypassGateAndActualSavePreservesHistoricalBudgetFields()
    {
        var repository = global::Upton.Pdm.Domain.Tests.BusinessTestRepository.Create(TimeProvider.System);
        var project = await CreateCompanyProjectAsync(repository);
        await PermissionTestUsers.Ensure(repository, ("editor", UserRole.Engineer));
        await repository.SetRolePermissionsAsync(nameof(UserRole.Engineer), [PermissionCodes.ProjectView, PermissionCodes.ProjectContentView,
            PermissionCodes.ProjectBudgetView, ProjectCenterPermissions.Tab("budget"), ProjectCenterPermissions.Write], default);
        await FinancialTestActors.GrantAsync(repository, nameof(UserRole.Engineer), new AuthorizationGrant(PermissionCodes.ProjectBudgetView, ["company"]));
        var settings = await repository.GetAuthorizationSettingsAsync(default);
        var legacy = new[] { PermissionCodes.ProjectBudgetEdit, PermissionCodes.ProjectLaborBudgetAmountEdit, PermissionCodes.ProjectLaborActualAmountEdit,
            PermissionCodes.ProjectBudgetAssessmentEdit, AuthorizationActions.FinancialBudgetRead, AuthorizationActions.FinancialBudgetMaintain };
        await repository.SaveAuthorizationSettingsAsync(settings with
        {
            Templates = settings.Templates.Select(template => template.RoleCode == nameof(UserRole.Engineer)
                ? template with { Grants = [.. template.Grants.Where(grant => !legacy.Contains(grant.Permission)), .. legacy.Select(code => new AuthorizationGrant(code, ["company"]))] }
                : template).ToArray()
        }, settings.Revision, default);

        var store = new InMemoryProjectBudgetRepository();
        var original = new ProjectBudgetLine("MechanicalDesign", 100m, 50m, PlannedHours: 3m, HourlyRate: 20m);
        var reserve = new ProjectBudgetLine(ProjectBudgetCategories.Reserve, 300m);
        await store.SaveAsync(new(project.Id, [original, reserve], ManualActualAmounts: true), 0, default);
        var service = new ProjectBudgetService(repository, store, new InMemoryU9ProcurementRepository(), TimeProvider.System, new InMemoryMaterialRepository(TimeProvider.System));
        var view = await service.GetAsync(project.Id, "editor", UserRole.Engineer, default);
        Assert.False(view.CanEditLaborBudgetAmount);
        Assert.True(view.CanEditLaborActualAmount);
        Assert.Equal(100m, view.Rows.Single(row => row.Input.Category == original.Category).BudgetAmount);
        Assert.DoesNotContain(view.Rows, row => row.Input.Category == reserve.Category);
        Assert.True(await AuthorizationPolicy.CanAsync(repository, project.Id, "editor", PermissionCodes.ProjectBudgetAssessmentEdit, default));

        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        foreach (var field in new[] { "budgetAmount", "plannedHours", "hourlyRate" })
        {
            var tampered = JsonSerializer.Deserialize<SaveProjectBudgetCommand>(
                $$"""{"expectedRowVersion":1,"lines":[{"category":"MechanicalDesign","actualAmount":75,"{{field}}":250}]}""", options)!;
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.SaveAsync(project.Id, tampered, "editor", UserRole.Engineer, default));
        }
        var partial = JsonSerializer.Deserialize<SaveProjectBudgetCommand>(
            """{"expectedRowVersion":1,"lines":[{"category":"MechanicalDesign","actualAmount":75}]}""", options)!;
        await service.SaveAsync(project.Id, partial, "editor", UserRole.Engineer, default);
        var stored = (await store.FindAsync(project.Id, default))!;
        Assert.Equal(original with { ActualAmount = 75m }, stored.Lines.Single(line => line.Category == original.Category));
        Assert.Equal(reserve, stored.Lines.Single(line => line.Category == reserve.Category));
    }

    [Theory]
    [InlineData(PermissionCodes.ProjectMaterialBudgetAmountEdit, "Standard", true)]
    [InlineData(PermissionCodes.ProjectMaterialActualAmountEdit, "Standard", false)]
    [InlineData(PermissionCodes.ProjectLaborBudgetAmountEdit, "MechanicalDesign", true)]
    [InlineData(PermissionCodes.ProjectLaborActualAmountEdit, "MechanicalDesign", false)]
    public async Task SummaryGrantUpdatesOnlyItsScopedAmount(string permission, string category, bool isBudget)
    {
        var repository = global::Upton.Pdm.Domain.Tests.BusinessTestRepository.Create(TimeProvider.System);
        var project = await CreateCompanyProjectAsync(repository);
        await PermissionTestUsers.Ensure(repository, ("editor", UserRole.Engineer), ("admin", UserRole.Administrator));
        await repository.SetRolePermissionsAsync("Engineer", [PermissionCodes.ProjectView, PermissionCodes.ProjectContentView,
            PermissionCodes.ProjectBudgetView, ProjectCenterPermissions.Tab("budget"), ProjectCenterPermissions.Write], default);
        await FinancialTestActors.GrantAsync(repository, "Engineer", new AuthorizationGrant(PermissionCodes.ProjectBudgetView, ["company"]));
        var settings = await repository.GetAuthorizationSettingsAsync(default);
        var defaultRole = Assert.Single(settings.Templates, template => template.Grants.Any(grant => grant.Permission == permission));
        Assert.Equal("Administrator", defaultRole.RoleCode);
        Assert.True(settings.BudgetSummaryAmountEditDefaultsApplied);
        var grants = new List<AuthorizationGrant> { new(permission, ["company"]) };
        if (isBudget) grants.Add(new(PermissionCodes.ProjectBudgetExecutionEdit, ["company"]));
        var scope = new AuthorizationTemplate("qa-summary-editor", "汇总测试授权", "", grants);
        settings = await repository.SaveAuthorizationSettingsAsync(settings with
        {
            Templates = [..settings.Templates, scope],
            Assignments = [..settings.Assignments, new(Guid.NewGuid(), "editor", scope.Key, project.OrganizationId!.Value, "project", project.Id)]
        }, settings.Revision, default);

        var departmentId = Guid.NewGuid();
        var lines = ProjectBudgetCategories.All.Select(key => new ProjectBudgetLine(key, 100, 50, 30, Note: "原备注", DepartmentId: departmentId)).ToArray();
        var store = new InMemoryProjectBudgetRepository();
        await store.SaveAsync(new(project.Id, lines, OrderCategories: new Dictionary<string, string> { ["order"] = "Standard" }, ManualActualAmounts: true), 0, default);
        var service = new ProjectBudgetService(repository, store, new InMemoryU9ProcurementRepository(), TimeProvider.System, new InMemoryMaterialRepository(TimeProvider.System));
        var view = await service.GetAsync(project.Id, "editor", UserRole.Engineer, default);
        Assert.True(view.CanEdit);
        Assert.False(view.CanEditBudget);
        Assert.False(view.CanEditActual);
        Assert.Single(new[] { view.CanEditMaterialBudgetAmount, view.CanEditMaterialActualAmount,
            view.CanEditLaborBudgetAmount, view.CanEditLaborActualAmount }, enabled => enabled);
        var row = view.Rows.Single(item => item.Input.Category == category);
        Assert.Equal(isBudget ? 100m : (decimal?)null, row.Input.BudgetAmount);
        Assert.Equal(isBudget ? (decimal?)null : 50m, row.Input.ActualAmount);
        Assert.Null(row.Input.Note);
        Assert.Null(row.Input.DepartmentId);
        Assert.Empty(view.Orders);
        var outside = await repository.CreateSubprojectAsync(new(project.Id, "未授权子项目", null, 1), default);
        Assert.False((await service.GetAsync(outside.Id, "editor", UserRole.Engineer, default)).CanEdit);

        var update = isBudget ? new ProjectBudgetLine(category, BudgetAmount: 125m) : new ProjectBudgetLine(category, ActualAmount: 75m);
        var saved = await service.SaveAsync(project.Id, new([update], 1), "editor", UserRole.Engineer, default);
        var stored = (await store.FindAsync(project.Id, default))!;
        var originalLine = lines.Single(item => item.Category == category);
        Assert.Equal(originalLine with { BudgetAmount = isBudget ? 125m : 100m, ActualAmount = isBudget ? 50m : 75m },
            stored.Lines.Single(item => item.Category == category));
        Assert.Equal("Standard", stored.OrderCategories!["order"]);
        Assert.Equal(lines.Where(item => item.Category != category), stored.Lines.Where(item => item.Category != category));
        var prohibited = isBudget ? update with { ActualAmount = 1 } : update with { BudgetAmount = 1 };
        foreach (var tampered in new[] { prohibited, update with { Note = "越权备注" }, update with { DepartmentId = Guid.NewGuid() }, update with { Category = ProjectBudgetCategories.Reserve } })
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.SaveAsync(project.Id, new([tampered], saved.RowVersion), "editor", UserRole.Engineer, default));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.SaveAsync(project.Id, new([update], saved.RowVersion,
            new Dictionary<string, string> { ["order"] = "Equipment" }), "editor", UserRole.Engineer, default));
        var cleared = await service.SaveAsync(project.Id, new([new(category)], saved.RowVersion), "editor", UserRole.Engineer, default);
        var clearedRow = cleared.Rows.Single(item => item.Input.Category == category);
        Assert.Null(isBudget ? clearedRow.Input.BudgetAmount : clearedRow.Input.ActualAmount);

        await repository.SaveAuthorizationSettingsAsync(settings with { Assignments = settings.Assignments.Where(item => item.TemplateKey != scope.Key).ToArray() },
            settings.Revision, default);
        Assert.False((await service.GetAsync(project.Id, "editor", UserRole.Engineer, default)).CanEdit);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.SaveAsync(project.Id, new([update], cleared.RowVersion), "editor", UserRole.Engineer, default));
    }

    [Fact]
    public async Task AdministratorCanEditAnImportedSummaryWithoutFinancialAccessAndPreservesOmittedAmounts()
    {
        var repository = global::Upton.Pdm.Domain.Tests.BusinessTestRepository.Create(TimeProvider.System);
        var project = await CreateCompanyProjectAsync(repository);
        await PermissionTestUsers.Ensure(repository, ("admin", UserRole.Administrator));
        var store = new InMemoryProjectBudgetRepository();
        await store.SaveAsync(new(project.Id, [new("Standard", 100m, 50m)], ManualActualAmounts: true), 0, default);
        var service = new ProjectBudgetService(repository, store, new InMemoryU9ProcurementRepository(), TimeProvider.System, new InMemoryMaterialRepository(TimeProvider.System));
        var view = await service.GetAsync(project.Id, "admin", UserRole.Administrator, default);
        Assert.True(view.CanEditMaterialBudgetAmount);
        Assert.True(view.CanEditMaterialActualAmount);
        Assert.True(view.CanEditLaborBudgetAmount);
        Assert.True(view.CanEditLaborActualAmount);
        Assert.False(view.CanViewBudget);
        Assert.False(view.CanViewActual);
        Assert.Null(view.Rows.Single(row => row.Input.Category == "Equipment").Input.BudgetAmount);
        Assert.Null(view.Rows.Single(row => row.Input.Category == "MechanicalDesign").Input.ActualAmount);

        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var increase = JsonSerializer.Deserialize<SaveProjectBudgetCommand>(
            """{"expectedRowVersion":1,"lines":[{"category":"Standard","budgetAmount":200}]}""", options)!;
        var updated = await service.SaveAsync(project.Id, increase, "admin", UserRole.Administrator, default);
        Assert.Equal(200m, updated.Rows.Single(row => row.Input.Category == "Standard").Input.BudgetAmount);
        Assert.Equal(50m, updated.Rows.Single(row => row.Input.Category == "Standard").Input.ActualAmount);
        await Assert.ThrowsAsync<PdmConflictException>(() => service.SaveAsync(project.Id, increase, "admin", UserRole.Administrator, default));
        var clear = JsonSerializer.Deserialize<SaveProjectBudgetCommand>(
            """{"expectedRowVersion":2,"lines":[{"category":"Standard","actualAmount":null}]}""", options)!;
        updated = await service.SaveAsync(project.Id, clear, "admin", UserRole.Administrator, default);
        Assert.Equal(200m, updated.Rows.Single(row => row.Input.Category == "Standard").Input.BudgetAmount);
        Assert.Null(updated.Rows.Single(row => row.Input.Category == "Standard").Input.ActualAmount);
    }

    [Fact]
    public async Task SalesAssistantCanReadSettlementButCannotChangeSettlementBonusOrBudget()
    {
        var repository = global::Upton.Pdm.Domain.Tests.BusinessTestRepository.Create(TimeProvider.System);
        var project = await CreateCompanyProjectAsync(repository);
        await FinancialTestActors.ConfigureAsync(repository, project.Id, ("planner", UserRole.PlanningManager), ("manager", UserRole.BusinessUnitManager), ("admin", UserRole.Administrator), ("viewer", UserRole.Engineer), ("unknown-engineer", UserRole.Engineer));
        await repository.CreateUserAsync(new UserAccount(Guid.NewGuid(), "sales", "销售助理", "unused", UserRole.ProductionViewer, true, RoleCode: "SalesAssistant"), default);
        var store = new InMemoryProjectBudgetRepository();
        var service = new ProjectBudgetService(repository, store, new InMemoryU9ProcurementRepository(), TimeProvider.System, new InMemoryMaterialRepository(TimeProvider.System));
        TenantContext.Set(new(Guid.NewGuid(), project.OrganizationId!.Value, project.OrganizationId.Value, "sales", "SalesAssistant", false, new HashSet<string>()));
        try
        {
            await store.SaveAsync(new(project.Id, [], SettlementLines: [new("设备款", "台", 2, 1000)]), 0, default);
            var saved = await service.GetAsync(project.Id, "sales", UserRole.ProductionViewer, default);
            Assert.Equal(2000m, saved.SettlementAmount);
            Assert.False(saved.CanEditSettlement);
            await Assert.ThrowsAsync<PdmRuleException>(() => service.SaveSettlementAsync(project.Id, new([], saved.RowVersion), "sales", UserRole.ProductionViewer, default));
            Assert.False(saved.CanEditBudget);
            Assert.False(saved.CanEditActual);
            Assert.False(saved.CanEditBonus);
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.SaveBonusRateAsync(project.Id, new(.01m, saved.RowVersion), "sales", UserRole.ProductionViewer, default));
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.SaveAsync(project.Id, new(saved.Rows.Select(x => x.Input).ToArray(), saved.RowVersion), "sales", UserRole.ProductionViewer, default));
        }
        finally { TenantContext.Clear(); }
    }
    [Fact]
    public void OrdersAreNotAddedTwiceAndMissingCostsStayUnknown()
    {
        var row = ProjectBudgetService.Calculate(new("Standard", 1000, 400, 100), 600);
        Assert.Equal(700, row.EstimatedAmount);
        Assert.Equal(-300, row.Variance);
        Assert.Null(ProjectBudgetService.Calculate(new("Standard", 1000)).EstimatedAmount);
        Assert.Equal("Incomplete", ProjectBudgetService.Calculate(new("Standard", 1000, 400, 0), null, true).Alert);
        Assert.Equal("Overrun", ProjectBudgetService.Calculate(new("Standard", 1000, 1100, null)).Alert);
    }

    [Fact]
    public void LaborUsesManualActualAmountAndForecastsRemainingHours()
    {
        var row = ProjectBudgetService.Calculate(new("SiteElectrical", BudgetAmount: 1000, PlannedHours: 10, HourlyRate: 500,
            ActualAmount: 600, ActualHours: 99, ActualHourlyRate: 100, RemainingHours: 3));
        Assert.Equal(1000, row.BudgetAmount);
        Assert.Equal(600, row.ActualAmount);
        Assert.Equal(900, row.EstimatedAmount);
        Assert.Equal("Warning", row.Alert);
    }

    [Fact]
    public async Task LegacyLaborBudgetKeepsItsAmountAndCanBeClearedAfterConversion()
    {
        var (service, store, projectId) = await Setup();
        var lines = ProjectBudgetCategories.All.Select(category => new ProjectBudgetLine(category)).ToArray();
        lines = lines.Select(line => line.Category == "MechanicalDesign"
            ? line with { PlannedHours = 10, HourlyRate = 100, ActualHours = 2, ActualHourlyRate = 200, RemainingHours = 1 }
            : line).ToArray();
        await store.SaveAsync(new(projectId, lines), 0, default);
        var view = await service.GetAsync(projectId, "planner", UserRole.PlanningManager, default);
        var labor = view.Rows.Single(row => row.Input.Category == "MechanicalDesign");
        Assert.Equal(1000, labor.Input.BudgetAmount);
        Assert.Null(labor.Input.PlannedHours);
        Assert.Equal(600, labor.EstimatedAmount);
        var input = view.Rows.Select(row => row.Input.Category == "MechanicalDesign"
            ? row.Input with { BudgetAmount = null } : row.Input).ToArray();
        var saved = await service.SaveAsync(projectId, new(input, 1), "planner", UserRole.PlanningManager, default);
        Assert.Null(saved.Rows.Single(row => row.Input.Category == "MechanicalDesign").BudgetAmount);
    }

    [Fact]
    public async Task ReserveIsRemovedFromResponseAndEveryTotalWithoutReservePermission()
    {
        var (service, store, projectId) = await Setup();
        var lines = ProjectBudgetCategories.All.Select(category => new ProjectBudgetLine(category, 100, 20, 0,
            PlannedHours: 1, HourlyRate: 100, ActualHours: 1, ActualHourlyRate: 20, RemainingHours: 0)).ToArray();
        await store.SaveAsync(new(projectId, lines), 0, default);
        var planning = await service.GetAsync(projectId, "planner", UserRole.PlanningManager, default);
        var other = await service.GetAsync(projectId, "manager", UserRole.BusinessUnitManager, default);
        Assert.True(planning.CanViewReserve);
        Assert.False(other.CanViewReserve);
        Assert.DoesNotContain(other.Rows, row => row.Input.Category == ProjectBudgetCategories.Reserve);
        Assert.Equal(1100, planning.BudgetAmount);
        Assert.Equal(1000, other.BudgetAmount);
        Assert.Equal(220, planning.ActualAmount);
        Assert.Equal(200, other.ActualAmount);
        Assert.Equal(220, planning.EstimatedAmount);
        Assert.Equal(200, other.EstimatedAmount);
    }

    [Fact]
    public async Task HiddenReserveCannotBeSubmittedAndIsPreservedOnOtherEdits()
    {
        var repository = global::Upton.Pdm.Domain.Tests.BusinessTestRepository.Create(TimeProvider.System);
        var projectId = Assert.Single(await repository.ListProjectsAsync(default)).Id;
        await FinancialTestActors.ConfigureAsync(repository, projectId, ("engineer", UserRole.Engineer));
        await repository.SetRolePermissionsAsync("Engineer", [PermissionCodes.ProjectBudgetView, PermissionCodes.ProjectBudgetEdit], default);
        await PermissionTestUsers.Grant(repository, "Engineer", AuthorizationActions.FinancialBudgetRead, AuthorizationActions.FinancialBudgetMaintain);
        var store = new InMemoryProjectBudgetRepository();
        var service = new ProjectBudgetService(repository, store, new InMemoryU9ProcurementRepository(), TimeProvider.System, new InMemoryMaterialRepository(TimeProvider.System));
        var lines = ProjectBudgetCategories.All.Select(category => new ProjectBudgetLine(category, 100, 0, 0)).ToArray();
        await store.SaveAsync(new(projectId, lines), 0, default);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.SaveAsync(projectId, new(lines, 1), "engineer", UserRole.Engineer, default));
        var visible = lines.Where(line => line.Category != ProjectBudgetCategories.Reserve)
            .Select(line => line with { BudgetAmount = 200, ActualAmount = null, RemainingAmount = null }).ToArray();
        await service.SaveAsync(projectId, new(visible, 1), "engineer", UserRole.Engineer, default);
        var stored = await store.FindAsync(projectId, default);
        Assert.Equal(100, stored!.Lines.Single(line => line.Category == ProjectBudgetCategories.Reserve).BudgetAmount);
        await Assert.ThrowsAsync<PdmConflictException>(() => service.SaveAsync(projectId, new(visible, 1), "engineer", UserRole.Engineer, default));
    }

    [Fact]
    public async Task EquipmentOrdersAreCountedOnlyOnceAndCanceledOrdersAreExcluded()
    {
        var repository = global::Upton.Pdm.Domain.Tests.BusinessTestRepository.Create(TimeProvider.System);
        var project = Assert.Single(await repository.ListProjectsAsync(default));
        await FinancialTestActors.ConfigureAsync(repository, project.Id, ("planner", UserRole.PlanningManager), ("manager", UserRole.BusinessUnitManager), ("admin", UserRole.Administrator), ("viewer", UserRole.Engineer), ("unknown-engineer", UserRole.Engineer));
        var store = new InMemoryProjectBudgetRepository();
        var procurement = new InMemoryU9ProcurementRepository();
        var order = new U9ProcurementSourceRow("ORG", "PO", "line1", null, "PO001", 1, 2, false, null,
            "DEVICE", "外购设备", null, null, project.Code, project.Name, null, 0, 0, 1, 0, null, null, null)
            { OrderNetAmount = 600 };
        await procurement.ReplaceSnapshotAsync(Guid.NewGuid(), [order, order, order with { LineId = "line2", IsCanceled = true, OrderNetAmount = 999 }], TimeProvider.System.GetUtcNow(), default);
        await store.SaveAsync(new(project.Id, [new("Equipment", 1000, 100, 50), new("Standard", 2000, 0, 0)],
            OrderCategories: new Dictionary<string, string> { ["ORG:line1"] = "Equipment" }), 0, default);
        var service = new ProjectBudgetService(repository, store, procurement, TimeProvider.System, new InMemoryMaterialRepository(TimeProvider.System));
        var view = await service.GetAsync(project.Id, "admin", UserRole.Administrator, default);
        Assert.Single(view.Orders);
        Assert.Equal(600, view.Rows.Single(row => row.Input.Category == "Equipment").OrderAmount);
        Assert.Equal(650, view.Rows.Single(row => row.Input.Category == "Equipment").EstimatedAmount);
        Assert.Null(view.Rows.Single(row => row.Input.Category == "Standard").OrderAmount);
    }

    [Fact]
    public async Task ViewerAndCrossCompanyRequestsCannotWriteOrRead()
    {
        var repository = global::Upton.Pdm.Domain.Tests.BusinessTestRepository.Create(TimeProvider.System);
        var project = Assert.Single(await repository.ListProjectsAsync(default));
        await FinancialTestActors.ConfigureAsync(repository, project.Id, ("planner", UserRole.PlanningManager), ("manager", UserRole.BusinessUnitManager), ("admin", UserRole.Administrator), ("viewer", UserRole.Engineer), ("unknown-engineer", UserRole.Engineer));
        var service = new ProjectBudgetService(repository, new InMemoryProjectBudgetRepository(), new InMemoryU9ProcurementRepository(), TimeProvider.System, new InMemoryMaterialRepository(TimeProvider.System));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.GetAsync(project.Id, "engineer", UserRole.Engineer, default));
        await repository.SetRolePermissionsAsync("Engineer", [PermissionCodes.ProjectView, PermissionCodes.ProjectBudgetView], default);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.SaveAsync(project.Id, new([], 0), "unknown-engineer", UserRole.Engineer, default));
        var organization = (await repository.GetOrganizationDirectoryAsync(default)).Organizations.First();
        var customer = (await repository.ListCustomersAsync(false, default)).First();
        var scoped = await repository.CreateNumberedProjectAsync(new(organization.Id, "P", 1, customer.Id, "公司项目", null,
            new DateOnly(2026, 10, 1), 1, "planner", @"D:\Vault", @"D:\Release"), default);
        TenantContext.Set(new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "planner", "PlanningManager", false, new HashSet<string>()));
        try { await Assert.ThrowsAsync<PdmNotFoundException>(() => service.GetAsync(scoped.Id, "planner", UserRole.PlanningManager, default)); }
        finally { TenantContext.Clear(); }
    }

    [Fact]
    public async Task ActualCostsRequireSeparatePermissionAndRemainIndependentOfHours()
    {
        var repository = global::Upton.Pdm.Domain.Tests.BusinessTestRepository.Create(TimeProvider.System);
        var project = Assert.Single(await repository.ListProjectsAsync(default));
        await FinancialTestActors.ConfigureAsync(repository, project.Id, ("planner", UserRole.PlanningManager), ("manager", UserRole.BusinessUnitManager), ("admin", UserRole.Administrator), ("viewer", UserRole.Engineer), ("unknown-engineer", UserRole.Engineer));
        var store = new InMemoryProjectBudgetRepository();
        var service = new ProjectBudgetService(repository, store, new InMemoryU9ProcurementRepository(), TimeProvider.System, new InMemoryMaterialRepository(TimeProvider.System));
        await repository.SetRolePermissionsAsync("Engineer", [PermissionCodes.ProjectView, PermissionCodes.ProjectContentView, PermissionCodes.ProjectBudgetView, PermissionCodes.ProjectBudgetActualEdit,
            AuthorizationActions.FinancialActualRead, AuthorizationActions.FinancialActualMaintain, ProjectCenterPermissions.Write], default);
        var view = await service.GetAsync(project.Id, "unknown-engineer", UserRole.Engineer, default);
        Assert.True(view.CanEditActual);
        Assert.False(view.CanEditBudget);
        var lines = view.Rows.Select(row => row.Input.Category == "MechanicalDesign" ? row.Input with { ActualAmount = 1234, ActualHours = 7 } : row.Input).ToArray();
        var saved = await service.SaveAsync(project.Id, new(lines, 0), "unknown-engineer", UserRole.Engineer, default);
        Assert.Equal(1234, saved.Rows.Single(row => row.Input.Category == "MechanicalDesign").ActualAmount);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.SaveAsync(project.Id, new(lines.Select(line => line with { BudgetAmount = 500 }).ToArray(), 1), "unknown-engineer", UserRole.Engineer, default));
        var planning = await service.GetAsync(project.Id, "planner", UserRole.PlanningManager, default);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.SaveAsync(project.Id, new(planning.Rows.Select(row => row.Input with { ActualAmount = 999 }).ToArray(), 1), "planner", UserRole.PlanningManager, default));
        var cleared = await service.SaveAsync(project.Id, new(saved.Rows.Select(row => row.Input with { ActualAmount = null }).ToArray(), 1), "unknown-engineer", UserRole.Engineer, default);
        Assert.Null(cleared.Rows.Single(row => row.Input.Category == "MechanicalDesign").ActualAmount);
    }

    [Fact]
    public async Task FinancialReadersCanAppendNotesWithoutEditingAmountsAndHistorySurvivesBudgetSave()
    {
        var repository = global::Upton.Pdm.Domain.Tests.BusinessTestRepository.Create(TimeProvider.System);
        var project = Assert.Single(await repository.ListProjectsAsync(default));
        await FinancialTestActors.ConfigureAsync(repository, project.Id, ("planner", UserRole.PlanningManager), ("manager", UserRole.BusinessUnitManager), ("admin", UserRole.Administrator), ("viewer", UserRole.Engineer), ("unknown-engineer", UserRole.Engineer));
        await repository.SetRolePermissionsAsync("Engineer", [PermissionCodes.ProjectView, PermissionCodes.ProjectContentView, PermissionCodes.ProjectBudgetView,
            ProjectCenterPermissions.Tab("budget"), ProjectCenterPermissions.Write], default);
        await PermissionTestUsers.Grant(repository, "Engineer", AuthorizationActions.FinancialBudgetRead, AuthorizationActions.FinancialActualRead);
        var store = new InMemoryProjectBudgetRepository();
        var service = new ProjectBudgetService(repository, store, new InMemoryU9ProcurementRepository(), TimeProvider.System, new InMemoryMaterialRepository(TimeProvider.System));
        var lines = ProjectBudgetCategories.All.Select(category => new ProjectBudgetLine(category, BudgetAmount: 100, Note: category == "Standard" ? "历史内容" : null)).ToArray();
        await store.SaveAsync(new(project.Id, lines, UpdatedBy: "planner", UpdatedAt: TimeProvider.System.GetUtcNow()), 0, default);
        var first = await service.AddNoteAsync(project.Id, new("Standard", " 第一条 ", 1), "viewer", UserRole.Engineer, default);
        Assert.False(first.CanEdit);
        Assert.Equal("第一条", first.Notes!.Last().Content);
        Assert.Equal("viewer", first.Notes!.Last().CreatedBy);
        Assert.NotNull(first.Notes!.Last().CreatedAt);
        Assert.Equal(100, first.Rows.Single(row => row.Input.Category == "Standard").BudgetAmount);
        var second = await service.AddNoteAsync(project.Id, new("Standard", "第二条", 2), "planner", UserRole.PlanningManager, default);
        Assert.Equal(new[] { "历史内容", "第一条", "第二条" }, second.Notes!.Select(note => note.Content));
        await Assert.ThrowsAsync<PdmConflictException>(() => service.AddNoteAsync(project.Id, new("Standard", "过期请求", 2), "viewer", UserRole.Engineer, default));
        var planning = await service.GetAsync(project.Id, "planner", UserRole.PlanningManager, default);
        var saved = await service.SaveAsync(project.Id, new(planning.Rows.Select(row => row.Input with { BudgetAmount = 200 }).ToArray(), 3), "planner", UserRole.PlanningManager, default);
        Assert.Equal(3, saved.Notes!.Count);
        Assert.Equal("历史内容", saved.Notes[0].Content);
        Assert.Equal(200, saved.Rows.Single(row => row.Input.Category == "Standard").BudgetAmount);
    }

    [Fact]
    public async Task NotesRequireBudgetReadAccessAndRespectReserveVisibility()
    {
        var (service, _, projectId) = await Setup();
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.AddNoteAsync(projectId, new("Standard", "备注", 0), "engineer", UserRole.Engineer, default));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.AddNoteAsync(projectId, new("RiskReserve", "备注", 0), "manager", UserRole.BusinessUnitManager, default));
        await Assert.ThrowsAsync<PdmRuleException>(() => service.AddNoteAsync(projectId, new("Standard", "  ", 0), "planner", UserRole.PlanningManager, default));
        await Assert.ThrowsAsync<PdmRuleException>(() => service.AddNoteAsync(projectId, new("Invalid", "备注", 0), "planner", UserRole.PlanningManager, default));
        await Assert.ThrowsAsync<PdmRuleException>(() => service.AddNoteAsync(projectId, new("Standard", new string('字', 501), 0), "planner", UserRole.PlanningManager, default));
        await service.AddNoteAsync(projectId, new("RiskReserve", "保密备注", 0), "planner", UserRole.PlanningManager, default);
        var manager = await service.GetAsync(projectId, "manager", UserRole.BusinessUnitManager, default);
        Assert.Empty(manager.Notes!);
    }

    [Theory]
    [InlineData(10000, 0)]
    [InlineData(199999.99, 0)]
    [InlineData(200000, 1000)]
    [InlineData(200001, 1000.01)]
    public async Task BonusRequiresSettlementOfAtLeastTwoHundredThousand(decimal amount, decimal expected)
    {
        var (service, store, projectId) = await Setup();
        await store.SaveAsync(new(projectId, [], SettlementLines: [new("结算", "项", 1, amount)]), 0, default);
        var saved = await service.GetAsync(projectId, "planner", UserRole.PlanningManager, default);
        Assert.Equal(expected, saved.BonusAmount);
    }

    [Theory]
    [InlineData("PlanningManager", true)]
    [InlineData("SalesAssistant", true)]
    [InlineData("BusinessUnitManager", true)]
    [InlineData("Finance", true)]
    [InlineData("Administrator", true)]
    [InlineData("Engineer", true)]
    public async Task ConfiguredSettlementViewDoesNotDependOnTenantRoleName(string roleCode, bool allowed)
    {
        var (service, store, projectId) = await Setup();
        await store.SaveAsync(new(projectId, [], SettlementLines: [new("结算", "项", 1, 10000)]), 0, default);
        var company = Guid.Parse("70000000-0000-0000-0000-000000000001");
        TenantContext.Set(new(Guid.NewGuid(), company, company, "admin", roleCode, false, new HashSet<string>()));
        try
        {
            var view = await service.GetAsync(projectId, "admin", UserRole.Administrator, default);
            Assert.Equal(allowed, view.CanViewSettlement);
            Assert.Equal(allowed ? 10000m : (decimal?)null, view.SettlementAmount);
            Assert.Equal(allowed ? 1 : 0, view.SettlementLines!.Count);
            Assert.Equal(0m, view.BonusAmount);
        }
        finally { TenantContext.Clear(); }
    }

    [Fact]
    public async Task SettlementTotalsAndBonusRatesPersistIndependentlyOfBudgetEdits()
    {
        var (service, store, projectId) = await Setup();
        var initial = await service.GetAsync(projectId, "planner", UserRole.PlanningManager, default);
        Assert.Equal(.005m, initial.BonusRate);
        Assert.Null(initial.SettlementAmount);
        Assert.False(initial.CanEditSettlement);
        Assert.True(initial.CanEditBonus);
        await store.SaveAsync(new(projectId, ProjectBudgetCategories.All.Select(category => new ProjectBudgetLine(category)).ToArray(),
            SettlementLines: [new("装配线", "套", 1, 1620000), new("追加工作", "项", 2, 1000)]), 0, default);
        var saved = await service.GetAsync(projectId, "planner", UserRole.PlanningManager, default);
        Assert.Equal(1622000, saved.SettlementAmount);
        Assert.Equal(8110, saved.BonusAmount);
        Assert.Equal(2, saved.SettlementLines!.Count);
        var manager = await service.GetAsync(projectId, "manager", UserRole.BusinessUnitManager, default);
        Assert.Equal(saved.SettlementAmount, manager.SettlementAmount);
        Assert.Equal(saved.SettlementLines, manager.SettlementLines);
        Assert.Equal(saved.BonusAmount, manager.BonusAmount);
        Assert.Null(manager.BonusRate);
        Assert.False(manager.CanEditSettlement);
        Assert.False(manager.CanEditBonus);
        var admin = await service.GetAsync(projectId, "admin", UserRole.Administrator, default);
        Assert.Equal(.005m, admin.BonusRate);
        Assert.Equal(saved.BonusAmount, admin.BonusAmount);
        Assert.True(admin.CanViewSettlement);
        Assert.Equal(saved.SettlementAmount, admin.SettlementAmount);
        Assert.Equal(saved.SettlementLines, admin.SettlementLines);
        var bonus = await service.SaveBonusRateAsync(projectId, new(.01m, 1), "planner", UserRole.PlanningManager, default);
        Assert.Equal(16220, bonus.BonusAmount);
        await Assert.ThrowsAsync<PdmRuleException>(() => service.SaveSettlementAsync(projectId, new([], 1), "planner", UserRole.PlanningManager, default));
        await Assert.ThrowsAsync<PdmRuleException>(() => service.SaveBonusRateAsync(projectId, new(.010001m, 2), "planner", UserRole.PlanningManager, default));
        await Assert.ThrowsAsync<PdmRuleException>(() => service.SaveBonusRateAsync(projectId, new(-.001m, 2), "planner", UserRole.PlanningManager, default));
        await service.SaveAsync(projectId, new(bonus.Rows.Select(row => row.Input with { BudgetAmount = 1000 }).ToArray(), 2), "planner", UserRole.PlanningManager, default);
        var loaded = await store.FindAsync(projectId, default);
        Assert.Equal(2, loaded!.SettlementLines!.Count);
        Assert.Equal(.01m, loaded.BonusRate);
        await Assert.ThrowsAsync<PdmRuleException>(() => service.SaveSettlementAsync(projectId, new([], 3), "planner", UserRole.PlanningManager, default));
        var unchanged = await service.GetAsync(projectId, "planner", UserRole.PlanningManager, default);
        Assert.Equal(1622000m, unchanged.SettlementAmount);
        Assert.Equal(16220m, unchanged.BonusAmount);
    }

    [Fact]
    public async Task HistoricalSettlementIsReadOnlyForSalesAssistantAndAdministratorCanChangeBonusRate()
    {
        var repository = global::Upton.Pdm.Domain.Tests.BusinessTestRepository.Create(TimeProvider.System);
        var projectId = Assert.Single(await repository.ListProjectsAsync(default)).Id;
        await FinancialTestActors.ConfigureAsync(repository, projectId, ("engineer", UserRole.Engineer));
        await repository.CreateUserAsync(new(Guid.NewGuid(), "sales", "销售助理", "unused", UserRole.ProductionViewer, true, RoleCode: "SalesAssistant"), default);
        var store = new InMemoryProjectBudgetRepository();
        await store.SaveAsync(new(projectId, [], SettlementLines: [new("销售结算", "套", 2, 1000)]), 0, default);
        var service = new ProjectBudgetService(repository, store, new InMemoryU9ProcurementRepository(), TimeProvider.System, new InMemoryMaterialRepository(TimeProvider.System));
        var saved = await service.GetAsync(projectId, "sales", UserRole.ProductionViewer, default);
        Assert.False(saved.CanEditSettlement);
        Assert.False(saved.CanEditBonus);
        Assert.Equal(2000, saved.SettlementAmount);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.SaveBonusRateAsync(projectId, new(.01m, 1), "sales", UserRole.ProductionViewer, default));
        await PermissionTestUsers.Ensure(repository, ("admin", UserRole.Administrator));
        await Assert.ThrowsAsync<PdmRuleException>(() => service.SaveSettlementAsync(projectId, new([], 1), "admin", UserRole.Administrator, default));
        var admin = await service.SaveBonusRateAsync(projectId, new(.01m, 1), "admin", UserRole.Administrator, default);
        Assert.True(admin.CanEditBonus);
    }

    private static async Task<(ProjectBudgetService, InMemoryProjectBudgetRepository, Guid)> Setup()
    {
        var repository = global::Upton.Pdm.Domain.Tests.BusinessTestRepository.Create(TimeProvider.System);
        var project = await CreateCompanyProjectAsync(repository);
        await FinancialTestActors.ConfigureAsync(repository, project.Id, ("planner", UserRole.PlanningManager), ("manager", UserRole.BusinessUnitManager), ("admin", UserRole.Administrator), ("viewer", UserRole.Engineer), ("unknown-engineer", UserRole.Engineer));
        var store = new InMemoryProjectBudgetRepository();
        return (new(repository, store, new InMemoryU9ProcurementRepository(), TimeProvider.System, new InMemoryMaterialRepository(TimeProvider.System)), store, project.Id);
    }

    private static Task<Project> CreateCompanyProjectAsync(InMemoryPdmRepository repository) =>
        repository.CreateNumberedProjectAsync(new(Guid.Parse("70000000-0000-0000-0000-000000000001"), "C", 2,
            Guid.Parse("c0046500-0000-0000-0000-000000000001"), "财务回归项目", null, new(2026, 11, 11), 1,
            "admin", "D:/test", "D:/release"), default);
}
