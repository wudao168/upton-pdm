using System;
using System.Linq;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace Upton.Pdm.SolidWorks.Drawing;

internal sealed partial class DrawingDimensioner
{
    // HS19 这份索引仅存在于本次已打开的图档，复用首次遍历的非失联、可见尺寸。
    // 先比模型/配置，再从该模型取得所有附着实体的持久引用。图页名、视图字母和孔径都不是实体身份。
    private readonly Dictionary<string,List<(IView View,string Sheet,string Label)>> dimensionScopes = new();
    private readonly Dictionary<IView,(string Page,string Model,string Config,bool Measured)> pageEvidence = new();
    private readonly Dictionary<object,string> entityIds = new();
    private readonly Dictionary<IView,IView> detailParents = new();

    private string AttachedId(IModelDoc2 model,object entity)
    {
        if (entity is not (IEdge or IFace2 or IVertex)) return null;
        if (entityIds.TryGetValue(entity,out var id)) return id;
        var bytes = model.Extension.GetPersistReference3(entity) as byte[];
        return entityIds[entity] = bytes?.Length > 0 ? Convert.ToBase64String(bytes) : null;
    }

    internal void CollectPageEvidence(IView view,string page,List<(IDisplayDimension Dimension,IAnnotation Annotation)> dimensions,
        List<string> findings)
    {
        var multi = audit.Pages.Length > 1;
        var label = page + " · " + view.GetName2();
        try
        {
            var detail = view.GetDetail() as IDetailCircle;
            if (!multi && detail == null && !audit.DetailChildren(view).Any()) return;
            var model = view.ReferencedDocument as IModelDoc2;
            var path = model?.GetPathName();
            var config = view.ReferencedConfiguration;
            pageEvidence[view]=(page,path,config,dimensions.Count != 0);
            if (detail != null && view.GetBaseView() is IView parent)
            {
                detailParents[view]=parent;
                if (!(view.ScaleDecimal > parent.ScaleDecimal && parent.ScaleDecimal > 0))
                    findings.Add(label+" · HS07 局部图未放大，请核对实际倍率及母图范围。");
                if (dimensions.Count == 0 && !audit.Notes(view).Any(n=>!string.IsNullOrWhiteSpace(n.GetText())))
                    findings.Add(label+" · HS07 局部图未读到细节标注，请核对代表位置与适用数量。");
            }
            if (model is not IPartDoc || string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(config)) return;
            foreach (var (dimension,annotation) in dimensions)
            {
                if (dimension.GetOverride() || annotation.GetAttachedEntities3() is not object[] refs ||
                    refs.Length == 0 || refs.Length != annotation.GetAttachedEntityCount3()) continue;
                var text=CheckedText(dimension);
                if (string.IsNullOrWhiteSpace(text)) continue;
                var key=DrawingAnnotationRules.DimensionScope(path,config,refs.Select(e=>AttachedId(model,e)),
                    (int)audit.Kind(dimension),text);
                if (key == null) continue;
                if (!dimensionScopes.TryGetValue(key,out var entries)) dimensionScopes.Add(key,entries=new());
                if (!entries.Any(e=>ReferenceEquals(e.View,view))) entries.Add((view,page,label+"「"+text+"」"));
            }
        }
        catch (COMException error)
        {
            RecordNativeAnnotation("跨页及放大图引用",view,error);
            findings.Add(label+" · HS19 视图引用未完整读取，无法核实跨页重复。");
        }
    }

    internal void FinishPageEvidence(List<string> findings)
    {
        foreach (var entries in dimensionScopes.Values.Where(entries=>entries.Count>1))
        {
            if (entries.Select(item=>item.Sheet).Distinct().Skip(1).Any())
                findings.Add("HS19 同模型、配置、实体和标注内容跨页重复，请核对加工范围 · "+
                    string.Join("、",entries.Select(item=>item.Label)));
            foreach (var item in entries)
                if (detailParents.TryGetValue(item.View,out var parent) && entries.Any(e=>ReferenceEquals(parent,e.View)))
                    findings.Add(item.Label+" · HS07 放大图与母图重复标值，请核对适用范围。");
        }
        if (audit.Pages.Length == 1) return;
        foreach (var page in pageEvidence.Values.GroupBy(e=>e.Page).Where(g=>g.All(e=>!e.Measured)))
        {
            var other = page.Any(e=>!string.IsNullOrWhiteSpace(e.Model) && !string.IsNullOrWhiteSpace(e.Config) &&
                pageEvidence.Values.Any(v=>v.Measured && v.Page!=e.Page && v.Model==e.Model && v.Config==e.Config));
            findings.Add(page.Key+(other ? " · HS19 本页无尺寸，同模型及配置在其他页有尺寸，请核对本页表达范围。" :
                " · 未检测到尺寸标注，请补充必要的加工尺寸。"));
        }
    }
}