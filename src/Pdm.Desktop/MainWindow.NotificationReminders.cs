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
    private readonly List<DesktopReminderMessage> desktopReminderMessages = new();
    private DispatcherTimer? desktopReminderTimer;
    private DesktopNotificationPopup? desktopReminderPopup;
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
        var visible = new Dictionary<string, DesktopReminderMessage>(StringComparer.OrdinalIgnoreCase);
        var unseen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var messages = inbox.Notifications ?? Array.Empty<DesktopReminderMessage>();
        foreach (var message in messages)
        {
            if (!Guid.TryParse(message.Id, out _)) continue;
            var isNew = observedNotificationIds.Add(message.Id);
            if (!eligible.Contains(message.Id)) continue;
            visible[message.Id] = message;
            if (desktopReminderBaselineReady && isNew) unseen.Add(message.Id);
        }

        var details = inbox.PopupDetails ?? Array.Empty<DesktopReminderPopupDetails>();
        foreach (var detail in details)
        {
            if (visible.TryGetValue(detail.NotificationId, out var message)) message.Popup = detail;
        }
        var changed = desktopReminderMessages.RemoveAll(message => !visible.ContainsKey(message.Id)) > 0 || unseen.Count > 0;
        for (var i = 0; i < desktopReminderMessages.Count; i++)
        {
            var previous = desktopReminderMessages[i];
            var current = visible[previous.Id];
            if (previous.HasSameDisplayAs(current)) continue;
            desktopReminderMessages[i] = current;
            changed = true;
        }

        // The server orders the new batch. Older servers still display messages in arrival order.
        foreach (var detail in details)
        {
            if (unseen.Remove(detail.NotificationId)) desktopReminderMessages.Add(visible[detail.NotificationId]);
        }
        for (var i = messages.Length - 1; i >= 0 && unseen.Count > 0; i--)
        {
            var message = messages[i];
            if (unseen.Remove(message.Id)) desktopReminderMessages.Add(message);
        }

        desktopReminderBaselineReady = true;
        if (changed) RefreshDesktopReminderPopup();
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
            var ordered = desktopReminderMessages.OrderByDescending(message => message.Popup?.Important == true).ToArray();
            popup.ShowMessages(ordered);
            if (!popup.IsVisible) popup.ShowOnMonitor(this);
            backgroundPopupIds.UnionWith(ordered.Select(message => message.Id));
        }
        catch (Exception error) when (error is InvalidOperationException or COMException)
        {
            foreach (var message in desktopReminderMessages)
                if (!backgroundPopupIds.Contains(message.Id)) observedNotificationIds.Remove(message.Id);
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
        popup.DismissRequested += id =>
        {
            desktopReminderMessages.RemoveAll(message => string.Equals(message.Id, id, StringComparison.OrdinalIgnoreCase));
            RefreshDesktopReminderPopup();
        };
        popup.ViewRequested += id =>
        {
            var payload = new { id, companyId = desktopReminderCompany, username = desktopReminderUsername };
            RestoreFromNotificationArea();
            PostDesktopReminderMessage("desktop-notification-open", payload);
        };
        return popup;
    }

    private void CloseDesktopReminder()
    {
        var popup = desktopReminderPopup;
        desktopReminderPopup = null;
        desktopReminderMessages.Clear();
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
    public DesktopReminderPopupDetails[]? PopupDetails { get; set; }
}

internal sealed class DesktopReminderMessage
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public string Content { get; set; } = "";
    public DesktopReminderPopupDetails? Popup { get; set; }

    internal bool HasSameDisplayAs(DesktopReminderMessage other)
    {
        var left = Popup;
        var right = other.Popup;
        return Title == other.Title && Content == other.Content && left?.Important == right?.Important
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
