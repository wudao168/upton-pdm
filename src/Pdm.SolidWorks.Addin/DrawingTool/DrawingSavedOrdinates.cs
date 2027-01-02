using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using Rules = Upton.Pdm.SolidWorks.Drawing.DrawingAnnotationRules;

namespace Upton.Pdm.SolidWorks.Drawing;

internal sealed partial class DrawingDimensioner
{
    // D222 复核已有链时没有生成时的计划。先按原生归属、方向和箭尖基线分组，
    // 再从实际顶点/直边/孔口独立取得零点和站位。不能从标称读数猜选几何。
    internal static string NativeRailOwner(string selection,string viewName=null)
    {
        var parts=selection?.Split('@');
        if(parts?.Length==2 && !string.IsNullOrWhiteSpace(parts[0]) && !string.IsNullOrWhiteSpace(viewName) &&
            parts[1]==viewName) return viewName;
        return parts?.Length==3 && parts[1].Length>0 &&
            (parts[2].EndsWith(".SLDDRW",StringComparison.OrdinalIgnoreCase) ||
             parts[2].EndsWith(".Drawing",StringComparison.OrdinalIgnoreCase)) ? parts[1]+"@"+parts[2] : null;
    }

    private sealed class SavedStation
    {
        internal IDisplayDimension Dimension;
        internal string Owner,Name;
        internal int Axis;
        internal double Rail,Tip,Reading;
        internal double[] Positions;
        internal bool Jogged;
    }

    internal static void ReviewSavedOrdinates(DrawingReadback page,List<string> findings,
        System.Threading.CancellationToken stop)
    {
        foreach(var view in page.Views)
        {
            stop.ThrowIfCancellationRequested();
            if(!page.ViewOnPaper(view) || page.UnverifiedDerived.Contains(view) || page.LegacyCoordinatePage(view)) continue;
            var candidates=page.Dimensions(view).Where(d=>!page.OrdinateCoverageNames.ContainsKey(d) &&
                IsOrdinateType(page.Kind(d))).ToArray();
            if(candidates.Length==0) continue;
            var prefix=page.ViewName(view)+" · DC08 ";
            void State(IDisplayDimension d,string name,string reason,bool? ok=null)
            {
                var label=prefix+name;
                page.OrdinateCoverageNames[d]=label;
                page.Coverage.Set(label,ok);
                if(ok==false) page.ParameterConflicts.Add(label+" · "+reason);
                if(ok!=true) findings.Add(label+" · "+reason);
            }
            try
            {
                var matrix=view.ModelToViewTransform?.ArrayData as double[];
                var scale=page.Scale(view);
                var tol=Rules.StationTolerance*scale;
                var box=DrawingBounds.Read(view);
                var eligible=view.ReferencedDocument is IPartDoc && !string.IsNullOrWhiteSpace(view.ReferencedConfiguration) &&
                    matrix?.Length>=13 && scale>0 && Math.Abs(matrix[12]-scale)<1e-8 && box.Valid && !view.IsBroken();
                var rows=new List<SavedStation>();
                var cache=new Dictionary<(object,int),double?>();
                double? Point(object e,int axis)
                {
                    if(e==null) return null;
                    if(!cache.TryGetValue((e,axis),out var p))
                        cache[(e,axis)]=p=AttachedStation(e,matrix,axis,tol,box);
                    return p;
                }
                foreach(var d in candidates)
                {
                    stop.ThrowIfCancellationRequested();
                    var k=page.Kind(d);
                    var axis=k==swDimensionType_e.swHorOrdinateDimension?0:k==swDimensionType_e.swVertOrdinateDimension?1:-1;
                    var name=page.SelectionName(d);
                    var id=(axis==0?"X ":axis==1?"Y ":"方向待核实 ")+Rules.OrdinateKey(name);
                    var owner=NativeRailOwner(name,page.ViewName(view));
                    if(!eligible || axis<0 || owner==null || page.Annotation(d) is not IAnnotation a ||
                        page.Dangling(a) || !page.OnPaper(a) || page.Overridden(d) || !d.ShowDimensionValue ||
                        ReferenceOnly(d,page) || page.StockDimension(view,d) || ModelSketchSource(view,d,a,page) ||
                        d.GetDisplayData() is not IDisplayData data || data.GetArrowHeadCount()!=1 ||
                        data.GetArrowHeadAtIndex2(0) is not double[] {Length:>=2} tip)
                    {
                        State(d,id,"方向、原生归属或站位引用未核实。");
                        continue;
                    }
                    var reading=page.Value(d);
                    var refs=page.Attached(a);
                    var positions=refs.Select(e=>Point(e,axis)).Where(x=>x.HasValue).Select(x=>x.Value).ToArray();
                    if(double.IsNaN(reading) || positions.Length==0 || positions.Length!=refs.Length)
                    {
                        State(d,id,"单位、显示数值或实体落点未读全。");
                        continue;
                    }
                    rows.Add(new SavedStation{Dimension=d,Name=id,Axis=axis,Owner=owner,Tip=tip[axis],Rail=tip[1-axis],
                        Reading=reading,Positions=positions,Jogged=d.Jogged});
                }
                foreach(var group in rows.GroupBy(r=>(r.Axis,r.Owner)))
                {
                    var zeros=group.Where(r=>r.Reading==0 && !r.Jogged).ToArray();
                    foreach(var r in group)
                    {
                        var origins=zeros.Where(z=>Math.Abs(z.Rail-r.Rail)<=Rules.StationTolerance).Take(2).ToArray();
                        if(origins.Length!=1)
                        {
                            State(r.Dimension,r.Name,"未能确认同组唯一的实体零点。");
                            continue;
                        }
                        var origin=origins[0];
                        var zero=origin.Tip;
                        if(!origin.Positions.Any(x=>Math.Abs(x-zero)<=tol))
                        {
                            State(r.Dimension,r.Name,"零点箭尖与实体基准不一致，请核对原图。",
                            r==origin && origin.Positions.Max()-origin.Positions.Min()<=tol?false:null);
                            continue;
                        }
                        var targets=r.Positions.Where(x=>Math.Abs(x-zero)>tol).ToArray();
                        if(r!=origin && (targets.Length==0 || targets.Max()-targets.Min()>tol))
                        {
                            State(r.Dimension,r.Name,"该站目标实体无法唯一确认。");
                            continue;
                        }
                        var target=r==origin?zero:targets[0];
                        if(!r.Jogged && Math.Abs(target-r.Tip)>tol)
                    {
                        State(r.Dimension,r.Name,"站位箭尖与唯一附着实体不一致，目标 "+Millimetres(target)+
                            "，箭尖 "+Millimetres(r.Tip),false);
                        continue;
                    }
                    var expected=(target-zero)/scale;
                        var ok=Rules.SameStationReading(Math.Abs(expected),Math.Abs(r.Reading)) &&
                            (r.Reading>=0 || expected<0);
                        if(!ok)
                        {
                            var reason="实体站距 "+Millimetres(Math.Abs(expected))+"，显示 "+Millimetres(r.Reading)+"，请核对基准、比例和显示精度。";
                            State(r.Dimension,r.Name,reason,page.ConflictingOrdinate(r.Dimension,expected,r.Reading)?false:null);
                            continue;
                        }
                        State(r.Dimension,r.Name,"",true);
                        var kind=r.Axis==0?swDimensionType_e.swHorOrdinateDimension:swDimensionType_e.swVertOrdinateDimension;
                        page.OrdinateDirections[r.Dimension]=(int)kind;
                        page.CheckedOrdinates[r.Dimension]=((int)kind,zero,target);
                    }
                }
            }
            catch(COMException e) when(!Rules.IsDraftDisconnect(e.ErrorCode))
            {
                PluginDiagnosticLog.Record("已有坐标链核对",e.ToString());
                foreach(var d in candidates.Where(c=>!page.OrdinateCoverageNames.ContainsKey(c)))
                    State(d,Array.IndexOf(candidates,d)+" 号站","原生坐标读取中断，请核对该站引用。");
            }
        }
    }
}
