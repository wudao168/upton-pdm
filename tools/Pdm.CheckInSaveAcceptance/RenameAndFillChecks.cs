using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Remoting.Messaging;
using System.Windows.Forms;

internal static partial class Program
{
 static void ComponentRenameAndFillScenario(Form host)
 {
  ComponentRenameScenario();
  ModelFillCheck(false);ModelFillCheck(true);PropertyReadFailureCheck();PartialPropertyReadCheck();PartialPropertyCardScenario();
  ProjectIdentityFillCheck();
 }

 static readonly string[] ComponentRenameModes={"loaded","closed","lightweight","suppressed","not-attached","wrong-path",
    "read-only","patterned","held-tree","embedded-unloaded","dirty-child","dirty-hidden","wrong-configuration"};
 static void ComponentRenameScenario()=>RelatedRenameRegressions(ComponentRenameModes);

 static void RelatedRenameRegressions(IEnumerable<string> modes)
 {
  var failures=new List<Exception>();
  foreach(var mode in modes)
  {
   try{RelatedRenameCheck(mode,ComponentRenameModes.Contains(mode));}
   catch(Exception error){failures.Add(new Exception("Related rename "+mode,error));}
  }
  if(failures.Count!=0)throw new AggregateException(failures);
 }

 // The fake document's first line represents its contents. Remaining lines are its
 // persisted native references, including repeated occurrences of the same file.
 static void RelatedRenameCheck(string mode,bool children)
 {
  var type=Type("PdmAddin");var appType=type.GetField("application",Flags).FieldType;
  System.Type Native(string name)=>appType.Assembly.GetType("SolidWorks.Interop.sldworks."+name,true);
  var recoveryField=type.GetField("documentRenameRecoveryDirectory",Flags);var previous=recoveryField.GetValue(null);
  var isolated=Path.Combine(Path.GetTempPath(),"pdm-rename-"+Guid.NewGuid().ToString("N"));
  var folder=Directory.CreateDirectory(Path.Combine(isolated,"models")).FullName;
  var recovery=Path.Combine(isolated,"recovery");
  recoveryField.SetValue(null,recovery);
  try
  {
   var rootPath=Path.Combine(folder,"旧总装.SLDASM");var newRoot=Path.Combine(folder,"QA-总装.SLDASM");
   var first=Path.Combine(folder,"FIRST.SLDPRT");var second=Path.Combine(folder,"SECOND.SLDPRT");
   var drawing=Path.Combine(folder,"不同名工程图.SLDDRW");
   var parent=Path.Combine(Directory.CreateDirectory(Path.Combine(folder,"其他项目")).FullName,"父装配.SLDASM");
   var hasParent=mode.EndsWith("-parent")||mode=="multiple-parents";
   var repeated=mode=="patterned";
   var rootChildren=children&&!repeated?new[]{first,mode=="not-attached"?first:second}:new[]{first,first};
   File.WriteAllLines(rootPath,new[]{"assembly"}.Concat(rootChildren));
   File.WriteAllLines(first,children?new[]{"first"}:new[]{"first",rootPath});
   if(children&&!repeated)File.WriteAllLines(second,new[]{"second"});
   File.WriteAllLines(drawing,new[]{"drawing",children?first:rootPath});
   if(hasParent)File.WriteAllLines(parent,new[]{"parent",rootPath,rootPath});
   if(mode=="multiple-parents")File.WriteAllLines(Path.Combine(folder,"另一父装配.SLDASM"),new[]{"other",rootPath});
   if(mode=="read-only-local-dependent")File.SetAttributes(first,FileAttributes.ReadOnly);
   var original=Directory.GetFiles(folder,"*",SearchOption.AllDirectories).ToDictionary(p=>p,File.ReadAllText);
   object Node(string path,string kind)
   {
    var node=New("CadTreeNode");Set(node,"FullPath",path);Set(node,"FileName",Path.GetFileName(path));
    Set(node,"Kind",Enum.Parse(Type("CadDocumentKind"),kind));Set(node,"Configuration","CONFIG-A");return node;
   }
   var root=Node(rootPath,"Assembly");var rows=(IList)Get(root,"Children");
   rows.Add(Node(first,"Part"));
   if(children)rows.Add(Node(repeated?first:second,"Part"));
   rows.Add(Node(drawing,"Drawing"));
   if(mode=="owned-dependent"){Set(rows[0],"DocumentId",Guid.NewGuid());Set(rows[0],"CheckedOutBy","other-user");}
   if(mode=="pending-dependent")Set(rows[0],"IsRenamePendingSave",true);
   if(mode=="embedded-unloaded")Set(rows[1],"Status",Enum.Parse(Type("CadReferenceStatus"),"Virtual"));
   if(mode=="embedded-virtual")
   {
    var embedded=Node(Path.Combine(folder,"VIRTUAL.SLDPRT"),"Part");
    Set(embedded,"Status",Enum.Parse(Type("CadReferenceStatus"),"Virtual"));rows.Add(embedded);
   }
   var targets=children?(repeated?new[]{first}:new[]{first,second}):new[]{rootPath};
   var nodes=Array.CreateInstance(Type("CadTreeNode"),targets.Length);
   var names=children?targets.Select((_,i)=>"RENAMED-"+i).ToArray():new[]{"QA-总装"};
   var destinations=targets.Select((path,i)=>Path.Combine(folder,names[i]+Path.GetExtension(path))).ToArray();
   for(var i=0;i<targets.Length;i++)nodes.SetValue(!children?root:mode=="held-tree"?Node(targets[i],"Part"):rows[i],i);
   var cwd="original-working-directory";var active=rootPath;
   var windows=new Dictionary<string,object>(StringComparer.OrdinalIgnoreCase);
   var closed=new List<string>();var opened=new List<string>();var replacements=0;var saves=0;
   var pack=new Proxy(Native("PackAndGo"),call=>{
    if(call.MethodName=="set_IncludeDrawings"||call.MethodName=="set_IncludeSuppressed")return null;
    if(call.MethodName=="GetDocumentNames")
    {
     var output=(object[])call.Args.Clone();output[0]=new[]{active,first,drawing};
     return new ReturnMessage(true,output,output.Length,call.LogicalCallContext,call);
    }
    throw new Exception(call.MethodName);
   }).GetTransparentProxy();
   var extension=new Proxy(Native("ModelDocExtension"),call=>{
    if(call.MethodName=="GetPackAndGo")return pack;
    if(call.MethodName=="HasRenamedDocuments")return mode=="pending-native";
    if(call.MethodName=="get_ToolboxPartType")return 0;
    throw new Exception("Unplanned extension call "+call.MethodName);
   }).GetTransparentProxy();
   var configuration=new Proxy(Native("Configuration"),call=>call.MethodName=="get_Name"?"CONFIG-A":throw new Exception(call.MethodName)).GetTransparentProxy();
   var manager=new Proxy(Native("ConfigurationManager"),call=>call.MethodName=="get_ActiveConfiguration"?configuration:throw new Exception(call.MethodName)).GetTransparentProxy();
   object Component(string path)=>new Proxy(Native("Component2"),call=>{
    switch(call.MethodName)
    {
     case "GetModelDoc2":return windows.TryGetValue(path,out var held)?held:null;
     case "GetPathName":return path;
     case "get_ReferencedConfiguration":return mode=="wrong-configuration"&&path==destinations[0]?"CHANGED":"CONFIG-A";
     case "GetSuppression":case "GetSuppression2":return mode=="suppressed"?0:mode=="lightweight"?1:2;
     default:throw new Exception("Unexpected instance operation "+call.MethodName);
    }
   }).GetTransparentProxy();
   object Window(string path,bool visible=true)
   {
    var assemblyModel=path.EndsWith(".SLDASM");
    object Dispatch(IMethodCallMessage call)
    {
     switch(call.MethodName)
     {
      case "GetPathName":return path;
      case "GetTitle":return Path.GetFileName(path);
      case "GetType":return assemblyModel?2:1;
      case "get_Visible":return visible;
      case "get_ConfigurationManager":return manager;
      case "get_Extension":return extension;
      case "IsOpenedReadOnly":return mode=="read-only"&&path==second;
      case "GetSaveFlag":return mode=="dirty-root"&&path==rootPath||mode=="dirty-parent"&&path==parent
       ||mode=="dirty-dependent"&&path==first||(mode=="dirty-child"||mode=="dirty-hidden")&&path==second;
      case "Save3":saves++;throw new Exception("Unexpected automatic save");
      case "GetComponents":return File.ReadAllLines(path).Skip(1).Select(p=>Component(
       mode=="wrong-path"&&p==second?Path.Combine(folder,"other","SECOND.SLDPRT"):p)).ToArray();
      case "GetViews":return Array.Empty<object>(); // AssemblyProxy also supports the drawing interface.
      default:throw new Exception("Unexpected model call "+call.MethodName);
     }
    }
    return windows[path]=assemblyModel?new AssemblyProxy(Native("ModelDoc2"),Dispatch).GetTransparentProxy()
      :new Proxy(Native("ModelDoc2"),Dispatch).GetTransparentProxy();
   }
   Window(rootPath);
   if(mode=="open-parent"||mode=="dirty-parent")Window(parent);
   if(mode=="open-dependent"||mode=="dirty-dependent")Window(first);
   if(mode=="loaded"||mode=="read-only"||mode=="dirty-child"||mode=="dirty-hidden")Window(second,mode!="dirty-hidden");
   var initialWindows=windows.Keys.ToArray();
   string lastOwner=null;
   var app=new Proxy(appType,call=>{
    switch(call.MethodName)
    {
     case "GetCurrentWorkingDirectory":return cwd;
     case "SetCurrentWorkingDirectory":cwd=(string)call.Args[0];return true;
     case "get_ActiveDoc":return active==null?null:windows[active];
     case "GetDocuments":return windows.Values.ToArray();
     case "GetDocumentDependencies2":
      var file=(string)call.Args[0];cwd=Path.GetDirectoryName(file);
      var lines=File.ReadAllLines(file);
      if(mode=="readback-omits-drawing"&&lines[0]=="drawing"&&lines.Contains(newRoot))return Array.Empty<string>();
      return lines.Skip(1).SelectMany(p=>new[]{Path.GetFileName(p),p}).ToArray();
     case "CloseDoc":
      var path=windows.Keys.Single(p=>Path.GetFileName(p)==(string)call.Args[0]);
      closed.Add(path);windows.Remove(path);if(active==path)active=windows.Keys.FirstOrDefault();return null;
     case "ReplaceReferencedDocument":
      var stage=(string)call.Args[0];var oldPath=(string)call.Args[1];var nextPath=(string)call.Args[2];
      if(original.ContainsKey(stage)||!File.Exists(nextPath))throw new Exception("Not a staged replacement");
      var content=File.ReadAllLines(stage);if(!content.Contains(oldPath))throw new Exception("Wrong source path");
      var owner=original.Keys.Single(p=>original[p].StartsWith(content[0]+Environment.NewLine,StringComparison.Ordinal));
      replacements++;
      if(mode=="replace-failure"&&replacements==2)return false;
      if(mode=="concurrent-edit"&&lastOwner!=null)File.WriteAllText(lastOwner,"external user change");
      if(mode=="concurrent-before-write")File.WriteAllText(owner,"external user change");
      lastOwner=owner;
      File.WriteAllLines(stage,content.Select(v=>v==oldPath?nextPath:v));return true;
     case "OpenDoc6":
      var requested=(string)call.Args[0];opened.Add(requested);
      if(mode=="reopen-failure"&&requested==newRoot)throw new InvalidOperationException("模拟复开失败");
      if(!File.Exists(requested)||(string)call.Args[3]!="CONFIG-A")throw new Exception("Incorrect reopen path or configuration");
      active=requested;return Window(active);
     case "ActivateDoc3":
      active=windows.Keys.Single(p=>Path.GetFileName(p)==(string)call.Args[0]);return windows[active];
     default:throw new Exception("Unexpected native operation "+call.MethodName);
    }
   }).GetTransparentProxy();
   var plugin=New("PdmAddin");SetField(plugin,"application",app);SetField(plugin,"currentTree",root);
   Exception rejected=null;
   try
   {
    if(!(bool)type.GetMethod("RunRenameAcceptance",Flags).Invoke(plugin,new object[]{nodes,names,new[]{folder}}))
     throw new Exception("Unexpected cancellation");
   }
   catch(TargetInvocationException error)when(error.InnerException is IOException||error.InnerException is InvalidOperationException){rejected=error.InnerException;}
   var success=new[]{"context-and-drawing","embedded-virtual","open-dependent","closed-parent","open-parent",
    "loaded","closed","lightweight","suppressed","patterned","held-tree"}.Contains(mode);
   var failedAfterWrite=new[]{"replace-failure","reopen-failure","readback-omits-drawing","concurrent-edit","concurrent-before-write","wrong-configuration"}.Contains(mode);
   if(success!=(rejected==null)||saves!=0||cwd!="original-working-directory"||(int)Field(plugin,"draftSnapshotInProgress")!=0)
    throw new Exception("Incorrect related rename result "+mode,rejected);
   if(mode.StartsWith("dirty-")&&!rejected.Message.Contains("未保存"))
    throw new Exception("Unsaved document was rejected for an unrelated reason "+mode,rejected);
   string Final(string path){var index=Array.IndexOf(targets,path);return success&&index>=0?destinations[index]:path;}
   if(success)
   {
    foreach(var pair in original)
    {
     var expected=pair.Value;
     for(var i=0;i<targets.Length;i++)expected=expected.Replace(targets[i],destinations[i]);
     if(File.ReadAllText(Final(pair.Key))!=expected)throw new Exception("Lost content or reference "+pair.Key);
    }
    if(targets.Any(File.Exists)||replacements==0||closed.Count==0||opened.Count==0)throw new Exception("Incomplete persisted rename "+mode);
    foreach(var row in rows.Cast<object>().Prepend(root))
     if(targets.Contains((string)Get(row,"FullPath"))||(bool)Get(row,"IsRenamePendingSave"))throw new Exception("Tree retained a pending rename");
   }
   else if(mode.StartsWith("concurrent-"))
   {
    if(!original.Keys.Any(p=>File.Exists(p)&&File.ReadAllText(p)=="external user change"))throw new Exception("Concurrent change was lost");
    if(mode=="concurrent-before-write"&&(File.Exists(newRoot)||!File.Exists(rootPath)||File.ReadAllText(rootPath)!=original[rootPath]))
     throw new Exception("Prior rename not reverted after a concurrent edit",rejected);
   }
   else
   {
    if(original.Any(p=>!File.Exists(p.Key)||File.ReadAllText(p.Key)!=p.Value)||destinations.Any(File.Exists))
     throw new Exception("Partial rename "+mode,rejected);
    if(!failedAfterWrite&&(closed.Count!=0||opened.Count!=0||replacements!=0))throw new Exception("Preflight modified windows or files "+mode,rejected);
   }
   if(mode!="concurrent-edit"&&(active!=Final(rootPath)||!new HashSet<string>(initialWindows.Select(Final)).SetEquals(windows.Keys)))
    throw new Exception("Window restoration failed "+mode,rejected);
   if(mode=="read-only-local-dependent"&&(File.GetAttributes(first)&FileAttributes.ReadOnly)==0)throw new Exception("Read-only flag changed");
   if(failedAfterWrite!=(Directory.Exists(recovery)&&Directory.EnumerateFiles(recovery,"rename.json",SearchOption.AllDirectories).Any()))
    throw new Exception("Unexpected recovery state "+mode,rejected);
   Console.WriteLine("PASS: related rename "+mode);
  }
  finally
  {
   recoveryField.SetValue(null,previous);
   foreach(var file in Directory.GetFiles(isolated,"*",SearchOption.AllDirectories))File.SetAttributes(file,FileAttributes.Normal);
   Directory.Delete(isolated,true);
  }
 }

 static object RenamePropertyItem(object node,Dictionary<string,string> values) => New("BatchPropertyEditItem",New("BatchOperationItem",node,1),"","","默认",values,new Dictionary<string,string>(),values.Keys.ToArray(),"","");

 static void ProjectIdentityFillCheck()
 {
  var folder=Path.Combine(Path.GetTempPath(),"pdm-project-column-fill-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(folder);
  var cardPath=Path.Combine(folder,"identity.prtprp");
  File.WriteAllText(cardPath,"<Root><Control PropName=\"项目号\" Label=\"项目号\" ApplyTo=\"Config\"/><Control PropName=\"项目名称\" Label=\"项目名称\"/><Control PropName=\"材料\" Label=\"材料\"/></Root>");
  var template=Type("NativePropertyCardTemplate").GetMethod("Load",Flags).Invoke(null,new object[]{cardPath});
  var list=Array.CreateInstance(Type("BatchPropertyEditItem"),3);object model=null;
  for(var i=0;i<3;i++)
  {
   var node=New("CadTreeNode");Set(node,"FileName",i==2?"ROOT.SLDDRW":i==0?"ROOT.SLDPRT":"UNCHECKED.SLDPRT");Set(node,"FullPath",Path.Combine(folder,(string)Get(node,"FileName")));Set(node,"Kind",Enum.ToObject(Type("CadDocumentKind"),i==2?2:1));Set(node,"DocumentId",Guid.NewGuid());
   if(i==0)model=node;if(i==2)Set(node,"RelatedModelDocumentId",Get(model,"DocumentId"));
   File.WriteAllText((string)Get(node,"FullPath"),"unchanged CAD bytes");
   var item=New("BatchPropertyEditItem",New("BatchOperationItem",node,1),"P-ORIGINAL","原项目","默认",new Dictionary<string,string>(),new Dictionary<string,string>(),new string[0],"P-ORIGINAL","原项目");
   if(i==0)Type("BatchPropertyEditItem").GetMethod("SetActivePropertyCard",Flags).Invoke(item,new[]{template});
   if((bool)Get(item,"HasChanges"))throw new Exception("选择属性卡不应把原项目字段误判为空值变更");
   Set(item,"Selected",i==0);list.SetValue(item,i);
  }
  using(var dialog=(Form)New("BatchPropertyEditDialog",list,Array.CreateInstance(Type("PropertyWritebackPreviewItem"),0),0,Enum.ToObject(Type("PropertyOperationMode"),0),null,null,null,null,null,null,null,null,IntPtr.Zero))
  {
   var property=(ComboBox)Field(dialog,"fillProperty");var value=(TextBox)Field(dialog,"fillValue");
   if(!property.Items.Contains("项目号")||!property.Items.Contains("项目名称"))throw new Exception("整列填充缺少项目字段");
   var fill=Type("BatchPropertyEditDialog").GetMethod("FillSelectedRows",Flags);
   void FillProjectIdentity()
   {
    property.SelectedItem="项目号";value.Text="P700017-2";fill.Invoke(dialog,null);
    property.SelectedItem="项目名称";value.Text="自动上料单元";fill.Invoke(dialog,null);
   }
   FillProjectIdentity();
   var drawing=list.GetValue(2);
   if((string)Get(drawing,"ProjectNumber")!="P-ORIGINAL"||(string)Get(drawing,"ProjectName")!="原项目"||(bool)Get(drawing,"HasChanges"))
    throw new Exception("填写模型的项目身份时，未勾选配图应保留自己的项目字段");
   Set(drawing,"Selected",true);
   FillProjectIdentity();
   foreach(var i in new[]{0,2})
   {
    var item=list.GetValue(i);
    if((string)Get(item,"ProjectNumber")!="P700017-2"||(string)Get(item,"ProjectName")!="自动上料单元")throw new Exception("项目整列填充未更新实际绑定字段或关联工程图");
    var changes=((IEnumerable)Type("BatchPropertyEditItem").GetMethod("ChangedProperties",Flags).Invoke(item,null)).Cast<object>().ToArray();
    var pairs=changes.ToDictionary(x=>(string)Get(x,"Key"),x=>(string)Get(x,"Value"));
    if(pairs["项目号"]!="P700017-2"||pairs["项目名称"]!="自动上料单元")throw new Exception("项目字段未进入批量写入变更列表");
    Type("BatchPropertyEditItem").GetMethod("AcceptChanges",Flags).Invoke(item,null);
    if((bool)Get(item,"HasChanges"))throw new Exception("写入确认后仍残留项目字段变更");
   }
   var untouched=list.GetValue(1);if((string)Get(untouched,"ProjectNumber")!="P-ORIGINAL"||(string)Get(untouched,"ProjectName")!="原项目"||(bool)Get(untouched,"HasChanges"))throw new Exception("修改了未勾选图档的项目字段");
   var scope=(string)Type("BatchPropertyEditItem").GetMethod("PropertyScope",Flags).Invoke(list.GetValue(0),new object[]{"项目号"});if(scope!="配置:默认")throw new Exception("项目号配置属性范围丢失");
   if(Directory.GetFiles(folder,"*.SLD*").Any(path=>File.ReadAllText(path)!="unchanged CAD bytes"))throw new Exception("整列填充预览未经批量写入就改动原图档");
   foreach(var item in list)Set(item,"Selected",false);Type("BatchPropertyEditDialog").GetMethod("RefreshFillPropertyOptions",Flags).Invoke(dialog,null);if(property.Items.Count!=0)throw new Exception("未勾选图档时仍保留填充选项");
  }
  Console.WriteLine("PASS: 项目身份按勾选行填充，关联工程图保留原值直至明确勾选，配置范围和写入变更列表通过");
 }

 static void ModelFillCheck(bool conflictingSameName)
 {
  var folder=Path.Combine(Path.GetTempPath(),"pdm-model-fill-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(folder);
  var values=new[]{new Dictionary<string,string>{{"文档名称","已读取型号"}},new Dictionary<string,string>(),new Dictionary<string,string>(),new Dictionary<string,string>(),new Dictionary<string,string>()};
  var names=new[]{"FIRST.SLDPRT","LM30UU.SLDPRT","不勾选.SLDPRT","按钮（黄色）.SLDPRT",conflictingSameName?"LM30UU.SLDDRW":"不同名工程图.SLDDRW"};
  var items=Array.CreateInstance(Type("BatchPropertyEditItem"),names.Length);object first=null;
  for(var index=0;index<names.Length;index++)
  {
   var node=New("CadTreeNode");Set(node,"FileName",names[index]);Set(node,"FullPath",Path.Combine(folder,names[index]));Set(node,"Kind",Enum.ToObject(Type("CadDocumentKind"),index>=4?2:1));Set(node,"DocumentId",Guid.NewGuid());
   File.WriteAllText((string)Get(node,"FullPath"),"saved original");
   if(index==0)first=node;if(index==4)Set(node,"RelatedModelDocumentId",Get(first,"DocumentId"));
   var item=RenamePropertyItem(node,values[index]);if(index==2)Set(item,"Selected",false);items.SetValue(item,index);
  }
  using(var dialog=(Form)New("BatchPropertyEditDialog",items,Array.CreateInstance(Type("PropertyWritebackPreviewItem"),0),0,Enum.ToObject(Type("PropertyOperationMode"),0),null,null,null,null,null,null,null,null,IntPtr.Zero))
  {
   Type("BatchPropertyEditDialog").GetMethod("FillDocumentNameForSelectedRows",Flags).Invoke(dialog,new object[]{"型号"});
   var expected=new[]{"已读取型号","LM30UU","","按钮（黄色）","已读取型号"};
   for(var index=0;index<items.Length;index++)if((string)Get(items.GetValue(index),"Model")!=expected[index])throw new Exception("Model fill skipped or changed row "+index);
   var label=(Label)Field(dialog,"plmSyncStatus");if(!label.Text.Contains("已填充 4")||!label.Text.Contains("未填充 0"))throw new Exception("Fill result was not counted accurately");
   if(Directory.GetFiles(folder).Any(path=>File.ReadAllText(path)!="saved original"))throw new Exception("Preview fill saved files without batch write");
  }
  Console.WriteLine("PASS: model fill covers missing document properties, unchecked rows and exact linked drawings without saving preview values "+conflictingSameName);
 }

 static void PropertyReadFailureCheck()
 {
  var appType=Type("PdmAddin").GetField("application",Flags).FieldType;var interop=appType.Assembly;
  foreach(var failed in new[]{false,true})
  {
   var path=Path.Combine(Path.GetTempPath(),"pdm-property-read-"+Guid.NewGuid().ToString("N")+".SLDPRT");File.WriteAllText(path,"original file");
   var manager=new Proxy(interop.GetType("SolidWorks.Interop.sldworks.CustomPropertyManager",true),call=>
   {if(call.MethodName=="GetNames"){if(failed)throw new IOException("fixture read failed");return null;}if(call.MethodName=="get_Count")return 0;throw new Exception(call.MethodName);}).GetTransparentProxy();
   var extension=new Proxy(interop.GetType("SolidWorks.Interop.sldworks.ModelDocExtension",true),call=>call.MethodName=="get_CustomPropertyManager"?manager:throw new Exception(call.MethodName)).GetTransparentProxy();
   var model=new Proxy(interop.GetType("SolidWorks.Interop.sldworks.ModelDoc2",true),call=>call.MethodName=="GetPathName"?path:call.MethodName=="get_Extension"?extension:throw new Exception("Unexpected model write "+call.MethodName)).GetTransparentProxy();
   var app=new Proxy(appType,call=>call.MethodName=="GetDocuments"?new[]{model}:throw new Exception(call.MethodName)).GetTransparentProxy();
   var node=New("CadTreeNode");Set(node,"FullPath",path);Set(node,"FileName",Path.GetFileName(path));Set(node,"Kind",Enum.ToObject(Type("CadDocumentKind"),1));Set(node,"Configuration","默认");
   var plugin=New("PdmAddin");SetField(plugin,"application",app);
   var result=(IDictionary)Type("PdmAddin").GetMethod("ReadBatchPropertyValues",Flags).Invoke(plugin,new object[]{node,new HashSet<string>()});
   if((result==null)!=failed || result!=null&&result.Count!=0 || File.ReadAllText(path)!="original file")throw new Exception("Read failure treated as an empty set or changed source");
   Console.WriteLine("PASS: unreadable property scope is skipped without being treated as empty; other files may continue "+failed);
  }
 }
 static void PartialPropertyReadCheck()
 {
  var interop=Type("PdmAddin").GetField("application",Flags).FieldType.Assembly;
  var manager=new Proxy(interop.GetType("SolidWorks.Interop.sldworks.CustomPropertyManager",true),call=>{
   if(call.MethodName=="get_Count")return 2;
   if(call.MethodName=="GetNames")return new[]{"名称","材料"};
   if(call.MethodName=="Get6"){
    if((string)call.Args[0]=="材料")throw new IOException("field unreadable");
    return new ReturnMessage(2,new object[]{"名称",true,"原名称","原名称",true,false},6,call.LogicalCallContext,call);
   }
   throw new Exception("Unexpected property write: "+call.MethodName);
  }).GetTransparentProxy();
  var extension=new Proxy(interop.GetType("SolidWorks.Interop.sldworks.ModelDocExtension",true),call=>call.MethodName=="get_CustomPropertyManager"?manager:throw new Exception(call.MethodName)).GetTransparentProxy();
  var model=new Proxy(interop.GetType("SolidWorks.Interop.sldworks.IModelDoc2",true),call=>call.MethodName=="get_Extension"?extension:throw new Exception(call.MethodName)).GetTransparentProxy();
  var unread=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
  var values=(IReadOnlyDictionary<string,string>)Type("PdmAddin").GetMethod("ReadEditableProperties",Flags).Invoke(null,new object[]{model,"",false,unread});
  if(values.Count!=1||values["全局/名称"]!="原名称"||!unread.Contains("材料"))throw new Exception("Unread field became empty or suppressed a readable field");
  Console.WriteLine("PASS: partial property failure preserves unread field and retains readable fields without model writes");
 }
}
