using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Win32;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Button = System.Windows.Controls.Button;
using Color = System.Windows.Media.Color;
using ColorConverter = System.Windows.Media.ColorConverter;
using ScrollViewer = System.Windows.Controls.ScrollViewer;
using SystemColors = System.Windows.SystemColors;
using WinForms = System.Windows.Forms;

namespace Upton.Pdm.Desktop;

public partial class DesktopNotificationPopup : Window
{
    private const double CardWidth = 380;
    private const double CardInset = 16;
    private readonly DispatcherTimer dismissTimer = new(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(8) };
    private System.Windows.Point monitorBottomRight;

    internal DesktopNotificationPopup(string theme)
    {
        InitializeComponent();
        ApplyTheme(theme);
        dismissTimer.Tick += (_, _) => Close();
        MouseEnter += (_, _) => dismissTimer.Stop();
        MouseLeave += (_, _) => ResumeDismissTimer();
        IsKeyboardFocusWithinChanged += (_, _) => ResumeDismissTimer();
        Closed += (_, _) => dismissTimer.Stop();
    }

    internal event Action<string>? ViewRequested;
    internal event Action<string>? DismissRequested;

    internal void ShowMessages(IReadOnlyList<DesktopReminderMessage> messages)
    {
        var scroll = IsVisible ? PopupItems.Template.FindName("PopupScroll", PopupItems) as ScrollViewer : null;
        var offset = scroll?.VerticalOffset ?? 0;
        PopupItems.ItemsSource = messages.Select(message => new DesktopReminderCard(message)).ToArray();
        if (scroll is null) return;

        PositionAtMonitorCorner();
        scroll.ScrollToVerticalOffset(offset);
        ResumeDismissTimer();
    }

    public void ShowOnMonitor(Window mainWindow)
    {
        var ownerHandle = new WindowInteropHelper(mainWindow).Handle;
        var workArea = WinForms.Screen.FromHandle(ownerHandle).WorkingArea;
        var transform = HwndSource.FromHwnd(ownerHandle)?.CompositionTarget?.TransformFromDevice ?? Matrix.Identity;
        monitorBottomRight = transform.Transform(new System.Windows.Point(workArea.Right, workArea.Bottom));
        var size = transform.Transform(new System.Windows.Vector(workArea.Width, workArea.Height));
        var padding = PopupItems.Padding;
        Width = Math.Min(CardWidth, size.X - 2 * CardInset) + padding.Left + padding.Right;
        MaxHeight = size.Y - 2 * (CardInset - padding.Bottom);
        PositionAtMonitorCorner();
        Show();
        ResumeDismissTimer();
    }

    private void PositionAtMonitorCorner()
    {
        PopupItems.Measure(new System.Windows.Size(Width, MaxHeight));
        Left = monitorBottomRight.X - Width - CardInset + PopupItems.Padding.Right;
        Top = monitorBottomRight.Y - PopupItems.DesiredSize.Height - CardInset + PopupItems.Padding.Bottom;
    }

    private void ApplyTheme(string theme)
    {
        var dark = theme == "c" || theme == "a" && Equals(Registry.GetValue(
            @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "AppsUseLightTheme", 1), 0);
        var highContrast = SystemParameters.HighContrast;
        Resources["PopupSurface"] = highContrast ? SystemColors.WindowBrush : Brush(dark ? "#171717" : "#FFFFFF");
        Resources["PopupText"] = highContrast ? SystemColors.WindowTextBrush : Brush(dark ? "#EBEBEB" : "#333333");
        Resources["PopupMuted"] = highContrast ? SystemColors.WindowTextBrush : Brush(dark ? "#B3B3B3" : "#666666");
        Resources["PopupBorder"] = highContrast ? SystemColors.WindowTextBrush : Brush(dark ? "#484848" : "#D6D6D6");
        Resources["PopupHover"] = highContrast ? SystemColors.ControlBrush : Brush(dark ? "#272727" : "#F1F1F1");
        Resources["PopupIcon"] = highContrast ? SystemColors.WindowTextBrush : Brush(dark ? "#5EE4AB" : "#0F7658");
        Resources["PopupIconSurface"] = highContrast ? SystemColors.WindowBrush : Brush(dark ? "#1C3027" : "#E5F8F1");
        Resources["PopupPriorityIcon"] = highContrast ? SystemColors.WindowTextBrush : Brush(dark ? "#F5A524" : "#92400E");
        Resources["PopupPrioritySurface"] = highContrast ? SystemColors.WindowBrush : Brush(dark ? "#2D2305" : "#FFF6DF");
    }

    private static SolidColorBrush Brush(string hex)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        brush.Freeze();
        return brush;
    }

    private void ResumeDismissTimer()
    {
        dismissTimer.Stop();
        if (IsVisible && PopupItems.Items.Count == 1 && !IsMouseOver && !IsKeyboardFocusWithin) dismissTimer.Start();
    }

    private void DismissClick(object sender, RoutedEventArgs args)
    {
        if (sender is Button { Tag: string id }) DismissRequested?.Invoke(id);
    }

    private void ViewClick(object sender, RoutedEventArgs args)
    {
        if (sender is Button { Tag: string id }) ViewRequested?.Invoke(id);
    }
}

internal sealed class DesktopReminderCard
{
    public DesktopReminderCard(DesktopReminderMessage message)
    {
        var detail = message.Popup;
        var title = detail?.Title ?? message.Title;
        Id = message.Id;
        Title = string.IsNullOrWhiteSpace(title) ? "UPLM 新消息" : title;
        Important = detail?.Important == true;
        Emphasis = string.IsNullOrWhiteSpace(detail?.Emphasis) ? "" : detail!.Emphasis + "  ";
        Requirement = detail?.Requirement ?? message.Content;
        Fields = detail?.Fields ?? Array.Empty<DesktopReminderPopupField>();
        ViewLabel = string.IsNullOrWhiteSpace(detail?.ViewLabel) ? "查看" : detail!.ViewLabel;
    }

    public string Id { get; }
    public string Title { get; }
    public bool Important { get; }
    public string Emphasis { get; }
    public string Requirement { get; }
    public string RequirementTooltip => (Emphasis + Requirement).TrimEnd();
    public bool HasRequirement => RequirementTooltip.Length > 0;
    public DesktopReminderPopupField[] Fields { get; }
    public bool HasFields => Fields.Length > 0;
    public string ViewLabel { get; }
}
