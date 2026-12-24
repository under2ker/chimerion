using System.IO;
﻿using System.Collections.Concurrent;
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

/// <summary>Сторонние программы, режимы в один клик, диагностика и обновление CHIMERION</summary>
public partial class MainWindow
{
    /// <summary>Проверка новой версии через 10 секунд после запуска, чтобы не мешать старту. Только уведомление.</summary>
    /// <summary>Как часто программа сама проверяет новую версию, пока работает (первый раз через 10 секунд после запуска).</summary>
    internal static readonly TimeSpan UpdateCheckEvery = TimeSpan.FromHours(6);
    private readonly DispatcherTimer _updateTimer = new();
    /// <summary>Найденная фоном версия: кнопка внизу становится «Обновить до …» и открывает окно сразу, без новой проверки.</summary>
    private UpdateInfo? _pendingUpdate;
    /// <summary>Версия, которую уже предлагали в этом сеансе: окно само не открывается повторно каждые 6 часов.</summary>
    private string? _offeredVersion;

    private void ScheduleUpdateCheck()
    {
        _updateTimer.Interval = TimeSpan.FromSeconds(10);
        _updateTimer.Tick += async (_, _) =>
        {
            _updateTimer.Interval = UpdateCheckEvery;
            await BackgroundUpdateCheckAsync();
        };
        _updateTimer.Start();
    }

    /// <summary>
    /// Фоновая проверка. Нашлась новая версия (не пропущенная пользователем): кнопка внизу превращается в
    /// «Обновить до …». Если окно на экране и программа ничем не занята, сразу открывается предложение; если она
    /// в трее, приходит уведомление Windows, и щелчок по нему открывает то же окно.
    /// </summary>
    private async Task BackgroundUpdateCheckAsync()
    {
        if (!_settings.CheckUpdates || Updater.Installed != null) return;
        UpdateInfo? info;
        try { info = await UpdateChecker.CheckAsync(); }
        catch (Exception) { return; }
        if (info == null || _settings.SkippedUpdate == info.Version.ToString()) return;
        ShowUpdateAvailable(info);
        if (_offeredVersion == info.Version.ToString()) return;
        _offeredVersion = info.Version.ToString();
        Log($"Доступна версия {info.Version}{(info.Hotfix != null ? " (быстрое исправление)" : "")}");
        bool onScreen = IsVisible && WindowState != WindowState.Minimized && IsActive;
        if (onScreen && !_busyConn && !System.Windows.Interop.ComponentDispatcher.IsThreadModal && UpdateWindow.Current == null)
            OpenUpdateWindow(info);
        else if (_tray != null)
        {
            Balloon(10000, NoticeTitle(FeatureUpdate) + " " + info.Version.ToString(3),
                Loc.T(info.Hotfix != null ? "Срочное исправление. Нажмите, чтобы обновить" : "Нажмите, чтобы посмотреть, что нового, и обновить"),
                System.Windows.Forms.ToolTipIcon.Info, () => { ShowFromTray(); OpenUpdateWindow(info); });
        }
    }

    /// <summary>Окно с новой версией. «Пропустить версию» запоминает номер для фоновой проверки.</summary>
    private void OpenUpdateWindow(UpdateInfo info)
    {
        // Версия уже скачана и ждет перезапуска: второй раз не скачиваем
        if (Updater.Installed == info.Version)
        {
            if (DnexDialog.Ask($"Версия {info.Version} уже установлена", "Она заработает после перезапуска программы. Подключение DNS сохранится.",
                    "Перезапустить", "Позже", DialogKind.Ok, windowTitle: "Обновление"))
                RestartForUpdate();
            return;
        }
        UpdateWindow.Show(this, info, onRestart: RestartForUpdate, log: Log, onSkip: () =>
        {
            ClearUpdateAvailable();
            var before = _settings.SkippedUpdate;
            _settings.SkippedUpdate = info.Version.ToString();
            try { Storage.Save("settings.json", _settings); } catch (Exception) { }
            OfferUndo($"Версия {info.Version} пропущена", () =>
            {
                _settings.SkippedUpdate = before;
                try { Storage.Save("settings.json", _settings); } catch (Exception) { }
                Log($"Версия {info.Version} снова будет предлагаться");
                return Task.CompletedTask;
            });
        });
    }

    /// <summary>
    /// Перезапуск CHIMERION с правами администратора (для подбора стратегии zapret). Новая копия ждет, пока эта закроется.
    /// DNS и сторонние программы не трогаем, как при перезапуске для обновления.
    /// </summary>
    private void RelaunchElevated()
    {
        try
        {
            Process.Start(new ProcessStartInfo(Updater.CurrentExePath!, Updater.RelaunchArg) { UseShellExecute = true, Verb = "runas" })?.Dispose();
        }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            ShowToast("Права администратора не выданы", "Warn");
            return;
        }
        Log("Перезапуск с правами администратора");
        _restarting = true;
        _exitRequested = true;
        _closeConfirmed = true;
        Close();
        Application.Current.Shutdown();
    }

    /// <summary>Ручной возврат прежней версии из настроек: файлы меняются местами, программа перезапускается.</summary>
    private void RollbackAndRestart()
    {
        try { Updater.SwapWithPrevious(); }
        catch (UpdateException ex)
        {
            Log("Вернуть прежнюю версию не удалось: " + ex.Message);
            DnexDialog.Show("Не удалось вернуть версию", ex.Message, DialogKind.Warn, "Возврат версии");
            return;
        }
        Log("Возвращаю прежнюю версию и перезапускаю программу");
        Relaunch(afterUpdate: false);
    }


    private readonly List<Tool> _tools = new() { new TgProxyTool(), new ZapretTool() };
    private bool _restarting;


    private enum Mode { AiOnly, All, Games, Off }

    /// <summary>«Режим» открывает отдельное окно: что работает сейчас и что изменит каждый режим.</summary>
    private void ModeToggle_Click(object sender, RoutedEventArgs e)
    {
        OpenModeWindow();
    }

    private void OpenModeWindow() => ModeWindow.Show(this,
        Modes.Select((m, i) => new ModeWindow.ModeInfo(i, m.Title, m.Hint, m.Icon, m.Mode == Mode.AiOnly, m.Dns, m.Telegram, m.Zapret)).ToList(),
        ModeState,
        async (id, step) => await ApplyModeAsync(Modes[id].Mode, step));

    /// <summary>Состояние для окна «Режим»: подключение, Telegram-прокси, zapret.</summary>
    private ModeWindow.State ModeState()
    {
        var tg = _tools.OfType<TgProxyTool>().First();
        var z = _tools.OfType<ZapretTool>().First();
        var active = DnsSwitcher.GetActive();
        var srv = active == null ? null : _servers.FirstOrDefault(s => s.Id == active.ServerId);
        bool foreign = tg.ForeignCopyRunning();
        bool zOn = z.IsInstalled && z.IsRunning();
        return new ModeWindow.State(active != null, srv?.ShortName ?? active?.Name, !foreign && tg.IsInstalled && tg.IsRunning(), foreign,
            zOn, zOn && z.State.Games, _servers.Any(s => s.Status is ServerStatus.Ok or ServerStatus.Partial && !s.IsJunk && Usable(s)));
    }

    private bool _modeBusy;

    /// <summary>
    /// Режим: набор состояний DNS, Telegram-прокси и zapret. Шаги идут по очереди; неудачный шаг пишется в журнал,
    /// остальные все равно выполняются. Свою копию TG WS Proxy пользователя режим не выключает.
    /// </summary>
    private async Task<List<string>> ApplyModeAsync(Mode mode, Action<string>? progress = null)
    {
        using var cause = NetHistory.Because("режим «" + mode switch { Mode.AiOnly => "Только ИИ", Mode.All => "Все сразу", Mode.Games => "Игры", Mode.Off => "Все выключить", _ => mode.ToString() } + "»");
        if (_modeBusy || _busyConn) { ShowToast("Подождите: предыдущее действие еще идет", "Warn"); return new List<string> { "занято другим действием" }; }
        _modeBusy = true;
        var title = Modes.First(m => m.Mode == mode).Title;
        Log($"Режим «{title}»");
        var failed = new List<string>();
        var tg = _tools.OfType<TgProxyTool>().First();
        var zapret = _tools.OfType<ZapretTool>().First();
        var silent = new Progress<string>(_ => { });

        async Task Step(string name, Func<Task> action)
        {
            progress?.Invoke(name switch { "DNS" => "подключение DNS", "Telegram" => "ускорение Telegram", _ => "обход zapret" });
            try { await action(); }
            catch (ToolException ex) { failed.Add(name); Log($"Режим «{title}»: {name}: {ex.Message}"); }
            catch (Exception ex) { failed.Add(name); Log($"Режим «{title}»: {name}: ошибка {ex.Message}"); }
        }
        async Task DnsOn()
        {
            if (DnsSwitcher.GetActive() != null) return;
            var best = _servers.Where(s => s.Status is ServerStatus.Ok or ServerStatus.Partial && !s.IsJunk && Usable(s)).OrderBy(s => s.Rank).FirstOrDefault()
                       ?? throw new ToolException("нет рабочих серверов: сначала проверьте или найдите серверы");
            if (!await ConnectToAsync(best, auto: true)) throw new ToolException("подключиться не удалось, подробности выше");
        }
        async Task ToolOff(Tool t)
        {
            if (t is TgProxyTool p && p.ForeignCopyRunning()) return; // своя копия пользователя: не трогаем
            if (t.IsInstalled && (t.State.Enabled || t.IsRunning())) await t.DisableAsync();
        }
        async Task ZapretOn(bool games)
        {
            var restart = zapret.State.Games != games && zapret.IsInstalled && zapret.IsRunning();
            zapret.State.Games = games;
            zapret.SaveState();
            if (restart) await zapret.StopAsync();
            await zapret.EnableAsync(silent, CancellationToken.None);
        }

        try
        {
            switch (mode)
            {
                case Mode.AiOnly:
                    await Step("DNS", DnsOn);
                    await Step("Telegram", () => ToolOff(tg));
                    await Step("zapret", () => ToolOff(zapret));
                    break;
                case Mode.All:
                    await Step("DNS", DnsOn);
                    await Step("Telegram", () => tg.EnableAsync(silent, CancellationToken.None));
                    await Step("zapret", () => ZapretOn(games: false));
                    break;
                case Mode.Games:
                    await Step("zapret", () => ZapretOn(games: true));
                    break;
                case Mode.Off:
                    await Step("Telegram", () => ToolOff(tg));
                    await Step("zapret", () => ToolOff(zapret));
                    if (DnsSwitcher.GetActive() != null)
                        await Step("DNS", async () => { if (!await DisconnectAsync("режим «Все выключить»")) throw new ToolException("отключиться не удалось"); });
                    break;
            }
        }
        finally
        {
            _modeBusy = false;
            UpdateToolsTray();
        }
        if (failed.Count == 0) ShowToast($"Режим «{title}» включен");
        else ShowToast($"Режим «{title}»: не получилось ({string.Join(", ", failed)}), подробности в журнале", "Warn");
        ModeWindow.Refresh();
        return failed;
    }

    private void DiagToggle_Click(object sender, RoutedEventArgs e)
    {
        DiagnosticsWindow.Show(_settings, _tools, LogForReportAsync, Log, DiagFixAsync);
    }

    private void ToolsToggle_Click(object sender, RoutedEventArgs e)
    {
        ToolsWindow.Show(_tools, Log, UpdateToolsTray, RelaunchElevated, SendToSmartDns);
    }

    /// <summary>При запуске CHIMERION поднимает включенные программы и смотрит, нет ли у них новых версий.</summary>
    private async Task StartToolsAsync()
    {
        foreach (var t in _tools.Where(t => t.State.Enabled && t.IsInstalled))
        {
            // Запуск вместе с Windows идет без прав администратора. Обход zapret запускается заданием Планировщика,
            // созданным при первом включении (ZapretTask): без вопроса Windows. Заданий нет (включали в старой версии):
            // не спрашиваем права при каждом входе, а говорим, как включить один раз
            if (t.NeedsAdmin && !DnsSwitcher.IsAdmin() && AutoStart.StartedHidden && !t.IsRunning() && !(t is ZapretTool && await ZapretTask.ReadyAsync()))
            {
                Log($"{t.Title}: ждет разрешения. Включите обход один раз в окне «Telegram и YouTube»: Windows спросит права, дальше он будет включаться сам");
                ShowToast($"{t.Title}: включите обход один раз в окне «Telegram и YouTube», дальше он будет запускаться сам", "Warn");
                continue;
            }
            try
            {
                // Без прав zapret поднимается только заданием: запасной путь с запросом прав при входе в Windows не нужен
                if (t is ZapretTool zt && !DnsSwitcher.IsAdmin() && !t.IsRunning())
                {
                    if (await zt.RestartSilentlyAsync()) Log($"{t.Title}: включено");
                    else Log($"{t.Title}: не включилось без запроса прав. Включите обход в окне «Telegram и YouTube»");
                }
                else if (!t.IsRunning()) { await t.StartAsync(); Log($"{t.Title}: включено"); }
            }
            catch (Exception ex) when (ex is ToolException or IOException or InvalidOperationException) { Log($"{t.Title}: не включилось. {ex.Message}"); ShowToast($"{t.Title}: не включилось, подробности в журнале", "Warn"); }
        }
        UpdateToolsTray();
        if (!_settings.CheckUpdates) return;
        foreach (var t in _tools.Where(t => t.IsInstalled))
        {
            try
            {
                await t.CheckAsync();
                // Человек сам остался на старой версии («Сменить версию»): при каждом запуске не напоминаем
                if (t.UpdateAvailable && !t.State.Held)
                {
                    Log($"{t.Title}: доступна версия {t.Latest!.Version}, обновить можно в окне «Telegram и YouTube»");
                    ShowToast($"{t.Title}: доступна версия {t.Latest!.Version}", "Warn");
                }
            }
            catch (ToolException) { /* фоновая проверка: без сети или лимит GitHub — молча */ }
        }
    }

    /// <summary>
    /// Выход из CHIMERION выключает программы, которые она включала. Не трогаем их при выходе из Windows
    /// (система и так все закроет) и при перезапуске для обновления.
    /// </summary>
    private void StopToolsOnExit()
    {
        if (_sessionEnding || _restarting || _keepToolsOnExit) return;
        // Все инструменты выключаются одновременно и не дольше 6 секунд в сумме: выход не должен висеть
        var stops = _tools.Where(t => t.State.Enabled && t.IsInstalled).Select(t => Task.Run(t.StopAsync)).ToArray();
        try { Task.WaitAll(stops, TimeSpan.FromSeconds(6)); } catch (Exception) { }
    }

    /// <summary>Пункты трея «Telegram» и «YouTube и Discord»: текст по текущему состоянию.</summary>
    /// <summary>
    /// «Убрать, что программа ставила в Windows» (аудит T-08): задания zapret, копия программы в Program Files и по желанию
    /// скачанный zapret. Пока обход включен, ничего не трогаем: winws держит файлы, а сторож создал бы задания заново.
    /// </summary>
    private async Task RemoveSystemLeftoversAsync()
    {
        var zapret = _tools.OfType<ZapretTool>().FirstOrDefault();
        if (zapret != null && (zapret.IsRunning() || zapret.State.Enabled))
        {
            DnexDialog.Show("Сначала выключите обход", "Обход YouTube и Discord сейчас включен. Выключите его на главной, затем повторите.", DialogKind.Warn);
            return;
        }
        bool leftovers, data;
        using (var check = Loading.Begin(this, "Ищу, что программа ставила…", "Ищу…"))
        {
            (leftovers, data) = await Task.Run(() => (ZapretTask.HasLeftovers(), ZapretTask.HasData()));
            check.Done();
        }
        if (!leftovers && !data)
        {
            DnexDialog.Show("Убирать нечего", "Заданий zapret и копии программы в Program Files нет.", DialogKind.Info);
            return;
        }
        var (yes, withData) = DnexDialog.AskWithOption("Убрать, что программа ставила в Windows?",
            (leftovers ? "Будут удалены задания «" + ZapretTask.StartName + "» и «" + ZapretTask.StopName + "» и папка " + ZapretTask.HelperDir + ". " : "")
            + "Windows один раз спросит права администратора. Если позже снова включить обход, программа создаст их заново.",
            data ? "Удалить и скачанный zapret со списками сайтов (" + ZapretTool.Dir + ")" : null, "Убрать");
        if (!yes) return;
        using var load = Loading.Begin(this, "Убираю, что программа ставила…", "Убираю…");
        try
        {
            await ZapretTask.RemoveAsync(withData);
            var left = await Task.Run(() => ZapretTask.HasLeftovers() || withData && ZapretTask.HasData());
            if (left)
            {
                Log("Убрать установленное: часть файлов или заданий осталась");
                load.Done("Убрано не все: часть файлов занята", LoadResult.Bad);
            }
            else
            {
                Log(withData ? "Убраны задания zapret, копия программы в Program Files и скачанный zapret" : "Убраны задания zapret и копия программы в Program Files");
                load.Done("Убрано");
            }
        }
        catch (OperationCanceledException) { load.Done("Права администратора не выданы", LoadResult.Cancel); }
        catch (Exception e) { Log("Не удалось убрать установленное: " + e.Message); load.Done("Не удалось убрать", LoadResult.Bad); }
        UpdateToolsTray();
        RefreshToolSwitches();
    }

    private void UpdateToolsTray()
    {
        ModeWindow.Refresh(); // окно «Режим» показывает то же состояние программ
        RefreshToolSwitches(); // переключатели на главной и в компактном виде
        void Set(System.Windows.Forms.ToolStripMenuItem? item, Tool t, string name)
        {
            if (item == null) return;
            var foreign = t is TgProxyTool tg && tg.ForeignCopyRunning();
            var on = foreign || (t.IsInstalled && t.IsRunning());
            item.Text = foreign ? $"{name}: работает ваша копия" : on ? $"{name}: выключить" : $"{name}: включить";
            item.Enabled = !foreign;
        }
        UpdateHeaderStats();
        Set(_trayTg, _tools[0], "Telegram");
        Set(_trayZapret, _tools[1], "YouTube и Discord");
    }

    private async Task ToggleToolFromTrayAsync(Tool t)
    {
        if (t is ZapretTool { Picking: true }) { ShowToast($"{t.Title}: подождите, идет подбор стратегии", "Warn"); return; }
        // Облачко: включение zapret ждет списки, задания и права, окно не должно казаться зависшим (аудит T-09).
        // Сообщения ниже во время действия идут в него же
        var turningOff = t.IsInstalled && t.IsRunning();
        using var load = Loading.Begin(this, turningOff ? $"Выключаю {t.Title}…" : $"Включаю {t.Title}…", turningOff ? "Выключаю…" : "Включаю…");
        try
        {
            if (t.IsInstalled && t.IsRunning()) { await t.DisableAsync(); Log($"{t.Title}: выключено"); ShowToast($"{t.Title}: выключено"); }
            else
            {
                ShowToast($"{t.Title}: включаю…");
                await t.EnableAsync(new Progress<string>(_ => { }), CancellationToken.None);
                Log($"{t.Title}: включено");
                ShowToast($"{t.Title}: включено");
            }
        }
        catch (ToolException ex) { Log($"{t.Title}: {ex.Message}"); ShowToast($"{t.Title}: {ex.Message}", "Bad"); }
        catch (UacDeclinedException) { Log($"{t.Title}: отменено, права администратора не даны"); ShowToast($"{t.Title}: отменено, права администратора не даны", "Warn"); }
        catch (Exception ex)
        {
            // Нет прав на папку, файл занят и прочее: раньше уходило в «Ошибку фоновой задачи» без слова человеку (аудит T-11)
            SupportTrace.Write($"{t.Title} из трея: " + SupportTrace.Error(ex));
            Log($"{t.Title}: не получилось: {ex.Message}");
            ShowToast($"{t.Title}: не получилось, подробности в журнале", "Bad");
        }
        load.Done();
        UpdateToolsTray();
    }

    /// <summary>
    /// Перезапуск после обновления: новая версия стартует и ждет, пока эта копия закроется. Выход без вопроса
    /// и без отключения: DNS остается, новая копия продолжает с того же подключения (как при выходе из Windows).
    /// </summary>
    private void RestartForUpdate() => Relaunch(afterUpdate: true);

    /// <summary>Перезапуск программы: новая копия ждет, пока эта закроется. DNS и программы Telegram/zapret остаются.</summary>
    private void Relaunch(bool afterUpdate)
    {
        try { Updater.Restart(afterUpdate); }
        catch (Exception e)
        {
            Log("Не удалось запустить новую версию: " + e.Message);
            DnexDialog.Show("Не удалось перезапустить", "Закройте программу и запустите ее снова: новая версия уже на месте.", DialogKind.Warn, "Обновление");
            return;
        }
        Log("Перезапуск для обновления");
        _restarting = true; // Telegram-прокси и zapret не останавливаем: новая копия продолжит с ними
        _exitRequested = true;
        _closeConfirmed = true;
        Close();
        Application.Current.Shutdown();
    }

    /// <summary>Карточка обновления в меню: проверить сейчас и показать результат.</summary>
    private async void CheckUpdate_Click(object sender, RoutedEventArgs e)
    {
        // Фон уже нашел версию: окно сразу, без повторной проверки
        if (_pendingUpdate is { } found) { OpenUpdateWindow(found); return; }
        _updateChecking = true; _updateResult = null; RefreshUpdateCards();
        // Ход проверки и итог показывает облачко загрузки (раньше крутился значок карточки и бежала полоса)
        using var load = Loading.Begin(this, "Проверяю обновление…", "Проверяю…", "Связь с сервером обновлений");
        try
        {
            var started = DateTime.Now;
            var r = await UpdateChecker.CheckDetailedAsync();
            if (UpdateCheckMinShow - (DateTime.Now - started) is { Ticks: > 0 } rest) await Task.Delay(rest); // вращение успевает быть видно
            switch (r.Status)
            {
                case UpdateStatus.Available:
                    Log($"Доступна версия {r.Info!.Version}");
                    _offeredVersion = r.Info!.Version.ToString();
                    _updateChecking = false;
                    load.Done($"Доступна версия {r.Info!.Version.ToString(3)}");
                    ShowUpdateAvailable(r.Info!);
                    OpenUpdateWindow(r.Info!);
                    break;
                case UpdateStatus.UpToDate:
                    // Итог рядом с кнопкой, а не всплывающим окном: отменять нечего, и ничего не перекрывается
                    ShowUpdateResult($"У вас последняя версия {UpdateChecker.CurrentVersion}", "Ok", null);
                    load.Done("У вас последняя версия");
                    break;
                default:
                    // Два разных сбоя: сервер недоступен (подождать или проверить сеть) и неверная подпись (не устанавливать)
                    if (r.Failure == UpdateFailure.BadSignature)
                    {
                        Log("Подпись обновления не прошла проверку: " + r.Reason);
                        ShowUpdateResult("Подпись обновления неверна", "Bad", r.Reason);
                        load.Done("Подпись обновления неверна", LoadResult.Bad);
                    }
                    else
                    {
                        Log("Сервер обновлений недоступен: " + r.Reason);
                        ShowUpdateResult("Сервер обновлений недоступен", "Warn", r.Reason);
                        load.Done("Сервер обновлений недоступен", LoadResult.Warn);
                    }
                    break;
            }
        }
        catch (Exception ex)
        {
            Log("Проверка обновления не удалась: " + ex.Message);
            ShowUpdateResult("Не удалось проверить обновление", "Warn", ex.Message);
            load.Done("Не удалось проверить обновление", LoadResult.Warn);
        }
        finally
        {
            _updateChecking = false;
            RefreshUpdateCards();
        }
    }

    /// <summary>
    /// Домен из «Сайтов для обхода» в Smart DNS: добавляется в свои домены «Два DNS». Возвращает пояснение для подсказки.
    /// Если «Два DNS» включены и есть подключение, правила обновляются сразу.
    /// </summary>
    private string SendToSmartDns(string host)
    {
        var list = _settings.SplitDns.ExtraAiDomains;
        if (!list.Contains(host, StringComparer.OrdinalIgnoreCase)) list.Add(host);
        try { Storage.Save("settings.json", _settings); } catch (Exception e) { Log("Не удалось сохранить настройки: " + e.Message); }
        Log($"{host}: отправлен в Smart DNS («Два DNS» → свои домены)");
        if (!_settings.SplitDns.Enabled)
        {
            ShowToast($"{host} добавлен в Smart DNS. Заработает, когда включите «Два DNS» в настройках", "Warn");
            return "Добавлен в свои домены «Два DNS». Включите «Два DNS» в настройках";
        }
        if (DnsSwitcher.GetActive() != null) _ = ApplySplitChangeAsync();
        ShowToast($"{host} теперь идет через Smart DNS");
        return "Добавлен в свои домены «Два DNS»";
    }

    /// <summary>Исправления из «Диагностики», которые делает главное окно.</summary>
    private async Task DiagFixAsync(string action)
    {
        switch (action)
        {
            case "connect":
                var best = _servers.Where(s => s.Status is ServerStatus.Ok or ServerStatus.Partial && Usable(s)).OrderBy(s => s.Rank).FirstOrDefault();
                if (best == null) { ShowToast("Рабочих серверов нет: нажмите «Найти новые серверы»", "Warn"); return; }
                await ConnectToAsync(best);
                break;
            case "reconnect":
                if (DnsSwitcher.GetActive() is { } a && _servers.FirstOrDefault(s => s.Id == a.ServerId) is { } cur)
                    await ConnectToAsync(cur); // ApplyAsync заново ставит DNS и правила на адаптеры
                break;
            case "switch": await SwitchToBestAsync(); break;
            case "restore-network":
                // Во время подключения или отключения возврат пошел бы параллельно с ним (аудит DNS-13)
                if (_busyConn) { ShowToast("Подождите: идет подключение или отключение, вернуть настройки можно после него", "Warn"); break; }
                _busyConn = true;
                using (NetHistory.Because("возврат настроек после оборванного изменения"))
                {
                    using var load = Loading.Begin(this, "Возвращаю настройки сети…", "Возвращаю…");
                    try { await DnsSwitcher.RestoreCheckedAsync(Log); ConnectionChanged(); load.Done("Настройки сети возвращены"); }
                    catch (Exception e) when (e is PowerShellDeniedException or DnsRestoreIncompleteException)
                    {
                        ReportDnsFailure(e);
                        load.Done("Не удалось вернуть настройки", LoadResult.Bad);
                    }
                    catch (OperationCanceledException) { Log("Настройки сети не возвращены: права администратора не выданы"); load.Done("Права администратора не выданы", LoadResult.Cancel); }
                    catch (Exception e) { Log("Не удалось вернуть настройки сети: " + e.Message); load.Done("Не удалось вернуть настройки", LoadResult.Bad); }
                    finally
                    {
                        _busyConn = false;
                        await RefreshConnectionAsync(); // плашка не должна показывать «Подключено» после отката
                    }
                }
                break;
            case "update": CheckUpdate_Click(this, new RoutedEventArgs()); break;
            case "tools": ToolsToggle_Click(this, new RoutedEventArgs()); break;
            case "split":
                if (!new SplitDnsWindow(_settings, this).ShowDialog()) return;
                try { Storage.Save("settings.json", _settings); } catch (Exception e) { Log("Не удалось сохранить настройки: " + e.Message); }
                if (DnsSwitcher.GetActive() != null) await ApplySplitChangeAsync();
                break;
        }
    }
}
