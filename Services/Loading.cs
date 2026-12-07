using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Dnex.Controls;
using Dnex.Models;

namespace Dnex.Services;

/// <summary>Чем закончилось действие: итог в облачке.</summary>
public enum LoadResult { Ok, Warn, Bad, Cancel }

/// <summary>
/// Облачко загрузки и прогресса (ТЗ «Материалы\Анимация загрузки и прогресса»). Действие, которого ждет человек,
/// открывает операцию: <c>using var op = Loading.Begin(this, "Проверяю серверы…", "Проверяю…");</c>, сообщает ход
/// (<see cref="LoadingOp.Progress"/>, <see cref="LoadingOp.Stage"/>) и закрывает ее итогом (<see cref="LoadingOp.Done"/>).
///
/// Правила из ТЗ:
/// - облачко появляется через 200 мс; если действие кончилось раньше, его не видно вовсе (и итога тоже);
/// - на окно одна плашка: при нескольких действиях показано последнее начатое, при смене этапа меняется текст;
/// - внизу по центру окна, 20 px от края (12 px в компактном режиме), щелчки и фокус не перехватывает;
/// - появление: подъем на 10 px за 220 мс и проявление; уход: опускание на 10 px и угасание за 170 мс;
/// - при выключенных эффектах Windows задержка остается, плашка появляется и исчезает без перехода, знак статичен.
/// Плановые фоновые проверки облачко не открывают.
/// </summary>
public static class Loading
{
    public static TimeSpan ShowDelay { get; set; } = TimeSpan.FromMilliseconds(200);
    /// <summary>Сколько виден итог.</summary>
    public static TimeSpan ResultTime { get; set; } = TimeSpan.FromMilliseconds(1900);

    /// <summary>Вид из настроек: main, compact, detailed, progress.</summary>
    public static string Look { get; private set; } = StatusCloud.Main;
    /// <summary>Движение знака: wave, pulse, shine.</summary>
    public static string Motion { get; private set; } = StatusCloud.Wave;
    /// <summary>Показывать итог после завершения.</summary>
    public static bool Results { get; private set; } = true;

    /// <summary>Компактный режим главного окна (там отступ 12 px). Задает главное окно.</summary>
    internal static Func<Window, bool>? IsCompact;
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<FrameworkElement, object> Panels = new();

    /// <summary>
    /// Закрепленная панель внизу окна (панель «Отменить», «Сохранить / Отмена»): пока она видна, облачко встает над ней.
    /// Нижние строки окон из Ui.Footer учитываются сами.
    /// </summary>
    internal static void RegisterBottomPanel(FrameworkElement panel)
    {
        if (Panels.TryGetValue(panel, out _)) return;
        Panels.Add(panel, new object());
        void Moved() { foreach (var h in Hosts) h.Value.Relayout(); }
        panel.IsVisibleChanged += (_, _) => Moved();
        panel.SizeChanged += (_, _) => Moved();
    }

    /// <summary>Видимые закрепленные панели внизу (свои и строки кнопок Ui.Footer).</summary>
    internal static IEnumerable<FrameworkElement> BottomPanels()
    {
        foreach (var kv in Panels) yield return kv.Key;
        foreach (var f in Ui.AllFooters()) yield return f;
    }

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<object, CloudHost> Hosts = new();

    /// <summary>Настройки внешнего вида загрузки: применяются ко всем открытым облачкам сразу.</summary>
    public static void Apply(AppSettings s)
    {
        Look = StatusCloud.Looks.Contains(s.LoadingStyle) ? s.LoadingStyle : StatusCloud.Progress;
        Motion = StatusCloud.Motions.Contains(s.LoadingMotion) ? s.LoadingMotion : StatusCloud.Pulse;
        Results = s.LoadingResults;
        if (Application.Current?.Dispatcher is { } d) d.BeginInvoke(() => { foreach (var h in Hosts) h.Value.Reconfigure(); });
    }

    /// <summary>
    /// Начать действие в окне. Окно раздела, встроенного страницей в главное, показывает облачко в главном окне.
    /// Без окна (тесты, трей) операция работает, но ничего не показывает.
    /// </summary>
    public static LoadingOp Begin(DependencyObject? anchor, string title, string? shortTitle = null, string? detail = null)
    {
        var op = new LoadingOp(title, shortTitle, detail);
        if (Application.Current?.Dispatcher is not { } d) return op;
        void Attach()
        {
            // Окно или элемент внутри него (страницы «Помощник», «Сайты» встроены в главное окно)
            var window = anchor as Window ?? (anchor == null ? null : Window.GetWindow(anchor) ?? Application.Current?.MainWindow);
            var host = HostFor(window);
            if (host == null || op.Ended) return;
            op.Host = host;
            host.Add(op);
        }
        if (d.CheckAccess()) Attach(); else d.BeginInvoke(Attach);
        return op;
    }

    /// <summary>Окно, в котором облачко видно: встроенный раздел — в главном окне, свернутое в трей — нигде.</summary>
    internal static Window? Visible(Window? w)
    {
        if (w != null && DnexDialog.Embedded.Contains(w)) w = Application.Current?.MainWindow;
        return w;
    }

    private static CloudHost? HostFor(Window? window)
    {
        var w = Visible(window);
        if (w == null) return null;
        return Hosts.GetValue(w, x => new CloudHost((Window)x));
    }

    /// <summary>
    /// Облачко внутри блока окна, а не всего окна: образец «Как это выглядит в окне» в настройках. prefs подменяет вид,
    /// движение и итоги (в настройках показан еще не сохраненный выбор).
    /// </summary>
    internal static LoadingOp BeginIn(FrameworkElement area, Func<(string Look, string Motion, bool Results)> prefs, string title, string? shortTitle = null, string? detail = null)
    {
        var op = new LoadingOp(title, shortTitle, detail);
        var host = Hosts.GetValue(area, x => new CloudHost((FrameworkElement)x, prefs));
        host.Reconfigure();
        op.Host = host;
        host.Add(op);
        return op;
    }

    internal static StatusCloud? CloudOf(FrameworkElement area) => Hosts.TryGetValue(area, out var h) ? h.Cloud : null;

    /// <summary>Внизу окна появилась или ушла закрепленная панель: облачко меняет место.</summary>
    internal static void Relayout(Window w)
    {
        if (Hosts.TryGetValue(w, out var h)) h.Reconfigure();
    }

    /// <summary>
    /// Сообщение о сделанном в облачке окна, если оно сейчас занято действием или итогом (одна плашка вместо двух).
    /// false: облачко свободно, сообщение показывается по-старому.
    /// </summary>
    public static bool Note(Window w, string text, LoadResult kind = LoadResult.Ok) => HostFor(w) is { } h && h.Note(text, kind);

    /// <summary>Сообщение с кнопкой («Отменить») и отсчетом в облачке окна. null: окна нет, показать по-старому.</summary>
    public static CloudNotice? Offer(Window w, string text, string? detail, string actionText, TimeSpan time, Func<bool> onAction, Action? onEnd = null) =>
        HostFor(w)?.Offer(text, detail, actionText, time, onAction, onEnd);

    /// <summary>Облачко окна (для тестов и снимков).</summary>
    internal static StatusCloud? CloudOf(Window w) => Hosts.TryGetValue(w, out var h) ? h.Cloud : null;
    internal static bool IsShown(Window w) => Hosts.TryGetValue(w, out var h) && h.Shown;
    internal static CloudNotice? NoticeOf(Window w) => Hosts.TryGetValue(w, out var h) ? h.Current : null;
}

/// <summary>Одно действие с облачком. Методы можно вызывать из любого потока.</summary>
public sealed class LoadingOp : IDisposable
{
    internal CloudHost? Host;
    internal CloudContent Content;
    internal bool Ended, Revealed;
    internal readonly DateTime Started = DateTime.UtcNow;

    internal LoadingOp(string title, string? shortTitle, string? detail) => Content = new CloudContent(title, shortTitle, detail);

    private void Post(Action a)
    {
        if (Application.Current?.Dispatcher is not { } d) { a(); return; }
        if (d.CheckAccess()) a(); else d.BeginInvoke(a);
    }

    /// <summary>Новый этап: та же плашка, другой текст. Счетчик сбрасывается.</summary>
    public void Stage(string title, string? detail = null, string? shortTitle = null) => Post(() =>
    {
        if (Ended) return;
        Content = new CloudContent(title, shortTitle ?? Content.Short, detail);
        Host?.Changed(this);
    });

    /// <summary>Пояснение второй строкой (вид «С пояснением» и «С прогрессом» без измеримого хода).</summary>
    public void Detail(string? detail) => Post(() =>
    {
        if (Ended || Content.Detail == detail) return;
        Content = Content with { Detail = detail };
        Host?.Changed(this);
    });

    /// <summary>Измеримый ход: «8 из 24».</summary>
    public void Progress(int done, int total) => Post(() =>
    {
        if (Ended || (Content.Done == done && Content.Total == total)) return;
        Content = Content with { Done = done, Total = total, Fraction = null };
        Host?.Changed(this);
    });

    /// <summary>Измеримый ход в долях 0..1: «42%». null — ход снова неизвестен.</summary>
    public void Percent(double? fraction) => Post(() =>
    {
        if (Ended) return;
        var f = fraction is { } x && !double.IsNaN(x) ? Math.Clamp(x, 0, 1) : (double?)null;
        if (Content.Total == 0 && Content.Fraction == f) return;
        Content = Content with { Fraction = f, Done = 0, Total = 0 };
        Host?.Changed(this);
    });

    /// <summary>Действие закончено: итог (если включен в настройках и облачко успело появиться) и уход плашки.</summary>
    public void Done(string? result = null, LoadResult kind = LoadResult.Ok) => Post(() =>
    {
        if (Ended) return;
        Ended = true;
        Host?.Finish(this, result, kind);
    });

    /// <summary>Закрыть без итога (если Done не вызван).</summary>
    public void Dispose() => Done();
}

/// <summary>
/// Сообщение в облачке после действия: итог, сообщение о сделанном («Убрано нерабочих серверов: 5») или сообщение
/// с кнопкой отмены и отсчетом (бывшая панель «Отменить» внизу окна).
/// </summary>
public sealed class CloudNotice
{
    internal readonly CloudHost Host;
    internal CloudContent Content;
    internal readonly TimeSpan Total;
    internal TimeSpan Left;
    internal readonly bool IsResult;
    internal readonly Func<bool>? OnAction;
    internal readonly Action? OnEnd;
    internal bool HasAction => OnAction != null;

    internal CloudNotice(CloudHost host, CloudContent content, TimeSpan time, bool isResult, Func<bool>? onAction = null, Action? onEnd = null)
    {
        Host = host; Content = content; Total = Left = time; IsResult = isResult; OnAction = onAction; OnEnd = onEnd;
    }

    /// <summary>Убрать сообщение (отмена больше не нужна). OnEnd при этом не вызывается.</summary>
    public void Close() => Host.Close(this);

    /// <summary>Вторая строка сообщения (подсказка или свежее уведомление поверх отмены).</summary>
    public void SetDetail(string? detail) => Host.SetDetail(this, detail);
}

/// <summary>
/// Облачко одного окна: слой поверх содержимого окна, очередь действий, анимации появления и ухода.
/// После действий облачко по очереди показывает сообщения о сделанном, затем итог; пока идет действие, они ждут.
/// </summary>
internal sealed class CloudHost
{
    private readonly FrameworkElement? _area;
    private readonly Window? _window;
    private readonly Func<(string Look, string Motion, bool Results)> _prefs;
    private readonly List<LoadingOp> _ops = new();
    private readonly List<CloudNotice> _queue = new();
    private readonly DispatcherTimer _resultTimer, _secondsTimer;
    private CloudAdorner? _adorner;
    private LoadingOp? _shownOp;
    private CloudNotice? _current;
    private DateTime _currentEnds;
    private bool _paused;
    public StatusCloud Cloud { get; } = new() { Visibility = Visibility.Hidden };
    public bool Shown { get; private set; }
    /// <summary>Сейчас на экране сообщение (итог или отмена), а не ход работы.</summary>
    internal CloudNotice? Current => _current;

    private readonly TranslateTransform _lift = new(0, 10);
    private readonly ScaleTransform _scale = new(.985, .985);

    public CloudHost(Window w) : this(null, w, () => (Loading.Look, Loading.Motion, Loading.Results)) { }

    public CloudHost(FrameworkElement area, Func<(string Look, string Motion, bool Results)> prefs) : this(area, null, prefs) { }

    private CloudHost(FrameworkElement? area, Window? w, Func<(string Look, string Motion, bool Results)> prefs)
    {
        _area = area;
        _window = w;
        _prefs = prefs;
        var dispatcher = (area ?? (DispatcherObject)w!).Dispatcher;
        Cloud.Configure(prefs().Look, prefs().Motion);
        var g = new TransformGroup();
        g.Children.Add(_scale);
        g.Children.Add(_lift);
        Cloud.RenderTransform = g;
        Cloud.RenderTransformOrigin = new Point(.5, 1);
        Cloud.Opacity = 0;
        _resultTimer = new DispatcherTimer(DispatcherPriority.Normal, dispatcher) { Interval = Loading.ResultTime };
        _resultTimer.Tick += (_, _) => { EndCurrent(true); Refresh(); };
        _secondsTimer = new DispatcherTimer(DispatcherPriority.Normal, dispatcher) { Interval = TimeSpan.FromMilliseconds(250) };
        _secondsTimer.Tick += (_, _) => Cloud.SetSeconds(_currentEnds - DateTime.Now);
        Cloud.ActionClicked += OnAction;
        Cloud.CloseClicked += () => { if (_current?.HasAction == true) { EndCurrent(true); Refresh(); } };
        // Под мышью отсчет отмены стоит: можно спокойно прочитать и нажать (как у прежней панели)
        Cloud.MouseEnter += (_, _) => Pause(true);
        Cloud.MouseLeave += (_, _) => Pause(false);
        if (w != null) w.Closed += (_, _) => { _resultTimer.Stop(); _secondsTimer.Stop(); Cloud.StopMark(); };
    }

    public void Relayout() => _adorner?.InvalidateArrange();

    public void Reconfigure()
    {
        Cloud.Configure(_prefs().Look, _prefs().Motion);
        _adorner?.InvalidateArrange();
    }

    public void Add(LoadingOp op)
    {
        _ops.Add(op);
        var t = new DispatcherTimer(DispatcherPriority.Normal, Cloud.Dispatcher) { Interval = Loading.ShowDelay };
        t.Tick += (_, _) => { t.Stop(); Reveal(op); };
        t.Start();
    }

    /// <summary>Прошло 200 мс, а действие еще идет: облачко можно показывать.</summary>
    internal void Reveal(LoadingOp op)
    {
        if (op.Ended || op.Revealed) return;
        op.Revealed = true;
        Refresh();
    }

    public void Changed(LoadingOp op)
    {
        if (op == _shownOp && _current == null) Render(op.Content);
    }

    public void Finish(LoadingOp op, string? result, LoadResult kind)
    {
        bool wasVisible = op == _shownOp && Shown;
        _ops.Remove(op);
        // Итог показывается, только если облачко этого действия было на экране; при других идущих действиях он ждет
        // их окончания в очереди, после сообщений о сделанном
        // Сообщение о сделанном уже говорит то же самое («Новых серверов нет: …»): итог не повторяется
        bool said = !string.IsNullOrEmpty(result) && _queue.Append(_current).Any(n => n is { IsResult: false, HasAction: false }
            && n.Content.Title.Contains(result!, StringComparison.OrdinalIgnoreCase));
        // Другие действия еще идут: итог этого не показывается, иначе он закрыл бы их ход (как и раньше)
        if (wasVisible && Active() == null && _prefs().Results && !string.IsNullOrEmpty(result) && !said && !_queue.Any(n => n.Content.Title == result))
            _queue.Add(new CloudNotice(this, new CloudContent(result!, Result: kind), Loading.ResultTime, isResult: true));
        if (wasVisible) _shownOp = null;
        Refresh();
    }

    /// <summary>
    /// Сообщение о сделанном (бывшее всплывающее уведомление). Берется, только если облачко сейчас занято действием
    /// или его итогом: иначе две плашки стояли бы рядом. false: сообщение показывается по-старому.
    /// </summary>
    public bool Note(string text, LoadResult kind)
    {
        if (!_prefs().Results || string.IsNullOrWhiteSpace(text)) return false;
        bool busy = Active() != null || _current != null || _queue.Count > 0;
        if (!busy) return false;
        if (_queue.Any(n => n.Content.Title == text) || _current?.Content.Title == text) return true;
        var time = TimeSpan.FromMilliseconds(Math.Clamp(1900 + text.Length * 35, 2200, 4500));
        Enqueue(new CloudNotice(this, new CloudContent(text, Result: kind), time, isResult: false));
        return true;
    }

    /// <summary>Сообщение с кнопкой действия и отсчетом (отмена). Показывается всегда: прежняя панель «Отменить» стала им.</summary>
    public CloudNotice Offer(string text, string? detail, string actionText, TimeSpan time, Func<bool> onAction, Action? onEnd)
    {
        var n = new CloudNotice(this, new CloudContent(text, Detail: detail, Result: LoadResult.Ok, ActionText: actionText), time, isResult: false, onAction, onEnd);
        Enqueue(n);
        return n;
    }

    /// <summary>Сообщение встает перед итогами: сначала что сделано, потом итог. Идущий итог уступает и покажется после.</summary>
    private void Enqueue(CloudNotice n)
    {
        int at = _queue.FindIndex(q => q.IsResult);
        _queue.Insert(at < 0 ? _queue.Count : at, n);
        if (_current is { IsResult: true } shown && Active() == null)
        {
            StopTimers();
            _current = null;
            shown.Left = shown.Total;
            _queue.Insert(_queue.IndexOf(n) + 1, shown);
        }
        Refresh();
    }

    internal void Close(CloudNotice n)
    {
        if (_current == n) { StopTimers(); _current = null; Refresh(); }
        else _queue.Remove(n);
    }

    internal void SetDetail(CloudNotice n, string? detail)
    {
        n.Content = n.Content with { Detail = detail };
        if (_current != n) return;
        Render(n.Content);
        if (_paused) Cloud.PauseCountdown(Share(n));
        else { n.Left = _currentEnds - DateTime.Now; Cloud.Countdown(Share(n), n.Left); }
    }

    private void OnAction()
    {
        if (_current is not { HasAction: true } n) return;
        // Действие отказалось (например, идет подключение): сообщение остается, отсчет идет дальше
        if (!n.OnAction!()) return;
        StopTimers();
        _current = null;
        _queue.RemoveAll(q => q.IsResult); // итог отмененного действия уже не верен
        Refresh();
    }

    private void Pause(bool on)
    {
        if (_current is not { HasAction: true } n || on == _paused) return;
        if (on)
        {
            n.Left = _currentEnds - DateTime.Now;
            _resultTimer.Stop(); _secondsTimer.Stop();
            Cloud.PauseCountdown(Share(n));
            _paused = true;
        }
        else StartTimer(n);
    }

    private static double Share(CloudNotice n) => n.Total.TotalMilliseconds <= 0 ? 0 : Math.Clamp(n.Left.TotalMilliseconds / n.Total.TotalMilliseconds, 0, 1);

    private LoadingOp? Active() => _ops.LastOrDefault(o => o.Revealed && !o.Ended);

    private void Refresh()
    {
        var op = Active();
        if (op != null)
        {
            // Началось новое действие: ход важнее сообщения. Отмена вернется после него, итог прошлого действия уходит
            if (_current != null)
            {
                var n = _current;
                if (!_paused) n.Left = _currentEnds - DateTime.Now;
                StopTimers();
                _current = null;
                if (n.HasAction && n.Left > TimeSpan.Zero) _queue.Insert(0, n);
            }
            if (op != _shownOp || Cloud.Content != op.Content) { _shownOp = op; Render(op.Content); }
            Show();
            return;
        }
        _shownOp = null;
        if (_current != null) return;
        if (_queue.Count == 0) { Hide(); return; }
        var next = _queue[0];
        _queue.RemoveAt(0);
        _current = next;
        Cloud.Configure(_prefs().Look, _prefs().Motion);
        Render(next.Content);
        Show();
        StartTimer(next);
    }

    private void StartTimer(CloudNotice n)
    {
        _paused = false;
        _currentEnds = DateTime.Now + n.Left;
        _resultTimer.Stop();
        _resultTimer.Interval = n.Left > TimeSpan.Zero ? n.Left : TimeSpan.FromMilliseconds(1);
        _resultTimer.Start();
        if (!n.HasAction) return;
        Cloud.Countdown(Share(n), n.Left);
        _secondsTimer.Start();
    }

    private void StopTimers() { _resultTimer.Stop(); _secondsTimer.Stop(); _paused = false; }

    private void EndCurrent(bool expired)
    {
        StopTimers();
        var n = _current;
        _current = null;
        if (expired) n?.OnEnd?.Invoke();
    }

    private void Render(CloudContent c)
    {
        // Слой берет щелчки только под сообщением с кнопкой. Смотрим на содержимое, а не на Cloud.IsHitTestVisible:
        // WPF гасит его у облачка, пока слой сам не берет щелчки
        if (_adorner != null) _adorner.IsHitTestVisible = c.ActionText != null;
        Cloud.Render(c);
    }

    private bool EnsureLayer()
    {
        if (_adorner != null) return true;
        if ((_area ?? _window?.Content) is not UIElement root || AdornerLayer.GetAdornerLayer(root) is not { } layer) return false;
        _adorner = new CloudAdorner(root, Cloud, _window);
        layer.Add(_adorner);
        return true;
    }

    private void Show()
    {
        if (!EnsureLayer()) return;
        _adorner!.IsHitTestVisible = Cloud.Content?.ActionText != null;
        _adorner.InvalidateMeasure();
        _adorner.InvalidateArrange(); // место выбирается заново: внизу могла появиться или уйти панель с кнопками
        if (Shown) return;
        Shown = true;
        Cloud.Visibility = Visibility.Visible;
        Cloud.StartMark();
        if (!Ui.Animate)
        {
            Stop(); Cloud.Opacity = 1; _lift.Y = 0; _scale.ScaleX = _scale.ScaleY = 1;
            return;
        }
        var lift = new CubicBezierEase(.17, .82, .32, 1.05);
        Cloud.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(1, TimeSpan.FromMilliseconds(180)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
        _lift.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(0, TimeSpan.FromMilliseconds(220)) { EasingFunction = lift });
        _scale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(1, TimeSpan.FromMilliseconds(220)) { EasingFunction = lift });
        _scale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(1, TimeSpan.FromMilliseconds(220)) { EasingFunction = lift });
    }

    private void Hide()
    {
        if (!Shown) return;
        Shown = false;
        if (_adorner != null) _adorner.IsHitTestVisible = false;
        Cloud.IsHitTestVisible = false;
        if (!Ui.Animate)
        {
            Stop(); Cloud.Opacity = 0; _lift.Y = 10; Cloud.Visibility = Visibility.Hidden; Cloud.StopMark();
            return;
        }
        var drop = new CubicBezierEase(.35, 0, .85, .65);
        var fade = new DoubleAnimation(0, TimeSpan.FromMilliseconds(170)) { EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseIn } };
        fade.Completed += (_, _) => { if (!Shown) { Cloud.Visibility = Visibility.Hidden; Cloud.StopMark(); } };
        Cloud.BeginAnimation(UIElement.OpacityProperty, fade);
        _lift.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(10, TimeSpan.FromMilliseconds(170)) { EasingFunction = drop });
        _scale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(.985, TimeSpan.FromMilliseconds(170)) { EasingFunction = drop });
        _scale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(.985, TimeSpan.FromMilliseconds(170)) { EasingFunction = drop });
    }

    private void Stop()
    {
        Cloud.BeginAnimation(UIElement.OpacityProperty, null);
        _lift.BeginAnimation(TranslateTransform.YProperty, null);
        _scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        _scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
    }
}

/// <summary>Слой с облачком поверх содержимого окна: внизу по центру, над закрепленной панелью; щелчки только по кнопкам отмены.</summary>
internal sealed class CloudAdorner : Adorner
{
    private readonly StatusCloud _cloud;
    private readonly Window? _window;

    public CloudAdorner(UIElement root, StatusCloud cloud, Window? window) : base(root)
    {
        _cloud = cloud;
        _window = window;
        IsHitTestVisible = false; // включается, только пока в облачке сообщение с кнопкой «Отменить»
        AddVisualChild(cloud);
        if (root is FrameworkElement fe) fe.SizeChanged += (_, _) => InvalidateArrange();
    }

    protected override int VisualChildrenCount => 1;
    protected override Visual GetVisualChild(int index) => _cloud;

    protected override Size MeasureOverride(Size constraint)
    {
        var size = AdornedElement.RenderSize;
        _cloud.MaxWidth = Math.Max(120, size.Width - 32);
        _cloud.Measure(new Size(_cloud.MaxWidth, double.PositiveInfinity));
        return size;
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var size = AdornedElement.RenderSize;
        var d = _cloud.DesiredSize;
        bool compact = _window == null ? size.Height < 260 : Loading.IsCompact?.Invoke(_window) == true;
        double bottom = compact ? 12 : 20;
        // Над закрепленной панелью внизу (кнопки раздела, «Отменить»): облачко не закрывает их, а встает выше на 10 px
        if (_window != null)
            foreach (var p in Loading.BottomPanels())
            {
                if (!p.IsVisible || !AdornedElement.IsAncestorOf(p)) continue;
                var top = p.TranslatePoint(new Point(0, 0), AdornedElement).Y;
                if (top > size.Height * .5 && top < size.Height) bottom = Math.Max(bottom, size.Height - top + 10);
            }
        _cloud.Arrange(new Rect(Math.Max(0, (size.Width - d.Width) / 2), Math.Max(0, size.Height - bottom - d.Height), d.Width, d.Height));
        return finalSize;
    }
}

/// <summary>Кривая cubic-bezier из CSS превью (появление с легким перелетом, уход с ускорением).</summary>
internal sealed class CubicBezierEase : EasingFunctionBase
{
    private readonly double _x1, _y1, _x2, _y2;
    public CubicBezierEase(double x1, double y1, double x2, double y2) { _x1 = x1; _y1 = y1; _x2 = x2; _y2 = y2; EasingMode = EasingMode.EaseIn; }

    protected override double EaseInCore(double t)
    {
        // x(s) = t решается методом Ньютона, затем берется y(s)
        double s = t;
        for (int i = 0; i < 8; i++)
        {
            double x = Bez(s, _x1, _x2) - t, dx = Der(s, _x1, _x2);
            if (Math.Abs(x) < 1e-5 || Math.Abs(dx) < 1e-6) break;
            s = Math.Clamp(s - x / dx, 0, 1);
        }
        return Bez(s, _y1, _y2);
    }

    private static double Bez(double s, double a, double b) => 3 * a * s * (1 - s) * (1 - s) + 3 * b * s * s * (1 - s) + s * s * s;
    private static double Der(double s, double a, double b) => 3 * a * (1 - s) * (1 - s) + 6 * (b - a) * s * (1 - s) + 3 * (1 - b) * s * s;

    protected override Freezable CreateInstanceCore() => new CubicBezierEase(_x1, _y1, _x2, _y2);
}
