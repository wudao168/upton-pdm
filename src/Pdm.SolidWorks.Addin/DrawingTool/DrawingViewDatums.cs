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

    // ㉝～㉞ 先读配置，再读文件级设置。名称按图档和配置复用，原生顶点只在本视图选取。
    private readonly Dictionary<DrawingAnnotationRules.DatumSet,(string Name,bool Explicit)> datumNames=new();
    private readonly Dictionary<IView,Anchor?> designatedOrigins=new();

    private Anchor? DesignOrigin(ViewGeometry g)
    {
        if(designatedOrigins.TryGetValue(g.View,out var cached)) return cached;
        var frame=Frame(g.View);
        if(frame.Set==null || g.View.ReferencedDocument is not IPartDoc part ||
            part is not IModelDoc2 model) return null;
        try
        {
            if(!datumNames.TryGetValue(frame.Set,out var setting))
            {
                setting=(DrawingAnnotationRules.HoleDatumProperty,false);
                foreach(var config in new[]{g.View.ReferencedConfiguration ?? "",""}.Distinct())
                {
                    var property=model.Extension.CustomPropertyManager[config];
                    if(property==null) continue;
                    property.Get4(DrawingAnnotationRules.HoleDatumProperty,true,out var raw,out var resolved);
                    if(string.IsNullOrWhiteSpace(raw) && string.IsNullOrWhiteSpace(resolved)) continue;
                    setting=(string.IsNullOrWhiteSpace(resolved)?raw.Trim():resolved.Trim(),true);
                    break;
                }
                datumNames[frame.Set]=setting;
            }
            if(string.IsNullOrEmpty(setting.Name)) return designatedOrigins[g.View]=null;
            var vertex=part.GetEntityByName(setting.Name,(int)swSelectType_e.swSelVERTICES) as IVertex;
            if(vertex==null && !setting.Explicit)
            {
                datumNames[frame.Set]=("",false);
                return designatedOrigins[g.View]=null;
            }
            Anchor anchor=vertex==null?default:FindDatumVertex(g,vertex);
            return designatedOrigins[g.View]=anchor;
        }
        catch(System.Runtime.InteropServices.COMException ex)
        {
            RecordNativeAnnotation("读取指定基准",g.View,ex);
            return designatedOrigins[g.View]=default(Anchor);
        }
    }

    private const string InvalidOrigin=" · D224 指定的孔位公共基准无法关联，请核对配置、命名顶点及当前投影。已保留原定位。";

    private void RegisterBoundary(ViewGeometry g,bool primary,List<string> findings)
    {
        var body=g.SolidBounds.Valid?g.SolidBounds:g.Bounds.Inset(g.Border);
        if(!body.Valid || !(g.Scale>0)) return;
        projectionBodies[g.View]=body;
        if(!primary) return;
        if(DesignOrigin(g) is Anchor declared && declared.Entity==null)
            findings.Add(g.View.GetName2()+InvalidOrigin);
        var frame=Frame(g.View);
        if(frame.Set==null) return;
        if(!perimeterDatums.TryGetValue(frame.Set,out var refs))
            perimeterDatums[frame.Set]=refs=new DrawingAnnotationRules.DatumSet();
        for(int i=0;i<2;i++)
        {
            bool h=i==0;
            var low=h?body.Left:body.Bottom;
            if(EdgeDatum(g,h,low,asEdge:true) is Anchor edge)
                refs.Remember(frame.Matrix,h,Coordinate(edge,h),frame.Name);
        }
    }

    private double? CommonStation(IView view,bool horizontal)
    {
        var frame=Frame(view);
        if(frame.Set==null) return null;
        if(designatedOrigins.TryGetValue(view,out var item) && item is Anchor declared)
            return declared.Entity==null ? null : Coordinate(declared,horizontal);
        if(frame.Set.TryProject(frame.Matrix,horizontal,out var station,out _)) return station;
        if(mainAxes.TryGetValue(frame.Set,out var spindle) && spindle.TryProject(frame.Matrix,horizontal,out var center,out _) &&
            witnessGeometry.TryGetValue(view,out var g) && g.AxisStation[horizontal?0:1] is double local &&
            DrawingAnnotationRules.DatumStation(center,local,g.Scale)) return center;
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

    private Anchor? LocationOrigin(ViewGeometry geometry,bool horizontal,Anchor? fallback,bool ordinary=false)
    {
        if(DesignOrigin(geometry) is Anchor declared) return declared.Entity==null?null:declared;
        var known=CommonStation(geometry.View,horizontal);
        // X23 只在未指定设计或已有共用基准时，按实际投影方向寻找安装端的实体。
        if(!known.HasValue && PinPlan?.PinProfile==true && PinPlan.PinBase!=0 &&
           geometry.View.ReferencedConfiguration==PinPlan.Configuration &&
           geometry.View.ModelToViewTransform?.ArrayData is double[] transform)
        {
            var direction=DrawingAnnotationRules.ViewAxis(transform,horizontal?0:1);
            if(Math.Abs(direction)==PinPlan.Shaft)
            {
                var body=geometry.Bounds.Inset(geometry.Border);
                var stationAtBase=direction==PinPlan.PinBase ? (horizontal?body.Right:body.Top) :
                    (horizontal?body.Left:body.Bottom);
                if(EndRim(stationAtBase) is Anchor baseEdge &&
                    DrawingAnnotationRules.DatumStation(Coordinate(baseEdge,horizontal),stationAtBase,geometry.Scale))
                    return baseEdge;
                if(EdgeDatum(geometry,horizontal,stationAtBase) is Anchor corner &&
                    DrawingAnnotationRules.DatumStation(Coordinate(corner,horizontal),stationAtBase,geometry.Scale))
                    return corner;
            }
        }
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
        if (geometry.AxisStation[horizontal ? 0 : 1] is double axis &&
            DrawingAnnotationRules.OnDatumAxis(axis,axis,geometry.Scale,known))
        {
            var center=geometry.Circles.FirstOrDefault(c=>DrawingAnnotationRules.OnDatumAxis(Coordinate(c,horizontal),axis,geometry.Scale,known) &&
                geometry.AxisStation[horizontal ? 1 : 0] is double cross &&
                DrawingAnnotationRules.OnDatumAxis(Coordinate(c,!horizontal),cross,geometry.Scale,null));
            if (center.Entity!=null) return center;
            if(FullAxisEntity(geometry.View,!horizontal,axis) is object line)
                return new Anchor(line,horizontal?axis:geometry.Bounds.X,horizontal?geometry.Bounds.Y:axis);
        }
        if(ordinary && MachiningEdgeOrigin(geometry,horizontal,known) is Anchor machining)
            return machining;
        if (!known.HasValue)
        {
            // 任意相邻孔或圆弧不能抢占非对称件的下边、左边。保留已核实的回转中心。
            if (fallback is Anchor rim && rim.Axis!=null && ExteriorCylinderRim(rim) &&
                CircleFillsBody(geometry,rim)) return rim;
            return EdgeDatum(geometry,horizontal) ?? (fallback?.Entity is IVertex ? fallback : EndRim(null));
        }
        var station=known.Value;
        bool Matches(Anchor a) => Math.Abs(Coordinate(a,horizontal)-station)<=geometry.Scale*DrawingAnnotationRules.StationTolerance;
        if (fallback.HasValue && Matches(fallback.Value) && fallback.Value.Axis!=null &&
            ExteriorCylinderRim(fallback.Value) && CircleFillsBody(geometry,fallback.Value)) return fallback;
        // 已有基准时只能选同坐标的实体。优先使用边上取得的模型顶点。
        if (EdgeDatum(geometry,horizontal,station) is Anchor endpoint && Matches(endpoint)) return endpoint;
        var match=geometry.Vertices.FirstOrDefault(v=>v.Entity is IVertex && Matches(v));
        return match.Entity==null ? EndRim(station) : match;
    }

    private Anchor? MachiningEdgeOrigin(ViewGeometry geometry,bool horizontal,double? projected)
    {
        if(!geometry.SolidBounds.Valid || SeparateBodies(geometry.View)) return null;
        var solid=geometry.SolidBounds;
        var low=horizontal?solid.Left:solid.Bottom;
        var high=horizontal?solid.Right:solid.Top;
        var frame=Frame(geometry.View);
        if(frame.Set!=null && frame.Set.TryProject(frame.Matrix,horizontal,out var confirmed,out _))
            return EdgeDatum(geometry,horizontal,confirmed,asEdge:true);
        // 图框包围盒只用于判断投影所指的哪一端，测量起点取真实极限处的可见直边。
        var body=geometry.Bounds.Inset(geometry.Border);
        var outlineLow=horizontal?body.Left:body.Bottom;
        var outlineHigh=horizontal?body.Right:body.Top;
        if(projected.HasValue && !DrawingAnnotationRules.DatumStation(projected.Value,low,geometry.Scale) &&
            !DrawingAnnotationRules.DatumStation(projected.Value,high,geometry.Scale) &&
            !DrawingAnnotationRules.DatumStation(projected.Value,outlineLow,geometry.Scale) &&
            !DrawingAnnotationRules.DatumStation(projected.Value,outlineHigh,geometry.Scale)) return null;
        var upper=projected.HasValue && Math.Abs(projected.Value-high)<Math.Abs(projected.Value-low);
        return EdgeDatum(geometry,horizontal,upper?high:low,asEdge:true);
    }

    private static bool KeepsDatumReference(IDisplayDimension dimension,object basis) =>
        dimension.GetAnnotation() is IAnnotation annotation &&
        annotation.GetAttachedEntities3() is object[] pair && pair.Length==2 && pair.Contains(basis);

    private enum DatumPairResult { Unrelated, Verified, Unreadable, WrongSpan }

    private DatumPairResult MachiningPair(ViewGeometry g,LinearSpan span,Anchor hole,Anchor basis,bool h)
    {
        if(span.Horizontal!=h || !HasHoleReference(span.Dimension,hole,g) || basis.Entity==null ||
            (audit?.Attached(span.Annotation)??span.Annotation.GetAttachedEntities3()) is not object[] pair ||
            pair.Length!=2 || !pair.Contains(basis.Entity)) return DatumPairResult.Unrelated;
        var scale=g.Scale;
        var zero=Coordinate(basis,h);
        var station=Coordinate(hole,h);
        if(!(scale>0) || (audit?.Overridden(span.Dimension)??span.Dimension.GetOverride()) ||
            !span.Dimension.ShowDimensionValue) return DatumPairResult.Unreadable;
        var value=audit==null?ReadValue(span.Dimension):audit.ProjectionSpan(span.Dimension);
        if(!(value>0)) return DatumPairResult.Unreadable;
        if(Math.Abs(value-Math.Abs(station-zero)/scale)>DrawingAnnotationRules.StationTolerance)
            return DatumPairResult.WrongSpan;
        return DrawingAnnotationRules.SameLinearExtent(span.Start,span.End,Math.Min(station,zero),Math.Max(station,zero),
            DrawingAnnotationRules.StationTolerance*scale)?DatumPairResult.Verified:DatumPairResult.Unreadable;
    }

    private double? ReadLocationOrigin(IView view,DrawingBounds body,LinearSpan span,List<string> findings,
        double? machiningDatum=null)
    {
        // 必须有真实孔圆与起始实体两种证据。孔间距、尺寸链中段、外形尺寸和壁厚均不用于推断起点。
        var h=span.Horizontal;
        var low=h ? body.Left : body.Bottom;
        var high=h ? body.Right : body.Top;
        var scale=span.CapturedScale>0 ? span.CapturedScale : (audit?.Scale(view) ?? view.ScaleDecimal);
        var atLow=DrawingAnnotationRules.DatumStation(span.Start,machiningDatum??low,scale);
        var atHigh=DrawingAnnotationRules.DatumStation(span.End,machiningDatum??high,scale);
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
        if(designatedOrigins.TryGetValue(view,out var entry) && entry is Anchor declared)
        {
            if(declared.Entity==null) return null;
            if(DrawingAnnotationRules.VerifiedDatumTarget(Coordinate(declared,h),start.Value,witness,
                center.Value,target,scale)) return target;
            if(findings!=null && PlainLinearCandidate(span.Dimension))
                findings.Add(frame.Name+" · D225 普通孔位与指定的公共基准不同，请复核。");
            return null;
        }
        // 原生孔心证据与默认投影边不同，保留带公差的设计尺寸。普通反向尺寸交由补标核实。
        if((machiningDatum??CommonStation(view,h)) is double preferred && !DrawingAnnotationRules.DatumStation(start.Value,preferred,scale) &&
            !frame.Set.TryProject(frame.Matrix,h,out _,out _) && PlainLinearCandidate(span.Dimension))
        {
            if(findings!=null) findings.Add(frame.Name+" · D225 孔位与主投影的实体基准不同，请复核视图方向。");
            return null;
        }
        // 普通右边距、上边距不得抢占整张图的公共基准。
        if (atHigh && PlainLinearCandidate(span.Dimension) && !(machiningDatum??CommonStation(view,h)).HasValue)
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

    private bool SplitRimCenter(ViewGeometry g,DrawingBounds body,bool horizontal)
    {
        if(g.Arcs.Count<2 || g.Circles.Count==0) return false;
        var i=horizontal?0:1;
        var low=horizontal?body.Left:body.Bottom;
        var high=horizontal?body.Right:body.Top;
        var cross=horizontal?body.Y:body.X;
        var arcs=g.Arcs.Where(a=>a.TrueShape && Close(a.Center[1-i],cross) &&
            DrawingAnnotationRules.OverallCylinder(a.Center[i],a.Radius*2,g.Scale,low,high)).ToArray();
        if(arcs.Length<2) return false;
        var known=CommonStation(g.View,horizontal);
        double Cosine(ProjectedArc a)=>(a.Midpoint[i]-a.Center[i])/(a.Radius*g.Scale);
        foreach(var left in arcs.Where(a=>Cosine(a)<0))
        foreach(var right in arcs.Where(a=>Cosine(a)>0))
            if(DrawingAnnotationRules.SplitRimDatum(left.Center[i],left.Radius*2,g.Scale,low,high,
                known,Cosine(left),left.Sweep,Cosine(right),right.Sweep) &&
                SameAxis(left.Rim.Axis,right.Rim.Axis) && AxisDistance(left.Rim.Axis,right.Rim.Axis)<=DrawingAnnotationRules.StationTolerance &&
                g.Circles.Any(c=>SameAxis(c.Axis,left.Rim.Axis) && CylinderRim(c)) &&
                ExteriorCylinderRim(left.Rim) && ExteriorCylinderRim(right.Rim)) return true;
        return false;
    }

    // 核实完整投影后先立对称基准，避免普通单边孔距抢占同轴基准。
    private void PrepareMirrorLocations(ViewGeometry g,List<string> findings)
    {
        var body=g.Bounds.Inset(g.Border);
        if(!body.Valid || !(g.Scale>0) || g.View.IsCropped() || g.View.IsBroken() ||
            g.View.GetBreakOutSectionCount()!=0 || g.LinkedLocations || g.OriginalDimensions.Any(IsOrdinate) ||
            OrdinaryBodies(g.View)?.Separate==true || DesignOrigin(g)!=null) return;
        if(DrawingAnnotationRules.PreferChain(g.Circles.Count))
        {
            var hub=FindMainCircle(g);
            if(DenseLocationSide(g,InteriorCircles(g,hub),hub??CornerDatum(g))) return;
        }
        var frame=Frame(g.View);
        if(frame.Set==null) return;
        var tol=DrawingAnnotationRules.StationTolerance*g.Scale;
        var bores=g.Circles.Where(c=>c.Entity is IEdge && !ExteriorCylinderRim(c)).ToArray();
        foreach(var h in new[]{true,false})
        {
            int i=h?0:1;
            var center=h?body.X:body.Y;
            var low=h?body.Left:body.Bottom;
            var high=h?body.Right:body.Top;
            if(frame.Set.TryProject(frame.Matrix,h,out var known,out _) && Math.Abs(known-center)>tol ||
                !MirrorProfile(g,body,!h)) continue;
            var boss=g.Lines.FirstOrDefault(e=>e.Aligned(h) && DrawingAnnotationRules.CenteredFeatureSpan(low,high,
                Math.Min(e.Start[i],e.End[i]),Math.Max(e.Start[i],e.End[i]),tol) &&
                new[]{e.Start[i],e.End[i]}.All(x=>g.Lines.Any(w=>w.Aligned(!h) && w.Touches(e) && Math.Abs(w.Start[i]-x)<=tol)));
            if(bores.Length==0 && boss.Entity==null) continue;
            if(!HasFullAxis(g.View,!h,center) && (audit!=null || !InsertFullViewCenterline(g,!h,center) || !HasFullAxis(g.View,!h,center)))
            {
                findings.Add(g.View.GetName2()+" · D263 请补充贯穿对称轮廓的"+(h?"纵向":"横向")+"中心线。");
                continue;
            }
            if(!mainAxes.TryGetValue(frame.Set,out var axes)) mainAxes[frame.Set]=axes=new DrawingAnnotationRules.DatumSet();
            axes.Remember(frame.Matrix,h,center,frame.Name);
            if(bores.Length==0) continue;
            g.AxisStation[i]=center;
            RememberStation(g.View,h,center);
            var onAxis=bores.Where(p=>Math.Abs(Coordinate(p,h)-center)<=tol).ToArray();
            if(onAxis.Length==0) continue;
            var spans=g.OriginalLocationSpans??=ReadLinearSpans(g.View,g.OriginalDimensions);
            if(!spans.Any(s=>s.Horizontal==h && DrawingAnnotationRules.SameLinearExtent(low,high,s.Start,s.End,tol) &&
                !s.Annotation.IsDangling() && !s.Dimension.GetOverride() && s.Dimension.ShowDimensionValue)) continue;
            foreach(var s in spans.Where(s=>s.Horizontal==h && !ChainControl(s) &&
                (DatumHoleSpan(g,onAxis,s,h,low) || DatumHoleSpan(g,onAxis,s,h,high))))
                if(audit==null && CanReplacePlainDimension(s.Dimension)) HideDimension(s.Dimension);
                else findings.Add(g.View.GetName2()+" · D263 居中孔已有中心线和总宽，请核对重复半距。");
        }
    }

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
            var split=SplitRimCenter(front,body,h);
            if(!split && !MirrorProfile(front,body,!h)) continue;
            // 同组孔心镜像且外围轮廓已核实，才把该方向交给后续实体孔距核对。
            var pair=front.Circles.Any(a=>Coordinate(a,h)<middle-DrawingAnnotationRules.StationTolerance*front.Scale &&
                front.Circles.Any(b=>DrawingAnnotationRules.MirrorStations(Coordinate(a,h),Coordinate(b,h),
                    Coordinate(a,!h),Coordinate(b,!h),a.Diameter,b.Diameter,middle,front.Scale) &&
                    front.OpeningFor(a).Face is IFace2 face && ReferenceEquals(front.OpeningFor(b).Face,face)));
            // 单独的矩形包络不足以证明中心是设计基准，核对中间特征及其两侧实体。
            if(!split && !pair && !front.Lines.Any(e=>e.Aligned(h) && DrawingAnnotationRules.CenteredFeatureSpan(low,high,
                Math.Min(e.Start[i],e.End[i]),Math.Max(e.Start[i],e.End[i]),front.Scale*DrawingAnnotationRules.StationTolerance)
                && front.Lines.Any(a=>a.Aligned(!h) && a.Touches(e) && Close(a.Start[i],e.Start[i]))
                && front.Lines.Any(a=>a.Aligned(!h) && a.Touches(e) && Close(a.Start[i],e.End[i]))) &&
                !HasFullAxis(front.View,!h,middle)) continue;
            var frame=Frame(front.View);
            if(frame.Set==null) continue;
            if(!mainAxes.TryGetValue(frame.Set,out var axes)) mainAxes[frame.Set]=axes=new DrawingAnnotationRules.DatumSet();
            axes.Remember(frame.Matrix,h,middle,frame.Name);
            if(DrawingAnnotationRules.CenterRowDatum(front.Circles.Select(c=>Coordinate(c,h)),middle,
                front.Scale,CommonStation(front.View,h)) && HasFullAxis(front.View,!h,middle))
                front.AxisStation[i]=middle;
        }
    }

    private bool ProjectedHolePairs(ViewGeometry g,Anchor[] holes,bool h,out double middle,
        out List<(Anchor Left,Anchor Right)> pairs)
    {
        middle=0;
        pairs=null;
        if(holes.Length<2 || !(g.Scale>0)) return false;
        var frame=Frame(g.View);
        if(frame.Set==null) return false;
        var tol=g.Scale*DrawingAnnotationRules.StationTolerance;
        var body=g.Bounds.Inset(g.Border);
        if(!body.Valid) return false;
        var center=h?body.X:body.Y;
        if(DesignOrigin(g) is Anchor specified && (specified.Entity==null ||
            !DrawingAnnotationRules.DatumStation(Coordinate(specified,h),center,g.Scale))) return false;
        if(frame.Set.TryProject(frame.Matrix,h,out var datum,out _) && Math.Abs(datum-center)>tol) return false;
        var seeded=mainAxes.TryGetValue(frame.Set,out var axes) && axes.TryProject(frame.Matrix,h,out middle,out _);
        if(seeded && Math.Abs(middle-center)>tol) return false;
        // D159 端面独有的轴向不一定能从主图投出。需有实体外圆或同轴分段外弧，不能仅凭外框居中。
        if(!seeded && !g.Circles.Any(c=>Math.Abs(c.X-body.X)<=tol && Math.Abs(c.Y-body.Y)<=tol &&
            CylinderRim(c) && (ExteriorCylinderRim(c) || g.Arcs.Any(a=>a.TrueShape &&
                SameAxis(a.Rim.Axis,c.Axis) && ExteriorCylinderRim(a.Rim))))) return false;
        middle=center;
        var unique=holes.GroupBy(p=>(Math.Round(p.X/tol),Math.Round(p.Y/tol)))
            .Select(row=>row.OrderByDescending(p=>p.Diameter).First()).ToArray();
        pairs=new List<(Anchor,Anchor)>();
        var right=unique.Where(p=>Coordinate(p,h)>center+tol).ToList();
        foreach(var p in unique.Where(p=>Coordinate(p,h)<center-tol))
        {
            var index=right.FindIndex(q=>DrawingAnnotationRules.MirrorStations(Coordinate(p,h),Coordinate(q,h),
                Coordinate(p,!h),Coordinate(q,!h),p.Diameter,q.Diameter,center,g.Scale));
            if(index<0) continue;
            if(!seeded && (g.OpeningFor(p).Face is not IFace2 face ||
                !ReferenceEquals(g.OpeningFor(right[index]).Face,face))) continue;
            pairs.Add((p,right[index]));
            right.RemoveAt(index);
        }
        if(pairs.Count==0) return false;
        if(!seeded)
        {
            if(axes==null) mainAxes[frame.Set]=axes=new DrawingAnnotationRules.DatumSet();
            if(!axes.Remember(frame.Matrix,h,center,frame.Name)) return false;
        }
        return true;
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
        if(CommonStation(g.View,h) is double existing &&
            !DrawingAnnotationRules.DatumStation(existing,center,g.Scale)) return false;
        var spans=g.OriginalLocationSpans??=ReadLinearSpans(g.View,g.OriginalDimensions);
        if(!HasFullAxis(g.View,!h,center) &&
            (!InsertFullViewCenterline(g,!h,center) || !HasFullAxis(g.View,!h,center)))
        {
            findings.Add(g.View.GetName2()+" · D263 对称孔组的贯穿中心线未核实，保留原定位。");
            return false;
        }
        var nextOffset=2*Offset;
        foreach(var row in pairs.GroupBy(pair=>StationKey(g,pair.Left,h)))
        {
            var (a,b)=row.First();
            var distance=(Coordinate(b,h)-Coordinate(a,h))/g.Scale;
            if(!spans.Any(s=>row.Any(p=>PairedSpan(g,s,h,p.Left,p.Right))))
            {
                var offset=DrawingAnnotationRules.PairedHoleOffset(nextOffset,Coordinate(a,h),Coordinate(b,h),
                    spans.Where(s=>s.Horizontal==h).Select(s=>(s.Start,s.End,h ?
                        g.Bounds.Bottom-s.Position[1] : s.Position[0]-g.Bounds.Right)));
                if(offset>nextOffset)
                    PluginDiagnosticLog.Record("工程图孔距预排",g.View.GetName2()+" · 外层 "+Millimetres(offset));
                if(!AddLinear(g,a.Entity,b.Entity,distance,h,-offset,fromDatum:true,midpoint:center,
                    verify:d=>HasHoleReference(d,a,g) && HasHoleReference(d,b,g)))
                {
                    findings.Add(g.View.GetName2()+" · "+DrawingAnnotationRules.CenterDatumFinding);
                    return false;
                }
                nextOffset=offset+Offset;
            }
            // 仅在贯穿轴与双孔引用均已核实后撤销本组普通偏距。其他孔位、关键和公差尺寸独立保留。
            var members=row.SelectMany(p=>new[]{p.Left,p.Right}).ToArray();
            var body=g.Bounds.Inset(g.Border);
            foreach(var s in spans.Where(s=>s.Horizontal==h && members.Any(m=>HasHoleReference(s.Dimension,m,g)) &&
                (DatumHoleSpan(g,members,s,h,center) || DatumHoleSpan(g,members,s,h,h?body.Left:body.Bottom) ||
                 DatumHoleSpan(g,members,s,h,h?body.Right:body.Top))))
                HideDimension(s.Dimension);
            foreach(var p in row)
            {
                g.Located.Add((h,StationKey(g,p.Left,h)));
                g.Located.Add((h,StationKey(g,p.Right,h)));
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
        var body=front.SolidBounds.Valid?front.SolidBounds:front.Bounds.Inset(front.Border);
        if(EdgeDatum(front,false,body.Bottom,asEdge:true) is not Anchor baseEdge) return;
        var zero=baseEdge.Y;
        bool Supported(double y) => front.Lines.Any(e=>e.Aligned(true) && e.Length>EntityTolerance &&
            Close(e.Start[1],y) && Close(e.End[1],y));
        if (body.Valid && spans.Any(s=>!s.Horizontal &&
            DrawingAnnotationRules.MainBottomDatum(zero,body.Top,s.Start,s.End,EntityTolerance) &&
            !s.Dimension.GetOverride() && Supported(s.End))) RememberStation(front.View,false,zero);
    }

    private void SeedDesignLocations(ViewGeometry[] views)
    {
        if(views.Length==0) return;
        foreach (var geometry in views)
        {
            if (geometry.OriginalDimensions.Length==0 || !geometry.Bounds.Valid ||
                geometry.Circles.Count==0 && geometry!=views[0]) continue;
            var body=geometry.SolidBounds.Valid?geometry.SolidBounds:geometry.Bounds.Inset(geometry.Border);
            var spans=geometry.OriginalLocationSpans??=ReadLinearSpans(geometry.View,geometry.OriginalDimensions);
            if (geometry==views[0]) SeedMainHeight(geometry,spans);
            if (geometry.Circles.Count>0)
                foreach (var span in spans) ReadLocationOrigin(geometry.View,body,span,null);
        }
    }
}
