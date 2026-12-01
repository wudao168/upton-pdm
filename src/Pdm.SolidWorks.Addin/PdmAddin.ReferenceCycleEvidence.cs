using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SolidWorks.Interop.sldworks;

namespace Upton.Pdm.SolidWorks;

public sealed partial class PdmAddin
{
    private int ownedReferenceResolutionDepth;

    private static void ClassifyReferenceLinks(CadTreeNode owner, NativeDesignDependencies.CheckInReferences evidence)
    {
        foreach (var link in owner.Children.Where(node => node.Role == CadReferenceRole.ExternalFileDependency))
        {
            var context = link.Kind == CadDocumentKind.Assembly
                && (evidence.Contexts.Contains(link.SourceReferencePath) || evidence.Contexts.Contains(link.FullPath));
            var document = evidence.Sources.Any(path => !evidence.UnverifiedSources.Contains(path)
                && (string.Equals(path, link.SourceReferencePath, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(path, link.FullPath, StringComparison.OrdinalIgnoreCase)));
            if (context && (link.Children.Count != 0 || link.ReferencedModels.Count != 0))
                throw new InvalidOperationException("上下文记录混入装配结构，需要重新读取引用：" + owner.FileName + " → " + link.FileName);
            link.IsContextReference = context;
            link.ReferenceTypeVerified = context || document;
            if (link.ReferenceTypeVerified) link.ReferenceTypeUnverified = false;
        }
    }

    private async Task<IModelDoc2> WaitForArchiveReferenceHostAsync(IModelDoc2 expectedHost, string expectedPath,
        string fileName, CancellationToken token)
    {
        var elapsed = Stopwatch.StartNew();
        var sampledIdle = nativeIdleSequence;
        (int Epoch, int Command, int Recorded, int Stamp, int Count, IModelDoc2 Host)? previous = null;
        var waiting = false;
        var commandId = 0;
        while (elapsed.Elapsed < ArchiveCopyLoadSettleLimit)
        {
            token.ThrowIfCancellationRequested();
            if (disconnecting || application == null) throw new InvalidOperationException("SolidWorks 会话已关闭，存档未继续。");
            var epoch = nativeLoadEpoch;
            var commandSequence = nativeCommandSequence;
            var recordedCommand = nativeUiCommandId;
            var busy = ArchiveNativeBusyReason(out commandId);
            if (busy == null && application.StartupProcessCompleted && !application.CommandInProgress)
            {
                var active = application.ActiveDoc as IModelDoc2;
                if (active == null || expectedHost != null && !ReferenceEquals(active, expectedHost)
                    || !string.IsNullOrWhiteSpace(expectedPath) && !PathsEqual(active.GetPathName(), expectedPath))
                    throw new InvalidOperationException("候选引用核对期间存档宿主已切换或关闭，原图档已保留：" + fileName);
                var unblocked = active.GetBlockingState() == 0;
                if (!waiting && recordedCommand == 0 && unblocked
                    && nativeLoadEpoch == epoch && nativeCommandSequence == commandSequence && nativeUiCommandId == 0)
                    return active;
                if (!unblocked) previous = null;
                if (unblocked && nativeIdleSequence != sampledIdle)
                {
                    sampledIdle = nativeIdleSequence;
                    var stamp = active.GetUpdateStamp();
                    var count = application.GetDocumentCount();
                    if (active.GetBlockingState() == 0 && ArchiveNativeBusyReason(out commandId) == null
                        && !application.CommandInProgress && ReferenceEquals(application.ActiveDoc, active)
                        && epoch == nativeLoadEpoch && commandSequence == nativeCommandSequence && recordedCommand == nativeUiCommandId)
                    {
                        if (previous.HasValue && previous.Value.Epoch == epoch && previous.Value.Command == commandSequence
                            && previous.Value.Recorded == recordedCommand && previous.Value.Stamp == stamp
                            && previous.Value.Count == count && ReferenceEquals(previous.Value.Host, active))
                        {
                            if (recordedCommand != 0) nativeUiCommandId = 0;
                            LogOperation("候选引用恢复核对，已确认两次原生空闲；原记录命令=" + recordedCommand
                                + "；实时命令=" + commandId + "；耗时毫秒=" + elapsed.ElapsedMilliseconds);
                            return active;
                        }
                        previous = (epoch, commandSequence, recordedCommand, stamp, count, active);
                    }
                    else previous = null;
                }
            }
            else previous = null;
            if (!waiting)
            {
                waiting = true;
                ArchiveSession.Current?.SetStage("正在等待 SolidWorks 命令或加载结束，随后继续核对：" + fileName);
                LogOperation("候选引用暂缓核对：" + fileName + "；实时命令=" + commandId
                    + "；记录命令=" + recordedCommand + "；文件加载=" + nativeFileOpenInProgress
                    + "；等待原因=" + (busy ?? "需要连续空闲确认"));
            }
            await Task.Delay(50, token);
        }
        LogOperation("候选引用等待超时：" + fileName + "；实时命令=" + commandId
            + "；记录命令=" + nativeUiCommandId + "；文件加载=" + nativeFileOpenInProgress);
        throw new InvalidOperationException("等待 SolidWorks 命令或图档加载稳定超时。文件和修改已保留，尚未上传：" + fileName);
    }

    private async Task<IModelDoc2> ResolveReferenceComponentAsync(IComponent2 component, CadTreeNode owner,
        IModelDoc2 host, string hostPath, CancellationToken token)
    {
        do
        {
            await WaitForArchiveReferenceHostAsync(host, hostPath, owner.FileName, token);
            if (!PathsEqual(component.GetPathName(), owner.FullPath))
                throw new InvalidOperationException("候选组件路径在等待期间发生变化，尚未上传：" + owner.FileName);
            if (component.GetSuppression() != 1) return component.GetModelDoc2() as IModelDoc2;
        } while (ArchiveNativeBusyReason(out _) != null || nativeUiCommandId != 0);
        var startEpoch = nativeLoadEpoch;
        var sequence = nativeCommandSequence;
        Interlocked.Increment(ref ownedReferenceResolutionDepth);
        Interlocked.Increment(ref refreshSuppressionDepth);
        try
        {
            ArchiveSession.Current?.SetStage("正在按需解析候选引用：" + owner.FileName);
            int result;
            nativeOpenCallDepth++;
            try { result = component.SetSuppression2(3); }
            finally { nativeOpenCallDepth--; }
            if (sequence != nativeCommandSequence)
                throw new InvalidOperationException("候选引用解析期间发生了另一项原生命令，尚未上传：" + owner.FileName);
            if (nativeFileOpenInProgress != 0)
            {
                var paths = pendingNativeOpenPaths.ToArray();
                if (nativeLoadEpoch == startEpoch || !paths.Any(path => PathsEqual(path, owner.FullPath)))
                    throw new InvalidOperationException("候选引用解析期间出现无法归属于本轮的文件加载，尚未上传：" + owner.FileName);
                await WaitForOwnedComponentLoadAsync(host, hostPath, nativeLoadEpoch, sequence, nativeFileOpenCommandId,
                    paths, nativeIdleSequence, "正在核对本轮候选引用加载", token);
            }
            await WaitForArchiveReferenceHostAsync(host, hostPath, owner.FileName, token);
            if (sequence != nativeCommandSequence)
                throw new InvalidOperationException("等待候选引用期间发生了另一项原生命令，尚未上传：" + owner.FileName);
            var epoch = nativeLoadEpoch;
            var model = component.GetModelDoc2() as IModelDoc2;
            if (model == null || !PathsEqual(model.GetPathName(), owner.FullPath))
                throw new InvalidOperationException("候选引用解析未取得匹配模型，未继续存档：" + owner.FileName + "；状态=" + result);
            if (ArchiveNativeBusyReason(out _) != null || epoch != nativeLoadEpoch
                || sequence != nativeCommandSequence || model.GetBlockingState() != 0)
                throw new InvalidOperationException("候选引用解析后仍有原生命令或新加载，已保留现场：" + owner.FileName);
            LogOperation("候选引用解析完成并核对加载状态：" + owner.FullPath + "；epoch=" + epoch);
            return model;
        }
        finally
        {
            Interlocked.Decrement(ref refreshSuppressionDepth);
            Interlocked.Decrement(ref ownedReferenceResolutionDepth);
        }
    }

    private static IComponent2 FindAssemblyComponent(IAssemblyDoc assembly, string name, IDictionary<string, IComponent2> components = null)
    {
        if (assembly == null || string.IsNullOrWhiteSpace(name)) return null;
        IComponent2 current = null;
        var prefix = string.Empty;
        foreach (var segment in name.Split('/'))
        {
            var first = current == null;
            prefix = first ? segment : prefix + "/" + segment;
            if (components != null && components.TryGetValue(prefix, out var cached))
            {
                current = cached;
                continue;
            }
            current = first ? assembly.GetComponentByName(segment) as IComponent2
                : (current.GetChildren() as Array)?.OfType<IComponent2>().FirstOrDefault(child =>
                    string.Equals(child.Name2.Split('/').Last(), segment, StringComparison.OrdinalIgnoreCase));
            if (current == null) return null;
            if (components != null) components[prefix] = current;
        }
        return current;
    }

    private async Task CompleteCycleEvidenceAsync(IReadOnlyList<BatchOperationItem> items, CancellationToken token)
    {
        var groups = ArchiveReferenceCycles.Analyze(items);
        if (groups.Count == 0) return;
        var owners = groups.SelectMany(group => group.Edges).Where(edge => !edge.Verified)
            .Select(edge => edge.Owner).Distinct()
            .GroupBy(node => node.FullPath + "|" + node.Configuration, StringComparer.OrdinalIgnoreCase).ToArray();
        var session = ArchiveSession.Current;
        session?.SetStep(session.DisplayStep, "正在补充核对引用归属…", owners.Length);
        var checkedOwners = 0;
        PluginDiagnosticLog.Record("候选引用完整核对", "含环分组=" + groups.Count + "；待核对来源实例=" + owners.Length);
        var rootPath = session?.ArchiveRootPath ?? currentTree?.FullPath;
        IModelDoc2 host = null;
        var components = new Dictionary<string, IComponent2>(StringComparer.OrdinalIgnoreCase);
        foreach (var instances in owners)
        {
            var owner = instances.First();
            session?.ReportFile(checkedOwners++, owners.Length, owner.FileName, "正在核对候选引用归属…");
            token.ThrowIfCancellationRequested();
            host = await WaitForArchiveReferenceHostAsync(host, rootPath, owner.FileName, token);
            var model = application.GetOpenDocumentByName(owner.FullPath) as IModelDoc2;
            if (model == null)
            {
                var component = FindAssemblyComponent(host as IAssemblyDoc, owner.ComponentSelectionName, components);
                if (component != null && PathsEqual(component.GetPathName(), owner.FullPath))
                    model = await ResolveReferenceComponentAsync(component, owner, host, host.GetPathName(), token);
            }
            if (model != null && PathsEqual(model.GetPathName(), owner.FullPath))
            {
                if (!string.IsNullOrWhiteSpace(owner.Configuration)
                    && !string.Equals(model.ConfigurationManager?.ActiveConfiguration?.Name, owner.Configuration, StringComparison.OrdinalIgnoreCase))
                {
                    PluginDiagnosticLog.Record("引用配置待核对", owner.FullPath + "；目标配置=" + owner.Configuration);
                    continue;
                }
                var evidence = NativeDesignDependencies.ReadCheckIn(model);
                foreach (var instance in instances) ClassifyReferenceLinks(instance, evidence);
            }
            await Task.Yield();
        }
        ArchiveReferenceCycles.Validate(items);
        session?.ReportFile(owners.Length, owners.Length, null, "候选引用归属已核对");
    }
}
