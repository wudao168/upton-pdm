using System;
using System.IO;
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
    private TaskCompletionSource<bool> drawingThemeResume;

    private void OnDrawingToolDocumentChanged(string document)
    {
        drawingToolView?.InvalidateCurrentDesign(document);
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
                drawingToolView.RefreshActiveDocument(application?.IActiveDoc2?.GetPathName());
                drawingToolView.RefreshSystemTemplate();
                return;
            }
            var owner = new IntPtr(application?.IFrameObject()?.GetHWndx64() ?? 0);
            if (owner == IntPtr.Zero) owner = DialogWindowSizing.ResolveNativeOwner(pane.Handle);
            var runner = new DrawingToolRunner(application, work => RunDrawingToolNative(owner, work),
                path => IsReadOnlyPreviewPath(path) || IsHistoricalDerivedPath(path), AuthorizeDrawingOutputAsync, taskPaneContext, owner,
                OpenDrawingFromTool);
            runner.GenerationActive = active =>
            {
                if (active)
                    Interlocked.CompareExchange(ref drawingThemeResume,
                        new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously), null);
                else
                    Interlocked.Exchange(ref drawingThemeResume, null)?.TrySetResult(true);
            };
            runner.BatchScope = () => (apiClient?.EditJournalScope ?? "") + "\0" + (authenticatedUsername ?? "");
            runner.ReadTitleMapping = async stop =>
            {
                var client = apiClient;
                if (client?.IsAuthenticated != true) return null;
                var mappings = await client.GetBomPropertyMappingsAsync(stop);
                if (!ReferenceEquals(client, apiClient) || !client.IsAuthenticated) return null;
                return (key, fallback) => MappedSolidWorksProperty(mappings, key, fallback);
            };
            var view = new DrawingToolView(runner);
            view.ReadRelatedDrawings = RelatedDrawingsForSelection;
            drawingToolView = view;
            pane.ShowDrawingTool(view);
            view.RefreshActiveDocument(application?.IActiveDoc2?.GetPathName());
            view.RefreshSystemTemplate();
        }
        catch (Exception error)
        {
            LogDiagnostic("打开工程图工具", error);
            if (!disconnecting && !pane.IsDisposed) pane.SetDrawingToolStatus("暂时无法打开工程图工具，请重新点击「工程图」。");
        }
        finally { openingDrawingTool = false; }
    }

    private DrawingToolModel[] RelatedDrawingsForSelection(DrawingToolModel active, DrawingToolModel[] models)
    {
        var tree = currentTree;
        if (tree == null || !DrawingEngine.SamePath(active.Path, tree.FullPath)) return Array.Empty<DrawingToolModel>();

        // 复用当前设计树已取得的工程图关联，无需在筛选时扫描文件夹或重新打开模型。
        var nodes = EnumerateTree(tree).ToArray();
        var byDocument = nodes.Where(node => node.DocumentId.HasValue && node.Kind is CadDocumentKind.Part or CadDocumentKind.Assembly)
            .ToLookup(node => node.DocumentId.Value);
        var byModelPath = models.Where(model => model.ClassificationRead && Path.IsPathRooted(model.Path))
            .ToLookup(model => Path.GetFullPath(model.Path), StringComparer.OrdinalIgnoreCase);
        return nodes
            .Where(node => node.Kind == CadDocumentKind.Drawing &&
                (node.ReferencedModels.Count > 0 || node.RelatedModelDocumentId.HasValue) &&
                Path.IsPathRooted(node.FullPath) && DrawingToolProtocol.IsDrawing(node.FullPath))
            .GroupBy(node => Path.GetFullPath(node.FullPath), StringComparer.OrdinalIgnoreCase)
            .Where(drawings => File.Exists(drawings.Key))
            .Select(drawings => new DrawingToolModel
            {
                Path = drawings.Key,
                ReferencedClassifications = drawings.SelectMany(drawing =>
                    drawing.ReferencedModels.Count > 0 ? drawing.ReferencedModels :
                    drawing.RelatedModelDocumentId is Guid id ? byDocument[id] : Enumerable.Empty<CadTreeNode>())
                    .Where(reference => reference.Kind is CadDocumentKind.Part or CadDocumentKind.Assembly)
                    .SelectMany(ReferenceClassifications).Distinct().ToArray()
            }).ToArray();

        DrawingPartClassification[] ReferenceClassifications(CadTreeNode reference)
        {
            if (reference.Status == CadReferenceStatus.Virtual) return new[] { DrawingPartClassification.Virtual };
            if (!Path.IsPathRooted(reference.FullPath) || string.IsNullOrWhiteSpace(reference.Configuration))
                return Array.Empty<DrawingPartClassification>();
            var categories = byModelPath[Path.GetFullPath(reference.FullPath)]
                .Where(model => string.Equals(model.Configuration, reference.Configuration, StringComparison.OrdinalIgnoreCase))
                .Select(model => model.Classification).Distinct().Take(2).ToArray();
            return categories.Length == 1 ? categories : Array.Empty<DrawingPartClassification>();
        }
    }

    private void OpenDrawingFromTool(string path, bool readOnlyPreview,bool showCommitted)
    {
        if (readOnlyPreview && DrawingEngine.SamePath(application?.IActiveDoc2?.GetPathName(), path)) return;
        if (PdmDocumentIdentityStore.TryReadControlledMetadata(path, out var metadata))
        {
            if (metadata.ProjectId is not Guid project || metadata.VersionId is not Guid version)
                throw new DrawingToolException("图纸已纳入管理，版本信息不完整，请从工作区打开。");
            var mode = readOnlyPreview ? ControlledOpenMode.SpecificReadOnly : ControlledOpenMode.CurrentReference;
            BeginControlledOpenCore(project, metadata.DocumentId, mode, version, null, null, readOnlyPreview ? null : path);
            return;
        }
        if (readOnlyPreview)
            throw new DrawingToolException("无法核实预览工程图的版本，请从工作区打开。");
        QueueOpenDocument(path, CadDocumentKind.Drawing, string.Empty,openImmediately:showCommitted);
    }

    private async Task AuthorizeDrawingOutputAsync(string path, CancellationToken stop)
    {
        if (!PdmDocumentIdentityStore.IsControlledWorkspacePath(path)) return;

        var client = apiClient;
        var scope = client?.EditJournalScope;
        var username = authenticatedUsername;
        if (client?.IsAuthenticated != true || string.IsNullOrWhiteSpace(username))
            throw new DrawingToolAccessException("请先登录 PLM，再使用受控工作区的工程图。");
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
            throw new DrawingToolAccessException("登录或公司范围已变化，请重新核对工作区后再试。");
    }

    internal static DrawingPartClassification ReadCachedDrawingClassification(IModelDoc2 document,string configuration)
    {
        var extension=document.Extension;
        var keys=BatchPropertyStorageNames("分类");
        var prior=new System.Collections.Generic.HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result=DrawingPartClassification.Unclassified;
        foreach(var scope in new[]{configuration??"", ""}.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var manager=extension?.CustomPropertyManager[scope];
            if(manager==null) return DrawingPartClassification.Unreadable;
            var kind=DrawingSourcePolicy.Classify(manager,keys,prior);
            if(kind==DrawingPartClassification.Modified) return kind;
            if(DrawingSourcePolicy.Reason(kind)!=null || result==DrawingPartClassification.Unclassified) result=kind;
        }
        return result;
    }

    private DrawingToolEvent RunDrawingToolNative(IntPtr owner, Func<DrawingToolEvent> operation)
    {
        if (drawingToolNativeCall || workspaceOperationInProgress != 0 || controlledOpenInProgress != 0 || openOperationInProgress != 0
            || batchDialogInProgress != 0 || checkInOperationInProgress != 0 || treeRefreshInProgress != 0
            || refreshSuppressionDepth != 0)
            throw new DrawingHostBusyException("UPLM 正在处理图档或刷新设计树。", waitForIdle: true);
        ReconcileNativeCommandBeforeUserOperation();
        if (Volatile.Read(ref nativeFileOpenInProgress) != 0)
            throw new DrawingHostBusyException("SOLIDWORKS 正在加载图档或引用。", waitForIdle: true);
        if (IsSolidWorksCommandActive())
            throw new DrawingHostBusyException("SOLIDWORKS 仍有活动命令，请完成或取消该命令后重试。");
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
