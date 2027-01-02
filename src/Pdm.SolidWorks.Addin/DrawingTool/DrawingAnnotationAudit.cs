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
        return qualified?.Length >= 3 && view.ReferencedDocument is IPartDoc part
            ? part.FeatureByName(qualified[1]) as IFeature : null;
    }

    private static int DatumViewOrder(IView view, DrawingOrthographicViews projections) =>
        DrawingAnnotationRules.DatumViewOrder(ReferenceEquals(view,projections?.Front),
            ReferenceEquals(view,projections?.Side), ReferenceEquals(view,projections?.Top));

    // 保存前和仅执行必标核对时与完整自检复用同一孔组、槽、剖视和轴段证据。
    internal void CheckMandatory(IView main,List<string> findings)
    {
        using var reads=new HoleDefinitions();
        foreach(var sheet in audit.Pages)
        {
            stop.ThrowIfCancellationRequested();
            var pageViews=sheet.OfType<IView>().ToArray();
            if(pageViews.Any(v=>v.ReferencedDocument is IAssemblyDoc))
                DrawingAssemblyAudit.Check(pageViews,(sheet.FirstOrDefault() as IView)?.GetName2()??"工程图",
                    page.Width,page.Height,findings);
            var views=sheet.OfType<IView>().Where(v=>v.ReferencedDocument is IPartDoc &&
                !audit.LegacyCoordinatePage(v) && !audit.UnverifiedDerived.Contains(v) && !v.IsFlatPatternView()).ToArray();
            if(views.Length==0) continue;
            var family=DrawingOrthographicViews.Identify(views.Where(v=>!DrawingSheetLayout.Isometric(v) &&
                !Auxiliary(v) && v.GetSection()==null && v.GetDetail()==null).ToArray());
            main??=family?.Front;
            CheckAnnotationStandard(views,(sheet.FirstOrDefault() as IView)?.GetName2()??"工程图",findings,false,family,true);
        }
        FinishMachiningCheck("工程图",findings);
        CheckDocumentCoverage(main,findings);
    }

    internal void CheckAnnotationStandard(IView[] views, string sheet, List<string> findings, bool checkExisting,DrawingOrthographicViews orthographic,bool mandatoryOnly=false)
    {
        if (math == null) return;
        var profiles = new List<ViewGeometry>();
        var projected=new List<ViewGeometry>();
        var patterns=new List<ViewGeometry>();
        measuredRings.Clear();
        throughGroups.Clear();
        tableExits.Clear();
        locatedThroughEnds.Clear();
        var sectionIndex = audit.SectionParents();
        var main=orthographic?.Front;
        var outlines=new Lazy<(IView View,DrawingBounds Body)[]>(()=>views
            .Select(v=>(v,DrawingBounds.Read(v).Inset(viewBorder))).ToArray());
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
                    if(audit.SlotCallouts.ContainsKey(view))
                        ProcessThroughSlotCounterbores(geometry,null,new());
                    RegisterBoundary(geometry,DatumViewOrder(view,orthographic)<3,findings);
                    if(!Auxiliary(view)) PrepareMirrorLocations(geometry,findings);
                    CaptureRaisedProfile(geometry);
                    if(audit.Historical) ReadExistingThreadGroups(geometry,audit.Dimensions(view).ToArray());
                    if(audit.HoleMembers.Keys.Any(k=>k.View==view.GetName2())) ReviewThreadLeaders(view,audit,findings,geometry);
                    if(ReferenceEquals(view,main))
                    {
                        SeedMainCenters(geometry);
                        SeedMainHeight(geometry,ReadLinearSpans(view,geometry.OriginalDimensions));
                    }
                    if(!Auxiliary(view)) projected.Add(geometry);
                    var sections=sectionIndex[view].ToArray();
                    if (sections.Length>0) audit.PendingSections.Add(list=>AuditRecessSection(geometry,sections,list,checkExisting));
                    profiles.Add(geometry);
                    // 沉孔孔表与普通孔、螺纹孔共用同一份逐行核对结果。
                    if (sections.Length==0 && view.GetDatumOriginCount()==0) CheckExistingCounterbores(geometry,sections,sheet,findings);
                    else audit.PendingSections.Add(list=>CheckExistingCounterbores(geometry,sections,sheet,list));
                    CheckChamferGroups(geometry,sheet+" · "+view.GetName2(),findings);
                    patterns.Add(geometry);
                }
                foreach (var dimension in AuditDimensions(view) ?? Dimensions(view))
                {
                    if (audit.Annotation(dimension) is not IAnnotation visible ||
                        visible.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden) continue;
                    if(audit.Kind(dimension)==swDimensionType_e.swChamferDimension && !audit.Dangling(visible) &&
                        ReadChamfer(dimension,out var leg,out var angle,audit))
                    {
                        geometry ??= ReadGeometry(view,includeCircles:true,tableOnly:true);
                        CheckChamferTip(geometry,dimension,visible,leg,angle,outlines.Value,sheet,findings);
                    }
                    if(mandatoryOnly) continue;
                    if(!audit.Dangling(visible) && ModelSketchSource(view,dimension,visible,audit))
                        findings.Add(sheet+" · "+view.GetName2()+" · D188 请核对模型草图标注，按成品实体重新关联。");
                    if (NeedsChamferStyle(dimension))
                        findings.Add(sheet + " · " + view.GetName2() + " · " + DrawingAnnotationRules.ChamferStyleFinding);
                    if (listed) continue;
                    // 从显示尺寸的选择名定位所属模型特征。不要在图形刷新后解引用旧的 IDimension。
                    if (audit.DisplayOwner(view,dimension) is not IFeature feature || feature.GetTypeName2() != "Chamfer") continue;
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
        var standardViews=projected.ToArray();
        ReviewFilletStations(standardViews,findings);
        ReviewCrossCuts(patterns.ToArray(),findings,views);
        ReviewLinearViews(standardViews,main,findings);
        ReviewLocalChamferSpans(profiles.ToArray(),main,findings);
        if(standardViews.FirstOrDefault(g=>g.View==main) is ViewGeometry primaryShape)
            PreferMainBaseThickness(standardViews,primaryShape,findings);
        ReviewProjectedSegments(standardViews,main,findings);
        ReviewShortCuts(standardViews,findings);
        pitchRays.Clear();
        CollectSlots(patterns);
        foreach(var g in patterns)
        {
            try { CheckPatterns(g,sheet+" · "+g.View.GetName2(),findings); }
            catch(COMException error)
            {
                RecordNativeAnnotation("孔位复核",g.View,error);
                findings.Add(sheet+" · "+g.View.GetName2()+" · 孔位和槽规格未完整核实。");
            }
        }
        if(!mandatoryOnly) foreach(var g in patterns) ReviewCenterMarks(g,findings);
        ReviewMainDiameters(projected.ToArray(),main,findings);
        var pinFront=projected.FirstOrDefault(g=>g.View==main);
        if(pinFront==null && PinPlan?.PinProfile==true)
        {
            var roots=projected.Where(g=>g.View.GetBaseView()==null).Take(2).ToArray();
            if(roots.Length==1) pinFront=roots[0];
        }
        ReviewPinLocation(pinFront,standardViews,findings);
        ReviewDuplicateHoleDiameters(patterns.ToArray(),findings);
        ReviewDiameterViews(projected.ToArray(),findings);
        VerifySlotTotals(sheet,findings);
        ReviewSlotDepths(patterns.ToArray(),findings,views);
        try
        {
            if(projected.Count>=2)
                foreach(var end in projected.Skip(1).Where(g=>PinPlan?.PinProfile==true
                    ? Math.Abs(DrawingAnnotationRules.ViewAxis(Frame(g.View).Matrix,2))==PinPlan.Shaft
                    : Math.Abs(g.Bounds.X-projected[0].Bounds.X)<=DrawingAnnotationRules.ContactTolerance))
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
