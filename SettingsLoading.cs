using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;
using Dnex.Controls;
using Dnex.Services;

namespace Dnex;

/// <summary>
/// Вкладка «Загрузка»: внешний вид облачка ожидания (ТЗ и превью в «Материалы\Анимация загрузки и прогресса»).
/// Вид, движение знака и итоги выбираются карточками с живыми образцами; «Как это выглядит в окне» проигрывает
/// сценарий включения защиты тем же облачком, что и в программе. Выбор пишется в копию настроек окна
/// и сохраняется по «Сохранить», «Отмена» его не применяет.
/// </summary>
public partial class SettingsWindow
{
    /// <summary>Виды облачка: название, пояснение и образец (что показывает плашка).</summary>
    internal static readonly (string Id, string Name, string Hint, CloudContent Sample)[] LoadingLooks =
    {
        (StatusCloud.Main, "Основная", "Знак и одна строка: что сейчас делает программа. Если ход можно посчитать, рядом счетчик",
            new CloudContent("Проверяю серверы…", "Проверяю…", "Сервер 8 из 24", 8, 24)),
        (StatusCloud.Compact, "Компактная", "Короткая надпись в узкой плашке: меньше всего места на экране",
            new CloudContent("Проверяю серверы…", "Проверяю…", null, 8, 24)),
        (StatusCloud.Detailed, "С пояснением", "Вторая строка объясняет, что происходит на этом шаге",
            new CloudContent("Включаю защиту…", "Включаю…", "Подбираю рабочий сервер")),
        (StatusCloud.Progress, "С прогрессом", "Полоса и счетчик «8 из 24» или «42%», когда ход работы можно измерить",
            new CloudContent("Проверяю серверы…", "Проверяю…", "Проверяю ответы", 8, 24)),
    };

    internal static readonly (string Id, string Name, string Hint)[] LoadingMotions =
    {
        (StatusCloud.Wave, "Волна", "Полосы знака по очереди светлеют и чуть приподнимаются"),
        (StatusCloud.Pulse, "Импульс", "Полосы по очереди мягко вспыхивают на месте"),
        (StatusCloud.Shine, "Блик", "По знаку пробегает блик цвета акцента"),
    };

    private Border? _loadingDemoArea;
    private TextBlock? _loadingDemoState;
    private Button? _loadingDemoPlay;
    private readonly List<DispatcherTimer> _loadingDemoTimers = new();
    private LoadingOp? _loadingDemoOp;

    private (string Look, string Motion, bool Results) LoadingPrefs() =>
        (StatusCloud.Looks.Contains(_settings.LoadingStyle) ? _settings.LoadingStyle : StatusCloud.Main,
         StatusCloud.Motions.Contains(_settings.LoadingMotion) ? _settings.LoadingMotion : StatusCloud.Wave,
         _settings.LoadingResults);

    private void BuildLoadingPage()
    {
        Closed += (_, _) => StopLoadingDemo();
        RenderLoadingPage();
    }

    private void RenderLoadingPage()
    {
        StopLoadingDemo();
        var page = PageLoading;
        page.Children.Clear();
        var (look, motion, results) = LoadingPrefs();

        page.Children.Add(new TextBlock { Text = "Вид облачка", Style = (Style)FindResource("SectionTitle") });
        var looks = new UniformGrid { Columns = 2 };
        foreach (var (id, name, hint, sample) in LoadingLooks)
            looks.Children.Add(Choice(name, hint, id == look, Sample(id, motion, sample), () => { _settings.LoadingStyle = id; RenderLoadingPage(); }));
        page.Children.Add(Card(looks));

        page.Children.Add(new TextBlock { Text = "Движение знака", Style = (Style)FindResource("SectionTitle") });
        var motions = new UniformGrid { Columns = 3 };
        foreach (var (id, name, hint) in LoadingMotions)
            motions.Children.Add(Choice(name, hint, id == motion, Sample(look, id, new CloudContent("Проверяю серверы…", "Проверяю…", "Проверяю ответы", 8, 24)),
                () => { _settings.LoadingMotion = id; RenderLoadingPage(); }));
        page.Children.Add(Card(motions));
        if (!Ui.Animate)
            page.Children.Add(new TextBlock
            {
                Text = "В Windows выключены эффекты анимации: облачко появляется без перехода, знак не движется",
                Style = (Style)FindResource("FieldHint"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(2, 6, 0, 4),
            });

        page.Children.Add(new TextBlock { Text = "Итоги", Style = (Style)FindResource("SectionTitle") });
        var res = new StackPanel();
        var box = new CheckBox { Content = "Показывать итог после действия", IsChecked = results };
        box.Checked += (_, _) => { _settings.LoadingResults = true; RenderLoadingPage(); };
        box.Unchecked += (_, _) => { _settings.LoadingResults = false; RenderLoadingPage(); };
        res.Children.Add(box);
        res.Children.Add(new TextBlock
        {
            Text = "Когда действие закончилось, облачко на пару секунд показывает, чем: галочка, предупреждение или крестик. " +
                   "Об ошибках, которые требуют решения, программа по-прежнему пишет отдельным сообщением",
            Style = (Style)FindResource("FieldHint"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(26, 4, 0, 12),
        });
        var samples = new WrapPanel { Opacity = results ? 1 : .45 };
        foreach (var (text, kind) in new[] { ("Защита включена", LoadResult.Ok), ("Настройки сохранены", LoadResult.Ok), ("Сервер не ответил", LoadResult.Bad), ("Проверка отменена", LoadResult.Cancel) })
        {
            var c = Sample(look, motion, new CloudContent(text, Result: kind));
            c.Margin = new Thickness(0, 0, 12, 12);
            samples.Children.Add(c);
        }
        res.Children.Add(samples);
        page.Children.Add(Card(res));

        page.Children.Add(new TextBlock { Text = "Как это выглядит в окне", Style = (Style)FindResource("SectionTitle") });
        page.Children.Add(Card(BuildLoadingDemo()));
    }

    private Border Card(UIElement child) => new() { Style = (Style)FindResource("Card"), Padding = new Thickness(18), Child = child };

    /// <summary>Образец облачка на фоне окна (живой: знак движется так, как выбрано).</summary>
    private static StatusCloud Sample(string look, string motion, CloudContent c)
    {
        var cloud = new StatusCloud { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        cloud.Configure(look, motion);
        cloud.Render(c);
        return cloud;
    }

    /// <summary>Карточка выбора: образец, название и пояснение; выбранная обведена цветом акцента.</summary>
    private FrameworkElement Choice(string name, string hint, bool selected, StatusCloud sample, Action pick)
    {
        var stage = new Border { CornerRadius = new CornerRadius(10), Height = 104, Margin = new Thickness(0, 0, 0, 12), Padding = new Thickness(10), Child = sample, ClipToBounds = true };
        stage.SetResourceReference(Border.BackgroundProperty, "Bg");
        sample.MaxWidth = 300;
        var head = new DockPanel { LastChildFill = true };
        if (selected)
        {
            var mark = new Controls.Icon { Kind = "circle-check", Size = 16, Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            mark.SetResourceReference(Controls.Icon.ForegroundProperty, "Accent");
            DockPanel.SetDock(mark, Dock.Right);
            head.Children.Add(mark);
        }
        head.Children.Add(new TextBlock { Text = name, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });
        var body = new StackPanel();
        body.Children.Add(stage);
        body.Children.Add(head);
        body.Children.Add(new TextBlock { Text = hint, Style = (Style)FindResource("FieldHint"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0) });
        var tile = new ClickTile { CornerRadius = new CornerRadius(12), Padding = new Thickness(12), Margin = new Thickness(0, 0, 12, 12), BorderThickness = new Thickness(selected ? 2 : 1), Child = body };
        tile.SetResourceReference(Border.BackgroundProperty, "Surface2");
        tile.SetResourceReference(Border.BorderBrushProperty, selected ? "Accent" : "Border");
        System.Windows.Automation.AutomationProperties.SetName(tile, Loc.T(name) + (selected ? ", " + Loc.T("выбрано") : ""));
        tile.ToolTip = selected ? "Выбрано" : "Выбрать";
        tile.Click += (_, _) => { if (!selected) pick(); };
        return tile;
    }

    /// <summary>Окно-образец со сценарием «Включить защиту»: облачко появляется через 200 мс, меняет этапы и уходит итогом.</summary>
    private FrameworkElement BuildLoadingDemo()
    {
        var root = new StackPanel();
        var frame = new Border { CornerRadius = new CornerRadius(14), BorderThickness = new Thickness(1), MaxWidth = 460, HorizontalAlignment = HorizontalAlignment.Left, ClipToBounds = true };
        frame.SetResourceReference(Border.BackgroundProperty, "Bg");
        frame.SetResourceReference(Border.BorderBrushProperty, "Border");
        var inside = new DockPanel();
        var title = new Border { BorderThickness = new Thickness(0, 0, 0, 1), Padding = new Thickness(13, 9, 13, 9) };
        title.SetResourceReference(Border.BorderBrushProperty, "Border");
        title.Child = new BrandWordmark { FontSize = 12 };
        DockPanel.SetDock(title, Dock.Top);
        inside.Children.Add(title);
        var content = new StackPanel { Margin = new Thickness(14, 12, 14, 0) };
        content.Children.Add(new TextBlock { Text = "Защита", FontWeight = FontWeights.SemiBold });
        _loadingDemoState = new TextBlock { Text = "Выключена", FontSize = 12 };
        _loadingDemoState.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        content.Children.Add(_loadingDemoState);
        _loadingDemoArea = new Border { Height = 170, Width = 460, Child = content, Background = Brushes.Transparent };
        inside.Children.Add(_loadingDemoArea);
        frame.Child = inside;
        root.Children.Add(frame);
        _loadingDemoPlay = new Button { Content = "Проиграть сценарий", Style = (Style)FindResource("Strong"), HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 12, 0, 0) };
        _loadingDemoPlay.Click += (_, _) => PlayLoadingDemo();
        root.Children.Add(_loadingDemoPlay);
        root.Children.Add(new TextBlock
        {
            Text = "Облачко появляется только у действий, которые идут дольше 0,2 секунды, и не закрывает кнопки: щелчки проходят сквозь него",
            Style = (Style)FindResource("FieldHint"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0),
        });
        return root;
    }

    internal void PlayLoadingDemo()
    {
        if (_loadingDemoArea == null) return;
        StopLoadingDemo();
        _loadingDemoPlay!.IsEnabled = false;
        _loadingDemoState!.Text = "Включаю…";
        var op = _loadingDemoOp = Loading.BeginIn(_loadingDemoArea, LoadingPrefs, "Подбираю сервер…", "Подбираю…", "Ищу самый быстрый рабочий сервер");
        op.Progress(1, 3);
        After(1130, () => { op.Stage("Применяю настройки DNS…", "Меняю DNS Windows на выбранный сервер", "Применяю…"); op.Progress(2, 3); });
        After(2310, () => { op.Stage("Проверяю доступ к нейросетям…", "ChatGPT, Gemini и Claude", "Проверяю…"); op.Progress(3, 3); });
        After(3570, () =>
        {
            op.Done("Защита включена");
            _loadingDemoState.Text = "Включена";
            _loadingDemoPlay.Content = "Повторить сценарий";
            _loadingDemoPlay.IsEnabled = true;
        });
    }

    private void After(int ms, Action a)
    {
        var t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(ms) };
        t.Tick += (_, _) => { t.Stop(); _loadingDemoTimers.Remove(t); a(); };
        _loadingDemoTimers.Add(t);
        t.Start();
    }

    private void StopLoadingDemo()
    {
        foreach (var t in _loadingDemoTimers) t.Stop();
        _loadingDemoTimers.Clear();
        _loadingDemoOp?.Done();
        _loadingDemoOp = null;
    }
}
