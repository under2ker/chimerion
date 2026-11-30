using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using Dnex.Services;

namespace Dnex.Controls;

/// <summary>Что показывает облачко: этап работы или итог.</summary>
public sealed record CloudContent(string Title, string? Short = null, string? Detail = null, int Done = 0, int Total = 0,
    double? Fraction = null, LoadResult? Result = null, string? ActionText = null)
{
    /// <summary>Измеримый ход работы: «8 из 24» или «42%». Без него счетчик и полоса не показываются.</summary>
    public string? Counter => Total > 0 ? $"{Math.Clamp(Done, 0, Total)} из {Total}"
        : Fraction is { } f ? $"{(int)Math.Round(Math.Clamp(f, 0, 1) * 100)}%" : null;

    /// <summary>Доля для полосы 0..1, если ход измерим.</summary>
    public double? Share => Total > 0 ? Math.Clamp((double)Done / Total, 0, 1) : Fraction is { } f ? Math.Clamp(f, 0, 1) : null;
}

/// <summary>
/// Облачко загрузки и прогресса по ТЗ «Материалы\Анимация загрузки и прогресса»: фирменный знак из трех полос
/// с движением («Волна», «Импульс», «Блик») и строка статуса. Вид выбирается в настройках: «Основная», «Компактная»,
/// «С пояснением», «С прогрессом». Цвета берутся из темы (DynamicResource): фон, рамка, текст, акцент и полосы логотипа
/// следуют за цветами, выбранными в программе. Плашка не перехватывает щелчки и не берет фокус.
/// </summary>
public sealed class StatusCloud : Border
{
    public const string Main = "main", Compact = "compact", Detailed = "detailed", Progress = "progress";
    public const string Wave = "wave", Pulse = "pulse", Shine = "shine";
    public static readonly string[] Looks = { Main, Compact, Detailed, Progress };
    public static readonly string[] Motions = { Wave, Pulse, Shine };

    private readonly Grid _markHost = new() { VerticalAlignment = VerticalAlignment.Center };
    private readonly Canvas _mark = new();
    private readonly Path[] _stripes = new Path[3];
    private readonly Path[] _glints = new Path[3];
    private readonly TranslateTransform[] _shift = { new(), new(), new() };
    private readonly LinearGradientBrush _glint;
    private readonly TranslateTransform _glintMove = new();
    private readonly ContentControl _copy = new() { Focusable = false, IsTabStop = false, VerticalAlignment = VerticalAlignment.Center };
    private readonly StackPanel _row = new() { Orientation = Orientation.Horizontal };
    private readonly ScaleTransform _pop = new(1, 1);
    private Border? _fill;
    private double _shownShare;
    private string _look = Main, _motion = Wave;
    private bool _running;
    private double _markSize;

    public CloudContent? Content { get; private set; }
    /// <summary>Нажата кнопка действия («Отменить») или крестик «Скрыть» у сообщения с отменой.</summary>
    public event Action? ActionClicked, CloseClicked;
    private Border? _timeFill;
    private TextBlock? _seconds;
    public string Look => _look;
    public string Motion => _motion;
    /// <summary>Знак анимирован (для тестов: при выключенных эффектах Windows он статичен).</summary>
    public bool MarkAnimated => _running;

    public StatusCloud()
    {
        IsHitTestVisible = false;
        Focusable = false;
        SnapsToDevicePixels = true;
        BorderThickness = new Thickness(1);
        SetResourceReference(BackgroundProperty, "Surface");
        SetResourceReference(BorderBrushProperty, "Border");
        SetResourceReference(TextElement.ForegroundProperty, "Text");
        SetValue(TextElement.FontFamilyProperty, new FontFamily("Segoe UI Variable Text, Segoe UI"));
        Effect = new DropShadowEffect { BlurRadius = 16, ShadowDepth = 5, Direction = 270, Color = Colors.Black, Opacity = .33, RenderingBias = RenderingBias.Performance };
        TextOptions.SetTextFormattingMode(this, TextFormattingMode.Display);
        System.Windows.Automation.AutomationProperties.SetLiveSetting(this, System.Windows.Automation.AutomationLiveSetting.Polite);

        _glint = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(1, 1), RelativeTransform = _glintMove };
        _glint.GradientStops.Add(new GradientStop(Colors.Transparent, .38));
        _glint.GradientStops.Add(new GradientStop(Colors.White, .5));
        _glint.GradientStops.Add(new GradientStop(Colors.Transparent, .62));
        for (int i = 0; i < 3; i++)
        {
            _stripes[i] = new Path { RenderTransform = _shift[i] };
            _stripes[i].SetResourceReference(Shape.FillProperty, i < 2 ? "LogoStripe" : "LogoTail");
            _glints[i] = new Path { Fill = _glint, Opacity = 0, RenderTransform = _shift[i] };
            _mark.Children.Add(_stripes[i]);
        }
        foreach (var g in _glints) _mark.Children.Add(g);
        _markHost.Children.Add(_mark);
        _markHost.RenderTransformOrigin = new Point(.5, .5);
        _markHost.RenderTransform = _pop;
        _row.Children.Add(_markHost);
        _row.Children.Add(_copy);
        Child = _row;
        ThemeColors.Changed += OnTheme;
        // Знак движется, только пока плашка на экране: скрытая страница настроек и спрятанное облачко не тратят процессор
        IsVisibleChanged += (_, _) => { if (IsVisible && Content is { Result: null }) StartMark(); else if (!IsVisible) StopMark(); };
        OnTheme();
        ApplyLook(Main);
    }

    private void OnTheme()
    {
        if (!Dispatcher.CheckAccess()) { Dispatcher.BeginInvoke(OnTheme); return; }
        if (Effect is DropShadowEffect d) d.Opacity = ThemeColors.IsDark ? .33 : .085;
        // Блик цвета акцента; если полосы уже цвета акцента (свой акцент), блик светлее, чтобы был виден
        var accent = (TryFindResource("Accent") as SolidColorBrush)?.Color ?? Colors.White;
        var stripe = (TryFindResource("LogoStripe") as SolidColorBrush)?.Color ?? Colors.White;
        var band = accent == stripe ? Color.FromArgb(0xFF, (byte)((accent.R + 255) / 2), (byte)((accent.G + 255) / 2), (byte)((accent.B + 255) / 2)) : accent;
        _glint.GradientStops[1].Color = band;
    }

    /// <summary>Вид плашки и движение знака (из настроек).</summary>
    public void Configure(string look, string motion)
    {
        look = Looks.Contains(look) ? look : Main;
        motion = Motions.Contains(motion) ? motion : Wave;
        bool restart = _running && motion != _motion;
        _motion = motion;
        if (look != _look) ApplyLook(look);
        if (restart) { StopMark(); StartMark(); }
        if (Content != null) Render(Content);
    }

    private void ApplyLook(string look)
    {
        _look = look;
        bool compact = look == Compact;
        CornerRadius = new CornerRadius(compact ? 18 : 12);
        Padding = compact ? new Thickness(10, 5, 12, 5) : new Thickness(14, 9, 16, 9);
        MinHeight = compact ? 35 : look is Detailed or Progress ? 60 : 46;
        Width = look is Detailed or Progress ? 280 : double.NaN;
        SetValue(TextElement.FontSizeProperty, compact ? 13.0 : 14.0);
        _markSize = compact ? 20 : 24;
        _markHost.Width = _markHost.Height = _mark.Width = _mark.Height = _markSize;
        _markHost.Margin = new Thickness(0, 0, compact ? 7 : 10, 0);
        _copy.MaxWidth = look is Detailed or Progress ? 280 - 14 - 16 - 2 - _markSize - 10 : 520;
        var k = _markSize / 100;
        for (int i = 0; i < 3; i++) _stripes[i].Data = _glints[i].Data = Brand.Polygon(Brand.StripesSmall[i], k);
    }

    /// <summary>Показать этап или итог. Смена этапа идет в той же плашке: текст плавно сменяется.</summary>
    public void Render(CloudContent c)
    {
        var prev = Content;
        Content = c;
        // Сообщение с отменой шире фиксированных 280 px видов «С пояснением» и «С прогрессом»: в нем кнопки
        Width = c.ActionText == null && _look is Detailed or Progress ? 280 : double.NaN;
        _copy.MaxWidth = c.ActionText != null ? 640 : _look is Detailed or Progress ? 280 - 14 - 16 - 2 - _markSize - 10 : 520;
        IsHitTestVisible = c.ActionText != null; // нажимается только сообщение с кнопкой, ход работы щелчки пропускает
        bool fade = prev != null && Visibility == Visibility.Visible && (prev.Title != c.Title || prev.Result != c.Result);
        _copy.Content = BuildCopy(c);
        System.Windows.Automation.AutomationProperties.SetName(this, Loc.T(c.Title) + (c.Counter is { } n ? " " + n : ""));
        if (c.Result is { } r) ShowResultMark(r);
        else
        {
            if (_markHost.Children.Count > 1) { _markHost.Children.RemoveRange(1, _markHost.Children.Count - 1); _mark.Visibility = Visibility.Visible; }
            if (IsVisible) StartMark();
        }
        if (fade && Ui.Animate)
            _copy.BeginAnimation(OpacityProperty, new DoubleAnimation(.25, 1, TimeSpan.FromMilliseconds(160)) { EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut } });
    }

    private FrameworkElement BuildCopy(CloudContent c)
    {
        _timeFill = null; _seconds = null;
        if (c.ActionText != null) return BuildAction(c);
        var title = new TextBlock
        {
            Text = _look == Compact && c.Result == null ? c.Short ?? c.Title : c.Title,
            FontWeight = FontWeights.Medium, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center,
        };
        TextBlock Muted(string text, double size) { var t = new TextBlock { Text = text, FontSize = size, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis }; t.SetResourceReference(TextBlock.ForegroundProperty, "Muted"); return t; }
        var counter = c.Result == null ? c.Counter : null;
        _fill = null;
        switch (_look)
        {
            case Detailed when c.Result == null:
            {
                var sp = new StackPanel();
                sp.Children.Add(title);
                if ((c.Detail ?? counter) is { } d) sp.Children.Add(Muted(counter != null && c.Detail != null ? $"{c.Detail} · {counter}" : d, 12));
                return sp;
            }
            case Progress when c.Result == null:
            {
                var sp = new StackPanel();
                var head = new DockPanel { LastChildFill = true };
                if (counter != null)
                {
                    var n = Muted(counter, 12);
                    n.Margin = new Thickness(8, 0, 0, 0);
                    n.Typography.NumeralAlignment = FontNumeralAlignment.Tabular;
                    DockPanel.SetDock(n, Dock.Right);
                    head.Children.Add(n);
                }
                head.Children.Add(title);
                sp.Children.Add(head);
                if (c.Share is { } share)
                {
                    var track = new Border { Height = 3, CornerRadius = new CornerRadius(1.5), Margin = new Thickness(0, 6, 0, 0), ClipToBounds = true };
                    track.SetResourceReference(BackgroundProperty, "Border");
                    _fill = new Border { CornerRadius = new CornerRadius(1.5), RenderTransformOrigin = new Point(0, .5) }; // во всю дорожку, доля задается масштабом
                    _fill.SetResourceReference(BackgroundProperty, "Accent");
                    var scale = new ScaleTransform(_shownShare, 1);
                    _fill.RenderTransform = scale;
                    track.Child = _fill;
                    // Полоса догоняет новое значение плавно, а не прыжком
                    if (IsVisible) scale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(_shownShare, share, Ui.Motion(240)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
                    else scale.ScaleX = share;
                    _shownShare = share;
                    sp.Children.Add(track);
                }
                else
                {
                    _shownShare = 0;
                    if (c.Detail is { } d) sp.Children.Add(Muted(d, 12));
                }
                return sp;
            }
            default:
            {
                if (c.Result != null) _shownShare = 0;
                if (counter == null && !(_look == Main && c.Detail == null)) return title;
                var row = new StackPanel { Orientation = Orientation.Horizontal };
                row.Children.Add(title);
                if (counter != null)
                {
                    var n = Muted(counter, _look == Compact ? 12 : 13);
                    n.Margin = new Thickness(8, 0, 0, 0);
                    n.Typography.NumeralAlignment = FontNumeralAlignment.Tabular;
                    row.Children.Add(n);
                }
                return row;
            }
        }
    }

    /// <summary>Сообщение о сделанном с кнопкой отмены (бывшая панель «Отменить» внизу окна): текст, секунды, кнопки и убывающая полоса.</summary>
    private FrameworkElement BuildAction(CloudContent c)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        for (int i = 0; i < 3; i++) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition());
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(new TextBlock { Text = c.Title, FontWeight = FontWeights.Medium, TextTrimming = TextTrimming.CharacterEllipsis });
        if (!string.IsNullOrWhiteSpace(c.Detail))
        {
            var d = new TextBlock { Text = c.Detail, FontSize = 12, TextWrapping = TextWrapping.Wrap, MaxWidth = 420, Margin = new Thickness(0, 1, 0, 0) };
            d.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
            text.Children.Add(d);
        }
        grid.Children.Add(text);
        _seconds = new TextBlock { FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 8, 0) };
        _seconds.Typography.NumeralAlignment = FontNumeralAlignment.Tabular;
        _seconds.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        Grid.SetColumn(_seconds, 1);
        grid.Children.Add(_seconds);
        var act = new Button { Content = c.ActionText, MinHeight = 28, Padding = new Thickness(12, 4, 12, 4), Margin = new Thickness(0), VerticalAlignment = VerticalAlignment.Center };
        act.SetResourceReference(StyleProperty, "Strong");
        act.Click += (_, _) => ActionClicked?.Invoke();
        Grid.SetColumn(act, 2);
        grid.Children.Add(act);
        var close = new Button { MinHeight = 28, Padding = new Thickness(8, 4, 8, 4), Margin = new Thickness(2, 0, -4, 0), VerticalAlignment = VerticalAlignment.Center, ToolTip = Loc.T("Скрыть") };
        close.SetResourceReference(StyleProperty, "Ghost");
        close.Content = new Icon { Kind = "x", Size = 12 };
        System.Windows.Automation.AutomationProperties.SetName(close, Loc.T("Скрыть"));
        close.Click += (_, _) => CloseClicked?.Invoke();
        Grid.SetColumn(close, 3);
        grid.Children.Add(close);
        // Сколько осталось до конца отмены: полоса убывает, как в прежней панели
        var track = new Border { Height = 2, CornerRadius = new CornerRadius(1), Margin = new Thickness(0, 7, 0, 0), ClipToBounds = true };
        track.SetResourceReference(BackgroundProperty, "Border");
        _timeFill = new Border { CornerRadius = new CornerRadius(1), RenderTransformOrigin = new Point(0, .5), RenderTransform = new ScaleTransform(1, 1) };
        _timeFill.SetResourceReference(BackgroundProperty, "Accent");
        track.Child = _timeFill;
        Grid.SetRow(track, 1);
        Grid.SetColumnSpan(track, 4);
        grid.Children.Add(track);
        return grid;
    }

    /// <summary>Отсчет сообщения с отменой: полоса от доли share до нуля за left.</summary>
    internal void Countdown(double share, TimeSpan left)
    {
        if (_timeFill?.RenderTransform is not ScaleTransform s) return;
        s.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        s.ScaleX = share;
        if (Ui.Animate && left > TimeSpan.Zero) s.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(share, 0, new Duration(left)));
        SetSeconds(left);
    }

    /// <summary>Отсчет на паузе (мышь над сообщением): полоса стоит.</summary>
    internal void PauseCountdown(double share)
    {
        if (_timeFill?.RenderTransform is not ScaleTransform s) return;
        s.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        s.ScaleX = share;
    }

    internal void SetSeconds(TimeSpan left)
    {
        if (_seconds != null) _seconds.Text = $"{Math.Max(0, Math.Ceiling(left.TotalSeconds))} с";
    }

    /// <summary>Итог: вместо знака значок с мягким «щелчком» (галочка, предупреждение или крестик).</summary>
    private void ShowResultMark(LoadResult r)
    {
        StopMark();
        _mark.Visibility = Visibility.Collapsed;
        if (_markHost.Children.Count > 1) _markHost.Children.RemoveRange(1, _markHost.Children.Count - 1);
        var (kind, color) = r switch
        {
            LoadResult.Ok => ("circle-check", "Ok"),
            LoadResult.Warn => ("triangle-alert", "Warn"),
            LoadResult.Bad => ("circle-x", "Bad"),
            _ => ("circle-x", "Muted"),
        };
        var icon = new Icon { Kind = kind, Size = _look == Compact ? 17 : 19, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        icon.SetResourceReference(Icon.ForegroundProperty, color);
        _markHost.Children.Add(icon);
        if (!Ui.Animate) return;
        var pop = new DoubleAnimation(.55, 1, TimeSpan.FromMilliseconds(260)) { EasingFunction = new BackEase { Amplitude = .45, EasingMode = EasingMode.EaseOut } };
        _pop.BeginAnimation(ScaleTransform.ScaleXProperty, pop);
        _pop.BeginAnimation(ScaleTransform.ScaleYProperty, pop);
    }

    /// <summary>Движение знака. При выключенных эффектах Windows знак статичен.</summary>
    internal void StartMark()
    {
        if (_running || !Ui.Animate || Content?.Result != null) return;
        _running = true;
        for (int i = 0; i < 3; i++)
        {
            var s = _stripes[i];
            switch (_motion)
            {
                case Wave:
                {
                    var phase = TimeSpan.FromMilliseconds(210 * i);
                    s.BeginAnimation(OpacityProperty, Keys(1560, phase, (0, .5), (.24, 1), (.66, .5), (1, .5)));
                    _shift[i].BeginAnimation(TranslateTransform.XProperty, Keys(1560, phase, (0, 0), (.24, _markSize * .025), (.66, 0), (1, 0)));
                    _shift[i].BeginAnimation(TranslateTransform.YProperty, Keys(1560, phase, (0, 0), (.24, -_markSize * .035), (.66, 0), (1, 0)));
                    break;
                }
                case Pulse:
                    s.BeginAnimation(OpacityProperty, Keys(1360, TimeSpan.FromMilliseconds(210 * i * .88), (0, .48), (.23, 1), (.64, .48), (1, .48)));
                    break;
                default:
                    _glints[i].Opacity = 1;
                    break;
            }
        }
        if (_motion == Shine)
        {
            var sweep = new DoubleAnimationUsingKeyFrames { Duration = TimeSpan.FromMilliseconds(1850), RepeatBehavior = RepeatBehavior.Forever };
            var ease = new CubicEase { EasingMode = EasingMode.EaseInOut };
            sweep.KeyFrames.Add(new DiscreteDoubleKeyFrame(-.8, KeyTime.FromPercent(0)));
            sweep.KeyFrames.Add(new EasingDoubleKeyFrame(.8, KeyTime.FromPercent(.7), ease));
            sweep.KeyFrames.Add(new DiscreteDoubleKeyFrame(.8, KeyTime.FromPercent(1)));
            _glintMove.BeginAnimation(TranslateTransform.XProperty, sweep);
            _glintMove.BeginAnimation(TranslateTransform.YProperty, sweep);
        }
    }

    internal void StopMark()
    {
        _running = false;
        for (int i = 0; i < 3; i++)
        {
            _stripes[i].BeginAnimation(OpacityProperty, null);
            _shift[i].BeginAnimation(TranslateTransform.XProperty, null);
            _shift[i].BeginAnimation(TranslateTransform.YProperty, null);
            _glints[i].Opacity = 0;
        }
        _glintMove.BeginAnimation(TranslateTransform.XProperty, null);
        _glintMove.BeginAnimation(TranslateTransform.YProperty, null);
    }

    /// <summary>Ключевые кадры как в превью (ease-in-out между кадрами), с задержкой фазы для каждой полосы.</summary>
    private static DoubleAnimationUsingKeyFrames Keys(int ms, TimeSpan phase, params (double At, double Value)[] frames)
    {
        var a = new DoubleAnimationUsingKeyFrames { Duration = TimeSpan.FromMilliseconds(ms), RepeatBehavior = RepeatBehavior.Forever, BeginTime = phase };
        var ease = new SineEase { EasingMode = EasingMode.EaseInOut };
        foreach (var (at, v) in frames) a.KeyFrames.Add(new EasingDoubleKeyFrame(v, KeyTime.FromPercent(at), ease));
        return a;
    }
}
