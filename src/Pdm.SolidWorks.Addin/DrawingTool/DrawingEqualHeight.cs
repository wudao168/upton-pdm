using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Text.RegularExpressions;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using Rules=Upton.Pdm.SolidWorks.Drawing.DrawingAnnotationRules;

namespace Upton.Pdm.SolidWorks.Drawing;

internal sealed partial class DrawingGeometricControls
{
    // EH01 只在同配置、同参数、同实体和原生公差均已匹配的导入尺寸上承接原文。
    // 既不改公差对象，也不把引用、变量或混合工艺说明转换成固定文字。
    private static (int Part,string Raw)[] HeightTextParts(IDisplayDimension dimension) =>
        new[]{swDimensionTextParts_e.swDimensionTextPrefix,swDimensionTextParts_e.swDimensionTextSuffix,
            swDimensionTextParts_e.swDimensionTextCalloutAbove,swDimensionTextParts_e.swDimensionTextCalloutBelow}
        .Select(p=>(Part:(int)p,Raw:dimension.GetText((int)p)))
        .Where(p=>Rules.EqualHeightText(p.Raw)).ToArray();

    private const string HeightQuantity=@"(?<count>[零〇一二两三四五六七八九十百千几多\d]+)\s*(?<unit>件|处)";
    private static void CarryHeightText(DrawingInspection.Mark source,IDisplayDimension target,List<string> findings)
    {
        if(source.HeightParts.Length!=1 || Rules.EqualHeightText(DrawingInspection.DimensionText(target)) ||
            target.IsLinked || target.IsHoleCallout() || target.ShowParenthesis) return;
        var (part,raw)=source.HeightParts[0];
        if(!Regex.IsMatch(raw,@"^\s*[（(]?\s*(?:"+HeightQuantity+@"\s*)?等\s*高(?:\s*±\s*\d+(?:\.\d+)?)?\s*[）)]?\s*$")) return;
        var before=target.GetText(part)??"";
        if(!string.IsNullOrWhiteSpace(before)) return;
        var intact=false;
        try
        {
            target.SetText(part,raw);
            intact=target.GetText(part)==raw && target.ShowDimensionValue && !target.GetOverride() &&
                Rules.ProcessText(DrawingInspection.DimensionText(target))==source.Text;
        }
        finally
        {
            if(!intact)
            {
                findings.Add("EH01 "+source.Name+" 的等高说明未能原样承接，请核对模型原文。");
                target.SetText(part,before);
            }
        }
    }

    private static string HeightScope(string text)
    {
        var scope=Regex.Match(text,HeightQuantity+@"\s*等\s*高");
        if(!scope.Success) return "等高范围待核";
        var caption=scope.Groups["unit"].Value=="件"?"跨件组":"同件多处";
        var count=scope.Groups["count"].Value;
        return caption+(count.Contains("几") || count.Contains("多")?"，数量待核":"，"+count+scope.Groups["unit"].Value);
    }

    private static int HeightCount(string count)
    {
        if(int.TryParse(count,out var numeric)) return numeric;
        const string digits="零一二三四五六七八九";
        var parts=count.Replace('两','二').Split('十');
        int Digit(string value,int empty)=>value.Length==0?empty:value.Length==1?digits.IndexOf(value[0]):-1;
        if(parts.Length==1) return Digit(count.Replace('两','二'),-1);
        if(parts.Length!=2 || Digit(parts[0],1)<1 || Digit(parts[1],0)<0) return -1;
        return Digit(parts[0],1)*10+Digit(parts[1],0);
    }

    // EH03 只取一条打印原文直接指向的平面。先核实组员，再逐一查找量至同一基准平面的
    // 可见线性尺寸。没有明示关系时，即使多个面在同一高度也不建立分组。
    private static bool VerifyHeightGroup(string text,object[] refs,DrawingReadback page,IView[] views,CancellationToken stop)
    {
        var scopes=Regex.Matches(text,HeightQuantity+@"\s*等\s*高");
        if(scopes.Count!=1 || HeightCount(scopes[0].Groups["count"].Value)!=refs.Length ||
            refs.Distinct().Count()!=refs.Length) return false;
        var cross=scopes[0].Groups["unit"].Value=="件";
        var members=refs.OfType<IFace2>().ToArray();
        if(members.Length!=refs.Length || members.Any(f=>f.GetSurface() is not ISurface s || !s.IsPlane())) return false;
        var owners=members.Select(f=>cross?(f as IEntity)?.GetComponent():f.GetBody()).ToArray();
        if(owners.Any(o=>o==null) || owners.Distinct().Count()!=(cross?members.Length:1)) return false;
        if(members[0].Normal is not double[] {Length:3} normal) return false;
        bool Parallel(IFace2 face)=>face.Normal is double[] {Length:3} n &&
            Rules.TrueShape(normal.Zip(n,(a,b)=>a*b).Sum());
        if(!members.All(Parallel)) return false;
        var bases=new Dictionary<IFace2,HashSet<IFace2>>();
        foreach(var view in views.Where(page.ViewOnPaper))
        foreach(var dimension in page.Dimensions(view))
        {
            stop.ThrowIfCancellationRequested();
            if(page.Kind(dimension) is not (swDimensionType_e.swHorLinearDimension or
                swDimensionType_e.swVertLinearDimension or swDimensionType_e.swLinearDimension) ||
                page.Annotation(dimension) is not IAnnotation a || page.Dangling(a) || !page.OnPaper(a) ||
                a.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden || page.Overridden(dimension) ||
                !dimension.ShowDimensionValue || DrawingDimensioner.InspectionReference(dimension,page) ||
                page.Attached(a) is not {Length:2} pair || pair[0] is not IFace2 first || pair[1] is not IFace2 second)
                continue;
            if(!members.Contains(first)) (first,second)=(second,first);
            if(!members.Contains(first) || members.Contains(second) ||
                second.GetSurface() is not ISurface plane || !plane.IsPlane() || !Parallel(second) ||
                !(Math.Abs(page.Value(dimension))>Rules.StationTolerance)) continue;
            if(!bases.TryGetValue(second,out var list)) bases.Add(second,list=new HashSet<IFace2>());
            list.Add(first);
        }
        return bases.Count(b=>b.Value.Count==members.Length)==1;
    }

    // EH02 先独立核实每个参数的原生公差，再核对关系文字。绝不以同高读数、相等公差、
    // 注解条数或 BOM 用量代替组员。仅有一个尺寸的两条界线也不能证明两个受控位置。
    private void ReviewEqualHeights(DrawingInspection.Mark[] marks,List<(string Text,string Binding)> actual,
        HashSet<(string Text,string Binding)> heightGroups,Action<string,string,bool?> report)
    {
        foreach(var source in modelInspections.Where(m=>Rules.EqualHeightText(m.Text)))
        {
            var same=marks.Where(m=>source.Binding!=null && m.Binding==source.Binding &&
                source.ModelParameter!=null && m.ModelParameter==source.ModelParameter &&
                m.Printed && m.Valid && !m.Reference && DrawingInspection.SameValue(source.Value,m.Value)).ToArray();
            var title="EH01 "+source.Name+" · ";
            var controlled=same.Where(m=>source.Control!=null && m.Control==source.Control).ToArray();
            report(title+"单件尺寸与公差","请核实原生读数、关联面及单件公差。",controlled.Length>0?true:null);
            report(title+HeightScope(source.Text)+"「"+source.Text+"」",
                "未在同一受控尺寸核实完整的等高限定，请保留原文及高差要求。",
                controlled.Any(m=>CoversInspection(source,m))?true:null);
        }
        foreach(var mark in marks.Where(m=>Rules.EqualHeightText(m.Text)))
        {
            var title="EH02 "+mark.Label+" · "+HeightScope(mark.Text)+"「"+mark.Text+"」";
            if(!mark.Valid || !mark.Printed || mark.Binding==null || mark.Control==null || mark.Reference ||
                double.IsNaN(mark.Value))
                report(title,"请核对等高尺寸的有效实体、单件公差、参考属性及可打印状态。",null);
            else if(!modelInspections.Any(m=>m.ModelParameter!=null && m.ModelParameter==mark.ModelParameter &&
                m.Binding==mark.Binding && m.Text==mark.Text))
                report(title,"请核对图面等高文字与原设计的对应关系。",null);
        }
        foreach(var item in inspectionInstructions.Concat(actual)
            .Concat(marks.Select(m=>(m.Text,m.Binding))).Concat(modelInspections.Select(m=>(m.Text,m.Binding)))
            .Where(i=>Rules.EqualHeightText(i.Text)).Distinct())
        {
            var title="EH03 "+HeightScope(item.Text)+"「"+item.Text+"」";
            var sourceNote=inspectionInstructions.Contains(item);
            var matches=actual.Where(a=>a.Text==InspectionRequirementText(item.Text) && a.Binding==item.Binding).ToArray();
            if(sourceNote)
                report(title+" · 说明及关联","等高说明未在同一作用范围原样保留。",matches.Length!=0 && item.Binding!=null?true:null);
            report(title+" · 组员与基准",item.Binding==null?
                "未核实等高要求的适用实体，请核对成员、范围和共同基准。":
                "请按原设计核对组员、数量、作用面及共同基准。",
                heightGroups.Contains((InspectionRequirementText(item.Text),item.Binding))?true:null);
        }
    }
}
