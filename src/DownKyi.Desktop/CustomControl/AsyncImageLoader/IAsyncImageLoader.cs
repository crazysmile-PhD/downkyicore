using System;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Media.Imaging;

namespace DownKyi.CustomControl.AsyncImageLoader;

internal interface IAsyncImageLoader : IDisposable
{
    public Task<Bitmap?> ProvideImageAsync(string url, PixelSize? decodeSize = null, CancellationToken cancellationToken = default);
}
