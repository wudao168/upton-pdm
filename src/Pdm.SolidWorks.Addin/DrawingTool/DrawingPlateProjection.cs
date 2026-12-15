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
    private static double[] PlateNormal(IModelDoc2 model,string configuration)
    {
        if (model is not IPartDoc part || !string.Equals(model.ConfigurationManager.ActiveConfiguration?.Name,
            configuration,StringComparison.OrdinalIgnoreCase) ||
            part.GetBodies2((int)swBodyType_e.swSolidBody,true) is not object[] solids ||
            solids.Length==0 || solids[0] is not IBody2 body) return null;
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
        var axis=Rules.MainProjectionAxis(span);
        if (axis<0) return null;
        var fallback=new double[3];
        fallback[axis]=1;
        if(solids.Length!=1 || body.GetFaces() is not object[] faces) return fallback;
        var envelope=span[(axis+1)%3]*span[(axis+2)%3];
        var candidates=new List<(double[] Normal,int Loops,double Area)>();
        foreach (var face in faces.OfType<IFace2>())
        {
            if (face.Normal is not double[] n || n.Length<3 || !Rules.TrueShape(n[axis])) continue;
            var area=face.GetArea();
            if (area<envelope*Rules.PlateAreaFraction || face.GetBox() is not double[] box || box.Length<6 ||
                Math.Abs((box[axis]+box[axis+3])/2-(n[axis]>0?high:low)[axis])>Rules.StationTolerance) continue;
            var outside=(face.GetLoops() as object[])?.OfType<ILoop2>().FirstOrDefault(l=>l.IsOuter());
            if (outside?.GetEdges() is not object[] edges || !Rules.BroadFace(area,envelope,
                edges.OfType<IEdge>().Where(e=>e.GetCurve() is ICurve c && c.IsLine()).Take(2).Count())) continue;
            candidates.Add((n,face.GetLoopCount(),area));
        }
        // 面积相当时优先朝向孔口较多的一面，完全对称时保持标准正向。
        return candidates.OrderByDescending(c=>c.Loops).ThenByDescending(c=>c.Area)
            .ThenByDescending(c=>c.Normal[axis]).FirstOrDefault().Normal ?? fallback;
    }

    private static bool TryPlateProjection(IDrawingDoc drawing,IModelDoc2 model,string source,
        string configuration,bool firstAngle,bool standardFront=false)
    {
        var doc=(IModelDoc2)drawing;
        var created=new List<IView>();
        var keep=false;
        try
        {
            var normal=standardFront ? new[]{0d,0d,1d} : PlateNormal(model,configuration);
            if (normal==null) return false;
            var index=DrawingDimensioner.StandardDirection(normal);
            if (index<1 || (index==1 && !standardFront) || model.GetModelViewNames() is not string[] names || names.Length<=index ||
                drawing.GetCurrentSheet() is not ISheet sheet) return false;
            double w=0,h=0;
            sheet.GetSize(ref w,ref h);
            if (w<=0 || h<=0) return false;
            if (drawing.CreateDrawViewFromModelView3(source,names[index],w*.3,h*(firstAngle ? .66:.34),0) is not IView front) return false;
            created.Add(front);
            if (!Rules.FacesOpening(normal,front.ModelToViewTransform?.ArrayData as double[]) ||
                front.Position is not double[] p || p.Length<2) return false;
            bool Project(double x,double y)
            {
                doc.ClearSelection2(true);
                if (!doc.Extension.SelectByID2(front.GetName2(),"DRAWINGVIEW",0,0,0,false,0,null,0) ||
                    drawing.CreateUnfoldedViewAt3(x,y,0,false) is not IView child) return false;
                created.Add(child);
                return ReferenceEquals(child.GetBaseView(),front);
            }
            if (!Project(p[0],h*(firstAngle ? .24:.76)) || !Project(w*.74,p[1])) return false;
            var views=DrawingOrthographicViews.Identify(created.ToArray());
            if (views==null || !ReferenceEquals(views.Front,front)) return false;
            keep=true;
            PluginDiagnosticLog.Record("工程图主视方向",standardFront ? "按标准前视补建两幅原生投影视图。" : "主视图采用 "+names[index]+" 最大画幅方向，保留两幅原生投影视图。");
            return true;
        }
        catch (COMException error)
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
            doc.ClearSelection2(true);
        }
    }
}
