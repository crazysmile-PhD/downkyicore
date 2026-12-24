using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using DownKyi.Application.Downloads;
using DownKyi.Domain.Downloads;

namespace DownKyi.Services.Download;

internal static class DownloadOutputPathResolver
{
    public static async Task<string> ResolveAdmissionCollisionAsync(
        string basePath,
        Func<string, CancellationToken, Task<bool>> hasOutputClaimConflictAsync,
        Func<CancellationToken, Task<IReadOnlyList<string>>> getReservationKeysAsync,
        CancellationToken cancellationToken,
        DownloadActionClaims requestedClaims = default,
        StringComparer? comparer = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(basePath);
        ArgumentNullException.ThrowIfNull(hasOutputClaimConflictAsync);
        ArgumentNullException.ThrowIfNull(getReservationKeysAsync);
        cancellationToken.ThrowIfCancellationRequested();
        comparer ??= PlatformComparer;
        var baseKey = CreateComparisonKey(basePath);
        var occupiedPaths = Thread.CurrentThread.IsThreadPoolThread && SynchronizationContext.Current == null
            ? GetOccupiedPaths(basePath, baseKey, requestedClaims, comparer, cancellationToken)
            : await Task.Run(
                () => GetOccupiedPaths(basePath, baseKey, requestedClaims, comparer, cancellationToken),
                cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (!occupiedPaths.Contains(baseKey)
            && !await hasOutputClaimConflictAsync(basePath, cancellationToken).ConfigureAwait(false))
        {
            cancellationToken.ThrowIfCancellationRequested();
            return basePath;
        }

        occupiedPaths.UnionWith(await getReservationKeysAsync(cancellationToken).ConfigureAwait(false));
        cancellationToken.ThrowIfCancellationRequested();
        if (!occupiedPaths.Contains(baseKey)) return basePath;

        for (var suffix = 1; ; suffix++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var candidate = $"{basePath}({suffix})";
            if (!occupiedPaths.Contains(CreateComparisonKey(candidate))) return candidate;
        }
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
        foreach (var file in Directory.EnumerateFiles(directory))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var stem = CreateComparisonKey(Path.ChangeExtension(file, null));
            var matchesPrefix = stem.StartsWith(baseKey, comparison);
            if (matchesPrefix || customComparer) occupied.Add(stem);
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
