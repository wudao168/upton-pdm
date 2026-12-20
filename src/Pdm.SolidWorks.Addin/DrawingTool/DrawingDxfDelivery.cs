using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using SolidWorks.Interop.sldworks;
using Rules = Upton.Pdm.SolidWorks.Drawing.DrawingAnnotationRules;

namespace Upton.Pdm.SolidWorks.Drawing;

// 按 DXF 组码读取二维 model space 实体。此处没有导出、文件写入或坐标修补。
internal static class DrawingDxfDelivery
{
    private const long MaxInspectBytes = 64L * 1024 * 1024;
    private const double Tau = 2 * Math.PI;
    private sealed class Entity
    {
        internal string Kind;
        internal readonly List<(int Code,string Value)> Fields = new();
        internal string Field(int code) => Fields.FirstOrDefault(f=>f.Code==code).Value;
        internal double Number(int code,double fallback=double.NaN) =>
            double.TryParse(Field(code),NumberStyles.Float,CultureInfo.InvariantCulture,out var number) &&
            !double.IsNaN(number) && !double.IsInfinity(number)?number:fallback;
    }

    private readonly struct Point
    {
        internal readonly double X,Y;
        internal Point(double x,double y) { X=x; Y=y; }
        internal bool Valid => !double.IsInfinity(X) && !double.IsInfinity(Y) && !double.IsNaN(X) && !double.IsNaN(Y);
    }

    private sealed class Segment
    {
        internal Point Start,End,Center;
        internal double Radius,Angle,Sweep;
        internal bool Arc=>Radius>0;
        internal bool Whole=>Sweep>=Tau-1e-8;
    }

    private static double Distance(Point a,Point b) =>
        Math.Sqrt((a.X-b.X)*(a.X-b.X)+(a.Y-b.Y)*(a.Y-b.Y));
    private static double NormalAngle(double a) => (a%Tau+Tau)%Tau;
    private static Point At(Point center,double r,double angle)=>new(center.X+r*Math.Cos(angle),center.Y+r*Math.Sin(angle));
    private static Segment Arc(Point center,double radius,double angle,double sweep)=>
        new(){Center=center,Radius=radius,Angle=NormalAngle(angle),Sweep=sweep,Start=At(center,radius,angle),
            End=At(center,radius,angle+sweep)};

    private static Segment Between(Point a,Point b,double bulge)
    {
        if(Math.Abs(bulge)<1e-12) return new Segment{Start=a,End=b};
        var dx=b.X-a.X;
        var dy=b.Y-a.Y;
        var offset=(1-bulge*bulge)/(4*bulge);
        var center=new Point((a.X+b.X)/2-dy*offset,(a.Y+b.Y)/2+dx*offset);
        var first=bulge>0?a:b;
        return Arc(center,Distance(first,center),Math.Atan2(first.Y-center.Y,first.X-center.X),
            Math.Abs(4*Math.Atan(bulge)));
    }

    private static bool AppendGeometry(Entity e,List<Segment> segments)
    {
        // 非平面实体或使用其他 OCS 方向时需要 CAD 回读。不能在 XY 平面近似后判定闭合。
        if(Math.Abs(e.Number(210,0))>1e-8 || Math.Abs(e.Number(220,0))>1e-8 ||
            Math.Abs(e.Number(230,1)-1)>1e-8 || Math.Abs(e.Number(30,0))>1e-8 ||
            Math.Abs(e.Number(38,0))>1e-8 || Math.Abs(e.Number(39,0))>1e-8) return false;
        var first=new Point(e.Number(10),e.Number(20));
        var last=new Point(e.Number(11),e.Number(21));
        if(e.Kind=="LINE")
        {
            if(!first.Valid || !last.Valid || Math.Abs(e.Number(31,0))>1e-8) return false;
            segments.Add(Between(first,last,0));
            return true;
        }
        if(e.Kind=="ARC" || e.Kind=="CIRCLE")
        {
            var radius=e.Number(40);
            var angle=e.Kind=="CIRCLE"?0:e.Number(50)*Math.PI/180;
            var sweep=e.Kind=="CIRCLE"?Tau:NormalAngle(e.Number(51)*Math.PI/180-angle);
            if(!first.Valid || !(radius>0) || !(sweep>0)) return false;
            segments.Add(Arc(first,radius,angle,sweep));
            return true;
        }
        if(e.Kind!="LWPOLYLINE") return false;
        var vertices=new List<(Point Point,double Bulge)>();
        var x=double.NaN; var y=double.NaN; double bulge=0;
        void Vertex()
        {
            if(!double.IsNaN(x)) vertices.Add((new Point(x,y),bulge));
            x=y=double.NaN; bulge=0;
        }
        foreach(var field in e.Fields)
        {
            if(field.Code==10)
            {
                Vertex();
                if(!double.TryParse(field.Value,NumberStyles.Float,CultureInfo.InvariantCulture,out x)) return false;
            }
            else if(field.Code==20 && !double.TryParse(field.Value,NumberStyles.Float,CultureInfo.InvariantCulture,out y)) return false;
            else if(field.Code==42 && !double.TryParse(field.Value,NumberStyles.Float,CultureInfo.InvariantCulture,out bulge)) return false;
        }
        Vertex();
        if(vertices.Count<2 || vertices.Count!=e.Number(90) ||
            vertices.Any(p=>!p.Point.Valid || double.IsNaN(p.Bulge) || double.IsInfinity(p.Bulge))) return false;
        for(int i=1;i<vertices.Count;i++)
            segments.Add(Between(vertices[i-1].Point,vertices[i].Point,vertices[i-1].Bulge));
        if(((int)e.Number(70,0)&1)!=0) segments.Add(Between(vertices.Last().Point,vertices[0].Point,vertices.Last().Bulge));
        return true;
    }

    private static Encoding DxfEncoding(Stream input)
    {
        using var header=new StreamReader(input,Encoding.ASCII,detectEncodingFromByteOrderMarks:true,bufferSize:4096,leaveOpen:true);
        var lines=new List<string>();
        while(lines.Count<2048 && header.ReadLine() is string line)
        {
            lines.Add(line.Trim());
            if(line.Trim()=="ENDSEC") break;
        }
        input.Position=0;
        string Variable(string key)=>Enumerable.Range(0,Math.Max(0,lines.Count-2))
            .Where(i=>lines[i]==key).Select(i=>lines[i+2]).FirstOrDefault();
        var version=Variable("$ACADVER");
        if(version!=null && version.Length>2 && int.TryParse(version.Substring(2),out var code) && code>=1021)
            return Encoding.UTF8;
        var codePage=Variable("$DWGCODEPAGE");
        if(codePage!=null && codePage.StartsWith("ANSI_",StringComparison.OrdinalIgnoreCase) &&
            int.TryParse(codePage.Substring(5),out var ansi))
        {
            try { return Encoding.GetEncoding(ansi); }
            catch(ArgumentException) { }
            catch(NotSupportedException) { }
        }
        return Encoding.Default;
    }

    private static (Entity[] Entities,int Units) Read(string path,CancellationToken stop)
    {
        using var input=File.OpenRead(path);
        using var reader=new StreamReader(input,DxfEncoding(input),detectEncodingFromByteOrderMarks:true);
        var entities=new List<Entity>();
        Entity current=null;
        var section="";
        bool sectionName=false,readUnits=false,eof=false;
        int unit=0,pairs=0;
        for(string group=reader.ReadLine();group!=null;group=reader.ReadLine())
        {
            if((++pairs&2047)==0) stop.ThrowIfCancellationRequested();
            var value=reader.ReadLine()?.Trim();
            if(value==null || !int.TryParse(group.Trim(),NumberStyles.Integer,CultureInfo.InvariantCulture,out var code))
                throw new InvalidDataException("只能读取规范的文本 DXF 组码，二进制或组码缺失的文件请用 CAD 核对。");
            if(code==0)
            {
                if(current!=null) { entities.Add(current); current=null; }
                if(value=="SECTION") { sectionName=true; continue; }
                if(value=="ENDSEC") { section=""; continue; }
                if(value=="EOF") { eof=true; break; }
                if(section=="ENTITIES" || section=="TABLES" && value=="LAYER") current=new Entity{Kind=value};
                continue;
            }
            if(sectionName && code==2) { section=value; sectionName=false; continue; }
            if(section=="HEADER")
            {
                if(code==9) readUnits=value=="$INSUNITS";
                else if(readUnits && code==70) { int.TryParse(value,out unit); readUnits=false; }
            }
            current?.Fields.Add((code,value));
        }
        if(!eof) throw new InvalidDataException("DXF 未读取到完整文件结束标记，请核对导出结果。");
        return (entities.ToArray(),unit);
    }

    internal static string[] Check(string path,bool cutting,HashSet<string> layers,HashSet<string> bending,HashSet<string> auxiliary,
        (double Width,double Height)? expected,CancellationToken stop,
        (double X,double Y,double D)[] openings=null)
    {
        if(new FileInfo(path).Length>MaxInspectBytes) return new[]{"文件较大，需在 CAD 中核对加工图层、尺寸和轮廓。"};
        var (source,units)=Read(path,stop);
        const string unknownUnits="未识别到可换算的 DXF 单位，请核对交付设置与实际尺寸。";
        var findings=new List<string>();
        double mm=units switch {1=>25.4,2=>304.8,4=>1,5=>10,6=>1000,9=>0.0254,13=>0.001,_=>0};
        if(mm==0) findings.Add(unknownUnits);
        var knownLayerSet=new HashSet<string>(layers.Concat(bending).Concat(auxiliary),StringComparer.OrdinalIgnoreCase);
        if(knownLayerSet.Count<layers.Count+bending.Count+auxiliary.Count)
            findings.Add("图层被同时指定为加工、折弯或辅助用途，请确认唯一用途。");
        var model=source.Where(e=>e.Kind!="LAYER" && e.Number(67,0)==0 &&
            (string.IsNullOrEmpty(e.Field(410)) || e.Field(410).Equals("Model",StringComparison.OrdinalIgnoreCase))).ToArray();
        var foundLayers=new HashSet<string>(model.Select(e=>e.Field(8)??"0"),StringComparer.OrdinalIgnoreCase);
        if(layers.Count+bending.Count+auxiliary.Count==0)
            findings.Add("未取得明确的图层用途。可见模型空间图层为 "+string.Join("、",foundLayers.Take(12))+"。");
        else
        {
            var absent=layers.Concat(bending).Where(layer=>!foundLayers.Contains(layer)).Distinct().ToArray();
            if(absent.Length>0) findings.Add("指定的加工或折弯图层未全部出现，请核对 "+string.Join("、",absent)+"。");
            var hidden=source.Where(e=>e.Kind=="LAYER" && layers.Contains(e.Field(2)??"") &&
                (e.Number(62,1)<0 || ((int)e.Number(70,0)&1)!=0)).Select(e=>e.Field(2)).Distinct().ToArray();
            if(hidden.Length>0) findings.Add("指定加工图层处于关闭或冻结状态，请核对 "+string.Join("、",hidden)+"。");
            var unmapped=foundLayers.Where(layer=>!layers.Contains(layer) && !bending.Contains(layer) &&
                !auxiliary.Contains(layer)).ToArray();
            if(unmapped.Length>0) findings.Add("以下图层缺少用途映射 "+string.Join("、",unmapped.Take(12))+"。");
        }
        if(!cutting)
        {
            findings.Add("请按交付用途核对选定视图、配置及比例。");
            return findings.ToArray();
        }
        if(layers.Count==0 || mm==0 || knownLayerSet.Count<layers.Count+bending.Count+auxiliary.Count)
        {
            findings.Add("加工轮廓检查需要明确的加工图层及实际单位。");
            return findings.ToArray();
        }

        var segments=new List<Segment>();
        var unsupported=new HashSet<string>();
        foreach(var entity in model.Where(entity=>layers.Contains(entity.Field(8)??"0")))
        {
            stop.ThrowIfCancellationRequested();
            if(!AppendGeometry(entity,segments)) unsupported.Add(entity.Kind);
        }
        if(unsupported.Count>0)
            findings.Add("加工图层含需人工回读的对象 "+string.Join("、",unsupported.OrderBy(x=>x))+"。");
        if(segments.Count==0)
        {
            findings.Add("未查到可核实的二维加工轮廓。");
            return findings.ToArray();
        }
        if(unsupported.Count>0) return findings.ToArray();
        var gap=Rules.StationTolerance*1000/mm;
        var endpoints=new Dictionary<(double X,double Y),List<(Point Point,int Id)>>();
        var degree=new List<int>();
        int Node(Point point)
        {
            var x=Math.Floor(point.X/gap);
            var y=Math.Floor(point.Y/gap);
            for(int dx=-1;dx<=1;dx++)
            for(int dy=-1;dy<=1;dy++)
                if(endpoints.TryGetValue((x+dx,y+dy),out var nearby))
                    foreach(var (p,id) in nearby)
                        if(Distance(point,p)<=gap) return id;
            if(!endpoints.TryGetValue((x,y),out var bucket)) endpoints[(x,y)]=bucket=new();
            bucket.Add((point,degree.Count));
            degree.Add(0);
            return degree.Count-1;
        }
        var duplicateKeys=new HashSet<(int A,int B,bool Curve,double X,double Y,double R,double Sweep)>();
        bool duplicate=false,zero=false;
        var extrema=new List<Point>();
        foreach(var segment in segments)
        {
            stop.ThrowIfCancellationRequested();
            var a=segment.Whole?-1:Node(segment.Start);
            var b=segment.Whole?-1:Node(segment.End);
            if(!segment.Whole && a==b) zero=true;
            if(!segment.Whole) { ++degree[a]; ++degree[b]; }
            if(!duplicateKeys.Add((segment.Arc?a:Math.Min(a,b),segment.Arc?b:Math.Max(a,b),segment.Arc,
                Math.Round(segment.Center.X/gap),Math.Round(segment.Center.Y/gap),
                Math.Round(segment.Radius/gap),Math.Round(segment.Sweep,8)))) duplicate=true;
            extrema.Add(segment.Start);
            extrema.Add(segment.End);
            if(segment.Arc)
                for(int i=0;i<4;i++)
                {
                    var angle=i*Math.PI/2;
                    if(NormalAngle(angle-segment.Angle)<=segment.Sweep+1e-8)
                        extrema.Add(At(segment.Center,segment.Radius,angle));
                }
        }
        if(duplicate) findings.Add("加工轮廓疑似有重边，请核对相同端点和圆弧。");
        if(zero || degree.Any(d=>d!=2)) findings.Add("加工轮廓疑似有断点、短边或分支，请核对外轮廓和内孔。");
        bool holesCompared=false;
        if(expected is { } span && extrema.All(p=>p.Valid))
        {
            double actualW=(extrema.Max(p=>p.X)-extrema.Min(p=>p.X))*mm;
            double actualH=(extrema.Max(p=>p.Y)-extrema.Min(p=>p.Y))*mm;
            if(Math.Abs(actualW-span.Width)>gap*mm || Math.Abs(actualH-span.Height)>gap*mm)
                findings.Add($"轮廓范围 {actualW:0.###} × {actualH:0.###} mm 与选定原生视图的 {span.Width:0.###} × {span.Height:0.###} mm 不一致。");
            else if(openings!=null && openings.Length>0)
            {
                // 导出原点可平移。不能把旋转、镜像、不同配置或同径异位当作同一个孔。
                var left=extrema.Min(p=>p.X);
                var bottom=extrema.Min(p=>p.Y);
                var tolerance=gap*mm;
                var circles=segments.Where(s=>s.Whole).Select(s=>(X:(s.Center.X-left)*mm,Y:(s.Center.Y-bottom)*mm,D:s.Radius*2*mm)).ToArray();
                var cells=circles.Select((p,i)=>(p,i)).ToLookup(
                    t=>(Math.Floor(t.p.X/tolerance),Math.Floor(t.p.Y/tolerance)));
                var used=new HashSet<int>();
                var uncertain=0;
                foreach(var h in openings)
                {
                    stop.ThrowIfCancellationRequested();
                    double x=Math.Floor(h.X/tolerance),y=Math.Floor(h.Y/tolerance);
                    int hit=-1;
                    for(int dx=-1;dx<=1 && hit!=-2;dx++)
                    for(int dy=-1;dy<=1 && hit!=-2;dy++)
                    foreach(var (p,index) in cells[(x+dx,y+dy)])
                    {
                        if(Math.Abs(p.X-h.X)>tolerance || Math.Abs(p.Y-h.Y)>tolerance || Math.Abs(p.D-h.D)>tolerance) continue;
                        if(hit>=0) { hit=-2; break; }
                        hit=index;
                    }
                    if(hit<0 || !used.Add(hit)) uncertain++;
                }
                if(uncertain>0) findings.Add($"DL08 有 {uncertain} 个孔口不能唯一对应加工层圆心与直径，请核对分段圆、阶梯孔及导出方向。");
                if(used.Count<circles.Length) findings.Add($"DL08 加工图层另有 {circles.Length-used.Count} 个整圆未与指定视图孔口对应，请核对用途。");
                holesCompared=uncertain==0;
            }
        }
        else findings.Add("未核实用于对照比例的原生视图，请量取真实宽度和高度。");
        findings.Add(holesCompared?"DL08 请复核非整圆内轮廓、轮廓包含关系及加工范围。":
            "DL08 请核对内孔位置及轮廓包含关系，闭合检查未比较每个原生实体。");
        return findings.ToArray();
    }
}

internal sealed partial class DrawingDimensioner
{
    internal (double X,double Y,double D)[] DeliveryOpenings(IView view,double left,double bottom,double scale)
    {
        var g=ReadGeometry(view,true,tableOnly:true);
        if(!(scale>0) || Math.Abs(g.Scale-scale)>1e-8 || g.HasUnverifiedCurves) return null;
        return g.Circles.Where(g.InternalCircle)
            .Select(c=>((c.X-left)*1000/scale,(c.Y-bottom)*1000/scale,c.Diameter*1000)).Distinct().ToArray();
    }
}

internal sealed partial class DrawingEngine
{
    private static void ReviewDeliveryReadiness(IDrawingDoc drawing,DrawingReadback page,List<string> findings)
    {
        if(page.Views.Length==0) return;
        var title=DeliveryTitle(drawing,page);
        var format=title("交付格式")??"";
        if(format.IndexOf("PDF",StringComparison.OrdinalIgnoreCase)<0 &&
            format.IndexOf("DXF",StringComparison.OrdinalIgnoreCase)<0 && string.IsNullOrWhiteSpace(title("DXF用途"))) return;
        try
        {
            if(DrawingDeliveryNative.ReadSheets(drawing).Length!=page.Pages.Length)
                findings.Add("交付核对 · 原生图页、顺序及纸幅未完整确认，请在转图前核对各页。");
            if(IsFabricationDxf(title("DXF用途")) &&
                (string.IsNullOrWhiteSpace(title("DXF导出视图")) || string.IsNullOrWhiteSpace(title("DXF加工图层"))))
                findings.Add("DXF 交付核对 · 加工视图或加工图层缺少明确来源，请对照实际交付任务。");
        }
        catch(System.Runtime.InteropServices.COMException error) when(!Rules.IsDraftDisconnect(error.ErrorCode))
        {
            PluginDiagnosticLog.Record("工程图交付内容读取",error.ToString());
            findings.Add("交付核对 · 原生图页或指定导出范围暂未读全。");
        }
    }

    private static bool IsFabricationDxf(string purpose)=>purpose?.Trim() is "加工" or "加工轮廓";

    private static Func<string,string> DeliveryTitle(IDrawingDoc drawing,DrawingReadback page)
    {
        var document=new TitleSource((IModelDoc2)drawing,"");
        TitleSource source=null;
        var checkedSource=false;
        return key=>
        {
            var value=document.Read(key);
            if(value!=null) return value;
            if(!checkedSource)
            {
                checkedSource=true;
                var first=page.Views.FirstOrDefault();
                if(first?.ReferencedDocument is IModelDoc2 model &&
                    page.Views.All(view=>Equals(view.ReferencedDocument,model) &&
                        string.Equals(view.ReferencedConfiguration,first.ReferencedConfiguration,StringComparison.OrdinalIgnoreCase)))
                    source=new TitleSource(model,first.ReferencedConfiguration??"");
            }
            return source?.Read(key);
        };
    }

    private void ReviewDeliveryCompanions(string original,IDrawingDoc drawing,DrawingReadback page,List<string> findings)
    {
        // 同目录同名文件是核对候选。同名不能证明版本一致，也不读取同目录的其他图档。
        var pdf=Path.ChangeExtension(original,".pdf");
        var dxf=Path.ChangeExtension(original,".dxf");
        if(File.Exists(pdf))
        {
            try
            {
                stop.ThrowIfCancellationRequested();
                using var file=File.OpenRead(pdf);
                var header=new byte[5];
                if(file.Read(header,0,header.Length)!=header.Length || Encoding.ASCII.GetString(header)!="%PDF-")
                    findings.Add("PDF 交付核对 · 同名候选文件无法识别为 PDF，请核对实际文件。");
                else
                {
                    var tail=new byte[(int)Math.Min(file.Length,4096)];
                    file.Seek(-tail.Length,SeekOrigin.End);
                    var read=file.Read(tail,0,tail.Length);
                    if(!Encoding.ASCII.GetString(tail,0,read).Contains("%%EOF"))
                        findings.Add("DL02 PDF 未读到完整结束标记，请核对文件是否截断。");
                    if(File.GetLastWriteTimeUtc(pdf)<File.GetLastWriteTimeUtc(original))
                        findings.Add("DL01 同名 PDF 早于原图最后写入时间，请比对原图版本及转换记录。");
                    findings.Add("PDF 交付核对 · 找到同名候选文件。请核对交付记录中的源版本、原生图页和 PDF 图面。");
                }
            }
            catch(Exception ex) when(ex is IOException or UnauthorizedAccessException)
            {
                PluginDiagnosticLog.Record("PDF 交付候选读取",ex.ToString());
                findings.Add("PDF 交付核对 · 同名候选文件无法读回。");
            }
        }
        if(!File.Exists(dxf)) return;
        try
        {
            var title=DeliveryTitle(drawing,page);
            HashSet<string> Layers(string key)=>new((title(key)??"").Split(new[]{',','，','、',';' },
                StringSplitOptions.RemoveEmptyEntries).Select(s=>s.Trim()).Where(s=>s.Length>0),StringComparer.OrdinalIgnoreCase);
            var named=title("DXF导出视图");
            var selected=page.Views.Where(v=>!string.IsNullOrWhiteSpace(named) &&
                string.Equals(page.ViewName(v),named.Trim(),StringComparison.Ordinal)).ToArray();
            var expectedConfiguration=title("DXF引用配置");
            var cutting=IsFabricationDxf(title("DXF用途"));
            var configurationMatches=selected.Length==1 && !string.IsNullOrWhiteSpace(selected[0].ReferencedConfiguration) &&
                (string.IsNullOrWhiteSpace(expectedConfiguration) || string.Equals(selected[0].ReferencedConfiguration,
                    expectedConfiguration.Trim(),StringComparison.OrdinalIgnoreCase));
            if(!configurationMatches)
                findings.Add("DXF 交付核对 · 无法核实指定视图或引用配置，请对照实际交付任务。");
            (double Width,double Height)? extent=null;
            (double X,double Y,double D)[] openings=null;
            if(cutting && configurationMatches && !page.UnverifiedDerived.Contains(selected[0]))
            {
                var view=selected[0];
                if(!DrawingSheetLayout.Isometric(view) && !view.IsBroken() && !view.IsCropped() &&
                    view.GetSection()==null && view.GetDetail()==null && view.GetBreakOutSectionCount()==0 &&
                    view.ModelToViewTransform?.ArrayData is double[] matrix && matrix.Length>=13 && matrix[12]>0 &&
                    DrawingDimensioner.SolidExtent(view,matrix,0,out var x0,out var x1) &&
                    DrawingDimensioner.SolidExtent(view,matrix,1,out var y0,out var y1))
                {
                    extent=((x1-x0)/matrix[12]*1000,(y1-y0)/matrix[12]*1000);
                    if(view.ReferencedDocument is IPartDoc && app.GetMathUtility() is IMathUtility math)
                        openings=new DrawingDimensioner((IModelDoc2)drawing,math,0,0,default,page,stop)
                            .DeliveryOpenings(view,x0,y0,matrix[12]);
                }
            }
            if(File.GetLastWriteTimeUtc(dxf)<File.GetLastWriteTimeUtc(original))
                findings.Add("DL01 同名 DXF 早于原图最后写入时间，请比对原图版本及转换记录。");
            findings.Add("DXF 交付核对 · 找到同名候选文件，请核对其实际来源、版本及预期导出范围。");
            findings.AddRange(DrawingDxfDelivery.Check(dxf,cutting,Layers("DXF加工图层"),Layers("DXF折弯图层"),
                Layers("DXF辅助图层"),extent,stop,openings).Select(text=>"DXF 交付核对 · "+text));
        }
        catch(InvalidDataException ex) { findings.Add("DXF 交付核对 · "+ex.Message); }
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException ||
            ex is System.Runtime.InteropServices.COMException native && !Rules.IsDraftDisconnect(native.ErrorCode))
        {
            PluginDiagnosticLog.Record("DXF 交付候选读取",ex.ToString());
            findings.Add("DXF 交付核对 · 无法完整读取候选文件或原生视图，请核对实际交付文件。");
        }
    }
}
