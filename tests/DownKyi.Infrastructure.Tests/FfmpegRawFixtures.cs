using System.Buffers.Binary;

namespace DownKyi.Infrastructure.Tests;

internal static class FfmpegRawFixtures
{
    internal static async Task<string> VideoAsync(string directory, string color, int frames, CancellationToken token,
        int width = 320, int height = 240)
    {
        var path = Path.Combine(directory, $"fixture-{Guid.NewGuid():N}.rgb");
        var frame = new byte[checked(width * height * 3)];
        for (var y = 0; y < height; y++)
            for (var x = 0; x < width; x++)
            {
                var offset = (y * width + x) * 3;
                frame[offset] = color == "red" ? (byte)220 : (byte)(x % 256);
                frame[offset + 1] = (byte)(y % 256);
                frame[offset + 2] = color == "blue" ? (byte)220 : (byte)((x + y) % 256);
            }

        using var stream = File.Create(path);
        for (var i = 0; i < frames; i++)
        {
            for (var j = 0; j < Math.Min(256, frame.Length); j++) frame[j] = (byte)((i + j) % 256);
            await stream.WriteAsync(frame, token).ConfigureAwait(false);
        }
        return path;
    }

    internal static async Task<string> AudioAsync(string directory, int sampleRate, int seconds, CancellationToken token,
        int channels = 1, bool silence = false)
    {
        var path = Path.Combine(directory, $"fixture-{Guid.NewGuid():N}.pcm");
        var bytes = new byte[checked(sampleRate * seconds * channels * sizeof(short))];
        if (!silence)
            for (var i = 0; i < sampleRate * seconds; i++)
            {
                var sample = (short)(12000 * Math.Sin(2 * Math.PI * 1000 * i / sampleRate));
                for (var channel = 0; channel < channels; channel++)
                    BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan((i * channels + channel) * sizeof(short)), sample);
            }
        await File.WriteAllBytesAsync(path, bytes, token).ConfigureAwait(false);
        return path;
    }
}
