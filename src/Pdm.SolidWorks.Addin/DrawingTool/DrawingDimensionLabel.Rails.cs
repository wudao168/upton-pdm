using System;
using System.Collections.Generic;
using System.Linq;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using Rules=Upton.Pdm.SolidWorks.Drawing.DrawingAnnotationRules;
using Span=Upton.Pdm.SolidWorks.Drawing.DrawingDimensioner.LinearSpan;

namespace Upton.Pdm.SolidWorks.Drawing;

internal sealed partial class DrawingDimensionLabel
{
    // D84 仅在短尺寸上读取原生箭头位置。智能或随文档时由 SW 处理外翻，不写箭头属性。
    internal static bool CanCenterOnRail(Span span,double width,Rules.LinearPitch pitch) =>
        CanCenterOnRail(span.Dimension,span.Length,width,pitch);

    private static bool CanCenterOnRail(IDisplayDimension dimension,double length,double width,Rules.LinearPitch pitch)
    {
        if(!Rules.CanCenterLinear(length,width)) return false;
        if(Rules.CanCenterLinear(length,width,pitch.Arrow,true)) return true;
        try
        {
            return dimension.ArrowSide!=(int)swDimensionArrowsSide_e.swDimArrowsInside;
        }
        catch(System.Runtime.InteropServices.COMException error)
        {
            PluginDiagnosticLog.Record("尺寸箭头位置",error.ToString());
            return false;
        }
    }

    // 同一份纸面规划供生成和只读自检使用。只对已被挤占的独立组试算对侧位置。
    internal static void ReviewRailSides(IView view,DrawingBounds body,IEnumerable<Span> source,
        IReadOnlyList<DrawingDimensionLabel> labels,DrawingBounds[] bodies,DrawingBounds page,DrawingBounds title,
        Rules.LinearPitch pitch,List<string> findings=null)
    {
        if(!body.Valid || !page.Valid || labels.Any(l=>l.View==view && l.Ordinate)) return;
        var byAnnotation=labels.Where(l=>l.View==view && l.Annotation!=null)
            .GroupBy(l=>l.Annotation).ToDictionary(g=>g.Key,g=>g.First());
        foreach(var axis in source.Where(s=>s.Outside(body)).GroupBy(s=>s.Horizontal))
        {
            var along=axis.Key?0:1;
            var cross=1-along;
            var rails=axis.ToArray();
            if(rails.Any(s=>s.ChainAnchor!=null || s.Annotation==null || !byAnnotation.ContainsKey(s.Annotation))) continue;
            var inks=rails.Select(s=>byAnnotation[s.Annotation]).ToArray();
            bool Crossing(DrawingDimensionLabel a,DrawingDimensionLabel b)=>a!=b &&
                Equals(a.View,b.View) && a.LinearAxis==along && b.LinearAxis==along &&
                !a.Ordinate && !b.Ordinate && (a.LineIntersects(b,body) || b.LineIntersects(a,body));
            var widths=inks.Select(l=>axis.Key?l.Bounds.Width:l.Bounds.Height).ToArray();
            var biases=inks.Select((l,i)=>l.RailBias(rails[i],pitch.Step)).ToArray();
            int[] Layers(int[] ids)=>Rules.VisualLayers(ids.Select(i=>(rails[i].Start,rails[i].End)).ToArray(),
                ids.Select(i=>widths[i]).ToArray(),pitch.Arrow);
            double Edge(bool high)=>axis.Key ? (high?body.Top:body.Bottom) : (high?body.Right:body.Left);
            DrawingBounds At(int i,bool high,int level)
            {
                var ink=inks[i];
                var shift=Edge(high)+(high?1:-1)*pitch.At(level)-biases[i]-ink.Position[cross];
                return ink.Bounds.Offset(axis.Key?0:shift,axis.Key?shift:0);
            }
            bool Blocked(DrawingBounds box)=>!page.Contains(box,0) || title.Valid && title.Intersects(box,0) ||
                bodies.Any(b=>b.Valid && b.Intersects(box,0));
            bool moved=false;
            foreach(var side in rails.Select((s,i)=>(high:s.Side(body),i)).GroupBy(e=>e.high).OrderByDescending(g=>g.Count()))
            {
                if(moved) break;
                var high=side.Key;
                var ids=side.Select(e=>e.i).ToArray();
                var other=Enumerable.Range(0,rails.Length).Where(i=>rails[i].Side(body)!=high).ToArray();
                var levels=Layers(ids);
                var prior=Layers(other);
                var crowded=ids.Select((i,k)=>
                {
                    var box=At(i,high,levels[k]);
                    return Blocked(box) || labels.Any(l=>Crossing(inks[i],l) || l.View!=view &&
                        (l.Bounds.Intersects(box,-Rules.NeighbourTextGap) || l.CrossesText(box)));
                }).ToArray();
                if(!crowded.Any(x=>x)) continue;
                foreach(var group in Rules.IndependentRails(ids.Select(i=>(rails[i].Start,rails[i].End)).ToArray()))
                {
                    if(!group.Any(k=>crowded[k])) continue;
                    var members=group.Select(k=>ids[k]).ToArray();
                    if(members.Any(i=>!inks[i].movable || inks[i].LinearAxis!=along ||
                        rails[i].WitnessLines.Length==0 || rails[i].Annotation.IsDangling() ||
                        rails[i].Dimension.GetOverride() || !rails[i].Dimension.ShowDimensionValue)) continue;
                    var combined=other.Concat(members).ToArray();
                    var target=Layers(combined);
                    if(!prior.SequenceEqual(target.Take(other.Length))) continue;
                    var moving=new HashSet<DrawingDimensionLabel>(members.Select(i=>inks[i]));
                    var boxes=members.Select((i,k)=>At(i,!high,target[other.Length+k])).ToArray();
                    if(boxes.Any(box=>Blocked(box) || labels.Any(l=>!moving.Contains(l) &&
                        (l.Bounds.Intersects(box,-Rules.TextGap(l.View==view)) || l.CrossesText(box)))) ||
                        boxes.Where((box,k)=>boxes.Take(k).Any(b=>b.Intersects(box,-Rules.NeighbourTextGap))).Any()) continue;
                    var description=string.Join("、",members.Select(i=>inks[i].Text));
                    var crossing=moving.SelectMany(ink=>labels.Where(peer=>Crossing(ink,peer))
                        .Select(peer=>(Ink:ink,Peer:peer))).ToArray();
                    if(findings!=null)
                    {
                        findings.Add(view.GetName2()+(crossing.Length>0?" · D86 尺寸界线有交叉，请核对分侧净空（":
                            " · D86 本侧空间不足，建议核对整组换侧（")+description+"）。");
                        moved=true;
                        break;
                    }
                    // 不逐个提交。全部原生位置、两端读数及净空核实后再更新布局快照。
                    var changed=new List<(int Index,DrawingDimensionLabel Ink)>();
                    int attempted=0;
                    try
                    {
                        foreach(var i in members)
                        {
                            var label=inks[i];
                            var attached=label.Annotation.GetAttachedEntities3() as object[];
                            if(attached==null || attached.Length==0) break;
                            var p=(double[])label.Position.Clone();
                            var box=boxes[attempted++];
                            p[cross]+=axis.Key?box.Y-label.Bounds.Y:box.X-label.Bounds.X;
                            if(!label.Annotation.SetPosition2(p[0],p[1],p[2])) break;
                            var current=Read(view,rails[i].Dimension,label.Annotation);
                            if(current==null || current.Text!=label.Text || label.Annotation.IsDangling() ||
                                label.Annotation.GetAttachedEntities3() is not object[] after || after.Length!=attached.Length ||
                                !attached.All(after.Contains) ||
                                Math.Abs(current.Position[cross]-p[cross])>Rules.TemplateRailTolerance ||
                                !Rules.RetainsWitnesses((rails[i].Start,rails[i].End),ReadArrowSpan(rails[i].Dimension,along)) ||
                                Blocked(current.Bounds) || labels.Any(l=>!moving.Contains(l) &&
                                    (l.Bounds.Intersects(current.Bounds,-Rules.TextGap(l.View==view)) ||
                                     l.CrossesText(current.Bounds) || current.CrossesText(l.Bounds))) ||
                                changed.Any(c=>c.Ink.Bounds.Intersects(current.Bounds,-Rules.NeighbourTextGap) ||
                                    c.Ink.CrossesText(current.Bounds) || current.CrossesText(c.Ink.Bounds))) break;
                            changed.Add((i,current));
                        }
                        if(changed.Count!=members.Length) continue;
                        var updated=changed.ToDictionary(c=>inks[c.Index],c=>c.Ink);
                        var beforeCrossings=crossing.Length;
                        var remaining=updated.Values.Sum(ink=>labels.Count(peer=>
                            Crossing(ink,updated.TryGetValue(peer,out var next)?next:peer)));
                        if(remaining>0 && remaining>=beforeCrossings) continue;
                        foreach(var c in changed)
                        {
                            inks[c.Index].AdoptPlacement(c.Ink);
                            rails[c.Index].Position=c.Ink.Position;
                        }
                        moved=true;
                        PluginDiagnosticLog.Record("尺寸整组换侧",description);
                        break;
                    }
                    finally
                    {
                        if(!moved)
                        {
                            bool restored=true;
                            for(int j=attempted-1;j>=0;j--)
                            {
                                var ink=inks[members[j]];
                                var p=ink.Position;
                                restored &= ink.Annotation.SetPosition2(p[0],p[1],p[2]);
                            }
                            if(!restored) throw new DrawingToolException("尺寸组换侧未能完整恢复，请核对原始位置，草稿未提交。");
                        }
                    }
                }
            }
        }
    }
}
