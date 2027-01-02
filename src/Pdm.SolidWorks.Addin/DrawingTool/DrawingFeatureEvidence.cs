using System;
using System.Collections.Generic;
using System.Linq;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using Rules = Upton.Pdm.SolidWorks.Drawing.DrawingAnnotationRules;

namespace Upton.Pdm.SolidWorks.Drawing;

internal sealed partial class DrawingDimensioner
{
    // DC02/04/05 每次只索引同一模型、配置下的有效尺寸。没有尺寸的剖视、
    // 放大图或其他实体的待核实引用均不改变本项的缺失判定。
    private sealed class CoverageIndex
    {
        private sealed class Item
        {
            internal IView View;
            internal double[] Matrix;
            internal object[] References;
            internal int Axis;
            internal LinearSpan Span;
            internal bool Ordinate;
        }
        private readonly List<Item> entries=new();
        private readonly Dictionary<IView,double[]> projections=new();
        private readonly DrawingReadback page;
        internal int StationCount {get;private set;}
        internal CoverageIndex(DrawingReadback readback) { page=readback; }

        internal void Add(IView view,IDisplayDimension[] valid,LinearSpan[] spans)
        {
            var matrix=projections[view]=view.ModelToViewTransform?.ArrayData as double[];
            var measured=spans.ToLookup(s=>s.Dimension);
            foreach(var d in valid)
            {
                var type=page.Kind(d);
                var ordinate=IsOrdinateType(type);
                if(ordinate && page.CheckedOrdinates.ContainsKey(d)) { StationCount++; continue; }
                if(!ordinate && type is not (swDimensionType_e.swHorLinearDimension or swDimensionType_e.swVertLinearDimension
                    or swDimensionType_e.swLinearDimension)) continue;
                var span=measured[d].FirstOrDefault();
                var axis=span!=null ? (span.Horizontal?0:1) :
                    type is swDimensionType_e.swHorOrdinateDimension or swDimensionType_e.swHorLinearDimension ? 0 :
                    type is swDimensionType_e.swVertOrdinateDimension or swDimensionType_e.swVertLinearDimension ? 1 : -1;
                var refs=page.Attached(page.Annotation(d));
                if(refs.Length==0) continue;
                entries.Add(new Item{View=view,Matrix=matrix,Axis=axis,Span=span,References=refs,Ordinate=ordinate});
            }
        }

        // 已确认两个引出实体及实际跨度才可跨视图抵扣。只缺证据时仅影响有共同引用的项目。
        internal bool? Span(ViewGeometry g,bool horizontal,double a,double b,object first,object last,bool location=false)
        {
            if(!projections.TryGetValue(g.View,out var from) || first==null && last==null) return false;
            bool pending=false;
            foreach(var entry in entries)
            {
                var x=first!=null && entry.References.Contains(first);
                var y=last!=null && entry.References.Contains(last);
                if(!x && !y) continue;
                if(!entry.Ordinate && !location && !(x && y)) continue;
                if(!Rules.ProjectLinearStations(from,entry.Matrix,horizontal?0:1,Math.Min(a,b),Math.Max(a,b),
                    out var axis,out var low,out var high))
                {
                    if(!Rules.ValidProjectionFrame(entry.Matrix) || !Rules.ValidProjectionFrame(from)) pending=true;
                    continue;
                }
                if(entry.Axis>=0 && axis!=entry.Axis) continue;
                if(entry.Span==null) { pending=true; continue; }
                if(!Rules.SameLinearExtent(entry.Span.Start,entry.Span.End,low,high,Rules.StationTolerance*entry.Matrix[12])) continue;
                if(x && y && !location && !ReferenceEquals(first,last)) return true;
                if(location) pending=true;
            }
            return pending?(bool?)null:false;
        }

        internal bool? Overall(ViewGeometry g,bool horizontal,double low,double high)
        {
            if(!projections.TryGetValue(g.View,out var from) || !Rules.ValidProjectionFrame(from)) return null;
            var pending=false;
            foreach(var item in entries)
            {
                if(!Rules.ProjectLinearStations(from,item.Matrix,horizontal?0:1,low,high,out var axis,out var lo,out var hi) ||
                    item.Axis>=0 && axis!=item.Axis) continue;
                var tol=Rules.StationTolerance*item.Matrix[12];
                if(item.Span!=null)
                {
                    if(Rules.SameLinearExtent(item.Span.Start,item.Span.End,lo,hi,tol)) return true;
                    continue;
                }
                // 不拿另一条无关的未核准坐标代替外形端点。
                var ends=0;
                foreach(var entity in item.References)
                {
                    if(entity is not IVertex && entity is not IEdge) continue;
                    if(!boxes.TryGetValue(item.View,out var box))
                        boxes[item.View]=box=DrawingBounds.Read(item.View);
                    var key=(item.View,entity,axis);
                    if(!positions.TryGetValue(key,out var point))
                        positions[key]=point=AttachedStation(entity,item.Matrix,axis,tol,box);
                    if(point is not double at) continue;
                    if(Math.Abs(at-lo)<=tol) ends|=1;
                    if(Math.Abs(at-hi)<=tol) ends|=2;
                }
                if(ends==3 || item.Ordinate && ends!=0) pending=true;
            }
            return pending?(bool?)null:false;
        }
        private readonly Dictionary<IView,DrawingBounds> boxes=new();
        private readonly Dictionary<(IView,object,int),double?> positions=new();
    }
}
