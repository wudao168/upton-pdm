using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using SolidWorks.Interop.sldworks;
using Rules = Upton.Pdm.SolidWorks.Drawing.DrawingAnnotationRules;

namespace Upton.Pdm.SolidWorks.Drawing;

internal sealed partial class DrawingDimensioner
{
    // HS14 法向相反只能证明已经穿出这一段圆柱壁。沿孔轴再核实是否到达零件另一侧。
    // 同一视图的一组孔共用端面极值。仅当出口位于内部时才检查相对侧的实体面。
    private sealed class WallProbe
    {
        private readonly double[] normal;
        private readonly IBody2 body;
        private readonly double front;
        private readonly double back;
        private readonly bool verified;
        private (IFace2 Face,double Gap,bool Outer)[] planes;

        internal WallProbe(IFace2 face)
        {
            normal = face.Normal as double[];
            body = face.GetBody() as IBody2;
            if (normal == null || normal.Length < 3 || body == null ||
                !body.GetExtremePoint(normal[0],normal[1],normal[2],out var x,out var y,out var z) ||
                !body.GetExtremePoint(-normal[0],-normal[1],-normal[2],out var u,out var v,out var w)) return;
            front = x*normal[0]+y*normal[1]+z*normal[2];
            back = u*normal[0]+v*normal[1]+w*normal[2];
            verified = front > back;
        }

        private double Along(double[] p) => normal[0]*p[0]+normal[1]*p[1]+normal[2]*p[2];

        private object[] allFaces;
        private object[] Faces() => allFaces ??= body.GetFaces() as object[];

        private IEnumerable<(IFace2 Face,double Gap,bool Outer)> OppositePlanes()
        {
            foreach (var face in (Faces() ?? Array.Empty<object>()).OfType<IFace2>())
            {
                if (face.Normal is not double[] n || n.Length < 3 || !Rules.TrueShape(Along(n)) ||
                    face.GetSurface() is not ISurface surface || !surface.IsPlane() ||
                    surface.PlaneParams is not double[] p || p.Length < 6) continue;
                var gap = normal[0]*p[3]+normal[1]*p[4]+normal[2]*p[5]-back;
                var outer = Along(n)<0;
                if (outer ? Math.Abs(gap)<=Rules.StationTolerance : gap>Rules.StationTolerance)
                    yield return (face,gap,outer);
            }
        }

        private (IFace2 Face,double[] Box)[] bounds;

        // 只在与模型轴一致的孔口上补证。包围盒仅作粗筛，靠近孔轴的面再取实际最近点。
        private bool ClearInterval(double[] p,int axis,double low,double high)
        {
            if (high-low<=Rules.StationTolerance) return high>=low-Rules.StationTolerance;
            if (bounds==null || bounds.Length==0) return false;
            var steps=(int)Math.Ceiling((high-low)/p[6]);
            if (steps<1 || steps>64) return false;
            var half=(high-low)/(2*steps);
            foreach(var (face,box) in bounds)
            {
                if (box==null || box.Length<6) return false;
                var a=normal[axis]*box[axis];
                var b=normal[axis]*box[axis+3];
                if (Math.Max(a,b)<=low+Rules.StationTolerance || Math.Min(a,b)>=high-Rules.StationTolerance) continue;
                if (Enumerable.Range(0,3).Any(j=>j!=axis && (box[j]>p[j]+p[6]+Rules.StationTolerance ||
                    box[j+3]<p[j]-p[6]-Rules.StationTolerance))) continue;
                for(var i=0;i<steps;i++)
                {
                    var q=new[]{p[0],p[1],p[2]};
                    q[axis]=normal[axis]*(low+(2*i+1)*half);
                    if (face.GetClosestPointOn(q[0],q[1],q[2]) is not double[] hit || hit.Length<3 ||
                        !Rules.ClearStation(Enumerable.Range(0,3).Sum(j=>(q[j]-hit[j])*(q[j]-hit[j])),p[6],half)) return false;
                }
            }
            return true;
        }

        internal bool ClearBore(HoleProfile profile)
        {
            if (!verified || profile.Rim.Axis is not double[] p || p.Length<7 || p[6]<=Rules.StationTolerance ||
                profile.ExitCircle==null) return false;
            var axis=Array.FindIndex(normal,v=>Math.Abs(Math.Abs(v)-1)<1e-12);
            if (axis<0 || axis>=3 || !Rules.SameBoreStation(p,profile.ExitCircle,axis)) return false;
            var start=Along(p);
            var end=Along(profile.ExitCircle);
            if (Math.Abs(start-end-profile.Depth)>Rules.StationTolerance) return false;
            if (bounds==null)
            {
                if (Faces() is not object[] faces || faces.Any(f=>f is not IFace2)) return false;
                bounds=faces.Cast<IFace2>().Select(f=>(f,f.GetBox() as double[])).ToArray();
            }
            if (!ClearInterval(p,axis,start,front)) return false;
            if (ClearInterval(p,axis,back,end)) return true;
            // 叉形件另一耳须有同轴等径的整段内圆柱，一端到达远端外面，另一端面向间隙。
            planes ??= OppositePlanes().ToArray();
            foreach(var plane in planes.Where(s=>s.Outer))
            foreach(var ring in CircleEdges(plane.Face))
            {
                if (!Rules.SameBoreStation(p,ring.Circle,axis) || Math.Abs(Along(ring.Circle)-back)>Rules.StationTolerance) continue;
                var wall=AdjacentFaces(ring.Edge).FirstOrDefault(f=>IsInternalCylinder(f,ring.Circle,profile.Rim.Diameter));
                if (wall==null || ReferenceEquals(wall,profile.Wall)) continue;
                var pair=CircleEdges(wall).ToArray();
                if (pair.Length!=2 || !pair.Any(r=>ReferenceEquals(r.Edge,ring.Edge))) continue;
                var far=pair.First(r=>!ReferenceEquals(r.Edge,ring.Edge));
                var inner=Along(far.Circle);
                if (!Rules.SameBoreStation(p,far.Circle,axis) || inner<=back+Rules.StationTolerance ||
                    inner>=end-Rules.StationTolerance || !AdjacentFaces(far.Edge).Any(f=>IsPerpendicularPlane(f,far.Circle) &&
                    f.Normal is double[] n && Along(n)>.999) || !ClearInterval(p,axis,inner,end)) continue;
                profile.OppositeRim=ring.Circle;
                return true;
            }
            return false;
        }

        internal Rules.WallExtent Inspect(HoleProfile profile)
        {
            var p = profile.Rim.Axis;
            if (!verified || p == null || p.Length < 7) return Rules.WallExtent.Unverified;
            var start = Along(p);
            var exitGap = start - profile.Depth - back;
            if (exitGap <= Rules.StationTolerance || Math.Abs(front-start) > Rules.StationTolerance)
                return Rules.WallTermination(front-start,exitGap,false);

            // 仅当孔轴穿过远端完整平面且中间还存在迎向孔口的内壁时，确认穿一侧。
            // 台阶、反面开口、偏置相邻壁及不明结构保留原说明，提示复核。
            planes ??= OppositePlanes().ToArray();
            var inner = false;
            var outer = false;
            foreach (var (plane,planeGap,isOuter) in planes)
            {
                if (planeGap>=exitGap-Rules.StationTolerance || (isOuter ? outer : inner) ||
                    ReferenceEquals(plane,profile.Face) || ReferenceEquals(plane,profile.Exit)) continue;
                if (plane.GetClosestPointOn(p[0],p[1],p[2]) is not double[] hit || hit.Length < 3) continue;
                var gap = Along(hit)-back;
                if (gap < -Rules.StationTolerance || gap >= exitGap-Rules.StationTolerance) continue;
                var offset = start-Along(hit);
                if (Math.Abs(hit[0]-p[0]+normal[0]*offset)>Rules.StationTolerance ||
                    Math.Abs(hit[1]-p[1]+normal[1]*offset)>Rules.StationTolerance ||
                    Math.Abs(hit[2]-p[2]+normal[2]*offset)>Rules.StationTolerance) continue;
                if (isOuter) outer=true;
                else inner=true;
                if (inner && outer) break;
            }
            return Rules.WallTermination(front-start,exitGap,inner && outer);
        }
    }

    private static void InspectWall(ViewGeometry view, HoleProfile profile, Dictionary<IFace2,WallProbe> probes)
    {
        if (profile.End != Rules.HoleEnd.Through || profile.Reverse.HasValue) return;
        try
        {
            if (!probes.TryGetValue(profile.Face,out var probe))
                probes.Add(profile.Face,probe=new WallProbe(profile.Face));
            profile.Extent = probe.Inspect(profile);
            if (profile.Extent==Rules.WallExtent.Unverified && probe.ClearBore(profile))
                profile.Extent=Rules.WallExtent.Through;

        }
        catch (COMException error)
        {
            profile.Extent = Rules.WallExtent.Unverified;
            RecordNativeAnnotation("孔轴侧壁核对",view.View,error);
        }
    }

    // HS20 只对两组各自独立、规格已有证据的实际孔对添加说明，不把四个同规格孔拆开。
    private static void MarkDiagonalPairs(HoleProfile[][] groups,double scale)
    {
        if (!(scale>0)) return;
        var pairs = groups.Where(g => g.Length==2 && !g[0].Reverse.HasValue &&
            g[0].Termination.Length>0).ToArray();
        (double X,double Y) Center(HoleProfile p) => (p.Rim.X/scale,p.Rim.Y/scale);
        for (var i=0; i<pairs.Length; i++)
        for (var j=i+1; j<pairs.Length; j++)
        {
            var a = pairs[i];
            var b = pairs[j];
            // 仅名称不同、或出口面被分割不足以推断不同加工要求。
            if (a[0].End==b[0].End && a[0].Extent==b[0].Extent &&
                Math.Abs(a[0].Rim.Diameter-b[0].Rim.Diameter)<=Rules.StationTolerance &&
                Math.Abs(a[0].Depth-b[0].Depth)<=Rules.StationTolerance) continue;
            if (!ReferenceEquals(a[0].Face,b[0].Face) || !Rules.OppositeHolePairs(
                Center(a[0]),Center(a[1]),Center(b[0]),Center(b[1]))) continue;
            a[0].Diagonal = b[0].Diagonal = true;
        }
    }

    private static void CheckHoleScope(string text,IAnnotation annotation,string label,List<string> findings)
    {
        if (!Rules.HasSpecialHoleScope(text)) return;
        var unverified = annotation.IsDangling() || annotation.GetAttachedEntityCount3()==0;
        if (unverified && Rules.PinLocation(text))
            findings.Add(label+" · HS13 销孔限定未关联到定位实体，请核对适用孔组、加工面及公差。");
        if (unverified && Rules.IsSingleWallText(text))
            findings.Add(label+" · HS14 单侧穿透说明缺少关联，请核对开口面、终止面及侧壁。");
        if (unverified && (text.Contains("螺母") || text.Contains("螺帽")))
            findings.Add(label+" · HS15 请分开核对板上孔型和配套螺母规格。");
        if (Rules.InsertInstallation(text) && (unverified || text.Contains("套钢丝")))
            findings.Add(label+" · HS16 请确认螺套安装说明、成品螺纹和底孔，螺套有效长度不能代替孔深。");
        if (text.Contains("对角") && (unverified || !Rules.StatesDiagonalPair(text)))
            findings.Add(label+" · HS20 请核对对角孔的两处孔位、加工面与规格。");
    }
}
