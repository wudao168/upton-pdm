using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Upton.Pdm.SolidWorks;

public sealed partial class PdmAddin
{
    // Called only after the display scan has returned, during an explicit archive.
    // No FeatureManager/component handles are retained while native search runs.
    private IReadOnlyDictionary<string, string> ResolveArchiveFileLocations(CadTreeNode root)
    {
        if (IsSolidWorksCommandActive())
            throw new InvalidOperationException("请先完成SolidWorks当前命令，再核对存档引用位置。");
        var aliases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var restore = new List<Action>();
        var suppressedCandidates = new List<(CadTreeNode Node, CadTreeNode Owner)>();
        var inventories = new Dictionary<string, Tuple<string[], string[]>>(StringComparer.OrdinalIgnoreCase);
        var identicalCopies = new Dictionary<(string Source, string Copy), bool>();
        var visited = new HashSet<CadTreeNode>();
        var rootDirectory = root == null ? null : Path.GetDirectoryName(root.FullPath);
        var context = controlledOpenManifests.FirstOrDefault(pair => root != null && IsPathWithinDirectory(root.FullPath, pair.Key));
        var known = context.Value?.Files.ToDictionary(file => file.FileName, StringComparer.OrdinalIgnoreCase);
        Tuple<string[], string[]> Inventory(CadTreeNode owner)
        {
            if (inventories.TryGetValue(owner.FullPath, out var cached)) return cached;
            var previous = application.GetCurrentWorkingDirectory();
            try
            {
                if (!application.SetCurrentWorkingDirectory(Path.GetDirectoryName(owner.FullPath)))
                    throw new InvalidOperationException("无法设置存档引用核对目录：" + owner.FileName);
                var saved = PdmDependencyEntries(application.GetDocumentDependencies2(owner.FullPath, false, false, false) as Array, owner.FullPath)
                    .SelectMany(entry => entry.Value).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                var resolved = PdmDependencyEntries(application.GetDocumentDependencies2(owner.FullPath, false, true, false) as Array, owner.FullPath)
                    .SelectMany(entry => entry.Value).Where(File.Exists).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                return inventories[owner.FullPath] = Tuple.Create(saved, resolved);
            }
            finally
            {
                if (!application.SetCurrentWorkingDirectory(previous ?? string.Empty))
                    throw new InvalidOperationException("存档引用核对后未能恢复SolidWorks原工作目录，请重试；原图档未改写。");
            }
        }
        string FindVerifiedLocalPeer(CadTreeNode node, CadTreeNode owner, string source)
        {
            // An unmanaged assembly can be copied while its old directory is still reachable.
            // Keep both discovery passes on the same local bytes without rebinding PLM identities.
            if (string.IsNullOrWhiteSpace(rootDirectory) || !IsPathWithinDirectory(owner.FullPath, rootDirectory)
                || node.DocumentId.HasValue || node.IsModifiedInSolidWorks || node.IsRenamePendingSave
                || PdmDocumentIdentityStore.IsControlledWorkspacePath(owner.FullPath)) return null;
            var peer = Path.Combine(Path.GetDirectoryName(owner.FullPath), Path.GetFileName(source));
            if (PathsEqual(source, peer) || !File.Exists(peer)
                || PdmDocumentIdentityStore.TryReadLocalMetadata(source, out _)
                || PdmDocumentIdentityStore.TryReadLocalMetadata(peer, out _)) return null;
            if (!PathsEqual(node.SourceReferencePath, source) && !Inventory(owner).Item1.Any(path => PathsEqual(path, source)))
                return null;
            var key = (source.ToUpperInvariant(), peer.ToUpperInvariant());
            if (!identicalCopies.TryGetValue(key, out var matches))
            {
                try
                {
                    matches = new FileInfo(source).Length == new FileInfo(peer).Length
                        && string.Equals(ArchiveFileFingerprint.Read(source), ArchiveFileFingerprint.Read(peer), StringComparison.OrdinalIgnoreCase);
                }
                catch (IOException) { matches = false; }
                catch (UnauthorizedAccessException) { matches = false; }
                identicalCopies.Add(key, matches);
            }
            if (!matches || FindLoadedDocument(source)?.GetSaveFlag() == true || FindLoadedDocument(peer)?.GetSaveFlag() == true)
                return null;
            return peer;
        }
        void Visit(CadTreeNode node, CadTreeNode owner)
        {
            if (node == null || !visited.Add(node)) return;
            string controlledPath = null;
            if (owner != null && known != null && IsPathWithinDirectory(owner.FullPath, context.Key)
                && known.TryGetValue(node.FileName ?? string.Empty, out var file))
            {
                var expected = ControlledReferenceMaterializer.LocalPath(context.Key, file);
                if (CanUseDeferredArchiveCopy(node, file, expected)) controlledPath = expected;
            }
            if (owner != null && node.Role != CadReferenceRole.ExternalFileDependency
                && node.Status != CadReferenceStatus.Virtual && !node.IsStoredImport
                && !string.IsNullOrWhiteSpace(node.FullPath)
                && !NativeArchiveManifest.IsInterconnectCachePath(node.FullPath)
                && !IsSolidWorksTemporaryVirtualComponentPath(node.FullPath) && File.Exists(owner.FullPath))
            {
                var old = node.FullPath;
                var actual = controlledPath;
                if (actual == null && File.Exists(old))
                {
                    actual = FindVerifiedLocalPeer(node, owner, old);
                }
                else if (actual == null)
                {
                    var inventory = Inventory(owner);
                    var matches = inventory.Item2.Where(path => string.Equals(Path.GetFileName(path), node.FileName, StringComparison.OrdinalIgnoreCase)).ToArray();
                    if (matches.Length > 1)
                        throw new InvalidOperationException("所属图档的原生引用解析出多个同名文件，未自动替换：" + owner.FileName + " → " + node.FileName);
                    actual = matches.SingleOrDefault();
                    // A moved local design may keep the saved spelling beside its owner.
                    var peer = Path.Combine(Path.GetDirectoryName(owner.FullPath), Path.GetFileName(old));
                    if (actual == null && (PathsEqual(node.SourceReferencePath, old)
                        || inventory.Item1.Any(path => PathsEqual(path, old) || PathsEqual(path, node.SourceReferencePath)))
                        && File.Exists(peer)) actual = peer;
                }
                if (actual != null && node.DocumentId.HasValue
                    && PdmDocumentIdentityStore.TryReadLocalMetadata(actual, out var actualBinding)
                    && actualBinding.DocumentId != node.DocumentId)
                    throw new InvalidOperationException("定位到的文件与当前图档身份不一致，未自动替换：" + node.FileName);
                if (actual != null && PdmDocumentIdentityStore.IsControlledWorkspacePath(owner.FullPath))
                {
                    if (!PdmDocumentIdentityStore.TryReadLocalMetadata(owner.FullPath, out var parentBinding)
                        || !PdmDocumentIdentityStore.TryReadLocalMetadata(actual, out var binding)
                        || !parentBinding.ProjectId.HasValue || binding.ProjectId != parentBinding.ProjectId || !binding.VersionId.HasValue
                        || node.DocumentId.HasValue && node.DocumentId != binding.DocumentId) actual = null;
                }
                if (actual != null)
                {
                    if (aliases.TryGetValue(old, out var existing) && !PathsEqual(existing, actual))
                        throw new InvalidOperationException("同一旧地址对应不同实际文件，未自动更改存档范围：" + node.FileName);
                    aliases[old] = actual;
                    var originalReference = node.SourceReferencePath;
                    var originalStatus = node.Status;
                    var outside = node.IsOutsideNativeFileScope;
                    restore.Add(() => { node.FullPath = old; node.SourceReferencePath = originalReference;
                        node.Status = originalStatus; node.IsOutsideNativeFileScope = outside; });
                    if (string.IsNullOrWhiteSpace(node.SourceReferencePath)) node.SourceReferencePath = old;
                    node.FullPath = actual;
                    node.IsOutsideNativeFileScope = false;
                    if (node.Status == CadReferenceStatus.Missing)
                        node.Status = node.IsSuppressed ? CadReferenceStatus.Suppressed : CadReferenceStatus.Normal;
                    PluginDiagnosticLog.Record("存档引用定位", owner.FileName + "：" + old + " → " + actual + "；仅更新本次存档位置，原文件与名称保留。");
                }
                else if (node.IsSuppressed && node.Kind == CadDocumentKind.Part && !node.DocumentId.HasValue
                    && !node.IsModifiedInSolidWorks && !node.IsRenamePendingSave && File.Exists(old))
                    suppressedCandidates.Add((node, owner));
            }
            var childOwner = node.Kind == CadDocumentKind.Assembly || node.Kind == CadDocumentKind.Drawing ? node : owner;
            foreach (var child in node.Children) Visit(child, childOwner);
            foreach (var model in node.ReferencedModels) Visit(model, childOwner);
        }
        try
        {
            Visit(root, null);
            var omittedModels = new Dictionary<CadTreeNode, CadTreeNode>();
            foreach (var candidate in suppressedCandidates)
            {
                var path = candidate.Node.FullPath;
                var directory = Path.GetDirectoryName(candidate.Owner.FullPath);
                if (string.IsNullOrWhiteSpace(rootDirectory) || !IsPathWithinDirectory(candidate.Owner.FullPath, rootDirectory)
                    || PdmDocumentIdentityStore.IsControlledWorkspacePath(candidate.Owner.FullPath)
                    || IsPathWithinDirectory(path, rootDirectory) || string.IsNullOrWhiteSpace(directory)) continue;
                var peer = Path.Combine(directory, candidate.Node.FileName);
                if (!File.Exists(peer) || PdmDocumentIdentityStore.TryReadLocalMetadata(path, out _)
                    || PdmDocumentIdentityStore.TryReadLocalMetadata(peer, out _)
                    || !PathsEqual(candidate.Node.SourceReferencePath, path) && !Inventory(candidate.Owner).Item1.Any(saved => PathsEqual(saved, path))
                    || FindLoadedDocument(path) != null) continue;
                ArchiveMissingReferencePolicy.OmitUnverifiedCopiedReference(candidate.Owner, candidate.Node);
                omittedModels.Add(candidate.Node, candidate.Owner);
            }
            if (aliases.Count != 0 || omittedModels.Count != 0)
                (scanner ?? new SolidWorksReferenceTreeScanner(application)).ReconcileRelocatedArchiveDrawings(root, aliases, omittedModels);
        }
        catch { foreach (var undo in restore.AsEnumerable().Reverse()) undo(); throw; }
        return aliases;
    }
}
