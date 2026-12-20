using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using Rules=Upton.Pdm.SolidWorks.Drawing.DrawingAnnotationRules;

namespace Upton.Pdm.SolidWorks.Drawing;

// PT01～20 与形位、粗糙度共用模型注解清单、持久引用、当前图页缓存。跨复开只保留值。
internal sealed partial class DrawingGeometricControls
{
    private sealed class ProcessItem
    {
        internal string Text,Binding,View;
        internal bool Local,Leader;
    }
    private readonly List<ProcessItem> processItems=new();
    private bool processRead=true,onlyProcessNotes=true;
    private void CollectProcess(IModelDoc2 model,IAnnotation a)
    {
        onlyProcessNotes&=a.Visible==(int)swAnnotationVisibilityState_e.swAnnotationVisible;
        if(a.GetSpecificAnnotation() is not INote note || note.IsBomBalloon())
        { onlyProcessNotes=false; return; }
        var text=Rules.ProcessText(note.GetText());
        var matched=Rules.MatchedMachining(text);
        var sealing=Rules.SealTopics(text)!=Rules.SealTopic.None;
        var stock=model is IPartDoc ? Rules.StockTopics(text,HasStockRequirements) : Rules.StockTopic.None;
        if(!matched && !sealing && stock==Rules.StockTopic.None && !Rules.InspectionText(text) &&
            (model is not IPartDoc || !Rules.ProcessNote(text)))
        { onlyProcessNotes=false; return; }
        var refs=SurfaceReferences(a.GetAttachedEntities3() as object[]??Array.Empty<object>());
        var binding=a.IsDangling()?null:Binding(model,refs);
        var local=refs.Length>0 || Rules.LocalProcess(text) || a.GetLeaderCount()>0;
        processItems.Add(new ProcessItem{Text=text,Local=local,Binding=binding});
        if(sealing && a.Visible!=(int)swAnnotationVisibilityState_e.swAnnotationHidden)
            AddSealingRequirement(null,text,binding,local);
        if(stock!=Rules.StockTopic.None && a.Visible==(int)swAnnotationVisibilityState_e.swAnnotationVisible)
            AddStockRequirement(null,text,binding,local,HasStockRequirements);
        if(matched && a.Visible!=(int)swAnnotationVisibilityState_e.swAnnotationHidden)
            matchedRequirements.Add(new MatchedRequirement{Text=text,Binding=binding});
        onlyProcessNotes&=local && binding!=null && refs.All(e=>e is IFace2 or IEdge) &&
            (!matched || CanImportMatchedMachining(model,text,model is IAssemblyDoc));
    }

    // swInsertNotes 按类别导入。混有其他注释、缺引用或已存在同文标注时不批量导入，避免带入无关注释。
    internal IView ProcessTarget(IModelDoc2 model,IView[] views,IView front)
    {
        if(!complete || !processRead || !onlyProcessNotes || processItems.Count==0 ||
            processItems.GroupBy(i=>(i.Binding,i.Text)).Any(g=>g.Count()>1)) return null;
        try
        {
            var expected=new HashSet<string>(processItems.Select(i=>i.Text),StringComparer.Ordinal);
            if(views.Any(v=>(v.GetNotes() as object[]??Array.Empty<object>()).OfType<INote>()
                .Any(n=>expected.Contains(Rules.ProcessText(n.GetText()))))) return null;
            return VisibleTarget(model,views,front,processItems.Select(i=>i.Binding));
        }
        catch(COMException ex) when(!Rules.IsDraftDisconnect(ex.ErrorCode))
        { PluginDiagnosticLog.Record("局部加工选图",ex.ToString());return null; }
    }

    // PT15 仅操作本次定向导入、同视图、同一原始文字及链接的实体注解。
    internal void GroupProcessNotes(IModelDoc2 model,IView view,Array imported,List<string> findings)
    {
        if(imported==null || imported.Length<2 || processItems.Count<2) return;
        const int visible=(int)swAnnotationVisibilityState_e.swAnnotationVisible;
        const int hidden=(int)swAnnotationVisibilityState_e.swAnnotationHidden;
        try
        {
            var created=new HashSet<IAnnotation>();
            foreach(var item in imported)
            {
                var a=item as IAnnotation??(item as INote)?.GetAnnotation() as IAnnotation;
                if(a!=null && a.GetType()==(int)swAnnotationType_e.swNote) created.Add(a);
            }
            if(created.Count<2) return;
            var candidates=new List<(INote Note,IAnnotation Mark,object Entity,string Key,string Text,string Link)>();
            foreach(var n in (view.GetNotes() as object[]??Array.Empty<object>()).OfType<INote>())
            {
                if(n.GetAnnotation() is not IAnnotation a || !created.Contains(a) || a.Visible!=visible ||
                    a.IsDangling() || a.GetLeaderCount()!=1 || a.GetAttachedEntities3() is not object[] { Length:1 } refs ||
                    refs[0] is not (IEdge or IFace2)) continue;
                var text=n.GetText();
                var key=Binding(model,refs);
                if(key==null || !processItems.Any(i=>i.Binding==key && i.Text==Rules.ProcessText(text))) continue;
                candidates.Add((n,a,refs[0],key,text,n.PropertyLinkedText));
            }
            foreach(var group in candidates.GroupBy(i=>(i.Text,i.Link)))
            {
                var rows=group.ToArray();
                if(rows.Length<2 || rows.Select(r=>r.Key).Distinct().Count()!=rows.Length ||
                    Rules.ProcessMark(group.Key.Text) || Rules.ProcessStage(group.Key.Text) || Rules.MatchedMachining(group.Key.Text) ||
                    Rules.InspectionText(group.Key.Text)) continue;
                var keeper=rows[0];
                var targets=rows.Select(r=>r.Entity).ToArray();
                var expected=Binding(model,targets);
                if(expected==null) continue;
                bool Intact(string key,int count)=>keeper.Mark.Visible==visible && !keeper.Mark.IsDangling() &&
                    keeper.Note.GetText()==keeper.Text && keeper.Note.PropertyLinkedText==keeper.Link &&
                    keeper.Mark.GetLeaderCount()==count && Binding(model,keeper.Mark.GetAttachedEntities3() as object[])==key;
                var ok=false;
                try
                {
                    if(!keeper.Mark.SetAttachedEntities(targets) || !Intact(expected,rows.Length)) continue;
                    foreach(var row in rows.Skip(1)) row.Mark.Visible=hidden;
                    ok=rows.Skip(1).All(r=>r.Mark.Visible==hidden) && Intact(expected,rows.Length);
                }
                finally
                {
                    if(!ok)
                    {
                        try
                        {
                            foreach(var row in rows.Skip(1)) if(row.Mark.Visible!=visible) row.Mark.Visible=visible;
                            if(!Intact(keeper.Key,1)) keeper.Mark.SetAttachedEntities(new[]{keeper.Entity});
                            if(!Intact(keeper.Key,1) || rows.Skip(1).Any(r=>r.Mark.Visible!=visible || r.Mark.IsDangling() ||
                                Binding(model,r.Mark.GetAttachedEntities3() as object[])!=r.Key))
                                throw new DrawingToolException("PT15 加工引线未能恢复原始关联，本件未提交。");
                        }
                        catch(COMException ex)
                        {
                            PluginDiagnosticLog.Record("恢复加工引线",ex.ToString());
                            throw new DrawingToolException("PT15 未能核实原有加工引线，本件未提交。");
                        }
                        findings.Add("PT15 已保留原有分项引线，请复核加工范围。");
                    }
                }
            }
        }
        catch(COMException ex) when(!Rules.IsDraftDisconnect(ex.ErrorCode))
        {
            PluginDiagnosticLog.Record("局部加工合注",ex.ToString());
            findings.Add("PT15 未能完整核实加工合注，请复核各处原生引线。");
        }
    }

    private void ReviewProcess(DrawingReadback page,IView[] views,DrawingGeometricControls[] sets,
        string stage,List<string> findings)
    {
        var main=views.FirstOrDefault(v=>v.ReferencedDocument is IPartDoc);
        if(main==null) return;
        var model=(IModelDoc2)main.ReferencedDocument;
        var config=main.ReferencedConfiguration;
        var prefix=model.GetTitle()+" ["+config+"] · ";
        var supplied=page.ProcessFields.TryGetValue((model,config),out var fields)?fields:
            new List<(string Key,string Value,bool Local,bool Printed)>();
        void Review(string reason)
        {
            var key=prefix+reason;
            page.Coverage.Set(key,null);
            if(!findings.Contains(key)) findings.Add(key);
        }
        try
        {
            var actual=new List<ProcessItem>();
            var matching=new List<IView>();
            foreach(var view in views)
            {
                if(!Equals(view.ReferencedDocument,model) || !string.Equals(view.ReferencedConfiguration,config,
                    StringComparison.OrdinalIgnoreCase) || page.UnverifiedDerived.Contains(view)) continue;
                matching.Add(view);
                foreach(var n in page.Notes(view))
                {
                    var text=Rules.ProcessText(page.RequirementText(n));
                    if(Rules.MatchedMachining(text) || Rules.InspectionText(text) || Rules.SealTopics(text)!=Rules.SealTopic.None ||
                        !Rules.ProcessNote(text) && !supplied.Any(p=>p.Local && (p.Value==text ||
                        p.Key+"："+p.Value==text || p.Key+" "+p.Value==text))) continue;
                    if(n.GetAnnotation() is not IAnnotation a || a.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden ||
                        n.IsBomBalloon()) continue;
                    var refs=SurfaceReferences(page.Attached(a));
                    var leaders=a.GetLeaderCount();
                    if(page.Historical && leaders==0 && refs.Length==0 && !Rules.LocalProcess(text) &&
                        supplied.Any(p=>!p.Local && Rules.ProcessConflict(p.Value,text)))
                        Review("RV13 技术要求差异 · "+view.GetName2()+" · 「"+text+"」与模型整体要求可能冲突，保留原文，请核对适用范围。");
                    actual.Add(new ProcessItem{Text=text,View=view.GetName2(),Leader=leaders>0 && leaders==refs.Length,
                        Local=leaders>0 || refs.Length>0 || Rules.LocalProcess(text),
                        Binding=page.Dangling(a)?null:Binding(model,refs)});
                }
            }
            if(!processRead || !complete) Review("PT01 模型加工注解读取不完整，请核对原始设计要求。");
            var ordinary=processItems.Where(p=>!Rules.MatchedMachining(p.Text) && !Rules.InspectionText(p.Text) &&
                Rules.SealTopics(p.Text)==Rules.SealTopic.None).ToArray();
            if(ordinary.Length==0 && actual.Count==0 && supplied.Count==0) return;
            var explicitNotes=ordinary.Select(p=>p.Text).Concat(actual.Select(n=>n.Text))
                .Distinct(StringComparer.Ordinal);
            foreach(var text in explicitNotes)
                foreach(var item in Rules.ProcessParameters(text)) Review(item+" 请核对「"+text+"」。");
            var linked=actual.Where(i=>i.Leader && i.Binding!=null).ToArray();
            var finishFaces=new HashSet<string>(sets.SelectMany(s=>s.items)
                .Where(i=>i.Kind==Finish && !i.Hidden && !i.Dangling && i.Binding!=null)
                .SelectMany(i=>i.Binding.Split(';')),StringComparer.Ordinal);
            var dimensions=new Dictionary<string,HashSet<IDisplayDimension>>();
            bool indexed=false;
            void IndexDimensions()
            {
                if(indexed) return;
                indexed=true;
                var cache=new Dictionary<object,string>();
                var wanted=new HashSet<string>(linked.Where(i=>Rules.ProcessBoundary(i.Text) || Rules.ProcessMark(i.Text))
                    .SelectMany(i=>i.Binding.Split(';')),StringComparer.Ordinal);
                foreach(var v in matching)
                foreach(var d in page.Dimensions(v))
                {
                    var a=page.Annotation(d);
                    if(a==null || page.Dangling(a) || page.Overridden(d) || !d.ShowDimensionValue ||
                        a.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden || !page.OnPaper(a) ||
                        DrawingDimensioner.ReferenceOnly(d,page) || page.StockDimension(v,d) ||
                        DrawingDimensioner.ModelSketchSource(v,d,a,page) || double.IsNaN(page.Value(d))) continue;
                    foreach(var e in SurfaceReferences(page.Attached(a)))
                    {
                        if(e==null) continue;
                        if(!cache.TryGetValue(e,out var id)) cache[e]=id=DrawingDimensioner.PersistentEntity(model,e);
                        if(id==null || !wanted.Contains(id)) continue;
                        if(!dimensions.TryGetValue(id,out var group)) dimensions[id]=group=new();
                        group.Add(d);
                    }
                }
            }
            foreach(var source in ordinary)
            {
                var name="PT20 「"+source.Text+"」";
                if(source.Local && supplied.Any(p=>!p.Local && Rules.ProcessConflict(p.Value,source.Text)))
                    Review("PT17 模型局部要求「"+source.Text+"」与整体要求可能冲突，请确认适用范围。");
                if(!source.Local)
                {
                    if(!supplied.Any(p=>p.Printed && p.Value==source.Text) && !actual.Any(p=>p.Text==source.Text && !p.Local))
                        Review(name+" 请核对图签或技术要求中的整体加工说明。");
                    continue;
                }
                if(source.Binding==null)
                { Review(name+" 模型未提供可核实的加工面引用。");continue; }
                var target=source.Binding.Split(';');
                var covered=new HashSet<string>(linked.Where(p=>p.Text==source.Text)
                    .SelectMany(p=>p.Binding.Split(';')),StringComparer.Ordinal);
                var missing=target.Count(id=>!covered.Contains(id));
                if(missing!=0) Review(name+" 有 "+missing+" 处加工对象未核实同文引线及实体关联。");
                else page.Coverage.Set(prefix+name+" 加工对象及引线",true);
            }
            foreach(var p in supplied)
            {
                var full=p.Key+" "+p.Value;
                if(p.Local && supplied.Any(other=>!other.Local && Rules.ProcessConflict(other.Value,p.Value)))
                    Review("PT17 「"+p.Key+"」与整体工艺要求可能冲突，请核对作用区域。");
                if(p.Local && !linked.Any(n=>n.Text==p.Value || n.Text==full || n.Text==p.Key+"："+p.Value))
                    Review("PT20 「"+p.Key+"」未核实局部要求与实体引线，请核对作用范围。");
                foreach(var item in Rules.ProcessParameters(full))
                    Review(item+" 请核对「"+p.Key+"」的设计要求。");
            }
            foreach(var n in actual)
            {
                var key=n.View+"「"+n.Text+"」";
                if(n.Local && (!n.Leader || n.Binding==null))
                    Review("PT03/08 "+key+" 请核对局部引线、加工面和保护范围。");
                if(!n.Local || n.Binding==null) continue;
                if(ordinary.Any(s=>s.Local && s.Text==n.Text && s.Binding!=null) &&
                    n.Binding.Split(';').Any(id=>!ordinary.Any(s=>s.Text==n.Text && s.Binding!=null &&
                        s.Binding.Split(';').Contains(id))))
                    Review("PT20 "+key+" 引线包含未在同文模型标注中核实的加工对象，请检查是否指错面。");
                if(!ordinary.Any(s=>s.Text==n.Text) && !supplied.Any(p=>p.Value==n.Text ||
                    p.Key+"："+p.Value==n.Text || p.Key+" "+p.Value==n.Text))
                    Review("PT01 "+key+" 未找到相符的原始加工要求，请核对来源。");
                var ids=n.Binding.Split(';');
                if(Rules.ProcessBoundary(n.Text) || Rules.ProcessMark(n.Text))
                {
                    IndexDimensions();
                    if(ids.Any(id=>!dimensions.TryGetValue(id,out var list) || list.Count==0))
                        Review("PT04/10/16 "+key+" 未核实加工边界的尺寸关联，请检查起止、有效长度和分界。");
                    else
                    {
                        var boundaries=ids.All(id=>page.BoundaryControls(dimensions[id],n.Text));
                        if(boundaries) page.Coverage.Set(prefix+"PT16 "+key+" 加工起止及实体范围",true);
                        else Review("PT16 "+key+" 未核实同一加工面上的起止、位置和有效长度，请核对分界。");
                    }
                }
                if(Regex.IsMatch(n.Text,"磨削|抛光") && ids.Any(id=>!finishFaces.Contains(id)))
                    Review("PT13 "+key+" 请核对同一加工面的粗糙度及范围。");
                if(supplied.Any(p=>!p.Local && Rules.ProcessConflict(p.Value,n.Text)) ||
                    linked.Any(o=>!ReferenceEquals(o,n) && Rules.ProcessConflict(o.Text,n.Text) &&
                        o.Binding.Split(';').Intersect(ids).Any()))
                    Review("PT17 "+key+" 与整体要求或同一加工面的说明可能冲突，请确认适用范围。");
            }
            foreach(var group in linked.GroupBy(i=>i.Text))
            {
                var ids=group.SelectMany(i=>i.Binding.Split(';')).ToArray();
                if(ids.Distinct().Count()!=ids.Length)
                    Review("PT15 「"+group.Key+"」在同一加工对象重复，请核对各处引用后合注。");
            }
        }
        catch(COMException ex) when(!Rules.IsDraftDisconnect(ex.ErrorCode))
        {
            PluginDiagnosticLog.Record("加工要求核对",ex.ToString());
            Review("PT20 "+stage+"加工要求读取不完整，请核对标注和原始加工面。");
        }
    }
}
