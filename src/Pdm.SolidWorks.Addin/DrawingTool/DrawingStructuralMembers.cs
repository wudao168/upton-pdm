using System;
using System.Collections.Generic;
using System.Linq;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using Rules=Upton.Pdm.SolidWorks.Drawing.DrawingAnnotationRules;

namespace Upton.Pdm.SolidWorks.Drawing;

// WM01～28 一次模型读取仅用于当前文档和配置，复开时重读。禁止调用 UpdateCutList 或改写构件。
internal sealed class DrawingStructuralMembers
{
    internal readonly Dictionary<string,int> Rows=new(StringComparer.OrdinalIgnoreCase);
    internal string Configuration,Section="",Designation="";
    internal bool Weldment,Valid,HasWelds,HasMembers,VerifiedSection;
    internal int Bodies;
    internal bool NeedsTable=>Weldment && Bodies>1;
    internal bool SingleStock=>Bodies==1 && !HasWelds && (HasMembers || Section.Length!=0);
    internal bool Tube=>Section is "圆管" or "矩形管" or "方管";


    private static string Property(ICustomPropertyManager properties,params string[] keys)
    {
        if(properties==null) return "";
        foreach(var key in keys)
        {
            properties.Get4(key,true,out var raw,out var resolved);
            var value=(string.IsNullOrWhiteSpace(resolved)?raw:resolved)?.Trim();
            if(!string.IsNullOrEmpty(value) && value.IndexOf('$')<0 && value.IndexOf('@')<0) return value;
        }
        return "";
    }

    private static string Classify(string text)
    {
        foreach(var item in new[]{("铝型材","铝型材|ALUMINIUM PROFILE|ALUMINUM PROFILE"),("矩形管","矩形管|扁管|RECTANGULAR TUBE|\\bRHS\\b"),
            ("方管","方管|方通|方形管|SQUARE TUBE|\\bSHS\\b"),("圆管","圆管|钢管|ROUND TUBE|\\bCHS\\b|\\bPIPE\\b"),
            ("角钢","角钢|ANGLE IRON|ANGLE BAR"),("槽钢","槽钢|CHANNEL"),("工字钢","工字钢|H型钢|I-BEAM|H-BEAM")})
            if(Regex.IsMatch(text,item.Item2,RegexOptions.IgnoreCase)) return item.Item1;
        return "";
    }

    internal static DrawingStructuralMembers Read(IModelDoc2 model,string cfg,List<string> findings)
    {
        if(model is not IPartDoc part || !string.Equals(model.ConfigurationManager.ActiveConfiguration?.Name,cfg,
            StringComparison.OrdinalIgnoreCase)) return null;
        try
        {
            var result=new DrawingStructuralMembers { Configuration=cfg,Weldment=part.IsWeldment() };
            var local=model.Extension.CustomPropertyManager[cfg];
            var common=model.Extension.CustomPropertyManager[""];
            string Pick(params string[] keys)
            {
                var value=Property(local,keys);
                return value.Length!=0?value:Property(common,keys);
            }
            result.Designation=Pick("型材规格","规格型号","型号","规格");
            result.Section=Classify(Pick("物料名称","零件名称","名称")+" "+result.Designation);
            if(!result.Weldment && result.Section.Length==0) return null;
            var bodies=(part.GetBodies2((int)swBodyType_e.swSolidBody,false) as object[]??Array.Empty<object>()).OfType<IBody2>().ToArray();
            result.Bodies=bodies.Length;
            if(!result.Weldment) return result;
            var owners=new HashSet<IBody2>();
            var unique=bodies.Length>0;
            var features=(model.FeatureManager.GetFeatures(false) as object[]??Array.Empty<object>()).OfType<IFeature>();
            foreach(var f in features)
            {
                var type=f.GetTypeName2();
                if(type is "WeldMemberFeat" or "StructuralMember" or "StructureSystem") result.HasMembers=true;
                if(type is "CosmeticWeldBead" or "WeldBead" or "FilletWeld" or "WeldSymbol" or "WeldCorner")
                    result.HasWelds=true;
                if(type!="CutListFolder" || f.GetSpecificFeature2() is not IBodyFolder folder || folder.GetBodyCount()==0) continue;
                if(f.ExcludeFromCutList) { unique=false; continue; }
                var members=(folder.GetBodies() as object[]??Array.Empty<object>()).OfType<IBody2>().ToArray();
                if(members.Length!=folder.GetBodyCount() || string.IsNullOrWhiteSpace(f.Name) || result.Rows.ContainsKey(f.Name))
                { unique=false; continue; }
                foreach(var body in members) if(!owners.Add(body)) unique=false;
                result.Rows.Add(f.Name,members.Length);
                if(folder.GetCutListType()==(int)swCutListType_e.swWeldmentCutlist) result.HasMembers=true;
                if(bodies.Length==1)
                {
                    var spec=Property(f.CustomPropertyManager,"型材规格","规格","DESCRIPTION","描述","型号");
                    if(spec.Length>0)
                    {
                        result.Designation=spec;
                        result.Section=Classify(spec+" "+result.Section);
                    }
                }
            }
            result.Valid=unique && owners.SetEquals(bodies) && result.Rows.Count>0;
            return result;
        }
        catch(COMException e) when(!Rules.IsDraftDisconnect(e.ErrorCode))
        {
            PluginDiagnosticLog.Record("型材及焊件读取",e.ToString());
            findings.Add("WM01 构件或切割清单读取不完整，请核对实体、规格及实际配置。");
            return null;
        }
    }

    internal static ITableAnnotation[] Tables(IEnumerable<IView> views)=>views.Where(v=>v!=null)
        .SelectMany(v=>(v.GetTableAnnotations() as object[]??Array.Empty<object>()).OfType<ITableAnnotation>())
        .Where(t=>t is IWeldmentCutListAnnotation).Distinct().ToArray();

    internal bool? CheckTable(ITableAnnotation table)
    {
        if(!Valid || table is not IWeldmentCutListAnnotation weld || weld.WeldmentCutListFeature==null ||
            !string.Equals(weld.WeldmentCutListFeature.Configuration,Configuration,StringComparison.OrdinalIgnoreCase) ||
            table.GetAnnotation() is not IAnnotation a || a.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden) return null;
        int qty=-1,name=-1;
        for(int col=0;col<table.ColumnCount;col++)
        {
            var type=(swTableColumnTypes_e)table.GetColumnType2(col,false);
            if(type==swTableColumnTypes_e.swWeldTableColumnType_Quantity) qty=col;
            if(type==swTableColumnTypes_e.swWeldTableColumnType_CutListName) name=col;
        }
        if(qty<0) return null;
        var start=table.GetHeaderStyle()==(int)swTableHeaderPosition_e.swTableHeader_Top?table.GetHeaderCount():0;
        var counts=new List<int>();
        var seen=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for(int row=start;row<start+table.RowCount-table.GetHeaderCount();row++)
        {
            if(!int.TryParse(table.DisplayedText2[row,qty,false],out var count)) return null;
            counts.Add(count);
            if(name<0) continue;
            string key=table.DisplayedText2[row,name,false]?.Trim();
            if(string.IsNullOrEmpty(key) || !Rows.TryGetValue(key,out int expected) || !seen.Add(key)) return null;
            if(expected!=count) return false;
        }
        if(!counts.OrderBy(x=>x).SequenceEqual(Rows.Values.OrderBy(x=>x))) return false;
        return name>=0 || Rows.Count==1?true:null;
    }
}

internal sealed partial class DrawingEngine
{
    // T09/SW29 配套表跟随本次实际使用的企业模板。只在该套模板内采信 SW 设置，
    // 多个目录不能各取一个后再按扫描顺序或修改日期猜选。
    private string FormalTableTemplate(string template,bool assembly=false,string parameter=null,bool holes=false)
    {
        try
        {
            var root=Rules.TemplatePackRoot(template);
            if(root==null) return null;
            var kind=holes?swUserPreferenceStringValue_e.swFileLocationsHoleTableTemplates:
                parameter!=null?swUserPreferenceStringValue_e.swFileLocationsGeneralTablesTemplate:
                assembly?swUserPreferenceStringValue_e.swFileLocationsBOMTemplates:
                swUserPreferenceStringValue_e.swFileLocationsWeldmentCutListTemplates;
            var extension=holes?".sldholtbt":parameter!=null?".sldtbt":assembly?".sldbomtbt":".sldwldtbt";
            var folders=(app.GetUserPreferenceStringValue((int)kind)??"").Split(';')
                .Select(x=>x.Trim().Trim('"')).Where(Path.IsPathRooted)
                .Select(x=>Path.GetFullPath(x).TrimEnd(Path.DirectorySeparatorChar))
                .Where(x=>string.Equals(x,root,StringComparison.OrdinalIgnoreCase) ||
                    x.StartsWith(root+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase))
                .Append(Path.Combine(root,Rules.TableDirectory)).Distinct(StringComparer.OrdinalIgnoreCase);
            var matches=folders.Where(Directory.Exists).SelectMany(dir=>Directory.EnumerateFiles(dir,"*"+extension))
                .Where(f=>!Path.GetFileName(f).StartsWith("~") && string.Equals(Path.GetExtension(f),extension,StringComparison.OrdinalIgnoreCase) &&
                    (parameter==null || Regex.IsMatch(Path.GetFileNameWithoutExtension(f),
                        "^"+Regex.Escape(parameter)+@"参数表(?:[ _-]*V?[0-9.]+)?$",RegexOptions.IgnoreCase)))
                .Distinct(StringComparer.OrdinalIgnoreCase).Take(2).ToArray();
            if(matches.Length!=1)
            {
                PluginDiagnosticLog.Record("工程图配套表",template+" · "+extension+" · 未能唯一确定 "+string.Join(" / ",matches));
                return null;
            }
            using var file=new FileStream(matches[0],FileMode.Open,FileAccess.Read,FileShare.Read);
            if(file.Length<=0) return null;
            PluginDiagnosticLog.Record("工程图配套表",template+" · "+matches[0]+" · "+file.Length+" · "+File.GetLastWriteTimeUtc(matches[0]).Ticks);
            return matches[0];
        }
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException
            or System.Security.SecurityException || ex is COMException com && !Rules.IsDraftDisconnect(com.ErrorCode))
        {
            PluginDiagnosticLog.Record("工程图配套表读取",ex.ToString());
            return null;
        }
    }

    private void AddWeldmentList(DrawingStructuralMembers info,IModelDoc2 document,IDrawingDoc drawing,IView primary,
        IView[] views,IReadOnlyList<DrawingDimensionLabel> labels,string template,DrawingBounds frame,
        DrawingBounds title,DrawingBounds[] reserved,List<string> findings)
    {
        if(info?.NeedsTable!=true || primary==null) return;
        const string warning="WM27 未能核实焊接配置、切割清单、正式模板或排版空间，请人工核对。";
        ITableAnnotation created=null;
        bool inserting=false;
        try
        {
            if(!info.Valid || !frame.Valid || primary.ReferencedDocument is not IModelDoc2 part ||
                part.GetConfigurationByName(info.Configuration) is not IConfiguration cfg ||
                cfg.Type==(int)swConfigurationType_e.swConfiguration_AsMachined ||
                !string.Equals(primary.ReferencedConfiguration,info.Configuration,StringComparison.OrdinalIgnoreCase))
            { findings.Add(warning); return; }
            if(DrawingStructuralMembers.Tables(views.Prepend(drawing.GetFirstView() as IView)).Length>0) return;
            var file=FormalTableTemplate(template);
            if(file==null) { findings.Add(warning); return; }
            var margin=Rules.FirstDimensionOffset;
            var area=frame.Inset(margin);
            var obstacles=views.Select(DrawingBounds.Read).Concat(labels.Select(l=>l.Envelope))
                .Concat(reserved).Concat(new[]{title}).Where(r=>r.Valid).Select(r=>r.Inset(-margin/2)).ToArray();
            stop.ThrowIfCancellationRequested();
            RequireHost?.Invoke(document);
            inserting=true;
            created=DrawingSheetLayout.PlaceNativeAnnotation(document,()=>primary.InsertWeldmentTable(false,area.Left,area.Top,
                (int)swBOMConfigurationAnchorType_e.swBOMConfigurationAnchor_TopLeft,info.Configuration,file),
                "焊件清单") as ITableAnnotation;
            if(created==null)
            {
                if(DrawingStructuralMembers.Tables(views.Prepend(drawing.GetFirstView() as IView)).Length!=0)
                    throw new DrawingToolException("焊件清单创建结果不明确，未提交当前草稿。");
                findings.Add(warning);
                return;
            }
            var annotation=created.GetAnnotation() as IAnnotation;
            if(annotation==null) throw new DrawingToolException("新建焊件清单失去原生关联，未提交当前草稿。");
            var check=info.CheckTable(created);
            double width=Enumerable.Range(0,created.ColumnCount).Sum(i=>created.GetColumnWidth(i));
            double height=Enumerable.Range(0,created.RowCount).Sum(i=>created.GetRowHeight(i));
            bool Clear(double x,double y)
            {
                var box=new DrawingBounds(x,y-height,x+width,y);
                return box.Valid && area.Contains(box,SheetTolerance) && !obstacles.Any(o=>o.Intersects(box,0));
            }
            if(check!=false && width>0 && height>0)
            {
                var columns=obstacles.Select(o=>o.Right).Concat(new[]{area.Right-width,area.Left,title.Right-width}).Distinct().OrderByDescending(x=>x);
                var rows=obstacles.Select(o=>o.Bottom).Concat(new[]{area.Top,title.Top+height+margin}).Distinct().OrderByDescending(y=>y).ToArray();
                foreach(var x in columns)
                foreach(var y in rows)
                {
                    if(!Clear(x,y)) continue;
                    if(!annotation.SetPosition2(x,y,0) || annotation.GetPosition() is not double[] pos || pos.Length<2 ||
                        !Clear(pos[0],pos[1])) continue;
                    if(check==null) findings.Add("WM27 已插入切割清单，构件名称与数量的逐行对应仍待核实。");
                    PluginDiagnosticLog.Record("焊件切割清单",file+" · "+info.Configuration+" · 实体 "+info.Bodies);
                    return;
                }
            }
            document.ClearSelection2(true);
            if(!annotation.Select3(false,null) || !document.Extension.DeleteSelection2(0))
                throw new DrawingToolException("切割清单数量或位置未通过核对，无法安全撤回，未提交当前草稿。");
            findings.Add(check==false?"WM27 清单数量与有效构件不符，已撤回新建清单，请核对源模型。":warning);
        }
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or ArgumentException ||
            ex is COMException com && !Rules.IsDraftDisconnect(com.ErrorCode))
        {
            PluginDiagnosticLog.Record("焊件清单",ex.ToString());
            if(inserting) throw new DrawingToolException("无法核实新建焊件清单的完整性，未提交当前草稿。");
            findings.Add(warning);
        }
        finally { if(inserting) document.ClearSelection2(true); }
    }
}

internal sealed partial class DrawingDimensioner
{
    internal DrawingStructuralMembers Stock {get;set;}

    // WM06/07 用实体全部边界检查空段。特征投影可能不可见，不能只按图面空白选择。
    private bool StockWindows(IView view,double[] matrix,double low,double high,
        IReadOnlyList<DrawingDimensionLabel> labels,List<IView> linked,bool horizontal,List<(double A,double B)> windows)
    {
        if(view.ReferencedDocument is not IPartDoc part ||
            part.GetBodies2((int)swBodyType_e.swSolidBody,false) is not object[] bodies ||
            bodies.Length!=1 || bodies[0] is not IBody2 solid || solid.GetEdges() is not object[] edges ||
            solid.GetFaces() is not object[] faces || solid.IsSheetMetal()) return false;
        var scale=view.ScaleDecimal;
        double tol=Rules.StationTolerance*scale;
        var blocks=new List<(double A,double B)>();
        int straight=0;
        foreach(var item in edges)
        {
            stop.ThrowIfCancellationRequested();
            if(item is not IEdge e || e.GetCurve() is not ICurve curve) return false;
            if(curve.IsLine())
            {
                var data=e.GetCurveParams3();
                if(data?.StartPoint is not double[] a || data.EndPoint is not double[] b ||
                    Rules.ProjectPoint(a,matrix) is not double[] p || Rules.ProjectPoint(b,matrix) is not double[] q) return false;
                double x=Math.Min(p[0],q[0]),y=Math.Max(p[0],q[0]);
                if(Math.Abs(p[1]-q[1])<=tol && Math.Abs(p[2]-q[2])<=tol && y-x>tol)
                {
                    // BR13～15 开口长槽同样保护整段。非贯长棱边和切削形成的纵边不作空段依据。
                    if(x>low+tol || y<high-tol || e.GetTwoAdjacentFaces2() is not object[] near || near.Length!=2 ||
                        near.Any(f=>f is not IFace2 side || side.GetFeature() is not IFeature owner ||
                            owner.GetTypeName2() is not ("Boss" or "BossThin" or "Extrusion" or "BaseBody" or "WeldMemberFeat")))
                        blocks.Add((x,y));
                    else { blocks.Add((x,x)); blocks.Add((y,y)); ++straight; }
                }
                else blocks.Add((x,y));
            }
            else if(curve.IsCircle() && curve.CircleParams is double[] c && c.Length>=7 &&
                Rules.ProjectPoint(new[]{c[0],c[1],c[2]},matrix) is double[] center)
            {
                var dot=matrix[0]*c[3]+matrix[3]*c[4]+matrix[6]*c[5];
                var extent=c[6]*scale*Math.Sqrt(Math.Max(0,1-dot*dot));
                blocks.Add((center[0]-extent,center[0]+extent));
            }
            else return false;
        }
        bool cylinder=false;
        foreach(var item in faces)
        {
            if(item is not IFace2 face || face.GetSurface() is not ISurface surface) return false;
            if(surface.IsPlane()) continue;
            if(!surface.IsCylinder() || surface.CylinderParams is not double[] c || c.Length<7) return false;
            if(Rules.TrueShape(matrix[0]*c[3]+matrix[3]*c[4]+matrix[6]*c[5])) cylinder=true;
        }
        if(straight<2 && !cylinder) return false;
        var gap=Math.Max(pitch.First,view.BreakLineGap);
        blocks.Add((low,low)); blocks.Add((high,high));
        foreach(var l in labels.Where(l=>linked.Contains(l.View)))
        {
            var box=l.Envelope;
            var start=horizontal?box.Left:box.Bottom;
            var finish=horizontal?box.Right:box.Top;
            // 跨段尺寸由两端引用与真实值另行核对，其他文字、引线和落点避让。
            if(finish-start<high-low-2*tol) blocks.Add((start,finish));
        }
        var cursor=low;
        foreach(var block in blocks.OrderBy(x=>x.A))
        {
            if(block.A-cursor>4*gap) windows.Add((cursor+gap,block.A-gap));
            cursor=Math.Max(cursor,block.B);
        }
        return windows.Count>0;
    }
}

internal sealed partial class DrawingDimensioner
{
    private void StructuralCoverage(IModelDoc2 model,string cfg,IView[] views,List<ViewGeometry> shapes,IView main,
        List<IDisplayDimension> all,Dictionary<IFace2,List<IDisplayDimension>> onFace,List<string> findings,string label)
    {
        var info=DrawingStructuralMembers.Read(model,cfg,findings);
        if(info==null) return;
        MemberRadii(shapes,findings);
        var report=audit.Coverage;
        void Check(string rule,bool ok)
        {
            report.Set(label+rule,ok?true:null);
            if(!ok) findings.Add(label+rule+"，请复核。");
        }
        if(info.NeedsTable)
        {
            var tables=DrawingStructuralMembers.Tables(audit.Pages.SelectMany(p=>p.OfType<IView>()))
                .Where(t=>t is IWeldmentCutListAnnotation list && list.WeldmentCutListFeature is IWeldmentCutListFeature f &&
                    string.Equals(f.Configuration,cfg,StringComparison.OrdinalIgnoreCase)).ToArray();
            Check("WM27 有效切割清单及配置",info.Valid && tables.Length==1);
            if(tables.Length==1 && info.Valid)
            {
                var verified=info.CheckTable(tables[0]);
                Check("WM27 构件行与数量",verified==true);
                if(verified==false) findings.Add(label+"WM27 切割清单与实际构件数量不一致。");
            }
            if(model.GetConfigurationByName(cfg) is IConfiguration config &&
                config.Type==(int)swConfigurationType_e.swConfiguration_AsMachined)
            {
                var controls=all.Select(d=>(D:d,Text:audit.SelectionName(d)+" "+CheckedText(d),
                    Refs:audit.Attached(audit.Annotation(d)))).ToArray();
                foreach(var stage in new[]{"焊前下料","焊接定位","焊后机加工"})
                {
                    var pattern=stage=="焊前下料"?"焊前|下料":stage=="焊接定位"?"焊接定位|组焊定位":"焊后|焊缝加工";
                    var scoped=controls.Where(c=>Regex.IsMatch(c.Text,pattern) &&
                        !double.IsNaN(audit.Value(c.D)) && !audit.Overridden(c.D)).ToArray();
                    Check("WM28 "+stage+" · 同工序原生标注及实体",scoped.Any(c=>c.Refs.Select(SolidOwner)
                        .Where(body=>body!=null).Distinct().Count()>=(stage=="焊接定位"?2:1)));
                }
            }
            var located=new HashSet<IBody2>();
            foreach(var d in all.Where(LinearOrOrdinate))
            {
                var refs=audit.Attached(audit.Annotation(d)).Select(e=>e is IEdge edge?edge.GetBody() as IBody2:
                    e is IFace2 face?face.GetBody() as IBody2:null).Where(b=>b!=null).Distinct().ToArray();
                if(refs.Length>1) located.UnionWith(refs);
            }
            Check("WM24/25 构件安装位置、方向及共同基准",located.Count==info.Bodies);
        }
        if(info.HasWelds || info.NeedsTable)
            Check("WM26 焊缝规格及接头侧别",views.Any(v=>(v.GetWeldSymbols() as object[]??Array.Empty<object>())
                .OfType<IWeldSymbol>().Any(w=>w.GetAnnotation() is IAnnotation a && !audit.Dangling(a) &&
                a.Visible!=(int)swAnnotationVisibilityState_e.swAnnotationHidden && audit.Attached(a).Length>0 &&
                new[]{swWeldSymbolTextTypes_e.swWeldSymbolTextAbove,swWeldSymbolTextTypes_e.swWeldSymbolTextBelow}
                    .Any(k=>!string.IsNullOrWhiteSpace(w.GetText((int)k))))));
        if(!info.SingleStock) return;
        var front=views.Contains(main)?main:views.FirstOrDefault(v=>v.GetBaseView()==null);
        if(front==null || front.ModelToViewTransform?.ArrayData is not double[] m ||
            !(front.ScaleDecimal>0) || !SolidExtent(front,m,0,out var l,out var r) ||
            !SolidExtent(front,m,1,out var bottom,out var top)) {Check("WM03 型材主视方向",false);return;}
        bool h=r-l>=top-bottom;
        var length=(h?r-l:top-bottom)/front.ScaleDecimal;
        var axis=Math.Abs(Rules.ViewAxis(m,h?0:1));
        var ends=shapes.Where(v=>axis>0 && v.View!=front && v.Scale>0 &&
            Math.Abs(Rules.ViewAxis(v.View.ModelToViewTransform?.ArrayData as double[],2))==axis &&
            (v.Lines.Count>=2 || v.Circles.Count>=2 || v.Arcs.Count>0)).ToArray();
        var end=ends.OrderByDescending(g=>g.Lines.Count+g.Circles.Count+g.Arcs.Count).FirstOrDefault();
        Check("WM05 截面真形和端部加工方向",end!=null && !end.HasUnverifiedCurves);
        if(!h && length>Rules.LongWorkpieceRatio*(r-l)/front.ScaleDecimal &&
            PinPlan?.WorkUp==0 && PinPlan.MountNormal==0)
            findings.Add(label+"WM04 请核对长型材是否可横放并保留加工端面。");
        if(end!=null && (info.Section.Contains("角钢") || info.Section.Contains("槽钢") || info.Section.Contains("铝型材")))
        {
            var controls=audit.Dimensions(end.View).Where(d=>Qualified(end.View,d)).ToArray();
            var spans=ReadLinearSpans(end.View,controls).ToArray();
            var box=end.Bounds.Inset(end.Border);
            Check("WM12/14 截面真实宽高和开口",box.Valid && !end.HasUnverifiedCurves &&
                new[]{true,false}.All(x=>spans.Any(s=>s.Horizontal==x &&
                    Rules.MeasuredExtremes(s.Start,s.End,x?box.Left:box.Bottom,x?box.Right:box.Top,end.Scale))));
            if(info.Designation.Length==0)
                Check("WM12 截面实际厚度",spans.Any(s=>audit.Attached(audit.Annotation(s.Dimension)).OfType<IEdge>()
                    .Distinct().Count()>=2 && s.CapturedSpan<Math.Min(box.Width,box.Height)/end.Scale));
        }
        if(info.Tube)
        {
            var probes=new Dictionary<IFace2,WallProbe>();
            var tested=new HashSet<object>();
            var pipeRims=shapes.SelectMany(o=>o.Circles.Where(o.InternalCircle)).ToArray();
            foreach(var g in shapes.Except(ends))
            foreach(var rim in g.Circles.Where(g.InternalCircle))
            {
                if(!tested.Add(rim.Entity)) continue;
                stop.ThrowIfCancellationRequested();
                var name=label+"WM19/23 "+audit.ViewName(g.View)+" · 孔口 "+tested.Count+" ";
                var linked=audit.Dimensions(g.View).Where(d=>Qualified(g.View,d) && HasHoleReference(d,rim,g)).ToArray();
                var opening=g.OpeningFor(rim);
                if(opening.Wall==null || opening.Face==null) {Check(name+"加工壁与入口面",false); continue;}
                var owner=g.Owner(opening.Wall);
                if(owner!=null && g.WizardKind(owner)?.StartsWith("swTap",StringComparison.Ordinal)==true &&
                    HoleDefinitions.Get(owner) is IWizardHoleFeatureData2 tap)
                {
                    var limit=TapWall(g,rim,tap);
                    var proof=linked.Any(d=>Rules.VerifiedThreadLabel(CheckedText(d),tap.FastenerSize,tap.ThreadDepth,limit,tap.ThreadClass));
                    Check(name+"WM21 有效螺纹与加工壁面",proof);
                    continue;
                }
                var p=Profile(g,rim);
                if(p==null || p.Reverse.HasValue) {Check(name+"WM20 孔壁分段及反向开口",false); continue;}
                if(p.End==Rules.HoleEnd.Through && p.Extent==Rules.WallExtent.Unverified) InspectWall(g,p,probes);
                var back=pipeRims
                    .Any(c=>!Equals(c.Entity,rim.Entity) && SameAxis(c.Axis,rim.Axis) &&
                        !Rules.SameOpening(c.Axis,p.ExitCircle) && !Rules.SameOpening(c.Axis,rim.Axis));
                Check(name+(back?"WM20 同轴两壁开口及终止":"WM20 单壁或贯穿依据"),
                    (p.End!=Rules.HoleEnd.Through || p.Extent!=Rules.WallExtent.Unverified) &&
                    linked.Any(d=>Rules.MatchesScopedEnd(CheckedText(d),p.End,p.Depth,p.Extent)));
            }
        }
        var totals=audit.Dimensions(front).Where(d=>Qualified(front,d) && LinearOrOrdinate(d) &&
            EquivalentValue(audit.Value(d),length)).ToArray();
        Check("WM09 主视真实总长 "+Millimetres(length),totals.Any(d=>
            audit.Kind(d)==(h?swDimensionType_e.swHorLinearDimension:swDimensionType_e.swVertLinearDimension) ||
            audit.CheckedOrdinates.ContainsKey(d)));
        if(front.IsBroken()) Check("WM06/07 断裂标记及真实总长",totals.Length>0 &&
            front.GetBreakLines() is object[] breaks && breaks.OfType<IBreakLine>().Any());
        if(info.Designation.Length>0)
            Check("WM13/14 型材规格 "+info.Designation,views.Any(v=>(v.GetNotes() as object[]??Array.Empty<object>())
                .OfType<INote>().Any(n=>(n.GetText()??"").Contains(info.Designation))));
        if(end!=null && (info.Tube || info.Section.Length==0 && RectangularWall(end,out _,out _,out _)))
        {
            var dimensions=audit.Dimensions(end.View).Where(d=>Qualified(end.View,d)).ToArray();
            if(info.Section=="圆管" && end.Circles.Count>=2)
            {
                var outer=end.Circles.OrderByDescending(c=>c.Diameter).FirstOrDefault();
                var inner=end.Circles.Where(c=>c.Diameter<outer.Diameter && SameAxis(c.Axis,outer.Axis))
                    .OrderByDescending(c=>c.Diameter).FirstOrDefault();
                Check("WM11 圆管外径",dimensions.Any(d=>audit.Kind(d)==swDimensionType_e.swDiameterDimension &&
                    EquivalentValue(audit.Value(d),outer.Diameter) && HasHoleReference(d,outer,end)));
                Check("WM11 圆管壁厚与独立内径",inner.Entity!=null && dimensions.Any(d=>LinearOrOrdinate(d) &&
                    EquivalentValue(audit.Value(d),(outer.Diameter-inner.Diameter)/2) &&
                    audit.Attached(audit.Annotation(d)).Contains(inner.Entity) && audit.Attached(audit.Annotation(d)).Contains(outer.Entity)));
            }
            else
            {
                Check("WM10 方矩管内外壁真实截厚",RectangularWall(end,out _,out _,out var t) &&
                    ReadLinearSpans(end.View,dimensions).Any(s=>EquivalentValue(audit.Value(s.Dimension),t) &&
                    audit.Attached(audit.Annotation(s.Dimension)).OfType<IEdge>().Distinct().Count()>=2));
            }
        }
        if(axis==0 || model is not IPartDoc part || part.GetBodies2((int)swBodyType_e.swSolidBody,true) is not object[] solids ||
            solids.Length!=1 || solids[0] is not IBody2 body || body.GetFaces() is not object[] faces) return;
        foreach(var face in faces.OfType<IFace2>())
        {
            var normal=face.Normal as double[];
            if(normal==null || normal.Length<3 || Math.Abs(normal[axis-1])<=1e-7 || Rules.TrueShape(normal[axis-1])) continue;
            if(face.GetBox() is not double[] bounds || bounds.Length<6) continue;
            int i=axis-1;
            if(!body.GetExtremePoint(i==0?1:0,i==1?1:0,i==2?1:0,out var x,out var y,out var z) ||
                !body.GetExtremePoint(i==0?-1:0,i==1?-1:0,i==2?-1:0,out var u,out var v,out var w)) continue;
            bool low=bounds[i]<=new[]{u,v,w}[i]+Rules.StationTolerance;
            bool high=bounds[i+3]>=new[]{x,y,z}[i]-Rules.StationTolerance;
            if(!low && !high) continue;
            onFace.TryGetValue(face,out var linked);
            Check("WM17/18 "+(low?"轴向起端":"轴向末端")+"斜切角及下料边",
                linked!=null && linked.Any(d=>audit.Kind(d)==swDimensionType_e.swAngularDimension) &&
                linked.Any(LinearOrOrdinate));
        }
    }

    // WM10 两个闭合环各取一边，四面等厚且内外壁同属同一真实端面，才可自动补截厚。
    private static bool RectangularWall(ViewGeometry end,out ProjectedEdge outer,out ProjectedEdge inner,out double thickness)
    {
        outer=inner=default;
        thickness=0;
        if(end==null || end.Scale<=0 || end.Lines.Count<8) return false;
        var lines=end.Lines.Where(e=>e.Entity is IEdge && (e.Aligned(true)||e.Aligned(false)) &&
            Math.Abs(e.Start[2]-e.End[2])<=Rules.StationTolerance*end.Scale).ToArray();
        if(lines.Length<8) return false;
        var sides=new List<(ProjectedEdge Outside,ProjectedEdge Inside,double Thickness)>();
        foreach(bool h in new[]{true,false})
        foreach(int sign in new[]{-1,1})
        {
            int k=h?1:0;
            var row=lines.Where(e=>e.Aligned(h)).OrderBy(e=>sign*e.Start[k]).ToArray();
            if(row.Length<4) return false;
            var a=row[0];
            var b=row.FirstOrDefault(e=>Math.Abs(e.Start[2]-a.Start[2])<=Rules.StationTolerance*end.Scale &&
                Math.Abs(e.Start[k]-a.Start[k])>Rules.StationTolerance*end.Scale &&
                Math.Max(Math.Min(e.Start[1-k],e.End[1-k]),Math.Min(a.Start[1-k],a.End[1-k]))<
                Math.Min(Math.Max(e.Start[1-k],e.End[1-k]),Math.Max(a.Start[1-k],a.End[1-k])));
            if(b.Entity==null) return false;
            sides.Add((a,b,Math.Abs(a.Start[k]-b.Start[k])/end.Scale));
        }
        var chosen=sides[0];
        if(sides.Any(pair=>!EquivalentValue(pair.Thickness,chosen.Thickness))) return false;
        foreach(var face in AdjacentFaces(chosen.Outside.Entity))
        {
            if(face.GetSurface() is not ISurface s || !s.IsPlane() || face.GetLoops() is not object[] loops) continue;
            var rings=loops.OfType<ILoop2>().Select(l=>(Outer:l.IsOuter(),Edges:l.GetEdges() as object[])).ToArray();
            if(!rings.Any(l=>l.Outer && l.Edges!=null && sides.All(p=>l.Edges.Contains(p.Outside.Entity))) ||
                !rings.Any(l=>!l.Outer && l.Edges!=null && sides.All(p=>l.Edges.Contains(p.Inside.Entity)))) continue;
            outer=chosen.Outside;
            inner=chosen.Inside;
            thickness=chosen.Thickness;
            return true;
        }
        return false;
    }

    // WM15 只从实际圆柱壁的生成特征判定工序，绝不按相同半径合并不同来源。
    private void MemberRadii(IEnumerable<ViewGeometry> views,List<string> findings)
    {
        var seen=new HashSet<IFace2>();
        foreach(var g in views.OrderByDescending(x=>x.Scale))
        foreach(var arc in g.Arcs)
        foreach(var face in AdjacentFaces(arc.Edge))
        {
            if(face.GetSurface() is not ISurface s || !s.IsCylinder() || s.CylinderParams is not double[] axis ||
                !SameAxis(axis,arc.Rim.Axis) || !EquivalentValue(axis[6],arc.Radius) || !seen.Add(face)) continue;
            var feature=face.GetFeature() as IFeature;
            var type=feature?.GetTypeName2();
            var key=g.View.GetName2()+" · WM15 "+feature?.Name+" R"+Millimetres(arc.Radius);
            if(type is "WeldMemberFeat" or "StructuralMember" or "WeldmentMember")
                audit?.Coverage.Set(key+" 成型圆角",true);
            else if(type is "Fillet" or "Round fillet corner" or "VariableFillet")
                CheckProfileRound(g,arc,"WM15 后加工圆角",findings);
            else if(type==null || Rules.ImportedFaceSource(type))
            {
                audit?.Coverage.Set(key+" 工序来源",null);
                findings.Add(key+" 请核对成型或后加工来源，保留原标注。");
            }
        }
    }

    private void SupplementMember(ViewGeometry[] views,ViewGeometry front,List<string> findings)
    {
        if(Stock!=null) MemberRadii(views,findings);
        if(Stock?.SingleStock!=true) return;
        foreach(var g in views)
        {
            if(g==front || !RectangularWall(g,out var a,out var b,out var thickness)) continue;
            Stock.VerifiedSection=true;
            if(!Stock.Tube && Stock.Section.Length!=0) return;
            if(views.SelectMany(v=>Dimensions(v.View)).Any(d=>LinearOrOrdinate(d) &&
                EquivalentValue(ReadValue(d),thickness) && SheetRefs(d).Length>0)) return;
            double x=g.Bounds.Left-pitch.First,y=(a.Start[1]+b.Start[1])/2;
            if(!CanPlace(x,y) || !TryCreate(g,a.Entity,b.Entity,thickness,swDimensionType_e.swVertLinearDimension,
                ()=>document.AddVerticalDimension2(x,y,0) as IDisplayDimension,accepted:d=>wallDimensions.Add(d),
                verify:d=>SheetRefs(d).Contains(a.Entity) && SheetRefs(d).Contains(b.Entity)))
                findings.Add("WM10 已确认方矩管端面，请核对内外壁的真实截厚。");
            return;
        }
    }
}
