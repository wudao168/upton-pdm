using System;
using System.Collections.Generic;
using System.Linq;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using Rules = Upton.Pdm.SolidWorks.Drawing.DrawingAnnotationRules;

namespace Upton.Pdm.SolidWorks.Drawing;

internal sealed partial class DrawingDimensioner
{
    private sealed partial class ViewGeometry
    {
        // 只在一次读图的可见边快照内复用。切换图纸、配置、重建和复开后均读取新视图。
        internal (ProjectedArc First,ProjectedArc Second,ProjectedEdge Left,ProjectedEdge Right)[] DetectedSlots;
        internal (ProjectedArc First,ProjectedArc Second,ProjectedEdge Left,ProjectedEdge Right)[] MeasuredSlots;
        internal Anchor[] RoutedHoles;
        internal readonly List<(bool Horizontal,double Origin,double Point)> SlotPositions=new();
    }

    private static (ProjectedArc First,ProjectedArc Second,ProjectedEdge Left,ProjectedEdge Right)[] TrueSlots(ViewGeometry view)=>
        view.MeasuredSlots ??= Slots(view).Where(s=>TrueSlotFace(view,s.First,s.Second,s.Left,s.Right)).ToArray();

    private bool LinearOrOrdinate(IDisplayDimension d) =>
        (audit?.Kind(d) ?? (swDimensionType_e)d.Type2) is swDimensionType_e.swHorOrdinateDimension or
        swDimensionType_e.swVertOrdinateDimension or swDimensionType_e.swOrdinateDimension or
        swDimensionType_e.swHorLinearDimension or swDimensionType_e.swVertLinearDimension or swDimensionType_e.swLinearDimension;

    // 只读取能与孔位匹配的尺寸。外形尺寸不占用孔位读数区，仍由现有引线相交检查处理。
    private Rules.HoleRoute HoleRouting(ViewGeometry geometry,IDisplayDimension[] dimensions)
    {
        if (geometry.Circles.Count<Rules.MinimumChainHoleCount) return default;
        var holes=geometry.RoutedHoles ??= InteriorCircles(geometry,null);
        if (holes.Length<Rules.MinimumChainHoleCount) return default;
        var readings=new List<(double X,double Y)>();
        foreach (var d in dimensions)
        {
            var kind=audit?.Kind(d) ?? (swDimensionType_e)d.Type2;
            var ordinate=kind is swDimensionType_e.swOrdinateDimension or swDimensionType_e.swHorOrdinateDimension or swDimensionType_e.swVertOrdinateDimension;
            if(!ordinate && kind is not (swDimensionType_e.swHorLinearDimension or swDimensionType_e.swVertLinearDimension or swDimensionType_e.swLinearDimension)) continue;
            var a=audit==null ? d.GetAnnotation() as IAnnotation : audit.Annotation(d);
            if (a==null || (audit?.Dangling(a) ?? a.IsDangling()) ||
                audit==null && a.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden ||
                !ordinate && !holes.Any(h=>HasHoleReference(d,h,geometry)) ||
                (audit==null ? a.GetPosition() as double[] : audit.Position(d)) is not double[] p || p.Length<2) continue;
            readings.Add((p[0],p[1]));
        }
        var b=geometry.Bounds;
        return new Rules.HoleRoute(holes.Select(h=>(h.X,h.Y)).ToArray(),Rules.StationTolerance*geometry.Scale,
            readings.ToArray(),b.Left,b.Bottom,b.Right,b.Top);
    }

    // H01～H06 在同一模型、配置、视图的只读快照上按孔心核对。仅复用已核实的同站位置。
    private readonly Dictionary<Rules.DatumSet,List<double[]>> tableExits=new();

    private readonly Dictionary<Rules.DatumSet,List<double[]>> locatedThroughEnds=new();

    private static Anchor SlotAnchor(ProjectedArc arc) =>
        new Anchor(arc.Edge,arc.Center[0],arc.Center[1],2*arc.Radius,ArcCircle(arc.Edge));

    private bool DatumHoleSpan(ViewGeometry view,Anchor[] holes,LinearSpan span,bool h,double origin)
    {
        var tolerance=Rules.StationTolerance*view.Scale;
        if(span.Horizontal!=h) return false;
        var pair=audit?.Attached(span.Annotation) ?? span.Annotation.GetAttachedEntities3() as object[] ?? Array.Empty<object>();
        bool Linked(double at)=>holes.Any(p=>Math.Abs(Coordinate(p,h)-at)<=tolerance &&
            (pair.Length==2 && HasHoleReference(span.Dimension,p,view) ||
             pair.Length==0 && Rules.StationTouches(span.WitnessLines,h,at,Coordinate(p,!h),view.Scale,
                 p.Diameter*view.Scale/2,WitnessGap())));
        bool first=Linked(span.Start),last=Linked(span.End);
        return (Rules.RailCoversSpan(Math.Abs(span.Start-origin)<=tolerance,first,last) ||
            Rules.RailCoversSpan(Math.Abs(span.End-origin)<=tolerance,last,first)) && PlainLinearCandidate(span.Dimension);
    }

    private void ConsolidateHoleLocations(ViewGeometry view)
    {
        var name=view.View.GetName2();
        var axes=verifiedOrdinateAxes.Where(a=>a.View==name).ToArray();
        if(axes.Length==0) return;
        var holes=InteriorCircles(view,null);
        // 孔表草稿只有在保存后所有孔号、成对坐标和图档关联都通过时才提交。
        var tabulated=view.View==tableParent && tableHoles!=null ? holes.Where(p=>TableContains(view,p)).ToArray() : Array.Empty<Anchor>();
        var tolerance=Rules.StationTolerance*view.Scale;
        var spans=ReadLinearSpans(view.View,Dimensions(view.View).Where(d=>!IsOrdinate(d)).ToArray());
        foreach(var span in spans)
        {
            var h=span.Horizontal;
            int kind=(int)(h?swDimensionType_e.swHorOrdinateDimension:swDimensionType_e.swVertOrdinateDimension);
            foreach(var group in axes.Where(a=>a.Direction==kind).GroupBy(a=>a.Origin))
            {
                var zero=group.Key;
                bool Covered(double at)=>Math.Abs(at-zero)<=tolerance ||
                    group.Any(axis=>axis.Stations.Any(s=>Math.Abs(s-at)<=tolerance));
                if(!(tabulated.Length>0 && DatumHoleSpan(view,tabulated,span,h,zero)) &&
                    !(Covered(span.Start) && Covered(span.End) && DatumHoleSpan(view,holes,span,h,zero))) continue;
                HideDimension(span.Dimension);
                PluginDiagnosticLog.Record("工程图孔位并链",name+" · "+(h?"X":"Y")+" · "+Millimetres((span.End-span.Start)/view.Scale));
                break;
            }
        }
    }

    private void CheckPositionCoverage(ViewGeometry view, Anchor[] holes, IDisplayDimension[] dimensions,
        string label,List<string> findings,bool table,List<(Anchor[] Row,bool Horizontal)> rows)
    {
        if(!(view.Scale>0)) return;
        var slots=TrueSlots(view);
        var actual=holes.Where(h=>view.InternalCircle(h) || CounterboreCircle(view,h) ||
            Profile(view,h)!=null).OrderByDescending(h=>h.Y).ThenBy(h=>h.X).ToArray();
        var bounds=view.Bounds.Inset(view.Border);
        var tolerance=Rules.StationTolerance*view.Scale;
        var name=view.View.GetName2();
        var plan=audit.MainPlan.Where(p=>p.View==name).ToArray();
        if(actual.Length==0 && slots.Length==0 && plan.Length==0) return;
        var frame=Frame(view.View).Set;
        List<double[]> exits=null;
        if(frame!=null && table)
        {
            var verified=new List<double[]>();
            foreach(var p in actual)
            {
                var profile=Profile(view,p);
                if(profile?.End!=Rules.HoleEnd.Through) continue;
                var exit=profile.Reverse?.Mouth.Axis ?? profile.ExitCircle;
                if(exit!=null) verified.Add(exit);
            }
            tableExits[frame]=verified;
        }
        else if(frame!=null) tableExits.TryGetValue(frame,out exits);
        var spans=ReadLinearSpans(view.View,dimensions);
        var indexed=view.Indexed;
        var confirmed=new[]{new List<double>(),new List<double>()};
        var center=FindMainCircle(view);
        var railSize=dimensions.Where(d=>audit.Kind(d) is swDimensionType_e.swHorOrdinateDimension or
                swDimensionType_e.swVertOrdinateDimension).Where(d=>!audit.Overridden(d) && !audit.Dangling(audit.Annotation(d)))
            .GroupBy(d=>audit.Kind(d)).Select(g=>g.Count()).DefaultIfEmpty().Max();
        var points=new List<Anchor>(actual);
        foreach(var slot in slots)
        {
            points.Add(SlotAnchor(slot.First));
            points.Add(SlotAnchor(slot.Second));
        }
        for(int i=0;i<2;i++)
        {
            var h=i==0;
            var known=confirmed[i];
            if(!table)
            foreach(var s in spans.Where(s=>s.Horizontal==h && !audit.Overridden(s.Dimension)))
            {
                if(ReadLocationOrigin(view.View,bounds,s,null) is double station &&
                    actual.Any(p=>Math.Abs(Coordinate(p,h)-station)<=tolerance && HasHoleReference(s.Dimension,p,view)))
                    known.Add(station);
            }
            var origin=CommonStation(view.View,h) ?? (h?bounds.Left:bounds.Bottom);
            if(!table && ProjectedHolePairs(view,actual,h,out var axisCenter,out var paired))
            {
                var axisShown=HasFullAxis(view.View,!h,axisCenter);
                if(!axisShown) PluginDiagnosticLog.Record("工程图对称孔距核对",label+" · 缺贯穿中心线 "+axisCenter);
                var missingPair=false;
                foreach(var row in paired.GroupBy(p=>StationKey(p.Left,h)))
                {
                    if(!axisShown || !spans.Any(s=>row.Any(p=>PairedSpan(view,s,h,p.Left,p.Right))))
                    {
                        missingPair=true;
                        continue;
                    }
                    known.Add(Coordinate(row.First().Left,h));
                    known.Add(Coordinate(row.First().Right,h));
                }
                if(missingPair) findings.Add(label+" · "+(h?"X":"Y")+" · "+Rules.CenterDatumFinding);
            }
            if(ReverseHoleLocations(view,actual,spans,h).Any())
                findings.Add(label+" · "+(h?"X":"Y")+" · "+Rules.OppositeDatumFinding);
            if(Rules.LinkPerimeter(0,railSize) && Rules.MixedPerimeter(railSize,
                spans.Any(s=>DatumHoleSpan(view,actual,s,h,origin))))
                findings.Add(label+" · "+(h?"X":"Y")+" · "+Rules.MixedPerimeterFinding);
            var main=ConfirmedStations(view,points,h,origin,dimensions,spans);
            known.AddRange(main);
            foreach(var position in view.SlotPositions)
                if(position.Horizontal==h && Math.Abs(position.Origin-origin)<=tolerance) known.Add(position.Point);
            var middle=h?bounds.X:bounds.Y;
            if(points.Any(p=>Math.Abs(Coordinate(p,h)-middle)<=tolerance) && HasFullAxis(view.View,!h,middle))
                known.Add(middle);
            known.AddRange(DetailLocations(view,actual,h,origin));
            if(center.HasValue && !CommonStation(view.View,h).HasValue)
            {
                var axis=Coordinate(center.Value,h);
                known.AddRange(ConfirmedStations(view,points,h,axis,dimensions,spans));
                known.Add(axis);
            }
            known.Add(origin);
            if(!table && actual.Length>0 && actual.Length<=Rules.ChainSideThreshold &&
                actual.Any(p=>!known.Any(v=>Math.Abs(v-Coordinate(p,h))<=tolerance)))
                PluginDiagnosticLog.Record("工程图基准回读",label+" · "+(h?"X":"Y")+" · 基准 "+origin+
                    " · 孔 "+string.Join("/",actual.Select(p=>Coordinate(p,h)))+
                    " · 线性 "+string.Join("/",spans.Where(s=>s.Horizontal==h).Select(s=>s.Start+"~"+s.End))+
                    " · 已核实 "+string.Join("/",known));
            var targets=plan.Where(p=>p.Horizontal==h).Select(p=>p.Offset).Distinct().ToArray();
            var expected=targets.Select(n=>origin+n*view.Scale).ToArray();
            var missing=Rules.PendingLocations(expected,main,view.Scale);
            if(expected.Length>0)
                PluginDiagnosticLog.Record("工程图复开主图定位",label+" · "+(h?"X":"Y")+" 已核实 "+
                    (expected.Length-missing.Length)+"/"+expected.Length+" · 孔表已核实 "+table);
            if(missing.Length>0)
                findings.Add(label+" · "+Rules.MainPlanFinding+" "+(h?"X":"Y")+" "+string.Join("、",missing.Select(n=>Millimetres(targets[n]))));
        }
        bool Found(Anchor p,int i)=>confirmed[i].Any(v=>Math.Abs(v-Coordinate(p,i==0))<=tolerance);
        foreach(var row in rows)
        {
            var i=row.Horizontal?0:1;
            var first=row.Row.First();
            if(Rules.RowLocation(true,Found(first,i) || Found(row.Row.Last(),i),Found(first,1-i)))
                confirmed[i].AddRange(row.Row.Select(p=>Coordinate(p,row.Horizontal)));
        }
        var missingItems=new List<string>();
        if(!table)
        for(int n=0;n<actual.Length;n++)
        {
            var p=actual[n];
            if(indexed.Any(r=>SameCenter(r,p)) || exits!=null && Rules.UniqueExit(exits,p.Axis)) continue;
            var x=Found(p,0);
            var y=Found(p,1);
            if(x && y)
            {
                if(frame!=null && !Auxiliary(view.View) && Profile(view,p) is HoleProfile proven &&
                    Rules.ReuseThroughLocation(true,proven.End==Rules.HoleEnd.Through,
                        proven.Extent==Rules.WallExtent.Through && string.IsNullOrEmpty(proven.Scope),
                        proven.Reverse.HasValue || proven.Diagonal,true,
                        (proven.OppositeRim??proven.ExitCircle)!=null))
                {
                    if(!locatedThroughEnds.TryGetValue(frame,out var list)) locatedThroughEnds[frame]=list=new List<double[]>();
                    list.Add(proven.OppositeRim??proven.ExitCircle);
                }
                continue;
            }
            if(frame!=null && locatedThroughEnds.TryGetValue(frame,out var otherEnds) &&
                Auxiliary(view.View) && Rules.UniqueExit(otherEnds,p.Axis)) continue;
            var profile=Profile(view,p);
            var owner=profile?.Wall==null?null:view.Owner(profile.Wall);
            var tap=owner!=null && view.WizardKind(owner)?.StartsWith("swTap",StringComparison.Ordinal)==true;
            var reason=Rules.MissingHole(CounterboreCircle(view,p) || profile?.Reverse!=null?"沉孔":tap?"螺纹孔":"孔",n+1,x,y);
            if(reason.Length>0) missingItems.Add(reason+"（距左 "+Millimetres((p.X-bounds.Left)/view.Scale)+
                "，距底 "+Millimetres((p.Y-bounds.Bottom)/view.Scale)+"）");
        }
        for(int n=0;n<slots.Length;n++)
        {
            var a=points[actual.Length+n*2];
            var b=points[actual.Length+n*2+1];
            var reason=Rules.MissingHole("腰形孔",n+1,Found(a,0) || Found(b,0),Found(a,1) || Found(b,1));
            if(reason.Length>0) missingItems.Add(reason);
        }
        if(missingItems.Count>0) findings.Add(label+" · "+Rules.HoleCoverageFinding+" "+string.Join("；",missingItems));
    }

    private void CheckHoleRows(ViewGeometry view,Anchor[] holes,IDisplayDimension[] dimensions,string label,List<string> findings,bool table)
    {
        if(table)
        {
            var bounds=view.Bounds.Inset(view.Border);
            var missing=false;
            var singleSide=false;
            foreach(var h in new[]{true,false})
            {
                var origin=h?bounds.Left:bounds.Bottom;
                var tolerance=Rules.StationTolerance*view.Scale;
                var kind=h?swDimensionType_e.swHorOrdinateDimension:swDimensionType_e.swVertOrdinateDimension;
                var sides=new HashSet<int>();
                void ReadSide(double[] p)
                {
                    if(p==null || p.Length<2) return;
                    var value=p[h?1:0];
                    if(value<(h?bounds.Bottom:bounds.Left)) sides.Add(-1);
                    if(value>(h?bounds.Top:bounds.Right)) sides.Add(1);
                }
                var zeros=dimensions.Where(d=>audit.Kind(d)==swDimensionType_e.swOrdinateDimension &&
                    !audit.Overridden(d) && Math.Abs(audit.Value(d))<=Rules.StationTolerance &&
                    audit.Witnesses.TryGetValue(d,out var zero) && Rules.RailWitness(zero.Lines,h,origin,view.Scale))
                    .Select(d=>audit.Position(d)[h?1:0]).ToArray();
                foreach(var d in dimensions.Where(d=>audit.Kind(d)==kind && !audit.Overridden(d)))
                {
                    var pos=audit.Position(d);
                    if(pos?.Length<2 || pos==null || !zeros.Any(z=>Math.Abs(z-pos[h?1:0])<=Rules.ContactTolerance)) continue;
                    var measured=audit.Value(d);
                    if(holes.Any(p=>Rules.StationMatches(Coordinate(p,h),origin,measured,view.Scale) &&
                        (HasHoleReference(d,p,view) || audit.Witnesses.TryGetValue(d,out var w) &&
                        Rules.RailWitness(w.Lines,h,Coordinate(p,h),view.Scale) && audit.Annotation(d).GetAttachedEntityCount3()==2)))
                        ReadSide(pos);
                }

                missing|=sides.Count==0;
                singleSide|=sides.Count==1 && holes.Select(p=>StationKey(p,h)).Distinct().Count()>=2*Rules.ChainPair;
            }
            if(missing) findings.Add(label+" · "+Rules.MissingMainStations);
            else if(singleSide) findings.Add(label+" · "+Rules.MissingPerimeter);
        }

        if (holes.Length>=4 && dimensions.Any(IsOrdinate))
        {
            foreach(var horizontal in new[]{true,false})
            {
                var stations=holes.Select(h=>Math.Round(Coordinate(h,horizontal)/(Rules.StationTolerance*view.Scale))*
                    Rules.StationTolerance*view.Scale).Distinct().ToArray();
                if (table || !Rules.OverfullStations(stations)) continue;
                var kind=horizontal ? swDimensionType_e.swHorOrdinateDimension : swDimensionType_e.swVertOrdinateDimension;
                var count=dimensions.Count(d=>audit.Kind(d)==kind);
                if (count>0 && count<stations.Length)
                    findings.Add(label+" · "+(horizontal?"水平":"垂直")+"孔位密集，已分区标注，请核对其余孔位的定位尺寸。");
            }
            var actual=holes.Where(view.InternalCircle).ToArray();
            foreach (var horizontal in new[] {true,false})
            {
                var sides=OrdinateSides(view,actual,horizontal);
                if (sides.Length==0 || sides[0]==0) continue;
                var kind=horizontal ? swDimensionType_e.swHorOrdinateDimension : swDimensionType_e.swVertOrdinateDimension;
                var axis=dimensions.Where(d=>audit.Kind(d)==kind).ToArray();
                if (axis.Length==0) continue;
                var used=new HashSet<int>();
                var inward=false;
                int Side(double[] p)
                {
                    var v=p[horizontal?1:0];
                    if (v<(horizontal ? view.Bounds.Bottom : view.Bounds.Left)) return -1;
                    return v>(horizontal ? view.Bounds.Top : view.Bounds.Right) ? 1 : 0;
                }
                foreach (var d in axis)
                {
                    if (audit.Position(d) is not double[] p || p.Length<2) continue;
                    var side=Side(p);
                    if (side==0) continue;
                    var index=Array.FindIndex(actual,h=>HasHoleReference(d,h,view));
                    if (index>=0)
                    {
                        used.Add(sides[index]);
                        inward|=side!=sides[index];
                    }
                }
                if (inward && used.Count>1)
                    findings.Add(label+" · HS01 多排孔共用基准时请按就近外侧引出"+(horizontal?"水平":"垂直")+"坐标。");
                if (used.Count<2) continue;
                var zeros=dimensions.Where(d=>audit.Kind(d)==swDimensionType_e.swOrdinateDimension && EquivalentValue(audit.Value(d),0))
                    .Select(d=>audit.Annotation(d)).Where(a=>a.GetPosition() is double[] p && p.Length>=2 && Side(p)!=0)
                    .Select(a=>(a.GetAttachedEntities3() as object[])?.OfType<IVertex>().FirstOrDefault()?.GetPoint() as double[])
                    .Where(p=>p?.Length>=3).ToArray();
                if (zeros.Length<2 || zeros.Any(p=>Enumerable.Range(0,3).Any(i=>Math.Abs(p[i]-zeros[0][i])>Rules.StationTolerance)))
                    findings.Add(label+" · HS01 请核对两排坐标零点是否均关联同一个实体基准。");
            }
        }
        var route=HoleRouting(view,dimensions);
        if (route.Dense && dimensions.Any(d=>(audit.Kind(d)==swDimensionType_e.swDiameterDimension || audit.Callout(d)) &&
            audit.Position(d) is double[] p && p.Length>=2 &&
            holes.Any(h=>route.Penalty(h.X,h.Y,p[0],p[1])>=2 && HasHoleReference(d,h,view))))
            findings.Add(label+" · HS02 孔规格与孔位读数集中在同一侧，请核对两端或外层的空位。");

        if (view.ObliqueCircles==0 || view.View.IsFlatPatternView()) return;
        var matrix=view.View.ModelToViewTransform?.ArrayData as double[];
        foreach (var d in dimensions.Where(LinearOrOrdinate))
        {
            if (audit.Attached(audit.Annotation(d)) is not object[] pair || pair.Length!=2) continue;
            var circles=pair.OfType<IEdge>().Select(e=>e.GetCurve()).OfType<ICurve>().Where(c=>c.IsCircle())
                .Select(c=>c.CircleParams as double[]).Where(p=>p?.Length>=7).ToArray();
            if (circles.Length!=2 || matrix==null || matrix.Length<9) continue;
            if (circles.Any(c=>!Rules.TrueShape(c[3]*matrix[2]+c[4]*matrix[5]+c[5]*matrix[8])) &&
                !SameAxis(circles[0],circles[1]))
            {
                findings.Add(label+" · HS05 孔距所附圆边未正对本视图，请在对应加工面核对真距。");
                break;
            }
        }
    }

    private static Rules.RingGroups GroupedPattern(ViewGeometry view,Anchor[] elements)
    {
        if (elements.Length<4 || !(view.Scale>0) || FindMainCircle(view) is not Anchor axis || !CylinderRim(axis)) return null;
        return Rules.GroupedRing(elements.Select(h=>((h.X-axis.X)/view.Scale,(h.Y-axis.Y)/view.Scale)).ToArray());
    }

    // HS17 只在核实共同加工面、相同尺寸和重复的局部方向后扩展到槽和圆周阵列台阶。
    // 同径均布、缺位、组内位置不同和缺少实体轴线都不会推导组数。
    private void CheckFeatureGroups(ViewGeometry view,string label,List<string> findings,
        (string Text,object[] Attached)[] notes)
    {
        if (view.Lines.Count<4 || !(view.Scale>0) || FindMainCircle(view) is not Anchor axis || !CylinderRim(axis)) return;
        var matrix=view.View.ModelToViewTransform?.ArrayData as double[];
        var emitted=new HashSet<object>();
        long Unit(double x)=>(long)Math.Round(x/(Rules.StationTolerance*view.Scale));
        (long Radius,long Radial,long Tangent) Local(double x,double y,double dx,double dy)
        {
            x-=axis.X;
            y-=axis.Y;
            var r=Math.Sqrt(x*x+y*y);
            if (r<=view.Scale*Rules.StationTolerance) return default;
            var radial=(dx*x+dy*y)/r;
            var tangent=(dy*x-dx*y)/r;
            if (Unit(radial)<0 || Unit(radial)==0 && tangent<0) { radial=-radial; tangent=-tangent; }
            return (Unit(r),Unit(radial),Unit(tangent));
        }
        void Apply(Anchor[] elements,string noun)
        {
            var pattern=GroupedPattern(view,elements);
            if (pattern==null) return;
            var text=elements.Length+" "+noun+pattern.Description;
            if (notes!=null)
            {
                if (!notes.Any(n=>elements.Any(e=>n.Attached.Contains(e.Entity)) && Rules.MatchesGroupedRing(n.Text,pattern)) &&
                    !view.OriginalDimensions.Any(d=>audit.Annotation(d) is IAnnotation a && !audit.Dangling(a) &&
                        Rules.MatchesGroupedRing(CheckedText(d),pattern) && a.GetAttachedEntities3() is object[] pair &&
                        elements.Any(e=>pair.Contains(e.Entity))))
                    findings.Add(label+" · HS17 请核对"+text+"。");
                return;
            }
            var x=view.Bounds.Left;
            var y=view.Bounds.Top+Offset*(2+view.PatternRows++);
            if (!CanPlace(x,y) || !InsertVerifiedHoleNote(view,elements.OrderByDescending(e=>e.Y).First(),text,x,y))
                findings.Add(label+" · HS17 请核对组合阵列的组数和组内位置。");
        }
        IFace2 Opening(object edge)=>AdjacentFaces(edge).FirstOrDefault(f=>f.Normal is double[] n && Rules.FacesOpening(n,matrix));
        var slots=TrueSlots(view).Select(s=>
        {
            var a=s.First.Center;
            var b=s.Second.Center;
            var x=(a[0]+b[0])/2;
            var y=(a[1]+b[1])/2;
            return (Anchor:new Anchor(s.First.Edge,x,y),Size:Unit(s.First.Radius*view.Scale),
                Direction:Local(x,y,b[0]-a[0],b[1]-a[1]));
        });
        foreach (var group in slots.GroupBy(s=>(s.Size,s.Direction)).Where(g=>g.Count()>=4))
        foreach (var face in group.GroupBy(s=>Opening(s.Anchor.Entity)).Where(g=>g.Key!=null && g.Count()>=4))
            Apply(face.Select(s=>s.Anchor).ToArray(),"槽");

        foreach (var group in view.Lines.GroupBy(e=>Local((e.Start[0]+e.End[0])/2,(e.Start[1]+e.End[1])/2,
            e.End[0]-e.Start[0],e.End[1]-e.Start[1])).Where(g=>g.Count()>=4 && g.Key.Radius>0))
        {
            var elements=group.Select(e=>new Anchor(e.Entity,(e.Start[0]+e.End[0])/2,(e.Start[1]+e.End[1])/2)).ToArray();
            if (GroupedPattern(view,elements)==null) continue;
            var face=Opening(elements[0].Entity);
            if (face==null || elements.Any(e=>!ReferenceEquals(face,Opening(e.Entity)))) continue;
            var features=elements.Select(e=>AdjacentFaces(e.Entity).FirstOrDefault(f=>!ReferenceEquals(f,face))?.GetFeature())
                .OfType<IFeature>().Distinct().ToArray();
            var patterns=features.Where(f=>f.GetTypeName2()=="CirPattern").ToArray();
            if (patterns.Length==1 && features.Length<=2 && emitted.Add(patterns[0])) Apply(elements,"处");
        }
    }

    // HS05/06 端弧和槽边必须同处一个正对视图的加工面。两端圆心在模型中亦须共面。
    private static bool TrueSlotFace(ViewGeometry view,ProjectedArc a,ProjectedArc b,ProjectedEdge left,ProjectedEdge right)
    {
        var matrix=view.View.ModelToViewTransform?.ArrayData as double[];
        var face=AdjacentFaces(a.Edge).FirstOrDefault(f=>f.Normal is double[] normal && Rules.FacesOpening(normal,matrix));
        return face!=null && AdjacentFaces(b.Edge).Contains(face) && AdjacentFaces(left.Entity).Contains(face) &&
            AdjacentFaces(right.Entity).Contains(face) && Math.Abs(a.Radius-b.Radius)<=Rules.StationTolerance;
    }

    // 同一入口面、同一出口面或槽底。只认两端半圆柱共同连接的平面，无法核实就单独标注。
    private static (IFace2 Entry,IFace2 End) SlotFaces(ProjectedArc first,ProjectedArc second,double[] matrix)
    {
        var adjacent=AdjacentFaces(first.Edge).ToArray();
        var entry=adjacent.FirstOrDefault(f=>f.Normal is double[] n && Rules.FacesOpening(n,matrix));
        if(entry==null) return default;
        IFace2 Exit(ProjectedArc arc)
        {
            var wall=AdjacentFaces(arc.Edge).FirstOrDefault(f=>!Equals(f,entry));
            if(wall?.GetEdges() is not object[] edges) return null;
            var faces=edges.OfType<IEdge>().Where(e=>!Equals(e,arc.Edge) && ArcCircle(e)!=null)
                .SelectMany(AdjacentFaces).Where(f=>!Equals(f,entry) && !Equals(f,wall) &&
                    f.Normal is double[] n && Rules.TrueShape(Rules.ProjectionCosine(n,matrix))).Distinct().ToArray();
            return faces.Length==1 ? faces[0] : null;
        }
        var end=Exit(first);
        return end!=null && Equals(end,Exit(second)) ? (entry,end) : default;
    }

    private void SlotMeasures(ViewGeometry view,string label,List<string> findings,bool inspect)
    {
        if (view.Arcs.Count<2 || !(view.Scale>0)) return;
        var slots=TrueSlots(view);
        if (slots.Length==0) return;
        var tolerance=Rules.StationTolerance*view.Scale;
        var evidence=new List<(object[] Pair,double Value,swDimensionType_e Kind,IDisplayDimension Dim)>();
        var bodies=new HashSet<object>(slots.SelectMany(s=>new object[]{s.First.Edge,s.Second.Edge,s.Left.Entity,s.Right.Entity}));
        var dimensions=inspect ? view.OriginalDimensions : Dimensions(view.View).ToArray();
        var slotSpans=ReadLinearSpans(view.View,dimensions);
        var endpoints=slots.Select(s=>(A:SlotAnchor(s.First),B:SlotAnchor(s.Second))).ToArray();
        var pitchRefs=new Dictionary<IDisplayDimension,object[]>();
        foreach(var span in slotSpans)
        {
            var h=span.Horizontal;
            foreach(var (start,end) in endpoints)
            {
                if(Math.Abs(Coordinate(start,!h)-Coordinate(end,!h))>tolerance ||
                    !Rules.SameLinearExtent(span.Start,span.End,Coordinate(start,h),Coordinate(end,h),tolerance)) continue;
                var pair=audit?.Attached(span.Annotation) ?? span.Annotation.GetAttachedEntities3() as object[] ?? Array.Empty<object>();
                bool IsEnd(double[] point,Anchor target)=>point?.Length>=2 && Math.Abs(point[0]-target.X)<=tolerance &&
                    Math.Abs(point[1]-target.Y)<=tolerance;
                bool SlotAxis(ISketchLine line)
                {
                    var p=ProjectHoleAxis(view,line);
                    return IsEnd(p.Start,start) && IsEnd(p.End,end) || IsEnd(p.End,start) && IsEnd(p.Start,end);
                }
                if(!PairedSpan(view,span,h,start,end) && !(pair.Length==1 && pair[0] is ISketchLine line && SlotAxis(line))) continue;
                pitchRefs[span.Dimension]=new object[]{start.Entity,end.Entity};
                break;
            }
        }
        foreach (var d in dimensions.Where(LinearOrOrdinate))
        {
            var a=inspect ? audit.Annotation(d) : d.GetAnnotation() as IAnnotation;
            if (a==null || (inspect ? audit.Dangling(a) : a.IsDangling()) ||
                a.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden ||
                (pitchRefs.TryGetValue(d,out var resolved) ? resolved : inspect ? audit.Attached(a) : a.GetAttachedEntities3())
                    is not object[] pair || !pair.Any(bodies.Contains)) continue;
            // 只对已核实关联到该槽的尺寸读取实际模型数值，避免误用斜投影下的箭尖距离。
            if(inspect ? audit.Overridden(d) : d.GetOverride()) continue;
            var kind=inspect?audit.Kind(d):(swDimensionType_e)d.Type2;
            var measured=inspect ? (kind is swDimensionType_e.swHorOrdinateDimension or swDimensionType_e.swVertOrdinateDimension
                or swDimensionType_e.swOrdinateDimension ? audit.Value(d) : audit.Span(d)) : ReadValue(d);
            if(!double.IsNaN(measured)) evidence.Add((pair,Math.Abs(measured),kind,d));
        }
        // 原生两箭尖读数、槽端圆弧及真实基准顶点必须同时一致。仅凭槽宽或同值长度不能通过。
        if(inspect && evidence.Count>0)
        {
            var matrix=Frame(view.View).Matrix;
            var body=view.Bounds.Inset(view.Border);
            var arcs=slots.SelectMany(s=>new[]{s.First,s.Second}).ToArray();
            foreach(var e in evidence.Where(e=>e.Pair.Length==2))
            {
                if(matrix==null || e.Pair.OfType<IVertex>().FirstOrDefault()?.GetPoint() is not double[] v ||
                    Rules.ProjectPoint(v,matrix) is not double[] vertex) continue;
                foreach(var arc in arcs.Where(a=>e.Pair.Contains(a.Edge)))
                {
                    var options=new List<(bool Horizontal,double Origin,double Point)>();
                    for(int j=0;j<2;j++)
                    {
                        bool h=j==0;
                        if(e.Kind!=swDimensionType_e.swLinearDimension && e.Kind!=(h ?
                            swDimensionType_e.swHorLinearDimension:swDimensionType_e.swVertLinearDimension)) continue;
                        double origin=CommonStation(view.View,h)??(h?body.Left:body.Bottom);
                        if(Rules.ConfirmSlotDatum(true,Math.Abs(origin-vertex[j])<=tolerance,e.Value,origin,arc.Center[j],view.Scale))
                            options.Add((h,origin,arc.Center[j]));
                    }
                    if(options.Count==1) view.SlotPositions.Add(options[0]);
                }
            }
        }
        PluginDiagnosticLog.Record("工程图槽规格",label+" · "+(inspect?"复开":"生成")+" · 真形槽 "+slots.Length+
            " · 已核实圆心距 "+pitchRefs.Count+" · 直接引用 "+evidence.Count);
        // 两轴分别取统一基准。一次核对所有槽端，避免每个槽重复扫描整张图的尺寸。
        var targets=inspect?null:slots.SelectMany(s=>new[]{SlotAnchor(s.First),SlotAnchor(s.Second)}).ToArray();
        var corner=inspect?(Anchor?)null:CornerDatum(view);
        var zeros=new Anchor?[2];
        if(!inspect)
        for(int i=0;i<2;i++)
        {
            bool h=i==0;
            zeros[i]=LocationOrigin(view,h,corner);
            if(zeros[i] is not Anchor reference) continue;
            var origin=Coordinate(reference,h);
            var proven=ConfirmedStations(view,targets,h,origin,dimensions,slotSpans);
            foreach(var point in targets)
                if(Rules.LocationCovered(Coordinate(point,h),proven,view.Scale))
                    view.Located.Add((h,StationKey(point,h)));
        }
        var matrixForSlots=view.View.ModelToViewTransform?.ArrayData as double[];
        var sizes=slots.Select(s=>Rules.SlotSize(2*s.First.Radius,
            Math.Sqrt(Math.Pow(s.First.Center[0]-s.Second.Center[0],2)+Math.Pow(s.First.Center[1]-s.Second.Center[1],2))/view.Scale)).ToArray();
        var groups=Enumerable.Range(0,slots.Length).Select(i=>new[]{i}).ToArray();
        if(matrixForSlots!=null)
        foreach(var size in Enumerable.Range(0,slots.Length).GroupBy(i=>sizes[i]).Where(g=>g.Count()>1))
        foreach(var face in size.GroupBy(i=>SlotFaces(slots[i].First,slots[i].Second,matrixForSlots)))
        {
            if(face.Key.Entry==null || face.Count()<2) continue;
            var eligible=new List<int>();
            foreach(var i in face)
            {
                var s=slots[i];
                var local=evidence.Where(e=>e.Pair.Contains(s.Left.Entity) && e.Pair.Contains(s.Right.Entity) ||
                    e.Pair.Contains(s.First.Edge) && e.Pair.Contains(s.Second.Edge)).ToArray();
                if(!inspect && local.Any(e=>!PlainLinearCandidate(e.Dim))) continue;
                eligible.Add(i);
            }
            if(eligible.Count<2) continue;
            var members=eligible.ToArray();
            foreach(var i in members) groups[i]=members;
        }
        var sharedWidths=new HashSet<int>();
        var sharedPitches=new HashSet<int>();
        int row=0,slotIndex=0;
        foreach (var (first,second,left,right) in slots)
        {
            int index=slotIndex++;
            var members=groups[index];
            var key=members[0];
            var prefix=Rules.RepeatedSizePrefix(members.Length);
            var ends=inspect?null:new[]{targets[2*index],targets[2*index+1]};
            var a=first.Center;
            var b=second.Center;
            var dx=b[0]-a[0];
            var dy=b[1]-a[1];
            var length=Math.Sqrt(dx*dx+dy*dy);
            if (!(length>tolerance)) continue;
            var width=2*first.Radius;
            var pitch=length/view.Scale;
            var along=evidence.Where(item=>item.Pair.Contains(first.Edge) && item.Pair.Contains(second.Edge))
                .Select(item=>item.Value).ToArray();
            var hasWidth=evidence.Any(item=>item.Pair.Contains(left.Entity) && item.Pair.Contains(right.Entity) &&
                Math.Abs(item.Value-width)<=Rules.StationTolerance);
            var horizontal=Math.Abs(dx)>=Math.Abs(dy);
            var aligned=Math.Min(Math.Abs(dx),Math.Abs(dy))<=tolerance;
            var kind=horizontal ? swDimensionType_e.swHorLinearDimension : swDimensionType_e.swVertLinearDimension;
            object[] Bases(IEdge end,IEdge other)=>evidence.Where(e=>e.Pair.Contains(end) && !e.Pair.Contains(other) &&
                (e.Kind==kind || e.Kind==swDimensionType_e.swLinearDimension)).SelectMany(e=>e.Pair)
                .Where(entity=>entity!=null && !bodies.Contains(entity)).Distinct().ToArray();
            var fromA=Bases(first.Edge,second.Edge);
            var fromB=Bases(second.Edge,first.Edge);
            var stations=aligned && fromA.Intersect(fromB).Any();
            bool needPitch=Rules.NeedsSlotPitch(width,pitch,along,stations);
            if(inspect && members.Length>1)
            {
                foreach(var i in members)
                {
                    var s=slots[i];
                    foreach(var e in evidence.Where(e=>audit.Prefix(e.Dim)==prefix))
                    {
                        if(e.Pair.Contains(s.Left.Entity) && e.Pair.Contains(s.Right.Entity) &&
                            Math.Abs(e.Value-width)<=Rules.StationTolerance) hasWidth=true;
                        if(e.Pair.Contains(s.First.Edge) && e.Pair.Contains(s.Second.Edge) &&
                            Math.Abs(e.Value-pitch)<=Rules.StationTolerance) needPitch=false;
                    }
                }
            }
            if (inspect)
            {
                if (!hasWidth) findings.Add(label+" · HS06 请核对真形腰形孔槽宽 "+Millimetres(width)+"。");
                if (needPitch) findings.Add(label+" · HS06 请核对腰形孔圆心距 "+Millimetres(pitch)+" 或同一基准的两端孔心位置。");
                // 每个槽的 X/Y 定位由 CheckPositionCoverage 按共线、共基准逐槽复核。
                if (along.Any(v=>Math.Abs(v-pitch)<=Rules.StationTolerance) &&
                    (stations || along.Any(v=>Math.Abs(v-pitch-width)<=Rules.StationTolerance)))
                    findings.Add(label+" · HS06 槽长与端圆心定位可能闭合，请保留设计公差并核对参考尺寸。");
                continue;
            }
            // 只对当前槽的真实边创建原生尺寸。已有总长和双坐标均不覆盖、不重复补齐。
            var midX=(a[0]+b[0])/2;
            var midY=(a[1]+b[1])/2;
            bool Measure(object one,object two,double value,bool centers)
            {
                var ux=(centers ? -dy : dx)/length;
                var uy=(centers ? dx : dy)/length;
                var outward=(midX-view.Bounds.X)*ux+(midY-view.Bounds.Y)*uy<0 ? -1 : 1;
                var distance=(Math.Abs(ux)*view.Bounds.Width+Math.Abs(uy)*view.Bounds.Height)/2+Offset*(1+row%3);
                foreach (var sign in new[]{outward,-outward})
                {
                    var w=sign*distance-(midX-view.Bounds.X)*ux-(midY-view.Bounds.Y)*uy;
                    var x=midX+w*ux;
                    var y=midY+w*uy;
                    if (!CanPlace(x,y)) continue;
                    var h=centers ? horizontal : !horizontal;
                    var target=aligned ? (h ? swDimensionType_e.swHorLinearDimension : swDimensionType_e.swVertLinearDimension)
                        : swDimensionType_e.swLinearDimension;
                    return TryCreate(view,one,two,value,target,()=> (aligned ?
                        (h ? document.AddHorizontalDimension2(x,y,0) : document.AddVerticalDimension2(x,y,0))
                        : document.AddDimension2(x,y,0)) as IDisplayDimension,prepare:centers?UseArcCenters:null,
                        verify:d=>prefix.Length==0 || MarkQuantity(d));
                }
                return false;
            }
            bool MarkQuantity(IDisplayDimension d)
            {
                d.SetText(TextPrefix,prefix);
                return d.GetText(TextPrefix)==prefix;
            }
            bool Define(object one,object two,double value,bool centers,bool present,HashSet<int> marked)
            {
                var original=present ? evidence.Where(e=>e.Pair.Contains(one) && e.Pair.Contains(two) &&
                    Math.Abs(e.Value-value)<=Rules.StationTolerance).Select(e=>e.Dim).FirstOrDefault() : null;
                if(marked.Contains(key))
                {
                    if(original!=null && PlainLinearCandidate(original)) HideDimension(original);
                    return true;
                }
                if(present && (original==null || prefix.Length==0)) return true;
                bool ok=original!=null ? MarkQuantity(original) : Measure(one,two,value,centers);
                if(ok) marked.Add(key);
                return ok;
            }
            if (!Define(left.Entity,right.Entity,width,false,hasWidth,sharedWidths))
                findings.Add(label+" · HS06 腰形孔槽宽未能关联两侧实线。");
            bool pitchDefined=Define(first.Edge,second.Edge,pitch,true,!needPitch,sharedPitches);
            if (!pitchDefined)
                findings.Add(label+" · HS06 腰形孔圆心距未能关联两端圆心。");
            foreach(var direction in new[]{horizontal,!horizontal})
            {
                if(zeros[direction?0:1] is not Anchor origin) continue;
                var station=Coordinate(origin,direction);
                bool Located(Anchor e)=>view.Located.Contains((direction,StationKey(e,direction))) ||
                    Math.Abs(Coordinate(e,direction)-station)<=tolerance;
                if(!Rules.NeedsSlotLocation(aligned,Located(ends[0]),Located(ends[1]),pitchDefined)) continue;
                // 斜槽保留原有角度和圆心距，选择同一端作两向定位，不拼接不同端点的坐标。
                var near=aligned?ends.OrderBy(e=>Math.Abs(Coordinate(e,direction)-station)).First():ends[0];
                var point=Coordinate(near,direction);
                var value=Math.Abs(point-station)/view.Scale;
                if(value<=Rules.StationTolerance || Located(near)) continue;
                var level=Offset*(2+row%3);
                var outward=Coordinate(near,!direction)>=(direction?view.Bounds.Y:view.Bounds.X);
                if(AddLinear(view,origin.Entity,near.Entity,value,direction,direction==outward?level:-level,fromDatum:true,
                    midpoint:(station+point)/2))
                {
                    RememberStation(view.View,direction,station);
                    view.Located.Add((direction,StationKey(near,direction)));
                }
                else findings.Add(label+" · 腰形孔未能关联"+(direction?"水平":"竖直")+"定位基准。");
            }
            row++;
        }
        if(inspect || sharedPitches.Count==0) return;
        var gap=WitnessGap();
        foreach(var span in slotSpans)
        {
            if(pitchRefs.ContainsKey(span.Dimension) || !PlainLinearCandidate(span.Dimension)) continue;
            bool h=span.Horizontal;
            bool Touches(Anchor p)=>Rules.StationTouches(span.WitnessLines,h,Coordinate(p,h),Coordinate(p,!h),
                view.Scale,p.Diameter*view.Scale/2,gap);
            var matches=Enumerable.Range(0,slots.Length).Where(i=>
                Math.Abs(Coordinate(endpoints[i].A,!h)-Coordinate(endpoints[i].B,!h))<=tolerance &&
                Rules.SameLinearExtent(span.Start,span.End,Coordinate(endpoints[i].A,h),Coordinate(endpoints[i].B,h),tolerance) &&
                Touches(endpoints[i].A) && Touches(endpoints[i].B)).ToArray();
            if(matches.Length!=1) continue;
            var members=groups[matches[0]];
            if(members.Length<2 || !sharedPitches.Contains(members[0])) continue;
            var attached=span.Annotation.GetAttachedEntities3() as object[] ?? Array.Empty<object>();
            if(attached.Any(e=>e!=null && e is not ISketchPoint && e is not ISketchSegment)) continue;
            HideDimension(span.Dimension);
            PluginDiagnosticLog.Record("工程图槽规格",label+" · 归并同槽界线 "+span.Dimension.GetNameForSelection());
        }
    }
}
