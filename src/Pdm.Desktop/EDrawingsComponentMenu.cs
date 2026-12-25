using System;
using System.Collections.Generic;
using System.Drawing;
using System.Runtime.InteropServices;
using Forms = System.Windows.Forms;

namespace Upton.Pdm.Desktop;

internal sealed class EDrawingsComponentMenu : IDisposable
{
    private readonly Forms.Control viewer;
    private readonly Func<bool> canSelect;
    private readonly Forms.ContextMenuStrip menu = new();
    private readonly List<ViewerWindow> windows = new();
    private IntPtr pointerWindow;
    private Point pointer;
    private Hit? hover;
    private Hit? pressed;
    private Hit? pending;
    private int requestId;
    private int requestedAt;
    private bool enabled;

    private sealed class Hit
    {
        internal readonly string Name;
        internal readonly string Configuration;

        internal Hit(string name, string configuration)
        {
            Name = name;
            Configuration = configuration;
        }
    }

    internal event Action<string, string, int>? Requested;
    internal event Action<string, string, string>? Invoked;

    internal EDrawingsComponentMenu(Forms.Control viewer, Func<bool> canSelect)
    {
        this.viewer = viewer;
        this.canSelect = canSelect;
    }

    internal void SetEnabled(bool value)
    {
        Reset();
        enabled = value;
        foreach (var window in windows) window.ReleaseHandle();
        windows.Clear();
        if (!enabled || !viewer.IsHandleCreated) return;
        EnumChildWindows(viewer.Handle, (handle, _) =>
        {
            windows.Add(new ViewerWindow(this, handle));
            return true;
        }, IntPtr.Zero);
    }

    internal void Reset()
    {
        ++requestId;
        hover = pressed = pending = null;
        pointerWindow = IntPtr.Zero;
        menu.Close();
    }

    internal void OnMouseOver(string name, string configuration, int x, int y)
    {
        if (enabled && pointerWindow != IntPtr.Zero && pointer.X == x && pointer.Y == y)
            hover = string.IsNullOrWhiteSpace(name) ? null : new Hit(name, configuration);
    }

    private bool HandleMouseMessage(ref Forms.Message message)
    {
        const int mouseMove = 0x0200, rightDown = 0x0204, rightUp = 0x0205;
        if (!enabled || !viewer.Visible) return false;
        var packed = message.LParam.ToInt64();
        var point = new Point((short)packed, (short)(packed >> 16));
        switch (message.Msg)
        {
            case mouseMove:
                if (pointerWindow != message.HWnd || pointer != point)
                {
                    pointerWindow = message.HWnd;
                    pointer = point;
                    hover = pending = null;
                }
                break;
            case rightDown:
                pending = null;
                pressed = pointerWindow == message.HWnd && pointer == point && canSelect() ? hover : null;
                return pressed != null;
            case rightUp:
                if (pressed == null) break;
                var hit = pressed;
                pressed = null;
                if (pointerWindow == message.HWnd && pointer == point && hover?.Name == hit.Name
                    && hover.Configuration == hit.Configuration && canSelect())
                {
                    pending = hit;
                    requestedAt = Environment.TickCount;
                    Requested?.Invoke(hit.Name, hit.Configuration, ++requestId);
                }
                return true;
            // Left/middle clicks, wheel and keyboard can change the selection or view.
            case 0x0201:
            case 0x0207:
            case 0x020A:
            case 0x020E:
            case 0x0100:
                Reset();
                break;
        }
        return false;
    }

    internal void Show(int id, string title, bool open, bool bom)
    {
        if (id != requestId || pending == null || unchecked(Environment.TickCount - requestedAt) > 2500
            || !viewer.Visible || !canSelect()) return;
        var hit = pending;
        pending = null;
        if (!open && !bom) return;

        var screen = pointer;
        if (!ClientToScreen(pointerWindow, ref screen)) return;
        menu.Close();
        while (menu.Items.Count > 0) menu.Items[0].Dispose();
        menu.Items.Add(new Forms.ToolStripLabel(title.Length <= 80 ? title : title.Substring(0, 77) + "…"));
        menu.Items.Add(new Forms.ToolStripSeparator());
        AddCommand("只读打开最新受控版", "open", open);
        AddCommand("转到 BOM", "bom", bom);
        menu.Show(screen);

        void AddCommand(string label, string command, bool available)
        {
            var item = new Forms.ToolStripMenuItem(label) { Enabled = available };
            item.Click += (_, _) =>
            {
                if (requestId == id && viewer.Visible && canSelect()) Invoked?.Invoke(hit.Name, hit.Configuration, command);
            };
            menu.Items.Add(item);
        }
    }

    public void Dispose()
    {
        SetEnabled(false);
        menu.Dispose();
    }

    private sealed class ViewerWindow : Forms.NativeWindow
    {
        private readonly EDrawingsComponentMenu owner;

        internal ViewerWindow(EDrawingsComponentMenu owner, IntPtr handle)
        {
            this.owner = owner;
            AssignHandle(handle);
        }

        protected override void WndProc(ref Forms.Message message)
        {
            if (!owner.HandleMouseMessage(ref message)) base.WndProc(ref message);
        }
    }

    private delegate bool EnumWindow(IntPtr window, IntPtr data);
    [DllImport("user32.dll")] private static extern bool EnumChildWindows(IntPtr parent, EnumWindow callback, IntPtr data);
    [DllImport("user32.dll")] private static extern bool ClientToScreen(IntPtr window, ref Point point);
}
