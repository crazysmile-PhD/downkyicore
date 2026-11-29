namespace DownKyi.Core.Danmaku2Ass;

public abstract class Display
{
    public Config Config { get; protected set; } = null!;
    public Danmaku Danmaku { get; protected set; } = null!;
    public int LineIndex { get; protected set; }

    public int FontSize { get; protected set; }
    public bool IsScaled { get; protected set; }
    public int MaxLength { get; protected set; }
    public int Width { get; protected set; }
    public int Height { get; protected set; }

    public Tuple<int, int> Horizontal { get; protected set; } = null!;
    public Tuple<int, int> Vertical { get; protected set; } = null!;

    public int Duration { get; protected set; }
    public int Leave { get; protected set; }

    protected Display()
    {
    }

    protected Display(Config config, Danmaku danmaku)
    {
        Config = config;
        Danmaku = danmaku;
        LineIndex = 0;

        IsScaled = SetIsScaled();
        FontSize = SetFontSize();
        MaxLength = SetMaxLength();
        Width = SetWidth();
        Height = SetHeight();

    }

    protected void InitializeLayout()
    {
        Horizontal = SetHorizontal();
        Vertical = SetVertical();
        Duration = SetDuration();
        Leave = SetLeave();
    }

    public static Display Factory(Config config, Danmaku danmaku)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(danmaku);

        ArgumentNullException.ThrowIfNull(danmaku.Style);
        return danmaku.Style switch
        {
            "scroll" => new ScrollDisplay(config, danmaku),
            "top" => new TopDisplay(config, danmaku),
            "bottom" => new BottomDisplay(config, danmaku),
            _ => throw new KeyNotFoundException()
        };
    }

    protected int SetFontSize()
    {
        return DanmakuAssFormatting.IntCeiling(Config.BaseFontSize * Danmaku.SizeRatio);
    }

    protected bool SetIsScaled()
    {
        return !Math.Round(Danmaku.SizeRatio, 2).Equals(1.0);
    }

    protected int SetMaxLength()
    {
        var lines = Danmaku.Content.Split('\n');

        return lines.Select(DanmakuAssFormatting.DisplayLength).Prepend(0).Max();
    }

    protected int SetWidth()
    {
        float charCount = MaxLength;
        return DanmakuAssFormatting.IntCeiling(FontSize * charCount);
    }

    protected int SetHeight()
    {
        var lineCount = Danmaku.Content.Split('\n').Length;
        return lineCount * FontSize;
    }

    protected virtual Tuple<int, int> SetHorizontal()
    {
        var x = (int)Math.Floor(Config.ScreenWidth / 2.0);
        return Tuple.Create(x, x);
    }

    protected virtual Tuple<int, int> SetVertical()
    {
        var y = (int)Math.Floor(Config.ScreenHeight / 2.0);
        return Tuple.Create(y, y);
    }

    protected virtual int SetDuration()
    {
        var baseDuration = 3 + Config.TuneDuration;
        if (baseDuration <= 0)
        {
            baseDuration = 0;
        }

        float charCount = MaxLength / 2;

        int value;
        if (charCount < 6)
        {
            value = baseDuration + 1;
        }
        else if (charCount < 12)
        {
            value = baseDuration + 2;
        }
        else
        {
            value = baseDuration + 3;
        }

        return value;
    }

    protected virtual int SetLeave()
    {
        return (int)(Danmaku.Start + Duration);
    }

    public void Relayout(int lineIndex)
    {
        LineIndex = lineIndex;
        Horizontal = SetHorizontal();
        Vertical = SetVertical();
    }
}

public class TopDisplay : Display
{
    public TopDisplay(Config config, Danmaku danmaku) : base(config, danmaku)
    {
        InitializeLayout();
    }

    protected override Tuple<int, int> SetVertical()
    {
        var y = LineIndex * Config.BaseFontSize;
        return Tuple.Create(y, y);
    }
}

public class BottomDisplay : Display
{
    public BottomDisplay(Config config, Danmaku danmaku) : base(config, danmaku)
    {
        InitializeLayout();
    }

    protected override Tuple<int, int> SetVertical()
    {
        var y = Config.ScreenHeight - (LineIndex * Config.BaseFontSize) - Height;
        y -= Config.BottomMargin;
        return Tuple.Create(y, y);
    }
}

public class ScrollDisplay : Display
{
    public int Distance { get; private set; }
    public int Speed { get; private set; }

    public ScrollDisplay(Config config, Danmaku danmaku) : base(config, danmaku)
    {
        Horizontal = SetHorizontal();
        Vertical = SetVertical();

        Distance = SetDistance();
        Speed = SetSpeed();

        Duration = SetDuration();
        Leave = SetLeave();
    }

    protected override Tuple<int, int> SetHorizontal()
    {
        var x1 = Config.ScreenWidth + (int)Math.Floor(Width / 2.0);
        var x2 = 0 - (int)Math.Floor(Width / 2.0);
        return Tuple.Create(x1, x2);
    }

    protected override Tuple<int, int> SetVertical()
    {
        var baseFontSize = Config.BaseFontSize;

        var y = (LineIndex + 1) * baseFontSize;

        if (y < FontSize)
        {
            y = FontSize;
        }

        return Tuple.Create(y, y);
    }

    protected int SetDistance()
    {
        var x = Horizontal;
        return x.Item1 - x.Item2;
    }

    protected int SetSpeed()
    {
        var baseDuration = 12 + Config.TuneDuration;
        if (baseDuration <= 0)
        {
            baseDuration = 1;
        }

        return DanmakuAssFormatting.IntCeiling(Config.ScreenWidth / baseDuration);
    }

    public int SyncDuration()
    {
        return Distance / Speed;
    }

    public int AsyncDuration()
    {
        var baseDuration = 6 + Config.TuneDuration;
        if (baseDuration <= 0)
        {
            baseDuration = 0;
        }

        float charCount = MaxLength / 2;

        int value;
        if (charCount < 6)
        {
            value = (int)(baseDuration + charCount);
        }
        else if (charCount < 12)
        {
            value = baseDuration + (int)(charCount / 2);
        }
        else if (charCount < 24)
        {
            value = baseDuration + (int)(charCount / 3);
        }
        else
        {
            value = baseDuration + 10;
        }

        return value;
    }

    protected override int SetDuration()
    {
        return Config.LayoutAlgorithm switch
        {
            "sync" => SyncDuration(),
            "async" => AsyncDuration(),
            _ => 0
        };
    }

    protected override int SetLeave()
    {
        var duration = Width / Speed;
        return (int)(Danmaku.Start + duration);
    }
}
