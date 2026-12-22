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
    // P06 只在真实回转件上识别相对的内键槽底面。参考图的尺寸和剖切位置均不参与选择。
    private void AddKeyProfile(ViewGeometry[] views,List<string> findings)
    {
        foreach(var end in views)
        {
            if(end.Lines.Count<4 || end.View.ReferencedDocument is not IPartDoc) continue;
            stop.ThrowIfCancellationRequested();
            try
            {
                var hub=end.Circles.Concat(end.Arcs.Where(a=>a.TrueShape && CircleFillsBody(end,a.Rim)).Select(a=>a.Rim))
                    .Where(c=>c.Axis!=null && Close(c.X,end.Bounds.X) && Close(c.Y,end.Bounds.Y))
                    .OrderByDescending(c=>c.Diameter).FirstOrDefault(ExteriorCylinderRim);
                if(hub.Axis==null) continue;
                var seen=new List<(bool Horizontal,double Span)>();
                foreach(var horizontal in new[]{true,false})
                {
                    // 一条槽底边必须跨过对称轴且始末对称，端点在外圆内。
                    var along=horizontal?0:1;
                    var cross=1-along;
                    var center=along==0?hub.X:hub.Y;
                    var origin=cross==0?hub.X:hub.Y;
                    var caps=end.Lines.Where(l=>l.Entity is IEdge && l.Aligned(!horizontal) &&
                        l.Length>EntityTolerance && Close((l.Start[cross]+l.End[cross])/2,origin) &&
                        Math.Abs(l.Start[along]-center)+l.Length/2<hub.Diameter*end.Scale/2).ToArray();
                    foreach(var a in caps.Where(l=>l.Start[along]<center))
                    foreach(var b in caps.Where(l=>l.Start[along]>center && Close(l.Length,a.Length) &&
                        Close(l.Start[along]+a.Start[along],2*center)))
                    {
                        var span=(b.Start[along]-a.Start[along])/end.Scale;
                        if(seen.Any(s=>s.Horizontal==horizontal && EquivalentValue(s.Span,span))) continue;
                        if(!KeyWall(a,hub,out var low,out var high,out var first,out var last) ||
                            !KeyWall(b,hub,out var otherLow,out var otherHigh,out var otherFirst,out var otherLast) ||
                            !Rules.ProfileStation(low,high,otherLow,otherHigh,(a.Start[along]-center)/end.Scale,
                                (b.Start[along]-center)/end.Scale,a.Length/end.Scale,b.Length/end.Scale,out var station)) continue;
                        stop.ThrowIfCancellationRequested();
                        var width=a.Length/end.Scale;
                        if(Rules.ProfileEnds(first,last,otherFirst,otherLast) &&
                            (end.HasDatumDimension(span,horizontal?swDimensionType_e.swHorLinearDimension:
                                swDimensionType_e.swVertLinearDimension,a.Entity,b.Entity) ||
                            AddLinear(end,a.Entity,b.Entity,span,horizontal,Offset,midpoint:center,
                                verify:d=>ProfileWitness(d,horizontal,center,origin,span,width,end.Scale))))
                        {
                            seen.Add((horizontal,span));
                            profileProof.Add((end.View.GetName2(),end.View.GetReferencedModelName(),end.View.ReferencedConfiguration,
                                hub.Axis,horizontal,span,width));
                            PluginDiagnosticLog.Record("工程图内槽",end.View.GetName2()+" · 端视图实体边 "+(horizontal?"X ":"Y ")+Millimetres(span));
                            continue;
                        }
                        if(sectionEvidence.Count>=Rules.NormalSectionCount)
                        {
                            findings.Add(end.View.GetName2()+" · P06 请核对内槽截形、槽底间距及轴向范围。");
                            continue;
                        }
                        var point=(double[])hub.Axis.Clone();
                        for(int i=0;i<3;i++) point[i]+=station*point[i+3];
                        foreach(var side in SectionMothers(views.Where(s=>s!=end && s.View.GetSection()==null &&
                            s.View.GetBreakOutSectionCount()==0),s=>s.View))
                        {
                            if(!ReferenceEquals(side.View.ReferencedDocument,end.View.ReferencedDocument) ||
                                side.View.ReferencedConfiguration!=end.View.ReferencedConfiguration ||
                                !AxialProjection(side.View,point,out var alongX,out _) ||
                                Project(point,null,side.View.ModelToViewTransform) is not double[] p ||
                                !side.Bounds.Inset(viewBorder).Contains(p[0],p[1])) continue;
                            var target=new Anchor(a.Entity,p[0],p[1],hub.Diameter,point);
                            var range=new Rules.CutRange(alongX,0,0,1,1);
                            if(TrySection(side,target,shape=>MeasureProfile(shape,point,span,a.Length/end.Scale),
                                true,out _,range,true,profileOnly:true)) return;
                        }
                        findings.Add(end.View.GetName2()+" · P06 请核对内槽截形、槽底间距及轴向范围。");
                        return;
                    }
                }
            }
            catch(COMException ex)
            {
                RecordNativeAnnotation("内槽断面",end.View,ex);
                findings.Add(end.View.GetName2()+" · P06 内槽截形未能核实，请核对。");
            }
        }
    }

    private readonly List<(string Name,string Model,string Config,double[] Axis,bool Horizontal,double Span,double Width)> profileProof=new();

    private bool ProfileWitness(IDisplayDimension d,bool horizontal,double center,double origin,double span,double width,double scale,
        DrawingReadback readback=null)
    {
        var half=span*scale/2;
        var reach=width*scale/2;
        return SectionWitness(d,horizontal,center-half,center+half,origin+reach,readback:readback) ||
            SectionWitness(d,horizontal,center-half,center+half,origin-reach,readback:readback);
    }

    private void VerifyProfiles(DrawingReadback saved,List<string> findings)
    {
        foreach(var item in profileProof)
        {
            var view=saved.Views.FirstOrDefault(v=>v.GetName2()==item.Name);
            var i=item.Horizontal?0:1;
            var type=item.Horizontal?swDimensionType_e.swHorLinearDimension:swDimensionType_e.swVertLinearDimension;
            if(view==null || view.ReferencedConfiguration!=item.Config ||
                !string.Equals(view.GetReferencedModelName(),item.Model,StringComparison.OrdinalIgnoreCase) ||
                Project(item.Axis,null,view.ModelToViewTransform) is not double[] p ||
                !saved.Dimensions(view).Any(d=>FitsDimensionKind(saved.Kind(d),type) &&
                    saved.Annotation(d) is IAnnotation ann && !saved.Dangling(ann) &&
                    ann.Visible!=(int)swAnnotationVisibilityState_e.swAnnotationHidden && !saved.Overridden(d) &&
                    saved.Attached(ann) is {Length:2} refs && refs.All(r=>r is IEdge) &&
                    EquivalentValue(saved.ProjectionSpan(d),item.Span) &&
                    ProfileWitness(d,item.Horizontal,p[i],p[1-i],item.Span,item.Width,saved.Scale(view),saved)))
                findings.Add(item.Name+" · P06 请核对"+(item.Horizontal?"横向":"纵向")+"槽底间距 "+Millimetres(item.Span)+" 的实体引用。");
        }
    }

    private static bool KeyWall(ProjectedEdge edge,Anchor hub,out double low,out double high,out double first,out double last)
    {
        low=high=first=last=0;
        var axis=hub.Axis;
        // 工程图 IVertex.GetPoint 可返回纸面点；曲线参数端点与圆轴、平面法向同属零件空间。
        if(((IEdge)edge.Entity).GetCurveParams3() is not ICurveParamData segment ||
            segment.StartPoint is not double[] start || segment.EndPoint is not double[] finish) return false;
        first=Rules.ProfileCoordinate(axis,start);
        last=Rules.ProfileCoordinate(axis,finish);
        foreach(var face in AdjacentFaces(edge.Entity))
        {
            if(face.GetSurface() is not ISurface surface || !surface.IsPlane() || face.Normal is not double[] n ||
                Math.Abs(axis[3]*n[0]+axis[4]*n[1]+axis[5]*n[2])>Rules.StationTolerance ||
                (start[0]-axis[0])*n[0]+(start[1]-axis[1])*n[1]+(start[2]-axis[2])*n[2]>=-Rules.StationTolerance)
                continue;
            if(face.GetEdges() is not object[] edges || edges.Length<3) continue;
            low=Math.Min(first,last);
            high=Math.Max(first,last);
            foreach(var item in edges.OfType<IEdge>())
            {
                if(ReferenceEquals(item,edge.Entity)) continue;
                if(item.GetCurve() is not ICurve || item.GetCurveParams3() is not ICurveParamData range ||
                    range.StartPoint is not double[] a || range.EndPoint is not double[] b) return false;
                var x=Rules.ProfileCoordinate(axis,a);
                var y=Rules.ProfileCoordinate(axis,b);
                low=Math.Min(low,Math.Min(x,y));
                high=Math.Max(high,Math.Max(x,y));
            }
            return high-low>Rules.StationTolerance;
        }
        return false;
    }

    // 剖后再以两条真实边的长度、对称位置及尺寸界线核实，不能用截形包围框代替引用。
    private bool MeasureProfile(ViewGeometry shape,double[] point,double span,double width)
    {
        var transform=shape.View.ModelToViewTransform;
        if(Project(point,null,transform) is not double[] c ||
            !Rules.TrueShape(Rules.ProjectionCosine(new[]{point[3],point[4],point[5]},transform.ArrayData as double[]))) return false;
        var placed=false;
        foreach(var horizontal in new[]{true,false})
        {
            var i=horizontal?0:1;
            var j=1-i;
            var half=span*shape.Scale/2;
            var caps=shape.Lines.Where(l=>l.Entity is IEdge && l.Aligned(!horizontal) &&
                EquivalentValue(width,l.Length/shape.Scale) && Close((l.Start[j]+l.End[j])/2,c[j]) &&
                Close(Math.Abs(l.Start[i]-c[i]),half)).OrderBy(l=>l.Start[i]).ToArray();
            if(caps.Length!=2 || !Close(caps[1].Start[i]-caps[0].Start[i],2*half)) continue;
            placed|=AddLinear(shape,caps[0].Entity,caps[1].Entity,span,horizontal,Offset,
                midpoint:c[i],verify:d=>ProfileWitness(d,horizontal,c[i],c[j],span,width,shape.Scale));
        }
        return placed;
    }
}
