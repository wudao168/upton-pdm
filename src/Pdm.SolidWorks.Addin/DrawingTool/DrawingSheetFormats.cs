using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using Format = Upton.Pdm.SolidWorks.Drawing.DrawingAnnotationRules.SheetFormat;

namespace Upton.Pdm.SolidWorks.Drawing;

// 跨关闭、复开只保留值和本次生成的图框快照，不保存图页或视图 COM 对象。
internal sealed class DrawingSheetFormats : IDisposable
{
    internal sealed class Batch : IDisposable
    {
        private DrawingSheetFormats locked;
        private string identity;
        internal DrawingSheetFormats ForDraft(IDrawingDoc drawing,ISheet sheet,string template)
        {
            var file=new FileInfo(template);
            var format=sheet.GetTemplateName();
            var current=file.FullName+"|"+file.Length+"|"+file.LastWriteTimeUtc.Ticks+"|"+format;
            string Digest(string path)
            {
                using var hash=System.Security.Cryptography.SHA256.Create();
                using var stream=File.Open(path,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete);
                return Convert.ToBase64String(hash.ComputeHash(stream));
            }
            current+="|"+sheet.GetName()+"|"+Digest(file.FullName)+"|"+
                (File.Exists(format)?Digest(format):"内嵌");
            if(locked!=null && current==identity && locked.files.Values.All(File.Exists))
            {
                PluginDiagnosticLog.Record("图框批次","当前模板及格式内容一致，复用图框备份，仍逐张复核。");
                return locked;
            }
            var next=Lock(drawing,sheet);
            locked?.Dispose();
            identity=current;
            return locked=next;
        }
        public void Dispose() => locked?.Dispose();
    }

    private readonly Dictionary<string,Format> pages=new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string,string> files=new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string,(double[] Lines,double[] Arcs,string Shape)> shapes=new(StringComparer.OrdinalIgnoreCase);
    private readonly string main;
    internal Format Main => pages[main];
    internal string MainFile => files[main];

    private DrawingSheetFormats(ISheet sheet) => main=sheet.GetName();

    private Format Read(ISheet sheet,IView view,DrawingReadback data,string key,bool capture=false)
    {
        if(sheet==null || sheet.GetProperties2() is not double[] p || p.Length<8)
            throw new DrawingToolException("图框自检无法读取图页属性，请核对模板。");
        var sketch=sheet.GetTemplateSketch() as ISketch;
        var lines=sketch?.GetLines2((short)swCrossHatchFilter_e.swCrossHatchInclude) as double[];
        var arcs=sketch?.GetArcs2() as double[];
        var segments=(lines?.Length??0)/12+(arcs?.Length??0)/16+(sketch?.GetSketchBlockInstanceCount()??0);
        var path=sheet.GetTemplateName() ?? "";
        // 只复用模板的几何排序结果。每张图及复开都重新读取实际图框，任一数组变化即全量比较。
        static bool Same(double[] first,double[] second) => first==null ? second==null :
            second!=null && first.Length==second.Length && first.SequenceEqual(second);
        string shape;
        if(!capture && shapes.TryGetValue(key,out var baseline) && Same(lines,baseline.Lines) && Same(arcs,baseline.Arcs))
            shape=baseline.Shape;
        else
        {
            shape=Format.Shape(lines,arcs);
            if(capture) shapes[key]=(lines,arcs,shape);
        }
        return new Format(path,p[5],p[6],p[4]!=0,segments,sketch?.GetSketchPictureCount()??0,
            sheet.TitleBlock!=null,data.Notes(view).Select(n=>n.PropertyLinkedText),shape);
    }

    internal static DrawingSheetFormats Reference(IDrawingDoc drawing) =>
        Capture(drawing,(ISheet)drawing.GetCurrentSheet(),false);

    internal static DrawingSheetFormats Lock(IDrawingDoc drawing,ISheet sheet) => Capture(drawing,sheet,true);

    private static DrawingSheetFormats Capture(IDrawingDoc drawing,ISheet current,bool backup)
    {
        var result=new DrawingSheetFormats(current);
        try
        {
            var data=new DrawingReadback(drawing);
            foreach(var page in data.Pages)
            {
                if(page.FirstOrDefault() is not IView view) throw new DrawingToolException("无法锁定模板图页，请核对图框。");
                var name=view.GetName2();
                var sheet=(ISheet)drawing.Sheet[name];
                result.pages.Add(name,result.Read(sheet,view,data,name,backup));
                if(!backup) continue;
                // 使用模板内嵌格式，磁盘同名 .slddrt 可能已被替换。
                var file=Path.Combine(Path.GetTempPath(),"UPLM-"+Guid.NewGuid().ToString("N")+".slddrt");
                result.files.Add(name,file);
                if(!sheet.SaveFormat(file) || !File.Exists(file) || new FileInfo(file).Length==0)
                    throw new DrawingToolException(name+" · 无法备份模板图框，请核对图纸格式及临时目录。");
            }
            if(!result.pages.ContainsKey(result.main)) throw new DrawingToolException("模板主图页无法识别，请核对图框。");
            return result;
        }
        catch { result.Dispose(); throw; }
    }

    internal void Audit(IDrawingDoc drawing,DrawingReadback data,List<string> issues,bool? projection=null)
    {
        foreach(var page in data.Pages)
        {
            if(page.FirstOrDefault() is not IView view) { issues.Add("无法核实图页图框。"); continue; }
            var name=view.GetName2();
            var expected=pages.TryGetValue(name,out var format)?format:Main;
            var reason=expected.Difference(Read(drawing.Sheet[name] as ISheet,view,data,name),projection);
            if(reason!=null) issues.Add(name+" · 图框待复核，"+reason+"。");
        }
        if(data.Pages.Length==0) issues.Add("未读取到图框，请核对图页。");
    }

    internal DrawingReadback VerifyDraft(IDrawingDoc drawing,bool? projection=null)
    {
        var data=new DrawingReadback(drawing);
        var active=((ISheet)drawing.GetCurrentSheet()).GetName();
        var changed=false;
        foreach(var page in data.Pages)
        {
            if(page.FirstOrDefault() is not IView view) throw new DrawingToolException("无法核对新建图纸的图框。");
            var name=view.GetName2();
            var key=pages.ContainsKey(name)?name:main;
            var original=pages[key];
            var sheet=(ISheet)drawing.Sheet[name];
            var difference=original.Difference(Read(sheet,view,data,name),projection);
            if(difference==null) continue;
            PluginDiagnosticLog.Record("工程图图框",name+" · "+difference+"，尝试恢复模板图框。");
            if(((drawing.GetCurrentSheet() as ISheet)?.GetName()!=name && !drawing.ActivateSheet(name)) ||
                sheet.GetProperties2() is not double[] p || p.Length<8 ||
                !drawing.SetupSheet5(name,(int)p[0],(int)swDwgTemplates_e.swDwgTemplateCustom,p[2],p[3],
                    projection ?? original.FirstAngle,files[key],original.Width,original.Height,sheet.CustomPropertyView,true))
                throw new DrawingToolException(name+" · 图框恢复失败，请核对模板，未提交草稿。");
            var restored=(ISheet)drawing.GetCurrentSheet();
            restored.SetTemplateName(original.Path);
            if(!DrawingAnnotationRules.SameSheetScale(restored.GetProperties2() as double[],p[2],p[3]))
                throw new DrawingToolException(name+" · 图框恢复后比例不一致，未提交草稿。");
            changed=true;
        }
        if(changed)
        {
            if((drawing.GetCurrentSheet() as ISheet)?.GetName()!=active && !drawing.ActivateSheet(active))
                throw new DrawingToolException("图框恢复后无法返回原图页。");
            ((IModelDoc2)drawing).ForceRebuild3(false);
        }
        if(changed || data.Pages.Length==0)
        {
            data=new DrawingReadback(drawing);
            VerifySaved(drawing,data,projection);
        }
        return data;
    }

    internal void VerifySaved(IDrawingDoc drawing,DrawingReadback data,bool? projection=null)
    {
        var issues=new List<string>();
        Audit(drawing,data,issues,projection);
        if(issues.Count>0) throw new DrawingToolException(issues[0]+"请检查模板，未提交草稿。");
    }

    public void Dispose()
    {
        foreach(var file in files.Values)
            try { File.Delete(file); }
            catch(Exception ex) when(ex is IOException or UnauthorizedAccessException)
            { PluginDiagnosticLog.Record("工程图图框","临时图框清理失败 "+file+" · "+ex); }
        files.Clear();
        shapes.Clear();
    }
}
