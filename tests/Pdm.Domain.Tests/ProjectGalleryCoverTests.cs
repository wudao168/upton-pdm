using System.Buffers.Binary;
using Upton.Pdm.Infrastructure;

namespace Upton.Pdm.Domain.Tests;

public sealed class ProjectGalleryCoverTests
{
    [Fact]
    public void GalleryCoverDrawsHdOriginalPixelsAndAppliesExifOrientation()
    {
        if (!OperatingSystem.IsWindows()) return;
        var directory = Path.Combine(Path.GetTempPath(), $"pdm-gallery-hd-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var sourcePath = Path.Combine(directory, "landscape.bmp");
            File.WriteAllBytes(sourcePath, Bitmap(1920, 1280));
            var cover = ProjectMediaThumbnailRenderer.TryCreate(sourcePath, directory, true, default);
            Assert.NotNull(cover);
            Assert.Equal((1280, 853), JpegSize(cover));

            var sourceJpeg = Path.Combine(directory, "portrait.jpg");
            // TIFF orientation 6 marks landscape pixels as a 90° clockwise portrait.
            byte[] exif = [0xff, 0xe1, 0x00, 0x22, 0x45, 0x78, 0x69, 0x66, 0, 0,
                0x49, 0x49, 0x2a, 0, 8, 0, 0, 0, 1, 0, 0x12, 0x01, 3, 0, 1, 0, 0, 0,
                6, 0, 0, 0, 0, 0, 0, 0];
            File.WriteAllBytes(sourceJpeg, [.. cover.AsSpan(0, 2), .. exif, .. cover.AsSpan(2)]);
            var portrait = ProjectMediaThumbnailRenderer.TryCreate(sourceJpeg, directory, true, default);
            Assert.NotNull(portrait);
            Assert.Equal((853, 1280), JpegSize(portrait));
        }
        finally { Directory.Delete(directory, true); }
    }

    private static byte[] Bitmap(int width, int height)
    {
        const int headerSize = 54;
        var pixels = new byte[headerSize + width * height * 3];
        pixels[0] = (byte)'B'; pixels[1] = (byte)'M';
        BinaryPrimitives.WriteInt32LittleEndian(pixels.AsSpan(2), pixels.Length);
        BinaryPrimitives.WriteInt32LittleEndian(pixels.AsSpan(10), headerSize);
        BinaryPrimitives.WriteInt32LittleEndian(pixels.AsSpan(14), 40);
        BinaryPrimitives.WriteInt32LittleEndian(pixels.AsSpan(18), width);
        BinaryPrimitives.WriteInt32LittleEndian(pixels.AsSpan(22), height);
        BinaryPrimitives.WriteUInt16LittleEndian(pixels.AsSpan(26), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(pixels.AsSpan(28), 24);
        pixels.AsSpan(headerSize, (pixels.Length - headerSize) / 2).Fill(190);
        return pixels;
    }

    private static (int Width, int Height) JpegSize(byte[] bytes)
    {
        for (var offset = 2; offset < bytes.Length - 9; )
        {
            Assert.Equal(0xff, bytes[offset++]);
            var marker = bytes[offset++];
            if (marker is 0xc0 or 0xc1 or 0xc2)
                return (BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(offset + 5)), BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(offset + 3)));
            offset += BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(offset));
        }
        throw new InvalidDataException("JPEG 缺少有效的帧尺寸。");
    }
}
