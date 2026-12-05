using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Headless;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using DownKyi.CustomControl;

namespace DownKyi.Desktop.Tests;

public sealed class FrameRegionSnapshotTests
{
    [Fact]
    public void CopiesRequestedPixelsWithPaddedSourceRows()
    {
        const int rowBytes = 32;
        var pixels = new byte[rowBytes * 4];
        for (var y = 0; y < 4; y++)
            for (var x = 0; x < 6; x++)
                pixels[y * rowBytes + x * 4] = (byte)(x + y * 10);

        var handle = GCHandle.Alloc(pixels, GCHandleType.Pinned);
        try
        {
            var region = new byte[3 * 2 * 4];
            FrameRegionSnapshot.CopyRows(handle.AddrOfPinnedObject(), rowBytes, new PixelRect(2, 1, 3, 2), region, 3 * 4);

            Assert.Equal((byte)12, region[0]);
            Assert.Equal((byte)14, region[8]);
            Assert.Equal((byte)22, region[12]);
            Assert.Equal((byte)24, region[20]);
        }
        finally
        {
            handle.Free();
        }
    }

    [AvaloniaFact]
    public void RejectsRegionsOutsideFrame()
    {
        using var frame = new WriteableBitmap(new PixelSize(6, 4), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Opaque);
        Assert.Throws<ArgumentOutOfRangeException>(() => FrameRegionSnapshot.CopyBgra(frame, new PixelRect(5, 0, 2, 1)));
    }
}
