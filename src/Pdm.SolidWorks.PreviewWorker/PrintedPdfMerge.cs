using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using Upton.Pdm.Domain;

namespace Upton.Pdm.SolidWorks.PreviewWorker;

internal sealed class PrintedPdfPart
{
    public PrintedPdfPart(string path, int first, int last)
    {
        Path = path;
        First = first;
        Last = last;
    }

    public string Path { get; }
    public int First { get; }
    public int Last { get; }
}

internal static class PrintedPdfMerge
{
    internal static void Write(IReadOnlyList<PrintedPdfPart> parts, DrawingDeliverySheet[] sheets, string output)
    {
        Native.FPDF_InitLibrary();
        var result = IntPtr.Zero;
        try
        {
            result = Native.FPDF_CreateNewDocument();
            if (result == IntPtr.Zero) throw new InvalidOperationException("无法创建合并后的图纸 PDF。");
            foreach (var part in parts) Import(result, part, sheets);
            if (Native.FPDF_GetPageCount(result) != sheets.Length)
                throw new InvalidDataException("合并后 PDF 页数与工程图不一致。");
            Save(result, output);
        }
        finally
        {
            if (result != IntPtr.Zero) Native.FPDF_CloseDocument(result);
            Native.FPDF_DestroyLibrary();
        }
    }

    private static void Import(IntPtr result, PrintedPdfPart part, DrawingDeliverySheet[] sheets)
    {
        var source = IntPtr.Zero;
        var data = File.ReadAllBytes(part.Path);
        var pin = GCHandle.Alloc(data, GCHandleType.Pinned);
        try
        {
            source = Native.FPDF_LoadMemDocument64(pin.AddrOfPinnedObject(), (UIntPtr)data.LongLength, IntPtr.Zero);
            var count = part.Last - part.First + 1;
            if (source == IntPtr.Zero || Native.FPDF_GetPageCount(source) != count)
                throw new InvalidDataException($"虚拟打印第 {part.First} 至 {part.Last} 页不完整。");
            for (var index = 0; index < count; index++)
            {
                var sheet = sheets[part.First - 1 + index];
                if (Native.FPDF_GetPageSizeByIndexF(source, index, out var size) == 0 ||
                    Math.Abs(size.Width - sheet.WidthMm * 72d / 25.4d) > 1 ||
                    Math.Abs(size.Height - sheet.HeightMm * 72d / 25.4d) > 1)
                    throw new InvalidDataException($"虚拟打印第 {part.First + index} 页纸幅或方向不符。");
            }
            // PDFium 复制整页和资源，保留原有文字、孔表符号及矢量图形。
            if (Native.FPDF_ImportPages(result, source, IntPtr.Zero, part.First - 1) == 0)
                throw new InvalidDataException($"无法合并虚拟打印第 {part.First} 至 {part.Last} 页。");
        }
        finally
        {
            if (source != IntPtr.Zero) Native.FPDF_CloseDocument(source);
            pin.Free();
        }
    }

    private static void Save(IntPtr document, string path)
    {
        using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        var buffer = new byte[64 * 1024];
        IOException writeError = null;
        Native.WriteBlock write = (_, data, size) =>
        {
            try
            {
                for (long offset = 0; offset < size;)
                {
                    var length = (int)Math.Min(buffer.Length, size - offset);
                    Marshal.Copy(new IntPtr(data.ToInt64() + offset), buffer, 0, length);
                    stream.Write(buffer, 0, length);
                    offset += length;
                }
                return 1;
            }
            catch (IOException error) { writeError = error; return 0; }
        };
        var writer = new Native.FileWriter { Version = 1, Write = write };
        var saved = Native.FPDF_SaveAsCopy(document, ref writer, 2);
        GC.KeepAlive(write);
        if (saved == 0 || writeError != null) throw new IOException("无法保存合并后的图纸 PDF。", writeError);
    }

    private static class Native
    {
        private const string Pdfium = "pdfium.dll";

        [StructLayout(LayoutKind.Sequential)]
        internal struct PageSize { internal float Width; internal float Height; }

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate int WriteBlock(IntPtr writer, IntPtr data, uint size);

        [StructLayout(LayoutKind.Sequential)]
        internal struct FileWriter { internal int Version; internal WriteBlock Write; }

        [DllImport(Pdfium, CallingConvention = CallingConvention.Cdecl)]
        internal static extern void FPDF_InitLibrary();
        [DllImport(Pdfium, CallingConvention = CallingConvention.Cdecl)]
        internal static extern void FPDF_DestroyLibrary();
        [DllImport(Pdfium, CallingConvention = CallingConvention.Cdecl)]
        internal static extern IntPtr FPDF_CreateNewDocument();
        [DllImport(Pdfium, CallingConvention = CallingConvention.Cdecl)]
        internal static extern IntPtr FPDF_LoadMemDocument64(IntPtr data, UIntPtr size, IntPtr password);
        [DllImport(Pdfium, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int FPDF_GetPageCount(IntPtr document);
        [DllImport(Pdfium, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int FPDF_GetPageSizeByIndexF(IntPtr document, int index, out PageSize size);
        [DllImport(Pdfium, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int FPDF_ImportPages(IntPtr document, IntPtr source, IntPtr pageRange, int index);
        [DllImport(Pdfium, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int FPDF_SaveAsCopy(IntPtr document, ref FileWriter writer, uint flags);
        [DllImport(Pdfium, CallingConvention = CallingConvention.Cdecl)]
        internal static extern void FPDF_CloseDocument(IntPtr document);
    }
}
