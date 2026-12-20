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
    private readonly Dictionary<string,(string Model,string Config,double[] Axis,bool Half)> breakouts=new(StringComparer.OrdinalIgnoreCase);

    // P04 原位剖开需要侧向实投影。沿视图法向从实体最前端量至孔轴，不使用图框宽度或经验深度。
    private bool TryInPlace(ViewGeometry parent,Anchor mouth,double[] shoulder,IEnumerable<ViewGeometry> views,
        Func<ViewGeometry,bool> measure,bool half=false)
    {
        if(mouth.Axis==null || shoulder==null || parent.View.ReferencedDocument is not IModelDoc2 model ||
            model is not IPartDoc part || part.GetBodies2((int)swBodyType_e.swSolidBody,true) is not object[] solids ||
            solids.Length!=1 || solids[0] is not IBody2 body || document is not IDrawingDoc drawing ||
            drawing.GetCurrentSheet() is not ISheet sheet) return false;
        foreach(var side in views)
        {
            stop.ThrowIfCancellationRequested();
            var view=side.View;
            if(view==parent.View || !ReferenceEquals(view.ReferencedDocument,model) ||
                view.ReferencedConfiguration!=parent.View.ReferencedConfiguration ||
                !AxialProjection(view,mouth.Axis,out var horizontal,out var center) ||
                view.GetSection()!=null || view.GetDetail()!=null || view.GetBreakOutSectionCount()!=0 ||
                view.GetSectionLineCount2(out _)!=0 || view.GetSketch() is not ISketch sketch ||
                sketch.ModelToSketchTransform is not MathTransform plane ||
                view.ModelToViewTransform is not MathTransform transform || transform.ArrayData is not double[] m ||
                m.Length<13 || !body.GetExtremePoint(m[2],m[5],m[8],out var x,out var y,out var z) ||
                !body.GetExtremePoint(-m[2],-m[5],-m[8],out var a,out var b,out var c) ||
                !Rules.BreakoutDepth(mouth.Axis,m,new[]{x,y,z},new[]{a,b,c},out var depth)) continue;
            var start=Project(mouth.Axis,null,transform);
            var end=Project(shoulder,null,transform);
            if(start==null || end==null) continue;
            var box=side.Bounds.Inset(viewBorder);
            var along=horizontal ? 0 : 1;
            var lo=horizontal?box.Left:box.Bottom;
            var hi=horizontal?box.Right:box.Top;
            var away=horizontal?box.Bottom:box.Left;
            var near=horizontal?box.Top:box.Right;
            var gap=Rules.SectionTitleGap;
            var reach=mouth.Diameter*side.Scale/2+gap;
            if(!box.Valid || !box.Contains(end[0],end[1]) || Math.Abs(start[along]-end[along])<Rules.StationTolerance ||
                center-reach<=away || center+reach>=near) continue;
            // F36 侧投影应以同一实体轴为对称线。偏置或无法核实的轮廓走局部剖分支。
            if(half && Math.Abs((away+near)/2-center)>Rules.StationTolerance*side.Scale) continue;
            // 切口从端面进入。无端面证据、会覆盖孔位/已有尺寸，或只剩很窄轮廓时保留原投影。
            var positive=end[along]>start[along];
            if(Math.Abs(start[along]-(positive?lo:hi))>gap) continue;
            var outer=positive?lo-gap:hi+gap;
            var inner=end[along]+(positive?1:-1)*gap;
            if(!half && Math.Abs(inner-outer)>(hi-lo)*.65) continue;
            double[] Pt(double u,double v)=>horizontal ? new[]{u,v,0d} : new[]{v,u,0d};
            var path=half ? new[]{Pt(lo-gap,center),Pt(hi+gap,center),Pt(hi+gap,away-gap),Pt(lo-gap,away-gap)} :
                new[]{Pt(outer,center-reach),Pt(inner,center-reach),Pt(inner+gap/2,center-gap/2),
                    Pt(inner-gap/2,center+gap/2),Pt(inner,center+reach),Pt(outer,center+reach)};
            var area=new DrawingBounds(path.Min(t=>t[0]),path.Min(t=>t[1]),path.Max(t=>t[0]),path.Max(t=>t[1]));
            if(side.Circles.Any(h=>area.Inset(-h.Diameter*side.Scale/2).Contains(h.X,h.Y)) ||
                Dimensions(view).Any(d=>DrawingDimensionLabel.Read(view,d,d.GetAnnotation() as IAnnotation) is DrawingDimensionLabel l &&
                    (l.Bounds.Intersects(area,gap) || l.CrossesText(area)))) continue;
            var points=path.Select(t=>Project(t,null,plane)).ToArray();
            if(points.Any(p=>p==null)) continue;
            var original=ActiveSketchSegments(view).Length;
            var segments=new List<ISketchSegment>();
            var retained=false;
            var name=view.GetName2();
            var sheetName=sheet.GetName();
            try
            {
                if(!drawing.ActivateView(name)) continue;
                document.ClearSelection2(true);
                var manager=document.SketchManager;
                var restore=manager.AddToDB;
                try
                {
                    manager.AddToDB=true;
                    for(int i=0;i<points.Length;i++)
                    {
                        var p=points[i]; var q=points[(i+1)%points.Length];
                        var line=manager.CreateLine(p[0],p[1],0,q[0],q[1],0);
                        if(line==null) break;
                        segments.Add(line);
                    }
                }
                finally { manager.AddToDB=restore; }
                document.ClearSelection2(true);
                if(segments.Count!=points.Length || !segments.Select((line,i)=>line.Select4(i!=0,null)).All(ok=>ok) ||
                    !drawing.CreateBreakOutSection(depth)) continue;
                document.ClearSelection2(true);
                document.ForceRebuild3(false);
                if(view.GetBreakOutSectionCount()!=1) continue;
                var actual=ReadGeometry(view,true,partCoordinates:true);
                if(!actual.Bounds.Valid || !measure(actual)) continue;
                retained=true;
                breakouts[name]=(model.GetPathName(),view.ReferencedConfiguration,mouth.Axis,half);
                if(half && !HasFullAxis(view,horizontal,center))
                    InsertFullViewCenterline(actual,horizontal,center);
                PluginDiagnosticLog.Record("工程图剖视",name+(half?" · 原位半剖":" · 原位局部剖")+" · 已核实目标特征");
                return true;
            }
            catch(COMException error) when(!Rules.IsDraftDisconnect(error.ErrorCode))
            {
                RecordNativeAnnotation("原位局部剖",view,error);
                // 目标已经标注后若仅中心线补充失败，不重复生成剖面，复开仍要核对。
                if(retained) return true;
            }
            finally
            {
                document.ClearSelection2(true);
                if(!retained && segments.Count>0)
                {
                    // 本次进入前已核实没有原位剖视。只允许撤销本次唯一新增的特征及自身轮廓。
                    if(view.GetBreakOutSectionCount()==1 && view.GetBreakOutSections() is object[] items &&
                        items.Length==1 && items[0] is IFeature feature && feature.Select2(false,0))
                        document.Extension.DeleteSelection2((int)swDeleteSelectionOptions_e.swDelete_Absorbed);
                    document.ClearSelection2(true);
                    RemoveSectionSketch(drawing,view,original,segments);
                    if(view.GetBreakOutSectionCount()!=0 || ActiveSketchSegments(view).Length!=original)
                        throw new DrawingToolException("未能核实本次局部剖视及草图已撤除，草稿未保存。");
                }
                if(sheetName.Length>0) drawing.ActivateView(sheetName);
                document.ClearSelection2(true);
            }
        }
        return false;
    }

    private void RemoveSectionSketch(IDrawingDoc drawing,IView parent,int oldCount,IEnumerable<ISketchSegment> sketches)
    {
        var active=ActiveSketchSegments(parent);
        if(active.Length<=oldCount || !drawing.ActivateView(parent.GetName2())) return;
        bool selected=false;
        foreach(var sketch in sketches)
            if(sketch!=null && active.Contains(sketch) && sketch.Select4(selected,null)) selected=true;
        if(selected) document.Extension.DeleteSelection2(0);
        document.ClearSelection2(true);
    }

    private (string Model,string Config,string Pattern,double Angle,double Scale)? hatchReference;
    private void CheckSectionHatch(IView view,string label,List<string> findings)
    {
        try
        {
            if(view.ReferencedDocument is not IPartDoc) return;
            if(view.GetFaceHatchCount()==0 || view.GetFaceHatches() is not object[] hatches || hatches.Length==0)
            {
                findings.Add(label+" · F45 未读取到原生剖面线，请按模板和材料设置核实剖切区域。");
                return;
            }
            var path=view.GetReferencedModelName();
            var config=view.ReferencedConfiguration;
            if(string.IsNullOrWhiteSpace(path)) return;
            foreach(var hatch in hatches.OfType<IFaceHatch>())
            {
                if(audit!=null && !audit.Layers.Read(hatch.Layer).Usable)
                    findings.Add(label+" · LY19 剖面线图层未核实为可见且可打印，请核对剖切范围和材料设置。");
                var pattern=hatch.Pattern;
                var angle=hatch.Angle;
                var scale=hatch.Scale2;
                if(!(scale>0) || string.IsNullOrWhiteSpace(pattern)) continue;
                if(hatchReference==null) hatchReference=(path,config,pattern,angle,scale);
                var expected=hatchReference.Value;
                if(!string.Equals(path,expected.Model,StringComparison.OrdinalIgnoreCase) || config!=expected.Config ||
                    expected.Pattern!=pattern || Rules.SameHatching(angle,scale,expected.Angle,expected.Scale)) continue;
                // F45 原生材料和不同区域可能使用不同剖面线。只提示，不覆盖模板。
                findings.Add(label+" · F45 同图案剖面线的方向或间距有差异，请按材料与模板核对。");
                break;
            }
        }
        catch(COMException ex)
        {
            RecordNativeAnnotation("剖面线",view,ex);
            findings.Add(label+" · P08 未能核实剖面线方向和间距。");
        }
    }
}
