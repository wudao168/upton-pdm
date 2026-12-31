using System;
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
    private readonly HashSet<string> closedReminderIds = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> closingReminderIds = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<DesktopReminderMessage> desktopReminderMessages = new();
    private DispatcherTimer? desktopReminderTimer;
    private DesktopNotificationPopup? desktopReminderPopup;
    private string? desktopReminderUsername;
    private string? desktopReminderCompany;
    private CancellationTokenSource? desktopReminderRequest;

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
        closedReminderIds.Clear();
        closingReminderIds.Clear();
        CloseDesktopReminder();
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
        CloseDesktopReminder();
        PublishDesktopReminderState(false);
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
            using var request = CreateDesktopReminderRequest(HttpMethod.Get, "/api/notifications/mine?take=1&includePopups=true&persistentPopups=true");
            using var response = await apiClient.SendAsync(request, requestLifetime.Token);
            if (!IsCurrent()) return;
            if (response.StatusCode == HttpStatusCode.Unauthorized || response.StatusCode == HttpStatusCode.Forbidden)
            {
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
        if (inbox.ActivePopupNotifications == null) return;
        var active = inbox.ActivePopupNotifications.Where(message => Guid.TryParse(message.Id, out _) && !closedReminderIds.Contains(message.Id))
            .ToDictionary(message => message.Id, StringComparer.OrdinalIgnoreCase);
        var details = inbox.PopupDetails ?? Array.Empty<DesktopReminderPopupDetails>();
        var ordered = new List<DesktopReminderMessage>();
        foreach (var detail in details)
        {
            if (!active.TryGetValue(detail.NotificationId, out var message)) continue;
            message.Popup = detail;
            ordered.Add(message);
            active.Remove(detail.NotificationId);
        }
        ordered.AddRange(active.Values);
        if (desktopReminderMessages.Count == ordered.Count && desktopReminderMessages.Zip(ordered,
                (previous, current) => previous.HasSameDisplayAs(current)).All(same => same)) return;
        desktopReminderMessages.Clear();
        desktopReminderMessages.AddRange(ordered);
        RefreshDesktopReminderPopup();
    }

    private void RefreshDesktopReminderPopup()
    {
        if (!interactiveSurfacesSuspended || desktopReminderMessages.Count == 0)
        {
            CloseDesktopReminder();
            return;
        }
        try
        {
            var popup = desktopReminderPopup ?? CreateDesktopReminderPopup();
            popup.ShowMessages(desktopReminderMessages);
            if (!popup.IsVisible) popup.ShowOnMonitor(this);
        }
        catch (Exception error) when (error is InvalidOperationException or COMException)
        {
            CloseDesktopReminder();
            ClientDiagnostics.Record("warning", "显示桌面消息提醒失败", error.GetType().Name);
        }
    }

    private DesktopNotificationPopup CreateDesktopReminderPopup()
    {
        var popup = new DesktopNotificationPopup(currentTheme);
        desktopReminderPopup = popup;
        popup.Closed += (_, _) =>
        {
            if (!ReferenceEquals(desktopReminderPopup, popup)) return;
            desktopReminderPopup = null;
            desktopReminderMessages.Clear();
        };
        popup.DismissRequested += id => _ = DismissDesktopReminderAsync(id);
        popup.ViewRequested += id =>
        {
            var payload = new { id, companyId = desktopReminderCompany, username = desktopReminderUsername };
            RestoreFromNotificationArea();
            PostDesktopReminderMessage("desktop-notification-open", payload);
        };
        return popup;
    }

    private HttpRequestMessage CreateDesktopReminderRequest(HttpMethod method, string path)
    {
        var request = CreateApiRequest(method, path);
        var proof = ClientDeviceIdentity.Headers(request.Method.Method, request.RequestUri!, request.Headers.Authorization?.ToString() ?? "");
        request.Headers.Add("X-UPLM-Device", proof.Item1);
        request.Headers.Add("X-UPLM-Proof", proof.Item2);
        return request;
    }

    private async Task DismissDesktopReminderAsync(string id)
    {
        if (!Guid.TryParse(id, out var notificationId) || desktopReminderUsername == null || !closingReminderIds.Add(id)) return;
        var token = accessToken;
        var company = desktopReminderCompany;
        var apiBase = bootstrapConfiguration.ApiBaseUrl;
        bool IsCurrent() => token == accessToken && company == desktopReminderCompany && apiBase == bootstrapConfiguration.ApiBaseUrl;
        try
        {
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(bootstrapLifetime.Token);
            lifetime.CancelAfter(TimeSpan.FromSeconds(12));
            using var request = CreateDesktopReminderRequest(HttpMethod.Post, $"/api/notification-reminders/popup/{notificationId:D}/dismiss");
            using var response = await apiClient.SendAsync(request, lifetime.Token);
            response.EnsureSuccessStatusCode();
            if (!IsCurrent()) return;
            closedReminderIds.Add(id);
            desktopReminderMessages.RemoveAll(message => string.Equals(message.Id, id, StringComparison.OrdinalIgnoreCase));
            RefreshDesktopReminderPopup();
            PublishDesktopReminderState(interactiveSurfacesSuspended);
        }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException)
        {
            if (IsCurrent()) desktopReminderPopup?.ShowCloseError();
            ClientDiagnostics.Record("warning", "关闭桌面消息提醒失败", error.GetType().Name);
        }
        finally
        {
            if (IsCurrent()) closingReminderIds.Remove(id);
        }
    }

    private void CloseDesktopReminder()
    {
        var popup = desktopReminderPopup;
        desktopReminderPopup = null;
        desktopReminderMessages.Clear();
        popup?.CloseFromOwner();
    }

    private void PublishDesktopReminderState(bool background)
    {
        if (desktopReminderUsername == null) return;
        PostDesktopReminderMessage("desktop-notification-state", new
        {
            background,
            companyId = desktopReminderCompany,
            username = desktopReminderUsername,
            closedIds = closedReminderIds.ToArray()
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
    public DesktopReminderMessage[]? ActivePopupNotifications { get; set; }
    public DesktopReminderPopupDetails[]? PopupDetails { get; set; }
}

internal sealed class DesktopReminderMessage
{
    public string Category { get; set; } = "";
    public string SourceKey { get; set; } = "";
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public string Content { get; set; } = "";
    public string? ReadAt { get; set; }
    public string? ResolvedAt { get; set; }
    public DesktopReminderPopupDetails? Popup { get; set; }

    internal bool HasSameDisplayAs(DesktopReminderMessage other)
    {
        var left = Popup;
        var right = other.Popup;
        return Id == other.Id && Category == other.Category && SourceKey == other.SourceKey
            && ReadAt == other.ReadAt && ResolvedAt == other.ResolvedAt
            && Title == other.Title && Content == other.Content && left?.Important == right?.Important
            && left?.Title == right?.Title && left?.Emphasis == right?.Emphasis && left?.Requirement == right?.Requirement
            && left?.ViewLabel == right?.ViewLabel && FieldsOf(left).SequenceEqual(FieldsOf(right));
    }

    private static IEnumerable<(string Label, string Value)> FieldsOf(DesktopReminderPopupDetails? detail) =>
        (detail?.Fields ?? Array.Empty<DesktopReminderPopupField>()).Select(field => (field.Label, field.Value));
}

internal sealed class DesktopReminderPopupDetails
{
    public string NotificationId { get; set; } = "";
    public string Title { get; set; } = "";
    public bool Important { get; set; }
    public string? Emphasis { get; set; }
    public string? Requirement { get; set; }
    public DesktopReminderPopupField[]? Fields { get; set; }
    public string ViewLabel { get; set; } = "";
}

internal sealed class DesktopReminderPopupField
{
    public string Label { get; set; } = "";
    public string Value { get; set; } = "";
}
