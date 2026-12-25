using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using DownKyi.Application.Downloads;
using DownKyi.Domain.Downloads;
using DownKyi.Utils;

namespace DownKyi.Services.Download;

internal static class DownloadOutputPathResolver
{
    public static async Task<string> ResolveAdmissionCollisionAsync(
        string basePath,
        Func<string, CancellationToken, Task<bool>> hasOutputClaimConflictAsync,
        Func<CancellationToken, Task<IReadOnlyList<string>>> getReservationKeysAsync,
        CancellationToken cancellationToken,
        DownloadActionClaims requestedClaims = default,
        StringComparer? comparer = null,
        string mediaExtension = ".mp4")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(basePath);
        ArgumentNullException.ThrowIfNull(hasOutputClaimConflictAsync);
        ArgumentNullException.ThrowIfNull(getReservationKeysAsync);
        cancellationToken.ThrowIfCancellationRequested();
        comparer ??= PlatformComparer;
        // Subtitle language labels and optional track IDs arrive after admission.
        var suffixLength = requestedClaims.Contains(DownloadActionClaim.Subtitle) ? 64
            : requestedClaims.Contains(DownloadActionClaim.Cover) ? ".Cover.webp.download".Length
            : mediaExtension.Length;
        basePath = OutputFileName.LimitStem(basePath, suffixLength);
        var baseKey = CreateComparisonKey(basePath);
        var occupiedPaths = await ScanAsync(basePath, baseKey).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (!occupiedPaths.Contains(baseKey)
            && !await hasOutputClaimConflictAsync(basePath, cancellationToken).ConfigureAwait(false))
        {
            cancellationToken.ThrowIfCancellationRequested();
            return basePath;
        }

        var reservations = await getReservationKeysAsync(cancellationToken).ConfigureAwait(false);
        occupiedPaths.UnionWith(reservations);
        cancellationToken.ThrowIfCancellationRequested();
        if (!occupiedPaths.Contains(baseKey)) return basePath;

        for (var suffix = 1; ; suffix++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var number = $"({suffix})";
            var shortened = OutputFileName.LimitStem(basePath, suffixLength + number.Length);
            if (shortened != basePath)
            {
                basePath = shortened;
                occupiedPaths = await ScanAsync(basePath, CreateComparisonKey(basePath)).ConfigureAwait(false);
                occupiedPaths.UnionWith(reservations);
            }

            var candidate = basePath + number;
            if (!occupiedPaths.Contains(CreateComparisonKey(candidate))) return candidate;
        }

        Task<HashSet<string>> ScanAsync(string path, string key) =>
            Thread.CurrentThread.IsThreadPoolThread && SynchronizationContext.Current == null
                ? Task.FromResult(GetOccupiedPaths(path, key, requestedClaims, comparer, cancellationToken))
                : Task.Run(() => GetOccupiedPaths(path, key, requestedClaims, comparer, cancellationToken), cancellationToken);
    }

    internal static StringComparer PlatformComparer =>
        DownloadOutputPathKey.UsesCaseInsensitiveComparison
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;

    private static HashSet<string> GetOccupiedPaths(
        string basePath,
        string baseKey,
        DownloadActionClaims requestedClaims,
        StringComparer comparer,
        CancellationToken cancellationToken)
    {
        var occupied = new HashSet<string>(comparer);
        var directory = Path.GetDirectoryName(basePath);
        if (directory == null || !Directory.Exists(directory)) return occupied;

        var customComparer = comparer != PlatformComparer;
        var comparison = DownloadOutputPathKey.UsesCaseInsensitiveComparison
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        foreach (var entry in new DirectoryInfo(directory).EnumerateFileSystemInfos())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var file = entry.FullName;
            var stem = CreateComparisonKey(Path.ChangeExtension(file, null));
            var matchesPrefix = stem.StartsWith(baseKey, comparison);
            if ((matchesPrefix || customComparer) && entry is FileInfo) occupied.Add(stem);
            if (!matchesPrefix || !requestedClaims.HasAny) continue;

            var candidate = baseKey;
            var tail = stem.AsSpan(baseKey.Length);
            if (!tail.IsEmpty && tail[0] == '(')
            {
                var end = tail.IndexOf(')');
                if (end < 0) continue;
                candidate = string.Concat(baseKey, tail[..(end + 1)]);
            }

            if (!occupied.Contains(candidate)
                && DownloadOutputLayout.HasOutputClaimConflict(candidate, file, requestedClaims))
            {
                occupied.Add(candidate);
            }
        }

        return occupied;
    }

    private static string CreateComparisonKey(string path)
    {
        return DownloadOutputPathKey.Create(path, ignoreCase: false);
    }
}
