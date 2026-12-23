using System.Globalization;
using System.Xml.Linq;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Infrastructure;

public static class ProjectDetailsWorkbook
{
    private const string Title = "项目明细";
    private static readonly XNamespace Sheet = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private static readonly (string Name, int Width)[] Columns =
    [
        ("主项目号", 20), ("上级项目号", 20), ("层级", 12), ("项目号", 22), ("项目名称", 34), ("别名", 24),
        ("型号", 26), ("序列号", 24), ("客户名称", 32), ("事业部", 20), ("项目经理", 22),
        ("主设计／设计人员", 26), ("状态", 12), ("订单日期", 16), ("数量", 12)
    ];

    public static byte[] Write(IReadOnlyList<Project> projects, IReadOnlyList<Project> mainProjects,
        OrganizationDirectory directory, string actor, DateTimeOffset exportedAt, CancellationToken ct)
    {
        var byId = projects.ToDictionary(project => project.Id);
        var names = directory.Users.ToLookup(user => user.Username, StringComparer.OrdinalIgnoreCase);
        string Person(string username) =>
            names[username].FirstOrDefault()?.DisplayName is { } name && !string.IsNullOrWhiteSpace(name) ? name : "姓名待补充";
        string People(IEnumerable<string?> usernames) => string.Join("、", usernames.OfType<string>()
            .Where(username => !string.IsNullOrWhiteSpace(username)).Distinct(StringComparer.OrdinalIgnoreCase).Select(Person));

        var data = new XElement(Sheet + "sheetData", Row(1, Columns.Select(column => (object?)column.Name)));
        var rowNumber = 2;
        foreach (var project in projects)
        {
            ct.ThrowIfCancellationRequested();
            var parentCode = project.ParentProjectId is Guid parentId ? byId.GetValueOrDefault(parentId)?.Code : null;
            var main = project.ParentProjectId is Guid parent ? byId[project.RootProjectId ?? parent] : project;
            var isChild = project.ParentProjectId is not null;
            IEnumerable<string?> design = isChild ? project.Designers : project.DesignLeads;
            if (!isChild && project.DesignLeads.Count == 0) design = [project.DesignLead];
            data.Add(Row(rowNumber++,
            [
                main.Code, parentCode, isChild ? "子项目" : "主项目", project.Code, project.Name, project.ProjectAlias,
                project.DeviceModel, string.Join("、", project.SerialNumbers), project.CustomerName, project.ExecutionUnitName,
                People(new[] { project.PrimaryProjectManager }.Concat(project.CollaborativeProjectManagers)), People(design),
                project.IsActive ? "进行中" : "已停用", project.SignedDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), project.Quantity
            ]));
        }
        var sheet = new XElement(Sheet + "worksheet",
            new XElement(Sheet + "cols", Columns.Select((column, index) => new XElement(Sheet + "col",
                new XAttribute("min", index + 1), new XAttribute("max", index + 1), new XAttribute("width", column.Width),
                new XAttribute("customWidth", 1)))),
            data, new XElement(Sheet + "autoFilter", new XAttribute("ref", $"A1:O{rowNumber - 1}")));

        var countFields = new KeyValuePair<string, string>[] { new("主项目", mainProjects.Count.ToString(CultureInfo.InvariantCulture)),
            new("子项目", (projects.Count - mainProjects.Count).ToString(CultureInfo.InvariantCulture)) };
        var metadata = mainProjects.Count == 1
            ? ProjectWorkbookMetadata.ForProject(mainProjects[0], mainProjects[0], directory, Title, "清单", "立项信息",
                exportedAt, actor, "所选主项目及子项目")
            : new ProjectWorkbookMetadata(Title, mainProjects[0].OrganizationName ?? "UPTON 阿普顿", "所选主项目及子项目",
                "清单", "立项信息", exportedAt, countFields, Person(actor));
        return ProjectWorkbookHeader.Apply(ProjectFileFormWorkbook.Package(Title, sheet), metadata);
    }

    public static string FileName(IReadOnlyList<Project> mainProjects, DateTimeOffset exportedAt)
    {
        var code = mainProjects.Count == 1 ? mainProjects[0].Code : "多项目";
        if (string.IsNullOrWhiteSpace(code)) code = "无项目号";
        return $"{BomWorkbook.SanitizeFileNameSegment(code)}_{Title}_{exportedAt:yyyy-MM-dd}.xlsx";
    }

    private static XElement Row(int row, IEnumerable<object?> values) => new(Sheet + "row",
        new XAttribute("r", row), values.Select((value, column) =>
        {
            var cell = new XElement(Sheet + "c", new XAttribute("r", $"{(char)('A' + column)}{row}"), new XAttribute("s", 1));
            if (value is int quantity) cell.Add(new XElement(Sheet + "v", quantity));
            else cell.Add(new XAttribute("t", "inlineStr"), new XElement(Sheet + "is", new XElement(Sheet + "t", value ?? "")));
            return cell;
        }));
}
