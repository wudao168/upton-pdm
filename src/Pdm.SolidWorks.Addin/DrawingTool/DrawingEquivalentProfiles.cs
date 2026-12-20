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
    private static bool EquivalentProfiles(ViewGeometry front,ViewGeometry side,ViewGeometry end)
    {
        if(front==null || side==null || end==null || !(front.Scale>0) ||
            Math.Abs(front.Scale-side.Scale)>1e-9 || FindMainCircle(end) is not Anchor axis ||
            !ExteriorCylinderRim(axis) || !CircleFillsBody(end,axis) ||
            !AxialProjection(front.View,axis.Axis,out var first,out _) ||
            !AxialProjection(side.View,axis.Axis,out var second,out _) || first || second ||
            side.View.GetBaseView()==null || new[]{front,side,end}.Any(g=>g.View.IsBroken() || g.View.IsCropped() ||
              g.View.GetBreakOutSectionCount()!=0 || g.View.GetSection()!=null || g.View.GetDetail()!=null)) return false;
        var a=front.Bounds.Inset(front.Border);
        var b=side.Bounds.Inset(side.Border);
        if(!a.Valid || !b.Valid || Math.Abs(a.Width-b.Width)>Rules.StationTolerance*front.Scale ||
            Math.Abs(a.Height-b.Height)>Rules.StationTolerance*front.Scale ||
            !RevolvedOnly(front.View,axis.Axis,allowFillets:true)) return false;
        var m=front.View.ModelToViewTransform?.ArrayData as double[];
        var n=side.View.ModelToViewTransform?.ArrayData as double[];
        return m?.Length>=9 && n?.Length>=9 && m[1]*n[1]+m[4]*n[4]+m[7]*n[7]>.999999;
    }

    private readonly List<(string View,string Parameter,int Kind,string Text)> mergedProfiles=new();

    private bool MergeEquivalentSide(ViewGeometry front,ViewGeometry side,ViewGeometry end,IView[] views,List<string> findings)
    {
        if(!EquivalentProfiles(front,side,end)) return false;
        var source=side.View;
        var target=front.View;
        var name=source.GetName2();
        var main=target.GetName2();
        if(retainedSpans.Any(e=>e.View==name) || views.Any(v=>v.GetBaseView() is IView parent && parent.GetName2()==name)) return true;
        for(var note=source.GetFirstAnnotation3();note!=null;note=note.GetNext3())
            if(note.Visible!=(int)swAnnotationVisibilityState_e.swAnnotationHidden &&
                note.GetType()!=(int)swAnnotationType_e.swDisplayDimension && note.GetType()!=(int)swAnnotationType_e.swCenterLine) return true;
        if(audit!=null)
        {
            findings.Add(name+" · DC09 与主视图轴向表达等效，可核对尺寸关联后精简。");
            return true;
        }
        var copies=new List<IDisplayDimension>();
        var proof=new List<(string,string,int,string)>();
        var removed=false;
        try
        {
            foreach(var d in Dimensions(source).ToArray())
            {
                stop.ThrowIfCancellationRequested();
                if(d.GetAnnotation() is not IAnnotation note) return true;
                if(note.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden) continue;
                if(DrawingInspection.Protected(d) || note.IsDangling() || d.IsHoleCallout() || d.IsLinked || d.GetOverride() || IsOrdinate(d) ||
                    !d.ShowDimensionValue || note.GetPosition() is not double[] pos || pos.Length<2 ||
                    Rules.ReadbackKey(d.GetNameForSelection(),name,out var model)==null || !model ||
                    d.GetDimension2(0) is not IDimension original || string.IsNullOrWhiteSpace(original.FullName)) return true;
                var key=original.FullName;
                var value=ReadValue(d);
                var text=DisplayText(d);
                if(string.IsNullOrEmpty(text)) return true;
                bool Match(IDisplayDimension item)=>item.GetAnnotation() is IAnnotation a &&
                    a.Visible!=(int)swAnnotationVisibilityState_e.swAnnotationHidden &&
                    item.GetDimension2(0)?.FullName==key;
                var copy=Dimensions(target).FirstOrDefault(Match);
                if(copy==null)
                {
                    var x=pos[0]+front.Bounds.X-side.Bounds.X;
                    var y=pos[1]+front.Bounds.Y-side.Bounds.Y;
                    if(!CanPlace(x,y)) return true;
                    document.ClearSelection2(true);
                    if(!note.Select3(false,null)) return true;
                    ((IDrawingDoc)document).DragModelDimension(main,1,x,y,0);
                    copy=Dimensions(target).FirstOrDefault(Match);
                    if(copy==null) return true;
                    copies.Add(copy);
                }
                if(copy.Type2!=d.Type2 || copy.GetOverride() || !copy.ShowDimensionValue ||
                    !EquivalentValue(ReadValue(copy),value) || DisplayText(copy)!=text ||
                    copy.GetAnnotation() is not IAnnotation attached || attached.IsDangling() ||
                    attached.GetAttachedEntities3() is not object[] refs ||
                    !refs.Any(e=>e is IEdge or IVertex or ISilhouetteEdge or IFace2)) return true;
                proof.Add((main,key,copy.Type2,text));
            }
            document.ClearSelection2(true);
            if(!document.Extension.SelectByID2(name,"DRAWINGVIEW",0,0,0,false,0,null,0) ||
                !document.Extension.DeleteSelection2(0)) return true;
            removed=true;
            mergedProfiles.AddRange(proof);
            layoutGeometry.Remove(source);
            layoutSide=null;
            PluginDiagnosticLog.Record("工程图视图精简",name+" · DC09 已核对主视图同源尺寸 "+proof.Count+" 项，保留端面图。");
            return true;
        }
        finally
        {
            document.ClearSelection2(true);
            if(!removed)
            {
                foreach(var copy in copies) HideDimension(copy);
                findings.Add(name+" · DC09 未能验证所有尺寸的迁移，保留原视图。");
            }
        }
    }

    internal void VerifyMergedProfiles(DrawingReadback snapshot)
    {
        foreach(var item in mergedProfiles)
        {
            var main=snapshot.Views.FirstOrDefault(v=>v.GetName2()==item.View);
            if(main==null || !snapshot.Dimensions(main).Any(d=>d.Type2==item.Kind && !snapshot.Overridden(d) &&
                snapshot.Annotation(d) is IAnnotation a && !snapshot.Dangling(a) &&
                a.Visible!=(int)swAnnotationVisibilityState_e.swAnnotationHidden &&
                snapshot.ModelParameterName(d)==item.Parameter && DisplayText(d)==item.Text &&
                snapshot.Attached(a).Any(e=>e is IEdge or IVertex or IFace2 or ISilhouetteEdge)))
                throw new DrawingToolException("DC09 主视图未能保留原模型尺寸或公差，未提交本件。");
        }
    }
}
