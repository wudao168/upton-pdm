using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using Upton.Pdm.Domain;

namespace Upton.Pdm.SolidWorks;

internal sealed class NativePropertyCardTemplate
{
    private NativePropertyCardTemplate(
        string filePath,
        IReadOnlyList<NativePropertyCardField> fields,
        bool isAvailable)
    {
        FilePath = filePath ?? string.Empty;
        DisplayName = string.IsNullOrWhiteSpace(FilePath)
            ? "未发现属性卡"
            : NativePropertyCardCatalog.DisplayName(FilePath) + (isAvailable ? "" : "（请核对同名文件）");
        Fields = fields ?? Array.Empty<NativePropertyCardField>();
        IsAvailable = isAvailable;
    }

    internal static NativePropertyCardTemplate Conflict(string path) =>
        new NativePropertyCardTemplate(path, Array.Empty<NativePropertyCardField>(), false);

    public string FilePath { get; }

    public string DisplayName { get; }

    public IReadOnlyList<NativePropertyCardField> Fields { get; }

    public bool IsAvailable { get; }

    internal static string ExtensionFor(CadDocumentKind kind)
    {
        return kind switch
        {
            CadDocumentKind.Assembly => ".asmprp",
            CadDocumentKind.Part => ".prtprp",
            CadDocumentKind.Drawing => ".drwprp",
            _ => string.Empty
        };
    }

    public static NativePropertyCardTemplate Load(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            return Missing();
        }

        var document = XDocument.Load(filePath, LoadOptions.None);
        var fields = document
            .Descendants("Control")
            .Select(control => new NativePropertyCardField(
                (string)control.Attribute("PropName"),
                EditorPropertyName((string)control.Attribute("PropName"), (string)control.Attribute("Label")),
                (string)control.Attribute("Label"),
                string.Equals((string)control.Attribute("ApplyTo"), "Config", StringComparison.OrdinalIgnoreCase),
                string.Equals((string)control.Attribute("ReadOnly"), "True", StringComparison.OrdinalIgnoreCase),
                ReadRestrictedOptions(control)))
            .Where(field => !string.IsNullOrWhiteSpace(field.PropertyName))
            .GroupBy(
                field => string.Concat(field.ConfigurationSpecific ? "配置|" : "全局|", field.PropertyName),
                StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .ToArray();
        if (fields.Length == 0)
        {
            throw new InvalidDataException(string.Concat(Path.GetFileName(filePath), "中没有可应用的SolidWorks属性字段。"));
        }

        return new NativePropertyCardTemplate(Path.GetFullPath(filePath), fields, true);
    }

    public static NativePropertyCardTemplate Missing() =>
        new NativePropertyCardTemplate(string.Empty, Array.Empty<NativePropertyCardField>(), false);

    public override string ToString() => DisplayName;

    private static string EditorPropertyName(string propertyName, string label)
    {
        var candidate = propertyName?.Trim() ?? string.Empty;
        if (string.Equals(candidate, "物料分类", StringComparison.OrdinalIgnoreCase))
        {
            return "分类";
        }
        if (string.Equals(candidate, "材质", StringComparison.OrdinalIgnoreCase))
        {
            return "材料";
        }
        if (BatchPropertyEditItem.EditablePropertyNames.Any(name =>
            string.Equals(name, candidate, StringComparison.OrdinalIgnoreCase)))
        {
            return candidate;
        }

        return BatchPropertyEditItem.NormalizePropertyName(string.IsNullOrWhiteSpace(label) ? propertyName : label);
    }

    private static IReadOnlyList<NativePropertyCardOption> ReadRestrictedOptions(XElement control)
    {
        var type = (string)control.Attribute("Type");
        if (!string.Equals(type, "RadioButton", StringComparison.OrdinalIgnoreCase)
            && (!string.Equals(type, "ComboBox", StringComparison.OrdinalIgnoreCase)
                || string.Equals((string)control.Attribute("UserDefineable"), "True", StringComparison.OrdinalIgnoreCase)))
        {
            return Array.Empty<NativePropertyCardOption>();
        }

        return control.Elements("Data").Elements("Item")
            .Where(item => item.Attribute("PropValue") != null)
            .Select(item => new NativePropertyCardOption((string)item.Attribute("Label"), (string)item.Attribute("PropValue")))
            .Where(option => option.Label.Length > 0)
            .GroupBy(option => option.Label, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .ToArray();
    }
}

internal sealed class NativePropertyCardField
{
    public NativePropertyCardField(string propertyName, string editorPropertyName, string displayName,
        bool configurationSpecific, bool readOnly, IReadOnlyList<NativePropertyCardOption> options)
    {
        PropertyName = propertyName?.Trim() ?? string.Empty;
        EditorPropertyName = editorPropertyName?.Trim() ?? string.Empty;
        DisplayName = string.IsNullOrWhiteSpace(displayName) ? EditorPropertyName : displayName.Trim();
        ConfigurationSpecific = configurationSpecific;
        if (EditorPropertyName == "分类")
        {
            // A fixed native card may impose a narrower list. Never write an unsupported
            // value or rewrite a historical property simply because its option was removed.
            Options = options.Count == 0
                ? MechanicalBomClassification.Values.Select(value => new NativePropertyCardOption(value, value)).ToArray()
                : options.Where(option => MechanicalBomClassification.Normalize(option.Value) != null)
                    .Select(option => new NativePropertyCardOption(option.Value, option.Value)).ToArray();
            ReadOnly = readOnly || Options.Count == 0;
        }
        else
        {
            ReadOnly = readOnly;
            Options = options;
        }
    }

    public string PropertyName { get; }

    public string EditorPropertyName { get; }

    public string DisplayName { get; }

    public bool ConfigurationSpecific { get; }

    public bool ReadOnly { get; }

    public IReadOnlyList<NativePropertyCardOption> Options { get; }

    public override string ToString() => DisplayName;

    internal string DisplayValue(string value)
    {
        if (Options.Count == 0) return value ?? string.Empty;
        var option = FindOption(value);
        if (option == null && string.Equals(EditorPropertyName, "易损件", StringComparison.Ordinal))
        {
            // Earlier documents stored Y/N. Display the corresponding option without changing the persisted value.
            var legacy = value?.Trim();
            if (string.Equals(legacy, "N", StringComparison.OrdinalIgnoreCase)) option = FindOption("否");
            else if (string.Equals(legacy, "Y", StringComparison.OrdinalIgnoreCase)) option = FindOption("是");
        }
        return option?.Label ?? string.Empty;
    }

    internal bool TryGetStorageValue(string value, out string storageValue)
    {
        storageValue = value ?? string.Empty;
        if (Options.Count == 0 || string.IsNullOrWhiteSpace(storageValue)) return true;
        var option = FindOption(storageValue);
        if (option == null) return false;
        storageValue = option.Value;
        return true;
    }

    private NativePropertyCardOption FindOption(string value)
    {
        var candidate = value?.Trim() ?? string.Empty;
        if (candidate.Length == 0) return null;
        return Options.FirstOrDefault(option => string.Equals(option.Value, candidate, StringComparison.OrdinalIgnoreCase))
            ?? Options.FirstOrDefault(option => string.Equals(option.Label, candidate, StringComparison.OrdinalIgnoreCase));
    }
}

internal sealed class NativePropertyCardOption
{
    internal NativePropertyCardOption(string label, string value)
    {
        Value = value?.Trim() ?? string.Empty;
        Label = string.IsNullOrWhiteSpace(label) ? Value : label.Trim();
    }

    internal string Label { get; }

    internal string Value { get; }
}
