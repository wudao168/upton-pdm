using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using Rules=Upton.Pdm.SolidWorks.Drawing.DrawingAnnotationRules;

namespace Upton.Pdm.SolidWorks.Drawing;

// RV04～RV16 仅保存本任务窗格已经读取的值，不持有 COM 引用，不打开同目录其他文件。
internal sealed class DrawingChangeHistory
{
    internal sealed class Snapshot
    {
        internal string Drawing,Model,Config;
        internal readonly Dictionary<string,string> Features=new();
        internal readonly Dictionary<string,(string Label,string Text,string Control,double Value,string Parameter)> Dimensions=new();
        internal readonly HashSet<string> Ambiguous=new();
        internal readonly Dictionary<int,HashSet<string>> Openings=new();
        internal bool FeaturesComplete=true;
        internal bool InspectionComplete;
        internal DrawingInspection.Mark[] Inspections=Array.Empty<DrawingInspection.Mark>();
        internal string[] InspectionRequirements=Array.Empty<string>();
        internal int Batch;
    }

    private const int HistoryLimit=64;
    private readonly List<Snapshot> recent=new();
    private string scope;
    private int batch;

    internal void Begin(string account)
    {
        if(string.IsNullOrWhiteSpace(account?.Replace("\0","")) || account!=scope) recent.Clear();
        scope=account;
        batch++;
    }

    private static bool SamePart(Snapshot a,Snapshot b)=>
        StringComparer.OrdinalIgnoreCase.Equals(a.Model,b.Model) &&
        StringComparer.OrdinalIgnoreCase.Equals(a.Config,b.Config);

    internal void Record(Snapshot current,string output,string preferred,List<string> findings,string account)
    {
        if(current==null || scope!=account) return;
        current.Drawing=output;
        current.Batch=batch;
        // 先按原文件或另存时的明确来源匹配。批内只比较已选且唯一的同模型、同配置图纸。
        var previous=recent.LastOrDefault(p=>SamePart(p,current) &&
            StringComparer.OrdinalIgnoreCase.Equals(p.Drawing,output));
        if(previous==null && preferred!=null)
            previous=recent.LastOrDefault(p=>SamePart(p,current) &&
                StringComparer.OrdinalIgnoreCase.Equals(p.Drawing,preferred));
        if(previous==null && preferred==null)
        {
            var selected=recent.Where(p=>p.Batch==batch && SamePart(p,current)).Take(2).ToArray();
            if(selected.Length==1) previous=selected[0];
            if(selected.Length>1) findings.Add("RV15 同一模型配置有多个候选对照图，请指定需要核对的两张图。");
        }
        if(previous!=null) Compare(previous,current,findings);
        else if(preferred!=null && !StringComparer.OrdinalIgnoreCase.Equals(preferred,output))
            findings.Add("RV15 未取得同名原图的可靠对照记录，已保留原图，请核对人工标注及设计差异。");
        recent.RemoveAll(p=>StringComparer.OrdinalIgnoreCase.Equals(p.Drawing,output));
        recent.Add(current);
        if(recent.Count>HistoryLimit) recent.RemoveAt(0);
    }

    private static void Compare(Snapshot old,Snapshot now,List<string> findings)
    {
        string file=Path.GetFileName(old.Drawing);
        void Change(string text)=>findings.Add("RV15 设计差异 · 对照「"+file+"」 · "+text);
        // 同路径替换实体或重建特征树的情况下，不将完全无法对应的两个模型解释成全部删除、全部新增。
        if(!old.Features.Keys.Any(now.Features.ContainsKey) && !old.Dimensions.Keys.Any(now.Dimensions.ContainsKey))
        {
            findings.Add("RV04 与「"+file+"」未核实共同实体或特征，保留本图检查结果，请人工核对版本。");
            return;
        }
        CompareInspections(old,now,file,findings);
        if(old.FeaturesComplete && now.FeaturesComplete)
        {
            foreach(var item in now.Features.Where(f=>!old.Features.ContainsKey(f.Key)))
                Change("RV05 新增或解除压缩的特征「"+item.Value+"」，请核对本件完整标注。");
            foreach(var item in old.Features.Where(f=>!now.Features.ContainsKey(f.Key)))
                Change("RV06 已删除、压缩或重建的特征「"+item.Value+"」，请核对原尺寸、引线及派生视图。");
        }
        else findings.Add("RV04 特征清单读取不完整，未据此判定特征增删。");
        foreach(var pair in now.Openings)
        {
            if(!old.Openings.TryGetValue(pair.Key,out var before) || before.SetEquals(pair.Value)) continue;
            Change("RV08 同方向投影的孔口位置或口径集合发生变化（"+before.Count+" → "+pair.Value.Count+
                "），请核对孔组数量、规格、节圆和首孔方向。");
        }
        if(old.Ambiguous.Count>0 || now.Ambiguous.Count>0)
            findings.Add("RV04 对照「"+file+"」存在同一实体和方向的多重标注，已排除不唯一的比较项，请核对标注范围。");
        foreach(var pair in now.Dimensions)
        {
            var d=pair.Value;
            if(!old.Dimensions.TryGetValue(pair.Key,out var prior))
            {
                if(!old.Ambiguous.Contains(pair.Key)) Change(d.Label+" 新出现的关联标注「"+d.Text+"」。");
                continue;
            }
            if(prior.Parameter!=null && d.Parameter!=null &&
                !string.Equals(prior.Parameter,d.Parameter,StringComparison.OrdinalIgnoreCase))
                Change("RV07 "+d.Label+" 同一实体的关联参数由「"+prior.Parameter+"」变为「"+d.Parameter+"」，请核对重命名或改标。");
            if(prior.Control!=null && d.Control!=null && prior.Control!=d.Control)
            {
                // ToleranceCode 的竖线之后仅为主副单位显示精度。
                if(prior.Control.Split('|')[0]==d.Control.Split('|')[0])
                    findings.Add("RV07 显示精度变化 · 对照「"+file+"」 · "+d.Label+" 请核对显示位数及模板。");
                else
                    findings.Add("RV11 公差差异 · 对照「"+file+"」 · "+d.Label+" 公差或配合设置变化，请核对设计要求，已保留原值。");
            }
            if(Math.Abs(d.Value-prior.Value)>1e-9)
                Change("RV07 "+d.Label+" 原生读数变化，显示「"+prior.Text+"」→「"+d.Text+"」。");
            else if(d.Text!=prior.Text)
                findings.Add("RV07 显示文字变化 · 对照「"+file+"」 · "+d.Label+"「"+prior.Text+"」→「"+d.Text+"」，请核对显示内容。");
        }
        foreach(var pair in old.Dimensions)
            if(!now.Dimensions.ContainsKey(pair.Key) && !now.Ambiguous.Contains(pair.Key))
                Change("原标注「"+pair.Value.Text+"」在本次未匹配，请核对删除、改标或失联情况。");
    }
    private static void CompareInspections(Snapshot old,Snapshot now,string file,List<string> findings)
    {
        if(!old.InspectionComplete || !now.InspectionComplete ||
            old.Inspections.Length+now.Inspections.Length+old.InspectionRequirements.Length+now.InspectionRequirements.Length==0) return;
        var checkedBefore=old.Inspections.Where(m=>m.Valid && m.Printed && m.Key!=null).ToLookup(m=>m.Key);
        var checkedNow=now.Inspections.Where(m=>m.Valid && m.Printed && m.Key!=null).ToLookup(m=>m.Key);
        void Difference(string value)=>findings.Add("检验改版复核 · 对照「"+file+"」 · "+value);
        foreach(var group in checkedBefore)
        {
            var prior=group.ToArray();
            var current=checkedNow[group.Key].ToArray();
            if(prior.Length!=1 || current.Length>1) continue;
            var first=prior[0];
            if(current.Length==0)
            {
                Difference(first.Label+" 在现图未找到同实体的检验项，请核对是否已变更、失联或隐藏。");
                continue;
            }
            var last=current[0];
            if(first.Flags!=last.Flags || !first.Numbers.SequenceEqual(last.Numbers,StringComparer.OrdinalIgnoreCase))
                Difference(first.Label+" 的检验编号或标识已变化，请核对「"+last.Label+"」。");
            if(first.Control!=null && last.Control!=null && first.Control!=last.Control ||
                !double.IsNaN(first.Value) && !double.IsNaN(last.Value) && !DrawingInspection.SameValue(first.Value,last.Value))
                Difference(last.Label+" 的尺寸读数、公差或配合已变化，请核对原检验要求。");
        }
        foreach(var group in checkedNow)
            if(!checkedBefore.Contains(group.Key) && group.Count()==1)
                Difference(group.First().Label+" 是现图中新增的可关联检验项，请核对检验范围。");
        if(!old.InspectionRequirements.SequenceEqual(now.InspectionRequirements,StringComparer.Ordinal))
            Difference("检验说明、测量基准、方法或适用实体有变化，请核对两个版本的原始要求。");
    }

}

internal sealed partial class DrawingDimensioner
{
    // 复用已完成的图面读数及可见实体证据。图纸的观察方向和位置不作为实体身份。
    internal static DrawingChangeHistory.Snapshot CaptureChanges(DrawingReadback data,List<string> findings,CancellationToken stop)
    {
        try
        {
            var views=data.Views.Where(v=>!data.UnverifiedDerived.Contains(v) && !v.IsFlatPatternView() &&
                v.ReferencedDocument!=null).ToArray();
            if(views.Length==0 || views[0].ReferencedDocument is not IModelDoc2 model || model is not IPartDoc) return null;
            var config=views[0].ReferencedConfiguration;
            string path=model.GetPathName();
            if(!Path.IsPathRooted(path) || string.IsNullOrWhiteSpace(config) ||
                !string.Equals(model.ConfigurationManager.ActiveConfiguration?.Name,config,StringComparison.OrdinalIgnoreCase) ||
                views.Any(v=>!Equals(v.ReferencedDocument,model) || v.ReferencedConfiguration!=config)) return null;
            var result=new DrawingChangeHistory.Snapshot{Model=path,Config=config};
            var inspectionScope=path+"|"+config;
            result.InspectionComplete=data.CompleteInspectionScopes.Contains(inspectionScope);
            if(data.Inspections.TryGetValue(inspectionScope,out var inspections)) result.Inspections=inspections;
            if(data.InspectionRequirements.TryGetValue(inspectionScope,out var requirements)) result.InspectionRequirements=requirements;
            var identities=new Dictionary<object,string>();
            var extension=model.Extension;
            string Id(object obj)
            {
                if(!identities.TryGetValue(obj,out var value))
                {
                    var bytes=extension.GetPersistReference3(obj) as byte[];
                    identities[obj]=value=bytes?.Length>0?Convert.ToBase64String(bytes):null;
                }
                return value;
            }
            var features=data.ModelFeatures(model);
            result.FeaturesComplete=features.Length>0;
            foreach(var f in features)
            {
                stop.ThrowIfCancellationRequested();
                var type=f.GetTypeName2();
                if(type is not ("Boss" or "BossThin" or "Extrusion" or "Cut" or "CutThin" or "CutExtrude" or
                    "HoleWzd" or "Hole" or "Fillet" or "Chamfer" or "LPattern" or "CirPattern" or "MirrorPattern" or
                    "Revolution" or "RevCut" or "Sweep" or "SweepCut" or "Thread" or "Imported" or "BaseBody")) continue;
                if(f.IsSuppressed()) continue;
                var id=Id(f);
                if(id==null) { result.FeaturesComplete=false; continue; }
                result.Features[type+"|"+id]=f.Name;
            }
            foreach(var view in views)
            {
                stop.ThrowIfCancellationRequested();
                var name=data.ViewName(view);
                var transform=view.ModelToViewTransform?.ArrayData as double[];
                var normal=Rules.ViewAxis(transform,2);
                if(normal!=0 && data.RevisionOpenings.TryGetValue(view,out var ports))
                {
                    if(!result.Openings.TryGetValue(normal,out var entries)) result.Openings[normal]=entries=new();
                    entries.UnionWith(ports);
                }
                foreach(var d in data.Dimensions(view))
                {
                    if(!data.ViewOnPaper(view) || data.Annotation(d) is not IAnnotation note || !data.OnPaper(note) || note.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden ||
                        data.Dangling(note) || data.Overridden(d) || !data.FullTexts.TryGetValue(d,out var raw) ||
                        string.IsNullOrWhiteSpace(raw)) continue;
                    var call=data.Callout(d);
                    if(!call && (!d.ShowDimensionValue || ReferenceOnly(d,data))) continue;
                    var kind=data.Kind(d);
                    var attached=data.Attached(note);
                    if(attached.Length==0 || attached.Any(a=>a is not (IEdge or IFace2 or IVertex))) continue;
                    var refs=attached.Select(Id).ToArray();
                    if(refs.Any(string.IsNullOrEmpty)) continue;
                    int direction=kind is swDimensionType_e.swHorLinearDimension or swDimensionType_e.swHorOrdinateDimension ?
                        Math.Abs(Rules.ViewAxis(transform,0)):kind is swDimensionType_e.swVertLinearDimension or swDimensionType_e.swVertOrdinateDimension ?
                        Math.Abs(Rules.ViewAxis(transform,1)):0;
                    var key=(int)kind+"|"+direction+"|"+string.Join(",",refs.OrderBy(r=>r,StringComparer.Ordinal));
                    if(result.Ambiguous.Contains(key)) continue;
                    if(result.Dimensions.ContainsKey(key))
                    {
                        result.Dimensions.Remove(key);
                        result.Ambiguous.Add(key);
                        continue;
                    }
                    var text=Regex.Replace(raw.Trim(),@"\s+"," ");
                    var parameter=call || IsOrdinateType(kind)?null:data.Parameter(d);
                    var control=call || parameter!=null?ToleranceCode(d,call,parameter):null;
                    var label=name+" · "+data.SelectionName(d);
                    if(data.Historical && !call && parameter!=null && control!=null && Rules.ToleranceInk(text) &&
                        Rules.ReadbackKey(data.SelectionName(d),name,out var bound)!=null && bound)
                    {
                        if(control=="")
                            findings.Add("RV11 公差差异 · "+label+" 显示含公差或配合，关联参数未读到单项公差，保留原值，请核对设计。");
                        else if(parameter.Tolerance is IDimensionTolerance tolerance && HasFit(tolerance.Type))
                        {
                            var match=Regex.Match(text,@"(?:\d|[Ø⌀])\s*(?<fit>(?:JS|js|[A-HJ-KM-NP-Z]|[a-hj-km-np-z])(?:01|1[0-8]|\d))(?!\d)");
                            var holeFit=tolerance.GetHoleFitValue();
                            var shaftFit=tolerance.GetShaftFitValue();
                            var fit=match.Groups["fit"].Value;
                            if(match.Success && (!string.IsNullOrWhiteSpace(holeFit) || !string.IsNullOrWhiteSpace(shaftFit)) &&
                                fit!=holeFit && fit!=shaftFit)
                                findings.Add("RV11 公差差异 · "+label+" 显示配合「"+fit+"」与模型配合带不一致，保留原值，请核对设计。");
                        }
                    }
                    // 实体持久引用和测量方向先匹配。参数名仅供比较，不用它合并两个对象。
                    var modelParameter=parameter!=null && Rules.ReadbackKey(data.SelectionName(d),name,out var owner)!=null && owner
                        ? parameter.FullName : null;
                    var reading=call?double.NaN:data.Value(d);
                    if(!call && (double.IsNaN(reading) || double.IsInfinity(reading) ||
                        IsOrdinateType(kind) && !data.CheckedOrdinates.ContainsKey(d)))
                    {
                        result.Ambiguous.Add(key);
                        continue;
                    }
                    result.Dimensions[key]=(label,text,control,reading,modelParameter);
                }
            }
            return result;
        }
        catch(COMException ex) when(!Rules.IsDraftDisconnect(ex.ErrorCode))
        {
            PluginDiagnosticLog.Record("设计变更证据",ex.ToString());
            findings.Add("RV04 未完整读取变更对照依据，已保留本次各项检查结论，请人工核对差异。");
            return null;
        }
    }
}
