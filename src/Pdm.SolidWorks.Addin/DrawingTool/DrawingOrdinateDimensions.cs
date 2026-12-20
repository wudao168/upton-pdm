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
        return raw is swDimensionType_e.swHorOrdinateDimension or swDimensionType_e.swVertOrdinateDimension
            ? OrdinateKind(raw,DrawingAnnotationRules.SwapOrdinateAxes(view.Angle)) : raw;
    }

    // 保存的仅为标量，不把原生尺寸对象带入下一次重建或复开。
    private readonly Dictionary<(string View,string Name),double> ordinateByName = new();

    private readonly Dictionary<(string View,string Name),(double Origin,double Target)> ordinateProjection = new();
    private readonly List<(IView View,bool Horizontal,object Datum,object[] Targets,bool ByView)> rejectedOrdinateRows=new();

    private bool RememberStations(ViewGeometry g, bool horizontal, double origin,
        IEnumerable<IDisplayDimension> added, double[] stations,ISet<string> retained=null)
    {
        var view=g.View.GetName2();
        if (g.View.ModelToViewTransform?.ArrayData is not double[] matrix || matrix.Length<13 || !(g.Scale>0))
            throw new DrawingToolException(view+" · 无法核实坐标方向和比例，未提交草稿。");
        var row=stations.Append(origin).ToArray();
        var remaining=new List<double>(row);
        var checkedStations=new List<(string Name,double Reading,double Point)>();
        var index=horizontal?0:1;
        var offset=matrix[9+index];
        var tolerance=g.Scale*DrawingAnnotationRules.StationTolerance;
        foreach(var dim in added)
        {
            var value=ReadValue(dim);
            var key=DrawingAnnotationRules.OrdinateKey(dim.GetDimension2(0)?.FullName);
            if(string.IsNullOrWhiteSpace(key) || dim.GetOverride()) return false;
            var candidates=remaining.Where(p=>Math.Abs(Math.Abs(p-origin)-Math.Abs(value)*g.Scale)<=tolerance).ToArray();
            var refs=(dim.GetAnnotation() as IAnnotation)?.GetAttachedEntities3() as object[] ?? Array.Empty<object>();
            var positions=refs.Where(e=>e!=null).Select(e=>AttachedStation(e,matrix,index,tolerance,g.Bounds))
                .Where(p=>p.HasValue).Select(p=>p.Value).ToArray();
            var tip=OrdinateTip(dim,index);
            if(candidates.Length>1)
                candidates=candidates.Where(p=>OrdinateAttachment(origin,p,g.Scale,positions,row,tip)==true).ToArray();
            if(candidates.Length!=1 || OrdinateAttachment(origin,candidates[0],g.Scale,positions,row,tip)==false)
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
            checkedStations.Add((key,reading,point));
        }
        if(remaining.Count!=0) return false;
        foreach(var station in checkedStations)
        {
            ordinateByName[(view,station.Name)] = station.Reading;
            ordinateProjection[(view,station.Name)]=((origin-offset)/g.Scale,(station.Point-offset)/g.Scale);
        }
        return true;
    }

    private static double? OrdinateTip(IDisplayDimension dimension,int index)
    {
        if(!dimension.Jogged && dimension.GetDisplayData() is IDisplayData data && data.GetArrowHeadCount()==1 &&
            data.GetArrowHeadAtIndex2(0) is double[] arrow && arrow.Length>index) return arrow[index];
        return null;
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
        if (verifiedOrdinateAxes.Count == 0) return;
        var views = drawing.Views.ToLookup(view => view.GetName2());
        foreach (var axes in verifiedOrdinateAxes.GroupBy(axis=>axis.View))
        {
            bool Verify(IView view)
            {
                var swap=drawing.SwapsOrdinateAxes(view);
                var actual=drawing.Dimensions(view).Where(d=>IsOrdinateType(drawing.Kind(d)))
                    .Select(d=>(Dimension:d,Name:DrawingAnnotationRules.OrdinateKey(drawing.SelectionName(d)))).ToArray();
                var ok=axes.All(axis=>OrdinateValuesMatch(actual.Where(item=>axis.Names.Contains(item.Name))
                    .Select(item=>item.Dimension).ToArray(),(int)OrdinateKind((swDimensionType_e)axis.Direction,swap),axis.Distances,drawing));
                if (ok)
                {
                    var scale = drawing.Scale(view);
                    ok = scale > 0 && axes.All(axis => axis.Stations.Length == axis.Distances.Length &&
                        axis.Stations.Select((station,i) => Math.Abs(Math.Abs(station-axis.Origin)/axis.Scale -
                            axis.Distances[i]) <= DrawingAnnotationRules.StationTolerance).All(valid => valid) &&
                        axis.Names.All(name => ordinateByName.TryGetValue((axis.View,name),out var target) &&
                            actual.Count(entry => entry.Name == name &&
                                DrawingAnnotationRules.SameStationReading(target,drawing.Value(entry.Dimension))) == 1));
                }
                if(ok)
                {
                    var matrix=view.ModelToViewTransform?.ArrayData as double[];
                    if (matrix==null || matrix.Length<13) return false;
                    var scale=drawing.Scale(view);
                    var part=view.ReferencedDocument is IPartDoc;
                    var box=DrawingBounds.Read(view);
                    var tolerance=scale*DrawingAnnotationRules.StationTolerance;
                    int uncertain=0;
                    var members=actual.ToLookup(entry=>entry.Name);
                    var cache=new Dictionary<(object Entity,int Index),double?>();
                    double? Station(object e,int index)
                    {
                        if(e==null) return null;
                        if(cache.TryGetValue((e,index),out var found)) return found;
                        return cache[(e,index)]=AttachedStation(e,matrix,index,tolerance,box);
                    }
                    foreach(var axis in axes)
                    {
                        var index=axis.Direction==(int)swDimensionType_e.swHorOrdinateDimension?0:1;
                        var offset=matrix[9+index];
                        var row=axis.Names.Select(name=>ordinateProjection[(axis.View,name)].Target*scale+offset).ToArray();
                        foreach(var name in axis.Names)
                        {
                            var dim=members[name].Single().Dimension;
                            var pair=ordinateProjection[(axis.View,name)];
                            var zero=pair.Origin*scale+offset;
                            var target=pair.Target*scale+offset;
                            var note=drawing.Annotation(dim);
                            var positions=part && note!=null ? drawing.Attached(note)
                                .Select(e=>Station(e,index)).Where(x=>x.HasValue).Select(x=>x.Value).ToArray() : Array.Empty<double>();
                            var tip=OrdinateTip(dim,index);
                        var reference=OrdinateAttachment(zero,target,scale,positions,row,tip);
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
                throw new DrawingToolException(phase+" · "+axes.Key+" 的坐标读数、基准或实体站位不符，未提交图纸。请核对模型和坐标链。");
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

    private static bool IsOrdinate(IDisplayDimension value) => IsOrdinateType((swDimensionType_e)value.Type2);
    private static bool IsOrdinateType(swDimensionType_e kind) => kind is
        swDimensionType_e.swHorOrdinateDimension or swDimensionType_e.swVertOrdinateDimension or swDimensionType_e.swOrdinateDimension;

    private static bool ProtectedDesignDimension(IDisplayDimension value)
    {
        if (value.ShowParenthesis || value.IsLinked || DrawingInspection.Protected(value)) return true;
        var native=value.GetDimension2(0);
        if (native==null || native.IsDesignTableDimension()) return true;
        var name=native.Name;
        return DrawingAnnotationRules.PreserveChainControl(name);
    }

    // R04. 直接解析当前配置的明确指定，绝不以包围框、排列规律或模型原点充当加工零点。
    private bool DenseLocationSide(ViewGeometry g,Anchor[] holes,Anchor? fallback=null)
    {
        if(!DrawingAnnotationRules.PreferChain(holes.Length) || !(g.Scale>0)) return false;
        foreach(var h in new[]{true,false})
        {
            // 同一站位只占一个读数。按原生分排规则计算单侧负荷，不能累加上下或左右。
            var origin=LocationOrigin(g,h,fallback);
            if(!origin.HasValue) continue;
            var zero=Coordinate(origin.Value,h);
            var tolerance=DrawingAnnotationRules.StationTolerance*g.Scale;
            var eligible=holes.Where(p=>DrawingAnnotationRules.EffectiveStation(Coordinate(p,h)-zero,tolerance));
            if(g.OriginalDimensions.Length!=0)
            {
                var spans=g.OriginalLocationSpans??=ReadLinearSpans(g.View,g.OriginalDimensions);
                var protectedSpans=spans.Where(s=>s.Horizontal==h && !PlainLinearCandidate(s.Dimension)).ToArray();
                if(protectedSpans.Length!=0)
                {
                    var fixedStations=ConfirmedStations(g,holes,h,zero,Array.Empty<IDisplayDimension>(),protectedSpans);
                    eligible=eligible.Where(p=>!DrawingAnnotationRules.LocationCovered(Coordinate(p,h),fixedStations,g.Scale));
                }
            }
            var choices=eligible.ToArray();
            var unique=DrawingAnnotationRules.StationRuns(choices.Select(p=>Coordinate(p,h)-zero).ToArray(),g.Scale)
                .Select(row=>choices[row.OrderBy(i=>h?-choices[i].Y:choices[i].X).First()]).ToArray();
            if(!DrawingAnnotationRules.PreferChain(unique.Length)) continue;
            if(OrdinateSides(g,unique,h).GroupBy(s=>s).Any(side=>DrawingAnnotationRules.PreferChain(side.Count()))) return true;
        }
        return false;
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
                var checkedValues=ConfirmedStations(geometry,holes,h,Coordinate(known,h),
                    existing.Select(d=>d.Dimension).ToArray(),Array.Empty<LinearSpan>());
                foreach(var hole in holes.Where(p=>DrawingAnnotationRules.LocationCovered(Coordinate(p,h),checkedValues,geometry.Scale)))
                    geometry.Located.Add((h,StationKey(hole,h)));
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
                if (CommonStation(geometry.View,horizontal) is double known &&
                    Math.Abs(known-Coordinate(datum,horizontal))>geometry.Scale*DrawingAnnotationRules.StationTolerance)
                {
                    findings.Add(geometry.View.GetName2()+" · HS01 指定零点与同一模型方向的其他视图不同，请核对公共基准。");
                    continue;
                }
                var ok=AddHoleChain(geometry,pending,datum,horizontal,out var complete,findings)
                    ? complete : AddLocations(geometry,pending,datum,horizontal,findings:findings);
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
            !DrawingAnnotationRules.FitsOverallStation(end,stations.Select(s=>Coordinate(s,h))) ||
            CommonStation(g.View,h) is double shared && Math.Abs(shared-origin)>tolerance) return null;
        var kind=(int)(h?swDimensionType_e.swHorOrdinateDimension:swDimensionType_e.swVertOrdinateDimension);
        var view=g.View.GetName2();
        if (verifiedOrdinateAxes.Any(a=>a.View==view && a.Direction==kind &&
            (Math.Abs(a.Origin-origin)>tolerance || a.Stations.Any(x=>Math.Abs(x-end)<=tolerance)))) return null;
        if (!ReadLinearSpans(g.View).Any(s=>s.Horizontal==h &&
            DrawingAnnotationRules.SameLinearExtent(s.Start,s.End,low,high,tolerance) &&
            PlainLinearCandidate(s.Dimension) && !DrawingAnnotationRules.PreserveChainControl(s.Dimension.GetNameForSelection())))
            return null;
        var target=ProfileStation(g,h,end,side>0);
        return target is Anchor edge && edge.Entity is IVertex &&
            Math.Abs(Coordinate(edge,h)-end)<=tolerance ? edge : null;
    }

    private bool AddOrdinateAxis(ViewGeometry geometry, Anchor datum, Anchor[] holes, bool horizontal,bool crowded=false,int perimeter=0,int[] plannedSides=null,Anchor[] stationOptions=null)
    {
        var origin = Coordinate(datum, horizontal);
        var ordered = holes.Where(hole => Math.Abs(origin-Coordinate(hole,horizontal))>DrawingAnnotationRules.StationTolerance*geometry.Scale)
            .OrderBy(hole => Coordinate(hole, horizontal)).ToArray();
        if (ordered.Length == 0) return true;
        // 总尺寸通常在上、左两侧。坐标组优先放另一侧，检查整排文字区域与其余视图。
        var otherViews = geometry.Neighbours ??= SheetModelViews((IDrawingDoc)document)
            .Where(view => view.GetName2() != geometry.View.GetName2()).Select(DrawingBounds.Read).Where(box => box.Valid).ToArray();
        var bounds = geometry.Bounds;
        var low = Math.Min(origin, Coordinate(ordered[0], horizontal));
        var high = Math.Max(origin, Coordinate(ordered[ordered.Length - 1], horizontal));
        var preferred = horizontal ? bounds.Bottom - Offset * 2 : bounds.Right + Offset * 2;
        var alternate = horizontal ? bounds.Top + Offset * 2 : bounds.Left - Offset * 2;
        bool Fits(double position)
        {
            var area = horizontal ? new DrawingBounds(low - Offset, position - Offset, high + Offset, position + Offset)
                : new DrawingBounds(position - Offset, low - Offset, position + Offset, high + Offset);
            return page.Contains(area, 0) && (!title.Valid || !area.Intersects(title, 0)) &&
                !otherViews.Any(box => box.Intersects(area, 0));
        }
        double[] Rails(int side)
        {
            var edge=horizontal ? (side>0 ? bounds.Top : bounds.Bottom) : (side>0 ? bounds.Right : bounds.Left);
            var available=DrawingAnnotationRules.ChainRails(edge,side,Offset).Where(Fits).ToArray();
            if(available.Length!=0) return available;
            var first=DrawingAnnotationRules.FirstChainRail(edge,side,geometry.Border);
            return Fits(first)?new[]{first}:Array.Empty<double>();
        }
        if (perimeter!=0)
        {
            var rails=Rails(perimeter);
            if(rails.Length==0) return false;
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
            foreach(var pen in DrawingAnnotationRules.AlternatePenPositions(origin,Coordinate(ordered.Last(),horizontal)))
                if(WriteOrdinateRow(geometry,datum,ordered,horizontal,rails[rails.Length/2],retry:true,pen:pen)) return true;
            // 仅在普通创建失败时，临时恢复当前草稿的原生拾取图面。关闭刷新时调用 GraphicsRedraw2 不能保证刷新。
            var canvas=document.ActiveView as IModelView;
            var enabled=canvas?.EnableGraphicsUpdate==true;
            var zoom=canvas?.Scale2??0;
            var translation=canvas?.Translation3;
            try
            {
                if(canvas!=null && zoom>0 && translation!=null)
                {
                    if(!enabled) canvas.EnableGraphicsUpdate=true;
                    var margin=DrawingAnnotationRules.ChainViewportRows*Offset;
                    document.ViewZoomTo2(bounds.Left-margin,bounds.Bottom-margin,0,bounds.Right+margin,bounds.Top+margin,0);
                    document.GraphicsRedraw2();
                    PluginDiagnosticLog.Record("工程图坐标视口",geometry.View.GetName2()+" · "+zoom+" → "+canvas.Scale2);
                    if(WriteOrdinateRow(geometry,datum,ordered,horizontal,rails[0],retry:true,byView:true)) return true;
                }
                return RetryPerimeter();
            }
            finally
            {
                if(canvas!=null && zoom>0 && translation!=null)
                {
                    try { canvas.Scale2=zoom; canvas.Translation3=translation; }
                    finally { if(!enabled) canvas.EnableGraphicsUpdate=false; }
                }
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
                // 末站更靠近外缘的一排先试，净空不足时另一侧仍可纳入。
                var lowerFirst=geometry.LinkedLocations &&
                    lower.Max(p=>Math.Abs(Coordinate(p,horizontal)-origin))>upper.Max(p=>Math.Abs(Coordinate(p,horizontal)-origin));
                var first=AddOrdinateAxis(geometry,datum,lowerFirst?lower:upper,horizontal,perimeter:lowerFirst?-1:1);
                var second=AddOrdinateAxis(geometry,datum,lowerFirst?upper:lower,horizontal,perimeter:lowerFirst?1:-1);
                return first && second;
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
            return AddOrdinateAxis(geometry,datum,ordered,horizontal,perimeter:side) ||
                (fitsPreferred && fitsAlternate && !verifiedOrdinateAxes.Any(a=>a.View==geometry.View.GetName2() &&
                    a.Direction==(int)(horizontal ? swDimensionType_e.swHorOrdinateDimension : swDimensionType_e.swVertOrdinateDimension)) &&
                    AddOrdinateAxis(geometry,datum,ordered,horizontal,perimeter:-side));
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

    private bool WriteOrdinateRow(ViewGeometry geometry,Anchor datum,Anchor[] ordered,bool horizontal,double placement,bool retry=false,bool reverse=false,bool atEnd=false,double? pen=null,bool byView=false)
    {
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
        var entities=stations.Select(p=>p.Entity).ToArray();
        if(rejectedOrdinateRows.Any(row=>ReferenceEquals(row.View,geometry.View) && row.Horizontal==horizontal &&
            Equals(row.Datum,datum.Entity) && row.ByView==byView && row.Targets.SequenceEqual(entities))) return false;
        // 在读数排的内部指定落点，避开零点延长线和已有外形尺寸的交点。
        var along=pen ?? (atEnd ? Coordinate(reverse ? stations[0] : stations[stations.Count-1],horizontal) :
            (origin+Coordinate(stations[stations.Count-1],horizontal))/2);
        var x = horizontal ? along : placement;
        var y = horizontal ? placement : along;
        document.ClearSelection2(true);
        try
        {
            var before = new HashSet<string>(Dimensions(geometry.View).Where(IsOrdinate)
                .Select(dim => dim.GetDimension2(0)?.FullName));
            var selection=(ISelectionMgr)document.SelectionManager;
            var data=(SelectData)selection.CreateSelectData();
            data.View=(View)geometry.View;
            bool Pick(object entity,bool append)=>entity is ICenterMark mark ?
                mark.GetAnnotation() is IAnnotation annotation && annotation.Select3(append,data) :
                entity is ISketchSegment sketch ? sketch.Select4(append,data) :
                entity is IAnnotation axisAnnotation ? axisAnnotation.Select3(append,data) :
                byView ? geometry.View.SelectEntity(entity,append) : entity is IEntity item && item.Select4(append,data);
            var picks=reverse ? stations.AsEnumerable().Reverse() : stations.AsEnumerable();
            if (!Pick(datum.Entity,false) || picks.Any(hole=>!Pick(hole.Entity,true)) ||
                selection.GetSelectedObjectCount2(-1)!=stations.Count+1)
            {
                PluginDiagnosticLog.Record("工程图坐标基准", geometry.View.GetName2() + " · 原生选择未能同时关联零点和孔心。");
                return false;
            }
            var direction = horizontal ? swAddOrdinateDims_e.swHorizontalOrdinate : swAddOrdinateDims_e.swVerticalOrdinate;

            var result = document.Extension.AddOrdinateDimension((int)direction, x, y, 0);
            var kind = horizontal ? swDimensionType_e.swHorOrdinateDimension : swDimensionType_e.swVertOrdinateDimension;
            document.SetPickMode();
            var nativeKind=OrdinateKind(kind,geometry.SwapsOrdinateAxes);
            // 原生创建后一次收集本组标识，重绘重取，不能跨坐标组保留旧读数。
            var names=new HashSet<string>();
            IDisplayDimension[] Added()
            {
                names.Clear();
                var created=new List<IDisplayDimension>();
                foreach(var dim in Dimensions(geometry.View).Where(IsOrdinate))
                {
                    var full=dim.GetDimension2(0)?.FullName;
                    if(before.Contains(full)) continue;
                    names.Add(DrawingAnnotationRules.OrdinateKey(full));
                    created.Add(dim);
                }
                return created.ToArray();
            }
            var added=Added();
            if(result==0 && added.Length==0)
            {
                document.GraphicsRedraw2();
                added=Added();
            }
            PluginDiagnosticLog.Record("工程图坐标基准", geometry.View.GetName2() + " · " + direction +
                (byView?" · 视图选取":pen.HasValue?" · 移位":stations[0].Entity is ICenterMark?" · 中心标记":atEnd ? (reverse?" · 同站孔口":" · 端点"):"") + " · 原生返回 " + result + "，坐标 " + added.Length + "，目标孔位 " + stations.Count + "。");
            var distances = stations.Select(hole => Math.Abs(Coordinate(hole, horizontal) - origin) / geometry.Scale).ToArray();
            var valuesMatch=result==0 && names.Count==added.Length && !names.Any(string.IsNullOrWhiteSpace) &&
                OrdinateValuesMatch(added,(int)nativeKind,distances);
            if (valuesMatch && RememberStations(geometry,horizontal,origin,added,
                stations.Select(p=>Coordinate(p,horizontal)).ToArray()))
            {
                var row=distances.Concat(new[]{0d}).ToArray();
                var count=0;
                var jogging=System.Diagnostics.Stopwatch.StartNew();
                foreach(var dimension in added.Where(d=>d.Type2==(int)nativeKind && !d.Jogged))
                {
                    if(!DrawingAnnotationRules.NeedsStationJog(ReadValue(dimension),row,geometry.Scale,pitch.Step)) continue;
                    stop.ThrowIfCancellationRequested();
                    dimension.AutoJogOrdinate();
                    count++;
                }
                PluginDiagnosticLog.Record("原生坐标转折",count+"/"+added.Length+" · "+jogging.ElapsedMilliseconds+" 毫秒");
                verifiedOrdinateAxes.Add((geometry.View.GetName2(), (int)kind, distances,stations.Select(p=>Coordinate(p,horizontal)).ToArray(),names,origin,geometry.Scale));
                return true;
            }
            // 对同一批实体，在尺寸读数已返回但附着判定失败后，单换标注文字位置不能证明实体正确。
            // 仍允许改用视图选取、独立站位或其他真实孔口。
            if(valuesMatch) rejectedOrdinateRows.Add((geometry.View,horizontal,datum.Entity,entities,byView));
            document.SetPickMode();
            document.ClearSelection2(true);
            PluginDiagnosticLog.Record("工程图坐标读回",geometry.View.GetName2()+" · 目标 "+string.Join("/",distances.Select(Millimetres))+
                " · 实际 "+string.Join("/",added.Select(d=>d.Type2+"="+Millimetres(ReadValue(d)))));
            foreach (var dimension in added)
                if (dimension.GetAnnotation() is not IAnnotation a || !a.Select3(true, null))
                    throw new DrawingToolException("未能安全撤除未核实的坐标尺寸，草稿未保存。");
            if (added.Length > 0 && !document.Extension.DeleteSelection2(0))
                throw new DrawingToolException("未能撤除不完整的坐标组，草稿未保存。");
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
        finally { document.SetPickMode(); document.ClearSelection2(true); }
    }
}
