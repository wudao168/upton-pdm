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
        var unavailableCard = false;
        var model = new Proxy(modelType, call =>
        {
            if (call.MethodName == "GetPathName") return path;
            if (call.MethodName == "get_Extension")
            {
                nativeReads++;
                if (unavailableCard) throw new InvalidCastException("测试属性接口不可用");
                return null;
            }
            throw new Exception("意外的模型访问 " + call.MethodName);
        }).GetTransparentProxy();
        var loaded = true;
        SetField(plugin, "application", new Proxy(appType, call =>
            call.MethodName == "GetDocuments" ? (loaded ? new[] { model } : Array.Empty<object>())
                : throw new Exception(call.MethodName)).GetTransparentProxy());
        SetField(plugin, "currentTree", node);
        object Read(bool identityOnly) => TreeCall(plugin, "ReadArchiveMainDrawing", node, null, project, identityOnly);
        var full = Read(false);
        var core = Read(true);
        TreeCheck(nativeReads == 1 && !(bool)Get(core, "HasComparisonFields") && Get(core, "Serial") == null, "关闭后仍在读取对照字段。");
        var comparison = Type("ArchiveMainDrawingReview");
        object Roundtrip(object review) => serializer.Deserialize(serializer.Serialize(review), comparison);
        bool CanResume(object current, object previous, Guid? stagedId = null) =>
            !((IEnumerable<string>)TreeCall(current, "DifferencesForResume", previous, stagedId)).Any();
        bool Same(object current, object previous) => (bool)TreeCall(current, "SameAs", previous);
        var legacy = serializer.Deserialize(serializer.Serialize(new
        {
            ProjectId = projectId, Path = path, Configuration = Get(full, "Configuration"), DocumentLoaded = true
        }), comparison);
        foreach (var current in new[] { full, core })
        {
            TreeCheck(CanResume(current, Roundtrip(full)) && CanResume(current, Roundtrip(core)) && CanResume(current, legacy),
                "暂存续提误将提醒开关或历史对照字段缺失作为阻断条件。");
            TreeCheck(!CanResume(current, null) && !CanResume(current, New("ArchiveMainDrawingReview")),
                "缺少整份主图身份记录时不能直接续提。");
            foreach (var name in new[] { "Path", "Configuration", "ProjectId", "RegisteredDocumentId", "DocumentLoaded" })
            {
                var changed = Roundtrip(current);
                object value = name.EndsWith("Id") ? Guid.NewGuid() : name == "DocumentLoaded" ? false : "another";
                Set(changed, name, value);
                TreeCheck(!Same(current, changed) && !CanResume(current, changed), "主图身份保护失效 " + name);
            }
        }
        var matched = Roundtrip(full);
        Set(matched, "MaterialName", Get(project, "Name"));
        Set(matched, "DrawingNumber", "70000001.01");
        Set(matched, "Model", "70000001.02");
        TreeCheck(!(bool)Get(matched, "HasWarning") && Same(full, core), "正常对照或同身份判断异常。");
        foreach (var name in new[] { "ProjectName", "Serial", "Name", "MaterialName", "DrawingNumber", "Model" })
        foreach (var value in new[] { "另一条记录", "", null })
        {
            var changed = Roundtrip(matched);
            Set(changed, name, value);
            TreeCheck(Same(matched, changed) && CanResume(matched, changed) && CanResume(core, changed),
                "对照信息变化不应撤销确认或阻止续提 " + name);
            TreeCheck(((IEnumerable<string>)TreeCall(matched, "AdvisoryDifferences", changed)).Any(),
                "对照信息变化后未提示 " + name);
        }
        Console.WriteLine("PASS 六个提醒字段变化、空值、无法读取均只提醒，旧暂存及开关切换按真实身份核对");

        // Check the actual pre-submit verifier against a registered source and a
        // model whose property manager is unavailable, without a native session.
        var registered = New("DocumentDto");
        var documentId = Guid.NewGuid();
        Set(registered, "Id", documentId);
        Set(registered, "ProjectId", projectId);
        Set(registered, "Name", "登记名称已更新");
        Set(node, "DocumentId", documentId);
        var prior = Roundtrip(matched);
        Set(prior, "RegisteredDocumentId", documentId);
        Set(prior, "ProjectName", "原项目名称");
        Set(prior, "Serial", "90000000");
        TreeCheck(CanResume(prior, legacy, documentId) && !CanResume(prior, legacy, Guid.NewGuid()),
            "旧暂存首次登记的图档身份没有按暂存根图复核。");
        void Verify(object confirmed) => TreeCall(plugin, "VerifyArchiveMainDrawing", confirmed, projectId, registered, project);
        void ExpectBlocked(object confirmed, string reason)
        {
            try { Verify(confirmed); }
            catch (TargetInvocationException error) when (error.InnerException is InvalidOperationException) { return; }
            throw new InvalidOperationException("提交前未拦截 " + reason);
        }
        // Install just the in-memory result accumulator. No dialog thread, PLM
        // request or SOLIDWORKS instance is needed for the three checkpoints.
        var currentSession = Type("ArchiveSession").GetField("current", Flags);
        TreeCheck(currentSession.GetValue(null) == null, "测试需要独立的存档会话。");
        using (var session = (IDisposable)New("ArchiveSession", System.Threading.CancellationToken.None))
        {
            currentSession.SetValue(null, session);
            try
            {
                var silent = Roundtrip(prior);
                Set(silent, "IdentityOnly", true);
                Set(silent, "HasComparisonFields", false);
                var initialReads = nativeReads;
                Verify(silent);
                TreeCheck(nativeReads == initialReads && Get(session, "MainDrawingReminder") == null,
                    "关闭提醒后仍访问主图属性或产生提醒。");
                unavailableCard = true;
                Verify(prior);
                unavailableCard = false;
                Verify(prior);
                Verify(prior);
                var notice = (string)Get(session, "MainDrawingReminder");
                foreach (var text in new[] { "项目名称", "项目序列号", "主图名称", "主图物料名称", "主图图号", "主图型号" })
                    TreeCheck(notice != null && notice.Contains(text) && notice.IndexOf(text, StringComparison.Ordinal)
                        == notice.LastIndexOf(text, StringComparison.Ordinal), "提醒缺失或重复 " + text);
                Console.WriteLine("PASS 三次复核含属性接口异常，主图变更按字段合并，每项只提醒一次");
            }
            finally { currentSession.SetValue(null, null); unavailableCard = false; }
        }
        foreach (var name in new[] { "Path", "Configuration", "ProjectId", "RegisteredDocumentId" })
        {
            var wrong = Roundtrip(prior);
            Set(wrong, name, name.EndsWith("Id") ? (object)Guid.NewGuid() : "another");
            ExpectBlocked(wrong, name);
        }
        loaded = false;
        ExpectBlocked(prior, "主图已卸载");
        loaded = true;
        Set(node, "DocumentId", null);
        var beforeDisabled = nativeReads;
        TreeCall(plugin, "VerifyArchiveMainDrawing", core, projectId, null, project);
        TreeCheck(nativeReads == beforeDisabled, "关闭提醒后提交前复核意外读取属性。");
        Console.WriteLine("PASS 提交前允许名称、序列号和属性变化，仍拦截主图身份、路径、项目、配置和加载状态变化");

        var mode = Enum.Parse(Type("BatchOperationKind"), "CheckIn");
        using var dialog = (Form)New("BatchOperationDialog", node, LinkedItems(node), projects, projectId, "tester",
            mode, null, null, null, true, false, 0);
        using var host = new Panel { Size = new Size(866, 920) };
        dialog.TopLevel = false;
        dialog.FormBorderStyle = FormBorderStyle.None;
        dialog.MinimumSize = Size.Empty;
        dialog.Dock = DockStyle.Fill;
        host.Controls.Add(dialog);
        var mismatch = Roundtrip(matched);
        Set(mismatch, "MaterialName", "别的物料");
        Set(mismatch, "DrawingNumber", "90000000.00");
        Set(mismatch, "Model", "90000000.01");
        TreeCall(dialog, "SetMainDrawing", mismatch);
        dialog.Visible = true;
        host.CreateControl();
        var panel = (Control)Field(dialog, "mainDrawingPanel");
        var confirm = (Button)Field(dialog, "confirmMainDrawing");
        var submit = (Button)Field(dialog, "execute");
        SetField(dialog, "archiveAnalysisReady", true);
        ((HashSet<string>)Field(dialog, "checkedPaths")).Add(path);
        TreeCall(dialog, "UpdateWorkflowButtons");
        TreeCheck(panel.Visible && confirm.Enabled && !submit.Enabled && dialog.AcceptButton == null
            && new[] { "materialNameCheck", "drawingNumberCheck", "modelCheck" }
                .All(key => ((Label)Field(dialog, key)).Text.Contains("不符")), "不符时应标记并等待人工确认。");
        confirm.PerformClick();
        void CheckConfirmed(string context)
        {
            TreeCheck(submit.Enabled && !confirm.Enabled && Get(dialog, "ConfirmedMainDrawing") != null
                && dialog.DialogResult == DialogResult.None && dialog.AcceptButton == null, "确认后应等待手动提交 " + context);
        }
        CheckConfirmed("图号、型号、物料均不符");
        Set(project, "Name", "调整后的项目");
        Set(project, "SerialNumbers", new List<string> { "70000002" });
        TreeCall(dialog, "RefreshMainDrawingReview");
        CheckConfirmed("同一项目改名和变更序列号");
        TreeCheck(((TextBox)Field(dialog, "mainDrawingProject")).Text == "调整后的项目"
            && ((TextBox)Field(dialog, "mainDrawingSerial")).Text == "70000002", "确认后未刷新最新项目对照值。");
        foreach (var value in new[] { "变更", "", null })
        {
            var refreshed = Roundtrip(matched);
            foreach (var name in new[] { "Name", "MaterialName", "DrawingNumber", "Model" }) Set(refreshed, name, value);
            TreeCall(dialog, "SetMainDrawing", refreshed);
            CheckConfirmed("主图信息变化、空值或读取失败");
        }
        Set(project, "Name", "对照测试");
        Set(project, "SerialNumbers", new List<string> { "70000001" });
        TreeCall(dialog, "SetMainDrawing", matched);
        CheckConfirmed("恢复匹配");
        var newIdentity = Roundtrip(matched);
        Set(newIdentity, "Path", path + ".other");
        TreeCall(dialog, "SetMainDrawing", newIdentity);
        TreeCheck(!submit.Enabled && Get(dialog, "ConfirmedMainDrawing") == null, "主图发生切换后仍沿用旧确认。");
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
        TreeCall(dialog, "SetMainDrawing", matched);
        TreeCheck(panel.Visible && !submit.Enabled && confirm.Enabled, "开启提醒时完全匹配仍须手动确认。");
        confirm.PerformClick();
        CheckConfirmed("完全匹配");
        Console.WriteLine("PASS 匹配和不符均须一次人工确认，提醒值刷新保留确认，切换主图失效，关闭跳过对照且仍需提交");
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
