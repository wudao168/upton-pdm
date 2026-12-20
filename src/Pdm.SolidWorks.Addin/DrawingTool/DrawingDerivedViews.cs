using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace Upton.Pdm.SolidWorks.Drawing;

// F43、F52 同一图档共享编号。只依据原生对象，不能从视图名推断字母或母图。
internal static class DrawingDerivedViews
{
    private static string Label(IView view,swDrawingViewTypes_e type) => type switch
    {
        swDrawingViewTypes_e.swDrawingSectionView => (view.GetSection() as IDrSection)?.GetLabel(),
        swDrawingViewTypes_e.swDrawingDetailView => (view.GetDetail() as IDetailCircle)?.GetLabel(),
        swDrawingViewTypes_e.swDrawingAuxiliaryView or swDrawingViewTypes_e.swDrawingProjectedView =>
            (view.GetProjectionArrow() as IProjectionArrow)?.GetLabel(),
        _ => null
    };

    internal static bool SameSource(IView child,IView parent) =>
        parent!=null && !ReferenceEquals(parent,child) && ReferenceEquals(child.GetBaseView(),parent) &&
        parent.ReferencedDocument is IModelDoc2 model && ReferenceEquals(child.ReferencedDocument,model) &&
        !string.IsNullOrWhiteSpace(parent.ReferencedConfiguration) &&
        string.Equals(child.ReferencedConfiguration,parent.ReferencedConfiguration,StringComparison.OrdinalIgnoreCase);

    internal static string NextLabel(IDrawingDoc drawing,IView[] current)
    {
        try
        {
            var views=current;
            var count=drawing.GetSheetCount();
            if(count<1) return null;
            if(count>1)
            {
                var data=new DrawingReadback(drawing);
                if(data.Pages.Length!=count || data.Pages.Any(p=>p.Length==0)) return null;
                views=data.Views;
            }
            var taken=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach(var view in views)
            {
                var name=Label(view,(swDrawingViewTypes_e)view.Type);
                if(!string.IsNullOrWhiteSpace(name)) taken.Add(name.Trim());
            }
            // 避免在 Z 后生成标点，也不占用人工已指定的索引。
            for(int i=0;i<=taken.Count;i++)
            {
                var value=i+1;
                var key="";
                while(value>0)
                {
                    value--;
                    key=(char)('A'+value%26)+key;
                    value/=26;
                }
                if(!taken.Contains(key)) return key;
            }
        }
        catch(COMException e) { PluginDiagnosticLog.Record("派生视图编号",e.ToString()); }
        return null;
    }

    internal static void Review(DrawingReadback data,List<string> findings,bool generating)
    {
        var labels=new Dictionary<string,IView>(StringComparer.OrdinalIgnoreCase);
        var all=new HashSet<IView>(data.Views);
        var parents=new Dictionary<IView,IView>();
        void Exclude(IView v,string reason)
        {
            if(!data.UnverifiedDerived.Add(v)) return;
            var message=v.GetName2()+" · F52 "+reason+"，本视图不作为尺寸覆盖依据。";
            findings.Add(message);
            data.Coverage.Set(message,null);
        }
        foreach(var v in data.Views)
        {
            var derived=false;
            try
            {
                var type=(swDrawingViewTypes_e)v.Type;
                var section=type==swDrawingViewTypes_e.swDrawingSectionView;
                var detail=type==swDrawingViewTypes_e.swDrawingDetailView;
                var auxiliary=type==swDrawingViewTypes_e.swDrawingAuxiliaryView;
                derived=section || detail || auxiliary;
                if(!derived && type!=swDrawingViewTypes_e.swDrawingProjectedView) continue;
                var letter=Label(v,type)?.Trim();
                if(!string.IsNullOrWhiteSpace(letter))
                {
                    if(labels.TryGetValue(letter,out var other))
                        findings.Add("F43 视图「"+other.GetName2()+"」和「"+v.GetName2()+"」共用索引 "+letter+"，请核对编号。");
                    else labels.Add(letter,v);
                }
                else if(section || detail || auxiliary) findings.Add(v.GetName2()+" · F43 未核实原生视图编号。");
                if(!section && !detail && !auxiliary) continue;
                var parent=v.GetBaseView() as IView;
                if(parent==null || !all.Contains(parent) || !SameSource(v,parent))
                {
                    Exclude(v,"未核实母视图、模型或配置");
                    if(generating && (parent==null || !all.Contains(parent) ||
                        parent.ReferencedDocument!=null && v.ReferencedDocument!=null &&
                        !ReferenceEquals(parent.ReferencedDocument,v.ReferencedDocument)))
                        throw new DrawingToolException(v.GetName2()+" · F52 派生视图母图缺失或引用错误，未提交草稿。");
                    continue;
                }
                parents[v]=parent;
                if(data.Pages.Length>1 && data.PageNumbers.TryGetValue(parent,out int from) &&
                    data.PageNumbers.TryGetValue(v,out int to) && from!=to)
                {
                    // PG10～12 只有双向页码均能在相关视图的可见注解中读到，才确认互引。
                    bool PointsTo(IView owner,int number)=>!string.IsNullOrWhiteSpace(letter) &&
                        data.Notes(owner).Any(n=>n.GetAnnotation() is IAnnotation note &&
                            note.Visible!=(int)swAnnotationVisibilityState_e.swAnnotationHidden && !data.Dangling(note) &&
                            DrawingAnnotationRules.PageReference(n.GetText(),letter,number));
                    var key=(detail?"PG11 局部放大图":section?"PG10 剖视图":"PG12 辅助视图")+
                        "「"+parent.GetName2()+"」第 "+from+" 页 → 「"+v.GetName2()+"」第 "+to+" 页";
                    bool linked=PointsTo(parent,to) && PointsTo(v,from);
                    data.Coverage.Set(key,linked?true:(bool?)null);
                    if(!linked) findings.Add(key+" · PG12 请优先同页表达，跨页时核对两端的视图索引和页码。");
                }
                if(!(v.ScaleDecimal>0 && parent.ScaleDecimal>0))
                    Exclude(v,"视图比例无效");
                if(section && (v.GetSection() is not IDrSection cut || !ReferenceEquals(cut.GetView(),parent) ||
                    !ReferenceEquals(cut.GetSectionView(),v) || cut.GetLineInfo() is not double[] {Length:>=6}))
                    Exclude(v,"剖切线与母图或剖视图未建立有效对应");
                if(detail)
                {
                    if(v.GetDetail() is not IDetailCircle circle || !ReferenceEquals(circle.GetDetailView(),v) ||
                        (parent.GetDetailCircles() as object[] ?? Array.Empty<object>()).OfType<IDetailCircle>()
                            .All(c=>!ReferenceEquals(c.GetDetailView(),v)))
                        Exclude(v,"未核实放大范围与母图的原生关联");
                    if(v.ScaleDecimal<=parent.ScaleDecimal)
                        findings.Add(v.GetName2()+" · F49 局部放大图比例未大于母图，请核对特征可读性。");
                }
                if(auxiliary)
                {
                    if(v.GetProjectionArrow() is not IProjectionArrow arrow)
                        findings.Add(v.GetName2()+" · F51 未读取到辅助视图方向箭头，请核实法向。");
                    else if(!ReferenceEquals(arrow.GetProjectedView(),v) || !ReferenceEquals(arrow.GetView(),parent))
                        Exclude(v,"辅助视图箭头与母图不对应");
                    else if(!arrow.Visible) findings.Add(v.GetName2()+" · F51 辅助视图方向箭头不可见。");
                }
            }
            catch(COMException e)
            {
                PluginDiagnosticLog.Record("派生视图核对",e.ToString());
                if(derived) Exclude(v,"原生视图关系读取不完整");
                else findings.Add("F43 未能完整读取投影视图索引，请核对编号。");
            }
        }
        foreach(var v in parents.Keys)
        {
            var seen=new HashSet<IView>();
            var current=v;
            while(parents.TryGetValue(current,out var parent))
            {
                if(!seen.Add(current) || data.UnverifiedDerived.Contains(parent))
                {
                    Exclude(v,"上级视图关系未核实");
                    break;
                }
                current=parent;
            }
        }
    }
}
