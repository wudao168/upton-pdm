using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using SolidWorks.Interop.sldworks;
using Rules=Upton.Pdm.SolidWorks.Drawing.DrawingAnnotationRules;

namespace Upton.Pdm.SolidWorks.Drawing;

internal sealed partial class DrawingDimensioner
{
    // H79 两根轴均在剖切面内。小孔的两条真实侧壁从入口延伸到大孔的近侧母线。
    // 交点只用于剖切范围，绝不把到轴距离写成钻深或螺纹深度。
    private static bool ExposesIntersection(ViewGeometry section,Anchor rim,double[] bore,double[] junction)
    {
        if(section.View.ModelToViewTransform?.ArrayData is not double[] m ||
            !Rules.AxialProjection(rim.Axis,m,out var horizontal,out var center) ||
            !Rules.AxialProjection(bore,m,out var crossX,out var crossCenter) || horizontal==crossX ||
            Rules.ProjectPoint(rim.Axis,m) is not double[] entry ||
            Rules.ProjectPoint(junction,m) is not double[] target || !(section.Scale>0)) return false;
        var u=horizontal?0:1;
        var v=1-u;
        var start=entry[u];
        var end=target[u]-Math.Sign(target[u]-start)*bore[6]*section.Scale;
        var radius=rim.Diameter*section.Scale/2;
        var epsilon=Rules.StationTolerance*section.Scale;
        bool Near(double a,double b)=>Math.Abs(a-b)<=epsilon;
        if(!Near(crossCenter,target[u]) || !Near(center,target[v])) return false;
        bool Meets(double side,int direction)
        {
            var wall=section.Lines.Any(l=>l.Entity is IEdge && l.Aligned(horizontal) &&
                Near(l.Start[v],side) && Near(l.End[v],side) &&
                (Near(l.Start[u],start) && Near(l.End[u],end) || Near(l.End[u],start) && Near(l.Start[u],end)));
            return wall && section.Lines.Any(l=>l.Entity is IEdge && l.Aligned(crossX) &&
                Near(l.Start[u],end) && Near(l.End[u],end) &&
                (Near(l.Start[v],side) && direction*(l.End[v]-side)>epsilon ||
                 Near(l.End[v],side) && direction*(l.Start[v]-side)>epsilon));
        }
        return Meets(center-radius,-1) && Meets(center+radius,1);
    }

    private void ReviewCrossCuts(ViewGeometry[] views,List<string> findings,IView[] saved=null,List<DirectedHole> ports=null)
    {
        // 生成与只读检查均按当前视图、模型和配置核实。只读检查不建剖面，不复用生成时的边。
        var seen=new HashSet<IFace2>();
        var shapes=new Dictionary<IView,ViewGeometry>();
        IView[] cuts=null;
        var inspected=new HashSet<DirectedHole>();
        IEnumerable<(Anchor Rim,double[] Bore)> Entrances(ViewGeometry g)
        {
            if(ports!=null)
            {
                foreach(var item in ports.Where(p=>p.Curved && p.Intersection && !inspected.Contains(p)))
                    if(DirectedRim(g,item) is Anchor rim && inspected.Add(item)) yield return (rim,item.Bore);
                yield break;
            }
            foreach(var h in g.Circles)
            {
                if(h.Entity is not IEdge || h.Axis==null || h.Diameter<=0 ||
                    g.Profiles.TryGetValue(h.Entity,out var known) && known!=null) continue;
                var opening=g.OpeningFor(h);
                if(opening.Face!=null && opening.Wall!=null && seen.Add(opening.Wall) &&
                    MeetsBore(opening.Face,opening.Wall,h.Axis,out var bore)) yield return (h,bore);
            }
        }
        foreach(var g in SectionMothers(views,item=>item.View))
        {
            if(ports==null && g.Circles.Count==0) continue;
            try
            {
                foreach(var (h,bore) in Entrances(g))
                {
                    stop.ThrowIfCancellationRequested();
                    var name=g.View.GetName2()+(ports==null?" · H79 Ø":" · H85 Ø")+Millimetres(h.Diameter);
                    if(bore==null || !Rules.CrossStation(h.Axis,bore,out var junction))
                    {
                        findings.Add(name+" 交汇位置未能同面核实，请分别核对两孔轴线和实际终止。");
                        continue;
                    }
                    bool Shows(ViewGeometry shape)=>ExposesIntersection(shape,h,bore,junction);
                    bool Related(IView v)=>v!=g.View && ReferenceEquals(v.ReferencedDocument,g.View.ReferencedDocument) &&
                        v.ReferencedConfiguration==g.View.ReferencedConfiguration;
                    bool Visible(IView v)
                    {
                        if(!Related(v) || (v.GetSection() is IDrSection cut ?
                            !CutPasses(g.View,cut,h.Axis) : v.GetBreakOutSectionCount()==0)) return false;
                        if(!shapes.TryGetValue(v,out var shape)) shapes[v]=shape=ReadGeometry(v,true,partCoordinates:true);
                        return Shows(shape);
                    }
                    cuts??=saved ?? SheetModelViews((IDrawingDoc)document).ToArray();
                    if(cuts.Any(Visible)) continue;
                    if(saved==null && sectionEvidence.Count<Rules.NormalSectionCount &&
                        Rules.AxialProjection(bore,g.View.ModelToViewTransform?.ArrayData as double[],out var alongX,out _))
                    {
                        var sides=views.Where(side=>Related(side.View) &&
                            AxialProjection(side.View,bore,out _,out _)).ToArray();
                        var range=new Rules.CutRange(!alongX,0,0,1,1);
                        var made=TryInPlace(g,h,junction,sides,Shows) ||
                            TrySection(g,h,Shows,true,out _,range,true,fullOnly:true);
                        shapes.Clear();
                        cuts=null;
                        if(made) continue;
                    }
                    findings.Add(name+" 未核实过轴剖面及两孔交汇轮廓，请检查局部剖视或全剖及加工终止。");
                }
            }
            catch(COMException ex)
            {
                RecordNativeAnnotation("相交孔剖视",g.View,ex);
                findings.Add((ports==null?"H79":"H85")+" 相交孔的剖视及终止面未能完整核实。");
            }
        }
        if(ports!=null)
            foreach(var hole in ports.Where(p=>p.Curved && p.Intersection && !inspected.Contains(p)))
                findings.Add("H85 "+hole.Source+" 未核实相交孔入口，请补过孔轴的剖面并检查交汇轮廓。");
    }
}
