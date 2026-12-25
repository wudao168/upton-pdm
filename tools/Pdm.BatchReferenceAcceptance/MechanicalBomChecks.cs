using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;

internal static partial class Program
{
    private static void RunMechanicalBomChecks()
    {
        Test("current-configuration exclusion must resolve one boolean", () =>
        {
            bool? Parse(object raw) => (bool?)Static("SolidWorksReferenceTreeScanner", "BomExclusionValue", raw);
            Assert(Parse(new[] { true }) == true && Parse(new[] { false }) == false
                && Parse(new object[] { (short)-1 }) == true && Parse(new[] { 0 }) == false, "incorrect exclusion flag");
            Assert(Parse(null) == null && Parse(new[] { false, true }) == null && Parse(new[] { 2 }) == null
                && Parse(Array.Empty<bool>()) == null, "ambiguous evidence accepted");
        });
        Test("exclusions belong to the occurrence and survive an immutable snapshot", () =>
        {
            var root = BomOccurrenceTree(3);
            Set(root, "IsExcludedFromBom", true);
            Set(Children(root)[0], "IsExcludedFromBom", true);
            Set(Children(root)[2], "BomExclusionPending", true);
            object Capture(object node) => Static("PdmApiClient", "CaptureArchiveSnapshot", node, null);
            var snapshot = Capture(root);
            Set(Children(root)[0], "IsExcludedFromBom", false);
            var frozen = (Dictionary<string, object>)Call(snapshot, "CreateRoot");
            var children = ((object[])frozen["children"]).Cast<Dictionary<string, object>>().ToArray();
            Assert(!(bool)frozen["isExcludedFromBom"] && children.Length == 3 && (bool)children[0]["isExcludedFromBom"]
                && !(bool)children[1]["isExcludedFromBom"] && (bool)children[2]["bomExclusionPending"]
                && (bool)Get(snapshot, "HasPendingStructureIndex"), "occurrence evidence changed");
            Assert(!(bool)Get(Capture(Children(root)[2]), "HasPendingStructureIndex"), "pending flag leaked to child root");
        });
        Test("only 部件图 expands and same-file hidden instances outside leaf assemblies count independently", () =>
        {
            var root = BomOccurrenceTree(0);
            var sub = Node("sub.SLDASM", Guid.NewGuid(), 0);
            Set(sub, "Quantity", 4);
            Children(root).Add(sub);
            var copies = Children(BomOccurrenceTree(6));
            Children(sub).Add(copies[0]);
            Set(copies[0], "Quantity", 7);
            for (int i = 1; i < copies.Count; i++) Children(root).Add(copies[i]);
            Set(copies[1], "Status", Enum.Parse(Type("CadReferenceStatus"), "Hidden"));
            Set(copies[1], "Quantity", 3);
            Set(copies[2], "IsSuppressed", true);
            Set(copies[3], "IsExcludedFromBom", true);
            Set(copies[4], "Role", Enum.Parse(Type("CadReferenceRole"), "ExternalFileDependency"));
            Set(copies[5], "Status", Enum.Parse(Type("CadReferenceStatus"), "Virtual"));
            object[] Project(string rootKind, string subKind)
            {
                Func<object, string, string, string> value = (n, field, _) => field != "kind" ? ""
                    : n == root ? rootKind : n == sub ? subKind : "标准件";
                Func<object, string> file = n => (string)Get(n, "FileName");
                Func<object, bool> pending = _ => false;
                return ((IEnumerable)Static("PdmAddin", "StandardStructureBomRows", root, value, file, file, pending)).Cast<object>().ToArray();
            }
            foreach (var kind in new[] { "标准件", "非标件", "虚拟件", "部件", "外购件", "" })
            {
                var expected = kind == "标准件" ? "Standard" : kind == "非标件" ? "NonStandard" : "Unclassified";
                var top = Project(kind, "部件图");
                Assert(kind == "虚拟件" ? top.Length == 0 : top.Length == 1 && (string)Get(top[0], "Kind") == expected
                    && Convert.ToDecimal(Get(top[0], "Quantity")) == 1, "root " + kind);
                var result = Project("部件图", kind);
                Assert(result.Length == (kind == "虚拟件" ? 1 : 2)
                    && Convert.ToDecimal(Get(result.Last(), "Quantity")) == 3, "hidden or excluded " + kind);
                if (result.Length > 1)
                    Assert((string)Get(result[0], "Kind") == expected && Convert.ToDecimal(Get(result[0], "Quantity")) == 4, "sub " + kind);
            }
            Assert(Convert.ToDecimal(Get(Project("部件图", "部件图")[0], "Quantity")) == 28, "parent quantity lost");
            Set(sub, "BomExclusionPending", true);
            Assert((string)Get(Project("部件图", "部件图")[0], "Kind") == "Unclassified", "pending branch counted");
            Assert(Children(sub).Count == 1 && Children(root).Count == 6, "native references changed");
        });
        Test("classification options respect the active property card and four categories", () =>
        {
            var path = Path.Combine(directory, "fixture.asmprp");
            string[] Options(string data)
            {
                File.WriteAllText(path, "<Card><Control Type='ComboBox' PropName='物料分类'><Data>" + data + "</Data></Control></Card>");
                var card = Static("NativePropertyCardTemplate", "Load", path);
                var field = ((IList)Get(card, "Fields"))[0];
                return ((IEnumerable)Get(field, "Options")).Cast<object>().Select(option => (string)Get(option, "Value")).ToArray();
            }
            Assert(Options("").SequenceEqual(new[] { "标准件", "非标件", "虚拟件", "部件图" }), "unrestricted category options");
            Assert(Options("<Item PropValue='外购件'/><Item PropValue='标准件'/>").SequenceEqual(new[] { "标准件" }), "fixed category options");
        });
    }

    private static object BomOccurrenceTree(int count)
    {
        var root = Node("ROOT.SLDASM", Guid.NewGuid(), 0);
        var partId = Guid.NewGuid();
        Set(root, "Revision", "W1");
        for (var i = 0; i < count; i++)
        {
            var part = Node("ITEM.SLDPRT", partId);
            Set(part, "Revision", "W1");
            Set(part, "CurrentRevision", "W1");
            Set(part, "InstancePath", "ROOT/ITEM-" + i);
            Children(root).Add(part);
        }
        return root;
    }

    private static void MeasureBomSnapshot()
    {
        var root = BomOccurrenceTree(1000);
        var paths = new HashSet<string> { (string)Get(root, "FullPath"), (string)Get(Children(root)[0], "FullPath") };
        for (int i = 0; i < 6; i++)
        {
            var watch = Stopwatch.StartNew();
            var snapshot = Static("PdmApiClient", "CaptureArchiveSnapshot", root, paths);
            var capture = watch.ElapsedMilliseconds;
            var frozen = (Dictionary<string, object>)Call(snapshot, "CreateRoot");
            var total = watch.ElapsedMilliseconds;
            Assert(((object[])frozen["children"]).Length == 1000, "lost occurrences");
            Console.WriteLine($"N=1000 Run={i} CaptureMs={capture} RestoreMs={total - capture} TotalMs={total} Bytes={Encoding.UTF8.GetByteCount((string)Field(snapshot, "serializedRoot"))}");
        }
    }
}
