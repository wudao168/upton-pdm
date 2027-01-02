using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using Rules=Upton.Pdm.SolidWorks.Drawing.DrawingAnnotationRules;
using Site=Upton.Pdm.SolidWorks.Drawing.DrawingAnnotationRules.LeaderSite;

namespace Upton.Pdm.SolidWorks.Drawing;

internal sealed partial class DrawingDimensioner
{
    internal double LeaderStep => pitch.Step;

    internal void AlignLeaders(IView[] views,List<DrawingDimensionLabel> labels,DrawingBounds frame,List<string> findings,IView freshMain)
    {
        bool NoteAllowed(INote note,bool chamfer,IAnnotation annotation)
        {
            if(annotation.GetLeaderCount()!=1 || annotation.GetAttachedEntityCount3()==0) return false;
            return !chamfer && verifiedHoleNotes.Contains(Rules.NoteText(note.GetText()));
        }
        var bodies=views.Select(v=>(v,DrawingBounds.Read(v).Inset(viewBorder))).ToArray();
        var byView=bodies.ToDictionary(b=>b.Item1,b=>b.Item2);
        ClearNativeChamfers(byView,labels,findings);
        DrawingDimensionLabel.ClearWitnesses(labels,byView,frame.Valid?frame:page,title,pitch,stop);
        var obstacles=HasFaceTables?bodies.Concat(TableClearance.Select(r=>((IView)null,r))).ToArray():bodies;
        DrawingDimensionLabel.ArrangeLeaders(labels.ToArray(),obstacles,frame.Valid?frame:page,title,pitch.Step,
            NoteAllowed,findings,stop);
        if(freshMain!=null && frame.Valid && !HasFaceTables)
            DrawingDimensionLabel.ReserveNearLeader(document,freshMain,labels,bodies,viewBorder,frame,title,pitch.Step,NoteAllowed,findings,stop);
        // 孔说明及同侧文字列移动后重新核对外法线，避免将左上角的倒角带回右侧。
        if(labels.Any(l=>l.NativeChamfer!=null)) ClearNativeChamfers(byView,labels,findings);
    }
}

internal sealed partial class DrawingDimensionLabel
{
    // 仅随本次图页的既有排版快照保留，不跨文档查找同名标注。
    private IDisplayDimension sourceDimension;
    // C40 只读图页已有的文字范围和尺寸线。同一标注进入邻域多次仍只计一次。
    internal static int ChamferNeighbours(IEnumerable<DrawingDimensionLabel> labels,IAnnotation self,
        DrawingBounds ink,double step)
    {
        if(!(step>0) || !ink.Valid) return 0;
        var zone=ink.Inset(-step);
        return labels.Count(p=>p.Annotation!=self && (zone.Intersects(p.Bounds,0) || p.CrossesText(zone)));
    }

    internal IEnumerable<(double X,double Y,int Near,int Conflicts)> ChamferSites(
        IReadOnlyList<DrawingDimensionLabel> labels,DrawingBounds[] bodies,DrawingBounds frame,DrawingBounds title,
        double tx,double ty,double nx,double ny,double step,double[] path,double arrow)
    {
        var pos=Position;
        var sites=Rules.ChamferClearancePositions(pos[0],pos[1],tx,ty,nx,ny,Bounds.Width,step,path,arrow)
            .Distinct().Take(22);
        return from site in sites
               let ink=Bounds.Offset(site.X-pos[0],site.Y-pos[1])
               where frame.Contains(ink,0) && !title.Intersects(ink,0) && !bodies.Any(b=>b.Intersects(ink,0))
               let k=path.Length-6
               let x=site.X+path[k]-pos[0]
               let y=site.Y+path[k+1]-pos[1]
               let conflicts=labels.Where(o=>o.Annotation!=Annotation).Sum(o=>o.RouteInterference(tx,ty,x,y,ink))
               let near=ChamferNeighbours(labels,Annotation,ink,step)
               orderby conflicts, near
               select (site.X,site.Y,near,conflicts);
    }

    internal IDisplayDimension NativeChamfer=>type==swDimensionType_e.swChamferDimension?sourceDimension:null;
    private INote sourceNote;
    private bool isLinearDiameter,linkedChamfer;
    private bool LeaderCandidate => Routed && !Ordinate && !isLinearDiameter &&
        Math.Abs(Math.Sin(textAngle))<.05 && Lines.Length>0 && (movable || sourceNote!=null);

    private Site? SiteAt(DrawingBounds b) => Rules.LeaderLocation((b.Left,b.Bottom,b.Right,b.Top),
        (Bounds.Left,Bounds.Bottom,Bounds.Right,Bounds.Top),Lines.Select(l=>l.Coordinates).ToArray());

    private static bool Across(Site site,DrawingBounds b) => site.Column ?
        Rules.AcrossView(site,b.Left,b.Right) : Rules.AcrossView(site,b.Bottom,b.Top);

    private sealed class Member
    {
        internal DrawingDimensionLabel Label;
        internal Site Site;
    }

    private static IEnumerable<Member[]> LeaderGroups(IEnumerable<DrawingDimensionLabel> labels,IView view,
        DrawingBounds body,double step,Action<DrawingDimensionLabel> uncertain=null,Action<Member> across=null)
    {
        var members=new List<Member>();
        foreach(var l in labels.Where(l=>ReferenceEquals(l.View,view) && l.LeaderCandidate))
        {
            if(l.SiteAt(body) is Site s)
            {
                var m=new Member{Label=l,Site=s};
                if(Across(s,body)) across?.Invoke(m);
                if(!Across(m.Site,body)) members.Add(m);
            }
            else if(!body.Intersects(l.Bounds,ContactTolerance)) uncertain?.Invoke(l);
        }
        foreach(var band in members.GroupBy(m=>m.Site.Side))
        {
            var group=new List<Member>();
            foreach(var m in band.OrderBy(m=>m.Site.Along))
            {
                if(group.Count>0 && !Rules.LeaderNeighbours(group[group.Count-1].Site,m.Site,step))
                {
                    if(group.Count>1) yield return group.ToArray();
                    group.Clear();
                }
                group.Add(m);
            }
            if(group.Count>1) yield return group.ToArray();
        }
    }

    internal static void ArrangeLeaders(DrawingDimensionLabel[] labels,(IView View,DrawingBounds Bounds)[] bodies,
        DrawingBounds frame,DrawingBounds title,double step,Func<INote,bool,IAnnotation,bool> noteAllowed,
        List<string> findings,System.Threading.CancellationToken stop,DrawingDimensionLabel single=null)
    {
        var clock=System.Diagnostics.Stopwatch.StartNew();
        int groups=0,writes=0,accepted=0;
        if(single!=null)
        {
            var b=bodies.First(t=>t.View==single.View).Bounds;
            if(single.SiteAt(b) is Site site && Across(site,b))
                TryMove(new Member{Label=single,Site=site},null,0,b);
            return;
        }
        foreach(var body in bodies.Where(b=>b.View!=null && b.Bounds.Valid))
        foreach(var group in LeaderGroups(labels,body.View,body.Bounds,step,across:m=>
        {
            if(m.Label.sourceDimension!=null && m.Label.type==swDimensionType_e.swDiameterDimension)
                TryMove(m,null,0,body.Bounds);
        }))
        {
            stop.ThrowIfCancellationRequested();
            groups++;
            // 倒角先按真实斜边避让，再以其作为同组对齐基准。其余优先就近，避免把整列拉向最长的引线。
            var ordered=group.OrderBy(m=>m.Site.Tip).ThenBy(m=>m.Site.Along).ToArray();
            var extra=Rules.LeaderExtra(ordered.Select(m=>m.Site).ToArray(),step);
            var anchor=group.OrderBy(m=>frame.Contains(m.Label.Envelope,ContactTolerance)?0:1)
                .ThenBy(m=>m.Label.NativeChamfer!=null || m.Label.linkedChamfer?0:
                    m.Label.type==swDimensionType_e.swRadialDimension || m.Label.diameterCircle.HasValue?1:2)
                .ThenBy(m=>m.Site.Sign*m.Site.Rail).First();
            int pivot=Array.IndexOf(ordered,anchor);
            for(int dir=-1;dir<=1;dir+=2)
            {
                var peer=anchor;
                for(int i=pivot+dir;i>=0 && i<ordered.Length;i+=dir)
                {
                    var m=ordered[i];
                    var target=group.Length>2 ? peer.Site.Along+dir*(Rules.LeaderPitch(m.Site,peer.Site,step)+extra) :
                        Rules.LeaderPairTarget(m.Site,peer.Site,step,dir);
                    // 肩线可能伸出字框。以完整外包范围计算回移量，并给原生舍入留出容差。
                    var box=m.Label.Envelope;
                    if(!frame.Contains(box,ContactTolerance))
                    {
                        var inner=frame.Inset(Rules.AlignmentTolerance);
                        target=m.Site.Along+(m.Site.Column ?
                            Math.Max(0,inner.Bottom-box.Bottom)+Math.Min(0,inner.Top-box.Top) :
                            Math.Max(0,inner.Left-box.Left)+Math.Min(0,inner.Right-box.Right));
                    }
                    if(Rules.LeaderOffRail(m.Site,peer.Site) ||
                        m.Label.CrossesLeader(peer.Label) && !m.Label.SharedCenterOnly(peer.Label) ||
                        Math.Abs(m.Site.Along-target)>Rules.VisualGapTolerance ||
                        Rules.LeaderTooClose(m.Site,peer.Site,step) || Rules.LeaderReversed(m.Site,peer.Site))
                    {
                        if(!TryMove(m,peer,target,body.Bounds) && group.Length==2)
                            TryMove(peer,m,Rules.LeaderPairTarget(peer.Site,m.Site,step,-dir),body.Bounds);
                    }
                    peer=m; // 未能安全合列时，余下的标注从这里重新分组。
                }
            }
        }
        // BL41 组锚和孤立引线也可能越框。优先收短径向引线，仍须同一孔口、原引用和整条引线净空。
        foreach(var body in bodies.Where(b=>b.View!=null && b.Bounds.Valid))
        foreach(var label in labels.Where(l=>l.View==body.View && l.LeaderCandidate && l.sourceDimension!=null &&
            l.type==swDimensionType_e.swDiameterDimension && !frame.Contains(l.Envelope,ContactTolerance)))
        {
            stop.ThrowIfCancellationRequested();
            if(label.SiteAt(body.Bounds) is Site site)
                TryMove(new Member{Label=label,Site=site},null,0,body.Bounds);
        }
        // 同侧只有一条引线时不会进入合列处理。仅重排确有净空冲突的独立原生圆形标注。
        foreach(var body in bodies.Where(b=>b.View!=null && b.Bounds.Valid))
        foreach(var label in labels.Where(l=>l.View==body.View && l.LeaderCandidate &&
            l.type==swDimensionType_e.swDiameterDimension && l.sourceDimension!=null))
        {
            if(label.SiteAt(body.Bounds) is not Site site || Across(site,body.Bounds)) continue;
            if(labels.Any(o=>o.View==label.View && o!=label && label.CrossesRail(o)) && label.sourceDimension.IsHoleCallout())
            {
                if(TryMove(new Member{Label=label,Site=site},null,0,body.Bounds,railConflict:true)) continue;
            }
            if(!labels.Any(o=>o!=label && (label.CrossesText(o.Bounds) || o.CrossesText(label.Bounds) ||
                   label.CrossesWitness(o,body.Bounds))) ||
               labels.Any(o=>o!=label && o.View==label.View && o.LeaderCandidate &&
                   o.SiteAt(body.Bounds) is Site other &&
                   Rules.LeaderNeighbours(site,other,step))) continue;
            var member=new Member{Label=label,Site=site};
            var blocked=new List<(double X,double Y)>();
            if(!TryMove(member,null,0,body.Bounds,clear:true,blocked:blocked) && blocked.Count>0)
                TryPair(member,body.Bounds,blocked);
        }
        PluginDiagnosticLog.Record("引线排版","V11～V28 组 "+groups+" · 试移 "+writes+" · 接受 "+accepted+
            " · 耗时 "+clock.ElapsedMilliseconds+" 毫秒");

        IEnumerable<(double X,double Y)> Nearby(Member m,DrawingBounds b,double cx,double cy,bool alternate)
        {
            var box=m.Label.Bounds;
            var dx=(cx<b.X?b.Left-box.Width/2-Rules.LeaderTextClearance:b.Right+box.Width/2+Rules.LeaderTextClearance)-box.X;
            var dy=(cy<b.Y?b.Bottom-box.Height/2-Rules.LeaderTextClearance:b.Top+box.Height/2+Rules.LeaderTextClearance)-box.Y;
            if(alternate)
            {
                foreach(var k in new[]{1,-1,2,-2,3,-3})
                {
                    yield return (dx,cy+k*step-box.Y);
                    yield return (cx+k*step-box.X,dy);
                }
                yield break;
            }
            // 换边时原生肩线会换端。狭窄列另按图框内沿和原生文字起点试排。
            var edge=cx<b.X ? frame.Left+Rules.TextClearance-m.Label.Position[0] :
                frame.Right-box.Right-Rules.AlignmentTolerance;
            foreach(var column in new[]{m.Site.Column,!m.Site.Column})
            foreach(var k in new[]{1,-1,2,-2,3,-3})
            {
                if(!column) { yield return (cx+k*step-box.X,dy); continue; }
                var y=cy+k*step-box.Y;
                if(Math.Abs(edge-dx)<step && Math.Abs(edge-dx)>Rules.AlignmentTolerance)
                    yield return (edge,y);
                yield return (dx,y);
            }
        }

        // 仅在单独移动失败后处理曾被同层文字挡住的候选。先核实尺寸换端，再用原校验试排引线。
        bool TryPair(Member m,DrawingBounds body,List<(double X,double Y)> blocked)
        {
            var label=m.Label;
            var axis=m.Site.Column?1:0;
            foreach(var other in labels)
            {
                if(other==label || other.View!=label.View || other.LinearAxis!=axis || !other.movable ||
                    other.Ordinate || other.sourceDimension is not IDisplayDimension d) continue;
                var candidates=blocked.Where(s=>label.Bounds.Offset(s.X,s.Y).Intersects(other.Bounds,
                    -Rules.TextGap(true))).ToArray();
                if(candidates.Length==0) continue;
                var a=other.Annotation;
                var p=other.Position;
                var b=other.Bounds;
                var accepted=false;
                try
                {
                    if(Rules.ReadbackKey(d.GetNameForSelection(),other.View.GetName2(),out var model)==null || model ||
                        d.GetOverride() || d.DisplayAsChain || d.CenterText || DrawingDimensioner.DimensionParameter(d)?.IsReference()!=true ||
                        ReadArrowSpan(d,axis) is not { } span ||
                        Rules.MirrorOutsideText(axis==0?b.Left:b.Bottom,axis==0?b.Right:b.Top,span.Start,span.End)
                            is not double shift || a.IsDangling() || a.GetAttachedEntities3() is not object[] refs ||
                        refs.Length!=2 || refs.Any(r=>r==null)) continue;
                    var dx=axis==0?shift:0;
                    var dy=axis==1?shift:0;
                    var box=b.Offset(dx,dy);
                    if(body.Intersects(box,0) || Conflicts(other,box,labels,bodies,frame,title)>0) continue;
                    bool Same()=>!a.IsDangling() && a.GetAttachedEntities3() is object[] current &&
                        current.Length==refs.Length && refs.All(current.Contains) && Rules.RetainsWitnesses(span,ReadArrowSpan(d,axis));
                    try
                    {
                        stop.ThrowIfCancellationRequested();
                        if(!a.SetPosition2(p[0]+dx,p[1]+dy,p[2]) || !Same() ||
                            Read(other.View,d,a) is not DrawingDimensionLabel moved || moved.Text!=other.Text ||
                            moved.LinearAxis!=axis || Math.Abs(moved.Position[1-axis]-p[1-axis])>Rules.AlignmentTolerance ||
                            Math.Abs((axis==0?moved.Bounds.X-box.X:moved.Bounds.Y-box.Y))>Rules.AlignmentTolerance ||
                            body.Intersects(moved.Bounds,0) || Conflicts(other,moved.Bounds,labels,bodies,frame,title)>0 ||
                            !frame.Contains(moved.Envelope,ContactTolerance) || title.Valid && title.Intersects(moved.Envelope,0) ||
                            bodies.Any(t=>t.View!=other.View && t.Bounds.Intersects(moved.Envelope,0)) ||
                            labels.Any(o=>o!=other && (o.CrossesText(moved.Bounds) || moved.CrossesText(o.Bounds) ||
                                moved.RailConflict(o) || o.CrossesWitness(moved,body) || o.CrossesRail(moved) ||
                                moved.LineIntersects(o) && !other.LineIntersects(o)))) continue;
                        other.AdoptPlacement(moved);
                        if(!TryMove(m,null,0,body,clear:true,paired:candidates)) continue;
                        accepted=true;
                        PluginDiagnosticLog.Record("V24 同层换端",other.View.GetName2()+" · "+other.Text+" · "+label.Text);
                        return true;
                    }
                    finally
                    {
                        if(!accepted)
                        {
                            try
                            {
                                if(!a.SetPosition2(p[0],p[1],p[2]) || !Same() ||
                                    Read(other.View,d,a) is not DrawingDimensionLabel back || back.Text!=other.Text ||
                                    Math.Abs(back.Bounds.X-b.X)>Rules.AlignmentTolerance ||
                                    Math.Abs(back.Bounds.Y-b.Y)>Rules.AlignmentTolerance)
                                    throw new DrawingToolException("尺寸换端后未核实原位置或引用，已停止保存该草稿。");
                                other.AdoptPlacement(back);
                            }
                            catch(COMException error)
                            {
                                PluginDiagnosticLog.Record("V24 换端回退",error.ToString());
                                throw new DrawingToolException("尺寸换端未能恢复，已停止保存该草稿。");
                            }
                        }
                    }
                }
                catch(COMException error) { PluginDiagnosticLog.Record("V24 同层核对",error.ToString()); }
            }
            return false;
        }

        bool TryMove(Member m,Member peer,double target,DrawingBounds body,bool clear=false,bool railConflict=false,
            List<(double X,double Y)> blocked=null,(double X,double Y)[] paired=null)
        {
            var label=m.Label;
            var chamfer=label.NativeChamfer!=null;
            if(peer!=null && (label.linkedChamfer || chamfer && peer.Label.NativeChamfer==null)) return false;
            var p=label.Position;
            var a=label.Annotation;
            var d=label.sourceDimension;
            var note=label.sourceNote;
            var changed=false;
            var keep=false;
            Func<bool> verifyReturn=null;
            try
            {
                if(note!=null && !noteAllowed(note,label.linkedChamfer,a)) return false;
                var old=d!=null?ReadLeaderAnchor(d):label.NoteTip();
                if(!old.HasValue || a.IsDangling()) return false;
                var attached=a.GetAttachedEntityCount3();
                if(peer==null && old.Value.Radius<=0) return false;
                var witness=clear && labels.Any(o=>o!=label && label.CrossesWitness(o,body));
                var protect=witness || chamfer || peer==null && !clear;
                var refs=protect?a.GetAttachedEntities3() as object[]:null;
                if(protect && (refs==null || refs.Length==0 || refs.Length!=attached || refs.Any(r=>r==null))) return false;
                bool RetainsLeader()=>!protect || !a.IsDangling() && a.GetAttachedEntities3() is object[] current &&
                    current.Length==refs.Length && refs.All(current.Contains);
                if(protect) verifyReturn=()=>RetainsLeader() && SameLeaderCircle(old.Value,ReadLeaderAnchor(d));
                if(chamfer)
                {
                    if(peer==null || attached!=2 || old.Value.Radius!=0 || d.GetOverride() || DrawingDimensioner.DimensionParameter(d)?.IsReference()!=true ||
                        DrawingDimensioner.NativeChamferRoute(d,a,out var arrow)==null ||
                        Rules.ChamferColumnShift(m.Site,peer.Site,step,arrow) is not { } shiftAlongNormal) return false;
                    paired=new[]{shiftAlongNormal};
                }
                if(peer!=null && label.type==swDimensionType_e.swRadialDimension)
                {
                    if(Rules.RadialAlignment(m.Site,peer.Site,step) is not { } radial) return false;
                    paired=new[]{radial};
                }
                var steps=witness
                    ? Rules.WitnessSteps(m.Site.Along,m.Site.Column?frame.Bottom:frame.Left,m.Site.Column?frame.Top:frame.Right)
                    : new[]{1,-1,2,-2,3,-3};
                var trials=clear ? steps.Select(k=>m.Site.Column ?
                        (X:0d,Y:k*step) : (X:k*step,Y:0d)) :
                    peer==null ? Nearby(m,body,old.Value.X,old.Value.Y,railConflict) :
                    Rules.LeaderTrials(m.Site,peer.Site,target,step);
                var attempts=0;
                foreach(var shift in (paired??trials).Take(railConflict?2*Rules.PlacementAttempts:Rules.PlacementAttempts))
                {
                    var box=label.Bounds.Offset(shift.X,shift.Y);
                    if(body.Intersects(box,0)) continue;
                    if(Conflicts(label,box,labels,bodies,frame,title)>0)
                    {
                        if(witness) blocked?.Add(shift);
                        continue;
                    }
                    if(++attempts>Rules.PlacementAttempts) break;
                    stop.ThrowIfCancellationRequested();
                    writes++;
                    changed=true;
                    if(!a.SetPosition2(p[0]+shift.X,p[1]+shift.Y,p[2])) continue;
                    var moved=d!=null?Read(label.View,d,a):ReadHoleNote(label.View,note,label.linkedChamfer);
                    if(moved==null || !moved.LeaderCandidate || moved.Text!=label.Text || moved.type!=label.type ||
                        label.NativeChamfer!=null && Rules.ChamferCrowded(ChamferNeighbours(labels,a,moved.Bounds,step),
                                ChamferNeighbours(labels,a,label.Bounds,step)) ||
                            !RetainsLeader() || !protect && a.GetAttachedEntityCount3()!=attached || note!=null && !noteAllowed(note,label.linkedChamfer,a) ||
                        !SameLeaderCircle(old.Value,d!=null?ReadLeaderAnchor(d):moved.NoteTip()) ||
                        moved.SiteAt(body) is not Site next || Across(next,body) || next.Bent!=m.Site.Bent ||
                       label.type==swDimensionType_e.swRadialDimension && !Rules.KeepsRadialDirection(m.Site,next) ||
                        (label.type==swDimensionType_e.swChamferDimension || label.linkedChamfer) &&
                            (!Rules.KeepsChamferDirection(m.Site,next) ||
                             Math.Abs(m.Site.Run*next.SlopeRise-next.Run*m.Site.SlopeRise)>Rules.StationTolerance*Math.Abs(m.Site.Run) ||
                             labels.Any(o=>o!=label && moved.ChamferContact(o,body))) ||
                        (clear ? next.Side!=m.Site.Side || labels.Any(o=>o!=label &&
                            (o.CrossesText(moved.Bounds) || moved.CrossesWitness(o,body))) :
                            peer==null ? railConflict ? labels.Any(o=>o!=label && (moved.CrossesRail(o) ||
                                moved.CrossesWitness(o,body) || o.CrossesText(moved.Bounds))) :
                                next.Distance(next.Rail,next.Along)>=m.Site.Distance(m.Site.Rail,m.Site.Along) :
                            next.Side!=m.Site.Side || Rules.LeaderOffRail(next,peer.Site) ||
                         moved.CrossesLeader(peer.Label) && !moved.SharedCenterOnly(peer.Label) ||
                            Rules.LeaderReversed(next,peer.Site) || Rules.LeaderTooClose(next,peer.Site,step)) || body.Intersects(moved.Bounds,0) ||
                        Conflicts(label,moved.Bounds,labels,bodies,frame,title)>0 ||
                        !frame.Contains(moved.Envelope,ContactTolerance) ||
                        moved.Lines.Any(l=>title.Valid && l.Crosses(title) ||
                            bodies.Any(b=>b.View!=label.View && l.Crosses(b.Bounds))) ||
                        labels.Any(o=>o!=label && (moved.CrossesText(o.Bounds) || o.CrossesText(moved.Bounds) ||
                            moved.CrossesWitness(o,body) && !label.CrossesWitness(o,body) ||
                            moved.LineIntersects(o,body) && !label.LineIntersects(o,body)))) continue;
                    PluginDiagnosticLog.Record("引线折点",label.View.GetName2()+" · "+label.Text+" · "+next.Side+
                        " · "+(m.Site.Rail*1000).ToString("F3")+" → "+(next.Rail*1000).ToString("F3")+" 毫米");
                    label.AdoptPlacement(moved);
                    m.Site=next;
                    accepted++;
                    keep=true;
                    return true;
                }
            }
            catch(COMException ex) { PluginDiagnosticLog.Record("引线排版",ex.ToString()); }
            finally
            {
                if(changed && !keep)
                {
                    bool restored=false;
                    try
                    {
                        if(a.SetPosition2(p[0],p[1],p[2]))
                        {
                            var back=d!=null?Read(label.View,d,a):ReadHoleNote(label.View,note,label.linkedChamfer);
                            if(back!=null && back.SiteAt(body) is Site site)
                            {
                                restored=(verifyReturn==null || verifyReturn()) && back.Text==label.Text && Math.Abs(back.Position[0]-p[0])<=Rules.AlignmentTolerance &&
                                    Math.Abs(back.Position[1]-p[1])<=Rules.AlignmentTolerance;
                                label.AdoptPlacement(back);
                                m.Site=site;
                            }
                        }
                    }
                    catch(COMException ex) { PluginDiagnosticLog.Record("引线位置恢复",ex.ToString()); }
                    if(!restored && verifyReturn!=null)
                        throw new DrawingToolException("引线试排后未核实原位置，已停止保存该草稿。");
                    if(!restored) findings.Add("V23 「"+Rules.FindingLabel(label.Text)+"」引线原位置未核实，请检查落点与关联。");
                }
            }
            return false;
        }
    }

    // 单独换侧无解时才考虑平移。仅在新建主视图及其直接投影、剖视图内试排一次。
    internal static void ReserveNearLeader(IModelDoc2 doc,IView main,List<DrawingDimensionLabel> labels,
        (IView View,DrawingBounds Bounds)[] bodies,double border,DrawingBounds frame,DrawingBounds title,double step,
        Func<INote,bool,IAnnotation,bool> noteAllowed,List<string> findings,System.Threading.CancellationToken stop)
    {
        var body=bodies.FirstOrDefault(t=>t.View==main).Bounds;
        if(!body.Valid || labels.Any(l=>l.sourceDimension==null)) return;
        foreach(var label in labels.Where(l=>l.View==main && l.LeaderCandidate && l.type==swDimensionType_e.swDiameterDimension))
        {
            if(label.SiteAt(body) is not Site site || !site.Column || !Across(site,body) ||
                ReadLeaderAnchor(label.sourceDimension) is not { Radius:>0 } circle) continue;
            var sign=site.Sign;
            var near=sign>0 ? body.Left : body.Right;
            if(bodies.Any(t=>!t.Bounds.Valid || t.View!=main && (t.View.GetBaseView() as IView!=main ||
                t.View.GetDetail()!=null || t.View.IsBroken() || t.View.IsCropped() || (t.Bounds.X-body.X)*sign<=0))) continue;
            foreach(var rail in labels.Where(l=>l.View==main && l.movable && l.LinearAxis==1 && !l.Ordinate &&
                (near-l.Position[0])*sign>0))
            {
                var d=rail.sourceDimension;
                var a=rail.Annotation;
                if(Rules.ReadbackKey(d.GetNameForSelection(),main.GetName2(),out var model)==null || model ||
                    d.GetOverride() || d.DisplayAsChain || DrawingDimensioner.DimensionParameter(d)?.IsReference()!=true ||
                    ReadArrowSpan(d,1) is not { } span || Math.Abs(span.Start-body.Bottom)>ContactTolerance ||
                    Math.Abs(span.End-body.Top)>ContactTolerance || a.IsDangling() ||
                    a.GetAttachedEntities3() is not object[] refs || refs.Length!=2 || refs.Any(r=>r==null)) continue;
                var outer=sign>0 ? frame.Left : frame.Right;
                var far=sign>0 ? frame.Right : frame.Left;
                double Slack(DrawingBounds b)=>sign*(far-(sign>0?b.Right:b.Left));
                var space=Math.Min(bodies.Min(t=>Slack(t.Bounds)),labels.Min(l=>Slack(l.Envelope)));
                var delta=Rules.NearLeaderShift(sign*(near-outer),space,label.Bounds.Width,step,rail.Bounds.Width);
                if(!delta.HasValue) continue;
                var dx=sign*delta.Value;
                var target=outer+sign*(Rules.LeaderTextClearance+
                    (sign>0 ? rail.Position[0]-rail.Bounds.Left : rail.Bounds.Right-rail.Position[0]));
                var order=bodies.OrderBy(t=>t.View==main?0:1).ToArray();
                var origin=order.Select(t=>t.View.Position as double[]).ToArray();
                if(origin.Any(p=>p==null || p.Length<2)) continue;
                var keep=false;
                var saved=rail.Position;
                var holeRefs=label.Annotation.GetAttachedEntities3() as object[];
                if(holeRefs==null || holeRefs.Length==0 || holeRefs.Any(r=>r==null)) continue;
                bool SameHole()=>!label.Annotation.IsDangling() && label.Annotation.GetAttachedEntities3() is object[] now &&
                    now.Length==holeRefs.Length && holeRefs.All(now.Contains);
                bool Same()=>!a.IsDangling() && a.GetAttachedEntities3() is object[] now &&
                    now.Length==refs.Length && refs.All(now.Contains) && Rules.RetainsWitnesses(span,ReadArrowSpan(d,1));
                void Translate(double offset)
                {
                    for(int i=0;i<order.Length;i++)
                        order[i].View.Position=new[]{origin[i][0]+offset,origin[i][1]};
                    // SW 在暂停刷新时仍返回移动前的剖视标题范围，须在标题和轴测图排版前同步一次。
                    var canvas=doc.ActiveView as IModelView;
                    var paused=canvas?.EnableGraphicsUpdate==false;
                    try
                    {
                        if(paused) canvas.EnableGraphicsUpdate=true;
                        DrawingSheetLayout.RefreshPlacement(doc);
                        doc.GraphicsRedraw2();
                    }
                    finally { if(paused) canvas.EnableGraphicsUpdate=false; }
                }
                bool Located(double offset)=>order.All(t=>{
                    var b=DrawingBounds.Read(t.View).Inset(border);
                    return b.Valid && Math.Abs(b.X-t.Bounds.X-offset)<=Rules.AlignmentTolerance &&
                        Math.Abs(b.Y-t.Bounds.Y)<=Rules.AlignmentTolerance &&
                        Math.Abs(b.Width-t.Bounds.Width)<=Rules.AlignmentTolerance && Math.Abs(b.Height-t.Bounds.Height)<=Rules.AlignmentTolerance;
                });
                bool HitsTitle(DrawingBounds b)=>title.Valid && title.Intersects(b,-Rules.LayoutTitleGap);
                var shifted=order.Select(t=>(t.View,Bounds:t.Bounds.Offset(dx,0))).ToArray();
                if(shifted.Any(t=>HitsTitle(t.Bounds)) || labels.Any(l=>HitsTitle(l.Envelope.Offset(dx,0)) && !HitsTitle(l.Envelope))) continue;
                stop.ThrowIfCancellationRequested();
                try
                {
                    PluginDiagnosticLog.Record("V18 预留",main.GetName2()+" · "+dx+" · 总尺寸 "+target);
                    Translate(dx);
                    if(!Located(dx) || !a.SetPosition2(target,saved[1],saved[2]) || !Same()) return;
                    var moved=labels.Select(l=>Read(l.View,l.sourceDimension,l.Annotation)).ToArray();
                    var wall=moved[labels.IndexOf(rail)];
                    var hole=moved[labels.IndexOf(label)];
                    for(int i=0;i<moved.Length;i++)
                    {
                        var before=labels[i];
                        var after=moved[i];
                        if(after==null || after.Text!=before.Text || after.Annotation.IsDangling() ||
                            Math.Abs(after.Position[0]-(before==rail?target:before.Position[0]+dx))>Rules.AlignmentTolerance ||
                            Math.Abs(after.Position[1]-before.Position[1])>Rules.AlignmentTolerance)
                        {
                            PluginDiagnosticLog.Record("V18 投影回读",before.Text+" · "+(after?.Position[0]-before.Position[0]));
                            return;
                        }
                    }
                    var box=body.Offset(dx,0);
                    if(!frame.Contains(wall.Envelope,ContactTolerance) || HitsTitle(wall.Envelope) ||
                        moved.Any(o=>o!=wall && (o.RailConflict(wall) || o.CrossesText(wall.Bounds) ||
                            wall.CrossesText(o.Bounds) || o.CrossesWitness(wall,box) || o.CrossesRail(wall)))) return;
                    ArrangeLeaders(moved,shifted,frame,title,step,noteAllowed,findings,stop,hole);
                    if(!SameHole() || hole.SiteAt(box) is not Site end || Across(end,box) || end.Sign!=-sign || !end.Column ||
                        !SameLeaderCircle((circle.X+dx,circle.Y,circle.Radius),ReadLeaderAnchor(hole.sourceDimension)) ||
                        moved.Any(o=>o!=hole && (hole.CrossesWitness(o,box) || o.CrossesText(hole.Bounds)))) return;
                    labels.Clear();
                    labels.AddRange(moved);
                    keep=true;
                    PluginDiagnosticLog.Record("V18 近侧引出",main.GetName2()+" · "+hole.Text+" · "+end.Side);
                }
                catch(COMException ex) { PluginDiagnosticLog.Record("V18 试排",ex.ToString()); }
                finally
                {
                    if(!keep)
                    {
                        Translate(0);
                        if(!Located(0) || !a.SetPosition2(saved[0],saved[1],saved[2]) || !Same() ||
                            !label.Annotation.SetPosition2(label.Position[0],label.Position[1],label.Position[2]) ||
                            !SameHole() || !SameLeaderCircle(circle,ReadLeaderAnchor(label.sourceDimension)) ||
                            a.GetPosition() is not double[] wallBack || label.Annotation.GetPosition() is not double[] holeBack ||
                            Math.Abs(wallBack[0]-saved[0])>Rules.AlignmentTolerance ||
                            Math.Abs(wallBack[1]-saved[1])>Rules.AlignmentTolerance ||
                            Math.Abs(holeBack[0]-label.Position[0])>Rules.AlignmentTolerance ||
                            Math.Abs(holeBack[1]-label.Position[1])>Rules.AlignmentTolerance)
                            throw new DrawingToolException("视图组或引线试排后未能恢复，已停止保存该草稿。");
                    }
                }
                return;
            }
        }
    }

    private (double X,double Y,double Radius)? NoteTip()
    {
        if(Lines.Length==0) return null;
        var last=Lines[Lines.Length-1].Coordinates;
        return (last.U,last.V,0);
    }

    private bool CrossesWitness(DrawingDimensionLabel dimension,DrawingBounds body)
    {
        if(!Routed || Ordinate || isLinearDiameter || dimension.LinearAxis<0 ||
            !ReferenceEquals(View,dimension.View) || !NearLines(dimension.lineBounds)) return false;
        var vertical=dimension.LinearAxis==0;
        foreach(var line in dimension.Lines)
        {
            if(!line.Measurement(1-dimension.LinearAxis,out var edge,out var start,out var end)) continue;
            // 同一尺寸可能有多段尺寸线。只取与该界线相接的一段，文字位置不代表尺寸线。
            foreach(var r in dimension.railSegments)
            {
                if(edge<Math.Min(r.Start,r.End)-ContactTolerance || edge>Math.Max(r.Start,r.End)+ContactTolerance) continue;
                foreach(var leader in Lines)
                {
                    var p=leader.Coordinates;
                    if(vertical ? Rules.LeaderWitnessConflict(edge,start,end,r.Rail,body.Left,body.Bottom,
                        body.Right,body.Top,p.X,p.Y,p.U,p.V) :
                        Rules.LeaderWitnessConflict(edge,start,end,r.Rail,body.Bottom,body.Left,
                            body.Top,body.Right,p.Y,p.X,p.V,p.U)) return true;
                }
            }
        }
        return false;
    }

    internal static void ClearWitnesses(List<DrawingDimensionLabel> labels,
        IReadOnlyDictionary<IView,DrawingBounds> bodies,DrawingBounds frame,DrawingBounds title,
        Rules.LinearPitch pitch,System.Threading.CancellationToken stop)
    {
        var leaders=labels.Where(l=>l.Routed && !l.Ordinate && !l.isLinearDiameter).ToArray();
        if(leaders.Length==0 || !frame.Valid) return;
        foreach(var label in labels)
        {
            var axis=label.LinearAxis;
            if(axis<0 || !label.movable || label.sourceDimension is not IDisplayDimension d ||
                !bodies.TryGetValue(label.View,out var body) || !body.Valid ||
                !leaders.Any(l=>l.CrossesWitness(label,body))) continue;
            stop.ThrowIfCancellationRequested();
            try
            {
                // 仅移动新图中由两条实际边界确定的从动总尺寸。不更改尺寸链、设计引用或引线。
                if(Rules.ReadbackKey(d.GetNameForSelection(),label.View.GetName2(),out var model)==null || model ||
                    d.GetOverride() || d.DisplayAsChain || DrawingDimensioner.DimensionParameter(d)?.IsReference()!=true ||
                    ReadArrowSpan(d,axis) is not { } span ||
                    Math.Abs(span.Start-(axis==0?body.Left:body.Bottom))>ContactTolerance ||
                    Math.Abs(span.End-(axis==0?body.Right:body.Top))>ContactTolerance ||
                    label.Annotation.GetAttachedEntities3() is not object[] refs || refs.Length!=2 ||
                    !refs.All(e=>e is IEdge)) continue;
                var otherRails=labels.Where(o=>o!=label && o.View==label.View && o.LinearAxis==axis)
                    .SelectMany(o=>o.railSegments.Select(r=>r.Rail));
                var old=label.Position;
                var cross=1-axis;
                if(Rules.OppositeOverallRail(axis==0?body.Bottom:body.Left,axis==0?body.Top:body.Right,
                    old[cross],otherRails,pitch) is not double target) continue;
                TryVerifiedRail(label,labels,bodies,frame,title,pitch,target);
            }
            catch(COMException error) { PluginDiagnosticLog.Record("V24 尺寸界线核对",error.ToString()); }
        }
    }

    internal static bool TryVerifiedRail(DrawingDimensionLabel label,List<DrawingDimensionLabel> labels,
        IReadOnlyDictionary<IView,DrawingBounds> bodies,DrawingBounds frame,DrawingBounds title,
        Rules.LinearPitch pitch,double target)
    {
        var axis=label.LinearAxis;
        if(axis<0 || !label.movable || label.Ordinate || label.sourceDimension is not IDisplayDimension d ||
            !bodies.TryGetValue(label.View,out var body) || !body.Valid || !frame.Valid ||
            ReadArrowSpan(d,axis) is not { } span || label.Annotation.IsDangling() ||
            label.Annotation.GetAttachedEntities3() is not object[] refs || refs.Length!=2 ||
            refs.Any(r=>r==null)) return false;
        var cross=1-axis;
        var old=label.Position;
        var next=(double[])old.Clone();
        next[cross]=target-Rules.RailOffset(label.railSegments,old[cross],span.Start,span.End,pitch.Step);
        var box=label.Bounds.Offset(next[0]-old[0],next[1]-old[1]);
        if(!frame.Contains(box,0) || title.Valid && title.Intersects(box,0) ||
            bodies.Values.Any(b=>b.Intersects(box,0))) return false;
        var a=label.Annotation;
        bool SameReferences()=>!a.IsDangling() && a.GetAttachedEntities3() is object[] now &&
            now.Length==refs.Length && refs.All(now.Contains) && Rules.RetainsWitnesses(span,ReadArrowSpan(d,axis));
        var accepted=false;
        try
        {
            if(!a.SetPosition2(next[0],next[1],next[2]) || !SameReferences() ||
                Read(label.View,d,a) is not DrawingDimensionLabel moved || moved.Text!=label.Text ||
                moved.LinearAxis!=axis || Math.Abs(moved.Position[axis]-old[axis])>Rules.AlignmentTolerance ||
                !moved.railSegments.Any(r=>Math.Abs(r.Rail-target)<=Rules.TemplateRailTolerance) ||
                !frame.Contains(moved.Envelope,ContactTolerance) ||
                title.Valid && title.Intersects(moved.Envelope,0) ||
                bodies.Any(b=>b.Key!=label.View && b.Value.Intersects(moved.Envelope,0)) ||
                labels.Any(o=>o!=label && (o.Bounds.Intersects(moved.Bounds,-Rules.TextGap(o.View==label.View)) ||
                    o.CrossesText(moved.Bounds) || moved.CrossesText(o.Bounds) && !label.CrossesText(o.Bounds) ||
                    moved.RailConflict(o) || o.CrossesWitness(moved,body) || o.CrossesRail(moved) ||
                    o.View!=label.View && moved.LineIntersects(o)))) return false;
            label.AdoptPlacement(moved);
            accepted=true;
            PluginDiagnosticLog.Record("尺寸界线避让",label.View.GetName2()+" · "+label.Text+" · "+old[cross]+" → "+target);
        }
        finally
        {
            if(!accepted)
            {
                try
                {
                    if(!a.SetPosition2(old[0],old[1],old[2]) || !SameReferences() ||
                        a.GetPosition() is not double[] restored || Math.Abs(restored[cross]-old[cross])>Rules.AlignmentTolerance)
                        throw new DrawingToolException("尺寸界线试排后未核实原位置或引用，已停止保存该草稿。");
                }
                catch(COMException ex)
                {
                    PluginDiagnosticLog.Record("V24 回退",ex.ToString());
                    throw new DrawingToolException("尺寸界线试排未能恢复，已停止保存该草稿。");
                }
            }
        }
        return accepted;
    }

    private static void ReviewChamferSpace(List<DrawingDimensionLabel> labels,DrawingBounds[] bodies,
        DrawingBounds frame,DrawingBounds title,double step,string sheet,List<string> findings)
    {
        foreach(var item in labels.Where(l=>l.NativeChamfer!=null))
        {
            var near=ChamferNeighbours(labels,item.Annotation,item.Bounds,step);
            if(near<2 || DrawingDimensioner.NativeChamferRoute(item.NativeChamfer,item.Annotation,out var arrow)
                is not double[] path || path.Length<6 || path.Length%3!=0) continue;
            var k=path.Length-3;
            var dx=path[k-3]-path[k];
            var dy=path[k-2]-path[k+1];
            var len=Math.Sqrt(dx*dx+dy*dy);
            if(len>0 && item.ChamferSites(labels,bodies,frame,title,path[k],path[k+1],dx/len,dy/len,
                step,path,arrow).Any(s=>s.Conflicts==0 && Rules.ChamferCrowded(near,s.Near)))
                findings.Add(sheet+" · "+item.View.GetName2()+" · C40 倒角「"+Rules.FindingLabel(item.Text)+
                    "」附近尺寸密集，请核对同组较空的角点或外侧空位。");
        }
    }

    private static void ReviewLeaders(List<DrawingDimensionLabel> labels,(IView View,DrawingBounds Bounds)[] bodies,
        double step,string page,List<string> findings,bool historical)
    {
        foreach(var b in bodies.Where(b=>b.Bounds.Valid))
        {
            string Heading()=>page+" · "+b.View.GetName2()+" · ";
            var linear=labels.Where(l=>l.View==b.View && l.LinearAxis>=0).ToArray();
            foreach(var leader in labels.Where(l=>l.View==b.View && l.Routed))
            foreach(var dimension in linear)
                if(leader.CrossesWitness(dimension,b.Bounds))
                    findings.Add(Heading()+"V24 「"+Rules.FindingLabel(leader.Text)+"」引线与「"+
                        Rules.FindingLabel(dimension.Text)+"」的尺寸界线相交，请核对换侧空间。");
            foreach(var group in LeaderGroups(labels,b.View,b.Bounds,step,l=>findings.Add(Heading()+
                "V23 「"+Rules.FindingLabel(l.Text)+"」引线折点未核实，请检查原生引线。"),
                m=>findings.Add(Heading()+"V18 「"+Rules.FindingLabel(m.Label.Text)+"」引线横跨视图，请核对就近引出空间。")))
            {
                for(int i=1;i<group.Length;i++)
                {
                    var a=group[i-1].Site;
                    var c=group[i].Site;
                    var gap=Math.Abs(a.Rail-c.Rail);
                    void Report(string issue)=>findings.Add(Heading()+issue+"（"+Rules.FindingLabel(group[i-1].Label.Text)+
                        " / "+Rules.FindingLabel(group[i].Label.Text)+"）。");
                    if(Rules.LeaderTooClose(a,c,step)) Report("V25 同组引线间距不足，请按模板层距和完整文字高度或宽度核对");
                    if(historical) continue; // RV10 已检查净空和实际交叉，不要求按自动排版重排人工引线。
                    if(Rules.LeaderReversed(a,c)) Report("V17 标注顺序与落点相反，请检查引线是否交叉");
                    if(Rules.LeaderOffRail(a,c)) Report((a.Column?"V13 ":"V14 ")+(a.Bent!=c.Bent?"折点与近侧文字边":a.Bent?"折点":"近侧文字边")+
                            "相差 "+(gap*1000).ToString("0.##")+" 毫米，请核对是否需要分组避让");
                    if(i>1 && Math.Abs((c.Along-a.Along-Rules.LeaderPitch(c,a,step))-
                            (a.Along-group[i-2].Site.Along-Rules.LeaderPitch(a,group[i-2].Site,step)))>Rules.VisualGapTolerance)
                        Report("V15 同组间距不均，请核对多行文字与避让空间");
                }
            }
        }
    }
}
