using System.Collections.Immutable;
using System.Text.Json;
using DownKyi.Application.FileName;
using DownKyi.Application.Settings;
using DownKyi.Infrastructure.Settings;
using DownKyi.Infrastructure.Settings.Models;
using Microsoft.Extensions.Logging.Abstractions;

namespace DownKyi.Infrastructure.Tests;

public sealed class SettingsStoreTests
{
    [Fact]
    public void LegacyNullsAndMissingSectionsUseSnapshotDefaultsBeforeValidation()
    {
        var model = new AppSettings
        {
            Network = new NetworkSettings { CustomNetworkProxy = null!, UserAgent = null! },
            UserInfo = new UserInfoSettings { Name = null!, ImgKey = null!, SubKey = null! },
            About = new AboutSettings { SkipVersionOnLaunch = null! }
        };

        var snapshot = SettingsSnapshotModelMapper.ToSnapshot(model, "fallback");

        Assert.Empty(snapshot.Network.CustomNetworkProxy);
        Assert.Empty(snapshot.Network.UserAgent);
        Assert.Empty(snapshot.Network.HttpProxy);
        Assert.Empty(snapshot.User.Name);
        Assert.Empty(snapshot.User.ImgKey);
        Assert.Empty(snapshot.User.SubKey);
        Assert.Empty(snapshot.About.SkipVersionOnLaunch);
        Assert.Equal("fallback", snapshot.Video.SaveVideoRootPath);
        Assert.True(snapshot.Video.Content.DownloadAudio);
        Assert.False(snapshot.Video.Content.DownloadSubtitle);
        Assert.False(snapshot.Video.FileNameParts.IsDefault);
        Assert.False(snapshot.Video.HistoryVideoRootPaths.IsDefault);
        Assert.False(snapshot.Danmaku.BlockedKeywords.IsDefault);
        Assert.False(snapshot.Danmaku.BlockedSenderUids.IsDefault);
    }

    [Fact]
    public void SnapshotCopiesMutableCollectionsAndPreservesExplicitValues()
    {
        var paths = new List<string> { "original" };
        var model = new AppSettings
        {
            Network = new NetworkSettings { CustomNetworkProxy = "http://localhost:8888" },
            Video = new VideoSettings
            {
                SaveVideoRootPath = "",
                HistoryVideoRootPaths = paths,
                VideoContent = new VideoContentSettings { DownloadAudio = false }
            }
        };

        var snapshot = SettingsSnapshotModelMapper.ToSnapshot(model, "fallback");
        paths.Clear();
        var restored = SettingsSnapshotModelMapper.ToModel(snapshot);

        Assert.Equal("original", Assert.Single(snapshot.Video.HistoryVideoRootPaths));
        Assert.Empty(restored.Video.SaveVideoRootPath!);
        Assert.False(restored.Video.VideoContent!.DownloadAudio);
        Assert.Equal("http://localhost:8888", restored.Network.CustomNetworkProxy);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DefaultNamingMigratesToCollectionAwareTokenWithoutChangingCustomTemplates(bool useDefault)
    {
        var directory = CreateTestDirectory();
        var path = Path.Combine(directory, "settings.json");
        var legacy = useDefault
            ? new[] { 3, 100, 2, 100, 1, 102, 4, 102, 7, 102, 8 }
            : new[] { 14, 100, 3, 102, 4 };
        try
        {
            await File.WriteAllTextAsync(path, JsonSerializer.Serialize(new
            {
                SchemaVersion = 1,
                Video = new { FileNameParts = legacy }
            }), TestContext.Current.CancellationToken);
            using var store = new SettingsStore(path);
            var expected = useDefault
                ? ApplicationSettingsDefaults.FileNameParts
                : legacy.Select(value => (FileNamePart)value).ToImmutableArray();
            Assert.Equal(expected, store.Current.Video.FileNameParts);
            await store.FlushAsync(TestContext.Current.CancellationToken);
            using var reopened = new SettingsStore(path);
            Assert.Equal(expected, reopened.Current.Video.FileNameParts);
        }
        finally
        {
            DeleteDirectory(directory);
        }
    }

    [Fact]
    public async Task EqualValuesAndRecreatedCollectionsPreserveThePublishedSnapshotAndFile()
    {
        var directory = CreateTestDirectory();
        var settingsPath = Path.Combine(directory, "settings.json");
        try
        {
            using var manager = new SettingsManager(settingsPath);
            using var store = new SettingsStore(manager);
            store.Update(settings => settings with
            {
                Video = settings.Video with { HistoryVideoRootPaths = ["fixture-output"] },
                Danmaku = settings.Danmaku with { BlockedKeywords = ["fixture"], BlockedSenderUids = [42] }
            });
            await store.FlushAsync(TestContext.Current.CancellationToken);
            var before = store.Current;
            var persisted = await File.ReadAllTextAsync(settingsPath, TestContext.Current.CancellationToken);
            var changes = 0;
            manager.Changed += () => changes++;

            var updated = store.Update(settings => settings with
            {
                Network = settings.Network with { Split = settings.Network.Split },
                Video = settings.Video with
                {
                    HistoryVideoRootPaths = settings.Video.HistoryVideoRootPaths.ToArray().ToImmutableArray(),
                    FileNameParts = settings.Video.FileNameParts.ToArray().ToImmutableArray()
                },
                Danmaku = settings.Danmaku with
                {
                    BlockedKeywords = settings.Danmaku.BlockedKeywords.ToArray().ToImmutableArray(),
                    BlockedSenderUids = settings.Danmaku.BlockedSenderUids.ToArray().ToImmutableArray()
                }
            });
            await store.FlushAsync(TestContext.Current.CancellationToken);

            Assert.Same(before, updated);
            Assert.Same(before, store.Current);
            Assert.Equal(0, changes);
            Assert.Equal(persisted, await File.ReadAllTextAsync(settingsPath, TestContext.Current.CancellationToken));
        }
        finally
        {
            DeleteDirectory(directory);
        }
    }

    [Fact]
    public async Task CommittingTheCurrentSnapshotStillPersistsPendingChangesWithoutRepublishing()
    {
        var directory = CreateTestDirectory();
        var settingsPath = Path.Combine(directory, "settings.json");
        try
        {
            using var manager = new SettingsManager(settingsPath);
            using var store = new SettingsStore(manager);
            var pending = store.Update(settings => settings with
            {
                Video = settings.Video with { Quality = 80 }
            });
            var changes = 0;
            manager.Changed += () => changes++;

            var committed = await store.CommitAsync(settings => settings, TestContext.Current.CancellationToken);

            Assert.True(committed.Succeeded);
            Assert.Same(pending, store.Current);
            Assert.Equal(0, changes);
            using var reopened = new SettingsStore(settingsPath);
            Assert.Equal(80, reopened.Current.Video.Quality);
        }
        finally
        {
            DeleteDirectory(directory);
        }
    }

    [Fact]
    public async Task RejectedValueNormalizingToCurrentDoesNotRepublishOrDiscardPendingChanges()
    {
        var directory = CreateTestDirectory();
        var settingsPath = Path.Combine(directory, "settings.json");
        try
        {
            using var manager = new SettingsManager(settingsPath);
            using var store = new SettingsStore(manager);
            var pending = store.Update(settings => settings with
            {
                Basic = settings.Basic with { ThemeMode = ThemeMode.Dark }
            });
            var changes = 0;
            manager.Changed += () => changes++;

            var updated = store.Update(settings => settings with
            {
                Network = settings.Network with { MaxCurrentDownloads = 0 }
            });
            await store.FlushAsync(TestContext.Current.CancellationToken);

            Assert.Same(pending, updated);
            Assert.Equal(0, changes);
            using var reopened = new SettingsStore(settingsPath);
            Assert.Equal(ThemeMode.Dark, reopened.Current.Basic.ThemeMode);
            Assert.Equal(3, reopened.Current.Network.MaxCurrentDownloads);
        }
        finally
        {
            DeleteDirectory(directory);
        }
    }

    [Theory]
    [InlineData("{}", true)]
    [InlineData("{\"EmbedCover\":false}", false)]
    [InlineData("{\"EmbedCover\":true}", true)]
    public async Task CoverEmbeddingDefaultsToEnabledForLegacySettingsAndPreservesExplicitChoice(
        string videoJson,
        bool expected)
    {
        var directory = CreateTestDirectory();
        var settingsPath = Path.Combine(directory, "settings.json");
        try
        {
            await File.WriteAllTextAsync(
                settingsPath,
                $$"""{"SchemaVersion":1,"Video":{{videoJson}}}""",
                TestContext.Current.CancellationToken);
            using var store = new SettingsStore(settingsPath);

            Assert.Equal(expected, store.Current.Video.EmbedCover);
        }
        finally
        {
            DeleteDirectory(directory);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task RemovedMp3SettingIsIgnoredAndOmittedWithoutChangingOtherPreferences(int legacyValue)
    {
        var directory = CreateTestDirectory();
        var settingsPath = Path.Combine(directory, "settings.json");
        var source = $$$"""
            {"SchemaVersion":1,"Video":{"IsTranscodingAacToMp3":{{{legacyValue}}},"Quality":80,"AudioQuality":30251,"FfmpegMaxParallelJobs":3}}
            """;
        try
        {
            await File.WriteAllTextAsync(settingsPath, source, TestContext.Current.CancellationToken);
            using (var store = new SettingsStore(settingsPath))
            {
                store.Update(settings => settings with
                {
                    Basic = settings.Basic with { IsListenClipboard = AllowStatus.No }
                });
                await store.FlushAsync(TestContext.Current.CancellationToken);
                using var document = JsonDocument.Parse(await File.ReadAllTextAsync(
                    settingsPath,
                    TestContext.Current.CancellationToken));
                Assert.False(document.RootElement.GetProperty("Video").TryGetProperty("IsTranscodingAacToMp3", out _));
            }

            using var reopened = new SettingsStore(settingsPath);
            Assert.Equal(80, reopened.Current.Video.Quality);
            Assert.Equal(30251, reopened.Current.Video.AudioQuality);
            Assert.Equal(3, reopened.Current.Video.FfmpegMaxParallelJobs);
            Assert.Equal(AllowStatus.No, reopened.Current.Basic.IsListenClipboard);
        }
        finally
        {
            DeleteDirectory(directory);
        }
    }

    [Fact]
    public void NewStoreInitializesSentinelDefaultsWithoutBehaviorGetters()
    {
        var directory = CreateTestDirectory();
        var settingsPath = Path.Combine(directory, "settings.json");

        try
        {
            using var store = new SettingsStore(settingsPath);

            Assert.Equal(AfterDownloadOperation.None, store.Current.Basic.AfterDownload);
            Assert.Equal(DownloadFinishedSort.DownloadAsc, store.Current.Basic.DownloadFinishedSort);
            Assert.Equal(
                FfmpegHardwareAcceleration.Auto,
                store.Current.Video.FfmpegHardwareAcceleration);
            Assert.Equal(OrderFormat.Natural, store.Current.Video.OrderFormat);
            Assert.Equal(DanmakuLayoutAlgorithm.Sync, store.Current.Danmaku.LayoutAlgorithm);
            Assert.False(File.Exists(settingsPath));
        }
        finally
        {
            DeleteDirectory(directory);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RemovedSettingsAreIgnoredWhenLegacyJsonIsSaved(bool legacySuffixSetting)
    {
        var directory = CreateTestDirectory();
        var settingsPath = Path.Combine(directory, "settings.json");
        var source =
            $$$"""
            {"SchemaVersion":1,"Basic":{"IsAutoParseVideo":2,"IsAutoDownloadAll":2,"ParseScope":2,"RepeatFileAutoAddNumberSuffix":{{{(legacySuffixSetting ? "true" : "false")}}},"IsListenClipboard":2}}
            """;

        try
        {
            await File.WriteAllTextAsync(
                settingsPath,
                source,
                TestContext.Current.CancellationToken);
            using var store = new SettingsStore(settingsPath);
            Assert.Equal(AllowStatus.Yes, store.Current.Basic.IsListenClipboard);

            store.Update(current => current with
            {
                Basic = current.Basic with { IsListenClipboard = AllowStatus.No }
            });
            await store.FlushAsync(TestContext.Current.CancellationToken);

            using var document = JsonDocument.Parse(await File.ReadAllTextAsync(
                settingsPath,
                TestContext.Current.CancellationToken));
            var basic = document.RootElement.GetProperty("Basic");
            Assert.False(basic.TryGetProperty("IsAutoParseVideo", out _));
            Assert.False(basic.TryGetProperty("IsAutoDownloadAll", out _));
            Assert.False(basic.TryGetProperty("ParseScope", out _));
            Assert.False(basic.TryGetProperty("RepeatFileAutoAddNumberSuffix", out _));
            Assert.Equal((int)AllowStatus.No, basic.GetProperty("IsListenClipboard").GetInt32());
        }
        finally
        {
            DeleteDirectory(directory);
        }
    }

    [Fact]
    public async Task LegacyDanmakuSettingsWithoutOutputFormatDefaultToAss()
    {
        var directory = CreateTestDirectory();
        var settingsPath = Path.Combine(directory, "settings.json");
        const string source = """
            {
              "Danmaku": {
                "DanmakuFontSize": 42
              }
            }
            """;

        try
        {
            await File.WriteAllTextAsync(
                settingsPath,
                source,
                TestContext.Current.CancellationToken);
            using var store = new SettingsStore(settingsPath);

            Assert.Equal(DanmakuOutputFormat.Ass, store.Current.Danmaku.OutputFormat);
            Assert.Equal(42, store.Current.Danmaku.FontSize);
        }
        finally
        {
            DeleteDirectory(directory);
        }
    }

    [Fact]
    public void SkipVersionAcceptsPrereleaseAndBuildMetadata()
    {
        var directory = CreateTestDirectory();
        try
        {
            using var store = new SettingsStore(Path.Combine(directory, "settings.json"));

            var updated = store.Update(settings => settings with
            {
                About = settings.About with
                {
                    SkipVersionOnLaunch = "v1.2.3-beta.1+build.9"
                }
            });

            Assert.Equal("1.2.3-beta.1+build.9", updated.About.SkipVersionOnLaunch);
        }
        finally
        {
            DeleteDirectory(directory);
        }
    }

    [Fact]
    public async Task LegacyPlainHttpSettingIsMigratedToRequiredHttps()
    {
        var directory = CreateTestDirectory();
        var settingsPath = Path.Combine(directory, "settings.json");
        const string source = """
            {
              "Network": {
                "UseSsl": 1
              }
            }
            """;

        try
        {
            await File.WriteAllTextAsync(
                settingsPath,
                source,
                TestContext.Current.CancellationToken);
            using var store = new SettingsStore(settingsPath);

            Assert.Null(typeof(NetworkApplicationSettings).GetProperty("UseSsl"));

            await store.FlushAsync(TestContext.Current.CancellationToken);
            using var document = JsonDocument.Parse(await File.ReadAllTextAsync(
                settingsPath,
                TestContext.Current.CancellationToken));
            Assert.False(document.RootElement.GetProperty("Network").TryGetProperty(
                "UseSsl",
                out _));
        }
        finally
        {
            DeleteDirectory(directory);
        }
    }

    [Fact]
    public async Task NewStoreDoesNotPersistDefaultsUntilASettingChanges()
    {
        var directory = CreateTestDirectory();
        var settingsPath = Path.Combine(directory, "settings.json");

        try
        {
            using var store = new SettingsStore(settingsPath);
            await store.FlushAsync(TestContext.Current.CancellationToken);

            Assert.False(File.Exists(settingsPath));

            store.Update(settings => settings with
            {
                Basic = settings.Basic with { ThemeMode = ThemeMode.Dark }
            });
            await store.FlushAsync(TestContext.Current.CancellationToken);
            Assert.True(File.Exists(settingsPath));
        }
        finally
        {
            DeleteDirectory(directory);
        }
    }

    [Fact]
    public async Task FlushAsyncPersistsChangesToTheOwnedSettingsFile()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"downkyi-settings-{Guid.NewGuid():N}");
        var settingsPath = Path.Combine(directory, "settings.json");

        try
        {
            using var store = new SettingsStore(settingsPath);

            store.Update(settings => settings with
            {
                Basic = settings.Basic with { ThemeMode = ThemeMode.Dark }
            });
            await store.FlushAsync(TestContext.Current.CancellationToken);

            await using var stream = File.OpenRead(settingsPath);
            using var document = await JsonDocument.ParseAsync(
                stream,
                cancellationToken: TestContext.Current.CancellationToken);
            var persistedTheme = document.RootElement
                .GetProperty("Basic")
                .GetProperty("ThemeMode")
                .GetInt32();

            Assert.Equal((int)ThemeMode.Dark, persistedTheme);
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    [Fact]
    public async Task MigrationRetriesWhenWindowsTemporarilyLocksTheDestination()
    {
        if (!OperatingSystem.IsWindows()) return;
        var directory = CreateTestDirectory();
        var path = Path.Combine(directory, "settings.json");
        var token = TestContext.Current.CancellationToken;
        try
        {
            await File.WriteAllTextAsync(path, "{}", token);
            var debounce = TimeSpan.FromDays(1);
            var retry = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var manager = new SettingsManager(path, NullLogger<SettingsManager>.Instance, debounce,
                (delay, cancellationToken) =>
                {
                    if (delay == debounce) return Task.Delay(delay, cancellationToken);
                    retry.TrySetResult();
                    return release.Task.WaitAsync(cancellationToken);
                });
            using var store = new SettingsStore(manager);
            Task flush;
            try
            {
                using var held = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                flush = store.FlushAsync(token);
                Assert.Same(retry.Task, await Task.WhenAny(retry.Task, flush).WaitAsync(token));
            }
            finally
            {
                release.TrySetResult();
            }

            await flush.ConfigureAwait(true);
            using var document = JsonDocument.Parse(await File.ReadAllTextAsync(path, token));
            Assert.Equal(ApplicationSettingsValidator.CurrentSchemaVersion,
                document.RootElement.GetProperty("SchemaVersion").GetInt32());
            Assert.Empty(Directory.GetFiles(directory, "*.tmp"));
        }
        finally
        {
            DeleteDirectory(directory);
        }
    }

    [Fact]
    public async Task SchemaZeroMigratesWithoutRenamingPersistedFields()
    {
        var directory = CreateTestDirectory();
        var settingsPath = Path.Combine(directory, "settings.json");
        var source = $$"""
            {
              "Basic": {
                "ThemeMode": {{(int)ThemeMode.Dark}}
              }
            }
            """;

        try
        {
            await File.WriteAllTextAsync(settingsPath, source, TestContext.Current.CancellationToken);
            using var store = new SettingsStore(settingsPath);

            Assert.Equal(ApplicationSettingsValidator.CurrentSchemaVersion, store.Current.SchemaVersion);
            Assert.Equal(ThemeMode.Dark, store.Current.Basic.ThemeMode);
            Assert.Equal(HomePageTheme.Classic, store.Current.Basic.HomePageTheme);
            Assert.Equal(UiLanguage.ChineseSimplified, store.Current.Basic.UiLanguage);

            await store.FlushAsync(TestContext.Current.CancellationToken);
            using var document = JsonDocument.Parse(await File.ReadAllTextAsync(
                settingsPath,
                TestContext.Current.CancellationToken));
            Assert.Equal(
                ApplicationSettingsValidator.CurrentSchemaVersion,
                document.RootElement.GetProperty("SchemaVersion").GetInt32());
            Assert.Equal(
                (int)ThemeMode.Dark,
                document.RootElement.GetProperty("Basic").GetProperty("ThemeMode").GetInt32());
        }
        finally
        {
            DeleteDirectory(directory);
        }
    }

    [Theory]
    [InlineData(1, HomePageTheme.ProjectorEye)]
    [InlineData(2, HomePageTheme.Wave)]
    [InlineData(999, HomePageTheme.Classic)]
    public async Task HomePageThemeRoundTripsIndependentlyOfAppTheme(int value, HomePageTheme expected)
    {
        var directory = CreateTestDirectory();
        var settingsPath = Path.Combine(directory, "settings.json");

        try
        {
            using (var store = new SettingsStore(settingsPath))
            {
                store.Update(settings => settings with
                {
                    Basic = settings.Basic with { ThemeMode = ThemeMode.Dark, HomePageTheme = (HomePageTheme)value }
                });
                await store.FlushAsync(TestContext.Current.CancellationToken);
            }

            using var reloaded = new SettingsStore(settingsPath);
            Assert.Equal(expected, reloaded.Current.Basic.HomePageTheme);
            Assert.Equal(ThemeMode.Dark, reloaded.Current.Basic.ThemeMode);
        }
        finally
        {
            DeleteDirectory(directory);
        }
    }

    [Fact]
    public async Task LegacyEncryptedSettingsMigrateToCurrentJson()
    {
        const string encryptedSettings =
            "UDJ8AeXk3SkFzjqDeR9NN7ixdDzvB+v4aiJqhU5G/JMye2ppve6HqFafbJsSlZWP6MppHjFhjSWbAe6zdh/FLopv05Gc9EFV";
        var directory = CreateTestDirectory();
        var settingsPath = Path.Combine(directory, "settings.json");

        try
        {
            await File.WriteAllTextAsync(
                settingsPath,
                encryptedSettings,
                TestContext.Current.CancellationToken);
            using var store = new SettingsStore(settingsPath);

            Assert.Equal(ThemeMode.Dark, store.Current.Basic.ThemeMode);
            Assert.Equal(42, store.Current.User.Mid);
            Assert.Equal("legacy-user", store.Current.User.Name);

            await store.FlushAsync(TestContext.Current.CancellationToken);
            using var document = JsonDocument.Parse(await File.ReadAllTextAsync(
                settingsPath,
                TestContext.Current.CancellationToken));
            Assert.Equal(
                ApplicationSettingsValidator.CurrentSchemaVersion,
                document.RootElement.GetProperty("SchemaVersion").GetInt32());
        }
        finally
        {
            DeleteDirectory(directory);
        }
    }

    [Fact]
    public async Task LegacyAriaRateLimitsAreOwnedByBuiltInDownloaderSettings()
    {
        const string legacySettings =
            """{"Network":{"AriaMaxOverallDownloadLimit":321,"AriaMaxDownloadLimit":123}}""";
        var directory = CreateTestDirectory();
        var settingsPath = Path.Combine(directory, "settings.json");

        try
        {
            await File.WriteAllTextAsync(
                settingsPath,
                legacySettings,
                TestContext.Current.CancellationToken);
            using var store = new SettingsStore(settingsPath);

            Assert.Equal(321, store.Current.Network.MaxOverallDownloadLimit);
            Assert.Equal(123, store.Current.Network.MaxDownloadLimit);

            store.Update(settings => settings with
            {
                Network = settings.Network with
                {
                    MaxOverallDownloadLimit = 654,
                    MaxDownloadLimit = 456
                }
            });
            await store.FlushAsync(TestContext.Current.CancellationToken);

            using var document = JsonDocument.Parse(await File.ReadAllTextAsync(
                settingsPath,
                TestContext.Current.CancellationToken));
            var network = document.RootElement.GetProperty("Network");
            Assert.Equal(654, network.GetProperty("AriaMaxOverallDownloadLimit").GetInt32());
            Assert.Equal(456, network.GetProperty("AriaMaxDownloadLimit").GetInt32());
            Assert.False(network.TryGetProperty("MaxOverallDownloadLimit", out _));
            Assert.False(network.TryGetProperty("MaxDownloadLimit", out _));
        }
        finally
        {
            DeleteDirectory(directory);
        }
    }

    [Fact]
    public async Task InvalidSettingsArePreservedBeforeDefaultsAreWritten()
    {
        const string invalidSettings = "not-json-or-legacy-settings";
        var directory = CreateTestDirectory();
        var settingsPath = Path.Combine(directory, "settings.json");

        try
        {
            await File.WriteAllTextAsync(
                settingsPath,
                invalidSettings,
                TestContext.Current.CancellationToken);
            using var store = new SettingsStore(settingsPath);
            await store.FlushAsync(TestContext.Current.CancellationToken);

            var backup = Assert.Single(Directory.GetFiles(directory, "settings.json.invalid-*"));
            Assert.Equal(
                invalidSettings,
                await File.ReadAllTextAsync(backup, TestContext.Current.CancellationToken));
            using var document = JsonDocument.Parse(await File.ReadAllTextAsync(
                settingsPath,
                TestContext.Current.CancellationToken));
            Assert.Equal(
                ApplicationSettingsValidator.CurrentSchemaVersion,
                document.RootElement.GetProperty("SchemaVersion").GetInt32());
        }
        finally
        {
            DeleteDirectory(directory);
        }
    }

    [Fact]
    public async Task FutureSchemaIsNeverOverwrittenByAnOlderApplication()
    {
        const string futureSettings = "{\"SchemaVersion\":99,\"Basic\":{\"ThemeMode\":2}}";
        var directory = CreateTestDirectory();
        var settingsPath = Path.Combine(directory, "settings.json");

        try
        {
            await File.WriteAllTextAsync(
                settingsPath,
                futureSettings,
                TestContext.Current.CancellationToken);
            using var store = new SettingsStore(settingsPath);
            store.Update(settings => settings with
            {
                Basic = settings.Basic with { ThemeMode = ThemeMode.Light }
            });
            await store.FlushAsync(TestContext.Current.CancellationToken);

            Assert.Equal(
                futureSettings,
                await File.ReadAllTextAsync(settingsPath, TestContext.Current.CancellationToken));
        }
        finally
        {
            DeleteDirectory(directory);
        }
    }

    [Fact]
    public async Task UpdatesPublishImmutableValidatedSnapshots()
    {
        var directory = CreateTestDirectory();
        var settingsPath = Path.Combine(directory, "settings.json");

        try
        {
            using var store = new SettingsStore(settingsPath);
            var original = store.Current;

            var updated = store.Update(settings => settings with
            {
                Network = settings.Network with
                {
                    MaxCurrentDownloads = 0,
                    NetworkProxy = NetworkProxy.Custom,
                    CustomNetworkProxy = "not-a-proxy"
                }
            });

            Assert.Equal(3, original.Network.MaxCurrentDownloads);
            Assert.Equal(3, updated.Network.MaxCurrentDownloads);
            Assert.Equal(NetworkProxy.None, updated.Network.NetworkProxy);
            Assert.Empty(updated.Network.CustomNetworkProxy);
            Assert.Same(updated, store.Current);

            await store.FlushAsync(TestContext.Current.CancellationToken);
        }
        finally
        {
            DeleteDirectory(directory);
        }
    }

    [Fact]
    public async Task InactiveCustomProxySurvivesUnrelatedUpdatesAndModeRoundtrip()
    {
        const string customProxy = "http://127.0.0.1:18080";
        var directory = CreateTestDirectory();
        var settingsPath = Path.Combine(directory, "settings.json");

        try
        {
            using (var store = new SettingsStore(settingsPath))
            {
                store.Update(settings => settings with
                {
                    Network = settings.Network with
                    {
                        NetworkProxy = NetworkProxy.Custom,
                        CustomNetworkProxy = customProxy
                    }
                });
                var inactive = store.Update(settings => settings with
                {
                    Network = settings.Network with { NetworkProxy = NetworkProxy.None }
                });
                Assert.Equal(customProxy, inactive.Network.CustomNetworkProxy);

                var unrelated = store.Update(settings => settings with
                {
                    Basic = settings.Basic with { ThemeMode = ThemeMode.Dark }
                });
                Assert.Equal(customProxy, unrelated.Network.CustomNetworkProxy);
                await store.FlushAsync(TestContext.Current.CancellationToken);
            }

            using var reopened = new SettingsStore(settingsPath);
            Assert.Equal(NetworkProxy.None, reopened.Current.Network.NetworkProxy);
            Assert.Equal(customProxy, reopened.Current.Network.CustomNetworkProxy);

            var reactivated = reopened.Update(settings => settings with
            {
                Network = settings.Network with { NetworkProxy = NetworkProxy.Custom }
            });
            Assert.Equal(customProxy, reactivated.Network.CustomNetworkProxy);
        }
        finally
        {
            DeleteDirectory(directory);
        }
    }

    [Fact]
    public async Task PublishedSnapshotsKeepNestedCollectionsImmutableAcrossUpdates()
    {
        var directory = CreateTestDirectory();
        var settingsPath = Path.Combine(directory, "settings.json");

        try
        {
            using var store = new SettingsStore(settingsPath);
            var original = store.Current;

            var updated = store.Update(settings => settings with
            {
                Video = settings.Video with
                {
                    HistoryVideoRootPaths = ["D:/DownKyi"],
                    FileNameParts = [FileNamePart.MainTitle]
                }
            });

            Assert.Empty(original.Video.HistoryVideoRootPaths);
            Assert.NotEqual(["D:/DownKyi"], original.Video.HistoryVideoRootPaths);
            Assert.Equal(["D:/DownKyi"], updated.Video.HistoryVideoRootPaths);
            Assert.Equal([FileNamePart.MainTitle], updated.Video.FileNameParts);
            Assert.NotEqual(updated.Video.FileNameParts, original.Video.FileNameParts);

            await store.FlushAsync(TestContext.Current.CancellationToken);
        }
        finally
        {
            DeleteDirectory(directory);
        }
    }

    [Theory]
    [InlineData("not-json")]
    [InlineData("[]")]
    public async Task TemporarySettingsValidationRejectsInvalidPayloads(string payload)
    {
        var directory = CreateTestDirectory();
        var temporaryPath = Path.Combine(directory, "settings.tmp");

        try
        {
            await File.WriteAllTextAsync(
                temporaryPath,
                payload,
                TestContext.Current.CancellationToken);

            await Assert.ThrowsAsync<Newtonsoft.Json.JsonSerializationException>(() =>
                SettingsManager.ValidateTemporarySettingsFileAsync(
                    temporaryPath,
                    TestContext.Current.CancellationToken));
        }
        finally
        {
            DeleteDirectory(directory);
        }
    }

    [Fact]
    public async Task LegacySettersCannotPersistValuesRejectedByTheSnapshotContract()
    {
        var directory = CreateTestDirectory();
        var settingsPath = Path.Combine(directory, "settings.json");

        try
        {
            using var manager = new SettingsManager(settingsPath);
            using var store = new SettingsStore(manager);
            manager.SetMaxCurrentDownloads(0);

            Assert.Equal(3, store.Current.Network.MaxCurrentDownloads);
            Assert.Equal(3, manager.GetMaxCurrentDownloads());

            await store.FlushAsync(TestContext.Current.CancellationToken);
        }
        finally
        {
            DeleteDirectory(directory);
        }
    }

    [Fact]
    public async Task CanceledFlushDoesNotLoseTheNextSuccessfulWrite()
    {
        var directory = CreateTestDirectory();
        var settingsPath = Path.Combine(directory, "settings.json");

        try
        {
            using var store = new SettingsStore(settingsPath);
            store.Update(settings => settings with
            {
                Basic = settings.Basic with { ThemeMode = ThemeMode.Dark }
            });
            using var cancellation = new CancellationTokenSource();
            await cancellation.CancelAsync();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => store.FlushAsync(cancellation.Token));
            await store.FlushAsync(TestContext.Current.CancellationToken);

            Assert.True(File.Exists(settingsPath));
            Assert.Empty(Directory.GetFiles(directory, "*.tmp"));
        }
        finally
        {
            DeleteDirectory(directory);
        }
    }

    [Fact]
    public async Task AsyncDisposeFlushesPendingChanges()
    {
        var directory = CreateTestDirectory();
        var settingsPath = Path.Combine(directory, "settings.json");

        try
        {
            var store = new SettingsStore(settingsPath);
            store.Update(settings => settings with
            {
                Basic = settings.Basic with { ThemeMode = ThemeMode.Dark }
            });

            await store.DisposeAsync().ConfigureAwait(true);

            Assert.True(File.Exists(settingsPath));
            using var document = JsonDocument.Parse(await File.ReadAllTextAsync(
                settingsPath,
                TestContext.Current.CancellationToken));
            Assert.Equal(
                (int)ThemeMode.Dark,
                document.RootElement.GetProperty("Basic").GetProperty("ThemeMode").GetInt32());
        }
        finally
        {
            DeleteDirectory(directory);
        }
    }

    [Fact]
    public async Task AsyncDisposeCancelsPendingDebounceAndFlushesWithoutWaitingForDelay()
    {
        var directory = CreateTestDirectory();
        var settingsPath = Path.Combine(directory, "settings.json");
        var delay = new ControlledDelay();

        try
        {
            var manager = new SettingsManager(
                settingsPath,
                NullLogger<SettingsManager>.Instance,
                TimeSpan.FromDays(1),
                delay.WaitAsync);
            manager.SetThemeMode(ThemeMode.Dark);
            await delay.Started.WaitAsync(TestContext.Current.CancellationToken);

            await manager.DisposeAsync().ConfigureAwait(true);

            await delay.Canceled.WaitAsync(TestContext.Current.CancellationToken);
            Assert.True(File.Exists(settingsPath));
            using var document = JsonDocument.Parse(await File.ReadAllTextAsync(
                settingsPath,
                TestContext.Current.CancellationToken));
            Assert.Equal(
                (int)ThemeMode.Dark,
                document.RootElement.GetProperty("Basic").GetProperty("ThemeMode").GetInt32());
        }
        finally
        {
            DeleteDirectory(directory);
        }
    }

    [Fact]
    public async Task SynchronousDisposeStopsPendingDebounceWithoutPersisting()
    {
        var directory = CreateTestDirectory();
        var settingsPath = Path.Combine(directory, "settings.json");
        var delay = new ControlledDelay();

        try
        {
            var manager = new SettingsManager(
                settingsPath,
                NullLogger<SettingsManager>.Instance,
                TimeSpan.FromDays(1),
                delay.WaitAsync);
            manager.SetThemeMode(ThemeMode.Dark);
            await delay.Started.WaitAsync(TestContext.Current.CancellationToken);

            DisposeSynchronously(manager);

            Assert.True(delay.CancellationRequested);
            await delay.Stopped.WaitAsync(TestContext.Current.CancellationToken);
            Assert.False(File.Exists(settingsPath));
            Assert.Empty(Directory.GetFiles(directory));
        }
        finally
        {
            DeleteDirectory(directory);
        }
    }

    [Fact]
    public async Task CommitAsyncCanBeReopenedImmediatelyWithoutAnAdditionalFlush()
    {
        var directory = CreateTestDirectory();
        var settingsPath = Path.Combine(directory, "settings.json");
        const string selectedDirectory = "D:/DownKyi/Committed";

        try
        {
            using var store = new SettingsStore(settingsPath);

            var result = await store.CommitAsync(
                settings => settings with
                {
                    Video = settings.Video with { SaveVideoRootPath = selectedDirectory }
                },
                TestContext.Current.CancellationToken);

            Assert.True(result.Succeeded);
            Assert.Equal(selectedDirectory, store.Current.Video.SaveVideoRootPath);
            using var reopened = new SettingsStore(settingsPath);
            Assert.Equal(selectedDirectory, reopened.Current.Video.SaveVideoRootPath);
        }
        finally
        {
            DeleteDirectory(directory);
        }
    }

    [Fact]
    public async Task CommitAsyncAccessDeniedKeepsThePublishedAndPersistedSettings()
    {
        const string source = """
            {"SchemaVersion":1,"Video":{"SaveVideoRootPath":"D:/DownKyi/Original"}}
            """;
        var directory = CreateTestDirectory();
        var settingsPath = Path.Combine(directory, "settings.json");

        try
        {
            await File.WriteAllTextAsync(settingsPath, source, TestContext.Current.CancellationToken);
            using var manager = new SettingsManager(
                settingsPath,
                NullLogger<SettingsManager>.Instance,
                TimeSpan.FromDays(1),
                static (delay, cancellationToken) => Task.Delay(delay, cancellationToken),
                static _ => throw new UnauthorizedAccessException("Simulated settings write denial."));
            using var store = new SettingsStore(manager);

            var result = await store.CommitAsync(
                settings => settings with
                {
                    Video = settings.Video with { SaveVideoRootPath = "D:/DownKyi/Denied" }
                },
                TestContext.Current.CancellationToken);

            Assert.False(result.Succeeded);
            Assert.Equal(SettingsCommitFailure.WriteFailed, result.Failure);
            Assert.Equal("D:/DownKyi/Original", result.Settings.Video.SaveVideoRootPath);
            Assert.Equal("D:/DownKyi/Original", store.Current.Video.SaveVideoRootPath);
            Assert.Equal(
                source,
                await File.ReadAllTextAsync(settingsPath, TestContext.Current.CancellationToken));
        }
        finally
        {
            DeleteDirectory(directory);
        }
    }

    [Fact]
    public async Task CommitAsyncReportsDisabledPersistenceWithoutOverwritingFutureSettings()
    {
        const string futureSettings =
            "{\"SchemaVersion\":99,\"Video\":{\"SaveVideoRootPath\":\"D:/DownKyi/Future\"}}";
        var directory = CreateTestDirectory();
        var settingsPath = Path.Combine(directory, "settings.json");

        try
        {
            await File.WriteAllTextAsync(
                settingsPath,
                futureSettings,
                TestContext.Current.CancellationToken);
            using var store = new SettingsStore(settingsPath);

            var result = await store.CommitAsync(
                settings => settings with
                {
                    Video = settings.Video with { SaveVideoRootPath = "D:/DownKyi/Rejected" }
                },
                TestContext.Current.CancellationToken);

            Assert.False(result.Succeeded);
            Assert.Equal(SettingsCommitFailure.PersistenceDisabled, result.Failure);
            Assert.Equal("D:/DownKyi/Future", store.Current.Video.SaveVideoRootPath);
            Assert.Equal(
                futureSettings,
                await File.ReadAllTextAsync(settingsPath, TestContext.Current.CancellationToken));
        }
        finally
        {
            DeleteDirectory(directory);
        }
    }

    [Fact]
    public async Task CommitAsyncFailureBeforeAtomicReplaceLeavesOnlyTheCompletePreviousFile()
    {
        const string source = """
            {"SchemaVersion":1,"Video":{"SaveVideoRootPath":"D:/DownKyi/Stable"}}
            """;
        var directory = CreateTestDirectory();
        var settingsPath = Path.Combine(directory, "settings.json");

        try
        {
            await File.WriteAllTextAsync(settingsPath, source, TestContext.Current.CancellationToken);
            using var manager = new SettingsManager(
                settingsPath,
                NullLogger<SettingsManager>.Instance,
                TimeSpan.FromDays(1),
                static (delay, cancellationToken) => Task.Delay(delay, cancellationToken),
                static _ => throw new IOException("Simulated failure before atomic replacement."));
            using var store = new SettingsStore(manager);

            var result = await store.CommitAsync(
                settings => settings with
                {
                    Video = settings.Video with { SaveVideoRootPath = "D:/DownKyi/Incomplete" }
                },
                TestContext.Current.CancellationToken);

            Assert.False(result.Succeeded);
            Assert.Equal(SettingsCommitFailure.WriteFailed, result.Failure);
            Assert.Equal("D:/DownKyi/Stable", store.Current.Video.SaveVideoRootPath);
            Assert.Equal(
                source,
                await File.ReadAllTextAsync(settingsPath, TestContext.Current.CancellationToken));
            Assert.Empty(Directory.GetFiles(directory, "*.tmp"));
        }
        finally
        {
            DeleteDirectory(directory);
        }
    }

    [Fact]
    public async Task CommitAsyncBuildsCandidateAfterQueuedWriterCompletes()
    {
        const string source =
            "{\"SchemaVersion\":1,\"Video\":{\"Quality\":100,\"AudioQuality\":30280,\"SaveVideoRootPath\":\"D:/DownKyi/Original\"}}";
        const string selectedDirectory = "D:/DownKyi/Committed";
        var directory = CreateTestDirectory();
        var settingsPath = Path.Combine(directory, "settings.json");
        var firstWriteReached = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstWrite = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var replacementAttempt = 0;
        var transformInvocationCount = 0;
        var observedQuality = 0;

        try
        {
            await File.WriteAllTextAsync(settingsPath, source, TestContext.Current.CancellationToken);
            using var manager = new SettingsManager(
                settingsPath,
                NullLogger<SettingsManager>.Instance,
                TimeSpan.FromDays(1),
                static (delay, cancellationToken) => Task.Delay(delay, cancellationToken),
                async cancellationToken =>
                {
                    switch (Interlocked.Increment(ref replacementAttempt))
                    {
                        case 1:
                            firstWriteReached.TrySetResult();
                            await releaseFirstWrite.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
                            break;
                    }
                });
            using var store = new SettingsStore(manager);
            store.Update(settings => settings with
            {
                Video = settings.Video with { AudioQuality = 30232 }
            });
            var flushTask = store.FlushAsync(TestContext.Current.CancellationToken);
            await firstWriteReached.Task.WaitAsync(TestContext.Current.CancellationToken);

            var commitTask = store.CommitAsync(
                settings =>
                {
                    Interlocked.Increment(ref transformInvocationCount);
                    Volatile.Write(ref observedQuality, settings.Video.Quality);
                    return settings with
                    {
                        Video = settings.Video with { SaveVideoRootPath = selectedDirectory }
                    };
                },
                TestContext.Current.CancellationToken);
            Assert.Equal(0, Volatile.Read(ref transformInvocationCount));
            store.Update(settings => settings with
            {
                Video = settings.Video with { Quality = 80 }
            });
            releaseFirstWrite.TrySetResult();

            await flushTask.ConfigureAwait(true);
            var result = await commitTask.ConfigureAwait(true);
            await store.FlushAsync(TestContext.Current.CancellationToken);
            using var reopened = new SettingsStore(settingsPath);

            Assert.True(result.Succeeded);
            Assert.Equal(80, store.Current.Video.Quality);
            Assert.Equal(selectedDirectory, store.Current.Video.SaveVideoRootPath);
            Assert.Equal(80, reopened.Current.Video.Quality);
            Assert.Equal(selectedDirectory, reopened.Current.Video.SaveVideoRootPath);
            Assert.Equal(1, Volatile.Read(ref transformInvocationCount));
            Assert.Equal(80, Volatile.Read(ref observedQuality));
            Assert.Equal(3, Volatile.Read(ref replacementAttempt));
        }
        finally
        {
            releaseFirstWrite.TrySetResult();
            DeleteDirectory(directory);
        }
    }

    [Fact]
    public async Task CommitAsyncDoesNotReplaceFileWhenPreparedCandidateIsSuperseded()
    {
        const string source =
            "{\"SchemaVersion\":1,\"Video\":{\"Quality\":100,\"AudioQuality\":30280,\"SaveVideoRootPath\":\"D:/DownKyi/Original\"}}";
        var directory = CreateTestDirectory();
        var settingsPath = Path.Combine(directory, "settings.json");
        var firstCandidatePrepared = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstCandidate = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var replacementAttempt = 0;

        try
        {
            await File.WriteAllTextAsync(settingsPath, source, TestContext.Current.CancellationToken);
            using var manager = new SettingsManager(
                settingsPath,
                NullLogger<SettingsManager>.Instance,
                TimeSpan.FromDays(1),
                static (delay, cancellationToken) => Task.Delay(delay, cancellationToken),
                async cancellationToken =>
                {
                    switch (Interlocked.Increment(ref replacementAttempt))
                    {
                        case 1:
                            firstCandidatePrepared.TrySetResult();
                            await releaseFirstCandidate.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
                            break;
                        case 2:
                            throw new IOException("Simulated retry failure after supersession.");
                    }
                });
            using var store = new SettingsStore(manager);
            var commitTask = store.CommitAsync(
                settings => settings with
                {
                    Video = settings.Video with { SaveVideoRootPath = "D:/DownKyi/Rejected" }
                },
                TestContext.Current.CancellationToken);
            await firstCandidatePrepared.Task.WaitAsync(TestContext.Current.CancellationToken);
            store.Update(settings => settings with
            {
                Video = settings.Video with { Quality = 80 }
            });
            releaseFirstCandidate.TrySetResult();

            var result = await commitTask.ConfigureAwait(true);

            Assert.False(result.Succeeded);
            Assert.Equal(SettingsCommitFailure.WriteFailed, result.Failure);
            Assert.Equal(80, store.Current.Video.Quality);
            Assert.Equal("D:/DownKyi/Original", store.Current.Video.SaveVideoRootPath);
            Assert.Equal(
                source,
                await File.ReadAllTextAsync(settingsPath, TestContext.Current.CancellationToken));
            Assert.Empty(Directory.GetFiles(directory, "*.tmp"));

            await store.FlushAsync(TestContext.Current.CancellationToken);
            using var reopened = new SettingsStore(settingsPath);
            Assert.Equal(80, reopened.Current.Video.Quality);
            Assert.Equal("D:/DownKyi/Original", reopened.Current.Video.SaveVideoRootPath);
            Assert.Equal(3, Volatile.Read(ref replacementAttempt));
        }
        finally
        {
            releaseFirstCandidate.TrySetResult();
            DeleteDirectory(directory);
        }
    }

    [Fact]
    public async Task UpdateAfterDurableReplaceBuildsFromCommittedManagerState()
    {
        const string source =
            "{\"SchemaVersion\":1,\"Video\":{\"Quality\":100,\"SaveVideoRootPath\":\"D:/DownKyi/Original\"}}";
        const string selectedDirectory = "D:/DownKyi/Committed";
        var directory = CreateTestDirectory();
        var settingsPath = Path.Combine(directory, "settings.json");
        using var commitNotificationReached = new ManualResetEventSlim();
        using var releaseCommitNotification = new ManualResetEventSlim();
        var blockNotifications = 0;
        var blockedNotification = 0;
        var cancellationToken = TestContext.Current.CancellationToken;

        try
        {
            await File.WriteAllTextAsync(settingsPath, source, TestContext.Current.CancellationToken);
            using var manager = new SettingsManager(settingsPath);
            manager.Changed += () =>
            {
                if (Volatile.Read(ref blockNotifications) == 0
                    || Interlocked.CompareExchange(ref blockedNotification, 1, 0) != 0)
                {
                    return;
                }

                commitNotificationReached.Set();
                Assert.True(
                    releaseCommitNotification.Wait(TimeSpan.FromSeconds(5), cancellationToken),
                    "The durable commit notification was not released.");
            };
            using var store = new SettingsStore(manager);
            Volatile.Write(ref blockNotifications, 1);

            var commitTask = store.CommitAsync(
                settings => settings with
                {
                    Video = settings.Video with { SaveVideoRootPath = selectedDirectory }
                },
                cancellationToken);
            Assert.True(
                commitNotificationReached.Wait(TimeSpan.FromSeconds(5), cancellationToken),
                "The durable replacement did not reach its publication boundary.");

            store.Update(settings => settings with
            {
                Video = settings.Video with { Quality = 80 }
            });
            releaseCommitNotification.Set();
            var result = await commitTask.ConfigureAwait(true);
            await store.FlushAsync(cancellationToken);
            using var reopened = new SettingsStore(settingsPath);

            Assert.True(result.Succeeded);
            Assert.Equal(80, store.Current.Video.Quality);
            Assert.Equal(selectedDirectory, store.Current.Video.SaveVideoRootPath);
            Assert.Equal(80, reopened.Current.Video.Quality);
            Assert.Equal(selectedDirectory, reopened.Current.Video.SaveVideoRootPath);
        }
        finally
        {
            releaseCommitNotification.Set();
            DeleteDirectory(directory);
        }
    }

    private static string CreateTestDirectory()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"downkyi-settings-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        return directory;
    }

    private static void DeleteDirectory(string directory)
    {
        if (Directory.Exists(directory))
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static void DisposeSynchronously(SettingsManager manager)
    {
        manager.Dispose();
    }

    private sealed class ControlledDelay
    {
        private readonly TaskCompletionSource _canceled = new(
            TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _started = new(
            TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _stopped = new(
            TaskCreationOptions.RunContinuationsAsynchronously);
        private CancellationToken _cancellationToken;

        public Task Started => _started.Task;

        public Task Canceled => _canceled.Task;

        public bool CancellationRequested => _cancellationToken.IsCancellationRequested;

        public Task Stopped => _stopped.Task;

        public async Task WaitAsync(TimeSpan _, CancellationToken cancellationToken)
        {
            _cancellationToken = cancellationToken;
            _started.TrySetResult();
            using var registration = cancellationToken.Register(
                static state => ((TaskCompletionSource)state!).TrySetResult(),
                _canceled);
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            finally
            {
                _stopped.TrySetResult();
            }
        }
    }
}
