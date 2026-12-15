using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using Upton.Pdm.SolidWorks.Drawing;

namespace Upton.Pdm.SolidWorks;

public sealed partial class PdmAddin
{
    private bool drawingToolNativeCall;
    private DrawingToolView drawingToolView;
    private bool openingDrawingTool;

    private void OnDrawingToolDocumentChanged()
    {
        drawingToolView?.InvalidateCurrentDesign();
        taskPaneControl?.RestoreDesignTreeAfterDocumentChange();
    }

    private void OnDrawingToolRequested(object sender, EventArgs args)
    {
        var pane = taskPaneControl;
        if (openingDrawingTool || disconnecting || pane?.IsDisposed != false) return;
        var taskPaneContext = GetTaskPaneSynchronizationContext();
        if (!taskPaneContext.IsCurrentThread)
        {
            taskPaneContext.Post(_ => OnDrawingToolRequested(sender, args), null);
            return;
        }
        openingDrawingTool = true;
        try
        {
            if (drawingToolView?.IsDisposed == false)
            {
                pane.ShowDrawingTool(drawingToolView);
                drawingToolView.RefreshSystemTemplate();
                return;
            }
            var owner = new IntPtr(application?.IFrameObject()?.GetHWndx64() ?? 0);
            if (owner == IntPtr.Zero) owner = DialogWindowSizing.ResolveNativeOwner(pane.Handle);
            var runner = new DrawingToolRunner(application, work => RunDrawingToolNative(owner, work),
                path => IsReadOnlyPreviewPath(path) || IsHistoricalDerivedPath(path), AuthorizeDrawingOutputAsync, taskPaneContext);
            var view = new DrawingToolView(runner);
            drawingToolView = view;
            pane.ShowDrawingTool(view);
            view.RefreshSystemTemplate();
        }
        catch (Exception error)
        {
            LogDiagnostic("打开工程图工具", error);
            if (!disconnecting && !pane.IsDisposed) pane.SetDrawingToolStatus("暂时无法打开工程图工具，请重新点击「工程图」。");
        }
        finally { openingDrawingTool = false; }
    }

    private async Task AuthorizeDrawingOutputAsync(string path, CancellationToken stop)
    {
        if (!PdmDocumentIdentityStore.IsControlledWorkspacePath(path)) return;

        var client = apiClient;
        var scope = client?.EditJournalScope;
        var username = authenticatedUsername;
        if (client?.IsAuthenticated != true || string.IsNullOrWhiteSpace(username))
            throw new DrawingToolAccessException("请先登录 PLM，再向受控工作区生成工程图。");
        using var token = CancellationTokenSource.CreateLinkedTokenSource(stop, lifetime?.Token ?? CancellationToken.None);
        bool authorized;
        try { authorized = await client.CanUseDrawingToolAsync(token.Token); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception error)
        {
            throw new DrawingToolAccessException("无法核对受控工作区的出图权限，请检查 PLM 连接后重试。", error);
        }
        if (!authorized)
            throw new DrawingToolAccessException("当前账号未获得「使用设计工具」权限，请在权限中心核对。");
        token.Token.ThrowIfCancellationRequested();
        if (!ReferenceEquals(apiClient, client) || client.IsAuthenticated != true
            || client.EditJournalScope != scope || authenticatedUsername != username)
            throw new DrawingToolAccessException("登录或公司范围已变化，请重新生成工程图。");
    }

    internal static string ReadCachedDrawingClassification(IModelDoc2 document, string configuration)
    {
        var extension = document.Extension;
        foreach (var scope in new[] { configuration ?? string.Empty, string.Empty }.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var manager = extension?.CustomPropertyManager[scope];
            if (manager == null) continue;
            foreach (var name in BatchPropertyStorageNames("分类"))
            {
                var result = manager.Get6(name, true, out var raw, out var resolved, out var wasResolved, out _);
                if (result != (int)swCustomInfoGetResult_e.swCustomInfoGetResult_NotPresent)
                    return (wasResolved ? resolved : raw)?.Trim() ?? string.Empty;
            }
        }
        return string.Empty;
    }

    private DrawingToolEvent RunDrawingToolNative(IntPtr owner, Func<DrawingToolEvent> operation)
    {
        if (drawingToolNativeCall || IsSolidWorksCommandActive()
            || workspaceOperationInProgress != 0 || controlledOpenInProgress != 0 || openOperationInProgress != 0
            || batchDialogInProgress != 0 || checkInOperationInProgress != 0 || treeRefreshInProgress != 0
            || refreshSuppressionDepth != 0)
            throw new DrawingSessionException("SOLIDWORKS 正在执行其他操作，请完成当前操作后再使用工程图工具。");
        drawingToolNativeCall = true;
        try
        {
            using var blocked = DialogWindowSizing.BlockOwnerInput(owner);
            return operation();
        }
        finally { drawingToolNativeCall = false; }
    }
}

internal sealed partial class PdmApiClient
{
    internal async Task<bool> CanUseDrawingToolAsync(CancellationToken token)
    {
        var mine = await GetJsonAsync<DrawingToolPermissions>("api/authorization-center/mine", token).ConfigureAwait(false);
        return mine?.Permissions?.Contains(DrawingToolProtocol.Permission, StringComparer.Ordinal) == true;
    }

    private sealed class DrawingToolPermissions
    {
        public string[] Permissions { get; set; }
    }
}

internal sealed class DrawingToolAccessException : Exception
{
    internal DrawingToolAccessException(string message, Exception innerException = null) : base(message, innerException) { }
}
