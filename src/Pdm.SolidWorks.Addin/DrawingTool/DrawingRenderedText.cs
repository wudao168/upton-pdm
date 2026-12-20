using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using SolidWorks.Interop.sldworks;
using Rules=Upton.Pdm.SolidWorks.Drawing.DrawingAnnotationRules;

namespace Upton.Pdm.SolidWorks.Drawing;

// V49、V50 仅保存单次读回的文字坐标。不可用字符宽度估计或图像证据替换原生尺寸。
internal sealed class DrawingRenderedText
{
    private readonly List<(IView View,string Text,double X,double Y,double W,double H,double Angle)> runs=new();
    private int missing;
    internal void MissingPosition() => missing++;
    internal void Add(IView view,string text,double x,double y,double width,double height,double angle)
    {
        if(width>0 && height>0 && !string.IsNullOrWhiteSpace(text))
            runs.Add((view,text,x,y,width,height,angle));
    }

    private const int MinHeight=9;
    private const int Contrast=36;
    private const int MaxPixels=24000000;
    private enum Ink { Present, Blank, Gap, Uncertain, LowContrast }

    // 不依赖文字颜色。用局部背景与字形的色差，沿文字基线寻找空白区域。
    private static Ink Inspect(BitmapData pixels,double[] origin,double[] end,double[] top,string text)
    {
        if(origin==null || end==null || top==null) return Ink.Uncertain;
        var dx=end[0]-origin[0]; var dy=end[1]-origin[1];
        var ux=top[0]-origin[0]; var uy=top[1]-origin[1];
        var w=Math.Sqrt(dx*dx+dy*dy); var h=Math.Sqrt(ux*ux+uy*uy);
        if(!(w>=2 && w<=2048 && h>=MinHeight && h<=256)) return Ink.Uncertain;
        var cols=(int)Math.Ceiling(w);
        var rows=(int)Math.Ceiling(h);
        var colors=new int[cols*rows];
        var histogram=new Dictionary<int,int>();
        int background=0,peak=0;
        for(int y=0;y<rows;y++)
        for(int x=0;x<cols;x++)
        {
            var i=(int)Math.Floor(origin[0]+dx*(x+.5)/cols+ux*(y+.5)/rows);
            var j=(int)Math.Floor(origin[1]+dy*(x+.5)/cols+uy*(y+.5)/rows);
            if(i<0 || j<0 || i>=pixels.Width || j>=pixels.Height) return Ink.Uncertain;
            var rgb=Marshal.ReadInt32(pixels.Scan0,j*pixels.Stride+i*4)&0xffffff;
            colors[y*cols+x]=rgb;
            histogram.TryGetValue(rgb,out var count);
            histogram[rgb]=++count;
            if(count>peak) { peak=count; background=rgb; }
        }
        if(peak<colors.Length/4) return Ink.Uncertain;
        var active=0; var gap=0; var interior=0; var ink=0; var stroke=0; var grayInk=0;
        // 只诊断。模板颜色与打印样式保留，不据屏幕字色认定尺寸缺失。
        int Gray(int rgb)=>((rgb>>16&255)*299+(rgb>>8&255)*587+(rgb&255)*114)/1000;
        var gray=Gray(background);
        for(int x=0;x<cols;x++)
        {
            int depth=0;
            for(int y=0;y<rows;y++)
            {
                var rgb=colors[y*cols+x];
                if(Math.Abs(Gray(rgb)-gray)>=Contrast) grayInk++;
                if(Math.Abs((rgb&255)-(background&255))>=Contrast ||
                    Math.Abs((rgb>>8&255)-(background>>8&255))>=Contrast ||
                    Math.Abs((rgb>>16)-(background>>16))>=Contrast) depth++;
            }
            ink+=depth;
            stroke=Math.Max(stroke,depth);
            if(depth==0) { gap++; continue; }
            if(active>0) interior=Math.Max(interior,gap);
            active++;
            gap=0;
        }
        if(ink==0) return Ink.Blank;
        if(ink>=MinHeight && grayInk*8<ink) return Ink.LowContrast;
        if(!text.Any(char.IsDigit)) return Ink.Present;
        if(stroke<=1 && ink<=cols || !text.Any(char.IsWhiteSpace) && interior>h*.82 ||
            text.Count(char.IsDigit)>1 && active<cols*.18) return Ink.Gap;
        return Ink.Present;
    }

    internal void Review(ISldWorks app,IDrawingDoc drawing,DrawingReadback data,List<string> issues,CancellationToken stop,bool owned)
    {
        if(missing>0) issues.Add("V50 有 "+missing+" 段文字未取得可靠位置或字高，请人工核对。");
        if(runs.Count==0) return;
        var start=(drawing.GetCurrentSheet() as ISheet)?.GetName();
        var current=start;
        var needed=new HashSet<IView>(runs.Select(r=>r.View));
        var pages=data.Pages.Where(p=>p.Skip(1).OfType<IView>().Any(needed.Contains))
            .Select(p=>(p.FirstOrDefault() as IView)?.GetName2()).Distinct().OrderByDescending(n=>n==start).ToArray();
        if(pages.Length==0 || string.IsNullOrWhiteSpace(start))
        {
            issues.Add("V49 图页与文字引用不能匹配，请核对可见字形。");
            return;
        }
        // 仅限本次生成的临时稿。已有图纸不切页，不向用户的其他窗口发送命令。
        bool Active()=>ReferenceEquals(app.IActiveDoc2,(IModelDoc2)drawing) &&
            (drawing.GetCurrentSheet() as ISheet)?.GetName()==current;
        try
        {
            foreach(var name in pages)
            {
                stop.ThrowIfCancellationRequested();
                if(string.IsNullOrWhiteSpace(name) || !Active() || name!=current && (!owned || !drawing.ActivateSheet(name)))
                {
                    issues.Add(name+" · V49 未取得该图页的稳定显示，请人工核对可见字形。");
                    continue;
                }
                current=name;
                if(Active()) ReviewPage(app,drawing,data,issues,stop);
                else issues.Add(name+" · V49 图页已切换，未能核实渲染。");
            }
        }
        catch(ExternalException error)
        {
            PluginDiagnosticLog.Record("图页渲染范围",error.ToString());
            issues.Add("V49 未完成全部图页的字形核对，请逐页复核。");
        }
        finally
        {
            if(owned && current!=start && (!Active() || !drawing.ActivateSheet(start)))
                issues.Add("V49 临时图未能恢复初始图页，请复核。");
        }
    }

    private void ReviewPage(ISldWorks app,IDrawingDoc drawing,DrawingReadback data,List<string> issues,CancellationToken stop)
    {
        var clock=Stopwatch.StartNew();
        var model=(IModelDoc2)drawing;
        string file=null;
        int examined=0,unresolved=0;
        try
        {
            stop.ThrowIfCancellationRequested();
            if(!ReferenceEquals(app.IActiveDoc2,model) || model.ActiveView is not IModelView view ||
                drawing.GetCurrentSheet() is not ISheet sheet || view.Transform?.ArrayData is not double[] matrix)
            {
                issues.Add("V49 未取得当前工程图的显示上下文，请人工核对字形。");
                return;
            }
            var name=sheet.GetName();
            var pages=data.Pages.Select(p=>(Name:(p.FirstOrDefault() as IView)?.GetName2(),
                Views:new HashSet<IView>(p.Skip(1).OfType<IView>()))).ToArray();
            var current=pages.FirstOrDefault(p=>p.Name==name).Views;
            if(current==null) { issues.Add("V49 无法匹配当前图页，请核对标注显示。"); return; }
            if(!runs.Any(r=>current.Contains(r.View))) return;
            var local=System.Environment.GetFolderPath(System.Environment.SpecialFolder.LocalApplicationData);
            if(string.IsNullOrWhiteSpace(local) || !Path.IsPathRooted(local) ||
                new DriveInfo(Path.GetPathRoot(local)).DriveType!=DriveType.Fixed)
            {
                issues.Add("V49 无可用的本地临时目录，图面字形待核对。");
                return;
            }
            // 只请求当前工程图窗口的 SW 原生渲染，不能抓取桌面、切换文档或临时改变缩放。
            file=Path.Combine(local,"UPLM-visual-"+Guid.NewGuid().ToString("N")+".bmp");
            if(!model.SaveBMP(file,0,0) || !ReferenceEquals(app.IActiveDoc2,model) ||
                (drawing.GetCurrentSheet() as ISheet)?.GetName()!=name ||
                view.Transform?.ArrayData is not double[] after || !matrix.SequenceEqual(after))
            {
                issues.Add(name+" · V49 当前图面未能稳定渲染，请核对可见标注。");
                return;
            }
            using var image=new Bitmap(file);
            if((long)image.Width*image.Height>MaxPixels)
            {
                issues.Add(name+" · V49 图像超过本机检查范围，请核对标注。");
                return;
            }
            var pixels=image.LockBits(new Rectangle(0,0,image.Width,image.Height),ImageLockMode.ReadOnly,PixelFormat.Format32bppArgb);
            try
            {
                double[] At(double x,double y) => Rules.ProjectPoint(new[]{x,y,0d},matrix);
                foreach(var r in runs)
                {
                    stop.ThrowIfCancellationRequested();
                    if(!current.Contains(r.View)) continue;
                    var c=Math.Cos(r.Angle); var s=Math.Sin(r.Angle);
                    var result=Inspect(pixels,At(r.X,r.Y),At(r.X+r.W*c,r.Y+r.W*s),At(r.X-r.H*s,r.Y+r.H*c),r.Text);
                    if(result==Ink.Uncertain) { unresolved++; continue; }
                    examined++;
                    if(result==Ink.LowContrast)
                    {
                        issues.Add(name+" · "+data.ViewName(r.View)+" · LY20/21「"+Rules.FindingLabel(r.Text)+
                            "」灰度对比度偏低，请核对模板中的打印颜色及背景。");
                        continue;
                    }
                    if(result==Ink.Present) continue;
                    issues.Add(name+" · "+data.ViewName(r.View)+" · V50「"+Rules.FindingLabel(r.Text)+"」"+
                        (result==Ink.Blank?"字形区域为空":"字形可能断缺")+"，请放大核对数字、符号、小数点和偏差。");
                }
                if(unresolved>0) issues.Add(name+" · V50 有 "+unresolved+" 段文字超出当前显示范围、像素不足或背景复杂，请放大复核。");
            }
            finally { image.UnlockBits(pixels); }
        }
        catch(Exception error) when((error is not COMException native || !Rules.IsDraftDisconnect(native.ErrorCode)) &&
            error is IOException or UnauthorizedAccessException or ArgumentException or
            ExternalException or NotSupportedException or System.Security.SecurityException)
        {
            PluginDiagnosticLog.Record("图面渲染核对",error.ToString());
            issues.Add("V49 未能读取完整图面，已保留原生检查结果，请人工复核可见文字。");
        }
        finally
        {
            if(file!=null)
            {
                try { File.Delete(file); }
                catch(Exception error) when(error is IOException or UnauthorizedAccessException or System.Security.SecurityException)
                {
                    PluginDiagnosticLog.Record("图面临时文件",error.ToString());
                    issues.Add("V49 本机临时图面未清理，请检查文件占用（"+file+"）。");
                }
            }
            PluginDiagnosticLog.Record("图面渲染核对","核对 "+examined+" 段 · 待确认 "+unresolved+" 段 · "+clock.ElapsedMilliseconds+" 毫秒");
        }
    }
}
