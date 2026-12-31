using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

public sealed record LongLeadU9RecoveryResult(
    Guid ReleasePackageId,
    string ReleasePackageNumber,
    BomHeaderGenerationResult HeaderApplications,
    ApprovalU9AutomationResult Automation);

public sealed partial class PdmWorkflowService(
    IPdmRepository repository,
    IFileStorage fileStorage,
    IReleasePackagePublisher publisher,
    TimeProvider timeProvider,
    ApprovalU9AutomationService? approvalU9Automation = null,
    BomHeaderService? bomHeaderService = null,
    IMaterialRepository? materialRepository = null,
    IMaterialRelationReleaseGuard? materialRelationReleaseGuard = null,
    ProjectPlanningService? projectPlanningService = null,
    ReleaseDeliveryArchiveService? releaseDeliveryArchive = null,
    MaterialService? materialService = null,
    IReleaseDeliveryObserver? releaseDeliveryObserver = null,
    IProductionTrackingObserver? productionTrackingObserver = null,
    ProjectOplService? projectOplService = null,
    WorkflowNotificationService? workflowNotifications = null,
    BomFileService? bomFiles = null,
    ProjectFileService? projectFileService = null,
    ProjectWorkGate? projectWorkGate = null,
    ReleaseReviewService? releaseReviews = null,
    HistoricalBomProtectionService? historyProtection = null)
{
    private Task RequireProjectWorkAsync(Guid projectId, CancellationToken ct) =>
        projectWorkGate?.RequireRunningAsync(projectId, ct) ?? Task.CompletedTask;

    private const string ReconcileAutoAdded = "AutoAdded";
    private const string ReconcileClassificationChanged = "ClassificationChanged";
    private const string ReconcilePendingClassification = "PendingClassification";
    private const string ReconcilePendingRemoval = "PendingRemoval";
    private const string ReconcileManualUnmatched = "ManualUnmatched";
    private const string ReconcileDuplicateSourcePending = "DuplicateSourcePending";
    private const string ReconcileDuplicateSourceRetained = "DuplicateSourceRetained";
    private const string ReconcileDuplicateSourceMerged = "DuplicateSourceMerged";
    private const string ReconcileManuallyClassified = "ManuallyClassified";
    private const string ReconcileManuallyRetained = "ManuallyRetained";
    private const string ReconcileManuallyExcluded = "ManuallyExcluded";
    private const string ReconcileManualAdded = "ManualAdded";
    private const string ReconcileRestored = "Restored";
    private const string ReconcileDeleted = "Deleted";

    public async Task<Project> CreateNumberedProjectAsync(CreateNumberedProjectCommand command, string actor, UserRole role, CancellationToken cancellationToken)
    {
        if (command.ApplicationApproval is not null) throw new UnauthorizedAccessException("请通过立项审批办理建项。");
        var authorizeChildren = await RequireNumberedProjectCreationPermissionAsync(command.OrganizationId, command.Children.Count,
            actor, role, cancellationToken);
        return await CreateNumberedProjectCoreAsync(command, actor, cancellationToken, authorizeChildren);
    }

    public async Task<ProjectCodePreview> PreviewNewProjectCodesAsync(Guid organizationId, string projectTypeCode, int childCount,
        string actor, UserRole role, CancellationToken cancellationToken)
    {
        var authorizeChildren = await RequireNumberedProjectCreationPermissionAsync(organizationId, childCount, actor, role, cancellationToken);
        if (authorizeChildren is not null)
        {
            var projectId = Guid.NewGuid();
            // No project-specific staffing or contacts exist before the root is created.
            authorizeChildren(new Project(projectId, "", "", actor, "", "", true) { OrganizationId = organizationId, RootProjectId = projectId });
        }
        ProjectChildCreation.RequirePreviewCount(childCount);
        var normalizedType = projectTypeCode.Trim().ToUpperInvariant();
        var options = await repository.GetProjectNumberingOptionsAsync(cancellationToken);
        if (!options.ProjectTypes.Any(item => item.IsActive && string.Equals(item.Code, normalizedType, StringComparison.OrdinalIgnoreCase)))
            throw new PdmRuleException("所选项目类型不存在或已停用。");
        var code = await repository.PreviewNextProjectCodeAsync(organizationId, normalizedType, cancellationToken);
        return ProjectChildCreation.Preview(code, [], childCount);
    }

    public async Task<ProjectCodePreview> PreviewSubprojectCodesAsync(Guid parentProjectId, int childCount,
        string actor, UserRole role, CancellationToken cancellationToken)
    {
        await RequireExistingSubprojectCreationPermissionAsync(parentProjectId, actor, role, cancellationToken);
        // The POST is protected by the project write middleware as well as the operation permission.
        if (!await ProjectPermissionPolicy.CanAsync(repository, parentProjectId, actor, role, ProjectCenterPermissions.Write, cancellationToken))
            throw new UnauthorizedAccessException("当前账号仅允许查看项目资料，不能执行编辑或业务处理操作。");
        ProjectChildCreation.RequirePreviewCount(childCount);
        var parent = await repository.FindProjectAsync(parentProjectId, cancellationToken)
            ?? throw new PdmNotFoundException("上级项目不存在。");
        ProjectChildCreation.RequireParentNumberingData(parent);
        var used = await repository.ListUsedChildProjectSequencesAsync(parentProjectId, cancellationToken);
        return ProjectChildCreation.Preview(parent.Code, used, childCount);
    }

    private async Task<Action<Project>?> RequireNumberedProjectCreationPermissionAsync(Guid organizationId, int childCount,
        string actor, UserRole role, CancellationToken cancellationToken)
    {
        await RequirePermissionAsync(actor, role, PermissionCodes.ProjectCreate, cancellationToken);
        RequireActiveCompany(organizationId);
        if (childCount <= 0) return null;
        await RequirePermissionAsync(actor, role, PermissionCodes.ProjectChildCreate, cancellationToken);
        return await PrepareNewRootChildAuthorizationAsync(organizationId, actor, cancellationToken);
    }

    internal async Task<Project> CreateApprovedApplicationProjectAsync(CreateNumberedProjectCommand command, string actor, UserRole role, CancellationToken cancellationToken)
    {
        await RequirePermissionAsync(actor, role, PermissionCodes.ProjectApplicationApprove, cancellationToken);
        if (command.ApplicationApproval is not { } approval || !string.Equals(approval.Event.Actor, actor, StringComparison.OrdinalIgnoreCase))
            throw new UnauthorizedAccessException("立项审批记录缺失或审批人与当前账号不一致。");
        // 仓库在锁定申请后，以实际申请人重新校验回避规则，防止并发建项绕过。
        return await CreateNumberedProjectCoreAsync(command, actor, cancellationToken);
    }

    private async Task<Project> CreateNumberedProjectCoreAsync(CreateNumberedProjectCommand command, string actor, CancellationToken cancellationToken,
        Action<Project>? authorizeChildren = null)
    {
        RequireActiveCompany(command.OrganizationId);
        ValidateProjectDetails(command.Name, command.ProjectAlias, command.Quantity);
        var bomItemCategoryCode = NormalizeBomItemCategory(command.BomItemCategoryCode);

        var options = await repository.GetProjectNumberingOptionsAsync(cancellationToken);
        if (!options.Organizations.Any(item => item.Id == command.OrganizationId && item.IsActive))
            throw new PdmRuleException("所选组织不存在或已停用。");
        if (!options.ProjectTypes.Any(item => string.Equals(item.Code, command.ProjectTypeCode, StringComparison.OrdinalIgnoreCase) && item.IsActive))
            throw new PdmRuleException("所选项目类型不存在或已停用。");
        if (!options.EquipmentTypes.Any(item => item.Code == command.EquipmentTypeCode && item.IsActive))
            throw new PdmRuleException("所选设备类型不存在或已停用。");
        var customer = await repository.FindCustomerAsync(command.CustomerId, cancellationToken);
        if (customer is null || !customer.IsActive)
            throw new PdmRuleException("所选客户不存在或已停用。");
        if (!string.Equals(customer.SourceSystem, "u9c", StringComparison.OrdinalIgnoreCase))
            throw new PdmRuleException("所选客户不是从U9C同步的数据，请重新选择客户。");

        var settings = await repository.GetSystemSettingsAsync(cancellationToken);
        var vaultRoot = StorageLocationPolicy.Normalize(settings.VaultRoot);
        var releaseRoot = StorageLocationPolicy.Normalize(settings.ReleaseRoot);
        if (string.Equals(vaultRoot, releaseRoot, StringComparison.OrdinalIgnoreCase))
            throw new PdmRuleException("图档库与生产发包目录不能是同一位置。");

        var children = NormalizeSubprojectItems(command.Children, options, includeRowNumber: true);
        var project = await repository.CreateNumberedProjectAsync(command with
        {
            ProjectTypeCode = command.ProjectTypeCode.Trim().ToUpperInvariant(),
            BomItemCategoryCode = bomItemCategoryCode,
            Name = command.Name.Trim(),
            ProjectAlias = NullIfWhiteSpace(command.ProjectAlias),
            Owner = actor,
            VaultLocation = vaultRoot,
            ReleaseLocation = releaseRoot,
            Children = children
        }, cancellationToken, authorizeChildren);
        if (children.Count == 0)
        {
            await repository.EnsureProjectFolderTreeAsync(project.Id, cancellationToken);
            await AuditAsync(actor, "project.create", nameof(Project), project.Id.ToString(), $"{project.Code} · {project.Name} · 数量{project.Quantity}", cancellationToken);
        }
        return project;
    }

    private async Task<Action<Project>> PrepareNewRootChildAuthorizationAsync(Guid organizationId, string actor, CancellationToken cancellationToken)
    {
        var user = await repository.FindUserAsync(actor, cancellationToken);
        if (user is null || !user.IsActive || !await AuthorizationPolicy.CanAccessProjectCompanyAsync(repository, user, organizationId, cancellationToken))
            throw new UnauthorizedAccessException("当前用户没有该上级项目的访问权限。");

        var settings = await repository.GetAuthorizationSettingsAsync(cancellationToken);
        var directory = await repository.GetOrganizationDirectoryAsync(cancellationToken);
        return project =>
        {
            if (project.OrganizationId != organizationId || project.ParentProjectId is not null || project.RootProjectId != project.Id)
                throw new UnauthorizedAccessException("当前用户没有该上级项目的访问权限。");
            var context = new AuthorizationPolicy.Context(user, project, project, directory);
            if (!AuthorizationPolicy.Decide(settings, context, PermissionCodes.ProjectChildCreate).Allowed)
                throw new UnauthorizedAccessException("当前账号没有该项目的操作权限。");
            if (!AuthorizationPolicy.Decide(settings, context, PermissionCodes.ProjectView).Allowed)
                throw new UnauthorizedAccessException("当前用户没有该上级项目的访问权限。");
        };
    }

    public async Task<Project> CreateSubprojectAsync(CreateSubprojectCommand command, string actor, UserRole role, CancellationToken cancellationToken)
        => (await CreateSubprojectsAsync(command.ToBatch(), actor, role, cancellationToken)).Single();

    public async Task<IReadOnlyList<Project>> CreateSubprojectsAsync(CreateSubprojectsCommand command, string actor, UserRole role, CancellationToken cancellationToken)
        => await repository.CreateSubprojectsAsync(await PrepareSubprojectCreationAsync(command, actor, role, cancellationToken), actor, cancellationToken);

    private async Task<CreateSubprojectsCommand> PrepareSubprojectCreationAsync(
        CreateSubprojectsCommand command, string actor, UserRole role, CancellationToken cancellationToken)
    {
        await RequireExistingSubprojectCreationPermissionAsync(command.ParentProjectId, actor, role, cancellationToken);
        if (command.Items.Count == 0) throw new PdmRuleException("请至少填写一行子项目。");

        var options = await repository.GetProjectNumberingOptionsAsync(cancellationToken);
        var items = NormalizeSubprojectItems(command.Items, options, includeRowNumber: command.Items.Count > 1);
        var settings = await repository.GetSystemSettingsAsync(cancellationToken);
        return command with
        {
            Items = items,
            VaultRoot = StorageLocationPolicy.Normalize(settings.VaultRoot),
            ReleaseRoot = StorageLocationPolicy.Normalize(settings.ReleaseRoot)
        };
    }

    private async Task RequireExistingSubprojectCreationPermissionAsync(Guid parentProjectId, string actor, UserRole role,
        CancellationToken cancellationToken)
    {
        await RequirePermissionAsync(actor, role, PermissionCodes.ProjectChildCreate, cancellationToken);
        await ProjectPermissionPolicy.RequireAsync(repository, parentProjectId, actor, role, PermissionCodes.ProjectChildCreate, cancellationToken);
        if (!await repository.HasProjectReadAccessAsync(parentProjectId, actor, role, cancellationToken))
            throw new UnauthorizedAccessException("当前用户没有该上级项目的访问权限。");
    }

    private static IReadOnlyList<CreateSubprojectItem> NormalizeSubprojectItems(IReadOnlyList<CreateSubprojectItem> input,
        ProjectNumberingOptions options, bool includeRowNumber)
    {
        var items = new List<CreateSubprojectItem>(input.Count);
        foreach (var item in input)
        {
            try
            {
                ValidateProjectDetails(item.Name, item.ProjectAlias, item.Quantity);
                if (item.EquipmentTypeCode is int equipmentTypeCode
                    && !options.EquipmentTypes.Any(option => option.Code == equipmentTypeCode && option.IsActive))
                    throw new PdmRuleException("所选设备类型不存在或已停用。");
            }
            catch (PdmRuleException exception) when (includeRowNumber)
            {
                throw new PdmRuleException($"第{items.Count + 1}行：{exception.Message}");
            }
            items.Add(item with { Name = item.Name.Trim(), ProjectAlias = NullIfWhiteSpace(item.ProjectAlias) });
        }

        return items;
    }

    private static string NormalizeBomItemCategory(string? value)
    {
        var normalized = value?.Trim();
        return normalized is "0301" or "0302"
            ? normalized
            : throw new PdmRuleException("项目BOM类型只能选择0301产线或0302设备。");
    }

    public async Task<PdmCustomer> SaveCustomerAsync(Guid? customerId, string code, string name, bool isActive, string actor, UserRole role, CancellationToken cancellationToken)
    {
        await RequirePermissionAsync(actor, role, PermissionCodes.CustomerSettingsManage, cancellationToken);
        code = code?.Trim().ToUpperInvariant() ?? string.Empty;
        name = name?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(code) || string.IsNullOrWhiteSpace(name))
            throw new PdmRuleException("客户编码和客户名称不能为空。");
        if (code.Length > 30 || name.Length > 200)
            throw new PdmRuleException("客户编码或名称超过允许长度。");
        if (code.Any(character => !char.IsLetterOrDigit(character) && character is not ('-' or '_')))
            throw new PdmRuleException("客户编码只能包含字母、数字、短横线和下划线。");
        var customer = await repository.SaveCustomerAsync(customerId, code, name, isActive, cancellationToken);
        await AuditAsync(actor, customerId is null ? "customer.create" : "customer.update", nameof(PdmCustomer), customer.Id.ToString(), $"{customer.Code} · {customer.Name} · {(customer.IsActive ? "启用" : "停用")}", cancellationToken);
        return customer;
    }

    public async Task<EquipmentTypeDefinition> SaveEquipmentTypeAsync(int code, string name, bool isActive, string actor, UserRole role, CancellationToken cancellationToken)
    {
        await RequirePermissionAsync(actor, role, PermissionCodes.StorageSettingsManage, cancellationToken);
        name = name?.Trim() ?? string.Empty;
        if (code is < 0 or > 99) throw new PdmRuleException("设备类型编码必须为0到99。");
        if (string.IsNullOrWhiteSpace(name) || name.Length > 100) throw new PdmRuleException("设备类型名称不能为空且不能超过100个字符。");
        var equipmentType = await repository.SaveEquipmentTypeAsync(code, name, isActive, cancellationToken);
        await AuditAsync(actor, "equipment-type.update", nameof(EquipmentTypeDefinition), code.ToString("D2"), $"{code:D2} · {name} · {(isActive ? "启用" : "停用")}", cancellationToken);
        return equipmentType;
    }

    public async Task<IReadOnlyList<EquipmentTypeDefinition>> SetEquipmentTypesActiveAsync(
        IReadOnlyList<int>? codes, bool? isActive, string actor, UserRole role, CancellationToken cancellationToken)
    {
        await RequirePermissionAsync(actor, role, PermissionCodes.StorageSettingsManage, cancellationToken);
        if (codes is null || codes.Count is < 1 or > 100 || codes.Any(code => code is < 0 or > 99))
            throw new PdmRuleException("请选择1至100项设备类型，编码范围为00至99。");
        if (isActive is null) throw new PdmRuleException("请选择启用或停用。");
        var selected = codes.Distinct().Order().ToArray();
        var action = isActive.Value ? "启用" : "停用";
        var detail = $"批量{action}设备类型 {string.Join("、", selected.Select(code => code.ToString("D2")))}";
        var audit = new AuditEntry(Guid.NewGuid(), timeProvider.GetUtcNow(), actor, "equipment-type.status.batch",
            nameof(EquipmentTypeDefinition), "batch", detail);
        return await repository.SetEquipmentTypesActiveAsync(selected, isActive.Value, audit, cancellationToken);
    }

    public async Task<PdmSystemSettings> UpdateSystemSettingsAsync(PdmSystemSettings input, string actor, UserRole role, CancellationToken cancellationToken,
        bool preservePreviewConversion = false, IReadOnlyList<string>? releaseAssessmentReasonTypes = null)
    {
        await RequirePermissionAsync(actor, role, PermissionCodes.StorageSettingsManage, cancellationToken);
        var current = await repository.GetSystemSettingsAsync(cancellationToken);
        if (input.BrowserCadArchiveEnabled != current.BrowserCadArchiveEnabled && !BrowserCadArchivePolicy.CanConfigure(role))
            throw new UnauthorizedAccessException("只有管理员可以启用或关闭网页存档入口。");
        var pdfFields = PdfTitleBlockSnapshotBuilder.Normalize(input.PdfTitleBlockFill.EnabledFields);
        var currentPdfLabels = PdfTitleBlockSnapshotBuilder.NormalizeDrawingLabels(current.PdfTitleBlockFill.DrawingLabels);
        var pdfLabels = input.PdfTitleBlockFill.DrawingLabels is null
            ? currentPdfLabels : PdfTitleBlockSnapshotBuilder.NormalizeDrawingLabels(input.PdfTitleBlockFill.DrawingLabels);
        if (pdfFields.Select(key => pdfLabels.GetValueOrDefault(key, PdfTitleBlockFields.DefaultLabel(key)))
            .GroupBy(PdfTitleBlockFields.NormalizeLabel, StringComparer.OrdinalIgnoreCase).Any(group => group.Count() > 1))
            throw new PdmRuleException("已勾选的字段不能使用相同的图框标签。");
        var pdfSettingsChanged = !pdfFields.SequenceEqual(PdfTitleBlockSnapshotBuilder.Normalize(current.PdfTitleBlockFill.EnabledFields))
            || !pdfLabels.SequenceEqual(currentPdfLabels);
        var vaultRoot = StorageLocationPolicy.Normalize(input.VaultRoot);
        var releaseRoot = StorageLocationPolicy.Normalize(input.ReleaseRoot);
        var materialAttachmentRoot = StorageLocationPolicy.Normalize(input.MaterialAttachmentRoot);
        if (string.Equals(vaultRoot, releaseRoot, StringComparison.OrdinalIgnoreCase))
            throw new PdmRuleException("图档库与生产发包目录不能是同一位置。");
        if (string.Equals(materialAttachmentRoot, vaultRoot, StringComparison.OrdinalIgnoreCase)
            || string.Equals(materialAttachmentRoot, releaseRoot, StringComparison.OrdinalIgnoreCase))
            throw new PdmRuleException("料品资料目录必须与图档库、生产发包目录分开配置。");
        var releaseReasonTypes = NormalizeReleaseChangeReasonTypes(input.ReleaseChangeReasonTypes);
        var settingsInput = BomPropertyMappingCatalog.Apply(input with
        {
            VaultRoot = vaultRoot,
            ReleaseRoot = releaseRoot,
            MaterialAttachmentRoot = materialAttachmentRoot,
            ValidationRules = NormalizeBomValidationRules(input.ValidationRules),
            ApprovalWorkflows = NormalizeApprovalWorkflows(input.ApprovalWorkflows, current.ApprovalWorkflows),
            MaterialCodeApproval = NormalizeMaterialCodeApproval(input.MaterialCodeApproval),
            ReleaseChangeReasonTypes = releaseReasonTypes,
            ReleaseChangeReasonLabels = NormalizeReleaseChangeReasonLabels(input.ReleaseChangeReasonLabels, releaseReasonTypes),
            ReleaseAssessmentReasonTypes = NormalizeReleaseAssessmentReasons(releaseAssessmentReasonTypes, current.ReleaseAssessmentReasonTypes, releaseReasonTypes),
            FormalSupplementPolicies = NormalizeFormalSupplementPolicies(input.FormalSupplementPolicies),
            PdfTitleBlockFill = new() { EnabledFields = pdfFields, DrawingLabels = pdfLabels },
            DrawingQrPolicy = DrawingQrPolicy.Default,
            PreviewConversion = preservePreviewConversion ? current.PreviewConversion : NormalizePreviewConversion(input.PreviewConversion)
        });
        await ValidateApprovalWorkflowTargetsAsync(settingsInput.ApprovalWorkflows, cancellationToken);
        ValidateCheckoutSettings(settingsInput);
        ValidateBomPropertyMappings(settingsInput);
        var settings = await repository.UpdateSystemSettingsAsync(settingsInput, cancellationToken, preservePreviewConversion);
        await AuditAsync(actor, "system.storage.update", nameof(PdmSystemSettings), "storage", $"图档根目录：{settings.VaultRoot}；发包根目录：{settings.ReleaseRoot}；料品资料根目录：{settings.MaterialAttachmentRoot}", cancellationToken);
        await AuditAsync(actor, "system.checkout-policy.update", nameof(PdmSystemSettings), "checkout-policy", $"心跳{settings.CheckoutHeartbeatSeconds}秒；离线宽限{settings.CheckoutOfflineGraceMinutes}分钟；超时提醒{settings.CheckoutOverdueHours}小时；提醒后自动释放等待{settings.CheckoutOverdueReleaseGraceHours}小时；自动释放{(settings.CheckoutAutoReleaseEnabled ? "启用" : "停用")}", cancellationToken);
        await AuditAsync(actor, "system.bom-property-mapping.update", nameof(PdmSystemSettings), "bom-property-mapping", $"PLM属性{settings.BomPropertyMappings.Count}项；SolidWorks映射{settings.BomPropertyMappings.Count(item => item.MappingEditable)}项", cancellationToken);
        await AuditAsync(actor, "system.bom-validation.update", nameof(PdmSystemSettings), "bom-validation", $"标准件{settings.ValidationRules.Standard.Count}项；非标件{settings.ValidationRules.NonStandard.Count}项；电气件{settings.ValidationRules.Electrical.Count}项", cancellationToken);
        var timing = settings.ApprovalWorkflows.ReviewTiming;
        await AuditAsync(actor, "system.approval-workflows.update", nameof(PdmSystemSettings), "approval-workflows",
            $"标准件模板v{settings.ApprovalWorkflows.Standard!.Version}；非标件模板v{settings.ApprovalWorkflows.NonStandard!.Version}；电气模板v{settings.ApprovalWorkflows.Electrical.Version}；计划外购买模板v{settings.ApprovalWorkflows.ForPlannedOutsidePurchase().Version}；验证计划模板v{settings.ApprovalWorkflows.ValidationPlan?.Version ?? 1}；紧急代批角色{settings.ApprovalWorkflows.EmergencySubstituteRoleCode}" +
            $"；发布审核每张图纸{timing.DrawingSeconds}秒、每条明细{timing.ItemSeconds}秒、每个节点至少{timing.NodeSeconds}秒、多图页每页{timing.SheetSeconds}秒" +
            (timing.IdleSeconds == 0 ? "、空闲不自动暂停" : $"、空闲{timing.IdleSeconds}秒暂停"), cancellationToken);
        await AuditAsync(actor, "system.material-code-approval.update", nameof(PdmSystemSettings), "material-code-approval", string.Join('、', settings.MaterialCodeApproval.ApproverRoleCodes), cancellationToken);
        await AuditAsync(actor, "system.release-change-reasons.update", nameof(PdmSystemSettings), "release-change-reasons", string.Join('、', settings.ReleaseChangeReasonTypes), cancellationToken);
        if (!settings.ReleaseAssessmentReasonTypes.ToHashSet(StringComparer.Ordinal).SetEquals(current.ReleaseAssessmentReasonTypes))
            await AuditAsync(actor, "system.release-assessment-reasons.update", nameof(PdmSystemSettings), "release-assessment-reasons",
                settings.ReleaseAssessmentReasonTypes.Count == 0 ? "已取消所有考核原因" : "加入考核：" + string.Join('、', settings.ReleaseAssessmentReasonTypes), cancellationToken);
        await AuditAsync(actor, "system.formal-supplement-policies.update", nameof(PdmSystemSettings), "formal-supplement-policies", $"标准件：{FormalSupplementPolicySummary(settings.FormalSupplementPolicies.Standard)}；电气：{FormalSupplementPolicySummary(settings.FormalSupplementPolicies.Electrical)}", cancellationToken);
        if (pdfSettingsChanged)
            await AuditAsync(actor, "system.pdf-title-block.update", nameof(PdmSystemSettings), "pdf-title-block",
                                $"PDF自动填写：{string.Join("、", pdfFields.Select(key => PdfTitleBlockFields.Get(key).Name))}；图框映射：{string.Join("、", pdfLabels.Select(pair => $"{PdfTitleBlockFields.Get(pair.Key).Name} → {pair.Value}"))}", cancellationToken);
        if (!preservePreviewConversion)
            await AuditAsync(actor, "system.preview-conversion.update", nameof(PdmSystemSettings), "preview-conversion", PreviewConversionSummary(settings.PreviewConversion), cancellationToken);
        return settings;
    }

    /// <summary>
    /// 图纸转换设置：本机转换时不需要地址；远程转换时必须配置合法的转图代理地址。
    /// </summary>
    private static PreviewConversionSettings NormalizePreviewConversion(PreviewConversionSettings? input)
    {
        input ??= PreviewConversionSettings.Default;
        if (input.TimeoutMinutes is < 1 or > 120)
            throw new PdmRuleException("图纸转换超时必须设置为1到120分钟。");
        var agentUrl = (input.AgentUrl ?? string.Empty).Trim().TrimEnd('/');
        var agentToken = (input.AgentToken ?? string.Empty).Trim();
        if (input.Mode == PreviewConversionMode.Remote)
        {
            if ((!input.AwaitingRegistration || agentUrl.Length != 0 || input.Servers.Count != 0 || agentToken.Length != 0)
                && (!Uri.TryCreate(agentUrl, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")))
                throw new PdmRuleException("远程转图服务器地址必须是 http:// 或 https:// 开头的完整地址，例如 http://192.168.2.50:5199。");
            if (agentToken.Length > 200)
                throw new PdmRuleException("转图服务器访问令牌不能超过200个字符。");
        }
        if (agentUrl.Length > 500)
            throw new PdmRuleException("转图服务器地址不能超过500个字符。");
        foreach (var server in input.Servers)
        {
            if (!Uri.TryCreate(server.AgentUrl, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")
                || server.TimeoutMinutes is < 1 or > 120 || server.AgentToken.Length > 200 || server.Name.Length > 100)
                throw new PdmRuleException("转图服务器名称、地址、令牌或超时设置不正确。");
        }
        return input with { AgentUrl = agentUrl, AgentToken = agentToken, LocalExecutionAllowed = null };
    }

    private static string PreviewConversionSummary(PreviewConversionSettings settings) =>
        settings.Mode == PreviewConversionMode.Remote
            ? $"远程转图服务器{settings.NormalizedAgentUrl}；超时{settings.TimeoutMinutes}分钟"
            : $"本机转换（API服务器调用SolidWorks转换程序）；超时{settings.TimeoutMinutes}分钟";

    private static IReadOnlyDictionary<string, string> NormalizeReleaseChangeReasonLabels(IReadOnlyDictionary<string, string>? labels, IReadOnlyList<string> types)
    {
        var result = new Dictionary<string, string>();
        foreach (var (key, text) in labels ?? new Dictionary<string, string>())
        {
            if (!types.Contains(key)) continue;
            if (key.Length > 150) throw new PdmRuleException("变更原因编码无效，请刷新页面后重试。");
            var label = text?.Trim() ?? string.Empty;
            if (label.Length is < 1 or > 60) throw new PdmRuleException("变更原因显示文字必须为1到60个字符。");
            result[key] = label;
        }
        return result;
    }

    private static IReadOnlyList<string> NormalizeReleaseChangeReasonTypes(IReadOnlyList<string>? input)
    {
        if (input is null) return PdmSystemSettings.DefaultReleaseChangeReasonTypes;
        if (input.Count > 100) throw new PdmRuleException("具体原因最多100项。");
        var categories = new[] { "物料问题", "图纸问题", "设计问题", "客户原因", "其他" };
        var values = input.Select(value => value.Trim()).Distinct(StringComparer.Ordinal).ToArray();
        if (values.Any(value => !PdmSystemSettings.DefaultReleaseChangeReasonTypes.Contains(value)
            && !categories.Any(category => value.StartsWith(category + " / custom-", StringComparison.Ordinal) && value.Length <= 150)))
            throw new PdmRuleException("变更原因编码或分类无效，请刷新后重试。");
        return values;
    }

    private static FormalSupplementPolicies NormalizeFormalSupplementPolicies(FormalSupplementPolicies? input)
    {
        input ??= FormalSupplementPolicies.Default;
        static FormalSupplementPolicy Normalize(FormalSupplementPolicy? policy, string label)
        {
            policy ??= FormalSupplementPolicy.Default;
            if (policy.MaximumCount is < 0 or > 99) throw new PdmRuleException($"{label}正式补充次数必须为0到99，或选择不限次数。");
            if (policy.ValidDays is < 1 or > 3650) throw new PdmRuleException($"{label}正式补充有效期必须为1到3650天，或选择不限时间。");
            return policy;
        }
        return new FormalSupplementPolicies(Normalize(input.Standard, "标准件BOM"), Normalize(input.Electrical, "电气件BOM"));
    }

    private static string FormalSupplementPolicySummary(FormalSupplementPolicy policy) =>
        $"{(policy.MaximumCount.HasValue ? $"{policy.MaximumCount}次" : "不限次数")}，{(policy.ValidDays.HasValue ? $"{policy.ValidDays}天" : "不限时间")}";

    private static MaterialCodeApprovalSettings NormalizeMaterialCodeApproval(MaterialCodeApprovalSettings? input)
    {
        var roles = (input?.ApproverRoleCodes ?? MaterialCodeApprovalSettings.Default.ApproverRoleCodes)
            .Select(value => value?.Trim() ?? string.Empty).Where(value => value.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (roles.Length == 0) throw new PdmRuleException("料号审批至少需要一个标准化角色。");
        return new MaterialCodeApprovalSettings(Math.Max(1, input?.Version ?? 1), roles);
    }

    private static readonly ReleaseChangeReasonSelection[] ReleaseChangeReasonCatalog =
    [
        new("FormalSupplement", "FormalSupplement", "正式补充", "正式补充"),
        new("MaterialIssue", "LeadTimeUnsatisfied", "物料问题", "交期不满足"),
        new("MaterialIssue", "OrderedLate", "物料问题", "物料下单晚"),
        new("MaterialIssue", "WrongMaterial", "物料问题", "买错物料"),
        new("MaterialIssue", "MissedPurchase", "物料问题", "物料漏买"),
        new("DrawingIssue", "DrawingMissing", "图纸问题", "图纸漏下"),
        new("DrawingIssue", "DrawingError", "图纸问题", "图纸错误"),
        new("DesignIssue", "DesignChange", "设计问题", "设计变更"),
        new("DesignIssue", "DesignError", "设计问题", "设计错误"),
        new("CustomerReason", "RequirementChanged", "客户原因", "客户需求变更"),
        new("CustomerReason", "IncorrectInput", "客户原因", "客户信息输入错误"),
        new("CustomerReason", "ConfirmationDelayed", "客户原因", "客户未及时确认"),
        new("CustomerReason", "ProductNotProvided", "客户原因", "客户未及时提供产品")
    ];

    private sealed record NormalizedReleaseDescription(string Text, IReadOnlyList<ReleaseChangeReasonSelection> Selections);

    private static void RequireSeparatePlannedOutsideReason(IReadOnlyList<ReleaseChangeReasonSelection> selections)
    {
        if (selections.Count > 1 && selections.Any(PlannedOutsideReleaseProjection.IsPlannedOutsideReason))
            throw new PdmRuleException("每个计划外发布包只能选择一个计划外原因。请按原因分别选择物料并分批发布。");
    }

    private static string ReleaseChangeReasonDisplay(ReleaseChangeReasonSelection selection) =>
        selection.CategoryCode == "FormalSupplement" ? "正式补充"
        : selection.CategoryCode == "Other" && selection.ReasonCode == "Other" ? $"其他 / {selection.Detail}"
        : $"{selection.Category} / {selection.Reason}";

    private static NormalizedReleaseDescription NormalizeScopedReleaseDescription(string? input, ReleaseScope scope, IReadOnlyList<string> configuredReasonTypes, IReadOnlyDictionary<string, string>? labels = null)
    {
        var value = input?.Trim() ?? string.Empty;
        if (IsSupplementScope(scope))
        {
            var selected = value.Split('；', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            if (selected.Length == 0) throw new PdmRuleException("请至少选择一种变更原因。");
            var normalized = new List<ReleaseChangeReasonSelection>();
            foreach (var reason in selected)
            {
                if (string.Equals(reason, "其他", StringComparison.OrdinalIgnoreCase))
                    throw new PdmRuleException("选择“其他”时必须填写具体原因。");
                if (reason.StartsWith("其他 / custom-", StringComparison.Ordinal))
                {
                    if (!configuredReasonTypes.Contains(reason)) throw new PdmRuleException("该变更原因已移除，请刷新后重新选择。");
                    normalized.Add(new ReleaseChangeReasonSelection("Other", reason[5..], "其他",
                        labels?.GetValueOrDefault(reason) ?? PdmSystemSettings.OtherReleaseReasonDefaults.GetValueOrDefault(reason) ?? reason[5..]));
                    continue;
                }
                if (reason.StartsWith("其他 / ", StringComparison.OrdinalIgnoreCase))
                {
                    if (!configuredReasonTypes.Contains("其他")) throw new PdmRuleException("该变更原因已移除，请刷新后重新选择。");
                    var detail = reason[5..].Trim();
                    if (detail.Length == 0) throw new PdmRuleException("选择“其他”时必须填写具体原因。");
                    if (detail.Length > 200) throw new PdmRuleException("其他原因不能超过200个字符。");
                    if (detail.Contains('；')) throw new PdmRuleException("其他原因不能包含分号。");
                    normalized.Add(new ReleaseChangeReasonSelection("Other", "Other", "其他", "其他", detail));
                    continue;
                }
                var catalogItem = ReleaseChangeReasonCatalog.FirstOrDefault(item =>
                    string.Equals(ReleaseChangeReasonDisplay(item), reason, StringComparison.OrdinalIgnoreCase));
                if (catalogItem is not null && !configuredReasonTypes.Contains(ReleaseChangeReasonDisplay(catalogItem)))
                    throw new PdmRuleException("该变更原因已移除，请刷新后重新选择。");
                if (catalogItem is null)
                {
                    var custom = configuredReasonTypes.FirstOrDefault(key => key.Contains(" / custom-", StringComparison.Ordinal)
                        && (key == reason || labels is not null && labels.TryGetValue(key, out var label) && reason == key.Split(" / ")[0] + " / " + label));
                    if (custom is not null)
                    {
                        var parts = custom.Split(" / ", 2);
                        var categoryCode = parts[0] switch { "物料问题" => "MaterialIssue", "图纸问题" => "DrawingIssue", "设计问题" => "DesignIssue", _ => "CustomerReason" };
                        normalized.Add(new ReleaseChangeReasonSelection(categoryCode, parts[1], parts[0], labels?.GetValueOrDefault(custom) ?? parts[1]));
                        continue;
                    }
                    if (ReleaseChangeReasonCatalog.Any(item => string.Equals(item.Category, reason, StringComparison.OrdinalIgnoreCase)))
                        throw new PdmRuleException($"请选择“{reason}”分类下的具体原因。");
                    throw new PdmRuleException($"变更原因“{reason}”不是有效的具体原因，请刷新后重试。");
                }
                normalized.Add(catalogItem);
            }
            normalized = normalized
                .DistinctBy(item => $"{item.CategoryCode}|{item.ReasonCode}|{item.Detail}", StringComparer.OrdinalIgnoreCase)
                .ToList();
            RequireSeparatePlannedOutsideReason(normalized);
            var text = string.Join('；', normalized.Select(ReleaseChangeReasonDisplay));
            if (text.Length > 1000) throw new PdmRuleException("变更原因合计不能超过1000个字符。");
            return new NormalizedReleaseDescription(text, normalized);
        }
        if (value.Length > 500) throw new PdmRuleException("备注不能超过500个字符。");
        return new NormalizedReleaseDescription(value, []);
    }

    private static ReleaseApprovalSettings NormalizeApprovalWorkflows(ReleaseApprovalSettings? input, ReleaseApprovalSettings current)
    {
        current = ReleaseApprovalSettings.UseOrganizationHierarchy(current);
        if (input is not null)
            input = input with { Standard = input.Standard ?? current.Standard, NonStandard = input.NonStandard ?? current.NonStandard,
                ElectricalDrawing = input.ElectricalDrawing ?? current.ElectricalDrawing,
                PlannedOutsidePurchase = input.PlannedOutsidePurchase ?? current.PlannedOutsidePurchase };
        input = ReleaseApprovalSettings.UseOrganizationHierarchy(input ?? current);
        var timing = input.ReviewTimingOr(current.ReviewTiming);
        if (!timing.IsValid())
            throw new PdmRuleException($"发布审核时长须填写 0 到 {ReleaseReviewTiming.MaximumSeconds} 秒，最多三位小数。");
        ApprovalWorkflowTemplate Normalize(
            ApprovalWorkflowTemplate template,
            ApprovalWorkflowTemplate currentTemplate,
            string code,
            string name,
            ApprovalStage[] stages,
            ApprovalAssigneeSource[] sources,
            bool configurable = false)
        {
            var maximumSteps = code == ExpenseWorkflowDefaults.UnifiedCode ? ExpenseWorkflowDefaults.MaximumSteps : 6;
            if (configurable && (template.Steps.Count < 2 || template.Steps.Count > maximumSteps))
                throw new PdmRuleException($"{name}必须包含提交人自检和至少1个审批节点，最多{maximumSteps}个节点。");
            if (!configurable && template.Steps.Count != stages.Length)
                throw new PdmRuleException($"{name}必须包含{stages.Length}个审批节点。");
            if (configurable && (template.Steps[0].Stage != stages[0] || template.Steps[0].AssigneeSource != ApprovalAssigneeSource.Submitter))
                throw new PdmRuleException($"{name}第1个节点必须为提交人自检。");
            if (template.Steps.Select(step => step.Stage).Distinct().Count() != template.Steps.Count)
                throw new PdmRuleException($"{name}不能包含重复的审批岗位。");
            var steps = template.Steps.Select((step, index) =>
            {
                if (configurable)
                {
                    if (step.Stage is not (ApprovalStage.MechanicalEngineer or ApprovalStage.MainDesigner or ApprovalStage.MechanicalSupervisor
                        or ApprovalStage.HardwareEngineer or ApprovalStage.HardwareSupervisor or ApprovalStage.StandardizationSupervisor)
                        && !(code == ExpenseWorkflowDefaults.UnifiedCode && step.Stage is >= ApprovalStage.ExpenseReview1 and <= ApprovalStage.ExpenseReview20))
                        throw new PdmRuleException($"{name}第{index + 1}个节点的审批岗位无效。");
                    if (index > 0 && step.AssigneeSource is not (ApprovalAssigneeSource.Role or ApprovalAssigneeSource.DepartmentMembers or ApprovalAssigneeSource.ParallelDepartments or ApprovalAssigneeSource.ProjectDesignLead
                        or ApprovalAssigneeSource.PrimaryUnitManager or ApprovalAssigneeSource.ParentUnitManager
                        or ApprovalAssigneeSource.FixedUser or ApprovalAssigneeSource.FixedUnitManager)
                        && !(code.StartsWith("expense-", StringComparison.Ordinal) && step.AssigneeSource == ApprovalAssigneeSource.ProjectExecutionUnitManager))
                        throw new PdmRuleException($"{name}第{index + 1}个节点的审批人来源无效。");
                    if (step.AssigneeSource == ApprovalAssigneeSource.Role && !(step.RoleCodes?.Any(code => !string.IsNullOrWhiteSpace(code)) ?? false))
                        throw new PdmRuleException($"{name}第{index + 1}个节点请至少选择一个审批角色。");
                    if (code == "material-code-application" && (step.AssigneeSource == ApprovalAssigneeSource.ProjectDesignLead
                        || step.CopyOnApproval?.Recipients?.Any(recipient => recipient.Source is "ProjectRole" or "ProjectMembers") == true))
                        throw new PdmRuleException("料号申请的审批和抄送请使用公司人员、角色或部门配置。");
                    if (step.AssigneeSource == ApprovalAssigneeSource.ParallelDepartments) ApprovalNodeRules.ValidateParallel(step.ParallelDepartments);
                    if (step.AssigneeSource == ApprovalAssigneeSource.FixedUser && string.IsNullOrWhiteSpace(step.FixedAssignee))
                        throw new PdmRuleException($"{name}第{index + 1}个节点请选择指定人员。");
                    if (step.AssigneeSource is (ApprovalAssigneeSource.FixedUnitManager or ApprovalAssigneeSource.DepartmentMembers) && (!step.FixedUnitId.HasValue || step.FixedUnitId == Guid.Empty))
                        throw new PdmRuleException($"{name}第{index + 1}个节点请选择指定部门。");
                }
                else if (step.Stage != stages[index] || step.AssigneeSource != sources[index])
                    throw new PdmRuleException($"{name}第{index + 1}个节点的岗位来源不允许修改。");
                return step with {
                    Name = RequiredComment(step.Name, "节点名称"),
                    SelfReviewRoleCodes = step.SelfReviewRoleCodes is { Count: > 0 } peers
                        ? peers.Select(value => !string.IsNullOrWhiteSpace(value) ? value.Trim()
                            : throw new PdmRuleException("请选择有效的同岗互审角色。")).Distinct(StringComparer.OrdinalIgnoreCase).ToArray() : null,
                    ParallelDepartments = configurable && index > 0 && step.AssigneeSource == ApprovalAssigneeSource.ParallelDepartments ? step.ParallelDepartments : null,
                    FixedAssignee = configurable && step.AssigneeSource == ApprovalAssigneeSource.FixedUser ? step.FixedAssignee!.Trim() : null,
                    Policy = configurable && index > 0 ? step.AssigneeSource == ApprovalAssigneeSource.ParallelDepartments ? (step.Policy ?? new()) with { DisableTransfer = true } : step.Policy : null,
                    CopyOnApproval = configurable && index > 0 ? ApprovalNodeCopies.Normalize(step.CopyOnApproval) : null,
                    EmptyFallbackUser = configurable && step.AssigneeSource is (ApprovalAssigneeSource.Role or ApprovalAssigneeSource.DepartmentMembers) ? NullIfWhiteSpace(step.EmptyFallbackUser) : null,
                    ConditionRole = configurable && index > 0 ? NullIfWhiteSpace(step.ConditionRole) : null,
                    UnlessRole = configurable && index > 0 && !string.IsNullOrWhiteSpace(step.ConditionRole) && step.UnlessRole,
                    AmountGreaterThan = configurable && index > 0 && code.StartsWith("expense-") && step.Conditions is null ? step.AmountGreaterThan : null,
                    Conditions = configurable && index > 0 ? ApprovalConditionRules.Normalize(step.Conditions, code) : null,
                    FixedUnitId = configurable && step.AssigneeSource is (ApprovalAssigneeSource.FixedUnitManager or ApprovalAssigneeSource.DepartmentMembers) ? step.FixedUnitId : null,
                    RequireAllApprovers = configurable && step.AssigneeSource is (ApprovalAssigneeSource.Role or ApprovalAssigneeSource.DepartmentMembers) && step.RequireAllApprovers,
                    RoleCodes = configurable && step.AssigneeSource == ApprovalAssigneeSource.Role
                        ? step.RoleCodes!.Where(code => !string.IsNullOrWhiteSpace(code)).Select(code => code.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToArray() : null
                };
            }).ToArray();
            var emergencyRoles = (template.EmergencyRoleCodes ?? currentTemplate.EmergencyRoleCodes)?.Where(value => !string.IsNullOrWhiteSpace(value)).Select(value => value.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            var layout = configurable ? ApprovalFlowGraph.Normalize(template with { Steps = steps, Code = code }) : null;
            ElectricalApprovalPolicy.Validate(template with { Steps = steps, Code = code, Layout = layout });
            var changed = JsonSerializer.Serialize(steps) != JsonSerializer.Serialize(currentTemplate.Steps)
                || JsonSerializer.Serialize(layout) != JsonSerializer.Serialize(currentTemplate.Layout)
                || JsonSerializer.Serialize(emergencyRoles) != JsonSerializer.Serialize(currentTemplate.EmergencyRoleCodes);
            return new ApprovalWorkflowTemplate(code, name, changed ? currentTemplate.Version + 1 : currentTemplate.Version, steps) { EmergencyRoleCodes = emergencyRoles, Layout = layout };
        }

        return new ReleaseApprovalSettings(
            Normalize(input.Mechanical, current.Mechanical, "mechanical-release", "机械发布审批",
                [ApprovalStage.MechanicalEngineer, ApprovalStage.MainDesigner, ApprovalStage.MechanicalSupervisor],
                [ApprovalAssigneeSource.Submitter, ApprovalAssigneeSource.ProjectDesignLead, ApprovalAssigneeSource.PrimaryUnitManager]),
            NormalizeElectrical(input.Electrical, current.Electrical),
            UserRole.BusinessUnitManager.ToString(),
            Normalize(input.ValidationPlan ?? input.Mechanical, current.ValidationPlan ?? ReleaseApprovalSettings.Default.ValidationPlan!, "validation-plan", "验证计划审批",
                [ApprovalStage.MechanicalEngineer], [], configurable: true),
            Normalize(input.Standard!, current.Standard!, "standard-release", "标准件BOM审批",
                [ApprovalStage.MechanicalEngineer], [], configurable: true),
            Normalize(input.NonStandard!, current.NonStandard!, "nonstandard-release", "非标件BOM与图纸审批",
                [ApprovalStage.MechanicalEngineer], [], configurable: true),
            input.MaterialCodeApplication is null && current.MaterialCodeApplication is null ? null
                : Normalize(input.MaterialCodeApplication ?? current.MaterialCodeApplication!, current.MaterialCodeApplication ?? MaterialCodeWorkflowDefaults.Template(),
                    "material-code-application", "料号申请审批", [ApprovalStage.MechanicalEngineer], [], configurable: true))
        {
            ReviewTiming = timing,
            ElectricalDrawing = NormalizeElectrical(input.ElectricalDrawing!, current.ElectricalDrawing!),
            PlannedOutsidePurchase = Normalize(input.PlannedOutsidePurchase!, current.PlannedOutsidePurchase!,
                ReleaseApprovalSettings.PlannedOutsidePurchaseCode, ReleaseApprovalSettings.PlannedOutsidePurchaseName,
                [ApprovalStage.MechanicalEngineer], [], configurable: true),
            Expense = NormalizeUnifiedExpense(input.Expense ?? current.Expense),
            ExpenseProcurement = input.Expense is not null || current.Expense is not null ? current.ExpenseProcurement : NormalizeExpense(input.ExpenseProcurement ?? current.ExpenseProcurement, current.ExpenseProcurement, false),
            ExpenseSupplyChain = input.Expense is not null || current.Expense is not null ? current.ExpenseSupplyChain : NormalizeExpense(input.ExpenseSupplyChain ?? current.ExpenseSupplyChain, current.ExpenseSupplyChain, true)
        };

        ApprovalWorkflowTemplate NormalizeElectrical(ApprovalWorkflowTemplate template, ApprovalWorkflowTemplate previous)
        {
            var normalized = Normalize(template, previous, previous.Code, previous.Name,
                [ApprovalStage.HardwareEngineer], [], configurable: true);
            if (!ElectricalReleaseWorkflow.IsTwoStep(normalized))
                throw new PdmRuleException("电气发布须依次配置发布人员自审和标准化主管终审。");
            ElectricalApprovalPolicy.Validate(normalized);
            return normalized;
        }

        ApprovalWorkflowTemplate? NormalizeUnifiedExpense(ApprovalWorkflowTemplate? template)
        {
            if (template is null) return null;
            var previous = ExpenseWorkflowDefaults.Unified(current, true)!;
            if (template.Layout is null) throw new PdmRuleException("费用审批请使用流程图配置审核节点和条件分支。");
            var normalized = Normalize(template, previous, ExpenseWorkflowDefaults.UnifiedCode, "费用审批", [ApprovalStage.MechanicalEngineer], [], configurable: true);
            return normalized with { EmergencyRoleCodes = [], ExpenseDepartmentIds = previous.ExpenseDepartmentIds };
        }

        ApprovalWorkflowTemplate? NormalizeExpense(ApprovalWorkflowTemplate? template, ApprovalWorkflowTemplate? previous, bool supplyChain)
        {
            if (template is null) return null;
            var defaults = ExpenseWorkflowDefaults.Create(supplyChain);
            if (template.Steps.Any(step => step.AmountGreaterThan < 0)) throw new PdmRuleException("费用审批的金额条件不能小于0。");
            var normalized = Normalize(template, previous ?? defaults, defaults.Code, defaults.Name,
                [ApprovalStage.MechanicalEngineer], [], configurable: true);
            return normalized with { EmergencyRoleCodes = [], ExpenseDepartmentId = previous?.ExpenseDepartmentId
                ?? (previous ?? template).Steps.Skip(1).Select(step => step.FixedUnitId).FirstOrDefault(id => id.HasValue) };
        }
    }

    private async Task ValidateApprovalWorkflowTargetsAsync(ReleaseApprovalSettings settings, CancellationToken cancellationToken)
    {
        var flows = new[] { settings.Standard!, settings.NonStandard!, settings.Electrical, settings.ElectricalDrawing, settings.PlannedOutsidePurchase, settings.ValidationPlan!, settings.MaterialCodeApplication,
            settings.Expense, settings.Expense is null ? settings.ExpenseProcurement : null, settings.Expense is null ? settings.ExpenseSupplyChain : null }.Where(flow => flow is not null).Select(flow => flow!).ToArray();
        var allowedRoles = (await repository.GetRolePermissionDirectoryAsync(cancellationToken)).Roles.Select(item => item.Role).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var parallelDepartments = flows.SelectMany(f => f.Steps).SelectMany(s => s.ParallelDepartments ?? []).ToArray();
        if (parallelDepartments.Length > 0)
        {
            var units = (await repository.GetOrganizationDirectoryAsync(cancellationToken)).Units;
            if (parallelDepartments.Any(d => !units.Any(u => u.Id == d.UnitId && u.IsActive && (TenantContext.CompanyId is null || u.OrganizationId == TenantContext.CompanyId))))
                throw new PdmRuleException("并行审批部门不存在、已停用或不属于当前公司。");
        }
        foreach (var copy in flows.SelectMany(flow => flow.Steps).Select(step => step.CopyOnApproval).Where(copy => copy?.Recipients is not null))
            await ApprovalCopyRecipients.ValidateAsync(repository, copy!.Recipients!, TenantContext.CompanyId, cancellationToken);
        if (flows.Any(flow => ApprovalFlowGraph.Rules(flow.Layout).Any(rule => rule.Field == "SubmitterRole" && rule.Value is not null && !allowedRoles.Contains(rule.Value)))
            || flows.Any(flow => flow.Steps.Any(step => step.ConditionRole is not null && !allowedRoles.Contains(step.ConditionRole)
                || step.Conditions?.Rules.Any(rule => rule.Field == "SubmitterRole" && rule.Value is not null && !allowedRoles.Contains(rule.Value)) == true)) ||
            flows.SelectMany(flow => (flow.EmergencyRoleCodes ?? []).Concat(flow.Steps.SelectMany(step =>
                (step.RoleCodes ?? []).Concat(step.SelfReviewRoleCodes ?? [])))).Any(code => !allowedRoles.Contains(code)))
            throw new PdmRuleException("审批配置包含不存在的角色，请刷新角色列表后重新选择。");
        var targets = flows
            .SelectMany(flow => flow.Steps.Select(step => (Flow: flow.Name, Step: step)))
            .Where(item => item.Step.AssigneeSource is ApprovalAssigneeSource.FixedUser or ApprovalAssigneeSource.FixedUnitManager or ApprovalAssigneeSource.DepartmentMembers).ToArray();
        if (targets.Length == 0) return;
        var directory = await repository.GetOrganizationDirectoryAsync(cancellationToken);
        foreach (var (flow, step) in targets)
        {
            if (step.AssigneeSource == ApprovalAssigneeSource.FixedUser)
            {
                if (!directory.Users.Any(user => user.IsActive && string.Equals(user.Username, step.FixedAssignee, StringComparison.OrdinalIgnoreCase)))
                    throw new PdmRuleException($"{flow}的“{step.Name}”指定人员不存在或已停用，请重新选择。");
                continue;
            }
            var unit = directory.Units.FirstOrDefault(item => item.Id == step.FixedUnitId && item.IsActive)
                ?? throw new PdmRuleException($"{flow}的“{step.Name}”指定部门不存在或已停用，请重新选择。");
            var manager = directory.Managers.FirstOrDefault(item => item.UnitId == unit.Id)?.PrimaryManager;
            if (step.AssigneeSource == ApprovalAssigneeSource.DepartmentMembers) continue;
            if (string.IsNullOrWhiteSpace(manager) || !IsActiveMemberOfOrganization(directory, manager, unit.OrganizationId))
                throw new PdmRuleException($"部门“{unit.Name}”尚未配置有效的主负责人，请先在组织架构中设置负责人。");
        }
    }

    private static BomValidationRules NormalizeBomValidationRules(BomValidationRules? input)
    {
        input ??= BomValidationRules.Default;
        IReadOnlyList<string> Normalize(IReadOnlyList<string> fields, string label, bool requireMaterialCode)
        {
            var normalized = BomValidationFieldCatalog.Normalize(fields);
            var unknown = normalized.FirstOrDefault(field => !BomValidationFieldCatalog.AllFields.Contains(field, StringComparer.OrdinalIgnoreCase));
            if (unknown is not null) throw new PdmRuleException($"{label}BOM包含未知校验字段：{unknown}。");
            var requiredCore = requireMaterialCode
                ? BomValidationFieldCatalog.CoreFields
                : BomValidationFieldCatalog.CoreFields.Where(field => !field.Equals(BomValidationFieldCatalog.DrawingNumber, StringComparison.OrdinalIgnoreCase));
            var missingCore = requiredCore.Where(field => !normalized.Contains(field, StringComparer.OrdinalIgnoreCase)).ToArray();
            if (missingCore.Length > 0)
                throw new PdmRuleException($"{label}BOM不能取消系统基础必填项：{string.Join('、', missingCore.Select(BomValidationFieldCatalog.Label))}。");
            return normalized;
        }

        return new(
            Normalize(input.Standard, "标准件", true),
            Normalize(input.NonStandard, "非标件", false),
            Normalize(input.Electrical, "电气件", true));
    }

    private static void ValidateBomPropertyMappings(PdmSystemSettings settings)
    {
        var mappings = settings.BomPropertyMappings.Where(mapping => mapping.MappingEditable).ToArray();
        if (mappings.Any(mapping =>
                string.IsNullOrWhiteSpace(mapping.PdmPropertyKey)
                || mapping.PdmPropertyKey.Trim().Length > 100
                || string.IsNullOrWhiteSpace(mapping.PdmPropertyName)
                || mapping.PdmPropertyName.Trim().Length > 100
                || string.IsNullOrWhiteSpace(mapping.SolidWorksProperty)
                || mapping.SolidWorksProperty.Trim().Length > 100))
            throw new PdmRuleException("SolidWorks属性名称不能为空且不能超过100个字符。");
    }

    public async Task<RolePermissionDirectory> UpdateRolePermissionsAsync(string targetRoleCode, IReadOnlyList<string> permissionCodes, string actor, UserRole actorRole, CancellationToken cancellationToken)
    {
        await RequirePermissionAsync(actor, actorRole, PermissionCodes.RoleSettingsEdit, cancellationToken);
        var unknown = permissionCodes.Where(code => !RolePermissionCatalog.IsKnown(code)).Distinct(StringComparer.Ordinal).ToArray();
        if (unknown.Length > 0) throw new PdmRuleException($"包含未登记的权限代码：{string.Join('、', unknown)}。");
        var directory = await repository.SetRolePermissionsAsync(targetRoleCode, permissionCodes, cancellationToken);
        var saved = directory.Roles.Single(item => string.Equals(item.Role, targetRoleCode, StringComparison.OrdinalIgnoreCase));
        await AuditAsync(actor, "role.permissions.update", nameof(RoleDefinition), targetRoleCode, $"{saved.Name} · {saved.Permissions.Count}项权限", cancellationToken);
        return directory;
    }

    public async Task<ProjectPermissionSettings> UpdateProjectPermissionSettingsAsync(ProjectPermissionSettings settings, string actor, UserRole role, CancellationToken cancellationToken)
    {
        await RequirePermissionAsync(actor, role, PermissionCodes.ProjectPermissionSettingsEdit, cancellationToken);
        var previous = await repository.GetProjectPermissionSettingsAsync(cancellationToken);
        var usage = await repository.GetProjectPositionUsageAsync(cancellationToken);
        if ((previous.CustomPositions ?? []).Any(item => !(settings.CustomPositions ?? []).Any(current => current.Key == item.Key) && usage.GetValueOrDefault(item.Key) > 0))
            throw new PdmRuleException("该岗位仍被项目使用，请先调整项目分工；可停用岗位并保留历史记录。");
        ProjectPermissionSettings saved;
        try { saved = await repository.UpdateProjectPermissionSettingsAsync(settings.Normalize(), cancellationToken); }
        catch (ArgumentException error) { throw new PdmRuleException(error.Message); }
        await AuditAsync(actor, "project.permissions.update", nameof(ProjectPermissionSettings), "project-permissions",
            string.Join('；', saved.Rules.Select(rule => $"{rule.Key}:{string.Join(',', rule.Value)}")), cancellationToken);
        return saved;
    }

    public async Task<RolePermissionDirectory> CreateRoleAsync(string name, string description, string sourceRoleCode, string actor, UserRole actorRole, CancellationToken cancellationToken)
    {
        await RequirePermissionAsync(actor, actorRole, PermissionCodes.RoleSettingsEdit, cancellationToken);
        name = name?.Trim() ?? string.Empty;
        description = description?.Trim() ?? string.Empty;
        sourceRoleCode = sourceRoleCode?.Trim() ?? string.Empty;
        if (name.Length is < 1 or > 80) throw new PdmRuleException("角色名称不能为空且不能超过80个字符。");
        if (description.Length > 300) throw new PdmRuleException("角色说明不能超过300个字符。");
        if (string.IsNullOrWhiteSpace(sourceRoleCode)) throw new PdmRuleException("请选择复制来源角色。");
        var directory = await repository.CreateRoleAsync(name, description, sourceRoleCode, cancellationToken);
        var saved = directory.Roles.Single(item => string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase) && !item.IsSystem);
        await AuditAsync(actor, "role.create", nameof(RoleDefinition), saved.Role, $"{saved.Name} · 复制自{sourceRoleCode}", cancellationToken);
        return directory;
    }

    public async Task<RolePermissionDirectory> DeleteRoleAsync(string roleCode, string actor, UserRole actorRole, CancellationToken cancellationToken)
    {
        await RequirePermissionAsync(actor, actorRole, PermissionCodes.RoleSettingsEdit, cancellationToken);
        var directory = await repository.GetRolePermissionDirectoryAsync(cancellationToken);
        var role = directory.Roles.SingleOrDefault(item => string.Equals(item.Role, roleCode, StringComparison.OrdinalIgnoreCase))
            ?? throw new PdmNotFoundException("角色不存在。");
        var saved = await repository.DeleteRoleAsync(role.Role, cancellationToken);
        await AuditAsync(actor, "role.delete", nameof(RoleDefinition), role.Role, role.Name, cancellationToken);
        return saved;
    }

    public async Task<UserAccount> CreateManagedUserAsync(CreateManagedUserCommand command, string actor, UserRole actorRole, CancellationToken cancellationToken)
    {
        await RequirePermissionAsync(actor, actorRole, PermissionCodes.OrganizationSettingsManage, cancellationToken);
        await RequirePermissionAsync(actor, actorRole, PermissionCodes.RoleSettingsEdit, cancellationToken);
        var username = NormalizeUsername(command.Username);
        var displayName = NormalizeDisplayName(command.DisplayName);
        if (await repository.FindUserAsync(username, cancellationToken) is not null) throw new PdmConflictException("用户名已经存在。");
        var targetRoles = await FindRolesAsync(command.RoleCodes ?? [command.RoleCode], cancellationToken);
        var targetRole = targetRoles[0];
        var directory = await repository.GetOrganizationDirectoryAsync(cancellationToken);
        var companyId = ResolveManagedCompany(command.CompanyId, directory);
        var accessibleCompanyIds = NormalizeAccessibleCompanies(command.AccessibleCompanyIds, companyId, directory);
        if ((command.CrossCompanyView || accessibleCompanyIds.Length > 0) && TenantContext.Current?.IsPlatformAdministrator != true)
            throw new UnauthorizedAccessException("只有平台管理员可以配置跨公司权限。");
        var crossCompanyView = command.CrossCompanyView && accessibleCompanyIds.Length > 0;
        var roleCodes = targetRoles.Select(role => role.Role).ToArray();
        var userId = Guid.NewGuid();
        // 同名账号重新创建时，既有设备的旧登录票据必须保持失效。
        var initialTokenVersion = ((BitConverter.ToInt64(userId.ToByteArray()) & long.MaxValue) >> 1) | 1L;
        var user = new UserAccount(userId, username, displayName, command.PasswordHash, targetRole.BaseRole, command.IsActive,
            TokenVersion: initialTokenVersion, RoleCode: targetRole.Role, CompanyId: companyId, CrossCompanyView: crossCompanyView,
            RoleCodes: roleCodes);
        var managedActor = new ManagedUserEditActor(actor, UserAccountAdministration.ManagedCompanyId)
            { Scope = new(companyId, crossCompanyView, accessibleCompanyIds) };
        await repository.CreateManagedAccountAsync(user, managedActor, cancellationToken);
        await AuditAsync(actor, "user.create", nameof(UserAccount), username, $"{displayName} · {string.Join('、', targetRoles.Select(role => role.Name))} · {(command.IsActive ? "启用" : "停用")}", cancellationToken);
        return await repository.FindUserAsync(username, cancellationToken) ?? user;
    }

    public async Task<UserAccount> UpdateManagedUserAsync(UpdateManagedUserCommand command, string actor, UserRole actorRole, CancellationToken cancellationToken)
    {
        await RequirePermissionAsync(actor, actorRole, PermissionCodes.OrganizationSettingsManage, cancellationToken);
        await RequirePermissionAsync(actor, actorRole, PermissionCodes.RoleSettingsEdit, cancellationToken);
        var username = NormalizeUsername(command.Username);
        var displayName = NormalizeDisplayName(command.DisplayName);
        var current = await repository.FindUserAsync(username, cancellationToken) ?? throw new PdmNotFoundException("用户不存在。");
        var targetRoles = await FindRolesAsync(command.RoleCodes ?? [command.RoleCode], cancellationToken);
        var targetRole = targetRoles[0];
        var roleCodes = targetRoles.Select(role => role.Role).ToArray();
        if (string.Equals(actor, username, StringComparison.OrdinalIgnoreCase) && (!command.IsActive || !RoleSetsEqual(roleCodes, current.EffectiveRoleCodes)))
            throw new PdmRuleException("不能停用当前登录账号或修改其系统角色。");
        var directory = await repository.GetOrganizationDirectoryAsync(cancellationToken);
        var companyId = ResolveManagedCompany(command.CompanyId == Guid.Empty ? current.CompanyId ?? Guid.Empty : command.CompanyId, directory);
        ManagedAccountCompanyScope? scope = null;
        if (TenantContext.Current?.IsPlatformAdministrator == true)
        {
            var accessibleCompanyIds = NormalizeAccessibleCompanies(command.AccessibleCompanyIds, companyId, directory);
            scope = new(companyId, command.CrossCompanyView && accessibleCompanyIds.Length > 0, accessibleCompanyIds);
        }
        else if (command.CrossCompanyView || command.AccessibleCompanyIds?.Any(id => id != companyId) == true)
        {
            var existing = await repository.GetUserCompanyScopeAsync(username, cancellationToken);
            if (existing is null || existing.CrossCompanyView != command.CrossCompanyView
                || !existing.AccessibleCompanyIds.Where(id => id != companyId).ToHashSet().SetEquals((command.AccessibleCompanyIds ?? []).Where(id => id != companyId)))
                throw new UnauthorizedAccessException("当前账号无权更改用户的跨公司授权。");
        }
        var saved = await repository.UpdateUserAsync(username, displayName, targetRole.BaseRole, targetRole.Role, roleCodes,
            command.IsActive, cancellationToken, new ManagedUserEditActor(actor, UserAccountAdministration.ManagedCompanyId) { Scope = scope });
        await AuditAsync(actor, "user.update", nameof(UserAccount), username, $"{displayName} · {string.Join('、', targetRoles.Select(role => role.Name))} · {(command.IsActive ? "启用" : "停用")}", cancellationToken);
        return saved;
    }

    public async Task<UserAccount> ResetManagedUserPasswordAsync(string username, string passwordHash, string actor, UserRole actorRole, CancellationToken cancellationToken)
    {
        await RequirePermissionAsync(actor, actorRole, PermissionCodes.OrganizationSettingsManage, cancellationToken);
        username = NormalizeUsername(username);
        if (string.Equals(actor, username, StringComparison.OrdinalIgnoreCase)) throw new PdmRuleException("请在个人设置中修改当前账号密码。");
        var saved = await repository.ResetManagedPasswordAsync(username, passwordHash,
            new(actor, UserAccountAdministration.ManagedCompanyId), cancellationToken);
        await AuditAsync(actor, "user.password.reset", nameof(UserAccount), username, "管理员重置为初始密码", cancellationToken);
        return saved;
    }

    public async Task<ProjectOrganization> SaveProjectOrganizationAsync(SaveProjectOrganizationCommand command, string actor, UserRole role, CancellationToken cancellationToken)
    {
        await RequirePermissionAsync(actor, role, PermissionCodes.OrganizationSettingsManage, cancellationToken);
        if (command.Id is Guid organizationId && TenantContext.Current?.IsPlatformAdministrator != true) RequirePrimaryCompany(organizationId);
        if (command.Id is null && TenantContext.Current?.IsPlatformAdministrator != true)
            throw new UnauthorizedAccessException("只有平台管理员可以创建公司。");
        var name = command.Name?.Trim() ?? string.Empty;
        var projectCode = command.ProjectCompanyCode?.Trim().ToUpperInvariant() ?? string.Empty;
        var modelCode = command.ModelCompanyCode?.Trim().ToUpperInvariant() ?? string.Empty;
        if (name.Length is < 1 or > 200) throw new PdmRuleException("公司名称不能为空且不能超过200个字符。");
        if (projectCode.Length != 1 || !char.IsLetterOrDigit(projectCode[0])) throw new PdmRuleException("项目号公司代码必须是1位字母或数字。");
        if (modelCode.Length is < 1 or > 8 || modelCode.Any(character => !char.IsLetterOrDigit(character)))
            throw new PdmRuleException("设备型号公司代码必须是1到8位字母或数字。");
        var saved = await repository.SaveProjectOrganizationAsync(command with { Name = name, ProjectCompanyCode = projectCode, ModelCompanyCode = modelCode }, cancellationToken);
        await AuditAsync(actor, command.Id is null ? "organization.create" : "organization.update", nameof(ProjectOrganization), saved.Id.ToString(), $"{saved.Name} · {saved.ProjectCompanyCode}/{saved.ModelCompanyCode} · {(saved.IsActive ? "启用" : "停用")}", cancellationToken);
        return saved;
    }

    public async Task<OrganizationUnit> SaveOrganizationUnitAsync(SaveOrganizationUnitCommand command, string actor, UserRole role, CancellationToken cancellationToken)
    {
        await RequirePermissionAsync(actor, role, PermissionCodes.OrganizationSettingsManage, cancellationToken);
        if (TenantContext.Current?.IsPlatformAdministrator != true) RequirePrimaryCompany(command.OrganizationId);
        var directory = await repository.GetOrganizationDirectoryAsync(cancellationToken);
        if (!directory.Organizations.Any(item => item.Id == command.OrganizationId)) throw new PdmRuleException("所属公司不存在。");
        var code = command.Code?.Trim().ToUpperInvariant() ?? string.Empty;
        var name = command.Name?.Trim() ?? string.Empty;
        if (name.Length is < 1 or > 160) throw new PdmRuleException("组织名称不能为空且不能超过160个字符。");
        if (command.CanManufacture && command.Kind != OrganizationUnitKind.BusinessDivision)
            throw new PdmRuleException("只有公司直属部门可以设为制造部门。");
        if (command.ParentUnitId is not null)
        {
            var parent = directory.Units.SingleOrDefault(item => item.Id == command.ParentUnitId);
            if (parent is null || parent.OrganizationId != command.OrganizationId) throw new PdmRuleException("上级组织必须属于同一公司。");
            if (command.Kind == OrganizationUnitKind.BusinessDivision) throw new PdmRuleException("可承接项目的部门必须直接隶属于公司。");
            if (command.Id is not null && IsUnitWithin(directory.Units, parent.Id, command.Id.Value)) throw new PdmRuleException("上级组织不能选择当前组织自身或其下级。");
            var parentCode = parent.Code.Trim().ToUpperInvariant();
            var parentPrefix = $"{parentCode}-";
            if (code.StartsWith(parentPrefix, StringComparison.OrdinalIgnoreCase))
            {
                code = code[parentPrefix.Length..].Trim();
            }
            else if (command.Id is Guid unitId)
            {
                var current = directory.Units.SingleOrDefault(item => item.Id == unitId);
                var currentParent = current?.ParentUnitId is Guid currentParentId
                    ? directory.Units.SingleOrDefault(item => item.Id == currentParentId)
                    : null;
                var currentPrefix = currentParent is null ? string.Empty : $"{currentParent.Code.Trim().ToUpperInvariant()}-";
                if (currentPrefix.Length > 0 && code.StartsWith(currentPrefix, StringComparison.OrdinalIgnoreCase)) code = code[currentPrefix.Length..].Trim();
            }
            if (code.Length == 0) throw new PdmRuleException("本级组织编码不能为空。");
            code = $"{parentPrefix}{code}";
            var proposedDepth = GetOrganizationUnitDepth(directory.Units, parent.Id) + 1;
            var subtreeHeight = command.Id is null ? 1 : GetOrganizationSubtreeHeight(directory.Units, command.Id.Value);
            if (proposedDepth + subtreeHeight - 1 > 10) throw new PdmRuleException("公司下的组织层级不能超过10级。");
        }
        else if (command.Kind != OrganizationUnitKind.BusinessDivision)
        {
            throw new PdmRuleException("部门或团队必须选择上级组织。");
        }
        if (code.Length is < 1 or > 40 || code.Any(character => !char.IsLetterOrDigit(character) && character is not ('-' or '_')))
            throw new PdmRuleException("完整组织编码只能包含字母、数字、短横线和下划线，且不能超过40位。");
        var saved = await repository.SaveOrganizationUnitAsync(command with { Code = code, Name = name }, cancellationToken);
        await AuditAsync(actor, command.Id is null ? "organization-unit.create" : "organization-unit.update", nameof(OrganizationUnit), saved.Id.ToString(), $"{saved.Code} · {saved.Name} · {saved.Kind}", cancellationToken);
        return saved;
    }

    public async Task<OrganizationDirectory> SetOrganizationMembershipsAsync(string username, IReadOnlyList<Guid> unitIds, Guid primaryUnitId, string actor, UserRole role, CancellationToken cancellationToken)
    {
        await RequirePermissionAsync(actor, role, PermissionCodes.OrganizationSettingsManage, cancellationToken);
        username = username?.Trim() ?? string.Empty;
        if (unitIds is null) throw new PdmRuleException("请提供所属组织。");
        var distinctUnitIds = unitIds.Distinct().ToArray();
        var editActor = new ManagedUserEditActor(actor, UserAccountAdministration.ManagedCompanyId);
        if (distinctUnitIds.Length == 0)
        {
            if (primaryUnitId != Guid.Empty) throw new PdmRuleException("清除部门归属时不能保留主部门。");
            var cleared = await repository.SetManagedMembershipsAsync(username, distinctUnitIds, primaryUnitId, editActor, cancellationToken);
            await AuditAsync(actor, "organization.memberships.clear", nameof(OrganizationMembership), username, "清除全部部门归属", cancellationToken);
            return cleared;
        }
        if (!distinctUnitIds.Contains(primaryUnitId)) throw new PdmRuleException("主组织必须包含在所选组织中。");
        var directory = await repository.GetOrganizationDirectoryAsync(cancellationToken);
        if (!directory.Users.Any(user => user.IsActive && string.Equals(user.Username, username, StringComparison.OrdinalIgnoreCase)))
            throw new PdmRuleException("账号不存在或已停用。");
        var units = directory.Units.Where(unit => distinctUnitIds.Contains(unit.Id) && unit.IsActive).ToArray();
        if (units.Length != distinctUnitIds.Length || units.Select(unit => unit.OrganizationId).Distinct().Count() != 1)
            throw new PdmRuleException("人员所属组织必须启用并且属于同一公司。");
        var user = await repository.FindUserAsync(username, cancellationToken) ?? throw new PdmNotFoundException("用户不存在。");
        if (user.CompanyId is Guid companyId && companyId != units[0].OrganizationId) throw new PdmRuleException("组织关系必须属于用户的主公司。");
        if (TenantContext.Current?.IsPlatformAdministrator != true) RequirePrimaryCompany(units[0].OrganizationId);
        var saved = await repository.SetManagedMembershipsAsync(username, distinctUnitIds, primaryUnitId, editActor, cancellationToken);
        await AuditAsync(actor, "organization.memberships.update", nameof(OrganizationMembership), username, $"主组织：{primaryUnitId}；共{distinctUnitIds.Length}个组织", cancellationToken);
        return saved;
    }

    public async Task<OrganizationDirectory> SetOrganizationUnitManagersAsync(Guid unitId, string primaryManager, IReadOnlyList<string> collaborativeManagers, string actor, UserRole role, CancellationToken cancellationToken)
    {
        await RequirePermissionAsync(actor, role, PermissionCodes.OrganizationSettingsManage, cancellationToken);
        primaryManager = primaryManager?.Trim() ?? string.Empty;
        var collaborators = NormalizeUsers(collaborativeManagers).Where(username => !string.Equals(username, primaryManager, StringComparison.OrdinalIgnoreCase)).ToArray();
        var directory = await repository.GetOrganizationDirectoryAsync(cancellationToken);
        var unit = directory.Units.SingleOrDefault(item => item.Id == unitId && item.IsActive)
            ?? throw new PdmRuleException("只能为启用的组织配置负责人。");
        if (TenantContext.Current?.IsPlatformAdministrator != true) RequirePrimaryCompany(unit.OrganizationId);
        if (string.IsNullOrWhiteSpace(primaryManager))
        {
            if (collaborators.Length > 0) throw new PdmRuleException("清除主负责人时不能保留协同负责人。");
            var cleared = await repository.SetOrganizationUnitManagersAsync(unitId, string.Empty, Array.Empty<string>(), cancellationToken);
            await AuditAsync(actor, "organization.managers.clear", nameof(OrganizationUnitManagers), unitId.ToString(), "已清除部门负责人", cancellationToken);
            return cleared;
        }
        var candidates = new[] { primaryManager }.Concat(collaborators).ToArray();
        if (candidates.Any(username => !IsActiveUserAvailableToOrganization(directory, username, unit.OrganizationId)))
            throw new PdmRuleException("部门负责人必须是主公司为当前公司的启用账号。");
        var saved = await repository.SetOrganizationUnitManagersAsync(unitId, primaryManager, collaborators, cancellationToken);
        await AuditAsync(actor, "organization.managers.update", nameof(OrganizationUnitManagers), unitId.ToString(), $"主负责人：{primaryManager}；协同：{string.Join('、', collaborators)}", cancellationToken);
        return saved;
    }

    public async Task<Project> SetProjectExecutionUnitAsync(Guid projectId, Guid executionUnitId, string actor, UserRole role, CancellationToken cancellationToken)
    {
        await RequirePermissionAsync(actor, role, PermissionCodes.ProjectExecutionAssign, cancellationToken);
        var project = await repository.FindProjectAsync(projectId, cancellationToken) ?? throw new PdmNotFoundException("项目不存在。");
        if (project.ParentProjectId is not null) throw new PdmRuleException("执行事业部只能在主项目上配置。");
        var directory = await repository.GetOrganizationDirectoryAsync(cancellationToken);
        var unit = directory.Units.SingleOrDefault(item => item.Id == executionUnitId && item.IsActive
            && item.Kind == OrganizationUnitKind.BusinessDivision && item.CanManufacture)
            ?? throw new PdmRuleException("承接部门不存在、未启用或未设为制造部门。");
        if (project.OrganizationId != unit.OrganizationId) throw new PdmRuleException("执行事业部必须属于项目公司。");
        await ProjectPermissionPolicy.RequireAsync(repository, projectId, actor, role, PermissionCodes.ProjectExecutionAssign, cancellationToken);
        if (project.ExecutionUnitId == executionUnitId) return project;
        var saved = await repository.SetProjectExecutionUnitAsync(projectId, executionUnitId, actor, cancellationToken);
        await ProjectAssignmentNotifications.AssignedAsync(repository, project, saved, directory, timeProvider.GetUtcNow(), cancellationToken);
        await AuditAsync(actor, "project.execution-unit.update", nameof(Project), project.Id.ToString(), $"{project.Code} · {unit.Name}；原项目分工已清空", cancellationToken);
        return saved;
    }

    public async Task<Project> UpdateProjectDetailsAsync(Guid projectId, UpdateProjectDetailsCommand command, string actor, UserRole role, CancellationToken cancellationToken)
    {
        await RequirePermissionAsync(actor, role, PermissionCodes.ProjectEdit, cancellationToken);
        await ProjectPermissionPolicy.RequireAsync(repository, projectId, actor, role, PermissionCodes.ProjectEdit, cancellationToken);
        if (!await repository.HasProjectReadAccessAsync(projectId, actor, role, cancellationToken))
            throw new UnauthorizedAccessException("当前账号无权编辑该项目。");
        var project = await repository.FindProjectAsync(projectId, cancellationToken) ?? throw new PdmNotFoundException("项目不存在。");
        ValidateProjectDetails(command.Name, command.ProjectAlias, command.Quantity);
        if (command.SignedDate == DateOnly.MinValue) throw new PdmRuleException("订单日期无效，请重新选择或清空。");

        if (command.Children is { Count: > 0 } || command.NewChildren is not null)
            return await UpdateProjectFamilyDetailsAsync(project, command, actor, role, cancellationToken);

        if (project.ParentProjectId is null)
        {
            if (command.OrganizationId is null || string.IsNullOrWhiteSpace(command.ProjectTypeCode)
                || command.EquipmentTypeCode is null)
                throw new PdmRuleException("所属公司、项目类型和设备类型不能为空。");

            var options = await repository.GetProjectNumberingOptionsAsync(cancellationToken);
            if (!options.Organizations.Any(item => item.Id == command.OrganizationId && item.IsActive))
                throw new PdmRuleException("所选组织不存在或已停用。");
            if (!options.ProjectTypes.Any(item => string.Equals(item.Code, command.ProjectTypeCode, StringComparison.OrdinalIgnoreCase) && item.IsActive))
                throw new PdmRuleException("所选项目类型不存在或已停用。");
            if (!options.EquipmentTypes.Any(item => item.Code == command.EquipmentTypeCode && item.IsActive))
                throw new PdmRuleException("所选设备类型不存在或已停用。");
            var customer = command.CustomerId is null ? null : await repository.FindCustomerAsync(command.CustomerId.Value, cancellationToken);
            if (command.CustomerId is not null && (customer is null || !customer.IsActive || !string.Equals(customer.SourceSystem, "u9c", StringComparison.OrdinalIgnoreCase)))
                throw new PdmRuleException("所选客户不存在、已停用或不是从U9C同步的数据。");

            var codeWillChange = project.OrganizationId != command.OrganizationId
                || !string.Equals(project.ProjectTypeCode, command.ProjectTypeCode, StringComparison.OrdinalIgnoreCase);
            var numberingWillChange = codeWillChange
                || project.EquipmentTypeCode != command.EquipmentTypeCode
                || customer is not null && !string.Equals(project.CustomerCode, customer.Code, StringComparison.OrdinalIgnoreCase)
                || project.Quantity != command.Quantity;
            if (numberingWillChange)
            {
                var tree = (await repository.ListProjectsAsync(cancellationToken))
                    .Where(item => item.Id == project.Id || item.RootProjectId == project.Id)
                    .ToArray();
                if (codeWillChange)
                {
                    foreach (var item in tree)
                        if ((await repository.ListDocumentsAsync(item.Id, cancellationToken)).Count > 0)
                            throw new PdmConflictException("项目或子项目已有受控图档，不能修改所属公司或项目类型。请在图档入库前完成编号调整。");
                }
                if (command.Quantity < project.Quantity && (await repository.ListDocumentsAsync(project.Id, cancellationToken)).Count > 0)
                    throw new PdmConflictException("项目已有受控图档，不能减少设备数量和序列号。");
                foreach (var item in tree)
                    if ((await repository.ListReleasePackagesAsync(item.Id, cancellationToken)).Count > 0)
                        throw new PdmConflictException("项目或子项目已有审批或发布包，不能修改编号资料。");
            }
        }
        else if (command.Quantity != project.Quantity && (await repository.ListReleasePackagesAsync(project.Id, cancellationToken)).Count > 0)
        {
            throw new PdmConflictException("子项目已有审批或发布包，不能修改数量和序列号。");
        }
        else if (command.Quantity < project.Quantity && (await repository.ListDocumentsAsync(project.Id, cancellationToken)).Count > 0)
        {
            throw new PdmConflictException("子项目已有受控图档，不能减少设备数量和序列号。");
        }

        var normalized = command with
        {
            ProjectTypeCode = NullIfWhiteSpace(command.ProjectTypeCode)?.ToUpperInvariant(),
            Name = command.Name.Trim(),
            ProjectAlias = NullIfWhiteSpace(command.ProjectAlias)
        };
        var saved = await repository.UpdateProjectDetailsAsync(projectId, normalized, cancellationToken);
        await AuditAsync(actor, "project.details.update", nameof(Project), project.Id.ToString(),
            $"{project.Code} → {saved.Code}；{project.DeviceModel ?? "—"} → {saved.DeviceModel ?? "—"}；数量 {project.Quantity} → {saved.Quantity}；{saved.Name}", cancellationToken);
        return saved;
    }

    public async Task<Project> ClaimMainProjectAsync(Guid projectId, string actor, CancellationToken cancellationToken)
    {
        var access = await AuthorizationPolicy.ReadProjectGrantAsync(repository, projectId, actor, cancellationToken);
        if (access is null || !access.Allows(PermissionCodes.ProjectView))
            throw new UnauthorizedAccessException("当前账号无权查看该项目。");
        var project = access.Resource.Project;
        if (project.ParentProjectId is null && !string.IsNullOrWhiteSpace(project.PrimaryProjectManager))
            throw new PdmConflictException("该项目已有项目经理，请刷新后查看。");
        if (!access.Allows(PermissionCodes.ProjectManagerClaim) || project.OrganizationId is not Guid company ||
            project.ExecutionUnitId is not Guid unit)
            throw new UnauthorizedAccessException("仅有认领权限的本公司人员可以认领已分配执行事业部的空缺主项目。");
        var saved = await repository.ClaimMainProjectAsync(projectId, company, unit, actor, cancellationToken);
        await RecordStaffingAsync(project, saved, actor, "project.staffing.claim-self", "本人认领主项目经理", cancellationToken);
        return saved;
    }

    public async Task<Project> SetMainProjectStaffingAsync(Guid projectId, SetMainProjectStaffingCommand command, string actor, UserRole role, CancellationToken cancellationToken)
    {
        var access = await AuthorizationPolicy.ReadProjectGrantAsync(repository, projectId, actor, cancellationToken);
        if (access is null || !access.Allows(ProjectCenterPermissions.Write) || !access.Allows(PermissionCodes.ProjectStaffingManage))
            throw new UnauthorizedAccessException("当前账号没有该主项目的人员配置权限，请核对所管执行单位和项目分工。");
        var (project, directory) = (access.Resource.Project, access.Resource.Directory);
        if (project.ParentProjectId is not null || project.ExecutionUnitId is null) throw new PdmRuleException("请先为主项目分配执行事业部。");
        if (project.OrganizationId is null || !directory.Units.Any(unit => unit.Id == project.ExecutionUnitId
            && unit.OrganizationId == project.OrganizationId && unit.IsActive && unit.Kind == OrganizationUnitKind.BusinessDivision))
            throw new PdmRuleException("执行事业部已停用或不属于该公司，请先重新分配执行事业部。");
        var primary = command.PrimaryProjectManager?.Trim() ?? string.Empty;
        if (!string.Equals(primary, project.PrimaryProjectManager, StringComparison.OrdinalIgnoreCase)
            && !access.Staffing.ReassignPrimaryManager)
            throw new UnauthorizedAccessException(string.Equals(project.PrimaryProjectManager, actor, StringComparison.OrdinalIgnoreCase)
                ? "当前账号没有转让项目经理权限。"
                : "当前账号不能更换主项目经理。请由现任主项目经理转让，或由有权管理该执行单位的人员调整。");
        var designLeads = NormalizeUsers(command.DesignLeads);
        var collaborators = NormalizeUsers(command.CollaborativeProjectManagers).Where(username => !string.Equals(username, primary, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (string.IsNullOrWhiteSpace(primary) || collaborators.Append(primary).Any(username =>
            !IsActiveAccountInCompany(directory, username, project.OrganizationId)))
            throw new PdmRuleException("项目经理和协同项目经理必须是项目所属公司内的启用账号。");
        if (designLeads.Any(username => !IsActiveAccountInCompany(directory, username, project.OrganizationId)))
            throw new PdmRuleException("主设计必须是项目所属公司内的启用账号。");
        var saved = await repository.SetMainProjectStaffingAsync(projectId, new(primary, collaborators, designLeads), actor, cancellationToken);
        await RecordStaffingAsync(project, saved, actor, "project.staffing.update",
            $"项目经理：{primary}；主设计：{string.Join('、', designLeads)}；协同：{string.Join('、', collaborators)}", cancellationToken);
        return saved;
    }

    private async Task RecordStaffingAsync(Project project, Project saved, string actor, string action, string detail, CancellationToken cancellationToken)
    {
        await AuditAsync(actor, action, nameof(Project), project.Id.ToString(), detail, cancellationToken);
        await ProjectActivityFeed.StaffingAsync(repository, project, saved, actor, timeProvider.GetUtcNow(), cancellationToken);
        await ProjectAssignmentNotifications.StaffedAsync(repository, saved, timeProvider.GetUtcNow(), cancellationToken);
    }

    public async Task<Project> SetChildProjectDesignersAsync(Guid projectId, IReadOnlyList<string> designers, string actor, UserRole role, CancellationToken cancellationToken)
    {
        var access = await AuthorizationPolicy.ReadProjectGrantAsync(repository, projectId, actor, cancellationToken);
        if (access is null || !access.Staffing.AssignDesigners)
            throw new UnauthorizedAccessException("当前账号不能分配该项目的设计人员，请核对权限中心的授权范围及主项目的执行事业部。");
        var (project, root, directory) = (access.Resource.Project, access.Resource.Root, access.Resource.Directory);
        var normalized = NormalizeUsers(designers);
        if (root.OrganizationId is null || normalized.Any(username => !IsActiveAccountInCompany(directory, username, root.OrganizationId)))
            throw new PdmRuleException("设计人员必须是项目所属公司内的启用账号。");
        var saved = await repository.SetChildProjectDesignersAsync(projectId, normalized, actor, cancellationToken);
        await AuditAsync(actor, "project.designers.update", nameof(Project), project.Id.ToString(), $"{project.Code} · {(normalized.Length == 0 ? "清空" : string.Join('、', normalized))}", cancellationToken);
        await ProjectActivityFeed.StaffingAsync(repository, project, saved, actor, timeProvider.GetUtcNow(), cancellationToken);
        return saved;
    }

    public async Task<Project> SetProjectPhaseOwnersAsync(Guid projectId, SetProjectPhaseOwnersCommand command, string actor, UserRole role, CancellationToken cancellationToken)
    {
        var access = await AuthorizationPolicy.ReadProjectGrantAsync(repository, projectId, actor, cancellationToken);
        if (access is null || !access.Staffing.ManagePhaseOwners)
            throw new UnauthorizedAccessException("当前账号不能配置该项目的阶段负责人，请核对授权及主项目的执行事业部。");
        var (project, root, directory) = (access.Resource.Project, access.Resource.Root, access.Resource.Directory);

        var positions = ProjectPhasePersonnel.ByKey;
        if (command.PhaseOwners is null) throw new PdmRuleException("请提供要调整的项目岗位。");
        var phase = command.Phase;
        if (phase is not null && (command.PhaseOwners.Count != 1 ||
            !string.Equals(command.PhaseOwners.Keys.Single(), phase, StringComparison.Ordinal) ||
            !positions.TryGetValue(phase, out var selectedPosition) || selectedPosition.Key != phase))
            throw new PdmRuleException("仅可修改指定的一个项目岗位。");
        if (command.ModifySelected && (phase is not null || command.PhaseOwners.Count == 0))
            throw new PdmRuleException("请指定要调整的项目岗位。");
        var requested = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, rawValue) in command.PhaseOwners)
        {
            if (!command.ModifySelected && phase is null && string.IsNullOrWhiteSpace(rawValue)) continue;
            if (!positions.TryGetValue(key.Trim(), out var position)) throw new PdmRuleException("包含未知的项目阶段。");
            var value = string.IsNullOrWhiteSpace(rawValue) ? "" : string.Join('、', NormalizeUsers(rawValue.Split('、')));
            if (!requested.TryAdd(position.Key, value)) throw new PdmRuleException("同一项目岗位请只提交一次。");
        }
        var normalized = requested.Where(item => item.Value.Length > 0)
            .ToDictionary(item => item.Key, item => item.Value, StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in normalized)
        {
            var usesCompanyAccount = positions[key].UsesCompanyAccount;
            if (usesCompanyAccount && project.PhaseOwners.TryGetValue(key, out var previous) && string.Equals(value, previous, StringComparison.OrdinalIgnoreCase)) continue;
            if (value.Split('、').Any(username => usesCompanyAccount
                ? !IsActiveAccountInCompany(directory, username, root.OrganizationId)
                : !IsActiveMemberOfOrganization(directory, username, root.OrganizationId!.Value)))
                throw new PdmRuleException("阶段负责人必须是项目公司内的启用账号。");
        }
        var selectedPhases = phase is not null || command.ModifySelected ? requested.Keys.ToArray() : null;
        var saved = await repository.SetProjectPhaseOwnersAsync(projectId, normalized, actor, cancellationToken, selectedPhases);
        var change = string.Join('；', requested.Select(item => $"{item.Key}:{(item.Value.Length == 0 ? "清空" : item.Value)}"));
        await AuditAsync(actor, "project.phase-owners.update", nameof(Project), project.Id.ToString(), $"{project.Code} · {change}", cancellationToken);
        await ProjectActivityFeed.StaffingAsync(repository, project, saved, actor, timeProvider.GetUtcNow(), cancellationToken);
        return saved;
    }

    public async Task<Project> SetChildProjectManagerAsync(Guid projectId, string projectManager, string actor, UserRole role, CancellationToken cancellationToken)
    {
        var access = await AuthorizationPolicy.ReadProjectGrantAsync(repository, projectId, actor, cancellationToken);
        if (access is null || !access.Staffing.AssignChildProjectManager)
            throw new UnauthorizedAccessException("当前账号不能配置该子项目的负责人。");
        var (child, root) = (access.Resource.Project, access.Resource.Root);

        var normalized = projectManager?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(normalized) || child.OrganizationId != root.OrganizationId
            || !IsActiveAccountInCompany(access.Resource.Directory, normalized, root.OrganizationId))
            throw new PdmRuleException("子项目负责人必须是项目所属公司内的启用账号。");
        var saved = await repository.SetChildProjectManagerAsync(projectId, normalized, actor, cancellationToken);
        await AuditAsync(actor, "project.manager.update", nameof(Project), child.Id.ToString(), $"{child.Code} · {normalized}", cancellationToken);
        await ProjectActivityFeed.StaffingAsync(repository, child, saved, actor, timeProvider.GetUtcNow(), cancellationToken);
        return saved;
    }

    public async Task<Project> DeleteProjectAsync(Guid projectId, string actor, UserRole role, CancellationToken cancellationToken)
    {
        await RequirePermissionAsync(actor, role, PermissionCodes.ProjectDelete, cancellationToken);
        await ProjectPermissionPolicy.RequireAsync(repository, projectId, actor, role, PermissionCodes.ProjectDelete, cancellationToken);
        var project = await repository.FindProjectAsync(projectId, cancellationToken)
            ?? throw new PdmNotFoundException("项目不存在。");
        await repository.DeleteProjectAsync(projectId, cancellationToken);
        await AuditAsync(actor, "project.delete", nameof(Project), project.Id.ToString(), $"{project.Code} · {project.Name}", cancellationToken);
        return project;
    }

    public async Task<Project> CreateProjectAsync(CreateProjectCommand command, string actor, UserRole role, CancellationToken cancellationToken)
    {
        await RequirePermissionAsync(actor, role, PermissionCodes.ProjectCreate, cancellationToken);
        var code = command.Code?.Trim() ?? string.Empty;
        var name = command.Name?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(code)
            || string.IsNullOrWhiteSpace(name)
            || string.IsNullOrWhiteSpace(command.VaultLocation)
            || string.IsNullOrWhiteSpace(command.ReleaseLocation))
        {
            throw new PdmRuleException("项目编码、项目名称和存储位置不能为空。");
        }

        if (code.Length > 80 || name.Length > 200)
        {
            throw new PdmRuleException("项目编码或名称超过允许长度。");
        }

        if (code.Any(character => !char.IsLetterOrDigit(character) && character is not ('-' or '_' or '.')))
        {
            throw new PdmRuleException("项目编码只能包含字母、数字、短横线、下划线和点。");
        }

        var vaultLocation = StorageLocationPolicy.Normalize(command.VaultLocation);
        var releaseLocation = StorageLocationPolicy.Normalize(command.ReleaseLocation);
        if (string.Equals(vaultLocation, releaseLocation, StringComparison.OrdinalIgnoreCase))
        {
            throw new PdmRuleException("图档库与生产发包目录不能是同一位置。");
        }

        var project = await repository.CreateProjectAsync(
            new CreateProjectCommand(code, name, actor, vaultLocation, releaseLocation),
            actor,
            cancellationToken);
        await AuditAsync(actor, "project.create", nameof(Project), project.Id.ToString(), $"{project.Code} · {project.Name}", cancellationToken);
        return project;
    }

    public async Task<IReadOnlyList<DocumentRegistrationMatch>> PreflightDocumentRegistrationAsync(
        Guid projectId,
        IReadOnlyList<DocumentRegistrationCandidate> candidates,
        string actor,
        UserRole role,
        CancellationToken cancellationToken)
    {
        await RequirePermissionAsync(actor, role, PermissionCodes.DocumentEdit, cancellationToken);
        if (!await repository.HasProjectContentReadAccessAsync(projectId, actor, role, cancellationToken))
            throw new UnauthorizedAccessException("当前用户没有目标项目的图档权限。");
        await RequireProjectSubmissionAccessAsync(projectId, actor, role, "登记并提交图档", cancellationToken);
        if (candidates is null || candidates.Count == 0) return Array.Empty<DocumentRegistrationMatch>();

        var normalized = candidates.Select(candidate => candidate with
        {
            CandidateKey = candidate.CandidateKey?.Trim() ?? string.Empty,
            FileName = Path.GetFileName(candidate.FileName?.Trim() ?? string.Empty),
            SourceSha256 = NormalizeSha256(candidate.SourceSha256)
        }).ToArray();
        if (normalized.Any(candidate => candidate.CandidateKey.Length == 0 || candidate.FileName.Length == 0))
            throw new PdmRuleException("待入库图档标识和文件名不能为空。");
        if (normalized.Select(candidate => candidate.CandidateKey).Distinct(StringComparer.OrdinalIgnoreCase).Count() != normalized.Length)
            throw new PdmRuleException("待入库图档标识不能重复。");

        var targetProject = await repository.FindProjectAsync(projectId, cancellationToken)
            ?? throw new PdmNotFoundException("目标项目不存在。");
        var targetProjects = new Dictionary<Guid, Project> { [targetProject.Id] = targetProject };
        var targetFingerprints = await repository.ListDocumentContentFingerprintsAsync([projectId], cancellationToken);
        var candidateFileNames = normalized.Select(candidate => candidate.FileName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var relevantFingerprints = targetFingerprints
            .Where(fingerprint => candidateFileNames.Contains(fingerprint.Document.FileName))
            .ToArray();
        var results = new List<DocumentRegistrationMatch>(normalized.Length);
        foreach (var candidate in normalized)
        {
            var sameName = relevantFingerprints.FirstOrDefault(item =>
                item.Document.ProjectId == projectId
                && string.Equals(item.Document.FileName, candidate.FileName, StringComparison.OrdinalIgnoreCase));
            if (sameName is not null)
            {
                var matchKind = string.Equals(sameName.SourceSha256, candidate.SourceSha256, StringComparison.OrdinalIgnoreCase)
                    ? DocumentRegistrationMatchKind.SameNameSameContent
                    : DocumentRegistrationMatchKind.SameNameDifferentContent;
                // Registration reserves an identity; its initial fingerprint is not an archived version.
                if (matchKind == DocumentRegistrationMatchKind.SameNameDifferentContent
                    && sameName.Document.Kind == candidate.Kind
                    && sameName.Document.State == DocumentLifecycleState.Work
                    && string.Equals(sameName.Document.CheckedOutBy, actor, StringComparison.OrdinalIgnoreCase)
                    && (await repository.ListDocumentVersionsAsync(sameName.Document.Id, cancellationToken)).Count == 0)
                    matchKind = DocumentRegistrationMatchKind.PendingFirstArchive;
                results.Add(ToRegistrationMatch(
                    candidate.CandidateKey,
                    matchKind,
                    sameName,
                    targetProjects));
                continue;
            }

            results.Add(new DocumentRegistrationMatch(candidate.CandidateKey, DocumentRegistrationMatchKind.New, null, null, null, null, null, null, null));
        }

        return results;
    }

    public async Task<PdmDocument> RegisterDocumentAsync(RegisterDocumentCommand command, string actor, UserRole role, CancellationToken cancellationToken,
        ArchiveRegistrationContext? archiveContext = null)
    {
        await RequirePermissionAsync(actor, role, PermissionCodes.DocumentEdit, cancellationToken);
        await RequireProjectSubmissionAccessAsync(command.ProjectId, actor, role, "登记并提交图档", cancellationToken);
        if (string.IsNullOrWhiteSpace(command.DrawingNumber)
            || string.IsNullOrWhiteSpace(command.Name)
            || string.IsNullOrWhiteSpace(command.FileName))
        {
            throw new PdmRuleException("图号、名称和文件名不能为空。");
        }

        var drawingNumber = command.DrawingNumber.Trim();
        var name = command.Name.Trim();
        var fileName = Path.GetFileName(command.FileName.Trim());
        ValidateDocumentMetadataLengths(drawingNumber, name, fileName, archiveContext is not null);

        var designDependency = archiveContext is not null && command.Kind == DocumentKind.Other
            && new[] { ".stp", ".step", ".txt", ".xls", ".xlsx", ".xlsm", ".iges", ".igs", ".x_t", ".x_b",
                ".sat", ".stl", ".png", ".jpg", ".jpeg", ".bmp", ".tif", ".tiff", ".slddrt" }
                .Contains(Path.GetExtension(command.FileName), StringComparer.OrdinalIgnoreCase);
        if (command.Kind is not (DocumentKind.Assembly or DocumentKind.Part or DocumentKind.Drawing) && !designDependency)
        {
            throw new PdmRuleException("只有SolidWorks装配体、零件和工程图可以独立登记；导入源、方程、设计表及图片等辅助资源须随主图档整批提交。");
        }

        if (string.IsNullOrWhiteSpace(command.SourceSha256))
            throw new PdmRuleException("登记图档前必须提供源文件SHA-256指纹并完成重复预检。");
        var sourceSha256 = NormalizeSha256(command.SourceSha256);
        var duplicateReason = command.DuplicateReason?.Trim();
        if (command.AllowDuplicateContent && string.IsNullOrWhiteSpace(duplicateReason))
            throw new PdmRuleException("确认独立登记完全相同的图档时，必须填写原因。");
        if (duplicateReason?.Length > 500)
            throw new PdmRuleException("独立登记原因不能超过500个字符。");

        if (command.RelatedModelDocumentId.HasValue)
        {
            if (command.Kind != DocumentKind.Drawing)
                throw new PdmRuleException("只有工程图可以关联三维模型。");
            var relatedModel = await repository.FindDocumentAsync(command.RelatedModelDocumentId.Value, cancellationToken)
                ?? throw new PdmNotFoundException("关联的三维模型不存在。");
            if (relatedModel.ProjectId != command.ProjectId
                || relatedModel.Kind is not (DocumentKind.Assembly or DocumentKind.Part))
                throw new PdmRuleException("工程图只能关联同一项目中的装配体或零件。");
            var pendingModel = await repository.FindPendingArchiveDocumentAsync(relatedModel.Id, cancellationToken);
            if (pendingModel is not null && (archiveContext is null || pendingModel.BatchId != archiveContext.BatchId
                || pendingModel.Document.CheckoutSessionId != archiveContext.SessionId
                || !string.Equals(pendingModel.Document.CheckedOutBy, actor, StringComparison.OrdinalIgnoreCase)))
                throw new PdmConflictException("工程图只能关联本次整批存档中由当前用户准备的模型，请重新整体存档。");
        }

        var project = await repository.FindProjectAsync(command.ProjectId, cancellationToken)
            ?? throw new PdmNotFoundException("项目不存在。");
        if (!project.IsActive)
        {
            throw new PdmConflictException("项目已停用，不能登记图档。");
        }
        await repository.EnsureProjectFolderTreeAsync(project.Id, cancellationToken);
        var folders = await repository.ListProjectFoldersAsync(project.Id, actor, role, cancellationToken);
        var targetFolder = command.FolderId is null
            ? folders.FirstOrDefault(item => item.TargetProjectId == project.Id && item.TemplateKey == "mechanical.project")
            : folders.FirstOrDefault(item => item.Id == command.FolderId.Value);
        if (targetFolder is null || targetFolder.TargetProjectId != project.Id || targetFolder.Purpose != ProjectFolderPurpose.ProjectContainer)
            throw new PdmRuleException("图档只能登记到机械图纸或电气图纸下当前项目对应的目录。");
        if ((targetFolder.EffectiveAccess & FolderAccess.Upload) == 0)
            throw new UnauthorizedAccessException("当前用户没有向该目录登记图档的权限。");
        var normalized = command with
        {
            DrawingNumber = drawingNumber,
            Name = name,
            FileName = fileName,
            FolderId = targetFolder.Id,
            SourceSha256 = sourceSha256,
            DuplicateReason = duplicateReason
        };
        if (archiveContext is not null)
        {
            if (archiveContext.BatchId == Guid.Empty || archiveContext.SessionId == Guid.Empty || string.IsNullOrWhiteSpace(archiveContext.MachineName))
                throw new PdmRuleException("整批存档的批次、编辑会话和电脑名称不能为空。");
            return await repository.ReserveArchiveDocumentAsync(normalized, actor, archiveContext, cancellationToken);
        }
        var document = await repository.RegisterDocumentAsync(normalized, actor, cancellationToken);
        await AuditAsync(actor, "document.register", nameof(PdmDocument), document.Id.ToString(), document.FileName, cancellationToken);
        if (normalized.AllowDuplicateContent)
            await AuditAsync(actor, "document.register.duplicate-content", nameof(PdmDocument), document.Id.ToString(), duplicateReason!, cancellationToken);
        return document;
    }

    public Task<PdmDocument> CheckoutAsync(Guid documentId, string actor, UserRole role, CancellationToken cancellationToken) =>
        CheckoutAsync(documentId, actor, role, Guid.NewGuid(), "legacy-client", cancellationToken);

    public async Task<PdmDocument> CheckoutAsync(Guid documentId, string actor, UserRole role, Guid sessionId, string machineName, CancellationToken cancellationToken, Guid? drawingReviewWritebackId = null)
    {
        await RequirePermissionAsync(actor, role, PermissionCodes.DocumentEdit, cancellationToken);
        await RequireDocumentAccessAsync(documentId, actor, role, FolderAccess.View | FolderAccess.Edit, cancellationToken);
        if (sessionId == Guid.Empty) throw new PdmRuleException("编辑会话编号不能为空。");
        if (string.IsNullOrWhiteSpace(machineName)) throw new PdmRuleException("客户端电脑名称不能为空。");
        var document = await repository.FindDocumentAsync(documentId, cancellationToken)
            ?? throw new PdmNotFoundException("图档不存在。 ");
        await RequireProjectSubmissionAccessAsync(document.ProjectId, actor, role, "获取编辑权限", cancellationToken);

        if (document.State == DocumentLifecycleState.InReview)
        {
            throw new PdmConflictException("图档正在审批，不能获取编辑权限。 ");
        }
        if (document.State == DocumentLifecycleState.Obsolete)
        {
            throw new PdmConflictException("图档已作废，不能获取编辑权限。 ");
        }
        await EnsureDrawingReviewEditAllowedAsync(documentId, drawingReviewWritebackId, "获取编辑权限", cancellationToken);

        var normalizedMachineName = machineName.Trim();
        var now = timeProvider.GetUtcNow();
        var sameUserAndMachine = document.CheckedOutBy is not null
            && string.Equals(document.CheckedOutBy, actor, StringComparison.OrdinalIgnoreCase)
            && (string.IsNullOrWhiteSpace(document.CheckoutMachine)
                || string.Equals(document.CheckoutMachine, normalizedMachineName, StringComparison.OrdinalIgnoreCase));
        var reclaimingLocalSession = sameUserAndMachine && document.CheckoutSessionId != sessionId;
        if (document.CheckedOutBy is not null && !sameUserAndMachine)
        {
            throw new PdmConflictException($"图档正在由{document.CheckedOutBy}在{document.CheckoutMachine ?? "其他会话"}编辑。 ");
        }

        var settings = await repository.GetSystemSettingsAsync(cancellationToken);
        var updated = await repository.CheckoutAsync(documentId, actor, sessionId, normalizedMachineName, now.AddMinutes(settings.CheckoutLeaseMinutes), drawingReviewWritebackId, cancellationToken);
        var action = reclaimingLocalSession ? "document.checkout.reclaim-local-session" : "document.checkout";
        var detail = reclaimingLocalSession
            ? $"{updated.Revision.Display}；旧会话{document.CheckoutSessionId}；新会话{sessionId}；电脑{normalizedMachineName}"
            : $"{updated.Revision.Display}；会话{sessionId}；电脑{normalizedMachineName}";
        await AuditAsync(actor, action, nameof(PdmDocument), documentId.ToString(), detail, cancellationToken);
        return updated;
    }

    public async Task<EditSessionHeartbeat> HeartbeatEditSessionAsync(Guid sessionId, string actor, UserRole role, string machineName, IReadOnlyList<Guid> documentIds, CancellationToken cancellationToken)
    {
        await RequirePermissionAsync(actor, role, PermissionCodes.DocumentEdit, cancellationToken);
        if (sessionId == Guid.Empty) throw new PdmRuleException("编辑会话编号不能为空。");
        if (string.IsNullOrWhiteSpace(machineName)) throw new PdmRuleException("客户端电脑名称不能为空。");
        var ids = documentIds.Where(id => id != Guid.Empty).Distinct().Take(1000).ToArray();
        var settings = await repository.GetSystemSettingsAsync(cancellationToken);
        var now = timeProvider.GetUtcNow();
        var leaseExpiresAt = now.AddMinutes(settings.CheckoutLeaseMinutes);
        var active = await repository.HeartbeatCheckoutSessionAsync(sessionId, actor, machineName.Trim(), ids, leaseExpiresAt, cancellationToken);
        var activeSet = active.ToHashSet();
        var requested = (await repository.ListCheckedOutDocumentsAsync(cancellationToken))
            .Where(document => activeSet.Contains(document.Id) && document.CheckoutReleaseRequestedBy is not null)
            .Select(document => document.Id).ToArray();
        var clientSettings = settings with
        {
            CheckoutReminderHours = settings.CheckoutOverdueHours,
            CheckoutStrongReminderHours = settings.CheckoutOverdueHours + settings.CheckoutOverdueReleaseGraceHours
        };
        return new(sessionId, now, leaseExpiresAt, active, ids.Where(id => !activeSet.Contains(id)).ToArray(), clientSettings)
        { ReleaseRequestedDocumentIds = requested };
    }

    public async Task<DocumentCheckInResult> CheckInAsync(
        Guid documentId,
        string actor,
        UserRole role,
        StoredFile file,
        string changeNote,
        IReadOnlyDictionary<string, string?> properties,
        CadReferenceSnapshot snapshot,
        bool isProjectRoot,
        bool forceVersion,
        CancellationToken cancellationToken,
        string? drawingNumber = null,
        string? name = null,
        string? fileName = null,
        Guid? drawingReviewWritebackId = null,
        Guid? expectedVersionId = null,
        bool requireBaseVersion = false,
        bool deferBomRefresh = false,
        bool keepEditing = false,
        string? handoffTo = null)
    {
        var document = await repository.FindDocumentAsync(documentId, cancellationToken) ?? throw new PdmNotFoundException("图档不存在。 ");
        if (document.CheckoutSessionId is null) throw new PdmConflictException("当前编辑权限没有有效会话，请重新获取权限。");
        return await CheckInAsync(documentId, actor, role, document.CheckoutSessionId.Value, file, changeNote, properties, snapshot, isProjectRoot, forceVersion, cancellationToken, drawingNumber, name, fileName, drawingReviewWritebackId, expectedVersionId, requireBaseVersion, deferBomRefresh, keepEditing, handoffTo);
    }

    public async Task<DocumentCheckInResult> CheckInAsync(
        Guid documentId,
        string actor,
        UserRole role,
        Guid checkoutSessionId,
        StoredFile file,
        string changeNote,
        IReadOnlyDictionary<string, string?> properties,
        CadReferenceSnapshot snapshot,
        bool isProjectRoot,
        bool forceVersion,
        CancellationToken cancellationToken,
        string? drawingNumber = null,
        string? name = null,
        string? fileName = null,
        Guid? drawingReviewWritebackId = null,
        Guid? expectedVersionId = null,
        bool requireBaseVersion = false,
        bool deferBomRefresh = false,
        bool keepEditing = false,
        string? handoffTo = null)
    {
        await ValidateEditDispositionAsync(documentId, actor, keepEditing, handoffTo, drawingReviewWritebackId, cancellationToken);
        // The server may commit a version and lose the HTTP response during a restart.
        // Replaying that exact stored file must return the committed version instead of
        // failing because the successful check-in already released its edit session.
        var current = await repository.FindDocumentAsync(documentId, cancellationToken)
            ?? throw new PdmNotFoundException("图档不存在。 ");
        await ProjectPermissionPolicy.RequireAsync(repository, current.ProjectId, actor, role, "document.archive", cancellationToken);
        if (keepEditing && requireBaseVersion && current.CheckoutSessionId == checkoutSessionId)
        {
            var committed = (await repository.ListDocumentVersionsAsync(documentId, cancellationToken)).FirstOrDefault();
            if (committed is not null && committed.Id != expectedVersionId && committed.CreatedBy.Equals(actor, StringComparison.OrdinalIgnoreCase)
                && committed.StorageRelativePath.Equals(file.RelativePath, StringComparison.OrdinalIgnoreCase)
                && committed.Sha256.Equals(file.Sha256, StringComparison.OrdinalIgnoreCase) && committed.FileLength == file.Length)
            {
                await RequirePermissionAsync(actor, role, PermissionCodes.DocumentEdit, cancellationToken);
                await RequireDocumentAccessAsync(documentId, actor, role, FolderAccess.View | FolderAccess.Edit, cancellationToken);
                return new DocumentCheckInResult(current, committed, true);
            }
        }
        if (current.CheckoutSessionId != checkoutSessionId)
        {
            await RequirePermissionAsync(actor, role, PermissionCodes.DocumentEdit, cancellationToken);
            await RequireDocumentAccessAsync(documentId, actor, role, FolderAccess.View | FolderAccess.Edit, cancellationToken);
            var latest = (await repository.ListDocumentVersionsAsync(documentId, cancellationToken)).FirstOrDefault();
            if (current.CheckoutSessionId is null
                && latest is not null
                && string.Equals(latest.CreatedBy, actor, StringComparison.OrdinalIgnoreCase)
                && string.Equals(latest.StorageRelativePath, file.RelativePath, StringComparison.OrdinalIgnoreCase)
                && string.Equals(latest.Sha256, file.Sha256, StringComparison.OrdinalIgnoreCase)
                && latest.FileLength == file.Length)
                return new DocumentCheckInResult(current, latest, true);
        }
        var validation = await ValidateCheckInRequestAsync(
            documentId,
            actor,
            role,
            checkoutSessionId,
            properties,
            snapshot,
            isProjectRoot,
            cancellationToken,
            drawingNumber,
            name,
            fileName,
            drawingReviewWritebackId);
        var document = validation.Document;
        var project = validation.Project;
        var normalizedChangeNote = changeNote?.Trim() ?? string.Empty;
        var normalizedDrawingNumber = validation.DrawingNumber;
        var normalizedName = validation.Name;
        var normalizedFileName = validation.FileName;

        var latestVersion = (await repository.ListDocumentVersionsAsync(documentId, cancellationToken)).FirstOrDefault();
        ArchiveVersionGuard.ValidateBaseVersion(latestVersion?.Id, expectedVersionId, requireBaseVersion);
        if (expectedVersionId == latestVersion?.Id)
            snapshot = ArchiveReferenceVersions.RestoreMissing(snapshot, latestVersion?.ReferenceSnapshot);
        if (requireBaseVersion || FlattenOpenNodes(snapshot.Root).Any(node => node.Status == ReferenceNodeStatus.Suppressed))
            await ValidateArchivedReferencesAsync(snapshot.Root, documentId, cancellationToken);
        var authoritativeProperties = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        if (latestVersion is null)
        {
            foreach (var property in properties ?? new Dictionary<string, string?>())
                authoritativeProperties[property.Key] = property.Value;
        }
        else
        {
            foreach (var property in latestVersion.PropertySnapshot)
                authoritativeProperties[property.Key] = property.Value;

            if (drawingReviewWritebackId.HasValue)
            {
                var writeback = await repository.FindCadPropertyWritebackAsync(drawingReviewWritebackId.Value, cancellationToken)
                    ?? throw new PdmNotFoundException("属性写回任务不存在。");
                if (writeback.SourceDocumentId != documentId || writeback.Status != CadPropertyWritebackStatus.InProgress)
                    throw new PdmConflictException("属性写回任务与当前图档或执行状态不匹配。");
                var prefix = string.IsNullOrWhiteSpace(writeback.SourceConfiguration)
                    ? "全局/"
                    : string.Concat("配置:", writeback.SourceConfiguration.Trim(), "/");
                foreach (var property in writeback.Properties)
                    authoritativeProperties[string.Concat(prefix, property.Key)] = property.Value;
            }

            foreach (var technicalName in new[] { "FileName", "Extension", "LastWriteTimeUtc", "SourceFileSha256" })
                if (properties?.TryGetValue(technicalName, out var technicalValue) == true)
                    authoritativeProperties[technicalName] = technicalValue;

            foreach (var property in properties ?? new Dictionary<string, string?>())
                if (IsDrawingQrMarkerProperty(property.Key))
                    authoritativeProperties[property.Key] = property.Value;

            normalizedDrawingNumber = null;
            normalizedName = null;
        }

        await fileStorage.VerifyStoredFileAsync(project, file, cancellationToken);
        var standard = await repository.GetBomAsync(document.ProjectId, BomKind.Standard, cancellationToken);
        var nonStandard = await repository.GetBomAsync(document.ProjectId, BomKind.NonStandard, cancellationToken);
        var legacyMechanical = await repository.GetBomAsync(document.ProjectId, BomKind.Mechanical, cancellationToken);
        var mechanical = standard.Concat(nonStandard).Concat(legacyMechanical).Where(item => !item.IsManuallyExcluded).ToArray();
        var electrical = await repository.GetBomAsync(document.ProjectId, BomKind.Electrical, cancellationToken);
        var result = await repository.CheckInVersionAsync(
            documentId,
            actor,
            checkoutSessionId,
            new DocumentVersionCommit(
                file,
                normalizedChangeNote,
                authoritativeProperties,
                snapshot,
                mechanical,
                electrical,
                IsProjectRoot: isProjectRoot,
                ForceVersion: forceVersion,
                DrawingNumber: normalizedDrawingNumber,
                Name: normalizedName,
                FileName: normalizedFileName)
            {
                ExpectedVersionId = expectedVersionId,
                RequireBaseVersion = requireBaseVersion,
                KeepEditing = keepEditing,
                HandoffTo = string.IsNullOrWhiteSpace(handoffTo) ? null : handoffTo.Trim()
            },
            drawingReviewWritebackId,
            cancellationToken);
        if (result.VersionCreated && result.Version is not null)
        {
            await AuditAsync(actor, "document.checkin", nameof(DocumentVersion), result.Version.Id.ToString(), result.Version.Revision.Display, cancellationToken);
        }
        else
        {
            await AuditAsync(actor, "document.edit.complete-unchanged", nameof(PdmDocument), documentId.ToString(), result.Document.Revision.Display, cancellationToken);
        }
        if (!string.Equals(document.DrawingNumber, result.Document.DrawingNumber, StringComparison.Ordinal)
            || !string.Equals(document.Name, result.Document.Name, StringComparison.Ordinal))
        {
            await AuditAsync(
                actor,
                "document.identity.update",
                nameof(PdmDocument),
                documentId.ToString(),
                string.Concat(document.DrawingNumber, " / ", document.Name, " -> ", result.Document.DrawingNumber, " / ", result.Document.Name),
                cancellationToken);
        }
        if (result.Document.CheckedOutBy is null) await NotifyEditHandoffAsync(document, result.HandoffTo, cancellationToken);
        result = result with { BomRefreshDeferred = deferBomRefresh && !isProjectRoot };
        if (result.VersionCreated && !result.BomRefreshDeferred)
        {
            try
            {
                var bomSnapshot = await repository.GetLatestReferenceSnapshotAsync(document.ProjectId, cancellationToken);
                if (bomSnapshot is not null)
                {
                    bool ContainsOutdatedReference(DocumentReferenceNode node) =>
                        node.DocumentId == documentId && node.Revision != result.Document.Revision
                        || node.Children.Any(ContainsOutdatedReference);
                    result = result with { AffectedAssemblies = ProjectReferenceForest.Roots(bomSnapshot)
                        .Where(root => root.DocumentId != documentId && ContainsOutdatedReference(root))
                        .Select(root => root.FileName).Distinct(StringComparer.OrdinalIgnoreCase).ToArray() };
                }
                result = bomSnapshot is null
                    ? result with { BomUpdateError = "项目尚无已存档的主结构，BOM未自动更新。请先提交主装配。" }
                    : result with
                    {
                        BomUpdate = await GenerateMechanicalBomFromSnapshotAsync(
                            document.ProjectId,
                            bomSnapshot,
                            actor,
                            cancellationToken,
                            true)
                    };
                if (result.BomUpdate?.DeferredMessage is { } warning)
                    result = result with { BomUpdateError = warning };
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                result = result with { BomUpdateError = exception.Message };
                try
                {
                    await AuditAsync(actor, "bom.generate.failed", nameof(BomItem), document.ProjectId.ToString(), exception.Message, cancellationToken);
                }
                catch
                {
                    // BOM refresh is best-effort after the immutable document version has already been stored.
                }
            }
        }
        return result;
    }

    public async Task AbandonPreparedArchiveAsync(Guid batchId, Guid projectId, string actor, UserRole role, Guid sessionId, CancellationToken cancellationToken)
    {
        if (batchId == Guid.Empty || projectId == Guid.Empty || sessionId == Guid.Empty)
            throw new PdmRuleException("原存档批次的项目或编辑会话无效。");
        await RequirePermissionAsync(actor, role, PermissionCodes.DocumentEdit, cancellationToken);
        await ProjectPermissionPolicy.RequireAsync(repository, projectId, actor, role, "document.archive", cancellationToken);
        await repository.AbandonPreparedArchiveAsync(batchId, projectId, actor, sessionId, cancellationToken);
    }

    public async Task<ArchiveBatchReceipt> CheckInBatchAsync(Guid batchId, string requestHash, string actor, UserRole role, Guid sessionId,
        IReadOnlyList<ArchiveBatchInput> inputs, CancellationToken cancellationToken)
    {
        if (batchId == Guid.Empty || sessionId == Guid.Empty || inputs.Count == 0
            || inputs.Select(input => input.DocumentId).Distinct().Count() != inputs.Count
            || inputs.Select(input => input.Snapshot.ProjectId).Distinct().Count() != 1)
            throw new PdmRuleException("整批存档清单为空、重复或跨项目，尚未提交任何图档。");
        await RequirePermissionAsync(actor, role, PermissionCodes.DocumentEdit, cancellationToken);
        await ProjectPermissionPolicy.RequireAsync(repository, inputs[0].Snapshot.ProjectId, actor, role, "document.archive", cancellationToken);
        var existing = await repository.FindArchiveBatchAsync(batchId, cancellationToken);
        if (existing is not null)
        {
            if (!await repository.HasProjectContentReadAccessAsync(existing.ProjectId, actor, role, cancellationToken)) throw new UnauthorizedAccessException("没有该存档项目的权限。");
            return ArchiveBatchRules.RequireMatchingReceipt(existing, actor, requestHash);
        }
        var planned = inputs.Select(input => input.DocumentId).ToArray();
        var commits = new List<ArchiveBatchFile>();
        // Reuse immutable history and reference reads only within this request. Every file
        // still passes access/hash checks; the batch transaction rechecks current ownership and versions.
        var referenceDocuments = new Dictionary<Guid, PdmDocument?>();
        var histories = new Dictionary<Guid, IReadOnlyList<DocumentVersion>>();
        IReadOnlyList<BomItem>? mechanical = null;
        IReadOnlyList<BomItem>? electrical = null;
        foreach (var input in inputs)
        {
            var latest = (await ReadArchiveHistoryAsync(input.DocumentId, cancellationToken, histories)).FirstOrDefault();
            ArchiveVersionGuard.ValidateBaseVersion(latest?.Id, input.ExpectedVersionId, true);
            var snapshot = ArchiveReferenceVersions.RestoreMissing(input.Snapshot, latest?.ReferenceSnapshot, planned);
            var validation = await ValidateCheckInRequestAsync(input.DocumentId, actor, role, sessionId, input.Properties, snapshot,
                input.IsProjectRoot, cancellationToken, input.DrawingNumber, input.Name, input.FileName,
                input.DrawingReviewWritebackId);
            referenceDocuments[input.DocumentId] = validation.Document;
            await ValidateArchivedReferencesAsync(snapshot.Root, input.DocumentId, cancellationToken, planned, actor, sessionId,
                referenceDocuments, histories);
            await fileStorage.VerifyStoredFileAsync(validation.Project, input.File, cancellationToken);
            var properties = latest is null ? new Dictionary<string, string?>(input.Properties, StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, string?>(latest.PropertySnapshot, StringComparer.OrdinalIgnoreCase);
            if (latest is not null)
            {
                foreach (var property in input.Properties.Where(pair => pair.Key is "FileName" or "Extension" or "LastWriteTimeUtc" or "SourceFileSha256" || IsDrawingQrMarkerProperty(pair.Key)))
                    properties[property.Key] = property.Value;
            }
            if (input.DrawingReviewWritebackId is Guid writebackId)
            {
                var writeback = await repository.FindCadPropertyWritebackAsync(writebackId, cancellationToken) ?? throw new PdmNotFoundException("属性写回任务不存在。");
                if (writeback.SourceDocumentId != input.DocumentId || writeback.Status != CadPropertyWritebackStatus.InProgress)
                    throw new PdmConflictException("属性写回任务已变化，整批提交已取消。");
                var prefix = string.IsNullOrWhiteSpace(writeback.SourceConfiguration) ? "全局/" : "配置:" + writeback.SourceConfiguration.Trim() + "/";
                foreach (var property in writeback.Properties) properties[prefix + property.Key] = property.Value;
            }
            mechanical ??= (await repository.GetBomAsync(validation.Project.Id, BomKind.Standard, cancellationToken))
                .Concat(await repository.GetBomAsync(validation.Project.Id, BomKind.NonStandard, cancellationToken))
                .Concat(await repository.GetBomAsync(validation.Project.Id, BomKind.Mechanical, cancellationToken)).Where(item => !item.IsManuallyExcluded).ToArray();
            electrical ??= await repository.GetBomAsync(validation.Project.Id, BomKind.Electrical, cancellationToken);
            var commit = new DocumentVersionCommit(input.File, input.Comment.Trim(), properties, snapshot, mechanical, electrical,
                IsProjectRoot: input.IsProjectRoot, DrawingNumber: latest is null ? validation.DrawingNumber : null,
                Name: latest is null ? validation.Name : null, FileName: validation.FileName)
            { ExpectedVersionId = input.ExpectedVersionId, RequireBaseVersion = true, KeepEditing = input.KeepEditing, HandoffTo = string.IsNullOrWhiteSpace(input.HandoffTo) ? null : input.HandoffTo.Trim() };
            await ValidateEditDispositionAsync(input.DocumentId, actor, input.KeepEditing, input.HandoffTo, input.DrawingReviewWritebackId, cancellationToken);
            commits.Add(new ArchiveBatchFile(input.DocumentId, commit, input.DrawingReviewWritebackId));
        }
        var receipt = await repository.CheckInBatchVersionsAsync(batchId, requestHash, actor, sessionId, commits, cancellationToken);
        // The receipt and follow-up work are committed together. HTTP cancellation,
        // notification or BOM failures must never turn a successful archive into an error.
        return receipt;
    }

    public async Task CompleteArchiveBatchFollowupAsync(ArchiveBatchFollowup followup, CancellationToken cancellationToken)
    {
        await CompleteArchiveBatchFollowupsAsync([followup], cancellationToken);
    }

    public async Task<BomReleaseLock?> CompleteArchiveBatchFollowupsAsync(
        IReadOnlyList<ArchiveBatchFollowup> group, CancellationToken cancellationToken, Action<string>? reportUnitWait = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var first = group[0].Receipt;
        if (group.Any(w => w.Receipt.ProjectId != first.ProjectId || w.Receipt.Actor != first.Actor))
            throw new PdmRuleException("存档后续任务的项目或操作人员不一致，不能合并。");
        foreach (var followup in group.Where(item => !item.HandoffsComplete))
        {
            var handoffs = followup.Receipt.Results.Where(item => item.Document.CheckedOutBy is null
                && !string.IsNullOrWhiteSpace(item.HandoffTo)).ToDictionary(item => item.Document.Id);
            foreach (var document in followup.PreviousDocuments)
                if (handoffs.TryGetValue(document.Id, out var result))
                    await NotifyEditHandoffAsync(document, result.HandoffTo, cancellationToken);
            await repository.MarkArchiveHandoffsCompleteAsync(followup.Receipt.BatchId, cancellationToken);
        }
        // 所有这些任务均以同一项目的最新快照生成工作 BOM，不改变已发布快照或各自的存档回执。
        var snapshot = await repository.GetLatestReferenceSnapshotAsync(first.ProjectId, cancellationToken);
        if (snapshot is not null)
        {
            try
            {
                var source = await repository.ReadArchiveBomSourceAsync(first.ProjectId, cancellationToken);
                var generated = await GenerateMechanicalBomFromSnapshotCoreAsync(first.ProjectId, snapshot, first.Actor, cancellationToken,
                    apply: true, preserveManualOverrides: true, batchReadSourceProperties: true, archiveSource: source);
                if (generated.ReleaseWait is { } wait)
                {
                    await repository.FinishArchiveBomFollowupsAsync(group, null, cancellationToken, wait);
                    return wait.BlockingPackage;
                }
            }
            catch (ArchiveBomDeferredException deferred) { return deferred.Package; }
            catch (ArchiveBomUnitException problem)
            {
                await repository.FinishArchiveBomFollowupsAsync(group, problem.Wait, cancellationToken);
                reportUnitWait?.Invoke(problem.Message);
                return null;
            }
        }
        await repository.FinishArchiveBomFollowupsAsync(group, null, cancellationToken);
        return null;
    }

    public async Task<ArchiveBatchReceipt> GetArchiveBatchAsync(Guid batchId, string actor, UserRole role, CancellationToken cancellationToken)
    {
        var receipt = await repository.FindArchiveBatchAsync(batchId, cancellationToken) ?? throw new PdmNotFoundException("该批次尚未完成提交。");
        if (!string.Equals(receipt.Actor, actor, StringComparison.OrdinalIgnoreCase)) throw new UnauthorizedAccessException("不能查看其他用户的存档批次。");
        if (!await repository.HasProjectContentReadAccessAsync(receipt.ProjectId, actor, role, cancellationToken)) throw new UnauthorizedAccessException("没有该存档项目的权限。");
        return receipt;
    }

    private async Task<IReadOnlyList<DocumentVersion>> ReadArchiveHistoryAsync(Guid documentId, CancellationToken cancellationToken,
        Dictionary<Guid, IReadOnlyList<DocumentVersion>>? histories = null)
    {
        if (histories is not null && histories.TryGetValue(documentId, out var cached)) return cached;
        var versions = await repository.ListDocumentVersionsAsync(documentId, cancellationToken);
        if (histories is not null) histories[documentId] = versions;
        return versions;
    }

    private async Task ValidateArchivedReferencesAsync(DocumentReferenceNode root, Guid rootDocumentId, CancellationToken cancellationToken,
        IReadOnlyCollection<Guid>? plannedDocumentIds = null, string? actor = null, Guid? checkoutSessionId = null,
        Dictionary<Guid, PdmDocument?>? documents = null, Dictionary<Guid, IReadOnlyList<DocumentVersion>>? histories = null)
    {
        async Task<PdmDocument?> ReadDocumentAsync(Guid id)
        {
            if (documents is not null && documents.TryGetValue(id, out var cached)) return cached;
            var document = await repository.FindDocumentAsync(id, cancellationToken);
            if (documents is not null) documents[id] = document;
            return document;
        }
        var rootDocument = await ReadDocumentAsync(rootDocumentId)
            ?? throw new PdmNotFoundException("待存档图档不存在。");
        var visited = new HashSet<(Guid, string)>();
        var planned = (plannedDocumentIds ?? Array.Empty<Guid>()).ToHashSet();
        var chain = new List<string>();
        var ancestors = new HashSet<Guid>();
        async Task VisitAsync(DocumentReferenceNode node, bool isRoot)
        {
            if (!isRoot && node.Kind == DocumentKind.Drawing) return;
            var isContext = ArchiveDeferredReferences.IsDeferred(node);
            if (isRoot && isContext) throw new PdmRuleException("根图档不能标记为上下文关联。");
            chain.Add(node.FileName);
            var addedAncestor = !isContext && node.Status != ReferenceNodeStatus.Virtual && node.DocumentId.HasValue;
            if (addedAncestor && !ancestors.Add(node.DocumentId!.Value))
                throw new PdmRuleException("存档结构存在循环引用，未提交父装配体：" + string.Join(" → ", chain)
                    + "。实例：" + node.InstancePath);
            if (!isRoot && node.Status != ReferenceNodeStatus.Virtual)
            {
                if (!node.DocumentId.HasValue || node.Revision is null && !planned.Contains(node.DocumentId.Value))
                    throw new PdmRuleException($"引用图档“{node.FileName}”缺少{(!node.DocumentId.HasValue ? "存档身份" : "引用版本")}，可能为实例身份未同步或引用结构未完整读取。请刷新设计树并重新整体存档；本次父装配体未更新。实例：{node.InstancePath}；配置：{node.Configuration}。");
                var key = (node.DocumentId.Value, node.Revision?.Display ?? string.Empty);
                if (visited.Add(key))
                {
                    var referencedDocument = await ReadDocumentAsync(key.Item1);
                    if (referencedDocument is null || referencedDocument.ProjectId != rootDocument.ProjectId
                        || referencedDocument.DeletedAt.HasValue || referencedDocument.PurgedAt.HasValue)
                        throw new PdmRuleException($"引用图档“{node.FileName}”不属于当前项目或已删除，请先确认复用或另编号导入。");
                    var ownedPlannedArchive = planned.Contains(key.Item1)
                        && string.Equals(referencedDocument.CheckedOutBy, actor, StringComparison.OrdinalIgnoreCase)
                        && referencedDocument.CheckoutSessionId == checkoutSessionId;
                    if (node.Revision is null)
                    {
                        // The batch transaction binds this reference to the child's actual
                        // commit receipt. Never infer a revision from its name or latest history.
                        if (!ownedPlannedArchive)
                            throw new PdmRuleException($"引用图档“{node.FileName}”缺少引用版本，且不属于当前编辑会话的一并提交图档，已停止存档。");
                    }
                    else
                    {
                        var history = await ReadArchiveHistoryAsync(key.Item1, cancellationToken, histories);
                        if (!history.Any(version => version.Revision.Display == key.Item2)
                            && !(ownedPlannedArchive && referencedDocument.Revision.Display == key.Item2))
                            throw new PdmRuleException($"引用图档“{node.FileName}”的指定版本尚未存档，请检查本次提交结果后重试。");
                    }
                }
            }
            foreach (var child in node.Children) await VisitAsync(child, false);
            if (addedAncestor) ancestors.Remove(node.DocumentId!.Value);
            chain.RemoveAt(chain.Count - 1);
        }
        await VisitAsync(root, true);
    }

    public async Task PreflightCheckInAsync(
        Guid documentId,
        string actor,
        UserRole role,
        Guid checkoutSessionId,
        IReadOnlyDictionary<string, string?> properties,
        CadReferenceSnapshot snapshot,
        bool isProjectRoot,
        CancellationToken cancellationToken,
        string? drawingNumber = null,
        string? name = null,
        string? fileName = null,
        Guid? drawingReviewWritebackId = null,
        Guid? expectedVersionId = null,
        bool requireBaseVersion = false,
        IReadOnlyCollection<Guid>? plannedDocumentIds = null)
    {
        var latest = (await repository.ListDocumentVersionsAsync(documentId, cancellationToken)).FirstOrDefault();
        ArchiveVersionGuard.ValidateBaseVersion(latest?.Id, expectedVersionId, requireBaseVersion);
        if (expectedVersionId == latest?.Id)
            snapshot = ArchiveReferenceVersions.RestoreMissing(snapshot, latest?.ReferenceSnapshot, plannedDocumentIds);
        _ = await ValidateCheckInRequestAsync(
            documentId,
            actor,
            role,
            checkoutSessionId,
            properties,
            snapshot,
            isProjectRoot,
            cancellationToken,
            drawingNumber,
            name,
            fileName,
            drawingReviewWritebackId);
        await ValidateArchivedReferencesAsync(snapshot.Root, documentId, cancellationToken, plannedDocumentIds, actor, checkoutSessionId);
    }

    private async Task<CheckInValidationContext> ValidateCheckInRequestAsync(
        Guid documentId,
        string actor,
        UserRole role,
        Guid checkoutSessionId,
        IReadOnlyDictionary<string, string?> properties,
        CadReferenceSnapshot snapshot,
        bool isProjectRoot,
        CancellationToken cancellationToken,
        string? drawingNumber,
        string? name,
        string? fileName,
        Guid? drawingReviewWritebackId)
    {
        await RequirePermissionAsync(actor, role, PermissionCodes.DocumentEdit, cancellationToken);
        await RequireDocumentAccessAsync(documentId, actor, role, FolderAccess.View | FolderAccess.Edit, cancellationToken);
        var document = await repository.FindDocumentAsync(documentId, cancellationToken)
            ?? throw new PdmNotFoundException("图档不存在。 ");
        await RequireProjectSubmissionAccessAsync(document.ProjectId, actor, role, "提交存档", cancellationToken);

        if (snapshot.ProjectId != document.ProjectId || snapshot.RootDocumentId != documentId
            || snapshot.Root.DocumentId != documentId || snapshot.Root.Kind != document.Kind)
            throw new PdmRuleException("引用树快照必须属于当前项目和当前图档。");
        if (!string.Equals(document.CheckedOutBy, actor, StringComparison.OrdinalIgnoreCase) || document.CheckoutSessionId != checkoutSessionId)
            throw new PdmConflictException("编辑会话已经失效，不能提交存档。请另存本地修改或重新获取权限。 ");
        var normalizedDrawingNumber = drawingNumber?.Trim();
        var normalizedName = name?.Trim();
        var normalizedFileName = fileName?.Trim();
        if (drawingNumber is not null && string.IsNullOrWhiteSpace(normalizedDrawingNumber))
            throw new PdmRuleException("图号不能为空。");
        if (name is not null && string.IsNullOrWhiteSpace(normalizedName))
            throw new PdmRuleException("图档名称不能为空。");
        ValidateDocumentMetadataLengths(normalizedDrawingNumber, normalizedName, normalizedFileName ?? document.FileName,
            checkArchiveFileName: normalizedFileName is not null);
        if (fileName is not null
            && (string.IsNullOrWhiteSpace(normalizedFileName)
                || !string.Equals(Path.GetFileName(normalizedFileName), normalizedFileName, StringComparison.Ordinal)))
            throw new PdmRuleException("文件名无效。");

        await EnsureDrawingReviewEditAllowedAsync(documentId, drawingReviewWritebackId, "提交存档", cancellationToken);
        await ValidateArchiveReferenceWarningsAsync(snapshot.Root, cancellationToken);
        if (snapshot.Root.HasBlockingIssue)
            throw new PdmRuleException("设计树存在缺失引用，不能提交存档。 ");

        var project = await repository.FindProjectAsync(document.ProjectId, cancellationToken)
            ?? throw new PdmNotFoundException("项目不存在。");

        return new CheckInValidationContext(document, project, normalizedDrawingNumber, normalizedName, normalizedFileName);
    }

    private static void ValidateDocumentMetadataLengths(string? drawingNumber, string? name, string fileName, bool checkArchiveFileName)
    {
        var issue = DocumentMetadataLimits.GetIssue(drawingNumber, name);
        if (checkArchiveFileName) issue += DocumentMetadataLimits.GetArchiveFileNameIssue(fileName);
        if (!string.IsNullOrEmpty(issue))
            throw new PdmRuleException($"{issue}请检查文件「{fileName}」。");
    }

    private sealed record CheckInValidationContext(
        PdmDocument Document,
        Project Project,
        string? DrawingNumber,
        string? Name,
        string? FileName);

    private static bool IsDrawingQrMarkerProperty(string propertyKey)
    {
        var propertyName = propertyKey?.Split('/').LastOrDefault() ?? string.Empty;
        return propertyName is "UPLM_QR_CONTENT" or "UPLM_QR_RULE_VERSION" or "UPLM_QR_SOURCE_PROPERTY";
    }

    private async Task EnsureDrawingReviewEditAllowedAsync(Guid documentId, Guid? drawingReviewWritebackId, string action, CancellationToken cancellationToken)
    {
        if (!await repository.IsDocumentUnderActiveDrawingReviewAsync(documentId, cancellationToken)) return;
        if (drawingReviewWritebackId.HasValue
            && await repository.IsActiveDrawingReviewWritebackAsync(documentId, drawingReviewWritebackId.Value, cancellationToken)) return;
        throw new PdmConflictException($"图档正在进行图纸审核，不能{action}。");
    }

    public async Task<PdmDocument> CompleteEditWithoutChangesAsync(Guid documentId, string actor, UserRole role, string sha256, CancellationToken cancellationToken)
    {
        var document = await repository.FindDocumentAsync(documentId, cancellationToken) ?? throw new PdmNotFoundException("图档不存在。");
        if (document.CheckoutSessionId is null) throw new PdmConflictException("当前编辑权限没有有效会话，请重新获取权限。");
        return await CompleteEditWithoutChangesAsync(documentId, actor, role, document.CheckoutSessionId.Value, sha256, cancellationToken);
    }

    public async Task<PdmDocument> CompleteEditWithoutChangesAsync(Guid documentId, string actor, UserRole role, Guid sessionId, string sha256, CancellationToken cancellationToken)
    {
        await RequirePermissionAsync(actor, role, PermissionCodes.DocumentEdit, cancellationToken);
        await RequireDocumentAccessAsync(documentId, actor, role, FolderAccess.View | FolderAccess.Edit, cancellationToken);
        if (string.IsNullOrWhiteSpace(sha256))
        {
            throw new PdmRuleException("文件指纹不能为空。");
        }

        var document = await repository.CompleteEditWithoutChangesAsync(documentId, actor, sessionId, sha256.Trim(), cancellationToken);
        await AuditAsync(actor, "document.edit.complete-unchanged", nameof(PdmDocument), documentId.ToString(), document.Revision.Display, cancellationToken);
        return document;
    }

    public async Task<PdmDocument> DiscardCheckoutAsync(Guid documentId, string actor, UserRole role, CancellationToken cancellationToken)
    {
        var document = await repository.FindDocumentAsync(documentId, cancellationToken) ?? throw new PdmNotFoundException("图档不存在。");
        if (document.CheckoutSessionId is null) throw new PdmConflictException("当前编辑权限没有有效会话，请重新获取权限。");
        return await DiscardCheckoutAsync(documentId, actor, role, document.CheckoutSessionId.Value, cancellationToken);
    }

    public async Task<PdmDocument> DiscardCheckoutAsync(Guid documentId, string actor, UserRole role, Guid sessionId, CancellationToken cancellationToken)
    {
        await RequirePermissionAsync(actor, role, PermissionCodes.DocumentEdit, cancellationToken);
        await RequireDocumentAccessAsync(documentId, actor, role, FolderAccess.View | FolderAccess.Edit, cancellationToken);
        var document = await repository.DiscardCheckoutAsync(documentId, actor, sessionId, cancellationToken);
        await AuditAsync(actor, "document.checkout.discard", nameof(PdmDocument), documentId.ToString(), document.Revision.Display, cancellationToken);
        return document;
    }

    public async Task<IReadOnlyList<EditLockSummary>> ListEditLocksAsync(string actor, UserRole role, CancellationToken cancellationToken, Guid? documentId = null)
    {
        IReadOnlyList<PdmDocument> documents;
        if (documentId is Guid selectedId)
        {
            var selected = await repository.FindDocumentAsync(selectedId, cancellationToken);
            if (selected is null || string.IsNullOrWhiteSpace(selected.CheckedOutBy)) return [];
            if (!await repository.HasDocumentAccessAsync(selectedId, actor, role, FolderAccess.View, cancellationToken)) return [];
            documents = [selected];
        }
        else
        {
            documents = await repository.ListCheckedOutDocumentsAsync(cancellationToken);
        }
        if (documents.Count == 0) return [];
        var canRequestPermission = await repository.HasUserPermissionAsync(actor, role, PermissionCodes.DocumentLockRequestRelease, cancellationToken);
        var canForcePermission = await repository.HasUserPermissionAsync(actor, role, PermissionCodes.DocumentLockForceRelease, cancellationToken);
        var canEmergencyPermission = await repository.HasUserPermissionAsync(actor, role, PermissionCodes.DocumentLockEmergencyRelease, cancellationToken);
        var settings = await repository.GetSystemSettingsAsync(cancellationToken);
        var now = timeProvider.GetUtcNow();
        var result = new List<EditLockSummary>();
        foreach (var document in documents)
        {
            if (string.IsNullOrWhiteSpace(document.CheckedOutBy)) continue;
            var project = await repository.FindProjectAsync(document.ProjectId, cancellationToken);
            if (project is null) continue;
            var owned = string.Equals(document.CheckedOutBy, actor, StringComparison.OrdinalIgnoreCase);
            var canEditDocument = !owned && canRequestPermission
                && await repository.HasDocumentAccessAsync(document.Id, actor, role, FolderAccess.View | FolderAccess.Edit, cancellationToken);
            var canManageDocument = (canForcePermission || canEmergencyPermission)
                && await repository.HasDocumentAccessAsync(document.Id, actor, role, FolderAccess.View, cancellationToken);
            var lockManager = !owned && canManageDocument && canForcePermission
                && await AuthorizationPolicy.CanAsync(repository, project.Id, actor, PermissionCodes.DocumentLockForceRelease, cancellationToken);
            var emergencyManager = canManageDocument && canEmergencyPermission
                && await AuthorizationPolicy.CanAsync(repository, project.Id, actor, PermissionCodes.DocumentLockEmergencyRelease, cancellationToken);
            var canReleaseOwn = owned && await repository.HasUserPermissionAsync(actor, role, PermissionCodes.DocumentEdit, cancellationToken)
                && await repository.HasDocumentAccessAsync(document.Id, actor, role, FolderAccess.View | FolderAccess.Edit, cancellationToken);
            if (!owned && !canEditDocument && !lockManager && !emergencyManager) continue;

            var checkedOutAt = document.CheckedOutAt ?? document.UpdatedAt;
            var heartbeatAt = document.CheckoutLastHeartbeatAt ?? checkedOutAt;
            var leaseExpiresAt = document.CheckoutLeaseExpiresAt ?? heartbeatAt.AddMinutes(settings.CheckoutLeaseMinutes);
            var connectionState = now <= leaseExpiresAt
                ? EditLockConnectionState.Active
                : now <= heartbeatAt.AddMinutes(settings.CheckoutOfflineGraceMinutes)
                    ? EditLockConnectionState.OfflineGrace
                    : EditLockConnectionState.Offline;
            var attention = connectionState == EditLockConnectionState.Offline ? EditLockAttentionLevel.Reclaimable
                : AttentionLevel(now - checkedOutAt, settings);
            var canReclaim = document.State is not (DocumentLifecycleState.InReview or DocumentLifecycleState.Obsolete) && !document.DrawingReviewLocked;
            result.Add(new(
                document.Id, document.ProjectId, project.Code, project.Name, document.DrawingNumber, document.Name, document.FileName,
                document.CheckedOutBy, checkedOutAt, document.CheckoutMachine, heartbeatAt, leaseExpiresAt, connectionState, attention,
                document.CheckoutReleaseRequestedBy, document.CheckoutReleaseRequestedAt, document.CheckoutReleaseRequestReason,
                owned, canEditDocument, (lockManager || canReleaseOwn) && canReclaim && connectionState == EditLockConnectionState.Offline)
            { SessionId = document.CheckoutSessionId, CanEmergencyRelease = emergencyManager && canReclaim && document.CheckoutSessionId.HasValue && document.CheckedOutAt.HasValue });
        }
        return result.OrderByDescending(item => item.AttentionLevel).ThenBy(item => item.CheckedOutAt).ToArray();
    }

    public async Task<EditLockSummary> RequestEditLockReleaseAsync(Guid documentId, string actor, UserRole role, string reason, CancellationToken cancellationToken)
    {
        await RequirePermissionAsync(actor, role, PermissionCodes.DocumentLockRequestRelease, cancellationToken);
        await RequireDocumentAccessAsync(documentId, actor, role, FolderAccess.View | FolderAccess.Edit, cancellationToken);
        var current = await repository.FindDocumentAsync(documentId, cancellationToken) ?? throw new PdmNotFoundException("图档不存在。");
        if (string.IsNullOrWhiteSpace(current.CheckedOutBy)) throw new PdmConflictException("图档当前没有编辑权限可申请释放。");
        if (string.Equals(current.CheckedOutBy, actor, StringComparison.OrdinalIgnoreCase)) throw new PdmRuleException("当前编辑权限属于本人，请在SolidWorks中提交存档或放弃编辑。");
        reason = RequiredReason(reason);
        current = await repository.RequestCheckoutReleaseAsync(documentId, actor, reason, cancellationToken);
        var sourceKey = EditHandoff.WaitingKey(current);
        var actorName = (await repository.FindUserAsync(actor, cancellationToken))?.DisplayName;
        await repository.CreateUserNotificationsAsync([
            new(Guid.NewGuid(), actor, "EditLockWaiting", "已申请编辑图档", $"{current.FileName}。请在图档页查看当前编辑状态。", current.ProjectId, null, sourceKey, timeProvider.GetUtcNow(), timeProvider.GetUtcNow(), IsSenderReceipt: true),
            new(Guid.NewGuid(), current.CheckedOutBy!, "EditLockRequested", "有人需要编辑图档", $"{(string.IsNullOrWhiteSpace(actorName) ? "姓名待补充" : actorName)}需要编辑{current.FileName}。请存档交接或说明继续编辑原因。申请说明：{reason}", current.ProjectId, null, $"edit-request:{sourceKey}:{actor}", timeProvider.GetUtcNow(), null)
        ], cancellationToken);
        await AuditAsync(actor, "document.checkout.release-request", nameof(PdmDocument), documentId.ToString(), $"当前编辑人：{current.CheckedOutBy}；原因：{reason}", cancellationToken);
        var summary = (await ListEditLocksAsync(actor, role, cancellationToken, documentId)).FirstOrDefault();
        if (summary is null) throw new PdmConflictException("该图档已结束编辑，请刷新后直接点击编辑。");
        return summary;
    }

    public async Task<PdmDocument> ForceReleaseEditLockAsync(Guid documentId, string actor, UserRole role, string reason, CancellationToken cancellationToken, Guid? sessionId = null, DateTimeOffset? checkedOutAt = null)
    {
        var current = await repository.FindDocumentAsync(documentId, cancellationToken) ?? throw new PdmNotFoundException("图档不存在。");
        if (string.IsNullOrWhiteSpace(current.CheckedOutBy)) throw new PdmConflictException("图档当前没有编辑权限可释放。");
        var owned = string.Equals(current.CheckedOutBy, actor, StringComparison.OrdinalIgnoreCase);
        await RequirePermissionAsync(actor, role, owned ? PermissionCodes.DocumentEdit : PermissionCodes.DocumentLockForceRelease, cancellationToken);
        await RequireDocumentAccessAsync(documentId, actor, role, owned ? FolderAccess.View | FolderAccess.Edit : FolderAccess.View, cancellationToken);
        var project = await repository.FindProjectAsync(current.ProjectId, cancellationToken) ?? throw new PdmNotFoundException("项目不存在。");
        if (!owned && !await AuthorizationPolicy.CanAsync(repository, project.Id, actor, PermissionCodes.DocumentLockForceRelease, cancellationToken)) throw new UnauthorizedAccessException("当前账号没有结束其他人员异常占用的权限。");
        if (sessionId.HasValue != checkedOutAt.HasValue || sessionId == Guid.Empty)
            throw new PdmRuleException("请刷新图档列表后重新选择要释放的编辑权限。");
        if (sessionId.HasValue && (current.CheckoutSessionId != sessionId || current.CheckedOutAt != checkedOutAt))
            throw new PdmConflictException("编辑会话已经变化，原释放请求已取消，请刷新后重试。");
        var settings = await repository.GetSystemSettingsAsync(cancellationToken);
        var now = timeProvider.GetUtcNow();
        var heartbeatBefore = now.AddMinutes(-Math.Max(settings.CheckoutOfflineGraceMinutes, settings.CheckoutLeaseMinutes));
        if ((current.CheckoutLastHeartbeatAt ?? current.CheckedOutAt ?? current.UpdatedAt) >= heartbeatBefore
            || current.CheckoutLeaseExpiresAt >= now)
            throw new PdmRuleException("编辑人员仍在线或处于离线保护期，请先点击“我需要编辑”。");
        reason = RequiredReason(reason);
        var priorOwner = current.CheckedOutBy;
        var priorSession = current.CheckoutSessionId;
        var updated = priorSession is Guid activeSession && current.CheckedOutAt is DateTimeOffset started
            ? await repository.ReclaimCheckoutAsync(documentId, activeSession, started, heartbeatBefore, now, cancellationToken)
            : await repository.ForceReleaseOfflineCheckoutAsync(documentId, priorSession, heartbeatBefore, now, cancellationToken);
        await AuditAsync(actor, "document.checkout.force-release", nameof(PdmDocument), documentId.ToString(), $"原编辑人：{priorOwner}；原会话：{priorSession}；电脑：{current.CheckoutMachine ?? "未知"}；原因：{reason}", cancellationToken);
        return updated;
    }

    public async Task<PdmDocument> CloseEditAsync(Guid documentId, string actor, UserRole role, Guid sessionId, DateTimeOffset checkedOutAt, string sha256, bool draftPreserved, CancellationToken cancellationToken)
    {
        await RequirePermissionAsync(actor, role, PermissionCodes.DocumentEdit, cancellationToken);
        await RequireDocumentAccessAsync(documentId, actor, role, FolderAccess.View | FolderAccess.Edit, cancellationToken);
        var current = await RequireDocumentAsync(documentId, cancellationToken);
        if (current.CheckedOutBy is null) return current; // Response loss: ending an already closed edit is safe.
        if (current.CheckoutSessionId != sessionId || !string.Equals(current.CheckedOutBy, actor, StringComparison.OrdinalIgnoreCase))
            throw new PdmConflictException("编辑会话已变化，本地草稿已保留，请重新打开图档核对版本。");
        if (string.IsNullOrWhiteSpace(sha256)) throw new PdmRuleException("无法校验本地图档，已保留编辑状态。请保存文件后重试。");
        var updated = await repository.CloseCheckoutAsync(documentId, actor, sessionId, checkedOutAt, sha256, draftPreserved, cancellationToken);
        await AuditAsync(actor, "document.edit.auto-close", nameof(PdmDocument), documentId.ToString(), draftPreserved ? "已校验本机恢复草稿，自动结束编辑" : "文件无变化，自动结束编辑", cancellationToken);
        return updated;
    }

    private async Task NotifyEditHandoffAsync(PdmDocument prior, string? handoffTo, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(handoffTo)) return;
        var senderName = prior.CheckedOutBy is { } owner
            ? (await repository.FindUserAsync(owner, cancellationToken))?.DisplayName
            : null;
        await EditNoticeAsync([handoffTo], "EditLockHandoff", "请接收图档交接", $"{(string.IsNullOrWhiteSpace(senderName) ? "姓名待补充" : senderName)}已将{prior.FileName}存档并交接给您，请在5分钟内从PLM获取最新版本并编辑。", prior.ProjectId, $"edit-handoff:{prior.Id:N}:{prior.CheckoutSessionId:N}:{prior.CheckedOutAt?.UtcTicks}", cancellationToken);
        await AuditAsync(prior.CheckedOutBy ?? "system", "document.checkout.handoff", nameof(PdmDocument), prior.Id.ToString(), "存档后定向交接给" + handoffTo + "；预留5分钟", cancellationToken);
    }

    public async Task<(PdmDocument Document, DocumentVersion Version)> RestoreVersionAsync(
        Guid documentId,
        Guid sourceVersionId,
        string actor,
        UserRole role,
        string changeNote,
        CancellationToken cancellationToken,
        Guid? operationId = null,
        Guid? expectedVersionId = null,
        Guid? checkoutSessionId = null)
    {
        if (operationId is null || operationId == Guid.Empty || expectedVersionId is null || expectedVersionId == Guid.Empty)
            throw new PdmRuleException("恢复历史版本需要操作编号和当前基准版本，请刷新页面或升级客户端后重试。");
        var note = RequiredComment(changeNote, "恢复说明");
        await RequirePermissionAsync(actor, role, PermissionCodes.DocumentEdit, cancellationToken);
        var document = await RequireDocumentAsync(documentId, cancellationToken);
        await RequireDocumentAccessAsync(documentId, actor, role, FolderAccess.View | FolderAccess.Edit, cancellationToken);
        var requestHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(
            new { operation = "restore", documentId, sourceVersionId, expectedVersionId, checkoutSessionId, note }))));
        var existing = await repository.FindArchiveBatchAsync(operationId.Value, cancellationToken);
        if (existing is not null)
        {
            var result = ArchiveBatchRules.RequireMatchingReceipt(existing, actor, requestHash).Results.Single();
            return (result.Document, result.Version!);
        }
        var project = await RequireProjectSubmissionAccessAsync(document.ProjectId, actor, role, "恢复历史版本", cancellationToken);
        if (!project.IsActive) throw new PdmConflictException("项目已停用，不能恢复历史版本。");
        ArchiveBatchRules.ValidateRestoreSession(document, actor, checkoutSessionId);
        await EnsureDrawingReviewEditAllowedAsync(documentId, null, "恢复历史版本", cancellationToken);
        var latest = (await repository.ListDocumentVersionsAsync(documentId, cancellationToken, 1)).FirstOrDefault();
        ArchiveVersionGuard.ValidateBaseVersion(latest?.Id, expectedVersionId, true);
        var source = await repository.FindDocumentVersionAsync(documentId, sourceVersionId, cancellationToken)
            ?? throw new PdmNotFoundException("历史版本不存在。");
        var stored = new StoredFile(source.StorageRelativePath, source.FileLength, source.Sha256, source.CreatedAt);
        await fileStorage.VerifyVersionReadAsync(project, stored, cancellationToken);
        await ValidateArchivedReferencesAsync(source.ReferenceSnapshot, documentId, cancellationToken);
        var currentTree = await repository.GetLatestReferenceSnapshotAsync(project.Id, cancellationToken);
        var isRoot = currentTree is not null && ProjectReferenceForest.Roots(currentTree).Any(root => root.DocumentId == documentId);
        var snapshot = new CadReferenceSnapshot(Guid.NewGuid(), project.Id, documentId, timeProvider.GetUtcNow(), actor,
            source.ReferenceSnapshot, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(source.ReferenceSnapshot)))));
        var commit = new DocumentVersionCommit(stored, note, source.PropertySnapshot, snapshot, source.MechanicalBomSnapshot,
            source.ElectricalBomSnapshot, source.Id, $"由{source.Revision.Display}恢复生成新的工作版本", IsProjectRoot: isRoot)
        { ExpectedVersionId = expectedVersionId, RequireBaseVersion = true, IsHistoricalRestore = true };
        var receipt = await repository.CheckInBatchVersionsAsync(operationId.Value, requestHash, actor,
            checkoutSessionId ?? operationId.Value, [new(documentId, commit, RestoreHistoricalVersion: true, ExpectedCheckoutSessionId: checkoutSessionId)], cancellationToken);
        var saved = receipt.Results.Single();
        return (saved.Document, saved.Version!);
    }

    public async Task<DocumentVersionComparison> CompareVersionsAsync(Guid documentId, Guid leftVersionId, Guid rightVersionId, string actor, UserRole role, CancellationToken cancellationToken)
    {
        await RequirePermissionAsync(actor, role, PermissionCodes.ProjectContentView, cancellationToken);
        await RequireDocumentReadAccessAsync(documentId, actor, role, cancellationToken);
        _ = await RequireDocumentAsync(documentId, cancellationToken);
        var left = await repository.FindDocumentVersionAsync(documentId, leftVersionId, cancellationToken)
            ?? throw new PdmNotFoundException("左侧历史版本不存在。");
        var right = await repository.FindDocumentVersionAsync(documentId, rightVersionId, cancellationToken)
            ?? throw new PdmNotFoundException("右侧历史版本不存在。");
        var comparison = DocumentVersionDiff.Compare(left, right);
        await AuditAsync(actor, "document.version.compare", nameof(PdmDocument), documentId.ToString(), $"{left.Revision.Display} -> {right.Revision.Display}", cancellationToken);
        return comparison;
    }

    public Task<DocumentVersion> PublishVersionAsync(Guid documentId, Guid sourceVersionId, Guid releasePackageId, Guid approvalTaskId, string actor, UserRole role, CancellationToken cancellationToken) =>
        throw new PdmRuleException("单图档直接发布已停用；请在发布包最终批准后由服务器统一生成STEP/PDF并形成正式版本。");

    public async Task AuditVersionReadAsync(Guid documentId, Guid versionId, string actor, UserRole role, string action, CancellationToken cancellationToken)
    {
        await RequirePermissionAsync(actor, role, PermissionCodes.ProjectContentView, cancellationToken);
        await RequireDocumentAccessAsync(documentId, actor, role,
            action is "document.version.download" or "document.version.read" or "document.production.download" ? FolderAccess.View | FolderAccess.Download : FolderAccess.View, cancellationToken);
        _ = await RequireDocumentAsync(documentId, cancellationToken);
        if (versionId != Guid.Empty)
        {
            _ = await repository.FindDocumentVersionAsync(documentId, versionId, cancellationToken)
                ?? throw new PdmNotFoundException("历史版本不存在。");
        }
        await AuditAsync(actor, action, nameof(DocumentVersion), versionId.ToString(), documentId.ToString(), cancellationToken);
    }

    public async Task<ControlledOpenManifest> CreateControlledOpenManifestAsync(
        Guid documentId,
        Guid? versionId,
        bool releasedOnly,
        bool forEdit,
        string actor,
        UserRole role,
        CancellationToken cancellationToken,
        bool resolveLegacyReferences = false,
        bool treeScopeOnly = false,
        bool allowMissingComponents = false,
        bool useLatestModelReferences = false,
        bool includeReferenceScopeStamp = false)
    {
        var rootDocument = await repository.FindDocumentAsync(documentId, cancellationToken)
            ?? throw new PdmNotFoundException("图档不存在。");
        var project = await repository.FindProjectAsync(rootDocument.ProjectId, cancellationToken)
            ?? throw new PdmNotFoundException("项目不存在。");
        if (!await repository.HasProjectContentReadAccessAsync(project.Id, actor, role, cancellationToken))
        {
            throw new UnauthorizedAccessException("当前用户没有该项目目录下图档的对应操作权限。");
        }
        var projectFolders = await repository.ListProjectFoldersAsync(project.Id, actor, role, cancellationToken);
        var currentProjectDocuments = await repository.ListDocumentsAsync(project.Id, cancellationToken);
        var currentProjectDocumentsById = currentProjectDocuments.ToDictionary(document => document.Id);
        var storageProjectsByDocument = currentProjectDocuments.ToDictionary(document => document.Id, _ => project);
        void RequireProjectDocumentAccess(PdmDocument document, FolderAccess requiredAccess)
        {
            var folder = document.FolderId is null
                ? projectFolders.FirstOrDefault(item => item.TargetProjectId == document.ProjectId && item.TemplateKey == "mechanical.project")
                : projectFolders.FirstOrDefault(item => item.Id == document.FolderId.Value);
            if (folder is null || (folder.EffectiveAccess & requiredAccess) != requiredAccess)
            {
                throw new UnauthorizedAccessException("当前用户没有该项目目录下图档的对应操作权限。");
            }
        }
        RequireProjectDocumentAccess(rootDocument, forEdit ? FolderAccess.View | FolderAccess.Edit : FolderAccess.View);
        if (forEdit)
        {
            await RequirePermissionAsync(actor, role, PermissionCodes.DocumentEdit, cancellationToken);
            if (releasedOnly || versionId.HasValue)
            {
                throw new PdmRuleException("编辑模式只能获取当前最新受控版本；历史版和正式版只能只读打开。");
            }
        }

        var projectVersions = await repository.ListProjectDocumentVersionsAsync(project.Id, cancellationToken);
        var versionsByDocument = projectVersions
            .GroupBy(version => version.DocumentId)
            .ToDictionary(
                group => group.Key,
                group => (IReadOnlyList<DocumentVersion>)group.OrderByDescending(version => version.CreatedAt).ToArray());
        var rootVersions = versionsByDocument.GetValueOrDefault(documentId) ?? Array.Empty<DocumentVersion>();
        var rootVersion = versionId.HasValue
            ? rootVersions.SingleOrDefault(item => item.Id == versionId.Value)
            : releasedOnly
                ? rootVersions.FirstOrDefault(item => item.Status == DocumentVersionStatus.Released)
                : rootVersions.FirstOrDefault(item => item.Revision.Display.Equals(rootDocument.Revision.Display, StringComparison.OrdinalIgnoreCase))
                    ?? rootVersions.FirstOrDefault();
        if (rootVersion is null)
        {
            throw new PdmNotFoundException(releasedOnly ? "该图档尚无正式发布版本。" : "该图档尚无可打开的受控版本。");
        }

        if (forEdit
            && rootDocument.CheckedOutBy is not null
            && !rootDocument.CheckedOutBy.Equals(actor, StringComparison.OrdinalIgnoreCase))
        {
            throw new PdmConflictException($"图档正在由{rootDocument.CheckedOutBy}编辑。");
        }

        var files = new List<ControlledOpenFile>();
        using var scopeStamp = includeReferenceScopeStamp && forEdit
            ? IncrementalHash.CreateHash(HashAlgorithmName.SHA256) : null;
        var warnings = new List<string>();
        var referenceIssues = new List<ControlledOpenReferenceIssue>();
        void MissingReference(DocumentReferenceNode reference, string message)
        {
            if (!allowMissingComponents) warnings.Add(message);
            referenceIssues.Add(new(reference.InstancePath, reference.FileName, "", message));
        }
        var filesByDocument = new Dictionary<Guid, ControlledOpenFile>();
        var normalizedConflictDocumentIds = new HashSet<Guid>();
        var fileNames = new Dictionary<string, Guid>(StringComparer.OrdinalIgnoreCase);
        var allowCurrentVersionFallback = !versionId.HasValue && !releasedOnly;
        var usesLatestModelReferences = useLatestModelReferences && allowCurrentVersionFallback && rootDocument.Kind == DocumentKind.Assembly;
        var nativeIndexes = await repository.ListNativeReferenceIndexesAsync(project.Id, cancellationToken);
        var authorizedDocumentIds = new HashSet<Guid> { documentId };
        async Task<IReadOnlyList<DocumentVersion>> ListOpenVersionsAsync(Guid targetDocumentId)
        {
            if (versionsByDocument.TryGetValue(targetDocumentId, out var cachedVersions))
            {
                return cachedVersions;
            }
            var loadedVersions = await repository.ListDocumentVersionsAsync(targetDocumentId, cancellationToken);
            versionsByDocument[targetDocumentId] = loadedVersions;
            return loadedVersions;
        }
        // F03: expand only from a captured native file inventory, not old feature-source discovery.
        if (rootVersion.ReferenceSnapshot.UsesNativeFileInventory) treeScopeOnly = false;
        var scopedRoot = treeScopeOnly ? ArchiveSafety.StructureOnly(rootVersion.ReferenceSnapshot) : rootVersion.ReferenceSnapshot;
        var restoredLegacyDrawingModels = false;
        if (rootDocument.Kind == DocumentKind.Drawing
            && !scopedRoot.Children.Any(node => node.Kind is DocumentKind.Part or DocumentKind.Assembly))
        {
            var relatedModels = (await repository.ListDocumentRelationsAsync(project.Id, cancellationToken))
                .Where(relation => relation.DrawingDocumentId == documentId)
                .Select(relation => relation.ModelDocumentId).Distinct().ToArray();
            if (relatedModels.Length > 0 && allowMissingComponents && (!allowCurrentVersionFallback || !resolveLegacyReferences))
                MissingReference(scopedRoot, "工程图未固定关联模型版本，已保留工程图和原视图。");
            else if (relatedModels.Length > 0)
            {
                if (!allowCurrentVersionFallback)
                    throw new PdmRuleException("该工程图历史快照未记录模型引用版本，不能用当前模型替代。请先核对原始图模版本并补齐引用。");
                if (!resolveLegacyReferences)
                    throw new PdmReferenceVersionConfirmationException("该工程图旧存档未记录模型引用版本，按已登记图模关系获取最新受控模型需要明确确认。");
                var models = new List<DocumentReferenceNode>();
                foreach (var modelId in relatedModels)
                {
                    // Only existing, explicit relationships may repair a legacy manifest.
                    // File-name guesses and changes to immutable snapshots are not allowed.
                    var model = await repository.FindDocumentAsync(modelId, cancellationToken)
                        ?? throw new PdmNotFoundException("工程图已登记的关联模型不存在，请核对图模关系。");
                    if (model.Kind == DocumentKind.Drawing) throw new PdmRuleException("工程图关联的模型类型无效，请核对图模关系。");
                    var modelProject = await repository.FindProjectAsync(model.ProjectId, cancellationToken)
                        ?? throw new PdmNotFoundException("工程图关联模型所属项目不存在。");
                    if (!await repository.HasProjectContentReadAccessAsync(modelProject.Id, actor, role, cancellationToken))
                        throw new UnauthorizedAccessException("当前用户没有工程图关联模型所属项目的内容读取权限。");
                    await RequireDocumentAccessAsync(model.Id, actor, role, FolderAccess.View, cancellationToken);
                    storageProjectsByDocument[model.Id] = modelProject;
                    authorizedDocumentIds.Add(model.Id);
                    var history = await ListOpenVersionsAsync(model.Id);
                    var latest = history.FirstOrDefault(item => item.Revision.Display == model.Revision.Display) ?? history.FirstOrDefault()
                        ?? throw new PdmNotFoundException($"工程图关联模型{model.FileName}尚无受控存档版本。");
                    models.Add(latest.ReferenceSnapshot with { Revision = latest.Revision });
                }
                scopedRoot = scopedRoot with { Children = [.. scopedRoot.Children, .. models] };
                restoredLegacyDrawingModels = true;
                warnings.Add("工程图旧存档缺少模型引用版本，本次经确认按已登记图模关系获取最新受控模型；历史快照保持不变。");
            }
        }
        if (usesLatestModelReferences || allowCurrentVersionFallback && resolveLegacyReferences)
        {
            var currentDesigns = versionsByDocument.Where(pair => pair.Value.Count > 0).ToDictionary(pair => pair.Key, pair =>
            {
                var currentVersion = pair.Value.FirstOrDefault(item => currentProjectDocumentsById.TryGetValue(pair.Key, out var document)
                    && item.Revision.Display == document.Revision.Display) ?? pair.Value[0];
                return (treeScopeOnly ? ArchiveSafety.StructureOnly(currentVersion.ReferenceSnapshot) : currentVersion.ReferenceSnapshot)
                    with { Revision = currentVersion.Revision };
            });
            if (restoredLegacyDrawingModels) currentDesigns[documentId] = scopedRoot with { Revision = rootVersion.Revision };
            if (usesLatestModelReferences)
            {
                // Keep the selected root's archived structure and resolve its model
                // occurrences against each child's current design for this open only.
                currentDesigns[documentId] = scopedRoot with { Revision = rootVersion.Revision };
                var visited = new HashSet<Guid> { documentId };
                var pending = new Queue<DocumentReferenceNode>(scopedRoot.Children);
                while (pending.TryDequeue(out var reference))
                {
                    if (reference.Kind == DocumentKind.Drawing || reference.Status == ReferenceNodeStatus.Virtual) continue;
                    if (reference.DocumentId is not Guid id)
                    {
                        foreach (var child in reference.Children) pending.Enqueue(child);
                        continue;
                    }
                    if (!visited.Add(id)) continue;
                    if (!currentDesigns.ContainsKey(id) && !currentProjectDocumentsById.ContainsKey(id))
                    {
                        var external = await repository.FindDocumentAsync(id, cancellationToken);
                        if (external is null)
                        {
                            if (allowMissingComponents) continue; // The manifest pass records this omission once.
                            throw new PdmNotFoundException($"引用图档{reference.FileName}不存在。");
                        }
                        if (!await repository.HasProjectContentReadAccessAsync(external.ProjectId, actor, role, cancellationToken))
                            throw new UnauthorizedAccessException("当前用户没有引用图档所属项目的内容读取权限。");
                        await RequireDocumentAccessAsync(id, actor, role, FolderAccess.View, cancellationToken);
                        var latest = (await ListOpenVersionsAsync(id)).FirstOrDefault();
                        if (latest != null) currentDesigns[id] = (treeScopeOnly ? ArchiveSafety.StructureOnly(latest.ReferenceSnapshot) : latest.ReferenceSnapshot)
                            with { Revision = latest.Revision };
                    }
                    var source = currentDesigns.GetValueOrDefault(id);
                    foreach (var child in (source ?? reference).Children) pending.Enqueue(child);
                    if (source != null && source.Configuration != reference.Configuration)
                        foreach (var child in reference.Children) pending.Enqueue(child);
                }
            }
            var effectiveIndexes = nativeIndexes.Select(index =>
            {
                if (index.DocumentId is not Guid id || !currentDesigns.TryGetValue(id, out var design)
                    || index.Revision == design.Revision || !versionsByDocument.TryGetValue(id, out var history)) return index;
                var captured = history.FirstOrDefault(version => version.Revision == index.Revision);
                var currentVersion = history.FirstOrDefault(version => version.Revision == design.Revision);
                // Publishing identical native bytes changes the label, not the file's dependencies.
                return captured != null && currentVersion != null
                    && string.Equals(captured.Sha256, currentVersion.Sha256, StringComparison.OrdinalIgnoreCase)
                    ? index with { Revision = design.Revision } : index;
            }).ToArray();
            scopedRoot = WorkingReferenceTree.Resolve(scopedRoot, currentDesigns, effectiveIndexes);
        }
        var nodes = FlattenOpenNodes(scopedRoot).OrderBy(node => node.IsContextReference || node.ReferenceTypeUnverified ? 1 : 0).ToList();
        var declaredDocuments = nodes.Where(node => node.DocumentId.HasValue && node.Revision.HasValue
                && !node.IsContextReference && !node.ReferenceTypeUnverified
                && node.Status is not (ReferenceNodeStatus.Virtual or ReferenceNodeStatus.Missing))
            .Select(node => node.DocumentId!.Value).ToHashSet();
        var addedNativeSupportingPins = new HashSet<(Guid DocumentId, RevisionLabel Revision)>();
        var addedNativeSupportingIndexes = new HashSet<int>();
        var contextExpansionIndexes = new HashSet<int>();
        var expandedContextVersions = new HashSet<Guid>();
        var expandedDrawingModelVersions = new HashSet<Guid>();
        for (var index = 0; index < nodes.Count; index++)
        {
            var node = nodes[index];
            var isRoot = index == 0;
            var isContext = ArchiveDeferredReferences.IsDeferred(node);
            var optionalCurrentDrawing = allowCurrentVersionFallback
                && !isRoot
                && node.Kind == DocumentKind.Drawing;
            var nativeComponent = !isRoot && node.Kind is DocumentKind.Part or DocumentKind.Assembly;
            var requiredDrawingModel = !allowMissingComponents && forEdit && nativeComponent && rootDocument.Kind == DocumentKind.Drawing
                && scopedRoot.Children.Contains(node);
            var optionalMissingComponent = allowMissingComponents && !isRoot;
            var supplementalNativeResource = addedNativeSupportingIndexes.Contains(index);
            var allowReferenceVersionFallback = allowCurrentVersionFallback && !supplementalNativeResource;
            try
            {
            if (node.Status == ReferenceNodeStatus.Missing)
            {
                if (optionalCurrentDrawing || optionalMissingComponent)
                {
                    MissingReference(node, $"引用文件{node.FileName}缺失，本次按缺失引用打开。");
                    continue;
                }
                throw new PdmRuleException($"引用文件{node.FileName}缺失，不能生成完整打开清单。");
            }
            if (node.Status == ReferenceNodeStatus.Virtual)
            {
                continue;
            }
            Guid referencedDocumentId;
            if (node.DocumentId.HasValue)
            {
                referencedDocumentId = node.DocumentId.Value;
            }
            else
            {
                if (!allowCurrentVersionFallback || optionalMissingComponent)
                {
                    if (optionalMissingComponent)
                    {
                        MissingReference(node, $"引用文件{node.FileName}尚未登记，本次按缺失引用打开。");
                        continue;
                    }
                    throw new PdmRuleException($"引用文件{node.FileName}尚未登记，不能生成完整打开清单。");
                }

                var referencedFileName = Path.GetFileName(node.FileName);
                var matches = currentProjectDocuments
                    .Where(document => document.FileName.Equals(referencedFileName, StringComparison.OrdinalIgnoreCase))
                    .ToArray();
                if (matches.Length == 0)
                {
                    if (optionalCurrentDrawing || optionalMissingComponent)
                    {
                        MissingReference(node, $"引用文件{node.FileName}尚未登记，本次按缺失引用打开。");
                        continue;
                    }
                    throw new PdmRuleException($"引用文件{node.FileName}尚未登记，不能生成完整打开清单。");
                }
                if (matches.Length > 1)
                {
                    throw new PdmRuleException($"项目中存在多个同名图档{node.FileName}，不能安全关联。");
                }

                referencedDocumentId = matches[0].Id;
            }

            if (!isRoot && !authorizedDocumentIds.Contains(referencedDocumentId))
            {
                if (currentProjectDocumentsById.TryGetValue(referencedDocumentId, out var referencedDocument))
                {
                    RequireProjectDocumentAccess(referencedDocument, FolderAccess.View);
                }
                else
                {
                    var externalDocument = await repository.FindDocumentAsync(referencedDocumentId, cancellationToken)
                        ?? throw new PdmNotFoundException($"引用图档{node.FileName}不存在。");
                    var externalProject = await repository.FindProjectAsync(externalDocument.ProjectId, cancellationToken)
                        ?? throw new PdmNotFoundException($"引用图档{node.FileName}所属项目不存在。");
                    if (!await repository.HasProjectContentReadAccessAsync(externalProject.Id, actor, role, cancellationToken))
                        throw new UnauthorizedAccessException("当前用户没有引用图档所属项目的内容读取权限。");
                    await RequireDocumentAccessAsync(referencedDocumentId, actor, role, FolderAccess.View, cancellationToken);
                    storageProjectsByDocument[referencedDocumentId] = externalProject;
                }
                authorizedDocumentIds.Add(referencedDocumentId);
            }

            DocumentVersion? version;
            if (contextExpansionIndexes.Contains(index) && filesByDocument.ContainsKey(referencedDocumentId)) continue;
            if (isContext && filesByDocument.TryGetValue(referencedDocumentId, out var contextFile))
            {
                // The explicitly opened file and its pinned drivers take precedence
                // over the environment's older view of that same file.
                version = (await ListOpenVersionsAsync(referencedDocumentId)).Single(item => item.Id == contextFile.VersionId);
            }
            else if (isRoot)
            {
                if (referencedDocumentId != documentId)
                {
                    throw new PdmRuleException("版本引用快照的根图档与所选图档不一致。");
                }
                version = rootVersion;
            }
            else
            {
                var versions = await ListOpenVersionsAsync(referencedDocumentId);
                if (node.Revision is null)
                {
                    if (versionId.HasValue || releasedOnly || optionalMissingComponent && !resolveLegacyReferences)
                    {
                        if (optionalMissingComponent)
                        {
                            MissingReference(node, $"引用文件{node.FileName}未记录引用版本，本次按缺失引用打开。");
                            continue;
                        }
                        throw new PdmRuleException($"引用文件{node.FileName}的快照未记录版本，不能用当前最新版本替代。");
                    }

                    if (versions.Count > 0 && !resolveLegacyReferences)
                        throw new PdmReferenceVersionConfirmationException($"引用文件{node.FileName}未记录引用版本，采用最新受控版本需要明确确认。");
                    version = versions.FirstOrDefault();
                    if (version is null && allowCurrentVersionFallback && !requiredDrawingModel)
                    {
                        MissingReference(node, $"引用文件{node.FileName}尚未形成受控版本，本次按缺失引用打开。");
                        continue;
                    }
                    if (version is null)
                    {
                        throw new PdmNotFoundException($"引用文件{node.FileName}尚无可用的最新受控版本。");
                    }
                }
                else
                {
                    var referencedRevision = node.Revision.GetValueOrDefault().Display;
                    version = versions.FirstOrDefault(item => item.Revision.Display.Equals(referencedRevision, StringComparison.OrdinalIgnoreCase));
                    if (version is null && allowReferenceVersionFallback && (!optionalMissingComponent || resolveLegacyReferences))
                    {
                        if (versions.Count > 0 && !resolveLegacyReferences)
                            throw new PdmReferenceVersionConfirmationException($"引用文件{node.FileName}的存档版本{referencedRevision}不存在，采用最新受控版本需要明确确认。");
                        version = versions.FirstOrDefault();
                        if (version is null)
                        {
                            if (requiredDrawingModel)
                                throw new PdmNotFoundException($"工程图关联的模型{node.FileName}尚无可用受控版本，无法获取编辑权限。");
                            MissingReference(node, $"引用文件{node.FileName}尚未形成受控版本，本次按缺失引用打开。");
                            continue;
                        }
                        warnings.Add($"引用文件{node.FileName}的快照版本{referencedRevision}不存在，已使用最新受控版本{version.Revision.Display}。");
                    }
                    if (version is null)
                    {
                        if (optionalMissingComponent)
                        {
                            MissingReference(node, $"引用文件{node.FileName}的受控版本{referencedRevision}不存在，本次按缺失引用打开。");
                            continue;
                        }
                        throw new PdmNotFoundException($"引用文件{node.FileName}的受控版本{referencedRevision}不存在。");
                    }
                }
            }

            if (isContext && expandedContextVersions.Add(version.Id))
            {
                foreach (var reference in FlattenOpenNodes(version.ReferenceSnapshot).Skip(1)
                    .Where(reference => reference.Kind != DocumentKind.Drawing).OrderBy(reference => reference.IsContextReference || reference.ReferenceTypeUnverified ? 1 : 0))
                {
                    contextExpansionIndexes.Add(nodes.Count);
                    nodes.Add(reference);
                }
            }
            // Direct drawing models require their exact assembly tree. Deferred design
            // contexts were expanded above and must keep that context's precedence.
            if (rootDocument.Kind == DocumentKind.Drawing && !isRoot && !isContext
                && node.Kind == DocumentKind.Assembly && node.Children.Count == 0
                && expandedDrawingModelVersions.Add(version.Id))
            {
                nodes.AddRange(FlattenOpenNodes(treeScopeOnly ? ArchiveSafety.StructureOnly(version.ReferenceSnapshot) : version.ReferenceSnapshot).Skip(1)
                    .Where(reference => reference.Kind != DocumentKind.Drawing));
            }
            if (filesByDocument.TryGetValue(referencedDocumentId, out var existing))
            {
                if (normalizedConflictDocumentIds.Contains(referencedDocumentId))
                {
                    continue;
                }
                if (existing.VersionId != version.Id)
                {
                    if (!allowReferenceVersionFallback)
                    {
                        throw new PdmRuleException($"同一图档{node.FileName}在快照中引用了不同版本，不能安全打开。");
                    }

                    var currentDocument = currentProjectDocuments.FirstOrDefault(document => document.Id == referencedDocumentId)
                        ?? throw new PdmNotFoundException($"引用文件{node.FileName}已不在当前项目中。");
                    var currentVersions = await ListOpenVersionsAsync(referencedDocumentId);
                    if (!resolveLegacyReferences)
                        throw new PdmReferenceVersionConfirmationException($"引用快照包含同一图档的不同版本：{node.FileName}（{existing.Revision}、{version.Revision.Display}）。请明确确认更新引用后再打开，系统未自动替换子件版本。");
                    var currentVersion = currentVersions.FirstOrDefault(item =>
                            item.Revision.Display.Equals(currentDocument.Revision.Display, StringComparison.OrdinalIgnoreCase))
                        ?? currentVersions.FirstOrDefault()
                        ?? throw new PdmNotFoundException($"引用文件{node.FileName}尚无可用的最新受控版本。");
                    await fileStorage.ValidateStoredFileMetadataAsync(
                        project,
                        new StoredFile(currentVersion.StorageRelativePath, currentVersion.FileLength, currentVersion.Sha256, currentVersion.CreatedAt),
                        cancellationToken);
                    var normalized = existing with
                    {
                        VersionId = currentVersion.Id,
                        Revision = currentVersion.Revision.Display,
                        DrawingVersion = currentVersion.DrawingVersion,
                        FileLength = currentVersion.FileLength,
                        Sha256 = currentVersion.Sha256
                    };
                    files[files.FindIndex(item => item.DocumentId == referencedDocumentId)] = normalized;
                    filesByDocument[referencedDocumentId] = normalized;
                    normalizedConflictDocumentIds.Add(referencedDocumentId);
                    warnings.Add($"引用文件{node.FileName}在当前快照中记录了多个版本（{existing.Revision}、{version.Revision.Display}），已统一使用最新受控版本{currentVersion.Revision.Display}。");
                }
                continue;
            }

            var fileName = Path.GetFileName(node.FileName);
            if (string.IsNullOrWhiteSpace(fileName))
            {
                throw new PdmRuleException("引用快照包含无效文件名。");
            }
            if (fileNames.TryGetValue(fileName, out var conflictingDocumentId) && conflictingDocumentId != referencedDocumentId)
            {
                throw new PdmRuleException($"项目中存在同名文件{fileName}，不能放入同一受控工作区。");
            }

            var isolated = ArchiveSafety.NativeCopy(nativeIndexes, referencedDocumentId, version);
            var storageProject = storageProjectsByDocument[referencedDocumentId];
            try
            {
                await fileStorage.ValidateStoredFileMetadataAsync(
                    storageProject,
                    new StoredFile(version.StorageRelativePath, version.FileLength, version.Sha256, version.CreatedAt),
                    cancellationToken);
                if (isolated != null)
                {
                    await fileStorage.ValidateStoredFileMetadataAsync(storageProject,
                        new StoredFile(isolated.RelativePath, isolated.Length, isolated.Sha256, version.CreatedAt), cancellationToken);
                }
            }
            catch (PdmNotFoundException) when (optionalMissingComponent)
            {
                MissingReference(node, $"引用文件{fileName}的存档副本缺失，本次按缺失引用打开。");
                continue;
            }
            var item = new ControlledOpenFile(
                referencedDocumentId,
                version.Id,
                version.Revision.Display,
                fileName,
                fileName,
                version.FileLength,
                version.Sha256,
                node.Configuration,
                isRoot) { DrawingVersion = version.DrawingVersion };
            if (isolated != null)
            {
                item = item with { NativeIsolation = isolated };
            }
            item = item with { IsNativeIsolated = isolated != null || version.ReferenceSnapshot.NativeIsolationVerified
                || nativeIndexes.Any(index => index.DocumentId == referencedDocumentId && index.Revision == version.Revision
                    && index.NativeIsolation == null && index.NativeIsolationVerified) };
            if (scopeStamp != null && version.ReferenceSnapshot.Kind != DocumentKind.Drawing)
            {
                // The same manifest inventory can still describe a different reference
                // scope. Pin the saved snapshots, including driver/environment roles.
                scopeStamp.AppendData(JsonSerializer.SerializeToUtf8Bytes(new { item, version.ReferenceSnapshot }));
            }
            files.Add(item);
            filesByDocument.Add(referencedDocumentId, item);
            fileNames[fileName] = referencedDocumentId;
            // A compact occurrence may omit auxiliary files recorded on its exact native version.
            // Keep the enclosing snapshot's pins and complete only the verified file inventory.
            if (!treeScopeOnly && !isContext && nativeComponent && version.ReferenceSnapshot.UsesNativeFileInventory)
            {
                foreach (var support in ArchiveSafety.PinnedNativeSupportingFiles(version.ReferenceSnapshot))
                {
                    var supportId = support.DocumentId!.Value;
                    if (declaredDocuments.Contains(supportId)
                        || !addedNativeSupportingPins.Add((supportId, support.Revision!.Value))) continue;
                    addedNativeSupportingIndexes.Add(nodes.Count);
                    nodes.Add(support);
                }
            }
            foreach (var warning in version.ReferenceSnapshot.ReferenceWarnings ?? [])
                if (ArchiveWarningPolicy.TryReadToolboxReferenceWarning(warning, out var toolboxPath, out var toolboxInstance))
                    referenceIssues.Add(new(toolboxInstance, Path.GetFileName(toolboxPath.Replace('\\', '/')), toolboxPath, warning)
                        { IsToolbox = true, OwnerDocumentId = referencedDocumentId });
                else if (ArchiveWarningPolicy.IsReferenceDiagnosticMessage(warning))
                    referenceIssues.Add(new(node.InstancePath, node.FileName, "", warning) { OwnerDocumentId = referencedDocumentId });
            }
            catch (PdmNotFoundException) when (optionalMissingComponent)
            {
                MissingReference(node, $"引用图档{node.FileName}缺少已登记的文件或版本。");
            }
            catch (UnauthorizedAccessException) when (optionalMissingComponent && supplementalNativeResource)
            {
                MissingReference(node, $"辅助引用{node.FileName}无读取权限，本次按缺失引用打开。");
            }
            catch (Exception error) when (optionalCurrentDrawing && (error is UnauthorizedAccessException || error is PdmRuleException || error is PdmNotFoundException || error is PdmConflictException || error is IOException))
            {
                warnings.Add(error is UnauthorizedAccessException
                    ? "部分辅助工程图无读取权限，模型可继续打开。"
                    : $"辅助工程图{node.FileName}暂未取回，模型可继续打开；该工程图仍待处理。");
            }
        }

        if (allowCurrentVersionFallback)
        {
            var drawingRelations = await repository.ListDocumentRelationsAsync(project.Id, cancellationToken);
            foreach (var relation in drawingRelations)
            {
                if (!filesByDocument.ContainsKey(relation.ModelDocumentId)
                    || filesByDocument.ContainsKey(relation.DrawingDocumentId)
                    || !currentProjectDocumentsById.TryGetValue(relation.DrawingDocumentId, out var drawingDocument))
                {
                    continue;
                }

                try
                {
                if (!authorizedDocumentIds.Contains(drawingDocument.Id))
                {
                    RequireProjectDocumentAccess(drawingDocument, FolderAccess.View);
                    authorizedDocumentIds.Add(drawingDocument.Id);
                }
                var drawingVersions = await ListOpenVersionsAsync(drawingDocument.Id);
                var modelFile = filesByDocument[relation.ModelDocumentId];
                var drawingVersion = drawingVersions.FirstOrDefault(item =>
                    item.ReferenceSnapshot.Children.Any(reference => reference.DocumentId == relation.ModelDocumentId
                        && (allowCurrentVersionFallback || reference.Revision?.Display == modelFile.Revision))
                    && item.ReferenceSnapshot.Children.Where(reference => !treeScopeOnly || reference.DocumentId.HasValue && filesByDocument.ContainsKey(reference.DocumentId.Value)).All(reference => reference.DocumentId.HasValue
                        && filesByDocument.TryGetValue(reference.DocumentId.Value, out var referencedFile)
                        && (allowCurrentVersionFallback || reference.Revision?.Display == referencedFile.Revision)))
                    ?? drawingVersions.FirstOrDefault(item => item.ReferenceSnapshot.Children.Count == 0);
                if (drawingVersion is null)
                {
                    warnings.Add($"关联工程图{drawingDocument.FileName}没有与当前模型引用版本相符的存档，本次未下载。请确认图模更新后存档工程图。");
                    continue;
                }
                var drawingFileName = Path.GetFileName(drawingDocument.FileName);
                if (string.IsNullOrWhiteSpace(drawingFileName))
                {
                    throw new PdmRuleException("关联工程图包含无效文件名。");
                }
                if (fileNames.TryGetValue(drawingFileName, out var conflictingDocumentId)
                    && conflictingDocumentId != drawingDocument.Id)
                {
                    throw new PdmRuleException($"项目中存在同名文件{drawingFileName}，不能放入同一受控工作区。");
                }

                await fileStorage.ValidateStoredFileMetadataAsync(
                    project,
                    new StoredFile(drawingVersion.StorageRelativePath, drawingVersion.FileLength, drawingVersion.Sha256, drawingVersion.CreatedAt),
                    cancellationToken);
                var drawingFile = new ControlledOpenFile(
                    drawingDocument.Id,
                    drawingVersion.Id,
                    drawingVersion.Revision.Display,
                    drawingFileName,
                    drawingFileName,
                    drawingVersion.FileLength,
                    drawingVersion.Sha256,
                    "图纸",
                    false) { DrawingVersion = drawingVersion.DrawingVersion };
                files.Add(drawingFile);
                filesByDocument.Add(drawingDocument.Id, drawingFile);
                fileNames[drawingFileName] = drawingDocument.Id;
                }
                catch (Exception error) when (error is UnauthorizedAccessException || error is PdmRuleException || error is PdmNotFoundException || error is PdmConflictException || error is IOException)
                {
                    warnings.Add(error is UnauthorizedAccessException
                        ? "部分辅助工程图无读取权限，模型可继续打开。"
                        : $"辅助工程图{drawingDocument.FileName}暂未取回，模型可继续打开；该工程图仍待处理。" );
                }
            }
        }

        var rootFile = files.Single(item => item.IsRoot);
        var manifest = new ControlledOpenManifest(
            Guid.NewGuid(),
            project.Id,
            project.Code,
            rootDocument.Id,
            rootVersion.Id,
            rootVersion.Revision.Display,
            rootFile.RelativePath,
            forEdit,
            files,
            warnings.Distinct(StringComparer.Ordinal).ToArray())
        {
            ReferenceIssues = referenceIssues.Distinct().ToArray(),
            UsesLatestModelReferences = usesLatestModelReferences,
            ReferenceScopeStamp = scopeStamp == null ? null : Convert.ToHexString(scopeStamp.GetHashAndReset())
        };
        await AuditAsync(
            actor,
            forEdit ? "document.open-manifest.edit" : releasedOnly ? "document.open-manifest.released" : "document.open-manifest.readonly",
            nameof(PdmDocument),
            documentId.ToString(),
            $"{rootVersion.Revision.Display}; files={files.Count}",
            cancellationToken);
        return manifest;
    }

    private static IEnumerable<DocumentReferenceNode> FlattenOpenNodes(DocumentReferenceNode root)
    {
        var pending = new Stack<DocumentReferenceNode>();
        pending.Push(root);
        while (pending.TryPop(out var node))
        {
            yield return node;
            for (var index = node.Children.Count - 1; index >= 0; index--)
            {
                pending.Push(node.Children[index]);
            }
        }
    }

    public async Task<ReleasePackage> CreateReleasePackageAsync(
        Guid projectId,
        Guid? referenceSnapshotId,
        string number,
        string processReviewer,
        string approver,
        string actor,
        UserRole role,
        CancellationToken cancellationToken)
    {
        var project = await repository.FindProjectAsync(projectId, cancellationToken)
            ?? throw new PdmNotFoundException("项目不存在。 ");
        return await CreateReleasePackageAsync(
            projectId, referenceSnapshotId, number, number, "兼容既有发布流程创建的设变",
            project.SerialNumbers.FirstOrDefault() ?? "未指定", null,
            processReviewer, approver, actor, role, cancellationToken);
    }

    public async Task<ReleasePackage> CreateReleasePackageAsync(
        Guid projectId,
        Guid? referenceSnapshotId,
        string number,
        string changeNumber,
        string changeReason,
        string effectiveSerialFrom,
        string? effectiveSerialTo,
        string processReviewer,
        string approver,
        string actor,
        UserRole role,
        CancellationToken cancellationToken)
    {
        await RequirePermissionAsync(actor, role, PermissionCodes.ReleaseManage, cancellationToken);
        await RequireReleaseScopeAsync(projectId, ReleaseScope.LegacyCombined, actor, "release.create", cancellationToken);
        await RequireProjectWorkAsync(projectId, cancellationToken);
        var project = await repository.FindProjectAsync(projectId, cancellationToken)
            ?? throw new PdmNotFoundException("项目不存在。 ");

        if (string.IsNullOrWhiteSpace(number) || number.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            throw new PdmRuleException("发布包编号不能为空，且不能包含文件名非法字符。");
        }

        if (string.IsNullOrWhiteSpace(processReviewer) || string.IsNullOrWhiteSpace(approver))
        {
            throw new PdmRuleException("必须指定工艺审核人和批准人。");
        }
        changeNumber = RequiredComment(changeNumber, "设变编号");
        changeReason = RequiredComment(changeReason, "设变原因");
        effectiveSerialFrom = RequiredComment(effectiveSerialFrom, "生效起始序列号");
        effectiveSerialTo = NullIfWhiteSpace(effectiveSerialTo);
        if (project.SerialNumbers.Count > 0 && effectiveSerialFrom != "未指定" && !project.SerialNumbers.Contains(effectiveSerialFrom, StringComparer.OrdinalIgnoreCase))
            throw new PdmRuleException("生效起始序列号不属于当前项目。");
        if (effectiveSerialTo is not null && project.SerialNumbers.Count > 0 && !project.SerialNumbers.Contains(effectiveSerialTo, StringComparer.OrdinalIgnoreCase))
            throw new PdmRuleException("生效结束序列号不属于当前项目。");
        if (effectiveSerialTo is not null && project.SerialNumbers.Count > 0)
        {
            var startIndex = project.SerialNumbers.ToList().FindIndex(serial => string.Equals(serial, effectiveSerialFrom, StringComparison.OrdinalIgnoreCase));
            var endIndex = project.SerialNumbers.ToList().FindIndex(serial => string.Equals(serial, effectiveSerialTo, StringComparison.OrdinalIgnoreCase));
            if (startIndex < 0 || endIndex < startIndex) throw new PdmRuleException("生效结束序列号不能早于起始序列号。");
        }

        var snapshot = await repository.GetLatestReferenceSnapshotAsync(projectId, cancellationToken)
            ?? throw new PdmRuleException("项目尚无已存档的引用树快照，不能创建发布包。");
        RequireCompleteReleaseIndex(snapshot);
        if (referenceSnapshotId.HasValue && referenceSnapshotId.Value != Guid.Empty && referenceSnapshotId.Value != snapshot.SnapshotId)
        {
            throw new PdmConflictException("指定的引用树快照不是项目当前最新快照，请刷新后重试。");
        }

        var standard = await ReadCurrentBomAsync(projectId, BomKind.Standard, cancellationToken);
        var nonStandard = await repository.GetBomAsync(projectId, BomKind.NonStandard, cancellationToken);
        var legacyMechanical = await repository.GetBomAsync(projectId, BomKind.Mechanical, cancellationToken);
        var mechanical = standard.Concat(nonStandard).Concat(legacyMechanical).Where(IsPublishableBomItem).ToArray();
        if (mechanical.Any(row => row.CopiedFromBomItemId.HasValue))
            throw new PdmRuleException("独立复制件须通过非标件增补/变更发布，不能使用旧版合并发布。");
        var electrical = await ReadCurrentBomAsync(projectId, BomKind.Electrical, cancellationToken);
        HistoricalReleaseGuard.RequireAllowed(mechanical.Concat(electrical));
        HistoricalReleaseGuard.RequireScope(ReleaseScope.LegacyCombined, standard.Concat(nonStandard).Concat(legacyMechanical).Concat(electrical));
        var settings = await repository.GetSystemSettingsAsync(cancellationToken);
        var validationRules = settings.ValidationRules;
        await EnsureApprovedCodesSyncedAsync(standard.Concat(electrical).Where(IsPublishableBomItem), cancellationToken);
        await RequireReleaseSourceUnitsAsync(projectId, mechanical, settings, cancellationToken, snapshot);
        var legacyMode = legacyMechanical.Count > 0 && standard.Count == 0 && nonStandard.Count == 0;
        if (!legacyMode) await EnsureStandardMaterialMasterReadyAsync(standard, cancellationToken);
        if ((!legacyMode && !BomReady(BomKind.Standard, standard, validationRules))
            || (!legacyMode && !BomReady(BomKind.NonStandard, nonStandard, validationRules))
            || !BomReady(BomKind.Electrical, electrical, validationRules))
        {
            throw new PdmRuleException("标准件BOM、非标件BOM和电气件BOM中的有效物料资料必须齐全；空BOM自动按无此类物料处理。");
        }

        var standardVersion = await ResolveBomVersionForReleaseAsync(projectId, BomKind.Standard, standard.Where(IsPublishableBomItem).ToArray(), actor, changeNumber, changeReason, effectiveSerialFrom, effectiveSerialTo, validationRules, cancellationToken);
        var nonStandardVersion = await ResolveBomVersionForReleaseAsync(projectId, BomKind.NonStandard, nonStandard.Where(IsPublishableBomItem).ToArray(), actor, changeNumber, changeReason, effectiveSerialFrom, effectiveSerialTo, validationRules, cancellationToken);
        var electricalVersion = await ResolveBomVersionForReleaseAsync(projectId, BomKind.Electrical, electrical.Where(IsPublishableBomItem).ToArray(), actor, changeNumber, changeReason, effectiveSerialFrom, effectiveSerialTo, validationRules, cancellationToken);

        var packageId = Guid.NewGuid();
        var tasks = new[]
        {
            new ApprovalTask(Guid.NewGuid(), packageId, ApprovalStage.ProcessReview, processReviewer, null, null, null, null) { StepOrder = 1, StepName = "工艺审核" },
            new ApprovalTask(Guid.NewGuid(), packageId, ApprovalStage.Approval, approver, null, null, null, null) { StepOrder = 2, StepName = "批准" }
        };
        var package = new ReleasePackage(
            packageId,
            projectId,
            number,
            ReleasePackageState.Draft,
            snapshot.SnapshotId,
            BomRevision("M", mechanical),
            BomRevision("E", electrical),
            tasks,
            timeProvider.GetUtcNow(),
            null,
            null)
        {
            StandardBomVersionId = standardVersion.Id,
            NonStandardBomVersionId = nonStandardVersion.Id,
            ElectricalBomVersionId = electricalVersion.Id,
            StandardBomRevision = standardVersion.Label,
            NonStandardBomRevision = nonStandardVersion.Label,
            StandardBomSnapshot = standardVersion.Items.ToArray(),
            NonStandardBomSnapshot = nonStandardVersion.Items.ToArray(),
            ChangeNumber = changeNumber,
            ChangeReason = changeReason,
            EffectiveSerialFrom = effectiveSerialFrom,
            EffectiveSerialTo = effectiveSerialTo,
            MechanicalBomSnapshot = mechanical.ToArray(),
            ElectricalBomSnapshot = electrical.ToArray()
        };

        package = await CaptureReleaseVersionsAsync(package, cancellationToken);
        if (historyProtection is not null) await historyProtection.CheckReleaseAsync(package, cancellationToken);
        var created = await repository.CreateReleasePackageAsync(package, cancellationToken);
        if (workflowNotifications is not null) await workflowNotifications.CaptureReleaseAsync(created, cancellationToken);
        await publisher.PrepareAsync(created, project, cancellationToken);
        await AuditAsync(actor, "release-package.create", nameof(ReleasePackage), packageId.ToString(), number, cancellationToken);
        return created;
    }

    public async Task<ReleasePackage> CreateScopedReleasePackageAsync(
        Guid projectId,
        Guid? referenceSnapshotId,
        string number,
        string changeNumber,
        string changeReason,
        string effectiveSerialFrom,
        string? effectiveSerialTo,
        ReleaseScope scope,
        IReadOnlyList<Guid>? selectedBomItemIds,
        string actor,
        UserRole role,
        CancellationToken cancellationToken,
        IReadOnlyDictionary<Guid, decimal>? selectedBomItemQuantities = null,
        int wholeSetMultiplier = 1,
        string drawingPriority = "Normal",
        DateOnly? drawingRequiredOn = null,
        IReadOnlyDictionary<Guid, DrawingDeliveryOverride>? drawingDeliveryOverrides = null,
        IReadOnlyDictionary<Guid, DrawingDeliveryOverride>? bomItemDeliveryOverrides = null,
        Guid? rootDocumentId = null,
        IReadOnlyList<Guid>? confirmedRemovedBomItemIds = null,
        IReadOnlyList<Guid>? relatedOplIssueIds = null,
        int? releaseSets = null,
        int? expectedPublishedSets = null,
        BomSetReleaseRequest? setRequest = null)
    {
        if (scope == ReleaseScope.LegacyCombined)
            throw new PdmRuleException("新发布流程必须指定标准件、电气或非标件发布类型。");
        if (scope == ReleaseScope.Nameplate)
            throw new PdmRuleException("铭牌发布包由项目硬件工程师在铭牌中确认后自动生成。");
        if (confirmedRemovedBomItemIds?.Count > 0 && !IsSupplementScope(scope))
            throw new PdmRuleException("只有增补/变更发布可以确认删除正式物料。");
        await RequireReleaseScopeAsync(projectId, scope, actor, "release.create", cancellationToken);
        await RequireProjectWorkAsync(projectId, cancellationToken);
        if (releaseSets is null) wholeSetMultiplier = NormalizeWholeSetMultiplier(scope, wholeSetMultiplier);
        var project = await repository.FindProjectAsync(projectId, cancellationToken)
            ?? throw new PdmNotFoundException("项目不存在。");
        var oplIds = await ValidateRelatedOplIssuesAsync(projectId, scope, relatedOplIssueIds, actor, role, cancellationToken);
        var projectNumber = ProjectNumberPolicy.BusinessCode(project);
        var businessTime = timeProvider.GetUtcNow().ToOffset(TimeSpan.FromHours(8));
        var numberPrefix = $"RP-{projectNumber}-{businessTime:yyyyMMdd}-";
        changeNumber = IsSupplementScope(scope)
            ? $"ECN-{projectNumber}-{businessTime:yyyyMMdd}-{Guid.NewGuid().ToString("N")[..8].ToUpperInvariant()}"
            : string.Empty;
        effectiveSerialFrom = project.SerialNumbers.FirstOrDefault() ?? "未指定";
        effectiveSerialTo = null;

        var targetKind = ReleaseScopeBomKind(scope);
        var projectElectrical = IsProjectElectricalBomRelease(scope, rootDocumentId, referenceSnapshotId);
        var snapshot = rootDocumentId.HasValue
            ? await repository.GetProjectReferenceRootAsync(projectId, rootDocumentId.Value, cancellationToken)
                ?? throw new PdmRuleException("所选装配体尚未完整存档，不能创建其发布包。")
            : projectElectrical ? null : await repository.GetLatestReferenceSnapshotAsync(projectId, cancellationToken);
        if (snapshot is null && !projectElectrical && !IsDrawingBomRelease(scope) && !IsLongLeadScope(scope) && targetKind != BomKind.Standard)
            throw new PdmRuleException("项目尚无已存档的引用树快照，不能创建正式发布包；可先使用长交期BOM发布。");
        if (!IsDrawingBomRelease(scope) && targetKind != BomKind.Standard && referenceSnapshotId.HasValue && referenceSnapshotId.Value != Guid.Empty
            && (snapshot is null || referenceSnapshotId.Value != snapshot.SnapshotId))
            throw new PdmConflictException("指定的引用树快照不是项目当前最新快照，请刷新后重试。");

        var settings = await repository.GetSystemSettingsAsync(cancellationToken);
        var normalizedDescription = NormalizeScopedReleaseDescription(changeReason, scope, settings.ReleaseChangeReasonTypes, settings.ReleaseChangeReasonLabels);
        changeReason = normalizedDescription.Text;
        ReleasePackage? previousRelease = null;
        FormalSupplementPolicy? formalSupplementPolicy = null;
        if (scope is ReleaseScope.StandardFormal or ReleaseScope.ElectricalFormal or ReleaseScope.NonStandardWithDrawing)
            formalSupplementPolicy = FormalSupplementPolicyForScope(settings.FormalSupplementPolicies, scope);
        else if (IsSupplementScope(scope))
            (formalSupplementPolicy, previousRelease) = await ReadSupplementContextAsync(
                projectId, scope, normalizedDescription.Selections, settings.FormalSupplementPolicies, snapshot?.Root.DocumentId, cancellationToken);
        ReleaseSetSelection? setSelection;
        if (setRequest is not null)
        {
            if (rootDocumentId.HasValue || releaseSets.HasValue || expectedPublishedSets.HasValue
                || selectedBomItemQuantities?.Count > 0 || confirmedRemovedBomItemIds?.Count > 0 || IsLongLeadScope(scope))
                throw new PdmRuleException("按套发布只使用 BOM 页确认的配置和物料范围。");
            var preview = await PreviewSetReleaseAsync(projectId, targetKind, setRequest, actor, cancellationToken);
            setSelection = preview.Selection;
            if (setSelection.Configuration!.Rows.Any(line => line.InReviewQuantity > 0))
                throw new PdmConflictException("该配置含正在审批或发布的物料，请等待原发布包处理完成后重新预览。");
            if (scope != preview.Scope || setSelection.BaselineReleaseId != previousRelease?.Id
                || setRequest.PreviewKey != setSelection.Configuration!.PreviewKey)
                throw new PdmConflictException("配置、发布基线或已发布数量已变化，请在 BOM 页重新预览。");
            selectedBomItemIds = setSelection.Configuration.Items.Select(item => item.BomItemId).ToArray();
            wholeSetMultiplier = Math.Max(1, previousRelease?.WholeSetMultiplier ?? 1);
        }
        else
        {
            setSelection = await ReadReleaseSetSelectionAsync(projectId, scope, previousRelease, releaseSets, expectedPublishedSets, cancellationToken);
            if (setSelection is not null) wholeSetMultiplier = setSelection.TargetSets;
        }
        var source = targetKind == BomKind.NonStandard
            ? await repository.GetBomAsync(projectId, targetKind, cancellationToken)
            : await ReadCurrentBomAsync(projectId, targetKind, cancellationToken);
        HistoricalReleaseGuard.RequireScope(scope, source);
        var targetItems = source.Where(IsPublishableBomItem).ToArray();
        if (!IsLongLeadScope(scope) && setSelection is null)
            await RequireCurrentBomMultiplierAsync(projectId, targetKind, wholeSetMultiplier, cancellationToken);
        bool InRoot(BomItem item) => !rootDocumentId.HasValue
            || (!string.IsNullOrWhiteSpace(item.SourceInstancePath) && item.SourceInstancePath.StartsWith("roots/", StringComparison.OrdinalIgnoreCase)
                ? item.SourceInstancePath.StartsWith($"roots/{rootDocumentId.Value:N}/", StringComparison.OrdinalIgnoreCase)
                : item.SourceDocumentId.HasValue && snapshot is not null
                    && FlattenOpenNodes(snapshot.Root).Any(node => node.DocumentId == item.SourceDocumentId));
        if (rootDocumentId.HasValue) targetItems = targetItems.Where(InRoot).ToArray();
        var currentReleaseItems = targetItems;
        if (IsLongLeadScope(scope))
        {
            var capacityMultiplier = await CurrentBomMultiplierAsync(projectId, targetKind, cancellationToken);
            currentReleaseItems = targetItems.Select(item => item with { LongLeadSourceQuantity = item.Quantity, Quantity = item.TotalDemand(capacityMultiplier) }).ToArray();
            targetItems = SelectLongLeadItems(targetKind, currentReleaseItems, selectedBomItemIds, selectedBomItemQuantities);
        }
        else
            targetItems = await SelectScopedReleaseItemsAsync(projectId, scope, targetKind, targetItems, selectedBomItemIds, confirmedRemovedBomItemIds, wholeSetMultiplier, previousRelease, cancellationToken, setRequest is not null);
        await EnsureApprovedCodesSyncedAsync(targetItems, cancellationToken);
        await RequireReleaseSourceUnitsAsync(projectId, targetItems, settings, cancellationToken, snapshot);
        if (targetKind == BomKind.Standard) await EnsureStandardMaterialMasterReadyAsync(targetItems, cancellationToken);
        await EnsureReleaseScopeAvailableAsync(projectId, scope, targetItems,
            currentReleaseItems,
            cancellationToken, rootDocumentId: rootDocumentId, hasConfirmedRemovals: confirmedRemovedBomItemIds?.Count > 0);
        if (!BomReady(targetKind, targetItems, settings.ValidationRules))
            throw new PdmRuleException($"{BomName(targetKind)}仍有资料不完整的物料，不能创建发布包。{MissingBomSummary(targetKind, targetItems, settings.ValidationRules)}");

        BomVersion? standardVersion = null;
        BomVersion? nonStandardVersion = null;
        BomVersion? electricalVersion = null;
        var snapshotItems = await SupplementSnapshotItemsAsync(projectId, scope, targetKind, targetItems, previousRelease, cancellationToken, confirmedRemovedBomItemIds);
        setSelection = await FreezeDemandQuantitiesAsync(setSelection, previousRelease, targetKind, snapshotItems, targetItems, wholeSetMultiplier, cancellationToken);
        await ValidateRemovedBomBaselineAsync(scope, confirmedRemovedBomItemIds, projectId, cancellationToken);

        // 正式发布会把本次选中的明细写入工作版本。先校验交付信息和审批人，失败时保留完整工作稿。
        var selectedIds = targetItems.Select(item => item.Id).ToArray();
        var priority = NormalizeDrawingPriority(drawingPriority);
        var drawingOverrides = NormalizeDrawingDeliveryOverrides(drawingDeliveryOverrides);
        var itemOverrides = NormalizeBomItemDeliveryOverrides(bomItemDeliveryOverrides, selectedIds);
        var workflow = settings.ApprovalWorkflows.ForBomKind(targetKind);
        var packageId = Guid.NewGuid();
        var tasks = await BuildApprovalTasksAsync(packageId, workflow, project, actor, cancellationToken,
            new Dictionary<string, object?> { ["ReleaseScope"] = scope.ToString(), ["ChangeReason"] = changeReason, ["ItemCount"] = selectedIds.Length });
        number = await repository.ReserveBusinessNumberAsync(numberPrefix, cancellationToken);
        if (!IsSupplementScope(scope)) changeNumber = number;
        if (!IsLongLeadScope(scope))
        {
            var allVersions = await repository.ListBomVersionsAsync(projectId, null, cancellationToken);
            BomVersion? LatestReleased(BomKind kind) => allVersions.FirstOrDefault(version => version.Kind == kind && version.State == BomVersionState.Released);
            standardVersion = targetKind == BomKind.Standard
                ? await ResolveBomVersionForReleaseAsync(projectId, BomKind.Standard, snapshotItems, actor, changeNumber, changeReason, effectiveSerialFrom, effectiveSerialTo, settings.ValidationRules, cancellationToken, setRequest is not null || setSelection?.AdjustedSetRevision is not null)
                : LatestReleased(BomKind.Standard);
            nonStandardVersion = targetKind == BomKind.NonStandard
                ? await ResolveBomVersionForReleaseAsync(projectId, BomKind.NonStandard, snapshotItems, actor, changeNumber, changeReason, effectiveSerialFrom, effectiveSerialTo, settings.ValidationRules, cancellationToken, setRequest is not null || setSelection?.AdjustedSetRevision is not null)
                : LatestReleased(BomKind.NonStandard);
            electricalVersion = targetKind == BomKind.Electrical
                ? await ResolveBomVersionForReleaseAsync(projectId, BomKind.Electrical, snapshotItems, actor, changeNumber, changeReason, effectiveSerialFrom, effectiveSerialTo, settings.ValidationRules, cancellationToken, setRequest is not null || setSelection?.AdjustedSetRevision is not null)
                : LatestReleased(BomKind.Electrical);
        }

        var selectedStandardSnapshot = scope == ReleaseScope.StandardLongLead ? targetItems : standardVersion?.Items ?? [];
        var selectedNonStandardSnapshot = scope == ReleaseScope.NonStandardLongLead ? targetItems : nonStandardVersion?.Items ?? [];
        var selectedElectricalSnapshot = scope == ReleaseScope.ElectricalLongLead ? targetItems : electricalVersion?.Items ?? [];
        if (rootDocumentId.HasValue)
        {
            selectedStandardSnapshot = selectedStandardSnapshot.Where(InRoot).ToArray();
            selectedNonStandardSnapshot = selectedNonStandardSnapshot.Where(InRoot).ToArray();
            selectedElectricalSnapshot = selectedElectricalSnapshot.Where(InRoot).ToArray();
        }
        var package = new ReleasePackage(
            packageId, projectId, number, ReleasePackageState.Draft, snapshot?.SnapshotId,
            BomRevision("M", (standardVersion?.Items ?? []).Concat(nonStandardVersion?.Items ?? []).ToArray()),
            scope == ReleaseScope.ElectricalLongLead ? BomRevision("LL", targetItems) : BomRevision("E", electricalVersion?.Items ?? []), tasks, timeProvider.GetUtcNow(), null, null)
        {
            Scope = scope,
            WorkflowCode = workflow.Code,
            WorkflowVersion = workflow.Version,
            EmergencyRoleCodes = workflow.EmergencyRoleCodes,
            SelectedBomItemIds = selectedIds,
            ConfirmedRemovedBomItemIds = confirmedRemovedBomItemIds?.Distinct().ToArray() ?? [],
            RelatedOplIssueIds = oplIds,
            CreatesManufacturingBaseline = !IsLongLeadScope(scope)
                && standardVersion is not null && nonStandardVersion is not null && electricalVersion is not null,
            LocksDocuments = !IsLongLeadScope(scope) && IsNonStandardScope(scope),
            StandardBomVersionId = standardVersion?.Id,
            NonStandardBomVersionId = nonStandardVersion?.Id,
            ElectricalBomVersionId = electricalVersion?.Id,
            StandardBomRevision = scope == ReleaseScope.StandardLongLead ? BomRevision("LL", targetItems) : standardVersion?.Label,
            NonStandardBomRevision = scope == ReleaseScope.NonStandardLongLead ? BomRevision("LL", targetItems) : nonStandardVersion?.Label,
            StandardBomSnapshot = selectedStandardSnapshot.ToArray(),
            NonStandardBomSnapshot = selectedNonStandardSnapshot.ToArray(),
            ElectricalBomSnapshot = selectedElectricalSnapshot.ToArray(),
            MechanicalBomSnapshot = selectedStandardSnapshot.Concat(selectedNonStandardSnapshot).ToArray(),
            ChangeNumber = changeNumber,
            ChangeReason = changeReason,
            ChangeReasonSelections = normalizedDescription.Selections,
            FormalSupplementPolicySnapshotted = formalSupplementPolicy is not null,
            FormalSupplementMaximumCount = formalSupplementPolicy?.MaximumCount,
            FormalSupplementValidDays = formalSupplementPolicy?.ValidDays,
            EffectiveSerialFrom = effectiveSerialFrom,
            EffectiveSerialTo = effectiveSerialTo,
            WholeSetMultiplier = wholeSetMultiplier,
            SetSelection = setSelection,
            RootDocumentId = snapshot?.Root.DocumentId,
            DrawingPriority = priority,
            DrawingRequiredOn = drawingRequiredOn,
            DrawingDeliveryOverrides = drawingOverrides,
            BomItemDeliveryOverrides = itemOverrides
        };
        package = await CaptureReleaseVersionsAsync(package, cancellationToken);
        if (historyProtection is not null) await historyProtection.CheckReleaseAsync(package, cancellationToken);
        var created = await repository.CreateReleasePackageAsync(package, cancellationToken);
        if (workflowNotifications is not null) await workflowNotifications.CaptureReleaseAsync(created, cancellationToken);
        await publisher.PrepareAsync(created, project, cancellationToken);
        await AuditAsync(actor, "release-package.create", nameof(ReleasePackage), packageId.ToString(), $"{number}；{scope}；模板{workflow.Code} v{workflow.Version}", cancellationToken);
        return created;
    }

    private async Task<CadReferenceSnapshot?> CurrentReleaseReferenceSnapshotAsync(ReleasePackage package, CancellationToken cancellationToken)
    {
        var captured = package.ReferenceSnapshotId.HasValue
            ? await repository.FindReferenceSnapshotAsync(package.ReferenceSnapshotId.Value, cancellationToken) : null;
        if (captured?.Root.DocumentId is Guid rootDocumentId)
            return await repository.GetProjectReferenceRootAsync(package.ProjectId, rootDocumentId, cancellationToken);
        return await repository.GetLatestReferenceSnapshotAsync(package.ProjectId, cancellationToken);
    }

    public async Task<ReleasePackage> UpdateReleasePackageDraftAsync(
        Guid releasePackageId,
        string? changeReason,
        IReadOnlyList<Guid>? selectedBomItemIds,
        IReadOnlyDictionary<Guid, decimal>? selectedBomItemQuantities,
        string actor,
        UserRole role,
        CancellationToken cancellationToken,
        int wholeSetMultiplier = 1,
        string? drawingPriority = null,
        DateOnly? drawingRequiredOn = null,
        IReadOnlyDictionary<Guid, DrawingDeliveryOverride>? drawingDeliveryOverrides = null,
        IReadOnlyDictionary<Guid, DrawingDeliveryOverride>? bomItemDeliveryOverrides = null,
        IReadOnlyList<Guid>? confirmedRemovedBomItemIds = null,
        IReadOnlyList<Guid>? relatedOplIssueIds = null,
        int? releaseSets = null,
        int? expectedPublishedSets = null)
    {
        var package = await repository.FindReleasePackageAsync(releasePackageId, cancellationToken)
            ?? throw new PdmNotFoundException("发布包不存在。");
        await RequireReleaseScopeAsync(package.ProjectId, package.Scope, actor, "release.edit", cancellationToken);
        await RequireProjectWorkAsync(package.ProjectId, cancellationToken);
        if (package.State != ReleasePackageState.Draft)
            throw new PdmConflictException("只有草稿发布包可以编辑，请刷新后重试。");
        var project = await repository.FindProjectAsync(package.ProjectId, cancellationToken)
            ?? throw new PdmNotFoundException("发布包对应的项目不存在。");
        var settings = await repository.GetSystemSettingsAsync(cancellationToken);
        var normalizedDescription = NormalizeScopedReleaseDescription(changeReason, package.Scope, settings.ReleaseChangeReasonTypes, settings.ReleaseChangeReasonLabels);
        var normalizedReason = normalizedDescription.Text;
        if (confirmedRemovedBomItemIds?.Count > 0 && !IsSupplementScope(package.Scope))
            throw new PdmRuleException("只有增补/变更发布可以确认删除正式物料。");
        if (releaseSets is null) wholeSetMultiplier = NormalizeWholeSetMultiplier(package.Scope, wholeSetMultiplier);
        ReleasePackage? previousRelease = null;
        FormalSupplementPolicy? formalSupplementPolicy = package.FormalSupplementPolicySnapshotted
            ? new FormalSupplementPolicy(package.FormalSupplementMaximumCount, package.FormalSupplementValidDays)
            : null;
        if (package.Scope is ReleaseScope.StandardFormal or ReleaseScope.ElectricalFormal or ReleaseScope.NonStandardWithDrawing)
            formalSupplementPolicy ??= FormalSupplementPolicyForScope(settings.FormalSupplementPolicies, package.Scope);
        else if (IsSupplementScope(package.Scope))
            (formalSupplementPolicy, previousRelease) = await ReadSupplementContextAsync(
                package.ProjectId, package.Scope, normalizedDescription.Selections, settings.FormalSupplementPolicies, package.RootDocumentId, cancellationToken, package.Id);
        var setSelection = await ReadReleaseSetSelectionAsync(package.ProjectId, package.Scope, previousRelease, releaseSets, expectedPublishedSets, cancellationToken)
            ?? package.SetSelection;
        if (package.SetSelection?.Configuration is not null)
        {
            if (releaseSets.HasValue || expectedPublishedSets.HasValue || confirmedRemovedBomItemIds?.Count > 0
                || selectedBomItemQuantities?.Count > 0 || selectedBomItemIds is not null && !package.SelectedBomItemIds.ToHashSet().SetEquals(selectedBomItemIds))
                throw new PdmRuleException("按套草稿的发布范围已冻结，请从 BOM 页选择配置。");
            selectedBomItemIds = package.SelectedBomItemIds;
            wholeSetMultiplier = package.WholeSetMultiplier;
        }
        else if (setSelection is not null) wholeSetMultiplier = setSelection.TargetSets;
        var updated = package with
        {
            ConfirmedRemovedBomItemIds = confirmedRemovedBomItemIds?.Distinct().ToArray() ?? [],
            RelatedOplIssueIds = await ValidateRelatedOplIssuesAsync(package.ProjectId, package.Scope,
                relatedOplIssueIds ?? package.RelatedOplIssueIds, actor, role, cancellationToken),
            ChangeReason = normalizedReason,
            ChangeReasonSelections = normalizedDescription.Selections,
            WholeSetMultiplier = wholeSetMultiplier,
            SetSelection = setSelection,
            DrawingPriority = NormalizeDrawingPriority(drawingPriority ?? package.DrawingPriority),
            DrawingRequiredOn = drawingRequiredOn ?? package.DrawingRequiredOn,
            DrawingDeliveryOverrides = NormalizeDrawingDeliveryOverrides(drawingDeliveryOverrides ?? package.DrawingDeliveryOverrides),
            BomItemDeliveryOverrides = NormalizeBomItemDeliveryOverrides(bomItemDeliveryOverrides ?? package.BomItemDeliveryOverrides, package.SelectedBomItemIds),
            FormalSupplementPolicySnapshotted = formalSupplementPolicy is not null,
            FormalSupplementMaximumCount = formalSupplementPolicy?.MaximumCount,
            FormalSupplementValidDays = formalSupplementPolicy?.ValidDays
        };

        if (IsLongLeadScope(package.Scope))
        {
            var snapshot = await CurrentReleaseReferenceSnapshotAsync(package, cancellationToken);
            var targetKind = ReleaseScopeBomKind(package.Scope);
            var currentItems = await CurrentReleaseCandidatesAsync(package, targetKind, cancellationToken);
            var capacityMultiplier = await CurrentBomMultiplierAsync(package.ProjectId, targetKind, cancellationToken);
            currentItems = currentItems.Select(item => item with { LongLeadSourceQuantity = item.Quantity, Quantity = item.TotalDemand(capacityMultiplier) }).ToArray();
            var selectedItems = SelectLongLeadItems(targetKind, currentItems, selectedBomItemIds, selectedBomItemQuantities);
            await EnsureApprovedCodesSyncedAsync(selectedItems, cancellationToken);
            await RequireReleaseSourceUnitsAsync(package.ProjectId, selectedItems, settings, cancellationToken, snapshot);
            if (targetKind == BomKind.Standard) await EnsureStandardMaterialMasterReadyAsync(selectedItems, cancellationToken);
            await EnsureReleaseScopeAvailableAsync(package.ProjectId, package.Scope, selectedItems, currentItems, cancellationToken, package.Id, package.RootDocumentId);
            if (!BomReady(targetKind, selectedItems, settings.ValidationRules))
                throw new PdmRuleException($"{BomName(targetKind)}仍有资料不完整的物料，不能保存发布草稿。{MissingBomSummary(targetKind, selectedItems, settings.ValidationRules)}");
            updated = updated with
            {
                ReferenceSnapshotId = snapshot?.SnapshotId,
                ChangeReason = normalizedReason,
                ChangeReasonSelections = normalizedDescription.Selections,
                SelectedBomItemIds = selectedItems.Select(item => item.Id).ToArray(),
                StandardBomRevision = targetKind == BomKind.Standard ? BomRevision("LL", selectedItems) : package.StandardBomRevision,
                NonStandardBomRevision = targetKind == BomKind.NonStandard ? BomRevision("LL", selectedItems) : package.NonStandardBomRevision,
                StandardBomSnapshot = targetKind == BomKind.Standard ? selectedItems : package.StandardBomSnapshot,
                NonStandardBomSnapshot = targetKind == BomKind.NonStandard ? selectedItems : package.NonStandardBomSnapshot,
                ElectricalBomRevision = targetKind == BomKind.Electrical ? BomRevision("LL", selectedItems) : package.ElectricalBomRevision,
                ElectricalBomSnapshot = targetKind == BomKind.Electrical ? selectedItems : package.ElectricalBomSnapshot,
                MechanicalBomRevision = targetKind == BomKind.Standard
                    ? BomRevision("M", selectedItems.Concat(package.NonStandardBomSnapshot).ToArray())
                    : targetKind == BomKind.NonStandard
                        ? BomRevision("M", package.StandardBomSnapshot.Concat(selectedItems).ToArray())
                        : package.MechanicalBomRevision,
                MechanicalBomSnapshot = targetKind == BomKind.Standard
                    ? selectedItems.Concat(package.NonStandardBomSnapshot).ToArray()
                    : targetKind == BomKind.NonStandard
                        ? package.StandardBomSnapshot.Concat(selectedItems).ToArray()
                        : package.MechanicalBomSnapshot,
                BomItemDeliveryOverrides = NormalizeBomItemDeliveryOverrides(bomItemDeliveryOverrides ?? package.BomItemDeliveryOverrides, selectedItems.Select(item => item.Id)),
                WholeSetMultiplier = wholeSetMultiplier
            };
        }
        else
        {
            var targetKind = ReleaseScopeBomKind(package.Scope);
            var projectElectrical = IsProjectElectricalBomRelease(package.Scope, package.RootDocumentId, package.ReferenceSnapshotId);
            var snapshot = projectElectrical ? null : await CurrentReleaseReferenceSnapshotAsync(package, cancellationToken);
            if (snapshot is null && !projectElectrical && !IsDrawingBomRelease(package.Scope) && targetKind != BomKind.Standard)
                throw new PdmRuleException("项目尚无已存档的引用树快照，不能编辑发布包。");
            var currentItems = await CurrentReleaseCandidatesAsync(package, targetKind, cancellationToken);
            if (releaseSets is null) await ValidateDraftReleaseSetsAsync(updated, previousRelease, cancellationToken);
            var selectedItems = await SelectScopedReleaseItemsAsync(package.ProjectId, package.Scope, targetKind, currentItems, selectedBomItemIds, updated.ConfirmedRemovedBomItemIds, updated.WholeSetMultiplier, previousRelease, cancellationToken, updated.SetSelection?.Configuration is not null);
            await EnsureApprovedCodesSyncedAsync(selectedItems, cancellationToken);
            await RequireReleaseSourceUnitsAsync(package.ProjectId, selectedItems, settings, cancellationToken, snapshot);
            if (targetKind == BomKind.Standard) await EnsureStandardMaterialMasterReadyAsync(selectedItems, cancellationToken);
            await EnsureReleaseScopeAvailableAsync(package.ProjectId, package.Scope, selectedItems, currentItems, cancellationToken, package.Id, package.RootDocumentId, updated.ConfirmedRemovedBomItemIds.Count > 0);
            if (!BomReady(targetKind, selectedItems, settings.ValidationRules))
                throw new PdmRuleException($"{BomName(targetKind)}仍有资料不完整的物料，不能保存发布草稿。{MissingBomSummary(targetKind, selectedItems, settings.ValidationRules)}");
            var snapshotItems = await SupplementSnapshotItemsAsync(package.ProjectId, package.Scope, targetKind, selectedItems, previousRelease, cancellationToken, updated.ConfirmedRemovedBomItemIds);
            await ValidateRemovedBomBaselineAsync(package.Scope, updated.ConfirmedRemovedBomItemIds, package.ProjectId, cancellationToken,
                targetKind == BomKind.Standard ? package.StandardBomVersionId : package.NonStandardBomVersionId);
            var selectedIds = selectedItems.Select(item => item.Id).ToArray();
            var itemOverrides = NormalizeBomItemDeliveryOverrides(bomItemDeliveryOverrides ?? package.BomItemDeliveryOverrides, selectedIds);
            var frozenSelection = await FreezeDemandQuantitiesAsync(updated.SetSelection, previousRelease, targetKind, snapshotItems, selectedItems, wholeSetMultiplier, cancellationToken);
            var targetVersion = await ResolveBomVersionForReleaseAsync(
                package.ProjectId, targetKind, snapshotItems, actor,
                package.ChangeNumber ?? package.Number, normalizedReason,
                package.EffectiveSerialFrom ?? project.SerialNumbers.FirstOrDefault() ?? "未指定",
                package.EffectiveSerialTo, settings.ValidationRules, cancellationToken, frozenSelection?.Configuration is not null || frozenSelection?.AdjustedSetRevision is not null);
            var scoped = updated with
            {
                SetSelection = frozenSelection,
                ReferenceSnapshotId = snapshot?.SnapshotId,
                ChangeReason = normalizedReason,
                SelectedBomItemIds = selectedIds,
                StandardBomVersionId = targetKind == BomKind.Standard ? targetVersion.Id : package.StandardBomVersionId,
                StandardBomRevision = targetKind == BomKind.Standard ? targetVersion.Label : package.StandardBomRevision,
                StandardBomSnapshot = targetKind == BomKind.Standard ? targetVersion.Items.ToArray() : package.StandardBomSnapshot,
                NonStandardBomVersionId = targetKind == BomKind.NonStandard ? targetVersion.Id : package.NonStandardBomVersionId,
                NonStandardBomRevision = targetKind == BomKind.NonStandard ? targetVersion.Label : package.NonStandardBomRevision,
                NonStandardBomSnapshot = targetKind == BomKind.NonStandard ? targetVersion.Items.ToArray() : package.NonStandardBomSnapshot,
                ElectricalBomVersionId = targetKind == BomKind.Electrical ? targetVersion.Id : package.ElectricalBomVersionId,
                ElectricalBomRevision = targetKind == BomKind.Electrical ? targetVersion.Label : package.ElectricalBomRevision,
                ElectricalBomSnapshot = targetKind == BomKind.Electrical ? targetVersion.Items.ToArray() : package.ElectricalBomSnapshot
            };
            updated = scoped with
            {
                MechanicalBomRevision = BomRevision("M", scoped.StandardBomSnapshot.Concat(scoped.NonStandardBomSnapshot).ToArray()),
                MechanicalBomSnapshot = scoped.StandardBomSnapshot.Concat(scoped.NonStandardBomSnapshot).ToArray(),
                BomItemDeliveryOverrides = itemOverrides,
                WholeSetMultiplier = wholeSetMultiplier,
                FormalSupplementPolicySnapshotted = formalSupplementPolicy is not null,
                FormalSupplementMaximumCount = formalSupplementPolicy?.MaximumCount,
                FormalSupplementValidDays = formalSupplementPolicy?.ValidDays
            };
        }

        updated = await CaptureReleaseVersionsAsync(updated, cancellationToken);
        var saved = await repository.UpdateDraftReleasePackageAsync(updated, cancellationToken);
        await publisher.PrepareAsync(saved, project, cancellationToken);
        await AuditAsync(actor, "release-package.draft.update", nameof(ReleasePackage), saved.Id.ToString(), $"{saved.Number}；{saved.Scope}", cancellationToken);
        return saved;
    }

    public async Task DeleteReleasePackageDraftAsync(Guid releasePackageId, string actor, UserRole role, CancellationToken cancellationToken)
    {
        var package = await repository.FindReleasePackageAsync(releasePackageId, cancellationToken)
            ?? throw new PdmNotFoundException("发布包不存在。");
        await RequireReleaseScopeAsync(package.ProjectId, package.Scope, actor, "release.delete", cancellationToken);
        RequireOutsideOwner(package, actor);
        RequireElectricalDrawingPublisher(package, actor);
        if (package.State != ReleasePackageState.Draft)
            throw new PdmConflictException("只有草稿发布包可以删除，请刷新后重试。");
        var project = await repository.FindProjectAsync(package.ProjectId, cancellationToken)
            ?? throw new PdmNotFoundException("发布包对应的项目不存在。");
        var restores = await PrepareDraftRestoresAsync(package, actor, cancellationToken);
        await repository.DeleteDraftReleasePackageAsync(package.Id, cancellationToken, restores);
        string cleanup;
        try
        {
            await publisher.DiscardDraftAsync(package, project, cancellationToken);
            cleanup = "暂存文件已清理";
        }
        catch (Exception exception)
        {
            cleanup = $"暂存文件清理失败：{exception.Message}";
        }
        await AuditAsync(actor, "release-package.draft.delete", nameof(ReleasePackage), package.Id.ToString(), $"{package.Number}；{cleanup}", cancellationToken);
    }

    public async Task<LongLeadU9RecoveryResult> RetryLongLeadU9Async(
        Guid releasePackageId,
        string actor,
        UserRole role,
        CancellationToken cancellationToken)
    {
        await RequirePermissionAsync(actor, role, PermissionCodes.ReleaseManage, cancellationToken);
        var package = await repository.FindReleasePackageAsync(releasePackageId, cancellationToken)
            ?? throw new PdmNotFoundException("发布包不存在。");
        await RequireReleaseScopeAsync(package.ProjectId, package.Scope, actor, null, cancellationToken);
        if (!await repository.HasProjectContentReadAccessAsync(package.ProjectId, actor, role, cancellationToken))
            throw new UnauthorizedAccessException("当前用户没有该项目的操作权限。");
        if (!IsLongLeadScope(package.Scope) || package.State != ReleasePackageState.Published)
            throw new PdmRuleException("只有已发布的长交期发布包可以重试U9C串联。");
        if (bomHeaderService is null || approvalU9Automation is null)
            throw new PdmRuleException("U9C自动串联服务尚未启用。");

        var generated = await bomHeaderService.EnsureApplicationsAfterBomApprovalAsync(
            package.ProjectId, BomHeaderService.HeaderKind(package.Scope), actor, cancellationToken);
        var automation = await approvalU9Automation.ContinueAfterReleaseAsync(
            package.ProjectId, actor, BomHeaderService.ReleasedHeaderKinds(package), cancellationToken);
        await AuditAsync(actor, "release-package.long-lead-u9.retry", nameof(ReleasePackage), package.Id.ToString(),
            $"{package.Number}；BOM料号自动生成{generated.GeneratedCount}项、后台审批排队{generated.QueuedApprovalCount}项、已存在{generated.ExistingCount}项；{automation.Stage}；{automation.Message}", cancellationToken);
        return new(package.Id, package.Number, generated, automation);
    }

    public Task<IReadOnlyList<BomItem>> GetBomAsync(Guid projectId, BomKind kind, string actor, UserRole role, CancellationToken cancellationToken,
        bool includeFiles = true, Action<string>? captureEditBase = null) =>
        GetBomAsync(projectId, kind, actor, role, cancellationToken, includeFiles, captureEditBase, groupSummary: false);

    public async Task<IReadOnlyList<BomItem>> GetBomAsync(Guid projectId, BomKind kind, string actor, UserRole role,
        CancellationToken cancellationToken, bool includeFiles, Action<string>? captureEditBase, bool groupSummary)
    {
        if (!await repository.HasProjectContentReadAccessAsync(projectId, actor, role, cancellationToken))
            throw new UnauthorizedAccessException("当前用户没有该项目的读取权限。");
        var working = await repository.GetBomAsync(projectId, kind, cancellationToken);
        var editorSummary = groupSummary && captureEditBase is not null
            && kind is (BomKind.Standard or BomKind.NonStandard or BomKind.Electrical);
        if (!editorSummary)
            captureEditBase?.Invoke(BomSummaryProjection.EditBase(projectId, kind, BomSummaryProjection.Fingerprint(working)));
        var current = await ReadCurrentBomAsync(projectId, kind, cancellationToken, working);
        var items = await BomDrawingRevision.CurrentAsync(repository, current, cancellationToken);
        if (includeFiles && kind == BomKind.Standard && bomFiles is not null)
            items = await bomFiles.CaptureAsync(items, cancellationToken, refreshCurrent: true, workspace: true);
        if (kind is not (BomKind.Standard or BomKind.NonStandard or BomKind.Electrical))
            return items.Select(item => item with { IsComplete = false }).ToArray();
        var settings = await repository.GetSystemSettingsAsync(cancellationToken);
        var displayed = items.Select(item =>
        {
            var complete = HasRequiredBomValues(item, kind, settings.ValidationRules);
            return item.IsComplete == complete ? item : item with { IsComplete = complete };
        }).ToArray();
        if (!groupSummary) return displayed;
        if (editorSummary)
        {
            // The drawing projection only adds DisplayRevision, IsPublishedInBom and
            // BomPublishedVersion. None is part of the working fingerprint. The cache
            // also verifies completeness per row. Never reuse changed master/file rows.
            if (ReferenceEquals(current, working) && !(includeFiles && kind == BomKind.Standard && bomFiles is not null))
                return BomSummaryProjection.GroupEditorRows(working, displayed,
                    fingerprint => captureEditBase!(BomSummaryProjection.EditBase(projectId, kind, fingerprint)));
            captureEditBase!(BomSummaryProjection.EditBase(projectId, kind, BomSummaryProjection.Fingerprint(working)));
        }
        return BomSummaryProjection.Group(displayed);
    }

    public async Task<IReadOnlyList<BomItem>> GetWearPartBomAsync(Guid projectId, string actor, UserRole role, CancellationToken cancellationToken)
    {
        var kinds = await ReadWearPartBomExportKindsAsync(projectId, actor, cancellationToken);
        var items = new List<BomItem>();
        foreach (var kind in kinds)
            items.AddRange(await ReadCurrentBomAsync(projectId, kind, cancellationToken));
        return items
            .Where(item => item.IsWearPart && !item.IsManuallyExcluded && !item.IsPendingRemoval)
            .OrderBy(item => item.Kind)
            .ThenBy(item => item.Sequence)
            .ToArray();
    }

    public async Task<IReadOnlyList<BomKind>> ReadWearPartBomExportKindsAsync(Guid projectId, string actor, CancellationToken cancellationToken)
    {
        var access = await AuthorizationPolicy.ReadProjectGrantAsync(repository, projectId, actor, cancellationToken);
        if (access is null || !access.Allows(PermissionCodes.ProjectContentView) || !access.Allows(ProjectCenterPermissions.Export))
            throw new UnauthorizedAccessException("当前账号没有该项目的数据导出权限。");
        var kinds = new List<BomKind>();
        if (access.Allows("bom.mechanical.row.export"))
            kinds.AddRange([BomKind.Standard, BomKind.NonStandard, BomKind.Unclassified]);
        if (access.Allows("bom.electrical.row.export")) kinds.Add(BomKind.Electrical);
        if (kinds.Count == 0) throw new UnauthorizedAccessException("当前账号没有该项目的BOM明细导出权限。");
        return kinds;
    }

    public Task<BomItem> ApplyMaterialCodeToBomAsync(Guid projectId, Guid itemId, string materialCode, string actor, CancellationToken cancellationToken) =>
        ApplyMaterialCodeToBomCoreAsync(projectId, itemId, materialCode, actor, false, cancellationToken);

    public Task<BomItem> ApplyAutomaticallyMatchedMaterialCodeToBomAsync(Guid projectId, Guid itemId, string materialCode, string actor, CancellationToken cancellationToken) =>
        ApplyMaterialCodeToBomCoreAsync(projectId, itemId, materialCode, actor, true, cancellationToken);

    internal Task<BomItem> CompleteApprovedMaterialCodeAsync(Guid projectId, Guid itemId, string materialCode, string actor, CancellationToken ct) =>
        ApplyMaterialCodeToBomCoreAsync(projectId, itemId, materialCode, actor, false, ct, afterApprovalSync: true);

    private async Task<BomItem> ApplyMaterialCodeToBomCoreAsync(
        Guid projectId,
        Guid itemId,
        string materialCode,
        string actor,
        bool allowMissingDrawingIdentity,
        CancellationToken cancellationToken, Guid? publishingPackage = null, bool afterApprovalSync = false)
    {
        if (string.IsNullOrWhiteSpace(materialCode)) throw new PdmRuleException("料号不能为空。");
        materialCode = materialCode.Trim();
        var current = await repository.FindBomItemAsync(projectId, itemId, cancellationToken)
            ?? throw new PdmNotFoundException("BOM物料不存在。");
        if (current.EngineeringKitReferenceId.HasValue)
            throw new PdmRuleException($"套件“{current.EngineeringKitCode}”展开的子料不能单独更换料号；请重新引用套件。");
        if (current.CopiedFromBomItemId.HasValue)
        {
            var material = materialRepository is null ? null : await materialRepository.FindMaterialBySourceBomItemAsync(itemId, cancellationToken);
            if (material is not { ApprovalStatus: MaterialApprovalStatus.Approved, IsArchived: false }
                || !string.Equals(material.MaterialCode, materialCode, StringComparison.OrdinalIgnoreCase))
                throw new PdmRuleException("复制件只能使用本行正式审批后分配的独立料号。");
            MaterialService.RequireCopyMaterial(current, material);
        }
        await EnsureStandardMaterialIdentityAsync(current, materialCode, allowMissingDrawingIdentity, cancellationToken);
        // 旧申请可能仍为空。晚到的同步结果不得替换工程师后来选择的料号。
        var item = current;
        if (!afterApprovalSync || string.IsNullOrWhiteSpace(current.DrawingNumber))
            item = await repository.UpdateBomMaterialCodeAsync(projectId, itemId, materialCode, cancellationToken, publishingPackage,
                afterApprovalSync ? current : null);
        else if (!string.Equals(current.DrawingNumber.Trim(), materialCode, StringComparison.OrdinalIgnoreCase))
            throw new PdmConflictException("U9C 已同步，来源行料号已变化，未覆盖当前料号，请核对。");
        if (!item.CopiedFromBomItemId.HasValue)
            item = await RefreshBomItemReconciliationAsync(item, actor, cancellationToken);
        if (!item.CopiedFromBomItemId.HasValue && item.Kind != BomKind.Electrical)
            await RefreshManualSourceDuplicateFlagsAsync(projectId, actor, cancellationToken);
        item = await repository.FindBomItemAsync(projectId, itemId, cancellationToken) ?? item;
        if (!item.CopiedFromBomItemId.HasValue && !item.IsManuallyExcluded && item.SourceDocumentId.HasValue && item.Kind != BomKind.Electrical)
        {
            await EnqueueCadPropertyWritebackAsync(item, actor, cancellationToken);
            await EnqueueLinkedDrawingMaterialCodeWritebacksAsync(item, actor, cancellationToken);
        }
        await AuditAsync(actor, allowMissingDrawingIdentity ? "bom.material-code.auto-apply" : "bom.material-code.apply",
            nameof(BomItem), item.Id.ToString(), materialCode.Trim(), cancellationToken);
        return item;
    }

    public async Task<BomVersion> UpdateBomMultiplierAsync(Guid projectId, BomKind kind, int multiplier, int expectedMultiplier,
        string actor, UserRole role, CancellationToken cancellationToken)
    {
        if (kind is not (BomKind.Standard or BomKind.NonStandard or BomKind.Electrical))
            throw new PdmRuleException("只有标准件、非标件和电气件BOM可以设置整套倍率。");
        if (multiplier is < 1 or > 1000) throw new PdmRuleException("BOM整套倍率必须是1到1000之间的整数。");
        await ProjectPermissionPolicy.RequireAsync(repository, projectId, actor, role, BomEditPermission(kind), cancellationToken);
        await RequireBomEditPermissionAsync(projectId, actor, role, kind, cancellationToken, "update");
        await EnsureBomChangeAllowedAsync(projectId, cancellationToken, kind);
        if (await CurrentBomMultiplierAsync(projectId, kind, cancellationToken) != expectedMultiplier)
            throw new PdmConflictException("BOM整套倍率已被其他操作修改，请刷新后重试。");
        var items = await repository.GetBomAsync(projectId, kind, cancellationToken);
        var draft = await repository.SaveBomDraftAsync(projectId, kind, items, actor, cancellationToken);
        return await repository.UpdateBomVersionMultiplierAsync(draft.Id, multiplier, expectedMultiplier, actor, cancellationToken);
    }

    public async Task<IReadOnlyList<BomItem>> ReplaceBomAsync(
        Guid projectId,
        BomKind kind,
        IReadOnlyList<BomItemInput> inputs,
        string actor,
        UserRole role,
        CancellationToken cancellationToken,
        bool preserveNewIds = false,
        IReadOnlySet<Guid>? pendingQuantitySources = null,
        string? expectedFingerprint = null,
        BomSummarySave? summarySave = null,
        string? editBase = null,
        Action<Guid[]>? captureCreatedIds = null)
    {
        await ProjectPermissionPolicy.RequireAsync(repository, projectId, actor, role, BomEditPermission(kind), cancellationToken);
        if (kind is not (BomKind.Standard or BomKind.NonStandard or BomKind.Electrical))
            throw new PdmRuleException("BOM类型必须是标准件、非标件或电气。");
        _ = await repository.FindProjectAsync(projectId, cancellationToken)
            ?? throw new PdmNotFoundException("项目不存在。");
        if (summarySave is not null && !await repository.HasProjectContentReadAccessAsync(projectId, actor, role, cancellationToken))
            throw new UnauthorizedAccessException("当前用户没有该项目的读取权限。");
        var existing = await repository.GetBomItemsForUpdateAsync(projectId, kind, cancellationToken);
        BomImportPlan.VerifyCurrent(expectedFingerprint, existing);
        var writeFingerprint = expectedFingerprint ?? BomSummaryProjection.Fingerprint(existing);
        if (editBase is not null && editBase != BomSummaryProjection.EditBase(projectId, kind, writeFingerprint))
            throw new PdmConflictException("BOM 工作版已变化，请刷新并核对原行后再保存。");
        var saveSettings = await repository.GetSystemSettingsAsync(cancellationToken);
        var validationRules = saveSettings.ValidationRules;
        if (summarySave is not null)
        {
            // Expand edits and guard the write from the same snapshot. A second read can make stale rows look current.
            var displayed = await BomDrawingRevision.CurrentAsync(repository,
                await ReadCurrentBomAsync(projectId, kind, cancellationToken, existing), cancellationToken);
            inputs = BomSummaryProjection.Expand(WithCurrentCompleteness(displayed, kind, validationRules),
                summarySave.Edits, inputs, summarySave.Order, summarySave.ConfigurationSources);
        }
        var duplicateSequence = inputs.GroupBy(item => item.Sequence).FirstOrDefault(group => group.Count() > 1);
        if (duplicateSequence is not null)
        {
            throw new PdmRuleException($"BOM序号{duplicateSequence.Key}重复。");
        }
        var duplicateId = inputs.Where(item => item.Id.HasValue).GroupBy(item => item.Id).FirstOrDefault(group => group.Count() > 1);
        if (duplicateId is not null) throw new PdmRuleException("同一BOM行不能重复提交。");

        var invalidKitLine = inputs.FirstOrDefault(input => input.EngineeringKitReferenceId.HasValue !=
            (input.EngineeringKitId.HasValue && input.EngineeringKitRevisionId.HasValue && input.EngineeringKitComponentId.HasValue
                && input.EngineeringKitVersionNumber.HasValue && !string.IsNullOrWhiteSpace(input.EngineeringKitCode)));
        if (invalidKitLine is not null) throw new PdmRuleException("套件展开行的追溯信息不完整，请重新引用套件。");
        var duplicateKitComponent = inputs.Where(input => input.EngineeringKitReferenceId.HasValue)
            .GroupBy(input => new { input.EngineeringKitReferenceId, input.EngineeringKitComponentId })
            .FirstOrDefault(group => group.Count() > 1);
        if (duplicateKitComponent is not null) throw new PdmRuleException("同一套件引用中不能重复包含相同子料。");
        var inconsistentKitReference = inputs.Where(input => input.EngineeringKitReferenceId.HasValue)
            .GroupBy(input => input.EngineeringKitReferenceId)
            .FirstOrDefault(group => group.Select(input => new
            {
                input.EngineeringKitId,
                input.EngineeringKitRevisionId,
                Code = input.EngineeringKitCode?.Trim().ToUpperInvariant(),
                input.EngineeringKitVersionNumber
            }).Distinct().Count() > 1);
        if (inconsistentKitReference is not null) throw new PdmRuleException("同一套件引用必须固定为同一个已发布版本。");

        var existingById = existing.ToDictionary(item => item.Id);
        var consolidatedSourceIds = new HashSet<Guid>();
        var consolidatedQuantities = new Dictionary<Guid,decimal>();
        var consolidations = inputs.Where(input=>input.IsSummaryQuantity && input.ConsolidatedSourceIds is {Count:>1}).ToArray();
        if (consolidations.Length>0)
        {
            var sourceGroups = BomSummaryProjection.Group(
                await BomDrawingRevision.CurrentAsync(repository, existing, cancellationToken), includeFingerprint: false)
                .ToDictionary(group => group.Id);
            var relationOwners = existing.Where(row => row.RelationMainBomItemId.HasValue)
                .Select(row => row.RelationMainBomItemId!.Value).ToHashSet();
            foreach(var consolidation in consolidations)
            {
                var ids=consolidation.ConsolidatedSourceIds!.ToHashSet();
                if (consolidation.Id is not Guid owner || !sourceGroups.TryGetValue(owner, out var group)
                    || !ids.SetEquals(group.SummaryItemIds!) || group.EngineeringKitReferenceId.HasValue || group.RelationMainBomItemId.HasValue
                    || group.RelationAllocations.Count > 0 || relationOwners.Overlaps(ids))
                    throw new PdmConflictException("汇总物料来源已变化，请刷新BOM后重试；关联配置请通过对应组合行修改数量。");
                consolidatedSourceIds.UnionWith(ids.Where(id=>id!=consolidation.Id));
                consolidatedQuantities[group.Id]=group.Quantity;
            }
        }
        if (kind == BomKind.Standard && materialRepository is not null)
        {
            var changedCodes = inputs.Where(input => input.Quantity > 0 && !string.IsNullOrWhiteSpace(input.DrawingNumber)
                && (!input.Id.HasValue || !existingById.TryGetValue(input.Id.Value, out var previous)
                    || previous.Source == "Manual" && !previous.SourceDocumentId.HasValue
                    || !string.Equals(previous.DrawingNumber.Trim(), input.DrawingNumber.Trim(), StringComparison.OrdinalIgnoreCase)))
                .Select(input => input.DrawingNumber.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            var knownCodes = (await materialRepository.FindMaterialsByCodesAsync(changedCodes, cancellationToken))
                .Select(material => material.MaterialCode).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var missingCodes = changedCodes.Where(code => !knownCodes.Contains(code)).ToArray();
            if (missingCodes.Length > 0) throw new PdmRuleException($"料号不存在于料品主档：{string.Join("、", missingCodes)}。请引用已有料品，或清空料号后申请料号；本次BOM未保存。");
        }
        var existingByDocument = existing.ToLookup(item => item.SourceDocumentId);
        var inputIds = inputs.Where(input => input.Id.HasValue).Select(input => input.Id!.Value).ToHashSet();
        var inputsByDocument = inputs.ToLookup(input => input.SourceDocumentId);
        var inputKitReferences = inputs.Select(input => input.EngineeringKitReferenceId).ToHashSet();
        var omittedRequiredKitItem = existing.FirstOrDefault(existingItem => existingItem.EngineeringKitReferenceId.HasValue
            && !existingItem.EngineeringKitComponentOptional && !existingItem.IsManuallyExcluded
            && inputKitReferences.Contains(existingItem.EngineeringKitReferenceId)
            && !inputIds.Contains(existingItem.Id));
        if (omittedRequiredKitItem is not null)
            throw new PdmRuleException($"套件“{omittedRequiredKitItem.EngineeringKitCode}”的必选子料“{omittedRequiredKitItem.DrawingNumber}”不能删除；请删除整个套件引用后重新选择。");
        if (kind == BomKind.NonStandard
            && validationRules.NonStandard.Contains(BomValidationFieldCatalog.Material, StringComparer.OrdinalIgnoreCase))
        {
            var missingMaterialRows = inputs
                .Where(input => input.Id is not Guid id || existingById.GetValueOrDefault(id)?.HistoricalOrigin is null
                    || !string.IsNullOrWhiteSpace(existingById[id].Material))
                .Where(input => input.Quantity > 0 && string.IsNullOrWhiteSpace(input.Material))
                .OrderBy(input => input.Sequence)
                .Select(input => input.Sequence)
                .ToArray();
            if (missingMaterialRows.Length > 0)
                throw new PdmRuleException($"非标件BOM保存前必须补全材质；第 {string.Join("、", missingMaterialRows)} 行缺少材质。");
        }
        var recycledConflict = existing.FirstOrDefault(existingItem => existingItem.IsManuallyExcluded
            && (inputIds.Contains(existingItem.Id) || inputsByDocument[existingItem.SourceDocumentId].Any(input =>
                !input.Id.HasValue && SameBomSource(input.SourceDocumentId, input.SourceConfiguration, input.SourceInstancePath, existingItem))));
        if (recycledConflict is not null)
        {
            var recycledLabel = new[] { recycledConflict.DrawingNumber, recycledConflict.Name, recycledConflict.Specification }
                .FirstOrDefault(value => !string.IsNullOrWhiteSpace(value))?.Trim() ?? recycledConflict.Id.ToString();
            throw new PdmConflictException($"物料“{recycledLabel}”已在回收站中，请先从回收站恢复。");
        }
        if (kind is BomKind.Standard or BomKind.NonStandard)
        {
        var omittedSourceItem = existing.FirstOrDefault(existingItem => existingItem.SourceDocumentId.HasValue
                && !existingItem.IsManuallyExcluded
                && !consolidatedSourceIds.Contains(existingItem.Id)
                && !inputIds.Contains(existingItem.Id)
                && !inputsByDocument[existingItem.SourceDocumentId].Any(input =>
                    SameBomSource(input.SourceDocumentId, input.SourceConfiguration, input.SourceInstancePath, existingItem)));
            if (omittedSourceItem is not null)
                throw new PdmRuleException($"图纸来源物料“{omittedSourceItem.DrawingNumber}”不可直接删除；请先从图纸更新，再处理待移除项。");
        }
        var zeroQuantityDeletedAt = timeProvider.GetUtcNow();
        var zeroQuantityDeletedCount = inputs.Count(item => item.Quantity == 0);
        var items = inputs.OrderBy(item => item.Sequence).Select(input =>
        {
            var previousById = input.Id.HasValue ? existingById.GetValueOrDefault(input.Id.Value) : null;
            // 合并导入保留未改动实例的来源、选配、人工覆盖与回写状态。
            if (expectedFingerprint is not null && previousById is not null && input == BomSummaryProjection.Input(previousById))
                return previousById;
            var isExistingSource = previousById?.SourceDocumentId.HasValue == true
                || (input.SourceDocumentId.HasValue && existingByDocument[input.SourceDocumentId].Any(item =>
                    SameBomSource(input.SourceDocumentId, input.SourceConfiguration, input.SourceInstancePath, item)));
            var previous = input.Id.HasValue
                ? previousById
                : input.SourceDocumentId.HasValue
                    ? existingByDocument[input.SourceDocumentId].FirstOrDefault(item => SameBomSource(input.SourceDocumentId, input.SourceConfiguration, input.SourceInstancePath, item))
                    : null;
            if (previous?.EngineeringKitReferenceId is not null
                && (!string.Equals(previous.DrawingNumber, input.DrawingNumber?.Trim(), StringComparison.OrdinalIgnoreCase)
                    || !string.Equals(previous.Name, input.Name?.Trim(), StringComparison.Ordinal)
                    || previous.Quantity != input.Quantity
                    || !string.Equals(previous.Unit, U9UnitCatalog.NormalizeBomUnit(input.Unit), StringComparison.OrdinalIgnoreCase)
                    || !string.Equals(previous.Material ?? string.Empty, input.Material?.Trim() ?? string.Empty, StringComparison.Ordinal)
                    || !string.Equals(previous.Specification ?? string.Empty, input.Specification?.Trim() ?? string.Empty, StringComparison.Ordinal)
                    || !string.Equals(previous.Remark ?? string.Empty, input.Remark?.Trim() ?? string.Empty, StringComparison.Ordinal)
                    || !string.Equals(previous.Brand ?? string.Empty, input.Brand?.Trim() ?? string.Empty, StringComparison.Ordinal)
                    || !string.Equals(previous.SurfaceTreatment ?? string.Empty, input.SurfaceTreatment?.Trim() ?? string.Empty, StringComparison.Ordinal)
                    || !string.Equals(previous.Weight ?? string.Empty, input.Weight?.Trim() ?? string.Empty, StringComparison.Ordinal)))
                throw new PdmRuleException($"套件“{previous.EngineeringKitCode}”展开的子料编码、名称、数量和单位不能直接修改；请重新引用套件。");
            if (input.Sequence <= 0 || input.Quantity < 0)
                throw new PdmRuleException("BOM序号必须有效，数量不能小于0。");
            var becameCounted = previous is not null && !U9UnitCatalog.RequiresWholeQuantity(previous.Unit)
                && U9UnitCatalog.RequiresWholeQuantity(input.Unit);
            if (becameCounted || (previous?.SourceDocumentId is null || previous.Quantity != input.Quantity || input.IsSummaryQuantity)
                && !(previous is not null && previous.Quantity==input.Quantity && pendingQuantitySources?.Contains(previous.Id)==true))
                U9UnitCatalog.RequireWholeQuantity(input.Quantity, input.Unit, $"物料“{input.DrawingNumber}”的数量");
            if (input.Quantity == 0)
            {
                if (previous is null) throw new PdmRuleException("新增BOM物料的数量必须大于0。");
                return previous with
                {
                    Quantity=consolidatedQuantities.GetValueOrDefault(previous.Id,previous.Quantity),
                    IsSummaryQuantity=input.IsSummaryQuantity || previous.IsSummaryQuantity || previous.Source=="Summary",
                    Sequence = input.Sequence,
                    IsManuallyExcluded = true,
                    IsPendingRemoval = false,
                    IsPendingClassification = false,
                    IsManualUnmatched = false,
                    IsManuallyRetained = false,
                    ReconciliationStatus = previous.SourceDocumentId.HasValue ? ReconcileManuallyExcluded : ReconcileDeleted,
                    ReconciliationNote = $"已由{actor}将数量改为0并移入回收站。",
                    ReconciliationUpdatedBy = actor,
                    ReconciliationUpdatedAt = zeroQuantityDeletedAt,
                    DeletedAt = zeroQuantityDeletedAt,
                    DeletedBy = actor,
                    DeleteReason = "数量修改为0，系统自动删除"
                };
            }
            if ((string.IsNullOrWhiteSpace(input.Name) && (kind == BomKind.Electrical || !isExistingSource))
                || string.IsNullOrWhiteSpace(input.Unit)
                || string.IsNullOrWhiteSpace(input.Revision))
            {
                throw new PdmRuleException(kind == BomKind.Electrical
                    ? "电气件BOM序号、名称、数量、单位和版本必须有效。"
                    : "BOM序号、名称、数量、单位和版本必须有效。");
            }

            var material = NullIfWhiteSpace(input.Material);
            var specification = NullIfWhiteSpace(input.Specification);
            var impactStage = NullIfWhiteSpace(input.ImpactStage);
            if (impactStage is not null && impactStage is not (ProjectPlanStage.Assembly or ProjectPlanStage.Commissioning))
                throw new PdmRuleException("影响只能选择装配、调试或不设置。");
            var candidate = new BomItem(
                previous?.Id ?? (preserveNewIds ? input.Id ?? Guid.NewGuid() : Guid.NewGuid()), projectId, kind, input.Sequence, (input.DrawingNumber ?? string.Empty).Trim(), input.Name?.Trim() ?? string.Empty, input.Quantity,
                U9UnitCatalog.NormalizeBomUnit(input.Unit), material, specification, input.Revision.Trim(),
                false)
            {
                Remark = NullIfWhiteSpace(input.Remark),
                Brand = NullIfWhiteSpace(input.Brand),
                SurfaceTreatment = NullIfWhiteSpace(input.SurfaceTreatment),
                HeatTreatment = NullIfWhiteSpace(input.HeatTreatment),
                Weight = NullIfWhiteSpace(input.Weight),
                IsWearPart = input.IsWearPart,
                ImpactStage = impactStage,
                SourceDocumentId = previous?.SourceDocumentId ?? input.SourceDocumentId,
                SourceConfiguration = previous?.SourceConfiguration ?? NullIfWhiteSpace(input.SourceConfiguration),
                SourceInstancePath = previous?.SourceInstancePath ?? NullIfWhiteSpace(input.SourceInstancePath),
                ParentDrawingNumber = input.IsSummaryQuantity ? null : NullIfWhiteSpace(input.ParentDrawingNumber) ?? previous?.ParentDrawingNumber,
                CopiedFromBomItemId = previous?.CopiedFromBomItemId,
                CopiedFromReleasePackageId = previous?.CopiedFromReleasePackageId,
                RelationMainBomItemId = previous?.RelationMainBomItemId,
                EngineeringKitReferenceId = previous?.EngineeringKitReferenceId ?? input.EngineeringKitReferenceId,
                EngineeringKitId = previous?.EngineeringKitId ?? input.EngineeringKitId,
                EngineeringKitRevisionId = previous?.EngineeringKitRevisionId ?? input.EngineeringKitRevisionId,
                EngineeringKitCode = previous?.EngineeringKitCode ?? NullIfWhiteSpace(input.EngineeringKitCode),
                EngineeringKitVersionNumber = previous?.EngineeringKitVersionNumber ?? input.EngineeringKitVersionNumber,
                EngineeringKitComponentId = previous?.EngineeringKitComponentId ?? input.EngineeringKitComponentId,
                RelationAllocations = previous?.RelationAllocations ?? [],
                EngineeringKitRelationAllocations = previous?.EngineeringKitRelationAllocations ?? [],
                EngineeringKitComponentOptional = previous?.EngineeringKitReferenceId.HasValue == true
                    ? previous.EngineeringKitComponentOptional
                    : input.EngineeringKitComponentOptional,
                Source = previous?.Source ?? (input.EngineeringKitReferenceId.HasValue ? "EngineeringKit" : "Manual"),
                SourceQuantityState = previous?.SourceQuantityState,
                IsSummaryQuantity = input.IsSummaryQuantity || previous?.IsSummaryQuantity==true || previous?.Source=="Summary",
                IsManuallyOverridden = previous?.Source == "Auto" || previous?.IsManuallyOverridden == true,
                IsPendingRemoval = previous is not null && IsBlockedAssemblyRow(previous),
                IsPendingClassification = input.IsPendingClassification,
                IsManualUnmatched = input.IsManualUnmatched,
                IsManuallyRetained = input.IsManuallyRetained || input.IsSummaryQuantity,
                IsManuallyExcluded = false,
                IsReleaseExcluded = previous?.IsReleaseExcluded == true,
                ReleaseExclusionReason = previous?.ReleaseExclusionReason,
                ReconciliationStatus = previous?.ReconciliationStatus ?? (previous is null ? ReconcileManualAdded : null),
                ReconciliationNote = previous?.ReconciliationNote ?? (previous is null
                    ? input.EngineeringKitReferenceId.HasValue
                        ? $"由套件 {input.EngineeringKitCode} / V{input.EngineeringKitVersionNumber:D2} 展开。"
                        : "人工新增物料，不来源于当前图档源数据。"
                    : null),
                ReconciliationUpdatedBy = previous?.ReconciliationUpdatedBy ?? (previous is null ? actor : null),
                ReconciliationUpdatedAt = previous?.ReconciliationUpdatedAt ?? (previous is null ? timeProvider.GetUtcNow() : null),
                PropertyWritebackStatus = previous?.PropertyWritebackStatus
            };
            var replaced = WithInventoryReplacement(candidate, input, previous, existingById);
            replaced = replaced with { MasterFilledFields = RetainedMasterFields(previous, replaced) };
            ValidateCopyEdit(previous, replaced);
            if (previous?.CopiedFromBomItemId.HasValue == true)
                replaced = replaced with { IsManuallyRetained = true, IsSummaryQuantity = false, ReleaseTrackingId = previous.ReleaseTrackingId };
            return replaced with { IsComplete = HasRequiredBomValues(replaced, kind, validationRules) };
        }).ToArray();

        var savedIds = items.Select(item => item.Id).ToHashSet();
        items = items.Concat(existing.Where(item => item.IsManuallyExcluded && !savedIds.Contains(item.Id)))
            .Select((item, index) => item with { Sequence = index + 1 })
            .ToArray();

        // Only manual/code duplicates can change here; ordinary source edits do not need a tree rebuild.
        var needsDuplicateCheck = items.Any(item => IsDuplicateSourceStatus(item)
            || (item.Source == "Manual" && !item.SourceDocumentId.HasValue && !item.EngineeringKitReferenceId.HasValue
                && !item.IsManuallyExcluded && !string.IsNullOrWhiteSpace(item.DrawingNumber)));
        var latestSnapshot = needsDuplicateCheck && kind is (BomKind.Standard or BomKind.NonStandard or BomKind.Unclassified)
            ? await repository.GetLatestReferenceSnapshotAsync(projectId, cancellationToken)
            : null;
        if (latestSnapshot is not null)
        {
            var source = await repository.ReadArchiveBomSourceAsync(projectId, cancellationToken);
            var codes = await ReadDuplicateSourceCodesAsync(latestSnapshot, saveSettings, source.Items, cancellationToken);
            items = MarkManualSourceCodeDuplicates(items, codes, actor, timeProvider.GetUtcNow());
        }

        if (items.Any(item => !existingById.ContainsKey(item.Id))) await RequireBomEditPermissionAsync(projectId, actor, role, kind, cancellationToken, "create");
        var activeItemIds = items.Where(item => !item.IsManuallyExcluded).Select(item => item.Id).ToHashSet();
        if (existing.Any(item => !item.IsManuallyExcluded && !consolidatedSourceIds.Contains(item.Id) && !activeItemIds.Contains(item.Id))) await RequireBomEditPermissionAsync(projectId, actor, role, kind, cancellationToken, "delete");
        if (items.Any(item => existingById.TryGetValue(item.Id, out var before) && (CadWritableValuesChanged(before, item) || before.Quantity != item.Quantity || before.Sequence != item.Sequence))) await RequireBomEditPermissionAsync(projectId, actor, role, kind, cancellationToken, "update");
        var locks = await repository.ListActiveBomLocksAsync(projectId, cancellationToken);
        if (locks.Count > 0)
        {
            BomReleaseLock.EnsureUnchanged(locks, existing, items);
            // A whole-table save also posts untouched approval lines. Preserve their exact metadata.
            items = items.Select(row => existingById.TryGetValue(row.Id, out var original) && locks.Any(l => l.Contains(original))
                ? original with { Sequence = row.Sequence } : row).ToArray();
        }
        var writebackIds = kind == BomKind.Electrical
            ? new HashSet<Guid>()
            : items.Where(item => !item.CopiedFromBomItemId.HasValue && !item.IsManuallyExcluded && item.SourceDocumentId.HasValue
                    && (expectedFingerprint is null || !existingById.TryGetValue(item.Id, out var old) || old != item)
                    && !locks.Any(l => l.Contains(item)) && (item.PropertyWritebackStatus == CadPropertyWritebackStatus.PendingSave
                        || CadWritableValuesChanged(existingById.GetValueOrDefault(item.Id), item)))
                .Select(item => item.Id)
                .ToHashSet();
        items = items.Select(item => writebackIds.Contains(item.Id)
            ? item with { PropertyWritebackStatus = CadPropertyWritebackStatus.Pending }
            : item).ToArray();
        var saved = await repository.ReplaceBomAsync(projectId, kind, items, cancellationToken, writeFingerprint);
        captureCreatedIds?.Invoke(saved.Where(row => !existingById.ContainsKey(row.Id)).Select(row => row.Id).ToArray());
        var writebacks = new List<CadPropertyWriteback>();
        var writebackAudits = new List<AuditEntry>();
        var writebackDocuments = saved.Where(item => writebackIds.Contains(item.Id))
            .Select(item => item.SourceDocumentId!.Value).Distinct()
            .Select(id => new DocumentVersionVerificationRequest(id, null)).ToArray();
        var writebackVersions = writebackDocuments.Length == 0
            ? new Dictionary<Guid, DocumentVersionVerification?>()
            : (await repository.ListDocumentVersionVerificationsAsync(writebackDocuments, cancellationToken))
                .ToDictionary(result => result.DocumentId, result => result.Latest);
        foreach (var item in saved.Where(item => writebackIds.Contains(item.Id)))
        {
            var request = await CreateCadPropertyWritebackAsync(item, actor, saveSettings, cancellationToken, writebackVersions);
            if (request is null) continue;
            writebacks.Add(request);
            writebackAudits.Add(new AuditEntry(Guid.NewGuid(), timeProvider.GetUtcNow(), actor,
                "cad-property-writeback.enqueue", nameof(CadPropertyWriteback), request.Id.ToString(), $"{item.DrawingNumber}:{request.ExpectedRevision}"));
        }
        if (writebacks.Count > 0)
            await repository.EnqueueCadPropertyWritebackBatchAsync(writebacks, writebackAudits, cancellationToken);
        await repository.SetBomEmptyDeclarationAsync(projectId, kind, false, actor, cancellationToken);
        var publishable = saved.Where(IsPublishableBomItem).ToArray();
        if (!BomSnapshotsEqual(existing.Where(IsPublishableBomItem).ToArray(), publishable))
            await repository.SaveBomDraftAsync(projectId, kind, publishable, actor, cancellationToken);
        await AuditAsync(actor, "bom.replace", nameof(BomItem), projectId.ToString(), $"{kind}:{saved.Count};零数量移入回收站:{zeroQuantityDeletedCount}", cancellationToken);
        var propertyChanges = saved.Where(item => existingById.TryGetValue(item.Id, out var before)
                && CadWritableValuesChanged(before, item))
            .Select(item => new { item.Id, item.DrawingNumber,
                Before = BomPropertyAuditValues(existingById[item.Id]), After = BomPropertyAuditValues(item) }).ToArray();
        if (propertyChanges.Length > 0)
            await AuditAsync(actor, "bom.attributes.change", nameof(BomItem), projectId.ToString(),
                System.Text.Json.JsonSerializer.Serialize(propertyChanges), cancellationToken);
        var current = await repository.GetBomAsync(projectId, kind, cancellationToken);
        return kind == BomKind.Standard && bomFiles is not null
            ? await bomFiles.CaptureAsync(current.Any(item => item.HistoricalOrigin is not null)
                    ? await BomDrawingRevision.CurrentAsync(repository, current, cancellationToken) : current,
                cancellationToken, refreshCurrent: true, workspace: true)
            : current;
    }

    private static object BomPropertyAuditValues(BomItem item) => new {
        item.Name, item.Specification, item.Brand, item.Material, item.SurfaceTreatment,
        item.Weight, item.Unit, item.Remark, item.Quantity };

    public async Task<BomGenerationResult> GenerateMechanicalBomAsync(Guid projectId, bool apply, string actor, UserRole role, CancellationToken cancellationToken)
    {
        await RequireBomEditPermissionAsync(projectId, actor, role, BomKind.Standard, cancellationToken, "create");
        if (!await repository.HasProjectContentReadAccessAsync(projectId, actor, role, cancellationToken))
            throw new UnauthorizedAccessException("当前用户没有该项目的操作权限。");
        var snapshot = await repository.GetLatestReferenceSnapshotAsync(projectId, cancellationToken)
            ?? throw new PdmRuleException("项目尚无已存档的设计树，不能生成BOM。");
        var result = await GenerateMechanicalBomFromSnapshotAsync(projectId, snapshot, actor, cancellationToken, apply);
        if (apply || result.QuantityDifferences.Count == 0) return result;
        return await WithPublishedSourceQuantitiesAsync(projectId, result, cancellationToken);
    }

    public async Task<IReadOnlyList<BomItem>> GetBomSourceDataAsync(Guid projectId, string actor, UserRole role, CancellationToken cancellationToken, Guid? rootDocumentId = null)
    {
        var snapshot = await ReadMechanicalSourceAsync(projectId, rootDocumentId, actor, role, cancellationToken);
        if (snapshot is null) return Array.Empty<BomItem>();
        var generated = await GenerateMechanicalBomFromSnapshotAsync(projectId, snapshot, actor, cancellationToken, false, false);
        var maintained = (await repository.GetBomAsync(projectId, BomKind.Standard, cancellationToken))
            .Concat(await repository.GetBomAsync(projectId, BomKind.NonStandard, cancellationToken))
            .Concat(await repository.GetBomAsync(projectId, BomKind.Unclassified, cancellationToken))
            .Concat(await repository.GetBomAsync(projectId, BomKind.Virtual, cancellationToken))
            .Concat(await repository.GetBomAsync(projectId, BomKind.ComponentDrawing, cancellationToken))
            .Where(item => item.SourceDocumentId.HasValue && !item.IsPendingRemoval && !item.IsManuallyExcluded)
            .ToArray();
        var maintainedSources = new MechanicalSourceIndex(maintained);
        var validationRules = (await repository.GetSystemSettingsAsync(cancellationToken)).ValidationRules;
        var now = timeProvider.GetUtcNow();
        return generated.StandardItems
            .Concat(generated.NonStandardItems)
            .Concat(generated.UnclassifiedItems)
            .Concat(generated.VirtualItems).Concat(generated.ComponentDrawingItems)
            .Where(item => item.SourceDocumentId.HasValue && !item.IsPendingRemoval)
            .OrderBy(item => item.DrawingNumber, StringComparer.OrdinalIgnoreCase)
            .Select((item, index) =>
            {
                var current = maintainedSources.For(item).FirstOrDefault(candidate => SameBomSource(candidate, item));
                if (current is null)
                {
                    if (IsDuplicateSourceStatus(item))
                    {
                        return item with { Sequence = index + 1 };
                    }
                    if (item.Kind is BomKind.Virtual or BomKind.ComponentDrawing)
                    {
                        return item with
                        {
                            Sequence = index + 1,
                            IsComplete = false,
                            IsPendingClassification = false,
                            ReconciliationStatus = item.Kind.ToString(),
                            ReconciliationNote = $"{BomKindLabel(item.Kind)}仅保留在源数据中，不进入标准件、非标件或电气件BOM。",
                            ReconciliationUpdatedBy = actor,
                            ReconciliationUpdatedAt = now
                        };
                    }
                    var classified = item.Kind is BomKind.Standard or BomKind.NonStandard;
                    return item with
                    {
                        Sequence = index + 1,
                        IsComplete = classified && HasRequiredBomValues(item, item.Kind, validationRules),
                        ReconciliationStatus = classified ? "PendingBomSync" : ReconcilePendingClassification,
                        ReconciliationNote = classified
                            ? $"已识别为{BomKindLabel(item.Kind)}，尚未同步到维护BOM。"
                            : "图档源数据缺少有效分类，请核对后选择标准件、非标件、虚拟件或部件图。",
                        ReconciliationUpdatedBy = actor,
                        ReconciliationUpdatedAt = now
                    };
                }

                var differences = SourceDataDifferences(current, item);
                return item with
                {
                    Id = current.Id,
                    MaintainedItem = current,
                    Kind = current.Kind is BomKind.Virtual or BomKind.ComponentDrawing ? current.Kind : item.Kind,
                    Sequence = index + 1,
                    IsComplete = current.Kind is not (BomKind.Virtual or BomKind.ComponentDrawing) && item.Kind is BomKind.Standard or BomKind.NonStandard && HasRequiredBomValues(item, item.Kind, validationRules),
                    IsPendingClassification = current.Kind is BomKind.Virtual or BomKind.ComponentDrawing ? false : item.IsPendingClassification,
                    ReconciliationStatus = differences.Count == 0 ? "SourceMatched" : "ManualOverrideMismatch",
                    ReconciliationNote = differences.Count == 0
                        ? "BOM维护值已与图档源数据一致。"
                        : $"BOM维护值与图档源数据不一致：{string.Join('、', differences)}。",
                    ReconciliationUpdatedBy = actor,
                    ReconciliationUpdatedAt = now
                };
            })
            .ToArray();
    }

    public async Task<IReadOnlyList<BomItem>> ResolveBomItemAsync(Guid projectId, Guid itemId, ResolveBomItemCommand command, string actor, UserRole role, CancellationToken cancellationToken)
    {
        var action = command.Action?.Trim().ToLowerInvariant();
        if (action == "remove")
            return await DeleteBomItemsAsync(projectId, new([itemId], command.Reason ?? ""), actor, role, cancellationToken, command);
        await RequireAnyBomEditPermissionAsync(projectId, actor, role, cancellationToken);
        if (!await repository.HasProjectContentReadAccessAsync(projectId, actor, role, cancellationToken))
            throw new UnauthorizedAccessException("当前用户没有该项目的操作权限。");
        if (command.Action is "quantity-retain" or "quantity-follow" or "quantity-pending")
            return await ResolveSourceQuantityAsync(projectId, itemId, command, actor, role, cancellationToken);
        var standard = (await repository.GetBomAsync(projectId, BomKind.Standard, cancellationToken)).ToList();
        var nonStandard = (await repository.GetBomAsync(projectId, BomKind.NonStandard, cancellationToken)).ToList();
        var unclassified = (await repository.GetBomAsync(projectId, BomKind.Unclassified, cancellationToken)).ToList();
        var electrical = (await repository.GetBomAsync(projectId, BomKind.Electrical, cancellationToken)).ToList();
        var validationRules = (await repository.GetSystemSettingsAsync(cancellationToken)).ValidationRules;
        var item = standard.Concat(nonStandard).Concat(unclassified).Concat(electrical).FirstOrDefault(candidate => candidate.Id == itemId)
            ?? throw new PdmNotFoundException("BOM物料不存在。");
        await RequireBomEditPermissionAsync(projectId, actor, role, new[] { item.Kind, command.TargetKind ?? item.Kind }, cancellationToken);
        if (action == "merge-source")
            await RequireBomEditPermissionAsync(projectId, actor, role, item.Kind, cancellationToken, "delete");
        await EnsureBomRowsAvailableAsync(projectId, [item], cancellationToken);
        var now = timeProvider.GetUtcNow();
        if (item.CopiedFromBomItemId.HasValue)
            throw new PdmRuleException("独立复制件不能与图档源数据合并或重新归类。");
        if (IsBlockedAssemblyRow(item))
            throw new PdmRuleException("此实例的上级装配体已停止展开，请先核对上级分类并重新生成 BOM。");
        if (action == "merge-source")
            return await MergeManualDuplicateIntoSourceAsync(projectId, item, standard, nonStandard, unclassified, electrical, actor, validationRules, now, cancellationToken);

        BomItem[] before = [.. standard, .. nonStandard, .. unclassified, .. electrical];
        standard.RemoveAll(candidate => candidate.Id == itemId);
        nonStandard.RemoveAll(candidate => candidate.Id == itemId);
        unclassified.RemoveAll(candidate => candidate.Id == itemId);
        electrical.RemoveAll(candidate => candidate.Id == itemId);
        BomItem resolved;
        switch (action)
        {
            case "retain":
                resolved = item with
                {
                    Source = "Manual",
                    IsPendingRemoval = false,
                    IsManualUnmatched = false,
                    IsManuallyRetained = true,
                    IsComplete = HasRequiredBomValues(item, item.Kind, validationRules),
                    ReconciliationStatus = item.ReconciliationStatus == ReconcileDuplicateSourcePending
                        ? ReconcileDuplicateSourceRetained
                        : ReconcileManuallyRetained,
                    ReconciliationNote = item.ReconciliationStatus == ReconcileDuplicateSourcePending
                        ? $"同编码的图档源数据已由{actor}确认保留人工维护项；重复源数据将自动排除。"
                        : $"最新图档源数据中无对应项，已由{actor}确认保留。",
                    ReconciliationUpdatedBy = actor,
                    ReconciliationUpdatedAt = now
                };
                break;
            case "classify":
                if (command.TargetKind is BomKind.Virtual or BomKind.ComponentDrawing)
                    return await BatchUpdateBomItemsAsync(projectId, new([itemId], ["kind"], command.TargetKind), actor, role, cancellationToken);
                if (command.TargetKind is not (BomKind.Standard or BomKind.NonStandard or BomKind.Electrical))
                    throw new PdmRuleException("图档物料请选择标准件、非标件、虚拟件或部件图。电气件 BOM 独立维护。");
                if (item.SourceDocumentId.HasValue && command.TargetKind == BomKind.Electrical)
                    throw new PdmRuleException("图档采购需求只能归入标准件或非标件BOM。虚拟件和部件图仅保留在源数据中，电气件 BOM 独立维护。");
                resolved = item with
                {
                    Kind = command.TargetKind.Value,
                    IsManuallyOverridden = true,
                    IsPendingClassification = false,
                    IsPendingRemoval = false,
                    IsManualUnmatched = false,
                    IsManuallyRetained = false,
                    IsComplete = HasRequiredBomValues(item with { Kind = command.TargetKind.Value }, command.TargetKind.Value, validationRules),
                    ReconciliationStatus = ReconcileManuallyClassified,
                    ReconciliationNote = $"图档未提供有效分类，已由{actor}归入{BomName(command.TargetKind.Value)}。",
                    ReconciliationUpdatedBy = actor,
                    ReconciliationUpdatedAt = now,
                    PropertyWritebackStatus = item.SourceDocumentId.HasValue ? CadPropertyWritebackStatus.PendingSave : item.PropertyWritebackStatus
                };
                break;
            default:
                throw new PdmRuleException("不支持的BOM处理操作。");
        }
        if (resolved.Kind == BomKind.Standard) standard.Add(resolved);
        else if (resolved.Kind == BomKind.NonStandard) nonStandard.Add(resolved);
        else if (resolved.Kind == BomKind.Electrical) electrical.Add(resolved);
        else unclassified.Add(resolved);
        static BomItem[] Resequence(IEnumerable<BomItem> items) => items.OrderBy(candidate => candidate.DrawingNumber, StringComparer.OrdinalIgnoreCase)
            .Select((candidate, index) => candidate with { Sequence = index + 1 }).ToArray();
        var affectedKinds = new HashSet<BomKind> { item.Kind, resolved.Kind };
        if (!await TryApplyAssemblyClassificationAsync(projectId, null, new Dictionary<Guid, BomItem> { [item.Id] = item },
                [resolved], actor, role, [], [], cancellationToken))
        {
            await repository.ApplyBomBatchAsync(projectId, Resequence(standard), Resequence(nonStandard), Resequence(unclassified),
                Resequence(electrical), [], [], [], [], cancellationToken, affectedKinds: affectedKinds, expectedRows: before);
            foreach (var changedKind in affectedKinds.Where(candidate => candidate is BomKind.Standard or BomKind.NonStandard or BomKind.Electrical))
                await SyncBomDraftAsync(projectId, changedKind, actor, cancellationToken);
        }
        var auditDetail = $"{command.Action}:{command.TargetKind}；{resolved.ReconciliationNote}";
        await AuditAsync(actor, "bom.reconcile", nameof(BomItem), itemId.ToString(), auditDetail, cancellationToken);
        return (await repository.GetBomAsync(projectId, resolved.Kind, cancellationToken));
    }

    public async Task<IReadOnlyList<BomItem>> BatchUpdateBomItemsAsync(Guid projectId, BatchUpdateBomItemsCommand command, string actor, UserRole role, CancellationToken cancellationToken)
    {
        await RequireAnyBomEditPermissionAsync(projectId, actor, role, cancellationToken);
        if (!await repository.HasProjectContentReadAccessAsync(projectId, actor, role, cancellationToken))
            throw new UnauthorizedAccessException("当前用户没有该项目的操作权限。");
        var itemIds = command.ItemIds.Distinct().ToArray();
        if (itemIds.Length == 0) throw new PdmRuleException("请至少选择一条BOM物料。");
        if (itemIds.Length > 500) throw new PdmRuleException("单次最多批量编辑500条BOM物料。");
        var fields = command.Fields.Select(field => field.Trim()).Where(field => field.Length > 0).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (fields.Count == 0) throw new PdmRuleException("请至少选择一个要批量修改的属性。");
        var affectsRelease = fields.Any(field => !field.Equals("isWearPart", StringComparison.OrdinalIgnoreCase)
            && !field.Equals("impactStage", StringComparison.OrdinalIgnoreCase));
        var allowedFields = new HashSet<string>(["kind", "unit", "drawingNumber", "name", "specification", "remark", "brand", "material", "surfaceTreatment", "weight", "quantity", "revision", "parentDrawingNumber", "impactStage", "isWearPart"], StringComparer.OrdinalIgnoreCase);
        var unsupported = fields.FirstOrDefault(field => !allowedFields.Contains(field));
        if (unsupported is not null) throw new PdmRuleException($"不支持批量修改属性：{unsupported}。");
        if (fields.Contains("kind") && command.TargetKind is not (BomKind.Standard or BomKind.NonStandard or BomKind.Electrical or BomKind.Virtual or BomKind.ComponentDrawing))
            throw new PdmRuleException("图档物料请选择标准件、非标件、虚拟件或部件图。电气件 BOM 独立维护。");
        if (fields.Contains("quantity") && command.Quantity is null or <= 0)
            throw new PdmRuleException("数量必须大于0。");
        if (fields.Contains("isWearPart") && command.IsWearPart is null)
            throw new PdmRuleException("易损件必须选择是或否。");
        var impactStage = Optional(command.ImpactStage);
        if (fields.Contains("impactStage") && impactStage is not null && impactStage is not (ProjectPlanStage.Assembly or ProjectPlanStage.Commissioning))
            throw new PdmRuleException("影响只能选择装配、调试或不设置。");
        static string Required(string? value, string label)
        {
            value = value?.Trim();
            if (string.IsNullOrWhiteSpace(value)) throw new PdmRuleException($"{label}不能为空。");
            return value;
        }
        static string? Optional(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        string RequiredIfSelected(string field, string? value, string label) => fields.Contains(field) ? Required(value, label) : string.Empty;
        if (fields.Contains("unit")) _ = U9UnitCatalog.Normalize(command.Unit);
        _ = RequiredIfSelected("name", command.Name, "物料名称");
        _ = RequiredIfSelected("revision", command.Revision, "版本");

        var standard = (await repository.GetBomAsync(projectId, BomKind.Standard, cancellationToken)).ToList();
        var nonStandard = (await repository.GetBomAsync(projectId, BomKind.NonStandard, cancellationToken)).ToList();
        var unclassified = (await repository.GetBomAsync(projectId, BomKind.Unclassified, cancellationToken)).ToList();
        var electrical = (await repository.GetBomAsync(projectId, BomKind.Electrical, cancellationToken)).ToList();
        var virtualItems = (await repository.GetBomAsync(projectId, BomKind.Virtual, cancellationToken)).ToList();
        var componentDrawingItems = (await repository.GetBomAsync(projectId, BomKind.ComponentDrawing, cancellationToken)).ToList();
        var validationRules = (await repository.GetSystemSettingsAsync(cancellationToken)).ValidationRules;
        var originals = standard.Concat(nonStandard).Concat(unclassified).Concat(electrical).Concat(virtualItems).Concat(componentDrawingItems).Where(item => itemIds.Contains(item.Id)).ToDictionary(item => item.Id);
        if (originals.Count != itemIds.Length) throw new PdmNotFoundException("选中的BOM物料已变化，请刷新后重新选择。");
        await RequireBomEditPermissionAsync(projectId, actor, role, originals.Values.Select(item => item.Kind).Append(command.TargetKind ?? originals.Values.First().Kind), cancellationToken);
        await EnsureBomRowsAvailableAsync(projectId, originals.Values, cancellationToken);
        if (originals.Values.Any(item => item.IsManuallyExcluded))
            throw new PdmRuleException("回收站中的物料不能直接编辑，请先执行恢复。");
        if (originals.Values.Any(IsBlockedAssemblyRow))
            throw new PdmRuleException("选中实例的上级装配体已停止展开，请先核对上级分类并重新生成 BOM。");
        if (fields.Contains("kind") && command.TargetKind == BomKind.Electrical && originals.Values.Any(item => item.SourceDocumentId.HasValue))
            throw new PdmRuleException("图档采购需求只能归入标准件或非标件BOM。虚拟件和部件图仅保留在源数据中，电气件 BOM 独立维护。");
        if (fields.Contains("kind") && command.TargetKind is (BomKind.Virtual or BomKind.ComponentDrawing) && originals.Values.Any(item => !item.SourceDocumentId.HasValue))
            throw new PdmRuleException("虚拟件和部件图仅适用于有图档来源的物料。");
        var updatedById = new Dictionary<Guid, BomItem>();
        var reconciliationTime = timeProvider.GetUtcNow();
        foreach (var itemId in itemIds)
        {
            var original = originals[itemId];
            var targetKind = fields.Contains("kind") ? command.TargetKind!.Value : original.Kind;
            var updated = original with
            {
                Kind = targetKind,
                Unit = fields.Contains("unit") ? U9UnitCatalog.Normalize(command.Unit) : original.Unit,
                DrawingNumber = fields.Contains("drawingNumber") ? command.DrawingNumber?.Trim() ?? string.Empty : original.DrawingNumber,
                Name = fields.Contains("name") ? Required(command.Name, "物料名称") : original.Name,
                Specification = fields.Contains("specification") ? Optional(command.Specification) : original.Specification,
                Remark = fields.Contains("remark") ? Optional(command.Remark) : original.Remark,
                Brand = fields.Contains("brand") ? Optional(command.Brand) : original.Brand,
                Material = fields.Contains("material") ? Optional(command.Material) : original.Material,
                SurfaceTreatment = fields.Contains("surfaceTreatment") ? Optional(command.SurfaceTreatment) : original.SurfaceTreatment,
                HeatTreatment = fields.Contains("heatTreatment") ? Optional(command.HeatTreatment) : original.HeatTreatment,
                Weight = fields.Contains("weight") ? Optional(command.Weight) : original.Weight,
                Quantity = fields.Contains("quantity") ? command.Quantity!.Value : original.Quantity,
                IsSummaryQuantity = original.IsSummaryQuantity || fields.Contains("quantity"),
                Revision = fields.Contains("revision") ? Required(command.Revision, "版本") : original.Revision,
                ParentDrawingNumber = fields.Contains("parentDrawingNumber") ? Optional(command.ParentDrawingNumber) : original.ParentDrawingNumber,
                ImpactStage = fields.Contains("impactStage") ? impactStage : original.ImpactStage,
                IsWearPart = fields.Contains("isWearPart") ? command.IsWearPart!.Value : original.IsWearPart,
                IsManuallyOverridden = original.IsManuallyOverridden || original.Source == "Auto",
                IsPendingClassification = fields.Contains("kind") ? false : original.IsPendingClassification,
                IsPendingRemoval = fields.Contains("kind") ? false : original.IsPendingRemoval,
                IsManualUnmatched = fields.Contains("kind") ? false : original.IsManualUnmatched,
                IsManuallyRetained = fields.Contains("kind") ? false : original.IsManuallyRetained,
                IsManuallyExcluded = fields.Contains("kind") ? false : original.IsManuallyExcluded,
                ReconciliationStatus = fields.Contains("kind") ? ReconcileManuallyClassified : original.ReconciliationStatus,
                ReconciliationNote = fields.Contains("kind")
                    ? targetKind is BomKind.Virtual or BomKind.ComponentDrawing
                        ? $"已由{actor}标记为{BomKindLabel(targetKind)}，仅保留在源数据中。"
                        : $"已由{actor}人工归入{BomName(targetKind)}。"
                    : original.ReconciliationNote,
                ReconciliationUpdatedBy = fields.Contains("kind") ? actor : original.ReconciliationUpdatedBy,
                ReconciliationUpdatedAt = fields.Contains("kind") ? reconciliationTime : original.ReconciliationUpdatedAt
            };
            U9UnitCatalog.RequireWholeQuantity(updated.Quantity, updated.Unit, $"物料“{updated.DrawingNumber}”的数量");
            updated = updated with { MasterFilledFields = RetainedMasterFields(original, updated) };
            ValidateCopyEdit(original, updated);
            updated = updated with { IsComplete = HasRequiredBomValues(updated, targetKind, validationRules) };
            if (!updated.CopiedFromBomItemId.HasValue && CadWritableValuesChanged(original, updated) && updated.SourceDocumentId.HasValue)
                updated = updated with { PropertyWritebackStatus = CadPropertyWritebackStatus.PendingSave };
            updatedById[itemId] = updated;
        }

        var snapshot = await repository.GetLatestReferenceSnapshotAsync(projectId, cancellationToken);
        BomItem[] duplicateCheckSourceItems = [];
        var changedAssemblies = fields.Contains("kind") && snapshot is not null
            ? ChangedAssemblies(snapshot, originals, updatedById.Values) : [];
        // 整件分类调整在下方只重算一次，防止已被整件包含的下级属性再阻挡本次修改。
        if (snapshot is not null && changedAssemblies.Length == 0)
        {
            var raw = await GenerateMechanicalBomFromSnapshotAsync(projectId, snapshot, actor, cancellationToken, false, false);
            var rawItems = raw.StandardItems.Concat(raw.NonStandardItems).Concat(raw.ElectricalItems).Concat(raw.UnclassifiedItems).Concat(raw.VirtualItems).Concat(raw.ComponentDrawingItems).ToArray();
            duplicateCheckSourceItems = rawItems.Where(row => !row.IsPendingRemoval).ToArray();
            foreach (var (id, maintained) in updatedById.ToArray())
            {
                if (!maintained.SourceDocumentId.HasValue) continue;
                var source = duplicateCheckSourceItems.FirstOrDefault(candidate => SameBomSource(candidate, maintained));
                if (source is null) continue;
                var differences = SourceDataDifferences(maintained, source);
                updatedById[id] = maintained with
                {
                    ReconciliationStatus = differences.Count > 0 ? "ManualOverrideMismatch" : "SourceMatched",
                    ReconciliationNote = differences.Count > 0
                        ? $"BOM维护值与最新图档源数据不一致：{string.Join('、', differences)}。"
                        : "BOM维护值已与最新图档源数据一致。",
                    ReconciliationUpdatedBy = actor,
                    ReconciliationUpdatedAt = reconciliationTime
                };
            }
        }

        BomItem[] before = [.. standard, .. nonStandard, .. unclassified, .. electrical, .. virtualItems, .. componentDrawingItems];
        standard.RemoveAll(item => itemIds.Contains(item.Id));
        nonStandard.RemoveAll(item => itemIds.Contains(item.Id));
        unclassified.RemoveAll(item => itemIds.Contains(item.Id));
        electrical.RemoveAll(item => itemIds.Contains(item.Id));
        virtualItems.RemoveAll(item => itemIds.Contains(item.Id));
        componentDrawingItems.RemoveAll(item => itemIds.Contains(item.Id));
        foreach (var item in updatedById.Values)
            if (item.Kind == BomKind.Standard) standard.Add(item);
            else if (item.Kind == BomKind.NonStandard) nonStandard.Add(item);
            else if (item.Kind == BomKind.Unclassified) unclassified.Add(item);
            else if (item.Kind == BomKind.Electrical) electrical.Add(item);
            else if (item.Kind == BomKind.ComponentDrawing) componentDrawingItems.Add(item);
            else virtualItems.Add(item);
        static BomItem[] Resequence(IEnumerable<BomItem> items) => items.OrderBy(item => item.DrawingNumber, StringComparer.OrdinalIgnoreCase)
            .Select((item, index) => item with { Sequence = index + 1 }).ToArray();
        BomItem[] PreserveSequence(IEnumerable<BomItem> source) => source.OrderBy(item => item.Sequence).ToArray();
        var affectedKinds = originals.Values.Concat(updatedById.Values).Select(item => item.Kind).ToHashSet();
        BomItem[] Ordered(BomKind kind, IEnumerable<BomItem> rows) =>
            affectsRelease && affectedKinds.Contains(kind) ? Resequence(rows) : PreserveSequence(rows);
        var updatedStandard = Ordered(BomKind.Standard, standard);
        var updatedNonStandard = Ordered(BomKind.NonStandard, nonStandard);
        var updatedUnclassified = Ordered(BomKind.Unclassified, unclassified);
        var updatedElectrical = Ordered(BomKind.Electrical, electrical);
        var updatedVirtual = Ordered(BomKind.Virtual, virtualItems);
        var updatedComponentDrawing = Ordered(BomKind.ComponentDrawing, componentDrawingItems);
        if (snapshot is not null)
        {
            updatedStandard = MarkManualSourceDuplicates(updatedStandard, duplicateCheckSourceItems, actor, reconciliationTime);
            updatedNonStandard = MarkManualSourceDuplicates(updatedNonStandard, duplicateCheckSourceItems, actor, reconciliationTime);
            updatedUnclassified = MarkManualSourceDuplicates(updatedUnclassified, duplicateCheckSourceItems, actor, reconciliationTime);
        }
        var now = timeProvider.GetUtcNow();
        var audits = new[]
        {
            new AuditEntry(Guid.NewGuid(), now, actor, "bom.batch-update", nameof(BomItem), projectId.ToString(),
                $"物料{itemIds.Length}条；属性{string.Join(',', fields.Order())}；{(affectsRelease ? "待保存BOM" : "辅助属性即时保存，不触发发布版本")}")
        };
        // 部件图没有独立的维护BOM保存入口，源数据编辑保存时直接排入属性回写队列。
        var componentWritebacks = new List<CadPropertyWriteback>();
        var writebackSettings = await repository.GetSystemSettingsAsync(cancellationToken);
        foreach (var item in updatedComponentDrawing.Where(item => itemIds.Contains(item.Id)
                     && CadWritableValuesChanged(originals[item.Id], item)))
        {
            var request = await CreateCadPropertyWritebackAsync(item, actor, writebackSettings, cancellationToken);
            if (request is not null) componentWritebacks.Add(request);
        }
        var writebackIds = componentWritebacks.Select(request => request.BomItemId).ToHashSet();
        updatedComponentDrawing = updatedComponentDrawing.Select(item => writebackIds.Contains(item.Id)
            ? item with { PropertyWritebackStatus = CadPropertyWritebackStatus.Pending } : item).ToArray();
        var regrouped = changedAssemblies.Length > 0 && await TryApplyAssemblyClassificationAsync(projectId, snapshot, originals,
            updatedStandard.Concat(updatedNonStandard).Concat(updatedUnclassified).Concat(updatedElectrical).Concat(updatedVirtual)
                .Concat(updatedComponentDrawing).Where(item => itemIds.Contains(item.Id)),
            actor, role, componentWritebacks, audits, cancellationToken, changedAssemblies);
        if (!regrouped)
            await repository.ApplyBomBatchAsync(projectId, updatedStandard, updatedNonStandard, updatedUnclassified, updatedElectrical, updatedVirtual, updatedComponentDrawing, componentWritebacks, audits, cancellationToken,
                affectedKinds: affectedKinds, expectedRows: before);
        if (affectsRelease && !regrouped)
        {
            foreach (var changedKind in originals.Values.Select(item => item.Kind).Concat(updatedById.Values.Select(item => item.Kind))
                         .Where(candidate => candidate is BomKind.Standard or BomKind.NonStandard or BomKind.Electrical).Distinct())
                await SyncBomDraftAsync(projectId, changedKind, actor, cancellationToken);
        }
        return updatedStandard.Concat(updatedNonStandard).Concat(updatedUnclassified).Concat(updatedElectrical).Concat(updatedVirtual).Concat(updatedComponentDrawing).Where(item => itemIds.Contains(item.Id)).ToArray();
    }

    public async Task<IReadOnlyList<BomItem>> RestoreBomItemsFromSourceAsync(Guid projectId, RestoreBomItemsFromSourceCommand command, string actor, UserRole role, CancellationToken cancellationToken)
    {
        await RequireAnyBomEditPermissionAsync(projectId, actor, role, cancellationToken);
        if (!await repository.HasProjectContentReadAccessAsync(projectId, actor, role, cancellationToken))
            throw new UnauthorizedAccessException("当前用户没有该项目的操作权限。");
        var itemIds = command.ItemIds.Distinct().ToArray();
        if (itemIds.Length == 0) throw new PdmRuleException("请至少选择一条BOM物料。");
        if (itemIds.Length > 500) throw new PdmRuleException("单次最多恢复500条BOM物料。");
        var standard = (await repository.GetBomAsync(projectId, BomKind.Standard, cancellationToken)).ToList();
        var nonStandard = (await repository.GetBomAsync(projectId, BomKind.NonStandard, cancellationToken)).ToList();
        var unclassified = (await repository.GetBomAsync(projectId, BomKind.Unclassified, cancellationToken)).ToList();
        var electrical = (await repository.GetBomAsync(projectId, BomKind.Electrical, cancellationToken)).ToList();
        var virtualItems = (await repository.GetBomAsync(projectId, BomKind.Virtual, cancellationToken)).ToArray();
        var componentDrawingItems = (await repository.GetBomAsync(projectId, BomKind.ComponentDrawing, cancellationToken)).ToArray();
        var originals = standard.Concat(nonStandard).Where(item => itemIds.Contains(item.Id)).ToDictionary(item => item.Id);
        if (originals.Count != itemIds.Length) throw new PdmRuleException("只能恢复标准件BOM或非标件BOM中的物料。");
        if (originals.Values.Any(item => item.CopiedFromBomItemId.HasValue))
            throw new PdmRuleException("独立复制件只复用原件几何，不能恢复为原件的属性。");
        await RequireBomEditPermissionAsync(projectId, actor, role, originals.Values.Select(item => item.Kind), cancellationToken);
        await EnsureBomRowsAvailableAsync(projectId, originals.Values, cancellationToken);
        if (originals.Values.Any(item => !item.SourceDocumentId.HasValue))
            throw new PdmRuleException("人工新增物料没有图档源数据，不能执行恢复源数据。");

        var snapshot = await repository.GetLatestReferenceSnapshotAsync(projectId, cancellationToken)
            ?? throw new PdmRuleException("项目尚无已存档的设计树，不能恢复图档源数据。");
        var generated = await GenerateMechanicalBomFromSnapshotAsync(projectId, snapshot, actor, cancellationToken, false, false);
        var rawItems = generated.StandardItems.Concat(generated.NonStandardItems).Concat(generated.UnclassifiedItems).Concat(generated.VirtualItems).Concat(generated.ComponentDrawingItems).ToArray();
        var validationRules = (await repository.GetSystemSettingsAsync(cancellationToken)).ValidationRules;
        var now = timeProvider.GetUtcNow();
        var restoredById = new Dictionary<Guid, BomItem>();
        foreach (var itemId in itemIds)
        {
            var original = originals[itemId];
            var source = rawItems.FirstOrDefault(candidate => !candidate.IsPendingRemoval && SameBomSource(candidate, original))
                ?? throw new PdmRuleException($"物料{original.DrawingNumber}在当前图档源数据中不存在，不能恢复。");
            var restored = original with
            {
                Unit = source.Unit,
                DrawingNumber = source.DrawingNumber,
                Name = source.Name,
                Specification = source.Specification,
                Remark = source.Remark,
                Brand = source.Brand,
                Material = source.Material,
                SurfaceTreatment = source.SurfaceTreatment,
                HeatTreatment = source.HeatTreatment,
                Weight = source.Weight,
                Quantity = original.IsSummaryQuantity || original.Source=="Summary" ? original.Quantity : source.Quantity,
                Revision = source.Revision,
                IsPendingRemoval = false,
                IsManualUnmatched = false,
                IsManuallyRetained = false,
                IsManuallyExcluded = false,
                PropertyWritebackStatus = null,
                ReconciliationUpdatedBy = actor,
                ReconciliationUpdatedAt = now
            };
            var differences = SourceDataDifferences(restored, source)
                .Where(difference => !string.Equals(difference, "物料分类", StringComparison.Ordinal))
                .ToArray();
            restored = restored with
            {
                IsManuallyOverridden = restored.Kind != source.Kind || differences.Length > 0,
                IsComplete = HasRequiredBomValues(restored, original.Kind, validationRules),
                ReconciliationStatus = differences.Length == 0 ? "SourceMatched" : "ManualOverrideMismatch",
                ReconciliationNote = differences.Length == 0
                    ? $"已由{actor}恢复为最新图档源数据；BOM分类与排序保持不变。"
                    : $"已由{actor}恢复图档属性；BOM分类与排序保持不变，仍与图档源数据不一致：{string.Join('、', differences)}。"
            };
            restoredById[itemId] = restored;
        }

        static BomItem[] Apply(IEnumerable<BomItem> items, IReadOnlyDictionary<Guid, BomItem> restored) =>
            items.Select(item => restored.TryGetValue(item.Id, out var replacement) ? replacement : item)
                .OrderBy(item => item.Sequence)
                .ToArray();
        var updatedStandard = Apply(standard, restoredById);
        var updatedNonStandard = Apply(nonStandard, restoredById);
        var updatedUnclassified = unclassified.OrderBy(item => item.Sequence).ToArray();
        var updatedElectrical = electrical.OrderBy(item => item.Sequence).ToArray();
        var audit = new AuditEntry(Guid.NewGuid(), now, actor, "bom.restore-source", nameof(BomItem), projectId.ToString(), $"恢复图档源数据{itemIds.Length}条；保留BOM分类与排序");
        await repository.ApplyBomBatchAsync(projectId, updatedStandard, updatedNonStandard, updatedUnclassified, updatedElectrical, virtualItems, componentDrawingItems, [], [audit], cancellationToken,
            affectedKinds: originals.Values.Select(item => item.Kind).ToHashSet(), expectedRows: [.. standard, .. nonStandard]);
        foreach (var changedKind in restoredById.Values.Select(item => item.Kind).Distinct())
            await SyncBomDraftAsync(projectId, changedKind, actor, cancellationToken);
        return restoredById.Values.ToArray();
    }

    public async Task<BomSourceReclassificationPreview> PreviewBomSourceReclassificationAsync(Guid projectId, ReclassifyBomItemsFromSourceCommand command, string actor, UserRole role, CancellationToken cancellationToken)
    {
        var plan = await PrepareBomSourceReclassificationAsync(projectId, command, actor, role, cancellationToken);
        return plan.Preview;
    }

    public async Task<IReadOnlyList<BomItem>> ReclassifyBomItemsFromSourceAsync(Guid projectId, ReclassifyBomItemsFromSourceCommand command, string actor, UserRole role, CancellationToken cancellationToken)
    {
        var plan = await PrepareBomSourceReclassificationAsync(projectId, command, actor, role, cancellationToken);
        var itemIds = plan.UpdatedById.Keys.ToHashSet();
        BomItem[] ApplyKind(IEnumerable<BomItem> items, BomKind kind) => items.Where(item => !itemIds.Contains(item.Id))
            .Concat(plan.UpdatedById.Values.Where(item => item.Kind == kind))
            .OrderBy(item => item.DrawingNumber, StringComparer.OrdinalIgnoreCase)
            .Select((item, index) => item with { Sequence = index + 1 })
            .ToArray();

        var updatedStandard = ApplyKind(plan.Standard, BomKind.Standard);
        var updatedNonStandard = ApplyKind(plan.NonStandard, BomKind.NonStandard);
        var updatedUnclassified = ApplyKind(plan.Unclassified, BomKind.Unclassified);
        var updatedElectrical = plan.Electrical;
        var updatedVirtual = ApplyKind(plan.VirtualItems, BomKind.Virtual);
        var updatedComponentDrawing = ApplyKind(plan.ComponentDrawingItems, BomKind.ComponentDrawing);
        var now = timeProvider.GetUtcNow();
        var audit = new AuditEntry(Guid.NewGuid(), now, actor, "bom.reclassify-source", nameof(BomItem), projectId.ToString(), $"重新归类并同步源数据{itemIds.Count}条；目标{command.TargetKind}；正式料号保护{plan.Preview.Items.Count(item => item.OfficialMaterialCodeProtected)}条");
        if (await TryApplyAssemblyClassificationAsync(projectId, plan.Snapshot, plan.Originals, plan.UpdatedById.Values,
                actor, role, [], [audit], cancellationToken))
            return plan.UpdatedById.Values.ToArray();
        await repository.ApplyBomBatchAsync(projectId, updatedStandard, updatedNonStandard, updatedUnclassified, updatedElectrical, updatedVirtual, updatedComponentDrawing, [], [audit], cancellationToken,
            affectedKinds: plan.Originals.Values.Select(item => item.Kind).Append(command.TargetKind).ToHashSet(),
            expectedRows: [.. plan.Standard, .. plan.NonStandard, .. plan.Unclassified, .. plan.VirtualItems, .. plan.ComponentDrawingItems]);
        foreach (var changedKind in plan.Originals.Values.Select(item => item.Kind).Append(command.TargetKind)
                     .Where(candidate => candidate is BomKind.Standard or BomKind.NonStandard or BomKind.Electrical).Distinct())
            await SyncBomDraftAsync(projectId, changedKind, actor, cancellationToken);
        return plan.UpdatedById.Values.ToArray();
    }

    private async Task<BomSourceReclassificationPlan> PrepareBomSourceReclassificationAsync(Guid projectId, ReclassifyBomItemsFromSourceCommand command, string actor, UserRole role, CancellationToken cancellationToken)
    {
        await RequireBomEditPermissionAsync(projectId, actor, role, BomKind.Standard, cancellationToken);
        if (!await repository.HasProjectContentReadAccessAsync(projectId, actor, role, cancellationToken))
            throw new UnauthorizedAccessException("当前用户没有该项目的操作权限。");
        if (command.TargetKind is not (BomKind.Standard or BomKind.NonStandard))
            throw new PdmRuleException("重新归类只支持标准件BOM或非标件BOM。");
        var itemIds = command.ItemIds.Distinct().ToArray();
        if (itemIds.Length == 0) throw new PdmRuleException("请至少选择一条BOM物料。");
        if (itemIds.Length > 500) throw new PdmRuleException("单次最多重新归类500条BOM物料。");

        var standard = (await repository.GetBomAsync(projectId, BomKind.Standard, cancellationToken)).ToArray();
        var nonStandard = (await repository.GetBomAsync(projectId, BomKind.NonStandard, cancellationToken)).ToArray();
        var unclassified = (await repository.GetBomAsync(projectId, BomKind.Unclassified, cancellationToken)).ToArray();
        var electrical = (await repository.GetBomAsync(projectId, BomKind.Electrical, cancellationToken)).ToArray();
        var virtualItems = (await repository.GetBomAsync(projectId, BomKind.Virtual, cancellationToken)).ToArray();
        var componentDrawingItems = (await repository.GetBomAsync(projectId, BomKind.ComponentDrawing, cancellationToken)).ToArray();
        var originals = standard.Concat(nonStandard).Concat(unclassified).Concat(virtualItems).Concat(componentDrawingItems)
            .Where(item => itemIds.Contains(item.Id)).ToDictionary(item => item.Id);
        if (originals.Count != itemIds.Length) throw new PdmRuleException("选中的BOM物料已变化，或包含不支持重新归类的电气件，请刷新后重试。");
        if (originals.Values.Any(item => item.IsManuallyExcluded)) throw new PdmRuleException("回收站物料不能重新归类。");
        if (originals.Values.Any(item => item.CopiedFromBomItemId.HasValue))
            throw new PdmRuleException("独立复制件只能保留在非标件BOM中。");
        if (originals.Values.Any(item => !item.SourceDocumentId.HasValue)) throw new PdmRuleException("人工新增物料没有图档源数据，不能重新归类并同步。");
        await EnsureBomRowsAvailableAsync(projectId, originals.Values, cancellationToken);

        var snapshot = await repository.GetLatestReferenceSnapshotAsync(projectId, cancellationToken)
            ?? throw new PdmRuleException("项目尚无已存档的设计树，不能重新归类并同步。");
        var generated = await GenerateMechanicalBomFromSnapshotAsync(projectId, snapshot, actor, cancellationToken, false, false);
        var rawItems = generated.StandardItems.Concat(generated.NonStandardItems).Concat(generated.UnclassifiedItems).Concat(generated.VirtualItems).Concat(generated.ComponentDrawingItems).ToArray();
        var validationRules = (await repository.GetSystemSettingsAsync(cancellationToken)).ValidationRules;
        var now = timeProvider.GetUtcNow();
        var updatedById = new Dictionary<Guid, BomItem>();
        var previews = new List<BomSourceReclassificationItemPreview>();
        foreach (var itemId in itemIds)
        {
            var original = originals[itemId];
            var source = rawItems.FirstOrDefault(candidate => !candidate.IsPendingRemoval && SameBomSource(candidate, original))
                ?? throw new PdmRuleException($"物料{original.DrawingNumber}在当前图档源数据中不存在，本次操作已取消。");
            var linkedMaterial = materialRepository is null ? null : await materialRepository.FindMaterialBySourceBomItemAsync(itemId, cancellationToken);
            var protectedCode = linkedMaterial is null ? null
                : linkedMaterial.U9SyncConfirmed && !string.IsNullOrWhiteSpace(linkedMaterial.U9ItemCode) ? linkedMaterial.U9ItemCode.Trim()
                : !string.IsNullOrWhiteSpace(linkedMaterial.MaterialCode) ? linkedMaterial.MaterialCode.Trim() : null;
            var resultCode = protectedCode ?? source.DrawingNumber;
            var updated = original with
            {
                Kind = command.TargetKind,
                Unit = source.Unit,
                DrawingNumber = resultCode,
                Name = source.Name,
                Specification = source.Specification,
                Remark = source.Remark,
                Brand = source.Brand,
                Material = source.Material,
                SurfaceTreatment = source.SurfaceTreatment,
                HeatTreatment = source.HeatTreatment,
                Weight = source.Weight,
                Quantity = original.IsSummaryQuantity || original.Source=="Summary" ? original.Quantity : source.Quantity,
                Revision = source.Revision,
                IsPendingRemoval = false,
                IsPendingClassification = false,
                IsManualUnmatched = false,
                IsManuallyRetained = false,
                IsManuallyExcluded = false,
                PropertyWritebackStatus = original.Kind == command.TargetKind ? null : CadPropertyWritebackStatus.PendingSave,
                ReconciliationUpdatedBy = actor,
                ReconciliationUpdatedAt = now
            };
            var differences = SourceDataDifferences(original, source).ToArray();
            updated = updated with
            {
                IsManuallyOverridden = command.TargetKind != source.Kind
                    || protectedCode is not null && !string.Equals(protectedCode, source.DrawingNumber, StringComparison.OrdinalIgnoreCase),
                IsComplete = HasRequiredBomValues(updated, command.TargetKind, validationRules),
                ReconciliationStatus = "SourceMatched",
                ReconciliationNote = protectedCode is null
                    ? $"已由{actor}重新归类为{BomKindLabel(command.TargetKind)}并同步最新图档源数据。"
                    : $"已由{actor}重新归类为{BomKindLabel(command.TargetKind)}并同步最新图档源数据；正式料号{protectedCode}受保护。"
            };
            updatedById[itemId] = updated;
            previews.Add(new(itemId, original.Kind, command.TargetKind, original.DrawingNumber, source.DrawingNumber, resultCode,
                original.Name, source.Name, differences, protectedCode is not null));
        }
        var preview = new BomSourceReclassificationPreview(command.TargetKind, itemIds.Length, previews.Count(item => item.ChangedFields.Count > 0), previews);
        return new(standard, nonStandard, unclassified, electrical, virtualItems, componentDrawingItems, originals, updatedById, preview, snapshot);
    }

    private sealed record BomSourceReclassificationPlan(
        IReadOnlyList<BomItem> Standard,
        IReadOnlyList<BomItem> NonStandard,
        IReadOnlyList<BomItem> Unclassified,
        IReadOnlyList<BomItem> Electrical,
        IReadOnlyList<BomItem> VirtualItems,
        IReadOnlyList<BomItem> ComponentDrawingItems,
        IReadOnlyDictionary<Guid, BomItem> Originals,
        IReadOnlyDictionary<Guid, BomItem> UpdatedById,
        BomSourceReclassificationPreview Preview, CadReferenceSnapshot Snapshot);

    public async Task ConfirmBomReleaseNotRequiredAsync(Guid projectId, IReadOnlyDictionary<Guid, string> tokens,
        bool confirmed, string? reason, string actor, UserRole role, CancellationToken cancellationToken)
    {
        await RequireAnyBomEditPermissionAsync(projectId, actor, role, cancellationToken);
        if (tokens.Count is 0 or > 500) throw new PdmRuleException("请选择1至500条BOM物料。");
        if (confirmed && reason?.Trim().Length > 500)
            throw new PdmRuleException("本次无需发布的原因最多500字。");
        var all = new List<BomItem>();
        foreach (var kind in new[] { BomKind.Standard, BomKind.NonStandard, BomKind.Electrical })
            all.AddRange(await repository.GetBomAsync(projectId, kind, cancellationToken));
        var selected = all.Where(item => tokens.ContainsKey(item.Id)).ToArray();
        if (selected.Length != tokens.Count || selected.Any(item => item.ReleaseReviewToken != tokens[item.Id]))
            throw new PdmConflictException("BOM或关联图档已产生新修改，请刷新后重新确认，不能沿用旧页面的判断。");
        await RequireBomEditPermissionAsync(projectId, actor, role, selected.Select(item => item.Kind), cancellationToken);
        await EnsureBomRowsAvailableAsync(projectId, selected, cancellationToken);
        if (selected.Any(item => item.IsManuallyExcluded || item.IsPendingRemoval || item.IsReleaseExcluded))
            throw new PdmRuleException("请先处理回收站、待移除或旧的不发布状态，再确认本次修改。");
        if (confirmed)
        {
            var versions = await repository.ListBomVersionsAsync(projectId, null, cancellationToken);
            foreach (var item in selected)
            {
                var baseline = versions.Where(version => version.Kind == item.Kind && version.State == BomVersionState.Released)
                    .OrderByDescending(version => version.VersionNumber).SelectMany(version => version.Items)
                    .FirstOrDefault(previous => previous.Id == item.Id && previous.SourceDocumentId == item.SourceDocumentId);
                if (baseline is null) throw new PdmRuleException($"物料{item.DrawingNumber}没有已发布基线，不能确认沿用原正式版。");
                if (baseline.Quantity != item.Quantity || baseline.DrawingNumber != item.DrawingNumber
                    || baseline.SourceConfiguration != item.SourceConfiguration || baseline.SourceInstancePath != item.SourceInstancePath)
                    throw new PdmRuleException($"物料{item.DrawingNumber}的料号、数量或装配引用已变化，请先处理BOM结构，不能通过无需发布确认忽略结构差异。");
            }
        }
        var now = timeProvider.GetUtcNow();
        await repository.SaveBomReleaseConfirmationsAsync(projectId, selected.ToDictionary(item => item.Id,
            item => confirmed ? new BomReleaseConfirmation(item.ReleaseReviewToken!, actor, now, reason?.Trim() ?? string.Empty) : null), cancellationToken);
        await AuditAsync(actor, confirmed ? "bom.release-confirmation.set" : "bom.release-confirmation.revoke", nameof(BomItem), projectId.ToString(),
            JsonSerializer.Serialize(new { Tokens = tokens, Reason = reason, Confirmed = confirmed }), cancellationToken);
    }

    public async Task<IReadOnlyList<BomItem>> SetBomReleaseExclusionAsync(
        Guid projectId,
        SetBomReleaseExclusionCommand command,
        string actor,
        UserRole role,
        CancellationToken cancellationToken)
    {
        await RequireAnyBomEditPermissionAsync(projectId, actor, role, cancellationToken);
        if (!await repository.HasProjectContentReadAccessAsync(projectId, actor, role, cancellationToken))
            throw new UnauthorizedAccessException("当前用户没有该项目的操作权限。");
        var itemIds = command.ItemIds.Distinct().ToHashSet();
        if (itemIds.Count == 0) throw new PdmRuleException("请至少选择一条BOM物料。");
        if (itemIds.Count > 500) throw new PdmRuleException("单次最多处理500条BOM物料。");
        var reason = command.Reason?.Trim();
        if (command.Excluded && string.IsNullOrWhiteSpace(reason)) throw new PdmRuleException("请填写不发布原因。");
        if (reason?.Length > 500) throw new PdmRuleException("不发布原因不能超过500个字符。");

        var standard = (await repository.GetBomAsync(projectId, BomKind.Standard, cancellationToken)).ToList();
        var nonStandard = (await repository.GetBomAsync(projectId, BomKind.NonStandard, cancellationToken)).ToList();
        var unclassified = (await repository.GetBomAsync(projectId, BomKind.Unclassified, cancellationToken)).ToArray();
        var electrical = (await repository.GetBomAsync(projectId, BomKind.Electrical, cancellationToken)).ToList();
        var virtualItems = (await repository.GetBomAsync(projectId, BomKind.Virtual, cancellationToken)).ToArray();
        var componentDrawingItems = (await repository.GetBomAsync(projectId, BomKind.ComponentDrawing, cancellationToken)).ToArray();
        var all = standard.Concat(nonStandard).Concat(electrical).ToArray();
        var selected = all.Where(item => itemIds.Contains(item.Id)).ToArray();
        if (selected.Length != itemIds.Count) throw new PdmNotFoundException("选中的BOM物料已变化，请刷新后重新选择。");
        await RequireBomEditPermissionAsync(projectId, actor, role, selected.Select(item => item.Kind), cancellationToken);
        if (selected.Any(item => item.IsManuallyExcluded)) throw new PdmRuleException("回收站物料不能设置发布状态，请先恢复物料。");
        if (command.Excluded && selected.Any(item => item.IsReleaseExcluded))
            throw new PdmRuleException("选中的物料中包含已设置为不发布的物料，请分开处理。");
        if (!command.Excluded && selected.Any(item => !item.IsReleaseExcluded))
            throw new PdmRuleException("选中的物料中包含正在参与发布的物料，请分开处理。");
        await EnsureBomRowsAvailableAsync(projectId, selected, cancellationToken);

        IReadOnlyList<BomItem> Apply(IEnumerable<BomItem> source) => source.Select(item => !itemIds.Contains(item.Id)
            ? item
            : item with
            {
                IsReleaseExcluded = command.Excluded,
                ReleaseExclusionReason = command.Excluded ? reason : null
            }).ToArray();

        var changedAt = timeProvider.GetUtcNow();
        var updatedStandard = Apply(standard);
        var updatedNonStandard = Apply(nonStandard);
        var updatedElectrical = Apply(electrical);
        var action = command.Excluded ? "bom.release-exclusion.set" : "bom.release-exclusion.restore";
        var label = command.Excluded ? "不发布" : "恢复发布";
        var detail = $"{label}{selected.Length}条；物料：{string.Join('、', selected.Select(item => item.DrawingNumber))}"
            + (command.Excluded ? $"；原因：{reason}" : string.Empty);
        var audit = new AuditEntry(Guid.NewGuid(), changedAt, actor, action, nameof(BomItem), projectId.ToString(), detail);
        await repository.ApplyBomBatchAsync(projectId, updatedStandard, updatedNonStandard, unclassified, updatedElectrical, virtualItems, componentDrawingItems, [], [audit], cancellationToken,
            affectedKinds: selected.Select(item => item.Kind).ToHashSet(), expectedRows: all);
        foreach (var changedKind in selected.Select(item => item.Kind).Distinct())
            await SyncBomDraftAsync(projectId, changedKind, actor, cancellationToken);
        return updatedStandard.Concat(updatedNonStandard).Concat(updatedElectrical).ToArray();
    }

    // Compare the snapshot actually displayed before touching the recycle bin. The repository
    // still verifies its own read inside the transaction to catch changes after this check.
    private static void VerifyRecycleEditBases(Guid projectId, BomItem[] all, BomItem[] selected,
        IReadOnlyDictionary<string, string>? editBases)
    {
        if (editBases is null) return; // Legacy requests and internal reconciliation commands.
        foreach (var kind in selected.Select(item => item.Kind).Distinct())
        {
            if (!editBases.TryGetValue(kind.ToString(), out var expected) || string.IsNullOrWhiteSpace(expected))
                throw new PdmConflictException("缺少当前BOM的工作版信息，请刷新后重新选择物料。");
            var rows = all.Where(item => item.Kind == kind).ToArray();
            if (expected != BomSummaryProjection.EditBase(projectId, kind, BomSummaryProjection.Fingerprint(rows)))
                throw new PdmConflictException("BOM 已被其他操作修改，本次操作未执行。请刷新后重新选择物料。");
        }
    }

    public Task<IReadOnlyList<BomItem>> BatchDeleteBomItemsAsync(Guid projectId, BatchDeleteBomItemsCommand command, string actor, UserRole role, CancellationToken cancellationToken) =>
        DeleteBomItemsAsync(projectId, command, actor, role, cancellationToken, null);

    private async Task<IReadOnlyList<BomItem>> DeleteBomItemsAsync(Guid projectId, BatchDeleteBomItemsCommand command,
        string actor, UserRole role, CancellationToken cancellationToken, ResolveBomItemCommand? singleRemoval)
    {
        await RequireAnyBomEditPermissionAsync(projectId, actor, role, cancellationToken);
        if (!await repository.HasProjectContentReadAccessAsync(projectId, actor, role, cancellationToken))
            throw new UnauthorizedAccessException("当前用户没有该项目的操作权限。");
        var itemIds = command.ItemIds.Distinct().ToHashSet();
        if (itemIds.Count == 0) throw new PdmRuleException("请至少选择一条BOM物料。");
        if (itemIds.Count > 500) throw new PdmRuleException("单次最多删除500条BOM物料。");
        var reason = command.Reason?.Trim() ?? "";
        if (reason.Length == 0 && singleRemoval is null) reason = "未填写删除原因";
        if (reason.Length > 500) throw new PdmRuleException("删除原因不能超过500个字符。");
        var standard = (await repository.GetBomAsync(projectId, BomKind.Standard, cancellationToken)).ToList();
        var nonStandard = (await repository.GetBomAsync(projectId, BomKind.NonStandard, cancellationToken)).ToList();
        var unclassified = (await repository.GetBomAsync(projectId, BomKind.Unclassified, cancellationToken)).ToList();
        var electrical = (await repository.GetBomAsync(projectId, BomKind.Electrical, cancellationToken)).ToList();
        var virtualItems = (await repository.GetBomAsync(projectId, BomKind.Virtual, cancellationToken)).ToArray();
        var componentDrawingItems = (await repository.GetBomAsync(projectId, BomKind.ComponentDrawing, cancellationToken)).ToArray();
        var all = standard.Concat(nonStandard).Concat(unclassified).Concat(electrical).ToArray();
        var selected = all.Where(item => itemIds.Contains(item.Id)).ToArray();
        if (selected.Length != itemIds.Count) throw new PdmNotFoundException("选中的BOM物料已变化，请刷新后重新选择。");
        await RequireBomEditPermissionAsync(projectId, actor, role, selected.Select(item => item.Kind), cancellationToken, "delete");
        VerifyRecycleEditBases(projectId, all, selected, command.EditBases);
        if (singleRemoval is not null)
        {
            // The legacy resolve endpoint also requires edit access. Never physically remove a working row here.
            var item = selected.Single();
            await RequireBomEditPermissionAsync(projectId, actor, role, new[] { item.Kind, singleRemoval.TargetKind ?? item.Kind }, cancellationToken);
            if (item.CopiedFromBomItemId.HasValue)
                throw new PdmRuleException("请使用BOM明细中的删除操作处理独立复制件。");
            if (reason.Length == 0) throw new PdmRuleException("请填写删除原因后重试。");
        }
        await EnsureBomRowsAvailableAsync(projectId, selected, cancellationToken);
        if (selected.Any(item => item.IsManuallyExcluded)) throw new PdmRuleException("选中的BOM物料已在回收站中，请刷新后重试。");

        var deletedAt = timeProvider.GetUtcNow();
        IReadOnlyList<BomItem> Apply(IEnumerable<BomItem> source)
        {
            return source.OrderBy(item => item.Sequence).Select(item => !itemIds.Contains(item.Id) ? item : item with
                {
                    IsManuallyExcluded = true,
                    IsPendingRemoval = false,
                    IsPendingClassification = false,
                    IsManualUnmatched = false,
                    IsManuallyRetained = false,
                    ReconciliationStatus = item.SourceDocumentId.HasValue ? ReconcileManuallyExcluded : ReconcileDeleted,
                    ReconciliationNote = $"已由{actor}移入回收站。原因：{reason}",
                    ReconciliationUpdatedBy = actor,
                    ReconciliationUpdatedAt = deletedAt,
                    DeletedAt = deletedAt,
                    DeletedBy = actor,
                    DeleteReason = reason
                })
                .OrderBy(item => item.IsManuallyExcluded).ThenBy(item => item.Sequence)
                .Select((item, index) => item with { Sequence = index + 1 }).ToArray();
        }

        var updatedStandard = Apply(standard);
        var updatedNonStandard = Apply(nonStandard);
        var updatedUnclassified = Apply(unclassified);
        var updatedElectrical = Apply(electrical);
        var sourceCount = selected.Count(item => item.SourceDocumentId.HasValue);
        var manualCount = selected.Length - sourceCount;
        var removedDetails = string.Join('、', selected.Select(item => item.DrawingNumber));
        var audit = new AuditEntry(Guid.NewGuid(), deletedAt, actor, "bom.batch-delete", nameof(BomItem), projectId.ToString(), $"移入回收站{itemIds.Count}条；有源{sourceCount}条；人工{manualCount}条；原因：{reason}；物料：{removedDetails}");
        await repository.ApplyBomBatchAsync(projectId, updatedStandard, updatedNonStandard, updatedUnclassified, updatedElectrical, virtualItems, componentDrawingItems, [], [audit], cancellationToken,
            explicitlyRemovedItems: itemIds, affectedKinds: selected.Select(item => item.Kind).ToHashSet(), expectedRows: all);
        foreach (var changedKind in selected.Select(item => item.Kind).Where(candidate => candidate is BomKind.Standard or BomKind.NonStandard or BomKind.Electrical).Distinct())
            await SyncBomDraftAsync(projectId, changedKind, actor, cancellationToken);
        if (singleRemoval is not null)
            return await repository.GetBomAsync(projectId, selected[0].Kind, cancellationToken);
        return updatedStandard.Concat(updatedNonStandard).Concat(updatedUnclassified).Concat(updatedElectrical).ToArray();
    }

    public async Task<IReadOnlyList<BomItem>> BatchRestoreBomItemsAsync(Guid projectId, BatchRestoreBomItemsCommand command, string actor, UserRole role, CancellationToken cancellationToken)
    {
        await RequireAnyBomEditPermissionAsync(projectId, actor, role, cancellationToken);
        if (!await repository.HasProjectContentReadAccessAsync(projectId, actor, role, cancellationToken))
            throw new UnauthorizedAccessException("当前用户没有该项目的操作权限。");
        var itemIds = command.ItemIds.Distinct().ToHashSet();
        if (itemIds.Count == 0) throw new PdmRuleException("请至少选择一条回收站物料。");
        if (itemIds.Count > 500) throw new PdmRuleException("单次最多恢复500条BOM物料。");
        var mode = command.Mode?.Trim() ?? "Original";
        if (mode is not ("Original" or "AsManual")) throw new PdmRuleException("恢复方式无效。");

        var standard = (await repository.GetBomAsync(projectId, BomKind.Standard, cancellationToken)).ToList();
        var nonStandard = (await repository.GetBomAsync(projectId, BomKind.NonStandard, cancellationToken)).ToList();
        var unclassified = (await repository.GetBomAsync(projectId, BomKind.Unclassified, cancellationToken)).ToList();
        var electrical = (await repository.GetBomAsync(projectId, BomKind.Electrical, cancellationToken)).ToList();
        var virtualItems = (await repository.GetBomAsync(projectId, BomKind.Virtual, cancellationToken)).ToArray();
        var componentDrawingItems = (await repository.GetBomAsync(projectId, BomKind.ComponentDrawing, cancellationToken)).ToArray();
        var all = standard.Concat(nonStandard).Concat(unclassified).Concat(electrical).ToArray();
        var selected = all.Where(item => itemIds.Contains(item.Id)).ToArray();
        if (selected.Length != itemIds.Count) throw new PdmNotFoundException("选中的回收站物料已变化，请刷新后重新选择。");
        await RequireBomEditPermissionAsync(projectId, actor, role, selected.Select(item => item.Kind), cancellationToken, "restore");
        VerifyRecycleEditBases(projectId, all, selected, command.EditBases);
        await EnsureBomRowsAvailableAsync(projectId, selected, cancellationToken);
        if (selected.Any(item => !item.IsManuallyExcluded)) throw new PdmRuleException("选中的物料不在回收站中，请刷新后重试。");
        if (mode == "AsManual" && selected.Any(item => item.CopiedFromBomItemId.HasValue))
            throw new PdmRuleException("独立复制件须按原记录恢复，不能转为人工物料。");
        if (mode == "AsManual" && selected.Any(item => !item.SourceDocumentId.HasValue))
            throw new PdmRuleException("“转人工恢复”只适用于有图档来源的物料。");

        if (mode == "Original")
        {
            foreach (var item in selected.Where(item => item.SourceDocumentId.HasValue))
                if (await repository.FindDocumentAsync(item.SourceDocumentId!.Value, cancellationToken) is null)
                    throw new PdmRuleException($"物料“{item.DrawingNumber}”的源图档已不存在，请改用“转人工恢复”。");
        }

        var active = all.Where(item => !item.IsManuallyExcluded && !itemIds.Contains(item.Id)).ToArray();
        var selectedSourceConflict = selected.Where(item => mode == "Original" && item.SourceDocumentId.HasValue)
            .GroupBy(BomSourceKey, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault(group => group.Count() > 1);
        if (selectedSourceConflict is not null)
            throw new PdmConflictException("选中的回收站物料之间存在相同装配实例，不能批量恢复。");
        foreach (var item in selected)
        {
            var sourceConflict = mode == "Original" && item.SourceDocumentId.HasValue && active.Any(candidate =>
                SameBomSource(item, candidate));
            if (sourceConflict)
                throw new PdmConflictException($"物料“{item.DrawingNumber}”的装配实例已在当前BOM中，不能恢复。");
        }

        var restoredAt = timeProvider.GetUtcNow();
        IReadOnlyList<BomItem> Apply(IEnumerable<BomItem> source) => source.Select(item => !itemIds.Contains(item.Id) ? item : item with
            {
                SourceDocumentId = mode == "AsManual" ? null : item.SourceDocumentId,
                SourceConfiguration = mode == "AsManual" ? null : item.SourceConfiguration,
                SourceInstancePath = mode == "AsManual" ? null : item.SourceInstancePath,
                Source = mode == "AsManual" ? "Manual" : item.Source,
                IsManuallyOverridden = mode == "AsManual" || item.IsManuallyOverridden,
                IsManuallyExcluded = false,
                IsPendingRemoval = false,
                IsPendingClassification = false,
                IsManualUnmatched = false,
                IsManuallyRetained = item.CopiedFromBomItemId.HasValue,
                ReconciliationStatus = ReconcileRestored,
                ReconciliationNote = mode == "AsManual" ? $"源图档关系已解除，由{actor}转为人工物料恢复。" : $"已由{actor}从回收站恢复。",
                ReconciliationUpdatedBy = actor,
                ReconciliationUpdatedAt = restoredAt,
                DeletedAt = null,
                DeletedBy = null,
                DeleteReason = null
            })
            .OrderBy(item => item.IsManuallyExcluded).ThenBy(item => item.Sequence)
            .Select((item, index) => item with { Sequence = index + 1 }).ToArray();

        var updatedStandard = Apply(standard);
        var updatedNonStandard = Apply(nonStandard);
        var updatedUnclassified = Apply(unclassified);
        var updatedElectrical = Apply(electrical);
        var audit = new AuditEntry(Guid.NewGuid(), restoredAt, actor, "bom.batch-restore", nameof(BomItem), projectId.ToString(), $"恢复{itemIds.Count}条；方式：{mode}；物料：{string.Join('、', selected.Select(item => item.DrawingNumber))}");
        await repository.ApplyBomBatchAsync(projectId, updatedStandard, updatedNonStandard, updatedUnclassified, updatedElectrical, virtualItems, componentDrawingItems, [], [audit], cancellationToken,
            affectedKinds: selected.Select(item => item.Kind).ToHashSet(), expectedRows: all);
        foreach (var changedKind in selected.Select(item => item.Kind).Where(candidate => candidate is BomKind.Standard or BomKind.NonStandard or BomKind.Electrical).Distinct())
            await SyncBomDraftAsync(projectId, changedKind, actor, cancellationToken);
        return updatedStandard.Concat(updatedNonStandard).Concat(updatedUnclassified).Concat(updatedElectrical).ToArray();
    }

    public async Task<IReadOnlyList<BomItem>> PermanentlyDeleteManualBomItemsAsync(Guid projectId, PermanentlyDeleteManualBomItemsCommand command, string actor, UserRole role, CancellationToken cancellationToken)
    {
        await RequireAnyBomEditPermissionAsync(projectId, actor, role, cancellationToken);
        if (!await repository.HasProjectContentReadAccessAsync(projectId, actor, role, cancellationToken))
            throw new UnauthorizedAccessException("当前用户没有该项目的操作权限。");
        var itemIds = command.ItemIds.Distinct().ToHashSet();
        if (itemIds.Count == 0) throw new PdmRuleException("请至少选择一条人工来源的回收站物料。");
        if (itemIds.Count > 500) throw new PdmRuleException("单次最多彻底删除500条BOM物料。");

        var standard = (await repository.GetBomAsync(projectId, BomKind.Standard, cancellationToken)).ToList();
        var nonStandard = (await repository.GetBomAsync(projectId, BomKind.NonStandard, cancellationToken)).ToList();
        var unclassified = (await repository.GetBomAsync(projectId, BomKind.Unclassified, cancellationToken)).ToList();
        var electrical = (await repository.GetBomAsync(projectId, BomKind.Electrical, cancellationToken)).ToList();
        var virtualItems = (await repository.GetBomAsync(projectId, BomKind.Virtual, cancellationToken)).ToArray();
        var componentDrawingItems = (await repository.GetBomAsync(projectId, BomKind.ComponentDrawing, cancellationToken)).ToArray();
        var all = standard.Concat(nonStandard).Concat(unclassified).Concat(electrical).ToArray();
        var selected = all.Where(item => itemIds.Contains(item.Id)).ToArray();
        if (selected.Length != itemIds.Count) throw new PdmNotFoundException("选中的回收站物料已变化，请刷新后重新选择。");
        await RequireBomEditPermissionAsync(projectId, actor, role, selected.Select(item => item.Kind), cancellationToken, "delete");
        VerifyRecycleEditBases(projectId, all, selected, command.EditBases);
        await EnsureBomRowsAvailableAsync(projectId, selected, cancellationToken);
        if (selected.Any(item => !item.IsManuallyExcluded)) throw new PdmRuleException("只能彻底删除已在回收站中的物料。");
        if (selected.Any(item => item.SourceDocumentId.HasValue)) throw new PdmRuleException("有图档来源的物料不能彻底删除，请恢复或保留在回收站中。");

        IReadOnlyList<BomItem> Remove(IEnumerable<BomItem> source) => source
            .Where(item => !itemIds.Contains(item.Id))
            .OrderBy(item => item.IsManuallyExcluded)
            .ThenBy(item => item.Sequence)
            .Select((item, index) => item with { Sequence = index + 1 })
            .ToArray();

        var updatedStandard = Remove(standard);
        var updatedNonStandard = Remove(nonStandard);
        var updatedUnclassified = Remove(unclassified);
        var updatedElectrical = Remove(electrical);
        var deletedAt = timeProvider.GetUtcNow();
        var audit = new AuditEntry(Guid.NewGuid(), deletedAt, actor, "bom.permanent-delete-manual", nameof(BomItem), projectId.ToString(), $"彻底删除人工来源BOM物料{selected.Length}条；物料：{string.Join('、', selected.Select(item => item.DrawingNumber))}");
        await repository.ApplyBomBatchAsync(projectId, updatedStandard, updatedNonStandard, updatedUnclassified, updatedElectrical, virtualItems, componentDrawingItems, [], [audit], cancellationToken,
            affectedKinds: selected.Select(item => item.Kind).ToHashSet(), expectedRows: all);
        foreach (var changedKind in selected.Select(item => item.Kind).Where(candidate => candidate is BomKind.Standard or BomKind.NonStandard or BomKind.Electrical).Distinct())
            await SyncBomDraftAsync(projectId, changedKind, actor, cancellationToken);
        return updatedStandard.Concat(updatedNonStandard).Concat(updatedUnclassified).Concat(updatedElectrical).ToArray();
    }

    public async Task<IReadOnlyList<CadPropertyWriteback>> ListCadPropertyWritebacksAsync(Guid projectId, bool activeOnly, string actor, UserRole role, CancellationToken cancellationToken)
    {
        if (!await repository.HasProjectContentReadAccessAsync(projectId, actor, role, cancellationToken))
            throw new UnauthorizedAccessException("当前用户没有该项目的读取权限。");
        var items = await repository.ListCadPropertyWritebacksAsync(projectId, cancellationToken);
        return activeOnly ? items.Where(item => item.Status is CadPropertyWritebackStatus.Pending or CadPropertyWritebackStatus.InProgress).ToArray() : items;
    }

    public async Task<IReadOnlyList<CadPropertyWritebackVersion>> ListCadPropertyWritebackVersionsAsync(Guid projectId, string actor, UserRole role, CancellationToken cancellationToken)
    {
        if (!await repository.HasProjectContentReadAccessAsync(projectId, actor, role, cancellationToken))
            throw new UnauthorizedAccessException("当前用户没有该项目的读取权限。");
        return await repository.ListCadPropertyWritebackVersionsAsync(projectId, cancellationToken);
    }

    public async Task<IReadOnlyList<DrawingReviewPackage>> ListDrawingReviewPackagesAsync(Guid projectId, string actor, UserRole role, CancellationToken cancellationToken)
    {
        if (!await repository.HasProjectContentReadAccessAsync(projectId, actor, role, cancellationToken))
            throw new UnauthorizedAccessException("当前用户没有该项目的读取权限。");
        return await repository.ListDrawingReviewPackagesAsync(projectId, cancellationToken);
    }

    public async Task<IReadOnlyList<DrawingReviewCandidate>> ListDrawingReviewCandidatesAsync(Guid projectId, string actor, UserRole role, CancellationToken cancellationToken)
    {
        if (!await repository.HasProjectContentReadAccessAsync(projectId, actor, role, cancellationToken))
            throw new UnauthorizedAccessException("当前用户没有该项目的读取权限。");
        return (await BuildDrawingReviewCandidatesAsync(projectId, cancellationToken))
            .Select(candidate => candidate.Candidate)
            .ToArray();
    }

    public async Task<IReadOnlyList<ApprovalTransferCandidate>> ListDrawingReviewersAsync(Guid projectId, string actor, UserRole role, CancellationToken cancellationToken)
    {
        await RequirePermissionAsync(actor, role, PermissionCodes.DrawingReviewSubmit, cancellationToken);
        if (!await repository.HasProjectContentReadAccessAsync(projectId, actor, role, cancellationToken))
            throw new UnauthorizedAccessException("当前用户没有该项目的读取权限。");

        var eligible = await ListDrawingReviewCandidateUsersAsync(projectId, actor, cancellationToken);
        return eligible
            .Select(user => new ApprovalTransferCandidate(user.Username, user.DisplayName))
            .OrderBy(item => item.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private async Task<IReadOnlyList<UserAccount>> ListDrawingReviewCandidateUsersAsync(Guid projectId, string actor, CancellationToken cancellationToken)
    {
        var project = await repository.FindProjectAsync(projectId, cancellationToken)
            ?? throw new PdmNotFoundException("项目不存在。");
        var candidates = new List<UserAccount>();
        foreach (var user in await repository.ListUsersAsync(cancellationToken))
        {
            if (!user.IsActive || string.Equals(user.Username, actor, StringComparison.OrdinalIgnoreCase)) continue;
            if (!await AuthorizationPolicy.CanAsync(repository, projectId, user.Username, PermissionCodes.DrawingReviewDecide, cancellationToken)) continue;
            if (!await repository.HasProjectContentReadAccessAsync(projectId, user.Username, user.Role, cancellationToken)) continue;
            candidates.Add(user);
        }

        return candidates;
    }

    private async Task<IReadOnlyList<string>> ListDrawingReviewPoolNotificationRecipientsAsync(Guid projectId, string actor, CancellationToken ct)
    {
        var project = await repository.FindProjectAsync(projectId, ct) ?? throw new PdmNotFoundException("项目不存在。");
        var result = new List<string>();
        foreach (var user in await ListDrawingReviewCandidateUsersAsync(projectId, actor, ct))
            if (await NotificationRecipientPolicy.HasBusinessPermissionAsync(repository, user, PermissionCodes.DrawingReviewDecide, ct)
                && await NotificationRecipientPolicy.InBusinessCompanyAsync(repository, user, project.OrganizationId, ct)) result.Add(user.Username);
        return result;
    }

    public Task<DrawingReviewPackage> CreateDrawingReviewPackageAsync(Guid projectId, string actor, UserRole role, CancellationToken cancellationToken) =>
        CreateDrawingReviewPackageAsync(projectId, null, null, actor, role, cancellationToken);

    public Task<DrawingReviewPackage> CreateDrawingReviewPackageAsync(Guid projectId, IReadOnlyCollection<Guid>? modelDocumentIds, string actor, UserRole role, CancellationToken cancellationToken) =>
        CreateDrawingReviewPackageAsync(projectId, modelDocumentIds, null, actor, role, cancellationToken);

    public async Task<DrawingReviewPackage> CreateDrawingReviewPackageAsync(Guid projectId, IReadOnlyCollection<Guid>? modelDocumentIds, IReadOnlyCollection<string>? assignedReviewers, string actor, UserRole role, CancellationToken cancellationToken)
    {
        await RequirePermissionAsync(actor, role, PermissionCodes.DrawingReviewSubmit, cancellationToken);
        if (!await repository.HasProjectContentReadAccessAsync(projectId, actor, role, cancellationToken))
            throw new UnauthorizedAccessException("当前用户没有该项目的操作权限。");
        var project = await repository.FindProjectAsync(projectId, cancellationToken)
            ?? throw new PdmNotFoundException("项目不存在。");
        var candidates = await BuildDrawingReviewCandidatesAsync(projectId, cancellationToken);
        DrawingReviewCandidateBuild[] selected;
        if (modelDocumentIds is null)
        {
            selected = candidates.Where(candidate => candidate.Candidate.State == DrawingReviewCandidateState.Ready).ToArray();
        }
        else
        {
            var requested = modelDocumentIds.Distinct().ToArray();
            if (requested.Length == 0) throw new PdmRuleException("请至少选择一张2D工程图进行审核。");
            // Older clients select a model. A drawing id selects only that sheet file.
            var requestedIds = requested.ToHashSet();
            selected = candidates.Where(c => c.Candidate.DrawingDocumentId is Guid drawingId && requestedIds.Contains(drawingId)
                || c.Candidate.ModelDocumentId is Guid modelId && requestedIds.Contains(modelId)).ToArray();
            if (requestedIds.Except(selected.SelectMany(c => new[] { c.Candidate.ModelDocumentId, c.Candidate.DrawingDocumentId })
                .OfType<Guid>()).Any()) throw new PdmRuleException("所选图档不在当前项目的可审核范围内，请刷新后重试。");
            var unavailable = selected.Where(candidate => !candidate.Candidate.Selectable).Select(candidate =>
                $"{candidate.Candidate.DrawingNumber}：{candidate.Candidate.Reason ?? "当前不可发起"}").ToArray();
            if (unavailable.Length > 0)
                throw new PdmRuleException($"以下图档不能进入图纸审核：{string.Join("；", unavailable.Take(12))}{(unavailable.Length > 12 ? $"；另有{unavailable.Length - 12}项" : string.Empty)}。");
        }
        if (selected.Length == 0)
        {
            if (candidates.Count > 0 && candidates.All(candidate => candidate.Candidate.State == DrawingReviewCandidateState.InReview))
                throw new PdmConflictException("当前项目图档均已在审核中，请勿重复发起。");
            throw new PdmRuleException("当前项目没有可发起审核的非标件2D工程图。");
        }

        var reviewers = new List<UserAccount>();
        foreach (var username in (assignedReviewers ?? [])
                     .Where(item => !string.IsNullOrWhiteSpace(item))
                     .Select(item => item.Trim())
                     .Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var reviewer = await repository.FindUserAsync(username, cancellationToken)
                ?? throw new PdmRuleException($"指定审核人 {username} 不存在。");
            if (!reviewer.IsActive) throw new PdmRuleException($"指定审核人 {reviewer.DisplayName} 已停用。");
            if (string.Equals(reviewer.Username, actor, StringComparison.OrdinalIgnoreCase))
                throw new PdmRuleException("发起人不能同时作为指定审核人。");
            if (!await AuthorizationPolicy.CanAsync(repository, projectId, reviewer.Username, PermissionCodes.DrawingReviewDecide, cancellationToken))
                throw new PdmRuleException($"指定审核人 {reviewer.DisplayName} 没有此项目的2D图纸审核权限，请在权限中心配置。");
            if (selected.Any(candidate => string.Equals(candidate.DrawingVersion?.CreatedBy, reviewer.Username, StringComparison.OrdinalIgnoreCase)))
                throw new PdmRuleException($"指定审核人 {reviewer.DisplayName} 不能审核自己生成的图档版本，请选择其他人员。");
            reviewers.Add(reviewer);
        }

        var directory = await repository.GetOrganizationDirectoryAsync(cancellationToken);
        var primaryUnitId = directory.Memberships.FirstOrDefault(item => item.IsPrimary
            && string.Equals(item.Username, actor, StringComparison.OrdinalIgnoreCase))?.UnitId;
        var supervisorUsername = primaryUnitId.HasValue
            ? directory.Managers.FirstOrDefault(item => item.UnitId == primaryUnitId.Value)?.PrimaryManager
            : null;
        if (string.IsNullOrWhiteSpace(supervisorUsername))
            throw new PdmRuleException("发起人的主部门尚未配置机械主管（主负责人），不能发起两级图纸审核。");
        var supervisor = await repository.FindUserAsync(supervisorUsername, cancellationToken)
            ?? throw new PdmRuleException("已配置的机械主管账号不存在。");
        if (!supervisor.IsActive) throw new PdmRuleException("已配置的机械主管账号已停用。");
        if (reviewers.Any(reviewer => string.Equals(supervisor.Username, reviewer.Username, StringComparison.OrdinalIgnoreCase)))
            throw new PdmRuleException("指定审核人与机械主管必须是不同人员。");
        if (!await AuthorizationPolicy.CanAsync(repository, projectId, supervisor.Username, PermissionCodes.DrawingReviewDecide, cancellationToken))
            throw new PdmRuleException("机械主管没有此项目的2D图纸批准权限，请在权限中心配置。");

        var packageId = Guid.NewGuid();
        var items = selected.Select(candidate => new DrawingReviewItem
        {
            Id = Guid.NewGuid(),
            PackageId = packageId,
            BomItemId = candidate.ReviewSourceId,
            DrawingNumber = candidate.Candidate.DrawingNumber,
            Name = candidate.Candidate.Name,
            Configuration = candidate.Candidate.Configuration,
            ModelDocumentId = candidate.Candidate.ModelDocumentId!.Value,
            ModelVersionId = candidate.ModelVersion!.Id,
            ModelRevision = candidate.ModelVersion.Revision.Display,
            ModelSha256 = candidate.ModelVersion.Sha256,
            ModelCreatedBy = candidate.ModelVersion.CreatedBy,
            ModelState = DrawingReviewTargetState.NotRequired,
            DrawingDocumentId = candidate.Candidate.DrawingDocumentId,
            DrawingVersionId = candidate.DrawingVersion?.Id,
            DrawingRevision = candidate.DrawingVersion?.Revision.Display,
            DrawingSha256 = candidate.DrawingVersion?.Sha256,
            DrawingCreatedBy = candidate.DrawingVersion?.CreatedBy,
            DrawingState = DrawingReviewTargetState.Pending
        }).ToArray();
        var now = timeProvider.GetUtcNow();
        var package = new DrawingReviewPackage
        {
            Id = packageId,
            ProjectId = projectId,
            Number = $"DR-{ProjectNumberPolicy.BusinessCode(project)}-{now:yyyyMMdd}-{packageId.ToString("N")[..8].ToUpperInvariant()}",
            State = DrawingReviewPackageState.InReview,
            CreatedBy = actor,
            CreatedAt = now,
            AssignedReviewers = reviewers.Select(reviewer => reviewer.Username).ToArray(),
            AssignedReviewerNames = reviewers.Select(reviewer => reviewer.DisplayName).ToArray(),
            Supervisor = supervisor.Username,
            SupervisorName = supervisor.DisplayName,
            Items = items
        };
        package = await repository.CreateDrawingReviewPackageAsync(package, cancellationToken);
        var drawingCount = package.Items.Select(item => item.DrawingDocumentId).Distinct().Count();
        await AuditAsync(actor, "drawing-review.create", nameof(DrawingReviewPackage), package.Id.ToString(),
            $"{package.Number}；选择2D工程图 {drawingCount}张；{(reviewers.Count == 0 ? "未指定审核人，由具备审图权限的人员并行处理" : $"指定审核人 {string.Join("、", reviewers.Select(reviewer => reviewer.DisplayName))}")}；机械主管 {supervisor.DisplayName}", cancellationToken);
        var reviewerRecipients = reviewers.Count > 0
            ? reviewers.Select(reviewer => reviewer.Username)
            : await ListDrawingReviewPoolNotificationRecipientsAsync(projectId, actor, cancellationToken);
        await CreateDrawingReviewNotificationsAsync(projectId, $"drawing-review:{package.Id:N}:reviewer", "DrawingReviewAssigned", "待审图纸",
            project => $"{project.Code} · {package.Number} 有 {drawingCount} 张2D工程图待审核，发起人 {actor}",
            reviewerRecipients, cancellationToken);
        return package;
    }

    public async Task<DrawingReviewPackage> WithdrawDrawingReviewPackageAsync(Guid packageId, string reason, string actor, UserRole role, CancellationToken cancellationToken)
    {
        await RequirePermissionAsync(actor, role, PermissionCodes.DrawingReviewSubmit, cancellationToken);
        var package = await repository.FindDrawingReviewPackageAsync(packageId, cancellationToken)
            ?? throw new PdmNotFoundException("图纸审核单不存在。");
        if (!await repository.HasProjectContentReadAccessAsync(package.ProjectId, actor, role, cancellationToken))
            throw new UnauthorizedAccessException("当前用户没有该项目的操作权限。");
        var project = await repository.FindProjectAsync(package.ProjectId, cancellationToken)
            ?? throw new PdmNotFoundException("项目不存在。");
        var canWithdraw = await AuthorizationPolicy.CanAsync(repository, package.ProjectId, actor, AuthorizationActions.ReviewManage, cancellationToken)
            || string.Equals(package.CreatedBy, actor, StringComparison.OrdinalIgnoreCase);
        if (!canWithdraw) throw new UnauthorizedAccessException("只有审核发起人或获准管理审核任务的人员可以撤销图纸审核。");
        reason = RequiredComment(reason, "撤销原因");
        var withdrawn = await repository.WithdrawDrawingReviewPackageAsync(packageId, actor, timeProvider.GetUtcNow(), reason, cancellationToken);
        await AuditAsync(actor, "drawing-review.withdraw", nameof(DrawingReviewPackage), packageId.ToString(), $"{withdrawn.Number}；{reason}", cancellationToken);
        return withdrawn;
    }

    /// <summary>放弃写入审核标记：审核结论保留，直接完成审核并释放图档编辑锁（属性回写长期未完成的兜底出口）。</summary>
    public async Task<DrawingReviewPackage> AbandonDrawingReviewWritebacksAsync(Guid packageId, string reason, string actor, UserRole role, CancellationToken cancellationToken)
    {
        await RequirePermissionAsync(actor, role, PermissionCodes.DrawingReviewSubmit, cancellationToken);
        var package = await repository.FindDrawingReviewPackageAsync(packageId, cancellationToken)
            ?? throw new PdmNotFoundException("图纸审核单不存在。");
        if (!await repository.HasProjectContentReadAccessAsync(package.ProjectId, actor, role, cancellationToken))
            throw new UnauthorizedAccessException("当前用户没有该项目的操作权限。");
        var project = await repository.FindProjectAsync(package.ProjectId, cancellationToken)
            ?? throw new PdmNotFoundException("项目不存在。");
        var canManage = await AuthorizationPolicy.CanAsync(repository, package.ProjectId, actor, AuthorizationActions.ReviewManage, cancellationToken)
            || string.Equals(package.CreatedBy, actor, StringComparison.OrdinalIgnoreCase);
        if (!canManage) throw new UnauthorizedAccessException("只有审核发起人或获准管理审核任务的人员可以放弃写入审核标记。");
        reason = RequiredComment(reason, "放弃写入原因");
        var completed = await repository.AbandonDrawingReviewWritebacksAsync(packageId, actor, reason, timeProvider.GetUtcNow(), cancellationToken);
        await AuditAsync(actor, "drawing-review.writeback.abandon", nameof(DrawingReviewPackage), packageId.ToString(), $"{completed.Number}；{reason}", cancellationToken);
        await CreateDrawingReviewNotificationsAsync(completed.ProjectId, $"drawing-review:{completed.Id:N}:writeback:abandoned", "DrawingReviewWritebackAbandoned", "图纸审核已完成（未写入审核标记）",
            value => $"{value.Code} · {completed.Number} 已放弃写入审核标记并完成审核，图档编辑锁已释放：{reason}", [completed.CreatedBy], cancellationToken);
        return completed;
    }

    /// <summary>后台兜底：审核标记属性回写长期未完成时自动放弃回写并完成审核，避免图档被无限期锁住无法编辑。</summary>
    public async Task<int> CompleteTimedOutDrawingReviewWritebacksAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        var packageIds = await repository.ListTimedOutDrawingReviewWritebackPackageIdsAsync(timeProvider.GetUtcNow().Subtract(timeout), cancellationToken);
        var completed = 0;
        foreach (var packageId in packageIds)
        {
            var reason = $"超过{timeout.TotalHours:0}小时未完成审核标记属性回写，系统自动完成审核。";
            try
            {
                var package = await repository.AbandonDrawingReviewWritebacksAsync(packageId, "system", reason, timeProvider.GetUtcNow(), cancellationToken);
                await AuditAsync("system", "drawing-review.writeback.timeout", nameof(DrawingReviewPackage), packageId.ToString(), $"{package.Number}；{reason}", cancellationToken);
                await CreateDrawingReviewNotificationsAsync(package.ProjectId, $"drawing-review:{package.Id:N}:writeback:timeout", "DrawingReviewWritebackTimedOut", "图纸审核已完成（审核标记未写入）",
                    value => $"{value.Code} · {package.Number} 长时间未完成审核标记属性回写，系统已自动完成审核并释放图档编辑锁：{reason}", [package.CreatedBy], cancellationToken);
                completed += 1;
            }
            catch (PdmConflictException)
            {
                // 状态已被其他操作推进，跳过即可。
            }
        }
        return completed;
    }

    public async Task<int> CompleteReleasedDrawingReviewWritebacksAsync(CancellationToken cancellationToken)
    {
        var ids = await repository.ListTimedOutDrawingReviewWritebackPackageIdsAsync(timeProvider.GetUtcNow(), cancellationToken);
        var completed = 0;
        foreach (var id in ids)
        {
            var review = await repository.FindDrawingReviewPackageAsync(id, cancellationToken);
            if (review?.State != DrawingReviewPackageState.WritingProperties) continue;
            var writebacks = await repository.ListCadPropertyWritebacksAsync(review.ProjectId, cancellationToken);
            if (writebacks.Any(task => task.Status == CadPropertyWritebackStatus.InProgress
                && review.Items.Any(item => item.DrawingWritebackId == task.Id))) continue;
            var allReleased = review.Items.Count > 0;
            foreach (var item in review.Items)
            {
                if (item.DrawingDocumentId is not Guid drawingId) { allReleased = false; break; }
                var versions = await repository.ListDocumentVersionsAsync(drawingId, cancellationToken);
                var formal = versions.FirstOrDefault(version => version.ReleasePackageId.HasValue
                    && version.SourceVersionId == item.EffectiveDrawingVersionId);
                var release = formal?.ReleasePackageId is Guid releaseId
                    ? await repository.FindReleasePackageAsync(releaseId, cancellationToken) : null;
                if (release?.State != ReleasePackageState.Published) { allReleased = false; break; }
            }
            if (!allReleased) continue;
            try
            {
                const string reason = "审核版本已生成正式发布版本，终止旧工作版本的待回写任务；原审核记录及发布文件保留。";
                await repository.AbandonDrawingReviewWritebacksAsync(id, "system", reason, timeProvider.GetUtcNow(), cancellationToken);
                await AuditAsync("system", "drawing-review.writeback.superseded-by-release", nameof(DrawingReviewPackage), id.ToString(), reason, cancellationToken);
                completed++;
            }
            catch (PdmConflictException) { /* Another worker already completed this package. */ }
        }
        return completed;
    }

    private async Task<IReadOnlyList<DrawingReviewCandidateBuild>> BuildDrawingReviewCandidatesAsync(Guid projectId, CancellationToken cancellationToken)
    {
        var packages = await repository.ListDrawingReviewPackagesAsync(projectId, cancellationToken);
        var activePackages = packages.Where(package => package.State is DrawingReviewPackageState.InReview or DrawingReviewPackageState.PendingSupervisorApproval).ToArray();
        var activeDocumentIds = activePackages.SelectMany(package => package.Items)
            .Where(item => item.DrawingDocumentId.HasValue)
            .Select(item => item.DrawingDocumentId!.Value)
            .ToHashSet();
        var approvedPackages = packages.Where(package => IsDrawingReviewApproved(package.State)).ToArray();

        var effectiveBomItems = (await repository.GetBomAsync(projectId, BomKind.NonStandard, cancellationToken))
            .Where(item => !item.IsManuallyExcluded && !item.IsPendingRemoval && !item.DeletedAt.HasValue)
            .ToArray();
        var sources = effectiveBomItems
            .Where(item => item.SourceDocumentId.HasValue)
            .GroupBy(item => item.SourceDocumentId!.Value)
            .Select(group =>
            {
                var preferred = group.OrderBy(item => item.Sequence).First();
                return new DrawingReviewCandidateSource(preferred.Id, preferred.DrawingNumber, preferred.Name, preferred.SourceConfiguration,
                    preferred.SourceDocumentId!.Value, [BomKind.NonStandard]);
            })
            .ToList();

        var result = effectiveBomItems
            .Where(item => item.Kind == BomKind.NonStandard && !item.SourceDocumentId.HasValue
                && !HistoricalDetailService.IsUnpublishedRecord(item))
            .Select(item => new DrawingReviewCandidateBuild(item.Id, new DrawingReviewCandidate
            {
                CandidateId = item.Id,
                BomItemId = item.Id,
                ModelDocumentId = null,
                DrawingNumber = item.DrawingNumber,
                Name = item.Name,
                Configuration = item.SourceConfiguration,
                BomKinds = [BomKind.NonStandard],
                ModelRevision = "—",
                State = DrawingReviewCandidateState.Unavailable,
                Reason = "非标BOM没有来源模型，无法定位2D工程图"
            }, null, null))
            .ToList();

        var documents = await repository.ListDocumentsAsync(projectId, cancellationToken);
        var documentById = documents.ToDictionary(document => document.Id);
        var drawingPairs = await DrawingModelPairing.ReadAsync(repository, projectId, cancellationToken);
        var referenceOnlyModels = DrawingModelPairing.ReferenceOnlyModelIds(drawingPairs);
        var relations = drawingPairs.Where(pair => pair.ModelDocumentId.HasValue)
            .Select(pair => new DocumentModelDrawingRelation(pair.ModelDocumentId!.Value, pair.DrawingDocumentId)).ToArray();
        var publishedDrawings = (await repository.ListReleasePackagesAsync(projectId, cancellationToken))
            .Where(p => p.State == ReleasePackageState.Published && IsDrawingBomRelease(p.Scope))
            .OrderByDescending(p => p.PublishedAt)
            .SelectMany(p => (p.VersionBindings ?? []).Where(b => b.Publish && b.DrawingModelDocumentId.HasValue)
                .GroupBy(b => b.DrawingModelDocumentId!.Value))
            .DistinctBy(g => g.Key).ToDictionary(g => g.Key, g => g.Select(b => b.DocumentId).ToHashSet());
        foreach (var source in sources.OrderBy(source => source.DrawingNumber, StringComparer.OrdinalIgnoreCase))
        {
            if (!documentById.TryGetValue(source.ModelDocumentId, out var model)
                || model.Kind is not (DocumentKind.Part or DocumentKind.Assembly))
            {
                result.Add(new DrawingReviewCandidateBuild(source.ReviewSourceId, new DrawingReviewCandidate
                {
                    CandidateId = source.ReviewSourceId,
                    BomItemId = source.BomKinds.Count > 0 ? source.ReviewSourceId : null,
                    ModelDocumentId = source.ModelDocumentId,
                    DrawingNumber = source.DrawingNumber,
                    Name = source.Name,
                    Configuration = source.Configuration,
                    BomKinds = source.BomKinds,
                    ModelRevision = "—",
                    State = DrawingReviewCandidateState.Unavailable,
                    Reason = "来源3D图档不存在或类型无效"
                }, null, null));
                continue;
            }
            var relatedDrawingIds = relations.Where(relation => relation.ModelDocumentId == model.Id)
                .Select(relation => relation.DrawingDocumentId)
                .Distinct()
                .ToArray();
            var relatedDrawings = relatedDrawingIds
                .Where(id => documentById.TryGetValue(id, out var related) && related.Kind == DocumentKind.Drawing)
                .Select(id => documentById[id])
                .ToArray();
            var modelVersions = (await repository.ListDocumentVersionsAsync(model.Id, cancellationToken)).OrderByDescending(version => version.CreatedAt).ToArray();
            var setChanged = publishedDrawings.TryGetValue(model.Id, out var publishedIds)
                && !publishedIds.SetEquals(relatedDrawingIds);
            foreach (var drawing in relatedDrawings.DefaultIfEmpty())
            {
                var drawingVersions = drawing is null
                    ? []
                    : (await repository.ListDocumentVersionsAsync(drawing.Id, cancellationToken)).OrderByDescending(version => version.CreatedAt).ToArray();
                var modelVersion = modelVersions.FirstOrDefault();
                var drawingVersion = drawingVersions.FirstOrDefault();
                var state = DrawingReviewCandidateState.Ready;
                string? reason = null;
                if (drawing is null)
                {
                    state = DrawingReviewCandidateState.Unavailable;
                    reason = drawingPairs.FirstOrDefault(pair => pair.Issue is not null && pair.ReferencedModelIds.Contains(model.Id))?.Issue
                        ?? (referenceOnlyModels.Contains(model.Id) ? "仅为装配图引用模型，不独立审核或发布；独立发布需有对应工程图。" : "非标BOM缺少关联2D工程图");
                }
                else if (drawing is not null && activeDocumentIds.Contains(drawing.Id))
                {
                    state = DrawingReviewCandidateState.InReview;
                    reason = "已在其他审核单中";
                }
                else if (drawing is not null && !string.IsNullOrWhiteSpace(drawing.CheckedOutBy))
                {
                    state = DrawingReviewCandidateState.Unavailable;
                    reason = "图档仍处于签出编辑状态";
                }
                else if (modelVersion is null || drawing is not null && drawingVersion is null)
                {
                    state = DrawingReviewCandidateState.Unavailable;
                    reason = "图档尚无已存档版本";
                }
                else if (approvedPackages.Any(package => package.Items.Any(item => item.ModelDocumentId == model.Id
                             && item.DrawingDocumentId == drawing!.Id
                             && IsDrawingReviewed(item.DrawingState)
                             && item.EffectiveDrawingVersionId.HasValue
                             && MatchesReviewedVersion(drawingVersion!, item.EffectiveDrawingVersionId.Value, drawingVersions)
                             && MatchesReviewedVersion(modelVersion!, item.EffectiveModelVersionId, modelVersions))))
                {
                    state = DrawingReviewCandidateState.ApprovedCurrent;
                    reason = "当前版本已审核，可选择重新审核";
                }
                result.Add(new DrawingReviewCandidateBuild(source.ReviewSourceId, new DrawingReviewCandidate
                {
                    CandidateId = relatedDrawings.Length > 1 ? drawing!.Id : source.ReviewSourceId,
                    BomItemId = source.BomKinds.Count > 0 ? source.ReviewSourceId : null,
                    ModelDocumentId = model.Id,
                    DrawingDocumentId = drawing?.Id,
                    DrawingVersionId = drawingVersion?.Id,
                    DrawingReleasedFromVersionId = drawingVersion?.Status == DocumentVersionStatus.Released ? drawingVersion.SourceVersionId : null,
                    DrawingReleasedPackageId = drawingVersion?.Status == DocumentVersionStatus.Released ? drawingVersion.ReleasePackageId : null,
                    IsReferenceOnly = referenceOnlyModels.Contains(model.Id),
                    DrawingNumber = drawing?.DrawingNumber ?? model.DrawingNumber,
                    Name = source.Name,
                    Configuration = source.Configuration,
                    BomKinds = source.BomKinds,
                    ModelRevision = modelVersion?.Revision.Display ?? "—",
                    DrawingRevision = drawingVersion?.Revision.Display,
                    CurrentDrawingApproved = state == DrawingReviewCandidateState.ApprovedCurrent
                        || state == DrawingReviewCandidateState.Ready && drawingVersion is not null && approvedPackages.Any(review => review.Items.Any(item =>
                            item.ModelDocumentId == model.Id && item.DrawingDocumentId == drawing!.Id && IsDrawingReviewed(item.DrawingState)
                            && item.EffectiveDrawingVersionId is Guid reviewed && MatchesReviewedVersion(drawingVersion, reviewed, drawingVersions)
                            && !review.Markups.Any(mark => mark.ItemId == item.Id && mark.Target == DrawingReviewTarget.Drawing2D
                                && mark.Severity == DrawingReviewMarkupSeverity.Blocking && mark.State == DrawingReviewMarkupState.Open))),
                    HasUnreleasedDrawingChanges = setChanged || drawingVersion is { Status: DocumentVersionStatus.Work }
                        && drawingVersions.Any(version => version.Status == DocumentVersionStatus.Released),
                    State = state,
                    Reason = reason
                }, modelVersion, drawingVersion));
            }
        }
        return result.OrderBy(candidate => candidate.Candidate.DrawingNumber, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private sealed record DrawingReviewCandidateSource(Guid ReviewSourceId, string DrawingNumber, string Name, string? Configuration,
        Guid ModelDocumentId, IReadOnlyList<BomKind> BomKinds);

    private sealed record DrawingReviewCandidateBuild(Guid ReviewSourceId, DrawingReviewCandidate Candidate,
        DocumentVersion? ModelVersion, DocumentVersion? DrawingVersion);

    public async Task<DrawingReviewPackage> AddDrawingReviewMarkupAsync(Guid packageId, AddDrawingReviewMarkupCommand command, string actor, UserRole role, CancellationToken cancellationToken)
    {
        await RequirePermissionAsync(actor, role, PermissionCodes.DrawingReviewAnnotate, cancellationToken);
        var package = await repository.FindDrawingReviewPackageAsync(packageId, cancellationToken)
            ?? throw new PdmNotFoundException("图纸审核单不存在。");
        if (!await repository.HasProjectContentReadAccessAsync(package.ProjectId, actor, role, cancellationToken))
            throw new UnauthorizedAccessException("当前用户没有该项目的操作权限。");
        if (package.State != DrawingReviewPackageState.InReview)
            throw new PdmConflictException("当前图纸审核单不允许继续添加批注。");
        var item = package.Items.SingleOrDefault(item => item.Id == command.ItemId);
        if (item is null)
            throw new PdmNotFoundException("图纸审核项不存在。");
        if (command.Target != DrawingReviewTarget.Drawing2D)
            throw new PdmRuleException("当前流程仅允许在2D工程图上添加批注。");
        if (!item.RequiresDrawingReview)
            throw new PdmRuleException("该非标件没有关联的2D工程图。");
        var text = RequiredComment(command.Text, "批注内容");
        if (text.Length > 2000) throw new PdmRuleException("批注内容不能超过2000个字符。");
        if (command.NormalizedX is < 0 or > 1 || command.NormalizedY is < 0 or > 1)
            throw new PdmRuleException("批注坐标必须位于图纸可视区域内。");
        var markup = new DrawingReviewMarkup
        {
            Id = Guid.NewGuid(),
            PackageId = packageId,
            ItemId = command.ItemId,
            Target = command.Target,
            ViewName = string.IsNullOrWhiteSpace(command.ViewName) ? null : command.ViewName.Trim(),
            NormalizedX = command.NormalizedX,
            NormalizedY = command.NormalizedY,
            Text = text,
            Severity = command.Severity,
            State = DrawingReviewMarkupState.Open,
            CreatedBy = actor,
            CreatedAt = timeProvider.GetUtcNow()
        };
        var updated = await repository.AddDrawingReviewMarkupAsync(markup, cancellationToken);
        await AuditAsync(actor, "drawing-review.markup.add", nameof(DrawingReviewMarkup), markup.Id.ToString(), $"{command.Target}；{command.Severity}；{text}", cancellationToken);
        return updated;
    }

    public async Task<DrawingReviewPackage> ResolveDrawingReviewMarkupAsync(Guid packageId, Guid markupId, string actor, UserRole role, CancellationToken cancellationToken)
    {
        await RequirePermissionAsync(actor, role, PermissionCodes.DrawingReviewAnnotate, cancellationToken);
        var package = await repository.FindDrawingReviewPackageAsync(packageId, cancellationToken)
            ?? throw new PdmNotFoundException("图纸审核单不存在。");
        if (!await repository.HasProjectContentReadAccessAsync(package.ProjectId, actor, role, cancellationToken))
            throw new UnauthorizedAccessException("当前用户没有该项目的操作权限。");
        if (!package.Markups.Any(markup => markup.Id == markupId)) throw new PdmNotFoundException("图纸批注不存在。");
        var updated = await repository.ResolveDrawingReviewMarkupAsync(markupId, actor, timeProvider.GetUtcNow(), cancellationToken);
        await AuditAsync(actor, "drawing-review.markup.resolve", nameof(DrawingReviewMarkup), markupId.ToString(), package.Number, cancellationToken);
        return updated;
    }

    public async Task<DrawingReviewPackage> DecideDrawingReviewTargetAsync(Guid packageId, Guid itemId, DecideDrawingReviewTargetCommand command, string actor, UserRole role, CancellationToken cancellationToken)
    {
        var package = await repository.FindDrawingReviewPackageAsync(packageId, cancellationToken)
            ?? throw new PdmNotFoundException("图纸审核单不存在。");
        if (!await repository.HasProjectContentReadAccessAsync(package.ProjectId, actor, role, cancellationToken))
            throw new UnauthorizedAccessException("当前用户没有该项目的操作权限。");
        if (!await AuthorizationPolicy.CanAsync(repository, package.ProjectId, actor, PermissionCodes.DrawingReviewDecide, cancellationToken))
            throw new UnauthorizedAccessException("当前账号没有此项目的2D图纸审核权限，请在权限中心配置。");
        var item = package.Items.SingleOrDefault(candidate => candidate.Id == itemId)
            ?? throw new PdmNotFoundException("图纸审核项不存在。");
        if (command.Target != DrawingReviewTarget.Drawing2D)
            throw new PdmRuleException("当前流程仅审核2D工程图。");
        if (!item.RequiresDrawingReview)
            throw new PdmRuleException("该非标件没有关联的2D工程图。");
        if (command.Decision == DrawingReviewDecision.Revoke)
            return await RevokeDrawingReviewTargetAsync(package, item, actor, command, cancellationToken);
        // 机械主管节点也可以按图退回：只退回当前这一张，其余已通过的图纸保持通过，
        // 审核单退回审图节点，改完重新提交后再走一遍审图。
        var supervisorNode = package.State == DrawingReviewPackageState.PendingSupervisorApproval;
        if (!supervisorNode && package.State != DrawingReviewPackageState.InReview)
            throw new PdmConflictException("当前图纸审核单不允许继续审核。");
        var targetState = item.DrawingState;
        if (supervisorNode)
        {
            if (command.Decision != DrawingReviewDecision.RequestChanges)
                throw new PdmRuleException("机械主管节点请用“批准”整单批准；如需退回单张图纸，请先选中该图纸再点“退回”。");
            if (targetState is not (DrawingReviewTargetState.Approved or DrawingReviewTargetState.Marked or DrawingReviewTargetState.Pending))
                throw new PdmConflictException("该2D工程图当前状态不允许退回，请刷新后重试。");
        }
        else if (targetState != DrawingReviewTargetState.Pending)
            throw new PdmConflictException("该2D工程图已经完成审核，请刷新后重试。");
        var developerSelfReviewAllowed = await AuthorizationPolicy.CanAsync(repository, package.ProjectId, actor, AuthorizationActions.SelfReview, cancellationToken);
        if (supervisorNode)
        {
            if (!string.Equals(package.Supervisor, actor, StringComparison.OrdinalIgnoreCase) && !await AuthorizationPolicy.CanAsync(repository, package.ProjectId, actor, "drawing-review.task.override", cancellationToken))
                throw new UnauthorizedAccessException($"当前节点由机械主管{package.SupervisorName ?? package.Supervisor}处理。");
        }
        else if (!package.AllowsReviewer(actor) && !await AuthorizationPolicy.CanAsync(repository, package.ProjectId, actor, "drawing-review.task.override", cancellationToken))
        {
            var assigned = package.AssignedReviewerNames.Count > 0
                ? string.Join("、", package.AssignedReviewerNames)
                : string.Join("、", package.AssignedReviewers);
            throw new UnauthorizedAccessException($"当前节点由指定审核人 {assigned} 并行处理。");
        }
        var createdBy = item.DrawingCreatedBy;
        if (!supervisorNode && !developerSelfReviewAllowed && string.Equals(createdBy, actor, StringComparison.OrdinalIgnoreCase))
            throw new PdmRuleException("设计者不能审核自己生成的图档版本，请由其他审核人处理。");
        var comment = string.IsNullOrWhiteSpace(command.Comment) ? null : command.Comment.Trim();
        if (command.Decision == DrawingReviewDecision.RequestChanges)
            comment = RequiredComment(comment ?? string.Empty, "退回说明");
        var drawingItemIds = package.Items.Where(candidate => candidate.ReviewsSameDrawing(item)).Select(candidate => candidate.Id).ToHashSet();
        if (command.Decision == DrawingReviewDecision.Approve && package.Markups.Any(markup => drawingItemIds.Contains(markup.ItemId)
                && markup.Target == command.Target
                && markup.Severity == DrawingReviewMarkupSeverity.Blocking
                && markup.State == DrawingReviewMarkupState.Open))
            throw new PdmRuleException("该图档仍有未关闭的阻断批注，不能审核通过。");
        var reviewerName = (await repository.FindUserAsync(actor, cancellationToken))?.DisplayName ?? actor;
        var now = timeProvider.GetUtcNow();
        var state = command.Decision == DrawingReviewDecision.Approve ? DrawingReviewTargetState.Approved : DrawingReviewTargetState.ChangesRequested;
        package = await repository.DecideDrawingReviewTargetAsync(itemId, command.Target, state, actor, reviewerName, now, comment, cancellationToken);
        await AuditAsync(actor, "drawing-review.decide", nameof(DrawingReviewItem), itemId.ToString(), $"{command.Target}；{command.Decision}；{comment}", cancellationToken);
        if (command.Decision == DrawingReviewDecision.RequestChanges)
        {
            await CreateDrawingReviewNotificationsAsync(package.ProjectId, $"drawing-review:{package.Id:N}:changes:reviewer:{itemId:N}:{now.UtcDateTime:yyyyMMddHHmmssffffff}", "DrawingReviewChangesRequested", "图纸审核被退回",
                project => $"{project.Code} · {package.Number} 的 {item.DrawingNumber} 被 {reviewerName} 退回：{comment}",
                [package.CreatedBy], cancellationToken);
            return package;
        }
        if (command.Decision != DrawingReviewDecision.Approve
            || package.Items.Any(candidate => candidate.DrawingState != DrawingReviewTargetState.Approved))
            return package;

        if (string.IsNullOrWhiteSpace(package.Supervisor))
        {
            // 升级前发起且未指定审核人的审核单没有机械主管节点，沿用原有单级流程直接进入属性写回。
            var legacyWritebacks = BuildDrawingReviewWritebacks(package, actor, reviewerName, now);
            package = await repository.QueueDrawingReviewWritebacksAsync(package.Id, legacyWritebacks, cancellationToken);
            await AuditAsync(actor, "drawing-review.writeback.queue", nameof(DrawingReviewPackage), package.Id.ToString(), $"2D图纸审核属性写回{legacyWritebacks.Length}项", cancellationToken);
            return package;
        }

        package = await repository.AdvanceDrawingReviewToSupervisorAsync(package.Id, cancellationToken);
        await AuditAsync(actor, "drawing-review.supervisor.submit", nameof(DrawingReviewPackage), package.Id.ToString(),
            $"审图节点完成；转机械主管 {package.SupervisorName ?? package.Supervisor}", cancellationToken);
        var reviewCompletedAt = package.Items.Max(item => item.DrawingReviewedAt) ?? package.CreatedAt;
        await CreateDrawingReviewNotificationsAsync(package.ProjectId, $"drawing-review:{package.Id:N}:supervisor:{reviewCompletedAt.UtcDateTime:yyyyMMddHHmmssffffff}", "DrawingReviewSupervisorApproval", "待机械主管批准",
            project => $"{project.Code} · {package.Number} 已完成审图，等待机械主管批准",
            [package.Supervisor], cancellationToken);
        return package;
    }

    private async Task<DrawingReviewPackage> RevokeDrawingReviewTargetAsync(
        DrawingReviewPackage package,
        DrawingReviewItem item,
        string actor,
        DecideDrawingReviewTargetCommand command,
        CancellationToken cancellationToken)
    {
        if (package.State is not (DrawingReviewPackageState.InReview or DrawingReviewPackageState.PendingSupervisorApproval))
            throw new PdmConflictException("当前图纸审核单不允许撤销审核结论。");
        if (item.DrawingState is not (DrawingReviewTargetState.Approved or DrawingReviewTargetState.Marked or DrawingReviewTargetState.ChangesRequested))
            throw new PdmRuleException("该2D工程图尚未给出审核结论，无需撤销。");
        var developerSelfReviewAllowed = await AuthorizationPolicy.CanAsync(repository, package.ProjectId, actor, AuthorizationActions.SelfReview, cancellationToken);
        if (!package.AllowsReviewer(actor)
            && !string.Equals(package.Supervisor, actor, StringComparison.OrdinalIgnoreCase)
            && !await AuthorizationPolicy.CanAsync(repository, package.ProjectId, actor, "drawing-review.task.override", cancellationToken))
            throw new UnauthorizedAccessException("当前账号未被分配此审核任务，也未获准接管任务。");
        var comment = string.IsNullOrWhiteSpace(command.Comment) ? null : command.Comment.Trim();
        var updated = await repository.RevokeDrawingReviewTargetAsync(item.Id, command.Target, cancellationToken);
        await AuditAsync(actor, "drawing-review.revoke", nameof(DrawingReviewItem), item.Id.ToString(),
            $"{command.Target}；撤销审核结论；{comment}", cancellationToken);
        return updated;
    }

    /// <summary>
    /// 把退回的2D图档恢复为待审核，重新进入审图节点，同单其他图档不受影响。
    /// 如设计者已存档新版本则使用新版本；未形成新存档版本时也允许直接重新提交。
    /// </summary>
    public async Task<DrawingReviewPackage> ResubmitDrawingReviewItemAsync(Guid packageId, Guid itemId, string actor, UserRole role, CancellationToken cancellationToken)
    {
        await RequirePermissionAsync(actor, role, PermissionCodes.DrawingReviewSubmit, cancellationToken);
        var package = await repository.FindDrawingReviewPackageAsync(packageId, cancellationToken)
            ?? throw new PdmNotFoundException("图纸审核单不存在。");
        if (!await repository.HasProjectContentReadAccessAsync(package.ProjectId, actor, role, cancellationToken))
            throw new UnauthorizedAccessException("当前用户没有该项目的操作权限。");
        var item = package.Items.FirstOrDefault(candidate => candidate.Id == itemId)
            ?? throw new PdmNotFoundException("图纸审核项不存在。");
        if (item.DrawingState != DrawingReviewTargetState.ChangesRequested)
            throw new PdmRuleException("只有已退回（待修改）的图档可以重新提交审核。");
        if (!string.Equals(package.CreatedBy, actor, StringComparison.OrdinalIgnoreCase))
            throw new UnauthorizedAccessException("只有审核发起人可以重新提交审核。");
        if (item.DrawingDocumentId is not Guid drawingDocumentId)
            throw new PdmRuleException("该审核项没有2D工程图，不能重新提交审核。");
        var latest = (await repository.ListDocumentVersionsAsync(drawingDocumentId, cancellationToken))
            .OrderByDescending(version => version.CreatedAt).FirstOrDefault()
            ?? throw new PdmRuleException("该图档尚无已存档版本，请先获取编辑权限、修改并提交存档。");
        var updated = await repository.ResubmitDrawingReviewItemAsync(itemId, latest.Id, latest.Revision.Display, latest.Sha256, latest.CreatedBy, cancellationToken);
        await AuditAsync(actor, "drawing-review.resubmit", nameof(DrawingReviewItem), itemId.ToString(),
            $"{item.DrawingNumber}；重新提交审核版本{latest.Revision.Display}", cancellationToken);
        var reviewers = updated.AssignedReviewers.Count > 0
            ? updated.AssignedReviewers
            : (await ListDrawingReviewPoolNotificationRecipientsAsync(package.ProjectId, actor, cancellationToken)).ToArray();
        await CreateDrawingReviewNotificationsAsync(updated.ProjectId, $"drawing-review:{updated.Id:N}:resubmit:{itemId:N}:{latest.Id:N}:{timeProvider.GetUtcNow().UtcDateTime:yyyyMMddHHmmssffffff}", "DrawingReviewResubmitted", "图纸已修改重新提交审核",
            project => $"{project.Code} · {item.DrawingNumber} 已按修改后的版本 {latest.Revision.Display} 重新提交审核，请重新审图。",
            reviewers, cancellationToken);
        return updated;
    }

    public async Task<DrawingReviewPackage> DecideDrawingReviewSupervisorAsync(Guid packageId, DecideDrawingReviewSupervisorCommand command, string actor, UserRole role, CancellationToken cancellationToken)
    {
        var package = await repository.FindDrawingReviewPackageAsync(packageId, cancellationToken)
            ?? throw new PdmNotFoundException("图纸审核单不存在。");
        if (!await AuthorizationPolicy.CanAsync(repository, package.ProjectId, actor, PermissionCodes.DrawingReviewDecide, cancellationToken))
            throw new UnauthorizedAccessException("当前账号没有此项目的2D图纸批准权限，请在权限中心配置。");
        if (!await repository.HasProjectContentReadAccessAsync(package.ProjectId, actor, role, cancellationToken))
            throw new UnauthorizedAccessException("当前用户没有该项目的操作权限。");
        if (package.State != DrawingReviewPackageState.PendingSupervisorApproval)
            throw new PdmConflictException("当前图纸审核单尚未进入机械主管批准节点。");
        if (!string.Equals(package.Supervisor, actor, StringComparison.OrdinalIgnoreCase)
            && !await AuthorizationPolicy.CanAsync(repository, package.ProjectId, actor, AuthorizationActions.SelfReview, cancellationToken))
            throw new UnauthorizedAccessException($"当前节点由机械主管{package.SupervisorName ?? package.Supervisor}处理。");
        var comment = string.IsNullOrWhiteSpace(command.Comment) ? null : command.Comment.Trim();
        if (command.Decision == DrawingReviewDecision.RequestChanges)
            comment = RequiredComment(comment ?? string.Empty, "退回说明");
        var reviewerName = (await repository.FindUserAsync(actor, cancellationToken))?.DisplayName ?? actor;
        var now = timeProvider.GetUtcNow();
        package = await repository.DecideDrawingReviewSupervisorAsync(packageId, command.Decision, actor, reviewerName, now, comment, cancellationToken);
        await AuditAsync(actor, "drawing-review.supervisor.decide", nameof(DrawingReviewPackage), package.Id.ToString(), $"{command.Decision}；{comment}", cancellationToken);
        if (command.Decision == DrawingReviewDecision.RequestChanges)
        {
            await CreateDrawingReviewNotificationsAsync(package.ProjectId, $"drawing-review:{package.Id:N}:changes:supervisor:{now.UtcDateTime:yyyyMMddHHmmssffffff}", "DrawingReviewChangesRequested", "图纸审核被退回",
                project => $"{project.Code} · {package.Number} 被机械主管 {reviewerName} 退回：{comment}",
                [package.CreatedBy], cancellationToken);
            return package;
        }
        var writebacks = BuildDrawingReviewWritebacks(package, actor, reviewerName, now);
        package = await repository.QueueDrawingReviewWritebacksAsync(package.Id, writebacks, cancellationToken);
        await AuditAsync(actor, "drawing-review.writeback.queue", nameof(DrawingReviewPackage), package.Id.ToString(), $"机械主管批准；2D图纸审核属性写回{writebacks.Length}项", cancellationToken);
        await CreateDrawingReviewNotificationsAsync(package.ProjectId, $"drawing-review:{package.Id:N}:approved", "DrawingReviewApproved", "2D图纸已批准",
            project => $"{project.Code} · {package.Number} 已由 {reviewerName} 批准，审核标记按属性回写任务处理。",
            [package.CreatedBy], cancellationToken);
        return package;
    }

    private static DrawingReviewWritebackRequest[] BuildDrawingReviewWritebacks(DrawingReviewPackage package, string actor, string reviewerName, DateTimeOffset now) =>
        package.Items.GroupBy(candidate => (candidate.DrawingDocumentId, candidate.DrawingVersionId)).SelectMany(group =>
        {
            var candidate = group.First();
            var drawingId = Guid.NewGuid();
            var drawingProperties = DrawingReviewProperties(package, DrawingReviewTarget.Drawing2D,
                candidate.DrawingReviewer ?? actor, candidate.DrawingReviewerName ?? reviewerName,
                candidate.DrawingReviewedAt ?? now, candidate.DrawingRevision!);
            var drawingWriteback = new CadPropertyWriteback(drawingId, package.ProjectId, drawingId, candidate.DrawingDocumentId!.Value, null, candidate.DrawingVersionId!.Value, candidate.DrawingRevision!, drawingProperties, CadPropertyWritebackStatus.Pending, actor, now);
            return group.Select(item => new DrawingReviewWritebackRequest(item.Id, drawingWriteback));
        }).ToArray();

    public async Task<CadPropertyWriteback> StartCadPropertyWritebackAsync(Guid id, string actor, UserRole role, CancellationToken cancellationToken)
    {
        var request = await RequireCadPropertyWritebackAccessAsync(id, actor, role, cancellationToken);
        if (request.Status != CadPropertyWritebackStatus.Pending) throw new PdmConflictException("属性写回任务已被处理，请刷新后重试。");
        var document = await repository.FindDocumentAsync(request.SourceDocumentId, cancellationToken)
            ?? throw new PdmNotFoundException("图档不存在。");
        if (!string.IsNullOrWhiteSpace(document.CheckedOutBy))
            throw new PdmConflictException("该图档正在编辑，审核标记回写已暂停。请先完成当前编辑；系统不会覆盖本地修改。");
        var latest = (await repository.ListDocumentVersionsAsync(request.SourceDocumentId, cancellationToken)).FirstOrDefault();
        if (latest?.Id != request.ExpectedVersionId)
        {
            await repository.UpdateCadPropertyWritebackAsync(id, CadPropertyWritebackStatus.Conflict, null, "图档已产生新版本，请在客户端重新保存BOM后再写回。", cancellationToken);
            await repository.RecordDrawingReviewWritebackResultAsync(id, null, false, cancellationToken);
            throw new PdmConflictException("图档版本已变化，属性写回已转为冲突状态。");
        }
        return await repository.UpdateCadPropertyWritebackAsync(id, CadPropertyWritebackStatus.InProgress, null, null, cancellationToken);
    }

    public async Task<CadPropertyWriteback> CompleteCadPropertyWritebackAsync(Guid id, Guid resultVersionId, string actor, UserRole role, CancellationToken cancellationToken)
    {
        var request = await RequireCadPropertyWritebackAccessAsync(id, actor, role, cancellationToken);
        if (request.Status != CadPropertyWritebackStatus.InProgress) throw new PdmConflictException("属性写回任务不在执行中。");
        var result = await repository.FindDocumentVersionAsync(request.SourceDocumentId, resultVersionId, cancellationToken)
            ?? throw new PdmRuleException("写回结果版本不存在。");
        var updated = await repository.UpdateCadPropertyWritebackAsync(id, CadPropertyWritebackStatus.Succeeded, result.Id, null, cancellationToken);
        var bomItem = await repository.FindBomItemAsync(request.ProjectId, request.BomItemId, cancellationToken);
        if (bomItem is not null)
            _ = await RefreshBomItemReconciliationAsync(bomItem, actor, cancellationToken);
        var review = await repository.RecordDrawingReviewWritebackResultAsync(id, result.Id, true, cancellationToken);
        await AuditAsync(actor, "cad-property-writeback.complete", nameof(CadPropertyWriteback), id.ToString(), result.Revision.Display, cancellationToken);
        if (review?.State == DrawingReviewPackageState.Approved)
            await AuditAsync(actor, "drawing-review.approved", nameof(DrawingReviewPackage), review.Id.ToString(), $"{review.Number}；2D图纸审核属性已写回", cancellationToken);
        return updated;
    }

    public async Task<CadPropertyWriteback> FailCadPropertyWritebackAsync(Guid id, string error, bool conflict, string actor, UserRole role, CancellationToken cancellationToken)
    {
        _ = await RequireCadPropertyWritebackAccessAsync(id, actor, role, cancellationToken);
        var status = conflict ? CadPropertyWritebackStatus.Conflict : CadPropertyWritebackStatus.Failed;
        var updated = await repository.UpdateCadPropertyWritebackAsync(id, status, null, RequiredReason(error), cancellationToken);
        await repository.RecordDrawingReviewWritebackResultAsync(id, null, false, cancellationToken);
        await AuditAsync(actor, "cad-property-writeback.fail", nameof(CadPropertyWriteback), id.ToString(), $"{status}:{error}", cancellationToken);
        return updated;
    }

    public async Task<BomEmptyDeclaration> SetBomEmptyDeclarationAsync(Guid projectId, BomKind kind, bool declaredEmpty, string actor, UserRole role, CancellationToken cancellationToken)
    {
        await RequireBomEditPermissionAsync(projectId, actor, role, kind, cancellationToken);
        await EnsureBomChangeAllowedAsync(projectId, cancellationToken, kind);
        if (kind is not (BomKind.Standard or BomKind.NonStandard or BomKind.Electrical))
            throw new PdmRuleException("BOM类型必须是标准件、非标件或电气。");
        if (declaredEmpty)
        {
            var items = await repository.GetBomAsync(projectId, kind, cancellationToken);
            if (items.Any(item => !item.IsPendingRemoval && !item.IsManuallyExcluded)) throw new PdmRuleException("当前分类仍有有效物料，不能声明为空。");
        }
        var result = await repository.SetBomEmptyDeclarationAsync(projectId, kind, declaredEmpty, actor, cancellationToken);
        await SyncBomDraftAsync(projectId, kind, actor, cancellationToken);
        await AuditAsync(actor, "bom.empty-declaration", nameof(BomItem), projectId.ToString(), $"{kind}:{declaredEmpty}", cancellationToken);
        return result;
    }

    public async Task<ReleasePackage> SubmitReleasePackageAsync(Guid releasePackageId, string actor, UserRole role, CancellationToken cancellationToken)
    {
        var package = await repository.FindReleasePackageAsync(releasePackageId, cancellationToken)
            ?? throw new PdmNotFoundException("发布包不存在。");
        var access = await RequireReleaseScopeAsync(package.ProjectId, package.Scope, actor, "release.submit", cancellationToken);
        await RequireProjectWorkAsync(package.ProjectId, cancellationToken);
        if (package.State is not (ReleasePackageState.Draft or ReleasePackageState.Rejected or ReleasePackageState.PublishFailed))
            throw new PdmConflictException("只有草稿、已退回或发布失败的发布包可以提交。");
        var project = await repository.FindProjectAsync(package.ProjectId, cancellationToken)
            ?? throw new PdmNotFoundException("发布包对应的项目不存在。");
        HistoricalReleaseGuard.RequireAllowed(package);
        if (historyProtection is not null) await historyProtection.CheckReleaseAsync(package, cancellationToken);
        if (package.Scope == ReleaseScope.PlannedOutsidePurchase)
            return await SubmitOutsidePurchaseAsync(package, project, actor, role, access, cancellationToken);
        // 草稿创建人可能不是本次实际提交人。保留原审批模板和任务标识，在提交事务中重新冻结办理人。
        var electricalTasks = ElectricalApprovalPolicy.IsManaged(package)
            ? await BuildApprovalTasksAsync(package.Id, ElectricalApprovalPolicy.FrozenTemplate(package), project, actor, cancellationToken,
                frozenTasks: package.ApprovalTasks)
            : null;
        if (package.Scope == ReleaseScope.ElectricalDrawing)
            return await SubmitElectricalDrawingReleaseAsync(package, project, actor, role, electricalTasks!, cancellationToken);
        try { await EnsureReleaseMaterialRelationsAsync(package, cancellationToken); }
        catch (PdmRuleException) when (!access.Allows("release.submit"))
        {
            // 关联检查可能同时涉及其他专业的主料，不向仅有电气提交授权的账号返回其他专业明细。
            throw new PdmRuleException("本次发布的关联物料尚未核对完成，请在电气BOM中核对配件，跨专业关联请联系相关负责人。");
        }
        var settings = await repository.GetSystemSettingsAsync(cancellationToken);
        var validationRules = settings.ValidationRules;
        var changeNumber = package.ChangeNumber ?? package.Number;
        var normalizedDescription = package.ChangeReasonSelections.Count > 0
            ? new NormalizedReleaseDescription(package.ChangeReason ?? string.Empty, package.ChangeReasonSelections)
            : NormalizeScopedReleaseDescription(package.ChangeReason ?? "兼容既有发布流程创建的设变", package.Scope, settings.ReleaseChangeReasonTypes, settings.ReleaseChangeReasonLabels);
        if (IsSupplementScope(package.Scope)) RequireSeparatePlannedOutsideReason(normalizedDescription.Selections);
        var changeReason = normalizedDescription.Text;
        ReleasePackage? previousRelease = null;
        FormalSupplementPolicy? formalSupplementPolicy = package.FormalSupplementPolicySnapshotted
            ? new FormalSupplementPolicy(package.FormalSupplementMaximumCount, package.FormalSupplementValidDays)
            : null;
        if (package.Scope is ReleaseScope.StandardFormal or ReleaseScope.ElectricalFormal or ReleaseScope.NonStandardWithDrawing)
            formalSupplementPolicy ??= FormalSupplementPolicyForScope(settings.FormalSupplementPolicies, package.Scope);
        else if (IsSupplementScope(package.Scope))
            (formalSupplementPolicy, previousRelease) = await ReadSupplementContextAsync(
                package.ProjectId, package.Scope, normalizedDescription.Selections, settings.FormalSupplementPolicies, package.RootDocumentId, cancellationToken, package.Id);
        var normalizedPackage = package with
        {
            ChangeReason = changeReason,
            ChangeReasonSelections = normalizedDescription.Selections,
            FormalSupplementPolicySnapshotted = formalSupplementPolicy is not null,
            FormalSupplementMaximumCount = formalSupplementPolicy?.MaximumCount,
            FormalSupplementValidDays = formalSupplementPolicy?.ValidDays
        };
        if (package.State == ReleasePackageState.Draft
            && (package.ChangeReason != normalizedPackage.ChangeReason
                || !package.ChangeReasonSelections.SequenceEqual(normalizedPackage.ChangeReasonSelections)
                || package.FormalSupplementPolicySnapshotted != normalizedPackage.FormalSupplementPolicySnapshotted
                || package.FormalSupplementMaximumCount != normalizedPackage.FormalSupplementMaximumCount
                || package.FormalSupplementValidDays != normalizedPackage.FormalSupplementValidDays))
            package = await repository.UpdateDraftReleasePackageAsync(normalizedPackage, cancellationToken);
        else
            package = normalizedPackage;
        var effectiveSerialFrom = package.EffectiveSerialFrom ?? project.SerialNumbers.FirstOrDefault() ?? "未指定";
        IReadOnlySet<Guid>? reviewedSources = null;

        if (package.Scope == ReleaseScope.LegacyCombined)
        {
            var standard = await CurrentReleaseCandidatesAsync(package, BomKind.Standard, cancellationToken);
            var nonStandard = await CurrentReleaseCandidatesAsync(package, BomKind.NonStandard, cancellationToken);
            var electrical = await CurrentReleaseCandidatesAsync(package, BomKind.Electrical, cancellationToken);
            HistoricalReleaseGuard.RequireAllowed(standard.Concat(nonStandard).Concat(electrical));
            await EnsureApprovedCodesSyncedAsync(standard.Concat(electrical).Where(IsPublishableBomItem), cancellationToken);
            reviewedSources = await RequireReleaseSourceUnitsAsync(package.ProjectId, standard.Concat(nonStandard), settings, cancellationToken, draft: package);
            await EnsureStandardMaterialMasterReadyAsync(standard, cancellationToken);
            if (!BomReady(BomKind.Standard, standard, validationRules)
                || !BomReady(BomKind.NonStandard, nonStandard, validationRules)
                || !BomReady(BomKind.Electrical, electrical, validationRules))
            {
                var missing = new[]
                {
                    MissingBomSummary(BomKind.Standard, standard, validationRules),
                    MissingBomSummary(BomKind.NonStandard, nonStandard, validationRules),
                    MissingBomSummary(BomKind.Electrical, electrical, validationRules)
                }.Where(summary => summary is not null).ToArray();
                var detail = missing.Length == 0 ? string.Empty : $" 缺项：{string.Join("；", missing)}。";
                throw new PdmRuleException($"三个独立BOM中仍有待处理或资料不完整的物料，不能提交设变审批。{detail}");
            }
            await RequireNonStandardReleaseMaterialReadinessAsync(nonStandard, cancellationToken);
            var standardVersion = await ResolveBomVersionForReleaseAsync(package.ProjectId, BomKind.Standard, standard, actor, changeNumber, changeReason, effectiveSerialFrom, package.EffectiveSerialTo, validationRules, cancellationToken);
            var nonStandardVersion = await ResolveBomVersionForReleaseAsync(package.ProjectId, BomKind.NonStandard, nonStandard, actor, changeNumber, changeReason, effectiveSerialFrom, package.EffectiveSerialTo, validationRules, cancellationToken);
            var electricalVersion = await ResolveBomVersionForReleaseAsync(package.ProjectId, BomKind.Electrical, electrical, actor, changeNumber, changeReason, effectiveSerialFrom, package.EffectiveSerialTo, validationRules, cancellationToken);
            package = await repository.UpdateReleasePackageBomVersionsAsync(package.Id, standardVersion, nonStandardVersion, electricalVersion, cancellationToken);
        }
        else if (IsLongLeadScope(package.Scope))
        {
            var targetKind = ReleaseScopeBomKind(package.Scope);
            var items = PackageBomSnapshot(package, targetKind);
            await CheckLongLeadSourceAsync(package, cancellationToken);
            await EnsureApprovedCodesSyncedAsync(items, cancellationToken);
            await RequireReleaseSourceUnitsAsync(package.ProjectId, items, settings, cancellationToken, draft: package);
            if (targetKind == BomKind.Standard) await EnsureStandardMaterialMasterReadyAsync(items, cancellationToken);
            if (!BomReady(targetKind, items, validationRules))
                throw new PdmRuleException($"长交期{BomKindLabel(targetKind)}清单中仍有资料不完整的物料，不能提交审批。");
        }
        else
        {
            var targetKind = ReleaseScopeBomKind(package.Scope);
            var targetItems = await CurrentReleaseCandidatesAsync(package, targetKind, cancellationToken);
            await ValidateDraftReleaseSetsAsync(package, previousRelease, cancellationToken);
            targetItems = WithCurrentCompleteness(
                await SelectScopedReleaseItemsAsync(package.ProjectId, package.Scope, targetKind, targetItems, package.SelectedBomItemIds, package.ConfirmedRemovedBomItemIds, package.WholeSetMultiplier, previousRelease, cancellationToken, package.SetSelection?.Configuration is not null), targetKind, validationRules);
            await EnsureApprovedCodesSyncedAsync(targetItems, cancellationToken);
            await RequireReleaseSourceUnitsAsync(package.ProjectId, targetItems, settings, cancellationToken, draft: package);
            if (targetKind == BomKind.Standard) await EnsureStandardMaterialMasterReadyAsync(targetItems, cancellationToken);
            if (!BomReady(targetKind, targetItems, validationRules))
                throw new PdmRuleException($"{BomName(targetKind)}仍有资料不完整的物料，不能提交审批。");
            var targetVersionId = targetKind == BomKind.Standard ? package.StandardBomVersionId
                : targetKind == BomKind.NonStandard ? package.NonStandardBomVersionId
                : package.ElectricalBomVersionId;
            var targetVersion = targetVersionId.HasValue
                ? await repository.FindBomVersionAsync(package.ProjectId, targetVersionId.Value, cancellationToken)
                : null;
            if (targetVersion is null || targetVersion.Kind != targetKind) throw new PdmConflictException($"发布包绑定的{BomName(targetKind)}版本不存在或类别不符。");
            // 草稿期间其他工作行可变，提交只校验本次所选，正式基线仍使用发布包冻结值。
            RequireFrozenSelection(package, targetItems);
            if (package.ConfirmedRemovedBomItemIds.Count > 0)
                await SupplementSnapshotItemsAsync(package.ProjectId, package.Scope, targetKind, targetItems, previousRelease, cancellationToken, package.ConfirmedRemovedBomItemIds);
        }
        if (ReleaseDrawingReview.Supports(package.Scope))
        {
            await RequireNonStandardReleaseMaterialReadinessAsync(NonStandardReleaseMaterialRows(package), cancellationToken);
            var review = await ReleaseDrawingReviewService.CaptureAsync(repository, package, cancellationToken);
            package = await repository.SaveReleaseDrawingReviewAsync(package.Id, review,
                package.DrawingReview?.Revision ?? 0, null, cancellationToken);
        }
        else if (package.Scope == ReleaseScope.LegacyCombined)
            await EnsureNonStandardDrawingReviewReadyAsync(
                package.ProjectId,
                package.NonStandardBomSnapshot,
                cancellationToken,
                package.Scope == ReleaseScope.NonStandardSupplement ? package.SelectedBomItemIds : null,
                package.VersionBindings, IsDrawingBomRelease(package.Scope), reviewedSources);
        await ValidateReleaseVersionsAsync(package, cancellationToken);
        var pdfSnapshot = await PdfTitleBlockSnapshotBuilder.BuildAsync(repository, package, project, settings, cancellationToken);
        package = await repository.SaveReleasePdfTitleBlockAsync(package.Id, pdfSnapshot, cancellationToken);
        await publisher.PrepareAsync(package, project, cancellationToken);
        await publisher.ValidateAsync(package, project, cancellationToken);
        var submitted = await repository.SubmitReleasePackageAsync(releasePackageId, actor, cancellationToken, electricalTasks, package);
        await AuditAsync(actor, package.State == ReleasePackageState.Rejected ? "release-package.resubmit" : "release-package.submit", nameof(ReleasePackage), package.Id.ToString(), $"{package.Number}；{package.Scope}", cancellationToken);
        await NotifyPendingReleaseApprovalAsync(submitted, package.State == ReleasePackageState.Rejected, cancellationToken);
        if (workflowNotifications is not null) await workflowNotifications.CaptureReleaseAsync(submitted, cancellationToken, restart: true);
        return submitted;
    }

    public async Task<ReleasePackage> WithdrawReleasePackageAsync(Guid releasePackageId, string actor, UserRole role, string comment, CancellationToken cancellationToken)
    {
        comment = RequiredComment(comment, "撤回原因");
        var package = await repository.FindReleasePackageAsync(releasePackageId, cancellationToken)
            ?? throw new PdmNotFoundException("发布包不存在。");
        await RequireReleaseScopeAsync(package.ProjectId, package.Scope, actor, "release.withdraw", cancellationToken);
        RequireOutsideOwner(package, actor);
        RequireElectricalDrawingPublisher(package, actor);
        if (package is { Scope: ReleaseScope.ElectricalDrawing, State: ReleasePackageState.PublishFailed })
            throw new PdmConflictException("本单已通过终审，请重试发布以完成归档。");
        if (!await repository.HasProjectContentReadAccessAsync(package.ProjectId, actor, role, cancellationToken))
            throw new UnauthorizedAccessException("当前用户没有该项目的操作权限。");
        return await WithdrawReleaseCoreAsync(package, actor, comment, false, cancellationToken);
    }

    private async Task<ReleasePackage> WithdrawReleaseCoreAsync(ReleasePackage package, string actor, string comment, bool projectClosed, CancellationToken cancellationToken)
    {
        var withdrawn = await repository.WithdrawReleasePackageAsync(package.Id, actor, cancellationToken);
        var detail = $"{package.Number}；{comment}";
        if (package.State == ReleasePackageState.PublishFailed || projectClosed)
            detail += "；撤回前状态及审批记录：" + JsonSerializer.Serialize(new { package.State, package.PublishError, package.ApprovalTasks });
        await AuditAsync(actor, "release-package.withdraw", nameof(ReleasePackage), package.Id.ToString(), detail, cancellationToken);
        if (package.State == ReleasePackageState.PublishFailed)
        {
            var project = await repository.FindProjectAsync(package.ProjectId, cancellationToken)
                ?? throw new PdmNotFoundException("发布包对应的项目不存在。");
            await publisher.DiscardDraftAsync(package, project, cancellationToken);
        }
        return withdrawn;
    }

    public async Task CloseStoppedReleaseApprovalsAsync(Guid projectId, string? stage, string actor, CancellationToken ct)
    {
        if (!ProjectWorkGate.IsClosed(stage) || projectWorkGate is null) return;
        var owner = await repository.FindProjectAsync(projectId, ct);
        if (owner is null) return;
        var projects = owner.ParentProjectId is null ? await repository.ListProjectFamilyHeadersAsync(owner.Id, ct) : [owner];
        var impacted = projects.Where(project => project.OrganizationId == owner.OrganizationId).ToArray();
        var stopped = await projectWorkGate.ReadAsync(impacted, ct);
        var closed = impacted.Where(project => ProjectWorkGate.IsClosed(stopped.GetValueOrDefault(project.Id))).Select(project => project.Id).ToArray();
        var pending = await repository.ListPendingApprovalTasksByProjectAsync(closed, ct);
        foreach (var packageId in pending.SelectMany(group => group).Select(task => task.ReleasePackageId).Distinct())
        {
            var package = await repository.FindReleasePackageAsync(packageId, ct);
            if (package is not { State: ReleasePackageState.ProcessReview or ReleasePackageState.Approval }) continue;
            try
            {
                await WithdrawReleaseCoreAsync(package, actor, $"{owner.Code} {ProjectPlanningService.StageNoticeTitle(stage)}", true, ct);
            }
            catch (PdmConflictException)
            {
                var previous = await repository.FindReleasePackageAsync(package.Id, ct);
                if (previous is { State: ReleasePackageState.ProcessReview or ReleasePackageState.Approval }) throw;
            }
        }
    }

    public async Task<PdmDocument> ObsoleteDocumentAsync(Guid documentId, string actor, UserRole role, string comment, CancellationToken cancellationToken)
    {
        await RequirePermissionAsync(actor, role, PermissionCodes.ReleaseManage, cancellationToken);
        await RequireDocumentAccessAsync(documentId, actor, role, FolderAccess.View | FolderAccess.Edit | FolderAccess.Publish, cancellationToken);
        var document = await RequireDocumentAsync(documentId, cancellationToken);
        await ProjectPermissionPolicy.RequireAsync(repository, document.ProjectId, actor, role, ProductionMobilePermissions.Obsolete, cancellationToken);
        await ProjectPermissionPolicy.RequireAsync(repository, document.ProjectId, actor, role, PermissionCodes.ReleaseManage, cancellationToken);
        comment = RequiredComment(comment, "作废原因");
        var obsolete = await repository.ObsoleteDocumentAsync(documentId, actor, cancellationToken);
        await AuditAsync(actor, "document.obsolete", nameof(PdmDocument), documentId.ToString(), $"{obsolete.DrawingNumber}；{comment}", cancellationToken);
        return obsolete;
    }

    public async Task<IReadOnlyList<DocumentWhereUsed>> ListWhereUsedAsync(Guid documentId, string actor, UserRole role, CancellationToken cancellationToken)
    {
        await RequireDocumentReadAccessAsync(documentId, actor, role, cancellationToken);
        var usages = await repository.ListWhereUsedAsync(documentId, cancellationToken);
        var visible = new List<DocumentWhereUsed>();
        foreach (var usage in usages)
        {
            if (await repository.HasProjectContentReadAccessAsync(usage.ProjectId, actor, role, cancellationToken)) visible.Add(usage);
        }
        return visible;
    }

    public async Task<ReleasePackage> DecideAsync(Guid taskId, string actor, UserRole role, ApprovalDecision decision, string? comment, CancellationToken cancellationToken, bool publishImmediately = true, string? businessNote = null, bool electricalOnly = false, bool assignedDecision = false)
    {
        var package = await EnsureApprovalTaskActorAsync(taskId, actor, cancellationToken, assignedDecision);
        if (electricalOnly && !ElectricalApprovalPolicy.IsManaged(package))
            throw new UnauthorizedAccessException("该审批任务不属于电气互审流程。");
        return await CompleteApprovalDecisionAsync(package, taskId, actor, decision, comment, false, null, publishImmediately, cancellationToken, businessNote);
    }

    public async Task<ReleasePackage> EnsureApprovalTaskActorAsync(Guid taskId, string actor, CancellationToken cancellationToken, bool assignedDecision = false)
    {
        var package = await repository.FindReleasePackageByApprovalTaskAsync(taskId, cancellationToken)
            ?? throw new PdmNotFoundException("审批任务不存在。");
        return await EnsureApprovalTaskActorAsync(package, taskId, actor, cancellationToken, assignedDecision);
    }

    public async Task<ReleasePackage> EnsureApprovalTaskActorAsync(ReleasePackage package, Guid taskId, string actor, CancellationToken cancellationToken, bool assignedDecision)
    {
        var task = package.ApprovalTasks.FirstOrDefault(item => item.Id == taskId)
            ?? throw new PdmNotFoundException("审批任务不存在。");
        var currentTask = package.ApprovalTasks.OrderBy(item => item.StepOrder).FirstOrDefault(item => item.Decision is null);
        if (task.Decision is not null || currentTask?.Id != taskId || package.State is not (ReleasePackageState.ProcessReview or ReleasePackageState.Approval))
            throw new PdmConflictException("当前发布包尚未到达该审批节点。 ");
        if (ElectricalApprovalPolicy.IsManaged(package))
        {
            if (!await ElectricalApprovalPolicy.CanDecideAsync(repository, package, taskId, actor, cancellationToken))
                throw new UnauthorizedAccessException("当前账号不能办理此电气审批，请刷新待办并核对节点分配、部门负责人及签批权限。");
            return package;
        }
        if (!(task.Participants?.CanSign(actor) ?? string.Equals(task.Assignee, actor, StringComparison.OrdinalIgnoreCase)))
            throw new PdmRuleException("只能处理分配给自己的审批任务。 ");
        if (assignedDecision && await WorkflowApprovalPolicy.EligibleAsync(repository, package.ProjectId, actor, cancellationToken)) return package;
        if (!await WorkflowApprovalPolicy.CanAsync(repository, package.ProjectId, actor, PermissionCodes.ReleaseNodeApprove, cancellationToken))
            throw new UnauthorizedAccessException("当前账号没有该项目的发布节点审批权限。");
        return package;
    }

    public async Task<IReadOnlyList<ApprovalTransferCandidate>> ListApprovalTransferCandidatesAsync(
        Guid taskId, string actor, CancellationToken cancellationToken)
    {
        var package = await EnsureApprovalTaskActorAsync(taskId, actor, cancellationToken);
        if (ElectricalApprovalPolicy.IsManaged(package)) return [];
        var project = await repository.FindProjectAsync(package.ProjectId, cancellationToken)
            ?? throw new PdmNotFoundException("发布包对应的项目不存在。");
        var directory = await repository.GetOrganizationDirectoryAsync(cancellationToken);
        var authorization = await repository.GetAuthorizationSettingsAsync(cancellationToken);
        var candidates = directory.Users.Where(user => user.IsActive
            && !string.Equals(user.Username, actor, StringComparison.OrdinalIgnoreCase)).ToArray();
        var allowed = await AuthorizationPolicy.FilterProjectUsersAsync(repository, project, directory, authorization,
            candidates, [PermissionCodes.ProjectContentView], cancellationToken,
            permissions => WorkflowApprovalPolicy.Allows(permissions, PermissionCodes.ReleaseNodeApprove));
        var names = allowed.ToHashSet(StringComparer.OrdinalIgnoreCase);
        return candidates.Where(user => names.Contains(user.Username))
            .Select(user => new ApprovalTransferCandidate(user.Username, user.DisplayName))
            .OrderBy(item => item.DisplayName, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    public async Task<ReleasePackage> TransferApprovalAsync(
        Guid taskId, string actor, string targetUsername, string? comment, CancellationToken cancellationToken)
    {
        var package = await EnsureApprovalTaskActorAsync(taskId, actor, cancellationToken);
        await RequireProjectWorkAsync(package.ProjectId, cancellationToken);
        if (ElectricalApprovalPolicy.IsManaged(package)) throw new PdmRuleException("电气互审流程由当前节点指定人员办理，不允许转交。");
        targetUsername = targetUsername?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(targetUsername)) throw new PdmRuleException("请选择转交人员。");
        var group = package.ApprovalTasks.Single(task => task.Id == taskId).Participants;
        if (group is not null && (group.Members.Count > 1 || group.Policy?.DisableTransfer == true)) throw new PdmRuleException("该节点不允许转交。");
        var target = await repository.FindUserAsync(targetUsername, cancellationToken)
            ?? throw new PdmNotFoundException("转交目标用户不存在。");
        if (!target.IsActive) throw new PdmRuleException("转交目标用户已停用。");
        if (!await WorkflowApprovalPolicy.CanAsync(repository, package.ProjectId, target.Username, PermissionCodes.ReleaseNodeApprove, cancellationToken))
            throw new PdmRuleException("转交目标用户没有该项目的发布节点审批权限。");

        var transferred = await repository.TransferApprovalAsync(taskId, actor, target.Username, cancellationToken);
        await AuditAsync(actor, "approval.transfer", nameof(ApprovalTask), taskId.ToString(),
            $"{actor} -> {target.Username}{(string.IsNullOrWhiteSpace(comment) ? string.Empty : $"；{comment.Trim()}")}", cancellationToken);
        return transferred;
    }

    public async Task<bool> CanEmergencyDecideAsync(Guid taskId, string actor, UserRole role, CancellationToken cancellationToken, bool businessInbox = false)
    {
        var package = await repository.FindReleasePackageByApprovalTaskAsync(taskId, cancellationToken);
        return package?.State is ReleasePackageState.ProcessReview or ReleasePackageState.Approval
            && !ElectricalApprovalPolicy.IsManaged(package)
            && package.ApprovalTasks.Where(task => task.Decision is null).OrderBy(task => task.StepOrder).FirstOrDefault()?.Id == taskId
            && await ApprovalEmergencyPolicy.CanAsync(repository, package.ProjectId, package.EmergencyRoleCodes, actor, role, cancellationToken, businessInbox);
    }

    public async Task<ReleasePackage> EmergencyDecideAsync(Guid taskId, string actor, UserRole role, ApprovalDecision decision, string? reason, CancellationToken cancellationToken, bool publishImmediately = true)
    {
        var package = await repository.FindReleasePackageByApprovalTaskAsync(taskId, cancellationToken) ?? throw new PdmNotFoundException("审批任务不存在。");
        if (ElectricalApprovalPolicy.IsManaged(package)) throw new UnauthorizedAccessException("电气互审流程不允许代批。");
        if (!await ApprovalEmergencyPolicy.CanAsync(repository, package.ProjectId, package.EmergencyRoleCodes, actor, role, cancellationToken))
            throw new UnauthorizedAccessException("当前用户不属于该审批流配置的紧急代批角色，或无项目访问权限。");
        reason = RequiredComment(reason, "紧急代批原因");
        return await CompleteApprovalDecisionAsync(package, taskId, actor, decision, reason, true, reason, publishImmediately, cancellationToken);
    }

    private async Task<ReleasePackage> CompleteApprovalDecisionAsync(
        ReleasePackage pendingPackage,
        Guid taskId,
        string actor,
        ApprovalDecision decision,
        string? comment,
        bool emergencySubstitute,
        string? emergencyReason,
        bool publishImmediately,
        CancellationToken cancellationToken, string? businessNote = null)
    {
        await RequireProjectWorkAsync(pendingPackage.ProjectId, cancellationToken);
        var originalComment = comment;
        comment = decision == ApprovalDecision.Rejected
            ? RequiredComment(comment, "退回原因")
            : string.IsNullOrWhiteSpace(comment) ? "同意" : comment.Trim();
        var activeNode = pendingPackage.ApprovalTasks.First(task => task.Id == taskId);
        if (decision == ApprovalDecision.Approved && pendingPackage.DrawingReview is not { Items.Count: > 0 }
            && activeNode.Participants?.Policy?.RequireOpinion == true && string.IsNullOrWhiteSpace(originalComment))
            throw new PdmRuleException("该审批节点要求填写同意意见。");
        if (decision == ApprovalDecision.Approved)
        {
            if (IsSupplementScope(pendingPackage.Scope) && pendingPackage.SelectedBomItemIds.Count > 0)
            {
                var kind = ReleaseScopeBomKind(pendingPackage.Scope);
                var frozen = kind == BomKind.Standard ? pendingPackage.StandardBomSnapshot
                    : kind == BomKind.Electrical ? pendingPackage.ElectricalBomSnapshot : pendingPackage.NonStandardBomSnapshot;
                var selectedIds = pendingPackage.SelectedBomItemIds.ToHashSet();
                var owners = frozen.Where(row => row.IsSummaryQuantity && selectedIds.Contains(row.Id)).ToArray();
                if (owners.Length > 0)
                {
                    var prior = await ReleasedBomBaselineAsync(pendingPackage.ProjectId, kind, cancellationToken);
                    var current = await ReadCurrentBomAsync(pendingPackage.ProjectId, kind, cancellationToken);
                    var baseline = BomSummaryProjection.BaselineForSelectedTotals(prior.Items, current, owners, pendingPackage.ConfirmedRemovedBomItemIds);
                    var obsolete = prior.Items.Select(row => row.Id).Except(baseline.Select(row => row.Id)).ToHashSet();
                    if (frozen.Any(row => obsolete.Contains(row.Id)))
                        throw new PdmConflictException("审批快照重复计入了已合并的BOM数量。请撤回审批，重新保存草稿，核对变更数量后再送审。");
                }
            }
            await EnsureReleaseMaterialRelationsAsync(pendingPackage, cancellationToken);
            await ValidateReleaseVersionsAsync(pendingPackage, cancellationToken);
        }
        if (decision == ApprovalDecision.Approved)
        {
            await RequireSetPreviewAsync(pendingPackage, cancellationToken);
            await CheckFrozenWorkingRowsAsync(pendingPackage, cancellationToken);
            if (IsSupplementScope(pendingPackage.Scope)) RequireSeparatePlannedOutsideReason(pendingPackage.ChangeReasonSelections);
            ReleaseDrawingReviewService.RequireComplete(pendingPackage, activeNode, actor);
            if (pendingPackage.ApprovalTasks.All(task => task.Id == activeNode.Id || task.Decision == ApprovalDecision.Approved))
            {
                if (historyProtection is not null) await historyProtection.CheckReleaseAsync(pendingPackage, cancellationToken);
                if (pendingPackage.Scope == ReleaseScope.PlannedOutsidePurchase)
                    await CheckOutsideMasterStatusAsync(pendingPackage, cancellationToken);
                else
                    await RequireNonStandardReleaseMaterialReadinessAsync(NonStandardReleaseMaterialRows(pendingPackage), cancellationToken);
            }
        }
        if (decision == ApprovalDecision.Approved && pendingPackage.DrawingReview is null
            && (pendingPackage.Scope == ReleaseScope.LegacyCombined
                || IsNonStandardScope(pendingPackage.Scope)))
            await EnsureNonStandardDrawingReviewReadyAsync(
                pendingPackage.ProjectId,
                pendingPackage.NonStandardBomSnapshot,
                cancellationToken,
                pendingPackage.Scope == ReleaseScope.NonStandardSupplement ? pendingPackage.SelectedBomItemIds : null,
                pendingPackage.VersionBindings, IsDrawingBomRelease(pendingPackage.Scope));
        var reviewEvidence = decision == ApprovalDecision.Approved && releaseReviews != null
            ? await releaseReviews.RequireNodeAsync(pendingPackage, taskId, actor, cancellationToken) : null;
        var package = await repository.DecideApprovalAsync(taskId, actor, decision, comment, emergencySubstitute, emergencyReason, cancellationToken, businessNote);
        var evidence = reviewEvidence == null ? "" :
            $"；开始审核 {reviewEvidence.StartedAt:O}；有效时长 {reviewEvidence.ElapsedMs} 毫秒；完成 {reviewEvidence.Seen}/{reviewEvidence.Total}；审核版本 {reviewEvidence.Revision}";
        var auditDetail = emergencySubstitute && !string.IsNullOrWhiteSpace(emergencyReason) ? $"{decision}；原因：{emergencyReason}" : decision.ToString();
        await AuditAsync(actor, emergencySubstitute ? "approval.emergency-substitute" : "approval.decide", nameof(ApprovalTask), taskId.ToString(), auditDetail + evidence, cancellationToken);

        var completed = package.ApprovalTasks.First(task => task.Id == taskId);
        if (completed.Decision == ApprovalDecision.Approved)
            await ApprovalNodeCopies.NotifyAsync(repository, completed.Participants?.CopyOnApproval, package.ProjectId, package.Id, taskId,
                completed.StepName ?? "发布审批", completed.DecidedAt, cancellationToken);
        if (package.State != ReleasePackageState.Publishing)
        {
            if (!package.ApprovalTasks.Any(task => task.Id == taskId && task.Decision is null))
                await NotifyPendingReleaseApprovalAsync(package, false, cancellationToken);
            if (package.State == ReleasePackageState.Rejected)
            {
                await CreateReleaseRejectedNotificationsAsync(package, taskId, actor, comment, cancellationToken);
            }
            return package;
        }

        return publishImmediately
            ? await PublishApprovedPackageAsync(package, actor, cancellationToken)
            : package;

    }

    /// <summary>按本次选择、删除项及旧发布包冻结范围核对关联主料。</summary>
    private Task EnsureReleaseMaterialRelationsAsync(ReleasePackage package, CancellationToken ct)
    {
        if (materialRelationReleaseGuard is null || package.Scope is ReleaseScope.ElectricalDrawing or ReleaseScope.PlannedOutsidePurchase) return Task.CompletedTask;
        return materialRelationReleaseGuard.EnsureCompleteAsync(package.ProjectId, MaterialRelationService.ReleaseItemIds(package), ct);
    }

    /// <summary>审批通过后的发布动作（可重入）：发布目录幂等、正式版本为单个数据库事务，服务重启后可续跑。</summary>
    private async Task<ReleasePackage> PublishApprovedPackageAsync(ReleasePackage package, string actor, CancellationToken cancellationToken)
    {
        if (projectWorkGate is not null && (await projectWorkGate.ReadAsync([package.ProjectId], cancellationToken)).ContainsKey(package.ProjectId))
            return package;
        ReleasePublishingProgress.Set(package.Id, "读取项目配置");
        var project = await repository.FindProjectAsync(package.ProjectId, cancellationToken)
            ?? throw new PdmNotFoundException("发布包对应的项目不存在。 ");
        if (package.Scope == ReleaseScope.ElectricalDrawing)
            return await PublishElectricalDrawingReleaseAsync(package, project, actor, cancellationToken);
        if (ReleasePreviewPolicy.RequiresConversion(package) && package.PreviewAttempts >= ReleasePreviewService.MaxAttempts)
            return await RecordReleaseConversionFailureAsync(package, project, actor,
                package.PreviewError ?? "转图多次未完成，请检查转图服务器后重试。", package.PreviewAttempts, cancellationToken);
        ReleasePublication publication;
        IReadOnlyList<ReleasePreviewSource> previewSources = [];
        try
        {
            if (historyProtection is not null)
            {
                ReleasePublishingProgress.Set(package.Id, "核对历史项目 BOM 料号与 U9C 明细");
                await historyProtection.CheckReleaseAsync(package, cancellationToken);
            }
            await CheckFrozenWorkingRowsAsync(package, cancellationToken);
            if (package.Scope == ReleaseScope.PlannedOutsidePurchase)
                await CheckOutsideMasterStatusAsync(package, cancellationToken);
            MaterialCopyDelivery.RequireCoverage(package, package.PdfTitleBlockSnapshot, false);
            await EnsureReleaseMaterialRelationsAsync(package, cancellationToken);
            if (materialService is not null && (package.Scope == ReleaseScope.LegacyCombined || IsNonStandardScope(package.Scope)))
            {
                // 最终审批已保存；料号准备随后台发布续跑，逐行保存以支持中断恢复。
                ReleasePublishingProgress.Set(package.Id, "准备非标件料号");
                var materialItems = NonStandardReleaseMaterialRows(package);
                await RequireNonStandardReleaseMaterialReadinessAsync(materialItems, cancellationToken);
                var preparedItems = 0;
                foreach (var frozen in materialItems)
                {
                    var itemId = frozen.Id;
                    ReleasePublishingProgress.Set(package.Id, $"准备非标件料号 {++preparedItems}/{materialItems.Length} 项（第{frozen.Sequence}行）");
                    var item = await repository.FindBomItemAsync(package.ProjectId, itemId, cancellationToken);
                    if (item is not { Kind: BomKind.NonStandard }) throw new PdmConflictException("冻结非标件已删除或分类已变化，请核对发布范围。");
                    var linked = materialRepository is null ? null
                        : await materialRepository.FindMaterialBySourceBomItemAsync(itemId, cancellationToken);
                    if (!string.IsNullOrWhiteSpace(item.DrawingNumber) && linked is not null
                        && linked is { ApprovalStatus: MaterialApprovalStatus.Approved, IsArchived: false }
                        && string.Equals(item.DrawingNumber, linked.MaterialCode, StringComparison.OrdinalIgnoreCase)
                        && package.NonStandardBomSnapshot.Where(row => row.Id == itemId)
                            .All(row => string.Equals(row.DrawingNumber, linked.MaterialCode, StringComparison.OrdinalIgnoreCase))) continue;
                    var material = await materialService.PrepareApprovedReleaseMaterialAsync(package, item, actor, cancellationToken);
                    await ApplyMaterialCodeToBomCoreAsync(package.ProjectId, itemId, material.MaterialCode, actor, false, cancellationToken, package.Id);
                    package = await repository.ApplyReleasePackageMaterialCodesAsync(package.Id,
                        new Dictionary<Guid, string> { [itemId] = material.MaterialCode }, actor, cancellationToken);
                }
            }
            ReleasePublishingProgress.Set(package.Id, "读取转图源文件清单");
            previewSources = ReleasePreviewPolicy.RequiresConversion(package)
                ? await repository.ListReleasePreviewSourcesAsync(package.Id, cancellationToken)
                : [];
            ReleasePreviewService.RequireFrozenDrawings(package, previewSources);
            if (ReleasePreviewPolicy.DeliversFrozenDrawings(package) && !previewSources.Any(source => source.Kind == DocumentKind.Drawing))
                throw new PdmRuleException("非标件长交期发布缺少可以核实的冻结图纸。");
            ReleasePublishingProgress.Set(package.Id, "读取转图来源已完成，开始生成发布资料");
            if (previewSources.Any(source => source.Kind == DocumentKind.Drawing))
                await repository.MarkReleasePreviewStateAsync(package.Id, ReleasePreviewState.Running,
                    null, package.PreviewAttempts, timeProvider.GetUtcNow(), cancellationToken);
            publication = await publisher.PublishAsync(package, project, previewSources, cancellationToken);
            foreach (var drawing in package.PdfTitleBlockSnapshot?.Drawings.Where(entry => entry.Value.StrictMaterialCopy) ?? [])
                if (!publication.Previews.TryGetValue(drawing.Key, out var preview) || preview.Format != DocumentPreviewFormat.Pdf)
                    throw new PdmConflictException("复制件缺少经核验的生产图纸，禁止下发。");
        }
        catch (ReleaseConversionPendingException exception) when (exception.InnerException is PreviewServerUnavailableException)
        {
            return await repository.MarkReleasePreviewStateAsync(package.Id, ReleasePreviewState.WaitingForServer,
                exception.InnerException.Message, package.PreviewAttempts, timeProvider.GetUtcNow(), cancellationToken);
        }
        catch (ReleaseConversionPendingException exception)
        {
            var reason = exception.InnerException is TimeoutException
                ? "图纸转换超时，已结束本次尝试。请查看转图服务及文件处理记录。"
                : exception.InnerException?.Message ?? exception.Message;
            return await RecordReleaseConversionFailureAsync(package, project, actor, reason,
                package.PreviewAttempts + 1, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            await RecordPublishFailureAsync(package.Id, actor, exception, cancellationToken);
            throw;
        }

        var publishedAt = timeProvider.GetUtcNow();
        var publishedPath = publication.PublishedPath;
        var finalApprovalTask = package.ApprovalTasks.OrderBy(task => task.StepOrder).Last(task => task.Decision == ApprovalDecision.Approved);
        IReadOnlyList<DocumentVersion> releasedVersions;
        ReleasePublishingProgress.Set(package.Id, "登记正式图纸版本");
        try
        {
            releasedVersions = package.LocksDocuments
                ? await repository.PublishReleasePackageVersionsAsync(package.Id, finalApprovalTask.Id, actor, publication.Previews,
                    publication.FormalDrawings ?? new Dictionary<Guid, FormalDrawingSource>(), cancellationToken)
                : [];
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            await RecordPublishFailureAsync(package.Id, actor, exception, cancellationToken);
            throw;
        }
        // STEP belongs to the frozen model binding even when PDF title-block filling is disabled.
        if (publication.Previews.Count > 0 && (package.PdfTitleBlockSnapshot is { Enabled: true }
            || ReleasePreviewPolicy.DeliversFrozenDrawings(package)
            || package.VersionBindings?.Any(binding => !binding.Publish
                && publication.Previews.TryGetValue(binding.DocumentId, out var artifact)
                && artifact.Format == DocumentPreviewFormat.Step) == true))
            await repository.AttachReleasePreviewArtifactsAsync(package.Id, publication.Previews, cancellationToken);
        foreach (var version in releasedVersions)
        {
            await AuditAsync(actor, "document.version.publish", nameof(DocumentVersion), version.Id.ToString(), version.Revision.Display, cancellationToken);
        }
        if (package.CreatesManufacturingBaseline)
        {
            var baseline = await repository.MarkPublishedWithBomBaselineAsync(package, publishedPath, publishedAt, actor, cancellationToken);
            await AuditAsync(actor, "bom-baseline.publish", nameof(ManufacturingBomBaseline), baseline.Id.ToString(), $"{baseline.Label}:{baseline.ChangeNumber}:{baseline.EffectiveSerialFrom}-{baseline.EffectiveSerialTo ?? "以后"}", cancellationToken);
        }
        else
        {
            await repository.MarkPublishedAsync(package.Id, publishedPath, publishedAt, cancellationToken);
            if (IsLongLeadScope(package.Scope))
            {
                var outputKind = ReleaseScopeBomKind(package.Scope);
                var outputCount = PackageBomSnapshot(package, outputKind).Count;
                await AuditAsync(actor, "release-package.long-lead-output", nameof(ReleasePackage), package.Id.ToString(), $"{package.Number}；{BomKindLabel(outputKind)}{outputCount}项；待U9C接口消费", cancellationToken);
            }
            else if (package.Scope == ReleaseScope.PlannedOutsidePurchase)
                await AuditAsync(actor, "outside-purchase.published", nameof(ReleasePackage), package.Id.ToString(),
                    $"{package.Number}；计划外购买{package.SelectedBomItemIds.Count}项", cancellationToken);
            else
                await AuditAsync(actor, "release-package.long-lead-output", nameof(ReleasePackage), package.Id.ToString(), $"{package.Number}；标准件{package.StandardBomSnapshot.Count}项；待U9C接口消费", cancellationToken);
        }
        await AuditAsync(actor, "release-package.publish", nameof(ReleasePackage), package.Id.ToString(), publishedPath, cancellationToken);
        try { await ReleaseManagementNotifications.NotifyPublishedAsync(repository, package, project, publishedAt, cancellationToken); }
        catch (Exception error) when (error is not OperationCanceledException)
        { await AuditAsync(actor, "release.management-notification.pending", nameof(ReleasePackage), package.Id.ToString(), "发布已生效，项目经理的结果摘要将在流程通知处理中补齐。", cancellationToken); }
        if (productionTrackingObserver is not null)
        {
            try { await productionTrackingObserver.PublishedAsync(package.Id, cancellationToken); }
            catch (Exception error) when (error is not OperationCanceledException)
            { await AuditAsync(actor, "production.tracking.pending", nameof(ReleasePackage), package.Id.ToString(), "发布已生效，制造跟踪记录将在制造中心打开时自动补齐。", cancellationToken); }
        }
        if (releaseDeliveryObserver is not null)
        {
            try { await releaseDeliveryObserver.PublishedAsync(package.Id, cancellationToken); }
            catch (Exception error) when (error is not OperationCanceledException)
            { await AuditAsync(actor, "release.delivery.pending", nameof(ReleasePackage), package.Id.ToString(), "发布已生效，执行状态与部门通知将在后台补齐。", cancellationToken); }
        }
        ReleasePublishingProgress.Set(package.Id, "发布已生效，处理计划、BOM料号和U9C后续同步");
        // 转图与发布解耦：转图未完成时发布照常生效，转图转为后台单独事项，结果单独反馈。
        if (ReleasePreviewPolicy.RequiresConversion(package) && previewSources.Count > 0)
        {
            var previewFailed = publication.PreviewError is not null;
            await repository.MarkReleasePreviewStateAsync(package.Id,
                previewFailed ? ReleasePreviewState.Pending : ReleasePreviewState.Succeeded,
                publication.PreviewError, 0, publishedAt, cancellationToken);
            if (previewFailed)
            {
                await AuditAsync(actor, "release-package.preview-pending", nameof(ReleasePackage), package.Id.ToString(),
                    $"{package.Number}；发布已完成，转图转为后台单独重试：{publication.PreviewError}", cancellationToken);
                await CreateReleasePreviewNotificationsAsync(package, project,
                    "发布已完成，图纸转换转为后台重试",
                    $"发布不受影响；STEP/PDF 生成失败已转为后台单独事项，成功或最终失败后会再通知。原因：{publication.PreviewError}",
                    cancellationToken);
            }
        }
        if (projectPlanningService is not null)
        {
            try { await projectPlanningService.SyncReleasedBomProgressAsync(project.Id, cancellationToken); }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (Exception exception)
            {
                await AuditAsync(actor, "project-plan.bom-release-failed", nameof(ReleasePackage), package.Id.ToString(),
                    $"BOM已正式发布，计划进度同步失败，将在后台重试：{exception.Message}", cancellationToken);
            }
        }
        var releasedKinds = BomHeaderService.ReleasedHeaderKinds(package);
        if (bomHeaderService is not null && releasedKinds.Length > 0)
        {
            var pendingHeaders = new List<MaterialCodeApplication>();
            var bomSubmitter = package.ApprovalTasks.OrderBy(task => task.StepOrder)
                .FirstOrDefault(task => task.Decision == ApprovalDecision.Approved && !string.IsNullOrWhiteSpace(task.DecisionBy))?.DecisionBy
                ?? actor;
            foreach (var approvedKind in releasedKinds)
            {
                try
                {
                    var generated = await bomHeaderService.EnsureApplicationsAfterBomApprovalAsync(project.Id, approvedKind, bomSubmitter, cancellationToken);
                    pendingHeaders.AddRange(generated.PendingHeaders);
                    await AuditAsync(actor, "bom.header.application.auto-trigger", nameof(ReleasePackage), package.Id.ToString(),
                        $"{approvedKind}BOM批准后自动生成料号：申请人{bomSubmitter}；新增{generated.GeneratedCount}项，后台审批排队{generated.QueuedApprovalCount}项，已存在{generated.ExistingCount}项。", cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception exception)
                {
                    await AuditAsync(actor, "bom.header.application.auto-trigger-failed", nameof(ReleasePackage), package.Id.ToString(),
                        $"{approvedKind}BOM已批准发布，但自动生成或排队同步BOM料号失败：{exception.Message}", cancellationToken);
                }
            }
            await bomHeaderService.ProcessQueuedHeadersAsync(pendingHeaders, cancellationToken);
        }
        if (approvalU9Automation is not null && releasedKinds.Length > 0)
        {
            try
            {
                var automation = await approvalU9Automation.ContinueAfterReleaseAsync(project.Id, actor, releasedKinds, cancellationToken);
                await AuditAsync(actor, "u9.bom-approval-automation", nameof(ReleasePackage), package.Id.ToString(),
                    $"BOM审核发布后自动同步：{automation.Stage}；{automation.Message}", cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                await AuditAsync(actor, "u9.bom-approval-automation-failed", nameof(ReleasePackage), package.Id.ToString(),
                    $"BOM已审核发布，但U9C子件自动同步失败：{exception.Message}", cancellationToken);
            }
        }
        // 归档失败保留正式发布结果，并排入生产资料补投放任务。
        if (releaseDeliveryArchive is not null)
        {
            try
            {
                var archived = await releaseDeliveryArchive.ArchiveAsync(package.Id, actor, cancellationToken);
                if (archived > 0)
                    await AuditAsync(actor, "release-package.delivery-archive", nameof(ReleasePackage), package.Id.ToString(),
                        $"{package.Number}；发布成品归档{archived}个文件", cancellationToken);
                await repository.ResolveUserNotificationsAsync([ReleasePreviewNotifications.Source(package.Id, "archive"), $"release-package:{package.Id:N}:archive"], timeProvider.GetUtcNow(), cancellationToken);
                await ReleaseManagementNotifications.ReconcileRiskAsync(repository, package.Id, timeProvider.GetUtcNow(), cancellationToken, archiveVerified: true);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                if (ReleasePreviewPolicy.RequiresConversion(package))
                    await repository.MarkReleasePreviewStateAsync(package.Id, ReleasePreviewState.Pending,
                        "发布成品归档被中断，已重新排队补登记。", 0, timeProvider.GetUtcNow(), CancellationToken.None);
                throw;
            }
            catch (Exception exception)
            {
                await AuditAsync(actor, "release-package.delivery-archive-failed", nameof(ReleasePackage), package.Id.ToString(),
                    $"{package.Number}；发布成品归档失败：{exception.Message}", CancellationToken.None);
                await CreateReleasePreviewNotificationsAsync(package, project, "发布资料归档未完成",
                    "BOM及发布资料归档异常，请联系管理员检查归档目录与读写权限。", CancellationToken.None, "archive");
            }
        }
        await ReleaseManagementNotifications.ReconcileRiskAsync(repository, package.Id, timeProvider.GetUtcNow(), cancellationToken, archiveVerified: releaseDeliveryArchive is null);
        return (await repository.FindReleasePackageAsync(package.Id, cancellationToken))!;
    }

    /// <summary>服务重启后自动续跑被中断的发布：把停留在“发布中”的发布包按同一发布动作跑完。</summary>
    public async Task<ReleasePackage> ResumePublishAsync(Guid releasePackageId, CancellationToken cancellationToken)
    {
        var package = await repository.FindReleasePackageAsync(releasePackageId, cancellationToken)
            ?? throw new PdmNotFoundException("发布包不存在。");
        if (package.State != ReleasePackageState.Publishing || ReleasePreviewPolicy.RequiresConversion(package) && package.PreviewState == ReleasePreviewState.Failed) return package;
        var approver = package.ApprovalTasks.OrderBy(task => task.StepOrder).LastOrDefault(task => task.Decision == ApprovalDecision.Approved)?.DecisionBy ?? "system";
        return await PublishApprovedPackageAsync(package, approver, cancellationToken);
    }

    private async Task RecordPublishFailureAsync(Guid packageId, string actor, Exception exception, CancellationToken ct)
    {
        var detail = $"失败环节：{ReleasePublishingProgress.Phase(packageId)}。{exception.Message}";
        await repository.MarkPublishFailedAsync(packageId, detail, ct);
        await AuditAsync(actor, "release-package.publish-failed", nameof(ReleasePackage), packageId.ToString(), detail, ct);
    }

    private async Task<ReleasePackage> RecordReleaseConversionFailureAsync(ReleasePackage package, Project project,
        string actor, string error, int attempts, CancellationToken cancellationToken)
    {
        var exhausted = attempts >= ReleasePreviewService.MaxAttempts;
        var saved = await repository.MarkReleasePreviewStateAsync(package.Id,
            exhausted ? ReleasePreviewState.Failed : ReleasePreviewState.Pending, error, attempts, timeProvider.GetUtcNow(), cancellationToken);
        await AuditAsync(actor, exhausted ? "release-package.conversion.failed" : "release-package.conversion.pending",
            nameof(ReleasePackage), package.Id.ToString(), error, cancellationToken);
        if (exhausted)
            await CreateReleasePreviewNotificationsAsync(package, project, "图纸转换失败，自动重试已暂停",
                $"已连续{attempts}次未能生成正式源图。请检查转图服务器及SolidWorks启动状态，恢复后在发布面板重试转图，无需重新审批。", cancellationToken, "failed");
        ReleasePublishingProgress.Set(package.Id, exhausted ? "图纸转换失败，等待修复后手动重试" : "等待下一轮转图重试");
        return saved;
    }

    private static void ValidateCheckoutSettings(PdmSystemSettings settings)
    {
        if (settings.CheckoutHeartbeatSeconds is < 30 or > 600) throw new PdmRuleException("编辑心跳间隔必须为30到600秒。");
        if (settings.CheckoutLeaseMinutes is < 2 or > 60 || settings.CheckoutLeaseMinutes * 60 < settings.CheckoutHeartbeatSeconds * 2)
            throw new PdmRuleException("编辑租约必须为2到60分钟，且至少是心跳间隔的两倍。");
        if (settings.CheckoutOfflineGraceMinutes is < 5 or > 1440) throw new PdmRuleException("离线宽限必须为5到1440分钟。");
        if (settings.CheckoutIdleReleaseMinutes is < 5 or > 1440 || settings.CheckoutReleaseCountdownSeconds is < 30 or > 300)
            throw new PdmRuleException("闲置释放等待须为5到1440分钟，倒计时须为30到300秒。");
        if (settings.CheckoutForceReleaseHours is < 24 or > 720) throw new PdmRuleException("长期离线自动回收须为24到720小时。");
        if (settings.CheckoutReminderHours < 1 || settings.CheckoutStrongReminderHours <= settings.CheckoutReminderHours || settings.CheckoutStrongReminderHours > 720)
            throw new PdmRuleException("旧版提醒和强提醒时间须依次增大，且不超过720小时。");
        if (settings.CheckoutOverdueHours is < 1 or > 720 || settings.CheckoutOverdueReleaseGraceHours is < 1 or > 720)
            throw new PdmRuleException("占用超时提醒和提醒后自动释放的等待时间均须为1到720小时。");
    }

    private static EditLockAttentionLevel AttentionLevel(TimeSpan elapsed, PdmSystemSettings settings) =>
        elapsed >= TimeSpan.FromHours(settings.CheckoutOverdueHours) ? EditLockAttentionLevel.Overdue
        : EditLockAttentionLevel.Normal;

    private async Task<BomGenerationResult> GenerateMechanicalBomFromSnapshotAsync(
        Guid projectId,
        CadReferenceSnapshot snapshot,
        string actor,
        CancellationToken cancellationToken,
        bool apply,
        bool preserveManualOverrides = true)
    {
        try
        {
            return await GenerateMechanicalBomFromSnapshotCoreAsync(projectId, snapshot, actor, cancellationToken,
                apply, preserveManualOverrides, batchReadSourceProperties: false);
        }
        catch (ArchiveBomDeferredException) when (apply)
        {
            // 计算完成到提交之间有新审批进来，重新读取一次，不沿用已过期的工作行。
            return await GenerateMechanicalBomFromSnapshotCoreAsync(projectId, snapshot, actor, cancellationToken,
                apply, preserveManualOverrides, batchReadSourceProperties: false);
        }
    }

    private async Task<BomGenerationResult> GenerateMechanicalBomFromSnapshotCoreAsync(
        Guid projectId,
        CadReferenceSnapshot snapshot,
        string actor,
        CancellationToken cancellationToken,
        bool apply,
        bool preserveManualOverrides,
        bool batchReadSourceProperties,
        ArchiveBomSource? archiveSource = null)
    {
        // An incomplete index may add confirmed sources, but cannot prove that an
        // existing material or quantity disappeared. Full reconciliation waits.
        var partialStructure = snapshot.Root.HasPendingStructureIndex;
        var settings = await repository.GetSystemSettingsAsync(cancellationToken);
        var documents = (await repository.ListDocumentsAsync(projectId, cancellationToken)).ToDictionary(item => item.Id);
        Task<IReadOnlyList<BomItem>> ReadBom(BomKind kind) => batchReadSourceProperties
            ? repository.GetBomItemsForUpdateAsync(projectId, kind, cancellationToken)
            : repository.GetBomAsync(projectId, kind, cancellationToken);
        // 后台仅重算机械清单，不将电气件的旧值带回事务。
        var electrical = archiveSource is null ? (await ReadBom(BomKind.Electrical)).ToArray() : Array.Empty<BomItem>();
        if (apply) archiveSource ??= await repository.ReadArchiveBomSourceAsync(projectId, cancellationToken);
        var existing = archiveSource?.Items ?? (await ReadBom(BomKind.Standard))
            .Concat(await ReadBom(BomKind.NonStandard))
            .Concat(await ReadBom(BomKind.Unclassified))
            .Concat(await ReadBom(BomKind.Virtual))
            .Concat(await ReadBom(BomKind.ComponentDrawing))
            .ToArray();
        var sourceProperties = batchReadSourceProperties
            ? await ReadMechanicalSourcePropertiesAsync(snapshot, documents, cancellationToken)
            : null;
        var sourceCache = new Dictionary<(Guid, string), (PdmDocument Document, BomSourceVersionProperties? Version)>();
        var existingByDocument = existing.ToLookup(item => item.SourceDocumentId);
        var existingById = existing.ToDictionary(item => item.Id);
        IReadOnlyList<BomVersion>? releasedCodeVersions = null;
        var candidates = new List<BomItem>();
        var contained = new Dictionary<Guid, string>();
        var existingSources = new MechanicalSourceIndex(existing);
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var branch = new HashSet<(Guid, string)>();
        var classificationProperty = BomPropertyMappingCatalog.SolidWorksProperty(settings, "kind", "物料分类");
        var virtualCount = 0;
        var reconciliationTime = timeProvider.GetUtcNow();

        async Task<(PdmDocument Document, BomSourceVersionProperties? Version)?> SourceAsync(DocumentReferenceNode node)
        {
            var documentId = node.DocumentId;
            if (!documentId.HasValue || !documents.TryGetValue(documentId.Value, out var document)) return null;
            var key = (documentId.Value, node.Revision?.Display ?? "");
            if (sourceCache.TryGetValue(key, out var cached)) return cached;
            IEnumerable<BomSourceVersionProperties> history = sourceProperties is null
                ? (await repository.ListDocumentVersionsAsync(documentId.Value, cancellationToken)).Select(BomSourceVersionProperties.From)
                : sourceProperties[documentId.Value];
            var latest = BomSourceVersion(node, history, partialStructure);
            var result = (document, latest);
            sourceCache[key] = result;
            return result;
        }

        async Task VisitAsync(DocumentReferenceNode node, decimal parentQuantity, string? parentDrawingNumber)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (MechanicalBomRules.Skip(node)) return;
            if (!string.IsNullOrWhiteSpace(node.InstancePath) && !visited.Add(node.InstancePath)) return;
            var assemblyKey = (node.DocumentId.GetValueOrDefault(), node.Configuration);
            var isAssembly = node.Kind == DocumentKind.Assembly && node.DocumentId.HasValue;
            if (isAssembly && !branch.Add(assemblyKey)) return;
            var quantity = parentQuantity * Math.Max(node.Quantity, 1);

            var source = await SourceAsync(node);
            if (partialStructure && source?.Version is null)
            {
                if (isAssembly) branch.Remove(assemblyKey);
                return;
            }
            var properties = source?.Version?.PropertySnapshot;
            var currentDrawingNumber = source.HasValue
                ? PropertyValue(properties, node.Configuration, settings.BomDrawingNumberProperty) ?? string.Empty
                : parentDrawingNumber;
            var classification = PropertyValue(properties, node.Configuration, classificationProperty);
            var kind = MechanicalBomRules.Kind(node, classification);
            var previous = source.HasValue ? SourceRow(node, existingSources.For(node)) : null;
            var hasManualClassification = node.Status != ReferenceNodeStatus.Virtual && HasManualKind(previous);
            // 原始属性仍供对账，所有入口按同一有效分类判断是否继续展开。
            var effectiveKind = hasManualClassification ? previous!.Kind : kind;
            if (effectiveKind == BomKind.Virtual) virtualCount++;

            if (source.HasValue)
            {
                var (document, version) = source!.Value;
                var resolvedKind = (preserveManualOverrides ? effectiveKind : kind) ?? BomKind.Unclassified;
                var drawingNumber = currentDrawingNumber ?? string.Empty;
                // 非标件料号由PLM分配，旧CAD中的空属性不能清除已确认的关联。
                if (preserveManualOverrides && resolvedKind == BomKind.NonStandard
                    && string.IsNullOrWhiteSpace(drawingNumber) && previous is not null)
                {
                    drawingNumber = previous.DrawingNumber;
                    if (string.IsNullOrWhiteSpace(drawingNumber) && !previous.IsManuallyOverridden)
                    {
                        releasedCodeVersions ??= await repository.ListBomVersionsAsync(projectId, BomKind.NonStandard, cancellationToken);
                        var baseline = releasedCodeVersions.Where(version => version.State == BomVersionState.Released)
                            .OrderByDescending(version => version.VersionNumber).FirstOrDefault();
                        var releasedItem = baseline?.Items.FirstOrDefault(item => item.Id == previous.Id
                            && SameBomSource(document.Id, node.Configuration, node.InstancePath, item));
                        drawingNumber = releasedItem?.DrawingNumber ?? drawingNumber;
                    }
                }
                var name = PropertyValue(properties, node.Configuration, settings.BomNameProperty)
                    ?? string.Empty;
                var remark = PropertyValue(properties, node.Configuration, settings.BomDescriptionProperty);
                var brand = PropertyValue(properties, node.Configuration, settings.BomBrandProperty);
                var material = PropertyValue(properties, node.Configuration, settings.BomMaterialProperty);
                var specification = PropertyValue(properties, node.Configuration, settings.BomSpecificationProperty);
                var unit = PropertyValue(properties, node.Configuration, settings.BomUnitProperty) ?? "个";
                if (!U9UnitCatalog.TryNormalizeBomUnit(unit, out var unitCode))
                {
                    // 非采购节点仅保留原始单位供核对；部件图和虚拟件不产生独立采购需求。
                    if (effectiveKind is BomKind.ComponentDrawing or BomKind.Virtual)
                        unitCode = unit;
                    else
                        throw new ArchiveBomUnitException(ArchiveBomUnitWait.Create(snapshot, document, version!,
                            node.Configuration, settings.BomUnitProperty, unit));
                }
                var surfaceTreatment = PropertyValue(properties, node.Configuration, settings.BomSurfaceTreatmentProperty);
                var heatTreatment = PropertyValue(properties, node.Configuration, BomPropertyMappingCatalog.SolidWorksProperty(settings, "heatTreatment", "热处理"));
                var weight = PropertyValue(properties, node.Configuration, settings.BomWeightProperty);
                var wearPart = PropertyValue(properties, node.Configuration, BomPropertyMappingCatalog.SolidWorksProperty(settings, "wearPart", "易损件"));
                var revision = version?.Revision.Display ?? document.Revision.Display;
                var reconciliationStatus = previous?.ReconciliationStatus;
                var reconciliationNote = previous?.ReconciliationNote;
                var reconciliationUpdatedBy = previous?.ReconciliationUpdatedBy;
                var reconciliationUpdatedAt = previous?.ReconciliationUpdatedAt;
                if (!kind.HasValue && !(preserveManualOverrides && hasManualClassification))
                {
                    reconciliationStatus = ReconcilePendingClassification;
                    reconciliationNote = "图档源数据缺少有效分类，请核对后选择标准件、非标件、虚拟件或部件图。";
                    reconciliationUpdatedBy = actor;
                    reconciliationUpdatedAt = reconciliationTime;
                }
                else if (!kind.HasValue)
                {
                    if (!string.Equals(reconciliationStatus, ReconcileManuallyClassified, StringComparison.Ordinal))
                    {
                        reconciliationStatus = ReconcileManuallyClassified;
                        reconciliationNote = $"图档源数据未填写有效分类，继续沿用人工分类：{BomKindLabel(resolvedKind)}。";
                        reconciliationUpdatedBy = actor;
                        reconciliationUpdatedAt = reconciliationTime;
                    }
                }
                else if (previous is null)
                {
                    reconciliationStatus = ReconcileAutoAdded;
                    reconciliationNote = resolvedKind is BomKind.Virtual or BomKind.ComponentDrawing
                        ? $"图档源数据新增，已识别为{BomKindLabel(resolvedKind)}，仅保留在源数据中。"
                        : $"图档源数据新增，已根据物料分类自动进入{BomName(resolvedKind)}。";
                    reconciliationUpdatedBy = actor;
                    reconciliationUpdatedAt = reconciliationTime;
                }
                else if (previous.IsPendingRemoval || previous.IsManualUnmatched
                    || previous.ReconciliationStatus is PendingAssemblyClassification or AssemblyQuantityMismatch)
                {
                    reconciliationStatus = ReconcileRestored;
                    reconciliationNote = resolvedKind is BomKind.Virtual or BomKind.ComponentDrawing
                        ? $"图档源数据中已重新出现，已恢复为仅保留在源数据中的{BomKindLabel(resolvedKind)}。"
                        : $"图档源数据中已重新出现，已恢复到{BomName(resolvedKind)}。";
                    reconciliationUpdatedBy = actor;
                    reconciliationUpdatedAt = reconciliationTime;
                }
                else if (previous.IsPendingClassification || previous.Kind != resolvedKind)
                {
                    reconciliationStatus = ReconcileClassificationChanged;
                    reconciliationNote = previous.IsPendingClassification
                        ? resolvedKind is BomKind.Virtual or BomKind.ComponentDrawing
                            ? $"图档源数据已补充分类，已识别为{BomKindLabel(resolvedKind)}，仅保留在源数据中。"
                            : $"图档源数据已补充分类，已自动进入{BomName(resolvedKind)}。"
                        : resolvedKind is BomKind.Virtual or BomKind.ComponentDrawing
                            ? $"图档源数据分类由{BomKindLabel(previous.Kind)}变更为{BomKindLabel(resolvedKind)}，已移出维护BOM。"
                            : $"图档源数据分类由{BomKindLabel(previous.Kind)}变更为{BomKindLabel(resolvedKind)}，已自动迁移。";
                    reconciliationUpdatedBy = actor;
                    reconciliationUpdatedAt = reconciliationTime;
                }
                var candidate = new BomItem(Guid.NewGuid(), projectId, resolvedKind, 0, drawingNumber.Trim(), name.Trim(), quantity, unitCode, NullIfWhiteSpace(material), NullIfWhiteSpace(specification), revision, false)
                {
                    Remark = NullIfWhiteSpace(remark),
                    Brand = NullIfWhiteSpace(brand),
                    SurfaceTreatment = NullIfWhiteSpace(surfaceTreatment),
                    HeatTreatment = NullIfWhiteSpace(heatTreatment),
                    Weight = NullIfWhiteSpace(weight),
                    IsWearPart = BomPropertyMappingCatalog.IsWearPartValue(wearPart),
                    SourceDocumentId = document.Id,
                    SourceConfiguration = NullIfWhiteSpace(node.Configuration),
                    SourceInstancePath = NullIfWhiteSpace(node.InstancePath),
                    ParentDrawingNumber = NullIfWhiteSpace(parentDrawingNumber),
                    Source = "Auto",
                    IsPendingClassification = !kind.HasValue && !(preserveManualOverrides && hasManualClassification),
                    ReconciliationStatus = reconciliationStatus,
                    ReconciliationNote = reconciliationNote,
                    ReconciliationUpdatedBy = reconciliationUpdatedBy,
                    ReconciliationUpdatedAt = reconciliationUpdatedAt
                };
                if (preserveManualOverrides && previous?.IsManuallyOverridden == true)
                {
                    // 汇总维护行在下方保留独立总数，图档结构数量仅用于来源对照。
                    var differences = SourceDataDifferences(previous, candidate)
                        .Where(difference => !string.Equals(difference, "数量", StringComparison.Ordinal))
                        .ToList();
                    var sourceKind = kind ?? BomKind.Unclassified;
                    if (previous.Kind != sourceKind && !differences.Contains("物料分类", StringComparer.Ordinal))
                        differences.Insert(0, "物料分类");
                    if (differences.Count > 0)
                    {
                        candidate = candidate with
                        {
                            ReconciliationStatus = "ManualOverrideMismatch",
                            ReconciliationNote = $"BOM维护值与最新图档源数据不一致：{string.Join('、', differences)}。",
                            ReconciliationUpdatedBy = actor,
                            ReconciliationUpdatedAt = reconciliationTime
                        };
                    }
                    else if (string.Equals(previous.ReconciliationStatus, "ManualOverrideMismatch", StringComparison.Ordinal))
                    {
                        candidate = candidate with
                        {
                            ReconciliationStatus = "SourceMatched",
                            ReconciliationNote = "BOM维护值已与最新图档源数据一致。",
                            ReconciliationUpdatedBy = actor,
                            ReconciliationUpdatedAt = reconciliationTime
                        };
                    }
                }
                candidates.Add(candidate with
                {
                    IsComplete = (kind.HasValue || preserveManualOverrides && hasManualClassification)
                        && HasRequiredBomValues(candidate, resolvedKind, settings.ValidationRules)
                });
            }

            if (!isAssembly) return;
            if (MechanicalBomRules.StopAt(effectiveKind))
            {
                // 只追踪旧行以便对账，不读取内部物料属性，也不影响同图档在其他分支的用量。
                if (!partialStructure && existing.Length > 0)
                    foreach (var child in node.Children.SelectMany(FlattenOpenNodes))
                        if (child.DocumentId is Guid id)
                            foreach (var row in existingSources.For(child))
                                if (SameBomSource(id, child.Configuration, child.InstancePath, row))
                                    contained[row.Id] = effectiveKind.HasValue ? InsideWholeAssembly : PendingAssemblyClassification;
            }
            else
                foreach (var child in node.Children)
                    await VisitAsync(child, quantity, currentDrawingNumber);
            branch.Remove(assemblyKey);
        }

        foreach (var root in ProjectReferenceForest.Roots(snapshot))
            await VisitAsync(root, 1, null);
        var generated = candidates
            .GroupBy(item => $"{item.Kind}|{BomSourceKey(item)}", StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First() with { Quantity = group.Sum(item => item.Quantity) })
            .ToArray();
        var matchedIds = new HashSet<Guid>();
        var merged = new List<BomItem>();
        var summaryRows = preserveManualOverrides ? existing.Where(IsSummary).ToArray() : [];
        var summaryKeys = summaryRows.Where(row => row.Kind is BomKind.Standard or BomKind.NonStandard)
            .Select(QuantityGroup).ToHashSet(StringComparer.OrdinalIgnoreCase);
        bool Controlled(BomItem item) => summaryKeys.Count > 0 && item.Kind is BomKind.Standard or BomKind.NonStandard
            && summaryKeys.Contains(QuantityGroup(item));
        foreach (var item in generated)
        {
            var previous = existingSources.For(item).FirstOrDefault(candidate => !matchedIds.Contains(candidate.Id) && SameBomSource(item, candidate));
            var controlled = preserveManualOverrides && previous is not null && IsSummary(previous);
            if (Controlled(item) && previous is null) continue;
            if (previous is not null) matchedIds.Add(previous.Id);
            if (partialStructure && previous is not null) { merged.Add(previous); continue; }
            // A changed occurrence path can be an incomplete index, rather than a
            // newly added instance. Do not duplicate an existing document/config.
            if (partialStructure && existingByDocument[item.SourceDocumentId].Any(candidate =>
                string.Equals(candidate.SourceConfiguration, item.SourceConfiguration, StringComparison.OrdinalIgnoreCase))) continue;
            var next=preserveManualOverrides && previous?.IsManuallyOverridden == true
                ? previous with
                {
                    Kind = item.Kind,
                    Quantity = item.Quantity,
                    Revision = item.Revision,
                    SourceInstancePath = item.SourceInstancePath,
                    ParentDrawingNumber = item.ParentDrawingNumber,
                    IsWearPart = item.IsWearPart,
                    IsPendingRemoval = false,
                    IsPendingClassification = item.IsPendingClassification,
                    IsManualUnmatched = false,
                    ReconciliationStatus = item.ReconciliationStatus,
                    ReconciliationNote = item.ReconciliationNote,
                    ReconciliationUpdatedBy = item.ReconciliationUpdatedBy,
                    ReconciliationUpdatedAt = item.ReconciliationUpdatedAt
                }
                : item with
                {
                    Id = previous?.Id ?? item.Id,
                    ReleaseTrackingId = previous?.ReleaseTrackingId ?? item.ReleaseTrackingId,
                    IsManuallyOverridden = preserveManualOverrides && previous?.IsManuallyOverridden == true,
                    IsManuallyExcluded = preserveManualOverrides && previous?.IsManuallyExcluded == true,
                    IsReleaseExcluded = preserveManualOverrides && previous?.IsReleaseExcluded == true,
                    ReleaseExclusionReason = preserveManualOverrides ? previous?.ReleaseExclusionReason : null,
                    DeletedAt = preserveManualOverrides ? previous?.DeletedAt : null,
                    DeletedBy = preserveManualOverrides ? previous?.DeletedBy : null,
                    DeleteReason = preserveManualOverrides ? previous?.DeleteReason : null,
                    PropertyWritebackStatus = preserveManualOverrides ? previous?.PropertyWritebackStatus : null
                };
            merged.Add(controlled && previous is not null?next with {Quantity=previous.Quantity,IsSummaryQuantity=true,IsManuallyRetained=true}:next);
        }
        merged.AddRange(existing.Where(item => !matchedIds.Contains(item.Id)).Select(item =>
            partialStructure || item.CopiedFromBomItemId.HasValue ? item : preserveManualOverrides && IsSummary(item) ? item with { IsSummaryQuantity = true, IsManuallyRetained = true, IsPendingRemoval = false, IsManualUnmatched = false }
                : contained.TryGetValue(item.Id, out var status) && !item.IsManuallyExcluded
                ? item with
                {
                    IsPendingRemoval = true,
                    IsComplete = false,
                    ReconciliationStatus = status,
                    ReconciliationNote = status == PendingAssemblyClassification
                        ? "上级装配体待分类，暂不计入独立需求。请先核对上级分类。"
                        : "该实例已包含在整件或虚拟件中，不再独立下单。同一物料在其他分支的需求保留。",
                    ReconciliationUpdatedBy = actor,
                    ReconciliationUpdatedAt = reconciliationTime
                }
                : item.Source == "Auto"
                ? item with
                {
                    IsPendingRemoval = true,
                    IsComplete = false,
                    ReconciliationStatus = ReconcilePendingRemoval,
                    ReconciliationNote = "最新图档源数据中已不存在，等待确认删除或人工保留。",
                    ReconciliationUpdatedBy = actor,
                    ReconciliationUpdatedAt = reconciliationTime
                }
                : item.IsManuallyExcluded || item.IsManuallyRetained ? item : item with
                {
                    IsManualUnmatched = true,
                    IsComplete = false,
                    ReconciliationStatus = ReconcileManualUnmatched,
                    ReconciliationNote = "BOM中存在，但最新图档源数据中无对应项，等待确认删除或人工保留。",
                    ReconciliationUpdatedBy = actor,
                    ReconciliationUpdatedAt = reconciliationTime
                }));
        merged = MarkManualSourceDuplicates(merged, generated, actor, reconciliationTime).ToList();
        if (partialStructure) merged = merged.Select(item => existingById.GetValueOrDefault(item.Id) ?? item).ToList();
        var unclassifiedCount = merged.Count(item => item.IsPendingClassification && !item.IsManuallyExcluded && !item.IsPendingRemoval);

        BomItem[] PrepareKind(IEnumerable<BomItem> items, BomKind kind)
        {
            if (partialStructure)
            {
                var next = existing.Where(item => item.Kind == kind).Select(item => item.Sequence).DefaultIfEmpty(0).Max();
                return items.Where(item => item.Kind == kind).Select(item => existingById.ContainsKey(item.Id)
                    ? item : item with { Sequence = ++next }).ToArray();
            }
            return items
            .Where(item => item.Kind == kind)
            .OrderBy(item => item.IsManuallyExcluded)
            .ThenBy(item => item.IsPendingRemoval)
            .ThenBy(item => item.DrawingNumber, StringComparer.OrdinalIgnoreCase)
            .Select((item, index) => item with { Sequence = index + 1 })
            .ToArray();
        }

        var standard = PrepareKind(merged, BomKind.Standard);
        var nonStandard = PrepareKind(merged, BomKind.NonStandard);
        var unclassified = PrepareKind(merged, BomKind.Unclassified);
        var virtualItems = PrepareKind(merged, BomKind.Virtual);
        var componentDrawingItems = PrepareKind(merged, BomKind.ComponentDrawing);
        virtualCount = Math.Max(virtualCount, virtualItems.Count(item => !item.IsPendingRemoval && !item.IsManuallyExcluded));
        var pendingRemovalCount = merged.Count(item => item.IsPendingRemoval && !item.IsManuallyExcluded);
        var manualUnmatchedCount = merged.Count(item => item.IsManualUnmatched && !item.IsManuallyExcluded);
        if (materialRepository is not null)
        {
            var materialCodes = standard
                .Where(item => !item.IsPendingRemoval && !item.IsManuallyExcluded && !string.IsNullOrWhiteSpace(item.DrawingNumber))
                .Select(item => item.DrawingNumber.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            var materialGroups = (await materialRepository.FindMaterialsByCodesAsync(materialCodes, cancellationToken))
                .GroupBy(item => item.MaterialCode.Trim(), StringComparer.OrdinalIgnoreCase)
                .ToArray();
            var duplicateCodes = materialGroups
                .Where(group => group.Skip(1).Any())
                .Select(group => group.Key)
                .OrderBy(code => code, StringComparer.OrdinalIgnoreCase)
                .ToArray();
            if (duplicateCodes.Length > 0)
                throw new PdmConflictException($"料品主档存在重复物料编码：{string.Join('、', duplicateCodes)}，无法保证物料号、型号、品牌一一对应，已取消BOM对账。");
            var materialByCode = materialGroups
                .ToDictionary(group => group.Key, group => group.Single(), StringComparer.OrdinalIgnoreCase);
            var sourceIndex = new MechanicalSourceIndex(generated);
            standard = standard.Select(item =>
            {
                if (partialStructure && existingById.ContainsKey(item.Id)) return item;
                if (item.IsPendingRemoval || item.IsManuallyExcluded || item.ReconciliationStatus == PendingAssemblyClassification) return item;
                var source = sourceIndex.For(item).FirstOrDefault(candidate => SameBomSource(candidate, item));
                materialByCode.TryGetValue(item.DrawingNumber.Trim(), out var material);
                if (preserveManualOverrides && source is not null)
                {
                    var filled = FillStandardFromMaster(item, source, material);
                    if (!ReferenceEquals(item, filled))
                        item = filled with { IsComplete = HasRequiredBomValues(filled, filled.Kind, settings.ValidationRules) };
                }
                var differences = source is null ? [] : SourceDataDifferences(item, source).ToList();
                differences.AddRange(MaterialService.StandardBomMaterialMasterDifferenceFields(item, material));
                differences = differences.Distinct(StringComparer.Ordinal).ToList();
                if (differences.Count > 0)
                {
                    return item with
                    {
                        ReconciliationStatus = "ManualOverrideMismatch",
                        ReconciliationNote = $"BOM维护值与最新图档源数据或料品主档不一致：{string.Join('、', differences)}。",
                        ReconciliationUpdatedBy = actor,
                        ReconciliationUpdatedAt = reconciliationTime
                    };
                }
                return string.Equals(item.ReconciliationStatus, "ManualOverrideMismatch", StringComparison.Ordinal)
                    ? item with
                    {
                        ReconciliationStatus = "SourceMatched",
                        ReconciliationNote = "BOM维护值与可用对账数据一致。",
                        ReconciliationUpdatedBy = actor,
                        ReconciliationUpdatedAt = reconciliationTime
                    }
                    : item;
            }).ToArray();
        }
        if (!partialStructure && preserveManualOverrides)
            TrackSourceQuantities(standard, nonStandard, generated, existing, actor, reconciliationTime);
        ArchiveBomReleaseWait? releaseWait = null;
        // 纯来源查询和手工改装配体分类各有独立用途，前者需原始数据，后者必须整笔校验。
        if (preserveManualOverrides && (apply || !batchReadSourceProperties))
        {
            var active = await repository.ListActiveBomLocksAsync(projectId, cancellationToken);
            if (active.Any(entry => entry.Covers(BomKind.Standard) || entry.Covers(BomKind.NonStandard)))
            {
                var (rows, wait) = PreserveReviewRows(snapshot, existingSources, existingById,
                    [.. standard, .. nonStandard, .. unclassified, .. virtualItems, .. componentDrawingItems], active, apply);
                releaseWait = wait;
                var groups = rows.ToLookup(row => row.Kind);
                standard = groups[BomKind.Standard].ToArray();
                nonStandard = groups[BomKind.NonStandard].ToArray();
                unclassified = groups[BomKind.Unclassified].ToArray();
                virtualItems = groups[BomKind.Virtual].ToArray();
                componentDrawingItems = groups[BomKind.ComponentDrawing].ToArray();
                virtualCount = virtualItems.Count(item => !item.IsPendingRemoval && !item.IsManuallyExcluded);
                unclassifiedCount = rows.Count(item => item.IsPendingClassification && !item.IsManuallyExcluded && !item.IsPendingRemoval);
                pendingRemovalCount = rows.Count(item => item.IsPendingRemoval && !item.IsManuallyExcluded);
                manualUnmatchedCount = rows.Count(item => item.IsManualUnmatched && !item.IsManuallyExcluded);
            }
        }
        if (apply)
        {
            static ArchiveBomDraft Draft(BomKind kind, BomItem[] rows) =>
                new(kind, rows.Where(IsPublishableBomItem).ToArray(), rows.Any(item => !item.IsPendingRemoval && !item.IsManuallyExcluded));
            ArchiveBomDraft[] drafts = [Draft(BomKind.Standard, standard), Draft(BomKind.NonStandard, nonStandard)];
            var archive = new ArchiveBomWrite(snapshot.SnapshotId, archiveSource!, actor, drafts)
            {
                DeferredFollowup = releaseWait is not null && !batchReadSourceProperties
                    ? DeferredReconciliation(projectId, actor, releaseWait) : null
            };
            await repository.ApplyBomBatchAsync(projectId, standard, nonStandard, unclassified, electrical, virtualItems, componentDrawingItems,
                [], [], cancellationToken, archive: archive);
            await AuditAsync(actor, "bom.generate", nameof(BomItem), projectId.ToString(), $"标准件{standard.Length}；非标件{nonStandard.Length}；电气件BOM独立维护；虚拟件{virtualCount}；部件图{componentDrawingItems.Length}；待分类{unclassifiedCount}；待移除{pendingRemovalCount}；人工待确认{manualUnmatchedCount}", cancellationToken);
        }
        return new BomGenerationResult(standard, nonStandard, electrical, unclassified, virtualItems, componentDrawingItems, virtualCount, unclassifiedCount, pendingRemovalCount, manualUnmatchedCount, apply)
            {
                ReleaseWait = releaseWait,
                QuantityDifferences = !partialStructure && preserveManualOverrides && !apply && !batchReadSourceProperties
                    ? PreviewSourceQuantities(standard.Concat(nonStandard), existingById, snapshot.SnapshotId) : []
            };
    }

    private static bool IsDuplicateSourceStatus(BomItem item) =>
        item.ReconciliationStatus is ReconcileDuplicateSourcePending or ReconcileDuplicateSourceRetained;

    private static string BomMaterialIdentityKey(BomItem item) => item.DrawingNumber.Trim().ToUpperInvariant();

    private static IEnumerable<string> BomSourceCodes(IEnumerable<BomItem> items) =>
        items.Where(item => item.SourceDocumentId.HasValue
                && item.Kind is (BomKind.Standard or BomKind.NonStandard or BomKind.Unclassified)
                && !string.IsNullOrWhiteSpace(item.DrawingNumber))
            .Select(BomMaterialIdentityKey);

    private static BomItem[] MarkManualSourceDuplicates(
        IEnumerable<BomItem> bomItems,
        IEnumerable<BomItem> sourceItems,
        string actor,
        DateTimeOffset now) => MarkManualSourceCodeDuplicates(bomItems, BomSourceCodes(sourceItems), actor, now);

    private static BomItem[] MarkManualSourceCodeDuplicates(
        IEnumerable<BomItem> bomItems,
        IEnumerable<string> sourceCodes,
        string actor,
        DateTimeOffset now)
    {
        var rows = bomItems.ToArray();
        var sourceKeys = sourceCodes
            .Concat(BomSourceCodes(rows.Where(item => !item.IsManuallyExcluded && !item.IsPendingRemoval)))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var manualDuplicates = rows
            .Where(item => item.Source == "Manual" && !item.IsSummaryQuantity
                && !item.SourceDocumentId.HasValue
                && !item.EngineeringKitReferenceId.HasValue
                && !item.IsManuallyExcluded
                && item.Kind is (BomKind.Standard or BomKind.NonStandard or BomKind.Unclassified)
                && !string.IsNullOrWhiteSpace(item.DrawingNumber)
                && sourceKeys.Contains(BomMaterialIdentityKey(item)))
            .ToArray();
        var duplicateKeys = manualDuplicates.Select(BomMaterialIdentityKey).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var retainedKeys = manualDuplicates
            .Where(item => item.IsManuallyRetained || item.ReconciliationStatus == ReconcileDuplicateSourceRetained)
            .Select(BomMaterialIdentityKey)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        return rows.Select(item =>
        {
            if (IsBlockedAssemblyRow(item)) return item;
            if (IsSummary(item)) return IsDuplicateSourceStatus(item) ? item with {
                IsManualUnmatched=false,IsManuallyRetained=true,ReconciliationStatus=ReconcileManuallyRetained,
                ReconciliationNote="数量由工程BOM汇总维护，图档来源数量仅供对照。",ReconciliationUpdatedBy=actor,ReconciliationUpdatedAt=now
            }:item;
            var key = string.IsNullOrWhiteSpace(item.DrawingNumber) ? string.Empty : BomMaterialIdentityKey(item);
            var isDuplicate = key.Length > 0 && duplicateKeys.Contains(key);
            if (isDuplicate && item.SourceDocumentId.HasValue)
            {
                var retained = retainedKeys.Contains(key);
                return item with
                {
                    IsManuallyExcluded = true,
                    IsPendingRemoval = false,
                    IsManualUnmatched = false,
                    IsComplete = false,
                    ReconciliationStatus = retained ? ReconcileDuplicateSourceRetained : ReconcileDuplicateSourcePending,
                    ReconciliationNote = retained
                        ? $"同编码人工项已由{actor}确认保留；该源数据重复行已排除。"
                        : "与人工维护BOM项的物料编码相同，源数据行已暂时排除；请在人工项上确认合并到源数据或保留人工维护。",
                    ReconciliationUpdatedBy = actor,
                    ReconciliationUpdatedAt = now
                };
            }

            if (item.SourceDocumentId.HasValue && IsDuplicateSourceStatus(item))
            {
                return item with
                {
                    IsManuallyExcluded = false,
                    ReconciliationStatus = "SourceMatched",
                    ReconciliationNote = "最新源数据中已无同编码人工重复项，源数据行已恢复。",
                    ReconciliationUpdatedBy = actor,
                    ReconciliationUpdatedAt = now
                };
            }

            if (item.Source == "Manual" && isDuplicate)
            {
                var retained = item.IsManuallyRetained || item.ReconciliationStatus == ReconcileDuplicateSourceRetained;
                return item with
                {
                    IsManualUnmatched = !retained,
                    ReconciliationStatus = retained ? ReconcileDuplicateSourceRetained : ReconcileDuplicateSourcePending,
                    ReconciliationNote = retained
                        ? $"同编码图档源数据已由{actor}确认保留人工维护项；源数据重复行已排除。"
                        : "与最新图档源数据存在相同物料编码；请确认合并到源数据或保留人工维护。",
                    ReconciliationUpdatedBy = actor,
                    ReconciliationUpdatedAt = now
                };
            }

            if (item.Source == "Manual" && IsDuplicateSourceStatus(item))
            {
                var retained = item.IsManuallyRetained;
                return item with
                {
                    IsManualUnmatched = !retained,
                    ReconciliationStatus = retained ? ReconcileManuallyRetained : ReconcileManualUnmatched,
                    ReconciliationNote = retained
                        ? "重复源数据已不存在，人工维护项仍按已确认状态保留。"
                        : "最新图档源数据中已无同编码物料，等待确认删除或人工保留。",
                    ReconciliationUpdatedBy = actor,
                    ReconciliationUpdatedAt = now
                };
            }

            return item;
        }).ToArray();
    }

    private async Task RefreshManualSourceDuplicateFlagsAsync(Guid projectId, string actor, CancellationToken cancellationToken)
    {
        var snapshot = await repository.GetLatestReferenceSnapshotAsync(projectId, cancellationToken);
        if (snapshot is null) return;
        var standard = (await repository.GetBomAsync(projectId, BomKind.Standard, cancellationToken)).ToArray();
        var nonStandard = (await repository.GetBomAsync(projectId, BomKind.NonStandard, cancellationToken)).ToArray();
        var unclassified = (await repository.GetBomAsync(projectId, BomKind.Unclassified, cancellationToken)).ToArray();
        var electrical = await repository.GetBomAsync(projectId, BomKind.Electrical, cancellationToken);
        var virtualItems = await repository.GetBomAsync(projectId, BomKind.Virtual, cancellationToken);
        var componentDrawingItems = await repository.GetBomAsync(projectId, BomKind.ComponentDrawing, cancellationToken);
        var sourceCodes = await ReadDuplicateSourceCodesAsync(snapshot, await repository.GetSystemSettingsAsync(cancellationToken),
            standard.Concat(nonStandard).Concat(unclassified).Concat(virtualItems).Concat(componentDrawingItems), cancellationToken);
        var now = timeProvider.GetUtcNow();
        var updatedStandard = MarkManualSourceCodeDuplicates(standard, sourceCodes, actor, now);
        var updatedNonStandard = MarkManualSourceCodeDuplicates(nonStandard, sourceCodes, actor, now);
        var updatedUnclassified = MarkManualSourceCodeDuplicates(unclassified, sourceCodes, actor, now);
        var standardChanged = !standard.SequenceEqual(updatedStandard);
        var nonStandardChanged = !nonStandard.SequenceEqual(updatedNonStandard);
        var unclassifiedChanged = !unclassified.SequenceEqual(updatedUnclassified);
        if (!standardChanged && !nonStandardChanged && !unclassifiedChanged) return;

        await repository.ApplyBomBatchAsync(projectId, updatedStandard, updatedNonStandard, updatedUnclassified, electrical, virtualItems, componentDrawingItems, [], [], cancellationToken,
            affectedKinds: new HashSet<BomKind> { BomKind.Standard, BomKind.NonStandard, BomKind.Unclassified },
            expectedRows: [.. standard, .. nonStandard, .. unclassified]);
        if (standardChanged) await SyncBomDraftAsync(projectId, BomKind.Standard, actor, cancellationToken);
        if (nonStandardChanged) await SyncBomDraftAsync(projectId, BomKind.NonStandard, actor, cancellationToken);
        await AuditAsync(actor, "bom.duplicate-source.detect", nameof(BomItem), projectId.ToString(),
            $"自动识别同编码人工/源数据项；标准件变更{standardChanged}，非标件变更{nonStandardChanged}，待分类变更{unclassifiedChanged}", cancellationToken);
    }

    private async Task<IReadOnlyList<BomItem>> MergeManualDuplicateIntoSourceAsync(
        Guid projectId,
        BomItem manualItem,
        List<BomItem> standard,
        List<BomItem> nonStandard,
        List<BomItem> unclassified,
        List<BomItem> electrical,
        string actor,
        BomValidationRules validationRules,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        if (manualItem.Source != "Manual" || manualItem.SourceDocumentId.HasValue
            || manualItem.ReconciliationStatus != ReconcileDuplicateSourcePending
            || manualItem.IsManuallyExcluded)
            throw new PdmRuleException("只有待确认的同编码人工项可以合并到图档源数据。");

        var snapshot = await repository.GetLatestReferenceSnapshotAsync(projectId, cancellationToken)
            ?? throw new PdmRuleException("项目尚无已存档的设计树，无法合并图档源数据。");
        var source = await GenerateMechanicalBomFromSnapshotAsync(projectId, snapshot, actor, cancellationToken, false, false);
        var sourceItems = source.StandardItems.Concat(source.NonStandardItems).Concat(source.UnclassifiedItems)
            .Where(item => item.SourceDocumentId.HasValue
                && string.Equals(item.DrawingNumber.Trim(), manualItem.DrawingNumber.Trim(), StringComparison.OrdinalIgnoreCase))
            .ToArray();
        if (sourceItems.Length == 0)
            throw new PdmConflictException("最新图档源数据中已找不到该物料编码，请刷新BOM后重新处理。");

        var target = manualItem.Kind switch
        {
            BomKind.Standard => standard,
            BomKind.NonStandard => nonStandard,
            BomKind.Unclassified => unclassified,
            _ => throw new PdmRuleException("该BOM类型不支持合并图档源数据。")
        };
        BomItem[] before = [.. standard, .. nonStandard, .. unclassified];
        target.RemoveAll(item => item.Id == manualItem.Id);
        foreach (var sourceItem in sourceItems)
        {
            var previous = standard.Concat(nonStandard).Concat(unclassified).FirstOrDefault(item => SameBomSource(sourceItem, item));
            if (previous is not null)
            {
                standard.RemoveAll(item => item.Id == previous.Id);
                nonStandard.RemoveAll(item => item.Id == previous.Id);
                unclassified.RemoveAll(item => item.Id == previous.Id);
            }
            var categoryChanged = sourceItem.Kind != manualItem.Kind;
            var merged = sourceItem with
            {
                Kind = manualItem.Kind,
                Id = previous?.Id ?? sourceItem.Id,
                Sequence = previous?.Sequence ?? sourceItem.Sequence,
                Remark = NullIfWhiteSpace(manualItem.Remark) ?? sourceItem.Remark,
                ImpactStage = manualItem.ImpactStage ?? sourceItem.ImpactStage,
                IsWearPart = manualItem.IsWearPart || sourceItem.IsWearPart,
                IsManuallyOverridden = categoryChanged || manualItem.Remark is not null || manualItem.ImpactStage is not null || manualItem.IsWearPart,
                IsManuallyExcluded = previous?.IsManuallyExcluded == true && !IsDuplicateSourceStatus(previous),
                IsReleaseExcluded = previous?.IsReleaseExcluded == true,
                ReleaseExclusionReason = previous?.ReleaseExclusionReason,
                IsPendingRemoval = false,
                IsManualUnmatched = false,
                IsManuallyRetained = false,
                DeletedAt = null,
                DeletedBy = null,
                DeleteReason = null,
                IsPendingClassification = !categoryChanged && sourceItem.IsPendingClassification,
                IsComplete = HasRequiredBomValues(sourceItem with { Kind = manualItem.Kind }, manualItem.Kind, validationRules),
                ReconciliationStatus = categoryChanged ? ReconcileManuallyClassified : "SourceMatched",
                ReconciliationNote = categoryChanged
                    ? $"图档未提供分类，已保留人工确认的{BomKindLabel(manualItem.Kind)}分类并合并最新源数据。"
                    : $"已由{actor}将同编码人工项合并到最新图档源数据；数量及源属性以图档为准。",
                ReconciliationUpdatedBy = actor,
                ReconciliationUpdatedAt = now
            };
            target.Add(merged);
        }

        target.Add(manualItem with
        {
            IsManuallyExcluded = true,
            IsPendingRemoval = false,
            IsManualUnmatched = false,
            IsManuallyRetained = false,
            IsComplete = false,
            ReconciliationStatus = ReconcileDuplicateSourceMerged,
            ReconciliationNote = $"已由{actor}合并到图档源数据，人工行已移入回收站；源数量及属性已同步。",
            ReconciliationUpdatedBy = actor,
            ReconciliationUpdatedAt = now,
            DeletedAt = now,
            DeletedBy = actor,
            DeleteReason = "与图档源数据同编码，已合并到源数据"
        });

        static BomItem[] Resequence(IEnumerable<BomItem> items) => items
            .OrderBy(item => item.IsManuallyExcluded)
            .ThenBy(item => item.Sequence)
            .Select((item, index) => item with { Sequence = index + 1 })
            .ToArray();

        var updatedStandard = Resequence(standard);
        var updatedNonStandard = Resequence(nonStandard);
        var updatedUnclassified = Resequence(unclassified);
        var updatedElectrical = electrical;
        var virtualItems = await repository.GetBomAsync(projectId, BomKind.Virtual, cancellationToken);
        var componentDrawingItems = await repository.GetBomAsync(projectId, BomKind.ComponentDrawing, cancellationToken);
        await repository.ApplyBomBatchAsync(projectId, updatedStandard, updatedNonStandard, updatedUnclassified, updatedElectrical, virtualItems, componentDrawingItems, [], [], cancellationToken,
            affectedKinds: new HashSet<BomKind> { BomKind.Standard, BomKind.NonStandard, BomKind.Unclassified }, expectedRows: before);
        await SyncBomDraftAsync(projectId, manualItem.Kind, actor, cancellationToken);
        await AuditAsync(actor, "bom.duplicate-source.merge", nameof(BomItem), manualItem.Id.ToString(),
            $"{manualItem.DrawingNumber}；源实例{sourceItems.Length}；人工备注/影响/易损标记保留，数量以最新源数据为准", cancellationToken);
        return await repository.GetBomAsync(projectId, manualItem.Kind, cancellationToken);
    }

    private static IReadOnlyList<string> SourceDataDifferences(BomItem maintained, BomItem source)
    {
        var differences = new List<string>();
        static bool DifferentWhenSourcePresent(string? maintainedValue, string? sourceValue) =>
            !string.IsNullOrWhiteSpace(sourceValue)
            && !string.Equals(maintainedValue?.Trim() ?? string.Empty, sourceValue.Trim(), StringComparison.OrdinalIgnoreCase);
        if (source.Kind != BomKind.Unclassified && maintained.Kind != source.Kind) differences.Add("物料分类");
        if (!maintained.IsSummaryQuantity && maintained.Source != "Summary" && maintained.Kind is BomKind.Standard or BomKind.NonStandard && maintained.Quantity != source.Quantity) differences.Add("数量");
        if (maintained.Kind == BomKind.Standard)
        {
            if (DifferentWhenSourcePresent(maintained.Specification, source.Specification)) differences.Add("型号");
            if (DifferentWhenSourcePresent(maintained.Brand, source.Brand)) differences.Add("品牌");
        }
        else if (maintained.Kind == BomKind.NonStandard)
        {
            if (DifferentWhenSourcePresent(maintained.Specification, source.Specification)) differences.Add("型号");
            if (DifferentWhenSourcePresent(maintained.Material, source.Material)) differences.Add("材质");
            if (DifferentWhenSourcePresent(maintained.SurfaceTreatment, source.SurfaceTreatment)) differences.Add("表面处理");
        }
        return differences;
    }

    private async Task<BomItem> RefreshBomItemReconciliationAsync(BomItem item, string actor, CancellationToken cancellationToken)
    {
        if (!item.SourceDocumentId.HasValue || item.Kind is not (BomKind.Standard or BomKind.NonStandard)) return item;
        var latest = (await repository.ListDocumentVersionsAsync(item.SourceDocumentId.Value, cancellationToken)).FirstOrDefault();
        if (latest is null) return item;
        var settings = await repository.GetSystemSettingsAsync(cancellationToken);
        var configuration = item.SourceConfiguration ?? string.Empty;
        var classificationProperty = BomPropertyMappingCatalog.SolidWorksProperty(settings, "kind", "物料分类");
        var classification = PropertyValue(latest.PropertySnapshot, configuration, classificationProperty);
        var sourceKind = MechanicalBomRules.Kind(latest.ReferenceSnapshot, classification) ?? BomKind.Unclassified;
        var source = item with
        {
            Kind = sourceKind,
            DrawingNumber = PropertyValue(latest.PropertySnapshot, configuration, settings.BomDrawingNumberProperty) ?? string.Empty,
            Specification = NullIfWhiteSpace(PropertyValue(latest.PropertySnapshot, configuration, settings.BomSpecificationProperty)),
            Brand = NullIfWhiteSpace(PropertyValue(latest.PropertySnapshot, configuration, settings.BomBrandProperty)),
            Material = NullIfWhiteSpace(PropertyValue(latest.PropertySnapshot, configuration, settings.BomMaterialProperty)),
            SurfaceTreatment = NullIfWhiteSpace(PropertyValue(latest.PropertySnapshot, configuration, settings.BomSurfaceTreatmentProperty)),
            HeatTreatment = NullIfWhiteSpace(PropertyValue(latest.PropertySnapshot, configuration, BomPropertyMappingCatalog.SolidWorksProperty(settings, "heatTreatment", "热处理"))),
            IsWearPart = BomPropertyMappingCatalog.IsWearPartValue(PropertyValue(latest.PropertySnapshot, configuration, BomPropertyMappingCatalog.SolidWorksProperty(settings, "wearPart", "易损件")))
        };
        var differences = SourceDataDifferences(item, source).ToList();
        if (item.Kind == BomKind.Standard && materialRepository is not null)
        {
            var material = string.IsNullOrWhiteSpace(item.DrawingNumber)
                ? null
                : await materialRepository.FindMaterialByCodeAsync(item.DrawingNumber.Trim(), cancellationToken);
            differences.AddRange(MaterialService.StandardBomMaterialMasterDifferenceFields(item, material));
        }
        differences = differences.Distinct(StringComparer.Ordinal).ToList();
        return await repository.UpdateBomReconciliationAsync(
            item.ProjectId,
            item.Id,
            differences.Count == 0 ? "SourceMatched" : "ManualOverrideMismatch",
            differences.Count == 0
                ? "BOM维护值已与最新图档源数据一致。"
                : $"BOM维护值与最新图档源数据或料品主档不一致：{string.Join('、', differences)}。",
            actor,
            timeProvider.GetUtcNow(),
            cancellationToken);
    }

    private async Task EnsureStandardMaterialIdentityAsync(BomItem item, string materialCode, bool allowMissingDrawingIdentity, CancellationToken cancellationToken)
    {
        if (item.Kind != BomKind.Standard || materialRepository is null) return;
        var material = await materialRepository.FindMaterialByCodeAsync(materialCode, cancellationToken);
        var issues = allowMissingDrawingIdentity
            ? MaterialService.StandardBomMaterialMasterBlockingIssues(item, material)
            : MaterialService.StandardBomMaterialMasterIssues(item, material);
        if (issues.Count == 0) return;
        throw new PdmRuleException(
            $"料号 {materialCode} 与当前标准件的型号、品牌未形成唯一对应，已取消写入：{string.Join('、', issues)}。");
    }

    private static bool SameBomSource(BomItem left, BomItem right) =>
        left.CopiedFromBomItemId.HasValue || right.CopiedFromBomItemId.HasValue ? left.Id == right.Id :
            SameBomSource(left.SourceDocumentId, left.SourceConfiguration, left.SourceInstancePath, right);

    private static bool SameBomSource(Guid? sourceDocumentId, string? sourceConfiguration, string? sourceInstancePath, BomItem right)
    {
        if (!sourceDocumentId.HasValue || sourceDocumentId != right.SourceDocumentId) return false;
        if (right.CopiedFromBomItemId.HasValue) return sourceInstancePath == right.SourceInstancePath;
        if (!string.IsNullOrWhiteSpace(sourceInstancePath) && !string.IsNullOrWhiteSpace(right.SourceInstancePath))
        {
            var leftPath = sourceInstancePath.Trim();
            var rightPath = right.SourceInstancePath.Trim();
            if (leftPath.StartsWith("roots/", StringComparison.OrdinalIgnoreCase)
                != rightPath.StartsWith("roots/", StringComparison.OrdinalIgnoreCase))
            {
                leftPath = LegacyPath(leftPath);
                rightPath = LegacyPath(rightPath);
            }
            return string.Equals(leftPath, rightPath, StringComparison.OrdinalIgnoreCase);
        }
        return string.Equals(sourceConfiguration ?? string.Empty, right.SourceConfiguration ?? string.Empty, StringComparison.OrdinalIgnoreCase);
    }

    private static string BomSourceKey(BomItem item) => !string.IsNullOrWhiteSpace(item.SourceInstancePath)
        ? $"occurrence:{item.SourceInstancePath.Trim()}"
        : $"legacy:{item.SourceDocumentId:N}:{(item.SourceConfiguration ?? string.Empty).Trim()}";

    private static string? PropertyValue(IReadOnlyDictionary<string, string?>? properties, string configuration, string propertyName)
        => CadPropertyCardSnapshot.Read(properties, configuration, propertyName);

    private static bool HasRequiredBomValues(BomItem item, BomKind kind, BomValidationRules validationRules) =>
        BomValidationFieldCatalog.IsComplete(item, kind, validationRules);

    private static IReadOnlyList<string> ReleaseRequiredFields(BomKind kind, BomValidationRules validationRules) =>
        BomValidationFieldCatalog.ReleaseRequiredFields(kind, validationRules);

    private static string BomName(BomKind kind) => kind == BomKind.Electrical ? "电气件BOM" : BomKindLabel(kind) + "BOM";

    private static string BomKindLabel(BomKind kind) => kind switch
    {
        BomKind.Standard => "标准件",
        BomKind.NonStandard => "非标件",
        BomKind.Unclassified => "待分类",
        BomKind.Electrical => "电气",
        BomKind.Virtual => "虚拟件",
        BomKind.ComponentDrawing => "部件图",
        _ => kind.ToString()
    };

    private static bool CadWritableValuesChanged(BomItem? previous, BomItem current)
    {
        if (previous is null) return current.SourceDocumentId.HasValue;
        static bool Different(string? left, string? right) => !string.Equals(left?.Trim() ?? string.Empty, right?.Trim() ?? string.Empty, StringComparison.Ordinal);
        return previous.Kind != current.Kind
            || Different(previous.DrawingNumber, current.DrawingNumber)
            || Different(previous.Name, current.Name)
            || Different(previous.Unit, current.Unit)
            || Different(previous.Specification, current.Specification)
            || Different(previous.Remark, current.Remark)
            || Different(previous.Brand, current.Brand)
            || Different(previous.Material, current.Material)
            || Different(previous.SurfaceTreatment, current.SurfaceTreatment)
            || Different(previous.HeatTreatment, current.HeatTreatment)
            || Different(previous.Weight, current.Weight)
            || previous.IsWearPart != current.IsWearPart;
    }

    private async Task<CadPropertyWriteback?> EnqueueCadPropertyWritebackAsync(BomItem item, string actor, CancellationToken cancellationToken)
    {
        var settings = await repository.GetSystemSettingsAsync(cancellationToken);
        var request = await CreateCadPropertyWritebackAsync(item, actor, settings, cancellationToken);
        if (request is null) return null;
        var saved = await repository.EnqueueCadPropertyWritebackAsync(request, cancellationToken);
        await AuditAsync(actor, "cad-property-writeback.enqueue", nameof(CadPropertyWriteback), saved.Id.ToString(), $"{item.DrawingNumber}:{saved.ExpectedRevision}", cancellationToken);
        return saved;
    }

    private async Task<CadPropertyWriteback?> CreateCadPropertyWritebackAsync(BomItem item, string actor, PdmSystemSettings settings, CancellationToken cancellationToken,
        Dictionary<Guid, DocumentVersionVerification?>? versions = null)
    {
        if (item.CopiedFromBomItemId.HasValue || !item.SourceDocumentId.HasValue || item.Kind == BomKind.Electrical) return null;
        DocumentVersionVerification? latest;
        if (versions is null || !versions.TryGetValue(item.SourceDocumentId.Value, out latest))
        {
            latest = (await repository.ListDocumentVersionVerificationsAsync(
                [new(item.SourceDocumentId.Value, null)], cancellationToken)).Single().Latest;
            if (versions is not null) versions[item.SourceDocumentId.Value] = latest;
        }
        if (latest is null) return null;
        var properties = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        void Set(string propertyName, string? value)
        {
            if (!string.IsNullOrWhiteSpace(propertyName)) properties[propertyName.Trim()] = value?.Trim();
        }
        if (item.Kind is BomKind.Standard or BomKind.NonStandard or BomKind.Virtual or BomKind.ComponentDrawing)
            Set(BomPropertyMappingCatalog.SolidWorksProperty(settings, "kind", "物料分类"), BomKindLabel(item.Kind));
        Set(settings.BomUnitProperty, item.Unit);
        Set(settings.BomDrawingNumberProperty, item.DrawingNumber);
        if (!item.MasterFilledFields.HasFlag(BomMasterFields.Name)) Set(settings.BomNameProperty, item.Name);
        if (!item.MasterFilledFields.HasFlag(BomMasterFields.Specification)) Set(settings.BomSpecificationProperty, item.Specification);
        Set(settings.BomDescriptionProperty, item.Remark);
        if (!item.MasterFilledFields.HasFlag(BomMasterFields.Brand)) Set(settings.BomBrandProperty, item.Brand);
        Set(settings.BomMaterialProperty, item.Material);
        Set(settings.BomSurfaceTreatmentProperty, item.SurfaceTreatment);
        Set(BomPropertyMappingCatalog.SolidWorksProperty(settings, "heatTreatment", "热处理"), item.HeatTreatment);
        Set(BomPropertyMappingCatalog.SolidWorksProperty(settings, "wearPart", "易损件"), item.IsWearPart ? "是" : "否");
        Set(settings.BomWeightProperty, item.Weight);
        return new CadPropertyWriteback(
            Guid.NewGuid(), item.ProjectId, item.Id, item.SourceDocumentId.Value, item.SourceConfiguration,
            latest.Id, latest.Revision, properties, CadPropertyWritebackStatus.Pending, actor, timeProvider.GetUtcNow());
    }

    private async Task EnqueueLinkedDrawingMaterialCodeWritebacksAsync(BomItem item, string actor, CancellationToken cancellationToken)
    {
        if (!item.SourceDocumentId.HasValue) return;
        var settings = await repository.GetSystemSettingsAsync(cancellationToken);
        var propertyName = settings.BomDrawingNumberProperty?.Trim();
        if (string.IsNullOrWhiteSpace(propertyName)) return;
        var relations = await repository.ListDocumentRelationsAsync(item.ProjectId, cancellationToken);
        foreach (var drawingDocumentId in relations.Where(relation => relation.ModelDocumentId == item.SourceDocumentId.Value)
                     .Select(relation => relation.DrawingDocumentId).Distinct())
        {
            var latest = (await repository.ListDocumentVersionsAsync(drawingDocumentId, cancellationToken)).FirstOrDefault();
            if (latest is null) continue;
            var request = new CadPropertyWriteback(Guid.NewGuid(), item.ProjectId, item.Id, drawingDocumentId, null,
                latest.Id, latest.Revision.Display, new Dictionary<string, string?> { [propertyName] = item.DrawingNumber },
                CadPropertyWritebackStatus.Pending, actor, timeProvider.GetUtcNow());
            var saved = await repository.EnqueueCadPropertyWritebackAsync(request, cancellationToken);
            await AuditAsync(actor, "cad-property-writeback.enqueue-drawing", nameof(CadPropertyWriteback), saved.Id.ToString(), $"{item.DrawingNumber}:{saved.ExpectedRevision}", cancellationToken);
        }
    }

    /// <summary>
    /// 图纸审核节点的站内消息：审图人、机械主管与发起人按节点变化各收到一条，同一节点重复触发不会重复提醒。
    /// </summary>
    private async Task CreateDrawingReviewNotificationsAsync(
        Guid projectId,
        string sourceKey,
        string category,
        string title,
        Func<Project, string> contentFactory,
        IEnumerable<string?> recipients,
        CancellationToken cancellationToken)
    {
        var usernames = recipients
            .Where(username => !string.IsNullOrWhiteSpace(username))
            .Select(username => username!.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (usernames.Length == 0) return;
        var project = await repository.FindProjectAsync(projectId, cancellationToken);
        if (project is null) return;
        var createdAt = timeProvider.GetUtcNow();
        var content = contentFactory(project);
        await repository.CreateUserNotificationsAsync(usernames.Select(username => new UserNotification(
            Guid.NewGuid(),
            username,
            category,
            title,
            content,
            project.Id,
            null,
            sourceKey,
            createdAt,
            null) { ResolvedAt = category == "DrawingReviewApproved" ? createdAt : null }).ToArray(), cancellationToken);
    }

    /// <summary>整包、单项和批量补转共用实际发布类别与项目权限校验，不改变队列状态。</summary>
    public async Task<ReleasePackage> RequireReleasePreviewRetryAccessAsync(Guid releasePackageId, string actor, UserRole role, CancellationToken cancellationToken)
    {
        var package = await repository.FindReleasePackageAsync(releasePackageId, cancellationToken)
            ?? throw new PdmNotFoundException("发布包不存在。");
        if (!await repository.HasProjectContentReadAccessAsync(package.ProjectId, actor, role, cancellationToken))
            throw new UnauthorizedAccessException("当前用户没有该项目的操作权限。");
        await RequirePreviewManagementAsync(package, actor, role, cancellationToken);
        return package;
    }

    private async Task RequirePreviewManagementAsync(ReleasePackage package, string actor, UserRole role, CancellationToken ct)
    {
        await RequirePermissionAsync(actor, role, PermissionCodes.ReleaseManage, ct);
        await RequireReleaseScopeAsync(package.ProjectId, package.Scope, actor, null, ct);
    }

    // 工作台已按本次读取的发布包检查项目内容权限。只对选中行计算补转能力。
    public async Task<bool> CanRetryVisiblePreviewItemsAsync(ReleasePackage package, string actor, UserRole role, CancellationToken ct)
    {
        if (package.State != ReleasePackageState.Published || !ReleasePreviewPolicy.RequiresConversion(package)) return false;
        try
        {
            await RequirePreviewManagementAsync(package, actor, role, ct);
            return true;
        }
        catch (UnauthorizedAccessException) { return false; }
    }

    /// <summary>重新排队转图，或用冻结资料继续已完成审批的失败发布。</summary>
    public async Task<ReleasePackage> DemandReleasePreviewRetryAsync(Guid releasePackageId, string actor, UserRole role, CancellationToken cancellationToken)
    {
        var package = await RequireReleasePreviewRetryAccessAsync(releasePackageId, actor, role, cancellationToken);
        var resumingFailed = package.State == ReleasePackageState.PublishFailed;
        if (!resumingFailed && package.State is not (ReleasePackageState.Published or ReleasePackageState.Publishing))
            throw new PdmRuleException("请先完成发布审批，再重试转图。");
        if (!ReleasePreviewPolicy.RequiresConversion(package)) throw new PdmRuleException("该发布类型不支持转图。");
        if (ReleasePreviewPolicy.DeliversFrozenDrawings(package) && package.DrawingReview?.Items.Count is not > 0)
            throw new PdmRuleException("该历史长交期发布包缺少冻结审核图纸，无法补转。");
        var now = timeProvider.GetUtcNow();
        ReleasePackage saved;
        if (resumingFailed)
        {
            if (!package.CanResumePreviewRetry)
                throw new PdmRuleException("发布包缺少完整审批或冻结转图来源，无法续跑，请核对发布包后重新提交。");
            await ValidateFailedReleaseRetryAsync(package, cancellationToken);
            saved = await repository.ResumeFailedReleasePreviewAsync(package, now, cancellationToken);
        }
        else
            saved = await repository.MarkReleasePreviewStateAsync(releasePackageId, ReleasePreviewState.Pending, null, 0, now, cancellationToken);
        var detail = resumingFailed ? $"{package.Number}；保留审批记录并重新排队发布；原失败原因：{package.PublishError}"
            : $"{package.Number}；重新排队转图";
        await AuditAsync(actor, "release-package.preview.retry", nameof(ReleasePackage), releasePackageId.ToString(), detail, cancellationToken);
        return saved;
    }

    private async Task ValidateFailedReleaseRetryAsync(ReleasePackage package, CancellationToken ct)
    {
        await CheckFrozenWorkingRowsAsync(package, ct);
        await RequireNonStandardReleaseMaterialReadinessAsync(NonStandardReleaseMaterialRows(package), ct);
        foreach (var versionId in ReviewVersions(package).Keys)
        {
            var version = await repository.FindBomVersionAsync(package.ProjectId, versionId, ct);
            if (version is null || version.State is not (BomVersionState.InReview or BomVersionState.Released))
                throw new PdmConflictException("冻结BOM版本已变化，请核对发布包后重新提交。");
            var frozen = PackageBomSnapshot(package, version.Kind);
            if (!package.RootDocumentId.HasValue && !BomSnapshotsEqual(version.Items, frozen))
                throw new PdmConflictException("冻结BOM内容已变化，请核对发布包后重新提交。");
        }
        await ValidateReleaseVersionsAsync(package, ct, allowPackagePromotion: true);
        var sources = await ReleaseBoundSourceReader.ReadAsync(repository, package, true, ct);
        ReleasePreviewService.RequireFrozenDrawings(package, sources);
        if (!sources.Any(source => source.Kind == DocumentKind.Drawing))
            throw new PdmConflictException("发布包没有可核实的冻结工程图，无法重试转图。");
    }

    private async Task CreateReleasePreviewNotificationsAsync(
        ReleasePackage package,
        Project project,
        string title,
        string detail,
        CancellationToken cancellationToken,
        string kind = "pending")
    {
        await ReleasePreviewNotifications.NotifyAsync(repository, package, project, title, detail, kind, timeProvider.GetUtcNow(), cancellationToken);
    }

    private async Task CreateReleaseRejectedNotificationsAsync(
        ReleasePackage package,
        Guid rejectedTaskId,
        string actor,
        string comment,
        CancellationToken cancellationToken)
    {
        var project = await repository.FindProjectAsync(package.ProjectId, cancellationToken)
            ?? throw new PdmNotFoundException("发布包对应的项目不存在。");
        var recipients = ReleasePreviewNotifications.Submitters(package);
        var createdAt = timeProvider.GetUtcNow();
        var sourceKey = $"release-package:{package.Id:N}:rejected:{rejectedTaskId:N}";
        var notifications = recipients.Select(recipient => new UserNotification(
            Guid.NewGuid(),
            recipient,
            "ReleaseApprovalRejected",
            "BOM发布审批已退回",
            $"{project.Code} · {package.Number} 被 {actor} 退回：{comment}",
            project.Id,
            package.Id,
            sourceKey,
            createdAt,
            null)).ToArray();
        await repository.CreateUserNotificationsAsync(notifications, cancellationToken);
    }

    private async Task<CadPropertyWriteback> RequireCadPropertyWritebackAccessAsync(Guid id, string actor, UserRole role, CancellationToken cancellationToken)
    {
        var request = await repository.FindCadPropertyWritebackAsync(id, cancellationToken)
            ?? throw new PdmNotFoundException("属性写回任务不存在。");
        if (!await repository.HasProjectContentReadAccessAsync(request.ProjectId, actor, role, cancellationToken))
            throw new UnauthorizedAccessException("当前用户没有该项目的读取权限。");
        var document = await RequireDocumentAsync(request.SourceDocumentId, cancellationToken);
        if (document.ProjectId != request.ProjectId)
            throw new PdmRuleException("属性写回任务与源图档的项目不一致，已停止处理，请重新生成任务。");
        var access = (await new DocumentOperationAccessService(repository).ApplyAsync(request.ProjectId,
            [document], actor, role, cancellationToken)).Single().OperationAccess;
        if (access?.CanArchive != true)
            throw new UnauthorizedAccessException("权限中心未授权该图档的属性写回存档操作，请联系授权人员确认项目和目录权限。");
        return request;
    }

    private static bool BomReady(BomKind kind, IReadOnlyList<BomItem> items, BomValidationRules validationRules)
    {
        var included = items.Where(IsPublishableBomItem).ToArray();
        var active = included.Where(item => !item.IsPendingRemoval).ToArray();
        if (included.Any(item => item.IsPendingRemoval || item.IsPendingClassification || item.IsManualUnmatched)) return false;
        return active.Length == 0 || active.All(item => HasRequiredBomValues(item, kind, validationRules));
    }

    private async Task EnsureStandardMaterialMasterReadyAsync(IReadOnlyList<BomItem> items, CancellationToken cancellationToken)
    {
        var invalid = await ReadStandardMaterialMasterIssuesAsync(items, cancellationToken);
        if (invalid.Length == 0) return;
        var detail = string.Join("；", invalid.Take(12).Select(result =>
            $"{(string.IsNullOrWhiteSpace(result.Item.DrawingNumber) ? result.Item.Name : result.Item.DrawingNumber)}（{string.Join('、', result.Issues)}）"));
        if (invalid.Length > 12) detail += $"等{invalid.Length}项";
        throw new PdmRuleException($"图纸上传的标准件料号尚未通过料品主档型号、品牌校验，需人工维护：{detail}。"
            + "请先在标准件BOM点击“核对料号”，将已有料号同步到全部实例；仍未匹配的行可用“引用物料”选择已有料号，确无料品时再“申请料号”。完成后再创建发布包。");
    }

    private async Task<(BomItem Item, IReadOnlyList<string> Issues)[]> ReadStandardMaterialMasterIssuesAsync(IReadOnlyList<BomItem> items, CancellationToken cancellationToken)
    {
        if (materialRepository is null) return [];
        var targets = items.Where(item => item.Kind == BomKind.Standard
                && item.SourceDocumentId.HasValue
                && IsPublishableBomItem(item)
                && !item.IsPendingRemoval)
            .ToArray();
        if (targets.Length == 0) return [];
        var byCode = (await materialRepository.FindMaterialsByCodesAsync(
                targets.Select(item => item.DrawingNumber.Trim()).Where(code => code.Length > 0)
                    .Distinct(StringComparer.OrdinalIgnoreCase).ToArray(), cancellationToken))
            .ToDictionary(material => material.MaterialCode, StringComparer.OrdinalIgnoreCase);
        return targets.Select(item =>
            {
                byCode.TryGetValue(item.DrawingNumber.Trim(), out var material);
                return (Item: item, Issues: string.IsNullOrWhiteSpace(item.DrawingNumber)
                    ? (IReadOnlyList<string>)["BOM实例尚未填写正式料号"]
                    : MaterialService.StandardBomMaterialMasterIssues(item, material));
            })
            .Where(result => result.Issues.Count > 0)
            .ToArray();
    }

    private static string? MissingBomSummary(BomKind kind, IReadOnlyList<BomItem> items, BomValidationRules validationRules)
    {
        var missing = items.Where(item => !item.IsManuallyExcluded && !item.IsPendingRemoval)
            .SelectMany(item => BomValidationFieldCatalog.MissingFields(item, ReleaseRequiredFields(kind, validationRules)))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(BomValidationFieldCatalog.Label)
            .ToArray();
        return missing.Length == 0 ? null : $"{BomName(kind)}缺少{string.Join('、', missing)}";
    }

    private static string RequiredReason(string reason)
    {
        reason = reason?.Trim() ?? string.Empty;
        if (reason.Length == 0) throw new PdmRuleException("请填写申请或强制释放原因。");
        if (reason.Length > 500) throw new PdmRuleException("释放原因不能超过500个字符。");
        return reason;
    }

    private static string RequiredComment(string? comment, string label)
    {
        comment = comment?.Trim() ?? string.Empty;
        if (comment.Length == 0) throw new PdmRuleException($"请填写{label}。");
        if (comment.Length > 500) throw new PdmRuleException($"{label}不能超过500个字符。");
        return comment;
    }

    private static string NormalizeSha256(string value)
    {
        var normalized = value?.Trim().ToUpperInvariant() ?? string.Empty;
        if (normalized.Length != 64 || normalized.Any(character => !Uri.IsHexDigit(character)))
            throw new PdmRuleException("待入库图档的SHA-256指纹无效。");
        return normalized;
    }

    private static DocumentRegistrationMatch ToRegistrationMatch(
        string candidateKey,
        DocumentRegistrationMatchKind matchKind,
        DocumentContentFingerprint fingerprint,
        IReadOnlyDictionary<Guid, Project> projects)
    {
        projects.TryGetValue(fingerprint.Document.ProjectId, out var project);
        return new DocumentRegistrationMatch(
            candidateKey,
            matchKind,
            fingerprint.Document.Id,
            fingerprint.Document.ProjectId,
            project?.Code,
            project?.Name,
            fingerprint.Document.DrawingNumber,
            fingerprint.Document.FileName,
            fingerprint.Document.Revision.Display);
    }

    private async Task<IReadOnlyList<RolePermissionSettings>> FindRolesAsync(IReadOnlyList<string> roleCodes, CancellationToken cancellationToken)
    {
        var normalized = roleCodes.Select(code => code?.Trim() ?? string.Empty)
            .Where(code => !string.IsNullOrWhiteSpace(code))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (normalized.Length == 0) throw new PdmRuleException("请至少选择一个系统角色。");
        var roles = (await repository.GetRolePermissionDirectoryAsync(cancellationToken)).Roles;
        return normalized.Select(code => roles.SingleOrDefault(role => string.Equals(role.Role, code, StringComparison.OrdinalIgnoreCase))
            ?? throw new PdmRuleException($"所选系统角色不存在：{code}。")).ToArray();
    }

    private static bool RoleSetsEqual(IEnumerable<string> left, IEnumerable<string> right) =>
        left.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(right);

    private static Guid ResolveManagedCompany(Guid requestedCompanyId, OrganizationDirectory directory)
    {
        var tenant = TenantContext.Current;
        var companyId = requestedCompanyId == Guid.Empty
            ? tenant?.PrimaryCompanyId ?? directory.Organizations.FirstOrDefault(item => item.IsActive)?.Id ?? Guid.Empty
            : requestedCompanyId;
        if (!directory.Organizations.Any(item => item.Id == companyId && item.IsActive))
            throw new PdmRuleException("所属公司不存在或已停用。");
        if (tenant is not null && !tenant.IsPlatformAdministrator && companyId != tenant.PrimaryCompanyId)
            throw new UnauthorizedAccessException("无权管理其他公司。");
        return companyId;
    }

    private static Guid[] NormalizeAccessibleCompanies(IReadOnlyList<Guid>? companyIds, Guid primaryCompanyId, OrganizationDirectory directory)
    {
        var normalized = (companyIds ?? Array.Empty<Guid>()).Where(id => id != primaryCompanyId).Distinct().ToArray();
        if (normalized.Any(id => !directory.Organizations.Any(item => item.Id == id && item.IsActive)))
            throw new PdmRuleException("跨公司授权目标不存在或已停用。");
        return normalized;
    }

    private static void RequireActiveCompany(Guid companyId)
    {
        if (TenantContext.CompanyId is Guid activeCompanyId && activeCompanyId != companyId)
            throw new UnauthorizedAccessException("只能操作当前公司的业务数据。");
    }

    private static void RequirePrimaryCompany(Guid companyId)
    {
        if (TenantContext.Current is { } tenant && tenant.PrimaryCompanyId != companyId)
            throw new UnauthorizedAccessException("无权管理其他公司。");
    }

    private async Task RequirePermissionAsync(string actor, UserRole role, string permissionCode, CancellationToken cancellationToken)
    {
        if (!await repository.HasUserPermissionAsync(actor, role, permissionCode, cancellationToken))
            throw new UnauthorizedAccessException("当前角色未配置执行此操作的权限。");
    }

    /// <summary>三类BOM明细的编辑权限按专业拆分（可在角色权限页面配置）：电气件BOM用电气权限，其余用机械权限。</summary>
    private static string BomEditPermission(BomKind kind) =>
        kind == BomKind.Electrical ? PermissionCodes.BomElectricalEdit : PermissionCodes.BomMechanicalEdit;

    private async Task RequireBomEditPermissionAsync(Guid projectId, string actor, UserRole role, BomKind kind, CancellationToken cancellationToken, string action = "update")
    {
        var category = kind == BomKind.Electrical ? "electrical" : "mechanical";
        await ProjectPermissionPolicy.RequireAsync(repository, projectId, actor, role, $"bom.{category}.row.{action}", cancellationToken);
    }

    private async Task RequireBomEditPermissionAsync(Guid projectId, string actor, UserRole role, IEnumerable<BomKind> kinds, CancellationToken cancellationToken, string action = "update")
    {
        foreach (var kind in kinds.Distinct())
            await RequireBomEditPermissionAsync(projectId, actor, role, kind, cancellationToken, action);
    }

    /// <summary>BOM编辑入口先要求至少具备一类BOM明细编辑权限，具体分类权限在定位到物料后校验。</summary>
    private async Task RequireAnyBomEditPermissionAsync(Guid projectId, string actor, UserRole role, CancellationToken cancellationToken)
    {
        if (!await ProjectPermissionPolicy.CanAsync(repository, projectId, actor, role, PermissionCodes.BomMechanicalEdit, cancellationToken)
            && !await ProjectPermissionPolicy.CanAsync(repository, projectId, actor, role, PermissionCodes.BomElectricalEdit, cancellationToken))
            throw new UnauthorizedAccessException("当前账号没有该项目的BOM明细操作权限。");
    }

    private async Task<PdmDocument> RequireDocumentAsync(Guid documentId, CancellationToken cancellationToken) =>
        await repository.FindDocumentAsync(documentId, cancellationToken) ?? throw new PdmNotFoundException("图档不存在。");

    private async Task RequireDocumentReadAccessAsync(Guid documentId, string actor, UserRole role, CancellationToken cancellationToken)
    {
        await RequireDocumentAccessAsync(documentId, actor, role, FolderAccess.View, cancellationToken);
    }

    private async Task RequireDocumentAccessAsync(Guid documentId, string actor, UserRole role, FolderAccess requiredAccess, CancellationToken cancellationToken)
    {
        if (!await repository.HasDocumentAccessAsync(documentId, actor, role, requiredAccess, cancellationToken))
            throw new UnauthorizedAccessException("当前用户没有该项目目录下图档的对应操作权限。");
    }

    public async Task<bool> CanSubmitArchiveAsync(Guid projectId, string actor, UserRole role, CancellationToken cancellationToken) =>
        await AuthorizationPolicy.CanAsync(repository, projectId, actor, "document.archive", cancellationToken)
        && await AuthorizationPolicy.CanAsync(repository, projectId, actor, AuthorizationActions.ArchiveSubmit, cancellationToken);

    public async Task<Project> RequireProjectSubmissionAccessAsync(
        Guid projectId,
        string actor,
        UserRole role,
        string action,
        CancellationToken cancellationToken)
    {
        var project = await repository.FindProjectAsync(projectId, cancellationToken)
            ?? throw new PdmNotFoundException("项目不存在。");
        if (!await CanSubmitArchiveAsync(projectId, actor, role, cancellationToken))
        {
            var target = project.ParentProjectId is null ? "主项目图档" : string.Concat("子项目“", project.Code, "”");
            throw new UnauthorizedAccessException(string.Concat(
                "当前账号未被分配为", target, "的项目经理、主设计或工程师，不能", action, "。"));
        }

        return project;
    }


    private Task AuditAsync(string actor, string action, string entityType, string entityId, string detail, CancellationToken cancellationToken) =>
        repository.AppendAuditAsync(new AuditEntry(Guid.NewGuid(), timeProvider.GetUtcNow(), actor, action, entityType, entityId, detail), cancellationToken);

    private static IReadOnlyDictionary<string, string?> DrawingReviewProperties(
        DrawingReviewPackage package,
        DrawingReviewTarget target,
        string reviewer,
        string reviewerName,
        DateTimeOffset reviewedAt,
        string reviewedRevision) => new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            ["校对"] = reviewerName,
            ["PLM_审图状态"] = "已审核",
            ["PLM_审图单号"] = package.Number,
            ["PLM_审图对象"] = target == DrawingReviewTarget.Model3D ? "3D" : "2D",
            ["PLM_审核人账号"] = reviewer,
            ["PLM_审核时间"] = reviewedAt.ToString("yyyy-MM-dd HH:mm:ss zzz"),
            ["PLM_原审版本"] = reviewedRevision
        };

    /// <summary>
    /// 工作区里存的 is_complete 可能是旧口径算出的旧值；与发布快照比对/落快照前统一按当前口径重算，
    /// 否则会出现"BOM已补齐，但提交发布时提示BOM已变化/发布快照仍记着未完成"。
    /// </summary>
    private static BomItem[] WithCurrentCompleteness(IReadOnlyList<BomItem> items, BomKind kind, BomValidationRules validationRules) =>
        items.Select(item => item with { IsComplete = BomValidationFieldCatalog.IsComplete(item, kind, validationRules) }).ToArray();

    private async Task EnsureNonStandardDrawingReviewReadyAsync(
        Guid projectId,
        IReadOnlyList<BomItem> snapshot,
        CancellationToken cancellationToken,
        IReadOnlyList<Guid>? selectedBomItemIds = null,
        IReadOnlyList<ReleaseVersionBinding>? versionBindings = null, bool drawingBomRelease = false,
        IReadOnlySet<Guid>? reviewedSources = null)
    {
        // 送审前已核对工作行，图纸审核只处理本次范围内的冻结项。
        var effectiveItems = snapshot
            .Where(item => !item.IsManuallyExcluded && !item.IsPendingRemoval && !item.DeletedAt.HasValue)
            .Where(item => selectedBomItemIds is null || selectedBomItemIds.Contains(item.Id))
            .ToArray();
        var withoutDrawingSource = effectiveItems.Where(item => !item.SourceDocumentId.HasValue).Select(item => item.DrawingNumber).ToArray();
        if (withoutDrawingSource.Length > 0)
            throw new PdmRuleException($"以下非标件没有来源模型，无法定位2D工程图，不能进入非标件BOM审核发布：{string.Join("、", withoutDrawingSource.Take(12))}。");
        if (!drawingBomRelease && effectiveItems.Length > 0)
        {
            if (reviewedSources is null)
            {
                var referenceSnapshot = await repository.GetLatestReferenceSnapshotAsync(projectId, cancellationToken)
                    ?? throw new PdmRuleException("项目尚无最新设计树，不能核对非标件BOM来源。");
                reviewedSources = await RequireReleaseSourceUnitsAsync(projectId, effectiveItems,
                    await repository.GetSystemSettingsAsync(cancellationToken), cancellationToken, referenceSnapshot, frozenReview: true);
            }
            var missingSources = effectiveItems.Where(item => !reviewedSources.Contains(item.Id)).Select(item => item.DrawingNumber).ToList();
            if (missingSources.Count > 0)
                throw new PdmRuleException($"以下非标件未在最新设计树中找到对应BOM来源，不能发布：{string.Join("、", missingSources.Take(12))}{(missingSources.Count > 12 ? $"等{missingSources.Count}项" : string.Empty)}。");
        }
        var sourceItems = effectiveItems
            .GroupBy(item => item.SourceDocumentId!.Value)
            .Select(group => group.OrderBy(item => item.Sequence).First())
            .ToArray();
        if (sourceItems.Length == 0) return;
        var approvedPackages = (await repository.ListDrawingReviewPackagesAsync(projectId, cancellationToken))
            .Where(package => IsDrawingReviewApproved(package.State))
            .ToArray();
        if (approvedPackages.Length == 0)
            throw new PdmRuleException("非标件BOM尚无已完成的2D图纸审核，不能进入非标件BOM审核发布。");
        var drawingPairs = await DrawingModelPairing.ReadAsync(repository, projectId, cancellationToken);
        var relations = drawingPairs.Where(pair => pair.ModelDocumentId.HasValue)
            .Select(pair => new DocumentModelDrawingRelation(pair.ModelDocumentId!.Value, pair.DrawingDocumentId)).ToArray();
        var missing = new List<string>();
        foreach (var sourceItem in sourceItems)
        {
            var modelDocumentId = sourceItem.SourceDocumentId!.Value;
            var modelVersions = drawingBomRelease ? [] : await repository.ListDocumentVersionsAsync(modelDocumentId, cancellationToken);
            var boundModel = versionBindings?.FirstOrDefault(binding => binding.DocumentId == modelDocumentId && binding.Publish);
            var latestModel = boundModel is null ? modelVersions.OrderByDescending(version => version.CreatedAt).FirstOrDefault()
                : modelVersions.FirstOrDefault(version => version.Id == boundModel.VersionId);
            var drawingDocumentIds = relations
                .Where(relation => relation.ModelDocumentId == modelDocumentId)
                .Select(relation => relation.DrawingDocumentId)
                .Distinct()
                .ToArray();
            if (drawingDocumentIds.Length == 0) missing.Add($"{sourceItem.DrawingNumber}（缺少2D工程图）");
            foreach (var requiredDrawingDocumentId in drawingDocumentIds)
            {
                var drawingVersions = await repository.ListDocumentVersionsAsync(requiredDrawingDocumentId, cancellationToken);
                var boundDrawing = versionBindings?.FirstOrDefault(binding => binding.DocumentId == requiredDrawingDocumentId && binding.Publish);
                var latestDrawing = boundDrawing is null ? drawingVersions.OrderByDescending(version => version.CreatedAt).FirstOrDefault()
                    : drawingVersions.FirstOrDefault(version => version.Id == boundDrawing.VersionId);
                var matched = false;
                if (latestDrawing is not null && (!drawingBomRelease || versionBindings is null || boundDrawing is not null))
                {
                    foreach (var package in approvedPackages)
                    {
                        foreach (var reviewItem in package.Items.Where(item => item.ModelDocumentId == modelDocumentId
                                     && item.DrawingDocumentId == requiredDrawingDocumentId
                                     && IsDrawingReviewed(item.DrawingState)
                                     && item.EffectiveDrawingVersionId.HasValue
                                     && MatchesReviewedVersion(latestDrawing, item.EffectiveDrawingVersionId.Value, drawingVersions)
                                     && (drawingBomRelease || latestModel is not null && MatchesReviewedVersion(latestModel, item.EffectiveModelVersionId, modelVersions))))
                        {
                            if (package.Markups.Any(markup => markup.ItemId == reviewItem.Id
                                    && markup.Target == DrawingReviewTarget.Drawing2D
                                    && markup.Severity == DrawingReviewMarkupSeverity.Blocking
                                    && markup.State == DrawingReviewMarkupState.Open))
                                continue;
                            matched = true;
                            break;
                        }
                        if (matched) break;
                    }
                }
                if (!matched) missing.Add(sourceItem.DrawingNumber);
            }
        }
        if (drawingBomRelease && missing.Count > 0)
            throw new PdmRuleException($"以下非标件未找到对应的已审核2D图纸版本：{string.Join("、", missing.Take(12))}。请核对图纸及其审核记录，刷新发布草稿后重试。");
        if (missing.Count > 0)
            throw new PdmRuleException($"以下非标件的2D图纸尚未审核通过或审核后模型/2D版本已变化：{string.Join("、", missing.Take(12))}{(missing.Count > 12 ? $"等{missing.Count}项" : string.Empty)}。请核对模型与工程图后重新发起图纸审核。");
    }

    /// <summary>
    /// 主管批准后审核单进入属性写回阶段；写回由CAD客户端异步执行，是否写回完成不影响2D图纸审核结论。
    /// </summary>
    private static bool IsDrawingReviewApproved(DrawingReviewPackageState state) =>
        state is DrawingReviewPackageState.Approved or DrawingReviewPackageState.WritingProperties;

    private static bool IsDrawingReviewed(DrawingReviewTargetState state) =>
        state is DrawingReviewTargetState.Marked or DrawingReviewTargetState.Approved;

    private static bool MatchesReviewedVersion(
        DocumentVersion latest,
        Guid reviewedVersionId,
        IReadOnlyList<DocumentVersion> versions)
    {
        if (latest.Id == reviewedVersionId) return true;
        if (latest.Status != DocumentVersionStatus.Released || latest.SourceVersionId != reviewedVersionId) return false;
        // 正式版本沿用审批冻结源图；依据来源版本关系继承审核结论，不向原图写入版次或二维码。
        return latest.ReleasePackageId.HasValue && versions.Any(version => version.Id == reviewedVersionId);
    }

    private static BomKind ReleaseScopeBomKind(ReleaseScope scope) => scope switch
    {
        ReleaseScope.StandardLongLead or ReleaseScope.StandardFormal or ReleaseScope.StandardSupplement => BomKind.Standard,
        ReleaseScope.ElectricalLongLead or ReleaseScope.ElectricalFormal or ReleaseScope.ElectricalSupplement => BomKind.Electrical,
        ReleaseScope.NonStandardWithDrawing or ReleaseScope.NonStandardLongLead or ReleaseScope.NonStandardSupplement => BomKind.NonStandard,
        _ => throw new PdmRuleException("不支持的发布范围。")
    };

    private static bool IsLongLeadScope(ReleaseScope scope) =>
        scope is ReleaseScope.StandardLongLead or ReleaseScope.NonStandardLongLead or ReleaseScope.ElectricalLongLead;

    private static ReleaseScope FormalScopeForKind(BomKind kind) => kind switch
    {
        BomKind.Standard => ReleaseScope.StandardFormal,
        BomKind.NonStandard => ReleaseScope.NonStandardWithDrawing,
        BomKind.Electrical => ReleaseScope.ElectricalFormal,
        _ => throw new PdmRuleException("不支持的正式发布范围。")
    };

    private static IReadOnlyList<BomItem> PackageBomSnapshot(ReleasePackage package, BomKind kind) => kind switch
    {
        BomKind.Standard => package.StandardBomSnapshot,
        BomKind.NonStandard => package.NonStandardBomSnapshot,
        BomKind.Electrical => package.ElectricalBomSnapshot,
        _ => []
    };

    private static bool IsSupplementScope(ReleaseScope scope) =>
        scope is ReleaseScope.StandardSupplement or ReleaseScope.ElectricalSupplement or ReleaseScope.NonStandardSupplement;

    private static bool IsNonStandardScope(ReleaseScope scope) =>
        scope is ReleaseScope.NonStandardWithDrawing or ReleaseScope.NonStandardLongLead or ReleaseScope.NonStandardSupplement;

    private async Task<AuthorizationPolicy.ProjectGrantSnapshot> RequireReleaseScopeAsync(Guid projectId, ReleaseScope scope, string actor, string? operation, CancellationToken cancellationToken)
    {
        var access = await AuthorizationPolicy.ReadProjectGrantAsync(repository, projectId, actor, cancellationToken);
        if (scope == ReleaseScope.PlannedOutsidePurchase)
        {
            if (access?.Allows("release.view") != true || operation is not null && (!access.Allows(OutsidePermission)
                || !access.Allows(ProjectCenterPermissions.Write) || !access.Allows(ProjectCenterPermissions.Tab("release"))))
                throw new UnauthorizedAccessException("当前账号没有该项目的计划外购买操作权限。");
            if (operation is "release.create" or "release.edit")
                throw new PdmRuleException("请从计划外购买入口维护申请。");
            return access;
        }
        if (scope == ReleaseScope.ElectricalDrawing)
        {
            var permission = operation is null ? ElectricalDrawingReleasePermissions.View : ElectricalDrawingReleasePermissions.Submit;
            return (operation is null or "release.submit" or "release.withdraw" or "release.delete") && access?.Allows(permission) == true
                ? access : throw new UnauthorizedAccessException("当前账号没有该项目的电气图纸发布操作权限。");
        }
        // 授权基于发布包所属项目及实际类别。专用权限不能用于旧合并包、重试、铭牌或机械发布。
        var dedicated = ElectricalReleasePermissions.IsElectrical(scope) ? ElectricalReleasePermissions.ForOperation(operation) : null;
        if (access is null || !(access.Allows(PermissionCodes.ReleaseManage) && (operation is null || access.Allows(operation))
            || dedicated is not null && access.Allows(dedicated)))
            throw new UnauthorizedAccessException("当前账号没有该项目的相应发布操作权限。");
        if (scope == ReleaseScope.Nameplate)
        {
            if (operation is "release.withdraw" or null) return access;
            throw new PdmRuleException("铭牌发布包不能通过普通BOM发布流程操作，请在项目铭牌中处理。");
        }
        // 正式发布包也会引用其他类别的已发布基线，按本次实际操作范围校验。旧版合并包涉及两类。
        var combined = scope == ReleaseScope.LegacyCombined;
        var electrical = !combined && ReleaseScopeBomKind(scope) == BomKind.Electrical;
        if (!electrical && !access.Allows("release.mechanical"))
            throw new UnauthorizedAccessException("当前账号没有标准件／非标件发布权限，请核对权限中心配置。");
        if ((combined || electrical) && !access.Allows("bom.electrical.row.update"))
            throw new UnauthorizedAccessException("操作电气件发布包还需要该项目的电气件BOM明细编辑权限。");
        return access;
    }

    private static bool IsPublishableBomItem(BomItem item) =>
        !item.IsManuallyExcluded && !item.IsReleaseExcluded && !item.IsPendingRemoval && item.ReleaseConfirmation is null;

    private static string NormalizeDrawingPriority(string? value)
    {
        var normalized = value?.Trim() ?? "Normal";
        if (normalized is not ("Normal" or "Priority" or "Urgent"))
            throw new PdmRuleException("图纸紧急程度只能是普通、优先或紧急。");
        return normalized;
    }

    private static IReadOnlyDictionary<Guid, DrawingDeliveryOverride> NormalizeDrawingDeliveryOverrides(
        IReadOnlyDictionary<Guid, DrawingDeliveryOverride>? overrides)
    {
        var result = new Dictionary<Guid, DrawingDeliveryOverride>();
        foreach (var (documentId, item) in overrides ?? new Dictionary<Guid, DrawingDeliveryOverride>())
        {
            if (documentId == Guid.Empty) throw new PdmRuleException("逐图发图信息缺少图档标识。");
            result[documentId] = item with { Priority = NormalizeDrawingPriority(item.Priority) };
        }
        return result;
    }

    private static IReadOnlyDictionary<Guid, DrawingDeliveryOverride> NormalizeBomItemDeliveryOverrides(
        IReadOnlyDictionary<Guid, DrawingDeliveryOverride>? overrides, IEnumerable<Guid> selectedBomItemIds)
    {
        var selected = selectedBomItemIds.ToHashSet();
        var result = new Dictionary<Guid, DrawingDeliveryOverride>();
        foreach (var (bomItemId, item) in overrides ?? new Dictionary<Guid, DrawingDeliveryOverride>())
        {
            if (!selected.Contains(bomItemId)) continue;
            result[bomItemId] = item with { Priority = NormalizeDrawingPriority(item.Priority) };
        }
        return result;
    }

    private static int NormalizeWholeSetMultiplier(ReleaseScope scope, int multiplier)
    {
        if (IsLongLeadScope(scope)) return 1;
        if (multiplier is < 1 or > 1000)
            throw new PdmRuleException("整套倍率必须是1到1000之间的整数。");
        return multiplier;
    }

    private async Task<IReadOnlyList<ApprovalTask>> BuildApprovalTasksAsync(
        Guid packageId,
        ApprovalWorkflowTemplate workflow,
        Project project,
        string actor,
        CancellationToken cancellationToken, IReadOnlyDictionary<string, object?>? fields = null,
        IReadOnlyList<ApprovalTask>? frozenTasks = null)
    {
        var peerRoles = ElectricalApprovalPolicy.Validate(workflow);
        var users = await repository.ListUsersAsync(cancellationToken);
        var directory = await repository.GetOrganizationDirectoryAsync(cancellationToken);
        workflow = ApprovalNodeRules.ResolveRoute(workflow, users.FirstOrDefault(user => user.Username.Equals(actor, StringComparison.OrdinalIgnoreCase)),
            fields: ApprovalConditionRules.Context(project, actor, directory, fields));
        OrganizationUnit? primaryUnit = null;
        if (workflow.Steps.Any(step => step.AssigneeSource is ApprovalAssigneeSource.PrimaryUnitManager or ApprovalAssigneeSource.ParentUnitManager))
        {
            var primaryMembership = directory!.Memberships.FirstOrDefault(membership =>
                membership.IsPrimary && string.Equals(membership.Username, actor, StringComparison.OrdinalIgnoreCase));
            if (primaryMembership is null)
                throw new PdmRuleException($"提交人{actor}尚未配置主部门，无法生成组织审批节点。");
            primaryUnit = directory.Units.FirstOrDefault(unit => unit.Id == primaryMembership.UnitId && unit.IsActive)
                ?? throw new PdmRuleException($"提交人{actor}的主部门不存在或已停用，无法生成组织审批节点。");
            if (project.OrganizationId.HasValue && primaryUnit.OrganizationId != project.OrganizationId.Value)
                throw new PdmRuleException($"提交人{actor}的主部门不属于项目公司，无法生成组织审批节点。");
        }

        string? UnitManager(ApprovalWorkflowStepTemplate step)
        {
            if (directory is null) return null;
            var targetUnit = step.AssigneeSource == ApprovalAssigneeSource.FixedUnitManager
                ? directory.Units.FirstOrDefault(unit => unit.Id == step.FixedUnitId && unit.IsActive)
                    ?? throw new PdmRuleException($"审批节点“{step.Name}”指定的部门不存在或已停用，请更新审批模板。")
                : primaryUnit;
            if (targetUnit is null) return null;
            if (project.OrganizationId.HasValue && targetUnit.OrganizationId != project.OrganizationId.Value)
                throw new PdmRuleException($"审批节点“{step.Name}”指定的部门不属于项目公司，请选择本公司的部门。");
            if (step.AssigneeSource == ApprovalAssigneeSource.ParentUnitManager)
            {
                if (targetUnit.ParentUnitId is null)
                    throw new PdmRuleException($"组织“{targetUnit.Name}”没有上级部门，无法生成“{step.Name}”审批节点。");
                targetUnit = directory.Units.FirstOrDefault(unit => unit.Id == targetUnit.ParentUnitId.Value && unit.IsActive)
                    ?? throw new PdmRuleException($"组织的上级部门不存在或已停用，无法生成“{step.Name}”审批节点。");
            }

            var assignment = directory.Managers.FirstOrDefault(item => item.UnitId == targetUnit.Id);
            var manager = NullIfWhiteSpace(assignment?.PrimaryManager);
            if (manager is null)
            {
                var reason = assignment?.CollaborativeManagers.Count > 0 ? "仅配置了协同负责人" : "未读取到主负责人";
                throw new PdmRuleException($"“{step.Name}”绑定的部门“{targetUnit.Name}”（{targetUnit.Code}）{reason}。请在项目所属公司的“用户设置 → 组织关系”中核对主负责人及审批流程绑定的部门。");
            }
            if (!IsActiveMemberOfOrganization(directory, manager, targetUnit.OrganizationId))
                throw new PdmRuleException($"部门“{targetUnit.Name}”（{targetUnit.Code}）的主负责人不存在、已停用或不属于该公司，请在组织关系中核对。");
            return manager;
        }

        var assignedElectrical = ElectricalApprovalPolicy.UsesAssignedNodes(workflow);
        var drawingWorkflow = workflow.Code == ElectricalReleaseWorkflow.DrawingCode;
        var managerFinal = ElectricalApprovalPolicy.UsesManagerFinal(workflow);
        var authorization = peerRoles is not null || drawingWorkflow || managerFinal
            ? await repository.GetAuthorizationSettingsAsync(cancellationToken) : null;
        var tasks = new List<ApprovalTask>(workflow.Steps.Count);
        for (var index = 0; index < workflow.Steps.Count; index++)
        {
            var step = workflow.Steps[index];
            var group = await ApprovalNodeRules.ResolveGroupAsync(repository, step, project, users, cancellationToken,
                approvalPermission: PermissionCodes.ReleaseNodeApprove);
            var frozen = frozenTasks?.Single(task => task.Stage == step.Stage);
            var copy = frozen is null ? await ApprovalNodeCopies.ResolveAsync(repository, step, project, actor, users, cancellationToken)
                : frozen.Participants?.CopyOnApproval;
            var assignee = step.AssigneeSource switch
            {
                ApprovalAssigneeSource.Role or ApprovalAssigneeSource.DepartmentMembers or ApprovalAssigneeSource.ParallelDepartments => group!.Members[0],
                ApprovalAssigneeSource.Submitter => actor,
                ApprovalAssigneeSource.ProjectDesignLead => project.DesignLead,
                ApprovalAssigneeSource.FixedUser => step.FixedAssignee,
                ApprovalAssigneeSource.PrimaryUnitManager or ApprovalAssigneeSource.ParentUnitManager or ApprovalAssigneeSource.FixedUnitManager => UnitManager(step),
                _ => null
            };
            assignee = NullIfWhiteSpace(assignee);
            if (assignee is null)
                throw new PdmRuleException($"审批模板“{workflow.Name}”的“{step.Name}”尚未配置审批人。");
            var assignedUser = users.FirstOrDefault(user => user.IsActive && string.Equals(user.Username, assignee, StringComparison.OrdinalIgnoreCase));
            if (assignedUser is null || !WorkflowApprovalPolicy.Eligible(assignedUser, project))
                throw new PdmRuleException($"审批节点“{step.Name}”的处理人不存在、已停用或不属于当前公司。");
            if (step.AssigneeSource == ApprovalAssigneeSource.FixedUser && project.OrganizationId.HasValue
                && assignedUser.CompanyId.HasValue && assignedUser.CompanyId != project.OrganizationId)
                throw new PdmRuleException($"审批节点“{step.Name}”的指定人员不属于项目公司，请重新选择。");
            if (assignedElectrical && index > 0)
            {
                if (drawingWorkflow)
                {
                    var names = (group?.Members ?? [assignee]).ToHashSet(StringComparer.OrdinalIgnoreCase);
                    var eligible = project.OrganizationId is Guid company
                        ? users.Where(user => user.IsActive && user.CompanyId == company && names.Contains(user.Username)
                            && AuthorizationPolicy.GlobalAllows(authorization!, user, company, ElectricalDrawingReleasePermissions.Final))
                            .Select(user => user.Username).Order(StringComparer.OrdinalIgnoreCase).ToArray() : [];
                    if (eligible.Length == 0)
                        throw new PdmRuleException("当前公司没有具备电气图纸终审权限的有效审批人，请检查流程和权限中心。");
                    group = new ApprovalGroup(eligible, group?.RequireAll ?? false, []);
                }
                group = (managerFinal
                    ? ElectricalApprovalPolicy.AssignedManager(step, assignedUser, actor, project.OrganizationId, directory!, authorization!)
                    : ElectricalApprovalPolicy.AssignedGroup(step, group, assignee, actor))
                    with { NoteHistory = frozen?.Participants?.NoteHistory ?? [] };
                assignee = group.Members[0];
            }
            else if (peerRoles is not null && index > 0)
            {
                group = ElectricalApprovalPolicy.Resolve(step.Stage, assignee, actor, project.OrganizationId, peerRoles, users, authorization!)
                    with { NoteHistory = frozen?.Participants?.NoteHistory ?? [] };
                assignee = group.Members[0];
            }
            tasks.Add(new ApprovalTask(frozen?.Id ?? Guid.NewGuid(), packageId, step.Stage, assignee, null, null, null, null)
            {
                Participants = ApprovalNodeRules.Freeze(group, assignee,
                    (assignedElectrical || peerRoles is not null) && index > 0 ? (step.Policy ?? new()) with { DisableTransfer = true } : step.Policy, copy),
                StepOrder = index + 1,
                StepName = step.Name
            });
        }
        return tasks;
    }

    private async Task EnsureReleaseScopeAvailableAsync(
        Guid projectId,
        ReleaseScope requestedScope,
        IReadOnlyCollection<BomItem> requestedBomItems,
        IReadOnlyCollection<BomItem> currentBomItems,
        CancellationToken cancellationToken,
        Guid? excludedReleasePackageId = null,
        Guid? rootDocumentId = null,
        bool hasConfirmedRemovals = false)
    {
        if (requestedBomItems.Count == 0 && !hasConfirmedRemovals) throw new PdmRuleException("本次没有需要发布的物料；已确认无需发布的修改不会自动纳入。");
        var confirmedModels = new HashSet<Guid>();
        BomKind[] sourceKinds = IsProjectElectricalBomRelease(requestedScope, rootDocumentId)
            ? [] : [BomKind.Standard, BomKind.NonStandard, BomKind.Electrical];
        foreach (var kind in sourceKinds)
            confirmedModels.UnionWith((await repository.GetBomAsync(projectId, kind, cancellationToken))
                .Where(item => item.ReleaseConfirmation is not null && item.SourceDocumentId.HasValue)
                .Select(item => item.SourceDocumentId!.Value));
        if (!IsDrawingBomRelease(requestedScope) && confirmedModels.Count > 0)
        {
            var reference = rootDocumentId.HasValue
                ? await repository.GetProjectReferenceRootAsync(projectId, rootDocumentId.Value, cancellationToken)
                : await repository.GetLatestReferenceSnapshotAsync(projectId, cancellationToken);
            var requestedModels = requestedBomItems.Where(item => item.SourceDocumentId.HasValue).Select(item => item.SourceDocumentId!.Value).ToHashSet();
            var dependencies = reference is null ? [] : FlattenOpenNodes(reference.Root)
                .Where(node => node.DocumentId.HasValue && requestedModels.Contains(node.DocumentId.Value))
                .SelectMany(node => FlattenOpenNodes(node)).Where(node => node.DocumentId.HasValue && confirmedModels.Contains(node.DocumentId.Value))
                .DistinctBy(node => node.DocumentId).ToArray();
            foreach (var dependency in dependencies)
            {
                var history = await repository.ListDocumentVersionsAsync(dependency.DocumentId!.Value, cancellationToken);
                var referenced = history.FirstOrDefault(version => version.Revision.Display == dependency.Revision?.Display);
                var formal = history.Where(version => version.Status == DocumentVersionStatus.Released).OrderByDescending(version => version.CreatedAt).FirstOrDefault();
                if (referenced is null || formal is null || !string.Equals(referenced.Sha256, formal.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new PdmRuleException($"发布图档依赖{dependency.FileName}的工作修改，但该项已确认本次无需发布。请在BOM中撤销确认并纳入发布，或将装配引用恢复为正式版后重试。");
            }
        }
        var packages = (await repository.ListReleasePackagesAsync(projectId, cancellationToken))
            .Where(package => package.Id != excludedReleasePackageId
                && (!rootDocumentId.HasValue || !package.RootDocumentId.HasValue || package.RootDocumentId == rootDocumentId)).ToArray();
        var targetKind = ReleaseScopeBomKind(requestedScope);
        var formalScope = FormalScopeForKind(targetKind);
        if (requestedScope == formalScope || IsLongLeadScope(requestedScope))
            RequireNoPublishedBaseline(packages, targetKind, requestedScope);
        if (IsLongLeadScope(requestedScope))
        {
            var requestedIds = requestedBomItems.Select(item => item.Id).ToHashSet();
            var requestedTrackingIds = requestedBomItems.Select(item => item.ReleaseTrackingId).ToHashSet();
            static string MaterialKey(BomItem item) => BomReleaseAggregation.MaterialKey(item);
            var requestedKeys = requestedBomItems.Select(MaterialKey).ToHashSet(StringComparer.OrdinalIgnoreCase);
            RequireLongLeadCapacity(requestedScope, targetKind, requestedBomItems, currentBomItems, packages);
            var activeLongLead = packages.FirstOrDefault(package =>
                package.Scope == requestedScope
                && (package.State == ReleasePackageState.Draft || BomReleaseLock.ActiveStates.Contains(package.State))
                && (package.SelectedBomItemIds.Any(requestedIds.Contains)
                    || PackageBomSnapshot(package, targetKind).Any(item => requestedTrackingIds.Contains(item.ReleaseTrackingId)
                        || requestedKeys.Contains(MaterialKey(item)))));
            if (activeLongLead is not null)
                throw new PdmConflictException($"发布包{activeLongLead.Number}已包含本次选择的长交期物料；同一物料不能同时进入多个长交期发布包。");
            return;
        }
        var active = packages.FirstOrDefault(package =>
            package.State != ReleasePackageState.Published
            && (package.Scope == ReleaseScope.LegacyCombined && PackageBomVersionIds(package).Length == 3
                || package.Scope is not (ReleaseScope.LegacyCombined or ReleaseScope.Nameplate or ReleaseScope.ElectricalDrawing or ReleaseScope.PlannedOutsidePurchase)
                    && !IsLongLeadScope(package.Scope) && ReleaseScopeBomKind(package.Scope) == targetKind));
        if (active is not null)
            throw new PdmConflictException($"发布包{active.Number}尚未完成，请先处理该发布包再创建同类{BomName(targetKind)}正式或增补发布。");
    }

    private static FormalSupplementPolicy FormalSupplementPolicyForScope(FormalSupplementPolicies policies, ReleaseScope scope) =>
        scope is ReleaseScope.StandardFormal or ReleaseScope.StandardSupplement or ReleaseScope.NonStandardWithDrawing or ReleaseScope.NonStandardSupplement ? policies.Standard
        : scope is ReleaseScope.ElectricalFormal or ReleaseScope.ElectricalSupplement ? policies.Electrical
        : throw new ArgumentOutOfRangeException(nameof(scope), scope, "发布范围不适用正式补充规则。");

    private static bool ContainsFormalSupplementReason(ReleasePackage package) =>
        package.ChangeReasonSelections.Any(item => item.CategoryCode == "FormalSupplement")
        || (package.ChangeReason ?? string.Empty).Split('；', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Any(item => string.Equals(item, "正式补充", StringComparison.OrdinalIgnoreCase));

    private static bool IsBaselineScope(ReleaseScope scope, BomKind kind) =>
        scope == FormalScopeForKind(kind) || IsSupplementScope(scope) && ReleaseScopeBomKind(scope) == kind;

    private static void RequireNoPublishedBaseline(IEnumerable<ReleasePackage> packages, BomKind kind, ReleaseScope requestedScope)
    {
        var baseline = packages.FirstOrDefault(item => item.State == ReleasePackageState.Published && IsBaselineScope(item.Scope, kind));
        if (baseline is null) return;
        var previous = IsSupplementScope(baseline.Scope) ? "增补版" : "正式版";
        throw new PdmRuleException(IsLongLeadScope(requestedScope)
            ? $"{BomKindLabel(kind)}{previous}已发布，不能再提前发布长交期件，请使用增补/变更。"
            : $"{BomKindLabel(kind)}{previous}已发布，后续只能发起增补/变更。");
    }

    private async Task<(FormalSupplementPolicy? Policy, ReleasePackage? Previous)> ReadSupplementContextAsync(
        Guid projectId,
        ReleaseScope supplementScope,
        IReadOnlyList<ReleaseChangeReasonSelection> selections,
        FormalSupplementPolicies configuredPolicies,
        Guid? rootDocumentId,
        CancellationToken cancellationToken,
        Guid? excludedReleasePackageId = null)
    {
        var kind = ReleaseScopeBomKind(supplementScope);
        var formalScope = FormalScopeForKind(kind);
        var packages = (await repository.ListReleasePackagesAsync(projectId, cancellationToken))
            .Where(package => package.Id != excludedReleasePackageId).ToArray();
        // 选择校验与合并共用同一份发布记录。没有发布包时不可把独立导入的旧版本当作本次下发范围。
        var previous = LatestPublishedBaseline(packages, kind, rootDocumentId);
        var formal = packages
            .Where(package => package.Scope == formalScope && package.State == ReleasePackageState.Published && package.PublishedAt.HasValue)
            .OrderBy(package => package.PublishedAt)
            .FirstOrDefault();
        var formalReason = selections.Any(item => item.CategoryCode == "FormalSupplement");
        if (formal is null)
        {
            if (formalReason)
                throw new PdmRuleException($"{BomName(kind)}尚未完成首次正式发布，不能选择“正式补充”，请选择实际变更原因。");
            return (null, previous);
        }
        var policy = formal.FormalSupplementPolicySnapshotted
            ? new FormalSupplementPolicy(formal.FormalSupplementMaximumCount, formal.FormalSupplementValidDays)
            : FormalSupplementPolicyForScope(configuredPolicies, supplementScope);
        if (!formalReason) return (policy, previous);

        if (policy.ValidDays is int validDays)
        {
            var validUntil = formal.PublishedAt!.Value.AddDays(validDays);
            if (timeProvider.GetUtcNow() > validUntil)
                throw new PdmRuleException($"正式补充有效期已于{validUntil.ToOffset(TimeSpan.FromHours(8)):yyyy-MM-dd HH:mm}结束，请选择实际问题原因。");
        }
        if (policy.MaximumCount is int maximumCount)
        {
            var occupied = packages.Count(package =>
                package.Scope == supplementScope
                && package.State is ReleasePackageState.Published or ReleasePackageState.ProcessReview or ReleasePackageState.Approval or ReleasePackageState.Publishing
                && ContainsFormalSupplementReason(package));
            if (occupied >= maximumCount)
                throw new PdmRuleException($"正式补充次数已用完（{occupied}/{maximumCount}），请选择实际问题原因。");
        }
        return (policy, previous);
    }

    public static bool BlocksMechanicalBom(BomReleaseLock package) =>
        BlocksBom(package, [BomKind.Standard, BomKind.NonStandard]);

    public static bool BlocksBom(BomReleaseLock package, IReadOnlyCollection<BomKind> kinds) =>
        kinds.Any(package.LocksAll);

    private async Task EnsureBomRowsAvailableAsync(Guid projectId, IEnumerable<BomItem> rows, CancellationToken ct)
    {
        BomReleaseLock.EnsureAvailable(await repository.ListActiveBomLocksAsync(projectId, ct), rows);
    }

    // Only whole-set multipliers and declaring the BOM empty affect every item in a discipline.
    private async Task EnsureBomChangeAllowedAsync(Guid projectId, CancellationToken cancellationToken, params BomKind[] changedKinds)
    {
        if ((await repository.ListActiveBomLocksAsync(projectId, cancellationToken)).Any(entry => changedKinds.Any(entry.Covers)))
            throw new PdmConflictException("本类BOM有物料正在审批或发布，暂时不能调整整套倍率或声明空表。");
    }

    private static Guid[] PackageBomVersionIds(ReleasePackage package) =>
        new[] { package.StandardBomVersionId, package.NonStandardBomVersionId, package.ElectricalBomVersionId }
            .Where(id => id.HasValue).Select(id => id!.Value).Distinct().ToArray();

    private async Task<BomItem[]> WorkDraftItemsAsync(Guid projectId, BomKind kind, CancellationToken ct,
        IReadOnlyList<BomItem>? source = null) =>
        (await ReadCurrentBomAsync(projectId, kind, ct, source)).Where(IsPublishableBomItem).OrderBy(item => item.Sequence).ToArray();

    private async Task SyncBomDraftAsync(Guid projectId, BomKind kind, string actor, CancellationToken cancellationToken)
    {
        var items = await WorkDraftItemsAsync(projectId, kind, cancellationToken);
        await repository.SaveBomDraftAsync(projectId, kind, items, actor, cancellationToken);
    }

    private async Task<BomItem[]> SupplementSnapshotItemsAsync(Guid projectId, ReleaseScope scope, BomKind kind,
        IReadOnlyList<BomItem> selected, ReleasePackage? previousRelease, CancellationToken cancellationToken, IReadOnlyList<Guid>? confirmedRemovedIds = null)
    {
        if (!IsSupplementScope(scope))
        {
            if (confirmedRemovedIds?.Count > 0) throw new PdmRuleException("只有增补/变更发布可以确认删除正式物料。");
            return selected.ToArray();
        }
        if (previousRelease is null && confirmedRemovedIds is not { Count: > 0 }) return selected.ToArray();
        var current = await ReadCurrentBomAsync(projectId, kind, cancellationToken);
        var baseline = BomSummaryProjection.BaselineForSelectedTotals(BaselineItems(previousRelease, kind), current, selected, confirmedRemovedIds);
        try { return BomSupplementSnapshot.Merge(current.Where(item => !item.IsManuallyExcluded && !item.IsPendingRemoval).ToArray(), selected, baseline, confirmedRemovedIds); }
        catch (InvalidOperationException error) { throw new PdmRuleException(error.Message); }
    }

    private async Task<BomVersion> ResolveBomVersionForReleaseAsync(
        Guid projectId,
        BomKind kind,
        IReadOnlyList<BomItem> currentItems,
        string actor,
        string changeNumber,
        string changeReason,
        string effectiveSerialFrom,
        string? effectiveSerialTo,
        BomValidationRules validationRules,
        CancellationToken cancellationToken,
        bool newBatch = false)
    {
        HistoricalReleaseGuard.RequireAllowed(currentItems);
        var versions = await repository.ListBomVersionsAsync(projectId, kind, cancellationToken);
        var draft = versions.FirstOrDefault(version => version.State == BomVersionState.Draft);
        var latestReleased = versions.FirstOrDefault(version => version.State == BomVersionState.Released);
        var multiplier = await CurrentBomMultiplierAsync(projectId, kind, cancellationToken);
        // 发布快照必须带当前口径的资料完整性：仓库里存的 is_complete 是旧值，
        // 直接落快照会让U9C同步把已补齐的子件仍然判成"未完成分类或料号确认"。
        var releaseItems = WithCurrentCompleteness(currentItems, kind, validationRules);
        if (kind == BomKind.Standard && bomFiles is not null)
            releaseItems = (await bomFiles.CaptureAsync(releaseItems, cancellationToken)).ToArray();
        BomVersion selected;
        if (draft is not null)
        {
            selected = await repository.SaveBomDraftAsync(projectId, kind, releaseItems, actor, cancellationToken);
        }
        else if (!newBatch && latestReleased is not null && latestReleased.WholeSetMultiplier == multiplier && BomSnapshotsEqual(latestReleased.Items, releaseItems))
        {
            return latestReleased;
        }
        else
        {
            selected = await repository.SaveBomDraftAsync(projectId, kind, releaseItems, actor, cancellationToken);
        }
        // 审批期间创建的工作草稿可能指向其后被撤回的版本。发布时绑定当前正式基线。
        return await repository.UpdateBomVersionReleaseInfoAsync(
            selected.Id,
            latestReleased?.Id,
            changeNumber,
            changeReason,
            effectiveSerialFrom,
            effectiveSerialTo,
            validationRules.RequiredFields(kind),
            cancellationToken);
    }

    private static BomItem[] SelectLongLeadItems(
        BomKind kind,
        IReadOnlyList<BomItem> currentItems,
        IReadOnlyList<Guid>? selectedBomItemIds,
        IReadOnlyDictionary<Guid, decimal>? selectedBomItemQuantities)
    {
        var label = BomKindLabel(kind);
        var selectedIds = (selectedBomItemIds ?? []).Distinct().ToHashSet();
        if (selectedIds.Count == 0) throw new PdmRuleException($"长交期发布必须至少选择一个{label}物料。");
        var selectedItems = currentItems.Where(item => selectedIds.Contains(item.Id)).ToArray();
        if (selectedItems.Length != selectedIds.Count)
            throw new PdmRuleException($"长交期发布选择中包含已删除或不属于{BomName(kind)}的物料。");
        HistoricalReleaseGuard.RequireAllowed(selectedItems);
        if (selectedBomItemQuantities is null) return selectedItems;
        if (selectedBomItemQuantities.Keys.Any(id => !selectedIds.Contains(id)))
            throw new PdmRuleException($"长交期发布数量中包含未选择的{label}物料。");
        return selectedItems.Select(item =>
        {
            var quantity = selectedBomItemQuantities.GetValueOrDefault(item.Id, item.Quantity);
            if (quantity <= 0 || quantity > item.Quantity)
                throw new PdmRuleException($"物料{item.DrawingNumber}的长交期发布数量必须大于0且不能超过当前BOM数量{item.Quantity}。");
            return item with { Quantity = quantity };
        }).ToArray();
    }

    /// <summary>
    /// 正式发布与增补/变更必须明确本次范围；空选择不能扩展为整个BOM。
    /// 正式发布按当前BOM整组选择；增补/变更只要求本次变化的同料号+单位实例整组选择。
    /// </summary>
    private static BomItem[] SelectScopedReleaseItems(
        BomKind kind,
        IReadOnlyList<BomItem> items,
        IReadOnlyList<Guid>? selectedBomItemIds, bool allowRemovalOnly = false, IReadOnlyList<BomItem>? previousItems = null,
        int multiplier = 1, int previousMultiplier = 1)
    {
        var selectedIds = (selectedBomItemIds ?? []).Distinct().ToHashSet();
        if (selectedIds.Count == 0)
        {
            if (allowRemovalOnly) return [];
            throw new PdmRuleException("请选择本次发布的物料；未选择不会自动发布整个BOM。");
        }
        var selectedItems = items.Where(item => selectedIds.Contains(item.Id)).ToArray();
        if (selectedItems.Length != selectedIds.Count)
            throw new PdmRuleException($"发布范围选择中包含已删除或不属于{BomName(kind)}的物料。");

        static string MaterialKey(BomItem item) => string.IsNullOrWhiteSpace(item.DrawingNumber)
            ? $"item:{item.Id:N}"
            : $"material:{BomReleaseAggregation.MaterialKey(item)}";
        var partiallySelectedGroup = (previousItems is null ? items : BomSupplementSnapshot.ChangedItems(items, previousItems, multiplier, previousMultiplier))
            .GroupBy(MaterialKey, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault(group => group.Any(item => selectedIds.Contains(item.Id)) && group.Any(item => !selectedIds.Contains(item.Id)));
        if (partiallySelectedGroup is not null)
            throw new PdmRuleException($"同一料号和单位的物料必须整组选择，物料{partiallySelectedGroup.First().DrawingNumber}存在未同时选择的BOM实例。");
        return selectedItems;
    }

    private async Task<BomItem[]> SelectScopedReleaseItemsAsync(Guid projectId, ReleaseScope scope, BomKind kind,
        IReadOnlyList<BomItem> items, IReadOnlyList<Guid>? selectedIds, IReadOnlyList<Guid>? removedIds, int multiplier, ReleasePackage? previousRelease, CancellationToken cancellationToken, bool configured = false)
    {
        var configuredCount = configured ? selectedIds?.Count : null;
        // 首次 PLM 发布不把原封未动的历史需求再次下发。
        if (items.Any(item => item.HistoricalOrigin is not null))
        {
            // 明确勾选受限项时须提示，不能在过滤原始未变更需求时将其悄悄丢弃。
            var requested = selectedIds?.ToHashSet() ?? [];
            HistoricalReleaseGuard.RequireAllowed(items.Where(row => requested.Contains(row.Id)));
            var prior = BaselineItems(previousRelease, kind);
            var unchanged = HistoricalReleaseGuard.UnchangedIds(items, prior);
            // 仅在申请发布内容相同的关联非标件时，批量复核是否确有图纸升版或关联变化。
            if (kind == BomKind.NonStandard && items.Any(row => row.SourceDocumentId.HasValue
                && requested.Contains(row.Id) && unchanged.Contains(row.Id)))
            {
                var drawings = await BuildDrawingReviewCandidatesAsync(projectId, cancellationToken);
                var changedModels = drawings.Where(entry => entry.Candidate.HasUnreleasedDrawingChanges)
                    .Select(entry => entry.Candidate.ModelDocumentId).OfType<Guid>().ToHashSet();
                unchanged.ExceptWith(items.Where(row => row.SourceDocumentId is Guid model && changedModels.Contains(model))
                    .Select(row => row.Id));
            }
            // 已冻结且未变化的明细仍需参与整套倍率和删除校验，只从本次下发范围排除。
            var priorIds = prior.Select(row => row.Id).ToHashSet();
            items = items.Where(row => !unchanged.Contains(row.Id) || priorIds.Contains(row.Id)).ToArray();
            if (selectedIds is not null) selectedIds = selectedIds.Where(id => !unchanged.Contains(id)).ToArray();
            if ((items.Count == 0 || selectedIds is { Count: 0 }) && removedIds is not { Count: > 0 })
                throw new PdmRuleException("历史基线暂无变化，无需重复发布。");
        }
        if (scope is ReleaseScope.NonStandardWithDrawing or ReleaseScope.NonStandardSupplement)
        {
            var pairs = await DrawingModelPairing.ReadAsync(repository, projectId, cancellationToken);
            var references = DrawingModelPairing.ReferenceOnlyModelIds(pairs);
            var selectedModels = items.Where(item => selectedIds is null || selectedIds.Contains(item.Id))
                .Where(item => item.SourceDocumentId.HasValue).Select(item => item.SourceDocumentId!.Value).ToHashSet();
            var uncertain = pairs.FirstOrDefault(pair => pair.Issue is not null && pair.ReferencedModelIds.Overlaps(selectedModels));
            if (uncertain is not null) throw new PdmRuleException(uncertain.Issue!);
            var orphan = selectedModels.FirstOrDefault(id => references.Contains(id)
                && !pairs.Any(pair => pair.ReferencedModelIds.Contains(id) && pair.ModelDocumentId is Guid model && selectedModels.Contains(model)));
            if (orphan != Guid.Empty) throw new PdmRuleException("所选零件仅为装配图的引用模型，不能凭装配图独立发布。请选择对应装配体，或为零件关联独立工程图后再发布。");
            items = items.Where(item => !item.SourceDocumentId.HasValue || !references.Contains(item.SourceDocumentId.Value)).ToArray();
            if (selectedIds is not null) selectedIds = selectedIds.Where(id => items.Any(item => item.Id == id)).ToArray();
        }
        if (configured)
        {
            var configuredIds = selectedIds?.ToHashSet() ?? [];
            var matched = items.Where(item => configuredIds.Contains(item.Id)).ToArray();
            if (configuredIds.Count == 0 || matched.Length != configuredCount)
                throw new PdmConflictException("配置中的部分物料已不可发布，请在 BOM 页更新单套配置。");
            return matched;
        }
        if (!IsSupplementScope(scope)) return SelectScopedReleaseItems(kind, items, selectedIds, removedIds?.Count > 0);
        var previous = BaselineItems(previousRelease, kind);
        var previousMultiplier = Math.Max(1, previousRelease?.WholeSetMultiplier ?? multiplier);
        var selected = SelectScopedReleaseItems(kind, items, selectedIds, removedIds?.Count > 0, previous, multiplier, previousMultiplier);
        if (multiplier != previousMultiplier)
        {
            var ids = selected.Select(item => item.Id).ToHashSet();
            if (BomSupplementSnapshot.ChangedItems(items, previous, multiplier, previousMultiplier).Any(item => !ids.Contains(item.Id)))
                throw new PdmRuleException("BOM整套倍率已变化，必须确认全部受影响的物料，不能将部分变更顺延。");
            var currentIds = items.Select(item => item.Id).ToHashSet();
            var baseline = BomSummaryProjection.BaselineForSelectedTotals(previous, await ReadCurrentBomAsync(projectId, kind, cancellationToken), selected, removedIds);
            if (BomSupplementSnapshot.Merge(items, selected, baseline, removedIds).Any(item => !currentIds.Contains(item.Id)))
                throw new PdmRuleException("BOM整套倍率已变化，存在尚未确认处理的历史物料；请恢复发布或撤销无需发布确认，并处理全部删除项后重试。");
        }
        return selected;
    }

    private async Task RequireCurrentBomMultiplierAsync(Guid projectId, BomKind kind, int multiplier, CancellationToken cancellationToken)
    {
        if (await CurrentBomMultiplierAsync(projectId, kind, cancellationToken) != multiplier)
            throw new PdmConflictException("整套倍率已在BOM页面调整，请刷新BOM并更新发布草稿后重试。");
    }

    private async Task<int> CurrentBomMultiplierAsync(Guid projectId, BomKind kind, CancellationToken cancellationToken)
    {
        var current = await repository.FindLatestBomVersionAsync(projectId, kind, null, cancellationToken);
        if (current is not null && (current.IsMultiplierOverridden || current.State == BomVersionState.InReview)) return current.WholeSetMultiplier;
        var project = await repository.FindProjectAsync(projectId, cancellationToken) ?? throw new PdmNotFoundException("项目不存在。");
        return project.Quantity;
    }

    private static ReleasePackage? LatestPublishedBaseline(IEnumerable<ReleasePackage> packages, BomKind kind, Guid? rootDocumentId) =>
        packages.Where(package => package.State == ReleasePackageState.Published && package.PublishedAt.HasValue
                && (!rootDocumentId.HasValue || !package.RootDocumentId.HasValue || package.RootDocumentId == rootDocumentId)
                && (package.Scope == ReleaseScope.LegacyCombined || IsBaselineScope(package.Scope, kind)))
            .OrderByDescending(package => package.PublishedAt).ThenByDescending(package => package.CreatedAt)
            .ThenByDescending(package => package.Number, StringComparer.Ordinal).FirstOrDefault();

    private static IReadOnlyList<BomItem> BaselineItems(ReleasePackage? previous, BomKind kind)
    {
        if (previous is null) return [];
        var snapshot = PackageBomSnapshot(previous, kind);
        if (snapshot.Count == 0 && previous.Scope == ReleaseScope.LegacyCombined && kind != BomKind.Electrical)
            snapshot = previous.MechanicalBomSnapshot.Where(item => kind == BomKind.Standard ? item.Kind == BomKind.Standard : item.Kind is BomKind.NonStandard or BomKind.Mechanical).ToArray();
        return snapshot;
    }

    private async Task<(IReadOnlyList<BomItem> Items, int Multiplier)> ReleasedBomBaselineAsync(Guid projectId, BomKind kind, CancellationToken cancellationToken)
    {
        var previous = LatestPublishedBaseline(await repository.ListReleasePackagesAsync(projectId, cancellationToken), kind, null);
        if (previous is not null) return (BaselineItems(previous, kind), Math.Max(1, previous.WholeSetMultiplier));
        var version = await repository.FindLatestBomVersionAsync(projectId, kind, BomVersionState.Released, cancellationToken);
        return (version?.Items ?? [], version?.WholeSetMultiplier ?? 1);
    }

    private static bool BomSnapshotsEqual(IReadOnlyList<BomItem> left, IReadOnlyList<BomItem> right)
    {
        if (left.Count != right.Count) return false;
        if (left.Count == 0) return true;

        // 行顺序不属于发布内容。两侧 ID 顺序相同时，按相同下标比较等价于同时稳定排序。
        for (var i = 0; i < left.Count; i++)
        {
            if (left[i].Id == right[i].Id) continue;
            left = left.OrderBy(row => row.Id).ToArray();
            right = right.OrderBy(row => row.Id).ToArray();
            break;
        }

        var equivalent = true;
        for (var i = 0; i < left.Count; i++)
        {
            var before = left[i];
            var after = right[i];
            if (ReferenceEquals(before, after)) continue;
            if (before.Id != after.Id || before.Sequence != after.Sequence || before.Quantity != after.Quantity
                || before.Kind != after.Kind || before.IsComplete != after.IsComplete
                || before.DrawingNumber != after.DrawingNumber || before.Unit != after.Unit
                || before.Revision != after.Revision || before.Name != after.Name
                || before.Brand != after.Brand || before.Remark != after.Remark
                || before.Material != after.Material || before.Specification != after.Specification) return false;

            // 仅在子对象均为同一引用时使用记录相等。DateTimeOffset 的默认相等忽略偏移，
            // 发布快照的 JSON 会保留偏移，因此也要逐项核对。
            equivalent = equivalent
                && before.DeletedAt?.Offset == after.DeletedAt?.Offset
                && ReferenceEquals(before.NameplateContent, after.NameplateContent)
                && ReferenceEquals(before.OutsidePurchaseOrigin, after.OutsidePurchaseOrigin)
                && ReferenceEquals(before.MaintainedItem, after.MaintainedItem)
                && ReferenceEquals(before.SummaryItemIds, after.SummaryItemIds)
                && ReferenceEquals(before.InventoryReplacementOriginalMaterialCodes, after.InventoryReplacementOriginalMaterialCodes)
                && ReferenceEquals(before.RelationAllocations, after.RelationAllocations)
                && ReferenceEquals(before.EngineeringKitRelationAllocations, after.EngineeringKitRelationAllocations)
                && ForReleaseComparison(before) == ForReleaseComparison(after);
        }

        // 配套清单从数据库重新读取后是新对象，按完整内容比较，并保留数值等价（1 与 1.0000）。
        return equivalent || JsonElement.DeepEquals(
            JsonSerializer.SerializeToElement(left.Select(ForReleaseComparison)),
            JsonSerializer.SerializeToElement(right.Select(ForReleaseComparison)));
    }

    private static BomItem ForReleaseComparison(BomItem item) => item with
    {
        SourceQuantityState = null,
        Files = null,
        ReleaseReviewToken = null,
        ReleaseReviewTokens = null,
        ReleaseConfirmation = null,
        IsWearPart = false,
        ImpactStage = null,
        IsManuallyOverridden = false,
        ReconciliationStatus = null,
        ReconciliationNote = null,
        ReconciliationUpdatedBy = null,
        ReconciliationUpdatedAt = null,
        PropertyWritebackStatus = null
    };

    private static string BomRevision(string prefix, IReadOnlyList<BomItem> items)
    {
        var json = JsonSerializer.Serialize(items.Select(ForReleaseComparison), new JsonSerializerOptions(JsonSerializerDefaults.Web));
        return $"{prefix}-{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(json)))[..8]}";
    }

    private static BomItem WithInventoryReplacement(BomItem item, BomItemInput input, BomItem? previous,
        IReadOnlyDictionary<Guid, BomItem> existing)
    {
        if (!BomInventoryReplacement.Supports(item.Kind) || item.DrawingNumber.Length == 0) return item;
        var selected = BomInventoryReplacement.MatchesCode(item.DrawingNumber, input.InventoryReplacementMaterialCode);
        BomItem[] sources = input.IsSummaryQuantity && input.ConsolidatedSourceIds is { Count: > 1 } ids
            ? ids.Select(id => existing[id]).ToArray() : previous is null ? [] : [previous];
        if (!selected && !sources.Any(source => BomInventoryReplacement.IsActive(source)
            && BomInventoryReplacement.MatchesCode(item.DrawingNumber, source.InventoryReplacementMaterialCode)))
            return item;

        IEnumerable<string?> OriginalCodes(BomItem source)
        {
            var original = BomInventoryReplacement.ReadOriginals(source);
            if (original.Count > 0) return original;
            return selected && !BomInventoryReplacement.MatchesCode(item.DrawingNumber, source.DrawingNumber) ? [source.DrawingNumber] : [];
        }

        var originals = sources.SelectMany(OriginalCodes);
        if (selected && (previous is null || string.IsNullOrWhiteSpace(previous.DrawingNumber))
            && NullIfWhiteSpace(input.InventoryReplacementOriginalMaterialCode) is { } unsavedCode)
        {
            if (DocumentMetadataLimits.GetIssue(unsavedCode, null) is { } issue)
                throw new PdmRuleException($"库存替换的原料号超长。{issue}");
            originals = originals.Append(unsavedCode);
        }
        return BomInventoryReplacement.WithOriginals(item with { InventoryReplacementMaterialCode = item.DrawingNumber }, originals);
    }

    private static string? NullIfWhiteSpace(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string NormalizeUsername(string? value)
    {
        var username = value?.Trim() ?? string.Empty;
        if (username.Length is < 2 or > 100 || username.Any(character => !char.IsLetterOrDigit(character) && character is not ('.' or '-' or '_' or '@')))
            throw new PdmRuleException("账号必须为2到100位，只能包含字母、数字、点、短横线、下划线和@。");
        return username;
    }

    private static string NormalizeDisplayName(string? value)
    {
        var displayName = value?.Trim() ?? string.Empty;
        if (displayName.Length is < 1 or > 100) throw new PdmRuleException("姓名不能为空且不能超过100个字符。");
        return displayName;
    }

    private static string[] NormalizeUsers(IEnumerable<string> usernames) => usernames
        .Select(username => username?.Trim() ?? string.Empty)
        .Where(username => username.Length > 0)
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .ToArray();

    private static bool IsActiveMemberOfOrganization(OrganizationDirectory directory, string username, Guid organizationId) =>
        directory.Users.Any(user => user.IsActive && string.Equals(user.Username, username, StringComparison.OrdinalIgnoreCase))
        && directory.Memberships.Any(membership => string.Equals(membership.Username, username, StringComparison.OrdinalIgnoreCase)
            && directory.Units.Any(unit => unit.Id == membership.UnitId && unit.IsActive && unit.OrganizationId == organizationId));

    private static bool IsActiveAccountInCompany(OrganizationDirectory directory, string username, Guid? companyId) =>
        companyId is not null && directory.Users.Any(user => user.IsActive && user.CompanyId == companyId
            && string.Equals(user.Username, username, StringComparison.OrdinalIgnoreCase));

    private static bool IsActiveUserAvailableToOrganization(OrganizationDirectory directory, string username, Guid organizationId)
    {
        if (!directory.Users.Any(user => user.IsActive && (user.CompanyId is null || user.CompanyId == organizationId) && string.Equals(user.Username, username, StringComparison.OrdinalIgnoreCase))) return false;
        var memberships = directory.Memberships.Where(membership => string.Equals(membership.Username, username, StringComparison.OrdinalIgnoreCase)).ToArray();
        return memberships.Length == 0 || memberships.All(membership => directory.Units.Any(unit => unit.Id == membership.UnitId && unit.OrganizationId == organizationId));
    }

    private static bool IsUnitWithin(IReadOnlyList<OrganizationUnit> units, Guid unitId, Guid ancestorId)
    {
        var current = units.SingleOrDefault(unit => unit.Id == unitId && unit.IsActive);
        while (current is not null)
        {
            if (current.Id == ancestorId) return true;
            current = current.ParentUnitId is null ? null : units.SingleOrDefault(unit => unit.Id == current.ParentUnitId && unit.IsActive);
        }
        return false;
    }

    private static int GetOrganizationUnitDepth(IReadOnlyList<OrganizationUnit> units, Guid unitId)
    {
        var depth = 0;
        var current = units.SingleOrDefault(unit => unit.Id == unitId);
        while (current is not null)
        {
            depth++;
            current = current.ParentUnitId is null ? null : units.SingleOrDefault(unit => unit.Id == current.ParentUnitId);
        }
        return depth;
    }

    private static int GetOrganizationSubtreeHeight(IReadOnlyList<OrganizationUnit> units, Guid unitId)
    {
        var childHeights = units.Where(unit => unit.ParentUnitId == unitId)
            .Select(unit => GetOrganizationSubtreeHeight(units, unit.Id))
            .ToArray();
        return childHeights.Length == 0 ? 1 : childHeights.Max() + 1;
    }

    private static void ValidateProjectDetails(string? name, string? projectAlias, int quantity)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new PdmRuleException("项目名称不能为空。");
        if (name.Trim().Length > 200 || projectAlias?.Trim().Length > 200) throw new PdmRuleException("项目名称或项目别名超过允许长度。");
        if (quantity is < 1 or > 10000) throw new PdmRuleException("数量必须在1到10000之间。");
    }
}
