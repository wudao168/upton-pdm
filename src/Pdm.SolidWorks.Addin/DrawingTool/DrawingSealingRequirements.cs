using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using Rules=Upton.Pdm.SolidWorks.Drawing.DrawingAnnotationRules;
using Topic=Upton.Pdm.SolidWorks.Drawing.DrawingAnnotationRules.SealTopic;

namespace Upton.Pdm.SolidWorks.Drawing;

// 密封用途来自明确的源要求。槽形和尺寸仍由真实实体、同一配置的投影及原生标注核实。
internal sealed partial class DrawingGeometricControls
{
    private sealed class SealRequirement
    {
        internal string Field,Text,Binding,View;
        internal Topic Topics;
        internal bool Local,Leader;
        internal string Clause=>Field==null?Text:Field+" "+Text;
    }

    private readonly List<SealRequirement> sealingRequirements=new();

    private void AddSealingRequirement(string field,string text,string binding,bool local)
    {
        var topics=Rules.SealTopics(field==null?text:field+" "+text);
        if(topics==Topic.None) return;
        sealingRequirements.Add(new SealRequirement
        { Field=field,Text=text,Binding=binding,Local=local || NeedsSealSurface(topics),Topics=topics });
    }

    private static bool NeedsSealSurface(Topic topics)=>(topics&(Topic.Shaft|Topic.Gasket|Topic.Surface|Topic.Coating))!=0;

    internal void ReviewSealing(IModelDoc2 model,string config,DrawingReadback page,IView[] views,List<string> findings,
        CancellationToken stop)
    {
        string title=null;
        void Record(string rule,string description,bool? covered=null)
        {
            title??=model.GetTitle();
            var id=$"{title} [{config}] · {rule} {description}";
            page.Coverage.Set(id,covered);
            if(covered!=true && !findings.Contains(id)) findings.Add(id);
        }
        try
        {
            bool Matches(IView view)=>Equals(view.ReferencedDocument,model) &&
                string.Equals(view.ReferencedConfiguration,config,StringComparison.OrdinalIgnoreCase);
            var scope=views.Where(v=>page.ViewOnPaper(v) && !page.UnverifiedDerived.Contains(v) && Matches(v)).ToArray();
            if(scope.Length==0) return;

            var printed=new List<SealRequirement>();
            void ReadNotes(IView view,bool header)
            {
                foreach(var note in page.Notes(view))
                {
                    stop.ThrowIfCancellationRequested();
                    var raw=page.RequirementText(note);
                    var topics=Rules.SealTopics(raw);
                    if(topics==Topic.None || note.IsBomBalloon() || note.GetAnnotation() is not IAnnotation a ||
                        a.Visible!=(int)swAnnotationVisibilityState_e.swAnnotationVisible ||
                        !page.OnPaper(a) || !Rules.ProcessValue(raw)) continue;
                    var refs=header?Array.Empty<object>():SurfaceReferences(page.Attached(a));
                    var leaders=header?0:a.GetLeaderCount();
                    printed.Add(new SealRequirement
                    {
                        Text=Rules.ProcessText(raw),View=page.ViewName(view),Topics=topics,
                        Local=leaders>0 || refs.Length>0 || NeedsSealSurface(topics),
                        Leader=leaders>0 && leaders==refs.Length,
                        Binding=page.Dangling(a)?null:Binding(model,refs)
                    });
                }
            }

            foreach(var view in scope) ReadNotes(view,false);
            foreach(var sheet in page.Pages)
            {
                if(sheet.FirstOrDefault() is not IView header) continue;
                var models=sheet.Skip(1).OfType<IView>().Where(v=>v.ReferencedDocument is IModelDoc2).ToArray();
                if(models.Length>0 && models.All(Matches)) ReadNotes(header,true);
            }
            if(sealingRequirements.Count==0 && printed.Count==0) return;

            bool SameText(SealRequirement source,SealRequirement note)=>
                Rules.RequirementTextMatches(note.Text,source.Text,source.Field);

            foreach(var source in sealingRequirements.GroupBy(s=>(s.Field,s.Text,s.Binding)).Select(g=>g.First()))
            {
                stop.ThrowIfCancellationRequested();
                var textMatches=printed.Where(note=>SameText(source,note)).ToArray();
                var refs=textMatches.Where(note=>note.Leader && note.Binding!=null).SelectMany(note=>note.Binding.Split(';'))
                    .ToHashSet(StringComparer.Ordinal);
                if(source.Local && source.Binding!=null && !source.Binding.Split(';').All(refs.Contains))
                    Record("SL10",$"「{source.Clause}」请核对指向真实密封对象的原文引线。");
                else if(textMatches.Length==0)
                    Record("SL10",$"未核实设计要求「{source.Clause}」在图中的显示，请核对原生注释或模板链接。");
                else if(source.Local && source.Binding==null)
                    Record("SL10",$"「{source.Clause}」未取得可确认的原始加工面及范围，请核对设计依据。");
                else
                    Record("SL10",$"「{source.Clause}」的原文及适用范围",true);
            }

            var finishFaces=new Lazy<HashSet<string>>(()=>scope.SelectMany(v=>page.Controls(v).items)
                .Where(i=>i.Kind==Finish && !i.Hidden && !i.Dangling && i.Binding!=null)
                .SelectMany(i=>i.Binding.Split(';')).ToHashSet(StringComparer.Ordinal));

            var boundDimensions=new Lazy<Dictionary<string,HashSet<IDisplayDimension>>>(()=>
            {
                var wanted=printed.Where(n=>n.Local && n.Leader && n.Binding!=null &&
                    (n.Topics&(Topic.Shaft|Topic.Gasket|Topic.Coating|Topic.Groove))!=0)
                    .SelectMany(n=>n.Binding.Split(';')).ToHashSet(StringComparer.Ordinal);
                var result=new Dictionary<string,HashSet<IDisplayDimension>>(StringComparer.Ordinal);
                if(wanted.Count==0) return result;
                var identities=new Dictionary<object,string>();
                foreach(var view in scope.Where(v=>!DrawingSheetLayout.Isometric(v)))
                foreach(var dimension in page.Dimensions(view))
                {
                    stop.ThrowIfCancellationRequested();
                    var mark=page.Annotation(dimension);
                    if(mark==null || mark.Visible!=(int)swAnnotationVisibilityState_e.swAnnotationVisible ||
                        page.Dangling(mark) || page.Overridden(dimension) || !dimension.ShowDimensionValue ||
                        !page.OnPaper(mark) || page.StockDimension(view,dimension) ||
                        DrawingDimensioner.ReferenceOnly(dimension,page) || page.Parameter(dimension)?.IsReference()!=false) continue;
                    foreach(var entity in SurfaceReferences(page.Attached(mark))??Array.Empty<object>())
                    {
                        if(entity is not IFace2 && entity is not IEdge) continue;
                        if(!identities.TryGetValue(entity,out var id))
                            identities[entity]=id=DrawingDimensioner.PersistentEntity(model,entity);
                        if(id==null || !wanted.Contains(id)) continue;
                        if(!result.TryGetValue(id,out var existing)) result[id]=existing=new();
                        existing.Add(dimension);
                    }
                }
                return result;
            });

            foreach(var group in printed.GroupBy(n=>(n.Text,n.Binding)))
            {
                stop.ThrowIfCancellationRequested();
                var note=group.First();
                var key=note.View+"「"+note.Text+"」";
                var bindingIds=note.Binding?.Split(';')??Array.Empty<string>();
                bool sourced=sealingRequirements.Any(s=>SameText(s,note) &&
                    (s.Binding==null || bindingIds.Length>0 && bindingIds.All(id=>s.Binding.Split(';').Contains(id))));
                if(!sourced)
                    Record("SL01",key+" 请确认模型或已批准的工程图依据，保留原要求。");
                if(note.Local && (!note.Leader || note.Binding==null))
                    Record("SL10",key+" 请核对密封工作面、引线和实际适用范围。");
                if(note.Leader && note.Binding!=null && (note.Topics&Topic.Surface)!=0 &&
                    note.Text.Contains("粗糙度") && note.Binding.Split(';').Any(id=>!finishFaces.Value.Contains(id)))
                    Record("SL09",key+" 请核对粗糙度或纹理要求是否对应同一密封工作面。");
                bool missingBoundary=note.Leader && bindingIds.Length>0 &&
                    (note.Topics&(Topic.Shaft|Topic.Gasket|Topic.Coating|Topic.Groove))!=0 &&
                    bindingIds.Any(id=>!boundDimensions.Value.TryGetValue(id,out var controls) ||
                    !page.BoundaryControls(controls,note.Text) ||
                    (note.Topics&Topic.Shaft)!=0 && (!controls.Any(d=>page.Kind(d)==swDimensionType_e.swDiameterDimension) ||
                        !controls.Any(d=>page.Kind(d)==swDimensionType_e.swChamferDimension)) ||
                    (note.Topics&Topic.Groove)!=0 && !controls.Any(d=>page.Kind(d)==swDimensionType_e.swDiameterDimension ||
                        (page.Prefix(d)+" "+page.Suffix(d)+" "+page.SelectionName(d)).Contains("深")));
                if(!missingBoundary && note.Leader && bindingIds.Length>0 && sourced &&
                    (note.Topics&(Topic.Shaft|Topic.Gasket|Topic.Coating|Topic.Groove))!=0)
                    Record("SL12",key+" 关联加工边界",true);
                if(missingBoundary && (note.Topics&Topic.Groove)!=0)
                    Record("SL06",key+" 请核对真实槽边、起止或闭合范围及槽深，优先复用清晰剖面。");
                if(missingBoundary && (note.Topics&Topic.Shaft)!=0)
                    Record("SL07",key+" 请核对工作直径、接触长度和入口倒角的实际关联。");
                if(missingBoundary && (note.Topics&Topic.Gasket)!=0)
                    Record("SL08",key+" 请核对实际压紧区域、对应接合面和已指定的控制要求。");
                if(missingBoundary && (note.Topics&Topic.Coating)!=0)
                    Record("SL10",key+" 请核对局部涂覆或禁涂区的边界、适用面以及尺寸适用状态。");
                if((note.Topics&Topic.Ring)!=0 && group.Count()>1 && note.Binding!=null)
                    Record("SL05",key+" 请核对同一安装位置的密封件规格是否重复表达。");
            }

            var leak=sealingRequirements.Where(s=>(s.Topics&Topic.Leak)!=0).ToArray();
            // 同一配置下的分项字段可共同描述一次验收。原生注释各自检查，避免拼接不同试验的条件。
            var fields=leak.Where(s=>s.Field!=null).Select(s=>s.Clause).Distinct().ToArray();
            var leakClauses=leak.Where(s=>s.Field==null).Select(s=>s.Text)
                .Concat(fields.Length==0?Array.Empty<string>():new[]{string.Join("\n",fields)})
                .Concat(printed.Where(n=>(n.Topics&Topic.Leak)!=0 && !leak.Any(s=>SameText(s,n))).Select(n=>n.Text));
            foreach(var clause in leakClauses.Distinct(StringComparer.Ordinal))
            {
                var missing=Rules.MissingLeakFields(clause).ToArray();
                if(missing.Length>0)
                    Record("SL11",$"「{clause}」请对照已批准的检验依据核对{string.Join("、",missing)}。");
            }
        }
        catch(COMException error) when(!Rules.IsDraftDisconnect(error.ErrorCode))
        {
            PluginDiagnosticLog.Record("密封要求核对",error.ToString());
            Record("SL12","密封要求或投影引用未完整读取，请复核源图和配置。");
        }
    }
}

internal sealed partial class DrawingDimensioner
{
    private static bool IsNamedSealGroove(object first,object last)
    {
        // 两个实际槽边必须共用同一槽底面。只接受该面所属特征明确给出的密封用途。
        return AdjacentFaces(first).Intersect(AdjacentFaces(last))
            .Any(face=>Rules.SealGrooveName((face.GetFeature() as IFeature)?.Name));
    }
}
