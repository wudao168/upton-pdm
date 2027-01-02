using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using SolidWorks.Interop.sldworks;
using Rules = Upton.Pdm.SolidWorks.Drawing.DrawingAnnotationRules;

namespace Upton.Pdm.SolidWorks.Drawing;

internal sealed partial class DrawingDimensioner
{
    // 内环也可能是凸台的根部。只有入口连接到内圆柱或内锥面时才用于反向优选。
    private static bool ReadEndOpenings(IFace2 plane,int direction,Rules.MainOrientation plan)
    {
        if(plane.GetLoops() is not object[] loops) return false;
        var axis=Math.Abs(direction)-1;
        var any=false;
        foreach(var loop in loops.OfType<ILoop2>())
        {
            if(loop.IsOuter() || loop.GetEdges() is not object[] edges) continue;
            foreach(var edge in edges.OfType<IEdge>())
            {
                if(edge.GetCurve() is not ICurve c || !c.IsCircle() || c.CircleParams is not double[] p ||
                    p.Length<7 || !Rules.TrueShape(p[axis+3])) continue;
                var wall=AdjacentFaces(edge).FirstOrDefault(f=>!ReferenceEquals(f,plane) &&
                    f.FaceInSurfaceSense() && f.GetSurface() is ISurface s && (s.IsCylinder() || s.IsCone()));
                if(wall==null) continue;
                any=true;
                // 只承认同一内圆柱连续到环形台肩及更小内孔的开口，排除外圆、锥口和盲底。
                var recess=IsInternalCylinder(wall,p,2*p[6]) && CircleEdges(wall).Any(r=>
                    SameAxis(p,r.Circle) && EquivalentValue(p[6],r.Circle[6]) &&
                    (p[axis]-r.Circle[axis])*Math.Sign(direction)>Rules.StationTolerance &&
                    AdjacentFaces(r.Edge).Any(shoulder=>IsPerpendicularPlane(shoulder,p) &&
                        CircleEdges(shoulder).Any(b=>SameAxis(p,b.Circle) && p[6]-b.Circle[6]>Rules.StationTolerance &&
                            AdjacentFaces(b.Edge).Any(f=>IsInternalCylinder(f,b.Circle,2*b.Circle[6])))));
                plan.AddEndCircle(direction,p,recess);
                break;
            }
        }
        return any;
    }

    // 正反两面共用一次实体扫描，不为比较方向而插入临时视图。坐标相对包络中心，单位米。
    internal static void ReadOrientationEvidence(Rules.MainOrientation plan,IEnumerable<IFace2> faces,
        double[] low,double[] high,CancellationToken stop)
    {
        var byAxis=plan.CandidateAxes.ToDictionary(axis=>axis-1,
            _=>new List<(IFace2 Face,int Sign,double Z,double[] Bounds)>());
        var center=low.Zip(high,(a,b)=>(a+b)/2).ToArray();
        var span=low.Zip(high,(a,b)=>b-a).ToArray();
        var k=plan.Axis-1;
        int x=(k+1)%3,y=(k+2)%3;
        var shafts=new List<(int Axis,double Offset)>();
        var lands=new List<(int Axis,double Diameter,double Length,double Offset)>();
        var tapers=new HashSet<int>();
        // 菱形销削边后横向包络不等，还须核实同轴外圆和导入锥。
        // 排除销类身份不等于排除轴线证据。长轴也要在本次面扫描中核实实际轴段。
        var possibleShaft=plan.NamedShaft || !plan.ExcludePin && (plan.Pin || Math.Min(span[x],span[y])<=1.20*span[k]);
        foreach(var face in faces)
        {
            stop.ThrowIfCancellationRequested();
            if(face.Normal is not double[] n || n.Length<3) continue;
            int i=Array.FindIndex(n,0,3,Rules.TrueShape);
            if(i<0)
            {
                if(plan.SingleBody && CurvedStep(face).Direction is int curved && curved!=0 && byAxis.ContainsKey(Math.Abs(curved)-1))
                    plan.RecordProfileFace(curved);
                var simple=plan.SingleBody && plan.FaceCount is 3 or 4;
                if(!simple && !possibleShaft) continue;
                var inner=face.FaceInSurfaceSense();
                if(!simple && inner) continue;
                if(face.GetSurface() is not ISurface surface) continue;
                if(simple && surface.IsCylinder() && surface.CylinderParams is double[] cylinder && cylinder.Length>=7 &&
                    Array.FindIndex(cylinder,3,3,Rules.TrueShape) is int index && index>=3 &&
                    Enumerable.Range(0,3).All(t=>t==index-3 || Math.Abs(cylinder[t]-center[t])<=Rules.StationTolerance))
                    plan.RecordReferenceWall(index-2,inner);
                if(possibleShaft && !inner)
                {
                    // X22 同轴球面须到达真实端部，倒圆角和内部球窝均不作为销头。
                    if(plan.Pin && surface.IsSphere() && surface.SphereParams is double[] sphere &&
                       sphere.Length>=4 && sphere[3]>Rules.StationTolerance &&
                       face.GetBox() is double[] range && range.Length>=6)
                    {
                        for(int j=0;j<3;j++)
                        {
                            if(j==k || !Enumerable.Range(0,3).All(t=>t==j ||
                                Math.Abs(sphere[t]-center[t])<=Rules.StationTolerance)) continue;
                            if(Math.Abs(sphere[j]+sphere[3]-high[j])<=Rules.StationTolerance &&
                               Math.Abs(range[j+3]-high[j])<=Rules.StationTolerance) tapers.Add(j+1);
                            if(Math.Abs(sphere[j]-sphere[3]-low[j])<=Rules.StationTolerance &&
                               Math.Abs(range[j]-low[j])<=Rules.StationTolerance) tapers.Add(-j-1);
                        }
                    }
                    if(surface.IsCone() && surface.ConeParams is double[] cone && cone.Length>=7 &&
                       Array.FindIndex(cone,3,3,Rules.TrueShape) is int ci && ci>=3 && ci-3!=k)
                    {
                        int j=ci-3;
                        var rims=CircleEdges(face,false).OrderBy(r=>r.Circle[6]).ToArray();
                        if(rims.Length>=2)
                        {
                            var small=rims.First().Circle;
                            var large=rims.Last().Circle;
                            var len=Math.Abs(large[j]-small[j]);
                            int tipSign=Math.Sign(small[j]-large[j]);
                            if(SameAxis(small,large) && len>=.12*span[j] && len>large[6]-small[6] &&
                               large[6]-small[6]>Rules.StationTolerance && large[6]*2>=.75*span[k] &&
                               Math.Abs(small[j]-(tipSign>0?high:low)[j])<.12*span[j] &&
                               Enumerable.Range(0,3).All(t=>t==j || Math.Abs(large[t]-center[t])<=Rules.StationTolerance))
                                tapers.Add(tipSign*(j+1));
                        }
                    }
                    if(surface.IsCylinder() && surface.CylinderParams is double[] c && c.Length>=7 &&
                    Array.FindIndex(c,3,3,Rules.TrueShape) is int a && a>=3 && a-3!=k &&
                    Math.Abs(c[k]-center[k])<=Rules.StationTolerance &&
                    Math.Abs(c[3-k-(a-3)]-center[3-k-(a-3)])<=Rules.StationTolerance &&
                    face.GetBox() is double[] box && box.Length>=6)
                    {
                        lands.Add((a-3,2*c[6],box[a]-box[a-3],(box[a-3]+box[a])/2-center[a-3]));
                        if(Math.Abs(2*c[6]-Math.Max(span[3-k-(a-3)],span[k]))<=Rules.StationTolerance)
                            shafts.Add((a-3,(box[a-3]+box[a])/2-center[a-3]));
                    }
                }
                continue;
            }
            if(face.GetBox() is not double[] b || b.Length<6) continue;
            int sign=Math.Sign(n[i]);
            var z=(b[i]+b[i+3])/2;
            if(byAxis.TryGetValue(i,out var group)) group.Add((face,sign,z,b));
            var outer=Math.Abs(z-(sign>0?high:low)[i])<=Rules.StationTolerance;
            if(!outer && (b[(i+1)%3]<=low[(i+1)%3]+Rules.StationTolerance ||
                b[(i+1)%3+3]>=high[(i+1)%3]-Rules.StationTolerance ||
                b[(i+2)%3]<=low[(i+2)%3]+Rules.StationTolerance ||
                b[(i+2)%3+3]>=high[(i+2)%3]-Rules.StationTolerance))
                plan.RecordShoulder(sign*(i+1));
            // 可从侧面直读的贯通台肩仅计一站。内孔底、局部凹坑和外接端面不作台阶证据。
            if(!outer && byAxis.Count>1)
            {
                foreach(var axis in byAxis.Keys)
                    if(axis!=i && b[axis]<=low[axis]+Rules.StationTolerance &&
                        b[axis+3]>=high[axis]-Rules.StationTolerance &&
                        b[6-axis-i]-b[3-axis-i]>Rules.StationTolerance)
                        plan.AddStep(axis+1,sign*(i+1),z);
            }
            var checkEnd=i!=k || byAxis.Count>1;
            var simpleProfile=plan.SingleBody && plan.FaceCount is 3 or 4 or 6;
            if(outer && (checkEnd || simpleProfile))
            {
                var fraction=face.GetArea()/(span[(i+1)%3]*span[(i+2)%3]);
                var loops=face.GetLoopCount();
                var edges=loops==1 && Math.Abs(fraction-1)<=1e-7 ? face.GetEdgeCount():0;
                if(simpleProfile) plan.RecordReferencePlane(sign*(i+1),edges==4);
                if(!checkEnd) continue;
                plan.AddContact(sign*(i+1),fraction);
                if(group==null) plan.EndFeatures[sign*(i+1)]=Math.Max(0,loops-1)+plan.EndCount(sign*(i+1));
                plan.RecordEnd(sign*(i+1),true,fraction,loops,edges,
                    group==null && loops>1 && ReadEndOpenings(face,sign*(i+1),plan));
            }
        }
        // 削边或多边形头使外接尺寸与工作圆不同，只在单一同轴方向上接受真实工作圆柱段。
        if((plan.Pin || plan.NamedShaft) && shafts.Count==0)
            shafts.AddRange(lands.Where(l=>l.Length>=span[l.Axis]*Rules.MinimumPinLandFraction)
                .Select(l=>(l.Axis,l.Offset)));
        if(shafts.Count!=0 && shafts.All(c=>c.Axis==shafts[0].Axis))
        {
            var axis=shafts[0].Axis+1;
            if(plan.Pin || plan.NamedShaft || tapers.Contains(axis) || tapers.Contains(-axis) ||
               Math.Abs(span[3-k-(axis-1)]-span[k])<=Rules.StationTolerance) plan.Shaft=axis;
            var working=lands.Where(l=>l.Axis==axis-1 && l.Length>=span[l.Axis]*Rules.MinimumPinLandFraction).ToArray();
            plan.WorkingDiameter=working.Select(l=>l.Diameter).DefaultIfEmpty(0).Max();
            var heads=working.Where(l=>EquivalentValue(l.Diameter,plan.WorkingDiameter)).ToArray();
            if(heads.Length>0 && working.Any(l=>l.Diameter<plan.WorkingDiameter-Rules.StationTolerance))
            {
                // 对置等大段、中央凸缘不能单凭直径决定朝向。
                var sign=Math.Sign(heads[0].Offset);
                if(sign!=0 && heads.All(l=>sign*l.Offset>Rules.StationTolerance) &&
                    working.Any(l=>sign*l.Offset<0 && l.Diameter<plan.WorkingDiameter-Rules.StationTolerance))
                    plan.ShoulderHead=axis*sign;
            }
            if(tapers.Count==1 && Math.Abs(tapers.Single())==plan.Shaft && working.Length>0)
                plan.LeadEnd=tapers.Single();
            var offset=shafts.Average(c=>c.Offset);
            if(Math.Abs(offset)>Rules.StationTolerance) plan.LargeEnd=plan.Shaft*Math.Sign(offset);
        }

        // 复用单次实体扫描得到的面集合，仅对面积达标的方向读取实际孔口和遮挡证据。
        foreach(var pair in byAxis)
            ReadProjectionMouths(plan,pair.Key,pair.Value,center,low,high,stop);
    }

    private static void ReadProjectionMouths(Rules.MainOrientation plan,int k,
        List<(IFace2 Face,int Sign,double Z,double[] Bounds)> planes,
        double[] center,double[] low,double[] high,CancellationToken stop)
    {
        int x=(k+1)%3,y=(k+2)%3;
        // 仅在两侧都有跨越长宽的实体大面时，把端部接触面积降作次要证据。
        if(plan.SingleBody && Rules.PlateAxis(high.Zip(low,(a,b)=>a-b).ToArray())==k &&
            Math.Max(high[x]-low[x],high[y]-low[y])>=Rules.LongWorkpieceRatio*Math.Min(high[x]-low[x],high[y]-low[y]))
        {
            bool Broad(int sign)=>planes.Any(p=>p.Sign==sign &&
                Math.Abs(p.Z-(sign>0?high:low)[k])<=Rules.StationTolerance &&
                p.Bounds[x]<=low[x]+Rules.StationTolerance && p.Bounds[x+3]>=high[x]-Rules.StationTolerance &&
                p.Bounds[y]<=low[y]+Rules.StationTolerance && p.Bounds[y+3]>=high[y]-Rules.StationTolerance &&
                p.Face.GetArea()>=Rules.PlateAreaFraction*(high[x]-low[x])*(high[y]-low[y]));
            plan.LongPlateNormal=Broad(1) && Broad(-1)?k+1:0;
        }
        var mouths=new List<(int Sign,double[] Point,bool Slot,bool Conical,IFace2 Wall)>();
        var recesses=new List<(int Sign,double[] Mouth)>();
        foreach(var plane in planes)
        {
            stop.ThrowIfCancellationRequested();
            var exterior=Math.Abs(plane.Z-(plane.Sign>0?high:low)[k])<=Rules.StationTolerance;
            var compare=exterior && plan.CandidateAxes.Length>1;
            if((!compare && plane.Face.GetLoopCount()<2) || plane.Face.GetLoops() is not object[] raw) continue;
            // PF01 只对 M01 入围的竞争方向比较实际外环，整幅外环只计一次，不按碎边数加权。
            if(compare && raw.OfType<ILoop2>().FirstOrDefault(l=>l.IsOuter()) is ILoop2 outline &&
                outline.GetEdges() is object[] outlineEdges && outlineEdges.Length<=EntityLimit &&
                outlineEdges.OfType<IEdge>().Any(e=>e.GetCurve() is ICurve c && (c.IsEllipse() || c.IsBcurve())))
                plan.RecordProfileFace(plane.Sign*(k+1));
            var loops=raw.OfType<ILoop2>().Where(l=>!l.IsOuter()).ToArray();
            // 沉孔台肩也是带内环的平面。核对大径孔壁、台肩和底孔连续，不能把台肩当成第三个孔口。
            if(!exterior && loops.Length==1 && plane.Face.GetEdgeCount()==2)
            {
                var rings=CircleEdges(plane.Face).OrderByDescending(r=>r.Circle[6]).ToArray();
                if(rings.Length==2 && SameAxis(rings[0].Circle,rings[1].Circle) &&
                    AdjacentFaces(rings[1].Edge).Any(f=>IsInternalCylinder(f,rings[1].Circle,2*rings[1].Circle[6])))
                {
                    var outer=rings[0].Circle;
                    var wall=AdjacentFaces(rings[0].Edge).FirstOrDefault(f=>IsInternalCylinder(f,outer,2*outer[6]));
                    var mouth=wall==null ? null : CircleEdges(wall).Select(r=>r.Circle).FirstOrDefault(c=>
                        SameAxis(c,outer) && EquivalentValue(c[6],outer[6]) &&
                        Rules.HasCounterboreDimensions(c[6]*2,rings[1].Circle[6]*2,(c[k]-outer[k])*plane.Sign));
                    if(mouth!=null) { recesses.Add((plane.Sign,mouth)); continue; }
                }
            }
            foreach(var loop in loops)
            {
                stop.ThrowIfCancellationRequested();
                if(loop.GetEdges() is not object[] edges || edges.Length==0) continue;
                double[] p;
                bool slot=false;
                bool conical=false;
                IFace2 wall;
                if(edges.Length==1 && edges[0] is IEdge edge && edge.GetCurve() is ICurve curve && curve.IsCircle() &&
                    curve.CircleParams is double[] circle && circle.Length>=7 && Rules.TrueShape(circle[k+3]))
                {
                    p=circle;
                    var side=AdjacentFaces(edge).Where(f=>!ReferenceEquals(f,plane.Face) && f.FaceInSurfaceSense())
                        .Select(f=>(Wall:f,Surface:f.GetSurface() as ISurface))
                        .FirstOrDefault(f=>f.Surface!=null && (f.Surface.IsCylinder() || f.Surface.IsCone()));
                    wall=side.Wall;
                    if(wall==null) continue;
                    if(side.Surface.IsCone() &&
                        edge.GetCurveParams3() is ICurveParamData range &&
                        Rules.WholeConeRim(range.UMaxValue-range.UMinValue) &&
                        plane.Face.Normal is double[] normal)
                        conical=VerifiedConeMouth(wall,circle,normal,false).Owner!=null;
                }
                else
                {
                    var arcs=edges.Length==4 ? edges.OfType<IEdge>().Select(e=>(Edge:e,Circle:ArcCircle(e)))
                        .Where(c=>c.Circle!=null).ToArray() : null;
                    if(arcs?.Length!=2 || !EquivalentValue(arcs[0].Circle[6],arcs[1].Circle[6]) ||
                        edges.OfType<IEdge>().Count(e=>e.GetCurve() is ICurve line && line.IsLine())!=2)
                    {
                        if(exterior) plan.AddDetail(plane.Sign*(k+1));
                        continue;
                    }
                    wall=AdjacentFaces(arcs[0].Edge).FirstOrDefault(f=>IsInternalCylinder(f,arcs[0].Circle,2*arcs[0].Circle[6]));
                    if(wall==null)
                    {
                        if(!ConeSlotPair(arcs[0].Edge,arcs[0].Circle,arcs[1].Edge,arcs[1].Circle,plane.Face)) continue;
                        conical=true;
                    }
                    slot=true;
                    p=arcs[0].Circle.Zip(arcs[1].Circle,(a,b)=>(a+b)/2).ToArray();
                }
                // 台阶、双耳下层的孔若被前方平面遮住，不能计入正面。包围盒只作快速过滤。
                if(!exterior && planes.Any(other=>
                {
                    if(other.Sign!=plane.Sign || (other.Z-plane.Z)*plane.Sign<=Rules.StationTolerance ||
                        p[x]<other.Bounds[x] || p[x]>other.Bounds[x+3] ||
                        p[y]<other.Bounds[y] || p[y]>other.Bounds[y+3]) return false;
                    var q=p.Take(3).ToArray();
                    q[k]=other.Z;
                    return other.Face.GetClosestPointOn(q[0],q[1],q[2]) is not double[] hit || hit.Length<3 ||
                        (Math.Abs(hit[x]-p[x])<=Rules.StationTolerance && Math.Abs(hit[y]-p[y])<=Rules.StationTolerance);
                })) continue;
                mouths.Add((plane.Sign,p,slot,conical,wall));
            }
        }
        foreach(var m in mouths)
        {
            stop.ThrowIfCancellationRequested();
            bool recess=m.Conical || !m.Slot && recesses.Any(r=>r.Sign==m.Sign && Rules.SameOpening(r.Mouth,m.Point));
            bool special=m.Slot;
            if(!special && !recess && !mouths.Any(other=>other.Sign!=m.Sign &&
                Math.Abs(other.Point[x]-m.Point[x])<=Rules.StationTolerance &&
                Math.Abs(other.Point[y]-m.Point[y])<=Rules.StationTolerance))
            {
                // 只对单面孔补读盲端或螺纹证据。贯穿的同一螺纹在正反面得分相同。
                special=CircleEdges(m.Wall).Any(r=>SameAxis(m.Point,r.Circle) &&
                    (m.Point[k]-r.Circle[k])*m.Sign>Rules.StationTolerance && AdjacentFaces(r.Edge).Any(f=>
                    !ReferenceEquals(f,m.Wall) && (f.GetSurface() is ISurface s && s.IsCone() ||
                    IsPerpendicularPlane(f,m.Point) && f.GetLoopCount()==1))) ||
                    HoleSource(m.Wall) is IFeature feature && !IsPlainHoleSource(feature);
            }
            if(Math.Abs(m.Point[k]-(m.Sign>0?high:low)[k])<=Rules.StationTolerance)
            {
                plan.RecordDrilledEnd((k+1)*m.Sign);
                if(!m.Slot) plan.AddEndCircle((k+1)*m.Sign,m.Point,recess);
            }
            // LR09～13 对照加工面方向、孔口及同壁的实际终止。只用于决定可否借用排版方向。
            double depth=0;
            var requirement="";
            if(!m.Slot && m.Wall!=null)
            {
                var far=CircleEdges(m.Wall).Where(e=>SameAxis(m.Point,e.Circle) &&
                    (m.Point[k]-e.Circle[k])*m.Sign>Rules.StationTolerance).Take(2).ToArray();
                if(far.Length==1)
                {
                    depth=(m.Point[k]-far[0].Circle[k])*m.Sign;
                    var floor=AdjacentFaces(far[0].Edge).FirstOrDefault(face=>!Equals(face,m.Wall));
                    if(floor!=null && floor.Normal is double[] normal && normal.Length>=3)
                        requirement=ReadEnd(floor,m.Point,Enumerable.Range(0,3).Select(i=>i==k?(double)m.Sign:0d).ToArray()).ToString();
                }
                if(HoleSource(m.Wall) is IFeature source && source.GetTypeName2()=="HoleWzd" &&
                    HoleDefinitions.Get(source) is IWizardHoleFeatureData2 wizard &&
                    ((global::SolidWorks.Interop.swconst.swWzdHoleTypes_e)wizard.Type).ToString().StartsWith("swTap",StringComparison.Ordinal))
                    requirement+="|"+wizard.Type+"|"+wizard.FastenerSize+"|"+wizard.ThreadClass+"|"+
                        Math.Round(wizard.ThreadDepth/Rules.StationTolerance);
            }
            plan.AddMouth((k+1)*m.Sign,new[]{m.Point[0]-center[0],m.Point[1]-center[1],m.Point[2]-center[2],
                2*m.Point[6]},recess,special,depth,requirement);
        }
    }
}
