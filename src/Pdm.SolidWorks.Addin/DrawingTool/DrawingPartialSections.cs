using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace Upton.Pdm.SolidWorks.Drawing;

internal sealed partial class DrawingDimensioner
{
    private const int PartialSectionOptions = (int)(swCreateSectionViewAtOptions_e.swCreateSectionView_NotAligned |
        swCreateSectionViewAtOptions_e.swCreateSectionView_Partial);

    private readonly Dictionary<string,(bool Full, double[] Axis,double[] Companion,bool Rotated,string Parent)> sectionEvidence =
        new(StringComparer.OrdinalIgnoreCase);

    // P11～P14 旧投影保留到剖面尺寸核实完毕。先在标准位置试排，失败仍可走原来的独立布局。
    internal bool AllowSectionSubstitution { get; set; }
    private readonly Dictionary<string,(string Old,bool Side,double[] Matrix,bool FirstAngle)> sectionSlots=new();
    private readonly Dictionary<string,(string Parent,int Ray)> standardSectionPlaces=new();

    internal static bool StandardSectionMother(IView view)
    {
        if(view==null || view.GetDetail()!=null || view.GetSection()!=null || view.IsFlatPatternView() ||
            view.IsBroken() || view.IsCropped() || view.GetBreakOutSectionCount()!=0 || DrawingSheetLayout.Isometric(view))
            return false;
        return (swDrawingViewTypes_e)view.Type is swDrawingViewTypes_e.swDrawingNamedView or
            swDrawingViewTypes_e.swDrawingProjectedView or swDrawingViewTypes_e.swDrawingStandardView;
    }

    private IEnumerable<T> SectionMothers<T>(IEnumerable<T> items,Func<T,IView> view)
    {
        var front=layoutFront?.View.ModelToViewTransform?.ArrayData as double[];
        return items.Select(item=>(Item:item,View:view(item)))
            .OrderBy(x=>StandardSectionMother(x.View)
                ? DrawingAnnotationRules.SectionMotherPriority(front,x.View.ModelToViewTransform?.ArrayData as double[]) : 7)
            .Select(x=>x.Item);
    }

    private static int SectionRay(IView parent,IView cut,bool firstAngle) =>
        DrawingAnnotationRules.StandardSectionRay(parent.ModelToViewTransform?.ArrayData as double[],
            cut.ModelToViewTransform?.ArrayData as double[],firstAngle);

    private static bool OnSectionRay(IView parent,IView cut,int ray) =>
        cut.Position is double[] {Length:>=2} c && parent.Position is double[] {Length:>=2} p &&
        DrawingAnnotationRules.OnProjectionRay(ray,c[0]-p[0],c[1]-p[1]);

    private bool CoveredProjection(IView old,IView parent,IView[] all,bool side)
    {
        if(old==null || old==parent || !StandardSectionMother(old) ||
            old.GetSection()!=null || old.GetDetail()!=null || old.IsBroken() || old.IsCropped() || old.IsFlatPatternView() ||
            old.GetBreakOutSectionCount()!=0 || old.GetSectionLineCount2(out _)!=0 ||
            old.ReferencedConfiguration!=parent.ReferencedConfiguration || !Equals(old.ReferencedDocument,parent.ReferencedDocument) ||
            all.Any(v=>v!=old && v.GetBaseView() is IView b && b==old) ||
            retainedSpans.Any(r=>r.View==old.GetName2())) return false;
        for(var a=old.GetFirstAnnotation3();a!=null;a=a.GetNext3())
            if(a.Visible!=(int)swAnnotationVisibilityState_e.swAnnotationHidden &&
                a.GetType()!=(int)swAnnotationType_e.swDisplayDimension && a.GetType()!=(int)swAnnotationType_e.swCenterLine) return false;
        var dimensions=Dimensions(old).Where(d=>d.GetAnnotation() is IAnnotation a &&
            a.Visible!=(int)swAnnotationVisibilityState_e.swAnnotationHidden).ToArray();
        if(dimensions.Length==0) return true;
        // 仅允许已由另一纵向投影标明的同一对实体端面总厚。保护公差、局部台阶、孔和设计要求。
        var other=side?layoutTop:layoutSide;
        if(dimensions.Length!=1 || other==null || !all.Contains(other.View) || !CanReplacePlainDimension(dimensions[0])) return false;
        bool Thickness(IView v,bool horizontal,IDisplayDimension[] dims,out double value)
        {
            var box=DrawingBounds.Read(v).Inset(viewBorder);
            value=(horizontal?box.Width:box.Height)/v.ScaleDecimal;
            return box.Valid && ReadLinearSpans(v,dims).Any(t=>t.Horizontal==horizontal && !t.Dimension.GetOverride() &&
                t.Dimension.ShowDimensionValue && !t.Annotation.IsDangling() &&
                DrawingAnnotationRules.MeasuredExtremes(t.Start,t.End,horizontal?box.Left:box.Bottom,
                    horizontal?box.Right:box.Top,v.ScaleDecimal));
        }
        return Thickness(old,side,dimensions,out var one) && Thickness(other.View,!side,Dimensions(other.View).ToArray(),out var two)
            && EquivalentValue(one,two);
    }

    private IView StandardSectionSlot(ViewGeometry parent,Anchor mouth,IView[] all,double scale,
        DrawingAnnotationRules.CutRange range,ref bool vertical)
    {
        if(!AllowSectionSubstitution || !StandardSectionMother(parent.View) || range.Path!=null || range.Rotated ||
            ((IDrawingDoc)document).GetCurrentSheet() is not ISheet sheet || sheet.GetProperties2() is not double[] {Length:>=5} props ||
            parent.View.ModelToViewTransform?.ArrayData is not double[] basis) return null;
        var firstAngle=props[4]!=0;
        var preferred=vertical;
        var choices=all.Where(v=>v!=parent.View && StandardSectionMother(v) &&
                !sectionSlots.Values.Any(slot=>slot.Old==v.GetName2()))
            .Select(v=>(View:v,Frame:v.ModelToViewTransform?.ArrayData as double[]))
            .Select(v=>(v.View,v.Frame,Ray:DrawingAnnotationRules.StandardSectionRay(basis,v.Frame,firstAngle)))
            .Where(v=>v.Ray!=0 && OnSectionRay(parent.View,v.View,v.Ray) &&
                (range.Count<=1 || (Math.Abs(v.Ray)==1)==preferred))
            .OrderByDescending(v=>(Math.Abs(v.Ray)==1)==preferred)
            .ThenBy(v=>DrawingAnnotationRules.SectionMotherPriority(basis,v.Frame));
        foreach(var choice in choices)
        {
            var side=Math.Abs(choice.Ray)==1;
            var old=choice.View;
            if(!CoveredProjection(old,parent.View,all,side)) continue;
            if(!layoutGeometry.TryGetValue(old,out var shape)) shape=ReadGeometry(old,true);
            var b=DrawingBounds.Read(old).Inset(viewBorder);
            var plain=b.Valid && !shape.HasUnverifiedCurves && shape.Arcs.Count==0 && shape.Circles.Count==0 &&
                shape.CurvedEdges.Count==0 && shape.EndArcs.Count==0 && shape.Rims.Count==0 && shape.Lines.Count>=4 &&
                DrawingAnnotationRules.RectanglePerimeter(shape.Lines.Select(l=>(l.Start[0],l.Start[1],l.End[0],l.End[1])),
                    b.Left,b.Bottom,b.Right,b.Top,DrawingAnnotationRules.StationTolerance*shape.Scale);
            var aligned=AxialProjection(old,mouth.Axis,out var horizontal,out _) && horizontal==side;
            if(!DrawingAnnotationRules.ReplaceableProjection(AllowSectionSubstitution,true,
                plain || RevolvedOnly(parent.View,mouth.Axis),false,aligned,scale,shape.Scale)) continue;
            vertical=side;
            return old;
        }
        return null;
    }

    private static bool InStandardSlot(IView parent,IView cut,double[] basis,bool firstAngle) =>
        StandardSectionMother(parent) && OnSectionRay(parent,cut,SectionRay(parent,cut,firstAngle)) &&
        DrawingAnnotationRules.SameSectionDirection(basis,cut.ModelToViewTransform?.ArrayData as double[]);

    // 简单回转件的完整纵剖可承接普通轴向投影。孔口所在的母视图始终保留。
    internal bool ReplaceEquivalentSectionProjections(IView[] views,List<string> findings)
    {
        if(!AllowSectionSubstitution || layoutFront==null || document is not IDrawingDoc drawing ||
            drawing.GetCurrentSheet() is not ISheet sheet || sheet.GetProperties2() is not double[] {Length:>=5} props) return false;
        var front=layoutFront.View;
        var firstAngle=props[4]!=0;
        var hub=FindMainCircle(layoutFront);
        var revolved=hub is Anchor rim && CircleFillsBody(layoutFront,rim) && RevolvedOnly(front,rim.Axis,allowFillets:true);
        var cut=views.FirstOrDefault(v=>v.GetSection() is IDrSection line && !line.GetPartialSection() &&
            line.GetView() is IView parent && parent==front && (revolved && CutPasses(front,line,hub.Value.Axis) ||
                sectionEvidence.TryGetValue(v.GetName2(),out var proof) && proof.Full && !proof.Rotated && CutPasses(front,line,proof.Axis)));
        if(cut==null) return false;
        var axis=revolved?hub.Value.Axis:sectionEvidence[cut.GetName2()].Axis;
        if(!AxialProjection(cut,axis,out var cutAlong,out _)) return false;
        var standard=SectionRay(front,cut,firstAngle);
        var original=DrawingBounds.Read(cut);
        var candidates=new List<IView>();
        foreach(var g in new[]{layoutSide,layoutTop}.Where(g=>g!=null && views.Contains(g.View)))
        {
            var v=g.View;
            if(!StandardSectionMother(v) || v.GetBaseView()!=front || v.GetSectionLineCount2(out _)!=0 ||
                views.Any(o=>o!=v && o.GetBaseView()==v) || !DrawingDerivedViews.SameSource(v,cut) ||
                !AxialProjection(v,axis,out var along,out _) ||
                v.ModelToViewTransform?.ArrayData is not double[] m ||
                !SolidExtent(v,m,along?0:1,out var low,out var high)) continue;
            if(!revolved)
            {
                var body=g.Bounds.Inset(g.Border);
                if(!body.Valid || !OnSectionRay(front,v,standard) ||
                    !DrawingAnnotationRules.SameSectionDirection(m,cut.ModelToViewTransform?.ArrayData as double[]) ||
                    g.HasUnverifiedCurves || g.Rims.Count!=0 || g.CurvedEdges.Count!=0 || g.Circles.Count!=0 || g.Arcs.Count!=0 ||
                    !DrawingAnnotationRules.RectanglePerimeter(g.Lines.Select(l=>(l.Start[0],l.Start[1],l.End[0],l.End[1])),
                        body.Left,body.Bottom,body.Right,body.Top,DrawingAnnotationRules.StationTolerance*g.Scale) ||
                    !DrawingAnnotationRules.DatumStation(g.Bounds.Width,original.Width,g.Scale) ||
                    !DrawingAnnotationRules.DatumStation(g.Bounds.Height,original.Height,g.Scale)) continue;
            }
            var visible=Dimensions(v).Where(d=>d.GetAnnotation() is IAnnotation a &&
                a.Visible!=(int)swAnnotationVisibilityState_e.swAnnotationHidden).ToArray();
            var spans=ReadLinearSpans(v,visible);
            if(visible.Any(d=>!CanReplacePlainDimension(d) ||
                !spans.Any(s=>s.Dimension==d && BoundShaftTotal(s,along,m,low,high)))) continue;
            bool HasOtherAnnotation()
            {
                for(var a=v.GetFirstAnnotation3();a!=null;a=a.GetNext3())
                    if(a.Visible!=(int)swAnnotationVisibilityState_e.swAnnotationHidden &&
                        a.GetType()!=(int)swAnnotationType_e.swDisplayDimension &&
                        a.GetType()!=(int)swAnnotationType_e.swCenterLine) return true;
                return false;
            }
            if(!HasOtherAnnotation()) candidates.Add(v);
        }
        if(standard==0 || candidates.Count==0) return false;
        var slot=candidates.FirstOrDefault(v=>OnSectionRay(front,v,standard) &&
            DrawingAnnotationRules.SameSectionDirection(v.ModelToViewTransform?.ArrayData as double[],cut.ModelToViewTransform?.ArrayData as double[]));
        if(slot==null && !OnSectionRay(front,cut,standard)) return false;
        if(slot!=null)
        {
            var target=DrawingBounds.Read(slot);
            var dx=target.X-original.X;
            var dy=target.Y-original.Y;
            var envelope=Dimensions(cut).Select(d=>DrawingDimensionLabel.Read(cut,d,d.GetAnnotation() as IAnnotation))
                .OfType<DrawingDimensionLabel>().Aggregate(original,(b,d)=>b.Union(d.Envelope)).Offset(dx,dy);
            if(!SectionArea().Contains(envelope,EntityTolerance) ||
                views.Where(v=>v!=cut && !candidates.Contains(v)).Select(DrawingBounds.Read).Any(b=>b.Intersects(envelope,0)))
                return false;
        }
        var section=ReadGeometry(cut,true,partCoordinates:true);
        if(!EnsureShaftTotal(section,cutAlong)) return false;
        if(slot!=null)
        {
            var to=DrawingBounds.Read(slot);
            DrawingSheetLayout.MoveCenter(cut,original,to.X,to.Y);
            if(!OnSectionRay(front,cut,standard))
            {
                DrawingSheetLayout.MoveCenter(cut,DrawingBounds.Read(cut),original.X,original.Y);
                return false;
            }
        }
        var changed=false;
        try
        {
            foreach(var v in candidates.OrderByDescending(v=>v==slot))
            {
                var name=v.GetName2();
                document.ClearSelection2(true);
                if(!document.Extension.SelectByID2(name,"DRAWINGVIEW",0,0,0,false,0,null,0) ||
                    !document.Extension.DeleteSelection2(0))
                {
                    if(!changed && slot!=null)
                        DrawingSheetLayout.MoveCenter(cut,DrawingBounds.Read(cut),original.X,original.Y);
                    break;
                }
                changed=true;
                retainedSpans.RemoveAll(x=>x.View==name);
                layoutGeometry.Remove(v);
                if(layoutSide?.View==v) layoutSide=null;
                if(layoutTop?.View==v) layoutTop=null;
                PluginDiagnosticLog.Record("工程图剖视",cut.GetName2()+" · 已承接 "+name+" 的轴向外形和总长");
            }
            if(changed) standardSectionPlaces[cut.GetName2()]=(front.GetName2(),standard);
            return changed;
        }
        finally { document.ClearSelection2(true); }
    }

    internal bool FinalizeSectionSlots(IView[] views,List<string> findings)
    {
        if(sectionSlots.Count==0) return false;
        foreach(var entry in sectionSlots.ToArray())
        {
            var cut=views.FirstOrDefault(v=>v.GetName2()==entry.Key);
            var old=views.FirstOrDefault(v=>v.GetName2()==entry.Value.Old);
            var side=entry.Value.Side;
            if(cut==null || old==null || cut.GetSection() is not IDrSection line ||
                line.GetView() is not IView parent) throw new DrawingToolException("未能核实标准剖视及母视图，已保留原图。");
            document.ClearSelection2(true);
            try
            {
                if(!line.GetPartialSection() && CoveredProjection(old,parent,views,side) &&
                    InStandardSlot(parent,cut,entry.Value.Matrix,entry.Value.FirstAngle) &&
                    document.Extension.SelectByID2(entry.Value.Old,"DRAWINGVIEW",0,0,0,false,0,null,0) &&
                    document.Extension.DeleteSelection2(0))
                {
                    var remaining=SheetModelViews((IDrawingDoc)document).ToArray();
                    var names=remaining.Select(v=>v.GetName2()).ToArray();
                    if(!names.Contains(entry.Key) || names.Contains(entry.Value.Old) ||
                        views.Length!=names.Length+1) throw new DrawingToolException("剖视替换后视图数量或引用异常，已保留原图。");
                    views=remaining;
                    PluginDiagnosticLog.Record("工程图剖视",entry.Key+" · P11 已承接 "+entry.Value.Old+" 的标准投影位置");
                    continue;
                }
            }
            finally { document.ClearSelection2(true); }
            // 最后一次检查发现新的依赖时不删除。沿原生投影方向为剖视另找净空。
            var box=DrawingBounds.Read(cut);
            var peers=views.Where(v=>v!=cut).Select(DrawingBounds.Read).ToArray();
            var parentBox=DrawingBounds.Read(parent);
            var ray=SectionRay(parent,cut,entry.Value.FirstAngle);
            var slot=ray==0 ? default : FindSectionSlot(peers,parentBox,box.Width/2+Offset,box.Height/2+Offset,
                true,vertical:Math.Abs(ray)==1,ray:ray);
            if(!slot.Valid)
                slot=FindSectionSlot(peers,parentBox,box.Width/2+Offset,box.Height/2+Offset,
                    true,aligned:side?box.Y:box.X,vertical:side);
            if(!slot.Valid) throw new DrawingToolException("原投影有独立标注且剖视无法安全避让，已保留原图。");
            DrawingSheetLayout.MoveCenter(cut,box,slot.X,slot.Y);
            sectionSlots.Remove(entry.Key);
            if(!OnSectionRay(parent,cut,ray))
                standardSectionPlaces.Remove(entry.Key);
            findings.Add(entry.Key+" · P13 原投影仍有独立信息或引用，已单独布置剖视。");
        }
        return sectionSlots.Count>0;
    }

    private bool TryPartialSection(ViewGeometry parent, Anchor mouth, Func<ViewGeometry, bool> addMeasurements,
        DrawingAnnotationRules.CutRange range=default, bool longitudinal=false,
        DrawingAnnotationRules.CutRange compound=default,double[] companion=null)
    {
        // 对单个圆孔可以在另一标准投影中重新取得同一实体的真形孔口。复杂剖切路径保留原有工艺基准。
        if(mouth.Entity is IEdge && !StandardSectionMother(parent.View) && compound.Path==null && companion==null && range.Path==null &&
            !range.Rotated && range.Count<=1 && range.Types<=1 && mouth.Axis!=null)
        {
            var eligible=SheetModelViews((IDrawingDoc)document).Where(v=>v!=parent.View &&
                StandardSectionMother(v) && Equals(v.ReferencedDocument,parent.View.ReferencedDocument) &&
                v.ReferencedConfiguration==parent.View.ReferencedConfiguration);
            foreach(var view in SectionMothers(eligible,v=>v))
            {
                stop.ThrowIfCancellationRequested();
                var shape=layoutGeometry.TryGetValue(view,out var cached)?cached:ReadGeometry(view,true);
                var rim=shape.Circles.FirstOrDefault(c=>Equals(c.Entity,mouth.Entity) &&
                    DrawingAnnotationRules.SameOpening(c.Axis,mouth.Axis));
                if(rim.Entity==null) continue;
                var cutRange=new DrawingAnnotationRules.CutRange(range.Vertical,0,0,1,1);
                if(TrySection(shape,rim,addMeasurements,true,out _,cutRange,longitudinal,fullOnly:true))
                    return true;
            }
        }
        if(compound.Path!=null && companion!=null &&
            TrySection(parent,mouth,addMeasurements,true,out _,compound,false,companion)) return true;
        if (TrySection(parent,mouth,addMeasurements,true,out var triedFull,range,longitudinal)) return true;
        // 原生全剖可能超出估算宽度，或不返回可验证的台阶边。确认原生剖视与草图均撤除后再尝试局部剖。
        if (!triedFull) return false;
        PluginDiagnosticLog.Record("工程图剖视",parent.View.GetName2()+" · 全剖未通过关联或空间复核，改用独立留白区。");
        return TrySection(parent,mouth,addMeasurements,false,out _,range,longitudinal);
    }

    private bool TrySection(ViewGeometry parent,Anchor mouth,Func<ViewGeometry,bool> addMeasurements,
        bool allowFull,out bool triedFull,DrawingAnnotationRules.CutRange range,bool longitudinal,double[] companion=null,
        bool profileOnly=false,bool fullOnly=false)
    {
        triedFull=false;
        var drawing = (IDrawingDoc)document;
        if (mouth.Axis == null || !parent.Bounds.Valid || !(parent.Scale > 0) ||
            parent.View.GetSketch() is not ISketch sketch || sketch.ModelToSketchTransform is not MathTransform plane ||
            drawing.GetCurrentSheet() is not ISheet sheet || sheet.GetProperties2() is not double[] properties ||
            properties.Length < 5 || !(properties[2] > 0) || !(properties[3] > 0)) return false;
        var scale = properties[2] / properties[3];
        var firstAngle=properties[4]!=0;
        var standardMother=StandardSectionMother(parent.View);
        var all = SheetModelViews(drawing).ToArray();
        var sectionCount=all.Count(v=>v.Type==(int)swDrawingViewTypes_e.swDrawingSectionView);
        if(!DrawingAnnotationRules.CanAddSection(sectionCount,sectionCount==sectionEvidence.Count &&
            !sectionEvidence.Values.Any(s=>SameAxis(s.Axis,mouth.Axis) ||
                s.Companion!=null && SameAxis(s.Companion,mouth.Axis)))) return false;
        var outlines = all.ToDictionary(v => v,DrawingBounds.Read);
        var occupied = outlines.Values.Where(bounds => bounds.Valid).ToArray();
        var padding = Offset * 1.5 + DrawingAnnotationRules.SectionTitleGap;
        // 在尝试占用标准位置前排除偏切其他孔口的路线。局部剖只检查实际剖切区间。
        bool ClipsOpening(bool alongY,double low,double high)
        {
            var position=alongY ? mouth.X : mouth.Y;
            foreach(var c in parent.Circles)
            {
                var delta=Math.Abs((alongY?c.X:c.Y)-position);
                var radiusOnSheet=c.Diameter*parent.Scale/2;
                if(delta<=DrawingAnnotationRules.StationTolerance*parent.Scale || delta>=radiusOnSheet) continue;
                var along=alongY ? c.Y : c.X;
                if(along+radiusOnSheet>low && along-radiusOnSheet<high) return true;
            }
            return false;
        }
        // 剖切线用母视图坐标，剖视占位按图纸比例。辅助母视图可能有独立比例。
        var vertical=range.Vertical;
        var replace=allowFull && !profileOnly && companion==null ?
            StandardSectionSlot(parent,mouth,all,scale,range,ref vertical):null;
        var straight=range.Path==null && !profileOnly;
        if(straight && ClipsOpening(vertical,double.NegativeInfinity,double.PositiveInfinity))
        {
            replace=null;
            if(range.Count<=1 && !ClipsOpening(!vertical,double.NegativeInfinity,double.PositiveInfinity))
                vertical=!vertical;
        }
        var station=vertical ? mouth.Y : mouth.X;
        var radius=mouth.Diameter*parent.Scale/2;
        var start=(range.Count>1 ? range.Start : station-radius)-Offset/2;
        var end=(range.Count>1 ? range.End : station+radius)+Offset/2;
        var body = parent.Bounds.Inset(viewBorder);
        var partWidth = (vertical ? body.Height : body.Width) * scale / parent.Scale;
        var axial = all.Where(view => !ReferenceEquals(view, parent.View) && !DrawingSheetLayout.Isometric(view))
            .Select(view => (Scale: view.ScaleDecimal, Box: outlines[view].Inset(viewBorder), Direction: ProjectDirection(view, mouth.Axis)))
            .Where(item => item.Box.Valid && item.Scale > 0 && item.Direction != null &&
                Math.Abs(item.Direction[2]) < item.Scale * 0.01)
            .Select(item => (Math.Abs(item.Direction[0]) > Math.Abs(item.Direction[1]) ? item.Box.Width : item.Box.Height) *
                scale / item.Scale)
            .DefaultIfEmpty(0).Min();
        // HS03、HS10 同列或同行孔优先共用一剖，纵剖优先覆盖整根轴。按实际母图方向排入同列或同行。
        var clearFull=!straight || !ClipsOpening(vertical,double.NegativeInfinity,double.PositiveInfinity);
        var full = allowFull && clearFull && body.Valid && axial>0 && (longitudinal || range.Types>1 ||
            DrawingAnnotationRules.PreferFullSection(partWidth,
                Math.Max(axial,(vertical ? body.Width : body.Height)*scale/parent.Scale),
                DrawingSheetLayout.MinimumViewGap*Math.Min(1,scale)));
        DrawingBounds Estimate(double halfSpan,bool aligned)
        {
            var radial=halfSpan+padding+viewBorder;
            var length=axial/2+padding+viewBorder;
            return FindSectionSlot(occupied,parent.Bounds,vertical ? length : radial,
                vertical ? radial : length,aligned,vertical:vertical);
        }
        if(profileOnly) axial=partWidth;
        var slot=full ? Estimate(partWidth/2,!range.Rotated && !profileOnly) : default;
        if(replace!=null && axial>0 && body.Valid)
        {
            var candidate=outlines[replace];
            var others=outlines.Where(item=>item.Key!=replace).Select(item=>item.Value).ToArray();
            // 已排好的标准视图已含原生边距。外侧尺寸由后续统一排版，不能在此再扣独立剖视的四面留白。
            var gap=DrawingAnnotationRules.SectionTitleGap;
            var clear=candidate.Inset(-gap);
            if(!SectionArea().Contains(clear,EntityTolerance) || title.Valid && title.Intersects(clear,0) ||
                others.Any(b=>b.Intersects(clear,0)))
            {
                var alternative=FindSectionSlot(others,parent.Bounds,candidate.Width/2+gap,candidate.Height/2+gap,
                    true,aligned:vertical?candidate.Y:candidate.X,vertical:vertical);
                if(alternative.Valid && (vertical ? (alternative.X-parent.Bounds.X)*(candidate.X-parent.Bounds.X) :
                    (alternative.Y-parent.Bounds.Y)*(candidate.Y-parent.Bounds.Y))>0)
                    candidate=candidate.Offset(alternative.X-candidate.X,alternative.Y-candidate.Y);
                else candidate=default;
            }
            if(candidate.Valid)
            {
                slot=candidate;
                occupied=others;
                padding=gap;
                PluginDiagnosticLog.Record("工程图剖视","P11 试排 "+replace.GetName2()+" · "+slot.X+","+slot.Y);
            }
            else replace=null;
        }
        else replace=null;
        full=slot.Valid;
        triedFull=full;
        if(!full && (range.Path!=null || profileOnly || fullOnly)) return false;
        if (!full)
        {
            padding=2*Offset;
            slot=Estimate((end-start)*scale/(2*parent.Scale),false);
            if (!slot.Valid && range.Count>1)
            {
                start=station-radius-Offset/2;
                end=station+radius+Offset/2;
                slot=Estimate((end-start)*scale/(2*parent.Scale),false);
            }
        }
        if (!slot.Valid) return false;
        if (full)
        {
            start=vertical ? parent.Bounds.Bottom : parent.Bounds.Left;
            end=vertical ? parent.Bounds.Top : parent.Bounds.Right;
        }
        if(straight && !full && ClipsOpening(vertical,start,end)) return false;
        double[] Endpoint(double p) => Project(vertical ? new[] { mouth.X,p,0d } : new[] { p,mouth.Y,0d },null,plane);
        var points=range.Path==null ? new[]{Endpoint(start),Endpoint(end)} :
            range.Path.Select(p=>Project(new[]{p[0],p[1],0d},null,plane)).ToArray();
        if(points.Any(p=>p==null)) return false;

        var previousNames = new HashSet<string>(all.Select(view => view.GetName2()), StringComparer.OrdinalIgnoreCase);
        var oldLineCount = parent.View.GetSectionLineCount2(out _);
        var oldSketchCount = ActiveSketchSegments(parent.View).Length;
        var drawingName = sheet.GetName();
        var label = DrawingDerivedViews.NextLabel(drawing,all);
        if (label == null) return false;

        var segments=new List<ISketchSegment>();
        IView cut = null;
        var retained = false;
        try
        {
            if (!DrawingSheetLayout.ActivateForPlacement(drawing,parent.View)) return false;
            document.ClearSelection2(true);
            var manager = document.SketchManager;
            var restoreAddToDb = manager.AddToDB;
            manager.AddToDB = true;
            try
            {
                for(int i=1;i<points.Length;i++)
                {
                    var line=manager.CreateLine(points[i-1][0],points[i-1][1],0,points[i][0],points[i][1],0);
                    if(line==null) return false;
                    segments.Add(line);
                }
            }
            finally { manager.AddToDB = restoreAddToDb; }
            document.ClearSelection2(true);
            for(int i=0;i<segments.Count;i++) if(!segments[i].Select4(i!=0,null)) return false;
            var options=profileOnly ? (int)(swCreateSectionViewAtOptions_e.swCreateSectionView_DisplaySurfaceCut |
                swCreateSectionViewAtOptions_e.swCreateSectionView_NotAligned) :
                range.Rotated ? (int)swCreateSectionViewAtOptions_e.swCreateSectionView_OffsetSection :
                full ? (int)swCreateSectionViewAtOptions_e.swCreateSectionView_NotAligned : PartialSectionOptions;
            cut = DrawingSheetLayout.PlaceNativeView(document,()=>drawing.CreateSectionViewAt5(
                slot.X, slot.Y, 0, label, options, null, 0)) as IView;
            if (cut == null || cut.GetSection() is not IDrSection sectionLine ||
                sectionLine.GetLabel() != label || sectionLine.GetView() is not IView sourceView ||
                sourceView.GetName2() != parent.View.GetName2()) return false;
            DrawingEngine.ShowTangentEdges(cut);
            // 模板可能沿用上一次的显示状态。只改本次新建的剖视，共用原有重建及布局检查。
            if(profileOnly && !cut.SetName2(DrawingAnnotationRules.RemovedProfilePrefix+label)) return false;
            if (!DrawingAnnotationRules.SectionDisplayMatches(sectionLine.GetDisplayOnlySurfaceCut(),profileOnly))
                sectionLine.SetDisplayOnlySurfaceCut(profileOnly || DrawingAnnotationRules.SectionSurfaceOnly);
            DrawingSheetLayout.LinkScale(cut);
            document.ForceRebuild3(false);
            if(replace!=null)
            {
                var expectedRay=SectionRay(parent.View,replace,firstAngle);
                var actualRay=SectionRay(parent.View,cut,firstAngle);
                if(expectedRay!=0 && actualRay==-expectedRay)
                {
                    sectionLine.SetReversedCutDirection(!sectionLine.GetReversedCutDirection());
                    document.ForceRebuild3(false);
                }
            }
            var actual = DrawingBounds.Read(cut);
            if (!DrawingAnnotationRules.SectionDisplayMatches(sectionLine.GetDisplayOnlySurfaceCut(),profileOnly))
            {
                PluginDiagnosticLog.Record("工程图剖视", label + " · " + DrawingAnnotationRules.SectionSurfaceFinding);
                return false;
            }
            if (!actual.Valid || !DrawingDerivedViews.SameSource(cut,parent.View) ||
                sectionLine.GetPartialSection() == full ||
                sectionLine.IsAligned()!=range.Rotated ||
                !profileOnly && !CutPasses(parent.View,sectionLine,mouth.Axis) ||
                companion!=null && !CutPasses(parent.View,sectionLine,companion) ||
                !DrawingAnnotationRules.ScaleLinked(DrawingSheetLayout.HasLinkedScale(cut), cut.ScaleDecimal, scale)) return false;
            var arrow = SectionDirection(parent.View, cut, sectionLine);
            var standardRay=standardMother && full && !range.Rotated && !profileOnly
                ? SectionRay(parent.View,cut,firstAngle):0;
            var target=replace!=null ? slot : default;
            if(replace==null && standardRay!=0)
                target=FindSectionSlot(occupied,parent.Bounds,actual.Width/2+padding,actual.Height/2+padding,
                    true,vertical:Math.Abs(standardRay)==1,ray:standardRay);
            if(!target.Valid && replace==null)
                target=FindSectionSlot(occupied,parent.Bounds,actual.Width/2+padding,actual.Height/2+padding,
                    full && !range.Rotated && !profileOnly,arrow.X,arrow.Y,vertical?actual.Y:actual.X,vertical);
            if (!target.Valid) return false;
            if (Math.Abs(actual.X - target.X) > EntityTolerance || Math.Abs(actual.Y - target.Y) > EntityTolerance)
                DrawingSheetLayout.MoveCenter(cut, actual, target.X, target.Y);
            // 视图位置及比例确定后才读取边线，避免保存移动前的投影坐标。
            var geometry = ReadGeometry(cut, includeCircles: true, partCoordinates: cut.ReferencedDocument is IPartDoc);
            AlignSectionOutline(geometry);
            var envelope = geometry.Bounds.Inset(-padding);
            if (!geometry.Bounds.Valid || !SectionArea().Contains(envelope, EntityTolerance) || title.Valid && title.Intersects(envelope, 0) ||
                occupied.Any(bounds => bounds.Intersects(envelope, 0)))
            {
                PluginDiagnosticLog.Record("工程图局部剖视", parent.View.GetName2() + " · 剖视边界无法放入图纸可用区域。");
                return false;
            }
            var originalMatrix=replace?.ModelToViewTransform?.ArrayData as double[];
            if(replace!=null && (!InStandardSlot(parent.View,cut,originalMatrix,firstAngle) ||
                !Close(actual.Width,slot.Width) || !Close(actual.Height,slot.Height)))
            {
                PluginDiagnosticLog.Record("工程图剖视","P13 标准位置方向或外形未核实 · "+actual.Width+"×"+actual.Height+
                    " · "+slot.Width+"×"+slot.Height);
                return false;
            }
            if (!addMeasurements(geometry))
            {
                PluginDiagnosticLog.Record("工程图局部剖视", parent.View.GetName2() + " · 未能核实剖面尺寸的实际引用。");
                return false;
            }
            // 水平及竖直剖切均用实测模型轴心，不拿视图中心代替。
            foreach(var axis in companion==null ? new[]{mouth.Axis} : new[]{mouth.Axis,companion})
            if (!pocketCuts.Contains(axis) && AxialProjection(cut,axis,out var horizontal,out var center))
            {
                if (!HasFullAxis(cut,horizontal,center) && !InsertFullViewCenterline(geometry,horizontal,center))
                    PluginDiagnosticLog.Record("工程图剖视轴线",cut.GetName2()+" · 未能插入贯穿轴线。");
            }
            var name = cut.GetName2();
            sectionEvidence[name] = (full,mouth.Axis,companion,range.Rotated,parent.View.GetName2());
            if(standardRay!=0 && OnSectionRay(parent.View,cut,standardRay))
                standardSectionPlaces[name]=(parent.View.GetName2(),standardRay);
            if(replace!=null) sectionSlots.Add(name,(replace.GetName2(),vertical,originalMatrix,firstAngle));
            PluginDiagnosticLog.Record("工程图剖视", name + (profileOnly ? " · 移出断面" : range.Rotated ? " · 旋转剖" : range.Path!=null ? " · 阶梯剖" : full ? " · 全剖" : " · 局部剖") +
                " · 跟随图纸比例 · " + (DrawingAnnotationRules.SectionDirectionPenalty(geometry.Bounds.X - parent.Bounds.X,
                    geometry.Bounds.Y - parent.Bounds.Y, arrow.X, arrow.Y) == 0 ? "箭头同侧" : "避让邻图"));
            retained = true;
            return true;
        }
        catch (COMException error)
        {
            RecordNativeAnnotation("局部剖视", parent.View, error);
            return false;
        }
        finally
        {
            document.ClearSelection2(true);
            if (!retained && (cut != null || segments.Count>0))
            {
                RollbackDerived(drawing,parent,previousNames,oldSketchCount,segments.ToArray());
                if (parent.View.GetSectionLineCount2(out _) != oldLineCount)
                    throw new DrawingToolException("未能核实局部剖视已撤除，草稿未保存。");
            }
            if (drawingName.Length > 0) drawing.ActivateView(drawingName);
            document.ClearSelection2(true);
        }
    }

    private void AlignSectionOutline(ViewGeometry section)
    {
        // Some native partial views return their transient edge vertices with the view origin already applied.
        // Accept a single native origin offset only when it puts the actual linework inside the unannotated view.
        if (section.Lines.Count < 4 || section.View.Position is not double[] origin || origin.Length < 2) return;
        var sheet = section.Bounds;
        var points = section.Lines.SelectMany(line => new[] { line.Start, line.End }).ToArray();
        var linework = new DrawingBounds(points.Min(point => point[0]), points.Min(point => point[1]),
            points.Max(point => point[0]), points.Max(point => point[1]));
        if (!sheet.Valid || !linework.Valid || sheet.Contains(linework, WitnessTolerance)) return;
        var frames = new[] { (X: -origin[0], Y: 0d), (X: 0d, Y: -origin[1]), (X: -origin[0], Y: -origin[1]) }
            .Where(offset => sheet.Contains(linework.Offset(offset.X, offset.Y), WitnessTolerance))
            .Distinct().Take(2).ToArray();
        if (frames.Length != 1) return;
        var (dx, dy) = frames[0];
        double[] Translate(double[] point) => new[] { point[0] + dx, point[1] + dy, point[2] };
        for (var index = 0; index < section.Lines.Count; index++)
        {
            var line = section.Lines[index];
            section.Lines[index] = new ProjectedEdge(line.Entity, Translate(line.Start), Translate(line.End));
        }
    }

    private static object[] ActiveSketchSegments(IView view) =>
        ((view.GetSketch() as ISketch)?.GetSketchSegments() as object[] ?? Array.Empty<object>());

    private static IEnumerable<IView> SheetModelViews(IDrawingDoc drawing)
    {
        for (var view = (drawing.GetFirstView() as IView)?.GetNextView() as IView; view != null; view = view.GetNextView() as IView)
            yield return view;
    }

    private double[] ProjectDirection(IView view, double[] axis)
    {
        if (axis == null || axis.Length < 6) return null;
        var transform = view.ModelToViewTransform;
        var start = Project(axis, null, transform);
        var end = Project(new[] { axis[0] + axis[3], axis[1] + axis[4], axis[2] + axis[5] }, null, transform);
        return start == null || end == null ? null : new[] { end[0] - start[0], end[1] - start[1], end[2] - start[2] };
    }

    private DrawingBounds SectionArea()
    {
        // 保留图框左栏和上方修订栏。标题栏左侧的下部空白可供局部剖视利用。
        var area = DrawingSheetLayout.WorkingArea(page.Right + .009, page.Top + .012, title);
        return new DrawingBounds(Math.Max(page.Left, area.Left), page.Bottom, Math.Min(page.Right, area.Right), area.Top);
    }

    private static (double X, double Y) SectionDirection(IView parent, IView cut, IDrSection section)
    {
        try
        {
            if (section.GetArrowInfo() is double[] a && a.Length == 12 &&
                DrawingAnnotationRules.SectionArrowIssue(a, section.GetLineInfo() as double[], false) == null)
                return (a[3] - a[0], a[4] - a[1]);
        }
        catch (COMException) { } // 暂停图形刷新时可能尚未生成箭头，使用与自检一致的投影方向。
        if (parent.ModelToViewTransform?.ArrayData is double[] p && p.Length >= 9 &&
            cut.ModelToViewTransform?.ArrayData is double[] s && s.Length >= 9)
            return (-(p[0]*s[2] + p[3]*s[5] + p[6]*s[8]), -(p[1]*s[2] + p[4]*s[5] + p[7]*s[8]));
        return default;
    }

    private DrawingBounds FindSectionSlot(DrawingBounds[] occupied, DrawingBounds parent, double width, double height,
        bool full, double arrowX = 0, double arrowY = 0, double? aligned = null, bool vertical = false, int ray=0)
    {
        // width、height 是含尺寸留白的半宽及半高。所有候选只比较纸面数值，不反复移动原生视图。
        var area = SectionArea();
        if (!area.Valid || !(width > 0 && height > 0) || width*2 > area.Width || height*2 > area.Height) return default;
        var obstacles = title.Valid ? occupied.Concat(new[] { title }).ToArray() : occupied;
        var xs = new HashSet<double> { parent.X };
        var ys = new HashSet<double> { area.Bottom + height, area.Top - height, area.Y, parent.Y };
        if (!full || vertical)
        {
            xs.Add(area.Left + width);
            xs.Add(area.Right - width);
            xs.Add(area.X);
            for (var x = area.Left + width; x <= area.Right - width; x += Offset) xs.Add(x);
        }
        for (var y = area.Bottom + height; y <= area.Top - height; y += Offset) ys.Add(y);
        foreach (var other in obstacles)
        {
            if (!full || vertical) { xs.Add(other.X); xs.Add(other.Left - width); xs.Add(other.Right + width); }
            ys.Add(other.Top + height);
            ys.Add(other.Bottom - height);
        }
        if (full && vertical) ys=new HashSet<double> { aligned ?? parent.Y };
        if (full && !vertical) xs=new HashSet<double> { aligned ?? parent.X };
        var best = default(DrawingBounds);
        var bestRank = (double.MaxValue, double.MaxValue, double.MaxValue);
        foreach (var x in xs)
        foreach (var y in ys)
        {
            if(ray!=0 && !DrawingAnnotationRules.OnProjectionRay(ray,x-parent.X,y-parent.Y)) continue;
            var box = new DrawingBounds(x-width, y-height, x+width, y+height);
            if (!area.Contains(box, EntityTolerance)) continue;
            var space = Math.Min(Math.Min(box.Left-area.Left, area.Right-box.Right),
                Math.Min(box.Bottom-area.Bottom, area.Top-box.Top));
            foreach (var other in obstacles)
            {
                space = Math.Min(space, Math.Max(box.HorizontalClearance(other), box.VerticalClearance(other)));
                if (space < 0) break;
            }
            if (space < 0) continue;
            var penalty = DrawingAnnotationRules.SectionDirectionPenalty(x-parent.X, y-parent.Y, arrowX, arrowY);
            // 全剖保持同列或同行，优先箭头一侧并与母视图适当靠拢。局部剖先填较大的空白区，再选方向。
            (double, double, double) rank = full
                ? (penalty, space < Offset ? 1 : 0, Math.Abs(vertical ? x-parent.X : y-parent.Y))
                : (-(int)(space/Offset), penalty, -space);
            if (rank.CompareTo(bestRank) >= 0) continue;
            bestRank = rank;
            best = box;
        }
        return best;
    }

    private static bool MatchesRimPoint(double[] point, double[] rim, double radius) =>
        DrawingAnnotationRules.SectionRimPoint(point,rim,radius);

    private double[][] ProjectSectionRim(ViewGeometry parent, ViewGeometry section, double[] rim, double radius,bool? axialHorizontal=null)
    {
        // 纵剖的径向从剖面反投影，允许两端的母图方向相反。倒角沿原有母图方向取点。
        var inverse = (axialHorizontal.HasValue ? section.View : parent.View).ModelToViewTransform?.Inverse() as MathTransform;
        var first = Project(new[] { 0d, 0d, 0d }, null, inverse);
        var next = Project(axialHorizontal==true ? new[] { 0d, 1d, 0d } : new[] { 1d, 0d, 0d }, null, inverse);
        if (first == null || next == null) return Array.Empty<double[]>();
        var dx = next[0] - first[0];
        var dy = next[1] - first[1];
        var dz = next[2] - first[2];
        var length = Math.Sqrt(dx * dx + dy * dy + dz * dz);
        if (length <= EntityTolerance || Math.Abs(dx * rim[3] + dy * rim[4] + dz * rim[5]) / length > 0.02)
            return Array.Empty<double[]>();
        var scale = radius / length;
        var transform = section.View.ModelToViewTransform;
        return new[] {
            Project(new[] { rim[0] - scale * dx, rim[1] - scale * dy, rim[2] - scale * dz }, null, transform),
            Project(new[] { rim[0] + scale * dx, rim[1] + scale * dy, rim[2] + scale * dz }, null, transform)
        }.Where(point => point != null).ToArray();
    }

    private static bool SectionEdgeJoinsRims(ProjectedEdge line, double[][] first, double[][] second) =>
        first.Any(point => ProjectedEdge.SamePoint(line.Start, point)) &&
            second.Any(point => ProjectedEdge.SamePoint(line.End, point)) ||
        first.Any(point => ProjectedEdge.SamePoint(line.End, point)) &&
            second.Any(point => ProjectedEdge.SamePoint(line.Start, point));

    private static IVertex SectionRimVertex(ProjectedEdge line, IEdge edge, double[] rim, double radius, double[][] projected)
    {
        if (projected.Length>0 && !projected.Any(p=>ProjectedEdge.SamePoint(line.Start,p) ||
            ProjectedEdge.SamePoint(line.End,p))) return null;
        // 纸面投影只筛选候选边，实际标注必须回到模型上的同一端口。
        var first=edge.GetStartVertex() as IVertex;
        var second=edge.GetEndVertex() as IVertex;
        var p=first?.GetPoint() as double[];
        var q=second?.GetPoint() as double[];
        if (MatchesRimPoint(p,rim,radius)) return first;
        if (MatchesRimPoint(q,rim,radius)) return second;
        // 临时剖面实体可能包含平移量。核实参数曲线与拓扑顶点坐标的一一对应关系。
        if (projected.Length==0 || p?.Length<3 || q?.Length<3 || p==null || q==null) return null;
        var curve=edge.GetCurveParams3();
        if (curve?.StartPoint is not double[] s || curve.EndPoint is not double[] e) return null;
        var order=DrawingAnnotationRules.SectionVertexOrder(p,q,s,e);
        var start=MatchesRimPoint(s,rim,radius);
        var end=MatchesRimPoint(e,rim,radius);
        if (start!=end && order!=0) return start==(order==1) ? first : second;
        return null;
    }

    private static string SectionPointLog(double[] point) =>
        point == null ? "无" : Math.Round(point[0] * 1000, 2) + "," + Math.Round(point[1] * 1000, 2);

    internal static DrawingBounds SectionLabelBox(INote note)
    {
        if (note.GetExtent() is not double[] e || e.Length < 6) return default;
        var box = new DrawingBounds(e[0], e[1], e[3], e[4]);
        return box.Valid ? box.Inset(-DrawingAnnotationRules.TextClearance) : default;
    }

    // 只调整这次新建剖视的原生 A-A 等标题。尺寸排完再移动，保留原文字、母视图关联和模板格式。
    internal void ArrangeSectionLabels(IView[] views,IReadOnlyList<DrawingDimensionLabel> labels,List<string> findings)
    {
        if (audit==null && sectionEvidence.Count==0 && breakouts.Count==0) return;
        if(audit!=null) ReviewStandardSectionPlacement(views,findings);
        var area = SectionArea();
        var bodies = views.Select(v => (View: v, Box: DrawingBounds.Read(v))).Where(v => v.Box.Valid).ToArray();
        var occupied = bodies.Select(b => b.Box.Inset(viewBorder)).Where(b => b.Valid).ToList();
        if (title.Valid) occupied.Add(title);
        foreach (var (view, box) in bodies)
        {
            var name = view.GetName2();
            if (audit==null && !sectionEvidence.ContainsKey(name) && !breakouts.ContainsKey(name)) continue;
            try
            {
                if (view.GetSection() is not IDrSection section)
                {
                    if(view.GetBreakOutSectionCount()>0) CheckSectionHatch(view,name,findings);
                    continue;
                }
                CheckSectionHatch(view,name,findings);
                var letter = section.GetLabel();
                if (string.IsNullOrWhiteSpace(letter))
                {
                    findings.Add(name+" · P08 未读取到剖切字母，请核对剖切标识。");
                    continue;
                }
                var notes = audit?.Notes(view) ?? (view.GetNotes() as object[] ?? Array.Empty<object>()).OfType<INote>();
                var label = notes.FirstOrDefault(n => (n.PropertyLinkedText ?? "").Contains("<VLLABEL>") ||
                    DrawingAnnotationRules.NoteText(n.GetText()).Replace(" ", "")
                    .Replace("－", "-").Replace("–", "-").Replace("—", "-").Contains(letter + "-" + letter));
                if (label == null || label.GetAnnotation() is not IAnnotation annotation ||
                    annotation.Visible == (int)swAnnotationVisibilityState_e.swAnnotationHidden)
                {
                    findings.Add(name+" · P10 未读取到可见的剖视标题，请核对。");
                    continue;
                }
                var angle=view.Angle;
                var caption=DrawingAnnotationRules.RotationCaption(angle);
                if (audit==null && caption.Length>0 && !DrawingAnnotationRules.RotationMatches(label.GetText(),angle))
                {
                    var native=label.PropertyLinkedText;
                    if (!string.IsNullOrWhiteSpace(native) && !label.GetText().Contains("°"))
                        label.PropertyLinkedText=native+"  "+caption;
                    if (!DrawingAnnotationRules.RotationMatches(label.GetText(),angle))
                        findings.Add(name+" · HS11 请核对剖视标题的实际转角。");
                }
                var original = SectionLabelBox(label);
                if (!original.Valid || annotation.GetPosition() is not double[] p || p.Length < 3)
                {
                    findings.Add(name + " · 请核对剖视标题和尺寸的间距。");
                    continue;
                }
                var top=labels.Where(d=>d.View==view && d.Annotation!=annotation).Aggregate(box.Top,(y,d)=>Math.Max(y,d.HighestPoint));
                bool Clear(DrawingBounds candidate) => candidate.Valid && area.Contains(candidate,0) &&
                    !occupied.Any(b=>b.Intersects(candidate,0)) &&
                    !labels.Any(d=>d.Annotation!=annotation && (d.Bounds.Intersects(candidate,0) || d.CrossesText(candidate)));
                bool Above(DrawingBounds candidate) => DrawingAnnotationRules.SectionTitleMatches(candidate.X,candidate.Bottom,box.X,top);
                var clear=Clear(original);
                if(clear && Above(original)) { occupied.Add(original); continue; }
                if(audit!=null)
                {
                    findings.Add(name+" · "+DrawingAnnotationRules.SectionTitleFinding);
                    occupied.Add(original);
                    continue;
                }
                var positions=(from row in Enumerable.Range(0,DrawingAnnotationRules.PlacementAttempts)
                               let y=DrawingAnnotationRules.SectionTitleY(top,original.Height,row*Offset)
                               let target=original.Offset(box.X-original.X,y-original.Y)
                               where Clear(target)
                               select target).ToArray();
                var placed=false;
                var locked=label.LockPosition;
                PluginDiagnosticLog.Record("工程图剖视标题",name+" · 锁定 "+locked+" · 可用位置 "+positions.Length+" · 原位置 "+original.X+","+original.Y);
                if (!locked)
                {
                    foreach (var target in positions)
                    {
                        var xTarget=p[0]+target.X-original.X;
                        var yTarget=p[1]+target.Y-original.Y;
                        if (!annotation.SetPosition2(xTarget,yTarget,p[2])) continue;
                        try
                        {
                            var moved = SectionLabelBox(label);
                            if (!Clear(moved) || !Above(moved))
                            {
                                if (!moved.Valid || !Close(moved.X,original.X) || !Close(moved.Y,original.Y) ||
                                    !DrawingAnnotationRules.SectionAnchorReached(annotation.GetPosition() as double[],xTarget,yTarget))
                                    continue;
                                moved=target;
                            }
                            occupied.Add(moved);
                            placed = true;
                            break;
                        }
                        finally { if (!placed) annotation.SetPosition2(p[0], p[1], p[2]); }
                    }
                }
                if (!placed)
                {
                    occupied.Add(original);
                    if(clear) { findings.Add(name+" · "+DrawingAnnotationRules.SectionTitleFinding); continue; }
                    findings.Add(name + " · 剖视标题与图框或尺寸间距不足，请核对。");
                }
            }
            catch (COMException error)
            {
                RecordNativeAnnotation("剖视标题", view, error);
                findings.Add(name + " · 未能核实剖视标题位置，请核对。");
            }
        }
    }

    private void ReviewStandardSectionPlacement(IView[] views,List<string> findings)
    {
        if(document is not IDrawingDoc drawing) return;
        if(audit.Historical)
            foreach(var view in views.Where(v=>v.GetBreakOutSectionCount()>0))
                PluginDiagnosticLog.Record("历史工程图局部剖",audit.ViewName(view)+" · 无本次生成的边界证据，未进入草图编辑。");
        var standards=views.Where(StandardSectionMother).ToArray();
        foreach(var cut in views)
        {
            if(audit.UnverifiedDerived.Contains(cut) || cut.GetSection() is not IDrSection section ||
                section.GetPartialSection() || section.IsAligned() || DrawingAnnotationRules.RemovedProfile(cut.GetName2()) ||
                section.GetView() is not IView parent || !views.Contains(parent)) continue;
            if(!StandardSectionMother(parent))
            {
                // 斜向孔和斜剖允许使用真实辅助母图，只提示有明确同向、同模型标准母图的情形。
                if(standards.Any(v=>Equals(v.ReferencedDocument,parent.ReferencedDocument) &&
                    v.ReferencedConfiguration==parent.ReferencedConfiguration &&
                    DrawingAnnotationRules.SameSectionDirection(v.ModelToViewTransform?.ArrayData as double[],
                        parent.ModelToViewTransform?.ArrayData as double[])))
                    findings.Add(cut.GetName2()+" · P11 请核对是否能由现有标准母视图表达同一剖切路径。");
                continue;
            }
            if(!audit.PageNumbers.TryGetValue(parent,out var number) || number<1 || number>audit.Pages.Length ||
                audit.Pages[number-1].FirstOrDefault() is not IView sheetView ||
                drawing.Sheet[sheetView.GetName2()] is not ISheet sheet ||
                sheet.GetProperties2() is not double[] {Length:>=5} props) continue;
            var ray=SectionRay(parent,cut,props[4]!=0);
            if(ray==0 || OnSectionRay(parent,cut,ray)) continue;
            var box=DrawingBounds.Read(cut);
            var occupied=views.Where(v=>v!=cut).Select(DrawingBounds.Read).ToArray();
            if(box.Valid && FindSectionSlot(occupied,DrawingBounds.Read(parent),box.Width/2+Offset,box.Height/2+Offset,
                true,vertical:Math.Abs(ray)==1,ray:ray).Valid)
                findings.Add(cut.GetName2()+" · P11 对应标准投影方向仍有可用位置，请核对剖视位置。");
        }
    }

    private static void CheckSectionRotation(IView view, IDrSection section, string[] notes, string label, List<string> findings)
    {
        var radians=view.Angle;
        var caption=DrawingAnnotationRules.RotationCaption(radians);
        if (caption.Length==0) return;
        var letter=section.GetLabel();
        if (!notes.Any(n=>DrawingAnnotationRules.NoteText(n).Replace(" ","").Replace("－","-")
            .Replace("–","-").Replace("—","-").Contains(letter+"-"+letter) &&
            DrawingAnnotationRules.RotationMatches(n,radians)))
            findings.Add(label+" · HS11 请核对剖视标题，实际转角为"+caption+"。");
    }

    private void CheckCutAxis(IView view,double[] axis,List<string> findings)
    {
        if (!AxialProjection(view,axis,out var horizontal,out var center) || !HasFullAxis(view,horizontal,center))
            findings.Add(view.GetName2()+" · 请补齐贯穿孔口、台阶及底孔的中心线。");
        else PluginDiagnosticLog.Record("工程图剖视轴线",view.GetName2()+" · 已核实孔轴贯穿完整剖视。");
    }

    internal void VerifyPartialSections(DrawingReadback saved,List<string> findings)
    {
        VerifyProfiles(saved,findings);
        foreach(var pair in breakouts)
        {
            var side=saved.Views.FirstOrDefault(v=>v.GetName2()==pair.Key);
            if(side==null || side.GetBreakOutSectionCount()!=1 || side.ReferencedConfiguration!=pair.Value.Config ||
                !string.Equals(side.GetReferencedModelName(),pair.Value.Model,StringComparison.OrdinalIgnoreCase) ||
                !AxialProjection(side,pair.Value.Axis,out var along,out var center))
            {
                findings.Add(pair.Key+" · P04 请核实局部剖视的原始轮廓、深度与模型关联。");
                if(pair.Value.Half) saved.Coverage.Set(pair.Key+" · F36 半剖引用",null);
                continue;
            }
            VerifyBreakoutClearance(side,pair.Value.Half,findings);
            if(!pair.Value.Half) continue;
            var box=DrawingBounds.Read(side).Inset(viewBorder);
            var middle=along?box.Y:box.X;
            var valid=box.Valid && Math.Abs(middle-center)<=DrawingAnnotationRules.StationTolerance*saved.Scale(side) &&
                HasFullAxis(side,along,center) && saved.Dimensions(side).Any(d=>
                    saved.Kind(d)==swDimensionType_e.swChamferDimension && saved.Annotation(d) is IAnnotation a &&
                    !saved.Dangling(a) && !saved.Overridden(d) && saved.OnPaper(a) &&
                    saved.Attached(a).Any(e=>e is IEdge or IFace2));
            saved.Coverage.Set(pair.Key+" · F36 半剖轴线、轮廓与原生倒角引用",valid?true:null);
            if(!valid) findings.Add(pair.Key+" · F36 请核对原位半剖的贯通轴线、保留外形和倒角关联。");
        }
        if (sectionEvidence.Count == 0) return;
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var view in saved.Views)
        {
            var name = view.GetName2();
            if (!sectionEvidence.TryGetValue(name, out var expected) || view.GetSection() is not IDrSection section) continue;
            names.Add(name);
            if(sectionSlots.TryGetValue(name,out var slot) && (section.GetView() is not IView original ||
                section.GetPartialSection() || !InStandardSlot(original,view,slot.Matrix,slot.FirstAngle) ||
                saved.Views.Any(v=>v.GetName2()==slot.Old)))
                findings.Add(name+" · P14 请核对剖视方向、标准投影位置及原投影是否重复。");
            if(standardSectionPlaces.TryGetValue(name,out var place) && (section.GetView() is not IView mother ||
                mother.GetName2()!=place.Parent || !StandardSectionMother(mother) || !OnSectionRay(mother,view,place.Ray)))
                findings.Add(name+" · P14 复开后未能核实剖视仍在对应的标准投影位置。");
            // 重开后的比例由 DrawingEngine.ReadFindings 与同页其他视图统一核查。
            if (section.GetPartialSection() == expected.Full) findings.Add(name + " · 剖视范围发生变化，请核对。");
            if(section.GetView() is not IView parent || parent.GetName2()!=expected.Parent ||
                section.IsAligned()!=expected.Rotated || !CutPasses(parent,section,expected.Axis) ||
                expected.Companion!=null && !CutPasses(parent,section,expected.Companion))
                findings.Add(name+(pocketCuts.Contains(expected.Axis)?" · PK20 请核对剖切路径、母视图和槽壁截面。":" · P09 请核对剖切路径、母视图和目标孔轴。"));
            if(!pocketCuts.Contains(expected.Axis) && !DrawingAnnotationRules.RemovedProfile(name)) CheckCutAxis(view, expected.Axis, findings);
            if(expected.Companion!=null) CheckCutAxis(view,expected.Companion,findings);
        }
        if (sectionEvidence.Keys.Any(name => !names.Contains(name)))
            throw new DrawingToolException("草稿重开后未能核对关联剖视，已保留原图。");
    }
}
