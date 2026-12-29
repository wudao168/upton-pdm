using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Infrastructure;

public sealed partial class InMemoryPdmRepository : IProjectApplicationRepository
{
    private readonly Dictionary<Guid, ProjectApplication> projectApplications = [];
    private readonly Dictionary<Guid, List<ProjectApplicationEvent>> applicationHistory = [];
    private readonly Dictionary<Guid, ProjectApplicationPresalesUpload> presalesUploads = [];
    public InMemoryProjectFileRepository ProjectFiles { get; }
    public Task SetApplicationOrderDateAsync(Project project, ProjectOrderDateInput input, CancellationToken ct)
    {
        lock (gate)
        {
            var current = projects[project.Id];
            if (current.SignedDate != input.ExpectedOrderDate) throw new PdmConflictException("订单日期已被修改，请刷新后重新填写。");
            foreach (var item in projects.Values.Where(x => x.Id == project.Id || x.RootProjectId == project.Id).ToArray())
                projects[item.Id] = item with { SignedDate = input.OrderDate };
            return Task.CompletedTask;
        }
    }
    public Task<IReadOnlyList<ProjectApplication>> ListApplicationsAsync(Guid companyId, string? applicant, CancellationToken ct,
        bool includeAssignedPresales = false, bool assignedPresalesOnly = false)
    {
        lock (gate) return Task.FromResult<IReadOnlyList<ProjectApplication>>(projectApplications.Values.Where(x => x.CompanyId == companyId &&
            ((!assignedPresalesOnly && (applicant is null || x.IsApplicant(applicant))) ||
                (includeAssignedPresales && applicant is not null && ProjectApplicationPresalesChecklist.CanCollaborate(x, applicant))))
            .OrderByDescending(x => x.CreatedAt).ToArray());
    }
    public Task<ProjectApplication?> FindApplicationAsync(Guid id, Guid companyId, CancellationToken ct)
    {
        lock (gate) return Task.FromResult(projectApplications.GetValueOrDefault(id) is { } value && value.CompanyId == companyId ? value : null);
    }
    public Task<IReadOnlyList<ProjectApplicationEvent>> ListApplicationHistoryAsync(Guid id, CancellationToken ct)
    {
        lock (gate) return Task.FromResult<IReadOnlyList<ProjectApplicationEvent>>(applicationHistory.GetValueOrDefault(id)?.ToArray() ?? []);
    }
    public Task<ProjectApplication> SaveApplicationAsync(ProjectApplication value, ProjectApplicationEvent entry, long expectedRowVersion, CancellationToken ct,
        IReadOnlyList<Guid>? presalesFileIds = null, bool archivePresalesSupplement = false, bool updateProducts = false)
    {
        lock (gate)
        {
            var current = projectApplications.GetValueOrDefault(value.Id);
            if ((current?.RowVersion ?? 0) != expectedRowVersion)
                throw new PdmConflictException("立项申请已被修改或审批，请刷新后重试。");
            var catalog = productCatalogs.GetValueOrDefault(value.CompanyId) ?? ProductCatalog.Empty;
            var updated = updateProducts ? catalog.Prepare(ref value, ref entry, current) : catalog;
            if (presalesFileIds is not null)
            {
                var uploads = ProjectApplicationPresales.Resolve(value, presalesFileIds, PresalesUploads(presalesFileIds));
                if (archivePresalesSupplement)
                {
                    if (current?.ProjectId is not Guid projectId || !current.HasApprovedProject() || uploads.Length == 0)
                        throw new PdmConflictException("补充资料找不到原立项或主项目。");
                    if (uploads.Any(upload => upload.StagedForApplication != value.Id))
                        throw new PdmConflictException("请从本申请的补件入口重新上传。");
                    var folder = projectFolders.Values.SingleOrDefault(item => item.RootProjectId == projectId
                        && item.TemplateKey == ProjectApplicationPresales.FolderKey && item.IsSystem)
                        ?? throw new PdmRuleException("主项目缺少售前资料目录，请检查标准目录模板后重试。");
                    var archive = ProjectApplicationPresales.ArchiveFiles(uploads, projectId, folder.Id).ToArray();
                    foreach (var file in archive) ProjectFiles.AddVersion(file, entry.Actor, $"立项申请 {value.Number} 补充资料");
                    value = value with { PresalesSupplementFiles = [.. current.PresalesSupplementFiles, .. uploads.Select(upload => upload.Summary)] };
                }
                else value = value with { PresalesFiles = uploads.Select(upload => upload.Summary).ToArray() };
                foreach (var upload in uploads)
                    presalesUploads[upload.File.VersionId] = upload with { ApplicationId = value.Id };
            }
            else value = value with { PresalesFiles = current?.PresalesFiles ?? [] };
            if (!ReferenceEquals(updated, catalog)) productCatalogs[value.CompanyId] = updated;
            projectApplications[value.Id] = value;
            if (!applicationHistory.ContainsKey(value.Id)) applicationHistory[value.Id] = [];
            applicationHistory[value.Id].Add(entry);
            return Task.FromResult(value);
        }
    }

    public Task<ProjectApplicationPresalesUpload?> FindPresalesUploadAsync(Guid id, Guid companyId, string applicant, CancellationToken ct)
    {
        lock (gate) return Task.FromResult(presalesUploads.GetValueOrDefault(id) is { } upload && upload.CompanyId == companyId
            && upload.Applicant.Equals(applicant, StringComparison.OrdinalIgnoreCase) ? upload : null);
    }

    public Task SavePresalesUploadAsync(ProjectApplicationPresalesUpload upload, CancellationToken ct)
    {
        lock (gate) presalesUploads.Add(upload.File.VersionId, upload);
        return Task.CompletedTask;
    }

    public Task<bool> RemoveUnboundPresalesUploadAsync(Guid id, Guid companyId, string applicant, CancellationToken ct)
    {
        lock (gate) return Task.FromResult(presalesUploads.GetValueOrDefault(id) is { ApplicationId: null } upload && upload.CompanyId == companyId
            && upload.Applicant.Equals(applicant, StringComparison.OrdinalIgnoreCase) && presalesUploads.Remove(id));
    }

    private IEnumerable<ProjectApplicationPresalesUpload> PresalesUploads(IEnumerable<Guid> ids) =>
        ids.Select(id => presalesUploads.GetValueOrDefault(id)).OfType<ProjectApplicationPresalesUpload>();
    private ProjectApplication? LockApplicationApproval(CreateNumberedProjectCommand command)
    {
        if (command.ApplicationApproval is not { } approval) return null;
        var value = projectApplications.GetValueOrDefault(approval.ApplicationId);
        if (value is null || value.CompanyId != command.OrganizationId) throw new PdmNotFoundException("立项申请不存在或不属于当前公司。");
        value.RequireIndependentApprover(command.Owner);
        value.RequireIndependentApprover(approval.Event.Actor);
        if (value.HasApprovedProject()) return value;
        if (value.Status != ProjectApplicationService.Pending || value.RowVersion != approval.ExpectedRowVersion)
            throw new PdmConflictException("申请已变化，请刷新后重新审批。");
        return value;
    }
    private void CompleteApplicationApproval(ProjectApplication application, ProjectApplicationApproval approval, Project project)
    {
        if (application.PresalesFiles.Count > 0)
        {
            var folder = projectFolders.Values.SingleOrDefault(item => item.RootProjectId == project.Id
                && item.TemplateKey == ProjectApplicationPresales.FolderKey && item.IsSystem)
                ?? throw new PdmRuleException("主项目缺少售前资料目录，请检查标准目录模板后重试。");
            var uploads = PresalesUploads(application.PresalesFiles.Select(file => file.Id));
            var files = ProjectApplicationPresales.ToProjectFiles(application, uploads, project.Id, folder.Id).ToArray();
            foreach (var file in files) ProjectFiles.AddVersion(file, application.Applicant, $"立项申请 {application.Number} 自动归档");
        }
        var input = approval.Event.ApprovedData?.Input ?? application.Data.Input;
        if (projectBudgets is not null && ProjectApplicationBudgets.Create(project.Id, input, approval.Event.Actor, approval.Event.At) is { } budget)
            projectBudgets.SaveAsync(budget, 0, default).GetAwaiter().GetResult();
        projectApplications[application.Id] = application.WithApprovedProject(project, input, approval.Event.At);
        applicationHistory[application.Id].Add(approval.Event with { ProjectId = project.Id, ProjectCode = project.Code });
        if (projectContacts is not null)
            projectContacts.SaveAsync(new(project.Id, UpdatedBy: approval.Event.Actor, UpdatedAt: approval.Event.At,
                SalesPeople: input.SalesUsername, PresalesPeople: string.Join('、', input.PresalesUsernames)), 0, default).GetAwaiter().GetResult();
    }
}
