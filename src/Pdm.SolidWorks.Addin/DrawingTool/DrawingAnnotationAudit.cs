using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace Upton.Pdm.SolidWorks.Drawing;

internal sealed partial class DrawingDimensioner
{
    private static IFeature DisplayFeature(IView view,IDisplayDimension dimension)
    {
        var qualified = dimension.GetNameForSelection()?.Split('@');
        return qualified?.Length >= 2 && view.ReferencedDocument is IPartDoc part
            ? part.FeatureByName(qualified[1]) as IFeature : null;
    }

    private static int DatumViewOrder(IView view, DrawingOrthographicViews projections) =>
        DrawingAnnotationRules.DatumViewOrder(ReferenceEquals(view,projections?.Front),
            ReferenceEquals(view,projections?.Side), ReferenceEquals(view,projections?.Top));

    internal void CheckAnnotationStandard(IView[] views, string sheet, List<string> findings, bool checkExisting,DrawingOrthographicViews orthographic)
    {
        if (math == null) return;
        var profiles = new List<ViewGeometry>();
        var projected=new List<ViewGeometry>();
        measuredRings.Clear();
        throughGroups.Clear();
        var sectionIndex = audit.SectionParents();
        var main=orthographic?.Front;
        // 与生成顺序一致。侧视图的 X 可能是俯视图反向的 Y，不依赖文件中的枚举顺序。
        foreach (var view in views.Where(view => !DrawingSheetLayout.Isometric(view))
            .OrderBy(v=>DatumViewOrder(v,orthographic)))
        {
            try
            {
                var listed = false;
                ViewGeometry geometry = null;
                if (view.ReferencedDocument is IPartDoc && view.GetSection() == null && view.GetDetail() == null)
                {
                    geometry = ReadGeometry(view, includeCircles: true);
                    RegisterBoundary(geometry,DatumViewOrder(view,orthographic)<3);
                    CaptureRaisedProfile(geometry);
                    if(ReferenceEquals(view,main))
                    {
                        SeedMainCenters(geometry);
                        SeedMainHeight(geometry,ReadLinearSpans(view,geometry.OriginalDimensions));
                    }
                    if(!Auxiliary(view)) projected.Add(geometry);
                    var sections=sectionIndex[view].ToArray();
                    if (sections.Length>0) audit.PendingSections.Add(list=>AuditRecessSection(geometry,sections,list,checkExisting));
                    if (checkExisting)
                    {
                        profiles.Add(geometry);
                        if (sections.Length==0) CheckExistingCounterbores(geometry,sections,sheet,findings);
                        else audit.PendingSections.Add(list=>CheckExistingCounterbores(geometry,sections,sheet,list));
                        CheckChamferGroups(geometry,sheet+" · "+view.GetName2(),findings);
                    }
                    CheckPatterns(geometry, sheet + " · " + view.GetName2(), findings);
                }
                foreach (var dimension in AuditDimensions(view) ?? Dimensions(view))
                {
                    if (audit.Annotation(dimension) == null) continue;
                    if (NeedsChamferStyle(dimension))
                        findings.Add(sheet + " · " + view.GetName2() + " · " + DrawingAnnotationRules.ChamferStyleFinding);
                    if (listed) continue;
                    // 从显示尺寸的选择名定位所属模型特征。不要在图形刷新后解引用旧的 IDimension。
                    if (DisplayFeature(view,dimension) is not IFeature feature || feature.GetTypeName2() != "Chamfer") continue;
                    geometry ??= ReadGeometry(view, includeCircles: true);
                    if (IsVisibleChamferAttachment(geometry, dimension, feature.Name)) continue;
                    findings.Add(sheet + " · " + view.GetName2() + " · " + DrawingAnnotationRules.ChamferAttachmentFinding);
                    listed = true;
                }
            }
            catch (COMException error)
            {
                RecordNativeAnnotation("规则自检", view, error);
                findings.Add(sheet + " · " + view.GetName2() + " · 视图的标注引用未能完整核实。");
            }
        }
        try
        {
            if(projected.Count>=2)
                foreach(var end in projected.Skip(1).Where(g=>Math.Abs(g.Bounds.X-projected[0].Bounds.X)<=DrawingAnnotationRules.ContactTolerance))
                    PinDimensions(projected[0],end,null,findings);
        }
        catch(COMException error)
        {
            if(views.Length>0) RecordNativeAnnotation("对尖及外径自检",views[0],error);
            findings.Add(sheet+" · 请核对对尖和主体外径的尺寸引用。");
        }
        try
        {
            CheckBlindGroups(views,sheet,findings,profiles);
        }
        catch (COMException error)
        {
            if (views.Length > 0) RecordNativeAnnotation("同径异深孔复核",views[0],error);
            findings.Add(sheet + " · CL04 同径异深孔的模型证据读取不完整，请复核。");
        }
    }
}
