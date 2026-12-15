using System;
using System.Collections.Generic;
using System.Linq;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace Upton.Pdm.SolidWorks.Drawing;

internal sealed partial class DrawingDimensioner
{
    // 仅本轮生成或本次图页核对可见。保留模型坐标，不跨视图传递顶点的 COM 对象。
    private readonly Dictionary<(string Path,string Config,bool Flat),DrawingAnnotationRules.DatumSet> datums = new();
    private readonly Dictionary<IView,(DrawingAnnotationRules.DatumSet Set,double[] Matrix,string Name)> frames = new();

    private (DrawingAnnotationRules.DatumSet Set,double[] Matrix,string Name) Frame(IView view)
    {
        if (frames.TryGetValue(view,out var frame)) return frame;
        if (view.ReferencedDocument is not IModelDoc2 model || model is not IPartDoc ||
            string.IsNullOrWhiteSpace(model.GetPathName())) return frames[view]=default;
        var key=(model.GetPathName(),view.ReferencedConfiguration,view.IsFlatPatternView());
        if (!datums.TryGetValue(key,out var set)) datums[key]=set=new DrawingAnnotationRules.DatumSet();
        return frames[view]=(set,view.ModelToViewTransform?.ArrayData as double[],view.GetName2());
    }

    private readonly Dictionary<DrawingAnnotationRules.DatumSet,DrawingAnnotationRules.DatumSet> perimeterDatums=new();
    private readonly Dictionary<IView,DrawingBounds> projectionBodies=new();

    private void RegisterBoundary(ViewGeometry g,bool primary)
    {
        var body=g.Bounds.Inset(g.Border);
        if(!body.Valid || !(g.Scale>0)) return;
        projectionBodies[g.View]=body;
        if(!primary) return;
        var frame=Frame(g.View);
        if(frame.Set==null) return;
        if(!perimeterDatums.TryGetValue(frame.Set,out var refs))
            perimeterDatums[frame.Set]=refs=new DrawingAnnotationRules.DatumSet();
        for(int i=0;i<2;i++)
        {
            bool h=i==0;
            var low=h?body.Left:body.Bottom;
            if(g.Lines.Any(e=>e.Aligned(!h) && DrawingAnnotationRules.DatumEdge(e.Start[i],e.End[i],low,e.Length,g.Scale)))
                refs.Remember(frame.Matrix,h,low,frame.Name);
        }
    }

    private double? CommonStation(IView view,bool horizontal)
    {
        var frame=Frame(view);
        if(frame.Set==null) return null;
        if(frame.Set.TryProject(frame.Matrix,horizontal,out var station,out _)) return station;
        if(projectionBodies.TryGetValue(view,out var b) && perimeterDatums.TryGetValue(frame.Set,out var refs) &&
            refs.TryProject(frame.Matrix,horizontal,out var projected,out var parent) &&
            DrawingAnnotationRules.ProjectedBoundary(parent==frame.Name,
                mainAxes.TryGetValue(frame.Set,out var axes) && axes.TryProject(frame.Matrix,horizontal,out _,out _),
                projected,horizontal?b.Left:b.Bottom,horizontal?b.Right:b.Top,frame.Matrix[12])) return projected;
        return null;
    }

    private void RememberStation(IView view,bool horizontal,double station)
    {
        var frame=Frame(view);
        frame.Set?.Remember(frame.Matrix,horizontal,station,frame.Name);
    }

    private Anchor? LocationOrigin(ViewGeometry geometry,bool horizontal,Anchor? fallback)
    {
        var known=CommonStation(geometry.View,horizontal);
        Anchor? EndRim(double? target)
        {
            var matrix=geometry.View.ModelToViewTransform?.ArrayData as double[];
            if (matrix==null || matrix.Length<9) return null;
            var box=geometry.Bounds.Inset(geometry.Border);
            var i=horizontal ? 0 : 1;
            var value=DrawingAnnotationRules.LowerDatum(horizontal,box.Left,box.Bottom,target);
            foreach(var rim in geometry.Rims.Concat(geometry.EndArcs).OrderByDescending(r=>r.Diameter))
                if (rim.Axis?.Length>=6 && DrawingAnnotationRules.TrueShape(matrix[i]*rim.Axis[3]+matrix[i+3]*rim.Axis[4]+matrix[i+6]*rim.Axis[5]) &&
                    DrawingAnnotationRules.OnDatumAxis(Coordinate(rim,horizontal),value,geometry.Scale,target)) return rim;
            return null;
        }
        if (geometry.AxisStation[horizontal ? 0 : 1] is double axis && !fallback.HasValue &&
            DrawingAnnotationRules.OnDatumAxis(axis,axis,geometry.Scale,known))
        {
            var center=geometry.Circles.FirstOrDefault(c=>DrawingAnnotationRules.OnDatumAxis(Coordinate(c,horizontal),axis,geometry.Scale,known) &&
                geometry.AxisStation[horizontal ? 1 : 0] is double cross &&
                DrawingAnnotationRules.OnDatumAxis(Coordinate(c,!horizontal),cross,geometry.Scale,null));
            if (center.Entity!=null) return center;
        }
        if (!known.HasValue)
        {
            // 任意相邻孔或圆弧不能抢占非对称件的下边、左边。保留已核实的回转中心。
            if (fallback is Anchor rim && rim.Axis!=null && ExteriorCylinderRim(rim) &&
                CircleFillsBody(geometry,rim)) return rim;
            return EdgeDatum(geometry,horizontal) ?? fallback ?? EndRim(null);
        }
        var station=known.Value;
        bool Matches(Anchor a) => Math.Abs(Coordinate(a,horizontal)-station)<=geometry.Scale*DrawingAnnotationRules.StationTolerance;
        if (fallback.HasValue && Matches(fallback.Value)) return fallback;
        // 已有基准时只能选同坐标的实体。优先使用边上取得的模型顶点。
        if (EdgeDatum(geometry,horizontal,station) is Anchor endpoint && Matches(endpoint)) return endpoint;
        var match=geometry.Vertices.FirstOrDefault(Matches);
        return match.Entity==null ? EndRim(station) : match;
    }

    private double? ReadLocationOrigin(IView view,DrawingBounds body,LinearSpan span,List<string> findings)
    {
        // 必须有真实孔圆与起始实体两种证据。孔间距、尺寸链中段、外形尺寸和壁厚均不用于推断起点。
        var h=span.Horizontal;
        var low=h ? body.Left : body.Bottom;
        var high=h ? body.Right : body.Top;
        var atLow=Close(span.Start,low);
        var atHigh=Close(span.End,high);
        if (atLow==atHigh || (audit?.Attached(span.Annotation) ?? span.Annotation.GetAttachedEntities3()) is not object[] pair || pair.Length!=2) return null;
        var frame=Frame(view);
        if (frame.Set==null || frame.Matrix==null) return null;
        var along=h ? 0 : 1;
        double? Projected(double[] point) => point==null ? null :
            DrawingAnnotationRules.ProjectPoint(point,frame.Matrix)?[along];
        var witness=atLow ? span.Start : span.End;
        var target=atLow ? span.End : span.Start;
        double? start=null,center=null;
        foreach (var entity in pair)
        {
            if (entity is IVertex vertex) start=Projected(vertex.GetPoint() as double[]);
            if (entity is ICenterMark mark && mark.GetPosition(0) is double[] p && p.Length>=2) center=p[along];
            if (entity is not IEdge edge || edge.GetCurve() is not ICurve curve) continue;
            if (curve.IsCircle()) center=Projected(curve.CircleParams as double[]);
            else if (curve.IsLine())
            {
                var ends=edge.GetCurveParams3();
                var a=Projected(ends?.StartPoint as double[]);
                var b=Projected(ends?.EndPoint as double[]);
                if (a.HasValue && b.HasValue && Close(a.Value,b.Value)) start=a;
            }
        }
        if (!start.HasValue || !center.HasValue || !Close(start.Value,witness) || !Close(center.Value,target)) return null;
        // 原生孔心证据与默认投影边不同，保留带公差的设计尺寸。普通反向尺寸交由补标核实。
        if(CommonStation(view,h) is double preferred && !Close(start.Value,preferred) &&
            PlainLinearCandidate(span.Dimension) && !frame.Set.TryProject(frame.Matrix,h,out _,out _)) return null;
        // 普通右边距、上边距不得抢占整张图的公共基准。
        if (atHigh && PlainLinearCandidate(span.Dimension) && !CommonStation(view,h).HasValue)
        {
            if(findings!=null && !findings.Contains(frame.Name+" · "+DrawingAnnotationRules.LowerDatumFinding))
                findings.Add(frame.Name+" · "+DrawingAnnotationRules.LowerDatumFinding);
            return null;
        }
        if (frame.Set.TryProject(frame.Matrix,h,out var expected,out var original))
        {
            if (findings!=null && original!=frame.Name && !Close(start.Value,expected))
                findings.Add(frame.Name+" · 孔位基准与「"+original+"」不一致，请按同一实体基准复核。");
            return DrawingAnnotationRules.VerifiedDatumTarget(expected,start.Value,witness,center.Value,target,
                frame.Matrix[12]) ? target : (double?)null;
        }
        return frame.Set.Remember(frame.Matrix,h,start.Value,frame.Name) ? target : (double?)null;
    }

    // 使用同一文件、配置和展开状态的模型坐标。只有目标孔列也关于投影中心对称，才可用跨孔距定位。
    private readonly Dictionary<DrawingAnnotationRules.DatumSet,DrawingAnnotationRules.DatumSet> mainAxes=new();

    private void SeedMainCenters(ViewGeometry front)
    {
        var body=front.Bounds.Inset(front.Border);
        if(!body.Valid || !(front.Scale>0)) return;
        foreach(var h in new[]{true,false})
        {
            var i=h?0:1;
            var low=h?body.Left:body.Bottom;
            var high=h?body.Right:body.Top;
            var middle=(low+high)/2;
            if(!MirrorProfile(front,body,!h)) continue;
            // 单独的矩形包络不足以证明中心是设计基准，核对中间特征及其两侧实体。
            if(!front.Lines.Any(e=>e.Aligned(h) && DrawingAnnotationRules.CenteredFeatureSpan(low,high,
                Math.Min(e.Start[i],e.End[i]),Math.Max(e.Start[i],e.End[i]),front.Scale*DrawingAnnotationRules.StationTolerance)
                && front.Lines.Any(a=>a.Aligned(!h) && a.Touches(e) && Close(a.Start[i],e.Start[i]))
                && front.Lines.Any(a=>a.Aligned(!h) && a.Touches(e) && Close(a.Start[i],e.End[i]))) &&
                !HasFullAxis(front.View,!h,middle)) continue;
            var frame=Frame(front.View);
            if(frame.Set==null) continue;
            if(!mainAxes.TryGetValue(frame.Set,out var axes)) mainAxes[frame.Set]=axes=new DrawingAnnotationRules.DatumSet();
            axes.Remember(frame.Matrix,h,middle,frame.Name);
        }
    }

    private bool ProjectedHolePairs(ViewGeometry g,Anchor[] holes,bool h,out double middle,
        out List<(Anchor Left,Anchor Right)> pairs)
    {
        middle=0;
        pairs=null;
        if(holes.Length<2 || !(g.Scale>0) || mainAxes.Count==0) return false;
        var frame=Frame(g.View);
        if(frame.Set==null || !mainAxes.TryGetValue(frame.Set,out var axes) ||
            !axes.TryProject(frame.Matrix,h,out middle,out _)) return false;
        var center=middle;
        var tol=g.Scale*DrawingAnnotationRules.StationTolerance;
        var body=g.Bounds.Inset(g.Border);
        if(!body.Valid || Math.Abs((h?body.X:body.Y)-center)>tol) return false;
        var unique=holes.GroupBy(p=>(Math.Round(p.X/tol),Math.Round(p.Y/tol)))
            .Select(row=>row.OrderByDescending(p=>p.Diameter).First()).ToArray();
        pairs=new List<(Anchor,Anchor)>();
        var right=unique.Where(p=>Coordinate(p,h)>center+tol).ToList();
        foreach(var p in unique.Where(p=>Coordinate(p,h)<center-tol))
        {
            var index=right.FindIndex(q=>DrawingAnnotationRules.MirrorStations(Coordinate(p,h),Coordinate(q,h),
                Coordinate(p,!h),Coordinate(q,!h),p.Diameter,q.Diameter,center,g.Scale));
            if(index<0) return false;
            pairs.Add((p,right[index]));
            right.RemoveAt(index);
        }
        return right.Count==0 && pairs.Count>0;
    }

    private (double[] Start,double[] End) ProjectHoleAxis(ViewGeometry g,ISketchLine line)
    {
        if(line is not ISketchSegment segment || segment.GetSketch() is not ISketch sketch ||
            sketch.ModelToSketchTransform?.Inverse() is not MathTransform transform ||
            line.GetStartPoint2() is not ISketchPoint first || line.GetEndPoint2() is not ISketchPoint last) return default;
        var projection=ReferenceEquals(sketch,g.View.GetSketch()) ? null : g.View.ModelToViewTransform;
        double[] OnSheet(ISketchPoint p)=>Project(new[]{p.X,p.Y,p.Z},transform,projection);
        return (OnSheet(first),OnSheet(last));
    }

    private static bool HoleAxisReference(ViewGeometry g,(double[] Start,double[] End) line,bool horizontal,Anchor hole) =>
        DrawingAnnotationRules.HoleSketchAxis(line.Start,line.End,horizontal,hole.X,hole.Y,hole.Diameter,g.Scale);

    private bool PairedSpan(ViewGeometry g,LinearSpan span,bool h,Anchor a,Anchor b)
    {
        if(span.Horizontal!=h || !DrawingAnnotationRules.SameLinearExtent(span.Start,span.End,
            Coordinate(a,h),Coordinate(b,h),g.Scale*DrawingAnnotationRules.StationTolerance) ||
            (audit?.Overridden(span.Dimension) ?? span.Dimension.GetOverride())) return false;
        if(HasHoleReference(span.Dimension,a,g) && HasHoleReference(span.Dimension,b,g)) return true;
        var refs=g.HoleReferences[span.Dimension];
        if(refs.Length!=2 || refs[0].Entity is not ISketchLine first || refs[1].Entity is not ISketchLine second ||
            ReferenceEquals(first,second) || WitnessOutsideBody(span,g.Bounds.Inset(g.Border),both:true)) return false;
        var line1=ProjectHoleAxis(g,first);
        var line2=ProjectHoleAxis(g,second);
        var matched=DrawingAnnotationRules.TwoHoleAxes(HoleAxisReference(g,line1,h,a),HoleAxisReference(g,line1,h,b),
            HoleAxisReference(g,line2,h,a),HoleAxisReference(g,line2,h,b));
        PluginDiagnosticLog.Record("工程图对称孔距核对",g.View.GetName2()+" · 草图双轴 "+matched);
        return matched;
    }

    private bool LocateSymmetricPairs(ViewGeometry g,Anchor[] holes,bool h,List<string> findings)
    {
        if(!ProjectedHolePairs(g,holes,h,out var center,out var pairs)) return false;
        if(CommonStation(g.View,h) is double existing && !Close(existing,center)) return false;
        var spans=ReadLinearSpans(g.View,g.OriginalDimensions);
        if(!HasFullAxis(g.View,!h,center) && !InsertFullViewCenterline(g,!h,center)) return false;
        var level=2;
        foreach(var row in pairs.GroupBy(pair=>StationKey(pair.Left,h)))
        {
            var (a,b)=row.First();
            var distance=(Coordinate(b,h)-Coordinate(a,h))/g.Scale;
            if(!spans.Any(s=>row.Any(p=>PairedSpan(g,s,h,p.Left,p.Right))) &&
                !AddLinear(g,a.Entity,b.Entity,distance,h,-Offset*level++,fromDatum:true,midpoint:center,
                    verify:d=>HasHoleReference(d,a,g) && HasHoleReference(d,b,g)))
            {
                findings.Add(g.View.GetName2()+" · "+DrawingAnnotationRules.CenterDatumFinding);
                return false;
            }
            foreach(var p in row)
            {
                g.Located.Add((h,StationKey(p.Left,h)));
                g.Located.Add((h,StationKey(p.Right,h)));
            }
            PluginDiagnosticLog.Record("工程图对称基准",g.View.GetName2()+" · "+(h?"X":"Y")+" · 关联孔距 "+Millimetres(distance));
        }
        RememberStation(g.View,h,center);
        g.AxisStation[h?0:1]=center;
        return true;
    }

    private void SeedMainHeight(ViewGeometry front,LinearSpan[] spans)
    {
        if (front==null || front.Scale<=0 || CommonStation(front.View,false).HasValue) return;
        var body=front.Bounds.Inset(front.Border);
        bool Supported(double y) => front.Lines.Any(e=>e.Aligned(true) && e.Length>EntityTolerance &&
            Close(e.Start[1],y) && Close(e.End[1],y));
        if (body.Valid && Supported(body.Bottom) && spans.Any(s=>!s.Horizontal &&
            DrawingAnnotationRules.MainBottomDatum(body.Bottom,body.Top,s.Start,s.End,EntityTolerance) &&
            !s.Dimension.GetOverride() && Supported(s.End))) RememberStation(front.View,false,body.Bottom);
    }

    private void SeedDesignLocations(ViewGeometry[] views)
    {
        if(views.Length==0) return;
        foreach (var geometry in views)
        {
            if (geometry.OriginalDimensions.Length==0 || !geometry.Bounds.Valid ||
                geometry.Circles.Count==0 && geometry!=views[0]) continue;
            var body=geometry.Bounds.Inset(geometry.Border);
            var spans=ReadLinearSpans(geometry.View,geometry.OriginalDimensions);
            if (geometry==views[0]) SeedMainHeight(geometry,spans);
            if (geometry.Circles.Count>0)
                foreach (var span in spans) ReadLocationOrigin(geometry.View,body,span,null);
        }
    }
}
