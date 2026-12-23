using System;
using System.ComponentModel;
using System.Drawing;
using System.Windows.Threading;
using System.Threading.Tasks;
using System.Windows;
using Microsoft.Web.WebView2.Core;

namespace Upton.Pdm.Desktop;

public partial class ReviewOverlayWindow : Window
{
    private readonly CoreWebView2Environment environment;
    private readonly string uiFolder;
    private readonly string localUiHostName;
    private string? serverUiBaseUrl;
    private string configurationVersion = string.Empty;
    private readonly DispatcherTimer retry = new();
    private int failures;
    private ulong latestNavigation;
    private Task? initializationTask;
    private string? pendingStateJson;
    private bool navigationReady;
    private bool allowClose;
    private readonly Action<CoreWebView2>? configureRequests;

    public ReviewOverlayWindow(Window owner, CoreWebView2Environment environment, string uiFolder,
        string? serverUiBaseUrl = null, string configurationVersion = "", Action<CoreWebView2>? configureRequests = null,
        string localUiHostName = MainWindow.UiHostName)
    {
        InitializeComponent();
        Owner = owner;
        this.environment = environment;
        this.uiFolder = uiFolder;
        this.localUiHostName = localUiHostName;
        retry.Tick += (_, _) => Navigate();
        this.serverUiBaseUrl = serverUiBaseUrl;
        this.configurationVersion = configurationVersion;
        this.configureRequests = configureRequests;
        ReviewView.DefaultBackgroundColor = Color.Transparent;
        Activated += (_, _) => ActivityChanged?.Invoke();
        Deactivated += (_, _) => ActivityChanged?.Invoke();
        Closing += OnClosing;
    }

    public event Action<string>? MessageReceived;
    public event Action? ActivityChanged;

    public Task InitializeAsync() => initializationTask ??= InitializeCoreAsync();

    /// <summary>主界面建立连接时，审核浮层使用同一版本。</summary>
    public void UseConfiguration(string? uiBaseUrl, string version)
    {
        if (string.Equals(serverUiBaseUrl, uiBaseUrl, StringComparison.OrdinalIgnoreCase)
            && string.Equals(configurationVersion, version, StringComparison.Ordinal))
        {
            return;
        }
        serverUiBaseUrl = uiBaseUrl;
        configurationVersion = version ?? string.Empty;
        pendingStateJson = null;
        failures = 0;
        retry.Stop();
        if (initializationTask is null) return;
        _ = ReloadAsync();
    }

    private async Task ReloadAsync()
    {
        await InitializeAsync();
        Navigate();
    }

    private void Navigate()
    {
        retry.Stop();
        if (allowClose || string.IsNullOrWhiteSpace(serverUiBaseUrl)) return;
        navigationReady = false;
        ReviewView.CoreWebView2.Navigate(ServerUiRecovery.Address(serverUiBaseUrl!, configurationVersion, "review-overlay.html"));
    }

    public async Task PublishStateAsync(string stateJson)
    {
        pendingStateJson = stateJson;
        await InitializeAsync();
        if (!navigationReady || ReviewView.CoreWebView2 == null) return;
        ReviewView.CoreWebView2.PostWebMessageAsJson(pendingStateJson);
    }

    public void ShowAt(double left, double top, double width, double height)
    {
        Left = left;
        Top = top;
        Width = width;
        Height = height;
        ReviewView.Visibility = Visibility.Visible;
        ReviewView.IsHitTestVisible = true;
        if (!IsVisible)
        {
            Show();
            if (failures > 0) Navigate();
        }
        _ = InitializeAsync();
    }

    public void HideOverlay()
    {
        retry.Stop();
        ReviewView.IsHitTestVisible = false;
        ReviewView.Visibility = Visibility.Collapsed;
        if (IsVisible) Hide();
    }

    public void Shutdown()
    {
        retry.Stop();
        allowClose = true;
        Close();
    }

    private async Task InitializeCoreAsync()
    {
        await ReviewView.EnsureCoreWebView2Async(environment);
        if (configureRequests != null) configureRequests(ReviewView.CoreWebView2);
        else ReviewView.CoreWebView2.SetVirtualHostNameToFolderMapping(localUiHostName, uiFolder, CoreWebView2HostResourceAccessKind.DenyCors);
        ReviewView.CoreWebView2.WebMessageReceived += (_, eventArgs) => MessageReceived?.Invoke(eventArgs.WebMessageAsJson);
        ReviewView.NavigationStarting += (_, args) => latestNavigation = args.NavigationId;
        ReviewView.NavigationCompleted += (_, eventArgs) =>
        {
            if (allowClose || eventArgs.NavigationId != latestNavigation) return;
            navigationReady = ServerUiRecovery.Succeeded(eventArgs.IsSuccess, eventArgs.HttpStatusCode);
            if (!navigationReady)
            {
                retry.Interval = ServerUiRecovery.Delay(++failures);
                if (IsVisible) retry.Start();
                return;
            }
            failures = 0;
            if (pendingStateJson != null)
            {
                ReviewView.CoreWebView2.PostWebMessageAsJson(pendingStateJson);
            }
        };
        Navigate();
    }

    private void OnClosing(object? sender, CancelEventArgs eventArgs)
    {
        if (allowClose) return;
        eventArgs.Cancel = true;
        HideOverlay();
    }
}
