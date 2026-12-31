using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using SolidWorks.Interop.sldworks;

namespace Upton.Pdm.SolidWorks;

public sealed partial class PdmAddin
{
    // CloseDoc can unload hidden models, including ones without a standalone window.
    // Never clear a save flag or use SaveReferenced to make a document appear clean.
    private void GuardRenameWindows(IEnumerable<IModelDoc2> loaded, HashSet<string> closing,
        HashSet<string> written, bool willClose)
    {
        foreach (var doc in loaded)
        {
            var path = doc.GetPathName() ?? "";
            if (written.Contains(path) && doc.IsOpenedReadOnly())
                throw new InvalidOperationException("相关图档以只读方式打开，请先核实编辑权限：" + doc.GetTitle());
            if ((closing.Contains(path) || willClose && !doc.Visible) && RenameDirty(doc))
                throw new InvalidOperationException("以下图档有未保存的内容，请先自行处理再改名：" + doc.GetTitle());
        }
    }

    private void CloseRenameWindows(IEnumerable<string> paths, HashSet<string> closing, HashSet<string> writes)
    {
        foreach (var path in paths)
        {
            var loaded = RenameLoaded();
            var doc = loaded.FirstOrDefault(d => PathsEqual(d.GetPathName(), path));
            if (doc == null || !doc.Visible) continue;
            var title = doc.GetTitle();
            if (string.IsNullOrWhiteSpace(title) || loaded.Count(d => RenamePaths.Equals(d.GetTitle(), title)) != 1)
                throw new InvalidOperationException("图档窗口名称不唯一，无法安全关闭：" + path);
            GuardRenameWindows(loaded, closing, writes, true);
            application.CloseDoc(title);
        }
        var remaining = RenameLoaded().FirstOrDefault(d => writes.Contains(d.GetPathName() ?? ""));
        if (remaining != null) throw new InvalidOperationException("图档仍被占用，已停止改名：" + remaining.GetTitle());
    }

    private void RestoreRenameWindows(IEnumerable<PlmOpenWindow> windows, string active, Func<string,string> map)
    {
        foreach (var window in windows.Reverse())
        {
            var path = map(window.Path);
            var opened = OpenOrActivateDocumentOnSolidWorksThread(path, window.DocumentType, window.Configuration, window.ReadOnly);
            if (opened == null || !PathsEqual(opened.GetPathName(), path)
                || !string.IsNullOrWhiteSpace(window.Configuration) && !RenamePaths.Equals(
                    window.Configuration, opened.ConfigurationManager?.ActiveConfiguration?.Name))
                throw new InvalidOperationException("复开图档或配置核对未通过：" + path);
        }
        if (!PathsEqual((application.ActiveDoc as IModelDoc2)?.GetPathName(), map(active))
            && ActivateLoadedDocumentByPath(application, map(active), out _, out _) == null)
            throw new InvalidOperationException("未能恢复原活动图档：" + map(active));
    }

    private static string[] RenameInstanceEvidence(IModelDoc2 doc, DocumentRenamePlan plan, string source, bool before)
    {
        if (!(doc is IAssemblyDoc assembly) || !(assembly.GetComponents(true) is Array children)) return Array.Empty<string>();
        var affected = new HashSet<string>(plan.Moves.Keys.Concat(plan.Copies.Keys).Concat(plan.Targets), RenamePaths);
        return children.OfType<IComponent2>().Select(component =>
        {
            var path = (component.GetModelDoc2() as IModelDoc2)?.GetPathName() ?? component.GetPathName();
            if (string.IsNullOrWhiteSpace(path) || !affected.Contains(path)) return null;
            if (before)
            {
                if (plan.Replacements.TryGetValue(source, out var changes) && plan.Copies.TryGetValue(path, out var copy)
                    && changes.Values.Contains(copy, RenamePaths)) path = copy;
                else path = plan.FinalPath(path);
            }
            return path + "|" + component.ReferencedConfiguration;
        }).Where(key => key != null).OrderBy(key => key, RenamePaths).ToArray();
    }

    private void ExecuteRelatedRenames(DocumentRenamePlan plan, Dictionary<string, Dictionary<string, string>> links,
        string active, Action recheck)
    {
        var watch = Stopwatch.StartNew();
        var loaded = RenameLoaded();
        var closing = new HashSet<string>(plan.Writes, RenamePaths);
        var levels = closing.ToDictionary(path => path, _ => 0, RenamePaths);
        var users = loaded.Select(d => new { Path = d.GetPathName(), Children = LiveRenameChildren(d).ToArray() }).ToArray();
        // A grandparent may keep the direct owner loaded. Release it, but never rewrite it.
        for (var depth = 1; ; depth++)
        {
            var next = new HashSet<string>(RenamePaths);
            foreach (var owner in users)
            {
                if (closing.Contains(owner.Path ?? "")) continue;
                if (!owner.Children.Any(closing.Contains)
                    && (!links.TryGetValue(owner.Path ?? "", out var saved) || !saved.Values.Any(closing.Contains))) continue;
                if (string.IsNullOrWhiteSpace(owner.Path) || !File.Exists(owner.Path))
                    throw new InvalidOperationException("有尚未保存的上级图档，请先自行处理再改名。");
                next.Add(owner.Path);
            }
            if (next.Count == 0) break;
            foreach (var added in next) { closing.Add(added); levels.Add(added, depth); }
        }
        var windows = CapturePlmOpenWindows().Where(w => closing.Contains(w.Path))
            .OrderByDescending(w => levels[w.Path]).ThenByDescending(w => plan.Replacements.ContainsKey(w.Path)).ToArray();
        var guard = new HashSet<string>(closing.Concat(plan.Copies.Keys), RenamePaths);
        GuardRenameWindows(loaded, guard, plan.Writes, windows.Length > 0);
        var instances = loaded.Where(d => plan.Replacements.ContainsKey(d.GetPathName() ?? "") && d is IAssemblyDoc)
            .ToDictionary(d => d.GetPathName(), d => RenameInstanceEvidence(d, plan, d.GetPathName(), true), RenamePaths);
        var bindings = new Dictionary<string, PdmControlledFileMetadata>(RenamePaths);
        foreach (var old in plan.Moves.Keys)
            if (PdmDocumentIdentityStore.TryReadLocalMetadata(old, out var binding)) bindings.Add(old, binding);
        var files = new DocumentRenameFiles(plan, Path.Combine(documentRenameRecoveryDirectory, Guid.NewGuid().ToString("N")),
            path => ArchiveFileFingerprint.Read(path));
        var migrated = new HashSet<string>(RenamePaths);
        var edits = localEdits.Values.Where(e => !string.IsNullOrWhiteSpace(e.SourcePath) && plan.Moves.ContainsKey(e.SourcePath))
            .Select(entry => new { Entry = entry, Before = entry.SourcePath }).ToArray();
        var keep = false;
        var closingStarted = false;
        var openingStarted = false;
        Interlocked.Increment(ref draftSnapshotInProgress);
        try
        {
            files.Prepare();
            LogOperation($"关联改名备份 文件={plan.Writes.Count} 毫秒={watch.ElapsedMilliseconds}");
            watch.Restart();
            closingStarted = true;
            CloseRenameWindows(windows.Select(w => w.Path), guard, plan.Writes);
            recheck();
            files.Apply(VerifyIndependentRenameCopy,
                (owner, oldPath, newPath) =>
                {
                    if (!application.ReplaceReferencedDocument(owner, oldPath, newPath))
                        throw new InvalidOperationException("SOLIDWORKS 未能写入新引用：" + Path.GetFileName(oldPath));
                },
                (source, current) => plan.VerifyReferences(source, links[source].Keys, ReadRenameReferences(current, false)));
            foreach (var move in plan.Moves)
            {
                if (PdmDocumentIdentityStore.TryReadLocalMetadata(move.Value, out _)
                    || currentProjectId.HasValue && PdmDocumentIdentityStore.TryReadArchiveMetadata(move.Value, currentProjectId.Value, out _))
                    throw new InvalidOperationException("目标名称已有历史绑定，请使用新的图档名称：" + move.Value);
                if (!bindings.TryGetValue(move.Key, out var prior)) continue;
                migrated.Add(move.Key);
                PdmDocumentIdentityStore.RestoreLocalMetadata(move.Value, prior);
                if (!PdmDocumentIdentityStore.TryReadLocalMetadata(move.Value, out var actual)
                    || actual.DocumentId != prior.DocumentId || actual.ProjectId != prior.ProjectId || actual.VersionId != prior.VersionId)
                    throw new InvalidOperationException("改名后的受控图档身份核对失败：" + move.Value);
            }
            LogOperation($"关联改名更新及读回 毫秒={watch.ElapsedMilliseconds}");
            watch.Restart();
            openingStarted = true;
            RestoreRenameWindows(windows, active, plan.FinalPath);
            foreach (var pair in instances)
            {
                var current = FindLoadedDocument(plan.FinalPath(pair.Key));
                if (current == null || !pair.Value.SequenceEqual(RenameInstanceEvidence(current, plan, pair.Key, false), RenamePaths))
                    throw new InvalidOperationException("复开后装配实例或引用配置不一致：" + pair.Key);
            }
            foreach (var edit in edits)
            {
                edit.Entry.SourcePath = plan.FinalPath(edit.Before);
                editJournal?.Save(edit.Entry);
            }
            foreach (var path in migrated) PdmDocumentIdentityStore.RestoreLocalMetadata(path, null);
            LogOperation($"关联改名复开核实 窗口={windows.Length} 毫秒={watch.ElapsedMilliseconds}");
        }
        catch (Exception error)
        {
            keep = files.Changed;
            LogDiagnostic("关联改名中止", error);
            try
            {
                if (files.Changed)
                {
                    if (openingStarted)
                    {
                        var liveWrites = new HashSet<string>(plan.Writes.Select(plan.FinalPath).Concat(plan.Copies.Values), RenamePaths);
                        CloseRenameWindows(windows.Select(w => plan.FinalPath(w.Path)),
                            new HashSet<string>(closing.Select(plan.FinalPath), RenamePaths), liveWrites);
                    }
                    files.Restore();
                    foreach (var path in migrated)
                    {
                        PdmDocumentIdentityStore.RestoreLocalMetadata(path, bindings[path]);
                        PdmDocumentIdentityStore.RestoreLocalMetadata(plan.FinalPath(path), null);
                    }
                    foreach (var edit in edits) { edit.Entry.SourcePath = edit.Before; editJournal?.Save(edit.Entry); }
                }
                if (closingStarted) RestoreRenameWindows(windows, active, path => path);
            }
            catch (Exception restore)
            {
                keep = true;
                throw new InvalidOperationException("未能完整恢复图档或窗口，请勿继续改名。恢复副本已保留在 " + files.Recovery,
                    new AggregateException(error, restore));
            }
            if (keep)
                throw new InvalidOperationException(RenamePreparationError(error) + " 已还原原文件及引用。恢复资料保留在 " + files.Recovery, error);
            throw;
        }
        finally
        {
            Interlocked.Decrement(ref draftSnapshotInProgress);
            try { files.Cleanup(keep); }
            catch (Exception cleanup) { LogDiagnostic("清理本次改名暂存文件", cleanup); }
        }

        // Refresh only after a successful disk and native read-back. Copies are new,
        // unregistered documents and must not inherit identity through component events.
        pendingAssemblyItemRenames.Clear();
        foreach (var node in EnumerateCadNodes(currentTree))
        {
            if (string.IsNullOrWhiteSpace(node.FullPath) || !plan.Writes.Contains(node.FullPath)) continue;
            if (plan.Moves.TryGetValue(node.FullPath, out var path))
            {
                node.FullPath = node.SourceReferencePath = path;
                node.FileName = Path.GetFileName(path);
                node.DrawingNumber = Path.GetFileNameWithoutExtension(path);
                node.DisplayName = node.DrawingNumber + (node.Kind == CadDocumentKind.Drawing ? " 工程图" : "");
            }
            node.Status = CadReferenceStatus.Normal;
            node.IsModifiedInSolidWorks = node.IsRenamePendingSave = false;
            node.CurrentRevision = "本地修改";
            node.WorkState = CadWorkState.PendingCheckIn;
        }
        foreach (var path in plan.Writes.Concat(plan.Targets))
        {
            InvalidateTreeCacheForPath(path);
            foreach (var key in controlledOpenManifests.Keys.Where(dir => IsPathWithinDirectory(path, dir)).ToArray())
                controlledOpenManifests.Remove(key);
        }
        if (currentProjectId.HasValue)
            foreach (var path in plan.Targets) RememberExplicitProjectPath(path, currentProjectId.Value);
        currentDocumentIdentity = plan.FinalPath(active);
        taskPaneControl?.SetTree(currentTree);
    }
}
