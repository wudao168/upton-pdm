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
        internal readonly List<(bool Horizontal,double Origin,double Point,Anchor End)> SlotPositions=new();
        internal readonly HashSet<(bool Horizontal,double Point)> SymmetricSlotStations=new();
        internal readonly HashSet<(IEdge Edge,int Axis)> CenteredSlots=new();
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
    private readonly Dictionary<Rules.DatumSet,List<HoleProfile>> tableExits=new();
    private readonly Dictionary<Rules.DatumSet,List<HoleProfile>> locatedThroughEnds=new();
    private static bool UniqueOpposite(List<HoleProfile> sources,HoleProfile target) =>
        sources!=null && PlainThrough(target) && sources.Where(p=>SamePassage(p,target,true)).Take(2).Count()==1;

    private static Anchor SlotAnchor(ProjectedArc arc) => arc.Rim;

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
        if(Rules.PreserveChainControl(span.Dimension.GetNameForSelection()) ||
            first && last && SymmetricSpan(view,span)) return false;
        return (Rules.RailCoversSpan(Math.Abs(span.Start-origin)<=tolerance,first,last) ||
            Rules.RailCoversSpan(Math.Abs(span.End-origin)<=tolerance,last,first)) && PlainLinearCandidate(span.Dimension);
    }

    private void ConsolidateHoleLocations(ViewGeometry view)
    {
        var name=view.View.GetName2();
        var axes=verifiedOrdinateAxes.Where(a=>a.View==name).ToArray();
        if(axes.Length==0) return;
        var holes=InteriorCircles(view,null);
        // 表内孔只允许在 D131 核实后撤原标。这里仅合并已由原生链独立覆盖的定位。
        if(faceTables.ContainsKey(view.View) || manualTableLocations.ContainsKey(view.View))
            holes=holes.Where(h=>!SkipAutomaticHoleLocation(view,h)).ToArray();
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
                if(!Covered(span.Start) || !Covered(span.End) || !DatumHoleSpan(view,holes,span,h,zero)) continue;
                // 多加工面共站不能只凭坐标值隐藏另一面的线性定位。
                bool Ambiguous(double at)=>Math.Abs(at-zero)>tolerance && holes.Where(p=>
                    Math.Abs(Coordinate(p,h)-at)<=tolerance).Select(p=>StationOwner(view,p)).Distinct().Skip(1).Any();
                if(Ambiguous(span.Start) || Ambiguous(span.End) || PitchSpan(span.Dimension) || ChainControl(span) ||
                    ModelControl(view.View,span.Dimension) || span.Annotation.GetAttachedEntityCount3()!=2 ||
                    !holes.Any(p=>HasHoleReference(span.Dimension,p,view))) continue;
                HideDimension(span.Dimension);
                PluginDiagnosticLog.Record("工程图孔位并链",name+" · "+(h?"X":"Y")+" · "+Millimetres((span.End-span.Start)/view.Scale));
                break;
            }
        }
    }

    private void CheckPositionCoverage(ViewGeometry view, Anchor[] holes, IDisplayDimension[] dimensions,
        string label,List<string> findings,bool table,List<(Anchor[] Row,bool Horizontal)> rows)
    {
        if(!(view.Scale>0))
        {
            if(holes.Length>0) findings.Add(label+" · H26 视图比例无效，不能核实孔心的 X、Y 定位。");
            return;
        }
        var slots=TrueSlots(view);
        var actual=holes.Where(h=>view.InternalCircle(h) || CounterboreCircle(view,h) ||
            Profile(view,h)!=null).Concat(view.ShoulderRims.Select(s=>s.Pilot)
                .Where(p=>!holes.Any(h=>SameCenter(h,p) && (view.InternalCircle(h) ||
                    CounterboreCircle(view,h) || Profile(view,h)!=null))))
            .OrderByDescending(h=>h.Y).ThenBy(h=>h.X).ToArray();
        var bounds=view.SolidBounds.Valid?view.SolidBounds:view.Bounds.Inset(view.Border);
        var tolerance=Rules.StationTolerance*view.Scale;
        if(actual.Length==0 && slots.Length==0) return;
        var frame=Frame(view.View).Set;
        List<HoleProfile> exits=null;
        if(frame!=null && view.CheckedTableHoles.Length>0)
        {
            var verified=new List<HoleProfile>();
            foreach(var p in actual.Where(view.InCheckedTable))
            {
                var profile=Profile(view,p);
                if(PlainThrough(profile)) verified.Add(profile);
            }
            tableExits[frame]=verified;
        }
        else if(frame!=null) tableExits.TryGetValue(frame,out exits);
        var spans=ReadLinearSpans(view.View,dimensions);
        // 自检按实图核对普通定位。已有等距和首站不因重读时被视为导入控制而跳过基准核对。
        var ordinaryFace=!table && view.CheckedTableHoles.Length==0 && !dimensions.Any(IsOrdinate);
        if(ordinaryFace && Rules.PreferChain(actual.Length) && rows.Count==0 &&
            DenseLocationSide(view,actual,FindMainCircle(view)??CornerDatum(view)))
            PluginDiagnosticLog.Record("工程图基准回读",label+" · 已达联动条件，仍按原生线性实体核对两向定位。");
        if(view.CheckedTableHoles.Length!=0)
        {
            var zero=TableZero(view);
            var duplicates=RedundantTableDimensions(view,view.CheckedTableHoles,holes,spans,dimensions,zero.X,zero.Y)
                .Select(d=>d.GetAnnotation() as IAnnotation)
                .Concat(TableThreadCopies(view,view.CheckedTableHoles,holes,dimensions).Select(item=>item.Annotation))
                .Where(a=>a!=null).Distinct().Count();
            if(duplicates!=0) findings.Add(label+" · D131 有 "+duplicates+" 项普通孔标注与已核实孔表重复，请复核。");
        }
        // D132 仅核对不同孔心的同侧界线，共线孔及节圆不参与。
        var ordinary=actual.Where(p=>!view.InCheckedTable(p) && !view.Indexed.Any(q=>SameCenter(p,q))).ToArray();
        // 两孔间距只传递本排纵向位置，必须先有首站依据，横向由下方两轴核对独立确认。
        if(!table && actual.Length>=2 && spans.Length>0)
        foreach(var horizontal in new[]{true,false})
        foreach(var pair in OrderedHoleLines(view,actual,horizontal))
        {
            if(pair.Length!=2 || pair.Any(view.InCheckedTable) ||
                !spans.Any(s=>s.Horizontal==horizontal &&
                    Rules.SameLinearExtent(s.Start,s.End,Coordinate(pair[0],horizontal),Coordinate(pair[1],horizontal),tolerance) &&
                    Qualified(view.View,s.Dimension) && !ReferenceOnly(s.Dimension,audit) &&
                    !Rules.PitchExpression.IsMatch(CheckedText(s.Dimension)) &&
                    PairedSpan(view,s,horizontal,pair[0],pair[1])) || !SingleHolePair(view,pair,horizontal)) continue;
            rows.Add((pair,horizontal));
        }
        if(ordinary.Length>=2)
        {
            foreach(var h in new[]{true,false})
            {
                var origin=CommonStation(view.View,h) ?? (h?bounds.Left:bounds.Bottom);
                var coords=ordinary.Select(p=>Coordinate(p,h)).ToArray();
                if(!table && Rules.CloseHoleRun(coords,view.Scale))
                    findings.Add(label+" · D129 "+(h?"X":"Y")+" 方向存在近邻站位，请核对分排净空及独立定位。");
                var near=Rules.NearStationSides(ordinary.Select(p=>(Coordinate(p,h),Coordinate(p,!h))).ToArray(),
                    h?bounds.Y:bounds.X,view.Scale);
                if(!near.Any(i=>i!=0)) continue;
                var placements=new List<(double At,int Side)>();
                bool overlap=false,unsplit=false;
                void Register(double station,double[] position)
                {
                    if(position==null || position.Length<2) return;
                    var side=Math.Sign(position[h?1:0]-(h?bounds.Y:bounds.X));
                    foreach(var other in placements)
                    {
                        if(other.Side!=side || !Rules.StationConflict(other.At-station,view.Scale)) continue;
                        unsplit=true;
                        overlap|=Rules.StationConflict(other.At-station,view.Scale,hard:true);
                    }
                    placements.Add((station,side));
                }
                foreach(var s in spans.Where(s=>s.Horizontal==h))
                {
                    var station=Math.Abs(s.Start-origin)<=tolerance ? s.End : s.Start;
                    if(coords.Any(c=>Math.Abs(c-station)<=tolerance) && DatumHoleSpan(view,ordinary,s,h,origin))
                        Register(station,s.Position);
                }
                var kind=h?swDimensionType_e.swHorOrdinateDimension:swDimensionType_e.swVertOrdinateDimension;
                foreach(var d in dimensions.Where(d=>audit.Kind(d)==kind && !audit.Overridden(d)))
                {
                    var value=audit.Value(d);
                    if(Math.Abs(value)<=Rules.StationTolerance) continue;
                    foreach(var p in ordinary)
                    {
                        var station=Coordinate(p,h);
                        if(!Rules.StationMatches(station,origin,value,view.Scale) ||
                            !(HasHoleReference(d,p,view) || audit.Witnesses.TryGetValue(d,out var w) &&
                              Rules.RailWitness(w.Lines,h,station,view.Scale))) continue;
                        Register(station,audit.Position(d));
                        break;
                    }
                }
                if(unsplit) findings.Add(label+" · "+(h?"X":"Y")+(overlap?
                    " 方向 D132 近邻站同侧不足 0.8 mm，请检查界线重叠并换侧或改用孔表。":
                    " 方向 D128 近邻站同侧不足 1.5 mm，请核对另一侧可用空间。"));
            }
        }
        var indexed=view.Indexed;
        var confirmed=new[]{new List<double>(),new List<double>()};
        var center=FindMainCircle(view);
        var originForReport=new double[2];
        var railSize=EffectiveRailSize(view,dimensions);
        if(audit.Historical && !table && dimensions.Any(IsOrdinate) && !Auxiliary(view.View) &&
            view.View.GetBaseView()==null)
        {
            foreach(var h in new[]{true,false})
            {
                var kind=(int)(h?swDimensionType_e.swHorOrdinateDimension:swDimensionType_e.swVertOrdinateDimension);
                if(dimensions.Any(d=>audit.CheckedOrdinates.TryGetValue(d,out var p) && p.Direction==kind &&
                    Math.Abs(audit.Value(d))>Rules.StationTolerance)) continue;
                var stations=actual.Where(p=>!view.InCheckedTable(p)).Select(p=>Coordinate(p,h)).ToArray();
                if(stations.Length>1 && stations.Max()-stations.Min()>tolerance)
                    findings.Add(label+" · "+(h?"X":"Y")+" 向未核到原生坐标站，请核对双向定位和局部线性尺寸。");
            }
        }
        var points=new List<Anchor>(actual);
        foreach(var slot in slots)
        {
            points.Add(SlotAnchor(slot.First));
            points.Add(SlotAnchor(slot.Second));
        }
        // 不同实体面的孔、槽恰好同站时，数字相同不能让另一面免检。
        var scoped=new HashSet<(bool Axis,(object Face,long At) Station)>();
        var ambiguous=new HashSet<(bool Axis,long At)>();
        void Confirm(Anchor p,bool h)=>scoped.Add((h,StationKey(view,p,h)));
        for(int i=0;i<2;i++)
        {
            var h=i==0;
            foreach(var run in points.Select(p=>StationKey(view,p,h)).GroupBy(key=>key.At))
                if(run.Select(key=>key.Face).Distinct().Skip(1).Any()) ambiguous.Add((h,run.Key));
            var known=confirmed[i];
            var reference=ordinaryFace?LocationOrigin(view,h,center??CornerDatum(view),ordinary:true):null;
            double? machiningDatum=reference is Anchor basis?Coordinate(basis,h):null;
            if(!table)
            foreach(var s in spans.Where(s=>s.Horizontal==h && !audit.Overridden(s.Dimension) &&
                !Rules.PitchExpression.IsMatch(CheckedText(s.Dimension))))
            {
                bool wrongSpan=false;
                if(reference is Anchor machining)
                foreach(var hole in actual.Where(p=>HasHoleReference(s.Dimension,p,view)))
                {
                    var result=MachiningPair(view,s,hole,machining,h);
                    if(result==DatumPairResult.Verified) { known.Add(Coordinate(hole,h)); Confirm(hole,h); }
                    if(result==DatumPairResult.WrongSpan)
                    {
                        wrongSpan=true;
                        findings.Add(label+" · "+(h?"X":"Y")+" 孔位尺寸的实显跨度与所关联的加工基准、孔心间距不符，请核对。");
                    }
                }
                if(wrongSpan) continue;
                if(ReadLocationOrigin(view.View,bounds,s,null,machiningDatum) is double station &&
                    actual.Any(p=>Math.Abs(Coordinate(p,h)-station)<=tolerance && HasHoleReference(s.Dimension,p,view)))
                    known.Add(station);
            }
            var origin=machiningDatum ?? CommonStation(view.View,h) ?? (h?bounds.Left:bounds.Bottom);
            originForReport[i]=origin;
            if(ProjectedHolePairs(view,ordinary,h,out var axisCenter,out var paired))
            {
                var axisShown=HasFullAxis(view.View,!h,axisCenter);
                if(!axisShown) PluginDiagnosticLog.Record("工程图对称孔距核对",label+" · 缺贯穿中心线 "+axisCenter);
                var missingPair=false;
                foreach(var row in paired.GroupBy(p=>StationKey(view,p.Left,h)))
                {
                    if(!axisShown || !spans.Any(s=>row.Any(p=>PairedSpan(view,s,h,p.Left,p.Right))))
                    {
                        missingPair=true;
                        continue;
                    }
                    var members=row.SelectMany(p=>new[]{p.Left,p.Right}).ToArray();
                    if(spans.Any(s=>members.Any(m=>HasHoleReference(s.Dimension,m,view)) &&
                        (DatumHoleSpan(view,members,s,h,axisCenter) || DatumHoleSpan(view,members,s,h,h?bounds.Left:bounds.Bottom) ||
                         DatumHoleSpan(view,members,s,h,h?bounds.Right:bounds.Top))))
                        findings.Add(label+" · D161 已有对称全距，请核对重复的单侧孔位。");
                    foreach(var member in members) Confirm(member,h);
                    known.Add(Coordinate(row.First().Left,h));
                    known.Add(Coordinate(row.First().Right,h));
                }
                if(missingPair) findings.Add(label+" · "+(h?"X":"Y")+" · "+Rules.CenterDatumFinding);
            }
            if(ReverseHoleLocations(view,ordinary,spans,h).Any())
                findings.Add(label+" · "+(h?"X":"Y")+" · "+Rules.OppositeDatumFinding);
            if(Rules.LinkPerimeter(0,railSize) && Rules.MixedPerimeter(railSize,
                spans.Any(s=>!PitchSpan(s.Dimension) && DatumHoleSpan(view,ordinary,s,h,origin) && !SupplementSpan(view.View,s))))
                findings.Add(label+" · "+(h?"X":"Y")+" · "+Rules.MixedPerimeterFinding);
            var main=ConfirmedStations(view,points,h,origin,dimensions,spans,p=>Confirm(p,h));
            known.AddRange(main);
            foreach(var position in view.SlotPositions)
                if(position.Horizontal==h && Math.Abs(position.Origin-origin)<=tolerance)
                {
                    known.Add(position.Point);
                    Confirm(position.End,h);
                }
            // 已核实的对称轴和两槽中心距独立确定这一方向的位置，无需再从板边标到槽心。
            known.AddRange(view.SymmetricSlotStations.Where(p=>p.Horizontal==h).Select(p=>p.Point));
            foreach(var p in points.Skip(actual.Length).Where(p=>view.Located.Contains((h,StationKey(view,p,h)))))
                Confirm(p,h);
            var middle=h?bounds.X:bounds.Y;
            if(points.Any(p=>Math.Abs(Coordinate(p,h)-middle)<=tolerance) && HasFullAxis(view.View,!h,middle))
                known.Add(middle);
            known.AddRange(DetailLocations(view,actual,h,origin));
            if(center.HasValue && !machiningDatum.HasValue && !CommonStation(view.View,h).HasValue)
            {
                var axis=Coordinate(center.Value,h);
                known.AddRange(ConfirmedStations(view,points,h,axis,dimensions,spans,p=>Confirm(p,h)));
                known.Add(axis);
            }
            known.Add(origin);
            if(ordinaryFace && actual.Length>0 &&
                actual.Any(p=>!known.Any(v=>Math.Abs(v-Coordinate(p,h))<=tolerance)))
                PluginDiagnosticLog.Record("工程图基准回读",label+" · "+(h?"X":"Y")+" · 基准 "+origin+
                    " · 孔 "+string.Join("/",actual.Select(p=>Coordinate(p,h)))+
                    " · 线性 "+string.Join("/",spans.Where(s=>s.Horizontal==h).Select(s=>s.Start+"~"+s.End))+
                    " · 已核实 "+string.Join("/",known));
        }
        bool Found(Anchor p,int i)
        {
            var h=i==0;
            var at=Coordinate(p,h);
            if(!confirmed[i].Any(v=>Math.Abs(v-at)<=tolerance)) return false;
            var key=StationKey(view,p,h);
            return !ambiguous.Contains((h,key.At)) || scoped.Contains((h,key)) ||
                Rules.DatumStation(at,originForReport[i],view.Scale) ||
                view.AxisStation[i] is double axis && Rules.DatumStation(at,axis,view.Scale) &&
                HasFullAxis(view.View,!h,axis);
        }
        // LA13～15 每排只从确有定位的首站传播。重复扫描限于纯数值，不把两条均无原点的跨度相互当成定位。
        var openRows=rows.Select(r=>
        {
            var first=r.Row.First();
            var last=r.Row.Last();
            var zero=CommonStation(view.View,r.Horizontal)??(r.Horizontal?bounds.Left:bounds.Bottom);
            var skew=Math.Abs(first.X-last.X)>tolerance && Math.Abs(first.Y-last.Y)>tolerance;
            if(Math.Abs(Coordinate(first,r.Horizontal)-zero)>Math.Abs(Coordinate(last,r.Horizontal)-zero)) first=last;
            return (r.Row,r.Horizontal,First:first,Skew:skew);
        }).ToList();
        bool advanced;
        do
        {
            advanced=false;
            for(int k=openRows.Count-1;k>=0;k--)
            {
                var r=openRows[k];
                var i=r.Horizontal?0:1;
                if(!view.InCheckedTable(r.First) && (!Found(r.First,i) || r.Skew && !Found(r.First,1-i))) continue;
                if(!r.Skew && !Rules.PitchStationsVerified(r.Row.Select(p=>Coordinate(p,r.Horizontal)).ToArray(),
                    r.Row.Select(p=>Coordinate(p,!r.Horizontal)).ToArray(),tolerance)) continue;
                foreach(var p in r.Row)
                {
                    Confirm(p,r.Horizontal);
                    if(r.Skew) Confirm(p,!r.Horizontal);
                }
                confirmed[i].AddRange(r.Row.Select(p=>Coordinate(p,r.Horizontal)));
                if(r.Skew) confirmed[1-i].AddRange(r.Row.Select(p=>Coordinate(p,!r.Horizontal)));
                openRows.RemoveAt(k);
                advanced=true;
            }
        } while(advanced && openRows.Count>0);
        // LA13～15 不以相邻排已有相同节距作为本排的起点依据。排数和错位只从实际同面孔口取得。
        var knownRims=new HashSet<object>(actual.Select(p=>p.Entity));
        var parallels=rows.Where(r=>r.Row.Length>1 && r.Row.All(p=>knownRims.Contains(p.Entity)) &&
            Rules.PitchStationsVerified(r.Row.Select(p=>Coordinate(p,r.Horizontal)).ToArray(),
                r.Row.Select(p=>Coordinate(p,!r.Horizontal)).ToArray(),tolerance))
            .GroupBy(r=>(r.Horizontal,view.OpeningFor(r.Row[0]).Face));
        foreach(var group in parallels)
        {
            var (h,face)=group.Key;
            if(face==null) continue;
            var strips=group.Where(r=>r.Row.All(p=>Equals(view.OpeningFor(p).Face,face)))
                .OrderBy(r=>Coordinate(r.Row[0],!h)).ToArray();
            if(strips.Length<2) continue;
            var zero=CommonStation(view.View,h)??(h?bounds.Left:bounds.Bottom);
            var rail=h?0:1;
            double Start(Anchor[] strip)=>Coordinate(strip.OrderBy(p=>Math.Abs(Coordinate(p,h)-zero)).First(),h);
            var origin=Start(strips[0].Row);
            foreach(var strip in strips)
            {
                var row=strip.Row;
                var offset=Start(row)-origin;
                var last=Coordinate(row.Last(),h);
                var pitch=(last-Coordinate(row[0],h))/(row.Length-1);
                var position=Coordinate(row[0],!h)-(CommonStation(view.View,!h)??(h?bounds.Bottom:bounds.Left));
                bool firstVerified=!openRows.Any(o=>ReferenceEquals(o.Row,row));
                bool complete=row.All(p=>view.InCheckedTable(p) || Found(p,rail) && Found(p,1-rail));
                var info=label+" · "+(Math.Abs(offset)>tolerance?"LA15 错位 "+Millimetres(offset/view.Scale):"LA13/14 同面阵列")+
                    (h?" 横排 Y":" 纵列 X")+Millimetres(position/view.Scale)+" · "+row.Length+" 处，节距 "+
                    Millimetres(Math.Abs(pitch)/view.Scale)+"，总跨 "+Millimetres(Math.Abs(pitch)*(row.Length-1)/view.Scale);
                audit.Coverage.Set(info,firstVerified && complete?true:null);
                if(!firstVerified || !complete) findings.Add(info+"，请分别核实本排首站和排距。");
            }
        }
        foreach(var r in rows)
        {
            var i=r.Horizontal?0:1;
            var located=r.Row.All(p=>view.InCheckedTable(p) || Found(p,i) && Found(p,1-i));
            if(located) continue;
            var tag=label+" · LA08 "+(r.Horizontal?"横向":"纵向")+"阵列（"+r.Row.Length+" 处）起点 "+
                Millimetres((r.Row[0].X-bounds.Left)/view.Scale)+"，"+Millimetres((r.Row[0].Y-bounds.Bottom)/view.Scale)+" 首站或排距";
            findings.Add(tag+"未能关联加工基准，请核对两向定位。");
            var pending=r.Row.Where(p=>!Found(p,0) || !Found(p,1)).Where(p=>!view.InCheckedTable(p)).ToArray();
            audit.Coverage.Set(tag,pending.Length==0?true:view.HasUnverifiedCurves ||
                pending.Any(p=>!Found(p,0) && OtherEvidence(view.View,true,p.Entity) ||
                               !Found(p,1) && OtherEvidence(view.View,false,p.Entity))?null:false);
        }
        // 只有在真形投影、零位和有效标注均能读全时才能断定漏标。相交孔、剖面、中心定位保留复核。
        bool certainDatum=bounds.Valid && !view.HasUnverifiedCurves && !Auxiliary(view.View) &&
            !view.View.IsBroken() && !view.View.IsCropped() && view.View.GetSection()==null &&
            view.View.GetBreakOutSectionCount()==0 && !audit.UnverifiedDerived.Contains(view.View);
        bool? Located(bool shown,bool axis,params object[] refs)
        {
            if(shown) return true;
            if(!certainDatum || refs.Any(r=>r==null) || OtherEvidence(view.View,axis,refs)) return null;
            var direction=axis?0:1;
            if(confirmed[direction].Count==0 && !CommonStation(view.View,axis).HasValue) return null;
            var related=audit.Dimensions(view.View).Where(d=>LinearOrOrdinate(d) &&
                RelatedAttachment(d,refs)).ToArray();
            if(related.Any(d=>audit.Kind(d)!=(axis?swDimensionType_e.swVertLinearDimension:swDimensionType_e.swHorLinearDimension)))
                return null;
            return false;
        }
        var missingItems=new List<string>();
        for(int n=0;n<actual.Length;n++)
        {
            var p=actual[n];
            var position="（相对基准 X "+Millimetres((p.X-originForReport[0])/view.Scale)+
                "，Y "+Millimetres((p.Y-originForReport[1])/view.Scale)+"）";
            var station=label+" · DC03 孔 "+(n+1)+position;
            if(view.InCheckedTable(p))
            {
                audit.Coverage.Set(station+" 孔表 X、Y 定位",true);
                continue;
            }
            if(indexed.Any(r=>SameCenter(r,p)) || exits!=null && UniqueOpposite(exits,Profile(view,p)) || PinCenterHole(view,p))
            {
                audit.Coverage.Set(station+" 阵列、同轴或共用定位",true);
                continue;
            }
            var x=Found(p,0);
            var y=Found(p,1);
            var projection=Profile(view,p);
            var isolated=projection!=null && projection.Reverse==null && !projection.Diagonal &&
                projection.End!=Rules.HoleEnd.Through && projection.Depth>Rules.StationTolerance &&
                string.IsNullOrEmpty(projection.Scope) && !CounterboreCircle(view,p) && !view.ShoulderRims.Any(s=>SameCenter(s.Pilot,p));
            audit.Coverage.Set(station+" X 定位",isolated?Located(x,true,p.Entity):x?true:null);
            audit.Coverage.Set(station+" Y 定位",isolated?Located(y,false,p.Entity):y?true:null);
            if(x && y)
            {
                if(frame!=null && !Auxiliary(view.View) && Profile(view,p) is HoleProfile proven && PlainThrough(proven))
                {
                    if(!locatedThroughEnds.TryGetValue(frame,out var list)) locatedThroughEnds[frame]=list=new List<HoleProfile>();
                    list.Add(proven);
                }
                continue;
            }
            if(frame!=null && locatedThroughEnds.TryGetValue(frame,out var otherEnds) &&
                Auxiliary(view.View) && UniqueOpposite(otherEnds,projection)) continue;
            var profile=Profile(view,p);
            var owner=view.Owner(profile?.Wall??view.OpeningFor(p).Wall);
            var tap=owner!=null && view.WizardKind(owner)?.StartsWith("swTap",StringComparison.Ordinal)==true;
            var reason=Rules.MissingHole(CounterboreCircle(view,p) || profile?.Reverse!=null || view.ShoulderRims.Any(s=>SameCenter(s.Pilot,p))?"沉孔":tap?"螺纹孔":"孔",n+1,x,y);
            if(reason.Length>0)
            {
                bool Present(bool h)=>spans.Any(s=>s.Horizontal==h && HasHoleReference(s.Dimension,p,view));
                if(!x && Present(true)) findings.Add(station+" · X 定位已有标注，实体基准或跨度待复核。");
                if(!y && Present(false)) findings.Add(station+" · Y 定位已有标注，实体基准或跨度待复核。");
                var missing=Rules.MissingHole(tap?"螺纹孔":"孔",n+1,x || Present(true),y || Present(false));
                if(missing.Length>0) missingItems.Add(missing+position);
            }
        }
        for(int n=0;n<slots.Length;n++)
        {
            var a=points[actual.Length+n*2];
            var b=points[actual.Length+n*2+1];
            bool Center(int i)=>view.CenteredSlots.Contains((slots[n].First.Edge,i));
            var x=Center(0) || Found(a,0) || Found(b,0);
            var y=Center(1) || Found(a,1) || Found(b,1);
            var skew=Math.Abs(a.X-b.X)>tolerance && Math.Abs(a.Y-b.Y)>tolerance;
            var mixed=skew && x && y && !Center(0) && !Center(1) &&
                !(Found(a,0) && Found(a,1) || Found(b,0) && Found(b,1));
            var slotKey=label+" · DC05 腰型孔 "+(n+1);
            var anchors=new object[]{slots[n].First.Edge,slots[n].Second.Edge,slots[n].Left.Entity,slots[n].Right.Entity};
            audit.Coverage.Set(slotKey+" X 定位",Located(x,true,anchors));
            audit.Coverage.Set(slotKey+" Y 定位",Located(y,false,anchors));
            audit.Coverage.Set(slotKey+" 两向定位",x && y && !mixed?true:null);
            var reason=mixed?"腰型孔 "+(n+1)+" 的两向坐标未关联同一端圆心":Rules.MissingHole("腰形孔",n+1,x,y);
            if(reason.Length>0) missingItems.Add(reason);
        }
        if(missingItems.Count>0) findings.Add(label+" · "+Rules.HoleCoverageFinding+" "+string.Join("；",missingItems));
    }

    private void CheckHoleRows(ViewGeometry view,Anchor[] holes,IDisplayDimension[] dimensions,string label,List<string> findings)
    {
        // 不再要求孔表额外保留主图代表坐标。局部孔表只豁免已逐行核实的孔。
        if(view.CheckedTableHoles.Length>0) holes=holes.Where(p=>!view.InCheckedTable(p)).ToArray();
        if(holes.Length==0) return;
        if (holes.Length>=4 && dimensions.Any(IsOrdinate))
        {
            foreach(var horizontal in new[]{true,false})
            {
                var stations=holes.Select(h=>Math.Round(Coordinate(h,horizontal)/(Rules.StationTolerance*view.Scale))*
                    Rules.StationTolerance*view.Scale).Distinct().ToArray();
                if (!Rules.OverfullStations(stations)) continue;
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

    // 同一模型配置内按槽的实际半圆柱面计数。相反方向可见的是同一槽时复用规格。
    private sealed class SlotFamily
    {
        internal readonly List<(double[] First,double[] Second,double[] Back)> Axes=new();
        internal readonly List<(ViewGeometry View,IEdge Edge)> Instances=new();
        internal int Count;
        internal bool Width,Pitch,Through;
        internal int WidthLabels,PitchLabels;
        internal IFace2 Entry;
        internal string Control;
        internal bool ProtectedLength;
        internal bool DepthShown;
        internal double Depth;
    }
    private readonly Dictionary<(ViewGeometry,IEdge),SlotFamily> slotFamilies=new();

    private void CollectSlots(IEnumerable<ViewGeometry> all)
    {
        slotFamilies.Clear();
        slotLayers.Clear();
        var groups=new Dictionary<(object Model,string Config,object Body,long Width,long Pitch,long Depth,bool Through),List<SlotFamily>>();
        foreach(var g in all.Where(v=>v.Arcs.Count>=2 && v.Scale>0 && !v.View.IsFlatPatternView()))
        {
            var slots=TrueSlots(g);
            if(slots.Length==0) continue;
            var matrix=g.View.ModelToViewTransform?.ArrayData as double[];
            var model=g.View.ReferencedDocument as IModelDoc2;
            var config=g.View.ReferencedConfiguration;
            if(matrix==null || model==null) continue;
            var controls=SlotControls(g,slots.SelectMany(s=>new object[]{s.First.Edge,s.Second.Edge,s.Left.Entity,s.Right.Entity}));
            var part=model.GetPathName();
            foreach(var s in slots)
            {
                if(g.VerifiedSlotEnds.Contains(s.First.Edge)) continue;
                var (entry,end)=SlotFaces(s.First,s.Second,matrix);
                if(entry?.Normal is not double[] normal || end?.Normal is not double[] opposite) continue;
                if(s.First.Rim.Axis==null || s.Second.Rim.Axis==null) continue;
                var one=AdjacentFaces(s.First.Edge).FirstOrDefault(f=>!Equals(f,entry));
                var two=AdjacentFaces(s.Second.Edge).FirstOrDefault(f=>!Equals(f,entry));
                if(one==null || two==null || one.GetBody() is not IBody2 body) continue;
                var a=s.First.Rim.Axis;
                var b=s.Second.Rim.Axis;
                var back=CircleEdges(one,false).FirstOrDefault(e=>SameAxis(a,e.Circle) && AdjacentFaces(e.Edge).Contains(end)).Circle;
                var other=CircleEdges(two,false).FirstOrDefault(e=>SameAxis(b,e.Circle) && AdjacentFaces(e.Edge).Contains(end)).Circle;
                if(back==null || other==null || !Rules.ParallelSlots(a,b,back,other) ||
                    !EquivalentValue(a[6],back[6]) || !EquivalentValue(b[6],other[6])) continue;
                double depth=AxisDistance(a,back);
                if(depth<=Rules.StationTolerance || !EquivalentValue(depth,AxisDistance(b,other))) continue;
                var sign=normal[0]*opposite[0]+normal[1]*opposite[1]+normal[2]*opposite[2];
                if(!Rules.TrueShape(sign)) continue;
                bool through=sign<0;
                var size=Rules.SlotSize(2*s.First.Radius,Math.Sqrt(Math.Pow(s.First.Center[0]-s.Second.Center[0],2)+
                    Math.Pow(s.First.Center[1]-s.Second.Center[1],2))/g.Scale);
                var key=(string.IsNullOrEmpty(part)?(object)model:part,config,string.IsNullOrEmpty(body.Name)?(object)body:body.Name,
                    size.Width,size.Pitch,(long)Math.Round(depth/Rules.StationTolerance),through);
                var owner=g.Owner(one);
                var name=owner?.Name;
                var spec=string.Join("|",new object[]{s.First.Edge,s.Second.Edge,s.Left.Entity,s.Right.Entity}
                    .Where(controls.ContainsKey).SelectMany(e=>controls[e]).Distinct().OrderBy(v=>v,StringComparer.Ordinal));
                var process=(Rules.IndependentHoleRequirement(name)?name:"")+"|"+(g.WizardKind(owner)??owner?.GetTypeName2())+"|"+spec;
                if(!groups.TryGetValue(key,out var choices)) groups[key]=choices=new();
                // 反向投影只复用同一个真实开口。相邻但向背不同的加工面绝不按数值配对。
                var family=choices.FirstOrDefault(f=>f.Control==process && f.Axes.Any(pair=>Rules.SameSlotEnds(pair.First,pair.Second,pair.Back,a,b)))
                    ?? choices.FirstOrDefault(f=>ReferenceEquals(f.Entry,entry) && f.Control==process &&
                        Rules.ParallelSlots(f.Axes[0].First,f.Axes[0].Second,a,b));
                if(family==null)
                {
                    family=new SlotFamily{Entry=entry,Control=process,Depth=depth};
                    choices.Add(family);
                }
                var mouth=Rules.SlotMiddle(a,b);
                var bottom=Rules.SlotMiddle(back,other);
                if(mouth!=null && bottom!=null)
                    slotLayers.Add(new SlotLayer(g,s.First,s.Second,entry,end,mouth,bottom,family));
                if(!family.Axes.Any(pair=>Rules.SameSlotEnds(pair.First,pair.Second,pair.Back,a,b)))
                {
                    family.Count++;
                    family.Axes.Add((a,b,back));
                }
                family.Through=through;
                family.Instances.Add((g,s.First.Edge));
                slotFamilies[(g,s.First.Edge)]=family;
                PluginDiagnosticLog.Record("槽实体",g.View.GetName2()+" · "+Millimetres(2*s.First.Radius)+
                    " · "+body.Name+" · "+size+" · 切深 "+Millimetres(depth)+" · 贯穿 "+through+" · 数量 "+family.Count);
            }
        }
        ConnectSlotLayers();
    }

    private void VerifySlotTotals(string sheet,List<string> findings)
    {
        foreach(var family in slotFamilies.Values.Distinct().Where(f=>f.Instances.Count>1))
        {
            var name=sheet+" · "+family.Instances[0].View.View.GetName2()+" · ";
            audit.Coverage.Set(name+"DC05 腰型孔组 "+Millimetres(family.Instances[0].View.Bounds.X)+" / "+
                string.Join(",",family.Axes[0].First.Take(3).Select(Millimetres))+" · "+family.Count+" 槽规格",
                family.Width && (family.Pitch || family.ProtectedLength)?true:null);
            if(family.WidthLabels!=1 || !family.Width ||
                (family.ProtectedLength ? family.PitchLabels>0 : family.PitchLabels!=1 || !family.Pitch))
                findings.Add(name+"D80 请核对腰形孔规格及数量，实体 "+family.Count+"，槽宽标注 "+family.WidthLabels+
                    "，圆心距标注 "+family.PitchLabels+"。独立公差和加工要求需保留。");
        }
    }

    private readonly Dictionary<string,(string Text,string Definition,double[] Axis)> slotProof=new();

    internal void VerifySlotVariables(DrawingReadback saved,List<string> findings)
    {
        if(slotProof.Count==0) return;
        var pending=new HashSet<string>(slotProof.Keys);
        foreach(var view in saved.Views)
        foreach(var d in saved.Dimensions(view))
        {
            if(!saved.Callout(d)) continue;
            var key=saved.SelectionName(d);
            if(!slotProof.TryGetValue(key,out var prior) || saved.Annotation(d) is not IAnnotation a ||
                saved.Dangling(a) || a.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden ||
                NativeParts(d)!=(prior.Definition,"") || !DetailRefersTo(a,prior.Axis)) continue;
            var shown=saved.FullTexts.TryGetValue(d,out var full)?full:DisplayText(d);
            if(Rules.SlotWidthPreserved(prior.Text,shown)) pending.Remove(key);
        }
        foreach(var name in pending)
            findings.Add("H33 「"+name+"」复开后未能核实槽宽公差、贯穿变量或端圆关联，请核对原设计。");
    }

    // H33 仅在槽长另有真实关联时移除 SW 计算异常的槽长变量，保留原有槽宽公差和终止条件。
    private bool TrySlotWidth(IDisplayDimension d,IEdge first,IEdge second,double width,double pitch)
    {
        if(d.GetAnnotation() is not IAnnotation a || a.IsDangling() ||
            a.GetAttachedEntities3() is not object[] refs || refs.Length!=1 ||
            !(refs.Contains(first) || refs.Contains(second)) || refs[0] is not IEdge rim ||
            rim.GetCurve() is not ICurve curve || !curve.IsCircle() || curve.CircleParams is not double[] axis) return false;
        var original=NativeParts(d);
        if(original.Suffix.Length!=0 || !Rules.SlotWidthOnly(original.Prefix,d.GetText(TextPrefix),width,pitch,out var next) ||
            d.GetHoleCalloutVariables() is not object[] variables || !variables.OfType<ICalloutVariable>().Any(v=>
                v.VariableName=="hw-slot-length" && v.ToleranceType==(int)swTolType_e.swTolNONE)) return false;
        var before=DisplayText(d);
        bool accepted=false;
        try
        {
            d.SetText(TextPrefix,next);
            var after=DisplayText(d);
            accepted=NativeParts(d)==(next,original.Suffix) && Rules.SlotWidthPreserved(before,after) &&
                Rules.PlainSlotWidth(d.GetText(TextPrefix),width) && d.IsHoleCallout() && !a.IsDangling() &&
                a.GetAttachedEntities3() is object[] now && now.Length==1 && now.Contains(refs[0]);
            if(accepted)
            {
                slotProof[d.GetNameForSelection()]=(before,next,axis);
                PluginDiagnosticLog.Record("H33 槽宽和圆心距",before+" → "+after+" · 圆心距 "+Millimetres(pitch));
            }
            return accepted;
        }
        catch(System.Runtime.InteropServices.COMException ex)
        {
            PluginDiagnosticLog.Record("H33 槽宽变量",ex.ToString());
            return false;
        }
        finally
        {
            if(!accepted && (NativeParts(d)!=original || DisplayText(d)!=before))
            {
                d.SetText(TextPrefix,original.Prefix);
                if(NativeParts(d)!=original || DisplayText(d)!=before || a.IsDangling())
                    throw new DrawingToolException("腰形孔原始关联未能恢复，已停止保存该草稿。");
            }
        }
    }

    private void SlotMeasures(ViewGeometry view,string label,List<string> findings,bool inspect)
    {
        if (view.Arcs.Count<2 || !(view.Scale>0)) return;
        var slots=TrueSlots(view);
        if (slots.Length==0) return;
        var tolerance=Rules.StationTolerance*view.Scale;
        var bodyBox=view.Bounds.Inset(view.Border);
        var exact=StraightProfileBounds(view);
        if(exact.Valid && Math.Abs(exact.Width-bodyBox.Width)<=EntityTolerance &&
            Math.Abs(exact.Height-bodyBox.Height)<=EntityTolerance) bodyBox=exact;
        var symmetry=new bool[2];
        var marks=new List<double[]>();
        if(inspect)
            foreach(var mark in CenterMarks(view.View))
                for(int n=0;n<mark.GroupCount;n++)
                    if(mark.GetPosition(n) is double[] {Length:>=2} point) marks.Add(point);
        for(int j=0;j<2;j++)
        {
            bool h=j==0;
            double mid=h?bodyBox.X:bodyBox.Y;
            if(!bodyBox.Valid || !slots.Any(s=>Math.Abs((s.First.Center[j]+s.Second.Center[j])/2-mid)<=tolerance) ||
                !MirrorProfile(view,bodyBox,!h)) continue;
            var shown=HasFullAxis(view.View,!h,mid);
            if(!inspect && !shown && InsertFullViewCenterline(view,!h,mid))
                shown=HasFullAxis(view.View,!h,mid);
            symmetry[j]=shown;
            if(!shown) findings.Add(label+" · H81 对称腰型孔的整体中心轴未能核实，保留孔位尺寸。");
        }
        var evidence=new List<(object[] Pair,double Value,swDimensionType_e Kind,IDisplayDimension Dim)>();
        var bodies=new HashSet<object>(slots.SelectMany(s=>new object[]{s.First.Edge,s.Second.Edge,s.Left.Entity,s.Right.Entity}));
        var dimensions=inspect ? view.OriginalDimensions : Dimensions(view.View).ToArray();
        var slotSpans=ReadLinearSpans(view.View,dimensions);
        var xProof=ProfileEvidence(view,true);
        var yProof=ProfileEvidence(view,false);
        var boundWidths=new HashSet<object>();
        var invalidLengths=new Dictionary<object,IDisplayDimension>();
        if(slotFamilies.Count>0)
        {
            foreach(var callout in dimensions)
            {
                if(!(inspect?audit.Callout(callout):callout.IsHoleCallout())) continue;
                var annotation=inspect?audit.Annotation(callout):callout.GetAnnotation() as IAnnotation;
                if(annotation==null || annotation.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden ||
                    (inspect?audit.Dangling(annotation):annotation.IsDangling())) continue;
                var refs=inspect?audit.Attached(annotation):annotation.GetAttachedEntities3() as object[];
                if(refs==null) continue;
                var matched=slots.Where(s=>refs.Contains(s.First.Edge) || refs.Contains(s.Second.Edge)).Take(2).ToArray();
                if(matched.Length!=1) continue;
                var slot=matched[0];
                if(!slotFamilies.TryGetValue((view,slot.First.Edge),out var f) || !f.Through || f.Count!=1) continue;
                var prefix=inspect?audit.Prefix(callout):callout.GetText(TextPrefix);
                var width=2*slot.First.Radius;
                if(Rules.PlainSlotWidth(prefix,width)) boundWidths.Add(slot.First.Edge);
                else if(!inspect && Rules.InvalidSlotPitch(prefix))
                    invalidLengths[slot.First.Edge]=invalidLengths.ContainsKey(slot.First.Edge)?null:callout;
            }
        }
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
                    if(options.Count==1) view.SlotPositions.Add((options[0].Horizontal,options[0].Origin,options[0].Point,SlotAnchor(arc)));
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
            zeros[i]=LocationOrigin(view,h,corner,ordinary:!view.LinkedLocations &&
                !faceTables.ContainsKey(view.View) && !manualTableLocations.ContainsKey(view.View));
            if(zeros[i] is not Anchor reference) continue;
            var origin=Coordinate(reference,h);
            ConfirmedStations(view,targets,h,origin,dimensions,slotSpans,
                point=>view.Located.Add((h,StationKey(view,point,h))));
        }
        // 两个平行槽整体镜像时，同端圆心在横向的间距即槽轴全距。另向保留实际槽长与定位。
        var mirroredSlots=new List<(bool H,Anchor[] Ends)>();
        var sameFacePair=false;
        // H81 两条槽共面且成镜像即可核实中心距。合注数量仍独立核对孔壁、深度、公差与工艺。
        var pairs=Enumerable.Range(0,slots.Length).Where(k=>slotFamilies.ContainsKey((view,slots[k].First.Edge)))
            .GroupBy(k=>slotFamilies[(view,slots[k].First.Edge)]).Where(f=>f.Key.Count==2 && f.Count()==2)
            .Select(f=>(First:f.First(),Last:f.Last())).ToList();
        if(slots.Length==2 && pairs.Count==0 && !SeparateBodies(view.View) &&
            EquivalentValue(slots[0].First.Radius,slots[1].First.Radius) &&
            view.View.ModelToViewTransform?.ArrayData is double[] slotMatrix)
        {
            var ends=slots.SelectMany(s=>new[]{s.First,s.Second}).ToArray();
            var mouths=ends.Select(arc=>AdjacentFaces(arc.Edge)
                .Where(f=>f.Normal is double[] n && Rules.FacesOpening(n,slotMatrix)).ToArray()).ToArray();
            sameFacePair=mouths[0].Any(face=>mouths.Skip(1).All(group=>group.Contains(face))) &&
                ends.All(arc=>arc.Center.Length>2 && Math.Abs(arc.Center[2]-ends[0].Center[2])<=tolerance);
            if(sameFacePair) pairs.Add((0,1));
        }
        if(!view.LinkedLocations && bodyBox.Valid && !dimensions.Any(IsOrdinate) && DesignOrigin(view)==null)
        foreach(var family in pairs)
        {
            var firstPair=endpoints[family.First];
            var otherPair=endpoints[family.Last];
            var h=Math.Abs(firstPair.A.X-firstPair.B.X)<=tolerance;
            var mid=h?bodyBox.X:bodyBox.Y;
            var members=new[]{firstPair.A,firstPair.B,otherPair.A,otherPair.B};
            var x=Coordinate(firstPair.A,h);
            var y=Coordinate(otherPair.A,h);
            if(Math.Abs(Coordinate(firstPair.B,h)-x)>tolerance || Math.Abs(Coordinate(otherPair.B,h)-y)>tolerance ||
                Math.Abs(x-y)<=tolerance || Math.Abs(x+y-2*mid)>tolerance) continue;
            var a=firstPair.A;
            var b=Math.Abs(Coordinate(otherPair.A,!h)-Coordinate(a,!h))<=tolerance?otherPair.A:otherPair.B;
            var otherEnd=Equals(b.Entity,otherPair.A.Entity)?otherPair.B:otherPair.A;
            if(Math.Abs(Coordinate(a,!h)-Coordinate(b,!h))>tolerance ||
                Math.Abs(Coordinate(firstPair.B,!h)-Coordinate(otherEnd,!h))>tolerance ||
                !EquivalentValue(a.Diameter,b.Diameter)) continue;
            // 内部切线可能把整图分段为不等数量的边。镜像槽及两侧真实外轮廓可核实这个方向的对称，
            // 不要求无关内特征也成镜像。必须是同一加工面上的槽组。
            var low=h?bodyBox.Left:bodyBox.Bottom;
            var high=h?bodyBox.Right:bodyBox.Top;
            var index=h?0:1;
            bool At(ProjectedEdge edge,double at)=>edge.Entity is IEdge && edge.Aligned(!h) &&
                Math.Abs(edge.Start[index]-at)<=tolerance && edge.Length>tolerance;
            var outerMirrored=view.Lines.Any(left=>At(left,low) &&
                view.Lines.Any(right=>At(right,high) && left.MatchesMirror(right,bodyBox,!h)));
            if(!outerMirrored && !MirrorProfile(view,bodyBox,!h)) continue;
            var axis=HasFullAxis(view.View,!h,mid) ||
                !inspect && InsertFullViewCenterline(view,!h,mid) && HasFullAxis(view.View,!h,mid);
            bool AddPitch(Anchor one,Anchor two)=>AddLinear(view,one.Entity,two.Entity,Math.Abs(y-x)/view.Scale,
                h,-2*Offset,fromDatum:true,midpoint:mid,verify:d=>HasHoleReference(d,one,view) && HasHoleReference(d,two,view));
            bool RealSlotCenters(LinearSpan span)
            {
                if(span.Horizontal!=h || !Rules.SameLinearExtent(span.Start,span.End,x,y,tolerance) ||
                    (audit?.Overridden(span.Dimension)??span.Dimension.GetOverride()) ||
                    !span.Dimension.ShowDimensionValue || span.Annotation.IsDangling() ||
                    span.Annotation.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden ||
                    !(Math.Abs((audit?.ProjectionSpan(span.Dimension)??ReadValue(span.Dimension))-
                        Math.Abs(y-x)/view.Scale)<=Rules.StationTolerance)) return false;
                var refs=audit?.Attached(span.Annotation)??span.Annotation.GetAttachedEntities3() as object[];
                if(refs is not {Length:2} || refs[0] is not ISketchPoint firstPoint ||
                    refs[1] is not ISketchPoint secondPoint || Equals(firstPoint,secondPoint)) return false;
                int Identify(ISketchPoint p)
                {
                    if(SketchPosition(view,p) is not double[] xy || xy.Length<2) return -1;
                    var possible=Enumerable.Range(0,endpoints.Length).Where(i=>
                        Math.Abs((endpoints[i].A.X+endpoints[i].B.X)/2-xy[0])<=tolerance &&
                        Math.Abs((endpoints[i].A.Y+endpoints[i].B.Y)/2-xy[1])<=tolerance).Take(2).ToArray();
                    return possible.Length==1?possible[0]:-1;
                }
                var one=Identify(firstPoint);
                var two=Identify(secondPoint);
                return one==family.First && two==family.Last || one==family.Last && two==family.First;
            }
            var proven=axis && (slotSpans.Any(s=>PairedSpan(view,s,h,a,b) || PairedSpan(view,s,h,firstPair.B,otherEnd) ||
                RealSlotCenters(s)) ||
                !inspect && (AddPitch(a,b) || AddPitch(firstPair.B,otherEnd)));
            if(!proven)
            {
                findings.Add(label+" · H81 对称双槽的中心线和两槽中心距未完整关联，请复核两向定位。");
                continue;
            }
            foreach(var p in members)
            {
                view.Located.Add((h,StationKey(view,p,h)));
                view.SymmetricSlotStations.Add((h,Coordinate(p,h)));
            }
            mirroredSlots.Add((h,members));
            PluginDiagnosticLog.Record("H81 对称槽中心距",label+" · "+Millimetres(Math.Abs(y-x)/view.Scale));
        }
        if(!inspect) LocateSlotRows(view,zeros,dimensions,findings);
        var groups=Enumerable.Range(0,slots.Length).Select(i=>new[]{i}).ToArray();
        var byFamily=Enumerable.Range(0,slots.Length).Where(i=>slotFamilies.ContainsKey((view,slots[i].First.Edge)))
            .GroupBy(i=>slotFamilies[(view,slots[i].First.Edge)]);
        foreach(var family in byFamily)
        {
            var members=family.ToArray();
            foreach(var i in members) groups[i]=members;
        }
        // 共用槽形规格与位置无关。左右槽无需关于零件镜像，仍各自核对定位。
        if(sameFacePair && groups[0].Length==1 && groups[1].Length==1 &&
            SameSlotSpecification(slots[0].First,slots[0].Second,slots[1].First,slots[1].Second))
        {
            var members=new[]{0,1};
            groups[0]=groups[1]=members;
        }
        var sharedWidths=new HashSet<int>();
        var sharedPitches=new HashSet<int>();
        int row=0,slotIndex=0;
        foreach (var (first,second,left,right) in slots)
        {
            int index=slotIndex++;
            var members=groups[index];
            var key=members[0];
            slotFamilies.TryGetValue((view,first.Edge),out var family);
            var count=Math.Max(family?.Count??0,members.Length);
            var prefix=Rules.RepeatedSizePrefix(count);
            var ends=inspect?null:new[]{targets[2*index],targets[2*index+1]};
            var a=first.Center;
            var b=second.Center;
            var dx=b[0]-a[0];
            var dy=b[1]-a[1];
            var length=Math.Sqrt(dx*dx+dy*dy);
            if (!(length>tolerance)) continue;
            var width=2*first.Radius;
            var pitch=length/view.Scale;
            if(family==null && !view.VerifiedSlotEnds.Contains(first.Edge))
            {
                findings.Add(label+" · H83 腰型孔 "+(index+1)+" 的入口、台肩或终止面未能核实，请复核通盲及槽深。");
                if(inspect) audit.Coverage.Set(label+" · DC05 腰型孔 "+(index+1)+" 终止及深度",null);
            }
            var axial=evidence.Where(item=>item.Pair.Contains(first.Edge) && item.Pair.Contains(second.Edge) &&
                item.Kind is swDimensionType_e.swLinearDimension or swDimensionType_e.swHorLinearDimension or
                    swDimensionType_e.swVertLinearDimension).ToArray();
            var along=axial.Select(e=>e.Value).ToArray();
            var overall=axial.Where(e=>Math.Abs(e.Value-width-pitch)<=Rules.StationTolerance).ToArray();
            var controlled=overall.Any(e=>!e.Dim.IsReferenceDim() || !PlainLinearCandidate(e.Dim) ||
                inspect && audit.Parameter(e.Dim)?.Tolerance?.Type is int toleranceType && toleranceType!=(int)swTolType_e.swTolNONE);
            if(controlled && family!=null) family.ProtectedLength=true;
            if(inspect && (!marks.Any(m=>Close(m[0],a[0]) && Close(m[1],a[1])) ||
                !marks.Any(m=>Close(m[0],b[0]) && Close(m[1],b[1]))))
                findings.Add(label+" · H80 请核对腰型孔 "+(index+1)+" 的两端圆心标记。");
            for(int j=0;j<2;j++)
                if(Rules.SlotCentered(a[j],b[j],j==0?bodyBox.X:bodyBox.Y,view.Scale,symmetry[j],symmetry[j]))
                    view.CenteredSlots.Add((first.Edge,j));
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
            var direct=along.Any(v=>Math.Abs(v-pitch)<=Rules.StationTolerance);
            bool needPitch=Rules.RequireSlotCenters(width,pitch,along,controlled,stations);
            if(inspect && !controlled && overall.Length>0 && !stations)
                findings.Add(label+" · H80 腰型孔 "+(index+1)+" 请优先保留端圆心距，核对重复参考总长。");
            var labeled=view.VerifiedSlotEnds.Contains(first.Edge) && view.VerifiedSlotEnds.Contains(second.Edge);
            if(labeled)
            {
                hasWidth=true;
                needPitch=false;
            }
            if(aligned && !labeled && !boundWidths.Contains(first.Edge) &&
                left.Aligned(horizontal) && right.Aligned(horizontal))
            {
                var i=horizontal?1:0;
                var low=Math.Min(left.Start[i],right.Start[i]);
                var high=Math.Max(left.Start[i],right.Start[i]);
                if(Rules.DatumStation(high-low,width*view.Scale,view.Scale))
                {
                    var directWidth=RequireProfileSpan(view,!horizontal,low,high,true);
                    hasWidth |= !directWidth && Rules.SameDatumCoverage(low,high,CommonStation(view.View,!horizontal),
                        horizontal?yProof:xProof,view.Scale);
                }
            }
            if(inspect && family!=null && family.Instances.Count>1 && !labeled)
            {
                if(boundWidths.Contains(first.Edge)) { family.Width=true; family.WidthLabels++; }
                foreach(var e in evidence)
                {
                    if(e.Pair.Contains(left.Entity) && e.Pair.Contains(right.Entity) && Math.Abs(e.Value-width)<=Rules.StationTolerance)
                    {
                        family.WidthLabels++;
                        family.Width |= Rules.FilletCountMatches(audit.Prefix(e.Dim),family.Count);
                    }
                    if(e.Pair.Contains(first.Edge) && e.Pair.Contains(second.Edge) && Math.Abs(e.Value-pitch)<=Rules.StationTolerance)
                    {
                        family.PitchLabels++;
                        family.Pitch |= string.IsNullOrEmpty(audit.Prefix(e.Dim));
                    }
                }
                continue;
            }
            if (inspect)
            {
                if(members.Length>1)
                {
                    bool AppliesToMember((object[] Pair,double Value,swDimensionType_e Kind,IDisplayDimension Dim) item,bool widthCheck)
                    {
                        return members.Any(i=>widthCheck
                            ? item.Pair.Contains(slots[i].Left.Entity) && item.Pair.Contains(slots[i].Right.Entity)
                            : item.Pair.Contains(slots[i].First.Edge) && item.Pair.Contains(slots[i].Second.Edge));
                    }
                    hasWidth|=evidence.Any(e=>AppliesToMember(e,true) && EquivalentValue(e.Value,width) &&
                        Rules.FilletCountMatches(audit.Prefix(e.Dim),count));
                    if(evidence.Any(e=>AppliesToMember(e,false) && EquivalentValue(e.Value,pitch) &&
                        string.IsNullOrWhiteSpace(audit.Prefix(e.Dim)))) needPitch=false;
                }
                if(boundWidths.Contains(first.Edge))
                {
                    if(hasWidth) findings.Add(label+" · H34 同一腰形孔槽宽已在原生孔标注中表达，请核对重复尺寸。");
                    hasWidth=true;
                }
                var slotId=label+" · DC05 腰形孔 "+(index+1)+" · ";
                audit.Coverage.Set(slotId+"槽宽 "+Millimetres(width),hasWidth?true:null);
                audit.Coverage.Set(slotId+"端圆心距 "+Millimetres(pitch),!needPitch?true:null);
                if (!hasWidth) findings.Add(label+" · HS06 请核对真形腰形孔槽宽 "+Millimetres(width)+"。");
                if (needPitch) findings.Add(label+" · HS06 请核对腰形孔圆心距 "+Millimetres(pitch)+" 或同一基准的两端孔心位置。");
                // 每个槽的 X/Y 定位由 CheckPositionCoverage 按共线、共基准逐槽复核。
                if (along.Any(v=>Math.Abs(v-pitch)<=Rules.StationTolerance) &&
                    (stations || along.Any(v=>Math.Abs(v-pitch-width)<=Rules.StationTolerance)))
                    findings.Add(label+" · HS06 槽长与端圆心定位可能闭合，请保留设计公差并核对参考尺寸。");
                continue;
            }
            // 仅同一槽的真实关联可替代普通参考总长，模型控制总长和双基准保留。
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
                        verify:d=>!d.GetOverride() && Math.Abs(ReadValue(d)-value)<=Rules.StationTolerance &&
                        d.GetAnnotation() is IAnnotation note && note.GetAttachedEntities3() is object[] attached &&
                        attached.Length==2 && attached.Contains(one) && attached.Contains(two) &&
                        (centers || prefix.Length==0 || MarkQuantity(d)));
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
                if(marked.Contains(key) || family!=null && (centers?family.Pitch:family.Width))
                {
                    if(original!=null && original.IsReferenceDim() && PlainLinearCandidate(original)) HideDimension(original);
                    return true;
                }
                if(present && original==null && (centers || prefix.Length==0)) return true;
                if(present && prefix.Length==0)
                {
                    marked.Add(key);
                    if(family!=null) { if(centers) family.Pitch=true; else family.Width=true; }
                    return true;
                }
                if(original!=null && (!original.IsReferenceDim() || !PlainLinearCandidate(original)))
                {
                    if(!centers && prefix.Length>0 && !Rules.FilletCountMatches(original.GetText(TextPrefix),count))
                    {
                        findings.Add(label+" · H82 已保留独立槽宽控制，请核对同组数量 "+count+"。");
                        return true;
                    }
                    marked.Add(key);
                    if(family!=null) { if(centers) family.Pitch=true; else family.Width=true; }
                    return true;
                }
                bool ok=original!=null ? centers || MarkQuantity(original) : Measure(one,two,value,centers);
                if(ok)
                {
                    marked.Add(key);
                    if(family!=null) { if(centers) family.Pitch=true; else family.Width=true; }
                }
                return ok;
            }
            bool pitchDefined=labeled;
            bool ActualPitch()=>direct || sharedPitches.Contains(key) || family?.Pitch==true;
            bool repair=!labeled && invalidLengths.TryGetValue(first.Edge,out var problem) && problem!=null;
            if(repair)
            {
                pitchDefined=Define(first.Edge,second.Edge,pitch,true,!needPitch,sharedPitches);
                if(pitchDefined && ActualPitch() && TrySlotWidth(invalidLengths[first.Edge],first.Edge,second.Edge,width,pitch))
                    hasWidth=true;
            }
            if (!labeled && !boundWidths.Contains(first.Edge) && !Define(left.Entity,right.Entity,width,false,hasWidth,sharedWidths))
                findings.Add(label+" · HS06 腰形孔槽宽未能关联两侧实线。");
            if(!repair && !labeled)
                pitchDefined=controlled || stations && !direct ||
                    Define(first.Edge,second.Edge,pitch,true,!needPitch,sharedPitches);
            if (!pitchDefined)
                findings.Add(label+" · HS06 腰形孔圆心距未能关联两端圆心。");
            if(!controlled && !labeled && pitchDefined && (direct || sharedPitches.Contains(key)) && !stations &&
                (hasWidth || boundWidths.Contains(first.Edge) || sharedWidths.Contains(key) || family?.Width==true))
                foreach(var total in overall)
                    if(total.Dim.IsReferenceDim() && PlainLinearCandidate(total.Dim) &&
                        total.Dim.GetAnnotation() is IAnnotation retained && !retained.IsDangling() &&
                        retained.GetAttachedEntities3() is object[] refs && refs.Length==2 &&
                        refs.Contains(first.Edge) && refs.Contains(second.Edge)) HideDimension(total.Dim);
            var preferred=Rules.SlotDatumEnd(a[0],a[1],b[0],b[1],zeros[0]?.X,zeros[1]?.Y);
            if(!aligned)
            {
                int Known(Anchor e)=>(view.Located.Contains((true,StationKey(view,e,true)))?1:0)+
                    (view.Located.Contains((false,StationKey(view,e,false)))?1:0);
                if(Known(ends[0])!=Known(ends[1])) preferred=Known(ends[0])>Known(ends[1])?0:1;
            }
            foreach(var direction in new[]{horizontal,!horizontal})
            {
                if(view.CenteredSlots.Contains((first.Edge,direction?0:1)) && pitchDefined) continue;
                if(zeros[direction?0:1] is not Anchor origin) continue;
                var station=Coordinate(origin,direction);
                bool Located(Anchor e)=>view.Located.Contains((direction,StationKey(view,e,direction))) ||
                    Math.Abs(Coordinate(e,direction)-station)<=tolerance;
                if(aligned && !Rules.NeedsSlotLocation(true,Located(ends[0]),Located(ends[1]),pitchDefined)) continue;
                // 斜槽保留原有角度和圆心距，选择同一端作两向定位，不拼接不同端点的坐标。
                var near=aligned && Located(ends[preferred]) && !Located(ends[1-preferred]) ? ends[1-preferred] : ends[preferred];
                var point=Coordinate(near,direction);
                var value=Math.Abs(point-station)/view.Scale;
                if(value<=Rules.StationTolerance || Located(near)) continue;
                if(!view.CenteredSlots.Contains((first.Edge,direction?0:1)) &&
                    QueueLocations(view,new[]{near},origin,direction,findings)) continue;
                var level=Offset*(2+row%3);
                var outward=Coordinate(near,!direction)>=(direction?view.Bounds.Y:view.Bounds.X);
                if(AddLinear(view,origin.Entity,near.Entity,value,direction,direction==outward?level:-level,fromDatum:true,
                    midpoint:(station+point)/2,verify:d=>ReadLinearSpans(view.View,new[]{d}).Any(s=>
                        DatumHoleSpan(view,new[]{near},s,direction,station))))
                {
                    RememberStation(view.View,direction,station);
                    view.Located.Add((direction,StationKey(view,near,direction)));
                }
                else findings.Add(label+" · 腰形孔未能关联"+(direction?"水平":"竖直")+"定位基准。");
            }
            row++;
        }
        foreach(var pair in mirroredSlots)
        {
            bool h=pair.H;
            var origin=h?bodyBox.Bottom:bodyBox.Left;
            bool LocatedEnd(Anchor p)=>view.Located.Contains((!h,StationKey(view,p,!h))) ||
                slotSpans.Any(s=>DatumHoleSpan(view,new[]{p},s,!h,origin) ||
                    DatumHoleSpan(view,new[]{p},s,!h,h?bodyBox.Top:bodyBox.Right));
            // 中心距和中心线已经独立核实。是否能将两个槽合并规格，与横向定位去重无关。
            bool ready=symmetry[h?1:0] || pair.Ends.Take(2).Any(LocatedEnd) && pair.Ends.Skip(2).Any(LocatedEnd);
            foreach(var s in slotSpans.Where(s=>s.Horizontal==h && !ChainControl(s) &&
                (DatumHoleSpan(view,pair.Ends,s,h,h?bodyBox.Left:bodyBox.Bottom) ||
                 DatumHoleSpan(view,pair.Ends,s,h,h?bodyBox.Right:bodyBox.Top))))
                if(inspect) findings.Add(label+" · H81 对称双槽已有中心距，请核实同向边距是否重复。");
                else if(ready && CanReplacePlainDimension(s.Dimension)) HideRedundantDimension(s.Dimension);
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

    private bool SameSlotSpecification(ProjectedArc first,ProjectedArc second,
        ProjectedArc otherFirst,ProjectedArc otherSecond)
    {
        var arcs=new[]{first,second,otherFirst,otherSecond};
        var axes=arcs.Select(arc=>arc.Rim.Axis).ToArray();
        if(axes.Any(axis=>axis==null) || !Rules.ParallelSlots(axes[0],axes[1],axes[2],axes[3]) ||
            arcs.Any(arc=>Math.Abs(arc.Radius-first.Radius)>Rules.StationTolerance)) return false;
        var walls=arcs.Select(a=>AdjacentFaces(a.Edge).FirstOrDefault(face=>
            face.GetSurface() is ISurface surface && surface.IsCylinder())).ToArray();
        var owners=walls.Select(w=>w?.GetFeature() as IFeature).ToArray();
        if(owners[0]==null || owners.Any(o=>o==null || o.Name!=owners[0].Name) ||
            Rules.IndependentHoleRequirement(owners[0].Name)) return false;
        var depths=new List<double>();
        for(int i=0;i<arcs.Length;i++)
        {
            var mouth=axes[i];
            var exits=CircleEdges(walls[i],false).Where(e=>!Equals(e.Edge,arcs[i].Edge) &&
                SameAxis(mouth,e.Circle) && EquivalentValue(e.Circle[6],mouth[6]))
                .Select(e=>Math.Abs(AxisDistance(mouth,e.Circle))).Where(x=>x>Rules.StationTolerance).ToArray();
            if(exits.Length==0 || exits.Any(x=>!EquivalentValue(x,exits[0]))) return false;
            depths.Add(exits[0]);
        }
        return depths.All(x=>EquivalentValue(x,depths[0]));
    }
}
