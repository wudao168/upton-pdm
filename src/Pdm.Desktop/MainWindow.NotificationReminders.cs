using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Threading;
using Upton.Pdm.ClientShared;

namespace Upton.Pdm.Desktop;

public partial class MainWindow
{
    private static readonly TimeSpan NotificationPollingInterval = TimeSpan.FromSeconds(30);
    private readonly HashSet<string> observedNotificationIds = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> backgroundPopupIds = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<DesktopReminderMessage> pendingDesktopReminders = new();
    private DispatcherTimer? desktopReminderTimer;
    private DesktopNotificationPopup? desktopReminderPopup;
    private string? desktopReminderPopupId;
    private string? desktopReminderUsername;
    private string? desktopReminderCompany;
    private CancellationTokenSource? desktopReminderRequest;
    private bool desktopReminderBaselineReady;

    private void SetDesktopReminderSession(string? username)
    {
        if (string.Equals(desktopReminderUsername, username, StringComparison.OrdinalIgnoreCase)
            && string.Equals(desktopReminderCompany, activeCompanyId, StringComparison.OrdinalIgnoreCase)) return;

        ResetDesktopReminders();
        if (string.IsNullOrWhiteSpace(username) || string.IsNullOrWhiteSpace(activeCompanyId)) return;
        desktopReminderUsername = username;
        desktopReminderCompany = activeCompanyId;
        if (interactiveSurfacesSuspended) StartBackgroundReminders();
    }

    private void ResetDesktopReminders()
    {
        desktopReminderTimer?.Stop();
        desktopReminderRequest?.Cancel();
        observedNotificationIds.Clear();
        backgroundPopupIds.Clear();
        pendingDesktopReminders.Clear();
        CloseDesktopReminder();
        desktopReminderBaselineReady = false;
        desktopReminderUsername = null;
        desktopReminderCompany = null;
    }

    private bool IsDesktopReminderUiOrigin(string source)
    {
        if (!Uri.TryCreate(source, UriKind.Absolute, out var incoming)) return false;
        if (incoming.Scheme == Uri.UriSchemeHttps && incoming.IsDefaultPort
            && string.Equals(incoming.Host, localUiHostName, StringComparison.OrdinalIgnoreCase)) return true;
        return Uri.TryCreate(bootstrapConfiguration.UiBaseUrl, UriKind.Absolute, out var configured)
            && string.Equals(incoming.GetLeftPart(UriPartial.Authority), configured.GetLeftPart(UriPartial.Authority),
                StringComparison.OrdinalIgnoreCase);
    }

    private void ObserveForegroundReminders(IReadOnlyDictionary<string, object> message, string source)
    {
        if (interactiveSurfacesSuspended || desktopReminderUsername == null || !IsDesktopReminderUiOrigin(source)
            || !message.TryGetValue("payload", out var payloadValue) || payloadValue is not Dictionary<string, object> payload
            || !TryReadPayloadString(message, "username", out var username) || !TryReadPayloadString(message, "companyId", out var companyId)
            || !string.Equals(username, desktopReminderUsername, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(companyId, desktopReminderCompany, StringComparison.OrdinalIgnoreCase)
            || !payload.TryGetValue("notificationIds", out var value) || value is not IEnumerable ids) return;

        foreach (var id in ids.OfType<string>().Where(id => Guid.TryParse(id, out _))) observedNotificationIds.Add(id);
        desktopReminderBaselineReady = true;
    }

    private void StartBackgroundReminders()
    {
        if (desktopReminderUsername == null || string.IsNullOrWhiteSpace(accessToken)) return;
        PublishDesktopReminderState(true);
        if (desktopReminderTimer == null)
        {
            desktopReminderTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = NotificationPollingInterval };
            desktopReminderTimer.Tick += (_, _) => _ = ReadBackgroundRemindersAsync();
        }
        desktopReminderTimer.Start();
        _ = ReadBackgroundRemindersAsync();
    }

    private void StopBackgroundReminders()
    {
        desktopReminderTimer?.Stop();
        desktopReminderRequest?.Cancel();
        foreach (var pending in pendingDesktopReminders) observedNotificationIds.Remove(pending.Id);
        pendingDesktopReminders.Clear();
        CloseDesktopReminder();
        PublishDesktopReminderState(false);
        backgroundPopupIds.Clear();
    }

    private async Task ReadBackgroundRemindersAsync()
    {
        if (!interactiveSurfacesSuspended || desktopReminderRequest != null || desktopReminderUsername == null
            || showingServerSettings || string.IsNullOrWhiteSpace(accessToken)) return;

        var token = accessToken;
        var company = desktopReminderCompany;
        var apiBase = bootstrapConfiguration.ApiBaseUrl;
        using var requestLifetime = CancellationTokenSource.CreateLinkedTokenSource(bootstrapLifetime.Token);
        desktopReminderRequest = requestLifetime;
        requestLifetime.CancelAfter(TimeSpan.FromSeconds(12));
        bool IsCurrent() => !requestLifetime.IsCancellationRequested && interactiveSurfacesSuspended && token == accessToken
            && string.Equals(company, desktopReminderCompany, StringComparison.OrdinalIgnoreCase)
            && string.Equals(apiBase, bootstrapConfiguration.ApiBaseUrl, StringComparison.OrdinalIgnoreCase);
        try
        {
            using var request = CreateApiRequest(HttpMethod.Get, "/api/notifications/mine?take=200&includePopups=true");
            var proof = ClientDeviceIdentity.Headers(request.Method.Method, request.RequestUri!, request.Headers.Authorization?.ToString() ?? "");
            request.Headers.Add("X-UPLM-Device", proof.Item1);
            request.Headers.Add("X-UPLM-Proof", proof.Item2);
            using var response = await apiClient.SendAsync(request, requestLifetime.Token);
            if (!IsCurrent()) return;
            if (response.StatusCode == HttpStatusCode.Unauthorized || response.StatusCode == HttpStatusCode.Forbidden)
            {
                pendingDesktopReminders.Clear();
                CloseDesktopReminder();
                return;
            }
            response.EnsureSuccessStatusCode();

            var json = await response.Content.ReadAsStringAsync();
            if (json.TrimStart().StartsWith("[", StringComparison.Ordinal)) return;
            var inbox = new JavaScriptSerializer().Deserialize<DesktopReminderInbox>(json);
            if (inbox != null && IsCurrent()) ReceiveBackgroundReminders(inbox);
        }
        catch (OperationCanceledException) when (requestLifetime.IsCancellationRequested) { }
        catch (Exception error)
        {
            ClientDiagnostics.Record("warning", "后台消息提醒读取失败", error.GetType().Name);
        }
        finally
        {
            desktopReminderRequest = null;
        }
    }

    private void ReceiveBackgroundReminders(DesktopReminderInbox inbox)
    {
        var eligible = new HashSet<string>(inbox.PopupNotificationIds ?? Array.Empty<string>(), StringComparer.OrdinalIgnoreCase);
        if (desktopReminderPopupId != null && !eligible.Contains(desktopReminderPopupId)) CloseDesktopReminder();
        pendingDesktopReminders.RemoveAll(message => !eligible.Contains(message.Id));
        foreach (var message in (inbox.Notifications ?? Array.Empty<DesktopReminderMessage>()).Reverse())
        {
            if (!Guid.TryParse(message.Id, out _) || !observedNotificationIds.Add(message.Id)) continue;
            if (desktopReminderBaselineReady && eligible.Contains(message.Id)) pendingDesktopReminders.Add(message);
        }

        desktopReminderBaselineReady = true;
        ShowNextDesktopReminder();
    }

    private void ShowNextDesktopReminder()
    {
        if (desktopReminderPopup != null || !interactiveSurfacesSuspended || pendingDesktopReminders.Count == 0) return;

        var message = pendingDesktopReminders[0];
        pendingDesktopReminders.RemoveAt(0);
        var popup = new DesktopNotificationPopup(message.Title, message.Content, pendingDesktopReminders.Count);
        desktopReminderPopup = popup;
        desktopReminderPopupId = message.Id;
        popup.Closed += (_, _) =>
        {
            if (!ReferenceEquals(desktopReminderPopup, popup)) return;
            desktopReminderPopup = null;
            desktopReminderPopupId = null;
            ShowNextDesktopReminder();
        };
        popup.ViewRequested += (_, _) =>
        {
            var payload = new { id = message.Id, companyId = desktopReminderCompany, username = desktopReminderUsername };
            RestoreFromNotificationArea();
            PostDesktopReminderMessage("desktop-notification-open", payload);
        };
        try
        {
            popup.ShowOnMonitor(this);
            backgroundPopupIds.Add(message.Id);
        }
        catch (Exception error) when (error is InvalidOperationException or COMException)
        {
            CloseDesktopReminder();
            observedNotificationIds.Remove(message.Id);
            ClientDiagnostics.Record("warning", "显示桌面消息提醒失败", error.GetType().Name);
        }
    }

    private void CloseDesktopReminder()
    {
        var popup = desktopReminderPopup;
        desktopReminderPopup = null;
        desktopReminderPopupId = null;
        popup?.Close();
    }

    private void PublishDesktopReminderState(bool background)
    {
        if (desktopReminderUsername == null) return;
        PostDesktopReminderMessage("desktop-notification-state", new
        {
            background,
            companyId = desktopReminderCompany,
            username = desktopReminderUsername,
            popupIds = backgroundPopupIds.ToArray()
        });
    }

    private void PostDesktopReminderMessage(string type, object payload)
    {
        try
        {
            var webView = WorkspaceView.CoreWebView2;
            if (webView == null || !IsDesktopReminderUiOrigin(webView.Source)) return;
            webView.PostWebMessageAsJson(new JavaScriptSerializer().Serialize(new { type, payload }));
        }
        catch (Exception error) when (error is InvalidOperationException or COMException)
        {
            ClientDiagnostics.Record("warning", "同步桌面消息提醒状态失败", error.GetType().Name);
        }
    }
}

internal sealed class DesktopReminderInbox
{
    public DesktopReminderMessage[]? Notifications { get; set; }
    public string[]? PopupNotificationIds { get; set; }
}

internal sealed class DesktopReminderMessage
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public string Content { get; set; } = "";
}
