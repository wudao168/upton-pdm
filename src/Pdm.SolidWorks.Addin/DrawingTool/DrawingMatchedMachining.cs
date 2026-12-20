using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using Rules=Upton.Pdm.SolidWorks.Drawing.DrawingAnnotationRules;

namespace Upton.Pdm.SolidWorks.Drawing;

internal sealed partial class DrawingGeometricControls
{
    private sealed class MatchedRequirement
    {
        internal string Text,Field,Binding,View;
        internal string Clause=>string.IsNullOrEmpty(Field)?Text:Field+" "+Text;
    }

    // 模型快照只持有要求原文及持久引用，复开后用当前图档重新核对。
    private readonly List<MatchedRequirement> matchedRequirements=new();

    private void ReadControlledProperties(IModelDoc2 model,string config)
    {
        var sealKeys=new HashSet<string>(Rules.SealFields,StringComparer.OrdinalIgnoreCase);
        var stockKeys=new HashSet<string>(Rules.StockFields,StringComparer.OrdinalIgnoreCase);
        var unresolved=new HashSet<string>(Rules.MatchedMachiningFields.Concat(Rules.InspectionFields)
            .Concat(sealKeys).Concat(stockKeys),StringComparer.OrdinalIgnoreCase);
        foreach(var scope in new[]{config,""}.Distinct())
        {
            var manager=model.Extension.CustomPropertyManager[scope];
            if(manager?.GetNames() is not object[] names) continue;
            foreach(var key in names.OfType<string>().Where(unresolved.Contains))
            {
                var state=manager.Get6(key,true,out var raw,out var resolved,out _,out _);
                if(state==(int)swCustomInfoGetResult_e.swCustomInfoGetResult_NotPresent) continue;
                unresolved.Remove(key);
                var text=Rules.ProcessText(string.IsNullOrWhiteSpace(resolved)?raw:resolved);
                if(!Rules.ProcessValue(text)) continue;
                if(sealKeys.Contains(key) || key=="特殊技术要求")
                    AddSealingRequirement(key=="特殊技术要求"?null:key,text,null,false);
                if(stockKeys.Contains(key) || key=="特殊技术要求")
                    AddStockRequirement(key=="特殊技术要求"?null:key,text,null,false,stockKeys.Contains(key));
                if(Rules.MatchedMachiningFields.Contains(key,StringComparer.OrdinalIgnoreCase) &&
                    Rules.MatchedMachining(key=="特殊技术要求"?text:key+" "+text))
                    matchedRequirements.Add(new MatchedRequirement{Field=key,Text=text});
                if(Rules.InspectionFields.Contains(key,StringComparer.OrdinalIgnoreCase))
                    inspectionInstructions.Add(($"{key} {text}",null));
                else if(key=="特殊技术要求" && Rules.InspectionText(text))
                    inspectionInstructions.Add((text,null));
            }
        }
    }

    private static bool CanImportMatchedMachining(IModelDoc2 model,string text,bool assemblyEligible)
    {
        // 单件图可原样带入明确的引用说明，装配后加工的最终标注由指定的控制图承担。
        if(!Rules.MatchedMachining(text)) return true;
        if(Rules.MatchedMachiningReference(text)) return Rules.MatchedControlValue(text)==null;
        if(Rules.MatchedControlDrawing(text).Length!=0) return false;
        return !Rules.AssemblyMachining(text) || model is IAssemblyDoc && assemblyEligible;
    }

    internal bool HasMatchedNotes=>matchedRequirements.Any(i=>i.Field==null);

    internal void ReviewMatchedMachining(IModelDoc2 model,string config,DrawingReadback page,IView[] views,
        Func<DrawingEngine.MachiningDrawing> current,Func<string,DrawingEngine.MachiningDrawing[]> openDrawings,
        List<string> findings,System.Threading.CancellationToken stop)
    {
        if(model==null || views.Length==0) return;
        var label=model.GetTitle()+" ["+config+"] · ";
        void Report(string name,string reason,bool? covered=null)
        {
            var key=label+name;
            page.Coverage.Set(key,covered);
            if(covered!=true && !findings.Contains(key+" · "+reason)) findings.Add(key+" · "+reason);
        }
        try
        {
            var actual=new List<MatchedRequirement>();
            var sheets=page.Pages.Where(p=>p.Skip(1).OfType<IView>().Any(views.Contains))
                .Select(p=>p.FirstOrDefault() as IView).Where(v=>v!=null);
            foreach(var view in views.Concat(sheets).Distinct().Where(v=>!page.UnverifiedDerived.Contains(v)))
            {
                stop.ThrowIfCancellationRequested();
                foreach(var note in page.Notes(view))
                {
                    var text=Rules.ProcessText(note.GetText());
                    if(!Rules.MatchedMachining(text) && !matchedRequirements.Any(s=>Matches(s,text))) continue;
                    if(note.IsBomBalloon() || note.GetAnnotation() is not IAnnotation a ||
                        a.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden || page.Dangling(a) ||
                        !page.OnPaper(a)) continue;
                    actual.Add(new MatchedRequirement{Text=text,View=view.GetName2(),
                        Binding=Binding(model,SurfaceReferences(page.Attached(a)))});
                }
            }
            if(matchedRequirements.Count==0 && actual.Count==0) return;
            if(!processRead || !complete)
                Report("配作要求来源","当前模型或引用配置的加工注释读取不完整，请核对原始版本。");

            var allRequirements=matchedRequirements.Concat(actual.Where(n=>!matchedRequirements.Any(s=>Matches(s,n.Text)))).ToArray();
            foreach(var source in allRequirements)
            {
                stop.ThrowIfCancellationRequested();
                var clause=source.Clause;
                var text="「"+clause+"」";
                var controlling=Rules.MatchedControlDrawing(clause);
                var other=Rules.MatchedOtherDrawing(clause);
                var objects=Rules.MatchedObject(clause);
                var revisions=Rules.MatchedVersion(clause);
                var stages=Rules.MatchedStage(clause);
                var basis=Rules.MatchedBasis(clause);
                var origin=matchedRequirements.Contains(source);
                var reference=Rules.MatchedMachiningReference(clause);
                var currentControl=controlling.Length==1 && current().HasNumber(controlling[0]);
                var outside=controlling.Length==1 && current().Numbers.Length==1 && !currentControl;
                if(controlling.Length>1 || revisions.Length>1)
                    Report(text+" 控制图与版本","同一条说明含多个控制图号或版本，请明确各自的对象和工序。");
                if(Rules.AssemblyMachining(clause) && model is IPartDoc && !reference && !outside)
                    Report(text+" 图纸分工","请指定负责最终加工的装配图或合件图，并在单件图中明确引用。");
                if(outside && !reference)
                    Report(text+" 图纸分工","该说明指定由「"+controlling[0]+"」控制最终加工，请核对本图是否将最终要求误作本件加工要求。");
                var relevant=actual.Where(n=>Matches(source,n.Text)).ToArray();
                bool shown=relevant.Any(n=>source.Binding==null || BindingIncludes(n.Binding,source.Binding));
                if(origin)
                {
                    bool onlyDifferentBinding=relevant.Length>0 && !shown;
                    if(shown)
                    {
                        Report(text+" 原文与加工对象","已核对",true);
                    }
                    else Report(text+" 原文与加工对象",onlyDifferentBinding?
                        "图面文字一致，但加工面或引线未对应原模型，请核对对象。":
                        "未找到完整的原始加工要求，请核对正式模板链接及本图的作用范围。");
                }
                if(!origin && source.Field==null)
                    Report(text+" 设计来源","图面有该说明，请核对原模型、已批准图纸或工艺依据。");

                var cross=controlling.Concat(other).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                foreach(var number in cross)
                {
                    if(current().HasNumber(number) && controlling.Contains(number,StringComparer.OrdinalIgnoreCase) &&
                        !other.Contains(number,StringComparer.OrdinalIgnoreCase)) continue;
                    var candidates=openDrawings(number);
                    var id=text+" 引用图号 "+number;
                    if(candidates.Length!=1)
                    {
                        Report(id,candidates.Length==0?
                            "当前会话未取得可核实的原生图档，请核对引用图号、版本和加工对象。":
                            "多个图档显示相同图号，请确认唯一引用图和版本。");
                        continue;
                    }
                    var otherDrawing=candidates[0];
                    if(revisions.Length!=1 || cross.Length!=1)
                        Report(id,"已找到「"+otherDrawing.Name+"」，请明确引用版本及其适用范围。");
                    else if(otherDrawing.Revisions.Length!=1 || !otherDrawing.Revisions.Contains(revisions[0],StringComparer.OrdinalIgnoreCase))
                        Report(id,"要求版本「"+revisions[0]+"」，图档「"+otherDrawing.Name+"」读到"+
                            (otherDrawing.Revisions.Length==0?"空版本。":"「"+string.Join("、",otherDrawing.Revisions)+"」。")+
                            "请核对原始要求和双方版本。");
                    else Report(id+" 版本 "+revisions[0],"已核对",true);
                    if(objects.Length==0 || !objects.All(otherDrawing.HasObject))
                        Report(id+" 加工对象","请核对配作组件、配置和对应加工范围。");
                    else Report(id+" 对象身份","已核对",true);
                    if(!otherDrawing.LinkedRequirements.Any(t=>t==source.Text || SameOperation(t,clause)))
                        Report(id+" 加工范围","对应图档未找到能与该工序核对的说明，请确认控制对象和最终尺寸。");
                }

                if(Rules.MatchedMachiningNeedsDimensions(clause) && (!reference || currentControl) && !outside)
                {
                    if(basis.Length==0 || !basis.All(id=>views.Select(page.Controls).Any(control=>
                        control.items.Any(i=>i.Kind==Datum && !i.Hidden && !i.Dangling && i.Binding!=null &&
                            string.Equals(i.Text,id,StringComparison.OrdinalIgnoreCase)))))
                        Report(text+" 加工基准","请核对装夹基准、方向及其实际实体引用。");
                    if(objects.Length==0 && (Rules.AssemblyMachining(clause) || Regex.IsMatch(clause,"配作|配钻|配铰|配镗")))
                        Report(text+" 参与零件","请核对对方零件、当前配置和加工对象。");
                    var multiStage=stages.Contains("预加工") && (stages.Contains("最终") || stages.Contains("装配后"));
                    var controls=Rules.MatchedControlValues(clause).Distinct().ToArray();
                    var binding=(source.Binding??relevant.FirstOrDefault(n=>n.Binding!=null)?.Binding);
                    if(multiStage && (!controls.Any(c=>c.Kind.StartsWith("预",StringComparison.Ordinal)) ||
                        !controls.Any(c=>c.Kind.StartsWith("最终",StringComparison.Ordinal))))
                        Report(text+" 工序区分","请分别核对预加工和最终尺寸、余量与公差的原生关联。");
                    if(controls.Length>0 && binding!=null)
                    {
                        foreach(var control in controls)
                        {
                            var shownSize=binding.Split(';').All(id=>HasMatchedDimension(model,page,views,id,control.Kind,
                                (double)control.Millimetres/1000,multiStage));
                            Report(text+" "+control.Kind+" "+control.Millimetres,shownSize?"已核对":
                                "原生尺寸、工序或各加工对象未全部对应，请核对设计引用。",shownSize?true:null);
                        }
                    }
                    else
                        Report(text+" 工序控制尺寸","请分别核对起止、规格、位置和独立公差。说明文字或其他工序的尺寸不能抵扣。");
                }
                if(Regex.IsMatch(clause,"成对|选配") && !Regex.IsMatch(clause,"编号|标记|标识|安装方向|配对号"))
                    Report(text+" 成对交付","请核对成对标识、选配范围及安装方向。");
            }
            ReviewMatchedConflicts(matchedRequirements,actual,Report);
        }
        catch(COMException ex) when(!Rules.IsDraftDisconnect(ex.ErrorCode))
        {
            PluginDiagnosticLog.Record("配作与合件加工核对",ex.ToString());
            Report("配作与合件加工核对","部分原生注释或实体关联无法读取，请核实设计要求。");
        }
    }

    private static bool Matches(MatchedRequirement source,string actual) =>
        source.Text==actual || source.Field!=null && (source.Clause==actual ||
            source.Field+"："+source.Text==actual || source.Field+": "+source.Text==actual);

    private static bool BindingIncludes(string actual,string expected)
    {
        if(actual==null || expected==null) return false;
        var ids=new HashSet<string>(actual.Split(';'),StringComparer.Ordinal);
        return expected.Split(';').All(ids.Contains);
    }

    private static bool SameOperation(string first,string second)
    {
        var other=Rules.MatchedOtherDrawing(second);
        var target=Rules.MatchedControlDrawing(second);
        var mentioned=Rules.MatchedOtherDrawing(first).Concat(Rules.MatchedControlDrawing(first));
        return other.Concat(target).Intersect(mentioned,StringComparer.OrdinalIgnoreCase).Any() &&
            (Rules.AssemblyMachining(first) && Rules.AssemblyMachining(second) ||
                new[]{"配钻","配铰","配镗","配磨","修配","配作"}.Any(s=>first.Contains(s) && second.Contains(s)));
    }

    private static bool HasMatchedDimension(IModelDoc2 model,DrawingReadback page,IView[] views,string binding,
        string kind,double expected,bool multiStage)
    {
        // 同值不是关联证据。最终孔径与预钻孔径分别核对，文字取代原生数值、参考尺寸和草图均不抵扣。
        var needHole=kind.EndsWith("孔径",StringComparison.Ordinal);
        foreach(var v in views)
        foreach(var d in page.Dimensions(v))
        {
            if(page.Annotation(d) is not IAnnotation a || a.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden ||
                page.Dangling(a) || !page.OnPaper(a) || page.Overridden(d) || d.ShowParenthesis ||
                (!d.ShowDimensionValue && !page.Callout(d)) || DrawingDimensioner.ModelSketchSource(v,d,a,page) ||
                    DrawingDimensioner.ReferenceOnly(d,page) || page.StockDimension(v,d) && !kind.StartsWith("预",StringComparison.Ordinal) ||
                !(Math.Abs(page.Value(d)-expected)<=Rules.StationTolerance)) continue;
            if(multiStage)
            {
                var phase=Rules.MatchedStage((page.SelectionName(d)??"").Split('@')[0]+" "+(page.Prefix(d)??"")+" "+(page.Suffix(d)??""));
                if(phase.Length!=1 || kind.StartsWith("最终",StringComparison.Ordinal) && phase[0]!="最终" ||
                    kind.StartsWith("预",StringComparison.Ordinal) && phase[0]!="预加工") continue;
            }
            if(needHole && page.Kind(d)!=swDimensionType_e.swDiameterDimension && !page.Callout(d)) continue;
            if(!needHole && page.Kind(d) is not (swDimensionType_e.swHorLinearDimension or swDimensionType_e.swVertLinearDimension or
                swDimensionType_e.swLinearDimension)) continue;
            var refs=SurfaceReferences(page.Attached(a));
            if(BindingIncludes(Binding(model,refs),binding)) return true;
        }
        return false;
    }

    private static void ReviewMatchedConflicts(List<MatchedRequirement> model,List<MatchedRequirement> drawing,
        Action<string,string,bool?> report)
    {
        foreach(var source in model)
        foreach(var actual in drawing)
        {
            if(Matches(source,actual.Text)) continue;
            var objects=Rules.MatchedObject(source.Clause);
            var sameScope=source.Binding!=null && actual.Binding!=null && source.Binding==actual.Binding ||
                objects.Length>0 && objects.OrderBy(x=>x,StringComparer.OrdinalIgnoreCase)
                    .SequenceEqual(Rules.MatchedObject(actual.Clause).OrderBy(x=>x,StringComparer.OrdinalIgnoreCase),
                        StringComparer.OrdinalIgnoreCase);
            if(!sameScope) continue;
            var left=Rules.MatchedControlValue(source.Clause);
            var right=Rules.MatchedControlValue(actual.Clause);
            var a=Rules.MatchedInterchangeability(source.Clause);
            var b=Rules.MatchedInterchangeability(actual.Clause);
            var sameStage=Rules.MatchedStage(source.Clause).SequenceEqual(Rules.MatchedStage(actual.Clause));
            bool valueConflict=sameStage && left.HasValue && right.HasValue &&
                left.Value.Kind==right.Value.Kind && left.Value.Millimetres!=right.Value.Millimetres;
            if(valueConflict || a!=null && b!=null && a!=b)
                report(actual.View+" 同一配作对象的要求差异",
                    "模型「"+source.Clause+"」，本图「"+actual.Text+"」。请按原始要求核对。",null);
        }
    }
}

internal sealed partial class DrawingEngine
{
    internal sealed class MachiningDrawing
    {
        internal string Name;
        internal string[] Numbers=Array.Empty<string>();
        internal string[] Revisions=Array.Empty<string>();
        internal string[] Objects=Array.Empty<string>();
        internal string[] LinkedRequirements=Array.Empty<string>();
        internal bool HasNumber(string number)=>Numbers.Contains(number,StringComparer.OrdinalIgnoreCase);
        internal bool HasObject(string number)=>Objects.Contains(number,StringComparer.OrdinalIgnoreCase);
    }

    private static MachiningDrawing ReadMachiningDrawing(IDrawingDoc drawing,DrawingReadback page,
        DrawingToolOptions options,bool includeObjects)
    {
        var document=(IModelDoc2)drawing;
        var numberKey=options?.TitleMapping?.Invoke("drawingNumber","物料编码")??"物料编码";
        var revisionKey=options?.TitleMapping?.Invoke("revision","版本")??"版本";
        var numbers=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var revisions=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var objects=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var requirements=new HashSet<string>(StringComparer.Ordinal);
        foreach(var header in page.Pages.Select(p=>p.FirstOrDefault() as IView).Where(v=>v!=null))
        foreach(var note in page.Notes(header))
        {
            if(note.IsBomBalloon() || note.GetAnnotation() is not IAnnotation ann || page.Dangling(ann) ||
                ann.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden || !page.OnPaper(ann)) continue;
            var text=(note.GetText()??"").Trim();
            var link=(note.PropertyLinkedText??"").Trim();
            var links=LinkedProperty.Matches(link);
            if(Rules.ProcessValue(text) && links.Count>0)
            {
                var values=TitleValues(link,text,links);
                if(values!=null && values.Length==links.Count)
                    for(int i=0;i<links.Count;i++)
                    {
                        var key=links[i].Groups[1].Value.Trim();
                        var value=values[i];
                        if(!Rules.ProcessValue(value)) continue;
                        if(IsTitleKey(key,numberKey,"图号","图纸编号")) numbers.Add(value);
                        if(IsTitleKey(key,revisionKey,"版本","版次")) revisions.Add(value);
                    }
            }
        }
        if(includeObjects)
        {
            var sources=new Dictionary<(IModelDoc2 Model,string Configuration),TitleSource>();
            void Component(IModelDoc2 model,string configuration)
            {
                if(model==null || string.IsNullOrWhiteSpace(configuration)) return;
                if(!sources.TryGetValue((model,configuration),out var source))
                {
                    source=sources[(model,configuration)]=new TitleSource(model,configuration);
                    foreach(var key in new[]{numberKey,"图号","物料编码"}.Distinct(StringComparer.OrdinalIgnoreCase))
                    {
                        var value=source.Read(key);
                        if(Rules.ProcessValue(value)) objects.Add(value);
                    }
                }
            }
            foreach(var view in page.Views.Where(v=>!page.UnverifiedDerived.Contains(v)))
            {
                var model=view.ReferencedDocument as IModelDoc2;
                Component(model,view.ReferencedConfiguration);
                if(model is IAssemblyDoc && view.GetVisibleComponents() is object[] components)
                    foreach(var child in components.OfType<IComponent2>())
                        if(!child.IsSuppressed() && child.GetModelDoc2() is IModelDoc2 part)
                            Component(part,child.ReferencedConfiguration);
                foreach(var n in page.Notes(view))
                {
                    if(n.IsBomBalloon() || n.GetAnnotation() is not IAnnotation a || page.Dangling(a) ||
                        a.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden || !page.OnPaper(a)) continue;
                    var line=Rules.ProcessText(n.GetText());
                    if(Rules.MatchedMachining(line) && page.Attached(a).Any(e=>e is IEdge or IFace2 or IVertex))
                        requirements.Add(line);
                }
            }
        }
        return new MachiningDrawing{Name=document.GetTitle(),Numbers=numbers.ToArray(),Revisions=revisions.ToArray(),
            Objects=objects.ToArray(),LinkedRequirements=requirements.ToArray()};
    }

    private void ReviewDocumentRequirements(DrawingGeometricControls source,IDrawingDoc drawing,DrawingReadback page,
        DrawingToolOptions options,IView[] views,List<string> findings)
    {
        if(source==null || views.FirstOrDefault()?.ReferencedDocument is not IModelDoc2 model) return;
        var configuration=views[0].ReferencedConfiguration;
        source.ReviewSealing(model,configuration,page,views,findings,stop);
        source.ReviewStock(model,configuration,page,views,findings,stop);
        var current=new Lazy<MachiningDrawing>(()=>ReadMachiningDrawing(drawing,page,options,false));
        var external=new Lazy<(IDrawingDoc Drawing,DrawingReadback Page,MachiningDrawing Identity)[]>(()=>
        {
            var list=new List<(IDrawingDoc,DrawingReadback,MachiningDrawing)>();
            var documents=app.GetDocuments() as Array;
            if(documents==null) return list.ToArray();
            foreach(var other in documents.OfType<IDrawingDoc>())
            {
                stop.ThrowIfCancellationRequested();
                if(Equals(other,drawing) || other is not IModelDoc2 file || file.GetSaveFlag() ||
                    string.IsNullOrWhiteSpace(file.GetPathName())) continue;
                try
                {
                    var snapshot=new DrawingReadback(other);
                    list.Add((other,snapshot,ReadMachiningDrawing(other,snapshot,options,false)));
                }
                catch(COMException ex) when(!Rules.IsDraftDisconnect(ex.ErrorCode))
                { PluginDiagnosticLog.Record("配作引用工程图读取",ex.ToString()); }
            }
            return list.ToArray();
        });
        var detail=new Dictionary<IDrawingDoc,MachiningDrawing>();
        MachiningDrawing[] ReadReferenced(string number)
        {
            var matches=external.Value.Where(d=>d.Identity.HasNumber(number)).ToArray();
            if(matches.Length!=1) return matches.Select(d=>d.Identity).ToArray();
            var target=matches[0];
            if(!detail.TryGetValue(target.Drawing,out var file))
                detail[target.Drawing]=file=ReadMachiningDrawing(target.Drawing,target.Page,options,true);
            return new[]{file};
        }
        source.ReviewMatchedMachining(model,views[0].ReferencedConfiguration,page,views,()=>current.Value,
            ReadReferenced,findings,stop);
    }
}
