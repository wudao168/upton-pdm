using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using Rules = Upton.Pdm.SolidWorks.Drawing.DrawingAnnotationRules;

namespace Upton.Pdm.SolidWorks.Drawing;

internal sealed partial class DrawingEngine
{
    // 只在生成空白模板时选向，不旋转三维模型，不重写标准视图或切换活动配置。
    private Rules.MainOrientation ReadOrientation(IModelDoc2 model,string configuration,double width,double height,
        bool firstAngle,DrawingStructuralMembers stock,DrawingTransmission drive,DrawingSpring spring,DrawingParameterProperties propertiesForPair=null)
    {
        var timer=System.Diagnostics.Stopwatch.StartNew();
        if (model is not IPartDoc part || !string.Equals(model.ConfigurationManager.ActiveConfiguration?.Name,
            configuration,StringComparison.OrdinalIgnoreCase) ||
            part.GetBodies2((int)swBodyType_e.swSolidBody,true) is not object[] solids ||
            solids.Length==0) return null;
        var low=Enumerable.Repeat(double.PositiveInfinity,3).ToArray();
        var high=Enumerable.Repeat(double.NegativeInfinity,3).ToArray();
        foreach(var solid in solids)
        for (var i=0;i<3;i++)
        {
            foreach (var sign in new[]{-1,1})
            {
                if (solid is not IBody2 current || !current.GetExtremePoint(i==0?sign:0,i==1?sign:0,i==2?sign:0,out var x,out var y,out var z)) return null;
                var value=i==0?x:i==1?y:z;
                if(sign<0) low[i]=Math.Min(low[i],value);
                else high[i]=Math.Max(high[i],value);
            }
        }
        var span=high.Zip(low,(a,b)=>a-b).ToArray();
        var plan=new Rules.MainOrientation(span){FirstAngle=firstAngle};
        if(plan.Axis==0) return null;
        var properties=new[]{configuration,""}.Distinct().Select(scope=>model.Extension.CustomPropertyManager[scope]).ToArray();
        string Property(params string[] keys)
        {
            foreach(var property in properties)
            foreach(var key in keys)
            {
                if(property==null) continue;
                property.Get4(key,true,out var raw,out var resolved);
                if(!string.IsNullOrWhiteSpace(raw)) return string.IsNullOrWhiteSpace(resolved)?raw.Trim():resolved.Trim();
            }
            return "";
        }
        plan.WorkUp=Rules.DirectedAxis(Property(Rules.WorkUpProperty));
        plan.MountNormal=Rules.DirectedAxis(Property(Rules.MountingNormalProperty));
        var name=Property("零件名称","物料名称","名称");
        plan.SourcePath=model.GetPathName();
        plan.Configuration=configuration;
        plan.IdentifyPin(string.IsNullOrWhiteSpace(name)?System.IO.Path.GetFileNameWithoutExtension(plan.SourcePath)??"":name);
        var faces=new List<IFace2>();
        foreach(var solid in solids.Cast<IBody2>())
        {
            if(solid.GetFaces() is not object[] items || items.Any(f=>f is not IFace2)) return null;
            if(solid.IsSheetMetal())
            {
                foreach(var face in items.Cast<IFace2>())
                {
                    stop.ThrowIfCancellationRequested();
                    if(face.FaceInSurfaceSense() && face.GetSurface() is ISurface surface && surface.IsCylinder() &&
                        face.GetFeature() is IFeature feature && DrawingDimensioner.BendFeature(feature.GetTypeName2()))
                        plan.RecordBend(surface.CylinderParams as double[],face.GetBox() as double[]);
                }
            }
            faces.AddRange(items.Cast<IFace2>());
        }
        plan.FaceCount=faces.Count;
        plan.SingleBody=solids.Length==1;
        DrawingDimensioner.ReadOrientationEvidence(plan,faces,low,high,stop);
        if(spring?.Certain==true && spring.Coil && plan.SingleBody)
        {
            // 轴向优先采用设计声明。仅在单条等径螺旋线且外形两横向相同时采用唯一的纵向。
            plan.SpringAxis=spring.Axis;
            if(plan.SpringAxis==0 && spring.Uniform && spring.Kind=="压簧")
            {
                var axes=Enumerable.Range(0,3).Where(i=>Math.Abs(span[(i+1)%3]-span[(i+2)%3])<=Rules.StationTolerance &&
                    Math.Abs(span[i]-span[(i+1)%3])>Rules.StationTolerance).ToArray();
                if(axes.Length==1) plan.SpringAxis=axes[0]+1;
            }
            spring.Axis=plan.SpringAxis;
        }
        if(drive?.Certain==true && drive.Wheel && plan.SingleBody)
            plan.TransmissionAxis=drive.Axis(faces,low,high,stop);
        var area=DrawingSheetLayout.WorkingArea(width,height,default);
        plan.LongStock=stock?.SingleStock==true && span.Max()>=Rules.LongWorkpieceRatio*span.OrderBy(x=>x).ElementAt(1);
        MirrorBatch.Prepare(model,plan,width,height,propertiesForPair,low.Zip(high,(a,b)=>(a+b)/2).ToArray());
        plan.Select(area.Width,area.Height);
        if(plan.LongPlate) PluginDiagnosticLog.Record("长板选向试排",plan.PoseComparison);
        PluginDiagnosticLog.Record("销及端视",$"轴 {plan.Shaft} 导入 {plan.LeadEnd} 销 {plan.IsPin} 短轴 {plan.ShortShaft} 长径比 {plan.Aspect:F3} 竖直 {plan.Up} 端视 {plan.SideFace}/{plan.VerticalFace}");
        PluginDiagnosticLog.Record("工程图主视选向",$"轴 {plan.Axis} · 正反面（孔位，正面沉孔，其他）{plan.Counts(plan.Axis)} / {plan.Counts(-plan.Axis)} · 选择 {plan.Face} · 旋转 {plan.Turns*90}° · {plan.Reason} · {timer.ElapsedMilliseconds} 毫秒");
        return plan;
    }

    private Rules.MainOrientation PlanOrientation(IModelDoc2 model,string configuration,double width,double height,
        bool firstAngle,DrawingStructuralMembers stock,DrawingTransmission drive,DrawingSpring spring,DrawingParameterProperties propertiesForPair=null)
    {
        try
        {
            return ReadOrientation(model,configuration,width,height,firstAngle,stock,drive,spring,propertiesForPair);
        }
        catch(COMException error)
        {
            PluginDiagnosticLog.Record("工程图主视选向",error.ToString());
            return null;
        }
    }

    private static bool AlignedProjection(IView front,IView child,bool horizontal)
    {
        var parent=front.ModelToViewTransform?.ArrayData as double[];
        var projected=child.ModelToViewTransform?.ArrayData as double[];
        int common=horizontal?1:0;
        return Rules.ViewAxis(parent,common)!=0 && Rules.ViewAxis(parent,common)==Rules.ViewAxis(projected,common) &&
            Math.Abs(Rules.ViewAxis(parent,1-common))==Math.Abs(Rules.ViewAxis(projected,2));
    }

    // 只合并新建空白页上成组投影的刷新。图面恢复后再调整比例、强制重建和核对所有视图。
    private static bool TryAutomaticProjection(IDrawingDoc drawing,IModelDoc2 model,string source,
        bool firstAngle,Rules.MainOrientation plan,Action<IModelDoc2> protect)
    {
        var draft=(IModelDoc2)drawing;
        protect(draft);
        IModelView canvas=null;
        try
        {
            if (draft.ActiveView is IModelView current && current.EnableGraphicsUpdate) canvas=current;
        }
        catch(COMException error) when(!Rules.IsDraftDisconnect(error.HResult))
        {
            PluginDiagnosticLog.Record("工程图投影刷新",error.ToString());
        }
        if(canvas!=null)
        {
            var deferred=false;
            try
            {
                try
                {
                    canvas.EnableGraphicsUpdate=false;
                    deferred=!canvas.EnableGraphicsUpdate;
                }
                catch(COMException error) when(!Rules.IsDraftDisconnect(error.HResult))
                {
                    PluginDiagnosticLog.Record("工程图投影刷新",error.ToString());
                }
                if(deferred && TryPlateProjection(drawing,model,source,firstAngle,plan)) return true;
            }
            finally
            {
                canvas.EnableGraphicsUpdate=true;
                if(!canvas.EnableGraphicsUpdate)
                    throw new DrawingSessionException("未能恢复当前工程图刷新，已暂停本批，请核对临时图纸窗口。");
            }
            // TryPlateProjection 只有在原生临时视图已经安全撤回时才允许重试。
            protect(draft);
            if(deferred)
                PluginDiagnosticLog.Record("工程图投影刷新","合并刷新时投影未成立，已撤回本轮视图，按原刷新方式重新核实。");
        }
        return TryPlateProjection(drawing,model,source,firstAngle,plan);
    }

    private static bool TryPlateProjection(IDrawingDoc drawing,IModelDoc2 model,string source,
        bool firstAngle,Rules.MainOrientation plan)
    {
        var doc=(IModelDoc2)drawing;
        var created=new List<IView>();
        var keep=false;
        try
        {
            var normal=new double[3];
            normal[(plan?.Axis ?? 3)-1]=Math.Sign(plan?.Face ?? 3);
            var index=DrawingDimensioner.StandardDirection(normal);
            if (index<1 || model.GetModelViewNames() is not string[] names || names.Length<=index ||
                drawing.GetCurrentSheet() is not ISheet sheet) return false;
            double w=0,h=0;
            sheet.GetSize(ref w,ref h);
            if (w<=0 || h<=0) return false;
            if (DrawingSheetLayout.PlaceNativeView(doc,()=>drawing.CreateDrawViewFromModelView3(
                source,names[index],w*.3,h*(firstAngle ? .66:.34),0)) is not IView front) return false;
            created.Add(front);
            double[] transform;
            if(plan!=null && plan.Turns!=0)
            {
                front.Angle=plan.Turns*Math.PI/2;
                transform=front.ModelToViewTransform?.ArrayData as double[];
                if(plan.Difference(transform)!=null)
                {
                    doc.EditRebuild3();
                    transform=front.ModelToViewTransform?.ArrayData as double[];
                    if(plan.Difference(transform)!=null)
                    {
                        PluginDiagnosticLog.Record("工程图主视方向","原生旋转与目标不符，撤回本次投影。");
                        return false;
                    }
                }
            }
            else transform=front.ModelToViewTransform?.ArrayData as double[];
            if (!Rules.FacesOpening(normal,transform) ||
                front.Position is not double[] p || p.Length<2) return false;
            bool Project(double x,double y)
            {
                var child=DrawingSheetLayout.Project(doc,drawing,front,x,y);
                if(child==null) return false;
                created.Add(child);
                var i = x != p[0] ? 0 : 1;
                if (child.Position is not double[] {Length:>=2} at ||
                    !((at[i]-p[i])*((i==0?x:y)-p[i])>0 && Math.Abs(at[1-i]-p[1-i])<=SheetTolerance)) return false;
                return ReferenceEquals(child.GetBaseView(),front) && DrawingSheetLayout.ParentAligned(child) &&
                    (plan==null || plan.Turns==0 || AlignedProjection(front,child,x!=p[0]));
            }
            if (!Project(p[0],p[1]+h*(firstAngle ? -.26:.26)) ||
                !Project(p[0]+w*(firstAngle ? .26:-.26),p[1])) return false;
            var read=new DrawingProjectionRead();
            var views=DrawingOrthographicViews.Identify(created.ToArray(),read);
            if (views==null || !ReferenceEquals(views.Front,front) || !StandardProjection(views,firstAngle,read)) return false;
            keep=true;
            PluginDiagnosticLog.Record("工程图主视方向",plan==null ? "按标准前视补建两幅原生投影视图。" : "主视图采用 "+names[index]+" 最大画幅方向，保留两幅原生投影视图。");
            return true;
        }
        catch (COMException error) when(!Rules.IsDraftDisconnect(error.HResult))
        {
            PluginDiagnosticLog.Record("工程图主视方向",error.ToString());
            return false;
        }
        finally
        {
            if (!keep)
            {
                foreach (var view in created.AsEnumerable().Reverse())
                {
                    doc.ClearSelection2(true);
                    if (!doc.Extension.SelectByID2(view.GetName2(),"DRAWINGVIEW",0,0,0,false,0,null,0) ||
                        !doc.Extension.DeleteSelection2((int)swDeleteSelectionOptions_e.swDelete_Absorbed))
                        throw new DrawingToolException("板件投影视图未能安全撤除，本件草稿未保存。");
                }
                if (Views(drawing).Any()) throw new DrawingToolException("板件投影视图未清理完整，本件草稿未保存。");
            }
            DrawingSheetLayout.ClearPlacementSelection(doc);
        }
    }
}
