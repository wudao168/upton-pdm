using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;

internal static partial class Program
{
    // No settings profile, native process, or server is touched by this scenario.
    private static object capturedArchivePreference;
    private static Task<TResult> CaptureArchivePreference<TSettings, TResult>(TSettings settings)
    {
        capturedArchivePreference = settings;
        return Task.FromResult(Activator.CreateInstance<TResult>());
    }

    private static void ArchiveMainDrawingPreferenceScenario()
    {
        var serializer = new JavaScriptSerializer();
        var settings = serializer.Deserialize("{\"SchemaVersion\":3,\"CacheLimitGigabytes\":40}", Type("PluginSettings"));
        const string option = "CheckDrawingNumberAndSerial";
        TreeCheck((bool)Get(settings, option) && (bool)Get(New("PluginSettings"), option), "首次安装和已有配置都应默认开启。");
        var ctor = Type("PluginSettingsDialog").GetConstructors(Flags).Single();
        Delegate Callback(int index)
        {
            var type = ctor.GetParameters()[index].ParameterType;
            var invoke = type.GetMethod("Invoke");
            return Delegate.CreateDelegate(type, typeof(Program).GetMethod(nameof(CaptureArchivePreference), Flags)
                .MakeGenericMethod(invoke.GetParameters()[0].ParameterType, invoke.ReturnType.GetGenericArguments()[0]));
        }
        foreach (var initial in new[] { true, false })
        {
            using var settingsDialog = (Form)ctor.Invoke(new[] { settings, "2026.12", Callback(2), Callback(3) });
            var box = (CheckBox)Field(settingsDialog, "checkDrawingNumberAndSerial");
            TreeCheck(box.Checked == initial && box.Enabled && box.Text == "校验图号和序列号", "设置页状态不正确。");
            settingsDialog.PerformLayout();
            box.Parent.PerformLayout();
            TreeCheck(!box.Bounds.IntersectsWith(((Control)Field(settingsDialog, "plannedTaskScrollInterval")).Bounds)
                && box.Width >= TextRenderer.MeasureText(box.Text, box.Font).Width + 20 && box.Height >= box.Font.Height,
                "校验开关未能完整显示。");
            box.Checked = !initial;
            ((Task)TreeCall(settingsDialog, "SaveAsync")).GetAwaiter().GetResult();
            settings = serializer.Deserialize(serializer.Serialize(capturedArchivePreference), Type("PluginSettings"));
            TreeCall(settings, "Normalize");
            TreeCheck((bool)Get(settings, option) != initial && (int)Get(settings, "CacheLimitGigabytes") == 40, "设置保存或再次读取失败。");
        }
        Console.WriteLine("PASS 设置默认开启、手动关闭、再次开启及旧配置兼容");

        var node = New("CadTreeNode");
        var path = assembly.Location; // existing path for the selection predicate only
        Set(node, "FileName", "sample.SLDDRW");
        Set(node, "FullPath", path);
        Set(node, "Kind", Enum.Parse(Type("CadDocumentKind"), "Drawing"));
        var project = New("ProjectDto");
        var projectId = Guid.NewGuid();
        Set(project, "Id", projectId);
        Set(project, "Code", "P001");
        Set(project, "Name", "对照测试");
        Set(project, "CanReadContent", true);
        Set(project, "CanSubmitArchive", true);
        Set(project, "SerialNumbers", new List<string> { "70000001" });
        var projects = Array.CreateInstance(Type("ProjectDto"), 1);
        projects.SetValue(project, 0);
        var plugin = New("PdmAddin");
        var appType = Type("PdmAddin").GetField("application", Flags).FieldType;
        var modelType = appType.Assembly.GetType("SolidWorks.Interop.sldworks.ModelDoc2", true);
        var nativeReads = 0;
        var model = new Proxy(modelType, call =>
        {
            if (call.MethodName == "GetPathName") return path;
            if (call.MethodName == "get_Extension") { nativeReads++; return null; }
            throw new Exception("意外的模型访问 " + call.MethodName);
        }).GetTransparentProxy();
        SetField(plugin, "application", new Proxy(appType, call =>
            call.MethodName == "GetDocuments" ? new[] { model } : throw new Exception(call.MethodName)).GetTransparentProxy());
        SetField(plugin, "currentTree", node);
        object Read(bool identityOnly) => TreeCall(plugin, "ReadArchiveMainDrawing", node, null, project, identityOnly);
        var full = Read(false);
        var core = Read(true);
        TreeCheck(nativeReads == 1 && !(bool)Get(core, "HasComparisonFields") && Get(core, "Serial") == null, "关闭后仍在读取对照字段。");
        var comparison = Type("ArchiveMainDrawingReview");
        object Roundtrip(object review) => serializer.Deserialize(serializer.Serialize(review), comparison);
        bool CanResume(object current, object previous) =>
            !((IEnumerable<string>)TreeCall(current, "DifferencesForResume", previous, null)).Any();
        TreeCheck(CanResume(core, Roundtrip(core)) && CanResume(core, full) && !CanResume(full, core)
            && !CanResume(core, null) && !CanResume(core, New("ArchiveMainDrawingReview")), "暂存续提模式核对异常。");
        var incoherent = Roundtrip(full);
        Set(incoherent, "IdentityOnly", true);
        TreeCheck(!CanResume(core, incoherent) && !(bool)TreeCall(core, "SameAs", full) && !(bool)TreeCall(full, "SameAs", core),
            "校验设置冲突时沿用了旧确认。");
        var changedFields = Roundtrip(full);
        Set(changedFields, "DrawingNumber", "90000000");
        Set(changedFields, "MaterialName", "另一物料");
        TreeCheck(!CanResume(full, changedFields) && CanResume(core, changedFields), "主图字段校验未跟随本次设置。");
        foreach (var name in new[] { "Path", "Configuration", "ProjectId", "RegisteredDocumentId", "DocumentLoaded" })
        {
            var changed = Roundtrip(core);
            object value = name.EndsWith("Id") ? Guid.NewGuid() : name == "DocumentLoaded" ? false : "another";
            Set(changed, name, value);
            TreeCheck(!CanResume(core, changed), "关闭后未保留保护 " + name);
        }
        TreeCall(plugin, "VerifyArchiveMainDrawing", core, projectId, null, project);
        TreeCheck(nativeReads == 1, "提交前复核意外读取属性。");
        Console.WriteLine("PASS 未读取对照属性，主图身份、路径、项目、配置、加载状态和暂存续提均核验");

        var mode = Enum.Parse(Type("BatchOperationKind"), "CheckIn");
        using var dialog = (Form)New("BatchOperationDialog", node, LinkedItems(node), projects, projectId, "tester",
            mode, null, null, null, true, false, 0);
        using var host = new Panel { Size = new Size(866, 920) };
        dialog.TopLevel = false;
        dialog.FormBorderStyle = FormBorderStyle.None;
        dialog.MinimumSize = Size.Empty;
        dialog.Dock = DockStyle.Fill;
        host.Controls.Add(dialog);
        TreeCall(dialog, "SetMainDrawing", full);
        dialog.Visible = true;
        host.CreateControl();
        var panel = (Control)Field(dialog, "mainDrawingPanel");
        var confirm = (Button)Field(dialog, "confirmMainDrawing");
        var submit = (Button)Field(dialog, "execute");
        SetField(dialog, "archiveAnalysisReady", true);
        ((HashSet<string>)Field(dialog, "checkedPaths")).Add(path);
        TreeCall(dialog, "UpdateWorkflowButtons");
        TreeCheck(panel.Visible && confirm.Enabled && !submit.Enabled && dialog.AcceptButton == null, "开启状态必须手动确认。");
        confirm.PerformClick();
        TreeCheck(submit.Enabled && Get(dialog, "ConfirmedMainDrawing") != null, "人工确认后提交未启用。");
        TreeCall(dialog, "SetMainDrawing", core);
        TreeCheck(!panel.Visible && !confirm.Enabled && submit.Enabled && submit.Text == "确认提交"
            && dialog.AcceptButton == null && dialog.DialogResult == DialogResult.None && Get(dialog, "ConfirmedMainDrawing") == null,
            "关闭时应隐藏整块主图对照并等待用户提交。");
        var selected = Type("ArchiveSelection").GetMethod("Read", Flags).Invoke(null, new object[] { dialog, DialogResult.OK });
        TreeCheck((bool)Get(Field(selected, "MainDrawingSnapshot"), "IdentityOnly"), "选择结果未保留身份校验。");
        Set(project, "CanSubmitArchive", false);
        TreeCall(dialog, "RefreshMainDrawingReview");
        TreeCheck(!submit.Enabled, "撤销项目权限后仍可提交。");
        Set(project, "CanSubmitArchive", true);
        TreeCall(dialog, "SetMainDrawing", full);
        TreeCheck(panel.Visible && !submit.Enabled && confirm.Enabled, "恢复校验后沿用了旧确认。");
        Console.WriteLine("PASS 对照区域、人工确认、提交、项目权限及旧确认失效");
        foreach (var identityOnly in new[] { false, true })
        {
            var before = nativeReads;
            var clock = Stopwatch.StartNew();
            for (var i = 0; i < 500; i++) Read(identityOnly);
            Console.WriteLine("500 次隔离主图读取，校验{0}，耗时 {1:F1} ms，属性入口 {2} 次",
                identityOnly ? "关闭" : "开启", clock.Elapsed.TotalMilliseconds, nativeReads - before);
        }
    }
}
