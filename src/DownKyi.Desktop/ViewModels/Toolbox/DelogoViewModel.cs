using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Shapes;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.VisualTree;
using CommunityToolkit.Mvvm.Input;
using DownKyi.Application.Desktop;
using DownKyi.Application.Diagnostics;
using DownKyi.Commands;
using DownKyi.Core.BiliApi.BiliUtils;
using DownKyi.Core.Utils.Validator;
using DownKyi.Infrastructure.FFmpeg;
using DownKyi.Utils;
using Microsoft.Extensions.Logging;
using Bitmap = Avalonia.Media.Imaging.Bitmap;
using Path = System.IO.Path;


namespace DownKyi.ViewModels.Toolbox;

internal class DelogoViewModel : ViewModelBase
{
    public const string Tag = "PageToolboxDelogo";

    // 是否正在执行去水印任务
    private bool _isDelogo;
    private readonly IFilePickerService _filePickerService;
    private readonly Func<string, TimeSpan, CancellationToken, Task<MemoryStream>> _extractFrameAsync;
    private readonly Func<string, string, int, int, int, int, Action<string>?, CancellationToken, Task<bool>> _delogoAsync;
    private readonly ILogger<DelogoViewModel> _logger;
    private readonly ToolboxOutputBuffer _output;
    private CancellationToken _pageLifetime;
    private CancellationTokenSource? _previewCancellation;

    private Bitmap? _source;

    public IImage? Source => _source;

    #region 页面属性申明

    private string? _videoPath = string.Empty;

    public string? VideoPath => _videoPath;

    private int _logoWidth;

    public int LogoWidth
    {
        get => _logoWidth;
        set
        {
            WatermarkArea = new Rect(_watermarkArea.X, _watermarkArea.Y, value, _watermarkArea.Height);
            SetProperty(ref _logoWidth, value);
        }
    }

    private int _logoHeight;

    public int LogoHeight
    {
        get => _logoHeight;
        set
        {
            WatermarkArea = new Rect(_watermarkArea.X, _watermarkArea.Y, _watermarkArea.Width, value);
            SetProperty(ref _logoHeight, value);
        }
    }

    private int _logoX;

    public int LogoX
    {
        get => _logoX;
        set
        {
            WatermarkArea = new Rect(value, _watermarkArea.Y, _watermarkArea.Width, _watermarkArea.Height);
            SetProperty(ref _logoX, value);
        }
    }

    private int _logoY;

    public int LogoY
    {
        get => _logoY;
        set
        {
            WatermarkArea = new Rect(_watermarkArea.X, value, _watermarkArea.Width, _watermarkArea.Height);
            SetProperty(ref _logoY, value);
        }
    }

    private string _status = string.Empty;

    public string Status
    {
        get => _status;
        set => SetProperty(ref _status, value);
    }

    private bool _updatingWatermarkArea;

    private Rect _watermarkArea;

    public Rect WatermarkArea
    {
        get => _watermarkArea;
        set
        {
            if (_updatingWatermarkArea) return;
            _updatingWatermarkArea = true;
            LogoHeight = (int)Math.Round(value.Height);
            LogoWidth = (int)Math.Round(value.Width);
            LogoX = (int)Math.Round(value.X);
            LogoY = (int)Math.Round(value.Y);
            SetProperty(ref _watermarkArea, value);
            _updatingWatermarkArea = false;
        }
    }


    public IReadOnlyList<SolidColorBrush> AvailableColors { get; }


    private SolidColorBrush _selectedColor = null!;

    public SolidColorBrush SelectedColor
    {
        get => _selectedColor;
        set => SetProperty(ref _selectedColor, value);
    }

    #endregion

    public DelogoViewModel(
        IDesktopInteractionContext desktopInteractions,
        IFilePickerService filePickerService,
        FfmpegProcessor ffmpegProcessor,
        ILogger<DelogoViewModel> logger)
        : this(desktopInteractions, filePickerService,
            (ffmpegProcessor ?? throw new ArgumentNullException(nameof(ffmpegProcessor))).ExtractVideoFrameAsync,
            ffmpegProcessor.DelogoAsync, logger)
    {
    }

    internal DelogoViewModel(
        IDesktopInteractionContext desktopInteractions,
        IFilePickerService filePickerService,
        Func<string, TimeSpan, CancellationToken, Task<MemoryStream>> extractFrameAsync,
        Func<string, string, int, int, int, int, Action<string>?, CancellationToken, Task<bool>> delogoAsync,
        ILogger<DelogoViewModel> logger) : base(desktopInteractions)
    {
        _filePickerService = filePickerService ?? throw new ArgumentNullException(nameof(filePickerService));
        _extractFrameAsync = extractFrameAsync ?? throw new ArgumentNullException(nameof(extractFrameAsync));
        _delogoAsync = delogoAsync ?? throw new ArgumentNullException(nameof(delogoAsync));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _output = new ToolboxOutputBuffer(value => Status = value, PropertyChangeAsync);
        #region 属性初始化

        AvailableColors = new[]{
            new SolidColorBrush(Colors.Red),
            new SolidColorBrush(Colors.Green),
            new SolidColorBrush(Colors.Blue),
            new SolidColorBrush(Colors.White),
            new SolidColorBrush(Colors.Black),
            new SolidColorBrush(Colors.Gray),
            new SolidColorBrush(Colors.Fuchsia),
        };
        SelectedColor = AvailableColors[0];
        WatermarkArea = new Rect(20, 20, 100, 100);
        #endregion
    }

    #region 命令申明

    // 选择视频事件
    private DownKyiAsyncDelegateCommand? _selectVideoCommand;

    public DownKyiAsyncDelegateCommand SelectVideoCommand => _selectVideoCommand ??= new DownKyiAsyncDelegateCommand(
        ExecuteSelectVideoCommand, _logger, () => !IsDisposed);

    /// <summary>
    /// 选择视频事件
    /// </summary>
    private async Task ExecuteSelectVideoCommand()
    {
        if (_isDelogo)
        {
            Notifications.Show(DictionaryResource.GetString("TipWaitTaskFinished"));
            return;
        }
        var cancellationToken = ReplaceCancellationSource(ref _previewCancellation, _pageLifetime);
        try
        {
            var videoPath = await _filePickerService.SelectVideoAsync(cancellationToken).ConfigureAwait(true);
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrEmpty(videoPath))
            {
                return;
            }

            using var stream = await _extractFrameAsync(
                videoPath, TimeSpan.FromSeconds(1), cancellationToken).ConfigureAwait(true);
            cancellationToken.ThrowIfCancellationRequested();
            Bitmap? frame = null;
            try
            {
                frame = new Bitmap(stream);
                cancellationToken.ThrowIfCancellationRequested();
                ReplacePreview(videoPath, ref frame);
            }
            finally
            {
                frame?.Dispose();
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException
                                 or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            _logger.LogErrorMessage("Delogo preview extraction failed.", e);
        }
        finally
        {
            ReleaseCancellationSource(ref _previewCancellation, cancellationToken);
        }
    }

    private void ReplacePreview(string videoPath, ref Bitmap? frame)
    {
        var previous = _source;
        _videoPath = videoPath;
        _source = frame;
        // The page owns the frame before bindings observe the new selection.
        frame = null;
        try
        {
            OnPropertyChanged(nameof(VideoPath));
            OnPropertyChanged(nameof(Source));
        }
        finally
        {
            previous?.Dispose();
        }
    }

    // 去水印事件
    private DownKyiAsyncDelegateCommand? _delogoCommand;

    private RelayCommand<string>? _logoWidthCommand;
    private RelayCommand<string>? _logoHeightCommand;
    private RelayCommand<string>? _logoXCommand;
    private RelayCommand<string>? _logoYCommand;

    public RelayCommand<string> LogoWidthCommand =>
        _logoWidthCommand ??= RequiredParameterCommand.Create<string>(parameter =>
            ApplyGeometryInput(parameter, allowZero: false, value => LogoWidth = value,
                nameof(LogoWidth), "TipInputRightLogoWidth"));

    public RelayCommand<string> LogoHeightCommand =>
        _logoHeightCommand ??= RequiredParameterCommand.Create<string>(parameter =>
            ApplyGeometryInput(parameter, allowZero: false, value => LogoHeight = value,
                nameof(LogoHeight), "TipInputRightLogoHeight"));

    public RelayCommand<string> LogoXCommand =>
        _logoXCommand ??= RequiredParameterCommand.Create<string>(parameter =>
            ApplyGeometryInput(parameter, allowZero: true, value => LogoX = value,
                nameof(LogoX), "TipInputRightLogoX"));

    public RelayCommand<string> LogoYCommand =>
        _logoYCommand ??= RequiredParameterCommand.Create<string>(parameter =>
            ApplyGeometryInput(parameter, allowZero: true, value => LogoY = value,
                nameof(LogoY), "TipInputRightLogoY"));

    public DownKyiAsyncDelegateCommand DelogoCommand => _delogoCommand ??= new DownKyiAsyncDelegateCommand(ExecuteDelogoCommand, _logger);

    /// <summary>
    /// 去水印事件
    /// </summary>
    private async Task ExecuteDelogoCommand()
    {
        if (_isDelogo)
        {
            Notifications.Show(DictionaryResource.GetString("TipWaitTaskFinished"));
            return;
        }

        if (VideoPath is null or "")
        {
            Notifications.Show(DictionaryResource.GetString("TipNoSelectedVideo"));
            return;
        }

        if (LogoWidth == -1)
        {
            Notifications.Show(DictionaryResource.GetString("TipInputRightLogoWidth"));
            return;
        }

        if (LogoHeight == -1)
        {
            Notifications.Show(DictionaryResource.GetString("TipInputRightLogoHeight"));
            return;
        }

        if (LogoX == -1)
        {
            Notifications.Show(DictionaryResource.GetString("TipInputRightLogoX"));
            return;
        }

        if (LogoY == -1)
        {
            Notifications.Show(DictionaryResource.GetString("TipInputRightLogoY"));
            return;
        }

        // 新文件名
        var newFileName = VideoPath.Insert(VideoPath.Length - 4, "_delogo");
        var appendOutput = _output.BeginOperation();

        _isDelogo = true;
        CancelAndDispose(ref _previewCancellation);
        try
        {
            await _delogoAsync(
                VideoPath,
                newFileName,
                _logoX,
                _logoY,
                _logoWidth,
                _logoHeight,
                appendOutput,
                CancellationToken.None).ConfigureAwait(true);
        }
        finally
        {
            _isDelogo = false;
        }
    }

    private void ApplyGeometryInput(
        string parameter,
        bool allowZero,
        Action<int> apply,
        string propertyName,
        string validationMessageKey)
    {
        var parsed = Number.GetInt(parameter);
        var minimum = allowZero ? 0 : 1;
        if (parsed is >= 0 and <= int.MaxValue && parsed >= minimum)
        {
            apply((int)parsed);
        }
        else
        {
            Notifications.Show(DictionaryResource.GetString(validationMessageKey));
        }

        OnPropertyChanged(propertyName);
    }

    // Status改变事件
    private RelayCommand<object>? _statusCommand;

    public RelayCommand<object> StatusCommand => _statusCommand ??= RequiredParameterCommand.Create<object>(ExecuteStatusCommand);

    /// <summary>
    /// Status改变事件
    /// </summary>
    /// <param name="parameter"></param>
    private void ExecuteStatusCommand(object parameter)
    {
        if (parameter is not TextBox output)
        {
            return;
        }

        var scrollViewer = output.GetVisualDescendants()
            .OfType<ScrollViewer>()
            .FirstOrDefault();

        scrollViewer?.ScrollToEnd();
    }

    #endregion

    public override void OnNavigatedTo(AppNavigationContext navigationContext)
    {
        base.OnNavigatedTo(navigationContext);
        CancelAndDispose(ref _previewCancellation);
        _pageLifetime = navigationContext.Parameters.GetValue<CancellationToken>("lifetime");
    }

    public override void OnNavigatedFrom(AppNavigationContext navigationContext)
    {
        CancelAndDispose(ref _previewCancellation);
        base.OnNavigatedFrom(navigationContext);
    }

    protected override void Dispose(bool disposing)
    {
        if (IsDisposed)
        {
            return;
        }

        base.Dispose(disposing);
        if (disposing)
        {
            CancelAndDispose(ref _previewCancellation);
            Bitmap? empty = null;
            ReplacePreview(string.Empty, ref empty);
        }
    }
}
