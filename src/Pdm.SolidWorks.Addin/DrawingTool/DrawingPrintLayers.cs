using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using Rules=Upton.Pdm.SolidWorks.Drawing.DrawingAnnotationRules;
using Toggle=SolidWorks.Interop.swconst.swUserPreferenceToggle_e;
using Option=SolidWorks.Interop.swconst.swUserPreferenceOption_e;

namespace Upton.Pdm.SolidWorks.Drawing;

// LY01～LY17 图层信息只在一次生成整理或一次静态读取内共享。无图层的原生标注随文档输出。
internal sealed class DrawingPrintLayers
{
    internal readonly struct State
    {
        internal readonly bool Known,Visible,Printable;
        internal readonly int Color;
        internal bool Usable=>Known && Visible && Printable;
        internal State(bool visible,bool printable,int color)
        { Known=true; Visible=visible; Printable=printable; Color=color; }
    }
    private readonly IModelDoc2 document;
    private ILayerMgr manager;
    private readonly Dictionary<string,State> layers=new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<Option,string> targets=new();
    private readonly HashSet<string> absent=new(StringComparer.OrdinalIgnoreCase);
    internal DrawingPrintLayers(IModelDoc2 doc)=>document=doc;
    private ILayerMgr Manager=>manager??=document.GetLayerManager() as ILayerMgr;
    internal State Read(string name)
    {
        if(string.IsNullOrWhiteSpace(name)) return new State(true,true,-1);
        if(layers.TryGetValue(name,out var state)) return state;
        try
        {
            if(Manager is ILayerMgr source)
            {
                if(source.GetLayer(name) is ILayer layer) state=new State(layer.Visible,layer.Printable,layer.Color);
                else absent.Add(name);
            }
        }
        catch(COMException ex) when(!Rules.IsDraftDisconnect(ex.ErrorCode))
        { PluginDiagnosticLog.Record("图层属性读取",name+" · "+ex); }
        return layers[name]=state;
    }

    // 仅用于本次生成的标注。保留独立图层、局部覆盖及关联，不更改文档当前层。
    internal void Assign(IView view,IDisplayDimension dimension,IAnnotation note,bool hole,List<string> findings)
    {
        try
        {
            var category=DrawingDimensioner.DimensionCategory((swDimensionType_e)dimension.Type2,hole);
            if(!targets.TryGetValue(category,out var target))
                targets[category]=target=document.Extension.GetUserPreferenceString(
                    (int)swUserPreferenceStringValue_e.swDetailingLayer,(int)category)??"";
            if(string.IsNullOrWhiteSpace(target) || note.LayerOverride!=0) return;
            var prior=note.Layer;
            if(!string.IsNullOrWhiteSpace(prior) && !string.Equals(prior,target,StringComparison.OrdinalIgnoreCase)) return;
            var expected=Read(target);
            if(!expected.Known)
            {
                if(!absent.Contains(target))
                {
                    findings.Add(view.GetName2()+" · LY17 模板图层状态未核实，保留原图层，请复核。");
                    return;
                }
                var current=Manager?.GetCurrentLayer();
                var reason=view.GetName2()+" · LY17 模板指定图层「"+target+"」未能找到或读取，";
                if(current==null || !Read(current).Usable)
                {
                    findings.Add(reason+"未核实可打印的文档默认层，保留原标注，请检查模板。");
                    return;
                }
                findings.Add(reason+"使用文档默认层「"+(string.IsNullOrWhiteSpace(current)?"无图层":current)+"」，请核对模板。");
                target=current;
            }
            else if(!expected.Usable)
            {
                findings.Add(view.GetName2()+" · LY14/LY15 模板指定图层「"+target+"」已隐藏或禁止打印，请核对模板。");
                return;
            }
            if(string.Equals(prior,target,StringComparison.OrdinalIgnoreCase)) return;
            if(note.IsDangling() || note.GetAttachedEntityCount3()<=0) return;
            note.Layer=target;
            if(!string.Equals(note.Layer,target,StringComparison.OrdinalIgnoreCase))
                findings.Add(view.GetName2()+" · LY02 未能将「"+dimension.GetNameForSelection()+"」关联到文档图层，请核对。");
        }
        catch(COMException ex) when(!Rules.IsDraftDisconnect(ex.ErrorCode))
        {
            PluginDiagnosticLog.Record("原生标注图层",ex.ToString());
            findings.Add("LY02 未能核实新建尺寸的模板图层，请核对文档设置。");
        }
    }
}

internal sealed partial class DrawingEngine
{
    private static readonly (Toggle Key,string Name)[] DrawingAuxiliaryDisplay={
        (Toggle.swDisplaySketches,"模型草图"),(Toggle.swDisplayTemporaryAxes,"临时轴"),
        (Toggle.swDisplayPlanes,"基准面"),(Toggle.swDisplayCoordSystems,"坐标系")
    };

    // 只操作新建工程图的文档开关，保留零件显示、工程图中心线和形位公差基准。
    private static void AuxiliaryDisplay(IModelDoc2 document,bool generating,List<string> findings)
    {
        foreach(var entry in DrawingAuxiliaryDisplay)
        {
            try
            {
                var key=(int)entry.Key;
                if(!document.GetUserPreferenceToggle(key)) continue;
                if(generating && document.SetUserPreferenceToggle(key,false)) continue;
                findings.Add("LY12/LY13 文档允许显示"+entry.Name+"，请核对是否干扰工程图表达。");
            }
            catch(COMException ex) when(!Rules.IsDraftDisconnect(ex.ErrorCode))
            {
                PluginDiagnosticLog.Record("工程图辅助显示",ex.ToString());
                findings.Add("LY13 未能核实"+entry.Name+"显示状态，请复核。");
            }
        }
    }

    private void ReviewOutput(DrawingReadback page,List<string> findings)
    {
        AuxiliaryDisplay(page.DocumentForPrint,false,findings);
        int paper=-1;
        try { paper=app.GetUserPreferenceIntegerValue((int)swUserPreferenceIntegerValue_e.swSystemColorsDrawingsPaper); }
        catch(COMException ex) when(!Rules.IsDraftDisconnect(ex.ErrorCode))
        { PluginDiagnosticLog.Record("图纸背景色读取",ex.ToString()); }
        page.BeginPrintReview(paper,findings);
        DrawingDimensioner.ReviewSavedOrdinates(page,findings,stop);
    }
}

internal sealed partial class DrawingReadback
{
    internal IModelDoc2 DocumentForPrint=>sheetDocument;
    private DrawingPrintLayers printLayers;
    internal DrawingPrintLayers Layers=>printLayers??=new DrawingPrintLayers(sheetDocument);
    private readonly HashSet<IAnnotation> excludedInk=new();
    private readonly Dictionary<IView,IDisplayDimension[]> printableDimensions=new();
    private readonly Dictionary<IView,INote[]> printableNotes=new();
    private readonly HashSet<IView> hiddenViews=new();
    private readonly HashSet<IAnnotation> includedInk=new();
    private readonly HashSet<IAnnotation> unknownInk=new();
    private readonly List<string> printProof=new();
    internal string[] OutputProof()=>printProof.OrderBy(x=>x,StringComparer.Ordinal).ToArray();
    internal readonly Dictionary<IDisplayDimension,string> OrdinateCoverageNames=new();
    internal bool OnPaper(IAnnotation note)=>note!=null && !excludedInk.Contains(note) &&
        (includedInk.Contains(note) || Layers.Read(note.Layer).Usable);
    internal bool ViewOnPaper(IView view)=>!hiddenViews.Contains(view);

    // 先核实原生引用、读数及保存一致性，再仅以可见且允许打印的证据计算覆盖。
    // 保留原始注解及其在文档中的状态，历史图不重新分配图层。
    internal void BeginPrintReview(int paper,List<string> findings)
    {
        foreach(var view in Views)
        {
            var name=ViewName(view);
            var all=Dimensions(view);
            var allNotes=Notes(view);
            var allowed=new List<IDisplayDimension>();
            var allowedNotes=new List<INote>();
            try
            {
                if(!view.GetVisible())
                {
                    hiddenViews.Add(view);
                    findings.Add(name+" · LY22 视图已隐藏，图中标注不计入有效尺寸。");
                }
                if(view.GetDisplayMode2()!=(int)swDisplayMode_e.swHIDDEN)
                    findings.Add(name+" · LY08/LY09 请核对隐藏线及显示方式，内部结构优先通过剖视表达。");
            }
            catch(COMException ex) when(!Rules.IsDraftDisconnect(ex.ErrorCode))
            {
                PluginDiagnosticLog.Record("视图输出状态",ex.ToString());
                findings.Add(name+" · LY22 视图显示状态待核实。");
            }
            bool Accept(IAnnotation annotation,string id)
            {
                if(annotation==null || !ViewOnPaper(view)) return false;
                DrawingPrintLayers.State state;
                string layer,description;
                try
                {
                    layer=annotation.Layer;
                    state=Layers.Read(layer);
                    description=name+" · "+id+" · 图层「"+layer+"」";
                    var visible=annotation.Visible!=(int)swAnnotationVisibilityState_e.swAnnotationHidden;
                    printProof.Add(name+"|"+id+"|"+layer+"|"+visible+"|"+state.Known+"|"+state.Visible+"|"+state.Printable);
                    if(!state.Usable)
                    {
                        excludedInk.Add(annotation);
                        if(!state.Known) unknownInk.Add(annotation);
                        findings.Add(description+(!state.Known?" LY22 图层状态待核实":!state.Visible?" LY14 图层已隐藏":" LY15 图层禁止打印")+
                            "，不计入有效标注，请核对图层设置。");
                        return false;
                    }
                    if(!visible) return false;
                }
                catch(COMException ex) when(!Rules.IsDraftDisconnect(ex.ErrorCode))
                {
                    excludedInk.Add(annotation);
                    unknownInk.Add(annotation);
                    PluginDiagnosticLog.Record("标注打印状态",ex.ToString());
                    findings.Add(name+" · "+id+" · LY22 图层输出状态待核实，不计入有效标注。");
                    return false;
                }
                // 颜色证据不足只提示，不据此排除已确认可打印的尺寸。
                try
                {
                    var overrides=annotation.LayerOverride;
                    var color=state.Color>=0 && (overrides&(int)swLayerOverride_e.swLayerOverrideColor)==0?state.Color:annotation.Color;
                    if(overrides!=0 && !string.IsNullOrWhiteSpace(layer)) findings.Add(description+" LY16 存在局部颜色、线型或线宽设置，已保留，请核对模板。");
                    if(color>=0)
                    {
                        color&=0xFFFFFF;
                        if(color==0xFFFFFF || color==paper)
                            findings.Add(description+" LY21 文字为白色或与图纸背景同色，请核对屏幕及打印可读性。");
                    }
                    return true;
                }
                catch(COMException ex) when(!Rules.IsDraftDisconnect(ex.ErrorCode))
                {
                    PluginDiagnosticLog.Record("标注颜色读取",ex.ToString());
                    findings.Add(name+" · LY21 标注颜色及打印可读性待核实。");
                    return true;
                }
            }
            foreach(var d in all)
            {
                var note=Annotation(d);
                if(Accept(note,SelectionName(d)))
                {
                    allowed.Add(d);
                    includedInk.Add(note);
                    if(CheckedOrdinates.ContainsKey(d) && StockDimension(view,d))
                    {
                        CheckedOrdinates.Remove(d);
                        if(OrdinateCoverageNames.TryGetValue(d,out var key)) Coverage.Set(key,null);
                    }
                }
                else
                {
                    CheckedOrdinates.Remove(d);
                    if(OrdinateCoverageNames.TryGetValue(d,out var item))
                        Coverage.Set(item,note!=null && !unknownInk.Contains(note)?(bool?)false:null);
                }
            }
            foreach(var n in allNotes)
            {
                var a=n.GetAnnotation() as IAnnotation;
                if(!Accept(a,"注释")) continue;
                includedInk.Add(a);
                allowedNotes.Add(n);
                if(Regex.IsMatch(n.GetText()??"",@"(?:红|绿|蓝|黄|紫|黑|白)色?(?:线|区域|部分|标记|处|面)|按颜色|颜色区分"))
                    findings.Add(name+" · LY20 技术说明可能依赖颜色区分，请核实黑白打印时能否明确加工范围。");
            }
            printableDimensions[view]=allowed.ToArray();
            printableNotes[view]=allowedNotes.ToArray();
        }
    }
}

internal sealed partial class DrawingDimensioner
{
    // 已投影的几何按纸面端点识别同一段，保留前后重合的不同实体，只提示复核。
    private static void ReviewCoincidentEdges(ViewGeometry g,List<string> findings)
    {
        var seen=new Dictionary<(long,long,long,long),object>();
        long Grid(double value)=>(long)Math.Round(value/Rules.StationTolerance);
        foreach(var edge in g.Lines)
        {
            if(edge.Length<=Rules.StationTolerance) continue;
            var x=Grid(edge.Start[0]); var y=Grid(edge.Start[1]);
            var u=Grid(edge.End[0]); var v=Grid(edge.End[1]);
            var key=x<u || x==u && y<=v ? (x,y,u,v):(u,v,x,y);
            if(seen.TryGetValue(key,out var previous) && !Equals(previous,edge.Entity))
            {
                findings.Add(g.View.GetName2()+" · LY18 不同实体直边的投影重合，请核对轮廓线是否异常加粗，已保留实体边。");
                return;
            }
            seen[key]=edge.Entity;
        }
    }
}

internal sealed partial class DrawingDimensionLabel
{
    // LY19 仅对已有文字落在剖视范围内的视图读取原生剖面线。按视图草图逆变换回到纸面。
    internal static void ReviewHatchText(IView view,DrawingBounds body,IReadOnlyList<DrawingDimensionLabel> labels,List<string> findings)
    {
        var boxes=labels.Where(l=>Equals(l.View,view) && l.Bounds.Intersects(body,0))
            .Select(l=>l.Bounds.Inset(Rules.TextClearance)).Where(b=>b.Valid).ToArray();
        if(boxes.Length==0) return;
        try
        {
            if(view.GetFaceHatchCount()==0) return;
            if(view.GetSketch() is not ISketch sketch ||
                sketch.ModelToSketchTransform?.IInverse()?.ArrayData is not double[] matrix || matrix.Length<13 || !(matrix[12]>0) ||
                sketch.GetLines2((short)swCrossHatchFilter_e.swCrossHatchOnly) is not double[] lines ||
                lines.Length==0 || lines.Length%12!=0)
            {
                findings.Add(view.GetName2()+" · LY19 未能分离原生剖面线，请核对图内文字是否被遮挡。");
                return;
            }
            for(int i=6;i+5<lines.Length;i+=12)
            {
                var a=Rules.ProjectPoint(new[]{lines[i],lines[i+1],lines[i+2]},matrix);
                var b=Rules.ProjectPoint(new[]{lines[i+3],lines[i+4],lines[i+5]},matrix);
                if(a==null || b==null) continue;
                var line=new Segment(a[0],a[1],b[0],b[1]);
                if(!boxes.Any(box=>line.Crosses(box))) continue;
                findings.Add(view.GetName2()+" · LY19 剖面线可能穿过文字，请核对文字净空与剖面范围。");
                return;
            }
        }
        catch(COMException ex) when(!Rules.IsDraftDisconnect(ex.ErrorCode))
        {
            PluginDiagnosticLog.Record("剖面线与文字",ex.ToString());
            findings.Add(view.GetName2()+" · LY19 剖面线和文字净空待核实。");
        }
    }
}
