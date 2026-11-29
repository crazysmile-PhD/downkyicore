namespace DownKyi.Core.BiliApi.VideoStream;

public class PlaybackUnavailableException : InvalidOperationException
{
    public PlaybackUnavailableException()
    {
    }

    public PlaybackUnavailableException(string message)
        : base(message)
    {
    }

    public PlaybackUnavailableException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
