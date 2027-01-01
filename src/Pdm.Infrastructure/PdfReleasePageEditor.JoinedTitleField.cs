using System.Runtime.InteropServices;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Infrastructure;

internal static partial class PdfReleasePageEditor
{
    private sealed record JoinedTitleField(Item Item, Text Label, Box ValueCell);

    private static JoinedTitleField? FindJoinedTitleField(nint page, int index, string name,
        IReadOnlyList<string> labels, IReadOnlyList<Item> titleItems, IReadOnlyList<Line> lines)
    {
        // Some virtual printers write both cells of a row as one PDF text object. The split is safe only
        // when the label and every remaining glyph are inside their own adjoining cells.
        var names = labels.Select(PdfTitleBlockFields.NormalizeLabel).Where(label => label.Length > 0).ToArray();
        var candidates = titleItems.Where(item =>
        {
            var text = PdfTitleBlockFields.NormalizeLabel(item.Value);
            return names.Any(label => text.Length > label.Length && text.StartsWith(label, StringComparison.OrdinalIgnoreCase));
        }).ToDictionary(item => item.Handle, item => (Item: item, Glyphs: new List<(char Character, Box Bounds)>()));
        if (candidates.Count == 0) return null;

        var textPage = Native.FPDFText_LoadPage(page);
        if (textPage == 0) return null;
        try
        {
            var count = JoinedTitleNative.FPDFText_CountChars(textPage);
            for (var i = 0; i < count; i++)
            {
                if (!candidates.TryGetValue(JoinedTitleNative.FPDFText_GetTextObject(textPage, i), out var candidate)) continue;
                var code = JoinedTitleNative.FPDFText_GetUnicode(textPage, i);
                if (code == 0 || code > char.MaxValue) continue;
                var character = (char)code;
                if (char.IsWhiteSpace(character)) continue;
                if (JoinedTitleNative.FPDFText_GetCharBox(textPage, i, out var x1, out var x2, out var y1, out var y2) != 0)
                    candidate.Glyphs.Add((character, new(x1, y1, x2, y2)));
            }
        }
        finally { Native.FPDFText_ClosePage(textPage); }

        JoinedTitleField? found = null;
        foreach (var (item, glyphs) in candidates.Values)
        {
            if (!string.Equals(string.Concat(glyphs.Select(glyph => glyph.Character)),
                string.Concat(item.Value.Where(character => !char.IsWhiteSpace(character))), StringComparison.Ordinal)) continue;
            foreach (var label in names)
            {
                if (glyphs.Count <= label.Length || !string.Equals(string.Concat(glyphs.Take(label.Length).Select(glyph => glyph.Character)),
                    label, StringComparison.OrdinalIgnoreCase)) continue;
                var split = label.Length;
                while (split < glyphs.Count && glyphs[split].Character is ':' or '：') split++;
                if (split == glyphs.Count) continue;
                var labelGlyphs = glyphs.Take(split).ToArray();
                var labelBounds = Enclose(labelGlyphs.Select(glyph => glyph.Bounds));
                Box labelCell, valueCell;
                try
                {
                    labelCell = CellAround(labelBounds, lines);
                    valueCell = LabeledValueCell(index, name, labelBounds, lines);
                }
                catch (PdmRuleException) { continue; }
                if (Math.Abs(labelCell.Right - valueCell.Left) > .6 || !Inside(item.Bounds,
                    new(labelCell.Left, labelCell.Bottom, valueCell.Right, labelCell.Top)) ||
                    !glyphs.Skip(split).All(glyph => Inside(glyph.Bounds, valueCell))) continue;
                if (found is not null) throw new PdmRuleException($"PDF第{index + 1}页有多个“{name}”图框格，请核对图框后重试。");
                found = new(item, new(string.Concat(labelGlyphs.Select(glyph => glyph.Character)), labelCell), valueCell);
                break;
            }
        }
        return found;
    }

    private static Box Enclose(IEnumerable<Box> boxes) => boxes.Aggregate((left, right) => new Box(Math.Min(left.Left, right.Left),
        Math.Min(left.Bottom, right.Bottom), Math.Max(left.Right, right.Right), Math.Max(left.Top, right.Top)));

    private static class JoinedTitleNative
    {
        [DllImport("pdfium", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int FPDFText_CountChars(nint textPage);
        [DllImport("pdfium", CallingConvention = CallingConvention.Cdecl)]
        internal static extern nint FPDFText_GetTextObject(nint textPage, int index);
        [DllImport("pdfium", CallingConvention = CallingConvention.Cdecl)]
        internal static extern uint FPDFText_GetUnicode(nint textPage, int index);
        [DllImport("pdfium", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int FPDFText_GetCharBox(nint textPage, int index, out double left, out double right,
            out double bottom, out double top);
    }
}
