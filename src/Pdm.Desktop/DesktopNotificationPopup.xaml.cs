using System;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using WinForms = System.Windows.Forms;

namespace Upton.Pdm.Desktop;

public partial class DesktopNotificationPopup : Window
{
    private readonly DispatcherTimer dismissTimer = new(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(8) };

    public DesktopNotificationPopup(string title, string content, int remaining)
    {
        InitializeComponent();
        MessageTitle.Text = string.IsNullOrWhiteSpace(title) ? "UPLM 新消息" : title;
        MessageContent.Text = content;
        RemainingMessages.Text = remaining > 0 ? $"另有 {remaining} 条消息" : "";
        dismissTimer.Tick += (_, _) => Close();
        MouseEnter += (_, _) => dismissTimer.Stop();
        MouseLeave += (_, _) => ResumeDismissTimer();
        IsKeyboardFocusWithinChanged += (_, _) => ResumeDismissTimer();
        Closed += (_, _) => dismissTimer.Stop();
    }

    public event EventHandler? ViewRequested;

    public void ShowOnMonitor(Window mainWindow)
    {
        var ownerHandle = new WindowInteropHelper(mainWindow).Handle;
        var workArea = WinForms.Screen.FromHandle(ownerHandle).WorkingArea;
        var transform = HwndSource.FromHwnd(ownerHandle)?.CompositionTarget?.TransformFromDevice ?? Matrix.Identity;
        var bottomRight = transform.Transform(new System.Windows.Point(workArea.Right, workArea.Bottom));
        Left = bottomRight.X - Width - 12;
        Top = bottomRight.Y - Height - 12;
        Show();
        ResumeDismissTimer();
    }

    private void ResumeDismissTimer()
    {
        dismissTimer.Stop();
        if (IsVisible && !IsMouseOver && !IsKeyboardFocusWithin) dismissTimer.Start();
    }

    private void DismissClick(object sender, RoutedEventArgs args) => Close();

    private void ViewClick(object sender, RoutedEventArgs args) => ViewRequested?.Invoke(this, EventArgs.Empty);
}
