using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using End = Upton.Pdm.SolidWorks.Drawing.DrawingAnnotationRules.HoleEnd;

namespace Upton.Pdm.SolidWorks.Drawing;

internal sealed partial class DrawingDimensioner
{
    private const int TextSuffix = (int)swDimensionTextParts_e.swDimensionTextSuffix;
    internal static bool Auxiliary(IView view) => view.Type == (int)swDrawingViewTypes_e.swDrawingAuxiliaryView ||
        (view.GetName2() ?? "").StartsWith(DrawingAnnotationRules.OpeningViewPrefix,StringComparison.Ordinal);

    // 只把值带到复开阶段，不携带视图、边或模型 COM 对象。
    internal List<(string View,string Source,string Config,double[][] Rims,string Message)> PendingRings=new();

    private sealed class HoleProfile
    {
        internal Anchor Rim;
        internal IFace2 Face;
        internal IFace2 Wall;
        internal End End;
        internal double Depth;
        internal Counterbore? Reverse;
        internal IFace2 Exit;
        internal double[] ExitCircle;
        internal double[] OppositeRim;
        internal string Scope;
        internal bool Diagonal;
        internal string Family;
        internal IFeature Source;
        internal bool Independent;
        internal string Control="";
        internal DrawingAnnotationRules.WallExtent Extent;
        internal string Termination => DrawingAnnotationRules.ScopedEndText(End,Depth,Extent);
    }

    // CL03/04 由孔口沿同一圆柱壁追至另一条整圆边。台阶和相交孔不能当平底盲孔。
    private static End ReadEnd(IFace2 end, double[] axis, double[] normal)
    {
        if (IsPerpendicularPlane(end, axis) && end.Normal is double[] endNormal)
        {
            var dot = normal.Zip(endNormal, (a,b) => a*b).Sum();
            if (dot < -0.999) return End.Through;
            if (dot > 0.999 && end.GetLoopCount() == 1) return End.Flat;
        }
        if (end.FaceInSurfaceSense() && end.GetSurface() is ISurface surface && surface.IsCone() &&
            CircleEdges(end).Count() == 1) return End.DrillPoint;
        return End.Unknown;
    }

    private static HoleProfile Profile(ViewGeometry view, Anchor rim)
    {
        if (view.Profiles.TryGetValue(rim.Entity, out var known)) return known;
        view.Profiles[rim.Entity] = null;
        var (face,wall) = view.OpeningFor(rim);
        if (wall == null || face?.Normal is not double[] normal) return null;
        // 螺纹、锥口使用原生孔标注。普通孔轮廓不重复追溯其孔底和钻尖。
        var source = view.Owner(wall);
        var kind = view.WizardKind(source);
        if (kind != null && IsThreadOrCountersink(kind)) return null;
        var rings = CircleEdges(wall).ToArray();
        if (rings.Length != 2 || !rings.Any(r => ReferenceEquals(r.Edge, rim.Entity))) return null;
        var far = rings.FirstOrDefault(r => !ReferenceEquals(r.Edge, rim.Entity));
        if (far.Edge == null) return null;
        var bottom = AdjacentFaces(far.Edge).FirstOrDefault(f => !ReferenceEquals(f, wall));
        if (bottom == null || !SameAxis(rim.Axis, far.Circle)) return null;
        var depth = AxisDistance(rim.Axis, far.Circle);
        if (!(depth > DrawingAnnotationRules.StationTolerance)) return null;
        var end = ReadEnd(bottom, rim.Axis, normal);
        var sourceName = source?.Name;
        // IG05～08 源特征为空时仍要求两条整圆边在同一实体圆柱壁上，终止面由实际邻接关系确定。
        var imported=DrawingAnnotationRules.ImportedFaceSource(source?.GetTypeName2());
        if(imported && (!PlainBoreSource(wall,source) || !Equals(face.GetBody(),wall.GetBody()) ||
            !Equals(bottom.GetBody(),wall.GetBody()) || Math.Abs(far.Circle[6]*2-rim.Diameter)>DrawingAnnotationRules.StationTolerance))
            return null;
        var result = new HoleProfile { Rim = rim, Face = face, Wall = wall, Depth = depth, End = end,
            Source=source, Family=kind??source?.GetTypeName2()??"无历史圆柱孔",
            Exit = bottom, ExitCircle = far.Circle, Scope = DrawingAnnotationRules.IndependentHoleRequirement(sourceName) ? sourceName : "" };
        if (end == End.Through && bottom.GetLoopCount() == 2)
        {
            // 圆环肩部也可能法向相反。只有外圈继续通向背面开口才算反面沉孔。
            var shoulder = CircleEdges(bottom).Where(r => SameAxis(rim.Axis, r.Circle) &&
                r.Circle[6]*2 > rim.Diameter + EntityTolerance).ToArray();
            if (shoulder.Length == 1)
            {
                var ring = shoulder[0];
                var diameter = ring.Circle[6]*2;
                var outer = AdjacentFaces(ring.Edge).FirstOrDefault(f => IsInternalCylinder(f, ring.Circle, diameter));
                if (outer == null) return null;
                var mouths = CircleEdges(outer).Where(r => !ReferenceEquals(r.Edge, ring.Edge)).ToArray();
                if (mouths.Length != 1) return null;
                var mouth = mouths[0];
                var step = AxisDistance(mouth.Circle, ring.Circle);
                if (!DrawingAnnotationRules.HasCounterboreDimensions(diameter, rim.Diameter, step) ||
                    Math.Abs(AxisDistance(mouth.Circle, rim.Axis)-depth-step) > DrawingAnnotationRules.StationTolerance ||
                    !AdjacentFaces(mouth.Edge).Any(f => IsPerpendicularPlane(f, rim.Axis) && f.Normal is double[] n &&
                        n.Zip(normal, (a,b) => a*b).Sum() < -0.999)) return null;
                result.Reverse = new Counterbore(new Anchor(mouth.Edge,rim.X,rim.Y,diameter,mouth.Circle),
                    rim,ring.Circle,step," 通",outer,wall);
            }
        }
        if (!result.Reverse.HasValue && (end == End.Unknown || !imported && !PlainBoreSource(wall,source))) return null;
        return view.Profiles[rim.Entity] = result;
    }

    private static bool SameSpec(HoleProfile a, HoleProfile b) =>
        a != null && b != null && DrawingAnnotationRules.SameControl(a.Control,b.Control) && a.Face!=null && ReferenceEquals(a.Face,b.Face) && a.End == b.End &&
        DrawingAnnotationRules.CompatibleMachining(a.Family,b.Family,a.Scope,b.Scope,
            (a.Independent || b.Independent) && !(a.Independent && b.Independent && !string.IsNullOrEmpty(a.Control) &&
                !DrawingAnnotationRules.IndependentHoleRequirement(a.Control) && !DrawingAnnotationRules.PreserveChainControl(a.Control)),
            a.Source!=null && ReferenceEquals(a.Source,b.Source)) &&
        (a.End != End.Through || a.Reverse.HasValue || ReferenceEquals(a.Exit,b.Exit) && a.Extent == b.Extent) &&
        Math.Abs(a.Rim.Diameter-b.Rim.Diameter) <= DrawingAnnotationRules.StationTolerance &&
        Math.Abs(a.Depth-b.Depth) <= DrawingAnnotationRules.StationTolerance &&
        a.Reverse.HasValue == b.Reverse.HasValue && (!a.Reverse.HasValue ||
            Math.Abs(a.Reverse.Value.Depth-b.Reverse.Value.Depth) <= DrawingAnnotationRules.StationTolerance &&
            Math.Abs(a.Reverse.Value.Mouth.Diameter-b.Reverse.Value.Mouth.Diameter) <= DrawingAnnotationRules.StationTolerance &&
            ReferenceEquals(HoleOpeningFace(a.Reverse.Value.Mouth),HoleOpeningFace(b.Reverse.Value.Mouth)));

    // 仅在本次读图内共用同一个贯通通道。正反两端须成对匹配，不能用同轴的独立加工抵扣。
    private static bool PlainThrough(HoleProfile p) =>
        p!=null && p.Wall!=null && p.End==End.Through && !p.Reverse.HasValue && !p.Independent &&
        p.Control=="" && p.Extent==DrawingAnnotationRules.WallExtent.Through && !p.Diagonal &&
        string.IsNullOrEmpty(p.Scope) && p.Rim.Axis?.Length>=7 && (p.OppositeRim??p.ExitCircle)?.Length>=7;

    private static bool SharedThroughCandidate(HoleProfile[] group) =>
        group.Length>0 && group.All(PlainThrough);

    private static bool SamePassage(HoleProfile a,HoleProfile b,bool reverse)
    {
        if(!PlainThrough(a) || !PlainThrough(b)) return false;
        var endA=a.OppositeRim??a.ExitCircle;
        var endB=b.OppositeRim??b.ExitCircle;
        // 双耳的两段孔壁由 InspectWall 逐侧证实，中间通路和两端外圆须一致。
        return (ReferenceEquals(a.Wall,b.Wall) || a.OppositeRim!=null && b.OppositeRim!=null) &&
            DrawingAnnotationRules.SameOpening(a.Rim.Axis,reverse?endB:b.Rim.Axis) &&
            DrawingAnnotationRules.SameOpening(endA,reverse?b.Rim.Axis:endB);
    }

    private bool CoveredThrough(IModelDoc2 model,string config,HoleProfile[] group)
    {
        if(throughGroups.Count==0 || !SharedThroughCandidate(group)) return false;
        bool Matched(HoleProfile[] saved,bool reverse)=>saved.Length==group.Length &&
            saved.All(p=>group.Count(q=>SamePassage(p,q,reverse))==1) &&
            group.All(q=>saved.Count(p=>SamePassage(p,q,reverse))==1);
        return throughGroups.Any(g=>ReferenceEquals(g.Model,model) && g.Config==config &&
            (Matched(g.Paths,true) || Matched(g.Paths,false)));
    }

    private void RememberThrough(IModelDoc2 model,string config,HoleProfile[] group) =>
        throughGroups.Add((model,config,group));

    private IEnumerable<HoleProfile[]> HoleGroups(ViewGeometry view, Anchor[] holes)
    {
        var groups = new List<List<HoleProfile>>();
        var probes = new Dictionary<IFace2,WallProbe>();
        foreach (var rim in holes)
        {
            if (CounterboreCircle(view,rim)) continue;
            var profile = Profile(view,rim);
            if (profile == null) continue;
            profile.Control=OpeningControl(view,rim.Entity);
            profile.Independent=profile.Control!="";
            if (profile.Extent==DrawingAnnotationRules.WallExtent.Unverified) InspectWall(view,profile,probes);
            // P01 反面加工按实际台肩和孔口面分组，底孔出口可能落在不同的正面。
            var group = groups.FirstOrDefault(g => profile.Reverse is Counterbore back
                ? g[0].Reverse is Counterbore seed && SameSectionSpec(seed,back,view)
                : SameSpec(g[0],profile));
            if (group == null) groups.Add(new List<HoleProfile> { profile });
            else if (group.All(p => !ReferenceEquals(p.Wall,profile.Wall))) group.Add(profile);
        }
        var result = groups.Select(group => group.ToArray()).ToArray();
        MarkDiagonalPairs(result,view.Scale);
        return result;
    }

    private bool ConfirmRow(ViewGeometry view, Anchor[] row, bool horizontal, out double pitch)
    {
        pitch = 0;
        var scale = view.Scale;
        if (row.Length < DrawingAnnotationRules.MinimumChainHoleCount ||
            row.Select(r => r.Entity).Distinct().Count() != row.Length ||
            row.Any(r => Math.Abs(Coordinate(r,!horizontal)-Coordinate(row[0],!horizontal)) >
                scale * DrawingAnnotationRules.StationTolerance)) return false;
        var first = Profile(view,row[0]);
        if(!CompatibleOpeningControls(view,row)) return false;
        if (first == null)
        {
            // 同一向导种子的镜向或线性阵列允许核对孔位，不能用攻丝底径代替螺纹规格。
            var face = view.OpeningFor(row[0]).Face;
            IFeature Source(Anchor r) => view.Owner(view.OpeningFor(r).Wall);
            var source = Source(row[0]);
            bool SameFace(Anchor r)
            {
                var candidate = view.OpeningFor(r).Face;
                return ReferenceEquals(candidate,face) || Auxiliary(view.View) &&
                    DrawingAnnotationRules.SameMachiningPlane(row[0].Axis,r.Axis,face?.Normal as double[],candidate?.Normal as double[]);
            }
            if (face == null || source?.GetTypeName2() != "HoleWzd" ||
                row.Any(r => !SameFace(r) || !ReferenceEquals(Source(r),source) ||
                    Math.Abs(row[0].Diameter-r.Diameter) > DrawingAnnotationRules.StationTolerance)) return false;
        }
        else if (row.Any(r => !SameSpec(first, Profile(view,r)))) return false;
        return DrawingAnnotationRules.EqualStations(row.Select(r => Coordinate(r,horizontal)/scale).ToArray(), out pitch);
    }

    private IEnumerable<(Anchor[] Row, double Pitch, double Ux, double Uy)> SlotRows(ViewGeometry view)
    {
        var scale = view.Scale;
        var tolerance = DrawingAnnotationRules.StationTolerance;
        var slots = TrueSlots(view).Select(slot =>
        {
            var a = slot.First.Center;
            var b = slot.Second.Center;
            if (b[0] < a[0]-tolerance || Math.Abs(b[0]-a[0]) <= tolerance && b[1] < a[1])
                (a,b) = (b,a);
            var x = (b[0]-a[0])/scale;
            var y = (b[1]-a[1])/scale;
            var edge = ReferenceEquals(a,slot.First.Center) ? slot.First.Edge : slot.Second.Edge;
            slotFamilies.TryGetValue((view,slot.First.Edge),out var face);
            return (Anchor: new Anchor(edge,a[0],a[1]), Face: face, Radius: slot.First.Radius, X: x, Y: y);
        }).Where(s => s.Face != null).ToArray();
        var marked = new HashSet<object>();
        foreach (var slot in slots)
        {
            if (!marked.Add(slot.Anchor.Entity)) continue;
            var length = Math.Sqrt(slot.X*slot.X+slot.Y*slot.Y);
            if (!(length > tolerance)) continue;
            var ux = slot.X/length;
            var uy = slot.Y/length;
            var matches = new List<(Anchor A, double Position)>();
            foreach (var other in slots)
                if (ReferenceEquals(slot.Face,other.Face) && Math.Abs(slot.X-other.X) <= tolerance &&
                    Math.Abs(slot.Y-other.Y) <= tolerance && Math.Abs(slot.Radius-other.Radius) <= tolerance &&
                    DrawingAnnotationRules.SlotStation((other.Anchor.X-slot.Anchor.X)/scale,
                        (other.Anchor.Y-slot.Anchor.Y)/scale,ux,uy,out var distance))
                {
                    matches.Add((other.Anchor,distance));
                    marked.Add(other.Anchor.Entity);
                }
            var row = matches.OrderBy(x => x.Position).ToArray();
            var stations=row.Select(x=>x.Position).ToArray();
            foreach(var run in DrawingAnnotationRules.EqualRuns(stations))
            {
                var segment=row.Skip(run.Start).Take(run.Count).ToArray();
                if(DrawingAnnotationRules.EqualStations(segment.Select(x=>x.Position).ToArray(),out var pitch))
                    yield return (segment.Select(x=>x.A).ToArray(),pitch,ux,uy);
            }
        }
    }

    private void AddSlotPitch(ViewGeometry view, List<string> findings)
    {
        if (view.View.IsFlatPatternView()) return;
        var label=view.View.GetName2();
        SlotMeasures(view,label,findings,inspect:false);
        CheckFeatureGroups(view,label,findings,null);
    }

    // LA16 先关联同系列槽的横向首站与跨度。其余方向仍由 H80～83 逐槽处理。
    private void LocateSlotRows(ViewGeometry view,Anchor?[] zeros,IDisplayDimension[] dimensions,List<string> findings)
    {
        if(IndividualStations || view.LinkedLocations || view.Arcs.Count<2*DrawingAnnotationRules.MinimumChainHoleCount ||
            dimensions.Any(IsOrdinate) || document.GetUserPreferenceIntegerValue((int)swUserPreferenceIntegerValue_e.swUnitsLinear)
                !=(int)swLengthUnit_e.swMM) return;
        foreach(var (row,pitch,ux,uy) in SlotRows(view))
        {
            var h=Math.Abs(uy)>Math.Abs(ux);
            if(!DrawingAnnotationRules.TrueShape(h?uy:ux) || zeros[h?0:1] is not Anchor datum ||
                datum.Axis!=null || row.Any(p=>AxisLocated(view,p,h)) || HasDesignLocation(view,row,h)) continue;
            var zero=Coordinate(datum,h);
            var ordered=row.OrderBy(a=>Math.Abs(Coordinate(a,h)-zero)).ToArray();
            var first=ordered[0];
            var last=ordered.Last();
            if((Coordinate(first,h)-zero)*(Coordinate(last,h)-zero)<=0 ||
                !DrawingAnnotationRules.PitchStationsVerified(ordered.Select(p=>Coordinate(p,h)).ToArray(),
                    ordered.Select(p=>Coordinate(p,!h)).ToArray(),view.Scale*DrawingAnnotationRules.StationTolerance)) continue;
            bool Place(Anchor a,Anchor b,double value,string prefix)=>AddLinear(view,a.Entity,b.Entity,value,h,Offset*2,
                fromDatum:true,midpoint:(Coordinate(a,h)+Coordinate(b,h))/2,
                verify:d=>BindArrayDimension(view,d,a.Entity,b.Entity,value,prefix));
            if(!Place(datum,first,Math.Abs(Coordinate(first,h)-zero)/view.Scale,"")) continue;
            view.Located.Add((h,StationKey(view,first,h)));
            if(!Place(first,last,(row.Length-1)*pitch,DrawingAnnotationRules.PitchPrefix(row.Length,pitch)))
            {
                findings.Add(view.View.GetName2()+" · LA20 腰型孔间距未能关联，逐槽定位。");
                continue;
            }
            foreach(var a in row) view.Located.Add((h,StationKey(view,a,h)));
            RememberStation(view.View,h,zero);
        }
    }

    private bool MatchesMeasuredRow(ViewGeometry view, Anchor[] holes, Match expression, double span)
    {
        foreach (var horizontal in new[] { true,false })
        foreach (var group in holes.GroupBy(r => Math.Round(Coordinate(r,!horizontal)/EntityTolerance)))
        {
            var row = group.OrderBy(r => Coordinate(r,horizontal)).ToArray();
            if (ConfirmRow(view,row,horizontal,out var pitch) &&
                DrawingAnnotationRules.MatchesExistingRow(expression,row.Length,pitch,span)) return true;
        }
        if (SlotRows(view).Any(row => DrawingAnnotationRules.MatchesExistingRow(expression,row.Row.Length,row.Pitch,span))) return true;
        // 切线边被省略时，按同一实体平面的半圆端部逐站核实，含斜排阵列。
        var scale = view.Scale;
        var arcs = view.Arcs.Where(a => a.FaceOn && DrawingAnnotationRules.IsSemicircle(a.Sweep) && IsInternalArc(a))
            .Select(a => (Arc:a, Face: AdjacentFaces(a.Edge).FirstOrDefault(f => f.GetSurface() is ISurface s && s.IsPlane())))
            .Where(a => a.Face != null).ToArray();
        foreach (var (first,face) in arcs)
        {
            var dx = first.End[0]-first.Start[0];
            var dy = first.End[1]-first.Start[1];
            var chord = Math.Sqrt(dx*dx+dy*dy);
            if (chord < DrawingAnnotationRules.StationTolerance) continue;
            var ux = dy/chord;
            var uy = -dx/chord;
            var stations = new List<double>();
            foreach (var (arc,other) in arcs)
            {
                if (!ReferenceEquals(face,other) || Math.Abs(arc.Radius-first.Radius) > DrawingAnnotationRules.StationTolerance ||
                    Math.Abs((arc.End[0]-arc.Start[0])*ux + (arc.End[1]-arc.Start[1])*uy) >
                        scale*DrawingAnnotationRules.StationTolerance) continue;
                if (DrawingAnnotationRules.SlotStation((arc.Center[0]-first.Center[0])/scale,
                    (arc.Center[1]-first.Center[1])/scale,ux,uy,out var offset)) stations.Add(offset);
            }
            stations.Sort();
            if (DrawingAnnotationRules.EqualStations(stations.ToArray(),out var pitch) &&
                DrawingAnnotationRules.MatchesExistingRow(expression,stations.Count,pitch,span)) return true;
        }
        return false;
    }



    private IEnumerable<Anchor[]> CounterborePatterns(ViewGeometry view)
    {
        foreach(var group in VerifiedCounterbores(view).GroupBy(h=>(Face:HoleOpeningFace(h.Mouth),
            Mouth:Millimetres(h.Mouth.Diameter),Bore:Millimetres(h.Bore.Diameter),Depth:Millimetres(h.Depth))))
        {
            // 通盲待核实也能独立核对站位，不能据此合并不同终止条件的加工标注。
            if(group.Key.Face==null || group.Count()<3) continue;
            yield return group.Select(h=>h.Mouth).ToArray();
        }
        foreach(var group in view.ConfirmedShoulders.Where(g=>g.Length>=3)) yield return group;
    }

    private static bool BoltPattern(ViewGeometry view, Anchor[] rims, out double diameter, out double start)
    {
        diameter = start = 0;
        if (rims.Length < 3) return false;
        var axis = FindMainCircle(view);
        if (!axis.HasValue || !CylinderRim(axis.Value)) return false;
        var scale = view.Scale;
        var center = axis.Value;
        if(!(scale>0)) return false;
        // 分组、孔向导或剖视可能只交来部分孔。核查当前面同一节圆上的全部同径孔口。
        var shoulder=view.ConfirmedShoulders.FirstOrDefault(g=>g.Any(p=>SameCenter(p,rims[0])) &&
            rims.All(r=>view.ShoulderRims.Any(s=>(ReferenceEquals(s.Rim.Entity,r.Entity) ||
                ReferenceEquals(s.Pilot.Entity,r.Entity)) && g.Any(p=>ReferenceEquals(p.Entity,s.Pilot.Entity)))));
        if(shoulder!=null)
        {
            var radius0=Math.Sqrt(Math.Pow(rims[0].X-center.X,2)+Math.Pow(rims[0].Y-center.Y,2));
            if(view.Circles.Any(h=>EquivalentValue(h.Diameter,rims[0].Diameter) &&
                Math.Abs(Math.Sqrt(Math.Pow(h.X-center.X,2)+Math.Pow(h.Y-center.Y,2))-radius0)<=
                    DrawingAnnotationRules.StationTolerance*scale && !rims.Any(r=>SameCenter(r,h)))) return false;
            return DrawingAnnotationRules.CompleteShoulderRing(shoulder.Length,true,
                rims.Select(r=>((r.X-center.X)/scale,(r.Y-center.Y)/scale)).ToArray(),out diameter,out start);
        }
        var face=view.OpeningFor(rims[0]).Face;
        if(face==null || rims.Any(r=>!ReferenceEquals(view.OpeningFor(r).Face,face))) return false;
        double Radius(Anchor h)=>Math.Sqrt(Math.Pow(h.X-center.X,2)+Math.Pow(h.Y-center.Y,2))/scale;
        var radius=Radius(rims[0]);
        if(view.Circles.Any(h=>EquivalentValue(h.Diameter,rims[0].Diameter) &&
            Math.Abs(Radius(h)-radius)<=DrawingAnnotationRules.StationTolerance && !rims.Any(r=>SameCenter(r,h)) &&
            ReferenceEquals(view.OpeningFor(h).Face,face))) return false;
        return DrawingAnnotationRules.EqualBoltCircle(rims.Select(r =>
            ((r.X-center.X)/scale, (r.Y-center.Y)/scale)).ToArray(), out diameter, out start);
    }

    private static bool PcdDimension(IDisplayDimension d)
    {
        var prefix=d.GetText(TextPrefix)??"";
        var suffix=d.GetText(TextSuffix)??"";
        return DrawingAnnotationRules.PitchCircleLabel(prefix+suffix) &&
            (!suffix.Contains(DrawingAnnotationRules.PitchCircleSuffix) ||
                suffix.Trim()==DrawingAnnotationRules.PitchCircleSuffix && !prefix.Contains("-"));
    }

    private readonly HashSet<(IView View,object Rim)> ringAttempts=new();
    private void AddPatternNote(ViewGeometry view,Anchor[] group,List<string> findings)
    {
        if(group.All(r=>view.Indexed.Any(h=>SameCenter(h,r))) || group.Length<3 ||
            FindMainCircle(view) is not Anchor center || !BoltPattern(view,group,out var diameter,out var start)) return;
        var seed=group.OrderBy(h=>h.X).ThenBy(h=>h.Y).First();
        if(!ringAttempts.Add((view.View,seed.Entity))) return;
        // 改变中心符号线的连接方式会重建节圆。先完成径向引用，再选取连接圆。
        var phased=NativeRing(view,group,diameter,start,true);
        var located=PlaceRingDiameters(view,center,group,true);
        if(DrawingAnnotationRules.RingLocation(true,located,phased,true)) view.Indexed.AddRange(group);
        else findings.Add(view.View.GetName2()+" · D119 未核实"+(!located?"节圆":"首孔角度")+"，保留孔位定位，请复核。");
    }

    private void CollectPlainRows(ViewGeometry geometry,HoleProfile[][] profiles)
    {
        foreach(var group in profiles.Where(g=>g[0].Reverse==null && g[0].Termination.Length>0 &&
            g[0].Extent!=DrawingAnnotationRules.WallExtent.Unverified))
            CollectMarkGroup(geometry,group.Select(h=>h.Rim).ToArray(),group[0].Face,group[0].Termination);
    }

    private bool LocateAndAnnotateHoles(ViewGeometry geometry,Anchor[] interior,Anchor? axis,List<string> findings)
    {
        var profiles=HoleGroups(geometry,interior).ToArray();
        foreach(var group in profiles) ReuseThroughIndex(geometry,group,findings);
        CollectPlainRows(geometry,profiles);
        // 先定位已核实的节圆。孔径/通盲、沉孔剖视仍对原始孔集独立处理。
        if (axis.HasValue && interior.Length>=3)
        {
            foreach (var row in CounterborePatterns(geometry))
                AddPatternNote(geometry,row,findings);
            foreach (var group in profiles)
                if(group.Length>=3) AddPatternNote(geometry,group.Select(p=>p.Rim).ToArray(),findings);
        }
        TryFaceTable(geometry,interior,axis,findings);
        var unindexed=interior.Where(h=>!geometry.Indexed.Any(r=>SameCenter(h,r)) &&
            !SkipAutomaticHoleLocation(geometry,h)).ToArray();
        var hasDatum = unindexed.Length==0 || UseOrdinateLocation(geometry, unindexed, findings);
        AnnotateProfiles(geometry,profiles,findings);
        return hasDatum;
    }

    private void ReuseThroughIndex(ViewGeometry g,HoleProfile[] group,List<string> findings)
    {
        if(group.Length<3 || measuredRings.Count==0 || g.View.ReferencedDocument is not IModelDoc2 model ||
            !CoveredThrough(model,g.View.ReferencedConfiguration,group)) return;
        var rims=group.Select(p=>p.Rim).ToArray();
        var axes=rims.Select(r=>r.Axis).ToArray();
        if(!measuredRings.Any(r=>ReferenceEquals(model,r.Model) && r.Configuration==g.View.ReferencedConfiguration &&
            DrawingAnnotationRules.SameRingExits(r.Exits,axes))) return;
        g.Indexed.AddRange(rims);
        var body=g.Bounds.Inset(g.Border);
        foreach(var span in ReadLinearSpans(g.View,g.OriginalDimensions))
        {
            var h=span.Horizontal;
            if(ChainControl(span) || ModelControl(g.View,span.Dimension) || !rims.Any(r=>HasHoleReference(span.Dimension,r,g))) continue;
            if(!DatumHoleSpan(g,rims,span,h,h?body.Left:body.Bottom) && !DatumHoleSpan(g,rims,span,h,h?body.Right:body.Top) &&
                !(g.AxisStation[h?0:1] is double center && DatumHoleSpan(g,rims,span,h,center))) continue;
            if(audit==null) HideDimension(span.Dimension);
            else findings.Add(g.View.GetName2()+" · D119 主投影已完整定位同一节圆孔组，请核对背面重复定位。");
        }
    }

    private void AnnotateProfiles(ViewGeometry view, HoleProfile[][] profiles, List<string> findings)
    {
        var row = 0;
        foreach (var original in profiles.OrderByDescending(p=>p[0].Rim.Diameter))
        {
            var group=original.Where(p=>!FaceTableCovers(view,p.Rim)).ToArray();
            if(group.Length==0) continue;
            var rims = group.Select(p => p.Rim).ToArray();
            var first = group[0];
            var blind=first.End is End.Flat or End.DrillPoint;
            var source=SharedThroughCandidate(group)?view.View.ReferencedDocument as IModelDoc2:null;
            var config=source==null?null:view.View.ReferencedConfiguration;
            if(source!=null && CoveredThrough(source,config,group)) continue;
            var priorProof=nativeProof.Count;
            if (HasWrittenHoleQuantity(view,rims) && !blind || rims.All(r=>pairedRecesses.Any(h=>
                SameAxis(h.Mouth.Axis,r.Axis) && ReferenceEquals(h.Bore.Entity,r.Entity)))) continue;
            if(blind && HasWrittenHoleQuantity(view,rims))
            {
                var complete=(view.View.GetNotes() as object[] ?? Array.Empty<object>()).OfType<INote>().Any(n=>
                    n.GetAnnotation() is IAnnotation a && !a.IsDangling() &&
                    a.Visible!=(int)swAnnotationVisibilityState_e.swAnnotationHidden &&
                    a.GetAttachedEntities3() is object[] refs && rims.Any(r=>refs.Contains(r.Entity)) &&
                    DrawingAnnotationRules.PlainHoleEvidence(n.GetText(),rims.Length,first.Rim.Diameter,first.End,first.Depth,first.Extent));
                if(!complete) findings.Add(view.View.GetName2()+" · H52 已有孔组说明，请核对有效孔深 "+Millimetres(first.Depth)+"。");
                continue;
            }
            if (first.Reverse.HasValue)
            {
                // P01 先收齐实际反面孔口，再由 AddCounterbores 统一按加工面和台肩分组。
                // 这里按正面轮廓分出的子组可能重叠，不能抢先落尺寸。
                foreach(var profile in group)
                    if(profile.Reverse is Counterbore hole &&
                        !view.ReverseCuts.Any(other=>SameCounterbore(other,hole)))
                        view.ReverseCuts.Add(hole);
            }
            else if (first.Termination.Length==0 || DrawingAnnotationRules.IsSingleWallText(first.Scope) &&
                first.Extent!=DrawingAnnotationRules.WallExtent.Single)
            {
                // 未核实穿壁范围时，均布孔仍保留可实测的直径与数量，不推定贯穿或盲孔深度。
                if (group.Length>=3 && BoltPattern(view,rims,out _,out _) && !Auxiliary(view.View) &&
                    !AddHoleQuantity(view,rims,"",row++,findings))
                    findings.Add(view.View.GetName2()+" · 均布孔孔径及数量需复核。");
                findings.Add(view.View.GetName2() + " · HS14 未核实孔轴所穿侧壁，已保留原说明，请核对终止面。");
            }
            else if (!AddHoleQuantity(view,rims,first.Termination+(first.Diagonal ? "（对角）" : ""),row++,findings,first.Scope))
            {
                if(rims.Length>1 && !first.Diagonal && !Auxiliary(view.View))
                {
                    var filled=true;
                    foreach(var rim in rims)
                    {
                        stop.ThrowIfCancellationRequested();
                        if(!AddHoleQuantity(view,new[]{rim},first.Termination,row++,findings,first.Scope)) filled=false;
                    }
                    if(filled) { AddPatternNote(view,rims,findings); continue; }
                }
                var name=view.View.GetName2();
                var message=name+" · CL04 ⌀"+Millimetres(first.Rim.Diameter)+" "+first.Termination+" 的数量或终止标注需核实。";
                PluginDiagnosticLog.Record("H30 分组",name+" · "+rims.Length+" · "+first.End+" · "+first.Extent+" · "+first.Scope);
                if(Auxiliary(view.View) && SharedThroughCandidate(group) &&
                    view.View.ReferencedDocument is IModelDoc2 model && rims.Length>=3 && rims.All(r=>r.Axis!=null))
                {
                    PendingRings.Add((name,model.GetPathName(),view.View.ReferencedConfiguration,
                        rims.Select(r=>(double[])r.Axis.Clone()).ToArray(),message));
                    PluginDiagnosticLog.Record("H30 待核实",message);
                }
                else findings.Add(message);
            }
            AddPatternNote(view,rims,findings);
            if(source!=null && !Auxiliary(view.View) && nativeProof.Skip(priorProof).Any(p=>p.Spec.Count==group.Length &&
                p.Spec.Thread.Length==0 && p.Spec.Mouth==0 && DrawingAnnotationRules.InlineThrough(p.Spec.End) &&
                rims.Any(r=>DrawingAnnotationRules.SameOpening(p.Axis,r.Axis))))
            {
                RememberThrough(source,config,group);
                if(rims.Length>=3 && rims.All(r=>view.Indexed.Any(i=>SameCenter(i,r))) &&
                    nativeProof.Skip(priorProof).Any(p=>p.Spec.Uniform && p.Spec.Count==rims.Length))
                    measuredRings.Add((source,config,group.Select(p=>p.OppositeRim??p.ExitCircle).ToArray()));
            }
        }
    }
}
