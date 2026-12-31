using System;
using System.Collections;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

internal static partial class Program
{
    // Synthetic paths, detached tree nodes and an in-process HTTP handler only.
    private static void ArchiveDrawingScopeChecks()
    {
        var folder = Path.Combine(Path.GetDirectoryName(assembly.Location), Guid.NewGuid().ToString("N"));
        var project = Guid.NewGuid();
        object Node(string name, string kind, string configuration = "默认", object previous = null)
        {
            var n = New("CadTreeNode");
            Set(n, "FileName", name);
            Set(n, "FullPath", Path.Combine(folder, name));
            Set(n, "Kind", Enum.Parse(Type("CadDocumentKind"), kind));
            Set(n, "InstancePath", (previous == null ? "index/" : "model/") + name + "/" + configuration);
            Set(n, "Configuration", configuration);
            Set(n, "DocumentId", previous == null ? Guid.NewGuid() : Get(previous, "DocumentId"));
            Set(n, "OpenedVersionId", previous == null ? Guid.NewGuid() : Get(previous, "OpenedVersionId"));
            Set(n, "ProvenanceProjectId", project);
            return n;
        }
        object Checked(params object[] nodes) => New("CadTreeNodeEventArgs", nodes[0], DiscardNodes(nodes), true);
        object[] Selected(object args) => ((IEnumerable)Get(args, "Nodes")).Cast<object>().ToArray();
        var resolve = Type("PdmAddin").GetMethod("ResolveArchiveEntrySelection", Flags);
        var passed = 0;
        void Check(bool success, string detail)
        {
            TreeCheck(success, detail);
            Console.WriteLine("PASS " + detail);
            passed++;
        }

        // The index used to represent this drawing's model as a child. Native scanning
        // represents the exact same model in ReferencedModels, not in Children.
        var indexed = Node("图一.SLDDRW", "Drawing", "图纸1");
        var chosen = Node("图一.SLDPRT", "Part", "成型");
        ((IList)Get(indexed, "Children")).Add(chosen);
        Set(indexed, "LocalStructureDeferred", true);
        var drawing = Node("图一.SLDDRW", "Drawing", "默认", indexed);
        var model = Node("图一.SLDPRT", "Part", "成型", chosen);
        var views = (IList)Get(drawing, "ReferencedModels");
        views.Add(model);
        Set(drawing, "DrawingViewsRead", true);
        var before = ((IEnumerable)TreeCallStatic("PdmAddin", "EnumerateCadNodes", drawing)).Cast<object>().Count();
        Console.WriteLine("同一张工程图，原子节点遍历含根共 {0} 项，原生视图模型 {1} 项。", before, views.Count);
        object Resolve(object args) => resolve.Invoke(null, new[] { drawing, args });
        void Reject(object selected, string detail)
        {
            try { Resolve(Checked(indexed, selected)); }
            catch (TargetInvocationException error) when (error.InnerException is InvalidOperationException)
            {
                Check(true, detail);
                return;
            }
            throw new InvalidOperationException("未拒绝异常选择，或擅自删掉勾选项：" + detail);
        }
        Check(Resolve(null) == null, "未指定范围时仍显示可选清单");
        Check(Selected(Resolve(Checked(indexed))).SequenceEqual(new[] { drawing }), "只选工程图不扩大为模型存档");
        var single = Resolve(New("CadTreeNodeEventArgs", chosen));
        Check(ReferenceEquals(Get(single, "Node"), model) && !(bool)Get(single, "UsesCheckedSelection")
            && Selected(single).SequenceEqual(new[] { model }), "右键视图模型按原生引用重新定位");
        var mixed = Resolve(Checked(chosen, indexed));
        Check((bool)Get(mixed, "UsesCheckedSelection") && ReferenceEquals(Get(mixed, "Node"), model)
            && Selected(mixed).SequenceEqual(new[] { model, drawing }), "同时勾选零件和工程图保留原顺序");
        var plugin = New("PdmAddin");
        SetField(plugin, "currentTree", drawing);
        Check(Selected(TreeCall(plugin, "EnsureArchiveEntryTree", Checked(indexed, chosen))).SequenceEqual(new[] { drawing, model }),
            "已读原生树的入口同样复核先前选择");
        ((IList)Get(model, "Children")).Add(drawing);
        Set(drawing, "HasUnresolvedDrawingViews", true);
        Check(ReferenceEquals(Get(Resolve(Checked(chosen)), "Node"), model), "图模双向关联和其他失联视图不影响有效引用");
        Set(drawing, "DrawingViewsRead", false);
        Reject(chosen, "尚未读取视图时不信任候选模型");
        Check(Selected(Resolve(Checked(indexed))).Single() == drawing, "视图未读取时仍允许只选工程图");
        Set(drawing, "DrawingViewsRead", true);
        views.Clear();
        ((IList)Get(drawing, "Children")).Add(model);
        Reject(chosen, "原视图已删除时不以残留索引替代");
        ((IList)Get(drawing, "Children")).Clear();
        views.Add(model);

        var other = Node("图一.SLDPRT", "Part", "展开", chosen);
        Reject(other, "同一零件的不同配置不可替代");
        views.Insert(0, other);
        Check(ReferenceEquals(Get(Resolve(Checked(chosen)), "Node"), model), "多配置引用选中正确配置而非首项");
        views.Remove(other);
        var sameName = Node("图一.SLDPRT", "Part", "成型", chosen);
        Set(sameName, "FullPath", Path.Combine(folder, "副本", "图一.SLDPRT"));
        Reject(sameName, "同名同身份的另一目录副本不可替代");
        Set(chosen, "FullPath", "");
        Check(ReferenceEquals(Get(Resolve(Checked(chosen)), "Node"), model), "无路径索引按唯一已核实身份匹配");
        views.Add(sameName);
        Reject(chosen, "同一身份对应多个路径时不猜测");
        views.Remove(sameName);
        Set(chosen, "FullPath", Get(model, "FullPath"));
        var assemblyIndex = Node("另一名称.SLDASM", "Assembly");
        var assemblyView = Node("另一名称.SLDASM", "Assembly", "默认", assemblyIndex);
        views.Add(assemblyView);
        Check(Selected(Resolve(Checked(indexed, assemblyIndex))).SequenceEqual(new[] { drawing, assemblyView }),
            "多模型工程图只保留明确勾选的异名装配体");
        var nested = Node("装配子件.SLDPRT", "Part");
        ((IList)Get(assemblyView, "Children")).Add(nested);
        Reject(nested, "模型下级零件不能冒充工程图直接视图引用");
        views.Remove(assemblyView);
        Set(chosen, "Kind", Enum.Parse(Type("CadDocumentKind"), "Assembly"));
        Reject(chosen, "同一路径的错误图档类型不可替代");
        Set(chosen, "Kind", Get(model, "Kind"));
        foreach (var key in new[] { "DocumentId", "OpenedVersionId", "ProvenanceProjectId" })
        {
            var saved = Get(chosen, key);
            Set(chosen, key, Guid.NewGuid());
            Reject(chosen, "已知身份冲突 " + key);
            Set(chosen, key, saved);
        }
        Set(model, "IsOutsideNativeFileScope", true);
        Reject(chosen, "原生文件范围外的模型不可提交");
        Set(model, "IsOutsideNativeFileScope", false);
        foreach (var status in new[] { "Missing", "Virtual" })
        {
            Set(model, "Status", Enum.Parse(Type("CadReferenceStatus"), status));
            Reject(chosen, "不可作为独立实体的引用 " + status);
        }
        Set(model, "Status", Enum.Parse(Type("CadReferenceStatus"), "Normal"));
        Set(model, "Role", Enum.Parse(Type("CadReferenceRole"), "ExternalFileDependency"));
        Reject(chosen, "外部文件依赖不能替代视图模型");
        Set(model, "Role", Enum.Parse(Type("CadReferenceRole"), "Component"));

        // Refresh both ends in one project query. Even when the drawing is new, an
        // already filed referenced part needs its own current review and access state.
        var reads = 0;
        var json = new JavaScriptSerializer();
        SetField(plugin, "authenticatedUsername", "tester");
        using var client = (IDisposable)New("PdmApiClient", "http://drawing-scope.invalid/");
        using var handler = new ReferenceRecoveryHandler(request =>
        {
            TreeCheck(request.Method == HttpMethod.Get && request.RequestUri.AbsolutePath == "/api/projects/" + project + "/documents",
                "范围预检不应提交文件、变更权限或逐项请求");
            reads++;
            var body = json.Serialize(new[] { drawing, model }.Select(n => new
            {
                Id = Get(n, "DocumentId") ?? Guid.NewGuid(),
                ProjectId = reads == 3 && n == model ? Guid.NewGuid() : project,
                FileName = Get(n, "FileName"), Kind = Get(n, "Kind"),
                CheckedOutBy = n == drawing ? "tester" : "other",
                CheckoutSessionId = n == drawing ? Field(plugin, "checkoutSessionId") : Guid.NewGuid(),
                DrawingReviewLocked = n == model && reads == 1,
                OperationAccess = new { CanArchive = n == drawing || reads == 2 }
            }).ToArray());
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) };
        });
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://drawing-scope.invalid/") };
        SetField(client, "httpClient", http);
        SetField(plugin, "apiClient", client);
        void Refresh() => ((Task)TreeCall(plugin, "RefreshArchiveSelectionAccessAsync", drawing, project, CancellationToken.None))
            .GetAwaiter().GetResult();
        Refresh();
        Check(reads == 1 && (bool)Get(drawing, "HasCurrentEditSession") && (bool)Get(model, "DrawingReviewLocked")
            && !(bool)Get(Get(model, "OperationAccess"), "CanArchive") && Equals(Get(model, "CheckedOutBy"), "other"),
            "图模一次读取权限，保留审核锁和他人编辑状态");
        Set(drawing, "DocumentId", null);
        Refresh();
        Check(reads == 2 && !(bool)Get(model, "DrawingReviewLocked") && (bool)Get(Get(model, "OperationAccess"), "CanArchive")
            && !(bool)Get(model, "HasCurrentEditSession"), "首次存档配图也刷新模型权限，退回不授予编辑会话");
        Refresh();
        Check(reads == 3 && Get(model, "OperationAccess") == null && Get(model, "CheckedOutBy") == null,
            "跨项目记录不能沿用上次可存档的授权");

        var root = Node("整机.SLDASM", "Assembly");
        var parts = Enumerable.Range(1, 213).Select(i => Node("组件" + i + ".SLDPRT", "Part")).ToArray();
        foreach (var part in parts) ((IList)Get(root, "Children")).Add(part);
        var batch = new[] { root }.Concat(parts).ToArray();
        var arguments = new[] { root, Checked(batch) };
        Check(Selected(resolve.Invoke(null, arguments)).SequenceEqual(batch), "普通装配的 214 项选择不受影响");
        var clock = Stopwatch.StartNew();
        for (var i = 0; i < 30; i++) resolve.Invoke(null, arguments);
        Console.WriteLine("通过 {0} 项。214 项内存树预热后映射 30 次共 {1:F2} ms，不含原生读取及网络。", passed, clock.Elapsed.TotalMilliseconds);
    }
}
