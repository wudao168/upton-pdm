using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using Microsoft.Win32;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using Upton.Pdm.ClientShared;
using Button = System.Windows.Controls.Button;
using Color = System.Windows.Media.Color;
using ColorConverter = System.Windows.Media.ColorConverter;
using ScrollViewer = System.Windows.Controls.ScrollViewer;
using SystemColors = System.Windows.SystemColors;
using WinForms = System.Windows.Forms;

namespace Upton.Pdm.Desktop;

public partial class DesktopNotificationPopup : Window
{
    private const double CardWidth = 500;
    private const double CardHeight = 260;
    private const double CardInset = 16;
    private bool closingFromOwner;
    private System.Windows.Point monitorBottomRight;

    internal DesktopNotificationPopup(string theme)
    {
        InitializeComponent();
        Resources["PopupCardHeight"] = CardHeight;
        ApplyTheme(theme);
        SourceInitialized += (_, _) => EnableGlass();
        SizeChanged += (_, args) => AnchorVertically(args.NewSize.Height);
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
        Resources["PopupCardHeight"] = Math.Min(CardHeight, size.Y - 2 * CardInset);
        MaxHeight = size.Y - 2 * (CardInset - padding.Bottom);
        PositionAtMonitorCorner();
        Show();
    }

    private void PositionAtMonitorCorner()
    {
        PopupRoot.Measure(new System.Windows.Size(Width, MaxHeight));
        Left = monitorBottomRight.X - Width - CardInset + PopupItems.Padding.Right;
        AnchorVertically(PopupRoot.DesiredSize.Height);
    }

    private void AnchorVertically(double height) =>
        Top = monitorBottomRight.Y - Math.Min(MaxHeight, height) - CardInset + PopupItems.Padding.Bottom;

    private void CardMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (sender is not ScrollViewer card || PopupItems.Template.FindName("PopupScroll", PopupItems) is not ScrollViewer stack) return;
        if (e.Delta > 0 ? card.VerticalOffset > 0 : card.VerticalOffset < card.ScrollableHeight) return;

        // 单张卡片滚到边界后，继续滚动整组提醒。
        e.Handled = true;
        stack.RaiseEvent(new MouseWheelEventArgs(e.MouseDevice, e.Timestamp, e.Delta) { RoutedEvent = UIElement.MouseWheelEvent });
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
        Resources["PopupGlass"] = Resources["PopupSurface"];
        Resources["PopupTint"] = Brush(dark ? "#B8171717" : "#4DFFFFFF");
        Resources["PopupIcon"] = highContrast ? SystemColors.WindowTextBrush : Brush(dark ? "#CCCCCC" : "#666666");
        Resources["PopupDanger"] = highContrast ? SystemColors.WindowTextBrush : Brush(dark ? "#FF8989" : "#B91C1C");
        Resources["PopupPriorityIcon"] = highContrast ? SystemColors.WindowTextBrush : Brush(dark ? "#F5A524" : "#92400E");
        Resources["PopupPrioritySurface"] = highContrast ? SystemColors.WindowBrush : Brush(dark ? "#2D2305" : "#FFF6DF");
        var accent = Brush(ClientActionColors.Green);
        Resources["PopupAccent"] = highContrast ? SystemColors.WindowTextBrush : Brush("#A6A6A6");
        Resources["PopupAction"] = highContrast ? SystemColors.HighlightBrush : accent;
        Resources["PopupActionHover"] = highContrast ? SystemColors.HighlightBrush : Brush(ClientActionColors.GreenHover);
        Resources["PopupActionFocus"] = highContrast ? SystemColors.WindowTextBrush : Brush(dark ? "#F4FAF7" : "#174D3D");
        Resources["PopupActionText"] = highContrast ? SystemColors.HighlightTextBrush : Brush("#FFFFFF");
    }

    private static SolidColorBrush Brush(string hex)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        brush.Freeze();
        return brush;
    }

    internal void ShowCloseError()
    {
        PopupError.Visibility = Visibility.Visible;
        PositionAtMonitorCorner();
    }

    internal void CloseFromOwner()
    {
        closingFromOwner = true;
        Close();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        e.Cancel = !closingFromOwner;
    }

    private void DismissClick(object sender, RoutedEventArgs args)
    {
        PopupError.Visibility = Visibility.Collapsed;
        PositionAtMonitorCorner();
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
        Icon = NotificationIcon.For(message);
        var detail = message.Popup;
        var title = detail?.Title ?? message.Title;
        Id = message.Id;
        Title = string.IsNullOrWhiteSpace(title) ? "UPLM 新消息" : title;
        Important = detail?.Important == true;
        Emphasis = detail?.Emphasis ?? "";
        Requirement = detail?.Requirement ?? message.Content;
        Fields = detail?.Fields ?? Array.Empty<DesktopReminderPopupField>();
        ViewLabel = string.IsNullOrWhiteSpace(detail?.ViewLabel) ? "查看详情" : detail!.ViewLabel;
        Status = !string.IsNullOrEmpty(message.ResolvedAt) ? "已处理" : !string.IsNullOrEmpty(message.ReadAt) ? "已读" : "";
    }

    public string Id { get; }
    public NotificationIcon Icon { get; }
    public string Title { get; }
    public bool Important { get; }
    public string Emphasis { get; }
    public bool HasEmphasis => !string.IsNullOrWhiteSpace(Emphasis);
    public string Requirement { get; }
    public bool HasRequirement => HasEmphasis || !string.IsNullOrWhiteSpace(Requirement);
    public DesktopReminderPopupField[] Fields { get; }
    public bool HasFields => Fields.Length > 0;
    public string ViewLabel { get; }
    public string Status { get; }
    public bool HasStatus => Status.Length > 0;
}
