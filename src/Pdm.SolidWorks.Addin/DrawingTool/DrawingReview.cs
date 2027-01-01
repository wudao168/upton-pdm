using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace Upton.Pdm.SolidWorks.Drawing;

internal static partial class DrawingAnnotationRules
{
    // Q28 只负责展示分组。提交与完整性判定必须使用结构化证据，不解析提示文字。
    internal static int ReviewGroup(string message)
    {
        bool Has(params string[] terms)=>terms.Any(message.Contains);
        if(Has("RV12 数值覆盖与原生尺寸不同","RV06 尺寸失联")) return 0;
        if(Has("RV15 设计差异","RV11 公差差异","RV13 技术要求差异")) return 5;
        if(Has(DrawingToolProtocol.MissingPropertyLabel,"标题栏","图签属性")) return 4;
        if(message.StartsWith("尺寸不完整 · ",StringComparison.Ordinal) ||
            message.StartsWith("确认缺失 · ",StringComparison.Ordinal)) return 1;
        if(Has("Q16 尺寸","本件未提交","明确错值","尺寸失联","引用错误","没有可核实的数字")) return 0;
        if(Has("待核实","无法核对","疑似","未核实","不符","V49","V50","穿过文字","遮挡","重叠")) return 2;
        if(Has("对齐","重心","留白","层距","净空","间距","引线交叉","分侧","折点","排版","拥挤")) return 3;
        return 2;
    }

    internal static readonly string[] ReviewGroups={"错误","确认缺失","待核实","排版建议","属性复核","设计差异"};
}

internal sealed partial class DrawingToolRunner
{
    // Q29 只按本次结果的实际路径定位。打开复用受控打开流程，不跨会话持有原生对象。
    internal Task LocateAsync(DrawingToolEvent result,string finding,Action<string> report) =>
        RunOnTaskPaneAsync(async () =>
        {
            var path=result.Output;
            if(!DrawingToolProtocol.IsDrawing(path) || !File.Exists(path))
                throw new DrawingToolException("未找到对应工程图，请先核对文件。");
            var scope=BatchScope?.Invoke();
            await authorizeOutput(path,CancellationToken.None);
            if(scope!=BatchScope?.Invoke()) throw new DrawingToolException("当前账号已切换，请重新检查图纸。");
            bool IsCurrent()=> application.IActiveDoc2 is IModelDoc2 doc && doc is IDrawingDoc &&
                !string.IsNullOrWhiteSpace(doc.GetPathName()) && DrawingEngine.SamePath(path,doc.GetPathName());
            if(!IsCurrent())
            {
                if(!result.CanOpenGenerated || isReadOnlyPreview(path))
                    throw new DrawingToolException("请先在当前实例打开对应工程图，再点击定位。");
                openDrawing(path, false, false);
                for(int i=0;i<40;i++)
                {
                    await Task.Delay(200);
                    if(scope!=BatchScope?.Invoke() || IsCurrent()) break;
                }
            }
            if(scope!=BatchScope?.Invoke() || !IsCurrent())
                throw new DrawingToolException("尚未切换到对应工程图，请打开后再次定位。");
            var answer=RunOnHost(()=>
            {
                var doc=application.IActiveDoc2;
                if(doc is not IDrawingDoc drawing || !DrawingEngine.SamePath(doc.GetPathName(),path))
                    throw new DrawingToolException("活动工程图已变化，未改变选择。");
                return new DrawingToolEvent { Message=SelectFinding(doc,drawing,finding) };
            });
            report(answer.Message);
        });

    private static string SelectFinding(IModelDoc2 doc,IDrawingDoc drawing,string finding)
    {
        var tokens=new HashSet<string>(finding.Split(new[]{" · ","「","」","（","）"," / "},StringSplitOptions.RemoveEmptyEntries)
            .Select(s=>s.Trim()),StringComparer.Ordinal);
        var feature=System.Text.RegularExpressions.Regex.Match(finding,@" · 实体 (\d+) · (.+?) 面 (\d+) · ");
        if(feature.Success && int.TryParse(feature.Groups[1].Value,out var body) &&
           int.TryParse(feature.Groups[3].Value,out var face) && body>0 && face>0)
        {
            // 只在当前图页按清单原有的模型、配置、实体、加工面及特征名共同定位。
            var active=(drawing.GetCurrentSheet() as ISheet)?.GetName();
            var tried=new HashSet<IModelDoc2>();
            foreach(var page in (drawing.GetViews() as object[]??Array.Empty<object>()).OfType<object[]>())
            {
                if((page.FirstOrDefault() as IView)?.GetName2()!=active) continue;
                var projections=page.Skip(1).OfType<IView>().ToArray();
                foreach(var target in projections)
                {
                    if(target.ReferencedDocument is not IModelDoc2 model || model is not IPartDoc part ||
                       !finding.Contains(model.GetTitle()+" ["+target.ReferencedConfiguration+"] · 实体 ") ||
                       model.ConfigurationManager.ActiveConfiguration?.Name!=target.ReferencedConfiguration ||
                       !tried.Add(model) || part.GetBodies2((int)swBodyType_e.swSolidBody,true) is not object[] bodies ||
                       bodies.OfType<IBody2>().ElementAtOrDefault(body-1)?.GetFaces() is not object[] faces ||
                       faces.OfType<IFace2>().ElementAtOrDefault(face-1) is not IFace2 found ||
                       (found.GetFeature() as IFeature)?.Name!=feature.Groups[2].Value) continue;
                    foreach(var v in projections.Where(v=>ReferenceEquals(v.ReferencedDocument,model) &&
                        v.ReferencedConfiguration==target.ReferencedConfiguration))
                        if(v.SelectEntity(found,false)) return "已定位加工面 · "+v.GetName2()+" · "+feature.Groups[2].Value;
                }
            }
            return "无法核实清单中的特征或面，请在原图页核对模型及配置。";
        }
        var pages=(drawing.GetViews() as object[] ?? Array.Empty<object>()).OfType<object[]>()
            .Where(p=>p.Length>1 && p[0] is IView)
            .Select(p=>(Name:((IView)p[0]).GetName2(),Views:p.Skip(1).OfType<IView>().ToArray())).ToArray();
        var views=pages.SelectMany(p=>p.Views.Select(v=>(Sheet:p.Name,View:v,Name:v.GetName2()))).ToArray();
        var exact=views.Where(v=>tokens.Contains(v.Name) || tokens.Contains("DC04 "+v.Name)).ToArray();
        if(exact.Length>1) exact=exact.Where(v=>tokens.Contains(v.Sheet)).ToArray();
        var matches=new List<(string Sheet,string View,IAnnotation Note)>();
        var targets=exact.Length>0 ? exact : views;
        foreach(var target in targets)
        {
            foreach(var d in DrawingDimensioner.Dimensions(target.View))
            {
                if(d.GetAnnotation() is not IAnnotation a || a.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden ||
                   a.IsDangling()) continue;
                var name=d.GetNameForSelection()??"";
                var pieces=name.Split('@');
                var match=name.Length>0 && (tokens.Contains(name) || tokens.Contains("DC03 "+name+" 公差或配合显示") ||
                    tokens.Contains(DrawingAnnotationRules.OrdinateKey(name)) || pieces.Length>=3 && tokens.Contains(pieces[1]));
                if(!match && exact.Length==1 && finding.Contains("「") && d.GetDisplayData() is IDisplayData data)
                {
                    var text=string.Join(" ",Enumerable.Range(0,data.GetTextCount()).Select(data.GetTextAtIndex)).Trim();
                    match=text.Length>0 && tokens.Contains(text);
                }
                if(match) matches.Add((target.Sheet,target.Name,a));
            }
        }
        if(matches.Count!=1 && exact.Length!=1)
            return "未找到唯一的实体或视图，请按复核明细人工核对。";
        var sheet=matches.Count==1?matches[0].Sheet:exact[0].Sheet;
        var view=matches.Count==1?matches[0].View:exact[0].Name;
        var samePage=(drawing.GetCurrentSheet() as ISheet)?.GetName()==sheet;
        if(!samePage && !drawing.ActivateSheet(sheet)) return "未能定位图页，请核对图纸是否已修改。";
        // 换页后原来的标注句柄可能已失效，仅按原生视图名定位。
        if(!samePage) return SelectCurrentView(doc,view);
        if(matches.Count==1 && matches[0].Note.Select3(false,null)) return "已定位标注 · "+view;
        return SelectCurrentView(doc,view);
    }

    private static string SelectCurrentView(IModelDoc2 doc,string view) =>
        doc.Extension.SelectByID2(view,"DRAWINGVIEW",0,0,0,false,0,null,0)
        ? "已定位视图 · "+view+"，请按明细核对特征。" : "无法唯一选中目标，请核对当前图纸版本。";
}
