using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using SolidWorks.Interop.sldworks;

namespace Upton.Pdm.SolidWorks;

public sealed partial class PdmAddin
{
    private static InvalidOperationException DrawingPreviewCheckoutConflict(string fileName) =>
        new InvalidOperationException("当前工程图是预览或历史副本：" + fileName
            + "。已保留窗口和修改。请先保留未保存内容，关闭该预览后从工作区打开最新版，再获取编辑权限。");

    // A drawing may be reopened by SOLIDWORKS after the in-memory open manifest
    // was lost. Use a fresh server manifest as a candidate only. The caller still
    // checks file baselines, native views and leases before caching this context.
    private static KeyValuePair<string, ControlledOpenManifestDto> DrawingCheckoutContext(string path,
        Guid projectId, Guid rootId, ControlledOpenManifestDto latest, IReadOnlyList<BatchOperationItem> selected)
    {
        var folder = NormalizeDirectory(Path.GetDirectoryName(path));
        if (latest?.Files == null || latest.ProjectId != projectId || latest.RootDocumentId != rootId
            || !IsCurrentProjectWorkingPath(path, latest.ProjectCode)
            || !PathsEqual(path, ManagedCadPaths.Resolve(folder, latest.RootRelativePath))
            || !latest.Files.Any(f => f.IsRoot && f.DocumentId == rootId && f.VersionId == latest.RootVersionId)
            || latest.Files.GroupBy(f => f.DocumentId).Any(group => group.Count() != 1))
            throw DrawingContextMismatch(Path.GetFileName(path));
        var context = new KeyValuePair<string, ControlledOpenManifestDto>(folder, latest);
        foreach (var item in selected)
            if (FindWorkingManifestFile(context, item.Node.DocumentId, item.Node.FullPath) == null)
                throw DrawingContextMismatch(item.Node.FileName);
        foreach (var file in latest.Files.Where(file => file.DocumentId == rootId
            || selected.Any(item => item.Node.DocumentId == file.DocumentId)))
        {
            var local = ControlledReferenceMaterializer.ManifestPath(folder, file);
            if (!IsPathWithinDirectory(local, folder) || !File.Exists(local)
                || !WorkingReuseBindingMatches(local, projectId, file))
                throw DrawingContextMismatch(file.FileName);
        }
        return context;
    }

    private void VerifyDrawingCheckoutViews(IModelDoc2 drawing, string path, ControlledOpenManifestDto scope,
        IReadOnlyList<BatchOperationItem> selected, ISet<string> missing)
    {
        if (!ReferenceEquals(FindLoadedDocument(path), drawing) || !(drawing is IDrawingDoc)
            || !PathsEqual(drawing.GetPathName(), path))
            throw DrawingContextMismatch(Path.GetFileName(path));
        ControlledOpenBoundary.RequireLoadedSources(application, path, scope);
        var models = selected.Where(item => item.Node.Kind is CadDocumentKind.Part or CadDocumentKind.Assembly)
            .Select(item => item.Node).ToArray();
        var modelPaths = models.ToLookup(m => m.FullPath, StringComparer.OrdinalIgnoreCase);
        var verifiedModels = new Dictionary<string, ControlledOpenFileDto>(StringComparer.OrdinalIgnoreCase);
        var views = new CadTreeNode { Kind = CadDocumentKind.Drawing, FullPath = path,
            FileName = Path.GetFileName(path), DocumentId = scope.RootDocumentId };
        ValidateControlledLoadedSourcesCore(drawing, path, scope, application, missing, true, (view, modelPath) =>
        {
            if (models.Length == 0 || string.IsNullOrWhiteSpace(modelPath)) return;
            if (!verifiedModels.TryGetValue(modelPath, out var file))
            {
                var matched = modelPaths[modelPath].FirstOrDefault() ?? models.FirstOrDefault(m => PathsEqual(m.FullPath, modelPath));
                if (matched == null) return;
                file = scope.Files.FirstOrDefault(f => f.DocumentId == matched.DocumentId);
                if (file == null || !WorkingReuseBindingMatches(modelPath, scope.ProjectId, file))
                    throw DrawingContextMismatch(matched.FileName);
                verifiedModels.Add(modelPath, file);
            }
            views.ReferencedModels.Add(new CadTreeNode { Kind = DocumentKindFromPath(modelPath),
                FileName = file.FileName, FullPath = modelPath, Configuration = view.ReferencedConfiguration,
                DocumentId = file.DocumentId, OpenedVersionId = file.VersionId, ProvenanceProjectId = scope.ProjectId });
        }, requireWorkingViewPaths: true);
        if (models.Length == 0) return;
        views.DrawingViewsRead = true;
        var resolve = CreateArchiveEntryResolver(views);
        foreach (var model in models) resolve(model);
    }

    private async Task<bool> TryAcquireDrawingWorkingCopiesAsync(IReadOnlyList<BatchOperationItem> selected, Guid projectId)
    {
        if (selected.Count == 0 || selected.Any(item => item.Node.Kind != CadDocumentKind.Drawing
            || !item.Node.DocumentId.HasValue || item.Node.IsReadOnlyPreview
            || !PdmDocumentIdentityStore.IsControlledWorkspacePath(item.Node.FullPath)
            || IsReadOnlyPreviewPath(item.Node.FullPath) || IsHistoricalDerivedPath(item.Node.FullPath))) return false;
        if (!EnsureEditJournal()) throw new InvalidOperationException("工程图编辑恢复记录尚未准备完成，已保留当前窗口和修改，请重新登录后重试。");
        var documents = (await apiClient.GetDocumentsAsync(projectId, lifetime.Token)).ToDictionary(document => document.Id);
        var targets = new List<Tuple<CadTreeNode, ControlledOpenFileDto, DocumentVersionDto, DocumentDto>>();
        foreach (var item in selected.GroupBy(item => item.Node.DocumentId.Value).Select(group => group.First()))
        {
            var node = item.Node; var id = node.DocumentId.Value;
            var latest = (await apiClient.GetVersionsAsync(id, lifetime.Token, 1)).FirstOrDefault();
            if (!documents.TryGetValue(id, out var document) || document.ProjectId != projectId || document.Kind != (int)CadDocumentKind.Drawing
                || !string.Equals(document.FileName, node.FileName, StringComparison.OrdinalIgnoreCase)
                || latest == null || !File.Exists(node.FullPath)
                || !PdmDocumentIdentityStore.TryReadLocalMetadata(node.FullPath, out var binding)
                || binding.DocumentId != id || binding.ProjectId != projectId || !binding.VersionId.HasValue)
                throw new InvalidOperationException("当前工程图副本的图档、项目或版本需要核对，已保留全部窗口和文件；未切换或保存上层装配体：" + node.FileName);
            if (binding.VersionId != latest.Id)
            {
                await RefreshDrawingForCheckoutAsync(node, projectId, latest, binding);
                if (!PdmDocumentIdentityStore.TryReadLocalMetadata(node.FullPath, out binding) || binding.VersionId != latest.Id)
                    throw new InvalidOperationException("工程图最新版的本地校验记录尚未完成，未获取编辑权限：" + node.FileName);
            }
            var file = new ControlledOpenFileDto { DocumentId = id, VersionId = latest.Id, FileName = node.FileName,
                RelativePath = node.FileName, Sha256 = binding.Sha256, FileLength = binding.FileLength ?? latest.FileLength, Revision = binding.Revision };
            localEdits.TryGetValue(id, out var draft);
            var ownLease = document.CheckoutSessionId == checkoutSessionId
                && string.Equals(document.CheckedOutBy, authenticatedUsername, StringComparison.OrdinalIgnoreCase);
            var verifiedDraft = WorkingReuseDraftMatches(node.FullPath, file, document, draft, checkoutSessionId, authenticatedUsername);
            var loaded = FindLoadedDocument(node.FullPath);
            if (!VersionMatchesLocalFile(latest, node.FullPath, ComputeFileHash(node.FullPath)) && !verifiedDraft
                || loaded?.GetSaveFlag() == true && !loaded.IsOpenedReadOnly() && !ownLease && !verifiedDraft)
                throw new InvalidOperationException("当前工程图存在尚未核对的本地修改，已保留其窗口和内容，未重新下载或覆盖文件：" + node.FileName);
            targets.Add(Tuple.Create(node, file, latest, document));
        }
        foreach (var target in targets)
        {
            var node = target.Item1; var id = node.DocumentId.Value; var previous = target.Item4;
            var created = string.IsNullOrWhiteSpace(previous.CheckedOutBy);
            try
            {
                var document = previous;
                if (document.CheckoutSessionId != checkoutSessionId || !string.Equals(document.CheckedOutBy, authenticatedUsername, StringComparison.OrdinalIgnoreCase))
                {
                    plmAuthoritativeCheckouts.Add(id);
                    try { document = await AcquireRecordedCheckoutAsync(id, projectId, node.FullPath, created); }
                    finally { plmAuthoritativeCheckouts.Remove(id); }
                }
                if (document.Id != id || document.ProjectId != projectId || document.CheckoutSessionId != checkoutSessionId
                    || !string.Equals(document.CheckedOutBy, authenticatedUsername, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("服务器尚未确认当前工程图的编辑权限，已保留原窗口和文件。");
                var latest = (await apiClient.GetVersionsAsync(id, lifetime.Token, 1)).FirstOrDefault();
                if (latest?.Id != target.Item3.Id) throw new InvalidOperationException("获取期间工程图存档版本发生变化，已停止解锁并保留当前窗口和文件。");
                var matching = (currentTree == null ? Enumerable.Empty<CadTreeNode>() : EnumerateCadNodes(currentTree))
                    .Where(candidate => candidate.DocumentId == id && PathsEqual(candidate.FullPath, node.FullPath)).Concat(new[] { node }).Distinct().ToArray();
                ApplyCheckoutDocumentToMatchingInstances(matching, document);
                localEdits.TryGetValue(id, out var recorded);
                if (!WorkingReuseDraftMatches(node.FullPath, target.Item2, document, recorded, checkoutSessionId, authenticatedUsername))
                    throw new InvalidOperationException("工程图恢复记录尚未与当前路径和版本对应，已保留窗口、修改及权限，未切换上层装配体。");
                await EnsureCheckedOutDocumentEditableAsync(node.FullPath, id, projectId, document.CheckedOutAt);
                LogOperation("工程图原位获取完成 document=" + id + " path=" + node.FullPath + " alreadyOwned=" + !created + " reopened=0 replaced=0");
            }
            catch
            {
                await RecoverRecordedAcquisitionsAsync();
                throw;
            }
        }
        CompleteRecordedAcquisitions(targets.Select(target => target.Item1.DocumentId.Value));
        return true;
    }
}
