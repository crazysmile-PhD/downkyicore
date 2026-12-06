using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;

namespace DownKyi.CustomControl;

internal sealed record PaintedMask(int Width, int Height, byte[] Pixels);

internal sealed class VideoFramePreview : Control, IDisposable
{
    public static readonly DirectProperty<VideoFramePreview, IImage?> SourceProperty =
        AvaloniaProperty.RegisterDirect<VideoFramePreview, IImage?>(
            nameof(Source),
            o => o.Source,
            (o, v) => o.Source = v);

    private IImage? _source;

    public IImage? Source
    {
        get => _source;
        set
        {
            if (ReferenceEquals(_source, value)) return;
            var sizeChanged = (_source is null ? (Size?)null : ImagePixelSize(_source)) !=
                              (value is null ? (Size?)null : ImagePixelSize(value));
            StopEdgePan();
            StopKeyboardPan();
            CancelAssistSelection();
            SetAndRaise(SourceProperty, ref _source, value);
            if (sizeChanged)
            {
                CancelRectangleSelection();
                ClearPaintedMask();
                ResetZoom();
            }
        }
    }

    public static readonly StyledProperty<int> FrameRevisionProperty =
        AvaloniaProperty.Register<VideoFramePreview, int>(nameof(FrameRevision));

    public int FrameRevision
    {
        get => GetValue(FrameRevisionProperty);
        set => SetValue(FrameRevisionProperty, value);
    }

    public static readonly StyledProperty<bool> IsZoomEnabledProperty =
        AvaloniaProperty.Register<VideoFramePreview, bool>(nameof(IsZoomEnabled));

    public bool IsZoomEnabled
    {
        get => GetValue(IsZoomEnabledProperty);
        set => SetValue(IsZoomEnabledProperty, value);
    }

    public static readonly StyledProperty<bool> IsPanModeProperty =
        AvaloniaProperty.Register<VideoFramePreview, bool>(nameof(IsPanMode));

    public bool IsPanMode
    {
        get => GetValue(IsPanModeProperty);
        set => SetValue(IsPanModeProperty, value);
    }

    public static readonly StyledProperty<bool> ShowWatermarkRectProperty =
        AvaloniaProperty.Register<VideoFramePreview, bool>(nameof(ShowWatermarkRect), true);

    public bool ShowWatermarkRect
    {
        get => GetValue(ShowWatermarkRectProperty);
        set => SetValue(ShowWatermarkRectProperty, value);
    }

    public static readonly StyledProperty<bool> AssistSelectionEnabledProperty =
        AvaloniaProperty.Register<VideoFramePreview, bool>(nameof(AssistSelectionEnabled));

    /// <summary>Drag a temporary image-space region for assisted watermark selection.</summary>
    public bool AssistSelectionEnabled
    {
        get => GetValue(AssistSelectionEnabledProperty);
        set => SetValue(AssistSelectionEnabledProperty, value);
    }

    public event EventHandler? AssistSelectionStarted;
    public event EventHandler<Rect>? AssistSelectionCompleted;
    private Point? _assistStart;
    private Point? _assistEnd;

    private bool _temporaryPan;
    private readonly DispatcherTimer _edgePanTimer = new() { Interval = TimeSpan.FromMilliseconds(33) };
    private readonly DispatcherTimer _keyboardPanTimer = new() { Interval = TimeSpan.FromMilliseconds(33) };
    private Vector _edgePanVelocity;
    private long _edgePanEntered;
    private Window? _edgePanWindow;
    private int _keyboardPanDirections;

    public bool SetKeyboardPanKey(Key key, bool pressed)
    {
        var direction = key switch { Key.W => 1, Key.A => 2, Key.S => 4, Key.D => 8, _ => 0 };
        if (direction == 0) return false;
        if (!pressed)
        {
            var wasActive = (_keyboardPanDirections & direction) != 0;
            _keyboardPanDirections &= ~direction;
            if (_keyboardPanDirections == 0) _keyboardPanTimer.Stop();
            return wasActive;
        }
        if (!IsZoomEnabled || Source == null || ZoomFactor <= 1 || _paintingMask || _assistStart != null ||
            _dragStartPoint != null || _panStartPoint != null) return false;
        if ((_keyboardPanDirections & direction) != 0) return true;
        StopEdgePan();
        _keyboardPanDirections |= direction;
        if (!_keyboardPanTimer.IsEnabled)
        {
            KeyboardPanTick(null, EventArgs.Empty);
            _keyboardPanTimer.Start();
        }
        return true;
    }

    public void StopKeyboardPan()
    {
        _keyboardPanTimer.Stop();
        _keyboardPanDirections = 0;
    }

    public void SetTemporaryPan(bool enabled)
    {
        if (_temporaryPan == enabled) return;
        _temporaryPan = enabled;
        if (enabled)
        {
            StopEdgePan();
            FinishMaskStroke();
            CancelAssistSelection();
        }
        RefreshToolCursor();
        InvalidateVisual();
    }

    public static readonly DirectProperty<VideoFramePreview, double> ZoomFactorProperty =
        AvaloniaProperty.RegisterDirect<VideoFramePreview, double>(nameof(ZoomFactor), o => o.ZoomFactor);

    private double _zoomFactor = 1;
    public double ZoomFactor
    {
        get => _zoomFactor;
        private set => SetAndRaise(ZoomFactorProperty, ref _zoomFactor, value);
    }

    public static readonly DirectProperty<VideoFramePreview, double> PositionProperty =
        AvaloniaProperty.RegisterDirect<VideoFramePreview, double>(
            nameof(Position),
            o => o.Position,
            (o, v) => o.Position = v);

    private double _position;

    public double Position
    {
        get => _position;
        set => SetAndRaise(PositionProperty, ref _position, value);
    }

    public static readonly DirectProperty<VideoFramePreview, Rect?> WatermarkRectProperty =
        AvaloniaProperty.RegisterDirect<VideoFramePreview, Rect?>(
            nameof(WatermarkRect),
            o => o.WatermarkRect,
            (o, v) => o.WatermarkRect = v);

    private Rect? _watermarkRect;

    public Rect? WatermarkRect
    {
        get => _watermarkRect;
        set => SetAndRaise(WatermarkRectProperty, ref _watermarkRect, value);
    }

    private double _edgeThreshold;

    public double EdgeThreshold
    {
        get => _edgeThreshold;
        set => SetAndRaise(EdgeThresholdProperty, ref _edgeThreshold, value);
    }

    public static readonly DirectProperty<VideoFramePreview, double> EdgeThresholdProperty =
        AvaloniaProperty.RegisterDirect<VideoFramePreview, double>(
            nameof(EdgeThreshold),
            o => o.EdgeThreshold,
            (o, v) => o.EdgeThreshold = v);

    public static readonly StyledProperty<IBrush> WatermarkBrushProperty =
        AvaloniaProperty.Register<VideoFramePreview, IBrush>(
            nameof(WatermarkBrush),
            Brushes.Red);

    public IBrush WatermarkBrush
    {
        get => GetValue(WatermarkBrushProperty);
        set => SetValue(WatermarkBrushProperty, value);
    }

    public static readonly StyledProperty<double> WatermarkThicknessProperty =
        AvaloniaProperty.Register<VideoFramePreview, double>(
            nameof(WatermarkThickness),
            2.0);

    public double WatermarkThickness
    {
        get => GetValue(WatermarkThicknessProperty);
        set => SetValue(WatermarkThicknessProperty, value);
    }

    public static readonly StyledProperty<bool> IsWatermarkInteractiveProperty =
        AvaloniaProperty.Register<VideoFramePreview, bool>(
            nameof(IsWatermarkInteractive),
            true);

    public bool IsWatermarkInteractive
    {
        get => GetValue(IsWatermarkInteractiveProperty);
        set => SetValue(IsWatermarkInteractiveProperty, value);
    }

    public static readonly StyledProperty<bool> MaskPaintingEnabledProperty =
        AvaloniaProperty.Register<VideoFramePreview, bool>(nameof(MaskPaintingEnabled));

    public bool MaskPaintingEnabled
    {
        get => GetValue(MaskPaintingEnabledProperty);
        set => SetValue(MaskPaintingEnabledProperty, value);
    }

    public static readonly StyledProperty<bool> MaskEraseEnabledProperty =
        AvaloniaProperty.Register<VideoFramePreview, bool>(nameof(MaskEraseEnabled));

    public bool MaskEraseEnabled
    {
        get => GetValue(MaskEraseEnabledProperty);
        set => SetValue(MaskEraseEnabledProperty, value);
    }

    /// <summary>Brush diameter in source image pixels, independent of preview zoom.</summary>
    public static readonly StyledProperty<double> MaskBrushSizeProperty =
        AvaloniaProperty.Register<VideoFramePreview, double>(nameof(MaskBrushSize), 12);

    public double MaskBrushSize
    {
        get => GetValue(MaskBrushSizeProperty);
        set => SetValue(MaskBrushSizeProperty, value);
    }

    public static readonly DirectProperty<VideoFramePreview, string?> MaskSourceKeyProperty =
        AvaloniaProperty.RegisterDirect<VideoFramePreview, string?>(
            nameof(MaskSourceKey), o => o.MaskSourceKey, (o, v) => o.MaskSourceKey = v);

    private string? _maskSourceKey;
    /// <summary>Identity of the video, not the current frame. Changing it clears the mask.</summary>
    public string? MaskSourceKey
    {
        get => _maskSourceKey;
        set
        {
            if (string.Equals(_maskSourceKey, value, StringComparison.Ordinal)) return;
            SetAndRaise(MaskSourceKeyProperty, ref _maskSourceKey, value);
            CancelRectangleSelection();
            CancelAssistSelection();
            ClearPaintedMask();
        }
    }

    public event EventHandler? PaintedMaskChanged;
    private byte[]? _paintedPixels;
    private int _maskWidth;
    private int _maskHeight;
    private int _paintedCount;
    private WriteableBitmap? _maskOverlay;
    private bool _disposed;
    private bool _paintingMask;
    private Point _lastMaskPoint;
    private Point? _brushCursorPoint;

    /// <summary>Returns an independent, full-resolution binary mask, or null if empty.</summary>
    public PaintedMask? GetPaintedMask() => _paintedPixels is not null && _paintedCount > 0
        ? new PaintedMask(_maskWidth, _maskHeight, (byte[])_paintedPixels.Clone()) : null;

    public void ClearPaintedMask()
    {
        var changed = _paintedCount > 0;
        _paintingMask = false;
        _paintedPixels = null;
        _paintedCount = _maskWidth = _maskHeight = 0;
        _maskOverlay?.Dispose();
        _maskOverlay = null;
        InvalidateVisual();
        if (changed) PaintedMaskChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Restores a mask only for the current source dimensions; copies the supplied pixels.</summary>
    public void SetPaintedMask(int width, int height, byte[] pixels)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(pixels);
        if (Source is null || string.IsNullOrWhiteSpace(MaskSourceKey) || width <= 0 || height <= 0 ||
            width != (int)Math.Round(ImagePixelSize(Source).Width) || height != (int)Math.Round(ImagePixelSize(Source).Height) ||
            (long)width * height != pixels.Length)
            throw new ArgumentException("The mask must match the current identified video frame.", nameof(pixels));

        _paintingMask = false;
        _paintedPixels = null;
        _paintedCount = _maskWidth = _maskHeight = 0;
        _maskOverlay?.Dispose();
        _maskOverlay = null;
        EnsureMaskStorage();
        for (var i = 0; i < pixels.Length; i++)
        {
            _paintedPixels![i] = pixels[i] == 0 ? (byte)0 : (byte)255;
            if (_paintedPixels[i] != 0) _paintedCount++;
        }
        UpdateMaskOverlay(0, 0, width, height);
        InvalidateVisual();
        PaintedMaskChanged?.Invoke(this, EventArgs.Empty);
    }

    private Rect? _transformedWatermarkRect;
    private Rect? _pendingWatermarkRect;
    private Point? _dragStartPoint;
    private Rect? _dragStartRect;
    private Point? _panStartPoint;
    private Vector _panStartOffset;
    private Vector _pan;
    private bool _drawingSelection;
    private WatermarkHandle _activeHandle = WatermarkHandle.None;
    private const double HandleSize = 8;

    private enum WatermarkHandle
    {
        None,
        TopLeft,
        TopRight,
        BottomLeft,
        BottomRight,
        Top,
        Bottom,
        Left,
        Right,
        Center
    }

    static VideoFramePreview()
    {
        AffectsRender<VideoFramePreview>(
            SourceProperty,
            FrameRevisionProperty,
            PositionProperty,
            WatermarkRectProperty,
            WatermarkBrushProperty,
            WatermarkThicknessProperty,
            IsWatermarkInteractiveProperty,
            ShowWatermarkRectProperty,
            ZoomFactorProperty);
    }

    public VideoFramePreview()
    {
        ClipToBounds = true;
        _edgePanTimer.Tick += EdgePanTick;
        _keyboardPanTimer.Tick += KeyboardPanTick;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        ReleaseVisualResources();
        base.OnDetachedFromVisualTree(e);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        ReleaseVisualResources();
        _paintedPixels = null;
        _paintedCount = _maskWidth = _maskHeight = 0;
        GC.SuppressFinalize(this);
    }

    private void ReleaseVisualResources()
    {
        StopEdgePan();
        StopKeyboardPan();
        if (_edgePanWindow != null) _edgePanWindow.Deactivated -= EdgePanWindowDeactivated;
        _edgePanWindow = null;
        FinishMaskStroke();
        CancelRectangleSelection();
        CancelAssistSelection();
        _maskOverlay?.Dispose();
        _maskOverlay = null;
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if ((change.Property == IsZoomEnabledProperty && !IsZoomEnabled) ||
            (change.Property == IsPanModeProperty && IsPanMode)) StopEdgePan();
        if (change.Property == IsZoomEnabledProperty && !IsZoomEnabled) StopKeyboardPan();
        if (change.Property == AssistSelectionEnabledProperty)
        {
            CancelAssistSelection();
            if (AssistSelectionEnabled)
            {
                FinishMaskStroke();
                CancelRectangleSelection();
            }
            RefreshToolCursor();
        }
        if (change.Property == FrameRevisionProperty) CancelAssistSelection();
        if (change.Property == MaskPaintingEnabledProperty && !MaskPaintingEnabled)
            FinishMaskStroke();
        if ((change.Property == IsWatermarkInteractiveProperty && !IsWatermarkInteractive) ||
            (change.Property == ShowWatermarkRectProperty && !ShowWatermarkRect))
            CancelRectangleSelection();
        if (change.Property == IsPanModeProperty || change.Property == MaskPaintingEnabledProperty)
        {
            if (IsPanMode) { FinishMaskStroke(); CancelAssistSelection(); }
            if (IsPanMode || MaskPaintingEnabled) CancelRectangleSelection();
            if (!MaskPaintingEnabled || IsPanMode) _brushCursorPoint = null;
            RefreshToolCursor();
            InvalidateVisual();
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        base.OnAttachedToVisualTree(e);
        _edgePanWindow = TopLevel.GetTopLevel(this) as Window;
        if (_edgePanWindow != null) _edgePanWindow.Deactivated += EdgePanWindowDeactivated;
        if (_paintedPixels is null || _maskOverlay is not null) return;
        CreateMaskOverlay();
        UpdateMaskOverlay(0, 0, _maskWidth, _maskHeight);
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        ArgumentNullException.ThrowIfNull(e);
        base.OnPointerPressed(e);
        StopEdgePan();
        StopKeyboardPan();

        var point = e.GetPosition(this);
        var properties = e.GetCurrentPoint(this).Properties;
        if (IsZoomEnabled && Source != null && (properties.IsRightButtonPressed || properties.IsMiddleButtonPressed ||
            (properties.IsLeftButtonPressed && (IsPanMode || _temporaryPan))))
        {
            CancelAssistSelection();
            _brushCursorPoint = null;
            _panStartPoint = point;
            _panStartOffset = _pan;
            e.Pointer.Capture(this);
            e.Handled = true;
            return;
        }

        if (IsPanMode || _temporaryPan) return;

        if (TryStartAssistSelection(e, point)) return;

        if (MaskPaintingEnabled && properties.IsLeftButtonPressed && Source is not null &&
            !string.IsNullOrWhiteSpace(MaskSourceKey) && _imageDestRect.Contains(point) && GetCurrentScale() > 0)
        {
            EnsureMaskStorage();
            _lastMaskPoint = ScreenToImage(point);
            _paintingMask = true;
            PaintMaskSegment(_lastMaskPoint, _lastMaskPoint);
            e.Pointer.Capture(this);
            e.Handled = true;
            return;
        }

        if (MaskPaintingEnabled) return;

        if (!ShowWatermarkRect || !IsWatermarkInteractive || !WatermarkRect.HasValue || _transformedWatermarkRect == null)
            return;

        _activeHandle = GetHandleAtPoint(point);

        if (_activeHandle != WatermarkHandle.None)
        {
            _dragStartPoint = point;
            _dragStartRect = _transformedWatermarkRect;
            e.Pointer.Capture(this);
            e.Handled = true;
        }
        else if (_imageDestRect.Contains(point))
        {
            _drawingSelection = true;
            _dragStartPoint = point;
            e.Pointer.Capture(this);
            e.Handled = true;
        }
    }

    private bool TryStartAssistSelection(PointerPressedEventArgs e, Point point)
    {
        if (!AssistSelectionEnabled) return false;
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed && Source is not null &&
            _imageDestRect.Contains(point) && GetCurrentScale() > 0)
        {
            AssistSelectionStarted?.Invoke(this, EventArgs.Empty);
            _assistStart = point;
            _assistEnd = point;
            e.Pointer.Capture(this);
            InvalidateVisual();
            e.Handled = true;
        }
        return true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        ArgumentNullException.ThrowIfNull(e);
        base.OnPointerMoved(e);

        var point = e.GetPosition(this);
        UpdateEdgePan(e, point);
        if (_assistStart.HasValue)
        {
            _assistEnd = new Point(Math.Clamp(point.X, _imageDestRect.Left, _imageDestRect.Right),
                Math.Clamp(point.Y, _imageDestRect.Top, _imageDestRect.Bottom));
            InvalidateVisual();
            e.Handled = true;
            return;
        }
        UpdateBrushCursor(point);
        if (_paintingMask)
        {
            var next = ScreenToImage(point);
            PaintMaskSegment(_lastMaskPoint, next);
            _lastMaskPoint = next;
            e.Handled = true;
            return;
        }
        if (TryHandlePanOrDrawing(e, point)) return;
        if (MaskPaintingEnabled || IsPanMode || _temporaryPan) return;
        if (!ShowWatermarkRect || !IsWatermarkInteractive || !WatermarkRect.HasValue || _transformedWatermarkRect == null)
            return;

        if (_dragStartPoint == null)
        {
            UpdateCursor(point);
        }
        else if (_dragStartPoint.HasValue && _dragStartRect.HasValue)
        {
            var delta = point - _dragStartPoint.Value;
            var newRect = _dragStartRect.Value;

            var videoBounds = _imageDestRect;

            switch (_activeHandle)
            {
                case WatermarkHandle.TopLeft:
                    newRect = new Rect(
                        Math.Max(videoBounds.X + EdgeThreshold, _dragStartRect.Value.X + delta.X),
                        Math.Max(videoBounds.Y + EdgeThreshold, _dragStartRect.Value.Y + delta.Y),
                        Math.Min(_dragStartRect.Value.Width - delta.X, videoBounds.Right - newRect.X - EdgeThreshold),
                        Math.Min(_dragStartRect.Value.Height - delta.Y, videoBounds.Bottom - newRect.Y - EdgeThreshold));
                    break;
                case WatermarkHandle.TopRight:
                    newRect = new Rect(
                        _dragStartRect.Value.X,
                        Math.Max(videoBounds.Y, _dragStartRect.Value.Y + delta.Y),
                        Math.Min(_dragStartRect.Value.Width + delta.X, videoBounds.Right - newRect.X - EdgeThreshold),
                        Math.Min(_dragStartRect.Value.Height - delta.Y, videoBounds.Bottom - newRect.Y - EdgeThreshold));
                    break;
                case WatermarkHandle.BottomLeft:
                    newRect = new Rect(
                        Math.Max(videoBounds.X, _dragStartRect.Value.X + delta.X),
                        _dragStartRect.Value.Y,
                        Math.Min(_dragStartRect.Value.Width - delta.X, videoBounds.Right - newRect.X - EdgeThreshold),
                        Math.Min(_dragStartRect.Value.Height + delta.Y, videoBounds.Bottom - newRect.Y - EdgeThreshold));
                    break;
                case WatermarkHandle.BottomRight:
                    newRect = new Rect(
                        _dragStartRect.Value.X,
                        _dragStartRect.Value.Y,
                        Math.Min(_dragStartRect.Value.Width + delta.X, videoBounds.Right - newRect.X - EdgeThreshold),
                        Math.Min(_dragStartRect.Value.Height + delta.Y, videoBounds.Bottom - newRect.Y - EdgeThreshold));
                    break;
                case WatermarkHandle.Top:
                    newRect = new Rect(
                        _dragStartRect.Value.X,
                        Math.Max(videoBounds.Y, _dragStartRect.Value.Y + delta.Y),
                        _dragStartRect.Value.Width,
                        Math.Min(_dragStartRect.Value.Height - delta.Y, videoBounds.Bottom - newRect.Y - EdgeThreshold));
                    break;
                case WatermarkHandle.Bottom:
                    newRect = new Rect(
                        _dragStartRect.Value.X,
                        _dragStartRect.Value.Y,
                        _dragStartRect.Value.Width,
                        Math.Min(_dragStartRect.Value.Height + delta.Y, videoBounds.Bottom - newRect.Y - EdgeThreshold));
                    break;
                case WatermarkHandle.Left:
                    newRect = new Rect(
                        Math.Max(videoBounds.X, _dragStartRect.Value.X + delta.X),
                        _dragStartRect.Value.Y,
                        Math.Min(_dragStartRect.Value.Width - delta.X, videoBounds.Right - newRect.X - EdgeThreshold),
                        _dragStartRect.Value.Height);
                    break;
                case WatermarkHandle.Right:
                    newRect = new Rect(
                        _dragStartRect.Value.X,
                        _dragStartRect.Value.Y,
                        Math.Min(_dragStartRect.Value.Width + delta.X, videoBounds.Right - newRect.X - EdgeThreshold),
                        _dragStartRect.Value.Height);
                    break;
                case WatermarkHandle.Center:
                    var maxX = videoBounds.Right - newRect.Width - EdgeThreshold;
                    var maxY = videoBounds.Bottom - newRect.Height - EdgeThreshold;
                    newRect = new Rect(
                        Math.Max(videoBounds.X + EdgeThreshold, Math.Min(maxX, _dragStartRect.Value.X + delta.X)),
                        Math.Max(videoBounds.Y + EdgeThreshold, Math.Min(maxY, _dragStartRect.Value.Y + delta.Y)),
                        newRect.Width,
                        newRect.Height);
                    break;
            }

            _transformedWatermarkRect = ClampMinimumSize(newRect);

            var scale = GetCurrentScale();
            if (scale > 0)
            {
                var videoRect = new Rect(
                    (_transformedWatermarkRect.Value.X - _imageDestRect.X) / scale,
                    (_transformedWatermarkRect.Value.Y - _imageDestRect.Y) / scale,
                    _transformedWatermarkRect.Value.Width / scale,
                    _transformedWatermarkRect.Value.Height / scale);

                _pendingWatermarkRect = videoRect;
            }

            InvalidateVisual();
            e.Handled = true;
        }
    }

    private void UpdateBrushCursor(Point point)
    {
        if (!MaskPaintingEnabled || IsPanMode || _temporaryPan || _panStartPoint != null) return;
        _brushCursorPoint = _imageDestRect.Contains(point) ? point : null;
        InvalidateVisual();
    }

    private Rect ClampMinimumSize(Rect rectangle)
    {
        var minimumSize = Math.Max(1, GetCurrentScale());
        if (rectangle.Width < minimumSize)
        {
            rectangle = _activeHandle is WatermarkHandle.Left or WatermarkHandle.TopLeft or WatermarkHandle.BottomLeft
                ? new Rect(rectangle.Right - minimumSize, rectangle.Y, minimumSize, rectangle.Height)
                : new Rect(rectangle.X, rectangle.Y, minimumSize, rectangle.Height);
        }

        if (rectangle.Height < minimumSize)
        {
            rectangle = _activeHandle is WatermarkHandle.Top or WatermarkHandle.TopLeft or WatermarkHandle.TopRight
                ? new Rect(rectangle.X, rectangle.Bottom - minimumSize, rectangle.Width, minimumSize)
                : new Rect(rectangle.X, rectangle.Y, rectangle.Width, minimumSize);
        }

        return rectangle;
    }

    private void UpdateCursor(Point point)
    {
        Cursor = GetHandleAtPoint(point) switch
        {
            WatermarkHandle.TopLeft => new Cursor(StandardCursorType.TopLeftCorner),
            WatermarkHandle.TopRight => new Cursor(StandardCursorType.TopRightCorner),
            WatermarkHandle.BottomLeft => new Cursor(StandardCursorType.BottomLeftCorner),
            WatermarkHandle.BottomRight => new Cursor(StandardCursorType.BottomRightCorner),
            WatermarkHandle.Top => new Cursor(StandardCursorType.TopSide),
            WatermarkHandle.Bottom => new Cursor(StandardCursorType.BottomSide),
            WatermarkHandle.Left => new Cursor(StandardCursorType.LeftSide),
            WatermarkHandle.Right => new Cursor(StandardCursorType.RightSide),
            WatermarkHandle.Center => new Cursor(StandardCursorType.SizeAll),
            _ => Cursor.Default
        };
    }

    private void RefreshToolCursor() => Cursor = IsPanMode || _temporaryPan
        ? new Cursor(StandardCursorType.Hand)
        : MaskPaintingEnabled || AssistSelectionEnabled ? new Cursor(StandardCursorType.Cross) : Cursor.Default;

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        StopEdgePan();
        StopKeyboardPan();
        if (_brushCursorPoint == null) return;
        _brushCursorPoint = null;
        InvalidateVisual();
    }

    private bool TryHandlePanOrDrawing(PointerEventArgs e, Point point)
    {
        if (_panStartPoint is { } panStart)
        {
            _pan = _panStartOffset + (point - panStart);
            ClampPan();
            InvalidateVisual();
            e.Handled = true;
            return true;
        }

        if (!_drawingSelection || _dragStartPoint is not { } drawingStart) return false;
        var x = Math.Clamp(point.X, _imageDestRect.Left, _imageDestRect.Right);
        var y = Math.Clamp(point.Y, _imageDestRect.Top, _imageDestRect.Bottom);
        var selection = new Rect(Math.Min(drawingStart.X, x), Math.Min(drawingStart.Y, y),
            Math.Abs(x - drawingStart.X), Math.Abs(y - drawingStart.Y));
        var scale = GetCurrentScale();
        if (selection.Width >= Math.Max(1, scale) && selection.Height >= Math.Max(1, scale))
        {
            _transformedWatermarkRect = selection;
            _pendingWatermarkRect = new Rect((selection.X - _imageDestRect.X) / scale,
                (selection.Y - _imageDestRect.Y) / scale, selection.Width / scale, selection.Height / scale);
            InvalidateVisual();
        }

        e.Handled = true;
        return true;
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        Rect? assisted = null;
        if (e.InitialPressMouseButton == MouseButton.Left && AssistSelectionEnabled &&
            _assistStart is { } start && _assistEnd is { } end && Source is { } source)
        {
            var release = e.GetPosition(this);
            end = new Point(Math.Clamp(release.X, _imageDestRect.Left, _imageDestRect.Right),
                Math.Clamp(release.Y, _imageDestRect.Top, _imageDestRect.Bottom));
            var scale = GetCurrentScale();
            if (scale > 0)
            {
                var size = ImagePixelSize(source);
                var x1 = Math.Clamp((Math.Min(start.X, end.X) - _imageDestRect.X) / scale, 0, size.Width);
                var y1 = Math.Clamp((Math.Min(start.Y, end.Y) - _imageDestRect.Y) / scale, 0, size.Height);
                var x2 = Math.Clamp((Math.Max(start.X, end.X) - _imageDestRect.X) / scale, 0, size.Width);
                var y2 = Math.Clamp((Math.Max(start.Y, end.Y) - _imageDestRect.Y) / scale, 0, size.Height);
                if (x2 - x1 >= 2 && y2 - y1 >= 2) assisted = new Rect(x1, y1, x2 - x1, y2 - y1);
            }
        }
        CancelAssistSelection();
        FinishMaskStroke();
        FinishRectangleSelection(commit: true);
        _dragStartPoint = null;
        _dragStartRect = null;
        _panStartPoint = null;
        _drawingSelection = false;
        _activeHandle = WatermarkHandle.None;
        e.Pointer.Capture(null);
        if (assisted is { } selection) AssistSelectionCompleted?.Invoke(this, selection);
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        CancelAssistSelection();
        FinishMaskStroke();
        FinishRectangleSelection(commit: true);
        _drawingSelection = false;
        _dragStartPoint = null;
        _dragStartRect = null;
        _panStartPoint = null;
        _activeHandle = WatermarkHandle.None;
    }

    private void FinishMaskStroke()
    {
        if (!_paintingMask) return;
        _paintingMask = false;
        PaintedMaskChanged?.Invoke(this, EventArgs.Empty);
    }

    private void FinishRectangleSelection(bool commit)
    {
        if (_pendingWatermarkRect is not { } selection) return;
        _pendingWatermarkRect = null;
        if (commit && ShowWatermarkRect && IsWatermarkInteractive && Source is { } source &&
            NormalizeRectangle(selection, ImagePixelSize(source)) is { } validSelection)
            WatermarkRect = validSelection;
        InvalidateVisual();
    }

    private static Rect? NormalizeRectangle(Rect selection, Size frameSize)
    {
        var width = (int)frameSize.Width;
        var height = (int)frameSize.Height;
        if (width < 3 || height < 3) return null;
        var left = Math.Clamp((int)Math.Round(selection.Left), 1, width - 2);
        var top = Math.Clamp((int)Math.Round(selection.Top), 1, height - 2);
        var right = Math.Clamp((int)Math.Round(selection.Right), left + 1, width - 1);
        var bottom = Math.Clamp((int)Math.Round(selection.Bottom), top + 1, height - 1);
        return new Rect(left, top, right - left, bottom - top);
    }

    private void CancelRectangleSelection()
    {
        FinishRectangleSelection(commit: false);
        _dragStartPoint = null;
        _dragStartRect = null;
        _drawingSelection = false;
        _activeHandle = WatermarkHandle.None;
    }

    private void CancelAssistSelection()
    {
        if (_assistStart == null && _assistEnd == null) return;
        _assistStart = null;
        _assistEnd = null;
        InvalidateVisual();
    }

    private void EdgePanWindowDeactivated(object? sender, EventArgs e)
    {
        StopEdgePan();
        StopKeyboardPan();
    }

    private void UpdateEdgePan(PointerEventArgs e, Point point)
    {
        var properties = e.GetCurrentPoint(this).Properties;
        if (!IsZoomEnabled || Source == null || ZoomFactor <= 1 || IsPanMode || _temporaryPan || _keyboardPanDirections != 0 ||
            properties.IsLeftButtonPressed || properties.IsMiddleButtonPressed || properties.IsRightButtonPressed ||
            !new Rect(Bounds.Size).Contains(point))
        {
            StopEdgePan();
            return;
        }

        var x = EdgePanComponent(point.X, Bounds.Width);
        var y = EdgePanComponent(point.Y, Bounds.Height);
        if (x == 0 && y == 0)
        {
            StopEdgePan();
            return;
        }
        if (Math.Sign(x) != Math.Sign(_edgePanVelocity.X) || Math.Sign(y) != Math.Sign(_edgePanVelocity.Y))
            _edgePanEntered = Stopwatch.GetTimestamp();
        _edgePanVelocity = new Vector(x, y);
        if (!_edgePanTimer.IsEnabled) _edgePanTimer.Start();
    }

    private static double EdgePanComponent(double position, double length)
    {
        var width = Math.Min(64, length * 0.12);
        if (width <= 0) return 0;
        if (position < width) return 4 * Math.Pow((width - position) / width, 2);
        if (position > length - width) return -4 * Math.Pow((position - (length - width)) / width, 2);
        return 0;
    }

    private void EdgePanTick(object? sender, EventArgs e)
    {
        if (Stopwatch.GetElapsedTime(_edgePanEntered) < TimeSpan.FromMilliseconds(250)) return;
        if (Source == null || !IsZoomEnabled || ZoomFactor <= 1 || _edgePanVelocity == default)
        {
            StopEdgePan();
            return;
        }
        var previous = _pan;
        _pan += _edgePanVelocity;
        ClampPan();
        if (_pan == previous) StopEdgePan();
        else
        {
            var delta = _pan - previous;
            _imageDestRect = new Rect(_imageDestRect.X + delta.X, _imageDestRect.Y + delta.Y,
                _imageDestRect.Width, _imageDestRect.Height);
            InvalidateVisual();
        }
    }

    private void StopEdgePan()
    {
        _edgePanTimer.Stop();
        _edgePanVelocity = default;
        _edgePanEntered = 0;
    }

    private void KeyboardPanTick(object? sender, EventArgs e)
    {
        if (!IsZoomEnabled || Source == null || ZoomFactor <= 1 || _keyboardPanDirections == 0 ||
            _paintingMask || _assistStart != null || _dragStartPoint != null || _panStartPoint != null)
        {
            StopKeyboardPan();
            return;
        }
        var x = ((_keyboardPanDirections & 2) != 0 ? 1 : 0) - ((_keyboardPanDirections & 8) != 0 ? 1 : 0);
        var y = ((_keyboardPanDirections & 1) != 0 ? 1 : 0) - ((_keyboardPanDirections & 4) != 0 ? 1 : 0);
        if (x == 0 && y == 0) return;
        var speed = x != 0 && y != 0 ? 3.5355339059 : 5;
        var previous = _pan;
        _pan += new Vector(x * speed, y * speed);
        ClampPan();
        var delta = _pan - previous;
        if (delta == default) return;
        _imageDestRect = new Rect(_imageDestRect.X + delta.X, _imageDestRect.Y + delta.Y,
            _imageDestRect.Width, _imageDestRect.Height);
        InvalidateVisual();
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        if (!IsZoomEnabled || Source == null || e.Delta.Y == 0) return;
        CancelAssistSelection();
        ZoomAt(e.Delta.Y > 0 ? 1.25 : 0.8, e.GetPosition(this));
        e.Handled = true;
    }

    public void ChangeZoom(double multiplier) => ZoomAt(multiplier, new Point(Bounds.Width / 2, Bounds.Height / 2));

    public void ResetZoom()
    {
        StopEdgePan();
        StopKeyboardPan();
        ZoomFactor = 1;
        _pan = default;
        InvalidateVisual();
    }

    private void ZoomAt(double multiplier, Point anchor)
    {
        if (Source == null) return;
        var oldScale = GetCurrentScale();
        var nextZoom = Math.Clamp(ZoomFactor * multiplier, 1, 24);
        if (oldScale <= 0 || Math.Abs(nextZoom - ZoomFactor) < 0.0001) return;
        var imagePoint = new Point((anchor.X - _imageDestRect.X) / oldScale,
            (anchor.Y - _imageDestRect.Y) / oldScale);
        ZoomFactor = nextZoom;
        var nextScale = GetCurrentScale();
        var size = ImagePixelSize(Source);
        var centeredX = (Bounds.Width - size.Width * nextScale) / 2;
        var centeredY = (Bounds.Height - size.Height * nextScale) / 2;
        _pan = new Vector(anchor.X - imagePoint.X * nextScale - centeredX,
            anchor.Y - imagePoint.Y * nextScale - centeredY);
        ClampPan();
        InvalidateVisual();
    }

    private void ClampPan()
    {
        if (Source == null) return;
        var scale = GetCurrentScale();
        var size = ImagePixelSize(Source);
        var maxX = Math.Max(0, (size.Width * scale - Bounds.Width) / 2);
        var maxY = Math.Max(0, (size.Height * scale - Bounds.Height) / 2);
        _pan = new Vector(Math.Clamp(_pan.X, -maxX, maxX), Math.Clamp(_pan.Y, -maxY, maxY));
    }

    private Rect _imageDestRect;

    public override void Render(DrawingContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        base.Render(context);

        var bounds = new Rect(0, 0, Bounds.Width, Bounds.Height);
        var tBrush = new SolidColorBrush(Color.FromArgb(128, 0, 0, 0));
        if (Source != null)
        {
            var sourceSize = ImagePixelSize(Source);
            ClampPan();
            var scale = CalculateScale(bounds.Size, sourceSize) * ZoomFactor;
            var scaledSize = sourceSize * scale;
            _imageDestRect = new Rect(
                (bounds.Width - scaledSize.Width) / 2 + _pan.X,
                (bounds.Height - scaledSize.Height) / 2 + _pan.Y,
                scaledSize.Width,
                scaledSize.Height);

            context.DrawImage(Source, new Rect(Source.Size), _imageDestRect);

            if (_maskOverlay is not null && _paintedCount > 0)
                context.DrawImage(_maskOverlay, new Rect(sourceSize), _imageDestRect);

            if (_assistStart is { } start && _assistEnd is { } end)
            {
                var region = new Rect(Math.Min(start.X, end.X), Math.Min(start.Y, end.Y),
                    Math.Abs(end.X - start.X), Math.Abs(end.Y - start.Y));
                context.DrawRectangle(null, new Pen(Brushes.Black, 3, dashStyle: DashStyle.Dash), region);
                context.DrawRectangle(null, new Pen(Brushes.White, 1, dashStyle: DashStyle.Dash), region);
            }

            if (ShowWatermarkRect && (_pendingWatermarkRect ?? WatermarkRect) is { } watermarkRect)
            {
                var scale2 = GetCurrentScale();
                _transformedWatermarkRect = new Rect(
                    _imageDestRect.X + watermarkRect.X * scale2,
                    _imageDestRect.Y + watermarkRect.Y * scale2,
                    watermarkRect.Width * scale2,
                    watermarkRect.Height * scale2);

                var pen = new Pen(WatermarkBrush, WatermarkThickness, dashStyle: DashStyle.Dash);
                context.DrawRectangle(null, pen, _transformedWatermarkRect.Value);

                if (IsWatermarkInteractive)
                {
                    DrawResizeHandles(context, _transformedWatermarkRect.Value);
                }
            }

            if (_brushCursorPoint is { } cursor && MaskPaintingEnabled && !IsPanMode && !_temporaryPan && _panStartPoint == null)
            {
                var diameter = (double.IsFinite(MaskBrushSize) ? Math.Clamp(MaskBrushSize, 1, 200) : 12) * scale;
                var ring = new Rect(cursor.X - diameter / 2, cursor.Y - diameter / 2, diameter, diameter);
                context.DrawEllipse(null, new Pen(Brushes.Black, 3), ring);
                context.DrawEllipse(null, new Pen(Brushes.White, 1), ring);
            }
        }
    }

    private void DrawResizeHandles(DrawingContext context, Rect rect)
    {
        var handleBrush = WatermarkBrush;
        var handlePen = new Pen(Brushes.White, 1);

        DrawHandle(context, new Rect(rect.X - HandleSize / 2, rect.Y - HandleSize / 2, HandleSize, HandleSize),
            handleBrush, handlePen);
        DrawHandle(context, new Rect(rect.Right - HandleSize / 2, rect.Y - HandleSize / 2, HandleSize, HandleSize),
            handleBrush, handlePen);
        DrawHandle(context, new Rect(rect.X - HandleSize / 2, rect.Bottom - HandleSize / 2, HandleSize, HandleSize),
            handleBrush, handlePen);
        DrawHandle(context, new Rect(rect.Right - HandleSize / 2, rect.Bottom - HandleSize / 2, HandleSize, HandleSize),
            handleBrush, handlePen);

        DrawHandle(context,
            new Rect(rect.X + rect.Width / 2 - HandleSize / 2, rect.Y - HandleSize / 2, HandleSize, HandleSize),
            handleBrush, handlePen);
        DrawHandle(context,
            new Rect(rect.X + rect.Width / 2 - HandleSize / 2, rect.Bottom - HandleSize / 2, HandleSize, HandleSize),
            handleBrush, handlePen);
        DrawHandle(context,
            new Rect(rect.X - HandleSize / 2, rect.Y + rect.Height / 2 - HandleSize / 2, HandleSize, HandleSize),
            handleBrush, handlePen);
        DrawHandle(context,
            new Rect(rect.Right - HandleSize / 2, rect.Y + rect.Height / 2 - HandleSize / 2, HandleSize, HandleSize),
            handleBrush, handlePen);
    }

    private static void DrawHandle(DrawingContext context, Rect rect, IBrush brush, Pen pen)
    {
        var shrinkAmount = 2;
        var smallerRect = new Rect(
            rect.X + shrinkAmount,
            rect.Y + shrinkAmount,
            rect.Width - 2 * shrinkAmount,
            rect.Height - 2 * shrinkAmount);

        context.DrawRectangle(brush, pen, smallerRect);
    }

    private WatermarkHandle GetHandleAtPoint(Point point)
    {
        if (_transformedWatermarkRect == null)
            return WatermarkHandle.None;

        var rect = _transformedWatermarkRect.Value;

        if (new Rect(rect.X - HandleSize, rect.Y - HandleSize, HandleSize * 2, HandleSize * 2).Contains(point))
            return WatermarkHandle.TopLeft;
        if (new Rect(rect.Right - HandleSize, rect.Y - HandleSize, HandleSize * 2, HandleSize * 2).Contains(point))
            return WatermarkHandle.TopRight;
        if (new Rect(rect.X - HandleSize, rect.Bottom - HandleSize, HandleSize * 2, HandleSize * 2).Contains(point))
            return WatermarkHandle.BottomLeft;
        if (new Rect(rect.Right - HandleSize, rect.Bottom - HandleSize, HandleSize * 2, HandleSize * 2).Contains(point))
            return WatermarkHandle.BottomRight;

        if (new Rect(rect.X + rect.Width / 2 - HandleSize, rect.Y - HandleSize, HandleSize * 2, HandleSize * 2)
            .Contains(point))
            return WatermarkHandle.Top;
        if (new Rect(rect.X + rect.Width / 2 - HandleSize, rect.Bottom - HandleSize, HandleSize * 2, HandleSize * 2)
            .Contains(point))
            return WatermarkHandle.Bottom;
        if (new Rect(rect.X - HandleSize, rect.Y + rect.Height / 2 - HandleSize, HandleSize * 2, HandleSize * 2)
            .Contains(point))
            return WatermarkHandle.Left;
        if (new Rect(rect.Right - HandleSize, rect.Y + rect.Height / 2 - HandleSize, HandleSize * 2, HandleSize * 2)
            .Contains(point))
            return WatermarkHandle.Right;

        if (rect.Contains(point))
            return WatermarkHandle.Center;

        return WatermarkHandle.None;
    }

    private Point ScreenToImage(Point point)
    {
        var scale = GetCurrentScale();
        if (scale <= 0 || _maskWidth <= 0 || _maskHeight <= 0) return default;
        return new Point(
            Math.Clamp((point.X - _imageDestRect.X) / scale, 0, _maskWidth - 0.001),
            Math.Clamp((point.Y - _imageDestRect.Y) / scale, 0, _maskHeight - 0.001));
    }

    private void EnsureMaskStorage()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_paintedPixels is not null) return;
        if (Source is null) throw new InvalidOperationException("A video frame is required.");
        var size = ImagePixelSize(Source);
        _maskWidth = checked((int)Math.Round(size.Width));
        _maskHeight = checked((int)Math.Round(size.Height));
        if (_maskWidth <= 0 || _maskHeight <= 0) throw new InvalidOperationException("Invalid video dimensions.");
        _paintedPixels = new byte[checked(_maskWidth * _maskHeight)];
        CreateMaskOverlay();
        // A new native bitmap is not guaranteed to contain zeroed memory.
        UpdateMaskOverlay(0, 0, _maskWidth, _maskHeight);
    }

    private void CreateMaskOverlay() =>
        _maskOverlay = new WriteableBitmap(new PixelSize(_maskWidth, _maskHeight), new Vector(96, 96),
            PixelFormat.Bgra8888, AlphaFormat.Premul);

    private void PaintMaskSegment(Point start, Point end)
    {
        if (_paintedPixels is null) return;
        var length = Math.Sqrt(Math.Pow(end.X - start.X, 2) + Math.Pow(end.Y - start.Y, 2));
        var segments = Math.Max(1, (int)Math.Ceiling(length / 32));
        for (var i = 0; i < segments; i++)
        {
            var first = (double)i / segments;
            var last = (double)(i + 1) / segments;
            PaintMaskSegmentPart(new Point(start.X + (end.X - start.X) * first, start.Y + (end.Y - start.Y) * first),
                new Point(start.X + (end.X - start.X) * last, start.Y + (end.Y - start.Y) * last));
        }
        InvalidateVisual();
    }

    private void PaintMaskSegmentPart(Point start, Point end)
    {
        if (_paintedPixels is null) return;
        var size = double.IsFinite(MaskBrushSize) ? Math.Clamp(MaskBrushSize, 1, 200) : 12;
        var radius = Math.Max(0.75, size / 2);
        var left = Math.Max(0, (int)Math.Floor(Math.Min(start.X, end.X) - radius));
        var top = Math.Max(0, (int)Math.Floor(Math.Min(start.Y, end.Y) - radius));
        var right = Math.Min(_maskWidth, (int)Math.Ceiling(Math.Max(start.X, end.X) + radius));
        var bottom = Math.Min(_maskHeight, (int)Math.Ceiling(Math.Max(start.Y, end.Y) + radius));
        var dx = end.X - start.X;
        var dy = end.Y - start.Y;
        var lengthSquared = dx * dx + dy * dy;
        var value = MaskEraseEnabled ? (byte)0 : (byte)255;
        for (var y = top; y < bottom; y++)
            for (var x = left; x < right; x++)
            {
                // Measure distance to the whole stroke, not just the reported pointer samples.
                var fraction = lengthSquared <= 0 ? 0 : Math.Clamp(
                    ((x + 0.5 - start.X) * dx + (y + 0.5 - start.Y) * dy) / lengthSquared, 0, 1);
                var px = start.X + fraction * dx - (x + 0.5);
                var py = start.Y + fraction * dy - (y + 0.5);
                if (px * px + py * py > radius * radius) continue;
                var index = y * _maskWidth + x;
                var previous = _paintedPixels[index];
                if (previous == value) continue;
                _paintedPixels[index] = value;
                _paintedCount += value == 0 ? -1 : 1;
            }
        UpdateMaskOverlay(left, top, right, bottom);
    }

    private void UpdateMaskOverlay(int left, int top, int right, int bottom)
    {
        if (_paintedPixels is null || _maskOverlay is null || right <= left || bottom <= top) return;
        var row = new byte[checked((right - left) * 4)];
        using var buffer = _maskOverlay.Lock();
        for (var y = top; y < bottom; y++)
        {
            for (var x = left; x < right; x++)
            {
                var ink = _paintedPixels[y * _maskWidth + x] != 0;
                var offset = (x - left) * 4;
                row[offset] = 0;
                row[offset + 1] = 0;
                row[offset + 2] = ink ? (byte)128 : (byte)0;
                row[offset + 3] = ink ? (byte)128 : (byte)0;
            }
            Marshal.Copy(row, 0, IntPtr.Add(buffer.Address, y * buffer.RowBytes + left * 4), row.Length);
        }
    }

    private double GetCurrentScale()
    {
        if (Source == null)
            return 0;

        var sourceSize = ImagePixelSize(Source);
        var bounds = new Size(Bounds.Width, Bounds.Height);
        return CalculateScale(bounds, sourceSize) * ZoomFactor;
    }

    private static double CalculateScale(Size bounds, Size source)
    {
        if (source.Width <= 0 || source.Height <= 0)
            return 1;

        double scaleX = bounds.Width / source.Width;
        double scaleY = bounds.Height / source.Height;
        return Math.Min(scaleX, scaleY);
    }

    private static Size ImagePixelSize(IImage image) => image is Bitmap bitmap
        ? new Size(bitmap.PixelSize.Width, bitmap.PixelSize.Height)
        : image.Size;
}
