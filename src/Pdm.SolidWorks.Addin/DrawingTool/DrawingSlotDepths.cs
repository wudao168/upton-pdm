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
    // H82 只读取实际关联到槽的控制项，每视图建一次索引。普通定位量不参与规格分组。
    private Dictionary<object,List<string>> SlotControls(ViewGeometry view,IEnumerable<object> edges)
    {
        var selected=new HashSet<object>(edges);
        var byEdge=new Dictionary<object,List<string>>();
        foreach(var d in view.OriginalDimensions)
        {
            var a=audit==null?d.GetAnnotation() as IAnnotation:audit.Annotation(d);
            if(a==null || a.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden ||
                (audit?.Dangling(a)??a.IsDangling())) continue;
            var refs=audit?.Attached(a)??a.GetAttachedEntities3() as object[];
            if(refs==null || !refs.Any(selected.Contains)) continue;
            var tokens=new List<string>();
            var call=audit?.Callout(d)??d.IsHoleCallout();
            var code=ToleranceCode(d,call,call?null:audit==null?DimensionParameter(d):audit.Parameter(d));
            if(code==null) tokens.Add("待核实/"+view.View.GetName2()+"/"+(audit?.SelectionName(d)??d.GetNameForSelection()));
            else if(code.Length>0) tokens.Add(code);
            var text=audit==null?DisplayText(d):CheckedText(d);
            if(Rules.IndependentHoleRequirement(text) || Rules.PreserveChainControl(audit==null?d.GetNameForSelection():audit.SelectionName(d)) ||
                (audit?.Overridden(d)??d.GetOverride())) tokens.Add(text);
            if(tokens.Count==0) continue;
            foreach(var e in refs.Where(selected.Contains))
            {
                if(!byEdge.TryGetValue(e,out var items)) byEdge[e]=items=new();
                items.AddRange(tokens);
            }
        }
        return byEdge;
    }

    private sealed class SlotLayer
    {
        internal readonly ViewGeometry View;
        internal readonly IFace2 Entry,Floor;
        internal readonly Anchor Mouth;
        internal readonly double[] Bottom;
        internal readonly ProjectedArc A,B;
        internal readonly SlotFamily Family;
        internal SlotLayer Parent;
        internal bool Ambiguous;
        internal SlotLayer Root=>Parent?.Root??this;
        internal bool Uncertain=>Ambiguous || Parent?.Uncertain==true;
        internal SlotLayer(ViewGeometry view,ProjectedArc a,ProjectedArc b,IFace2 entry,IFace2 floor,
            double[] mouth,double[] bottom,SlotFamily family)
        {
            View=view; A=a; B=b; Entry=entry; Floor=floor; Family=family; Bottom=bottom;
            Mouth=new Anchor(a.Edge,(a.Center[0]+b.Center[0])/2,(a.Center[1]+b.Center[1])/2,a.Radius*2,mouth);
        }
    }
    private readonly List<SlotLayer> slotLayers=new();

    private void ConnectSlotLayers()
    {
        foreach(var slot in slotLayers)
        {
            var enclosing=slotLayers.Where(s=>s.View==slot.View && !s.Family.Through && s!=slot &&
                ReferenceEquals(s.Floor,slot.Entry)).ToArray();
            if(enclosing.Length==0) continue;
            var matching=enclosing.Where(s=>s.A.Radius>slot.A.Radius+Rules.StationTolerance &&
                SameCenter(s.Mouth,slot.Mouth) && SameAxis(s.Bottom,slot.Mouth.Axis) &&
                AxisDistance(s.Bottom,slot.Mouth.Axis)<=Rules.StationTolerance &&
                Rules.ParallelSlots(s.A.Rim.Axis,s.B.Rim.Axis,slot.A.Rim.Axis,slot.B.Rim.Axis)).ToArray();
            if(matching.Length==1 && Math.Abs(AxisDistance(matching[0].Mouth.Axis,slot.Bottom)-
                matching[0].Family.Depth-slot.Family.Depth)<=Rules.StationTolerance) slot.Parent=matching[0];
            else slot.Ambiguous=true;
        }
    }

    // H83 只用实际的槽壁顶点取深度。中面坐标用于布置剖切线，不作为尺寸附着点。
    private bool SlotDepthIn(ViewGeometry side,SlotLayer layer,bool create)
    {
        var root=layer.Root;
        var source=root.View.View;
        var cut=side.View;
        var entry=root.Mouth.Axis;
        var bottom=layer.Bottom;
        if(cut==source || !ReferenceEquals(source.ReferencedDocument,cut.ReferencedDocument) ||
            source.ReferencedConfiguration!=cut.ReferencedConfiguration || !(side.Scale>0) ||
            !AxialProjection(cut,entry,out var horizontal,out var center) ||
            cut.GetSection() is IDrSection line && !CutPasses(source,line,entry)) return false;
        int u=horizontal?0:1;
        int v=1-u;
        var scale=side.Scale;
        var expected=AxisDistance(entry,bottom);
        if(!(expected>Rules.StationTolerance)) return false;
        var from=ProjectSectionRim(root.View,side,entry,entry[6],horizontal);
        var end=ProjectSectionRim(root.View,side,bottom,bottom[6],horizontal);
        if(from.Length!=2 || end.Length!=2 || !EquivalentValue(Math.Abs(end[0][u]-from[0][u])/scale,expected))
            return false;
        var start=from[0][u];
        var finish=end[0][u];
        var type=horizontal?swDimensionType_e.swHorLinearDimension:swDimensionType_e.swVertLinearDimension;
        var walls=side.Lines.Where(l=>l.Entity is IEdge && l.Aligned(horizontal)).ToArray();
        var gap=Rules.StationTolerance*scale;
        var pairs=new List<(IVertex Top,IVertex Base,double TopAt,double BaseAt)>();
        foreach(var sign in new[]{-1,1})
        {
            var high=center+sign*entry[6]*scale;
            var low=center+sign*bottom[6]*scale;
            IVertex Vertex(double at,double[] rim,double[][] projection,double station,double other)
            {
                var vertices=walls.Where(l=>Math.Abs(l.Start[v]-at)<=gap &&
                    Rules.SameLinearExtent(l.Start[u],l.End[u],station,other,gap))
                    .Select(l=>SectionRimVertex(l,(IEdge)l.Entity,rim,rim[6],projection)).Where(p=>p!=null).Distinct().Take(2).ToArray();
                return vertices.Length==1?vertices[0]:null;
            }
            var first=Vertex(high,entry,from,start,start+Math.Sign(finish-start)*root.Family.Depth*scale);
            var last=Vertex(low,bottom,end,finish,finish-Math.Sign(finish-start)*layer.Family.Depth*scale);
            if(first==null || last==null || ReferenceEquals(first,last)) return false;
            pairs.Add((first,last,high,low));
        }
        // 复开仅使用本轮只读快照。投影跨度、原生两端和界线落点均须一致。
        var dims=create ? Dimensions(cut) : audit.Dimensions(cut).AsEnumerable();
        var alreadyAttached=false;
        foreach(var d in dims)
        {
            var kind=audit?.Kind(d)??(swDimensionType_e)d.Type2;
            if(kind!=type && kind!=swDimensionType_e.swLinearDimension) continue;
            var a=audit==null?d.GetAnnotation() as IAnnotation:audit.Annotation(d);
            if(a==null || (audit?.Dangling(a)??a.IsDangling()) || !d.ShowDimensionValue ||
                a.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden || (audit?.Overridden(d)??d.GetOverride())) continue;
            var refs=audit?.Attached(a)??a.GetAttachedEntities3() as object[];
            if(refs?.Length!=2) continue;
            foreach(var pair in pairs)
            {
                if(!refs.Contains(pair.Top) || !refs.Contains(pair.Base)) continue;
                alreadyAttached=true;
                if(Math.Abs((create?ReadValue(d):audit.ProjectionSpan(d))-expected)<=Rules.StationTolerance &&
                    SectionWitness(d,horizontal,start,finish,pair.TopAt,lastContact:pair.BaseAt)) return true;
            }
        }
        if(!create || alreadyAttached) return false;
        var target=pairs[0];
        return AddLinear(side,target.Top,target.Base,expected,horizontal,
            horizontal?-Offset:Offset,fromDatum:true,midpoint:(start+finish)/2,
            verify:d=>!d.GetOverride() && Math.Abs(ReadValue(d)-expected)<=Rules.StationTolerance &&
                d.GetAnnotation() is IAnnotation a && a.GetAttachedEntities3() is object[] refs && refs.Length==2 &&
                refs.Contains(target.Top) && refs.Contains(target.Base) &&
                SectionWitness(d,horizontal,start,finish,target.TopAt,lastContact:target.BaseAt));
    }

    private void ReviewSlotDepths(ViewGeometry[] views,List<string> findings,IView[] saved=null)
    {
        var blind=slotLayers.Where(s=>!s.Family.Through).ToArray();
        if(blind.Length==0) return;
        bool create=saved==null;
        var known=views.GroupBy(v=>v.View).ToDictionary(g=>g.Key,g=>g.First());
        IView[] candidates=saved;
        foreach(var group in blind.GroupBy(s=>s.Root))
        {
            var root=group.Key;
            var parent=root.View;
            var name=parent.View.GetName2()+" · H83 槽宽 "+Millimetres(root.Mouth.Diameter)+" · ";
            var layers=group.OrderBy(s=>AxisDistance(root.Mouth.Axis,s.Bottom)).ToArray();
            if(layers.All(s=>s.Family.DepthShown)) continue;
            try
            {
                stop.ThrowIfCancellationRequested();
                if(layers.Any(s=>s.Uncertain))
                {
                    findings.Add(name+"槽级入口或槽底对应关系不明确，请核对剖面。");
                    continue;
                }
                bool Measure(ViewGeometry g)
                {
                    var added=false;
                    foreach(var layer in layers.Where(s=>!s.Family.DepthShown))
                    {
                        if(!SlotDepthIn(g,layer,create)) continue;
                        layer.Family.DepthShown=true;
                        added=true;
                    }
                    return added;
                }
                candidates??=SheetModelViews((IDrawingDoc)document).ToArray();
                foreach(var v in candidates)
                {
                    if(layers.All(s=>s.Family.DepthShown)) break;
                    if(v==parent.View || DrawingSheetLayout.Isometric(v) ||
                        !AxialProjection(v,root.Mouth.Axis,out _,out _)) continue;
                    if(!known.TryGetValue(v,out var shape))
                    {
                        if(!views.Any(g=>g.View==v) && v.GetSection()==null && v.GetBreakOutSectionCount()==0) continue;
                        known[v]=shape=ReadGeometry(v,true,partCoordinates:true);
                    }
                    Measure(shape);
                }
                if(!create || layers.All(s=>s.Family.DepthShown) || sectionEvidence.Count>=Rules.NormalSectionCount) continue;
                var dx=Math.Abs(root.A.Center[0]-root.B.Center[0]);
                var dy=Math.Abs(root.A.Center[1]-root.B.Center[1]);
                if(Math.Min(dx,dy)>Rules.StationTolerance*parent.Scale) continue;
                var range=new Rules.CutRange(dx>dy,0,0,1,1);
                var deepest=layers[layers.Length-1];
                var sides=views.Where(g=>g!=parent && AxialProjection(g.View,root.Mouth.Axis,out _,out _)).ToArray();
                if(!TryInPlace(parent,root.Mouth,deepest.Bottom,sides,Measure))
                    TryPartialSection(parent,root.Mouth,Measure,range);
                candidates=null;
                known.Clear();
            }
            catch(COMException ex)
            {
                RecordNativeAnnotation("槽深剖视",parent.View,ex);
                findings.Add(name+"未能核实剖面实体引用，请复核。");
            }
        }
        foreach(var layer in blind.GroupBy(s=>s.Family).Select(g=>g.First()))
        {
            var label=layer.View.View.GetName2()+" · DC05 槽 "+Millimetres(layer.Mouth.X)+" / "+Millimetres(layer.Mouth.Y)+
                " · 宽 "+Millimetres(layer.Mouth.Diameter)+" · "+(layer.Uncertain?"槽级深度":"入口深度 "+Millimetres(AxisDistance(layer.Root.Mouth.Axis,layer.Bottom)));
            if(!create)
            {
                var uncertain=layer.Uncertain || layer.Entry==null || layer.Floor==null ||
                    OtherEvidence(layer.View.View,null,layer.Entry,layer.Floor,layer.A.Edge,layer.B.Edge) ||
                    audit.Dimensions(layer.View.View).Any(d=>RelatedAttachment(d,new object[]{layer.A.Edge,layer.B.Edge}) &&
                        (audit.Callout(d) || !Qualified(layer.View.View,d)));
                audit.Coverage.Set(label,layer.Family.DepthShown?true:uncertain?null:false);
            }
            if(!layer.Family.DepthShown) findings.Add(label+" · H83 请核对台肩或槽底的关联深度。");
        }
    }
}
