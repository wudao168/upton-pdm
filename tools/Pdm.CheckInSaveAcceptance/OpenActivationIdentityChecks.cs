using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.Remoting.Messaging;

internal static partial class Program
{
 private static async System.Threading.Tasks.Task ActivatedWorkingEditScenario(string output)
 {
  var identity = Type("PdmDocumentIdentityStore");
  var bindings = identity.GetField("bindingDirectory", Flags);
  var resolver = identity.GetField("workspaceRootResolver", Flags);
  var oldBindings = bindings.GetValue(null); var oldResolver = resolver.GetValue(null);
  try
  {
   foreach (var mode in new[] { "active", "revoked", "expired", "wrong-copy", "version-changed", "native-busy", "other-window", "disk-readonly" })
   {
    var working = System.IO.Path.GetFullPath(System.IO.Path.Combine(output, mode));
    var folder = System.IO.Directory.CreateDirectory(System.IO.Path.Combine(working, "View", "P700031-23")).FullName;
    bindings.SetValue(null, System.IO.Path.Combine(working, "bindings"));
    resolver.SetValue(null, new Func<string>(() => working));
    var plug = New("PdmAddin");
    var node = LinkedNode(folder, "拟检出装配.SLDASM", "Assembly");
    var path = (string)Get(node, "FullPath");
    var id = (Guid)Get(node, "DocumentId");
    var project = Guid.NewGuid(); var version = Guid.NewGuid(); var now = DateTime.UtcNow;
    var checkoutAt = new DateTime(now.Ticks - now.Ticks % TimeSpan.TicksPerSecond, DateTimeKind.Utc);
    var owner = (Guid)Field(plug,"checkoutSessionId"); var hash = WorkingReuseHash(path);
    void Bind(Guid requested) => identity.GetMethod("TryWriteControlledVersion", Flags).Invoke(null,
     new object[] {path,id,project,requested,"W1",hash,new System.IO.FileInfo(path).Length});
    Bind(version);
    var draft = New("LocalEditDraft");
    Set(draft,"DocumentId",id); Set(draft,"ProjectId",project); Set(draft,"SessionId",owner);
    Set(draft,"SourcePath",mode=="wrong-copy"?System.IO.Path.Combine(working,"拟检出装配.SLDASM"):path);
    Set(draft,"BaseVersionId",version); Set(draft,"BaseSha256",hash); Set(draft,"CheckedOutAt",checkoutAt);
    ((System.Collections.IDictionary)Field(plug,"localEdits")).Add(id,draft);
    if(mode=="disk-readonly")System.IO.File.SetAttributes(path,System.IO.FileAttributes.ReadOnly);
    var type = Type("PdmAddin").GetField("application",Flags).FieldType;
    var readOnly = true; var toggles = 0; var queries = 0; var stillActive = true;
    var model = new Proxy(type.Assembly.GetType("SolidWorks.Interop.sldworks.ModelDoc2",true), call =>
    {
     switch(call.MethodName)
     {
      case "GetPathName":return path;
      case "IsOpenedReadOnly":return readOnly;
      case "IsOpenedViewOnly":return false;
      case "SetReadOnlyState":toggles++;readOnly=(bool)call.Args[0];return true;
      default:throw new InvalidOperationException("Unexpected CAD mutation "+call.MethodName);
     }
    }).GetTransparentProxy();
    var application = new Proxy(type,call =>
    {
     if(call.MethodName=="get_ActiveDoc") return stillActive?model:null;
     if(call.MethodName=="GetRunningCommandInfo"){
      return new System.Runtime.Remoting.Messaging.ReturnMessage(null,new object[]{mode=="native-busy"?42:0,"",mode=="native-busy"},3,call.LogicalCallContext,call);
     }
     throw new InvalidOperationException("Unexpected CAD application call "+call.MethodName);
    }).GetTransparentProxy();
    var json = new System.Web.Script.Serialization.JavaScriptSerializer();
    using var handler = new ReferenceRecoveryHandler(request =>
    {
     queries++;
     if(request.Method.Method!="GET" || request.RequestUri.AbsolutePath!="/api/documents/"+id)
      throw new InvalidOperationException("Activation must not obtain a new checkout.");
     if(mode=="other-window")stillActive=false;
     if(mode=="version-changed")Bind(Guid.NewGuid());
     var card = new { id, projectId=project, checkedOutBy="tester", checkoutSessionId=mode=="revoked"?Guid.NewGuid():owner,
      checkedOutAt=checkoutAt, checkoutLeaseExpiresAt=DateTime.UtcNow.AddMinutes(mode=="expired"?-5:5) };
     return new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK)
     {Content=new System.Net.Http.StringContent(json.Serialize(card),System.Text.Encoding.UTF8,"application/json")};
    });
    using var connection = new System.Net.Http.HttpClient(handler){BaseAddress=new Uri("http://checkout-fixture.invalid/")};
    connection.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer","fixture");
    using var client = (IDisposable)New("PdmApiClient","http://checkout-fixture.invalid/");
    using var lifetime = new System.Threading.CancellationTokenSource();
    SetField(client,"httpClient",connection);
    SetField(plug,"apiClient",client); SetField(plug,"application",application);
    SetField(plug,"lifetime",lifetime); SetField(plug,"authenticatedUsername","tester");
    var restore = Type("PdmAddin").GetMethod("RestoreActivatedWorkingEditAsync",Flags);
    await (System.Threading.Tasks.Task)restore.Invoke(plug,new[]{model,path,draft});
    var authorized = mode=="active";
    if(readOnly==authorized || toggles!=(authorized?1:0) || queries!=(mode=="wrong-copy"||mode=="disk-readonly"?0:1)
     || WorkingReuseHash(path)!=hash)
     throw new InvalidOperationException("活动窗口授权核对结果不符 "+mode+"；原生只读="+readOnly+"；切换次数="+toggles+"；查询次数="+queries);
    Console.WriteLine("PASS: native edit window activation " + mode + ", authorization reads=" + queries);
   }
  }
  finally { bindings.SetValue(null,oldBindings); resolver.SetValue(null,oldResolver); }
 }

 static void OpenActivationIdentityScenario()
 {
  var failures=new List<string>();
  foreach(var mode in new[]{"load-already-active","load-manifest-configuration","load-returned-wrong","known-name-conflict","loaded-unique","active-unique","zero-error-wrong-return","zero-error-active-other","generic-error-bitmask","rebuild-warning","dirty-target","null-zero"})
  {
   try
   {
    var plugin=New("PdmAddin");var appType=Type("PdmAddin").GetField("application",Flags).FieldType;var interop=appType.Assembly;
    var targetPath=@"C:\qa\Snapshots\7000093.101.03-02.SLDPRT";var workingPath=@"C:\qa\Working\7000093.101.03-02.SLDPRT";var rootPath=@"C:\qa\Working\ROOT.SLDASM";
    var requestedConfiguration=string.Empty;
    if(mode=="load-manifest-configuration")
    {
     var manifest=New("ControlledOpenManifestDto");var fileType=Type("ControlledOpenFileDto");
     var files=(System.Collections.IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(fileType));
     var configuration=Type("PdmAddin").GetMethod("ControlledOpenModelConfiguration",Flags);
     foreach(var info in new[]{(Path.GetFileName(targetPath),"默认","默认"),("总装.SLDASM","加工","加工"),("工程图.SLDDRW","图纸",""),("旧件.SLDPRT",null,"")})
     {
      var id=Guid.NewGuid();var file=New("ControlledOpenFileDto");
      Set(file,"DocumentId",id);Set(file,"FileName",info.Item1);Set(file,"Configuration",info.Item2);files.Add(file);Set(manifest,"Files",files);
      if((string)configuration.Invoke(null,new[]{manifest,(object)id})!=info.Item3)throw new Exception("Wrong configuration passed from PLM manifest");
      if(info.Item1==Path.GetFileName(targetPath))requestedConfiguration=info.Item3;
     }
    }
    var targetReadOnly=mode!="dirty-target";var wrongReadOnly=false;var wrongPermissionWrites=0;var targetPermissionWrites=0;var opens=0;var activations=0;
    object Model(string path)=>new Proxy(interop.GetType("SolidWorks.Interop.sldworks.ModelDoc2",true),call=>{switch(call.MethodName)
    {
     case "GetPathName":return path;case "GetTitle":return Path.GetFileName(path);
     case "IsOpenedReadOnly":return path==targetPath?targetReadOnly:path==workingPath?wrongReadOnly:true;
     case "GetSaveFlag":return path==targetPath&&mode=="dirty-target";
     case "SetReadOnlyState":if(path==workingPath){wrongPermissionWrites++;wrongReadOnly=(bool)call.Args[0];}else if(path==targetPath){targetPermissionWrites++;targetReadOnly=(bool)call.Args[0];}else throw new Exception("Unrelated root permissions changed");return true;
     default:throw new Exception("Opening must not save/rebuild/rename model: "+call.MethodName);
    }}).GetTransparentProxy();
    var target=Model(targetPath);var wrong=Model(workingPath);var root=Model(rootPath);object active=mode=="active-unique"?target:root;
    var loaded=new List<object>{root};
    if(!mode.StartsWith("load-")&&mode!="null-zero")loaded.Add(target);
    if(mode=="load-already-active"||mode=="load-returned-wrong"||mode=="known-name-conflict")loaded.Add(wrong);
    var app=new Proxy(appType,call=>
    {
     if(call.MethodName=="get_ActiveDoc")return active;
     if(call.MethodName=="GetDocuments")return loaded.ToArray();
     if(call.MethodName=="OpenDoc6")
     {
      opens++;if((string)call.Args[0]!=targetPath)throw new Exception("Open request changed target path");
      if((string)call.Args[3]!=requestedConfiguration)throw new Exception("Native open was not given the PLM configuration");
      var args=(object[])call.Args.Clone();args[4]=0;args[5]=2;
      object returned=mode=="null-zero"?null:mode=="load-returned-wrong"?wrong:target;
      if(returned!=null){active=returned;if(!loaded.Exists(item=>ReferenceEquals(item,returned)))loaded.Add(returned);}
      return new ReturnMessage(returned,args,args.Length,call.LogicalCallContext,call);
     }
     if(call.MethodName=="ActivateDoc3")
     {
      activations++;if((bool)call.Args[1])throw new Exception("Activation must not rebuild by user preference");
      var args=(object[])call.Args.Clone();args[3]=mode=="generic-error-bitmask"?3:mode=="rebuild-warning"?2:0;
      object returned=mode=="load-already-active"||mode=="load-returned-wrong"||mode=="known-name-conflict"||mode=="zero-error-wrong-return"?wrong:target;
      active=mode=="zero-error-active-other"?root:returned;
      return new ReturnMessage(returned,args,args.Length,call.LogicalCallContext,call);
     }
     throw new Exception("Opening must not close or mutate another document: "+call.MethodName);
    }).GetTransparentProxy();SetField(plugin,"application",app);
    object result=null;Exception failure=null;
    try{result=Type("PdmAddin").GetMethod("OpenOrActivateDocumentOnSolidWorksThread",Flags).Invoke(plugin,new object[]{targetPath,1,requestedConfiguration,true});}
    catch(TargetInvocationException error){failure=error.InnerException;}
    var succeeds=mode=="load-already-active"||mode=="load-manifest-configuration"||mode=="loaded-unique"||mode=="active-unique"||mode=="rebuild-warning";
    if(mode=="dirty-target")
    {if(!(failure is InvalidOperationException)||targetPermissionWrites!=0||activations!=0)throw new Exception("Dirty target was modified or activated");}
    else if(failure!=null||succeeds&&!ReferenceEquals(result,target)||!succeeds&&result!=null)throw new Exception("Wrong open/activation result",failure);
    if(wrongPermissionWrites!=0||wrongReadOnly)throw new Exception("Wrong same-name working document was made read-only");
    if((mode=="load-already-active"||mode=="load-returned-wrong"||mode=="active-unique"||mode=="known-name-conflict")&&activations!=0)throw new Exception("Unsafe or redundant basename activation");
    if(mode=="known-name-conflict"&&!ReferenceEquals(active,root))throw new Exception("Conflicting window activation changed the current root");
    if((mode=="loaded-unique"||mode=="active-unique")&&opens!=0)throw new Exception("Existing target was unnecessarily reopened");
    if(!succeeds&&mode!="dirty-target")
    {
     var last=(string)Type("PluginDiagnosticLog").GetField("lastMessage",Flags).GetValue(null);
     if(last?.Contains("错误码：0")==true)throw new Exception("Zero status was displayed as the failure reason");
    }
    Console.WriteLine("PASS: exact document activation "+mode+"; no CAD save/rebuild/close/rename");
   }
   catch(Exception error){failures.Add(mode+": "+error.Message);Console.WriteLine("FAIL CASE: exact document activation "+mode+": "+error.Message);}
  }
  if(failures.Count>0)throw new Exception(string.Join("; ",failures));
 }
}
