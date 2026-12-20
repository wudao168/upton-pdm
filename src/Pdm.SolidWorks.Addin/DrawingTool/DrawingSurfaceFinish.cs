using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace Upton.Pdm.SolidWorks.Drawing;

internal sealed partial class DrawingGeometricControls
{
    // D252 原生字段分别读取。相同数值的 Ra/Rz、上下限、取样长度或加工方式不能互相代替。
    private sealed class FinishSpec
    {
        private static readonly int[] fields=Enum.GetValues(typeof(swSurfaceFinishSymbolText_e)).Cast<int>().Distinct().ToArray();
        private int symbol,texture,lay;
        private bool around;
        private string[] text;
        private string[] runs;
        internal bool Complete=>text.Any(t=>t.Length!=0) || runs.Length==0;
        internal static FinishSpec Read(ISFSymbol s)
        {
            var kind=(swSFSymType_e)s.GetSymbol();
            var count=s.GetTextCount();
            string Clean(string value)=>(value??"").Trim();
            return new FinishSpec
            {
                symbol=(int)kind,
                lay=s.GetDirectionOfLay(),
                texture=kind is swSFSymType_e.swSFJIS_Basic or swSFSymType_e.swSFJIS_No_Machining ?
                    s.GetSymbolSurfaceTexture():0,
                around=kind is swSFSymType_e.swSFBasic or swSFSymType_e.swSFMachining_Req or
                    swSFSymType_e.swSFDont_Machine ? s.GetSymbolAllAround():false,
                text=fields.Select(f=>Clean(s.GetText(f))).ToArray(),
                runs=Enumerable.Range(0,count).Select(i=>Clean(s.GetTextAtIndex(i))).Where(t=>t.Length!=0).ToArray()
            };
        }

        internal bool Same(FinishSpec other)=>other!=null && Complete && other.Complete &&
            symbol==other.symbol && texture==other.texture && lay==other.lay && around==other.around &&
            text.SequenceEqual(other.text) && runs.SequenceEqual(other.runs);

        internal bool WrongValue(FinishSpec other)
        {
            if(other==null) return false;
            if(symbol!=other.symbol || around!=other.around || texture!=other.texture || lay!=other.lay) return true;
            // 不把显示小数位或空字段当成已证实的数值错误。
            bool Number(string s,out decimal v)=>decimal.TryParse(s.Replace(',','.'),
                NumberStyles.AllowDecimalPoint,CultureInfo.InvariantCulture,out v);
            for(int i=0;i<fields.Length;i++)
                if(Number(text[i],out var a) && Number(other.text[i],out var b) && a!=b) return true;
            return false;
        }
    }

    private static object[] SurfaceReferences(object[] refs)
    {
        if(refs==null) return null;
        return refs.Select(e=>e is ISilhouetteEdge outline && outline.GetFace() is IFace2 face ? (object)face:e).ToArray();
    }

    internal static void TrackFinishes(int mask,Array imported,HashSet<IAnnotation> created)
    {
        if((mask&FinishMask)==0 || imported==null) return;
        foreach(var o in imported)
        try
        {
            var a=o as IAnnotation ?? (o as ISFSymbol)?.GetAnnotation() as IAnnotation;
            if(a!=null && a.GetType()==Finish) created.Add(a);
        }
        catch(COMException ex){PluginDiagnosticLog.Record("识别新建粗糙度符号",ex.ToString());}
    }

    // D254 仅隐藏本次原生导入产生的多投影副本。范围不清、同视图、多引线、不同加工面均保留。
    internal void ReduceFinishCopies(IModelDoc2 model,IView[] views,IView front,HashSet<IAnnotation> created,List<string> findings)
    {
        if(!complete || !finishComplete || model is not IPartDoc) return;
        var sources=items.Where(i=>i.Kind==Finish && !i.Hidden && !i.Dangling && i.FaceOnly &&
            i.Surface?.Complete==true && !i.Binding.Contains(";")).GroupBy(i=>i.Binding)
            .Where(g=>g.Count()==1).ToDictionary(g=>g.Key,g=>g.First().Surface);
        if(sources.Count==0) return;
        var representatives=new Dictionary<string,(IView View,IAnnotation Symbol)>();
        foreach(var view in views.OrderByDescending(v=>ReferenceEquals(v,front)))
        try
        {
            if(view.GetSFSymbolCount()==0 || view.GetSFSymbols() is not object[] symbols) continue;
            foreach(var sf in symbols.OfType<ISFSymbol>())
            {
                if(sf.GetAnnotation() is not IAnnotation a || !created.Contains(a) || a.IsDangling() ||
                    a.Visible!=(int)swAnnotationVisibilityState_e.swAnnotationVisible || a.GetLeaderCount()>1 ||
                    a.GetAttachedEntities3() is not object[] {Length:1} refs || refs[0] is not IFace2 ||
                    a.GetDisplayData() is not IDisplayData display || display.GetLineCount()==0) continue;
                var key=Binding(model,refs);
                if(key==null || !sources.TryGetValue(key,out var source) || !source.Same(FinishSpec.Read(sf))) continue;
                if(!representatives.TryGetValue(key,out var first))
                {
                    representatives.Add(key,(view,a));
                    continue;
                }
                if(first.View==view || first.Symbol==a || first.Symbol.IsDangling() ||
                    first.Symbol.Visible!=(int)swAnnotationVisibilityState_e.swAnnotationVisible) continue;
                bool accepted=false;
                try
                {
                    a.Visible=(int)swAnnotationVisibilityState_e.swAnnotationHidden;
                    accepted=a.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden &&
                        first.Symbol.Visible==(int)swAnnotationVisibilityState_e.swAnnotationVisible &&
                        !first.Symbol.IsDangling() && Binding(model,first.Symbol.GetAttachedEntities3() as object[])==key;
                }
                finally
                {
                    if(!accepted)
                    {
                        a.Visible=(int)swAnnotationVisibilityState_e.swAnnotationVisible;
                        findings.Add(view.GetName2()+" · D254 请人工核对多视图粗糙度及关联。");
                    }
                }
            }
        }
        catch(COMException ex)
        {
            PluginDiagnosticLog.Record("粗糙度跨视图去重",ex.ToString());
            findings.Add(view.GetName2()+" · D254 未能确认粗糙度标注范围，请核对重复项。");
        }
    }

    private void ReviewFinishes(DrawingReadback page,IView[] views,DrawingGeometricControls[] sets,
        string stage,List<string> findings,bool historical,bool reliable)
    {
        var expected=items.Where(i=>i.Kind==Finish).ToArray();
        var shown=sets.SelectMany(s=>s.items).Where(i=>i.Kind==Finish && !i.Hidden).ToArray();
        var faces=new HashSet<string>(expected.Where(i=>!i.Dangling && i.FaceOnly)
            .SelectMany(i=>i.Binding.Split(';')),StringComparer.Ordinal);
        foreach(var v in views) page.FinishFaces[v]=faces;
        if(expected.Length==0 && shown.Length==0) return;
        var prefix=(historical?stage+" · ":"")+"D255 ";
        void Report(string message){if(!findings.Contains(message)) findings.Add(message);}
        foreach(var item in shown)
        {
            if(item.Dangling) Report(prefix+item.View+" "+item.Description+" 已失联，请重新核对加工面。");
            else if(!item.Placed) Report(item.View+" · D253 "+item.Description+" 未取得完整符号范围，请核对位置和引线。");
        }
        // 只按实体面形成覆盖证据。未知边、未解析的轮廓和范围不明的符号不替代单面要求。
        var valid=shown.Where(i=>!i.Dangling && i.FaceOnly).ToArray();
        var consumed=new HashSet<Item>();
        var unresolved=shown.Any(i=>i.Dangling || !i.FaceOnly);
        int index=0;
        foreach(var source in expected)
        {
            var key=prefix+source.Description+" · "+(++index);
            if(source.Dangling || !source.FaceOnly || source.Surface?.Complete!=true)
            {
                page.Coverage.Set(key,null);
                Report(key+" 无法核实模型加工面或粗糙度原始字段，请人工确认。");
                continue;
            }
            var linked=valid.Where(t=>t.Binding==source.Binding).ToArray();
            var match=linked.FirstOrDefault(t=>source.Surface.Same(t.Surface));
            if(match!=null)
            {
                consumed.Add(match);
                page.Coverage.Set(key,match.Placed?true:null);
                continue;
            }
            var unique=linked.Length==1 && expected.Count(i=>i.Binding==source.Binding)==1;
            if(reliable && unique && !source.Hidden && source.Surface.WrongValue(linked[0].Surface))
            {
                var message=key+" 与 "+linked[0].View+" 同一加工面的粗糙度数值或加工要求不一致";
                if(!historical) throw new DrawingToolException(message+"，本件未提交，请核对原生符号。");
                Report(message+"，请核对原图。");
            }
            var missing=reliable && !source.Hidden && !unresolved && linked.Length==0 &&
                !valid.Any(t=>t.Binding.Split(';').Intersect(source.Binding.Split(';')).Any());
            page.Coverage.Set(key,missing?false:null);
            Report(key+(missing?" 对应加工面缺少专用粗糙度，请补标。":" 需核对实际加工面、粗糙度数值及适用范围。"));
        }
        foreach(var item in shown.Where(i=>!i.Dangling && !consumed.Contains(i)))
        {
            if(item.FaceOnly && consumed.Any(i=>i.Binding==item.Binding && i.Surface.Same(item.Surface)))
                Report(item.View+" · D254 "+item.Description+" 同一加工面重复标注，请核对。");
            else Report(prefix+item.View+" "+item.Description+" 未能与模型单项要求对应，请核对适用范围。");
        }
    }
}

internal sealed partial class DrawingDimensioner
{
    // 只对明确配合代号或模型已命名的配合特征提示。没有粗糙度要求时不计入缺失。
    private void CheckFitSurface(IView view,IAnnotation annotation,string selection,List<string> findings)
    {
        if(!audit.FinishFaces.TryGetValue(view,out var faces)) return;
        if(faces.Count>0 && view.ReferencedDocument is IModelDoc2 model)
        {
            var refs=audit.Attached(annotation);
            var surfaces=refs.OfType<IFace2>().Concat(refs.OfType<IEdge>().SelectMany(AdjacentFaces)
                .Where(f=>f.GetSurface() is ISurface surface && surface.IsCylinder())).Distinct().ToArray();
            if(surfaces.Length>0 && surfaces.All(f=>faces.Contains(AttachedId(model,f)))) return;
        }
        var message=view.GetName2()+" · D255 "+selection+" 配合面未核实单独粗糙度，请确认图纸统一要求是否适用。";
        if(!findings.Contains(message)) findings.Add(message);
    }
}
