using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Upton.Pdm.Infrastructure;

internal static class ProjectMediaThumbnailRenderer
{
    private const int MaximumSide = 1280;
    private const long MaximumPixels = 60_000_000;
    private static readonly Guid JpegEncoder = new("557cf401-1a04-11d3-9a73-0000f81ef32e");
    private static readonly Guid JpegQuality = new("1D5BE4B5-FA4A-452D-9CDD-5DB35105E7EB");

    public static byte[]? TryCreate(string source, string workingRoot, bool isImage, CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows()) return null;
        var directory = Path.Combine(workingRoot, "gallery-thumbnails");
        var output = Path.Combine(directory, $"{Guid.NewGuid():N}.jpg");
        try
        {
            Directory.CreateDirectory(directory);
            return TryWriteWindowsThumbnail(source, output, isImage, ct) ? File.ReadAllBytes(output) : null;
        }
        catch (Exception error) when (error is ExternalException or IOException or UnauthorizedAccessException or DllNotFoundException or EntryPointNotFoundException) { return null; }
        finally
        {
            try { if (File.Exists(output)) File.Delete(output); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }

    [SupportedOSPlatform("windows")]
    private static bool TryWriteWindowsThumbnail(string source, string output, bool isImage, CancellationToken ct)
    {
        var config = new GdiStartupInput { Version = 1 };
        if (GdiplusStartup(out var session, ref config, 0) != 0) return false;
        try
        {
            if (!isImage) return WindowsMediaVideoFrame.TryRead(source, (width, height, stride, pixels) =>
            {
                if (GdipCreateBitmapFromScan0(width, height, stride, 0x00022009, pixels, out var frame) != 0) return false;
                try { return WriteCover(frame, width, height, output); }
                finally { GdipDisposeImage(frame); }
            }, ct);

            var decodedOriginal = GdipLoadImageFromFile(source, out var image) == 0;
            if (!decodedOriginal && !TryReadShellImage(source, out image)) return false;
            try
            {
                if (decodedOriginal) OrientFromExif(image);
                return GdipGetImageWidth(image, out var width) == 0 && GdipGetImageHeight(image, out var height) == 0
                    && width > 0 && height > 0 && (long)width * height <= MaximumPixels
                    && WriteCover(image, (int)width, (int)height, output);
            }
            finally { GdipDisposeImage(image); }
        }
        finally { GdiplusShutdown(session); }
    }

    private static bool WriteCover(nint image, int width, int height, string output)
    {
        var scale = Math.Min(1, (double)MaximumSide / Math.Max(width, height));
        var targetWidth = Math.Max(1, (int)Math.Round(width * scale));
        var targetHeight = Math.Max(1, (int)Math.Round(height * scale));
        if (GdipCreateBitmapFromScan0(targetWidth, targetHeight, 0, 0x00021808, 0, out var cover) != 0) return false;
        try
        {
            if (GdipGetImageGraphicsContext(cover, out var graphics) != 0) return false;
            try
            {
                if (GdipGraphicsClear(graphics, 0xffffffff) != 0 || GdipSetInterpolationMode(graphics, 7) != 0
                    || GdipSetPixelOffsetMode(graphics, 4) != 0 || GdipDrawImageRectI(graphics, image, 0, 0, targetWidth, targetHeight) != 0) return false;
            }
            finally { GdipDeleteGraphics(graphics); }
            var quality = Marshal.AllocHGlobal(sizeof(int));
            try
            {
                Marshal.WriteInt32(quality, 88);
                var codec = JpegEncoder;
                var parameters = new JpegEncoderParameters { Count = 1, Parameter = new() { Key = JpegQuality, Values = 1, Type = 4, Value = quality } };
                return GdipSaveImageToFile(cover, output, ref codec, ref parameters) == 0;
            }
            finally { Marshal.FreeHGlobal(quality); }
        }
        finally { GdipDisposeImage(cover); }
    }

    private static void OrientFromExif(nint image)
    {
        const uint orientationProperty = 0x112;
        if (GdipGetPropertyItemSize(image, orientationProperty, out var size) != 0 || size is 0 or > 256) return;
        var buffer = Marshal.AllocHGlobal((int)size);
        try
        {
            if (GdipGetPropertyItem(image, orientationProperty, size, buffer) != 0) return;
            var property = Marshal.PtrToStructure<GdiPropertyItem>(buffer);
            if (property.Type != 3 || property.Length < 2 || property.Value == 0) return;
            var rotation = Marshal.ReadInt16(property.Value) switch { 2 => 4, 3 => 2, 4 => 6, 5 => 5, 6 => 1, 7 => 7, 8 => 3, _ => 0 };
            if (rotation != 0) GdipImageRotateFlip(image, rotation);
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    [SupportedOSPlatform("windows")]
    private static bool TryReadShellImage(string path, out nint image)
    {
        image = 0;
        var apartment = CoInitializeEx(0, 0);
        if (apartment < 0) return false;
        IShellItemImageFactory? factory = null;
        nint bitmap = 0;
        try
        {
            var iid = typeof(IShellItemImageFactory).GUID;
            return SHCreateItemFromParsingName(path, 0, ref iid, out factory) == 0 && factory is not null
                && factory.GetImage(new NativeSize(MaximumSide, MaximumSide), 0x00000008, out bitmap) == 0 && bitmap != 0
                && GdipCreateBitmapFromHBITMAP(bitmap, 0, out image) == 0;
        }
        finally
        {
            if (bitmap != 0) DeleteObject(bitmap);
            if (factory is not null) Marshal.FinalReleaseComObject(factory);
            CoUninitialize();
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct GdiStartupInput { public uint Version; public nint DebugCallback; public int BackgroundThread; public int ExternalCodecs; }
    [StructLayout(LayoutKind.Sequential)]
    private struct GdiPropertyItem { public uint Id, Length; public ushort Type; public nint Value; }
    [StructLayout(LayoutKind.Sequential)]
    private struct JpegEncoderParameter { public Guid Key; public uint Values, Type; public nint Value; }
    [StructLayout(LayoutKind.Sequential)]
    private struct JpegEncoderParameters { public uint Count; public JpegEncoderParameter Parameter; }

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct NativeSize(int Width, int Height);

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("BCC18B79-BA16-442F-80C4-8A59C30C463B")]
    private interface IShellItemImageFactory
    {
        [PreserveSig] int GetImage(NativeSize size, uint flags, out nint bitmap);
    }

    [DllImport("gdiplus.dll")] private static extern int GdiplusStartup(out nint token, ref GdiStartupInput input, nint output);
    [DllImport("gdiplus.dll")] private static extern void GdiplusShutdown(nint token);
    [DllImport("gdiplus.dll", CharSet = CharSet.Unicode)] private static extern int GdipLoadImageFromFile(string path, out nint image);
    [DllImport("gdiplus.dll")] private static extern int GdipGetImageWidth(nint image, out uint width);
    [DllImport("gdiplus.dll")] private static extern int GdipGetImageHeight(nint image, out uint height);
    [DllImport("gdiplus.dll")] private static extern int GdipCreateBitmapFromScan0(int width, int height, int stride, int format, nint pixels, out nint bitmap);
    [DllImport("gdiplus.dll")] private static extern int GdipGetImageGraphicsContext(nint image, out nint graphics);
    [DllImport("gdiplus.dll")] private static extern int GdipDeleteGraphics(nint graphics);
    [DllImport("gdiplus.dll")] private static extern int GdipGraphicsClear(nint graphics, uint color);
    [DllImport("gdiplus.dll")] private static extern int GdipSetInterpolationMode(nint graphics, int mode);
    [DllImport("gdiplus.dll")] private static extern int GdipSetPixelOffsetMode(nint graphics, int mode);
    [DllImport("gdiplus.dll")] private static extern int GdipDrawImageRectI(nint graphics, nint image, int x, int y, int width, int height);
    [DllImport("gdiplus.dll")] private static extern int GdipGetPropertyItemSize(nint image, uint id, out uint size);
    [DllImport("gdiplus.dll")] private static extern int GdipGetPropertyItem(nint image, uint id, uint size, nint buffer);
    [DllImport("gdiplus.dll")] private static extern int GdipImageRotateFlip(nint image, int rotation);
    [DllImport("gdiplus.dll", CharSet = CharSet.Unicode)]
    private static extern int GdipSaveImageToFile(nint image, string path, ref Guid codec, ref JpegEncoderParameters parameters);
    [DllImport("gdiplus.dll")] private static extern int GdipDisposeImage(nint image);
    [DllImport("gdiplus.dll")] private static extern int GdipCreateBitmapFromHBITMAP(nint bitmap, nint palette, out nint image);
    [DllImport("ole32.dll")] private static extern int CoInitializeEx(nint reserved, uint mode);
    [DllImport("ole32.dll")] private static extern void CoUninitialize();
    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
    private static extern int SHCreateItemFromParsingName(string path, nint binding, ref Guid iid, out IShellItemImageFactory? factory);
    [DllImport("gdi32.dll")] private static extern int DeleteObject(nint bitmap);
}
