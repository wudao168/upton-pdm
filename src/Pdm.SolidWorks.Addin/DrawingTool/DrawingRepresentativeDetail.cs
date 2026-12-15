using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace Upton.Pdm.SolidWorks.Drawing;

internal sealed partial class DrawingDimensioner
{
    // HS07 只有普通孔且没有可复用的原尺寸时才尝试。阵列定位仍留在母视图，避免跨图重复标值。
    private readonly List<(string Name,string Parent,string Index,double Scale,double[] Axis,string Prefix,string Suffix)> detailProof = new();

    private bool TryRepresentativeDetail(ViewGeometry parent,Anchor[] group,string termination,List<string> findings)
    {
        if (group.Length<2 || !(parent.Scale>0) || Auxiliary(parent.View) || parent.View.GetDetail()!=null ||
            parent.View.GetSection()!=null || detailProof.Any(p=>p.Parent==parent.View.GetName2()) ||
            DrawingAnnotationRules.HasSpecialHoleScope(termination)) return false;
        var hole=group[0];
        if (hole.Axis==null || hole.Diameter*parent.Scale>=DrawingAnnotationRules.DetailCrowdingGap) return false;
        var pitch=group.Skip(1).Min(h=>Math.Sqrt((h.X-hole.X)*(h.X-hole.X)+(h.Y-hole.Y)*(h.Y-hole.Y)))/parent.Scale;
        var first=Profile(parent,hole);
        var scale=DrawingAnnotationRules.DetailScale(parent.Scale,hole.Diameter,pitch,group.Length,
            first!=null && !first.Reverse.HasValue && group.All(h=>SameSpec(first,Profile(parent,h))) &&
            group.All(h=>!DrawingAnnotationRules.HasSpecialHoleScope(parent.Owner(Profile(parent,h).Wall)?.Name)));
        if (!(scale.Denominator>0)) return false;
        var radius=Math.Min(pitch/2,hole.Diameter*1.25);
        if (radius<hole.Diameter*0.65 || parent.Circles.Any(other=>!ReferenceEquals(hole.Entity,other.Entity) &&
            Math.Sqrt((other.X-hole.X)*(other.X-hole.X)+(other.Y-hole.Y)*(other.Y-hole.Y)) <
            (radius+other.Diameter/2)*parent.Scale-EntityTolerance)) return false;
        return CreateVerifiedDetail(parent,hole,scale,radius,group,termination,findings,null);
    }

    private readonly HashSet<IView> attemptedLocationDetails=new();

    private bool TryLocationDetail(ViewGeometry parent,Anchor datum,Anchor hole,bool horizontal,List<string> findings)
    {
        if(findings==null || datum.Entity is not IVertex vertex || hole.Axis==null || !(parent.Scale>0) ||
            Auxiliary(parent.View) || parent.View.GetSection()!=null || parent.View.GetDetail()!=null ||
            detailProof.Any(p=>p.Parent==parent.View.GetName2()) || attemptedLocationDetails.Contains(parent.View)) return false;
        var distance=Math.Sqrt(Math.Pow(datum.X-hole.X,2)+Math.Pow(datum.Y-hole.Y,2))/parent.Scale;
        var plan=DrawingAnnotationRules.LocationDetail(parent.Scale,distance,hole.Diameter);
        if(!(plan.Den>0) || plan.Radius*plan.Num/plan.Den*2>=Math.Min(page.Width,page.Height)) return false;
        attemptedLocationDetails.Add(parent.View);
        var center=new Anchor(null,(datum.X+hole.X)/2,(datum.Y+hole.Y)/2);
        var value=Math.Abs(Coordinate(hole,horizontal)-Coordinate(datum,horizontal))/parent.Scale;
        return CreateVerifiedDetail(parent,center,(plan.Num,plan.Den),plan.Radius,null,null,findings,local=>
        {
            var reference=FindDatumVertex(local,vertex);
            var target=local.Circles.FirstOrDefault(c=>DrawingAnnotationRules.SameOpening(c.Axis,hole.Axis));
            if(reference.Entity==null || target.Entity==null ||
                !AddLinear(local,reference.Entity,target.Entity,value,horizontal,Offset*2,fromDatum:true,
                    verify:d=>d.GetAnnotation() is IAnnotation a && DetailRefersTo(a,hole.Axis) &&
                        a.GetAttachedEntities3() is object[] refs && refs.Contains(reference.Entity))) return false;
            parent.Neighbours=null;
            return true;
        });
    }

    private bool CreateVerifiedDetail(ViewGeometry parent,Anchor hole,(double Numerator,double Denominator) scale,
        double radius,Anchor[] group,string termination,List<string> findings,Func<ViewGeometry,bool> locate)
    {
        var drawing=(IDrawingDoc)document;
        if (drawing.GetCurrentSheet() is not ISheet sheet || parent.View.GetSketch() is not ISketch sketch ||
            sketch.ModelToSketchTransform is not MathTransform plane) return false;
        var ratio=scale.Numerator/scale.Denominator;
        var views=SheetModelViews(drawing).ToArray();
        var occupied=views.Select(DrawingBounds.Read).Where(b=>b.Valid).ToArray();
        var slot=FindSectionSlot(occupied,parent.Bounds,radius*ratio+4*Offset+viewBorder,
            radius*ratio+2.5*Offset+viewBorder,false);
        if (!slot.Valid) return false;
        var center=Project(new[]{hole.X,hole.Y,0d},null,plane);
        var point=Project(new[]{hole.X+radius*parent.Scale,hole.Y,0d},null,plane);
        if (center==null || point==null) return false;
        var r=Math.Sqrt(Math.Pow(point[0]-center[0],2)+Math.Pow(point[1]-center[1],2));
        if (!(r>0)) return false;
        var reserved=new HashSet<string>(views.Select(v=>(v.GetSection() as IDrSection)?.GetLabel() ??
            (v.GetDetail() as IDetailCircle)?.GetLabel()),StringComparer.OrdinalIgnoreCase);
        var index=Enumerable.Range('A',26).Select(i=>((char)i).ToString()).FirstOrDefault(t=>!reserved.Contains(t));
        if (index==null) return false;
        var previousNames=new HashSet<string>(views.Select(v=>v.GetName2()),StringComparer.OrdinalIgnoreCase);
        var oldSketchCount=ActiveSketchSegments(parent.View).Length;
        var oldDetails=parent.View.GetDetailCircleCount2(out _);
        var keep=false;
        ISketchSegment circle=null;
        try
        {
            if (!drawing.ActivateView(parent.View.GetName2())) return false;
            document.ClearSelection2(true);
            var manager=document.SketchManager;
            var previous=manager.AddToDB;
            manager.AddToDB=true;
            try { circle=manager.CreateCircleByRadius(center[0],center[1],0,r); }
            finally { manager.AddToDB=previous; }
            document.ClearSelection2(true);
            if (circle==null || !circle.Select4(false,null)) return false;
            var view=drawing.CreateDetailViewAt4(slot.X,slot.Y,0,(int)swDetViewStyle_e.swDetViewSTANDARD,
                scale.Numerator,scale.Denominator,index,(int)swDetCircleShowType_e.swDetCircleCIRCLE,true,false,false,0) as IView;
            PluginDiagnosticLog.Record("工程图放大范围","索引 "+index+" · 期望倍率 "+ratio+" · 空间 "+slot.X+","+slot.Y+
                " · 轮廓 "+center[0]+","+center[1]+" R"+r+" · 结果 "+view?.GetName2()+" · 比例 "+view?.ScaleDecimal+
                " · 母图 "+(view?.GetBaseView() as IView)?.GetName2()+" · 标号 "+(view?.GetDetail() as IDetailCircle)?.GetLabel());
            if (view==null || view.GetDetail() is not IDetailCircle detail || detail.GetLabel()!=index ||
                !ReferenceEquals(view.GetBaseView(),parent.View) || Math.Abs(view.ScaleDecimal-ratio)>1e-7 ||
                view.ReferencedConfiguration!=parent.View.ReferencedConfiguration ||
                !ReferenceEquals(view.ReferencedDocument,parent.View.ReferencedDocument)) return false;
            // 新建局部图首次 GetOutline 可能仍是整个母视图的外框，先让宿主更新裁剪结果。
            DrawingSheetLayout.RefreshPlacement(document);
            var box=DrawingBounds.Read(view);
            if (box.Valid && !slot.Contains(box,EntityTolerance))
            {
                slot=FindSectionSlot(occupied,parent.Bounds,box.Width/2+4*Offset,box.Height/2+2*Offset,false);
                if (!slot.Valid) return false;
                DrawingSheetLayout.MoveCenter(view,box,slot.X,slot.Y);
                box=DrawingBounds.Read(view);
            }
            PluginDiagnosticLog.Record("工程图放大边界",box.X+","+box.Y+" · "+box.Width+" x "+box.Height+" · 容纳 "+slot.Contains(box,EntityTolerance));
            if (!box.Valid || !slot.Contains(box,EntityTolerance)) return false;
            if (!drawing.ActivateView(view.GetName2())) return false;
            if(locate!=null)
            {
                keep=locate(ReadGeometry(view,includeCircles:true,partCoordinates:true));
                return keep;
            }
            var x=box.X+radius*ratio+viewBorder+Offset;
            var y=box.Y+Offset;
            var prefix=group.Length.ToString(System.Globalization.CultureInfo.InvariantCulture)+"-"+"<MOD-DIAM>";
            var suffix=DrawingAnnotationRules.NativeNote(" "+termination);
            if (termination.StartsWith("深",StringComparison.Ordinal) &&
                document.GetUserPreferenceIntegerValue((int)swUserPreferenceIntegerValue_e.swUnitsLinear)!=(int)swLengthUnit_e.swMM)
                suffix+=" mm";
            // 局部图和母图有不同的视图上下文，必须重新选择局部图内同一开口的圆边。
            var local=ReadGeometry(view,includeCircles:true,partCoordinates:true);
            var target=local.Circles.FirstOrDefault(c=>DrawingAnnotationRules.SameOpening(c.Axis,hole.Axis));
            PluginDiagnosticLog.Record("工程图放大孔组",prefix+" · 直径 "+hole.Diameter+" · 终止 "+suffix+
                " · 局部圆 "+local.Circles.Count+" · 实体 "+(target.Entity!=null));
            if (target.Entity==null || !TryCreate(local,target.Entity,null,hole.Diameter,swDimensionType_e.swDiameterDimension,
                ()=>document.AddDiameterDimension2(x,y,0) as IDisplayDimension,
                prepare:d=>{d.SetText(TextPrefix,prefix);d.SetText(TextSuffix,suffix);},
                verify:d=>{
                    var linked=d.GetAnnotation() is IAnnotation a && DetailRefersTo(a,hole.Axis);
                    PluginDiagnosticLog.Record("工程图放大引用",d.GetText(TextPrefix)+" · "+d.GetText(TextSuffix)+" · 关联 "+linked);
                    return d.GetText(TextPrefix)==prefix && d.GetText(TextSuffix)?.Trim()==suffix.Trim() && linked;
                })) return false;
            detailProof.Add((view.GetName2(),parent.View.GetName2(),index,ratio,hole.Axis,prefix,suffix.Trim()));
            keep=true;
            return true;
        }
        catch (COMException error)
        {
            RecordNativeAnnotation("代表孔放大",parent.View,error);
            return false;
        }
        finally
        {
            document.ClearSelection2(true);
            if (!keep && circle!=null)
            {
                RollbackDerived(drawing,parent,previousNames,oldSketchCount,circle);
                if (parent.View.GetDetailCircleCount2(out _)!=oldDetails)
                    throw new DrawingToolException("放大范围未能安全撤除，草稿未保存。");
                findings.Add(parent.View.GetName2()+" · HS07 未核实放大图的范围或标注，已改在母图处理。");
            }
            drawing.ActivateView(sheet.GetName());
            document.ClearSelection2(true);
        }
    }

    private void RollbackDerived(IDrawingDoc drawing,ViewGeometry parent,HashSet<string> previousNames,
        int oldSketchCount,ISketchSegment sketch)
    {
        foreach (var created in SheetModelViews(drawing).Where(v=>!previousNames.Contains(v.GetName2())).ToArray())
        {
            if (!document.Extension.SelectByID2(created.GetName2(),"DRAWINGVIEW",0,0,0,false,0,null,0) ||
                !document.Extension.DeleteSelection2((int)swDeleteSelectionOptions_e.swDelete_Absorbed))
                throw new DrawingToolException("未能安全撤除派生视图，草稿未保存。");
        }
        document.ClearSelection2(true);
        if (ActiveSketchSegments(parent.View).Length>oldSketchCount && sketch!=null)
        {
            drawing.ActivateView(parent.View.GetName2());
            if (sketch.Select4(false,null)) document.Extension.DeleteSelection2(0);
            document.ClearSelection2(true);
        }
        if (ActiveSketchSegments(parent.View).Length!=oldSketchCount ||
            SheetModelViews(drawing).Any(v=>!previousNames.Contains(v.GetName2())))
            throw new DrawingToolException("无法核实派生视图及其草图已撤除，草稿未保存。");
    }

    private static bool DetailRefersTo(IAnnotation annotation,double[] axis) =>
        annotation.GetAttachedEntities3() is object[] entities && entities.OfType<IEdge>().Any(e=>
            e.GetCurve() is ICurve curve && curve.IsCircle() &&
            DrawingAnnotationRules.SameOpening(curve.CircleParams as double[],axis));

    // HS07/CL04 既有图检查同样沿原生母图关系核对局部图。孔径、数量和开口三者都匹配
    // 才允许局部图承担终止说明；同径的其他孔组不可借用这条标注。
    private IEnumerable<string> DetailHoleTexts(IView parent,Anchor[] rims,string label,List<string> findings)
    {
        foreach (var view in audit.DetailChildren(parent))
        {
            if (view.GetDetail() is not IDetailCircle circle || string.IsNullOrWhiteSpace(circle.GetLabel()) ||
                !(view.ScaleDecimal>parent.ScaleDecimal) || parent.ReferencedDocument==null ||
                !ReferenceEquals(view.ReferencedDocument,parent.ReferencedDocument) ||
                string.IsNullOrWhiteSpace(parent.ReferencedConfiguration) ||
                view.ReferencedConfiguration!=parent.ReferencedConfiguration) continue;
            foreach (var d in audit.Dimensions(view))
            {
                if (audit.Kind(d)!=swDimensionType_e.swDiameterDimension || d.GetOverride() ||
                    audit.Annotation(d) is not IAnnotation a || audit.Dangling(a) ||
                    a.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden ||
                    !rims.Any(r=>DetailRefersTo(a,r.Axis))) continue;
                var text=CheckedText(d);
                if (DrawingAnnotationRules.DetailQuantity(text,rims.Length,rims[0].Diameter)) yield return text;
                else findings.Add(label+" · HS07 请核对局部图 "+circle.GetLabel()+" 的适用数量和孔径。");
            }
        }
    }

    // 重开后必须仍能从局部图追到相同母图、模型、配置、母图基准和孔口。
    private IEnumerable<double> DetailLocations(ViewGeometry parent,Anchor[] holes,bool horizontal,double origin)
    {
        var kind=horizontal?swDimensionType_e.swHorLinearDimension:swDimensionType_e.swVertLinearDimension;
        foreach(var detail in audit.DetailChildren(parent.View))
        {
            if(detail.GetDetail() is not IDetailCircle circle || string.IsNullOrWhiteSpace(circle.GetLabel()) ||
                detail.ScaleDecimal<=parent.Scale || parent.View.ReferencedDocument==null ||
                !ReferenceEquals(detail.ReferencedDocument,parent.View.ReferencedDocument) ||
                detail.ReferencedConfiguration!=parent.View.ReferencedConfiguration) continue;
            foreach(var d in audit.Dimensions(detail))
            {
                if(!FitsDimensionType(d,kind) || d.GetOverride() || audit.Annotation(d) is not IAnnotation a ||
                    audit.Dangling(a) || a.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden ||
                    a.GetAttachedEntities3() is not object[] pair || pair.Length!=2 ||
                    pair.OfType<IVertex>().FirstOrDefault() is not IVertex vertex ||
                    vertex.GetPoint() is not double[] pt || Project(pt,null,parent.View.ModelToViewTransform) is not double[] point ||
                    Math.Abs(point[horizontal?0:1]-origin)>DrawingAnnotationRules.StationTolerance*parent.Scale) continue;
                var value=Math.Abs(audit.Value(d));
                foreach(var p in holes.Where(h=>Math.Abs(Math.Abs(Coordinate(h,horizontal)-origin)/parent.Scale-value)
                    <=DrawingAnnotationRules.StationTolerance && DetailRefersTo(a,h.Axis)))
                    yield return Coordinate(p,horizontal);
            }
        }
    }

    internal void VerifyDetails(DrawingReadback saved,List<string> findings)
    {
        foreach (var item in detailProof)
        {
            var view=saved.Views.FirstOrDefault(v=>v.GetName2()==item.Name);
            if (view==null || view.GetDetail() is not IDetailCircle circle || circle.GetLabel()!=item.Index ||
                view.GetBaseView() is not IView parent || parent.GetName2()!=item.Parent ||
                Math.Abs(view.ScaleDecimal-item.Scale)>1e-7 || !(view.ScaleDecimal>parent.ScaleDecimal) ||
                !saved.Dimensions(view).Any(d=>saved.Annotation(d) is IAnnotation a && !saved.Dangling(a) &&
                    a.Visible!=(int)swAnnotationVisibilityState_e.swAnnotationHidden && saved.Prefix(d)==item.Prefix &&
                    d.GetText(TextSuffix)?.Trim()==item.Suffix && DetailRefersTo(a,item.Axis)))
                findings.Add(item.Name+" · HS07 重开后未核实局部图的母图索引、比例、孔口或适用数量。");
        }
    }
}