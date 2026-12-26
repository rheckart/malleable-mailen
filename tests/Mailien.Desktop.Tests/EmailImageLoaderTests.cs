using System;
using System.Buffers.Binary;
using Mailien.Desktop.Components;
using Xunit;

namespace Mailien.Desktop.Tests;

public sealed class EmailImageLoaderTests
{
    [Fact]
    public void TryReadImageDimensions_Png_ReadsBigEndianDimensions()
    {
        byte[] png = new byte[24];
        byte[] sig = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        sig.CopyTo(png, 0);
        BinaryPrimitives.WriteInt32BigEndian(png.AsSpan(16, 4), 640);
        BinaryPrimitives.WriteInt32BigEndian(png.AsSpan(20, 4), 480);

        Assert.True(EmailImageLoader.TryReadImageDimensions(png, out int w, out int h));
        Assert.Equal(640, w);
        Assert.Equal(480, h);
    }

    [Theory]
    [InlineData("GIF87a")]
    [InlineData("GIF89a")]
    public void TryReadImageDimensions_Gif_ReadsLittleEndianDimensions(string header)
    {
        byte[] gif = new byte[10];
        System.Text.Encoding.ASCII.GetBytes(header).CopyTo(gif, 0);
        BinaryPrimitives.WriteUInt16LittleEndian(gif.AsSpan(6, 2), 320);
        BinaryPrimitives.WriteUInt16LittleEndian(gif.AsSpan(8, 2), 200);

        Assert.True(EmailImageLoader.TryReadImageDimensions(gif, out int w, out int h));
        Assert.Equal(320, w);
        Assert.Equal(200, h);
    }

    [Theory]
    [InlineData(1024, 768, true, 1024, 768)]
    [InlineData(1024, -768, true, 1024, 768)]
    [InlineData(1024, int.MinValue, false, 0, 0)]
    public void TryReadImageDimensions_Bmp_HandlesSignedHeightAndIntMinValue(int rawW, int rawH, bool expectedOk, int expectedW, int expectedH)
    {
        byte[] bmp = new byte[26];
        bmp[0] = (byte)'B';
        bmp[1] = (byte)'M';
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(18, 4), rawW);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(22, 4), rawH);

        Assert.Equal(expectedOk, EmailImageLoader.TryReadImageDimensions(bmp, out int w, out int h));
        if (expectedOk)
        {
            Assert.Equal(expectedW, w);
            Assert.Equal(expectedH, h);
        }
    }

    [Fact]
    public void TryReadImageDimensions_Webp_Vp8x_Vp8l_Vp8_AndUnknownChunk()
    {
        static byte[] MakeWebpBase(string fourCc)
        {
            byte[] buf = new byte[30];
            System.Text.Encoding.ASCII.GetBytes("RIFF").CopyTo(buf, 0);
            System.Text.Encoding.ASCII.GetBytes("WEBP").CopyTo(buf, 8);
            System.Text.Encoding.ASCII.GetBytes(fourCc).CopyTo(buf, 12);
            return buf;
        }

        // VP8X: 24-bit width-1 at 24..27, height-1 at 27..30
        byte[] vp8x = MakeWebpBase("VP8X");
        vp8x[24] = 0xFF;
        vp8x[25] = 0x03; // 1023 + 1 = 1024
        vp8x[27] = 0xFF;
        vp8x[28] = 0x01; // 511 + 1 = 512
        Assert.True(EmailImageLoader.TryReadImageDimensions(vp8x, out int wx, out int hx));
        Assert.Equal(1024, wx);
        Assert.Equal(512, hx);

        // VP8L: 0x2F signature at 20, packed 14-bit w-1 & h-1 at 21..25
        byte[] vp8l = MakeWebpBase("VP8L");
        vp8l[20] = 0x2F;
        uint packed = (800 - 1) | ((600 - 1) << 14);
        BinaryPrimitives.WriteUInt32LittleEndian(vp8l.AsSpan(21, 4), packed);
        Assert.True(EmailImageLoader.TryReadImageDimensions(vp8l, out int wl, out int hl));
        Assert.Equal(800, wl);
        Assert.Equal(600, hl);

        // VP8 lossy: start code 9D 01 2A at 23..26, 14-bit w/h at 26..30
        byte[] vp8 = MakeWebpBase("VP8 ");
        vp8[23] = 0x9D;
        vp8[24] = 0x01;
        vp8[25] = 0x2A;
        BinaryPrimitives.WriteUInt16LittleEndian(vp8.AsSpan(26, 2), 1280 | 0x4000);
        BinaryPrimitives.WriteUInt16LittleEndian(vp8.AsSpan(28, 2), 720 | 0x8000);
        Assert.True(EmailImageLoader.TryReadImageDimensions(vp8, out int wv, out int hv));
        Assert.Equal(1280, wv);
        Assert.Equal(720, hv);

        // Unknown chunk
        byte[] unknown = MakeWebpBase("VP8Z");
        Assert.False(EmailImageLoader.TryReadImageDimensions(unknown, out _, out _));
    }

    [Theory]
    [InlineData(0xC0)] // SOF0
    [InlineData(0xC2)] // SOF2 progressive
    public void TryReadImageDimensions_Jpeg_SkipsApp0AndStandaloneMarkers_AndReadsSof(byte sofMarker)
    {
        byte[] jpeg =
        [
            0xFF, 0xD8,             // SOI
            0xFF, 0xD0,             // RST0 standalone marker
            0xFF, 0xE0, 0x00, 0x04, 0x01, 0x02, // APP0 segment (length 4)
            0xFF, sofMarker, 0x00, 0x0B, 0x08,  // SOF header (length 11, precision 8)
            0x01, 0xE0,             // height = 480
            0x02, 0x80,             // width = 640
            0x03, 0x01, 0x11, 0x00, 0x00
        ];

        Assert.True(EmailImageLoader.TryReadImageDimensions(jpeg, out int w, out int h));
        Assert.Equal(640, w);
        Assert.Equal(480, h);
    }

    [Fact]
    public void TryReadImageDimensions_InvalidTruncatedAndZeroDimensions_ReturnFalse()
    {
        Assert.False(EmailImageLoader.TryReadImageDimensions([], out _, out _));
        Assert.False(EmailImageLoader.TryReadImageDimensions([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x00], out _, out _));
        Assert.False(EmailImageLoader.TryReadImageDimensions([0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07, 0x08, 0x09, 0x0A], out _, out _));

        // PNG with zero width
        byte[] zeroPng = new byte[24];
        byte[] sig = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        sig.CopyTo(zeroPng, 0);
        BinaryPrimitives.WriteInt32BigEndian(zeroPng.AsSpan(20, 4), 100);
        Assert.False(EmailImageLoader.TryReadImageDimensions(zeroPng, out _, out _));

        // Truncated JPEG segment + SOS terminator
        byte[] truncJpeg = [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0xFF, 0x01, 0x02, 0x03, 0x04];
        Assert.False(EmailImageLoader.TryReadImageDimensions(truncJpeg, out _, out _));

        byte[] sosJpeg = [0xFF, 0xD8, 0xFF, 0xDA, 0x00, 0x04, 0x00, 0x00, 0x00, 0x00];
        Assert.False(EmailImageLoader.TryReadImageDimensions(sosJpeg, out _, out _));
    }
}
