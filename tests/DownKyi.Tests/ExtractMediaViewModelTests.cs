using DownKyi.Application.Desktop;
using DownKyi.Infrastructure.FFmpeg;
using DownKyi.ViewModels.Toolbox;
using Microsoft.Extensions.Logging.Abstractions;

namespace DownKyi.Tests;

public sealed class ExtractMediaViewModelTests
{
    [Fact]
    public async Task CancelingThePickerPreservesTheCurrentExtractionBatch()
    {
        using var settings = new TestSettingsStore();
        using var viewModel = new ExtractMediaViewModel(
            new TestDesktopInteractionContext(), new StubFilePickerService(),
            new FfmpegProcessor(settings.Store, NullLoggerFactory.Instance),
            NullLogger<ExtractMediaViewModel>.Instance)
        {
            VideoPaths = ["first.mp4", "second.mp4"]
        };
        var paths = viewModel.VideoPaths;
        var text = viewModel.VideoPathsStr;
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var command = viewModel.SelectVideoCommand;
        command.CanExecuteChanged += (_, _) =>
        {
            if (command.CanExecute(null)) completed.TrySetResult();
        };

        command.Execute(null);
        await completed.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Same(paths, viewModel.VideoPaths);
        Assert.Equal(text, viewModel.VideoPathsStr);
    }

    [Fact]
    public void VideoPathsPreservesBindingNameAndDisplayText()
    {
        using var settings = new TestSettingsStore();
        using var viewModel = new ExtractMediaViewModel(
            new TestDesktopInteractionContext(),
            new StubFilePickerService(),
            new FfmpegProcessor(settings.Store, NullLoggerFactory.Instance),
            NullLogger<ExtractMediaViewModel>.Instance)
        {
            VideoPaths = new[] { "first.mp4", "second.mp4" }
        };

        Assert.Equal(2, viewModel.VideoPaths.Count);
        Assert.Equal($"first.mp4{Environment.NewLine}second.mp4", viewModel.VideoPathsStr);
    }

    [Theory]
    [InlineData("aac", ".aac")]
    [InlineData("mp3", ".mp3")]
    [InlineData("flac", ".flac")]
    [InlineData("other", ".mka")]
    [InlineData(null, "_onlyVideo.mp4")]
    public async Task ExtractionPreservesExistingFilesAndUsesTheSelectedTrack(string? codec, string suffix)
    {
        var directory = Directory.CreateTempSubdirectory("downkyi-extract-");
        try
        {
            var token = TestContext.Current.CancellationToken;
            var stem = Path.Combine(directory.FullName, "影片 A");
            var input = stem + ".mp4";
            var existing = stem + suffix;
            var numbered = Path.ChangeExtension(existing, null) + "_2" + Path.GetExtension(existing);
            await File.WriteAllTextAsync(input, "first", token);
            await File.WriteAllTextAsync(existing, "second", token);
            using var settings = new TestSettingsStore();
            var runner = new ExtractionRunner(codec);
            var processor = new FfmpegProcessor(settings.Store, NullLoggerFactory.Instance, runner);
            using var viewModel = new ExtractMediaViewModel(
                new TestDesktopInteractionContext(), new StubFilePickerService(), processor,
                NullLogger<ExtractMediaViewModel>.Instance)
            {
                VideoPaths = codec == null ? [input, existing] : [input]
            };

            var command = codec == null ? viewModel.ExtractVideoCommand : viewModel.ExtractAudioCommand;
            var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            command.CanExecuteChanged += (_, _) =>
            {
                if (command.CanExecute(null)) completed.TrySetResult();
            };
            command.Execute(null);
            await completed.Task.WaitAsync(TimeSpan.FromSeconds(5), token);

            Assert.Equal("second", await File.ReadAllTextAsync(existing, token));
            Assert.Equal("first", await File.ReadAllTextAsync(numbered, token));
            if (codec == null)
            {
                Assert.Equal("second", await File.ReadAllTextAsync(stem + "_onlyVideo_onlyVideo.mp4", token));
                Assert.All(runner.Commands, call => Assert.Contains("0:V:0", call.Arguments));
            }
            else
            {
                Assert.Contains("a:0", runner.Commands[0].Arguments);
                Assert.Contains("0:a:0", runner.Commands[1].Arguments);
                Assert.Contains("copy", runner.Commands[1].Arguments);
            }

            var replaced = codec == null
                ? await processor.ExtractVideoAsync(input, existing, cancellationToken: token)
                : await processor.ExtractAudioAsync(input, existing, cancellationToken: token);
            Assert.False(replaced);
            Assert.Equal("second", await File.ReadAllTextAsync(existing, token));
            Assert.Empty(directory.EnumerateFiles("*.partial.*"));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task NumberedToolboxOutputFitsBesideAMaximumLengthInput()
    {
        var directory = Directory.CreateTempSubdirectory("downkyi-long-output-");
        try
        {
            var token = TestContext.Current.CancellationToken;
            var input = Path.Combine(directory.FullName, new string('a', 251) + ".mp4");
            await File.WriteAllTextAsync(input, "source", token);
            var existing = ToolboxOutputPath.GetAvailable(input, "_onlyVideo", ".mp4");
            await File.WriteAllTextAsync(existing, "prior", token);

            var output = ToolboxOutputPath.GetAvailable(input, "_onlyVideo", ".mp4");
            Assert.EndsWith("_onlyVideo_2.mp4", output, StringComparison.Ordinal);
            File.Copy(input, output);
            Assert.Equal("source", await File.ReadAllTextAsync(output, token));
            Assert.Equal("prior", await File.ReadAllTextAsync(existing, token));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private sealed class ExtractionRunner(string? codec) : IFfmpegProcessRunner
    {
        public List<FfmpegCommand> Commands { get; } = [];

        public Task<FfmpegProcessResult> RunAsync(
            FfmpegCommand command, TimeSpan timeout, CancellationToken cancellationToken = default)
        {
            Commands.Add(command);
            if (command.Operation == "probe-audio-codec")
                return Task.FromResult(new FfmpegProcessResult(true, 0, codec + "\n", string.Empty, false));

            var input = command.Arguments.SkipWhile(argument => argument != "-i").Skip(1).First();
            File.Copy(input, command.Arguments[^1]);
            return Task.FromResult(new FfmpegProcessResult(true, 0, string.Empty, string.Empty, false));
        }
    }

    private sealed class StubFilePickerService : IFilePickerService
    {
        public Task<string?> SelectFolderAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<string?>(null);

        public Task<string?> SelectVideoAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<string?>(null);

        public Task<IReadOnlyList<string>> SelectVideosAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<string>>(Array.Empty<string>());
    }
}
