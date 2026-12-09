using System;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;

internal static partial class Program
{
 static void OwnedReferenceResolutionScenario(string output)
 {
  void Check(bool value,string text){if(!value)throw new Exception(text);Console.WriteLine("PASS: "+text);}
  foreach(var mode in new[]{"complete","dirty","preexisting","active","active-resumes","stale-command","stale-without-idle",
   "missing-post","later-load","foreign-load","wrong-model","changed-host","blocked-host","native-failed","already-resolved"})
  {
   var f=new SavedInsertionFixture(Path.Combine(output,mode));
   var interop=Type("PdmAddin").GetField("application",Flags).FieldType.Assembly;
   var calls=0;var initial=mode=="already-resolved"?2:1;
   var component=new Proxy(interop.GetType("SolidWorks.Interop.sldworks.Component2",true),call=>
   {
    if(call.MethodName=="GetPathName")return f.OtherPath;
    if(call.MethodName=="GetSuppression")return initial;
    if(call.MethodName=="GetModelDoc2")return mode=="wrong-model"?f.Owner:f.Other;
    if(call.MethodName=="SetSuppression2"){
     calls++;if(Convert.ToInt32(call.Args[0])!=3)throw new Exception("禁止递归解析全装配");
     Check(!f.UiActive,"原生命令实际结束后才解析候选组件");
     f.Begin(mode=="foreign-load"?"无关加载.SLDPRT":Path.GetFileName(f.OtherPath));initial=2;
     if(mode=="native-failed")throw new InvalidOperationException("模拟原生解析失败");
     if(mode=="later-load")f.OnCommandRead=()=>f.Begin("另一次加载.SLDPRT");
     if(mode!="missing-post"&&mode!="later-load"&&mode!="foreign-load")
      TreeCall(f.Plugin,"OnFileOpened",f.OtherPath);
     return 2;
    }
    throw new Exception("禁止其他原生操作："+call.MethodName);
   }).GetTransparentProxy();
   if(mode=="preexisting")f.Begin();
   if(mode=="active"||mode=="active-resumes")f.UiActive=true;
   if(mode=="dirty")f.Dirty=true;
   if(mode=="changed-host")f.Active=f.Other;
   if(mode=="blocked-host")f.HostBlocked=true;
   if(mode=="stale-command"||mode=="stale-without-idle")SetField(f.Plugin,"nativeUiCommandId",38);
   var owner=New("CadTreeNode");Set(owner,"FullPath",f.OtherPath);Set(owner,"FileName",Path.GetFileName(f.OtherPath));
   using var cancel=new CancellationTokenSource();
   if(mode=="active"||mode=="preexisting"||mode=="stale-without-idle"||mode=="blocked-host")cancel.CancelAfter(250);
   var resolution=(Task)Type("PdmAddin").GetMethod("ResolveReferenceComponentAsync",Flags).Invoke(f.Plugin,
    new object[]{component,owner,f.Owner,f.OwnerPath,cancel.Token});
   var evidence=Task.Run(async ()=>
   {
    if(mode!="stale-command"&&mode!="active-resumes"&&mode!="missing-post"&&mode!="later-load")return;
    for(int idle=1;idle<=8&&!resolution.IsCompleted;idle++)
    {
     await Task.Delay(90);
     if(mode=="active-resumes"&&idle==3)f.UiActive=false;
     if(mode=="stale-command"&&idle==2)f.OwnerStamp++;
     if((int)Field(f.Plugin,"nativeFileOpenInProgress")!=0)
      SetField(f.Plugin,"pendingOpenIdleEpoch",Field(f.Plugin,"nativeLoadEpoch"));
     SetField(f.Plugin,"nativeIdleSequence",idle);
    }
   });
   Exception failure=null;try{resolution.GetAwaiter().GetResult();}catch(Exception error){failure=error;}
   evidence.GetAwaiter().GetResult();
   var success=mode=="complete"||mode=="dirty"||mode=="already-resolved"||mode=="stale-command"
    ||mode=="active-resumes"||mode=="missing-post";
   Check((failure==null)==success,mode+"：解析结果与保护条件一致"+(success&&failure!=null?"，异常："+failure.Message:""));
   Check((int)Field(f.Plugin,"ownedReferenceResolutionDepth")==0&&(int)Field(f.Plugin,"refreshSuppressionDepth")==0,mode+"：操作计数始终释放");
   if(success)Check((int)Field(f.Plugin,"nativeFileOpenInProgress")==0,mode+"：仅在本次解析完成证据充分时结束加载标记");
   else if(mode=="preexisting"||mode=="later-load"||mode=="foreign-load"||mode=="native-failed")
    Check((int)Field(f.Plugin,"nativeFileOpenInProgress")==1,mode+"：异常或新加载仍保留保护");
   if(mode=="preexisting"||mode=="active"||mode=="already-resolved"||mode=="stale-without-idle"||mode=="changed-host"||mode=="blocked-host")
    Check(calls==0,mode+"：没有不必要的解析调用");
   if(mode=="stale-command")Check((int)Field(f.Plugin,"nativeUiCommandId")==0,"宿主变化后重新确认，残留命令清除后继续当前候选");
   if(mode=="stale-without-idle")Check((int)Field(f.Plugin,"nativeUiCommandId")==38,"缺少真实空闲通知仍保留记录");
   if(mode=="dirty")Check(f.Dirty,"原有未保存状态不被清除");
  }
 }
}
