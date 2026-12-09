using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Reflection;
using System.Runtime.Remoting.Messaging;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;

internal static partial class Program
{
    static async Task ProjectStateRefreshScenario()
    {
        void Check(bool ok,string message){if(!ok)throw new Exception(message);Console.WriteLine("PASS: "+message);}
        var id=Guid.NewGuid();var handler=new ProjectStateHandler(id);
        using(var client=(IDisposable)New("PdmApiClient","http://project-state.invalid/"))
        using(var http=new HttpClient(handler){BaseAddress=new Uri("http://project-state.invalid/")})
        using(var selector=(Control)New("ProjectBrowserControl",false,true))
        {
            SetField(client,"httpClient",http);Set(client,"EditJournalScope","fixture");var plugin=New("PdmAddin");SetField(plugin,"apiClient",client);
            async Task Refresh(CancellationToken token=default(CancellationToken))=>await (Task)Type("PdmAddin").GetMethod("RefreshArchiveProjectsAsync",Flags).Invoke(plugin,new object[]{token});
            object Project()=>((IEnumerable)Field(plugin,"availableProjects")).Cast<object>().Single();
            ListViewItem Row()=> (ListViewItem)Type("ProjectBrowserDialog").GetMethod("CreateProjectItem",Flags).Invoke(null,new[]{Project(),(object)false});
            await Refresh();TreeCall(selector,"SetProjects",Field(plugin,"availableProjects"));TreeCall(selector,"SelectProject",(Guid?)id);
            Check(Row().SubItems[1].Text=="暂无图档","初始无图档使用服务器0计数");
            handler.Count=60;await Refresh();TreeCall(selector,"SetProjects",Field(plugin,"availableProjects"));
            Check(handler.Calls==2&&Row().SubItems[1].Text=="有图档（60）"&&Row().BackColor==Color.FromArgb(232,245,233),"完成存档后再次进入读取60份图档并显示绿色");
            Check((Guid?)Get(selector,"SelectedProjectId")==id,"更新项目元数据保留项目选择");
            handler.Count=0;await Refresh();Check(Row().SubItems[1].Text=="暂无图档"&&Row().BackColor!=Color.FromArgb(232,245,233),"服务器图档被移除时不使用本地累计数量冒充状态");
            handler.Allowed=false;await Refresh();TreeCall(selector,"SetProjects",Field(plugin,"availableProjects"));
            Check((Guid?)Get(selector,"SelectedProjectId")==null&&Row().SubItems[3].Text=="无存档权限","权限变化同次刷新生效");
            var previous=Field(plugin,"availableProjects");handler.Fail=true;var failed=false;
            try{await Refresh();}catch(InvalidOperationException){failed=true;}
            Check(failed&&ReferenceEquals(previous,Field(plugin,"availableProjects")),"刷新失败不捏造状态且停止建立使用旧状态的新存档窗口");
            handler.Fail=false;using(var cancel=new CancellationTokenSource()){handler.BeforeReply=()=>cancel.Cancel();var cancelled=false;try{await Refresh(cancel.Token);}catch(OperationCanceledException){cancelled=true;}Check(cancelled&&ReferenceEquals(previous,Field(plugin,"availableProjects")),"取消刷新不覆盖当前列表");}
            handler.BeforeReply=()=>Set(client,"EditJournalScope","other-company");var changed=false;try{await Refresh();}catch(OperationCanceledException){changed=true;}
            Check(changed&&ReferenceEquals(previous,Field(plugin,"availableProjects")),"账号公司切换后不接受旧请求的项目状态");
        }

        await WorkspaceProjectStateRefreshScenario();
    }

    static async Task WorkspaceProjectStateRefreshScenario()
    {
        void Check(bool value, string message)
        {
            TreeCheck(value, message);
            Console.WriteLine("PASS: " + message);
        }

        var handler = new WorkspaceProjectStateHandler();
        using var lifetime = new CancellationTokenSource();
        using var client = (IDisposable)New("PdmApiClient", "http://workspace-project-state.invalid/");
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://workspace-project-state.invalid/") };
        using var pane = (Control)New("PdmTaskPaneControl", "测试");
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "workspace-fixture");
        SetField(client, "httpClient", http);
        Set(client, "EditJournalScope", "workspace-fixture");
        var plugin = New("PdmAddin");
        SetField(plugin, "apiClient", client);
        SetField(plugin, "lifetime", lifetime);
        SetField(plugin, "authenticatedUsername", "tester");
        SetField(plugin, "taskPaneControl", pane);

        var host = Application.OpenForms.Cast<Form>().Single();
        host.ClientSize = new Size(440, 1020);
        host.Controls.Add(pane);
        pane.CreateControl();
        var tabs = (TabControl)Field(pane, "tabs");
        tabs.SelectedTab = tabs.TabPages.Cast<TabPage>().Single(tab => tab.Text == "工作区");
        var workspace = Field(pane, "projectDocuments");
        var fixtureWorkspace = Path.Combine(Path.GetTempPath(), "uplm-project-state-" + Guid.NewGuid().ToString("N"));
        SetField(workspace, "workspaceRootResolver", new Func<string>(() => fixtureWorkspace));
        var selector = Field(workspace, "projectSelector");
        var browse = (Button)Field(selector, "browse");
        var browserOpened = pane.GetType().GetEvent("WorkspaceProjectBrowserOpened", Flags);
        var onOpened = plugin.GetType().GetMethod("OnWorkspaceProjectBrowserOpened", Flags);
        browserOpened.GetAddMethod(true).Invoke(pane, new object[] { Delegate.CreateDelegate(browserOpened.EventHandlerType, plugin, onOpened) });

        object Picker() => Field(workspace, "inlineProjectBrowser");
        ListViewItem ProjectRow(Guid id) => ((ListView)Field(Picker(), "childProjects")).Items.Cast<ListViewItem>()
            .Single(row => Equals(Get(row.Tag, "Id"), id));
        ListViewItem TargetRow() => ProjectRow(handler.TargetId);
        void ClosePicker() => ((Button)Field(Picker(), "cancel")).PerformClick();
        Task Refresh() => (Task)TreeCall(plugin, "RefreshWorkspaceProjectsAsync");
        void MarkArchiveCommitted() => TreeCall(plugin, "MarkWorkspaceProjectsChanged");

        await (Task)TreeCall(plugin, "RefreshArchiveProjectsAsync", lifetime.Token);
        TreeCall(pane, "SetProjects", Field(plugin, "availableProjects"));
        TreeCall(selector, "SelectProject", handler.PreviousProjectId);
        var root = New("CadTreeNode");
        Set(root, "FileName", "Fixture.SLDASM");
        TreeCall(pane, "SetProjectTree", handler.PreviousProjectId, root);
        browse.PerformClick();
        Check(TargetRow().SubItems[1].Text == "暂无图档" && handler.Calls == 1, "工作区首次浏览使用已读取的零计数，未重复请求项目清单");
        ClosePicker();

        handler.Count = 466;
        MarkArchiveCommitted();
        Check(handler.Calls == 1, "存档提交后工作区未浏览时不增加请求");
        var response = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        handler.DelayResponse = response.Task;
        var elapsed = Stopwatch.StartNew();
        browse.PerformClick();
        var browseReturnedMs = elapsed.Elapsed.TotalMilliseconds;
        await TreeWait(() => handler.Calls == 2, "打开选择项目未自动请求服务端状态");
        var picker = Picker();
        var selected = TargetRow();
        selected.Selected = true;
        Check(selected.SubItems[1].Text.Contains("正在核对"), "服务器返回前显示正在核对，避免沿用旧零计数");
        var overlappingRefresh = Refresh();
        Check(handler.Calls == 2, "同次浏览的并发刷新共用一个项目请求");
        response.SetResult(true);
        await overlappingRefresh;
        await TreeWait(() => TargetRow().SubItems[1].Text == "有图档（466）", "项目行未自动显示归档后的数量");
        Check(ReferenceEquals(picker, Picker()) && TargetRow().Selected && TargetRow().BackColor == Color.FromArgb(232, 245, 233),
            "当前选择区原位显示466份图档、保留所选子项目并应用有图档样式");
        Check(Equals(Get(selector, "SelectedProjectId"), handler.PreviousProjectId) && ReferenceEquals(Field(workspace, "root"), root),
            "更新图档状态保留原工作区项目与图档树");
        Console.WriteLine($"OBSERVED: simulated-http projects=31 documents=466 responseBytes={handler.ResponseBytes} browse-return-ms={browseReturnedMs:F1} auto-update-ms={elapsed.Elapsed.TotalMilliseconds:F1} requests=1");
        ClosePicker();
        browse.PerformClick();
        Check(TargetRow().SubItems[1].Text == "有图档（466）" && handler.Calls == 2, "无新提交时重新打开工作区沿用已核实状态");
        ClosePicker();

        handler.DelayResponse = null;
        handler.Fail = true;
        MarkArchiveCommitted();
        browse.PerformClick();
        await Refresh();
        await TreeWait(() => TargetRow().SubItems[1].Text.Contains("状态待核对"), "读取失败时未标记图档状态待核对");
        Check(handler.Calls == 3 && ReferenceEquals(Field(workspace, "root"), root), "项目读取失败保留当前工作区，且不发起额外请求");
        ClosePicker();
        handler.Fail = false;
        handler.Count = 467;
        browse.PerformClick();
        await TreeWait(() => TargetRow().SubItems[1].Text == "有图档（467）", "重新浏览未核对项目时没有正常重试");
        Check(handler.Calls == 4, "读取失败后重新浏览只重试一次，并显示服务端新计数");

        var beforeSecondCommit = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        handler.Count = 468;
        handler.DelayResponse = beforeSecondCommit.Task;
        MarkArchiveCommitted();
        await TreeWait(() => handler.Calls == 5, "选择区已打开时，没有响应新的存档提交");
        var refreshAcrossCommits = Refresh();
        handler.Count = 469;
        handler.DelayResponse = null;
        MarkArchiveCommitted();
        Check(handler.Calls == 5, "核对进行中的再次提交不发起并行重复请求");
        beforeSecondCommit.SetResult(true);
        await refreshAcrossCommits;
        Check(handler.Calls == 6 && TargetRow().SubItems[1].Text == "有图档（469）", "核对期间再次提交时重读最新状态，旧结果不会清除待核对标记");

        handler.RevokePreviousProject = true;
        MarkArchiveCommitted();
        await Refresh();
        Check(handler.Calls == 7 && Field(workspace, "root") == null && Get(selector, "SelectedProjectId") == null,
            "核对发现已有工作区项目撤销查看权限时清除旧选择和图档树");
        Check(ProjectRow(handler.PreviousProjectId).SubItems[1].Text == "无查看权限" && TargetRow().SubItems[1].Text == "有图档（469）",
            "保持已授权图档计数，撤销查看权限的项目显示无查看权限");
        ClosePicker();
        http.DefaultRequestHeaders.Authorization = null;
    }

    sealed class WorkspaceProjectStateHandler : HttpMessageHandler
    {
        private readonly Guid mainId = Guid.NewGuid();
        private readonly Guid[] children = Enumerable.Range(1, 30).Select(_ => Guid.NewGuid()).ToArray();
        private readonly JavaScriptSerializer serializer = new JavaScriptSerializer();
        internal Guid TargetId => children[26];
        internal Guid PreviousProjectId => children[25];
        internal int Count;
        internal int Calls;
        internal int ResponseBytes;
        internal bool Fail;
        internal bool RevokePreviousProject;
        internal Task DelayResponse;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.Method != HttpMethod.Get || request.RequestUri.AbsolutePath != "/api/projects")
                throw new InvalidOperationException("Unexpected workspace project request");
            Calls++;
            var countAtRequest = Count;
            var revokeAtRequest = RevokePreviousProject;
            if (DelayResponse != null) await DelayResponse.ConfigureAwait(false);
            if (Fail)
                return new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent("{\"message\":\"项目状态读取失败\"}") };

            object Project(Guid id, string code, Guid? parentProjectId, int? childSequence, int documentCount, bool canReadContent = true) => new
            {
                id, code, name = "测试项目", parentProjectId, childSequence, documentCount, canReadContent, canSubmitArchive = canReadContent
            };
            var projects = new List<object> { Project(mainId, "P700031", null, null, 0) };
            projects.AddRange(children.Select((id, index) => Project(id, "P700031-" + (index + 1), mainId, index + 1,
                id == TargetId ? countAtRequest : id == PreviousProjectId ? 4 : 0, id != PreviousProjectId || !revokeAtRequest)));
            var body = serializer.Serialize(projects);
            ResponseBytes = Encoding.UTF8.GetByteCount(body);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        }
    }

    sealed class ProjectStateHandler:HttpMessageHandler
    {
        readonly Guid id;internal int Count,Calls;internal bool Allowed=true,Fail;internal Action BeforeReply;
        internal ProjectStateHandler(Guid id){this.id=id;}
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken token)
        {
            if(request.Method!=HttpMethod.Get||request.RequestUri.AbsolutePath!="/api/projects")throw new Exception("Unexpected project request");
            Calls++;BeforeReply?.Invoke();return Task.FromResult(new HttpResponseMessage(Fail?HttpStatusCode.BadRequest:HttpStatusCode.OK){Content=new StringContent(Fail?"{\"message\":\"项目状态读取失败\"}":"[{\"id\":\""+id+"\",\"code\":\"P700016-11\",\"name\":\"8888\",\"documentCount\":"+Count+",\"canReadContent\":true,\"canSubmitArchive\":"+(Allowed?"true":"false")+"}]")});
        }
    }

    static void MirrorAuxiliaryReferenceScenario()
    {
        void Check(bool ok,string message){if(!ok)throw new Exception(message);Console.WriteLine("PASS: "+message);}
        var interop=Type("PdmAddin").GetField("application",Flags).FieldType.Assembly;
        const string parent=@"C:\fixture\PARENT.SLDASM",source=@"C:\fixture\SOURCE.SLDPRT";
        foreach(var mode in new[]{"mirror-plane","ordinary-overlap","assembly-source","not-mirror","known-context","assembly-aggregate","assembly-own","assembly-overlap"})
        {
            object ProxyFor(string name,Func<IMethodCallMessage,object> callback)=>new Proxy(interop.GetType("SolidWorks.Interop.sldworks."+name,true),callback).GetTransparentProxy();
            var mirror=ProxyFor("MirrorPartFeatureData",call=>call.MethodName=="get_PathName"?(mode=="assembly-source"?parent:source):throw new Exception("Unexpected mirror write/read: "+call.MethodName));
            var feature=ProxyFor("Feature",call=>call.MethodName=="get_Name"?(mode=="assembly-overlap"?"DerivedB":"MirrorA"):call.MethodName=="GetTypeName2"?(mode=="not-mirror"||mode.StartsWith("assembly-")&&mode!="assembly-source"?"Stock":"MirrorStock"):call.MethodName=="get_Is3DInterconnectFeature"?(object)false:call.MethodName=="GetDefinition"?mirror:throw new Exception(call.MethodName));
            var manager=ProxyFor("FeatureManager",call=>call.MethodName=="GetFeatures"?(mode=="assembly-aggregate"?new object[0]:new[]{feature}):call.MethodName=="GetFeatureCount"?(object)(mode=="assembly-aggregate"?0:1):throw new Exception(call.MethodName));
            var sketches=ProxyFor("SketchManager",call=>call.MethodName=="GetSketchBlockDefinitions"?new object[0]:throw new Exception(call.MethodName));
            var extension=ProxyFor("ModelDocExtension",call=>{
                if(call.MethodName!="ListExternalFileReferences2")throw new Exception("Unexpected model mutation");
                var overlap=mode=="ordinary-overlap"||mode=="assembly-overlap";
                return new ReturnMessage(null,new object[]{overlap?new[]{source,parent,parent}:new[]{source,parent},new string[overlap?3:2],overlap?new[]{"MirrorA","MirrorA","DerivedB"}:new[]{"MirrorA","MirrorA"},new string[overlap?3:2],overlap?new[]{3,3,3}:new[]{3,3},new string[overlap?3:2],overlap?new[]{"","",""}:new[]{"",mode=="known-context"?"PART<1>":""},new int[overlap?3:2],new string[overlap?3:2]},9,call.LogicalCallContext,call);
            });
            var model=new AssemblyProxy(interop.GetType("SolidWorks.Interop.sldworks.ModelDoc2",true),call=>call.MethodName=="GetType"?(object)(mode.StartsWith("assembly-")&&mode!="assembly-source"?2:1):call.MethodName=="get_Extension"?extension:call.MethodName=="get_FeatureManager"?manager:call.MethodName=="get_SketchManager"?sketches:call.MethodName=="GetEquationMgr"||call.MethodName=="GetDesignTable"?null:throw new Exception("Unexpected model write: "+call.MethodName)).GetTransparentProxy();
            var evidence=Type("NativeDesignDependencies").GetMethod("ReadCheckIn",Flags).Invoke(null,new[]{model});
            var unknown=((IEnumerable)Get(evidence,"UnverifiedSources")).Cast<string>().ToArray();
            var unverified=mode=="mirror-plane"||mode=="assembly-aggregate";
            Check(unknown.Contains(parent)==unverified,mode+"：辅助引用与明确文件来源分别处理");
            Check(((IEnumerable)Get(evidence,"Sources")).Cast<string>().Contains(parent)&&((IEnumerable)Get(evidence,"Sources")).Cast<string>().Contains(source),mode+"：保留全部原引用路径");
            var owner=New("CadTreeNode");var back=New("CadTreeNode");Set(owner,"FullPath",@"C:\fixture\MIRROR.SLDPRT");Set(back,"FullPath",parent);Set(back,"SourceReferencePath",parent);Set(back,"Kind",Enum.Parse(Type("CadDocumentKind"),"Assembly"));Set(back,"Role",Enum.Parse(Type("CadReferenceRole"),"ExternalFileDependency"));((IList)Get(owner,"Children")).Add(back);
            Type("PdmAddin").GetMethod("ClassifyReferenceLinks",Flags).Invoke(null,new[]{owner,evidence});
            Check((bool)Get(back,"ReferenceTypeVerified")!=unverified&&(bool)Get(back,"IsContextReference")==(mode=="known-context"),mode+"：不将缺少归属证据的镜向辅助引用误标为已确认循环");
            var root=New("CadTreeNode");Set(root,"FullPath",parent);Set(root,"FileName","PARENT.SLDASM");Set(root,"Kind",Enum.Parse(Type("CadDocumentKind"),"Assembly"));Set(owner,"FileName","MIRROR.SLDPRT");Set(owner,"Kind",Enum.Parse(Type("CadDocumentKind"),"Part"));Set(back,"FileName","PARENT.SLDASM");((IList)Get(root,"Children")).Add(owner);
            var items=(IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(Type("BatchOperationItem")));items.Add(New("BatchOperationItem",root,0));items.Add(New("BatchOperationItem",owner,1));
            var policy=Activator.CreateInstance(assembly.GetType("Upton.Pdm.Domain.ArchiveWarningPolicy",true));
            void Configure(bool strict){Set(policy,"BlockAll",strict);Type("ArchiveWarningGate").GetMethod("Configure",Flags).Invoke(null,new[]{policy});}
            var validate=Type("ArchiveReferenceCycles").GetMethod("Validate",Flags);Configure(false);
            if(unverified)
            {
                validate.Invoke(null,new object[]{items});Check((bool)Get(back,"ReferenceTypeUnverified")&&!(bool)Get(back,"IsContextReference"),"镜向辅助回边默认按待核对提示存档，不断链或冒充上下文");
                Configure(true);try{validate.Invoke(null,new object[]{items});throw new Exception("严格策略未生效");}catch(TargetInvocationException error){Check(error.InnerException.Message.Contains("管理员存档警告策略"),"镜向辅助回边服从管理员严格策略");}finally{Configure(false);}
            }
            else if(mode=="known-context") {validate.Invoke(null,new object[]{items});Check(true,"已确认上下文不构成普通文件循环");}
            else {try{validate.Invoke(null,new object[]{items});throw new Exception("真实循环未阻止");}catch(TargetInvocationException error){Check(error.InnerException.Message.Contains("已确认文件依赖存在循环"),mode+"：已确认普通循环仍被拦截");}}
        }
    }
}
