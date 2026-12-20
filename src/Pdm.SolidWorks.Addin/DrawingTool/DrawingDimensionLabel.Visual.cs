using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using SolidWorks.Interop.sldworks;
using Rules=Upton.Pdm.SolidWorks.Drawing.DrawingAnnotationRules;

namespace Upton.Pdm.SolidWorks.Drawing;

internal static partial class DrawingAnnotationRules
{
    internal const int VisualRepairRounds=2;
    internal const double MaxVisualGap=NeighbourTextGap;
    internal static double VisualClearance(bool sameView,double textHeight,double step)
    {
        var extra=Math.Min(MaxVisualGap,Math.Min(textHeight*.65,step*.5))-2*TextClearance;
        return Math.Max(TextGap(sameView),extra);
    }
}

internal sealed partial class DrawingDimensionLabel
{
    private double nativeHeight;
    private double visualStep=RowStep;
    private Segment[] axes=Array.Empty<Segment>();
    private bool AxisThrough(DrawingBounds box)
    {
        var ink=box.Inset(Rules.TextClearance);
        foreach(var axis in axes) if(axis.Crosses(ink)) return true;
        return false;
    }

    private double Clearance(DrawingDimensionLabel other) => Rules.VisualClearance(
        ReferenceEquals(View,other.View),Math.Max(nativeHeight,other.nativeHeight),visualStep);

    // V31 每个图面快照只读一次原生中心线。移动文字而不裁短中心线。
    private static void AttachAxes(IEnumerable<IView> views,IEnumerable<DrawingDimensionLabel> labels,
        double step,List<string> issues=null)
    {
        var grouped=labels.ToLookup(l=>l.View);
        foreach(var view in views.Distinct())
        {
            if(!grouped.Contains(view)) continue;
            var segments=new List<Segment>();
            try
            {
                if(view.GetCenterLineCount()>0 && view.GetCenterLines() is object[] lines)
                foreach(var line in lines.OfType<ICenterLine>())
                {
                    if(line.GetAnnotation() is not IAnnotation note || note.IsDangling() ||
                        note.Visible==(int)global::SolidWorks.Interop.swconst.swAnnotationVisibilityState_e.swAnnotationHidden ||
                        note.GetDisplayData() is not IDisplayData data) continue;
                    var count=data.GetLineCount();
                    for(int i=0;i<count;i++)
                    {
                        if(data.GetLineAtIndex3(i) is not double[] {Length:>=10} points) continue;
                        var k=points.Length-6;
                        segments.Add(new Segment(points[k],points[k+1],points[k+3],points[k+4]));
                    }
                }
            }
            catch(COMException e)
            {
                PluginDiagnosticLog.Record("中心线净空",e.ToString());
                issues?.Add("V31 未能读取完整中心线，请核对文字是否被穿过。");
            }
            var snapshot=segments.ToArray();
            foreach(var label in grouped[view])
            {
                label.axes=snapshot;
                if(step>0) label.visualStep=step;
            }
        }
    }

    // V33～V34 仅比较平行区段的共同长度。单个交点、短箭头或已确认的共基准界线不报重叠。
    private static bool LongOverlap(DrawingDimensionLabel a,DrawingDimensionLabel b,bool witness)
    {
        if(a.LinearAxis<0 || a.LinearAxis!=b.LinearAxis || a.Ordinate || b.Ordinate) return false;
        var axis=witness ? 1-a.LinearAxis : a.LinearAxis;
        foreach(var s in a.Lines)
        {
            if(!s.Measurement(axis,out var x,out var x1,out var x2)) continue;
            foreach(var t in b.Lines)
            {
                if(!t.Measurement(axis,out var y,out var y1,out var y2) ||
                    Math.Abs(x-y)>Rules.TextClearance) continue;
                var common=Math.Min(Math.Max(x1,x2),Math.Max(y1,y2))-Math.Max(Math.Min(x1,x2),Math.Min(y1,y2));
                if(common>=Math.Max(Rules.DetailCrowdingGap,Math.Min(a.visualStep,b.visualStep))) return true;
            }
        }
        return false;
    }

    private static void CheckAdjacentViews(IReadOnlyList<DrawingDimensionLabel> labels,string page,List<string> issues)
    {
        var refs=new Dictionary<IAnnotation,object[]>();
        object[] References(IAnnotation note)
        {
            if(refs.TryGetValue(note,out var known)) return known;
            try { return refs[note]=note.GetAttachedEntities3() as object[] ?? Array.Empty<object>(); }
            catch(COMException e)
            {
                PluginDiagnosticLog.Record("尺寸界线引用",e.ToString());
                return refs[note]=Array.Empty<object>();
            }
        }
        var row=labels.Select(l=>(Item:l,Area:l.Envelope)).OrderBy(l=>l.Area.Left).ToArray();
        for(int i=0;i<row.Length;i++)
        for(int j=i+1;j<row.Length && row[j].Area.Left<=row[i].Area.Right+Rules.TextClearance;j++)
        {
            if(!row[i].Area.Intersects(row[j].Area,-Rules.TextClearance)) continue;
            var a=row[i].Item;
            var b=row[j].Item;
            string reason=null;
            if(!ReferenceEquals(a.View,b.View))
            {
                if(a.LineIntersects(b)) reason="V47 相邻视图标注线相互穿插";
            }
            else if(LongOverlap(a,b,false) && !a.RailConflict(b)) reason="V33 不同尺寸线长距离贴合";
            else if(LongOverlap(a,b,true) && a.Annotation!=null && b.Annotation!=null)
            {
                var left=References(a.Annotation);
                var right=References(b.Annotation);
                if(left.Length>0 && right.Length>0 && !left.Any(r=>r!=null && right.Contains(r)))
                    reason="V34 尺寸界线长距离重叠，未确认共用实体基准";
            }
            if(reason!=null) issues.Add(page+" · "+reason+"（"+Rules.FindingLabel(a.Text)+" / "+Rules.FindingLabel(b.Text)+"），请核对分侧和层距。");
        }
    }
}
