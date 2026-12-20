using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using Rules=Upton.Pdm.SolidWorks.Drawing.DrawingAnnotationRules;

namespace Upton.Pdm.SolidWorks.Drawing;

// TR01～28 只保存当前配置的值和属性名称。按语义取证，禁止将普通直径、孔阵列及齿距当作齿形参数。
internal sealed class DrawingTransmission : DrawingParameterPlan
{
    internal bool Wheel=>Kind!="齿条";
    internal readonly List<(string Id,string Group,string[] Keys,bool Dimension)> Needs=new();
    internal readonly HashSet<string> RepeatFeatures=new(StringComparer.Ordinal);
    internal int? Instances;
    internal bool Internal;
    private static readonly string[] Parameters=(
        "法向模数 端面模数 模数 齿数 法向压力角 端面压力角 压力角 螺旋角 旋向 变位系数 分度圆直径 齿顶圆直径 齿根圆直径 齿宽 精度等级 "+
        "公法线长度 跨齿数 跨棒距 量棒直径 总长 有效齿长 齿高 端部定位 链条规格 节距 排数 排距 整体宽度 齿形代号 有效带宽 "+
        "挡边外径 挡边厚度 挡边位置 挡边安装方式 槽型 槽数 槽距 基准直径 控制直径 轮槽定位 轮毂外径 轮毂长度 轮毂凸出量 "+
        "台阶 退刀槽 安装孔径 安装孔公差 安装孔位置 键槽宽 键槽深 键槽位置 检验要求 加工要求").Split(' ');
    private static readonly Dictionary<string,string> Aliases=new(StringComparer.OrdinalIgnoreCase)
    {
        ["轮齿数"]="齿数",["齿轮模数"]="模数",["螺旋方向"]="旋向",["螺旋线方向"]="旋向",
        ["分度圆"]="分度圆直径",["齿顶圆"]="齿顶圆直径",["齿根圆"]="齿根圆直径",["齿顶外径"]="齿顶圆直径",
        ["公法线"]="公法线长度",["跨棒尺寸"]="跨棒距",["齿轮精度"]="精度等级",["链节距"]="节距",
        ["链条节距"]="节距",["齿形型号"]="齿形代号",["排中心距"]="排距",["键槽宽度"]="键槽宽",["键槽深度"]="键槽深",
        ["轮毂直径"]="轮毂外径",["轮毂宽度"]="轮毂长度",["安装孔直径"]="安装孔径"
    };
    internal static string Field(string text)
    {
        var key=Regex.Replace(text??"",@"\s+","").TrimEnd(':','：');
        key=Regex.Replace(key,@"[(（](mm|毫米|°|度)[)）]$","",RegexOptions.IgnoreCase);
        if(Aliases.TryGetValue(key,out var name)) key=name;
        return Parameters.Contains(key)?key:null;
    }

    // 基于实体的同轴圆柱面确认轴向，保留 95% 面积范围和指定工作姿态。
    internal int Axis(IEnumerable<IFace2> faces,double[] low,double[] high,CancellationToken stop)
    {
        int axis=0;
        foreach(var face in faces)
        {
            stop.ThrowIfCancellationRequested();
            if(face.Normal is double[] n && n.Any(Rules.TrueShape)) continue;
            if(face.GetSurface() is not ISurface s || !s.IsCylinder() || s.CylinderParams is not double[] c || c.Length<7) continue;
            int i=Array.FindIndex(c,3,3,Rules.TrueShape)-3;
            if(i<0 || !Enumerable.Range(0,3).All(j=>j==i || Math.Abs(c[j]-(low[j]+high[j])/2)<=Rules.StationTolerance)) continue;
            if(axis!=0 && axis!=i+1) return 0;
            axis=i+1;
        }
        return axis;
    }

    private static string Classify(string text)
    {
        if(Regex.IsMatch(text,@"齿轮箱|齿轮泵|链轮罩|带轮罩|齿轮罩|齿轮座|齿轮架|齿条座|齿轮油|齿轮电机")) return null;
        foreach(var pair in new[]{("同步带轮",@"同步带轮|同步轮|时规带轮|timing pulley"),("V带轮",@"(?:[VＶ]|三角)带轮|三角皮带轮|V[- ]belt pulley"),
            ("链轮",@"链轮|sprocket"),("齿条",@"齿条|gear rack"),("齿轮",@"齿轮|齿圈|直齿圆柱|斜齿圆柱|锥齿|伞齿|\bgear\b|pinion")})
            if(Regex.IsMatch(text,pair.Item2,RegexOptions.IgnoreCase)) return pair.Item1;
        return null;
    }

    internal static DrawingTransmission Read(IModelDoc2 model,string cfg,CancellationToken stop,List<string> findings,DrawingParameterProperties properties)
    {
        if(model is not IPartDoc || string.IsNullOrEmpty(cfg) ||
           !string.Equals(model.ConfigurationManager.ActiveConfiguration?.Name,cfg,StringComparison.OrdinalIgnoreCase)) return null;
        try
        {
            var result=new DrawingTransmission {Config=cfg,Source=model.GetPathName()};
            var bag=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
            foreach(var scope in new[]{cfg,""})
            {
                var props=model.Extension.CustomPropertyManager[scope];
                foreach(var key in properties.Names(props,scope))
                {
                    var field=Field(key);
                    if(field==null && key is not ("传动件类型" or "零件名称" or "物料名称" or "名称" or "齿轮类型" or "齿形" or "挡边" or "轮毂" or "键槽")) continue;
                    var name=field??key;
                    if(bag.ContainsKey(name)) continue;
                    var value=properties.Value(props,scope,key);
                    bag[name]=value;
                    if(value.Length==0 || value.IndexOfAny(new[]{'@','$','"','='})>=0 || field==null) continue;
                    result.Data[field]=(key,value);
                }
            }
            string Get(string k)=>bag.TryGetValue(k,out var v)?v:"";
            var explicitType=Classify(Get("传动件类型"))??Classify(Get("齿轮类型"));
            var title=string.Join(" ",Get("物料名称"),Get("零件名称"),Get("名称"),Path.GetFileNameWithoutExtension(result.Source));
            var hinted=Classify(title);
            var d=result.Data;
            var inferred=d.ContainsKey("链条规格") && d.ContainsKey("齿数")?"链轮":
                d.ContainsKey("齿形代号") && d.ContainsKey("有效带宽")?"同步带轮":
                d.ContainsKey("槽型") && d.ContainsKey("槽数") && d.ContainsKey("基准直径")?"V带轮":
                d.Keys.Any(k=>k.EndsWith("模数",StringComparison.Ordinal)) ?
                d.ContainsKey("有效齿长")?"齿条":d.ContainsKey("齿数")?"齿轮":null:null;
            result.Kind=explicitType??hinted??inferred;
            if(result.Kind==null) return null;
            var description=title+" "+Get("齿轮类型")+" "+Get("传动件类型")+" "+Get("齿形");
            result.Internal=description.Contains("内齿");
            bool evidence=false,hub=false,flange=false,slot=false;
            var counts=new List<int>();
            foreach(var f in (model.FeatureManager.GetFeatures(true) as object[]??Array.Empty<object>()).OfType<IFeature>())
            {
                stop.ThrowIfCancellationRequested();
                var name=f.Name??"";
                if(!Regex.IsMatch(name,"齿|轮毂|挡边|键槽|轮槽|链轮|带轮|tooth|teeth|pulley|sprocket",RegexOptions.IgnoreCase) || f.IsSuppressed()) continue;
                if(f.GetFaces() is not object[] faces || faces.Length==0) continue;
                hub|=name.Contains("轮毂");flange|=name.Contains("挡边");slot|=name.Contains("键槽");
                bool tooth=Regex.IsMatch(name,"轮齿|齿形|单齿|齿槽|齿阵列|tooth|teeth",RegexOptions.IgnoreCase);
                evidence|=tooth || Classify(name)==result.Kind;
                if(!tooth && !name.Contains("轮槽")) continue;
                var type=f.GetTypeName2();
                if(type=="CirPattern" && f.GetDefinition() is ICircularPatternFeatureData c &&
                    !c.Direction2 && c.GetSkippedItemCount()==0 && c.TotalInstances>1 && c.EqualSpacing &&
                    Math.Abs(c.Spacing-2*Math.PI)<1e-6 && c.GetPatternFeatureCount()==1)
                {
                    result.RepeatFeatures.Add(name);
                    if(tooth && result.Wheel) counts.Add(c.TotalInstances);
                }
                if(type=="LPattern" && f.GetDefinition() is ILinearPatternFeatureData l &&
                    !l.IsDirection2Specified() && l.GetSkippedItemCount()==0 && l.D1TotalInstances>1 && l.GetPatternFeatureCount()==1)
                {
                    result.RepeatFeatures.Add(name);
                    if(tooth && !result.Wheel || !tooth && result.Kind=="V带轮") counts.Add(l.D1TotalInstances);
                }
            }
            if(counts.Count==1) result.Instances=counts[0];
            result.Certain=(explicitType!=null || inferred!=null || evidence ||
                d.Keys.Any(k=>k is "齿数" or "法向模数" or "端面模数" or "槽型" or "链条规格" or "齿形代号")) &&
                (inferred==null || result.Kind==inferred) && (hinted==null || result.Kind==hinted);
            if(!result.Certain) result.Reviews.Add("TR01 传动件类型证据不足或不一致，请核实，保留普通实体标注");
            else
            {
                bool Yes(string key)=>Get(key) is "有" or "是" or "1";
                result.Require(description,hub||Yes("轮毂"),flange||Yes("挡边"),slot||Yes("键槽"));
                if(!evidence && result.Kind!="V带轮") result.Reviews.Add("TR02 未取得明确齿形特征，请核对简化模型的设计参数");
            }
            return result;
        }
        catch(COMException ex) when(!Rules.IsDraftDisconnect(ex.ErrorCode))
        {
            PluginDiagnosticLog.Record("传动件参数",ex.ToString());
            findings.Add("TR01 传动特征或属性未完整读取，请核对当前配置。");
            return null;
        }
    }

    private void Require(string description,bool hub,bool flange,bool slot)
    {
        var seen=new HashSet<string>();
        void Need(string rule,string group,bool dimension,params string[] keys)
        {
            foreach(var key in keys)
            {
                var choices=key.Split('|');
                if(choices.Any(seen.Contains)) continue;
                Needs.Add((rule,group,choices,dimension));
                foreach(var choice in choices) seen.Add(choice);
            }
        }
        void Parameter(string rule,params string[] keys)=>Need(rule,"传动参数",false,keys);
        void Size(string rule,params string[] keys)=>Need(rule,"加工尺寸",true,keys);
        bool Any(params string[] keys)=>keys.Any(Data.ContainsKey);
        if(Kind is "齿轮" or "齿条")
        {
            Parameter("TR08","法向模数|端面模数|模数");
            Parameter("TR10","法向压力角|端面压力角|压力角");
            if(description.Contains("斜齿") || description.Contains("螺旋齿") ||
                Data.TryGetValue("螺旋角",out var helix) && Numeric(helix.Value)!=0)
                Parameter("TR11","螺旋角","旋向");
            if(Kind=="齿轮")
            {
                Parameter("TR09","齿数");
                Parameter("TR12","变位系数");
                Parameter("TR13","分度圆直径");
                Size("TR14","齿顶圆直径");
                if(Any("齿根圆直径")) Size("TR15","齿根圆直径");
                Size("TR16","齿宽");
            }
            else Size("TR18","总长","有效齿长","齿高","端部定位");
            if(Any("公法线长度","跨齿数")) Need("TR17","检验要求",false,"公法线长度","跨齿数");
            if(Any("跨棒距","量棒直径")) Need("TR17","检验要求",false,"跨棒距","量棒直径");
        }
        if(Kind=="链轮")
        {
            Parameter("TR19","链条规格","节距","齿数","排数");
            Size("TR19","齿宽");
            if(Data.TryGetValue("排数",out var rows) && Numeric(rows.Value)>1 || Any("排距")) Size("TR20","排距","整体宽度");
        }
        if(Kind=="同步带轮")
        {
            Parameter("TR21","齿形代号","节距","齿数");
            Size("TR21","有效带宽");
        }
        if(flange || Data.Keys.Any(k=>k.StartsWith("挡边",StringComparison.Ordinal)))
        {
            Size("TR22","挡边外径","挡边厚度","挡边位置");
            Need("TR22","安装定位",false,"挡边安装方式");
        }
        if(Kind=="V带轮")
        {
            Parameter("TR23","槽型","槽数");
            Size("TR23","控制直径|基准直径");
            if(!Data.TryGetValue("槽数",out var slots) || Numeric(slots.Value)!=1) Size("TR23","槽距");
            Size("TR24","轮槽定位");
        }
        if(hub || Any("轮毂外径","轮毂长度","轮毂凸出量")) Size("TR25","轮毂外径","轮毂长度");
        if(Any("安装孔径","安装孔公差","安装孔位置")) Need("TR26","安装定位",true,"安装孔径","安装孔位置");
        if(slot || Any("键槽宽","键槽深","键槽位置")) Need("TR26","安装定位",true,"键槽宽","键槽深","键槽位置");
        foreach(var key in Data.Keys)
        {
            if(seen.Contains(key)) continue;
            if(key is "精度等级" or "检验要求") Need("TR17","检验要求",false,key);
            else if(key is "轮毂凸出量" or "台阶" or "退刀槽") Size("TR25",key);
            else if(key=="安装孔公差") Need("TR26","安装定位",false,key);
            else if(key=="加工要求") Need("TR26","加工尺寸",false,key);
        }
        // 同时给出法向和端面数据时保留各自证据，不能只命中其中一个。
        foreach(var k in new[]{"法向模数","端面模数","模数","法向压力角","端面压力角","压力角","控制直径","基准直径"})
            if(Data.ContainsKey(k) && Needs.Any(n=>n.Keys.Contains(k) && n.Keys.Length>1))
            {
                int i=Needs.FindIndex(n=>n.Keys.Contains(k));
                var item=Needs[i];
                Needs.RemoveAt(i);
                foreach(var key in item.Keys.Where(Data.ContainsKey)) Needs.Add((item.Id,item.Group,new[]{key},item.Dimension));
            }
    }

    internal static double? Numeric(string s)
    {
        var match=Regex.Match(s??"", @"^\s*[Ø⌀Φφ]?\s*([+-]?(?:\d+(?:\.\d*)?|\.\d+))\s*(?:mm|毫米|°|度)?\s*$",RegexOptions.IgnoreCase);
        return match.Success && double.TryParse(match.Groups[1].Value,NumberStyles.Float,CultureInfo.InvariantCulture,out var n) &&
            !double.IsInfinity(n)?n:null;
    }
    internal static bool Count(string key)=>key is "排数" or "齿数" or "槽数" or "跨齿数";
    internal static bool Valid(string key,string text)
    {
        if(string.IsNullOrWhiteSpace(text) || text.IndexOfAny(new[]{'$','@','='})>=0 || text.Trim() is "-" or "未指定" or "待定") return false;
        if(!Count(key)) return true;
        return int.TryParse(text,out var n) && n>0;
    }
    internal static bool? Equal(string key,string left,string right)
    {
        if(left.Trim()==right.Trim()) return true;
        if(left.Contains("°")!=right.Contains("°") && (left.Contains("mm") || right.Contains("mm"))) return null;
        if(key is "链条规格" or "齿形代号" or "槽型" or "精度等级" or "检验要求" or "加工要求" or "安装孔公差" or "挡边安装方式") return null;
        if(key=="旋向" && (left is "左" or "左旋" or "右" or "右旋") && (right is "左" or "左旋" or "右" or "右旋"))
            return left[0]==right[0];
        if(Numeric(left) is not double a || Numeric(right) is not double b) return null;
        return Math.Abs(a-b)<=(Count(key)?0:Rules.StationTolerance*1000);
    }
    internal override string TableRule=>"TR07";
    internal override string Identify(string text)=>Field(text);
    internal override bool Accept(string name,string value)=>Valid(name,value);
    internal override bool Alike(string name,string left,string right)=>Equal(name,left,right)==true;
    internal override bool Matches(IEnumerable<string> columns)
    {
        var names=columns.ToHashSet();
        return names.Count>=2 && (Kind switch
        {
            "链轮"=>names.Contains("链条规格"),
            "同步带轮"=>names.Contains("齿形代号"),
            "V带轮"=>names.Contains("槽型"),
            "齿条"=>names.Contains("有效齿长") && names.Any(n=>n.EndsWith("模数",StringComparison.Ordinal)),
            _=>names.Contains("齿数") && names.Any(n=>n.EndsWith("模数",StringComparison.Ordinal))
        });
    }
}

internal sealed partial class DrawingDimensioner
{
    internal DrawingTransmission Transmission;
    private bool IsTransmissionRepeat(object edge) => Transmission?.Certain==true && Transmission.RepeatFeatures.Count>0 &&
        AdjacentFaces(edge).Any(f=>f.GetFeature() is IFeature owner && Transmission.RepeatFeatures.Contains(owner.Name));


    // 只有齿顶直径已给出，且端面上同轴、等弧长、整圈等分的真实圆弧能逐一对应时才按齿计数。
    // 无齿顶圆弧、遮挡、双层重叠、内齿或简化模型均不凭缺弧判错。
    private static (ViewGeometry End,ProjectedArc[] Teeth)? ToothTips(DrawingTransmission plan,
        IEnumerable<ViewGeometry> shapes)
    {
        if(plan?.Certain!=true || plan.Kind!="齿轮" || plan.Internal ||
            !plan.Data.TryGetValue("齿顶圆直径",out var da) || DrawingTransmission.Numeric(da.Value) is not double mm ||
            mm<=0 || !plan.Data.TryGetValue("齿数",out var z) || !int.TryParse(z.Value,out var expected) || expected<3) return null;
        var step=2*Math.PI/expected;
        foreach(var g in shapes)
        {
            if(!(g.Scale>0) || g.View.IsCropped() || g.View.IsBroken() || g.View.GetSection()!=null || g.View.GetDetail()!=null) continue;
            var arcs=g.Arcs.Where(a=>a.TrueShape && a.FaceOn && a.Edge!=null &&
                Math.Abs(2*a.Radius-mm/1000)<=Rules.StationTolerance && a.Midpoint is {Length:>=2} &&
                Math.Abs(a.Sweep)>1e-6 && Math.Abs(a.Sweep)<step).ToArray();
            if(arcs.Length!=expected) continue;
            var first=arcs[0];
            if(!g.Circles.Any(c=>SameAxis(c.Axis,first.Rim.Axis)) ||
                !arcs.All(a=>SameAxis(first.Rim.Axis,a.Rim.Axis) && Math.Abs(Math.Abs(a.Sweep)-Math.Abs(first.Sweep))<1e-6)) continue;
            double Phase(ProjectedArc a)=>Math.Atan2(a.Midpoint[1]-a.Center[1],a.Midpoint[0]-a.Center[0]);
            var sorted=arcs.OrderBy(Phase).ToArray();
            if(sorted.Select((a,i)=>Math.Abs(Phase(a)-Phase(sorted[0])-i*step)).All(delta=>delta<1e-6))
                return (g,sorted);
        }
        return null;
    }

    private void AddToothDiameter(ViewGeometry[] shapes,List<string> findings)
    {
        if(ToothTips(Transmission,shapes) is not { } group) return;
        var g=group.End;
        var size=group.Teeth[0].Rim.Diameter;
        if(shapes.Any(v=>v.HasDimension(size,swDimensionType_e.swDiameterDimension) ||
            v.OriginalDimensions.Any(d=>Rules.DiameterPrefix(d.GetText((int)swDimensionTextParts_e.swDimensionTextPrefix)) &&
                EquivalentValue(ReadValue(d),size)))) return;
        // 主视有可信圆柱母线时已有通用外径补标。断续齿顶只能用真实圆弧，不可用对边直线拼接直径。
        foreach(var tip in group.Teeth.OrderByDescending(a=>a.Midpoint[0]+a.Midpoint[1]))
        {
            if(!ExteriorCylinderRim(tip.Rim)) continue;
            var x=tip.Midpoint[0]>=tip.Center[0]?g.Bounds.Right+Offset:g.Bounds.Left-Offset;
            var y=tip.Midpoint[1]>=tip.Center[1]?g.Bounds.Top+Offset:g.Bounds.Bottom-Offset;
            if(!CanPlace(x,y)) continue;
            if(TryCreate(g,tip.Edge,null,size,swDimensionType_e.swDiameterDimension,
                ()=>document.AddDiameterDimension2(x,y,0) as IDisplayDimension)) return;
            break;
        }
        findings.Add("TR14 齿顶圆未能建立可核实的原生直径，请核对齿形端视图。");
    }

    private void ReviewTransmission(DrawingTransmission plan,string label,IView[] views,List<ViewGeometry> shapes,
        List<IDisplayDimension> valid,List<string> findings)
    {
        if(plan==null) return;
        var report=audit.Coverage;
        label+=plan.Kind+" · ";
        foreach(var review in plan.Reviews) report.Set(label+review,null);
        if(!plan.Certain) return;
        var tips=ToothTips(plan,shapes);
        var numbers=new Dictionary<string,List<double>>();
        var dimensions=new HashSet<string>();
        foreach(var d in valid)
        {
            stop.ThrowIfCancellationRequested();
            if(DrawingTransmission.Field(audit.ModelParameterName(d)?.Split('@')[0]) is not string key) continue;
            if(DrawingTransmission.Count(key)) continue;
            var kind=audit.Kind(d);
            if(kind is not (swDimensionType_e.swDiameterDimension or swDimensionType_e.swLinearDimension or
                swDimensionType_e.swHorLinearDimension or swDimensionType_e.swVertLinearDimension or swDimensionType_e.swAngularDimension)) continue;
            var n=audit.Value(d);
            if(double.IsNaN(n) || double.IsInfinity(n)) continue;
            var attached=audit.Attached(audit.Annotation(d));
            var diameter=kind==swDimensionType_e.swDiameterDimension;
            var needsDiameter=key.EndsWith("外径",StringComparison.Ordinal) || key.EndsWith("内径",StringComparison.Ordinal) ||
                key.EndsWith("圆直径",StringComparison.Ordinal);
            var validRole=needsDiameter?diameter:!diameter && (!key.Contains("角") || kind==swDimensionType_e.swAngularDimension);
            if(validRole && (diameter?attached.Any(e=>e is IEdge or IFace2):attached.Distinct().Count()>=2))
                dimensions.Add(key);
            else report.Set(label+"TR28 "+key+" 尺寸种类、方向及实际测量对象",null);
            if(!numbers.TryGetValue(key,out var values)) numbers.Add(key,values=new());
            values.Add(n*(kind==swDimensionType_e.swAngularDimension?180/Math.PI:1000));
        }
        if(tips.HasValue)
        {
            var tipEdges=new HashSet<object>(tips.Value.Teeth.Select(a=>(object)a.Edge));
            if(valid.Any(d=>audit.Kind(d)==swDimensionType_e.swDiameterDimension &&
                audit.Attached(audit.Annotation(d)).Any(tipEdges.Contains) &&
                EquivalentValue(audit.Value(d),tips.Value.Teeth[0].Rim.Diameter))) dimensions.Add("齿顶圆直径");
        }
        var page=audit.Pages.FirstOrDefault(p=>p.OfType<IView>().Any(v=>views.Contains(v)))?.OfType<IView>().ToArray()??views;
        var multiple=page.Any(v=>v.ReferencedDocument is IModelDoc2 model &&
            (!DrawingEngine.SamePath(model.GetPathName(),plan.Source) || v.ReferencedConfiguration!=plan.Config));
        var tables=page.SelectMany(v=>(v.GetTableAnnotations() as object[]??Array.Empty<object>()).OfType<ITableAnnotation>())
            .Distinct().Select(t=>plan.Cells(t).ToArray()).Where(c=>plan.Matches(c.Select(x=>x.Key))).ToArray();
        bool unique=!multiple && tables.Length==1;
        var cells=new Dictionary<string,string>();
        if(unique)
            foreach(var cell in tables[0].GroupBy(c=>c.Key))
            {
                if(cell.Count()==1) cells[cell.Key]=cell.First().Display;
                else report.Set(label+"TR27 "+cell.Key+"存在多个表格字段，请核对定义",null);
            }
        report.Set(label+"TR07 参数表字段与当前配置",unique && cells.Any(pair=>
            plan.Data.TryGetValue(pair.Key,out var property) && DrawingTransmission.Equal(pair.Key,pair.Value,property.Value)==true) &&
            cells.Where(pair=>plan.Data.ContainsKey(pair.Key)).All(pair=>
                DrawingTransmission.Equal(pair.Key,pair.Value,plan.Data[pair.Key].Value)==true)?true:null);
        void Conflict(string message)
        {
            var text=label+"TR27 "+message;
            audit.ParameterConflicts.Add(text);
            report.Set(text,false);
            findings.Add(text);
        }
        foreach(var item in plan.Data)
        {
            var key=item.Key;
            var value=item.Value.Value;
            if(!DrawingTransmission.Valid(key,value) || !plan.Needs.Any(n=>n.Keys.Contains(key))) continue;
            if(cells.TryGetValue(key,out var shown) && DrawingTransmission.Valid(key,shown) &&
                DrawingTransmission.Equal(key,value,shown)==false)
                Conflict(key+"与模型不一致，模型为 "+value+"，表中为 "+shown);
            if(plan.Needs.Any(n=>n.Dimension && n.Keys.Contains(key)) && numbers.TryGetValue(key,out var readings) && readings.Count==1 && !DrawingTransmission.Count(key) &&
                DrawingTransmission.Numeric(value) is double expected && Math.Abs(expected-readings[0])>Rules.StationTolerance*1000)
                Conflict(key+"与关联尺寸不一致，模型属性为 "+value+"，原生读数为 "+readings[0].ToString("0.######",CultureInfo.InvariantCulture));
        }
        foreach(var item in plan.Needs)
        {
            var key=label+item.Id+" "+item.Group+" · "+string.Join("或",item.Keys);
            bool native=item.Keys.Any(dimensions.Contains);
            bool defined=item.Keys.Any(k=>plan.Data.TryGetValue(k,out var field) && DrawingTransmission.Valid(k,field.Value));
            bool matched=item.Keys.Any(k=>plan.Data.TryGetValue(k,out var field) &&
                cells.TryGetValue(k,out var v) && DrawingTransmission.Valid(k,v) &&
                DrawingTransmission.Equal(k,field.Value,v)==true);
            if(native || matched && !item.Dimension) report.Set(key,true);
            else if(item.Dimension && defined && valid.Count==0 && views.Any(v=>audit.ViewOnPaper(v) &&
                !v.IsBroken() && !v.IsCropped()) && views.All(v=>audit.Dimensions(v).Length==0))
                report.Set(key,false);
            else if(!defined) report.Set(key+"，设计依据待核实",null);
            else if(!item.Dimension && unique && item.Keys.Any(k=>cells.TryGetValue(k,out var v) && string.IsNullOrWhiteSpace(v)))
                report.Set(key+"，参数表空值",false);
            else report.Set(key+(item.Dimension?"，请核实实体尺寸及定位":"，请核实参数表达"),null);
        }
        if(plan.Kind!="齿条")
        {
            var count=plan.Kind=="V带轮"?"槽数":"齿数";
            var rule=plan.Kind=="V带轮"?"TR24":"TR09";
            if(tips.HasValue) report.Set(label+"TR09 实际齿顶等分及设计齿数 "+tips.Value.Teeth.Length,true);
            else if(plan.Instances is int qty && plan.Data.TryGetValue(count,out var field) && int.TryParse(field.Value,out var expected))
                report.Set(label+rule+" "+count+" "+expected+"，单种子阵列实例 "+qty+"，请核对实际齿槽",null);
            else report.Set(label+rule+" 实际"+count+"及齿槽完整性",null);
        }
        if(plan.Wheel)
        {
            var axis=PinPlan!=null && PinPlan.SourcePath==plan.Source && PinPlan.Configuration==plan.Config?PinPlan.TransmissionAxis:0;
            var ends=shapes.Where(g=>axis!=0 && Math.Abs(Rules.ViewAxis(
                g.View.ModelToViewTransform?.ArrayData as double[],2))==axis).ToArray();
            var end=tips.HasValue || ends.Any(g=>g.Circles.Count+g.Arcs.Count>0 && !g.HasUnverifiedCurves);
            report.Set(label+"TR04 齿形、键槽及孔位端视图",end?true:null);
            if(plan.Data.ContainsKey("台阶") || plan.Data.ContainsKey("退刀槽") || plan.Data.ContainsKey("轮毂长度"))
            {
                var center=ends.SelectMany(g=>g.Circles.Where(g.InternalCircle).Where(r=>g.Circles.Any(c=>
                    c.Diameter>r.Diameter && SameAxis(r.Axis,c.Axis))).Select(r=>(g.View,r.Axis))).ToArray();
                var through=views.Any(v=>v.GetSection() is IDrSection cut && v.GetBaseView() is IView parent &&
                    DrawingDerivedViews.SameSource(v,parent) && center.Any(c=>c.View==parent && CutPasses(parent,cut,c.Axis)) &&
                    audit.Dimensions(v).Any(d=>valid.Contains(d) && (LinearOrOrdinate(d) || audit.Kind(d)==swDimensionType_e.swDiameterDimension)));
                report.Set(label+"TR05 轮毂内部结构及过轴剖视",through?true:null);
            }
            if(tips.HasValue)
            {
                var teeth=new HashSet<object>(tips.Value.Teeth.Select(t=>(object)t.Edge));
                var repeated=valid.Where(d=>audit.Kind(d)==swDimensionType_e.swRadialDimension &&
                    audit.Attached(audit.Annotation(d)).Any(teeth.Contains)).GroupBy(d=>Math.Round(audit.Value(d)/Rules.StationTolerance));
                if(repeated.Any(r=>r.Skip(1).Any())) findings.Add(label+"TR06 同齿形有多处半径，请核对齿形差异及独立公差后合注。");
            }
        }
        if(!plan.Needs.Any(n=>n.Group=="检验要求")) report.Set(label+"TR28 设计检验要求及测量条件是否适用",null);
        if(!plan.Needs.Any(n=>n.Group=="安装定位")) report.Set(label+"TR28 安装孔、键槽及独立配合要求是否适用",null);
    }
}
