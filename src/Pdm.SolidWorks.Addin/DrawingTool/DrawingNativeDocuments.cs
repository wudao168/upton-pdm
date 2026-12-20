using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace Upton.Pdm.SolidWorks.Drawing;

internal sealed class DrawingNativeDocuments : IDisposable
{
    private readonly ISldWorks application;
    private readonly IModelDoc2 active;
    private readonly string workingDirectory;
    private readonly (IModelDoc2 Model, string Path, string Title)[] original;
    private readonly List<IModelDoc2> opened = new List<IModelDoc2>();
    private bool restored;
    internal BatchSources SourceBatch { get; set; }
    internal bool CloseFailed { get; private set; }

    internal DrawingNativeDocuments(ISldWorks application)
    {
        this.application = application;
        active = application.ActiveDoc as IModelDoc2;
        workingDirectory = application.GetCurrentWorkingDirectory();
        original = Loaded().Select(model => (model, model.GetPathName(), model.GetTitle())).ToArray();
    }

    private IModelDoc2 draftPart;
    private IModelDoc2 ownedDraftSource;
    private string draftPath;
    internal Action BeforeDraftPartRelease { private get; set; }

    internal IModelDoc2 OpenDraftPart(string path, string configuration, DrawingIndependentSession session)
    {
        var assembly=DrawingToolProtocol.IsAssembly(path);
        if(assembly && session!=null) throw new DrawingToolException("装配图仅在当前 SOLIDWORKS 会话生成，请从插件直接出图。");
        if(session==null)
        {
            var type=assembly?swDocumentTypes_e.swDocASSEMBLY:swDocumentTypes_e.swDocPART;
            var model=OpenCore(path,type,configuration,SourceBatch!=null);
            if(opened.Contains(model)) ownedDraftSource=model;
            return model;
        }
        if (!ReferenceEquals(session.Application, application) || original.Length != 0 || active != null || opened.Count != 0)
            throw new DrawingSessionException("独立出图窗口已变化，请核对窗口中的图档后重试。");
        // 独立进程没有原活动文档。保留只读零件窗口，避免在唯一活动草稿上调用 QuitDoc。
        draftPart = OpenCore(path, swDocumentTypes_e.swDocPART, configuration, true);
        draftPath = path;
        return draftPart;
    }

    internal IModelDoc2 Open(string path, swDocumentTypes_e type, string configuration) =>
        OpenCore(path, type, configuration, false);

    private IModelDoc2 OpenCore(string path, swDocumentTypes_e type, string configuration, bool visible)
    {
        if (!File.Exists(path)) throw new DrawingToolException("本地文件不存在或当前不可读取。");
        var loaded = original.FirstOrDefault(item => DrawingEngine.SamePath(item.Path, path)).Model;
        if (loaded != null) return loaded;
        var name = Path.GetFileName(path);
        if (original.Any(item => MatchesWindowName(item.Model, item.Path, item.Title, name, (int)type)))
            throw new DrawingToolException("当前会话已打开另一目录下的同名同类型图档「" + name
                + "」。请保存并关闭该窗口后重试。");

        RequireSafeCleanup();
        application.SetCurrentWorkingDirectory(Path.GetDirectoryName(path));
        var previousVisibility = application.GetDocumentVisible((int)type);
        try
        {
            application.DocumentVisible(visible, (int)type);
            var errors = 0;
            var warnings = 0;
            var document = application.OpenDoc6(path, (int)type,
                (int)(swOpenDocOptions_e.swOpenDocOptions_Silent | swOpenDocOptions_e.swOpenDocOptions_ReadOnly),
                configuration ?? string.Empty, ref errors, ref warnings) as IModelDoc2;
            if (document == null || !DrawingEngine.SamePath(document.GetPathName(), path))
                throw new DrawingToolException("无法只读打开指定文件，请检查实际路径及引用。");
            TrackCreated(document);
            if (!document.IsOpenedReadOnly()) throw new DrawingToolException("文件未能以只读方式打开，已停止本件。");
            return document;
        }
        finally { application.DocumentVisible(previousVisibility, (int)type); }
    }

    internal bool WasOpen(IModelDoc2 document) => original.Any(item => ReferenceEquals(item.Model, document));

    private string protectedTitle;
    private bool protectedChecked;

    internal bool HasProtectedHiddenDocuments => ProtectedHiddenDocumentTitle() != null;

    private string ProtectedHiddenDocumentTitle()
    {
        if (!protectedChecked)
        {
            protectedTitle = original.FirstOrDefault(item => !item.Model.Visible && item.Model.GetSaveFlag()).Title;
            protectedChecked = true;
        }
        return protectedTitle;
    }

    internal void RequireSafeCleanup()
    {
        var name = ProtectedHiddenDocumentTitle();
        if (name != null)
            throw new DrawingSessionException("当前会话另有需要保护的隐藏图档「" + name + "」。请结束当前编辑后重试。");
    }

    internal string OpenConfiguration(string path) =>
        original.FirstOrDefault(item=>DrawingEngine.SamePath(item.Path,path)).Model?.ConfigurationManager?.ActiveConfiguration?.Name;

    // Q38 即使打开的工程图已被移走，仍为原窗口保留它的路径和标题。
    internal bool DrawingNameInUse(string path)
    {
        var name=Path.GetFileNameWithoutExtension(path);
        return original.Any(item=>DrawingEngine.SamePath(item.Path,path) ||
            (string.IsNullOrEmpty(item.Path) || DrawingToolProtocol.IsDrawing(item.Path)) &&
            string.Equals(Path.GetFileNameWithoutExtension(item.Title),name,StringComparison.OrdinalIgnoreCase));
    }

    internal void RequireSavedSource(string path)
    {
        var source = original.FirstOrDefault(item => DrawingEngine.SamePath(item.Path, path)).Model;
        if (source?.GetSaveFlag() == true)
            throw new DrawingToolException("本次出图的源模型「" + Path.GetFileName(path) + "」有未保存修改。请保存该模型后重试。");
    }

    internal void TrackCreated(IModelDoc2 document)
    {
        if (document == null) return;
        if (WasOpen(document)) throw new DrawingSessionException("无法确认本次新建图档的归属，原有窗口已保留。");
        opened.Add(document);
    }

    private void CheckDraftPair(IModelDoc2[] current, IModelDoc2 drawing, bool afterSwitch)
    {
        var pair = current.Length == 2 && current.Any(m => ReferenceEquals(m, draftPart)) &&
            current.Any(m => ReferenceEquals(m, drawing)) && opened.Contains(draftPart);
        var selected = application.ActiveDoc;
        if (!pair || !DrawingAnnotationRules.CanReturnToDraftPart(pair,
            DrawingEngine.SamePath(draftPart.GetPathName(), draftPath), draftPart.IsOpenedReadOnly(),
            draftPart.Visible, ReferenceEquals(selected, draftPart) || (!afterSwitch && ReferenceEquals(selected, drawing))))
            throw new DrawingSessionException("独立出图窗口或只读零件已变化，已保留临时图档，请核对后重试。");
    }

    internal IModelDoc2 ReopenSavedDraft(IModelDoc2 document,string path)
    {
        if(document is not IDrawingDoc || !opened.Contains(document) || WasOpen(document) ||
            !DrawingEngine.SamePath(document.GetPathName(),path) || document.GetSaveFlag())
            throw new DrawingToolException("无法核实已保存的临时图纸，已保留草稿。");
        document.SetPickMode();
        document.ClearSelection2(true);
        try
        {
            // 使用原生重载保留已加载的模型引用，避免独立关闭和再打开重建临时引用图。
            var options=swCloseReopenOption_e.swCloseReopenOption_ReadOnly |
                swCloseReopenOption_e.swCloseReopenOption_MatchSheet;
            var error=application.CloseAndReopen2(document,(int)options,out var result);
            var reopened=result as IModelDoc2;
            var current=Loaded();
            var currentDocuments=new HashSet<IModelDoc2>(current);
            var missing=original.Where(item=>!currentDocuments.Contains(item.Model)).Select(item=>item.Title).ToArray();
            if(error!=0 || reopened is not IDrawingDoc || WasOpen(reopened) ||
                !currentDocuments.Contains(reopened) || missing.Length>0 ||
                !DrawingEngine.SamePath(reopened.GetPathName(),path) || !reopened.IsOpenedReadOnly())
            {
                PluginDiagnosticLog.Record("工程图原生复开",Path.GetFileName(path)+" · 返回码 "+error+
                    " · 未找到原窗口 "+string.Join("、",missing));
                throw new DrawingSessionException("临时图纸原生复开后无法确认只读窗口或引用，本次草稿已保留。");
            }
            opened.Remove(document);
            TrackCreated(reopened);
            return reopened;
        }
        catch
        {
            // 原生复开失败后活动文档可能已替换，不重复关闭或清理磁盘暂存。
            CloseFailed=true;
            throw;
        }
    }

    internal void Close(IModelDoc2 document)
    {
        if (!opened.Any(model => ReferenceEquals(model, document)) || CloseFailed) return;
        string path = null;
        var phase = "核实临时图档";
        try
        {
            CloseTracked(document, ref phase, ref path);
        }
        catch (Exception error)
        {
            // 恢复窗口、关闭或核验任何一步失败后，Dispose 都不能重试或删除暂存图。
            CloseFailed = true;
            PluginDiagnosticLog.Record("工程图关闭", phase + " · " + path + " · " + error);
            if (error is DrawingSessionException) throw;
            throw new DrawingSessionException(phase + "失败，已停止本批，请先检查当前窗口和临时文件。");
        }
    }

    private void CloseTracked(IModelDoc2 document, ref string phase, ref string path)
    {
        if (draftPart != null && !ReferenceEquals(document, draftPart))
        {
            phase = "释放已用完的工程图引用";
            var release = System.Diagnostics.Stopwatch.StartNew();
            ArchiveNativeCopyWorkspace.DrainUnusedNativeObjects();
            PluginDiagnosticLog.Record("C35 关闭前释放", release.ElapsedMilliseconds + " 毫秒");
        }
        if (ReferenceEquals(document, draftPart))
        {
            phase = "恢复独立会话命令状态";
            BeforeDraftPartRelease?.Invoke();
        }
        var current = Loaded();
        if (current.Any(model => ReferenceEquals(model, document)))
        {
            path = document.GetPathName();
            var name = GetNativeWindowName(path, document.GetTitle());
            var type = document.GetType();
            if (string.IsNullOrWhiteSpace(name) || current.Any(model => !ReferenceEquals(model, document)
                && MatchesWindowName(model, model.GetPathName(), model.GetTitle(), name, type)))
                throw new DrawingSessionException("临时图档无法安全关闭，已保留当前所有窗口。");
            var drawing = type == (int)swDocumentTypes_e.swDocDRAWING;
            if (drawing && ReferenceEquals(application.ActiveDoc,document))
            {
                document.SetPickMode();
                document.ClearSelection2(true);
            }
            if (drawing && draftPart != null)
            {
                phase = "切回本件只读零件";
                CheckDraftPair(current, document, false);
                RestoreActive(draftPart);
                current = Loaded();
                CheckDraftPair(current, document, true);
                if (!string.Equals(document.GetPathName(), path, StringComparison.OrdinalIgnoreCase))
                    throw new DrawingSessionException("临时工程图路径已变化，已保留窗口，请核对后重试。");
                PluginDiagnosticLog.Record("C32 关闭前核对", Path.GetFileName(draftPath) + " · 已切回只读零件 · " + name);
            }
            else if (active != null && drawing && ReferenceEquals(application.ActiveDoc, document))
            {
                RestoreActive(active);
                current=Loaded();
                if(!ReferenceEquals(application.ActiveDoc,active) || !current.Any(m=>ReferenceEquals(m,document)) ||
                    !string.Equals(document.GetPathName(),path,StringComparison.OrdinalIgnoreCase) ||
                    current.Any(m=>!ReferenceEquals(m,document) && MatchesWindowName(m,m.GetPathName(),m.GetTitle(),name,type)))
                    throw new DrawingSessionException("原窗口切换后临时图档状态发生变化，已保留窗口，请核对后重试。");
            }
            if(ReferenceEquals(document,ownedDraftSource))
            {
                phase="恢复只读源模型的关闭上下文";
                if(document.IsOpenedReadOnly() && !document.GetSaveFlag() &&
                    active!=null && active.Visible && current.Any(m=>ReferenceEquals(m,active)))
                {
                    // 关闭同批源模型前先恢复它自己的原生上下文，避免以原活动图档作为关闭回调的上下文。
                    if(!document.Visible) document.Visible=true;
                    RestoreActive(document);
                    document.SetPickMode();
                    document.ClearSelection2(true);
                    if(!ReferenceEquals(application.ActiveDoc,document) || !document.Visible ||
                        !document.IsOpenedReadOnly() || document.GetSaveFlag())
                        throw new DrawingSessionException("不能核实本次只读源模型的活动状态，已保留当前窗口。");
                }
                // 图纸已全部核对并释放。本件的视图及模型边引用应先于只读模型的原生关闭回收。
                var release=System.Diagnostics.Stopwatch.StartNew();
                ArchiveNativeCopyWorkspace.DrainUnusedNativeObjects();
                PluginDiagnosticLog.Record("C35 释放源模型引用",name+" · "+release.ElapsedMilliseconds+" 毫秒");
                current=Loaded();
                if(!current.Any(m=>ReferenceEquals(m,document)) ||
                    !DrawingEngine.SamePath(document.GetPathName(),path) ||
                    current.Any(m=>!ReferenceEquals(m,document) && MatchesWindowName(m,m.GetPathName(),m.GetTitle(),name,type)))
                    throw new DrawingSessionException("只读源模型的关闭上下文已变化，已保留当前窗口。");
            }
            phase = drawing ? "关闭临时工程图" : "关闭临时模型";
            // 专用会话最后一个窗口为已跟踪的只读原件，此时没有会被一并卸载的隐藏图档。
            var lastPart = ReferenceEquals(document, draftPart) && current.Length == 1 &&
                DrawingEngine.SamePath(path, draftPath) && document.IsOpenedReadOnly() && document.Visible;
            if (ReferenceEquals(document, draftPart) && !lastPart)
                throw new DrawingSessionException("独立出图零件或窗口已变化，已保留当前图档。");
            if (lastPart) PluginDiagnosticLog.Record("C34 释放只读零件", name);

            var nativePath=IsNativeDocumentPath(path);
            var hidden=current.Where(m=>!ReferenceEquals(m,document) && !m.Visible).ToArray();
            var shown=new List<IModelDoc2>();
            // CloseDoc 会连带释放非活动的隐藏文档。只有全为本件已跟踪的只读来源时才临时显示，
            // 使原生关闭只作用于指定草稿。原会话及未跟踪的隐藏文档走单图关闭。
            if(drawing && nativePath && hidden.Length>0 && hidden.All(m=>opened.Contains(m) &&
                m.GetType() is (int)swDocumentTypes_e.swDocPART or (int)swDocumentTypes_e.swDocASSEMBLY &&
                m.IsOpenedReadOnly() && !m.GetSaveFlag()))
            {
                var keeper=draftPart ?? active;
                foreach(var model in hidden)
                {
                    model.Visible=true;
                    if(model.Visible) shown.Add(model);
                }
                RestoreActive(keeper);
                current=Loaded();
                if(!current.Any(m=>ReferenceEquals(m,document)) ||
                    !DrawingEngine.SamePath(document.GetPathName(),path) ||
                    current.Any(m=>!ReferenceEquals(m,document) && MatchesWindowName(m,m.GetPathName(),m.GetTitle(),name,type)))
                    throw new DrawingSessionException("关闭前临时稿的引用或窗口已变化，已保留当前窗口。");
            }
            var closeSource=ReferenceEquals(document,ownedDraftSource) && document.IsOpenedReadOnly() &&
                !document.GetSaveFlag();
            var canClose=!closeSource && nativePath && current.All(m=>ReferenceEquals(m,document) || m.Visible);
            PluginDiagnosticLog.Record("工程图关闭方式",name+" · "+(canClose?"CloseDoc":"QuitDoc")+" · 已跟踪只读来源显示 "+shown.Count);
            var nativeClosed=false;
            try
            {
                if(canClose) application.CloseDoc(path);
                else application.QuitDoc(nativePath && !closeSource ? path : name);
                nativeClosed=true;
            }
            finally
            {
                if(nativeClosed && shown.Count>0)
                {
                    var remainingOpen=new HashSet<IModelDoc2>(Loaded());
                    foreach(var model in shown)
                        if(remainingOpen.Contains(model)) model.Visible=false;
                }
            }
            phase = "核实关闭结果";
            var remaining = new HashSet<IModelDoc2>(Loaded());
            if (original.Any(item => !remaining.Contains(item.Model)) ||
                (drawing && draftPart != null && !remaining.Contains(draftPart)))
                throw new DrawingSessionException("临时图档关闭后，SOLIDWORKS 的已加载图档清单发生变化，批次已停止。");
            if (remaining.Contains(document))
                throw new DrawingSessionException("SOLIDWORKS 没有关闭本次临时图档，批次已停止。");
        }
        opened.Remove(document);
    }

    internal void Restore()
    {
        if (restored || CloseFailed) return;
        restored = true;
        try
        {
            foreach (var document in opened.ToArray().Reverse())
            {
                // 保持本批只读来源的窗口存活。原生复开会清理非活动的隐藏模型。
                if(SourceBatch!=null && !CloseFailed && ReferenceEquals(document,ownedDraftSource) &&
                    document.IsOpenedReadOnly() && !document.GetSaveFlag())
                {
                    if(!document.Visible) document.Visible=true;
                    SourceBatch.Keep(document);
                    opened.Remove(document);
                }
                else Close(document);
            }
        }
        finally
        {
            if (!CloseFailed && !string.IsNullOrWhiteSpace(workingDirectory)
                && !string.Equals(application.GetCurrentWorkingDirectory(), workingDirectory, StringComparison.OrdinalIgnoreCase))
                application.SetCurrentWorkingDirectory(workingDirectory);
            if (!CloseFailed) RestoreActive(active);
        }
    }

    // 只显示本工具拥有的只读工程图一次。在回调中先枚举视图，再读取尺寸、图形和剖切箭头。
    // 回到原窗口后不再访问工程图的任何原生子对象。用户已经打开的图档保持原可见性。
    internal void ReadGraphics(IDrawingDoc drawing, Action read)
    {
        var model = (IModelDoc2)drawing;
        if (!opened.Contains(model) || WasOpen(model) || model.Visible) { read(); return; }
        if (!model.IsOpenedReadOnly()) throw new DrawingSessionException("临时图纸不再是只读状态，本次检查已停止。");
        var previous = application.ActiveDoc as IModelDoc2;
        var name=Path.GetFileName(model.GetPathName());
        try
        {
            model.Visible = true;
            PluginDiagnosticLog.Record("工程图只读窗口",name+" · 开始核对视图、尺寸及剖切箭头。");
            read();
            PluginDiagnosticLog.Record("工程图只读窗口",name+" · 本轮核对完成，释放显示上下文。");
        }
        finally
        {
            // 统一由 Close 核对临时图档和原活动窗口。已打开的用户图档在入口处已排除。
            try { Close(model); }
            finally { if (!CloseFailed) RestoreActive(previous); }
        }
    }

    private void RestoreActive(IModelDoc2 previousActive)
    {
        if (previousActive == null || ReferenceEquals(application.ActiveDoc, previousActive)) return;
        var current = Loaded();
        if (!current.Any(model=>ReferenceEquals(model,previousActive)))
            throw new DrawingSessionException("原活动图档已卸载，已停止当前批次。");
        var previous = (Path: previousActive.GetPathName(), Title: previousActive.GetTitle());
        var name = GetNativeWindowName(previous.Path, previous.Title);
        var type = previousActive.GetType();
        if (string.IsNullOrWhiteSpace(name)
            || current.Any(model => !ReferenceEquals(model, previousActive)
                && MatchesWindowName(model, model.GetPathName(), model.GetTitle(), name, type)))
            throw new DrawingSessionException("原活动窗口无法安全定位，请在 SOLIDWORKS 手动切换。");
        var error = 0;
        var activated = application.ActivateDoc3(name, false, (int)swRebuildOnActivation_e.swDontRebuildActiveDoc, ref error);
        if (!ReferenceEquals(activated, previousActive))
            throw new DrawingSessionException("无法返回原活动窗口，请在 SOLIDWORKS 手动切换。");
    }

    private IModelDoc2[] Loaded() => Loaded(application);

    private static IModelDoc2[] Loaded(ISldWorks application)
    {
        var snapshot = application.GetDocuments() as Array;
        if (snapshot == null && application.GetDocumentCount() != 0)
            throw new DrawingSessionException("无法核对当前已打开图档，工程图操作已停止。");
        return (snapshot ?? Array.Empty<object>()).OfType<IModelDoc2>().ToArray();
    }

    private static string GetNativeWindowName(string path, string title) =>
        IsNativeDocumentPath(path) ? Path.GetFileName(path) : title;

    private static bool IsNativeDocumentPath(string path) =>
        !string.IsNullOrEmpty(path) && Path.IsPathRooted(path) && HasModelExtension(path);

    private static bool MatchesWindowName(IModelDoc2 model, string path, string title, string name, int type) =>
        (SameName(title, name) || SameName(Path.GetFileName(path), name)) && model.GetType() == type;

    private static bool SameName(string left, string right)
    {
        if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right)) return false;
        if (string.Equals(left, right, StringComparison.OrdinalIgnoreCase)) return true;
        return HasModelExtension(left) && string.Equals(Path.GetFileNameWithoutExtension(left), right, StringComparison.OrdinalIgnoreCase)
            || HasModelExtension(right) && string.Equals(left, Path.GetFileNameWithoutExtension(right), StringComparison.OrdinalIgnoreCase);
    }

    private static bool HasModelExtension(string name) =>
        DrawingToolProtocol.IsPart(name) || DrawingToolProtocol.IsAssembly(name) || DrawingToolProtocol.IsDrawing(name);

    internal sealed class BatchSources : IDisposable
    {
        private readonly ISldWorks application;
        private readonly IModelDoc2 owner;
        private readonly List<IModelDoc2> retained=new List<IModelDoc2>();

        internal BatchSources(ISldWorks application)
        {
            this.application=application;
            owner=application.ActiveDoc as IModelDoc2;
        }

        internal void Keep(IModelDoc2 document)
        {
            if(!retained.Contains(document)) retained.Add(document);
        }

        internal void ReleaseCompleted(bool keepLatest)
        {
            var count=retained.Count-(keepLatest?1:0);
            if(count<=0 || owner==null || !ReferenceEquals(application.ActiveDoc,owner)) return;
            var current=Loaded(application);
            // CloseDoc 可能同时卸载隐藏文档。用户原有或原生加载的隐藏引用交给当前会话保留。
            if(current.Any(document=>!document.Visible)) return;
            foreach(var document in retained.Take(count).ToArray())
            {
                if(!current.Contains(document))
                {
                    retained.Remove(document);
                    continue;
                }
                if(ReferenceEquals(document,owner) || !document.IsOpenedReadOnly() || document.GetSaveFlag()) continue;
                var path=document.GetPathName();
                var name=GetNativeWindowName(path,document.GetTitle());
                var type=document.GetType();
                if(!IsNativeDocumentPath(path) || type==(int)swDocumentTypes_e.swDocDRAWING ||
                    current.Any(other=>!ReferenceEquals(other,document) &&
                        MatchesWindowName(other,other.GetPathName(),other.GetTitle(),name,type))) continue;
                var release=System.Diagnostics.Stopwatch.StartNew();
                // 本件引擎及图形回调已退出，且完成了提交记录，再由原活动窗口释放上一件来源。
                ArchiveNativeCopyWorkspace.DrainUnusedNativeObjects();
                PluginDiagnosticLog.Record("C35 批次边界关闭来源",name);
                application.CloseDoc(path);
                var after=new HashSet<IModelDoc2>(Loaded(application));
                if(after.Contains(document) || current.Any(other=>!ReferenceEquals(other,document) && !after.Contains(other)) ||
                    !ReferenceEquals(application.ActiveDoc,owner))
                    throw new DrawingSessionException("释放本批只读来源后，当前文档或引用发生变化，已保留已出图纸。");
                current=after.ToArray();
                retained.Remove(document);
                PluginDiagnosticLog.Record("C35 批次边界释放耗时",name+" · "+release.ElapsedMilliseconds+" 毫秒");
                if(current.Any(remaining=>!remaining.Visible)) return;
            }
        }

        public void Dispose()
        {
            if(retained.Count==0 || !ReferenceEquals(application.ActiveDoc,owner)) return;
            var documents=application.GetDocuments() as Array;
            var current=new HashSet<IModelDoc2>((documents ?? Array.Empty<object>()).OfType<IModelDoc2>());
            var hidden=0;
            foreach(var document in retained)
            {
                if(!current.Contains(document) || ReferenceEquals(document,owner) || !document.Visible ||
                    !document.IsOpenedReadOnly() || document.GetSaveFlag()) continue;
                document.Visible=false;
                hidden++;
            }
            PluginDiagnosticLog.Record("C35 批次源模型保留","只读引用 "+retained.Count+" 件 · 已恢复隐藏 "+hidden+" 件");
            retained.Clear();
        }
    }

    public void Dispose() => Restore();
}

internal sealed class DrawingSessionException : InvalidOperationException
{
    internal DrawingSessionException(string message) : base(message) { }
}

internal sealed class DrawingHostBusyException : InvalidOperationException
{
    internal DrawingHostBusyException(string message, bool waitForIdle = false) : base(message) => WaitForIdle = waitForIdle;
    internal bool WaitForIdle { get; }
}
