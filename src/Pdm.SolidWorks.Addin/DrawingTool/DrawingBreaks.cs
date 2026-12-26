using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using Rules=Upton.Pdm.SolidWorks.Drawing.DrawingAnnotationRules;

namespace Upton.Pdm.SolidWorks.Drawing;

internal sealed class DrawingBreakFallback : Exception
{
    internal DrawingBreakFallback(string message):base(message) {}
}

internal static partial class DrawingAnnotationRules
{
    // BR07 swLineFontBreakLineStyle 是线型，不是 InsertBreak3 的断裂形状。
    internal static int? BreakStyle(IModelDoc2 document,IEnumerable<IView> templateViews)
    {
        try
        {
            var styles=new HashSet<int>();
            foreach(var v in templateViews)
                if(v.GetBreakLines() is object[] lines)
                    foreach(var line in lines.OfType<IBreakLine>()) styles.Add(line.Style);
            // 也接受正式模板显式给出的断裂线形式。没有依据时保留完整投影。
            var properties=document.Extension.CustomPropertyManager[""];
            if(properties!=null)
            {
                properties.Get4("断裂线形式",false,out var raw,out var resolved);
                var text=(string.IsNullOrWhiteSpace(resolved)?raw:resolved)?.Trim();
                if(!string.IsNullOrEmpty(text))
                {
                    var shape=text switch
                    {
                        "直线"=>swBreakLineStyle_e.swBreakLine_Straight,
                        "锯齿线"=>swBreakLineStyle_e.swBreakLine_ZigZag,
                        "曲线"=>swBreakLineStyle_e.swBreakLine_Curve,
                        "小锯齿线"=>swBreakLineStyle_e.swBreakLine_SmallZigZag,
                        "不规则线"=>swBreakLineStyle_e.swBreakLine_Jagged,
                        _=>Enum.TryParse<swBreakLineStyle_e>(text,true,out var parsed)?parsed:(swBreakLineStyle_e)(-1)
                    };
                    styles.Add((int)shape);
                }
            }
            return styles.Count==1 && Enum.IsDefined(typeof(swBreakLineStyle_e),styles.First())?(int?)styles.First():null;
        }
        catch(COMException ex) when(!IsDraftDisconnect(ex.ErrorCode))
        { PluginDiagnosticLog.Record("断裂线模板依据",ex.ToString()); return null; }
    }
}

internal sealed partial class DrawingDimensioner
{
    private sealed class BreakProjection
    {
        internal string Name;
        internal int Centers;
        internal readonly HashSet<string> Visible=new(StringComparer.Ordinal);
        internal int Direction,Style;
        internal double Gap;
        internal (double A,double B)[] Cuts;
        internal readonly Dictionary<string,(double Value,string Reference)> Measures=new();
    }
    private readonly List<BreakProjection> plannedBreaks=new();
    internal bool HasLongBreak=>plannedBreaks.Count!=0;
    private string breakTotal;
    private static int BreakCenters(IView view,DrawingReadback read=null)
    {
        if(view.GetCenterLineCount()<=0) return 0;
        if(view.GetCenterLines() is not object[] lines) return -1;
        return lines.OfType<ICenterLine>().Count(l=>l.GetAnnotation() is IAnnotation a && !a.IsDangling() &&
            a.Visible!=(int)swAnnotationVisibilityState_e.swAnnotationHidden && (read==null || read.OnPaper(a)));
    }
    // BR12～14、17 断裂线和字框均取纸面坐标。孔口只对照同配置原始投影，绝不反算缩短后的实体尺寸。
    private void CheckBrokenContent(IView view,double[] matrix,double[] cuts,int axis,string label,List<string> findings)
    {
        bool Within(double a,double b)
        {
            for(int i=0;i+1<cuts.Length;i+=2)
                if(Math.Min(a,b)<cuts[i+1]-Rules.StationTolerance && Math.Max(a,b)>cuts[i]+Rules.StationTolerance) return true;
            return false;
        }
        var visible=audit.Dimensions(view).Where(d=>Qualified(view,d)).ToArray();
        var refs=new HashSet<object>();
        foreach(var d in visible)
        {
            var note=audit.Annotation(d);
            refs.UnionWith(audit.Attached(note));
            if(note.GetPosition() is double[] p && p.Length>=2 && Within(p[axis],p[axis]))
                findings.Add(label+"BR12 「"+Rules.FindingLabel(CheckedText(d))+"」的文字位于省略范围，请核对所在端。");
        }
        if(view.ReferencedDocument is not IModelDoc2 model || model is not IPartDoc part ||
            !string.Equals(model.ConfigurationManager.ActiveConfiguration?.Name,view.ReferencedConfiguration,StringComparison.OrdinalIgnoreCase) ||
            part.GetBodies2((int)swBodyType_e.swSolidBody,true) is not object[] bodies) return;
        var affected=new HashSet<IFace2>();
        bool round=false;
        foreach(var solid in bodies.OfType<IBody2>())
        foreach(var f in (solid.GetFaces() as object[]??Array.Empty<object>()).OfType<IFace2>())
        {
            stop.ThrowIfCancellationRequested();
            if(f.GetSurface() is not ISurface s || !s.IsCylinder() || s.CylinderParams is not double[] shaft || shaft.Length<7) continue;
            if(!f.FaceInSurfaceSense())
            {
                if(AxialProjection(view,shaft,out var horizontal,out _) && horizontal==(axis==0)) round=true;
                continue;
            }
            foreach(var ring in CircleEdges(f))
            {
                if(Rules.ProjectPoint(ring.Circle,matrix) is not double[] q || q.Length<2) continue;
                var r=ring.Circle[6]*view.ScaleDecimal;
                if(!Within(q[axis]-r,q[axis]+r)) continue;
                if(affected.Add(f))
                {
                    var station=refs.Contains(ring.Edge) || refs.Contains(f);
                    findings.Add(label+(station?"BR13 孔口引用与断裂范围相交，请核对孔位可见性。":
                        "BR13/14 省略区疑似包含未关联孔口，请核对孔排、首末孔、孔距和数量。"));
                }
            }
        }
        if(affected.Count>0) audit.Coverage.Set(label+"BR13/14 省略区 "+affected.Count+" 处孔壁的定位及可见性",null);
        if(round)
        {
            var centers=BreakCenters(view,audit);
            if(centers<=0) findings.Add(label+"BR17 未核实断裂两端的可打印中心线及轴线连续性。");
            audit.Coverage.Set(label+"BR17 断裂轴段中心线及同轴关系",centers>0 && view.GetCenterLineCount()==centers?true:null);
        }
    }
    private double breakLength;

    private static bool CutProof(IView view,BreakProjection plan)
    {
        if(!view.IsBroken() || !(view.BreakLineGap>0) || view.GetBreakLines() is not object[] raw || raw.Length!=plan.Cuts.Length ||
            Math.Abs(view.BreakLineGap-plan.Gap)>Rules.StationTolerance) return false;
        var cuts=raw.OfType<IBreakLine>().OrderBy(l=>l.GetPosition(0)).ToArray();
        return cuts.Length==raw.Length && cuts.Select((line,i)=>line.Orientation==plan.Direction &&
            line.Style==plan.Style && Math.Abs(line.GetPosition(0)-plan.Cuts[i].A)<=Rules.StationTolerance &&
            Math.Abs(line.GetPosition(1)-plan.Cuts[i].B)<=Rules.StationTolerance).All(valid=>valid);
    }

    // BR10/11 保存跨断裂尺寸的实际关联和值，不使用缩短后的纸面距离。快照不持有 COM 引用。
    private static string ModelReferenceKey(IModelDoc2 model,object[] refs)
    {
        if(refs==null || refs.Length<2) return null;
        var ids=new List<string>();
        foreach(var e in refs)
        {
            if(e is not (IEdge or IVertex or IFace2) || model.Extension.GetPersistReference3(e) is not byte[] {Length:>0} bytes)
                return null;
            ids.Add(Convert.ToBase64String(bytes));
        }
        return string.Join("|",ids.OrderBy(k=>k,StringComparer.Ordinal));
    }

    private static double BreakNeed(IView front,IView[] group,IReadOnlyList<DrawingDimensionLabel> labels,
        DrawingBounds frame,DrawingBounds titleBox,DrawingBounds[] reserved,bool horizontal,double padding)
    {
        var edges=group.Where(v=>!DrawingSheetLayout.Isometric(v)).ToDictionary(v=>v,DrawingBounds.Read);
        if(!edges.TryGetValue(front,out var box) || !box.Valid) return 0;
        double Need(DrawingBounds b)=>horizontal?Math.Max(frame.Left-b.Left,b.Right-frame.Right):
            Math.Max(frame.Bottom-b.Bottom,b.Top-frame.Top);
        bool Obstructed(DrawingBounds b)=>titleBox.Valid && b.Intersects(titleBox,0) ||
            reserved!=null && reserved.Any(x=>x.Valid && b.Intersects(x,0)) ||
            edges.Any(x=>x.Key!=front && x.Value.Valid && b.Intersects(x.Value,0));
        double need=Math.Max(Obstructed(box)?padding:0,Need(box));
        foreach(var label in labels.Where(x=>x.View==front))
        {
            var bounds=label.Envelope;
            need=Math.Max(need,Need(bounds));
            if(Obstructed(bounds))
                need=Math.Max(need,padding);
        }
        return need;
    }

    internal bool TryLongBreak(IDrawingDoc drawing,IView front,IView[] views,IReadOnlyList<DrawingDimensionLabel> labels,
        DrawingBounds frame,DrawingBounds[] reserved,Func<int?> readStyle,List<string> findings)
    {
        if(front==null || !frame.Valid || front.ReferencedDocument is not IModelDoc2 model || model is not IPartDoc ||
            front.IsBroken() || front.IsCropped() || front.IsFlatPatternView() || front.GetBaseView()!=null ||
            Stock?.HasWelds==true || Stock?.NeedsTable==true) return false;
        bool attempted=false;
        bool Keep(string why)
        {
            findings.Add("BR20 "+why+"，保留完整视图。");
            return false;
        }
        try
        {
            var box=DrawingBounds.Read(front);
            if(!box.Valid) return false;
            // 先用已排版的实际外框判断是否需要缩短，再读实体极点。
            var initialNeed=BreakNeed(front,views,labels,frame,title,reserved,box.Width>=box.Height,pitch.First);
            if(initialNeed<=Rules.StationTolerance) return false;
            var scale=front.ScaleDecimal;
            if(!(scale>0) || front.ModelToViewTransform?.ArrayData is not double[] matrix ||
                !SolidExtent(front,matrix,0,out var x0,out var x1) || !SolidExtent(front,matrix,1,out var y0,out var y1)) return false;
            bool horizontal=x1-x0>=y1-y0;
            int along=horizontal?0:1;
            double low=horizontal?x0:y0,high=horizontal?x1:y1,shortSide=horizontal?y1-y0:x1-x0;
            if(!(shortSide>0) || (high-low)/shortSide<Rules.LongBreakRatio) return false;
            double need=horizontal==(box.Width>=box.Height)?initialNeed:
                BreakNeed(front,views,labels,frame,title,reserved,horizontal,pitch.First);
            if(need<=Rules.StationTolerance) return false;
            var style=readStyle();
            if(!style.HasValue) return Keep("未能从正式模板确定断裂线形式");
            int axis=Rules.ViewAxis(matrix,along);
            if(axis==0 || front.Position is not double[] {Length:>=2} origin) return Keep("主视长轴或原点未核实");
            // 装饰螺纹可能不产生实体边线。无法单独证明加工范围时保护整个投影。
            if(model.FeatureManager.GetFeatures(false) is not object[] features ||
                features.OfType<IFeature>().Any(f=>f.GetTypeName2() is "CosmeticThread" or "Thread" or "ThreadFeature"))
                return Keep("无法排除螺纹加工范围与省略段重叠");
            bool coil=SpringScope(front) && Spring.Kind=="压簧";
            if(Spring!=null && (!coil || !horizontal)) return Keep("弹簧简化条件不满足");
            var total=ReadLinearSpans(front).FirstOrDefault(s=>s.Horizontal==horizontal &&
                Rules.MeasuredExtremes(s.Start,s.End,low,high,scale) && !s.Dimension.GetOverride() &&
                s.Dimension.ShowDimensionValue && !ReferenceOnly(s.Dimension) && !ModelSketchSource(front,s.Dimension,s.Annotation,null) &&
                Math.Abs(Math.Abs(ReadValue(s.Dimension))-(high-low)/scale)<=Rules.StationTolerance);
            if(total==null) return Keep("未取得两端真实极点的原生总长");
            var linked=new List<IView>{front};
            foreach(var v in views.Where(v=>v!=front && !DrawingSheetLayout.Isometric(v)))
            {
                if(v.GetSection()!=null || v.GetDetail()!=null || v.IsCropped() || v.IsBroken() || Auxiliary(v) ||
                    v.ReferencedConfiguration!=front.ReferencedConfiguration || !Equals(v.ReferencedDocument,model) ||
                    v.ModelToViewTransform?.ArrayData is not double[] m) return Keep("存在独立视图或派生引用");
                if(Math.Abs(Rules.ViewAxis(m,2))==Math.Abs(axis)) continue;
                if(Rules.ViewAxis(m,along)!=axis || Math.Abs(v.ScaleDecimal-scale)>1e-9 ||
                    v.Position is not double[] {Length:>=2} vo || Math.Abs(vo[along]-origin[along])>Rules.StationTolerance ||
                    !SolidExtent(v,m,along,out var a,out var b) || Math.Abs(a-low)>Rules.StationTolerance ||
                    Math.Abs(b-high)>Rules.StationTolerance) return Keep("同向投影未能同步对齐");
                linked.Add(v);
            }
            var gap=front.BreakLineGap;
            if(!(gap>0) || linked.Any(v=>Math.Abs(v.BreakLineGap-gap)>Rules.StationTolerance ||
                v.GetCThreadCount()>0 || v.GetSectionLineCount2(out _)!=0 ||
                v.GetBreakOutSectionCount()>0 || v.GetBreakLines() is object[] old && old.Length>0 ||
                v.GetWeldSymbols() is object[] welds && welds.Length>0 || v.GetNotes() is object[] notes && notes.Length>0 ||
                v.GetDatumOriginCount()>0 || v.GetGTolCount()>0 || v.GetDatumTagCount()>0 || v.GetDatumTargetSymCount()>0 ||
                v.GetSFSymbolCount()>0)) return Keep("间距、定位基准或局部加工范围未核实");
            var clearance=Math.Max(pitch.First,gap);
            var windows=new List<(double A,double B)>();
            if(coil)
            {
                if(linked.Count!=1 || !Spring.BreakWindow(front,matrix,low,high,labels,clearance,out var a,out var b))
                    return Keep("未核实弹簧的等节距空段与自由长度");
                windows.Add((a,b));
            }
            else
            {
                // 统一以第一列表示长轴。所有视图必须能使用相同的安全省略区。
                var oriented=(double[])matrix.Clone();
                if(!horizontal) for(int j=0;j<12;j+=3) (oriented[j],oriented[j+1])=(oriented[j+1],oriented[j]);
                if(!StockWindows(front,oriented,low,high,labels,linked,horizontal,windows))
                    return Keep("未找到足够的等截面安全区");
            }
            var selected=new List<(double A,double B)>();
            double freed=0;
            foreach(var w in windows.OrderByDescending(w=>w.B-w.A))
            {
                if(w.B-w.A<=2*clearance) continue;
                selected.Add((w.A-origin[along],w.B-origin[along]));
                freed+=w.B-w.A-gap;
                if(freed>=2*need+clearance) break;
            }
            if(freed<2*need+clearance) return Keep("省略后仍不能保证版面净空");
            var cuts=selected.OrderBy(w=>w.A).ToArray();
            var direction=(int)(horizontal?swBreakLineOrientation_e.swBreakLineVertical:swBreakLineOrientation_e.swBreakLineHorizontal);
            breakLength=(high-low)/scale;
            breakTotal=total.Dimension.GetNameForSelection();
            foreach(var v in linked)
            {
                var plan=new BreakProjection{Name=v.GetName2(),Direction=direction,Style=style.Value,Gap=gap,Cuts=cuts};
                plan.Centers=BreakCenters(v);
                var dims=Dimensions(v).ToArray();
                if(plan.Centers<0 || dims.Length>240 || dims.Any(IsOrdinate)) return Keep("中心线或定位尺寸无法逐项核实");
                foreach(var d in dims)
                {
                    if(d.GetAnnotation() is not IAnnotation a || a.IsDangling()) return Keep("存在未核实的尺寸引用");
                    if(a.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden) continue;
                    var name=d.GetNameForSelection();
                    if(string.IsNullOrEmpty(name) || !plan.Visible.Add(name)) return Keep("可见尺寸未能唯一识别");
                }
                foreach(var s in ReadLinearSpans(v,dims).Where(s=>s.Horizontal==horizontal))
                {
                    var key=s.Dimension.GetNameForSelection();
                    if(string.IsNullOrWhiteSpace(key) || plan.Measures.ContainsKey(key) ||
                        ModelReferenceKey(model,SheetRefs(s.Dimension)) is not string refs) return Keep("轴向尺寸实体未能逐一对应");
                    var value=Math.Abs(ReadValue(s.Dimension));
                    if(!(value>0) || Math.Abs(value-(s.End-s.Start)/scale)>Rules.StationTolerance)
                        return Keep("轴向尺寸无法与原模型对应");
                    plan.Measures.Add(key,(value,refs));
                }
                plannedBreaks.Add(plan);
            }
            if(string.IsNullOrEmpty(breakTotal) || !plannedBreaks[0].Measures.ContainsKey(breakTotal)) return Keep("总长引用不完整");
            for(int i=0;i<linked.Count;i++)
            {
                stop.ThrowIfCancellationRequested();
                var v=linked[i];
                document.ClearSelection2(true);
                attempted=true;
                if(!v.IsBroken() && !(v.GetBreakLines() is object[] existing && existing.Length>0))
                    foreach(var cut in cuts)
                        if(v.InsertBreak3(direction,cut.A,cut.B,style.Value,0,false)==null)
                            throw new DrawingBreakFallback("未能插入模板断裂线");
                if(!v.IsBroken())
                {
                    document.ClearSelection2(true);
                    if(!document.Extension.SelectByID2(v.GetName2(),"DRAWINGVIEW",0,0,0,false,0,null,0))
                        throw new DrawingBreakFallback("未能确定断裂视图");
                    drawing.BreakView();
                }
                if(!CutProof(v,plannedBreaks[i])) throw new DrawingBreakFallback("原生断裂位置、间距或形式不符");
            }
            if(views.Except(linked).Any(v=>v.IsBroken())) throw new DrawingBreakFallback("断裂影响了其他投影");
            return true;
        }
        catch(COMException ex) when(!Rules.IsDraftDisconnect(ex.ErrorCode))
        {
            RecordNativeAnnotation("断裂视图",front,ex);
            if(attempted) throw new DrawingBreakFallback("断裂结果未核实");
            return Keep("原生断裂条件未能核实");
        }
        finally
        {
            if(attempted) document.ClearSelection2(true);
            else plannedBreaks.Clear();
        }
    }

    internal void CheckBreakLayout(IView[] views,IReadOnlyList<DrawingDimensionLabel> labels,DrawingBounds frame,DrawingBounds[] reserved)
    {
        foreach(var plan in plannedBreaks)
        {
            var view=views.FirstOrDefault(v=>v.GetName2()==plan.Name);
            if(view==null) throw new DrawingBreakFallback("断裂排版后未找到原投影");
            bool horizontal=plan.Direction==(int)swBreakLineOrientation_e.swBreakLineVertical;
            if(BreakNeed(view,views,labels,frame,title,reserved,horizontal,pitch.First)>Rules.StationTolerance ||
                labels.Any(a=>a.View==view && labels.Any(b=>a.LayoutContact(b))))
                throw new DrawingBreakFallback("断裂后尺寸仍超出可用范围或相互干涉");
        }
    }

    internal void VerifyLongBreak(DrawingReadback read)
    {
        if(plannedBreaks.Count==0) return;
        try
        {
            double? station=null;
            foreach(var plan in plannedBreaks)
            {
                var candidates=read.Views.Where(v=>read.ViewName(v)==plan.Name).ToArray();
                if(candidates.Length!=1 || !CutProof(candidates[0],plan) || !read.ViewOnPaper(candidates[0]) ||
                    candidates[0].ReferencedDocument is not IModelDoc2 model ||
                    candidates[0].Position is not double[] {Length:>=2} origin)
                    throw new DrawingBreakFallback("断裂投影、位置或显示状态发生变化");
                var view=candidates[0];
                if(view.GetBreakLines() is not object[] breaks || breaks.OfType<IBreakLine>().Any(l=>!read.Layers.Read(l.Layer).Usable))
                    throw new DrawingBreakFallback("断裂线不可见或不可打印");
                var index=plan.Direction==(int)swBreakLineOrientation_e.swBreakLineVertical?0:1;
                if(station.HasValue && Math.Abs(station.Value-origin[index])>Rules.StationTolerance)
                    throw new DrawingBreakFallback("对应投影的断裂位置失去对齐");
                station=origin[index];
                if(view.ModelToViewTransform?.ArrayData is not double[] matrix || !SolidExtent(view,matrix,index,out var low,out var high) ||
                    !(view.ScaleDecimal>0) || Math.Abs((high-low)/view.ScaleDecimal-breakLength)>Rules.StationTolerance)
                    throw new DrawingBreakFallback("断裂总长与模型真实范围不符");
                var actual=read.Dimensions(view).ToLookup(d=>read.SelectionName(d));
                if(BreakCenters(view,read)<plan.Centers || plan.Visible.Any(name=>actual[name].Count()!=1 ||
                    read.Annotation(actual[name].First()) is not IAnnotation note || !read.OnPaper(note) || read.Dangling(note) ||
                    note.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden))
                    throw new DrawingBreakFallback(plan.Name+" 的原尺寸或中心线缺失、不可打印或失联");
                foreach(var pair in plan.Measures)
                {
                    var dim=actual[pair.Key].ToArray();
                    if(dim.Length!=1 || read.Annotation(dim[0]) is not IAnnotation a || read.Dangling(a) ||
                        read.Overridden(dim[0]) || !dim[0].ShowDimensionValue ||
                        ModelReferenceKey(model,read.Attached(a))!=pair.Value.Reference ||
                        !(Math.Abs(Math.Abs(read.Value(dim[0]))-pair.Value.Value)<=Rules.StationTolerance))
                        throw new DrawingBreakFallback(plan.Name+" 的轴向尺寸「"+pair.Key+"」发生变化或失联");
                }
                if(plan==plannedBreaks[0])
                    read.Coverage.Set(plan.Name+" · BR10 真实总长 "+Millimetres(breakLength)+" · "+breakTotal,true);
            }
            if(read.Views.Any(v=>v.IsBroken() && !plannedBreaks.Any(p=>p.Name==read.ViewName(v))))
                throw new DrawingBreakFallback("断裂影响其他投影或轴测图");
        }
        catch(COMException ex) when(!Rules.IsDraftDisconnect(ex.ErrorCode))
        {
            PluginDiagnosticLog.Record("断裂关联复核",ex.ToString());
            throw new DrawingBreakFallback("断裂位置及尺寸关联无法确认");
        }
    }

    // 历史图只按当前实体和原生标注复核，不以投影短缩量推回设计值。
    private void ReviewBrokenViews(IView[] views,List<string> findings)
    {
        var groups=new Dictionary<(string Path,string Config,int Page,int Axis),List<(IView View,double[] Cuts)>>();
        foreach(var v in views)
        {
            stop.ThrowIfCancellationRequested();
            if(!v.IsBroken()) continue;
            var label=audit.ViewName(v)+" · ";
            if(DrawingSheetLayout.Isometric(v))
            { findings.Add(label+"BR18 轴测图优先保留完整外形，请核对断裂。"); continue; }
            if(v.GetBreakLines() is not object[] lines || lines.Length==0 || lines.Any(x=>x is not IBreakLine) ||
                v.ModelToViewTransform?.ArrayData is not double[] matrix || v.Position is not double[] {Length:>=2} pos ||
                !(v.ScaleDecimal>0))
            { findings.Add(label+"BR19 未取得完整断裂信息，请核对总长和引用。"); continue; }
            foreach(var group in lines.Cast<IBreakLine>().GroupBy(x=>x.Orientation))
            {
                var axis=group.Key==(int)swBreakLineOrientation_e.swBreakLineVertical?0:1;
                int direction=Rules.ViewAxis(matrix,axis);
                if(direction==0 || !SolidExtent(v,matrix,axis,out var low,out var high))
                { findings.Add(label+"BR10 未核实长轴方向和模型两端，请复核总长。"); continue; }
                var cuts=group.OrderBy(l=>l.GetPosition(0)).SelectMany(l=>new[]{l.GetPosition(0)+pos[axis],l.GetPosition(1)+pos[axis]}).ToArray();
                if(!(v.BreakLineGap>0) || cuts.Where((c,i)=>i>0 && !(c>cuts[i-1])).Any() ||
                    group.Any(l=>!audit.Layers.Read(l.Layer).Usable))
                    findings.Add(label+"BR07/08 请核对断裂线位置、间距和可打印状态。");
                if(!audit.PageNumbers.TryGetValue(v,out var sheet))
                {
                    findings.Add(label+"BR09 未核实断裂视图所属图页，请核对对应投影。");
                    continue;
                }
                var key=(v.GetReferencedModelName(),v.ReferencedConfiguration,sheet,direction);
                if(!groups.TryGetValue(key,out var family)) groups[key]=family=new();
                family.Add((v,cuts));
                if(cuts.Length>0 && cuts.Length%2==0 && !cuts.Any(double.IsNaN))
                    CheckBrokenContent(v,matrix,cuts,axis,label,findings);
                if(!audit.Historical) continue;
                var length=(high-low)/v.ScaleDecimal;
                var kinds=axis==0?swDimensionType_e.swHorLinearDimension:swDimensionType_e.swVertLinearDimension;
                var candidates=audit.Dimensions(v).Where(d=>audit.Kind(d)==kinds && Qualified(v,d) &&
                    audit.Attached(audit.Annotation(d)).Length>=2 && Math.Abs(Math.Abs(audit.Value(d))-length)<=Rules.StationTolerance).ToArray();
                if(v.GetBaseView()==null && candidates.Length==0)
                    findings.Add(label+"BR10 未核实断裂后两端关联的真实总长 "+Millimetres(length)+"，请检查尺寸。");
                findings.Add(label+"BR19 请核对省略区内的孔槽、变截面、端部加工及中心线，确认跨段尺寸保持模型关联。");
            }
        }
        // 同一零件可能有多页。只对照同页的纵向标准母子投影，端视、剖面及放大图不跟随断裂。
        foreach(var entry in groups)
        {
            var family=entry.Value;
            foreach(var peer in views.Where(v=>audit.PageNumbers.TryGetValue(v,out var pageNo) &&
                pageNo==entry.Key.Page && audit.ViewOnPaper(v) && !v.IsBroken() && !DrawingSheetLayout.Isometric(v) &&
                family.Any(f=>Equals(v.GetBaseView(),f.View) || Equals(f.View.GetBaseView(),v))))
            {
                if(peer.GetSection()!=null || peer.GetDetail()!=null || peer.IsCropped() || Auxiliary(peer) ||
                    !DrawingDerivedViews.SameSource(peer,family[0].View) ||
                    peer.ModelToViewTransform?.ArrayData is not double[] transform ||
                    Rules.ViewAxis(transform,0)!=entry.Key.Axis && Rules.ViewAxis(transform,1)!=entry.Key.Axis) continue;
                findings.Add(audit.ViewName(peer)+" · BR09 同页对应纵向投影未同步断裂，请核实端面、孔列及对齐关系。");
            }
        }
        foreach(var family in groups.Values.Where(f=>f.Count>1))
        {
            var first=family[0].Cuts;
            foreach(var item in family.Skip(1))
                if(first.Length!=item.Cuts.Length || first.Where((x,i)=>Math.Abs(x-item.Cuts[i])>Rules.StationTolerance).Any())
                    findings.Add(audit.ViewName(item.View)+" · BR09 对应投影的断裂位置未对齐，请核对同向尺寸及视图比例。");
        }
    }
}
