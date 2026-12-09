using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Upton.Pdm.Infrastructure;

[SupportedOSPlatform("windows")]
internal static class WindowsMediaVideoFrame
{
    private const uint VideoStream = 0xfffffffc;
    private const uint AllStreams = 0xfffffffe;
    private const uint MediaSource = 0xffffffff;
    private const int MaximumPixels = 33_177_600;
    private static readonly Guid EnableVideoProcessing = new("fb394f3d-ccf1-42ee-bbb3-f9b845d5681d");
    private static readonly Guid MajorType = new("48eba18e-f8c9-4687-bf11-0a74c9f96a8f");
    private static readonly Guid Subtype = new("f7e34c9a-42e8-4714-b74b-cb29d72c35e5");
    private static readonly Guid Video = new("73646976-0000-0010-8000-00aa00389b71");
    private static readonly Guid Rgb32 = new("00000016-0000-0010-8000-00aa00389b71");
    private static readonly Guid FrameSize = new("1652c33d-d6b2-4012-b834-72030849a37d");
    private static readonly Guid DefaultStride = new("644b4e48-1e02-4516-b0eb-c01ca9d49ac6");
    private static readonly Guid MinimumDisplayAperture = new("d7388766-18fe-48c6-a177-ee894867c8c4");
    private static readonly Guid GeometricAperture = new("66758743-7e5f-400d-980a-aa8596c85696");
    private static readonly Guid Duration = new("6c990d33-bb8e-477a-8598-0d5d96fcd88a");
    private static readonly Guid Buffer2D = new("7dc9d5f9-9ed9-44ec-9bbf-0600bb589fbb");

    // IUnknown is followed by each interface's documented methods. IMFMediaType and
    // IMFSample also include the 30 IMFAttributes methods before their own methods.
    private static class Slot
    {
        public const int GetUInt32 = 7, GetUInt64 = 8, GetBlob = 15, SetUInt32 = 21, SetGuid = 24;
        public const int SelectStream = 4, GetMediaType = 6, SetMediaType = 7, Seek = 8, ReadSample = 9, GetPresentationAttribute = 12;
        public const int ConvertToContiguousBuffer = 41;
        public const int Lock = 3, Unlock = 4;
    }

    public static bool TryRead(string path, Func<int, int, int, nint, bool> render, CancellationToken ct)
    {
        var apartment = CoInitializeEx(0, 0);
        if (apartment < 0) return false;
        try
        {
            if (MFStartup(0x00020070, 0) < 0) return false;
            nint attributes = 0, reader = 0, output = 0;
            try
            {
                if (MFCreateAttributes(out attributes, 1) < 0
                    || Bind<SetUInt32>(attributes, Slot.SetUInt32)(attributes, in EnableVideoProcessing, 1) < 0
                    || MFCreateSourceReaderFromURL(path, attributes, out reader) < 0
                    || Bind<SelectStream>(reader, Slot.SelectStream)(reader, AllStreams, 0) < 0
                    || Bind<SelectStream>(reader, Slot.SelectStream)(reader, VideoStream, 1) < 0
                    || MFCreateMediaType(out output) < 0
                    || Bind<SetGuid>(output, Slot.SetGuid)(output, in MajorType, in Video) < 0
                    || Bind<SetGuid>(output, Slot.SetGuid)(output, in Subtype, in Rgb32) < 0
                    || Bind<SetMediaType>(reader, Slot.SetMediaType)(reader, VideoStream, 0, output) < 0) return false;
                var initialSize = ReadInitialDimensions(reader);
                SeekPastOpening(reader);
                for (var attempt = 0; attempt < 32; attempt++)
                {
                    ct.ThrowIfCancellationRequested();
                    var status = Bind<ReadSample>(reader, Slot.ReadSample)(reader, VideoStream, 0, out _, out var flags, out _, out var sample);
                    try
                    {
                        if (status < 0 || (flags & 3) != 0) break;
                        if (sample != 0) return RenderSample(reader, sample, initialSize, render);
                    }
                    finally { Release(sample); }
                }
                return false;
            }
            finally
            {
                Release(output); Release(reader); Release(attributes);
                MFShutdown();
            }
        }
        finally { CoUninitialize(); }
    }

    private static void SeekPastOpening(nint reader)
    {
        if (Bind<GetPresentationAttribute>(reader, Slot.GetPresentationAttribute)(reader, MediaSource, in Duration, out var duration) < 0) return;
        try
        {
            if (duration.Type is not (20 or 21) || duration.Value <= 0) return;
            var position = new PropVariant { Type = 20, Value = Math.Min(TimeSpan.FromSeconds(3).Ticks, duration.Value / 4) };
            var format = Guid.Empty;
            _ = Bind<Seek>(reader, Slot.Seek)(reader, in format, in position);
        }
        finally { PropVariantClear(ref duration); }
    }

    private static (int Width, int Height) ReadInitialDimensions(nint reader)
    {
        if (Bind<GetMediaType>(reader, Slot.GetMediaType)(reader, VideoStream, out var type) < 0) return default;
        try { return ReadDimensions(type); }
        finally { Release(type); }
    }

    private static (int Width, int Height) ReadDimensions(nint type) =>
        Bind<GetUInt64>(type, Slot.GetUInt64)(type, in FrameSize, out var dimensions) >= 0
            ? ((int)(dimensions >> 32), (int)(dimensions & uint.MaxValue)) : default;

    private static bool RenderSample(nint reader, nint sample, (int Width, int Height) initialSize, Func<int, int, int, nint, bool> render)
    {
        if (Bind<GetMediaType>(reader, Slot.GetMediaType)(reader, VideoStream, out var type) < 0) return false;
        int width, height;
        int? declaredStride;
        VideoArea area;
        try
        {
            (width, height) = ReadDimensions(type);
            if (width <= 0 || height <= 0 || (long)width * height > MaximumPixels) return false;
            area = DisplayArea(type, width, height, initialSize);
            declaredStride = Bind<GetUInt32>(type, Slot.GetUInt32)(type, in DefaultStride, out var field) >= 0
                ? unchecked((int)field) : null;
        }
        finally { Release(type); }

        bool Draw(nint scan0, int stride) => render(area.Width, area.Height, stride, scan0 + (nint)((long)area.Y * stride + area.X * 4L));
        if (Bind<ToBuffer>(sample, Slot.ConvertToContiguousBuffer)(sample, out var buffer) < 0) return false;
        try
        {
            var iid = Buffer2D;
            if (Marshal.QueryInterface(buffer, in iid, out var buffer2d) >= 0)
            {
                try
                {
                    if (Bind<Lock2D>(buffer2d, Slot.Lock)(buffer2d, out var pixels, out var stride) < 0) return false;
                    try { return Math.Abs((long)stride) >= (long)width * 4 && Draw(pixels, stride); }
                    finally { Bind<Unlock>(buffer2d, Slot.Unlock)(buffer2d); }
                }
                finally { Release(buffer2d); }
            }

            if (Bind<Lock>(buffer, Slot.Lock)(buffer, out var data, out _, out var length) < 0) return false;
            try
            {
                var stride = declaredStride.GetValueOrDefault();
                if (declaredStride is null && MFGetStrideForBitmapInfoHeader(22, (uint)width, out stride) < 0) return false;
                var rowBytes = (long)width * 4;
                if (Math.Abs((long)stride) < rowBytes || length < Math.Abs((long)stride) * (height - 1) + rowBytes) return false;
                var scan0 = stride < 0 ? data - (nint)((long)(height - 1) * stride) : data;
                return Draw(scan0, stride);
            }
            finally { Bind<Unlock>(buffer, Slot.Unlock)(buffer); }
        }
        finally { Release(buffer); }
    }

    private static VideoArea DisplayArea(nint type, int width, int height, (int Width, int Height) initialSize)
    {
        bool Read(in Guid key, out VideoArea area) => Bind<GetVideoArea>(type, Slot.GetBlob)(type, in key, out area, 16, out var length) >= 0
            && length == 16 && area.X >= 0 && area.Y >= 0 && area.Width > 0 && area.Height > 0
            && area.XFraction == 0 && area.YFraction == 0 && area.Width <= width - area.X && area.Height <= height - area.Y;

        if (Read(in MinimumDisplayAperture, out var display) || Read(in GeometricAperture, out display)) return display;
        // Some decoders expose only the aligned surface size after the first sample.
        // Keep the original picture dimensions when the change is only codec padding.
        if (initialSize.Width > 0 && initialSize.Height > 0
            && width - initialSize.Width is >= 0 and < 16 && height - initialSize.Height is >= 0 and < 16)
            return new() { Width = initialSize.Width, Height = initialSize.Height };
        return new() { Width = width, Height = height };
    }

    private static T Bind<T>(nint instance, int slot) where T : Delegate =>
        Marshal.GetDelegateForFunctionPointer<T>(Marshal.ReadIntPtr(Marshal.ReadIntPtr(instance), slot * IntPtr.Size));

    private static void Release(nint instance) { if (instance != 0) Marshal.Release(instance); }

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct PropVariant { [FieldOffset(0)] public ushort Type; [FieldOffset(8)] public long Value; }

    [StructLayout(LayoutKind.Sequential)]
    private struct VideoArea { public ushort XFraction; public short X; public ushort YFraction; public short Y; public int Width, Height; }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int GetUInt32(nint self, in Guid key, out uint value);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int GetUInt64(nint self, in Guid key, out ulong value);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int GetVideoArea(nint self, in Guid key, out VideoArea area, uint size, out uint written);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int SetUInt32(nint self, in Guid key, uint value);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int SetGuid(nint self, in Guid key, in Guid value);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int SelectStream(nint self, uint stream, int selected);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int GetMediaType(nint self, uint stream, out nint type);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int SetMediaType(nint self, uint stream, nint reserved, nint type);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int Seek(nint self, in Guid format, in PropVariant position);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int ReadSample(nint self, uint stream, uint control, out uint actual, out uint flags, out long time, out nint sample);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int GetPresentationAttribute(nint self, uint stream, in Guid key, out PropVariant value);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int ToBuffer(nint self, out nint buffer);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int Lock(nint self, out nint pixels, out uint capacity, out uint length);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int Lock2D(nint self, out nint pixels, out int stride);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int Unlock(nint self);

    [DllImport("ole32.dll")] private static extern int CoInitializeEx(nint reserved, uint mode);
    [DllImport("ole32.dll")] private static extern void CoUninitialize();
    [DllImport("ole32.dll")] private static extern int PropVariantClear(ref PropVariant value);
    [DllImport("mfplat.dll")] private static extern int MFStartup(int version, uint flags);
    [DllImport("mfplat.dll")] private static extern int MFShutdown();
    [DllImport("mfplat.dll")] private static extern int MFCreateAttributes(out nint attributes, uint count);
    [DllImport("mfplat.dll")] private static extern int MFCreateMediaType(out nint mediaType);
    [DllImport("mfplat.dll")] private static extern int MFGetStrideForBitmapInfoHeader(uint format, uint width, out int stride);
    [DllImport("mfreadwrite.dll", CharSet = CharSet.Unicode)]
    private static extern int MFCreateSourceReaderFromURL(string url, nint attributes, out nint reader);
}
