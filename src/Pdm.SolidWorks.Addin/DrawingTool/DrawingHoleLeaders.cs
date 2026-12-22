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
    // 只对已按工艺分组的孔分区。其它孔用于判断混淆，不会加入候选组。
    private static Anchor[][] LeaderAreas(ViewGeometry g,Anchor[] holes)
    {
        if(holes.Length<2 || holes.Any(h=>h.Entity is not IEdge || h.Axis==null ||
            !EquivalentValue(h.Diameter,holes[0].Diameter) ||
            !g.Circles.Any(c=>ReferenceEquals(h.Entity,c.Entity)))) return Array.Empty<Anchor[]>();
        var other=g.Circles.Where(c=>c.Entity is IEdge && c.Axis!=null &&
            EquivalentValue(c.Diameter,holes[0].Diameter) && !holes.Any(h=>SameCenter(h,c)) &&
            g.OpeningFor(c).Wall!=null).Select(c=>(c.X,c.Y)).ToArray();
        if(other.Length==0) return Array.Empty<Anchor[]>();
        var regions=Rules.HoleRegions(holes.Select(h=>(h.X,h.Y)).ToArray(),other,holes[0].Diameter*g.Scale);
        return holes.Select((h,i)=>(h,Zone:regions[i])).GroupBy(p=>p.Zone).Select(set=>set.Select(p=>p.h).ToArray()).ToArray();
    }

    private static bool BranchCoverage(IAnnotation a,object[] attached,Anchor[][] areas)
    {
        if(areas.Length==0 || attached==null || attached.Length!=areas.Length || a.GetLeaderCount()!=areas.Length)
            return false;
        var covered=new HashSet<int>();
        foreach(var entity in attached)
        {
            if(entity is not IEdge edge || edge.GetCurve() is not ICurve curve || !curve.IsCircle() ||
                curve.CircleParams is not double[] axis) return false;
            int index=Array.FindIndex(areas,group=>group.Any(h=>Rules.SameOpening(h.Axis,axis)));
            if(index<0) return false;
            covered.Add(index);
        }
        return covered.Count==areas.Length;
    }

    private void ExtendGroupLeaders(ViewGeometry g,IDisplayDimension d,Anchor first,Anchor[] holes,List<string> issues)
    {
        var areas=LeaderAreas(g,holes);
        if(areas.Length<2 || !holes.Any(h=>ReferenceEquals(h.Entity,first.Entity))) return;
        var problem=g.View.GetName2()+" · H77 同规格孔分区交错，未核实各区原生引线，请核对代表孔。";
        if(!d.IsHoleCallout() || d.GetAnnotation() is not IAnnotation a || a.IsDangling() ||
            a.GetAttachedEntities3() is not object[] original || a.GetPosition() is not double[] {Length:>=2} position ||
            !Rules.HoleCountMatches(DisplayText(d),holes.Length))
        { issues?.Add(problem); return; }
        if(BranchCoverage(a,original,areas)) return;
        if(original.Length!=1 || a.GetLeaderCount()!=1 || !DetailRefersTo(a,first.Axis))
        { issues?.Add(problem); return; }
        var spec=NativeParts(d);
        var text=DisplayText(d);
        var refs=new List<object>{original[0]};
        var obstacles=ThreadObstacles(g).Where(l=>!ReferenceEquals(l.Annotation,a)).ToArray();
        var box=DrawingDimensionLabel.Read(g.View,d,a)?.Bounds ?? default;
        if(!box.Valid) { issues?.Add(problem); return; }
        foreach(var area in areas.Where(group=>!group.Any(h=>ReferenceEquals(h.Entity,first.Entity))))
        {
            var best=(from h in area
                      let distance=Math.Sqrt(Math.Pow(position[0]-h.X,2)+Math.Pow(position[1]-h.Y,2))
                      let ratio=h.Diameter*g.Scale/(2*distance)
                      where ratio>0 && ratio<1
                      let score=obstacles.Sum(o=>o.RouteInterference(h.X+(position[0]-h.X)*ratio,
                          h.Y+(position[1]-h.Y)*ratio,position[0],position[1],box))
                      where score==0
                      orderby distance select h).FirstOrDefault();
            if(best.Entity==null) { issues?.Add(problem); return; }
            refs.Add(best.Entity);
        }
        // 只试一次。SW 版本不支持或重算后数量变化均恢复原孔口，禁止改动用户原件。
        bool Intact()=>!a.IsDangling() && d.IsHoleCallout() && !d.GetOverride() && NativeParts(d)==spec &&
            DisplayText(d)==text && DetailRefersTo(a,first.Axis);
        var accepted=false;
        try
        {
            accepted=a.SetAttachedEntities(refs.ToArray()) && Intact() &&
                a.GetAttachedEntities3() is object[] result && BranchCoverage(a,result,areas);
        }
        catch(COMException ex) { RecordNativeAnnotation("多引线关联",g.View,ex); }
        finally
        {
            if(!accepted)
            {
                bool Original()=>a.GetLeaderCount()==1 && a.GetAttachedEntityCount3()==1 && Intact();
                if(!Original())
                {
                    a.SetAttachedEntities(original);
                    if(!Original()) throw new DrawingToolException("多引线未能恢复原孔口及规格，本张图不提交。");
                }
                issues?.Add(problem);
            }
        }
    }

    // H78 保留独立直径公差。仅从同一圆柱壁的入口、终止圆在轴向剖面中的真实顶点量深。
    private readonly List<(ViewGeometry Parent,HoleProfile Hole)> pendingFitDepths=new();

    private bool QueueBlindDepth(ViewGeometry parent,Anchor rim)
    {
        if(Profile(parent,rim) is not HoleProfile hole || hole.ExitCircle==null ||
            hole.End is not (Rules.HoleEnd.Flat or Rules.HoleEnd.DrillPoint) || !(hole.Depth>Rules.StationTolerance)) return false;
        if(!pendingFitDepths.Any(item=>Equals(item.Hole.Wall,hole.Wall) &&
            Rules.SameOpening(item.Hole.Rim.Axis,hole.Rim.Axis))) pendingFitDepths.Add((parent,hole));
        return true;
    }

    private bool SplitFitDepth(ViewGeometry parent,HoleProfile hole,ViewGeometry cut,bool create)
    {
        var axis=hole.Rim.Axis;
        if(hole.End is not (Rules.HoleEnd.Flat or Rules.HoleEnd.DrillPoint) ||
            axis==null || hole.ExitCircle==null || cut.View==parent.View ||
            !ReferenceEquals(cut.View.ReferencedDocument,parent.View.ReferencedDocument) ||
            cut.View.ReferencedConfiguration!=parent.View.ReferencedConfiguration ||
            !AxialProjection(cut.View,axis,out var horizontal,out _) ||
            (cut.View.GetSection() is IDrSection line ? !CutPasses(parent.View,line,axis) :
                cut.View.GetBreakOutSectionCount()==0)) return false;
        var start=ProjectSectionRim(parent,cut,axis,axis[6],horizontal);
        var end=ProjectSectionRim(parent,cut,hole.ExitCircle,axis[6],horizontal);
        if(start.Length!=2 || end.Length!=2) return false;
        var along=horizontal?0:1;
        var a=start[0][along];
        var b=end[0][along];
        if(!EquivalentValue(Math.Abs(a-b)/cut.Scale,hole.Depth)) return false;
        var candidates=cut.Lines.Where(l=>l.Aligned(horizontal) && l.Entity is IEdge)
            .Select(l=>(From:SectionRimVertex(l,(IEdge)l.Entity,axis,axis[6],start),
                To:SectionRimVertex(l,(IEdge)l.Entity,hole.ExitCircle,axis[6],end),At:l.Start[1-along]))
            .Where(w=>w.From!=null && w.To!=null && !ReferenceEquals(w.From,w.To)).ToArray();
        if(candidates.Length!=2 || !EquivalentValue(Math.Abs(candidates[0].At-candidates[1].At)/cut.Scale,hole.Rim.Diameter))
            return false;
        var type=horizontal?swDimensionType_e.swHorLinearDimension:swDimensionType_e.swVertLinearDimension;
        foreach(var wall in candidates)
            if(cut.HasDatumDimension(hole.Depth,type,wall.From,wall.To)) return true;
        if(!create) return false;
        var selected=candidates[0];
        return AddLinear(cut,selected.From,selected.To,hole.Depth,horizontal,Offset,fromDatum:true,midpoint:(a+b)/2,
            verify:d=>SectionWitness(d,horizontal,a,b,selected.At,lastContact:selected.At));
    }

    private void CompleteFitDepths(ViewGeometry[] views,List<string> findings)
    {
        foreach(var (parent,hole) in pendingFitDepths)
        {
            stop.ThrowIfCancellationRequested();
            try
            {
                bool Measure(ViewGeometry shape)=>SplitFitDepth(parent,hole,shape,true);
                if(SheetModelViews((IDrawingDoc)document).Where(v=>v.GetSection()!=null || v.GetBreakOutSectionCount()!=0)
                    .Any(v=>Measure(ReadGeometry(v,true,partCoordinates:true)))) continue;
                if(sectionEvidence.Count<Rules.NormalSectionCount &&
                    (TryInPlace(parent,hole.Rim,hole.ExitCircle,views,Measure) ||
                     TryPartialSection(parent,hole.Rim,Measure))) continue;
            }
            catch(COMException ex) { RecordNativeAnnotation("盲孔深度",parent.View,ex); }
            findings.Add(parent.View.GetName2()+" · H78 已保留孔径及原有公差，未核实独立有效深度，请核对剖面。");
        }
        pendingFitDepths.Clear();
    }

    private void CheckGroupLeaders(ViewGeometry g,Anchor[] holes,IDisplayDimension d,string label,List<string> findings)
    {
        if(holes.Length<2 || !audit.Callout(d) || audit.Annotation(d) is not IAnnotation a ||
            !Rules.HoleCountMatches(CheckedText(d),holes.Length)) return;
        var areas=LeaderAreas(g,holes);
        if(areas.Length>1 && !BranchCoverage(a,audit.Attached(a),areas))
            findings.Add(label+" · H77 交错孔组的引线未能逐区核实，请检查孔口归属和数量。");
    }
}
