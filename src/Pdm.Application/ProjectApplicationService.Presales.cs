using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

public sealed partial class ProjectApplicationService
{
    private Task<bool> CanCollaboratePresales(string actor, UserRole role, CancellationToken ct) =>
        repository.HasUserPermissionAsync(actor, role, PermissionCodes.ProjectApplicationPresalesConfirm, ct);

    private Task<bool> CanMaintainPresales(string actor, UserRole role, CancellationToken ct) =>
        repository.HasUserPermissionAsync(actor, role, PermissionCodes.ProjectApplicationPresalesMaintain, ct);

    private async Task<bool> HasPresalesAccess(ProjectApplication application, string actor, UserRole role, CancellationToken ct) =>
        await CanMaintainPresales(actor, role, ct) ||
        (ProjectApplicationPresalesChecklist.CanCollaborate(application, actor) && await CanCollaboratePresales(actor, role, ct));

    private static Dictionary<string, string> PresalesPeople(string applicant, string applicantName, IEnumerable<ProjectApplicationPerson> presales)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [applicant] = DisplayName(applicantName) };
        foreach (var person in presales) result.TryAdd(person.Username, DisplayName(person.DisplayName));
        return result;
    }

    private static Dictionary<string, string> PresalesPeople(ProjectApplication application) =>
        PresalesPeople(application.Applicant, application.ApplicantName, application.Data.PresalesPeople);

    private static ProjectApplication PresalesOnly(ProjectApplication application) => application with
    {
        PresalesOnly = true, CanApprove = false, Contract = null,
        Data = new(new(null, application.Data.Input.CustomerName, application.Data.Input.ProjectName,
            null, null, "", [], "", application.Data.Input.IsSpecial), "", [])
    };

    internal async Task<ProjectApplication> RequirePresalesWorkAsync(Guid id, string actor, UserRole role, CancellationToken ct,
        bool allowPendingApplicant = false)
    {
        if (TenantContext.CompanyId is not Guid company)
            throw new UnauthorizedAccessException("请先选择立项申请所在公司。");
        var application = await ReadInCompany(id, company, actor, true, ct);
        var own = application.IsApplicant(actor) && await CanApply(actor, role, ct);
        if (!own && !await HasPresalesAccess(application, actor, role, ct))
            throw new UnauthorizedAccessException("维护本申请的售前资料需要公司内维护权限，或获指定并具有协同确认权限。");
        if (!ProjectApplicationPresalesChecklist.CanConfirm(application) && !application.HasApprovedProject() &&
            !(own && allowPendingApplicant && application.Status == Pending))
            throw new PdmConflictException("当前申请状态无法修改售前清单。待审批时请由申请人修改并重新提交。");
        return application;
    }

    internal async Task<ProjectApplication> ReadPresalesForDownloadAsync(Guid id, string actor, UserRole role, CancellationToken ct)
    {
        if (TenantContext.CompanyId is not Guid company)
            throw new UnauthorizedAccessException("请先选择立项申请所在公司。");
        var application = await ReadInCompany(id, company, actor, true, ct);
        if (await CanApprove(actor, role, ct) || (application.IsApplicant(actor) && await CanApply(actor, role, ct)) ||
            await HasPresalesAccess(application, actor, role, ct))
            return application;
        throw new UnauthorizedAccessException("当前账号无权下载本申请的售前资料。");
    }

    public async Task<ProjectApplicationDetail> SavePresalesChecklistAsync(Guid id, SaveProjectApplicationPresalesChecklist command,
        string actor, UserRole role, CancellationToken ct)
    {
        var value = await RequirePresalesWorkAsync(id, actor, role, ct);
        if (!ProjectApplicationPresalesChecklist.CanConfirm(value))
            throw new PdmConflictException("已建项的资料请从对应待补项补充。");
        var added = command.AddedFileIds ?? [];
        var fileIds = value.PresalesFiles.Select(file => file.Id).Concat(added).ToArray();
        ProjectApplicationPresalesChecklist.ValidateFileIds(fileIds);
        var now = timeProvider.GetUtcNow();
        var name = await Name(actor, ct);
        var checklist = ProjectApplicationPresalesChecklist.Verify(command.Items, value.PresalesItems, fileIds, PresalesPeople(value), actor, name, now, false);
        var change = value with
        {
            PresalesItems = checklist, PresalesReviewedBy = null, PresalesReviewerName = null, PresalesReviewedAt = null,
            RowVersion = command.ExpectedRowVersion + 1, UpdatedAt = now
        };
        await applications.SaveApplicationAsync(change, new ProjectApplicationEvent(Guid.NewGuid(), value.Revision, "协同确认售前资料", actor, name, now, value.Data)
            { PresalesItems = checklist }, command.ExpectedRowVersion, ct, added.Count == 0 ? null : fileIds);
        return await DetailAsync(id, actor, role, ct);
    }

    public async Task<ProjectApplicationDetail> SupplementPresalesItemAsync(Guid id, string key, SupplementProjectApplicationPresalesItem command,
        string actor, UserRole role, CancellationToken ct)
    {
        var value = await RequirePresalesWorkAsync(id, actor, role, ct);
        if (!value.HasApprovedProject() || value.ProjectId is not Guid projectId)
            throw new PdmConflictException("主项目创建后才能直接补入售前资料目录。");
        var project = await repository.FindProjectAsync(projectId, ct);
        if (project is null || project.OrganizationId != value.CompanyId || project.SourceApplicationId != value.Id || project.ParentProjectId is not null)
            throw new PdmConflictException("无法找到本申请关联的主项目。");
        var fileIds = command.FileIds ?? [];
        ProjectApplicationPresalesChecklist.ValidateFileIds(fileIds);
        if (fileIds.Count == 0) throw new PdmRuleException("请上传补充文件后再保存。");
        var knownIds = value.PresalesFiles.Concat(value.PresalesSupplementFiles).Select(file => file.Id).ToHashSet();
        if (fileIds.Any(knownIds.Contains)) throw new PdmConflictException("补充文件已归档，请刷新清单。");
        var items = (value.PresalesItems ?? ProjectApplicationPresalesChecklist.NewItems()).ToArray();
        var index = Array.FindIndex(items, item => item.Key == key);
        if (index < 0 && command.NewItemName is { } requestedName)
        {
            var newName = requestedName.Trim();
            if (newName.Length is 0 or > 100 || !Guid.TryParseExact(key, "D", out _) ||
                items.Any(item => string.Equals(item.Name, newName, StringComparison.OrdinalIgnoreCase)))
                throw new PdmRuleException("请输入不重复的资料项名称，最多 100 字。");
            if (items.Length >= ProjectApplicationPresalesChecklist.MaxItems)
                throw new PdmRuleException($"售前资料清单最多可维护 {ProjectApplicationPresalesChecklist.MaxItems} 项。");
            index = items.Length;
            items = [.. items, new(key, newName, ProjectApplicationPresalesChecklist.Unconfirmed, null, null, null, null, [])];
        }
        if (index < 0 || items[index].Status is not (ProjectApplicationPresalesChecklist.Pending or ProjectApplicationPresalesChecklist.Unconfirmed))
            throw new PdmConflictException("该资料项已确认或已补齐，请刷新清单。");
        var now = timeProvider.GetUtcNow();
        var name = await Name(actor, ct);
        var item = items[index];
        items[index] = item with
        {
            Status = ProjectApplicationPresalesChecklist.Provided, Note = null, DueDate = null, Responsible = null, ResponsibleName = null,
            FileIds = item.FileIds.Concat(fileIds).Distinct().ToArray(), ConfirmedBy = actor, ConfirmedByName = name, ConfirmedAt = now
        };
        var updated = value with { PresalesItems = items, RowVersion = command.ExpectedRowVersion + 1, UpdatedAt = now };
        await applications.SaveApplicationAsync(updated, new ProjectApplicationEvent(Guid.NewGuid(), value.Revision, "补充售前资料", actor, name,
            now, value.Data, item.Name, ProjectId: project.Id, ProjectCode: project.Code) { PresalesItems = items },
            command.ExpectedRowVersion, ct, fileIds, archivePresalesSupplement: true);
        return await DetailAsync(id, actor, role, ct);
    }

    private async Task NotifyPresalesAssignments(ProjectApplication value, ProjectApplication? previous, CancellationToken ct)
    {
        foreach (var username in value.Data.Input.PresalesUsernames.Except(previous?.Data.Input.PresalesUsernames ?? [], StringComparer.OrdinalIgnoreCase))
        {
            if (value.IsApplicant(username)) continue;
            var user = await repository.FindUserAsync(username, ct);
            if (user is null || !await NotificationRecipientPolicy.InBusinessCompanyAsync(repository, user, value.CompanyId, ct)) continue;
            if (await NotificationRecipientPolicy.HasBusinessPermissionAsync(repository, user, PermissionCodes.ProjectApplicationPresalesConfirm, ct) ||
                await NotificationRecipientPolicy.HasBusinessPermissionAsync(repository, user, PermissionCodes.ProjectApplicationPresalesMaintain, ct))
                await Notify(value, user.Username, "待确认售前资料", "请逐项确认是否提供售前资料。", ct);
        }
    }
}
