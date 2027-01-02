#nullable enable
using System;

namespace Upton.Pdm.SolidWorks.Drawing;

internal static partial class DrawingAnnotationRules
{
    // F07～F10/F16～F19。返回值为图纸方向，±1 对应右/左，±2 对应上/下。
    // 加工面的有向法线必须转入实际母图坐标（含主视图旋转），不能按三维视向名称摆放。
    internal static int ProjectionRay(double[]? matrix,double[]? normal,bool firstAngle)
    {
        if(normal==null || normal.Length<3) return 0;
        return ProjectionRay(matrix,normal[0],normal[1],normal[2],firstAngle);
    }

    private static int ProjectionRay(double[]? matrix,double x,double y,double z,bool firstAngle)
    {
        if(matrix==null || matrix.Length<9 ||
           !(Math.Abs(x*matrix[2]+y*matrix[5]+z*matrix[8])<=1e-7)) return 0;
        for(int i=0;i<2;i++)
        {
            var dot=x*matrix[i]+y*matrix[i+3]+z*matrix[i+6];
            if(TrueShape(dot)) return (firstAngle?-1:1)*Math.Sign(dot)*(i+1);
        }
        return 0;
    }

    internal static int DirectionPriority(double[]? front,double[]? normal)
    {
        // 观察方向与投影法无关。俯、左、右、仰、后；未核实的方向不参与替代。
        if(front==null || normal==null) return 6;
        var ray=ProjectionRay(front,normal,false);
        return ray switch { 2=>0, -1=>1, 1=>2, -2=>3, _=>ProjectionCosine(normal,front)<-.99999999 ? 4 : 5 };
    }

    internal static bool OnProjectionRay(int ray,double dx,double dy) =>
        (Math.Abs(ray)==1 && dx*Math.Sign(ray)>StationTolerance && Math.Abs(dy)<=AlignmentTolerance) ||
        (Math.Abs(ray)==2 && dy*Math.Sign(ray)>StationTolerance && Math.Abs(dx)<=AlignmentTolerance);

    internal static int StandardSectionRay(double[]? parent,double[]? section,bool firstAngle) =>
        section is {Length:>=9} ? ProjectionRay(parent,section[2],section[5],section[8],firstAngle):0;

    internal static int SectionMotherPriority(double[]? front,double[]? candidate)
    {
        if(candidate is not {Length:>=9}) return 6;
        if(front==null || SameSectionDirection(front,candidate)) return -1;
        return DirectionPriority(front,new[]{candidate[2],candidate[5],candidate[8]});
    }

    internal static bool ProjectionMatches(double[]? parent,double[]? child,bool firstAngle)
    {
        if(parent==null || child==null || !ValidProjectionFrame(parent,true) ||
            !ValidProjectionFrame(child,true) || Math.Abs(parent[12]-child[12])>1e-8) return false;
        var ray=StandardSectionRay(parent,child,firstAngle);
        if(!OnProjectionRay(ray,child[9]-parent[9],child[10]-parent[10])) return false;
        var common=Math.Abs(ray)==1?1:0;
        for(var i=common;i<9;i+=3)
            if(!(Math.Abs(parent[i]-child[i])<=1e-7)) return false;
        return true;
    }

    // 同时需要反向投影时，在标注前给它留下整条投影带，不为补图降主比例。
    internal static double ReserveOpposite(double center,double low,double high,double body,double end,
        double gap,int sign)
    {
        if(!Positive(body) || !Positive(end) || !Positive(gap) || high-low<body+2*(end+gap)) return center;
        var margin=body/2+end+gap;
        return sign>0 ? Math.Min(center,high-margin) : Math.Max(center,low+margin);
    }

    // 反向预留只移动母图。已有投影尽量使用原定层距，避免把两侧标注挤到同一带。
    internal static double RetainProjectionGap(double center,double low,double high,double body,double end,
        double minimum,double preferred,int sign)
    {
        var free=(sign<0 ? center-low : high-center)-body/2-end;
        return Math.Max(minimum,Math.Min(preferred,free));
    }

    // 投影靠近标题栏时，先给同侧尺寸和孔说明留出外移空间。对侧已经预留的投影带不能挤占。
    internal static double? TitleSafeColumn(double leftLimit,double titleLeft,double endWidth,double margin)
    {
        var maximum=titleLeft-endWidth/2-margin;
        return maximum>=leftLimit ? Math.Max(leftLimit,maximum-MaxColumnShift) : (double?)null;
    }

    internal const string AlignmentFinding="F07/F08/F19 请按投影方向恢复母视图对齐，核对公共轴与位置。";
    internal const string IncompleteOpening="F06/F14 未找到同比例投影位置，请核对局部视图或过孔轴剖视。";
    internal const string SlopingViewFinding="F10 请核对斜视图的投射箭头、字母和方向关联。";
}
