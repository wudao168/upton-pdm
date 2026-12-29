using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

public sealed record ProjectApplicationInput(Guid? CustomerId, string CustomerName, string ProjectName,
    DateOnly? OrderDate, DateOnly? DeliveryDate, string SalesUsername, IReadOnlyList<string> PresalesUsernames,
    string Remarks, bool IsSpecial)
{
    public IReadOnlyDictionary<string, decimal?>? BudgetAmounts { get; init; }
    public IReadOnlyList<ProjectSettlementLine>? SettlementLines { get; init; }
    public ProjectApplicationContract? Contract { get; init; }
    public IReadOnlyList<ProjectProduct>? Products { get; init; }
    public decimal? SettlementAmount => ProjectApplicationSettlements.Total(SettlementLines);
}
public sealed record ProjectApplicationPerson(string Username, string DisplayName);
public sealed record ProjectApplicationData(ProjectApplicationInput Input, string SalesName, IReadOnlyList<ProjectApplicationPerson> PresalesPeople,
    bool CanViewBudget = false, bool CanEditBudget = false, bool RequiresBudget = false);
public sealed record ProjectApplication(Guid Id, string Number, Guid CompanyId, string Applicant, string ApplicantName,
    string Status, int Revision, ProjectApplicationData Data, long RowVersion, DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt, Guid? ProjectId = null, string? ProjectCode = null)
{
    public IReadOnlyList<ProjectApplicationPresalesFile> PresalesFiles { get; init; } = [];
    public IReadOnlyList<ProjectApplicationPresalesItem>? PresalesItems { get; init; }
    public IReadOnlyList<ProjectApplicationPresalesFile> PresalesSupplementFiles { get; init; } = [];
    public IReadOnlyList<string>? ApprovedPresalesAssignees { get; init; }
    public string? PresalesReviewedBy { get; init; }
    public string? PresalesReviewerName { get; init; }
    public DateTimeOffset? PresalesReviewedAt { get; init; }
    public bool PresalesOnly { get; init; }
    public ProjectApplicationContract? Contract { get; init; }
    public bool CanApprove { get; init; }
    public bool IsApplicant(string actor) => Applicant.Equals(actor, StringComparison.OrdinalIgnoreCase);
    public bool CanDecide(string actor) => Status == ProjectApplicationService.Pending && !IsApplicant(actor);
    public void RequireIndependentApprover(string actor)
    {
        if (IsApplicant(actor))
            throw new UnauthorizedAccessException("不能批准或退回本人发起的立项申请，请由其他有审批权限的人员处理。申请人可撤回待审批申请。");
    }
    public bool HasApprovedProject() => Status is ProjectApplicationService.Approved or ProjectApplicationService.PendingContract;

    public ProjectApplication WithApprovedProject(Project project, ProjectApplicationInput input, DateTimeOffset approvedAt) => this with
    {
        Status = input.IsSpecial && input.Contract?.IsComplete() != true ? ProjectApplicationService.PendingContract : ProjectApplicationService.Approved,
        Contract = input.Contract ?? new("", ""), ProjectId = project.Id, ProjectCode = project.Code,
        ApprovedPresalesAssignees = input.PresalesUsernames,
        RowVersion = RowVersion + 1, UpdatedAt = approvedAt
    };
}
public sealed record ProjectApplicationApprovalInput(long ExpectedRowVersion, Guid CustomerId, string ProjectTypeCode,
    int EquipmentTypeCode, int Quantity, string BomItemCategoryCode, string? ProjectAlias, string? Comment,
    ProjectApplicationInput? ProjectData = null);
public sealed record ProjectApplicationEvent(Guid Id, int Revision, string Action, string Actor, string ActorName,
    DateTimeOffset At, ProjectApplicationData Data, string? Comment = null, ProjectApplicationApprovalInput? Approval = null,
    Guid? ProjectId = null, string? ProjectCode = null, string? ApprovedCustomerName = null, ProjectApplicationData? ApprovedData = null,
    ProjectApplicationContract? SupplementedContract = null)
{
    public IReadOnlyList<ProjectApplicationPresalesItem>? PresalesItems { get; init; }
    public string? PresalesReviewerName { get; init; }
    public DateTimeOffset? PresalesReviewedAt { get; init; }
}
public sealed record ProjectApplicationApproval(Guid ApplicationId, long ExpectedRowVersion, ProjectApplicationEvent Event);
public sealed record SaveProjectApplicationInput(ProjectApplicationInput Data, long ExpectedRowVersion, bool Submit = false)
{
    public IReadOnlyList<Guid>? PresalesFileIds { get; init; }
    public IReadOnlyList<ProjectApplicationPresalesItemInput>? PresalesItems { get; init; }
    public bool PresalesReviewed { get; init; }
}
public sealed record ProjectApplicationActionInput(long ExpectedRowVersion, string? Comment = null);
public sealed record SupplementProjectApplicationContractInput(long ExpectedRowVersion, ProjectApplicationContract Contract);
public sealed record ProjectOrderDateInput(DateOnly? OrderDate, DateOnly? ExpectedOrderDate);
public sealed record ProjectApplicationDetail(ProjectApplication Application, IReadOnlyList<ProjectApplicationEvent> History,
    bool CanEdit, bool CanWithdraw, bool CanApprove, bool CanSupplementContract = false)
{
    public BudgetAdditionView? BudgetChanges { get; init; }
    public bool CanConfirmPresales { get; init; }
    public bool CanSupplementPresales { get; init; }
    public IReadOnlyList<ProjectApplicationPerson> PresalesPeople { get; init; } = [];
}
public sealed record ProjectApplicationView(IReadOnlyList<ProjectApplication> Applications, bool CanApply, bool CanApprove,
    IReadOnlyList<ProjectApplicationPerson> People, IReadOnlyList<PdmCustomer> Customers, ProjectNumberingOptions NumberingOptions,
    bool CanViewBudget = false, bool CanEditBudget = false, bool RequiresBudget = false)
{
    public bool CanManageProductCategories { get; init; }
    public ProductCatalog? ProductCatalog { get; init; }
}

public interface IProjectApplicationRepository
{
    Task<ProductCatalog> ReadProductCatalogAsync(Guid companyId, CancellationToken ct);
    Task<ProductCatalog> SaveCategoriesAsync(Guid companyId, SaveProductCategories change, CancellationToken ct);
    Task<IReadOnlyDictionary<Guid, IReadOnlyList<ProjectProduct>>> ReadProjectProductsAsync(IReadOnlyCollection<Project> roots, CancellationToken ct);
    Task<IReadOnlyList<ProjectApplication>> ListApplicationsAsync(Guid companyId, string? applicant, CancellationToken ct,
        bool includeAssignedPresales = false, bool assignedPresalesOnly = false);
    Task<ProjectApplication?> FindApplicationAsync(Guid id, Guid companyId, CancellationToken ct);
    Task<IReadOnlyList<ProjectApplicationEvent>> ListApplicationHistoryAsync(Guid id, CancellationToken ct);
    async Task<IReadOnlyDictionary<Guid, IReadOnlyList<ProjectSettlementLine>>> ReadApprovedSettlementsAsync(IReadOnlyCollection<Project> projects, CancellationToken ct)
    {
        var result = new Dictionary<Guid, IReadOnlyList<ProjectSettlementLine>>();
        foreach (var project in projects)
        {
            if (project.SourceApplicationId is not Guid id || project.OrganizationId is not Guid company) continue;
            var application = await FindApplicationAsync(id, company, ct);
            if (application?.ProjectId != project.Id || !application.HasApprovedProject()) continue;
            var history = await ListApplicationHistoryAsync(id, ct);
            result[project.Id] = ProjectApplicationSettlements.ApprovedLines(application,
                history.LastOrDefault(entry => entry.ProjectId == project.Id && entry.Approval is not null));
        }
        return result;
    }
    Task<ProjectApplication> SaveApplicationAsync(ProjectApplication value, ProjectApplicationEvent entry, long expectedRowVersion, CancellationToken ct,
        IReadOnlyList<Guid>? presalesFileIds = null, bool archivePresalesSupplement = false, bool updateProducts = false);
    Task<ProjectApplicationPresalesUpload?> FindPresalesUploadAsync(Guid id, Guid companyId, string applicant, CancellationToken ct);
    Task SavePresalesUploadAsync(ProjectApplicationPresalesUpload upload, CancellationToken ct);
    Task<bool> RemoveUnboundPresalesUploadAsync(Guid id, Guid companyId, string applicant, CancellationToken ct);
    Task SetApplicationOrderDateAsync(Project project, ProjectOrderDateInput input, CancellationToken ct);
}

public sealed partial class ProjectApplicationService(IPdmRepository repository, IProjectApplicationRepository applications,
    PdmWorkflowService workflow, TimeProvider timeProvider, IProjectBudgetRepository? budgets = null, ProjectWorkGate? workGate = null)
{
    public const string Draft = "草稿", Pending = "待审批", Returned = "已退回", Withdrawn = "已撤回", Approved = "已批准", PendingContract = "待补合同";

    private Task<bool> CanApply(string actor, UserRole role, CancellationToken ct) => repository.HasUserPermissionAsync(actor, role, PermissionCodes.ProjectApplicationSubmit, ct);
    private Task<bool> CanApprove(string actor, UserRole role, CancellationToken ct) => repository.HasUserPermissionAsync(actor, role, PermissionCodes.ProjectApplicationApprove, ct);
    private async Task<Guid> Company(CancellationToken ct) => TenantContext.CompanyId
        ?? (await repository.GetProjectNumberingOptionsAsync(ct)).Organizations.First().Id;
    private async Task<string> Name(string actor, CancellationToken ct) => DisplayName((await repository.FindUserAsync(actor, ct))?.DisplayName);
    private static string DisplayName(string? value) => string.IsNullOrWhiteSpace(value) ? "姓名待补充" : value;

    private readonly record struct BudgetAccess(bool View, bool Edit = false, bool Required = false);
    private sealed record ApplicationContext(ProjectFinancialAccessPolicy.Context Financial, BudgetAccess Budget);

    private async Task<ApplicationContext> CreateContextAsync(Guid company, string actor, CancellationToken ct)
    {
        var financial = await ProjectFinancialAccessPolicy.CreateContextAsync(repository, actor, ct);
        if (financial.User is not { IsActive: true } user) return new(financial, default);
        var tenant = TenantContext.Current;
        var settings = tenant is not null && tenant.CompanyId == company && string.Equals(tenant.Username, actor, StringComparison.OrdinalIgnoreCase)
            ? tenant.Authorization : null;
        settings ??= await repository.GetAuthorizationSettingsAsync(ct);
        var (view, edit, _) = AuthorizationPolicy.ProjectApplicationBudget(settings, user, company, financial.Directory);
        return new(financial, new(view, edit));
    }

    private async Task<BudgetAccess> GetBudgetAccessAsync(ProjectApplication value, string actor, CancellationToken ct,
        ApplicationContext? context = null)
    {
        context ??= await CreateContextAsync(value.CompanyId, actor, ct);
        // 建项后，申请及其历史仍受独立的立项预算权限保护，不从执行预算继承读取权限。
        return value.ProjectId.HasValue ? new(context.Budget.View) : context.Budget;
    }

    private static ProjectApplicationData Visible(ProjectApplicationData data, BudgetAccess budget) => data with
    {
        Input = data.Input with { BudgetAmounts = budget.View ? data.Input.BudgetAmounts : null },
        CanViewBudget = budget.View, CanEditBudget = budget.Edit, RequiresBudget = budget.Required
    };
    private async Task<ProjectApplication> Visible(ProjectApplication value, string actor, CancellationToken ct,
        ApplicationContext? context = null, bool canApprove = false)
    {
        value = await WithContractStatus(value, ct);
        return value with { Data = Visible(value.Data, await GetBudgetAccessAsync(value, actor, ct, context)),
            CanApprove = canApprove && value.CanDecide(actor) };
    }

    private async Task<ProjectApplication> WithContractStatus(ProjectApplication value, CancellationToken ct, IReadOnlyList<ProjectApplicationEvent>? history = null)
    {
        if (value.Status != Approved || value.Contract is not null || value.ProjectId is null) return value;
        // Older records kept the approved application data only in the approval snapshot.
        history ??= await applications.ListApplicationHistoryAsync(value.Id, ct);
        var input = history.LastOrDefault(entry => entry.ApprovedData is not null)?.ApprovedData?.Input ?? value.Data.Input;
        var status = input.IsSpecial && input.Contract?.IsComplete() != true ? PendingContract : Approved;
        return value with { Status = status, Contract = input.Contract };
    }
    private static ProjectApplicationInput PreserveBudget(ProjectApplicationInput input, ProjectApplication? current, bool canEditBudget)
    {
        if (canEditBudget && input.BudgetAmounts is not null) return input;
        if (input.BudgetAmounts?.Values.Any(amount => amount.HasValue) == true)
            throw new UnauthorizedAccessException("当前账号没有编辑立项预算的权限。");
        return input with { BudgetAmounts = current?.Data.Input.BudgetAmounts };
    }

    public async Task<ProjectApplicationView> GetAsync(string actor, UserRole role, CancellationToken ct)
    {
        var apply = await CanApply(actor, role, ct);
        var approve = await CanApprove(actor, role, ct);
        var collaborate = await CanCollaboratePresales(actor, role, ct);
        var maintain = await CanMaintainPresales(actor, role, ct);
        var manageCategories = await repository.HasUserPermissionAsync(actor, role, PermissionCodes.ProductCategoryManage, ct);
        var applicationAccess = apply || approve || collaborate || maintain;
        if (!applicationAccess && !manageCategories) throw new UnauthorizedAccessException("当前账号没有立项申请权限。");
        var companyId = await Company(ct);
        var context = await CreateContextAsync(companyId, actor, ct);
        var directory = context.Financial.Directory;
        var options = await repository.GetProjectNumberingOptionsAsync(ct);
        if (!applicationAccess)
            return new([], false, false, [], [], options with { Organizations = options.Organizations.Where(x => x.Id == companyId).ToArray() })
            { CanManageProductCategories = true, ProductCatalog = (await applications.ReadProductCatalogAsync(companyId, ct)) with { Tags = [] } };
        var visible = new List<ProjectApplication>();
        var companyWide = approve || maintain;
        foreach (var application in await applications.ListApplicationsAsync(companyId, companyWide ? null : actor, ct,
            !companyWide && collaborate, !apply && !companyWide))
        {
            if (approve || (apply && application.IsApplicant(actor)))
                visible.Add(await Visible(application, actor, ct, context, approve));
            else if (maintain || (collaborate && ProjectApplicationPresalesChecklist.CanCollaborate(application, actor)))
                visible.Add(PresalesOnly(application));
        }
        return new(visible, apply, approve,
            apply || approve ? directory.Users.Where(x => x.IsActive && (x.CompanyId == companyId || x.CompanyId is null || x.CrossCompanyView || x.AccessibleCompanyIds?.Contains(companyId) == true))
                .Select(x => new ProjectApplicationPerson(x.Username, DisplayName(x.DisplayName))).ToArray() : [],
            apply || approve ? (await repository.ListCustomersAsync(true, ct)).Where(x => x.IsActive && x.SourceSystem.Equals("u9c", StringComparison.OrdinalIgnoreCase)).ToArray() : [],
            options with { Organizations = options.Organizations.Where(x => x.Id == companyId).ToArray() },
            context.Budget.View, context.Budget.Edit, context.Budget.Required)
        {
            CanManageProductCategories = manageCategories,
            ProductCatalog = apply || manageCategories ? (await applications.ReadProductCatalogAsync(companyId, ct)).ForEditor(apply) : null
        };
    }

    private async Task<bool> RequireReadAccess(string actor, UserRole role, CancellationToken ct)
    {
        var approve = await CanApprove(actor, role, ct);
        if (!approve && !await CanApply(actor, role, ct)) throw new UnauthorizedAccessException("当前账号没有立项申请权限。");
        return approve;
    }

    private async Task<ProjectApplication> Read(Guid id, string actor, UserRole role, CancellationToken ct)
    {
        var approve = await RequireReadAccess(actor, role, ct);
        return await ReadInCompany(id, await Company(ct), actor, approve, ct);
    }

    private async Task<ProjectApplication> ReadInCompany(Guid id, Guid companyId, string actor, bool approve, CancellationToken ct)
    {
        var value = await applications.FindApplicationAsync(id, companyId, ct) ?? throw new PdmNotFoundException("立项申请不存在或不属于当前公司。");
        if (!approve && !value.IsApplicant(actor)) throw new UnauthorizedAccessException("只能查看本人发起的立项申请。");
        return value;
    }

    public async Task<ProjectApplicationContractLookup> ReadContractByProjectAsync(Guid projectId, string actor, UserRole role, CancellationToken ct)
    {
        var approve = await RequireReadAccess(actor, role, ct);
        var companyId = await Company(ct);
        var project = await repository.FindProjectAsync(projectId, ct);
        if (project is null || project.OrganizationId != companyId || project.SourceApplicationId is not Guid applicationId || project.ParentProjectId is not null)
            throw new PdmNotFoundException("当前公司没有该主项目的立项合同资料。");
        var application = await ReadInCompany(applicationId, companyId, actor, approve, ct);
        if (!application.HasApprovedProject() || application.ProjectId != project.Id)
            throw new PdmNotFoundException("该主项目未关联已批准的立项申请。");
        application = await WithContractStatus(application, ct);
        return new(project.Id, project.Code, application.Id, application.Number, application.Status, application.Contract);
    }

    public async Task<ProjectApplicationDetail> DetailAsync(Guid id, string actor, UserRole role, CancellationToken ct)
    {
        var approve = await CanApprove(actor, role, ct);
        var apply = await CanApply(actor, role, ct);
        var collaborate = await CanCollaboratePresales(actor, role, ct);
        var maintain = await CanMaintainPresales(actor, role, ct);
        if (!approve && !apply && !collaborate && !maintain) throw new UnauthorizedAccessException("当前账号没有立项申请权限。");
        var value = await ReadInCompany(id, await Company(ct), actor, approve || collaborate || maintain, ct);
        var own = apply && value.IsApplicant(actor);
        var canMaintain = own || maintain || (collaborate && ProjectApplicationPresalesChecklist.CanCollaborate(value, actor));
        if (!approve && !canMaintain) throw new UnauthorizedAccessException("仅可查看本人发起、获指定协同或授权公司内可维护的立项申请。");
        var people = PresalesPeople(value).Select(person => new ProjectApplicationPerson(person.Key, person.Value)).ToArray();
        var canConfirm = canMaintain && ProjectApplicationPresalesChecklist.CanConfirm(value);
        var canSupplement = canMaintain && value.HasApprovedProject();
        if (!approve && !own)
            return new(PresalesOnly(value), [], false, false, false)
            { CanConfirmPresales = canConfirm, CanSupplementPresales = canSupplement, PresalesPeople = people };
        var budget = await GetBudgetAccessAsync(value, actor, ct);
        var snapshotBudget = new BudgetAccess(budget.View);
        var entries = await applications.ListApplicationHistoryAsync(id, ct);
        value = await WithContractStatus(value, ct, entries);
        var history = entries.Select(entry => entry with {
            Data = Visible(entry.Data, snapshotBudget),
            ApprovedData = entry.ApprovedData is null ? null : Visible(entry.ApprovedData, snapshotBudget),
            Approval = entry.Approval is null ? null : entry.Approval with { ProjectData = entry.Approval.ProjectData is null ? null : entry.Approval.ProjectData with { BudgetAmounts = budget.View ? entry.Approval.ProjectData.BudgetAmounts : null } }
        }).ToArray();
        var canApprove = approve && value.CanDecide(actor);
        return new(value with { Data = Visible(value.Data, budget), CanApprove = canApprove }, history,
            own && value.Status is Draft or Pending or Returned or Withdrawn,
            own && value.Status == Pending, canApprove, own && value.Status == PendingContract)
        {
            CanConfirmPresales = canConfirm, CanSupplementPresales = canSupplement, PresalesPeople = people,
            BudgetChanges = budget.View && value.HasApprovedProject() && budgets is not null
                ? await ReadBudgetChangesAsync(value, actor, role, ct) : null
        };
    }

    public async Task<ProjectApplication> SaveAsync(Guid? id, SaveProjectApplicationInput command, string actor, UserRole role, CancellationToken ct)
    {
        if (!await CanApply(actor, role, ct)) throw new UnauthorizedAccessException("当前账号没有发起立项申请权限。");
        var current = id.HasValue ? await Read(id.Value, actor, role, ct) : null;
        if (current is not null && (!current.Applicant.Equals(actor, StringComparison.OrdinalIgnoreCase) || current.Status is not (Draft or Pending or Returned or Withdrawn)))
            throw new PdmConflictException("只能修改本人尚未批准的申请；已批准申请请在主项目中维护业务信息。");
        if (command.PresalesFileIds is { } files) ProjectApplicationPresalesChecklist.ValidateFileIds(files);
        var submit = command.Submit || current?.Status == Pending;
        var companyId = current?.CompanyId ?? await Company(ct);
        var context = await CreateContextAsync(companyId, actor, ct);
        var input = PreserveBudget(command.Data ?? throw new PdmRuleException("申请资料不完整，请重新填写。"), current, context.Budget.Edit);
        var data = await Normalize(input with { Products = input.Products ?? current?.Data.Input.Products, Contract = ProjectApplicationContract.PreserveStructure(input.Contract, current?.Data.Input.Contract) },
            submit, companyId, context, ct);
        var now = timeProvider.GetUtcNow();
        var actorName = DisplayName(context.Financial.User?.DisplayName);
        var fileIds = command.PresalesFileIds ?? current?.PresalesFiles.Select(file => file.Id).ToArray() ?? [];
        var people = PresalesPeople(actor, actorName, data.PresalesPeople);
        var checklist = ProjectApplicationPresalesChecklist.Verify(command.PresalesItems, current?.PresalesItems, fileIds, people, actor, actorName, now, submit);
        if (submit && !command.PresalesReviewed)
            throw new PdmRuleException("请在售前资料页勾选「已核对售前资料」，再提交立项申请。");
        if (submit) ProjectProducts.RequireComplete(data.Input.Products);
        var applicationId = id ?? Guid.NewGuid();
        var revision = (current?.Revision ?? 0) + (submit ? 1 : 0);
        var number = current?.Number ?? await repository.ReserveBusinessNumberAsync($"LX{now.ToOffset(TimeSpan.FromHours(8)):yyyyMMdd}-", ct);
        var value = new ProjectApplication(applicationId, number,
            companyId, actor, current?.ApplicantName ?? actorName, submit ? Pending : Draft, revision, data,
            command.ExpectedRowVersion + 1, current?.CreatedAt ?? now, now)
        {
            PresalesItems = checklist, PresalesReviewedBy = submit ? actor : null,
            PresalesReviewerName = submit ? actorName : null, PresalesReviewedAt = submit ? now : null
        };
        var action = current?.Status == Pending ? "修改并重新提交" : submit ? "提交申请" : "保存草稿";
        var saved = await applications.SaveApplicationAsync(value, new ProjectApplicationEvent(Guid.NewGuid(), revision, action, actor, actorName, now, data)
            { PresalesItems = checklist, PresalesReviewerName = value.PresalesReviewerName, PresalesReviewedAt = value.PresalesReviewedAt },
            command.ExpectedRowVersion, ct, command.PresalesFileIds, updateProducts: true);
        if (submit) await NotifyApprovers(saved, context.Financial.Directory, ct);
        else await NotifyPresalesAssignments(saved, current, ct);
        return await Visible(saved, actor, ct, context);
    }

    private async Task<ProjectApplicationData> Normalize(ProjectApplicationInput input, bool submit, Guid companyId, ApplicationContext context, CancellationToken ct)
    {
        if (input is null) throw new PdmRuleException("申请资料不完整，请重新填写。");
        var budgetAmounts = context.Budget.Edit
            ? ProjectApplicationBudgets.Normalize(input.BudgetAmounts, submit && context.Budget.Required)
            : input.BudgetAmounts;
        var settlementLines = ProjectApplicationSettlements.Normalize(input.SettlementLines, submit);
        var contract = ProjectApplicationContract.Normalize(input.Contract, submit && !input.IsSpecial);
        var data = input with { CustomerName = input.CustomerName?.Trim() ?? "", ProjectName = input.ProjectName?.Trim() ?? "",
            SalesUsername = input.SalesUsername?.Trim() ?? "", PresalesUsernames = (input.PresalesUsernames ?? []).Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(), Remarks = input.Remarks?.Trim() ?? "",
            BudgetAmounts = budgetAmounts, SettlementLines = settlementLines, Contract = contract };
        if (data.CustomerName.Length > 200 || data.ProjectName.Length > 200 || data.Remarks.Length > 2000 || data.SalesUsername.Length > 100 || data.PresalesUsernames.Count > 50)
            throw new PdmRuleException("客户和项目名称最多200字，备注最多2000字，售前工程师最多50人。");
        if (data.CustomerId.HasValue)
        {
            var customer = await repository.FindCustomerAsync(data.CustomerId.Value, ct);
            if (customer is null || !customer.IsActive || !customer.SourceSystem.Equals("u9c", StringComparison.OrdinalIgnoreCase)) throw new PdmRuleException("所选客户不存在、已停用或尚未从U9C同步。");
            data = data with { CustomerName = customer.Name };
        }
        if (data.OrderDate == DateOnly.MinValue || data.DeliveryDate == DateOnly.MinValue) throw new PdmRuleException("日期无效，请重新选择或清空订单日期。");
        if (data.OrderDate.HasValue && data.DeliveryDate < data.OrderDate) throw new PdmRuleException("交货日期不能早于订单日期。");
        var users = context.Financial.Directory.Users.Where(x => x.IsActive &&
            (x.CompanyId == companyId || x.CompanyId is null || x.CrossCompanyView || x.AccessibleCompanyIds?.Contains(companyId) == true)).ToArray();
        if (submit && (data.CustomerName.Length == 0 || data.ProjectName.Length == 0 || !data.DeliveryDate.HasValue || data.SalesUsername.Length == 0))
            throw new PdmRuleException("请填写客户、项目名称、交货日期和销售经理。");
        var selected = data.PresalesUsernames.Prepend(data.SalesUsername).Where(x => x.Length > 0).ToArray();
        if (selected.Any(username => !users.Any(x => x.Username.Equals(username, StringComparison.OrdinalIgnoreCase)))) throw new PdmRuleException("所选人员已停用或不属于当前公司，请重新选择。");
        return new(data, users.FirstOrDefault(x => x.Username.Equals(data.SalesUsername, StringComparison.OrdinalIgnoreCase))?.DisplayName ?? "",
            data.PresalesUsernames.Select(username => new ProjectApplicationPerson(username, users.First(x => x.Username.Equals(username, StringComparison.OrdinalIgnoreCase)).DisplayName)).ToArray());
    }

    public async Task<ProjectApplication> SupplementContractAsync(Guid id, SupplementProjectApplicationContractInput command, string actor, UserRole role, CancellationToken ct)
    {
        if (!await CanApply(actor, role, ct)) throw new UnauthorizedAccessException("当前账号没有填写立项申请的权限。");
        var value = await Read(id, actor, role, ct);
        if (!value.IsApplicant(actor)) throw new UnauthorizedAccessException("仅申请人可以补充本人的立项合同资料。");
        value = await WithContractStatus(value, ct);
        if (value.Status != PendingContract || value.ProjectId is null)
            throw new PdmConflictException("仅已建项且待补合同的特殊立项申请可以补充合同资料。");
        var contract = ProjectApplicationContract.Normalize(ProjectApplicationContract.PreserveStructure(command.Contract, value.Contract), true);
        var now = timeProvider.GetUtcNow();
        var saved = await applications.SaveApplicationAsync(value with { Status = Approved, Contract = contract, RowVersion = command.ExpectedRowVersion + 1, UpdatedAt = now },
            new(Guid.NewGuid(), value.Revision, "补充合同资料", actor, await Name(actor, ct), now, value.Data, SupplementedContract: contract), command.ExpectedRowVersion, ct);
        return await Visible(saved, actor, ct);
    }

    public async Task<ProjectApplication> WithdrawAsync(Guid id, ProjectApplicationActionInput command, string actor, UserRole role, CancellationToken ct)
    {
        var value = await Read(id, actor, role, ct);
        if (!await CanApply(actor, role, ct) || !value.IsApplicant(actor)) throw new UnauthorizedAccessException("仅申请人可以撤回本人申请。");
        return await Visible(await Change(value, command, Withdrawn, "撤回申请", actor, ct), actor, ct);
    }

    private async Task<ProjectApplication> ReadForApprovalAsync(Guid id, string actor, UserRole role, CancellationToken ct)
    {
        if (!await CanApprove(actor, role, ct)) throw new UnauthorizedAccessException("当前账号没有立项审批权限。");
        var value = await ReadInCompany(id, await Company(ct), actor, true, ct);
        value.RequireIndependentApprover(actor);
        return value;
    }

    public async Task<ProjectApplication> ReturnAsync(Guid id, ProjectApplicationActionInput command, string actor, UserRole role, CancellationToken ct)
    {
        var value = await ReadForApprovalAsync(id, actor, role, ct);
        if (string.IsNullOrWhiteSpace(command.Comment)) throw new PdmRuleException("请填写退回原因。");
        var saved = await Change(value, command, Returned, "退回修改", actor, ct);
        await Notify(saved, saved.Applicant, "立项申请已退回", command.Comment!, ct);
        return await Visible(saved, actor, ct);
    }

    private async Task<ProjectApplication> Change(ProjectApplication value, ProjectApplicationActionInput command, string status, string action, string actor, CancellationToken ct)
    {
        if (value.Status != Pending) throw new PdmConflictException("申请已不在待审批状态，请刷新后重试。");
        if (command.Comment?.Length > 2000) throw new PdmRuleException("审批意见最多2000字。");
        var now = timeProvider.GetUtcNow();
        return await applications.SaveApplicationAsync(value with { Status = status, UpdatedAt = now, RowVersion = command.ExpectedRowVersion + 1 },
            new(Guid.NewGuid(), value.Revision, action, actor, await Name(actor, ct), now, value.Data, command.Comment?.Trim()), command.ExpectedRowVersion, ct);
    }

    public async Task<ProjectApplication> ApproveAsync(Guid id, ProjectApplicationApprovalInput command, string actor, UserRole role, CancellationToken ct)
    {
        var value = await ReadForApprovalAsync(id, actor, role, ct);
        if (value.HasApprovedProject()) return await Visible(value, actor, ct);
        if (value.Status != Pending || value.RowVersion != command.ExpectedRowVersion) throw new PdmConflictException("申请已变化，请刷新后重新审批。");
        if (command.Comment?.Length > 2000) throw new PdmRuleException("审批意见最多2000字。");
        var customer = await repository.FindCustomerAsync(command.CustomerId, ct) ?? throw new PdmRuleException("所选客户不存在，请关联正式客户档案。");
        var context = await CreateContextAsync(value.CompanyId, actor, ct);
        var approvalInput = command.ProjectData is null ? value.Data.Input : PreserveBudget(command.ProjectData, value, context.Budget.Edit);
        var approvedData = await Normalize(approvalInput with { CustomerId = command.CustomerId, Products = value.Data.Input.Products,
            Contract = ProjectApplicationContract.PreserveStructure(approvalInput.Contract, value.Data.Input.Contract) }, true, value.CompanyId, context, ct);
        if (context.Budget.Edit)
            approvedData = approvedData with { Input = approvedData.Input with
            {
                BudgetAmounts = ProjectApplicationBudgets.BalanceApproval(value.Data.Input.BudgetAmounts, approvedData.Input.BudgetAmounts)
            } };
        var input = approvedData.Input;
        var approval = new ProjectApplicationApproval(id, command.ExpectedRowVersion, new(Guid.NewGuid(), value.Revision, "批准并创建主项目", actor, DisplayName(context.Financial.User?.DisplayName), timeProvider.GetUtcNow(), value.Data, command.Comment?.Trim(), command with { ProjectData = input }, ApprovedCustomerName: customer.Name, ApprovedData: approvedData));
        await workflow.CreateApprovedApplicationProjectAsync(new(value.CompanyId, command.ProjectTypeCode, command.EquipmentTypeCode, command.CustomerId,
            input.ProjectName, command.ProjectAlias, input.OrderDate, command.Quantity, actor, "", "", command.BomItemCategoryCode) { ApplicationApproval = approval }, actor, role, ct);
        var saved = (await applications.FindApplicationAsync(id, value.CompanyId, ct))!;
        await Notify(saved, saved.Applicant, "立项申请已批准", saved.Status == PendingContract
            ? $"已创建主项目 {saved.ProjectCode}，请补齐合同编号和合同明细。" : $"已创建主项目 {saved.ProjectCode}", ct);
        return await Visible(saved, actor, ct, context);
    }

    private async Task NotifyApprovers(ProjectApplication value, OrganizationDirectory directory, CancellationToken ct)
    {
        foreach (var user in directory.Users.Where(x => x.IsActive && value.CanDecide(x.Username) && (x.CompanyId == value.CompanyId || x.CompanyId is null)))
            if (await NotificationRecipientPolicy.HasBusinessPermissionAsync(repository, user, PermissionCodes.ProjectApplicationApprove, ct))
            {
                var account = await repository.FindUserAsync(user.Username, ct);
                if (account is not null && await NotificationRecipientPolicy.InBusinessCompanyAsync(repository, account, value.CompanyId, ct))
                    await Notify(value, user.Username, "立项申请待审批", "请进入立项申请审阅并批准或退回。", ct);
            }
    }
    private Task Notify(ProjectApplication value, string recipient, string title, string content, CancellationToken ct) =>
        repository.CreateUserNotificationsAsync([new(Guid.NewGuid(), recipient, "project-application", title,
            $"{value.Number} · {value.Data.Input.ProjectName}；{content}", value.ProjectId, null, $"project-application:{value.Id:N}:{value.RowVersion}:{recipient}", timeProvider.GetUtcNow(), null)], ct);

    public async Task<Project> UpdateOrderDateAsync(Guid projectId, ProjectOrderDateInput input, string actor, UserRole role, CancellationToken ct)
    {
        var project = await repository.FindProjectAsync(projectId, ct) ?? throw new PdmNotFoundException("项目不存在。");
        if (project.OrganizationId != await Company(ct) || project.SourceApplicationId is null || project.ParentProjectId is not null)
            throw new UnauthorizedAccessException("只能维护当前公司由立项申请生成的主项目订单日期。");
        if (!await CanApprove(actor, role, ct))
        {
            if (!await repository.HasUserPermissionAsync(actor, role, PermissionCodes.ProjectEdit, ct)) throw new UnauthorizedAccessException("当前账号没有订单日期维护权限。");
            await ProjectPermissionPolicy.RequireAsync(repository, projectId, actor, role, PermissionCodes.ProjectEdit, ct);
        }
        if (input.OrderDate == DateOnly.MinValue || input.OrderDate > project.DeliveryDate)
            throw new PdmRuleException("订单日期无效或晚于约定交货日期，请重新选择。");
        await applications.SetApplicationOrderDateAsync(project, input, ct);
        await repository.AppendAuditAsync(new(Guid.NewGuid(), timeProvider.GetUtcNow(), actor, "project.order-date.update", nameof(Project), project.Id.ToString(),
            $"{project.Code}；订单日期 {project.SignedDate?.ToString("yyyy-MM-dd") ?? "未填写"} → {input.OrderDate?.ToString("yyyy-MM-dd") ?? "未填写"}；原立项申请及审批记录保留。"), ct);
        return (await repository.FindProjectAsync(projectId, ct))!;
    }
}
