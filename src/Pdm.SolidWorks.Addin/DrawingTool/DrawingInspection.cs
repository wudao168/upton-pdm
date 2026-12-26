using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using Rules=Upton.Pdm.SolidWorks.Drawing.DrawingAnnotationRules;

namespace Upton.Pdm.SolidWorks.Drawing;

internal static partial class DrawingAnnotationRules
{
    internal static readonly string[] InspectionFields={
        "检验要求","测量基准","检验基准","测量方法","检测方法","专用量具","检具","测量位置","测量方向",
        "检验频次","抽检要求","全检要求","首件检验要求","检验项目","验收依据","等高要求","等高公差"
    };
    private static readonly Regex InspectionIdentifiers=new(
        @"(?:检验编号|检验号|测点编号|检验项号|检测编号)\s*[:：=#]\s*(?<id>[A-Za-z0-9][A-Za-z0-9._/-]*)");
    internal static string[] InspectionNumbers(string text)=>InspectionIdentifiers.Matches(text??"").Cast<Match>()
        .Select(m=>m.Groups["id"].Value).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(s=>s,StringComparer.OrdinalIgnoreCase).ToArray();
    internal static bool InspectionText(string text)=>ProcessValue(text) &&
        (EqualHeightText(text) || Regex.IsMatch(text,@"检验编号|检验号|检验项|检验尺寸|检验基准|测量基准|测量位置|测量方向|检测编号|测点编号|专用量具|检具|量棒|跨棒|测量方法|检测方法|检验方法|检验频次|抽检|全检|首件检验|验收依据|用于验收|作为验收尺寸|验收控制"));

    internal static bool ExplicitReferenceAcceptance(string text)=>
        Regex.IsMatch(text??"",@"(?:参考尺寸|参考值)[^，。]{0,20}(?:作为验收|用于验收|为验收依据)|(?:作为验收|用于验收)[^，。]{0,20}(?:参考尺寸|参考值)") &&
        !Regex.IsMatch(text??"",@"禁止|不得|不作为|不用于|仅供参考");
}

internal static class DrawingInspection
{
    // 作用于尺寸的独立说明也要保护。弱键不会让原生图档跨关闭或复开存活。
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<IDisplayDimension,object> heightOwners=new();
    internal static void ProtectHeight(IDisplayDimension owner) => heightOwners.GetOrCreateValue(owner);
    internal static int Flags(IDisplayDimension d) => (d.Inspection?1:0)|(d.LowerInspection?2:0);

    internal static string DimensionText(IDisplayDimension d)=>string.Join(" ",new[]{
        swDimensionTextParts_e.swDimensionTextPrefix,swDimensionTextParts_e.swDimensionTextSuffix,
        swDimensionTextParts_e.swDimensionTextCalloutAbove,swDimensionTextParts_e.swDimensionTextCalloutBelow
    }.Select(p=>d.GetText((int)p)??""));

    internal static bool Protected(IDisplayDimension d)
    {
        try { return heightOwners.TryGetValue(d,out _) || Flags(d)!=0 || Rules.InspectionText(DimensionText(d)); }
        catch(COMException ex) when(!Rules.IsDraftDisconnect(ex.ErrorCode))
        {
            PluginDiagnosticLog.Record("检验尺寸标识读取",ex.ToString());
            return true;
        }
    }

    // 值快照不保存 CAD 对象。实体身份与编号分离以识别更版后的编号变化。
    internal sealed class Mark
    {
        internal string View,Name,Key,Binding,ModelParameter,Text,Control;
        internal string[] Numbers=Array.Empty<string>();
        internal (int Part,string Raw)[] HeightParts=Array.Empty<(int,string)>();
        internal int Flags;
        internal double Value=double.NaN;
        internal bool Reference,Printed,Valid,OnDerived;
        internal string Label=>View+" · "+(Numbers.Length>0?string.Join("／",Numbers):Name);
    }

    internal static bool SameValue(double left,double right)=>!double.IsNaN(left) && !double.IsNaN(right) &&
        !double.IsInfinity(left) && !double.IsInfinity(right) && Math.Abs(left-right)<=1e-9;

    internal static string ParameterKey(string name)
    {
        var tokens=name?.Split('@');
        return tokens is {Length:>=2} && !string.IsNullOrWhiteSpace(tokens[0]) &&
            !string.IsNullOrWhiteSpace(tokens[1]) ? tokens[0]+"@"+tokens[1] : null;
    }
}

internal sealed partial class DrawingReadback
{
    private readonly Dictionary<IDisplayDimension,int> inspectionFlags=new();
    internal int InspectionFlags(IDisplayDimension d)=>inspectionFlags.TryGetValue(d,out var flags)?flags:
        inspectionFlags[d]=DrawingInspection.Flags(d);
    internal readonly Dictionary<string,DrawingInspection.Mark[]> Inspections=new(StringComparer.OrdinalIgnoreCase);
    internal readonly Dictionary<string,string[]> InspectionRequirements=new(StringComparer.OrdinalIgnoreCase);
    internal readonly HashSet<string> CompleteInspectionScopes=new(StringComparer.OrdinalIgnoreCase);
}

internal sealed partial class DrawingDimensioner
{
    internal static string InspectionTolerance(IDisplayDimension d,DrawingReadback page,IDimension parameter)
    {
        var call=page?.Callout(d)??d.IsHoleCallout();
        if(IsOrdinateType((swDimensionType_e)d.Type2)) return null;
        return ToleranceCode(d,call,call?null:parameter);
    }

    internal static bool InspectionReference(IDisplayDimension d,DrawingReadback page)=>
        ReferenceOnly(d,page);
}

internal sealed partial class DrawingGeometricControls
{
    private const int DisplayDimensionAnnotation=(int)swAnnotationType_e.swDisplayDimension;
    private readonly List<DrawingInspection.Mark> modelInspections=new();
    private readonly List<(string Text,string Binding)> inspectionInstructions=new();
    private DrawingInspection.Mark[] originalInspections=Array.Empty<DrawingInspection.Mark>();
    private bool inspectionRead=true;
    internal bool HasInspectionInstructions=>inspectionInstructions.Count>0;

    private void CollectInspection(IModelDoc2 model,IAnnotation a)
    {
        if(a.IsDangling()) return;
        if(a.GetType()==DisplayDimensionAnnotation && a.GetSpecificAnnotation() is IDisplayDimension d)
        {
            var flags=DrawingInspection.Flags(d);
            var text=DrawingInspection.DimensionText(d);
            if(flags==0 && !Rules.InspectionText(text)) return;
            var key=DrawingInspection.ParameterKey(d.GetNameForSelection());
            var parameter=key==null?null:model.Parameter(key) as IDimension;
            var refs=SurfaceReferences(a.GetAttachedEntities3() as object[]);
            modelInspections.Add(new DrawingInspection.Mark{
                Name=d.GetNameForSelection(),ModelParameter=key,Binding=Binding(model,refs),Flags=flags,
                Numbers=Rules.InspectionNumbers(text),Text=Rules.ProcessText(text),
                HeightParts=Rules.EqualHeightText(text)?HeightTextParts(d):Array.Empty<(int,string)>(),
                Control=DrawingDimensioner.InspectionTolerance(d,null,parameter),
                Value=parameter?.SystemValue??double.NaN
            });
        }
        else if(a.Visible!=(int)swAnnotationVisibilityState_e.swAnnotationHidden &&
            a.GetSpecificAnnotation() is INote note && !note.IsBomBalloon())
        {
            var text=Rules.ProcessText(note.GetText());
            if(Rules.InspectionText(text))
                inspectionInstructions.Add((text,Binding(model,SurfaceReferences(a.GetAttachedEntities3() as object[]))));
        }
    }

    // 模板的样式不变，只承接模型明示的原生属性。编号只有在原生导入已保留时才认可。
    internal void PrepareInspections(IDrawingDoc drawing,IModelDoc2 model,string config,List<string> findings,CancellationToken stop)
    {
        var page=new DrawingReadback(drawing);
        var views=InspectionViews(page,model,config);
        try
        {
            if(modelInspections.Count>0)
            {
                foreach(var group in modelInspections.Where(m=>(m.Flags!=0 || m.HeightParts.Length!=0) && m.ModelParameter!=null &&
                    m.Binding!=null && m.Control!=null).GroupBy(m=>m.ModelParameter,StringComparer.Ordinal))
                {
                    stop.ThrowIfCancellationRequested();
                    var descriptions=group.ToArray();
                    if(descriptions.Length!=1) continue;
                    var source=descriptions[0];
                    var matches=new List<IDisplayDimension>();
                    foreach(var v in views.Where(v=>!DrawingSheetLayout.Isometric(v) && !v.IsBroken() && !v.IsCropped()))
                    foreach(var d in page.Dimensions(v))
                    {
                        if(Rules.ReadbackKey(page.SelectionName(d),page.ViewName(v),out var fromModel)!=source.ModelParameter ||
                            !fromModel || page.Parameter(d,requireModel:true) is not IDimension param ||
                            page.Annotation(d) is not IAnnotation a || a.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden ||
                            page.Dangling(a) || page.Overridden(d) || !d.ShowDimensionValue ||
                            DrawingDimensioner.ModelSketchSource(v,d,a,page) ||
                            !DrawingInspection.SameValue(page.Value(d),source.Value) ||
                            DrawingDimensioner.InspectionTolerance(d,page,param)!=source.Control ||
                            Binding(model,SurfaceReferences(page.Attached(a)))!=source.Binding ||
                            !Rules.InspectionNumbers(DrawingInspection.DimensionText(d)).SequenceEqual(source.Numbers,
                                StringComparer.OrdinalIgnoreCase)) continue;
                        matches.Add(d);
                    }
                    if(matches.Count!=1) continue;
                    var target=matches[0];
                    if(source.HeightParts.Length!=0) CarryHeightText(source,target,findings);
                    if(source.Flags==0) continue;
                    var before=DrawingInspection.Flags(target);
                    if(before==source.Flags || (before&~source.Flags)!=0 ||
                        (source.Flags&2)!=0 && string.IsNullOrWhiteSpace(target.GetLowerText())) continue;
                    bool copied=false;
                    try
                    {
                        if((source.Flags&1)!=0 && (before&1)==0) target.Inspection=true;
                        if((source.Flags&2)!=0 && (before&2)==0) target.LowerInspection=true;
                        copied=DrawingInspection.Flags(target)==source.Flags;
                    }
                    finally
                    {
                        if(!copied)
                        {
                            try
                            {
                                target.Inspection=(before&1)!=0;
                                target.LowerInspection=(before&2)!=0;
                                if(DrawingInspection.Flags(target)!=before)
                                    throw new DrawingToolException("检验标识未能恢复到修改前的原生状态，当前草稿未提交。");
                            }
                            catch(COMException ex) when(!Rules.IsDraftDisconnect(ex.ErrorCode))
                            {
                                PluginDiagnosticLog.Record("恢复检验标识",ex.ToString());
                                throw new DrawingToolException("检验标识恢复失败，当前草稿未提交。");
                            }
                        }
                    }
                }
            }
        }
        catch(COMException ex) when(!Rules.IsDraftDisconnect(ex.ErrorCode))
        {
            inspectionRead=false;
            PluginDiagnosticLog.Record("承接模型检验标识",ex.ToString());
            findings.Add("检验尺寸 · 模型标识承接受限，请核对原生检验属性。");
        }
        // 只在本次导入后记录已经存在的检验项。复开阶段不保留此处的 COM 对象。
        try
        {
            originalInspections=ReadInspectionMarks(page,views,model,stop)
                .Where(x=>x.Valid && x.Printed && x.Key!=null && x.Control!=null && !double.IsNaN(x.Value)).ToArray();
        }
        catch(COMException ex) when(!Rules.IsDraftDisconnect(ex.ErrorCode))
        {
            inspectionRead=false;
            PluginDiagnosticLog.Record("检验尺寸排版前记录",ex.ToString());
        }
    }

    private static IView[] InspectionViews(DrawingReadback page,IModelDoc2 model,string config)=>page.Views.Where(v=>
        Equals(v.ReferencedDocument,model) && v.ReferencedConfiguration==config && !page.UnverifiedDerived.Contains(v)).ToArray();

    private DrawingInspection.Mark[] ReadInspectionMarks(DrawingReadback page,IView[] views,IModelDoc2 model,CancellationToken stop)
    {
        var result=new List<DrawingInspection.Mark>();
        var sheets=page.Pages.Where(p=>p.Skip(1).OfType<IView>().Any(views.Contains))
            .Select(p=>p.FirstOrDefault() as IView).Where(v=>v!=null);
        var byDimension=new Dictionary<IDisplayDimension,List<string>>();
        foreach(var v in views.Concat(sheets).Distinct())
        foreach(var n in page.Notes(v))
        {
            stop.ThrowIfCancellationRequested();
            var text=Rules.ProcessText(n.GetText());
            if(!Rules.InspectionText(text) || n.IsBomBalloon() ||
                n.GetAnnotation() is not IAnnotation a || a.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden ||
                !page.OnPaper(a) || page.Dangling(a)) continue;
            var attached=page.Attached(a);
            if(attached.Length!=1) continue;
            var owner=attached[0] as IDisplayDimension??(attached[0] as IAnnotation)?.GetSpecificAnnotation() as IDisplayDimension;
            if(owner==null) continue;
            if(Rules.EqualHeightText(text)) DrawingInspection.ProtectHeight(owner);
            if(!byDimension.TryGetValue(owner,out var list)) byDimension[owner]=list=new List<string>();
            list.Add(text);
        }
        foreach(var v in views)
        {
            stop.ThrowIfCancellationRequested();
            var name=page.ViewName(v);
            var transform=v.ModelToViewTransform?.ArrayData as double[];
            var derived=v.GetDetail()!=null || v.GetSection()!=null || v.GetBreakOutSectionCount()>0;
            foreach(var d in page.Dimensions(v))
            try
            {
                if(page.Annotation(d) is not IAnnotation a || a.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden) continue;
                var flags=page.InspectionFlags(d);
                byDimension.TryGetValue(d,out var notes);
                var selection=page.SelectionName(d);
                var parameterKey=Rules.ReadbackKey(selection,name,out var fromModel);
                var hadInspection=originalInspections.Any(original=>original.View==name && original.Name==selection);
                var specified=fromModel && modelInspections.Any(m=>m.ModelParameter!=null && m.ModelParameter==parameterKey);
                var text=page.Prefix(d)+" "+page.Suffix(d);
                var rendered=page.FullTexts.TryGetValue(d,out var full)?full:
                        d.GetText((int)swDimensionTextParts_e.swDimensionTextCalloutAbove)+" "+
                        d.GetText((int)swDimensionTextParts_e.swDimensionTextCalloutBelow);
                if(flags==0 && !specified && !hadInspection && notes==null &&
                    !Rules.InspectionText(text) && !Rules.InspectionText(rendered)) continue;
                var detail=Rules.ProcessText(DrawingInspection.DimensionText(d)+" "+
                    (notes==null?"":string.Join(" ",notes)));
                var kind=page.Kind(d);
                var dimensionBinding=page.Dangling(a)?null:Binding(model,SurfaceReferences(page.Attached(a)));
                var isPlaneDirection=kind is swDimensionType_e.swHorLinearDimension or swDimensionType_e.swVertLinearDimension ||
                    kind is swDimensionType_e.swHorOrdinateDimension or swDimensionType_e.swVertOrdinateDimension;
                var horizontal=kind is swDimensionType_e.swHorLinearDimension or swDimensionType_e.swHorOrdinateDimension;
                var direction=Math.Abs(Rules.ViewAxis(transform,horizontal?0:1));
                var identity=dimensionBinding!=null && (!isPlaneDirection || direction!=0)?
                    ((int)kind)+"|"+(isPlaneDirection?direction:0)+"|"+dimensionBinding:null;
                var valid=dimensionBinding!=null && !page.Overridden(d) &&
                    (d.ShowDimensionValue || page.Callout(d)) && !DrawingDimensioner.ModelSketchSource(v,d,a,page);
                var printed=page.ViewOnPaper(v) && page.OnPaper(a);
                result.Add(new DrawingInspection.Mark{View=name,Name=selection,Key=identity,
                    Binding=dimensionBinding,ModelParameter=fromModel?parameterKey:null,Flags=flags,Text=detail,
                    Numbers=Rules.InspectionNumbers(detail),Reference=DrawingDimensioner.InspectionReference(d,page),
                    Printed=printed,Valid=valid,OnDerived=derived,Value=valid&&printed?page.Value(d):double.NaN,
                    Control=valid&&printed?DrawingDimensioner.InspectionTolerance(d,page,page.Parameter(d)):null});
            }
            catch(COMException ex) when(!Rules.IsDraftDisconnect(ex.ErrorCode))
            {
                inspectionRead=false;
                PluginDiagnosticLog.Record("工程图检验尺寸读取",name+" · "+ex);
            }
        }
        return result.ToArray();
    }

    private bool MatchInspectionBasis(DrawingReadback page,IView[] views,string basis)
    {
        var labels=Regex.Split(basis.Trim(),@"[\s,，、;；/＋+]+").Where(s=>s.Length>0).ToArray();
        if(labels.Length==0 || labels.Any(s=>!Regex.IsMatch(s,@"^[A-Z][0-9]*$"))) return false;
        var visible=views.SelectMany(v=>page.Controls(v).items).Where(item=>item.Kind==Datum && !item.Hidden &&
            !item.Dangling && item.Binding!=null).ToArray();
        foreach(var label in labels)
        {
            var design=items.Where(i=>i.Kind==Datum && !i.Dangling && i.Text==label && i.Binding!=null)
                .Select(i=>i.Binding).Distinct().ToArray();
            if(design.Length!=1 || !visible.Any(i=>i.Text==label && i.Binding==design[0])) return false;
        }
        return true;
    }

    internal void ReviewInspections(DrawingReadback page,IView[] scope,List<string> findings,CancellationToken stop)
    {
        if(scope.FirstOrDefault()?.ReferencedDocument is not IModelDoc2 model) return;
        var config=scope[0].ReferencedConfiguration;
        var views=InspectionViews(page,model,config);
        if(views.Length==0) return;
        var label=model.GetTitle()+" ["+config+"] · 检验 · ";
        void Report(string target,string message,bool? state=null)
        {
            var title=label+target;
            page.Coverage.Set(title,state);
            if(state!=true && !findings.Contains(title+" · "+message)) findings.Add(title+" · "+message);
        }
        try
        {
            var marks=ReadInspectionMarks(page,views,model,stop);
            var sheetViews=page.Pages.Where(p=>p.Skip(1).OfType<IView>().Any(views.Contains))
                .Select(p=>p.FirstOrDefault() as IView).Where(v=>v!=null);
            var actual=new List<(string Text,string Binding)>();
            var heightGroups=new HashSet<(string Text,string Binding)>();
            foreach(var info in views.Concat(sheetViews).Distinct()
                .SelectMany(v=>page.Notes(v)).Where(n=>!n.IsBomBalloon()))
            {
                stop.ThrowIfCancellationRequested();
                var text=Rules.ProcessText(info.GetText());
                var link=info.PropertyLinkedText??"";
                var field=Rules.InspectionFields.FirstOrDefault(k=>Regex.IsMatch(link,
                    @"^\$(?:PRP|PRPSHEET|PRPVIEW):"""+Regex.Escape(k)+@"""$",RegexOptions.IgnoreCase));
                if(field!=null && Rules.ProcessValue(text)) text=field+" "+text;
                text=InspectionRequirementText(text);
                if(!Rules.InspectionText(text) && field==null && !inspectionInstructions.Any(s=>InspectionRequirementText(s.Text)==text))
                    continue;
                if(info.GetAnnotation() is not IAnnotation a || a.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden ||
                    !page.OnPaper(a) || page.Dangling(a)) continue;
                var attached=SurfaceReferences(page.Attached(a));
                var entry=(Text:text,Binding:Binding(model,attached));
                actual.Add(entry);
                if(entry.Binding==null || !Rules.EqualHeightText(text) || attached.Length<2) continue;
                try
                {
                    if(VerifyHeightGroup(text,attached,page,views,stop)) heightGroups.Add(entry);
                }
                catch(COMException ex) when(!Rules.IsDraftDisconnect(ex.ErrorCode))
                {
                    PluginDiagnosticLog.Record("等高组作用面与基准",ex.ToString());
                }
            }
            var key=model.GetPathName()+"|"+config;
            if(inspectionRead && complete) page.CompleteInspectionScopes.Add(key);
            else page.CompleteInspectionScopes.Remove(key);
            if(marks.Length==0 && modelInspections.Count==0 && originalInspections.Length==0 &&
                inspectionInstructions.Count==0 && actual.Count==0 && inspectionRead) return;
            page.Inspections[key]=marks;
            page.InspectionRequirements[key]=inspectionInstructions.Concat(actual)
                .Select(x=>x.Text+"|"+(x.Binding??"")).Distinct(StringComparer.Ordinal).OrderBy(x=>x,StringComparer.Ordinal).ToArray();
            if(!inspectionRead || !complete)
                Report("原始来源","原生检验标识或模型配置读取不完整，请核对原始图档。");
            ReviewEqualHeights(marks,actual,heightGroups,Report);
            foreach(var source in modelInspections)
            {
                var related=marks.Where(mark=>source.ModelParameter!=null && mark.ModelParameter==source.ModelParameter &&
                    source.Binding!=null && mark.Binding==source.Binding && mark.Valid && mark.Printed &&
                    source.Control!=null && mark.Control==source.Control && DrawingInspection.SameValue(source.Value,mark.Value))
                    .ToArray();
                bool covered=related.Any(mark=>CoversInspection(source,mark));
                if(Rules.EqualHeightText(source.Text) && source.Flags==0 && source.Numbers.Length==0) continue;
                Report("模型尺寸 "+source.Name,covered?"已核对":
                    "未核实同一实体上的检验要求、编号、读数和设计公差，请核对模型与图面。",covered?true:null);
            }
            foreach(var old in originalInspections)
            {
                var related=marks.Where(m=>m.Key==old.Key && m.Valid && m.Printed &&
                    (old.ModelParameter!=null?m.ModelParameter==old.ModelParameter:m.View==old.View && m.Name==old.Name)).ToArray();
                var checkedMark=related.Any(m=>CoversInspection(old,m) && m.Control==old.Control &&
                    m.Reference==old.Reference && DrawingInspection.SameValue(old.Value,m.Value));
                if(checkedMark) continue;
                if(Rules.EqualHeightText(old.Text))
                {
                    Report("等高原标注 "+old.Label,"原尺寸、单件公差、等高限定或实体引用发生变化，请复核原图。");
                    continue;
                }
                Report("原检验尺寸 "+old.Label,"未核实编号、原生标识、实体关联或公差已完整保留，请检查原视图与当前视图。");
                if(inspectionRead && related.Any(m=>m.View==old.View && m.Name==old.Name && m.Control!=null &&
                    !double.IsNaN(m.Value)))
                    throw new DrawingToolException("原检验尺寸「"+old.Label+"」的标识、尺寸或控制要求已变化，当前草稿未提交。");
            }
            foreach(var mark in marks.Where(m=>m.Flags!=0 || m.Numbers.Length>0 || Rules.InspectionText(m.Text) && !Rules.EqualHeightText(m.Text)))
            {
                if(!mark.Valid || !mark.Printed || double.IsNaN(mark.Value) || mark.Control==null)
                    Report(mark.Label,"检验尺寸的可见性、实体关联、读数或公差未核实。");
                else if(mark.Reference && !Rules.ExplicitReferenceAcceptance(mark.Text))
                    Report(mark.Label,"该项以参考尺寸表达，请核对原设计是否明确将其用于验收。");
                else if(mark.OnDerived)
                    Report(mark.Label+" 隐蔽部位","请核对剖切路径或局部母图、测量方向与基准的关系。");
                else Report(mark.Label,"已核对",true);
            }
            var numbered=marks.SelectMany(m=>m.Numbers.Select(number=>(Number:number,Mark:m)))
                .GroupBy(p=>p.Number,StringComparer.OrdinalIgnoreCase);
            foreach(var group in numbered.Where(g=>g.Count()>1))
            {
                var sameIdentity=group.All(x=>x.Mark.Key!=null) && group.Select(x=>x.Mark.Key).Distinct().Count()==1 &&
                    group.Select(x=>x.Mark.Control).Distinct().Count()==1;
                Report("编号 "+group.Key,sameIdentity?
                    "同一检验项出现在多个视图，请保留原编号并核对是否有必要重复显示。":
                    "检验编号对应的实体或控制要求不同，或存在未核实引用，请核对各处归属。");
            }

            var requirements=inspectionInstructions.Concat(actual).Distinct().ToArray();
            foreach(var item in requirements)
            {
                if(inspectionInstructions.Contains(item))
                {
                    bool shown=actual.Any(a=>a.Text==InspectionRequirementText(item.Text) &&
                        (item.Binding==null || a.Binding==item.Binding));
                    Report("原始要求「"+item.Text+"」",shown?"已核对":"图面未找到一致的检验说明及其适用对象。",shown?true:null);
                }

                var ids=Rules.InspectionNumbers(item.Text);
                var associated=marks.Where(m=>m.Valid && m.Printed && !m.Reference &&
                    (item.Binding!=null?item.Binding==m.Binding:ids.Length>0 && ids.Intersect(m.Numbers).Any())).ToArray();
                var identical=actual.Any(a=>a.Text==InspectionRequirementText(item.Text) &&
                    (item.Binding==null || item.Binding==a.Binding));
                var groupText=string.Join(" ",actual.Where(a=>item.Binding!=null && a.Binding==item.Binding ||
                    ids.Length>0 && Rules.InspectionNumbers(a.Text).Intersect(ids).Any()).Select(a=>a.Text)
                    .Concat(new[]{item.Text}));
                bool Detailed(string field)=>Regex.IsMatch(groupText,@"(?:"+field+@")\s*[:：]?\s*(?:[A-Z0-9±⌀ØφΦ]|沿|从|垂直|平行|内侧|外侧|端面|距|正向|反向)");
                var direction=Detailed("方向|沿|轴线");
                var position=Detailed("位置|测点|测量面|测量截面|距");
                var measuring=Regex.Match(item.Text,@"(?:检验基准|测量基准)\s*[:：]?\s*(?<basis>[A-Z]\d*(?:\s*[-、+＋]\s*[A-Z]\d*)*)");
                var machining=Regex.Match(item.Text,@"(?:加工基准|装夹基准)\s*[:：]?\s*(?<basis>[A-Z]\d*(?:\s*[-、+＋]\s*[A-Z]\d*)*)");
                if(Regex.IsMatch(item.Text,"测量基准|检验基准"))
                {
                    bool verified=measuring.Success && MatchInspectionBasis(page,views,measuring.Groups["basis"].Value.Replace('-',' '));
                    Report("测量基准「"+item.Text+"」",verified?"已核对":
                        "未核实同一基准符号及实际基准面，请核对测量方向和适用实体。",verified?true:null);
                    if(measuring.Success && machining.Success &&
                        measuring.Groups["basis"].Value!=machining.Groups["basis"].Value)
                    {
                        bool converted=verified && MatchInspectionBasis(page,views,machining.Groups["basis"].Value.Replace('-',' ')) &&
                            direction && identical && Regex.IsMatch(groupText,@"(?:换算|转换|偏移|基准差)\s*[:：]?\s*(?:[A-Z]\s*[+\-＝=]|[+\-]?\d+)")
                            && associated.Length>0;
                        Report("不同基准「"+item.Text+"」","请核对原设计指定的基准换算依据、对应尺寸及测量方向。",converted?true:null);
                    }
                }
                if(Regex.IsMatch(item.Text,"量棒|跨棒|检具|专用量具|测量方法|检测方法|检验方法"))
                {
                    bool gauge=Regex.IsMatch(groupText,@"(?:量棒|量针|检具|量具|跨棒|测量方法|检验方法|检测方法)\s*[:：]?\s*(?:[A-Za-z0-9φΦØ⌀]|三坐标|卡尺|千分尺|塞规|通止规|投影仪)");
                    Report("测量方法「"+item.Text+"」","请核对量具规格、测点、方向及同一实体的控制尺寸。",
                        identical && gauge && position && direction && associated.Length>0?true:null);
                }
                if(Regex.IsMatch(item.Text,"抽检|全检|首件检验|检验频次|逐件"))
                {
                    var count=associated.Where(m=>!string.IsNullOrEmpty(m.Binding)).Select(m=>m.Binding).Distinct().Count();
                    var qty=Regex.Match(groupText,@"(?:共|总数|数量)\s*[:：]?\s*(\d+)");
                    var sample=Regex.Match(groupText,@"(?:抽检|抽样|每批抽取)\s*[:：]?\s*(\d+)\s*(件|处|孔|%)");
                    bool known=qty.Success && int.TryParse(qty.Groups[1].Value,out var total) && total==count && count>0;
                    var all=Regex.IsMatch(groupText,"全检|逐件");
                    var selection=sample.Success && int.TryParse(sample.Groups[1].Value,out var size) &&
                        size>0 && size<=(sample.Groups[2].Value=="%"?100:count);
                    var first=groupText.Contains("首件检验") && Regex.IsMatch(groupText,"每批|换线|换型|开机|每班");
                    Report("检验范围「"+item.Text+"」","请核对该组实际实体数量、抽检频次、适用条件与代表测点。",
                        known && identical && (all || position && (selection || first))?true:null);
                }
            }
        }
        catch(COMException ex) when(!Rules.IsDraftDisconnect(ex.ErrorCode))
        {
            PluginDiagnosticLog.Record("工程图检验规则",ex.ToString());
            Report("读回","部分检验标识或实体引用无法读回，请核对原图。");
        }
    }

    private static string InspectionRequirementText(string text)
    {
        foreach(var field in Rules.InspectionFields)
        {
            var pattern="^"+Regex.Escape(field)+@"\s*[:：]\s*";
            if(Regex.IsMatch(text,pattern)) return Regex.Replace(text,pattern,field+" ",RegexOptions.None);
        }
        return text;
    }

    private static bool CoversInspection(DrawingInspection.Mark source,DrawingInspection.Mark actual)=>
        source.Flags==actual.Flags && source.Numbers.SequenceEqual(actual.Numbers,StringComparer.OrdinalIgnoreCase) &&
        (Rules.EqualHeightText(source.Text) ? source.Text==actual.Text :
            !Rules.InspectionText(source.Text) || actual.Text.Contains(source.Text));
}
