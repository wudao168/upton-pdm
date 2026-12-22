using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using Rules=Upton.Pdm.SolidWorks.Drawing.DrawingAnnotationRules;

namespace Upton.Pdm.SolidWorks.Drawing;

internal sealed partial class DrawingDimensioner
{
    private sealed class MarkPick
    {
        internal double X,Y;
    }

    private bool ConnectedRing(ICenterMark mark,ViewGeometry g,Anchor[] row)
    {
        if(mark==null || mark.Style!=(int)swCenterMarkStyle_e.swCenterMark_CircularGroup ||
            mark.GroupCount<row.Length || mark.GroupCount>row.Length+1 || mark.HasDetachCenterMark() ||
            FindMainCircle(g) is not Anchor center) return false;
        var points=Enumerable.Range(0,mark.GroupCount).Select(i=>mark.GetPosition(i) as double[]).ToArray();
        if(points.Any(p=>p==null || p.Length<3)) return false;
        // SW2022 的圆周组可包含一个额外的基准圆心。所有点必须由同一个变换吻合，不能混用坐标系。
        bool Matches(Func<double[],double[]> project)
        {
            var remaining=row.ToList();
            if(points.Length==row.Length+1) remaining.Add(center);
            foreach(var raw in points)
            {
                var p=project(raw);
                if(p==null) return false;
                var index=remaining.FindIndex(h=>Math.Abs(h.X-p[0])<=Rules.StationTolerance*g.Scale &&
                    Math.Abs(h.Y-p[1])<=Rules.StationTolerance*g.Scale);
                if(index<0) return false;
                remaining.RemoveAt(index);
            }
            return remaining.Count==0;
        }
        if(Matches(p=>p)) return true;
        if(g.View.Position is double[] pos && Matches(p=>new[]{pos[0]+p[0]*g.Scale,pos[1]+p[1]*g.Scale})) return true;
        var t=g.View.ModelToViewTransform;
        if(t!=null && Matches(p=>Project(p,null,t))) return true;
        if(g.View.GetSketch() is ISketch sketch && sketch.ModelToSketchTransform?.Inverse() is MathTransform plane &&
            Matches(p=>Project(p,plane,null))) return true;
        // 正投影视图可在图面内旋转，组内包含基准中心时也必须使用同一旋转。
        if(g.View.Position is not double[] origin) return false;
        return Matches(p=>new[]{origin[0]-p[1]*g.Scale,origin[1]+p[0]*g.Scale}) ||
            Matches(p=>new[]{origin[0]+p[1]*g.Scale,origin[1]-p[0]*g.Scale}) ||
            Matches(p=>new[]{origin[0]-p[0]*g.Scale,origin[1]-p[1]*g.Scale});
    }

    // 原生中心符号线选中时是 CENTERMARKSYM，尺寸附着对象由 SW 作为外部草图段返回。
    private bool SelectMark(MarkPick pick,bool append) =>
        document.Extension.SelectByID2("","CENTERMARKSYM",pick.X,pick.Y,0,append,0,null,0);

    private readonly List<(IView View,IDisplayDimension Dimension,double Radius,ViewGeometry Geometry,double X,double Y)> pitchRays=new();

    private bool VerifiedRingDimension(IDisplayDimension d,ViewGeometry g,Anchor[] row,double size,double? angle)
    {
        var ann=d.GetAnnotation() as IAnnotation;
        if(ann==null || ann.IsDangling() || d.GetOverride() || !d.ShowDimensionValue) return false;
        var count=ann.GetAttachedEntityCount3();
        var types=ann.GetAttachedEntityTypes() as int[] ?? Array.Empty<int>();
        var data=d.GetDisplayData() as IDisplayData;
        var n=data?.GetArrowHeadCount()??0;
        var a=n>0 ? data.GetArrowHeadAtIndex2(0) as double[] : null;
        var b=n>1 ? data.GetArrowHeadAtIndex2(1) as double[] : null;
        var hub=FindMainCircle(g);
        var x=hub?.X??double.NaN;var y=hub?.Y??double.NaN;
        var single=!angle.HasValue && n==1 && !d.DisplayAsLinear &&
            Rules.OuterLeaderTip(a,x,y,size,g.Scale);
        var valid=angle.HasValue ? Rules.PitchAngleArrows(a,b,x,y,angle.Value) : single ||
            !d.DisplayAsLinear && Rules.RecessArrows(a,b,x,y,size,g.Scale) &&
            Rules.SlopedLeader(a[0]-b[0],a[1]-b[1]);
        PluginDiagnosticLog.Record("节圆复核",d.GetNameForSelection()+" · "+valid+" · "+count+" · "+
            string.Join(",",types)+" · "+n+" · "+x+","+y+" · "+
            string.Join(",",(a??Array.Empty<double>()).Take(2))+" / "+string.Join(",",(b??Array.Empty<double>()).Take(2)));
        if(!valid || count!=(angle.HasValue?2:1) || (!single && n!=2) || types.Length!=count ||
            types.Any(t=>t!=(int)swSelectType_e.swSelEXTSKETCHSEGS) ||
            !CenterMarks(g.View).Any(mark=>ConnectedRing(mark,g,row))) return false;
        if(!angle.HasValue) pitchRays.Add((g.View,d,size*g.Scale/2,g,x,y));
        return true;
    }

    // H45 被切断的沉孔入口可能只有独立中心符号。以完整可见的底孔圆预选整组，
    // 必须回读同一组全部孔心，再将圆周连接线作为直径与首孔方向的关联依据。
    private void EnsureShoulderMarks(ViewGeometry g)
    {
        if(g.Circles.Count<3 || FindMainCircle(g) is not Anchor center || !CylinderRim(center)) return;
        VerifiedCounterbores(g);
        foreach(var row in g.ConfirmedShoulders)
        {
            if(!BoltPattern(g,row,out _,out _) || CenterMarks(g.View).Any(m=>ConnectedRing(m,g,row))) continue;
            document.ClearSelection2(true);
            try
            {
                var ordered=row.OrderBy(h=>Math.Atan2(h.Y-center.Y,h.X-center.X)).ToArray();
                if(!ordered.Select((h,i)=>g.View.SelectEntity(h.Entity,i>0)).All(ok=>ok)) continue;
                var mark=DrawingSheetLayout.PlaceNativeAnnotation(document,
                    ()=>((IDrawingDoc)document).InsertCenterMark3((int)swCenterMarkStyle_e.swCenterMark_CircularGroup,false,false));
                PluginDiagnosticLog.Record("H45 圆周中心线",g.View.GetName2()+" · 孔数 "+row.Length+
                    " · 原生组 "+mark?.GroupCount+" · 核实 "+ConnectedRing(mark,g,row));
            }
            catch(COMException error) { RecordNativeAnnotation("沉孔圆周中心线",g.View,error); }
            finally { document.ClearSelection2(true); }
        }
    }

    private bool NativeRing(ViewGeometry g,Anchor[] row,double diameter,double angle,bool phase,
        Action<IDisplayDimension> accept=null)
    {
        if(FindMainCircle(g) is not Anchor center) return false;
        var r=diameter*g.Scale/2;
        var theta=angle*Math.PI/180;
        if(phase && Math.Abs(theta)*diameter/2<=Rules.StationTolerance) return true;
        var name=g.View.GetName2();
        try
        {
            foreach(var group in CenterMarks(g.View))
            {
                if(group.GroupCount<2) continue;
                if(!ConnectedRing(group,g,row)) continue;
                var flags=group.ConnectionLines;
                {
                    // H66 连接圆和首孔半径是尺寸引用几何。只对新图已核实的完整孔组补线，
                    // 保留模板的中心线样式、原有连接和系统选项。先完成径向引用，再量节圆。
                    var required=(int)swCenterMarkConnectionLine_e.swCenterMark_ShowCircularConnectLines;
                    if(phase) required|=(int)swCenterMarkConnectionLine_e.swCenterMark_ShowRadialConnectLines |
                        (int)swCenterMarkConnectionLine_e.swCenterMark_ShowBaseCenterMarkLines;
                    if((flags&required)!=required)
                    {
                        if(audit!=null) continue;
                        group.ConnectionLines=flags|required;
                        PluginDiagnosticLog.Record("H66 节圆",name+" · 连接线 "+flags+" → "+group.ConnectionLines);
                        if((group.ConnectionLines&required)!=required || !ConnectedRing(group,g,row)) continue;
                    }
                    // 节圆优先选下方斜向，给需要避开削平轮廓的外径保留横向扇区。
                    foreach(var direction in new[]{-Math.PI*.64,Math.PI*.62,-Math.PI/6})
                    {
                        MarkPick Pick(double a,double k)=>new MarkPick{X=center.X+k*r*Math.Cos(a),
                            Y=center.Y+k*r*Math.Sin(a)};
                        var dir=phase?theta/2:direction;
                        var reach=phase?r*.78:Math.Max(g.Bounds.Width,g.Bounds.Height)/2+Offset*2;
                        if(!phase && row.Any(h=>Math.Pow(h.X-center.X-r*Math.Cos(dir),2)+Math.Pow(h.Y-center.Y-r*Math.Sin(dir),2)
                            <=Math.Pow(h.Diameter*g.Scale/2+Rules.LeaderTextClearance,2))) continue;
                        var x=center.X+reach*Math.Cos(dir);var y=center.Y+reach*Math.Sin(dir);
                        if(!CanPlace(x,y)) continue;
                        IDisplayDimension Create()
                        {
                            var d=(phase?document.AddDimension2(x,y,0):document.AddDiameterDimension2(x,y,0)) as IDisplayDimension;
                            return d;
                        }
                        if(TryCreate(g,phase?Pick(0,.18):Pick(dir,1),phase?Pick(theta,.65):null,
                            phase?theta:diameter,phase?swDimensionType_e.swAngularDimension:swDimensionType_e.swDiameterDimension,
                            Create,accepted:accept,prepare:d=>{
                                document.ClearSelection2(true);
                            },verify:d=>VerifiedRingDimension(d,g,row,diameter,phase?theta:null)))
                        {
                            return true;
                        }
                        if(phase) break;
                    }
                }
            }
        }
        catch(COMException error){RecordNativeAnnotation("环形引用",g.View,error);}
        return false;
    }
}
