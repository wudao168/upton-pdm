using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using Rules=Upton.Pdm.SolidWorks.Drawing.DrawingAnnotationRules;

namespace Upton.Pdm.SolidWorks.Drawing;

// 按同一配置和同一次读取共享属性名称及求值。重建、保存、复开使用各自的新快照。
internal sealed class DrawingParameterProperties
{
    private readonly Dictionary<string,string[]> names=new();
    private readonly Dictionary<(string Scope,string Key),string> values=new();
    internal string[] Names(ICustomPropertyManager props,string scope)
    {
        if(!names.TryGetValue(scope,out var keys))
            names[scope]=keys=props?.GetNames() as string[]??Array.Empty<string>();
        return keys;
    }
    internal string Value(ICustomPropertyManager props,string scope,string key)
    {
        if(values.TryGetValue((scope,key),out var text)) return text;
        props.Get4(key,true,out var raw,out var evaluated);
        return values[(scope,key)]=(string.IsNullOrWhiteSpace(evaluated)?raw:evaluated)?.Trim()??"";
    }
}

// 参数表沿用正式模板和模型属性关联。各专业独立定义字段、适用条件和单位。
internal abstract class DrawingParameterPlan
{
    internal string Kind,Config,Source;
    internal bool Certain;
    internal readonly Dictionary<string,(string Key,string Value)> Data=new();
    internal readonly List<string> Reviews=new();
    internal abstract string TableRule {get;}
    internal abstract string Identify(string text);
    internal abstract bool Accept(string name,string value);
    internal abstract bool Alike(string name,string left,string right);
    internal abstract bool Matches(IEnumerable<string> columns);
    internal IEnumerable<(int Row,string Key,string Display)> Cells(ITableAnnotation table)=>Fields(table,Identify);

    internal static IEnumerable<(int Row,string Key,string Display)> Fields(ITableAnnotation t,Func<string,string> field)
    {
        if(t.Type!=(int)swTableAnnotationType_e.swTableAnnotation_General || t.ColumnCount!=2 ||
            t.TotalColumnCount!=t.ColumnCount || t.GetAnnotation() is not IAnnotation a ||
            a.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden) yield break;
        for(int r=0;r<t.RowCount;r++)
            if(!t.RowHidden[r] && field(t.DisplayedText2[r,0,false]) is string key)
                yield return (r,key,(t.DisplayedText2[r,1,false]??"").Trim());
    }
}

internal sealed partial class DrawingEngine
{
    // TR07、SP23 只填正式模板中明确命名的空值格，不创建行列、不覆盖公式或用静态文字代替关联。
    private void AddParameterTable(DrawingParameterPlan plan,IModelDoc2 document,IDrawingDoc drawing,
        IReadOnlyList<DrawingDimensionLabel> labels,string template,DrawingBounds frame,DrawingBounds title,
        DrawingBounds[] reserved,List<string> findings)
    {
        if(plan?.Certain!=true) return;
        findings.AddRange(plan.Reviews);
        var views=CurrentViews(drawing).ToArray();
        var existing=views.Prepend(drawing.GetFirstView() as IView).Where(v=>v!=null)
            .SelectMany(v=>(v.GetTableAnnotations() as object[]??Array.Empty<object>()).OfType<ITableAnnotation>()).Distinct().ToArray();
        if(existing.Any(t=>plan.Matches(plan.Cells(t).Select(x=>x.Key)))) return;
        var file=FormalTableTemplate(template,parameter:plan.Kind);
        if(file==null && plan is DrawingSpring && plan.Kind!="弹簧") file=FormalTableTemplate(template,parameter:"弹簧");
        if(file==null || !frame.Valid || existing.Length>0 || !plan.Data.Any() ||
            views.Any(v=>!SamePath(Reference(v),plan.Source) || v.ReferencedConfiguration!=plan.Config))
        {
            findings.Add(plan.TableRule+" "+plan.Kind+"未确认唯一正式参数表、可用空间或配置，请核对图纸表格模板及参数。");
            return;
        }
        var gap=Rules.FirstDimensionOffset/2;
        var obstacles=views.Select(DrawingBounds.Read).Concat(reserved).Concat(labels.Select(l=>l.Envelope))
            .Concat(new[]{title}).Where(b=>b.Valid).Select(b=>b.Inset(-gap)).ToArray();
        var x0=frame.Right-gap;
        var y0=(title.Valid?title.Top:frame.Bottom)+gap;
        stop.ThrowIfCancellationRequested();
        RequireHost?.Invoke(document);
        const int anchor=(int)swBOMConfigurationAnchorType_e.swBOMConfigurationAnchor_BottomRight;
        if(DrawingSheetLayout.PlaceNativeAnnotation(document,()=>document.Extension.InsertGeneralTableAnnotation(
            false,x0,y0,anchor,file,1,2),"工程图参数表") is not ITableAnnotation table ||
            table.GetAnnotation() is not IAnnotation a)
            throw new DrawingToolException("未能核实新建专用参数表的原生关联，当前草稿未提交。");
        var cells=plan.Cells(table).ToArray();
        if(plan.Matches(cells.Select(r=>r.Key)) && !cells.GroupBy(r=>r.Key).Any(g=>g.Count()>1))
        {
            int used=0;
            foreach(var c in cells)
            {
                if(!plan.Data.TryGetValue(c.Key,out var field) || !plan.Accept(c.Key,field.Value)) continue;
                var link="$PRPSHEET:\""+field.Key+"\"";
                if(string.IsNullOrWhiteSpace(table.Text2[c.Row,1,false])) table.Text2[c.Row,1,false]=link;
                if(table.Text2[c.Row,1,false]==link) used++;
            }
            DrawingSheetLayout.RefreshPlacement(document);
            var width=Enumerable.Range(0,table.ColumnCount).Sum(c=>table.GetColumnWidth(c));
            var height=Enumerable.Range(0,table.RowCount).Sum(r=>table.GetRowHeight(r));
            bool Fits(DrawingBounds box)=>frame.Contains(box,0) && !obstacles.Any(o=>o.Intersects(box,0));
            if(used>0 && width>0 && height>0 && !table.Anchored && table.AnchorType==anchor &&
                plan.Cells(table).All(c=>!plan.Data.TryGetValue(c.Key,out var field) ||
                    !plan.Accept(c.Key,field.Value) || plan.Alike(c.Key,c.Display,field.Value)))
            {
                var ys=obstacles.Select(b=>b.Top).Concat(new[]{y0,frame.Bottom+gap,frame.Top-height-gap}).Distinct().ToArray();
                foreach(var x in obstacles.Select(b=>b.Left).Prepend(x0).Distinct())
                foreach(var y in ys)
                {
                    stop.ThrowIfCancellationRequested();
                    if(Fits(new DrawingBounds(x-width,y,x,y+height)) && a.SetPosition2(x,y,0) &&
                        a.GetPosition() is double[] p && p.Length>=2 && Fits(new DrawingBounds(p[0]-width,p[1],p[0],p[1]+height))) return;
                }
            }
        }
        document.ClearSelection2(true);
        if(!a.Select3(false,null) || !document.Extension.DeleteSelection2(0))
            throw new DrawingToolException("无法安全撤回未通过关联或净空核对的专用参数表，当前草稿未提交。");
        findings.Add(plan.TableRule+" 专用参数表字段、关联显示或净空未通过核对，已撤回本次新增表格，请人工复核。");
    }
}
