using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using Rules=Upton.Pdm.SolidWorks.Drawing.DrawingAnnotationRules;
using Topic=Upton.Pdm.SolidWorks.Drawing.DrawingAnnotationRules.StockTopic;

namespace Upton.Pdm.SolidWorks.Drawing;

internal sealed partial class DrawingGeometricControls
{
    private readonly struct StockRequirement
    {
        internal readonly string Field,Text,Binding;
        internal readonly Topic Topics;
        internal readonly bool Local;

        internal StockRequirement(string field,string text,Topic topics,string binding,bool local)
        {
            Field=field;
            Text=text;
            Topics=topics;
            Binding=binding;
            Local=local;
        }

        internal string Clause=>Field==null?Text:Field+" "+Text;
    }

    private readonly List<StockRequirement> stockRequirements=new();
    internal bool HasStockRequirements=>stockRequirements.Count>0;

    private void AddStockRequirement(string field,string text,string binding,bool local,bool knownStock)
    {
        var topics=Rules.StockTopics(field==null?text:field+" "+text,knownStock);
        if(topics!=Topic.None)
            stockRequirements.Add(new StockRequirement(field,text,topics,binding,local ||
                Rules.NeedsStockFace(topics) && !Rules.StockGeneralRequirement(text)));
    }

    internal void ReviewStock(IModelDoc2 model,string config,DrawingReadback page,IView[] views,
        List<string> findings,CancellationToken stop)
    {
        if(model is not IPartDoc) return;
        string modelTitle=null;
        void Report(string rule,string message,bool? covered=null)
        {
            modelTitle??=model.GetTitle();
            var key=$"{modelTitle} [{config}] · {rule} {message}";
            page.Coverage.Set(key,covered);
            if(covered!=true && !findings.Contains(key)) findings.Add(key);
        }
        try
        {
            bool SameModel(IView view)=>Equals(view.ReferencedDocument,model) &&
                string.Equals(view.ReferencedConfiguration,config,StringComparison.OrdinalIgnoreCase);
            var scope=views.Where(v=>!page.UnverifiedDerived.Contains(v) && SameModel(v)).ToArray();
            if(scope.Length==0) return;

            // 文本复用图签和特殊工艺检查的当前快照。多模型页的通用图签不能归作某一件的要求。
            var notes=new Dictionary<IView,(INote Note,string Text)[]>();
            void ReadNotes(IView view)=>notes[view]=page.Notes(view)
                .Select(n=>(n,page.RequirementText(n))).ToArray();
            foreach(var view in scope) ReadNotes(view);
            foreach(var entries in page.Pages)
            {
                if(entries.FirstOrDefault() is not IView header) continue;
                var projected=entries.Skip(1).OfType<IView>().Where(v=>v.ReferencedDocument is IModelDoc2).ToArray();
                if(projected.Length>0 && projected.All(SameModel)) ReadNotes(header);
            }
            var printed=new List<(IView View,StockRequirement Requirement)>();
            foreach(var pair in notes)
            foreach(var (note,raw) in pair.Value)
            {
                stop.ThrowIfCancellationRequested();
                // 逐条检查技术要求。零件没有铸锻依据时，通用“未注公差”不得成为毛坯公差。
                var topics=Rules.StockTopics(raw,HasStockRequirements);
                if(topics==Topic.None || !Rules.ProcessValue(raw) || note.IsBomBalloon() || note.GetAnnotation() is not IAnnotation a ||
                    a.Visible!=(int)swAnnotationVisibilityState_e.swAnnotationVisible ||
                    page.Dangling(a) || !page.OnPaper(a)) continue;
                var local=a.GetLeaderCount()>0;
                var refs=local?SurfaceReferences(page.Attached(a)):null;
                var binding=local && refs!=null && refs.Length==a.GetLeaderCount()?Binding(model,refs):null;
                printed.Add((pair.Key,new StockRequirement(null,Rules.ProcessText(raw),topics,binding,local)));
            }
            // BK10～12 尺寸可单独声明工序。与后续清单复用本次快照，阶段不明不能抵扣成品。
            foreach(var view in scope.Where(page.ViewOnPaper))
            foreach(var d in page.Dimensions(view))
            {
                stop.ThrowIfCancellationRequested();
                if(!page.StockDimension(view,d)) continue;
                var name=page.SelectionName(d);
                var text=page.Prefix(d)+" "+page.Suffix(d);
                if(Rules.FinishedStockStage(text) || Rules.FinishedStockStage(name?.Split('@')[0]))
                    Report("BK10",page.ViewName(view)+" · "+name+" 同时声明中间工序和成品阶段，请核对尺寸、公差与加工面。");
                else if(!HasStockRequirements && printed.Count==0)
                    Report("BK12",page.ViewName(view)+" · "+name+" 仅尺寸注明毛坯或粗加工阶段，请核对加工依据。");
            }
            if(!HasStockRequirements && printed.Count==0) return;

            foreach(var source in stockRequirements.Distinct())
            {
                var matches=printed.Select(n=>n.Requirement)
                    .Where(n=>Rules.RequirementTextMatches(n.Text,source.Text,source.Field)).ToArray();
                var ids=matches.Where(n=>n.Binding!=null).SelectMany(n=>n.Binding.Split(';'))
                    .ToHashSet(StringComparer.Ordinal);
                var ok=matches.Length>0 && (!source.Local || source.Binding!=null && source.Binding.Split(';').All(ids.Contains));
                if(ok) Report("BK12",$"「{source.Clause}」原文及已指定对象",true);
                else if(matches.Length==0)
                    Report("BK12",$"「{source.Clause}」未核实原生注释或属性链接的显示。");
                else
                    Report("BK03",$"「{source.Clause}」请核对真实加工面、保留面或设计指向的引用。");
            }

            var declarations=stockRequirements.Concat(printed.Select(n=>n.Requirement)).Distinct().ToArray();
            var hasSource=declarations.Any(d=>Rules.StockSourceField(d.Field) || Rules.StockSourceMention(d.Clause));
            if(!hasSource)
                Report("BK01","已见铸锻或毛坯要求，请核对指定毛坯模型、对应图号及版本或正式工艺文件。");
            else if(!stockRequirements.Any(d=>Rules.StockSourceField(d.Field) || Rules.StockSourceMention(d.Clause)))
                Report("BK01","毛坯来源仅从图面读取，请核对是否对应已批准的来源版本和引用配置。");

            if(hasSource)
            {
                var originFields=stockRequirements.Where(d=>d.Field!=null && !string.IsNullOrWhiteSpace(d.Text))
                    .Select(d=>d.Field).ToHashSet(StringComparer.Ordinal);
                if(originFields.Contains("毛坯模型") && !originFields.Contains("毛坯配置") ||
                    originFields.Contains("毛坯图号") && !originFields.Contains("毛坯图版次"))
                    Report("BK01","毛坯模型缺少对应配置或毛坯图缺少版次，请核对加工依据。");
            }
            var neededAnchors=printed.Where(p=>p.Requirement.Binding!=null && Rules.NeedsStockFace(p.Requirement.Topics))
                .SelectMany(p=>p.Requirement.Binding.Split(';')).ToHashSet(StringComparer.Ordinal);
            // 仅对已经声明的加工面建立尺寸索引。不为普通图扫描实体树或重新读取几何。
            var attached=new Dictionary<string,HashSet<IDisplayDimension>>();
            if(neededAnchors.Count>0)
            {
                var ids=new Dictionary<object,string>();
                foreach(var view in scope.Where(v=>page.ViewOnPaper(v) && !DrawingSheetLayout.Isometric(v)))
                foreach(var d in page.Dimensions(view))
                {
                    stop.ThrowIfCancellationRequested();
                    if(page.Annotation(d) is not IAnnotation a || page.Dangling(a) || page.Overridden(d) ||
                        a.Visible!=(int)swAnnotationVisibilityState_e.swAnnotationVisible || !page.OnPaper(a) ||
                        !d.ShowDimensionValue || page.Callout(d) || DrawingDimensioner.ReferenceOnly(d,page) ||
                        DrawingDimensioner.ModelSketchSource(view,d,a,page) || double.IsNaN(page.Value(d))) continue;
                    foreach(var entity in SurfaceReferences(page.Attached(a))??Array.Empty<object>())
                    {
                        if(entity is not IEdge && entity is not IFace2 && entity is not IVertex) continue;
                        if(!ids.TryGetValue(entity,out var id))
                            ids[entity]=id=DrawingDimensioner.PersistentEntity(model,entity);
                        if(id==null || !neededAnchors.Contains(id)) continue;
                        if(!attached.TryGetValue(id,out var list)) attached[id]=list=new();
                        list.Add(d);
                    }
                }
            }

            foreach(var (view,note) in printed)
            {
                var key=page.ViewName(view)+"「"+note.Text+"」";
                if(note.Local && note.Binding==null)
                    Report("BK03",key+" 引线未能核实到实际加工面或保留面。");
                var phase=Rules.StockStage(note.Clause) || note.Clause.Contains("铸造") || note.Clause.Contains("锻造");
                bool Scoped(swDimensionType_e? kind=null,double? angle=null)=>HasDimension(note.Binding,phase,kind,angle);
                if((note.Topics&Topic.Allowance)!=0 && (!Rules.AllowanceSides(note.Text) || !Scoped() ||
                    !System.Text.RegularExpressions.Regex.IsMatch(note.Text,@"\d+(?:[.,]\d+)?\s*(?:mm|毫米)") ||
                    !System.Text.RegularExpressions.Regex.IsMatch(note.Text,"轴向|径向|法向|朝向|沿|各面|每面|方向")))
                    Report("BK04",key+" 请对照原始依据核对作用面、余量方向及单边或总量。");
                if((note.Topics&Topic.Draft)!=0 && !Scoped(swDimensionType_e.swAngularDimension,
                    Rules.DeclaredStockAngle(note.Text)))
                    Report("BK06",key+" 请在显示真实方向的投影或剖面核对拔模斜度和控制截面。");
                if((note.Topics&Topic.Radius)!=0 && !Rules.StockGeneralRequirement(note.Text) &&
                    !Scoped(swDimensionType_e.swRadialDimension))
                    Report("BK07",key+" 请核对毛坯圆角与机加工圆角各自的圆弧、工序和公差。");
                if((note.Topics&Topic.Parting)!=0 && note.Binding==null)
                    Report("BK08",key+" 请核对实际分型线和飞边处理区域。");
                if((note.Topics&Topic.Profile)!=0 && !Scoped())
                    Report("BK09",key+" 请核对实际壁厚、加强筋或凸台的尺寸及适用部位。");
            }

            bool HasDimension(string binding,bool stock,swDimensionType_e? kind=null,double? angle=null)=>binding!=null &&
                binding.Split(';').All(id=>attached.TryGetValue(id,out var list) &&
                    list.Any(item=>Rules.StockStageDeclared(page.SelectionName(item)?.Split('@')[0],page.Prefix(item)+" "+page.Suffix(item))==stock &&
                    (!kind.HasValue || page.Kind(item)==kind.Value) &&
                        (!angle.HasValue || Rules.ChamferRepeat(true,true,true,page.Value(item),angle.Value,true))));

            var datum=declarations.Where(d=>(d.Topics&Topic.Datum)!=0).ToArray();
            if(datum.Any(d=>d.Clause.Contains("转换")) && !printed.Any(n=>(n.Requirement.Topics&Topic.Datum)!=0 &&
                n.Requirement.Text.Contains("转换")))
                Report("BK05","已指定基准转换，请核对毛坯定位基准与成品基准的承接说明。");
            foreach(var declaration in declarations.Where(d=>(d.Topics&(Topic.Tolerance|Topic.Acceptance))!=0))
            {
                var text=declaration.Clause;
                if(!Rules.StockStage(text) && !Rules.FinishedStockStage(text) &&
                    !text.Contains("铸造") && !text.Contains("锻造") && !text.Contains("铸锻"))
                    Report((declaration.Topics&Topic.Tolerance)!=0?"BK10":"BK11",
                        $"「{text}」请核对适用的毛坯、加工或成品阶段及检验依据。");
            }
        }
        catch(COMException error) when(!Rules.IsDraftDisconnect(error.ErrorCode))
        {
            PluginDiagnosticLog.Record("铸锻毛坯与加工要求核对",error.ToString());
            Report("BK12","毛坯来源、加工对象或尺寸关联未完整读取，请复核。");
        }
    }
}

internal sealed partial class DrawingReadback
{
    private readonly Dictionary<IDisplayDimension,bool> stockStages=new();

    internal bool StockDimension(IView view,IDisplayDimension dimension)
    {
        // BK12 尺寸自身声明的阶段独立于模型属性及其他注释。
        if(!stockStages.TryGetValue(dimension,out var stage))
        {
            var name=SelectionName(dimension)?.Split('@')[0];
            var text=Prefix(dimension)+" "+Suffix(dimension);
            stage=stockStages[dimension]=Rules.StockStageDeclared(name,text);
        }
        return stage;
    }
}

internal sealed partial class DrawingDimensioner
{
    private readonly Dictionary<IDisplayDimension,bool> draftStockDimensions=new();

    private bool StockDimension(IView view,IDisplayDimension dimension)
    {
        if(audit!=null) return audit.StockDimension(view,dimension);
        if(!draftStockDimensions.TryGetValue(dimension,out var stage))
        {
            var name=dimension.GetNameForSelection()?.Split('@')[0];
            var text=dimension.GetText(TextPrefix)+" "+dimension.GetText(TextSuffix);
            stage=draftStockDimensions[dimension]=Rules.StockStageDeclared(name,text);
        }
        return stage;
    }
}
