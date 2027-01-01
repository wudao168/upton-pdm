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
    // IG02 按具体面取证。导入基体上后来创建的孔向导、螺纹和设计特征仍走其原生路径。
    private static bool HistoryFree(IFace2 face) =>
        face!=null && Rules.ImportedFaceSource((face.GetFeature() as IFeature)?.GetTypeName2());

    private static bool PlainBoreSource(IFace2 wall,IFeature source)
    {
        if(source!=null && !IsPlainHoleSource(source)) return false;
        if(source!=null && !Rules.ImportedFaceSource(source.GetTypeName2())) return true;
        // HoleSource 对无法回溯的阵列同样可能返回空，禁止把未知的原生特征降级为普通孔。
        if(wall==null || source==null && wall.GetFeature()!=null || !wall.FaceInSurfaceSense() ||
            wall.GetSurface() is not ISurface surface || !surface.IsCylinder()) return false;
        return SimpleImportedWall(wall);
    }

    // 只接受两条完整圆边，额外直边必须为同一圆柱面的参数接缝。相交孔另行核实。
    private static bool SimpleImportedWall(IFace2 wall)
    {
        if(wall.GetEdges() is not object[] edges || edges.Length>EntityLimit) return false;
        var count=0;
        foreach(var item in edges)
        {
            if(item is not IEdge edge || edge.GetCurve() is not ICurve curve) return false;
            if(curve.IsCircle())
            {
                if(edge.GetCurveParams3() is not ICurveParamData range ||
                    !(Math.Abs(Math.Abs(range.UMaxValue-range.UMinValue)-2*Math.PI)<1e-6) || ++count>2) return false;
                continue;
            }
            if(!curve.IsLine() || edge.GetTwoAdjacentFaces2() is not object[] pair ||
                pair.Length!=2 || !pair.All(f=>Equals(f,wall))) return false;
        }
        return count==2;
    }

    private readonly HashSet<IFace2> importedCorners=new();
    private readonly HashSet<object> importedBevelEdges=new();

    // IG10 只处理同一真形面环内两条正交直边之间的等边斜面。
    // 斜边中点、相邻边、实体引用和真实角度交给共用的原生倒角流程复验。
    private bool ImportedBevel(ViewGeometry g,IFace2 plane,ProjectedEdge line,ProjectedEdge[] boundary,
        List<string> findings)
    {
        if(!(g.Scale>0) || line.Entity is not IEdge edge ||
            !Rules.SameChamfer(line.Dx/g.Scale,line.Dy/g.Scale,(line.Start[2]-line.End[2])/g.Scale,line.Dx/g.Scale))
            return false;
        var wall=AdjacentFaces(edge).FirstOrDefault(f=>!Equals(f,plane));
        if(!HistoryFree(wall) || wall.GetSurface() is not ISurface surface || !surface.IsPlane() ||
            plane.Normal is not double[] n || wall.Normal is not double[] w || n.Length<3 || w.Length<3 ||
            Math.Abs(n[0]*w[0]+n[1]*w[1]+n[2]*w[2])>1e-8) return false;
        var tol=Rules.StationTolerance*g.Scale;
        var adjacent=boundary.Where(l=>l.Entity is IEdge && !Equals(l.Entity,edge) &&
            (l.Dx<=tol || l.Dy<=tol) && SharedChamferEnd(line,l,g.Scale)).ToArray();
        if(adjacent.Length!=2 || (adjacent[0].Dx<=tol)==(adjacent[1].Dx<=tol) ||
            adjacent.Any(l=>l.Length<=Math.Max(line.Dx,line.Dy)+tol)) return false;
        bool AtStart(ProjectedEdge l)=>new[]{l.Start,l.End}.Any(p=>Math.Abs(p[0]-line.Start[0])<=tol &&
            Math.Abs(p[1]-line.Start[1])<=tol && Math.Abs(p[2]-line.Start[2])<=tol);
        if(AtStart(adjacent[0])==AtStart(adjacent[1])) return false;
        // 每条相邻边须从交点向理论尖角的反方向延伸，排除错台之间的斜向连接。
        foreach(var leg in adjacent)
        {
            var first=AtStart(leg);
            var pivot=first?line.Start:line.End;
            var opposite=first?line.End:line.Start;
            int i=leg.Dx>leg.Dy?0:1;
            var away=Math.Abs(leg.Start[i]-pivot[i])<=tol?leg.End[i]:leg.Start[i];
            if((away-pivot[i])*(opposite[i]-pivot[i])>=0) return false;
        }
        var references=ChamferReferences(adjacent,line,g.Scale,g.Bounds.Inset(g.Border));
        if(references.Length==0) return false;
        importedBevelEdges.Add(edge);
        if(!importedCorners.Add(wall)) return true;
        var key=g.View.GetName2()+" · IG10 等边倒角 "+Millimetres(line.Dx/g.Scale)+
            "（"+Millimetres((line.Start[0]-g.Bounds.Left)/g.Scale)+"，"+Millimetres((line.Start[1]-g.Bounds.Bottom)/g.Scale)+"）";
        var found=false;
        var controlled=false;
        foreach(var d in audit?.Dimensions(g.View)??g.OriginalDimensions)
        {
            var a=audit?.Annotation(d)??d.GetAnnotation() as IAnnotation;
            if(a==null || a.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden) continue;
            var refs=audit?.Attached(a)??a.GetAttachedEntities3() as object[]??Array.Empty<object>();
            if(!refs.Contains(edge) && !refs.Contains(wall)) continue;
            controlled=true;
            if(!ReadChamfer(d,out var size,out var angle,audit) || !Is45Degrees(angle) ||
                Math.Abs(size-line.Dx/g.Scale)>Rules.StationTolerance || d.GetOverride() || !d.ShowDimensionValue ||
                (audit!=null?!Qualified(g.View,d):a.IsDangling())) continue;
            found=true;
            break;
        }
        if(audit==null && !found && !controlled)
            found=references.Any(reference=>MakeChamfer(g,line,reference,line.Dx/g.Scale));
        audit?.Coverage.Set(key,found?true:null);
        if(!found) findings.Add(key+" 请核对斜面属性、已有控制尺寸及原生倒角关联。");
        return true;
    }

    // IG11 同一面环上，圆弧两端必须分别与不同实边相切。半圆槽端另走 H80～H83。
    private void ImportedRounds(ViewGeometry g,ProjectedEdge[] edges,ProjectedArc[] arcs,List<string> findings)
    {
        var tolerance=Rules.StationTolerance*g.Scale;
        foreach(var arc in arcs)
        {
            if(!arc.TrueShape || !arc.FaceOn || arc.Radius<=Rules.StationTolerance) continue;
            var wall=AdjacentFaces(arc.Edge).FirstOrDefault(f=>f.GetSurface() is ISurface s && s.IsCylinder() &&
                s.CylinderParams is double[] axis && axis.Length>=7 && SameAxis(axis,arc.Rim.Axis) &&
                Math.Abs(axis[6]-arc.Radius)<=Rules.StationTolerance);
            if(!HistoryFree(wall) || importedCorners.Contains(wall)) continue;
            object Tangent(double[] point)
            {
                foreach(var line in edges)
                {
                    if(line.Length<=tolerance) continue;
                    bool Near(double[] p)=>Math.Abs(p[0]-point[0])<=tolerance && Math.Abs(p[1]-point[1])<=tolerance &&
                        Math.Abs(p[2]-point[2])<=tolerance;
                    if(!Near(line.Start) && !Near(line.End)) continue;
                    var dot=(line.End[0]-line.Start[0])*(point[0]-arc.Center[0])+
                        (line.End[1]-line.Start[1])*(point[1]-arc.Center[1]);
                    if(Math.Abs(dot)<=tolerance*line.Length) return line.Entity;
                }
                return null;
            }
            var start=Tangent(arc.Start);
            var end=Tangent(arc.End);
            if(start==null || end==null || Equals(start,end)) continue;
            importedCorners.Add(wall);
            CheckProfileRound(g,arc,"IG11 导入轮廓圆角",findings);
        }
    }

    // IG15 与 DC01 共用本阶段的面遍历。只在导入面上检查拓扑，接缝和闭合圆不按零长断边处理。
    private void InspectImportedFace(IFace2 face,ISurface surface,string name,HashSet<IEdge> seen,List<string> findings)
    {
        void Review(string item)
        {
            var key=name+"IG15 "+item;
            audit.Coverage.Set(key,null);
            findings.Add(key+"，请在源模型中核实。");
        }
        try
        {
            var area=face.GetArea();
            if(!(area>Rules.StationTolerance*Rules.StationTolerance)) Review("疑似微小碎面或面积无效");
            if(!surface.IsPlane() && !surface.IsCylinder() && !surface.IsCone() &&
                !surface.IsSphere() && !surface.IsTorus()) Review("曲面类型或加工轮廓无法自动确认");
            if(seen.Count>=EntityLimit) return;
            if(face.GetEdges() is not object[] edges) { Review("面边界读取不完整");return; }
            foreach(var e in edges.OfType<IEdge>())
            {
                if(!seen.Add(e)) continue;
                if(seen.Count>=EntityLimit) { Review("本实体边数达到检查上限，剩余边界待核实");break; }
                stop.ThrowIfCancellationRequested();
                if(e.GetCurve() is not ICurve curve) { Review("边曲线读取失败");continue; }
                if(e.GetTwoAdjacentFaces2() is not object[] adjacent || adjacent.OfType<IFace2>().Count()<2)
                    Review("边界邻接面不完整，可能存在断边");
                if(!curve.IsLine()) continue;
                if(e.GetStartVertex() is not IVertex a || e.GetEndVertex() is not IVertex b ||
                    a.GetPoint() is not double[] start || b.GetPoint() is not double[] end || start.Length<3 || end.Length<3)
                { Review("直边缺少端点");continue; }
                var length=0d;
                for(int i=0;i<3;i++) length+=(start[i]-end[i])*(start[i]-end[i]);
                if(!(length>Rules.StationTolerance*Rules.StationTolerance)) Review("疑似微小直边");
            }
        }
        catch(COMException ex) when(!Rules.IsDraftDisconnect(ex.ErrorCode))
        {
            PluginDiagnosticLog.Record("导入实体拓扑",ex.ToString());
            Review("局部几何无法读取");
        }
    }
}
