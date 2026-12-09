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
    static async Task DesignTreeBulkSelectionScenario(Form host, string output, bool baseline)
    {
        const int rowCount = 622;
        output = Path.GetFullPath(output);
        Directory.CreateDirectory(output);
        object Model(string name, string kind = "Part")
        {
            var model = LinkedNode(output, name, kind);
            Set(model, "DocumentId", null);
            return model;
        }
        void Add(object parent, params object[] children)
        {
            foreach (var child in children) ((IList)Get(parent, "Children")).Add(child);
        }
        string PathOf(object node) => (string)Get(node, "FullPath");
        void Check(bool condition, string message)
        {
            TreeCheck(condition, message);
            Console.WriteLine("PASS: " + message);
        }

        var root = Model("ROOT.SLDASM", "Assembly");
        var assembly = Model("筛选父件.SLDASM", "Assembly");
        var subAssembly = Model("内部装配.SLDASM", "Assembly");
        var leaf = Model("筛选零件.SLDPRT");
        var hidden = Model("内部工程图.SLDDRW", "Drawing");
        var locked = Model("审核锁定.SLDDRW", "Drawing");
        Set(locked, "DrawingReviewLocked", true);
        var missing = Model("文件缺失.SLDPRT");
        File.Delete(PathOf(missing));
        var other = Model("独立零件.SLDPRT");
        var duplicate = Model("筛选零件.SLDPRT");
        var otherBranch = Model("其他装配.SLDASM", "Assembly");
        Add(root, assembly, otherBranch);
        Add(assembly, subAssembly, leaf, locked);
        Add(subAssembly, hidden, missing);
        Add(otherBranch, other, duplicate);
        for (var index = 0; index < rowCount - 10; index++)
            Add(otherBranch, Model("外部分支-" + index + ".SLDPRT"));

        host.ClientSize = new Size(480, 880);
        using var pane = (Control)New("PdmTaskPaneControl", "批量勾选回归");
        host.Controls.Add(pane);
        pane.CreateControl();
        TreeCall(pane, "SetAuthenticatedUser", "测试人员", "fixture-designer");
        TreeCall(pane, "SetTree", root);
        await WindowReady(pane, root);
        var tree = (TreeView)Field(pane, "structureTree");
        var paths = (HashSet<string>)Field(pane, "checkedCheckInPaths");
        var search = (TextBox)Field(pane, "searchBox");
        var header = baseline ? null : (CheckBox)Field(pane, "structureSelectAll");
        TreeNode Row(object model) => tree.Nodes.Cast<TreeNode>().SelectMany(CheckedNodes).Single(row => ReferenceEquals(row.Tag, model));
        var originalTree = tree.Nodes[0];
        var selectedRow = tree.SelectedNode;
        var topRow = tree.TopNode;
        var clock = Stopwatch.StartNew();
        if (baseline)
            ((ToolStripMenuItem)Field(pane, "contextSelectEligible")).PerformClick();
        else
            typeof(CheckBox).GetMethod("OnClick", Flags).Invoke(header, new object[] { EventArgs.Empty });
        await TreeWait(() => !(bool)Field(pane, "treeBuildPending"), "批量勾选后设计树尚未完成");
        clock.Stop();
        var fixtureBytes = Directory.EnumerateFiles(output, "*.SLD*", SearchOption.TopDirectoryOnly).Sum(path => new FileInfo(path).Length);
        Console.WriteLine($"OBSERVED: baseline={baseline} rows={rowCount} bytes={fixtureBytes} selected={paths.Count} bulk-ms={clock.Elapsed.TotalMilliseconds:F2} rebuilt={!ReferenceEquals(originalTree, tree.Nodes[0])}");
        if (baseline) return;

        void ClickHeader() => typeof(CheckBox).GetMethod("OnClick", Flags).Invoke(header, new object[] { EventArgs.Empty });
        Check(header.ThreeState && header.Enabled && header.CheckState == CheckState.Checked
            && paths.Count == rowCount - 3 && !paths.Contains(PathOf(locked)) && !paths.Contains(PathOf(missing)),
            "全选勾选完整设计树中的不重复可用图档，排除审核锁定和缺失文件");
        Check(ReferenceEquals(originalTree, tree.Nodes[0]) && ReferenceEquals(selectedRow, tree.SelectedNode)
            && ReferenceEquals(topRow, tree.TopNode), "全选保留原树、当前行和滚动位置");
        ClickHeader();
        Check(paths.Count == 0 && header.CheckState == CheckState.Unchecked, "再次全选按钮清除当前范围");

        Row(otherBranch).Expand();
        Row(other).Checked = true;
        Check(header.CheckState == CheckState.Indeterminate, "单独勾选图档时表头显示部分勾选");
        search.Text = "筛选";
        await WindowReady(pane, root);
        ClickHeader();
        Check(paths.SetEquals(new[] { PathOf(root), PathOf(assembly), PathOf(otherBranch), PathOf(leaf), PathOf(other) })
            && header.CheckState == CheckState.Checked, "表头全选仅作用于搜索后的范围并保留筛选外勾选");
        ClickHeader();
        Check(paths.SetEquals(new[] { PathOf(other) }) && header.CheckState == CheckState.Unchecked,
            "筛选范围清除不影响筛选外已有勾选");

        TreeCall(pane, "CollapseStructureNode", Row(assembly));
        Row(assembly).Checked = true;
        Check(paths.SetEquals(new[] { PathOf(assembly), PathOf(subAssembly), PathOf(leaf), PathOf(hidden), PathOf(other) }),
            "折叠装配勾选其全部可用后代，包括筛选隐藏的子装配和工程图");
        Check(Row(duplicate).Checked, "跨分支重复实例与物理文件共享勾选状态");
        Row(assembly).Checked = false;
        Check(paths.SetEquals(new[] { PathOf(other) }) && !Row(duplicate).Checked,
            "取消装配勾选清除子树和重复实例，保留其他分支选择");

        ClickHeader();
        TreeCall(pane, "SetWorkspaceOperationState", true, "正在处理");
        Check(!header.Enabled && header.CheckState == CheckState.Checked, "运行中禁止改动表头选择并保留显示状态");
        ClickHeader();
        Check(paths.Contains(PathOf(root)), "运行中调用表头点击保持原勾选");
        TreeCall(pane, "SetWorkspaceOperationState", false, string.Empty);
        Check(header.Enabled && header.CheckState == CheckState.Checked, "操作结束后恢复表头交互");
        TreeCall(pane, "SetAuthenticatedUser", string.Empty, string.Empty);
        await WindowReady(pane, root);
        Check(!header.Enabled, "账号退出后表头全选不可用");
        TreeCall(pane, "ClearTree");
        Check(!header.Enabled && header.CheckState == CheckState.Unchecked, "空设计树表头禁用并清空显示");
    }
}
