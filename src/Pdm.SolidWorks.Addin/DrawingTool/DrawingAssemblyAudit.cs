using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace Upton.Pdm.SolidWorks.Drawing;

// R14/R15 只读审核。按图页的原生对象读取，禁止改序号、回写明细表或补设焊接工艺值。
internal static partial class DrawingAssemblyAudit
{
    private static IEnumerable<T> Items<T>(object value) => (value as object[] ?? Array.Empty<object>()).OfType<T>();

    internal static void Check(IView[] views, string page, double width, double height, List<string> findings)
    {
        var tables = new List<ITableAnnotation>();
        foreach (var view in views)
        {
            try { tables.AddRange(Items<ITableAnnotation>(view.GetTableAnnotations()).Where(table => table is IBomTableAnnotation)); }
            catch (COMException) { findings.Add(page + " · R14 表格引用未能完整读取。"); }
        }
        var rowCache = new Dictionary<(IBomFeature Bom, string Config), Dictionary<string,List<IComponent2>>>();
        var numbers = new Dictionary<(IBomFeature Bom, string Config),Dictionary<string,int>>();
        var instructions = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var view in views)
        {
            var label = page + " · " + view.GetName2();
            try
            {
                var notes = Items<INote>(view.GetNotes()).ToArray();
                CheckWelds(view, notes, width, height, label, instructions, findings);
                if (view.ReferencedDocument is IAssemblyDoc || notes.Any(n => n.IsBomBalloon()) || string.Equals(Path.GetExtension(view.GetReferencedModelName()), ".sldasm", StringComparison.OrdinalIgnoreCase))
                {
                    var balloons=VisibleBalloons(notes).ToArray();
                    CheckAssembly(view, tables, balloons, label, rowCache, numbers, findings);
                    if(balloons.Length>0) CheckPerimeter(view,balloons,label,findings);
                }
            }
            catch (COMException error)
            {
                PluginDiagnosticLog.Record("工程图装配与焊缝核对", label + " · " + error);
                findings.Add(label + " · 组件或焊缝的原生关联未能完整读取，请复核。");
            }
        }
        // AS28 按表及配置反查，跨视图保留一次。不同装配体中的相同数字不能相互抵扣。
        foreach(var entry in rowCache)
        {
            if(!numbers.TryGetValue(entry.Key,out var ids)) continue;
            foreach(var pair in entry.Value)
            {
                if(!ids.TryGetValue(pair.Key,out int count)) findings.Add(page+" · AS28 材料明细表序号「"+pair.Key+"」未找到已核实组件引用的可见气泡。");
                else if(count>1) findings.Add(page+" · AS22 序号「"+pair.Key+"」多次出现，请核对代表组件及可读性。");
            }
        }
    }


    internal static string ItemNumber(INote n)
    {
        foreach(bool upper in new[]{true,false})
            if(n.GetBomBalloonTextStyle(upper)==(int)swBalloonTextContent_e.swBalloonTextItemNumber)
                return n.GetBomBalloonText(upper)?.Trim()??"";
        return "";
    }

    private static IComponent2 Target(IEntity e,IView view)=>
        e.GetDrawingComponent((View)view)?.Component ?? e.GetComponent() as Component2;

    private static bool SameInstance(IComponent2 a,IComponent2 b)=>a!=null && b!=null &&
        (ReferenceEquals(a,b) || string.Equals(a.Name2,b.Name2,StringComparison.OrdinalIgnoreCase) &&
        !string.IsNullOrEmpty(b.GetPathName()) && DrawingEngine.SamePath(a.GetPathName(),b.GetPathName()) &&
        a.ReferencedConfiguration==b.ReferencedConfiguration);

    private static bool DirectConcentric(IComponent2 bolt,IComponent2 other)
    {
        foreach(var mate in Items<IMate2>(bolt.GetMates()))
        {
            if(mate.Type!=(int)swMateType_e.swMateCONCENTRIC || mate.GetMateEntityCount()!=2) continue;
            var a=mate.MateEntity(0)?.ReferenceComponent;
            var b=mate.MateEntity(1)?.ReferenceComponent;
            if(SameInstance(a,bolt) && SameInstance(b,other) || SameInstance(b,bolt) && SameInstance(a,other)) return true;
        }
        return false;
    }

    // AS23 只在本次自动生成的气泡内组合。仅有文件名或位置接近不能证明同轴。
    internal static void GroupFasteners(IModelDoc2 doc,IView v,List<string> findings)
    {
        var candidates=new List<(INote Note,IAnnotation A,IEntity Entity,IComponent2 Part,string Item,string Role)>();
        foreach(var note in Items<INote>(v.GetNotes()).Where(n=>n.IsBomBalloon() && !n.IsStackedBalloon()))
        {
            string id=ItemNumber(note);
            if(id.Length==0 || note.GetAnnotation() is not IAnnotation a || a.IsDangling()) continue;
            var refs=Items<IEntity>(a.GetAttachedEntities3()).ToArray();
            if(refs.Length!=1 || Target(refs[0],v) is not IComponent2 part || part.GetModelDoc2() is not IModelDoc2 model) continue;
            var name="";
            foreach(var scope in new[]{part.ReferencedConfiguration,""})
            {
                var manager=model.Extension.CustomPropertyManager[scope];
                if(manager==null) continue;
                manager.Get4("物料名称",true,out var raw,out var value);
                name=string.IsNullOrWhiteSpace(value)?raw??"":value;
                if(name.Length>0) break;
            }
            var role=Regex.Match(name,"螺栓|螺母|垫圈").Value;
            if(role.Length!=0) candidates.Add((note,a,refs[0],part,id,role));
        }
        var bolts=candidates.Where(c=>c.Role=="螺栓").ToArray();
        foreach(var bolt in bolts)
        {
            var group=candidates.Where(c=>c.Role!="螺栓" && c.Item!=bolt.Item && DirectConcentric(bolt.Part,c.Part) &&
                bolts.Count(b=>DirectConcentric(b.Part,c.Part))==1).ToArray();
            if(group.Length==0 || group.GroupBy(c=>c.Item).Any(g=>g.Count()!=1)) continue;
            var opt=doc.Extension.CreateStackedBalloonOptions();
            if(opt==null) continue;
            opt.UpperTextContent=(int)swBalloonTextContent_e.swBalloonTextItemNumber;
            doc.ClearSelection2(true);
            try
            {
                bolt.Note.MakeStackedBalloon(opt);
                if(!bolt.Note.IsStackedBalloonMaster() || bolt.Note.GetBalloonStack() is not IBalloonStack stack ||
                    ItemNumber(bolt.Note)!=bolt.Item)
                { findings.Add("AS23 组合序号未能核实，保留紧固件原序号，请复核。"); continue; }
                foreach(var item in group.OrderBy(c=>c.Role=="螺母"))
                {
                    doc.ClearSelection2(true);
                    if(!v.SelectEntity(item.Entity,false)) continue;
                    var added=stack.AddTo((int)swBalloonTextContent_e.swBalloonTextItemNumber,"",
                        item.Note.GetBomBalloonTextStyle(false),item.Note.GetBomBalloonText(false)??"");
                    if(added==null) continue;
                    if(ItemNumber(added)!=item.Item || added.GetAnnotation() is not IAnnotation linked || linked.IsDangling() ||
                        !Items<IEntity>(linked.GetAttachedEntities3()).Any(e=>SameInstance(Target(e,v),item.Part)))
                        throw new DrawingToolException("紧固件组合序号未能核实组件关联，未提交本件。");
                    item.A.Visible=(int)swAnnotationVisibilityState_e.swAnnotationHidden;
                }
            }
            finally { doc.ClearSelection2(true); }
        }
    }

    private static IEnumerable<INote> VisibleBalloons(IEnumerable<INote> notes)
    {
        var seen=new HashSet<INote>();
        foreach(var n in notes.Where(n=>n.IsBomBalloon()))
        {
            if(n.GetAnnotation() is not IAnnotation a || a.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden) continue;
            if(seen.Add(n)) yield return n;
            if(n.IsStackedBalloonMaster() && n.GetBalloonStack() is IBalloonStack stack)
                foreach(var child in Items<INote>(stack.Stack))
                    if(seen.Add(child)) yield return child;
        }
    }
    private static void CheckAssembly(IView view, List<ITableAnnotation> tables, INote[] balloons, string label,
        Dictionary<(IBomFeature Bom, string Config), Dictionary<string,List<IComponent2>>> rowCache,
        Dictionary<(IBomFeature Bom, string Config),Dictionary<string,int>> numbers, List<string> findings)
    {
        var config = view.ReferencedConfiguration;
        var reference = view.GetReferencedModelName();
        var linked = view.GetKeepLinkedToBOM() ? view.GetKeepLinkedToBOMName() : "";
        var candidates = tables.Where(table =>
        {
            var bom = ((IBomTableAnnotation)table).BomFeature;
            if (bom == null) return false;
            if (!string.IsNullOrEmpty(linked) && !string.Equals(linked, bom.Name, StringComparison.OrdinalIgnoreCase)) return false;
            var model = bom.GetReferencedModelName();
            return !string.IsNullOrEmpty(model) && Path.IsPathRooted(model) && Path.IsPathRooted(reference) &&
                DrawingEngine.SamePath(model, reference);
        }).ToArray();
        if (candidates.Select(table => ((IBomTableAnnotation)table).BomFeature.Name).Distinct().Count() != 1)
        {
            if (balloons.Length > 0 || tables.Count > 0) findings.Add(label + " · R14 无法唯一关联图上明细表，请核对引用及配置。");
            return;
        }
        var key = ((IBomFeature)((IBomTableAnnotation)candidates[0]).BomFeature, config);
        if (!rowCache.TryGetValue(key, out var rows))
        {
            rows = ReadRows(candidates, config, label, findings);
            rowCache.Add(key, rows);
        }
        if(!numbers.TryGetValue(key,out var ids))
            numbers.Add(key,ids=new Dictionary<string,int>(StringComparer.OrdinalIgnoreCase));
        CheckBalloons(view, balloons, rows, ids, label, findings);
    }

    private static Dictionary<string,List<IComponent2>> ReadRows(ITableAnnotation[] candidates, string config,
        string label, List<string> findings)
    {
        var rows = new Dictionary<string,List<IComponent2>>(StringComparer.OrdinalIgnoreCase);
        foreach (var table in candidates)
        {
            var bom = (IBomTableAnnotation)table;
            object visible = null;
            var configs = bom.BomFeature.GetConfigurations(true, ref visible) as string[] ?? Array.Empty<string>();
            if (!configs.Contains(config, StringComparer.OrdinalIgnoreCase) &&
                !string.Equals(config, bom.BomFeature.Configuration, StringComparison.OrdinalIgnoreCase))
            { findings.Add(label + " · R14 明细表配置与视图引用需复核。"); continue; }
            var topOnly = bom.BomFeature.TableType == (int)swBomType_e.swBomType_TopLevelOnly;
            var axis = topOnly ? config : "";
            if (table.TotalColumnCount != table.ColumnCount || table.TotalRowCount != table.RowCount)
            {
                findings.Add(label + " · R14 明细表含隐藏行列，请按原表核对序号和配置数量。");
                continue;
            }
            var qtyColumns = new List<int>();
            int itemColumn = -1;
            for (int c = 0; c < table.ColumnCount; c++)
            {
                var columnType = (swTableColumnTypes_e)table.GetColumnType(c);
                if (columnType == swTableColumnTypes_e.swBomTableColumnType_ItemNumber) itemColumn = c;
                if (columnType == swTableColumnTypes_e.swBomTableColumnType_Quantity && (!topOnly || configs.Length == 1 ||
                    string.Equals(table.GetColumnTitle2(c,false), config, StringComparison.OrdinalIgnoreCase))) qtyColumns.Add(c);
            }
            if (qtyColumns.Count != 1) findings.Add(label + " · R14 请核对当前配置对应的明细表数量列。");
            for (var row = 0; row < table.RowCount; row++)
            {
                if (table.RowHidden[row]) continue;
                var count = bom.GetComponentsCount2(row, axis, out var item, out _);
                if (string.IsNullOrWhiteSpace(item)) continue;
                if (count <= 0) { findings.Add(label + " · R14 序号 " + item + " 的组件引用待复核。"); continue; }
                var members = Items<IComponent2>(bom.GetComponents2(row, axis)).ToList();
                if (!rows.TryGetValue(item, out var previous)) rows.Add(item, members);
                else previous.AddRange(members);
                if (members.Count != count) findings.Add(label + " · R14 序号 " + item + " 的实际实例未完整读取。");
                if (itemColumn >= 0 && table.DisplayedText2[row,itemColumn,false]?.Trim() != item.Trim())
                    findings.Add(label + " · R14 明细表显示序号与原生组件行号「" + item + "」不同，请核对。");
                if (qtyColumns.Count == 1 &&
                    int.TryParse(table.DisplayedText2[row,qtyColumns[0],false], out var shown) && shown != count)
                    findings.Add(label + " · R14 序号 " + item + " 的显示数量与实例数不同，请核对计量单位和数量覆盖。");
            }
        }
        return rows;
    }

    private static void CheckBalloons(IView view, INote[] balloons, Dictionary<string,List<IComponent2>> rows, Dictionary<string,int> ids,
        string label, List<string> findings)
    {
        foreach (var balloon in balloons)
        {
            var upper = balloon.GetBomBalloonTextStyle(true);
            var lower = balloon.GetBomBalloonTextStyle(false);
            var item = upper == (int)swBalloonTextContent_e.swBalloonTextItemNumber
                ? balloon.GetBomBalloonText(true) : lower == (int)swBalloonTextContent_e.swBalloonTextItemNumber
                ? balloon.GetBomBalloonText(false) : null;
            if (item == null) continue;
            var attached = Items<IEntity>((balloon.GetAnnotation() as IAnnotation)?.GetAttachedEntities3())
                .Select(e => e.GetDrawingComponent((View)view)?.Component ?? e.GetComponent() as Component2).OfType<IComponent2>().ToArray();
            if (!rows.TryGetValue(item.Trim(), out var members) || attached.Length == 0 ||
                !attached.Any(c => members.Any(m => ReferenceEquals(c,m) ||
                    string.Equals(c.Name2,m.Name2,StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(c.GetPathName()) && !string.IsNullOrEmpty(m.GetPathName()) &&
                    DrawingEngine.SamePath(c.GetPathName(),m.GetPathName()) && c.ReferencedConfiguration == m.ReferencedConfiguration)))
            {
                findings.Add(label + " · R14 序号「" + item + "」与明细表组件的关联待核对。");
                continue;
            }
            ids.TryGetValue(item.Trim(),out var count);
            ids[item.Trim()]=count+1;
            if (upper == (int)swBalloonTextContent_e.swBalloonTextQuantity || lower == (int)swBalloonTextContent_e.swBalloonTextQuantity)
            {
                var quantity = balloon.GetBomBalloonText(upper == (int)swBalloonTextContent_e.swBalloonTextQuantity);
                if (!int.TryParse(quantity, out var shown) || shown != members.Count)
                    findings.Add(label + " · R14 序号「" + item + "」的气泡数量与明细表实例需复核。");
            }
        }
    }

    private static void CheckWelds(IView view, INote[] notes, double width, double height, string label,
        Dictionary<string, string> instructions, List<string> findings)
    {
        var welds = new Dictionary<(object Joint, bool Above), string>();
        foreach (var weld in Items<IWeldSymbol>(view.GetWeldSymbols()))
        {
            if (weld.GetAnnotation() is not IAnnotation a || a.Visible == (int)swAnnotationVisibilityState_e.swAnnotationHidden) continue;
            var attached = Items<object>(a.GetAttachedEntities3()).ToArray();
            if (attached.Length == 0 || a.IsDangling())
            { findings.Add(label + " · R15 焊缝符号的接头及箭头位置待核对。"); continue; }
            foreach (var above in new[] { true, false })
            {
                var type = weld.GetText((int)(above ? swWeldSymbolTextTypes_e.swWeldSymbolTextAbove : swWeldSymbolTextTypes_e.swWeldSymbolTextBelow));
                var size = weld.GetText((int)(above ? swWeldSymbolTextTypes_e.swWeldLeftTextAbove : swWeldSymbolTextTypes_e.swWeldLeftTextBelow));
                var length = weld.GetText((int)(above ? swWeldSymbolTextTypes_e.swWeldRightTextAbove : swWeldSymbolTextTypes_e.swWeldRightTextBelow));
                if (string.IsNullOrWhiteSpace(type + size + length)) continue;
                var instruction = string.Join("|",type,size,length);
                foreach (var joint in attached)
                {
                    var key = (joint,above);
                    if (welds.TryGetValue(key,out var previous) && previous != instruction)
                        findings.Add(label + " · R15 同一接头同侧有不同焊接标注，请核对设计要求。");
                    welds[key] = instruction;
                }
            }
        }
        foreach (var note in notes)
        {
            var text = note.GetText() ?? "";
            if (!Regex.IsMatch(text, @"焊缝|满焊|点焊|断续焊|角焊|WELD", RegexOptions.IgnoreCase) ||
                note.GetAnnotation() is not IAnnotation a || a.Visible == (int)swAnnotationVisibilityState_e.swAnnotationHidden ||
                a.GetPosition() is not double[] p || p.Length < 2 || p[0] < 0 || p[0] > width || p[1] < 0 || p[1] > height) continue;
            foreach (Match scope in Regex.Matches(text, @"(?<zone>箱体内腔|箱体外表面|内腔|内壁|外表面|外侧|内侧)[^。；;，,\r\n]{0,20}?(?<method>断续焊|满焊|点焊|连续焊)"))
            {
                var zone = scope.Groups["zone"].Value;
                var method = scope.Groups["method"].Value;
                if (instructions.TryGetValue(zone, out var previous) && previous != method)
                    findings.Add(label + " · R15「" + zone + "」出现不同焊接要求，请复核范围及接头侧别。");
                instructions[zone] = method;
            }
            if (a.IsDangling() || a.GetAttachedEntityCount3() == 0 &&
                !Regex.IsMatch(text, @"内腔|内壁|外表面|外侧|内侧|四周|全部|所有|双面|两侧|全周|周边", RegexOptions.IgnoreCase))
                findings.Add(label + " · R15 图内焊接说明的适用部位或侧别待复核。");
        }
    }
}
