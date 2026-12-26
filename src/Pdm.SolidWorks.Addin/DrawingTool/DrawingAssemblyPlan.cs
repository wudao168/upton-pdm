using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using Rules=Upton.Pdm.SolidWorks.Drawing.DrawingAnnotationRules;

namespace Upton.Pdm.SolidWorks.Drawing;

// AS01～AS19 仅保留数值证据。无须激活子装配配置、解除压缩或改变装配姿态。
internal sealed class DrawingAssemblyPlan
{
    internal string Source,Config,Kind;
    internal int WorkUp,Mount,FunctionalFront,Explosions;
    internal bool Complete=true,Weld,NeedsSection;
    internal readonly double[] Low=Enumerable.Repeat(double.PositiveInfinity,3).ToArray();
    internal readonly double[] High=Enumerable.Repeat(double.NegativeInfinity,3).ToArray();
    internal readonly List<string> Reviews=new();
    internal readonly Dictionary<string,(long Length,long Stamp,string Version)> Inputs=new(StringComparer.OrdinalIgnoreCase);
    // 包含轻化但有真实路径的实例，排除本次配置已压缩的组件。
    internal readonly HashSet<string> ActiveComponentPaths=new(StringComparer.OrdinalIgnoreCase);
    internal readonly List<string> Requirements=new();
    internal readonly Dictionary<string,string> DesignValues=new(StringComparer.Ordinal);
    internal string SectionTarget;
    internal bool Exact=>Complete && Enumerable.Range(0,3).All(i=>High[i]>Low[i]);
    internal bool HasExtent=>Enumerable.Range(0,3).All(i=>High[i]>Low[i]);

    internal static DrawingAssemblyPlan Read(IModelDoc2 model,string config,CancellationToken stop,bool generating)
    {
        var plan=new DrawingAssemblyPlan {Source=model.GetPathName(),Config=config};
        if(model is not IAssemblyDoc assembly || string.IsNullOrEmpty(config) ||
            !string.Equals(model.ConfigurationManager.ActiveConfiguration?.Name,config,StringComparison.OrdinalIgnoreCase))
        {
            if(generating) throw new DrawingToolException("装配体活动配置与选定配置不同，请核对配置后重新出图。");
            plan.Complete=false;
            plan.Reviews.Add("AS02 装配体活动配置与视图不一致，保留当前配置，请核对引用。");
            return plan;
        }
        var props=model.Extension.CustomPropertyManager[config];
        var shared=model.Extension.CustomPropertyManager[""];
        string Property(string name)
        {
            foreach(var manager in new[]{props,shared})
            {
                if(manager==null) continue;
                manager.Get4(name,true,out var raw,out var value);
                if(!string.IsNullOrWhiteSpace(value)) return value.Trim();
                if(!string.IsNullOrWhiteSpace(raw)) return raw.Trim();
            }
            return "";
        }
        plan.WorkUp=Rules.DirectedAxis(Property(Rules.WorkUpProperty));
        plan.Mount=Rules.DirectedAxis(Property(Rules.MountingNormalProperty));
        plan.FunctionalFront=Rules.DirectedAxis(Property("主视方向"));
        string kind=Property("图纸类型")+" "+Property("物料名称");
        plan.Weld=kind.Contains("焊接") || kind.Contains("焊合");
        plan.Kind=plan.Weld?"焊接装配图":kind.Contains("部装")?"部装图":kind.Contains("总装")?"总装图":"装配图";
        plan.SectionTarget=new[]{"剖切位置","装配剖视"}.Select(Property)
            .FirstOrDefault(value=>value.Length>0 && value!="否" && value!="无" && value!="0");
        plan.NeedsSection=plan.SectionTarget!=null;
        foreach(var key in new[]{"安装孔","安装基准","接口尺寸","中心高","中心距","工作位置","装配间隙","行程","最小行程","最大行程","可调范围","配合尺寸"})
            if(Property(key) is string control && control.Length!=0)
            {
                plan.Requirements.Add(key);
                plan.DesignValues[key]=control;
            }
        plan.Explosions=assembly.GetExplodedViewCount2(config);
        if(plan.Explosions>1) plan.Reviews.Add("AS08 配置中有多个爆炸状态，请指定合适的装配表达。");
        if(assembly.GetComponents(false) is not object[] components || components.Length==0)
        {
            plan.Complete=false;
            plan.Reviews.Add("AS02 未读取到可核实的装配组件。");
            return plan;
        }
        var unresolved=0;
        foreach(var entry in components)
        {
            stop.ThrowIfCancellationRequested();
            if(entry is not IComponent2 component) {++unresolved;continue;}
            if(component.IsSuppressed()) continue;
            var file=component.GetPathName();
            if(generating && !string.IsNullOrWhiteSpace(file)) plan.ActiveComponentPaths.Add(file);
            if(component.GetModelDoc2() is not IModelDoc2 child)
            {++unresolved;continue;}
            if(string.IsNullOrEmpty(file))
            {
                if(generating && child.GetSaveFlag())
                    throw new DrawingToolException("装配组件「"+child.GetTitle()+"」有未保存修改，请保存后出图。");
                ++unresolved;
                continue;
            }
            if(generating && !plan.Inputs.ContainsKey(file))
            {
                if(child.GetSaveFlag()) throw new DrawingToolException("装配组件「"+child.GetTitle()+"」有未保存修改，请保存后出图。");
                var info=new FileInfo(file);
                if(!info.Exists) {++unresolved;continue;}
                var version=DrawingBatchJournal.Version(file,stop);
                if(version==null) plan.Reviews.Add("AS02 组件「"+info.Name+"」内容版本无法完整核实，请复核引用。");
                plan.Inputs.Add(file,(info.Length,info.LastWriteTimeUtc.Ticks,version));
            }
            if(child is IAssemblyDoc) continue;
            if(child is not IPartDoc || component.Transform2?.ArrayData is not double[] m || m.Length<13 || m[12]<=0)
            {++unresolved;continue;}
            if(component.GetBodies3((int)swBodyType_e.swSolidBody,out _) is not object[] bodies || bodies.Length==0)
            {++unresolved;continue;}
            foreach(var candidate in bodies)
            {
                if(candidate is not IBody2 body) {++unresolved;continue;}
                for(int axis=0;axis<3;++axis)
                for(int sign=-1;sign<=1;sign+=2)
                {
                    if(!body.GetExtremePoint(sign*m[axis],sign*m[axis+3],sign*m[axis+6],out var x,out var y,out var z) ||
                        Rules.ProjectPoint(new[]{x,y,z},m) is not double[] q)
                    {++unresolved;continue;}
                    if(sign<0) plan.Low[axis]=Math.Min(plan.Low[axis],q[axis]);
                    else plan.High[axis]=Math.Max(plan.High[axis],q[axis]);
                }
            }
        }
        plan.Complete=unresolved==0 && plan.HasExtent;
        if(!plan.Complete) plan.Reviews.Add("AS02/10 有组件引用、轻化实体或变换未能核实，请检查配置及外形尺寸。");
        return plan;
    }

    internal void VerifySource(CancellationToken stop)
    {
        foreach(var input in Inputs)
        {
            var file=new FileInfo(input.Key);
            stop.ThrowIfCancellationRequested();
            if(!file.Exists || file.Length!=input.Value.Length || file.LastWriteTimeUtc.Ticks!=input.Value.Stamp ||
                input.Value.Version!=null && input.Value.Version!=DrawingBatchJournal.Version(input.Key,stop))
                throw new DrawingToolException("出图期间装配引用「"+file.Name+"」有变化，本件未提交。");
        }
    }

    internal Rules.MainOrientation Orientation(double width,double height)
    {
        if(!Exact) return null;
        var plan=new Rules.MainOrientation(High.Zip(Low,(a,b)=>a-b).ToArray(),true)
        { WorkUp=WorkUp,MountNormal=Mount,AssemblyFront=FunctionalFront,SourcePath=Source,Configuration=Config };
        plan.Select(width,height);
        return plan;
    }

    internal bool Range(IView v,bool horizontal,out int axis,out double start,out double end)
    {
        start=end=0;
        axis=-1;
        if(!Exact || v.IsExploded() || v.IsBroken() || v.IsCropped() || v.GetSection()!=null || v.GetDetail()!=null ||
            v.ModelToViewTransform?.ArrayData is not double[] m || m.Length<13 || !(m[12]>0)) return false;
        int column=horizontal?0:1,dir=Rules.ViewAxis(m,column);
        axis=Math.Abs(dir)-1;
        if(axis<0) return false;
        start=m[column+9]+m[12]*(dir>0?Low[axis]:-High[axis]);
        end=m[column+9]+m[12]*(dir>0?High[axis]:-Low[axis]);
        return end>start;
    }
}

internal sealed partial class DrawingDimensioner
{
    private bool AssemblyTotal(IView view,DrawingAssemblyPlan plan,bool horizontal,int axis,double lo,double hi,
        IEnumerable<IDisplayDimension> displayed)
    {
        var value=plan.High[axis]-plan.Low[axis];
        foreach(var span in ReadLinearSpans(view,displayed.ToArray()))
        {
            var d=span.Dimension;
            if(span.Horizontal==horizontal && Rules.MeasuredExtremes(span.Start,span.End,lo,hi,view.ScaleDecimal) &&
                EquivalentValue(audit?.Value(d)??ReadValue(d),value) && SheetRefs(d).Length>=2 &&
                (audit==null || Qualified(view,d))) return true;
        }
        return false;
    }

    internal void AssemblyDimensions(IView[] views,DrawingAssemblyPlan plan,List<string> findings)
    {
        if(!plan.Exact) return;
        var candidates=views.Where(v=>!DrawingSheetLayout.Isometric(v) && v.ReferencedDocument is IAssemblyDoc &&
            !v.IsExploded() && !v.IsBroken() && !v.IsCropped() && v.GetSection()==null && v.GetDetail()==null)
            .Select(v=>ReadGeometry(v,true)).ToArray();
        var taken=new HashSet<int>();
        var ranges=new List<(ViewGeometry G,bool H,int Axis,double Low,double High)>();
        foreach(var g in candidates)
        foreach(var h in new[]{true,false})
        {
            if(!plan.Range(g.View,h,out int axis,out var low,out var high)) continue;
            ranges.Add((g,h,axis,low,high));
            if(AssemblyTotal(g.View,plan,h,axis,low,high,g.OriginalDimensions)) taken.Add(axis);
        }
        foreach(var item in ranges)
        {
            stop.ThrowIfCancellationRequested();
            int i=item.Axis;
            if(taken.Contains(i)) continue;
            var g=item.G;
            var box=g.Bounds;
            var h=item.H;
            var delta=Rules.StationTolerance*g.Scale;
            // 可见端边与同一极值的顶点都能作为量测引用，保留前仍核实真实读数和两端实体。
            var anchors=g.Vertices.Concat(g.OutlineVertices).Concat(g.Lines
                .Where(l=>l.Entity is IEdge && l.Aligned(!h) &&
                    Math.Abs(l.Start[h?0:1]-l.End[h?0:1])<=delta)
                .Select(l=>new Anchor(l.Entity,(l.Start[0]+l.End[0])/2,(l.Start[1]+l.End[1])/2))).ToArray();
            var a=anchors.Where(p=>Math.Abs(Coordinate(p,h)-item.Low)<=delta).ToArray();
            var b=anchors.Where(p=>Math.Abs(Coordinate(p,h)-item.High)<=delta).ToArray();
            PluginDiagnosticLog.Record("AS10 装配外形端点",g.View.GetName2()+" · "+(h?"水平":"垂直")+" · 可见候选 "+
                anchors.Length+" · 两端 "+a.Length+"/"+b.Length+" · 整体 "+Millimetres(plan.High[i]-plan.Low[i]));
            if(a.Length==0 || b.Length==0) continue;
            var distance=pitch.First+pitch.Step;
            foreach(bool positive in new[]{h,!h})
            {
                var x=h?(item.Low+item.High)/2:positive?box.Right+distance:box.Left-distance;
                var y=!h?(item.Low+item.High)/2:positive?box.Top+distance:box.Bottom-distance;
                if(!CanPlace(x,y)) continue;
                var first=a.OrderBy(p=>p.Entity is IVertex?0:1).ThenBy(p=>Math.Abs(Coordinate(p,!h)-(h?y:x))).First();
                var last=b.OrderBy(p=>p.Entity is IVertex?0:1).ThenBy(p=>Math.Abs(Coordinate(p,!h)-(h?y:x))).First();
                var size=plan.High[i]-plan.Low[i];
                bool Attached(IDisplayDimension d)
                {
                    var refs=SheetRefs(d);
                    return (refs.Length==2 && !Equals(first.Entity,last.Entity) && refs.Contains(first.Entity) && refs.Contains(last.Entity)) ||
                        AssemblyTotal(g.View,plan,h,i,item.Low,item.High,new[]{d});
                }
                if(!TryCreate(g,first.Entity,last.Entity,size,
                    h?swDimensionType_e.swHorLinearDimension:swDimensionType_e.swVertLinearDimension,
                    ()=> (h?document.AddHorizontalDimension2(x,y,0):document.AddVerticalDimension2(x,y,0)) as IDisplayDimension,
                    verify:Attached)) continue;
                taken.Add(i);
                break;
            }
        }
        if(taken.Count<3) findings.Add("AS10 部分外形未取得可靠的可见端点，请核对总长、总宽和总高。");
    }

    // AS07/MB10 仅使用设计指定且可独立定位的轴，位置由母视图变换得到。
    internal bool CheckTargetSection(IView[] views,string target,string label,List<string> findings)
    {
        var candidates=SectionMothers(views.Where(v=>!DrawingSheetLayout.Isometric(v) && v.GetSection()==null &&
            v.GetDetail()==null && !v.IsExploded() && !v.IsCropped() && !v.IsBroken()),v=>v).ToArray();
        bool matched=false;
        foreach(var v in candidates)
        {
            if(v.GetVisibleComponents() is not object[] components) continue;
            var axes=new List<(double[] Axis,IEdge Edge)>();
            foreach(var component in components.OfType<Component2>())
            {
                if(component.Transform2?.ArrayData is not double[] m ||
                    v.GetVisibleEntities2(component,(int)swViewEntityType_e.swViewEntityType_Edge) is not object[] edges) continue;
                foreach(var edge in edges.OfType<IEdge>())
                {
                    if(edge.GetCurve() is not ICurve c || !c.IsCircle() || c.CircleParams is not double[] a || a.Length<7) continue;
                    var names=AdjacentFaces(edge).Select(x=>(x.GetFeature() as IFeature)?.Name).Where(x=>!string.IsNullOrEmpty(x));
                    if(!names.Any(x=>target==x || target==component.Name2+"/"+x) && target!=component.Name2) continue;
                    var p=Rules.ProjectPoint(a,m);
                    var z=Rules.ProjectPoint(new[]{a[0]+a[3],a[1]+a[4],a[2]+a[5]},m);
                    if(p==null || z==null || m.Length<13 || Math.Abs(m[12]-1)>1e-8) continue;
                    var axis=new[]{p[0],p[1],p[2],z[0]-p[0],z[1]-p[1],z[2]-p[2],a[6]};
                    if(!axes.Any(x=>SameAxis(x.Axis,axis))) axes.Add((axis,edge));
                }
            }
            if(axes.Count!=1) continue;
            var anchor=axes[0];
            if(views.Any(s=>s.GetSection() is IDrSection cut && Equals(cut.GetView(),v) &&
                CutPasses(v,cut,anchor.Axis) && DrawingDerivedViews.SameSource(s,v) &&
                AxialProjection(s,anchor.Axis,out _,out _))) { matched=true;break; }
            if(audit!=null || views.Any(s=>s.GetSection()!=null)) continue;
            var parent=ReadGeometry(v,true);
            var rim=parent.Circles.FirstOrDefault(r=>Equals(r.Entity,anchor.Edge));
            if(rim.Entity==null) continue;
            var family=DrawingOrthographicViews.Identify(candidates);
            if(family?.Front==v)
            {
                layoutFront=parent;
                layoutTop=ReadGeometry(family.Top,true);
                layoutSide=ReadGeometry(family.Side,true);
                AllowSectionSubstitution=true;
            }
            var mouth=new Anchor(anchor.Edge,rim.X,rim.Y,rim.Diameter,anchor.Axis);
            matched=TryPartialSection(parent,mouth,g=>g.View.GetSection() is IDrSection section &&
                section.GetView() is IView mother && CutPasses(mother,section,anchor.Axis) &&
                AxialProjection(g.View,anchor.Axis,out _,out _) && g.Lines.Count>0);
            if(matched)
            {
                FinalizeSectionSlots(SheetModelViews((IDrawingDoc)document).ToArray(),findings);
                break;
            }
        }
        audit?.Coverage.Set(label+" 剖切位置 "+target,matched?true:null);
        if(!matched) findings.Add(label+" 未核实唯一剖切目标「"+target+"」及剖切方向，请核对装配基准和内部表达。");
        return matched;
    }

    internal static bool AssemblyParameter(IModelDoc2 model,IView view,IDisplayDimension d,out IDimension parameter)
    {
        parameter=null;
        var selection=d.GetNameForSelection();
        var key=Rules.ReadbackKey(selection,view.GetName2(),out var source);
        if(!source || key==null || model.Parameter(key) is not IDimension dim) return false;
        var owner=selection.Split('@')[2];
        if(!string.Equals(Path.GetFileNameWithoutExtension(model.GetPathName()),owner,StringComparison.OrdinalIgnoreCase) &&
           !string.Equals(Path.GetFileName(model.GetPathName()),owner,StringComparison.OrdinalIgnoreCase)) return false;
        parameter=dim;
        return true;
    }

    private void AssemblyControl(IView[] views,DrawingAssemblyPlan plan,string key,string title,List<string> findings)
    {
        var value=plan.DesignValues[key];
        var label=title+" "+key+"「"+value+"」";
        var model=(IModelDoc2)views[0].ReferencedDocument;
        var numeric=System.Text.RegularExpressions.Regex.Match(value,@"^\s*(?<n>[+-]?\d+(?:[.,]\d+)?)\s*(?:mm|毫米)?\s*$");
        var actual=new HashSet<object>();
        // AS17 仅在明确给出两个极限并且模型分别关联时认可范围。位置快照、示意线不能代替。
        var limits=key=="可调范围" ? System.Text.RegularExpressions.Regex.Match(value,
            @"^\s*([+-]?\d+(?:\.\d+)?)\s*(?:mm|毫米)?\s*(?:至|到|～|~|…|—|-)\s*([+-]?\d+(?:\.\d+)?)\s*(?:mm|毫米)?\s*$") : null;
        bool lower=false,upper=false;
        bool ok=false,wrong=false;
        foreach(var v in views.Where(v=>!v.IsExploded() && !DrawingSheetLayout.Isometric(v)))
        foreach(var d in audit.Dimensions(v))
        {
            if(!Qualified(v,d) || audit.ModelParameterName(d) is not string name) continue;
            var mark=name+" "+CheckedText(d);
            var parts=name.Split('@');
            var exact=parts.Length>=2 && value==parts[0]+"@"+parts[1];
            var limit=limits?.Success==true && (parts.Contains("最小行程") || parts.Contains("最大行程"));
            if(!exact && !limit && !parts.Contains(key) && !CheckedText(d).Contains(key)) continue;
            if(key=="行程" && (mark.Contains("最大行程") || mark.Contains("最小行程"))) continue;
            var refs=audit.Attached(audit.Annotation(d));
            var read=audit.Value(d);
            if(double.IsNaN(read) || double.IsInfinity(read) || IsOrdinate(d) && !audit.CheckedOrdinates.ContainsKey(d)) continue;
            if(key=="可调范围")
            {
                if(!limit || !LinearOrOrdinate(d) || refs.Where(r=>r is IVertex or IFace2 or IEdge).Distinct().Count()<2) continue;
                bool Number(int i,out double x)=>double.TryParse(limits.Groups[i].Value,System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture,out x);
                if(!Number(1,out var lo) || !Number(2,out var hi) || lo>=hi) continue;
                if(parts.Contains("最小行程") && !parts.Contains("最大行程")) lower|=EquivalentValue(read,lo/1000);
                if(parts.Contains("最大行程") && !parts.Contains("最小行程")) upper|=EquivalentValue(read,hi/1000);
                continue;
            }
            if(numeric.Success && !LinearOrOrdinate(d) && audit.Kind(d)!=swDimensionType_e.swDiameterDimension) continue;
            if(numeric.Success && double.TryParse(numeric.Groups["n"].Value.Replace(',','.'),
                System.Globalization.NumberStyles.Float,System.Globalization.CultureInfo.InvariantCulture,out var n) &&
                !EquivalentValue(read,n/1000))
            {
                if(parts.Contains(key)) wrong=true;
                continue;
            }
            var bound=refs.Where(e=>e is IEdge or IFace2 or IVertex).Distinct().ToArray();
            if(key=="安装孔")
            {
                foreach(var edge in bound.OfType<IEdge>().Where(e=>e.GetCurve() is ICurve c && c.IsCircle())) actual.Add(edge);
                continue;
            }
            if(key=="配合尺寸" && !Rules.FitEvidence(CheckedText(d))) continue;
            if(key=="安装基准" && !exact && !mark.Contains(value)) continue;
            if(!exact && !numeric.Success && !mark.Contains(value)) continue;
            if(bound.Length>=(key is "安装基准" or "配合尺寸"?1:2)) ok=true;
        }
        if(key=="可调范围") ok=lower && upper;
        if(key=="安装孔")
        {
            var qty=System.Text.RegularExpressions.Regex.Match(value,@"^\s*(\d+)\s*(?:×|[xX*-]|个|孔)");
            if(qty.Success && int.TryParse(qty.Groups[1].Value,out var count) && count==actual.Count)
                ok=actual.OfType<IEdge>().All(e=>e.GetCurve() is ICurve c && c.CircleParams is double[] p &&
                p.Length>=7 && Rules.MentionsDiameter(value,2*p[6]) && views.Any(v=>
                {
                    var linked=audit.Dimensions(v).Where(d=>Qualified(v,d) && audit.Attached(audit.Annotation(d)).Contains(e) &&
                        audit.ModelParameterName(d)!=null).ToArray();
                    bool Located(bool h)=>linked.Any(d=>audit.Kind(d)==(h?swDimensionType_e.swHorLinearDimension:swDimensionType_e.swVertLinearDimension)
                        && audit.Attached(audit.Annotation(d)).Any(r=>!Equals(r,e) && r is IEdge or IVertex or IFace2) ||
                        audit.Kind(d)==(h?swDimensionType_e.swHorOrdinateDimension:swDimensionType_e.swVertOrdinateDimension) &&
                        audit.CheckedOrdinates.ContainsKey(d));
                    return Located(true) && Located(false) && linked.Any(d=>Rules.MentionsDiameter(CheckedText(d),2*p[6]));
                }));
        }
        if(wrong) audit.ParameterConflicts.Add(label+" 与装配级设计参数不一致");
        audit.Coverage.Set(label,wrong?false:ok?true:null);
        if(!ok || wrong) findings.Add(label+(wrong?" 与当前配置的原生读数冲突。":" 未核实装配级参数、安装基准或全部实体，请保留原控制要求。"));
    }

    private void ReviewAssemblies(IView[] views,List<string> findings)
    {
        var tables=audit.Pages.SelectMany(p=>p.OfType<IView>()).SelectMany(v=>
            (v.GetTableAnnotations() as object[]??Array.Empty<object>()).OfType<ITableAnnotation>())
            .Where(t=>t is IBomTableAnnotation).Distinct().ToArray();
        foreach(var group in views.GroupBy(v=>(Model:(IModelDoc2)v.ReferencedDocument,Config:v.ReferencedConfiguration)))
        {
            var plan=DrawingAssemblyPlan.Read(group.Key.Model,group.Key.Config,stop,false);
            var label=group.Key.Model.GetTitle()+" ["+group.Key.Config+"] · ";
            var report=audit.Coverage;
            foreach(var message in plan.Reviews) report.Set(label+message,null);
            var covered=new HashSet<int>();
            var readable=new HashSet<int>();
            var uncertain=new HashSet<int>();
            foreach(var v in group.Where(v=>!DrawingSheetLayout.Isometric(v)))
            {
                var dims=audit.Dimensions(v);
                foreach(var h in new[]{true,false})
                {
                    if(!plan.Range(v,h,out int axis,out var low,out var high)) continue;
                    readable.Add(axis);
                    if(AssemblyTotal(v,plan,h,axis,low,high,dims)) covered.Add(axis);
                    else if(dims.Any(d=>LinearOrOrdinate(d) &&
                        EquivalentValue(audit.Value(d),plan.High[axis]-plan.Low[axis]))) uncertain.Add(axis);
                }
            }
            for(int i=0;i<3;i++)
            {
                var name=label+"AS10 "+new[]{"X","Y","Z"}[i]+" 向外形"+(plan.Exact?" "+Millimetres(plan.High[i]-plan.Low[i]):"");
                report.Set(name,covered.Contains(i)?true:readable.Contains(i) && !uncertain.Contains(i)?false:null);
            }
            var bom=tables.Where(t=>((IBomTableAnnotation)t).BomFeature is IBomFeature f &&
                !string.IsNullOrEmpty(f.GetReferencedModelName()) && DrawingEngine.SamePath(f.GetReferencedModelName(),plan.Source)).ToArray();
            var features=bom.Select(t=>((IBomTableAnnotation)t).BomFeature).Distinct().ToArray();
            report.Set(label+"AS25 材料明细表",features.Length==1?true:null);
            if(features.Length==1)
                report.Set(label+"AS26 顶层及直属组件",features[0].TableType==(int)swBomType_e.swBomType_TopLevelOnly &&
                    DrawingAssemblyAudit.SingleBomConfiguration(features[0],plan.Config)?true:null);
            if(!group.Any(DrawingSheetLayout.Isometric)) report.Set(label+"AS06 整体装配轴测视图",null);
            if(plan.NeedsSection) CheckTargetSection(group.ToArray(),plan.SectionTarget,label+"AS07",findings);
            if(plan.Requirements.Contains("可调范围") &&
                !(plan.Requirements.Contains("最小行程") && plan.Requirements.Contains("最大行程")))
                report.Set(label+"AS09/17 请核对限位配置或参数给出的上下限，不能只依据当前姿态",null);
            foreach(var key in plan.Requirements)
            {
                var rule=key switch
                {
                    "安装基准"=>"AS11", "安装孔"=>"AS12", "接口尺寸"=>"AS13", "装配间隙"=>"AS15",
                    "行程"=>"AS16", "最小行程" or "最大行程" or "可调范围"=>"AS17",
                    "配合尺寸"=>"AS19", _=>"AS14"
                };
                AssemblyControl(group.ToArray(),plan,key,label+rule,findings);
            }
            if(plan.Requirements.Count==0)
                report.Set(label+"AS28 请核对安装基准、对外接口及功能要求，模型未提供可直接对应的标识",null);
            if(plan.Explosions==1 && !group.Any(v=>v.IsExploded()))
                report.Set(label+"AS08 模型有爆炸状态，请核对装配关系表达",null);
        }
    }
}

internal sealed partial class DrawingEngine
{
    private void GenerateAssembly(IModelDoc2 document,IDrawingDoc drawing,IModelDoc2 source,DrawingAssemblyPlan plan,
        IView primary,DrawingToolOptions options,DrawingBounds frame,DrawingBounds title,DrawingBounds[] reserved,
        double width,double height,List<string> findings,DrawingGeometricControls geometric,bool freshProjection,
        DrawingDimensioner rules)
    {
        if(primary==null || !ReferenceEquals(app.IActiveDoc2,document) || !SamePath(Reference(primary),plan.Source) ||
            !string.Equals(primary.ReferencedConfiguration,plan.Config,StringComparison.OrdinalIgnoreCase))
            throw new DrawingSessionException("装配主视图、配置或活动文档已变化，本件未提交。");
        var views=CurrentViews(drawing).ToArray();
        PluginDiagnosticLog.Record("装配图",plan.Kind+" · "+plan.Config+" · "+plan.Inputs.Count+" 个引用文件");
        var prior=new HashSet<IDisplayDimension>(views.SelectMany(DrawingDimensioner.Dimensions));
        // 不导入所有组件的公差尺寸。仅审查本次新增原生标注，保留原图及预定义内容。
        var mask=(int)swInsertAnnotation_e.swInsertDimensionsMarkedForDrawing |
            (plan.Weld?(int)swInsertAnnotation_e.swInsertWelds:0);
        document.ClearSelection2(true);
        DrawingSheetLayout.PlaceNativeAnnotation(document,()=>drawing.InsertModelAnnotations3(0,mask,true,true,false,false));
        foreach(var v in views)
        foreach(var d in DrawingDimensioner.Dimensions(v).Where(d=>!prior.Contains(d)).ToArray())
        {
            stop.ThrowIfCancellationRequested();
            if(d.GetAnnotation() is not IAnnotation note) continue;
            try
            {
                if(DrawingDimensioner.AssemblyParameter(source,v,d,out _)) continue;
            }
            catch(COMException error)
            {
                PluginDiagnosticLog.Record("装配图尺寸引用",error.ToString());
                findings.Add("AS18 部分导入尺寸未能核实装配级参数，已隐藏，请对照模型复核。");
            }
            note.Visible=(int)swAnnotationVisibilityState_e.swAnnotationHidden;
            if(note.Visible!=(int)swAnnotationVisibilityState_e.swAnnotationHidden)
                throw new DrawingToolException("无法确认组件加工尺寸已从装配标注中排除，当前图未提交。");
        }
        if(geometric!=null && (geometric.HasMatchedNotes || geometric.HasInspectionInstructions))
        {
            var targets=views.Where(v=>!DrawingSheetLayout.Isometric(v) && SamePath(Reference(v),plan.Source) &&
                string.Equals(v.ReferencedConfiguration,plan.Config,StringComparison.OrdinalIgnoreCase)).ToArray();
            var noteTarget=geometric.ProcessTarget(source,targets,primary);
            if(noteTarget!=null && ReferenceEquals(app.IActiveDoc2,document))
            {
                stop.ThrowIfCancellationRequested();
                document.ClearSelection2(true);
                try
                {
                    if(document.Extension.SelectByID2(noteTarget.GetName2(),"DRAWINGVIEW",0,0,0,false,0,null,0))
                        DrawingSheetLayout.PlaceNativeAnnotation(document,()=>drawing.InsertModelAnnotations3(0,
                            (int)swInsertAnnotation_e.swInsertNotes,false,true,false,false));
                }
                finally { document.ClearSelection2(true); }
            }
        }
        // 独立等高说明也可能附着在装配级尺寸上，等原生说明导入后再记录和筛选。
        geometric?.PrepareInspections(drawing,source,plan.Config,findings,stop);
        rules.FilterImportedSketches(views,findings);
        if(!options.AutoDimension) return;
        if(plan.NeedsSection && rules.CheckTargetSection(views,plan.SectionTarget,"AS07",findings))
            views=CurrentViews(drawing).ToArray();
        rules.AssemblyDimensions(views.OrderByDescending(v=>v==primary).ToArray(),plan,findings);
        rules.ApplyDimensionPresentation(views,findings);
        DrawingSheetLayout.RefreshPlacement(document);
        var labels=rules.Arrange(views);
        if(!frame.Valid) frame=DrawingSheetLayout.WorkingArea(width,height,title);
        var iso=views.FirstOrDefault(DrawingSheetLayout.Isometric);
        if(iso!=null && plan.Explosions==1 && !iso.IsExploded() && iso.GetDisplayDimensionCount()==0 &&
            iso.GetBaseView()==null && options.AutoLayout)
        {
            iso.ShowExploded(true);
            DrawingSheetLayout.RefreshPlacement(document);
            var box=DrawingBounds.Read(iso);
            if(!iso.IsExploded() || !box.Valid || !frame.Contains(box,0) || title.Intersects(box,0) ||
                reserved.Any(r=>r.Intersects(box,0)) || views.Any(v=>v!=iso && DrawingBounds.Read(v).Intersects(box,0)) ||
                labels.Any(d=>d.Envelope.Intersects(box,0)))
            {
                iso.ShowExploded(false);
                DrawingSheetLayout.RefreshPlacement(document);
                if(iso.IsExploded()) throw new DrawingToolException("爆炸视图无法恢复到安全位置，当前图未提交。");
                findings.Add("AS08 爆炸状态占用必要空间，保留成型装配轴测图。");
            }
        }
        stop.ThrowIfCancellationRequested();
        RequireHost?.Invoke(document);
        var table=AssemblyTable(document,drawing,primary,views,plan,options.Template,frame,title,reserved,ref labels,findings,
            freshProjection,DrawingAnnotationRules.IsAutomaticScale(options.Scale),width,height);
        if(table==null) return;
        var bom=table.BomFeature;
        if(bom==null || !SamePath(bom.GetReferencedModelName(),plan.Source))
        { findings.Add("AS20 材料明细表的装配引用未核实，未自动编号。"); return; }
        if(!DrawingAssemblyAudit.SingleBomConfiguration(bom,plan.Config))
        { findings.Add("AS26 材料明细表的配置不一致，未自动编号。"); return; }
        if(views.Any(v=>(v.GetNotes() as object[]??Array.Empty<object>()).OfType<INote>().Any(n=>n.IsBomBalloon()))) return;
        // 先比较可见、能指到的不同组件及配置，重复实例不能挤占有独有信息的投影。
        var target=DrawingAssemblyAudit.BalloonTarget(views,iso,frame,labels,stop);
        if(target==null) return;
        target.SetKeepLinkedToBOM(true,bom.Name);
        document.ClearSelection2(true);
        try
        {
            if(!target.GetKeepLinkedToBOM() || !string.Equals(target.GetKeepLinkedToBOMName(),bom.Name,StringComparison.OrdinalIgnoreCase) ||
                !document.Extension.SelectByID2(target.GetName2(),"DRAWINGVIEW",0,0,0,false,0,null,0) ||
                drawing.CreateAutoBalloonOptions() is not IAutoBalloonOptions balloon)
            { findings.Add("AS20 无法核实气泡与明细表的关联，保留原表，请复核序号。"); return; }
            balloon.Layout=(int)swBalloonLayoutType_e.swDetailingBalloonLayout_Square;
            balloon.IgnoreMultiple=true;
            balloon.UpperTextContent=(int)swBalloonTextContent_e.swBalloonTextItemNumber;
            balloon.InsertMagneticLine=true;
            DrawingSheetLayout.PlaceNativeAnnotation(document,()=>drawing.AutoBalloon5((AutoBalloonOptions)balloon),"装配序号");
            DrawingAssemblyAudit.AlignNewBalloons(document,target,frame,views,reserved,title,
                table as ITableAnnotation,labels,rules.LeaderStep,findings,stop);
            DrawingAssemblyAudit.GroupFasteners(document,target,findings);
            if(!(target.GetNotes() as object[]??Array.Empty<object>()).OfType<INote>().Any(n=>n.IsBomBalloon()))
                findings.Add("AS21 原生气泡未能插入，请核对序号。");
        }
        finally { document.ClearSelection2(true); }
    }

    private IBomTableAnnotation AssemblyTable(IModelDoc2 document,IDrawingDoc drawing,IView front,IView[] views,
        DrawingAssemblyPlan plan,string template,DrawingBounds frame,DrawingBounds title,DrawingBounds[] reserved,
        ref IReadOnlyList<DrawingDimensionLabel> labels,List<string> findings,bool freshProjection,bool fitScale,double width,double height)
    {
        var existing=views.Prepend(drawing.GetFirstView() as IView).Where(v=>v!=null)
            .SelectMany(v=>(v.GetTableAnnotations() as object[]??Array.Empty<object>()).OfType<IBomTableAnnotation>())
            .Distinct().ToArray();
        if(existing.Length==1) return existing[0];
        if(existing.Length>1) {findings.Add("AS25 当前图页有多张材料明细表，保留原表，请指定序号来源。");return null;}
        var path=FormalTableTemplate(template,true);
        if(string.IsNullOrEmpty(path))
        {findings.Add("AS25 未找到唯一的正式材料明细表模板，请核对 SW 文件位置。");return null;}
        var gap=Rules.FirstDimensionOffset/2;
        var fixedBlocks=reserved.Append(title).Where(b=>b.Valid).Select(b=>b.Inset(-gap)).ToArray();
        DrawingBounds[] Obstacles(IReadOnlyList<DrawingDimensionLabel> sizes)=>views.Select(DrawingBounds.Read)
            .Concat(sizes.Select(l=>l.Envelope)).Where(b=>b.Valid).Select(b=>b.Inset(-gap)).Concat(fixedBlocks).ToArray();
        var obstacles=Obstacles(labels);
        var corner=(int)swBOMConfigurationAnchorType_e.swBOMConfigurationAnchor_BottomRight;
        foreach(bool anchor in new[]{true,false})
        {
            // 顶层明细表先按原生接口创建，再绑定并核对数量列的实际配置。
            var created=DrawingSheetLayout.PlaceNativeAnnotation(document,()=>front.InsertBomTable4(anchor,
                frame.Right-gap,title.Valid?title.Top+gap:frame.Bottom+gap,
                corner,(int)swBomType_e.swBomType_TopLevelOnly,null,path,false,0,false),"装配材料明细表");
            if(created==null)
            {
                PluginDiagnosticLog.Record("AS25 原生明细表",front.GetName2()+" · 原生未返回表格 · 模板锚点 "+anchor);
                if(anchor && !views.Prepend(drawing.GetFirstView() as IView).Where(v=>v!=null)
                    .Any(v=>(v.GetTableAnnotations() as object[]??Array.Empty<object>()).OfType<IBomTableAnnotation>().Any())) continue;
                break;
            }
            if(created is not ITableAnnotation table || table.GetAnnotation() is not IAnnotation a)
                throw new DrawingToolException("无法确认新建材料明细表的原生对象，未提交当前草稿。");
            if(created.BomFeature is IBomFeature bom && SamePath(bom.GetReferencedModelName(),plan.Source) &&
                !DrawingAssemblyAudit.SingleBomConfiguration(bom,plan.Config) && bom.SetConfigurations(true,null,new[]{plan.Config}))
                DrawingSheetLayout.RefreshPlacement(document);
            var (w,h)=DrawingAssemblyAudit.VisibleTableSize(table);
            bool Fits()
            {
                var box=DrawingAssemblyAudit.BalloonTableBounds(table,a,w,h);
                if(!box.Valid) return false;
                return frame.Contains(box,SheetTolerance) && !obstacles.Any(o=>o.Intersects(box,0));
            }
            if(Fits()) return created;
            PluginDiagnosticLog.Record("AS27 明细表净空",FormattableString.Invariant(
                $"{front.GetName2()} · 表宽 {w*1000:0.###} · 表高 {h*1000:0.###} · 图框 {frame.Width*1000:0.###}/{frame.Height*1000:0.###} · 原生锚点 {table.AnchorType}"));
            // 优先保留可用的原生锚点。移动本次新表时按实际锚点方向换算纸面位置。
            if(table.Anchored) table.Anchored=false;
            if(!table.Anchored && w>0 && h>0 && w<=frame.Width && h<=frame.Height)
            {
                var type=(swBOMConfigurationAnchorType_e)table.AnchorType;
                var dx=type is swBOMConfigurationAnchorType_e.swBOMConfigurationAnchor_TopRight or
                    swBOMConfigurationAnchorType_e.swBOMConfigurationAnchor_BottomRight?w:0;
                var dy=type is swBOMConfigurationAnchorType_e.swBOMConfigurationAnchor_TopLeft or
                    swBOMConfigurationAnchorType_e.swBOMConfigurationAnchor_TopRight?h:0;
                IEnumerable<DrawingBounds> Slots(DrawingBounds[] blocked)
                {
                    var xs=blocked.SelectMany(b=>new[]{b.Left-w,b.Right}).Append(frame.Right-w).Append(frame.Left)
                        .Where(x=>x>=frame.Left && x+w<=frame.Right+SheetTolerance).Distinct().OrderByDescending(x=>x);
                    var ys=blocked.SelectMany(b=>new[]{b.Bottom-h,b.Top}).Append(frame.Bottom).Append(frame.Top-h)
                        .Where(y=>y>=frame.Bottom && y+h<=frame.Top+SheetTolerance).Distinct()
                        .OrderBy(y=>Math.Abs(y-(title.Valid?title.Top+gap:frame.Bottom))).ToArray();
                    foreach(var x in xs)
                    foreach(var y in ys)
                    {
                        var box=new DrawingBounds(x,y,x+w,y+h);
                        if(!blocked.Any(o=>o.Intersects(box,0))) yield return box;
                    }
                }
                bool Place(DrawingBounds slot)=>a.SetPosition2(slot.Left+dx,slot.Bottom+dy,0) && Fits();
                foreach(var slot in Slots(obstacles))
                    if(Place(slot)) return created;
                if(freshProjection && drawing.GetCurrentSheet() is ISheet active && active.GetProperties2() is double[] sheetSettings &&
                    sheetSettings.Length>=5)
                {
                    var orthogonal=views.Where(v=>!DrawingSheetLayout.Isometric(v)).ToArray();
                    var family=DrawingOrthographicViews.Identify(orthogonal);
                    var iso=views.FirstOrDefault(DrawingSheetLayout.Isometric);
                    var positions=views.OrderBy(v=>v==front?0:1).Select(v=>(View:v,Point:v.Position as double[])).ToArray();
                    var visibleCounts=labels.Where(l=>l.View!=null).GroupBy(l=>l.View).ToDictionary(g=>g.Key,g=>g.Count());
                    var demand=new Rules.LayoutDemand(visibleCounts.Values.Sum(),0,0,0);
                    var border=DrawingSheetLayout.ViewBorder(width,height);
                    var originalMain=DrawingBounds.Read(front).Inset(border);
                    var minLong=Math.Min(demand.Target.Readable,Math.Max(originalMain.Width,originalMain.Height));
                    var minShort=Math.Min(Math.Min(.016,demand.Target.Readable*.30),Math.Min(originalMain.Width,originalMain.Height));
                    if(family!=null && family.Front==front && orthogonal.Length==3 && views.Length<=4 &&
                        originalMain.Valid && positions.All(item=>item.Point is {Length:>=2}) &&
                        orthogonal.All(v=>!v.IsBroken() && !v.IsCropped() && v.GetSection()==null && v.GetDetail()==null && !v.IsExploded()))
                    foreach(var slot in Slots(fixedBlocks).GroupBy(b=>b.Bottom).Select(g=>g.First())
                        .OrderByDescending(b=>Math.Max(b.Bottom-frame.Bottom,frame.Top-b.Top)).Take(2))
                    {
                        stop.ThrowIfCancellationRequested();
                        var lower=new DrawingBounds(frame.Left,frame.Bottom,frame.Right,slot.Bottom-gap);
                        var upper=new DrawingBounds(frame.Left,slot.Top+gap,frame.Right,frame.Top);
                        var area=lower.Height>=upper.Height?lower:upper;
                        if(!area.Valid) continue;
                        var accepted=false;
                        try
                        {
                            var layoutFindings=new List<string>();
                            DrawingSheetLayout.Apply(document,active,family,iso,area,title,width,height,sheetSettings[4]!=0,
                                fitScale,layoutFindings,null,area,v=>visibleCounts.TryGetValue(v,out var count)?count:0);
                            var mainBounds=DrawingBounds.Read(front).Inset(border);
                            if(!mainBounds.Valid || Math.Max(mainBounds.Width,mainBounds.Height)+SheetTolerance<minLong ||
                                Math.Min(mainBounds.Width,mainBounds.Height)+SheetTolerance<minShort) continue;
                            var relocated=views.SelectMany(v=>DrawingDimensioner.Dimensions(v)
                                .Select(d=>DrawingDimensionLabel.Read(v,d,d.GetAnnotation() as IAnnotation))
                                .Concat((v.GetNotes() as object[]??Array.Empty<object>()).OfType<INote>().Select(n=>
                                    DrawingDimensionLabel.ReadHoleNote(v,n)??DrawingDimensionLabel.ReadHoleNote(v,n,ordinary:true)))
                                .Concat(DrawingGeometricControls.FromView(v,true).Labels)).Where(l=>l!=null).ToArray();
                            if(layoutFindings.Count>0 || !ValidProjection(family,plan.Source,width,height) ||
                                views.Select(DrawingBounds.Read).Any(b=>!b.Valid || !area.Contains(b,SheetTolerance) || fixedBlocks.Any(f=>f.Intersects(b,0))) ||
                                !relocated.Select(l=>l.Text).OrderBy(t=>t).SequenceEqual(labels.Select(l=>l.Text).OrderBy(t=>t)) ||
                                relocated.Any(l=>!area.Contains(l.Envelope,SheetTolerance) || fixedBlocks.Any(b=>b.Intersects(l.Envelope,0)))) continue;
                            obstacles=Obstacles(relocated);
                            if(!Place(slot)) continue;
                            labels=relocated;
                            accepted=true;
                            PluginDiagnosticLog.Record("AS27 同页明细表排版",front.GetName2()+" · 已核实标准投影、标注及表格净空");
                            return created;
                        }
                        finally
                        {
                            if(!accepted)
                            {
                                var scaleRestored=DrawingSheetLayout.SetSheetScale(active,sheetSettings[2],sheetSettings[3]);
                                foreach(var item in positions) item.View.Position=item.Point;
                                DrawingSheetLayout.RefreshPlacement(document);
                                if(!scaleRestored || positions.Any(item=>item.View.Position is not double[] actual || actual.Length<2 ||
                                    Math.Abs(actual[0]-item.Point[0])>Rules.VisualGapTolerance ||
                                    Math.Abs(actual[1]-item.Point[1])>Rules.VisualGapTolerance))
                                    throw new DrawingToolException("明细表试排后无法恢复原投影比例和位置，当前图未提交。");
                                obstacles=Obstacles(labels);
                            }
                        }
                    }
                }
            }
            document.ClearSelection2(true);
            if(!a.Select3(false,null) || !document.Extension.DeleteSelection2(0))
                throw new DrawingToolException("材料明细表与标注冲突，无法安全撤回新表，未提交当前草稿。");
        }
        findings.Add("AS27 材料明细表未能在锚点或可用空间安全插入，请核对图幅和模板。");
        return null;
    }
}
