using System;
using System.Collections.Generic;
using System.Linq;
using DownKyi.Application.Media;
using DownKyi.Presentation;

namespace DownKyi.Services.Video;

internal readonly record struct VideoPageIdentity(long Avid, string Bvid, long Cid, long SourceEpisodeId)
{
    public static VideoPageIdentity? From(VideoPage page) => page.Cid > 0 || page.SourceEpisodeId > 0
        ? new(page.Avid, page.Bvid, page.Cid, page.SourceEpisodeId)
        : null;
}

internal sealed record VideoSelectionSnapshot(IReadOnlySet<VideoPageIdentity> Selected, VideoPageIdentity? Active);

internal static class VideoSelectionState
{
    public static bool IsRefresh(BilibiliMediaInput? previous, BilibiliMediaInput input) =>
        previous == input || (previous is BilibiliVideoInput && input is BilibiliVideoInput { Page: null }
            && previous.CanonicalUri.AbsolutePath == input.CanonicalUri.AbsolutePath);

    public static VideoSelectionSnapshot Capture(IEnumerable<(VideoSection Section, IList<VideoPage> Pages)> sources)
    {
        var selected = new HashSet<VideoPageIdentity>();
        VideoPageIdentity? active = null;
        foreach (var (section, pages) in sources)
        {
            foreach (var page in pages)
            {
                if (!page.IsSelected || VideoPageIdentity.From(page) is not { } identity)
                {
                    continue;
                }

                selected.Add(identity);
                if (section.IsSelected)
                {
                    active ??= identity;
                }
            }
        }

        return new VideoSelectionSnapshot(selected, active);
    }

    public static void Restore(IEnumerable<VideoSection> sections, VideoSelectionSnapshot snapshot)
    {
        foreach (var section in sections)
        {
            foreach (var page in section.VideoPages)
            {
                var identity = VideoPageIdentity.From(page);
                page.IsSelected = identity.HasValue && snapshot.Selected.Contains(identity.Value);
                if (page.IsSelected && identity == snapshot.Active)
                {
                    section.IsSelected = true;
                }
            }
        }
    }

    public static VideoSection? GetSelectedSection(IEnumerable<VideoSection> sections)
    {
        return sections.FirstOrDefault(section => section.IsSelected);
    }

    public static void SetAllSelected(VideoSection? section, bool isSelected)
    {
        if (section == null)
        {
            return;
        }

        foreach (var page in section.VideoPages)
        {
            page.IsSelected = isSelected;
        }
    }

    public static VideoPage? SelectInputPage(
        IEnumerable<VideoSection> sections,
        BilibiliMediaInput input)
    {
        ArgumentNullException.ThrowIfNull(sections);
        foreach (var section in sections)
        {
            var page = input switch
            {
                BilibiliAvidInput avid => section.VideoPages.FirstOrDefault(
                    item => item.Avid == avid.Avid && (avid.Page == null || avid.Page == item.Page)),
                BilibiliBvidInput bvid => section.VideoPages.FirstOrDefault(
                    item => string.Equals(item.Bvid, bvid.Bvid, StringComparison.Ordinal)
                        && (bvid.Page == null || bvid.Page == item.Page)),
                _ => null
            };
            if (page == null)
            {
                continue;
            }

            section.IsSelected = true;
            page.IsSelected = true;
            return page;
        }

        return null;
    }

    public static void ApplyVisibleSelectionDelta(
        IReadOnlySet<VideoPage> visiblePages,
        IEnumerable<VideoPage> removedPages,
        IEnumerable<VideoPage> addedPages)
    {
        ArgumentNullException.ThrowIfNull(visiblePages);
        ArgumentNullException.ThrowIfNull(removedPages);
        ArgumentNullException.ThrowIfNull(addedPages);

        foreach (var page in removedPages.Where(visiblePages.Contains))
        {
            page.IsSelected = false;
        }

        foreach (var page in addedPages.Where(visiblePages.Contains))
        {
            page.IsSelected = true;
        }
    }

}
