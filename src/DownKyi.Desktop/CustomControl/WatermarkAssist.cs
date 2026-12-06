namespace DownKyi.CustomControl;

internal static class WatermarkAssist
{
    internal const int MaxRegionPixels = 4_000_000;

    internal static bool IsSupportedRegion(int width, int height) =>
        width >= 3 && height >= 3 && (long)width * height <= MaxRegionPixels;

    public static byte[]? Detect(byte[] bgra, int width, int height, int stride,
        int x, int y, int regionWidth, int regionHeight, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (bgra == null || width <= 0 || height <= 0 || stride < (long)width * 4 ||
            (long)stride * height > bgra.Length || (long)width * height > int.MaxValue ||
            regionWidth <= 0 || regionHeight <= 0) return null;

        var left = Math.Clamp((long)x, 0, width);
        var top = Math.Clamp((long)y, 0, height);
        var right = Math.Clamp((long)x + regionWidth, 0, width);
        var bottom = Math.Clamp((long)y + regionHeight, 0, height);
        var rw = (int)(right - left);
        var rh = (int)(bottom - top);
        if (!IsSupportedRegion(rw, rh)) return null;
        var pixels = new byte[rw * rh];
        var saturation = new byte[pixels.Length];
        var histogram = new int[256];
        var integral = new long[(rw + 1) * (rh + 1)];
        for (var row = 0; row < rh; row++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            long rowSum = 0;
            for (var col = 0; col < rw; col++)
            {
                if ((col & 4095) == 0) cancellationToken.ThrowIfCancellationRequested();
                var p = (int)((top + row) * stride + (left + col) * 4);
                var b = bgra[p]; var g = bgra[p + 1]; var r = bgra[p + 2];
                var gray = (byte)((29 * b + 150 * g + 77 * r) >> 8);
                var index = row * rw + col;
                pixels[index] = gray;
                saturation[index] = (byte)(Math.Max(r, Math.Max(g, b)) - Math.Min(r, Math.Min(g, b)));
                histogram[gray]++;
                rowSum += gray;
                integral[(row + 1) * (rw + 1) + col + 1] = integral[row * (rw + 1) + col + 1] + rowSum;
            }
        }
        var percentile = (int)(pixels.Length * .65);
        var brightness = 0;
        for (var total = 0; brightness < 255; brightness++)
        {
            total += histogram[brightness];
            if (total > percentile) break;
        }
        brightness = Math.Max(155, brightness);
        var candidates = new byte[pixels.Length];
        for (var row = 0; row < rh; row++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var y0 = Math.Max(0, row - 8); var y1 = Math.Min(rh, row + 9);
            for (var col = 0; col < rw; col++)
            {
                if ((col & 4095) == 0) cancellationToken.ThrowIfCancellationRequested();
                var index = row * rw + col;
                if (pixels[index] < brightness || saturation[index] >= 50) continue;
                var x0 = Math.Max(0, col - 8); var x1 = Math.Min(rw, col + 9);
                var sum = integral[y1 * (rw + 1) + x1] - integral[y0 * (rw + 1) + x1]
                    - integral[y1 * (rw + 1) + x0] + integral[y0 * (rw + 1) + x0];
                var area = (x1 - x0) * (y1 - y0);
                if ((long)pixels[index] * area > sum + 12L * area) candidates[index] = 1;
            }
        }

        return FilterComponents(candidates, rw, rh, width, height, (int)left, (int)top, cancellationToken);
    }

    private static byte[]? FilterComponents(byte[] candidates, int rw, int rh, int width, int height, int left, int top,
        CancellationToken cancellationToken)
    {
        var queue = new int[candidates.Length];
        var result = new byte[width * height];
        var kept = 0;
        for (var index = 0; index < candidates.Length; index++)
        {
            if ((index & 4095) == 0) cancellationToken.ThrowIfCancellationRequested();
            if (candidates[index] != 1) continue;
            var head = 0; var tail = 0;
            queue[tail++] = index;
            candidates[index] = 2;
            while (head < tail)
            {
                if ((head & 4095) == 0) cancellationToken.ThrowIfCancellationRequested();
                var current = queue[head++];
                var cy = current / rw; var cx = current % rw;
                for (var dy = -1; dy <= 1; dy++)
                    for (var dx = -1; dx <= 1; dx++)
                    {
                        var nx = cx + dx; var ny = cy + dy;
                        if ((uint)nx >= (uint)rw || (uint)ny >= (uint)rh) continue;
                        var next = ny * rw + nx;
                        if (candidates[next] != 1) continue;
                        candidates[next] = 2;
                        queue[tail++] = next;
                    }
            }
            if (tail < 3) continue;
            for (var i = 0; i < tail; i++)
            {
                if ((i & 4095) == 0) cancellationToken.ThrowIfCancellationRequested();
                var cy = queue[i] / rw; var cx = queue[i] % rw;
                result[(top + cy) * width + left + cx] = 255;
            }
            kept += tail;
        }
        return kept > 0 ? result : null;
    }
}
