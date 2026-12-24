using System.Text.Json.Serialization;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

public sealed record OplAttachment(Guid Id, string Name, long Length, Guid? StorageProjectId = null, string? StorageRoot = null);
public sealed record OplIssue(Guid Id, Guid ProjectId, int Number, string Description, string Priority, string Status,
    string Owner, DateOnly? DueDate, string Solution, string CreatedBy, DateTimeOffset CreatedAt,
    DateTimeOffset? CompletedAt, string UpdatedBy, DateTimeOffset UpdatedAt, long RowVersion,
    IReadOnlyList<OplAttachment> Attachments, string Source = "Manual", string? ExternalId = null,
    Guid? RelatedProjectId = null, Guid? AttachmentProjectId = null, string? CreatedByDisplayName = null,
    DateOnly? ExpectedCompletionDate = null);
public sealed record OplInput(string Description, string Priority, string Status, string Owner, DateOnly? DueDate,
    string Solution, long ExpectedRowVersion, IReadOnlyList<Guid> AttachmentIds, Guid? RelatedProjectId = null, bool NotifyGroup = false)
{
    private DateOnly? expectedCompletionDate;
    public DateOnly? ExpectedCompletionDate
    {
        get => expectedCompletionDate;
        init { expectedCompletionDate = value; HasExpectedCompletionDate = true; }
    }
    [JsonIgnore]
    public bool HasExpectedCompletionDate { get; private init; }
}
public sealed record CompleteOplInput(long ExpectedRowVersion, bool NotifyGroup = false);
public sealed record OplUpload(string Name, byte[] Content);
public sealed record OplVisitorInput(string Description, Guid? RelatedProjectId = null, string Priority = "普通", string Status = "待处理", string Owner = "", DateOnly? DueDate = null, string Solution = "");
public sealed record OplPerson(string Username, string DisplayName, bool CanReceiveAssignment = true);
public sealed record OplReleaseRecord(Guid ReleasePackageId, Guid ProjectId, string PackageNumber, string BomType,
    int DrawingCount, DateTimeOffset PublishedAt);
public sealed record OplRow(OplIssue Issue, bool CanEdit, bool CanComplete)
{
    public string? ProjectWorkStage { get; init; }
    public IReadOnlyList<OplReleaseRecord> Releases { get; init; } = [];
}
public sealed record OplProject(Guid Id, string Code, string Name);
public sealed record OplView(IReadOnlyList<OplRow> Rows, IReadOnlyList<OplPerson> People, OplProject RootProject, IReadOnlyList<OplProject> Subprojects)
{
    public string? ProjectWorkStage { get; init; }
}
public interface IProjectOplRepository
{
    Task<IReadOnlyList<OplIssue>> ListAsync(Guid projectId, CancellationToken ct);
    Task<IReadOnlyDictionary<Guid, int>> CountOpenAsync(IReadOnlyCollection<Guid> projectIds, CancellationToken ct);
    Task<OplIssue> SaveAsync(OplIssue issue, long expectedVersion, CancellationToken ct, UserNotification? assignment = null);
    Task ImportAsync(Guid rootId, IReadOnlyList<OplImportWrite> rows, AuditEntry audit, CancellationToken ct);
}
public interface IProjectOplStorage
{
    Task WriteAsync(string vaultRoot, Guid projectId, Guid attachmentId, byte[] content, CancellationToken ct);
    Task<Stream> OpenAsync(string vaultRoot, Guid projectId, Guid attachmentId, CancellationToken ct);
    void Delete(string vaultRoot, Guid projectId, Guid attachmentId);
}

public sealed partial class ProjectOplService(IPdmRepository projects, IProjectOplRepository issues, IProjectOplStorage storage, TimeProvider clock, IServerStoragePaths? paths = null, IQualityIssueGate? qualityGate = null, ProjectWorkGate? workGate = null)
{
    public const int MaxFileLength = 10 * 1024 * 1024;
    public const string AssignmentCategory = "OplResponsePending";
    public static string AssignmentKey(Guid issueId) => $"opl-response:{issueId:D}";
    private static readonly string[] Priorities = ["紧急", "高", "普通", "低"];
    private static readonly string[] States = ["待处理", "处理中", "待确认", "已完成", "已作废"];
    private async Task<Project> AccessAsync(Guid projectId, string actor, UserRole role, CancellationToken ct)
    {
        var project = await projects.FindProjectAsync(projectId, ct) ?? throw new PdmNotFoundException("项目不存在。");
        if (!await CanViewAsync(projectId, actor, ct)) throw new UnauthorizedAccessException("无权查看该项目的开口问题。");
        var root = project.ParentProjectId is null ? project : await projects.FindProjectAsync(project.RootProjectId ?? project.ParentProjectId.Value, ct)
            ?? throw new PdmNotFoundException("主项目不存在。");
        if (root.OrganizationId != project.OrganizationId) throw new UnauthorizedAccessException("项目公司与主项目归属不一致。");
        return root;
    }
    private async Task<bool> CanViewAsync(Guid projectId, string actor, CancellationToken ct) =>
        await AuthorizationPolicy.CanAsync(projects, projectId, actor, "project.opl.view", ct)
        && await AuthorizationPolicy.CanAsync(projects, projectId, actor, ProjectCenterPermissions.Tab("opl"), ct);

    private async Task RequireOperationAsync(Guid projectId, string actor, string operation, CancellationToken ct)
    {
        if (!await CanViewAsync(projectId, actor, ct)
            || !await AuthorizationPolicy.CanAsync(projects, projectId, actor, ProjectCenterPermissions.Write, ct)
            || !await AuthorizationPolicy.CanAsync(projects, projectId, actor, operation, ct))
            throw new UnauthorizedAccessException("当前账号没有该项目范围内的OPL操作权限，请联系授权人员在权限中心配置。");
    }

    private async Task RequireTransitionAsync(OplIssue issue, string nextStatus, string actor, CancellationToken ct)
    {
        if (issue.Status == nextStatus) return;
        var target = issue.RelatedProjectId ?? issue.ProjectId;
        if (nextStatus is not ("已完成" or "已作废") && Open(issue)) return;
        await RequireOperationAsync(target, actor, nextStatus == "已完成" ? "project.opl.complete" : "project.opl.edit", ct);
        if (qualityGate is null) throw new PdmRuleException("质量问题状态校验服务暂不可用，请联系管理员检查服务配置后重试。");
        await qualityGate.RequireTransitionAsync(issue, nextStatus, actor, ct);
    }
    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    public static async Task<bool> CanRespondAsync(IPdmRepository repository, Guid projectId, string actor, CancellationToken ct)
    {
        var context = await AuthorizationPolicy.CreateContextAsync(repository, projectId, actor, ct);
        if (context is null) return false;
        var settings = await repository.GetAuthorizationSettingsAsync(ct);
        return CanRespond(settings, context);
    }
    private static bool CanRespond(AuthorizationSettings settings, AuthorizationPolicy.Context context)
    {
        bool Allows(AuthorizationPolicy.Context resource, string code) => AuthorizationPolicy.Decide(settings, resource, code).Allowed;
        return Allows(context, ProjectCenterPermissions.Tab("opl")) && Allows(context, "project.opl.view")
            && Allows(context, ProjectCenterPermissions.Write) && Allows(context, "project.opl.edit");
    }

    private static bool CanReceiveAssignment(AuthorizationSettings settings, AuthorizationPolicy.Context context) =>
        context.User.IsActive && context.Project.OrganizationId is not null && context.User.CompanyId == context.Project.OrganizationId
        && CanRespond(settings, context)
        && AuthorizationPolicy.GlobalAllows(settings, context.User, context.Project.OrganizationId, AuthorizationActions.BusinessNotifications);

    private async Task<bool> CanReceiveAssignmentAsync(Guid target, string username, CancellationToken ct)
    {
        var context = await AuthorizationPolicy.CreateContextAsync(projects, target, username, ct);
        return context is not null && CanReceiveAssignment(await projects.GetAuthorizationSettingsAsync(ct), context);
    }

    private async Task<IReadOnlyList<OplPerson>> ReadPeopleAsync(AuthorizationPolicy.Context resource,
        IReadOnlyList<UserAccount> users, bool eligibleOnly, CancellationToken ct)
    {
        var settings = await projects.GetAuthorizationSettingsAsync(ct);
        var result = new List<OplPerson>();
        foreach (var user in users)
        {
            ct.ThrowIfCancellationRequested();
            if (!user.IsActive || user.CompanyId != resource.Project.OrganizationId) continue;
            var context = resource with { User = user };
            if (!AuthorizationPolicy.Decide(settings, context, PermissionCodes.ProjectContentView).Allowed) continue;
            var eligible = CanReceiveAssignment(settings, context);
            if (eligibleOnly && !eligible) continue;
            result.Add(new(user.Username, string.IsNullOrWhiteSpace(user.DisplayName) || Same(user.DisplayName, user.Username)
                ? "姓名待补充" : user.DisplayName, eligible));
        }
        return result;
    }

    public async Task<IReadOnlyList<OplPerson>> ListAssigneesAsync(Guid projectId, string actor, CancellationToken ct)
    {
        var access = await AuthorizationPolicy.ReadProjectGrantAsync(projects, projectId, actor, ct);
        if (access is null || !access.Allows("project.opl.view") || !access.Allows(ProjectCenterPermissions.Tab("opl"))
            || !access.Allows(ProjectCenterPermissions.Write) || !(access.Allows("project.opl.create") || access.Allows("project.opl.edit")))
            throw new UnauthorizedAccessException("当前账号无权在该项目分派OPL负责人。");
        return await ReadPeopleAsync(access.Resource, await projects.ListUsersAsync(ct), true, ct);
    }

    public async Task<IReadOnlyList<OplPerson>> ListVisitorAssigneesAsync(Project root, Guid? relatedProjectId, CancellationToken ct)
    {
        var target = relatedProjectId ?? root.Id;
        if (relatedProjectId is Guid childId)
        {
            var child = await projects.FindProjectAsync(childId, ct);
            if (child is null || !child.IsActive || child.ParentProjectId is null || (child.RootProjectId ?? child.ParentProjectId) != root.Id || child.OrganizationId != root.OrganizationId)
                throw new PdmRuleException("请选择当前项目下的有效子项目。");
        }
        var users = await projects.ListUsersAsync(ct);
        var companyUser = users.FirstOrDefault(user => user.IsActive && user.CompanyId == root.OrganizationId);
        if (companyUser is null) return [];
        var resource = await AuthorizationPolicy.CreateContextAsync(projects, target, companyUser.Username, ct);
        return resource is null ? [] : await ReadPeopleAsync(resource, users, true, ct);
    }

    internal static bool Open(OplIssue issue) => issue.Status is not ("已完成" or "已作废");

    private async Task<UserNotification?> AssignmentAsync(Project root, OplIssue issue, OplIssue? previous, CancellationToken ct)
    {
        if (issue.Owner.Length == 0) return null;
        var changed = previous is null || !Same(previous.Owner, issue.Owner) || previous.RelatedProjectId != issue.RelatedProjectId || !Open(previous);
        if (!Open(issue) && (previous is not null && Same(previous.Owner, issue.Owner) && previous.RelatedProjectId == issue.RelatedProjectId)) return null;
        if (!changed && issue.ExpectedCompletionDate is not null && issue.Solution.Length > 0) return null;
        var target = issue.RelatedProjectId ?? root.Id;
        if (!await CanReceiveAssignmentAsync(target, issue.Owner, ct))
        {
            if (changed) throw new PdmRuleException("请选择能编辑该项目OPL并接收业务待办的负责人。");
            return null;
        }
        return Open(issue) ? CreateAssignment(issue, target) : null;
    }

    private static UserNotification CreateAssignment(OplIssue issue, Guid target) =>
        new(Guid.NewGuid(), issue.Owner, AssignmentCategory, "OPL问题待回填",
            "请填写解决措施和预计完成日期。", target, null, AssignmentKey(issue.Id), issue.UpdatedAt, null, issue.DueDate);

    private static void ValidateDetails(string description, string priority, string status, string solution)
    {
        if (string.IsNullOrWhiteSpace(description) || description.Length > 2000) throw new PdmRuleException("请填写问题描述，最多2000个字符。");
        if (!Priorities.Contains(priority) || !States.Contains(status)) throw new PdmRuleException("请选择有效的优先级和实施状态。");
        if (solution is null || solution.Length > 4000) throw new PdmRuleException("解决措施最多4000个字符。");
        if (status == "待确认" && string.IsNullOrWhiteSpace(solution)) throw new PdmRuleException("请先填写解决措施，再提交确认。");
    }
    public async Task<OplView> GetAsync(Guid projectId, string actor, UserRole role, CancellationToken ct, bool includePeople = true)
    {
        var root = await AccessAsync(projectId, actor, role, ct);
        var canSeeFamily = projectId == root.Id || await projects.HasProjectContentReadAccessAsync(root.Id, actor, role, ct);
        var candidates = (await issues.ListAsync(root.Id, ct)).Where(issue => canSeeFamily || issue.RelatedProjectId == projectId).ToArray();
        var readableProjects = new HashSet<Guid>();
        foreach (var target in candidates.Select(x => x.RelatedProjectId ?? root.Id).Distinct())
            if (await CanViewAsync(target, actor, ct)) readableProjects.Add(target);
        var records = candidates.Where(x => readableProjects.Contains(x.RelatedProjectId ?? root.Id)).OrderByDescending(x => x.Number).ToArray();
        var editableProjects = new HashSet<Guid>();
        var completableProjects = new HashSet<Guid>();
        foreach (var target in readableProjects)
        {
            if (await CanRespondAsync(projects, target, actor, ct)) editableProjects.Add(target);
            if (await AuthorizationPolicy.CanAsync(projects, target, actor, "project.opl.complete", ct)
                && await AuthorizationPolicy.CanAsync(projects, target, actor, ProjectCenterPermissions.Write, ct)) completableProjects.Add(target);
        }
        var rows = new OplRow[records.Length];
        var stopped = workGate is null ? new Dictionary<Guid, string>() : await workGate.ReadAsync(readableProjects.Append(projectId), ct);
        for (var index = 0; index < records.Length; index++)
        {
            var issue = records[index];
            var target = issue.RelatedProjectId ?? root.Id;
            var stage = stopped.GetValueOrDefault(target);
            var canComplete = stage is null && Open(issue) && completableProjects.Contains(target)
                && qualityGate is not null && await qualityGate.CanTransitionAsync(issue, "已完成", actor, ct);
            rows[index] = new(issue, stage is null && editableProjects.Contains(target), canComplete)
            {
                ProjectWorkStage = Open(issue) ? stage : null
            };
        }
        IReadOnlyList<OplPerson> people = [];
        if (includePeople)
        {
            // Project data is shared only for this request. Evaluate company and permissions per candidate.
            var resource = await AuthorizationPolicy.CreateContextAsync(projects, projectId, actor, ct)
                ?? throw new UnauthorizedAccessException("无权查看该项目的开口问题。");
            people = await ReadPeopleAsync(resource, await projects.ListUsersAsync(ct), false, ct);
        }
        var subprojects = includePeople ? (await projects.ListProjectNavigationForUserAsync(actor, role, ct))
            .Where(x => x.ParentProjectId is not null && (x.RootProjectId ?? x.ParentProjectId) == root.Id && x.CanReadContent && (canSeeFamily || x.Id == projectId))
            .Select(x => new OplProject(x.Id, x.Code, x.Name)).ToArray() : [];
        if (includePeople && rows.Length > 0)
        {
            var histories = new Dictionary<Guid, List<OplReleaseRecord>>();
            var issueIds = rows.Select(row => row.Issue.Id).ToHashSet();
            var releaseProjects = canSeeFamily ? subprojects.Select(item => item.Id).Prepend(root.Id) : [projectId];
            foreach (var id in releaseProjects)
            {
                foreach (var package in (await projects.ListReleasePackagesAsync(id, ct))
                    .Where(item => item.State == ReleasePackageState.Published && item.PublishedAt.HasValue
                        && item.RelatedOplIssueIds.Any(issueIds.Contains)))
                {
                    var bomType = package.Scope switch
                    {
                        ReleaseScope.StandardSupplement => "标准件",
                        ReleaseScope.ElectricalSupplement => "电气件",
                        ReleaseScope.NonStandardSupplement => "非标件",
                        _ => "历史发布"
                    };
                    var record = new OplReleaseRecord(package.Id, id, package.Number, bomType, package.DrawingDocumentCount, package.PublishedAt!.Value);
                    foreach (var issueId in package.RelatedOplIssueIds.Distinct().Where(issueIds.Contains))
                    {
                        if (!histories.TryGetValue(issueId, out var history)) histories[issueId] = history = [];
                        history.Add(record);
                    }
                }
            }
            rows = rows.Select(row => row with { Releases = histories.GetValueOrDefault(row.Issue.Id, [])
                .OrderByDescending(item => item.PublishedAt).ThenBy(item => item.ReleasePackageId).ToArray() }).ToArray();
        }
        return new(rows, people, new(root.Id, root.Code, root.Name), subprojects) { ProjectWorkStage = stopped.GetValueOrDefault(projectId) };
    }
    public async Task<IReadOnlyList<Guid>> ValidateReleaseLinksAsync(Guid projectId, IReadOnlyList<Guid> ids,
        string actor, UserRole role, CancellationToken ct)
    {
        var root = await AccessAsync(projectId, actor, role, ct);
        var available = (await issues.ListAsync(root.Id, ct)).ToDictionary(item => item.Id);
        var selected = ids.Distinct().ToArray();
        foreach (var id in selected)
        {
            if (!available.TryGetValue(id, out var issue) || issue.Status == "已作废")
                throw new PdmRuleException("所选OPL问题不存在、已作废或不属于当前主项目，请刷新后重新选择。");
            if (issue.RelatedProjectId is Guid childId && (projectId != root.Id && childId != projectId
                || !await CanViewAsync(childId, actor, ct)))
                throw new PdmRuleException("所选OPL问题不在当前发布项目的可访问范围内。");
        }
        return selected;
    }
    public async Task<OplIssue> SaveAsync(Guid projectId, Guid? id, OplInput input, IReadOnlyList<OplUpload> uploads, string actor, UserRole role, CancellationToken ct, string source = "Manual")
    {
        var root = await AccessAsync(projectId, actor, role, ct);
        var existing = id is null ? null : (await issues.ListAsync(root.Id, ct)).SingleOrDefault(x => x.Id == id)
            ?? throw new PdmNotFoundException("开口问题不存在。");
        if (existing is not null && (projectId != root.Id && existing.RelatedProjectId != projectId
            || !await CanRespondAsync(projects, existing.RelatedProjectId ?? root.Id, actor, ct)))
            throw new UnauthorizedAccessException("当前账号无权编辑该项目范围内的开口问题。");
        if (projectId != root.Id && input.RelatedProjectId != projectId)
            throw new PdmRuleException("请在所属主项目中调整关联子项目。");
        if (input.RelatedProjectId is Guid relatedId)
        {
            var related = await projects.FindProjectAsync(relatedId, ct);
            if (related is null || related.ParentProjectId is null || (related.RootProjectId ?? related.ParentProjectId) != root.Id)
                throw new PdmRuleException("关联子项目必须属于当前主项目。");
            if (!await projects.HasProjectContentReadAccessAsync(relatedId, actor, role, ct)) throw new UnauthorizedAccessException("无权选择该子项目。");
            if (existing is not null && existing.RelatedProjectId != relatedId && !await CanRespondAsync(projects, relatedId, actor, ct))
                throw new UnauthorizedAccessException("无权将该问题转到所选子项目。");
        }
        await RequireOperationAsync(input.RelatedProjectId ?? root.Id, actor, existing is null ? "project.opl.create" : "project.opl.edit", ct);
        if (workGate is not null)
        {
            await workGate.RequireRunningAsync(input.RelatedProjectId ?? root.Id, ct);
            if (existing is not null && existing.RelatedProjectId != input.RelatedProjectId)
                await workGate.RequireRunningAsync(existing.RelatedProjectId ?? root.Id, ct);
        }
        ValidateDetails(input.Description, input.Priority, input.Status, input.Solution);
        if (input.Status == "已完成" && existing?.Status == "已作废") throw new PdmRuleException("已作废的问题不能标记为完成，请先重开问题。");
        var owner = input.Owner?.Trim() ?? "";
        var retained = input.AttachmentIds?.Distinct().ToArray() ?? [];
        if (retained.Any(key => existing?.Attachments.Any(x => x.Id == key) != true)) throw new PdmRuleException("附件不属于当前问题，请刷新后重试。");
        if (retained.Length + uploads.Count > 10 || uploads.Any(x => x.Content.Length == 0 || x.Content.Length > MaxFileLength || string.IsNullOrWhiteSpace(x.Name) || x.Name.Length > 200)) throw new PdmRuleException("最多10个附件，单个附件应为1字节至10MB，文件名最多200个字符。");
        if (uploads.Sum(x => (long)x.Content.Length) > 30 * 1024 * 1024) throw new PdmRuleException("单次上传附件总大小不能超过30MB。");
        var now = clock.GetUtcNow();
        var vault = string.IsNullOrWhiteSpace(paths?.OplAttachmentRoot) ? (await projects.GetSystemSettingsAsync(ct)).VaultRoot : paths.OplAttachmentRoot;
        var added = uploads.Select(x => new OplAttachment(Guid.NewGuid(), Path.GetFileName(x.Name.Replace('\\', '/')), x.Content.Length, root.Id, vault)).ToArray();
        var value = new OplIssue(existing?.Id ?? Guid.NewGuid(), root.Id, existing?.Number ?? 0, input.Description.Trim(), input.Priority, input.Status,
            owner, input.DueDate, input.Solution.Trim(), existing?.CreatedBy ?? actor, existing?.CreatedAt ?? now,
            input.Status == "已完成" ? existing?.CompletedAt ?? now : null, actor, now, existing?.RowVersion ?? 0,
            (existing?.Attachments.Where(x => retained.Contains(x.Id)) ?? []).Concat(added).ToArray(), existing?.Source ?? source, existing?.ExternalId,
            input.RelatedProjectId, existing?.AttachmentProjectId, existing?.CreatedByDisplayName,
            input.HasExpectedCompletionDate ? input.ExpectedCompletionDate : existing?.ExpectedCompletionDate);
        if (existing is not null && existing.RowVersion != input.ExpectedRowVersion)
            throw new PdmConflictException("问题已被其他人修改，请刷新后重试。");
        // 同次保存更改了待验证内容时，用即将产生的版本进行门禁校验，不能沿用旧版本的验证结果。
        var contentChanged = existing is not null && (value.Description != existing.Description || value.Priority != existing.Priority
            || value.Owner != existing.Owner || value.DueDate != existing.DueDate || value.Solution != existing.Solution
            || value.RelatedProjectId != existing.RelatedProjectId || value.ExpectedCompletionDate != existing.ExpectedCompletionDate
            || !value.Attachments.SequenceEqual(existing.Attachments));
        if (existing is not null)
        {
            if (qualityGate is not null) await qualityGate.RequireSaveAsync(existing, value, actor, ct);
            else if (!Open(existing) && contentChanged) throw new PdmRuleException("质量问题保存校验服务暂不可用，请联系管理员检查服务配置后重试。");
        }
        await RequireTransitionAsync(value with { Status = existing?.Status ?? "待处理", CompletedAt = existing?.CompletedAt,
            RowVersion = contentChanged ? existing!.RowVersion + 1 : value.RowVersion }, input.Status, actor, ct);
        var assignment = await AssignmentAsync(root, value, existing, ct);
        try
        {
            for (var i = 0; i < added.Length; i++) await storage.WriteAsync(vault, root.Id, added[i].Id, uploads[i].Content, ct);
            value = await issues.SaveAsync(value, input.ExpectedRowVersion, ct, assignment);
        }
        catch
        {
            foreach (var file in added) storage.Delete(vault, root.Id, file.Id);
            throw;
        }
        // 移除的附件保留在文件库中供备份恢复，当前问题不再授权访问。
        await projects.AppendAuditAsync(new(Guid.NewGuid(), now, actor, id is null ? "project.opl.create" : "project.opl.update", nameof(OplIssue), value.Id.ToString(), $"开口问题 #{value.Number} · {value.Status} · 版本 {value.RowVersion}"), ct);
        return value;
    }

    public async Task RequireSpeechAccessAsync(Guid projectId, Guid? issueId, Guid? relatedProjectId, string actor, UserRole role, CancellationToken ct)
    {
        var root = await AccessAsync(projectId, actor, role, ct);
        if (projectId != root.Id && relatedProjectId != projectId)
            throw new PdmRuleException("请在所属主项目中调整关联子项目。");
        if (relatedProjectId is Guid relatedId)
        {
            var related = await projects.FindProjectAsync(relatedId, ct);
            if (related is null || related.ParentProjectId is null || (related.RootProjectId ?? related.ParentProjectId) != root.Id
                || !await projects.HasProjectContentReadAccessAsync(relatedId, actor, role, ct))
                throw new UnauthorizedAccessException("无权在所选子项目中录入问题。");
        }
        await RequireOperationAsync(relatedProjectId ?? root.Id, actor, issueId is null ? "project.opl.create" : "project.opl.edit", ct);
        if (issueId is null) return;
        var existing = (await issues.ListAsync(root.Id, ct)).SingleOrDefault(issue => issue.Id == issueId)
            ?? throw new PdmNotFoundException("开口问题不存在。");
        if (projectId != root.Id && existing.RelatedProjectId != projectId
            || !await CanRespondAsync(projects, existing.RelatedProjectId ?? root.Id, actor, ct))
            throw new UnauthorizedAccessException("当前账号无权编辑该项目范围内的开口问题。");
        if (relatedProjectId is Guid target && relatedProjectId != existing.RelatedProjectId && !await CanRespondAsync(projects, target, actor, ct))
            throw new UnauthorizedAccessException("无权将该问题转到所选子项目。");
    }
    public async Task<OplIssue> SubmitVisitorAsync(Project root, OplVisitorInput input, IReadOnlyList<OplUpload> uploads, string actor, string displayName, CancellationToken ct)
    {
        if (root.ParentProjectId is not null || !root.IsActive || root.OrganizationId != TenantContext.CompanyId) throw new PdmRuleException("项目入口已失效，请重新打开群入口。");
        if (string.IsNullOrWhiteSpace(input.Description) || input.Description.Length > 2000) throw new PdmRuleException("请填写问题描述，最多2000个字符。");
        if (!Priorities.Contains(input.Priority) || !States.Contains(input.Status)) throw new PdmRuleException("请选择有效的优先级和实施状态。");
        if (input.Solution is null || input.Solution.Length > 4000) throw new PdmRuleException("解决措施最多4000个字符。");
        if (input.Status == "待确认" && string.IsNullOrWhiteSpace(input.Solution)) throw new PdmRuleException("请填写解决措施后再提交确认。");
        var owner = input.Owner?.Trim() ?? "";
        if (input.RelatedProjectId is Guid childId)
        {
            var child = await projects.FindProjectAsync(childId, ct);
            if (child is null || !child.IsActive || child.ParentProjectId is null || (child.RootProjectId ?? child.ParentProjectId) != root.Id || child.OrganizationId != root.OrganizationId) throw new PdmRuleException("请选择当前项目下的有效子项目。");
        }
        if (workGate is not null) await workGate.RequireRunningAsync(input.RelatedProjectId ?? root.Id, ct);
        if (uploads.Count > 10 || uploads.Any(x => x.Content.Length == 0 || x.Content.Length > MaxFileLength || string.IsNullOrWhiteSpace(x.Name) || x.Name.Length > 200)) throw new PdmRuleException("最多10个附件，单个附件应为1字节至10MB，文件名最多200个字符。");
        if (uploads.Sum(x => (long)x.Content.Length) > 30 * 1024 * 1024) throw new PdmRuleException("单次上传附件总大小不能超过30MB。");
        var now = clock.GetUtcNow();
        var vault = string.IsNullOrWhiteSpace(paths?.OplAttachmentRoot) ? (await projects.GetSystemSettingsAsync(ct)).VaultRoot : paths.OplAttachmentRoot;
        var attachments = uploads.Select(x => new OplAttachment(Guid.NewGuid(), Path.GetFileName(x.Name.Replace('\\', '/')), x.Content.Length, root.Id, vault)).ToArray();
        var value = new OplIssue(Guid.NewGuid(), root.Id, 0, input.Description.Trim(), input.Priority, input.Status, owner, input.DueDate, input.Solution.Trim(), actor, now, input.Status == "已完成" ? now : null, actor, now, 0, attachments,
            "DingTalk", null, input.RelatedProjectId, null, displayName);
        await RequireTransitionAsync(value with { Status = "待处理", CompletedAt = null }, input.Status, actor, ct);
        var assignment = await AssignmentAsync(root, value, null, ct);
        try
        {
            for (var i = 0; i < attachments.Length; i++) await storage.WriteAsync(vault, root.Id, attachments[i].Id, uploads[i].Content, ct);
            value = await issues.SaveAsync(value, 0, ct, assignment);
        }
        catch { foreach (var attachment in attachments) storage.Delete(vault, root.Id, attachment.Id); throw; }
        await projects.AppendAuditAsync(new(Guid.NewGuid(), now, actor, "project.opl.create", nameof(OplIssue), value.Id.ToString(), $"钉钉访客 {displayName} 提交开口问题 #{value.Number}"), ct);
        return value;
    }
    public async Task<OplIssue> CompleteAsync(Guid projectId, Guid id, long expectedRowVersion, string actor, UserRole role, CancellationToken ct)
    {
        var root = await AccessAsync(projectId, actor, role, ct);
        var issue = (await issues.ListAsync(root.Id, ct)).SingleOrDefault(x => x.Id == id)
            ?? throw new PdmNotFoundException("开口问题不存在。");
        if (projectId != root.Id && issue.RelatedProjectId != projectId)
            throw new UnauthorizedAccessException("当前问题不属于此项目范围。");
        await RequireOperationAsync(issue.RelatedProjectId ?? root.Id, actor, "project.opl.complete", ct);
        if (workGate is not null) await workGate.RequireRunningAsync(issue.RelatedProjectId ?? root.Id, ct);
        if (issue.RowVersion != expectedRowVersion) throw new PdmConflictException("问题已被其他人修改，请刷新后重试。");
        if (issue.Status == "已作废") throw new PdmRuleException("已作废的问题不能标记为完成。");
        if (issue.Status == "已完成") return issue;
        await RequireTransitionAsync(issue, "已完成", actor, ct);
        var now = clock.GetUtcNow();
        var saved = await issues.SaveAsync(issue with { Status = "已完成", CompletedAt = now, UpdatedBy = actor, UpdatedAt = now }, expectedRowVersion, ct);
        await projects.AppendAuditAsync(new(Guid.NewGuid(), now, actor, "project.opl.complete", nameof(OplIssue), id.ToString(), $"开口问题 #{saved.Number} · 确认完成 · 版本 {saved.RowVersion}"), ct);
        return saved;
    }
    public async Task<(OplAttachment Attachment, Stream Content)> OpenAsync(Guid projectId, Guid id, Guid attachmentId, string actor, UserRole role, CancellationToken ct)
    {
        var root = await AccessAsync(projectId, actor, role, ct);
        var issue = (await issues.ListAsync(root.Id, ct)).SingleOrDefault(x => x.Id == id)
            ?? throw new PdmNotFoundException("附件不存在或已被移除。");
        if (projectId != root.Id && issue.RelatedProjectId != projectId
            || !await CanViewAsync(issue.RelatedProjectId ?? root.Id, actor, ct))
            throw new UnauthorizedAccessException("无权查看该项目范围内的开口问题附件。");
        var file = issue.Attachments.SingleOrDefault(x => x.Id == attachmentId)
            ?? throw new PdmNotFoundException("附件不存在或已被移除。");
        var vault = file.StorageRoot ?? (string.IsNullOrWhiteSpace(paths?.LegacyOplAttachmentRoot)
            ? (await projects.GetSystemSettingsAsync(ct)).VaultRoot : paths.LegacyOplAttachmentRoot);
        return (file, await storage.OpenAsync(vault, file.StorageProjectId ?? issue.AttachmentProjectId ?? root.Id, attachmentId, ct));
    }
}
