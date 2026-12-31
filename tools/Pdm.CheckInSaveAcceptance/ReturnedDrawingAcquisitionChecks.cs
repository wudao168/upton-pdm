using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Runtime.Remoting.Messaging;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

internal static partial class Program
{
    private static async Task ReturnedDrawingAcquisitionChecks()
    {
        foreach (var cached in new[] { true, false })
            foreach (var selection in new[] { "图模混选", "单选模型", "单选工程图" })
                await VerifyReturnedDrawingAcquisition(cached, selection);
    }

    private static async Task VerifyReturnedDrawingAcquisition(bool cached, string selection)
    {
        using var fixture = new DiscardPathFixture();
        var plugin = fixture.Plugin;
        var manifest = fixture.Manifest;
        var project = (Guid)Get(manifest, "ProjectId");
        var part = fixture.Node;
        var drawing = fixture.AddWorkingPart("PART.SLDDRW");
        var unrelated = fixture.AddWorkingPart("OTHER.SLDDRW");
        var folder = Path.GetDirectoryName(fixture.CurrentPath) + Path.DirectorySeparatorChar;
        var ids = new[] { part, drawing, unrelated }.Select(n => (Guid)Get(n, "DocumentId")).ToArray();
        var paths = new[] { part, drawing, unrelated }.Select(n => (string)Get(n, "FullPath")).ToArray();
        var files = (IList)Get(manifest, "Files");
        Set(drawing, "Kind", Enum.Parse(Type("CadDocumentKind"), "Drawing"));
        Set(drawing, "DrawingViewsRead", true);
        ((IList)Get(drawing, "ReferencedModels")).Add(part);
        Set(part, "CheckedOutBy", null);
        Set(part, "CheckoutSessionId", null);
        Set(part, "Configuration", "成型");
        Set(part, "OpenedVersionId", Get(files[0], "VersionId"));
        Set(part, "ProvenanceProjectId", project);
        Set(files[0], "Configuration", "成型");
        Set(files[1], "IsRoot", true);
        Set(manifest, "RootDocumentId", ids[1]);
        Set(manifest, "RootVersionId", Get(files[1], "VersionId"));
        Set(manifest, "RootRelativePath", Get(drawing, "FileName"));
        Set(manifest, "ProjectCode", "QA");
        Set(manifest, "ForEdit", false);
        Set(manifest, "UsesLatestModelReferences", true);
        SetField(plugin, "currentTree", drawing);
        SetField(plugin, "currentProjectId", project);
        var edits = (IDictionary)Field(plugin, "localEdits");
        edits.Clear();
        SetField(plugin, "editJournal", New("EditDraftJournal", Path.Combine(fixture.DirectoryPath, "acquire-journal"), "fixture"));
        var contexts = (IDictionary)Field(plugin, "controlledOpenManifests");
        if (cached) contexts.Add(folder, manifest);
        var json = new JavaScriptSerializer();
        var partManifest = json.Deserialize(json.Serialize(manifest), manifest.GetType());
        var modelFiles = (IList)Get(partManifest, "Files");
        while (modelFiles.Count > 1) modelFiles.RemoveAt(1);
        Set(modelFiles[0], "IsRoot", true);
        Set(partManifest, "RootDocumentId", ids[0]);
        Set(partManifest, "RootVersionId", Get(files[0], "VersionId"));
        Set(partManifest, "RootRelativePath", Get(part, "FileName"));
        Set(partManifest, "ForEdit", true);
        var docs = ids.Select((id, i) => new
        {
            id, projectId = project, fileName = Path.GetFileName(paths[i]), kind = i == 0 ? 1 : 2,
            drawingReviewLocked = i == 2, operationAccess = new { canCheckout = i != 2 }
        }).ToArray();
        var editDrawing = selection != "单选模型";
        var editPart = selection != "单选工程图";
        var expected = editDrawing && editPart ? new[] { ids[0], ids[1] } : new[] { ids[editDrawing ? 1 : 0] };
        var granted = new List<Guid>();
        var unlocked = new List<Guid>();
        int reads = 0, rootReads = 0, modelReads = 0, relationReads = 0;
        using var handler = new ReferenceRecoveryHandler(request =>
        {
            var url = request.RequestUri.AbsolutePath;
            object value;
            if (url.EndsWith("/document-operation-rules")) value = new { disabledRuleIds = Array.Empty<string>() };
            else if (url.EndsWith("/documents")) value = docs;
            else if (url.EndsWith("/document-relations"))
            {
                relationReads++;
                value = new[] { new { modelDocumentId = ids[0], drawingDocumentId = ids[1] } };
            }
            else
            {
                var id = Guid.Parse(url.Split('/')[3]);
                var i = Array.IndexOf(ids, id);
                TreeCheck(i == 0 || i == 1, "不应获取未选配图");
                if (url.EndsWith("/open-manifest"))
                {
                    var body = json.Deserialize<Dictionary<string, object>>(request.Content.ReadAsStringAsync().GetAwaiter().GetResult());
                    TreeCheck((bool)body["forEdit"] == (i == 0 ? editPart : editDrawing), "不得请求未选图档的可写清单");
                    if (i == 0) { modelReads++; value = partManifest; }
                    else
                    {
                        rootReads++;
                        value = json.Deserialize(json.Serialize(manifest), manifest.GetType());
                        Set(value, "ForEdit", editDrawing);
                    }
                }
                else if (url.EndsWith("/versions"))
                {
                    var snapshot = new { documentId = id, docs[i].fileName, docs[i].kind,
                        configuration = i == 0 ? "成型" : "", children = Array.Empty<object>() };
                    value = new[] { new { id = Get(files[i], "VersionId"), sha256 = Get(files[i], "Sha256"),
                        fileLength = Get(files[i], "FileLength"), referenceSnapshot = snapshot } };
                }
                else if (url.EndsWith("/checkout"))
                {
                    TreeCheck(expected.Contains(id) && !granted.Contains(id) && reads > 0, "只可在核对视图后获取选中项一次");
                    granted.Add(id);
                    value = new { id, projectId = project, docs[i].fileName, docs[i].kind, checkedOutBy = "tester",
                        checkoutSessionId = Field(plugin, "checkoutSessionId"), checkedOutAt = new DateTime(2026, 12, 21, 9, 0, 0, DateTimeKind.Utc) };
                }
                else throw new Exception("意外的请求 " + url);
            }
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json.Serialize(value)) };
        });
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://discard-physical.invalid/") };
        http.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", "fixture");
        ((HttpClient)Field(fixture.Client, "httpClient")).Dispose();
        SetField(fixture.Client, "httpClient", http);
        SetField(fixture.Client, "controlledOpenHttpClient", http);
        var appType = plugin.GetType().GetField("application", Flags).FieldType;
        System.Type Interop(string name) => appType.Assembly.GetType("SolidWorks.Interop.sldworks." + name, true);
        var extension = new Proxy(Interop("ModelDocExtension"), call =>
            call.MethodName == "ListExternalFileReferences2" ? null : throw new Exception(call.MethodName)).GetTransparentProxy();
        var config = new Proxy(Interop("Configuration"), call => call.MethodName == "get_Name" ? "成型" : throw new Exception(call.MethodName)).GetTransparentProxy();
        var manager = new Proxy(Interop("ConfigurationManager"), call => call.MethodName == "get_ActiveConfiguration" ? config : throw new Exception(call.MethodName)).GetTransparentProxy();
        object ModelCall(IMethodCallMessage call, int i)
        {
            switch (call.MethodName)
            {
                case "GetPathName": return paths[i];
                case "GetTitle": return docs[i].fileName;
                case "GetType": return i == 0 ? 1 : 3;
                case "GetSaveFlag": return i == 2;
                case "IsOpenedReadOnly": return !unlocked.Contains(ids[i]);
                case "get_ConfigurationManager" when i == 0: return manager;
                case "get_Extension": return extension;
                case "GetEquationMgr": case "GetDesignTable": return null;
                case "SetReadOnlyState":
                    TreeCheck(!(bool)call.Args[0] && granted.Contains(ids[i]) && reads >= 2, "未完成复核就尝试解锁");
                    unlocked.Add(ids[i]);
                    return true;
                default: throw new Exception("意外的图档操作 " + call.MethodName);
            }
        }
        var nativePart = new SheetReferenceModelProxy(Interop("ModelDoc2"), false, call => ModelCall(call, 0)).GetTransparentProxy();
        var view = new AssemblyProxy(Interop("View"), call => call.MethodName switch
        {
            "get_ReferencedDocument" => nativePart,
            "get_ReferencedConfiguration" => "成型",
            "GetReferencedModelName" => paths[0],
            _ => throw new Exception(call.MethodName)
        }).GetTransparentProxy();
        var nativeDrawing = new SheetReferenceModelProxy(Interop("ModelDoc2"), true, call =>
        {
            if (call.MethodName != "GetViews") return ModelCall(call, 1);
            reads++;
            return new object[] { new object[] { null, view } };
        }).GetTransparentProxy();
        var other = new SheetReferenceModelProxy(Interop("ModelDoc2"), true, call => ModelCall(call, 2)).GetTransparentProxy();
        SetField(plugin, "application", new Proxy(appType, call => call.MethodName switch
        {
            "GetDocuments" => new[] { nativeDrawing, nativePart, other },
            "get_ActiveDoc" => nativeDrawing,
            "GetUserPreferenceStringValue" => "",
            _ => throw new Exception("不应切换窗口 " + call.MethodName)
        }).GetTransparentProxy());
        var selected = editDrawing && editPart ? LinkedItems(drawing, part) : LinkedItems(editDrawing ? drawing : part);
        var clock = Stopwatch.StartNew();
        await (Task)TreeCall(plugin, "AcquireExplicitlyFromPlmAsync", selected, project, null);
        clock.Stop();
        TreeCheck(relationReads == 0, "工程图入口不应额外按项目查询配图并扩大勾选范围");
        TreeCheck(granted.Count == expected.Length && unlocked.Count == expected.Length && edits.Count == expected.Length
            && expected.All(id => granted.Contains(id) && unlocked.Contains(id) && edits.Contains(id)),
            "授权、编辑记录或解锁范围错误");
        TreeCheck(rootReads == 2 && modelReads == (editPart ? 2 : 0) && reads == 2 && contexts.Contains(folder),
            $"工作清单和真实视图必须在获取前后各核实一次，根清单 {rootReads} 次，模型清单 {modelReads} 次，视图 {reads} 次，已缓存 {contexts.Contains(folder)}");
        TreeCheck(paths.All(p => File.ReadAllText(p) == DiscardPathFixture.Canonical), "修改了源文件");
        fixture.AssertOldUntouched();
        Console.WriteLine("PASS {0} {1}，授权 {2} 项，根清单 {3} 次，模型清单 {4} 次，视图 {5} 次，{6:F1} ms",
            cached ? "已有清单" : "恢复清单", selection, granted.Count, rootReads, modelReads, reads, clock.Elapsed.TotalMilliseconds);
    }
}
