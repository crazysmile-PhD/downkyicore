using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.VisualTree;
using CommunityToolkit.Mvvm.Input;
using DownKyi.Application.Desktop;
using DownKyi.Commands;
using DownKyi.Infrastructure.FFmpeg;
using DownKyi.Utils;
using Microsoft.Extensions.Logging;

namespace DownKyi.ViewModels.Toolbox;

internal class ExtractMediaViewModel : ViewModelBase
{
    public const string Tag = "PageToolboxExtractMedia";

    private bool _isExtracting;
    private readonly IFilePickerService _filePickerService;
    private readonly FfmpegProcessor _ffmpegProcessor;
    private readonly ILogger<ExtractMediaViewModel> _logger;
    private readonly ToolboxOutputBuffer _output;

    #region 页面属性申明

    private string _videoPathsStr = string.Empty;

    public string VideoPathsStr
    {
        get => _videoPathsStr;
        set => SetProperty(ref _videoPathsStr, value);
    }

    private IReadOnlyList<string> _videoPaths = Array.Empty<string>();

    public IReadOnlyList<string> VideoPaths
    {
        get => _videoPaths;
        set
        {
            _videoPaths = value;
            VideoPathsStr = string.Join(Environment.NewLine, value);
        }
    }

    private string _status = string.Empty;

    public string Status
    {
        get => _status;
        set => SetProperty(ref _status, value);
    }

    #endregion

    public ExtractMediaViewModel(
        IDesktopInteractionContext desktopInteractions,
        IFilePickerService filePickerService,
        FfmpegProcessor ffmpegProcessor,
        ILogger<ExtractMediaViewModel> logger) : base(desktopInteractions)
    {
        _filePickerService = filePickerService ?? throw new ArgumentNullException(nameof(filePickerService));
        _ffmpegProcessor = ffmpegProcessor ?? throw new ArgumentNullException(nameof(ffmpegProcessor));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _output = new ToolboxOutputBuffer(value => Status = value, PropertyChangeAsync);
        #region 属性初始化

        VideoPaths = Array.Empty<string>();

        #endregion
    }

    #region 命令申明

    private DownKyiAsyncDelegateCommand? _selectVideoCommand;

    public DownKyiAsyncDelegateCommand SelectVideoCommand => _selectVideoCommand ??= new DownKyiAsyncDelegateCommand(ExecuteSelectVideoCommand, _logger);

    private async Task ExecuteSelectVideoCommand()
    {
        if (_isExtracting)
        {
            Notifications.Show(DictionaryResource.GetString("TipWaitTaskFinished"));
            return;
        }

        VideoPaths = await _filePickerService.SelectVideosAsync().ConfigureAwait(true);
    }

    private DownKyiAsyncDelegateCommand? _extractAudioCommand;

    public DownKyiAsyncDelegateCommand ExtractAudioCommand => _extractAudioCommand ??= new DownKyiAsyncDelegateCommand(ExecuteExtractAudioCommand, _logger);

    private async Task ExecuteExtractAudioCommand()
    {
        if (_isExtracting)
        {
            Notifications.Show(DictionaryResource.GetString("TipWaitTaskFinished"));
            return;
        }

        if (VideoPaths.Count <= 0)
        {
            Notifications.Show(DictionaryResource.GetString("TipNoSelectedVideo"));
            return;
        }

        var appendOutput = _output.BeginOperation();

        _isExtracting = true;
        try
        {
            foreach (var item in VideoPaths)
            {
                var audioFileName = item.Remove(item.Length - 4, 4) + ".aac";
                await _ffmpegProcessor.ExtractAudioAsync(
                    item,
                    audioFileName,
                    appendOutput).ConfigureAwait(true);
            }
        }
        finally
        {
            _isExtracting = false;
        }
    }

    private DownKyiAsyncDelegateCommand? _extractVideoCommand;

    public DownKyiAsyncDelegateCommand ExtractVideoCommand => _extractVideoCommand ??= new DownKyiAsyncDelegateCommand(ExecuteExtractVideoCommand, _logger);

    private async Task ExecuteExtractVideoCommand()
    {
        if (_isExtracting)
        {
            Notifications.Show(DictionaryResource.GetString("TipWaitTaskFinished"));
            return;
        }

        if (VideoPaths.Count <= 0)
        {
            Notifications.Show(DictionaryResource.GetString("TipNoSelectedVideo"));
            return;
        }

        var appendOutput = _output.BeginOperation();

        _isExtracting = true;
        try
        {
            foreach (var item in VideoPaths)
            {
                var videoFileName = item.Remove(item.Length - 4, 4) + "_onlyVideo.mp4";
                await _ffmpegProcessor.ExtractVideoAsync(
                    item,
                    videoFileName,
                    appendOutput).ConfigureAwait(true);
            }
        }
        finally
        {
            _isExtracting = false;
        }
    }

    private RelayCommand<object>? _statusCommand;

    public RelayCommand<object> StatusCommand => _statusCommand ??= RequiredParameterCommand.Create<object>(ExecuteStatusCommand);

    private void ExecuteStatusCommand(object parameter)
    {
        if (parameter is not TextBox output)
        {
            return;
        }

        output.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault()?.ScrollToEnd();
    }

    #endregion
}
