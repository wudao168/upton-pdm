using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing.Printing;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using Microsoft.Win32;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using Upton.Pdm.Domain;

namespace Upton.Pdm.SolidWorks.PreviewWorker;

internal static partial class Program
{
    private const string WindowsPdfPrinter = "Microsoft Print to PDF";

    private static bool TryCompleteHoleTablePdf(ISldWorks application, IModelDoc2 document,
        DrawingDeliverySheet[] sheets, string outputPath)
    {
        if (application.GetUserPreferenceToggle((int)swUserPreferenceToggle_e.swPDFExportIncludeLayersNotToPrint))
            return false;

        // 只向 Windows 自带的 PDF 虚拟队列提交，不能误向同名的实体或网络打印机发送图纸。
        using var installed = Registry.LocalMachine.OpenSubKey(
            @"SYSTEM\CurrentControlSet\Control\Print\Printers\" + WindowsPdfPrinter);
        if (!string.Equals(installed?.GetValue("Printer Driver") as string, WindowsPdfPrinter, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(installed?.GetValue("Port") as string, "PORTPROMPT:", StringComparison.OrdinalIgnoreCase))
            return false;

        var directory = Path.GetDirectoryName(outputPath);
        var scratchPdf = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".pdf");
        var parts = new List<PrintedPdfPart>();
        try
        {
            var printer = new PrinterSettings { PrinterName = WindowsPdfPrinter };
            if (!printer.IsValid) return false;
            // 设置限定在本次打开的只读文档，结束后关闭文档，原生文件不会保存这些打印设置。
            document.Printer = WindowsPdfPrinter;
            var extension = document.Extension;
            var papers = printer.PaperSizes.Cast<PaperSize>().Where(size => size.Kind != PaperKind.Custom).ToArray();
            var color = (int)(application.GetUserPreferenceToggle((int)swUserPreferenceToggle_e.swPDFExportInColor)
                ? swPageSetupDrawingColor_e.swPageSetup_AutomaticDrawingColor
                : swPageSetupDrawingColor_e.swPageSetup_BlackAndWhite);
            extension.UsePageSetup = (int)swPageSetupInUse_e.swPageSetupInUse_Document;
            var setup = (IPageSetup)document.PageSetup;
            var groups = ConsecutivePrintRanges(sheets).ToArray();
            foreach (var range in groups)
            {
                if (!ApplyPrintPageSetup(setup, sheets[range.First - 1], papers, color)) return false;
                var partPath = groups.Length == 1 ? scratchPdf : Path.Combine(directory, Guid.NewGuid().ToString("N") + ".pdf");
                parts.Add(new PrintedPdfPart(partPath, range.First, range.Last));
                var spec = (IPrintSpecification)extension.GetPrintSpecification();
                spec.PrinterQueue = WindowsPdfPrinter;
                spec.PrintToFile = true;
                spec.PrintFile = partPath;
                spec.ResetPrintRange();
                spec.AddPrintRange(range.First, range.Last);
                extension.PrintOut4(WindowsPdfPrinter, partPath, spec);
                if (!WaitForClosedPdf(partPath)) return false;
            }
            if (parts.Count > 1) PrintedPdfMerge.Write(parts, sheets, scratchPdf);
            // 原生 SaveAs 可能留下残缺文件，也可能完全没有落盘。仅在本次完整输出后交给服务端核对。
            if (File.Exists(outputPath)) File.Replace(scratchPdf, outputPath, null);
            else File.Move(scratchPdf, outputPath);
            Console.Error.WriteLine("原生孔表 PDF 由本机虚拟打印恢复；图页数=" + sheets.Length);
            return true;
        }
        catch (Exception error) when (error is System.Runtime.InteropServices.COMException ||
            error is InvalidOperationException || error is IOException || error is UnauthorizedAccessException ||
            error is System.ComponentModel.Win32Exception || error is InvalidPrinterException ||
            error is DllNotFoundException || error is EntryPointNotFoundException)
        {
            Console.Error.WriteLine("孔表 PDF 恢复失败：" + error);
            return false;
        }
        finally
        {
            foreach (var path in parts.Select(part => part.Path).Append(scratchPdf).Distinct())
            {
                try { File.Delete(path); }
                catch (IOException error) { Console.Error.WriteLine(error); }
            }
        }
    }

    private static IEnumerable<(int First, int Last)> ConsecutivePrintRanges(DrawingDeliverySheet[] sheets)
    {
        var first = 0;
        for (var index = 1; index < sheets.Length; index++)
        {
            if (SamePaper(sheets[first], sheets[index])) continue;
            yield return (first + 1, index);
            first = index;
        }
        yield return (first + 1, sheets.Length);
    }

    private static bool ApplyPrintPageSetup(IPageSetup setup, DrawingDeliverySheet sheet, PaperSize[] papers, int color)
    {
        var width = Math.Min(sheet.WidthMm, sheet.HeightMm);
        var height = Math.Max(sheet.WidthMm, sheet.HeightMm);
        var paper = papers.FirstOrDefault(size => NearMm(size.Width * .254, width) && NearMm(size.Height * .254, height));
        if (setup == null || paper == null) return false;

        var orientation = sheet.WidthMm > sheet.HeightMm ? 2 : 1;
        setup.PrinterPaperSize = paper.RawKind;
        setup.Orientation = orientation;
        setup.ScaleToFit = false;
        setup.Scale2 = 100;
        setup.DrawingColor = color;
        return setup.PrinterPaperSize == paper.RawKind && setup.Orientation == orientation &&
            !setup.ScaleToFit && setup.Scale2 == 100;
    }

    private static bool ContainsHoleTable(IDrawingDoc drawing, DrawingDeliverySheet[] sheets)
    {
        static bool HasHoleTable(IView view) => (view.GetTableAnnotations() as object[] ?? Array.Empty<object>())
            .Any(table => table is IHoleTableAnnotation);
        if ((drawing.GetViews() as object[] ?? Array.Empty<object>()).OfType<Array>()
            .SelectMany(group => group.OfType<IView>())
            .Any(HasHoleTable)) return true;

        // Some drawings load sheet annotations on demand when opened in the worker.
        var original = (drawing.GetCurrentSheet() as ISheet)?.GetName();
        try
        {
            foreach (var sheet in sheets)
            {
                if (!drawing.ActivateSheet(sheet.Name)) continue;
                for (var view = drawing.GetFirstView() as IView; view != null; view = view.GetNextView() as IView)
                    if (HasHoleTable(view)) return true;
            }
            return false;
        }
        finally
        {
            if (!string.IsNullOrEmpty(original)) drawing.ActivateSheet(original);
        }
    }

    private static bool SamePaper(DrawingDeliverySheet left, DrawingDeliverySheet right) =>
        NearMm(left.WidthMm, right.WidthMm) && NearMm(left.HeightMm, right.HeightMm);

    private static bool NearMm(double left, double right) => Math.Abs(left - right) <= .25;

    private static bool WaitForClosedPdf(string path)
    {
        var timer = Stopwatch.StartNew();
        while (timer.Elapsed < TimeSpan.FromSeconds(15))
        {
            try
            {
                using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
                if (file.Length >= 12)
                {
                    file.Seek(-Math.Min(file.Length, 128), SeekOrigin.End);
                    using var reader = new StreamReader(file, Encoding.ASCII);
                    if (reader.ReadToEnd().TrimEnd().EndsWith("%%EOF", StringComparison.Ordinal)) return true;
                }
            }
            catch (IOException) { }
            Thread.Sleep(200);
        }
        return false;
    }
}
