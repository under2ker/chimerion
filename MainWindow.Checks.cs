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

/// <summary>Проверка серверов, лучшие по стабильности, выделение по состоянию, пинг и автоочистка</summary>
public partial class MainWindow
{
    private readonly HashSet<string> _known = new();
    private int _purgeTotal;                // сколько нерабочих убрано автоочисткой с запуска


    private string? _topSig;

    /// <summary>Лучший сервер для каждого ИИ и для всех сразу (см. ServerRanking).</summary>
    private List<ServerRanking.TopPick> PickBest()
    {
        var picks = ServerRanking.PickBest(_servers.Where(Usable), _settings.Targets.Where(t => t.Enabled).Select(t => t.Name).ToList());
        if (ProviderPick() is { } net) picks.Add(net); // общая карта: лучший у пользователей той же сети провайдера
        return picks;
    }

    /// <summary>Бейджи «лучший …» в таблице и блок «Лучшие по стабильности». Блок перестраивается, только если выбор изменился.</summary>
    private void UpdateTopList()
    {
        var picks = PickBest();

        // Лучший для всех важнее, чем лучший для одного сервиса
        foreach (var s in _servers)
        {
            var mine = picks.Where(p => p.Best == s && p.Key != "net").ToList();
            s.BestFor = mine.Count == 0 ? null
                      : mine.Any(p => p.Key == "*") ? "лучший для всех"
                      : "лучший: " + string.Join(", ", mine.Select(p => p.Title));
        }

        // Флаг грузится позже выбора: его появление тоже повод перестроить блок
        var sig = string.Join("|", picks.Select(p => $"{p.Key}:{p.Best?.Id}:{p.Stability}:{p.Best?.ServiceChecks}:{p.Best?.LatencyMs}:{p.Best?.IsConnected}:{p.Best?.Flag != null}"));
        if (sig == _topSig) return;
        _topSig = sig;
        BuildTopRows(picks);
    }

    /// <summary>
    /// Рамка «Лучшие по стабильности» справа от проверки подключения: заголовок и по строке на категорию.
    /// В строке: логотип, для кого и сервер с флагом; справа стабильность по сервису крупно, ниже пинг и число проверок.
    /// </summary>
    private void BuildTopRows(List<ServerRanking.TopPick> picks)
    {
        // Один и тот же сервер лучший у каждого сервиса и для всех сразу: одна строка вместо четырех одинаковых
        var star = picks.FirstOrDefault(p => p.Key == "*");
        var singles = picks.Where(p => p.Key is not ("*" or "net")).ToList();
        if (star?.Best != null && singles.Count > 1 && singles.All(p => p.Best == star.Best))
            picks = picks.Where(p => p.Key is "*" or "net").Select(p => p.Key == "*" ? p with { Title = string.Join(", ", singles.Select(x => x.Title)) } : p).ToList();
        Brush B(string k) => (Brush)FindResource(k);
        TopRows.Children.Clear();
        TopRows.Children.Add(new TextBlock { Text = "Лучшие по стабильности", Style = (Style)FindResource("H2") });
        TopRows.Children.Add(new TextBlock
        {
            Text = "по проверкам для каждого сервиса · щелчок выбирает сервер в таблице", Foreground = B("Muted"), FontSize = 12.5,
            Margin = new Thickness(0, 2, 0, 4),
            TextWrapping = TextWrapping.Wrap, // в узком окне подпись обрезалась («...сервер в таблиц», аудит UI-06)
        });

        if (picks.All(p => p.Best == null))
        {
            TopRows.Children.Add(new TextBlock
            {
                Text = "Пока нет данных. Список заполнится после проверки серверов: кнопка «Перепроверить».",
                Foreground = B("Muted"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0),
            });
            return;
        }

        for (int i = 0; i < picks.Count; i++)
        {
            var p = picks[i];
            var g = new Grid();
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(44) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            // Логотип сервиса; у «Все три» три маленьких логотипа
            var logos = (p.Key is "*" or "net" ? _settings.Targets.Where(t => t.Enabled).Select(t => AiLogo(t.Name)) : new[] { AiLogo(p.Key) })
                .Where(l => l != null).ToList();
            var logoPanel = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center,
                                             HorizontalAlignment = HorizontalAlignment.Center }; // одиночный и тройной по одной оси
            int size = logos.Count > 1 ? 12 : 20;
            foreach (var logo in logos)
                logoPanel.Children.Add(new Image { Source = logo, Width = size, Height = size, Margin = new Thickness(0, 0, logos.Count > 1 ? 2 : 0, 0), Stretch = Stretch.Uniform });
            g.Children.Add(logoPanel);

            // Для кого и сервер
            var mid = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            mid.Children.Add(new TextBlock { Text = p.Title, Foreground = B("Muted"), FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis });
            var server = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 1, 0, 0) };
            if (p.Best is { } s)
            {
                if (s.Flag != null)
                    server.Children.Add(new Image { Source = s.Flag, Width = 18, Height = 12, Margin = new Thickness(0, 0, 6, 0), Stretch = Stretch.Uniform, VerticalAlignment = VerticalAlignment.Center });
                server.Children.Add(new TextBlock { Text = s.ShortName, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 270, VerticalAlignment = VerticalAlignment.Center });
                if (s.IsConnected) // точка, а не слово: в узкой рамке подпись обрезалась
                    server.Children.Add(new System.Windows.Shapes.Ellipse { Width = 7, Height = 7, Fill = B("Lime"), Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, ToolTip = "Сейчас подключен" });
            }
            else server.Children.Add(new TextBlock { Text = "нет рабочего сервера", Foreground = B("Muted") });
            mid.Children.Add(server);
            Grid.SetColumn(mid, 1);
            g.Children.Add(mid);

            // Стабильность по сервису крупно, ниже пинг и число проверок
            if (p.Best is { } b)
            {
                var right = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 0, 0) };
                right.Children.Add(new TextBlock
                {
                    Text = $"{p.Stability}%", FontSize = 16, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Right,
                    Foreground = p.Stability >= 90 ? B("Ok") : p.Stability >= 60 ? B("Warn") : B("Bad"),
                });
                right.Children.Add(new TextBlock
                {
                    Text = p.Sub ?? (b.LatencyMs is { } ms ? $"{ms} мс · " : "") + $"{b.ServiceChecks} пров.",
                    Foreground = B("Muted"), FontSize = 12, HorizontalAlignment = HorizontalAlignment.Right,
                });
                Grid.SetColumn(right, 2);
                g.Children.Add(right);
            }

            var row = new Border
            {
                Child = g, Padding = new Thickness(8, 2, 8, 2), CornerRadius = new CornerRadius(8),
                Background = Brushes.Transparent, Tag = p.Best, Cursor = p.Best != null ? Cursors.Hand : null,
                ToolTip = p.Best == null ? null
                    : p.Key == "net" ? $"{p.Best.DisplayName}\n{p.Best.Address}\nУ пользователей CHIMERION в вашей сети провайдера работает в {p.Stability}% проверок за сутки ({p.Sub})\nЩелчок выбирает сервер в списке"
                    : $"{p.Best.DisplayName}\n{p.Best.Address}\nСтабильность по сервису {p.Stability}% за {p.Best.ServiceChecks} проверок\nЩелчок выбирает сервер в списке",
            };
            row.MouseEnter += (_, _) => row.Background = B("Surface2");
            row.MouseLeave += (_, _) => row.Background = Brushes.Transparent;
            row.MouseLeftButtonUp += TopRow_Click;
            if (p.Best != null) row.Keyboard(() => TopRow_Click(row, null!), $"{p.Title}: {p.Best.DisplayName}");
            // Тонкая линия между строками
            TopRows.Children.Add(i == 0 ? row : new Border
            {
                BorderBrush = B("Border"), BorderThickness = new Thickness(0, 1, 0, 0), Padding = new Thickness(0, 2, 0, 0),
                Margin = new Thickness(0, 2, 0, 0), Child = row,
            });
        }
    }

    private void TopRow_Click(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: DnsServer s }) return;
        ServerGrid.SelectedItem = s;
        ServerGrid.ScrollIntoView(s);
        ServerGrid.Focus();
    }


    private async void Fetch_Click(object sender, RoutedEventArgs e)
    {
        // Источники правят в settings.json руками: перечитываем файл, чтобы правка подхватилась без перезапуска
        if (!_settings.Sources.Any(s => s.Enabled)) _settings = LoadSettings();
        if (!_settings.Sources.Any(s => s.Enabled))
        {
            Log("Нет включенных источников. Откройте «Данные» → settings.json, добавьте адреса в sources с enabled: true, сохраните файл и нажмите «Найти новые серверы» еще раз.");
            ShowToast("Нет включенных источников: как добавить, написано в журнале", "Warn");
            return;
        }
        var ct = BeginWork();
        using var load = Loading.Begin(this, "Ищу новые серверы…", "Ищу…", "Обхожу сайты-источники");
        string? loadResult = null;
        var loadKind = LoadResult.Ok;
        int purgeStart = _purgeTotal;
        // В списке нет ни одного настоящего сервера, а метки мусора не пускают найденные обратно: поиск ничего бы не добавил
        if (!_servers.Any(s => !s.IsPromo) && _junk.Count > 0)
        {
            _junk.Clear();
            try { Storage.Save(JunkFile, _junk); } catch (Exception) { }
            Log("Список пуст: метки мусора сняты, чтобы поиск мог вернуть серверы");
        }
        // Строка прогресса обновляется не на каждой странице: счетчик времени показывает, что поиск идет
        var clock = System.Diagnostics.Stopwatch.StartNew();
        string lastProgress = "";
        var beat = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        beat.Tick += (_, _) => { if (lastProgress.Length > 0) ProgressText.Text = $"{lastProgress} · {clock.Elapsed.ToString(@"m\:ss")}"; };
        beat.Start();
        try
        {
            Log("Ищу серверы в источниках…");
            var added = new List<DnsServer>();
            var progress = new Progress<SourceParser.CrawlProgress>(p =>
            {
                // Облачко: страниц пройдено из известных сейчас (очередь растет, поэтому доля, а не «из»)
                load.Percent((double)p.Pages / Math.Max(1, p.Pages + p.Queued));
                load.Detail($"Страниц {p.Pages}, найдено {p.Found}, новых {added.Count}");
                lastProgress = $"Страниц {p.Pages}/{p.MaxPages} · в очереди {p.Queued} · найдено {p.Found} · новых {added.Count} · ошибок {p.Errors} · {p.Current}";
                ProgressText.Text = lastProgress;
            });
            // Найденные серверы проверяются сразу, пока поиск продолжается, а не после всего обхода.
            // Одновременно не больше трети обычного числа проверок: обход тоже занимает сеть, а перегрузка дала бы
            // ложные таймауты
            var checker = new ServerChecker(_settings);
            using var checkGate = new SemaphoreSlim(Math.Clamp(_settings.Parallelism / 3, 4, 12));
            var checks = new List<Task>();
            int checkedCount = 0;
            async Task CheckFoundAsync(DnsServer srv)
            {
                try
                {
                    await checkGate.WaitAsync(ct);
                    try { await checker.CheckAsync(srv, ct); }
                    finally { checkGate.Release(); }
                }
                catch (OperationCanceledException) { }
                catch (Exception ex) { Log($"Проверка {srv.DisplayName}: {ex.GetBaseException().Message}"); }
                finally { Interlocked.Increment(ref checkedCount); }
            }

            // Найденные адреса появляются в таблице сразу.
            void OnFound(DnsServer s) => Dispatcher.InvokeAsync(() =>
            {
                // Сервер из мусора, найденный снова через сутки и позже, проверяем заново: мог не пройти проверку
                // из-за сбоя сети. Свежий мусор (меньше суток) пропускаем
                if (_junk.TryGetValue(s.Key, out var junkAt) && DateTime.Now - junkAt < TimeSpan.FromHours(24)) return;
                if (!_known.Add(s.Key)) return;
                _junk.Remove(s.Key);
                s.JustAdded = true;
                _servers.Add(s);
                _ = ClearJustAddedLaterAsync(s);
                added.Add(s);
                checks.Add(CheckFoundAsync(s));
            });

            // Страницы, откуда пришли рабочие серверы: обходим первыми, там же появляются новые адреса
            // Не только сейчас рабочие, но и те, что хоть раз отвечали: страница, где они нашлись, дает новые адреса рядом
            var seeds = _servers.Where(x => (x.Status is ServerStatus.Ok or ServerStatus.Partial || x.ChecksOk > 0) && !string.IsNullOrEmpty(x.SourceUrl))
                                .GroupBy(x => x.SourceUrl!).OrderByDescending(g => g.Count()).Select(g => g.Key).Take(40).ToList();
            var found = await SourceParser.FetchAllAsync(_settings, Log, progress, OnFound, ct, seeds);
            await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Background); // дождаться добавления
            Log($"Готово: найдено {found.Count}, новых {added.Count}");
            SaveServers();

            if (checks.Count > 0)
            {
                // Обход закончен: ждем проверки, которые еще идут
                var all = Task.WhenAll(checks.ToArray());
                while (!all.IsCompleted)
                {
                    lastProgress = $"Проверка найденных: {Volatile.Read(ref checkedCount)} из {checks.Count}";
                    ProgressText.Text = lastProgress;
                    if (load.Content.Title != "Проверяю найденные…") load.Stage("Проверяю найденные…", "Новые серверы с сайтов", "Проверяю…");
                    load.Progress(Volatile.Read(ref checkedCount), checks.Count);
                    await Task.WhenAny(all, Task.Delay(500));
                }
                await FinishChecksAsync(added, before: null);
                DropDeadNewcomers(added);
            }
            _ = ResolveLocationsAsync();
            int purged = _purgeTotal - purgeStart;
            if (added.Count > 0 || purged > 0)
                ShowToast($"Найдено {added.Count} новых, убрано {purged} нерабочих");
            // Сообщение выше и есть итог поиска: облачко не повторяет его второй строкой
            loadResult = added.Count > 0 || purged > 0 ? null : "Новых серверов нет";
        }
        catch (OperationCanceledException) { Log("Поиск остановлен"); (loadResult, loadKind) = ("Поиск остановлен", LoadResult.Cancel); }
        catch (Exception) { (loadResult, loadKind) = ("Поиск прервался", LoadResult.Bad); throw; }
        finally { beat.Stop(); EndWork(); load.Done(loadResult, loadKind); }
    }


    /// <summary>
    /// После поиска: найденные серверы, не ответившие при первой проверке, в список не попадают. Они уходят в метки мусора
    /// на сутки (если поиск найдет их снова позже, их проверят заново). Список целиком не опустошаем.
    /// </summary>
    private void DropDeadNewcomers(List<DnsServer> added)
    {
        var dead = ServerListGuard.DeadNewcomers(added, DnsSwitcher.GetActive()?.ServerId);
        if (dead.Count == 0) return;
        if (ServerListGuard.WouldEmptyList(_servers, dead.Count)) return;
        foreach (var s in dead) { _known.Remove(s.Key); _junk[s.Key] = DateTime.Now; }
        try { Storage.Save(JunkFile, _junk); } catch (Exception) { }
        _purgeTotal += dead.Count;
        // Без DeferRefresh: таблица уже на экране, и WPF не позволяет менять позицию Current при отложенном обновлении
        // (так упало в первом варианте). Автоочистка при запуске откладывает обновление только пока окно не показано
        foreach (var s in dead) _servers.Remove(s);
        SaveServers();
        Log($"Из найденных не ответили при первой проверке {dead.Count}: в список не добавлены, повторно их проверят не раньше чем через сутки");
    }

    private async void CheckAll_Click(object sender, RoutedEventArgs e) =>
        await RunChecksAsync(_view!.Cast<DnsServer>().ToList());

    private async void CheckSelected_Click(object sender, RoutedEventArgs e) =>
        await RunChecksAsync(ServerGrid.SelectedItems.Cast<DnsServer>().ToList());

    private void SpeedTest_Click(object sender, RoutedEventArgs e) =>
        SpeedWindow.Show(_settings, _servers.FirstOrDefault(s => s.Id == DnsSwitcher.GetActive()?.ServerId), _after ?? _before, Log);

    private void Quality_Click(object sender, RoutedEventArgs e) =>
        QualityWindow.Show(this, _servers.Where(s => !s.IsPromo).ToList(), ServerGrid.SelectedItem is DnsServer { IsPromo: false } picked ? picked : null);

    private bool _speedBusy;

    /// <summary>
    /// Измерение скорости DNS у выбранных серверов (не больше десяти за раз): по очереди, чтобы они не мешали друг другу.
    /// Итог пишется в журнал, в строку выбранного сервера и в список, пинг и статус не меняются.
    /// </summary>
    private async void MeasureSpeed_Click(object sender, RoutedEventArgs e)
    {
        var picked = ServerGrid.SelectedItems.Cast<DnsServer>().Where(s => !s.IsPromo && s.Status != ServerStatus.Checking).Take(10).ToList();
        if (picked.Count == 0) { ShowToast("Выберите сервер в таблице", "Warn"); return; }
        if (_speedBusy) { ShowToast("Измерение уже идет", "Warn"); return; }
        _speedBusy = true;
        var checker = new ServerChecker(_settings);
        using var load = Loading.Begin(this, "Измеряю скорость DNS…", "Измеряю…");
        try
        {
            int n = 0;
            foreach (var s in picked)
            {
                n++;
                ProgressText.Text = $"Измеряю скорость DNS: {s.ShortName} ({n} из {picked.Count})";
                load.Detail(s.ShortName);
                if (picked.Count > 1) load.Progress(n - 1, picked.Count);
                SpeedResult r;
                try { r = await SpeedTest.MeasureAsync((host, ct) => checker.ResolveViaAsync(s, host, ct), CancellationToken.None); }
                catch (Exception ex) { Log($"Скорость DNS «{s.ShortName}»: не удалось измерить: {ex.Message}"); continue; }
                s.SpeedMs = r.Ok == 0 ? null : r.MedianMs;
                s.SpeedSummary = r.Summary;
                s.SpeedAt = DateTime.Now;
                Log($"Скорость DNS «{s.ShortName}»: {r.Summary}");
            }
            SaveServers();
            Grid_SelectionChanged(ServerGrid, null!);
            ShowToast(picked.Count == 1 ? $"{picked[0].ShortName}: {picked[0].SpeedSummary}" : $"Скорость DNS измерена у {picked.Count} серверов, итоги в журнале",
                picked.All(p => p.SpeedMs != null) ? "Ok" : "Warn");
            load.Done(); // итог уже в сообщении выше: облачко покажет его, не повторяя
        }
        finally { _speedBusy = false; ProgressText.Text = ""; }
    }

    /// <summary>Меню у «Перепроверить»: полная, глубокая или только один сервис.</summary>
    /// <summary>Выделить в таблице серверы по состоянию. Нерабочие скрыты фильтром «Рабочие», поэтому показываем все.</summary>
    private void SelectWhere(Func<DnsServer, bool> match, string what)
    {
        var list = _servers.Where(s => s.Status != ServerStatus.Checking && match(s)).ToList();
        if (list.Count == 0) { ShowToast($"{what}: таких серверов нет", "Warn"); return; }
        if (AllTab.IsChecked != true) { AllTab.IsChecked = true; SearchBox.Clear(); _view?.Refresh(); }
        ServerGrid.SelectedItems.Clear();
        foreach (var s in list) ServerGrid.SelectedItems.Add(s);
        ServerGrid.ScrollIntoView(list[0]);
        ServerGrid.Focus();
        ShowToast($"{what}: выделено {list.Count}. Del удаляет, «Проверить» в меню перепроверяет");
    }

    private void SelectBad_Click(object sender, RoutedEventArgs e) =>
        SelectWhere(s => s.Status == ServerStatus.Fail && DnsSwitcher.GetActive()?.ServerId != s.Id, "Нерабочие");
    private void SelectPartial_Click(object sender, RoutedEventArgs e) => SelectWhere(s => s.Status == ServerStatus.Partial, "Частично рабочие");
    private void SelectOk_Click(object sender, RoutedEventArgs e) => SelectWhere(s => s.Status == ServerStatus.Ok, "Рабочие");
    private void SelectAllRows_Click(object sender, RoutedEventArgs e) => ServerGrid.SelectAll();
    private void SelectNone_Click(object sender, RoutedEventArgs e) => ServerGrid.UnselectAll();

    private void RecheckMenu_Click(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu { PlacementTarget = RecheckMenuButton, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        MenuItem Item(string header, string hint, ServerChecker.CheckOptions opt)
        {
            var mi = new MenuItem { Header = header, ToolTip = hint };
            mi.Click += async (_, _) => await RunChecksAsync(_view!.Cast<DnsServer>().ToList(), opt);
            return mi;
        }
        menu.Items.Add(Item("Полная проверка", "API и сайт каждого сервиса, один проход", ServerChecker.CheckOptions.Full));
        menu.Items.Add(Item("Глубокая проверка", "Три прохода подряд; у каждого сервиса проверяются все адреса: сайт, вход, CDN",
            new ServerChecker.CheckOptions(Deep: true)));
        menu.Items.Add(new Separator());
        foreach (var t in _settings.Targets.Where(t => t.Enabled))
        {
            var mi = Item($"Только {t.Name}", $"Проверить только {t.Name}. Статусы остальных сервисов остаются, стабильность не меняется",
                new ServerChecker.CheckOptions(Only: new[] { t.Name }));
            if (AiLogo(t.Name) is { } logo) mi.Icon = new Image { Source = logo, Width = 14, Height = 14 };
            menu.Items.Add(mi);
        }
        menu.IsOpen = true;
    }

    /// <param name="quiet">Плановая проверка при запуске: облачко загрузки ее не показывает (ее никто не ждет).</param>
    private async Task RunChecksAsync(List<DnsServer> list, ServerChecker.CheckOptions? options = null, bool quiet = false)
    {
        var opt = options ?? ServerChecker.CheckOptions.Full;
        list = list.Where(s => !s.IsPromo).ToList(); // у рекламной строки нет адресов: проверять нечего
        if (list.Count == 0) { Log("Нечего проверять"); return; }
        if (CurrentDns.Text.Contains("127.0.0.1") || CurrentDns.Text.Contains("::1"))
            Log("ВНИМАНИЕ: системный DNS указывает на 127.0.0.1, похоже, включен VPN или прокси-клиент. " +
                "ИИ может открываться и без Smart DNS, поэтому результаты проверки будут завышены. Отключите VPN на время проверки.");
        var ct = BeginWork();
        var before = SnapshotCounters(list);
        var checker = new ServerChecker(_settings, opt);
        // Облачко загрузки: «Проверяю серверы… 8 из 24», в конце итог. Один сервер: без счетчика
        var load = quiet ? null : Loading.Begin(this, list.Count == 1 ? "Проверяю сервер…" : opt.Deep ? "Глубоко проверяю серверы…" : "Проверяю серверы…", "Проверяю…",
            list.Count == 1 ? list[0].DisplayName : opt.Only != null ? "Только " + string.Join(", ", opt.Only) : "Проверяю ответы нейросетей");
        if (list.Count > 1) load?.Progress(0, list.Count);
        bool stopped = false;
        var progress = new Progress<int>(n =>
        {
            ProgressText.Text = $"Проверено {n} из {list.Count} · работают {list.Count(s => s.Status == ServerStatus.Ok)}";
            if (list.Count > 1) load?.Progress(n, list.Count);
            _statsTimer.Start();
        });
        var mode = opt.Deep ? "глубокая проверка" : opt.Only != null ? "только " + string.Join(", ", opt.Only) : "проверка";
        Log($"{char.ToUpper(mode[0]) + mode[1..]} {list.Count} серверов…");
        try
        {
            for (int round = 1; round <= opt.Rounds; round++)
            {
                if (opt.Rounds > 1) Log($"Проход {round} из {opt.Rounds}");
                await checker.CheckManyAsync(list, progress, ct);
            }
        }
        catch (OperationCanceledException) { Log("Проверка остановлена"); stopped = true; }
        catch { load?.Done("Проверка прервалась", LoadResult.Bad); throw; } // облачко не остается висеть
        finally
        {
            EndWork();
        }
        int ok =list.Count(s => s.Status is ServerStatus.Ok or ServerStatus.Partial);
        var (doneText, doneKind) = stopped ? ("Проверка остановлена", LoadResult.Cancel)
            : list.Count == 1 ? (ok == 1 ? "Сервер работает" : "Сервер не ответил", ok == 1 ? LoadResult.Ok : LoadResult.Bad)
            : ($"Работают {ok} из {list.Count}", ok > 0 ? LoadResult.Ok : LoadResult.Bad);
        // Проверка одного сервиса выстраивает список по нему, полная и глубокая — для всех сервисов
        var focus = opt.Only is { Count: 1 } only ? only.First() : null;
        // Итог в облачке — после автоочистки: сначала «Убрано нерабочих серверов» с отменой, затем итог проверки
        try
        {
            if (focus != _rankFor) SetRankFocus(focus);
            await FinishChecksAsync(list, before, opt.Only);
        }
        finally { load?.Done(doneText, doneKind); }
        if (focus != null)
        {
            // Наверх списка — лучший для этого сервиса
            var top = _view?.Cast<DnsServer>().FirstOrDefault(s => !s.IsConnected && s.Chips.Any(c => c.Name == focus && c.State == "ok"));
            if (top != null) { ServerGrid.SelectedItem = top; ServerGrid.ScrollIntoView(top); }
        }
    }

    private static Dictionary<DnsServer, CheckSnapshot> SnapshotCounters(IEnumerable<DnsServer> list) =>
        list.ToDictionary(s => s, CheckSnapshot.Take);

    /// <summary>
    /// После пакетной проверки: сохранение, итог, автоочистка. Защита от ложного карантина: если сети нет
    /// или разом перестала отвечать большая часть серверов, которые до проверки работали (от 5 штук и от 60%),
    /// это сбой сети, а не серверов. Тогда автоочистка пропускается, а счетчики стабильности этой проверки
    /// откатываются, чтобы следующая проверка не отправила рабочие серверы в мусор.
    /// </summary>
    /// <param name="only">Проверялись только эти сервисы: в общую карту уходят только они (аудит CR-06)</param>
    private async Task FinishChecksAsync(List<DnsServer> list, Dictionary<DnsServer, CheckSnapshot>? before, IReadOnlyCollection<string>? only = null)
    {
        bool networkUp = await SystemCheck.NetworkUpAsync();
        var wereWorking = before?.Where(kv => kv.Value.Status is ServerStatus.Ok or ServerStatus.Partial).Select(kv => kv.Key).ToList() ?? new();
        int broke = wereWorking.Count(s => s.Status == ServerStatus.Fail);
        bool outage = !networkUp || (wereWorking.Count >= 5 && broke * 100 / wereWorking.Count >= 60);
        // Работающий VPN ведет запросы проверки через себя: часть VPN блокирует обращения к чужим DNS (защита от утечек),
        // и все серверы выглядели бы нерабочими. Такую проверку не засчитываем и мусор по ней не убираем
        var vpns = SystemCheck.ActiveVpns();
        bool vpnSkewed = vpns.Count > 0 && !outage;
        outage |= vpnSkewed;
        // Ни один сервер не ответил, хотя до проверки «работавших» не было (защита выше тогда молчит): сеть пускает в интернет,
        // но не к чужим DNS. Иначе все серверы за две проверки ушли бы в мусор, а поиск не принимал бы их 14 дней
        bool noneAnswered = !outage && ServerListGuard.NoneAnswered(list);
        outage |= noneAnswered;

        if (outage)
        {
            // Найденные поиском серверы проверены впервые: их неудачу тоже не засчитываем
            // и их статус «Не работает» тоже: сбой сети не показатель сервера, пусть остаются непроверенными
            if (before == null)
                foreach (var s in list) { s.ChecksTotal = 0; s.ChecksOk = 0; s.FailStreak = 0; s.TrimHistory(0); s.Status = ServerStatus.Unknown; s.LastError = null; s.NotifyStability(); }
            foreach (var (s, c) in before ?? new()) c.Restore(s); // сбой сети не пишем ни в стабильность, ни в историю
            if (vpnSkewed)
            {
                Log($"Во время проверки работал VPN ({string.Join(", ", vpns)}): запросы шли через него, и результат может не совпадать с тем, " +
                    "что будет без VPN. Автоочистка пропущена, стабильность не изменена. Выключите VPN и нажмите «Перепроверить»");
                ShowToast("Работал VPN: проверка не засчитана, серверы не в мусоре, показаны прошлые результаты", "Warn");
            }
            else if (noneAnswered)
            {
                Log($"Ни один из {list.Count(s => s.Status == ServerStatus.Fail)} проверенных серверов не ответил: похоже, запросы к чужим DNS блокирует " +
                    "фаервол, антивирус, VPN или сеть. Список не тронут, стабильность не изменена. Проверьте это и нажмите «Перепроверить»");
                ShowToast("Ни один сервер не ответил: список не тронут, проверьте фаервол, антивирус и VPN", "Warn");
            }
            else Log(networkUp
                ? $"Похоже на сбой сети: из {wereWorking.Count} работавших серверов разом перестали отвечать {broke}. Автоочистка пропущена, стабильность не изменена. Проверьте сеть и нажмите «Перепроверить»"
                : "Сеть пропала во время проверки. Автоочистка пропущена, стабильность не изменена. Когда сеть вернется, нажмите «Перепроверить»");
            if (!vpnSkewed && !noneAnswered) ShowToast("Похоже на сбой сети: серверы не в мусоре, показаны прошлые результаты", "Warn");
        }

        SaveServers();
        if (!outage) CrowdCollect(list.Where(s => s.LastChecked > DateTime.Now.AddMinutes(-30)), only); // в общую карту, если согласились
        _ = ResolveLocationsAsync();      // после проверки появился адрес прокси — определим его страну
        ApplyFocusRanks();                // порядок «лучшие для сервиса» по свежим результатам
        _view?.Refresh();
        Log($"Итог: работают {list.Count(s => s.Status == ServerStatus.Ok)}, " +
            $"частично {list.Count(s => s.Status == ServerStatus.Partial)}, " +
            $"не работают {list.Count(s => s.Status == ServerStatus.Fail)}");
        // Сразу после входа в Windows сеть и DNS поднимаются не мгновенно: неудача первой проверки еще ничего
        // не значит, а серверов в ней мало для распознавания сбоя. Мусор уберет следующая проверка
        if (!outage && AutoStart.StartedHidden && DateTime.Now - _startedAt < TimeSpan.FromMinutes(2))
            Log("Автоочистка отложена: проверка сразу после запуска Windows");
        else if (!outage) AutoPurge();
        SelectBest();
        _ = EnrichReputationAsync(); // репутация адресов выхода у лучших: плохие не попадут в лучшие и в замену
    }

    private void Stop_Click(object sender, RoutedEventArgs e) => _cts?.Cancel();

    /// <summary>Стартовый список CHIMERION с GitHub (подписанный): новые серверы добавляются и проверяются вместе с остальными.</summary>
    private async Task MergeRemoteCatalogAsync()
    {
        try
        {
            if (await RemoteCatalog.LoadAsync() is not { } cat) return;
            int added = 0;
            foreach (var c in RemoteCatalog.Servers(cat))
                if (!_junk.ContainsKey(c.Key) && _known.Add(c.Key)) { _servers.Add(c); added++; }
            if (added == 0) return;
            Log($"Список CHIMERION от {cat.Updated}: добавлено серверов {added}, сейчас проверю");
            SaveServers();
        }
        catch (Exception ex) { Log("Список CHIMERION не загрузился: " + ex.Message); }
    }


    /// <summary>Кнопка в строке: полная проверка этого сервера (сервисы и пинг).</summary>
    private async void RowRefresh_Click(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is DnsServer { IsPromo: false } s) await CheckOneAsync(s, null);
    }

    /// <summary>Обновить подключенный сервер: кнопка в шапке, значок крутится, пока идет проверка.</summary>
    private async void ActiveRefresh_Click(object sender, RoutedEventArgs e)
    {
        var active = DnsSwitcher.GetActive();
        var s = active == null ? null : _servers.FirstOrDefault(x => x.Id == active.ServerId);
        if (s != null) await CheckOneAsync(s, ActiveRefreshIcon);
    }

    /// <summary>
    /// Проверка одного сервера. Только эта строка: без общего прогресса сверху и без пересортировки списка.
    /// Состояние в самой строке (статус Checking); ход и итог показывает облачко загрузки внизу окна.
    /// </summary>
    private async Task CheckOneAsync(DnsServer s, System.Windows.Shapes.Path? icon)
    {
        if (s.Status == ServerStatus.Checking) return;
        using var load = Loading.Begin(this, "Проверяю сервер…", "Проверяю…", s.DisplayName);
        try
        {
            await new ServerChecker(_settings).CheckAsync(s, CancellationToken.None);
            bool ok = s.Status is ServerStatus.Ok or ServerStatus.Partial;
            load.Done(ok ? $"{s.DisplayName}: работает" : $"{s.DisplayName}: не ответил", ok ? LoadResult.Ok : LoadResult.Bad);
        }
        catch (Exception ex)
        {
            Log($"Обновление «{s.Name}» не удалось: {ex.Message}");
            load.Done("Проверка не удалась", LoadResult.Bad);
        }
        SaveServers();
        UpdateHeaderStats();
        Grid_SelectionChanged(this, null!);
    }

    /// <summary>Пинг серверов в таблице: тот же DNS-запрос, что и при проверке. Раз в N минут из настроек.</summary>
    private bool _pinging;
    private int _pingRound;
    private readonly DispatcherTimer _pingTimer = new() { Interval = TimeSpan.FromMinutes(10) };

    /// <summary>Мертвые и еще не проверенные серверы пингуются в этот раз реже остальных (аудит CR-14).</summary>
    internal const int RarePingEvery = 6;

    /// <summary>
    /// Кого пинговать в этот раз (аудит CR-14). Раньше каждый раз пинговался весь список, и на мертвый сервер уходило
    /// до 7,5 таймаута: при сотнях серверов пинг шел почти без перерыва. Теперь каждый раз — рабочие, частично рабочие,
    /// избранные (по ним предупреждение «перестал отвечать») и подключенный; остальные — каждый RarePingEvery-й раз,
    /// начиная с первого, чтобы оживший сервер все равно получил свежий пинг.
    /// </summary>
    internal static List<DnsServer> PingTargets(IEnumerable<DnsServer> servers, Guid? activeId, int round) =>
        servers.Where(s => !s.IsPromo && s.Status != ServerStatus.Checking &&
                           (s.Status is ServerStatus.Ok or ServerStatus.Partial || s.IsFavorite || s.Id == activeId || round % RarePingEvery == 0))
               .ToList();

    private async Task RefreshPingsAsync()
    {
        if (_pinging) return;
        var list = PingTargets(_servers, DnsSwitcher.GetActive()?.ServerId, _pingRound++);
        if (list.Count == 0) return;
        _pinging = true;
        var checker = new ServerChecker(_settings);
        var results = new ConcurrentBag<(DnsServer Server, (long Median, long? Jitter) Ping)>();
        try
        {
            await Parallel.ForEachAsync(list, new ParallelOptions { MaxDegreeOfParallelism = 8 }, async (s, ct) =>
            {
                var ping = await checker.MeasurePingAsync(s, ct).ConfigureAwait(false);
                if (ping is { } p) results.Add((s, p));
            });
            // После await мы снова в потоке интерфейса: свойства трогаем без диспетчера
            foreach (var (s, p) in results)
            {
                s.LatencyMs = p.Median;
                s.JitterMs = p.Jitter;
            }
            CheckFavorites(results.Select(r => r.Server).ToHashSet());
            UpdateHeaderStats();
            Grid_SelectionChanged(this, null!); // строка выбранного сервера под таблицей тоже показывает пинг
            var active = DnsSwitcher.GetActive();
            if (active != null)
            {
                var srv = _servers.FirstOrDefault(x => x.Id == active.ServerId);
                UpdateTray(srv, srv?.ShortName ?? DnsServer.Clip(active.Name));
            }
        }
        catch (Exception ex)
        {
            Log("Обновление пинга не удалось: " + ex.Message);
        }
        finally
        {
            _pinging = false;
        }
    }


    private const string JunkFile = "junk.json";
    /// <summary>Удаленные серверы (ключ → когда). 14 дней их не добавляем снова — ни из каталога, ни из парсера.</summary>
    private Dictionary<string, DateTime> _junk = new();

    /// <summary>
    /// Убирает мусор без участия пользователя: обычные DNS и заглушки сразу; серверы, которые не подменяют
    /// адреса ИИ (это обычный DNS) — после первой проверки; нерабочие — после 2 неудач подряд.
    /// Текущий подключенный сервер не трогаем никогда.
    /// </summary>
    /// <summary>Серверы, возвращенные отменой автоочистки: до перезапуска программы они не убираются снова.</summary>
    private readonly HashSet<Guid> _purgeKeep = new();
    private readonly DateTime _startedAt = DateTime.Now;

    private int AutoPurge(bool silent = false)
    {
        var activeId = DnsSwitcher.GetActive()?.ServerId;
        var junk = _servers.Where(s => s.Id != activeId && s.Status != ServerStatus.Checking && !_purgeKeep.Contains(s.Id) && !s.Manual &&
                                       (SourceParser.IsNoise(s) || s.IsJunk)).ToList();
        if (junk.Count == 0) return 0;
        // Нельзя оставить список без серверов: пустой список хуже мертвого, а вернуть серверы потом мешают метки мусора
        if (ServerListGuard.WouldEmptyList(_servers, junk.Count))
        {
            if (!silent) Log($"Автоочистка пропущена: все {junk.Count} серверов нерабочие, список остался бы пустым");
            return 0;
        }
        // Для отмены: места в списке и прежние отметки в мусоре
        var undoInfo = junk.Select(s => (Server: s, Index: _servers.IndexOf(s),
                                         Junk: _junk.TryGetValue(s.Key, out var t) ? t : (DateTime?)null))
                           .OrderBy(r => r.Index).ToList();
        foreach (var s in junk)
        {
            _known.Remove(s.Key);
            _junk[s.Key] = DateTime.Now;
        }
        try { Storage.Save(JunkFile, _junk); } catch (Exception) { }
        _purgeTotal += junk.Count;
        if (silent) foreach (var s in junk) _servers.Remove(s); // без DeferRefresh: под ним WPF не дает менять список, см. FadeOutAndRemoveAsync
        else _ = FadeOutAndRemoveAsync(junk);
        SaveServers();
        if (!silent)
        {
            Log($"Автоочистка: убрано нерабочих {junk.Count}, осталось {_servers.Count - junk.Count}");
            OfferUndo($"Убрано нерабочих серверов: {junk.Count}", () =>
            {
                // Без DeferRefresh: под ним WPF бросает исключение при вставке строки (проверено тестом). Сотни строк
                // возвращаются меньше чем за 0,1 с и на настоящей таблице
                foreach (var r in undoInfo)
                {
                    r.Server.Fading = false;             // строка, которая еще гаснет, остается в списке
                    _purgeKeep.Add(r.Server.Id);         // возвращенные не убираются снова до перезапуска
                    if (!_servers.Contains(r.Server)) _servers.Insert(Math.Clamp(r.Index, 0, _servers.Count), r.Server);
                    _known.Add(r.Server.Key);
                    if (r.Junk is { } t) _junk[r.Server.Key] = t; else _junk.Remove(r.Server.Key);
                }
                try { Storage.Save(JunkFile, _junk); } catch (Exception) { }
                _purgeTotal -= undoInfo.Count;
                SaveServers();
                UpdateStats();
                Log($"Автоочистка отменена: возвращено {undoInfo.Count}");
                return Task.CompletedTask;
            });
        }
        return junk.Count;
    }

    /// <summary>Если ничего не выбрано — выделяем лучший сервер (верх отсортированного списка).</summary>
    private void SelectBest()
    {
        if (ServerGrid.SelectedItem != null || _view == null) return;
        var best = _view.Cast<DnsServer>().FirstOrDefault(s => s.Status is ServerStatus.Ok or ServerStatus.Partial);
        if (best == null) return;
        ServerGrid.SelectedItem = best;
        ServerGrid.ScrollIntoView(best);
    }

    /// <summary>«сервер», «сервера», «серверов» по числу.</summary>
    private static string ServersWord(int n) =>
        (n % 100 is >= 11 and <= 14) ? "серверов" : (n % 10) switch { 1 => "сервер", 2 or 3 or 4 => "сервера", _ => "серверов" };
}
