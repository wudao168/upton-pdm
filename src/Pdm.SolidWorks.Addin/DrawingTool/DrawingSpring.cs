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

// SP01～24 自由状态、当前配置和工作工况分别取证，不能由圈形推定性能或旋向。
internal sealed class DrawingSpring : DrawingParameterPlan
{
    internal bool Free,Loaded,Variable,HasHelix,Uniform,StateConflict;
    internal int Axis;
    internal double Pitch;
    internal bool Coil=>Kind is "压簧" or "拉簧" or "扭簧";
    internal bool NeedsEnd=>Kind is "拉簧" or "扭簧" || Data.ContainsKey("安装方向") || Data.ContainsKey("端部方向");
    internal readonly List<(string Rule,string Group,string[] Keys)> Checks=new();
    internal override string TableRule=>"SP23";
    private const string Geometry="几何",Ends="端部结构",Install="安装要求",Working="工作状态",Force="性能参数";
    private static readonly HashSet<string> FieldsByName=new((
        "线径 线材截面 截面宽度 截面厚度 外径 内径 中径 控制直径 自由长度 自由长度公差 自由高度 总圈数 有效圈数 节距 变节距 旋向 "+
        "端圈 并紧 磨平 端部方向 挂钩形状 挂钩开口 挂钩半径 挂钩相对方向 簧体长度 挂钩尺寸 长度基准 支脚长度 弯折位置 弯折半径 支脚方向 自由角度 "+
        "受力方向 工作角度 安装方向 厚度 宽度 长度 弧形 安装孔 自由轮廓 工作长度 刚度 载荷 变形量 工作高度 初拉力 扭矩 "+
        "弹簧类型 弹簧状态 自由状态配置 弹簧轴向 安装要求 检验要求").Split(' '));
    private static readonly Dictionary<string,string> Alias=new()
    {
        ["钢丝直径"]="线径",["簧丝直径"]="线径",["弹簧线径"]="线径",["弹簧中径"]="中径",["弹簧内径"]="内径",["弹簧外径"]="外径",
        ["弹簧自由长度"]="自由长度",["自由总长"]="自由长度",["自由长"]="自由长度",["总圈"]="总圈数",["工作圈数"]="有效圈数",
        ["有效圈"]="有效圈数",["螺距"]="节距",["弹簧旋向"]="旋向",["自由夹角"]="自由角度",["工作载荷"]="载荷",
        ["弹簧刚度"]="刚度",["弹簧扭矩"]="扭矩",["挂钩方向"]="挂钩相对方向",["支脚半径"]="弯折半径",
        ["端圈并紧"]="并紧",["端面磨平"]="磨平",["端部磨平"]="磨平",["弹簧种类"]="弹簧类型",["材料截面"]="线材截面"
    };
    private static string Family(string text)
    {
        if(string.IsNullOrWhiteSpace(text) || Regex.IsMatch(text,"弹簧(座|垫|销|柱塞|套|盖|架|夹|支架|挡|压板)|气弹簧|弹簧钢板")) return null;
        if(Regex.IsMatch(text,"扭簧|扭[转力]弹簧|torsion spring",RegexOptions.IgnoreCase)) return "扭簧";
        if(Regex.IsMatch(text,"拉簧|拉[伸力]弹簧|extension spring|tension spring",RegexOptions.IgnoreCase)) return "拉簧";
        if(Regex.IsMatch(text,"压簧|压[缩力]弹簧|compression spring",RegexOptions.IgnoreCase)) return "压簧";
        if(Regex.IsMatch(text,"碟簧|碟形弹簧|碟型弹簧|disc spring|belleville",RegexOptions.IgnoreCase)) return "碟簧";
        if(Regex.IsMatch(text,"片簧|板簧|弹簧片|片式弹簧|leaf spring",RegexOptions.IgnoreCase)) return "片簧";
        return Regex.IsMatch(text,@"弹簧|\bspring\b",RegexOptions.IgnoreCase)?"弹簧":null;
    }
    // 通用名称只用于继续核对模型，不据此推荐自由配置或发出弹簧专用提示。
    private static bool ElasticHint(string text)=>text?.Contains("弹性件")==true;
    private static string DeclaredFamily(string text)=>Family(text)??(ElasticHint(text)?"弹簧":null);
    private static bool FreeName(string name)=>Regex.IsMatch(name??"", @"^(自由状态|自由态|自由|无载状态|未加载|free(?: state)?|unloaded)$",RegexOptions.IgnoreCase);
    private static bool LoadedName(string name)=>Regex.IsMatch(name??"", @"^(工作|安装|受力|压缩|拉伸|负载|预压|预紧|装配|加载)(态|状态)?$|^(installed|working|loaded|compressed)$",RegexOptions.IgnoreCase);
    private static string ReadValue(ICustomPropertyManager props,string key)
    {
        if(props==null) return "";
        props.Get4(key,true,out var raw,out var value);
        var text=(string.IsNullOrWhiteSpace(value)?raw:value)?.Trim()??"";
        return text.IndexOfAny(new[]{'$','@','"','='})>=0?"":text;
    }

    // 在选择树上展示建议配置。只读名称和属性，不切换模型，也不覆盖用户已明确指定的出图输入。
    internal static string Preferred(IModelDoc2 doc,string cfg)
    {
        if(doc is not IPartDoc || string.IsNullOrWhiteSpace(cfg) || FreeName(cfg)) return cfg;
        try
        {
            if(doc.GetConfigurationNames() is not string[] names || names.Length<2) return cfg;
            var candidates=names.Where(FreeName).ToArray();
            var local=doc.Extension.CustomPropertyManager[cfg??""];
            var common=doc.Extension.CustomPropertyManager[""];
            string Value(string key)
            {
                var value=local==null?"":ReadValue(local,key);
                return value.Length>0 || common==null?value:ReadValue(common,key);
            }
            var selected=Value("自由状态配置");
            if(selected.Length==0 && candidates.Length!=1) return cfg;
            var target=names.FirstOrDefault(n=>string.Equals(n,selected,StringComparison.OrdinalIgnoreCase));
            if(selected.Length>0 && target==null) return cfg;
            if(DeclaredFamily(Value("弹簧类型"))==null && Family(Value("物料名称"))==null && Family(Value("零件名称"))==null &&
                Family(Path.GetFileNameWithoutExtension(doc.GetPathName()))==null) return cfg;
            if(FreeName(Value("弹簧状态"))) return cfg;
            var choice=target??candidates[0];
            if(LoadedName(choice) || LoadedName(ReadValue(doc.Extension.CustomPropertyManager[choice],"弹簧状态"))) return cfg;
            return choice;
        }
        catch(COMException ex) when(!Rules.IsDraftDisconnect(ex.ErrorCode))
        {
            PluginDiagnosticLog.Record("弹簧候选配置",ex.ToString());
            return cfg;
        }
    }
    internal override string Identify(string text)
    {
        var name=Regex.Replace(text??"",@"\s+","").TrimEnd(':','：');
        name=Regex.Replace(name,@"[(（](mm|毫米|°|度|圈)[)）]$","",RegexOptions.IgnoreCase);
        if(Alias.TryGetValue(name,out var field)) return field;
        if(FieldsByName.Contains(name)) return name;
        name=Regex.Replace(name,@"^(第?一端|左端|端部1|A端)","1端");
        name=Regex.Replace(name,@"^(第?二端|右端|端部2|B端)","2端");
        if(Regex.IsMatch(name,@"^[12]端(挂钩形状|挂钩开口|挂钩半径|挂钩尺寸|支脚长度|弯折位置|弯折半径|支脚方向|端圈|并紧|磨平)$")) return name;
        var segment=Regex.Match(name,@"^(?:第)?(\d+)段节距$");
        if(segment.Success) return "节距"+segment.Groups[1].Value;
        if(Regex.IsMatch(name,@"^(?:载荷|工作角度|变形量|工作高度|扭矩|刚度|工作长度|节距|初拉力)\d+(?:公差)?$")) return name;
        if(name.EndsWith("公差",StringComparison.Ordinal) && FieldsByName.Contains(name.Substring(0,name.Length-2))) return name;
        return null;
    }
    internal override bool Accept(string key,string value)=>!string.IsNullOrWhiteSpace(value) &&
        value is not ("未指定" or "待定" or "-" or "未知") && value.IndexOfAny(new[]{'$','@','='})<0;
    internal override bool Matches(IEnumerable<string> names)
    {
        var keys=names.ToHashSet();
        return keys.Count>=2 && keys.Any(n=>n is "自由长度" or "自由高度" or "线径" or "有效圈数" or "总圈数" or "弹簧类型" or "自由角度" or "自由轮廓");
    }
    internal static (double Value,string Unit)? Scalar(string value)
    {
        var m=Regex.Match(value??"", @"^\s*[Ø⌀Φφ]?\s*([+-]?(?:\d+(?:\.\d*)?|\.\d+))\s*(mm|毫米|°|度|圈|N|kN|N/mm|N·mm|N·m|N·mm/°|N·m/°)?\s*$");
        if(!m.Success || !double.TryParse(m.Groups[1].Value,NumberStyles.Float,CultureInfo.InvariantCulture,out var n) ||
            double.IsInfinity(n)) return null;
        return (n,m.Groups[2].Value switch{"毫米"=>"mm","度"=>"°",var unit=>unit});
    }
    internal static bool? Compare(string key,string a,string b)
    {
        if(a.Trim()==b.Trim()) return true;
        if(key=="旋向" && (a is "左旋" or "左" or "右旋" or "右") && (b is "左旋" or "左" or "右旋" or "右")) return a[0]==b[0];
        if(Scalar(a) is not { } x || Scalar(b) is not { } y || x.Unit!=y.Unit) return null;
        return Math.Abs(x.Value-y.Value)<1e-8;
    }
    internal override bool Alike(string name,string left,string right)=>Compare(name,left,right)==true;
    internal string Value(string key)=>Data.TryGetValue(key,out var d)?d.Value:"";
    internal double Millimetres(string key)=>Scalar(Value(key)) is { } n && n.Unit is "" or "mm"?n.Value:double.NaN;

    internal static DrawingSpring Read(IModelDoc2 model,string cfg,CancellationToken stop,List<string> findings,DrawingParameterProperties properties)
    {
        if(model is not IPartDoc || string.IsNullOrEmpty(cfg)) return null;
        try
        {
            var p=new DrawingSpring {Source=model.GetPathName(),Config=cfg};
            var names=new List<string>();
            var seen=new HashSet<string>();
            foreach(var scope in new[]{cfg,""})
            {
                var props=model.Extension.CustomPropertyManager[scope];
                foreach(var key in properties.Names(props,scope))
                {
                    if(key is "物料名称" or "零件名称" or "名称")
                    {
                        if(seen.Add(key)) names.Add(properties.Value(props,scope,key));
                        continue;
                    }
                    var field=p.Identify(key);
                    if(field==null || !seen.Add(field)) continue;
                    var value=properties.Value(props,scope,key);
                    if(p.Accept(field,value) && key.IndexOf('"')<0) p.Data.Add(field,(key,value));
                }
            }
            var specified=DeclaredFamily(p.Value("弹簧类型"));
            names.Add(Path.GetFileNameWithoutExtension(p.Source));
            var hint=names.Select(Family).FirstOrDefault(v=>v!=null);
            bool signature=p.Data.ContainsKey("有效圈数") && (p.Data.ContainsKey("总圈数") || p.Data.ContainsKey("线径"));
            var needsEvidence=specified==null && hint==null && !signature;
            if(needsEvidence && !names.Any(ElasticHint)) return null;
            p.Kind=specified??hint??"弹簧";
            var current=string.Equals(model.ConfigurationManager.ActiveConfiguration?.Name,cfg,StringComparison.OrdinalIgnoreCase);
            if(current && p.Kind is not ("片簧" or "碟簧"))
            {
                int helices=0;
                foreach(var feature in (model.FeatureManager.GetFeatures(true) as object[]??Array.Empty<object>()).OfType<IFeature>())
                {
                    stop.ThrowIfCancellationRequested();
                    if(feature.GetTypeName2()!="Helix" || feature.IsSuppressed() || feature.GetDefinition() is not IHelixFeatureData h) continue;
                    ++helices;
                    p.HasHelix=true;
                    p.Variable|=h.VariablePitch;
                    if(!h.VariablePitch && !h.Taper) p.Pitch=h.Pitch;
                }
                p.Uniform=helices==1 && !p.Variable && p.Pitch>0;
            }
            p.Certain=(specified!=null || p.HasHelix || signature || p.Kind=="碟簧" && p.Data.ContainsKey("自由高度") ||
                p.Kind=="片簧" && p.Data.ContainsKey("自由轮廓") || p.Data.ContainsKey("线径") && p.Data.ContainsKey("自由长度")) &&
                !(specified!=null && hint!=null && specified!="弹簧" && hint!="弹簧" && specified!=hint);
            if(needsEvidence && !p.Certain) return null;
            p.Loaded=LoadedName(cfg) || LoadedName(p.Value("弹簧状态"));
            bool free=FreeName(cfg) || FreeName(p.Value("弹簧状态")) ||
                string.Equals(p.Value("自由状态配置"),cfg,StringComparison.OrdinalIgnoreCase);
            p.StateConflict=free && p.Loaded;
            p.Free=free && !p.Loaded;
            p.Axis=Math.Abs(Rules.DirectedAxis(p.Value("弹簧轴向")));
            if(p.Kind=="弹簧" && p.Certain) p.Reviews.Add("SP01 弹性件尚未明确细分类型，请核对端部和安装要求");
            if(!p.Certain) p.Reviews.Add("SP01 弹簧类型或实体依据不足，保留普通标注并核对零件类型");
            if(!p.Free) p.Reviews.Add("SP02 未确认自由状态，不能用当前外形代替自由尺寸");
            if(!current) p.Reviews.Add("SP02 当前源模型与图纸引用配置不同，保留原配置，请核实自由状态实体");
            if(p.Certain) p.BuildChecks();
            return p;
        }
        catch(COMException ex) when(!Rules.IsDraftDisconnect(ex.ErrorCode))
        {
            PluginDiagnosticLog.Record("弹簧参数",ex.ToString());
            findings.Add("SP01 弹簧属性或特征读取不完整，请核对配置。");
            return null;
        }
    }

    private void BuildChecks()
    {
        void Need(string code,string group,params string[] list)
        {
            foreach(var item in list) Checks.Add((code,group,item.Split('|')));
        }
        void Both(string code,params string[] keys)
        {
            foreach(var key in keys)
            {
                if(Data.ContainsKey("1端"+key) || Data.ContainsKey("2端"+key)) Need(code,Ends,"1端"+key,"2端"+key);
                else Need(code,Ends,key);
            }
        }
        if(Coil || HasHelix || Data.ContainsKey("有效圈数"))
        {
            if(Data.ContainsKey("截面宽度") || Data.ContainsKey("截面厚度")) Need("SP08",Geometry,"截面宽度","截面厚度");
            else Need("SP08",Geometry,"线径|线材截面");
            string control=Value("控制直径");
            Need("SP09",Geometry,control is "外径" or "内径" or "中径"?control:"外径|内径|中径");
            if(Kind!="扭簧" || Data.ContainsKey("自由长度")) Need("SP10",Geometry,"自由长度");
            Need("SP11",Geometry,"有效圈数","总圈数");
            var segments=Data.Keys.Where(k=>Regex.IsMatch(k,@"^节距\d+$")).OrderBy(k=>k).ToArray();
            Variable|=segments.Length>0 || Value("变节距") is "有" or "是" or "1";
            if(Variable)
            {
                if(segments.Length<2) Reviews.Add("SP12 变节距缺少分段参数，请核实各段位置和节距");
                Need("SP12",Geometry,segments);
            }
            else Need("SP12",Geometry,"节距");
            Need("SP13",Geometry,"旋向");
        }
        switch(Kind)
        {
            case "压簧": Both("SP14","端圈","并紧","磨平"); break;
            case "拉簧":
                Both("SP15","挂钩形状","挂钩开口","挂钩半径");
                Need("SP15",Ends,"挂钩相对方向");
                Need("SP16",Geometry,"簧体长度","长度基准");
                Both("SP16","挂钩尺寸"); break;
            case "扭簧":
                foreach(var side in new[]{"1端","2端"})
                    Need("SP17",Ends,side+"支脚长度",side+"弯折位置",side+"弯折半径",side+"支脚方向");
                Need("SP18",Geometry,"自由角度");
                Need("SP19",Working,"受力方向");
                if(!Data.Keys.Any(k=>Regex.IsMatch(k,@"^工作角度\d+$"))) Need("SP19",Working,"工作角度");
                break;
            case "碟簧":
                Need("SP20",Geometry,"外径","内径","厚度","自由高度");
                Need("SP20",Install,"安装方向"); break;
            case "片簧":
                Need("SP21",Geometry,"厚度","宽度","长度","弧形","自由轮廓");
                Need("SP21",Install,"安装孔"); break;
        }
        foreach(var key in Data.Keys)
        {
            if(Checks.Any(n=>n.Keys.Contains(key))) continue;
            if(Regex.IsMatch(key,@"^(刚度|载荷|扭矩|初拉力)\d*(公差)?$")) Need("SP22",Force,key);
            else if(Regex.IsMatch(key,@"^(工作角度|变形量|工作高度|工作长度)\d*(公差)?$")) Need("SP22",Working,key);
            else if(key is "端部方向" or "安装要求" or "安装方向") Need("SP24",Install,key);
            else if(key=="检验要求") Need("SP24",Force,key);
            else if(key.EndsWith("公差",StringComparison.Ordinal)) Need("SP24",Geometry,key);
        }
        if(Checks.Any(c=>c.Keys.Contains("自由长度")) && !Data.ContainsKey("自由长度公差"))
            Reviews.Add("SP10 请核实自由长度的设计公差及适用的一般公差");
        foreach(var key in Data.Keys.Where(k=>Regex.IsMatch(k,@"^(载荷|扭矩)\d*$")))
        {
            var point=key.Substring(2);
            bool paired=key.StartsWith("扭矩",StringComparison.Ordinal)?Data.ContainsKey("工作角度"+point):
                new[]{"变形量","工作高度","工作长度"}.Any(k=>Data.ContainsKey(k+point));
            if(!paired) Reviews.Add("SP22 "+key+" 未找到同工况的工作尺寸或角度，请核实设计定义");
        }
        if(!Checks.Any(n=>n.Group==Force)) Reviews.Add("SP22 模型未提供可直接核实的性能要求，请核实设计资料");
    }

    // SP06 仅允许明确的等节距压簧在两端以外省略整圈，完整保留尺寸、端圈和局部说明。
    internal bool BreakWindow(IView view,double[] matrix,double low,double high,IReadOnlyList<DrawingDimensionLabel> labels,
        double clearance,out double first,out double last)
    {
        first=last=0;
        if(!Certain || !Free || Kind!="压簧" || !Uniform || Variable || Axis==0 || Math.Abs(Rules.ViewAxis(matrix,0))!=Axis ||
            !(Math.Abs(Millimetres("节距")/1000-Pitch)<=Rules.StationTolerance) ||
            !(Math.Abs(Millimetres("自由长度")/1000-(high-low)/view.ScaleDecimal)<=Rules.StationTolerance)) return false;
        var step=Pitch*view.ScaleDecimal;
        var room=(high-low)-2*Math.Max(clearance,2*step);
        if(!(room>=2*step)) return false;
        var span=Math.Floor(room/step)*step;
        first=(low+high-span)/2;last=first+span;
        foreach(var l in labels.Where(l=>l.View==view))
        {
            var box=l.Envelope;
            if(box.Width<high-low-2*Rules.StationTolerance && box.Left<last+clearance && box.Right>first-clearance) return false;
        }
        return span>=2*clearance;
    }
}

internal sealed partial class DrawingDimensioner
{
    internal DrawingSpring Spring;
    private bool SpringScope(IView v)=>Spring?.Certain==true && Spring.Config==v.ReferencedConfiguration &&
        DrawingEngine.SamePath(Spring.Source,v.GetReferencedModelName());


    private static bool WireEnd(Anchor rim,DrawingSpring plan)
    {
        if(plan?.Certain!=true || !plan.Coil || rim.Entity is not IEdge || rim.Axis is not {Length:>=7} ||
            !(Math.Abs(rim.Diameter-plan.Millimetres("线径")/1000)<=Rules.StationTolerance)) return false;
        var faces=AdjacentFaces(rim.Entity).ToArray();
        return faces.Length==2 && faces.Any(f=>IsPerpendicularPlane(f,rim.Axis) && f.GetLoopCount()==1 && f.GetEdgeCount()==1) &&
            faces.Any(f=>f.GetFeature() is IFeature feature && feature.GetTypeName2() is "Sweep" or "BossSweep");
    }

    private void AddSpringWire(ViewGeometry[] views,List<string> findings)
    {
        if(Spring?.Certain!=true || !Spring.Coil || !(Spring.Millimetres("线径")>0)) return;
        var ends=views.Where(g=>SpringScope(g.View)).SelectMany(g=>g.Circles.Where(r=>WireEnd(r,Spring))
            .Select(r=>(G:g,R:r))).ToArray();
        foreach(var end in ends) end.G.WireEnds.Add(end.R.Entity);
        if(ends.Length==0 || ends.Any(e=>e.G.OriginalDimensions.Any(d=>RefersToHole(d,new[]{e.R})))) return;
        foreach(var end in ends.OrderBy(e=>e.G.OriginalDimensions.Length))
        {
            var g=end.G;
            var r=end.R;
            var x=r.X<g.Bounds.X?g.Bounds.Left-Offset:g.Bounds.Right+Offset;
            var y=r.Y<g.Bounds.Y?g.Bounds.Bottom-Offset:g.Bounds.Top+Offset;
            if(!CanPlace(x,y)) continue;
            if(TryCreate(g,r.Entity,null,r.Diameter,swDimensionType_e.swDiameterDimension,
                ()=>document.AddDiameterDimension2(x,y,0) as IDisplayDimension,verify:d=>RefersToHole(d,new[]{r}))) return;
            break;
        }
        findings.Add("SP08 线径未取得可靠的原生直径关联，请核实线材截面。");
    }

    private void ReviewSpring(IView[] group,List<IDisplayDimension> valid,List<ViewGeometry> shapes,
        IView main,string label,List<string> findings)
    {
        var plan=Spring;
        if(plan==null) return;
        var report=audit.Coverage;
        label+=plan.Kind+" · ";
        foreach(var reason in plan.Reviews) report.Set(label+reason,null);
        if(!plan.Certain) return;
        var native=new Dictionary<string,List<double>>();
        var names=new HashSet<string>();
        int axis=plan.Axis;
        if(axis==0 && PinPlan?.SourcePath==plan.Source && PinPlan.Configuration==plan.Config) axis=PinPlan.SpringAxis;
        var endViews=group.Where(v=>axis!=0 && v.GetSection()==null && v.GetDetail()==null &&
            Math.Abs(Rules.ViewAxis(v.ModelToViewTransform?.ArrayData as double[],2))==axis).ToArray();
        var endDimensions=new HashSet<IDisplayDimension>(endViews.SelectMany(v=>audit.Dimensions(v)));
        if(plan.Coil && plan.Millimetres("线径")>0)
        {
            var wires=shapes.SelectMany(g=>g.Circles.Where(r=>WireEnd(r,plan)).Select(r=>(View:g,Rim:r))).ToArray();
            foreach(var w in wires) w.View.WireEnds.Add(w.Rim.Entity);
            if(wires.Any(w=>valid.Any(d=>audit.Kind(d)==swDimensionType_e.swDiameterDimension &&
                audit.Attached(audit.Annotation(d)).Contains(w.Rim.Entity) && EquivalentValue(audit.Value(d),w.Rim.Diameter))))
                names.Add("线径");
        }
        if(plan.NeedsEnd)
        {
            var clear=shapes.Any(g=>endViews.Contains(g.View) && !g.HasUnverifiedCurves &&
                (g.Lines.Count>0 || g.Arcs.Count>0 || g.Circles.Any(r=>WireEnd(r,plan))) &&
                (endDimensions.Any(d=>valid.Contains(d) && audit.Dimensions(g.View).Contains(d)) ||
                    g.Circles.Any(r=>WireEnd(r,plan))));
            report.Set(label+"SP05 端部方向及安装结构端视图",clear?true:null);
        }
        if(plan.Coil && main!=null && group.Contains(main))
            report.Set(label+"SP03 轴线水平或指定工作姿态",axis!=0 &&
                Math.Abs(Rules.ViewAxis(main.ModelToViewTransform?.ArrayData as double[],0))==axis ||
                PinPlan!=null && PinPlan.WorkUp!=0?true:null);
        if(!audit.Views.Any(v=>DrawingSheetLayout.Isometric(v) && v.ReferencedConfiguration==plan.Config &&
            DrawingEngine.SamePath(v.GetReferencedModelName(),plan.Source)))
            report.Set(label+"SP07 轴测图及端部可读性",null);
        void Conflict(string message)
        {
            var text=label+"SP24 "+message;
            audit.ParameterConflicts.Add(text);
            report.Set(text,false);
            findings.Add(text);
        }
        if(plan.StateConflict) Conflict("自由状态标识与工作配置不一致，请核对引用状态");
        if(plan.Uniform && !plan.Variable && plan.Free && plan.Millimetres("节距")>0 &&
            Math.Abs(plan.Pitch-plan.Millimetres("节距")/1000)>Rules.StationTolerance)
            report.Set(label+"SP12 设计节距与螺旋线节距不一致，请核实有效段和端圈",null);
        foreach(var d in valid)
        {
            stop.ThrowIfCancellationRequested();
            if(plan.Identify(audit.ModelParameterName(d)?.Split('@')[0]) is not string key) continue;
            var kind=audit.Kind(d);
            bool angle=kind==swDimensionType_e.swAngularDimension;
            if(angle && !key.Contains("角度") || !angle && key.Contains("角度")) continue;
            if(key=="自由角度" && (!plan.Free || !endDimensions.Contains(d))) continue;
            if(key.StartsWith("自由",StringComparison.Ordinal) && !plan.Free) continue;
            if((key is "线径" or "内径" or "外径" or "中径") && kind!=swDimensionType_e.swDiameterDimension) continue;
            if(!angle && kind is not (swDimensionType_e.swDiameterDimension or swDimensionType_e.swLinearDimension or
                swDimensionType_e.swHorLinearDimension or swDimensionType_e.swVertLinearDimension or swDimensionType_e.swRadialDimension)) continue;
            if(!plan.Checks.Any(c=>(c.Group is "几何" or "端部结构" or "工作状态") && c.Keys.Contains(key)) ||
                key.Contains("圈数") || key.EndsWith("公差",StringComparison.Ordinal) || key.Contains("方向") || key=="旋向") continue;
            var value=audit.Value(d)*(angle?180/Math.PI:1000);
            if(double.IsNaN(value) || double.IsInfinity(value)) continue;
            if((kind==swDimensionType_e.swDiameterDimension || kind==swDimensionType_e.swRadialDimension ||
                audit.Attached(audit.Annotation(d)).Distinct().Count()>=2) &&
                (!key.Contains("半径") || kind==swDimensionType_e.swRadialDimension))
                names.Add(key);
            else report.Set(label+"SP24 "+key+" 端别、方向或实体引用",null);
            if(!native.TryGetValue(key,out var readings)) native.Add(key,readings=new());
            readings.Add(value);
            if(Rules.ToleranceInk(CheckedText(d))) names.Add(key+"公差");
        }
        if(plan.Free && axis!=0 && (plan.Kind is "压簧" or "碟簧"))
        {
            var lengthKey=plan.Kind=="碟簧"?"自由高度":"自由长度";
            double mm=plan.Millimetres(lengthKey);
            foreach(var g in shapes)
            {
                if(!(mm>0) || g.View.ModelToViewTransform?.ArrayData is not double[] m) continue;
                int column=Math.Abs(Rules.ViewAxis(m,0))==axis?0:Math.Abs(Rules.ViewAxis(m,1))==axis?1:-1;
                if(column<0 || !SolidExtent(g.View,m,column,out var lo,out var hi) ||
                    Math.Abs((hi-lo)/g.Scale-mm/1000)>Rules.StationTolerance) continue;
                if(ReadLinearSpans(g.View,audit.Dimensions(g.View)).Any(s=>s.Horizontal==(column==0) && valid.Contains(s.Dimension) &&
                    Rules.MeasuredExtremes(s.Start,s.End,lo,hi,g.Scale) && EquivalentValue(audit.Value(s.Dimension),mm/1000)))
                    names.Add(lengthKey);
            }
        }
        var page=audit.Pages.FirstOrDefault(p=>p.OfType<IView>().Any(v=>group.Contains(v)))?.OfType<IView>().ToArray()??group;
        var multiple=page.Any(v=>v.ReferencedDocument is IModelDoc2 model &&
            (!DrawingEngine.SamePath(model.GetPathName(),plan.Source) || v.ReferencedConfiguration!=plan.Config));
        var tables=page.SelectMany(v=>(v.GetTableAnnotations() as object[]??Array.Empty<object>()).OfType<ITableAnnotation>())
            .Distinct().Select(t=>plan.Cells(t).ToArray()).Where(c=>plan.Matches(c.Select(x=>x.Key))).ToArray();
        var cells=new Dictionary<string,string>();
        if(!multiple && tables.Length==1)
            foreach(var field in tables[0].GroupBy(c=>c.Key))
                if(field.Count()==1) cells.Add(field.Key,field.First().Display);
                else report.Set(label+"SP23 同名参数 "+field.Key+" 的端别或工况",null);
        report.Set(label+"SP23 参数表及配置",cells.Any(c=>plan.Data.ContainsKey(c.Key) &&
            plan.Alike(c.Key,c.Value,plan.Value(c.Key)))?true:null);
        foreach(var pair in plan.Data)
        {
            var key=pair.Key;
            var value=pair.Value.Value;
            if(cells.TryGetValue(key,out var displayed) && plan.Accept(key,displayed) &&
                DrawingSpring.Compare(key,displayed,value)==false)
                Conflict(key+"模型为 "+value+"，参数表为 "+displayed);
            if(native.TryGetValue(key,out var values) && values.Count==1 && DrawingSpring.Scalar(value) is { } expected &&
                (expected.Unit=="" || expected.Unit==(key.Contains("角度")?"°":"mm")) &&
                Math.Abs(expected.Value-values[0])>Rules.StationTolerance*1000)
                Conflict(key+"模型属性为 "+value+"，关联尺寸为 "+values[0].ToString("0.######",CultureInfo.InvariantCulture));
        }
        if(plan.Coil && names.Contains("外径") && names.Contains("内径") && names.Contains("中径"))
            report.Set(label+"SP09 内外径和中径同时标注，请复核独立控制要求及闭环",null);
        if(!plan.Variable && native.TryGetValue("节距",out var pitches) && pitches.Count>1)
            report.Set(label+"SP12 等节距多次出现，请核对独立公差及重复标注",null);
        foreach(var item in plan.Checks)
        {
            var title=label+item.Rule+" "+item.Group+" · "+string.Join("或",item.Keys);
            bool size=item.Keys.Any(names.Contains);
            bool matched=item.Keys.Any(k=>plan.Data.ContainsKey(k) && cells.TryGetValue(k,out var val) &&
                plan.Alike(k,plan.Value(k),val));
            bool blank=item.Keys.Any(k=>plan.Data.ContainsKey(k) && cells.TryGetValue(k,out var val) && string.IsNullOrWhiteSpace(val));
            if(item.Keys.Any(k=>k.StartsWith("自由",StringComparison.Ordinal)) && !plan.Free)
                report.Set(title+"，缺自由状态依据",null);
            else if(item.Keys.Contains("自由角度") && !size) report.Set(title+"，需真形夹角尺寸",null);
            else if(!size && item.Group is "几何" or "端部结构" &&
                item.Keys.Any(k=>System.Text.RegularExpressions.Regex.IsMatch(k,"支脚长度|弯折位置|弯折半径|挂钩半径|挂钩开口|簧体长度|内径|外径|厚度|宽度|支承高|自由高度|自由长度")))
                report.Set(title+"，核实真形图和各端独立实体尺寸",valid.Count==0 &&
                    group.All(v=>audit.Dimensions(v).Length==0)?false:null);
            else if(size || matched) report.Set(title,true);
            else if(blank) report.Set(title+"，参数表空值",false);
            else report.Set(title+(item.Keys.Any(plan.Data.ContainsKey)?"，请核实图面表达":"，请核实设计依据"),null);
        }
    }
}
