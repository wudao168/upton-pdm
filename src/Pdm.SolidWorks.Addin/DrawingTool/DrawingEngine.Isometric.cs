using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using Rules=Upton.Pdm.SolidWorks.Drawing.DrawingAnnotationRules;
using Layout=Upton.Pdm.SolidWorks.Drawing.DrawingSheetLayout;

namespace Upton.Pdm.SolidWorks.Drawing;

internal sealed partial class DrawingEngine
{
    private static DrawingBounds[] Obstacles(IEnumerable<(IView View,DrawingBounds Bounds)> bodies,
        IReadOnlyList<DrawingDimensionLabel> labels, double border,DrawingBounds title,DrawingBounds[] reserved)
    {
        var occupied=new List<DrawingBounds>{title};
        occupied.AddRange(reserved);
        foreach(var item in bodies)
        {
            occupied.Add(item.Bounds.Inset(border));
            foreach(var note in Notes(item.View)) occupied.Add(DrawingDimensioner.SectionLabelBox(note));
            if(labels==null)
                foreach(var d in DrawingDimensioner.Dimensions(item.View))
                    if(DrawingDimensionLabel.Read(item.View,d,d.GetAnnotation() as IAnnotation) is DrawingDimensionLabel label)
                        occupied.Add(label.Envelope);
        }
        if(labels!=null) occupied.AddRange(labels.Select(l=>l.Envelope));
        return occupied.Where(b=>b.Valid).ToArray();
    }

    // 选择框可能相交。仅在初筛命中时核对实体，标注和净距仍由 Z27 统一检查。
    private static bool VisibleOverlap(IView view,DrawingBounds bounds,(IView View,DrawingBounds Bounds) other,double border)
    {
        var a=Layout.Isometric(view);
        var b=Layout.Isometric(other.View);
        if(!a && !b) return true;
        var first=a ? Layout.ReferenceBounds(view,border) : bounds.Inset(border);
        var second=b ? Layout.ReferenceBounds(other.View,border) : other.Bounds.Inset(border);
        return !first.Valid || !second.Valid || first.Intersects(second,Rules.ViewOverlapTolerance);
    }

    private static bool ClearReference(DrawingBounds b,DrawingBounds area,DrawingBounds[] occupied) =>
        b.Valid && area.Contains(b,.00001) && !occupied.Any(o=>o.Intersects(b.Inset(-Rules.IsoGap),.00001));

    private static Rules.IsoPlacement FreeReference(DrawingBounds area,DrawingBounds[] occupied,
        DrawingBounds body,double w,double h,Rules.LayoutDemand demand,Rules.MainOrientation plan)
    {
        var a=area.Inset(Rules.IsoEdgeMargin);
        return Rules.PlanIsometric(a.Left,a.Bottom,a.Right,a.Top,body.Width,body.Height,w,h,demand,
            occupied.Select(o=>(o.Left,o.Bottom,o.Right,o.Top)).ToArray(),plan?.PlateReference);
    }

    // Z63 以实际保留的同模型正投影为准。裁剪、断裂、局部和轴测不能代替完整的基本投影。
    private static bool CanOmitReference(Rules.MainOrientation plan,IView main,IView[] views)
    {
        if(plan?.SimpleReference!=true || main==null) return false;
        string model=Reference(main), config=main.ReferencedConfiguration;
        if(string.IsNullOrEmpty(model)) return false;
        return plan.BasicViewsSufficient(views.Where(v=>!Layout.Isometric(v) && !v.IsBroken() && !v.IsCropped() &&
            v.GetSection()==null && v.GetDetail()==null && !DrawingDimensioner.Auxiliary(v) &&
            SamePath(Reference(v),model) && string.Equals(v.ReferencedConfiguration,config,StringComparison.OrdinalIgnoreCase))
            .Select(v=>Rules.ViewAxis(v.ModelToViewTransform?.ArrayData as double[],2)));
    }

    private static DrawingBounds ReferenceArea(double width,double height,DrawingBounds title,DrawingBounds frame) =>
        frame.Valid ? frame : Layout.WorkingArea(width,height,title);

    private static void AddReferenceView(IModelDoc2 doc,IDrawingDoc drawing,string source,string config,IView main,
        IView[] views,IReadOnlyList<DrawingDimensionLabel> labels,Rules.MainOrientation plan,double width,double height,
        DrawingBounds title,DrawingBounds frame,DrawingBounds[] reserved,List<string> findings,bool preferSpring=false)
    {
        if(views.Any(Layout.Isometric) || !preferSpring && CanOmitReference(plan,main,views)) return;
        var border=Layout.ViewBorder(width,height);
        var bodies=views.Select(v=>(View:v,Bounds:DrawingBounds.Projection(v,border))).ToArray();
        var body=bodies.FirstOrDefault(b=>ReferenceEquals(b.View,main)).Bounds.Inset(border);
        if(!body.Valid)
        {
            findings.Add("Z63 未能核实主视图实体范围，请复核轴测图安排。");
            return;
        }
        var length=Math.Max(body.Width,body.Height);
        var area=ReferenceArea(width,height,title,frame);
        var occupied=Obstacles(bodies,labels,border,title,reserved);
        IView iso=null;
        bool keep=false;
        try
        {
            var m=main.ModelToViewTransform?.ArrayData as double[];
            var aim=plan?.IsoDirection();
            if(aim.HasValue && m!=null && main.Position is double[] p)
            {
                var a=aim.Value;
                var axes=new[]{a.X,a.Y,a.Z};
                int Sign(int column)=>Math.Sign(axes.Sum(i=>Math.Sign(i)*m[(Math.Abs(i)-1)*3+column]));
                bool first=((ISheet)drawing.GetCurrentSheet()).GetProperties2() is double[] props && props[4]!=0;
                double dist=(first?1:-1)*(length*.7+.04);
                doc.ClearSelection2(true);
                if(Sign(2)>0 && doc.Extension.SelectByID2(main.GetName2(),"DRAWINGVIEW",0,0,0,false,0,null,0))
                    iso=drawing.CreateUnfoldedViewAt3(p[0]+dist*Sign(0),p[1]+dist*Sign(1),0,true) as IView;
                doc.ClearSelection2(true);
            }
            if(iso==null)
                foreach(var name in IsometricNames)
                    if((iso=drawing.CreateDrawViewFromModelView3(source,name,area.X,area.Y,0) as IView)!=null) break;
            if(iso==null) { findings.Add("Z14 无法建立原生轴测图，请核对模型视图。"); return; }
            iso.SetName2(Rules.IsoName);
            if(!string.Equals(iso.ReferencedConfiguration,config,StringComparison.OrdinalIgnoreCase))
                iso.ReferencedConfiguration=config;
            var matrix=iso.ModelToViewTransform?.ArrayData as double[];
            PluginDiagnosticLog.Record("轴测方向",$"目标 {aim} · 实际 {string.Join(",",matrix??Array.Empty<double>())}");
            if(!Rules.IsIsometric(matrix) || !SamePath(Reference(iso),source) ||
               !string.Equals(iso.ReferencedConfiguration,config,StringComparison.OrdinalIgnoreCase)) return;
            if(aim.HasValue)
            {
                if(!Rules.MatchesReference(matrix,aim.Value,false))
                {
                    PluginDiagnosticLog.Record("轴测方向","投影工作面与选向不一致，省略该参考图。");
                    return;
                }
                int axis=aim.Value.Vertical,index=3*(Math.Abs(axis)-1);
                var turn=Math.Atan2(Math.Sign(axis)*matrix[index],Math.Sign(axis)*matrix[index+1]);
                if(Math.Abs(turn)>1e-6) iso.Angle+=turn;
            }
            iso.SetDisplayMode4(false,(int)swDisplayMode_e.swHIDDEN,false,false,true);
            ShowTangentEdges(iso);
            iso.UseParentScale=false;
            iso.UseSheetScale=0;
            Layout.RefreshPlacement(doc);
            DrawingBounds Solid()=>Layout.ReferenceBounds(iso,border);
            var actual=Solid();
            if(!actual.Valid || !(iso.ScaleDecimal>0)) return;
            var demand=Layout.FinalDemand(plan,labels??Array.Empty<DrawingDimensionLabel>(),
                bodies.ToDictionary(b=>b.View,b=>b.Bounds.Inset(border)),out _);
            var place=FreeReference(area,occupied,body,actual.Width,actual.Height,demand,plan);
            var scale=Rules.IsoScale(length,Math.Max(actual.Width,actual.Height)/iso.ScaleDecimal,place.Length/length);
            if(!(scale>0))
            {
                PluginDiagnosticLog.Record("轴测排版","没有可读且满足净距的连续留白，省略自动参考图。");
                return;
            }
            PluginDiagnosticLog.Record("轴测净空",$"可容长边 {place.Capacity*1000:F2} · 上限 {place.Limit*1000:F2} · 目标 {place.Length*1000:F2} · 复杂度 {demand.Band}");
            iso.ScaleDecimal=scale;
            Layout.RefreshPlacement(doc);
            Layout.MoveCenter(iso,Solid(),place.X,place.Y);
            Layout.RefreshPlacement(doc);
            actual=Solid();
            PluginDiagnosticLog.Record("轴测位置",$"目标 {place.X:F5},{place.Y:F5} 实际 {actual.X:F5},{actual.Y:F5} 宽高 {actual.Width:F5},{actual.Height:F5} 区域 {area.Right:F5},{area.Top:F5}");
            var measured=Math.Max(actual.Width,actual.Height);
            if(measured>0 && (Math.Abs(measured-place.Length)>place.Length*.05 ||
                !ClearReference(actual,area,occupied) || Rules.OversizedIsometric(length,measured)))
            {
                // 仅对本次参考图复算一次，实际包络偏大也允许换区或缩小。
                place=FreeReference(area,occupied,body,actual.Width,actual.Height,demand,plan);
                if(place.Length>0)
                {
                    iso.ScaleDecimal*=place.Length/measured;
                    Layout.RefreshPlacement(doc);
                    Layout.MoveCenter(iso,Solid(),place.X,place.Y);
                    Layout.RefreshPlacement(doc);
                    actual=Solid();
                    measured=Math.Max(actual.Width,actual.Height);
                }
            }
            keep=ClearReference(actual,area,occupied) && !Rules.OversizedIsometric(length,measured) &&
                measured+Rules.StationTolerance>=length*Rules.IsoMinimum &&
                iso.UseSheetScale==0 && !iso.UseParentScale &&
                (!aim.HasValue || Rules.MatchesReference(iso.ModelToViewTransform?.ArrayData as double[],aim.Value,true));
            PluginDiagnosticLog.Record("轴测排版",$"长边 {measured/length:P2} · 独立比例 {iso.ScaleDecimal} · 保留 {keep}");
        }
        catch(COMException e)
        {
            PluginDiagnosticLog.Record("轴测排版",e.ToString());
            if(iso==null) findings.Add("Z63 未能建立原生轴测图，请核对模型视图及加工面。");
        }
        finally
        {
            doc.ClearSelection2(true);
            if(!keep && iso!=null)
            {
                if(!Layout.RemoveReference(doc,iso,createdHere:true))
                    findings.Add("Z07 未能安全省略新增参考图，请核对轴测视图。");
                else findings.Add("Z63 新增轴测图未通过方向、关联或净空核对，已保留加工视图，请复核是否需补充参考图。");
            }
        }
    }

    private static void CheckReferences(IView[] views,IView main,List<(IView View,DrawingBounds Bounds)> all,
        List<DrawingDimensionLabel> labels,double width,double height,DrawingBounds title,DrawingBounds frame,DrawingBounds[] reserved,Rules.MainOrientation plan,string page,List<string> findings,IModelDoc2 document)
    {
        var references=views.Where(Layout.Isometric).ToArray();
        if(references.Length==0 || main==null) return;
        double border=Layout.ViewBorder(width,height);
        var body=all.FirstOrDefault(o=>ReferenceEquals(main,o.View)).Bounds.Inset(border);
        var area=ReferenceArea(width,height,title,frame);
        if(references.Length>1) findings.Add(page+" · Z02 请核对重复的轴测视图。");
        var aim=plan?.IsoDirection();
        var redundant=CanOmitReference(plan,main,views);
        // 显示开关是图页级线索，不能按它断言某幅视图有草图，也不能为了参考图改动整页。
        bool temporaryAxes=false;
        try
        {
            temporaryAxes=document.GetUserPreferenceToggle((int)swUserPreferenceToggle_e.swDisplayTemporaryAxes);
            if(document.GetUserPreferenceToggle((int)swUserPreferenceToggle_e.swDisplaySketches))
                findings.Add(page+" · Z66 文档允许显示草图，请核对轴测图中是否有可见模型草图。");
        }
        catch(COMException e)
        {
            PluginDiagnosticLog.Record("轴测图显示设置",e.ToString());
            findings.Add(page+" · Z66 未能核实草图及辅助轴显示设置，请复核轴测图。");
        }
        var demand=Layout.FinalDemand(plan,labels,all.ToDictionary(o=>o.View,o=>o.Bounds.Inset(border)),out _);
        foreach(var v in references)
        {
            var tag=page+" · "+v.GetName2()+" · ";
            var b=Layout.ReferenceBounds(v,border);
            var occupied=Obstacles(all.Where(o=>!ReferenceEquals(o.View,v)),labels.Where(l=>l.View!=v).ToArray(),border,title,reserved);
            if(aim.HasValue && !Rules.MatchesReference(v.ModelToViewTransform?.ArrayData as double[],aim.Value,true))
                findings.Add(tag+"Z64 请核对轴测观察方向、主加工面和安装姿态，避免镜像或倒置。");
            if(!ClearReference(b,area,occupied)) findings.Add(tag+"Z66 轴测图超出可用区域或与标注、视图、说明及标题栏净距不足 10 毫米。");
            else if(body.Valid)
            {
                var place=FreeReference(area,occupied,body,b.Width,b.Height,demand,plan);
                var issue=place.Review(Math.Max(b.Width,b.Height),b.X,b.Y,Math.Max(body.Width,body.Height));
                if(issue.Length>0) findings.Add(tag+issue);
            }
            if(v.UseSheetScale!=0 || v.UseParentScale) findings.Add(tag+"Z05 请使用独立的轴测比例。");
            if(v.GetDisplayMode2()!=(int)swDisplayMode_e.swHIDDEN)
                findings.Add(tag+"Z31 请移除轴测图的隐藏线。");
            int n=0;
            if(DrawingDimensioner.Dimensions(v).Any() || Notes(v).Length!=0 || v.GetCenterMarkCount2(ref n)>0 ||
                v.GetCenterLineCount()>0)
                findings.Add(tag+"Z32 请检查轴测图中的尺寸、注释、中心线或中心符号。");
            else if(redundant && string.Equals(v.GetName2(),Rules.IsoName,StringComparison.OrdinalIgnoreCase))
                findings.Add(tag+"Z63 简单零件已由基本投影表达，请复核是否仍需保留自动轴测图。");
            if(temporaryAxes && v.GetTemporaryAxesCount()>0)
                findings.Add(tag+"Z34 请核对参考轴测图中的临时轴，避免显示辅助轴线。");
            if(!SamePath(Reference(v),Reference(main)) ||
               !string.Equals(v.ReferencedConfiguration,main.ReferencedConfiguration,StringComparison.OrdinalIgnoreCase))
                findings.Add(tag+"Z36 请核对轴测与主视图引用的模型及配置。");
        }
    }
}
