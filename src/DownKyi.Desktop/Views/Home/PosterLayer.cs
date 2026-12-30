using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Media;

namespace DownKyi.Views.Home;

internal sealed class PosterLayer : Control
{
    public static readonly StyledProperty<IBrush?> FillProperty = Shape.FillProperty.AddOwner<PosterLayer>();

    static PosterLayer()
    {
        AffectsRender<PosterLayer>(FillProperty);
    }

    public IBrush? Fill
    {
        get => GetValue(FillProperty);
        set => SetValue(FillProperty, value);
    }

    internal StreamGeometry? Data
    {
        get;
        set
        {
            field = value;
            InvalidateVisual();
        }
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        if (Data is { } path) context.DrawGeometry(Fill, null, path);
    }
}
