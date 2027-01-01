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
    private readonly List<(string Name,string Parent,string Index,double Scale,double[] Axis,DrawingAnnotationRules.NativeHole Spec)> detailProof = new();

    private bool TryRepresentativeDetail(ViewGeometry parent,Anchor[] group,string termination,List<string> findings)
    {
        if (group.Length<2 || !(parent.Scale>0) || Auxiliary(parent.View) || parent.View.GetDetail()!=null ||
            parent.View.GetSection()!=null || detailProof.Any(p=>p.Parent==parent.View.GetName2()) ||
            DrawingAnnotationRules.HasSpecialHoleScope(termination)) return false;
        var hole=group[0];
        if (hole.Axis==null) return false;
        var pitch=group.Skip(1).Min(h=>Math.Sqrt((h.X-hole.X)*(h.X-hole.X)+(h.Y-hole.Y)*(h.Y-hole.Y)))/parent.Scale;
        var first=Profile(parent,hole);
        var scale=DrawingAnnotationRules.DetailScale(parent.Scale,hole.Diameter,pitch,group.Length,
            first!=null && !first.Reverse.HasValue && group.All(h=>SameSpec(first,Profile(parent,h)) &&
                DrawingAnnotationRules.SameControl(OpeningControl(parent,hole.Entity),OpeningControl(parent,h.Entity))) &&
            group.All(h=>!DrawingAnnotationRules.HasSpecialHoleScope(parent.Owner(Profile(parent,h).Wall)?.Name)));
        if (!(scale.Denominator>0)) return false;
        // F47 先核实已有较清晰的同一孔口。只沿相同模型、配置和实体重用真形，不按同径替换。
        var spec=new DrawingAnnotationRules.NativeHole(group.Length,hole.Diameter,
            termination.Replace("圆周均布","").Trim(),uniform:termination.Contains("圆周均布"));
        foreach(var alt in ClearExistingViews(parent,hole,scale.Numerator/scale.Denominator))
        {
            var target=alt.Circles.First(c=>Equals(c.Entity,hole.Entity));
            var visible=group.Where(h=>alt.Circles.Any(c=>Equals(h.Entity,c.Entity) &&
                DrawingAnnotationRules.SameOpening(h.Axis,c.Axis))).ToArray();
            if(visible.Length!=group.Length || Dimensions(alt.View).Any(d=>RefersToHole(d,visible))) continue;
            var x=target.X<alt.Bounds.X?alt.Bounds.Left-Offset:alt.Bounds.Right+Offset;
            var y=target.Y<alt.Bounds.Y?alt.Bounds.Bottom-Offset:alt.Bounds.Top+Offset;
            var local=alt.Circles.Where(c=>visible.Any(h=>Equals(h.Entity,c.Entity))).ToArray();
            if(local.Length==group.Length && CanPlace(x,y) &&
                PreferNativeHole(alt,target,x,y,spec,out _,members:local,issues:findings)) return true;
        }
        var radius=Math.Min(pitch/2,hole.Diameter*1.25);
        if (radius<hole.Diameter*0.65 || parent.Circles.Any(other=>!ReferenceEquals(hole.Entity,other.Entity) &&
            Math.Sqrt((other.X-hole.X)*(other.X-hole.X)+(other.Y-hole.Y)*(other.Y-hole.Y)) <
            (radius+other.Diameter/2)*parent.Scale-EntityTolerance)) return false;
        return CreateVerifiedDetail(parent,hole,scale,radius,group,termination,findings,null);
    }

    private IEnumerable<ViewGeometry> ClearExistingViews(ViewGeometry parent,Anchor target,double minimum) =>
        machiningViews.Where(v=>v.View!=parent.View && v.Scale>=minimum && v.Scale>parent.Scale &&
            !v.View.IsBroken() && !v.View.IsCropped() && v.View.GetSection()==null &&
            v.View.GetDetail()==null && v.View.ReferencedConfiguration==parent.View.ReferencedConfiguration &&
            Equals(v.View.ReferencedDocument,parent.View.ReferencedDocument) &&
            v.Circles.Count(c=>Equals(c.Entity,target.Entity) &&
                DrawingAnnotationRules.SameOpening(c.Axis,target.Axis))==1).OrderByDescending(v=>v.Scale);

    // D112 两端均须能落到可见实线。所在位置用图纸坐标，不能拿零件长度和纸面距离比较。
    private static bool ShortSide(ViewGeometry g,int axis,double lo,double hi,out int side)
    {
        side=0;
        var b=g.Bounds.Inset(g.Border);
        if(!b.Valid || !(hi>lo)) return false;
        var low=axis==0?b.Bottom:b.Left;
        var high=axis==0?b.Top:b.Right;
        var cross=1-axis;
        var nearLow=0.0;
        var nearHigh=0.0;
        foreach(var station in new[]{lo,hi})
        {
            var faces=g.Lines.Where(l=>l.Entity is IEdge && l.Aligned(axis!=0) &&
                Close(l.Start[axis],station) && Close(l.End[axis],station)).ToArray();
            if(faces.Length==0) return false;
            nearLow=Math.Max(nearLow,faces.Min(l=>Math.Min(l.Start[cross],l.End[cross]))-low);
            nearHigh=Math.Max(nearHigh,high-faces.Max(l=>Math.Max(l.Start[cross],l.End[cross])));
        }
        side=DrawingAnnotationRules.NearDetailSide(nearLow,nearHigh);
        return true;
    }

    private void ReviewShortCuts(ViewGeometry[] views,List<string> findings)
    {
        List<DrawingDimensionLabel> labels=null;
        Dictionary<IView,DrawingBounds> bodies=null;
        bool ClearRail(ViewGeometry g,LinearSpan span,double target)
        {
            if(labels==null)
            {
                // 尝试局部放大后，缓存里可能还有已撤掉的临时视图。只访问本轮有效投影。
                bodies=views.GroupBy(t=>t.View)
                    .ToDictionary(t=>t.Key,t=>t.First().Bounds.Inset(t.First().Border));
                labels=bodies.Keys.SelectMany(v=>Dimensions(v)
                    .Select(d=>d.GetAnnotation() is IAnnotation a &&
                        a.Visible!=(int)swAnnotationVisibilityState_e.swAnnotationHidden
                        ? DrawingDimensionLabel.Read(v,d,a) : null)).Where(l=>l!=null).ToList();
            }
            var label=labels.FirstOrDefault(l=>Equals(l.Annotation,span.Annotation));
            if(label==null || !DrawingDimensionLabel.TryVerifiedRail(label,labels,bodies,page,title,pitch,target))
                return false;
            g.OriginalLocationSpans=null;
            return true;
        }
        foreach(var g in views)
        {
            if(!(g.Scale>0) || Auxiliary(g.View) || g.View.IsBroken() || g.View.IsCropped() ||
                g.View.GetSection()!=null || g.View.GetDetail()!=null ||
                detailProof.Any(p=>p.Parent==g.View.GetName2())) continue;
            var spans=g.OriginalLocationSpans??=ReadLinearSpans(g.View,g.OriginalDimensions);
            foreach(var s in spans.Where(t=>t.Length<=DrawingAnnotationRules.DetailCrowdingGap*.5))
            {
                stop.ThrowIfCancellationRequested();
                if(s.ChainAnchor!=null || s.Annotation.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden ||
                    s.Annotation.IsDangling() || !PlainLinearCandidate(s.Dimension)) continue;
                var owner=audit!=null ? audit.DisplayOwner(g.View,s.Dimension) :
                    DimensionParameter(s.Dimension)?.GetFeatureOwner() as IFeature;
                bool ProfileType(string kind)=>kind!=null && (kind.StartsWith("Cut",StringComparison.OrdinalIgnoreCase) ||
                    kind.StartsWith("Boss",StringComparison.OrdinalIgnoreCase) || kind=="Extrusion" || kind=="Slot");
                if(owner==null || !ProfileType(owner.GetTypeName2()) && !ProfileType(owner.GetTypeName())) continue;
                int axis=s.Horizontal?0:1,cross=1-axis;
                var rail=s.Position[cross];
                double? Witness(double station)
                {
                    foreach(var line in s.WitnessLines)
                    {
                        var i=line.Length-6;
                        if(i<0 || !Close(line[i+axis],station) || !Close(line[i+axis+3],station)) continue;
                        double a=line[i+cross],b=line[i+cross+3];
                        return Math.Abs(a-rail)>Math.Abs(b-rail)?a:b;
                    }
                    return null;
                }
                if(Witness(s.Start) is not double low || Witness(s.End) is not double high) continue;
                var reach=Math.Max(Math.Abs(rail-low),Math.Abs(rail-high));
                var gap=DrawingAnnotationRules.DetailCrowdingGap;
                if(reach<gap*2 || !ShortSide(g,axis,s.Start,s.End,out _)) continue;
                var box=g.Bounds.Inset(g.Border);
                var min=axis==0?box.Bottom:box.Left;
                var max=axis==0?box.Top:box.Right;
                var lowReach=Math.Max(low,high)-min;
                var highReach=max-Math.Min(low,high);
                var margin=DrawingAnnotationRules.TemplateRailTolerance;
                if(lowReach<=gap && rail<min && min-rail<=pitch.First+pitch.Step+margin ||
                    highReach<=gap && rail>max && rail-max<=pitch.First+pitch.Step+margin) continue;
                var notice=g.View.GetName2()+" · D112 小特征 "+Millimetres(s.Length/g.Scale)+
                    " 的尺寸界线较长，请核对两端轮廓及局部放大位置。";
                if(audit!=null) { findings.Add(notice); continue; }
                var placed=false;
                foreach(var side in lowReach<highReach?new[]{-1,1}:new[]{1,-1})
                {
                    if((side<0?lowReach:highReach)>gap) continue;
                    foreach(var offset in new[]{pitch.First,pitch.First+pitch.Step})
                    {
                        var target=side<0?min-offset:max+offset;
                        if(Math.Max(Math.Abs(target-low),Math.Abs(target-high))>=reach-margin ||
                            !ClearRail(g,s,target)) continue;
                        placed=true;
                        break;
                    }
                    if(placed) break;
                }
                if(placed) continue;
                var matrix=g.View.ModelToViewTransform.ArrayData as double[];
                foreach(var other in views)
                {
                    if(other.View==g.View || !(other.Scale>0) || Auxiliary(other.View) ||
                        other.View.GetSection()!=null || other.View.GetDetail()!=null ||
                        other.View.IsBroken() || other.View.IsCropped() ||
                        !ReferenceEquals(other.View.ReferencedDocument,g.View.ReferencedDocument) ||
                        string.IsNullOrWhiteSpace(g.View.ReferencedConfiguration) ||
                        other.View.ReferencedConfiguration!=g.View.ReferencedConfiguration ||
                        other.View.ModelToViewTransform?.ArrayData is not double[] transform ||
                        !DrawingAnnotationRules.ProjectLinearStations(matrix,transform,axis,s.Start,s.End,
                            out var dir,out var a,out var b) ||
                        !ShortSide(other,dir,a,b,out var side) || side==0 ||
                        !CopyShoulder(other,g.View,s,dir==0,a,b,side)) continue;
                    placed=true;
                    labels=null;
                    break;
                }
                if(placed) continue;
                var scale=DrawingAnnotationRules.ShortCutScale(g.Scale,s.Length/g.Scale,reach);
                if(!(scale.Denominator>0)) { findings.Add(notice); continue; }
                var mid=(low+high)*.5;
                var station=(s.Start+s.End)*.5;
                var center=new Anchor(null,s.Horizontal?station:mid,s.Horizontal?mid:station);
                var radius=(Math.Max(s.Length,Math.Abs(high-low))*.5+DrawingAnnotationRules.DetailCrowdingGap)/g.Scale;
                if(!g.Bounds.Contains(center.X,center.Y) || radius*scale.Numerator/scale.Denominator*2>Math.Min(page.Height,page.Width)/3)
                { findings.Add(notice); continue; }
                labels=null;
                PluginDiagnosticLog.Record("切除局部放大",owner.Name+" · "+center.X+","+center.Y+" R"+radius+" · 界线 "+reach);
                if(!CreateVerifiedDetail(g,center,scale,radius,null,null,findings,local=>
                {
                    var target=local.View.ModelToViewTransform.ArrayData as double[];
                    if(!DrawingAnnotationRules.ProjectLinearStations(matrix,target,axis,s.Start,s.End,
                        out var dir,out var lo,out var hi) || dir!=axis) return false;
                    var copied=ShortSide(local,dir,lo,hi,out var side) &&
                        CopyShoulder(local,g.View,s,s.Horizontal,lo,hi,side==0?1:side);
                    PluginDiagnosticLog.Record("切除放大引用",owner.Name+" · 复制 "+copied+" · 两端 "+lo+","+hi+" · 比例 "+local.Scale);
                    return copied;
                })) findings.Add(g.View.GetName2()+" · D112 短切除尺寸 "+Millimetres(s.Length/g.Scale)+" 未能核实放大图的两端实体，已保留原值，请核对切除起点和实际轮廓。");
                break;
            }
        }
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
        foreach(var alt in ClearExistingViews(parent,hole,plan.Num/plan.Den))
        {
            var target=alt.Circles.First(c=>Equals(c.Entity,hole.Entity));
            var reference=FindDatumVertex(alt,vertex);
            if(reference.Entity==null) continue;
            var oldAxis=DrawingAnnotationRules.ViewAxis(parent.View.ModelToViewTransform?.ArrayData as double[],horizontal?0:1);
            var newAxis=DrawingAnnotationRules.ViewAxis(alt.View.ModelToViewTransform?.ArrayData as double[],horizontal?0:1);
            if(oldAxis==0 || oldAxis!=newAxis || !EquivalentValue(value,Math.Abs(Coordinate(target,horizontal)-
                Coordinate(reference,horizontal))/alt.Scale)) continue;
            if(AddLinear(alt,reference.Entity,target.Entity,value,horizontal,Offset*2,fromDatum:true,
                verify:d=>d.GetAnnotation() is IAnnotation a && DetailRefersTo(a,hole.Axis) &&
                    a.GetAttachedEntities3() is object[] refs && refs.Contains(reference.Entity))) return true;
        }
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
        var index=DrawingDerivedViews.NextLabel(drawing,views);
        if (index==null) return false;
        var previousNames=new HashSet<string>(views.Select(v=>v.GetName2()),StringComparer.OrdinalIgnoreCase);
        var oldSketchCount=ActiveSketchSegments(parent.View).Length;
        var oldDetails=parent.View.GetDetailCircleCount2(out _);
        var keep=false;
        ISketchSegment circle=null;
        try
        {
            if (!DrawingSheetLayout.ActivateForPlacement(drawing,parent.View)) return false;
            document.ClearSelection2(true);
            var manager=document.SketchManager;
            var previous=manager.AddToDB;
            manager.AddToDB=true;
            try { circle=manager.CreateCircleByRadius(center[0],center[1],0,r); }
            finally { manager.AddToDB=previous; }
            document.ClearSelection2(true);
            if (circle==null || !circle.Select4(false,null)) return false;
            var view=DrawingSheetLayout.PlaceNativeView(document,()=>drawing.CreateDetailViewAt4(
                slot.X,slot.Y,0,(int)swDetViewStyle_e.swDetViewSTANDARD,scale.Numerator,scale.Denominator,
                index,(int)swDetCircleShowType_e.swDetCircleCIRCLE,true,false,false,0)) as IView;
            PluginDiagnosticLog.Record("工程图放大范围","索引 "+index+" · 期望倍率 "+ratio+" · 空间 "+slot.X+","+slot.Y+
                " · 轮廓 "+center[0]+","+center[1]+" R"+r+" · 结果 "+view?.GetName2()+" · 比例 "+view?.ScaleDecimal+
                " · 母图 "+(view?.GetBaseView() as IView)?.GetName2()+" · 标号 "+(view?.GetDetail() as IDetailCircle)?.GetLabel());
            if (view==null || view.GetDetail() is not IDetailCircle detail || detail.GetLabel()!=index ||
                !ReferenceEquals(view.GetBaseView(),parent.View) || Math.Abs(view.ScaleDecimal-ratio)>1e-7 ||
                !DrawingDerivedViews.SameSource(view,parent.View)) return false;
            DrawingEngine.ShowTangentEdges(view);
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
            if (!DrawingSheetLayout.ActivateForPlacement(drawing,view)) return false;
            if(locate!=null)
            {
                keep=locate(ReadGeometry(view,includeCircles:true,partCoordinates:true));
                return keep;
            }
            var x=box.X+radius*ratio+viewBorder+Offset;
            var y=box.Y+Offset;
            var local=ReadGeometry(view,includeCircles:true,partCoordinates:true);
            var target=local.Circles.FirstOrDefault(c=>DrawingAnnotationRules.SameOpening(c.Axis,hole.Axis));
            var spec=new DrawingAnnotationRules.NativeHole(group.Length,hole.Diameter,
                termination.Replace("圆周均布","").Trim(),uniform:termination.Contains("圆周均布"));
            if(target.Entity==null || !PreferNativeHole(local,target,x,y,spec)) return false;
            detailProof.Add((view.GetName2(),parent.View.GetName2(),index,ratio,hole.Axis,spec));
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
        int oldSketchCount,params ISketchSegment[] sketches)
    {
        foreach (var created in SheetModelViews(drawing).Where(v=>!previousNames.Contains(v.GetName2())).ToArray())
        {
            if (!document.Extension.SelectByID2(created.GetName2(),"DRAWINGVIEW",0,0,0,false,0,null,0) ||
                !document.Extension.DeleteSelection2((int)swDeleteSelectionOptions_e.swDelete_Absorbed))
                throw new DrawingToolException("未能安全撤除派生视图，草稿未保存。");
        }
        document.ClearSelection2(true);
        RemoveSectionSketch(drawing,parent.View,oldSketchCount,sketches);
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
                    a.Visible!=(int)swAnnotationVisibilityState_e.swAnnotationHidden && saved.Callout(d) &&
                    item.Spec.Conflict(DisplayText(d)).Length==0 && DetailRefersTo(a,item.Axis)))
                findings.Add(item.Name+" · HS07 重开后未核实局部图的母图索引、比例、孔口或适用数量。");
        }
    }
}
