using System.Collections.Immutable;
using DownKyi.Application.FileName;
using DownKyi.Application.Settings;
using DownKyi.Infrastructure.Settings.Models;
using Riok.Mapperly.Abstractions;

namespace DownKyi.Infrastructure.Settings;

[Mapper(
    IncludedMembers = MemberVisibility.Public | MemberVisibility.Accessible,
    EnabledConversions = MappingConversionType.ImplicitCast,
    RequiredMappingStrategy = RequiredMappingStrategy.Both)]
internal static partial class SettingsSnapshotModelMapper
{
    public static ApplicationSettings ToSnapshot(AppSettings settings, string missingSaveVideoRootPath)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(missingSaveVideoRootPath);
        var video = MapVideo(
            settings.Video,
            settings.Video.SaveVideoRootPath ?? missingSaveVideoRootPath,
            MapContent(settings.Video.VideoContent ?? new VideoContentSettings()));
        return MapSnapshot(settings, video);
    }

    public static AppSettings ToModel(ApplicationSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return MapModel(settings);
    }

    [MapperIgnoreSource(nameof(AppSettings.Video))]
    [MapProperty(nameof(AppSettings.UserInfo), nameof(ApplicationSettings.User))]
    [MapProperty(nameof(AppSettings.WindowSettings), nameof(ApplicationSettings.Window))]
    private static partial ApplicationSettings MapSnapshot(AppSettings settings, VideoApplicationSettings video);

    [MapProperty(nameof(ApplicationSettings.User), nameof(AppSettings.UserInfo))]
    [MapProperty(nameof(ApplicationSettings.Window), nameof(AppSettings.WindowSettings))]
    private static partial AppSettings MapModel(ApplicationSettings settings);

    [MapperIgnoreSource(nameof(VideoSettings.SaveVideoRootPath))]
    [MapperIgnoreSource(nameof(VideoSettings.VideoContent))]
    private static partial VideoApplicationSettings MapVideo(
        VideoSettings settings, string saveVideoRootPath, VideoContentApplicationSettings content);

    private static partial VideoContentApplicationSettings MapContent(VideoContentSettings settings);

    [MapProperty(nameof(VideoApplicationSettings.Content), nameof(VideoSettings.VideoContent))]
    private static partial VideoSettings MapVideoModel(VideoApplicationSettings settings);

    [MapProperty(nameof(DanmakuSettings.DanmakuTopFilter), nameof(DanmakuApplicationSettings.TopFilter))]
    [MapProperty(nameof(DanmakuSettings.DanmakuBottomFilter), nameof(DanmakuApplicationSettings.BottomFilter))]
    [MapProperty(nameof(DanmakuSettings.DanmakuScrollFilter), nameof(DanmakuApplicationSettings.ScrollFilter))]
    [MapProperty(nameof(DanmakuSettings.DanmakuRemoveEmojiAndSpecialCharacters), nameof(DanmakuApplicationSettings.RemoveEmojiAndSpecialCharacters))]
    [MapProperty(nameof(DanmakuSettings.DanmakuBlockedKeywords), nameof(DanmakuApplicationSettings.BlockedKeywords))]
    [MapProperty(nameof(DanmakuSettings.DanmakuBlockedSenderUids), nameof(DanmakuApplicationSettings.BlockedSenderUids))]
    [MapProperty(nameof(DanmakuSettings.IsCustomDanmakuResolution), nameof(DanmakuApplicationSettings.IsCustomResolution))]
    [MapProperty(nameof(DanmakuSettings.DanmakuScreenWidth), nameof(DanmakuApplicationSettings.ScreenWidth))]
    [MapProperty(nameof(DanmakuSettings.DanmakuScreenHeight), nameof(DanmakuApplicationSettings.ScreenHeight))]
    [MapProperty(nameof(DanmakuSettings.DanmakuFontName), nameof(DanmakuApplicationSettings.FontName))]
    [MapProperty(nameof(DanmakuSettings.DanmakuFontSize), nameof(DanmakuApplicationSettings.FontSize))]
    [MapProperty(nameof(DanmakuSettings.DanmakuLineCount), nameof(DanmakuApplicationSettings.LineCount))]
    [MapProperty(nameof(DanmakuSettings.DanmakuLayoutAlgorithm), nameof(DanmakuApplicationSettings.LayoutAlgorithm))]
    private static partial DanmakuApplicationSettings MapDanmaku(DanmakuSettings settings);

    [MapProperty(nameof(DanmakuApplicationSettings.TopFilter), nameof(DanmakuSettings.DanmakuTopFilter))]
    [MapProperty(nameof(DanmakuApplicationSettings.BottomFilter), nameof(DanmakuSettings.DanmakuBottomFilter))]
    [MapProperty(nameof(DanmakuApplicationSettings.ScrollFilter), nameof(DanmakuSettings.DanmakuScrollFilter))]
    [MapProperty(nameof(DanmakuApplicationSettings.RemoveEmojiAndSpecialCharacters), nameof(DanmakuSettings.DanmakuRemoveEmojiAndSpecialCharacters))]
    [MapProperty(nameof(DanmakuApplicationSettings.BlockedKeywords), nameof(DanmakuSettings.DanmakuBlockedKeywords))]
    [MapProperty(nameof(DanmakuApplicationSettings.BlockedSenderUids), nameof(DanmakuSettings.DanmakuBlockedSenderUids))]
    [MapProperty(nameof(DanmakuApplicationSettings.IsCustomResolution), nameof(DanmakuSettings.IsCustomDanmakuResolution))]
    [MapProperty(nameof(DanmakuApplicationSettings.ScreenWidth), nameof(DanmakuSettings.DanmakuScreenWidth))]
    [MapProperty(nameof(DanmakuApplicationSettings.ScreenHeight), nameof(DanmakuSettings.DanmakuScreenHeight))]
    [MapProperty(nameof(DanmakuApplicationSettings.FontName), nameof(DanmakuSettings.DanmakuFontName))]
    [MapProperty(nameof(DanmakuApplicationSettings.FontSize), nameof(DanmakuSettings.DanmakuFontSize))]
    [MapProperty(nameof(DanmakuApplicationSettings.LineCount), nameof(DanmakuSettings.DanmakuLineCount))]
    [MapProperty(nameof(DanmakuApplicationSettings.LayoutAlgorithm), nameof(DanmakuSettings.DanmakuLayoutAlgorithm))]
    private static partial DanmakuSettings MapDanmakuModel(DanmakuApplicationSettings settings);

    private static string MapText(string? value) => value ?? string.Empty;

    // Older JSON can supply null even for properties declared as non-nullable.
    private static string MapRequiredText(string value) => MapText(value);

    private static ImmutableArray<string> MapStrings(IReadOnlyList<string>? values) =>
        values?.ToImmutableArray() ?? [];

    private static ImmutableArray<long> MapIds(IReadOnlyList<long>? values) =>
        values?.ToImmutableArray() ?? [];

    private static ImmutableArray<FileNamePart> MapFileNameParts(IReadOnlyList<FileNamePart>? values) =>
        values?.ToImmutableArray() ?? [];
}
