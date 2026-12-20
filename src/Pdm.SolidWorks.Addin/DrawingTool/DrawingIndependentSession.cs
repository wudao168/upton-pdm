using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using SolidWorks.Interop.sldworks;

namespace Upton.Pdm.SolidWorks.Drawing;

// A native close can also unload unrelated hidden documents in the user's session.
internal sealed class DrawingIndependentSession : IDisposable
{
    private readonly int processId;
    private readonly long started;
    private IDisposable ownerInput;
    private Process worker;

    // 持有启动时核实过的进程句柄，退出后即使 PID 被复用也不连接或操作其他进程。
    internal bool HasExited => worker != null && worker.HasExited;
    internal int ProcessId => processId;

    internal void CheckEmpty()
    {
        if (HasExited) throw new InvalidComObjectException("本批专用出图进程已退出。");
        if (Application.GetProcessID() != processId || Application.GetDocumentCount() != 0)
            throw new DrawingSessionException("独立出图会话已变化或仍有图档，已停止本批。");
    }
    private string journalJob;
    internal ISldWorks Application { get; }
    internal IntPtr WindowHandle { get; }

    // 仅供外部隔离诊断注入其持有的实例。插件出图入口没有启动器。
    private DrawingIndependentSession(int callerId,Func<Action<int,long>,Action<string>,ISldWorks> startReader)
    {
        if(callerId<=0) throw new DrawingSessionException("调用方身份未核实。");
        try
        {
            var readerId = 0;
            long readerStarted = 0;
            Application = startReader((id, time) =>
            {
                readerId = id;
                readerStarted = time;
            },job=>journalJob=job);
            processId = readerId;
            started = readerStarted;
            if (Application == null || processId==callerId || Application.GetProcessID() != processId || Application.GetDocumentCount() != 0)
                throw new DrawingSessionException("无法核实独立出图会话。");
            worker = Process.GetProcessById(processId);
            if (worker.StartTime.ToUniversalTime().Ticks != started || worker.Handle == IntPtr.Zero)
                throw new DrawingSessionException("无法核实独立出图进程的启动时间。");
            Application.UserControl = true;
            Application.Visible = true;
            WindowHandle = new IntPtr(Application.IFrameObject()?.GetHWndx64() ?? 0);
            if (WindowHandle == IntPtr.Zero) throw new DrawingSessionException("无法定位独立出图窗口。");
            ownerInput = DialogWindowSizing.BlockOwnerInput(WindowHandle);
        }
        catch (Exception error)
        {
            if(processId>0 && processId!=callerId && started>0) Dispose();
            PluginDiagnosticLog.Record("工程图独立会话", error.ToString());
            throw new DrawingSessionException("无法启动独立出图会话。当前工作窗口中的图档已保留，请稍后重试。");
        }
    }

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out uint process);
    [DllImport("user32.dll")]
    private static extern IntPtr GetLastActivePopup(IntPtr window);

    // 只在本批专用进程、同一新建草稿且没有原生弹窗时释放插件自己的输入锁。
    // 外部或 SW 自行禁用的窗口不恢复，不接管用户会话。
    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll")]
    private static extern bool IsWindow(IntPtr window);
    [DllImport("user32.dll")]
    private static extern bool IsWindowEnabled(IntPtr window);
    [DllImport("user32.dll")]
    private static extern IntPtr GetAncestor(IntPtr window,uint flags);
    private delegate bool VisitWindow(IntPtr window,IntPtr state);
    [DllImport("user32.dll")]
    private static extern bool EnumWindows(VisitWindow visit,IntPtr state);

    // 已禁用输入的窗口可能取不到 GW_ENABLEDPOPUP。枚举未完成或发现可见的所属窗口时均不选边。
    private bool NoVisiblePopup()
    {
        const uint rootOwner=3;
        return EnumWindows((window,_)=>window==WindowHandle || !IsWindowVisible(window) ||
            GetAncestor(window,rootOwner)!=WindowHandle,IntPtr.Zero);
    }

    internal bool CanPick(IModelDoc2 draft) => ReadyForPick(draft,false);

    private bool ReadyForPick(IModelDoc2 draft,bool nonInteractive)
    {
        if(ownerInput==null || Application.GetProcessID()!=processId ||
           !ReferenceEquals(Application.IActiveDoc2,draft) ||
           new IntPtr(Application.IFrameObject()?.GetHWndx64()??0)!=WindowHandle || !IsWindow(WindowHandle))
        {
            PluginDiagnosticLog.Record("独立选边","会话、窗口或当前草稿已改变");
            return false;
        }
        // GetLastActivePopup 也可能指向已经隐藏的加载进度框。仍可见或有其他启用的弹窗时不释放输入锁。
        var last=GetLastActivePopup(WindowHandle);
        var clear=last==WindowHandle || last!=IntPtr.Zero && IsWindow(last) && !IsWindowVisible(last);
        var enabled=IsWindowEnabled(WindowHandle);
        var enumerationClear=NoVisiblePopup();
        var noPopup=clear && enumerationClear;
        if(!clear && DrawingAnnotationRules.PreviousPopupGone(nonInteractive,enabled,last!=IntPtr.Zero,
            IsWindow(last),enumerationClear) && GetLastActivePopup(WindowHandle)==last && IsWindowEnabled(WindowHandle))
        {
            PluginDiagnosticLog.Record("独立选边","历史弹窗已销毁，已复核专用窗口，仅执行非交互轮廓读取。");
            return true;
        }
        if(DrawingAnnotationRules.CanReadOutlineWithoutUnlock(nonInteractive,noPopup,enabled)) return true;
        // 换图时 SW 可能解除旧锁。旧对象仅记录恢复标志，不再执行 EnableWindow(true)，以免误启用刚被禁用的窗口。
        if(DrawingAnnotationRules.CanReblockForChamfer(nonInteractive,noPopup,enabled))
            ownerInput=DialogWindowSizing.BlockOwnerInput(WindowHandle);
        if(DrawingAnnotationRules.CanStartChamferPick(DialogWindowSizing.OwnsInputBlock(ownerInput,WindowHandle),
            clear,noPopup)) return true;
        PluginDiagnosticLog.Record("独立选边","未核实输入锁或存在弹窗 · 窗口 "+WindowHandle+" · 上次 "+last+" · 已启用 "+enabled+" · 无弹窗 "+noPopup);
        return false;
    }

    internal IDisposable BeginPick(IModelDoc2 draft,bool nonInteractive=false)
    {
        if(!ReadyForPick(draft,nonInteractive)) return null;
        // SW 加载图纸可能已恢复输入。非交互 API 不变更此状态，也不启用外部禁用的窗口。
        if(nonInteractive && IsWindowEnabled(WindowHandle)) return new UnchangedInput();
        ownerInput.Dispose();
        ownerInput=null;
        var scope=new PickScope(this);
        if(IsWindowEnabled(WindowHandle) && NoVisiblePopup()) return scope;
        scope.Dispose();
        return null;
    }

    private sealed class UnchangedInput : IDisposable { public void Dispose() { } }

    private sealed class PickScope : IDisposable
    {
        private readonly DrawingIndependentSession session;
        internal PickScope(DrawingIndependentSession session) => this.session=session;
        public void Dispose() => session.ownerInput=DialogWindowSizing.BlockOwnerInput(session.WindowHandle);
    }

    public void Dispose()
    {
        try
        {
            if (Application == null) return;
            if (HasExited)
            {
                // 原窗口已销毁，不能将其输入锁应用到后续复用同一窗口句柄的程序。
                ownerInput = null;
                if (!string.IsNullOrEmpty(journalJob)) ArchiveNativeJournalScope.Recover(journalJob);
                return;
            }
            using var process = Process.GetProcessById(processId);
            if (process.StartTime.ToUniversalTime().Ticks == started && Application.GetProcessID() == processId
                && Application.GetDocumentCount() == 0)
            {
                Application.ExitApp();
                // SW 退出时可能再次写入启动时读到的临时日志目录。仅恢复仍指向本作业的值。
                if(process.WaitForExit(5000))
                {
                    if(!string.IsNullOrEmpty(journalJob)) ArchiveNativeJournalScope.Recover(journalJob);
                }
                else PluginDiagnosticLog.Record("独立出图日志目录", "宿主未退出，待核对 "+journalJob);
            }
        }
        catch (Exception error)
        {
            PluginDiagnosticLog.Record("工程图独立会话释放", error.ToString());
        }
        finally
        {
            if (ownerInput != null && IsWindow(WindowHandle) &&
                GetWindowThreadProcessId(WindowHandle, out var ownerId) != 0 && ownerId == processId)
                ownerInput.Dispose();
            ownerInput = null;
            worker?.Dispose();
            worker = null;
        }
    }
}
