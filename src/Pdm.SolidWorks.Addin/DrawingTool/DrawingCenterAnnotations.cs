using System;
using System.Collections.Generic;
using System.Linq;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace Upton.Pdm.SolidWorks.Drawing;

internal sealed partial class DrawingDimensioner
{
    private static IEnumerable<ICenterMark> CenterMarks(IView view)
    {
        for (ICenterMark mark = view.GetFirstCenterMark(); mark != null; mark = mark.GetNext())
            yield return mark;
    }

    private double? documentAxisExtension;
    private double CenterlineExtension(double span)
    {
        if(!documentAxisExtension.HasValue)
        {
            try
            {
                var value=document.Extension.GetUserPreferenceDouble((int)swUserPreferenceDoubleValue_e.swDetailingCenterlineExtension,0);
                documentAxisExtension=value>=0 && !double.IsInfinity(value)?value:-1;
            }
            catch(System.Runtime.InteropServices.COMException e)
            {
                PluginDiagnosticLog.Record("中心线伸出长度",e.ToString());
                documentAxisExtension=-1;
            }
        }
        return documentAxisExtension.Value>=0 ? documentAxisExtension.Value : DrawingAnnotationRules.AxisExtension(span);
    }

    private bool InsertFullViewCenterline(ViewGeometry geometry, bool horizontal, double position)
    {
        var body = geometry.Bounds.Inset(viewBorder);
        if (!body.Valid || audit!=null || DrawingSheetLayout.Isometric(geometry.View)) return false;
        var length = horizontal ? body.Width : body.Height;
        // 优先采用同一视图两条完整、等距的实体边。短台肩不作为整根轴的引用。
        var i=horizontal?0:1;
        var lo=horizontal?body.Left:body.Bottom;
        var hi=horizontal?body.Right:body.Top;
        var sides=geometry.Lines.Where(e=>e.Entity is IEdge && e.Aligned(horizontal) &&
            Close(Math.Min(e.Start[i],e.End[i]),lo) && Close(Math.Max(e.Start[i],e.End[i]),hi))
            .OrderBy(e=>e.Start[1-i]).ToArray();
        if(sides.Length>=2 && sides[0].Start[1-i]<position-EntityTolerance &&
            Close((sides[0].Start[1-i]+sides.Last().Start[1-i])/2,position) &&
            InsertCenterline((IDrawingDoc)document,geometry.View,sides[0].Entity,sides.Last().Entity))
            return true; // 已插入时不叠加第二条轴线，调用方按实际端点复核。
        if (geometry.View.GetSketch() is not ISketch sketch || sketch.ModelToSketchTransform == null) return false;
        var extension = CenterlineExtension(length);
        var x1 = horizontal ? body.Left - extension : position;
        var x2 = horizontal ? body.Right + extension : position;
        var y1 = horizontal ? position : body.Bottom - extension;
        var y2 = horizontal ? position : body.Top + extension;
        if (!CanPlace(x1, y1) || !CanPlace(x2, y2)) return false;
        var from = Project(new[] { x1, y1, 0d }, null, sketch.ModelToSketchTransform);
        var to = Project(new[] { x2, y2, 0d }, null, sketch.ModelToSketchTransform);
        if (from == null || to == null) return false;
        var drawing = (IDrawingDoc)document;
        var sheet = drawing.GetCurrentSheet() as ISheet;
        try
        {
            if (!DrawingSheetLayout.ActivateForPlacement(drawing,geometry.View)) return false;
            document.ClearSelection2(true);
            var manager = document.SketchManager;
            var restore = manager.AddToDB;
            manager.AddToDB = true;
            try { return manager.CreateCenterLine(from[0], from[1], 0, to[0], to[1], 0) != null; }
            finally { manager.AddToDB = restore; }
        }
        catch (System.Runtime.InteropServices.COMException error)
        {
            RecordNativeAnnotation("贯穿中心线", geometry.View, error);
            return false;
        }
        finally
        {
            document.ClearSelection2(true);
            if (sheet != null) drawing.ActivateView(sheet.GetName());
        }
    }

    // 核对草图构造中心线和原生中心线的纸面端点。仅判断中心线的数量会把局部孔轴误认为整根轴线。
    private bool HasFullAxis(IView view, bool horizontal, double center) =>
        FullAxisEntity(view,horizontal,center)!=null;

    private object FullAxisEntity(IView view, bool horizontal, double center)
    {
        var outline = DrawingBounds.Read(view).Inset(viewBorder);
        if (!outline.Valid) return null;
        return AxisOverSpan(view,horizontal,center,horizontal?outline.Left:outline.Bottom,horizontal?outline.Right:outline.Top);
    }

    private object AxisOverSpan(IView view,bool horizontal,double center,double low,double high) =>
        AxesOverSpan(view,horizontal,center,low,high).FirstOrDefault();

    private IEnumerable<object> AxesOverSpan(IView view,bool horizontal,double center,double low,double high,
        Func<double,double,double,double,bool> match=null)
    {
        bool Covers(double x1,double y1,double x2,double y2) => match!=null ? match(x1,y1,x2,y2) : horizontal
            ? DrawingAnnotationRules.FullCylinderAxis(low,high,x1,x2,y1,y2,center,EntityTolerance)
            : DrawingAnnotationRules.FullCylinderAxis(low,high,y1,y2,x1,x2,center,EntityTolerance);
        if (view.GetSketch() is ISketch sketch && sketch.GetSketchSegments() is object[] segments &&
            sketch.ModelToSketchTransform?.IInverse() is MathTransform transform)
        {
            foreach (var segment in segments.OfType<ISketchSegment>())
            {
                if (!segment.ConstructionGeometry || segment is not ISketchLine line ||
                    line.GetStartPoint2() is not ISketchPoint start || line.GetEndPoint2() is not ISketchPoint finish) continue;
                var a=Project(new[] {start.X,start.Y,0d},null,transform);
                var b=Project(new[] {finish.X,finish.Y,0d},null,transform);
                if (a!=null && b!=null && Covers(a[0],a[1],b[0],b[1])) yield return segment;
            }
        }
        if (view.GetCenterLineCount()<=0 || view.GetCenterLines() is not object[] lines) yield break;
        foreach (var line in lines.OfType<ICenterLine>())
        {
            if (line.GetAnnotation() is not IAnnotation an || an.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden ||
                an.IsDangling() || an.GetDisplayData() is not IDisplayData data) continue;
            var count=data.GetLineCount();
            for (var i=0;i<count;i++)
            {
                if (data.GetLineAtIndex3(i) is not double[] values || values.Length<10) continue;
                var k=values.Length-6;
                if (Covers(values[k],values[k+1],values[k+3],values[k+4])) { yield return an; break; }
            }
        }
    }

    private readonly Dictionary<string,double[]> axialViews = new();
    private static bool AxialProjection(IView view,double[] axis,out bool horizontal,out double center) =>
        DrawingAnnotationRules.AxialProjection(axis,view.ModelToViewTransform?.ArrayData as double[],out horizontal,out center);

    // 先找端面内的同心圆，再从轴向视图中真实的外圆柱边确认。端面被削扁或切成多边形时，
    // 这里仅产生轴线证据，不能将孔径或短轴直径当作整件的外形尺寸。
    private double[] CenteredBossAxis(ViewGeometry[] views, List<double[]> outside)
    {
        if (views.Length < 3) return null;
        foreach (var end in views)
        {
            var body = end.Bounds.Inset(end.Border);
            if (!body.Valid) continue;
            var centers = end.Circles.Where(c => Close(c.X,body.X) && Close(c.Y,body.Y)).ToArray();
            if (centers.Length == 0 && (outside == null || outside.Count < 2)) continue;
            var transform = end.View.ModelToViewTransform;
            if (transform?.ArrayData is not double[] matrix || matrix.Length < 9) continue;

            bool Supported(double[] axis)
            {
                if (axis == null || axis.Length < 7 ||
                    !DrawingAnnotationRules.TrueShape(axis[3]*matrix[2]+axis[4]*matrix[5]+axis[5]*matrix[8])) return false;
                var point = Project(axis,null,transform);
                if (point == null || !DrawingAnnotationRules.CenteredBossProfile(body.Width,body.Height,
                    2*axis[6]*end.Scale,point[0]-body.X,point[1]-body.Y)) return false;
                if (centers.Length > 0) return centers.Any(c => SameAxis(c.Axis,axis) &&
                    !EquivalentValue(c.Diameter,2*axis[6]));
                // 后台没有可见边时，必须有两种直径的同轴外圆柱，不能只看包围框或内孔。
                return outside.Any(other => SameAxis(other,axis) && !EquivalentValue(other[6],axis[6]));
            }

            if (outside != null)
            {
                var axis = outside.OrderByDescending(p => p[6]).FirstOrDefault(Supported);
                if (axis != null) return axis;
                continue;
            }
            foreach (var rim in views.Where(v => v != end).SelectMany(v => v.Rims).OrderByDescending(r => r.Diameter))
                if (Supported(rim.Axis) && ExteriorCylinderRim(rim)) return rim.Axis;

            // 圆柱的投影轮廓可能只有剪影而没有整圆边。只对端面为同轴多圈、无偏心孔的情况补查外圆柱。
            if (centers.Length != end.Circles.Count || !centers.Any(c => !EquivalentValue(c.Diameter,centers[0].Diameter))) continue;
            foreach (var face in SolidFaces(end.View).Take(EntityLimit))
                if (!face.FaceInSurfaceSense() && face.GetSurface() is ISurface surface && surface.IsCylinder() &&
                    surface.CylinderParams is double[] cylinder && Supported(cylinder)) return cylinder;
        }
        return null;
    }

    private void EnsureProfileAxis(ViewGeometry view, double[] axis, bool horizontal, double center, List<string> findings)
    {
        axialViews[view.View.GetName2()] = axis;
        if (HasFullAxis(view.View,horizontal,center)) return;
        if (!InsertFullViewCenterline(view,horizontal,center))
            InsertAxis((IDrawingDoc)document,view.View,axis);
        if (!HasFullAxis(view.View,horizontal,center))
            findings.Add(view.View.GetName2() + " · D178 未能核实贯穿全长的中心线，请核对轴线及两端。");
    }

    // D237 纯圆台没有圆柱母面，须用同一完整外锥的两端圆和纵向跨度共同确认。
    private static double[] FullConeAxis(ViewGeometry[] views)
    {
        foreach(var g in views.Where(v=>v.Scale>0 && v.Rims.Count>=2))
        {
            var body=g.Bounds.Inset(g.Border);
            foreach(var r in g.Rims.OrderByDescending(a=>a.Diameter))
            {
                if(Math.Min(Math.Abs(r.Diameter*g.Scale-body.Width),Math.Abs(r.Diameter*g.Scale-body.Height))>EntityTolerance ||
                    !AxialProjection(g.View,r.Axis,out var h,out var center) ||
                    !DrawingAnnotationRules.OverallCylinder(center,r.Diameter,g.Scale,h?body.Bottom:body.Left,h?body.Top:body.Right)) continue;
                foreach(var face in AdjacentFaces(r.Entity))
                {
                    if(face.FaceInSurfaceSense() || face.GetSurface() is not ISurface s || !s.IsCone() ||
                       face.GetFeature() is not IFeature f || f.GetTypeName2()=="Chamfer") continue;
                    if(CircleEdges(face).Any(c=>SameAxis(r.Axis,c.Circle) && c.Circle[6]<r.Diameter/2 &&
                       g.Rims.Any(t=>Equals(t.Entity,c.Edge)) &&
                       EquivalentValue(AxisDistance(r.Axis,c.Circle),(h?body.Width:body.Height)/g.Scale)))
                        return r.Axis;
                }
            }
        }
        return null;
    }

    // D177 端面不完整时，利用纵投影的整圆边和修剪圆弧反查外圆柱面。
    // 至少有两个不同轴向站位，并且实际外径须与其中一个纵投影的横向轮廓相符。
    private double[] LongitudinalSkinAxis(ViewGeometry[] views)
    {
        foreach(var g in views.Where(v=>v.Scale>0))
        {
            var box=g.Bounds.Inset(g.Border);
            if(!box.Valid) continue;
            var rims=g.Rims.Concat(g.EndArcs).Where(r=>r.Axis?.Length>=7).OrderByDescending(r=>r.Diameter).ToArray();
            foreach(var r in rims)
            {
                var size=r.Diameter*g.Scale;
                if(Math.Min(Math.Abs(size-box.Height),Math.Abs(size-box.Width))>EntityTolerance ||
                    !AxialProjection(g.View,r.Axis,out var h,out var center) ||
                    !DrawingAnnotationRules.OverallCylinder(center,r.Diameter,g.Scale,
                        h?box.Bottom:box.Left,h?box.Top:box.Right) || !ShaftRim(r)) continue;
                if(rims.Any(t=>SameAxis(r.Axis,t.Axis) &&
                    Math.Abs(Coordinate(t,h)-Coordinate(r,h))>EntityTolerance && ShaftRim(t))) return r.Axis;
            }
        }
        return null;
    }

    private static bool ShaftRim(Anchor rim) => rim.Entity is IEdge edge &&
        edge.GetTwoAdjacentFaces2() is object[] faces && faces.OfType<IFace2>().Any(f=>
            !f.FaceInSurfaceSense() && f.GetSurface() is ISurface surface && surface.IsCylinder() &&
            surface.CylinderParams is double[] axis && SameAxis(axis,rim.Axis) && EquivalentValue(2*axis[6],rim.Diameter));

    // D209 头部被削成多边形时，不能要求轴身直径与整幅投影等大。
    private double[] FacetedAxis(ViewGeometry[] views)
    {
        if (views.Length<2) return null;
        foreach (var end in views.Where(g=>g.Scale>0 && g.Circles.Count>0 &&
            g.Lines.Count(l=>!l.Aligned(true) && !l.Aligned(false))>=2))
        {
            var b=end.Bounds.Inset(end.Border);
            if (!b.Valid) continue;
            foreach (var circle in end.Circles.Where(r=>r.Axis?.Length>=7 && Close(b.X,r.X) && Close(b.Y,r.Y)))
            {
                var axis=circle.Axis;
                foreach (var profile in views.Where(g=>g!=end && g.Scale>0 &&
                    g.View.ReferencedConfiguration==end.View.ReferencedConfiguration &&
                    Equals(g.View.ReferencedDocument,end.View.ReferencedDocument)))
                {
                    if (!AxialProjection(profile.View,axis,out var h,out var center)) continue;
                    var box=profile.Bounds.Inset(profile.Border);
                    if (!Close(center,h?box.Y:box.X)) continue;
                    var walls=profile.Rims.Where(r=>SameAxis(axis,r.Axis) && ShaftRim(r)).ToArray();
                    if (walls.Any(r=>walls.Any(t=>!EquivalentValue(t.Diameter,r.Diameter) &&
                        Math.Abs(Coordinate(t,h)-Coordinate(r,h))>DrawingAnnotationRules.StationTolerance*profile.Scale)))
                        return axis;
                }
            }
        }
        return null;
    }

    // 生成与自检共用一份真实站位。只看同一零件配置的轴向视图，复开时不改图。
    private void ReviewShaftEnvelope(ViewGeometry[] views,double[] axis,List<string> findings)
    {
        if(views.Length==0 || axis?.Length<7 || axis==null || views[0].View.ReferencedDocument is not IPartDoc) return;
        var scope=views.Where(g=>g.Scale>0 && !Auxiliary(g.View) &&
            g.View.ReferencedConfiguration==views[0].View.ReferencedConfiguration &&
            Equals(g.View.ReferencedDocument,views[0].View.ReferencedDocument)).ToArray();
        var profiles=new List<(ViewGeometry G,bool H,double Center,Anchor[] Ends)>();
        foreach(var g in scope)
            if(AxialProjection(g.View,axis,out var along,out var center))
            {
                var ends=g.Rims.Concat(g.EndArcs).Where(r=>SameAxis(axis,r.Axis)).ToArray();
                if(ends.Length>0) profiles.Add((g,along,center,ends));
            }
        if(profiles.Count==0) return;
        // 先排除连杆端半圆和开口圆弧，再选轴件最大径。截平轴的两端不与直线相切。
        // 同一实体可能投影到多个视图。仅在本次几何核对中读取一次外圆面。
        var outerWalls=new Dictionary<object,IFace2>();
        IFace2 Wall(Anchor r)
        {
            if(outerWalls.TryGetValue(r.Entity,out var existing)) return existing;
            return outerWalls[r.Entity]=AdjacentFaces(r.Entity).FirstOrDefault(f=>!f.FaceInSurfaceSense() &&
                f.GetSurface() is ISurface s && s.IsCylinder() && s.CylinderParams is double[] c &&
                SameAxis(c,r.Axis) && EquivalentValue(2*c[6],r.Diameter));
        }
        var full=profiles.SelectMany(p=>p.G.Rims).Where(r=>SameAxis(axis,r.Axis) && Wall(r)!=null).ToArray();
        var endCaps=scope.SelectMany(g=>g.Arcs.Where(a=>a.TrueShape && SameAxis(a.Rim.Axis,axis) &&
            RoundedEnd(g,a))).ToArray();
        if(DrawingAnnotationRules.OpenEndOnly(full.Length!=0,endCaps.Length>0,
            endCaps.Any(a=>SameAxis(a.Rim.Axis,axis)))) return;
        var skins=profiles.SelectMany(p=>p.Ends).GroupBy(r=>r.Entity).Select(g=>g.First())
            .Where(r=>Wall(r)!=null).OrderByDescending(r=>r.Diameter).ToArray();
        var pureCone=skins.Length==0?FullConeAxis(scope):null;
        if(skins.Length==0 && (pureCone==null || !SameAxis(axis,pureCone))) return;
        // 单一端部凸台不能作为整件回转体的证据。削边件至少有一个纵向投影能看到全径。
        var major=skins.Length>0?skins[0].Diameter:2*pureCone[6];
        var faceted=FacetedAxis(scope);
        var isFaceted=faceted!=null && SameAxis(axis,faceted);
        if(!isFaceted && !profiles.Any(p=>{
            var b=p.G.Bounds.Inset(p.G.Border);
            return DrawingAnnotationRules.OverallCylinder(p.Center,major,p.G.Scale,
                p.H?b.Bottom:b.Left,p.H?b.Top:b.Right);
        })) return;

        var dimensions=scope.ToDictionary(g=>g,g=>AuditDimensions(g.View)??Dimensions(g.View).ToArray());
        var spans=profiles.ToDictionary(p=>p.G,p=>ReadLinearSpans(p.G.View,dimensions[p.G]));
        var primary=layoutFront;
        var triedPrimary=audit==null && sleeveMain==null && primary!=null && profiles.Any(p=>p.G==primary);
        if(triedPrimary && EnsureShaftTotal(primary,profiles.First(p=>p.G==primary).H))
        {
            dimensions[primary]=Dimensions(primary.View).ToArray();
            spans[primary]=ReadLinearSpans(primary.View,dimensions[primary]);
        }
        bool Covers(ViewGeometry g,bool h)=>g.View.ModelToViewTransform?.ArrayData is double[] matrix &&
            SolidExtent(g.View,matrix,h?0:1,out var first,out var last) &&
            spans[g].Any(s=>BoundShaftTotal(s,h,matrix,first,last));
        var total=profiles.Any(p=>Covers(p.G,p.H));
        // D240 纵剖已承接的总长、外径不能再在普通投影补一遍。按母图、配置、剖切轴和真实跨度核对。
        var sectionProfiles=new List<ViewGeometry>();
        if(sleeveMain!=null || audit!=null && scope.Any(g=>g.Circles.Count(c=>SameAxis(axis,c.Axis))>=2))
        {
            var candidates=audit==null?new[]{sleeveMain.View}:SheetModelViews((IDrawingDoc)document);
            var first=profiles[0];
            var body=first.G.Bounds.Inset(first.G.Border);
            var length=(first.H?body.Width:body.Height)/first.G.Scale;
            foreach(var v in candidates)
            {
                if(v.GetSection() is not IDrSection section || section.GetPartialSection() ||
                    !CutPasses(scope[0].View,section,axis) || !AxialProjection(v,axis,out var along,out _)) continue;
                var cut=audit==null?sleeveMain:ReadGeometry(v,true,partCoordinates:true);
                var b=cut.Bounds.Inset(cut.Border);
                if(!b.Valid || !(cut.Scale>0) || !EquivalentValue((along?b.Width:b.Height)/cut.Scale,length)) continue;
                sectionProfiles.Add(cut);
                dimensions[cut]=AuditDimensions(v)??Dimensions(v).ToArray();
                if(total) continue;
                spans[cut]=ReadLinearSpans(v,dimensions[cut]);
                total=Covers(cut,along);
            }
        }
        if(!total && audit==null)
        {
            total=profiles.Where(p=>!triedPrimary || p.G!=primary).Any(p=>EnsureShaftTotal(p.G,p.H));
        }
        var axialLabel=profiles[0].G.View.GetName2()+" · DC02 ";
        audit?.Coverage.Set(axialLabel+"轴向总长",total?true:null);
        if(!total) findings.Add(profiles[0].G.View.GetName2()+" · D179/D187 未核实两端实体极值之间的总长，请补全轴向定位。");

        var visible=new List<(ViewGeometry G,IDisplayDimension D,IAnnotation A,double Size)>();
        var originals=new Dictionary<string,IDisplayDimension>(StringComparer.Ordinal);
        foreach(var g in sectionProfiles.Concat(scope))
        foreach(var d in dimensions[g])
        {
            if(((audit?.Kind(d)??g.SheetKind(d))!=swDimensionType_e.swDiameterDimension &&
                !DrawingAnnotationRules.DiameterPrefix(audit?.Prefix(d)??d.GetText(TextPrefix))) ||
                (audit?.Callout(d)??d.IsHoleCallout()) || (audit?.Overridden(d)??d.GetOverride()) || IsThreadOrPitch(d) ||
                (audit?.Annotation(d)??d.GetAnnotation() as IAnnotation) is not IAnnotation a ||
                a.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden || (audit?.Dangling(a)??a.IsDangling())) continue;
            var native=audit==null ? DimensionParameter(d) : null;
            if(native==null && audit==null) continue;
            var size=audit==null ? native.SystemValue : audit.Value(d);
            if(!(size>0) && audit!=null && audit.Attached(a) is object[] references &&
                references.Length==1 && references[0] is IEdge edge && edge.GetCurve() is ICurve curve &&
                curve.IsCircle() && curve.CircleParams is double[] dims) size=2*dims[6];
            if(!skins.Any(r=>EquivalentValue(r.Diameter,size)) &&
                (audit==null ? DisplayFeature(g.View,d) : audit.DisplayOwner(g.View,d)) is IFeature owner && owner.GetTypeName2()=="Chamfer")
            {
                var verified=dimensions.Values.SelectMany(items=>items).Any(other=>
                    ReadChamfer(other,out _,out var angle,audit) && Is45Degrees(angle) &&
                    (audit?.Annotation(other)??other.GetAnnotation() as IAnnotation) is IAnnotation original &&
                    original.Visible!=(int)swAnnotationVisibilityState_e.swAnnotationHidden &&
                    !(audit?.Dangling(original)??original.IsDangling()) &&
                    (audit?.Attached(original)??original.GetAttachedEntities3() as object[])?.Any(e=>
                        AdjacentFaces(e).Any(f=>f.GetFeature() is IFeature feature && feature.Name==owner.Name))==true);
                if(audit==null && verified && PlainDiameter(d)) { HideDimension(d); continue; }
                findings.Add(g.View.GetName2()+" · D181 倒角辅助直径 Ø"+Millimetres(size)+" 未匹配外圆柱段，请核对设计要求。");
            }
            var name=audit==null ? (native.IsReference() ? null : native.FullName) : audit.ModelParameterName(d,requireDriving:true);
            if(!string.IsNullOrWhiteSpace(name))
            {
                if(originals.TryGetValue(name,out var firstDim))
                {
                    if(audit==null && PlainDiameter(d) && PlainDiameter(firstDim) &&
                        EquivalentValue(ReadValue(firstDim),size) && firstDim.GetAnnotation() is IAnnotation kept &&
                        kept.GetAttachedEntityCount3()>0 && !kept.IsDangling())
                    {
                        HideDimension(d);
                        continue;
                    }
                    findings.Add(g.View.GetName2()+" · D182 同一模型直径重复投影，请核对 Ø"+Millimetres(size)+"。");
                }
                else originals.Add(name,d);
            }
            visible.Add((g,d,a,size));
        }

        // D189 同一段外圆的两端可有不同圆边。仅用圆柱面或实际边引用合并，保护不同要求。
        var suppressed=new HashSet<IDisplayDimension>();
        var row=1;
        bool Diameter(Anchor[] edges)
        {
            var size=edges[0].Diameter;
            bool SameEdge(Anchor r)=>edges.Any(e=>Equals(e.Entity,r.Entity) || DrawingAnnotationRules.SameOpening(e.Axis,r.Axis));
            var matched=new List<(ViewGeometry G,IDisplayDimension D)>();
            foreach(var dim in visible.Where(v=>!suppressed.Contains(v.D) && EquivalentValue(v.Size,size)))
            {
                var refs=audit?.Attached(dim.A)??dim.A.GetAttachedEntities3() as object[];
                if(RefersToHole(dim.D,edges) || refs!=null && refs.Length>0 && refs.All(item=>
                    item is IFace2 f && edges.Any(e=>AdjacentFaces(e.Entity).Contains(f)) &&
                    f.GetSurface() is ISurface surf && surf.IsCylinder()))
                    matched.Add((dim.G,dim.D));
            }
            if(matched.Count>0)
            {
                var keeper=matched[0];
                foreach(var extra in matched.Skip(1))
                {
                    if(audit==null && PlainDiameter(keeper.D) && PlainDiameter(extra.D))
                    {
                        HideDimension(extra.D);
                        suppressed.Add(extra.D);
                    }
                    else findings.Add(extra.G.View.GetName2()+" · D189 请核对同一外圆柱段 Ø"+Millimetres(size)+" 的重复标注或独立公差。");
                }
                return true;
            }
            if(audit!=null) return false;
            if(AlreadySizedRim(scope[0].View,edges)) return true;
            foreach(var p in profiles)
            foreach(var rim in p.Ends.Where(SameEdge).Take(2))
            {
                var b=p.G.Bounds.Inset(p.G.Border);
                var radius=size*p.G.Scale/2;
                if(p.Center-radius<(p.H?b.Bottom:b.Left)-EntityTolerance ||
                    p.Center+radius>(p.H?b.Top:b.Right)+EntityTolerance) continue;
                var low=Coordinate(rim,p.H)<(p.H?b.X:b.Y);
                if(PinAxis(axis))
                    low=DrawingAnnotationRules.PinLowSide(p.Ends.Where(SameEdge).Select(e=>Coordinate(e,p.H)),p.H?b.X:b.Y,low);
                var x=p.H?(low?b.Left-row*Offset:b.Right+row*Offset):p.Center;
                var y=p.H?p.Center:(low?b.Bottom-row*Offset:b.Top+row*Offset);
                if(!CanPlace(x,y)) continue;
                if(CreateRimDiameter(p.G,rim,x,y))
                { row++; return true; }
            }
            foreach(var g in scope)
            foreach(var rim in g.Circles.Concat(g.Arcs.Where(a=>a.TrueShape && !RoundedEnd(g,a)).Select(a=>a.Rim))
                .Where(SameEdge).Take(1))
            {
                var x=g.Bounds.Right+Offset;
                var y=g.Bounds.Top+Offset;
                if(CanPlace(x,y) && TryCreate(g,rim.Entity,null,size,swDimensionType_e.swDiameterDimension,
                    ()=>document.AddDiameterDimension2(x,y,0) as IDisplayDimension,
                    accepted:d=>createdRimSizes.Add((g.View,rim,d)),
                    verify:d=>!d.GetOverride() && RefersToHole(d,new[]{rim}))) return true;
            }
            return false;
        }
        var walls=new HashSet<IFace2>();
        var coveredRims=new List<Anchor>();
        foreach(var r in skins)
        {
            var wall=Wall(r);
            if(wall==null || !walls.Add(wall)) continue;
            var ends=skins.Where(e=>EquivalentValue(e.Diameter,r.Diameter) && Equals(Wall(e),wall)).ToArray();
            if(ends.Length==0 || coveredRims.Any(old=>ends.Any(e=>Equals(old.Entity,e.Entity) ||
                DrawingAnnotationRules.SameOpening(old.Axis,e.Axis)))) continue;
            var dimensioned=Diameter(ends);
            audit?.Coverage.Set(axialLabel+(EquivalentValue(major,r.Diameter)?"最大外径":"轴段直径")+
                " Ø"+Millimetres(r.Diameter)+" 第 "+walls.Count+" 段",dimensioned?true:null);
            if(dimensioned) { coveredRims.AddRange(ends); continue; }
            findings.Add(profiles[0].G.View.GetName2()+(EquivalentValue(major,r.Diameter)?
                " · D180 请核对最大外径 Ø":" · D185 请核对轴段直径 Ø")+Millimetres(r.Diameter)+" 的实体关联。");
        }
        var grooves=new List<(Anchor A,Anchor B,bool Depth)>();
        // D211 同一槽底壁必须有两个不同端站、两侧实体台肩及更大的相邻外圆。
        foreach (var wall in walls)
        {
            var rims=skins.Where(r=>Equals(Wall(r),wall)).ToArray();
            if (rims.Length!=2) continue;
            var shoulders=rims.Select(r=>AdjacentFaces(r.Entity).Where(f=>IsPerpendicularPlane(f,axis))
                .SelectMany(f=>CircleEdges(f,false)).Where(e=>SameAxis(axis,e.Circle) &&
                    2*e.Circle[6]>r.Diameter+DrawingAnnotationRules.StationTolerance &&
                    AdjacentFaces(e.Edge).Any(face=>!face.FaceInSurfaceSense() &&
                        face.GetSurface() is ISurface s && s.IsCylinder())).ToArray()).ToArray();
            if (shoulders.All(s=>s.Length==0) || rims.Any(r=>!AdjacentFaces(r.Entity).Any(f=>IsPerpendicularPlane(f,axis)))) continue;
            // 一端接多边形台肩时，由另一侧有实体外圆的台肩确定槽深基准。
            if (shoulders.Any(s=>s.Length==0) && !isFaceted) continue;
            var adjacent=shoulders.SelectMany(s=>s).Any(e=>coveredRims.Any(c=>Equals(c.Entity,e.Edge)));
            grooves.Add((rims[0],rims[1],adjacent && coveredRims.Any(r=>Equals(Wall(r),wall))));
        }
        try
        {
            var sections=views.Where(g=>g.Scale>0 && Auxiliary(g.View) &&
                g.View.ReferencedConfiguration==scope[0].View.ReferencedConfiguration &&
                Equals(g.View.ReferencedDocument,scope[0].View.ReferencedDocument)).ToArray();
            foreach(var g in sections) dimensions[g]=AuditDimensions(g.View)??Dimensions(g.View).ToArray();
            ReviewShaftCuts(scope.Concat(sections).ToArray(),axis,profiles,spans,dimensions,
                skins.GroupBy(Wall).ToDictionary(g=>g.Key,g=>g.ToArray()),
                new HashSet<IFace2>(coveredRims.Select(Wall)),grooves,findings);
        }
        catch(System.Runtime.InteropServices.COMException ex)
        {
            RecordNativeAnnotation("轴段特征核对",scope[0].View,ex);
            findings.Add("D232～D236 请复核轴肩、槽、铣平及外螺纹的尺寸与基准。");
        }
        try { ReviewSleeve(scope,axis,profiles,dimensions,coveredRims,total,findings); }
        catch(System.Runtime.InteropServices.COMException ex)
        {
            RecordNativeAnnotation("纵剖内孔核对",scope[0].View,ex);
            findings.Add("D240～D243 纵剖实体引用未完整读取，请复核内孔、槽及壁厚。");
        }

        // D186、D212、D237 外锥包括中间过渡段。端部倒角仍按 C41 单独处理。
        var reviewed=new HashSet<IFace2>();
        var considered=new List<(double[] Tip,double[] Root)>();
        foreach(var p in profiles)
        foreach(var tip in p.Ends)
        {
            var g=p.G;
            var box=g.Bounds.Inset(g.Border);
            var station=Coordinate(tip,p.H);
            var terminal=Close(station,p.H?box.Left:box.Bottom) || Close(station,p.H?box.Right:box.Top);
            var faces=AdjacentFaces(tip.Entity).ToArray();
            var cone=faces.FirstOrDefault(f=>!f.FaceInSurfaceSense() && f.GetSurface() is ISurface s && s.IsCone());
            if(cone==null || reviewed.Contains(cone) || cone.GetFeature() is not IFeature owner) continue;
            var chamfer=owner.GetTypeName2()=="Chamfer";
            if(chamfer && (!terminal || !faces.Any(f=>IsPerpendicularPlane(f,axis)))) continue;
            var root=p.Ends.Where(r=>r.Diameter>tip.Diameter && AdjacentFaces(r.Entity).Contains(cone) &&
                (ShaftRim(r) || isFaceted || !chamfer && AdjacentFaces(r.Entity).Any(f=>IsPerpendicularPlane(f,axis)))).OrderByDescending(r=>r.Diameter).FirstOrDefault();
            if(root.Entity==null)
            {
                if(isFaceted && chamfer && CircleEdges(cone,false).Any(e=>SameAxis(e.Circle,axis) &&
                    2*e.Circle[6]>tip.Diameter && !Is45Degrees(Math.Atan2(e.Circle[6]-tip.Diameter/2,Math.Abs(AxisDistance(tip.Axis,e.Circle))))))
                    findings.Add(g.View.GetName2()+" · D212 外锥根部未显示完整，需核对斜面轴向高度和端径。");
                continue;
            }
            var other=Coordinate(root,p.H);
            var length=Math.Abs(station-other)/g.Scale;
            var half=Math.Atan2((root.Diameter-tip.Diameter)/2,length);
            if(length<=DrawingAnnotationRules.StationTolerance || chamfer && Is45Degrees(half) ||
                !EquivalentValue(length,AxisDistance(tip.Axis,root.Axis))) continue;
            if(!chamfer)
            {
                var rings=CircleEdges(cone).ToArray();
                if(!rings.Any(c=>Equals(c.Edge,tip.Entity)) || !rings.Any(c=>Equals(c.Edge,root.Entity))) continue;
            }
            if(considered.Any(c=>DrawingAnnotationRules.SameOpening(c.Tip,tip.Axis) &&
                DrawingAnnotationRules.SameOpening(c.Root,root.Axis))) continue;
            reviewed.Add(cone);
            considered.Add((tip.Axis,root.Axis));
            var heightViews=new HashSet<ViewGeometry>();
            var angleViews=new HashSet<ViewGeometry>();
            var preferred=p;
            foreach(var v in profiles)
            {
                var first=v.Ends.FirstOrDefault(e=>Equals(e.Entity,tip.Entity));
                var last=v.Ends.FirstOrDefault(e=>Equals(e.Entity,root.Entity));
                if(first.Entity==null || last.Entity==null) continue;
                var i=Coordinate(first,v.H);
                var j=Coordinate(last,v.H);
                if(v.G.View.ModelToViewTransform?.ArrayData is double[] frame &&
                    spans[v.G].Any(s=>BoundShaftTotal(s,v.H,frame,Math.Min(i,j),Math.Max(i,j)))) heightViews.Add(v.G);
                if(ConeAngleNote(v.G,tip,root,half))
                {
                    if(angleViews.Count==0) preferred=v;
                    angleViews.Add(v.G);
                }
                foreach(var d in dimensions[v.G])
                {
                    var kind=audit?.Kind(d)??v.G.SheetKind(d);
                    if(kind is not (swDimensionType_e.swAngularDimension or swDimensionType_e.swChamferDimension) ||
                        (audit?.Overridden(d)??d.GetOverride()) || !d.ShowDimensionValue ||
                        (audit?.Annotation(d)??d.GetAnnotation() as IAnnotation) is not IAnnotation a ||
                        a.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden || (audit?.Dangling(a)??a.IsDangling()) ||
                        (audit?.Attached(a)??a.GetAttachedEntities3() as object[])?.Any(e=>Equals(e,cone) ||
                            e is ISilhouetteEdge se && Equals(se.GetFace(),cone) ||
                            e is IEdge && AdjacentFaces(e).Contains(cone))!=true) continue;
                    if(kind==swDimensionType_e.swAngularDimension &&
                        !DrawingAnnotationRules.ShaftConeAngle(audit?.Value(d)??ReadValue(d),half)) continue;
                    if(kind==swDimensionType_e.swChamferDimension)
                    {
                        if(!ReadChamfer(d,out var leg,out var radians,audit) ||
                            !DrawingAnnotationRules.ChamferIncline(length,(root.Diameter-tip.Diameter)/2,0,leg,radians,true))
                            continue;
                        heightViews.Add(v.G);
                    }
                    if(angleViews.Count==0) preferred=v;
                    angleViews.Add(v.G);
                }
            }
            var axial=heightViews.Count>0;
            var angle=angleViews.Count>0;
            bool Known(Anchor r)=>coveredRims.Any(e=>Equals(e.Entity,r.Entity)) ||
                visible.Any(v=>EquivalentValue(v.Size,r.Diameter) && RefersToHole(v.D,new[]{r}));
            var endSize=Known(tip);
            var largeSize=Known(root);
            if(!chamfer && !largeSize && audit==null && Wall(root)==null &&
                !(axial && angle && endSize)) largeSize=Diameter(new[]{root});
            if(!axial && audit==null)
            {
                var target=preferred.G;
                var h=preferred.H;
                var i=Coordinate(preferred.Ends.First(e=>Equals(e.Entity,tip.Entity)),h);
                var j=Coordinate(preferred.Ends.First(e=>Equals(e.Entity,root.Entity)),h);
                axial=MatchingLinearDimensions(target,h,Math.Min(i,j),Math.Max(i,j)).Any() ||
                    ReadLinearSpans(target.View).Any(d=>d.Horizontal==h && !d.Dimension.GetOverride() &&
                        DrawingAnnotationRules.MeasuredExtremes(d.Start,d.End,Math.Min(i,j),Math.Max(i,j),target.Scale));
                if(!axial && (isFaceted || !(angle && endSize && (chamfer || largeSize))))
                    axial=AddLinear(target,root.Entity,tip.Entity,length,h,-Offset,true,midpoint:(i+j)/2,
                        verify:d=>!d.GetOverride() && d.GetAnnotation() is IAnnotation a && !a.IsDangling() &&
                            a.GetAttachedEntities3() is object[] refs && refs.Contains(root.Entity) && refs.Contains(tip.Entity));
                if(axial) heightViews.Add(target);
            }
            if(!angle && audit==null && heightViews.Contains(preferred.G))
            {
                angle=TryShaftConeAngle(preferred.G,cone,tip,root,half) ||
                    AddConeAngleNote(preferred.G,tip,root,half,preferred.H);
                if(angle) angleViews.Add(preferred.G);
            }
            if(!chamfer)
            {
                // 独立小端控制与锥度保留。两径及轴长已能确定锥度时，不新建第四个约束。
                var key=g.View.GetName2()+" · D237 "+owner.Name+" · 大端 Ø"+Millimetres(root.Diameter)+" · ";
                audit?.Coverage.Set(key+"直径",largeSize?true:null);
                audit?.Coverage.Set(key+"轴长",axial?true:null);
                audit?.Coverage.Set(key+"角度",angle?true:null);
                if(!largeSize || !axial || !angle)
                    findings.Add(key+"请核对"+(!largeSize?"大端径 ":"")+(!axial?"轴向长度 ":"")+
                        (!angle?"角度或设计锥度":"")+"，保留独立小端控制要求。");
                continue;
            }
            if(!angleViews.Overlaps(heightViews))
                findings.Add(g.View.GetName2()+" · C41 "+owner.Name+" 请核对同一纵向视图的锥面角度和轴向高度，保留独立控制尺寸。");
            if(!endSize && (isFaceted || !angle && axial)) endSize=Diameter(new[]{tip});
            var coneId=g.View.GetName2()+" · DC06 "+owner.Name+" · ";
            audit?.Coverage.Set(coneId+"斜面高度 "+Millimetres(length),axial?true:null);
            audit?.Coverage.Set(coneId+"斜面角度",angle?true:null);
            audit?.Coverage.Set(coneId+"端径 Ø"+Millimetres(tip.Diameter),endSize?true:null);
            if (isFaceted && (!endSize || !axial))
                findings.Add(g.View.GetName2()+" · D210/D212 请核对外锥端径和非等边斜面的轴向高度。");
            if((axial?1:0)+(angle?1:0)+(endSize?1:0)<2)
                findings.Add(g.View.GetName2()+" · D186 锥端定位不完整，请核对锥长、端径和角度。");
        }
        // 过轴剖视可能重建视图，放在外轮廓尺寸核对完成后。
        var terminalRims=profiles.SelectMany(p=>p.Ends.Where(r=>{
            var b=p.G.Bounds.Inset(p.G.Border);
            return Close(Coordinate(r,p.H),p.H?b.Left:b.Bottom) || Close(Coordinate(r,p.H),p.H?b.Right:b.Top);
        }));
        var outer=skins.Concat(terminalRims).GroupBy(r=>r.Entity).Select(group=>group.First()).ToArray();
        ReviewOffsetAndCenters(scope,profiles,axis,outer,dimensions,findings);
    }

    private void AddProfileCenterlines(ViewGeometry[] views, List<string> findings)
    {
        var axis = LongitudinalSkinAxis(views) ?? CenteredBossAxis(views,null) ?? FacetedAxis(views) ?? FullConeAxis(views);
        if (axis == null) return;
        foreach (var view in views)
            if (AxialProjection(view.View,axis,out var horizontal,out var center))
                EnsureProfileAxis(view,axis,horizontal,center,findings);
    }

    private void CheckCylinderProfiles(ViewGeometry[] profiles,List<double[]> cylinders,List<string> findings)
    {
        var axis=profiles.Select(FindMainCircle).FirstOrDefault(c=>c.HasValue && ExteriorCylinderRim(c.Value))?.Axis;
        if (axis==null && cylinders?.Count>0)
        {
            // 后台无可见组件时只认可正对端面且与整幅轮廓相符的真实外圆。
            foreach (var end in profiles)
            {
                var box=end.Bounds.Inset(viewBorder);
                var transform=end.View.ModelToViewTransform;
                if (!box.Valid || transform?.ArrayData is not double[] m || m.Length<9) continue;
                foreach (var p in cylinders.OrderByDescending(c=>c[6]))
                {
                    var diameter=2*p[6]*end.Scale;
                    if (Math.Min(Math.Abs(box.Width-diameter),Math.Abs(box.Height-diameter))>EntityTolerance ||
                        !DrawingAnnotationRules.TrueShape(m[2]*p[3]+m[5]*p[4]+m[8]*p[5])) continue;
                    var origin=Project(p,null,transform);
                    if (origin==null || !CircleFillsBody(end,new Anchor(null,origin[0],origin[1],2*p[6],p))) continue;
                    axis=p;
                    break;
                }
                if (axis!=null) break;
            }
        }
        axis ??= LongitudinalSkinAxis(profiles) ?? CenteredBossAxis(profiles,cylinders) ?? FacetedAxis(profiles) ?? FullConeAxis(profiles);
        if (axis!=null)
        {
            foreach (var profile in profiles) CheckCylinderAxis(profile.View,axis,findings);
            if(audit!=null)
            foreach(var v in audit.Views)
                if(v.GetSection() is IDrSection cut && cut.GetView() is IView parent &&
                    profiles.Any(p=>p.View==parent) && CutPasses(parent,cut,axis))
                    CheckCylinderAxis(v,axis,findings);
            ReviewShaftEnvelope(profiles,axis,findings);
            var primary=profiles.FirstOrDefault(g=>g.View.GetBaseView()==null && AxialProjection(g.View,axis,out _,out _));
            if(primary!=null) ReviewAxialEndDatum(primary,axis,findings);
        }
    }

    private void CheckCylinderAxis(IView view,double[] axis,List<string> findings)
    {
        if (!AxialProjection(view,axis,out var horizontal,out var center)) return;
        var box=DrawingBounds.Read(view).Inset(viewBorder);
        if (!box.Valid || (horizontal ? center<box.Bottom || center>box.Top : center<box.Left || center>box.Right)) return;
        var axes=AxesOverSpan(view,horizontal,center,horizontal?box.Left:box.Bottom,horizontal?box.Right:box.Top).Take(2).Count();
        if (axes==0)
            findings.Add(view.GetName2()+" · D260 未核实贯穿整个轮廓的圆柱中心线，请核对回转轴和两端。");
        else if(axes>1) findings.Add(view.GetName2()+" · D260 同轴结构存在重复的贯穿中心线，请核对原生关联。");
        else PluginDiagnosticLog.Record("工程图轴线自检",view.GetName2()+" · 已核实圆柱中心线贯穿轴向轮廓。");
    }

    internal void VerifyCylinderAxes(DrawingReadback saved,List<string> findings)
    {
        if (axialViews.Count==0) return;
        foreach (var view in saved.Views)
            if (axialViews.TryGetValue(view.GetName2(),out var axis))
                try { CheckCylinderAxis(view,axis,findings); }
                catch (System.Runtime.InteropServices.COMException error)
                {
                    RecordNativeAnnotation("圆柱轴线复核",view,error);
                    findings.Add(view.GetName2()+" · 圆柱中心线的贯穿范围需复核。");
                }
    }

    private static bool IsInternalCircle(Anchor circle) => IsCylinderOpening(AdjacentFaces(circle.Entity));

    private static bool IsCylinderOpening(IEnumerable<IFace2> faces) => faces.Any(face =>
        face.FaceInSurfaceSense() && face.GetSurface() is ISurface wall && wall.IsCylinder());

    private void AddSlotCenters(ViewGeometry geometry, List<string> findings)
    {
        var drawing = (IDrawingDoc)document;
        foreach (var (first,second,firstSide,secondSide) in TrueSlots(geometry))
        {
            var x=first.Center[0]; var y=first.Center[1];
            var dx=second.Center[0]-x; var dy=second.Center[1]-y;
            var length=Math.Sqrt(dx*dx+dy*dy);
            if(length<=EntityTolerance) continue;
            double Along(double a,double b)=>((a-x)*dx+(b-y)*dy)/length;
            double Across(double a,double b)=>((a-x)*dy-(b-y)*dx)/length;
            bool Covers(double a,double b,double c,double d)=>DrawingAnnotationRules.FullCylinderAxis(
                0,length,Along(a,b),Along(c,d),Across(a,b),Across(c,d),0,EntityTolerance);
            bool Present()=>AxesOverSpan(geometry.View,true,0,0,length,Covers).Any();
            if(!Present() && (audit!=null || !InsertCenterline(drawing,geometry.View,firstSide.Entity,secondSide.Entity) || !Present()))
                findings.Add(geometry.View.GetName2()+" · D263 腰型孔纵向中心线未核实，请核对两侧槽壁和两端圆心。");
        }
    }

    private static (ProjectedArc First,ProjectedArc Second,ProjectedEdge Left,ProjectedEdge Right)[] Slots(ViewGeometry geometry)=>
        geometry.DetectedSlots ??= ReadSlots(geometry).ToArray();

    private static IEnumerable<(ProjectedArc First, ProjectedArc Second, ProjectedEdge Left, ProjectedEdge Right)> ReadSlots(
        ViewGeometry geometry)
    {
        var ends = geometry.Arcs.Where(arc => arc.FaceOn && DrawingAnnotationRules.IsSemicircle(arc.Sweep)).Take(80).ToArray();
        var used = new HashSet<IEdge>();
        for (var i = 0; i < ends.Length; i++)
        {
            var first = ends[i];
            if (used.Contains(first.Edge)) continue;
            for (var j = i + 1; j < ends.Length; j++)
            {
                var second = ends[j];
                if (used.Contains(second.Edge) || !EquivalentValue(first.Radius, second.Radius) ||
                    !DrawingAnnotationRules.FormsStraightSlot(first.Center[0], first.Center[1], first.Midpoint[0], first.Midpoint[1],
                        second.Center[0], second.Center[1], second.Midpoint[0], second.Midpoint[1])) continue;
                var firstSide = geometry.Lines.FirstOrDefault(line => Joins(line, first.Start, second.Start) ||
                    Joins(line, first.Start, second.End));
                var secondSide = geometry.Lines.FirstOrDefault(line => Joins(line, first.End, second.Start) ||
                    Joins(line, first.End, second.End));
                if (firstSide.Entity == null || secondSide.Entity == null || ReferenceEquals(firstSide.Entity, secondSide.Entity)) continue;
                if (!IsInternalArc(first) || !IsInternalArc(second))
                {
                    var entry=AdjacentFaces(first.Edge).FirstOrDefault(f=>f.Normal is double[] n &&
                        DrawingAnnotationRules.FacesOpening(n,geometry.View.ModelToViewTransform?.ArrayData as double[]));
                    if(!ConeSlotPair(first.Edge,ArcCircle(first.Edge),second.Edge,ArcCircle(second.Edge),entry,geometry)) continue;
                }

                used.Add(first.Edge);
                used.Add(second.Edge);
                yield return (first,second,firstSide,secondSide);
                break;
            }
        }
    }

    private static bool IsInternalArc(ProjectedArc arc) => IsInternalCircle(new Anchor(arc.Edge, arc.Center[0], arc.Center[1]));

    private static bool Joins(ProjectedEdge line, double[] first, double[] second) =>
        ProjectedEdge.SamePoint(line.Start, first) && ProjectedEdge.SamePoint(line.End, second) ||
        ProjectedEdge.SamePoint(line.Start, second) && ProjectedEdge.SamePoint(line.End, first);

    private readonly struct ProjectedArc
    {
        internal ProjectedArc(IEdge edge, double[] center, double[] start, double[] end, double[] midpoint,
            double radius, double sweep, bool faceOn, double[] axis, bool trueShape)
        {
            Edge = edge;
            Center = center;
            Start = start;
            End = end;
            Midpoint = midpoint;
            Radius = radius;
            Sweep = sweep;
            FaceOn = faceOn;
            Rim = new Anchor(edge,center[0],center[1],2*radius,axis);
            TrueShape = trueShape;
        }

        internal Anchor Rim { get; }
        internal bool TrueShape { get; }
        internal IEdge Edge { get; }
        internal double[] Center { get; }
        internal double[] Start { get; }
        internal double[] End { get; }
        internal double[] Midpoint { get; }
        internal double Radius { get; }
        internal double Sweep { get; }
        internal bool FaceOn { get; }

        internal bool MatchesMirror(ProjectedArc other, DrawingBounds body, bool horizontal)
        {
            if (FaceOn != other.FaceOn || !EquivalentValue(Radius, other.Radius) ||
                !Close(Sweep, other.Sweep)) return false;
            double[] Mirror(double[] point) => new[] { horizontal ? point[0] : 2 * body.X - point[0],
                horizontal ? 2 * body.Y - point[1] : point[1] };
            var start = Mirror(Start);
            var end = Mirror(End);
            return ProjectedEdge.SamePoint(Mirror(Center), other.Center) && ProjectedEdge.SamePoint(Mirror(Midpoint), other.Midpoint) &&
                (ProjectedEdge.SamePoint(start, other.Start) && ProjectedEdge.SamePoint(end, other.End) ||
                 ProjectedEdge.SamePoint(start, other.End) && ProjectedEdge.SamePoint(end, other.Start));
        }
    }
}
