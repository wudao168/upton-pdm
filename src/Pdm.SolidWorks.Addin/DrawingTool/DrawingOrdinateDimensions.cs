using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace Upton.Pdm.SolidWorks.Drawing;

internal sealed partial class DrawingDimensioner
{
    private readonly List<(string View, int Direction, double[] Distances, double[] Stations, HashSet<string> Names,double Origin,double Scale)> verifiedOrdinateAxes = new();

    // 同一交换既把请求的纸面方向转为预期原生类型，也把原生类型转回排版和复核用的纸面方向。
    internal static swDimensionType_e OrdinateKind(swDimensionType_e kind,bool swap) => !swap ? kind : kind switch
    {
        swDimensionType_e.swHorOrdinateDimension => swDimensionType_e.swVertOrdinateDimension,
        swDimensionType_e.swVertOrdinateDimension => swDimensionType_e.swHorOrdinateDimension,
        _ => kind
    };

    internal static swDimensionType_e SheetKind(IView view,IDisplayDimension dimension)
    {
        var raw=(swDimensionType_e)dimension.Type2;
        if(raw==swDimensionType_e.swOrdinateDimension)
            return DraftDimensionAccess.Current?.OrdinateAxis(view,dimension)??raw;
        return raw is swDimensionType_e.swHorOrdinateDimension or swDimensionType_e.swVertOrdinateDimension
            ? OrdinateKind(raw,DrawingAnnotationRules.SwapOrdinateAxes(view.Angle)) : raw;
    }

    // 保存的仅为标量，不把原生尺寸对象带入下一次重建或复开。
    private readonly Dictionary<(string View,string Name),double> ordinateByName = new();

    private readonly Dictionary<(string View,string Name),(double Origin,double Target)> ordinateProjection = new();
    private readonly List<(IView View,bool Horizontal,object Datum,HashSet<object> Targets,bool ByView)> rejectedOrdinateRows=new();
    private readonly HashSet<(IView View,bool Horizontal)> ordinateAxesWithoutNativeResult=new();

    private bool OrdinateAxisRejected(IView view,bool horizontal) =>
        ordinateAxesWithoutNativeResult.Contains((view,horizontal)) ||
        rejectedOrdinateRows.Any(r=>Equals(r.View,view) && r.Horizontal==horizontal);

    private bool EndedWithoutOrdinate(IView view,bool horizontal) =>
        ordinateAxesWithoutNativeResult.Contains((view,horizontal));
    private readonly HashSet<(string View,string Name)> verifiedOrdinateSharedReferences=new();
    private readonly Dictionary<(string View,string Name),string> ordinateDatumIds=new();
    private readonly HashSet<(string View,string Name)> selectedOrdinateRows=new();
    private readonly HashSet<(string View,string Name)> projectedOrdinateDatums=new();

    // 只有同排另一站确实返回了相同的附件时，才把零点返回的该附件视为组级引用。
    private static bool RepeatedDatumMember(object[] refs,IEnumerable<object[]> row) =>
        refs.Length==1 && refs[0]!=null && row.Count(r=>r.Length==1 && Equals(r[0],refs[0]))>1;

    // 原生零点有时返回组成员的附件。保留真实零点的持久引用，不能把任意同值读数当作实体证明。
    private bool DatumAttachment(IView view,object[] refs,string id) =>
        !string.IsNullOrEmpty(id) && view.ReferencedDocument is IModelDoc2 model &&
        refs.Length==1 && AttachedId(model,refs[0])==id;
    // SW 可能在不同成员上分别返回 [基准,站位]、[基准] 或 [站位]。
    // 仅从非零站中剔除已经核实的基准对象，不按相近的纸面坐标推断。
    private IEnumerable<object> StationEntities(IView view,object[] refs,string datumId,object datum)
    {
        var model=datumId==null?null:view.ReferencedDocument as IModelDoc2;
        foreach(var entity in refs)
            if(entity!=null && !Equals(entity,datum) &&
                (model==null || AttachedId(model,entity)!=datumId)) yield return entity;
    }

    private static bool StationRail(IDisplayDimension d,int index,double at,double scale) =>
        d.GetDisplayData() is IDisplayData display && DrawingAnnotationRules.RailWitness(
            DisplaySegments(display),index==0,at,scale);
    private readonly HashSet<(IView View,bool Horizontal)> attemptedDenseLocationAxes=new();
    // 关闭草稿前仅保留计划轴的标量，复开后只根据当前图面的真实站位计数。
    private readonly HashSet<(string View,bool Horizontal)> plannedChainAxes=new();

    private object SharedOrdinateEntity(IView view,object[][] attachments)
    {
        // 原生坐标组可能在每个成员上都返回同一个组级附件。只识别真正重复的对象，
        // 不能因为几个不同实体在同一轴上投影相同就将其视为公共附件。
        if(attachments.Length<2 || attachments.Any(a=>a.Length!=1 || a[0]==null)) return null;
        var first=attachments[0][0];
        if(attachments.All(a=>Equals(a[0],first))) return first;
        if(view.ReferencedDocument is not IModelDoc2 model || AttachedId(model,first) is not string key) return null;
        return attachments.All(a=>AttachedId(model,a[0])==key)?first:null;
    }

    private static bool SelectStation(ViewGeometry g,Anchor point,SelectData data,bool append,bool byView)
    {
        data.X=point.X; data.Y=point.Y; data.Z=0;
        return point.Entity switch
        {
            ICenterMark mark=>mark.GetAnnotation() is IAnnotation a && a.Select3(append,data),
            ISketchSegment sketch=>sketch.Select4(append,data),
            IAnnotation annotation=>annotation.Select3(append,data),
            IEntity entity=>byView ? g.View.SelectEntity(entity,append):entity.Select4(append,data),
            _=>false
        };
    }

    private bool MatchesSelectedOrdinate(Anchor anchor,object selected)
    {
        var expected=anchor.Entity is ICenterMark mark ? mark.GetAnnotation() : anchor.Entity;
        if(selected is ICenterMark actual) selected=actual.GetAnnotation();
        return expected!=null && (Equals(expected,selected) ||
            expected is IEntity && selected is IEntity && SameNativeEntity(expected,selected));
    }

    private bool RememberStations(ViewGeometry g, bool horizontal, double origin,
        IEnumerable<IDisplayDimension> added, double[] stations,ISet<string> retained=null,bool verifiedSelection=false,
        object selectedDatum=null,List<double> partialStations=null)
    {
        var view=g.View.GetName2();
        if (g.View.ModelToViewTransform?.ArrayData is not double[] matrix || matrix.Length<13 || !(g.Scale>0))
            throw new DrawingToolException(view+" · 无法核实坐标方向和比例，未提交草稿。");
        var row=stations.Append(origin).ToArray();
        var remaining=new List<double>(row);
        var checkedStations=new List<(string Name,double Reading,double Point,bool? Reference,bool Graphic)>();
        var datumWitness=false;
        var index=horizontal?0:1;
        var offset=matrix[9+index];
        var tolerance=g.Scale*DrawingAnnotationRules.StationTolerance;
        var datumId=verifiedSelection && g.View.ReferencedDocument is IModelDoc2 source
            && selectedDatum!=null ? AttachedId(source,selectedDatum) : null;
        if(retained!=null)
        {
            var ids=retained.Select(k=>ordinateDatumIds.TryGetValue((view,k),out var v)?v:null)
                .Where(v=>!string.IsNullOrEmpty(v)).Distinct().ToArray();
            if(ids.Length>1) return false;
            datumId=ids.SingleOrDefault();
        }
        var selectedOrigin=verifiedSelection && selectedDatum!=null && AttachedStation(selectedDatum,matrix,index,tolerance,g.Bounds) is double picked &&
            Math.Abs(picked-origin)<=tolerance;
        var indirectZero=false;
        var native=added.Select(dim=>(Dim:dim,Refs:(dim.GetAnnotation() as IAnnotation)?.GetAttachedEntities3()
            as object[]??Array.Empty<object>())).ToArray();
        var shared=(verifiedSelection || retained!=null && retained.All(n=>verifiedOrdinateSharedReferences.Contains((view,n)))) &&
            SharedOrdinateEntity(g.View,native.Select(n=>n.Refs).ToArray())!=null;
        foreach(var (dim,refs) in native)
        {
            var value=ReadValue(dim);
            var key=OrdinateIdentity(dim);
            if(string.IsNullOrWhiteSpace(key) || dim.GetOverride()) return false;
            var candidates=remaining.Where(p=>Math.Abs(Math.Abs(p-origin)-Math.Abs(value)*g.Scale)<=tolerance).ToArray();
            var isZero=Math.Abs(value)<=DrawingAnnotationRules.StationTolerance;
            var storedId=datumId ?? (ordinateDatumIds.TryGetValue((view,key),out var id)?id:null);
            var stationRefs=isZero?refs:StationEntities(g.View,refs,storedId,verifiedSelection?selectedDatum:null);
            var positions=shared?Array.Empty<double>():stationRefs.Select(e=>AttachedStation(e,matrix,index,tolerance,g.Bounds))
                .Where(p=>p.HasValue).Select(p=>p.Value).ToArray();
            var tip=OrdinateTip(dim,index,isZero?g.Bounds:default);
            var selected=retained?.Contains(key)==true?selectedOrdinateRows.Contains((view,key)):verifiedSelection;
            var segments=selected && !tip.HasValue && dim.GetDisplayData() is IDisplayData graphics
                ? DisplaySegments(graphics) : Array.Empty<double[]>();
            bool Graphic(double p)=>DrawingAnnotationRules.OrdinateDatumWitness(p,g.Scale,tip) ||
                !tip.HasValue && DrawingAnnotationRules.RailWitness(segments,horizontal,p,g.Scale);
            if(candidates.Length>1)
                candidates=candidates.Where(p=>shared?Graphic(p):
                    OrdinateAttachment(origin,p,g.Scale,positions,row,tip)==true).ToArray();
            var reference=candidates.Length==1 && shared && tip.HasValue && !Graphic(candidates[0])?false:
                candidates.Length==1?OrdinateAttachment(origin,candidates[0],g.Scale,positions,row,tip):false;
            if(selected && candidates.Length==1 && !tip.HasValue)
            {
                if(isZero && reference!=true && (DatumAttachment(g.View,refs,storedId) ||
                    (selectedOrigin || projectedOrdinateDatums.Contains((view,key))) &&
                    (RepeatedDatumMember(refs,native.Select(item=>item.Refs)) || Graphic(origin) && reference!=false)))
                {
                    indirectZero=true;
                    reference=true;
                }
                else if(!reference.HasValue && Graphic(candidates[0])) reference=true;
            }
            if(isZero && reference!=true && candidates.Length==1)
                datumWitness=DrawingAnnotationRules.OrdinateDatumWitness(origin,g.Scale,tip);
            if(candidates.Length!=1 || reference==false && !(isZero && datumWitness))
            {
                PluginDiagnosticLog.Record("D222 原生坐标拒收",view+" · "+key+" · 读数 "+Millimetres(value)+
                    " · 预定站 "+string.Join("/",candidates.Select(Millimetres))+" · 纸面引用 "+
                    string.Join("/",positions.Select(Millimetres))+" · 箭尖 "+(tip.HasValue?Millimetres(tip.Value):"无"));
                return false;
            }
            var point=candidates[0];
            remaining.Remove(point);
            var measured=Math.Abs(point-origin)/g.Scale;
            var reading=value<0?-measured:measured;
            if(ordinateByName.TryGetValue((view,key),out var old) &&
                (retained?.Contains(key)!=true || !DrawingAnnotationRules.SameStationReading(old,reading) ||
                 Math.Abs(ordinateProjection[(view,key)].Target-(point-offset)/g.Scale)>DrawingAnnotationRules.StationTolerance))
                return false;
            checkedStations.Add((key,reading,point,reference,selected && Graphic(point)));
        }
        // 允许缺站，不允许缺零点或以等值反向站代替。完整组和部分组沿用同一实体校验。
        if(partialStations==null && remaining.Count!=0 || remaining.Contains(origin) || datumWitness && !checkedStations.Any(s=>s.Reference==true &&
            Math.Abs(s.Point-origin)>tolerance)) return false;
        // 公共附件仅在明确的原生选择、逐站唯一配对及独立图面证据同时成立时承接。
        // 零点缺图形时至少两个不同站位必须能反向核定同一零位。
        if(shared && (checkedStations.Count(s=>s.Graphic)<2 ||
            !checkedStations.Any(s=>s.Graphic && Math.Abs(s.Point-origin)>tolerance))) return false;
        // 零点缺箭头时，两个不同非零站各自的直接实体投影也能反证已选零位。
        // 公共附件仍要求独立图面凭据，不能用相同的组级引用证明多个站位。
        if(indirectZero && checkedStations.Count(s=>(s.Graphic || selectedOrigin && !shared) && s.Reference==true &&
            Math.Abs(s.Point-origin)>tolerance)<2) return false;
        if(partialStations!=null)
        {
            var accepted=stations.Where(p=>!remaining.Contains(p)).ToArray();
            if(accepted.Length==0 || accepted.Length+1!=checkedStations.Count ||
                checkedStations.Any(s=>s.Reference!=true && !s.Graphic && !shared &&
                    !(datumWitness && Math.Abs(s.Point-origin)<=tolerance))) return false;
            partialStations.AddRange(accepted);
        }
        foreach(var station in checkedStations)
        {
            if(DraftDimensionAccess.Current is DraftDimensionAccess draft)
                draft.OrdinateAxes[(g.View,station.Name)]=horizontal?swDimensionType_e.swHorOrdinateDimension:
                    swDimensionType_e.swVertOrdinateDimension;
            ordinateByName[(view,station.Name)] = station.Reading;
            ordinateProjection[(view,station.Name)]=((origin-offset)/g.Scale,(station.Point-offset)/g.Scale);
            if(shared) verifiedOrdinateSharedReferences.Add((view,station.Name));
            if(verifiedSelection && retained?.Contains(station.Name)!=true) selectedOrdinateRows.Add((view,station.Name));
            if(selectedOrigin && Math.Abs(station.Point-origin)<=tolerance) projectedOrdinateDatums.Add((view,station.Name));
            if(datumId!=null) ordinateDatumIds[(view,station.Name)]=datumId;
        }
        if(shared) PluginDiagnosticLog.Record("D222 坐标组共用附件",view+" · "+(horizontal?"X":"Y")+" · "+
            checkedStations.Count+" 个原生读数完成实体计划及图面交叉核对。");
        return true;
    }

    // 只记已核实选择的实际圆边。跨重建使用模型坐标，不保留 COM 对象或图纸绝对位置。
    private readonly Dictionary<(string View,string Name),double[]> stationOpenings=new();
    private void CaptureStationOpenings(ViewGeometry g,bool h,IEnumerable<string> keys,IEnumerable<Anchor> targets)
    {
        var picks=targets.Where(p=>p.Entity is IEdge && p.Axis is {Length:>=7} && p.Diameter>0).ToArray();
        if(picks.Length==0 || g.View.ModelToViewTransform?.ArrayData is not double[] {Length:>=13} matrix) return;
        var view=g.View.GetName2();
        foreach(var key in keys)
        {
            if(!ordinateProjection.TryGetValue((view,key),out var projected)) continue;
            var at=projected.Target*g.Scale+matrix[h?9:10];
            var actual=picks.Where(p=>DrawingAnnotationRules.DatumStation(Coordinate(p,h),at,g.Scale)).Take(2).ToArray();
            if(actual.Length==1) stationOpenings[(view,key)]=actual[0].Axis.ToArray();
        }
    }

    // 初次建排和 EditOrdinate 都可能只返回部分读数。与原组逐项核对后再更新记录。
    private bool CapturePartialRow(ViewGeometry g,bool h,double zero,int kind,IDisplayDimension[] dimensions,
        double[] requested,out double[] accepted,ISet<string> retained=null,bool selected=false,object datum=null)
    {
        accepted=Array.Empty<double>();
        if(dimensions.Length<2 || dimensions.Length>requested.Length+1 ||
            dimensions.Any(d=>d.Type2!=kind && d.Type2!=(int)swDimensionType_e.swOrdinateDimension ||
                d.GetAnnotation() is not IAnnotation a || a.IsDangling() ||
                a.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden)) return false;
        var stations=new List<double>();
        if(!RememberStations(g,h,zero,dimensions,requested,retained,selected,datum,stations)) return false;
        accepted=stations.ToArray();
        PluginDiagnosticLog.Record("坐标链保留有效站",g.View.GetName2()+" · "+(h?"X":"Y")+
            " · 已核实 "+accepted.Length+"/"+requested.Length+"，仅补缺站。");
        return true;
    }

    // 只防止重复插入。这里不授予覆盖资格，不据此撤其它尺寸，也不把待核站计入完整率。
    private readonly Dictionary<(IView View,bool H),List<(double At,double Zero)>> retainedWitnesses=new();
    private bool AlreadyDrawn(ViewGeometry g,bool h,double origin,double at) =>
        retainedWitnesses.TryGetValue((g.View,h),out var list) && list.Any(p=>
            DrawingAnnotationRules.DatumStation(p.Zero,origin,g.Scale) &&
            DrawingAnnotationRules.DatumStation(p.At,at,g.Scale));

    private void RetainUnresolvedRow(ViewGeometry g,bool h,IEnumerable<IDisplayDimension> added,double origin,double[] requested)
    {
        ordinateAxesWithoutNativeResult.Add((g.View,h));
        foreach(var dim in added)
        {
            var note=dim.GetAnnotation() as IAnnotation;
            if(note==null) continue;
            if(note.IsDangling()) { HideDimension(dim); continue; }
            var reading=ReadValue(dim);
            if(note.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden || dim.GetOverride() ||
                double.IsNaN(reading) || double.IsInfinity(reading) || Math.Abs(reading)<=DrawingAnnotationRules.StationTolerance ||
                OrdinateTip(dim,h?0:1) is not double tip ||
                !requested.Any(p=>DrawingAnnotationRules.DatumStation(tip,p,g.Scale))) continue;
            if(!DrawingAnnotationRules.StationMatches(tip,origin,reading,g.Scale))
            {
                if(!requested.Any(p=>DrawingAnnotationRules.StationMatches(p,origin,reading,g.Scale))) HideDimension(dim);
                continue;
            }
            if(!retainedWitnesses.TryGetValue((g.View,h),out var list))
                retainedWitnesses[(g.View,h)]=list=new();
            list.Add((tip,origin));
        }
        PluginDiagnosticLog.Record("原生坐标待核",g.View.GetName2()+" · "+(h?"X":"Y")+
            " · 保留未证实有误的读数，不重建整排，请核对零点和站位引用。");
    }

    private static double? OrdinateTip(IDisplayDimension dimension,int index,DrawingBounds originView=default)
    {
        if(dimension.Jogged || dimension.GetDisplayData() is not IDisplayData data) return null;
        if(data.GetArrowHeadCount()==1 && data.GetArrowHeadAtIndex2(0) is double[] arrow && arrow.Length>index)
            return arrow[index];
        if(!originView.Valid || dimension.GetAnnotation() is not IAnnotation label ||
            label.GetPosition() is not double[] text || text.Length<2) return null;
        var low=index==0?originView.Bottom:originView.Left;
        var high=index==0?originView.Top:originView.Right;
        return DrawingAnnotationRules.OrdinateZeroWitness(DisplaySegments(data),index,low,high,text[1-index],Offset);
    }

    private static bool? OrdinateAttachment(double zero,double target,double scale,double[] positions,double[] row,double? tip)
    {
        var tolerance=scale*DrawingAnnotationRules.StationTolerance;
        var origin=Math.Abs(target-zero)<=tolerance;
        var proof=DrawingAnnotationRules.OrdinateReference(zero,target,scale,positions,row,origin?tip:null);
        return proof==true && !origin && tip.HasValue && Math.Abs(tip.Value-target)>tolerance ? false : proof;
    }

    internal bool HasOrdinateRows => verifiedOrdinateAxes.Count != 0;

    private static double? AttachedStation(object entity,double[] matrix,int index,double tolerance,DrawingBounds box)
    {
        double? At(IVertex point)
        {
            if (!box.Valid || point.GetPoint() is not double[] raw) return null;
            // 与生成阶段使用相同的顶点判定。纸面顶点再次变换会整体偏移。
            return DrawingAnnotationRules.VisibleVertex(raw,DrawingAnnotationRules.ProjectPoint(raw,matrix),
                box.Left,box.Bottom,box.Right,box.Top)?[index];
        }
        if(entity is IVertex vertex) return At(vertex);
        var mark=entity as ICenterMark ?? (entity as IAnnotation)?.GetSpecificAnnotation() as ICenterMark;
        if(mark!=null && mark.GroupCount==1 && UsableMark(mark) &&
            mark.GetAnnotation() is IAnnotation label && label.GetAttachedEntities3() is object[] refs)
        {
            var rim=refs.OfType<IEdge>().Select(edge=>edge.GetCurve()).OfType<ICurve>()
                .Where(c=>c.IsCircle()).Select(c=>c.CircleParams as double[]).OfType<double[]>()
                .Select(circle=>DrawingAnnotationRules.ProjectPoint(circle,matrix)).OfType<double[]>().Take(2).ToArray();
            if(rim.Length==1 && mark.GetPosition(0) is double[] raw && raw.Length>=2 &&
                (AtCenter(raw) || AtCenter(DrawingAnnotationRules.ProjectPoint(raw,matrix))))
                return rim[0][index];
            bool AtCenter(double[] p)=>p?.Length>=2 && Math.Abs(p[0]-rim[0][0])<=tolerance &&
                Math.Abs(p[1]-rim[0][1])<=tolerance;
        }
        if (entity is not IEdge edge || edge.GetCurve() is not ICurve curve) return null;
        if (curve.IsCircle() && curve.CircleParams is double[] center)
            return DrawingAnnotationRules.ProjectPoint(center,matrix)?[index];
        if (!curve.IsLine() || edge.GetStartVertex() is not IVertex first || edge.GetEndVertex() is not IVertex last)
            return null;
        var a=At(first);
        var b=At(last);
        return a.HasValue && b.HasValue && Math.Abs(a.Value-b.Value)<=tolerance ? a : null;
    }

    internal void VerifyOrdinateAxes(DrawingReadback drawing,string phase,List<string> findings)
    {
        if (verifiedOrdinateAxes.Count == 0 && plannedChainAxes.Count==0) return;
        var views = drawing.Views.ToLookup(view => view.GetName2());
        foreach (var axes in verifiedOrdinateAxes.GroupBy(axis=>axis.View))
        {
            bool Verify(IView view)
            {
                var swap=drawing.SwapsOrdinateAxes(view);
                var actual=drawing.Dimensions(view).Where(d=>IsOrdinateType(drawing.Kind(d)))
                    .Select(d=>(Dimension:d,Name:OrdinateIdentity(d,drawing))).ToArray();
                // 单站缺失或读回不完整不连带否定其它排。已证实的失联、错值仍交由原安全处理。
                var byName=actual.ToLookup(x=>x.Name);
                foreach(var axis in axes)
                foreach(var key in axis.Names)
                {
                    var matches=byName[key].ToArray();
                    if(matches.Length!=1 || !ordinateByName.TryGetValue((axis.View,key),out var expected)) continue;
                    var item=matches[0].Dimension;
                    if(drawing.Annotation(item) is not IAnnotation note) continue;
                    if(drawing.Dangling(note))
                        throw new DrawingToolException(phase+" · "+axis.View+" 的坐标 "+key+" 已失联。");
                    var value=drawing.Value(item);
                    if(!double.IsNaN(value) && !double.IsInfinity(value) &&
                        !DrawingAnnotationRules.SameStationReading(expected,value))
                        throw new DrawingToolException(phase+" · "+axis.View+" 的坐标 "+key+" 实测值已改变。");
                }
                var checkedRows=axes.Where(axis=>axis.Stations.Length==axis.Distances.Length &&
                    axis.Stations.Select((station,i)=>DrawingAnnotationRules.StationMatches(station,axis.Origin,
                        axis.Distances[i],axis.Scale)).All(s=>s) &&
                    axis.Names.All(key=>byName[key].Count()==1 &&
                        ordinateByName.TryGetValue((axis.View,key),out var expected) &&
                        DrawingAnnotationRules.SameStationReading(expected,drawing.Value(byName[key].Single().Dimension))) &&
                    OrdinateValuesMatch(axis.Names.Select(key=>byName[key].Single().Dimension).ToArray(),
                        (int)OrdinateKind((swDimensionType_e)axis.Direction,swap),axis.Distances,drawing)).ToArray();
                var ok=checkedRows.Length==axes.Count() && drawing.Scale(view)>0;
                if(checkedRows.Length>0 && drawing.Scale(view)>0)
                {
                    var matrix=view.ModelToViewTransform?.ArrayData as double[];
                    if (matrix==null || matrix.Length<13) return false;
                    var scale=drawing.Scale(view);
                    var part=view.ReferencedDocument is IPartDoc;
                    var box=DrawingBounds.Read(view);
                    var tolerance=scale*DrawingAnnotationRules.StationTolerance;
                    int uncertain=0;
                    var members=byName;
                    var cache=new Dictionary<(object Entity,int Index),double?>();
                    double? Station(object e,int index)
                    {
                        if(e==null) return null;
                        if(cache.TryGetValue((e,index),out var found)) return found;
                        return cache[(e,index)]=AttachedStation(e,matrix,index,tolerance,box);
                    }
                    foreach(var axis in checkedRows)
                    {
                        var index=axis.Direction==(int)swDimensionType_e.swHorOrdinateDimension?0:1;
                        var offset=matrix[9+index];
                        var row=axis.Names.Select(name=>ordinateProjection[(axis.View,name)].Target*scale+offset).ToArray();
                        var stored=axis.Names.Select(name=>(Name:name,Dim:members[name].Single().Dimension)).ToArray();
                        var attachments=stored.Select(item=>drawing.Annotation(item.Dim) is IAnnotation note
                            ? drawing.Attached(note)??Array.Empty<object>():Array.Empty<object>()).ToArray();
                        var shared=axis.Names.All(n=>verifiedOrdinateSharedReferences.Contains((axis.View,n))) &&
                            SharedOrdinateEntity(view,attachments)!=null;
                        var proof=new List<(string Name,IDisplayDimension Dim,double Zero,double Target,double[] Positions,double? Tip,bool? Reference,bool Graphic,bool Indirect)>();
                        for(int i=0;i<stored.Length;i++)
                        {
                            var (name,dim)=stored[i];
                            var pair=ordinateProjection[(axis.View,name)];
                            var zero=pair.Origin*scale+offset;
                            var target=pair.Target*scale+offset;
                var stationRefs=Math.Abs(target-zero)>tolerance && ordinateDatumIds.TryGetValue((axis.View,name),out var datumKey)
                    ? StationEntities(view,attachments[i],datumKey,null) : attachments[i];
                var positions=part && !shared ? stationRefs.Select(e=>Station(e,index))
                    .Where(x=>x.HasValue).Select(x=>x.Value).ToArray() : Array.Empty<double>();
                            var tip=OrdinateTip(dim,index,Math.Abs(target-zero)<=tolerance?box:default);
                            // 保存后的名称、比例、方向、读数及公共附件已重新读取。发生错引仍由可见箭尖拦截。
                            var selected=selectedOrdinateRows.Contains((axis.View,name));
                            var graphic=selected && (tip.HasValue?Math.Abs(tip.Value-target)<=tolerance:
                                StationRail(dim,index,target,scale));
                            var reference=shared?(tip.HasValue && !graphic ? false : graphic ? true : (bool?)null):
                                OrdinateAttachment(zero,target,scale,positions,row,tip);
                            var indirect=reference!=true && selected && !tip.HasValue && Math.Abs(target-zero)<=tolerance &&
                                (ordinateDatumIds.TryGetValue((axis.View,name),out var id) && DatumAttachment(view,attachments[i],id) ||
                                projectedOrdinateDatums.Contains((axis.View,name)) &&
                                (RepeatedDatumMember(attachments[i],attachments) || graphic && reference!=false));
                            if(indirect) reference=null;
                            else if(!reference.HasValue && graphic) reference=true;
                            proof.Add((name,dim,zero,target,positions,tip,reference,graphic,indirect));
                        }
                        var membersVerified=proof.Any(p=>p.Reference==true && Math.Abs(p.Target-p.Zero)>tolerance);
                        var rowVerified=shared && membersVerified && proof.Count(p=>p.Graphic)>=2;
                    var anchored=proof.Count(p=>(p.Graphic || !shared && p.Positions.Any(x=>Math.Abs(x-p.Target)<=tolerance)) &&
                        p.Reference==true && Math.Abs(p.Target-p.Zero)>tolerance)>=2;
                        foreach(var (name,dim,zero,target,positions,tip,attached,_,indirect) in proof)
                        {
                            var reference=membersVerified && Math.Abs(target-zero)<=tolerance &&
                                DrawingAnnotationRules.OrdinateDatumWitness(zero,scale,tip)?true:attached;
                            if(indirect) reference=anchored?true:null;
                            else if(rowVerified && !reference.HasValue) reference=true;
                            var coverageName=axis.View+" · DC08 "+(index==0?"X ":"Y ")+name+" · "+Millimetres((target-zero)/scale);
                            drawing.OrdinateCoverageNames[dim]=coverageName;
                            drawing.Coverage.Set(coverageName,reference);
                            drawing.OrdinateDirections[dim]=axis.Direction;
                            if(reference!=true)
                            {
                                PluginDiagnosticLog.Record("D222 坐标引用",phase+" · "+axis.View+" · "+name+
                                    (index==0?" X":" Y")+" · 零位 "+Millimetres(zero)+" · 目标 "+Millimetres(target)+
                                    " · 纸面引用 "+string.Join("/",positions.Select(Millimetres))+" · 零点箭尖 "+
                                    (tip.HasValue?Millimetres(tip.Value):"无")+" · 比例 "+scale+" · "+(reference==false?"冲突":"待核实"));
                                if(reference==false)
                                    throw new DrawingToolException(phase+" · "+axis.View+" 的坐标 "+name+" 与实际引用位置不符，本件未提交。");
                                uncertain++;
                                continue;
                            }
                            drawing.CheckedOrdinates[dim]=(axis.Direction,zero,target);
                            if(stationOpenings.TryGetValue((axis.View,name),out var rim)) drawing.StationOpenings[dim]=rim;
                        }
                    }
                    if(uncertain>0) findings.Add(axes.Key+" · D215 有 "+uncertain+" 个坐标站的实体位置未能独立核实，请复核基准和对应孔边。");
                }
                if (!ok)
                    PluginDiagnosticLog.Record("工程图复开坐标",view.GetName2()+" · "+string.Join("；",axes.Select(axis=>
                        axis.Direction+" 目标 "+string.Join("/",axis.Distances.Select(Millimetres))+" · "+string.Join("/",axis.Names)))+
                        " · 实际 "+string.Join("/",actual.Select(d=>d.Name+"="+d.Dimension.Type2+"="+
                            (drawing.Annotation(d.Dimension) is IAnnotation a && !drawing.Dangling(a) ? Millimetres(drawing.Value(d.Dimension)) : "失联"))));
                return ok;
            }
            if (views[axes.Key].Count()!=1 || !Verify(views[axes.Key].Single()))
                findings.Add(phase+" · "+axes.Key+" · D216 坐标组未能完整回读，保留已有标注，请核对零点、缺站和线性补标。");
        }
        foreach(var (name,h) in plannedChainAxes)
        {
            var kind=(int)(h?swDimensionType_e.swHorOrdinateDimension:swDimensionType_e.swVertOrdinateDimension);
            var count=views[name].SelectMany(v=>drawing.Dimensions(v)).Count(d=>
                drawing.CheckedOrdinates.TryGetValue(d,out var point) && point.Direction==kind &&
                Math.Abs(drawing.Value(d))>DrawingAnnotationRules.StationTolerance);
            var prefix=phase+" · "+name+" · "+(h?"X":"Y");
            PluginDiagnosticLog.Record("双向坐标链复核",prefix+" · 已核非零站 "+count);
            if(count==0) findings.Add(prefix+" 向未核到原生坐标站，请核对该向的实际定位和线性补标。");
        }
    }

    private static bool OrdinateValuesMatch(IDisplayDimension[] dimensions, int nativeDirection, double[] distances,DrawingReadback saved=null)
    {
        bool Attached(IDisplayDimension d)=>saved==null ? d.GetAnnotation() is IAnnotation a && !a.IsDangling()
            : saved.Annotation(d) is IAnnotation b && !saved.Dangling(b);
        double Value(IDisplayDimension d)=>saved==null ? ReadValue(d) : saved.Value(d);
        if (dimensions.Length!=distances.Length+1) return false;
        foreach(var dim in dimensions)
        {
            var raw=dim.Type2;
            if ((raw!=nativeDirection && raw!=(int)swDimensionType_e.swOrdinateDimension) || !Attached(dim)) return false;
        }
        return DrawingAnnotationRules.OrdinateRowMatches(dimensions.Select(Value).ToArray(),distances,EquivalentValue);
    }

    // D222 坐标可能没有可读草图参数，使用与复开相同的视图内标识。
    internal static string OrdinateIdentity(IDisplayDimension d,DrawingReadback saved=null)
    {
        try
        {
            var selection=DrawingAnnotationRules.OrdinateKey(saved==null?d.GetNameForSelection():saved.SelectionName(d));
            if(!string.IsNullOrWhiteSpace(selection)) return selection;
        }
        catch(COMException error) when(!DrawingAnnotationRules.IsDraftDisconnect(error.ErrorCode))
        { PluginDiagnosticLog.Record("坐标标识",error.Message); }
        var annotation=saved==null?d.GetAnnotation() as IAnnotation:saved.Annotation(d);
        var local=annotation?.GetName();
        return string.IsNullOrWhiteSpace(local)?"":"#"+local;
    }

    private static bool IsOrdinate(IDisplayDimension value) => IsOrdinateType((swDimensionType_e)value.Type2);
    private static bool IsOrdinateType(swDimensionType_e kind) => kind is
        swDimensionType_e.swHorOrdinateDimension or swDimensionType_e.swVertOrdinateDimension or swDimensionType_e.swOrdinateDimension;

    private static bool ProtectedDesignDimension(IDisplayDimension value)
    {
        if (value.ShowParenthesis || value.IsLinked || DrawingInspection.Protected(value)) return true;
        var native=DimensionParameter(value);
        if (native==null || native.IsDesignTableDimension()) return true;
        var name=native.Name;
        return DrawingAnnotationRules.PreserveChainControl(name);
    }

    // R04. 直接解析当前配置的明确指定，绝不以包围框、排列规律或模型原点充当加工零点。
    // D67 与 D130 使用相同的真实基准、同站合并、可用侧和避让成本。手选不受自动阈值影响。
    private bool DenseLocationSide(ViewGeometry g,Anchor[] holes,Anchor? fallback=null)
    {
        if(!(g.Scale>0) || holes.Length<2) return false;
        if(HoleAnnotationMode=="尺寸链") return true;
        if(!DrawingAnnotationRules.PreferChain(holes.Length)) return false;
        var peak=MaximumHoleRail(g,holes,fallback,linear:true);
        var linked=DrawingAnnotationRules.PreferChain(peak);
        TraceTable($"D67 {g.View.GetName2()} · 待排孔 {holes.Length} · 单侧有效非零定位最多 {peak} 站 · 联动 {linked}");
        return linked;
    }

    private bool UseOrdinateLocation(ViewGeometry geometry, Anchor[] holes, List<string> findings)
    {
        if (holes.Length == 0) return false;
        var requested=DesignOrigin(geometry);
        if(requested is Anchor invalid && invalid.Entity==null)
        {
            var note=geometry.View.GetName2()+InvalidOrigin;
            if(!findings.Contains(note)) findings.Add(note);
            return true;
        }
        var existing=geometry.Imported.Where(item=>item.Type is swDimensionType_e.swHorOrdinateDimension
            or swDimensionType_e.swVertOrdinateDimension or swDimensionType_e.swOrdinateDimension).ToArray();
        if (existing.Length>0)
        {
            geometry.LinkedLocations=DenseLocationSide(geometry,holes,FindMainCircle(geometry) ?? CornerDatum(geometry)) ||
                DrawingAnnotationRules.LocationGroup(EffectiveRailSize(geometry,existing.Select(d=>d.Dimension)));
            // 已有一组坐标并不代表其余孔已经定位，只登记能读回实际孔口引用的站位。
            foreach(var h in new[]{true,false})
            {
                if(LocationOrigin(geometry,h,FindMainCircle(geometry) ?? CornerDatum(geometry)) is not Anchor known) continue;
                ConfirmedStations(geometry,holes,h,Coordinate(known,h),
                    existing.Select(d=>d.Dimension).ToArray(),Array.Empty<LinearSpan>(),
                    hole=>geometry.Located.Add((h,StationKey(geometry,hole,h))));
            }
            if(holes.All(p=>AxisLocated(geometry,p,true) && AxisLocated(geometry,p,false))) return true;
            return false;
        }
        if(requested is not Anchor datum) return false;
        try
        {
            var actual = holes.Where(geometry.InternalCircle).ToArray();
            if (actual.Length == 0) return false;
            geometry.LinkedLocations=DenseLocationSide(geometry,actual,datum);
            foreach (var horizontal in new[] { true, false })
            {
                if(actual.All(h=>AxisLocated(geometry,h,horizontal))) continue;
                var pending=PendingStations(geometry,actual,horizontal,datum);
                if(pending.Length==0) continue;
                if(QueueLocations(geometry,pending,datum,horizontal,findings)) continue;
                if (CommonStation(geometry.View,horizontal) is double known &&
                    Math.Abs(known-Coordinate(datum,horizontal))>geometry.Scale*DrawingAnnotationRules.StationTolerance)
                {
                    findings.Add(geometry.View.GetName2()+" · HS01 指定零点与同一模型方向的其他视图不同，请核对公共基准。");
                    continue;
                }
                var ok=AddHoleChain(geometry,pending,datum,horizontal,out var complete,findings)
                    ? complete : AddLocations(geometry,pending,datum,horizontal,findings:findings,verifyHole:true);
                if(ok)
                    RememberStation(geometry.View,horizontal,Coordinate(datum,horizontal));
                else findings.Add(geometry.View.GetName2() + " · R04 " + (horizontal ? "水平" : "垂直") + "坐标未全部关联到指定零点和孔心。");
            }
            return true;
        }
        catch (COMException error)
        {
            RecordNativeAnnotation("坐标标注", geometry.View, error);
            findings.Add(geometry.View.GetName2() + " · R04 公共基准或原生坐标尺寸需核对。");
            return true;
        }
    }

    private Anchor FindDatumVertex(ViewGeometry geometry, IVertex modelVertex)
    {
        if (modelVertex.GetPoint() is not double[] modelPoint) return default;
        // 模型实体与工程图的绘图组件可能使用不同的 COM 包装。由同一配置实体的三维坐标核对可见顶点。
        bool SameVertex(IVertex v) => v != null && (ReferenceEquals(v,modelVertex) ||
            v.GetPoint() is double[] p && p.Length == 3 && Enumerable.Range(0,3).All(i => Math.Abs(p[i]-modelPoint[i]) < 1e-8));
        var match = geometry.Vertices.FirstOrDefault(item => item.Entity is IVertex v && SameVertex(v));
        if (match.Entity != null) return match;
        foreach (var line in geometry.Lines)
        {
            if (line.Entity is not IEdge edge) continue;
            if (edge.GetStartVertex() is IVertex start && SameVertex(start)) return new Anchor(start, line.Start[0], line.Start[1]);
            if (edge.GetEndVertex() is IVertex end && SameVertex(end)) return new Anchor(end, line.End[0], line.End[1]);
        }
        var projected = Project(modelPoint, null, geometry.View.ModelToViewTransform);
        if (projected == null || !geometry.Bounds.Contains(projected[0], projected[1])) return default;
        // 仍选择原顶点在此视图的原生对应实体。投影重合时也不改选前方不同的实体。
        var corresponding = geometry.View.GetCorrespondingEntity(modelVertex) as IVertex;
        return new Anchor(corresponding ?? modelVertex, projected[0], projected[1]);
    }

    // D206 在首轮选取里加入真实外缘，避免在密集链上再进入原生交互编辑。
    private Anchor? OverallChainStation(ViewGeometry g, Anchor datum, Anchor[] stations, bool h, int side)
    {
        if (!g.LinkedLocations || !(g.Scale>0) || Auxiliary(g.View) || g.View.IsBroken() || g.View.IsCropped() ||
            g.View.GetSection()!=null || g.View.GetDetail()!=null ||
            !projectionBodies.TryGetValue(g.View,out var body) || !body.Valid) return null;
        var origin=Coordinate(datum,h);
        var low=h?body.Left:body.Bottom;
        var high=h?body.Right:body.Top;
        var tolerance=DrawingAnnotationRules.StationTolerance*g.Scale;
        if (DrawingAnnotationRules.OverallChainEnd(low,high,origin,tolerance) is not double end ||
            stations.Any(s=>Math.Abs(Coordinate(s,h)-end)<=tolerance) ||
            CommonStation(g.View,h) is double shared && Math.Abs(shared-origin)>tolerance) return null;
        var kind=(int)(h?swDimensionType_e.swHorOrdinateDimension:swDimensionType_e.swVertOrdinateDimension);
        var view=g.View.GetName2();
        if (verifiedOrdinateAxes.Any(a=>a.View==view && a.Direction==kind &&
            (Math.Abs(a.Origin-origin)>tolerance || a.Stations.Any(x=>Math.Abs(x-end)<=tolerance)))) return null;
        // 外缘来自模型，普通总尺寸可能尚未创建。已有独立控制的总尺寸不重复入链。
        if (SeparateBodies(g.View) || ReadLinearSpans(g.View).Any(s=>s.Horizontal==h &&
            DrawingAnnotationRules.SameLinearExtent(s.Start,s.End,low,high,tolerance) &&
            (ChainControl(s) || ModelControl(g.View,s.Dimension)))) return null;
        var target=ProfileStation(g,h,end,side>0);
        if(target is Anchor edge && edge.Entity is IVertex && Math.Abs(Coordinate(edge,h)-end)<=tolerance)
            return edge;
        var axis=h?0:1;
        var wall=g.Lines.Where(l=>l.Entity is IEdge && DrawingAnnotationRules.DatumEdge(
            l.Start[axis],l.End[axis],end,l.Length,g.Scale)).OrderByDescending(l=>l.Length).FirstOrDefault();
        return wall.Entity is IEdge?new Anchor(wall.Entity,wall.Start[0],wall.Start[1]):null;
    }

    private bool RailFits(ViewGeometry g,bool horizontal,double low,double high,double position)
    {
        var area=horizontal?new DrawingBounds(low-Offset,position-Offset,high+Offset,position+Offset):
            new DrawingBounds(position-Offset,low-Offset,position+Offset,high+Offset);
        var peers=g.Neighbours??=SheetModelViews((IDrawingDoc)document).Where(v=>!Equals(v,g.View))
            .Select(DrawingBounds.Read).Where(box=>box.Valid).ToArray();
        return page.Contains(area,0) && (!title.Valid || !area.Intersects(title,0)) &&
            !TableClearance.Any(box=>box.Intersects(area,0)) && !peers.Any(box=>box.Intersects(area,0));
    }

    private double[] AvailableRails(ViewGeometry g,bool horizontal,double low,double high,int side)
    {
        var bounds=g.Bounds;
        var edge=horizontal?(side>0?bounds.Top:bounds.Bottom):(side>0?bounds.Right:bounds.Left);
        var available=DrawingAnnotationRules.ChainRails(edge,side,Offset).Where(at=>RailFits(g,horizontal,low,high,at)).ToArray();
        if(available.Length>0) return available;
        var first=DrawingAnnotationRules.FirstChainRail(edge,side,g.Border);
        return RailFits(g,horizontal,low,high,first)?new[]{first}:Array.Empty<double>();
    }

    private bool AddOrdinateAxis(ViewGeometry geometry, Anchor datum, Anchor[] holes, bool horizontal,bool crowded=false,
        int perimeter=0,int[] plannedSides=null,Anchor[] stationOptions=null,bool allowOverall=true)
    {
        if(EndedWithoutOrdinate(geometry.View,horizontal)) return false;
        var origin = Coordinate(datum, horizontal);
        var ordered = holes.Where(hole => Math.Abs(origin-Coordinate(hole,horizontal))>DrawingAnnotationRules.StationTolerance*geometry.Scale)
            .OrderBy(hole => Coordinate(hole, horizontal)).ToArray();
        if (ordered.Length == 0) return true;
        // 总尺寸通常在上、左两侧。坐标组优先放另一侧，检查整排文字区域与其余视图。
        var bounds = geometry.Bounds;
        var low = Math.Min(origin, Coordinate(ordered[0], horizontal));
        var high = Math.Max(origin, Coordinate(ordered[ordered.Length - 1], horizontal));
        var preferred = horizontal ? bounds.Bottom - Offset * 2 : bounds.Right + Offset * 2;
        var alternate = horizontal ? bounds.Top + Offset * 2 : bounds.Left - Offset * 2;
        bool Fits(double position)=>RailFits(geometry,horizontal,low,high,position);
        double[] Rails(int side)=>AvailableRails(geometry,horizontal,low,high,side);
        if (perimeter!=0)
        {
            var rails=Rails(perimeter);
            if(rails.Length==0) return false;
            if(geometry.LinkedLocations)
            {
                // 密集孔位每个可用侧只创建一个已规划的原生组。总尺寸在创建前并入，
                // 阻止失败后反复缩放、拆成子组或在另一侧重新创建同一批读数。
                var use=ordered;
                var placement=rails[0];
                if(allowOverall && OverallChainStation(geometry,datum,ordered,horizontal,perimeter) is Anchor extreme)
                {
                    low=Math.Min(low,Coordinate(extreme,horizontal));
                    high=Math.Max(high,Coordinate(extreme,horizontal));
                    var room=rails.FirstOrDefault(Fits);
                    if(room!=0)
                    {
                        use=ordered.Append(extreme).OrderBy(a=>Coordinate(a,horizontal)).ToArray();
                        placement=room;
                    }
                }
                var written=WriteOrdinateRow(geometry,datum,use,horizontal,placement,retry:true);
                if(use!=ordered)
                    PluginDiagnosticLog.Record("D206 总尺寸入链",geometry.View.GetName2()+" · "+(horizontal?"X":"Y")+
                        " · "+Millimetres(use.Max(a=>Math.Abs(Coordinate(a,horizontal)-origin))/geometry.Scale)+
                        (written?" · 原生组已核实":" · 尚未核实"));
                return written;
            }
            if(OverallChainStation(geometry,datum,ordered,horizontal,perimeter) is Anchor end)
            {
                var extended=ordered.Append(end).OrderBy(a=>Coordinate(a,horizontal)).ToArray();
                low=Math.Min(low,Coordinate(end,horizontal));
                high=Math.Max(high,Coordinate(end,horizontal));
                var rail=rails.FirstOrDefault(Fits);
                if(rail!=0 && WriteOrdinateRow(geometry,datum,extended,horizontal,rail,retry:true))
                {
                    PluginDiagnosticLog.Record("D206 总尺寸入链",geometry.View.GetName2()+" · "+(horizontal?"X":"Y")+
                        " · "+Millimetres(Math.Abs(Coordinate(end,horizontal)-origin)/geometry.Scale)+" · 非零站 "+extended.Length);
                    return true;
                }
                low=Math.Min(origin,Coordinate(ordered[0],horizontal));
                high=Math.Max(origin,Coordinate(ordered[ordered.Length-1],horizontal));
            }
            if(WriteOrdinateRow(geometry,datum,ordered,horizontal,rails[0],retry:true)) return true;
            // 默认零点允许改选同一真实侧边的另一端。明确指定的设计基准保持原实体。
            if(!DesignOrigin(geometry).HasValue &&
                EdgeDatum(geometry,horizontal,origin,perimeter>0) is Anchor alternateDatum &&
                !Equals(alternateDatum.Entity,datum.Entity) &&
                Math.Abs(Coordinate(alternateDatum,horizontal)-origin)<=DrawingAnnotationRules.StationTolerance*geometry.Scale &&
                WriteOrdinateRow(geometry,alternateDatum,ordered,horizontal,rails[0],retry:true)) return true;
            foreach(var pen in DrawingAnnotationRules.AlternatePenPositions(origin,Coordinate(ordered.Last(),horizontal)))
                if(WriteOrdinateRow(geometry,datum,ordered,horizontal,rails[rails.Length/2],retry:true,pen:pen)) return true;
            // 以当前视图的原生实体选择重试，保持纸面坐标和视口不变。
            var canvas=document.ActiveView as IModelView;
            var enabled=canvas?.EnableGraphicsUpdate==true;
            try
            {
                if(canvas!=null)
                {
                    if(!enabled) canvas.EnableGraphicsUpdate=true;
                    document.GraphicsRedraw2();
                    if(WriteOrdinateRow(geometry,datum,ordered,horizontal,rails[0],retry:true,byView:true)) return true;
                }
                return RetryPerimeter();
            }
            finally
            {
                if(canvas!=null && !enabled) canvas.EnableGraphicsUpdate=false;
            }
            bool RetryPerimeter()
            {
                // 原生整组选取可能受遮挡或既有尺寸影响。变更读数排和拾取顺序，仍须逐组读回。
                var next=rails[Math.Min(1,rails.Length-1)];
                if(WriteOrdinateRow(geometry,datum,ordered,horizontal,next,reverse:true,retry:true)) return true;
                // 大板件上，读数排的中点可能命中已有的尺寸或引线。改变落笔位置而不改孔位和零点。
                bool Recover(Anchor[] row,double rail)
                {
                    if(WriteOrdinateRow(geometry,datum,row,horizontal,rail,retry:true,atEnd:true)) return true;
                    var other=row.Select(p=>geometry.Circles
                        .Where(q=>Math.Abs(Coordinate(q,horizontal)-Coordinate(p,horizontal))<=
                            DrawingAnnotationRules.StationTolerance*geometry.Scale && geometry.InternalCircle(q))
                        .OrderByDescending(q=>Math.Abs(Coordinate(q,!horizontal)-Coordinate(p,!horizontal)))
                        .ThenByDescending(q=>q.Diameter).DefaultIfEmpty(p).First()).ToArray();
                    if(other.Where((p,i)=>!ReferenceEquals(p.Entity,row[i].Entity)).Any() &&
                        WriteOrdinateRow(geometry,datum,other,horizontal,rail,retry:true,reverse:true,atEnd:true)) return true;
                    var centers=CenterMarks(geometry.View).Select(m=>(Mark:m,Pos:m.GetPosition(0) as double[])).ToList();
                    var attached=new List<Anchor>();
                    foreach(var p in row)
                    {
                        bool AtCenter(double[] v)=>v?.Length>=2 && Math.Abs(v[0]-p.X)<=DrawingAnnotationRules.StationTolerance*geometry.Scale &&
                            Math.Abs(v[1]-p.Y)<=DrawingAnnotationRules.StationTolerance*geometry.Scale;
                        var mark=centers.FirstOrDefault(c=>AtCenter(c.Pos)).Mark;
                        if(mark==null && AddCenterMark(geometry.View,p))
                            mark=CenterMarks(geometry.View).FirstOrDefault(m=>AtCenter(m.GetPosition(0) as double[]));
                        if(mark==null) return false;
                        attached.Add(new Anchor(mark,p.X,p.Y,p.Diameter,p.Axis));
                    }
                    return WriteOrdinateRow(geometry,datum,attached.ToArray(),horizontal,rail,retry:true,atEnd:true);
                }
                if(Recover(ordered,rails[rails.Length-1])) return true;
                foreach(var indices in DrawingAnnotationRules.RetryRows(ordered.Length))
                {
                    var subset=indices.Select(i=>ordered[i]).ToArray();
                    if(!WriteOrdinateRow(geometry,datum,subset,horizontal,rails[0],retry:true) &&
                        !WriteOrdinateRow(geometry,datum,subset,horizontal,rails[0],retry:true,reverse:true,atEnd:true)) continue;
                    var remaining=DrawingAnnotationRules.MissingRow(ordered.Select(p=>Coordinate(p,horizontal)).ToArray(),
                        indices,geometry.Scale);
                    if(remaining.Length==0) return true;
                    // 同一母图、实体零点与方向。新排必须留出文字净距，不把另一个零点叠在原排上。
                    var extra=rails.LastOrDefault(r=>Math.Abs(r-rails[0])>=DrawingAnnotationRules.StationReadSpace);
                    var rest=remaining.Select(i=>ordered[i]).ToArray();
                    return extra!=0 && (WriteOrdinateRow(geometry,datum,rest,horizontal,extra,retry:true) ||
                        Recover(rest,extra));
                }
                return false;
            }
        }
        // D202 生成时与真正创建坐标组使用相同的可用层判定。
        var balance=geometry.LinkedLocations && DrawingAnnotationRules.RailOverloaded(ordered.Length,high-low);
        var preferredSide=horizontal?-1:1;
        if (crowded && !geometry.LinkedLocations)
        {
            var outer=horizontal ? bounds.Top+3*Offset : bounds.Right+3*Offset;
            if (Fits(outer)) return WriteOrdinateRow(geometry,datum,ordered,horizontal,outer);
        }
        var fitsPreferred=geometry.LinkedLocations ? Rails(preferredSide).Length>0 : Fits(preferred);
        var fitsAlternate=geometry.LinkedLocations ? Rails(-preferredSide).Length>0 : Fits(alternate);
        if (!fitsPreferred && !fitsAlternate) return false;
        if (fitsPreferred && fitsAlternate && holes.Length>=2)
        {
            // 两组都选择同一命名实体为首项。先分排再去重，保留各排的零点和同站不同孔。
            var sides=plannedSides ?? OrdinateSides(geometry,holes,horizontal);
            if ((geometry.LinkedLocations || DrawingAnnotationRules.PreferChain(holes.Length)) && sides.All(side=>side==0) &&
                ordered.Length==holes.Length && ordered.Zip(ordered.Skip(1),(a,b)=>Math.Abs(Coordinate(a,horizontal)-Coordinate(b,horizontal))>
                    DrawingAnnotationRules.StationTolerance*geometry.Scale).All(unique=>unique))
            {
                holes=ordered;
                var projected=holes.Select(h=>(Coordinate(h,horizontal),Coordinate(h,!horizontal))).ToArray();
                sides=balance ? DrawingAnnotationRules.BalanceChainSides(projected,horizontal?bounds.Y:bounds.X,high-low)
                    : DrawingAnnotationRules.PerimeterSides(projected,
                    horizontal ? (bounds.Bottom+bounds.Top)/2 : (bounds.Left+bounds.Right)/2,
                    packed:false);
            }
            if(plannedSides==null) sides=DrawingAnnotationRules.PreferNearSides(holes.Select(p=>(Coordinate(p,horizontal),
                Coordinate(p,!horizontal))).ToArray(),horizontal?bounds.Y:bounds.X,geometry.Scale,sides);
            Anchor[] Side(int side)=>holes.Where((hole,i)=>sides[i]==side &&
                    Math.Abs(origin-Coordinate(hole,horizontal))>DrawingAnnotationRules.StationTolerance*geometry.Scale)
                .OrderBy(hole=>Coordinate(hole,horizontal)).ToArray();
            var lower=Side(-1);
            var upper=Side(1);
            if (lower.Length>0 && upper.Length>0)
            {
                PluginDiagnosticLog.Record("D202 坐标分配",geometry.View.GetName2()+" · "+(horizontal?"下/上":"左/右")+" "+lower.Length+"/"+upper.Length);
                // 按真实外缘在两侧预留一次总尺寸。若已有外缘站，则由该站承担，不能在另一侧重复添加。
                var lowerFirst=false;
                if(geometry.LinkedLocations && allowOverall && projectionBodies.TryGetValue(geometry.View,out var body) &&
                    body.Valid && DrawingAnnotationRules.OverallChainEnd(horizontal?body.Left:body.Bottom,
                        horizontal?body.Right:body.Top,origin,geometry.Scale*DrawingAnnotationRules.StationTolerance) is double terminal)
                {
                    allowOverall=!ordered.Any(p=>DrawingAnnotationRules.DatumStation(Coordinate(p,horizontal),terminal,geometry.Scale));
                    lowerFirst=DrawingAnnotationRules.PreferLowerOverall(terminal,
                        lower.Select(p=>Coordinate(p,horizontal)).ToArray(),upper.Select(p=>Coordinate(p,horizontal)).ToArray());
                }
                // 已分配的两排互不重叠。某排待核只禁止重试该排，另一排照常创建一次。
                bool PlaceSide(bool lowSide)
                {
                    try
                    {
                        return AddOrdinateAxis(geometry,datum,lowSide?lower:upper,horizontal,
                            perimeter:lowSide?-1:1,allowOverall:allowOverall);
                    }
                    catch(COMException error) when(!DrawingAnnotationRules.IsDraftDisconnect(error.ErrorCode))
                    {
                        RecordNativeAnnotation("原生坐标分排",geometry.View,error);
                        ordinateAxesWithoutNativeResult.Add((geometry.View,horizontal));
                        return false;
                    }
                }
                var first=PlaceSide(lowerFirst);
                var hold=ordinateAxesWithoutNativeResult.Remove((geometry.View,horizontal));
                try { return PlaceSide(!lowerFirst) && first; }
                finally { if(hold) ordinateAxesWithoutNativeResult.Add((geometry.View,horizontal)); }
            }
        }
        if(geometry.LinkedLocations)
        {
            var side=fitsPreferred ? preferredSide : -preferredSide;
            // 若只能单侧排布，优先取该侧的同站孔口，避免从远侧横穿视图。
            if(stationOptions!=null && fitsPreferred!=fitsAlternate)
            {
                var tolerance=DrawingAnnotationRules.StationTolerance*geometry.Scale;
                ordered=ordered.Select(station=>stationOptions.Where(c=>
                    Math.Abs(Coordinate(c,horizontal)-Coordinate(station,horizontal))<=tolerance)
                    .Append(station).OrderByDescending(c=>side*Coordinate(c,!horizontal)).First()).ToArray();
            }
            return AddOrdinateAxis(geometry,datum,ordered,horizontal,perimeter:side,allowOverall:allowOverall);
        }
        return WriteOrdinateRow(geometry,datum,ordered,horizontal,fitsPreferred?preferred:alternate);
    }

    private static int[] OrdinateSides(ViewGeometry geometry,Anchor[] holes,bool horizontal)
    {
        var sides=DrawingAnnotationRules.RowSides(holes.Select(h=>(Coordinate(h,horizontal)/geometry.Scale,
            Coordinate(h,!horizontal)/geometry.Scale)).ToArray());
        if (sides.Length==0 || sides[0]==0) return sides;
        var face=geometry.OpeningFor(holes[0]).Face;
        if (face==null || holes.Any(h=>!ReferenceEquals(geometry.OpeningFor(h).Face,face))) return new int[holes.Length];
        return sides;
    }

    private bool WriteOrdinateRow(ViewGeometry geometry,Anchor datum,Anchor[] ordered,bool horizontal,double placement,bool retry=false,bool reverse=false,bool atEnd=false,double? pen=null,bool byView=false,bool keepVertex=false)
    {
        if(EndedWithoutOrdinate(geometry.View,horizontal) || !document.Visible || document.ActiveView is not IModelView canvas)
            return false;
        var origin=Coordinate(datum,horizontal);
        var stations = new List<Anchor>();
        for (var i = 0; i < ordered.Length;)
        {
            var station = Coordinate(ordered[i], horizontal);
            var nearest = ordered[i++];
            while (i < ordered.Length && Math.Abs(station-Coordinate(ordered[i],horizontal))<=DrawingAnnotationRules.StationTolerance*geometry.Scale)
            {
                var next = ordered[i++];
                if (Math.Abs(Coordinate(next, !horizontal) - placement) < Math.Abs(Coordinate(nearest, !horizontal) - placement))
                    nearest = next;
            }
            stations.Add(nearest);
        }
        if(stations.Count==0) return false;
        // 密集排优先引用穿过原零点的同一条真实外壁，避免孤立投影顶点二次变换。
        var originalDatum=datum;
        if(!keepVertex && geometry.LinkedLocations && datum.Entity is IVertex vertexDatum && DesignOrigin(geometry)==null)
        {
            int index=horizontal?0:1;
            var body=geometry.Bounds.Inset(geometry.Border);
            if(body.Valid && Math.Abs(origin-(horizontal?body.Left:body.Bottom))<=geometry.Scale*DrawingAnnotationRules.StationTolerance)
            {
                var edge=geometry.Lines.Where(e=>DrawingAnnotationRules.DatumEdge(e.Start[index],e.End[index],
                    origin,e.Length,geometry.Scale)).OrderByDescending(e=>e.Length).Select(e=>e.Entity).OfType<IEdge>()
                    .FirstOrDefault(e=>Equals(e.GetStartVertex(),vertexDatum)||Equals(e.GetEndVertex(),vertexDatum));
                if(edge!=null) datum=new Anchor(edge,datum.X,datum.Y);
            }
        }
        var entities=new HashSet<object>(stations.Select(p=>p.Entity));
        if(rejectedOrdinateRows.Any(row=>Equals(row.View,geometry.View) && row.Horizontal==horizontal &&
            Equals(row.Datum,datum.Entity) && row.ByView==byView && row.Targets.SetEquals(entities))) return false;
        void RejectRow()=>rejectedOrdinateRows.Add((geometry.View,horizontal,datum.Entity,entities,byView));
        // 在读数排的内部指定落点，避开零点延长线和已有外形尺寸的交点。
        var along=pen ?? (atEnd ? Coordinate(reverse ? stations[0] : stations[stations.Count-1],horizontal) :
            (origin+Coordinate(stations[stations.Count-1],horizontal))/2);
        var x = horizontal ? along : placement;
        var y = horizontal ? placement : along;
        if(!CanPlace(x,y)) return false;
        DrawingSheetLayout.FinishPlacement(document);
        var restoreGraphics=!canvas.EnableGraphicsUpdate;
        try
        {
            // 坐标组在当前新稿的活动图面提交。先确定图形上下文，再选择实体，避免进入待落位状态。
            if(restoreGraphics) canvas.EnableGraphicsUpdate=true;
            var priorObjects=new HashSet<IDisplayDimension>(Dimensions(geometry.View).Where(IsOrdinate));
            var before=new HashSet<string>(priorObjects.Select(d=>OrdinateIdentity(d)).Where(k=>k.Length!=0));
            var selection=(ISelectionMgr)document.SelectionManager;
            var data=(SelectData)selection.CreateSelectData();
            data.View=(View)geometry.View;
            bool Pick(Anchor point,bool append)
            {
                return SelectStation(geometry,point,data,append,byView);
            }
            var picks=(reverse ? stations.AsEnumerable().Reverse() : stations.AsEnumerable()).ToArray();
            if (!Pick(datum,false) || picks.Any(hole=>!Pick(hole,true)) ||
                selection.GetSelectedObjectCount2(-1)!=stations.Count+1)
            {
                RejectRow();
                PluginDiagnosticLog.Record("工程图坐标基准", geometry.View.GetName2() + " · 原生选择未能同时关联零点和孔心。");
                return false;
            }
            var targets=picks.Prepend(datum).ToArray();
            var selectedGeometry=Enumerable.Range(0,targets.Length).All(i=>
                MatchesSelectedOrdinate(targets[i],selection.GetSelectedObject6(i+1,-1)) &&
                Equals(selection.GetSelectedObjectsDrawingView2(i+1,-1),geometry.View));
            if(!selectedGeometry)
            {
                RejectRow();
                PluginDiagnosticLog.Record("工程图坐标基准",geometry.View.GetName2()+" · 未核实参与创建的全部实体和当前投影，已保留原尺寸。");
                return false;
            }
            var direction = horizontal ? swAddOrdinateDims_e.swHorizontalOrdinate : swAddOrdinateDims_e.swVerticalOrdinate;

            stop.ThrowIfCancellationRequested();
            var result=DrawingSheetLayout.PlaceNativeAnnotation(document,
                ()=>document.Extension.AddOrdinateDimension((int)direction,x,y,0),
                geometry.View.GetName2()+" · "+(horizontal?"X":"Y")+" 向坐标 · "+stations.Count+" 站");
            var kind = horizontal ? swDimensionType_e.swHorOrdinateDimension : swDimensionType_e.swVertOrdinateDimension;
            var nativeKind=OrdinateKind(kind,geometry.SwapsOrdinateAxes);
            // 原生创建后一次收集本组标识，重绘重取，不能跨坐标组保留旧读数。
            var names=new HashSet<string>();
            IDisplayDimension[] Added()
            {
                names.Clear();
                var created=new List<IDisplayDimension>();
                foreach(var dim in Dimensions(geometry.View).Where(IsOrdinate))
                {
                    if(priorObjects.Contains(dim)) continue;
                    var key=OrdinateIdentity(dim);
                    if(before.Contains(key)) continue;
                    names.Add(key);
                    created.Add(dim);
                }
                return created.ToArray();
            }
            var added=Added();
            if(result==0 && added.Length==0)
            {
                RejectRow();
                // 空排没有待核成员，只禁止再建这一排。同轴其它已核实的组仍可追加缺站。
                if(!geometry.LinkedLocations) ordinateAxesWithoutNativeResult.Add((geometry.View,horizontal));
                PluginDiagnosticLog.Record("工程图坐标空排",geometry.View.GetName2()+" · "+(horizontal?"X":"Y")+
                    " 向原生返回成功但无新增尺寸，不重新建排，检查同基准已核组。");
                return false;
            }
            PluginDiagnosticLog.Record("工程图坐标基准", geometry.View.GetName2() + " · " + direction +
                (byView?" · 视图选取":pen.HasValue?" · 移位":stations[0].Entity is ICenterMark?" · 中心标记":atEnd ? (reverse?" · 同站孔口":" · 端点"):"") + " · 原生返回 " + result + "，坐标 " + added.Length + "，目标孔位 " + stations.Count + "。");
            var distances = stations.Select(hole => Math.Abs(Coordinate(hole, horizontal) - origin) / geometry.Scale).ToArray();
            var locations=stations.Select(p=>Coordinate(p,horizontal)).ToArray();
            bool ValuesMatch()=>result==0 && names.Count==added.Length && !names.Any(string.IsNullOrWhiteSpace) &&
                OrdinateValuesMatch(added,(int)nativeKind,distances);
            bool Confirm()=>RememberStations(geometry,horizontal,origin,added,locations,
                verifiedSelection:selectedGeometry,selectedDatum:datum.Entity);
            var valuesMatch=ValuesMatch();
            var confirmed=valuesMatch && Confirm();
            // SW 批量模式下原生读数可能早于图面和关联完成。只刷新、重取当前组，不重复插入。
            if(!confirmed && geometry.LinkedLocations && result==0 && added.Length==locations.Length+1)
            {
                document.GraphicsRedraw2();
                added=Added();
                valuesMatch=ValuesMatch();
                confirmed=valuesMatch && Confirm();
                PluginDiagnosticLog.Record("D222 坐标重读",geometry.View.GetName2()+" · "+(horizontal?"X":"Y")+
                    " · 名称 "+names.Count+"/"+added.Length+" · 读数及连接 "+valuesMatch+" · 站位 "+confirmed);
            }
            if(!confirmed && names.Count==added.Length && !names.Any(string.IsNullOrWhiteSpace) &&
                CapturePartialRow(geometry,horizontal,origin,(int)nativeKind,added,locations,out var subset,
                    selected:selectedGeometry,datum:datum.Entity))
            {
                locations=subset;
                distances=subset.Select(x=>Math.Abs(x-origin)/geometry.Scale).ToArray();
                confirmed=true;
            }
            if (confirmed)
            {
                PluginDiagnosticLog.Record("原生坐标站核实",geometry.View.GetName2()+" · "+(horizontal?"X":"Y")+
                    " · "+locations.Length+"/"+stations.Count+" · 含零点读数 "+names.Count);
                CaptureStationOpenings(geometry,horizontal,names,picks);
                var row=distances.Concat(new[]{0d}).ToArray();
                var count=0;
                var jogging=System.Diagnostics.Stopwatch.StartNew();
                // SW 也会对两个方向都返回通用坐标类型。此处已按本次选取方向逐站核实。
                foreach(var dimension in added.Where(d=>!d.Jogged))
                {
                    var reading=ReadValue(dimension);
                    if(Math.Abs(reading)<=DrawingAnnotationRules.StationTolerance ||
                        !DrawingAnnotationRules.NeedsStationJog(reading,row,geometry.Scale,pitch.Step)) continue;
                    stop.ThrowIfCancellationRequested();
                    dimension.AutoJogOrdinate();
                    count++;
                }
                PluginDiagnosticLog.Record("原生坐标转折",count+"/"+added.Length+" · "+jogging.ElapsedMilliseconds+" 毫秒");
                verifiedOrdinateAxes.Add((geometry.View.GetName2(), (int)kind, distances,locations,names,origin,geometry.Scale));
                return locations.Length==stations.Count;
            }
            // 对同一批实体，在尺寸读数已返回但附着判定失败后，单换标注文字位置不能证明实体正确。
            // 仍允许改用视图选取、独立站位或其他真实孔口。
            RejectRow();
            DrawingSheetLayout.FinishPlacement(document);
            PluginDiagnosticLog.Record("工程图坐标读回",geometry.View.GetName2()+" · 目标 "+string.Join("/",distances.Select(Millimetres))+
                " · 实际 "+string.Join("/",added.Select(d=>d.Type2+"="+Millimetres(ReadValue(d)))));
            if(added.Length>0)
            {
                // 保留待核组内的有效站，阻止相同站位再次建排。
                RetainUnresolvedRow(geometry,horizontal,added,origin,locations);
                return false;
            }
            // 替换为外壁后仍失败，仅回到同一真实基准的原顶点一次，不拆排、不换站、不动成功组。
            if(!keepVertex && originalDatum.Entity is IVertex && datum.Entity is IEdge)
                return WriteOrdinateRow(geometry,originalDatum,ordered,horizontal,placement,true,reverse,atEnd,pen,byView,keepVertex:true);
            // 仅选择与原点同一实体边上的另一顶点，仍须通过类型、零位和全部实测值检查。
            if(!retry && added.Length==0 && datum.Entity is IVertex)
            {
                var axis=horizontal?0:1;
                var edge=geometry.Lines.Where(line=>line.Entity is IEdge &&
                    DrawingAnnotationRules.DatumEdge(line.Start[axis],line.End[axis],origin,line.Length,geometry.Scale) &&
                    (Close(line.Start[1-axis],Coordinate(datum,!horizontal)) || Close(line.End[1-axis],Coordinate(datum,!horizontal))))
                    .OrderByDescending(line=>line.Length).FirstOrDefault();
                if(edge.Entity is IEdge target)
                {
                    var start=Close(edge.End[1-axis],Coordinate(datum,!horizontal));
                    var p=start?edge.Start:edge.End;
                    if((start?target.GetStartVertex():target.GetEndVertex()) is IVertex vertex)
                        return WriteOrdinateRow(geometry,new Anchor(vertex,p[0],p[1]),ordered,horizontal,placement,true,reverse,atEnd);
                }
            }
            return false;
        }
        finally
        {
            try { document.ClearSelection2(true); }
            finally { if(restoreGraphics) canvas.EnableGraphicsUpdate=false; }
        }
    }
}
