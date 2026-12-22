using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using Category=SolidWorks.Interop.swconst.swUserPreferenceOption_e;

namespace Upton.Pdm.SolidWorks.Drawing;

internal sealed partial class DrawingEngine
{
    private string[] ReadTapFormats(List<string> findings)
    {
        string path=null;
        try
        {
            path=Path.Combine(app.GetUserPreferenceStringValue((int)swUserPreferenceStringValue_e.swFileLocationsHoleCalloutFormatFile),
                "calloutformat.txt");
            var lines=new List<string>();
            using var reader=new StreamReader(path,System.Text.Encoding.Default,true);
            while(reader.ReadLine() is string line)
                if(line.StartsWith("TAP-DRILLTHRU(ct)=",StringComparison.OrdinalIgnoreCase) ||
                    line.StartsWith("TAP-THRU(tt)=",StringComparison.OrdinalIgnoreCase)) lines.Add(line);
            return lines.ToArray();
        }
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or ArgumentException or COMException or NotSupportedException)
        {
            PluginDiagnosticLog.Record("螺纹标注文件",path+" · "+ex);
            findings.Add("SW29 未读到当前孔标注文件，请核对有效螺纹深度。");
            return Array.Empty<string>();
        }
    }

    // 每张图读当前会话和图页。复开不持有上一次文档的 COM 对象。
    private string TemplateFiles(string template,ISheet sheet,List<string> findings)
    {
        string Stamp(string kind,string file)
        {
            var info=new FileInfo(file);
            if(!info.Exists || info.Length==0) throw new FileNotFoundException(kind,file);
            return kind+" "+info.FullName+" "+info.Length+" "+info.LastWriteTimeUtc.Ticks;
        }
        try
        {
            var folder=app.GetUserPreferenceStringValue((int)swUserPreferenceStringValue_e.swFileLocationsHoleCalloutFormatFile);
            if(string.IsNullOrWhiteSpace(folder) || !Path.IsPathRooted(folder)) throw new IOException("孔标注目录未设置");
            if(!DrawingAnnotationRules.CompanyDrawingTemplate(template))
            {
                const string message="SW29 未找到本次模板的企业配套表目录，请核对模板及 SW 文件位置。";
                if(!findings.Contains(message)) findings.Add(message);
            }
            var source=Stamp("工程图",template)+" · "+Stamp("图框",sheet?.GetTemplateName())+" · "+
                Stamp("孔标注",Path.Combine(folder,"calloutformat.txt"));
            PluginDiagnosticLog.Record("工程图模板来源",source);
            return source;
        }
        catch(Exception e) when(e is COMException or IOException or ArgumentException or UnauthorizedAccessException or NotSupportedException)
        {
            PluginDiagnosticLog.Record("工程图模板来源",template+" · "+e);
            const string reason="SW29 未能核实工程图模板、图纸格式或孔标注文件，请核对文件位置和读取权限。";
            if(!findings.Contains(reason)) findings.Add(reason);
            return null;
        }
    }
}

internal sealed partial class DrawingDimensioner
{
    private readonly Dictionary<Category,(string Face,double Height,double Width,string Layer)> documentStyles=new();

    // SW36 生成复开和独立检查共用。按文档枚举判断，避免把 C0.5、2-C2 等误报为非 C 格式。
    private bool chamferConventionReported;
    private void CheckChamferConvention(IDisplayDimension dimension,List<string> findings)
    {
        if(audit==null || !ReadChamfer(dimension,out _,out var angle,audit) || !Is45Degrees(angle)) return;
        var actual=dimension.ChamferTextStyle;
        if(DrawingAnnotationRules.ChamferConventionFinding(angle,actual==EqualChamferStyle) is string message)
            findings.Add((audit.SelectionName(dimension)??"原生倒角")+" · "+message);
        if(!chamferConventionReported && ReadChamferStyle()!=EqualChamferStyle)
        {
            findings.Add("SW36 当前文档的倒角默认样式尚未设为 C 格式，请核对所用 SOLIDWORKS 工程图模板。");
            chamferConventionReported=true;
        }
    }

    private void CheckTemplateDimension(IDisplayDimension d,IAnnotation annotation,swDimensionType_e kind,
        bool hole,string label,List<string> findings)
    {
        try
        {
            if(kind==swDimensionType_e.swChamferDimension) CheckChamferConvention(d,findings);
            if(hole && DrawingAnnotationRules.InvalidSlotPitch(CheckedText(d)))
                findings.Add(label+" · H33 原生孔标注的长度为零或负值，已保留原标注，请核对槽宽、端圆心距及通盲。");
            var category=DimensionCategory(kind,hole);
            if(!documentStyles.TryGetValue(category,out var expected))
            {
                var ext=document.Extension;
                var font=ext.GetUserPreferenceTextFormat((int)swUserPreferenceTextFormat_e.swDetailingDimensionTextFormat,(int)category) as ITextFormat;
                expected=(font?.TypeFaceName,font?.CharHeight??0,font?.WidthFactor??0,
                    ext.GetUserPreferenceString((int)swUserPreferenceStringValue_e.swDetailingLayer,(int)category));
                documentStyles[category]=expected;
            }
            var issues=new List<string>();
            if(!annotation.GetUseDocTextFormat(0)) issues.Add("局部文字格式");
            if(annotation.GetTextFormat(0) is not ITextFormat actual || expected.Height<=0 || expected.Width<=0)
                issues.Add("未读到完整字体");
            else if(!DrawingAnnotationRules.MatchesDocumentFont(expected.Face,expected.Height,expected.Width,
                actual.TypeFaceName,actual.CharHeight,actual.WidthFactor))
                issues.Add("字体、字高或宽度系数不同");
            if(!string.IsNullOrWhiteSpace(expected.Layer) && !string.Equals(expected.Layer,annotation.Layer,StringComparison.OrdinalIgnoreCase))
                issues.Add("图层不同");
            if(annotation.LayerOverride!=0) issues.Add("图层属性有局部设置");
            if(!(audit?.DocumentUnits(d)??d.GetUseDocUnits())) issues.Add("局部单位");
            if(!d.GetUseDocDual()) issues.Add("局部双单位设置");
            if(!hole && kind==swDimensionType_e.swDiameterDimension && !d.DisplayAsLinear && !d.GetUseDocSecondArrow())
                issues.Add("第二箭头有局部设置");
            if(issues.Count>0)
                findings.Add(label+" · SW30 "+d.GetNameForSelection()+" "+string.Join("、",issues)+"，请核对同类文档属性与原设计。");
        }
        catch(COMException e)
        {
            PluginDiagnosticLog.Record("标注模板复核",e.ToString());
            findings.Add(label+" · SW30 未能核实标注的同类文档属性，请复核。");
        }
    }

    private static void CheckTemplateMarks(IView view,INote[] notes,string label,List<string> findings)
    {
        try
        {
            foreach(var mark in CenterMarks(view))
                if(!mark.UseDocDisplaySettings)
                {
                    findings.Add(label+" · SW31 中心标记有局部显示设置，请核对文档属性。");
                    break;
                }
            foreach(var note in notes)
                if(note.GetAnnotation() is IAnnotation a && a.Visible!=(int)swAnnotationVisibilityState_e.swAnnotationHidden &&
                    !a.GetUseDocTextFormat(0))
                    findings.Add(label+" · SW30 注释「"+DrawingAnnotationRules.FindingLabel(note.GetText())+"」使用局部文字格式，请核对原设计。");
        }
        catch(COMException e)
        {
            PluginDiagnosticLog.Record("中心标记与注释核对",e.ToString());
            findings.Add(label+" · SW31 中心标记或注释的文档设置未能核实。");
        }
    }

    // 未选择完整自检时，复用已打开的临时稿做样式检查，不再打开一次文件。
    internal void CheckTemplateOnly(DrawingReadback saved,List<string> findings)
    {
        ReportPitch(findings);
        foreach(var view in saved.Views)
        {
            var label=view.GetName2();
            CheckTemplateMarks(view,saved.Notes(view),label,findings);
            foreach(var d in saved.Dimensions(view))
            {
                var a=saved.Annotation(d);
                if(a==null || a.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden || saved.Dangling(a)) continue;
                stop.ThrowIfCancellationRequested();
                if(saved.OnPaper(a)) DrawingDimensionLabel.ReadVisible(view,d,a,saved);
                var kind=saved.Kind(d);
                var hole=saved.Callout(d);
                CheckToleranceSize(d,kind,hole,label,findings);
                CheckFitIntent(view,d,hole,a,findings);
                CheckTemplateDimension(d,a,kind,hole,label,findings);
            }
        }
    }
}
