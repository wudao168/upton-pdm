using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using Rules=Upton.Pdm.SolidWorks.Drawing.DrawingAnnotationRules;

namespace Upton.Pdm.SolidWorks.Drawing;

internal static partial class DrawingSheetLayout
{
    // 格式图框不一定带有标题栏特征。仅采信有效的分区边距，缺项仍用企业模板安全区。
    internal static DrawingBounds Frame(ISheet sheet,INote[] notes,double width,double height,
        IView sheetView,out DrawingBounds[] reserved,List<string> findings,IView verifiedTableView=null)
    {
        var occupied=new List<DrawingBounds>();
        double l=width*.095,r=width*.965,b=height*.08,t=height*.91;
        if(sheet!=null)
        try
        {
            double Margin(swZoneMargin_e side,double span,double fallback)
            {
                var margin=sheet.GetZoneMargin((int)side);
                return margin>0 && margin<span*.25 ? Math.Max(fallback,margin+Rules.LayoutFrameGap) : fallback;
            }
            l=Margin(swZoneMargin_e.swZoneLeftMargin,width,l);
            r=width-Margin(swZoneMargin_e.swZoneRightMargin,width,width-r);
            b=Margin(swZoneMargin_e.swZoneBottomMargin,height,b);
            t=height-Margin(swZoneMargin_e.swZoneTopMargin,height,height-t);
        }
        catch(COMException e) { PluginDiagnosticLog.Record("工程图分区边距",e.ToString()); }
        foreach(var note in notes)
        {
            var box=DrawingDimensioner.SectionLabelBox(note);
            if(!box.Valid || box.Left<0 || box.Right>width || box.Top>height) continue;
            occupied.Add(box);
            if(box.Right<width*.18 && box.Height>box.Width*2) l=Math.Max(l,box.Right+Rules.LayoutFrameGap);
            if(box.Bottom>height*.79 && box.Right>width*.65) t=Math.Min(t,box.Bottom-Rules.LayoutFrameGap);
        }
        // BL43 只有图页自身的说明和表格是固定障碍。随投影移动的文字由各视图核对。
        try
        {
            if(sheetView?.GetTableAnnotations() is object[] tables)
            foreach(var table in tables.OfType<ITableAnnotation>())
            {
                // 个别版本同时从图页和所属视图返回同一张孔表。逐栏复核时只排除该表本身。
                if(verifiedTableView!=null && table is IHoleTableAnnotation piece &&
                    Equals(piece.HoleTable,verifiedTableView.GetFirstDatumOrigin()?.Table)) continue;
                var a=table.GetAnnotation();
                if(a==null || a.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden) continue;
                if(a.GetPosition() is not double[] pos || pos.Length<2)
                {
                    findings.Add("BL43 未能核实图页表格位置，请复核修订栏及说明区。");
                    continue;
                }
                var (w,h)=DrawingAssemblyAudit.VisibleTableSize(table);
                if(w>0 && h>0) occupied.Add(table is IHoleTableAnnotation?
                    DrawingAssemblyAudit.BalloonTableBounds(table,a,w,h):new DrawingBounds(pos[0],pos[1]-h,pos[0]+w,pos[1]));
            }
        }
        catch(COMException e)
        {
            PluginDiagnosticLog.Record("图页表格范围",e.ToString());
            findings.Add("BL43 未能核实图页表格范围，请复核修订栏及说明区。");
        }
        var frame=new DrawingBounds(l,b,r,t);
        reserved=occupied.Where(z=>z.Intersects(frame,0)).Distinct().ToArray();
        return frame;
    }

    private static (double L,double B,double R,double T)[] Obstacles(DrawingBounds[] reserved) =>
        reserved.Select(b=>(b.Left,b.Bottom,b.Right,b.Top)).ToArray();

    private static bool FreeOnSheet(DrawingBounds box,DrawingBounds frame,DrawingBounds title,
        DrawingBounds[] reserved,double tolerance=0) =>
        box.Valid && frame.Contains(box,tolerance) && (!title.Valid || !title.Intersects(box,-Rules.LayoutTitleGap+tolerance)) &&
        !reserved.Any(r=>r.Intersects(box,tolerance));

    private static double LayoutClearance(DrawingBounds a,DrawingBounds b) =>
        Math.Max(a.HorizontalClearance(b),a.VerticalClearance(b));

    internal static DrawingBounds Constrain(DrawingBounds area,DrawingBounds frame) =>
        !frame.Valid ? area : new DrawingBounds(Math.Max(area.Left,frame.Left),Math.Max(area.Bottom,frame.Bottom),
            Math.Min(area.Right,frame.Right),Math.Min(area.Top,frame.Top));

    // 仅调整本轮新建且没有从属视图的正投影。移动前后均检查实体和标注的实际净空。
    internal static IReadOnlyList<DrawingDimensionLabel> ClearProjectionLabels(IModelDoc2 doc,
        DrawingOrthographicViews family,IView[] views,IReadOnlyList<DrawingDimensionLabel> labels,
        double border,DrawingBounds frame,DrawingBounds title,DrawingBounds[] reserved)
    {
        if(family==null || !frame.Valid || !views.Contains(family.Front) || views.Length>3 ||
            views.Any(v=>v!=family.Front && v!=family.Top && v!=family.Side)) return labels;
        var boxes=views.ToDictionary(v=>v,v=>DrawingBounds.Read(v).Inset(border));
        if(boxes.Values.Any(b=>!b.Valid)) return labels;
        IEnumerable<DrawingBounds> Footprint(IView view)=>labels.Where(l=>l.View==view).Select(l=>l.Envelope)
            .Concat(new[]{boxes[view]}).Where(b=>b.Valid);
        void Move(IView child,bool x,int sign)
        {
            if(child==null || !boxes.ContainsKey(child) || !ParentAligned(child) || child.GetBaseView() as IView!=family.Front) return;
            var others=views.Where(v=>v!=child).SelectMany(Footprint).ToArray();
            double Space(DrawingBounds a,DrawingBounds b)=>Math.Max(a.HorizontalClearance(b),a.VerticalClearance(b));
            var current=Footprint(child).ToArray();
            double shift=0;
            foreach(var a in current)
            foreach(var b in others)
            {
                if(!Rules.LayoutGapTooSmall(Space(a,b))) continue;
                double gap=x ? (sign>0?a.Left-b.Right:b.Left-a.Right) : (sign>0?a.Bottom-b.Top:b.Bottom-a.Top);
                shift=Math.Max(shift,Rules.LayoutGapGoal-gap);
            }
            if(shift<=0 || views.Any(v=>v!=child && ReferenceEquals(v.GetBaseView(),child)) ||
                child.GetSection()!=null || child.GetDetail()!=null || child.GetNotes() is object[] notes && notes.Length>0 ||
                child.Position is not double[] original || original.Length<2) return;
            bool Free(DrawingBounds box)=>FreeOnSheet(box,frame,title,reserved) &&
                !others.Any(o=>Rules.LayoutGapTooSmall(Space(box,o)));
            double dx=x?sign*shift:0,dy=x?0:sign*shift;
            if(!current.All(b=>Free(b.Offset(dx,dy)))) return;
            var accepted=false;
            try
            {
                child.Position=new[]{original[0]+dx,original[1]+dy};
                RefreshPlacement(doc);
                var moved=DrawingBounds.Read(child).Inset(border);
                if(!Free(moved) || !ParentAligned(child) || child.GetBaseView() as IView!=family.Front || Math.Abs(moved.X-boxes[child].X-dx)>Rules.VisualGapTolerance ||
                    Math.Abs(moved.Y-boxes[child].Y-dy)>Rules.VisualGapTolerance) return;
                var updated=DrawingDimensioner.Dimensions(child).Select(d=>DrawingDimensionLabel.Read(child,d,d.GetAnnotation() as IAnnotation)).Concat(DrawingGeometricControls.FromView(child,true).Labels)
                    .Where(l=>l!=null).ToArray();
                if(!updated.All(l=>Free(l.Envelope)) || !updated.Select(l=>l.Text).OrderBy(t=>t)
                    .SequenceEqual(labels.Where(l=>l.View==child).Select(l=>l.Text).OrderBy(t=>t))) return;
                labels=labels.Where(l=>l.View!=child).Concat(updated).ToArray();
                boxes[child]=moved;
                accepted=true;
                PluginDiagnosticLog.Record("工程图标注净距",$"{child.GetName2()} · 沿投影方向移动 {shift*1000:F2} 毫米");
            }
            finally
            {
                if(!accepted){child.Position=original;RefreshPlacement(doc);}
            }
        }
        Move(family.Side,true,family.SideOnRight?1:-1);
        Move(family.Top,false,family.Above?1:-1);
        return labels;
    }

    // 只在全新投影组内实施。先做内存试排，复读任何一项不符都恢复原位置。
    internal static IReadOnlyList<DrawingDimensionLabel> FitNewProjections(IModelDoc2 doc,
        DrawingOrthographicViews family,IView[] views,IReadOnlyList<DrawingDimensionLabel> labels,
        double border,DrawingBounds frame,DrawingBounds title,DrawingBounds[] reserved)
    {
        if(family==null || !frame.Valid || !views.Contains(family.Front) || views.Length>5) return labels;
        var main=family.Front;
        var order=views.OrderBy(v=>v==main?0:v==family.Top?1:v==family.Side?2:3).ToArray();
        var origins=order.Select(v=>v.Position as double[]).ToArray();
        if(origins.Any(p=>p==null || p.Length<2)) return labels;
        var axes=new (int X,int Y)[order.Length];
        for(int i=1;i<order.Length;i++)
        {
            var v=order[i];
            if(v.GetBaseView() as IView!=main || !ParentAligned(v) || v.GetSection()!=null || v.GetDetail()!=null ||
                v.IsBroken() || v.IsCropped() || Isometric(v) || !HasLinkedScale(v)) return labels;
            var x=origins[i][0]-origins[0][0];
            var y=origins[i][1]-origins[0][1];
            if(Math.Min(Math.Abs(x),Math.Abs(y))>Rules.VisualGapTolerance) return labels;
            axes[i]=Math.Abs(x)>Math.Abs(y)?(Math.Sign(x),0):(0,Math.Sign(y));
        }
        var boxes=order.Select(v=>DrawingBounds.Read(v).Inset(border)).ToArray();
        if(boxes.Any(b=>!b.Valid)) return labels;
        var lookup=labels.ToLookup(l=>l.View);
        var items=order.SelectMany((v,i)=>new[]{boxes[i]}.Concat(lookup[v].Select(l=>l.Envelope))
            .Where(b=>b.Valid).Select(b=>(View:i,Box:b))).ToArray();
        bool Free(DrawingBounds b)=>FreeOnSheet(b,frame,title,reserved,.0001);
        double Distance(DrawingBounds a,DrawingBounds b)=>Math.Max(a.HorizontalClearance(b),a.VerticalClearance(b));
        var before=new double[order.Length,order.Length];
        for(int i=0;i<order.Length;i++)
        for(int j=0;j<i;j++)
            before[i,j]=items.Where(o=>o.View==i).Min(a=>items.Where(o=>o.View==j).Min(b=>Distance(a.Box,b.Box)));
        bool partialFit=false;
        double Margin(DrawingBounds b)=>Math.Min(Math.Min(b.Left-frame.Left,frame.Right-b.Right),
            Math.Min(b.Bottom-frame.Bottom,frame.Top-b.Top));
        double ToTitle(DrawingBounds b)=>title.Valid?Distance(b,title)-Rules.LayoutTitleGap:0;
        var limits=items.GroupBy(i=>i.View).ToDictionary(g=>g.Key,g=>
            (Frame:Math.Min(0,g.Min(i=>Margin(i.Box))),Title:Math.Min(0,g.Min(i=>ToTitle(i.Box)))));
        bool Clear((int View,DrawingBounds Box)[] list,bool trial=false)
        {
            for(int i=0;i<list.Length;i++)
            {
                var a=list[i].Box;
                var limit=limits[list[i].View];
                if(!Free(a) && (reserved.Any(r=>r.Intersects(a,.0001)) || !partialFit || Margin(a)<limit.Frame-.00001 || ToTitle(a)<limit.Title-.00001)) return false;
                for(int j=0;j<i;j++)
                {
                    if(list[i].View==list[j].View) continue;
                    var b=list[j].Box;
                    var distance=Distance(a,b);
                    if(!Rules.LayoutGapTooSmall(distance)) continue;
                    if(!trial || distance+.00001<before[list[i].View,list[j].View] ||
                        !partialFit && distance<Rules.LayoutGapFloor*.5-.00001) return false;
                }
            }
            return true;
        }
        if(Clear(items)) return labels;
        var paper=(frame.Left,frame.Bottom,frame.Right,frame.Top);
        var extents=items.Select(b=>(b.View,b.Box.Left,b.Box.Bottom,b.Box.Right,b.Box.Top)).ToArray();
        if(order.Length==1)
        {
            if(main.IsBroken() || main.IsCropped() || main.GetSection()!=null || main.GetDetail()!=null) return labels;
            var center=Rules.ProjectionOffset(paper,title.Valid ? (title.Left,title.Top) : null,
                extents.Select(e=>(e.Left,e.Bottom,e.Right,e.Top)).ToArray(),Obstacles(reserved));
            return center.HasValue ? TryMove(new[]{center.Value}) ?? labels : labels;
        }
        var shift=Rules.FitProjectionGroup(paper,title.Valid ? (title.Left,title.Top) : null,axes,extents,Obstacles(reserved));
        // 降档试排不足 BL06 时先尝试独立分配两轴空间，避免一次原生试移后过早结束。
        bool Fits((double X,double Y)[] moves) => Clear(items.Select(item=>
            (item.View,item.Box.Offset(moves[item.View].X,moves[item.View].Y))).ToArray());
        var fallback=shift!=null && !Fits(shift)?shift:null;
        if(shift!=null && fallback==null && TryMove(shift) is { } complete) return complete;
        shift=Rules.FitFacingRails(paper,title.Valid ? (title.Left,title.Top) : null,axes,extents);
        var preferFacing=shift!=null && (fallback==null || Fits(shift));
        partialFit=true;
        if(preferFacing && TryMove(shift) is { } fitted) return fitted;
        partialFit=false;
        if(fallback!=null && TryMove(fallback) is { } reduced) return reduced;
        partialFit=true;
        if(shift!=null && !preferFacing && TryMove(shift) is { } limited) return limited;
        // 一侧被原生公差文字挤出图框时，允许其他方向保留原净距。
        var dx=Rules.FrameTranslation(items.Min(a=>a.Box.Left),items.Max(a=>a.Box.Right),frame.Left,frame.Right);
        var dy=Rules.FrameTranslation(items.Min(a=>a.Box.Bottom),items.Max(a=>a.Box.Top),frame.Bottom,frame.Top);
        if(title.Valid && dx>0)
        {
            var clear=items.Where(a=>a.Box.Bottom<title.Top+Rules.LayoutTitleGap)
                .Select(a=>title.Left-Rules.LayoutTitleGap-a.Box.Right).DefaultIfEmpty(dx).Min();
            dx=Math.Max(0,Math.Min(dx,clear));
        }
        if(dx==0 && dy==0) return labels;
        PluginDiagnosticLog.Record("图框内移",$"BL41 投影组 {dx*1000:F2},{dy*1000:F2}");
        if(dx!=0 && dy!=0)
        {
            if(TryMove(order.Select(_=>(dx,0d)).ToArray()) is { } horizontal) return horizontal;
            if(TryMove(order.Select(_=>(0d,dy)).ToArray()) is { } vertical) return vertical;
        }
        return TryMove(order.Select(_=>(dx,dy)).ToArray()) ?? labels;

        IReadOnlyList<DrawingDimensionLabel> TryMove((double X,double Y)[] shift)
        {
            PluginDiagnosticLog.Record("投影层距", (partialFit?"逐轴 ":"整组 ")+string.Join(" ",shift.Select(s=>$"{s.X*1000:F1},{s.Y*1000:F1}")));
            var accepted=false;
            try
            {
                for(int i=0;i<order.Length;i++) order[i].Position=new[]{origins[i][0]+shift[i].X,origins[i][1]+shift[i].Y};
                RefreshPlacement(doc);
                var after=new List<DrawingDimensionLabel>();
                var actual=new List<(int View,DrawingBounds Box)>();
                for(int i=0;i<order.Length;i++)
                {
                    var v=order[i];
                    var body=DrawingBounds.Read(v).Inset(border);
                    if(!body.Valid || Math.Abs(body.X-boxes[i].X-shift[i].X)>Rules.VisualGapTolerance ||
                        Math.Abs(body.Y-boxes[i].Y-shift[i].Y)>Rules.VisualGapTolerance ||
                        i>0 && (!ParentAligned(v) || v.GetBaseView() as IView!=main)) return null;
                    var read=ReadLayoutLabels(v).ToArray();
                    if(!read.Select(l=>l.Text).OrderBy(t=>t).SequenceEqual(lookup[v].Select(l=>l.Text).OrderBy(t=>t)))
                    {
                        PluginDiagnosticLog.Record("投影层距",v.GetName2()+" · 清单变化 "+lookup[v].Count()+" → "+read.Length);
                        return null;
                    }
                    after.AddRange(read);
                    actual.Add((i,body));
                    actual.AddRange(read.Select(l=>(i,l.Envelope)));
                }
                if(!Clear(actual.ToArray(),true) || Crowded(after) && !Crowded(labels))
                {
                    PluginDiagnosticLog.Record("投影层距","回退 · 净空或拥挤度变差");
                    return null;
                }
                accepted=true;
                PluginDiagnosticLog.Record("投影层距","位置、间距和标注回读通过");
                return after;
            }
            finally
            {
                if(!accepted)
                {
                    for(int i=0;i<order.Length;i++) order[i].Position=origins[i];
                    RefreshPlacement(doc);
                }
            }
        }
    }

    private static IEnumerable<DrawingDimensionLabel> ReadLayoutLabels(IView v) =>
        DrawingDimensioner.Dimensions(v).Select(d=>DrawingDimensionLabel.Read(v,d,d.GetAnnotation() as IAnnotation))
            .Concat(DrawingGeometricControls.FromView(v,true).Labels)
            .Concat((v.GetNotes() as object[] ?? Array.Empty<object>()).OfType<INote>()
                .Select(n=>DrawingDimensionLabel.ReadHoleNote(v,n) ?? DrawingDimensionLabel.ReadHoleNote(v,n,ordinary:true))).Where(l=>l!=null);

    // BL19～BL40。初排完成后仅依据仍在图纸上的投影及标注试排，不再读取已删除的视图。
    internal static Rules.LayoutDemand FinalDemand(Rules.MainOrientation plan,
        IReadOnlyList<DrawingDimensionLabel> labels,Dictionary<IView,DrawingBounds> bodies,out int crowded)
    {
        var f=plan?.LayoutFeatures() ?? (0,0,0,false);
        int max=0;
        foreach(var group in labels.GroupBy(l=>l.View))
        {
            if(!bodies.TryGetValue(group.Key,out var b)) continue;
            var sides=new int[4];
            foreach(var label in group)
            {
                var p=label.Bounds;
                int side=p.Right<b.Left?0:p.Left>b.Right?1:p.Top<b.Bottom?2:p.Bottom>b.Top?3:-1;
                if(side>=0) max=Math.Max(max,++sides[side]);
            }
        }
        crowded=max;
        return new Rules.LayoutDemand(labels.Count,f.Item1,f.Item2,f.Item3,max,f.Item4,
            labels.Count(l=>Rules.ComplexLabel(l.Text)));
    }

    private static bool Crowded(IReadOnlyList<DrawingDimensionLabel> labels)
    {
        for(int i=0;i<labels.Count;i++)
        for(int j=i+1;j<labels.Count;j++)
            if(labels[i].LayoutContact(labels[j])) return true;
        return false;
    }

    // 与 BL43 / BL45 自检相同的实绘范围。只检查必要视图，参考轴测不得占用补救空间。
    internal static bool ProjectionSpace(IView[] views,IReadOnlyList<DrawingDimensionLabel> labels,
        double border,DrawingBounds frame,DrawingBounds title,DrawingBounds[] reserved,out string reason)
    {
        reason="";
        if(!frame.Valid || views.Length==0) { reason="未核实图框或加工视图"; return false; }
        var map=labels.ToLookup(l=>l.View);
        var prior=new List<DrawingBounds>();
        foreach(var v in views)
        {
            var body=DrawingBounds.Read(v).Inset(border);
            var set=map[v].Select(l=>l.Envelope).Where(b=>b.Valid).Append(body).ToArray();
            if(set.Any(b=>!FreeOnSheet(b,frame,title,reserved,.0005)))
            {
                reason=v.GetName2()+" · 图框、标题栏或保留区净空不足";
                return false;
            }
            if(prior.Count!=0)
            {
                var gap=set.Min(b=>prior.Min(a=>LayoutClearance(a,b)));
                if(Rules.LayoutGapTooSmall(gap))
                {
                    reason=v.GetName2()+$" · 相邻净距 {gap*1000:F2} 毫米";
                    return false;
                }
            }
            prior.AddRange(set);
        }
        return true;
    }

    internal static IReadOnlyList<DrawingDimensionLabel> ReviewScale(IModelDoc2 doc,ISheet sheet,
        DrawingOrthographicViews family,IView[] views,IReadOnlyList<DrawingDimensionLabel> labels,
        double border,DrawingBounds frame,DrawingBounds title,Rules.MainOrientation plan,DrawingDimensioner dim,
        DrawingBounds[] reserved,bool automatic,List<string> findings)
    {
        if(family==null || !frame.Valid || !views.Contains(family.Front)) return labels;
        var main=family.Front;
        var scale=main.ScaleDecimal;
        var body=ReferenceBounds(main,border);
        if(!body.Valid) return labels;
        var length=Math.Max(body.Width,body.Height);
        var narrow=Math.Min(body.Width,body.Height);
        var boxes=views.ToDictionary(v=>v,v=>v==main ? body : DrawingBounds.Read(v).Inset(border));
        if(boxes.Values.Any(b=>!b.Valid) || !(scale>0)) return labels;
        var byView=labels.ToLookup(l=>l.View);
        var footprints=views.Select(v=>byView[v].Select(l=>l.Envelope).Where(b=>b.Valid).Append(boxes[v]).ToArray()).ToArray();
        bool Free(DrawingBounds b)=>FreeOnSheet(b,frame,title,reserved);
        bool Separated(DrawingBounds[][] groups)
        {
            for(int i=0;i<groups.Length;i++)
            for(int j=0;j<i;j++)
                if(groups[i].Any(a=>groups[j].Any(b=>Rules.LayoutGapTooSmall(LayoutClearance(a,b))))) return false;
            return true;
        }
        var overflow=footprints.Any(group=>group.Any(b=>!Free(b))) || !Separated(footprints);
        void MoreRoom()
        {
            var issue=automatic ? "BL46 现有投影及标注空间不足，请核对视图位置或选用更大图幅。" : Rules.FixedScaleFinding;
            if(!findings.Contains(issue)) findings.Add(issue);
        }
        if(!automatic)
        {
            if(overflow) MoreRoom();
            return labels;
        }
        var demand=FinalDemand(plan,labels,boxes,out var crowded);
        var gap=dim.KeyGap(main);
        var tight=gap<Rules.LayoutFeatureGap || Crowded(labels);
        PluginDiagnosticLog.Record("工程图布局定排",$"实体 {body.Width*1000:F1}×{body.Height*1000:F1} · 标注 {labels.Count} · 单侧 {crowded} · 档 {demand.Band+1} · 拥挤 {tight} · 超限 {overflow}");
        // 局部难辨由关联放大或孔表处理。保护已经建立的剖切线和局部视图。
        if(views.Length>3 || views.Any(v=>v!=main && v!=family.Side && v!=family.Top) ||
            main.IsBroken() || main.IsCropped() || main.GetSection()!=null || main.GetDetail()!=null ||
            views.Any(v=>!HasLinkedScale(v) || Math.Abs(v.ScaleDecimal-scale)>1e-7 ||
                v!=main && (!ParentAligned(v) || v.GetBaseView() as IView!=main)))
        {
            if(overflow) MoreRoom();
            return labels;
        }
        var factor=Rules.NextLayoutFactor(scale,demand.Local,length);
        if(overflow)
        {
            // 仅有排版冲突时也允许试相邻标准档，实体已难辨时仍禁止压缩。
            var smaller=Rules.FitScale(scale-1e-8);
            if(smaller.Denominator<=0 || demand.Local || gap<Rules.LayoutFeatureGap)
            {
                if(demand.Local || gap<Rules.LayoutFeatureGap)
                    findings.Add("BL46 局部特征拥挤，请先核对关联放大图或密集孔表，保留原比例及必标尺寸。");
                MoreRoom();
                return labels;
            }
            factor=smaller.Numerator/smaller.Denominator/scale;
            if(demand.Small(length*factor,narrow*factor) ||
                views.Any(v=>dim.KeyGap(v,factor)*factor<Rules.LayoutFeatureGap))
            {
                MoreRoom();
                return labels;
            }
        }
        else if(demand.Local && tight || !demand.Improves(length,narrow,factor,.01,tight)) return labels;
        var original=sheet.GetProperties2() as double[];
        if(original==null || original.Length<8 || original[3]<=0 || Math.Abs(original[2]/original[3]-scale)>1e-7) return labels;
        var old=views.ToDictionary(v=>v,v=>v.Position as double[]);
        if(old.Values.Any(p=>p==null || p.Length<2)) return labels;
        var targets=new Dictionary<IView,(double X,double Y)>{{main,(0,0)}};
        var outer=new Dictionary<IView,DrawingBounds>();
        foreach(var v in views)
        {
            var b=boxes[v];
            // 文字与引线保留纸面占用，仅缩放投影实体。
            var e=byView[v].Aggregate(b,(s,l)=>s.Union(l.Envelope));
            var dx=b.Width*(factor-1)/2;
            var dy=b.Height*(factor-1)/2;
            outer[v]=new DrawingBounds(e.Left-dx,e.Bottom-dy,e.Right+dx,e.Top+dy).Offset(-b.X,-b.Y);
        }
        var m=outer[main];
        var column=m;
        double spacing=Rules.LayoutGapGoal;
        if(family.Top!=null && outer.TryGetValue(family.Top,out var top))
        {
            targets[family.Top]=(0,family.Above?m.Top+spacing-top.Bottom:m.Bottom-spacing-top.Top);
            column=m.Union(top.Offset(0,targets[family.Top].Y));
        }
        if(family.Side!=null && outer.TryGetValue(family.Side,out var side))
            targets[family.Side]=(family.SideOnRight?column.Right+spacing-side.Left:column.Left-spacing-side.Right,0);
        var placed=views.Select(v=>outer[v].Offset(targets[v].X,targets[v].Y)).ToArray();
        var all=placed.Aggregate((a,b)=>a.Union(b));
        double used=Math.Max(all.Width/frame.Width,all.Height/frame.Height);
        if(!overflow && !demand.Improves(length,narrow,factor,used,tight)) return labels;
        var shift=Rules.ProjectionOffset((frame.Left,frame.Bottom,frame.Right,frame.Top),
            title.Valid ? (title.Left,title.Top) : null,placed.Select(b=>(b.Left,b.Bottom,b.Right,b.Top)).ToArray(),Obstacles(reserved));
        if(!shift.HasValue || !placed.All(b=>Free(b.Offset(shift.Value.X,shift.Value.Y))))
        {
            if(overflow) MoreRoom();
            PluginDiagnosticLog.Record("工程图比例试排",$"含标注 {all.Width*1000:F1}×{all.Height*1000:F1} 毫米，无法保证标题栏与投影净距。");
            return labels;
        }
        // 不改模型、字体、箭头或标注引用。仅新建的投影组尝试一次，复读不通过则恢复。
        var accepted=false;
        var next=scale*factor;
        var num=next<1?1:Math.Round(next);
        var den=next<1?Math.Round(1/next):1;
        DrawingDimensionLabel[] ReadLabels()=>views.SelectMany(ReadLayoutLabels).ToArray();
        try
        {
            if(SetSheetScale(sheet,num,den,original))
            {
                RefreshPlacement(doc);
                foreach(var v in views.OrderBy(v=>v==main?0:1))
                {
                    var p=targets[v];
                    MoveCenter(v,ReferenceBounds(v,border),p.X+shift.Value.X,p.Y+shift.Value.Y);
                }
                RefreshPlacement(doc);
                var read=ReadLabels();
                var updated=read.ToLookup(l=>l.View);
                var actual=views.Select(v=>updated[v].Select(l=>l.Envelope).Append(ReferenceBounds(v,border)).ToArray()).ToArray();
                if(actual.All(group=>group.All(Free)) && Separated(actual) && !Crowded(read) &&
                    views.All(v=>Math.Abs(v.ScaleDecimal-next)<1e-7 && HasLinkedScale(v) &&
                        (v==main || ParentAligned(v) && v.GetBaseView() as IView==main) &&
                        byView[v].Select(l=>l.Text).OrderBy(t=>t).SequenceEqual(updated[v].Select(l=>l.Text).OrderBy(t=>t))))
                {
                    accepted=true;
                    PluginDiagnosticLog.Record("工程图比例调排",$"实际采用 {num}:{den} · 保留 {views.Length} 个投影");
                    return read;
                }
            }
        }
        finally
        {
            if(!accepted)
            {
                if(!SetSheetScale(sheet,original[2],original[3])) throw new DrawingToolException("无法恢复已核对的图纸比例，已停止保存本张草稿。");
                foreach(var v in views.OrderBy(v=>v==main?0:1)) v.Position=old[v];
                RefreshPlacement(doc);
                if(overflow) MoreRoom();
                PluginDiagnosticLog.Record("工程图比例调排","调整后未通过净距或标注校验，恢复原比例。");
            }
        }
        return ReadLabels();
    }

    internal static void AuditLayout(List<(IView View,DrawingBounds Bounds)> outlines,IView front,
        List<DrawingDimensionLabel> labels,double border,DrawingBounds frame,DrawingBounds title,
        Rules.MainOrientation plan,string page,List<string> findings,DrawingDimensioner dim,DrawingBounds[] reserved,bool automaticScale)
    {
        if(front==null || !frame.Valid) return;
        var group=outlines.Where(o=>!Isometric(o.View)).ToArray();
        var main=group.FirstOrDefault(o=>ReferenceEquals(front,o.View)).Bounds.Inset(border);
        if(plan!=null && main.Valid && !front.IsCropped() && !front.IsBroken())
        {
            var measured=ReferenceBounds(front,border);
            if(measured.Valid) main=measured;
        }
        if(!main.Valid) return;
        var span=main;
        var bodies=group.ToDictionary(o=>o.View,o=>o.Bounds.Inset(border));
        var demand=FinalDemand(plan,labels,bodies,out var crowded);
        bool conflict=false;
        var all=new List<(IView View,DrawingBounds[] Boxes)>();
        var lookup=labels.ToLookup(x=>x.View);
        foreach(var item in group)
        {
            var body=item.Bounds.Inset(border);
            if(!body.Valid) continue;
            var boxes=new List<DrawingBounds>{body};
            foreach(var label in lookup[item.View])
            {
                var e=label.Envelope;
                if(!e.Valid) continue;
                boxes.Add(e);
            }
            var envelope=boxes.Aggregate((a,b)=>a.Union(b));
            var type=(swDrawingViewTypes_e)item.View.Type;
            if(type!=swDrawingViewTypes_e.swDrawingDetailView && type!=swDrawingViewTypes_e.swDrawingSectionView &&
                !DrawingDimensioner.Auxiliary(item.View)) span=span.Union(envelope);
            string tag=page+" · "+item.View.GetName2()+" · ";
            if(boxes.Any(b=>!FreeOnSheet(b,frame,title,reserved,.0005)))
            {
                findings.Add(tag+"BL43 请核对图框、技术要求、修订表、说明区及标题栏的标注净空。");
                conflict=true;
            }
            foreach(var prior in all)
            {
                var distance=boxes.Min(a=>prior.Boxes.Min(b=>LayoutClearance(a,b)));
                if(!Rules.LayoutGapTooSmall(distance)) continue;
                findings.Add(tag+$"BL45 与「{prior.View.GetName2()}」的标注或轮廓净距不足 {Rules.LayoutGapFloor*1000:G} 毫米，"+
                    (distance<0?"范围相交":$"当前 {distance*1000:F2} 毫米")+"，请调整投影位置或选用更大图幅。");
                conflict=true;
            }
            all.Add((item.View,boxes.ToArray()));
        }
        var used=Math.Max(span.Width/frame.Width,span.Height/frame.Height);
        var length=Math.Max(main.Width,main.Height);
        var narrow=Math.Min(main.Width,main.Height);
        bool fine=false;
        foreach(var item in group)
        {
            double gap=dim.KeyGap(item.View);
            if(gap+1e-8>=Rules.LayoutFeatureGap) continue;
            fine=true;
            findings.Add($"{page} · {item.View.GetName2()} · BL25 关键轮廓纸面净距 {gap*1000:F2} 毫米，请核对箭头落点和局部放大需要。");
        }
        var small=demand.Small(length,narrow);
        var ratio=front.ScaleDecimal;
        if(automaticScale && ratio>1 && !conflict && !fine && !small && !demand.Small(length/ratio,narrow/ratio) &&
            group.All(v=>dim.KeyGap(v.View,1/ratio)/ratio>=Rules.LayoutFeatureGap))
            findings.Add(page+" · BL44 主视实体在 1:1 下仍达到可读尺寸，请结合标注密度核对放大需要。保留当前比例。");
        if(small && (length<demand.Target.Readable*.8 || conflict || fine || used<demand.Target.Low))
            findings.Add($"{page} · BL20 主视实体 {main.Width*1000:F1}×{main.Height*1000:F1} 毫米，请核对比例与细节清晰度。");
        if(conflict) findings.Add(page+" · BL46 请先调整投影组及参考轴测图，仍无法保证净空时请考虑更大图幅，保留必标尺寸。");
        if(fine || demand.NeedsDetail(length,used,demand.Local && Crowded(labels)))
            findings.Add(page+" · BL15 局部表达拥挤，请优先核对局部放大或调整标注位置。");
        PluginDiagnosticLog.Record("工程图布局复核",$"{page} · 可读标注 {labels.Count} · 单侧最多 {crowded} · 档 {demand.Band+1} · 占幅 {used:P0} · 实体 {main.Width*1000:F1}×{main.Height*1000:F1} · 参考 {demand.Target.Low:P0}～{demand.Target.High:P0}");
    }
}
