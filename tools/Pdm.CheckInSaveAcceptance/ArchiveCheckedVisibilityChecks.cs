using System;
using System.Collections;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;

internal static partial class Program
{
 static async Task ArchiveCheckedVisibilityScenario(Form host,string output)
 {
  if(Environment.GetEnvironmentVariable("UPLM_ARCHIVE_DEFAULT_LAYOUT") == "1")
  {
   await ArchiveDefaultLayoutScenario(host, output);
   return;
  }
  Directory.CreateDirectory(output);var folder=Path.Combine(output,"files");Directory.CreateDirectory(folder);
  object Node(string name,string kind="Assembly")
  {
   var node=LinkedNode(folder,name,kind);Set(node,"DocumentId",null);Set(node,"DisplayName",name);return node;
  }
  void Child(object parent,object child)=>((IList)Get(parent,"Children")).Add(child);
  var root=Node("ROOT.SLDASM");var first=Node("LEVEL-1.SLDASM");var second=Node("LEVEL-2.SLDASM");
  var part=Node("SELECTED.SLDPRT","Part");var drawing=Node("SELECTED.SLDDRW","Drawing");
  var owner=Node("EMBEDDED-OWNER.SLDASM");var embedded=Node("EMBEDDED.SLDASM");var virtualPart=Node("VIRTUAL.SLDPRT","Part");
  Set(embedded,"Status",Enum.Parse(Type("CadReferenceStatus"),"Virtual"));Set(virtualPart,"Status",Enum.Parse(Type("CadReferenceStatus"),"Virtual"));
  Child(root,first);Child(first,second);Child(second,part);Child(part,drawing);Child(root,owner);Child(owner,embedded);Child(embedded,virtualPart);
  var repeated=New("CadTreeNode");foreach(var key in new[]{"FullPath","FileName","DisplayName","Kind"})Set(repeated,key,Get(part,key));Child(owner,repeated);
  var permission=LinkedNode(folder,"PERMISSION.SLDPRT","Part");Set(permission,"CheckedOutBy","tester");
  Set(permission,"StoredVersionStateKnown",true);Set(permission,"HasStoredVersion",true);Set(permission,"NativeFileScopeVerified",true);
  Set(permission,"LatestStoredSha256",WorkingReuseHash((string)Get(permission,"FullPath")));Child(root,permission);
  archiveRuleVersions=new Dictionary<Guid,object[]>{{(Guid)Get(permission,"DocumentId"),new[]{LinkedVersion(permission,LinkedSnapshot(permission))}}};archiveRuleDelay=0;
  var items=LinkedItems(root,first,second,part,drawing,owner,permission,repeated);
  var paths=new[]{part,drawing,owner}.Select(node=>(string)Get(node,"FullPath")).ToArray();
  Form Dialog()
  {
   var dialog=(Form)New("BatchOperationDialog",root,items,Array.CreateInstance(Type("ProjectDto"),0),null,"tester",Enum.Parse(Type("BatchOperationKind"),"CheckIn"),paths,null,null,false,false,0);
   dialog.TopMost=false;dialog.ShowInTaskbar=false;dialog.Opacity=0;
   var loader=dialog.GetType().GetProperty("LoadArchiveVersionsAsync",Flags);
   loader.SetValue(dialog,Delegate.CreateDelegate(loader.PropertyType,typeof(Program).GetMethod("ArchiveRuleVersionLoader",Flags).MakeGenericMethod(Type("CadTreeNode"),Type("DocumentVersionDto"))));
   return dialog;
  }
  IEnumerable<TreeNode> Nodes(TreeView tree)=>tree.Nodes.Cast<TreeNode>().SelectMany(CheckedNodes);
  TreeNode Find(TreeView tree,object model)=>Nodes(tree).Single(node=>node.Tag!=null&&ReferenceEquals(Get(node.Tag,"Model"),model));
  void Check(bool condition,string description){TreeCheck(condition,description);Console.WriteLine("PASS: "+description);}
  void Save(Form form,string name){using(var bitmap=new Bitmap(form.Width,form.Height)){form.DrawToBitmap(bitmap,new Rectangle(Point.Empty,bitmap.Size));bitmap.Save(Path.Combine(output,name+".png"));}}
  using(var dialog=Dialog())
  {
   dialog.TopLevel=false;dialog.Dock=DockStyle.Fill;dialog.MinimumSize=Size.Empty;host.ClientSize=new Size(820,840);host.Controls.Add(dialog);dialog.Show();
   await (Task)TreeCall(dialog,"AnalyzeArchiveSelectionAsync",false);
   await TreeWait(()=>!(bool)Field(dialog,"archiveAnalysisInProgress"),"初始分析没有完成");
   var tree=(TreeView)Field(dialog,"files");Find(tree,first).Expand();Find(tree,second).Collapse();Find(tree,owner).Collapse();
   TreeCall(dialog,"ToggleShowCheckedOnly");Save(dialog,"checked-only");
   Check(new[]{part,drawing,repeated}.All(model=>CheckedParents(Find(tree,model)).All(parent=>parent.IsExpanded)),"仅显示勾选后，四层图档及重复实例的路径完整展开");
   Check(new[]{root,first,second}.All(model=>Find(tree,model).StateImageIndex==0)&&Find(tree,root).ToolTipText.Contains("未勾选"),"定位父级保持未勾选状态，并明确说明仅显示层级");
   var summary=(Label)Field(dialog,"selectionSummary");
   Check(ArchiveCountText(summary).Contains("已勾选 3 个图档，未勾选 4 个图档")&&summary.Text.Contains("存档3个，仅处理权限0个"),"已选与未选按独立文件去重，包含隐藏的未选图档且不重复计算嵌入组件");
   Check(Find(tree,embedded).IsExpanded&&((Label)Field(dialog,"selectionHint")).Text.Contains("2个嵌入式组件实例随父装配保存"),"嵌入层级完整显示，随父装配保存的说明保留");
   Find(tree,first).Collapse();TreeCall(dialog,"RefreshFileTreePresentation");
   Check(CheckedParents(Find(tree,drawing)).All(parent=>parent.IsExpanded),"筛选中的重新刷新不会把已勾选图档藏入折叠层级");
   TreeCall(dialog,"ToggleShowCheckedOnly");
   Check(Find(tree,first).IsExpanded&&!Find(tree,second).IsExpanded&&!Find(tree,owner).IsExpanded,"显示全部恢复筛选前每个实例的展开状态");
   TreeCall(dialog,"ToggleNode",Find(tree,permission));TreeCall(dialog,"ToggleShowCheckedOnly");
   Check(ArchiveCountText(summary).Contains("已勾选 4 个图档，未勾选 3 个图档")&&summary.Text.Contains("存档3个，仅处理权限1个"),"手动勾选后已选与未选同步变化，保留权限处理数量");
   archiveRuleDelay=40;var analysis=(Task)TreeCall(dialog,"AnalyzeArchiveSelectionAsync",false);
   Check(ArchiveCountText(summary).Contains("已勾选 4 个图档，未勾选 3 个图档")&&((Label)Field(dialog,"selectionHint")).Text.Contains("正在核对"),"分析进度独立显示，不覆盖已选与未选数量");
   await analysis;archiveRuleDelay=0;
   Check(ArchiveCountText(summary).Contains("已勾选 4 个图档，未勾选 3 个图档")&&CheckedParents(Find(tree,drawing)).All(parent=>parent.IsExpanded),"重新检查完成后已选与未选计数及筛选展开仍然正确");
   TreeCall(dialog,"SetAllChecked",false);
   Check(ArchiveCountText(summary).Contains("已勾选 0 个图档，未勾选 7 个图档")&&tree.Nodes.Count==1&&tree.Nodes[0].Text=="尚未勾选图档","清除后已选为零，隐藏清单中的未选总数仍完整显示");
   TreeCall(dialog,"ToggleShowCheckedOnly");TreeCall(dialog,"SetAllChecked",true);TreeCall(dialog,"ToggleShowCheckedOnly");
   Check(ArchiveCountText(summary).Contains("已勾选 7 个图档，未勾选 0 个图档")&&Nodes(tree).Where(node=>node.Nodes.Count>0).All(node=>node.IsExpanded),"全选后已选去重计数正确，未选为零，全部筛选层级自动展开");
  }
  var session=Type("ArchiveSession").GetMethod("Start",Flags).Invoke(null,new object[]{host.Handle,CancellationToken.None});await (Task)Get(session,"Ready");
  try
  {
   var driver=Task.Run(async()=>{
    await TreeWait(()=>ArchiveUi(session,()=>((Panel)Field(ArchiveWindow(session),"selection")).Controls.OfType<Form>().Any()),"存档选择区未显示");
    await TreeWait(()=>ArchiveUi(session,()=>((Panel)Field(ArchiveWindow(session),"selection")).Controls.OfType<Form>().Any(form=>!(bool)Field(form,"archiveAnalysisInProgress"))),"存档分析未完成");
    ArchiveUi(session,()=>{
     var window=ArchiveWindow(session);window.TopMost=false;window.Opacity=0;
     var form=((Panel)Field(window,"selection")).Controls.OfType<Form>().Single();form.Opacity=1;
     var container=(Control)Field(form,"fileDetails");var list=(Control)Field(form,"files");var history=(Control)Field(window,"history");var summary=(Label)Field(form,"selectionSummary");
     var toolbarNames=new[]{"全选","清除","勾选变更项","显示勾选","显示未选","取消存档","重新检查","确认存档"};
     void LayoutCheck(string label)
     {
      window.PerformLayout();form.PerformLayout();
      var left=list.Parent.RectangleToScreen(list.Bounds);var right=history.Parent.RectangleToScreen(history.Bounds);
      Console.WriteLine(label+"容器："+left+" / "+right);
      Check(Math.Abs(left.Top-right.Top)<=1&&Math.Abs(left.Bottom-right.Bottom)<=1,label+"：过程记录框与左侧白色列表内容区上下边缘对齐");
      var needed=TextRenderer.MeasureText(summary.Text,summary.Font,new Size(summary.Width,10000),TextFormatFlags.WordBreak).Height+summary.Padding.Vertical;
      Check(summary.Visible&&summary.Height>=needed&&summary.Bottom<=container.Top,label+"：勾选数量在图档上方完整显示");
      var buttons=ArchiveControls(form).OfType<Button>().Where(button=>toolbarNames.Contains(button.Text)).ToArray();
      Check(buttons.Length==toolbarNames.Length,label+"：八个操作入口齐全");
      var summaryTop=summary.Parent.RectangleToScreen(summary.Bounds).Top;
      var bounds=buttons.Select(button=>button.Parent.RectangleToScreen(button.Bounds)).ToArray();
      var clipped=buttons.Where((button,index)=>!button.Visible||!button.Parent.ClientRectangle.Contains(button.Bounds)||bounds[index].Bottom>summaryTop).ToArray();
      Check(clipped.Length==0,label+"：操作按钮完整位于工具栏内 "+string.Join("、",clipped.Select(button=>button.Text)));
      Check(summaryTop-bounds.Max(rectangle=>rectangle.Bottom)<=bounds.Max(rectangle=>rectangle.Height)/2,
       label+"：工具栏高度随按钮行数收紧");
      for(var first=0;first<bounds.Length;first++)
       for(var second=first+1;second<bounds.Length;second++)
        TreeCheck(!bounds[first].IntersectsWith(bounds[second]),label+"：按钮发生重叠 "+buttons[first].Text+" / "+buttons[second].Text);
      Console.WriteLine("PASS: "+label+"：八个操作按钮的实际边界互不重叠");
     }
     LayoutCheck("默认窗口");Save(window,"aligned-default");
     window.Size=window.MinimumSize;TreeCall(window,"Report","正在处理当前图档",(string)Get(part,"FileName"),1,3);LayoutCheck("最小窗口和当前文件提示");
     window.Size=new Size(1500,1000);form.Font=new Font("Microsoft YaHei UI",12F);form.Scale(new SizeF(1.25F,1.25F));LayoutCheck("125% 缩放窗口");Save(window,"aligned-scaled");
     window.Size=window.MinimumSize;LayoutCheck("125% 最小窗口");
     window.Size=new Size(1500,1000);form.Scale(new SizeF(1.2F,1.2F));LayoutCheck("150% 缩放窗口");Save(window,"aligned-scaled-150");
     window.Size=window.MinimumSize;LayoutCheck("150% 最小窗口");Save(window,"aligned-minimum-150");
     ((Button)Field(form,"operationCancel")).PerformClick();return true;
    });
   });
   _=driver.ContinueWith(task=>{if(task.IsFaulted)TreeCall(session,"RequestCancellation");},TaskScheduler.Default);
   ArchiveUi(session,()=>TreeCall(session,"ShowInline",Dialog(),true));await driver;
  }
  finally{ArchiveClose(session);await (Task)Get(session,"Closed");((IDisposable)session).Dispose();}
 }

 static async Task ArchiveDefaultLayoutScenario(Form host, string output)
 {
  Directory.CreateDirectory(output);
  var baselineDirectory = Environment.GetEnvironmentVariable("UPLM_ARCHIVE_DEFAULT_LAYOUT_BASELINE");
  var serializer = new JavaScriptSerializer();
  foreach (var test in new[]
  {
   new { Name = "onsite", Code = "P700031-28", ProjectName = "002" },
   new { Name = "long-project", Code = "P700031-103", ProjectName = "锂电池模组自动装配与检测整线技术改造项目" }
  })
  {
   var root = LinkedNode(output, "70005641.M.00.SLDASM", "Assembly");
   Set(root, "DocumentId", null);
   var model = LinkedNode(output, "70005641.M.01.SLDPRT", "Part");
   Set(model, "DocumentId", null);
   ((IList)Get(root, "Children")).Add(model);

   object Project(string code, string name, Guid? parent)
   {
    var project = New("ProjectDto");
    Set(project, "Id", Guid.NewGuid());
    Set(project, "Code", code);
    Set(project, "Name", name);
    Set(project, "ParentProjectId", parent);
    Set(project, "CanReadContent", true);
    Set(project, "CanSubmitArchive", true);
    return project;
   }
   var projectType = Type("ProjectDto");
   var parentProject = Project("P700031", "整线项目", null);
   var project = Project(test.Code, test.ProjectName, (Guid)Get(parentProject, "Id"));
   var projects = Array.CreateInstance(projectType, 2);
   projects.SetValue(parentProject, 0);
   projects.SetValue(project, 1);
   var paths = new[] { (string)Get(root, "FullPath"), (string)Get(model, "FullPath") };
   var session = Type("ArchiveSession").GetMethod("Start", Flags).Invoke(null, new object[] { host.Handle, CancellationToken.None });
   await (Task)Get(session, "Ready");
   try
   {
    var driver = Task.Run(async () =>
    {
     await TreeWait(() => ArchiveUi(session, () =>
      ((Panel)Field(ArchiveWindow(session), "selection")).Controls.OfType<Form>()
       .Any(form => ((Button)Field(form, "execute")).Enabled)), "存档选择区默认布局尚未就绪");
     ArchiveUi(session, () =>
     {
      var window = ArchiveWindow(session);
      window.TopMost = false;
      window.Opacity = 0;
      var left = (Panel)Field(window, "selection");
      var form = left.Controls.OfType<Form>().Single();
      var recheck = (Button)Field(form, "recheck");
      var cancel = (Button)Field(form, "operationCancel");
      var confirm = (Button)Field(form, "execute");
      var checkedButton = (Button)Field(form, "showCheckedOnly");
      var uncheckedButton = (Button)Field(form, "showUncheckedOnly");
      var progress = (Control)Field(window, "progress");
      var projectSelector = (Control)Field(form, "projectSelector");
      var projectText = (TextBox)Field(projectSelector, "selectedProject");
      var toolbar = checkedButton.Parent.Parent;
      var tree = (TreeView)Field(form, "files");
      var history = (TextBox)Field(window, "history");
      var dropdown = (Control)Field(form, "drawingType");
      window.PerformLayout();
      form.PerformLayout();
      TreeCall(window, "Report", "正在读取存档文件", "70005641.M.00.SLDASM", 311, 622);
      window.PerformLayout();

      Rectangle Bounds(Control control) => window.RectangleToClient(control.Parent.RectangleToScreen(control.Bounds));
      using var graphics = window.CreateGraphics();
      TreeCheck(window.ClientSize == new Size(1640, 960) && graphics.DpiX == 96 && graphics.DpiY == 96,
       "默认布局证据需要实际 1640×960 客户区及 96 DPI");
      TreeCheck(projectText.Text.Contains(test.Code) && projectText.Text.Contains(test.ProjectName), "没有载入同一个项目号和名称");
      TreeCheck(TextRenderer.MeasureText(projectText.Text, projectText.Font).Width <= projectText.ClientSize.Width,
       "默认窗口不能截断项目号或名称");
      var toolbarButtons = ArchiveControls(toolbar).OfType<Button>().Where(button => button.Visible).ToArray();
      TreeCheck(toolbarButtons.Length >= 8 && toolbarButtons.Select(button => Bounds(button).Top).Distinct().Count() == 1,
       "默认宽度下操作栏的按钮必须在同一行");
      var tracked = new Dictionary<string, Control>
      {
       ["selection-pane"] = left,
       ["information-pane"] = (Control)Field(window, "information"),
       ["project-selector"] = projectSelector,
       ["project-text"] = projectText,
       ["project-browse"] = (Control)Field(projectSelector, "browse"),
       ["note-input"] = (Control)Field(form, "changeNote"),
       ["drawing-type"] = dropdown,
       ["disposition"] = (Control)Field(form, "editDisposition"),
       ["handoff"] = (Control)Field(form, "handoffRecipient"),
       ["toolbar"] = toolbar,
       ["summary"] = (Control)Field(form, "selectionSummary"),
       ["file-header"] = (Control)Field(form, "filesHeader"),
       ["file-tree"] = tree,
       ["stage"] = (Control)Field(window, "stage"),
       ["current-file"] = (Control)Field(window, "file"),
       ["result"] = (Control)Field(window, "resultPanel"),
       ["progress"] = progress,
       ["history-title"] = (Control)Field(window, "historyTitle"),
       ["history"] = history
      };
      var geometry = tracked.ToDictionary(pair => pair.Key, pair => Bounds(pair.Value).ToString());
      geometry.Add("project-display", projectText.Text);
      geometry.Add("toolbar-row", Bounds(confirm).Top.ToString());
      geometry.Add("history-to-tree-top", (Bounds(history).Top - Bounds(tree).Top).ToString());
      geometry.Add("history-to-tree-bottom", (Bounds(history).Bottom - Bounds(tree).Bottom).ToString());
      geometry.Add("window", window.ClientSize.ToString());
      geometry.Add("dpi", graphics.DpiX.ToString());
      var measurementsFile = Path.Combine(output, test.Name + ".json");
      File.WriteAllText(measurementsFile, serializer.Serialize(geometry));
      using var bitmap = new Bitmap(window.Width, window.Height);
      window.DrawToBitmap(bitmap, new Rectangle(Point.Empty, bitmap.Size));
      bitmap.Save(Path.Combine(output, test.Name + ".png"));

      if (!string.IsNullOrEmpty(baselineDirectory))
      {
       var old = serializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(Path.Combine(baselineDirectory, test.Name + ".json")));
       var changed = old.Where(pair => !geometry.TryGetValue(pair.Key, out var current) || current != pair.Value)
        .Select(pair => pair.Key + " " + pair.Value + " → " + (geometry.TryGetValue(pair.Key, out var value) ? value : "未绘制")).ToArray();
       TreeCheck(changed.Length == 0, "原始双栏几何发生变化：" + string.Join("；", changed));
       var confirmBounds = Bounds(confirm);
       TreeCheck(Bounds(recheck).Right <= Bounds(cancel).Left && Bounds(cancel).Right <= confirmBounds.Left
        && confirmBounds.Size == new Size(120, 28) && confirmBounds.Right == Bounds(dropdown).Right,
        "指定操作顺序或与原图纸类型下拉框的对齐方式不正确");
       TreeCheck(confirm.BackColor.ToArgb() == Color.FromArgb(16, 185, 129).ToArgb()
        && confirm.ForeColor.ToArgb() == Color.Black.ToArgb() && cancel.ForeColor.ToArgb() == Color.Black.ToArgb(),
        "确认存档应使用账号区的绿色和黑字，取消存档使用黑字");
       TreeCheck(checkedButton.Text == "显示勾选" && uncheckedButton.Text == "显示未选"
        && toolbarButtons.All(button => button.Text != "补充工程图"), "操作栏没有应用指定文案和入口");
       var resultBounds = Bounds((Control)Field(window, "resultPanel"));
       var resultState = (Control)Field(window, "resultState");
       var elapsed = (Control)Field(window, "elapsed");
       var progressDetail = (Control)Field(window, "progressDetail");
       var detailBounds = Bounds(progressDetail);
       TreeCheck(resultBounds.Contains(detailBounds) && detailBounds.Top == Bounds(resultState).Top
        && Bounds(elapsed).Right < detailBounds.Left && Bounds(resultState).Right <= Bounds(elapsed).Left
        && resultState.Text.Contains("运行中") && elapsed.Text.Contains("总耗时")
        && progressDetail.Text.Contains("已处理 50%") && progressDetail.Text.Contains("311 / 622")
        && progressDetail.Text.Contains("当前文件"), "存档结果保持原行高并分栏显示结果、总耗时和原进度明细");
       var steps = (Array)Field(progress, "steps");
       var segments = Enumerable.Range(1, steps.Length).Select(step => (Rectangle)TreeCall(progress, "StepBounds", step)).ToArray();
       TreeCheck(segments.Length > 1 && segments.All(segment => segment.Width > 0
        && segment.Top == segments[0].Top && segment.Height == segments[0].Height && progress.ClientRectangle.Contains(segment))
        && segments.Zip(segments.Skip(1), (previous, next) => previous.Right <= next.Left).All(ordered => ordered),
        "阶段进度段必须在原区域内单行显示，相邻阶段不可重叠");
       Console.WriteLine("PASS: " + test.Name + " 默认 96 DPI 双栏坐标、单行操作和进度高度与已安装版匹配");
      }
      else Console.WriteLine("BASELINE: " + test.Name + " 已记录默认布局");

      cancel.PerformClick();
      return true;
     });
    });
    _ = driver.ContinueWith(task => { if (task.IsFaulted) TreeCall(session, "RequestCancellation"); }, TaskScheduler.Default);
    ArchiveUi(session, () => TreeCall(session, "ShowInline", (Form)New("BatchOperationDialog", root, LinkedItems(root, model), projects,
     (Guid?)Get(project, "Id"), "tester", Enum.Parse(Type("BatchOperationKind"), "CheckIn"), paths, null, null, false, false, 0), true));
    await driver;
   }
   finally
   {
    ArchiveClose(session);
    await (Task)Get(session, "Closed");
    ((IDisposable)session).Dispose();
   }
  }
 }

 static IEnumerable<TreeNode> CheckedNodes(TreeNode root)
 {
  yield return root;foreach(TreeNode child in root.Nodes)foreach(var nested in CheckedNodes(child))yield return nested;
 }
 static IEnumerable<TreeNode> CheckedParents(TreeNode node)
 {
  for(var parent=node.Parent;parent!=null;parent=parent.Parent)yield return parent;
 }
}
