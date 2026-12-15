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
    private bool cleanupChecked;
    private bool restored;
    internal bool CloseFailed { get; private set; }

    internal DrawingNativeDocuments(ISldWorks application)
    {
        this.application = application;
        active = application.ActiveDoc as IModelDoc2;
        workingDirectory = application.GetCurrentWorkingDirectory();
        original = Loaded().Select(model => (model, model.GetPathName(), model.GetTitle())).ToArray();
    }

    internal IModelDoc2 Open(string path, swDocumentTypes_e type, string configuration)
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
            application.DocumentVisible(false, (int)type);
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

    internal void RequireSafeCleanup()
    {
        if (cleanupChecked) return;
        var modified = original.FirstOrDefault(item => !item.Model.Visible && item.Model.GetSaveFlag());
        if (modified.Model != null)
            throw new DrawingSessionException("有隐藏图档包含未保存修改，请切换并保存后再运行工程图工具：" + modified.Title);
        cleanupChecked = true;
    }

    internal void TrackCreated(IModelDoc2 document)
    {
        if (document == null) return;
        if (WasOpen(document)) throw new DrawingSessionException("无法确认本次新建图档的归属，原有窗口已保留。");
        opened.Add(document);
    }

    internal void Close(IModelDoc2 document)
    {
        if (!opened.Any(model => ReferenceEquals(model, document))) return;
        var current = Loaded();
        if (current.Any(model => ReferenceEquals(model, document)))
        {
            var path = document.GetPathName();
            var name = GetNativeWindowName(path, document.GetTitle());
            var type = document.GetType();
            if (string.IsNullOrWhiteSpace(name) || current.Any(model => !ReferenceEquals(model, document)
                && MatchesWindowName(model, model.GetPathName(), model.GetTitle(), name, type)))
                throw new DrawingSessionException("临时图档无法安全关闭，已保留当前所有窗口。");
            // 保存新图后直接退出活动绘图窗口在 SW 2022 SP5 的 slduiu 中可触发访问冲突。
            // 只切回本批进入前的窗口，不重建用户模型。激活可能触发文档事件，须再核对归属。
            if(active!=null && type==(int)swDocumentTypes_e.swDocDRAWING && ReferenceEquals(application.ActiveDoc,document))
            {
                RestoreActive(active);
                current=Loaded();
                if(!ReferenceEquals(application.ActiveDoc,active) || !current.Any(m=>ReferenceEquals(m,document)) ||
                    !string.Equals(document.GetPathName(),path,StringComparison.OrdinalIgnoreCase) ||
                    current.Any(m=>!ReferenceEquals(m,document) && MatchesWindowName(m,m.GetPathName(),m.GetTitle(),name,type)))
                    throw new DrawingSessionException("原窗口切换后临时图档状态发生变化，已保留窗口，请核对后重试。");
            }
            // CloseDoc 会一并卸载隐藏文档。仅允许在没有其他隐藏文档时对已保存的临时绘图使用。
            var closeDrawing=type==(int)swDocumentTypes_e.swDocDRAWING && IsNativeDocumentPath(path) &&
                current.All(m=>ReferenceEquals(m,document) || m.Visible);
            try
            {
                if(closeDrawing) application.CloseDoc(path);
                else application.QuitDoc(IsNativeDocumentPath(path) ? path : name);
            }
            catch(System.Runtime.InteropServices.COMException error)
            {
                // 禁止由 Restore/Dispose 再次关闭同一窗口，保留临时图及原始失败证据。
                CloseFailed=true;
                PluginDiagnosticLog.Record("工程图关闭",path+" · "+error);
                throw new DrawingSessionException("关闭临时图档时 SOLIDWORKS 无响应，批次已停止。请检查原窗口和临时图档后重试。");
            }
            var remaining = new HashSet<IModelDoc2>(Loaded());
            if (original.Any(item => !remaining.Contains(item.Model)))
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
            foreach (var document in opened.ToArray().Reverse()) Close(document);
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

    private IModelDoc2[] Loaded()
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

    public void Dispose() => Restore();
}

internal sealed class DrawingSessionException : InvalidOperationException
{
    internal DrawingSessionException(string message) : base(message) { }
}
