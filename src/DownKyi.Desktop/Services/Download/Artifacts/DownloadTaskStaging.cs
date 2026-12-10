using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using DownKyi.Application.Diagnostics;
using DownKyi.Domain.Downloads;
using Microsoft.Extensions.Logging;

namespace DownKyi.Services.Download;

internal sealed class DownloadTaskStaging
{
    private static readonly StringComparer PathComparer = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase
        : StringComparer.Ordinal;

    private readonly object _gate = new();
    private readonly Dictionary<string, StagingSession> _sessions = new(StringComparer.OrdinalIgnoreCase);
    private readonly ILogger<DownloadTaskStaging> _logger;

    public DownloadTaskStaging(ILogger<DownloadTaskStaging> logger) =>
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));

    public string GetDirectory(DownloadTaskId taskId, string outputBasePath, string stagingToken)
    {
        ArgumentNullException.ThrowIfNull(taskId);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputBasePath);
        var paths = CreatePaths(outputBasePath, stagingToken);
        lock (_gate)
        {
            EnsureOrdinaryStagingPath(paths.RootDirectory, paths.DataDirectory);
            if (GetSession(taskId, stagingToken, paths) == null)
            {
                if (Directory.Exists(paths.TaskDirectory) && !File.Exists(paths.LockFile))
                {
                    throw new IOException("Existing staging has no task ownership marker.");
                }

                Directory.CreateDirectory(paths.TaskDirectory);
                EnsureOrdinaryStagingPath(paths.RootDirectory, paths.TaskDirectory);
                _sessions[stagingToken] = new StagingSession(taskId, paths);
            }

            Directory.CreateDirectory(paths.DataDirectory);
            EnsureOrdinaryStagingPath(paths.RootDirectory, paths.DataDirectory);
            return paths.DataDirectory;
        }
    }

    public bool CleanupTask(DownloadTask task)
    {
        ArgumentNullException.ThrowIfNull(task);
        return CleanupTask(task.Id, task.Output.BasePath, task.Output.StagingToken);
    }

    public bool CleanupTask(DownloadTaskId taskId, string outputBasePath, string stagingToken)
    {
        ArgumentNullException.ThrowIfNull(taskId);
        var paths = CreatePaths(outputBasePath, stagingToken);
        lock (_gate)
        {
            GetSession(taskId, stagingToken, paths)?.Dispose();
            _sessions.Remove(stagingToken);
            if (!TryDeleteTaskDirectory(paths))
            {
                return false;
            }

            TryDeleteEmptyDirectory(paths.RootDirectory);
            TryDeleteEmptyDirectory(paths.OwnerDirectory);
            return true;
        }
    }

    public void CleanupCurrentSession()
    {
        lock (_gate)
        {
            foreach (var session in _sessions.Values)
            {
                session.Dispose();
            }

            _sessions.Clear();
        }
    }

    private StagingSession? GetSession(DownloadTaskId taskId, string token, StagingPaths paths)
    {
        var session = _sessions.GetValueOrDefault(token);
        if (session != null && (session.TaskId != taskId || !PathComparer.Equals(session.Directory, paths.TaskDirectory)))
        {
            throw new InvalidOperationException("A download attempt's staging ownership changed.");
        }
        return session;
    }

    private bool TryDeleteTaskDirectory(StagingPaths paths)
    {
        try
        {
            if (Directory.Exists(paths.TaskDirectory))
            {
                EnsureOrdinaryStagingPath(paths.RootDirectory, paths.TaskDirectory);
                using var ownership = new FileStream(
                    paths.LockFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            }

            DeleteDirectory(paths.TaskDirectory, paths.RootDirectory);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarningMessage("Task-private staging cleanup could not complete.", exception);
            return false;
        }
    }

    private void TryDeleteEmptyDirectory(string directory)
    {
        try
        {
            if (!Directory.Exists(directory) ||
                (File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0 ||
                Directory.EnumerateFileSystemEntries(directory).Any())
            {
                return;
            }

            Directory.Delete(directory, recursive: false);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger.LogDebugMessage("Empty staging parent cleanup could not complete.", exception);
        }
    }

    private static StagingPaths CreatePaths(string outputBasePath, string stagingToken)
    {
        if (!Guid.TryParseExact(stagingToken, "N", out _))
        {
            throw new ArgumentException("Staging token must be a GUID.", nameof(stagingToken));
        }

        var outputDirectory = Path.GetDirectoryName(Path.GetFullPath(outputBasePath))
            ?? throw new ArgumentException(
                "Output base path must have a directory.", nameof(outputBasePath));
        var ownerDirectory = Path.Combine(outputDirectory, ".downkyi");
        var rootDirectory = Path.Combine(ownerDirectory, "staging");
        var taskDirectory = Path.Combine(rootDirectory, stagingToken);
        return new StagingPaths(
            ownerDirectory,
            rootDirectory,
            taskDirectory,
            Path.Combine(taskDirectory, "data"),
            Path.Combine(taskDirectory, ".session-lock"));
    }

    private static void EnsureOrdinaryStagingPath(string root, string target)
    {
        foreach (var path in new[]
                 {
                     Path.GetDirectoryName(root)!, root,
                     Path.GetDirectoryName(target)!, target
                 }.Distinct(OperatingSystem.IsWindows()
                     ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal))
        {
            if (Directory.Exists(path) &&
                (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            {
                throw new IOException("Task-private staging contains a redirected directory.");
            }
        }
    }

    private static void DeleteDirectory(string directory, string root)
    {
        if (Directory.Exists(directory))
        {
            EnsureOrdinaryStagingPath(root, directory);
            Directory.Delete(directory, recursive: true);
        }
    }

    private sealed class StagingSession(DownloadTaskId taskId, StagingPaths paths) : IDisposable
    {
        private readonly FileStream _ownership = new(paths.LockFile, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        public DownloadTaskId TaskId { get; } = taskId;
        public string Directory { get; } = paths.TaskDirectory;
        public void Dispose() => _ownership.Dispose();
    }

    private sealed record StagingPaths(
        string OwnerDirectory,
        string RootDirectory,
        string TaskDirectory,
        string DataDirectory,
        string LockFile);
}
