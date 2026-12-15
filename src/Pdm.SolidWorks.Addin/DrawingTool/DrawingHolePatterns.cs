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
        var result = new HoleProfile { Rim = rim, Face = face, Wall = wall, Depth = depth, End = end,
            Exit = bottom, ExitCircle = far.Circle, Scope = DrawingAnnotationRules.HasSpecialHoleScope(sourceName) ? sourceName : "" };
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
        if (!result.Reverse.HasValue && (end == End.Unknown || !IsPlainHoleSource(source))) return null;
        return view.Profiles[rim.Entity] = result;
    }

    private static bool SameSpec(HoleProfile a, HoleProfile b) =>
        a != null && b != null && ReferenceEquals(a.Face,b.Face) && a.End == b.End && a.Scope == b.Scope &&
        (a.End != End.Through || a.Reverse.HasValue || ReferenceEquals(a.Exit,b.Exit) && a.Extent == b.Extent) &&
        Math.Abs(a.Rim.Diameter-b.Rim.Diameter) <= DrawingAnnotationRules.StationTolerance &&
        Math.Abs(a.Depth-b.Depth) <= DrawingAnnotationRules.StationTolerance &&
        a.Reverse.HasValue == b.Reverse.HasValue && (!a.Reverse.HasValue ||
            Math.Abs(a.Reverse.Value.Depth-b.Reverse.Value.Depth) <= DrawingAnnotationRules.StationTolerance &&
            Math.Abs(a.Reverse.Value.Mouth.Diameter-b.Reverse.Value.Mouth.Diameter) <= DrawingAnnotationRules.StationTolerance &&
            ReferenceEquals(HoleOpeningFace(a.Reverse.Value.Mouth),HoleOpeningFace(b.Reverse.Value.Mouth)));

    private IEnumerable<HoleProfile[]> HoleGroups(ViewGeometry view, Anchor[] holes)
    {
        var groups = new List<List<HoleProfile>>();
        var probes = new Dictionary<IFace2,WallProbe>();
        foreach (var rim in holes)
        {
            if (CounterboreCircle(view,rim)) continue;
            var profile = Profile(view,rim);
            if (profile == null) continue;
            if (profile.Extent==DrawingAnnotationRules.WallExtent.Unverified) InspectWall(view,profile,probes);
            var group = groups.FirstOrDefault(g => SameSpec(g[0],profile));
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

    private static IEnumerable<(Anchor[] Row, double Pitch, double Ux, double Uy)> SlotRows(ViewGeometry view)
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
            var face = AdjacentFaces(edge).FirstOrDefault(f => f.GetSurface() is ISurface s && s.IsPlane());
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
            if (DrawingAnnotationRules.EqualStations(row.Select(x => x.Position).ToArray(),out var pitch))
                yield return (row.Select(x => x.A).ToArray(),pitch,ux,uy);
        }
    }

    private static void SetPitch(IDisplayDimension dimension, int count, double pitch)
    {
        dimension.SetText(TextPrefix, DrawingAnnotationRules.PitchPrefix(count,pitch));
        dimension.SetText(TextSuffix, " 均布");
    }

    // 设计定位已占用该方向或原生首末尺寸创建失败时，保留已有定位，附加关联的参考跨度。
    private void CompletePitch(ViewGeometry view,List<string> findings)
    {
        if (view.Circles.Count < DrawingAnnotationRules.MinimumChainHoleCount ||
            document.GetUserPreferenceIntegerValue((int)swUserPreferenceIntegerValue_e.swUnitsLinear) != (int)swLengthUnit_e.swMM)
            return;
        var dimensions = Dimensions(view.View).Where(d => d.GetAnnotation() is IAnnotation a &&
            a.Visible != (int)swAnnotationVisibilityState_e.swAnnotationHidden).ToArray();
        if (dimensions.Any(IsOrdinate)) return;
        var holes = InteriorCircles(view,FindMainCircle(view));
        var seen = new HashSet<string>();
        foreach (var horizontal in new[] { true,false })
        foreach (var group in holes.GroupBy(h => Math.Round(Coordinate(h,!horizontal)/EntityTolerance)))
        {
            var row = group.OrderBy(h => Coordinate(h,horizontal)).ToArray();
            if (!ConfirmRow(view,row,horizontal,out var pitch)) continue;
            var span = (row.Length-1)*pitch;
            var prefix = DrawingAnnotationRules.PitchPrefix(row.Length,pitch);
            if (!seen.Add(horizontal + prefix) || dimensions.Any(d => EquivalentValue(ReadValue(d),span) &&
                (DrawingAnnotationRules.PitchExpression.IsMatch(DisplayText(d)) ||
                    HasHoleReference(d,row[0],view) && HasHoleReference(d,row[row.Length-1],view)))) continue;
            if (Auxiliary(view.View) && LocationOrigin(view,horizontal,CornerDatum(view)) == null)
            {
                // 未找到公共零点时只补已知孔心间距，保留孔列相对基准的复核提示。
                var mid = (Coordinate(row[0],horizontal)+Coordinate(row[row.Length-1],horizontal))/2;
                var px = horizontal ? mid : view.Bounds.Left-Offset;
                var py = horizontal ? view.Bounds.Top+Offset : mid;
                var axis = horizontal ? swDimensionType_e.swHorLinearDimension : swDimensionType_e.swVertLinearDimension;
                if (CanPlace(px,py) && TryCreate(view,row[0].Entity,row[row.Length-1].Entity,span,axis,() =>
                    (horizontal ? document.AddHorizontalDimension2(px,py,0) : document.AddVerticalDimension2(px,py,0))
                        as IDisplayDimension, d => SetPitch(d,row.Length,pitch),UseArcCenters))
                {
                    findings.Add(view.View.GetName2()+" · CL13 已标孔距，请核对孔列与公共基准的位置。");
                    continue;
                }
            }
            var reference = row[0];
            var x = horizontal ? reference.X : view.Bounds.Left - Offset*2;
            var y = horizontal ? view.Bounds.Bottom - Offset*2 : reference.Y;
            var text = DrawingAnnotationRules.ReferencePitch(row.Length,pitch);
            if (!CanPlace(x,y) || !InsertVerifiedHoleNote(view,reference,text,x,y))
                findings.Add(view.View.GetName2() + " · CL13 未能关联等距孔列的参考跨度。");
            if (!dimensions.Any(d => (IsOrdinate(d) || FitsDimensionType(d,horizontal ?
                swDimensionType_e.swHorLinearDimension : swDimensionType_e.swVertLinearDimension)) &&
                row.Any(h => HasHoleReference(d,h,view))))
                findings.Add(view.View.GetName2() + " · CL13 等距孔列相对公共基准的定位需核对。");
        }
    }

    private void AddSlotPitch(ViewGeometry view, List<string> findings)
    {
        if (view.View.IsFlatPatternView()) return;
        var label=view.View.GetName2();
        SlotMeasures(view,label,findings,inspect:false);
        CheckFeatureGroups(view,label,findings,null);
        if (view.Arcs.Count < 2*DrawingAnnotationRules.MinimumChainHoleCount ||
            document.GetUserPreferenceIntegerValue((int)swUserPreferenceIntegerValue_e.swUnitsLinear) != (int)swLengthUnit_e.swMM ||
            view.OriginalDimensions.Any(IsOrdinate)) return;
        foreach (var (row,pitch,ux,uy) in SlotRows(view))
        {
            var first = row[0];
            var last = row[row.Length-1];
            var span = (row.Length-1)*pitch;
            var related = view.OriginalDimensions.Where(d => d.GetAnnotation() is IAnnotation a &&
                a.GetAttachedEntities3() is object[] attached && row.Any(r => attached.Contains(r.Entity))).ToArray();
            if (view.OriginalDimensions.Any(d => EquivalentValue(ReadValue(d),span) &&
                (related.Contains(d) || DrawingAnnotationRules.PitchExpression.IsMatch(DisplayText(d))))) continue;
            if (!related.Any(d => FitsDimensionType(d,swDimensionType_e.swHorLinearDimension) ||
                FitsDimensionType(d,swDimensionType_e.swVertLinearDimension)))
            {
                findings.Add(view.View.GetName2() + " · CL13 等距腰形孔需先核实整组的定位基准。");
                continue;
            }
            var x = (first.X+last.X)/2 - ux*Offset*2;
            var y = (first.Y+last.Y)/2 - uy*Offset*2;
            if (!CanPlace(x,y) || !TryCreate(view,first.Entity,last.Entity,span,swDimensionType_e.swLinearDimension,
                () => document.AddDimension2(x,y,0) as IDisplayDimension, d => SetPitch(d,row.Length,pitch),UseArcCenters))
                findings.Add(view.View.GetName2() + " · CL13 腰形孔阵列的首末跨度需复核。");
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

    private static string PatternText(ViewGeometry view, Anchor[] rims)
    {
        if (!BoltPattern(view,rims,out var diameter,out var start)) return "";
        var pcd = view.OriginalDimensions.Any(d => PcdDimension(d) && EquivalentValue(ReadValue(d),diameter))
            ? "" : "，⌀" + DrawingAnnotationRules.PatternNumber(diameter*1000) + " PCD";
        return "均布" + pcd + "，分度 " + DrawingAnnotationRules.PatternNumber(360d/rims.Length) +
            "°，首孔自右向逆时针 " + DrawingAnnotationRules.PatternNumber(start) + "°";
    }

    private void AddPatternNote(ViewGeometry view, Anchor[] group, List<string> findings)
    {
        if (group.All(r => view.Indexed.Any(h => SameCenter(h,r)))) return;
        if (group.Length>=3 && group.Length%2==0 && FindMainCircle(view) is Anchor center &&
            BoltPattern(view,group,out var diameter,out var start) &&
            !view.OriginalDimensions.Any(d=>PcdDimension(d) && EquivalentValue(ReadValue(d),diameter)) &&
            PlaceRingDiameters(view,center,group,true))
        {
            var mark=group.OrderByDescending(h=>h.Y).First();
            var pos=view.Bounds.Top+Offset*(2+view.PatternRows++);
            var direction="分度 "+DrawingAnnotationRules.PatternNumber(360d/group.Length)+"°，首孔自右向逆时针 "+
                DrawingAnnotationRules.PatternNumber(start)+"°";
            if(CanPlace(view.Bounds.Left,pos) && InsertVerifiedHoleNote(view,mark,direction,view.Bounds.Left,pos))
                view.Indexed.AddRange(group);
            else findings.Add(view.View.GetName2()+" · 首孔方向未关联，请核对圆周定位。");
            return;
        }
        var text = PatternText(view,group);
        if (text.Length == 0) return;
        var anchor = group.OrderByDescending(r => r.Y).First();
        var x = view.Bounds.Left;
        var y = view.Bounds.Top + Offset*(2 + view.PatternRows++);
        // 孔规格中的“圆周均布”不替代节圆直径及角向定位，奇数孔不得以弦长冒充直径。
        var location=group.Length+" 孔"+text;
        if (text.StartsWith("均布，⌀",StringComparison.Ordinal))
            location=text.Substring("均布，".Length);
        if (!CanPlace(x,y) || !InsertVerifiedHoleNote(view,anchor,location,x,y))
            findings.Add(view.View.GetName2() + " · CL01/CL02 节圆、分度和首孔定位需核对。");
        else view.Indexed.AddRange(group);
    }

    private bool LocateAndAnnotateHoles(ViewGeometry geometry,Anchor[] interior,Anchor? axis,List<string> findings)
    {
        var profiles=HoleGroups(geometry,interior).ToArray();
        // 先定位已核实的节圆。孔径/通盲、沉孔剖视仍对原始孔集独立处理。
        if (axis.HasValue && interior.Length>=3 && !Auxiliary(geometry.View))
        {
            foreach (var row in CounterborePatterns(geometry))
                AddPatternNote(geometry,row,findings);
            foreach (var group in profiles)
                if(group.Length>=3) AddPatternNote(geometry,group.Select(p=>p.Rim).ToArray(),findings);
        }
        var unindexed=interior.Where(h=>!geometry.Indexed.Any(r=>SameCenter(h,r))).ToArray();
        var hasDatum = UseOrdinateLocation(geometry, unindexed, findings);
        AnnotateProfiles(geometry,profiles,findings);
        return hasDatum;
    }

    private void AnnotateProfiles(ViewGeometry view, HoleProfile[][] profiles, List<string> findings)
    {
        var row = 0;
        foreach (var group in profiles)
        {
            var rims = group.Select(p => p.Rim).ToArray();
            var first = group[0];
            if (HasWrittenHoleQuantity(view,rims) || rims.All(r=>compactRecesses.Any(h=>
                SameAxis(h.Mouth.Axis,r.Axis) && ReferenceEquals(h.Bore.Entity,r.Entity)))) continue;
            if (first.Reverse.HasValue)
            {
                var hole = first.Reverse.Value;
                var text=RecessText(hole,group.Length,true,BoltPattern(view,rims,out _,out _));
                var anchor = rims.OrderByDescending(h => h.X).First();
                var x = view.Bounds.Right + Offset;
                var y = anchor.Y + Offset*(1+row++);
                if (!view.OriginalDimensions.Any(d => d.IsHoleCallout() && RefersToHole(d,rims)) &&
                    !TryRecessDiameter(view,anchor,text,x,y,reverse:true))
                    findings.Add(view.View.GetName2() + " · CL03 反面沉孔的孔口和深度需核实。");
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
            else if (!AddHoleQuantity(view,rims,first.Termination+(first.Diagonal ? "（对角）" : ""),row++,findings))
                findings.Add(view.View.GetName2() + " · CL04 ⌀" + Millimetres(first.Rim.Diameter) + " " +
                    first.Termination + " 的数量或终止标注需核实。");
            AddPatternNote(view,rims,findings);
        }
    }
}
