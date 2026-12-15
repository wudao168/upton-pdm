using System;
using System.Collections.Generic;
using System.Linq;
using System.IO;
using System.Globalization;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using Rules = Upton.Pdm.SolidWorks.Drawing.DrawingAnnotationRules;

namespace Upton.Pdm.SolidWorks.Drawing;

internal sealed partial class DrawingDimensioner
{
    private (double X,double Y)[] tableHoles;
    private IView tableParent;
    private readonly List<(string View,bool Horizontal,double Offset)> plannedMain=new();
    private string tableOrientation;
    private string templateFile;
    private Func<string> tableTemplate;
    private (int Columns,int Rows,double Num,double Den) layout;
    private static void TraceTable(string message) => PluginDiagnosticLog.Record("工程图孔表",message);

    internal void PrepareHoleTemplate(ISldWorks app) => tableTemplate=() =>
    {
        var dir=app.GetExecutablePath();
        if(string.IsNullOrEmpty(dir)) return null;
        if(!Directory.Exists(dir)) dir=Path.GetDirectoryName(dir);
        return new[]{"chinese-simplified","english"}
            .Select(lang=>Path.Combine(dir,"lang",lang,"standard hole table--numbers.sldholtbt")).FirstOrDefault(File.Exists);
    };

    private bool PlanCoordinates(ViewGeometry geometry,Anchor[] holes,Anchor? datum,List<string> findings)
    {
        if(tableTemplate==null || tableHoles!=null || holes.Length<=Rules.DenseStationThreshold ||
            !Rules.NeedsHoleTable(holes.Select(h=>(h.X,h.Y)).ToArray())) return false;
        var box=geometry.Bounds.Inset(geometry.Border);
        var v=geometry.View;
        tableOrientation=v.GetOrientationName();
        templateFile=tableTemplate?.Invoke();
        layout=Rules.CoordinateLayout(holes.Length,sheetWidth,sheetHeight,
            box.Width/geometry.Scale,box.Height/geometry.Scale);
        if(templateFile==null || string.IsNullOrWhiteSpace(tableOrientation) || layout.Den<=0 ||
            !(LocationOrigin(geometry,true,datum) is Anchor x) || !(LocationOrigin(geometry,false,datum) is Anchor y) ||
            Math.Abs(x.X-box.Left)>Rules.StationTolerance*geometry.Scale ||
            Math.Abs(y.Y-box.Bottom)>Rules.StationTolerance*geometry.Scale ||
            !geometry.Lines.Any(l=>l.Aligned(true) && Rules.DatumEdge(l.Start[1],l.End[1],box.Bottom,l.Length,geometry.Scale)) ||
            !geometry.Lines.Any(l=>l.Aligned(false) && Rules.DatumEdge(l.Start[0],l.End[0],box.Left,l.Length,geometry.Scale)))
        {
            findings.Add(v.GetName2()+" · 密集孔位缺少可用模板、空间或左下实体基准，保留原定位方式，请补核孔位。");
            return false;
        }
        tableParent=v;
        geometry.LinkedLocations=true;
        var designSpans=ReadLinearSpans(v,geometry.OriginalDimensions);
        tableHoles=holes.Select(h=>((h.X-x.X)/geometry.Scale,(h.Y-y.Y)/geometry.Scale)).ToArray();
        foreach(bool horizontal in new[]{true,false})
        {
            var origin=horizontal?x:y;
            var pending=PendingStations(geometry,holes,horizontal,origin,known:designSpans);
            if (pending.Length>0 && !AddLocations(geometry,pending,origin,horizontal,tableOverview:true,findings:findings))
                findings.Add(v.GetName2()+" · "+Rules.MissingMainStations);
            // 表内孔只登记计划，重开后再核对孔号、坐标及主图，不得提前置为已定位。
            RememberStation(v,horizontal,horizontal?x.X:y.Y);
        }
        return true;
    }

    internal void CreateHoleTablePage(string source,string config,List<string> findings)
    {
        if(tableHoles==null) return;
        var timer=System.Diagnostics.Stopwatch.StartNew();
        var drawing=(IDrawingDoc)document;
        var original=(ISheet)drawing.GetCurrentSheet();
        var name=original.GetName();
        double w=0,h=0;
        int size=original.GetSize(ref w,ref h);
        var first=((double[])original.GetProperties2())[4]!=0;
        var template=original.GetTemplateName();
        string temporary=null;
        try
        {
            var path=template;
            if(!Path.IsPathRooted(path) || !File.Exists(path))
            {
                temporary=Path.Combine(Path.GetTempPath(),"UPLM-"+Guid.NewGuid().ToString("N")+".slddrt");
                if(!original.SaveFormat(temporary)) throw new DrawingToolException("无法读取当前图框，不能创建孔位坐标页。");
                path=temporary;
            }
            if(!drawing.NewSheet3(Rules.HoleSheetName,size,(int)swDwgTemplates_e.swDwgTemplateCustom,
                layout.Num,layout.Den,first,path,w,h,"")) throw new DrawingToolException("无法创建孔位坐标页。");
            var sheet=(ISheet)drawing.GetCurrentSheet();
            if(temporary!=null) sheet.SetTemplateName(template);
            var leftEdge=w*.086+Rules.CoordinateColumnPitch*layout.Columns;
            var view=drawing.CreateDrawViewFromModelView3(source,tableOrientation,(leftEdge+w*.97)*.5,h*.61,0) as IView;
            if(view==null) throw new DrawingToolException("无法创建孔位视图。");
            if(view.ReferencedConfiguration!=config) view.ReferencedConfiguration=config;
            if (sheet.GetProperties2() is not double[] props || props.Length<4 ||
                props[2]!=layout.Num || props[3]!=layout.Den) sheet.SetScale(layout.Num,layout.Den,false,false);
            view.UseSheetScale=1;
            document.EditRebuild3();
            var g=ReadGeometry(view,true,tableOnly:true);
            var holes=InteriorCircles(g,null);
            var b=g.Bounds.Inset(g.Border);
            if(!Rules.CompleteHolePairs(tableHoles,holes.Select(c=>((c.X-b.Left)/g.Scale,(c.Y-b.Bottom)/g.Scale)).ToArray()))
                throw new DrawingToolException("附页孔口与主图孔位不符，请核对视图方向和配置。");
            var bottom=g.Lines.Where(l=>l.Aligned(true) && Rules.DatumEdge(l.Start[1],l.End[1],b.Bottom,l.Length,g.Scale)).OrderByDescending(l=>l.Length).First();
            var left=g.Lines.Where(l=>l.Aligned(false) && Rules.DatumEdge(l.Start[0],l.End[0],b.Left,l.Length,g.Scale)).OrderByDescending(l=>l.Length).First();
            var mgr=(ISelectionMgr)document.SelectionManager;
            document.ClearSelection2(true);
            var data=(SelectData)mgr.CreateSelectData();
            data.View=(View)view;
            bool Pick(object entity,int mark)
            {
                data.Mark=mark;
                return ((IEntity)entity).Select4(true,data);
            }
            // 仅选两条有向边时 SOLIDWORKS 可能将正轴指向板外，导致附页坐标反号。
            var vertex=CornerDatum(g);
            bool originPicked=vertex is Anchor point && point.Entity is IVertex && Pick(point.Entity,1);
            TraceTable(originPicked ? "左下顶点定位" : "左下两条外缘定位");
            if((!originPicked && (!Pick(bottom.Entity,4) || !Pick(left.Entity,8))) || !holes.All(c=>Pick(c.Entity,2)))
                throw new DrawingToolException("孔表基准或孔边未能完整关联，请核对原生视图。");
            var selected=timer.ElapsedMilliseconds;
            var obj=view.InsertHoleTable3(false,w*.086,h*.88,1,"1",templateFile,
                (int)swHoleTableTagOrder_e.swHoleTableTagOrder_XY,(int)swHoleTableTagStyle_e.swHoleTable_NumericTags,null);
            if(obj is not ITableAnnotation table || obj is not IHoleTableAnnotation ht)
                throw new DrawingToolException("无法建立原生孔表，请核对孔表模板。");
            var inserted=timer.ElapsedMilliseconds;
            var native=(IHoleTable)ht.HoleTable;
            if(native.DatumOrigin is IDatumOrigin axes && axes.GetAxisPoints2() is double[] tips &&
                Rules.PositiveTableAxes(tips) is double[] corrected)
            {
                bool applied=axes.SetAxisPoints(corrected);
                TraceTable("校准孔表箭头 "+applied+" · "+string.Join(",",tips)+" → "+string.Join(",",corrected));
            }
            var annotation=table.GetAnnotation();
            var visible=annotation.Visible;
            annotation.Visible=(int)swAnnotationVisibilityState_e.swAnnotationHidden;
            try
            {
                native.SetHoleLocationPrecision(false,Rules.CoordinateDigits);
                table.set_ColumnHidden(3,true);
                var style=table.GetTextFormat();
                style.CharHeight=.0025;
                table.SetTextFormat(false,style);
                for(int col=0;col<3;col++) table.SetColumnWidth(col,col==0?.010:.0155,0);
                int rows=table.RowCount;
                if(table.GetRowHeight(1)*layout.Rows>h-.065)
                    for(int i=1;i<rows;i++) table.SetRowHeight(i,Rules.CoordinateRowHeight,0);
            }
            finally {annotation.Visible=visible;}
            if(layout.Columns>1) table.HorizontalAutoSplit(layout.Rows,1,(int)swBOMControlSplitDirection_e.swBOMControlSplitRight);
            var cursor=w*.086;
            foreach(var t in Pieces(native))
            {
                t.GetAnnotation().SetPosition2(cursor,h*.92,0);
                cursor+=Math.Max(Rules.CoordinateColumnPitch,TableWidth(t)+.002);
            }
            ClearTagRims(g,holes,table,findings);
            TraceTable($"投影和选孔 {selected} 毫秒 · 建表 {inserted-selected} 毫秒 · 排版孔表 {timer.ElapsedMilliseconds-inserted} 毫秒");
        }
        finally
        {
            document.ClearSelection2(true);
            if(temporary!=null)
            {
                try { File.Delete(temporary); }
                catch(IOException) { TraceTable("临时图框稍后清理。"); }
            }
            if(!drawing.ActivateSheet(name)) throw new DrawingToolException("无法返回首张图页，请检查模板。");
        }
    }

    // 原生孔表按最小孔径放孔号。沉孔和密集相邻孔还要给最外层孔口留空。
    private static void ClearTagRims(ViewGeometry view,Anchor[] holes,ITableAnnotation table,List<string> findings)
    {
        var box=view.Bounds.Inset(view.Border);
        var rings=holes.Select(h=>(h.X,h.Y,R:view.Circles.Where(c=>SameCenter(c,h)).Max(c=>c.Diameter)*view.Scale*.5)).ToArray();
        var tags=new Dictionary<string,(double X,double Y,double R)>();
        int rows=table.RowCount;
        for(int row=1;row<rows;row++)
        {
            if(!ReadXY(table,row,out var x,out var y)) continue;
            var rim=rings.FirstOrDefault(c=>Math.Abs((c.X-box.Left)/view.Scale-x)<=Rules.StationTolerance &&
                Math.Abs((c.Y-box.Bottom)/view.Scale-y)<=Rules.StationTolerance);
            if(rim.R>0) tags[table.get_DisplayedText2(row,0,false)]=rim;
        }
        var items=new List<(IAnnotation Tag,DrawingBounds Text,double X,double Y,double R)>();
        foreach(var note in (view.View.GetNotes() as object[] ?? Array.Empty<object>()).OfType<INote>())
        {
            var key=note.GetText().Trim();
            if(!tags.TryGetValue(key,out var h) || note.GetAnnotation() is not IAnnotation tag ||
                tag.GetPosition() is not double[] p) continue;
            items.Add((tag,new DrawingBounds(p[0],p[1]-.0035,p[0]+.0018*key.Length,p[1]),h.X,h.Y,h.R));
        }
        var areas=items.Select(i=>i.Text).ToArray();
        int moved=0;
        for(int i=0;i<items.Count;i++)
        {
            var item=items[i];
            bool Free(DrawingBounds zone) => box.Contains(zone,0) &&
                !areas.Where((_,j)=>j!=i).Any(z=>z.Intersects(zone,0)) &&
                !rings.Any(r=>Rules.TagTouchesRim(zone.Left,zone.Bottom,zone.Right,zone.Top,r.X,r.Y,r.R));
            if(Free(item.Text)) continue;
            var w=item.Text.Width;
            var h=item.Text.Height;
            var space=item.R+.001;
            var options=new[]{(item.X+space,item.Y+h*.5),(item.X-space-w,item.Y+h*.5),
                (item.X-w*.5,item.Y+space+h),(item.X-w*.5,item.Y-space)};
            foreach(var (x,y) in options)
            {
                var area=new DrawingBounds(x,y-h,x+w,y);
                if(!Free(area)) continue;
                if(item.Tag.SetPosition2(x,y,0)) { areas[i]=area; moved++; }
                break;
            }
        }
        TraceTable($"孔号 {items.Count} · 避让孔边 {moved}");
    }

    private static bool ReadXY(ITableAnnotation table,int row,out double x,out double y)
    {
        bool Parse(int col,out double value) => double.TryParse(table.get_DisplayedText2(row,col,false)?.Replace(',','.'),
            NumberStyles.Float,CultureInfo.InvariantCulture,out value);
        var valid=Parse(1,out x) & Parse(2,out y);
        x*=.001;
        y*=.001;
        return valid;
    }

    private static double TableWidth(ITableAnnotation t) => t.GetColumnWidth(0)+t.GetColumnWidth(1)+t.GetColumnWidth(2);

    private static ITableAnnotation[] Pieces(IHoleTable native) =>
        (native.GetTableAnnotations() as object[] ?? Array.Empty<object>()).OfType<ITableAnnotation>().ToArray();

    private bool ReviewTable(IView view,IHoleTable native,(double X,double Y)[] expected,List<string> findings)
    {
        var result=new List<(double,double)>();
        var seen=new HashSet<string>();
        var parts=Pieces(native);
        if(parts.Length==0 || !native.HoleTagsVisible || view.GetNoteCount()<expected.Length) return false;
        var table=parts[0];
        var ranges=new List<(int,int)>();
        var boxes=new List<DrawingBounds>();
        var body=DrawingBounds.Projection(view,viewBorder);
        var rows=table.RowCount;
        // 各分栏共享同一逻辑表，只读取一次数据。逐段检查纸面范围。
        var heights=new double[rows+1];
        for(int i=0;i<rows;i++)
        {
            heights[i+1]=heights[i]+table.GetRowHeight(i);
            if(i==0) continue;
            var tag=table.get_DisplayedText2(i,0,false);
            if(string.IsNullOrWhiteSpace(tag) || !seen.Add(tag) ||
                !ReadXY(table,i,out var x,out var y)) return false;
            result.Add((x,y));
        }
        var numbered=(view.GetNotes() as object[] ?? Array.Empty<object>()).OfType<INote>()
            .Where(n=>n.GetAnnotation() is IAnnotation a && a.Visible!=(int)swAnnotationVisibilityState_e.swAnnotationHidden)
            .Select(n=>n.GetText().Trim()).Where(tag=>seen.Contains(tag)).ToArray();
        if(numbered.Length!=seen.Count || !seen.SetEquals(numbered)) return false;
        foreach(var t in parts)
        {
            int order=0,count=0,start=0,end=0;
            if(parts.Length>1) t.GetSplitInformation(ref order,ref count,ref start,ref end);
            else end=rows-1;
            if(start<0 || end<start || end>=rows || t.GetAnnotation() is not IAnnotation a ||
                a.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden || a.GetPosition() is not double[] pos ||
                t.get_ColumnHidden(0) || t.get_ColumnHidden(1) || t.get_ColumnHidden(2)) return false;
            var height=heights[end+1]-heights[Math.Max(start,1)]+heights[1];
            var width=TableWidth(t);
            var area=new DrawingBounds(pos[0],pos[1]-height,pos[0]+width,pos[1]);
            TraceTable($"行 {start}..{end} 范围 {area.Left:F4},{area.Bottom:F4},{area.Right:F4},{area.Top:F4}");
            if(!page.Contains(area,0) || body.Intersects(area,0) || title.Valid && title.Intersects(area,0) ||
                boxes.Any(box=>box.Intersects(area,0))) findings.Add("孔位坐标 · 表格与图框、视图或其他分栏冲突，请调整表格位置。");
            boxes.Add(area);
            ranges.Add((start,end));
        }
        bool ok=Rules.CoversRows(expected.Length,ranges.ToArray()) && Rules.CompleteHolePairs(expected,result.ToArray());
        TraceTable($"坐标 {expected.Length}/{result.Count} 成对核对 {ok} 标签 {native.HoleTagsVisible} 分栏 {parts.Length} 比例 {view.ScaleDecimal}");
        if(!ok)
        {
            // 只用本次读取的坐标定位偏差，严禁放宽验证或自动平移表格数据。
            string FormatRows(IEnumerable<(double X,double Y)> points) =>
                string.Join(" | ",points.OrderBy(p=>p.X).ThenBy(p=>p.Y)
                    .Select(p=>FormattableString.Invariant($"{p.X*1000:F5},{p.Y*1000:F5}")));
            TraceTable("主图坐标 "+FormatRows(expected));
            TraceTable("回读坐标 "+FormatRows(result));
        }
        return ok;
    }

    // 同批只读核对只复用相同模型、配置、方向的主图投影。未能核实则回到附页独立读取。
    private bool VerifiedTableFor(ViewGeometry main,Anchor[] holes,List<string> findings)
    {
        if(holes.Length<=Rules.DenseStationThreshold || audit.Pages.Length<2) return false;
        var pageViews=audit.Pages.FirstOrDefault(p=>p.Length==2 && (p[0] as IView)?.GetName2()==Rules.HoleSheetName);
        if(pageViews?[1] is not IView v || v==main.View || main.Scale<=0 ||
            string.IsNullOrWhiteSpace(main.View.GetReferencedModelName()) ||
            !string.Equals(v.GetReferencedModelName(),main.View.GetReferencedModelName(),StringComparison.OrdinalIgnoreCase) ||
            v.ReferencedConfiguration!=main.View.ReferencedConfiguration ||
            string.IsNullOrEmpty(v.GetOrientationName()) || v.GetOrientationName()!=main.View.GetOrientationName() ||
            Math.Abs(v.Angle-main.View.Angle)>Rules.StationTolerance) return false;
        var b=main.Bounds.Inset(main.Border);
        var pairs=holes.Select(h=>((h.X-b.Left)/main.Scale,(h.Y-b.Bottom)/main.Scale)).ToArray();
        if(audit.VerifiedCoordinates==v && audit.CheckedPairs!=null)
            return Rules.CompleteHolePairs(audit.CheckedPairs,pairs);
        if(!CheckTable(v,findings,pairs)) return false;
        audit.VerifiedCoordinates=v;
        audit.CheckedPairs=pairs;
        return true;
    }

    internal bool CheckTable(IView view,List<string> findings,(double X,double Y)[] expected=null)
    {
        var origin=view.GetFirstDatumOrigin();
        if(origin?.Table is not IHoleTable table) return false;
        if(expected==null)
        {
            var g=ReadGeometry(view,true,tableOnly:true);
            var b=g.Bounds.Inset(g.Border);
            expected=InteriorCircles(g,null).Select(h=>((h.X-b.Left)/g.Scale,(h.Y-b.Bottom)/g.Scale)).ToArray();
        }
        return ReviewTable(view,table,expected,findings);
    }

    internal bool VerifySavedTable(DrawingReadback saved,List<string> findings)
    {
        if(tableHoles==null) return true;
        var pageViews=saved.Pages.FirstOrDefault(p=>(p.FirstOrDefault() as IView)?.GetName2()==Rules.HoleSheetName);
        if(pageViews?.Length!=2 || pageViews[1] is not IView v || !CheckTable(v,findings,tableHoles))
            return false;
        saved.VerifiedCoordinates=v;
        saved.CheckedPairs=tableHoles;
        saved.MainPlan.AddRange(plannedMain);
        return true;
    }
}