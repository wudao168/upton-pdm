using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using SolidWorks.Interop.sldworks;

namespace Upton.Pdm.SolidWorks.Drawing;

internal sealed partial class DrawingNativeDocuments
{
    // 文档所有权和出图依赖是两个独立问题。仅按当前 STA 中的原生对象跟踪所有权。
    private readonly Dictionary<IModelDoc2,string> readOnlyInputs = new();
    private readonly Dictionary<IModelDoc2,(string Path,string Title,string Configuration)> edits = new();
    private IModelDoc2 sourceModel;
    private string sourceConfiguration;
    private DrawingAssemblyPlan sourceAssembly;
    private CancellationToken inputStop;

    private DrawingSessionException UnsafeSession(string message)
    {
        CloseFailed=true;
        SourceBatch?.PreserveWindows();
        return new DrawingSessionException(message);
    }

    private void RememberEdits(IEnumerable<IModelDoc2> models)
    {
        foreach(var model in models)
        {
            if(opened.Contains(model) || edits.ContainsKey(model) || !model.GetSaveFlag()) continue;
            var config=model is IDrawingDoc ? null : model.ConfigurationManager?.ActiveConfiguration?.Name;
            edits.Add(model,(model.GetPathName(),model.GetTitle(),config));
        }
    }

    // 在有风险的操作之前重新清点，完成后检查原对象仍在、未被替换且待保存标记仍在。
    private void VerifyPreserved(IModelDoc2[] current,bool refreshEdits=true)
    {
        try
        {
            var loaded=new HashSet<IModelDoc2>(current);
            if(original.Any(item=>!loaded.Contains(item.Model)))
                throw UnsafeSession("原有图档的加载状态已变化，已停止本批并保留现场。");
            foreach(var pair in edits)
            {
                var model=pair.Key;
                var saved=pair.Value;
                if(!loaded.Contains(model) || !model.GetSaveFlag() ||
                    !string.Equals(model.GetPathName(),saved.Path,StringComparison.OrdinalIgnoreCase) ||
                    (saved.Configuration!=null && !string.Equals(model.ConfigurationManager?.ActiveConfiguration?.Name,
                        saved.Configuration,StringComparison.OrdinalIgnoreCase)))
                    throw UnsafeSession("待保存图档「"+saved.Title+"」的状态已变化，已停止本批，请核对原窗口。");
            }
            if(refreshEdits) RememberEdits(current);
        }
        catch(Exception e) when(e is COMException or InvalidComObjectException)
        {
            PluginDiagnosticLog.Record("工程图会话保护",e.ToString());
            throw UnsafeSession("无法核对原有图档的保存状态，已停止本批并保留现场。");
        }
    }

    internal void CheckInputEdits(IModelDoc2 source,string configuration,DrawingAssemblyPlan assembly,CancellationToken stop)
    {
        sourceModel=source;
        sourceConfiguration=configuration;
        sourceAssembly=assembly;
        inputStop=stop;
        VerifyInputEdits();
    }

    internal void VerifyInputEdits()
    {
        if(sourceModel==null) return;
        var current=Loaded();
        VerifyPreserved(current);
        // 初次读取、保存前和提交前分别核实。重建后不能沿用上一轮的“无关”结论。
        var pending=edits.Where(pair=>pair.Key is not IDrawingDoc).ToArray();
        if(pending.Length==0) return;
        if(!current.Contains(sourceModel))
            throw new DrawingToolException("当前源模型已卸载，无法核对其待保存引用，本件未提交。");

        var clock=System.Diagnostics.Stopwatch.StartNew();
        try
        {
            var paths=InputPaths(sourceModel,sourceAssembly,current,inputStop);
            foreach(var entry in pending)
            {
                if(ReferenceEquals(entry.Key,sourceModel) ||
                    (!string.IsNullOrWhiteSpace(entry.Value.Path) && paths.Contains(Path.GetFullPath(entry.Value.Path))))
                    throw new DrawingToolException("本件使用的图档「"+entry.Value.Title+"」有未保存修改，请确认并保存后重试本件。");
            }
            PluginDiagnosticLog.Record("工程图依赖保护",sourceModel.GetTitle()+" ["+sourceConfiguration+"] · 核对 "+
                paths.Count+" 个模型路径 · 其他待保存图档 "+pending.Length+" 个 · "+clock.ElapsedMilliseconds+" 毫秒");
        }
        catch(Exception e) when(e is COMException com && !DrawingAnnotationRules.IsDraftDisconnect(com.HResult) ||
            e is IOException or ArgumentException or NotSupportedException or UnauthorizedAccessException)
        {
            PluginDiagnosticLog.Record("工程图依赖保护",e.ToString());
            throw new DrawingToolException("无法完整核对当前模型的外部引用，请检查引用路径后重试本件。");
        }
    }

    // 只沿本件向下读取。不得由装配体反查兄弟零件，也不得因同名或同一目录推定存在引用。
    private HashSet<string> InputPaths(IModelDoc2 source,DrawingAssemblyPlan assembly,
        IModelDoc2[] current,CancellationToken stop)
    {
        var paths=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var queue=new Queue<string>();
        var loaded=current.Select(item=>(Doc:item,Path:item.GetPathName()))
            .Where(item=>!string.IsNullOrWhiteSpace(item.Path) && Path.IsPathRooted(item.Path))
            .ToLookup(item=>Path.GetFullPath(item.Path),item=>item.Doc,StringComparer.OrdinalIgnoreCase);

        void Include(string path,string owner)
        {
            if(string.IsNullOrWhiteSpace(path) || !DrawingToolProtocol.IsSource(path)) return;
            var full=Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Combine(Path.GetDirectoryName(owner),path));
            if(paths.Add(full)) queue.Enqueue(full);
        }

        var root=source.GetPathName();
        Include(root,root);
        if(assembly!=null)
            foreach(var component in assembly.ActiveComponentPaths) Include(component,root);

        while(queue.Count!=0)
        {
            stop.ThrowIfCancellationRequested();
            var file=queue.Dequeue();
            var document=loaded[file].FirstOrDefault();
            if(document!=null)
            {
                // 装配体的实例已按选定配置逐级清点。设计引用另取实时状态，排除锁定、断开的链接。
                foreach(var link in NativeDesignDependencies.Read(document)) Include(link,file);
                continue;
            }
            // 对尚未加载的引用只读取磁盘依赖，不解压组件，不打开或切换其他图档。
            if(!File.Exists(file)) continue;
            var values=application.GetDocumentDependencies2(file,false,false,false) as Array;
            if(values==null) continue;
            if(values.Length%2!=0) throw new InvalidDataException("模型引用清单不完整。");
            for(int i=1;i<values.Length;i+=2)
                foreach(var part in (Convert.ToString(values.GetValue(i))??"").Split('|')) Include(part,file);
        }
        return paths;
    }
}
