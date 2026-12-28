using System;
using System.Collections.Generic;
using System.Linq;

namespace Upton.Pdm.SolidWorks;

internal sealed class ArchiveMainDrawingReview
{
    // Stored with the immutable archive request so recovery can detect a changed confirmation.
    public Guid ProjectId { get; set; }
    public string Serial { get; set; }
    public string Path { get; set; }
    public string Configuration { get; set; }
    public string Name { get; set; }
    public string Model { get; set; }
    public bool DocumentLoaded { get; set; }

    internal bool NameMatches => Matches(Name, prefix: false);
    internal bool ModelMatches => Matches(Model, prefix: true);
    internal bool RequiresReason => !NameMatches || !ModelMatches;
    internal const int ChangeNoteLimit = 1000; // document_version.comment

    internal static string AppendOverrideReason(string changeNote, string reason)
    {
        var confirmation = "主图序列号核对异常，人工确认继续提交。原因 " + reason.Trim();
        return string.IsNullOrWhiteSpace(changeNote) ? confirmation
            : changeNote.Trim() + Environment.NewLine + confirmation;
    }

    internal static string ProjectSerial(IEnumerable<string> values)
    {
        var serials = (values ?? Array.Empty<string>()).Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => value.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).Take(2).ToArray();
        return serials.Length == 1 ? serials[0] : null;
    }

    private bool Matches(string value, bool prefix)
    {
        if (string.IsNullOrEmpty(Serial) || string.IsNullOrWhiteSpace(value)) return false;
        for (var start = 0; start <= value.Length - Serial.Length;)
        {
            var index = value.IndexOf(Serial, start, StringComparison.OrdinalIgnoreCase);
            if (index < 0 || prefix && index != 0) return false;
            var end = index + Serial.Length;
            if ((index == 0 || !IsIdentifierCharacter(value[index - 1]))
                && (end == value.Length || !IsIdentifierCharacter(value[end]))) return true;
            if (prefix) return false;
            start = index + 1;
        }
        return false;
    }

    private static bool IsIdentifierCharacter(char value) =>
        char.IsDigit(value) || value is >= 'A' and <= 'Z' or >= 'a' and <= 'z';

    internal bool SameAs(ArchiveMainDrawingReview other) =>
        other != null && DocumentLoaded && other.DocumentLoaded && ProjectId == other.ProjectId
        && string.Equals(Serial, other.Serial, StringComparison.Ordinal)
        && string.Equals(Path, other.Path, StringComparison.OrdinalIgnoreCase)
        && string.Equals(Configuration, other.Configuration, StringComparison.Ordinal)
        && string.Equals(Name, other.Name, StringComparison.Ordinal)
        && string.Equals(Model, other.Model, StringComparison.Ordinal);
}
