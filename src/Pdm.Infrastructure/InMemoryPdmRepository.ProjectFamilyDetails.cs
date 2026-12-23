using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Infrastructure;

public sealed partial class InMemoryPdmRepository
{
    public Task<Project> UpdateProjectFamilyDetailsAsync(ProjectFamilyDetailsEdit edit, string actor, CancellationToken ct)
    {
        lock (gate)
        {
            if (!projects.TryGetValue(edit.Parent.Id, out var parent)) throw new PdmNotFoundException("主项目不存在。");
            var childIds = edit.Children.Select(child => child.ProjectId).ToHashSet();
            var children = projects.Values.Where(child => child.ParentProjectId == parent.Id && childIds.Contains(child.Id))
                .ToDictionary(child => child.Id);
            var changes = ProjectFamilyDetailsRules.Plan(parent, children, edit);
            var creation = edit.ChildCreation;
            var sequences = creation is null ? [] :
                ProjectChildCreation.ConfirmSequences(parent, UsedChildProjectSequences(parent.Id), creation.PreviewCodes);
            var quantities = changes.Where(change => change.QuantityChanged).Select(change => change.Original.Id).ToHashSet();
            var releaseIds = packages.Values.Select(package => package.ProjectId).ToHashSet();
            if (quantities.Contains(parent.Id) && projects.Values.Any(child => child.RootProjectId == parent.Id && releaseIds.Contains(child.Id)))
                releaseIds.Add(parent.Id);
            var documentIds = documents.Values.Where(document => quantities.Contains(document.ProjectId)
                && document.DeletedAt is null && document.PurgedAt is null).Select(document => document.ProjectId).ToHashSet();
            foreach (var change in changes)
                ProjectFamilyDetailsRules.RequireQuantityEditable(change, releaseIds.Contains(change.Original.Id), documentIds.Contains(change.Original.Id));

            var organization = quantities.Count == 0 && creation is null ? null : organizations.GetValueOrDefault(parent.OrganizationId ?? Guid.Empty)
                ?? throw new PdmRuleException("项目缺少所属公司，不能分配设备序列号。");
            var rollback = organization is null ? null : CaptureNumberingState(serialCounters, releasedSerialNumbers, organization.Id);
            var updates = new Dictionary<Guid, Project>();
            IReadOnlyList<Project> created = [];
            var now = timeProvider.GetUtcNow();
            try
            {
                foreach (var change in changes)
                {
                    ct.ThrowIfCancellationRequested();
                    var original = change.Original;
                    updates.Add(original.Id, original with
                    {
                        Name = change.Name, ProjectAlias = change.ProjectAlias, Quantity = change.Quantity, SignedDate = change.SignedDate,
                        SerialNumbers = change.QuantityChanged ? ResizeSerialNumbers(original, organization!, change.Quantity) : original.SerialNumbers
                    });
                }
                if (parent.SignedDate != edit.Details.SignedDate)
                    foreach (var child in projects.Values.Where(child => child.RootProjectId == parent.Id))
                        updates[child.Id] = updates.GetValueOrDefault(child.Id, child) with { SignedDate = edit.Details.SignedDate };
                ct.ThrowIfCancellationRequested();
                if (creation is not null)
                {
                    var savedParent = updates.GetValueOrDefault(parent.Id, parent);
                    created = BuildSubprojects(creation.Command, savedParent, savedParent.Code, organization!, sequences, now, ct);
                    InitializeProjectFamilyFolders(parent.Id, created);
                }
            }
            catch
            {
                rollback?.Invoke();
                throw;
            }
            foreach (var (id, project) in updates) projects[id] = project;
            StoreSubprojects(created, actor, now);
            foreach (var change in changes) audits.Enqueue(ProjectFamilyDetailsRules.Audit(change, actor, now));
            return Task.FromResult(projects[parent.Id]);
        }
    }

    private void InitializeProjectFamilyFolders(Guid parentId, IReadOnlyList<Project> created)
    {
        var previousFolders = projectFolders.Values.Where(folder => folder.RootProjectId == parentId).ToDictionary(folder => folder.Id);
        var familyIds = projects.Values.Where(project => project.Id == parentId || project.RootProjectId == parentId)
            .Select(project => project.Id).ToHashSet();
        var previousDocuments = documents.Values.Where(document => document.FolderId is null && familyIds.Contains(document.ProjectId)).ToArray();
        try { EnsureProjectFolderTree(parentId, created); }
        catch
        {
            foreach (var folder in projectFolders.Values.Where(folder => folder.RootProjectId == parentId && !previousFolders.ContainsKey(folder.Id)))
                projectFolders.TryRemove(folder.Id, out _);
            foreach (var (id, folder) in previousFolders) projectFolders[id] = folder;
            foreach (var document in previousDocuments) documents[document.Id] = document;
            throw;
        }
    }
}
