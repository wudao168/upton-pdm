using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Upton.Pdm.SolidWorks;

public sealed partial class PdmAddin
{
    private sealed class RenameControlScope
    {
        internal readonly Dictionary<string, string[]> Parents = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
        internal readonly Dictionary<string, string> Issues = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    }

    // A visible project tree can omit documents. A positive hit is a candidate for
    // native direct-reference inspection, never evidence that all owners were found.
    private async Task<RenameControlScope> ReadRenameControlAsync(IEnumerable<string> modelPaths,
        IEnumerable<string> candidatePaths, CancellationToken token)
    {
        var result = new RenameControlScope();
        var models = ReadRenameBindings(modelPaths, result.Issues, token);
        if (models.Count == 0) return result;
        var client = apiClient;
        var session = CurrentEditJournalScope();
        var project = currentProjectId ?? GetExplicitProjectId(currentTree?.FullPath);
        const string unavailable = "无法核实受控图档的使用位置，请核对登录、项目权限和网络连接后重试。";
        if (session == null || !project.HasValue)
        {
            foreach (var path in models.Keys) result.Issues[path] = unavailable;
            return result;
        }

        // Capture the working directories and draft paths before leaving the caller.
        // No native CAD calls or UI work may run on the continuation.
        var candidates = new HashSet<string>((candidatePaths ?? Array.Empty<string>())
            .Where(path => !string.IsNullOrWhiteSpace(path) && Path.IsPathRooted(path)).Select(Path.GetFullPath),
            StringComparer.OrdinalIgnoreCase);
        foreach (var entry in localEdits.Values.Where(item => item.ProjectId == project && !string.IsNullOrWhiteSpace(item.SourcePath)))
            candidates.Add(Path.GetFullPath(entry.SourcePath));
        foreach (var context in controlledOpenManifests.Where(pair => pair.Value.ProjectId == project))
            foreach (var file in context.Value.Files ?? new List<ControlledOpenFileDto>())
                candidates.Add(ControlledReferenceMaterializer.ManifestPath(context.Key, file));

        try
        {
            var visible = await ReadRenameDocumentsAsync(client, project.Value, token).ConfigureAwait(false);
            var relations = await client.GetDocumentRelationsAsync(project.Value, token).ConfigureAwait(false)
                ?? throw new InvalidOperationException("未返回项目配图关系。");
            var drawings = relations.ToLookup(item => item.ModelDocumentId, item => item.DrawingDocumentId);
            var local = new Dictionary<Guid, List<string>>();
            foreach (var path in candidates)
            {
                token.ThrowIfCancellationRequested();
                if (!File.Exists(path) || !PdmDocumentIdentityStore.TryReadControlledMetadata(path, out var binding)
                    || binding.ProjectId != project || !visible.ContainsKey(binding.DocumentId)
                    || IsReadOnlyPreviewPath(path) || IsHistoricalDerivedPath(path)) continue;
                if (!local.TryGetValue(binding.DocumentId, out var paths))
                    local.Add(binding.DocumentId, paths = new List<string>());
                paths.Add(path);
            }

            // The cross-project endpoint accepts a single ID. Never issue queries
            // for scanned directory entries, duplicate occurrences or configurations.
            foreach (var group in models.GroupBy(pair => pair.Value.DocumentId))
            {
                token.ThrowIfCancellationRequested();
                if (group.Count() != 1 || !visible.TryGetValue(group.Key, out var model))
                {
                    foreach (var item in group) result.Issues[item.Key] = "无法唯一确认当前受控工作副本，请从所属项目重新打开。";
                    continue;
                }
                var path = group.First().Key;
                if (DocumentKindFromPath(path) != DocumentKindFromPath(model.FileName))
                {
                    result.Issues[path] = "图档类型与服务器记录不一致，请重新核对工作副本。";
                    continue;
                }
                var usages = await client.GetWhereUsedAsync(group.Key, token).ConfigureAwait(false)
                    ?? throw new InvalidOperationException("未返回受控图档使用位置。");
                var parents = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                if (usages.Any(usage => usage.ProjectId != project))
                    result.Issues[path] = "该图档存在跨项目引用，当前项目不能统一改名，请先核对使用位置。";
                foreach (var id in usages.Where(usage => usage.ProjectId == project).Select(usage => usage.ParentDocumentId)
                    .Concat(drawings[group.Key]).Distinct())
                {
                    // Where-used and model/drawing relations do not carry folder
                    // grants. Do not disclose names absent from the visible list.
                    if (id == group.Key || !visible.TryGetValue(id, out var owner))
                    {
                        result.Issues[path] = "存在无法核实的受控引用，请核对使用位置及访问权限。";
                        continue;
                    }
                    if (!local.TryGetValue(id, out var paths) || paths.Count != 1
                        || DocumentKindFromPath(paths[0]) != DocumentKindFromPath(owner.FileName))
                    {
                        result.Issues[path] = "引用图档缺少唯一可核实的本机工作副本，请先从所属项目获取并核对：" + owner.FileName;
                        continue;
                    }
                    parents.Add(paths[0]);
                }
                result.Parents[path] = parents.OrderBy(value => value, StringComparer.OrdinalIgnoreCase).ToArray();
            }
            if (session != CurrentEditJournalScope() || !ReferenceEquals(client, apiClient))
                throw new InvalidOperationException("登录范围已变化。");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception error)
        {
            LogDiagnostic("改名核对受控使用位置", error);
            result.Parents.Clear();
            foreach (var path in models.Keys) result.Issues[path] = unavailable;
        }
        return result;
    }

    // GetDocumentsAsync also refreshes document rules and captures its caller's
    // context. Start on the pool so a synchronous CAD callback cannot deadlock.
    private static async Task<Dictionary<Guid, DocumentDto>> ReadRenameDocumentsAsync(
        PdmApiClient client, Guid project, CancellationToken token)
    {
        var documents = await Task.Run(() => client.GetDocumentsAsync(project, token), token).ConfigureAwait(false);
        return documents.Where(item => item.ProjectId == project).ToDictionary(item => item.Id);
    }

    private Dictionary<string, PdmControlledFileMetadata> ReadRenameBindings(IEnumerable<string> paths,
        Dictionary<string, string> issues, CancellationToken token)
    {
        var result = new Dictionary<string, PdmControlledFileMetadata>(StringComparer.OrdinalIgnoreCase);
        var project = currentProjectId ?? GetExplicitProjectId(currentTree?.FullPath);
        var tree = EnumerateCadNodes(currentTree).Where(node => !string.IsNullOrWhiteSpace(node.FullPath))
            .ToLookup(node => node.FullPath, StringComparer.OrdinalIgnoreCase);
        foreach (var path in paths.Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            token.ThrowIfCancellationRequested();
            if (!File.Exists(path))
                issues[path] = "本地图档不存在，请重新核对图档路径。";
            else if (IsReadOnlyPreviewPath(path) || IsHistoricalDerivedPath(path)
                || tree[path].Any(node => node.IsReadOnlyPreview || node.IsExternalProvenance))
                issues[path] = "只读预览、历史图档或工作区外的受控副本不能改写，请使用当前工作副本。";
            else if (!PdmDocumentIdentityStore.TryReadControlledMetadata(path, out var binding))
            {
                if (PdmDocumentIdentityStore.IsControlledWorkspacePath(path) || tree[path].Any(node => node.DocumentId.HasValue)
                    || PdmDocumentIdentityStore.TryReadProvenance(path, out _, out _))
                    issues[path] = "受控图档身份不完整，请先从所属项目获取工作副本。";
            }
            else if (project == null || binding.ProjectId != project || tree[path].Any(node =>
                node.DocumentId.HasValue && node.DocumentId != binding.DocumentId
                || node.ProvenanceProjectId.HasValue && node.ProvenanceProjectId != project))
                issues[path] = "工作副本与当前项目或图档身份不一致，请重新打开所属项目的图档。";
            else result.Add(path, binding);
        }
        return result;
    }

    // Refresh grants immediately before the group writes. Never checkout, renew,
    // release or change permissions on behalf of the user.
    private async Task VerifyRenameWriteAccessAsync(IEnumerable<string> writePaths, CancellationToken token)
    {
        var issues = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var files = ReadRenameBindings(writePaths, issues, token);
        if (issues.Count != 0)
            throw new InvalidOperationException(string.Join("\r\n", issues.Select(issue => Path.GetFileName(issue.Key) + "：" + issue.Value)));
        if (files.Count == 0) return;
        var session = CurrentEditJournalScope();
        var client = apiClient;
        var project = files.First().Value.ProjectId.Value;
        if (session == null) throw new InvalidOperationException("请先登录并获取受影响图档的编辑权限。");
        foreach (var file in files)
        {
            if (localEdits.TryGetValue(file.Value.DocumentId, out var edit)
                && (edit.ProjectId != project || edit.SessionId != checkoutSessionId || edit.CheckoutSessionLost
                    || edit.DiscardPending || edit.AcquisitionRollbackPending || !PathsEqual(edit.SourcePath, file.Key)))
                throw new InvalidOperationException("本机编辑记录与工作副本不一致，请先核对并保留原有修改：" + Path.GetFileName(file.Key));
        }
        Dictionary<Guid, DocumentDto> documents;
        try
        {
            documents = await ReadRenameDocumentsAsync(client, project, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception error)
        {
            LogDiagnostic("改名核对受控图档编辑权限", error);
            throw new InvalidOperationException("无法核实受影响图档当前的编辑权限，请核对登录、项目授权和网络连接。", error);
        }
        token.ThrowIfCancellationRequested();
        if (!ReferenceEquals(client, apiClient) || session != CurrentEditJournalScope())
            throw new InvalidOperationException("当前登录范围已变化，请重新核对图档和编辑权限。");
        foreach (var file in files)
        {
            var expected = file.Value;
            if (!PdmDocumentIdentityStore.TryReadControlledMetadata(file.Key, out var actual)
                || actual.DocumentId != expected.DocumentId || actual.ProjectId != project || actual.VersionId != expected.VersionId)
                throw new InvalidOperationException("本机工作副本身份或版本已变化，请重新检查：" + Path.GetFileName(file.Key));
            documents.TryGetValue(expected.DocumentId, out var document);
            ValidateBatchPropertyWriteAccess(document, expected.DocumentId, project, authenticatedUsername,
                checkoutSessionId, DateTime.UtcNow, Path.GetFileName(file.Key), checkoutMachineName, ResolveUserDisplayName);
        }
    }

    private void EnsureRenameCopyDestination(string destinationPath)
    {
        var path = Path.GetFullPath(destinationPath);
        if (File.Exists(path) || Directory.Exists(path) || IsReadOnlyPreviewPath(path) || IsHistoricalDerivedPath(path)
            || localEdits.Values.Any(item => PathsEqual(item.SourcePath, path))
            || EnumerateCadNodes(currentTree).Any(item => PathsEqual(item.FullPath, path)))
            throw new InvalidOperationException("目标路径已占用或属于只读图档，请为独立副本选择新名称。");
    }

    // Bindings are keyed by machine and path, and cannot be read before the
    // destination exists. Copy only the default stream, then recheck for a stale
    // binding or receipt. Never remove a previous binding to force a new copy.
    private void VerifyIndependentRenameCopy(string destinationPath)
    {
        var project = currentProjectId ?? GetExplicitProjectId(currentTree?.FullPath);
        if (!File.Exists(destinationPath) || PdmDocumentIdentityStore.TryReadProvenance(destinationPath, out _, out _)
            || project.HasValue && PdmDocumentIdentityStore.TryReadArchiveMetadata(destinationPath, project.Value, out _))
            throw new InvalidOperationException("无法确认副本独立于原受控图档，请换用未绑定过图档的名称。");
    }
}
