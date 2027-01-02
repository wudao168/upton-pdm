using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using Rules=Upton.Pdm.SolidWorks.Drawing.DrawingAnnotationRules;

namespace Upton.Pdm.SolidWorks.Drawing;

internal sealed class DrawingArrayFallback : Exception
{
    internal DrawingArrayFallback(string message):base(message) {}
}

internal sealed partial class DrawingDimensioner
{
    internal bool IndividualStations;
    // 两孔只表达一次真实中心距。只在完整排上识别，不能把已定位或表内孔滤掉再拼成一对。
    private bool SingleHolePair(ViewGeometry view,Anchor[] row,bool horizontal)
    {
        if(row.Length!=2 || !(view.Scale>0) ||
            Math.Abs(Coordinate(row[0],!horizontal)-Coordinate(row[1],!horizontal))>Rules.StationTolerance*view.Scale ||
            Math.Abs(Coordinate(row[0],horizontal)-Coordinate(row[1],horizontal))<=Rules.StationTolerance*view.Scale ||
            row.Any(a=>a.Entity==null || view.Indexed.Any(k=>SameCenter(a,k)))) return false;
        return SameArrayOpening(view,row[0],row[1]) && CompatibleOpeningControls(view,row);
    }

    private IEnumerable<Anchor[]> OrderedHoleLines(ViewGeometry g,Anchor[] actual,bool h)
    {
        if(actual.Length<2 || !(g.Scale>0)) yield break;
        foreach(var indices in Rules.StationRuns(actual.Select(a=>Coordinate(a,!h)).ToArray(),g.Scale))
        {
            if(indices.Length<2) continue;
            stop.ThrowIfCancellationRequested();
            yield return indices.Select(i=>actual[i]).OrderBy(a=>Coordinate(a,h)).ToArray();
        }
    }

    // LA01～11 按纸面坐标和真实比例分排。先取全排再分段，已标站和表内站不能被跳过后拼成新等距组。
    private IEnumerable<(Anchor[] Row,double Step)> LinearRows(ViewGeometry g,Anchor[] actual,bool h)
    {
        var tol=Rules.StationTolerance*g.Scale;
        foreach(var line in OrderedHoleLines(g,actual,h))
        {
            if(line.Length==2)
            {
                if(SingleHolePair(g,line,h))
                    yield return (line,(Coordinate(line[1],h)-Coordinate(line[0],h))/g.Scale);
                continue;
            }
            for(int start=0;start<line.Length;)
            {
                int end=start+1;
                while(end<line.Length && Coordinate(line[end],h)-Coordinate(line[end-1],h)>tol &&
                    SameArrayOpening(g,line[start],line[end])) end++;
                if(end-start>=Rules.MinimumChainHoleCount)
                {
                    var stations=line.Skip(start).Take(end-start).Select(a=>Coordinate(a,h)/g.Scale).ToArray();
                    foreach(var run in Rules.EqualRuns(stations))
                    {
                        var row=line.Skip(start+run.Start).Take(run.Count).ToArray();
                        if(ConfirmRow(g,row,h,out var step)) yield return (row,step);
                    }
                }
                start=end;
            }
        }
    }

    private bool SameArrayOpening(ViewGeometry g,Anchor first,Anchor other)
    {
        if(first.Entity==null || other.Entity==null || first.Entity==other.Entity ||
            Math.Abs(first.Diameter-other.Diameter)>Rules.StationTolerance) return false;
        var seed=Profile(g,first);
        var peer=Profile(g,other);
        if(seed!=null || peer!=null) return SameSpec(seed,peer);
        var a=g.OpeningFor(first);
        var b=g.OpeningFor(other);
        if(a.Face==null || a.Wall==null || b.Wall==null || !ReferenceEquals(a.Face,b.Face)) return false;
        var owner=g.Owner(a.Wall);
        return owner?.GetTypeName2()=="HoleWzd" && ReferenceEquals(owner,g.Owner(b.Wall));
    }

    // 此处只预测普通站数。建表的双门槛和已建立的原生坐标组独立判断。
    private Anchor[] EffectiveArrayStations(ViewGeometry g,Anchor[] holes,Anchor[] pending,bool horizontal,Anchor basis)
    {
        if(IndividualStations || basis.Axis!=null || basis.Entity==null || g.OriginalDimensions.Any(IsOrdinate) ||
            SeparateBodies(g.View) || HasDesignLocation(g,pending,horizontal) || document.GetUserPreferenceIntegerValue(
                (int)swUserPreferenceIntegerValue_e.swUnitsLinear)!=(int)swLengthUnit_e.swMM) return pending;
        var zero=Coordinate(basis,horizontal);
        var tol=Rules.StationTolerance*g.Scale;
        var ids=new HashSet<object>(pending.Select(a=>a.Entity));
        var interior=new HashSet<object>();
        var ends=new HashSet<object>();
        foreach(var run in LinearRows(g,holes,horizontal))
        {
            var row=run.Row;
            if(row.Length<Rules.MinimumChainHoleCount || row.Any(a=>!ids.Contains(a.Entity)) ||
               zero>=Coordinate(row[0],horizontal)-tol && zero<=Coordinate(row.Last(),horizontal)+tol) continue;
            // 两端各计一个有效位置；相邻变距段的转折孔始终保留。
            ends.Add(row[0].Entity);
            ends.Add(row.Last().Entity);
            for(int i=1;i<row.Length-1;i++) interior.Add(row[i].Entity);
        }
        return interior.Count==0?pending:pending.Where(a=>ends.Contains(a.Entity) || !interior.Contains(a.Entity)).ToArray();
    }

    // LA07 已决定双向建链后，首站仍由坐标组定位。先关联真实孔距，再释放该方向的重复站。
    // 同面共站的平行排不重复标跨度，另一方向和同站的轮廓控制仍由各自计划处理。
    private void PlaceLinkedPitches(ViewGeometry g,Anchor[] openings,List<Anchor> points,
        Anchor datum,bool h,List<string> findings,HashSet<object> suppressed)
    {
        if(IndividualStations || datum.Entity==null || datum.Axis!=null || !(g.Scale>0) ||
            openings.Length<Rules.MinimumChainHoleCount || g.OriginalDimensions.Any(IsOrdinate) ||
            SeparateBodies(g.View) || document.GetUserPreferenceIntegerValue(
                (int)swUserPreferenceIntegerValue_e.swUnitsLinear)!=(int)swLengthUnit_e.swMM) return;
        var available=new HashSet<object>(points.Select(p=>p.Entity));
        var zero=Coordinate(datum,h);
        var tol=Rules.StationTolerance*g.Scale;
        var starts=new HashSet<(object Face,long At)>();
        var spans=new HashSet<(object Face,long At)>();
        var shared=new List<(object Face,long At)[]>();
        foreach(var (line,step) in LinearRows(g,openings,h).Where(r=>r.Row.Length>=Rules.MinimumChainHoleCount)
            .OrderByDescending(r=>r.Row.Length))
        {
            stop.ThrowIfCancellationRequested();
            var row=line;
            if(zero>Coordinate(row.Last(),h)+tol) Array.Reverse(row);
            else if(zero>=Coordinate(row[0],h)-tol) continue;
            var first=row[0];
            var last=row.Last();
            var face=g.OpeningFor(first).Face;
            if(face==null || row.Any(p=>!available.Contains(p.Entity) || SkipAutomaticHoleLocation(g,p) ||
                g.Indexed.Any(k=>SameCenter(k,p)) || !Equals(face,g.OpeningFor(p).Face)) ||
                HasDesignLocation(g,row,h)) continue;
            var keys=row.Select(p=>StationKey(g,p,h)).ToArray();
            if(shared.Any(prior=>prior.SequenceEqual(keys)))
            {
                foreach(var member in row.Skip(1)) suppressed.Add(member.Entity);
                continue;
            }
            if(keys.Any(spans.Contains) || keys.Skip(1).Any(starts.Contains)) continue;
            var span=(row.Length-1)*step;
            var prefix=Rules.PitchPrefix(row.Length,step);
            var side=Coordinate(first,!h)>=(h?g.Bounds.Y:g.Bounds.X)?1:-1;
            if(!h) side=-side;
            if(!AddLinear(g,first.Entity,last.Entity,span,h,side*Offset*2,fromDatum:true,
                midpoint:(Coordinate(first,h)+Coordinate(last,h))/2,
                verify:d=>BindArrayDimension(g,d,first.Entity,last.Entity,span,prefix)))
            {
                findings.Add(g.View.GetName2()+" · LA20 等距跨度未核实，保留该排原始坐标站。");
                continue;
            }
            shared.Add(keys);
            foreach(var member in row.Skip(1)) suppressed.Add(member.Entity);
            starts.Add(keys[0]);
            foreach(var key in keys.Skip(1)) spans.Add(key);
            PluginDiagnosticLog.Record("坐标链等距孔组",g.View.GetName2()+" · "+(h?"X":"Y")+" · 首站 "+
                Millimetres((Coordinate(first,h)-zero)/g.Scale)+" · "+prefix+Millimetres(span));
        }
    }

    // 保存纯数据，不跨重建保留视图、边或尺寸 COM 对象。
    private readonly List<(string View,string Name,string Ends,double Value,string Prefix)> arrayProof=new();
    private readonly Dictionary<(string View,string Name),IDisplayDimension> draftArrayDimensions=new();
    private bool BindArrayDimension(ViewGeometry g,IDisplayDimension d,object a,object b,double value,string prefix="")
    {
        if(d.GetOverride() || !d.ShowDimensionValue || !(Math.Abs(ReadValue(d)-value)<=Rules.StationTolerance) ||
            d.GetAnnotation() is not IAnnotation note || note.IsDangling() ||
            note.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden ||
            note.GetAttachedEntities3() is not object[] refs || refs.Length!=2 || !refs.Contains(a) || !refs.Contains(b) ||
            g.View.ReferencedDocument is not IModelDoc2 model || ArrayEndKey(model,refs) is not string key) return false;
        var name=d.GetNameForSelection();
        if(string.IsNullOrEmpty(name)) return false;
        if(prefix.Length>0)
        {
            d.SetText(TextPrefix,prefix);
            if(d.GetText(TextPrefix)!=prefix || !d.ShowDimensionValue || d.GetOverride()) return false;
        }
        var view=g.View.GetName2();
        if(draftArrayDimensions.ContainsKey((view,name))) return false;
        arrayProof.Add((view,name,key,value,prefix));
        draftArrayDimensions.Add((view,name),d);
        return true;
    }

    internal bool VerifyLinearArrays(DrawingReadback read,List<string> findings,bool repairDraft=false)
    {
        if(arrayProof.Count==0) return false;
        var rejected=new List<(string View,string Name)>();
        void Review(string view,string name,string reason)
        {
            var message=view+" · LA20 "+(repairDraft?"保存前":"复开后")+" · "+name+" · "+reason+"，请核对该排定位。";
            findings.Add(message);
            PluginDiagnosticLog.Record("阵列局部核对",message);
        }
        try
        {
            foreach(var group in arrayProof.GroupBy(x=>x.View))
            {
                var views=read.Views.Where(v=>read.ViewName(v)==group.Key).ToArray();
                if(views.Length!=1 || !read.ViewOnPaper(views[0]) || views[0].ReferencedDocument is not IModelDoc2 model)
                {
                    Review(group.Key,"阵列","视图、页位或模型未能唯一核实");
                    continue;
                }
                var dims=read.Dimensions(views[0]).ToLookup(d=>read.SelectionName(d));
                foreach(var item in group)
                {
                    var match=dims[item.Name].ToArray();
                    if(match.Length!=1 || read.Annotation(match[0]) is not IAnnotation a)
                    {
                        Review(item.View,item.Name,"尺寸未能唯一读回");
                        continue;
                    }
                    var d=match[0];
                    var detached=read.Dangling(a);
                    var value=detached?double.NaN:read.Value(d);
                    var key=detached?null:ArrayEndKey(model,read.Attached(a));
                    if(detached || key!=null && item.Ends!=key ||
                        Rules.Positive(value) && Math.Abs(value-item.Value)>Rules.StationTolerance)
                    {
                        rejected.Add((item.View,item.Name));
                        continue;
                    }
                    if(!read.OnPaper(a) || a.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden ||
                        read.Overridden(d) || !d.ShowDimensionValue || !Rules.Positive(value) || key==null ||
                        (item.Prefix!="" ? read.Prefix(d)!=item.Prefix : Rules.PitchExpression.IsMatch(read.Prefix(d)??"")))
                    {
                        Review(item.View,item.Name,"位置、读数、实体或节距前缀尚未核实");
                        continue;
                    }
                    if(item.Prefix.EndsWith("=",StringComparison.Ordinal))
                    {
                        var text=read.FullTexts.TryGetValue(match[0],out var saved)?saved:DisplayText(match[0]);
                        var equation=Rules.PitchExpression.Match(text??"");
                        if(!Rules.MatchesPitch(equation,0,0,item.Value))
                        {
                            if(equation.Success) rejected.Add((item.View,item.Name));
                            else Review(item.View,item.Name,"未读到完整节距表达式");
                            continue;
                        }
                    }
                    if(item.Prefix!="") read.Coverage.Set(item.View+" · LA19 "+item.Name+" 重复特征数量及实体尺寸",true);
                }
            }
        }
        catch(COMException e) when(!Rules.IsDraftDisconnect(e.ErrorCode))
        {
            PluginDiagnosticLog.Record("阵列复核",e.ToString());
            Review("阵列","尺寸","原生读回不完整，保留已关联项目");
        }
        if(rejected.Count==0) return false;
        if(!repairDraft)
            throw new DrawingArrayFallback($"复开后 {rejected.Count} 项阵列尺寸的值、显示或实体关联没有通过复核");
        WithdrawDraftArrayDimensions(rejected,findings);
        return true;
    }

    private void WithdrawDraftArrayDimensions(IEnumerable<(string View,string Name)> rejected,List<string> findings)
    {
        foreach(var item in rejected.ToArray())
        {
            stop.ThrowIfCancellationRequested();
            DrawingSheetLayout.VerifyPlacementDocument?.Invoke(document);
            if(!draftArrayDimensions.TryGetValue(item,out var display) ||
                display.GetAnnotation() is not IAnnotation note || DrawingInspection.Protected(display))
                throw new DrawingArrayFallback(item.View+" 的阵列尺寸归属未能确认，无法安全撤回");
            HideDimension(display);
            if(note.Visible!=(int)swAnnotationVisibilityState_e.swAnnotationHidden)
                throw new DrawingArrayFallback(item.View+" 的阵列尺寸不能单独撤回");
            generatedLinear.Remove(display);
            draftArrayDimensions.Remove(item);
            arrayProof.RemoveAll(proof=>proof.View==item.View && proof.Name==item.Name);
            var message=$"LA20 {item.View} 的本次阵列标注「{item.Name}」未通过复核，已撤该项，保留同图其余尺寸。请核对对应孔位或跨度。";
            findings.Add(message);
            PluginDiagnosticLog.Record("阵列局部修正",message);
        }
    }

    // 导入的总长从原生界线取得，本轮新建的总长只缓存已放置的一侧，不为每排重读整幅视图。
    private readonly Dictionary<(IView View,bool Horizontal),bool> overallSides=new();
    private bool AddHoleChain(ViewGeometry g,Anchor[] holes,Anchor datum,bool h,out bool complete,List<string> findings)
    {
        complete=false;
        if(IndividualStations || g.LinkedLocations || holes.Length==0 || holes.Length==1 && g.OriginalDimensions.Length==0 ||
            datum.Axis!=null || !(g.Scale>0) || g.OriginalDimensions.Any(IsOrdinate) || HasDesignLocation(g,holes,h) ||
            document.GetUserPreferenceIntegerValue((int)swUserPreferenceIntegerValue_e.swUnitsLinear)!=(int)swLengthUnit_e.swMM) return false;
        var zero=Coordinate(datum,h);
        var tol=Rules.StationTolerance*g.Scale;
        var actual=InteriorCircles(g,FindMainCircle(g)).Where(g.InternalCircle).ToArray();
        var pending=new HashSet<object>(holes.Select(a=>a.Entity));
        var covered=new HashSet<object>();
        // 同一加工面同一轴上已用完整首站与孔距控制的平行排，只在另一轴补定位。
        var runs=new List<(object Face,double Station)>();
        bool Known(Anchor a)
        {
            if(covered.Contains(a.Entity)) return true;
            if(runs.Count==0 || g.OpeningFor(a).Face is not IFace2 face) return false;
            return runs.Any(r=>Equals(r.Face,face) && Rules.DatumStation(r.Station,Coordinate(a,h),g.Scale));
        }
        var body=g.Bounds.Inset(g.Border);
        var original=g.OriginalLocationSpans??=ReadLinearSpans(g.View,g.OriginalDimensions);
        var total=original.FirstOrDefault(s=>s.Horizontal==h && s.Outside(body) &&
            Rules.MeasuredExtremes(s.Start,s.End,h?body.Left:body.Bottom,h?body.Right:body.Top,g.Scale) &&
            !s.Dimension.GetOverride() && s.Dimension.ShowDimensionValue && !s.Annotation.IsDangling());
        bool tried=false;
        foreach(var run in LinearRows(g,actual,h).OrderBy(r=>Math.Min(Math.Abs(Coordinate(r.Row[0],h)-zero),
            Math.Abs(Coordinate(r.Row.Last(),h)-zero))).ThenByDescending(r=>r.Row.Length))
        {
            var row=run.Row;
            if(row.Any(a=>g.Indexed.Any(k=>SameCenter(a,k)) || SkipAutomaticHoleLocation(g,a))) continue;
            if(zero>Coordinate(row.Last(),h)+tol) Array.Reverse(row);
            else if(zero>=Coordinate(row[0],h)-tol) continue;
            var first=row[0];
            var last=row.Last();
            // 已有的首孔定位必须直接关联本排首孔，分段变距只允许共用同一个实际转折孔。
            if(row.Skip(1).Any(a=>!pending.Contains(a.Entity) || Known(a))) continue;
            if(!pending.Contains(first.Entity) && !Known(first))
            {
                if(!original.Any(s=>s.Horizontal==h && HasHoleReference(s.Dimension,first,g) &&
                    !s.Dimension.GetOverride() && s.Dimension.ShowDimensionValue && !ReferenceOnly(s.Dimension) &&
                    !s.Annotation.IsDangling() && s.Annotation.Visible!=(int)swAnnotationVisibilityState_e.swAnnotationHidden &&
                    Rules.SameLinearExtent(s.Start,s.End,zero,Coordinate(first,h),tol) &&
                    ReadLocationOrigin(g.View,body,s,null) is double at && Math.Abs(at-Coordinate(first,h))<=tol)) continue;
                covered.Add(first.Entity);
            }
            var origin=Math.Abs(Coordinate(first,h)-zero)/g.Scale;
            var span=(row.Length-1)*run.Step;
            var side=Coordinate(first,!h)>=(h?g.Bounds.Y:g.Bounds.X)?1:-1;
            if(total!=null) side=total.Side(body)?-1:1;
            else if(overallSides.TryGetValue((g.View,h),out var high)) side=high?-1:1;
            if(!h) side=-side;
            tried=true;
            bool Place(Anchor a,Anchor b,double length,string prefix)=>
                AddLinear(g,a.Entity,b.Entity,length,h,side*Offset*2,fromDatum:true,
                    midpoint:(Coordinate(a,h)+Coordinate(b,h))/2,
                    verify:d=>BindArrayDimension(g,d,a.Entity,b.Entity,length,prefix));
            if((!Known(first) && !Place(datum,first,origin,"")) || !Place(first,last,span,row.Length==2?"":Rules.PitchPrefix(row.Length,run.Step)))
            {
                findings.Add(g.View.GetName2()+" · LA20 阵列首站或跨度未能关联，按实际站位补标。");
                break;
            }
            foreach(var item in row)
            {
                covered.Add(item.Entity);
                if(g.OpeningFor(item).Face is IFace2 face) runs.Add((face,Coordinate(item,h)));
            }
        }
        if(!tried) return false;
        var rest=holes.Where(a=>!Known(a)).ToArray();
        if(rest.Length>0)
        {
            var live=Dimensions(g.View).ToArray();
            rest=PendingStations(g,rest,h,datum,live);
        }
        complete=rest.Length==0 || AddLocations(g,rest,datum,h,findings:findings,verifyHole:true);
        if(complete) foreach(var a in holes) g.Located.Add((h,StationKey(g,a,h)));
        return true;
    }

    private static object[] RowAxisEnds(ICenterLine line)
    {
        if(line.GetAnnotation() is not IAnnotation a || a.IsDangling() ||
            a.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden) return null;
        return a.GetAttachedEntities3() as object[];
    }

    private static string ArrayEndKey(IModelDoc2 model,object[] refs)
    {
        if(refs==null || refs.Length!=2) return null;
        var axis=refs.OfType<ICenterLine>().FirstOrDefault();
        if(axis==null) return ModelReferenceKey(model,refs);
        if(RowAxisEnds(axis) is not object[] ends || ends.Length!=2 ||
            refs.OfType<IEdge>().FirstOrDefault() is not IEdge edge) return null;
        return ModelReferenceKey(model,new object[]{ends[0],ends[1],edge});
    }

    // LA12 只有穿过首末两孔的原生关联中心线可作为孔列方向，不能借用附近碰巧平行的轮廓。
    private bool SlopingRow(ViewGeometry g,Anchor[] row,out double step)
    {
        step=0;
        if(row.Length<Rules.MinimumChainHoleCount || !(g.Scale>0) ||
            Math.Abs(row.First().X-row.Last().X)<=Rules.StationTolerance*g.Scale ||
            Math.Abs(row.First().Y-row.Last().Y)<=Rules.StationTolerance*g.Scale ||
            !Rules.RowPitch(row.Select(p=>(p.X/g.Scale,p.Y/g.Scale)).ToArray(),out step)) return false;
        return row.Skip(1).All(p=>SameArrayOpening(g,row[0],p)) && CompatibleOpeningControls(g,row);
    }

    private static bool RowCenter(ICenterLine line,Anchor first,Anchor last)=>
        RowAxisEnds(line) is object[] ends && ends.Length==2 && ends.Contains(first.Entity) && ends.Contains(last.Entity);

    private bool RowAngleShown(ViewGeometry g,IDisplayDimension[] dims,Anchor first,Anchor last,double angle)
    {
        foreach(var d in dims)
        {
            if((audit?.Kind(d)??g.SheetKind(d))!=swDimensionType_e.swAngularDimension ||
                !(Math.Abs((audit?.Value(d)??ReadValue(d))-angle)<=Rules.StationTolerance) ||
                (audit?.Overridden(d)??d.GetOverride()) || !d.ShowDimensionValue ||
                (audit?.Annotation(d)??d.GetAnnotation() as IAnnotation) is not IAnnotation a || a.IsDangling() ||
                a.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden || audit!=null && !audit.OnPaper(a)) continue;
            var refs=audit?.Attached(a)??a.GetAttachedEntities3() as object[];
            if(refs!=null && refs.OfType<ICenterLine>().Any(c=>RowCenter(c,first,last)) &&
                g.Lines.Any(e=>e.Aligned(true) && refs.Contains(e.Entity))) return true;
        }
        return false;
    }

    private bool TryInclinedRow(ViewGeometry g,Anchor[] holes,Anchor? datum,List<string> findings)
    {
        if(IndividualStations || g.LinkedLocations || holes.Length<Rules.MinimumChainHoleCount ||
            g.OriginalDimensions.Any(IsOrdinate) || holes.Any(p=>SkipAutomaticHoleLocation(g,p)) ||
            HasDesignLocation(g,holes,true) || HasDesignLocation(g,holes,false)) return false;
        var row=holes.OrderBy(p=>p.X).ToArray();
        if(!SlopingRow(g,row,out var step)) return false;
        bool Ordinary()
        {
            findings.Add(g.View.GetName2()+" · LA12 斜排孔的方向角、首孔或真距关联不足，保留两向定位。");
            return false;
        }
        if(LocationOrigin(g,true,datum) is not Anchor x || LocationOrigin(g,false,datum) is not Anchor y ||
            x.Axis!=null || y.Axis!=null || document.GetUserPreferenceIntegerValue((int)swUserPreferenceIntegerValue_e.swUnitsLinear)
                !=(int)swLengthUnit_e.swMM) return Ordinary();
        if(Math.Abs(x.X-row.Last().X)<Math.Abs(x.X-row[0].X)) Array.Reverse(row);
        var first=row[0];
        var last=row.Last();
        var dx=last.X-first.X;
        var dy=last.Y-first.Y;
        var theta=Math.Atan2(Math.Abs(dy),Math.Abs(dx));
        var midX=(first.X+last.X)/2;
        var midY=(first.Y+last.Y)/2;
        var span=step*(row.Length-1);
        var tx=midX-2*Offset*dy/(span*g.Scale);
        var ty=midY+2*Offset*dx/(span*g.Scale);
        if(!CanPlace(tx,ty) || Math.Abs(x.X-first.X)<=Rules.StationTolerance*g.Scale ||
            Math.Abs(y.Y-first.Y)<=Rules.StationTolerance*g.Scale) return Ordinary();
        var before=arrayProof.Count;
        var measured=g.Measured.Count;
        if(!RowAngleShown(g,g.OriginalDimensions,first,last,theta))
        {
            var line=(g.View.GetCenterLines() as object[])?.OfType<ICenterLine>().FirstOrDefault(c=>RowCenter(c,first,last));
            var edge=g.Lines.Where(e=>e.Entity is IEdge && e.Aligned(true)).OrderByDescending(e=>e.Length).FirstOrDefault().Entity;
            if(line==null || edge==null || !CanPlace(midX,midY) ||
                !TryCreate(g,line,edge,theta,swDimensionType_e.swAngularDimension,
                    ()=>document.AddDimension2(midX,midY,0) as IDisplayDimension,
                    verify:d=>BindArrayDimension(g,d,line,edge,theta))) return Ordinary();
        }
        bool Start(Anchor origin,bool h)
        {
            var at=Coordinate(first,h);
            var from=Coordinate(origin,h);
            var distance=Math.Abs(at-from)/g.Scale;
            return AddLinear(g,origin.Entity,first.Entity,distance,h,Offset*2,fromDatum:true,midpoint:(at+from)/2,
                verify:d=>BindArrayDimension(g,d,origin.Entity,first.Entity,distance));
        }
        if(!Start(x,true) || !Start(y,false) ||
            !TryCreate(g,first.Entity,last.Entity,span,swDimensionType_e.swLinearDimension,
                ()=>document.AddDimension2(tx,ty,0) as IDisplayDimension,prepare:UseArcCenters,
                verify:d=>BindArrayDimension(g,d,first.Entity,last.Entity,span,Rules.PitchPrefix(row.Length,step))))
        {
            WithdrawDraftArrayDimensions(arrayProof.Skip(before).Select(item=>(item.View,item.Name)),findings);
            g.Measured.RemoveRange(measured,g.Measured.Count-measured);
            return Ordinary();
        }
        RememberStation(g.View,true,x.X);
        RememberStation(g.View,false,y.Y);
        foreach(var p in holes) foreach(var h in new[]{true,false}) g.Located.Add((h,StationKey(g,p,h)));
        return true;
    }

    // LA16～17 只合注尺寸，不替代各处位置。相同工序、加工面、量取方向和实体端点均须可追溯。
    private HashSet<(object A,object B)> RepeatSizes(ViewGeometry g,bool h,
        IEnumerable<(ProjectedEdge A,ProjectedEdge B,ProjectedEdge Link,double Companion)> input,
        List<string> findings)
    {
        var covered=new HashSet<(object,object)>();
        if(IndividualStations || g.LinkedLocations || g.OriginalDimensions.Any(IsOrdinate) ||
            g.View.ModelToViewTransform?.ArrayData is not double[] matrix) return covered;
        var items=input.ToArray();
        if(items.Length<2) return covered;
        int i=h?0:1;
        double Unit(double x)=>Math.Round(x/(Rules.StationTolerance*g.Scale));
        foreach(var sizes in items.GroupBy(t=>(Unit(t.B.Start[i]-t.A.Start[i]),Unit(t.Companion))).Where(c=>c.Count()>1))
        {
            var groups=new Dictionary<(IFace2 Face,IFeature Tool),List<(ProjectedEdge A,ProjectedEdge B)>>();
            foreach(var t in sizes)
            {
                var ends=new[]{t.A.Entity,t.B.Entity,t.Link.Entity};
                if(ends.Any(e=>e is not IEdge || OpeningControl(g,e)!="")) continue;
                var faces=AdjacentFaces(t.Link.Entity).ToArray();
                var face=faces.FirstOrDefault(f=>f.Normal is double[] n && Rules.FacesOpening(n,matrix));
                var wall=faces.FirstOrDefault(f=>!Equals(f,face));
                if(face==null || wall?.GetFeature() is not IFeature owner || Rules.IndependentHoleRequirement(owner.Name) ||
                    owner.GetTypeName2() is not ("Cut" or "CutThin" or "Boss" or "Extrusion" or "LPattern" or "LocalLPattern") ||
                    !AdjacentFaces(t.A.Entity).Contains(face) || !AdjacentFaces(t.B.Entity).Contains(face)) continue;
                var key=(face,owner);
                if(!groups.TryGetValue(key,out var entries)) groups[key]=entries=new();
                entries.Add((t.A,t.B));
            }
            foreach(var group in groups.Values.Where(v=>v.Count>=2))
            {
                var refs=group.SelectMany(t=>new[]{t.A.Entity,t.B.Entity}).ToArray();
                if(group.Select(t=>(t.A.Entity,t.B.Entity)).Distinct().Count()!=group.Count) continue;
                var value=Math.Abs(group[0].B.Start[i]-group[0].A.Start[i])/g.Scale;
                if(!(value>Rules.StationTolerance)) continue;
                var prefix=Rules.RepeatedSizePrefix(group.Count);
                var existing=g.OriginalDimensions.Where(d=>FitsDimensionType(d,h?swDimensionType_e.swHorLinearDimension:
                    swDimensionType_e.swVertLinearDimension) && SheetRefs(d).Any(e=>refs.Contains(e))).ToArray();
                if(audit!=null)
                {
                    var linked=existing.Where(d=>Qualified(g.View,d) && audit.Prefix(d)==prefix &&
                        Math.Abs(audit.Value(d)-value)<=Rules.StationTolerance &&
                        group.Any(pair=>SheetRefs(d).Contains(pair.A.Entity) && SheetRefs(d).Contains(pair.B.Entity))).ToArray();
                    if(linked.Length!=1)
                    {
                        if(linked.Length>1) findings.Add(g.View.GetName2()+" · LA17 同组加工尺寸重复合注，请核实数量及关联。");
                        continue;
                    }
                }
                else
                {
                    if(existing.Length!=0) continue;
                    var pick=group.OrderByDescending(t=>Math.Abs(t.A.Start[1-i]-(h?g.Bounds.Y:g.Bounds.X))).First();
                    var offset=(h?pick.A.Start[1]>=g.Bounds.Y:pick.A.Start[0]<=g.Bounds.X)?pitch.First:-pitch.First;
                    if(!AddLinear(g,pick.A.Entity,pick.B.Entity,value,h,offset,midpoint:(pick.A.Start[i]+pick.B.Start[i])/2,
                        verify:d=>BindArrayDimension(g,d,pick.A.Entity,pick.B.Entity,value,prefix))) continue;
                }
                foreach(var pair in group) covered.Add((pair.A.Entity,pair.B.Entity));
            }
        }
        return covered;
    }
}
