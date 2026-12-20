using DownKyi.Application.Media;

namespace DownKyi.Utils;

internal static class FfmpegCompatibilityMessage
{
    public static string Format(FfmpegRuntimeCompatibilityKind kind) => kind switch
    {
        FfmpegRuntimeCompatibilityKind.Libva => DictionaryResource.GetString("DelogoFfmpegLibvaIncompatible",
            "FFmpeg could not load a compatible libva video library. Update libva from your system's official packages; if unavailable, upgrade your distribution, then restart the app."),
        FfmpegRuntimeCompatibilityKind.Glibc => DictionaryResource.GetString("DelogoFfmpegGlibcIncompatible",
            "FFmpeg requires a newer system C or C++ runtime. Update or upgrade your Linux distribution, then restart the app."),
        FfmpegRuntimeCompatibilityKind.MacLibrary => DictionaryResource.GetString("DelogoFfmpegMacIncompatible",
            "FFmpeg could not load a compatible system library. Update the app and macOS, then restart the app."),
        _ => DictionaryResource.GetString("DelogoFfmpegLibraryIncompatible",
            "FFmpeg could not load a required system library. Install or update the required libraries from your system's official packages; if needed, upgrade your system, then restart the app.")
    };
}
