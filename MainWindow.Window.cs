using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Threading;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Dnex.Models;
using Dnex.Services;
using Dnex.Services.Tools;

namespace Dnex;

/// <summary>Окно: раскладка и размеры, компактный вид, тема и язык, уведомления, строка работы и счетчики</summary>
public partial class MainWindow
{
    private readonly DispatcherTimer _statsTimer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private bool _working;                  // идет долгая операция (проверка, подключение, парсинг)
    private readonly DispatcherTimer _toastTimer = new() { Interval = TimeSpan.FromSeconds(2.8) };
    private readonly Queue<(string Text, string Key, string? Feature)> _toastQueue = new();
    private string _toastKey = "Ok";
    private DateTime _toastSince;

    // Темный заголовок окна Windows 10/11 под цвет программы
    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        Services.DarkTitle.Apply(this);
        // Своя рамка (WindowStyle=None): без этого развернутое окно занимает весь экран вместе с местом под панелью
        // задач, и нижняя строка (добавление сервера, журнал, обновление) уходит под панель
        System.Windows.Interop.HwndSource.FromHwnd(new System.Windows.Interop.WindowInteropHelper(this).Handle)?.AddHook(MaxSizeHook);
        FitToScreen();
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct POINT { public int X, Y; }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct MINMAXINFO { public POINT Reserved, MaxSize, MaxPosition, MinTrackSize, MaxTrackSize; }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct MONITORINFO { public int Size; public RECT Monitor, Work; public uint Flags; }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MONITORINFO info);

    /// <summary>WM_GETMINMAXINFO: при разворачивании окно занимает рабочую область своего монитора (без панели задач).</summary>
    private IntPtr MaxSizeHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        const int WM_GETMINMAXINFO = 0x0024;
        if (msg != WM_GETMINMAXINFO) return IntPtr.Zero;
        var monitor = MonitorFromWindow(hwnd, 2); // MONITOR_DEFAULTTONEAREST
        var info = new MONITORINFO { Size = System.Runtime.InteropServices.Marshal.SizeOf<MONITORINFO>() };
        if (monitor == IntPtr.Zero || !GetMonitorInfo(monitor, ref info)) return IntPtr.Zero;
        var mmi = System.Runtime.InteropServices.Marshal.PtrToStructure<MINMAXINFO>(lParam);
        mmi.MaxPosition.X = info.Work.Left - info.Monitor.Left;
        mmi.MaxPosition.Y = info.Work.Top - info.Monitor.Top;
        mmi.MaxSize.X = info.Work.Right - info.Work.Left;
        mmi.MaxSize.Y = info.Work.Bottom - info.Work.Top;
        // Минимальный размер окна из MinWidth/MinHeight, в пикселях экрана
        var dpi = VisualTreeHelper.GetDpi(this);
        mmi.MinTrackSize.X = (int)Math.Ceiling(MinWidth * dpi.DpiScaleX);
        mmi.MinTrackSize.Y = (int)Math.Ceiling(MinHeight * dpi.DpiScaleY);
        System.Runtime.InteropServices.Marshal.StructureToPtr(mmi, lParam, true);
        handled = true;
        return IntPtr.Zero;
    }

    private void UpdateStats()
    {
        _statsTimer.Stop();
        if (_view == null) return;
        int shown = _view.Cast<DnsServer>().Count(s => !s.IsPromo);
        // Других строк нет: прячем рекламную, иначе она перекрывалась бы с подсказкой пустого списка
        if (_hidePromo != (shown == 0)) { _hidePromo = shown == 0; _view.Refresh(); }
        StatsText.Text = $"{_servers.Count(s => s.Status == ServerStatus.Ok)} работают   ·   " +
                         $"{_servers.Count(s => s.Status == ServerStatus.Partial)} частично   ·   " +
                         $"показано {shown} из {_servers.Count(s => !s.IsPromo)}";
        UpdateEmptyState(shown);
        UpdateTopList();
    }

    /// <summary>
    /// Пустая таблица: объяснение, почему строк нет, и кнопки, которые это исправят (сбросить поиск, показать все,
    /// найти серверы). Раньше при пустом фильтре была видна только шапка таблицы.
    /// </summary>
    private void UpdateEmptyState(int shown)
    {
        EmptyState.Visibility = shown == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (shown > 0) return;
        // В низкой таблице только заголовок и кнопки: иначе иконка и пояснение обрезаются
        var h = ServerGrid.ActualHeight;
        EmptyIcon.Visibility = h > 0 && h < 300 ? Visibility.Collapsed : Visibility.Visible;
        EmptyText.Visibility = h > 0 && h < 220 ? Visibility.Collapsed : Visibility.Visible;
        EmptyState.Margin = new Thickness(24, h > 0 && h < 300 ? 36 : 48, 24, 0);
        EmptyActions.Children.Clear();
        void Act(string text, string style, Action click)
        {
            var b = new Button { Content = text, Style = (Style)FindResource(style), Margin = new Thickness(4, 0, 4, 0) };
            b.Click += (_, _) => click();
            EmptyActions.Children.Add(b);
        }
        var search = SearchBox.Text.Trim();
        bool checking = _working || _servers.Any(s => s.Status == ServerStatus.Checking); // серверы в очереди еще без статуса «проверка»
        if (!_servers.Any(s => !s.IsPromo))
        {
            (EmptyIcon.Kind, EmptyTitle.Text, EmptyText.Text) = ("globe", "Список серверов пуст", "CHIMERION найдет Smart DNS по источникам и в интернете и сразу их проверит");
            Act("Найти новые серверы", "Primary", () => Fetch_Click(this, new RoutedEventArgs()));
        }
        else if (search.Length > 0)
        {
            (EmptyIcon.Kind, EmptyTitle.Text, EmptyText.Text) = ("search", $"По запросу «{search}» ничего нет", "Поиск идет по имени, адресу и источнику");
            Act("Сбросить поиск", "Strong", () => SearchBox.Clear());
        }
        else if (FavTab.IsChecked == true)
        {
            (EmptyIcon.Kind, EmptyTitle.Text, EmptyText.Text) = ("star", "В избранном пусто", "Отметьте сервер звездочкой в начале строки, и он появится здесь");
            Act("Показать все", "Strong", () => AllTab.IsChecked = true);
        }
        else if (checking)
        {
            (EmptyIcon.Kind, EmptyTitle.Text, EmptyText.Text) = ("refresh-cw", "Идет проверка", "Рабочие серверы появятся здесь по мере проверки");
            Act("Показать все", "Ghost", () => AllTab.IsChecked = true);
        }
        else
        {
            (EmptyIcon.Kind, EmptyTitle.Text, EmptyText.Text) = AccountSafety.Pinned is { } pin
                ? ("triangle-alert", $"Рабочих серверов с выходом в стране «{GeoLocation.CountryName(pin)}» нет", "Найдите новые серверы или выберите другую страну в настройках, во вкладке «Сторож и трей»")
                : ("triangle-alert", "Рабочих серверов нет", "Проверьте список заново или найдите новые серверы");
            Act("Показать все", "Ghost", () => AllTab.IsChecked = true);
            Act("Найти новые серверы", "Primary", () => Fetch_Click(this, new RoutedEventArgs()));
        }
    }


    private bool _compact;
    private Rect _fullBounds;

    /// <summary>Обрезает содержимое таблицы по скруглению карточки, чтобы прямые углы заголовков не выходили за рамку.</summary>
    private void TableCard_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (sender is not Border card || card.Child is not DockPanel content) return;
        // Радиус карточки 12, рамка 1 px: внутри скругление 11
        var w = Math.Max(0, card.ActualWidth - 2);
        var h = Math.Max(0, card.ActualHeight - 2);
        content.Clip = new RectangleGeometry(new Rect(0, 0, w, h), 11, 11);
    }

    private void Minimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void MaxRestore_Click(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    /// <summary>Значок кнопки разворота: квадрат или два квадрата, когда окно развернуто.</summary>
    protected override void OnStateChanged(EventArgs e)
    {
        base.OnStateChanged(e);
        if (MaxIcon == null) return;
        bool max = WindowState == WindowState.Maximized;
        MaxIcon.Kind = max ? "copy" : "square";
        // Подсказка и имя для дикторов меняются вместе со значком
        var maxName = Loc.T(max ? "Восстановить окно" : "Развернуть");
        MaxButton.ToolTip = maxName;
        System.Windows.Automation.AutomationProperties.SetName(MaxButton, maxName);
        if (IsLoaded) Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, new Action(ApplyResponsive));
    }

    private void Mode_Click(object sender, RoutedEventArgs e)
    {
        if (!_compact) ShowControlPanel(); // компактный вид строится на панели управления: с главной и из раздела переходим туда
        SetCompact(!_compact);
    }

    /// <summary>
    /// Строка компактного вида: Telegram и «YouTube и Discord» с логотипом, состоянием и переключателем, как на главной.
    /// Собирается один раз; состояние обновляет RefreshToolSwitches вместе с главной.
    /// </summary>
    private readonly HashSet<Controls.Switch> _compactToolSwitches = new(); // в узкой ячейке состояние одним словом

    private void EnsureCompactTools()
    {
        if (CompactTools.Child != null) { RefreshToolSwitches(); return; }
        var grid = new System.Windows.Controls.Primitives.UniformGrid { Columns = 2 };
        int i = 0;
        foreach (var (name, logos, tool) in new (string, string[], Func<Tool>)[]
                 {
                     ("Telegram", new[] { "LogoTelegram" }, () => _tools.OfType<TgProxyTool>().First()),
                     ("Обход", new[] { "LogoYouTube", "LogoDiscord" }, () => _tools.OfType<ZapretTool>().First()),
                 })
        {
            var g = new Grid();
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var icons = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0) };
            foreach (var l in logos)
            {
                var img = new Image { Width = 18, Height = 18, Margin = new Thickness(0, 0, 3, 0) };
                img.SetResourceReference(Image.SourceProperty, l);
                icons.Children.Add(img);
            }
            g.Children.Add(icons);
            var dot = new System.Windows.Shapes.Ellipse { Width = 7, Height = 7, Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center };
            var status = new TextBlock { FontSize = 12, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
            var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            text.Children.Add(new TextBlock { Text = name, FontSize = 13, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
            var line = new StackPanel { Orientation = Orientation.Horizontal }; line.Children.Add(dot); line.Children.Add(status);
            text.Children.Add(line);
            Grid.SetColumn(text, 1); g.Children.Add(text);
            var toggle = new Controls.Switch { Width = 40, Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            System.Windows.Automation.AutomationProperties.SetName(toggle, name == "Обход" ? "Обход YouTube и Discord" : name);
            toggle.ToolTip = name == "Обход" ? "Обход замедления YouTube и Discord (zapret)" : "Ускорение Telegram (TG WS Proxy)";
            WireToolSwitch(toggle, tool);
            _compactToolSwitches.Add(toggle);
            Grid.SetColumn(toggle, 2); g.Children.Add(toggle);
            var cell = new Border { Child = g, Padding = new Thickness(10, 8, 10, 8), CornerRadius = new CornerRadius(10), BorderThickness = new Thickness(1),
                                    Margin = new Thickness(i == 0 ? 0 : 5, 0, i == 0 ? 5 : 0, 0) }
                .Ref(Border.BackgroundProperty, "Surface").Ref(Border.BorderBrushProperty, "Border");
            grid.Children.Add(cell);
            _dashboardToolRows.Add((toggle, status, dot, tool));
            i++;
        }
        CompactTools.Child = grid;
        RefreshToolSwitches();
    }

    private void SetCompact(bool compact, bool animate = true)
    {
        bool wasCompact = _compact;
        _compact = compact;
        var v = compact ? Visibility.Collapsed : Visibility.Visible;
        foreach (var command in new FrameworkElement[] { ModeToggle, ToolsToggle, DiagToggle, HelpToggle, LogToggle }) command.Visibility = v;
        // Подписи меню меняем после того, как пункты снова видны: подпись, показанная внутри скрытого пункта,
        // не перерисовывалась, и после компактного вида у части пунктов оставались одни иконки
        if (compact != wasCompact)
        {
            if (compact) { _panelNavBeforeCompact = _panelNavExpanded; SetPanelNavigation(false); }
            else SetPanelNavigation(_panelNavBeforeCompact);
        }
        ToolbarCard.Visibility = v;
        // В компактном виде узкое меню: только «Главная» и «Полный вид». Кнопка сворачивания меню там не нужна,
        // а ее иконка совпадала с иконкой «Полного вида»
        PanelCollapseButton.Visibility = v;
        StatsText.Visibility = v;
        AddServerButton.Visibility = v;
        ControlPanelButton.Visibility = v; // компактный вид и есть панель управления
        ChimerionDnsButton.Visibility = v;
        SettingsButton.Visibility = v;
        foreach (var group in PanelNavItems.Children.OfType<FrameworkElement>().Where(x => Equals(x.Tag, "navgroup"))) group.Visibility = v;
        SpeedButton.Visibility = v;
        AccountRiskButton.Visibility = v;
        UpdateTitleId();
        Watchdog.Visibility = v;
        // Компактный вид: одна кнопка подключения, плашки сервисов, таблица только со статусом, именем и пингом
        var cv = compact ? Visibility.Visible : Visibility.Collapsed;
        // В компактном виде блок ИИ-сервисов остается: три плитки с логотипом, флагом доступа и статусом, без заголовка
        VerdictCard.Visibility = Visibility.Visible;
        VerdictCard.Padding = compact ? new Thickness(6, 6, 6, 6) : new Thickness(16, 12, 16, 12);
        VerdictHeader.Visibility = v;
        CompareGrid.Visibility = Visibility.Visible;
        CompareToggle.Content = "Скрыть"; // кнопка у блока сравнения в лад с ним: блок снова раскрыт
        CompareGrid.Margin = compact ? new Thickness(0) : new Thickness(0, 12, 0, 0); // в компактном виде без шапки блока: без пустого отступа
        _compareSig = null; // плитки пересобираются с отступами текущего вида
        SelectionBar.Visibility = v;
        ColFav.Visibility = v;  // узкое окно: звездочка через меню строки
        ApplyActions.Visibility = v;
        HeaderSep.Visibility = v;
        DnsLine.Visibility = v;
        CompactConnect.Visibility = cv;
        if (compact) EnsureCompactTools();
        CompactTools.Visibility = cv;
        ConnText.MaxWidth = compact ? 380 : 300;
        // Компактный вид: карточка подключения на всю ширину, как кнопка под ней
        Grid.SetColumnSpan(ConnHost, compact ? 3 : 1);
        ConnPill.HorizontalAlignment = compact ? HorizontalAlignment.Stretch : HorizontalAlignment.Left;
        ColRefresh.Visibility = v; // в компактном виде слева от названий оставалась пустая полоса
        ConnPill.Margin = new Thickness(0);
        RootGrid.Margin = compact ? new Thickness(12) : new Thickness(20, 16, 20, 16);
        ColStatus.Width = new DataGridLength(136);
        ColStatus.Visibility = v; // в узкой колонке точка обрезалась; рабочие и так видны по цвету пинга
        ColStatus.Header = compact ? "" : "Статус"; // в узкой колонке заголовок обрезается, точка и так понятна
        ColPing.Width = compact ? new DataGridLength(130) : new DataGridLength(105);
        // Колонка «Сервер» тянется по ширине. После широкого окна она запоминала рассчитанную ширину и в компактном
        // виде выталкивала пинг за край: растяжение ставим заново, в узком окне без нижнего предела ширины
        ColServer.MinWidth = compact ? 120 : 250;
        ColServer.Width = new DataGridLength(2, DataGridLengthUnitType.Star);
        // При сужении таблица сжимала пинг до 20 px и обратно не растягивала: нижний предел ширины не дает его спрятать
        ColPing.MinWidth = compact ? 110 : 105;
        HookServerGridWidth();
        // Растяжение «Сервера» таблица пересчитывает только при смене значения ширины: то же значение ничего не меняет,
        // и колонка оставалась на минимуме с пустым местом справа. После раскладки окна сначала точная ширина, потом растяжение
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.ContextIdle, new Action(RestretchServerColumn));
        ServerGrid.RowStyle = compact ? (Style)FindResource("RowCompact") : null;
        ServerGrid.Tag = compact ? "compact" : null; // по нему строки прячут текст статуса (см. XAML)
        ModeButtonText.Text = compact ? "Полный вид" : "Компактно";
        System.Windows.Automation.AutomationProperties.SetName(ModeButton, Loc.T(ModeButtonText.Text));
        ((Controls.Icon)((StackPanel)ModeButton.Content).Children[0]).Kind = compact ? "expand" : "shrink";
        if (compact)
        {
            // В компактном виде — только рабочие серверы.
            _filterIndex = 5;
            _view?.Refresh();
            _fullBounds = new Rect(Left, Top, Width, Height);
            MinWidth = 360; MinHeight = 420;
            WindowState = WindowState.Normal;
            // Статистика — отдельной строкой под кнопкой подключения: в узкой шапке ей не хватает места
            Grid.SetRow(HeaderStats, 2); Grid.SetColumn(HeaderStats, 0); Grid.SetColumnSpan(HeaderStats, 3);
            HeaderStats.Margin = new Thickness(0, 10, 0, 0);
            HeaderStats.HorizontalAlignment = HorizontalAlignment.Center; // в компактном виде статистика по центру
            ResizeTo(485, 840, animate); // выше на строку переключателей Telegram и обхода
        }
        else
        {
            MinWidth = 1000; MinHeight = 700; // ТЗ: минимум главного окна 1000×700 DIP; таблица серверов держит свою высоту (MinHeight 160 в XAML)
            // Колонки, которые компактный вид сжимал или прятал, возвращаются к ширинам из XAML: иначе таблица
            // сохраняла сжатые ширины, и иконки обновления и звездочки обрезались
            ColRefresh.Width = new DataGridLength(52);
            ColFav.Width = new DataGridLength(40);
            Grid.SetRow(HeaderStats, 0); Grid.SetColumn(HeaderStats, 1); Grid.SetColumnSpan(HeaderStats, 1);
            HeaderStats.Margin = new Thickness(18, 0, 0, 0);
            HeaderStats.HorizontalAlignment = HorizontalAlignment.Left;
            // Фильтр снова по выбранной вкладке: компактный вид ставил «Рабочие», и при вкладке «Все» таблица
            // показывала только рабочие серверы
            _filterIndex = AllTab.IsChecked == true ? 0 : FavTab.IsChecked == true ? 6 : 5;
            _view?.Refresh();
            if (_fullBounds.Width > 0) ResizeTo(_fullBounds.Width, _fullBounds.Height, animate);
        }
        ApplyResponsive();
        ShowCompare();
        UpdateHeaderStats(); // блок «В обходе» зависит от вида окна
        if (compact) _ = RefreshTrayServicesAsync(); // компактный вид сразу проверяет сервисы
        try { Storage.Save("ui.json", new Dictionary<string, bool> { ["compact"] = compact }); } catch (Exception) { }
    }


    /// <summary>
    /// Ширина окна решает, что переносится и что скрывается. Приоритет: сначала уходят второстепенные колонки таблицы,
    /// потом шапка переносит статистику и кнопки действий на вторую строку. В компактном виде раскладку задает SetCompact.
    /// </summary>
    private void RestretchServerColumn()
    {
        if (_compact && ServerGrid.ActualWidth > 0)
        {
            // В компактном виде растяжение таблица не пересчитывала: точная ширина, все место кроме пинга и прокрутки
            var rest = ServerGrid.ActualWidth - Math.Max(ColPing.MinWidth, ColPing.Width.DisplayValue) - SystemParameters.VerticalScrollBarWidth - 6;
            ColServer.Width = new DataGridLength(Math.Max(ColServer.MinWidth, rest));
            return;
        }
        ColServer.Width = new DataGridLength(ColServer.MinWidth);
        ColServer.Width = new DataGridLength(2, DataGridLengthUnitType.Star);
    }

    private bool _serverGridHooked;
    private double _restretchedAt = -1000;
    private void HookServerGridWidth()
    {
        if (_serverGridHooked) return;
        _serverGridHooked = true;
        ServerGrid.SizeChanged += (_, e) =>
        {
            if (!e.WidthChanged) return;
            if (_compact) RestretchServerColumn();
            else ApplyResponsive();
        };
    }

    internal static (bool Services, bool Source, bool Ai, bool Stability, bool Location) ServerColumnVisibility(double width, bool full)
    {
        if (!full) return (false, false, false, false, false);
        double used = 613;
        bool Fits(double column) { if (used + column > width) return false; used += column; return true; }
        return (Fits(320), Fits(56), Fits(84), Fits(250), Fits(200));
    }

    private void ApplyResponsive()
    {
        if (ApplyActions == null || HeaderGrid == null) return;
        var w = Math.Max(0, ActualWidth - PanelSidebar.Width);
        bool full = !_compact;

        // Таблица: колонки добавляются, пока хватает ширины самой таблицы (окно минус левое меню и поля), по их
        // ширинам из XAML. Раньше пороги считались по окну без левого меню, и колонки наезжали друг на друга.
        // Всегда видны: обновить 52, звезда 40, статус 128, сервер от 250, пинг 140 (610) и запас на прокрутку 30
        double table = ServerGrid.IsVisible && ServerGrid.ActualWidth > 0
            ? ServerGrid.ActualWidth : Math.Max(0, ActualWidth - PanelSidebar.Width - 40);
        var (services, source, ai, stab, location) = ServerColumnVisibility(table, full);
        ColServices.Visibility = services ? Visibility.Visible : Visibility.Collapsed;
        ColSource.Visibility = source ? Visibility.Visible : Visibility.Collapsed;
        ColAi.Visibility = ai ? Visibility.Visible : Visibility.Collapsed;
        ColStab.Visibility = ColScore.Visibility = stab ? Visibility.Visible : Visibility.Collapsed;
        ColLocation.Visibility = location ? Visibility.Visible : Visibility.Collapsed;
        if (Math.Abs(table - _restretchedAt) > 24) { _restretchedAt = table; RestretchServerColumn(); } // заново по текущей ширине, а не по прошлой

        // Рамка «Лучшие по стабильности» справа от проверки подключения: только в полном виде и в широком окне
        TopCard.Visibility = full && w >= 1300 ? Visibility.Visible : Visibility.Collapsed;
        // Высота окна перешла порог: проверка подключения перерисовывается плотнее или полнее
        if (_denseShown != DenseCompare)
        {
            _denseShown = DenseCompare;
            _compareSig = null;
            if (_before != null || _after != null) ShowCompare(DnsSwitcher.GetActive() == null && _after == null);
        }

        if (!full) return; // компактный вид шапку раскладывает сам

        // Действия подключения идут отдельной строкой слева: статус и статистика не сжимаются кнопками.
        _navPanel ??= ApplyActions.Parent as StackPanel;
        if (ApplyActions.Parent == _navPanel && _navPanel != null)
        {
            _navPanel.Children.Remove(ApplyActions);
            HeaderGrid.Children.Add(ApplyActions);
        }
        // Широкое окно: кнопки в той же строке справа, без пустой полосы под карточкой подключения.
        // Узкое: отдельной строкой под карточкой, чтобы не сжимать статус и статистику
        bool inline = table >= 1200;
        Grid.SetRow(ApplyActions, inline ? 0 : 1);
        Grid.SetColumn(ApplyActions, inline ? 2 : 0);
        Grid.SetColumnSpan(ApplyActions, inline ? 1 : 3);
        ApplyActions.HorizontalAlignment = inline ? HorizontalAlignment.Right : HorizontalAlignment.Left;
        ApplyActions.VerticalAlignment = VerticalAlignment.Center;
        ApplyActions.Margin = inline ? new Thickness(18, 0, 0, 0) : new Thickness(0, 10, 0, 0);
        Grid.SetRow(HeaderStats, 0);
        Grid.SetColumn(HeaderStats, 1);
        Grid.SetColumnSpan(HeaderStats, 1);
        HeaderStats.Margin = new Thickness(18, 0, 0, 0);
        HeaderSep.Visibility = Visibility.Collapsed;
    }

    private StackPanel? _navPanel; // исходный контейнер кнопок действий в шапке

    /// <summary>Строки статистики в шапке справа от карточки подключения: пинг, стабильность, сервисы.</summary>
    private void UpdateHeaderStats()
    {
        var active = DnsSwitcher.GetActive();
        var bypass = UpdateBypassStat();
        HeaderStats.Visibility = Visibility.Visible;
        // Без подключения шапка не пустая: лучший пинг среди рабочих серверов, сколько их и доступ ИИ по последней проверке
        StatPingBlock.Visibility = StatSep1.Visibility = StatStabBlock.Visibility = StatSep2.Visibility = StatServicesBlock.Visibility = Visibility.Visible;
        ActiveRefresh.Visibility = active == null ? Visibility.Collapsed : Visibility.Visible;
        StatPingLabel.Text = active == null ? "Лучший пинг" : "Пинг";
        StatStabLabel.Text = active == null ? "Рабочих серверов" : "Стабильность";
        // В компактном окне блок «В обходе» не помещается в строку со статистикой подключения и переносился вниз
        if (_compact) { StatBypassBlock.Visibility = Visibility.Collapsed; bypass = false; }
        StatSep3.Visibility = bypass ? Visibility.Visible : Visibility.Collapsed;
        var snap0 = _traySnap;
        StatServices.Text = snap0 == null ? "—" : $"{snap0.Services.Count(x => x.Access.StartsWith("✓"))} из {snap0.Services.Count}";
        if (active == null)
        {
            var working = _servers.Where(x => x.Status == ServerStatus.Ok && !x.IsJunk).ToList();
            var best = working.Where(x => x.LatencyMs != null).OrderBy(x => x.LatencyMs).FirstOrDefault();
            StatPing.Text = best == null ? "—" : $"{best.PingText} мс";
            StatPingBars.Latency = best?.LatencyMs;
            StatStab.Text = working.Count.ToString();
            return;
        }
        var srv = _servers.FirstOrDefault(x => x.Id == active.ServerId);
        StatPing.Text = srv?.LatencyMs == null ? "—" : $"{srv.PingText} мс";
        StatPingBars.Latency = srv?.LatencyMs;
        StatStab.Text = srv?.Stability ?? "—";
        var snap = _traySnap;
        StatServices.Text = snap == null ? "—" : $"{snap.Services.Count(x => x.Access.StartsWith("✓"))} из {snap.Services.Count}";
    }

    /// <summary>
    /// Блок «В обходе» в шапке: сколько сайтов идет через zapret, а при обходе по адресам и сколько сетей.
    /// Возвращает, виден ли блок (обход работает).
    /// </summary>
    private bool UpdateBypassStat()
    {
        var z = _tools.OfType<ZapretTool>().First();
        var on = z.IsInstalled && z.IsRunning();
        StatBypassBlock.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        if (!on) return false;
        var (sites, nets) = z.Coverage(null); // каталог в подсчете не нужен: раньше его читали и сверяли подпись на каждое обновление шапки (аудит T-09)
        var n = new System.Globalization.CultureInfo("ru-RU").NumberFormat;
        StatBypass.Text = nets > 0 ? $"{sites.ToString("N0", n)} сайтов · {nets.ToString("N0", n)} сетей" : $"{sites.ToString("N0", n)} сайтов";
        StatBypassBlock.ToolTip = nets > 0
            ? $"zapret обходит блокировку для {sites:N0} сайтов из списков и для {nets:N0} сетей по адресам (IPSet), в том числе сайтов на Cloudflare и хостингах"
            : $"zapret обходит блокировку для {sites:N0} сайтов из списков. Обход по адресам (IPSet) выключен: его можно включить в «Инструментах»";
        return true;
    }


    /// <summary>Длительность анимации. Если в Windows выключены анимации (Специальные возможности), переход мгновенный.</summary>
    private static TimeSpan Motion(int ms) => SystemParameters.ClientAreaAnimation ? TimeSpan.FromMilliseconds(ms) : TimeSpan.Zero;

    /// <summary>Плавная смена цвета кнопки: синий «Подключить» → красный «Отключить» и обратно.</summary>
    /// <summary>
    /// Сменился язык. Текст элементов переводит Loc сам; здесь то, что вне элементов: меню трея и данные в таблице
    /// (ячейки берут текст из привязок, их перечитываем).
    /// </summary>
    private void OnLanguageChanged()
    {
        UpdateToolsTray();
        TranslateTray();
        foreach (var s in _servers) s.NotifyStability();
        _view?.Refresh();
        _compareSig = null;
        if (_before != null || _after != null) ShowCompare(DnsSwitcher.GetActive() == null && _after == null);
        _topSig = null;
        UpdateTopList();
        UpdateStats();
        if (_updateResultTimer.IsEnabled) ResetUpdateResult(null, EventArgs.Empty);
        RefreshUpdateCards();
    }

    /// <summary>Сменились цвета: части, которые окно рисует кодом, перерисовываются с новыми кистями.</summary>
    private void OnThemeChanged()
    {
        // Знак CHIMERION в значках окон и трея: полосы следуют за акцентом
        Controls.Brand.RefreshWindowIcons();
        if (_tray != null) { var old = _tray.Icon; _tray.Icon = Controls.Brand.TrayIcon(); old?.Dispose(); }
        foreach (Window w in Application.Current.Windows) Services.DarkTitle.Apply(w); // заголовок окна Windows в цвет темы
        if (!IsLoaded) return; // при запуске цвета ставятся до загрузки списка: перерисовывать еще нечего
        RefreshUpdateCards(); // карточка обновления в меню: в светлой теме оставалась темной, надпись не была видна
        RefreshDashboard();
        if (_connBrush != null) AnimateConnectColor(DnsSwitcher.GetActive() != null ? "BadSoft" : "AccentButton");
        _compareSig = null; // карточки перерисовываются, даже если данные те же: поменялись цвета
        if (_before != null || _after != null) ShowCompare(DnsSwitcher.GetActive() == null && _after == null);
        _topSig = null;
        UpdateTopList();
        UpdateStatusVisuals();
        Grid_SelectionChanged(ServerGrid, null!); // строка выбранного сервера над таблицей
        ServerGrid.Items.Refresh(); // строки заново: логотипы сервисов и цвета, взятые при создании строк
    }

    /// <summary>Точка рядом с плашкой: синяя мигает во время работы, зеленая пульсирует при подключении.</summary>
    private void UpdateStatusVisuals()
    {
        bool on = DnsSwitcher.GetActive() != null;
        string mode = _working ? "busy" : on ? "on" : "idle";
        if (mode == _dotMode) return;
        _dotMode = mode;

        ConnDot.BeginAnimation(UIElement.OpacityProperty, null);
        ConnDot.Opacity = 1;
        ConnDot.Fill = (Brush)FindResource(mode switch { "busy" => "Accent", "on" => "Ok", _ => "Idle" });
        // Пульсация точки отключается вместе с анимациями Windows. Во время подключения точка ровная: ход показывает облачко загрузки
        if (mode is "idle" or "busy" || !SystemParameters.ClientAreaAnimation) return;

        bool busy = false;
        ConnDot.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(1, busy ? 0.25 : 0.4, TimeSpan.FromSeconds(busy ? 0.5 : 1.4))
        {
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = new SineEase(),
        });
    }

    /// <summary>Заголовок уведомления Windows: «CHIMERION: Проверка сайтов», чтобы было видно, какая функция пишет.</summary>
    private static string NoticeTitle(string? feature) => feature == null ? "CHIMERION" : $"CHIMERION: {Loc.T(feature)}";

    /// <param name="feature">Какая функция сообщает («Проверка сайтов», «Мониторинг сервисов»): показывается над текстом и в заголовке уведомления Windows.</param>
    private void ShowToast(string text, string colorKey = "Ok", string? feature = null)
    {
        // Окно в трее или свернуто: уведомление в окне никто не увидит. Важное показываем значком в трее
        if (!IsVisible || WindowState == WindowState.Minimized)
        {
            if (colorKey is "Warn" or "Bad") Balloon(6000, NoticeTitle(feature), PrivacyGuard.Mask(Loc.T(text)),
                colorKey == "Bad" ? System.Windows.Forms.ToolTipIcon.Error : System.Windows.Forms.ToolTipIcon.Warning);
            return;
        }
        // Внизу одна плашка: если в облачке отмена, уведомление становится ее второй строкой
        if (_undo != null && _undoNotice != null && Services.Loading.NoticeOf(this) == _undoNotice)
        {
            _undoNotice.SetDetail(text.Replace("\n", " · "));
            return;
        }
        // Облачко занято действием или его итогом: сообщение встает в него (перед итогом), а не второй плашкой рядом
        if (Services.Loading.Note(this, text.Replace("\n", " · "), colorKey switch { "Warn" => LoadResult.Warn, "Bad" => LoadResult.Bad, _ => LoadResult.Ok }))
        {
            HideToast();
            return;
        }
        // Внизу одна панель: если видна отмена, уведомление становится ее второй строкой
        if (_undo != null && UndoBar.Visibility == Visibility.Visible)
        {
            SetUndoHint(text.Replace("\n", " · "));
            return;
        }
        var shown = _toastTimer.IsEnabled;
        // То же сообщение еще на экране: только продлеваем, без повторной анимации
        if (shown && ToastText.Text == Loc.T(text)) { _toastTimer.Stop(); _toastTimer.Start(); return; }
        // Предупреждение или ошибку не затираем сразу: следующее сообщение ждет, пока его прочтут (не дольше очереди из трех)
        if (shown && _toastKey is "Warn" or "Bad" && DateTime.Now - _toastSince < TimeSpan.FromSeconds(1.5) && colorKey == "Ok")
        {
            if (_toastQueue.Count < 3 && !_toastQueue.Contains((text, colorKey, feature))) _toastQueue.Enqueue((text, colorKey, feature));
            return;
        }
        _toastKey = colorKey;
        _toastSince = DateTime.Now;
        // Сколько держать: ошибки и длинные сообщения дольше
        _toastTimer.Interval = TimeSpan.FromSeconds(Math.Clamp(2.4 + text.Length / 30.0 + (colorKey == "Bad" ? 2.5 : colorKey == "Warn" ? 1.2 : 0), 2.8, 9));
        ToastText.Text = text;
        ToastFeature.Text = feature ?? "";
        ToastFeature.Visibility = feature == null ? Visibility.Collapsed : Visibility.Visible;
        ToastDot.Fill = (Brush)FindResource(colorKey);
        Toast.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0, 1, Motion(200)));
        ToastShift.BeginAnimation(TranslateTransform.YProperty, null);
        ToastShift.Y = 12;
        ToastShift.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(0, Motion(250))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        });
        _toastTimer.Stop();
        _toastTimer.Start();
    }

    /// <summary>Убирает уведомление справа внизу сразу: его место заняла панель отмены.</summary>
    private void HideToast()
    {
        _toastTimer.Stop();
        _toastQueue.Clear();
        Toast.BeginAnimation(UIElement.OpacityProperty, null);
        Toast.Opacity = 0;
    }

    /// <summary>Плавный переход размера окна; при запуске — сразу.</summary>
    /// <summary>
    /// Окно целиком на рабочей области экрана (без панели задач). Размер по умолчанию 1600×1040 больше экрана ноутбука,
    /// без этого низ окна с кнопками уходил за край.
    /// </summary>
    private void FitToScreen()
    {
        if (WindowState != WindowState.Normal) return;
        var area = Ui.WorkAreaOf(this); // экран окна, а не основной: окно на втором мониторе не уезжает на первый
        double w = Math.Min(Width, area.Width), h = Math.Min(Height, area.Height);
        if (w < MinWidth) MinWidth = w;
        if (h < MinHeight) MinHeight = h;
        Width = w; Height = h;
        if (double.IsNaN(Left) || Left + w > area.Right || Left < area.Left) Left = Math.Max(area.Left, area.Left + (area.Width - w) / 2);
        if (double.IsNaN(Top) || Top + h > area.Bottom || Top < area.Top) Top = Math.Max(area.Top, area.Top + (area.Height - h) / 2);
    }

    private void ResizeTo(double w, double h, bool animate)
    {
        var area = Ui.WorkAreaOf(this); // экран окна, а не основной: окно на втором мониторе не уезжает на первый
        w = Math.Min(w, area.Width);
        h = Math.Min(h, area.Height);
        if (!animate || !IsLoaded) { Width = w; Height = h; FitToScreen(); return; }
        var d = Motion(260);
        var ease = new CubicEase { EasingMode = EasingMode.EaseInOut };
        var wa = new DoubleAnimation(w, d) { EasingFunction = ease };
        wa.Completed += (_, _) => { BeginAnimation(WidthProperty, null); Width = w; };
        var ha = new DoubleAnimation(h, d) { EasingFunction = ease };
        ha.Completed += (_, _) => { BeginAnimation(HeightProperty, null); Height = h; FitToScreen(); };
        BeginAnimation(WidthProperty, wa);
        BeginAnimation(HeightProperty, ha);
        if (Content is UIElement root)
            root.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0.6, 1, Motion(260)));
    }


    private int _workDepth;

    /// <summary>Начало долгой работы. Вложенная работа (подключение во время проверки или поиска) получает
    /// токен внешней: «Стоп» по-прежнему останавливает проверку, а кнопки включаются только после конца обеих.</summary>
    private CancellationToken BeginWork()
    {
        if (_workDepth++ > 0 && _cts != null) return _cts.Token;
        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        _working = true;
        ListActions.IsEnabled = ApplyActions.IsEnabled = false;
        ApplyActions.ToolTip = "Дождитесь окончания проверки или нажмите «Стоп»"; // недоступная кнопка без причины выглядела сломанной
        StopButton.Visibility = Visibility.Visible;
        UpdateStats();
        UpdateStatusVisuals();
        return _cts.Token;
    }

    private void EndWork()
    {
        if (_workDepth > 0) _workDepth--;
        if (_workDepth > 0) return; // внешняя работа еще идет
        _working = false;
        ListActions.IsEnabled = ApplyActions.IsEnabled = true;
        ApplyActions.ToolTip = null;
        StopButton.Visibility = Visibility.Collapsed;
        UpdateStats(); // пустое состояние таблицы: «идет проверка» сменится итогом
        ProgressText.Text = "";
        UpdateStatusVisuals();
        UpdateStats();
    }
}
