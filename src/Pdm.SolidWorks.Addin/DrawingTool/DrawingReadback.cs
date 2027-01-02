using System;
using System.Collections.Generic;
using System.Linq;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace Upton.Pdm.SolidWorks.Drawing;

// 每次打开后的单次只读检查独享，关闭图纸后不再引用这些 COM 实体。
internal sealed partial class DrawingReadback
{
    internal readonly DrawingCoverage Coverage = new();
    internal readonly HashSet<(string View,bool Horizontal,string Dimension,string Pair)> LinearSupplements=new();
    internal readonly Dictionary<IDisplayDimension,double[]> StationOpenings=new();
    internal readonly Dictionary<IDisplayDimension,(bool Horizontal,double[] Axis)> SupplementOpenings=new();
    internal bool Historical;
    internal readonly Dictionary<IView,string[]> RevisionOpenings=new();
    // 仅本次文档静态快照共享。孔向导和变更清单不重复枚举特征树。
    private readonly Dictionary<IModelDoc2,IFeature[]> topFeatures=new();
    internal IFeature[] ModelFeatures(IModelDoc2 model)
    {
        if(!topFeatures.TryGetValue(model,out var list))
            topFeatures[model]=list=(model.FeatureManager.GetFeatures(true) as object[]??Array.Empty<object>()).OfType<IFeature>().ToArray();
        return list;
    }
    internal string[] SheetOrder=Array.Empty<string>();
    internal readonly Dictionary<IView,double> Borders=new();
    internal readonly Dictionary<IView,int> PageNumbers=new();
    private readonly Dictionary<(IModelDoc2,string),DrawingParameterProperties> sources=new();
    private DrawingParameterProperties Properties(IModelDoc2 model,string cfg)=>
        sources.TryGetValue((model,cfg),out var bag)?bag:sources[(model,cfg)]=new DrawingParameterProperties();
    private readonly Dictionary<(IModelDoc2,string),DrawingTransmission> drives=new();
    internal DrawingTransmission Drive(IModelDoc2 model,string cfg,System.Threading.CancellationToken stop,List<string> findings)
    {
        if(!drives.TryGetValue((model,cfg),out var plan))
            drives[(model,cfg)]=plan=DrawingTransmission.Read(model,cfg,stop,findings,Properties(model,cfg));
        return plan;
    }
    private readonly Dictionary<(IModelDoc2,string),DrawingSpring> springs=new();
    internal DrawingSpring Spring(IModelDoc2 model,string cfg,System.Threading.CancellationToken stop,List<string> findings)
    {
        if(!springs.TryGetValue((model,cfg),out var plan))
            springs[(model,cfg)]=plan=DrawingSpring.Read(model,cfg,stop,findings,Properties(model,cfg));
        return plan;
    }
    internal readonly HashSet<string> ParameterConflicts=new();
    // PT/SL/BK 以同一加工对象的两个独立边界为依据，不按整件尺寸总数抵扣。
    internal bool BoundaryControls(IEnumerable<IDisplayDimension> candidates,string requirement)
    {
        var spans=new List<(object A,object B,double Value)>();
        foreach(var d in candidates.Distinct())
        {
            if(Kind(d) is not (swDimensionType_e.swLinearDimension or swDimensionType_e.swHorLinearDimension or
                swDimensionType_e.swVertLinearDimension) || Overridden(d) || !d.ShowDimensionValue ||
                ReferenceOnlyControl(d) || Annotation(d) is not IAnnotation a || Dangling(a) || !OnPaper(a)) continue;
            var refs=Attached(a).Where(e=>e is IEdge or IFace2 or IVertex or ISilhouetteEdge).Distinct().ToArray();
            var value=Math.Abs(Value(d));
            if(refs.Length!=2 || !(value>DrawingAnnotationRules.StationTolerance) || double.IsInfinity(value)) continue;
            if(!spans.Any(s=>Equals(s.A,refs[0]) && Equals(s.B,refs[1]) || Equals(s.A,refs[1]) && Equals(s.B,refs[0])))
                spans.Add((refs[0],refs[1],value));
        }
        if(spans.Count<2) return false;
        foreach(System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(requirement??"",
            @"(?:起点|终点|起始|截止|长度|宽度|宽|深度|距端面|高度)\s*[:：=]?\s*(\d+(?:[.,]\d+)?)\s*(?:mm|毫米)"))
        {
            var expected=DrawingAnnotationRules.ReadingNumber(m.Groups[1].Value)/1000;
            if(!spans.Any(s=>DrawingDimensioner.EquivalentValue(s.Value,expected))) return false;
        }
        return true;
    }
    private bool ReferenceOnlyControl(IDisplayDimension d)=>DrawingDimensioner.ReferenceOnly(d,this) ||
        !dimensionViews.TryGetValue(d,out var view) || DrawingDimensioner.ModelSketchSource(view,d,Annotation(d),this);

    internal void RequireConsistentParameters()
    {
        if(ParameterConflicts.Count!=0)
            throw new DrawingToolException(string.Join("；",ParameterConflicts)+"。请核对设计参数和配置，当前图未提交。");
    }
    internal readonly DrawingRenderedText RenderedText = new();
    private readonly Dictionary<IView,IDisplayDimension[]> dimensions = new();
    private readonly Dictionary<IDisplayDimension,IView> dimensionViews=new();
    private readonly Dictionary<IView,bool> swappedAxes=new();
    internal bool SwapsOrdinateAxes(IView view) => swappedAxes.TryGetValue(view,out var swap) ? swap :
        swappedAxes[view]=DrawingAnnotationRules.SwapOrdinateAxes(view.Angle);
    private readonly Dictionary<IView,INote[]> notes = new();
    private readonly Dictionary<INote,string> requirementText = new();
    internal string RequirementText(INote note) =>
        requirementText.TryGetValue(note,out var text)?text:requirementText[note]=note.GetText();
    private readonly Dictionary<IDisplayDimension,IAnnotation> annotations = new();
    private readonly Dictionary<IAnnotation,bool> dangling = new();
    private readonly Dictionary<IFace2,IFeature> holeOwners=new();

    internal IFeature HoleOwner(IFace2 face) =>
        holeOwners.TryGetValue(face,out var owner) ? owner : holeOwners[face]=DrawingDimensioner.HoleSource(face);
    private readonly Dictionary<IDisplayDimension,swDimensionType_e> types = new();
    private readonly Dictionary<IDisplayDimension,string> prefixes = new();
    private readonly Dictionary<IDisplayDimension,double> values = new();
    internal readonly Dictionary<IDisplayDimension,(double[] Position,double[][] Lines)> Witnesses = new();
    // 一个只读图页内共用原生完整文字与第一段方向。仅保存值，不跨刷新保存显示对象。
    internal readonly Dictionary<IDisplayDimension,string> FullTexts=new();
    internal readonly Dictionary<IDisplayDimension,double[]> DeviationHeights=new();
    internal readonly Dictionary<IDisplayDimension,double[]> FitHeights=new();
    internal bool HasDisplayControl(IDisplayDimension d) =>
        InspectionFlags(d)!=0 || DeviationHeights.ContainsKey(d) || FitHeights.ContainsKey(d) ||
        FullTexts.TryGetValue(d,out var text) && DrawingAnnotationRules.EqualHeightText(text);
    private readonly Dictionary<IDisplayDimension,(string Text,double Level,double Angle)[]> locatedRuns=new();
    internal void CaptureRuns(IDisplayDimension d,string[] runs,Func<int,double> height,
        (double Level,double Angle,bool Located)[] levels=null)
    {
        if(levels!=null && levels.Length==runs.Length && runs.Length>=2)
            locatedRuns[d]=Enumerable.Range(0,runs.Length).Where(i=>levels[i].Located && !string.IsNullOrWhiteSpace(runs[i]))
                .Select(i=>(runs[i],levels[i].Level,levels[i].Angle)).ToArray();
        var digits=DrawingAnnotationRules.DeviationDigits(runs).Select(height).ToArray();
        var fits=DrawingAnnotationRules.FitRuns(runs).Select(height).ToArray();
        if(digits.Length>0) DeviationHeights[d]=digits;
        if(fits.Length>0) FitHeights[d]=fits;
        FullTexts[d]=string.Join(" ",runs);
    }
    private readonly Dictionary<IView,double> scales=new();
    internal double Scale(IView v) => scales.TryGetValue(v,out var value) ? value : scales[v]=v.ScaleDecimal;
    internal readonly Dictionary<IDisplayDimension,(int Direction,double Origin,double Target)> CheckedOrdinates=new();
    internal readonly Dictionary<IDisplayDimension,int> OrdinateDirections=new();
    // 原生孔标注先于实体轮廓读取，待同一视图的真形槽就绪后按模型复核。
    internal readonly Dictionary<IView,List<(string Feature,IDisplayDimension Dimension,string Text,string Label)>> SlotCallouts=new();
    internal readonly List<Action<List<string>>> PendingSections = new();
    internal readonly HashSet<(string Model,string Config,string Feature)> SectionMachining = new();
    internal readonly Dictionary<(string View,string Name),(string Model,string Config,double[][] Axes,DrawingAnnotationRules.NativeHole Spec)> HoleMembers=new();
    // 同一导入特征常包含整个零件。单独记住每个实体孔壁的合注和候选，避免整件互相抵扣。
    internal readonly HashSet<(IModelDoc2 Model,string Config,IFace2 Wall)> VerifiedBores=new();
    internal readonly HashSet<(IModelDoc2 Model,string Config,IFace2 Wall)> PossibleBores=new();
    private readonly Dictionary<(IModelDoc2 Model,string Config,IFace2 Wall),IFace2> modelBoreWalls=new();

    internal void RecordBore(IView view,IFace2 wall,bool complete)
    {
        if(wall==null || view.ReferencedDocument is not IModelDoc2 model || view.ReferencedConfiguration is not {Length:>0} cfg)
            return;
        var proof=complete?VerifiedBores:PossibleBores;
        var key=(model,cfg,wall);
        if(!proof.Add(key)) return;
        if(!modelBoreWalls.TryGetValue(key,out var modelWall))
        {
            // 剖切/投影能够返回视图上下文中的面。登记其原零件对应面，避免实体清单另记缺失。
            try { modelWall=model.Extension.GetCorrespondingEntity2(wall) as IFace2; }
            catch(System.Runtime.InteropServices.COMException ex) when(!DrawingAnnotationRules.IsDraftDisconnect(ex.ErrorCode))
            {
                PluginDiagnosticLog.Record("DC03 孔壁对应实体",ex.ToString());
            }
            modelBoreWalls[key]=modelWall;
        }
        if(modelWall!=null) proof.Add((model,cfg,modelWall));
    }

    internal readonly List<(string Model,string Config,IFace2 Mouth,IFace2 Pilot)> SectionBoreWalls=new();
    // 孔表属于原视图时只抵扣已核实的孔位，不能跳过该视图的尺寸及说明检查。
    // 每张表的核实范围限于实际附着的孔口，不能凭同一投影中心传播到另一层孔、反面孔。
    internal readonly Dictionary<IView,HashSet<object>> VerifiedTableRims=new();
    internal readonly Dictionary<IView,(double X,double Y)[]> LocalHoleTables=new();
    internal readonly Dictionary<IView,Dictionary<object,string>> VerifiedTableSpecs=new();
    internal readonly Dictionary<IView,DrawingBounds[]> HoleTableAreas=new();
    // 新附页必须先核实双向索引及全部对应孔口。仅凭图页名不能跳过正常加工图的检查。
    internal IView VerifiedHoleSheet;
    internal bool LegacyCoordinatePage(IView view)=>VerifiedHoleSheet!=null && Equals(VerifiedHoleSheet,view) ||
        Pages.Length>1 && Pages.Any(p=>p.Length==2 &&
        Equals(p[1],view) && (p[0] as IView)?.GetName2()==DrawingAnnotationRules.HoleSheetName) &&
        (view.GetDatumOriginCount()>0 || Dimensions(view).Any(d=>Kind(d) is swDimensionType_e.swHorOrdinateDimension or
            swDimensionType_e.swVertOrdinateDimension or swDimensionType_e.swOrdinateDimension));
    internal IView VerifiedCoordinates;
    internal (double X,double Y)[] CheckedPairs;
    internal object[][] Pages { get; }
    internal IView[] Views { get; }
    internal readonly Dictionary<(IModelDoc2 Model,string Config),List<(string Key,string Value,bool Local,bool Printed)>> ProcessFields=new();
    internal readonly HashSet<IView> UnverifiedDerived=new();
    private readonly Dictionary<IView,DrawingGeometricControls> geometricControls=new();
    internal DrawingGeometricControls Controls(IView v) => geometricControls.TryGetValue(v,out var value)
        ? value : geometricControls[v]=DrawingGeometricControls.FromView(v,page:this);
    // D255 与模型和配置对应的显式加工面，仅在本次自检内共享。
    internal readonly Dictionary<IView,HashSet<string>> FinishFaces=new();
    private readonly IModelDoc2 sheetDocument;
    internal DrawingReadback(IDrawingDoc drawing)
    {
        sheetDocument=drawing as IModelDoc2;
        // 仅在本次静态快照批量取视图；不完整则回到原生单页链。
        var count=drawing.GetSheetCount();
        var pages=(drawing.GetViews() as object[] ?? Array.Empty<object>()).OfType<object[]>().ToArray();
        if(pages.Length==count && pages.All(p=>p.Length!=0 && p.All(v=>v is IView)) &&
            (count!=1 || pages[0].Length==drawing.GetViewCount())) Pages=pages;
        if(Pages==null && count==1)
        {
            var list=new List<object>();
            var seen=new HashSet<IView>();
            for(var view=drawing.GetFirstView() as IView;view!=null;view=view.GetNextView() as IView)
            {
                if(!seen.Add(view)) { list.Clear(); break; }
                list.Add(view);
            }
            if(list.Count>1 && list.Count==drawing.GetViewCount()) Pages=new[]{list.ToArray()};
        }
        Pages ??= (drawing.GetViews() as object[] ?? Array.Empty<object>()).OfType<object[]>().ToArray();
        Views = Pages.SelectMany(page => page.Skip(1).OfType<IView>()).ToArray();
    }

    private ILookup<IView,IView> sectionParents;
    private ILookup<IView,IView> details;
    internal IEnumerable<IView> DetailChildren(IView parent)
    {
        details ??= Views.Where(v=>!UnverifiedDerived.Contains(v) && v.Type==(int)swDrawingViewTypes_e.swDrawingDetailView)
            .ToLookup(v=>v.GetBaseView() as IView);
        return details[parent];
    }
    // HS19 在图页循环前建立一次母图索引，只接受原生剖切关系，不能按 A-A 或图号匹配。
    private readonly Dictionary<IView,IDrSection> verifiedSections = new();
    internal bool TrySection(IView view,out IDrSection cut) => verifiedSections.TryGetValue(view,out cut);

    internal ILookup<IView,IView> SectionParents()
    {
        if (sectionParents != null) return sectionParents;
        var pairs = new List<(IView Source,IView Section)>();
        foreach (var view in Views)
        {
            try
            {
                if (!UnverifiedDerived.Contains(view) && view.GetSection() is IDrSection cut && cut.GetView() is IView source &&
                    ReferenceEquals(view.GetBaseView(),source) && ReferenceEquals(view.ReferencedDocument,source.ReferencedDocument) &&
                    view.ReferencedConfiguration == source.ReferencedConfiguration)
                {
                    pairs.Add((source,view));
                    verifiedSections[view]=cut;
                }
            }
            catch (System.Runtime.InteropServices.COMException ex)
            {
                PluginDiagnosticLog.Record("工程图母图索引",ex.Message);
            }
        }
        return sectionParents=pairs.ToLookup(p=>p.Source,p=>p.Section);
    }

    // D217 比较原生可见文字，不修改字体、精度或数值。仅保留字符串跨越保存边界。
    internal string[] DisplayProof(List<string> findings, bool generating=false)
    {
        var result = new List<string>();
        foreach (var view in Views)
        {
            var name = ViewName(view);
            bool? broken=null;
            foreach (var d in Dimensions(view))
            {
                if (Annotation(d) is not IAnnotation note ||
                    note.Visible == (int)swAnnotationVisibilityState_e.swAnnotationHidden) continue;
                if(Dangling(note))
                {
                    var issue=name+" · Q17 可见尺寸失联，请核对实体引用。";
                    if(generating) throw new DrawingToolException(issue+"本件未提交。");
                    findings.Add(issue);
                    continue;
                }
                var selection = SelectionName(d);
                var id = DrawingAnnotationRules.ReadbackKey(selection,name,out var model) is string key && !model
                    ? key : DrawingAnnotationRules.OrdinateKey(selection);
                if (!FullTexts.TryGetValue(d,out var raw) && d.GetDisplayData() is IDisplayData data)
                    FullTexts[d] = raw = string.Join(" ", Enumerable.Range(0,data.GetTextCount()).Select(data.GetTextAtIndex));
                var text = string.Concat((raw ?? "").Where(c => !char.IsWhiteSpace(c)));
                if(Overridden(d))
                {
                    var native=Value(d);
                    var different=!double.IsNaN(native) && !DrawingDimensioner.EquivalentValue(d.GetOverrideValue(),native);
                    var issue=name+" · RV12 数值覆盖"+(different?"与原生尺寸不同":"待核实")+"「"+id+
                        "」，请核对原生尺寸、模型及显示文字，该标注不抵扣必标项。";
                    if(generating && different) throw new DrawingToolException(issue+"本件未提交。");
                    findings.Add(issue);
                }
                var numeric = d.ShowDimensionValue || Callout(d);
                if(numeric && raw==null)
                {
                    findings.Add(name+" · NU21 待核实 · 尺寸「"+id+"」未取得显示数据，请核对原图文字和符号。");
                    continue;
                }
                if (numeric && !text.Any(char.IsDigit))
                {
                    var issue = name + " · D217 尺寸「" + id + "」没有可核实的数字，请核对文字显示。";
                    if (generating) throw new DrawingToolException(issue + "本件未提交。");
                    findings.Add(issue);
                }
                if (!numeric) continue;
                var kind=Kind(d);
                CheckNumericDisplay(view,d,raw,id,kind,findings,generating);
                if (kind is swDimensionType_e.swLinearDimension or swDimensionType_e.swHorLinearDimension or
                    swDimensionType_e.swVertLinearDimension)
                {
                    if (LengthUnit(d)==(int)swLengthUnit_e.swMM && !(broken??=view.IsBroken()) && !Overridden(d) &&
                        DrawingAnnotationRules.SuspectLinearText(raw,ProjectionSpan(d),Truncated))
                    {
                        // 仅在简单毫米读数与投影不合时读取已核实的关联参数。
                        // 缩短、特殊格式、无确定参数的情况不得按纸面反推设计值。
                        var measured=ProjectionSpan(d);
                        var magnitude=Math.Abs(Value(d));
                        if(magnitude>0 && Math.Abs(magnitude-measured)<=DrawingAnnotationRules.StationTolerance &&
                           DrawingAnnotationRules.SuspectLinearText(raw,magnitude,Truncated) && !Callout(d) &&
                           Attached(note).Any(e=>e is IEdge or IVertex or IFace2 or ISilhouetteEdge))
                        {
                            var error=name+" · Q16 尺寸「"+id+"」显示 "+text+"，与原生尺寸及实际投影均不符。";
                            if(generating) throw new DrawingToolException(error+"本件未提交。");
                            findings.Add(error);
                        }
                        else findings.Add(name+" · D221 尺寸「"+id+"」显示 "+text+"，与按视图比例核对的箭头跨度不符，请核实显示和引用。");
                    }
                }
                // D217 生成的原生坐标组可能在复开后补报方向。名称、读数及组内方向核对后，
                // 按同一纸面方向比较类型，实体基准和站位仍由 D222 独立核对。
                var proofKind = OrdinateDirections.TryGetValue(d,out var direction) ? direction : (int)kind;
                result.Add(name + "|" + id + "|" + proofKind + "|" + text);
            }
        }
        result.Sort(StringComparer.Ordinal);
        return result.ToArray();
    }

    internal IDisplayDimension[] Dimensions(IView view)
    {
        if(printableDimensions.TryGetValue(view,out var onPaper)) return onPaper;
        if(dimensions.TryGetValue(view,out var ds)) return ds;
        ds=DrawingDimensioner.Dimensions(view).ToArray();
        foreach(var d in ds) dimensionViews[d]=view;
        return dimensions[view]=ds;
    }

    internal INote[] Notes(IView view) => printableNotes.TryGetValue(view,out var onPaper)?onPaper:
        notes.TryGetValue(view,out var ns) ? ns :
        notes[view] = (view.GetNotes() as object[] ?? Array.Empty<object>()).OfType<INote>().ToArray();

    internal IAnnotation Annotation(IDisplayDimension d) => annotations.TryGetValue(d,out var a) ? a :
        annotations[d] = d.GetAnnotation() as IAnnotation;

    private readonly Dictionary<IDisplayDimension,bool> callouts=new();
    internal bool Callout(IDisplayDimension d) => callouts.TryGetValue(d,out var value) ? value : callouts[d]=d.IsHoleCallout();
    private readonly Dictionary<IAnnotation,object[]> attachments=new();
    internal object[] Attached(IAnnotation a)=>attachments.TryGetValue(a,out var entities) ? entities :
        attachments[a]=a.GetAttachedEntities3() as object[] ?? Array.Empty<object>();
    private readonly Dictionary<IDisplayDimension,bool> overrides=new();
    internal bool Overridden(IDisplayDimension d)=>overrides.TryGetValue(d,out var value)?value:overrides[d]=d.GetOverride();
    internal double[] Position(IDisplayDimension d)=>Witnesses.TryGetValue(d,out var w)?w.Position:Annotation(d)?.GetPosition() as double[];

    internal bool Dangling(IAnnotation a) => dangling.TryGetValue(a,out var value) ? value :
        dangling[a] = a.IsDangling();

    internal swDimensionType_e Kind(IDisplayDimension d)
    {
        if(OrdinateDirections.TryGetValue(d,out var direction)) return (swDimensionType_e)direction;
        if(types.TryGetValue(d,out var value)) return value;
        var raw=(swDimensionType_e)d.Type2;
        if(raw is swDimensionType_e.swHorOrdinateDimension or swDimensionType_e.swVertOrdinateDimension)
        {
            if(!dimensionViews.TryGetValue(d,out var view)) return raw;
            raw=DrawingDimensioner.OrdinateKind(raw,SwapsOrdinateAxes(view));
        }
        return types[d]=raw;
    }

    private readonly Dictionary<IDisplayDimension,string> suffixes=new();
    internal string Suffix(IDisplayDimension d) => suffixes.TryGetValue(d,out var value) ? value :
        suffixes[d]=d.GetText((int)swDimensionTextParts_e.swDimensionTextSuffix) ?? "";

    internal string Prefix(IDisplayDimension d) => prefixes.TryGetValue(d,out var value) ? value :
        prefixes[d] = d.GetText((int)swDimensionTextParts_e.swDimensionTextPrefix) ?? "";

    internal readonly Dictionary<IDisplayDimension,(double[] First,double[] Last)> ArrowPairs=new();
    internal readonly Dictionary<(IView,IDisplayDimension),double> VerifiedRecessRims=new();
    internal void CaptureSpan(IDisplayDimension d,IDisplayData data,double scale)
    {
        if (Kind(d) is not (swDimensionType_e.swLinearDimension or swDimensionType_e.swHorLinearDimension or
            swDimensionType_e.swVertLinearDimension or swDimensionType_e.swDiameterDimension)) return;
        if(values.ContainsKey(d)) return;
        if(data.GetArrowHeadCount()==2 && data.GetArrowHeadAtIndex2(0) is double[] first &&
            data.GetArrowHeadAtIndex2(1) is double[] last && first.Length>=2 && last.Length>=2)
        {
            ArrowPairs[d]=(first,last);
            values[d]=DrawingAnnotationRules.ArrowSpan(first,last,scale);
        }
        else values[d]=double.NaN;
    }

    // 布局复核不得回到 IDimension。未显示、缺少箭头或缩短的投影，不用于间距推断。
    internal double Span(IDisplayDimension d) => values.TryGetValue(d,out var span) ? span : double.NaN;
    // P06 在常规图面核验前运行，读取图纸上的箭头跨度，绝不为筛选槽宽访问模型尺寸对象。
    internal double ProjectionSpan(IDisplayDimension d)
    {
        if(values.TryGetValue(d,out var span)) return span;
        if(dimensionViews.TryGetValue(d,out var view) && d.GetDisplayData() is IDisplayData data)
            CaptureSpan(d,data,Scale(view));
        return Span(d);
    }
    // D192 仅此复开快照使用。工程图自身 RD...@视图 不能按视图名回查零件特征。
    private readonly Dictionary<IDisplayDimension,string> names=new();
    private readonly Dictionary<IView,string> viewNames=new();
    private readonly Dictionary<(IView,string),IFeature> owners=new();
    internal string SelectionName(IDisplayDimension d) => names.TryGetValue(d,out var n)?n:names[d]=d.GetNameForSelection();
    internal string ViewName(IView view) => viewNames.TryGetValue(view,out var n)?n:viewNames[view]=view.GetName2();
    internal IFeature DisplayOwner(IView view,IDisplayDimension d)
    {
        var parts=SelectionName(d)?.Split('@');
        if(parts==null || parts.Length<3 || string.IsNullOrEmpty(parts[1])) return null;
        var key=(view,parts[1]);
        if(owners.TryGetValue(key,out var source)) return source;
        if(view.ReferencedDocument is not IPartDoc part) return null;
        var feature=part.FeatureByName(parts[1]) as IFeature;
        if(feature!=null) owners[key]=feature;
        return feature;
    }

    // 同一个只读快照内共享参数，保留 requireModel 的来源校验。
    private readonly Dictionary<IDisplayDimension,IDimension> parameters=new();
    private readonly Dictionary<IDisplayDimension,double> modelValues=new();
    private readonly Dictionary<IDisplayDimension,(double Length,double Angle)> chamferReadings=new();
    private IReadOnlyDictionary<(string View,string Model,string Config,string Name),(string References,double Value)> savedValues;
    private IReadOnlyDictionary<(string View,string Model,string Config,string Name),(string Parameter,bool IsReference)> savedModelParameters;
    private IReadOnlyDictionary<(string View,string Model,string Config,string Name),
        (string References,double Length,double Angle)> savedChamfers;
    internal bool IsReopenedDraft { get; private set; }
    internal double SavedDimensionValue(IDisplayDimension dimension) =>
        dimension!=null && dimensionViews.ContainsKey(dimension) ? Value(dimension):double.NaN;
    internal DrawingFeatureEvidence Features { get; private set; }=new();
    internal Dictionary<(string Model,string Config,string Feature),(double Height,double Angle)> ChamferFeatureValues { get; private set; }=new();
    internal readonly HashSet<(string Model,string Config,string Feature)> UnreadChamferFeatures=new();
    private readonly Dictionary<(IModelDoc2 Model,object Entity),string> valueEntities=new();

    // 关闭草稿前只带出可核实的标量和实体标识。复开后重新确认证据，不访问上一份文档的参数对象。
    internal IReadOnlyDictionary<(string View,string Model,string Config,string Name),(string References,double Value)>
        CaptureSavedValues(System.Threading.CancellationToken stop)
    {
        var readings=new Dictionary<(string View,string Model,string Config,string Name),(string References,double Value)>();
        var seen=new HashSet<(string View,string Model,string Config,string Name)>();
        foreach(var pair in modelValues)
        {
            stop.ThrowIfCancellationRequested();
            if(double.IsNaN(pair.Value) || double.IsInfinity(pair.Value) ||
                !TryValueBinding(pair.Key,out var key,out var references)) continue;
            if(seen.Add(key)) readings.Add(key,(references,pair.Value));
            else readings.Remove(key);
        }
        return readings;
    }

    internal void RestoreSavedValues(
        IReadOnlyDictionary<(string View,string Model,string Config,string Name),(string References,double Value)> values,
        Dictionary<(string Model,string Config,string Feature),(double Height,double Angle)> chamfers,
        IReadOnlyDictionary<(string View,string Model,string Config,string Name),(string Parameter,bool IsReference)> modelParameters,
        IReadOnlyDictionary<(string View,string Model,string Config,string Name),(string References,double Length,double Angle)> chamferDimensions,
        DrawingFeatureEvidence features)
    {
        IsReopenedDraft=true;
        Features=features ?? new DrawingFeatureEvidence();
        savedValues=values;
        if(chamfers!=null) ChamferFeatureValues=chamfers;
        savedModelParameters=modelParameters;
        savedChamfers=chamferDimensions;
    }

    // Native chamfer parameters belong to the active draft. Match the reopened dimension to its real edge before using them.
    internal bool TryChamferValues(IDisplayDimension d,out double length,out double angle)
    {
        if(!chamferReadings.TryGetValue(d,out var reading))
        {
            if(!IsReopenedDraft)
            {
                double leg=0,slope=0;
                if(Parameter(d)?.GetSystemChamferValues(ref leg,ref slope)==true &&
                    leg>0 && !double.IsInfinity(leg) && slope>0 && !double.IsInfinity(slope)) reading=(leg,slope);
            }
            else if(savedChamfers!=null && TryValueBinding(d,out var key,out var references) && savedChamfers.TryGetValue(key,out var proof) &&
                string.Equals(references,proof.References,StringComparison.Ordinal)) reading=(proof.Length,proof.Angle);
            else unresolved.Add(d);
            chamferReadings[d]=reading;
        }
        (length,angle)=reading;
        return length>0;
    }

    // 仅在复开的原生 C 标注再次核实同一锥面和显示值后使用。
    internal void SupplyReopenedConeValue(IDisplayDimension d,double length)
    {
        chamferReadings[d]=(length,Math.PI/4);
        unresolved.Remove(d);
    }

    internal IReadOnlyDictionary<(string View,string Model,string Config,string Name),(string References,double Length,double Angle)>
        CaptureSavedChamferValues(System.Threading.CancellationToken stop)
    {
        var captured=new Dictionary<(string View,string Model,string Config,string Name),(string References,double Length,double Angle)>();
        var seen=new HashSet<(string View,string Model,string Config,string Name)>();
        foreach(var d in dimensionViews.Keys)
        {
            stop.ThrowIfCancellationRequested();
            if(Kind(d)!=swDimensionType_e.swChamferDimension || !TryValueBinding(d,out var key,out var references)) continue;
            if(!seen.Add(key)) captured.Remove(key);
            else if(TryChamferValues(d,out var length,out var angle)) captured.Add(key,(references,length,angle));
        }
        return captured;
    }

    private bool TryModelParameterBinding(IDisplayDimension d,out (string View,string Model,string Config,string Name) key)
    {
        key=default;
        if(!dimensionViews.TryGetValue(d,out var view) || Annotation(d) is not IAnnotation a || Dangling(a) ||
            a.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden ||
            view.ReferencedDocument is not IModelDoc2 model || view.ReferencedConfiguration is not {Length:>0} cfg) return false;
        var name=SelectionName(d);
        var viewName=ViewName(view);
        if(DrawingAnnotationRules.ReadbackKey(name,viewName,out var fromModel)==null || !fromModel) return false;
        var path=model.GetPathName();
        if(string.IsNullOrWhiteSpace(path) || !System.IO.Path.IsPathRooted(path)) return false;
        key=(viewName,path.ToUpperInvariant(),cfg,name);
        return true;
    }

    internal IReadOnlyDictionary<(string View,string Model,string Config,string Name),(string Parameter,bool IsReference)>
        CaptureSavedModelParameters(System.Threading.CancellationToken stop)
    {
        var captured=new Dictionary<(string View,string Model,string Config,string Name),(string Parameter,bool IsReference)>();
        var seen=new HashSet<(string View,string Model,string Config,string Name)>();
        foreach(var pair in parameters)
        {
            stop.ThrowIfCancellationRequested();
            if(pair.Value is not IDimension native || !TryModelParameterBinding(pair.Key,out var key)) continue;
            if(seen.Add(key))
            {
                var name=native.FullName;
                if(!string.IsNullOrWhiteSpace(name)) captured.Add(key,(name,native.IsReference()));
            }
            else captured.Remove(key);
        }
        return captured;
    }

    internal string ModelParameterName(IDisplayDimension d,bool requireDriving=false)
    {
        if(!IsReopenedDraft)
        {
            var native=Parameter(d,requireModel:true);
            return native!=null && (!requireDriving || !native.IsReference()) ? native.FullName : null;
        }
        return savedModelParameters!=null && TryModelParameterBinding(d,out var key) && savedModelParameters.TryGetValue(key,out var proof) &&
            (!requireDriving || !proof.IsReference)
            ? proof.Parameter : null;
    }

    internal bool IsDrivingModelParameter(IDisplayDimension d)=>!string.IsNullOrWhiteSpace(ModelParameterName(d,requireDriving:true));

    private bool TryValueBinding(IDisplayDimension d,
        out (string View,string Model,string Config,string Name) key,out string references)
    {
        key=default;
        references=null;
        if(IsOrdinateReadback(d) || Callout(d) || Overridden(d) ||
            !dimensionViews.TryGetValue(d,out var view) || Annotation(d) is not IAnnotation note || Dangling(note) ||
            note.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden ||
            view.ReferencedDocument is not IModelDoc2 owner) return false;
        var configuration=view.ReferencedConfiguration;
        var model=owner.GetPathName();
        var viewName=ViewName(view);
        var name=SelectionName(d);
        if(string.IsNullOrWhiteSpace(model) || !System.IO.Path.IsPathRooted(model) ||
            string.IsNullOrWhiteSpace(configuration) || DrawingAnnotationRules.ReadbackKey(name,viewName,out _)==null) return false;
        var entities=Attached(note);
        if(entities.Length==0 || entities.Length!=note.GetAttachedEntityCount3()) return false;
        var kind=Kind(d);
        string EntityId(object entity)
        {
            if(entity is ISilhouetteEdge && kind!=swDimensionType_e.swChamferDimension) return null;
            if(!valueEntities.TryGetValue((owner,entity),out var id))
            {
                if(entity is ISilhouetteEdge && kind==swDimensionType_e.swChamferDimension &&
                    DrawingDimensioner.ChamferSilhouetteFace(entity) is IFace2 face &&
                    DrawingDimensioner.PersistentEntity(owner,face) is string faceId)
                    id="S:"+faceId;
                else id=DrawingDimensioner.PersistentEntity(owner,entity);
                valueEntities[(owner,entity)]=id;
            }
            return id;
        }
        try
        {
            var ids=entities.Select(EntityId).ToArray();
            if(ids.Any(string.IsNullOrEmpty)) return false;
            Array.Sort(ids,StringComparer.Ordinal);
            references=((int)kind).ToString(System.Globalization.CultureInfo.InvariantCulture)+":"+string.Join(",",ids);
            key=(viewName, model.ToUpperInvariant(), configuration, name);
            return true;
        }
        catch(System.Runtime.InteropServices.COMException error) when(!DrawingAnnotationRules.IsDraftDisconnect(error.ErrorCode))
        {
            PluginDiagnosticLog.Record("工程图读数来源核对",error.Message);
            return false;
        }
    }

    private bool IsOrdinateReadback(IDisplayDimension d)=>Kind(d) is swDimensionType_e.swHorOrdinateDimension or
        swDimensionType_e.swVertOrdinateDimension or swDimensionType_e.swOrdinateDimension;

    // 只缓存本次复开后的标量。SW 2022 中经显示对象 GetDimension2 可直接终止宿主，不能靠 catch 恢复。
    private readonly HashSet<IDisplayDimension> unresolved=new();
    internal IDimension Parameter(IDisplayDimension d,bool requireModel=false)
    {
        if(!dimensionViews.TryGetValue(d,out var view) || Annotation(d) is not IAnnotation a || Dangling(a)) return null;
        var key=DrawingAnnotationRules.ReadbackKey(SelectionName(d),ViewName(view),out var model);
        if(key==null || requireModel && !model) return null;
        if(parameters.TryGetValue(d,out var cached)) return cached;
        var owner=sheetDocument;
        if(model)
        {
            owner=view.ReferencedDocument as IModelDoc2;
            if(string.IsNullOrWhiteSpace(view.ReferencedConfiguration)) return null;
            if(owner is IAssemblyDoc)
                return parameters[d]=DrawingDimensioner.AssemblyParameter(owner,view,d,out var dim)?dim:null;
            if(owner is not IPartDoc || DisplayOwner(view,d) is not IFeature) return null;
        }
        return parameters[d]=owner?.Parameter(key) as IDimension;
    }

    // D222 只取毫米制下完整的单一显示数值，不用计划值代填。
    internal static double ReadOrdinateDisplay(IDisplayDimension d,int units,out string raw)
    {
        raw=null;
        if(units!=(int)swLengthUnit_e.swMM || d.GetDisplayData() is not IDisplayData data) return double.NaN;
        raw=string.Join(" ",Enumerable.Range(0,data.GetTextCount()).Select(data.GetTextAtIndex));
        return DrawingAnnotationRules.OrdinateDisplay(raw);
    }

    internal double Value(IDisplayDimension d)
    {
        if(modelValues.TryGetValue(d,out var value)) return value;
        value=double.NaN;
        try
        {
            if(IsOrdinateReadback(d))
            {
                // D196 读数用于核对已知站位，不反推模型尺寸。跳过 SW2022 不安全的草图参数访问。
                if(LengthUnit(d)==(int)swLengthUnit_e.swMM && !Overridden(d) && Annotation(d) is IAnnotation a && !Dangling(a) &&
                    a.Visible!=(int)swAnnotationVisibilityState_e.swAnnotationHidden)
                {
                    if(FullTexts.TryGetValue(d,out var raw)) value=DrawingAnnotationRules.OrdinateDisplay(raw);
                    else
                    {
                        value=ReadOrdinateDisplay(d,LengthUnit(d),out raw);
                        if(raw!=null) FullTexts[d]=raw;
                    }
                }
            }
            else if(IsReopenedDraft)
            {
                // SW 2022 在原稿关闭并复开后，重新求值可能触发原生访问冲突。
                // 只有本次实际读数及同一实体、模型、配置和尺寸都匹配时才承接数值。
                if(savedValues!=null && TryValueBinding(d,out var key,out var references) && savedValues.TryGetValue(key,out var reading) &&
                    string.Equals(references,reading.References,StringComparison.Ordinal)) value=reading.Value;
            }
            else if(Parameter(d) is IDimension native && dimensionViews.TryGetValue(d,out var view))
            {
                if(DrawingAnnotationRules.ReadbackKey(SelectionName(d),ViewName(view),out var model)!=null && model)
                {
                    if(native.GetSystemValue3((int)swInConfigurationOpts_e.swSpecifyConfiguration,
                        new[]{view.ReferencedConfiguration}) is double[] values && values.Length==1) value=values[0];
                }
                else value=native.SystemValue;
            }
        }
        catch(System.Runtime.InteropServices.COMException error) when(!DrawingAnnotationRules.IsDraftDisconnect(error.ErrorCode))
        {
            PluginDiagnosticLog.Record("工程图参数核对",error.Message);
        }
        if(double.IsNaN(value)) unresolved.Add(d);
        return modelValues[d]=value;
    }

    internal void ReportUnresolved(List<string> findings)
    {
        if(unresolved.Count>0) findings.Add("D158 有 "+unresolved.Count+" 处尺寸未能核实原始参数，请核对模型关联和配置。");
        if(UnreadChamferFeatures.Count>0) findings.Add("C39 有 "+UnreadChamferFeatures.Count+" 项倒角特征缺少本次加工参数凭据，保留同一特征内的核对，请复核跨特征合注。");
    }
}
