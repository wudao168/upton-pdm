using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SolidWorks.Interop.sldworks;

namespace Upton.Pdm.SolidWorks;

internal enum ArchiveSelectionState { Pending, New, Changed, Unchanged, DrawingUpdate, PendingSave }

public sealed partial class PdmAddin
{
    private CadTreeNodeEventArgs EnsureArchiveEntryTree(CadTreeNodeEventArgs selection)
    {
        var activePath = (application?.ActiveDoc as IModelDoc2)?.GetPathName();
        if (currentTree != null && !string.IsNullOrWhiteSpace(activePath)
            && !PathsEqual(currentTree.FullPath, activePath))
        {
            // A switch between windows can arrive before the deferred tree refresh.
            // Rebuild from the active window before remapping any explicit selection.
            currentTree.LocalStructureDeferred = true;
        }
        // A drawing's saved PLM tree lists models as children. Native SOLIDWORKS
        // views expose them in ReferencedModels, including on an already loaded tree.
        if (currentTree?.Kind == CadDocumentKind.Drawing && !currentTree.DrawingViewsRead
            && selection != null && selection.Nodes.Any(node => node != null && node.Kind != CadDocumentKind.Drawing))
            currentTree.LocalStructureDeferred = true;
        EnsureNativeTreeForOperation(null);
        if (!string.IsNullOrWhiteSpace(activePath) && !PathsEqual(currentTree?.FullPath, activePath))
            throw new InvalidOperationException("当前图档的设计树尚未就绪，请刷新后重新提交存档。");
        return ResolveArchiveEntrySelection(currentTree, selection);
    }

    internal static CadTreeNodeEventArgs ResolveArchiveEntrySelection(CadTreeNode root, CadTreeNodeEventArgs selection)
    {
        if (selection == null) return null;
        var resolve = CreateArchiveEntryResolver(root);
        var nodes = selection.Nodes.Select(resolve).ToArray();
        var primary = nodes.Length > 0 && ReferenceEquals(selection.Node, selection.Nodes[0]) ? nodes[0] : resolve(selection.Node);
        return new CadTreeNodeEventArgs(primary, nodes, selection.UsesCheckedSelection);
    }

    private static Func<CadTreeNode, CadTreeNode> CreateArchiveEntryResolver(CadTreeNode root,
        IReadOnlyDictionary<string, string> locationAliases = null)
    {
        if (root == null || root.LocalStructureDeferred || root.IsOutsideNativeFileScope)
            throw new InvalidOperationException("当前图档的实际结构尚未就绪，请刷新设计树后重新存档。");

        // A companion drawing can point back to its owner. Do not walk from a
        // view into its model's assembly, other drawings or cached PLM children.
        var drawing = root.Kind == CadDocumentKind.Drawing;
        IEnumerable<CadTreeNode> Candidates()
        {
            if (!drawing) return EnumerateCadNodes(root).Where(node => !node.IsOutsideNativeFileScope);
            var models = root.ReferencedModels.Where(node => root.DrawingViewsRead && node != null
                && !node.LocalStructureDeferred && !node.IsOutsideNativeFileScope && CadDesignTreeDisplay.IsStructureNode(node)
                && node.Kind is CadDocumentKind.Part or CadDocumentKind.Assembly
                && node.Status is not (CadReferenceStatus.Missing or CadReferenceStatus.Virtual)
                && !string.IsNullOrWhiteSpace(node.FullPath));
            return new[] { root }.Concat(models);
        }

        // Build each index at most once, even when all occurrences were checked.
        ILookup<string, CadTreeNode> byPath = null;
        ILookup<Guid?, CadTreeNode> byId = null;
        CadTreeNode Resolve(CadTreeNode selected)
        {
            if (selected == null || ReferenceEquals(selected, root)) return selected;
            IEnumerable<CadTreeNode> matches;
            var path = selected.FullPath;
            if (!string.IsNullOrWhiteSpace(path))
            {
                if (locationAliases != null && locationAliases.TryGetValue(path, out var actual)) path = actual;
                byPath ??= Candidates().ToLookup(node => node.FullPath, StringComparer.OrdinalIgnoreCase);
                matches = byPath.Contains(path) ? byPath[path]
                    : byPath.Where(group => PathsEqual(group.Key, path)).SelectMany(group => group);
            }
            else
            {
                byId ??= Candidates().Where(node => node.DocumentId.HasValue && !string.IsNullOrWhiteSpace(node.FullPath))
                    .ToLookup(node => node.DocumentId);
                matches = byId[selected.DocumentId];
            }

            CadTreeNode match = null;
            Guid? identity = selected.DocumentId;
            Guid? version = selected.OpenedVersionId;
            Guid? project = selected.ProvenanceProjectId;
            foreach (var candidate in matches)
            {
                if (candidate.Kind != selected.Kind
                    || !string.IsNullOrWhiteSpace(path) && !PathsEqual(path, candidate.FullPath)
                    || identity.HasValue && candidate.DocumentId.HasValue && identity != candidate.DocumentId
                    || drawing && (candidate.OpenedVersionId.HasValue && version.HasValue && candidate.OpenedVersionId != version
                        || candidate.ProvenanceProjectId.HasValue && project.HasValue && candidate.ProvenanceProjectId != project))
                    throw new InvalidOperationException("所选图档的身份、路径或版本与当前实际引用不一致，请核对工作副本后重新选择：" + selected.FileName);
                identity ??= candidate.DocumentId;
                version ??= candidate.OpenedVersionId;
                project ??= candidate.ProvenanceProjectId;
                path = candidate.FullPath;
                if (drawing && candidate != root && !string.IsNullOrWhiteSpace(selected.Configuration)
                    && !string.Equals(candidate.Configuration, selected.Configuration, StringComparison.OrdinalIgnoreCase)) continue;
                if (match == null || candidate.InstancePath == selected.InstancePath) match = candidate;
            }
            if (match != null) return match;
            if (drawing && selected.Kind != CadDocumentKind.Drawing)
                throw new InvalidOperationException("未能在当前工程图的实际视图中核实所选模型和配置，请核对引用后重新选择：" + selected.FileName);
            throw new InvalidOperationException("所选图档已不在当前实际结构中，请重新选择：" + selected.FileName);
        }

        return Resolve;
    }

    private async Task<DocumentDto> RefreshArchiveSelectionAccessAsync(CadTreeNode root, Guid projectId, CancellationToken token)
    {
        var nodes = EnumerateArchiveNodes(root).ToArray();
        if (!nodes.Any(node => node.DocumentId.HasValue)) return null;
        ArchiveSession.Current?.SetStage("正在核对当前项目图档的编辑权限…");
        var documents = await apiClient.GetDocumentsAsync(projectId, token);
        token.ThrowIfCancellationRequested();
        var byId = documents.Where(document => document.ProjectId == projectId).ToDictionary(document => document.Id);
        ApplyTreeDocumentAccess(root, nodes, byId);
        if (ReferenceEquals(root, currentTree)) taskPaneControl?.SetTree(root);
        return root.DocumentId is Guid id && byId.TryGetValue(id, out var source) ? source : null;
    }

    private BatchOperationDialog CreateBatchOperationDialog(CadTreeNode root, IReadOnlyList<BatchOperationItem> items,
        IReadOnlyList<ProjectDto> projects, Guid? projectId, string username, BatchOperationKind operation,
        IReadOnlyCollection<string> selectedPaths, IReadOnlyDictionary<string, Guid> inheritedProjects,
        IReadOnlyDictionary<string, string> displayNames, bool canUseStandardLibrary, bool standardLibrary, int drawingType,
        ArchiveMainDrawingReview mainDrawing)
    {
        var dialog = new BatchOperationDialog(root, items, projects, projectId, username, operation,
            selectedPaths, inheritedProjects, displayNames, canUseStandardLibrary, standardLibrary, drawingType);
        dialog.SetMainDrawing(mainDrawing);
        dialog.LoadArchiveVersionsAsync = async (node, token) => await GetNavigationLatestVersionsAsync(node.DocumentId.Value, token);
        return dialog;
    }

    internal static ArchiveSelectionState AnalyzeArchiveNode(CadTreeNode node, string username,
        IReadOnlyList<DocumentVersionDto> versions, string localHash)
    {
        if (!node.DocumentId.HasValue || versions != null && versions.Count == 0
            || versions == null && node.StoredVersionStateKnown && !node.HasStoredVersion) return ArchiveSelectionState.New;
        if (node.Kind == CadDocumentKind.Drawing && node.RequiresModelUpdate) return ArchiveSelectionState.DrawingUpdate;
        if (node.IsModifiedInSolidWorks || node.WorkState == CadWorkState.ModifiedUnsaved || node.IsRenamePendingSave
            || !string.IsNullOrWhiteSpace(node.DrawingUpdatePendingReason)) return ArchiveSelectionState.Pending;
        var latest = versions?.FirstOrDefault();
        node.DrawingReferenceIndexPending = DrawingModelIndexMissing(latest?.ReferenceSnapshot, node);
        if (latest == null && string.IsNullOrWhiteSpace(node.LatestVersionSha256) && string.IsNullOrWhiteSpace(node.LatestStoredSha256))
            return ArchiveSelectionState.Pending;
        var matches = latest != null ? VersionMatchesLocalFile(latest, node.FullPath, localHash) : NodeMatchesLatestFile(node, localHash);
        if (!matches)
            return latest != null && node.OpenedVersionId.HasValue && node.OpenedVersionId != latest.Id
                && !string.Equals(node.CheckedOutBy, username, StringComparison.OrdinalIgnoreCase) ? ArchiveSelectionState.Pending : ArchiveSelectionState.Changed;
        if (node.RequiresModelUpdate) return ArchiveSelectionState.Changed;
        // Identical native model bytes are not an engineering edit. A fuller file
        // inventory/index is completed separately without revising the model.
        if (node.Kind == CadDocumentKind.Part || node.Kind == CadDocumentKind.Assembly)
            return ArchiveSelectionState.Unchanged;
        if (node.Role != CadReferenceRole.ExternalFileDependency && node.Kind == CadDocumentKind.Drawing)
        {
            var archived = latest?.ReferenceSnapshot;
            // Completing a legacy drawing index does not change its saved file.
            if (node.DrawingReferenceIndexPending && archived?.DocumentId == node.DocumentId
                && archived.Kind == (int)CadDocumentKind.Drawing
                && string.Equals(archived.FileName, node.FileName, StringComparison.OrdinalIgnoreCase)) return ArchiveSelectionState.Unchanged;
            if (archived == null || node.StructureIndexPending || node.HasUnverifiedDrawingIndex) return ArchiveSelectionState.Pending;
            if (node.Kind == CadDocumentKind.Drawing && !node.DrawingViewsRead) return ArchiveSelectionState.Pending;
            var referencesMatch = ReferenceSnapshotMatchesTree(archived, node);
            if (!referencesMatch || ArchiveIndexWasCompleted(archived, node)) return ArchiveSelectionState.Changed;
        }
        return ArchiveSelectionState.Unchanged;
    }

    private static bool DrawingModelIndexMissing(DocumentReferenceNodeDto archived, CadTreeNode drawing) =>
        drawing.Kind == CadDocumentKind.Drawing && drawing.ReferencedModels.Count > 0
        && archived != null && !(archived.Children?.Any(child => child.DocumentId.HasValue
            && (child.Kind == (int)CadDocumentKind.Part || child.Kind == (int)CadDocumentKind.Assembly)
            && !string.IsNullOrWhiteSpace(child.Revision?.Display)) ?? false);

    private static bool HasPendingDrawingModelChange(CadTreeNode model, DocumentReferenceNodeDto archived,
        IReadOnlyDictionary<Guid, IReadOnlyList<DocumentVersionDto>> histories)
    {
        if (model.WorkState == CadWorkState.PendingCheckIn || model.WorkState == CadWorkState.ModifiedUnsaved
            || model.IsModifiedInSolidWorks && !string.IsNullOrWhiteSpace(model.CheckedOutBy)) return true;
        if (!model.DocumentId.HasValue || string.IsNullOrWhiteSpace(model.CurrentRevision)
            || !histories.TryGetValue(model.DocumentId.Value, out var versions)) return false;
        var revision = model.CurrentRevision.TrimEnd('*');
        var before = archived?.Children?.Where(child => child.DocumentId == model.DocumentId
            && !string.IsNullOrWhiteSpace(child.Revision?.Display)).ToArray() ?? Array.Empty<DocumentReferenceNodeDto>();
        if (before.Length == 0 || before.Any(child => string.Equals(child.Revision.Display, revision, StringComparison.OrdinalIgnoreCase))) return false;
        var current = versions.FirstOrDefault(version => string.Equals(version.Revision?.Display, revision, StringComparison.OrdinalIgnoreCase));
        return current != null && before.Any(child =>
        {
            var source = versions.FirstOrDefault(version => string.Equals(version.Revision?.Display, child.Revision.Display, StringComparison.OrdinalIgnoreCase));
            return source != null && !PdmApiClient.ReleasedArchiveBaseMatches(source, current);
        });
    }
}
