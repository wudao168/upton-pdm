using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

internal static partial class Program
{
 static async Task ArchiveReferenceRecoveryScenario(string output, bool sharedSourcesOnly = false, bool rescanOnly = false)
 {
  Directory.CreateDirectory(output);
  var sharedSourceCases = new[] { "shared-local-source", "different-local-sources", "confirmed-local-sources" };
  var confirmedSaveCases = new[] { "saved-retry", "unrecorded-save", "wrong-before-hash", "wrong-save-project",
   "missing-current-save", "changed-copy-after-save" };
  var remainingCases = new[]{"original","library","identical","ambiguous","missing-batch","missing-source-node","missing-component","project","other-project","standard","unreadable-project","unsafe-package","changed-copy","nested","later-directory","rescan","removed","embedded","stored-import","cancel"};
  var cases = rescanOnly ? new[] { "rescan", "removed" }.Concat(confirmedSaveCases)
   : sharedSourcesOnly ? sharedSourceCases : sharedSourceCases.Concat(remainingCases).Concat(confirmedSaveCases);
  foreach(var mode in cases)
  {
   var folder=Path.Combine(Path.GetFullPath(output),mode);Directory.CreateDirectory(folder);
   Type("PdmDocumentIdentityStore").GetMethod("ConfigureBrowserReadScope",Flags).Invoke(null,new object[]{Path.Combine(folder,"workspace")});
   var source=Path.Combine(folder,"drawings");Directory.CreateDirectory(source);
   var library=Path.Combine(folder,"library");Directory.CreateDirectory(library);
   var nested=Path.Combine(library,"nested");Directory.CreateDirectory(nested);
   var owner=Path.Combine(source,mode=="stored-import"||mode=="missing-component"?"LHH.SLDASM":"BP1-直线滑轨HG30.SLDPRT");File.WriteAllText(owner,"original smart component; never changed");
   var confirmedScope = mode == "confirmed-local-sources";
   var confirmedSave = confirmedSaveCases.Contains(mode);
   var pairedSources = mode == "shared-local-source" || mode == "different-local-sources" || confirmedScope;
   var old=mode=="stored-import"?@"C:\Users\li.pw\AppData\Local\Temp\swx14872\IC~~\LHH.STEP.SLDASM"
    :Path.Combine(confirmedScope ? source : Path.Combine(folder, "old-profile"),pairedSources?"IMPORTED.STP":"BP1-滑块HG.SLDPRT");
   var needed=Path.Combine(nested,Path.GetFileName(old));var bytes=Encoding.UTF8.GetBytes("original associated component data");
   var secondOwner = Path.Combine(source, "SECOND-OWNER.SLDPRT");
   var secondSource = Path.Combine(folder, "another-profile", Path.GetFileName(old));
   if (pairedSources)
   {
    File.WriteAllText(secondOwner, "second native owner");
    Directory.CreateDirectory(Path.GetDirectoryName(old));
    Directory.CreateDirectory(Path.GetDirectoryName(secondSource));
    File.WriteAllBytes(old, bytes);
    File.WriteAllBytes(secondSource, mode == "shared-local-source" ? bytes : Encoding.UTF8.GetBytes("different auxiliary bytes"));
   }
   if(new[]{"library","identical","ambiguous","changed-copy","nested","later-directory","rescan","removed"}.Contains(mode))File.WriteAllBytes(needed,bytes);
   if(mode=="nested")File.WriteAllBytes(Path.Combine(nested,"SECOND.SLDPRT"),bytes);
   if(mode=="later-directory"){var later=Path.Combine(folder,"later","subfolder");Directory.CreateDirectory(later);File.WriteAllBytes(Path.Combine(later,"SECOND.SLDPRT"),bytes);}
   var virtualFile=Path.Combine(source,"INNER.SLDPRT");if(mode=="embedded")File.WriteAllBytes(virtualFile,bytes);
   if(mode=="original"||mode=="rescan"||mode=="removed"||confirmedSave){
    Directory.CreateDirectory(Path.GetDirectoryName(old));File.WriteAllBytes(old,bytes);
   }
   if(mode=="identical"||mode=="ambiguous"){
    var other=Path.Combine(library,"another");Directory.CreateDirectory(other);File.WriteAllBytes(Path.Combine(other,Path.GetFileName(old)),mode=="identical"?bytes:Encoding.UTF8.GetBytes("different source geometry"));
   }
   var project=Guid.NewGuid();var targetProject=mode=="other-project"?Guid.NewGuid():project;
   var docId=Guid.NewGuid();var version=Guid.NewGuid();var revision=Guid.NewGuid();var category=Guid.NewGuid();
   string Hash(byte[] value){using(var sha=SHA256.Create())return BitConverter.ToString(sha.ComputeHash(value)).Replace("-","");}
   var json=new JavaScriptSerializer();var requests=new List<string>();var fileGets=0;
   using(var handler=new ReferenceRecoveryHandler(request=>{
    var path=request.RequestUri.AbsolutePath;requests.Add(request.Method+" "+path);
    HttpResponseMessage Reply(object value)=>new HttpResponseMessage(HttpStatusCode.OK){Content=new StringContent(json.Serialize(value),Encoding.UTF8,"application/json")};
    if(path=="/api/projects")return Reply(new[]{new{id=targetProject,code="P-TEST",canReadContent=mode!="unreadable-project",documentCount=1}});
    if(path=="/api/projects/"+targetProject+"/documents")return Reply(mode=="project"||mode=="other-project"||mode=="unsafe-package"?new[]{new{id=docId,projectId=targetProject,fileName=Path.GetFileName(old),kind=1,storedVersionCount=1}}:new object[0]);
    if(path=="/api/standard-structures"){
     if(mode!="standard")return new HttpResponseMessage(HttpStatusCode.Forbidden);
     var fileList=new[]{new{key="native",fileName=Path.GetFileName(old),length=bytes.Length,sha256=Hash(bytes)},new{key="preview",fileName="preview.step",length=7,sha256=Hash(Encoding.UTF8.GetBytes("preview"))}};
     var revisionData=new{id=revision,version=1,root=new{fileKey="native",previewFileKey="preview",children=new object[0]},files=fileList};
     var structureData=new{id=Guid.NewGuid(),categoryId=category,isActive=true,revisions=new[]{revisionData}};
     return Reply(new{catalog=new{categories=new[]{new{id=category,isActive=true}},structures=new[]{structureData}}});
    }
    if(path=="/api/documents/"+docId+"/versions")return Reply(new[]{new{id=version,documentId=docId,sha256=Hash(bytes),revision=new{display="W1"},propertySnapshot=new{}}});
    if(path=="/api/documents/"+docId+"/open-manifest")return Reply(new{id=Guid.NewGuid(),projectId=targetProject,projectCode="P-TEST",rootDocumentId=docId,rootVersionId=version,rootRelativePath=Path.GetFileName(old),files=new[]{new{documentId=docId,versionId=version,fileName=mode=="unsafe-package"?"..\\outside.SLDPRT":Path.GetFileName(old),relativePath=Path.GetFileName(old),fileLength=bytes.Length,sha256=Hash(bytes),revision="W1",isRoot=true}}});
    if(path=="/api/documents/"+docId+"/versions/"+version+"/file"||path=="/api/standard-structures/revisions/"+revision+"/files/native"){
     fileGets++;return new HttpResponseMessage(HttpStatusCode.OK){Content=new ByteArrayContent(bytes)};
    }
    throw new Exception("引用查找不得登记、检出或上传；未模拟请求："+request.Method+" "+path);
   }))
   {
    var client=New("PdmApiClient","http://fixture.invalid/");
    ((HttpClient)Field(client,"httpClient")).Dispose();((HttpClient)Field(client,"controlledOpenHttpClient")).Dispose();
    SetField(client,"httpClient",new HttpClient(handler,false){BaseAddress=new Uri("http://fixture.invalid/")});
    SetField(client,"controlledOpenHttpClient",new HttpClient(handler,false){BaseAddress=new Uri("http://fixture.invalid/")});
    var plugin=New("PdmAddin");SetField(plugin,"apiClient",client);
    SetField(plugin,"controlledWorkspace",New("ControlledWorkspaceManager",client,Path.Combine(folder,"workspace")));
    var appType=Type("PdmAddin").GetField("application",Flags).FieldType;var directory=source;var referenceRemoved=false;var changeDuringRescan=false;
    var ownerDependencyReads = 0;
    var app=new Proxy(appType,call=>{
     switch(call.MethodName){
      case "GetDocuments":return new object[0];case "GetOpenDocumentByName":return null;
      case "GetCurrentWorkingDirectory":return directory;case "SetCurrentWorkingDirectory":directory=(string)call.Args[0];return true;
      case "GetSearchFolders":case "GetUserPreferenceStringListValue":return library;
      case "GetDocumentDependencies2":
       if ((string)call.Args[0] == owner && !(bool)call.Args[2]) ownerDependencyReads++;
       if(referenceRemoved)return new string[0];
       if(pairedSources && (string)call.Args[0] == secondOwner) return new[] { "imported source", secondSource };
       if((string)call.Args[0]!=owner)return (mode=="nested"||mode=="later-directory")&&Path.GetFileName((string)call.Args[0])==Path.GetFileName(old)
        ?new[]{"nested source",Path.Combine(folder,mode=="later-directory"?"later":"absent","SECOND.SLDPRT")}:new string[0];
       if(changeDuringRescan)File.AppendAllText(owner," concurrent save");
       if((bool)call.Args[2])directory=source;
       if(mode=="embedded")return new[]{"embedded",virtualFile};
       return mode=="missing-batch"?new[]{"slider",old,"another",Path.Combine(folder,"absent","SECOND.SLDPRT")}:new[]{"slider",old};
      default:throw new Exception("引用补齐不得打开、保存、断链或关闭真实CAD："+call.MethodName);
     }
    }).GetTransparentProxy();SetField(plugin,"application",app);
    var node=New("CadTreeNode");Set(node,"FullPath",owner);Set(node,"FileName",Path.GetFileName(owner));Set(node,"Kind",Enum.Parse(Type("CadDocumentKind"),"Part"));SetField(plugin,"currentTree",node);
    if(mode=="embedded"){
     var inner=New("CadTreeNode");Set(inner,"FullPath",virtualFile);Set(inner,"FileName",Path.GetFileName(virtualFile));Set(inner,"Status",Enum.Parse(Type("CadReferenceStatus"),"Virtual"));((IList)Get(node,"Children")).Add(inner);
    }
    if(mode=="stored-import"){
     Set(node,"Kind",Enum.Parse(Type("CadDocumentKind"),"Assembly"));
     var inner=New("CadTreeNode");Set(inner,"FullPath",Path.Combine(Path.GetTempPath(),"swx99999","IC~~","LHH.STEP.SLDASM"));
     Set(inner,"ImportedStorageOwnerPath",owner);((IList)Get(node,"Children")).Add(inner);
    }
    if(mode=="missing-component"){
     Set(node,"Kind",Enum.Parse(Type("CadDocumentKind"),"Assembly"));var child=New("CadTreeNode");
     Set(child,"FullPath",old);Set(child,"FileName",Path.GetFileName(old));Set(child,"Kind",Enum.Parse(Type("CadDocumentKind"),"Part"));
     Set(child,"Status",Enum.Parse(Type("CadReferenceStatus"),"Missing"));((IList)Get(node,"Children")).Add(child);
    }
    if(mode=="missing-source-node"){
     var child=New("CadTreeNode");Set(child,"FullPath",old);Set(child,"FileName",Path.GetFileName(old));
     Set(child,"Role",Enum.Parse(Type("CadReferenceRole"),"ExternalFileDependency"));((IList)Get(node,"Children")).Add(child);
    }
    var item=New("BatchOperationItem",node,0);
    var selection=Array.CreateInstance(Type("BatchOperationItem"), pairedSources ? 2 : 1);
    selection.SetValue(item,0);
    object secondNode = null;
    if (pairedSources)
    {
     secondNode = LinkedNode(source, Path.GetFileName(secondOwner), "Part");
     selection.SetValue(New("BatchOperationItem", secondNode, 1), 1);
    }
    if (confirmedScope)
    {
     var confirmed = new HashSet<string>(new[] { owner, secondOwner }, StringComparer.OrdinalIgnoreCase);
     Set(node, "ConfirmedArchivePaths", confirmed);
     Set(secondNode, "ConfirmedArchivePaths", confirmed);
    }
    var method=Type("PdmAddin").GetMethod("RecoverPdmReferencesAsync",Flags);
    using(var cancel=new CancellationTokenSource()){
     if(mode=="cancel")cancel.Cancel();
     Exception failure=null;Task task=null;object result=null;
     try{task=(Task)method.Invoke(plugin,new object[]{selection,project,cancel.Token});await task;result=task.GetType().GetProperty("Result").GetValue(task);}
     catch(Exception error){failure=error is TargetInvocationException invocation?invocation.InnerException:error;}
     void Check(bool condition,string text){if(!condition)throw new Exception(mode+"："+text+(failure==null?"":"；"+failure));Console.WriteLine("PASS: "+mode+"："+text);}
     if (confirmedScope)
     {
      Check(failure == null, "两个已确认原生图档可以继续准备存档");
      var actualPaths = ((IEnumerable)result).Cast<object>().Select(entry => (string)Get(Get(entry, "Node"), "FullPath")).ToArray();
      var staged = actualPaths.Where(path => !path.Equals(owner, StringComparison.OrdinalIgnoreCase)
          && !path.Equals(secondOwner, StringComparison.OrdinalIgnoreCase)).ToArray();
      Check(staged.Length == 1 && File.ReadAllBytes(staged[0]).SequenceEqual(bytes),
          "只暂存确认目录内精确引用的 STEP，同名异内容的套件外文件不进入清单");
      var workspace = Path.Combine(folder, "workspace");
      Check(Directory.GetFiles(workspace, "IMPORTED.STP", SearchOption.AllDirectories).Length == 1,
          "辅助来源范围外的文件不被复制到受控工作区");
      var warnings = (IList)Get(secondNode, "ReferenceWarnings");
      Check(warnings.Cast<string>().Count(warning => warning.Contains(secondSource)
          && warning.Contains("辅助引用位于已确认的源目录之外，未上传其内容")) == 1,
          "所属图档保留一条含范围外原生保存路径的版本诊断");
      Check(((IList)Get(secondNode, "Children")).Count == 0 && fileGets == 0,
          "只提醒，不创建外部资源链接或向 PLM 取回同名候选");
      Type("PdmAddin").GetMethod("ValidatePdmNativeDependencyPaths", Flags).Invoke(plugin, new[] { result, (object)CancellationToken.None });
      var completed = (Task)Type("PdmAddin").GetMethod("CompletePdmCheckInDependenciesAsync", Flags)
          .Invoke(plugin, new[] { result, (object)project, CancellationToken.None });
      await completed;
      var finalItems = (IEnumerable)completed.GetType().GetProperty("Result").GetValue(completed);
      Check(finalItems.Cast<object>().Count() == 3 && ((IList)Get(secondNode, "Children")).Count == 0
          && warnings.Cast<string>().Count(warning => warning.Contains(secondSource)) == 1,
          "提交前两次引用检查继续保留诊断，不把包外同名文件重新加入");
      Check(File.ReadAllText(secondSource) == "different auxiliary bytes"
          && File.ReadAllBytes(old).SequenceEqual(bytes), "两份实际源文件内容均保持原样");
     }
     else if (pairedSources)
     {
      Check(failure == null, "分别读取两个原生图档保存的导入引用");
      var resolve = Type("PdmAddin").GetMethod("TryGetRecoveredArchiveReference", Flags);
      object[] firstLookup = { owner, old, null };
      object[] secondLookup = { secondOwner, secondSource, null };
      Check((bool)resolve.Invoke(plugin, firstLookup) && (bool)resolve.Invoke(plugin, secondLookup), "两条原引用分别保留所属图档与保存路径");
      var same = mode == "shared-local-source";
      Check(Equals(firstLookup[2], secondLookup[2]) == same, "同名同字节只暂存一次，同名不同字节继续独立");
      Check(((IEnumerable)result).Cast<object>().Count() == (same ? 3 : 4), "待提交清单包含正确数量的辅助文件");
      if (same)
       Type("PdmAddin").GetMethod("ValidateBatchFileNames", Flags).Invoke(null, new[] { result });
     }
     else if(mode=="ambiguous"||mode=="missing-component"){
      Check(failure is InvalidOperationException,"未找到或多候选时在上传前停止");
      if(mode=="ambiguous")Check(failure.Message.Contains("不同内容"),"不从不同内容的同名文件中任选");
      if(mode=="missing-component")Check(((IList)Get(node,"ReferenceWarnings")).Count==0,"实际装配子件缺失不能伪装为旧来源提示");
      Check(fileGets==0,"未确定唯一候选前不下载或登记图档");
     }else if(mode=="unreadable-project"){
      Check(failure==null&&((IList)Get(node,"ReferenceWarnings")).Count==1,"其他无权读取项目不能取得来源时保留提示，不阻止原文存档");
      Check(!requests.Any(path=>path.Contains("/documents"))&&fileGets==0,"不越权搜索、下载或暴露其他项目图档");
     }else if(mode=="missing-source-node"){
      Check(failure==null&&((IList)Get(node,"ReferenceWarnings")).Count==1,"未入库的缺失来源节点转为版本提示");
      Check(((IList)Get(node,"Children")).Count==0&&((IEnumerable)result).Cast<object>().Count()==1,"不存在的来源节点不再作为独立图档阻断后续存档");
     }else if(mode=="missing-batch"){
      Check(failure==null&&((IEnumerable)result).Cast<object>().Count()==1,"旧设计来源缺失仍允许原生图档存档，不制造源文件");
      Check(((IList)Get(node,"ReferenceWarnings")).Count==2,"全部缺失路径形成版本引用提示");
      Type("PdmAddin").GetMethod("ValidatePdmNativeDependencyPaths",Flags).Invoke(plugin,new object[]{selection,CancellationToken.None});
      Check(((IList)Get(node,"ReferenceWarnings")).Count==2,"提前检查接受引用提示，重复检查不重复记录");
      var completed=(Task)Type("PdmAddin").GetMethod("CompletePdmCheckInDependenciesAsync",Flags).Invoke(plugin,new object[]{selection,project,CancellationToken.None});await completed;
      Check(((IList)Get(node,"ReferenceWarnings")).Count==2&&((IList)Get(node,"Children")).Count==0,"最终提交检查仍放行，提示不变成BOM或新图档");
      Set(node,"DocumentId",docId);Set(node,"Revision","W1");
      var snapshot=Type("PdmApiClient").GetMethod("CaptureArchiveSnapshot",Flags).Invoke(null,new object[]{node,new[]{owner}});
      var data=(IDictionary)TreeCall(snapshot,"CreateRoot");
      Check(((IEnumerable)data["referenceWarnings"]).Cast<object>().Count()==2,"固定上传快照携带全部引用提示，交给服务器永久保存");
      Check(fileGets==0&&!requests.Any(value=>value.Contains("register")),"缺失提示不伪造下载、登记或升版");
     }else if(mode=="unsafe-package"){
      Check(failure is InvalidDataException,"拒绝引用包中的越界文件名");
      Check(fileGets==0&&!File.Exists(Path.Combine(folder,"outside.SLDPRT")),"越界包不下载、不写入范围外文件");
     }else if(mode=="cancel")Check(failure is OperationCanceledException,"取消后不继续查找或收集");
     else if(mode=="embedded"||mode=="stored-import"){
      Check(failure==null&&((IEnumerable)result).Cast<object>().Count()==1,"嵌入组件不独立登记、不变成新增图档");
      if(mode=="embedded")Check(File.ReadAllBytes(virtualFile).SequenceEqual(bytes),"嵌入内容保持原样随父文件保存");
      else Check(!requests.Any(value=>value=="GET /api/projects"),"已确认嵌入的旧用户IC缓存不再搜索外部源文件");
     }else{
      Check(failure==null,"引用自动补齐完成");
      var link=((IList)Get(node,"Children")).Cast<object>().Single();var path=(string)Get(link,"FullPath");
      Check(Path.GetFileName(path)==Path.GetFileName(old)&&File.ReadAllBytes(path).SequenceEqual(bytes),"原名原文一致，复制到受控工作副本");
      Check(!requests.Any(value=>value.Contains("checkout")||value.Contains("archive-batches")||value.Contains("register")),"查找阶段不检出、不升版、不上传");
      if(mode=="project")Check((Guid?)Get(link,"DocumentId")==docId&&((IEnumerable)result).Cast<object>().Count()==1,"同项目原图档固定版本复用，不误新增");
      else Check(!((Guid?)Get(link,"DocumentId")).HasValue&&((IEnumerable)result).Cast<object>().Count()==(mode=="nested"||mode=="later-directory"?3:2),"外部原件及其递归依赖加入本项目待存档清单");
      if(mode=="standard")Check(fileGets==1,"只下载标准结构原文，忽略预览文件");
      if(mode=="project")Check((File.GetAttributes(path)&FileAttributes.ReadOnly)!=0,"复用原图档的参考副本保持只读，不隐式获取编辑权限");
      if(mode=="changed-copy"){
       File.WriteAllText(path,"changed recovered document bytes, verification must stop");
       try{Type("PdmAddin").GetMethod("TryGetRecoveredArchiveReference",Flags).Invoke(plugin,new object[]{owner,old,null});throw new Exception("未拦截补齐副本变化");}
       catch(TargetInvocationException error)when(error.InnerException is InvalidOperationException){Console.WriteLine("PASS: changed-copy：补齐副本被修改后重新核对，不静默使用");}
      }
      // Match the real order: recovery, a confirmed source save, then the
      // check-in dependency pass. No scope rescan refreshes the older proof.
      if (confirmedSave || mode == "removed")
      {
       var beforeSave = Hash(File.ReadAllBytes(owner));
       File.WriteAllText(owner, "legitimate normal owner save");
       var afterSave = Hash(File.ReadAllBytes(owner));
       var recordSave = Type("PdmAddin").GetMethod("RecordRecoveredArchiveOwnerSave", Flags);
       var records = (IDictionary)Field(plugin, "recoveredArchiveReferences");
       var record = records[owner + "|" + old];
       SetField(record, "IsContext", true);
       var savedHashes = (IDictionary)Field(plugin, "savedArchiveSourceHashes");
       if (mode != "unrecorded-save")
        recordSave?.Invoke(plugin, new object[] { owner, mode == "wrong-save-project" ? Guid.NewGuid() : project,
         mode == "wrong-before-hash" ? Hash(bytes) : beforeSave, afterSave });
       if (mode != "missing-current-save") savedHashes[owner] = afterSave;
       if (mode == "changed-copy-after-save") File.WriteAllText(path, "recovered target changed after recording the save");

       if (confirmedSave)
       {
        var originalReads = ownerDependencyReads;
        var complete = Type("PdmAddin").GetMethod("CompletePdmCheckInDependenciesAsync", Flags);
        var retry = (Task)complete.Invoke(plugin, new[] { result, (object)project, CancellationToken.None });
        Exception retryFailure = null;
        try { await retry; }
        catch (InvalidOperationException error) { retryFailure = error; }
        Check(ownerDependencyReads > originalReads, "重新读取所属图档本轮的原生保存引用");
        if (mode == "saved-retry")
        {
         Check(retryFailure == null, "本次确认保存后的精确原引用通过检入核对");
         var lookup = new object[] { owner, old, null };
         var resolve = Type("PdmAddin").GetMethod("TryGetRecoveredArchiveReference", Flags);
         Check((bool)resolve.Invoke(plugin, lookup) && Equals(lookup[2], path)
          && File.ReadAllBytes(path).SequenceEqual(bytes), "继续使用原补齐路径和已核对内容");
         Check(Equals(Field(record, "OwnerHash"), afterSave) && Field(record, "SavedOwnerHash") == null
          && Equals(Field(record, "IsContext"), false), "更新所属图档指纹并清除旧上下文证据和一次性保存凭证");
        }
        else
        {
         Check(retryFailure != null && retryFailure.Message.Contains("自动补齐后图档或引用文件发生变化"),
          "凭证或补齐文件校验失败，阻止复用");
         Check(Equals(Field(record, "OwnerHash"), beforeSave) && Equals(Field(record, "IsContext"), true),
          "拒绝时保留原证据，不登记新内容");
        }
       }
      }
      if(mode=="rescan"||mode=="removed"){
       if (mode == "rescan") File.WriteAllText(owner,"legitimate normal owner save");
       referenceRemoved=mode=="removed";
       var fresh=New("CadTreeNode");Set(fresh,"FullPath",owner);Set(fresh,"FileName",Path.GetFileName(owner));Set(fresh,"Kind",Enum.Parse(Type("CadDocumentKind"),"Part"));
       var scopeRoot=fresh;
       var inspectionRoots=Array.CreateInstance(Type("CadTreeNode"),0);
       if(!referenceRemoved){
        scopeRoot=LinkedNode(output,"RESCAN-ROOT.SLDASM","Assembly");
        var omitted=LinkedNode(output,"NOT-SELECTED-PARENT.SLDASM","Assembly");
        Set(omitted,"IsOutsideNativeFileScope",true);
        ((IList)Get(scopeRoot,"Children")).Add(omitted);
        ((IList)Get(omitted,"Children")).Add(fresh);
        inspectionRoots=Array.CreateInstance(Type("CadTreeNode"),1);
        inspectionRoots.SetValue(fresh,0);
       }
       var restored=(IEnumerable)Type("PdmAddin").GetMethod("RestoreRecoveredArchiveReferences",Flags)
        .Invoke(plugin,new[]{scopeRoot,result,(object)inspectionRoots});
       Check(restored.Cast<object>().Count()==(referenceRemoved?1:2),"正常保存后复核范围，不误报补齐文件消失");
       Check(((IList)Get(fresh,"Children")).Count==(referenceRemoved?0:1),referenceRemoved?"删除关联后不继续收集旧依赖":"保留关联时恢复已校验的补齐依赖");
       if (referenceRemoved)
       {
        var complete = Type("PdmAddin").GetMethod("CompletePdmCheckInDependenciesAsync", Flags);
        var retry = (Task)complete.Invoke(plugin, new[] { (object)restored, project, CancellationToken.None });
        await retry;
        var final = (IEnumerable)retry.GetType().GetProperty("Result").GetValue(retry);
        Check(final.Cast<object>().Count() == 1 && ((IList)Get(fresh, "Children")).Count == 0,
         "检入重试不使用保存凭证恢复已经删除的引用");
       }
       if(!referenceRemoved){
        var getReference=Type("PdmAddin").GetMethod("TryGetRecoveredArchiveReference",Flags);
        Check((bool)getReference.Invoke(plugin,new object[]{owner,old,null}),"正常保存后更新基准，保留补齐目标校验");
        changeDuringRescan=true;
        try{Type("PdmAddin").GetMethod("RestoreRecoveredArchiveReferences",Flags).Invoke(plugin,new[]{scopeRoot,result,(object)inspectionRoots});throw new Exception("重扫期间的写入未被拦截");}
        catch(TargetInvocationException error)when(error.InnerException is InvalidOperationException){Check(true,"重扫期间主图档再次写入时停止，避免采信过期的引用列表");}
        Check(File.ReadAllText(owner).EndsWith(" concurrent save",StringComparison.Ordinal),"拦截后保留并发保存的新内容");
        File.WriteAllText(owner,"legitimate normal owner save");
       }
      }
     }
     Check(File.ReadAllText(owner)==(mode=="rescan"||mode=="removed"||confirmedSave?"legitimate normal owner save":"original smart component; never changed")&&directory==source,"原图档和SolidWorks工作目录均保留");
     Check(requests.Count(value=>value=="GET /api/projects")<=1,"同批引用只读取一次PLM目录");
    }
    ((IDisposable)client).Dispose();
   }
  }
 }
 sealed class ReferenceRecoveryHandler:HttpMessageHandler
 {
  readonly Func<HttpRequestMessage,HttpResponseMessage> respond;
  internal ReferenceRecoveryHandler(Func<HttpRequestMessage,HttpResponseMessage> respond){this.respond=respond;}
  protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken token){token.ThrowIfCancellationRequested();return Task.FromResult(respond(request));}
 }
}
