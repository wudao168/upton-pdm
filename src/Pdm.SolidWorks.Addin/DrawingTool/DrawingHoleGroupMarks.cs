using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using R=Upton.Pdm.SolidWorks.Drawing.DrawingAnnotationRules;

namespace Upton.Pdm.SolidWorks.Drawing;

internal sealed partial class DrawingDimensioner
{
    private sealed class MarkGroup
    {
        internal Anchor[] Holes;
        internal IFace2 Face;
        internal string ModelSpec,Text;
        internal double Diameter;

        internal bool Native;
    }
    private readonly Dictionary<IView,List<MarkGroup>> markGroups=new();
    private readonly List<(string View,string Tag,double[] Axis)> markedRims=new();

    private void CollectMarkGroup(ViewGeometry geometry,Anchor[] holes,IFace2 face,string spec,double bore=0)
    {
        if(holes.Length==0 || face==null || holes.Any(h=>h.Axis==null || !(h.Entity is IEdge))) return;
        if(!markGroups.TryGetValue(geometry.View,out var list))
            markGroups.Add(geometry.View,list=new List<MarkGroup>());
        list.Add(new MarkGroup{Holes=holes,Face=face,ModelSpec=spec,Diameter=bore>0?bore:holes[0].Diameter});
    }

    internal void MarkAmbiguousHoles(IView[] views,IReadOnlyList<DrawingDimensionLabel> labels,List<string> findings)
    {
        int number=1;
        var placed=new List<DrawingBounds>();
        foreach(var view in views)
        {
            if(!markGroups.TryGetValue(view,out var all) || all.Count<2) continue;
            if(faceTables.TryGetValue(view,out var plan))
                all=all.Where(group=>!group.Holes.Any(h=>plan.Rims.Any(r=>R.SameOpening(r,h.Axis)))).ToList();
            if(all.Count<2) continue;
            var viewLabels=labels.Where(l=>l.View==view).ToArray();
            var name=view.GetName2();
            string problem=name+" · H36 同径孔的组号或孔口关联未核实，请按加工面核对孔组。";
            try
            {
                var families=all.GroupBy(g=>R.GroupDiameter(g.Diameter,g.ModelSpec)).Where(g=>g.Count()>1).ToArray();
                if(families.Length==0) continue;
                if((view.GetNotes() as object[] ?? Array.Empty<object>()).OfType<INote>().Any(n=>R.IsGroupMark(n.GetText())))
                { findings.Add(problem);continue; }
                var transform=view.ModelToViewTransform;
                double scale=view.ScaleDecimal;
                foreach(var family in families)
                {
                    var groups=family.Where(g=>family.Any(o=>o!=g &&
                        R.NeedsRimMarks(g.Holes.Length,o.Holes.Length,g.Holes[0].Diameter,o.Holes[0].Diameter,scale))).ToArray();
                    if(groups.Length<2) continue;
                    if(!groups.Skip(1).Any(g=>g.ModelSpec!=groups[0].ModelSpec || !ReferenceEquals(g.Face,groups[0].Face)) &&
                        viewLabels.Length<2) continue;
                    foreach(var g in groups)
                    {
                        var candidates=viewLabels.Where(l=>R.GroupDescription(l.Text,g.Holes.Length) &&
                            g.Holes.Any(h=>DetailRefersTo(l.Annotation,h.Axis))).ToArray();
                        if(candidates.Length!=1) continue;
                        var d=candidates[0];
                        g.Text=d.Text;

                        g.Native=d.Annotation.GetSpecificAnnotation() is IDisplayDimension dim && dim.IsHoleCallout();

                    }
                    if(!groups.All(g=>g.Text!=null))
                    {
                        if(groups.Any(g=>g.Text!=null) && groups.Any(g=>g.ModelSpec!=groups[0].ModelSpec)) findings.Add(problem);
                        continue;
                    }
                    groups=groups.Where(g=>groups.Any(o=>o!=g &&
                        R.NeedsRimMarks(g.Holes.Length,o.Holes.Length,g.Holes[0].Diameter,o.Holes[0].Diameter,scale) &&
                        R.DifferentGroup(g.ModelSpec,o.ModelSpec,g.Text,o.Text,ReferenceEquals(g.Face,o.Face)))).ToArray();
                    if(groups.Length<2) continue;
                    var rims=groups.SelectMany(g=>g.Holes).ToArray();
                    if(rims.GroupBy(h=>h.Entity).Any(x=>x.Count()>1)){findings.Add(problem);continue;}
                    var points=rims.Select(h=>Project(h.Axis,null,transform)).ToArray();
                    if(points.Any(p=>p==null || p.Length<2)){findings.Add(problem);continue;}
                    var draft=new List<(IAnnotation Annotation,string Tag,double[] Axis,DrawingBounds Box)>();
                    bool complete=false;
                    try
                    {
                        bool Add(Anchor h,string tag,bool native)
                        {
                            var p=points[Array.IndexOf(rims,h)];
                            double radius=h.Diameter*scale/2;
                            document.ClearSelection2(true);
                            if(!view.SelectEntity(h.Entity,false) ||
                                DrawingSheetLayout.PlaceNativeAnnotation(document,()=>document.InsertNote(tag)) is not INote note) return false;
                            if(note.GetAnnotation() is not IAnnotation a) throw new DrawingToolException("无法核实孔组注释，已停止保存草稿。");
                            draft.Add((a,tag,h.Axis,default));
                            // 孔组代号必须能在孔旁直接辨认，不强制覆盖注释的文档引线。
                            if(a.GetLeaderCount()!=0) return false;
                            var height=note.GetHeight();
                            if(!(height>0)) return false;
                            var width=R.InkWidth(tag,height);
                            foreach(var pt in R.GroupPositions(p[0],p[1],radius,width,height,p[1]<points.Average(c=>c[1])-R.StationTolerance,native))
                            {
                                var box=new DrawingBounds(pt.X-width/2,pt.Y-height/2,pt.X+width/2,pt.Y+height/2);
                                if(!page.Contains(box,0) || title.Valid && title.Intersects(box,0) ||
                                    viewLabels.Any(l=>l.CrossesText(native ? box : new DrawingBounds(box.Left,box.Bottom-height*.18,box.Right,box.Top-height*.36))) ||
                                    labels.Any(l=>box.Intersects(l.Bounds,-.0002)) ||
                                    placed.Any(b=>box.Intersects(b,-.0002)) || draft.Any(d=>d.Box.Valid && box.Intersects(d.Box,-.0002)) ||
                                    points.Any(c=>c!=p && Math.Sqrt(Math.Pow(pt.X-c[0],2)+Math.Pow(pt.Y-c[1],2))<=
                                        Math.Sqrt(Math.Pow(pt.X-p[0],2)+Math.Pow(pt.Y-p[1],2))+.0001)) continue;
                                draft[draft.Count-1]=(a,tag,h.Axis,box);
                                bool ok=a.SetPosition2(box.Left,box.Top,0) && !a.IsDangling() && DetailRefersTo(a,h.Axis);
                                PluginDiagnosticLog.Record("孔组标识",name+" "+tag+" 孔口 "+p[0]+","+p[1]+" -> "+pt.X+","+pt.Y+" 关联 "+ok+" "+a.GetAttachedEntityCount3());
                                return ok;
                            }
                            return false;
                        }
                        int next=number;
                        complete=true;
                        foreach(var g in groups.OrderBy(g=>R.GroupOrder(g.Text)).ThenBy(g=>g.ModelSpec,StringComparer.Ordinal))
                        {
                            var tag="K"+next++;
                            if(!g.Holes.All(h=>Add(h,tag,g.Native)))
                            {complete=false;break;}
                        }
                        if(!complete){findings.Add(problem);continue;}
                        number=next;
                        foreach(var item in draft){placed.Add(item.Box);markedRims.Add((name,item.Tag,item.Axis));}
                    }
                    catch {complete=false;throw;}
                    finally
                    {
                        document.ClearSelection2(true);
                        if(!complete) foreach(var item in draft)
                            if(!item.Annotation.Select3(false,null) || !document.Extension.DeleteSelection2(0))
                                throw new DrawingToolException("未能安全撤除不完整的孔组标识，草稿未保存。");
                    }
                }
            }
            catch(COMException ex){RecordNativeAnnotation("孔组标识",view,ex); findings.Add(problem);}
        }
        markGroups.Clear();
    }

    private void VerifyGroupMarks(DrawingReadback saved,List<string> findings)
    {
        if(markedRims.Count==0)return;
        var pending=markedRims.ToList();
        foreach(var v in saved.Pages.SelectMany(s=>s.OfType<IView>()))
        {
            var name=v.GetName2();
            if(!pending.Any(p=>p.View==name))continue;
            foreach(var n in saved.Notes(v))
            {
                var tag=n.GetText();
                if(!R.IsGroupMark(tag) || n.GetAnnotation() is not IAnnotation a || a.IsDangling())continue;
                int i=pending.FindIndex(p=>p.View==name && p.Tag==tag && DetailRefersTo(a,p.Axis));
                if(i>=0)pending.RemoveAt(i);
            }
        }
        foreach(var g in pending.GroupBy(p=>p.View))
            findings.Add(g.Key+" · H37 复开后有 "+g.Count()+" 处孔组标识未关联原孔口，请核对。");
    }
}
