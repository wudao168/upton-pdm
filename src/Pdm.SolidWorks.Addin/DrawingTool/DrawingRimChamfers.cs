using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using Rules = Upton.Pdm.SolidWorks.Drawing.DrawingAnnotationRules;

namespace Upton.Pdm.SolidWorks.Drawing;

internal sealed partial class DrawingDimensioner
{
    private sealed class RimChamferGroup
    {
        internal IFeature Owner;
        internal INote Note;
        internal IFace2[] Faces;
        internal readonly List<(double[] Small,double[] Large)> Stations=new();
        internal readonly Dictionary<IEdge,IFace2> Edges=new();
        internal double Leg;
        internal bool Inner;
        internal string LineId;
        internal string Text=>Rules.ChamferPrefix(LineId!=null?Faces.Length:Stations.Count)+"C"+Millimetres(Leg);
    }

    // 数量按同一加工方向的实际端圆对确定；同一位置的分割面只计一次。
    private static RimChamferGroup ReadRimChamferGroup(IFeature owner)
    {
        if(owner?.GetTypeName2()!="Chamfer" || owner.GetFaces() is not object[] raw ||
            raw.Length==0 || raw.Length>EntityLimit) return null;
        var group=new RimChamferGroup{Owner=owner,Faces=raw.OfType<IFace2>().ToArray()};
        foreach(var face in group.Faces)
        {
            var profile=ConeFaceRims(face);
            if(profile.Small==null || profile.Large==null) return null;
            var axial=AxisDistance(profile.Small,profile.Large);
            var leg=profile.Large[6]-profile.Small[6];
            if(!Rules.ConeLegMatches(leg,axial,Math.PI/4,leg)) return null;
            if(group.Stations.Count==0)
            {
                group.Leg=leg;
                group.Inner=profile.Inner;
            }
            else
            {
                var first=group.Stations[0];
                var direction=Enumerable.Range(0,3).Sum(i=>(profile.Large[i]-profile.Small[i])*
                    (first.Large[i]-first.Small[i]));
                if(!EquivalentValue(group.Leg,leg) || profile.Inner!=group.Inner ||
                    Math.Abs(1-direction/(axial*AxisDistance(first.Small,first.Large)))>1e-8) return null;
            }
            if(!group.Stations.Any(s=>Rules.SameOpening(s.Small,profile.Small) &&
                Rules.SameOpening(s.Large,profile.Large))) group.Stations.Add((profile.Small,profile.Large));
            foreach(var (edge,circle) in CircleEdges(face,false))
            {
                if(!Rules.SameOpening(profile.Small,circle) && !Rules.SameOpening(profile.Large,circle)) continue;
                var adjacent=AdjacentFaces(edge).Distinct().ToArray();
                if(adjacent.Length==2 && adjacent.Contains(face) &&
                    adjacent.Count(f=>(f.GetFeature() as IFeature)?.GetTypeName2()=="Chamfer")==1)
                    group.Edges[edge]=face;
            }
        }
        // 每个计数量的位置都必须存在同轴的两道真实边界，不用未修剪底层曲面的推算端点计数。
        var actual=group.Edges.Keys.Select(e=>(e.GetCurve() as ICurve)?.CircleParams as double[]).ToArray();
        return group.Stations.Count>0 && group.Stations.All(s=>actual.Any(c=>Rules.SameOpening(c,s.Small)) &&
            actual.Any(c=>Rules.SameOpening(c,s.Large)))?group:null;
    }

    private static object ModelEntity(IView view,object entity)
    {
        if(entity==null || view.ReferencedDocument is not IModelDoc2 model) return entity;
        try { return model.Extension.GetCorrespondingEntity2(entity)??entity; }
        catch(COMException e) when(!Rules.IsDraftDisconnect(e.ErrorCode)) { return entity; }
    }

    private static bool SameViewEntity(IView view,object a,object b)
    {
        if(a==null || b==null) return false;
        if(Equals(a,b)) return true;
        var first=ModelEntity(view,a);
        var second=ModelEntity(view,b);
        if(Equals(first,second)) return true;
        if(first==null || second==null || view.ReferencedDocument is not IModelDoc2 model) return false;
        var id=PersistentEntity(model,first);
        return !string.IsNullOrEmpty(id) && id==PersistentEntity(model,second);
    }

    // 实体句柄在不同视图上下文可能不同。仅在同一实体体、同圆、同一修剪弧段且唯一时补认。
    private static bool SameTrimmedRim(IEdge first,IEdge second)
    {
        var a=first.GetCurveParams3();
        var b=second.GetCurveParams3();
        if(a==null || b==null) return false;
        var sa=Math.Abs(a.UMaxValue-a.UMinValue);
        var sb=Math.Abs(b.UMaxValue-b.UMinValue);
        if(Math.Abs(sa-sb)>1e-7) return false;
        if(Math.Abs(sa-2*Math.PI)<1e-7) return true;
        bool Near(object p,object q)=>p is double[] {Length:>=3} x && q is double[] {Length:>=3} y &&
            Enumerable.Range(0,3).All(i=>Math.Abs(x[i]-y[i])<=Rules.StationTolerance);
        return (Near(a.StartPoint,b.StartPoint) && Near(a.EndPoint,b.EndPoint) ||
            Near(a.StartPoint,b.EndPoint) && Near(a.EndPoint,b.StartPoint)) &&
            Near(first.Evaluate2((a.UMaxValue+a.UMinValue)/2,0),second.Evaluate2((b.UMaxValue+b.UMinValue)/2,0));
    }

    private static IFace2 RimOwner(IView view,RimChamferGroup group,IEdge edge,double[] circle)
    {
        if(group.Edges.TryGetValue(edge,out var face)) return face;
        if(ModelEntity(view,edge) is IEdge original && group.Edges.TryGetValue(original,out face)) return face;
        var candidates=group.Edges.Where(p=>Rules.SameOpening((p.Key.GetCurve() as ICurve)?.CircleParams as double[],circle)).ToArray();
        foreach(var p in candidates)
        {
            if(SameViewEntity(view,p.Key,edge)) return p.Value;
            try { if(Equals(view.GetCorrespondingEntity(p.Key),edge)) return p.Value; }
            catch(COMException e) when(!Rules.IsDraftDisconnect(e.ErrorCode)) { }
        }
        var adjacent=AdjacentFaces(ModelEntity(view,edge)).ToArray();
        var matches=candidates.Where(p=>adjacent.Any(f=>Equals(f.GetBody(),p.Value.GetBody()) &&
            (f.GetFeature() as IFeature)?.Name==group.Owner.Name) && SameTrimmedRim(edge,p.Key)).Take(2).ToArray();
        return matches.Length==1?matches[0].Value:null;
    }

    private readonly Dictionary<(string View,string Config,string Owner,string Text),(string Model,double[] Circle,string Edge)> expectedChamferLeaders=new();

    // 斜边引线不从文字反推尺寸。重新投影实边并按同一加工面计算数量，排除连续圆周与独立控制。
    private RimChamferGroup PlanarLeaderGroup(ViewGeometry g,IEdge edge)
    {
        var scope=ChamferScope(edge);
        if(scope.Plane==null || scope.Feature==null || !(g.Scale>0) ||
            g.View.ReferencedDocument is not IModelDoc2 model ||
            ChamferWall(edge,scope.Feature)?.GetFeature() is not IFeature owner ||
            PersistentEntity(model,edge) is not {Length:>0} id ||
            OuterBevel(g,scope)!=null) return null;
        var lines=ChamferSectionEdges(g,scope.Plane);
        var original=lines.Where(l=>Equals(l.Entity,edge)).Take(2).ToArray();
        if(original.Length!=1) return null;
        var leg=original[0].Dx/g.Scale;
        bool Same(ProjectedEdge e)=>e.Dx>EntityTolerance && e.Dy>EntityTolerance &&
            Rules.SameChamfer(e.Dx/g.Scale,e.Dy/g.Scale,(e.Start[2]-e.End[2])/g.Scale,leg);
        if(!Same(original[0]) || Math.Abs(leg*1000-Math.Round(leg*1000,3))>1e-6) return null;
        var walls=lines.Where(e=>Same(e) && SameChamferFamily(g,scope,e.Entity))
            .Select(e=>ChamferWall(e.Entity,ChamferScope(e.Entity).Feature)).OfType<IFace2>().Distinct().ToArray();
        if(walls.Length==0 || walls.Length!=ChamferPositions(g,g.Scale,leg,scope)) return null;
        return new RimChamferGroup{Owner=owner,Leg=leg,Faces=walls,LineId=id};
    }

    private IEnumerable<RimChamferGroup> AttachedChamferLeaders(IView view,DrawingReadback snapshot)
    {
        var notes=snapshot?.Notes(view)??(view.GetNotes() as object[]??Array.Empty<object>()).OfType<INote>().ToArray();
        ViewGeometry planar=null;
        foreach(var note in notes)
        {
            var text=Rules.NoteText(note.GetText());
            if(string.IsNullOrEmpty(text) || text.IndexOf('C')<0 ||
                note.GetAnnotation() is not IAnnotation a || a.GetLeaderCount()!=1 ||
                a.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden || (snapshot?.Dangling(a)??a.IsDangling()) ||
                snapshot!=null && (!snapshot.OnPaper(a) || !snapshot.ViewOnPaper(view)) ||
                (snapshot?.Attached(a)??a.GetAttachedEntities3() as object[]) is not {Length:1} refs ||
                refs[0] is not IEdge edge || edge.GetCurve() is not ICurve curve) continue;
            if(curve.IsLine() && ModelEntity(view,edge) is IEdge modelEdge)
            {
                planar??=new ViewGeometry(view,viewBorder,Array.Empty<IDisplayDimension>());
                var line=PlanarLeaderGroup(planar,modelEdge);
                if(line!=null && line.Text==text)
                {
                    line.Note=note;
                    yield return line;
                }
                continue;
            }
            if(!curve.IsCircle()) continue;
            var owners=AdjacentFaces(ModelEntity(view,edge)).Select(f=>f.GetFeature()).OfType<IFeature>()
                .Where(f=>f.GetTypeName2()=="Chamfer").Distinct().ToArray();
            if(owners.Length!=1) continue;
            var group=ReadRimChamferGroup(owners[0]);
            if(group!=null && RimOwner(view,group,edge,curve.CircleParams as double[])!=null && group.Text==text)
            {
                group.Note=note;
                yield return group;
            }
        }
    }

    internal bool VerifiedChamferLeader(IView view,INote note,DrawingReadback read) =>
        AttachedChamferLeaders(view,read).Any(g=>Equals(g.Note,note));

    private bool TryRimChamfer(ViewGeometry[] views,IFeature feature,double leg,List<string> findings)
    {
        try
        {
            var group=ReadRimChamferGroup(feature);
            if(group==null || !EquivalentValue(group.Leg,leg)) return false;
            if(views.Any(g=>AttachedChamferLeaders(g.View,null).Any(c=>Equals(c.Owner,feature)))) return true;
            if(views.Any(g=>g.Lines.Any(l=>l.Entity is IEdge && l.Dx>EntityTolerance && Rules.SameChamfer(l.Dx/g.Scale,l.Dy/g.Scale,
                (l.End[2]-l.Start[2])/g.Scale,l.Dx/g.Scale) && AdjacentFaces(l.Entity).Distinct().Count()==2 &&
                AdjacentFaces(l.Entity).Any(group.Faces.Contains)))) return false;
            var candidates=new List<(ViewGeometry View,Anchor Rim,double X,double Y,double Score)>();
            int boundaries=0;
            int attempts=0;
            foreach(var g in views)
            {
                var m=g.View.ModelToViewTransform?.ArrayData as double[];
                if(m==null) continue;
                foreach(var rim in g.Rims.Concat(g.EndArcs).Concat(g.Circles).Concat(g.Arcs.Where(a=>a.TrueShape).Select(a=>a.Rim)))
                {
                    if(rim.Entity is not IEdge edge || RimOwner(g.View,group,edge,rim.Axis) is not IFace2 face) continue;
                    boundaries++;
                    if(!Rules.AxialProjection(rim.Axis,m,out var horizontal,out _))
                    {
                        // 正对端圆时，从修剪圆边的真实采样点沿半径向外找空白。
                        var range=edge.GetCurveParams3();
                        if(range==null) continue;
                        foreach(var t in new[]{.125,.375,.625,.875})
                        {
                            var u=range.UMinValue+t*(range.UMaxValue-range.UMinValue);
                            if(edge.Evaluate2(u,0) is not double[] xyz || Rules.ProjectPoint(xyz,m) is not double[] tip) continue;
                            var dx=tip[0]-rim.X; var dy=tip[1]-rim.Y;
                            var r=Math.Sqrt(dx*dx+dy*dy);
                            if(!Rules.DatumStation(r,rim.Diameter*g.Scale/2,g.Scale) || r<=EntityTolerance) continue;
                            var body=g.Bounds.Inset(g.Border);
                            var step=Math.Max(body.Width,body.Height)+Offset;
                            var x=tip[0]+step*dx/r; var y=tip[1]+step*dy/r;
                            var box=new DrawingBounds(x-Offset,y-Offset/2,x+Offset,y+Offset/2);
                            if(CanPlace(x,y) && page.Contains(box,0) && !body.Intersects(box,0) && !title.Intersects(box,0) &&
                                !ChamferObstructions(g).Any(b=>b.Intersects(box,0)))
                                candidates.Add((g,rim,x,y,100+step));
                        }
                        continue;
                    }
                    var station=group.Stations.FirstOrDefault(s=>Rules.SameOpening(rim.Axis,s.Small) ||
                        Rules.SameOpening(rim.Axis,s.Large));
                    if(station.Small==null) continue;
                    var p=Rules.ProjectPoint(station.Small,m);
                    var q=Rules.ProjectPoint(station.Large,m);
                    var transverse=horizontal?1:0;
                    foreach(var sign in new[]{-1,1})
                    {
                        // 在修剪面上核实母线中点，避免把已削去的一侧误作剪影。
                        var radius=(station.Small[6]+station.Large[6])*.5;
                        var probe=Enumerable.Range(0,3).Select(i=>(station.Small[i]+station.Large[i])*.5+
                            sign*radius*m[3*i+transverse]).ToArray();
                        if(face.GetClosestPointOn(probe[0],probe[1],probe[2]) is not double[] hit || hit.Length<3 ||
                            Enumerable.Range(0,3).Any(i=>Math.Abs(hit[i]-probe[i])>Rules.StationTolerance)) continue;
                        var a=(double[])p.Clone();
                        var b=(double[])q.Clone();
                        a[transverse]+=sign*station.Small[6]*g.Scale;
                        b[transverse]+=sign*station.Large[6]*g.Scale;
                        var cone=new ConeSelection(feature.Name,station.Small,station.Large,sign,group.Inner,false);
                        var position=ChamferLeader(g,new ProjectedEdge(new OutlinePick{Cone=cone},a,b));
                        if(position.Valid) candidates.Add((g,rim,position.X,position.Y,position.Score));
                    }
                }
            }
            foreach(var c in candidates.OrderBy(x=>x.Score))
            {
                stop.ThrowIfCancellationRequested();
                attempts++;
                if(!InsertVerifiedHoleNote(c.View,c.Rim,group.Text,c.X,c.Y,exactAttachment:true,chamfer:true)) continue;
                expectedChamferLeaders[(c.View.View.GetName2(),c.View.View.ReferencedConfiguration,feature.Name,group.Text)]=
                    (c.View.View.GetReferencedModelName(),(double[])c.Rim.Axis.Clone(),null);
                PluginDiagnosticLog.Record("倒角圆边补标",c.View.View.GetName2()+" · "+feature.Name+" · "+group.Text);
                return true;
            }
            findings.Add("倒角「"+feature.Name+"」未能放置圆边引线：已核实端圆 "+boundaries+" 个，候选引线 "+candidates.Count+" 处，尝试关联 "+attempts+" 次。");
        }
        catch(COMException error) when(!Rules.IsDraftDisconnect(error.ErrorCode))
        {
            PluginDiagnosticLog.Record("倒角圆边补标",feature.Name+" · "+error.Message);
        }
        return false;
    }

    private void ArrangeChamferLeaders(ViewGeometry[] views,IReadOnlyList<DrawingDimensionLabel> labels,List<string> findings)
    {
        if(expectedChamferLeaders.Count==0) return;
        var bodies=views.Select(g=>g.Bounds.Inset(g.Border)).ToArray();
        var placed=new List<DrawingBounds>();
        foreach(var g in views.Where(g=>expectedChamferLeaders.Keys.Any(p=>p.View==g.View.GetName2())))
        foreach(var group in AttachedChamferLeaders(g.View,null))
        {
            if(!expectedChamferLeaders.ContainsKey((g.View.GetName2(),g.View.ReferencedConfiguration,group.Owner.Name,group.Text)) ||
                group.Note.GetAnnotation() is not IAnnotation a || a.GetPosition() is not double[] pos || pos.Length<3 ||
                a.GetAttachedEntities3() is not object[] {Length:1} refs) continue;
            bool Clear(DrawingBounds b)=>b.Valid && page.Contains(b,0) && !title.Intersects(b,0) &&
                !bodies.Any(x=>x.Intersects(b,0)) && !placed.Any(x=>x.Intersects(b,0)) &&
                !labels.Any(l=>!Equals(l.Annotation,a) && l.Bounds.Intersects(b,0));
            var box=SectionLabelBox(group.Note);
            if(Clear(box)) { placed.Add(box); continue; }
            bool moved=false;
            if(box.Valid && a.GetLeaderPointsAtIndex(0) is double[] pts && pts.Length>=6 && pts.Length%3==0)
            {
                int last=pts.Length-3;
                var k=Math.Abs(pts[0]-pos[0])+Math.Abs(pts[1]-pos[1])>
                    Math.Abs(pts[last]-pos[0])+Math.Abs(pts[last+1]-pos[1])?0:last;
                var dx=pos[0]-pts[k];
                var dy=pos[1]-pts[k+1];
                var length=Math.Sqrt(dx*dx+dy*dy);
                try
                {
                    for(int i=1;length>EntityTolerance && i<=4;i++)
                    {
                        var x=i*pitch.Step*dx/length;
                        var y=i*pitch.Step*dy/length;
                        if(!Clear(new DrawingBounds(box.Left+x,box.Bottom+y,box.Right+x,box.Top+y))) continue;
                        if(a.SetPosition2(pos[0]+x,pos[1]+y,pos[2]) && !a.IsDangling() && a.GetLeaderCount()==1 &&
                            a.GetAttachedEntities3() is object[] {Length:1} after && Equals(after[0],refs[0]) &&
                            Clear(SectionLabelBox(group.Note))) { moved=true; break; }
                    }
                }
                finally { if(!moved) a.SetPosition2(pos[0],pos[1],pos[2]); }
            }
            if(!moved) findings.Add(g.View.GetName2()+" · 倒角「"+group.Owner.Name+"」引线文字净空需核对。");
            placed.Add(SectionLabelBox(group.Note));
        }
    }

    internal void VerifyChamferLeaders(DrawingReadback saved,List<string> findings)
    {
        if(expectedChamferLeaders.Count==0) return;
        var found=new HashSet<(string,string,string,string)>();
        foreach(var view in saved.Views.Where(v=>expectedChamferLeaders.Keys.Any(p=>p.View==saved.ViewName(v))))
        {
            try
            {
                foreach(var group in AttachedChamferLeaders(view,saved))
                {
                    var key=(saved.ViewName(view),view.ReferencedConfiguration,group.Owner.Name,group.Text);
                    if(expectedChamferLeaders.TryGetValue(key,out var original) &&
                        DrawingEngine.SamePath(view.GetReferencedModelName(),original.Model) &&
                        group.Note.GetAnnotation() is IAnnotation a && saved.Attached(a) is {Length:1} refs &&
                        refs[0] is IEdge edge && edge.GetCurve() is ICurve c &&
                        (original.Edge!=null ? c.IsLine() && group.LineId==original.Edge :
                            c.IsCircle() && Rules.SameOpening(c.CircleParams as double[],original.Circle))) found.Add(key);
                }
            }
            catch(COMException ex) when(!Rules.IsDraftDisconnect(ex.ErrorCode))
            { RecordNativeAnnotation("倒角圆边复开",view,ex); }
        }
        foreach(var item in expectedChamferLeaders.Keys.Where(p=>!found.Contains(p)))
            findings.Add(item.View+" · 倒角「"+item.Owner+"」未核实 "+item.Text+" 与原倒角实边的关联。");
    }
}
