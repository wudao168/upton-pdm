using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using Rules=Upton.Pdm.SolidWorks.Drawing.DrawingAnnotationRules;

namespace Upton.Pdm.SolidWorks.Drawing;

internal sealed partial class DrawingDimensioner
{
    // PK01～20 真实入口棱沿壁追至同一个平面。纸面坐标仅用于查找真形投影，不作为标注实体。
    private sealed class PocketSide
    {
        internal IFace2 Entry,Floor,Wall,LowerWall;
        internal IEdge Lip,Root;
        internal IFace2 Blend;
        internal double[] Tangent;
        internal int Along;
        internal double Lo,Hi,Sign;
        internal double[][] Path; // 同一截面，依次为入口、可选的台肩内外端、底部（母视图坐标）。
    }

    private sealed class Pocket
    {
        internal ViewGeometry Parent;
        internal double[] Matrix;
        internal PocketSide Left,Right;
        internal Pocket Outer;
        internal bool Boss,Ambiguous,Seal;
        internal int Along=>Left.Along;
        internal int Cross=>1-Along;
        internal bool Tee=>Left.Path.Length==4;
        internal bool Taper=>!Tee && (Math.Abs(Left.Path[0][Cross]-Left.Path[1][Cross])>Tol ||
            Math.Abs(Right.Path[0][Cross]-Right.Path[1][Cross])>Tol);
        internal double Tol=>Parent.Scale*Rules.StationTolerance;
        internal double Opening=>Right.Path[0][Cross]-Left.Path[0][Cross];
        internal double Bottom=>Right.Path.Last()[Cross]-Left.Path.Last()[Cross];
        internal double Station=>(Math.Max(Left.Lo,Right.Lo)+Math.Min(Left.Hi,Right.Hi))/2;
        internal double Level=>Left.Path[0][2];
        internal double Base=>(Left.Tangent??Left.Path.Last())[2];
        internal double Start=>Boss || Seal?Level:Outer?.Start??Level;
        internal double Depth=>(Start-Base)/Parent.Scale;
        internal string Kind=>Boss?"腔内凸台":Tee?"T形槽":Taper?Bottom>Opening?"扩底斜槽":"带斜度型腔":"槽或沉台";
        internal double[] Point(double transverse,double depth)
        {
            var m=Matrix;
            var u=(Station-m[9+Along])/m[12];
            var v=(transverse-m[9+Cross])/m[12];
            var z=(depth-m[11])/m[12];
            return Enumerable.Range(0,3).Select(k=>u*m[3*k+Along]+v*m[3*k+Cross]+z*m[3*k+2]).ToArray();
        }
        internal Anchor Cut()
        {
            var middle=(Left.Path[0][Cross]+Right.Path[0][Cross])/2;
            var axis=Point(middle,Level).Concat(new[]{Matrix[2],Matrix[5],Matrix[8],0d}).ToArray();
            return new Anchor(Left.Lip,Along==0?Station:middle,Along==0?middle:Station,
                Math.Max(Opening,Bottom)/Parent.Scale,axis);
        }
    }

    private IEnumerable<Pocket> PocketPlans(ViewGeometry g)
    {
        if(g.View.IsBroken() || g.View.IsCropped() || g.View.IsFlatPatternView() || g.View.GetSection()!=null ||
            g.View.GetDetail()!=null || !(g.Scale>0) || g.Lines.Count<2 || g.Lines.Count>EntityLimit ||
            g.View.ReferencedDocument is not IPartDoc || g.View.ModelToViewTransform?.ArrayData is not double[] m ||
            m.Length<13 || Math.Abs(m[12]-g.Scale)>1e-8 || Rules.ViewAxis(m,2)==0) yield break;
        var tol=Rules.StationTolerance*g.Scale;
        var cache=new Dictionary<IEdge,(double[] A,double[] B)>();
        var boundaries=new Dictionary<IFace2,IEdge[]>();
        (double[] A,double[] B) Line(IEdge e)
        {
            if(cache.TryGetValue(e,out var known)) return known;
            if(e.GetCurve() is not ICurve c || !c.IsLine()) return cache[e]=default;
            var data=e.GetCurveParams3();
            if(data?.StartPoint is double[] a && data.EndPoint is double[] b)
                return cache[e]=(Rules.ProjectPoint(a,m),Rules.ProjectPoint(b,m));
            return cache[e]=default;
        }
        IEdge[] Boundary(IFace2 face)
        {
            if(boundaries.TryGetValue(face,out var known)) return known;
            return boundaries[face]=face.GetEdges() is object[] edges && edges.Length<=EntityLimit
                ?edges.OfType<IEdge>().ToArray():Array.Empty<IEdge>();
        }
        IFace2 Across(IEdge edge,IFace2 from)=>AdjacentFaces(edge).FirstOrDefault(f=>!Equals(f,from));
        double Dot(IFace2 face,int axis)=>face?.Normal is double[] n && n.Length>=3?
            n[0]*m[axis]+n[1]*m[axis+3]+n[2]*m[axis+6]:0;

        var sides=new List<PocketSide>();
        foreach(var line in g.Lines)
        {
            stop.ThrowIfCancellationRequested();
            if(line.Entity is not IEdge edge || line.Length<=tol || Math.Min(line.Dx,line.Dy)>tol) continue;
            var faces=AdjacentFaces(edge).ToArray();
            var entry=faces.FirstOrDefault(f=>Dot(f,2)>1-1e-8);
            if(entry==null) continue;
            var wall=faces.FirstOrDefault(f=>!Equals(f,entry));
            int i=line.Dx>line.Dy?0:1,j=1-i;
            if(wall==null || Math.Abs(Dot(wall,j))<1e-6 || Math.Abs(Dot(wall,i))>1e-8) continue;
            var (a,b)=Line(edge);
            if(a==null || b==null || Math.Abs(a[2]-b[2])>tol ||
                !(ProjectedEdge.SamePoint(a,line.Start) && ProjectedEdge.SamePoint(b,line.End) ||
                  ProjectedEdge.SamePoint(a,line.End) && ProjectedEdge.SamePoint(b,line.Start))) continue;
            var lo=Math.Min(a[i],b[i]);
            var hi=Math.Max(a[i],b[i]);
            var path=new List<double[]>{a};
            var current=edge;
            var next=wall;
            IFace2 lowerWall=wall;
            for(int leg=0;leg<3 && next!=null;leg++)
            {
                if(leg==2) lowerWall=next;
                var at=(lo+hi)/2;
                var targets=Boundary(next).Where(e=>!Equals(e,current)).Select(e=>(Edge:e,Ends:Line(e)))
                    .Where(p=>p.Ends.A!=null && p.Ends.B!=null && Math.Abs(p.Ends.A[j]-p.Ends.B[j])<=tol &&
                        Math.Abs(p.Ends.A[2]-p.Ends.B[2])<=tol && Math.Min(p.Ends.A[i],p.Ends.B[i])<at-tol &&
                        Math.Max(p.Ends.A[i],p.Ends.B[i])>at+tol).Take(2).ToArray();
                if(targets.Length!=1) break;
                var (one,two)=targets[0].Ends;
                var previous=path.Last();
                if(leg==1 ? Math.Abs(previous[2]-one[2])>tol || (one[j]-previous[j])*Math.Sign(Dot(wall,j))>=-tol
                    : previous[2]-one[2]<=tol) break;
                lo=Math.Max(lo,Math.Min(one[i],two[i]));
                hi=Math.Min(hi,Math.Max(one[i],two[i]));
                current=targets[0].Edge;
                next=Across(current,next);
                path.Add(one);
                if(next==null) break;
                IFace2 blend=null;
                double[] tangent=null;
                if(leg!=1 && next.GetSurface() is ISurface fillet && fillet.IsCylinder() &&
                    fillet.CylinderParams is double[] axis && axis.Length>=7 &&
                    Rules.TrueShape(axis[3]*m[i]+axis[4]*m[3+i]+axis[5]*m[6+i]))
                {
                    // 只认可同轴圆柱过渡到唯一平面底的真实切线，不能把切点高度当作槽深。
                    var roots=Boundary(next).Where(e=>!Equals(e,current)).Select(e=>(Edge:e,Ends:Line(e)))
                        .Where(t=>t.Ends.A!=null && t.Ends.B!=null && t.Ends.A[2]<one[2]-tol &&
                            Math.Abs(t.Ends.A[2]-t.Ends.B[2])<=tol && Math.Abs(t.Ends.A[j]-t.Ends.B[j])<=tol &&
                            Math.Min(t.Ends.A[i],t.Ends.B[i])<at-tol && Math.Max(t.Ends.A[i],t.Ends.B[i])>at+tol)
                        .Take(2).ToArray();
                    if(roots.Length!=1) break;
                    blend=next;
                    current=roots[0].Edge;
                    tangent=roots[0].Ends.A;
                    lo=Math.Max(lo,Math.Min(tangent[i],roots[0].Ends.B[i]));
                    hi=Math.Min(hi,Math.Max(tangent[i],roots[0].Ends.B[i]));
                    next=Across(current,blend);
                    if(next==null || Dot(next,2)<1-1e-8) break;
                }
                if(leg!=1 && Dot(next,2)>1-1e-8)
                {
                    if(leg==2 && (Math.Abs(path[1][j]-a[j])>tol || Math.Abs(path[2][j]-one[j])>tol)) break;
                    sides.Add(new PocketSide{Entry=entry,Floor=next,Wall=wall,LowerWall=lowerWall,Lip=edge,Root=current,Blend=blend,Tangent=tangent,Along=i,Lo=lo,Hi=hi,
                        Path=path.ToArray(),Sign=Math.Sign(Dot(wall,j))});
                    break;
                }
                if(leg==0 && Dot(next,2)>-1+1e-8 || leg==1 && !Rules.TrueShape(Dot(next,j))) break;
            }
        }

        var plans=new List<Pocket>();
        foreach(var family in sides.GroupBy(s=>(s.Floor,s.Along)))
        {
            if(family.Count()<2 || family.Key.Floor.GetLoops() is not object[] loops) continue;
            var contours=loops.OfType<ILoop2>().Select(loop=>(Outer:loop.IsOuter(),
                Edges:new HashSet<object>(loop.GetEdges() as object[]??Array.Empty<object>()))).ToArray();
            // 先分外环和各个内环，再按位置配对。腔内凸台不能打断外壁配对。
            foreach(var contour in contours)
            {
                var ordered=family.Where(s=>contour.Edges.Contains(s.Root)).OrderBy(s=>s.Path[0][1-s.Along]).ToArray();
                for(int k=1;k<ordered.Length;k++)
                {
                    var l=ordered[k-1];
                    var r=ordered[k];
                    if(l.Sign==r.Sign || l.Path.Length!=r.Path.Length ||
                        Math.Abs(l.Path[0][2]-r.Path[0][2])>tol || Math.Abs(l.Path.Last()[2]-r.Path.Last()[2])>tol ||
                        Math.Min(l.Hi,r.Hi)-Math.Max(l.Lo,r.Lo)<=tol ||
                        l.Path.Length==4 && Math.Abs(l.Path[1][2]-r.Path[1][2])>tol) continue;
                    var pocket=new Pocket{Parent=g,Matrix=m,Left=l,Right=r,Boss=l.Sign<0};
                    pocket.Seal=!pocket.Boss && Rules.SealGrooveName((l.Floor.GetFeature() as IFeature)?.Name);
                    if(contour.Outer==pocket.Boss ||
                        Math.Abs(pocket.Base-(r.Tangent??r.Path.Last())[2])>tol) continue;
                    if(pocket.Opening<=tol || pocket.Bottom<=tol || pocket.Depth<=Rules.StationTolerance) continue;
                    if(pocket.Boss && (!Equals(l.Entry,r.Entry) || pocket.Tee)) continue;
                    // 开口两侧的实体可能属于两个不同上表面，槽底必须连续。同一底面上相邻凸台不能配成假槽。
                    if(!pocket.Boss && !Equals(l.Entry,r.Entry) &&
                        (!Equals(l.Wall.GetFeature(),r.Wall.GetFeature()) || l.Wall.GetFeature()==null)) continue;
                    plans.Add(pocket);
                }
            }
        }
        var cavities=plans.Where(p=>!p.Boss).GroupBy(p=>p.Left.Floor)
            .Select(f=>f.OrderByDescending(p=>p.Tee).ThenByDescending(p=>p.Taper)
                .ThenByDescending(p=>Math.Min(p.Left.Hi,p.Right.Hi)-Math.Max(p.Left.Lo,p.Right.Lo)).First()).ToArray();
        foreach(var p in cavities)
        {
            var parents=cavities.Where(o=>o!=p && o.Level>p.Level+tol &&
                Equals(o.Left.Floor,p.Left.Entry) && Equals(o.Left.Floor,p.Right.Entry)).ToArray();
            if(parents.Length==1) p.Outer=parents[0];
            if(parents.Length>1) p.Ambiguous=true;
        }
        foreach(var p in cavities.OrderByDescending(p=>p.Level)) yield return p;
        foreach(var boss in plans.Where(p=>p.Boss && cavities.Any(o=>Equals(o.Left.Floor,p.Left.Floor) && o.Level>=p.Level-tol))
            .GroupBy(p=>p.Left.Entry).Select(f=>f.OrderByDescending(p=>p.Left.Hi-p.Left.Lo).First())) yield return boss;
    }

    private sealed class PocketProof
    {
        internal bool Depth,Shoulder,Wide,Angle,Opening,Section,Seen,Control,RootL,RootR;
        internal bool DepthChain,ShoulderChain,WideChain,OpeningChain;
        internal PocketProof Copy()=>(PocketProof)MemberwiseClone();
        internal bool Done(Pocket p)=>Depth && RootL && RootR && (!p.Seal || Section && Opening) &&
            (!p.Tee || Shoulder && Wide && Opening && Section) &&
            (!p.Taper || Angle && Control && Section);
    }

    private readonly HashSet<double[]> pocketCuts=new();
    private readonly Dictionary<IView,(IDisplayDimension[] Dims,LinearSpan[] Spans)> pocketReadings=new();

    // 同一视图上先核对实体和尺寸界线。设计已通过两端站位控制时不再闭环。
    private bool PocketDistance(ViewGeometry g,object a,object b,bool h,double first,double last,double offset,
        bool write,bool allowPath=false)
    {
        if(a==null || b==null || Equals(a,b)) return false;
        var tol=Rules.StationTolerance*g.Scale;
        var distance=Math.Abs(last-first)/g.Scale;
        if(!(distance>Rules.StationTolerance)) return false;
        if(!pocketReadings.TryGetValue(g.View,out var reading))
        {
            var current=audit?.Dimensions(g.View)??Dimensions(g.View).ToArray();
            pocketReadings[g.View]=reading=(current,ReadLinearSpans(g.View,current)
                .Where(s=>!ReferenceOnly(s.Dimension,audit) && SheetRefs(s.Dimension).Length==2 &&
                    (audit==null || Qualified(g.View,s.Dimension))).ToArray());
        }
        var dims=reading.Dims;
        var kind=h?swDimensionType_e.swHorLinearDimension:swDimensionType_e.swVertLinearDimension;
        var occupied=false;
        bool Fits(IDisplayDimension d)
        {
            var refs=SheetRefs(d);
            if(refs.Length!=2 || !refs.Contains(a) || !refs.Contains(b)) return false;
            occupied=true;
            return (audit==null || Qualified(g.View,d)) && !ReferenceOnly(d,audit) &&
                Math.Abs(Math.Abs(audit?.Value(d)??ReadValue(d))-distance)<=Rules.StationTolerance;
        }
        if(dims.Any(d=>FitsDimensionType(d,kind) && Fits(d) &&
            (d.Type2==(int)kind || reading.Spans.Any(t=>t.Dimension==d && t.Horizontal==h &&
                Rules.SameLinearExtent(t.Start,t.End,first,last,tol))))) return true;
        if(occupied) return false;
        var spans=reading.Spans.Where(s=>s.Horizontal==h).ToArray();
        var linked=allowPath?spans.Where(s=>SheetRefs(s.Dimension).Contains(a) || SheetRefs(s.Dimension).Contains(b)).ToArray():Array.Empty<LinearSpan>();
        if(allowPath && linked.Any(s=>SheetRefs(s.Dimension).Contains(a)) &&
            linked.Any(s=>SheetRefs(s.Dimension).Contains(b)) &&
            Rules.ProfilePath(first,last,g.Scale,spans.Select(s=>(s.Start,s.End)))) return true;
        if(!write || audit!=null || spans.Any(s=>Rules.SameLinearExtent(s.Start,s.End,first,last,tol)) ||
            Rules.ProfilePath(first,last,g.Scale,spans.Select(s=>(s.Start,s.End)))) return false;
        if(!AddLinear(g,a,b,distance,h,offset,midpoint:(first+last)/2,verify:Fits)) return false;
        pocketReadings.Remove(g.View);
        return true;
    }

    private static IVertex PocketVertex(ProjectedEdge line,double[] at,double[] m,double tol)
    {
        if(line.Entity is not IEdge e) return null;
        var one=e.GetStartVertex() as IVertex;
        var two=e.GetEndVertex() as IVertex;
        if(one?.GetPoint() is not double[] p || two?.GetPoint() is not double[] q) return null;
        bool Here(double[] point)=>Rules.ProjectPoint(point,m) is double[] x &&
            Math.Abs(x[0]-at[0])<=tol && Math.Abs(x[1]-at[1])<=tol;
        if(Here(p)!=Here(q)) return Here(p)?one:two;
        var data=e.GetCurveParams3();
        if(data?.StartPoint is not double[] start || data.EndPoint is not double[] end ||
            Here(start)==Here(end)) return null;
        int order=Rules.SectionVertexOrder(p,q,start,end);
        return order==0?null:Here(start)==(order==1)?one:two;
    }

    private bool MeasurePocket(Pocket p,ViewGeometry g,Anchor mouth,PocketProof proof,bool write,List<string> findings)
    {
        var v=g.View;
        if(v==p.Parent.View || !ReferenceEquals(v.ReferencedDocument,p.Parent.View.ReferencedDocument) ||
            string.IsNullOrWhiteSpace(v.ReferencedConfiguration) || v.ReferencedConfiguration!=p.Parent.View.ReferencedConfiguration || v.IsBroken() || v.IsCropped() ||
            !(g.Scale>0) || v.ModelToViewTransform?.ArrayData is not double[] m ||
            !Rules.AxialProjection(mouth.Axis,m,out var h,out _) ||
            !Rules.TrueShape(p.Matrix[p.Along]*m[2]+p.Matrix[p.Along+3]*m[5]+p.Matrix[p.Along+6]*m[8])) return false;
        var cut=v.GetSection() as IDrSection;
        if(cut!=null && (!DrawingDerivedViews.SameSource(v,p.Parent.View) || !CutPasses(p.Parent.View,cut,mouth.Axis))) return false;
        var section=cut!=null || v.GetBreakOutSectionCount()>0;
        if((p.Tee || p.Taper || p.Seal) && !section && write) return false;
        int u=h?0:1,w=1-u;
        double tol=Rules.StationTolerance*g.Scale;
        bool Same(double[] x,double[] y)=>Math.Abs(x[0]-y[0])<=tol && Math.Abs(x[1]-y[1])<=tol;
        var lines=g.Lines.Where(l=>l.Entity is IEdge && l.Length>tol).ToArray();
        ProjectedEdge Find(double[] a,double[] b)
        {
            var matches=lines.Where(l=>Same(l.Start,a) && Same(l.End,b) || Same(l.End,a) && Same(l.Start,b)).Take(2).ToArray();
            return matches.Length==1?matches[0]:default;
        }
        double[][] Trace(PocketSide side)=>side.Path.Select(t=>Rules.ProjectPoint(p.Point(t[p.Cross],t[2]),m)).ToArray();
        var l=Trace(p.Left);
        var r=Trace(p.Right);
        if(l.Any(x=>x==null) || r.Any(x=>x==null)) return false;
        var left=Find(l[0],l[1]);
        var right=Find(r[0],r[1]);
        if(left.Entity==null || right.Entity==null ||
            !AdjacentFaces(left.Entity).Contains(p.Left.Wall) || !AdjacentFaces(right.Entity).Contains(p.Right.Wall)) return false;
        var wideLeft=p.Tee?Find(l[2],l[3]):left;
        var wideRight=p.Tee?Find(r[2],r[3]):right;
        if(wideLeft.Entity==null || wideRight.Entity==null ||
            p.Tee && (!AdjacentFaces(wideLeft.Entity).Contains(p.Left.LowerWall) ||
                !AdjacentFaces(wideRight.Entity).Contains(p.Right.LowerWall))) return false;
        if(p.Tee && (Find(l[1],l[2]).Entity==null || Find(r[1],r[2]).Entity==null)) return false;
        proof.Seen=true;
        proof.Section|=section;
        double[] BasePoint(PocketSide side,double[] end)=>side.Tangent==null?end:
            Rules.ProjectPoint(p.Point(side.Tangent[p.Cross],side.Tangent[2]),m);
        var bottom=BasePoint(p.Left,l.Last());
        var other=BasePoint(p.Right,r.Last());
        if(bottom==null || other==null) return false;
        var lower=Find(bottom,other);
        bool Round(PocketSide side,double[] end,double[] floor)
        {
            if(side.Blend==null) return true;
            var arcs=g.Arcs.Where(a=>a.TrueShape &&
                (Same(a.Start,end) && Same(a.End,floor) || Same(a.End,end) && Same(a.Start,floor)) &&
                AdjacentFaces(a.Edge).Contains(side.Blend)).Take(2).ToArray();
            if(arcs.Length!=1) return false;
            if(write || audit!=null) CheckProfileRound(g,arcs[0],"PK08 槽底",findings,requiredRoot:true);
            return write || audit!=null;
        }
        proof.RootL|=Round(p.Left,l.Last(),bottom);
        proof.RootR|=Round(p.Right,r.Last(),other);
        var from=Rules.ProjectPoint(p.Point(p.Left.Path[0][p.Cross],p.Start),m);
        if(from==null || Math.Abs(Math.Abs(bottom[u]-from[u])/g.Scale-p.Depth)>Rules.StationTolerance) return false;
        var root=p;
        while(!p.Seal && root.Outer!=null) root=root.Outer;
        var topLeft=root.Along==p.Along?Trace(root.Left):null;
        var start=topLeft==null?default:Find(topLeft[0],topLeft[1]);
        var first=topLeft==null?null:PocketVertex(start,topLeft[0],m,tol);
        if(root!=p && (start.Entity==null || !AdjacentFaces(start.Entity).Contains(root.Left.Wall)))
        {
            // 各级长边可能互相垂直。只接受同一外层入口面在当前截面上的实边端点。
            var datum=lines.Where(e=>Math.Abs(e.Start[u]-from[u])<=tol &&
                Math.Abs(e.End[u]-from[u])<=tol && AdjacentFaces(e.Entity).Contains(root.Left.Entry))
                .OrderBy(e=>Math.Abs(e.Start[w]-bottom[w])).FirstOrDefault();
            first=datum.Entity==null?null:PocketVertex(datum,datum.Start,m,tol);
        }
        var last=PocketVertex(p.Left.Blend==null?wideLeft:lower,bottom,m,tol);
        bool changed=false;
        bool Chain(bool horizontal,double a,double b)=>pocketReadings.TryGetValue(g.View,out var known) &&
            Rules.ProfilePath(a,b,g.Scale,known.Spans.Where(t=>t.Horizontal==horizontal).Select(t=>(t.Start,t.End)));
        if(!proof.Depth && !(write && proof.DepthChain) && PocketDistance(g,first,last,h,from[u],bottom[u],pitch.First+pitch.Step,write))
            changed=proof.Depth=true;
        if(!proof.Depth) proof.DepthChain|=Chain(h,from[u],bottom[u]);
        if(p.Tee)
        {
            if(!proof.Opening && !(write && proof.OpeningChain) && PocketDistance(g,left.Entity,right.Entity,!h,l[0][w],r[0][w],pitch.First,write))
                changed=proof.Opening=true;
            if(!proof.Wide && !(write && proof.WideChain) && PocketDistance(g,wideLeft.Entity,wideRight.Entity,!h,l[2][w],r[2][w],-pitch.First,write))
                changed=proof.Wide=true;
            if(!proof.Shoulder && !(write && proof.ShoulderChain) && PocketDistance(g,PocketVertex(left,l[0],m,tol),PocketVertex(left,l[1],m,tol),
                h,l[0][u],l[1][u],pitch.First,write)) changed=proof.Shoulder=true;
            if(!proof.Opening) proof.OpeningChain|=Chain(!h,l[0][w],r[0][w]);
            if(!proof.Wide) proof.WideChain|=Chain(!h,l[2][w],r[2][w]);
            if(!proof.Shoulder) proof.ShoulderChain|=Chain(h,l[0][u],l[1][u]);
        }
        if(p.Taper)
        {
            if(p.Left.Blend!=null || p.Right.Blend!=null) return changed;
            var angle=Math.Atan2(Math.Abs(bottom[u]-l[0][u]),Math.Abs(bottom[w]-l[0][w]));
            var dims=audit?.Dimensions(v)??Dimensions(v).ToArray();
            bool Linked(IDisplayDimension d)
            {
                var refs=SheetRefs(d);
                if(!refs.Contains(left.Entity)) return false;
                var expected=lower.Entity!=null && refs.Contains(lower.Entity)?angle:
                    refs.Contains(right.Entity)?Math.Abs(Math.Atan2(l[1][w]-l[0][w],Math.Abs(l[1][u]-l[0][u]))-
                        Math.Atan2(r[1][w]-r[0][w],Math.Abs(r[1][u]-r[0][u]))):double.NaN;
                var value=audit?.Value(d)??ReadValue(d);
                return (EquivalentValue(value,expected) || EquivalentValue(value,Math.PI-expected)) &&
                    !ReferenceOnly(d,audit) && (audit==null || Qualified(v,d));
            }
            if(Math.Abs((bottom[w]-l[0][w])+(other[w]-r[0][w]))>tol) return changed;
            proof.Angle|=dims.Any(d=>d.Type2==(int)swDimensionType_e.swAngularDimension && Linked(d));
            // 仅使用斜面所属特征中明确给出的设计角度。量棒直径、中心距及控制截面不从几何反推。
            var owner=p.Left.Wall.GetFeature() as IFeature;
            if(!proof.Angle && write && lower.Entity!=null && owner!=null &&
                Math.Abs(bottom[w]-l[0][w])>tol && PocketDesignValue(p.Parent.View,owner,angle,true,p.Left.Wall,p.Left.Floor))
            {
                var x=h?bottom[0]:g.Bounds.Left-pitch.First;
                var y=h?g.Bounds.Top+pitch.First:bottom[1];
                if(CanPlace(x,y) && TryCreate(g,left.Entity,lower.Entity,angle,swDimensionType_e.swAngularDimension,
                    ()=>document.AddDimension2(x,y,0) as IDisplayDimension,verify:Linked))
                    changed=proof.Angle=true;
            }
            if(!proof.Control && owner!=null && PocketDesignValue(p.Parent.View,owner,p.Bottom/p.Parent.Scale,false,p.Left.Root,p.Right.Root) &&
                (proof.Control=PocketDistance(g,PocketVertex(wideLeft,bottom,m,tol),
                PocketVertex(wideRight,r.Last(),m,tol),!h,bottom[w],r.Last()[w],-pitch.First,
                write,false))) changed=true;
        }
        return changed;
    }

    private bool PocketDesignValue(IView view,IFeature owner,double value,bool angular,object first,object second)
    {
        if(view.ReferencedDocument is not IModelDoc2 model) return false;
        var config=view.ReferencedConfiguration;
        var identified=DrawingFeatureEvidence.Identify(view,owner,out var feature);
        var a=identified && audit!=null ? AttachedId(model,first) : null;
        var b=identified && audit!=null ? AttachedId(model,second) : null;
        var key=(feature,angular,a,b);
        if(a!=null && b!=null && audit.Features.DesignValues.TryGetValue(key,out var previous))
            return previous.Any(n=>EquivalentValue(n,value));
        if(audit?.IsReopenedDraft==true) return false;
        var values=new List<double>();
        var remaining=EntityLimit;
        for(var d=owner.GetFirstDisplayDimension() as IDisplayDimension;d!=null;d=owner.GetNextDisplayDimension(d) as IDisplayDimension)
        {
            stop.ThrowIfCancellationRequested();
            if(--remaining<0) return false;
            var kind=(swDimensionType_e)d.Type2;
            if(angular?kind!=swDimensionType_e.swAngularDimension:
                kind is not (swDimensionType_e.swLinearDimension or swDimensionType_e.swHorLinearDimension or swDimensionType_e.swVertLinearDimension)) continue;
            if(d.GetOverride() || d.GetAnnotation() is not IAnnotation annotation ||
                annotation.GetAttachedEntities3() is not object[] refs) continue;
            bool Has(object target)=>refs.Contains(target) || target is IFace2 face &&
                refs.OfType<IEdge>().Any(e=>AdjacentFaces(e).Contains(face));
            if(!Has(first) || !Has(second)) continue;
            var reading=DrawingFeatureEvidence.Value(DrawingFeatureEvidence.Parameter(model,owner,d),config);
            if(audit==null && EquivalentValue(reading,value)) return true;
            if(!double.IsNaN(reading)) values.Add(reading);
        }
        if(a!=null && b!=null) audit.Features.DesignValues[key]=values.ToArray();
        return values.Any(n=>EquivalentValue(n,value));
    }

    // PK04、11、13、15、16。封闭口的长宽、对称轴、圆角及定位由 D230 共用检查处理。
    private void PocketPlanSize(Pocket p,PocketProof proof,string key,bool create,List<string> findings)
    {
        var g=p.Parent;
        var a=g.Lines.First(e=>Equals(e.Entity,p.Left.Lip));
        var b=g.Lines.First(e=>Equals(e.Entity,p.Right.Lip));
        var body=g.Bounds.Inset(g.Border);
        void Check(string item,bool ok)
        {
            audit?.Coverage.Set(key+item,ok?true:null);
            if(!ok) findings.Add(key+item+"未核实，请检查实际起止边和定位基准。");
        }
        void Locate(int i,object start,object end,double lo,double hi)
        {
            bool h=i==0;
            var mid=h?body.X:body.Y;
            if(DesignOrigin(g)==null && Rules.DatumStation((lo+hi)/2,mid,g.Scale) && MirrorProfile(g,body,!h) &&
                (HasFullAxis(g.View,!h,mid) || create && InsertFullViewCenterline(g,!h,mid) && HasFullAxis(g.View,!h,mid))) return;
            var name=h?"横向定位":"纵向定位";
            if(LocationOrigin(g,h,null) is not Anchor basis) { Check(name,false); return; }
            var zero=Coordinate(basis,h);
            if(Rules.DatumStation(lo,zero,g.Scale) || Rules.DatumStation(hi,zero,g.Scale)) return;
            if(PocketDistance(g,basis.Entity,start,h,zero,lo,pitch.First,false,true) ||
                PocketDistance(g,basis.Entity,end,h,zero,hi,pitch.First,false,true)) return;
            bool near=Math.Abs(zero-lo)<Math.Abs(zero-hi);
            Check(name,PocketDistance(g,basis.Entity,near?start:end,h,zero,near?lo:hi,pitch.First+pitch.Step,
                create && basis.Axis==null && basis.Entity is IEdge or IVertex && !Dimensions(g.View).Any(IsOrdinate),true));
        }
        var lo=p.Left.Path[0][p.Cross];
        var hi=p.Right.Path[0][p.Cross];
        var owner=p.Left.Wall.GetFeature() as IFeature;
        var controlled=p.Taper && owner!=null && PocketDesignValue(g.View,owner,p.Opening/g.Scale,false,p.Left.Lip,p.Right.Lip);
        proof.Opening=PocketDistance(g,a.Entity,b.Entity,p.Cross==0,lo,hi,pitch.First,
            create && (controlled || (p.Boss || p.Seal) && !p.Taper),!p.Tee && !p.Taper);
        if(p.Taper && proof.Opening && controlled) proof.Control=true;
        if(!p.Tee && !p.Taper && !p.Boss && !p.Seal) return;
        if(p.Boss && !p.Taper) Check("凸台全宽",proof.Opening);
        Locate(p.Cross,a.Entity,b.Entity,lo,hi);
        int j=p.Along;
        var first=a.Start[j]<a.End[j]?a.Start:a.End;
        var last=ReferenceEquals(first,a.Start)?a.End:a.Start;
        bool Rounded(double[] x)=>g.Arcs.Any(r=>ProjectedEdge.SamePoint(r.Start,x) || ProjectedEdge.SamePoint(r.End,x));
        if(Math.Abs(first[j]-Math.Min(b.Start[j],b.End[j]))>p.Tol ||
            Math.Abs(last[j]-Math.Max(b.Start[j],b.End[j]))>p.Tol || Rounded(first) || Rounded(last))
        {
            Check("完整长度及端部定位",false);
            return;
        }
        var from=PocketVertex(a,first,p.Matrix,p.Tol);
        var to=PocketVertex(a,last,p.Matrix,p.Tol);
        var full=Rules.DatumStation(first[j],j==0?body.Left:body.Bottom,g.Scale) &&
            Rules.DatumStation(last[j],j==0?body.Right:body.Top,g.Scale);
        if(!full)
        {
            Check("全长",PocketDistance(g,from,to,j==0,first[j],last[j],-pitch.First,
                create && !Dimensions(g.View).Any(IsOrdinate),true));
            Locate(j,from,to,first[j],last[j]);
        }
    }

    private (string Name,double Value,bool Gauge)[] PocketControls(IView view,IFeature owner)
    {
        var identified=DrawingFeatureEvidence.Identify(view,owner,out var feature);
        if(identified && audit!=null && audit.Features.Controls.TryGetValue(feature,out var saved)) return saved;
        if(audit?.IsReopenedDraft==true || view.ReferencedDocument is not IModelDoc2 model) return null;
        var config=view.ReferencedConfiguration;
        var controls=new List<(string,double,bool)>();
        var remaining=EntityLimit;
        for(var d=owner.GetFirstDisplayDimension() as IDisplayDimension;d!=null;d=owner.GetNextDisplayDimension(d) as IDisplayDimension)
        {
            stop.ThrowIfCancellationRequested();
            if(--remaining<0) return null;
            // 普通尺寸无需解析参数。只有明确的检测项才在当前模型的指定配置中读值。
            var text=d.GetNameForSelection()+" "+d.GetText(TextPrefix)+" "+d.GetText(TextSuffix);
            var gauge=System.Text.RegularExpressions.Regex.IsMatch(text,"量棒|跨棒|测棒|量针|跨针");
            if(!gauge && !text.Contains("壁厚")) continue;
            var parameter=DrawingFeatureEvidence.Parameter(model,owner,d);
            var name=parameter?.FullName;
            var value=DrawingFeatureEvidence.Value(parameter,config);
            if(string.IsNullOrWhiteSpace(name) || double.IsNaN(value)) return null;
            controls.Add((name,value,gauge));
        }
        var result=controls.ToArray();
        if(identified && audit!=null) audit.Features.Controls[feature]=result;
        return result;
    }

    private void PocketRequirements(Pocket p,IView[] views,string key,List<string> findings)
    {
        var g=p.Parent;
        // PK17 沿用孔组、坐标链和孔表。孔口必须实际属于本级加工平面。
        var holes=p.Boss?Array.Empty<Anchor>():g.Circles.Where(c=>Equals(g.OpeningFor(c).Face,p.Left.Floor) &&
            g.OpeningFor(c).Wall!=null).ToArray();
        if(!p.Boss && holes.Length>0)
        {
            if(audit==null)
            {
                AddMissingThreadLocations(g,holes,findings,"型腔内孔");
                pocketReadings.Remove(g.View);
            }
            else foreach(var hole in holes)
            {
                var id=key+"腔底孔 "+Millimetres(hole.X)+" / "+Millimetres(hole.Y);
                var wall=g.OpeningFor(hole).Wall;
                var tied=views.Any(v=>audit.Dimensions(v).Any(d=>Qualified(v,d) &&
                    (audit.Callout(d) || d.Type2==(int)swDimensionType_e.swDiameterDimension) &&
                    SheetRefs(d).Any(e=>Equals(e,hole.Entity) || Equals(e,wall) ||
                        e is IEdge edge && AdjacentFaces(edge).Contains(wall) && AdjacentFaces(edge).Contains(p.Left.Floor))));
                audit.Coverage.Set(id+"入口及规格引用",tied?true:null);
                if(!tied) findings.Add(id+" · PK17 请核对孔规格、定位和实际加工起始面。");
            }
        }
        // PK07、18 只保护明确存在的检测及余壁控制，不以几何差值自行增加要求。
        foreach(var owner in new[]{p.Left.Wall,p.Right.Wall,p.Left.Floor}.Select(f=>f.GetFeature()).OfType<IFeature>().Distinct())
        {
            var controls=PocketControls(g.View,owner);
            if(controls==null)
            {
                audit?.Coverage.Set(key+"检测及余壁控制",null);
                findings.Add(key+"PK07、18 未能核实当前配置下的独立检测及余壁控制。");
                continue;
            }
            foreach(var (name,value,gauge) in controls)
            {
                bool shown=views.Any(v=> (audit?.Dimensions(v)??Dimensions(v).ToArray()).Any(t=>
                    (audit==null?t.GetNameForSelection():audit.ModelParameterName(t))==name &&
                    (audit==null?SheetRefs(t).Length>0:Qualified(v,t)) &&
                    EquivalentValue(audit==null?ReadValue(t):audit.Value(t),value)));
                var tag=key+(gauge?"量棒检测":"独立壁厚")+" · "+name;
                audit?.Coverage.Set(tag,shown?true:null);
                if(!shown) findings.Add(tag+" 请保留原模型的独立控制尺寸。");
            }
        }
    }

    private void ReviewPockets(ViewGeometry[] views,List<string> findings,IView[] saved=null)
    {
        bool create=saved==null && audit==null;
        var known=views.GroupBy(g=>g.View).ToDictionary(t=>t.Key,t=>t.First());
        var candidates=saved;
        var roundedViews=new Dictionary<IView,ViewGeometry>();
        pocketReadings.Clear();
        foreach(var parent in views)
        try
        {
            foreach(var p in PocketPlans(parent).ToArray())
            {
                stop.ThrowIfCancellationRequested();
                var mouth=p.Cut();
                var kind=p.Seal?"SL03 端面密封槽":"PK20 "+p.Kind;
                var key=parent.View.GetName2()+" · "+kind+"（"+Millimetres(mouth.X)+"，"+Millimetres(mouth.Y)+"） · ";
                if(p.Ambiguous || p.Outer?.Ambiguous==true)
                {
                    findings.Add(key+"无法唯一确定多级加工起始面，请核对。");
                    audit?.Coverage.Set(key+"加工入口",null);
                    continue;
                }
                var proof=new PocketProof{RootL=p.Left.Blend==null,RootR=p.Right.Blend==null};
                candidates??=SheetModelViews((IDrawingDoc)document).ToArray();
                var source=parent.View.ReferencedDocument;
                var config=parent.View.ReferencedConfiguration;
                var related=candidates.Where(v=>!DrawingSheetLayout.Isometric(v) &&
                    ReferenceEquals(v.ReferencedDocument,source) && v.ReferencedConfiguration==config).ToArray();
                PocketRequirements(p,related,key,findings);
                PocketPlanSize(p,proof,key,create,findings);
                var sides=new List<ViewGeometry>();
                foreach(var v in related)
                {
                    if(v==parent.View || !AxialProjection(v,mouth.Axis,out _,out _) ||
                        v.ModelToViewTransform?.ArrayData is not double[] m ||
                        !Rules.TrueShape(p.Matrix[p.Along]*m[2]+p.Matrix[p.Along+3]*m[5]+p.Matrix[p.Along+6]*m[8])) continue;
                    if(!known.TryGetValue(v,out var g))
                    {
                        if(!views.Any(t=>t.View==v) && v.GetSection()==null && v.GetBreakOutSectionCount()==0) continue;
                        known[v]=g=ReadGeometry(v,true,partCoordinates:true);
                    }
                    sides.Add(g);
                    MeasurePocket(p,g,mouth,proof,false,findings);
                    if(proof.Seen && g.Arcs.Count!=0 && (p.Left.Blend!=null || p.Right.Blend!=null))
                        roundedViews[v]=g;
                }
                if(create && !proof.Done(p))
                {
                    foreach(var g in sides.OrderByDescending(t=>t.View.GetSection()!=null))
                    {
                        MeasurePocket(p,g,mouth,proof,true,findings);
                        if(proof.Done(p)) break;
                    }
                    if(!proof.Done(p) && !proof.Section && (!proof.Seen || p.Tee || p.Taper || p.Seal) &&
                        sectionEvidence.Count<Rules.NormalSectionCount)
                    {
                        bool Measure(ViewGeometry g)
                        {
                            pocketReadings.Remove(g.View);
                            var trial=proof.Copy();
                            var added=MeasurePocket(p,g,mouth,trial,true,findings);
                            if(!trial.Section || !added && !trial.Done(p)) return false;
                            if(g.Arcs.Count!=0 && (p.Left.Blend!=null || p.Right.Blend!=null)) roundedViews[g.View]=g;
                            proof=trial;
                            return true;
                        }
                        var target=p.Point((p.Left.Path[0][p.Cross]+p.Right.Path[0][p.Cross])/2,p.Base);
                        if(p.Boss || p.Outer!=null || !TryInPlace(parent,mouth,target,sides,Measure))
                        {
                            var width=mouth.Diameter*parent.Scale;
                            var center=p.Along==0?mouth.Y:mouth.X;
                            var range=new Rules.CutRange(p.Along==0,center-width/2,center+width/2,1,2);
                            pocketCuts.Add(mouth.Axis);
                            TryPartialSection(parent,mouth,Measure,range);
                        }
                        candidates=null;
                        known.Clear();
                        pocketReadings.Clear();
                    }
                }
                void Check(string label,bool ok,bool missing=false)
                {
                    audit?.Coverage.Set(key+label,ok?true:missing?false:null);
                    if(!ok) findings.Add(key+label+"未核实，请检查剖面和实体关联。");
                }
                // 仅本级型腔关联壁或底面所属尺寸可构成替代表达。
                var walls=new object[]{p.Left.Wall,p.Right.Wall,p.Left.Floor,p.Left.Root,p.Right.Root,p.Left.Lip,p.Right.Lip};
                bool Absent(double value)=>audit!=null && proof.Seen && related.Length>0 &&
                    !related.Any(v=>audit.Dimensions(v).Any(d=>RelatedAttachment(d,walls) &&
                        (IsOrdinate(d) || audit.Callout(d) || EquivalentValue(Math.Abs(audit.Value(d)),value))));
                Check((p.Boss?"凸台高度 ":"加工深度 ")+Millimetres(p.Depth),proof.Depth,
                    !proof.Depth && !proof.DepthChain && Absent(p.Depth));
                if(p.Tee || p.Taper || p.Seal) Check("垂直槽长剖面",proof.Section);
                if(p.Seal && !p.Tee) Check("槽口宽",proof.Opening,!proof.Opening && Absent(p.Opening/parent.Scale));
                if(p.Tee)
                {
                    Check("槽口宽",proof.Opening,!proof.Opening && !proof.OpeningChain && Absent(p.Opening/parent.Scale));
                    Check("底部宽",proof.Wide,!proof.Wide && !proof.WideChain && Absent(p.Bottom/parent.Scale));
                    Check("台肩高度",proof.Shoulder,!proof.Shoulder && !proof.ShoulderChain && Absent((p.Level-p.Left.Path[1][2])/parent.Scale));
                }
                if(p.Taper)
                {
                    Check("设计角度和斜度方向",proof.Angle);
                    Check("设计控制宽度和测量截面",proof.Control);
                }
                Check("根部圆角轮廓",proof.RootL && proof.RootR);
            }
        }
        catch(COMException ex) when(!Rules.IsDraftDisconnect(ex.ErrorCode))
        {
            RecordNativeAnnotation("槽及型腔",parent.View,ex);
            findings.Add(parent.View.GetName2()+" · PK20 槽壁、槽底或台肩引用读取不完整，请核对。");
            audit?.Coverage.Set(parent.View.GetName2()+" · PK20 型腔实体引用",null);
        }
        pocketReadings.Clear();
        if(roundedViews.Count>0)
        {
            ReviewFilletQuantity(views.Where(g=>!roundedViews.ContainsKey(g.View)).Concat(roundedViews.Values).ToArray(),findings);
            if(create) addedProfileRadius=false;
        }
    }
}
