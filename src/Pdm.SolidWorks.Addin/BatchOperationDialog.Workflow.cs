using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;

namespace Upton.Pdm.SolidWorks;

internal sealed partial class BatchOperationDialog
{
    private const string ArchiveConfirmCaption = "确认范围并存档";
    internal static int ArchiveConfirmExtraWidth(System.Drawing.Font font) =>
        Math.Max(0, TextRenderer.MeasureText(ArchiveConfirmCaption, font).Width + 12 - 80);
    private Control workflowHeader;
    private Control workflowSelectors;
    private bool workflowDisplayOnly;
    private bool workflowFinished;
    private readonly Dictionary<string, string> workflowStates = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> workflowVersions = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    private IReadOnlyList<BatchOperationItem> workflowNameIndexItems;
    private ILookup<string, BatchOperationItem> workflowItemsByName;
    internal Button CancelOperationButton => operationCancel;

    private void InitializeArchiveWorkflowControls(Control header, Control selectors)
    {
        workflowHeader = header; workflowSelectors = selectors;
        foreach (var button in ChildControls(projectSelector).OfType<Button>()) ArchiveCommandAppearance.Apply(button);
        acquire.CheckedChanged += (_, _) => UpdateWorkflowButtons();
        checkIn.CheckedChanged += (_, _) => UpdateWorkflowButtons();
        standardLibrary.CheckedChanged += (_, _) => UpdateWorkflowButtons();
        execute.EnabledChanged += (_, _) => UpdateExecuteForeground();
        UpdateWorkflowButtons();
    }

    private static IEnumerable<Control> ChildControls(Control parent)
    {
        foreach (Control child in parent.Controls)
        {
            yield return child;
            foreach (var nested in ChildControls(child)) yield return nested;
        }
    }

    private void UpdateWorkflowButtons()
    {
        if (workflowHeader == null || IsDisposed) return;
        var busy = workflowDisplayOnly;
        execute.Text = acquire.Checked ? "获取权限" : !RequiresMainDrawingReview ? "确认存档"
            : mainDrawingReview?.RequiresReason == true ? "确认继续提交" : "确认主图并提交";
        execute.Width = acquire.Checked ? ArchiveActionSize.Width :
            Math.Max(ArchiveInputWidth, TextRenderer.MeasureText(execute.Text, Font).Width + 12);
        execute.Enabled = !workflowFinished && !archiveAnalysisInProgress && !busy
            && (!checkIn.Checked || ArchiveToStandardLibrary || archiveAnalysisReady && projectSelector.SelectedProject?.CanSubmitArchive == true)
            && (!RequiresMainDrawingReview || mainDrawingReview != null
                && (!mainDrawingReview.RequiresReason || MainDrawingConfirmationReason.Length > 0))
            && SelectedItems.Any(item => !IsEmbedded(item.Node) && CanSelectNode(item.Node));
        recheck.Enabled = !workflowFinished && !busy && !archiveAnalysisInProgress && checkIn.Checked && !ArchiveToStandardLibrary;
        UpdateExecuteForeground();
    }

    private void UpdateExecuteForeground()
    {
        if (execute.Enabled) execute.ForeColor = acquire.Checked ? Color.White : Color.Black;
    }

    internal void SetWorkflowBusy()
    {
        CancelArchiveAnalysis();
        workflowDisplayOnly = true;
        workflowSelectors.Enabled = true;
        files.Enabled = true;
        workflowHeader.Enabled = false;
        mainDrawingPanel.Enabled = false;
        foreach (var button in workflowSelectors.Controls.OfType<Button>()) button.Enabled = false;
        showCheckedOnly.Enabled = showUncheckedOnly.Enabled = true;
        operationCancel.DialogResult = recheck.DialogResult = execute.DialogResult = DialogResult.None;
        operationCancel.Show(); recheck.Show(); execute.Show();
        UpdateWorkflowButtons();
    }

    internal void SetPreparedWorkflow(IReadOnlyList<BatchOperationItem> prepared)
    {
        SetWorkflowBusy();
        var merged = operationItems.ToDictionary(item => SelectionKey(item.Node), StringComparer.OrdinalIgnoreCase);
        foreach (var item in prepared)
        {
            var path = SelectionKey(item.Node);
            merged[path] = item; itemsByPath[path] = item;
            workflowStates[path] = item.Node.Kind == CadDocumentKind.Drawing && item.Node.RequiresModelUpdate ? "已更新并核对，正在自动存档" : "准备完成，正在自动存档";
            workflowVersions[path] = item.Node.BusinessVersionText;
        }
        operationItems = merged.Values.ToArray();
        var preparedPaths = new HashSet<string>(prepared.Select(item => SelectionKey(item.Node)), StringComparer.OrdinalIgnoreCase);
        foreach (var path in checkedPaths.Where(path => !preparedPaths.Contains(path))) workflowStates[path] = "未纳入本批（未提交）";
        checkedPaths.Clear();
        foreach (var item in prepared) checkedPaths.Add(SelectionKey(item.Node));
        showCheckedOnly.Enabled = true;
        showUncheckedOnly.Enabled = true;
        RebuildFileTree();
        foreach (var treeNode in files.Nodes.Cast<TreeNode>().SelectMany(EnumerateNodes)
            .Where(node => node.Tag is BatchTreeOccurrence occurrence && checkedPaths.Contains(SelectionKey(occurrence.Model))).ToArray())
            for (var parent = treeNode.Parent; parent != null; parent = parent.Parent) parent.Expand();
        SetSelectionHint("准备完成；自动继续存档，无需再次确认。");
        UpdateWorkflowButtons();
    }

    internal void SetWorkflowFile(CadTreeNode node, string message, string versionText = null)
    {
        var path = UpdateWorkflowFileStatus(node, message, versionText);
        if (path != null) InvalidateWorkflowRows(new HashSet<string>(StringComparer.OrdinalIgnoreCase) { path });
    }

    internal void SetWorkflowFile(string fileName, string message) => SetWorkflowFile(FindWorkflowFile(fileName), message);

    internal void SetWorkflowFiles(IEnumerable<ArchiveSession.ProgressUpdate> updates)
    {
        HashSet<string> changedPaths = null;
        foreach (var update in updates)
        {
            var path = UpdateWorkflowFileStatus(update.Node ?? FindWorkflowFile(update.FileName), update.Message, update.VersionText);
            if (path == null) continue;
            if (changedPaths == null) changedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            changedPaths.Add(path);
        }
        if (changedPaths != null) InvalidateWorkflowRows(changedPaths);
    }

    private CadTreeNode FindWorkflowFile(string fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName)) return null;
        if (!ReferenceEquals(workflowNameIndexItems, operationItems))
        {
            workflowItemsByName = operationItems.ToLookup(item => item.Node.FileName, StringComparer.OrdinalIgnoreCase);
            workflowNameIndexItems = operationItems;
        }

        // A filename-only progress record identifies a row only if one selected item matches.
        CadTreeNode match = null;
        foreach (var item in workflowItemsByName[fileName])
        {
            if (!checkedPaths.Contains(SelectionKey(item.Node))) continue;
            if (match != null) return null;
            match = item.Node;
        }
        return match;
    }

    private string UpdateWorkflowFileStatus(CadTreeNode node, string message, string versionText)
    {
        var path = node?.FullPath;
        if (string.IsNullOrWhiteSpace(path)) return null;
        var version = versionText ?? node.BusinessVersionText;
        if (workflowStates.TryGetValue(path, out var previousState) && previousState == message
            && workflowVersions.TryGetValue(path, out var previousVersion) && previousVersion == version) return null;
        workflowStates[path] = message;
        workflowVersions[path] = version;
        return path;
    }

    private void InvalidateWorkflowRows(HashSet<string> changedPaths)
    {
        if (!files.IsHandleCreated || !files.Visible) return;
        var client = files.ClientRectangle;
        // Off-screen and collapsed rows read the latest state when they are first drawn.
        for (var row = files.TopNode; row != null; row = row.NextVisibleNode)
        {
            var bounds = row.Bounds;
            if (bounds.Top >= client.Bottom) break;
            if (!(row.Tag is BatchTreeOccurrence occurrence) || !changedPaths.Contains(occurrence.Model.FullPath)) continue;
            files.Invalidate(System.Drawing.Rectangle.Intersect(client,
                new System.Drawing.Rectangle(0, bounds.Top, client.Width, bounds.Height)));
        }
    }

    internal void FinishWorkflow()
    {
        workflowFinished = true;
        foreach (var item in operationItems.Where(item => checkedPaths.Contains(SelectionKey(item.Node))))
            if (!workflowStates.TryGetValue(item.Node.FullPath, out var state)
                || !(state.StartsWith("已存档") || state.StartsWith("已获取权限") || state.StartsWith("未变更") || state.StartsWith("结果待核实") || state.StartsWith("未提交")))
                workflowStates[item.Node.FullPath] = "未确认存档结果，请查看过程记录";
        operationCancel.Text = "关闭"; operationCancel.Enabled = true;
        showCheckedOnly.Enabled = true;
        showUncheckedOnly.Enabled = true;
        UpdateWorkflowButtons(); RefreshFileTreePresentation(); files.Invalidate();
    }
}
