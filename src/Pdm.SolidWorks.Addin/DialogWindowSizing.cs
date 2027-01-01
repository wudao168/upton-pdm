using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace Upton.Pdm.SolidWorks;

internal static class DialogWindowSizing
{
    private const uint GetAncestorRoot = 2;

    internal static IDisposable BlockOwnerInput(IntPtr ownerHandle) => new OwnerInputBlock(ownerHandle);

    internal static IntPtr ResolveNativeOwner(IntPtr ownerHandle)
    {
        var root = ownerHandle == IntPtr.Zero ? IntPtr.Zero : GetAncestor(ownerHandle, GetAncestorRoot);
        return root == IntPtr.Zero ? ownerHandle : root;
    }

    internal static bool OwnsInputBlock(IDisposable block,IntPtr window) =>
        block is OwnerInputBlock owner && owner.Holds(window);

    internal static bool IsForeground(IntPtr ownerHandle) =>
        ownerHandle != IntPtr.Zero && GetForegroundWindow() == ownerHandle;

    internal static bool IsSameWindowProcess(IntPtr window,IntPtr owner)
    {
        if(window==IntPtr.Zero || owner==IntPtr.Zero) return false;
        return GetWindowThreadProcessId(window,out var first)!=0 &&
            GetWindowThreadProcessId(owner,out var second)!=0 && first==second;
    }

    internal sealed class NativeWindowOwner : IWin32Window
    {
        internal NativeWindowOwner(IntPtr handle) => Handle = handle;
        public IntPtr Handle { get; }
    }

    private sealed class OwnerInputBlock : IDisposable
    {
        private readonly IntPtr window;
        private readonly bool restore;

        internal bool Holds(IntPtr handle) => restore && window==handle && !IsWindowEnabled(window);

        public OwnerInputBlock(IntPtr ownerHandle)
        {
            window = GetAncestor(ownerHandle, GetAncestorRoot);
            restore = window != IntPtr.Zero && IsWindowEnabled(window);
            if (restore) EnableWindow(window, false);
        }

        public void Dispose()
        {
            if (restore) EnableWindow(window, true);
        }
    }

    [DllImport("user32.dll")]
    private static extern bool IsWindowEnabled(IntPtr window);

    [DllImport("user32.dll")]
    private static extern bool EnableWindow(IntPtr window, bool enable);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr window,out uint process);

    public static void CenterOnOwnerScreen(Form dialog)
    {
        dialog.StartPosition = FormStartPosition.Manual;
        dialog.Load += (_, __) =>
        {
            if (!dialog.TopLevel) return;
            var owner = GetWindow(dialog.Handle, 4); // GW_OWNER, including native SolidWorks owners.
            var area = owner == IntPtr.Zero
                ? Screen.FromPoint(Cursor.Position).WorkingArea
                : Screen.FromHandle(owner).WorkingArea;
            var bounds = CenteredBounds(area, dialog.Size);
            dialog.MinimumSize = new Size(Math.Min(dialog.MinimumSize.Width, bounds.Width), Math.Min(dialog.MinimumSize.Height, bounds.Height));
            dialog.Bounds = bounds;
        };
    }

    internal static Rectangle CenteredBounds(Rectangle workingArea, Size size)
    {
        var width = Math.Min(size.Width, workingArea.Width);
        var height = Math.Min(size.Height, workingArea.Height);
        return new Rectangle(workingArea.Left + (workingArea.Width - width) / 2,
            workingArea.Top + (workingArea.Height - height) / 2, width, height);
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetWindow(IntPtr window, uint command);

    // 属性工具与工程图选择框共用可用高度、最小高度、宿主边距和居中策略。
    internal static void FitPropertyDialog(Form dialog, IntPtr owner, int minimumWidth, int? preferredWidth = null)
    {
        dialog.MinimumSize = new Size(minimumWidth, 560);
        FitToOwner(dialog, owner, 0.95, 24);
        if (preferredWidth.HasValue) dialog.Width = Math.Min(dialog.Width, preferredWidth.Value);
        CenterOnOwnerScreen(dialog);
    }

    public static void FitToOwner(Form dialog, IntPtr ownerWindowHandle, double fillRatio, int margin)
    {
        if (dialog == null)
        {
            throw new ArgumentNullException(nameof(dialog));
        }

        var rootWindowHandle = ResolveNativeOwner(ownerWindowHandle);

        var workingArea = rootWindowHandle == IntPtr.Zero
            ? Screen.FromControl(dialog).WorkingArea
            : Screen.FromHandle(rootWindowHandle).WorkingArea;
        var ownerBounds = TryGetClientBounds(rootWindowHandle, out var clientBounds)
            ? clientBounds
            : workingArea;
        var targetBounds = CalculateBounds(ownerBounds, workingArea, dialog.MinimumSize, fillRatio, margin);

        dialog.MinimumSize = new Size(
            Math.Min(dialog.MinimumSize.Width, targetBounds.Width),
            Math.Min(dialog.MinimumSize.Height, targetBounds.Height));
        dialog.StartPosition = FormStartPosition.Manual;
        dialog.Bounds = targetBounds;
    }

    internal static Rectangle CalculateBounds(
        Rectangle ownerBounds,
        Rectangle workingArea,
        Size minimumSize,
        double fillRatio,
        int margin)
    {
        var available = Rectangle.Intersect(ownerBounds, workingArea);
        if (available.Width <= 0 || available.Height <= 0)
        {
            available = workingArea;
        }

        var ratio = Math.Max(0.1, Math.Min(1, fillRatio));
        var safeMargin = Math.Max(0, margin);
        var maximumWidth = Math.Max(1, available.Width - Math.Min(available.Width - 1, safeMargin * 2));
        var maximumHeight = Math.Max(1, available.Height - Math.Min(available.Height - 1, safeMargin * 2));
        var width = Math.Min(
            maximumWidth,
            Math.Max(Math.Min(minimumSize.Width, maximumWidth), (int)Math.Round(available.Width * ratio)));
        var height = Math.Min(
            maximumHeight,
            Math.Max(Math.Min(minimumSize.Height, maximumHeight), (int)Math.Round(available.Height * ratio)));
        var left = Math.Max(workingArea.Left, Math.Min(
            available.Left + (available.Width - width) / 2,
            workingArea.Right - width));
        var top = Math.Max(workingArea.Top, Math.Min(
            available.Top + (available.Height - height) / 2,
            workingArea.Bottom - height));

        return new Rectangle(left, top, width, height);
    }

    private static bool TryGetClientBounds(IntPtr windowHandle, out Rectangle bounds)
    {
        bounds = Rectangle.Empty;
        if (windowHandle == IntPtr.Zero || !GetClientRect(windowHandle, out var clientRectangle))
        {
            return false;
        }

        var topLeft = new NativePoint { X = clientRectangle.Left, Y = clientRectangle.Top };
        var bottomRight = new NativePoint { X = clientRectangle.Right, Y = clientRectangle.Bottom };
        if (!ClientToScreen(windowHandle, ref topLeft) || !ClientToScreen(windowHandle, ref bottomRight))
        {
            return false;
        }

        bounds = Rectangle.FromLTRB(topLeft.X, topLeft.Y, bottomRight.X, bottomRight.Y);
        return bounds.Width > 0 && bounds.Height > 0;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetAncestor(IntPtr windowHandle, uint flags);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetClientRect(IntPtr windowHandle, out NativeRectangle rectangle);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ClientToScreen(IntPtr windowHandle, ref NativePoint point);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRectangle
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }
}
