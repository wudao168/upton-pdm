using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace Upton.Pdm.SolidWorks.Drawing;

// D248～D255。模型清单只带值，不把原生对象带到下一次打开。图页上的排版数据只在当前快照内使用。
internal sealed partial class DrawingGeometricControls
{
    private const int Finish=(int)swAnnotationType_e.swSFSymbol;
    internal const int FinishMask=(int)swInsertAnnotation_e.swInsertSFSymbols;
    private const int Frame=(int)swAnnotationType_e.swGTol;
    private const int Datum=(int)swAnnotationType_e.swDatumTag;
    private const int Target=(int)swAnnotationType_e.swDatumTargetSym;
    private const int All=(int)(swInsertAnnotation_e.swInsertDatums | swInsertAnnotation_e.swInsertGTols |
        swInsertAnnotation_e.swInsertDatumTargets);
    private sealed class Item
    {
        internal int Kind;
        internal string Name,Text,Binding,View;
        internal bool Dangling,Hidden;
        internal FinishSpec Surface;
        internal bool FaceOnly,Placed;
        internal string Description => (Kind==Finish?"表面粗糙度":Kind==Frame?"形位公差":Kind==Datum?"基准":"基准目标")+" "+Name;
    }

    private readonly List<Item> items=new();
    private bool complete=true,finishComplete=true;
    private void SurfaceIssue(COMException ex)
    {
        finishComplete=false;
        PluginDiagnosticLog.Record("表面粗糙度读取",ex.ToString());
    }
    internal readonly List<DrawingDimensionLabel> Labels=new();
    private static int Flag(int kind)=>kind==Finish?FinishMask:kind==Frame?(int)swInsertAnnotation_e.swInsertGTols:
        kind==Datum?(int)swInsertAnnotation_e.swInsertDatums:(int)swInsertAnnotation_e.swInsertDatumTargets;
    internal int Mask => complete ? items.Aggregate(0,(bits,i)=>bits|Flag(i.Kind)) : All|FinishMask;

    // 已定向导入的类别不再向全部投影重复请求。部分导入的类别逐项核对，不能按总数放行。
    internal int MissingKinds(IView selected)
    {
        int missing=Mask;
        if((missing&FinishMask)!=0 && selected.GetSFSymbolCount()>0) missing&=~FinishMask;
        if(selected.GetGTolCount()>0) missing&=~Flag(Frame);
        if(selected.GetDatumTagCount()>0) missing&=~Flag(Datum);
        if(selected.GetDatumTargetSymCount()>0) missing&=~Flag(Target);
        return missing;
    }
    private void Incomplete(COMException ex)
    {
        complete=false;
        PluginDiagnosticLog.Record("形位公差、基准和粗糙度读取",ex.ToString());
    }

    internal static DrawingGeometricControls FromModel(IModelDoc2 model,string config)
    {
        var result=new DrawingGeometricControls();
        try
        {
            if(model==null || string.IsNullOrWhiteSpace(config) ||
                !string.Equals(model.ConfigurationManager.ActiveConfiguration?.Name,config,StringComparison.OrdinalIgnoreCase))
            {
                result.complete=false;
                return result;
            }
            try { result.ReadControlledProperties(model,config); }
            catch(COMException ex) when(!DrawingAnnotationRules.IsDraftDisconnect(ex.ErrorCode))
            {
                result.processRead=false;
                result.inspectionRead=false;
                PluginDiagnosticLog.Record("配作及检验属性读取",ex.ToString());
            }
            var extension=model.Extension;
            var all=extension.GetAnnotations() as object[] ?? Array.Empty<object>();
            if(extension.GetAnnotationCount()!=all.Length) result.complete=false;
            foreach(var entry in all)
            {
                if(entry is not IAnnotation a){result.complete=false;continue;}
                try
                {
                    var kind=a.GetType();
                    if(kind==DisplayDimensionAnnotation || kind==(int)swAnnotationType_e.swNote)
                    {
                        try { result.CollectInspection(model,a); }
                        catch(COMException ex) when(!DrawingAnnotationRules.IsDraftDisconnect(ex.ErrorCode))
                        {
                            result.inspectionRead=false;
                            PluginDiagnosticLog.Record("模型检验控制项读取",ex.ToString());
                        }
                    }
                    if(kind==Finish)
                    {
                        try { result.Add(model,null,a,kind); }
                        catch(COMException ex){result.SurfaceIssue(ex);}
                    }
                    else if(kind is Frame or Datum or Target) result.Add(model,null,a,kind);
                    else if(kind==(int)swAnnotationType_e.swNote && (model is IPartDoc || model is IAssemblyDoc))
                    {
                        try { result.CollectProcess(model,a); }
                        catch(COMException ex) when(!DrawingAnnotationRules.IsDraftDisconnect(ex.ErrorCode))
                        {
                            result.processRead=false;
                            PluginDiagnosticLog.Record("加工要求读取",ex.ToString());
                        }
                    }
                }
                catch(COMException ex){result.Incomplete(ex);}
            }
        }
        catch(COMException ex){result.Incomplete(ex);}
        return result;
    }

    internal static DrawingGeometricControls FromView(IView view,bool layoutOnly=false,DrawingReadback page=null)
    {
        var result=new DrawingGeometricControls();
        void Collect(int kind,Func<object> get,Func<int> count)
        {
            try
            {
                var total=count();
                if(total==0) return;
                var values=get() as object[] ?? Array.Empty<object>();
                if(values.Length!=total)
                {
                    if(kind==Finish) result.finishComplete=false;
                    else result.complete=false;
                }
                foreach(var value in values)
                {
                    var a=(value switch
                    {
                        ISFSymbol finish=>finish.GetAnnotation(),
                        IGtol frame=>frame.GetAnnotation(),
                        IDatumTag datum=>datum.GetAnnotation(),
                        IDatumTargetSym target=>target.GetAnnotation(),
                        _=>null
                    }) as IAnnotation;
                    if(a==null || page!=null && (!page.ViewOnPaper(view) || !page.OnPaper(a)))
                    {
                        if(kind==Finish) result.finishComplete=false;
                        else result.complete=false;
                        continue;
                    }
                    try { result.Add(layoutOnly?null:view.ReferencedDocument as IModelDoc2,view,a,kind,layoutOnly); }
                    catch(COMException ex) when(kind==Finish){result.SurfaceIssue(ex);}
                }
            }
            catch(COMException ex) when(kind==Finish){result.SurfaceIssue(ex);}
            catch(COMException ex){result.Incomplete(ex);}
        }
        Collect(Finish,view.GetSFSymbols,view.GetSFSymbolCount);
        Collect(Frame,view.GetGTols,view.GetGTolCount);
        Collect(Datum,view.GetDatumTags,view.GetDatumTagCount);
        Collect(Target,view.GetDatumTargetSyms,view.GetDatumTargetSymCount);
        return result;
    }

    private static string Binding(IModelDoc2 model,object[] refs)
    {
        if(model==null || refs==null || refs.Length==0) return null;
        // 框格可以附着在尺寸上。只读取该原生注解的一层实体引用，不通过显示尺寸取模型参数。
        if(refs.Length==1 && refs[0] is IDisplayDimension dim && dim.GetAnnotation() is IAnnotation note &&
            !note.IsDangling() && note.GetAttachedEntities3() is object[] {Length:>0} originals)
            refs=originals;
        var ids=refs.Select(e=>DrawingDimensioner.PersistentEntity(model,e)).ToArray();
        return ids.Any(string.IsNullOrEmpty)?null:string.Join(";",ids.OrderBy(id=>id,StringComparer.Ordinal));
    }

    private void Add(IModelDoc2 model,IView view,IAnnotation a,int kind,bool layoutOnly=false)
    {
        var hidden=a.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden;
        var item=new Item{Kind=kind,Name=a.GetName()??"",View=view?.GetName2(),Hidden=hidden,Dangling=a.IsDangling()};
        items.Add(item);
        if(item.Dangling || hidden && view!=null) return;
        if(!layoutOnly)
        {
            try
            {
                var refs=a.GetAttachedEntities3() as object[];
                if(kind==Finish) refs=SurfaceReferences(refs);
                item.Binding=Binding(model,refs);
                item.FaceOnly=kind==Finish && item.Binding!=null && refs.All(e=>e is IFace2);
            }
            catch(COMException ex) when(kind==Finish){SurfaceIssue(ex);}
            catch(COMException ex) { Incomplete(ex); }
        }
        if(kind==Finish)
        {
            if(!layoutOnly && a.GetSpecificAnnotation() is ISFSymbol finish) item.Surface=FinishSpec.Read(finish);
            if(view==null) return;
        }
        var display=a.GetDisplayData() as IDisplayData;
        var runs=display==null?Array.Empty<string>():Enumerable.Range(0,display.GetTextCount())
            .Select(i=>display.GetTextAtIndex(i)??"").ToArray();
        if(view!=null && display!=null)
        {
            try
            {
                if(DrawingDimensionLabel.GeometricLabel(view,a,display,runs,item.Description,kind==Frame,kind==Finish) is DrawingDimensionLabel label)
                {
                    Labels.Add(label);
                    item.Placed=true;
                }
            }
            catch(COMException ex){PluginDiagnosticLog.Record("形位公差排版范围",ex.ToString());}
        }
        if(layoutOnly || kind==Finish) return;
        var specific=a.GetSpecificAnnotation();
        if(specific is IDatumTag datum) item.Text=datum.GetLabel()?.Trim();
        else
        {
            if(runs.Length==0 && specific is IGtol g)
                runs=Enumerable.Range(0,g.GetTextCount()).Select(i=>g.GetTextAtIndex(i)??"").ToArray();
            // 逐段保留顺序与修饰符。不调用仅适用于旧版框格的 GetFrameSymbols3。
            item.Text=string.Join("|",runs.Where(s=>!string.IsNullOrWhiteSpace(s)).Select(s=>s.Trim()));
        }
    }

    // 仅当所有附着都能在同一视图清楚看见时，才定向导入这一组。
    internal IView PreferredView(IModelDoc2 model,IView[] views,IView front,int mask)
    {
        var scope=items.Where(i=>(Flag(i.Kind)&mask)!=0).ToArray();
        if(!complete || (mask&FinishMask)!=0 && !finishComplete || scope.Length==0 || model is not IPartDoc ||
            scope.Any(i=>i.Dangling || i.Binding==null)) return null;
        return VisibleTarget(model,views,front,scope.Select(i=>i.Binding));
    }

    private static IView VisibleTarget(IModelDoc2 model,IView[] views,IView front,IEnumerable<string> bindings)
    {
        try
        {
            var ids=bindings.SelectMany(key=>key.Split(';')).Distinct().ToArray();
            var extension=model.Extension;
            var entities=ids.Select(id=>
            {
                var entity=extension.GetObjectByPersistReference3(Convert.FromBase64String(id),out var error);
                return error==0?entity:null;
            }).ToArray();
            if(entities.Any(e=>e is not (IFace2 or IEdge or IVertex))) return null;
            foreach(var view in views.OrderByDescending(v=>ReferenceEquals(v,front)))
            {
                var components=view.GetVisibleComponents() as object[];
                if(components==null) continue;
                var visible=new HashSet<object>();
                foreach(var component in components.OfType<Component2>())
                foreach(var type in entities.Select(e=>e is IFace2?swViewEntityType_e.swViewEntityType_Face:
                    e is IEdge?swViewEntityType_e.swViewEntityType_Edge:swViewEntityType_e.swViewEntityType_Vertex).Distinct())
                    if(view.GetVisibleEntities2(component,(int)type) is object[] list) visible.UnionWith(list);
                if(entities.All(e=>visible.Contains(e) || visible.Contains(view.GetCorresponding(e)))) return view;
            }
        }
        catch(COMException ex){PluginDiagnosticLog.Record("形位基准及粗糙度选图",ex.ToString());}
        return null;
    }

    private static string Tokens(string text)=>string.Concat((text??"").Where(c=>!char.IsWhiteSpace(c) && c!='|'));
    private static bool Conflict(Item source,Item actual)
    {
        if(string.IsNullOrEmpty(source.Text) || string.IsNullOrEmpty(actual.Text)) return false;
        if(source.Kind==Datum) return source.Text!=actual.Text;
        if(source.Kind!=Frame) return false;
        // 同一实体唯一框格下，只在两边都有可读证据时判错。图形字形缺读不能直接推断漏标。
        string[] Parts(Item i,string pattern)=>Regex.Matches(i.Text,pattern).Cast<Match>().Select(m=>m.Value).ToArray();
        bool Different(string pattern)
        {
            var left=Parts(source,pattern);
            var right=Parts(actual,pattern);
            return left.Length>0 && left.Length==right.Length && !left.SequenceEqual(right);
        }
        const string number=@"\d+(?:[.,]\d+)?";
        var x=Parts(source,number);
        var y=Parts(actual,number);
        bool Value(string s,out decimal value)=>decimal.TryParse(s.Replace(',','.'),
            System.Globalization.NumberStyles.AllowDecimalPoint,System.Globalization.CultureInfo.InvariantCulture,out value);
        if(x.Length==y.Length)
            for(int i=0;i<x.Length;i++)
                if(Value(x[i],out var a) && Value(y[i],out var b) && a!=b) return true;
        return Different(@"(?<![A-Z])[A-Z](?![A-Z])") || Different(@"[ⓂⓁⓈⓅ]|<GTOL-[^>]+>");
    }

    internal void Review(DrawingReadback page,IEnumerable<IView> views,string stage,List<string> findings,bool historical=false)
    {
        var projections=views.ToArray();
        var sets=projections.Select(page.Controls).ToArray();
        var prefix=historical?stage+" · ":"";
        var shown=sets.SelectMany(s=>s.items).Where(i=>i.Kind!=Finish && !i.Hidden).ToArray();
        var reliable=complete && sets.Length>0 && sets.All(s=>s.complete);
        void Report(string message)
        {
            if(!findings.Contains(message)) findings.Add(message);
        }
        void Wrong(string message)
        {
            if(!historical) throw new DrawingToolException(stage+" · D251 "+message+"，本件未提交，请核对模型及原生关联。");
            Report(stage+" · D251 "+message+"，请核对原图。");
        }
        bool surfacesRead=finishComplete && sets.All(s=>s.finishComplete);
        if(!surfacesRead) Report(stage+" · D255 粗糙度清单读取不完整，请人工复核加工面及符号。");
        ReviewFinishes(page,projections,sets,stage,findings,historical,reliable && surfacesRead);
        ReviewProcess(page,projections,sets,stage,findings);
        if(!reliable) Report(stage+" · D251 未能完整读取模型配置、形位公差、基准或粗糙度清单，请人工核对。");
        if(shown.Length==0 && items.Count==0) return;
        foreach(var i in shown.Where(i=>!i.Dangling && i.Binding!=null && !string.IsNullOrEmpty(i.Text)))
        {
            var same=items.Where(s=>s.Kind==i.Kind && !s.Dangling && !s.Hidden && s.Binding!=null &&
                Tokens(s.Text)==Tokens(i.Text)).ToArray();
            if(reliable && same.Length==1 && same[0].Binding!=i.Binding && same[0].Name==i.Name &&
                !string.IsNullOrEmpty(i.Name) && !shown.Any(t=>t.Kind==i.Kind && t.Binding==same[0].Binding))
                Report(i.View+" · D251 "+i.Description+" 引用与模型不同，请核对投影边和所属基准面。");
        }
        foreach(var set in sets)
            if(set.items.Any(i=>i.Kind!=Finish && !i.Hidden && !i.Dangling && !i.Placed))
                Report(stage+" · D250 部分框格或基准未读到完整排版范围，请核对位置及引线。");
        foreach(var item in shown.Where(i=>i.Dangling))
            Report(stage+" · D251 "+item.View+" "+item.Description+" 已失联，不能作为有效标注。");
        var remaining=shown.Where(i=>!i.Dangling).ToList();
        int index=0;
        foreach(var source in items.Where(i=>i.Kind!=Finish).OrderByDescending(i=>i.Binding!=null))
        {
            var key=prefix+"D251 "+source.Description+" · "+(++index);
            var candidates=remaining.Where(i=>i.Kind==source.Kind).ToArray();
            var linked=candidates.Where(i=>i.Binding!=null && i.Binding==source.Binding).ToArray();
            var exact=linked.FirstOrDefault(i=>!string.IsNullOrEmpty(i.Text) && Tokens(i.Text)==Tokens(source.Text));
            if(exact!=null && !source.Dangling)
            {
                remaining.Remove(exact);
                var full=source.Kind==Datum;
                page.Coverage.Set(key,full?true:null);
                if(!full) Report(key+" 已匹配实体和可读文字，请复核图形修饰符、基准次序和引线落点。");
                continue;
            }
            var unique=linked.Length==1 && !source.Hidden && items.Count(i=>i.Kind==source.Kind && i.Binding==source.Binding)==1;
            if(reliable && !source.Dangling && unique && Conflict(source,linked[0]))
                Wrong(key+" 与 "+linked[0].View+" 的公差值、基准代号、顺序或修饰符不一致");
            var missing=reliable && !source.Hidden && !source.Dangling && source.Binding!=null &&
                candidates.Length==0 && !shown.Any(i=>i.Kind==source.Kind && i.Dangling);
            page.Coverage.Set(key,missing?false:null);
            Report(key+(missing?" 未找到有效原生标注，请补标。":" 未能核实实体和完整内容，请保留原标并复核。"));
        }
        foreach(var row in remaining)
        {
            var duplicate=row.Binding!=null && !string.IsNullOrEmpty(row.Text) && shown.Any(i=>
                i!=row && i.Kind==row.Kind && i.Binding==row.Binding && Tokens(i.Text)==Tokens(row.Text));
            Report(row.View+" · "+(duplicate?"D249 "+row.Description+" 疑似跨视图重复，请核对独立要求。":
                "D251 "+row.Description+" 未匹配到模型原标，请核对实体和来源。"));
        }
    }
}

internal sealed partial class DrawingDimensionLabel
{
    private bool geometricFrame;
    private bool finishSymbol;
    internal static DrawingDimensionLabel GeometricLabel(IView view,IAnnotation annotation,IDisplayData data,
        string[] runs,string description,bool frame,bool finish=false)
    {
        if(annotation.GetPosition() is not double[] {Length:>=3} p) return null;
        var box=default(DrawingBounds);
        var lines=new List<Segment>();
        for(int i=0;i<runs.Length;i++)
        {
            if(string.IsNullOrWhiteSpace(runs[i]) || data.GetTextPositionAtIndex(i) is not double[] {Length:>=2} q) continue;
            var height=data.GetTextHeightAtIndex(i);
            if(!(height>0)) continue;
            var width=DrawingAnnotationRules.InkWidth(DisplaySymbol.Replace(runs[i],"Ø"),height);
            box=box.Union(new DrawingBounds(q[0],q[1]-height/2,q[0]+width,q[1]+height));
        }
        var count=data.GetLineCount();
        for(int i=0;i<count;i++)
        {
            if(data.GetLineAtIndex3(i) is not double[] {Length:>=10} raw) continue;
            int k=raw.Length-6;
            lines.Add(new Segment(raw[k],raw[k+1],raw[k+3],raw[k+4]));
        }
        if(finish && lines.Count>0)
        {
            // 粗糙度可能只有图形符号。以实际线段保护字框附近的斜线，长引线单独参与交叉检查。
            var extent=new DrawingBounds(lines.Min(l=>l.Left),lines.Min(l=>l.Low),lines.Max(l=>l.Right),lines.Max(l=>l.High));
            if(!box.Valid) box=extent;
            else
            {
                var near=box.Inset(-box.Height);
                foreach(var l in lines.Where(l=>l.Left>=near.Left && l.Right<=near.Right && l.Low>=near.Bottom && l.High<=near.Top))
                    box=box.Union(new DrawingBounds(l.Left,l.Low,l.Right,l.High));
            }
        }
        if(!box.Valid) return null;
        // 取真实框格上下边，不把整根外引线包成文字区域。
        var textBox=box;
        var margin=box.Height;
        foreach(var line in lines)
            if(line.High-line.Low<DrawingAnnotationRules.ContactTolerance && line.Left<textBox.Right && line.Right>textBox.Left &&
                line.Low>=textBox.Bottom-margin && line.High<=textBox.Top+margin &&
                line.Right-line.Left>=textBox.Width-DrawingAnnotationRules.ContactTolerance)
                box=box.Union(new DrawingBounds(line.Left,line.Low,line.Right,line.High));
        return new DrawingDimensionLabel(view,annotation,default,p,box.Inset(-DrawingAnnotationRules.TextClearance),
            description,0,false,lines.ToArray()){hasTolerance=true,geometricFrame=frame,finishSymbol=finish};
    }

    private static void PlaceFrames(DrawingDimensionLabel[] labels,(IView View,DrawingBounds Bounds)[] bodies,
        DrawingBounds page,DrawingBounds title,double pitch)
    {
        foreach(var label in labels.Where(l=>l.geometricFrame))
        {
            var body=bodies.FirstOrDefault(b=>b.View==label.View).Bounds;
            if(!body.Valid || !body.Intersects(label.Bounds,0) && Conflicts(label,label.Bounds,labels,bodies,page,title)==0) continue;
            var a=label.Annotation;
            var p=label.Position;
            bool restore=false;
            try
            {
                if(a.IsDangling() || a.GetAttachedEntities3() is not object[] {Length:1} refs ||
                    refs[0] is not (IEdge or IFace2 or IVertex) || a.GetLeaderCount()!=1) continue;
                var box=label.Bounds;
                var moves=new (double X,double Y)[]{(body.Left-pitch-box.Right,0),(body.Right+pitch-box.Left,0),
                    (0,body.Top+pitch-box.Bottom),(0,body.Bottom-pitch-box.Top)};
                foreach(var move in moves.OrderBy(m=>Math.Abs(m.X)+Math.Abs(m.Y)))
                {
                    if(Conflicts(label,box.Offset(move.X,move.Y),labels,bodies,page,title)!=0) continue;
                    restore=true;
                    if(!a.SetPosition2(p[0]+move.X,p[1]+move.Y,p[2]) || a.IsDangling() ||
                        a.GetAttachedEntities3() is not object[] {Length:1} check || !Equals(check[0],refs[0]) ||
                        a.GetDisplayData() is not IDisplayData data) continue;
                    var runs=Enumerable.Range(0,data.GetTextCount()).Select(i=>data.GetTextAtIndex(i)??"").ToArray();
                    var moved=GeometricLabel(label.View,a,data,runs,label.Text,true);
                    if(moved==null || body.Intersects(moved.Bounds,0) || Conflicts(label,moved.Bounds,labels,bodies,page,title)!=0 ||
                        labels.Any(other=>other!=label && moved.LayoutContact(other))) continue;
                    label.AdoptPlacement(moved);
                    restore=false;
                    break;
                }
            }
            catch(COMException ex){PluginDiagnosticLog.Record("形位框格避让",ex.ToString());}
            finally
            {
                if(restore && !a.SetPosition2(p[0],p[1],p[2]))
                    throw new DrawingToolException("D250 形位公差框未能安全恢复原位，本件未提交，请核对原生关联。");
            }
        }
    }
}
