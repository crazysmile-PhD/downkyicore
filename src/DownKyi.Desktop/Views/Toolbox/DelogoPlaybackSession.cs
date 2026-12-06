using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using LibVLCSharp.Shared;

namespace DownKyi.Views.Toolbox;

internal sealed class DelogoPlaybackSession : IAsyncDisposable
{
    private readonly LibVLC _engine;
    private readonly Media _media;
    private readonly MediaPlayer _player;
    private readonly Action<byte[], int, int, int> _publishFrame;
    private readonly object _frameLock = new();
    private readonly byte[] _pixels;
    private readonly IntPtr _allocation;
    private readonly IntPtr _alignedPixels;
    private readonly int _width;
    private readonly int _height;
    private readonly int _stride;
    private int _closed;
    private int _framePending;
    private int _renderEnabled;

    private DelogoPlaybackSession(LibVLC engine, Media media, int width, int height,
        Action<byte[], int, int, int> publishFrame)
    {
        _engine = engine;
        _media = media;
        _width = width;
        _height = height;
        _stride = checked((checked(width * 4) + 31) & ~31);
        var length = checked(_stride * height);
        _pixels = new byte[length];
        _publishFrame = publishFrame;
        _allocation = Marshal.AllocHGlobal(checked(length + 31));
        _alignedPixels = new IntPtr((_allocation.ToInt64() + 31) & ~31L);
        MediaPlayer? player = null;
        try
        {
            player = new MediaPlayer(media);
            player.SetVideoCallbacks(LockFrame, UnlockFrame, DisplayFrame);
            player.SetVideoFormat("RV32", (uint)width, (uint)height, (uint)_stride);
            _player = player;
        }
        catch
        {
            player?.Dispose();
            Marshal.FreeHGlobal(_allocation);
            throw;
        }
    }

    public long Duration => Math.Max(0, _media.Duration);
    public long Position => Math.Max(0, _player.Time);
    public bool IsPlaying => _player.IsPlaying;
    public VLCState State => _player.State;

    public static Task<DelogoPlaybackSession> CreateAsync(string path, int width, int height,
        Action<byte[], int, int, int> publishFrame, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        ArgumentNullException.ThrowIfNull(publishFrame);
        return Task.Run(() => CreateCoreAsync(path, width, height, publishFrame, cancellationToken), cancellationToken);
    }

    private static async Task<DelogoPlaybackSession> CreateCoreAsync(string path, int width, int height,
        Action<byte[], int, int, int> publishFrame, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        LibVLCSharp.Shared.Core.Initialize();
        var engine = new LibVLC("--no-video-title-show", "--quiet");
        Media? media = null;
        try
        {
            media = new Media(engine, path, FromType.FromPath);
            var status = await media.Parse(MediaParseOptions.ParseLocal, 15000, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (status != MediaParsedStatus.Done || media.Duration <= 0)
                throw new InvalidOperationException("The video duration could not be read.");
            return new DelogoPlaybackSession(engine, media, width, height, publishFrame);
        }
        catch
        {
            media?.Dispose();
            engine.Dispose();
            throw;
        }
    }

    public void SetRendering(bool enabled) => Volatile.Write(ref _renderEnabled, enabled ? 1 : 0);
    public bool Play() => _player.Play();
    public void Pause() => _player.SetPause(true);
    public void Resume() => _player.SetPause(false);
    public void Seek(long milliseconds) => _player.Time = milliseconds;

    public Task CloseAsync() => DisposeAsync().AsTask();

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0) return;
        try
        {
            await Task.Run(_player.Stop).ConfigureAwait(false);
        }
        finally
        {
            _player.Dispose();
            _media.Dispose();
            _engine.Dispose();
            Marshal.FreeHGlobal(_allocation);
        }
    }

    private IntPtr LockFrame(IntPtr opaque, IntPtr planes)
    {
        Monitor.Enter(_frameLock);
        Marshal.WriteIntPtr(planes, _alignedPixels);
        return IntPtr.Zero;
    }

    private void UnlockFrame(IntPtr opaque, IntPtr picture, IntPtr planes)
    {
        Monitor.Exit(_frameLock);
    }

    private void DisplayFrame(IntPtr opaque, IntPtr picture)
    {
        if (Volatile.Read(ref _closed) != 0 || Volatile.Read(ref _renderEnabled) == 0 ||
            Interlocked.Exchange(ref _framePending, 1) != 0) return;
        try
        {
            lock (_frameLock)
            {
                if (Volatile.Read(ref _closed) != 0 || Volatile.Read(ref _renderEnabled) == 0)
                {
                    Interlocked.Exchange(ref _framePending, 0);
                    return;
                }
                Marshal.Copy(_alignedPixels, _pixels, 0, _pixels.Length);
            }
            Dispatcher.UIThread.Post(PublishFrame, DispatcherPriority.Render);
        }
        catch (InvalidOperationException e)
        {
            Interlocked.Exchange(ref _framePending, 0);
            Trace.TraceError("Could not dispatch a preview frame: {0}", e.Message);
        }
    }

    private void PublishFrame()
    {
        try
        {
            if (Volatile.Read(ref _closed) != 0 || Volatile.Read(ref _renderEnabled) == 0) return;
            _publishFrame(_pixels, _width, _height, _stride);
        }
        finally
        {
            Interlocked.Exchange(ref _framePending, 0);
        }
    }
}
