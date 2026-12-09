using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;

internal static partial class Program
{
    static string ArchiveCountText(Label label) => label.Text.Replace("【 ", " ").Replace(" 】", " ");

    static async Task ArchiveSelectionPerformance622Scenario(Form host, string output, bool baseline)
    {
        const int filesCount = 622;
        const int samples = 20;
        Directory.CreateDirectory(output);
        var root = LinkedNode(output, "总装.SLDASM", "Assembly");
        var branch = LinkedNode(output, "子装配.SLDASM", "Assembly");
        ((IList)Get(root, "Children")).Add(branch);
        var leaves = Enumerable.Range(1, filesCount - 2).Select(index => LinkedNode(output, "样件-" + index + ".SLDPRT", "Part")).ToArray();
        foreach (var leaf in leaves) ((IList)Get(branch, "Children")).Add(leaf);
        var models = new[] { root, branch }.Concat(leaves).ToArray();
        foreach (var model in models) Set(model, "DocumentId", null);
        var paths = models.Select(model => (string)Get(model, "FullPath")).ToArray();
        var bytes = paths.Sum(path => new FileInfo(path).Length);
        var selected = paths.Where((_, index) => index < 2 || index % 2 == 0).ToArray();
        var projectId = Guid.NewGuid();
        var project = New("ProjectDto");
        Set(project, "Id", projectId);
        Set(project, "Code", "QA-622");
        Set(project, "Name", "存档界面回归");
        Set(project, "CanReadContent", true);
        Set(project, "CanSubmitArchive", true);
        var projects = Array.CreateInstance(Type("ProjectDto"), 1);
        projects.SetValue(project, 0);
        using var dialog = (Form)New("BatchOperationDialog", root, LinkedItems(models), projects,
            projectId, "tester", Enum.Parse(Type("BatchOperationKind"), "CheckIn"), selected, null, null, false, false, 0);
        dialog.TopLevel = false;
        dialog.Dock = DockStyle.Fill;
        dialog.MinimumSize = Size.Empty;
        host.ClientSize = new Size(1050, 840);
        host.Controls.Add(dialog);
        dialog.Show();
        await Task.Yield();
        await (Task)TreeCall(dialog, "AnalyzeArchiveSelectionAsync", false);
        await TreeWait(() => !(bool)Field(dialog, "archiveAnalysisInProgress"), "622 图档选择区初始化未完成");

        var tree = (TreeView)Field(dialog, "files");
        var checkedButton = (Button)Field(dialog, "showCheckedOnly");
        var uncheckedButton = (Button)Field(dialog, "showUncheckedOnly");
        var cancel = (Button)Field(dialog, "operationCancel");
        var checkAgain = (Button)Field(dialog, "recheck");
        var confirm = (Button)Field(dialog, "execute");
        var dropdown = (ComboBox)Field(dialog, "drawingType");
        void Check(bool value, string message)
        {
            TreeCheck(value, message);
            Console.WriteLine("PASS: " + message);
        }
        Rectangle OnScreen(Control control) => control.Parent.RectangleToScreen(control.Bounds);
        void Save(string name)
        {
            using var bitmap = new Bitmap(dialog.Width, dialog.Height);
            dialog.DrawToBitmap(bitmap, new Rectangle(Point.Empty, bitmap.Size));
            bitmap.Save(Path.Combine(output, name + ".png"));
        }
        IEnumerable<TreeNode> Rows() => tree.Nodes.Cast<TreeNode>().SelectMany(CheckedNodes);
        TreeNode Find(object model) => Rows().Single(item => item.Tag != null && ReferenceEquals(Get(item.Tag, "Model"), model));
        int SelectedCount() => ((IEnumerable)Get(dialog, "SelectedItems")).Cast<object>().Count();

        if (!baseline)
        {
            Check(Rows().Count() == filesCount && SelectedCount() == selected.Length, "622 图档全部呈现，勾选数量按实际文件保持");
            Check(checkedButton.Text == "显示勾选" && uncheckedButton.Text == "显示未选"
                && !ArchiveControls(dialog).OfType<Button>().Any(button => button.Visible && button.Text == "补充工程图"),
                "工具栏显示新的筛选名称并移除补充工程图入口");
            var ordered = new[] { checkAgain, cancel, confirm }.Select(OnScreen).ToArray();
            Check(ordered[0].Right <= ordered[1].Left && ordered[1].Right <= ordered[2].Left
                && ordered.All(bounds => bounds.Top == ordered[2].Top), "重新检查、取消存档、确认存档自左向右对齐");
            Check(cancel.ForeColor.ToArgb() == Color.Black.ToArgb() && confirm.ForeColor.ToArgb() == Color.Black.ToArgb()
                && confirm.BackColor.ToArgb() == Color.FromArgb(16, 185, 129).ToArgb(),
                "取消存档和确认存档均显示黑字，确认存档显示指定的绿色");
            Check(confirm.Size == new Size(120, 28) && confirm.Width == dropdown.Width && OnScreen(confirm).Right == OnScreen(dropdown).Right,
                "确认存档实际区域为120×28，并与右上方下拉框同宽、右边缘对齐");
        }
        Save("all-files");

        var filterWatch = Stopwatch.StartNew();
        checkedButton.PerformClick();
        var firstFilterMs = filterWatch.Elapsed.TotalMilliseconds;
        if (!baseline)
            Check(checkedButton.Text == "显示全部" && uncheckedButton.Text == "显示未选" && SelectedCount() == selected.Length,
                "显示勾选切换为显示全部，实际存档范围保持");
        uncheckedButton.PerformClick();
        if (!baseline)
            Check(checkedButton.Text == "显示勾选" && uncheckedButton.Text == "显示全部" && SelectedCount() == selected.Length,
                "显示未选切换为显示全部，两种筛选互斥");
        checkedButton.PerformClick();
        TreeCall(dialog, "SetWorkflowBusy");

        var visible = leaves[20];
        var offscreen = leaves[600];
        var visibleRow = Find(visible);
        var offscreenRow = Find(offscreen);
        visibleRow.EnsureVisible();
        tree.SelectedNode = visibleRow;
        tree.TopNode = visibleRow;
        await Task.Yield();
        var visibleBounds = visibleRow.Bounds;
        var offscreenBounds = offscreenRow.Bounds;
        TreeCheck(visibleBounds.Height > 0 && tree.ClientRectangle.IntersectsWith(visibleBounds)
            && !tree.ClientRectangle.IntersectsWith(offscreenBounds),
            $"测试的可见行与屏外行未正确定位，当前视口 {tree.ClientRectangle}，可见行 {visibleBounds}，屏外行 {offscreenBounds}，筛选 {checkedButton.Text}，节点数 {Rows().Count()}，顶行 {tree.TopNode?.Text}，选中行 {tree.SelectedNode?.Text}");
        const uint getExtendedTreeStyle = 0x112D;
        const long nativeDoubleBuffer = 0x0004;
        var doubleBuffered = (SendMessage(tree.Handle, getExtendedTreeStyle, IntPtr.Zero, IntPtr.Zero).ToInt64() & nativeDoubleBuffer) != 0;
        var originalTop = tree.TopNode;
        var originalRoot = tree.Nodes[0];
        var progressType = Type("ArchiveSession+ProgressUpdate");
        Array Updates(object model, string state, string version, int count)
        {
            var update = New("ArchiveSession+ProgressUpdate");
            SetField(update, "Node", model);
            SetField(update, "Message", state);
            SetField(update, "VersionText", version);
            var entries = Array.CreateInstance(progressType, count);
            for (var index = 0; index < count; index++) entries.SetValue(update, index);
            return entries;
        }
        var changes = new List<Rectangle>();
        tree.Invalidated += (_, args) => changes.Add(args.InvalidRect);
        var visibleUpdates = Updates(visible, "已上传", "W2", filesCount);
        TreeCall(dialog, "SetWorkflowFiles", visibleUpdates);
        var visibleChanges = changes.ToArray();
        changes.Clear();
        var duplicates = Stopwatch.StartNew();
        for (var index = 0; index < samples; index++) TreeCall(dialog, "SetWorkflowFiles", visibleUpdates);
        var duplicateMs = duplicates.Elapsed.TotalMilliseconds / samples;
        var duplicateInvalidations = changes.Count;
        changes.Clear();
        TreeCall(dialog, "SetWorkflowFiles", Updates(offscreen, "后续已上传", "W3", 1));
        var offscreenInvalidations = changes.Count;
        var versions = (IDictionary)Field(dialog, "workflowVersions");
        var states = (IDictionary)Field(dialog, "workflowStates");
        var visiblePath = (string)Get(visible, "FullPath");
        var offscreenPath = (string)Get(offscreen, "FullPath");
        Console.WriteLine($"OBSERVED: archive-ui-622 baseline={baseline} fixture-bytes={bytes} selected={selected.Length} filter-first-ms={firstFilterMs:F2} repeat-batch-ms={duplicateMs:F2} repeat-batches={samples} progress-events-per-batch={filesCount} change-invalidations={visibleChanges.Length} same-invalidations={duplicateInvalidations} offscreen-invalidations={offscreenInvalidations} double-buffered={doubleBuffered} change-rectangles={string.Join(" ", visibleChanges.Select(rectangle => rectangle.ToString()))}");
        if (!baseline)
        {
            Check(doubleBuffered, "原生图档树启用双缓冲绘制");
            Check(visibleChanges.Length == 1 && visibleChanges[0].Top >= visibleRow.Bounds.Top
                && visibleChanges[0].Bottom <= visibleRow.Bounds.Bottom, "622条同图档进度只重绘一条实际改变的可见行");
            Check(duplicateInvalidations == 0 && offscreenInvalidations == 0, "重复状态与屏外状态更新无需重绘已显示图档");
            Check(Equals(states[visiblePath], "已上传") && Equals(versions[visiblePath], "W2")
                && Equals(states[offscreenPath], "后续已上传") && Equals(versions[offscreenPath], "W3"),
                "可见和屏外行的实际状态与版本都已记录");
            Check(ReferenceEquals(originalRoot, tree.Nodes[0]) && ReferenceEquals(originalTop, tree.TopNode)
                && ReferenceEquals(visibleRow, tree.SelectedNode) && SelectedCount() == selected.Length,
                "持续进度更新保留树对象、滚动位置、当前行和固定的存档数量");
        }
        Save("active-filter");
    }
}
