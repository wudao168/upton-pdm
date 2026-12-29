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
    public string Configuration { get; set; }
    public string Name { get; set; }
    public string MaterialName { get; set; }
    public string DrawingNumber { get; set; }
    public string Model { get; set; }
    public bool DocumentLoaded { get; set; }
    public bool HasComparisonFields { get; set; }

    internal ArchiveMainDrawingFieldCheck MaterialNameCheck => Compare(MaterialName, ProjectName,
        (actual, expected) => string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase));
    internal ArchiveMainDrawingFieldCheck DrawingNumberCheck => Compare(DrawingNumber, Serial, MatchesSerialPrefix);
    internal ArchiveMainDrawingFieldCheck ModelCheck => Compare(Model, Serial, MatchesSerialPrefix);
    internal bool UsesModelForNumber => DrawingNumberCheck == ArchiveMainDrawingFieldCheck.Empty;
    internal bool NumberMatches => (UsesModelForNumber ? ModelCheck : DrawingNumberCheck) == ArchiveMainDrawingFieldCheck.Match;
    internal bool HasWarning => MaterialNameCheck != ArchiveMainDrawingFieldCheck.Match || !NumberMatches
        || (!UsesModelForNumber && ModelCheck != ArchiveMainDrawingFieldCheck.Empty && ModelCheck != ArchiveMainDrawingFieldCheck.Match);

    internal ArchiveMainDrawingReview ForProject(Guid projectId, string projectName, IEnumerable<string> serialNumbers)
    {
        var scoped = (ArchiveMainDrawingReview)MemberwiseClone();
        scoped.ProjectId = projectId;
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

    internal bool SameAs(ArchiveMainDrawingReview other) =>
        other != null && HasComparisonFields && other.HasComparisonFields && DocumentLoaded && other.DocumentLoaded
        && ProjectId == other.ProjectId
        && string.Equals(ProjectName, other.ProjectName, StringComparison.Ordinal)
        && string.Equals(Serial, other.Serial, StringComparison.Ordinal)
        && string.Equals(Path, other.Path, StringComparison.OrdinalIgnoreCase)
        && string.Equals(Configuration, other.Configuration, StringComparison.Ordinal)
        && string.Equals(Name, other.Name, StringComparison.Ordinal)
        && string.Equals(MaterialName, other.MaterialName, StringComparison.Ordinal)
        && string.Equals(DrawingNumber, other.DrawingNumber, StringComparison.Ordinal)
        && string.Equals(Model, other.Model, StringComparison.Ordinal);
}
