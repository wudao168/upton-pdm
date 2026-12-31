using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows.Forms;
using SolidWorks.Interop.sldworks;
using Upton.Pdm.LocalSettings;

namespace Upton.Pdm.SolidWorks;

public sealed partial class PdmAddin
{
    private static string documentRenameRecoveryDirectory = PlmClientDataPaths.GetPath("rename-recovery");
    private static readonly StringComparer RenamePaths = StringComparer.OrdinalIgnoreCase;

    private Array ReadRenameDependencyPairs(string path, bool search)
    {
        var previous = application.GetCurrentWorkingDirectory();
        try { return application.GetDocumentDependencies2(path, false, search, false) as Array; }
        finally
        {
            if (!RenamePaths.Equals(previous, application.GetCurrentWorkingDirectory())
                && !application.SetCurrentWorkingDirectory(previous ?? string.Empty))
                throw new InvalidOperationException("核对引用后无法恢复工作目录，已停止改名。");
        }
    }

    private string[] ReadRenameReferences(string path, bool search) =>
        PdmDependencyEntries(ReadRenameDependencyPairs(path, search), path).SelectMany(e => e.Value).ToArray();

    private static bool RenameFileKind(string path) =>
        new[] { ".SLDASM", ".SLDPRT", ".SLDDRW" }.Contains(Path.GetExtension(path), RenamePaths);

    private static Dictionary<string, (long, long)> RenameFilesInScope(IEnumerable<string> roots, IEnumerable<string> known)
    {
        var files = new Dictionary<string, (long, long)>(RenamePaths);
        var folders = new HashSet<string>(RenamePaths);
        var queue = new Queue<string>(roots.Select(Path.GetFullPath));
        void Add(string path)
        {
            if (string.IsNullOrWhiteSpace(path) || !RenameFileKind(path) || Path.GetFileName(path).StartsWith("~$", StringComparison.Ordinal)
                || IsSolidWorksTemporaryVirtualComponentPath(path)) return;
            var file = new FileInfo(path);
            if (files.ContainsKey(file.FullName)) return;
            if (!file.Exists || file.Length == 0 || (file.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidOperationException("检查范围内存在缺失、空白或链接图档，请核实实际文件：" + path);
            files.Add(file.FullName, (file.Length, file.LastWriteTimeUtc.Ticks));
        }
        foreach (var path in known) Add(path);
        while (queue.Count > 0)
        {
            var directory = new DirectoryInfo(queue.Dequeue());
            if (!folders.Add(directory.FullName)) continue;
            if (!directory.Exists || (directory.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidOperationException("无法完整检查此目录，请确认其真实位置：" + directory.FullName);
            foreach (var child in directory.EnumerateFileSystemInfos())
            {
                if ((child.Attributes & FileAttributes.Directory) != 0) queue.Enqueue(child.FullName);
                else Add(child.FullName);
            }
        }
        return files;
    }

    private IEnumerable<string> RenameSearchSuggestions(IEnumerable<string> targets)
    {
        var project = availableProjects?.FirstOrDefault(p => p.Id == currentProjectId);
        if (project != null && !string.IsNullOrWhiteSpace(project.Code))
        {
            var folder = WorkspaceLocalStateReader.ProjectDirectory(WorkspaceSettingsStore.GetWorkspaceRoot(), project.Code);
            if (Directory.Exists(folder) && IsPathWithinDirectory(currentTree.FullPath, folder)) yield return folder;
        }
        yield return Path.GetDirectoryName(currentTree.FullPath);
        foreach (var path in targets) yield return Path.GetDirectoryName(path);
    }

    private Dictionary<string, string> RenameLinks(string path, HashSet<string> targets, HashSet<string> names)
    {
        var pairs = ReadRenameDependencyPairs(path, false);
        var saved = PdmDependencyEntries(pairs, path).SelectMany(entry => entry.Value).Distinct(RenamePaths).ToArray();
        if (pairs == null && (RenamePaths.Equals(Path.GetExtension(path), ".SLDASM")
            || RenamePaths.Equals(Path.GetExtension(path), ".SLDDRW")))
            throw new InvalidOperationException("未能核实图档的引用清单，请检查文件或搜索范围：" + path);
        var links = saved.ToDictionary(p => p, p => p, RenamePaths);
        // Resolve only relocated references. A different existing file with the same name is never a match.
        var unresolved = saved.Where(p => names.Contains(Path.GetFileName(p)) && !targets.Contains(p) && !File.Exists(p)).ToArray();
        if (unresolved.Length != 0)
        {
            var aliases = BuildPdmDependencyAliases(pairs, ReadRenameDependencyPairs(path, true), path, targets);
            foreach (var source in unresolved)
            {
                if (!aliases.TryGetValue(source, out var target))
                    throw new InvalidOperationException("找不到同名引用的实际文件，请先核实：" + path + " → " + source);
                links[source] = target;
            }
        }
        return links;
    }

    private IModelDoc2[] RenameLoaded()
    {
        var loaded = application.GetDocuments() as Array;
        if (loaded == null && application.ActiveDoc != null)
            throw new InvalidOperationException("无法核实当前已加载图档，已暂停改名。");
        return loaded?.OfType<IModelDoc2>().ToArray() ?? Array.Empty<IModelDoc2>();
    }

    private static IEnumerable<string> LiveRenameChildren(IModelDoc2 owner)
    {
        if (owner is IAssemblyDoc assembly && assembly.GetComponents(true) is Array children)
            foreach (var component in children.OfType<IComponent2>())
            {
                var child = (component.GetModelDoc2() as IModelDoc2)?.GetPathName() ?? component.GetPathName();
                if (!string.IsNullOrWhiteSpace(child)) yield return child;
            }
        if (owner is IDrawingDoc drawing)
            foreach (var view in (drawing.GetViews() as Array ?? Array.Empty<object>()).OfType<Array>()
                .SelectMany(sheet => sheet.Cast<object>().Skip(1)).OfType<IView>())
            {
                var model = (view.ReferencedDocument as IModelDoc2)?.GetPathName() ?? view.GetReferencedModelName();
                if (!string.IsNullOrWhiteSpace(model)) yield return model;
            }
    }

    private void CheckRenameSession(Dictionary<string, Dictionary<string, string>> links, HashSet<string> targets)
    {
        foreach (var open in RenameLoaded())
        {
            var owner = open.GetPathName();
            links.TryGetValue(owner ?? "", out var saved);
            foreach (var child in LiveRenameChildren(open))
            {
                if (targets.Contains(child) && (saved == null || !saved.Values.Contains(child, RenamePaths)))
                    throw new InvalidOperationException("打开的图档有尚未保存或未核实的引用，请先处理：" + open.GetTitle());
                if (saved != null && saved.Values.Any(p => targets.Contains(p) && !PathsEqual(p, child)
                    && RenamePaths.Equals(Path.GetFileName(p), Path.GetFileName(child))))
                    throw new InvalidOperationException("保存引用和当前加载的同名文件路径不一致：" + open.GetTitle());
            }
        }
    }

    private static bool RenameDirty(IModelDoc2 doc) => doc.GetSaveFlag() || doc is IAssemblyDoc && doc.Extension.HasRenamedDocuments();

    private void EnsureRenameWritable(string path)
    {
        var node = FindCadNodeByPath(currentTree, path);
        if (!File.Exists(path) || IsReadOnlyPreviewPath(path) || node?.IsReadOnlyPreview == true || node?.IsExternalProvenance == true
            || node?.DrawingReviewLocked == true || node?.IsRenamePendingSave == true
            || RenamePaths.Equals(node?.LifecycleState, "InReview") || RenamePaths.Equals(node?.LifecycleState, "Obsolete")
            || node?.DocumentId.HasValue == true && !IsCheckedOutByCurrentUser(node)
            || (File.GetAttributes(path) & FileAttributes.ReadOnly) != 0)
            throw new InvalidOperationException("图档缺失、只读、已锁定或没有编辑权限，请先核实：" + path);
    }

    // The unattended acceptance runner supplies its isolated directories. It never
    // resolves ambiguous ownership or suppresses a multi-parent decision.
    private bool RunRenameAcceptance(CadTreeNode[] nodes, string[] newBaseNames, string[] explicitSearchRoots)
    {
        if (explicitSearchRoots == null || nodes.Length != newBaseNames.Length) throw new ArgumentException();
        return RunRelatedRenames(null, nodes.Select((node, i) => (node, newBaseNames[i])).ToArray(), null, explicitSearchRoots);
    }

    private IEnumerable<string> RenamePackFiles()
    {
        var pack = (application.ActiveDoc as IModelDoc2)?.Extension.GetPackAndGo() as IPackAndGo;
        if (pack == null) throw new InvalidOperationException("无法核实当前图档的原生打包清单。");
        pack.IncludeSuppressed = true;
        pack.IncludeDrawings = true;
        if (!pack.GetDocumentNames(out var data) || !(data is Array names) || names.Length == 0)
            throw new InvalidOperationException("无法核实压缩组件和配套工程图，请检查原生引用。");
        var paths = names.Cast<object>().Select(Convert.ToString).ToArray();
        var embedded = NativeArchiveManifest.VerifiedEmbeddedReferences(currentTree, paths);
        foreach (var path in paths)
        {
            if (embedded.Contains(path)) continue;
            if (string.IsNullOrWhiteSpace(path) || IsSolidWorksTemporaryVirtualComponentPath(path))
                throw new InvalidOperationException("原生打包清单含未核实的嵌入组件或空路径，请先核实。");
            if (File.Exists(path)) yield return path;
        }
    }

    private bool RunRelatedRenames(IWin32Window owner, IReadOnlyList<(CadTreeNode Node, string Name)> requests,
        Func<string, bool> includeDrawing, string[] suppliedRoots = null)
    {
        if (requests.Count == 0) return false;
        var active = (application.ActiveDoc as IModelDoc2)?.GetPathName();
        if (currentTree == null || !PathsEqual(currentTree.FullPath, active))
            throw new InvalidOperationException("请先激活当前设计树对应的图档。");
        var session = authenticatedSessionJson;
        var project = currentProjectId;
        var token = lifetime?.Token ?? CancellationToken.None;
        var targets = new HashSet<string>(requests.Select(r => Path.GetFullPath(r.Node.FullPath)), RenamePaths);
        var names = new HashSet<string>(targets.Select(Path.GetFileName), RenamePaths);
        var toolbox = SolidWorksToolboxPaths.BrowserDirectory(application);
        if (requests.Any(r => r.Node.Status == CadReferenceStatus.Virtual || r.Node.IsStoredImport || r.Node.IsInterconnectImport
            || !RenameFileKind(r.Node.FullPath) || SolidWorksToolboxPaths.IsBrowserPart(r.Node.FullPath, toolbox)
            || r.Node.Kind == CadDocumentKind.Part && SolidWorksToolboxPaths.HasNativeToolboxType(FindLoadedDocument(r.Node.FullPath))))
            throw new InvalidOperationException("嵌入组件、外部导入模型和 Toolbox 标准件不能直接改名。");
        var roots = suppliedRoots ?? DocumentRenameReviewDialog.ChooseSearchRoots(owner, RenameSearchSuggestions(targets));
        if (roots == null) return false;
        if (roots.Length == 0 || targets.Any(path => !roots.Any(root => IsPathWithinDirectory(path, root))))
            throw new InvalidOperationException("检查范围必须包括本次改名图档所在目录。");
        var elapsed = Stopwatch.StartNew();
        var known = EnumerateCadNodes(currentTree).Where(n => n.Status != CadReferenceStatus.Virtual)
            .Select(n => n.FullPath).Where(File.Exists).Concat(RenameLoaded().Select(d => d.GetPathName()).Where(File.Exists))
            .Concat(targets).Concat(RenamePackFiles()).Distinct(RenamePaths).ToList();
        var files = RenameFilesInScope(roots, known);
        var control = ReadRenameControlAsync(targets, files.Keys, token).GetAwaiter().GetResult();
        foreach (var parent in control.Parents.Values.SelectMany(paths => paths).Distinct(RenamePaths))
        {
            if (files.ContainsKey(parent)) continue;
            known.Add(parent);
            var file = new FileInfo(parent);
            files.Add(parent, (file.Length, file.LastWriteTimeUtc.Ticks));
        }
        var links = new Dictionary<string, Dictionary<string, string>>(RenamePaths);
        foreach (var path in files.Keys)
        {
            token.ThrowIfCancellationRequested();
            if (links.Count % 25 == 0)
                taskPaneControl?.SetWorkspaceOperationProgress("正在检查装配体和工程图引用", links.Count, files.Count);
            links.Add(path, RenameLinks(path, targets, names));
        }
        CheckRenameSession(links, targets);
        var reverse = links.SelectMany(ownerEntry => ownerEntry.Value.Values.Distinct(RenamePaths)
            .Where(targets.Contains).Select(child => new { child, ownerEntry.Key })).ToLookup(p => p.child, p => p.Key, RenamePaths);
        var items = new List<DocumentRenameReviewItem>();
        foreach (var request in requests)
        {
            var source = Path.GetFullPath(request.Node.FullPath);
            var ext = Path.GetExtension(source);
            var name = NormalizeRenamedDocumentName(request.Name, ext);
            var owners = reverse[source].ToArray();
            var item = new DocumentRenameReviewItem
            {
                SourcePath = source, TargetPath = Path.Combine(Path.GetDirectoryName(source), name + ext),
                PreferredParentPath = active,
                ParentPaths = owners.Where(p => RenamePaths.Equals(Path.GetExtension(p), ".SLDASM")).ToArray(),
                DrawingPaths = owners.Where(p => RenamePaths.Equals(Path.GetExtension(p), ".SLDDRW")).ToArray(),
                OtherReferencePaths = owners.Where(p => RenamePaths.Equals(Path.GetExtension(p), ".SLDPRT")).ToArray()
            };
            if (!PathsEqual(source, active) && item.ParentPaths.Length == 0)
                throw new InvalidOperationException("未找到所选实例的直接父装配，请先检查保存引用：" + source);
            if (control.Issues.TryGetValue(source, out var reason)) item.GlobalBlockReason = reason;
            if (control.Parents.TryGetValue(source, out var required) && required.Except(owners, RenamePaths).Any())
                item.GlobalBlockReason = "UPLM 使用位置和本机实际引用不一致，请补齐或核实关联图档。";
            var drawing = BuildLinkedDrawingRenamePlan(request.Node, name, includeDrawing: includeDrawing);
            if (drawing.HasValue && !PathsEqual(drawing.Value.OldDrawingPath, drawing.Value.NewDrawingPath)
                && item.DrawingPaths.Contains(drawing.Value.OldDrawingPath, RenamePaths))
            {
                item.RenameDrawingPath = drawing.Value.OldDrawingPath;
                item.RenameDrawingTargetPath = drawing.Value.NewDrawingPath;
            }
            if (item.OtherReferencePaths.Length != 0)
                item.CopyBlockReason = "含外部上下文引用，无法保证副本独立，请先核实设计关联。";
            items.Add(item);
        }
        LogOperation($"关联改名检查 图档={files.Count} 目标={targets.Count} 毫秒={elapsed.ElapsedMilliseconds}");
        if (suppliedRoots == null && !DocumentRenameReviewDialog.Confirm(owner, items)) return false;
        if (suppliedRoots != null && items.Any(i => i.ParentPaths.Length > 1))
            throw new InvalidOperationException("多父装配必须先选择改名方式。");
        var plan = DocumentRenamePlan.Create(items, links);
        elapsed.Restart();
        void Recheck()
        {
            token.ThrowIfCancellationRequested();
            if (project != currentProjectId || session != authenticatedSessionJson)
                throw new InvalidOperationException("登录会话或当前项目已变更，请重新预览。");
            var latest = RenameFilesInScope(roots, known);
            if (latest.Count != files.Count || files.Any(p => !latest.TryGetValue(p.Key, out var stamp) || p.Value != stamp))
                throw new InvalidOperationException("检查范围内的文件已经变化，请重新预览。");
            foreach (var path in plan.Writes) EnsureRenameWritable(path);
            var loadedNames = new HashSet<string>(RenameLoaded().Select(d => Path.GetFileName(d.GetPathName())), RenamePaths);
            foreach (var path in plan.Targets)
            {
                if (File.Exists(path) || Directory.Exists(path) || loadedNames.Contains(Path.GetFileName(path)))
                    throw new InvalidOperationException("目标名称已被占用：" + path);
                EnsureRenameCopyDestination(path);
            }
        }
        if (!PathsEqual((application.ActiveDoc as IModelDoc2)?.GetPathName(), active))
            throw new InvalidOperationException("当前图档已切换，请重新预览。");
        Recheck();
        CheckRenameSession(links, targets);
        VerifyRenameWriteAccessAsync(plan.Writes.Concat(plan.Copies.Keys), token).GetAwaiter().GetResult();
        ExecuteRelatedRenames(plan, links, active, Recheck);
        LogOperation($"关联改名完成 改名={plan.Moves.Count} 另存={plan.Copies.Count} 更新引用={plan.Replacements.Count} 毫秒={elapsed.ElapsedMilliseconds}");
        return true;
    }
}
