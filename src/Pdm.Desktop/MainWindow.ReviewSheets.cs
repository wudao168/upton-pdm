using System;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using Upton.Pdm.ClientShared;

namespace Upton.Pdm.Desktop;

public partial class MainWindow
{
    private readonly DispatcherTimer reviewSheetTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private int reviewSheetReads;
    private bool reviewSheetFailureLogged;

    private bool ReviewDrawingVisible => IsVisible && WindowState != WindowState.Minimized
        && !previewHostSuspended && !interactiveSurfacesSuspended && PreviewFrame.IsVisible
        && (IsActive || reviewOverlay?.IsActive == true);

    private async Task PublishReviewSheetAsync(int? requestedPage = null)
    {
        // 定时读取不排队。显式翻页仍走预览 STA 的串行队列。
        if (!reviewSheetTimer.IsEnabled || !previewDocumentReady || embeddedPreview == null
            || previewDocumentId is not Guid documentId || previewVersionId is not Guid versionId
            || (reviewSheetReads != 0 && requestedPage == null)) return;

        var generation = previewRequestGeneration;
        reviewSheetReads++;
        try
        {
            (int Page, int Count) sheet = default;
            if (ReviewDrawingVisible)
                sheet = await embeddedPreview.ReadReviewSheetAsync(requestedPage);
            if (generation != previewRequestGeneration || !reviewSheetTimer.IsEnabled
                || WorkspaceView.CoreWebView2 == null) return;

            // 键鼠输入可能发生在原生预览或批注浮层，主 WebView 不一定收到 DOM 事件。
            var input = new LastInputInfo { Size = (uint)Marshal.SizeOf<LastInputInfo>() };
            var active = sheet.Count > 0 && ReviewDrawingVisible && GetLastInputInfo(ref input);
            var detail = new
            {
                documentId, versionId, page = sheet.Page, pageCount = sheet.Count, active,
                idleSeconds = active ? unchecked((uint)Environment.TickCount - input.Tick) / 1000d : 0
            };
            await WorkspaceView.CoreWebView2.ExecuteScriptAsync(
                $"window.dispatchEvent(new CustomEvent('pdm-review-sheet', {{ detail: {Serialize(detail)} }}));");
        }
        catch (Exception error)
        {
            if (generation != previewRequestGeneration || reviewSheetFailureLogged) return;
            reviewSheetFailureLogged = true;
            ClientDiagnostics.Record("error", "读取送审图页", error.ToString());
        }
        finally { reviewSheetReads--; }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LastInputInfo
    {
        internal uint Size;
        internal uint Tick;
    }

    [DllImport("user32.dll")]
    private static extern bool GetLastInputInfo(ref LastInputInfo input);
}
