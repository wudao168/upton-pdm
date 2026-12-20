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
    private readonly Dictionary<(string Path,string Config,string Entity),List<(string Page,bool Hole,int Axis)>> pageFeatures=new();

    private readonly Dictionary<(string Path,string Config,string Parameter),List<(string Page,string Label,string Text,double Value)>> pageParameters=new();
    private void CollectFeaturePages(string path,string config,string page,IModelDoc2 model,object[] refs,IDisplayDimension d)
    {
        var kind=audit.Kind(d);
        int axis=kind==swDimensionType_e.swHorOrdinateDimension?1:kind==swDimensionType_e.swVertOrdinateDimension?2:0;
        bool hole=audit.Callout(d);
        // 排除普通定位共用的直线基准，单个孔口或曲边的持久标识只用于提示，不据此删除尺寸。
        foreach(var entity in refs)
        {
            if(entity is not IEdge edge || edge.GetCurve() is not ICurve curve || curve.IsLine() && axis==0) continue;
            var id=AttachedId(model,edge);
            if(string.IsNullOrEmpty(id)) continue;
            var key=(path,config,id);
            if(!pageFeatures.TryGetValue(key,out var uses)) pageFeatures[key]=uses=new();
            uses.Add((page,hole,axis));
        }
    }

    private string AttachedId(IModelDoc2 model,object entity)
    {
        if (entity is not (IEdge or IFace2 or IVertex)) return null;
        if (entityIds.TryGetValue(entity,out var id)) return id;
        return entityIds[entity] = PersistentEntity(model,entity);
    }

    internal static string PersistentEntity(IModelDoc2 model,object entity)
    {
        if(entity is not (IEdge or IFace2 or IVertex)) return null;
        var bytes = model.Extension.GetPersistReference3(entity) as byte[];
        return bytes?.Length > 0 ? Convert.ToBase64String(bytes) : null;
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
            if(multi && (!(view.ScaleDecimal>0) || double.IsInfinity(view.ScaleDecimal)))
                findings.Add(label+" · PG13 视图比例不可读，请核对图页比例及派生关系。");
            if (model is not IPartDoc || string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(config)) return;
            foreach (var (dimension,annotation) in dimensions)
            {
                if(!Qualified(view,dimension)) continue;
                var refs=audit.Attached(annotation);
                if(refs.Length==0 || refs.Length!=annotation.GetAttachedEntityCount3()) continue;
                if(multi) CollectFeaturePages(path,config,page,model,refs,dimension);
                var text=CheckedText(dimension);
                if (string.IsNullOrWhiteSpace(text)) continue;
                if(multi && !audit.Callout(dimension) && DrawingAnnotationRules.ReadbackKey(
                    audit.SelectionName(dimension),view.GetName2(),out var sourced) is string parameter && sourced &&
                    model.Parameter(parameter) is IDimension actual && !string.IsNullOrWhiteSpace(actual.FullName))
                {
                    var k=(path,config,actual.FullName);
                    if(!pageParameters.TryGetValue(k,out var list)) pageParameters[k]=list=new();
                    list.Add((page,label,text,audit.Value(dimension)));
                }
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
        var notices=new HashSet<string>();
        foreach(var list in pageParameters.Values)
        {
            var pages=list.Select(e=>e.Page).Distinct().ToArray();
            if(pages.Length<2) continue;
            var prefix=string.Join("、",pages)+" · ";
            var first=list[0];
            if(list.Any(e=>!EquivalentValue(e.Value,first.Value)))
                notices.Add(prefix+"PG16 同一模型参数在各页的原生读数不一致，请核对配置和引用。");
            else if(list.Any(e=>e.Text!=first.Text))
                notices.Add(prefix+"PG15 同一模型参数在各页表达不同，请核对单位、公差和独立加工要求。");
            else notices.Add(prefix+"PG15 同一模型参数在多页出现，请核对是否需要重复表达。");
        }
        foreach(var uses in pageFeatures.Values)
        {
            var names=uses.Select(u=>u.Page).Distinct().ToArray();
            if(names.Length<2) continue;
            var prefix=string.Join("、",names)+" · ";
            if(uses.Where(u=>u.Axis!=0).GroupBy(u=>u.Axis).Any(g=>g.Select(u=>u.Page).Distinct().Skip(1).Any()))
                notices.Add(prefix+"PG07 同一实体在多页参与同向坐标标注，请核对零点与站位，避免拆链。");
            if(uses.Any(u=>u.Hole) && uses.Any(u=>!u.Hole))
                notices.Add(prefix+"PG08 同一孔口在多页标注，请核对孔组规格、数量和定位能否同页表达。");
            else if(uses.All(u=>u.Axis==0))
                notices.Add(prefix+"PG06 同一曲边的尺寸分布在多页，请核对是否可集中表达，保留独立公差。");
        }
        findings.AddRange(notices);
        foreach (var page in pageEvidence.Values.GroupBy(e=>e.Page).Where(g=>g.All(e=>!e.Measured)))
        {
            var other = page.Any(e=>!string.IsNullOrWhiteSpace(e.Model) && !string.IsNullOrWhiteSpace(e.Config) &&
                pageEvidence.Values.Any(v=>v.Measured && v.Page!=e.Page && v.Model==e.Model && v.Config==e.Config));
            findings.Add(page.Key+(other ? " · HS19 本页无尺寸，同模型及配置在其他页有尺寸，请核对本页表达范围。" :
                " · 未检测到尺寸标注，请补充必要的加工尺寸。"));
        }
    }
}