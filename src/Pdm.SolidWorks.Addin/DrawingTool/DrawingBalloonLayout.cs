using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using Rules=Upton.Pdm.SolidWorks.Drawing.DrawingAnnotationRules;

namespace Upton.Pdm.SolidWorks.Drawing;

internal static partial class DrawingAssemblyAudit
{
    internal static bool SingleBomConfiguration(IBomFeature bom,string expected)
    {
        object visible=null;
        return bom.GetConfigurations(true,ref visible) is string[] configurations && configurations.Length==1 &&
            string.Equals(configurations[0],expected,StringComparison.OrdinalIgnoreCase);
    }

    internal static (double Width,double Height) VisibleTableSize(ITableAnnotation table)
    {
        int first=0,last=table.RowCount-1,headers=0;
        if(table is IHoleTableAnnotation)
        {
            int index=0,count=0,start=0,end=0;
            if(table.GetSplitInformation(ref index,ref count,ref start,ref end)==
                (int)swTableSplitDirection_e.swTableSplit_Horizontal && count>1 && start>=0 && end>=start && end<=last)
            {
                first=start;
                last=end;
                headers=Math.Max(1,table.GetHeaderCount());
            }
        }
        var width=Enumerable.Range(0,table.ColumnCount).Where(i=>!table.get_ColumnHidden(i)).Sum(i=>table.GetColumnWidth(i));
        bool bottom=headers>0 && table.GetHeaderStyle()==(int)swTableHeaderPosition_e.swTableHeader_Bottom;
        var rowCount=table.RowCount;
        var height=Enumerable.Range(0,rowCount).Where(i=>(i>=first && i<=last ||
            (bottom?i>=rowCount-headers:i<headers)) && !table.get_RowHidden(i)).Sum(i=>table.GetRowHeight(i));
        return (width,height);
    }

    internal static DrawingBounds BalloonTableBounds(ITableAnnotation table,IAnnotation a,double w,double h)
    {
        if(a.GetPosition() is not double[] p || p.Length<2 || !(w>0 && h>0)) return default;
        var type=(swBOMConfigurationAnchorType_e)table.AnchorType;
        var x=p[0]-(type is swBOMConfigurationAnchorType_e.swBOMConfigurationAnchor_TopRight or swBOMConfigurationAnchorType_e.swBOMConfigurationAnchor_BottomRight?w:0);
        var y=p[1]-(type is swBOMConfigurationAnchorType_e.swBOMConfigurationAnchor_TopRight or swBOMConfigurationAnchorType_e.swBOMConfigurationAnchor_TopLeft?h:0);
        return new DrawingBounds(x,y,x+w,y+h);
    }

    internal static IView BalloonTarget(IEnumerable<IView> views,IView iso,DrawingBounds frame,
        IEnumerable<DrawingDimensionLabel> labels,CancellationToken stop)
    {
        var choices=new List<(IView View,int Distinct,int Count,int Congestion,double Space)>();
        foreach(var view in views.Where(v=>v.GetSection()==null && v.GetDetail()==null && !v.IsCropped() && !v.IsBroken()))
        {
            var b=DrawingBounds.Read(view);
            if(!b.Valid) continue;
            var seen=new HashSet<(string,string)>();
            int visible=0;
            foreach(var c in Items<Component2>(view.GetVisibleComponents()))
            {
                stop.ThrowIfCancellationRequested();
                if(view.GetVisibleEntityCount2(c,(int)swViewEntityType_e.swViewEntityType_Edge)<=0) continue;
                var path=c.GetPathName();
                seen.Add((string.IsNullOrEmpty(path)?c.Name2:path,c.ReferencedConfiguration));
                visible++;
            }
            var band=b.Inset(-Rules.StationReadSpace);
            var free=Math.Min(Math.Min(b.Left-frame.Left,frame.Right-b.Right),Math.Min(b.Bottom-frame.Bottom,frame.Top-b.Top));
            choices.Add((view,seen.Count,visible,labels.Count(d=>band.Intersects(d.Envelope,0)),free));
        }
        return choices.OrderByDescending(c=>c.Distinct).ThenBy(c=>c.Congestion).ThenByDescending(c=>c.Count)
            .ThenByDescending(c=>c.Space).ThenByDescending(c=>c.View==iso).Select(c=>c.View).FirstOrDefault();
    }

    private sealed class Bubble
    {
        internal IAnnotation Annotation;
        internal INote Note;
        internal IComponent2 Owner;
        internal string Number;
        internal double X,Y,Z,R,Tx,Ty;
        internal int Side;
        internal bool Vertical=>Side<2;
        internal double Along=>Vertical?Y:X;
        internal double Across=>Vertical?X:Y;
        internal double Target=>Vertical?Ty:Tx;
    }

    private static Bubble ReadBubble(INote note,IView view,DrawingBounds outline)
    {
        if(!outline.Valid || note.IsStackedBalloon() || note.GetAnnotation() is not IAnnotation a ||
            a.IsDangling() || a.GetPosition() is not double[] pos || pos.Length<3 || a.GetLeaderCount()!=1 ||
            a.GetLeaderPointsAtIndex(0) is not double[] pts || pts.Length<6 || pts.Length%3!=0) return null;
        var number=ItemNumber(note);
        var components=Items<IEntity>(a.GetAttachedEntities3()).Select(e=>Target(e,view)).Where(c=>c!=null).Distinct().ToArray();
        if(number.Length==0 || components.Length!=1) return null;
        var x=pos[0]; var y=pos[1];
        var outside=new[]{outline.Left-x,x-outline.Right,outline.Bottom-y,y-outline.Top};
        var side=Array.IndexOf(outside,outside.Max());
        var end=pts.Length-3;
        double D(int i)=>Math.Abs(pts[i]-x)+Math.Abs(pts[i+1]-y);
        int tip=D(0)>D(end)?0:end;
        double h=note.GetHeight();
        if(!(h>0)) return null;
        double r=Math.Max(h,Rules.InkWidth(number,h)/2+h/2)+Rules.TextClearance;
        return new Bubble{Annotation=a,Note=note,Owner=components[0],Number=number,X=x,Y=y,Z=pos[2],
            Tx=pts[tip],Ty=pts[tip+1],R=r,Side=outside[side]<0?-1:side};
    }

    private static bool Cross(Bubble a,Bubble b)=>Rules.LeadersCross(a.Tx,a.Ty,a.X,a.Y,b.Tx,b.Ty,b.X,b.Y);

    private static void CheckPerimeter(IView view,INote[] notes,string label,List<string> findings)
    {
        var box=DrawingBounds.Read(view);
        var list=notes.Where(n=>!n.IsStackedBalloon()).Select(n=>ReadBubble(n,view,box)).ToArray();
        if(list.Any(b=>b==null)) findings.Add(label+" · AS22 部分序号无法核实代表组件或引线落点。");
        var items=list.Where(b=>b!=null).ToArray();
        if(items.Any(b=>b.Side<0)) findings.Add(label+" · AS21 请将图内序号移至轮廓外围。");
        foreach(var side in items.Where(b=>b.Side>=0).GroupBy(b=>b.Side))
        {
            var ordered=side.OrderBy(b=>b.Along).ToArray();
            var gaps=ordered.Skip(1).Zip(ordered,(a,b)=>a.Along-b.Along-a.R-b.R).ToArray();
            if(side.Max(b=>b.Across)-side.Min(b=>b.Across)>Rules.AlignmentTolerance ||
                gaps.Length>0 && (gaps.Min()<0 || gaps.Max()-gaps.Min()>Rules.TextClearance))
                findings.Add(label+" · AS21 请核对同侧序号的对齐和净距 · "+string.Join("、",ordered.Select(b=>b.Number)));
        }
        if(items.Any(a=>items.Any(b=>a!=b && Cross(a,b))))
            findings.Add(label+" · AS24 序号引线疑似交叉，请核对组件和引线实际折点。");
    }

    // 仅处理本次原生自动编号生成的单引线。磁力线同时移动其他序号时，须整组读回。
    internal static void AlignNewBalloons(IModelDoc2 document,IView view,DrawingBounds frame,IView[] views,
        DrawingBounds[] reserved,DrawingBounds title,ITableAnnotation table,IEnumerable<DrawingDimensionLabel> labels,
        double step,List<string> findings,CancellationToken stop)
    {
        if(table?.GetAnnotation() is not IAnnotation a) return;
        var size=VisibleTableSize(table);
        var tableBox=BalloonTableBounds(table,a,size.Width,size.Height);
        var box=DrawingBounds.Read(view);
        var notes=VisibleBalloons(Items<INote>(view.GetNotes())).ToArray();
        var items=notes.Select(n=>ReadBubble(n,view,box)).ToArray();
        if(!tableBox.Valid || items.Length<2 || items.Any(b=>b==null || b.Side<0)) return;
        var blocked=views.Select(DrawingBounds.Read).Concat(reserved).Concat(new[]{title,tableBox}).Where(b=>b.Valid).ToArray();
        var plan=new Dictionary<Bubble,(double X,double Y)>();
        foreach(var side in items.GroupBy(b=>b.Side))
        {
            var ordered=side.OrderBy(b=>b.Target).ThenBy(b=>b.Along).ToArray();
            if(ordered.Length==1) continue;
            var head=ordered[0];
            var across=side.Average(b=>b.Across);
            var start=head.Vertical?box.Bottom:box.Left;
            var length=head.Vertical?box.Height:box.Width;
            var gap=Math.Max(step,(length-2*side.Sum(b=>b.R))/(ordered.Length-1));
            var next=start+(length-2*side.Sum(b=>b.R)-gap*(ordered.Length-1))/2;
            foreach(var b in ordered)
            {
                next+=b.R;
                plan[b]=head.Vertical?(across,next):(next,across);
                next+=gap+b.R;
            }
        }
        if(plan.Count==0) return;
        bool Clear(Bubble[] state)
        {
            foreach(var b in state)
            {
                var extent=new DrawingBounds(b.X-b.R,b.Y-b.R,b.X+b.R,b.Y+b.R);
                if(!frame.Contains(extent,0) || blocked.Any(o=>o.Intersects(extent,0)) ||
                    labels.Any(l=>l.RouteInterference(b.Tx,b.Ty,b.X,b.Y,extent)>0) ||
                    state.Any(c=>c!=b && (Math.Abs(b.X-c.X)<b.R+c.R && Math.Abs(b.Y-c.Y)<b.R+c.R || Cross(b,c)))) return false;
            }
            return true;
        }
        var candidate=items.Select(b=>plan.TryGetValue(b,out var p)?
            new Bubble{X=p.X,Y=p.Y,Tx=b.Tx,Ty=b.Ty,R=b.R}:b).ToArray();
        if(!Clear(candidate)) { findings.Add("AS24 外围空间不足，已保留原生序号，请核对引线。"); return; }
        bool Matches(Bubble b,Bubble now)=>now!=null && now.Number==b.Number && SameInstance(b.Owner,now.Owner) &&
            Math.Abs(now.Tx-b.Tx)<=Rules.AlignmentTolerance && Math.Abs(now.Ty-b.Ty)<=Rules.AlignmentTolerance;
        bool done=false;
        try
        {
            foreach(var pair in plan)
            {
                stop.ThrowIfCancellationRequested();
                if(!pair.Key.Annotation.SetPosition2(pair.Value.X,pair.Value.Y,pair.Key.Z)) return;
            }
            DrawingSheetLayout.RefreshPlacement(document);
            var actual=notes.Select(n=>ReadBubble(n,view,box)).ToArray();
            done=items.Zip(actual,Matches).All(ok=>ok) && Clear(actual);
        }
        finally
        {
            if(!done)
            {
                foreach(var b in items) b.Annotation.SetPosition2(b.X,b.Y,b.Z);
                DrawingSheetLayout.RefreshPlacement(document);
                if(items.Any(b=>!Matches(b,ReadBubble(b.Note,view,box))))
                    throw new DrawingToolException("AS22 序号调整后未能核实原组件关联，本件未提交。");
                findings.Add("AS24 序号调整未通过净空或关联核对，已保留原组件引用，请复核位置。");
            }
        }
    }
}
