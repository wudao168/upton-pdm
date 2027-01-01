using System;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;

namespace Upton.Pdm.SolidWorks;

internal abstract class CadResidentForm : Form
{
    private readonly IntPtr cadOwner;
    private readonly IntPtr presentationOwner;
    private readonly Action ownerClosed;
    protected readonly Timer residencyTimer = new Timer { Interval = 100 };
    private bool hiddenWithOwner;
    private IntPtr relatedCadOwner;
    private readonly CadStatusWindow cadStatusWindow = new CadStatusWindow();

    protected CadResidentForm(IntPtr cadOwner, IntPtr presentationOwner, Action ownerClosed)
    {
        this.cadOwner = cadOwner;
        this.presentationOwner = presentationOwner;
        this.ownerClosed = ownerClosed;
        residencyTimer.Tick += (_, __) => MaintainResidency(GetForegroundWindow());
    }

    protected abstract bool ProtectVisibility { get; }

    internal void TrackRelatedCadOwner(IntPtr owner) => relatedCadOwner = owner;

    private bool OwnerAllowsDisplay => cadOwner != IntPtr.Zero && IsWindow(cadOwner)
        && !IsIconic(cadOwner);

    protected override void WndProc(ref Message message)
    {
        // Stop native document activation from hiding the active operation window.
        // The owner can enter its minimized state after this notification; the
        // independent display timer then hides this window with its owner.
        if (message.Msg == 0x46 && message.LParam != IntPtr.Zero && ProtectVisibility && !Disposing && OwnerAllowsDisplay)
        {
            var position = Marshal.PtrToStructure<WindowPosition>(message.LParam);
            if ((position.Flags & 0x80) != 0)
            {
                position.Flags &= ~0x80u; // SWP_HIDEWINDOW
                Marshal.StructureToPtr(position, message.LParam, false);
            }
        }
        base.WndProc(ref message);
    }

    protected void MaintainResidency(IntPtr foreground)
    {
        if (Disposing || !IsHandleCreated) return;
        if (!IsWindow(cadOwner)) { ownerClosed(); return; }
        const uint keepBoundsAndFocus = 0x0001 | 0x0002 | 0x0010 | 0x0200 | 0x4000;
        if (!OwnerAllowsDisplay)
        {
            if (IsWindowVisible(Handle))
            {
                hiddenWithOwner = true;
                SetWindowPos(Handle, IntPtr.Zero, 0, 0, 0, 0, keepBoundsAndFocus | 0x0004 | 0x0080);
            }
            return;
        }
        // Never reattach to the CAD thread while restoring visibility.
        if (GetWindow(Handle, 4) != presentationOwner)
            SetWindowLongPtr(Handle, -8, presentationOwner);
        if ((GetWindowLongPtr(Handle, -20).ToInt64() & 8) != 0)
            SetWindowPos(Handle, new IntPtr(-2), 0, 0, 0, 0, keepBoundsAndFocus);
        var cadIsForeground = CadOwnsForeground(foreground);
        // 图纸真实复开时，前台可能短暂落在同一实例的文档窗。只在本实例内维持显示层级。
        if (ShowWithoutActivation && !cadIsForeground && !IsNativeQuestion(foreground))
            cadIsForeground = DialogWindowSizing.IsSameWindowProcess(foreground,cadOwner);
        var restore = hiddenWithOwner || (ProtectVisibility && !IsWindowVisible(Handle));
        hiddenWithOwner = false;
        // 被动进度窗不随批量切换文档抢前台。外部应用使用期间不扫描和重排整个桌面。
        if (ShowWithoutActivation && !cadIsForeground) return;
        if (restore || (cadIsForeground && IsWindowVisible(Handle)))
        {
            SetWindowPos(Handle, IntPtr.Zero, 0, 0, 0, 0,
                keepBoundsAndFocus | 0x0040u | (cadIsForeground ? 0u : 0x0004u));
            if (restore) Invalidate(true);
        }
        if (ShowWithoutActivation) return;
        if (IsWindowVisible(Handle)) MaintainCadOrder(foreground, keepBoundsAndFocus);
        if (cadIsForeground && IsWindowVisible(Handle) && GetForegroundWindow() == foreground) SetForegroundWindow(Handle);
    }

    private void MaintainCadOrder(IntPtr foreground, uint flags)
    {
        // A disabled/busy CAD frame can move above us without becoming foreground.
        // Insert only immediately above its group, leaving other applications above it.
        if (IsNativeQuestion(foreground)) return;
        var previous = IntPtr.Zero;
        for (var candidate = GetTopWindow(IntPtr.Zero); candidate != IntPtr.Zero; candidate = GetWindow(candidate, 2))
        {
            if (candidate == Handle) return;
            if (!IsWindowVisible(candidate)) continue;
            if (candidate == cadOwner || CadOwnsForeground(candidate) || cadStatusWindow.Matches(candidate, cadOwner))
            {
                if (previous != IntPtr.Zero && (GetWindowLongPtr(previous, -20).ToInt64() & 8) != 0) previous = IntPtr.Zero;
                SetWindowPos(Handle, previous, 0, 0, 0, 0, flags | 0x0040u);
                return;
            }
            previous = candidate;
        }
    }

    private static bool IsNativeQuestion(IntPtr window)
    {
        if (window == IntPtr.Zero) return false;
        var name = new StringBuilder(64);
        GetClassName(window, name, name.Capacity);
        return name.ToString() == "#32770";
    }

    protected bool CadOwnsForeground(IntPtr foreground)
    {
        if (foreground == IntPtr.Zero || foreground == Handle) return false;
        if (IsNativeQuestion(foreground)) return false; // Keep native questions usable.
        for (var window = GetAncestor(foreground, 2); window != IntPtr.Zero; window = GetWindow(window, 4))
            if (window == cadOwner || window == relatedCadOwner) return true;
        return false;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowPosition
    {
        public IntPtr Window, InsertAfter;
        public int X, Y, Width, Height;
        public uint Flags;
    }

    [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr window, uint command);
    [DllImport("user32.dll")] private static extern IntPtr GetTopWindow(IntPtr window);
    [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr window);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr window);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr window);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr window, StringBuilder name, int capacity);
    [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr window, uint flags);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] private static extern IntPtr GetWindowLongPtr(IntPtr window, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")] private static extern IntPtr SetWindowLongPtr(IntPtr window, int index, IntPtr value);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int width, int height, uint flags);

    protected override void Dispose(bool disposing)
    {
        if (disposing) residencyTimer.Dispose();
        base.Dispose(disposing);
    }
}
