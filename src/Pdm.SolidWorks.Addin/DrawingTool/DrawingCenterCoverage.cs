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
    private sealed partial class ViewGeometry
    {
        // 合并螺纹组仅供中心线选排，不能作为额外的孔口编号组。
        internal readonly List<Anchor[]> TapCenterRows=new();
    }

    private static bool UsableMark(ICenterMark mark) =>
        mark.GetAnnotation() is IAnnotation a && a.Visible!=(int)swAnnotationVisibilityState_e.swAnnotationHidden &&
        !a.IsDangling() && !mark.HasDetachCenterMark();

    // D261 所有成员必须由同一个变换落在本视图孔心，不能逐点挑选不同坐标系。
    private int[] MarkStations(ViewGeometry g,ICenterMark mark,List<Anchor> targets,double tolerance)
    {
        int n=mark.GroupCount;
        if(n<1) return Array.Empty<int>();
        var raw=Enumerable.Range(0,n).Where(i=>n==1 || !mark.IsDeleted(i) && !mark.IsDetached(i))
            .Select(i=>mark.GetPosition(i) as double[]).ToArray();
        if(raw.Any(p=>p==null || p.Length<2)) return Array.Empty<int>();
        int[] best=Array.Empty<int>();
        int count=0;
        bool Read(Func<double[],double[]> transform)
        {
            var found=new List<int>();
            foreach(var p in raw)
            {
                var q=transform(p);
                if(q==null || q.Length<2) continue;
                int i=targets.FindIndex(t=>Math.Abs(t.X-q[0])<=tolerance && Math.Abs(t.Y-q[1])<=tolerance);
                if(i>=0) found.Add(i);
            }
            if(found.Count>count){best=found.ToArray();count=found.Count;}
            return count==n;
        }
        if(Read(p=>p)) return best;
        var pos=g.View.Position as double[];
        if(pos?.Length>=2 && Read(p=>new[]{pos[0]+p[0]*g.Scale,pos[1]+p[1]*g.Scale})) return best;
        if(raw.All(p=>p.Length>=3) && g.View.ModelToViewTransform is MathTransform t &&
            Read(p=>Project(p,null,t))) return best;
        if(pos?.Length>=2 && n>1)
        {
            if(Read(p=>new[]{pos[0]-p[1]*g.Scale,pos[1]+p[0]*g.Scale})) return best;
            if(Read(p=>new[]{pos[0]+p[1]*g.Scale,pos[1]-p[0]*g.Scale})) return best;
            Read(p=>new[]{pos[0]-p[0]*g.Scale,pos[1]-p[1]*g.Scale});
        }
        return best;
    }

    // 仅复用 H72 等规则核实的同加工组，不由孔径或阵列节距猜测加工要求。
    private IEnumerable<int[]> CenterRows(ViewGeometry g,List<Anchor> targets,double tol)
    {
        var groups=new List<Anchor[]>();
        if(markGroups.TryGetValue(g.View,out var recorded)) groups.AddRange(recorded.Select(row=>row.Holes));
        groups.AddRange(g.ConfirmedShoulders);
        groups.AddRange(g.TapCenterRows);
        foreach(var holes in groups.Where(h=>h.Length>=2))
        {
            var ids=holes.Select(h=>targets.FindIndex(t=>Math.Abs(h.X-t.X)<=tol && Math.Abs(h.Y-t.Y)<=tol))
                .Distinct().ToArray();
            if(ids.Length<2 || ids.Contains(-1) || holes.Any(h=>!EquivalentValue(h.Diameter,holes[0].Diameter))) continue;
            if(holes.Length>=3 && BoltPattern(g,holes,out _,out _)) continue;
            var first=targets[ids[0]];
            var far=ids.OrderByDescending(i=>Math.Abs(targets[i].X-first.X)+Math.Abs(targets[i].Y-first.Y)).First();
            var dx=targets[far].X-first.X;
            var dy=targets[far].Y-first.Y;
            var length=Math.Sqrt(dx*dx+dy*dy);
            if(length<=tol) continue;
            // 两个斜向孔不足以单独证明阵列方向。三孔及以上可以按实际斜排检查。
            if(ids.Length>=3 && ids.All(i=>Math.Abs((targets[i].X-first.X)*dy-(targets[i].Y-first.Y)*dx)<=tol*length))
            {
                yield return ids.OrderBy(i=>targets[i].X*dx+targets[i].Y*dy).ToArray();
                continue;
            }
            foreach(bool h in new[]{true,false})
            {
                var rest=ids.OrderBy(i=>Coordinate(targets[i],!h)).ToArray();
                for(int a=0,b;a<rest.Length;a=b)
                {
                    b=a+1;
                    while(b<rest.Length && Coordinate(targets[rest[b]],!h)-Coordinate(targets[rest[a]],!h)<=tol) b++;
                    if(b-a>=2) yield return rest.Skip(a).Take(b-a).OrderBy(i=>Coordinate(targets[i],h)).ToArray();
                }
            }
        }
    }

    private void ReviewCenterMarks(ViewGeometry g,List<string> findings)
    {
        if(!(g.Scale>0) || DrawingSheetLayout.Isometric(g.View)) return;
        try { ReviewCentersCore(g,findings); }
        catch(COMException error)
        {
            RecordNativeAnnotation("孔中心标记核对",g.View,error);
            findings.Add(g.View.GetName2()+" · D261 中心标记关联未能完整读取，请核对孔心及连接线。");
        }
    }

    private void ReviewCentersCore(ViewGeometry g,List<string> findings)
    {
        if(audit!=null) AddSlotCenters(g,findings);
        var tol=Rules.StationTolerance*g.Scale;
        var targets=new List<Anchor>();
        void Add(Anchor a)
        {
            if(!targets.Any(t=>Math.Abs(t.X-a.X)<=tol && Math.Abs(t.Y-a.Y)<=tol)) targets.Add(a);
        }
        foreach(var hole in g.Circles.OrderByDescending(c=>c.Diameter))
            if(g.InternalCircle(hole)) Add(hole);
        foreach(var slot in TrueSlots(g))
        {
            Add(new Anchor(slot.First.Edge,slot.First.Center[0],slot.First.Center[1]));
            Add(new Anchor(slot.Second.Edge,slot.Second.Center[0],slot.Second.Center[1]));
        }
        if(targets.Count==0) return;
        var tag=g.View.GetName2()+" · ";
        var hits=new int[targets.Count];
        var linked=new HashSet<int>();
        var linear=new List<int[]>();
        bool invalid=false,wrong=false;
        const int connect=(int)swCenterMarkConnectionLine_e.swCenterMark_ShowLinearConnectLines;
        void Register(ICenterMark mark)
        {
            if(mark.GetAnnotation() is not IAnnotation note || note.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden) return;
            if(note.IsDangling()) {invalid=true;return;}
            if(mark.HasDetachCenterMark())
            {
                invalid=true;
                if(mark.GroupCount<=1) return;
            }
            var ids=MarkStations(g,mark,targets,tol);
            foreach(var i in ids) hits[i]++;
            if(mark.Style==(int)swCenterMarkStyle_e.swCenterMark_CircularGroup)
                linked.UnionWith(ids);
            else if(mark.Style==(int)swCenterMarkStyle_e.swCenterMark_LinearGroup && (mark.ConnectionLines&connect)!=0)
            {
                if(ids.Length<mark.GroupCount || ids.Distinct().Count()!=ids.Length) wrong=true;
                if(ids.Length>=2) linear.Add(ids);
                linked.UnionWith(ids);
            }
        }
        void Read()
        {
            Array.Clear(hits,0,hits.Length);
            linear.Clear(); linked.Clear();
            foreach(var mark in CenterMarks(g.View)) Register(mark);
        }
        Read();
        bool ClearRow(int[] row)
        {
            // 同一直线上夹着其他孔组或槽端时，不能跨过它们连接。
            var a=targets[row[0]];
            var b=targets[row.Last()];
            var dx=b.X-a.X;
            var dy=b.Y-a.Y;
            var extent=dx*dx+dy*dy;
            var margin=tol*Math.Sqrt(extent);
            for(int i=0;i<targets.Count;i++)
            {
                var x=targets[i].X-a.X;
                var y=targets[i].Y-a.Y;
                var along=x*dx+y*dy;
                if(along>margin && along<extent-margin && Math.Abs(x*dy-y*dx)<=margin && !row.Contains(i))
                    return false;
            }
            return extent>tol*tol;
        }
        var rows=CenterRows(g,targets,tol).Where(ClearRow).OrderByDescending(r=>r.Length).ToArray();
        var used=new HashSet<int>();
        int separate=0;
        foreach(var row in rows)
        {
            if(row.Any(i=>used.Contains(i))) continue;
            used.UnionWith(row);
            if(row.Any(i=>linked.Contains(i)))
            {
                if(!row.All(i=>linked.Contains(i))) separate++;
                continue;
            }
            if(audit==null && !invalid && row.All(i=>hits[i]==0))
            {
                stop.ThrowIfCancellationRequested();
                document.ClearSelection2(true);
                try
                {
                    if(row.Select((id,index)=>g.View.SelectEntity(targets[id].Entity,index>0)).All(ok=>ok))
                    {
                        var mark=DrawingSheetLayout.PlaceNativeAnnotation(document,
                            ()=>((IDrawingDoc)document).InsertCenterMark3((int)swCenterMarkStyle_e.swCenterMark_LinearGroup,false,false));
                        if(mark!=null)
                        {
                            mark.UseDocDisplaySettings=true;
                            var members=MarkStations(g,mark,targets,tol);
                            if(mark.Style==(int)swCenterMarkStyle_e.swCenterMark_LinearGroup && members.Length==row.Length &&
                                members.Distinct().Count()==row.Length && members.All(row.Contains))
                                mark.ConnectionLines|=connect;
                            Register(mark);
                        }
                    }
                }
                catch(COMException error) { RecordNativeAnnotation("成排孔中心线",g.View,error);Read(); }
                finally { document.ClearSelection2(true); }
            }
            if(!row.All(i=>linked.Contains(i))) separate++;
        }
        if(audit==null)
        {
            bool changed=false;
            for(int i=0;i<hits.Length;i++)
            {
                if(hits[i]>0) continue;
                stop.ThrowIfCancellationRequested();
                changed|=InsertSingleMark(g.View,targets[i]);
            }
            if(changed) Read();
        }
        if(linear.Any(ids=>!rows.Any(row=>ids.All(row.Contains)))) wrong=true;
        int missing=hits.Count(n=>n==0),duplicates=hits.Count(n=>n>1);
        if(missing>0 || duplicates>0)
            findings.Add(tag+$"D261 共 {targets.Count} 处孔心，{missing} 处缺失或偏心，{duplicates} 处重复，请核对中心标记。");
        if(invalid) findings.Add(tag+"D261 检测到失联的中心标记，请核对原生引用。");
        if(separate>0) findings.Add(tag+$"D262 有 {separate} 排孔未核实连续中心线，请核对各孔标记及连接。");
        if(wrong) findings.Add(tag+"D262 中心线与已核实的加工组或孔心不一致，请核对跨组连接及偏心。");
    }
}
