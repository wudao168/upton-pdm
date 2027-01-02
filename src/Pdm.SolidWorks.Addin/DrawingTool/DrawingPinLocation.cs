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
    private void ReviewPinLocation(ViewGeometry front,ViewGeometry[] views,List<string> findings)
    {
        if(front==null || front.Scale<=0 || PinPlan?.PinProfile!=true || PinPlan.WorkingDiameter<=0 ||
            front.View.ReferencedConfiguration!=PinPlan.Configuration ||
            !DrawingEngine.SamePath(front.View.GetReferencedModelName(),PinPlan.SourcePath)) return;
        try
        {
            if(front.View.ReferencedDocument is not IPartDoc part ||
                part.GetBodies2((int)swBodyType_e.swSolidBody,true) is not object[] {Length:1} bodies ||
                bodies[0] is not IBody2 body || body.GetFaceCount()>EntityLimit ||
                body.GetFaces() is not object[] raw) return;
            var diameter=PinPlan.WorkingDiameter;
            var faces=raw.OfType<IFace2>().ToArray();
            var walls=faces.Where(f=>!f.FaceInSurfaceSense()).Select(face=>(Face:face,Axis:CylinderAxis(face)))
                .Where(w=>w.Axis is {Length:>=7} && PinAxis(w.Axis) && EquivalentValue(2*w.Axis[6],diameter)).ToArray();
            if(walls.Length==0 || walls.Any(w=>!SameAxis(w.Axis,walls[0].Axis)) ||
                !AxialProjection(front.View,walls[0].Axis,out var horizontal,out var center)) return;
            var axis=walls[0].Axis;
            var work=walls.Select(w=>w.Face).ToArray();
            var shaft=PinPlan.Shaft-1;
            var extents=work.Select(f=>f.GetBox() as double[]).ToArray();
            // 周向削出来的分瓣有共同轴向工作范围。分离的同径轴段不能互相承接标注。
            if(extents.Any(b=>b?.Length!=6) || extents.Min(b=>b[shaft+3])-extents.Max(b=>b[shaft])<=Rules.StationTolerance)
            {
                findings.Add(front.View.GetName2()+" · 同径工作面未核实为同一定位段，保留各段原标注。");
                return;
            }
            ReviewPinHeadHeight(front,body,faces,work,horizontal,findings);
            ReviewPinWorkingDiameter(front,views,work,axis,horizontal,center,findings);
        }
        catch(COMException error) when(!Rules.IsDraftDisconnect(error.ErrorCode))
        {
            RecordNativeAnnotation("定位销端面及工作外径",front.View,error);
            findings.Add(front.View.GetName2()+" · 定位头高度和定位外径的实体引用待核实。");
        }
    }

    private static double[] CylinderAxis(IFace2 face) =>
        face.GetSurface() is ISurface surface && surface.IsCylinder() ? surface.CylinderParams as double[] : null;

    private bool PinReferenceOn(IView view,object reference,IFace2[] faces)
    {
        var attached=reference is IFace2 face ? new[]{face} :
            reference is IVertex vertex && vertex.GetEdges() is object[] edges ? edges.SelectMany(AdjacentFaces) :
            AdjacentFaces(reference);
        return attached.Any(a=>faces.Any(f=>SameNativeEntity(a,f) ||
            SameNativeEntity(ModelEntity(view,a),f)));
    }

    private void ReviewPinHeadHeight(ViewGeometry front,IBody2 body,IFace2[] faces,IFace2[] walls,bool horizontal,List<string> findings)
    {
        var k=PinPlan.Shaft-1;
        var direction=PinPlan.PinHead;
        if(Math.Abs(direction)!=PinPlan.Shaft) return;
        var sign=Math.Sign(direction);
        var n=Enumerable.Range(0,3).Select(i=>i==k?(double)sign:0).ToArray();
        if(!body.GetExtremePoint(n[0],n[1],n[2],out var x,out var y,out var z) ||
            !body.GetExtremePoint(-n[0],-n[1],-n[2],out var u,out var v,out var w)) return;
        var tip=new[]{x,y,z};
        var end=tip[k];
        var bottom=new[]{u,v,w}[k];
        const double tolerance=Rules.StationTolerance;
        double PlaneAt(IFace2 face,int outward) => face.Normal is double[] normal && normal.Length==3 &&
            normal[k]*outward>.9999 && face.GetSurface() is ISurface plane && plane.IsPlane() &&
            plane.PlaneParams is double[] {Length:>=6} p ? p[k+3] : double.NaN;
        var endFaces=faces.Where(f=>Math.Abs(PlaneAt(f,sign)-end)<=tolerance).ToArray();
        // 只用工作外圆实际连接、朝向安装端且处于两端之间的台肩。锥面边及底部端面均不作安装肩。
        var shoulders=walls.SelectMany(f=>(f.GetEdges() as object[]??Array.Empty<object>()).SelectMany(AdjacentFaces))
            .Distinct().Select(f=>(Face:f,At:PlaneAt(f,-sign)))
            .Where(s=>sign*(end-s.At)>tolerance && sign*(s.At-bottom)>tolerance).ToArray();
        if(shoulders.Length==0) return;
        var shoulder=shoulders[0].At;
        var key=front.View.GetName2()+" · X25 定位头总高";
        if(endFaces.Length==0 || shoulders.Any(s=>Math.Abs(s.At-shoulder)>tolerance))
        {
            findings.Add(key+"的端面或安装肩不唯一，请核对原模型。");
            audit?.Coverage.Set(key,null);
            return;
        }
        var shoulderFaces=shoulders.Select(s=>s.Face).ToArray();
        var basePoint=tip.ToArray();
        basePoint[k]=shoulder;
        var matrix=Frame(front.View).Matrix;
        var i=horizontal?0:1;
        var a=Rules.ProjectPoint(tip,matrix)?[i]??double.NaN;
        var b=Rules.ProjectPoint(basePoint,matrix)?[i]??double.NaN;
        var length=Math.Abs(end-shoulder);
        if(!EquivalentValue(Math.Abs(a-b)/front.Scale,length)) return;
        var low=Math.Min(a,b);
        var high=Math.Max(a,b);
        var tol=tolerance*front.Scale;
        bool Bound(LinearSpan span)
        {
            if(span.Horizontal!=horizontal || span.Dimension.GetOverride() || !span.Dimension.ShowDimensionValue ||
                span.Dimension.ShowParenthesis ||
                !Rules.SameLinearExtent(span.Start,span.End,low,high,tol) || !EquivalentValue(span.CapturedSpan,length) ||
                (audit?.Attached(span.Annotation)??span.Annotation.GetAttachedEntities3() as object[]) is not {Length:2} refs)
                return false;
            bool On(object e,IFace2[] list)=>PinReferenceOn(front.View,e,list);
            return On(refs[0],endFaces) && On(refs[1],shoulderFaces) ||
                On(refs[1],endFaces) && On(refs[0],shoulderFaces);
        }
        var dimension=ReadLinearSpans(front.View).FirstOrDefault(Bound);
        object Pick(double station,IFace2[] list)
        {
            var straight=front.Lines.Where(e=>e.Entity is IEdge && Math.Abs(e.Start[i]-station)<=tol &&
                Math.Abs(e.End[i]-station)<=tol && PinReferenceOn(front.View,e.Entity,list))
                .OrderByDescending(e=>e.Length).FirstOrDefault().Entity;
            if(straight!=null) return straight;
            return front.Rims.Concat(front.EndArcs).Concat(front.Vertices).Concat(front.OutlineVertices)
                .FirstOrDefault(p=>Math.Abs(Coordinate(p,horizontal)-station)<=tol &&
                    PinReferenceOn(front.View,p.Entity,list)).Entity;
        }
        var first=Pick(a,endFaces);
        var last=Pick(b,shoulderFaces);
        RequireProfileSpan(front,horizontal,low,high,preferDirect:true);
        if(dimension==null && audit==null && first!=null && last!=null)
            AddLinear(front,first,last,length,horizontal,pitch.First,fromDatum:true,midpoint:(a+b)/2,
                verify:d=>(dimension=ReadLinearSpans(front.View,new[]{d}).FirstOrDefault(Bound))!=null);
        audit?.Coverage.Set(key,dimension!=null?true:first!=null && last!=null?false:null);
        if(dimension==null) findings.Add(key+" "+Millimetres(length)+" 未核实主视两端关联，请核对。");
        else if(audit==null)
        {
            var id=dimension.Dimension.GetNameForSelection();
            if(!retainedSpans.Any(r=>r.View==front.View.GetName2() && r.Dimension==id))
                retainedSpans.Add((front.View.GetName2(),id,length));
            PluginDiagnosticLog.Record("定位头高度",key+" · "+Millimetres(length));
        }
    }

    private void ReviewPinWorkingDiameter(ViewGeometry front,ViewGeometry[] views,IFace2[] walls,double[] axis,
        bool horizontal,double center,List<string> findings)
    {
        var diameter=2*axis[6];
        bool Bound(ViewGeometry g,IDisplayDimension d,bool primary)
        {
            var kind=audit?.Kind(d)??g.SheetKind(d);
            var prefix=audit?.Prefix(d)??d.GetText(TextPrefix);
            if((kind!=swDimensionType_e.swDiameterDimension && !Rules.DiameterPrefix(prefix)) ||
                d.IsHoleCallout() || d.GetOverride() || !d.ShowDimensionValue || d.ShowParenthesis ||
                (audit?.Annotation(d)??d.GetAnnotation() as IAnnotation) is not IAnnotation note ||
                (audit?.Dangling(note)??note.IsDangling()) ||
                note.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden ||
                (audit?.Attached(note)??note.GetAttachedEntities3() as object[]) is not {Length:1} refs ||
                !PinReferenceOn(g.View,refs[0],walls)) return false;
            if(audit==null && !EquivalentValue(ReadValue(d),diameter) ||
                !Rules.MentionsDiameter((audit==null?DisplayText(d):CheckedText(d)).Replace(',','.'),diameter)) return false;
            if(!primary) return true;
            if(d.GetDisplayData() is not IDisplayData data || data.GetArrowHeadCount()!=2 ||
                data.GetArrowHeadAtIndex2(0) is not double[] a || data.GetArrowHeadAtIndex2(1) is not double[] b ||
                a.Length<2 || b.Length<2) return false;
            var i=horizontal?1:0;
            var radius=diameter*g.Scale/2;
            return Rules.MeasuredExtremes(Math.Min(a[i],b[i]),Math.Max(a[i],b[i]),center-radius,center+radius,g.Scale) &&
                Rules.DatumStation(a[1-i],b[1-i],g.Scale);
        }

        var original=views.Where(g=>g!=front && !Auxiliary(g.View) && DrawingDerivedViews.SameSource(g.View,front.View) &&
            Math.Abs(Rules.ViewAxis(Frame(g.View).Matrix,2))==PinPlan.Shaft)
            .SelectMany(g=>(AuditDimensions(g.View)??Dimensions(g.View)).Where(d=>Bound(g,d,false))
                .Select(d=>(View:g.View,Dimension:d))).ToArray();
        var keeper=(AuditDimensions(front.View)??Dimensions(front.View)).FirstOrDefault(d=>Bound(front,d,true));
        var key=front.View.GetName2()+" · X25 主视定位外径 Ø"+Millimetres(diameter);
        if(audit!=null)
        {
            audit.Coverage.Set(key,keeper!=null?true:original.Length>0?false:null);
            if(keeper==null && original.Length>0) findings.Add(key+"仍在端视，主视原生关联待核实。");
            return;
        }

        var source=original.FirstOrDefault().Dimension;
        var tolerance=source==null?null:DimensionParameter(source)?.Tolerance;
        // 端视含独立说明、检验标记或不同公差时不迁移。新尺寸只能承接完全相同的设计控制。
        if(source!=null && (tolerance==null || original.Any(d=>ProtectedDesignDimension(d.Dimension) ||
            !PlainDiameterText(d.Dimension) || !SameTolerance(source,tolerance,d.Dimension))))
        {
            findings.Add(key+"存在独立要求，保留原生标注供核对。");
            return;
        }
        if(keeper==null)
        {
            var box=front.Bounds;
            var toward=Rules.ViewAxis(Frame(front.View).Matrix,horizontal?0:1)==PinPlan.PinHead;
            var outside=toward?(horizontal?box.Right:box.Top)+pitch.First:(horizontal?box.Left:box.Bottom)-pitch.First;
            var x=horizontal?outside:center;
            var y=horizontal?center:outside;
            var rims=front.Rims.Concat(front.EndArcs).Where(r=>EquivalentValue(r.Diameter,diameter) &&
                SameAxis(r.Axis,axis) && PinReferenceOn(front.View,r.Entity,walls)).ToArray();
            if(CanPlace(x,y))
            foreach(var rim in rims)
            {
                stop.ThrowIfCancellationRequested();
                if(TryCreate(front,rim.Entity,null,diameter,swDimensionType_e.swDiameterDimension,
                    ()=>document.AddDiameterDimension2(x,y,0) as IDisplayDimension,allowRim:true,
                    prepare:d=>
                    {
                        d.DisplayAsLinear=true;
                        if(tolerance!=null && DimensionParameter(d)?.Tolerance is IDimensionTolerance copy)
                            CopyTolerance(source,tolerance,d,copy);
                    },
                    verify:d=>Bound(front,d,true) && (tolerance==null || SameTolerance(source,tolerance,d)),
                    accepted:d=>keeper=d)) break;
            }
        }
        if(keeper==null || tolerance!=null && (!PlainDiameterText(keeper) || !SameTolerance(source,tolerance,keeper)))
        {
            findings.Add(key+"的实体、显示读数或公差未通过核对，保留已有标注。");
            return;
        }
        if(original.Length==0) return;
        CaptureTolerance(front.View,keeper,false,DimensionParameter(keeper),findings);
        var hidden=0;
        foreach(var (view,d) in original)
        {
            HideDimension(d);
            if(d.GetAnnotation() is IAnnotation old && old.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden)
            {
                toleranceProof.Remove((view.GetName2(),d.GetNameForSelection()));
                hidden++;
            }
        }
        PluginDiagnosticLog.Record("定位外径转移",key+" · 原公差已核实 · 隐藏重复 "+hidden+"/"+original.Length);
        if(hidden!=original.Length) findings.Add(key+"仍有端视重复项待核对。");
    }
}
