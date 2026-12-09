using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Automation;
using SolidWorks.Interop.sldworks;

internal static class OwnedTestWindow
{
    private const string JournalNotice = "无法生成日志文件。自动恢复将不可使用。另外一个 SOLIDWORKS 程序可能已经在此机器上运行中。";
    private delegate bool WindowVisitor(IntPtr window, IntPtr data);
    [DllImport("user32.dll")] private static extern bool EnumWindows(WindowVisitor visitor, IntPtr data);
    [DllImport("user32.dll")] private static extern bool EnumChildWindows(IntPtr window, WindowVisitor visitor, IntPtr data);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);
    [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr window, uint command);
    [DllImport("user32.dll")] private static extern bool IsWindowEnabled(IntPtr window);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr window, StringBuilder text, int length);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr window, StringBuilder text, int length);

    internal static async Task RequireReady(ISldWorks application, int ownedPid)
    {
        var frame = new IntPtr(((IFrame)application.Frame()).GetHWnd());
        if (ownedPid <= 0 || application.GetProcessID() != ownedPid || !BelongsTo(frame, ownedPid))
            throw new InvalidOperationException("验收窗口不属于本次进程。");
        if (IsWindowEnabled(frame)) return;
        IntPtr ok = IntPtr.Zero;
        EnumWindows((dialog, _) =>
        {
            const int owner = 4;
            if (!BelongsTo(dialog, ownedPid) || GetWindow(dialog, owner) != frame || !IsWindowVisible(dialog)
                || Text(dialog, true) != "#32770" || Text(dialog) != "SOLIDWORKS") return true;
            bool journalFound = false;
            var buttons = new List<IntPtr>();
            EnumChildWindows(dialog, (child, unused) =>
            {
                if (!BelongsTo(child, ownedPid) || !IsWindowVisible(child)) return true;
                string kind = Text(child, true);
                if (kind == "Static" && Text(child) == JournalNotice) journalFound = true;
                if (kind == "Button") buttons.Add(child);
                return true;
            }, IntPtr.Zero);
            if (journalFound && buttons.Count == 1 && Text(buttons[0]) == "确定" && IsWindowEnabled(buttons[0]))
                ok = buttons[0];
            return ok == IntPtr.Zero;
        }, IntPtr.Zero);
        if (ok == IntPtr.Zero || !AutomationElement.FromHandle(ok).TryGetCurrentPattern(InvokePattern.Pattern, out var action))
            throw new InvalidOperationException("独占验收窗口被其他对话框占用，已保留该对话框。");
        ((InvokePattern)action).Invoke();
        for (int attempt = 0; attempt < 80 && !IsWindowEnabled(frame); attempt++) await Task.Delay(125);
        if (!IsWindowEnabled(frame)) throw new InvalidOperationException("独占验收进程确认日志提示后未就绪。");
        Console.WriteLine("已确认本次独占 SolidWorks 进程的日志通知，主窗口可用。");
    }

    private static bool BelongsTo(IntPtr window, int pid)
    {
        GetWindowThreadProcessId(window, out var actual);
        return actual == pid;
    }

    private static string Text(IntPtr window, bool className = false)
    {
        var text = new StringBuilder(512);
        if (className) GetClassName(window, text, text.Capacity);
        else GetWindowText(window, text, text.Capacity);
        return text.ToString();
    }
}
