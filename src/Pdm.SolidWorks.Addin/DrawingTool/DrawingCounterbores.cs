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
    private static bool RevolvedOnly(IView front,double[] axis)
    {
        if(front.ReferencedDocument is not IPartDoc part ||
            part.GetBodies2((int)swBodyType_e.swSolidBody,true) is not object[] solids || solids.Length!=1 ||
            solids[0] is not IBody2 body || body.GetFaces() is not object[] faces || faces.Length==0) return false;
        foreach(var item in faces)
        {
            if(item is not IFace2 f || f.GetSurface() is not ISurface s) return false;
            if(s.IsPlane()) { if(!IsPerpendicularPlane(f,axis)) return false; }
            else if(!s.IsCylinder() && !s.IsCone()) return false;
            if(f.GetEdges() is not object[] edges || edges.Length==0) return false;
            foreach(var edge in edges)
                if(edge is not IEdge e || e.GetCurve() is not ICurve c || !c.IsCircle() ||
                    c.CircleParams is not double[] circle || !SameAxis(circle,axis) ||
                    e.GetCurveParams3() is not ICurveParamData p || p.UMaxValue-p.UMinValue<6.28) return false;
        }
        return true;
    }

    internal void CheckRepeatedProjection(DrawingOrthographicViews views,IView[] all,List<string> findings,bool generated)
    {
        if(views==null || !generated && audit==null) return;
        try
        {
            var front=views.Front;
            var side=views.Side;
            var top=views.Top;
            var geometry=layoutFront;
            if(geometry==null && !witnessGeometry.TryGetValue(front,out geometry)) return;
            if(top.ReferencedConfiguration!=front.ReferencedConfiguration || side.ReferencedConfiguration!=front.ReferencedConfiguration ||
                !ReferenceEquals(top.ReferencedDocument,front.ReferencedDocument) || !ReferenceEquals(side.ReferencedDocument,front.ReferencedDocument) ||
                top.IsFlatPatternView() || front.IsFlatPatternView() || side.IsFlatPatternView()) return;
            var hub=FindMainCircle(geometry);
            var cylindrical=hub is Anchor rim && ExteriorCylinderRim(rim) && CircleFillsBody(geometry,rim);
            var outline=layoutTop;
            if(outline==null) witnessGeometry.TryGetValue(top,out outline);
            var plate=!cylindrical && outline!=null && !outline.HasUnverifiedCurves &&
                outline.Lines.Count>=4 && outline.Arcs.Count==0 && outline.Circles.Count==0 &&
                outline.CurvedEdges.Count==0 && outline.EndArcs.Count==0;
            if(!plate && !cylindrical) return;
            var a=DrawingBounds.Read(side).Inset(viewBorder);
            var b=DrawingBounds.Read(top).Inset(viewBorder);
            var scale=side.ScaleDecimal;
            var ratio=top.ScaleDecimal;
            if(!a.Valid || !b.Valid || !(scale>0 && ratio>0) ||
                !EquivalentValue(a.Width/scale,b.Height/ratio)) return;
            var frontBox=geometry.Bounds.Inset(viewBorder);
            if(plate)
            {
                // 仅省略完整矩形的厚度投影。四条边均须占满对应边界，另两投影已标出宽和厚。
                var tol=DrawingAnnotationRules.StationTolerance*ratio;
                if(!DrawingAnnotationRules.RectanglePerimeter(outline.Lines.Select(e=>
                    (e.Start[0],e.Start[1],e.End[0],e.End[1])),b.Left,b.Bottom,b.Right,b.Top,tol)) return;
                if(!frontBox.Valid || !EquivalentValue(frontBox.Width/geometry.Scale,b.Width/ratio) ||
                   b.Height/ratio>=Math.Min(frontBox.Width,frontBox.Height)/geometry.Scale) return;
            }
            else if(!EquivalentValue(a.Height/scale,b.Width/ratio)) return;
            var dependent=all.Any(v=>!ReferenceEquals(v,top) && v.GetBaseView() is IView parent && parent.GetName2()==top.GetName2()) ||
                top.GetSection()!=null || top.GetDetail()!=null;
            if(dependent) return;
            for(var note=top.GetFirstAnnotation3();note!=null;note=note.GetNext3())
                if(note.Visible!=(int)swAnnotationVisibilityState_e.swAnnotationHidden &&
                    note.GetType()!=(int)swAnnotationType_e.swDisplayDimension && note.GetType()!=(int)swAnnotationType_e.swCenterLine) return;
            var lengths=ReadLinearSpans(side).Where(s=>s.Horizontal && !s.Dimension.GetOverride() && s.Dimension.ShowDimensionValue &&
                DrawingAnnotationRules.SameLinearExtent(a.Left,a.Right,s.Start,s.End,EntityTolerance)).ToArray();
            if(lengths.Length==0) return;
            var dims=(audit?.Dimensions(top) ?? Dimensions(top).ToArray()).Where(d=>d.GetAnnotation() is IAnnotation ann &&
                ann.Visible!=(int)swAnnotationVisibilityState_e.swAnnotationHidden).ToArray();
            var repeated=ReadLinearSpans(top,dims).Where(s=>PlainLinearCandidate(s.Dimension) &&
                (s.Horizontal ? plate && DrawingAnnotationRules.SameLinearExtent(b.Left,b.Right,s.Start,s.End,EntityTolerance)
                : DrawingAnnotationRules.SameLinearExtent(b.Bottom,b.Top,s.Start,s.End,EntityTolerance))).ToArray();
            if(dims.Length!=repeated.Length) return;
            if(plate)
            {
                var widthShown=ReadLinearSpans(front).Any(s=>s.Horizontal && !s.Dimension.GetOverride() &&
                    s.Dimension.ShowDimensionValue && DrawingAnnotationRules.SameLinearExtent(
                        frontBox.Left,frontBox.Right,s.Start,s.End,EntityTolerance));
                if(!DrawingAnnotationRules.PlainPlateProjection(generated || audit!=null,plate,!dependent,
                    lengths.Length>0,widthShown,top.GetBreakOutSectionCount()!=0 || top.GetSection()!=null)) return;
            }
            else if(!DrawingAnnotationRules.RedundantProjection(generated || audit!=null,
                RevolvedOnly(front,hub.Value.Axis),EquivalentValue(a.Height/scale,hub.Value.Diameter),true,dependent,false)) return;
            if(audit!=null) { findings.Add(top.GetName2()+" · "+DrawingAnnotationRules.RepeatedProjection); return; }
            var name=top.GetName2();
            document.ClearSelection2(true);
            try
            {
                if(document.Extension.SelectByID2(name,"DRAWINGVIEW",0,0,0,false,0,null,0) &&
                    document.Extension.DeleteSelection2(0))
                    PluginDiagnosticLog.Record("工程图视图精简",name+" · 与侧视图表达同一轴向尺寸。");
                else findings.Add(name+" · "+DrawingAnnotationRules.RepeatedProjection);
            }
            finally { document.ClearSelection2(true); }
        }
        catch(COMException ex) { RecordNativeAnnotation("重复投影核对",views.Front,ex); }
    }

    private readonly struct Counterbore
    {
        internal Counterbore(Anchor mouth, Anchor bore, double[] floor, double depth, string pilotEnd,
            IFace2 mouthWall=null,IFace2 pilotWall=null)
        {
            Mouth=mouth; Bore=bore; Floor=floor; Depth=depth; PilotEnd=pilotEnd;
            MouthWall=mouthWall; PilotWall=pilotWall;
        }

        internal IFace2 MouthWall { get; }
        internal IFace2 PilotWall { get; }

        internal string PilotEnd { get; }

        internal Anchor Mouth { get; }
        internal Anchor Bore { get; }
        internal double[] Floor { get; }
        internal double Depth { get; }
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
                if (rings.Length != 2 || !AdjacentFaces(outer.Entity).Any(face => IsPerpendicularPlane(face, outer.Axis))) continue;
                var shoulderRim = rings.FirstOrDefault(ring => !EquivalentValue(AxisDistance(outer.Axis, ring.Circle), 0));
                if (shoulderRim.Edge == null) continue;
                var depth = AxisDistance(outer.Axis, shoulderRim.Circle);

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
                            result.Add(new Counterbore(outer,inner,shoulderRim.Circle,depth,
                                ReadPilotEnd(outer,inner,face,pilot.Edge,pilot.Wall),wall,pilot.Wall));
                    }
                }
            }
        }
        geometry.Counterbores = result.ToArray();
        return geometry.Counterbores;
    }

    private static string ReadPilotEnd(Anchor mouth, Anchor bore, IFace2 floor, IEdge shoulder,IFace2 wall)
    {
        if (wall == null || floor.Normal is not double[] normal) return "";
        var rings = CircleEdges(wall).ToArray();
        if (rings.Length != 2) return "";
        var far = rings.FirstOrDefault(ring => !ReferenceEquals(ring.Edge, shoulder) &&
            SameAxis(bore.Axis, ring.Circle) && EquivalentValue(bore.Diameter, ring.Circle[6] * 2));
        if (far.Edge == null) return "";
        var end = AdjacentFaces(far.Edge).FirstOrDefault(face => !ReferenceEquals(face, wall));
        if (end == null) return "";
        var distance = AxisDistance(mouth.Axis, far.Circle);
        var termination = ReadEnd(end,bore.Axis,normal);
        if (termination == DrawingAnnotationRules.HoleEnd.Through) return " 通";
        return termination == DrawingAnnotationRules.HoleEnd.Unknown ? "" : " 深 " + Millimetres(distance) + " mm";
    }

    private static string RecessText(Counterbore h,int count,bool reverse,bool uniform) =>
        DrawingAnnotationRules.CounterboreCallout(count,h.Bore.Diameter,h.Mouth.Diameter,h.Depth,h.PilotEnd,reverse,uniform);

    private static bool MatchesRecessNote(string text,Counterbore h) =>
        DrawingAnnotationRules.RecessSymbol(text) && new[]{false,true}.Any(reverse=>
            System.Text.RegularExpressions.Regex.IsMatch(DrawingAnnotationRules.NoteText(text),
                @"(?:^|\d+-)"+System.Text.RegularExpressions.Regex.Escape(DrawingAnnotationRules.NoteText(RecessText(h,1,reverse,false)))+@"(?![\d.])"));

    private static string PilotText(Counterbore hole) => "底孔 ⌀" + Millimetres(hole.Bore.Diameter) +
        (hole.PilotEnd.Length == 0 ? " mm（通盲待核对）" : hole.PilotEnd);

    private static bool SameSectionSpec(Counterbore a,Counterbore b,double scale) =>
        a.PilotEnd==b.PilotEnd && EquivalentValue(a.Mouth.Diameter,b.Mouth.Diameter) &&
        EquivalentValue(a.Bore.Diameter,b.Bore.Diameter) && EquivalentValue(a.Depth,b.Depth) &&
        SameOpeningDirection(a,b) && HoleOpeningFace(a.Mouth) is IFace2 face && HoleOpeningFace(b.Mouth) is IFace2 other &&
        (ReferenceEquals(face,other) || DrawingAnnotationRules.SameSectionPlane(a.Mouth.Axis,b.Mouth.Axis,
            a.Mouth.X-b.Mouth.X,a.Mouth.Y-b.Mouth.Y,scale));

    private static IEnumerable<Counterbore> ReverseProfiles(ViewGeometry geometry) =>
        geometry.Profiles.Values.Where(p=>p?.Reverse!=null).Select(p=>p.Reverse.Value);

    // 同面同规格且剖视大、小径均带正确组数时，复用该组已验证的剖切。不同台肩或不同面逐孔验证。
    private bool GroupSection(ViewGeometry geometry,Counterbore[] holes,Counterbore hole,IView[] sections)
    {
        if (sections.Length==0) return false;
        var group=holes.Where(h=>SameSectionSpec(h,hole,geometry.Scale)).ToArray();
        foreach (var view in sections)
        {
            if (!audit.TrySection(view,out var cut)) continue;
            if (SectionExpressesCounterbore(geometry,cut,view,hole)) return true;
            if (group.Length<2) continue;
            if (group.Any(other=>SectionExpressesCounterbore(geometry,cut,view,other,out var quantity) &&
                quantity==group.Length)) return true;
        }
        return false;
    }

    private void CheckExistingCounterbores(ViewGeometry geometry, IView[] views, string sheet, List<string> findings)
    {
        var holes = VerifiedCounterbores(geometry);
        if (holes.Length == 0) return;
        var notes = audit.Notes(geometry.View).Where(n=>n.GetAnnotation() is IAnnotation a &&
                !audit.Dangling(a) && a.Visible!=(int)swAnnotationVisibilityState_e.swAnnotationHidden)
            .Select(n=>(Text:DrawingAnnotationRules.NoteText(n.GetText()),
                Refs:((IAnnotation)n.GetAnnotation()).GetAttachedEntities3() as object[] ?? Array.Empty<object>()))
            .Concat(RecessDimensions(geometry)).ToArray();
        var grouped=new HashSet<object>();
        foreach(var note in notes.Where(n=>DrawingAnnotationRules.RecessSymbol(n.Text)))
        {
            var seed=holes.FirstOrDefault(h=>note.Refs.Contains(h.Mouth.Entity));
            if(seed.Mouth.Entity==null || seed.PilotEnd.Length==0 || SharedPilotWall(seed)!=null) continue;
            var group=holes.Where(h=>SameSectionSpec(seed,h,geometry.Scale)).ToArray();
            if(group.Length<2 || !new[]{false,true}.Any(uniform=>note.Text==
                DrawingAnnotationRules.NoteText(RecessText(seed,group.Length,false,uniform)))) continue;
            foreach(var item in group) grouped.Add(item.Mouth.Entity);
        }
        foreach (var hole in holes.Where(h=>!grouped.Contains(h.Mouth.Entity)))
        {
            var rims = new[] { hole.Mouth, hole.Bore };
            if (geometry.OriginalDimensions.Any(dim => dim.IsHoleCallout() && RefersToHole(dim, rims))) continue;
            var located=notes.Where(n=>rims.Any(r=>n.Refs.Contains(r.Entity))).Select(n=>n.Text).ToArray();
            if(SharedPilotWall(hole,out var back)!=null)
            {
                if(located.Contains(DrawingAnnotationRules.NoteText(PairedText(hole,back)))) continue;
            }
            else if (hole.PilotEnd.Length>0 && located.Any(text=>MatchesRecessNote(text,hole))) continue;
            var pilot = located.Any(text => text.Contains(PilotText(hole)) && hole.PilotEnd.Length > 0);
            if (pilot && located.Any(text => text.Contains("沉孔 ⌀" + Millimetres(hole.Mouth.Diameter) + " 深 " + Millimetres(hole.Depth)))) continue;
            if (GroupSection(geometry,holes,hole,views)) continue;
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

    private bool SectionExpressesCounterbore(ViewGeometry parent,IDrSection cut,IView section,Counterbore hole,out int quantity)
    {
        quantity=0;
        if (!CutPasses(parent.View,cut,hole.Mouth.Axis)) return false;
        var shared=SharedPilotWall(hole)!=null;
        return HasSectionSizes(section,audit?.Dimensions(section) ?? Dimensions(section).ToArray(),
            hole.Mouth.Axis,hole.Floor,hole.Bore.Diameter,hole.Depth,shared,out quantity);
    }

    // 两个孔端之间必须存在同一个圆柱壁且另一侧是台肩，分别核对两端面的实测深度。
    // 双端沉孔必须沿同一孔壁追到另一侧台肩和外端面。先验证引线成功，才允许省去背面图和专用剖视。
    private readonly List<Counterbore> compactRecesses=new();
    private static string PairedText(Counterbore h,Counterbore back) =>
        DrawingAnnotationRules.DoubleRecess(h.Bore.Diameter,h.Mouth.Diameter,h.Depth,back.Mouth.Diameter,back.Depth);

    private bool CoveredBack(ViewGeometry front,Opening opening)
    {
        if(opening.Slot) return false;
        if(audit==null) return compactRecesses.Any(h=>DrawingAnnotationRules.SameOpening(h.Mouth.Axis,opening.Circle));
        foreach(var h in VerifiedCounterbores(front))
            if(SharedPilotWall(h,out var back)!=null && DrawingAnnotationRules.SameOpening(back.Mouth.Axis,opening.Circle) &&
                RecessDimensions(front).Any(n=>n.Text==DrawingAnnotationRules.NoteText(PairedText(h,back)) &&
                    n.Refs.Contains(h.Mouth.Entity))) return true;
        return false;
    }

    private void PrepareDoubleRecess(ViewGeometry front)
    {
        if(FindMainCircle(front) is not Anchor axis || !ExteriorCylinderRim(axis)) return;
        var row=0;
        foreach(var h in VerifiedCounterbores(front).Where(h=>SameAxis(axis.Axis,h.Mouth.Axis)))
        {
            if(HasQualifiedHoleDimension(front,h.Mouth,h.Bore) || SharedPilotWall(h,out var back)==null) continue;
            var text=PairedText(h,back);
            var y=h.Mouth.Y+(++row)*Offset;
            var x=front.Bounds.Right+Offset;
            if(!CanPlace(x,y)) x=front.Bounds.Left-Offset;
            if(!TryRecessDiameter(front,h.Mouth,text,x,y)) continue;
            compactRecesses.Add(h);
            compactRecesses.Add(back);
            HidePlainCounterboreDiameters(front,new[]{h.Mouth,h.Bore});
        }
    }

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
                hole.Bore,shoulder.Circle,AxisDistance(mouth.Circle,shoulder.Circle)," 通");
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
                    ? candidates.Where(other=>SameSectionSpec(hole,other,geometry.Scale)).ToArray()
                    : Array.Empty<Counterbore>();
                if(verifiedGroup.Length!=quantity || quantity<2 || !verifiedGroup.Contains(hole))
                    verifiedGroup=new[]{hole};
                foreach(var item in verifiedGroup)
                {
                    var feature=CounterboreOwner(geometry,item);
                    if(feature!=null) audit.SectionMachining.Add((model.GetPathName(),geometry.View.ReferencedConfiguration,feature));
                    else if(item.MouthWall!=null && item.PilotWall!=null)
                        audit.SectionBoreWalls.Add((model.GetPathName(),geometry.View.ReferencedConfiguration,item.MouthWall,item.PilotWall));
                }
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
        var handled = new List<Counterbore>(compactRecesses);
        var sections=SheetModelViews((IDrawingDoc)document).Where(v=>v.GetSection()!=null).ToList();
        var pilots=new HashSet<IFace2>();
        foreach (var geometry in views)
        {
            var holes = VerifiedCounterbores(geometry).Concat(geometry.ReverseCuts).Where(hole => !handled.Any(previous => SameCounterbore(hole, previous)))
                .OrderByDescending(hole => hole.Mouth.X).ThenByDescending(hole => hole.Mouth.Y).ToArray();
            if (holes.Length==0) continue;
            var axis=FindMainCircle(geometry);
            var shaft=axis.HasValue && ExteriorCylinderRim(axis.Value);
            var mouths=holes.Select(h=>(h.Mouth.X,h.Mouth.Y,h.Mouth.Diameter,h.Bore.Diameter,h.Depth))
                .Concat(geometry.Circles.Where(c=>!CounterboreCircle(geometry,c) && geometry.OpeningFor(c).Wall!=null)
                    .Select(c=>(c.X,c.Y,c.Diameter,0d,0d))).ToArray();
            var ranges=holes.ToDictionary(h=>h.Mouth.Entity,h=>
                DrawingAnnotationRules.CommonCut(h.Mouth.X,h.Mouth.Y,geometry.Scale,mouths));
            var used = new HashSet<object>();
            var row = 0;
            foreach (var hole in holes.OrderByDescending(h=>ranges[h.Mouth.Entity].Types)
                .ThenByDescending(h=>ranges[h.Mouth.Entity].Count)
                .ThenBy(h=>ranges[h.Mouth.Entity].Vertical))
            {
                if (!used.Add(hole.Mouth.Entity)) continue;
                bool Reverse(Counterbore item) => geometry.ReverseCuts.Any(c=>ReferenceEquals(c.Mouth.Entity,item.Mouth.Entity));
                var reverse = Reverse(hole);
                if (!reverse && (HasWrittenHoleQuantity(geometry, new[] { hole.Mouth, hole.Bore }) ||
                    geometry.OriginalDimensions.Any(d => d.IsHoleCallout() && RefersToHole(d, new[] { hole.Mouth, hole.Bore }))))
                {
                    handled.Add(hole);
                    continue;
                }
                if (hole.PilotEnd.Length == 0) findings.Add(geometry.View.GetName2() + " · R02 底孔终止面未核实，请复核通盲或深度。");
                var pilotWall=SharedPilotWall(hole);
                var canGroup = pilotWall==null && hole.PilotEnd.Length > 0 && !HasQualifiedHoleDimension(geometry, hole.Mouth, hole.Bore);
                var group = holes.Where(other => canGroup && !ReferenceEquals(other.Mouth.Entity, hole.Mouth.Entity) &&
                    !used.Contains(other.Mouth.Entity) && reverse==Reverse(other) &&
                    (reverse || !HasWrittenHoleQuantity(geometry, new[] { other.Mouth, other.Bore })) &&
                    SameSectionSpec(hole,other,geometry.Scale) && !HasQualifiedHoleDimension(geometry, other.Mouth, other.Bore)).ToArray();
                group = new[] { hole }.Concat(group).ToArray();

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
                var shared=pilotWall!=null && pilots.Contains(pilotWall);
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
                    if (!AddCounterboreSectionDimensions(geometry,shape,hole,group.Length,shared,out var visible))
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
                    if(!reverse) return TryAnnotateCounterbore(geometry,hole,group,row++);
                    if(!canGroup) return false;
                    var pilot=hole.Bore;
                    var text=RecessText(hole,group.Length,true,BoltPattern(geometry,group.Select(h=>h.Bore).ToArray(),out _,out _));
                    var written=recessProof.Any(p=>p.View==geometry.View.GetName2() &&
                        group.Any(g=>DrawingAnnotationRules.SameOpening(p.Axis,g.Bore.Axis)) &&
                        p.Text==DrawingAnnotationRules.NoteText(text)) ||
                        TryRecessDiameter(geometry,pilot,text,geometry.Bounds.Right+Offset,pilot.Y+Offset,reverse:true);
                    if(written) HidePlainCounterboreDiameters(geometry,group.Select(g=>g.Bore).ToArray());
                    return written;
                }
                // 盲底、反面跨规格共剖先核实内部结构。无可用剖面时仍保留原生合注。
                var complex=DrawingAnnotationRules.RequireBoreSection(shared,reverse,
                    ranges[hole.Mouth.Entity].Types,hole.PilotEnd.Contains("深"));
                var direct=!sectioned && !expressed && canGroup && !complex &&
                    DrawingAnnotationRules.SimpleRecessGroup(pilotWall!=null,hole.PilotEnd.Length>0,
                        hole.Mouth.Diameter,hole.Bore.Diameter,hole.Depth,group.Length) &&
                    DrawingAnnotationRules.PreferRecessNote(false,true,true,WriteMouth());
                if (!sectioned && !expressed && !direct)
                {
                    IView added=null;
                    sectioned=TryPartialSection(geometry,hole.Mouth,section=>
                    {
                        added=section.View;
                        if (section.View.GetSection() is not IDrSection line || !CutPasses(geometry.View,line,hole.Mouth.Axis) ||
                            !AddCounterboreSectionDimensions(geometry,section,hole,group.Length,false,out _)) return false;
                        GroupAxes(section,line);
                        return true;
                    },ranges[hole.Mouth.Entity],shaft && SameAxis(axis.Value.Axis,hole.Mouth.Axis));
                    if (sectioned) sections.Add(added);
                }
                if (sectioned && pilotWall!=null) pilots.Add(pilotWall);
                // 已有剖视保留关联尺寸。反面底孔未能合注时仍需剖视，不能以文字猜测终止面。
                var annotated=direct || (!reverse || !sectioned) && WriteMouth();
                if(sectioned && !reverse && !annotated)
                    findings.Add(geometry.View.GetName2()+" · 沉孔规格未关联，请核对剖面和孔位。");
                if (sectioned || annotated)
                {
                    if (!sectioned && !direct) findings.Add(geometry.View.GetName2() + " · " + DrawingAnnotationRules.CounterboreFallbackFinding);
                    if (!reverse) HidePlainCounterboreDiameters(geometry, group.Select(item => item.Mouth).ToArray());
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

    // 只把数量、底孔和深度等写入前后缀。保留 SOLIDWORKS 直径测量值及模型关联。
    private readonly List<(string View,double[] Axis,string Text)> recessProof=new();

    private bool TryRecessDiameter(ViewGeometry view,Anchor rim,string text,double x,double y,bool reverse=false)
    {
        var parts=DrawingAnnotationRules.RecessParts(text,rim.Diameter,reverse);
        if(parts.Prefix.Length==0 || rim.Axis==null || !(view.Scale>0) ||
            document.GetUserPreferenceIntegerValue((int)swUserPreferenceIntegerValue_e.swUnitsLinear)!=(int)swLengthUnit_e.swMM)
            return false;
        // 优先从孔口斜向引至下方留白处。沿用尺寸排版的文字框、图框和引线避让。
        var halfWidth=Math.Max(Offset,text.Sum(c=>c>255?1d:.64)*.0035/2);
        var box=view.Bounds;
        var right=rim.X>=box.X;
        var lateral=right?box.Right+halfWidth+Offset:box.Left-halfWidth-Offset;
        var low=box.Bottom-2*Offset;
        var high=box.Top+2*Offset;
        var other=right?box.Left-halfWidth-Offset:box.Right+halfWidth+Offset;
        var choices=new[]{(X:lateral,Y:low),(X:lateral,Y:high),(X:x,Y:y),
            (X:other,Y:low),(X:other,Y:high),(X:lateral,Y:rim.Y+Offset),(X:lateral,Y:rim.Y-Offset),
            (X:rim.X-halfWidth,Y:low),(X:rim.X+halfWidth,Y:high),
            (X:rim.X+(right?1:-1)*halfWidth,Y:low),(X:rim.X+(right?1:-1)*halfWidth,Y:high)};
        var labels=Dimensions(view.View).Select(d=>DrawingDimensionLabel.Read(view.View,d,d.GetAnnotation() as IAnnotation))
            .Where(l=>l!=null).ToArray();
        var target=(from point in choices
            let area=new DrawingBounds(point.X-halfWidth,point.Y-Offset/2,point.X+halfWidth,point.Y+Offset/2)
            where page.Contains(area,0) && (!title.Valid || !title.Intersects(area,0)) && !area.Intersects(box,0) &&
                (view.Neighbours==null || !view.Neighbours.Any(b=>area.Intersects(b,0)))
            orderby labels.Sum(l=>l.RouteInterference(rim.X,rim.Y,point.X,point.Y,area)),
                Math.Abs(point.X-rim.X)+Math.Abs(point.Y-rim.Y)
            select point).FirstOrDefault();
        if(target==default) return false;
        var prepared=false;
        void Prepare(IDisplayDimension d)
        {
            try
            {
                d.DisplayAsLinear=false;
                d.LeaderVisibility=(int)swLeaderLineVisibility_e.swLeaderLineBoth;
                d.SetSecondArrow(false,DrawingAnnotationRules.TwoDiameterArrows);
                d.SetBrokenLeader2(false,(int)swDisplayDimensionLeaderText_e.swBrokenLeaderHorizontalText);
                d.SetText(TextPrefix,parts.Prefix);
                d.SetText(TextSuffix,parts.Suffix);
                prepared=!d.DisplayAsLinear && !d.GetOverride() && d.ShowDimensionValue &&
                    d.LeaderVisibility==(int)swLeaderLineVisibility_e.swLeaderLineBoth &&
                    d.GetText(TextPrefix)==parts.Prefix && d.GetText(TextSuffix)?.Trim()==parts.Suffix.Trim() &&
                    RefersToHole(d,new[]{rim});
            }
            catch(COMException ex) { RecordNativeAnnotation("沉孔双箭头",view.View,ex); }
        }
        if(!TryCreate(view,rim.Entity,null,rim.Diameter,swDimensionType_e.swDiameterDimension,
            ()=>document.AddDiameterDimension2(target.X,target.Y,0) as IDisplayDimension,
            prepare:Prepare,verify:_=>prepared)) return false;
        recessProof.Add((view.View.GetName2(),rim.Axis,DrawingAnnotationRules.NoteText(text)));
        return true;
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
            yield return (DrawingAnnotationRules.NoteText(audit.Prefix(d)+Millimetres(audit.Value(d))+audit.Suffix(d)),refs);
        }
    }

    private void VerifyRecessDimensions(DrawingReadback saved,List<string> findings)
    {
        if(recessProof.Count==0) return;
        var views=saved.Views.ToLookup(v=>v.GetName2());
        foreach(var expected in recessProof)
        {
            var matching=views[expected.View].Any(v=>saved.Dimensions(v).Any(d=>
                saved.Kind(d)==swDimensionType_e.swDiameterDimension &&
                DrawingAnnotationRules.RecessSymbol(saved.Prefix(d)+d.GetText(TextSuffix)) &&
                saved.Annotation(d) is IAnnotation a && !saved.Dangling(a) &&
                a.Visible!=(int)swAnnotationVisibilityState_e.swAnnotationHidden &&
                !d.GetOverride() && d.ShowDimensionValue && !d.DisplayAsLinear &&
                RecessDimensionText(d,saved.Value(d))==expected.Text && DetailRefersTo(a,expected.Axis)));
            if(!matching) findings.Add(expected.View+" · 重开后未核实沉孔直径关联及深度，请核对 "+expected.Text+"。");
        }
    }

    private bool TryAnnotateCounterbore(ViewGeometry geometry, Counterbore hole, Counterbore[] group, int row)
    {
        var x = geometry.Bounds.Right + Offset;
        var y = hole.Mouth.Y + Offset - row * Offset;
        if(geometry.View==tableParent && group.Length>1)
        {
            hole=group.OrderBy(h=>h.Mouth.Y).ThenBy(h=>h.Mouth.X).First();
            x=geometry.Bounds.Left+Offset;
            y=geometry.Bounds.Bottom-3*Offset;
        }
        if (!CanPlace(x, y)) x = geometry.Bounds.Left - Offset;
        var uniform=group.Length>=3 && BoltPattern(geometry,group.Select(h=>h.Mouth).ToArray(),out _,out _);
        return TryRecessDiameter(geometry,hole.Mouth,RecessText(hole,group.Length,false,uniform),x,y);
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
        double? center=null,double diameter=0,double scale=0)
    {
        double[] pos;
        double[][] lines;
        if (audit!=null && audit.Witnesses.TryGetValue(d,out var captured))
            (pos,lines)=captured;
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
        return DrawingAnnotationRules.SectionContacts(lines,horizontal,first,last,contact,WitnessGap(),EntityTolerance);
    }

    private bool AddCounterboreSectionDimensions(ViewGeometry parent, ViewGeometry section, Counterbore hole, int quantity,
        bool shared,out bool visible)
    {
        visible=false;
        if (!AxialProjection(section.View,hole.Mouth.Axis,out var horizontal,out var center)) return false;
        var along=horizontal ? 0 : 1;
        var across=1-along;
        var radius = hole.Mouth.Diameter / 2;
        var mouth = hole.Mouth.Axis;
        var projectedMouth = ProjectSectionRim(parent, section, mouth, radius,horizontal);
        var projectedFloor = ProjectSectionRim(parent, section, hole.Floor, radius,horizontal);
        var walls = section.Lines.Select(line => (Line: line, Edge: line.Entity as IEdge)).Where(item => item.Edge != null)
            .Select(item => (item.Line, Opening: SectionRimVertex(item.Line, item.Edge, mouth, radius, projectedMouth),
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
        var high=(horizontal ? section.Bounds.Right : section.Bounds.Top)+offset;
        var low=(horizontal ? section.Bounds.Left : section.Bounds.Bottom)-offset;
        var prefix=DrawingAnnotationRules.SectionDiameterPrefix(quantity);
        var pending=new List<IDisplayDimension>();
        bool Diameter(IVertex a,IVertex b,double size,double position,bool pilot)
        {
            var x=horizontal ? position : center;
            var y=horizontal ? center : position;
            var type=horizontal ? swDimensionType_e.swVertLinearDimension : swDimensionType_e.swHorLinearDimension;
            return CanPlace(x,y) && TryCreate(section,a,b,size,type,
                ()=>(horizontal ? document.AddVerticalDimension2(x,y,0) : document.AddHorizontalDimension2(x,y,0)) as IDisplayDimension,
                prepare:d=>{
                    d.SetText(TextPrefix,prefix);
                    if (pilot && hole.PilotEnd.Length>0) d.SetText(TextSuffix,DrawingAnnotationRules.NativeNote(hole.PilotEnd));
                },verify:d=>d.GetText(TextPrefix)==prefix && d.GetAnnotation() is IAnnotation a1 &&
                    a1.GetAttachedEntityCount3()>=2 && SectionWitness(d,!horizontal,center-size*section.Scale/2,
                        center+size*section.Scale/2,pilot?shoulder:opening,center,size,section.Scale),accepted:pending.Add);
        }
        var committed=false;
        try
        {
            var towardHigh=center>(horizontal ? section.Bounds.Y : section.Bounds.X);
            if (!Diameter(walls[0].Opening,walls[1].Opening,hole.Mouth.Diameter,positive ? high : low,false) ||
                !shared && !Diameter(inner[0].Vertex,inner[inner.Length-1].Vertex,hole.Bore.Diameter,positive ? low : high,true) ||
                !AddLinear(section,walls[0].Opening,walls[0].Shoulder,hole.Depth,horizontal,
                    (towardHigh==horizontal ? offset : -offset),fromDatum:true,midpoint:(opening+shoulder)/2,
                    verify:d=>SectionWitness(d,horizontal,opening,shoulder,walls[0].Line.Start[across]))) return false;
            committed=true;
        }
        finally
        {
            // 在复用的剖面上，仅撤回本次没有配齐深度和两级直径的新增尺寸。
            if (!committed) foreach (var d in pending) HideDimension(d);
        }
        var owner=CounterboreOwner(parent,hole);
        sectionHoles.Add((section.View.GetName2(),hole.Mouth.Axis,hole.Floor,hole.Bore.Diameter,hole.Depth,shared,
            (parent.View.ReferencedDocument as IModelDoc2)?.GetPathName(), parent.View.ReferencedConfiguration,owner));
        return true;
    }

    private readonly List<(string Name,double[] Mouth,double[] Floor,double Pilot,double Depth,bool Shared,
        string Path,string Config,string Feature)> sectionHoles=new();

    private bool HasSectionSizes(IView section,IEnumerable<IDisplayDimension> source,double[] mouth,double[] floor,
        double pilot,double depth,bool shared) => HasSectionSizes(section,source,mouth,floor,pilot,depth,shared,out _);

    private bool HasSectionSizes(IView section,IEnumerable<IDisplayDimension> source,double[] mouth,double[] floor,
        double pilot,double depth,bool shared,out int quantity)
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
        var a=false;
        var b=false;
        var hasDepth=false;
        var outsideCount=0;
        var pilotCount=0;
        foreach (var d in source)
        {
            var label=audit==null ? d.GetAnnotation() as IAnnotation : audit.Annotation(d);
            if(label==null || label.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden ||
                (audit?.Overridden(d) ?? d.GetOverride()) || (audit?.Dangling(label) ?? label.IsDangling())) continue;
            var value=ReadValue(d);
            var prefix=audit?.Prefix(d) ?? d.GetText(TextPrefix) ?? "";
            var kind=audit?.Kind(d) ?? (swDimensionType_e)d.Type2;
            var diameter=kind==swDimensionType_e.swDiameterDimension || DrawingAnnotationRules.DiameterPrefix(prefix);
            if (diameter ? !EquivalentValue(value,major) && !EquivalentValue(value,pilot) :
                !EquivalentValue(value,depth) || !FitsDimensionType(d,horizontal ? swDimensionType_e.swHorLinearDimension :
                    swDimensionType_e.swVertLinearDimension)) continue;
            // 多孔同径或两端同深时，不能仅靠数值相同认作本孔。附着点必须落在本段孔壁上。
            var attachments=audit==null ? label.GetAttachedEntities3() as object[] ?? Array.Empty<object>() : audit.Attached(label);
            if(attachments.Length<2) continue;
            var vertices=attachments.OfType<IVertex>().Select(v=>v.GetPoint() as double[]).Where(p=>p!=null).ToArray();
            var pos=audit==null ? label.GetPosition() as double[] : audit.Position(d);
            if(vertices.Length!=2 || pos?.Length<2 || pos==null) continue;
            bool OnRim(double[] point,double[] rim,double size) => MatchesRimPoint(point,rim,size/2);
            if (!diameter)
            {
                hasDepth|=vertices.Any(v=>OnRim(v,mouth,major)) && vertices.Any(v=>OnRim(v,floor,major)) &&
                    (SectionWitness(d,horizontal,opening,shoulder,center-major*scale/2) ||
                     SectionWitness(d,horizontal,opening,shoulder,center+major*scale/2));
                continue;
            }
            if (EquivalentValue(value,major) && vertices.All(v=>OnRim(v,mouth,major)) &&
                (pos[along]-opening)*(opening-shoulder)>0 &&
                SectionWitness(d,!horizontal,center-major*scale/2,center+major*scale/2,opening,center,major,scale))
            {
                a=true;
                outsideCount=DrawingAnnotationRules.SectionQuantity(outsideCount,prefix);
            }
            if (EquivalentValue(value,pilot) && vertices.All(v=>OnRim(v,floor,pilot) || shared &&
                MatchesAxialRadius(v,mouth,pilot/2)) &&
                (shared || (pos[along]-shoulder)*(opening-shoulder)<0) &&
                SectionWitness(d,!horizontal,center-pilot*scale/2,center+pilot*scale/2,shoulder,center,pilot,scale))
            {
                b=true;
                pilotCount=DrawingAnnotationRules.SectionQuantity(pilotCount,prefix);
            }
        }
        if(a && b && hasDepth && outsideCount==pilotCount && outsideCount>1) quantity=outsideCount;
        if (!a || !b || !hasDepth) PluginDiagnosticLog.Record("工程图沉孔引用",section.GetName2()+
            " · 大孔 "+a+" · 小孔 "+b+" · 深度 "+hasDepth+" · 孔口 "+string.Join(",",mouth)+" · 台肩 "+string.Join(",",floor));
        return a && b && hasDepth;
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
            if (cut==null || cut.GetSection() is not IDrSection line || line.GetView() is not IView source ||
                !CutPasses(source,line,item.Mouth) ||
                !HasSectionSizes(cut,saved.Dimensions(cut),item.Mouth,item.Floor,item.Pilot,item.Depth,item.Shared))
                findings.Add(item.Name+" · HS03/HS04 请核对剖切线、两端孔径和本端台肩深度。");
            else if (item.Feature!=null && cut.GetSection() is IDrSection section && section.GetView() is IView parent &&
                (parent.ReferencedDocument as IModelDoc2)?.GetPathName()==item.Path && parent.ReferencedConfiguration==item.Config)
                saved.SectionMachining.Add((item.Path,item.Config,item.Feature));
        }
    }

    private bool InsertVerifiedHoleNote(ViewGeometry geometry, Anchor mouth, string text, double x, double y)
    {
        if(string.IsNullOrWhiteSpace(text)) return false;
        document.ClearSelection2(true);
        try
        {
            if (!geometry.View.SelectEntity(mouth.Entity, false) || document.InsertNote(DrawingAnnotationRules.NativeNote(text)) is not INote note) return false;
            var annotation = note.GetAnnotation() as IAnnotation;
            if (annotation != null && annotation.SetPosition2(x, y, 0) &&
                annotation.GetAttachedEntityCount3() > 0 && !annotation.IsDangling() &&
                (!DrawingAnnotationRules.RecessSymbol(text) ||
                    DrawingAnnotationRules.NoteText(note.GetText())==DrawingAnnotationRules.NoteText(text) &&
                    annotation.GetAttachedEntities3() is object[] refs && (refs.Contains(mouth.Entity) ||
                        DetailRefersTo(annotation,mouth.Axis))))
            {
                verifiedHoleNotes.Add(DrawingAnnotationRules.NoteText(note.GetText()));
                return true;
            }
            document.ClearSelection2(true);
            if (annotation == null || !annotation.Select3(false, null) || !document.Extension.DeleteSelection2(0))
                throw new DrawingToolException("未能撤除未关联的孔标注，草稿未保存。");
            return false;
        }
        catch (COMException error)
        {
            RecordNativeAnnotation("沉孔", geometry.View, error);
            return false;
        }
        finally { document.ClearSelection2(true); }
    }

    internal void VerifyHoleNotes(DrawingReadback saved,List<string> findings)
    {
        VerifyRecessDimensions(saved,findings);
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
        SameAxis(first.Mouth.Axis, second.Mouth.Axis) && EquivalentValue(AxisDistance(first.Mouth.Axis, second.Mouth.Axis), 0) &&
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

    private static IEnumerable<(IEdge Edge, double[] Circle)> CircleEdges(IFace2 face,bool requireWhole)
    {
        foreach (var edge in (face.GetEdges() as object[] ?? Array.Empty<object>()).OfType<IEdge>())
            if (edge.GetCurve() is ICurve curve && curve.IsCircle() &&
                curve.CircleParams is double[] circle && circle.Length >= 7 && edge.GetCurveParams3() is ICurveParamData range &&
                (!requireWhole || Math.Abs(range.UMaxValue - range.UMinValue) >= 6.2))
                yield return (edge, circle);
    }

    private static bool IsInternalCylinder(IFace2 face, double[] axis, double diameter) =>
        face.FaceInSurfaceSense() && face.GetSurface() is ISurface surface && surface.IsCylinder() &&
        surface.CylinderParams is double[] wall && SameAxis(axis, wall) && EquivalentValue(wall[6] * 2, diameter);

    private static bool IsPerpendicularPlane(IFace2 face, double[] axis) =>
        (face.GetSurface() as ISurface)?.IsPlane() == true && face.Normal is double[] normal && normal.Length == 3 &&
            Math.Abs(normal[0] * axis[3] + normal[1] * axis[4] + normal[2] * axis[5]) > 0.9999;
}
