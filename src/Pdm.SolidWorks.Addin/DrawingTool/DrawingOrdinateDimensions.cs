using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace Upton.Pdm.SolidWorks.Drawing;

internal sealed partial class DrawingDimensioner
{
    private readonly List<(string View, int Direction, double[] Distances, double[] Stations, HashSet<string> Names,double Origin)> verifiedOrdinateAxes = new();

    internal void VerifyOrdinateAxes(DrawingReadback drawing,List<string> findings)
    {
        if (verifiedOrdinateAxes.Count == 0) return;
        var views = drawing.Views.ToLookup(view => view.GetName2());
        foreach (var axes in verifiedOrdinateAxes.GroupBy(axis=>axis.View))
        {
            bool Verify(IView view)
            {
                var actual=drawing.Dimensions(view).Where(IsOrdinate)
                    .Select(d=>(Dimension:d,Name:DrawingAnnotationRules.OrdinateKey(d.GetDimension2(0)?.FullName))).ToArray();
                var ok=axes.All(axis=>OrdinateValuesMatch(actual.Where(item=>axis.Names.Contains(item.Name))
                    .Select(item=>item.Dimension).ToArray(),axis.Direction,axis.Distances,drawing));
                if(ok)
                    foreach(var axis in axes)
                        foreach(var dimension in actual.Where(item=>axis.Names.Contains(item.Name)))
                            drawing.CheckedOrdinates[dimension.Dimension]=(axis.Direction,axis.Origin);
                if (!ok)
                    PluginDiagnosticLog.Record("工程图复开坐标",view.GetName2()+" · "+string.Join("；",axes.Select(axis=>
                        axis.Direction+" 目标 "+string.Join("/",axis.Distances.Select(Millimetres))+" · "+string.Join("/",axis.Names)))+
                        " · 实际 "+string.Join("/",actual.Select(d=>d.Name+"="+d.Dimension.Type2+"="+
                            (drawing.Annotation(d.Dimension) is IAnnotation a && !drawing.Dangling(a) ? Millimetres(drawing.Value(d.Dimension)) : "失联"))));
                return ok;
            }
            if (!views[axes.Key].Any(Verify))
                findings.Add(axes.Key+" · 重开草稿后未能核实公共基准坐标与实际孔位，请核对坐标组。");
        }
    }

    private static bool OrdinateValuesMatch(IDisplayDimension[] dimensions, int direction, double[] distances,DrawingReadback saved=null)
    {
        bool Attached(IDisplayDimension d)=>saved==null ? d.GetAnnotation() is IAnnotation a && !a.IsDangling()
            : saved.Annotation(d) is IAnnotation b && !saved.Dangling(b);
        double Value(IDisplayDimension d)=>saved==null ? ReadValue(d) : saved.Value(d);
        if (dimensions.Any(d=>d.Type2!=direction && d.Type2!=(int)swDimensionType_e.swOrdinateDimension || !Attached(d))) return false;
        return DrawingAnnotationRules.OrdinateRowMatches(dimensions.Select(Value).ToArray(),distances,EquivalentValue);
    }

    private static bool IsOrdinate(IDisplayDimension value) => (swDimensionType_e)value.Type2 is
        swDimensionType_e.swHorOrdinateDimension or swDimensionType_e.swVertOrdinateDimension or swDimensionType_e.swOrdinateDimension;

    private static bool ProtectedDesignDimension(IDisplayDimension value)
    {
        if (value.ShowParenthesis || value.IsLinked) return true;
        var native=value.GetDimension2(0);
        if (native==null || native.IsDesignTableDimension()) return true;
        var name=native.Name;
        return DrawingAnnotationRules.ReferenceDesignation(name) ||
            name?.StartsWith("功能_",StringComparison.Ordinal)==true || DrawingAnnotationRules.HasSpecialHoleScope(name);
    }

    // R04. 直接解析当前配置的明确指定，绝不以包围框、排列规律或模型原点充当加工零点。
    private static bool DenseLocationSide(ViewGeometry g,Anchor[] holes)
    {
        if(!DrawingAnnotationRules.PreferChain(holes.Length) || !(g.Scale>0)) return false;
        foreach(var h in new[]{true,false})
        {
            // 同一站位只占一个读数。按原生分排规则计算单侧负荷，不能累加上下或左右。
            var unique=holes.GroupBy(p=>Math.Round(Coordinate(p,h)/(DrawingAnnotationRules.StationTolerance*g.Scale)))
                .Select(row=>h ? row.OrderByDescending(p=>p.Y).First() : row.OrderBy(p=>p.X).First()).ToArray();
            if(!DrawingAnnotationRules.PreferChain(unique.Length)) continue;
            if(OrdinateSides(g,unique,h).GroupBy(s=>s).Any(side=>DrawingAnnotationRules.PreferChain(side.Count()))) return true;
        }
        return false;
    }

    private bool UseOrdinateLocation(ViewGeometry geometry, Anchor[] holes, List<string> findings)
    {
        if (holes.Length == 0) return false;
        var existing=geometry.Imported.Where(item=>item.Type is swDimensionType_e.swHorOrdinateDimension
            or swDimensionType_e.swVertOrdinateDimension or swDimensionType_e.swOrdinateDimension).ToArray();
        if (existing.Length>0)
        {
            geometry.LinkedLocations=DenseLocationSide(geometry,holes) || existing
                .Where(d=>d.Type!=swDimensionType_e.swOrdinateDimension).GroupBy(d=>d.Type)
                .Any(group=>DrawingAnnotationRules.LinkPerimeter(0,group.Count()));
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
        if (geometry.View.ReferencedDocument is not IPartDoc part ||
            geometry.View.ReferencedDocument is not IModelDoc2 model) return false;
        try
        {
            var name = DrawingAnnotationRules.HoleDatumProperty;
            foreach (var config in new[] { geometry.View.ReferencedConfiguration, "" }.Distinct())
            {
                var property = model.Extension.CustomPropertyManager[config ?? ""];
                if (property == null) continue;
                property.Get4(DrawingAnnotationRules.HoleDatumProperty, true, out var raw, out var resolved);
                if (string.IsNullOrWhiteSpace(raw)) continue;
                name = string.IsNullOrWhiteSpace(resolved) ? raw.Trim() : resolved.Trim();
                break;
            }
            var vertex = part.GetEntityByName(name, (int)swSelectType_e.swSelVERTICES) as IVertex;
            if (vertex == null)
            {
                if (name == DrawingAnnotationRules.HoleDatumProperty) return false;
                findings.Add(geometry.View.GetName2() + " · R04 指定的孔位公共基准未解析，请核对命名顶点。");
                return true;
            }
            var datum = FindDatumVertex(geometry, vertex);
            if (datum.Entity == null)
            {
                PluginDiagnosticLog.Record("工程图坐标基准", geometry.View.GetName2() + " · 指定顶点在本视图无可见引用。");
                return false;
            }
            var actual = holes.Where(geometry.InternalCircle).ToArray();
            if (actual.Length == 0) return false;
            geometry.LinkedLocations=DenseLocationSide(geometry,actual);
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
                var ok=AddLocations(geometry,pending,datum,horizontal,findings:findings);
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

    private bool AddOrdinateAxis(ViewGeometry geometry, Anchor datum, Anchor[] holes, bool horizontal,bool crowded=false,int perimeter=0)
    {
        var origin = Coordinate(datum, horizontal);
        var ordered = holes.Where(hole => !Close(origin, Coordinate(hole, horizontal)))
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
        if (perimeter!=0)
        {
            var edge=horizontal ? (perimeter>0 ? bounds.Top : bounds.Bottom) : (perimeter>0 ? bounds.Right : bounds.Left);
            var rails=DrawingAnnotationRules.ChainRails(edge,perimeter,Offset).Where(Fits).ToArray();
            if(rails.Length==0) return false;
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
                        if(mark==null && AddCenterMark(geometry.View,p,extend:true))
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
        if (crowded && !geometry.LinkedLocations)
        {
            var outer=horizontal ? bounds.Top+3*Offset : bounds.Right+3*Offset;
            if (Fits(outer)) return WriteOrdinateRow(geometry,datum,ordered,horizontal,outer);
        }
        var fitsPreferred=Fits(preferred);
        var fitsAlternate=Fits(alternate);
        if (!fitsPreferred && !fitsAlternate) return false;
        if (fitsPreferred && fitsAlternate && holes.Length>=4)
        {
            // 两组都选择同一命名实体为首项。先分排再去重，保留各排的零点和同站不同孔。
            var sides=OrdinateSides(geometry,holes,horizontal);
            if ((geometry.LinkedLocations || DrawingAnnotationRules.PreferChain(holes.Length)) && sides.All(side=>side==0) &&
                ordered.Length==holes.Length && ordered.Zip(ordered.Skip(1),(a,b)=>Math.Abs(Coordinate(a,horizontal)-Coordinate(b,horizontal))>
                    DrawingAnnotationRules.StationTolerance*geometry.Scale).All(unique=>unique))
            {
                holes=ordered;
                sides=DrawingAnnotationRules.PerimeterSides(holes.Select(h=>(Coordinate(h,horizontal),Coordinate(h,!horizontal))).ToArray(),
                    horizontal ? (bounds.Bottom+bounds.Top)/2 : (bounds.Left+bounds.Right)/2);
            }
            Anchor[] Side(int side)=>holes.Where((hole,i)=>sides[i]==side && !Close(origin,Coordinate(hole,horizontal)))
                .OrderBy(hole=>Coordinate(hole,horizontal)).ToArray();
            var lower=Side(-1);
            var upper=Side(1);
            if (lower.Length>0 && upper.Length>0)
            {
                var second=AddOrdinateAxis(geometry,datum,upper,horizontal,perimeter:1);
                var first=AddOrdinateAxis(geometry,datum,lower,horizontal,perimeter:-1);
                return first && second;
            }
        }
        if(geometry.LinkedLocations)
        {
            var side=fitsPreferred ? (horizontal?-1:1) : (horizontal?1:-1);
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
            IDisplayDimension[] Added() => Dimensions(geometry.View).Where(dim => IsOrdinate(dim) &&
                !before.Contains(dim.GetDimension2(0)?.FullName)).ToArray();
            var added=Added();
            if(result==0 && added.Length==0)
            {
                document.GraphicsRedraw2();
                added=Added();
            }
            PluginDiagnosticLog.Record("工程图坐标基准", geometry.View.GetName2() + " · " + direction +
                (byView?" · 视图选取":pen.HasValue?" · 移位":stations[0].Entity is ICenterMark?" · 中心标记":atEnd ? (reverse?" · 同站孔口":" · 端点"):"") + " · 原生返回 " + result + "，坐标 " + added.Length + "，目标孔位 " + stations.Count + "。");
            var distances = stations.Select(hole => Math.Abs(Coordinate(hole, horizontal) - origin) / geometry.Scale).ToArray();
            var names=new HashSet<string>(added.Select(d=>DrawingAnnotationRules.OrdinateKey(d.GetDimension2(0)?.FullName)));
            if (result == 0 && names.Count==added.Length && !names.Any(string.IsNullOrWhiteSpace) &&
                OrdinateValuesMatch(added, (int)kind, distances))
            {
                foreach (var dimension in added.Where(d => d.Type2 == (int)kind && !d.Jogged)) dimension.AutoJogOrdinate();
                verifiedOrdinateAxes.Add((geometry.View.GetName2(), (int)kind, distances,stations.Select(p=>Coordinate(p,horizontal)).ToArray(),names,origin));
                return true;
            }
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
