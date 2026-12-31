using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.Remoting.Messaging;

internal static partial class Program
{
    private static void ArchiveDrawingCheckoutChecks()
    {
        using var fixture = new DiscardPathFixture();
        var plugin = fixture.Plugin;
        var manifest = fixture.Manifest;
        var project = Get(manifest, "ProjectId");
        var part = fixture.Node;
        var drawing = fixture.AddWorkingPart("PART.SLDDRW");
        var path = (string)Get(drawing, "FullPath");
        var files = (IList)Get(manifest, "Files");
        var documentId = Get(drawing, "DocumentId");
        Set(drawing, "Kind", Enum.Parse(Type("CadDocumentKind"), "Drawing"));
        Set(manifest, "RootDocumentId", documentId);
        Set(manifest, "RootRelativePath", Get(drawing, "FileName"));
        Set(manifest, "RootVersionId", Get(files[1], "VersionId"));
        Set(manifest, "ProjectCode", "QA");
        Set(manifest, "ForEdit", true);
        Set(files[1], "IsRoot", true);
        Set(files[0], "IsRoot", false);
        Set(part, "Configuration", "成型");
        Set(part, "OpenedVersionId", Get(files[0], "VersionId"));
        Set(part, "ProvenanceProjectId", project);
        SetField(plugin, "currentTree", drawing);
        SetField(plugin, "currentProjectId", project);

        var appType = plugin.GetType().GetField("application", Flags).FieldType;
        System.Type Interop(string name) => appType.Assembly.GetType("SolidWorks.Interop.sldworks." + name, true);
        var extension = new Proxy(Interop("ModelDocExtension"), call =>
            call.MethodName == "ListExternalFileReferences2" ? null : throw new Exception(call.MethodName)).GetTransparentProxy();
        var modelPath = fixture.CurrentPath;
        var configuration = "成型";
        var showView = true;
        var reads = 0;
        object ModelCall(IMethodCallMessage call, string source, int kind) => call.MethodName switch
        {
            "GetPathName" => source,
            "GetTitle" => Path.GetFileName(source),
            "GetType" => kind,
            "GetSaveFlag" => false,
            "IsOpenedReadOnly" => true,
            "get_Extension" => extension,
            "GetEquationMgr" or "GetDesignTable" => null,
            _ => throw new Exception("不应保存、切换、解锁或读取工程图的装配配置：" + call.MethodName)
        };
        var nativePart = new SheetReferenceModelProxy(Interop("ModelDoc2"), false, call =>
            ModelCall(call, modelPath, 1)).GetTransparentProxy();
        var view = new AssemblyProxy(Interop("View"), call => call.MethodName switch
        {
            "get_ReferencedDocument" => nativePart,
            "get_ReferencedConfiguration" => configuration,
            "GetReferencedModelName" => modelPath,
            _ => throw new Exception(call.MethodName)
        }).GetTransparentProxy();
        var nativeDrawing = new SheetReferenceModelProxy(Interop("ModelDoc2"), true, call =>
        {
            if (call.MethodName != "GetViews") return ModelCall(call, path, 3);
            reads++;
            // Only the second sheet contains a real model view. Index 0 is the sheet itself.
            return new object[] { new object[] { view }, new object[] { null, showView ? view : null } };
        }).GetTransparentProxy();
        SetField(plugin, "application", new Proxy(appType, call => call.MethodName switch
        {
            "GetDocuments" => new[] { nativeDrawing, nativePart },
            "get_ActiveDoc" => nativeDrawing,
            "GetUserPreferenceStringValue" => "",
            _ => throw new Exception("不应操作真实窗口：" + call.MethodName)
        }).GetTransparentProxy());

        var mixed = LinkedItems(drawing, part);
        void Context() => TreeCallStatic("PdmAddin", "DrawingCheckoutContext", path, project, documentId, manifest, mixed);
        void Verify(Array selected) => TreeCall(plugin, "VerifyDrawingCheckoutViews", nativeDrawing, path, manifest,
            selected, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        void Reject(Action action, string reason)
        {
            try { action(); }
            catch (TargetInvocationException e) when (e.InnerException is InvalidOperationException)
            {
                Console.WriteLine("PASS 拦截" + reason);
                return;
            }
            throw new Exception("未拦截" + reason);
        }
        Context();
        Verify(mixed);
        Verify(LinkedItems(part));
        TreeCheck(reads == 2, "获取权限时应按工程图实际视图一次核实选中模型。");
        Console.WriteLine("PASS 按图模工作副本绑定恢复清单，图模混选和单选模型均能核对第二页引用");
        configuration = "展开";
        Reject(() => Verify(mixed), "获取期间所选模型引用配置改变");
        configuration = "成型";
        showView = false;
        Reject(() => Verify(mixed), "只剩图页占位视图且模型仍加载");
        Verify(LinkedItems(drawing));
        Console.WriteLine("PASS 只选工程图不要求被移除模型也入选");
        showView = true;
        modelPath = fixture.OldPath;
        Reject(() => Verify(mixed), "同名模型来自另一工作目录");
        modelPath = fixture.CurrentPath;
        Set(part, "FullPath", fixture.OldPath);
        Reject(Context, "勾选模型路径与工作副本清单不同");
        Set(part, "FullPath", fixture.CurrentPath);
        Set(files[0], "VersionId", Guid.NewGuid());
        Reject(Context, "服务器模型版本与本地绑定不一致");
        Set(files[0], "VersionId", Get(part, "OpenedVersionId"));
        Set(manifest, "ProjectId", Guid.NewGuid());
        Reject(Context, "跨项目清单");
        Set(manifest, "ProjectId", project);
        Context();
        Verify(mixed);
        fixture.AssertOldUntouched();
        TreeCheck(File.ReadAllText(path) == DiscardPathFixture.Canonical
            && File.ReadAllText(fixture.CurrentPath) == DiscardPathFixture.Canonical
            && fixture.Handler.Downloads == 0, "核对工作区时不应下载或覆盖图模。");
        Console.WriteLine("PASS 恢复原范围后重试通过，保留原文件及旧工作副本");
    }
}
