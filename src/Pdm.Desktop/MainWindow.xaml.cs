using System;
using System.Collections;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using Microsoft.Win32;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using Microsoft.Web.WebView2.Core;
using Upton.Pdm.ClientShared;
using Upton.Pdm.LocalSettings;
using Upton.Pdm.Protocol;
using Upton.Pdm.SolidWorks;
using WinForms = System.Windows.Forms;
using WpfMessageBox = System.Windows.MessageBox;

namespace Upton.Pdm.Desktop;

public partial class MainWindow : Window
{
    internal const string UiHostName = PlmHttpContract.UiHost;
    private static readonly string[] ForwardedApiHeaders =
    {
        "Accept", "Authorization", "X-Company-Id", PlmHttpContract.RequestIdHeader, PlmHttpContract.LegacyRequestIdHeader,
        PlmHttpContract.DocumentViewHeader, PlmHttpContract.LegacyDocumentViewHeader,
        PlmHttpContract.FolderIdHeader, PlmHttpContract.LegacyFolderIdHeader,
        PlmHttpContract.NameplateViewHeader, PlmHttpContract.LegacyNameplateViewHeader
    };
    private const int WindowMessageSystemCommand = 0x0112;
    private const int MenuExit = 0x1FE0;
    private const int MenuServerSettings = 0x1FD0;
    private const int MenuClientUpdates = 0x1FC0;
    private const uint MenuString = 0x0000;
    private const uint MenuSeparator = 0x0800;
    private readonly string[] startupArgs = Environment.GetCommandLineArgs().Skip(1).ToArray();
    private readonly bool startedWithWindows = Environment.GetCommandLineArgs().Any(argument => string.Equals(argument, "--startup", StringComparison.OrdinalIgnoreCase));
    private readonly HttpClient apiClient = new(new ClientDiagnosticHandler(new HttpClientHandler { MaxConnectionsPerServer = 8 })) { Timeout = TimeSpan.FromMinutes(5) };
    private readonly CancellationTokenSource bootstrapLifetime = new();
    private readonly SolidWorksOpenBridge solidWorksBridge = new();
    private readonly LightweightPreviewProvider lightweightPreviewProvider = new(20);
    private readonly SemaphoreSlim lightweightPreviewGate = new(1, 1);
    // 设计树缩略图：同一份本地只读缓存缩略图，按小尺寸生成并缓存，限制并发避免一次刷 50 行卡顿。
    private readonly LightweightPreviewProvider treeThumbnailProvider = new(512);
    private readonly SemaphoreSlim treeThumbnailGate = new(2, 2);
    private readonly SemaphoreSlim previewOpenGate = new(1, 1);
    private CancellationTokenSource? previewRequestCancellation;
    private string previewMarkupFingerprint = string.Empty;
    private string accessToken = string.Empty;
    private string activeCompanyId = string.Empty;
    private string currentTheme = "a";
    private ThreadedEDrawingsPreview? embeddedPreview;
    private PreviewHostBounds? previewBounds;
    private PreviewHostBounds? reviewOverlayBounds;
    private ReviewOverlayWindow? reviewOverlay;
    private bool reviewOverlayVisible;
    private bool reviewOverlaySuspended;
    private bool previewDocumentReady;
    private bool previewHostSuspended;
    private bool previewNativeOpening;
    private bool previewClosePending;
    private int previewRequestGeneration;
    private Guid? previewDocumentId;
    private Guid? previewVersionId;
    private Guid? previewRequestedDocumentId;
    private string previewMarkupDirectory = string.Empty;
    private int previewMarkupSaveActive;
    private HwndSource? windowSource;
    private IntPtr systemMenu;
    private bool startWithWindows;
    private bool allowClose;
    private bool trayHintShown;
    private bool interactiveSurfacesSuspended;
    private WinForms.NotifyIcon? trayIcon;
    private string[]? pendingExternalRequestArgs;
    private bool workspaceNavigationReady;
    private string localUiHostName = UiHostName;
    private bool hideAfterStartupNavigation;
    private ClientBootstrapConfiguration bootstrapConfiguration = new();
    private ClientBootstrapConfiguration? updateConfiguration;
    private bool usingServerUi;
    private CancellationTokenSource? connectionAttempt;
    private int connectionFailures;
    private ulong latestNavigation;
    private bool showingServerSettings;
    private WorkspaceStateRequestContext? workspaceStateRequest;
    private WorkspaceLocalStateSnapshot? workspaceStateSnapshot;
    private FileSystemWatcher? workspaceWatcher;
    private System.Threading.Timer? workspaceRefreshTimer;
    private int workspaceStateGeneration;
    private readonly Dictionary<string, (string Fingerprint, DateTime NextAttempt)> workspaceVerificationAttempts = new();
    private readonly SemaphoreSlim workspaceVerificationGate = new(1, 1);
    private string workspaceVerificationToken = string.Empty;
    private string workspaceVerificationScope = string.Empty;
    private int lightweightPreviewGeneration;
    private Guid? selectedDocumentId;

    public MainWindow()
    {
        InitializeComponent();
        reviewSheetTimer.Tick += (_, _) => _ = PublishReviewSheetAsync();
        SourceInitialized += OnSourceInitialized;
        Loaded += OnLoaded;
        SizeChanged += (_, _) => { UpdateMaximizedContentBounds(); ApplyPreviewSurfaces(); };
        LocationChanged += (_, _) => { UpdateMaximizedContentBounds(); ApplyPreviewSurfaces(); };
        StateChanged += OnWindowStateChanged;
        Activated += OnWindowActivated;
        // eDrawings opens native markup editors that temporarily deactivate this WPF window.
        // Keep the embedded ActiveX preview mounted while those editors are active.
        Deactivated += (_, _) => Dispatcher.BeginInvoke(new Action(ApplyReviewOverlayBounds));
        Closing += OnClosing;
        Closed += OnClosed;
        System.Windows.Application.Current.SessionEnding += OnSessionEnding;

        // A collapsed WebView2 cannot reliably initialize its composition surface.
        // Keep it active while minimized, then move the ready client to the tray.
        hideAfterStartupNavigation = startedWithWindows;
        if (hideAfterStartupNavigation)
        {
            ShowInTaskbar = false;
            WindowState = WindowState.Minimized;
        }
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        try
        {
            bootstrapConfiguration = ClientBootstrapLoader.LoadLocalConfiguration();
            await InitializeWorkspaceAsync();
            _ = MonitorBootstrapAsync();
        }
        catch (Exception exception)
        {
            AppendClientDiagnostic($"客户端启动失败：{exception}");
            ReportDesktopStartup(false);
            LoadingPanel.Visibility = Visibility.Collapsed;
            if (hideAfterStartupNavigation)
            {
                RestoreFromNotificationArea();
            }
            WpfMessageBox.Show(
                this,
                "PLM 客户端启动失败，请检查客户端安装和浏览器运行环境后重试。",
                "UPLM",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
    }

    private async Task InitializeWorkspaceAsync()
    {
        var uiFolder = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "ui");
        var profile = Path.Combine(ClientUpdateState.StateRoot(ClientUpdateState.Desktop, DesktopTarget), "webview2");
        var legacyProfile = Path.Combine(DesktopTarget, "Upton.Pdm.Desktop.exe.WebView2");
        localUiHostName = ResolveLocalUiHost(profile, legacyProfile);
        if (!Directory.Exists(profile) && Directory.Exists(legacyProfile))
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(profile)!);
                Directory.Move(legacyProfile, profile);
            }
            catch (IOException) { profile = legacyProfile; }
            catch (UnauthorizedAccessException) { profile = legacyProfile; }
        }
        var environment = await CoreWebView2Environment.CreateAsync(userDataFolder: profile);
        await WorkspaceView.EnsureCoreWebView2Async(environment);
        ConfigureLocalUiRequests(WorkspaceView.CoreWebView2, uiFolder);
        WorkspaceView.CoreWebView2.WebMessageReceived += OnWebMessageReceived;
        WorkspaceView.NavigationStarting += (_, args) =>
        {
            latestNavigation = args.NavigationId;
            previewBounds = null;
            reviewOverlayBounds = null;
            reviewOverlayVisible = false;
            HideEmbeddedPreview(true);
            HideReviewOverlay();
        };
        WorkspaceView.NavigationCompleted += async (_, args) =>
        {
            if (bootstrapLifetime.IsCancellationRequested || args.NavigationId != latestNavigation) return;
            if (!ServerUiRecovery.Succeeded(args.IsSuccess, args.HttpStatusCode))
            {
                AppendClientDiagnostic($"界面加载失败：{args.WebErrorStatus} HTTP={args.HttpStatusCode} ui={WorkspaceView.Source}");
                if (showingServerSettings)
                {
                    showingServerSettings = false;
                    RestoreFromNotificationArea();
                    WpfMessageBox.Show(this, "无法打开服务器设置，请检查客户端安装。", "UPLM");
                }
                connectionFailures++;
                await ConnectWorkspaceAsync();
                return;
            }
            LoadingPanel.Visibility = Visibility.Collapsed;
            if (showingServerSettings) return;
            if (usingServerUi)
            {
                workspaceNavigationReady = true;
                connectionFailures = 0;
                ReportDesktopStartup(true);
                AppendClientDiagnostic($"服务器界面加载完成：url={WorkspaceView.Source} configuration={bootstrapConfiguration.ConfigurationVersion}");
                if (hideAfterStartupNavigation)
                {
                    hideAfterStartupNavigation = false;
                    HideToNotificationArea();
                }
                var externalArgs = DesktopExternalRequestStore.ReadAndDelete();
                var requestArgs = pendingExternalRequestArgs ?? (externalArgs.Length > 0 ? externalArgs : startupArgs);
                pendingExternalRequestArgs = null;
                await DispatchLaunchRequestAsync(requestArgs);
            }
            _ = PublishSolidWorksCapabilityAsync();
            _ = PublishClientVersionAsync();
        };
        reviewOverlay = new ReviewOverlayWindow(this, WorkspaceView.CoreWebView2.Environment, uiFolder,
            bootstrapConfiguration.UiBaseUrl, bootstrapConfiguration.ConfigurationVersion, core => ConfigureLocalUiRequests(core, uiFolder), localUiHostName);
        reviewOverlay.MessageReceived += OnReviewOverlayMessageReceived;
        reviewOverlay.ActivityChanged += ApplyPreviewSurfaces;
        await ConnectWorkspaceAsync();
    }

    private void OnConnectionSettingsClick(object sender, RoutedEventArgs e) => ShowServerSettings();

    private async Task ConnectWorkspaceAsync()
    {
        workspaceNavigationReady = false;
        usingServerUi = false;
        LoadingPanel.Visibility = Visibility.Visible;
        connectionAttempt?.Cancel();
        using var attempt = CancellationTokenSource.CreateLinkedTokenSource(bootstrapLifetime.Token);
        connectionAttempt = attempt;
        try
        {
            await ServerUiRecovery.ConnectAsync(connectionFailures, attempt.Token,
                token => ClientBootstrapLoader.LoadAsync(token, allowCache: false),
                latest =>
                {
                    if (!NavigateToServerUi(latest))
                        throw new InvalidOperationException("服务器界面地址无效。");
                },
                (failures, error) =>
                {
                    connectionFailures = failures;
                    AppendClientDiagnostic($"服务器界面连接失败：第{failures}次 {error.GetType().Name} {error.Message}");
                },
                (delay, token) =>
                {
                    LoadingStatus.Text = "暂时无法加载服务器界面，正在自动重试…";
                    ConnectionSettings.Visibility = Visibility.Visible;
                    return Task.Delay(delay, token);
                });
        }
        catch (OperationCanceledException) when (attempt.IsCancellationRequested) { }
        finally
        {
            if (connectionAttempt == attempt) connectionAttempt = null;
        }
    }

    private async Task MonitorBootstrapAsync()
    {
        while (!bootstrapLifetime.IsCancellationRequested)
        {
            try
            {
                var pollSeconds = (updateConfiguration ?? bootstrapConfiguration).PollSeconds;
                await Task.Delay(TimeSpan.FromSeconds(Math.Max(5, pollSeconds)), bootstrapLifetime.Token);
                if (!workspaceNavigationReady || showingServerSettings) continue;
                var requestedServerAddress = ClientBootstrapLoader.GetServerAddress();
                var latest = await ClientBootstrapLoader.LoadAsync(bootstrapLifetime.Token, allowCache: false);
                if (!workspaceNavigationReady || showingServerSettings || bootstrapLifetime.IsCancellationRequested) continue;
                if (!string.Equals(requestedServerAddress, ClientBootstrapLoader.GetServerAddress(), StringComparison.OrdinalIgnoreCase)) continue;
                // 后台只检查和暂存更新。当前界面及业务接口地址沿用本次连接的配置。
                updateConfiguration = latest;

                try
                {
                    // 后台下载，等客户端正常退出后由独立更新器安装。
                    await Task.Run(() => QueueClientUpdates(latest, true), bootstrapLifetime.Token);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (Exception exception)
                {
                    AppendClientDiagnostic($"后台更新包处理失败：{exception.GetType().Name}: {exception.Message}");
                }
            }
            catch (OperationCanceledException) when (bootstrapLifetime.IsCancellationRequested)
            {
                return;
            }
            catch
            {
                // Keep the current cached configuration and retry on the next interval.
            }
        }
    }

    private bool NavigateToServerUi(ClientBootstrapConfiguration latest)
    {
        if (WorkspaceView.CoreWebView2 == null || !Uri.TryCreate(latest.UiBaseUrl, UriKind.Absolute, out var uiUrl)
            || (uiUrl.Scheme != Uri.UriSchemeHttp && uiUrl.Scheme != Uri.UriSchemeHttps))
        {
            return false;
        }

        usingServerUi = true;
        workspaceNavigationReady = false;
        bootstrapConfiguration = latest;
        updateConfiguration = latest;
        // 同一地址失败后再次赋值 Source 不一定触发导航。
        latestNavigation = 0;
        WorkspaceView.CoreWebView2.Navigate(ServerUiRecovery.Address(uiUrl.AbsoluteUri, latest.ConfigurationVersion));
        // 同一次连接中，主界面与审核浮层使用同一个服务器版本。
        reviewOverlay?.UseConfiguration(latest.UiBaseUrl, latest.ConfigurationVersion);
        return true;
    }

    private static void AppendClientDiagnostic(string message)
    {
        message = ClientLogRedaction.Clean(message);
        ClientDiagnostics.Record(message.Contains("失败") ? "error" : "runtime", "客户端", message);
        try
        {
            var directory = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "UPTON",
                "PLM",
                "Logs");
            Directory.CreateDirectory(directory);
            File.AppendAllText(
                Path.Combine(directory, "client-bootstrap.log"),
                $"{DateTimeOffset.Now:O} | {message}{Environment.NewLine}",
                Encoding.UTF8);
        }
        catch
        {
            // Diagnostics must never prevent client startup or the UI refresh.
        }
    }

    private static string ResolveLocalUiHost(string profile, string legacyProfile)
    {
        // WebView2's local storage is bound to its exact origin. An existing
        // profile continues to open its old origin, while new profiles use PLM.
        var stateDirectory = Path.GetDirectoryName(profile)!;
        var marker = Path.Combine(stateDirectory, "appassets-virtual-host");
        try
        {
            if (File.Exists(marker) && File.ReadAllText(marker) == UiHostName) return UiHostName;
            if (Directory.Exists(profile) || Directory.Exists(legacyProfile)) return PlmHttpContract.LegacyUiHost;
            Directory.CreateDirectory(stateDirectory);
            File.WriteAllText(marker, UiHostName);
            return UiHostName;
        }
        catch (IOException) { return PlmHttpContract.LegacyUiHost; }
        catch (UnauthorizedAccessException) { return PlmHttpContract.LegacyUiHost; }
    }

    private void ConfigureLocalUiRequests(CoreWebView2 webView, string uiFolder)
    {
        webView.DownloadStarting += OnDownloadStarting;
        webView.AddWebResourceRequestedFilter("*://*/api/*", CoreWebView2WebResourceContext.All);
        webView.WebResourceRequested += (_, args) =>
        {
            var uri = new Uri(args.Request.Uri);
            var api = new Uri(bootstrapConfiguration.ApiBaseUrl);
            if (!uri.AbsolutePath.StartsWith("/api/", StringComparison.OrdinalIgnoreCase)
                || (!string.Equals(uri.Authority, api.Authority, StringComparison.OrdinalIgnoreCase) && !string.Equals(uri.Host, localUiHostName, StringComparison.OrdinalIgnoreCase))) return;
            var authorization = args.Request.Headers.Contains("Authorization") ? args.Request.Headers.GetHeader("Authorization") : "";
            var proof = ClientDeviceIdentity.Headers(args.Request.Method, uri, authorization);
            args.Request.Headers.SetHeader("X-UPLM-Device", proof.Item1);
            args.Request.Headers.SetHeader("X-UPLM-Proof", proof.Item2);
        };
        // Virtual-host folder mapping bypasses WebResourceRequested, so serve both
        // bundled assets and API requests through the same intercepted origin.
        webView.AddWebResourceRequestedFilter($"https://{localUiHostName}/*", CoreWebView2WebResourceContext.All);
        webView.WebResourceRequested += (_, args) =>
        {
            var requestUri = new Uri(args.Request.Uri);
            if (!string.Equals(requestUri.Host, localUiHostName, StringComparison.OrdinalIgnoreCase)) return;
            if (requestUri.AbsolutePath.StartsWith("/api/", StringComparison.OrdinalIgnoreCase)
                || string.Equals(requestUri.AbsolutePath, "/health", StringComparison.OrdinalIgnoreCase)
                || string.Equals(requestUri.AbsolutePath, "/client-bootstrap.json", StringComparison.OrdinalIgnoreCase))
            {
                ProxyLocalApiRequest(webView, args);
            }
            else
            {
                ServeLocalUiAsset(webView, args, requestUri, uiFolder);
            }
        };
    }

    private static void ServeLocalUiAsset(CoreWebView2 webView, CoreWebView2WebResourceRequestedEventArgs args, Uri requestUri, string uiFolder)
    {
        var root = Path.GetFullPath(uiFolder).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var relativePath = Uri.UnescapeDataString(requestUri.AbsolutePath).TrimStart('/').Replace('/', Path.DirectorySeparatorChar);
        if (string.IsNullOrEmpty(relativePath)) relativePath = "index.html";
        var filePath = Path.GetFullPath(Path.Combine(root, relativePath));
        if (!filePath.StartsWith(root, StringComparison.OrdinalIgnoreCase) || !File.Exists(filePath))
        {
            args.Response = webView.Environment.CreateWebResourceResponse(new MemoryStream(), 404, "Not Found", "Cache-Control: no-store");
            return;
        }

        var extension = Path.GetExtension(filePath).ToLowerInvariant();
        var contentType = extension switch
        {
            ".js" or ".mjs" => "text/javascript",
            ".wasm" => "application/wasm",
            ".json" => "application/json",
            _ => System.Web.MimeMapping.GetMimeMapping(filePath)
        };
        var stream = new MemoryStream(File.ReadAllBytes(filePath), writable: false);
        args.Response = webView.Environment.CreateWebResourceResponse(stream, 200, "OK", $"Content-Type: {contentType}\r\nCache-Control: no-store");
    }

    private void ProxyLocalApiRequest(CoreWebView2 webView, CoreWebView2WebResourceRequestedEventArgs args)
    {
        var requestUri = new Uri(args.Request.Uri);
        if (!string.Equals(requestUri.Host, localUiHostName, StringComparison.OrdinalIgnoreCase)) return;

        try
        {
            var targetUri = new Uri(new Uri(bootstrapConfiguration.ApiBaseUrl), requestUri.PathAndQuery.TrimStart('/'));
            using (var request = new HttpRequestMessage(new HttpMethod(args.Request.Method), targetUri))
            {
                foreach (var name in ForwardedApiHeaders)
                {
                    if (!args.Request.Headers.Contains(name)) continue;
                    var value = args.Request.Headers.GetHeader(name);
                    if (!string.IsNullOrWhiteSpace(value)) request.Headers.TryAddWithoutValidation(name, value);
                }

                if (args.Request.Content != null)
                {
                    request.Content = new StreamContent(args.Request.Content);
                    try
                    {
                        var contentType = args.Request.Headers.GetHeader("Content-Type");
                        if (!string.IsNullOrWhiteSpace(contentType)) request.Content.Headers.TryAddWithoutValidation("Content-Type", contentType);
                    }
                    catch
                    {
                        // Requests without a content type are valid.
                    }
                }

                using (var response = apiClient.SendAsync(request).GetAwaiter().GetResult())
                {
                    var body = new MemoryStream();
                    response.Content.CopyToAsync(body).GetAwaiter().GetResult();
                    body.Position = 0;
                    var contentType = response.Content.Headers.ContentType?.ToString() ?? "application/octet-stream";
                    args.Response = webView.Environment.CreateWebResourceResponse(
                        body,
                        (int)response.StatusCode,
                        response.ReasonPhrase ?? string.Empty,
                        $"Content-Type: {contentType}\r\nCache-Control: no-store");
                }
            }
        }
        catch (Exception exception)
        {
            AppendClientDiagnostic($"客户端 API 代理连接失败：api={bootstrapConfiguration.ApiBaseUrl} path={requestUri.AbsolutePath} error={exception.GetType().Name}: {exception.Message}");
            var body = new MemoryStream(Encoding.UTF8.GetBytes($"{{\"message\":\"客户端无法连接服务器：{exception.Message.Replace("\\\"", "'")}\"}}"));
            args.Response = webView.Environment.CreateWebResourceResponse(body, 502, "UPLM API proxy failed", "Content-Type: application/json\r\nCache-Control: no-store");
        }
    }

    private static string ResolveSolidWorksAddinDirectory()
    {
        try
        {
            using var registration = Registry.ClassesRoot.OpenSubKey(@"CLSID\" + ClientUpdateState.AddinGuid + @"\InprocServer32");
            if (Uri.TryCreate(registration?.GetValue("CodeBase") as string, UriKind.Absolute, out var codeBase)
                && codeBase.IsFile
                && string.Equals(Path.GetFileName(codeBase.LocalPath), ClientUpdateState.ProgramName(ClientUpdateState.Addin), StringComparison.OrdinalIgnoreCase))
            {
                var registered = Path.GetDirectoryName(codeBase.LocalPath);
                if (!string.IsNullOrWhiteSpace(registered)) return registered;
            }
            using (var uninstallKey = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\UPLMClient"))
            {
                var installRoot = uninstallKey?.GetValue("InstallLocation") as string;
                var addinDirectory = string.IsNullOrWhiteSpace(installRoot)
                    ? string.Empty
                    : Path.Combine(installRoot, "solidworks-addin");
                if (File.Exists(Path.Combine(addinDirectory, "Upton.Pdm.SolidWorks.Addin.dll"))) return addinDirectory;
            }
        }
        catch
        {
            // Use the historic per-user location below when the registry cannot be read.
        }

        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "UPLM",
            "solidworks-addin");
    }

    private static string Serialize(object value) => new JavaScriptSerializer().Serialize(value);

    private async Task DispatchLaunchRequestAsync(IReadOnlyList<string> arguments)
    {
        if (WorkspaceView.CoreWebView2 == null || arguments == null || arguments.Count == 0) return;

        var handoffArgumentIndex = FindArgument(arguments, "--auth-handoff");
        if (handoffArgumentIndex >= 0
            && handoffArgumentIndex + 1 < arguments.Count
            && DesktopAuthHandoffStore.TryConsume(arguments[handoffArgumentIndex + 1], out var sessionJson))
        {
            var session = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(sessionJson);
            session["desktopHandoff"] = true;
            pendingExternalRequestArgs = arguments
                .Where((_, index) => index != handoffArgumentIndex && index != handoffArgumentIndex + 1)
                .ToArray();
            var keys = new[] { PlmHttpContract.SessionStorageKey, PlmHttpContract.LegacySessionStorageKey };
            var handoffScript = $"const session = JSON.stringify({Serialize(session)}); for (const key of {Serialize(keys)}) {{ window.localStorage.setItem(key, session); window.sessionStorage.removeItem(key); }} window.location.reload();";
            await WorkspaceView.CoreWebView2.ExecuteScriptAsync(handoffScript);
            return;
        }

        if (arguments.Count >= 4 && string.Equals(arguments[0], "--compare", StringComparison.OrdinalIgnoreCase))
        {
            var compareScript = $"window.dispatchEvent(new CustomEvent('pdm-open-version-compare', {{ detail: {{ documentId: {Serialize(arguments[1])}, leftVersionId: {Serialize(arguments[2])}, rightVersionId: {Serialize(arguments[3])} }} }}));";
            await WorkspaceView.CoreWebView2.ExecuteScriptAsync(compareScript);
            return;
        }

        var projectArgumentIndex = FindArgument(arguments, "--project");
        if (projectArgumentIndex < 0
            || projectArgumentIndex + 1 >= arguments.Count
            || !Guid.TryParse(arguments[projectArgumentIndex + 1], out var projectId))
        {
            return;
        }

        var tab = "documents";
        var tabArgumentIndex = FindArgument(arguments, "--tab");
        if (tabArgumentIndex >= 0 && tabArgumentIndex + 1 < arguments.Count)
        {
            tab = arguments[tabArgumentIndex + 1];
        }

        var projectScript = $"window.dispatchEvent(new CustomEvent('pdm-open-project', {{ detail: {{ projectId: {Serialize(projectId.ToString("D"))}, tab: {Serialize(tab)} }} }}));";
        await WorkspaceView.CoreWebView2.ExecuteScriptAsync(projectScript);
    }

    private static int FindArgument(IReadOnlyList<string> arguments, string name)
    {
        for (var index = 0; index < arguments.Count; index++)
        {
            if (string.Equals(arguments[index], name, StringComparison.OrdinalIgnoreCase)) return index;
        }
        return -1;
    }

    private void OnWebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        var serializer = new JavaScriptSerializer();
        var message = serializer.Deserialize<Dictionary<string, object>>(e.WebMessageAsJson);
        if (message == null || !message.TryGetValue("type", out var typeValue))
        {
            return;
        }

        var type = typeValue as string;
        if (TryRecordUiDiagnostic(type, message)) return;
        if (type == "credentials-request")
        {
            _ = PublishRememberedCredentialsAsync();
            return;
        }

        if (type == "desktop-settings-request")
        {
            _ = PublishDesktopSettingsAsync();
            return;
        }

        if (type == "client-version-request")
        {
            var usesPlmEvent = message.TryGetValue("payload", out var eventName)
                && eventName as string == PlmHttpContract.ClientVersionEvent;
            _ = PublishClientVersionAsync(usesPlmEvent ? PlmHttpContract.ClientVersionEvent : PlmHttpContract.LegacyClientVersionEvent);
            return;
        }

        if (type == "workspace-maintenance-request")
        {
            _ = PublishWorkspaceMaintenanceAsync();
            return;
        }

        if (type == "workspace-cache-clean")
        {
            ClearReusableWorkspaceCache();
            return;
        }

        if (type == "workspace-local-state-request"
            && message.TryGetValue("payload", out var workspacePayloadValue)
            && workspacePayloadValue is Dictionary<string, object> workspacePayload)
        {
            if (TryReadWorkspaceStateRequest(workspacePayload, out var request))
            {
                workspaceStateRequest = request;
                ConfigureWorkspaceWatcher(request);
                _ = PublishWorkspaceLocalStateAsync(request);
            }
            return;
        }

        if (type == "workspace-open-folder"
            && message.TryGetValue("payload", out var folderPayloadValue)
            && folderPayloadValue is Dictionary<string, object> folderPayload)
        {
            OpenWorkspaceFolder(folderPayload);
            return;
        }

        if (type == "theme-change" && TryReadPayloadString(message, "theme", out var requestedTheme))
        {
            currentTheme = requestedTheme is "c" or "p" or "o" or "g" ? requestedTheme : "a";
            embeddedPreview?.ApplyTheme(currentTheme);
            return;
        }

        if (type == "workspace-folder-browse")
        {
            BrowseWorkspaceRoot();
            return;
        }

        if (type == "desktop-settings-save"
            && message.TryGetValue("payload", out var desktopSettingsPayloadValue)
            && desktopSettingsPayloadValue is Dictionary<string, object> desktopSettingsPayload)
        {
            if (desktopSettingsPayload.TryGetValue("serverAddress", out var serverAddressValue)
                && serverAddressValue is string requestedServerAddress)
            {
                _ = UpdateServerAddressAsync(requestedServerAddress);
            }
            if (desktopSettingsPayload.TryGetValue("startWithWindows", out var startWithWindowsValue)
                && startWithWindowsValue is bool requestedStartWithWindows)
            {
                UpdateStartWithWindows(requestedStartWithWindows);
            }
            if (desktopSettingsPayload.TryGetValue("workspaceRoot", out var workspaceRootValue)
                && workspaceRootValue is string requestedWorkspaceRoot)
            {
                UpdateWorkspaceRoot(requestedWorkspaceRoot);
            }
            return;
        }

        if (type == "credentials-save" && TryReadCredentials(message, out var username, out var password))
        {
            TryUpdateRememberedCredentials(() => RememberedCredentialsStore.SaveCredentials(username, password));
            return;
        }

        if (type == "credentials-clear")
        {
            TryUpdateRememberedCredentials(RememberedCredentialsStore.Clear);
            return;
        }

        if (type == "notification-inbox-observed")
        {
            ObserveForegroundReminders(message, e.Source);
            return;
        }

        if (type == "session-ready" && TryReadPayloadString(message, "accessToken", out var token))
        {
            accessToken = token;
            activeCompanyId = TryReadPayloadString(message, "activeCompanyId", out var companyId) ? companyId : string.Empty;
            ClientDiagnostics.Bind(bootstrapConfiguration.ApiBaseUrl, accessToken, activeCompanyId);
            SetDesktopReminderSession(IsDesktopReminderUiOrigin(e.Source)
                && TryReadPayloadString(message, "username", out var reminderUsername) ? reminderUsername : null);
            return;
        }

        if (type == "session-clear")
        {
            ClientDiagnostics.Pause();
            accessToken = string.Empty;
            activeCompanyId = string.Empty;
            ResetDesktopReminders();
            HideEmbeddedPreview(true);
            HideReviewOverlay();
            return;
        }

        if (type == "document-selected")
        {
            // 同一图档重复选中时保留已加载的预览，避免预览区被清空后必须重新加载。
            if (TryReadPayloadString(message, "documentId", out var selectedDocumentIdValue)
                && Guid.TryParse(selectedDocumentIdValue, out var selectedDocumentId)
                && previewRequestedDocumentId == selectedDocumentId)
            {
                return;
            }

            HideEmbeddedPreview(true);
            return;
        }

        if (type == "lightweight-preview-request"
            && TryReadPayloadString(message, "documentId", out var lightweightDocumentIdValue)
            && Guid.TryParse(lightweightDocumentIdValue, out var lightweightDocumentId))
        {
            selectedDocumentId = lightweightDocumentId;
            _ = PublishLightweightPreviewAsync(lightweightDocumentId);
            return;
        }

        if (type == "tree-thumbnail-request"
            && TryReadPayloadString(message, "documentId", out var thumbnailDocumentIdValue)
            && Guid.TryParse(thumbnailDocumentIdValue, out var thumbnailDocumentId))
        {
            _ = PublishTreeThumbnailAsync(thumbnailDocumentId);
            return;
        }

        if (type == "preview-host-hide")
        {
            HideEmbeddedPreview(true);
            HideReviewOverlay();
            return;
        }

        if (type == "preview-host-suspend")
        {
            previewHostSuspended = true;
            PreviewFrame.Visibility = Visibility.Collapsed;
            reviewOverlaySuspended = true;
            HideReviewOverlay();
            return;
        }

        if (type == "preview-host-resume")
        {
            previewHostSuspended = false;
            return;
        }

        if (type == "review-overlay-hide")
        {
            HideReviewOverlay();
            return;
        }

        if (type == "review-overlay-suspend")
        {
            reviewOverlaySuspended = true;
            HideReviewOverlay();
            return;
        }

        if (type == "review-overlay-state"
            && message.TryGetValue("payload", out var reviewStatePayloadValue)
            && reviewStatePayloadValue is Dictionary<string, object> reviewStatePayload)
        {
            UpdateReviewOverlayState(e.WebMessageAsJson, reviewStatePayload);
            return;
        }

        if (type == "review-overlay-bounds"
            && message.TryGetValue("payload", out var reviewBoundsPayloadValue)
            && reviewBoundsPayloadValue is Dictionary<string, object> reviewBoundsPayload)
        {
            UpdateReviewOverlayBounds(reviewBoundsPayload);
            return;
        }

        if (type == "preview-host-bounds" &&
            message.TryGetValue("payload", out var boundsPayloadValue) &&
            boundsPayloadValue is Dictionary<string, object> boundsPayload)
        {
            UpdatePreviewBounds(boundsPayload);
            return;
        }

        if (type == "preview-host-fit")
        {
            embeddedPreview?.FitDocument();
            return;
        }

        if (type == "preview-review-sheet")
        {
            if (TryReadPayloadString(message, "documentId", out var document) && Guid.TryParse(document, out var documentId)
                && documentId == previewDocumentId
                && TryReadPayloadString(message, "versionId", out var version) && Guid.TryParse(version, out var versionId)
                && versionId == previewVersionId
                && message["payload"] is Dictionary<string, object> fields
                && fields.TryGetValue("page", out var page) && page is int target and > 0)
                _ = PublishReviewSheetAsync(target);
            return;
        }

        if (type == "preview-component-menu")
        {
            if (previewDocumentReady && !previewHostSuspended
                && TryReadPayloadString(message, "documentId", out var menuDocument) && Guid.TryParse(menuDocument, out var menuDocumentId)
                && menuDocumentId == previewDocumentId
                && TryReadPayloadString(message, "versionId", out var menuVersion) && Guid.TryParse(menuVersion, out var menuVersionId)
                && menuVersionId == previewVersionId
                && TryReadPayloadString(message, "id", out var menuRequest) && int.TryParse(menuRequest, out var menuRequestId)
                && TryReadPayloadString(message, "title", out var menuTitle)
                && message.TryGetValue("payload", out var value) && value is Dictionary<string, object> menuPayload)
                embeddedPreview?.ShowComponentMenu(menuRequestId, menuTitle,
                    menuPayload.TryGetValue("open", out var open) && open is true,
                    menuPayload.TryGetValue("bom", out var bom) && bom is true);
            return;
        }

        if (type == "preview-host-command" && TryReadPayloadString(message, "command", out var previewCommand))
        {
            embeddedPreview?.ExecuteCommand(previewCommand);
            return;
        }

        if (type == "preview-host-save-markup")
        {
            _ = SaveCurrentMarkupAsync();
            return;
        }

        if (type == "solidworks-capability-request")
        {
            _ = PublishSolidWorksCapabilityAsync();
            return;
        }

        if (type == "open-document"
            && message.TryGetValue("payload", out var openPayloadValue)
            && openPayloadValue is Dictionary<string, object> openPayload)
        {
            _ = OpenInSolidWorksAsync(openPayload);
            return;
        }

        if (type == "preview-document" &&
            message.TryGetValue("payload", out var payloadValue) &&
            payloadValue is Dictionary<string, object> payload)
        {
            _ = PreviewDocumentAsync(payload);
        }
    }

    private int solidWorksOpenPending;

    private async Task OpenInSolidWorksAsync(IReadOnlyDictionary<string, object> payload)
    {
        if (Interlocked.CompareExchange(ref solidWorksOpenPending, 1, 0) != 0)
        {
            await PublishSolidWorksStatusAsync("ready", "上一次打开请求仍在处理中，请等待其完成后再打开其他图档。");
            return;
        }
        try
        {
            if (!payload.TryGetValue("projectId", out var projectIdValue)
                || !Guid.TryParse(projectIdValue as string, out var projectId)
                || !payload.TryGetValue("documentId", out var documentIdValue)
                || !Guid.TryParse(documentIdValue as string, out var documentId))
            {
                throw new InvalidOperationException("项目或图档标识无效，不能发送到SolidWorks。");
            }

            var mode = payload.TryGetValue("mode", out var modeValue) ? modeValue as string : "LatestReadOnly";
            Guid? versionId = null;
            if (payload.TryGetValue("versionId", out var versionIdValue)
                && Guid.TryParse(versionIdValue as string, out var parsedVersionId))
            {
                versionId = parsedVersionId;
            }

            await PublishSolidWorksStatusAsync("loading", "正在准备SolidWorks受控打开请求…");
            var message = await solidWorksBridge.SendAsync(projectId, documentId, versionId, mode ?? "LatestReadOnly", bootstrapLifetime.Token,
                waiting => PublishSolidWorksStatusAsync("loading", waiting));
            await PublishSolidWorksStatusAsync("ready", message);
        }
        catch (OperationCanceledException) when (bootstrapLifetime.IsCancellationRequested) { }
        catch (Exception exception)
        {
            try
            {
                var directory = PlmClientDataPaths.Root;
                Directory.CreateDirectory(directory);
                var logPath = Path.Combine(directory, "desktop-solidworks-bridge.log");
                if (File.Exists(logPath) && new FileInfo(logPath).Length > 1024 * 1024)
                    File.WriteAllText(logPath, string.Empty);
                File.AppendAllText(logPath, DateTimeOffset.Now.ToString("O") + " " + exception + Environment.NewLine);
            }
            catch { /* Diagnostics must not interrupt the error response. */ }
            await PublishSolidWorksStatusAsync("error", exception.Message);
        }
        finally { Interlocked.Exchange(ref solidWorksOpenPending, 0); }
    }

    private async Task PublishSolidWorksCapabilityAsync()
    {
        if (WorkspaceView.CoreWebView2 == null) return;
        var detail = new { available = solidWorksBridge.IsAvailable, connected = await solidWorksBridge.IsConnectedAsync() };
        var script = $"window.dispatchEvent(new CustomEvent('pdm-solidworks-capability', {{ detail: {Serialize(detail)} }}));";
        try { await WorkspaceView.CoreWebView2.ExecuteScriptAsync(script); }
        catch (InvalidOperationException) { }
    }

    private async Task PublishSolidWorksStatusAsync(string state, string message)
    {
        if (WorkspaceView.CoreWebView2 == null) return;
        var detail = new { state, message };
        var script = $"window.dispatchEvent(new CustomEvent('pdm-solidworks-status', {{ detail: {Serialize(detail)} }}));";
        try { await WorkspaceView.CoreWebView2.ExecuteScriptAsync(script); }
        catch (InvalidOperationException) { }
    }

    private async Task PublishWorkspaceLocalStateAsync(WorkspaceStateRequestContext request)
    {
        if (WorkspaceView.CoreWebView2 == null) return;
        var generation = Interlocked.Increment(ref workspaceStateGeneration);
        var verificationScope = bootstrapConfiguration.ApiBaseUrl + "|" + activeCompanyId + "|" + request.CurrentUsername + "|" + request.ProjectId;
        var verificationToken = accessToken;
        var draftScope = new Uri(bootstrapConfiguration.ApiBaseUrl.TrimEnd('/') + "/").AbsoluteUri.ToLowerInvariant()
            + "|" + (Guid.TryParse(activeCompanyId, out var draftCompany) ? draftCompany : Guid.Empty).ToString("N")
            + "|" + (request.CurrentUsername ?? string.Empty).ToLowerInvariant();
        var draftJournal = new EditDraftJournal(PlmClientDataPaths.GetPath("edit-drafts"), draftScope);
        bool SameVerificationContext() => verificationToken == accessToken
            && verificationScope == bootstrapConfiguration.ApiBaseUrl + "|" + activeCompanyId + "|"
                + workspaceStateRequest?.CurrentUsername + "|" + workspaceStateRequest?.ProjectId;
        await workspaceVerificationGate.WaitAsync();
        try
        {
            if (generation != workspaceStateGeneration) return;
            if (workspaceVerificationScope != verificationScope || workspaceVerificationToken != verificationToken)
            {
                workspaceVerificationAttempts.Clear();
                workspaceVerificationScope = verificationScope;
                workspaceVerificationToken = verificationToken;
            }
            var snapshot = await Task.Run(() => WorkspaceLocalStateReader.Read(
                WorkspaceSettingsStore.GetWorkspaceRoot(),
                request.ProjectId,
                request.ProjectCode,
                request.CurrentUsername,
                request.Documents, draftJournal));
            if (generation != workspaceStateGeneration) return;
            var recovered = false;
            var pending = snapshot.Items.Where(item => item.LocalState == "IntegrityMismatch")
                .Where(item => !workspaceVerificationAttempts.TryGetValue(verificationScope + "|" + item.DocumentId, out var attempt)
                    || attempt.Fingerprint != item.VerificationKey || attempt.NextAttempt <= DateTime.UtcNow).ToArray();
            foreach (var item in pending)
                workspaceVerificationAttempts[verificationScope + "|" + item.DocumentId] = (item.VerificationKey, DateTime.UtcNow.AddMinutes(1));
            if (pending.Length > 0)
            {
                try
                {
                    var summaries = await WorkspaceVersionVerificationClient.ReadAsync(apiClient, () =>
                    {
                        if (!SameVerificationContext()) throw new OperationCanceledException("当前校验会话已变化。");
                        return CreateApiRequest(HttpMethod.Post, "/api/documents/version-verifications");
                    }, pending, bootstrapLifetime.Token);
                    if (!SameVerificationContext()) return;
                    var byDocument = summaries.ToDictionary(item => item.DocumentId);
                    foreach (var item in pending)
                    {
                        if (!SameVerificationContext()) return;
                        var verificationKey = verificationScope + "|" + item.DocumentId;
                        var summary = byDocument[item.DocumentId];
                        if (!summary.Accessible)
                        {
                            workspaceVerificationAttempts[verificationKey] = (item.VerificationKey, DateTime.UtcNow.AddMinutes(5));
                            continue;
                        }
                        try
                        {
                            var repaired = RecoverWorkspaceBinding(item, request.ProjectId, summary.Latest)
                                || RecoverWorkspaceBinding(item, request.ProjectId, summary.Bound);
                            workspaceVerificationAttempts[verificationKey] = (item.VerificationKey, DateTime.MaxValue);
                            if (repaired)
                            {
                                recovered = true;
                                ClientDiagnostics.Record("runtime", "工作区校验恢复", item.FileName + "：文件内容已匹配服务器存档版本，已更新本地校验记录。");
                            }
                            else
                            {
                                var current = await Task.Run(() => WorkspaceLocalStateReader.Recheck(item, request.ProjectId, request.CurrentUsername, draftJournal));
                                if (current.LocalState != "IntegrityMismatch") recovered = true;
                                else ClientDiagnostics.Record("error", "工作区校验不一致", item.FileName
                                    + "：校验或绑定恢复未通过，已保留文件和原校验记录；内容或绑定变化前不重复核对。路径="
                                    + item.FullPath + "；" + item.VerificationDetails);
                            }
                        }
                        catch (Exception exception) { ClientDiagnostics.Record("error", "工作区校验核对失败", item.FileName + "；" + exception); }
                    }
                }
                catch (Exception exception)
                {
                    if (!SameVerificationContext()) return;
                    if (exception.Data["HttpStatusCode"] is HttpStatusCode status && status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                        foreach (var item in pending)
                            workspaceVerificationAttempts[verificationScope + "|" + item.DocumentId] = (item.VerificationKey, DateTime.UtcNow.AddMinutes(5));
                    ClientDiagnostics.Record("error", "工作区批量校验失败", exception.ToString());
                }
            }
            if (recovered)
                snapshot = await Task.Run(() => WorkspaceLocalStateReader.Read(WorkspaceSettingsStore.GetWorkspaceRoot(),
                    request.ProjectId, request.ProjectCode, request.CurrentUsername, request.Documents, draftJournal));
            if (generation != workspaceStateGeneration) return;
            workspaceStateSnapshot = snapshot;
            if (selectedDocumentId.HasValue) _ = PublishLightweightPreviewAsync(selectedDocumentId.Value);
            var detail = new
            {
                projectId = snapshot.ProjectId,
                projectCode = snapshot.ProjectCode,
                projectDirectory = snapshot.ProjectDirectory,
                projectDirectoryExists = snapshot.ProjectDirectoryExists,
                items = snapshot.Items.Select(item => new
                {
                    documentId = item.DocumentId,
                    fileName = item.FileName,
                    fullPath = item.FullPath,
                    localState = item.LocalState,
                    localStateLabel = item.LocalStateLabel,
                    localRevision = item.LocalRevision,
                    latestRevision = item.LatestRevision,
                    message = item.Message,
                    isReadOnly = item.IsReadOnly,
                    lastWriteTimeUtc = item.LastWriteTimeUtc
                })
            };
            var script = $"window.dispatchEvent(new CustomEvent('pdm-workspace-local-state', {{ detail: {Serialize(detail)} }}));";
            await WorkspaceView.CoreWebView2.ExecuteScriptAsync(script);
        }
        catch (Exception exception) when (exception is IOException
            || exception is UnauthorizedAccessException
            || exception is ArgumentException
            || exception is NotSupportedException)
        {
            if (generation != workspaceStateGeneration) return;
            ClientDiagnostics.Record("error", "工作区校验失败", exception.ToString());
            var detail = new { projectId = request.ProjectId, projectCode = request.ProjectCode,
                error = "本地工作区校验失败，请检查文件是否被占用、路径及读取权限后刷新；技术详情已写入客户端日志。", items = Array.Empty<object>() };
            var script = $"window.dispatchEvent(new CustomEvent('pdm-workspace-local-state', {{ detail: {Serialize(detail)} }}));";
            try { await WorkspaceView.CoreWebView2.ExecuteScriptAsync(script); }
            catch (InvalidOperationException) { }
        }
        finally { workspaceVerificationGate.Release(); }
    }

    private static bool RecoverWorkspaceBinding(WorkspaceLocalFileState item, Guid projectId, WorkspaceVersionVerification? version)
    {
        if (version?.DocumentId != item.DocumentId) return false;
        return WorkspaceLocalStateReader.RecoverArchivedBinding(item, projectId, version.Id,
            version.Revision, version.Sha256, version.SourceFileSha256);
    }

    private void ConfigureWorkspaceWatcher(WorkspaceStateRequestContext request)
    {
        workspaceWatcher?.Dispose();
        workspaceWatcher = null;
        var directory = WorkspaceLocalStateReader.ProjectDirectory(WorkspaceSettingsStore.GetWorkspaceRoot(), request.ProjectCode);
        if (!Directory.Exists(directory)) return;
        workspaceWatcher = new FileSystemWatcher(directory)
        {
            IncludeSubdirectories = true,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size
        };
        workspaceWatcher.Changed += OnWorkspaceFileChanged;
        workspaceWatcher.Created += OnWorkspaceFileChanged;
        workspaceWatcher.Deleted += OnWorkspaceFileChanged;
        workspaceWatcher.Renamed += OnWorkspaceFileChanged;
        workspaceWatcher.EnableRaisingEvents = true;
    }

    private void OnWorkspaceFileChanged(object sender, FileSystemEventArgs eventArgs)
    {
        workspaceRefreshTimer ??= new System.Threading.Timer(_ => Dispatcher.BeginInvoke(new Action(() =>
        {
            if (workspaceStateRequest != null) _ = PublishWorkspaceLocalStateAsync(workspaceStateRequest);
        })), null, Timeout.Infinite, Timeout.Infinite);
        workspaceRefreshTimer.Change(450, Timeout.Infinite);
    }

    private void OpenWorkspaceFolder(IReadOnlyDictionary<string, object> payload)
    {
        try
        {
            if (!payload.TryGetValue("projectId", out var projectIdValue)
                || !Guid.TryParse(projectIdValue as string, out var projectId)
                || workspaceStateSnapshot == null
                || workspaceStateSnapshot.ProjectId != projectId)
            {
                throw new InvalidOperationException("请先刷新当前项目工作区。" );
            }
            var documentId = payload.TryGetValue("documentId", out var documentIdValue)
                && Guid.TryParse(documentIdValue as string, out var parsedDocumentId)
                    ? parsedDocumentId
                    : Guid.Empty;
            var file = workspaceStateSnapshot.Items.FirstOrDefault(item => item.DocumentId == documentId && File.Exists(item.FullPath));
            var directory = workspaceStateSnapshot.ProjectDirectory;
            if (!Directory.Exists(directory)) Directory.CreateDirectory(directory);
            var arguments = file == null ? string.Concat("\"", directory, "\"") : string.Concat("/select,\"", file.FullPath, "\"");
            Process.Start(new ProcessStartInfo("explorer.exe", arguments) { UseShellExecute = true });
        }
        catch (Exception exception) when (exception is IOException
            || exception is UnauthorizedAccessException
            || exception is ArgumentException
            || exception is InvalidOperationException
            || exception is NotSupportedException)
        {
            WpfMessageBox.Show(this, exception.Message, "UPLM工作区", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private static bool TryReadWorkspaceStateRequest(
        IReadOnlyDictionary<string, object> payload,
        out WorkspaceStateRequestContext request)
    {
        request = null!;
        if (!payload.TryGetValue("projectId", out var projectIdValue)
            || !Guid.TryParse(projectIdValue as string, out var projectId)
            || !payload.TryGetValue("projectCode", out var projectCodeValue)
            || string.IsNullOrWhiteSpace(projectCodeValue as string))
        {
            return false;
        }
        var documents = new List<WorkspaceDocumentStateRequest>();
        if (payload.TryGetValue("documents", out var documentsValue) && documentsValue is IEnumerable items)
        {
            foreach (var item in items)
            {
                if (!(item is Dictionary<string, object> values)
                    || !values.TryGetValue("documentId", out var documentIdValue)
                    || !Guid.TryParse(documentIdValue as string, out var documentId)) continue;
                documents.Add(new WorkspaceDocumentStateRequest
                {
                    DocumentId = documentId,
                    FileName = values.TryGetValue("fileName", out var fileName) ? fileName as string ?? string.Empty : string.Empty,
                    LatestRevision = values.TryGetValue("latestRevision", out var latestRevision) ? latestRevision as string ?? string.Empty : string.Empty,
                    CheckedOutBy = values.TryGetValue("checkedOutBy", out var checkedOutBy) ? checkedOutBy as string ?? string.Empty : string.Empty
                });
            }
        }
        request = new WorkspaceStateRequestContext(
            projectId,
            projectCodeValue as string ?? string.Empty,
            payload.TryGetValue("currentUsername", out var usernameValue) ? usernameValue as string ?? string.Empty : string.Empty,
            documents);
        return true;
    }

    private async Task PublishRememberedCredentialsAsync()
    {
        if (WorkspaceView.CoreWebView2 is null)
        {
            return;
        }

        var remembered = RememberedCredentialsStore.TryLoadCredentials(out var username, out var password);
        var detail = new { username, password, remember = remembered };
        var script = $"window.dispatchEvent(new CustomEvent('pdm-remembered-credentials', {{ detail: {Serialize(detail)} }}));";
        await WorkspaceView.CoreWebView2.ExecuteScriptAsync(script);
    }

    private async Task PublishDesktopSettingsAsync(string error = "", string message = "")
    {
        if (WorkspaceView.CoreWebView2 == null) return;
        var detail = new
        {
            available = true,
            startWithWindows,
            closeBehavior = "notificationArea",
            workspaceRoot = WorkspaceSettingsStore.GetWorkspaceRoot(),
            defaultWorkspaceRoot = WorkspaceSettingsStore.DefaultWorkspaceRoot,
            serverAddress = ClientBootstrapLoader.GetServerAddress(),
            error,
            message
        };
        var script = $"window.dispatchEvent(new CustomEvent('pdm-desktop-settings', {{ detail: {Serialize(detail)} }}));";
        try { await WorkspaceView.CoreWebView2.ExecuteScriptAsync(script); }
        catch (InvalidOperationException) { }
    }

    private async Task UpdateServerAddressAsync(string serverAddress)
    {
        try
        {
            var normalizedAddress = ClientServerSettingsStore.NormalizeServerAddress(serverAddress);
            var latest = await ClientBootstrapLoader.LoadAsync(ClientServerSettingsStore.BuildBootstrapUrl(normalizedAddress), bootstrapLifetime.Token, false);
            using (var response = await apiClient.GetAsync(new Uri(new Uri(latest.ApiBaseUrl), "health"), bootstrapLifetime.Token))
            {
                response.EnsureSuccessStatusCode();
            }
            ClientServerSettingsStore.Save(normalizedAddress);
            ClientDiagnostics.Pause();
            accessToken = string.Empty;
            activeCompanyId = string.Empty;
            ResetDesktopReminders();
            showingServerSettings = false;
            if (!NavigateToServerUi(latest))
                throw new InvalidOperationException("服务器界面地址无效。");
        }
        catch (OperationCanceledException) when (bootstrapLifetime.IsCancellationRequested) { }
        catch (Exception exception)
        {
            AppendClientDiagnostic($"服务器设置失败：{exception}");
            await PublishDesktopSettingsAsync("无法连接服务器，请核对地址及服务状态后重试。");
        }
    }

    private void ShowServerSettings()
    {
        RestoreFromNotificationArea();
        if (WorkspaceView.CoreWebView2 == null) return;
        HideEmbeddedPreview(true);
        HideReviewOverlay();
        connectionAttempt?.Cancel();
        workspaceNavigationReady = false;
        LoadingPanel.Visibility = Visibility.Collapsed;
        showingServerSettings = true;
        usingServerUi = false;
        latestNavigation = 0;
        WorkspaceView.CoreWebView2.Navigate($"https://{localUiHostName}/server-settings.html");
    }

    private async Task PublishClientVersionAsync(string eventName = PlmHttpContract.LegacyClientVersionEvent)
    {
        if (WorkspaceView.CoreWebView2 == null) return;
        var version = LoadedDesktopVersion;
        var detail = new { version };
        var script = $"window.dispatchEvent(new CustomEvent('{eventName}', {{ detail: {Serialize(detail)} }}));";
        try { await WorkspaceView.CoreWebView2.ExecuteScriptAsync(script); }
        catch (InvalidOperationException) { }
    }

    private async Task PublishWorkspaceMaintenanceAsync(string error = "", string message = "")
    {
        if (WorkspaceView.CoreWebView2 == null) return;
        var usage = WorkspaceMaintenance.ReadUsage(WorkspaceSettingsStore.GetWorkspaceRoot());
        var detail = new
        {
            available = true,
            usage.WorkspaceRoot,
            usage.WorkingFiles,
            usage.WorkingBytes,
            usage.SnapshotFiles,
            usage.SnapshotBytes,
            usage.RecoveryFiles,
            usage.RecoveryBytes,
            error,
            message
        };
        var script = $"window.dispatchEvent(new CustomEvent('pdm-workspace-maintenance', {{ detail: {Serialize(detail)} }}));";
        try { await WorkspaceView.CoreWebView2.ExecuteScriptAsync(script); }
        catch (InvalidOperationException) { }
    }

    private void ClearReusableWorkspaceCache()
    {
        try
        {
            WorkspaceMaintenance.ClearReusableCache(WorkspaceSettingsStore.GetWorkspaceRoot());
            _ = PublishWorkspaceMaintenanceAsync(message: "未占用的只读缓存已清理；项目工作文件和恢复副本未改动。");
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException || exception is IOException || exception is ArgumentException || exception is NotSupportedException)
        {
            _ = PublishWorkspaceMaintenanceAsync(error: exception.Message);
        }
    }

    private void UpdateStartWithWindows(bool enabled)
    {
        try
        {
            DesktopStartupSettings.SetEnabled(enabled);
            startWithWindows = enabled;
            _ = PublishDesktopSettingsAsync(message: "客户端启动设置已保存。");
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException || exception is IOException)
        {
            _ = PublishDesktopSettingsAsync(exception.Message);
        }
    }

    private void BrowseWorkspaceRoot()
    {
        using (var dialog = new WinForms.FolderBrowserDialog
        {
            Description = "选择UPLM本地缓存工作区",
            SelectedPath = WorkspaceSettingsStore.GetWorkspaceRoot(),
            ShowNewFolderButton = true
        })
        {
            if (dialog.ShowDialog() != WinForms.DialogResult.OK)
            {
                return;
            }

            var detail = new { workspaceRoot = dialog.SelectedPath };
            var script = $"window.dispatchEvent(new CustomEvent('pdm-workspace-folder-selected', {{ detail: {Serialize(detail)} }}));";
            _ = WorkspaceView.CoreWebView2?.ExecuteScriptAsync(script);
        }
    }

    private void UpdateWorkspaceRoot(string workspaceRoot)
    {
        try
        {
            var saved = WorkspaceSettingsStore.SaveWorkspaceRoot(workspaceRoot);
            _ = PublishDesktopSettingsAsync(message: string.Concat("本地工作区已设置为：", saved));
            _ = PublishWorkspaceMaintenanceAsync();
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException || exception is IOException || exception is ArgumentException || exception is NotSupportedException)
        {
            _ = PublishDesktopSettingsAsync(exception.Message);
        }
    }

    private void OnSourceInitialized(object? sender, EventArgs eventArgs)
    {
        var handle = new WindowInteropHelper(this).Handle;
        windowSource = HwndSource.FromHwnd(handle);
        windowSource?.AddHook(WindowMessageHook);
        systemMenu = GetSystemMenu(handle, false);
        if (systemMenu != IntPtr.Zero)
        {
            AppendMenu(systemMenu, MenuSeparator, UIntPtr.Zero, string.Empty);
            AppendMenu(systemMenu, MenuString, new UIntPtr(MenuServerSettings), "服务器设置");
            AppendMenu(systemMenu, MenuString, new UIntPtr(MenuClientUpdates), "客户端与插件更新");
            AppendMenu(systemMenu, MenuString, new UIntPtr(MenuExit), "退出 UPLM");
        }

        try
        {
            startWithWindows = DesktopStartupSettings.EnsureConfigured();
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException || exception is IOException)
        {
            startWithWindows = false;
        }
        InitializeTrayIcon();
        Dispatcher.BeginInvoke(new Action(UpdateMaximizedContentBounds));
    }

    private IntPtr WindowMessageHook(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message == 0x02E0) // WM_DPICHANGED: use the new monitor geometry after WPF applies it.
            Dispatcher.BeginInvoke(new Action(UpdateMaximizedContentBounds));
        if (message != WindowMessageSystemCommand) return IntPtr.Zero;
        var command = wParam.ToInt32();
        if (command == MenuServerSettings)
        {
            ShowServerSettings();
            handled = true;
        }
        if (command == MenuClientUpdates)
        {
            ShowClientUpdates();
            handled = true;
        }
        if (command == MenuExit)
        {
            HideToNotificationArea();
            handled = true;
        }

        return IntPtr.Zero;
    }

    private void OnClosing(object? sender, CancelEventArgs eventArgs)
    {
        if (allowClose) return;
        eventArgs.Cancel = true;
        HideToNotificationArea();
    }

    private void UpdateMaximizedContentBounds()
    {
        var margin = new Thickness(0);
        if (WindowState == WindowState.Maximized && PresentationSource.FromVisual(this) is HwndSource source
            && source.CompositionTarget != null && ActualWidth > 0 && ActualHeight > 0)
        {
            // WindowChrome keeps the resize frame outside the monitor when maximized.
            // Inset content by the actual clipped area, in DIPs, so the full caption remains visible.
            var origin = PointToScreen(new System.Windows.Point(0, 0));
            var scale = source.CompositionTarget.TransformToDevice;
            var workArea = WinForms.Screen.FromHandle(source.Handle).WorkingArea;
            margin = new Thickness(
                Math.Max(0, (workArea.Left - origin.X) / scale.M11),
                Math.Max(0, (workArea.Top - origin.Y) / scale.M22),
                Math.Max(0, (origin.X + ActualWidth * scale.M11 - workArea.Right) / scale.M11),
                Math.Max(0, (origin.Y + ActualHeight * scale.M22 - workArea.Bottom) / scale.M22));
        }
        if (RootGrid.Margin != margin) RootGrid.Margin = margin;
    }
    private void OnWindowStateChanged(object? sender, EventArgs eventArgs)
    {
        UpdateMaximizedContentBounds();
        MaximizeGlyph.Text = WindowState == WindowState.Maximized ? "\uE923" : "\uE922";
        if (WindowState == WindowState.Minimized && !allowClose && !hideAfterStartupNavigation)
        {
            SuspendInteractiveSurfaces();
            ShowInTaskbar = true;
            return;
        }

        ResumeInteractiveSurfaces();
    }

    private void OnMinimizeButtonClick(object sender, RoutedEventArgs eventArgs)
    {
        WindowState = WindowState.Minimized;
    }

    private void OnMaximizeButtonClick(object sender, RoutedEventArgs eventArgs)
    {
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    }

    private void OnCloseButtonClick(object sender, RoutedEventArgs eventArgs)
    {
        HideToNotificationArea();
    }

    private void OnWindowActivated(object? sender, EventArgs eventArgs) => ApplyPreviewSurfaces();

    private void InitializeTrayIcon()
    {
        var icon = LoadClientIcon();

        var menu = new WinForms.ContextMenuStrip();
        var openItem = new WinForms.ToolStripMenuItem("打开 UPLM");
        var exitItem = new WinForms.ToolStripMenuItem("退出 UPLM");
        var serverItem = new WinForms.ToolStripMenuItem("服务器设置");
        var updateItem = new WinForms.ToolStripMenuItem("客户端与插件更新");
        serverItem.Click += (_, _) => ShowServerSettings();
        updateItem.Click += (_, _) => ShowClientUpdates();
        openItem.Click += (_, _) => RestoreFromNotificationArea();
        exitItem.Click += (_, _) => ExitApplication();
        menu.Items.Add(openItem);
        menu.Items.Add(serverItem);
        menu.Items.Add(updateItem);
        menu.Items.Add(new WinForms.ToolStripSeparator());
        menu.Items.Add(exitItem);

        trayIcon = new WinForms.NotifyIcon
        {
            Icon = icon,
            Text = "UPLM",
            Visible = true,
            ContextMenuStrip = menu
        };
        trayIcon.DoubleClick += (_, _) => RestoreFromNotificationArea();
    }

    private static System.Drawing.Icon LoadClientIcon()
    {
        var resource = System.Windows.Application.GetResourceStream(new Uri("Assets/PdmClient.ico", UriKind.Relative));
        if (resource?.Stream != null)
        {
            using (resource.Stream)
            using (var embeddedIcon = new System.Drawing.Icon(resource.Stream))
            {
                return (System.Drawing.Icon)embeddedIcon.Clone();
            }
        }

        var executable = Process.GetCurrentProcess().MainModule?.FileName;
        return (!string.IsNullOrWhiteSpace(executable)
                ? System.Drawing.Icon.ExtractAssociatedIcon(executable)
                : null)
            ?? (System.Drawing.Icon)System.Drawing.SystemIcons.Application.Clone();
    }

    private void HideToNotificationArea()
    {
        SuspendInteractiveSurfaces();
        ShowInTaskbar = false;
        Hide();
        if (!trayHintShown && trayIcon != null)
        {
            trayHintShown = true;
            trayIcon.BalloonTipTitle = "UPLM 仍在后台运行";
            trayIcon.BalloonTipText = "点击关闭仅最小化到托盘；需要退出请在托盘图标上右键选择“退出 UPLM”。";
            trayIcon.ShowBalloonTip(6000);
        }
    }

    private void RestoreFromNotificationArea()
    {
        hideAfterStartupNavigation = false;
        ShowInTaskbar = true;
        Show();
        WindowState = WindowState.Maximized;
        ResumeInteractiveSurfaces();
        Activate();
    }

    private void SuspendInteractiveSurfaces()
    {
        if (interactiveSurfacesSuspended) return;
        interactiveSurfacesSuspended = true;
        StartBackgroundReminders();
        HideReviewOverlay();
        PreviewFrame.Visibility = Visibility.Collapsed;
        PreviewOverlay.IsHitTestVisible = false;
        WorkspaceView.IsHitTestVisible = false;
        WorkspaceView.Visibility = Visibility.Collapsed;
        RootGrid.IsHitTestVisible = false;
    }

    private void ResumeInteractiveSurfaces()
    {
        if (interactiveSurfacesSuspended)
        {
            interactiveSurfacesSuspended = false;
            StopBackgroundReminders();
            RootGrid.IsHitTestVisible = true;
            WorkspaceView.Visibility = Visibility.Visible;
            WorkspaceView.IsHitTestVisible = true;
            PreviewOverlay.IsHitTestVisible = true;
        }

        Dispatcher.BeginInvoke(new Action(ApplyPreviewSurfaces));
    }

    internal void RestoreFromExternalRequest(string[] arguments)
    {
        RestoreFromNotificationArea();
        if (arguments == null || arguments.Length == 0) return;

        if (!workspaceNavigationReady || WorkspaceView.CoreWebView2 == null)
        {
            pendingExternalRequestArgs = arguments;
            return;
        }

        _ = DispatchLaunchRequestAsync(arguments);
    }

    private void ExitApplication(bool scheduleUpdate = true)
    {
        if (scheduleUpdate) ClientPackageUpdater.ScheduleDesktopUpdateOnExit(DesktopTarget);
        allowClose = true;
        Close();
    }

    private void OnSessionEnding(object? sender, SessionEndingCancelEventArgs eventArgs) => allowClose = true;

    private void OnClosed(object? sender, EventArgs eventArgs)
    {
        System.Windows.Application.Current.SessionEnding -= OnSessionEnding;
        ResetDesktopReminders();
        workspaceWatcher?.Dispose();
        workspaceWatcher = null;
        workspaceRefreshTimer?.Dispose();
        workspaceRefreshTimer = null;
        windowSource?.RemoveHook(WindowMessageHook);
        if (trayIcon != null)
        {
            trayIcon.Visible = false;
            trayIcon.ContextMenuStrip?.Dispose();
            trayIcon.Icon?.Dispose();
            trayIcon.Dispose();
            trayIcon = null;
        }
        DisposeClientResources();
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetSystemMenu(IntPtr window, bool revert);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool AppendMenu(IntPtr menu, uint flags, UIntPtr item, string text);

    private static bool TryReadCredentials(
        IReadOnlyDictionary<string, object> message,
        out string username,
        out string password)
    {
        username = string.Empty;
        password = string.Empty;
        if (!message.TryGetValue("payload", out var payloadValue)
            || payloadValue is not Dictionary<string, object> payload
            || !payload.TryGetValue("username", out var usernameValue)
            || !payload.TryGetValue("password", out var passwordValue))
        {
            return false;
        }

        username = usernameValue as string ?? string.Empty;
        password = passwordValue as string ?? string.Empty;
        return !string.IsNullOrWhiteSpace(username) && !string.IsNullOrEmpty(password);
    }

    private void TryUpdateRememberedCredentials(Action update)
    {
        try
        {
            update();
        }
        catch (Exception exception) when (
            exception is IOException
            || exception is UnauthorizedAccessException
            || exception is CryptographicException)
        {
            WpfMessageBox.Show(
                this,
                $"账号保存失败。\n\n{exception.Message}",
                "UPLM",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
    }

    private static bool TryReadPayloadString(IReadOnlyDictionary<string, object> message, string name, out string value)
    {
        value = string.Empty;
        return message.TryGetValue("payload", out var payloadValue)
            && payloadValue is Dictionary<string, object> payload
            && payload.TryGetValue(name, out var raw)
            && !string.IsNullOrWhiteSpace(value = raw as string ?? string.Empty);
    }

    private async Task PreviewDocumentAsync(IReadOnlyDictionary<string, object> payload)
    {
        reviewSheetTimer.Stop();
        var requestGeneration = Interlocked.Increment(ref previewRequestGeneration);
        var cancellation = CancellationTokenSource.CreateLinkedTokenSource(bootstrapLifetime.Token);
        Interlocked.Exchange(ref previewRequestCancellation, cancellation)?.Cancel();
        try
        {
            await previewOpenGate.WaitAsync(cancellation.Token);
            try
            {
                if (requestGeneration == previewRequestGeneration)
                    await PreviewDocumentCoreAsync(payload, requestGeneration, cancellation.Token);
            }
            finally { previewOpenGate.Release(); }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        finally
        {
            Interlocked.CompareExchange(ref previewRequestCancellation, null, cancellation);
            cancellation.Dispose();
        }
    }

    private async Task PreviewDocumentCoreAsync(IReadOnlyDictionary<string, object> payload, int requestGeneration, CancellationToken cancellationToken)
    {
        var previewStep = "读取预览版本";
        var elapsed = Stopwatch.StartNew();
        long metadataMs = 0, fileMs = 0, markupMs = 0, nativeMs = 0;
        var cacheHit = false;
        var nativeOpenStarted = false;
        using var markupCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Task<bool>? markupDownload = null;
        Task? enginePreparation = null;
        previewDocumentReady = false;
        previewDocumentId = null;
        previewVersionId = null;
        previewRequestedDocumentId = null;
        previewMarkupDirectory = string.Empty;
        PreviewFrame.Visibility = Visibility.Collapsed;
        try
        {
            await PublishPreviewStatusAsync("loading", string.Empty, string.Empty);
            if (string.IsNullOrWhiteSpace(accessToken))
            {
                throw new InvalidOperationException("登录会话尚未传递到客户端，请重新登录后再预览。");
            }

            if (!payload.TryGetValue("documentId", out var documentIdValue)
                || !Guid.TryParse(documentIdValue as string, out var documentId))
            {
                throw new InvalidOperationException("图档标识无效，不能预览。");
            }

            previewRequestedDocumentId = documentId;
            var fileName = payload.TryGetValue("fileName", out var fileNameValue) ? Path.GetFileName(fileNameValue as string) : string.Empty;
            Guid? requestedVersionId = null;
            if (payload.TryGetValue("versionId", out var versionIdValue)
                && Guid.TryParse(versionIdValue as string, out var parsedVersionId))
            {
                requestedVersionId = parsedVersionId;
            }

            var previewSourcePath = $"/api/documents/{documentId}/preview-source-version";
            if (requestedVersionId.HasValue)
            {
                previewSourcePath += $"?versionId={requestedVersionId.Value:D}";
            }
            using var versionRequest = CreateApiRequest(HttpMethod.Get, previewSourcePath);
            using var versionResponse = await apiClient.SendAsync(versionRequest, cancellationToken);
            var versionJson = await versionResponse.Content.ReadAsStringAsync();
            if (!versionResponse.IsSuccessStatusCode)
            {
                throw new InvalidOperationException(ReadApiError(versionJson, "预览版本读取失败。"));
            }

            var version = new JavaScriptSerializer { MaxJsonLength = int.MaxValue }.Deserialize<VersionResponse>(versionJson)
                ?? throw new InvalidOperationException("预览版本读取失败。");
            if (requestedVersionId.HasValue && version.Id != requestedVersionId)
                throw new InvalidOperationException("预览版本与送审版本不一致，请刷新审核任务后重新打开。");
            metadataMs = elapsed.ElapsedMilliseconds;
            var stageStarted = elapsed.ElapsedMilliseconds;
            if (string.IsNullOrWhiteSpace(fileName)) fileName = "document.bin";
            var cacheDirectory = Path.Combine(PlmClientDataPaths.PreviewCacheRoot, documentId.ToString("N"), version.Id.ToString("N"));
            Directory.CreateDirectory(cacheDirectory);
            var cachedFile = Path.Combine(cacheDirectory, fileName);
            var markupPath = Path.Combine(cacheDirectory, "review.markup");
            markupDownload = DownloadMarkupAsync(documentId, version.Id, markupPath, markupCancellation.Token);
            if (embeddedPreview == null && previewBounds is { Visible: true, Width: >= 80, Height: >= 80 })
            {
                EnsureEmbeddedPreview();
                previewNativeOpening = true;
                try
                {
                    ApplyPreviewBounds();
                    EmbeddedPreviewHost.UpdateLayout();
                    enginePreparation = embeddedPreview!.PrepareAsync();
                    _ = enginePreparation.ContinueWith(task => ClientDiagnostics.Record("error", "预览引擎准备", task.Exception!.ToString()),
                        CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
                }
                finally { previewNativeOpening = false; PreviewFrame.Visibility = Visibility.Collapsed; }
            }
            cacheHit = await IsValidCacheAsync(cachedFile, version.FileLength, version.Sha256, cancellationToken);
            if (!cacheHit)
            {
                previewStep = "下载预览源文件";
                var temporaryFile = cachedFile + "." + Guid.NewGuid().ToString("N") + ".download";
                try
                {
                    using var fileRequest = CreateApiRequest(HttpMethod.Get, $"/api/documents/{documentId}/versions/{version.Id}/file?download=false");
                    using var fileResponse = await apiClient.SendAsync(fileRequest, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
                    if (!fileResponse.IsSuccessStatusCode)
                        throw new InvalidOperationException(ReadApiError(await fileResponse.Content.ReadAsStringAsync(), "版本文件下载失败。"));
                    await CopyVerifiedPreviewAsync(fileResponse.Content, temporaryFile, version.FileLength, version.Sha256, cancellationToken);
                    cancellationToken.ThrowIfCancellationRequested();
                    if (File.Exists(cachedFile))
                    {
                        if (embeddedPreview != null) await embeddedPreview.CloseDocumentAsync();
                        cancellationToken.ThrowIfCancellationRequested();
                        // 只读缓存需要先解除只读属性，否则更换版本时会因访问被拒绝而无法重新加载。
                        File.SetAttributes(cachedFile, File.GetAttributes(cachedFile) & ~FileAttributes.ReadOnly);
                        File.Delete(cachedFile);
                    }
                    File.Move(temporaryFile, cachedFile);
                    File.SetAttributes(cachedFile, File.GetAttributes(cachedFile) | FileAttributes.ReadOnly);
                }
                finally { if (File.Exists(temporaryFile)) File.Delete(temporaryFile); }
            }
            fileMs = elapsed.ElapsedMilliseconds - stageStarted;

            if (requestGeneration != previewRequestGeneration)
            {
                return;
            }

            stageStarted = elapsed.ElapsedMilliseconds;
            try
            {
                if (!await markupDownload)
                {
                    markupPath = string.Empty;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (Exception exception)
            {
                markupPath = string.Empty;
                AppendClientDiagnostic($"历史批注下载失败：document={documentId} version={version.Id} error={exception}");
                await PublishMarkupStatusAsync("warning", "历史批注暂未加载，请检查网络后重新加载预览。");
            }
            markupMs = elapsed.ElapsedMilliseconds - stageStarted;
            var markupFingerprint = await ComputePreviewFingerprintAsync(markupPath, cancellationToken);

            if (requestGeneration != previewRequestGeneration)
            {
                return;
            }

            previewStep = "打开 eDrawings 预览";
            stageStarted = elapsed.ElapsedMilliseconds;
            var nativeReused = cacheHit && embeddedPreview?.IsShowingDocument(cachedFile) == true
                && string.Equals(previewMarkupFingerprint, markupFingerprint, StringComparison.OrdinalIgnoreCase);
            if (!nativeReused)
            {
                nativeOpenStarted = true;
                previewNativeOpening = true;
                try
                {
                    if (enginePreparation != null) await enginePreparation;
                    EnsureEmbeddedPreview();
                    ApplyPreviewBounds();
                    EmbeddedPreviewHost.UpdateLayout();
                    await embeddedPreview!.OpenDocumentAsync(cachedFile, markupPath);
                    nativeMs = elapsed.ElapsedMilliseconds - stageStarted;
                }
                finally { previewNativeOpening = false; }
            }
            if (previewClosePending || requestGeneration != previewRequestGeneration)
            {
                previewClosePending = false;
                embeddedPreview?.CloseDocument();
                return;
            }
            nativeOpenStarted = false;
            previewDocumentReady = true;
            previewDocumentId = documentId;
            previewVersionId = version.Id;
            previewMarkupDirectory = cacheDirectory;
            previewMarkupFingerprint = markupFingerprint;
            if (nativeReused && requestedVersionId == null) embeddedPreview?.EndReview();
            embeddedPreview?.EnableComponentMenu(requestedVersionId == null
                && (Path.GetExtension(fileName).Equals(".sldasm", StringComparison.OrdinalIgnoreCase)
                    || Path.GetExtension(fileName).Equals(".easm", StringComparison.OrdinalIgnoreCase)));
            ApplyPreviewBounds();
            await PublishPreviewStatusAsync("ready", Path.GetFileName(cachedFile), string.Empty, documentId, requestedVersionId);
            if (requestedVersionId.HasValue && requestGeneration == previewRequestGeneration)
            {
                reviewSheetFailureLogged = false;
                reviewSheetTimer.Start();
                _ = PublishReviewSheetAsync();
            }
            AppendClientDiagnostic($"原图预览完成：document={documentId} version={version.Id} cache={(cacheHit ? "hit" : "miss")} nativeReused={nativeReused} metadataMs={metadataMs} fileMs={fileMs} markupWaitMs={markupMs} nativeMs={nativeMs} totalMs={elapsed.ElapsedMilliseconds}");
        }
        catch (Exception exception)
        {
            if (requestGeneration != previewRequestGeneration)
            {
                if (nativeOpenStarted)
                {
                    previewClosePending = false;
                    embeddedPreview?.CloseDocument();
                }
                return;
            }

            previewClosePending = false;
            previewDocumentReady = false;
            previewDocumentId = null;
            previewVersionId = null;
            var failedDocumentId = previewRequestedDocumentId;
            previewRequestedDocumentId = null;
            previewMarkupDirectory = string.Empty;
            PreviewFrame.Visibility = Visibility.Collapsed;
            embeddedPreview?.CloseDocument();
            previewMarkupFingerprint = string.Empty;
            var server = new Uri(bootstrapConfiguration.ApiBaseUrl).GetLeftPart(UriPartial.Authority);
            AppendClientDiagnostic($"预览失败：step={previewStep} server={server} document={failedDocumentId} error={exception}");
            var message = exception is OperationCanceledException
                ? "预览请求已超时或取消，请检查网络后重新加载预览。"
                : exception is HttpRequestException
                    ? "无法连接预览服务，请检查网络后重新加载预览。"
                    : exception is IOException or UnauthorizedAccessException
                        ? "预览缓存读写失败，请检查本机缓存目录权限后重试。"
                        : exception.Message;
            await PublishPreviewStatusAsync("error", string.Empty, message);
        }
        finally
        {
            markupCancellation.Cancel();
            if (markupDownload != null)
            {
                try { await markupDownload; }
                catch { /* The request error was reported above, or its parent preview was cancelled. */ }
            }
        }
    }

    private async Task SaveCurrentMarkupAsync()
    {
        if (Interlocked.Exchange(ref previewMarkupSaveActive, 1) != 0)
        {
            return;
        }

        try
        {
            if (!previewDocumentReady || embeddedPreview == null
                || previewDocumentId is not Guid documentId
                || previewVersionId is not Guid versionId
                || string.IsNullOrWhiteSpace(previewMarkupDirectory))
            {
                throw new InvalidOperationException("当前预览尚未加载完成，不能保存批注。");
            }

            await PublishMarkupStatusAsync("saving", "正在保存批注…");
            Directory.CreateDirectory(previewMarkupDirectory);
            var requestedPath = Path.Combine(previewMarkupDirectory, $"review-{Guid.NewGuid():N}.markup");
            await embeddedPreview.SaveMarkupAsync(requestedPath);
            var generatedMarkupPath = await WaitForMarkupFileAsync(requestedPath, TimeSpan.FromSeconds(15));

            using var request = CreateApiRequest(HttpMethod.Put, $"/api/documents/{documentId}/versions/{versionId}/markup");
            using var input = new FileStream(generatedMarkupPath, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, true);
            request.Content = new StreamContent(input, 128 * 1024);
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            using var response = await apiClient.SendAsync(request);
            var responseText = await response.Content.ReadAsStringAsync();
            if (!response.IsSuccessStatusCode)
            {
                throw new InvalidOperationException(ReadApiError(responseText, "批注上传失败。"));
            }

            await PublishMarkupStatusAsync("saved", "批注已保存。切换图档时不会保存或修改源图纸。");
            var fingerprint = await ComputePreviewFingerprintAsync(generatedMarkupPath);
            if (previewDocumentId == documentId && previewVersionId == versionId) previewMarkupFingerprint = fingerprint;
        }
        catch (Exception exception)
        {
            await PublishMarkupStatusAsync("error", exception.Message);
        }
        finally
        {
            Interlocked.Exchange(ref previewMarkupSaveActive, 0);
        }
    }

    private async Task<bool> DownloadMarkupAsync(Guid documentId, Guid versionId, string targetPath, CancellationToken cancellationToken = default)
    {
        using var request = CreateApiRequest(HttpMethod.Get, $"/api/documents/{documentId}/versions/{versionId}/markup");
        using var response = await apiClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            if (File.Exists(targetPath)) File.Delete(targetPath);
            return false;
        }
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException(ReadApiError(await response.Content.ReadAsStringAsync(), "历史批注下载失败。"));
        }

        var temporaryPath = targetPath + $".{Guid.NewGuid():N}.download";
        try
        {
            using (var input = await response.Content.ReadAsStreamAsync())
            using (var output = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 128 * 1024, true))
            {
                await input.CopyToAsync(output, 128 * 1024, cancellationToken);
            }
            if (new FileInfo(temporaryPath).Length == 0)
            {
                throw new InvalidDataException("服务器返回的批注文件为空。");
            }
            cancellationToken.ThrowIfCancellationRequested();
            if (File.Exists(targetPath)) File.Delete(targetPath);
            File.Move(temporaryPath, targetPath);
            return true;
        }
        finally
        {
            if (File.Exists(temporaryPath)) File.Delete(temporaryPath);
        }
    }

    private static async Task<string> WaitForMarkupFileAsync(string requestedPath, TimeSpan timeout)
    {
        var directory = Path.GetDirectoryName(requestedPath) ?? throw new InvalidOperationException("批注缓存目录无效。");
        var prefix = Path.GetFileNameWithoutExtension(requestedPath);
        var deadline = DateTime.UtcNow + timeout;
        string? previousPath = null;
        long previousLength = -1;
        while (DateTime.UtcNow < deadline)
        {
            var candidate = Directory.EnumerateFiles(directory, $"{prefix}*.markup")
                .OrderByDescending(path => File.GetLastWriteTimeUtc(path))
                .FirstOrDefault(path => new FileInfo(path).Length > 0);
            if (candidate != null)
            {
                var length = new FileInfo(candidate).Length;
                if (string.Equals(candidate, previousPath, StringComparison.OrdinalIgnoreCase) && length == previousLength)
                {
                    return candidate;
                }
                previousPath = candidate;
                previousLength = length;
            }
            await Task.Delay(150);
        }

        throw new InvalidOperationException("eDrawings未生成有效的批注文件。");
    }

    private void EnsureEmbeddedPreview()
    {
        if (embeddedPreview != null)
        {
            return;
        }

        embeddedPreview = new ThreadedEDrawingsPreview();
        embeddedPreview.UserMessageRequested += message => Dispatcher.BeginInvoke(new Action(() =>
            WpfMessageBox.Show(this, message, "UPLM", MessageBoxButton.OK, MessageBoxImage.Information)));
        embeddedPreview.MarkupModifiedChanged += modified => Dispatcher.BeginInvoke(new Action(() =>
            _ = PublishMarkupStatusAsync(modified ? "dirty" : "clean", modified ? "批注尚未保存。" : string.Empty)));
        embeddedPreview.ComponentSelectionChanged += (path, name, configuration) =>
        {
            var generation = Volatile.Read(ref previewRequestGeneration);
            Dispatcher.BeginInvoke(new Action(() =>
                _ = PublishPreviewComponentAsync(generation, path, name, configuration)));
        };
        embeddedPreview.ComponentMenuRequested += (path, name, configuration, id) =>
        {
            var generation = Volatile.Read(ref previewRequestGeneration);
            Dispatcher.BeginInvoke(new Action(() =>
                _ = PublishPreviewComponentAsync(generation, path, name, configuration, menuId: id)));
        };
        embeddedPreview.ComponentActionRequested += (path, name, configuration, action) =>
        {
            var generation = Volatile.Read(ref previewRequestGeneration);
            Dispatcher.BeginInvoke(new Action(() =>
                _ = PublishPreviewComponentAsync(generation, path, name, configuration, action: action)));
        };
        EmbeddedPreviewHost.Child = embeddedPreview.HostControl;
        embeddedPreview.ApplyTheme(currentTheme);
    }

    private void DisposeEmbeddedPreview()
    {
        if (embeddedPreview == null) return;
        EmbeddedPreviewHost.Child = null;
        embeddedPreview.Dispose();
        embeddedPreview = null;
    }

    private void UpdatePreviewBounds(IReadOnlyDictionary<string, object> payload)
    {
        if (!TryReadNumber(payload, "left", out var left)
            || !TryReadNumber(payload, "top", out var top)
            || !TryReadNumber(payload, "width", out var width)
            || !TryReadNumber(payload, "height", out var height))
        {
            return;
        }

        TryReadNumber(payload, "viewportWidth", out var viewportWidth);
        TryReadNumber(payload, "viewportHeight", out var viewportHeight);
        var visible = !payload.TryGetValue("visible", out var visibleValue) || Convert.ToBoolean(visibleValue);
        previewBounds = new PreviewHostBounds(left, top, width, height, viewportWidth, viewportHeight, visible);
        ApplyPreviewSurfaces();
    }

    private void UpdateReviewOverlayBounds(IReadOnlyDictionary<string, object> payload)
    {
        if (!TryReadNumber(payload, "left", out var left)
            || !TryReadNumber(payload, "top", out var top)
            || !TryReadNumber(payload, "width", out var width)
            || !TryReadNumber(payload, "height", out var height))
        {
            return;
        }

        TryReadNumber(payload, "viewportWidth", out var viewportWidth);
        TryReadNumber(payload, "viewportHeight", out var viewportHeight);
        var visible = !payload.TryGetValue("visible", out var visibleValue) || Convert.ToBoolean(visibleValue);
        reviewOverlayBounds = new PreviewHostBounds(left, top, width, height, viewportWidth, viewportHeight, visible);
        reviewOverlaySuspended = false;
        ApplyReviewOverlayBounds();
    }

    private void UpdateReviewOverlayState(string stateJson, IReadOnlyDictionary<string, object> payload)
    {
        reviewOverlayVisible = payload.TryGetValue("visible", out var visibleValue) && Convert.ToBoolean(visibleValue);
        _ = reviewOverlay?.PublishStateAsync(stateJson);
        ApplyReviewOverlayBounds();
    }

    private void OnReviewOverlayMessageReceived(string messageJson)
    {
        var serializer = new JavaScriptSerializer();
        var message = serializer.Deserialize<Dictionary<string, object>>(messageJson);
        if (message == null || !message.TryGetValue("type", out var typeValue)) return;
        var type = typeValue as string;
        if (TryRecordUiDiagnostic(type, message)) return;
        if (type == "preview-host-command" && TryReadPayloadString(message, "command", out var previewCommand))
        {
            embeddedPreview?.ExecuteCommand(previewCommand);
            return;
        }

        if (type == "review-overlay-action")
        {
            WorkspaceView.CoreWebView2?.PostWebMessageAsJson(messageJson);
        }
    }

    private static bool TryRecordUiDiagnostic(string? type, Dictionary<string, object> message)
    {
        if (type != "client-diagnostic") return false;
        if (TryReadPayloadString(message, "uiVersion", out var build)) ClientDiagnostics.SetUiVersion(build);
        if (TryReadPayloadString(message, "message", out var detail))
        {
            var kind = TryReadPayloadString(message, "kind", out var level) && level == "error" ? "error" : "runtime";
            var action = TryReadPayloadString(message, "operation", out var operation) ? operation : "嵌入网页";
            var request = TryReadPayloadString(message, "requestId", out var id) ? id : string.Empty;
            ClientDiagnostics.Record(kind, action, detail, request);
        }
        return true;
    }

    private void ApplyPreviewSurfaces()
    {
        ApplyPreviewBounds();
        ApplyReviewOverlayBounds();
    }

    private void ApplyPreviewBounds()
    {
        if (!IsVisible || WindowState == WindowState.Minimized
            || previewHostSuspended || (!previewDocumentReady && !previewNativeOpening) || previewBounds is not { Visible: true } bounds
            || bounds.Width < 80 || bounds.Height < 80
            || WorkspaceView.ActualWidth <= 0 || WorkspaceView.ActualHeight <= 0)
        {
            PreviewFrame.Visibility = Visibility.Collapsed;
            return;
        }

        var scaleX = bounds.ViewportWidth > 0 ? WorkspaceView.ActualWidth / bounds.ViewportWidth : 1d;
        var scaleY = bounds.ViewportHeight > 0 ? WorkspaceView.ActualHeight / bounds.ViewportHeight : 1d;
        var origin = WorkspaceView.TranslatePoint(new System.Windows.Point(0, 0), PreviewOverlay);
        var viewportLeft = Math.Max(0, origin.X);
        var viewportTop = Math.Max(0, origin.Y);
        var viewportRight = Math.Min(PreviewOverlay.ActualWidth, origin.X + WorkspaceView.ActualWidth);
        var viewportBottom = Math.Min(PreviewOverlay.ActualHeight, origin.Y + WorkspaceView.ActualHeight);
        var requestedLeft = origin.X + bounds.Left * scaleX;
        var requestedTop = origin.Y + bounds.Top * scaleY;
        var left = Math.Max(viewportLeft, requestedLeft);
        var top = Math.Max(viewportTop, requestedTop);
        var right = Math.Min(viewportRight, requestedLeft + bounds.Width * scaleX);
        var bottom = Math.Min(viewportBottom, requestedTop + bounds.Height * scaleY);
        var width = Math.Max(0, right - left);
        var height = Math.Max(0, bottom - top);
        if (width < 80 || height < 80)
        {
            PreviewFrame.Visibility = Visibility.Collapsed;
            return;
        }

        var geometryChanged = !AreClose(System.Windows.Controls.Canvas.GetLeft(PreviewFrame), left)
            || !AreClose(System.Windows.Controls.Canvas.GetTop(PreviewFrame), top)
            || !AreClose(PreviewFrame.Width, width)
            || !AreClose(PreviewFrame.Height, height);
        var wasVisible = PreviewFrame.Visibility == Visibility.Visible;
        if (geometryChanged)
        {
            System.Windows.Controls.Canvas.SetLeft(PreviewFrame, left);
            System.Windows.Controls.Canvas.SetTop(PreviewFrame, top);
            PreviewFrame.Width = width;
            PreviewFrame.Height = height;
        }
        PreviewFrame.Visibility = Visibility.Visible;
        if (geometryChanged || !wasVisible)
        {
            embeddedPreview?.RefreshPreview();
        }
    }

    private static bool AreClose(double first, double second)
        => !double.IsNaN(first) && Math.Abs(first - second) < 0.1d;

    private void ApplyReviewOverlayBounds()
    {
        if (reviewOverlay == null
            || !IsVisible || WindowState == WindowState.Minimized
            || previewHostSuspended || reviewOverlaySuspended || !reviewOverlayVisible
            || reviewOverlayBounds is not { Visible: true } bounds
            || bounds.Width < 8 || bounds.Height < 8
            || WorkspaceView.ActualWidth <= 0 || WorkspaceView.ActualHeight <= 0)
        {
            HideReviewOverlay();
            return;
        }

        var scaleX = bounds.ViewportWidth > 0 ? WorkspaceView.ActualWidth / bounds.ViewportWidth : 1d;
        var scaleY = bounds.ViewportHeight > 0 ? WorkspaceView.ActualHeight / bounds.ViewportHeight : 1d;
        var origin = WorkspaceView.TranslatePoint(new System.Windows.Point(0, 0), RootGrid);
        var viewportLeft = Math.Max(0, origin.X);
        var viewportTop = Math.Max(0, origin.Y);
        var viewportRight = Math.Min(RootGrid.ActualWidth, origin.X + WorkspaceView.ActualWidth);
        var viewportBottom = Math.Min(RootGrid.ActualHeight, origin.Y + WorkspaceView.ActualHeight);
        var requestedLeft = origin.X + bounds.Left * scaleX;
        var requestedTop = origin.Y + bounds.Top * scaleY;
        var left = Math.Max(viewportLeft, requestedLeft);
        var top = Math.Max(viewportTop, requestedTop);
        var right = Math.Min(viewportRight, requestedLeft + bounds.Width * scaleX);
        var bottom = Math.Min(viewportBottom, requestedTop + bounds.Height * scaleY);
        var width = Math.Max(0, right - left);
        var height = Math.Max(0, bottom - top);
        if (width < 8 || height < 8)
        {
            HideReviewOverlay();
            return;
        }

        var screenPoint = RootGrid.PointToScreen(new System.Windows.Point(left, top));
        var presentationSource = PresentationSource.FromVisual(this);
        if (presentationSource?.CompositionTarget != null)
        {
            screenPoint = presentationSource.CompositionTarget.TransformFromDevice.Transform(screenPoint);
        }
        reviewOverlay.ShowAt(screenPoint.X, screenPoint.Y, width, height);
    }

    private void HideReviewOverlay()
    {
        reviewOverlay?.HideOverlay();
    }

    private void HideEmbeddedPreview(bool closeDocument)
    {
        reviewSheetTimer.Stop();
        Interlocked.Increment(ref previewRequestGeneration);
        previewRequestCancellation?.Cancel();
        previewHostSuspended = false;
        previewDocumentReady = false;
        previewRequestedDocumentId = null;
        PreviewFrame.Visibility = Visibility.Collapsed;
        if (closeDocument)
        {
            previewMarkupFingerprint = string.Empty;
            if (previewNativeOpening) previewClosePending = true;
            else embeddedPreview?.CloseDocument();
            previewDocumentId = null;
            previewVersionId = null;
            previewMarkupDirectory = string.Empty;
        }
    }

    private async Task PublishPreviewStatusAsync(string state, string fileName, string message,
        Guid? documentId = null, Guid? versionId = null)
    {
        if (WorkspaceView.CoreWebView2 == null)
        {
            return;
        }

        var detail = new { state, fileName, message, documentId, versionId };
        var script = $"window.dispatchEvent(new CustomEvent('pdm-preview-status', {{ detail: {Serialize(detail)} }}));";
        try
        {
            await WorkspaceView.CoreWebView2.ExecuteScriptAsync(script);
        }
        catch (InvalidOperationException)
        {
            // The WebView is closing with the client window.
        }
    }

    private async Task PublishPreviewComponentAsync(int generation, string path, string name, string configuration, int? menuId = null, string? action = null)
    {
        if (generation != previewRequestGeneration || !previewDocumentReady || previewHostSuspended
            || previewDocumentId is not Guid documentId || embeddedPreview?.IsShowingDocument(path) != true
            || WorkspaceView.CoreWebView2 == null) return;

        var detail = new { documentId, versionId = previewVersionId, name, configuration, menuId, action };
        try
        {
            await WorkspaceView.CoreWebView2.ExecuteScriptAsync(
                $"window.dispatchEvent(new CustomEvent('pdm-preview-component', {{ detail: {Serialize(detail)} }}));");
        }
        catch (InvalidOperationException)
        {
            // The WebView is closing with the client window.
        }
    }

    private async Task PublishLightweightPreviewAsync(Guid documentId)
    {
        var generation = Interlocked.Increment(ref lightweightPreviewGeneration);
        await Task.Delay(150);
        if (generation != lightweightPreviewGeneration || selectedDocumentId != documentId) return;

        await lightweightPreviewGate.WaitAsync();
        try
        {
            if (generation != lightweightPreviewGeneration || selectedDocumentId != documentId) return;
            var localFile = workspaceStateSnapshot?.Items.FirstOrDefault(item =>
                item.DocumentId == documentId
                && string.Equals(item.LocalState, "ReadOnlyCache", StringComparison.Ordinal)
                && File.Exists(item.FullPath));
            if (localFile == null)
            {
                await PublishLightweightPreviewStatusAsync(documentId, "unavailable", string.Empty, "本地没有可用的只读缓存缩略图。");
                return;
            }

            var dataUrl = await Task.Run(() => lightweightPreviewProvider.TryCreateDataUrl(localFile.FullPath));
            if (generation != lightweightPreviewGeneration || selectedDocumentId != documentId) return;
            if (string.IsNullOrWhiteSpace(dataUrl))
            {
                await PublishLightweightPreviewStatusAsync(documentId, "unavailable", string.Empty, "该只读缓存没有内嵌缩略图。");
                return;
            }
            await PublishLightweightPreviewStatusAsync(documentId, "ready", dataUrl!, string.Empty);
        }
        finally
        {
            lightweightPreviewGate.Release();
        }
    }

    private async Task PublishLightweightPreviewStatusAsync(Guid documentId, string state, string dataUrl, string message)
    {
        if (WorkspaceView.CoreWebView2 == null) return;
        var detail = new { documentId, state, dataUrl, message };
        var script = $"window.dispatchEvent(new CustomEvent('pdm-lightweight-preview-status', {{ detail: {Serialize(detail)} }}));";
        try
        {
            await WorkspaceView.CoreWebView2.ExecuteScriptAsync(script);
        }
        catch (InvalidOperationException)
        {
            // The WebView is closing with the client window.
        }
    }

    /// <summary>设计树缩略图：直接复用本地只读缓存文件的系统缩略图，供树行快速识别零件。</summary>
    private async Task PublishTreeThumbnailAsync(Guid documentId)
    {
        await treeThumbnailGate.WaitAsync();
        try
        {
            var localFile = workspaceStateSnapshot?.Items.FirstOrDefault(item =>
                item.DocumentId == documentId
                && string.Equals(item.LocalState, "ReadOnlyCache", StringComparison.Ordinal)
                && File.Exists(item.FullPath));
            var dataUrl = localFile == null
                ? null
                : await Task.Run(() => treeThumbnailProvider.TryCreateDataUrl(localFile.FullPath, 56, 40));
            await PublishTreeThumbnailStatusAsync(documentId, dataUrl);
        }
        finally
        {
            treeThumbnailGate.Release();
        }
    }

    private async Task PublishTreeThumbnailStatusAsync(Guid documentId, string? dataUrl)
    {
        if (WorkspaceView.CoreWebView2 == null) return;
        var detail = new { documentId, dataUrl = dataUrl ?? string.Empty };
        var script = $"window.dispatchEvent(new CustomEvent('pdm-tree-thumbnail-status', {{ detail: {Serialize(detail)} }}));";
        try
        {
            await WorkspaceView.CoreWebView2.ExecuteScriptAsync(script);
        }
        catch (InvalidOperationException)
        {
            // The WebView is closing with the client window.
        }
    }

    private async Task PublishMarkupStatusAsync(string state, string message)
    {
        if (WorkspaceView.CoreWebView2 == null)
        {
            return;
        }

        var detail = new { state, message };
        var script = $"window.dispatchEvent(new CustomEvent('pdm-preview-markup-status', {{ detail: {Serialize(detail)} }}));";
        try
        {
            await WorkspaceView.CoreWebView2.ExecuteScriptAsync(script);
        }
        catch (InvalidOperationException)
        {
            // The WebView is closing with the client window.
        }
    }

    private void DisposeClientResources()
    {
        if (!string.IsNullOrWhiteSpace(accessToken))
        {
            using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2)))
            using (var request = CreateApiRequest(HttpMethod.Post, "api/auth/logout"))
                try { using (var response = apiClient.SendAsync(request, timeout.Token).GetAwaiter().GetResult()) { } }
                catch (Exception error) { AppendClientDiagnostic("退出登录时未能连接服务器：" + error.Message); }
        }
        bootstrapLifetime.Cancel();
        if (reviewOverlay != null)
        {
            reviewOverlay.MessageReceived -= OnReviewOverlayMessageReceived;
            reviewOverlay.ActivityChanged -= ApplyPreviewSurfaces;
            reviewOverlay.Shutdown();
            reviewOverlay = null;
        }
        HideEmbeddedPreview(false);
        DisposeEmbeddedPreview();
        apiClient.Dispose();
        lightweightPreviewGate.Dispose();
        treeThumbnailGate.Dispose();
        bootstrapLifetime.Dispose();
    }

    private static bool TryReadNumber(IReadOnlyDictionary<string, object> payload, string name, out double value)
    {
        value = 0;
        if (!payload.TryGetValue(name, out var raw) || raw == null)
        {
            return false;
        }

        try
        {
            value = Convert.ToDouble(raw, System.Globalization.CultureInfo.InvariantCulture);
            return !double.IsNaN(value) && !double.IsInfinity(value);
        }
        catch (FormatException)
        {
            return false;
        }
        catch (InvalidCastException)
        {
            return false;
        }
    }

    private HttpRequestMessage CreateApiRequest(HttpMethod method, string path)
    {
        var request = new HttpRequestMessage(method, new Uri(new Uri(bootstrapConfiguration.ApiBaseUrl), path));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        if (!string.IsNullOrWhiteSpace(activeCompanyId)) request.Headers.Add("X-Company-Id", activeCompanyId);
        return request;
    }

    private static Task CopyVerifiedPreviewAsync(HttpContent content, string path, long expectedLength, string expectedSha256, CancellationToken cancellationToken) => Task.Run(async () =>
    {
        using var input = await content.ReadAsStreamAsync().ConfigureAwait(false);
        using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 256 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        using var hash = SHA256.Create();
        var buffer = new byte[256 * 1024];
        var elapsed = Stopwatch.StartNew();
        long length = 0;
        var reads = 0;
        var writes = 0;
        while (true)
        {
            var count = 0;
            while (count < buffer.Length)
            {
                var received = await input.ReadAsync(buffer, count, buffer.Length - count, cancellationToken).ConfigureAwait(false);
                reads++;
                if (received == 0) break;
                count += received;
            }
            if (count == 0) break;
            cancellationToken.ThrowIfCancellationRequested();
            length += count;
            if (length > expectedLength) throw new InvalidDataException("预览文件大小与版本记录不一致。");
            hash.TransformBlock(buffer, 0, count, buffer, 0);
            await output.WriteAsync(buffer, 0, count, cancellationToken).ConfigureAwait(false);
            writes++;
        }
        hash.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
        cancellationToken.ThrowIfCancellationRequested();
        if (length != expectedLength || !string.Equals(BitConverter.ToString(hash.Hash!).Replace("-", string.Empty), expectedSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("预览文件完整性校验失败，请重新下载预览。");
        ClientDiagnostics.Record("runtime", "预览下载校验", $"字节={length}；网络读取={reads}次；磁盘写入={writes}次；耗时={elapsed.ElapsedMilliseconds}毫秒");
    }, cancellationToken);

    private static async Task<bool> IsValidCacheAsync(string path, long expectedLength, string expectedSha256, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!File.Exists(path) || new FileInfo(path).Length != expectedLength) return false;
        return string.Equals(await ComputePreviewFingerprintAsync(path, cancellationToken), expectedSha256, StringComparison.OrdinalIgnoreCase);
    }

    private static Task<string> ComputePreviewFingerprintAsync(string path, CancellationToken cancellationToken = default) => Task.Run(() =>
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!File.Exists(path)) return string.Empty;
        using (var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 256 * 1024, FileOptions.SequentialScan))
        using (var hash = SHA256.Create())
        {
            var actual = BitConverter.ToString(hash.ComputeHash(input)).Replace("-", string.Empty);
            cancellationToken.ThrowIfCancellationRequested();
            return actual;
        }
    }, cancellationToken);

    private static string ReadApiError(string json, string fallback)
    {
        try
        {
            var problem = new JavaScriptSerializer().Deserialize<ProblemResponse>(json);
            return problem?.Detail ?? problem?.Title ?? fallback;
        }
        catch
        {
            return fallback;
        }
    }

    private sealed class VersionResponse
    {
        public Guid Id { get; set; }
        public long FileLength { get; set; }
        public string Sha256 { get; set; } = string.Empty;
        public DateTime CreatedAt { get; set; }
    }

    private sealed class ProblemResponse
    {
        public string? Title { get; set; }
        public string? Detail { get; set; }
    }

    private sealed class WorkspaceStateRequestContext
    {
        public WorkspaceStateRequestContext(
            Guid projectId,
            string projectCode,
            string currentUsername,
            IReadOnlyCollection<WorkspaceDocumentStateRequest> documents)
        {
            ProjectId = projectId;
            ProjectCode = projectCode;
            CurrentUsername = currentUsername;
            Documents = documents;
        }

        public Guid ProjectId { get; }
        public string ProjectCode { get; }
        public string CurrentUsername { get; }
        public IReadOnlyCollection<WorkspaceDocumentStateRequest> Documents { get; }
    }

    private sealed class PreviewHostBounds
    {
        public PreviewHostBounds(
            double left,
            double top,
            double width,
            double height,
            double viewportWidth,
            double viewportHeight,
            bool visible)
        {
            Left = left;
            Top = top;
            Width = width;
            Height = height;
            ViewportWidth = viewportWidth;
            ViewportHeight = viewportHeight;
            Visible = visible;
        }

        public double Left { get; }
        public double Top { get; }
        public double Width { get; }
        public double Height { get; }
        public double ViewportWidth { get; }
        public double ViewportHeight { get; }
        public bool Visible { get; }
    }
}
