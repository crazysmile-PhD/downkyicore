using System.Security.Cryptography;
using System.Text;
using DownKyi.Application.Diagnostics;
using DownKyi.Application.Settings;
using DownKyi.Infrastructure.Settings.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json;

namespace DownKyi.Infrastructure.Settings;

public sealed partial class SettingsManager : IDisposable, IAsyncDisposable
{
    private static readonly TimeSpan FlushDelay = TimeSpan.FromMilliseconds(750);
    private readonly Func<TimeSpan, CancellationToken, Task> _delayAsync;
    private readonly TimeSpan _flushDelay;
    private readonly object _settingsLock = new();
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly string _settingsName;
    private readonly bool _persistInitialDefaults;
    private readonly ILogger<SettingsManager> _logger;
    private readonly Func<CancellationToken, Task>? _beforeReplaceAsync;
    private readonly string password = "YO1J$4#p";
    private AppSettings _appSettings;
    private ApplicationSettings _snapshot;
    private bool _validateSnapshots;
    private CancellationTokenSource? _flushDelayCancellation;
    private Task _scheduledFlushTask = Task.CompletedTask;
    private bool _dirty;
    private bool _persistenceDisabled;
    private long _changeVersion;
    private int _disposeState;

    internal event Action? Changed;

    internal SettingsManager(string settingsName)
        : this(settingsName, NullLogger<SettingsManager>.Instance)
    {
    }

    internal SettingsManager(string settingsName, ILogger<SettingsManager> logger)
        : this(
            settingsName,
            logger,
            FlushDelay,
            static (delay, cancellationToken) => Task.Delay(delay, cancellationToken))
    {
    }

    internal SettingsManager(
        string settingsName,
        ILogger<SettingsManager> logger,
        TimeSpan flushDelay,
        Func<TimeSpan, CancellationToken, Task> delayAsync,
        Func<CancellationToken, Task>? beforeReplaceAsync = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(settingsName);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(flushDelay, TimeSpan.Zero);
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _flushDelay = flushDelay;
        _delayAsync = delayAsync ?? throw new ArgumentNullException(nameof(delayAsync));
        _beforeReplaceAsync = beforeReplaceAsync;
        _settingsName = settingsName;
        var loadResult = LoadFromFile();
        _appSettings = loadResult.Settings;
        _persistInitialDefaults = loadResult.PersistInitialDefaults;
        _persistenceDisabled = loadResult.DisablePersistence;
        EnsureSections(_appSettings);
        if (loadResult.PreserveInvalidFile && !TryPreserveInvalidSettingsFile())
        {
            _persistenceDisabled = true;
        }

        var migration = SettingsSchemaMigrator.Migrate(_appSettings);
        if ((_appSettings.Network.ConsumeLegacyHttpsSwitch() || migration.Migrated) && loadResult.PersistInitialDefaults)
        {
            MarkDirty();
        }

        if (migration.IsFutureSchema)
        {
            _persistenceDisabled = true;
            _logger.LogErrorMessage(
                $"Settings schema {_appSettings.SchemaVersion} is newer than supported schema {ApplicationSettingsValidator.CurrentSchemaVersion}; persistence is disabled to preserve the file.");
        }
        _snapshot = SettingsSnapshotModelMapper.ToSnapshot(_appSettings, _saveVideoRootPath);
    }

    private bool SetProperty<T>(T currentValue, T newValue, Action<T> setter)
    {
        ArgumentNullException.ThrowIfNull(setter);
        var changed = false;
        lock (_settingsLock)
        {
            if (!EqualityComparer<T>.Default.Equals(currentValue, newValue))
            {
                setter(newValue);
                RefreshLegacySnapshotUnsafe();
                MarkDirtyUnsafe();
                changed = true;
            }
        }

        if (changed)
        {
            Changed?.Invoke();
        }

        return true;
    }

    private SettingsLoadResult LoadFromFile()
    {
        if (!File.Exists(_settingsName))
        {
            return SettingsLoadResult.NewFile();
        }

        string payload;
        try
        {
            payload = File.ReadAllText(_settingsName, Encoding.UTF8);
        }
        catch (IOException e)
        {
            LogLoadFailure("Settings file could not be read", e);
            return SettingsLoadResult.Unreadable();
        }
        catch (UnauthorizedAccessException e)
        {
            LogLoadFailure("Settings file access was denied", e);
            return SettingsLoadResult.Unreadable();
        }

        try
        {
            var settings = JsonConvert.DeserializeObject<AppSettings>(payload);
            return settings == null
                ? SettingsLoadResult.Invalid()
                : SettingsLoadResult.Loaded(settings);
        }
        catch (JsonException)
        {
            return LoadLegacySettings(payload);
        }
    }

    private SettingsLoadResult LoadLegacySettings(string payload)
    {
        try
        {
            var decrypted = LegacySettingsDecryptor.Decrypt(payload, password);
            var settings = JsonConvert.DeserializeObject<AppSettings>(decrypted);
            return settings == null
                ? SettingsLoadResult.Invalid()
                : SettingsLoadResult.Loaded(settings);
        }
        catch (CryptographicException e)
        {
            LogLoadFailure("Legacy settings decryption failed", e);
        }
        catch (FormatException e)
        {
            LogLoadFailure("Legacy settings format is invalid", e);
        }
        catch (ArgumentException e)
        {
            LogLoadFailure("Legacy settings arguments are invalid", e);
        }
        catch (JsonException e)
        {
            LogLoadFailure("Settings JSON is invalid", e);
        }

        return SettingsLoadResult.Invalid();
    }

    private bool TryPreserveInvalidSettingsFile()
    {
        try
        {
            var backupPath = $"{_settingsName}.invalid-{Guid.NewGuid():N}";
            File.Move(_settingsName, backupPath);
            _logger.LogInformationMessage(
                "Invalid settings were preserved before safe defaults were initialized.");
            return true;
        }
        catch (IOException e)
        {
            LogLoadFailure("Invalid settings could not be preserved; persistence is disabled", e);
            return false;
        }
        catch (UnauthorizedAccessException e)
        {
            LogLoadFailure("Invalid settings could not be preserved; persistence is disabled", e);
            return false;
        }
    }

    private static void EnsureSections(AppSettings settings)
    {
        settings.Basic ??= new BasicSettings();
        settings.Network ??= new NetworkSettings();
        settings.Video ??= new VideoSettings();
        settings.Danmaku ??= new DanmakuSettings();
        settings.About ??= new AboutSettings();
        settings.UserInfo ??= new UserInfoSettings();
        settings.WindowSettings ??= new WindowSettings();
    }

    private void LogLoadFailure(string message, Exception exception)
    {
        _logger.LogErrorMessage(message, exception);
    }

    private sealed record SettingsLoadResult(
        AppSettings Settings,
        bool PreserveInvalidFile,
        bool DisablePersistence,
        bool PersistInitialDefaults)
    {
        public static SettingsLoadResult NewFile()
        {
            return new SettingsLoadResult(
                new AppSettings(),
                PreserveInvalidFile: false,
                DisablePersistence: false,
                PersistInitialDefaults: false);
        }

        public static SettingsLoadResult Loaded(AppSettings settings)
        {
            return new SettingsLoadResult(
                settings,
                PreserveInvalidFile: false,
                DisablePersistence: false,
                PersistInitialDefaults: true);
        }

        public static SettingsLoadResult Invalid()
        {
            return new SettingsLoadResult(
                new AppSettings(),
                PreserveInvalidFile: true,
                DisablePersistence: false,
                PersistInitialDefaults: true);
        }

        public static SettingsLoadResult Unreadable()
        {
            return new SettingsLoadResult(
                new AppSettings(),
                PreserveInvalidFile: false,
                DisablePersistence: true,
                PersistInitialDefaults: false);
        }
    }

    private void MarkDirty()
    {
        lock (_settingsLock)
        {
            MarkDirtyUnsafe();
        }
    }

    private void MarkDirtyUnsafe()
    {
        if (_persistenceDisabled || Volatile.Read(ref _disposeState) != 0)
        {
            return;
        }

        _dirty = true;
        _changeVersion = checked(_changeVersion + 1);
        var previousCancellation = _flushDelayCancellation;
        var cancellation = new CancellationTokenSource();
        _flushDelayCancellation = cancellation;
        _scheduledFlushTask = FlushDebouncedAsync(cancellation.Token);
        previousCancellation?.Cancel();
        previousCancellation?.Dispose();
    }

    private async Task FlushDebouncedAsync(CancellationToken cancellationToken)
    {
        try
        {
            await _delayAsync(_flushDelay, cancellationToken).ConfigureAwait(false);
            await FlushCoreAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return;
        }
        catch (IOException e)
        {
            _logger.LogErrorMessage("Debounced settings persistence failed.", e);
        }
        catch (UnauthorizedAccessException e)
        {
            _logger.LogErrorMessage("Debounced settings persistence was denied.", e);
        }
        catch (JsonException e)
        {
            _logger.LogErrorMessage("Debounced settings serialization failed.", e);
        }
    }

    public async Task FlushAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        StopScheduledFlush();
        await FlushCoreAsync(cancellationToken).ConfigureAwait(false);
    }

    internal async Task<SettingsCommitFailure> CommitAsync(
        Func<ApplicationSettings, ApplicationSettings> update,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(update);
        cancellationToken.ThrowIfCancellationRequested();
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            while (true)
            {
                ApplicationSettings candidate;
                AppSettings persisted;
                string json;
                long version;
                bool changed;
                lock (_settingsLock)
                {
                    var current = CreateSnapshotCore();
                    if (_persistenceDisabled)
                    {
                        return SettingsCommitFailure.PersistenceDisabled;
                    }

                    candidate = update(current)
                        ?? throw new InvalidOperationException("A settings update cannot return null.");
                    var validation = ApplicationSettingsValidator.Validate(candidate);
                    candidate = validation.Settings;
                    LogCorrections(validation.Corrections);
                    changed = !SnapshotValuesEqual(current, candidate);
                    if (!changed) candidate = current;
                    persisted = SettingsSnapshotModelMapper.ToModel(candidate);
                    json = JsonConvert.SerializeObject(persisted);
                    version = _changeVersion;
                }

                if (!await TryCommitSettingsFileAsync(
                        json,
                        version,
                        () =>
                        {
                            _appSettings = persisted;
                            Volatile.Write(ref _snapshot, candidate);
                            _dirty = false;
                            _changeVersion = checked(_changeVersion + 1);
                        },
                        cancellationToken)
                    .ConfigureAwait(false))
                {
                    continue;
                }

                if (changed) Changed?.Invoke();
                return SettingsCommitFailure.None;
            }
        }
        finally
        {
            _writeGate.Release();
        }
    }

    private async Task FlushCoreAsync(CancellationToken cancellationToken)
    {
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            while (true)
            {
                string json;
                long version;
                lock (_settingsLock)
                {
                    if (!_dirty || _persistenceDisabled)
                    {
                        return;
                    }

                    json = JsonConvert.SerializeObject(_appSettings);
                    version = _changeVersion;
                }

                if (await TryCommitSettingsFileAsync(
                        json,
                        version,
                        () => _dirty = false,
                        cancellationToken)
                    .ConfigureAwait(false))
                {
                    return;
                }
            }
        }
        finally
        {
            _writeGate.Release();
        }
    }

    private async Task<bool> TryCommitSettingsFileAsync(
        string json,
        long expectedVersion,
        Action commitState,
        CancellationToken cancellationToken)
    {
        var tempFile = await WriteTemporarySettingsFileAsync(json, cancellationToken).ConfigureAwait(false);
        try
        {
            for (var retry = 0; ; retry++)
            {
                if (retry > 0)
                {
                    var delay = TimeSpan.FromMilliseconds(25 << (retry - 1));
                    await _delayAsync(delay, cancellationToken).ConfigureAwait(false);
                }
                cancellationToken.ThrowIfCancellationRequested();
                lock (_settingsLock)
                {
                    if (_changeVersion != expectedVersion)
                    {
                        return false;
                    }

                    try
                    {
                        ReplaceSettingsFile(tempFile);
                    }
                    catch (IOException exception) when (retry < 3 && IsSharingViolation(exception))
                    {
                        continue;
                    }
                    commitState();
                    return true;
                }
            }
        }
        finally
        {
            DeleteTemporarySettingsFile(tempFile);
        }
    }

    private async Task<string> WriteTemporarySettingsFileAsync(
        string json,
        CancellationToken cancellationToken)
    {
        var directory = Path.GetDirectoryName(_settingsName);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var tempFile = $"{_settingsName}.{Guid.NewGuid():N}.tmp";
        try
        {
            var stream = new FileStream(
                tempFile,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 81920,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            await using (stream.ConfigureAwait(false))
            {
                var writer = new StreamWriter(
                    stream,
                    new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
                    bufferSize: 1024,
                    leaveOpen: true);
                await using (writer.ConfigureAwait(false))
                {
                    await writer.WriteAsync(json.AsMemory(), cancellationToken).ConfigureAwait(false);
                    await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
                }

                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
            }

            await ValidateTemporarySettingsFileAsync(tempFile, cancellationToken).ConfigureAwait(false);
            if (_beforeReplaceAsync != null)
            {
                await _beforeReplaceAsync(cancellationToken).ConfigureAwait(false);
            }

            return tempFile;
        }
        catch
        {
            DeleteTemporarySettingsFile(tempFile);
            throw;
        }
    }

    private static bool IsSharingViolation(IOException exception) =>
        OperatingSystem.IsWindows() && (exception.HResult & 0xFFFF) is 32 or 33;

    private void ReplaceSettingsFile(string tempFile)
    {
        if (File.Exists(_settingsName))
        {
            File.Replace(tempFile, _settingsName, null, ignoreMetadataErrors: true);
        }
        else
        {
            File.Move(tempFile, _settingsName);
        }
    }

    private void DeleteTemporarySettingsFile(string tempFile)
    {
        try
        {
            File.Delete(tempFile);
        }
        catch (IOException e)
        {
            _logger.LogErrorMessage("Temporary settings file cleanup failed.", e);
        }
        catch (UnauthorizedAccessException e)
        {
            _logger.LogErrorMessage("Temporary settings file cleanup was denied.", e);
        }
    }

    internal static async Task ValidateTemporarySettingsFileAsync(
        string temporaryFile,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(temporaryFile);
        try
        {
            var stream = new FileStream(
                temporaryFile,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                bufferSize: 4096,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            await using (stream.ConfigureAwait(false))
            {
                using var document = await System.Text.Json.JsonDocument
                    .ParseAsync(stream, cancellationToken: cancellationToken)
                    .ConfigureAwait(false);
                if (document.RootElement.ValueKind != System.Text.Json.JsonValueKind.Object)
                {
                    throw new JsonSerializationException(
                        "The temporary settings payload must contain one JSON object.");
                }
            }
        }
        catch (System.Text.Json.JsonException e)
        {
            throw new JsonSerializationException(
                "The temporary settings payload is not valid JSON.",
                e);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposeState, 1) != 0)
        {
            return;
        }

        StopScheduledFlush();
        GC.SuppressFinalize(this);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposeState, 1) != 0)
        {
            return;
        }

        CancellationTokenSource? delayedFlushCancellation;
        Task scheduledFlushTask;
        lock (_settingsLock)
        {
            delayedFlushCancellation = _flushDelayCancellation;
            _flushDelayCancellation = null;
            scheduledFlushTask = _scheduledFlushTask;
        }

        if (delayedFlushCancellation != null)
        {
            await delayedFlushCancellation.CancelAsync().ConfigureAwait(false);
            delayedFlushCancellation.Dispose();
        }
        await scheduledFlushTask.ConfigureAwait(false);
        await FlushCoreAsync(CancellationToken.None).ConfigureAwait(false);

        await _writeGate.WaitAsync().ConfigureAwait(false);
        _writeGate.Release();
        _writeGate.Dispose();
        GC.SuppressFinalize(this);
    }

    private void StopScheduledFlush()
    {
        CancellationTokenSource? cancellation;
        lock (_settingsLock)
        {
            cancellation = _flushDelayCancellation;
            _flushDelayCancellation = null;
        }

        cancellation?.Cancel();
        cancellation?.Dispose();
    }
}
