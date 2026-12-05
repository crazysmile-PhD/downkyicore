using System;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace DownKyi.CustomControl;

internal static class FrameRegionSnapshot
{
    public static byte[] CopyBgra(Bitmap source, PixelRect region)
    {
        ArgumentNullException.ThrowIfNull(source);
        var size = source.PixelSize;
        if (region.X < 0 || region.Y < 0 || region.Width <= 0 || region.Height <= 0 ||
            (long)region.X + region.Width > size.Width || (long)region.Y + region.Height > size.Height)
            throw new ArgumentOutOfRangeException(nameof(region));

        var stride = checked(region.Width * 4);
        var result = new byte[checked(stride * region.Height)];
        if (source is WriteableBitmap writeable)
        {
            using var locked = writeable.Lock();
            if (locked.Format == PixelFormat.Bgra8888)
            {
                CopyRows(locked.Address, locked.RowBytes, region, result, stride);
                return result;
            }
        }

        using var normalized = new WriteableBitmap(size, new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Opaque);
        using var buffer = normalized.Lock();
        source.CopyPixels(buffer);
        CopyRows(buffer.Address, buffer.RowBytes, region, result, stride);
        return result;
    }

    internal static void CopyRows(IntPtr address, int rowBytes, PixelRect region, byte[] destination, int stride)
    {
        for (var y = 0; y < region.Height; y++)
        {
            var offset = checked((region.Y + y) * rowBytes + region.X * 4);
            Marshal.Copy(IntPtr.Add(address, offset), destination, y * stride, stride);
        }
    }
}
