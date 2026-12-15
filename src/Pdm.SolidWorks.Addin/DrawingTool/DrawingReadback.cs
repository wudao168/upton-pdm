using System;
using System.Collections.Generic;
using System.Linq;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace Upton.Pdm.SolidWorks.Drawing;

// 每次打开后的单次只读检查独享，关闭图纸后不再引用这些 COM 实体。
internal sealed class DrawingReadback
{
    private readonly Dictionary<IView,IDisplayDimension[]> dimensions = new();
    private readonly Dictionary<IView,INote[]> notes = new();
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
    internal readonly Dictionary<IDisplayDimension,double> FirstAngles=new();
    private readonly Dictionary<IView,double> scales=new();
    internal double Scale(IView v) => scales.TryGetValue(v,out var value) ? value : scales[v]=v.ScaleDecimal;
    internal readonly Dictionary<IDisplayDimension,(int Direction,double Origin)> CheckedOrdinates=new();
    internal readonly Dictionary<IView,int> VerifiedPatterns = new();
    internal readonly List<Action<List<string>>> PendingSections = new();
    internal readonly HashSet<(string Model,string Config,string Feature)> SectionMachining = new();
    internal readonly List<(string Model,string Config,IFace2 Mouth,IFace2 Pilot)> SectionBoreWalls=new();
    internal readonly HashSet<IView> AllIndexed = new();
    internal readonly List<(string View,bool Horizontal,double Offset)> MainPlan=new();
    internal IView VerifiedCoordinates;
    internal (double X,double Y)[] CheckedPairs;
    internal object[][] Pages { get; }
    internal IView[] Views { get; }
    internal DrawingReadback(IDrawingDoc drawing)
    {
        Pages = (drawing.GetViews() as object[] ?? Array.Empty<object>()).OfType<object[]>().ToArray();
        Views = Pages.SelectMany(page => page.Skip(1).OfType<IView>()).ToArray();
    }

    private ILookup<IView,IView> sectionParents;
    private ILookup<IView,IView> details;
    internal IEnumerable<IView> DetailChildren(IView parent)
    {
        details ??= Views.Where(v=>v.Type==(int)swDrawingViewTypes_e.swDrawingDetailView)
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
                if (view.GetSection() is IDrSection cut && cut.GetView() is IView source &&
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

    internal IDisplayDimension[] Dimensions(IView view) =>
        dimensions.TryGetValue(view,out var ds) ? ds : dimensions[view] = DrawingDimensioner.Dimensions(view).ToArray();

    internal INote[] Notes(IView view) => notes.TryGetValue(view,out var ns) ? ns :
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

    internal swDimensionType_e Kind(IDisplayDimension d) => types.TryGetValue(d,out var value) ? value :
        types[d] = (swDimensionType_e)d.Type2;

    private readonly Dictionary<IDisplayDimension,string> suffixes=new();
    internal string Suffix(IDisplayDimension d) => suffixes.TryGetValue(d,out var value) ? value :
        suffixes[d]=d.GetText((int)swDimensionTextParts_e.swDimensionTextSuffix) ?? "";

    internal string Prefix(IDisplayDimension d) => prefixes.TryGetValue(d,out var value) ? value :
        prefixes[d] = d.GetText((int)swDimensionTextParts_e.swDimensionTextPrefix) ?? "";

    internal void CaptureSpan(IDisplayDimension d,IDisplayData data,double scale)
    {
        if (Kind(d) is not (swDimensionType_e.swLinearDimension or swDimensionType_e.swHorLinearDimension or
            swDimensionType_e.swVertLinearDimension or swDimensionType_e.swDiameterDimension)) return;
        values[d]=data.GetArrowHeadCount()==2
            ? DrawingAnnotationRules.ArrowSpan(data.GetArrowHeadAtIndex2(0) as double[],data.GetArrowHeadAtIndex2(1) as double[],scale)
            : double.NaN;
    }

    // 布局复核不得回到 IDimension。未显示、缺少箭头或缩短的投影，不用于间距推断。
    internal double Span(IDisplayDimension d) => values.TryGetValue(d,out var span) ? span : double.NaN;
    private readonly Dictionary<IDisplayDimension,double> modelValues=new();
    // 仅覆盖值、阵列加工等必须核对真实数值的检查按需读取。绝不缓存 IDimension。
    internal double Value(IDisplayDimension d) => modelValues.TryGetValue(d,out var value) ? value :
        modelValues[d] = d.GetDimension2(0)?.SystemValue ?? double.NaN;
}
