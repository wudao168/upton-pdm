using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SolidWorks.Interop.sldworks;

namespace Upton.Pdm.SolidWorks;

public sealed partial class PdmAddin
{
    private int nativeTreeForOperation;
    private readonly HashSet<CadTreeNode> passiveIndexLoads = new HashSet<CadTreeNode>();

    private void OnStructureViewRequested(object sender, EventArgs args)
    {
        if (currentTree != null && currentProjectId.HasValue && apiClient?.IsAuthenticated == true && !DeferBackgroundTreeRefresh())
            _ = RefreshPassiveMetadataAsync(currentTree, currentProjectId.Value, BeginMetadataRefresh());
    }

    private async void OnStructureNodeRequested(object sender, CadTreeNodeEventArgs args)
    {
        if (currentTree == null || !currentProjectId.HasValue || apiClient?.IsAuthenticated != true || DeferBackgroundTreeRefresh()) return;
        var token = BeginMetadataRefresh();
        try
        {
            var projectId = currentProjectId.Value;
            var documents = await GetProjectDocumentsForNavigationAsync(projectId, token);
            await LoadPassiveStructureAsync(args.Node, projectId, documents.ToDictionary(item => item.Id), token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error)
        {
            LogDiagnostic("展开PLM结构索引", error);
            taskPaneControl.SetTreeNotice("该结构暂未读取完整，请重新展开或刷新；本地修改已保留。");
        }
        finally { ReleasePassiveMetadataOwner(token); }
    }

    // Activation/save notifications must not resolve components or search drawings.
    // Cached structure is presentation data until an explicit PLM operation verifies it.
    private void RefreshPassiveTree(IModelDoc2 document, bool structureChanged)
    {
        var path = document.GetPathName() ?? string.Empty;
        var identity = string.IsNullOrWhiteSpace(path) ? document.GetTitle() ?? string.Empty : path;
        var sameDocument = currentTree != null && string.Equals(currentDocumentIdentity, identity, StringComparison.OrdinalIgnoreCase);
        var tree = currentTree;
        var projectId = currentProjectId;
        if (!sameDocument)
        {
            lock (activeTreeCacheSync)
                tree = activeTreeCache.Values.Select(entry => entry.Tree)
                    .FirstOrDefault(cached => string.Equals(DocumentIdentity(cached), identity, StringComparison.OrdinalIgnoreCase));
            if (tree == null)
            {
                var name = string.IsNullOrWhiteSpace(path) ? identity : Path.GetFileName(path);
                var kind = document.GetType();
                tree = new CadTreeNode { FullPath = path, FileName = name, DisplayName = Path.GetFileNameWithoutExtension(name),
                    InstancePath = name, Kind = kind == 2 ? CadDocumentKind.Assembly
                        : kind == 3 ? CadDocumentKind.Drawing : kind == 1 ? CadDocumentKind.Part : CadDocumentKind.Other,
                    LocalStructureDeferred = true };
                RestorePersistedDocumentIdentities(tree);
            }
            projectId = GetExplicitProjectId(path);
        }

        // Passive selection matches the active document's declared path. Other inventory
        // entries may be missing locally and have no bearing on the displayed tree.
        var context = controlledOpenManifests.FirstOrDefault(entry => IsPathWithinDirectory(path, entry.Key));
        var loadedFile = context.Value?.Files.FirstOrDefault(file => PathsEqual(path, ControlledReferenceMaterializer.ManifestPath(context.Key, file)));
        var modified = document.GetSaveFlag();
        if (structureChanged) tree.LocalStructureDeferred = true;
        if (loadedFile != null)
        {
            tree.OpenedVersionId = loadedFile.VersionId;
            tree.OpenedRevision = tree.CurrentRevision = loadedFile.Revision;
            tree.LoadedDrawingVersion = loadedFile.DrawingVersion;
        }
        tree.IsModifiedInSolidWorks = modified;
        if (modified) tree.WorkState = CadWorkState.ModifiedUnsaved;
        else if (tree.WorkState == CadWorkState.ModifiedUnsaved)
            tree.WorkState = string.IsNullOrWhiteSpace(tree.CheckedOutBy) ? CadWorkState.None : CadWorkState.Editable;

        // COM can fail during activation. Publish the identity only after reading the
        // active document so the next idle can retry a failed switch.
        if (!sameDocument)
        {
            CancelMetadataRefresh();
            Interlocked.Increment(ref projectResolutionGeneration);
            currentTree = tree;
            currentDocumentIdentity = identity;
            currentTreeCacheKey = identity + "\n";
            OnDrawingToolDocumentChanged(tree.FullPath);
            currentProjectId = projectId;
        }
        taskPaneControl.SetProjectContextAvailable(true);
        taskPaneControl.SelectProject(currentProjectId);
        taskPaneControl.SetTree(currentTree);

        CacheActiveTree(currentTreeCacheKey, currentTree, currentProjectId);
        taskPaneControl.SetTreeNotice(currentTree.LocalStructureDeferred
            ? "结构按需读取；执行PLM操作时核对实际图档。" : string.Empty);
        if (currentProjectId.HasValue && apiClient?.IsAuthenticated == true)
            _ = RefreshPassiveMetadataAsync(currentTree, currentProjectId.Value, BeginMetadataRefresh());
        LogOperation("设计树轻量刷新，未读取原生组件结构：" + path);
    }

    private async Task RefreshPassiveMetadataAsync(CadTreeNode tree, Guid projectId, CancellationToken token)
    {
        // The normal editing path uses database metadata, never per-file hashes/history
        // or ApplyWorkingStatesAsync (which can read every loaded CAD document).
        try
        {
            var documentsTask = GetProjectDocumentsForNavigationAsync(projectId, token);
            var relationsTask = GetNavigationRelationsAsync(projectId, token);
            await Task.WhenAll(documentsTask, relationsTask);
            var documents = await documentsTask;
            token.ThrowIfCancellationRequested();
            if (!ReferenceEquals(tree, currentTree) || DeferBackgroundTreeRefresh()) return;
            var byId = documents.Where(item => item.ProjectId == projectId).ToDictionary(item => item.Id);
            ReconcilePassiveDrawings(tree, byId, await relationsTask);
            ApplyPassiveDocumentAccess(tree, byId);
            taskPaneControl.SetTree(tree);
            if (tree.LocalStructureDeferred && !tree.Children.Any(child => child.Kind != CadDocumentKind.Drawing
                    && CadDesignTreeDisplay.IsStructureNode(child)) && taskPaneControl.IsStructureTabVisible)
                await LoadPassiveStructureAsync(tree, projectId, byId, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error)
        {
            LogDiagnostic("读取设计树轻量状态", error);
            if (ReferenceEquals(tree, currentTree)) taskPaneControl.SetTreeNotice("图档状态暂未更新，请刷新重试；本地修改已保留。");
        }
        finally { ReleasePassiveMetadataOwner(token); }
    }

    private void ApplyPassiveDocumentAccess(CadTreeNode tree, IReadOnlyDictionary<Guid, DocumentDto> documents)
        => ApplyTreeDocumentAccess(tree, EnumerateCadNodes(tree), documents);

    private void ApplyTreeDocumentAccess(CadTreeNode tree, IEnumerable<CadTreeNode> nodes,
        IReadOnlyDictionary<Guid, DocumentDto> documents)
    {
        foreach (var node in nodes)
        {
            // A fresh read is authoritative even when a file disappeared from the
            // permitted scope or an older server omitted its authorization result.
            // Receipts from checkout/save still use ApplyCheckoutDocument directly.
            node.OperationAccess = null;
            if (node.DocumentId.HasValue && documents.TryGetValue(node.DocumentId.Value, out var document))
            {
                ApplyCheckoutDocument(node, document);
                node.LatestRevision = document.Revision?.Display ?? string.Empty;
            }
            else
            {
                node.CheckedOutBy = null;
                node.CheckedOutAt = null;
                node.CheckoutSessionId = null;
                node.CheckoutMachine = string.Empty;
                node.CheckoutLastHeartbeatAt = null;
                node.HasCurrentEditSession = false;
                node.CheckoutSessionLost = false;
            }
        }
        PluginDiagnosticLog.Record("设计树获取权限", "图档=" + tree.FileName + "；已绑定=" + tree.DocumentId.HasValue
            + "；授权结果=" + (tree.OperationAccess == null ? "未取得" : tree.OperationAccess.CanCheckout ? "允许" : "拒绝")
            + "；原因=" + (tree.OperationAccess?.Reason ?? "") + "；业务状态=" + tree.LifecycleState
            + "；审核锁定=" + tree.DrawingReviewLocked);
    }

    private void ReleasePassiveMetadataOwner(CancellationToken token)
    {
        CancellationTokenSource owner;
        lock (metadataRefreshSync)
        {
            if (!metadataRefreshOwners.TryGetValue(token, out owner)) return;
            metadataRefreshOwners.Remove(token);
            if (ReferenceEquals(metadataRefreshCancellation, owner)) metadataRefreshCancellation = null;
        }
        _ = Task.Run(() => { lock (metadataRefreshSync) owner.Dispose(); });
    }

    private async Task LoadPassiveStructureAsync(CadTreeNode tree, Guid projectId,
        IReadOnlyDictionary<Guid, DocumentDto> documents, CancellationToken token)
    {
        if (!CanExpandPassiveStructure(currentTree, tree))
        {
            tree.DisplayStructurePending = false;
            return;
        }
        if (!tree.DocumentId.HasValue || !passiveIndexLoads.Add(tree)) return;
        try
        {
            var versions = await GetNavigationLatestVersionsAsync(tree.DocumentId.Value, token);
            var version = versions.FirstOrDefault();
            // A displayed old working base must never silently acquire a latest structure.
            var boundVersion = tree.OpenedVersionId;
            if (PdmDocumentIdentityStore.TryReadLocalMetadata(tree.FullPath, out var binding) && binding.VersionId.HasValue)
                boundVersion = binding.VersionId;
            if (boundVersion.HasValue && boundVersion != version?.Id)
                version = (await apiClient.GetVersionsAsync(tree.DocumentId.Value, token)).FirstOrDefault(item => item.Id == boundVersion);
            var relations = await GetNavigationRelationsAsync(projectId, token);
            token.ThrowIfCancellationRequested();
            if (!CanExpandPassiveStructure(currentTree, tree) || currentProjectId != projectId || DeferBackgroundTreeRefresh()
                || version?.ReferenceSnapshot?.DocumentId != tree.DocumentId) return;
            var indexed = MapProjectTree(version.ReferenceSnapshot, documents, true);
            ReconcileProjectDrawings(indexed, documents, relations);
            if (!ReferenceEquals(tree, currentTree) && !string.IsNullOrWhiteSpace(tree.Configuration)
                && !string.Equals(tree.Configuration, indexed.Configuration, StringComparison.OrdinalIgnoreCase)) return;
            var context = controlledOpenManifests.FirstOrDefault(pair => IsPathWithinDirectory(currentTree.FullPath, pair.Key));
            var files = context.Value?.Files ?? new List<ControlledOpenFileDto>();
            foreach (var node in EnumerateCadNodes(indexed).ToArray())
            {
                var matches = files.Where(file => file.DocumentId == node.DocumentId).Take(2).ToArray();
                if (matches.Length == 1)
                {
                    var candidate = ControlledReferenceMaterializer.ManifestPath(context.Key, matches[0]);
                    if (IsPathWithinDirectory(candidate, context.Key)) node.FullPath = candidate;
                    node.OpenedVersionId = matches[0].VersionId;
                    node.LoadedDrawingVersion = matches[0].DrawingVersion;
                    if (context.Value.UsesLatestModelReferences && !ReferenceEquals(node, indexed)
                        && node.Kind == CadDocumentKind.Assembly && !string.Equals(node.CurrentRevision, matches[0].Revision, StringComparison.OrdinalIgnoreCase))
                        node.Children.Clear(); // Expanding this node reads its own newly loaded version.
                    node.CurrentRevision = matches[0].Revision;
                }
                node.LocalStructureDeferred = true;
                node.DisplayStructurePending = CadDesignTreeDisplay.IsStructureNode(node)
                    && node.Kind == CadDocumentKind.Assembly && node.DocumentId.HasValue
                    && !node.Children.Any(child => child.Kind != CadDocumentKind.Drawing && CadDesignTreeDisplay.IsStructureNode(child));
                if (!ReferenceEquals(tree, currentTree) && !string.IsNullOrWhiteSpace(indexed.InstancePath)
                    && node.InstancePath.StartsWith(indexed.InstancePath + "/", StringComparison.OrdinalIgnoreCase))
                    node.InstancePath = tree.InstancePath + node.InstancePath.Substring(indexed.InstancePath.Length);
            }
            tree.Children.Clear();
            tree.Children.AddRange(indexed.Children);
            tree.Configuration = indexed.Configuration;
            tree.OpenedVersionId = version.Id;
            tree.CurrentRevision = version.Revision?.Display ?? tree.CurrentRevision;
            tree.DisplayStructurePending = false;
            ReconcilePassiveDrawings(tree, documents, relations);
            ApplyPassiveDocumentAccess(tree, documents);
            taskPaneControl.SetTree(currentTree);
            taskPaneControl.SetTreeNotice("已显示PLM结构索引；存档时核对本地实际结构。");
        }
        finally { passiveIndexLoads.Remove(tree); }
    }

    private void ReconcilePassiveDrawings(CadTreeNode tree, IReadOnlyDictionary<Guid, DocumentDto> documents,
        IReadOnlyList<DocumentModelDrawingRelationDto> relations)
    {
        ReconcileProjectDrawings(tree, documents, relations);
        var context = controlledOpenManifests.FirstOrDefault(pair => IsPathWithinDirectory(currentTree.FullPath, pair.Key));
        foreach (var model in EnumerateCadNodes(tree).Where(node => node.Kind != CadDocumentKind.Drawing))
            foreach (var drawing in model.Children.Where(node => node.Kind == CadDocumentKind.Drawing))
            {
                if (string.IsNullOrWhiteSpace(drawing.FullPath) && context.Value != null)
                {
                    var matches = context.Value.Files.Where(file => file.DocumentId == drawing.DocumentId).Take(2).ToArray();
                    if (matches.Length == 1)
                    {
                        var path = ControlledReferenceMaterializer.ManifestPath(context.Key, matches[0]);
                        if (IsPathWithinDirectory(path, context.Key))
                        {
                            drawing.FullPath = path;
                            drawing.OpenedVersionId = matches[0].VersionId;
                        }
                    }
                }
                if (!drawing.ReferencedModels.Any(reference => reference.DocumentId == model.DocumentId))
                    drawing.ReferencedModels.Add(model);
            }
    }

    private static bool CanExpandPassiveStructure(CadTreeNode root, CadTreeNode target)
    {
        if (root == null || !CadDesignTreeDisplay.IsStructureNode(target)) return false;
        var parents = new Dictionary<CadTreeNode, CadTreeNode> { [root] = null };
        var pending = new Stack<CadTreeNode>();
        pending.Push(root);
        while (pending.Count > 0)
        {
            var node = pending.Pop();
            if (ReferenceEquals(node, target))
            {
                var identity = CadDesignTreeDisplay.Identity(target);
                for (var parent = parents[node]; parent != null; parent = parents[parent])
                    if (string.Equals(CadDesignTreeDisplay.Identity(parent), identity, StringComparison.OrdinalIgnoreCase)) return false;
                return true;
            }
            foreach (var child in node.Children.Where(CadDesignTreeDisplay.IsStructureNode))
                if (!parents.ContainsKey(child)) { parents[child] = node; pending.Push(child); }
        }
        return false;
    }

    private CadTreeNodeEventArgs EnsureNativeTreeForOperation(CadTreeNodeEventArgs selection)
    {
        if (nativeFileOpenInProgress != 0)
        {
            ReconcileNativeCommandBeforeUserOperation();
            if (nativeFileOpenInProgress != 0)
                throw new InvalidOperationException("SolidWorks 仍在打开图档或执行命令，请完成或取消当前操作后重试。");
        }
        if (currentTree != null && !currentTree.LocalStructureDeferred) return selection;
        Interlocked.Increment(ref nativeTreeForOperation);
        try { RefreshTree(true); }
        finally { Interlocked.Decrement(ref nativeTreeForOperation); }
        if (currentTree == null || currentTree.LocalStructureDeferred)
            throw new InvalidOperationException("当前图档实际结构尚未读取完整，请等待SolidWorks就绪后重试；本地修改已保留。");
        if (selection == null) return null;
        CadTreeNode Resolve(CadTreeNode selected)
        {
            if (selected == null) return null;
            var matches = EnumerateCadNodes(currentTree).Where(node => !string.IsNullOrWhiteSpace(selected.FullPath)
                ? PathsEqual(node.FullPath, selected.FullPath) : selected.DocumentId.HasValue && node.DocumentId == selected.DocumentId).ToArray();
            var match = matches.FirstOrDefault(node => node.InstancePath == selected.InstancePath) ?? matches.FirstOrDefault();
            if (match == null) throw new InvalidOperationException("所选图档已不在当前实际结构中，请重新选择：" + selected.FileName);
            return match;
        }
        return new CadTreeNodeEventArgs(Resolve(selection.Node), selection.Nodes.Select(Resolve).ToArray(), selection.UsesCheckedSelection);
    }
}
