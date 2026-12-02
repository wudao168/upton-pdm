using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

internal static partial class Program
{
 static void CheckLargeDesignReviewOpenAndRollback(string prepared,string other,Action<bool,string> check)
 {
  var plugin=New("PdmAddin");
  var appType=Type("PdmAddin").GetField("application",Flags).FieldType;
  var modelType=appType.Assembly.GetType("SolidWorks.Interop.sldworks.ModelDoc2",true);
  var reviewPath=Path.Combine(prepared,"REVIEW.SLDASM");
  var regularPath=Path.Combine(prepared,"NORMAL.SLDASM");
  var outsidePath=Path.Combine(other,"UNRELATED.SLDASM");
  var docs=new Dictionary<string,object>(StringComparer.OrdinalIgnoreCase);
  object ModelWindow(string path,bool review) => new AssemblyProxy(modelType,call=>
  {
   switch(call.MethodName)
   {
    case "GetPathName":return path;
    case "GetTitle":return Path.GetFileName(path);
    case "GetType":return 2;
    case "GetSaveFlag":return false;
    default:throw new InvalidOperationException(call.MethodName);
   }
  },review).GetTransparentProxy();
  docs.Add(reviewPath,ModelWindow(reviewPath,true));
  docs.Add(regularPath,ModelWindow(regularPath,false));
  docs.Add(outsidePath,ModelWindow(outsidePath,false));
  var app=new Proxy(appType,call=>
  {
   if(call.MethodName=="GetDocuments")return docs.Values.ToArray();
   if(call.MethodName=="CloseDoc")
   {
    var path=docs.Keys.Single(key=>Path.GetFileName(key)==(string)call.Args[0]);
    docs.Remove(path);
    return null;
   }
   throw new InvalidOperationException(call.MethodName);
  }).GetTransparentProxy();
  SetField(plugin,"application",app);
  var reviewManifest=New("ControlledOpenManifestDto");
  var reviewFile=New("ControlledOpenFileDto");Set(reviewFile,"FileName",Path.GetFileName(reviewPath));Set(reviewFile,"RelativePath",Path.GetFileName(reviewPath));
  var reviewFiles=(IList)Activator.CreateInstance(Property(reviewManifest,"Files").PropertyType);reviewFiles.Add(reviewFile);
  Set(reviewManifest,"RootRelativePath",Path.GetFileName(reviewPath));Set(reviewManifest,"Files",reviewFiles);
  TreeCall(plugin,"ValidateControlledLoadedSources",docs[reviewPath],reviewPath,reviewManifest,app,null,true);
  check(((IList)Get(reviewManifest,"Warnings")).Cast<string>().Any(warning=>warning.Contains("大型设计审阅")&&warning.Contains(reviewPath)),"审阅装配取得来源验证并记录部分结构提醒");
  check(!(bool)TreeCall(plugin,"IsAssemblyInLargeDesignReview",docs[regularPath])&&docs.Count==3,"普通装配保持正常，预检期间无窗口被关闭");
  var windowType=Type("PdmAddin").GetNestedType("PlmOpenWindow",Flags);
  TreeCall(plugin,"RestorePlmOpenWindows",Array.CreateInstance(windowType,0),reviewPath);
  check(docs.ContainsKey(reviewPath),"并发打开的审阅窗口在获取失败恢复后保留");
  check(!docs.ContainsKey(regularPath) && docs.ContainsKey(outsidePath),"同一次失败中只关闭工作区内正常新增的干净窗口，保留其他目录窗口");
 }

 static void CheckCachedDependencyRollback(string prepared,string original,Action<bool,string> check)
 {
  var plugin=New("PdmAddin");
  var appType=Type("PdmAddin").GetField("application",Flags).FieldType;
  var interop=appType.Assembly;
  var modelType=interop.GetType("SolidWorks.Interop.sldworks.ModelDoc2",true);
  var visiblePath=Path.Combine(original,"PRIOR-VISIBLE.SLDASM");
  var hiddenPath=Path.Combine(prepared,"PRIOR-HIDDEN.SLDPRT");
  var introducedPath=Path.Combine(prepared,"NEW-OPEN.SLDPRT");
  var fixturePaths=new[]{visiblePath,hiddenPath,introducedPath};
  foreach(var path in fixturePaths)File.WriteAllText(path,Path.GetFileName(path));
  const string visibleConfiguration="Alternate";
  var configuration=new Proxy(interop.GetType("SolidWorks.Interop.sldworks.Configuration",true),call=>
   call.MethodName=="get_Name"?visibleConfiguration:throw new InvalidOperationException(call.MethodName)).GetTransparentProxy();
  var manager=new Proxy(interop.GetType("SolidWorks.Interop.sldworks.ConfigurationManager",true),call=>
   call.MethodName=="get_ActiveConfiguration"?configuration:throw new InvalidOperationException(call.MethodName)).GetTransparentProxy();

  object Window(string path,bool visible,bool dirty,int kind)=>new AssemblyProxy(modelType,call=>
  {
   switch(call.MethodName)
   {
    case "GetPathName":return path;
    case "GetTitle":return Path.GetFileName(path);
    case "GetType":return kind;
    case "get_Visible":return visible;
    case "GetSaveFlag":return dirty;
    case "IsOpenedReadOnly" when visible:return true;
    case "get_ConfigurationManager" when visible:return manager;
    default:throw new InvalidOperationException("回滚不应操作原有隐藏依赖："+call.MethodName);
   }
  }).GetTransparentProxy();

  var visibleWindow=Window(visiblePath,true,false,2);
  var hiddenWindow=Window(hiddenPath,false,true,1);
  var introducedWindow=Window(introducedPath,true,false,1);
  var docs=new Dictionary<string,object>(StringComparer.OrdinalIgnoreCase){{visiblePath,visibleWindow},{hiddenPath,hiddenWindow}};
  object active=visibleWindow;
  var closed=new List<string>();
  var opened=new List<string>();
  var app=new Proxy(appType,call=>
  {
   switch(call.MethodName)
   {
    case "get_ActiveDoc":return active;
    case "GetDocuments":return docs.Values.ToArray();
    case "CloseDoc":
     var closedPath=docs.Keys.Single(path=>Path.GetFileName(path)==(string)call.Args[0]);
     if(closedPath!=introducedPath)throw new InvalidOperationException("回滚试图关闭原有图档："+closedPath);
     closed.Add(closedPath);
     if(ReferenceEquals(active,docs[closedPath]))active=null;
     docs.Remove(closedPath);
     return null;
    case "OpenDoc6":
     var openedPath=(string)call.Args[0];
     if(openedPath!=visiblePath||(int)call.Args[1]!=2||((int)call.Args[2]&2)==0||(string)call.Args[3]!=visibleConfiguration)
      throw new InvalidOperationException("回滚未按原路径、只读状态和配置恢复可见装配："+openedPath);
     opened.Add(openedPath);
     docs.Add(openedPath,visibleWindow);
     active=visibleWindow;
     return visibleWindow;
    default:throw new InvalidOperationException("回滚出现额外原生操作："+call.MethodName);
   }
  }).GetTransparentProxy();
  SetField(plugin,"application",app);

  var visibleOnly=(Array)TreeCall(plugin,"CapturePlmOpenWindows",false);
  check(visibleOnly.Length==1&&(string)Field(visibleOnly.GetValue(0),"Path")==visiblePath,"普通窗口快照仍只记录可见或活动图档");
  var previous=(Array)TreeCall(plugin,"CapturePlmOpenWindows",true);
  var hidden=previous.Cast<object>().SingleOrDefault(window=>(string)Field(window,"Path")==hiddenPath);
  check(previous.Length==2&&hidden!=null&&(bool)Field(hidden,"IsLoadedDependency"),"获取前按路径记录已加载的隐藏依赖，避免混入新窗口清理");

  docs.Remove(visiblePath);
  docs.Add(introducedPath,introducedWindow);
  active=introducedWindow;
  TreeCall(plugin,"RestorePlmOpenWindows",previous,introducedPath);
  var getSaveFlag=interop.GetType("SolidWorks.Interop.sldworks.IModelDoc2",true).GetMethod("GetSaveFlag");
  check(ReferenceEquals(docs[hiddenPath],hiddenWindow)&&(bool)getSaveFlag.Invoke(hiddenWindow,null)
   &&closed.SequenceEqual(new[]{introducedPath})&&opened.SequenceEqual(new[]{visiblePath})&&ReferenceEquals(active,visibleWindow),
   "获取失败后保留原隐藏依赖及待保存状态，清理新增干净图档并恢复原可见窗口");
  docs.Remove(hiddenPath);
  TreeCall(plugin,"RestorePlmOpenWindows",previous,introducedPath);
  check(!docs.ContainsKey(hiddenPath)&&opened.Count==1&&closed.Count==1
   &&fixturePaths.All(path=>File.ReadAllText(path)==Path.GetFileName(path)),
   "隐藏依赖已由原生会话卸载时不重开独立窗口，原有及新工作文件均保留");
 }

 static void CheckControlledImportAliases(string prepared,string original,Type identity,Action<bool,string> check)
 {
  var appType=Type("PdmAddin").GetField("application",Flags).FieldType;
  var interop=appType.Assembly;
  var modelType=interop.GetType("SolidWorks.Interop.sldworks.ModelDoc2",true);
  var componentType=interop.GetType("SolidWorks.Interop.sldworks.Component2",true);
  var featureType=interop.GetType("SolidWorks.Interop.sldworks.Feature",true);
  const string stepName="GEAR.stp";
  const string stepBytes="archived STEP bytes";
  var externalPath=Path.Combine(original,stepName);
  File.WriteAllText(externalPath,stepBytes);
  foreach(var mode in new[]{"owned-hidden","unloaded-occurrence","unproven-feature","external-file","dirty","active","visible","wrong-owner-version","wrong-source-version"})
  {
   var directory=Path.Combine(prepared,"import",mode);
   Directory.CreateDirectory(directory);
   var ownerPath=Path.Combine(directory,"OWNER.SLDASM");
   var sourcePath=Path.Combine(directory,stepName);
   var historicalPath=Path.Combine(@"K:\original-models",stepName);
   var aliasPath=mode=="external-file"?externalPath:Path.Combine(Path.GetTempPath(),"swx-fixture","IC~~",stepName+".SLDASM");
   File.WriteAllText(ownerPath,"archived native import owner");
   File.WriteAllText(sourcePath,stepBytes);
   var project=Guid.NewGuid();
   var manifest=New("ControlledOpenManifestDto");
   Set(manifest,"ProjectId",project);
   Set(manifest,"RootRelativePath",Path.GetFileName(ownerPath));
   var files=(IList)Activator.CreateInstance(Property(manifest,"Files").PropertyType);
   foreach(var path in new[]{ownerPath,sourcePath})
   {
    var file=New("ControlledOpenFileDto");
    var id=Guid.NewGuid();
    var version=Guid.NewGuid();
    var owner=path==ownerPath;
    Set(file,"FileName",Path.GetFileName(path));
    Set(file,"RelativePath",Path.GetFileName(path));
    Set(file,"DocumentId",id);
    Set(file,"VersionId",version);
    Set(file,"IsRoot",owner);
    Set(file,"Sha256",WorkingReuseHash(path));
    Set(file,"FileLength",new FileInfo(path).Length);
    if(owner)Set(manifest,"RootDocumentId",id);
    files.Add(file);
    if(mode==(owner?"wrong-owner-version":"wrong-source-version"))version=Guid.NewGuid();
    if(!(bool)identity.GetMethod("TryWriteControlledVersion",Flags).Invoke(null,
       new[]{(object)path,id,project,version,"W1",Get(file,"Sha256"),Get(file,"FileLength")}))
     throw new InvalidOperationException("无法建立导入所有者及STEP文件的工作区版本绑定："+mode);
   }
   Set(manifest,"Files",files);

   object alias=null;
   alias=new AssemblyProxy(modelType,call=>
   {
    switch(call.MethodName)
    {
     case "GetPathName":return aliasPath;
     case "GetTitle":return stepName;
     case "GetHashCode":return 1;
     case "Equals":return ReferenceEquals(alias,call.Args[0]);
     case "get_Visible":return mode=="visible";
     case "GetSaveFlag":return mode=="dirty";
     case "GetComponents":return Array.Empty<object>();
     default:throw new InvalidOperationException("不得操作准备范围内的导入缓存："+call.MethodName);
    }
   }).GetTransparentProxy();
   object Occurrence(string name)=>new Proxy(componentType,call=>
   {
    switch(call.MethodName)
    {
     case "GetModelDoc2":return mode=="unloaded-occurrence"?null:alias;
     case "GetPathName":return aliasPath;
     case "GetImportedPath":return historicalPath;
     case "GetParent":return null;
     case "get_Name2":return name;
     default:throw new InvalidOperationException("不得改变导入实例："+call.MethodName);
    }
   }).GetTransparentProxy();
   var occurrences=new[]{Occurrence("GEAR-1"),Occurrence("GEAR-2")};
   var featureReads=0;
   object ownerModel=null;
   ownerModel=new AssemblyProxy(modelType,call=>
   {
    switch(call.MethodName)
    {
     case "GetPathName":return ownerPath;
     case "GetTitle":return Path.GetFileName(ownerPath);
     case "GetType":return 2;
     case "GetHashCode":return 2;
     case "Equals":return ReferenceEquals(ownerModel,call.Args[0]);
     case "GetComponents":return occurrences;
     case "FeatureByName":
      featureReads++;
      var featureName=(string)call.Args[0];
      return new Proxy(featureType,feature=>feature.MethodName=="get_Name"?featureName
       :feature.MethodName=="get_Is3DInterconnectFeature"?(object)(mode!="unproven-feature")
       :throw new InvalidOperationException("不得改变原生导入特征："+feature.MethodName)).GetTransparentProxy();
     default:throw new InvalidOperationException("不得改变已绑定的原生装配："+call.MethodName);
    }
   }).GetTransparentProxy();
   var nativeMutations=0;
   var app=new Proxy(appType,call=>
   {
    if(call.MethodName=="GetDocuments")return new[]{ownerModel,alias};
    if(call.MethodName=="get_ActiveDoc")return mode=="active"?alias:ownerModel;
    nativeMutations++;
    throw new InvalidOperationException("别名核对时不得关闭、激活、保存或打开图档："+call.MethodName);
   }).GetTransparentProxy();
   var plugin=New("PdmAddin");
   SetField(plugin,"application",app);
   Exception failure=null;
   try{TreeCall(plugin,"CloseLocalContextsForPlmOpenCore",manifest,true,ownerPath);}
   catch(System.Reflection.TargetInvocationException error){failure=error.InnerException;}
   if(mode=="owned-hidden")
   {
    check(failure==null&&featureReads==1,"保留所属装配中两处实例共用的隐藏导入别名："+failure);
    TreeCallStatic("ControlledOpenBoundary","RequireLoadedSources",app,ownerPath,manifest);
   }
   else
    check(failure is InvalidOperationException&&failure.Message.Contains("其他来源的同名图档")&&failure.Message.Contains(stepName),
     "同名导入对照保持来源保护："+mode+"；结果："+failure);
   check(nativeMutations==0&&File.ReadAllText(ownerPath)=="archived native import owner"
    &&File.ReadAllText(sourcePath)==stepBytes&&File.ReadAllText(externalPath)==stepBytes,
    "保留装配、导入缓存和原STEP字节："+mode);
  }
 }

 static void VerifyOmittedAuxiliarySameName(string output, Type identity, Action<bool, string> check)
 {
  var root = Path.Combine(output, "omitted-auxiliary");
  var working = Path.Combine(root, "View");
  var external = Path.Combine(root, "unapproved");
  var otherSource = Path.Combine(root, "separate-path");
  foreach (var directory in new[] { working, external, otherSource }) Directory.CreateDirectory(directory);
  const string sourceName = "SOURCE.STEP";
  var planned = Path.Combine(working, sourceName);
  var omitted = Path.Combine(external, sourceName);
  var sameOwnerOtherPath = Path.Combine(otherSource, sourceName);
  var owner = Path.Combine(working, "OWNER.SLDPRT");
  var neighboringOwner = Path.Combine(working, "NEIGHBOR.SLDPRT");
  File.WriteAllText(owner, "saved native owner");
  File.WriteAllText(neighboringOwner, "saved native neighboring owner");
  File.WriteAllText(planned, "authorized stored auxiliary data");
  File.WriteAllText(omitted, "different outside auxiliary data");
  File.WriteAllText(sameOwnerOtherPath, "authorized stored auxiliary data");

  var manifest = New("ControlledOpenManifestDto");
  var project = Guid.NewGuid();
  Set(manifest, "ProjectId", project);
  var entries = (IList)Activator.CreateInstance(Property(manifest, "Files").PropertyType);
  foreach (var path in new[] { owner, neighboringOwner, planned })
  {
   var file = New("ControlledOpenFileDto");
   Set(file, "DocumentId", Guid.NewGuid());
   Set(file, "VersionId", Guid.NewGuid());
   Set(file, "FileName", Path.GetFileName(path));
   Set(file, "RelativePath", Path.GetFileName(path));
   Set(file, "Sha256", WorkingReuseHash(path));
   Set(file, "FileLength", new FileInfo(path).Length);
   entries.Add(file);
   check((bool)identity.GetMethod("TryWriteControlledVersion", Flags).Invoke(null, new[] {
    (object)path, Get(file, "DocumentId"), project, Get(file, "VersionId"), "W1", Get(file, "Sha256"), Get(file, "FileLength")
   }), "工作区文件已核对版本与内容：" + Path.GetFileName(path));
  }
  Set(manifest, "Files", entries);
  var issues = (IList)Get(manifest, "ReferenceIssues");
  var issue = New("OpenReferenceIssueDto");
  Set(issue, "OwnerDocumentId", Get(entries[0], "DocumentId"));
  Set(issue, "Reason", "存档引用提示：" + omitted + "；辅助引用位于已确认的源目录之外，未上传其内容；原有关联保留");
  issues.Add(issue);

  var nativePaths = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
  {
   [owner] = new[] { omitted, sameOwnerOtherPath },
   [neighboringOwner] = new[] { omitted }
  };
  var interop = Type("PdmAddin").GetField("application", Flags).FieldType;
  var application = new Proxy(interop, call =>
  {
   switch (call.MethodName)
   {
    case "GetDocuments":
     return Array.Empty<object>();
    case "GetDocumentDependencies2":
     return nativePaths[(string)call.Args[0]].SelectMany((path, index) => new[] { "dependency-" + index, path }).ToArray();
    case "ReplaceReferencedDocument":
     var document = (string)call.Args[0];
     var index = Array.IndexOf(nativePaths[document], (string)call.Args[1]);
     if (index < 0) throw new InvalidOperationException("原生依赖不包含请求替换的实际保存路径");
     nativePaths[document][index] = (string)call.Args[2];
     return true;
    default:
     throw new InvalidOperationException("引用准备不得打开或修改用户模型：" + call.MethodName);
   }
  }).GetTransparentProxy();
  Type("ControlledReferenceMaterializer").GetMethod("Prepare", Flags).Invoke(null, new[] { application, (object)owner, manifest });

  var isolated = nativePaths[owner][0];
  check(isolated.StartsWith(Path.Combine(working, ".uplm-omitted") + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
      && !File.Exists(isolated), "指定所属图档的精确包外来源先隔离，未替换为清单中的同名 STEP");
  check(nativePaths[owner][1] == planned && nativePaths[neighboringOwner][0] == planned,
      "同一所属图档的不同路径及其他所属图档的同路径走各自正常来源解析");
  check(File.ReadAllText(omitted) == "different outside auxiliary data" && File.ReadAllText(planned) == "authorized stored auxiliary data",
      "范围外原文件和合法同名受控副本均保持原样");
 }

 static void VerifyScopedStepNotification(string output, Action<bool, string> check)
 {
  var type = Type("ControlledReferenceSearchScope");
  var scope = System.Runtime.Serialization.FormatterServices.GetUninitializedObject(type);
  var current = type.GetField("current", Flags);
  var previous = current.GetValue(null);
  var redirect = type.GetMethod("RedirectOmittedStep", Flags);
  var saved = Path.Combine(output, "external", "source.STEP");
  var managed = Path.Combine(output, "managed", "source.STEP");
  var isolated = Path.Combine(output, "missing-target.STEP");
  var requested = new List<string>();
  var interop = Type("PdmAddin").GetField("application", Flags).FieldType;
  var application = new Proxy(interop, call =>
  {
   if (call.MethodName != "SetPromptFilename2") throw new InvalidOperationException(call.MethodName);
   requested.Add((string)call.Args[0]);
   return null;
  }).GetTransparentProxy();
  type.GetField("application", Flags).SetValue(scope, application);
  type.GetField("omittedStepTargets", Flags).SetValue(scope,
   new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [saved] = isolated });
  int Notify(string source) => (int)redirect.Invoke(scope, new object[] { source, 0 });
  try
  {
   current.SetValue(null, null);
   check(Notify(saved) == 0 && requested.Count == 0, "离开受控打开范围后不再处理包外STEP通知");
   current.SetValue(null, scope);
   check(Notify(managed) == 0 && requested.Count == 0, "同名受控STEP文件不受包外重定位影响");
   check(Notify(saved) == 1 && requested.SequenceEqual(new[] { isolated }) && !File.Exists(isolated),
    "包外STEP的精确原生请求定向到唯一的不存在路径");
   File.WriteAllText(isolated, "unexpected file");
   check(Notify(saved) == 1 && requested.Count == 1 && type.GetField("redirectFailure", Flags).GetValue(scope) is IOException,
    "检测到隔离位置新增文件时不加载其内容并记录验证失败");
  }
  finally { current.SetValue(null, previous); }
 }

 static void VerifyUnavailableOmittedAuxiliary(string output, Action<bool, string> check)
 {
  var working = Path.Combine(output, "unavailable-auxiliary", "View");
  var searchFolder = Path.Combine(working, "other-controlled-folder");
  var oldFolder = Path.Combine(output, "unavailable-auxiliary", "original");
  foreach (var directory in new[] { working, searchFolder, oldFolder }) Directory.CreateDirectory(directory);
  var owner = Path.Combine(working, "OWNER.SLDPRT");
  var other = Path.Combine(searchFolder, "PEER.SLDPRT");
  var nativeSource = Path.Combine(oldFolder, "MISSING.STEP");
  var localSource = Path.Combine(searchFolder, Path.GetFileName(nativeSource));
  File.WriteAllText(owner, "saved native owner");
  File.WriteAllText(other, "other controlled document");

  var manifest = New("ControlledOpenManifestDto");
  Set(manifest, "ProjectId", Guid.NewGuid());
  var entries = (IList)Activator.CreateInstance(Property(manifest, "Files").PropertyType);
  foreach (var path in new[] { owner, other })
  {
   var entry = New("ControlledOpenFileDto");
   Set(entry, "DocumentId", Guid.NewGuid());
   Set(entry, "VersionId", Guid.NewGuid());
   Set(entry, "FileName", Path.GetFileName(path));
   Set(entry, "RelativePath", path.Substring(working.Length + 1));
   Set(entry, "Sha256", WorkingReuseHash(path));
   Set(entry, "FileLength", new FileInfo(path).Length);
   entries.Add(entry);
  }
  Set(manifest, "Files", entries);
  var issue = New("OpenReferenceIssueDto");
  Set(issue, "OwnerDocumentId", Get(entries[0], "DocumentId"));
  Set(issue, "Reason", "存档引用提示：" + nativeSource + "；辅助引用位于已确认的源目录之外，未上传其内容；原有关联保留");
  ((IList)Get(manifest, "ReferenceIssues")).Add(issue);
  var attempts = 0;
  var app = new Proxy(Type("PdmAddin").GetField("application", Flags).FieldType, call =>
  {
   switch (call.MethodName)
   {
    case "GetDocuments": return Array.Empty<object>();
    case "GetDocumentDependencies2":
     return (string)call.Args[0] == owner ? new[] { "auxiliary", nativeSource } : Array.Empty<string>();
    case "ReplaceReferencedDocument":
     attempts++;
     if ((string)call.Args[0] != owner || (string)call.Args[1] != nativeSource
         || File.Exists((string)call.Args[2])) throw new InvalidOperationException("辅助引用隔离必须针对原路径和独立位置");
     File.AppendAllText(owner, "partial native rewrite");
     return false;
    default: throw new InvalidOperationException(call.MethodName);
   }
  }).GetTransparentProxy();
  var prepare = Type("ControlledReferenceMaterializer").GetMethod("Prepare", Flags);
  prepare.Invoke(null, new[] { app, (object)owner, manifest });
  check(attempts == 0 && File.ReadAllText(owner) == "saved native owner", "包外 STEP 和工作区同名文件均不存在时，不调用通用替换并保留原关联");
  check(!((IDictionary)Get(manifest, "CompletedReferencePrepasses")).Contains(owner), "未匹配的包外来源不生成引用准备成功记录");

  foreach (var source in new[] { nativeSource, localSource })
  {
   File.WriteAllText(source, "unconfirmed auxiliary bytes");
   var previousAttempts = attempts;
   var stopped = false;
   try { prepare.Invoke(null, new[] { app, (object)owner, manifest }); }
   catch (System.Reflection.TargetInvocationException error) when (error.InnerException is IOException) { stopped = true; }
   check(stopped && attempts == previousAttempts + 1 && File.ReadAllText(owner) == "saved native owner"
       && File.ReadAllText(source) == "unconfirmed auxiliary bytes", "发现可访问的包外资源时仍核对隔离并恢复失败副本：" + source);
   File.Delete(source);
  }
 }

 static async Task ControlledOpenBoundaryScenario(string output)
 {
  output=Path.GetFullPath(output);Directory.CreateDirectory(output);
  var identity=Type("PdmDocumentIdentityStore");var bindings=identity.GetField("bindingDirectory",Flags);var resolver=identity.GetField("workspaceRootResolver",Flags);
  var oldBindings=bindings.GetValue(null);var oldResolver=resolver.GetValue(null);
  bindings.SetValue(null,Path.Combine(output,"bindings"));resolver.SetValue(null,new Func<string>(()=>output));
  void Check(bool ok,string text){if(!ok)throw new Exception(text);Console.WriteLine("PASS: "+text);}
  try
  {
   var directory=Path.Combine(output,"View","controlled");var original=Path.Combine(output,"original");Directory.CreateDirectory(directory);Directory.CreateDirectory(original);
   CheckLargeDesignReviewOpenAndRollback(directory,original,Check);
   CheckCachedDependencyRollback(directory,original,Check);
   CheckControlledImportAliases(directory,original,identity,Check);
   VerifyOmittedAuxiliarySameName(output, identity, Check);
   VerifyScopedStepNotification(output, Check);
   VerifyUnavailableOmittedAuxiliary(output, Check);
   var manifest=New("ControlledOpenManifestDto");Set(manifest,"ProjectId",Guid.NewGuid());var files=(IList)Activator.CreateInstance(Property(manifest,"Files").PropertyType);
   foreach(var name in new[]{"ROOT.SLDASM","PART.SLDPRT","DRAWING.SLDDRW"})
   {var file=New("ControlledOpenFileDto");Set(file,"FileName",name);Set(file,"RelativePath",name);files.Add(file);File.WriteAllText(Path.Combine(directory,name),"controlled");File.WriteAllText(Path.Combine(original,name),"different original geometry");}
   Set(manifest,"Files",files);
   var plugin=New("PdmAddin");var node=New("CadTreeNode");Set(node,"FullPath",Path.Combine(directory,"ROOT.SLDASM"));SetField(plugin,"currentTree",node);
   ((IDictionary)Field(plugin,"controlledOpenManifests")).Add(directory,manifest);
   foreach(var name in new[]{"ROOT.SLDASM","PART.SLDPRT","DRAWING.SLDDRW"})
   {
    var path=Path.Combine(original,name);Check((int)TreeCall(plugin,"OnFileOpening",path)==1,"原生打开前拒绝旧目录的同名文件："+name);
    Check((int)Field(plugin,"nativeFileOpenInProgress")==0,"取消打开不遗留原生加载忙碌标记："+name);
    Check(((string)Field(plugin,"blockedControlledOpenMessage")).Contains(path),"加载回调结束后以中文提示实际冲突路径："+name);
    Check(File.ReadAllText(path)=="different original geometry","保留原图文件及内容："+name);
   }
   var configBefore=New("ControlledOpenFileDto");var configAfter=New("ControlledOpenFileDto");Set(configBefore,"FileName","PART.SLDDRW");Set(configAfter,"FileName","PART.SLDDRW");Set(configBefore,"Configuration","图纸");Set(configAfter,"Configuration","默认");
   Check((bool)TreeCall(New("PdmAddin"),"WorkingConfigurationMatches",configBefore,configAfter),"工程图显示占位不作为3D配置冲突");
   Set(configBefore,"FileName","PART.SLDPRT");Set(configAfter,"FileName","PART.SLDPRT");Check(!(bool)TreeCall(New("PdmAddin"),"WorkingConfigurationMatches",configBefore,configAfter),"实际零件配置不一致仍严格拦截");
   foreach(var path in new[]{Path.Combine(directory,"ROOT.SLDASM"),Path.Combine(directory,"PART.SLDPRT"),Path.Combine(directory,"DRAWING.SLDDRW")})
   {Check((int)TreeCall(plugin,"OnFileOpening",path)==0,"允许当前工作区原生打开："+Path.GetFileName(path));TreeCall(plugin,"OnFileOpened",path);}
   var unrelated=Path.Combine(original,"UNRELATED.SLDPRT");Check((int)TreeCall(plugin,"OnFileOpening",unrelated)==0,"受控打开之外允许用户打开不重名的新图档");TreeCall(plugin,"OnFileOpened",unrelated);
   var reference=New("CadTreeNode");Set(reference,"FullPath",Path.Combine(original,"PART.SLDPRT"));((IList)Get(node,"Children")).Add(reference);
   var sourceRejected=false;try{TreeCall(plugin,"ValidateControlledArchiveSources",node);}catch(System.Reflection.TargetInvocationException error)when(error.InnerException is InvalidOperationException){sourceRejected=true;}
   Check(sourceRejected,"存档前发现旧目录实际引用时提前拦截，不等待上传阶段");
   Set(reference,"FullPath",Path.Combine(directory,"PART.SLDPRT"));TreeCall(plugin,"ValidateControlledArchiveSources",node);Check(true,"存档引用已在当前受控目录时允许继续");
   foreach(var path in new[]{Path.Combine(original,"PART.SLDPRT"),Path.Combine(original,"MISSING.SLDPRT"),Path.Combine(original,"UNKNOWN.SLDDRW")})
   using(var boundary=(IDisposable)New("ControlledOpenBoundary",directory,manifest))
   {
    Check((int)TreeCall(plugin,"OnFileOpening",path)==1,"受控加载不使用原图或未登记的包外图档："+Path.GetFileName(path));
    var rejected=false;try{TreeCall(boundary,"Verify",null,null);}catch(System.Reflection.TargetInvocationException error)when(error.InnerException is InvalidOperationException){rejected=true;}Check(rejected==(Path.GetFileName(path)=="PART.SLDPRT"),"未入包的引用仅记录，受控文件的同名外部来源仍受保护");
   }
   var toolboxPath=Path.Combine(original,"GB_FASTENER.SLDPRT");
   var unverifiedPath=Path.Combine(output,"GB_FASTENER.SLDPRT");
   File.WriteAllText(toolboxPath,"uncontrolled Toolbox file");
   var issues=(IList)Activator.CreateInstance(Property(manifest,"ReferenceIssues").PropertyType);
   var toolbox=New("OpenReferenceIssueDto");
   Set(toolbox,"OriginalPath",toolboxPath);Set(toolbox,"OwnerDocumentId",Guid.NewGuid());Set(toolbox,"IsToolbox",true);
   issues.Add(toolbox);Set(manifest,"ReferenceIssues",issues);
   using(var boundary=(IDisposable)New("ControlledOpenBoundary",directory,manifest))
   {
    Check((int)TreeCall(plugin,"OnFileOpening",toolboxPath)==1,"明确登记的包外Toolbox文件仍不参与受控加载");
    TreeCall(boundary,"Verify",null,null);
    Check(true,"工具箱诊断在严格打开中也不会阻止返回受控模型");
    Check((int)TreeCall(plugin,"OnFileOpening",unverifiedPath)==1,"同名的普通包外零件仍禁止加载");
    var rejected=false;try{TreeCall(boundary,"Verify",null,null);}catch(System.Reflection.TargetInvocationException error)when(error.InnerException is InvalidOperationException){rejected=true;}
    Check(!rejected,"未登记的包外同名零件未加载，可继续使用受控图档");
   }
   issues.Clear();
   foreach(var mode in new[]{"linked-parameter","linked-import","read-deps-failed","replacement-failed","replacement-not-persisted","resource-link-lost","untracked-present","untracked-missing"})
   {
    var folder=Path.Combine(output,"resource-"+mode);var external=Path.Combine(folder,"original");var localFolder=Path.Combine(folder,"View");Directory.CreateDirectory(external);Directory.CreateDirectory(localFolder);
    var ownerPath=Path.Combine(localFolder,"OWNER.SLDPRT");var resourceName=mode=="linked-import"?"SOURCE.step":"PARAMETERS.txt";var resourcePath=Path.Combine(localFolder,resourceName);var oldSource=Path.Combine(external,resourceName);
    File.WriteAllText(ownerPath,"saved native geometry");if(!mode.StartsWith("untracked-"))File.WriteAllText(resourcePath,"controlled source data");if(mode!="untracked-missing")File.WriteAllText(oldSource,"different source data");
    var package=New("ControlledOpenManifestDto");var project=Guid.NewGuid();Set(package,"ProjectId",project);var entries=(IList)Activator.CreateInstance(Property(package,"Files").PropertyType);
    foreach(var path in mode.StartsWith("untracked-")?new[]{ownerPath}:new[]{ownerPath,resourcePath})
    {
     var file=New("ControlledOpenFileDto");Set(file,"DocumentId",Guid.NewGuid());Set(file,"VersionId",Guid.NewGuid());Set(file,"FileName",Path.GetFileName(path));Set(file,"RelativePath",Path.GetFileName(path));Set(file,"Sha256",WorkingReuseHash(path));Set(file,"FileLength",new FileInfo(path).Length);entries.Add(file);
     identity.GetMethod("TryWriteControlledVersion",Flags).Invoke(null,new[]{(object)path,Get(file,"DocumentId"),project,Get(file,"VersionId"),"W1",Get(file,"Sha256"),Get(file,"FileLength")});
    }
    Set(package,"Files",entries);var sourceAddress=oldSource;var replaced=0;var resourceInterop=Type("PdmAddin").GetField("application",Flags).FieldType;
    var app=new Proxy(resourceInterop,call=>{
     switch(call.MethodName){case "GetDocuments":return new object[0];case "GetDocumentDependencies2":if(mode=="read-deps-failed")throw new IOException("native dependency read fixture");return mode=="resource-link-lost"&&replaced>0?new string[0]:new[]{resourceName,sourceAddress};
      case "ReplaceReferencedDocument":replaced++;File.AppendAllText(ownerPath,"|controlled address");if(mode!="replacement-not-persisted")sourceAddress=resourcePath;return mode!="replacement-failed";
      default:throw new Exception("不得打开任何来源或修改配置："+call.MethodName);}
    }).GetTransparentProxy();
    Exception failure=null;try{Type("ControlledReferenceMaterializer").GetMethod("Prepare",Flags).Invoke(null,new[]{app,(object)ownerPath,package});}catch(System.Reflection.TargetInvocationException error){failure=error.InnerException;}
    var expected=mode=="linked-parameter"||mode=="linked-import"||mode=="untracked-missing";
    Check((failure==null)==expected,"受控资源引用核对："+mode);
    Check(!File.Exists(oldSource)||File.ReadAllText(oldSource)=="different source data","资源原文件保持原样，未作为PLM副本加载："+mode);
    if(!expected)Check(File.ReadAllText(ownerPath)=="saved native geometry","外部资源定位不安全时先恢复原生副本再停止打开："+mode);
   }
   using(var boundary=(IDisposable)New("ControlledOpenBoundary",directory,manifest))
   {
    Check((int)TreeCall(plugin,"OnFileOpening",Path.Combine(directory,"PART.SLDPRT"))==0,"受控加载允许清单指定的完整路径");TreeCall(plugin,"OnFileOpened",Path.Combine(directory,"PART.SLDPRT"));
    using(var nested=(IDisposable)New("ControlledOpenBoundary",original,manifest))
     Check((int)TreeCall(plugin,"OnFileOpening",Path.Combine(original,"PART.SLDPRT"))==0,"嵌套受控读取按自身清单核对，不受旧活动树误拦截");
    Check((int)TreeCall(plugin,"OnFileOpening",Path.Combine(directory,"PART.SLDPRT"))==0,"嵌套范围结束后恢复外层边界");TreeCall(plugin,"OnFileOpened",Path.Combine(directory,"PART.SLDPRT"));
   }
   foreach(var mode in new[]{"original-present","original-missing","original-open","different-project","stale-version","stale-config","actual-config","occurrence-config","unknown-edit","owned-edit","source-copy","acquire-inplace","acquire-occurrence","latest-occurrence","acquire-dependency-version","acquire-dependency-bytes","acquire-dependency-denied",
    "release-promotion","release-acquire","release-denied","release-other-project","release-binding","release-owned","release-missing-draft","release-session-mismatch","release-draft-base",
    "release-rebind-during-versions","release-rebind-after-activation","release-config-during-versions","release-draft-after-activation",
    "context-environment","context-older-environment","context-ordinary-driver","context-unverified","context-wrong-name","context-duplicate-driver","context-nested-driver","context-virtual","context-tampered","context-root-race"})
   {
    var acquiring = mode == "acquire-inplace" || mode.StartsWith("acquire-dependency-") || mode == "acquire-occurrence";
    var folder=Path.Combine(output,"View",mode);Directory.CreateDirectory(folder);var partPath=Path.Combine(folder,"PART.SLDPRT");File.WriteAllText(partPath,"saved model bytes");
    var oldPath=Path.Combine(output,"source-"+mode,"PART.SLDPRT");Directory.CreateDirectory(Path.GetDirectoryName(oldPath));if(mode!="original-missing")File.WriteAllText(oldPath,"other original geometry");
    var source=New("ControlledOpenFileDto");var project=Guid.NewGuid();Set(source,"DocumentId",Guid.NewGuid());Set(source,"VersionId",Guid.NewGuid());Set(source,"FileName","PART.SLDPRT");Set(source,"RelativePath","PART.SLDPRT");Set(source,"Configuration","Default");Set(source,"Sha256",WorkingReuseHash(partPath));Set(source,"FileLength",new FileInfo(partPath).Length);Set(source,"Revision","W2");
    identity.GetMethod("TryWriteControlledVersion",Flags).Invoke(null,new[]{(object)partPath,Get(source,"DocumentId"),project,Get(source,"VersionId"),"W2",Get(source,"Sha256"),Get(source,"FileLength")});
    var owner=New("ControlledOpenManifestDto");Set(owner,"ProjectId",mode=="different-project"||mode=="release-other-project"?Guid.NewGuid():project);var ownerFiles=(IList)Activator.CreateInstance(Property(owner,"Files").PropertyType);ownerFiles.Add(source);Set(owner,"Files",ownerFiles);
    Set(owner,"RootDocumentId",Get(source,"DocumentId"));Set(owner,"RootVersionId",Get(source,"VersionId"));Set(owner,"RootRelativePath","PART.SLDPRT");
    var requested=New("ControlledOpenManifestDto");Set(requested,"ProjectId",project);Set(requested,"RootDocumentId",Get(source,"DocumentId"));Set(requested,"RootVersionId",Get(source,"VersionId"));Set(requested,"RootRelativePath","PART.SLDPRT");
    Set(requested,"ForEdit",acquiring); if(acquiring)Set(owner,"ForEdit",true);
    var json=new JavaScriptSerializer();var requestedFile=json.Deserialize(json.Serialize(source),source.GetType());Set(requestedFile,"IsRoot",true);
    if(mode=="stale-version")Set(requestedFile,"VersionId",Guid.NewGuid());if(mode=="stale-config")Set(requestedFile,"Configuration","Other");if(mode=="source-copy"){Set(requestedFile,"Sha256",new string('A',64));Set(requestedFile,"FileLength",1000L);}
    if(mode.StartsWith("release-")){Set(requestedFile,"VersionId",Guid.NewGuid());Set(requestedFile,"Revision","A");Set(requested,"RootVersionId",Get(requestedFile,"VersionId"));}
    if(mode=="release-binding")identity.GetMethod("TryWriteControlledVersion",Flags).Invoke(null,new[]{(object)partPath,Get(source,"DocumentId"),project,Guid.NewGuid(),"W9",Get(source,"Sha256"),Get(source,"FileLength")});
    if(mode=="occurrence-config")Set(source,"Configuration","AssemblyOccurrence");
    var requestedFiles=(IList)Activator.CreateInstance(Property(requested,"Files").PropertyType);requestedFiles.Add(requestedFile);Set(requested,"Files",requestedFiles);
    object occurrenceDependency = null;
    if (acquiring && mode != "acquire-inplace" || mode == "latest-occurrence")
    {
     var depPath=Path.Combine(folder,"BC1-波纹管接头A.SLDPRT");File.WriteAllText(depPath,"one file, all occurrence configurations");File.SetAttributes(depPath,FileAttributes.ReadOnly);
     occurrenceDependency=New("ControlledOpenFileDto");Set(occurrenceDependency,"DocumentId",Guid.NewGuid());Set(occurrenceDependency,"VersionId",Guid.NewGuid());Set(occurrenceDependency,"FileName",Path.GetFileName(depPath));Set(occurrenceDependency,"RelativePath",Path.GetFileName(depPath));Set(occurrenceDependency,"Configuration","PA-M32(AD34.5)");Set(occurrenceDependency,"Sha256",WorkingReuseHash(depPath));Set(occurrenceDependency,"FileLength",new FileInfo(depPath).Length);Set(occurrenceDependency,"Revision","W1");ownerFiles.Add(occurrenceDependency);
     identity.GetMethod("TryWriteControlledVersion",Flags).Invoke(null,new[]{(object)depPath,Get(occurrenceDependency,"DocumentId"),project,Get(occurrenceDependency,"VersionId"),"W1",Get(occurrenceDependency,"Sha256"),Get(occurrenceDependency,"FileLength")});
     var dep=json.Deserialize(json.Serialize(occurrenceDependency),occurrenceDependency.GetType());Set(dep,"Configuration","PA-M20(AD21.2)");requestedFiles.Add(dep);
     if(mode=="acquire-dependency-version")Set(dep,"VersionId",Guid.NewGuid());
     if(mode=="acquire-dependency-bytes"){File.SetAttributes(depPath,FileAttributes.Normal);File.AppendAllText(depPath," unverified changes");}
    }
    object parent=null;object parentReference=null;string parentPath=null;
    if(mode.StartsWith("context-")||mode=="release-acquire")
    {
     parentPath=Path.Combine(folder,"CONTEXT.SLDASM");File.WriteAllText(parentPath,"saved parent assembly");
     parent=New("ControlledOpenFileDto");Set(parent,"DocumentId",Guid.NewGuid());Set(parent,"VersionId",Guid.NewGuid());Set(parent,"FileName","CONTEXT.SLDASM");Set(parent,"RelativePath","CONTEXT.SLDASM");Set(parent,"Configuration","Default");Set(parent,"Sha256",WorkingReuseHash(parentPath));Set(parent,"FileLength",new FileInfo(parentPath).Length);Set(parent,"Revision","W2");ownerFiles.Add(parent);
     identity.GetMethod("TryWriteControlledVersion",Flags).Invoke(null,new[]{(object)parentPath,Get(parent,"DocumentId"),project,Get(parent,"VersionId"),"W2",Get(parent,"Sha256"),Get(parent,"FileLength")});
     var requestedParent=json.Deserialize(json.Serialize(parent),parent.GetType());Set(requestedParent,"Configuration","");
     if(mode=="context-older-environment"){Set(requestedParent,"VersionId",Guid.NewGuid());Set(requestedParent,"Sha256",new string('B',64));Set(requestedParent,"Revision","W1");}
     if(mode=="release-acquire")
     {
      Set(owner,"RootDocumentId",Get(parent,"DocumentId"));Set(owner,"RootVersionId",Get(parent,"VersionId"));Set(owner,"RootRelativePath","CONTEXT.SLDASM");Set(owner,"ForEdit",true);Set(parent,"IsRoot",true);
     }
     else requestedFiles.Add(requestedParent);
     parentReference=new{documentId=Get(parent,"DocumentId"),fileName=mode=="context-wrong-name"?"OTHER.SLDASM":"CONTEXT.SLDASM",kind=0,role=1,isContextReference=mode!="context-ordinary-driver",referenceTypeUnverified=mode=="context-unverified",status=mode=="context-virtual"?4:0,children=new object[0]};
     if(mode=="context-tampered")File.AppendAllText(parentPath," unknown edits");
    }
    var addin=New("PdmAddin");var session=(Guid)Field(addin,"checkoutSessionId");SetField(addin,"authenticatedUsername","tester");((IDictionary)Field(addin,"controlledOpenManifests")).Add(folder,owner);
    var appType=Type("PdmAddin").GetField("application",Flags).FieldType;var interop=appType.Assembly;var extension=new Proxy(interop.GetType("SolidWorks.Interop.sldworks.ModelDocExtension",true),call=>call.MethodName=="ListExternalFileReferences2"?null:throw new Exception(call.MethodName)).GetTransparentProxy();
    var configChanged=false;
    var configuration=new Proxy(interop.GetType("SolidWorks.Interop.sldworks.Configuration",true),call=>call.MethodName=="get_Name"?(mode=="actual-config"||configChanged?"Other":"Default"):throw new Exception(call.MethodName)).GetTransparentProxy();
    var editablePromotion=new[]{"release-owned","release-missing-draft","release-session-mismatch","release-draft-base","release-draft-after-activation"}.Contains(mode);
    var configurationManager=new Proxy(interop.GetType("SolidWorks.Interop.sldworks.ConfigurationManager",true),call=>call.MethodName=="get_ActiveConfiguration"?configuration:throw new Exception(call.MethodName)).GetTransparentProxy();var readOnly=mode!="owned-edit"&&!editablePromotion;var unlocks=0;
    object local=null;
    var component=new Proxy(interop.GetType("SolidWorks.Interop.sldworks.Component2",true),call=>{
     switch(call.MethodName){case "GetPathName":return partPath;case "get_ReferencedConfiguration":return "Default";case "get_IsVirtual":return false;case "GetModelDoc2":return local;case "GetSuppression":return 2;case "GetChildren":return new object[0];default:throw new Exception("不得改变父装配引用："+call.MethodName);}
    }).GetTransparentProxy();
    object Model(string path)
    {
     Func<System.Runtime.Remoting.Messaging.IMethodCallMessage,object> callback=call=>{
      switch(call.MethodName){case "GetPathName":return path;case "GetTitle":return Path.GetFileName(path);case "GetType":return path==parentPath?2:1;case "GetSaveFlag":return mode=="owned-edit";case "IsOpenedReadOnly":return path==parentPath||readOnly;case "SetReadOnlyState":if(!acquiring&&mode!="release-acquire"||path!=partPath)throw new Exception("越界解锁");readOnly=(bool)call.Args[0];unlocks++;return true;case "get_ConfigurationManager":return configurationManager;case "get_Extension":return extension;case "GetEquationMgr":case "GetDesignTable":return null;case "GetComponents":return new[]{component};default:throw new Exception("模型窗口和几何不得修改："+call.MethodName);}
     };
     return mode=="release-acquire"&&path==parentPath?new AssemblyProxy(interop.GetType("SolidWorks.Interop.sldworks.ModelDoc2",true),callback).GetTransparentProxy():new Proxy(interop.GetType("SolidWorks.Interop.sldworks.ModelDoc2",true),callback).GetTransparentProxy();
    }
    local=Model(partPath);var originalModel=Model(oldPath);var active=(object)null;var nativeMutations=0;var search=false;
    SetField(addin,"application",new Proxy(appType,call=>{
      switch(call.MethodName){case "GetDocuments":return new[]{local}.Concat(mode=="original-open"?new[]{originalModel}:new object[0]).Concat(parent==null?new object[0]:new[]{Model(parentPath)}).ToArray();case "get_ActiveDoc":return active;
      case "ActivateDoc3":active=local;
       if(mode=="release-rebind-after-activation")identity.GetMethod("TryWriteControlledVersion",Flags).Invoke(null,new[]{(object)partPath,Get(source,"DocumentId"),project,Guid.NewGuid(),"W9",Get(source,"Sha256"),Get(source,"FileLength")});
       if(mode=="release-draft-after-activation")Set(((IDictionary)Field(addin,"localEdits"))[Get(source,"DocumentId")],"SessionId",Guid.NewGuid());
       return local;case "GetUserPreferenceStringValue":case "GetCurrentWorkingDirectory":case "GetSearchFolders":return "";case "SetCurrentWorkingDirectory":case "SetSearchFolders":return true;case "GetUserPreferenceToggle":return search;case "SetUserPreferenceToggle":search=(bool)call.Args[1];return true;
      default:nativeMutations++;throw new Exception("禁止新开、关闭、保存或重写模型："+call.MethodName);}
    }).GetTransparentProxy());
    var tree=New("CadTreeNode");Set(tree,"FullPath",partPath);Set(tree,"FileName","PART.SLDPRT");Set(tree,"DocumentId",Get(source,"DocumentId"));Set(tree,"OpenedVersionId",Get(source,"VersionId"));Set(tree,"Kind",Enum.Parse(Type("CadDocumentKind"),"Part"));SetField(addin,"currentTree",tree);
    var checkoutDocument=New("DocumentDto");Set(checkoutDocument,"Id",Get(source,"DocumentId"));Set(checkoutDocument,"ProjectId",project);Set(checkoutDocument,"FileName","PART.SLDPRT");Set(checkoutDocument,"Kind",1);var checkouts=0;
    if(mode=="owned-edit"||editablePromotion){Set(checkoutDocument,"CheckedOutBy","tester");Set(checkoutDocument,"CheckoutSessionId",session);Set(checkoutDocument,"CheckedOutAt",new DateTime(2026,10,27,6,0,0,DateTimeKind.Utc));}
    using(var lifetime=new CancellationTokenSource())
    using(var client=(IDisposable)New("PdmApiClient","http://controlled-reuse.invalid/"))
    using(var handler=new ReferenceRecoveryHandler(request=>{
     object data;
     if(request.RequestUri.AbsolutePath.EndsWith("/versions"))
     {
      if(mode=="release-acquire"&&request.RequestUri.AbsolutePath.Contains(Get(parent,"DocumentId").ToString()))
      {
       data=new[]{new{id=Get(parent,"VersionId"),documentId=Get(parent,"DocumentId"),sha256=Get(parent,"Sha256"),fileLength=Get(parent,"FileLength"),referenceSnapshot=new{documentId=Get(parent,"DocumentId"),fileName="CONTEXT.SLDASM",configuration="Default",kind=0,children=new[]{new{documentId=Get(source,"DocumentId"),fileName="PART.SLDPRT",configuration="Default",kind=1,quantity=1,children=new object[0]}}}}};
       return new HttpResponseMessage(HttpStatusCode.OK){Content=new StringContent(json.Serialize(data))};
      }
      if(mode.StartsWith("release-"))
      {
       var snapshot=new{documentId=Get(source,"DocumentId"),fileName="PART.SLDPRT",configuration="Default",kind=1,children=new object[0]};
       var properties=new Dictionary<string,string>{{"SourceFileSha256",(string)Get(source,"Sha256")}};
       data=new object[]{new{id=Get(requestedFile,"VersionId"),documentId=Get(source,"DocumentId"),sourceVersionId=Get(source,"VersionId"),status=1,revision=new{display="A"},createdAt=new DateTime(2026,11,12),sha256=Get(source,"Sha256"),fileLength=Get(source,"FileLength"),propertySnapshot=properties,referenceSnapshot=snapshot},
        new{id=Get(source,"VersionId"),documentId=Get(source,"DocumentId"),status=0,revision=new{display="W2"},createdAt=new DateTime(2026,11,11),sha256=Get(source,"Sha256"),fileLength=Get(source,"FileLength"),propertySnapshot=properties,referenceSnapshot=snapshot}};
       if(mode=="release-rebind-during-versions")identity.GetMethod("TryWriteControlledVersion",Flags).Invoke(null,new[]{(object)partPath,Get(source,"DocumentId"),project,Guid.NewGuid(),"W9",Get(source,"Sha256"),Get(source,"FileLength")});
       if(mode=="release-config-during-versions")configChanged=true;
       return new HttpResponseMessage(HttpStatusCode.OK){Content=new StringContent(json.Serialize(data))};
      }
      var refs=parentReference==null?new List<object>():new List<object>{parentReference};
      var driver=parent==null?null:new{documentId=Get(parent,"DocumentId"),fileName="CONTEXT.SLDASM",kind=0,role=1,isContextReference=false,referenceTypeUnverified=false,children=new object[0]};
      if(mode=="context-duplicate-driver")refs.Add(driver);
      if(mode=="context-nested-driver")refs.Add(new{documentId=Guid.NewGuid(),fileName="DRIVER.SLDPRT",kind=1,children=new[]{driver}});
      data=new[]{new{id=mode=="context-root-race"?Guid.NewGuid():Get(requestedFile,"VersionId"),documentId=Get(requestedFile,"DocumentId"),sha256=Get(requestedFile,"Sha256"),fileLength=Get(requestedFile,"FileLength"),propertySnapshot=new Dictionary<string,string>{{"SourceFileSha256",(string)Get(source,"Sha256")}},referenceSnapshot=new{documentId=Get(source,"DocumentId"),fileName="PART.SLDPRT",configuration="Default",kind=1,children=refs.ToArray()}}};
     }
     else if(request.RequestUri.AbsolutePath.EndsWith("/documents"))data=mode=="owned-edit"||acquiring||mode=="release-acquire"||editablePromotion?new[]{checkoutDocument}:new object[0];
     else if(request.RequestUri.AbsolutePath.EndsWith("/document-operation-rules"))data=new{disabledRuleIds=new string[0]};
     else if(request.RequestUri.AbsolutePath.EndsWith("/document-relations"))data=new object[0];
     else if(request.RequestUri.AbsolutePath.EndsWith("/open-manifest")){if(mode=="release-denied")return new HttpResponseMessage(HttpStatusCode.Forbidden){Content=new StringContent("{\"message\":\"当前账号没有该项目的获取权限。\"}")};data=mode=="release-acquire"||acquiring?owner:requested;}
     else if(request.RequestUri.AbsolutePath.EndsWith("/checkout")&&(acquiring||mode=="release-acquire")){checkouts++;if(mode=="acquire-dependency-denied")return new HttpResponseMessage(HttpStatusCode.Forbidden){Content=new StringContent("{\"message\":\"当前账号没有该项目的获取权限。\"}")};Set(checkoutDocument,"CheckedOutBy","tester");Set(checkoutDocument,"CheckoutSessionId",session);Set(checkoutDocument,"CheckedOutAt",new DateTime(2026,10,27,6,0,0,DateTimeKind.Utc));data=checkoutDocument;}
     else throw new Exception("复用不应下载或检入文件："+request.RequestUri.AbsolutePath);
     return new HttpResponseMessage(HttpStatusCode.OK){Content=new StringContent(json.Serialize(data))};
    }))
    using(var http=new HttpClient(handler){BaseAddress=new Uri("http://controlled-reuse.invalid/")})
    {
     http.DefaultRequestHeaders.Authorization=new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer","fixture");
     SetField(client,"httpClient",http);SetField(client,"controlledOpenHttpClient",http);SetField(addin,"apiClient",client);SetField(addin,"lifetime",lifetime);
     SetField(addin,"editJournal",New("EditDraftJournal",Path.Combine(folder,"journal"),"fixture"));SetField(addin,"editJournalScope",(string)Get(client,"EditJournalScope")+"|tester");
     if(mode=="owned-edit"||editablePromotion&&mode!="release-missing-draft")
     {
      var editNode=New("CadTreeNode");Set(editNode,"DocumentId",Get(source,"DocumentId"));Set(editNode,"OpenedVersionId",Get(source,"VersionId"));Set(editNode,"FullPath",partPath);
      var document=New("DocumentDto");Set(document,"Id",Get(source,"DocumentId"));Set(document,"ProjectId",project);Set(document,"CheckedOutBy","tester");Set(document,"CheckoutSessionId",session);Set(document,"CheckedOutAt",new DateTime(2026,10,27,6,0,0,DateTimeKind.Utc));TreeCall(addin,"RememberLocalEdit",editNode,document);
     }
     if(mode=="release-session-mismatch")Set(checkoutDocument,"CheckoutSessionId",Guid.NewGuid());
     if(mode=="release-draft-base")Set(((IDictionary)Field(addin,"localEdits"))[Get(source,"DocumentId")],"BaseVersionId",Guid.NewGuid());
     if(mode=="owned-edit"||mode=="unknown-edit")File.AppendAllText(partPath,"|local geometry edit");
     var bytes=File.ReadAllBytes(partPath);var parentBytes=parent==null?null:File.ReadAllBytes(parentPath);var parentAttributes=parent==null?FileAttributes.Normal:File.GetAttributes(parentPath);Exception failure=null;bool reused=false;
     try{var task=(Task)TreeCall(addin,"TryOpenModelInLoadedContextAsync",requested,acquiring||mode=="release-acquire"||mode=="release-denied");await task;reused=(bool)Get(task,"Result");}catch(InvalidOperationException error){failure=error;}
     var shouldPass=new[]{"original-present","original-missing","occurrence-config","owned-edit","source-copy","acquire-inplace","acquire-occurrence","latest-occurrence","context-environment","context-older-environment","release-promotion","release-acquire","release-owned"}.Contains(mode);
     if(shouldPass&&failure!=null)Console.WriteLine("DIAGNOSTIC: "+failure);
     Check(reused==shouldPass&&(failure==null)==shouldPass,"模型工作副本复用及真实冲突判定："+mode);
     Check(nativeMutations==0&&File.ReadAllBytes(partPath).SequenceEqual(bytes),"保留当前模型窗口和本地内容，不生成第二套副本："+mode);
     if(parent!=null)Check(File.ReadAllBytes(parentPath).SequenceEqual(parentBytes)&&File.GetAttributes(parentPath)==parentAttributes&&(string)Get(parent,"Configuration")=="Default", "装配上下文保持原字节、属性和原配置："+mode);
     Check(!File.Exists(oldPath)||File.ReadAllText(oldPath)=="other original geometry","原目录文件不被读取为模型或修改："+mode);
     if(mode=="acquire-inplace"||mode=="acquire-occurrence")Check(checkouts==1&&unlocks==1&&!readOnly,"获取编辑权限复用同一窗口，仅解锁选中的模型，不重新打开或下载");
     if(mode.StartsWith("acquire-dependency-"))Check(failure!=null&&unlocks==0&&checkouts==(mode=="acquire-dependency-denied"?1:0),"关联配置等价不放行真实版本、字节冲突或未授权："+mode);
     if(occurrenceDependency!=null)Check((string)Get(occurrenceDependency,"Configuration")=="PA-M32(AD34.5)","获取不改写装配实例配置");
     if(mode=="release-acquire")Check(checkouts==1&&unlocks==1&&!readOnly&&Equals(Get(((IList)Get(owner,"Files"))[0],"VersionId"),Get(source,"VersionId"))&&Equals(Get(((IDictionary)Field(addin,"localEdits"))[Get(source,"DocumentId")],"BaseVersionId"),Get(source,"VersionId")),"LatestEdit发布等价在父装配原基线中获取成功，回调返回新会话供激活后复核，草稿仍保留原版本");
     if(mode=="release-promotion"||mode=="release-owned")Check(Equals(Get(source,"VersionId"),Get(owner,"RootVersionId")),"审批发布等价打开保留原工作基线，不将父清单改写为发布版本");
     if(editablePromotion)Check(mode=="release-owned"||failure!=null&&failure.Message.Contains("获取会话"),"发布等价模型即使尚未修改，也必须核对完整编辑基线及获取会话："+mode);
     if(mode.StartsWith("release-rebind-"))Check(failure!=null&&failure.Message.Contains("绑定发生变化"),"发布核对及激活后同步重核精确绑定，拒绝同字节重绑定："+mode);
     if(mode=="release-config-during-versions")Check(failure!=null&&failure.Message.Contains("配置发生变化"),"版本请求返回后重新核对实际配置");
     if(mode=="release-denied")Check(failure!=null&&failure.Message.Contains("获取权限")&&checkouts==0&&unlocks==0,"审批发布等价不绕过服务器获取授权");
    }
   }
   await UnloadedControlledModelOpenScenario(output);
  }
  finally{bindings.SetValue(null,oldBindings);resolver.SetValue(null,oldResolver);}
 }
}
