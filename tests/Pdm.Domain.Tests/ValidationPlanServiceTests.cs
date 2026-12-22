using System.IO.Compression;
using System.Xml.Linq;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;
using Upton.Pdm.Infrastructure;

namespace Pdm.Domain.Tests;

public sealed class ValidationPlanServiceTests
{
    [Fact]
    public async Task PlanSummaries_ReadStoredStateWithoutArchivingAndRespectProjectAccess()
    {
        var archive = new RecordingValidationPlanFileArchive();
        var (service, plans, repository, _, project) = await CreateFixtureAsync(archive);
        var draft = await service.SavePlanAsync(project.Id,
            new("验证负责人", null, [new(null, "摘要测试项目", "内部评审", null, null, null, null, null, 1)]),
            "developer", UserRole.Administrator, default);
        var missing = Guid.NewGuid();
        var effective = await MakeEffectiveAsync(plans, draft);
        var result = await service.ListPlanSummariesAsync([project.Id, missing, project.Id], "developer", default);
        var summary = Assert.Single(result.Plans);
        Assert.Equal(effective.Id, summary.Id);
        Assert.Equal(ProjectValidationPlanState.Effective, summary.State);
        Assert.Equal(effective.RowVersion, summary.RowVersion);
        Assert.Equal(1, summary.ItemCount);
        Assert.Empty(summary.ApprovalTasks);
        Assert.Empty(archive.Workbooks);
        Assert.Equal([missing], result.DeniedProjectIds);
        Assert.Empty((await service.ListPlanSummariesAsync([project.Id], "未知用户", default)).Plans);

        await repository.CreateUserAsync(new(Guid.NewGuid(), "summary-reader", "摘要测试访问者", "unused",
            UserRole.Engineer, true, RoleCode: "summary-role"), default);
        var current = await repository.GetAuthorizationSettingsAsync(default);
        var template = new AuthorizationTemplate("summary-role", "摘要查询测试", "", [
            new(PermissionCodes.ProjectView, ["company"]),
            new(PermissionCodes.ProjectContentView, ["company"])
        ]) { RoleCode = "summary-role" };
        var withGrant = await repository.SaveAuthorizationSettingsAsync(current with { Templates = [.. current.Templates, template] }, current.Revision, default);
        Assert.Single((await service.ListPlanSummariesAsync([project.Id], "summary-reader", default)).Plans);
        try
        {
            var otherCompany = Guid.NewGuid();
            TenantContext.Set(new(Guid.NewGuid(), otherCompany, otherCompany, "summary-reader", "summary-role", false,
                new HashSet<string> { PermissionCodes.ProjectView, PermissionCodes.ProjectContentView }));
            Assert.Equal([project.Id], (await service.ListPlanSummariesAsync([project.Id], "summary-reader", default)).DeniedProjectIds);
        }
        finally { TenantContext.Clear(); }
        await repository.SaveAuthorizationSettingsAsync(withGrant with
            { Templates = withGrant.Templates.Where(item => item.Key != template.Key).ToArray() }, withGrant.Revision, default);
        Assert.Equal([project.Id], (await service.ListPlanSummariesAsync([project.Id], "summary-reader", default)).DeniedProjectIds);
    }

    [Fact]
    public async Task ReadPlan_ReturnsSavedPlanWhenArchiveFailsAndPreservesClientCancellation()
    {
        var archive = new RecordingValidationPlanFileArchive { WorkbookError = new IOException("测试归档位置暂时不可用") };
        var (service, plans, _, _, project) = await CreateFixtureAsync(archive);
        var draft = await service.SavePlanAsync(project.Id,
            new("验证负责人", null, [new(null, "保留已保存验证内容", "内部评审", null, null, null, null, null, 1)]),
            "developer", UserRole.Administrator, default);
        var effective = await MakeEffectiveAsync(plans, draft);
        var snapshot = await service.GetStoredPlanSnapshotAsync(project.Id, "developer", UserRole.Administrator, default);
        Assert.Equal(effective, snapshot);
        Assert.Empty(archive.Workbooks);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.GetStoredPlanSnapshotAsync(project.Id,
            "未知用户", UserRole.ProductionViewer, default));
        var warnings = new List<Exception>();
        var plan = (await service.GetPlanAsync(project.Id, "developer", UserRole.Administrator, default, reportWarning: warnings.Add))!;
        Assert.True(plan.ArchivePending);
        Assert.False(plan.BomSyncPending);
        Assert.Same(archive.WorkbookError, Assert.Single(warnings));
        Assert.Equal(effective.Items, plan.Items);
        Assert.Equal(effective.RowVersion, plan.RowVersion);
        archive.WorkbookError = null;
        Assert.False((await service.GetPlanAsync(project.Id, "developer", UserRole.Administrator, default))!.ArchivePending);
        Assert.Single(archive.Workbooks);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.GetPlanAsync(project.Id, "developer", UserRole.Administrator,
            new CancellationToken(canceled: true), reportWarning: warnings.Add));
    }

    [Theory]
    [InlineData("QualityManager", "质量经理")]
    [InlineData("QualityInspector", "质检员")]
    public async Task QualityRoles_ManageAllQualityKindsWithinReadableProjects(string roleCode, string name)
    {
        var definition = Assert.Single(RolePermissionCatalog.Roles, x => x.RoleCode == roleCode);
        Assert.Equal(name, definition.Name);
        Assert.Equal(UserRole.ProductionViewer, definition.BaseRole);
        var permissions = RolePermissionCatalog.InitialPermissions(roleCode, definition.BaseRole);
        Assert.Contains(PermissionCodes.ValidationPlanEdit, permissions);
        Assert.DoesNotContain(PermissionCodes.RoleSettingsEdit, permissions);
        Assert.DoesNotContain(PermissionCodes.DocumentEdit, permissions);
        var (_, _, repository, _, project) = await CreateFixtureAsync();
        await repository.CreateUserAsync(new UserAccount(Guid.NewGuid(), "quality-role", name, "unused", definition.BaseRole, true, RoleCode: roleCode), default);
        foreach (var kind in new[] { "quality", "incoming", "assembly", "preAcceptance", "finalAcceptance" })
        {
            Assert.True(await QualityUploadPolicy.CanAsync(repository, project.Id, kind, "quality-role", definition.BaseRole, default));
            Assert.False(await QualityUploadPolicy.CanAsync(repository, Guid.NewGuid(), kind, "quality-role", definition.BaseRole, default));
        }
    }
    [Fact]
    public async Task EmergencyApproval_UsesTaskPolicyAndKeepsFollowingNodePending()
    {
        var (service, plans, repository, _, project) = await CreateFixtureAsync();
        await PermissionTestUsers.Ensure(repository, ("admin", UserRole.Administrator));
        var draft = await service.SavePlanAsync(project.Id,
            new("管理员", new DateOnly(2026, 10, 15), [new(null, "测试紧急审核", "内部评审", null, null, null, null, null, 1)]),
            "admin", UserRole.Administrator, default);
        var first = new ValidationPlanApprovalTask(Guid.NewGuid(), draft.Id, 1, ApprovalStage.MainDesigner, "审核", "engineer", null, null, null, DateTimeOffset.UtcNow, null) { EmergencyRoleCodes = ["Administrator"] };
        var last = first with { Id = Guid.NewGuid(), StepOrder = 2, StepName = "批准", EmergencyRoleCodes = [] };
        await plans.SubmitAsync(draft.Id, draft.RowVersion, "validation-plan", 1, [first, last], "admin", DateTimeOffset.UtcNow, default);
        Assert.True(await service.CanEmergencyDecideAsync(first.Id, "admin", UserRole.Administrator, default));
        Assert.False(await service.CanEmergencyDecideAsync(last.Id, "admin", UserRole.Administrator, default));
        await Assert.ThrowsAsync<PdmRuleException>(() => service.EmergencyDecideAsync(first.Id, ApprovalDecision.Approved, "", "admin", UserRole.Administrator, default));
        var result = await service.EmergencyDecideAsync(first.Id, ApprovalDecision.Approved, "审批人出差", "admin", UserRole.Administrator, default);
        Assert.Equal(ProjectValidationPlanState.PendingApproval, result.State);
        Assert.Equal("admin", result.ApprovalTasks[0].DecisionBy);
        Assert.Contains("审批人出差", result.ApprovalTasks[0].DecisionComment);
        Assert.Null(result.ApprovalTasks[1].Decision);
        Assert.False(await service.CanEmergencyDecideAsync(last.Id, "admin", UserRole.Administrator, default));
    }

    [Fact]
    public async Task ConfigurableWorkflow_PreservesSourcesAndCreatesAFrozenOrderedApprovalChain()
    {
        var (service, plans, repository, storage, project) = await CreateFixtureAsync();
        foreach (var name in new[] { "admin", "reviewer", "manager", "final" })
            if (await repository.FindUserAsync(name, default) is null)
                await repository.CreateUserAsync(new UserAccount(Guid.NewGuid(), name, name, "unused", UserRole.Engineer, true), default);
        var directory = await repository.GetOrganizationDirectoryAsync(default);
        var company = directory.Organizations.First();
        var unit = await repository.SaveOrganizationUnitAsync(new(null, company.Id, null, "VALID", "验证部门", OrganizationUnitKind.Department, true, 1, true), default);
        await repository.SetOrganizationMembershipsAsync("manager", [unit.Id], unit.Id, default);
        await repository.SetOrganizationUnitManagersAsync(unit.Id, "manager", [], default);
        var workflow = new PdmWorkflowService(repository, storage, new UnusedWorkflowPublisher(), TimeProvider.System);
        var settings = await repository.GetSystemSettingsAsync(default);
        var configured = settings.ApprovalWorkflows.ValidationPlan! with { Steps = [
            new(ApprovalStage.MechanicalEngineer, "编制人自检", ApprovalAssigneeSource.Submitter),
            new(ApprovalStage.HardwareSupervisor, "指定审核员", ApprovalAssigneeSource.FixedUser, "reviewer"),
            new(ApprovalStage.MechanicalSupervisor, "验证部门批准", ApprovalAssigneeSource.FixedUnitManager, FixedUnitId: unit.Id),
            new(ApprovalStage.MainDesigner, "最终复核", ApprovalAssigneeSource.FixedUser, "final")] };
        var savedSettings = await workflow.UpdateSystemSettingsAsync(settings with { ApprovalWorkflows = settings.ApprovalWorkflows with { ValidationPlan = configured } }, "admin", UserRole.Administrator, default);
        var restored = await repository.GetSystemSettingsAsync(default);
        Assert.Equal(configured.Steps, restored.ApprovalWorkflows.ValidationPlan!.Steps);
        Assert.Equal(settings.ApprovalWorkflows.Standard!.Version, restored.ApprovalWorkflows.Standard!.Version);
        Assert.Equal(settings.ApprovalWorkflows.Standard.Steps, restored.ApprovalWorkflows.Standard.Steps);
        Assert.Equivalent(settings.ApprovalWorkflows.Electrical.Steps, restored.ApprovalWorkflows.Electrical.Steps, strict: true);
        var plan = await service.SavePlanAsync(project.Id, new("编制人", new DateOnly(2026, 10, 15),
            [new(null, "检查配置审批", "内部评审", null, null, null, null, null, 1)]), "admin", UserRole.Administrator, default);
        var submitted = await service.SubmitAsync(project.Id, plan.RowVersion, "admin", UserRole.Administrator, default);
        Assert.Equal(new[] { "admin", "reviewer", "manager", "final" }, submitted.ApprovalTasks.Select(task => task.Assignee));
        Assert.Equal(new[] { 1, 2, 3, 4 }, submitted.ApprovalTasks.Select(task => task.StepOrder));
        Assert.Equal(ApprovalDecision.Approved, submitted.ApprovalTasks[0].Decision);
        Assert.Equal(savedSettings.ApprovalWorkflows.ValidationPlan!.Version, submitted.WorkflowVersion);
        var exported = await service.PrepareExportAsync(project.Id, "admin", UserRole.Administrator, default);
        Assert.Equal("reviewer", exported.ReviewPerson);
        Assert.Equal("final", exported.ApprovalPerson);
        await workflow.UpdateSystemSettingsAsync(restored with { ApprovalWorkflows = restored.ApprovalWorkflows with {
            ValidationPlan = configured with { Steps = [configured.Steps[0], configured.Steps[3]] } } }, "admin", UserRole.Administrator, default);
        var pending = (await plans.FindPlanAsync(project.Id, default))!;
        Assert.Equal(4, pending.ApprovalTasks.Count);
        Assert.Equal(submitted.WorkflowVersion, pending.WorkflowVersion);
        foreach (var task in submitted.ApprovalTasks.Skip(1))
            pending = await service.DecideAsync(task.Id, ApprovalDecision.Approved, "同意", task.Assignee, UserRole.Engineer, default);
        Assert.Equal(ProjectValidationPlanState.Effective, pending.State);
    }

    [Fact]
    public async Task ConfigurableWorkflow_RejectsInvalidNodeCountsSelfCheckAndMissingTargets()
    {
        var (_, _, repository, storage, _) = await CreateFixtureAsync();
        var workflow = new PdmWorkflowService(repository, storage, new UnusedWorkflowPublisher(), TimeProvider.System);
        var settings = await repository.GetSystemSettingsAsync(default);
        var template = settings.ApprovalWorkflows.ValidationPlan!;
        var invalid = new[] {
            template with { Steps = [template.Steps[0]] },
            template with { Steps = [template.Steps[0] with { AssigneeSource = ApprovalAssigneeSource.ProjectDesignLead }, template.Steps[1]] },
            template with { Steps = [template.Steps[0], template.Steps[1] with { AssigneeSource = ApprovalAssigneeSource.FixedUser, FixedAssignee = "missing-reviewer" }] },
            template with { Steps = [template.Steps[0], template.Steps[1] with { AssigneeSource = ApprovalAssigneeSource.FixedUnitManager, FixedUnitId = Guid.NewGuid() }] }
        };
        foreach (var value in invalid)
            await Assert.ThrowsAsync<PdmRuleException>(() => workflow.UpdateSystemSettingsAsync(settings with {
                ApprovalWorkflows = settings.ApprovalWorkflows with { ValidationPlan = value } }, "admin", UserRole.Administrator, default));
    }

    private sealed class UnusedWorkflowPublisher : IReleasePackagePublisher
    {
        public Task PrepareAsync(ReleasePackage package, Project project, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task DiscardDraftAsync(ReleasePackage package, Project project, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task ValidateAsync(ReleasePackage package, Project project, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task<ReleasePublication> PublishAsync(ReleasePackage package, Project project, IReadOnlyList<ReleasePreviewSource> sources, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    [Fact]
    public async Task QualityAcceptance_IsIndependentFromValidationPlan()
    {
        var (validation, _, repository, storage, project) = await CreateFixtureAsync();
        var quality = new ValidationPlanService(new InMemoryValidationPlanRepository(), repository, storage,
            new StubRecognitionService(), new RecordingValidationPlanFileArchive(), TimeProvider.System, true);
        await validation.SaveCategoryAsync(null, new("验证模板", 1, true, null), "developer", UserRole.Administrator, default);
        await validation.SavePlanAsync(project.Id, new(null, null, [new(null, "验证内容", null, null, null, null, null, null, 1)]), "developer", UserRole.Administrator, default);
        Assert.Empty((await quality.ListCatalogAsync(true, "developer", UserRole.Administrator, default)).Categories);
        Assert.Null(await quality.GetPlanAsync(project.Id, "developer", UserRole.Administrator, default));
        var acceptance = await quality.SavePlanAsync(project.Id, new(null, null, [new(null, "质量验收内容", null, null, null, null, null, null, 1)]), "developer", UserRole.Administrator, default);
        Assert.Equal("质量验收内容", Assert.Single(acceptance.Items).ValidationContent);
        Assert.Equal("验证内容", Assert.Single((await validation.GetPlanAsync(project.Id, "developer", UserRole.Administrator, default))!.Items).ValidationContent);
    }

    [Fact]
    public async Task InspectionRecords_AllowMissingStationAndMultipleFiles()
    {
        var (_, _, repository, storage, project) = await CreateFixtureAsync();
        var records = new InMemoryQualityInspectionRepository();
        var service = new QualityInspectionService(records, repository, storage, CreateProjectFileStorage());
        Assert.Empty(await service.ListAsync(project.Id, "developer", UserRole.Administrator, default));
        var session = await service.StartAsync(project.Id, "平行度.pdf", 10, new string('A', 64), "developer", UserRole.Administrator, default);
        Assert.Equal("", (await service.CompleteAsync(project.Id, session.Id, "assembly", "", "平行度", null, "developer", UserRole.Administrator, default)).Station);
        await service.CompleteAsync(project.Id, session.Id, "assembly", "导轨站", "平行度", "0.01mm", "developer", UserRole.Administrator, default);
        var second = await service.StartAsync(project.Id, "跳动.pdf", 10, new string('B', 64), "developer", UserRole.Administrator, default);
        await service.CompleteAsync(project.Id, second.Id, "assembly", "导轨站", "跳动", null, "developer", UserRole.Administrator, default);
        var saved = await service.ListAsync(project.Id, "developer", UserRole.Administrator, default);
        Assert.Equal(3, saved.Count);
        Assert.Equal(2, saved.Count(row => row.Station == "导轨站"));
        Assert.Contains(saved, row => row.Remark == "0.01mm");
        Assert.Contains("装配验收", storage.LastCompletedRelativePath);
        Assert.Empty(await records.ListAsync(Guid.NewGuid(), default));
    }

    [Theory]
    [InlineData("ProductionManager", "assembly")]
    [InlineData("ProductionAssistant", "incoming")]
    [InlineData("TechnicalAssistant", "preAcceptance")]
    public async Task QualityDefaultUploaders_AllowResponsibleRoles(string roleCode, string kind)
    {
        var (_, _, repository, _, project) = await CreateFixtureAsync();
        await repository.CreateUserAsync(new UserAccount(Guid.NewGuid(), "responsible", "负责人员", "unused", UserRole.ProductionViewer, true, RoleCode: roleCode), default);
        Assert.True(await QualityUploadPolicy.CanAsync(repository, project.Id, kind, "responsible", UserRole.ProductionViewer, default));
        Assert.False(await QualityUploadPolicy.CanAsync(repository, project.Id, "quality", "responsible", UserRole.ProductionViewer, default));
    }

    [Fact]
    public async Task QualityUpload_RequiresConfiguredPermissionAndProjectAccess()
    {
        var (_, _, repository, _, project) = await CreateFixtureAsync();
        var company = (await repository.GetOrganizationDirectoryAsync(default)).Organizations.First();
        var unit = await repository.SaveOrganizationUnitAsync(new(null, company.Id, null, "QA", "质量部", OrganizationUnitKind.Department, true, 10), default);
        await repository.CreateUserAsync(new UserAccount(Guid.NewGuid(), "quality-user", "质量人员", "unused", UserRole.ProductionViewer, true), default);
        await repository.SetOrganizationMembershipsAsync("quality-user", [unit.Id], unit.Id, default);
        // Reading project content is still required even for a default uploader.
        var readable = await repository.HasProjectContentReadAccessAsync(project.Id, "quality-user", UserRole.ProductionViewer, default);
        Assert.True(readable);
        Assert.False(await QualityUploadPolicy.CanAsync(repository, project.Id, "quality", "quality-user", UserRole.ProductionViewer, default));
        await repository.SetRolePermissionsAsync("ProductionViewer", [PermissionCodes.ProjectContentView, PermissionCodes.QualityInspectionUpload], default);
        Assert.Equal(readable, await QualityUploadPolicy.CanAsync(repository, project.Id, "quality", "quality-user", UserRole.ProductionViewer, default));
        Assert.False(await QualityUploadPolicy.CanAsync(repository, project.Id, "assembly", "quality-user", UserRole.ProductionViewer, default));
        Assert.False(await QualityUploadPolicy.CanAsync(repository, Guid.NewGuid(), "quality", "quality-user", UserRole.ProductionViewer, default));
    }

    [Fact]
    public async Task InspectionUpload_RejectsWrongProjectAndUnsupportedFile()
    {
        var (_, _, repository, storage, project) = await CreateFixtureAsync();
        var service = new QualityInspectionService(new InMemoryQualityInspectionRepository(), repository, storage, CreateProjectFileStorage());
        await Assert.ThrowsAsync<PdmRuleException>(() => service.StartAsync(project.Id, "file.exe", 10, new string('A', 64), "developer", UserRole.Administrator, default));
        var wrong = await storage.StartUploadAsync(Guid.NewGuid(), "report.pdf", 10, new string('A', 64), default);
        await Assert.ThrowsAsync<PdmConflictException>(() => service.CompleteAsync(project.Id, wrong.Id, "incoming", null, "三坐标", null, "developer", UserRole.Administrator, default));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.StartAsync(project.Id, "report.pdf", 10, new string('A', 64), "outsider", UserRole.ProductionViewer, default));
    }

    [Fact]
    public async Task SavePlanAsync_AllowsManualValidationItem()
    {
        var (service, _, _, _, project) = await CreateFixtureAsync();

        var saved = await service.SavePlanAsync(project.Id,
            new("管理员", new DateOnly(2026, 9, 10), [new(null, "人工确认安全门互锁", "内部评审", null, null, null, null, null, 1, "门关闭后方可启动")], null),
            "admin", UserRole.Administrator, default);

        var item = Assert.Single(saved.Items);
        Assert.Null(item.CatalogItemId);
        Assert.Equal("自定义", item.CategoryName);
        Assert.Equal("人工确认安全门互锁", item.ValidationContent);
        Assert.Equal("门关闭后方可启动", item.ValidationStandard);
    }

    [Fact]
    public async Task ExistingPlan_KeepsCatalogSnapshot_AfterCatalogItemIsEdited()
    {
        var (service, _, _, _, project) = await CreateFixtureAsync();
        var category = await service.SaveCategoryAsync(null, new("安全相关", 10, true, null), "developer", UserRole.Administrator, CancellationToken.None);
        var item = await service.SaveItemAsync(null, new(category.Id, "急停按钮便于触及", "内部评审", 10, true, null), "developer", UserRole.Administrator, CancellationToken.None);
        var saved = await service.SavePlanAsync(project.Id, new("测试员", null, [new(item.Id, null, "内部评审", null, null, null, null, null, 1, "一秒内触及")]), "developer", UserRole.Administrator, CancellationToken.None);

        await service.SaveItemAsync(item.Id, new(category.Id, "急停按钮可在一秒内触及", "内部评审", 10, true, null, item.RowVersion), "developer", UserRole.Administrator, CancellationToken.None);
        var resaved = await service.SavePlanAsync(project.Id, new("测试员", null, [new(item.Id, null, "内部评审", null, "通过", "李四", "张三", null, 1, "一秒内触及")], saved.RowVersion), "developer", UserRole.Administrator, CancellationToken.None);

        Assert.Equal("急停按钮便于触及", Assert.Single(resaved.Items).ValidationContent);
        Assert.Equal("通过", resaved.Items[0].Result);
        Assert.Equal("李四", resaved.Items[0].Reviewer);
        Assert.Equal("一秒内触及", resaved.Items[0].ValidationStandard);
    }

    [Fact]
    public async Task ReferencedCatalogItem_CannotBeDeleted_ButCanBeDisabled()
    {
        var (service, _, _, _, project) = await CreateFixtureAsync();
        var category = await service.SaveCategoryAsync(null, new("定位工装", 10, true, null), "developer", UserRole.Administrator, CancellationToken.None);
        var item = await service.SaveItemAsync(null, new(category.Id, "定位销无松动", "技术方案", 10, true, null), "developer", UserRole.Administrator, CancellationToken.None);
        await service.SavePlanAsync(project.Id, new(null, null, [new(item.Id, null, null, null, null, null, null, null, 1)]), "developer", UserRole.Administrator, CancellationToken.None);

        var conflict = await Assert.ThrowsAsync<PdmConflictException>(() => service.DeleteItemAsync(item.Id, item.RowVersion, "developer", UserRole.Administrator, CancellationToken.None));
        Assert.Contains("不能删除", conflict.Message);

        var catalog = await service.ListCatalogAsync(true, "developer", UserRole.Administrator, CancellationToken.None);
        var referenced = Assert.Single(catalog.Items);
        Assert.Equal(1, referenced.ReferenceCount);
        var disabled = await service.SaveItemAsync(referenced.Id, new(referenced.CategoryId, referenced.Content, referenced.DefaultInformationSource, referenced.SortOrder, false, referenced.Note, referenced.RowVersion), "developer", UserRole.Administrator, CancellationToken.None);
        Assert.False(disabled.IsActive);
    }

    [Fact]
    public async Task Workbook_ProducesReadableXlsxWithProjectSnapshot()
    {
        var (service, plans, repository, _, project) = await CreateFixtureAsync();
        var category = await service.SaveCategoryAsync(null, new("泄漏测试", 10, true, null), "developer", UserRole.Administrator, CancellationToken.None);
        var item = await service.SaveItemAsync(null, new(category.Id, "保压时间满足技术协议", "技术协议", 10, true, null), "developer", UserRole.Administrator, CancellationToken.None);
        await repository.CreateUserAsync(new UserAccount(Guid.NewGuid(), "designer", "马文豪", "unused", UserRole.Engineer, true), default);
        await repository.CreateUserAsync(new UserAccount(Guid.NewGuid(), "manager", "王袁杰", "unused", UserRole.BusinessUnitManager, true), default);
        var saved = await service.SavePlanAsync(project.Id, new("李四", new DateOnly(2026, 9, 9), [new(item.Id, null, "技术协议", new DateOnly(2026, 9, 10), "合格", "赵六", "王五", "已复核", 1, "保压30分钟无泄漏")]), "developer", UserRole.Administrator, CancellationToken.None);
        var now = DateTimeOffset.UtcNow;
        await plans.SubmitAsync(saved.Id, saved.RowVersion, "validation-plan", 1,
        [
            new(Guid.NewGuid(), saved.Id, 1, ApprovalStage.MainDesigner, "主设审核", "designer", ApprovalDecision.Approved, "designer", "同意", now, now),
            new(Guid.NewGuid(), saved.Id, 2, ApprovalStage.MechanicalSupervisor, "机械主管批准", "manager", null, null, null, now, null)
        ], "developer", now, default);

        var export = await service.PrepareExportAsync(project.Id, "developer", UserRole.Administrator, CancellationToken.None);
        var bytes = ValidationPlanWorkbook.Write(export);
        using var archive = new ZipArchive(new MemoryStream(bytes), ZipArchiveMode.Read);

        Assert.NotNull(archive.GetEntry("xl/workbook.xml"));
        var sheet = archive.GetEntry("xl/worksheets/sheet1.xml");
        Assert.NotNull(sheet);
        using var reader = new StreamReader(sheet!.Open());
        var xml = await reader.ReadToEndAsync();
        Assert.Contains("保压时间满足技术协议", xml);
        Assert.Contains("验证标准", xml);
        Assert.Contains("保压30分钟无泄漏", xml);
        Assert.Contains(project.Code, xml);

        var document = XDocument.Parse(xml);
        XNamespace spreadsheet = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
        var columns = document.Descendants(spreadsheet + "col").ToArray();
        Assert.Equal(11, columns.Length);
        Assert.Equal(Enumerable.Repeat("17", 9), columns.Skip(2).Select(column => column.Attribute("width")?.Value));
        Assert.Contains("审核人", xml);
        Assert.Contains("赵六", xml);
        Assert.Contains("r=\"J3\"", xml);
        var rows = document.Descendants(spreadsheet + "row").ToArray();
        var signatureRow = Assert.Single(rows, row => row.Attribute("r")?.Value == "3");
        Assert.Equal(["编制", "李四", "审核", "马文豪", "批准", "王袁杰"], signatureRow.Descendants(spreadsheet + "t").Select(value => value.Value));
        Assert.DoesNotContain("校对", xml);
        var reviewIndex = Array.FindIndex(rows, row => row.Descendants(spreadsheet + "t").Any(value => value.Value == "评审结果"));
        var manualRows = rows.Skip(reviewIndex - 5).Take(5).ToArray();
        Assert.Equal(5, manualRows.Length);
        Assert.All(manualRows, row => Assert.Equal(11, row.Elements(spreadsheet + "c").Count()));
        Assert.Equal(["2", "3", "4", "5", "6"], manualRows.Select(row => row.Element(spreadsheet + "c")?.Element(spreadsheet + "v")?.Value));
        var mergeReferences = document.Descendants(spreadsheet + "mergeCell").Select(merge => merge.Attribute("ref")?.Value).ToHashSet();
        Assert.Contains("B3:D3", mergeReferences);
        Assert.Contains("F3:H3", mergeReferences);
        Assert.Contains("J3:K3", mergeReferences);
        Assert.All(manualRows, row =>
        {
            var rowNumber = row.Attribute("r")?.Value;
            Assert.Contains($"B{rowNumber}:D{rowNumber}", mergeReferences);
        });
    }

    [Fact]
    public async Task Submit_AutoApprovesSelfCheckAndCurrentDesignLead()
    {
        var (service, _, repository, _, project) = await CreateFixtureAsync();
        var directory = await repository.GetOrganizationDirectoryAsync(default);
        var company = directory.Organizations.First();
        var unit = await repository.SaveOrganizationUnitAsync(new(null, company.Id, null, "T3", "T3事业部", OrganizationUnitKind.BusinessDivision, true, 10, true), default);
        await repository.CreateUserAsync(new UserAccount(Guid.NewGuid(), "designer", "主设", "unused", UserRole.Engineer, true), default);
        await repository.CreateUserAsync(new UserAccount(Guid.NewGuid(), "manager", "机械主管", "unused", UserRole.BusinessUnitManager, true), default);
        await repository.SetOrganizationMembershipsAsync("designer", [unit.Id], unit.Id, default);
        await repository.SetOrganizationMembershipsAsync("manager", [unit.Id], unit.Id, default);
        await repository.SetOrganizationUnitManagersAsync(unit.Id, "manager", [], default);
        await repository.SetProjectExecutionUnitAsync(project.Id, unit.Id, "admin", default);
        await repository.SetMainProjectStaffingAsync(project.Id, new("manager", [], ["designer"]), "admin", default);

        var saved = await service.SavePlanAsync(project.Id,
            new("主设", new DateOnly(2026, 9, 14), [new(null, "确认设备安全门联锁", "内部评审", null, null, null, null, null, 1)]),
            "designer", UserRole.Engineer, default);
        var submitted = await service.SubmitAsync(project.Id, saved.RowVersion, "designer", UserRole.Engineer, default);

        Assert.Equal(ProjectValidationPlanState.PendingApproval, submitted.State);
        Assert.Equal(3, submitted.ApprovalTasks.Count);
        Assert.All(submitted.ApprovalTasks.Take(2), task =>
        {
            Assert.Equal(ApprovalDecision.Approved, task.Decision);
            Assert.Equal("designer", task.DecisionBy);
            Assert.NotNull(task.DecidedAt);
        });
        Assert.Contains("自检", submitted.ApprovalTasks[0].DecisionComment);
        Assert.Contains("系统自动通过", submitted.ApprovalTasks[1].DecisionComment);
        Assert.Null(submitted.ApprovalTasks[2].Decision);
        Assert.Equal("manager", submitted.ApprovalTasks[2].Assignee);
    }

    [Fact]
    public async Task AssignedValidationPlanEditor_CanDecideWithoutReleaseApprovalPermission()
    {
        var archive = new RecordingValidationPlanFileArchive();
        var (service, plans, repository, _, project) = await CreateFixtureAsync(archive);
        await PermissionTestUsers.Ensure(repository, ("admin", UserRole.Administrator), ("engineer", UserRole.Engineer));
        var draft = await service.SavePlanAsync(project.Id,
            new("工程师", new DateOnly(2026, 9, 14), [new(null, "确认设备安全门联锁", "内部评审", null, null, null, null, null, 1)]),
            "admin", UserRole.Administrator, default);
        var task = new ValidationPlanApprovalTask(Guid.NewGuid(), draft.Id, 1, ApprovalStage.MainDesigner, "主设审核", "engineer", null, null, null, DateTimeOffset.UtcNow, null);
        await plans.SubmitAsync(draft.Id, draft.RowVersion, "validation-plan", 1, [task], "admin", DateTimeOffset.UtcNow, default);

        var decided = await service.DecideAsync(task.Id, ApprovalDecision.Approved, "同意", "engineer", UserRole.Engineer, default);

        Assert.Equal(ProjectValidationPlanState.Effective, decided.State);
        Assert.Equal("engineer", Assert.Single(decided.ApprovalTasks).DecisionBy);
        Assert.Equal(decided.Id, Assert.Single(archive.Workbooks).Plan.Id);
    }

    [Fact]
    public async Task Approval_GatesEdits_AndEffectiveRevisionCreatesNewDraft()
    {
        var (service, plans, _, _, project) = await CreateFixtureAsync();
        var category = await service.SaveCategoryAsync(null, new("安全相关", 10, true, null), "admin", UserRole.Administrator, default);
        var item = await service.SaveItemAsync(null, new(category.Id, "防护门联锁有效", "内部评审", 10, true, null), "admin", UserRole.Administrator, default);
        var draft = await service.SavePlanAsync(project.Id, new("管理员", new DateOnly(2026, 9, 9), [new(item.Id, null, "内部评审", null, null, null, null, null, 1)]), "admin", UserRole.Administrator, default);

        var now = DateTimeOffset.UtcNow;
        var tasks = Enumerable.Range(1, 3).Select(index => new ValidationPlanApprovalTask(Guid.NewGuid(), draft.Id, index, (ApprovalStage)(index * 10), $"节点{index}", "admin", null, null, null, now, null)).ToArray();
        var submitted = await plans.SubmitAsync(draft.Id, draft.RowVersion, "validation-plan", 1, tasks, "admin", now, default);
        Assert.Equal(ProjectValidationPlanState.PendingApproval, submitted.State);
        var current = await service.SavePlanAsync(project.Id,
            new("管理员", new DateOnly(2026, 9, 9), [new(item.Id, null, "内部评审", null, "合格", null, null, null, 1)], submitted.RowVersion), "admin", UserRole.Administrator, default);
        Assert.Equal(ProjectValidationPlanState.PendingApproval, current.State);
        Assert.Equal(submitted.ApprovalTasks.Select(t => t.Id), current.ApprovalTasks.Select(t => t.Id));
        while (current.State == ProjectValidationPlanState.PendingApproval)
        {
            var task = current.ApprovalTasks.OrderBy(value => value.StepOrder).First(value => value.Decision is null);
            current = await plans.DecideAsync(task.Id, "admin", ApprovalDecision.Approved, "同意", DateTimeOffset.UtcNow, default);
        }
        Assert.Equal(ProjectValidationPlanState.Effective, current.State);

        var next = await service.CreateRevisionAsync(project.Id, current.RowVersion, "admin", UserRole.Administrator, default);
        Assert.Equal(2, next.RevisionNumber);
        Assert.Equal(ProjectValidationPlanState.Draft, next.State);
        Assert.Single(next.Items);
    }

    [Fact]
    public async Task EffectivePlan_AllowsAppendingItemsWithoutReplacingApprovedContent()
    {
        var (service, plans, _, _, project) = await CreateFixtureAsync();
        var category = await service.SaveCategoryAsync(null, new("安全相关", 10, true, null), "admin", UserRole.Administrator, default);
        var approvedItem = await service.SaveItemAsync(null, new(category.Id, "防护门联锁有效", "内部评审", 10, true, null), "admin", UserRole.Administrator, default);
        var addedItem = await service.SaveItemAsync(null, new(category.Id, "急停回路验证", "内部评审", 20, true, null), "admin", UserRole.Administrator, default);
        var draft = await service.SavePlanAsync(project.Id,
            new("管理员", new DateOnly(2026, 9, 17), [new(approvedItem.Id, null, "内部评审", null, null, null, null, null, 1)]),
            "admin", UserRole.Administrator, default);
        var effective = await MakeEffectiveAsync(plans, draft);
        var approvedPlanItem = Assert.Single(effective.Items);

        var saved = await service.AppendPlanItemsAsync(project.Id,
            new([new(addedItem.Id, null, "内部评审", null, null, null, null, null, 1), new(null, "人工确认新增防护项", "内部评审", null, null, null, null, null, 2)], effective.RowVersion),
            "admin", UserRole.Administrator, default);

        Assert.Equal(ProjectValidationPlanState.Effective, saved.State);
        Assert.Equal(effective.RowVersion + 1, saved.RowVersion);
        Assert.Equal(3, saved.Items.Count);
        Assert.Contains(saved.Items, item => item.Id == approvedPlanItem.Id && item.ValidationContent == approvedPlanItem.ValidationContent);
        Assert.Contains(saved.Items, item => item.CatalogItemId == addedItem.Id);
        Assert.Contains(saved.Items, item => item.CatalogItemId is null && item.ValidationContent == "人工确认新增防护项");
        await Assert.ThrowsAsync<PdmConflictException>(() => service.AppendPlanItemsAsync(project.Id,
            new([new(approvedItem.Id, null, "内部评审", null, null, null, null, null, 1)], saved.RowVersion),
            "admin", UserRole.Administrator, default));
    }

    [Fact]
    public async Task EffectivePlan_AllowsUpdatingValidationStandardsWithoutChangingApprovedContent()
    {
        var (service, plans, _, _, project) = await CreateFixtureAsync();
        var category = await service.SaveCategoryAsync(null, new("安全相关", 10, true, null), "admin", UserRole.Administrator, default);
        var catalogItem = await service.SaveItemAsync(null, new(category.Id, "防护门联锁有效", "内部评审", 10, true, null), "admin", UserRole.Administrator, default);
        var draft = await service.SavePlanAsync(project.Id,
            new("管理员", new DateOnly(2026, 9, 17), [new(catalogItem.Id, null, "内部评审", null, null, null, null, null, 1, "初始标准")]),
            "admin", UserRole.Administrator, default);
        var effective = await MakeEffectiveAsync(plans, draft);
        var approvedItem = Assert.Single(effective.Items);

        var saved = await service.UpdatePlanStandardsAsync(project.Id,
            new([new(approvedItem.Id, "更新后的验证标准")], effective.RowVersion),
            "admin", UserRole.Administrator, default);

        var updatedItem = Assert.Single(saved.Items);
        Assert.Equal(ProjectValidationPlanState.Effective, saved.State);
        Assert.Equal(effective.RowVersion + 1, saved.RowVersion);
        Assert.Equal("更新后的验证标准", updatedItem.ValidationStandard);
        Assert.Equal(approvedItem.ValidationContent, updatedItem.ValidationContent);
        Assert.Equal(approvedItem.InformationSource, updatedItem.InformationSource);
    }

    [Fact]
    public async Task PlanDocumentUpload_AllowsExcel_AndVersionsWithoutOverwriting()
    {
        var (service, plans, _, storage, project) = await CreateFixtureAsync();
        var category = await service.SaveCategoryAsync(null, new("安全相关", 10, true, null), "developer", UserRole.Administrator, default);
        var item = await service.SaveItemAsync(null, new(category.Id, "急停回路验证", "内部评审", 10, true, null), "developer", UserRole.Administrator, default);
        var draft = await service.SavePlanAsync(project.Id, new("测试员", new DateOnly(2026, 9, 9), [new(item.Id, null, "内部评审", null, null, null, null, null, 1)]), "developer", UserRole.Administrator, default);
        const string sha256 = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

        await Assert.ThrowsAsync<PdmConflictException>(() => service.StartAttachmentUploadAsync(
            draft.Id, ValidationPlanAttachmentKind.PlanDocument, "客户验证计划.xlsx", 4096, sha256, "developer", UserRole.Administrator, default));
        var plan = await MakeEffectiveAsync(plans, draft);

        var firstSession = await service.StartAttachmentUploadAsync(plan.Id, ValidationPlanAttachmentKind.PlanDocument, "客户验证计划.xlsx", 4096, sha256, "developer", UserRole.Administrator, default);
        var first = await service.CompleteAttachmentUploadAsync(plan.Id, ValidationPlanAttachmentKind.PlanDocument, firstSession.Id, "developer", UserRole.Administrator, default);
        var secondSession = await service.StartAttachmentUploadAsync(plan.Id, ValidationPlanAttachmentKind.PlanDocument, "客户验证计划.xlsx", 4096, sha256, "developer", UserRole.Administrator, default);
        var second = await service.CompleteAttachmentUploadAsync(plan.Id, ValidationPlanAttachmentKind.PlanDocument, secondSession.Id, "developer", UserRole.Administrator, default);

        Assert.Equal("客户验证计划.xlsx", first.OriginalFileName);
        Assert.Equal(ValidationPlanAttachmentKind.PlanDocument, first.Kind);
        Assert.Equal(1, first.FileVersion);
        Assert.Equal(2, second.FileVersion);
        Assert.Equal(4096, first.FileLength);
        Assert.Equal(sha256, first.Sha256);
        Assert.Equal("developer", first.UploadedBy);
        Assert.NotEqual(default, first.UploadedAt);
        Assert.NotEqual(first.StorageRelativePath, second.StorageRelativePath);
        Assert.StartsWith(Path.Combine("验收资料", "验证计划", ".versions", "R001", "PlanDocument"), first.StorageRelativePath);
        Assert.Contains("-V01-", first.StorageRelativePath);
        Assert.Contains("-V02-", second.StorageRelativePath);
        Assert.Equal(second.StorageRelativePath, storage.LastCompletedRelativePath);

        await Assert.ThrowsAsync<PdmRuleException>(() => service.StartAttachmentUploadAsync(
            plan.Id, ValidationPlanAttachmentKind.PlanDocument, "客户验证计划.docx", 32, sha256, "developer", UserRole.Administrator, default));
    }

    [Fact]
    public async Task EffectivePlan_RecognizesUploadedImage_AndConfirmsSeparateExecutionRecord()
    {
        var (service, plans, _, _, project) = await CreateFixtureAsync();
        var category = await service.SaveCategoryAsync(null, new("安全相关", 10, true, null), "developer", UserRole.Administrator, default);
        var item = await service.SaveItemAsync(null, new(category.Id, "急停回路验证", "内部评审", 10, true, null), "developer", UserRole.Administrator, default);
        var draft = await service.SavePlanAsync(project.Id, new("测试员", new DateOnly(2026, 9, 9), [new(item.Id, null, "内部评审", null, null, null, null, null, 1)]), "developer", UserRole.Administrator, default);
        var plan = await MakeEffectiveAsync(plans, draft);
        const string sha256 = "abcdef0123456789abcdef0123456789abcdef0123456789abcdef0123456789";
        var session = await service.StartAttachmentUploadAsync(plan.Id, ValidationPlanAttachmentKind.PlanDocument, "现场结果.png", 2048, sha256, "developer", UserRole.Administrator, default);
        var attachment = await service.CompleteAttachmentUploadAsync(plan.Id, ValidationPlanAttachmentKind.PlanDocument, session.Id, "developer", UserRole.Administrator, default);

        var recognition = await service.RecognizeAttachmentAsync(attachment.Id, "developer", UserRole.Administrator, default);
        var candidate = Assert.Single(recognition.Candidates);
        Assert.Equal("Matched", candidate.MatchStatus);
        Assert.Equal("合格", candidate.RecognizedResult);
        Assert.Equal(new DateOnly(2026, 9, 10), candidate.RecognizedValidationDate);
        Assert.Equal("张三", candidate.RecognizedResponsiblePerson);

        var record = await service.ConfirmExecutionRecordAsync(plan.Id, new(attachment.Id, recognition.OcrText,
            [new(candidate.PlanItemId, candidate.MatchConfidence, candidate.SourceText, candidate.RecognizedResult, candidate.RecognizedValidationDate, candidate.RecognizedResponsiblePerson, candidate.RecognizedRemark, "合格", candidate.RecognizedValidationDate, "张三", "人工已复核")]),
            "developer", UserRole.Administrator, default);
        Assert.Single(record.Items);
        Assert.Equal("人工已复核", record.Items[0].Remark);
        Assert.Null((await plans.FindPlanByIdAsync(plan.Id, default))!.Items[0].Result);
        Assert.Single(await service.ListExecutionRecordsAsync(plan.Id, "developer", UserRole.Administrator, default));
    }

    [Fact]
    public async Task PendingApproval_CanBeTransferredAndWithdrawnOnlyBySubmitter()
    {
        var (service, plans, repository, _, project) = await CreateFixtureAsync();
        await repository.CreateUserAsync(new(Guid.NewGuid(), "approval-target", "接收人", "unused", UserRole.Engineer, true), default);
        var draft = await service.SavePlanAsync(project.Id,
            new("编制人", new DateOnly(2026, 9, 14), [new(null, "联锁检查", "内部评审", null, null, null, null, null, 1)]),
            "admin", UserRole.Administrator, default);
        var task = new ValidationPlanApprovalTask(Guid.NewGuid(), draft.Id, 1, ApprovalStage.Approval, "技术批准", "admin", null, null, null, DateTimeOffset.UtcNow, null);
        var submitted = await plans.SubmitAsync(draft.Id, draft.RowVersion, "validation-plan", 1, [task], "admin", DateTimeOffset.UtcNow, default);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.WithdrawAsync(project.Id, submitted.RowVersion, "engineer", UserRole.Engineer, default));
        var transferred = await service.TransferAsync(task.Id, "approval-target", "admin", UserRole.Administrator, default);
        Assert.Equal("approval-target", Assert.Single(transferred.ApprovalTasks).Assignee);
        await Assert.ThrowsAsync<PdmRuleException>(() => service.DecideAsync(task.Id, ApprovalDecision.Approved, null, "admin", UserRole.Administrator, default));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.TransferAsync(task.Id, "admin", "admin", UserRole.Administrator, default));
        var withdrawn = await service.WithdrawAsync(project.Id, transferred.RowVersion, "admin", UserRole.Administrator, default);
        Assert.Equal(ProjectValidationPlanState.Draft, withdrawn.State);
        Assert.Empty(await service.ListMyApprovalTasksAsync("approval-target", UserRole.Engineer, default));
    }

    private static LocalProjectFileStorage CreateProjectFileStorage() =>
        new(Microsoft.Extensions.Options.Options.Create(new PdmStorageOptions()), TimeProvider.System);

    private static async Task<(ValidationPlanService Service, InMemoryValidationPlanRepository Plans, InMemoryPdmRepository Repository, RecordingFileStorage Storage, Project Project)> CreateFixtureAsync(IValidationPlanFileArchive? archive = null)
    {
        var time = TimeProvider.System;
        var repository = global::Upton.Pdm.Domain.Tests.BusinessTestRepository.Create(time);
        await repository.CreateUserAsync(new(Guid.NewGuid(), "developer", "验证计划维护员", "unused", UserRole.Administrator, true, RoleCode: "developer"), default);
        var plans = new InMemoryValidationPlanRepository();
        var storage = new RecordingFileStorage(time);
        var service = new ValidationPlanService(plans, repository, storage, new StubRecognitionService(), archive ?? new RecordingValidationPlanFileArchive(), time);
        var project = Assert.Single(await repository.ListProjectsAsync(CancellationToken.None));
        return (service, plans, repository, storage, project);
    }

    private static async Task<ProjectValidationPlan> MakeEffectiveAsync(InMemoryValidationPlanRepository plans, ProjectValidationPlan draft)
    {
        var now = DateTimeOffset.UtcNow;
        var task = new ValidationPlanApprovalTask(Guid.NewGuid(), draft.Id, 1, ApprovalStage.Approval, "技术经理", "developer", null, null, null, now, null);
        await plans.SubmitAsync(draft.Id, draft.RowVersion, "validation-plan", 1, [task], "developer", now, default);
        return await plans.DecideAsync(task.Id, "developer", ApprovalDecision.Approved, "同意", now, default);
    }

    private sealed class StubRecognitionService : IValidationPlanTextRecognitionService
    {
        public Task<string> RecognizeAsync(string absolutePath, CancellationToken cancellationToken) =>
            Task.FromResult("急停回路验证 结果：合格 验证日期：2026-09-10 责任人：张三");
    }

    private sealed class RecordingValidationPlanFileArchive : IValidationPlanFileArchive
    {
        public Exception? WorkbookError { get; set; }
        public List<ValidationPlanExportData> Workbooks { get; } = [];
        public List<ValidationPlanAttachment> Attachments { get; } = [];

        public Task ArchiveWorkbookAsync(ValidationPlanExportData export, string actor, CancellationToken cancellationToken)
        {
            if (WorkbookError is not null) return Task.FromException(WorkbookError);
            Workbooks.Add(export);
            return Task.CompletedTask;
        }

        public Task ArchiveAttachmentAsync(ProjectValidationPlan plan, ValidationPlanAttachment attachment, string actor, CancellationToken cancellationToken)
        {
            Attachments.Add(attachment);
            return Task.CompletedTask;
        }
    }

    private sealed class RecordingFileStorage(TimeProvider timeProvider) : IFileStorage
    {
        private readonly Dictionary<Guid, UploadSession> sessions = [];

        public string? LastCompletedRelativePath { get; private set; }

        public Task<UploadSession> StartUploadAsync(Guid projectId, string fileName, long totalLength, string expectedSha256, CancellationToken cancellationToken, string? owner = null)
        {
            var session = new UploadSession(Guid.NewGuid(), projectId, fileName, totalLength, 4 * 1024 * 1024, expectedSha256, totalLength, timeProvider.GetUtcNow().AddHours(1));
            sessions.Add(session.Id, session);
            return Task.FromResult(session);
        }

        public Task<UploadSession> GetUploadSessionAsync(Guid sessionId, CancellationToken cancellationToken) =>
            Task.FromResult(sessions[sessionId]);

        public Task<UploadSession> WriteChunkAsync(Guid sessionId, int chunkIndex, Stream content, CancellationToken cancellationToken) =>
            Task.FromResult(sessions[sessionId]);

        public Task<StoredFile> CompleteUploadAsync(Guid sessionId, string relativeTargetPath, CancellationToken cancellationToken)
        {
            var session = sessions[sessionId];
            LastCompletedRelativePath = relativeTargetPath;
            return Task.FromResult(new StoredFile(relativeTargetPath, session.TotalLength, session.ExpectedSha256, timeProvider.GetUtcNow()));
        }

        public Task<Stream> OpenReadAsync(string absolutePath, CancellationToken cancellationToken) =>
            Task.FromResult<Stream>(new MemoryStream());

        public Task<bool> IsAvailableAsync(string location, CancellationToken cancellationToken) => Task.FromResult(true);

        public Task VerifyStoredFileAsync(Project project, StoredFile file, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task<StoredFile> CopyVersionAsync(Project project, StoredFile source, string relativeTargetPath, CancellationToken cancellationToken) =>
            Task.FromResult(source with { RelativePath = relativeTargetPath });
    }
}
