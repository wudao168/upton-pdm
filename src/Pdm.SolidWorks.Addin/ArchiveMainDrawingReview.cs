#nullable disable
using System;
using System.Collections.Generic;
using System.Linq;

namespace Upton.Pdm.SolidWorks;

internal enum ArchiveMainDrawingFieldCheck { Match, Mismatch, Empty, Unreadable, ProjectValueMissing }

internal sealed class ArchiveMainDrawingReview
{
    // Stored with the immutable archive request so recovery can detect a changed confirmation.
    public Guid ProjectId { get; set; }
    public string ProjectName { get; set; }
    public string Serial { get; set; }
    public string Path { get; set; }
    public Guid? RegisteredDocumentId { get; set; }
    public string Configuration { get; set; }
    public string Name { get; set; }
    public string MaterialName { get; set; }
    public string DrawingNumber { get; set; }
    public string Model { get; set; }
    public bool DocumentLoaded { get; set; }
    public bool HasComparisonFields { get; set; }
    // Explicitly distinguish an opt-out from an incomplete older journal entry.
    public bool IdentityOnly { get; set; }

    internal ArchiveMainDrawingFieldCheck MaterialNameCheck => Compare(MaterialName, ProjectName,
        (actual, expected) => string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase));
    internal ArchiveMainDrawingFieldCheck DrawingNumberCheck => Compare(DrawingNumber, Serial, MatchesSerialPrefix);
    internal ArchiveMainDrawingFieldCheck ModelCheck => Compare(Model, Serial, MatchesSerialPrefix);
    internal bool UsesModelForNumber => DrawingNumberCheck == ArchiveMainDrawingFieldCheck.Empty;
    internal bool NumberMatches => (UsesModelForNumber ? ModelCheck : DrawingNumberCheck) == ArchiveMainDrawingFieldCheck.Match;
    internal bool HasWarning => !IdentityOnly && (MaterialNameCheck != ArchiveMainDrawingFieldCheck.Match || !NumberMatches
        || (!UsesModelForNumber && ModelCheck != ArchiveMainDrawingFieldCheck.Empty && ModelCheck != ArchiveMainDrawingFieldCheck.Match));

    // Tree display text can change from the PLM name to the native file stem on a rescan.
    // Only a project record matched by document ID can supply the registered name.
    internal static ArchiveMainDrawingReview ForSource(string path, string configuration, Guid? registeredDocumentId, string registeredName) =>
        new ArchiveMainDrawingReview
        {
            Path = path,
            Configuration = configuration?.Trim(),
            RegisteredDocumentId = registeredDocumentId,
            Name = registeredDocumentId.HasValue && !string.IsNullOrWhiteSpace(registeredName)
                ? registeredName.Trim() : System.IO.Path.GetFileNameWithoutExtension(path),
            HasComparisonFields = true
        };

    internal ArchiveMainDrawingReview ForProject(Guid projectId, string projectName, IEnumerable<string> serialNumbers)
    {
        var scoped = (ArchiveMainDrawingReview)MemberwiseClone();
        scoped.ProjectId = projectId;
        if (IdentityOnly) return scoped;
        scoped.ProjectName = projectName?.Trim();
        scoped.Serial = ProjectSerial(serialNumbers);
        return scoped;
    }

    private static string ProjectSerial(IEnumerable<string> values)
    {
        var serials = (values ?? Array.Empty<string>()).Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => value.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).Take(2).ToArray();
        return serials.Length == 1 ? serials[0] : null;
    }

    private static ArchiveMainDrawingFieldCheck Compare(string actual, string expected, Func<string, string, bool> matches)
    {
        if (actual == null) return ArchiveMainDrawingFieldCheck.Unreadable;
        if (string.IsNullOrWhiteSpace(actual)) return ArchiveMainDrawingFieldCheck.Empty;
        if (string.IsNullOrWhiteSpace(expected)) return ArchiveMainDrawingFieldCheck.ProjectValueMissing;
        return matches(actual.Trim(), expected.Trim()) ? ArchiveMainDrawingFieldCheck.Match : ArchiveMainDrawingFieldCheck.Mismatch;
    }

    private static bool MatchesSerialPrefix(string number, string serial) =>
        number.StartsWith(serial, StringComparison.OrdinalIgnoreCase)
        && (number.Length == serial.Length || !IsIdentifierCharacter(number[serial.Length]));

    private static bool IsIdentifierCharacter(char value) =>
        char.IsDigit(value) || value is >= 'A' and <= 'Z' or >= 'a' and <= 'z';

    internal bool SameAs(ArchiveMainDrawingReview other) => !Differences(other).Any();

    internal IEnumerable<string> Differences(ArchiveMainDrawingReview other) =>
        Differences(other, RegisteredDocumentId != other?.RegisteredDocumentId);

    internal IEnumerable<string> DifferencesForResume(ArchiveMainDrawingReview previous, Guid? stagedRootId)
    {
        // Older journals and first registrations may not know the ID until staging.
        // Drawing-only legacy journals still require every original comparison field.
        var changed = previous?.RegisteredDocumentId is Guid previousId
            ? RegisteredDocumentId != previousId
            : RegisteredDocumentId.HasValue && stagedRootId.HasValue && RegisteredDocumentId != stagedRootId;
        return Differences(previous, changed, resuming: true);
    }

    private IEnumerable<string> Differences(ArchiveMainDrawingReview other, bool identityChanged, bool resuming = false)
    {
        // Exactly one snapshot mode must be present. A fresh manual review cannot
        // validate an older upload for which comparison fields were never read.
        if (other == null || IdentityOnly == HasComparisonFields || other.IdentityOnly == other.HasComparisonFields)
        {
            yield return "主图确认记录不完整";
            yield break;
        }
        if (IdentityOnly != other.IdentityOnly && !(resuming && IdentityOnly))
        {
            yield return "主图校验设置已变化";
            yield break;
        }
        if (ProjectId != other.ProjectId) yield return "归属项目";
        if (!IdentityOnly && ProjectName != other.ProjectName) yield return "项目名称";
        if (!IdentityOnly && Serial != other.Serial) yield return "项目序列号";
        if (!string.Equals(Path, other.Path, StringComparison.OrdinalIgnoreCase)) yield return "主图路径";
        if (identityChanged) yield return "主图登记身份";
        if (!IdentityOnly && Name != other.Name) yield return "主图名称";
        if (!DocumentLoaded || !other.DocumentLoaded)
        {
            yield return "主图未加载";
            yield break;
        }
        if (Configuration != other.Configuration) yield return "主图配置";
        if (IdentityOnly) yield break;
        if (MaterialName != other.MaterialName) yield return "主图物料名称";
        if (DrawingNumber != other.DrawingNumber) yield return "主图图号";
        if (Model != other.Model) yield return "主图型号";
    }
}
