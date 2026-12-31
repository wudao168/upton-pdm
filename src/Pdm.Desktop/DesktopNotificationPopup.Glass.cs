using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Web.Script.Serialization;
using System.Windows;
using System.Windows.Interop;
using Microsoft.Win32;

namespace Upton.Pdm.Desktop;

internal sealed class NotificationIcon
{
    private static readonly NotificationIcon[] Icons = Load();

    public string Name { get; set; } = "";
    public string Path { get; set; } = "";
    public string? Tone { get; set; }
    public string[] Categories { get; set; } = Array.Empty<string>();

    private static NotificationIcon[] Load()
    {
        using var reader = new StreamReader(typeof(NotificationIcon).Assembly.GetManifestResourceStream("NotificationIcons.json")!);
        return new JavaScriptSerializer().Deserialize<NotificationIcon[]>(reader.ReadToEnd());
    }

    internal static NotificationIcon For(DesktopReminderMessage message)
    {
        var category = message.Category ?? "";
        if (category == "ReleaseDepartment" && !System.Text.RegularExpressions.Regex.IsMatch(message.SourceKey ?? "",
                "^release-notice:[0-9a-fA-F]{32}:(Published|Changed)$")) return Icons.Last();
        return Icons.FirstOrDefault(icon => icon.Categories.Contains(category))
            ?? Icons.FirstOrDefault(icon => icon.Categories.Any(key => key.EndsWith("*", StringComparison.Ordinal)
                && category.StartsWith(key.Substring(0, key.Length - 1), StringComparison.Ordinal)))
            ?? Icons.Last();
    }
}

public partial class DesktopNotificationPopup
{
    [StructLayout(LayoutKind.Sequential)]
    private struct AccentPolicy { public int State, Flags, Color, Animation; }

    [StructLayout(LayoutKind.Sequential)]
    private struct CompositionData { public int Attribute; public IntPtr Data; public IntPtr Size; }

    [DllImport("user32.dll")]
    private static extern bool SetWindowCompositionAttribute(IntPtr window, ref CompositionData data);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateRoundRectRgn(int left, int top, int right, int bottom, int width, int height);
    [DllImport("gdi32.dll")]
    private static extern int CombineRgn(IntPtr target, IntPtr first, IntPtr second, int mode);
    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr handle);
    [DllImport("user32.dll")]
    private static extern int SetWindowRgn(IntPtr window, IntPtr region, bool redraw);

    private void EnableGlass()
    {
        if (SystemParameters.HighContrast || Equals(Registry.GetValue(
            @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "EnableTransparency", 1), 0)) return;
        var size = Marshal.SizeOf<AccentPolicy>();
        var memory = Marshal.AllocHGlobal(size);
        try
        {
            // Windows 10 的背景模糊由桌面合成器绘制，前景文字与按钮保持清晰。
            const int accentEnableBlurBehind = 3, windowAccentPolicy = 19;
            Marshal.StructureToPtr(new AccentPolicy { State = accentEnableBlurBehind }, memory, false);
            var data = new CompositionData { Attribute = windowAccentPolicy, Data = memory, Size = new IntPtr(size) };
            if (!SetWindowCompositionAttribute(new WindowInteropHelper(this).Handle, ref data)) return;
            Resources["PopupGlass"] = Resources["PopupTint"];
            SizeChanged += (_, _) => ClipGlass();
            DpiChanged += (_, _) => Dispatcher.BeginInvoke(new Action(ClipGlass));
        }
        catch (EntryPointNotFoundException) { /* 无系统合成支持时沿用实色背景。 */ }
        finally { Marshal.FreeHGlobal(memory); }
    }

    private void ClipGlass()
    {
        var handle = new WindowInteropHelper(this).Handle;
        if (handle == IntPtr.Zero || ActualWidth <= 0 || ActualHeight <= 0) return;
        var scale = System.Windows.Media.VisualTreeHelper.GetDpi(this).DpiScaleX;
        int Pixels(double value) => (int)Math.Round(value * scale);
        var height = (double)Resources["PopupCardHeight"];
        if (PopupError.IsVisible || ActualHeight < (height + 8) * PopupItems.Items.Count + 11)
        {
            SetWindowRgn(handle, IntPtr.Zero, true);
            return;
        }
        // 裁掉卡片间隙，避免透明窗口在两张卡之间额外模糊桌面。
        var region = CreateRoundRectRgn(0, 0, 0, 0, 0, 0);
        if (region == IntPtr.Zero) return;
        for (var i = 0; i < PopupItems.Items.Count; i++)
        {
            var top = 8 + i * (height + 8);
            var card = CreateRoundRectRgn(Pixels(12), Pixels(top), Pixels(ActualWidth - 12) + 1,
                Pixels(top + height) + 1, Pixels(40), Pixels(40));
            if (card == IntPtr.Zero || CombineRgn(region, region, card, 2) == 0)
            {
                if (card != IntPtr.Zero) DeleteObject(card);
                DeleteObject(region);
                SetWindowRgn(handle, IntPtr.Zero, true);
                return;
            }
            DeleteObject(card);
        }
        if (SetWindowRgn(handle, region, true) == 0) DeleteObject(region);
    }
}
