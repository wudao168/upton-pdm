using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SolidWorks.Interop.sldworks;

namespace Upton.Pdm.SolidWorks;

public sealed partial class PdmAddin
{
    private CadOperationProgressSession propertyReadProgress;

    private async Task<IReadOnlyList<BatchPropertyEditItem>> ReadPropertyWindowItemsAsync(
        IReadOnlyList<BatchOperationItem> operationItems,
        IReadOnlyDictionary<CadDocumentKind, IReadOnlyList<string>> nativePropertyCards,
        CadOperationProgressSession progress, Func<Task> checkReadControl, Action checkWindowContext)
    {
        const int MaximumFilesPerSlice = 8;
        const int MaximumSliceMilliseconds = 80;
        var result = new List<BatchPropertyEditItem>();
        var slice = System.Diagnostics.Stopwatch.StartNew();
        var completed = 0;
        var filesInSlice = 0;
        await checkReadControl();
        checkWindowContext();
        foreach (var item in EnumerateBatchPropertyEditItems(operationItems, string.Empty, string.Empty, nativePropertyCards,
            (message, read, total) =>
            {
                if (progress.IsStopping) throw new OperationCanceledException();
                progress.Report(message, read, total);
            }))
        {
            if (item != null) result.Add(item);
            completed++;
            if (completed >= operationItems.Count) break;
            if (progress.IsStopping || progress.IsPaused)
            {
                await checkReadControl();
                checkWindowContext();
                filesInSlice = 0;
                slice.Restart();
                continue;
            }
            if (++filesInSlice < MaximumFilesPerSlice && slice.ElapsedMilliseconds < MaximumSliceMilliseconds) continue;
            // A hidden read and its cleanup have both returned. Never yield while a temporary
            // document or property manager is being opened, read, or closed.
            await Task.Yield();
            await checkReadControl();
            checkWindowContext();
            filesInSlice = 0;
            slice.Restart();
        }
        return result;
    }

    private Func<string, bool> CreatePropertyDrawingScope(CadTreeNode root)
    {
        if (root.Kind == CadDocumentKind.Drawing || string.IsNullOrWhiteSpace(root.FullPath)) return null;
        var directory = Path.GetDirectoryName(root.FullPath);
        var localModels = new HashSet<string>(EnumerateCadNodes(root)
            .Where(node => node.Kind != CadDocumentKind.Drawing && !node.IsOutsideNativeFileScope
                && !string.IsNullOrWhiteSpace(node.FullPath) && IsPathWithinDirectory(node.FullPath, directory))
            .Select(node => Path.GetFullPath(node.FullPath)), StringComparer.OrdinalIgnoreCase);

        return drawingPath =>
        {
            if (string.IsNullOrWhiteSpace(drawingPath) || !File.Exists(drawingPath)) return false;
            if (IsPathWithinDirectory(drawingPath, directory)) return true;

            // Search paths and copied PLM identities are discovery hints. For an
            // outside drawing, require a saved reference to a model in this copy.
            try { return ReadRenameReferences(drawingPath, false).Any(localModels.Contains); }
            catch (Exception error)
            {
                LogDiagnostic("核对属性窗口外部工程图引用：" + drawingPath, error);
                return false;
            }
        };
    }

    private static bool PropertyPathsMatch(string left, string right) => PathsEqual(left, right)
        || (string.IsNullOrWhiteSpace(left) && string.IsNullOrWhiteSpace(right));

    private void EnsurePropertyOpenTarget(IModelDoc2 requestedDocument, string requestedPath, string requestedConfiguration)
    {
        if (requestedDocument == null) return;
        if (!ReferenceEquals(application?.ActiveDoc, requestedDocument)
            || !PropertyPathsMatch(requestedDocument.GetPathName(), requestedPath)
            || !string.IsNullOrWhiteSpace(requestedConfiguration)
                && !string.Equals(requestedDocument.ConfigurationManager?.ActiveConfiguration?.Name, requestedConfiguration, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("打开属性期间，当前工作图档或配置已切换，请从目标图档重新打开属性。");
    }

    private bool CanReadInitialBatchProperties(CadTreeNode node)
    {
        if (!BatchLocalDocumentRule.CanEdit(true, false, node.Status == CadReferenceStatus.Virtual,
            IsSolidWorksTemporaryVirtualComponentPath(node.FullPath))) return false;
        // A verified local path is sufficient; do not also scan all loaded documents.
        return File.Exists(node.FullPath) || FindLoadedBatchDocument(node) != null;
    }

    private Func<string, bool> EnsurePropertyWindowContext(IModelDoc2 document, CadTreeNode root, Guid? projectId,
        IEnumerable<BatchPropertyEditItem> items)
    {
        if (Volatile.Read(ref workspaceOperationInProgress) != 0 || IsSolidWorksCommandActive())
            throw new InvalidOperationException("请先完成当前 SolidWorks 或 UPLM 操作，再继续处理属性。");
        if (!ReferenceEquals(application.ActiveDoc, document) || !PropertyPathsMatch(document.GetPathName(), root.FullPath)
            || currentTree == null || currentTree.IsReadOnlyPreview || !PropertyPathsMatch(currentTree.FullPath, root.FullPath)
            || (currentProjectId ?? GetExplicitProjectId(root.FullPath)) != projectId)
            throw new InvalidOperationException("当前工作图档或项目已切换。请切回打开属性窗口时的图档和项目，或关闭后重新打开属性。");
        if (root.Kind != CadDocumentKind.Drawing && !string.IsNullOrWhiteSpace(root.Configuration)
            && !string.Equals(document.ConfigurationManager?.ActiveConfiguration?.Name, root.Configuration, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("当前配置已切换，请切回原配置或重新打开属性窗口。");

        EnsureNativeTreeForOperation(null);
        var includeDrawing = CreatePropertyDrawingScope(currentTree);
        var paths = new HashSet<string>(BuildBatchOperationItems(currentTree).Select(item => item.Node.FullPath), StringComparer.OrdinalIgnoreCase);
        if (items.Select(item => item.OperationItem.Node).Any(node => !paths.Contains(node.FullPath)
            || (node.Kind == CadDocumentKind.Drawing && includeDrawing != null && !includeDrawing(node.FullPath))))
            throw new InvalidOperationException("部分图档已不在当前结构中，请关闭后重新打开属性窗口。");
        return includeDrawing;
    }
}
