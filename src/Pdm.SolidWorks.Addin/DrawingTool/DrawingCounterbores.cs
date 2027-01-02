using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace Upton.Pdm.SolidWorks.Drawing;

internal sealed partial class DrawingDimensioner
{
    private readonly List<string> verifiedHoleNotes = new List<string>();

    private ViewGeometry layoutFront;
    // 仅处理正面看到完整外圆的单实体回转件。逐面确认同轴，避免忽略扁位、槽和径向孔。
    private static bool RevolvedOnly(IView front,double[] axis,bool allowFillets=false)
    {
        if(front.ReferencedDocument is not IPartDoc part ||
            part.GetBodies2((int)swBodyType_e.swSolidBody,true) is not object[] solids || solids.Length!=1 ||
            solids[0] is not IBody2 body || body.GetFaces() is not object[] faces || faces.Length==0) return false;
        foreach(var item in faces)
        {
            if(item is not IFace2 f || f.GetSurface() is not ISurface s) return false;
            if(s.IsPlane()) { if(!IsPerpendicularPlane(f,axis)) return false; }
            else if(!s.IsCylinder() && !s.IsCone() && !(allowFillets && s.IsTorus() && SameAxis(s.TorusParams as double[],axis))) return false;
            if(f.GetEdges() is not object[] edges || edges.Length==0) return false;
            foreach(var edge in edges)
            {
                if(edge is not IEdge e || e.GetCurve() is not ICurve c) return false;
                if(c.IsCircle() && c.CircleParams is double[] circle && SameAxis(circle,axis) &&
                    e.GetCurveParams3() is ICurveParamData p && Math.Abs(p.UMaxValue-p.UMinValue)>=6.28) continue;
                if(!s.IsPlane() && e.GetTwoAdjacentFaces2() is object[] {Length:2} neighbors &&
                    neighbors.All(face=>Equals(face,f))) continue; // 周期曲面的自身接缝。
                return false;
            }
        }
        return true;
    }

    // F29 仅接受外圆、同轴端部弧与两条铣平弦。其他孔口、斜投影、内孔和未识别线条一律保留。
    private bool RepeatedFlatEnd(ViewGeometry end,ViewGeometry profile)
    {
        if(end==null || profile==null || !dimensionedFlats.TryGetValue(profile.View,out var sizes) ||
            end.HasUnverifiedCurves || end.ObliqueCircles!=0 || end.CurvedEdges.Count!=0 ||
            end.EndArcs.Count!=0 || end.Rims.Count!=0 || end.Lines.Count!=2 || !(end.Scale>0) ||
            end.View.IsBroken() || end.View.IsCropped() || end.View.GetBreakOutSectionCount()!=0 ||
            end.View.GetBaseView()==null || end.View.ReferencedDocument is not IPartDoc part ||
            part.GetBodies2((int)swBodyType_e.swSolidBody,true) is not object[] solids || solids.Length!=1) return false;
        var box=end.Bounds.Inset(end.Border);
        if(!box.Valid || !EquivalentValue(box.Width/end.Scale,sizes.Diameter) ||
            !EquivalentValue(box.Height/end.Scale,sizes.Diameter)) return false;
        var edges=end.Lines.OrderBy(e=>e.Start[0]).ToArray();
        if(edges.Any(e=>!e.Aligned(false) || !Close((e.Start[1]+e.End[1])/2,box.Y)) ||
            !Close((edges[0].Start[0]+edges[1].Start[0])/2,box.X) ||
            !EquivalentValue((edges[1].Start[0]-edges[0].Start[0])/end.Scale,sizes.Gap)) return false;
        var rims=end.Circles.Concat(end.Arcs.Select(a=>a.Rim)).ToArray();
        if(rims.Length==0 || end.Circles.Count>1 || end.Arcs.Any(a=>!a.TrueShape) ||
            !rims.Any(r=>EquivalentValue(r.Diameter,sizes.Diameter)) ||
            rims.Any(r=>!Close(r.X,box.X) || !Close(r.Y,box.Y) || !SameAxis(r.Axis,rims[0].Axis) ||
                !(ExteriorCylinderRim(r) || AdjacentFaces(r.Entity).Any(f=>!f.FaceInSurfaceSense() &&
                    f.GetSurface() is ISurface surf && surf.IsCone())))) return false;
        var profileRims=profile.Rims.Concat(profile.EndArcs).ToArray();
        if(rims.Any(r=>!profileRims.Any(p=>DrawingAnnotationRules.SameOpening(p.Axis,r.Axis))) ||
            !edges.All(e=>end.Arcs.Any(a=>ProjectedEdge.SamePoint(e.Start,a.Start) || ProjectedEdge.SamePoint(e.Start,a.End)) &&
                          end.Arcs.Any(a=>ProjectedEdge.SamePoint(e.End,a.Start) || ProjectedEdge.SamePoint(e.End,a.End)))) return false;
        return !(audit?.Dimensions(end.View) ?? Dimensions(end.View).ToArray()).Any(d=>d.GetAnnotation() is not IAnnotation a ||
            a.Visible!=(int)swAnnotationVisibilityState_e.swAnnotationHidden);
    }

    // F04 保留已有左视供维护。面积按纸面投影组包络计算，图框、标题栏、相邻图和尺寸均预留间隔。
    private bool SpareLeftProjection(DrawingOrthographicViews views,IView[] all)
    {
        var area=DrawingSheetLayout.WorkingArea(sheetWidth,sheetHeight,title);
        var front=DrawingBounds.Read(views.Front);
        var side=DrawingBounds.Read(views.Side);
        var top=DrawingBounds.Read(views.Top);
        if(!area.Valid || !front.Valid || !side.Valid || !top.Valid) return false;
        var group=front.Union(side).Union(top);
        var m=views.Front.ModelToViewTransform?.ArrayData as double[];
        var right=DrawingAnnotationRules.ViewAxis(m,0);
        var up=DrawingAnnotationRules.ViewAxis(m,1);
        if(!DrawingAnnotationRules.AllowSpareLeftView(
            right!=0 && DrawingAnnotationRules.ViewAxis(views.Side.ModelToViewTransform?.ArrayData as double[],2)==-right,
            up!=0 && DrawingAnnotationRules.ViewAxis(views.Top.ModelToViewTransform?.ArrayData as double[],2)==up,
            area.Contains(group,0),group.Width,group.Height,area.Width,area.Height)) return false;
        var reserved=side.Inset(-Offset);
        if(!page.Contains(reserved,0) || title.Valid && title.Intersects(reserved,0)) return false;
        foreach(var view in all)
        {
            if(view==views.Side) continue;
            var bounds=DrawingBounds.Read(view);
            if(!bounds.Valid || bounds.Intersects(reserved,0)) return false;
            foreach(var d in audit?.Dimensions(view) ?? Dimensions(view).ToArray())
            {
                var ann=audit?.Annotation(d) ?? d.GetAnnotation() as IAnnotation;
                if(ann==null) return false;
                if(ann.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden) continue;
                var label=DrawingDimensionLabel.ReadVisible(view,d,ann,audit);
                if(label==null || label.Bounds.Intersects(reserved,0) || label.CrossesText(reserved)) return false;
            }
        }
        return true;
    }

    internal void CheckRepeatedProjection(DrawingOrthographicViews views,IView[] all,List<string> findings,bool generated)
    {
        if(views==null || !generated && audit==null) return;
        try
        {
            var front=views.Front;
            if(SeparateBodies(front)) return; // MB10 保留可能承载其他实体的投影
            var side=views.Side;
            var top=views.Top;
            var geometry=layoutFront;
            if(geometry==null && !witnessGeometry.TryGetValue(front,out geometry)) return;
            if(top.ReferencedConfiguration!=front.ReferencedConfiguration || side.ReferencedConfiguration!=front.ReferencedConfiguration ||
                !ReferenceEquals(top.ReferencedDocument,front.ReferencedDocument) || !ReferenceEquals(side.ReferencedDocument,front.ReferencedDocument) ||
                top.IsFlatPatternView() || front.IsFlatPatternView() || side.IsFlatPatternView()) return;
            // 建图时原生实线修复可能替换尺寸对象。待各视图完成关联修复后才选择保留项。
            if(generated) overallReview=findings;
            else ReviewOverallPairs(geometry,side,top,findings);
            layoutGeometry.TryGetValue(top,out var topShape);
            layoutGeometry.TryGetValue(side,out var sideShape);
            if(topShape==null && audit!=null) witnessGeometry.TryGetValue(top,out topShape);
            if(sideShape==null && audit!=null) witnessGeometry.TryGetValue(side,out sideShape);
            topShape??=layoutTop;
            sideShape??=layoutSide;
            if(audit!=null) ReviewFlatSteps(geometry,topShape,findings);
            // WM05/08 保护独有的截面投影。其余重复纵向投影仍按原有关联和净空判断。
            bool member=Stock?.SingleStock==true;
            // 端面包含独立的传动、相位和安装信息，不按普通轴套的相同轮廓精简。
            if(Transmission?.Certain==true && Transmission.Wheel && Transmission.Config==front.ReferencedConfiguration &&
                DrawingEngine.SamePath(Transmission.Source,front.GetReferencedModelName())) return;
            if(SpringScope(front) && Spring.NeedsEnd) return;
            if(!member && MergeAxialPeers(geometry,sideShape,topShape,all,findings)) return;
            if(!member && RedundantFlattedEnd(geometry,sideShape,topShape,all))
            {
                if(audit!=null)
                {
                    findings.Add(top.GetName2()+" · F29 对边距已在左视图核实，俯视图可省略。");
                    return;
                }
                var endName=top.GetName2();
                document.ClearSelection2(true);
                try
                {
                    if(document.Extension.SelectByID2(endName,"DRAWINGVIEW",0,0,0,false,0,null,0) &&
                        document.Extension.DeleteSelection2(0))
                    {
                        layoutGeometry.Remove(top);
                        if(layoutTop==topShape) layoutTop=null;
                        PluginDiagnosticLog.Record("工程图视图精简",endName+" · F29 对边距由左视图承接");
                        return;
                    }
                }
                finally { document.ClearSelection2(true); }
            }
            if(!member && (MergeEquivalentSide(geometry,sideShape,topShape,all,findings) ||
                MergeEquivalentSide(geometry,topShape,sideShape,all,findings))) return;
            var duplicateEnd=RepeatedFlatEnd(sideShape,topShape);
            var hub=FindMainCircle(geometry);
            var cylindrical=hub is Anchor rim && ExteriorCylinderRim(rim) && CircleFillsBody(geometry,rim);
            // F03/F18 共用同一套轮廓、尺寸、从属关系和公差检查。俯视有独立信息时再审视侧视。
            bool Plain(IView candidate,ViewGeometry shape)
            {
                if(shape==null) witnessGeometry.TryGetValue(candidate,out shape);
                if(shape==null || shape.HasUnverifiedCurves || shape.Lines.Count<4 || shape.Arcs.Count!=0 ||
                    shape.Circles.Count!=0 || shape.CurvedEdges.Count!=0 || shape.EndArcs.Count!=0) return false;
                var box=DrawingBounds.Read(candidate).Inset(viewBorder);
                if(!cylindrical && ReferenceEquals(candidate,views.Top) && box.Valid && candidate.ScaleDecimal>0 && geometry.Scale>0)
                {
                    var main=geometry.Bounds.Inset(viewBorder);
                    var k=candidate.ScaleDecimal;
                    if(main.Valid && DrawingAnnotationRules.RepeatedPlateOutline(
                        shape.Lines.Select(l=>((l.Start[0]-box.Left)/k,(l.Start[1]-box.Bottom)/k,(l.End[0]-box.Left)/k,(l.End[1]-box.Bottom)/k)),
                        geometry.Lines.Select(l=>((l.Start[0]-main.Left)/geometry.Scale,(l.Start[1]-main.Bottom)/geometry.Scale,
                            (l.End[0]-main.Left)/geometry.Scale,(l.End[1]-main.Bottom)/geometry.Scale)),
                        box.Width/k,main.Height/geometry.Scale,box.Height/k,DrawingAnnotationRules.StationTolerance)) return true;
                }
                return box.Valid && DrawingAnnotationRules.RectanglePerimeter(shape.Lines.Select(e=>
                    (e.Start[0],e.Start[1],e.End[0],e.End[1])),box.Left,box.Bottom,box.Right,box.Top,
                    DrawingAnnotationRules.StationTolerance*candidate.ScaleDecimal);
            }
            var plate=!cylindrical && !duplicateEnd;
            // 后文 side 是保留项，top 是待精简项。只有俯视具备厚度证据才按等效优先级换位。
            var topRequired=retainedSpans.Any(e=>e.View==top.GetName2()) || plate && !Plain(top,topShape);
            var sideRequired=retainedSpans.Any(e=>e.View==side.GetName2());
            var sidePlain=!duplicateEnd && Plain(side,sideShape);
            bool TopThickness()
            {
                var box=DrawingBounds.Read(top).Inset(viewBorder);
                return box.Valid && ReadLinearSpans(top).Any(s=>!s.Horizontal && !s.Dimension.GetOverride() &&
                    s.Dimension.ShowDimensionValue && !s.Annotation.IsDangling() &&
                    DrawingAnnotationRules.SameLinearExtent(box.Bottom,box.Top,s.Start,s.End,EntityTolerance));
            }
            var swap=duplicateEnd || DrawingAnnotationRules.KeepTopForThickness(sidePlain,
                sidePlain && !sideRequired && !topRequired && TopThickness(),topRequired,sideRequired);
            if(!swap && topRequired) return;
            if(swap) (side,top)=(top,side);
            if(member && (DrawingBounds.Read(top).Width<DrawingBounds.Read(front).Width/2 ||
                DrawingBounds.Read(top).Height<DrawingBounds.Read(front).Height/2 &&
                DrawingBounds.Read(front).Height>DrawingBounds.Read(front).Width)) return;
            var a=DrawingBounds.Read(side).Inset(viewBorder);
            var b=DrawingBounds.Read(top).Inset(viewBorder);
            var scale=side.ScaleDecimal;
            var ratio=top.ScaleDecimal;
            if(!a.Valid || !b.Valid || !(scale>0 && ratio>0) ||
                !EquivalentValue((swap?a.Height:a.Width)/scale,(swap?b.Width:b.Height)/ratio)) return;
            var frontBox=geometry.Bounds.Inset(viewBorder);
            if(plate)
            {
                // 仅省略完整矩形的厚度投影。四条边均须占满对应边界，另两投影已标出跨度和厚度。
                if(!frontBox.Valid || !EquivalentValue((swap?frontBox.Height:frontBox.Width)/geometry.Scale,(swap?b.Height:b.Width)/ratio) ||
                   (swap?b.Width:b.Height)/ratio>=Math.Min(frontBox.Width,frontBox.Height)/geometry.Scale) return;
            }
            else if(!duplicateEnd && !EquivalentValue(a.Height/scale,b.Width/ratio)) return;
            var dependent=all.Any(v=>!ReferenceEquals(v,top) && v.GetBaseView() is IView parent && parent.GetName2()==top.GetName2()) ||
                top.GetSection()!=null || top.GetDetail()!=null;
            if(dependent || top.GetBreakOutSectionCount()!=0 || top.GetSectionLineCount2(out _)!=0 ||
                top.IsBroken() || top.IsCropped() || retainedSpans.Any(e=>e.View==top.GetName2())) return;
            for(var note=top.GetFirstAnnotation3();note!=null;note=note.GetNext3())
                if(note.Visible!=(int)swAnnotationVisibilityState_e.swAnnotationHidden &&
                    note.GetType()!=(int)swAnnotationType_e.swDisplayDimension && note.GetType()!=(int)swAnnotationType_e.swCenterLine) return;
            var lengths=ReadLinearSpans(side).Where(s=>s.Horizontal!=swap && !s.Dimension.GetOverride() && s.Dimension.ShowDimensionValue && !s.Annotation.IsDangling() &&
                DrawingAnnotationRules.SameLinearExtent(swap?a.Bottom:a.Left,swap?a.Top:a.Right,s.Start,s.End,EntityTolerance)).ToArray();
            if(!duplicateEnd && lengths.Length==0) return;
            var dims=(audit?.Dimensions(top) ?? Dimensions(top).ToArray()).Where(d=>d.GetAnnotation() is IAnnotation ann &&
                ann.Visible!=(int)swAnnotationVisibilityState_e.swAnnotationHidden).ToArray();
            var repeated=ReadLinearSpans(top,dims).Where(s=>PlainLinearCandidate(s.Dimension) &&
                (s.Horizontal ? (plate || swap) && DrawingAnnotationRules.SameLinearExtent(b.Left,b.Right,s.Start,s.End,EntityTolerance)
                : DrawingAnnotationRules.SameLinearExtent(b.Bottom,b.Top,s.Start,s.End,EntityTolerance))).ToArray();
            if(dims.Length!=repeated.Length) return;
        // 已通过 Plain 的重复轮廓及全厚度核对后，仅允许撤去无独立控制的等效投影。
        if(plate && dims.Length!=0 && !swap && !Plain(top,topShape)) return;
            if(plate)
            {
                var widthShown=ReadLinearSpans(front).Any(s=>s.Horizontal!=swap && !s.Dimension.GetOverride() &&
                    s.Dimension.ShowDimensionValue && DrawingAnnotationRules.SameLinearExtent(
                        swap?frontBox.Bottom:frontBox.Left,swap?frontBox.Top:frontBox.Right,s.Start,s.End,EntityTolerance));
                if(!DrawingAnnotationRules.PlainPlateProjection(generated || audit!=null,plate,!dependent,
                    lengths.Length>0,widthShown,top.GetBreakOutSectionCount()!=0 || top.GetSection()!=null)) return;
            }
            else if(!duplicateEnd && !DrawingAnnotationRules.RedundantProjection(generated || audit!=null,
                RevolvedOnly(front,hub.Value.Axis),EquivalentValue((swap?a.Width:a.Height)/scale,hub.Value.Diameter),true,dependent,false)) return;
            if(!duplicateEnd && dims.Length==0 && SpareLeftProjection(views,all)) return;
            if(audit!=null) { findings.Add(top.GetName2()+" · "+(duplicateEnd?"F29 铣平端视图未发现独有信息，请核对是否需保留。":DrawingAnnotationRules.RepeatedProjection)); return; }
            var name=top.GetName2();
            document.ClearSelection2(true);
            try
            {
                if(document.Extension.SelectByID2(name,"DRAWINGVIEW",0,0,0,false,0,null,0) &&
                    document.Extension.DeleteSelection2(0))
                    PluginDiagnosticLog.Record("工程图视图精简",name+" · 与"+side.GetName2()+"表达同一轴向尺寸。");
                else findings.Add(name+" · "+DrawingAnnotationRules.RepeatedProjection);
            }
            finally { document.ClearSelection2(true); }
        }
        catch(COMException ex) { RecordNativeAnnotation("重复投影核对",views.Front,ex); }
    }

    private readonly struct Counterbore
    {
        internal Counterbore(Anchor mouth, Anchor bore, double[] floor, double depth, string pilotEnd,
            IFace2 mouthWall=null,IFace2 pilotWall=null,double[] pilotBottom=null,double[][] deeper=null)
        {
            Mouth=mouth; Bore=bore; Floor=floor; Depth=depth; PilotEnd=pilotEnd;
            MouthWall=mouthWall; PilotWall=pilotWall; PilotBottom=pilotBottom; Deeper=deeper??Array.Empty<double[]>();
        }

        internal IFace2 MouthWall { get; }
        internal IFace2 PilotWall { get; }
        internal double[] PilotBottom { get; }
        internal double[][] Deeper { get; }
        internal double[] LastBottom => Deeper.Length==0?PilotBottom:Deeper[Deeper.Length-1];

        internal string PilotEnd { get; }
        internal bool SteppedBlind => PilotEnd?.TrimStart().StartsWith("深",StringComparison.Ordinal)==true;

        internal Anchor Mouth { get; }
        internal Anchor Bore { get; }
        internal double[] Floor { get; }
        internal double Depth { get; }
    }

    private sealed partial class ViewGeometry
    {
        // 曲面入口的台肩只能作为直径引用，不能作为剖视或实际入口平面。
        internal readonly List<(IFeature Owner,Anchor Rim,Anchor Pilot,double[] Normal)> ShoulderRims=new();
        internal readonly List<Anchor[]> ConfirmedShoulders=new();
    }

    private void CaptureShoulder(ViewGeometry view,Anchor rim,Anchor[] inner,IFace2 wall)
    {
        var floor=view.OpeningFor(rim).Face;
        if(floor?.Normal is not double[] normal || !DrawingAnnotationRules.FacesOpening(normal,Frame(view.View).Matrix) ||
            floor.GetLoopCount()!=2) return;
        var owner=view.Owner(wall);
        var kind=view.WizardKind(owner);
        var blind=kind==nameof(swWzdHoleTypes_e.swCounterBoreBlind);
        if((!blind && kind!=nameof(swWzdHoleTypes_e.swCounterBoreThru)) ||
            !ReferenceEquals(wall.GetFeature(),owner) || HoleDefinitions.Get(owner) is not IWizardHoleFeatureData2 spec ||
            !EquivalentValue(spec.CounterBoreDiameter,rim.Diameter)) return;
        var bore=blind?spec.HoleDiameter:spec.ThruHoleDiameter;
        var pilots=inner.Where(h=>EquivalentValue(h.Diameter,bore) &&
            AxisDistance(rim.Axis,h.Axis)<=DrawingAnnotationRules.StationTolerance &&
            ReferenceEquals(view.OpeningFor(h).Face,floor)).Take(2).ToArray();
        if(pilots.Length!=1 || view.OpeningFor(pilots[0]).Wall is not IFace2 pilotWall ||
            !ReferenceEquals(pilotWall.GetFeature(),owner) || pilots[0].Entity is not IEdge edge ||
            (!blind && ReadPilotEnd(rim,pilots[0],floor,edge,pilotWall).Trim()!="通"))
        {
            PluginDiagnosticLog.Record("工程图沉孔台肩",view.View.GetName2()+" · "+owner.Name+" · 同面底孔或贯穿终止面未核实");
            return;
        }
        // P02 圆柱孔与另一端独立螺纹相邻时，按底孔实体壁核对轴向终点。
        // 台肩是第二级深度的起点，孔向导的总深度从原始入口计。
        if(blind)
        {
            var far=CircleEdges(pilotWall).Where(t=>!ReferenceEquals(t.Edge,edge) &&
                SameAxis(rim.Axis,t.Circle) && EquivalentValue(t.Circle[6]*2,bore)).Take(2).ToArray();
            if(far.Length!=1 || !DrawingAnnotationRules.BlindShoulder(rim.Axis,normal,far[0].Circle,
                spec.CounterBoreDepth,spec.HoleDepth))
            {
                PluginDiagnosticLog.Record("工程图沉孔台肩",view.View.GetName2()+" · "+owner.Name+
                    " · 盲底孔段待核实 · 入口至台肩 "+spec.CounterBoreDepth+" · 入口至孔底 "+spec.HoleDepth+
                    " · 台肩至孔底 "+(far.Length==1?AxisDistance(rim.Axis,far[0].Circle):0));
                return;
            }
        }
        if(!view.ShoulderRims.Any(s=>ReferenceEquals(s.Owner,owner) &&
            DrawingAnnotationRules.SameOpening(s.Rim.Axis,rim.Axis)))
            view.ShoulderRims.Add((owner,rim,pilots[0],normal));
    }

    // P02 曲面入口可能只留下圆弧。从当前视图可见的底孔圆反查同一台肩的大径，
    // 不把补查到的模型边当作可见边，未显示的大径不能作为标注引用。
    private void CapturePilotShoulder(ViewGeometry view,Anchor pilot)
    {
        if(view.ShoulderRims.Any(s=>ReferenceEquals(s.Pilot.Entity,pilot.Entity))) return;
        var (floor,wall)=view.OpeningFor(pilot);
        if(wall==null || floor==null || view.WizardKind(view.Owner(wall)) is not
            (nameof(swWzdHoleTypes_e.swCounterBoreBlind) or nameof(swWzdHoleTypes_e.swCounterBoreThru))) return;
        var trace=view.View.GetName2()+" · "+view.Owner(wall).Name+" · 可见圆 "+Millimetres(pilot.Diameter);
        if(floor.GetLoopCount()!=2 || floor.Normal is not double[] normal ||
            !DrawingAnnotationRules.FacesOpening(normal,Frame(view.View).Matrix))
        {
            PluginDiagnosticLog.Record("工程图盲孔核对",trace+" · 台肩未正对当前投影");
            return;
        }
        // 只在反查孔向导的台肩时允许大径被外圆截短。供测量的底孔仍须为完整可见实圆。
        var larger=CircleEdges(floor,false).Where(r=>SameAxis(pilot.Axis,r.Circle) &&
            r.Circle[6]*2>pilot.Diameter+EntityTolerance).Take(2).ToArray();
        if(larger.Length!=1)
        {
            PluginDiagnosticLog.Record("工程图盲孔核对",trace+" · 同轴外弧数 "+larger.Length);
            return;
        }
        var rim=larger[0];
        var diameter=rim.Circle[6]*2;
        var outer=AdjacentFaces(rim.Edge).FirstOrDefault(f=>IsInternalCylinder(f,rim.Circle,diameter));
        if(outer==null || CircleEdges(outer).Any(e=>!ReferenceEquals(e.Edge,rim.Edge))) return;
        CaptureShoulder(view,new Anchor(rim.Edge,pilot.X,pilot.Y,diameter,rim.Circle),new[]{pilot},outer);
        PluginDiagnosticLog.Record("工程图盲孔核对",trace+" · 外弧 "+Millimetres(diameter)+" · 台肩数 "+view.ShoulderRims.Count);
    }

    private void RetainShoulderOpenings(ViewGeometry view,HashSet<object> selected,
        ViewGeometry[] primary,ViewGeometry[] existing)
    {
        if(view.ShoulderRims.Count==0) return;
        foreach(var shoulder in view.ShoulderRims)
        {
            var taps=view.Circles.Where(t=>DrawingAnnotationRules.TapBehindShoulder(shoulder.Pilot.Axis,shoulder.Normal,t.Axis))
                .Where(t=>
                {
                    var (face,wall)=view.OpeningFor(t);
                    var type=view.WizardKind(view.Owner(wall));
                    return type!=null && IsThreadOrCountersink(type) && !type.StartsWith("swCounter",StringComparison.Ordinal) &&
                        face?.Normal is double[] n && DrawingAnnotationRules.FacesOpening(n,Frame(view.View).Matrix);
                }).ToArray();
            if(!selected.Contains(shoulder.Rim.Entity) && !selected.Contains(shoulder.Pilot.Entity) &&
                !taps.Any(t=>selected.Contains(t.Entity))) continue;
            selected.Add(shoulder.Rim.Entity);
            selected.Add(shoulder.Pilot.Entity);
            foreach(var tap in taps)
                if(!primary.Concat(existing).Any(v=>v.Circles.Any(c=>DrawingAnnotationRules.SameOpening(c.Axis,tap.Axis))))
                    selected.Add(tap.Entity);
            PluginDiagnosticLog.Record("工程图同轴加工",view.View.GetName2()+" · "+shoulder.Owner.Name+
                " · 可见独立螺纹入口 "+taps.Length);
        }
        view.ShoulderRims.RemoveAll(s=>!selected.Contains(s.Rim.Entity));
    }

    // 生成与独立检查共用台肩证据。任何一个站位失配时，整组保留复核提醒。
    private void ProcessShoulders(ViewGeometry view,List<string> findings)
    {
        if(view.ShoulderRims.Count==0) return;
        foreach(var group in view.ShoulderRims.GroupBy(s=>s.Owner))
        {
            var owner=group.Key;
            if(HoleDefinitions.Get(owner) is not IWizardHoleFeatureData2 wizard ||
                DrawingAnnotationRules.HasSpecialHoleScope(owner.Name)) continue;
            var depth=wizard.CounterBoreDepth;
            var count=wizard.GetSketchPointCount();
            var items=group.ToArray();
            var rims=items.Select(s=>s.Rim).ToArray();
            var label=view.View.GetName2()+" · "+owner.Name;
            var confirmed=view.ConfirmedShoulders.Any(g=>ReferenceEquals(g[0].Entity,items[0].Pilot.Entity));
            PluginDiagnosticLog.Record("工程图沉孔台肩",label+" · 台肩 "+items.Length+" · 向导 "+count+
                " · 深度 "+Millimetres(depth)+" · 核实 "+confirmed);
            if(audit==null) AddMissingThreadLocations(view,items.Select(s=>s.Pilot).ToArray(),findings,"沉孔");
            if(!confirmed)
            {
                findings.Add(label+" · R02 未核实完整台肩站位与沉孔深度，保留原尺寸。");
                continue;
            }
            var anchors=items.SelectMany(s=>new[]{s.Rim,s.Pilot}).ToArray();
            var end=(swWzdHoleTypes_e)wizard.Type==swWzdHoleTypes_e.swCounterBoreBlind?
                "深 "+Millimetres(wizard.HoleDepth):"通";
            // H57 同一盲孔交给过轴剖视流程，避免向导合注先占用孔口。
            if(end.StartsWith("深",StringComparison.Ordinal) &&
                items.All(item=>VerifiedCounterbores(view).Any(h=>h.SteppedBlind &&
                    ReferenceEquals(h.Mouth.Entity,item.Rim.Entity)))) continue;
            if(end.StartsWith("深",StringComparison.Ordinal))
                findings.Add(label+" · H58 曲面入口缺少完整大径轮廓，请补过轴剖视并核对台肩深度 "+Millimetres(depth)+" 及总孔深 "+Millimetres(wizard.HoleDepth)+"。");
            var text=DrawingAnnotationRules.CounterboreCallout(count,items[0].Pilot.Diameter,rims[0].Diameter,depth,end,false,
                count>=3 && BoltPattern(view,rims,out _,out _));
            if(string.IsNullOrEmpty(text)) continue;
            var spec=new DrawingAnnotationRules.NativeHole(count,items[0].Pilot.Diameter,end,mouth:items[0].Rim.Diameter,
                recessDepth:depth,uniform:text.Contains("圆周均布"));
            if(audit!=null)
            {
                var native=view.OriginalDimensions.FirstOrDefault(d=>audit.Callout(d) && Qualified(view.View,d) &&
                    RefersToHole(d,anchors) && spec.CreationConflict(CheckedText(d)).Length==0);
                var associated=RecessDimensions(view).Any(d=>DrawingAnnotationRules.SameRecessCallout(d.Text,text) &&
                    anchors.Any(r=>d.Refs.Contains(r.Entity)));
                if(native!=null || associated)
                {
                    if(native!=null && spec.MissingDistribution(CheckedText(native)))
                        findings.Add(label+" · H47 请在已核实的沉孔组标注中补一次圆周均布说明。");
                    foreach(var item in items)
                    {
                        var wall=AdjacentFaces(item.Rim.Entity).FirstOrDefault(f=>
                            IsInternalCylinder(f,item.Rim.Axis,item.Rim.Diameter) && Equals(view.Owner(f),owner));
                        audit.RecordBore(view.View,wall,true);
                        audit.RecordBore(view.View,view.OpeningFor(item.Pilot).Wall,true);
                    }
                    continue;
                }
                findings.Add(label+" · H46/H48 请核对台肩圆关联、底孔、数量、均布说明及沉孔深度。");
                continue;
            }
            if(HasWrittenHoleQuantity(view,anchors) || HasQualifiedHoleDimension(view,anchors))
            {
                PluginDiagnosticLog.Record("工程图沉孔台肩",label+" · 已有孔标注或设计公差，保留原生关联。");
                continue;
            }
            var pair=items.OrderByDescending(s=>s.Rim.X).ThenByDescending(s=>s.Rim.Y).First();
            bool Shown(Anchor a)=>view.Circles.Any(c=>ReferenceEquals(c.Entity,a.Entity));
            if(Shown(pair.Rim) && PreferNativeHole(view,pair.Rim,view.Bounds.Right+Offset,pair.Rim.Y+Offset,spec) ||
               Shown(pair.Pilot) && PreferNativeHole(view,pair.Pilot,view.Bounds.Right+Offset,pair.Pilot.Y+Offset,spec))
                HidePlainCounterboreDiameters(view,anchors);
            else findings.Add(label+" · R02 沉孔台肩直径未能关联，请核对加工尺寸。");
        }
    }

    // H64 保存轴向位置及入口半径，不在重建后复用临时剖面边。
    private readonly Dictionary<double[],(double[] Cylinder,double Radius)> entranceChamfers=new();

    private Anchor ActualEntry(ViewGeometry g,Anchor rim,IFace2 wall,out double lip)
    {
        lip=0;
        var faces=AdjacentFaces(rim.Entity).Where(f=>!ReferenceEquals(f,wall)).ToArray();
        if(faces.Any(f=>IsPerpendicularPlane(f,rim.Axis) && f.Normal is double[] n &&
            DrawingAnnotationRules.FacesOpening(n,Frame(g.View).Matrix))) return rim;
        if(faces.Length!=1 || faces[0].GetSurface() is not ISurface surface || !surface.IsCone()) return default;
        var outer=CircleEdges(faces[0]).Where(e=>SameAxis(e.Circle,rim.Axis) &&
            e.Circle[6]>rim.Diameter/2+EntityTolerance).ToArray();
        if(outer.Length!=1 || !AdjacentFaces(outer[0].Edge).Any(f=>IsPerpendicularPlane(f,rim.Axis) &&
            f.Normal is double[] n && DrawingAnnotationRules.FacesOpening(n,Frame(g.View).Matrix))) return default;
        var axis=(double[])outer[0].Circle.Clone();
        lip=axis[6];
        axis[6]=rim.Diameter/2;
        return new Anchor(rim.Entity,rim.X,rim.Y,rim.Diameter,axis);
    }

    private Counterbore[] VerifiedCounterbores(ViewGeometry geometry)
    {
        if (geometry.Counterbores != null) return geometry.Counterbores;
        var result = new List<Counterbore>();
        foreach (var outer in geometry.Circles)
        {
            var internalRims = geometry.Circles.Where(inner => outer.Diameter > inner.Diameter + EntityTolerance &&
                SameCenter(outer, inner) && SameAxis(outer.Axis, inner.Axis)).ToArray();
            if (internalRims.Length == 0) continue;
            var walls = AdjacentFaces(outer.Entity).Where(face => IsInternalCylinder(face, outer.Axis, outer.Diameter));
            foreach (var wall in walls)
            {
                var rings = CircleEdges(wall).Where(ring => SameAxis(outer.Axis, ring.Circle) &&
                    EquivalentValue(outer.Diameter, ring.Circle[6] * 2)).ToArray();
                if(rings.Length==1 && ReferenceEquals(rings[0].Edge,outer.Entity))
                {
                    try { CaptureShoulder(geometry,outer,internalRims,wall); }
                    catch(COMException error) { RecordNativeAnnotation("沉孔台肩",geometry.View,error); }
                }
                if(rings.Length!=2) continue;
                var entrance=ActualEntry(geometry,outer,wall,out var lip);
                if(entrance.Entity==null) continue;
                var shoulderRim = rings.FirstOrDefault(ring => !EquivalentValue(AxisDistance(outer.Axis, ring.Circle), 0));
                if (shoulderRim.Edge == null) continue;
                var depth = AxisDistance(entrance.Axis, shoulderRim.Circle);
                var cylinder=AxisDistance(entrance.Axis,outer.Axis);

                foreach (var face in AdjacentFaces(shoulderRim.Edge).Where(candidate => IsPerpendicularPlane(candidate, outer.Axis)))
                {
                    var shoulder = CircleEdges(face).Where(ring => SameAxis(outer.Axis, ring.Circle) &&
                        AxisDistance(shoulderRim.Circle, ring.Circle) <= EntityTolerance &&
                        ring.Circle[6] * 2 < outer.Diameter - EntityTolerance).ToArray();
                    foreach (var inner in internalRims)
                    {
                        if (!DrawingAnnotationRules.HasCounterboreDimensions(outer.Diameter, inner.Diameter, depth)) continue;
                        var pilot = shoulder.Where(ring=>EquivalentValue(inner.Diameter,ring.Circle[6]*2))
                            .SelectMany(ring=>AdjacentFaces(ring.Edge)
                                .Where(candidate=>IsInternalCylinder(candidate,inner.Axis,inner.Diameter))
                                .Select(candidate=>(ring.Edge,Wall:candidate))).FirstOrDefault();
                        if (pilot.Wall!=null && !result.Any(hole=>SameCenter(outer,hole.Mouth) &&
                            EquivalentValue(outer.Diameter,hole.Mouth.Diameter)))
                        {
                            var end=ReadPilotEnd(entrance,inner,face,pilot.Edge,pilot.Wall,out var bottom);
                            if(lip>0)
                            {
                                if(!(end.TrimStart().StartsWith("深",StringComparison.Ordinal) || DrawingAnnotationRules.InlineThrough(end)) ||
                                    !EquivalentValue(depth,cylinder+AxisDistance(outer.Axis,shoulderRim.Circle))) continue;
                                entranceChamfers[entrance.Axis]=(outer.Axis,lip);
                            }
                            PluginDiagnosticLog.Record("H64 台肩",geometry.View.GetName2()+" · 大径 "+Millimetres(outer.Diameter)+
                                " · 端面至台肩 "+Millimetres(depth)+" · 底孔 "+Millimetres(inner.Diameter)+end);
                            result.Add(new Counterbore(entrance,inner,shoulderRim.Circle,depth,end,wall,pilot.Wall,bottom));
                        }
                    }
                }
            }
        }
        foreach(var pilot in geometry.Circles)
        {
            if(result.Any(h=>ReferenceEquals(h.Mouth.Entity,pilot.Entity) || ReferenceEquals(h.Bore.Entity,pilot.Entity))) continue;
            try { CapturePilotShoulder(geometry,pilot); }
            catch(COMException ex) { RecordNativeAnnotation("底孔反查台肩",geometry.View,ex); }
        }
        foreach(var group in geometry.ShoulderRims.GroupBy(s=>s.Owner))
        {
            if(HoleDefinitions.Get(group.Key) is not IWizardHoleFeatureData2 wizard) continue;
            var count=wizard.GetSketchPointCount();
            if(count==group.Count() && DrawingAnnotationRules.ShoulderStations(count,wizard.CounterBoreDepth,
                WizardModelStations(wizard),group.Select(s=>(s.Rim.Axis,s.Normal)).ToArray()))
                geometry.ConfirmedShoulders.Add(group.Select(s=>s.Pilot).ToArray());
        }
        // H75 从最细的已核实盲孔逐层向入口合并。相邻级必须共享同一个实体孔壁和台肩孔口。
        foreach(var outer in result.Where(h=>h.PilotEnd.Length==0).OrderBy(h=>h.Mouth.Diameter).ToArray())
        {
            var nested=result.Where(h=>h.SteppedBlind && h.PilotBottom!=null &&
                ReferenceEquals(outer.PilotWall,h.MouthWall) && ReferenceEquals(outer.Bore.Entity,h.Mouth.Entity) &&
                SameAxis(outer.Mouth.Axis,h.Mouth.Axis) && EquivalentValue(h.Mouth.Diameter,outer.Bore.Diameter) &&
                EquivalentValue(AxisDistance(outer.Floor,h.Mouth.Axis),0) &&
                EquivalentValue(AxisDistance(outer.Mouth.Axis,h.Floor),outer.Depth+h.Depth)).ToArray();
            if(nested.Length!=1) continue;
            var next=nested[0];
            var deeper=new[]{next.PilotBottom}.Concat(next.Deeper).ToArray();
            var end=" 深 "+Millimetres(AxisDistance(outer.Mouth.Axis,next.LastBottom))+" mm";
            result[result.IndexOf(outer)]=new Counterbore(outer.Mouth,outer.Bore,outer.Floor,outer.Depth,
                end,outer.MouthWall,outer.PilotWall,next.Floor,deeper);
            result.Remove(next);
        }
        geometry.Counterbores = result.ToArray();
        return geometry.Counterbores;
    }

    private static string ReadPilotEnd(Anchor mouth, Anchor bore, IFace2 floor, IEdge shoulder,IFace2 wall) =>
        ReadPilotEnd(mouth,bore,floor,shoulder,wall,out _);

    private static string ReadPilotEnd(Anchor mouth, Anchor bore, IFace2 floor, IEdge shoulder,IFace2 wall,out double[] bottom)
    {
        bottom=null;
        if (wall == null || floor.Normal is not double[] normal) return "";
        var rings = CircleEdges(wall).ToArray();
        if (rings.Length != 2) return "";
        var far = rings.FirstOrDefault(ring => !ReferenceEquals(ring.Edge, shoulder) &&
            SameAxis(bore.Axis, ring.Circle) && EquivalentValue(bore.Diameter, ring.Circle[6] * 2));
        if (far.Edge == null) return "";
        var end = AdjacentFaces(far.Edge).FirstOrDefault(face => !ReferenceEquals(face, wall));
        if (end == null) return "";
        var distance = AxisDistance(mouth.Axis, far.Circle);
        var step=rings.FirstOrDefault(r=>ReferenceEquals(r.Edge,shoulder));
        if(step.Edge==null) return "";
        var termination = ReadEnd(end,bore.Axis,normal);
        if (termination == DrawingAnnotationRules.HoleEnd.Through) return " 通";
        var shelf=AxisDistance(mouth.Axis,step.Circle);
        if(termination == DrawingAnnotationRules.HoleEnd.Unknown ||
            !DrawingAnnotationRules.BlindStations(0,0,shelf,distance) ||
            !DrawingAnnotationRules.BlindShoulder(step.Circle,normal,far.Circle,shelf,distance)) return "";
        bottom=far.Circle;
        return " 深 " + Millimetres(distance) + " mm";
    }

    private static string RecessText(Counterbore h,int count,bool reverse,bool uniform) =>
        DrawingAnnotationRules.CounterboreCallout(count,h.Bore.Diameter,h.Mouth.Diameter,h.Depth,h.PilotEnd,reverse,uniform);

    private static bool MatchesRecessNote(string text,Counterbore h) =>
        DrawingAnnotationRules.RecessSymbol(text) && new[]{false,true}.Any(reverse=>
            System.Text.RegularExpressions.Regex.IsMatch(DrawingAnnotationRules.NoteText(text),
                @"(?:^|\d+-)"+System.Text.RegularExpressions.Regex.Escape(DrawingAnnotationRules.NoteText(RecessText(h,1,reverse,false)))+@"(?![\d.])"));

    private static string BlindStepFinding(Counterbore h) =>
        h.Deeper.Length>0 ? "H75 请核对过轴剖视中 "+(h.Deeper.Length+2)+" 级孔径及从同一入口端面到各台肩和有效孔底的深度。" :
        "H57～H59 请核对过轴剖视、各级公差和孔口至台肩及孔底的深度。大径 ⌀"+
        Millimetres(h.Mouth.Diameter)+" 深 "+Millimetres(h.Depth)+"，小径 ⌀"+
        Millimetres(h.Bore.Diameter)+DrawingAnnotationRules.NativeNote(h.PilotEnd)+"。";

    private static string PilotText(Counterbore hole) => "底孔 ⌀" + Millimetres(hole.Bore.Diameter) +
        (hole.PilotEnd.Length == 0 ? " mm（通盲待核对）" : hole.PilotEnd);

    private bool SameSectionSpec(Counterbore a,Counterbore b,ViewGeometry view) =>
        a.PilotEnd==b.PilotEnd && a.Deeper.Length==b.Deeper.Length &&
        (a.Deeper.Length==0 || EquivalentValue(AxisDistance(a.Mouth.Axis,a.PilotBottom),AxisDistance(b.Mouth.Axis,b.PilotBottom)) &&
            a.Deeper.Zip(b.Deeper,(x,y)=>EquivalentValue(x[6]*2,y[6]*2) &&
                EquivalentValue(AxisDistance(a.Mouth.Axis,x),AxisDistance(b.Mouth.Axis,y))).All(ok=>ok)) &&
        EquivalentValue(a.Mouth.Diameter,b.Mouth.Diameter) &&
        EquivalentValue(a.Bore.Diameter,b.Bore.Diameter) && EquivalentValue(a.Depth,b.Depth) &&
        SameOpeningDirection(a,b) && HoleOpeningFace(a.Mouth) is IFace2 face && HoleOpeningFace(b.Mouth) is IFace2 other &&
        (ReferenceEquals(face,other) || DrawingAnnotationRules.SameSectionPlane(a.Mouth.Axis,b.Mouth.Axis,
            a.Mouth.X-b.Mouth.X,a.Mouth.Y-b.Mouth.Y,view.Scale)) && SameRecessControl(view,a,b);

    private static IEnumerable<Counterbore> ReverseProfiles(ViewGeometry geometry) =>
        geometry.Profiles.Values.Where(p=>p?.Reverse!=null).Select(p=>p.Reverse.Value)
            .GroupBy(h=>h.Mouth.Entity).Select(g=>g.First());

    // 同面同规格且剖视大、小径均带正确组数时，复用该组已验证的剖切。不同台肩或不同面逐孔验证。
    private bool VerifiedLocalShoulder(ViewGeometry parent,Counterbore hole)
    {
        if(hole.PilotBottom==null || parent.View.ReferencedDocument is not IModelDoc2 model) return false;
        foreach(var local in audit.Views)
        {
            if(local==parent.View || local.GetBreakOutSectionCount()!=1 ||
                local.ReferencedConfiguration!=parent.View.ReferencedConfiguration ||
                !ReferenceEquals(local.ReferencedDocument,model)) continue;
            if(!HasSectionSizes(local,audit.Dimensions(local),hole.Mouth.Axis,hole.Floor,hole.Bore.Diameter,
                hole.Depth,false,out var count,hole.PilotEnd,hole.PilotBottom,hole.Deeper,
                ThreadedPilot(parent,hole,local,out _)!=null) || count!=1) continue;
            RecordVerifiedBore(parent,hole,model.GetPathName(),parent.View.ReferencedConfiguration);
            return true;
        }
        return false;
    }

    private bool GroupSection(ViewGeometry geometry,Counterbore[] holes,Counterbore hole,IView[] sections)
    {
        if (sections.Length==0) return false;
        var group=holes.Where(h=>SameSectionSpec(h,hole,geometry)).ToArray();
        foreach (var view in sections)
        {
            if (!audit.TrySection(view,out var cut)) continue;
            if (SectionExpressesCounterbore(geometry,cut,view,hole,out var directCount) &&
                (directCount<=1 || directCount==group.Length)) return true;
            if (group.Length<2) continue;
            if (group.Any(other=>SectionExpressesCounterbore(geometry,cut,view,other,out var quantity) &&
                quantity==group.Length)) return true;
        }
        return false;
    }

    private void CheckExistingCounterbores(ViewGeometry geometry, IView[] views, string sheet, List<string> findings)
    {
        var holes = VerifiedCounterbores(geometry);
        ProcessShoulders(geometry,findings);
        if (holes.Length == 0) return;
        var notes = audit.Notes(geometry.View).Where(n=>n.GetAnnotation() is IAnnotation a &&
                !audit.Dangling(a) && a.Visible!=(int)swAnnotationVisibilityState_e.swAnnotationHidden)
            .Select(n=>(Text:DrawingAnnotationRules.NoteText(n.GetText()),
                Refs:((IAnnotation)n.GetAnnotation()).GetAttachedEntities3() as object[] ?? Array.Empty<object>()))
            .Concat(RecessDimensions(geometry)).ToArray();
        RecordRecessMouths(geometry);
        var grouped=new HashSet<object>(verifiedRecessMouths.Where(e=>ReferenceEquals(e.View,geometry.View))
            .Select(e=>e.Hole.Mouth.Entity));
        foreach(var note in notes.Where(n=>DrawingAnnotationRules.RecessSymbol(n.Text)))
        {
            var seed=holes.FirstOrDefault(h=>note.Refs.Contains(h.Mouth.Entity));
            if(seed.Mouth.Entity==null || seed.PilotEnd.Length==0 || SharedPilotWall(seed)!=null) continue;
            var group=holes.Where(h=>SameSectionSpec(seed,h,geometry)).ToArray();
            if(group.Length<2 || !new[]{false,true}.Any(uniform=>note.Text==
                DrawingAnnotationRules.NoteText(RecessText(seed,group.Length,false,uniform)))) continue;
            var mouths=group.Select(h=>h.Mouth).ToArray();
            foreach(var d in geometry.OriginalDimensions.Where(d=>audit.Callout(d) && RefersToHole(d,mouths)))
                CheckGroupLeaders(geometry,mouths,d,sheet+" · "+geometry.View.GetName2(),findings);
            foreach(var item in group) grouped.Add(item.Mouth.Entity);
        }
        foreach (var hole in holes.Where(h=>h.SteppedBlind || !grouped.Contains(h.Mouth.Entity) || SharedPilotWall(h)!=null))
        {
            var rims = new[] { hole.Mouth, hole.Bore };
            var boreId=sheet+" · "+geometry.View.GetName2()+" · DC03 孔 "+(Array.IndexOf(holes,hole)+1)+
                " Ø"+Millimetres(hole.Mouth.Diameter)+" 深 "+Millimetres(hole.Depth)+
                " / Ø"+Millimetres(hole.Bore.Diameter)+" "+hole.PilotEnd;
            if(!hole.SteppedBlind && geometry.InCheckedTable(hole.Bore) && SharedPilotWall(hole)==null &&
                geometry.View.ReferencedDocument is IModelDoc2 tableModel)
            {
                RecordVerifiedBore(geometry,hole,tableModel.GetPathName(),geometry.View.ReferencedConfiguration);
                audit.Coverage.Set(boreId+" 关联孔表规格",true);
                continue;
            }
            if(hole.SteppedBlind)
            {
                var matched=GroupSection(geometry,holes,hole,views) || VerifiedLocalShoulder(geometry,hole);
                if(matched && geometry.View.ReferencedDocument is IModelDoc2 model)
                    RecordVerifiedBore(geometry,hole,model.GetPathName(),geometry.View.ReferencedConfiguration);
                audit.Coverage.Set(boreId+" 两级盲孔剖面",matched?true:views.Length==0?false:null);
                if(!matched)
                    findings.Add(sheet+" · "+geometry.View.GetName2()+" · "+BlindStepFinding(hole));
                continue;
            }
            var located=notes.Where(n=>rims.Any(r=>n.Refs.Contains(r.Entity))).Select(n=>n.Text).ToArray();
            if(SharedPilotWall(hole,out var back)!=null)
            {
                if(located.Contains(DrawingAnnotationRules.NoteText(PairedText(hole,back))) ||
                    located.Any(t=>DrawingAnnotationRules.ReverseEntryText(t) && DrawingAnnotationRules.RecessSymbol(t)))
                    findings.Add(sheet+" · "+geometry.View.GetName2()+" · H61 双向沉孔不得用正反叠列合注，请改为过轴剖视。");
                var matched=views.Any(v=>audit.TrySection(v,out var cut) && SectionExpressesCounterbore(geometry,cut,v,hole));
                if(matched && geometry.View.ReferencedDocument is IModelDoc2 model)
                {
                    RecordVerifiedBore(geometry,hole,model.GetPathName(),geometry.View.ReferencedConfiguration);
                    RecordVerifiedBore(geometry,back,model.GetPathName(),geometry.View.ReferencedConfiguration);
                }
                audit.Coverage.Set(boreId+" 双向沉孔剖面",matched?true:views.Length==0?false:null);
                if(!matched)
                    findings.Add(sheet+" · "+geometry.View.GetName2()+" · H62/H63 未核实同一剖面的两端沉孔直径、各自深度及唯一通孔直径。");
                continue;
            }
            var direct=geometry.OriginalDimensions.Any(dim=>audit.Callout(dim) && RefersToHole(dim,rims) &&
                Qualified(geometry.View,dim) && MatchesRecessNote(DrawingAnnotationRules.NoteText(CheckedText(dim)),hole));
            var sectioned=!direct && GroupSection(geometry,holes,hole,views);
            audit.Coverage.Set(boreId,direct || sectioned?true:null);
            if(direct || sectioned)
            {
                if(geometry.View.ReferencedDocument is IModelDoc2 source)
                    RecordVerifiedBore(geometry,hole,source.GetPathName(),geometry.View.ReferencedConfiguration);
                continue;
            }
            if (hole.PilotEnd.Length>0 && located.Any(text=>MatchesRecessNote(text,hole))) continue;
            var pilot = located.Any(text => text.Contains(PilotText(hole)) && hole.PilotEnd.Length > 0);
            if (pilot && located.Any(text => text.Contains("沉孔 ⌀" + Millimetres(hole.Mouth.Diameter) + " 深 " + Millimetres(hole.Depth)))) continue;
            findings.Add(sheet + " · " + geometry.View.GetName2() + " · R02 请按同组孔核对底孔 ⌀" + Millimetres(hole.Bore.Diameter) +
                "、沉孔 ⌀" + Millimetres(hole.Mouth.Diameter) + " 和深度 " + Millimetres(hole.Depth) + " mm 的孔口或剖视关联标注。");
        }
    }

    // 只读后台视图可能没有可见组件。从底孔注解指向的真实内圈沿肩部反查大径壁，
    // 复用生成时的同轴、孔底和剖切线校验，不能用其它视图上的同数值尺寸匹配。
    private bool PilotSectionVerified(IView view, IFeature owner, object[] references, string text)
    {
        if (math == null || view.ModelToViewTransform is not MathTransform transform)
            return false;
        foreach (var edge in references.OfType<IEdge>())
        {
            if (edge.GetCurve() is not ICurve bore || !bore.IsCircle() || bore.CircleParams is not double[] axis ||
                axis.Length < 7 || !DrawingAnnotationRules.MentionsDiameter(text,axis[6]*2)) continue;
            var point = Project(axis,null,transform);
            if (point == null) continue;
            var geometry = new ViewGeometry(view,viewBorder,Array.Empty<IDisplayDimension>());
            geometry.Circles.Add(new Anchor(edge,point[0],point[1],axis[6]*2,axis));
            foreach (var floor in AdjacentFaces(edge).Where(f => IsPerpendicularPlane(f,axis) && f.GetLoopCount()==2))
            foreach (var larger in CircleEdges(floor).Where(r => r.Circle[6] > axis[6]+EntityTolerance && SameAxis(axis,r.Circle)))
            foreach (var wall in AdjacentFaces(larger.Edge).Where(f => IsInternalCylinder(f,axis,larger.Circle[6]*2) &&
                ReferenceEquals(HoleSource(f),owner)))
            foreach (var rim in CircleEdges(wall).Where(r => !ReferenceEquals(r.Edge,larger.Edge)))
                geometry.Circles.Add(new Anchor(rim.Edge,point[0],point[1],rim.Circle[6]*2,rim.Circle));
            foreach (var hole in VerifiedCounterbores(geometry))
            {
                if (hole.PilotEnd.Length == 0 || !DrawingAnnotationRules.NoteText(text).Contains(PilotText(hole))) continue;
                foreach (var section in sectionArrows)
                    if (ReferenceEquals(section.Parent,view) &&
                        SectionExpressesCounterbore(geometry,section.Section,section.View,hole)) return true;
            }
        }
        return false;
    }

    private bool CutPasses(IView parent, IDrSection cut, double[] axis)
    {
        if (cut.GetView() is not IView source || parent.ReferencedDocument is not IModelDoc2 model ||
            !ReferenceEquals(source.ReferencedDocument,model) || source.ReferencedConfiguration!=parent.ReferencedConfiguration ||
            source.GetSketch() is not ISketch sketch || sketch.ModelToSketchTransform is not MathTransform plane ||
            source.ModelToViewTransform is not MathTransform transform || transform.ArrayData is not double[] matrix ||
            !DrawingAnnotationRules.TrueShape(axis[3]*matrix[2]+axis[4]*matrix[5]+axis[5]*matrix[8])) return false;
        var point=Project(axis,null,transform);
        return point!=null && DrawingAnnotationRules.CutThrough(cut.GetLineInfo() as double[],
            Project(new[] { point[0],point[1],0d },null,plane));
    }

    private bool SectionExpressesCounterbore(ViewGeometry parent,IDrSection cut,IView section,Counterbore hole) =>
        SectionExpressesCounterbore(parent,cut,section,hole,out _);

    private readonly Dictionary<(IView Parent,IView Section,object Mouth,object Pilot),(bool Verified,int Count)>
        checkedSectionBores=new();

    private bool SectionExpressesCounterbore(ViewGeometry parent,IDrSection cut,IView section,Counterbore hole,out int quantity)
    {
        if(audit==null) return ReadSectionBore(parent,cut,section,hole,out quantity);
        var key=(parent.View,section,hole.Mouth.Entity,hole.Bore.Entity);
        if(!checkedSectionBores.TryGetValue(key,out var result))
            checkedSectionBores[key]=result=(ReadSectionBore(parent,cut,section,hole,out var count),count);
        quantity=result.Count;
        return result.Verified;
    }

    private bool ReadSectionBore(ViewGeometry parent,IDrSection cut,IView section,Counterbore hole,out int quantity)
    {
        quantity=0;
        if(!DrawingDerivedViews.SameSource(parent.View,section) ||
            audit!=null && (!audit.ViewOnPaper(section) || audit.UnverifiedDerived.Contains(section)) ||
            !CutPasses(parent.View,cut,hole.Mouth.Axis)) return false;
        var dims=audit?.Dimensions(section) ?? Dimensions(section).ToArray();
        if(SharedPilotWall(hole,out var back)==null)
            return HasSectionSizes(section,dims,hole.Mouth.Axis,hole.Floor,hole.Bore.Diameter,hole.Depth,false,out quantity,hole.PilotEnd,hole.PilotBottom,hole.Deeper,
                ThreadedPilot(parent,hole,section,out _)!=null);
        var frontOK=HasSectionSizes(section,dims,hole.Mouth.Axis,hole.Floor,hole.Bore.Diameter,hole.Depth,true,out quantity,hole.PilotEnd,hole.PilotBottom,hole.Deeper);
        var backOK=HasSectionSizes(section,dims,back.Mouth.Axis,back.Floor,back.Bore.Diameter,back.Depth,true,out _,back.PilotEnd);
        // 正反向核对共享的小径必须在本孔两台肩之间，不能借用同径邻孔。
        var common=dims.Count(d=>{
            var a=audit?.Annotation(d)??d.GetAnnotation() as IAnnotation;
            if(a==null || a.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden ||
                (audit?.Dangling(a)??a.IsDangling()) || !EquivalentValue(audit?.ProjectionSpan(d)??ReadValue(d),hole.Bore.Diameter) ||
                !DrawingAnnotationRules.DiameterPrefix(audit?.Prefix(d)??d.GetText(TextPrefix)??"")) return false;
            var refs=audit?.Attached(a)??a.GetAttachedEntities3() as object[]??Array.Empty<object>();
            return refs.Length==2 && refs.All(e=>e is IVertex v && v.GetPoint() is double[] point &&
                (MatchesRimPoint(point,hole.Floor,hole.Bore.Diameter/2) || MatchesRimPoint(point,back.Floor,hole.Bore.Diameter/2)));
        });
        return DrawingAnnotationRules.CompletePairedSection(frontOK,backOK,common==1);
    }

    // H61 仅作为背面加工的剖切计划，是否已经表达由同一剖视中的五项关联尺寸决定。
    private readonly List<Counterbore> pairedRecesses=new();
    private void PrepareDoubleRecess(ViewGeometry front)
    {
        foreach(var h in VerifiedCounterbores(front))
            if(SharedPilotWall(h,out var back)!=null)
            {
                pairedRecesses.Add(h);
                pairedRecesses.Add(back);
            }
    }

    private bool CoveredBack(ViewGeometry front,Opening opening)
    {
        if(opening.Slot) return false;
        if(audit==null) return pairedRecesses.Any(h=>DrawingAnnotationRules.SameOpening(h.Mouth.Axis,opening.Circle));
        return false;
    }

    private static string PairedText(Counterbore h,Counterbore back) =>
        DrawingAnnotationRules.DoubleRecess(h.Bore.Diameter,h.Mouth.Diameter,h.Depth,back.Mouth.Diameter,back.Depth);

    private static IFace2 SharedPilotWall(Counterbore hole) => SharedPilotWall(hole,out _);

    private static IFace2 SharedPilotWall(Counterbore hole,out Counterbore back)
    {
        back=default;
        var wall=AdjacentFaces(hole.Bore.Entity).FirstOrDefault(f=>IsInternalCylinder(f,hole.Bore.Axis,hole.Bore.Diameter));
        if (wall==null) return null;
        var ends=CircleEdges(wall).Where(r=>SameAxis(hole.Mouth.Axis,r.Circle)).ToArray();
        if (ends.Length!=2 || !ends.Any(r=>AxisDistance(r.Circle,hole.Floor)<=DrawingAnnotationRules.StationTolerance))
            return null;
        var far=ends.First(r=>AxisDistance(r.Circle,hole.Floor)==ends.Max(e=>AxisDistance(e.Circle,hole.Floor)));
        foreach (var face in AdjacentFaces(far.Edge).Where(f=>IsPerpendicularPlane(f,hole.Mouth.Axis) && f.GetLoopCount()==2))
        foreach (var shoulder in CircleEdges(face).Where(r=>SameAxis(r.Circle,hole.Mouth.Axis) &&
            r.Circle[6]*2>hole.Bore.Diameter+EntityTolerance))
        foreach (var outer in AdjacentFaces(shoulder.Edge).Where(f=>IsInternalCylinder(f,shoulder.Circle,shoulder.Circle[6]*2)))
        foreach (var mouth in CircleEdges(outer).Where(r=>!ReferenceEquals(r.Edge,shoulder.Edge)))
        {
            if(!SameAxis(mouth.Circle,shoulder.Circle) || !EquivalentValue(mouth.Circle[6]*2,shoulder.Circle[6]*2) ||
                !AdjacentFaces(mouth.Edge).Any(f=>IsPerpendicularPlane(f,mouth.Circle))) continue;
            var opposite=new Counterbore(new Anchor(mouth.Edge,0,0,mouth.Circle[6]*2,mouth.Circle),
                hole.Bore,shoulder.Circle,AxisDistance(mouth.Circle,shoulder.Circle)," 通",outer,wall);
            if (DrawingAnnotationRules.SharedPilot(true,!SameOpeningDirection(hole,opposite),hole.Bore.Diameter,
                far.Circle[6]*2,AxisDistance(mouth.Circle,hole.Mouth.Axis),hole.Depth,opposite.Depth,
                AxisDistance(shoulder.Circle,hole.Floor))) { back=opposite; return wall; }
        }
        return null;
    }

    private static string CounterboreOwner(ViewGeometry geometry,Counterbore hole)
    {
        string WizardName(IFace2 wall)
        {
            var owner=geometry.Owner(wall);
            return geometry.WizardKind(owner)?.StartsWith("swCounterBore",StringComparison.Ordinal)==true
                ? owner.Name : null;
        }
        return DrawingAnnotationRules.RecessOwner(WizardName(hole.MouthWall),WizardName(hole.PilotWall));
    }

    private void RecordVerifiedBore(ViewGeometry geometry,Counterbore item,string path,string config)
    {
        var feature=CounterboreOwner(geometry,item);
        if(feature!=null) audit.SectionMachining.Add((path,config,feature));
        if(item.MouthWall!=null && item.PilotWall!=null)
        {
            // 原生合注和可靠剖面都逐壁登记。特征名只供加工汇总，不替代同面孔组、另一端或其他配置。
            audit.RecordBore(geometry.View,item.MouthWall,true);
            audit.RecordBore(geometry.View,item.PilotWall,true);
            audit.SectionBoreWalls.Add((path,config,item.MouthWall,item.PilotWall));
        }
    }

    // 以剖视尺寸自身的实体引用作为证据，无需在母视图再补一根重复的底孔引线。
    private void AuditRecessSection(ViewGeometry geometry,IView[] views,List<string> findings,bool existing)
    {
        if (geometry.View.ReferencedDocument is not IModelDoc2 model) return;
        // 传入的子视图来自本次只读核对的 SectionParents，已核实母图、文档和配置。
        // 箭头初始化后沿用同一剖切关系，只重读剖切线及孔的实际尺寸。
        if (geometry.Circles.Count==0) geometry=ProjectedEvidence(geometry);
        var candidates=VerifiedCounterbores(geometry).Concat(ReverseProfiles(geometry)).ToArray();
        PluginDiagnosticLog.Record("工程图剖切孔口",geometry.View.GetName2()+" · 孔口 "+geometry.Circles.Count+" · 沉孔 "+candidates.Length);
        foreach (var cut in views)
        {
            if (!audit.TrySection(cut,out var section)) continue;
            foreach(var hole in candidates)
            {
                if (!SectionExpressesCounterbore(geometry,section,cut,hole,out var quantity)) continue;
                if (existing) CheckCutAxis(cut,hole.Mouth.Axis,findings);
                var verifiedGroup=quantity>1 && hole.PilotEnd.Length>0
                    ? candidates.Where(other=>SameSectionSpec(hole,other,geometry)).ToArray()
                    : Array.Empty<Counterbore>();
                if(verifiedGroup.Length!=quantity || quantity<2 || !verifiedGroup.Contains(hole))
                    verifiedGroup=new[]{hole};
                foreach(var item in verifiedGroup)
                    RecordVerifiedBore(geometry,item,model.GetPathName(),geometry.View.ReferencedConfiguration);
                PluginDiagnosticLog.Record("工程图沉孔复查",cut.GetName2()+" · 剖面组数 "+quantity+" · 实体关联孔 "+verifiedGroup.Length+
                    " · 大径 "+Millimetres(hole.Mouth.Diameter)+" · 小径 "+Millimetres(hole.Bore.Diameter)+" · 深 "+Millimetres(hole.Depth));
            }
        }
    }

    private bool CounterboreCircle(ViewGeometry geometry, Anchor circle) =>
        VerifiedCounterbores(geometry).Any(hole => SameCenter(hole.Mouth, circle) &&
            (EquivalentValue(hole.Mouth.Diameter, circle.Diameter) || EquivalentValue(hole.Bore.Diameter, circle.Diameter)));

    private void AddCounterbores(ViewGeometry[] views, List<string> findings)
    {
        var handled = new List<Counterbore>();
        var sections=SheetModelViews((IDrawingDoc)document).Where(v=>v.GetSection()!=null).ToList();
        var pairedWalls=new HashSet<IFace2>();
        foreach (var geometry in SectionMothers(views,g=>g.View))
        {
            var holes = VerifiedCounterbores(geometry).Where(c=>!FaceTableCovers(geometry,c.Mouth)).Concat(geometry.ReverseCuts)
                .GroupBy(h=>h.Mouth.Entity).Select(g=>g.First()).Where(hole => !handled.Any(previous => SameCounterbore(hole, previous)))
                .OrderByDescending(hole => hole.Mouth.X).ThenByDescending(hole => hole.Mouth.Y).ToArray();
            try { ProcessShoulders(geometry,findings); }
            catch(COMException error)
            {
                RecordNativeAnnotation("沉孔台肩关联",geometry.View,error);
                findings.Add(geometry.View.GetName2()+" · R02 沉孔台肩读取不完整，请核对孔向导及实际孔边。");
            }
            if (holes.Length==0) continue;
            AddMissingThreadLocations(geometry,holes.Select(h=>h.Bore).ToArray(),findings,"沉孔");
            var axis=FindMainCircle(geometry);
            var shaft=axis.HasValue && ExteriorCylinderRim(axis.Value);
            var mouths=holes.Select(h=>(h.Mouth.X,h.Mouth.Y,h.Mouth.Diameter,h.Bore.Diameter,h.Depth))
                .Concat(geometry.Circles.Where(c=>!CounterboreCircle(geometry,c) && geometry.OpeningFor(c).Wall!=null)
                    .Select(c=>(c.X,c.Y,c.Diameter,0d,0d))).ToArray();
            var ranges=holes.ToDictionary(h=>h.Mouth.Entity,h=>
                DrawingAnnotationRules.CommonCut(h.Mouth.X,h.Mouth.Y,geometry.Scale,mouths));
            // P05 仅当两种独立加工都缺少可靠的合注时试共剖，同规格、已处理和普通孔不扩大剖切范围。
            var pilotWalls=holes.ToDictionary(h=>h.Mouth.Entity,SharedPilotWall);
            var used = new HashSet<object>();
            var row = 0;
            foreach (var hole in holes.OrderByDescending(h=>ranges[h.Mouth.Entity].Types)
                .ThenByDescending(h=>ranges[h.Mouth.Entity].Count)
                .ThenBy(h=>ranges[h.Mouth.Entity].Vertical))
            {
                if (!used.Add(hole.Mouth.Entity)) continue;
                bool Reverse(Counterbore item) => geometry.ReverseCuts.Any(c=>ReferenceEquals(c.Mouth.Entity,item.Mouth.Entity));
                var reverse = Reverse(hole);
                var compoundEntry=entranceChamfers.ContainsKey(hole.Mouth.Axis);
                if (pilotWalls[hole.Mouth.Entity]==null && !hole.SteppedBlind && !compoundEntry && (!reverse && HasWrittenHoleQuantity(geometry, new[] { hole.Mouth, hole.Bore }) ||
                    geometry.OriginalDimensions.Any(d => d.IsHoleCallout() && RefersToHole(d, new[] { hole.Mouth, hole.Bore }))))
                {
                    handled.Add(hole);
                    continue;
                }
                if (hole.PilotEnd.Length == 0) findings.Add(geometry.View.GetName2() + " · R02 底孔终止面未核实，请复核通盲或深度。");
                var pilotWall=pilotWalls[hole.Mouth.Entity];
                var canGroup = pilotWall==null && hole.PilotEnd.Length > 0 && !HasQualifiedHoleDimension(geometry, hole.Mouth, hole.Bore);
                var group = holes.Where(other => canGroup && !ReferenceEquals(other.Mouth.Entity, hole.Mouth.Entity) &&
                    !used.Contains(other.Mouth.Entity) && reverse==Reverse(other) &&
                    (reverse || !HasWrittenHoleQuantity(geometry, new[] { other.Mouth, other.Bore })) &&
                    !geometry.OriginalDimensions.Any(d=>d.IsHoleCallout() && RefersToHole(d,new[]{other.Mouth,other.Bore})) &&
                    SameSectionSpec(hole,other,geometry) && !HasQualifiedHoleDimension(geometry, other.Mouth, other.Bore)).ToArray();
                group = new[] { hole }.Concat(group).ToArray();
                if(!reverse && hole.PilotEnd.Length>0)
                    CollectMarkGroup(geometry,group.Select(h=>h.Mouth).ToArray(),HoleOpeningFace(hole.Mouth),
                        hole.PilotEnd+" "+Millimetres(hole.Depth),hole.Bore.Diameter);

                if (!reverse) AddPatternNote(geometry, group.Select(item => item.Mouth).ToArray(), findings);
                void GroupAxes(ViewGeometry shape,IDrSection cut)
                {
                    foreach (var other in group.Skip(1))
                    {
                        if (!CutPasses(geometry.View,cut,other.Mouth.Axis) ||
                            !AxialProjection(shape.View,other.Mouth.Axis,out var along,out var at)) continue;
                        var extent=shape.Bounds;
                        if (along ? at<extent.Bottom || at>extent.Top : at<extent.Left || at>extent.Right) continue;
                        if (!HasFullAxis(shape.View,along,at) && !InsertFullViewCenterline(shape,along,at))
                            findings.Add(shape.View.GetName2()+" · 请复核同组孔的贯穿中心线。");
                    }
                }
                if(pilotWall!=null && pairedWalls.Contains(pilotWall)) continue;
                bool AddSection(ViewGeometry shape,out bool seen)
                {
                    if(pilotWall==null) return AddCounterboreSectionDimensions(geometry,shape,hole,group.Length,false,out seen);
                    seen=false;
                    if(SharedPilotWall(hole,out var back)==null) return false;
                    var previous=sectionHoles.Count;
                    var pending=new List<IDisplayDimension>();
                    bool complete=false;
                    try
                    {
                        complete=AddCounterboreSectionDimensions(geometry,shape,hole,1,false,out _,pending) &&
                            AddCounterboreSectionDimensions(geometry,shape,back,1,true,out _,pending);
                        return complete;
                    }
                    finally
                    {
                        if(!complete)
                        {
                            if(pending.Count!=0) PluginDiagnosticLog.Record("双面沉孔局部保留",shape.View.GetName2()+
                                " · 保留 "+pending.Count+" 个已核尺寸，未完成双面关联。");
                            sectionHoles.RemoveRange(previous,sectionHoles.Count-previous);
                        }
                    }
                }
                var sectioned=false;
                var expressed=false;
                foreach (var cut in sections)
                {
                    if (cut.GetSection() is not IDrSection section || !CutPasses(geometry.View,section,hole.Mouth.Axis)) continue;
                    if (SectionExpressesCounterbore(geometry,section,cut,hole)) { sectioned=true; break; }
                    // 保留已有图上的尺寸。仅在本次创建的剖面补充新尺寸，且不跨重建复用剖面临时边。
                    if (!sectionEvidence.ContainsKey(cut.GetName2())) continue;
                    var shape=ReadGeometry(cut,true,partCoordinates:true);
                    AlignSectionOutline(shape);
                    if (!AddSection(shape,out var visible))
                    {
                        expressed|=visible;
                        continue;
                    }
                    if (AxialProjection(cut,hole.Mouth.Axis,out var horizontal,out var center) &&
                        !HasFullAxis(cut,horizontal,center)) InsertFullViewCenterline(shape,horizontal,center);
                    GroupAxes(shape,section);
                    sectioned=true;
                    break;
                }
                bool WriteMouth()
                {
                    if(hole.Deeper.Length>0) return false;
                    if(!reverse) return TryAnnotateCounterbore(geometry,hole,group,row++,canGroup,findings);
                    if(!canGroup) return false;
                    var pilot=hole.Bore;
                    var text=RecessText(hole,group.Length,true,BoltPattern(geometry,group.Select(h=>h.Bore).ToArray(),out _,out _));
                    var written=PreferNativeHole(geometry,pilot,geometry.Bounds.Right+Offset,pilot.Y+Offset,
                            new DrawingAnnotationRules.NativeHole(group.Length,pilot.Diameter,hole.PilotEnd,
                                mouth:hole.Mouth.Diameter,recessDepth:hole.Depth,uniform:text.Contains("圆周均布"),reverse:true));
                    if(written) HidePlainCounterboreDiameters(geometry,group.Select(g=>g.Bore).ToArray());
                    return written;
                }
                // H58 两级盲孔先试过轴剖视，其他已确认的简单沉孔可直接合注。
                var attempted=!hole.SteppedBlind && !compoundEntry && !sectioned && !expressed && canGroup &&
                    DrawingAnnotationRules.SimpleRecessGroup(pilotWall!=null,hole.PilotEnd.Length>0,
                        hole.Mouth.Diameter,hole.Bore.Diameter,hole.Depth,group.Length);
                var direct=attempted && DrawingAnnotationRules.PreferRecessNote(false,true,true,WriteMouth());
                if (!sectioned && !expressed && (hole.SteppedBlind || compoundEntry || DrawingAnnotationRules.RequireBoreSection(
                    pilotWall!=null,hole.PilotEnd.Length>0,!canGroup,direct)))
                {
                    var longitudinal=shaft && SameAxis(axis.Value.Axis,hole.Mouth.Axis);
                    var compound=default(DrawingAnnotationRules.CutRange);
                    double[] companion=null;
                    if(!longitudinal && holes.Length>1 && ranges[hole.Mouth.Entity].Count==1)
                    {
                        var box=geometry.Bounds;
                        var circles=mouths.Select(c=>(c.Item1,c.Item2,c.Item3*geometry.Scale/2)).ToArray();
                        var edges=geometry.Lines.Select(x=>(x.Start[0],x.Start[1],x.End[0],x.End[1])).ToArray();
                        foreach(var other in holes.Where(o=>!used.Contains(o.Mouth.Entity) && !group.Contains(o) &&
                            (o.PilotEnd.Length==0 || pilotWalls[o.Mouth.Entity]!=null) &&
                            !HasWrittenHoleQuantity(geometry,new[]{o.Mouth,o.Bore}) && !SameSectionSpec(hole,o,geometry)))
                        {
                            if(sections.Any(s=>s.GetSection() is IDrSection cut && CutPasses(geometry.View,cut,other.Mouth.Axis))) continue;
                            compound=DrawingAnnotationRules.CompoundCut(
                                (hole.Mouth.X,hole.Mouth.Y,hole.Mouth.Diameter*geometry.Scale/2),
                                (other.Mouth.X,other.Mouth.Y,other.Mouth.Diameter*geometry.Scale/2),
                                (box.Left,box.Bottom,box.Right,box.Top),shaft?(axis.Value.X,axis.Value.Y):null,
                                circles,edges,DrawingAnnotationRules.TextClearance);
                            if(compound.Path==null) continue;
                            companion=other.Mouth.Axis;
                            break;
                        }
                    }
                    var range=ranges[hole.Mouth.Entity];
                    if(hole.PilotBottom!=null && group.Length==1 && companion==null)
                    {
                        // F05/P04 保护标准投影中的必要外形。局部剖切范围取自实测孔底，避开钻尖。
                        var vertical=range.Vertical;
                        var standard=StandardSectionSlot(geometry,hole.Mouth,
                            SheetModelViews((IDrawingDoc)document).ToArray(),geometry.Scale,range,ref vertical);
                        if(DrawingAnnotationRules.PreferLocalShoulder(standard!=null,hole.SteppedBlind,pilotWall!=null,
                            reverse,group.Length,range.Count,compound.Path!=null))
                            sectioned=TryInPlace(geometry,hole.Mouth,hole.LastBottom,views,cut=>AddSection(cut,out _));
                    }
                    IView added=null;
                    if(!sectioned) sectioned=TryPartialSection(geometry,hole.Mouth,section=>
                    {
                        added=section.View;
                        if (section.View.GetSection() is not IDrSection line || line.GetView() is not IView mother ||
                            !CutPasses(mother,line,hole.Mouth.Axis) ||
                            !AddSection(section,out _)) return false;
                        GroupAxes(section,line);
                        return true;
                    },ranges[hole.Mouth.Entity],longitudinal,compound,companion);
                    if (sectioned && added!=null) sections.Add(added);
                }
                if(pilotWall!=null)
                {
                    if(sectioned) pairedWalls.Add(pilotWall);
                    else findings.Add(geometry.View.GetName2()+" · H61 双向沉孔缺少完整过轴剖视，请分别标两端沉孔直径和深度，并标一次共用通孔。");
                }
                // 剖面已核实两级直径与台肩深度时，不再向母图写入同一组尺寸。
                if(!sectioned && hole.SteppedBlind) findings.Add(geometry.View.GetName2()+" · "+BlindStepFinding(hole));
                var annotated=direct || (pilotWall==null && !sectioned && !attempted && hole.PilotEnd.Length>0 && WriteMouth());
                if (sectioned || annotated)
                {
                    if (!sectioned && !direct) findings.Add(geometry.View.GetName2() + " · " + DrawingAnnotationRules.CounterboreFallbackFinding);
                    if (!reverse) HidePlainCounterboreDiameters(geometry, group.Select(item => item.Mouth).ToArray());
                    if(sectioned && (hole.SteppedBlind || pilotWall!=null)) HidePlainCounterboreDiameters(geometry,group.Select(item=>item.Bore).ToArray());
                    foreach (var item in group)
                    {
                        used.Add(item.Mouth.Entity);
                        handled.Add(item);
                    }
                }
                else findings.Add(geometry.View.GetName2() + " · " + DrawingAnnotationRules.CounterboreFinding);
            }
        }
    }

    private bool HasQualifiedHoleDimension(ViewGeometry geometry, params Anchor[] rims)
    {
        return geometry.OriginalDimensions.Any(dimension => (dimension.IsHoleCallout() ||
            dimension.Type2 == (int)swDimensionType_e.swDiameterDimension && !PlainDiameter(dimension)) &&
            RefersToHole(dimension, rims));
    }

    private static string RecessDimensionText(IDisplayDimension d,double value) =>
        DrawingAnnotationRules.NoteText(d.GetText(TextPrefix)+Millimetres(value)+d.GetText(TextSuffix));

    private IEnumerable<(string Text,object[] Refs)> RecessDimensions(ViewGeometry view)
    {
        foreach(var d in audit.Dimensions(view.View))
        {
            if(audit.Kind(d)!=swDimensionType_e.swDiameterDimension ||
                !DrawingAnnotationRules.RecessSymbol(audit.Prefix(d)+audit.Suffix(d)) ||
                audit.Annotation(d) is not IAnnotation a || audit.Dangling(a) ||
                a.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden || audit.Overridden(d) ||
                !d.ShowDimensionValue || d.DisplayAsLinear) continue;
            var refs=audit.Attached(a);
            if(refs.Length==0) continue;
            var diameter=RecessRimDiameter(audit,view.View,d,a);
            if(diameter>0) yield return (RecessDimensionText(d,diameter),refs);
        }
    }

    private bool TryAnnotateCounterbore(ViewGeometry geometry, Counterbore hole, Counterbore[] group, int row,bool canGroup,List<string> findings)
    {
        var x = geometry.Bounds.Right + Offset;
        var mouths=group.Select(h=>h.Mouth).ToArray();
        var y=hole.Mouth.Y+Offset-row*Offset;
        if(canGroup && group.Length>1)
        {
            var shown=mouths.Where(h=>geometry.Circles.Any(c=>ReferenceEquals(c.Entity,h.Entity))).ToArray();
            var route=HoleExit(geometry,shown,row,ThreadObstacles(geometry));
            if(route.Hole.Entity!=null)
            {
                hole=group.First(h=>ReferenceEquals(h.Mouth.Entity,route.Hole.Entity));
                x=route.X;
                y=route.Y;
            }
        }
        if (!CanPlace(x, y)) x = geometry.Bounds.Left - Offset;
        var uniform=group.Length>=3 && BoltPattern(geometry,group.Select(h=>h.Mouth).ToArray(),out _,out _);
        if(canGroup && PreferNativeHole(geometry,hole.Mouth,x,y,new DrawingAnnotationRules.NativeHole(
            group.Length,hole.Bore.Diameter,hole.PilotEnd,mouth:hole.Mouth.Diameter,recessDepth:hole.Depth,uniform:uniform),out _,members:mouths,issues:findings))
        {
            HidePlainCounterboreDiameters(geometry,group.Select(g=>g.Bore).ToArray());
            return true;
        }
        return false;
    }

    private void HidePlainCounterboreDiameters(ViewGeometry geometry, Anchor[] mouths)
    {
        foreach (var dimension in geometry.OriginalDimensions.Where(dimension =>
            dimension.Type2 == (int)swDimensionType_e.swDiameterDimension && PlainDiameter(dimension) &&
            RefersToHole(dimension, mouths)))
            HideDimension(dimension);
    }

    // 同一组界线既要经过孔轴两侧的壁线，又要从正确的孔口或台肩引出。
    // 创建时读当前图形，复核时优先使用本页已采集的尺寸线，绝不跨重建缓存。
    private bool SectionWitness(IDisplayDimension d,bool horizontal,double first,double last,double contact,
        double? center=null,double diameter=0,double scale=0,double? lastContact=null,DrawingReadback readback=null)
    {
        double[] pos;
        double[][] lines;
        var read=readback??audit;
        if (read!=null)
        {
            if(!read.Witnesses.TryGetValue(d,out var captured))
            {
                // 剖视专用复核早于常规图面排版检查。证据缺失时只取当前图纸的显示线段。
                if(read.Position(d) is not double[] p || d.GetDisplayData() is not IDisplayData graphics) return false;
                captured=(p,DisplaySegments(graphics));
                read.Witnesses[d]=captured;
            }
            (pos,lines)=captured;
        }
        else
        {
            if (d.GetAnnotation() is not IAnnotation a || a.GetPosition() is not double[] p ||
                d.GetDisplayData() is not IDisplayData data) return false;
            pos=p;
            lines=DisplaySegments(data);
        }
        if(pos==null || pos.Length<2 || !TryReadWitnessRange(lines,horizontal,pos,Math.Abs(last-first),out var start,out var end) ||
            !DrawingAnnotationRules.SameLinearExtent(first,last,start,end,EntityTolerance) ||
            center.HasValue && !DrawingAnnotationRules.AcrossBore(start,end,center.Value,diameter,scale,EntityTolerance)) return false;
        return DrawingAnnotationRules.SectionContacts(lines,horizontal,first,last,contact,WitnessGap(),EntityTolerance,lastContact);
    }

    // 仅已确认向导、加工面、真实底孔壁及有效牙深的独立单孔允许用螺纹规格承接底孔。
    private IDisplayDimension ThreadedPilot(ViewGeometry parent,Counterbore hole,IView section,out IWizardHoleFeatureData2 wizard)
    {
        wizard=null;
        if(!hole.SteppedBlind || hole.Deeper.Length!=0 || hole.PilotWall==null || hole.PilotBottom==null ||
            hole.Bore.Axis==null || !SameAxis(hole.Floor,hole.Bore.Axis) ||
            parent.Owner(hole.PilotWall) is not IFeature feature ||
            parent.WizardKind(feature)?.StartsWith("swTap",StringComparison.Ordinal)!=true ||
            DrawingAnnotationRules.HasSpecialHoleScope(feature.Name) || DrawingAnnotationRules.PreserveChainControl(feature.Name) ||
            HoleDefinitions.Get(feature) is not IWizardHoleFeatureData2 spec || spec.GetSketchPointCount()!=1 ||
            !(spec.ThreadDepth>0) || spec.TapDrillDepth<spec.ThreadDepth ||
            TapWall(parent,hole.Bore,spec)!=DrawingAnnotationRules.TapExtent.Depth) return null;
        var axis=hole.Bore;
        foreach(var view in new[]{section,parent.View}.Distinct())
        foreach(var d in audit?.Dimensions(view)??Dimensions(view).ToArray())
        {
            if(!(audit?.Callout(d)??d.IsHoleCallout()) || (audit?.Overridden(d)??d.GetOverride()) ||
                (audit?.Annotation(d)??d.GetAnnotation() as IAnnotation) is not IAnnotation n ||
                n.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden || (audit?.Dangling(n)??n.IsDangling()) ||
                !RefersToHole(d,new[]{axis})) continue;
            var text=audit==null?DisplayText(d):CheckedText(d);
            if(DrawingAnnotationRules.HoleCountMatches(text,1) && DrawingAnnotationRules.VerifiedThreadLabel(text,
                spec.FastenerSize,spec.ThreadDepth,DrawingAnnotationRules.TapExtent.Depth,spec.ThreadClass))
            {
                wizard=spec;
                return d;
            }
        }
        return null;
    }

    private readonly Dictionary<double[],(string View,double[] Axis,string Thread,double Depth,string Grade)> sectionThreads=new();
    private bool ConfirmSectionThread(DrawingReadback saved,double[] mouth,string model,string config)
    {
        if(!sectionThreads.TryGetValue(mouth,out var item)) return false;
        foreach(var v in saved.Views.Where(v=>v.GetName2()==item.View && v.ReferencedConfiguration==config &&
            DrawingEngine.SamePath(v.GetReferencedModelName(),model)))
        foreach(var d in saved.Dimensions(v))
            if(saved.Callout(d) && !saved.Overridden(d) && saved.Annotation(d) is IAnnotation n && !saved.Dangling(n) &&
                n.Visible!=(int)swAnnotationVisibilityState_e.swAnnotationHidden && DetailRefersTo(n,item.Axis) &&
                DrawingAnnotationRules.VerifiedThreadLabel(DisplayText(d),item.Thread,item.Depth,
                    DrawingAnnotationRules.TapExtent.Depth,item.Grade)) return true;
        return false;
    }

    private bool AddCounterboreSectionDimensions(ViewGeometry parent, ViewGeometry section, Counterbore hole, int quantity,
        bool shared,out bool visible,List<IDisplayDimension> pair=null)
    {
        visible=false;
        if (!AxialProjection(section.View,hole.Mouth.Axis,out var horizontal,out var center)) return false;
        var along=horizontal ? 0 : 1;
        var across=1-along;
        var radius = hole.Mouth.Diameter / 2;
        var mouth = hole.Mouth.Axis;
        var flared=entranceChamfers.TryGetValue(mouth,out var lip);
        var straight=flared?lip.Cylinder:mouth;
        var projectedMouth = ProjectSectionRim(parent, section, straight, radius,horizontal);
        var projectedFloor = ProjectSectionRim(parent, section, hole.Floor, radius,horizontal);
        var walls = section.Lines.Select(line => (Line: line, Edge: line.Entity as IEdge)).Where(item => item.Edge != null)
            .Select(item => (item.Line, Opening: SectionRimVertex(item.Line, item.Edge, straight, radius, projectedMouth),
                Shoulder: SectionRimVertex(item.Line, item.Edge, hole.Floor, radius, projectedFloor),
                VerifiedContour: SectionEdgeJoinsRims(item.Line, projectedMouth, projectedFloor)))
            .Where(item => item.Line.Aligned(horizontal) && (item.VerifiedContour ||
                item.Opening != null && item.Shoulder != null && !ReferenceEquals(item.Opening, item.Shoulder))).ToArray();
        if (walls.Length != 2 || !EquivalentValue(Math.Abs(walls[0].Line.Start[across] - walls[1].Line.Start[across]) /
            section.View.ScaleDecimal, hole.Mouth.Diameter))
        {
            PluginDiagnosticLog.Record("工程图局部剖视", section.View.GetName2() + " · 剖面直线 " +
                section.Lines.Count + " 条，核实沉孔两级壁线 " + walls.Length + " 条 · 预期孔口 " +
                string.Join(" / ", projectedMouth.Select(SectionPointLog)) + "，台阶 " +
                string.Join(" / ", projectedFloor.Select(SectionPointLog)));
            return false;
        }

        if (projectedMouth.Length!=2 || projectedFloor.Length!=2) return false;
        var opening=projectedMouth[0][along];
        var diameterStation=opening;
        var datum=walls[0].Opening;
        var contact=walls[0].Line.Start[across];
        if(flared)
        {
            var lipPoints=ProjectSectionRim(parent,section,mouth,lip.Radius,horizontal);
            if(lipPoints.Length!=2) return false;
            opening=lipPoints[0][along];
            datum=section.Lines.Where(l=>l.Entity is IEdge && l.Touches(walls[0].Line))
                .Select(l=>SectionRimVertex(l,(IEdge)l.Entity,mouth,lip.Radius,lipPoints)).FirstOrDefault(v=>v!=null);
            if(datum==null) return false;
            contact=center+Math.Sign(contact-center)*lip.Radius*section.Scale;
        }
        var shoulder=projectedFloor[0][along];
        var positive=opening>shoulder;
        var pilotRadius=hole.Bore.Diameter/2;
        var atStep=ProjectSectionRim(parent,section,hole.Floor,pilotRadius,horizontal);
        if (atStep.Length!=2 || walls.Any(w=>w.Opening==null || w.Shoulder==null)) return false;
        var inner=section.Lines.Where(l=>l.Aligned(horizontal) && l.Entity is IEdge)
            .Select(l=>(Line:l,Vertex:SectionRimVertex(l,(IEdge)l.Entity,hole.Floor,pilotRadius,atStep)))
            .Where(w=>w.Vertex!=null).OrderBy(w=>w.Line.Start[across]).ToArray();
        if (inner.Length<2 || !EquivalentValue((inner[inner.Length-1].Line.Start[across]-inner[0].Line.Start[across])/
            section.Scale,hole.Bore.Diameter)) return false;

        visible=true;
        var offset=shared ? 2*Offset : Offset;
        // H75 从同一实体入口量至小径圆柱壁的终点，不使用钻尖或台肩作为总深起点。
        IVertex bottomVertex=null;
        double total=0,bottomAt=0,bottomContact=0;
        if(hole.SteppedBlind)
        {
            if(shared || hole.PilotBottom==null || !SameAxis(mouth,hole.PilotBottom)) return false;
            var points=ProjectSectionRim(parent,section,hole.PilotBottom,pilotRadius,horizontal);
            if(points.Length!=2) return false;
            bottomAt=points[0][along];
            total=AxisDistance(mouth,hole.PilotBottom);
            if(!DrawingAnnotationRules.CumulativeDepth(opening,shoulder,bottomAt,section.Scale,hole.Depth,total)) return false;
            foreach(var item in inner.OrderBy(w=>Math.Abs(w.Line.Start[across]-contact)))
            {
                bottomVertex=SectionRimVertex(item.Line,(IEdge)item.Line.Entity,hole.PilotBottom,pilotRadius,points);
                if(bottomVertex==null || ReferenceEquals(bottomVertex,item.Vertex)) continue;
                bottomContact=item.Line.Start[across];
                break;
            }
            if(bottomVertex==null || inner.Any(w=>ReferenceEquals(bottomVertex,w.Vertex))) return false;
        }
        var high=(horizontal ? section.Bounds.Right : section.Bounds.Top)+offset;
        var low=(horizontal ? section.Bounds.Left : section.Bounds.Bottom)-offset;
        var prefix=DrawingAnnotationRules.SectionDiameterPrefix(quantity);
        var pending=new List<IDisplayDimension>();
        bool Diameter(IVertex a,IVertex b,double size,double position,bool pilot,double? at=null)
        {
            var x=horizontal ? position : center;
            var y=horizontal ? center : position;
            var type=horizontal ? swDimensionType_e.swVertLinearDimension : swDimensionType_e.swHorLinearDimension;
            return CanPlace(x,y) && TryCreate(section,a,b,size,type,
                ()=>(horizontal ? document.AddVerticalDimension2(x,y,0) : document.AddHorizontalDimension2(x,y,0)) as IDisplayDimension,
                prepare:d=>{
                    d.SetText(TextPrefix,prefix);
                    if (pilot && !hole.SteppedBlind && hole.PilotEnd.Length>0) d.SetText(TextSuffix,DrawingAnnotationRules.NativeNote(hole.PilotEnd));
                },verify:d=>d.GetText(TextPrefix)==prefix &&
                    d.GetAnnotation() is IAnnotation a1 &&
                    a1.GetAttachedEntityCount3()>=2 && SectionWitness(d,!horizontal,center-size*section.Scale/2,
                        center+size*section.Scale/2,at??(pilot?shoulder:diameterStation),center,size,section.Scale),accepted:pending.Add);
        }
        IWizardHoleFeatureData2 wizard=null;
        var tap=!shared && quantity==1 ? ThreadedPilot(parent,hole,section.View,out wizard):null;
        var committed=false;
        try
        {
            var towardHigh=center>(horizontal ? section.Bounds.Y : section.Bounds.X);
            if (!Diameter(walls[0].Opening,walls[1].Opening,hole.Mouth.Diameter,positive ? high : low,false) ||
                !shared && tap==null && !Diameter(inner[0].Vertex,inner[inner.Length-1].Vertex,hole.Bore.Diameter,positive ? low : high,true) ||
                !AddLinear(section,datum,walls[0].Shoulder,hole.Depth,horizontal,
                    (towardHigh==horizontal ? offset : -offset),fromDatum:true,midpoint:(opening+shoulder)/2,
                    verify:d=>SectionWitness(d,horizontal,opening,shoulder,contact,lastContact:walls[0].Line.Start[across]),
                    accepted:pending.Add)) return false;
            if(tap==null && hole.SteppedBlind && !AddLinear(section,datum,bottomVertex,total,horizontal,
                (towardHigh==horizontal?1:-1)*(offset+pitch.Step),fromDatum:true,midpoint:(opening+bottomAt)/2,
                verify:d=>SectionWitness(d,horizontal,opening,bottomAt,contact,lastContact:bottomContact),
                accepted:pending.Add)) return false;
            var previous=hole.PilotBottom;
            for(int i=0;i<hole.Deeper.Length;i++)
            {
                var rim=hole.Deeper[i];
                var r=rim[6];
                var from=ProjectSectionRim(parent,section,previous,r,horizontal);
                var to=ProjectSectionRim(parent,section,rim,r,horizontal);
                if(from.Length!=2 || to.Length!=2) return false;
                var begin=from[0][along];
                var end=to[0][along];
                var length=AxisDistance(mouth,rim);
                if(!DrawingAnnotationRules.CumulativeDepth(opening,begin,end,section.Scale,
                    AxisDistance(mouth,previous),length)) return false;
                var sides=section.Lines.Where(l=>l.Entity is IEdge && l.Aligned(horizontal))
                    .Select(l=>(A:SectionRimVertex(l,(IEdge)l.Entity,previous,r,from),
                        B:SectionRimVertex(l,(IEdge)l.Entity,rim,r,to),At:l.Start[across]))
                    .Where(w=>w.A!=null && w.B!=null && !ReferenceEquals(w.A,w.B))
                    .OrderBy(w=>Math.Abs(w.At-contact)).ToArray();
                var gap=(i+1)*pitch.Step;
                if(sides.Length!=2 || !EquivalentValue(Math.Abs(sides[0].At-sides[1].At)/section.Scale,2*r) ||
                    !Diameter(sides[0].A,sides[1].A,2*r,positive?low-gap:high+gap,true,begin) ||
                    !AddLinear(section,datum,sides[0].B,length,horizontal,
                        (towardHigh==horizontal?1:-1)*(offset+pitch.Step+gap),fromDatum:true,midpoint:(opening+end)/2,
                        verify:d=>SectionWitness(d,horizontal,opening,end,contact,lastContact:sides[0].At),
                        accepted:pending.Add)) return false;
                previous=rim;
            }
            committed=true;
        }
        finally
        {
            // 直径与深度独立成立。未配齐时不登记完整覆盖，也不清空已通过实体与读数核对的尺寸。
            if(!committed && pending.Count>0) PluginDiagnosticLog.Record("沉孔剖视局部保留",
                section.View.GetName2()+" · 已核 "+pending.Count+" 项，缺项待补。");
        }
        pair?.AddRange(pending);
        if(tap!=null)
        {
            var target=parent.View.GetName2();
            var caption=DisplayText(tap);
            var thread=wizard.FastenerSize;
            var effective=wizard.ThreadDepth;
            var grade=wizard.ThreadClass;
            var old=NativeHoleIdentity(tap,tap.GetAnnotation() as IAnnotation);
            // 仅当剖视能重新选中同一孔口，且新原生变量、规格及公差完全一致时转移。
            if(section.View!=parent.View && tap.GetAnnotation() is IAnnotation original && !DrawingInspection.Protected(tap) &&
                Dimensions(parent.View).Contains(tap) && AddWizardCallout(section,hole.Bore,0,out _,out var copy,
                    (d,text)=>RefersToHole(d,new[]{hole.Bore}) && text==caption && NativeParts(d)==NativeParts(tap) &&
                        DrawingAnnotationRules.VerifiedThreadLabel(text,thread,effective,DrawingAnnotationRules.TapExtent.Depth,grade)))
            {
                HideDimension(tap);
                if(original.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden)
                {
                    var index=nativeProof.FindIndex(p=>p.Annotation==old && p.View==target && DrawingAnnotationRules.SameOpening(p.Axis,hole.Bore.Axis));
                    target=section.View.GetName2();
                    if(index>=0) nativeProof[index]=(target,nativeProof[index].Axis,nativeProof[index].Spec,NativeHoleIdentity(copy,copy.GetAnnotation() as IAnnotation));
                }
                else HideDimension(copy);
            }
            sectionThreads[hole.Mouth.Axis]=(target,hole.Bore.Axis,thread,effective,grade);
        }
        var owner=CounterboreOwner(parent,hole);
        sectionHoles.Add((section.View.GetName2(),hole.Mouth.Axis,hole.Floor,hole.Bore.Diameter,hole.Depth,shared,
            (parent.View.ReferencedDocument as IModelDoc2)?.GetPathName(), parent.View.ReferencedConfiguration,owner,hole.PilotEnd,hole.PilotBottom,hole.Deeper));
        return true;
    }

    private readonly List<(string Name,double[] Mouth,double[] Floor,double Pilot,double Depth,bool Shared,
        string Path,string Config,string Feature,string PilotEnd,double[] Bottom,double[][] Deeper)> sectionHoles=new();

    private bool HasSectionSizes(IView section,IEnumerable<IDisplayDimension> source,double[] mouth,double[] floor,
        double pilot,double depth,bool shared) => HasSectionSizes(section,source,mouth,floor,pilot,depth,shared,out _);

    private bool HasSectionSizes(IView section,IEnumerable<IDisplayDimension> source,double[] mouth,double[] floor,
        double pilot,double depth,bool shared,out int quantity,string pilotEnd=null,double[] bottom=null,double[][] deeper=null,
        bool tap=false,DrawingReadback readback=null)
    {
        quantity=0;
        if (!AxialProjection(section,mouth,out var horizontal,out var center)) return false;
        var scale=section.ScaleDecimal;
        if (!(scale>0)) return false;
        var along=horizontal ? 0 : 1;
        var transform=section.ModelToViewTransform;
        var start=Project(mouth,null,transform);
        var stop=Project(floor,null,transform);
        if (start==null || stop==null) return false;
        var opening=start[along];
        var shoulder=stop[along];
        var major=mouth[6]*2;
        var flared=entranceChamfers.TryGetValue(mouth,out var lip);
        var surface=flared?lip.Cylinder:mouth;
        var contactDiameter=flared?2*lip.Radius:major;
        var diameterStation=flared?Project(surface,null,transform)?[along]??double.NaN:opening;
        if(double.IsNaN(diameterStation)) return false;
        var a=false;
        var b=false;
        var hasDepth=false;
        var blind=pilotEnd?.TrimStart().StartsWith("深",StringComparison.Ordinal)==true;
        var hasTotal=!blind;
        double total=0,bottomAt=0;
        if(blind)
        {
            if(bottom==null || !SameAxis(mouth,bottom) || Project(bottom,null,transform) is not double[] p) return false;
            bottomAt=p[along];
            total=AxisDistance(mouth,bottom);
            if(!DrawingAnnotationRules.CumulativeDepth(opening,shoulder,bottomAt,scale,depth,total)) return false;
        }
        var extra=new List<(double[] From,double[] To,double Start,double End,double Diameter,double Length)>();
        var previous=bottom;
        var previousAt=bottomAt;
        foreach(var rim in deeper??Array.Empty<double[]>())
        {
            if(!blind || !SameAxis(mouth,rim) || Project(rim,null,transform) is not double[] point) return false;
            var at=point[along];
            var length=AxisDistance(mouth,rim);
            if(!DrawingAnnotationRules.CumulativeDepth(opening,previousAt,at,scale,AxisDistance(mouth,previous),length)) return false;
            extra.Add((previous,rim,previousAt,at,2*rim[6],length));
            previous=rim;
            previousAt=at;
        }
        var counts=new int[extra.Count];
        var measured=new bool[extra.Count];
        var outsideCount=0;
        var pilotCount=0;
        var read=readback??audit;
        bool Witness(IDisplayDimension d,bool h,double first,double last,double contact,
            double? origin=null,double diameter=0,double viewScale=0,double? lastContact=null) =>
            SectionWitness(d,h,first,last,contact,origin,diameter,viewScale,lastContact,read);
        foreach (var d in source)
        {
            var label=read==null ? d.GetAnnotation() as IAnnotation : read.Annotation(d);
            if(label==null || label.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden ||
                (read?.Overridden(d) ?? d.GetOverride()) || (read?.Dangling(label) ?? label.IsDangling())) continue;
            // 复开的校验由旧稿的生成器调用，不能用生成器的 audit 判断当前显示尺寸的归属。
            var value=read==null ? ReadValue(d) : read.ProjectionSpan(d);
            var prefix=(read==null ? d.GetText(TextPrefix) : read.Prefix(d)) ?? "";
            var kind=read?.Kind(d) ?? (swDimensionType_e)d.Type2;
            var diameter=kind==swDimensionType_e.swDiameterDimension || DrawingAnnotationRules.DiameterPrefix(prefix);
            if (diameter ? !EquivalentValue(value,major) && !EquivalentValue(value,pilot) &&
                    !extra.Any(s=>EquivalentValue(value,s.Diameter)) :
                (!EquivalentValue(value,depth) && !(blind && EquivalentValue(value,total)) &&
                    !extra.Any(s=>EquivalentValue(value,s.Length))) ||
                !FitsDimensionKind(kind,horizontal ? swDimensionType_e.swHorLinearDimension :
                    swDimensionType_e.swVertLinearDimension)) continue;
            // 多孔同径或两端同深时，不能仅靠数值相同认作本孔。附着点必须落在本段孔壁上。
            var attachments=read==null ? label.GetAttachedEntities3() as object[] ?? Array.Empty<object>() : read.Attached(label);
            if(attachments.Length<2) continue;
            var vertices=attachments.OfType<IVertex>().Select(v=>v.GetPoint() as double[]).Where(p=>p!=null).ToArray();
            var pos=read==null ? label.GetPosition() as double[] : read.Position(d);
            if(vertices.Length!=2 || pos?.Length<2 || pos==null) continue;
            bool OnRim(double[] point,double[] rim,double size) => MatchesRimPoint(point,rim,size/2);
            for(int i=0;i<extra.Count;i++)
            {
                var level=extra[i];
                var half=level.Diameter*scale/2;
                if(diameter && EquivalentValue(value,level.Diameter) &&
                    vertices.All(v=>OnRim(v,level.From,level.Diameter)) &&
                    Witness(d,!horizontal,center-half,center+half,level.Start,center,level.Diameter,scale))
                    counts[i]=DrawingAnnotationRules.SectionQuantity(counts[i],prefix);
                if(!diameter && EquivalentValue(value,level.Length) &&
                    vertices.Any(v=>OnRim(v,mouth,contactDiameter)) && vertices.Any(v=>OnRim(v,level.To,level.Diameter)))
                    measured[i]|=Witness(d,horizontal,opening,level.End,center-contactDiameter*scale/2,lastContact:center-half) ||
                        Witness(d,horizontal,opening,level.End,center+contactDiameter*scale/2,lastContact:center+half);
            }
            if (!diameter)
            {
                if(blind && EquivalentValue(value,total) && vertices.Any(v=>OnRim(v,mouth,contactDiameter)) &&
                    vertices.Any(v=>OnRim(v,bottom,pilot)))
                    hasTotal|=Witness(d,horizontal,opening,bottomAt,center-contactDiameter*scale/2,lastContact:center-pilot*scale/2) ||
                        Witness(d,horizontal,opening,bottomAt,center+contactDiameter*scale/2,lastContact:center+pilot*scale/2);
                hasDepth|=EquivalentValue(value,depth) && vertices.Any(v=>OnRim(v,mouth,contactDiameter)) && vertices.Any(v=>OnRim(v,floor,major)) &&
                    (Witness(d,horizontal,opening,shoulder,center-contactDiameter*scale/2,lastContact:center-major*scale/2) ||
                     Witness(d,horizontal,opening,shoulder,center+contactDiameter*scale/2,lastContact:center+major*scale/2));
                continue;
            }
            if (EquivalentValue(value,major) && vertices.All(v=>OnRim(v,surface,major)) &&
                (pos[along]-opening)*(opening-shoulder)>0 &&
                Witness(d,!horizontal,center-major*scale/2,center+major*scale/2,diameterStation,center,major,scale))
            {
                a=true;
                outsideCount=DrawingAnnotationRules.SectionQuantity(outsideCount,prefix);
            }
            if (EquivalentValue(value,pilot) && vertices.All(v=>OnRim(v,floor,pilot) || shared &&
                MatchesAxialRadius(v,mouth,pilot/2)) &&
                (shared || (pos[along]-shoulder)*(opening-shoulder)<0) &&
                Witness(d,!horizontal,center-pilot*scale/2,center+pilot*scale/2,
                    shared && Project(vertices[0],null,transform) is double[] at ? at[along] : shoulder,center,pilot,scale))
            {
                b=true;
                pilotCount=DrawingAnnotationRules.SectionQuantity(pilotCount,prefix);
            }
        }
        if(tap && blind && !shared && extra.Count==0 && outsideCount==1 && a && hasDepth)
        {
            quantity=1;
            return true;
        }
        hasTotal&=measured.All(ok=>ok) && counts.All(n=>n>0 && n==pilotCount);
        if(blind && (outsideCount<1 || outsideCount!=pilotCount)) return false;
        if(a && b && hasDepth && hasTotal && outsideCount==pilotCount && outsideCount>1) quantity=outsideCount;
        if (!a || !b || !hasDepth || !hasTotal) PluginDiagnosticLog.Record("工程图沉孔引用",section.GetName2()+
            " · 大孔 "+a+" · 小孔 "+b+" · 台肩深 "+hasDepth+" · 终止深 "+hasTotal+" · 孔口 "+string.Join(",",mouth)+" · 台肩 "+string.Join(",",floor));
        return a && b && hasDepth && hasTotal;
    }

    private static bool MatchesAxialRadius(double[] point,double[] axis,double radius)
    {
        var dx=point[0]-axis[0];
        var dy=point[1]-axis[1];
        var dz=point[2]-axis[2];
        var z=AxisDistance(axis,point);
        return EquivalentValue(Math.Sqrt(Math.Max(0,dx*dx+dy*dy+dz*dz-z*z)),radius);
    }

    internal void VerifySectionSizes(DrawingReadback saved,List<string> findings)
    {
        foreach (var item in sectionHoles)
        {
            var cut=saved.Views.FirstOrDefault(v=>v.GetName2()==item.Name);
            var local=cut!=null && breakouts.TryGetValue(item.Name,out var opening) &&
                cut.GetBreakOutSectionCount()==1 && SameAxis(opening.Axis,item.Mouth) &&
                cut.ReferencedConfiguration==item.Config && (cut.ReferencedDocument as IModelDoc2)?.GetPathName()==item.Path;
            if (cut==null || !local && (cut.GetSection() is not IDrSection line || line.GetView() is not IView source ||
                !CutPasses(source,line,item.Mouth)) ||
                !HasSectionSizes(cut,saved.Dimensions(cut),item.Mouth,item.Floor,item.Pilot,item.Depth,item.Shared,out _,item.PilotEnd,item.Bottom,item.Deeper,
                    ConfirmSectionThread(saved,item.Mouth,item.Path,item.Config),saved))
                findings.Add(item.Name+" · HS03/HS04 请核对剖切线、两级孔径、台肩深度和盲孔有效深度。");
            else if (item.Feature!=null && (local || cut.GetSection() is IDrSection section && section.GetView() is IView parent &&
                (parent.ReferencedDocument as IModelDoc2)?.GetPathName()==item.Path && parent.ReferencedConfiguration==item.Config))
                saved.SectionMachining.Add((item.Path,item.Config,item.Feature));
        }
    }

    private bool InsertVerifiedHoleNote(ViewGeometry geometry, Anchor mouth, string text, double x, double y,
        bool exactAttachment=false,bool chamfer=false)
    {
        if(string.IsNullOrWhiteSpace(text)) return false;
        document.ClearSelection2(true);
        try
        {
            if(chamfer && document is IDrawingDoc sheet && !DrawingSheetLayout.ActivateForPlacement(sheet,geometry.View)) return false;
            var target=mouth.Entity;
            if(!geometry.View.SelectEntity(target,false))
            {
                if(!chamfer || geometry.View.GetCorrespondingEntity(target) is not IEntity projected ||
                    !geometry.View.SelectEntity(projected,false)) return false;
                target=projected;
            }
            if (DrawingSheetLayout.PlaceNativeAnnotation(document,
                ()=>document.InsertNote(DrawingAnnotationRules.NativeNote(text))) is not INote note) return false;
            var annotation = note.GetAnnotation() as IAnnotation;
            if(chamfer && annotation!=null && (annotation.GetLeaderCount()!=1 ||
                annotation.GetAttachedEntities3() is not object[] {Length:1} actual || !SameViewEntity(geometry.View,actual[0],target)))
            {
                try
                {
                    annotation.SetLeader3((int)swLeaderStyle_e.swBENT,(int)swLeaderStyle_e.swAttachLeaderNearest,false,false,false,false);
                    annotation.SetAttachedEntities(new object[]{target});
                }
                catch(COMException ex) when(!DrawingAnnotationRules.IsDraftDisconnect(ex.ErrorCode))
                { RecordNativeAnnotation("倒角圆边关联",geometry.View,ex); }
            }
            if (annotation != null && annotation.SetPosition2(x, y, 0) &&
                annotation.GetAttachedEntityCount3() > 0 && !annotation.IsDangling() &&
                (!chamfer || annotation.GetLeaderCount()==1 && annotation.GetAttachedEntityCount3()==1) &&
                (!exactAttachment && !DrawingAnnotationRules.RecessSymbol(text) ||
                    DrawingAnnotationRules.NoteText(note.GetText())==DrawingAnnotationRules.NoteText(text) &&
                    annotation.GetAttachedEntities3() is object[] refs && (refs.Contains(mouth.Entity) || chamfer && refs.Any(e=>SameViewEntity(geometry.View,e,target)) ||
                        !exactAttachment && DetailRefersTo(annotation,mouth.Axis))))
            {
                if(!chamfer) verifiedHoleNotes.Add(DrawingAnnotationRules.NoteText(note.GetText()));
                return true;
            }
            document.ClearSelection2(true);
            if (annotation == null || !annotation.Select3(false, null) || !document.Extension.DeleteSelection2(0))
                throw new DrawingToolException(chamfer?"未能撤除未关联的倒角引线。":"未能撤除未关联的孔标注，草稿未保存。");
            return false;
        }
        catch (COMException error)
        {
            RecordNativeAnnotation(chamfer?"倒角圆边":"沉孔", geometry.View, error);
            return false;
        }
        finally { document.ClearSelection2(true); }
    }

    internal void VerifyHoleNotes(DrawingReadback saved,List<string> findings)
    {
        VerifyGroupMarks(saved,findings);
        VerifyNativeHoles(saved,findings);
        if (verifiedHoleNotes.Count == 0) return;
        var notes = saved.Pages.SelectMany(sheet => sheet.OfType<IView>()).Where(v=>!ReferenceEquals(v,saved.VerifiedCoordinates)).SelectMany(saved.Notes)
            .Where(note => note.GetAnnotation() is IAnnotation annotation && !annotation.IsDangling() &&
                annotation.GetAttachedEntityCount3() > 0).Select(note => DrawingAnnotationRules.NoteText(note.GetText()))
            .GroupBy(text => text).ToDictionary(group => group.Key, group => group.Count());
        if (verifiedHoleNotes.GroupBy(text => text).Any(group => !notes.TryGetValue(group.Key, out var count) ||
            count < group.Count()))
            throw new DrawingToolException("草稿重开后未能核对孔的关联标注，已保留原图。");
    }

    private static string Millimetres(double metres) => (metres * 1000).ToString("0.###", CultureInfo.InvariantCulture);

    private static bool SameCounterbore(Counterbore first, Counterbore second) =>
        SameOpeningDirection(first,second) && SameAxis(first.Mouth.Axis, second.Mouth.Axis) && EquivalentValue(AxisDistance(first.Mouth.Axis, second.Mouth.Axis), 0) &&
        EquivalentValue(first.Mouth.Diameter, second.Mouth.Diameter) && EquivalentValue(first.Bore.Diameter, second.Bore.Diameter)
        && EquivalentValue(first.Depth, second.Depth);

    private static bool SameOpeningDirection(Counterbore first, Counterbore second)
    {
        var dot = 0d;
        for (var i = 0; i < 3; i++)
            dot += (first.Floor[i] - first.Mouth.Axis[i]) * (second.Floor[i] - second.Mouth.Axis[i]);
        return dot > first.Depth * second.Depth * 0.9999;
    }

    private static double AxisDistance(double[] from, double[] to) => Math.Abs((to[0] - from[0]) * from[3] +
        (to[1] - from[1]) * from[4] + (to[2] - from[2]) * from[5]);

    private static IEnumerable<IFace2> AdjacentFaces(object edge) =>
        ((edge as IEdge)?.GetTwoAdjacentFaces2() as object[] ?? Array.Empty<object>()).OfType<IFace2>();

    private static IEnumerable<(IEdge Edge, double[] Circle)> CircleEdges(IFace2 face) => CircleEdges(face,true);

    private static IEnumerable<(IEdge Edge, double[] Circle)> CircleEdges(IFace2 face,bool requireWhole,List<IEdge> curved=null)
    {
        foreach (var edge in (face.GetEdges() as object[] ?? Array.Empty<object>()).OfType<IEdge>())
        {
            if(edge.GetCurve() is not ICurve curve) continue;
            if(!curve.IsCircle())
            {
                if(curved!=null && !curve.IsLine()) curved.Add(edge);
                continue;
            }
            if (curve.CircleParams is double[] circle && circle.Length >= 7 && edge.GetCurveParams3() is ICurveParamData range &&
                (!requireWhole || Math.Abs(range.UMaxValue - range.UMinValue) >= 6.2))
                yield return (edge, circle);
        }
    }

    private static bool IsInternalCylinder(IFace2 face, double[] axis, double diameter) =>
        face.FaceInSurfaceSense() && face.GetSurface() is ISurface surface && surface.IsCylinder() &&
        surface.CylinderParams is double[] wall && SameAxis(axis, wall) && EquivalentValue(wall[6] * 2, diameter);

    private static bool IsPerpendicularPlane(IFace2 face, double[] axis) =>
        (face.GetSurface() as ISurface)?.IsPlane() == true && face.Normal is double[] normal && normal.Length == 3 &&
            Math.Abs(normal[0] * axis[3] + normal[1] * axis[4] + normal[2] * axis[5]) > 0.9999;
}
