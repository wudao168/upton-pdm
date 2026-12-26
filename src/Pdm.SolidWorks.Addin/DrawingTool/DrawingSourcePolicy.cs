using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace Upton.Pdm.SolidWorks.Drawing;

// 357～377 按模型和配置读取原始分类。方案只改变出图资格，筛选和已有图纸核对始终使用原分类。
internal static class DrawingSourcePolicy
{
    internal static DrawingPartClassification Parse(string value)
    {
        switch((value??"").Trim().ToUpperInvariant())
        {
            case "": return DrawingPartClassification.Unclassified;
            case "非标件": case "非标准件": case "NONSTANDARD": return DrawingPartClassification.NonStandard;
            case "标准件": case "标准品": case "机械标准件": case "STANDARD": case "STANDARD PART":
                return DrawingPartClassification.Standard;
            case "部件图": case "COMPONENTDRAWING": return DrawingPartClassification.ComponentDrawing;
            case "虚拟件": case "VIRTUAL": return DrawingPartClassification.Virtual;
            case "机械外购件": case "电气外购件": case "外购标准件": case "外购件": case "外购": case "外购品":
            case "PURCHASED": case "PURCHASED PART": case "BOUGHT-IN":
                return DrawingPartClassification.Purchased;
            case "二次加工件": case "二次加工": case "改制件": case "改制标准件": case "标准件改制":
            case "外购改制件": case "外购件改制": case "标准件二次加工": case "外购件二次加工":
            case "标准件改制件": case "外购件改制件": case "外购二次加工件": case "标准件二次加工件": case "外购件二次加工件":
                return DrawingPartClassification.Modified;
            default:return DrawingPartClassification.Other;
        }
    }

    internal static string GenerationExclusion(DrawingPartClassification category, bool ignoreClassification) =>
        ignoreClassification ? null : Reason(category);

    internal static string Reason(DrawingPartClassification category)=>category switch
    {
        DrawingPartClassification.Standard=>"标准件不出图",
        DrawingPartClassification.Purchased=>"外购件不出图",
        DrawingPartClassification.Modified=>"二次加工件不出图",
        DrawingPartClassification.Unreadable=>"未能读取出图分类，请核对模型属性后重试",
        _=>null
    };

    internal static DrawingPartClassification Read(IModelDoc2 model,string cfg)
    {
        try
        {
            var category=PdmAddin.ReadCachedDrawingClassification(model,cfg);
            if(Reason(category)!=null) return category;
            if(model is IPartDoc && SolidWorksToolboxPaths.HasNativeToolboxType(model))
                return DrawingPartClassification.Standard;
            return category;
        }
        catch(COMException ex) when(!DrawingAnnotationRules.IsDraftDisconnect(ex.ErrorCode))
        {
            PluginDiagnosticLog.Record("工程图分类核对",ex.ToString());
            return DrawingPartClassification.Unreadable;
        }
    }

    internal static DrawingPartClassification Classify(ICustomPropertyManager props,IEnumerable<string> classification,
        HashSet<string> prior)
    {
        // 同一字段配置优先，文档属性补充。仅接受明确分类及改制标识，不根据文件名、采购方式或末尾特征猜测。
        var rawNames=props.GetNames();
        var names=rawNames as string[] ?? (rawNames as object[])?.OfType<string>().ToArray();
        if(names==null) return props.Count==0?DrawingPartClassification.Unclassified:DrawingPartClassification.Unreadable;
        var result=DrawingPartClassification.Unclassified;
        foreach(var key in classification.Concat(new[]{"物料类别","零件类型","图档类型","是否标准件","是否外购件","是否二次加工","二次加工件","二次加工","是否改制","改制件"}))
        {
            if(!names.Contains(key,StringComparer.OrdinalIgnoreCase) || prior.Contains(key)) continue;
            var state=props.Get6(key,true,out var raw,out var resolved,out var evaluated,out _);
            if(state==(int)swCustomInfoGetResult_e.swCustomInfoGetResult_NotPresent) continue;
            var value=(evaluated && !string.IsNullOrWhiteSpace(resolved)?resolved:raw)?.Trim();
            if(string.IsNullOrWhiteSpace(value)) continue;
            prior.Add(key);
            var kind=Parse(value);
            if(kind==DrawingPartClassification.Other && key is "是否标准件" or "是否外购件" or "是否二次加工" or "二次加工件" or "二次加工" or "是否改制" or "改制件")
            {
                if(value.ToUpperInvariant() is not ("是" or "Y" or "YES" or "1" or "TRUE" or "有")) continue;
                kind=key=="是否标准件"?DrawingPartClassification.Standard:
                    key=="是否外购件"?DrawingPartClassification.Purchased:DrawingPartClassification.Modified;
            }
            if(kind==DrawingPartClassification.Modified) return kind;
            if(kind==DrawingPartClassification.Purchased || kind==DrawingPartClassification.Standard && result!=DrawingPartClassification.Purchased)
                result=kind;
            else if(result==DrawingPartClassification.Unclassified && classification.Contains(key))
                result=value.IndexOfAny(new[]{'$','@','='})>=0?DrawingPartClassification.Unreadable:kind;
        }
        return result;
    }
}

internal sealed partial class DrawingDimensioner
{
    // 378～380 仅供已有图纸只读核对。按当前配置和明确的改制清单查证，不从特征先后或图形相似性推断工序。
    internal void ReviewExistingSources(IView[] entries,string page,List<string> findings)
    {
        if(audit==null) return;
        var groups=entries.Skip(1).Where(v=>v.ReferencedDocument is IPartDoc or IAssemblyDoc)
            .GroupBy(v=>(Model:(IModelDoc2)v.ReferencedDocument,Config:v.ReferencedConfiguration)).ToArray();
        foreach(var group in groups)
        {
            stop.ThrowIfCancellationRequested();
            var model=group.Key.Model;
            var cfg=group.Key.Config;
            var category=DrawingSourcePolicy.Read(model,cfg);
            if(DrawingSourcePolicy.Reason(category)==null) continue;
            var prefix=page+" · "+model.GetTitle()+" ["+cfg+"] · ";
            void Report(string key,bool? verified)
            {
                audit.Coverage.Set(prefix+key,verified);
                if(verified!=true) findings.Add(prefix+key+"，请复核原始资料。");
            }
            if(category==DrawingPartClassification.Unreadable || string.IsNullOrWhiteSpace(cfg))
            {
                Report("EX04 分类或配置未核实",null);
                continue;
            }
            try
            {
                var scopes=new[]{model.Extension.CustomPropertyManager[cfg],model.Extension.CustomPropertyManager[""]};
                string Property(params string[] keys)
                {
                    foreach(var props in scopes)
                    foreach(var key in keys)
                    {
                        if(props==null) continue;
                        props.Get4(key,true,out var raw,out var value);
                        string text=(string.IsNullOrWhiteSpace(value)?raw:value)?.Trim();
                        if(!string.IsNullOrWhiteSpace(text) && text.IndexOfAny(new[]{'$','='})<0 &&
                        (text.IndexOf('@')<0 || key is "新增尺寸清单" or "二次加工尺寸清单")) return text;
                    }
                    return "";
                }
                var notes=(groups.Length==1?entries.AsEnumerable():group.AsEnumerable()).SelectMany(v=>audit.Notes(v))
                    .Where(n=>n.GetAnnotation() is IAnnotation a && audit.OnPaper(a) && !audit.Dangling(a) &&
                        a.Visible!=(int)swAnnotationVisibilityState_e.swAnnotationHidden)
                    .Select(n=>Regex.Replace(n.GetText()??"", @"\s+", " ").Trim()).ToArray();
                bool? Printed(string text)
                {
                    var parts=Regex.Split(text,@"[;；\r\n]+").Select(t=>Regex.Replace(t,@"\s+"," ").Trim())
                        .Where(t=>t.Length>0).ToArray();
                    return parts.Length>0 && parts.All(t=>notes.Any(n=>Regex.IsMatch(n,@"(?<![0-9A-Za-z])"+
                        Regex.Escape(t)+@"(?![0-9A-Za-z])",RegexOptions.IgnoreCase|RegexOptions.CultureInvariant)))?true:null;
                }
                bool modified=category==DrawingPartClassification.Modified;
                var spec=modified?Property("原始件规格","原始型号","原件型号","原始件型号"):
                    Property("原始件规格","规格型号","型号","规格","标准号");
                Report("EX02 原始件规格"+(spec.Length>0?" "+spec:""),Printed(spec));
                var identity=modified?Property("原始件编码","原始物料编码","原件图号","原始件图号","原始型号"):
                    Property("物料编码","型号","标准号");
                Report("EX04 原始件身份及配置",model.GetConfigurationByName(cfg)!=null?Printed(identity):null);
                var sourceVersion=Property("原始件版本","原件版本");
                if(sourceVersion.Length>0) Report("EX04 原始件版本",Printed(sourceVersion));
                var requirement=Property("二次加工要求","改制要求","加工要求");
                if(modified || requirement.Length>0) Report("EX02 二次加工技术要求",Printed(requirement));
                var interfaces=Property("功能接口","接口要求","安装接口");
                if(interfaces.Length>0 || modified) Report("EX04 功能接口及安装要求",Printed(interfaces));
                if(!modified) continue;
                Report("EX04 加工基准",Printed(Property("加工基准","改制基准")));
                var scope=Property("二次加工特征","改制特征","加工范围");
                var declared=Regex.Split(scope,@"[、,，;；\r\n]+").Select(x=>x.Trim()).Where(x=>x.Length>0).Distinct().ToArray();
                var required=Regex.Split(Property("新增尺寸清单","二次加工尺寸清单"),@"[、,，;；\r\n]+")
                    .Select(x=>x.Trim()).Where(x=>x.Length>0).Distinct().ToArray();
                if(declared.Length==0) Report("EX04 加工范围及新增尺寸",null);
                if(declared.Length==0 && required.Length==0) continue;
                var identifiers=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var evidence=new HashSet<string>(StringComparer.Ordinal);
                foreach(var v in group)
                foreach(var dimension in audit.Dimensions(v).Where(d=>Qualified(v,d)))
                {
                    var name=audit.ModelParameterName(dimension);
                    if(!string.IsNullOrWhiteSpace(name))
                    {
                        identifiers.Add(name);
                        var parts=name.Split('@');
                        if(parts.Length>=2) identifiers.Add(parts[0]+"@"+parts[1]);
                    }
                    foreach(var reference in audit.Attached(audit.Annotation(dimension)))
                    {
                        var faces=reference is IFace2 face?new[]{face}:reference is IEdge?AdjacentFaces(reference):Array.Empty<IFace2>();
                        foreach(var f in faces)
                            if(f.GetFeature() is IFeature owner) evidence.Add(owner.Name);
                    }
                }
                foreach(var key in required)
                    Report("EX04 新增尺寸「"+key+"」关联",identifiers.Contains(key)?true:null);
                foreach(var name in declared)
                {
                    Report("EX04 改制特征「"+name+"」的有效尺寸关联",evidence.Contains(name)?true:null);
                    if(evidence.Contains(name) && required.Length==0) Report("EX04 「"+name+"」新增尺寸及独立公差是否完整",null);
                }
            }
            catch(COMException ex) when(!DrawingAnnotationRules.IsDraftDisconnect(ex.ErrorCode))
            {
                PluginDiagnosticLog.Record("原始件图纸核对",ex.ToString());
                Report("EX04 原始件或改制要求读取不完整",null);
            }
        }
    }
}
