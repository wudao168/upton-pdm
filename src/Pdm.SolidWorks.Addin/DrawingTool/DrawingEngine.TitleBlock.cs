using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace Upton.Pdm.SolidWorks.Drawing;

internal sealed partial class DrawingEngine
{
    private static string[] OrderedSheets(IDrawingDoc drawing) =>
        (drawing.GetSheetNames() as Array)?.OfType<string>().ToArray() ?? Array.Empty<string>();

    // T12 仅编辑新建图页，不改变模板及全局投影偏好。
    private static void ApplySheetProjection(IDrawingDoc drawing,bool first)
    {
        var names=OrderedSheets(drawing);
        if (names.Length==0)
            throw new DrawingToolException("无法确认图页投影方向，请检查正式模板。");
        foreach (var name in names)
        {
            if (drawing.Sheet[name] is not ISheet sheet || sheet.GetProperties2() is not double[] p || p.Length<8)
                throw new DrawingToolException(name+" · 无法读取投影法。");
            if ((p[4]!=0)==first) continue;
            sheet.SetProperties2((int)p[0],(int)p[1],p[2],p[3],first,p[5],p[6],p[7]!=0);
            if (sheet.GetProperties2() is not double[] q || q.Length<8 || (q[4]!=0)!=first ||
                !DrawingAnnotationRules.SameSheetScale(q,p[2],p[3]))
                throw new DrawingToolException(name+" · 无法保持指定投影法及图页比例，请检查工程图模板。");
        }
    }

    // T13、T23 复开仅比较值快照。每个阶段独立读取当前视图、配置和属性。
    private sealed class TitleProof
    {
        internal string[] Names;
        internal readonly Dictionary<string,(double Numerator,double Denominator)> Scales=new(StringComparer.OrdinalIgnoreCase);
        internal readonly Dictionary<string,string> Sources=new(StringComparer.OrdinalIgnoreCase);
    }

    private static TitleProof AuditTitles(IDrawingDoc drawing,DrawingReadback data,DrawingToolOptions options,
        List<string> issues,TitleProof before=null)
    {
        var proof=new TitleProof { Names=OrderedSheets(drawing) };
        data.SheetOrder=proof.Names;
        var total=proof.Names.Length;
        if (total!=data.Pages.Length || total==0 || before!=null && !before.Names.SequenceEqual(proof.Names))
            issues.Add("T23 图页数量或顺序待复核，请检查页码和总页数。");
        var sources=new Dictionary<(IModelDoc2,string),TitleSource>();
        var homeRequirements=new HashSet<TitleSource>();
        var mapping=options.TitleMapping;
        if (mapping==null) issues.Add(DrawingToolProtocol.MissingPropertyLabel+" · 未取得企业字段映射，仅核对现有链接，未推断图号或名称。");
        foreach (var entries in data.Pages.OrderBy(p=>p.FirstOrDefault() is IView h && total>1 && h.GetName2()==proof.Names[0]?0:1))
        {
            if (entries.FirstOrDefault() is not IView header) continue;
            var page=header.GetName2();
            void Warn(string message) => issues.Add(page+" · "+DrawingToolProtocol.MissingPropertyLabel+" · "+message);
            try
            {
                var number=Array.IndexOf(proof.Names,page)+1;
                if (number==0 || drawing.Sheet[page] is not ISheet sheet ||
                    sheet.GetProperties2() is not double[] p || p.Length<8 || !(p[2]>0 && p[3]>0))
                {
                    Warn("未能核对图页及比例。");
                    continue;
                }
                proof.Scales[page]=(p[2],p[3]);
                if (before!=null && (!before.Scales.TryGetValue(page,out var ratio) ||
                    !DrawingAnnotationRules.SameSheetScale(p,ratio.Numerator,ratio.Denominator)))
                    Warn("复开后图页比例改变，请核对本页视图和比例栏。");

                var views=entries.Skip(1).OfType<IView>().ToArray();
                if(total>1)
                {
                    double width=0,height=0;
                    sheet.GetSize(ref width,ref height);
                    foreach(var entry in views)
                    {
                        data.PageNumbers[entry]=number;
                        if(width>0 && height>0) data.Borders[entry]=DrawingSheetLayout.ViewBorder(width,height);
                    }
                }
                var chosen=sheet.CustomPropertyView;
                var view=views.FirstOrDefault(v=>string.Equals(v.GetName2(),chosen,StringComparison.OrdinalIgnoreCase));
                if (view==null && (string.IsNullOrWhiteSpace(chosen) || string.Equals(chosen,"Default",StringComparison.OrdinalIgnoreCase) || chosen=="默认"))
                    view=views.FirstOrDefault(v=>v.ReferencedDocument is IModelDoc2);
                TitleSource source=null;
                if (view?.ReferencedDocument is IModelDoc2 model)
                {
                    var config=view.ReferencedConfiguration ?? "";
                    proof.Sources[page]=view.GetName2()+"|"+model.GetPathName()+"|"+config;
                    if (!sources.TryGetValue((model,config),out source))
                        sources[(model,config)]=source=new TitleSource(model,config);
                }
                if (before!=null && before.Sources.TryGetValue(page,out var old) &&
                    (!proof.Sources.TryGetValue(page,out var current) || !string.Equals(current,old,StringComparison.OrdinalIgnoreCase)))
                    Warn("复开后图签来源视图、模型或配置改变。");

                var notes=data.Notes(header).Select(n=>(Link:(n.PropertyLinkedText??"").Trim(),Text:(data.RequirementText(n)??"").Trim())).ToArray();
                var text=string.Join("\n",notes.Select(n=>n.Text));
                var units=Regex.Matches(text,@"(?:质量|重量)\s*[（(]\s*(千克|公斤|克|kg|g)\s*[)）]",RegexOptions.IgnoreCase)
                    .Cast<Match>().Select(x=>x.Groups[1].Value).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                var massUnit=units.Length==1 ? units[0] : "";
                var first=text.Contains("第一角") || text.IndexOf("FIRST ANGLE",StringComparison.OrdinalIgnoreCase)>=0;
                var third=text.Contains("第三角") || text.IndexOf("THIRD ANGLE",StringComparison.OrdinalIgnoreCase)>=0;
                if (first && p[4]==0 || third && p[4]!=0 || options.ExplicitProjection.HasValue && options.ExplicitProjection.Value!=(p[4]!=0))
                    issues.Add(page+" · T12 投影法与指定方向或图框说明不一致，请核对投影符号。");
                else if (!first && !third && options.ExplicitProjection.HasValue)
                    issues.Add(page+" · T12 图框投影符号无法由文字确认，请人工核对指定投影法。");

                bool hasNumber=false,hasTotal=false,hasScale=false;
                var linkedKeys=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var (link,display) in notes)
                {
                    var matches=LinkedProperty.Matches(link);
                    if (matches.Count==0) continue;
                    var blank=display.Length==0 || display==LinkedProperty.Replace(link,"").Trim() ||
                        display.IndexOf("ERROR!",StringComparison.OrdinalIgnoreCase)>=0 || LinkedProperty.IsMatch(display);
                    // 按原注释的固定文字拆分组合页码，不用整段文字冒充单个字段值。
                    var values=TitleValues(link,display,matches);
                    for (int i=0;i<matches.Count;i++)
                    {
                        var match=matches[i];
                        var key=match.Groups[1].Value.Trim();
                        var value=values?[i];
                        var sheetLink=match.Value.StartsWith("$PRPSHEET:",StringComparison.OrdinalIgnoreCase);
                        if (blank || value=="") Warn("「"+key+"」未显示有效值，请核对属性和原生链接。");
                        if (IsTitleKey(key,"SW-Current Sheet","SW-当前图纸","SW-当前页"))
                        {
                            hasNumber=true;
                            if (value!=number.ToString()) Warn("当前页码应为 "+number+"，请核对显示。");
                        }
                        else if (IsTitleKey(key,"SW-Total Sheets","SW-图纸总数","SW-总页数"))
                        {
                            hasTotal=true;
                            if (value!=total.ToString()) Warn("总页数应为 "+total+"，请核对显示。");
                        }
                        else if (IsTitleKey(key,"SW-Sheet Scale","SW-图纸比例"))
                        {
                            hasScale=true;
                            var parts=value?.Split(':','：','/','∶');
                            if (parts?.Length!=2 || !TitleNumber(parts[0],out var n) || !TitleNumber(parts[1],out var d) ||
                                !(n>0 && d>0) || Math.Abs(n/d-p[2]/p[3])>1e-9)
                                Warn("比例栏与本页实际比例 "+p[2]+"∶"+p[3]+" 未能核对一致。");
                        }
                        else if (sheetLink)
                        {
                            linkedKeys.Add(key);
                            if (source==null) Warn("未能确定「"+key+"」的图页属性来源视图，请核对图页属性。");
                            else if (value==null) Warn("组合字段「"+key+"」未能单独核对，请检查显示。");
                            else if (!blank && value!="") source.Check(key,value,options,Warn,massUnit);
                        }
                        else if (match.Value.StartsWith("$PRPVIEW:",StringComparison.OrdinalIgnoreCase) && views.Length>1)
                            Warn("「"+key+"」随附着视图取值，请核对所属视图和配置。");
                    }
                }
                if (total>1 && (!hasNumber || !hasTotal)) Warn("多页图未识别完整的页码和总页数链接。");
                if (!hasScale) Warn("未识别图页比例链接，请核对实际比例与图签。");
                if(total>1)
                {
                    if(number==1 && !views.Any(v=>v.GetBaseView()==null && !DrawingSheetLayout.Isometric(v) &&
                        !v.IsFlatPatternView() && v.ReferencedDocument is IModelDoc2))
                        issues.Add(page+" · PG04 首页未确认主体正投影，请核对总尺寸和主要加工特征。");
                    if(number>1 && views.Length>0 && views.All(v=>v.GetBaseView()==null && !v.IsFlatPatternView() &&
                        !data.LegacyCoordinatePage(v) && v.GetDatumOriginCount()==0))
                        issues.Add(page+" · PG05 请核对续页用途，优先安排补充剖视、放大图和复杂局部。");
                }
                if (source==null) continue;
                if (mapping!=null)
                {
                    foreach (var field in new[]{("drawingNumber","物料编码","图号"),("name","物料名称","名称")})
                    {
                        var name=mapping(field.Item1,field.Item2);
                        if (string.IsNullOrWhiteSpace(name) || !linkedKeys.Contains(name))
                            Warn(field.Item3+"未能与企业映射字段「"+name+"」核对，请检查原生链接。");
                    }
                }
                // 未建立原生链接的明确要求也要提示，不能由材料或通用说明推导。
                source.ProcessRequirements(data,mapping?.Invoke("heatTreatment","热处理")??"热处理",
                    mapping?.Invoke("surfaceTreatment","表面处理")??"表面处理",text,linkedKeys,Warn);
                var special=source.Read("特殊技术要求");
                // PF12 普通注释不能自行赋予按模型加工的设计依据，明确要求沿用原生链接。
                if(DrawingAnnotationRules.ModelMachiningNote(text) &&
                    (!DrawingAnnotationRules.ModelMachiningNote(special) || !linkedKeys.Contains("特殊技术要求")))
                    Warn("PF12 请核对按三维模型加工的设计依据、来源配置和技术要求链接，保留必要控制尺寸。");
                if(DrawingAnnotationRules.ProfileTableNote(special))
                {
                    var tables=entries.OfType<IView>().SelectMany(v=>
                        (v.GetTableAnnotations() as object[]??Array.Empty<object>()).OfType<ITableAnnotation>());
                    if(!tables.Any(t=>t is not IBomTableAnnotation && t is not IHoleTableAnnotation))
                        Warn("PF09 已要求按坐标加工，请核对轮廓关联坐标表，保留原定位尺寸。");
                    else Warn("PF09 请核对轮廓表的基准、方向、点序、坐标与实体关联，普通文本表不抵扣尺寸。");
                }
                if(!string.IsNullOrWhiteSpace(special) && text.Contains(special))
                {
                    if(number==1) homeRequirements.Add(source);
                    else if(homeRequirements.Contains(source))
                        Warn("PG14 请核对续页重复的技术要求，通用要求集中首页，局部要求随特征。");
                }
                if (!string.IsNullOrWhiteSpace(special) && (number==1 || !homeRequirements.Contains(source) || text.Contains(special)))
                {
                    if (!text.Contains(special)) Warn("模型指定的特殊技术要求未完整显示，请核对模板链接及通用要求。");
                    else if (notes.Any(x=>!LinkedProperty.IsMatch(x.Link) &&
                        Regex.IsMatch(x.Text,"技术要求|未注|粗糙度|去毛刺")))
                        Warn("图纸同时包含特殊与通用技术要求，请人工确认是否冲突。");
                }
            }
            catch (COMException error) when (error.ErrorCode==unchecked((int)0x80004005) ||
                error.ErrorCode==unchecked((int)0x80020009))
            {
                PluginDiagnosticLog.Record("图签核对",page+" · "+error);
                Warn("未能读取完整图签属性，请核对本页的属性链接与配置。");
            }
        }
        return proof;
    }

    private static bool IsTitleKey(string key,params string[] names) =>
        names.Any(name=>key.Equals(name,StringComparison.OrdinalIgnoreCase) ||
            key.StartsWith(name+"(",StringComparison.OrdinalIgnoreCase));

    private static bool TitleNumber(string text,out double number) =>
        double.TryParse(text.Trim().Replace(',','.'),NumberStyles.Float,CultureInfo.InvariantCulture,out number);

    private static string[] TitleValues(string link,string text,MatchCollection matches)
    {
        if (matches.Count==1 && link==matches[0].Value) return new[]{text};
        var pattern="^";
        var start=0;
        foreach (Match m in matches)
        {
            if (start>0 && m.Index==start) return null;
            pattern+=Regex.Escape(link.Substring(start,m.Index-start))+"(.*?)";
            start=m.Index+m.Length;
        }
        pattern+=Regex.Escape(link.Substring(start))+"$";
        try
        {
            var match=Regex.Match(text,pattern,RegexOptions.Singleline,TimeSpan.FromMilliseconds(50));
            return match.Success ? match.Groups.Cast<Group>().Skip(1).Select(g=>g.Value.Trim()).ToArray() : null;
        }
        catch (RegexMatchTimeoutException) { return null; }
    }

    private sealed class TitleSource
    {
        private readonly IModelDoc2 model;
        private readonly string configuration;
        private readonly Dictionary<string,string> values=new(StringComparer.OrdinalIgnoreCase);
        private double? massKg;
        internal TitleSource(IModelDoc2 model,string configuration)
        {
            this.model=model;
            this.configuration=configuration;
        }

        internal string Read(string key)
        {
            if (values.TryGetValue(key,out var value)) return value;
            foreach (var scope in new[]{configuration,""}.Distinct())
            {
                var manager=model.Extension.CustomPropertyManager[scope];
                if (manager==null) continue;
                var result=manager.Get6(key,true,out var raw,out var resolved,out _,out _);
                if (result==(int)swCustomInfoGetResult_e.swCustomInfoGetResult_NotPresent) continue;
                // 配置中明确留空的字段不得被其他配置或文件层同名要求填满。
                if (!string.IsNullOrWhiteSpace(resolved)) return values[key]=resolved.Trim();
                return values[key]=raw?.Trim();
            }
            return values[key]=null;
        }

        private string[] processKeys,handKeys;
        internal void ProcessRequirements(DrawingReadback snapshot,string heat,string surface,string displayed,
            HashSet<string> linked,Action<string> warn)
        {
            if(model is not IPartDoc || string.IsNullOrWhiteSpace(configuration))
            {
                foreach(var key in new[]{heat,surface}.Where(k=>!string.IsNullOrWhiteSpace(k)))
                    if(!linked.Contains(key) && !string.IsNullOrWhiteSpace(Read(key)))
                        warn("模型已指定「"+key+"」，请核对图签关联及加工要求。");
                return;
            }
            try
            {
                if(processKeys==null)
                {
                    var names=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach(var scope in new[]{configuration,""}.Distinct())
                    {
                        var manager=model.Extension.CustomPropertyManager[scope];
                        if(manager==null) continue;
                        if(manager.GetNames() is object[] keys) names.UnionWith(keys.OfType<string>());
                        else if(manager.Count>0) warn("PT01 局部加工属性名称未完整读取，请核对配置。");
                    }
                    handKeys=DrawingAnnotationRules.HandFields.Where(names.Contains).ToArray();
                    processKeys=DrawingAnnotationRules.ProcessFields.Where(names.Contains)
                        .Concat(new[]{heat,surface,"特殊技术要求"}).Where(s=>!string.IsNullOrWhiteSpace(s))
                        .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                }
                var id=(model,configuration);
                if(!snapshot.ProcessFields.TryGetValue(id,out var fields)) snapshot.ProcessFields[id]=fields=new();
                var lines=displayed.Split(new[]{'\r','\n'},StringSplitOptions.RemoveEmptyEntries)
                    .Select(DrawingAnnotationRules.ProcessText).ToArray();
                // MR15 沿用图签的原生链接，不能由文件名、旋向或对应件补写左右件文字。
                var labels=lines.Select(s=>Regex.Match(s,@"^(?:(?:左右件|左右属性|零件左右)\s*[:：]\s*)?(左件|右件)$"))
                    .Where(m=>m.Success).Select(m=>m.Groups[1].Value).Distinct().ToArray();
                if(handKeys.Length>0 || labels.Length>0)
                {
                    var hands=handKeys.Select(Read).Where(v=>!string.IsNullOrWhiteSpace(v))
                        .Select(DrawingAnnotationRules.HandLabel).Distinct().ToArray();
                    if(hands.Length>1 || hands.Length==1 && hands[0]=="")
                        warn("MR03 左右件属性存在冲突或含义不明，请核对设计。");
                    if(labels.Length>0 && !handKeys.Any(linked.Contains))
                        warn("MR15 左右件文字未能核实原生模型属性链接，请核对当前图签和配置。");
                    if(handKeys.Any(linked.Contains) && hands.Length==1 && hands[0]!="" &&
                        !lines.Any(line=>line.Contains(hands[0])))
                        warn("MR15 图签已关联左右件属性，未找到对应的显示文字，请核对模板链接。");
                    if(labels.Length>0 && (hands.Length!=1 || labels.Any(l=>l!=hands[0])))
                        warn("MR15 图签的左右件说明缺少一致的模型属性依据，请核对当前配置。");
                }
                foreach(var key in processKeys)
                {
                    var value=DrawingAnnotationRules.ProcessText(Read(key));
                    if(!DrawingAnnotationRules.ProcessValue(value) ||
                        key=="特殊技术要求" && !DrawingAnnotationRules.ProcessNote(value)) continue;
                    var local=DrawingAnnotationRules.LocalProcess(key+" "+value) ||
                        key is "局部热处理" or "局部淬火" or "局部磨削" or "局部抛光" or "局部表面处理";
                    var printed=lines.Any(line=>line==value || line==key+"："+value || line==key+" "+value) ||
                        linked.Contains(key) && displayed.Contains(value);
                    if(snapshot.Historical && !local && lines.Any(line=>!DrawingAnnotationRules.LocalProcess(line) &&
                        DrawingAnnotationRules.ProcessConflict(value,line)))
                        warn("RV13 技术要求差异 · 技术要求与模型「"+key+"」的「"+value+"」可能冲突，已保留原文，请核对适用范围。");
                    int n=fields.FindIndex(f=>f.Key==key);
                    if(n<0) fields.Add((key,value,local,printed));
                    else if(printed) fields[n]=(key,value,local,true);
                    if(key==surface && !local && !linked.Contains(key))
                        warn("PT07 请核对整体表面处理「"+value+"」与图签字段「"+key+"」的关联。");
                    if(!local && !printed && !linked.Contains(key) && key!=surface)
                        warn((key==heat?"PT02 ":"PT20 ")+"请核对图签或技术要求中「"+key+"」的显示。");
                }
            }
            catch(COMException ex) when(!DrawingAnnotationRules.IsDraftDisconnect(ex.ErrorCode))
            {
                PluginDiagnosticLog.Record("图签加工要求",ex.ToString());
                warn("PT01 部分加工属性无法读取，请核对原模型和引用配置。");
            }
        }

        internal void Check(string key,string display,DrawingToolOptions options,Action<string> warn,string massUnit)
        {
            string Mapped(string code,string fallback) => options.TitleMapping?.Invoke(code,fallback) ?? fallback;
            if (configuration.Length==0)
            {
                warn("未能确认「"+key+"」的引用配置，请核实属性来源。");
                return;
            }
            if (IsTitleKey(key,"SW-Material","SW-材料","材料","材质",Mapped("material","材质")) && model is IPartDoc part)
            {
                var material=part.GetMaterialPropertyName2(configuration,out _);
                if (string.IsNullOrWhiteSpace(material) || !string.Equals(material.Trim(),display,StringComparison.OrdinalIgnoreCase))
                    warn("材料与引用配置的实际材质未能核对一致，请检查材料名称和配置。");
                return;
            }
            if (IsTitleKey(key,"SW-Mass","SW-质量","重量","质量",Mapped("weight","重量")))
            {
                if (configuration.Length==0 || !string.Equals(configuration,model.ConfigurationManager.ActiveConfiguration?.Name,
                    StringComparison.OrdinalIgnoreCase))
                {
                    warn("质量所对应的配置未激活，请按引用配置核实重量。");
                    return;
                }
                if (massUnit.Length>0 && Regex.IsMatch(display,@"^\d+(?:[.,]\d+)?$")) display+=massUnit;
                var m=Regex.Match(display,@"^(\d+(?:[.,]\d+)?)\s*(kg|g|千克|克|公斤)$",RegexOptions.IgnoreCase);
                if (!m.Success || !TitleNumber(m.Groups[1].Value,out var shown))
                {
                    warn("重量或单位无法从关联文字确认，请按引用配置核对质量及单位。");
                    return;
                }
                if (!massKg.HasValue)
                {
                    var mass=model.Extension.CreateMassProperty();
                    if (mass==null) { warn("未取得模型质量，请核对实际材料及单位。"); return; }
                    mass.UseSystemUnits=true;
                    massKg=mass.Mass;
                }
                var digits=m.Groups[1].Value.Split('.',',').Skip(1).FirstOrDefault()?.Length ?? 0;
                var factor=Regex.IsMatch(m.Groups[2].Value,"^(克|g)$",RegexOptions.IgnoreCase) ? 1000 : 1;
                if (!(massKg.Value>0) || Math.Abs(shown-massKg.Value*factor)>0.5*Math.Pow(10,-digits)+1e-9)
                    warn("重量与模型质量按显示精度换算后不一致，请核对配置及单位。");
                return;
            }
            if (key.StartsWith("SW-",StringComparison.OrdinalIgnoreCase)) return;
            var expected=Read(key);
            if (string.IsNullOrWhiteSpace(expected) || !string.Equals(expected,display,StringComparison.Ordinal))
                warn("「"+key+"」与引用配置或文件属性未能核对一致，请核实显示及来源。");
        }
    }
}
