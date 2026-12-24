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

/// <summary>Подключение и отключение, сторож подключения и отмена действий</summary>
public partial class MainWindow
{
    private SolidColorBrush? _connBrush;    // собственная заливка кнопки «Подключить», чтобы менять цвет плавно


    private void UpdateSwitchButton()
    {
        var active = DnsSwitcher.GetActive();
        SwitchButton.Visibility = active != null && ServerGrid.SelectedItem is DnsServer s && s.Id != active.ServerId
            ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>
    /// Изменились настройки «Два DNS». Если подключение есть, переподключаемся к тому же серверу: правила NRPT и общий
    /// DNS ставятся (или снимаются) сразу. Без подключения режим заработает при следующем подключении.
    /// </summary>
    private async Task ApplySplitChangeAsync()
    {
        var s = _settings.SplitDns;
        Log(s.Enabled ? $"Два DNS: включено, общий DNS «{s.GeneralName}»" : "Два DNS: выключено");
        if (DnsSwitcher.GetActive() is not { } active)
        {
            ShowToast(s.Enabled ? "Два DNS заработают при подключении к серверу" : "Два DNS выключены");
            return;
        }
        if (_servers.FirstOrDefault(x => x.Id == active.ServerId) is not { } server) return;
        if (await ConnectToAsync(server, auto: true))
            ShowToast(s.Enabled ? $"Два DNS включены: ИИ через {server.DisplayName}, остальное через «{s.GeneralName}»" : "Два DNS выключены, подключение обычное");
        else
            ShowToast("Применить два DNS не удалось, подробности в журнале", "Bad");
    }

    private readonly DispatcherTimer _watchdog = new() { Interval = TimeSpan.FromSeconds(60) };
    private readonly ConnectionMonitor _monitor = new();
    /// <summary>Последнее отключение не удалось. До нового подключения сторож не возвращает DNS: иначе отключиться было бы нельзя.</summary>
    private bool _disconnectFailed;
    /// <summary>Пользователь отказал в правах администратора на автоматическое действие. Сторож и замена сервера ждут его.</summary>
    private bool _uacDeclined;
    private bool _busyConn;
    private bool _dnsUnconfirmed;
    private string? _dnsFailure;

    private async Task ApplyAndCheckAsync(DnsServer server, DnsServer? backup)
    {
        await DnsSwitcher.ApplyAsync(server, _settings, Log, backup);
        ConnectionChanged();
        await Task.Delay(300); // Windows обновляет адреса адаптеров после завершения скрипта
        if (DnsSwitcher.GetActive() is not { } active || active.ServerId != server.Id ||
            (!await DnsSwitcher.IsAppliedAsync(active) && !await RetryDnsCheckAsync(active)))
            throw new DnsUnconfirmedException();
    }

    private static async Task<bool> RetryDnsCheckAsync(DnsSwitcher.ActiveConnection active)
    {
        await Task.Delay(700);
        return await DnsSwitcher.IsAppliedAsync(active);
    }

    private void ReportDnsFailure(Exception error)
    {
        _dnsFailure = error.Message;
        _uacDeclined = true; // остановить автоматические попытки до явного действия
        Log(error.Message);
        ShowToast(error.Message, "Bad");
        DashboardMessage(error.Message, true);
    }

    /// <summary>Главная кнопка: не подключено → подключить к выбранному (или к лучшему); подключено → отключить.</summary>
    private async void Main_Click(object sender, RoutedEventArgs e)
    {
        if (DnsSwitcher.GetActive() != null) { await DisconnectByUserAsync(); return; }
        SelectBest();
        if (ServerGrid.SelectedItem is DnsServer s) await ConnectToAsync(s);
        else Log("Рабочих серверов нет. Нажмите «Найти новые серверы».");
    }

    private async void Switch_Click(object sender, RoutedEventArgs e)
    {
        if (ServerGrid.SelectedItem is DnsServer s) await ConnectToAsync(s);
    }

    /// <summary>Двойной щелчок / Enter / меню: подключиться или переключиться на выбранный.</summary>
    private async void Connect_Click(object sender, RoutedEventArgs e)
    {
        if (ServerGrid.SelectedItem is DnsServer s && DnsSwitcher.GetActive()?.ServerId != s.Id) await ConnectToAsync(s);
    }

    /// <summary>Подключение к серверу. auto — вызывает сторож: без вопросов и окон, только журнал и уведомления.
    /// Возвращает true, если после смены DNS сайты открываются.</summary>
    /// <summary>Копия данных для тестов и снимков (DNEX_NO_AUTORESTORE=1): программа сама DNS этого компьютера не меняет.</summary>
    private static bool NoAutoDns => Environment.GetEnvironmentVariable("DNEX_NO_AUTORESTORE") == "1";

    /// <summary>
    /// Переключение на s упало в самом скрипте, DNS вернулся к исходному: один раз подключаем прежний сервер и говорим,
    /// что произошло. Не вышло: остаемся отключенными, как раньше, но тоже с понятным сообщением (аудит DNS-16).
    /// </summary>
    private async Task ReturnPreviousAfterFailedSwitchAsync(DnsServer s, DnsServer prevServer, bool auto)
    {
        Log($"Переключиться на «{s.DisplayName}» не удалось. Возвращаю прежний сервер «{prevServer.DisplayName}»");
        try
        {
            var prevBackup = BackupOk ? ConnectionMonitor.Backup(_servers.Where(Usable), prevServer, SafetyFit) : null;
            await ApplyAndCheckAsync(prevServer, prevBackup);
            Log($"Прежний сервер «{prevServer.DisplayName}» возвращен");
            ShowToast($"Переключиться на «{s.DisplayName}» не удалось, вернул «{prevServer.DisplayName}»", "Warn");
            if (!auto)
                DnexDialog.Show("Переключиться не удалось",
                    $"Подключиться к «{s.DisplayName}» не получилось из-за ошибки Windows при смене DNS (подробности в журнале). Подключение к «{prevServer.DisplayName}» возвращено, все работает как раньше.",
                    DialogKind.Warn, "Подключение");
        }
        catch (Exception error) when (error is PowerShellDeniedException or TimeoutException or DnsUnconfirmedException or DnsRestoreIncompleteException)
        {
            ReportDnsFailure(error);
        }
        catch (Exception re)
        {
            if (re is UacDeclinedException) _uacDeclined = true;
            Log("Вернуть прежний сервер не удалось: " + re.Message);
            ShowToast("Переключиться не удалось. Проверьте DNS в диагностике.", "Bad");
            if (!auto)
                DnexDialog.Show("Переключиться не удалось",
                    $"Подключиться к «{s.DisplayName}» не получилось, и вернуть «{prevServer.DisplayName}» тоже не вышло (подробности в журнале). Проверьте DNS в диагностике.",
                    DialogKind.Warn, "Подключение");
        }
    }

    private async Task<bool> ConnectToAsync(DnsServer s, bool auto = false)
    {
        // К рекламной строке подключиться нельзя: вместо этого описание и где купить. Автоматика ее не выбирает
        if (s.IsPromo)
        {
            if (!auto) ChimerionDnsWindow.Show();
            return false;
        }
        // Сторож, замена сервера и автоподключение в копии данных не трогают настоящий DNS
        if (auto && NoAutoDns) return false;
        if (_busyConn)
        {
            // Нажатие во время подключения (свое или сторожа) раньше молча пропадало
            if (!auto) ShowToast("Подождите: идет подключение", "Warn");
            return false;
        }
        // Работает сторонний VPN: DNS из CHIMERION при нем обычно не действует. Предупреждаем до запроса прав, а не после
        if (!auto && SystemCheck.ActiveVpns() is { Count: > 0 } vpnsNow &&
            !DnexDialog.Ask("Работает VPN", $"Включен {string.Join(", ", vpnsNow)}. Пока он работает, запросы идут через него, " +
                "и DNS из CHIMERION, скорее всего, не будет действовать. Лучше сначала выключить VPN.", "Подключить все равно", windowTitle: "Подключение"))
            return false;
        // Пока окно про VPN было открыто, сторож мог сам начать подключение: второе пошло бы параллельно с ним (аудит DNS-13)
        if (_busyConn)
        {
            ShowToast("Подождите: идет подключение", "Warn");
            return false;
        }
        _dnsFailure = null;
        bool connected = false;
        // Для отмены: к какому серверу было подключение до этого (если было)
        var prevActive = DnsSwitcher.GetActive();
        var prevServer = prevActive == null ? null : _servers.FirstOrDefault(x => x.Id == prevActive.ServerId);
        _busyConn = true;
        BeginWork();
        SetConnectContent("Подключаю…");
        // Облачко загрузки: этапы подключения и итог. Подключение сторожа и автозамена идут сами, облачко их не показывает
        var load = auto ? null : Loading.Begin(this, "Подключаю…", "Подключаю…", s.DisplayName);
        string? loadResult = "Подключение отменено";
        var loadKind = LoadResult.Cancel;
        try
        {
            // 1. Проверка перед подключением — если последняя была давно или неудачной (свежую не повторяем, это экономит время).
            if (s.Status is not (ServerStatus.Ok or ServerStatus.Partial) || s.LastChecked == null ||
                DateTime.Now - s.LastChecked > TimeSpan.FromMinutes(10))
            {
                ProgressText.Text = $"Проверяю «{s.DisplayName}»…";
                load?.Stage("Проверяю сервер…", s.DisplayName, "Проверяю…");
                load?.Progress(1, 4);
                await new ServerChecker(_settings).CheckAsync(s, CancellationToken.None);
            }
            if (auto && s.Status == ServerStatus.Unknown && s.Chips.Any(c => c.State == "unknown")) return false;
            if (s.Status == ServerStatus.Fail && (auto ||
                !DnexDialog.Ask($"«{s.DisplayName}» сейчас не работает", $"Причина: {s.FailReason}\n\nВсе равно подключиться?",
                    "Подключиться", windowTitle: "Подключение")))
                return false;
            if (!auto && !ConfirmCountryChange(s)) return false;
            if (!auto && !ConfirmSessionSwitch(s, prevActive)) return false;
            // Без человека страна входа не меняется: сторож, запасной сервер и автоподключение берут только серверы с той же страной
            if (auto && _settings.AccountSafetyGuard && _safety.Compare(AccountSafety.EgressOf(s)) is { Count: > 0 } mism)
            {
                Log($"Защита аккаунтов: «{s.DisplayName}» сменит страну входа ({AccountSafety.Describe(mism)}), сам не подключаю");
                return false;
            }
            // Неизвестная страна не повод подключать: без измерения нельзя сказать, что страна входа не сменится
            if (auto && _settings.AccountSafetyGuard && AccountSafety.Unknown(s) is { Count: > 0 } unknown)
            {
                Log($"Защита аккаунтов: у «{s.DisplayName}» не измерена страна выхода для {string.Join(", ", unknown)}, сам не подключаю");
                return false;
            }

            // Снимок «до»: внешний IP, DNS, куда сейчас резолвятся ИИ-сервисы и открываются ли они.
            // Свежая проверка без подключения уже есть (фон, трей, проверка после отключения): ее и берем, новая
            // заняла бы несколько секунд до смены DNS
            var fresh = prevActive != null ? null : new[] { _after, _traySnap, _before }
                .Where(x => x != null && x.Taken > _connChangedAt && DateTime.Now - x.Taken < FreshSnapshotFor).OrderByDescending(x => x!.Taken).FirstOrDefault();
            ProgressText.Text = "Запоминаю состояние до подключения…";
            load?.Stage("Запоминаю состояние сети…", "Чтобы потом сравнить, что изменилось", "Запоминаю…");
            load?.Progress(2, 4);
            _after = null;
            _before = fresh ?? await ConnectionProbe.TakeAsync(_settings);
            ShowCompare();

            // 2. Смена DNS (UAC).
            ProgressText.Text = "Меняю DNS…";
            load?.Stage("Применяю настройки DNS…", "Windows может спросить права администратора", "Применяю…");
            load?.Progress(3, 4);
            var backup = BackupOk ? ConnectionMonitor.Backup(_servers.Where(Usable), s, SafetyFit) : null;
            await ApplyAndCheckAsync(s, backup);
            _disconnectFailed = false; // новое подключение: сторож снова следит за ним
            _uacDeclined = false;
            if (!auto) _monitor.ForgetRestores();

            // 3. Проверка, что интернет после смены жив. Если нет — автоматический откат.
            ProgressText.Text = "Проверяю интернет…";
            load?.Stage("Проверяю интернет…", "Открываются ли сайты после смены DNS", "Проверяю…");
            load?.Progress(4, 4);
            if (!await DnsSwitcher.SystemDnsWorksAsync(ProbeHosts, TimeSpan.FromSeconds(8)))
            {
                // Переключение вручную с рабочего сервера: возвращаем прежний сервер, а не исходные DNS. Раньше
                // неудачное переключение оставляло человека совсем без Smart DNS
                if (!auto && prevServer != null && prevServer.Id != s.Id)
                {
                    Log($"После переключения на «{s.DisplayName}» сайты не открываются. Возвращаю «{prevServer.DisplayName}»");
                    try
                    {
                        var prevBackup = BackupOk ? ConnectionMonitor.Backup(_servers.Where(Usable), prevServer, SafetyFit) : null;
                        await ApplyAndCheckAsync(prevServer, prevBackup);
                        ShowToast($"«{s.DisplayName}» не отвечает, вернул «{prevServer.DisplayName}»", "Bad");
                        (loadResult, loadKind) = ("Сервер не отвечает, вернул прежний", LoadResult.Warn);
                        DnexDialog.Show("Сервер не отвечает", $"После переключения на «{s.DisplayName}» сайты не открывались, поэтому подключение к «{prevServer.DisplayName}» возвращено.",
                            DialogKind.Warn, "Подключение");
                        return false;
                    }
                    catch (Exception ex) when (ex is not (PowerShellDeniedException or TimeoutException or DnsUnconfirmedException or DnsRestoreIncompleteException))
                    {
                        Log("Вернуть прежний сервер не удалось: " + ex.Message);
                    }
                }
                Log("После подключения сайты не открываются. Откатываю настройки.");
                await DnsSwitcher.RestoreCheckedAsync(Log);
                ShowToast("Откат: сервер не отвечает", "Bad");
                (loadResult, loadKind) = ("Сервер не отвечает, DNS возвращен", LoadResult.Bad);
                if (!auto)
                    DnexDialog.Show("Сервер не отвечает", "После подключения сайты не открывались, поэтому настройки DNS возвращены как были.",
                        DialogKind.Warn, "Подключение");
            }
            else
            {
                // Снимок «после» (пошел ли трафик ИИ через Smart DNS) идет в фоне: интернет уже работает, и ждать
                // его, держа переключатель занятым, незачем. Главная пока показывает «Проверяю…»
                _ = AfterChangeProbeAsync("После подключения", connected: true);
                // Если дальше будет отмена («Подключено к …» с кнопкой «Отменить»), то же сообщение второй раз не нужно
                bool undoFollows = !auto && (prevServer != null && prevServer != s || prevActive == null);
                if (!undoFollows) ShowToast($"Подключено · {s.DisplayName}\n{RestartHint}");
                Log(RestartHint);
                connected = true;
                (loadResult, loadKind) = ("Защита включена", LoadResult.Ok);
                CountSessionSwitch(prevActive, s);
            }
        }
        catch (Exception error) when (error is PowerShellDeniedException or TimeoutException or DnsUnconfirmedException or DnsRestoreIncompleteException)
        {
            ReportDnsFailure(error);
            (loadResult, loadKind) = ("Не удалось подключиться", LoadResult.Bad);
        }
        catch (DohUnavailableException)
        {
            (loadResult, loadKind) = ("Не удалось подключить DoH", LoadResult.Bad);
            Log("Windows не поддерживает подключение этого сервера через DoH. DNS не изменен");
            if (!auto)
                DnexDialog.Show("Не удалось подключить DoH", "Эта версия Windows не поддерживает системный DoH. Выберите сервер с обычным DNS или используйте Windows с поддержкой DoH. Настройки сети не изменены.",
                    DialogKind.Warn, "Подключение");
        }
        catch (DohRelayFailedException ex)
        {
            // Windows без системного DoH, а DoH-прокси программы поднять не удалось: сеть не менялась.
            (loadResult, loadKind) = ("Не удалось подключить DoH", LoadResult.Bad);
            Log(ex.Message);
            if (!auto)
                DnexDialog.Show("Не удалось подключить DoH", "В этой Windows нет своего DoH, а DoH-прокси программы не запустился.\n\n" +
                    ex.Message + "\n\nНастройки сети не изменены.", DialogKind.Warn, "Подключение");
        }
        catch (UacDeclinedException)
        {
            // Пользователь отказал в правах (UAC): DNS не менялся. Автоматика больше не спрашивает, пока он сам
            // не подключится: иначе сторож и замена сервера показывали бы запрос снова и снова
            _uacDeclined = true;
            (loadResult, loadKind) = ("Права не выданы, DNS не изменен", LoadResult.Cancel);
            Log(auto ? "Права администратора не выданы: подключение не возвращено. Нажмите «Подключить», когда будет удобно"
                     : "Права администратора не выданы: DNS не изменен");
        }
        catch (Exception ex)
        {
            Log("Ошибка подключения: " + ex.Message);
            (loadResult, loadKind) = ("Не удалось подключиться", LoadResult.Bad);
            // Смена сервера упала в самом скрипте: ApplyAsync вернул исходные DNS, и Smart DNS не осталось вовсе.
            // Один раз возвращаем прежний сервер, как в ветке «сайты не открываются» (аудит DNS-16)
            if (prevServer != null && prevServer.Id != s.Id && DnsSwitcher.GetActive() == null)
                await ReturnPreviousAfterFailedSwitchAsync(s, prevServer, auto);
        }
        finally
        {
            _busyConn = false;
            EndWork();
            load?.Done(loadResult, loadKind);
            await RefreshConnectionAsync();
        }
        if (connected) ReportSystemIssues(auto);
        if (connected && !auto)
        {
            // Сервер выбран пользователем: после автоматической замены сторож вернется на него
            _monitor.ForgetPreferred();
            if (_settings.PreferredServerId != s.Id)
            {
                _settings.PreferredServerId = s.Id;
                try { Storage.Save("settings.json", _settings); } catch (Exception) { }
            }
            var target = s;
            if (prevServer != null && prevServer != s)
                OfferUndo($"Переключено на {s.DisplayName}", hint: RestartHint, undo: async () =>
                {
                    if (!StillConnectedTo(target)) return;
                    await ConnectToAsync(prevServer);
                });
            else if (prevActive == null)
                OfferUndo($"Подключено к {s.DisplayName}", hint: RestartHint, undo: async () =>
                {
                    if (!StillConnectedTo(target)) return;
                    await DisconnectByUserAsync();
                });
        }
        return connected;
    }

    /// <summary>
    /// После подключения: что в системе мешает DNS из CHIMERION (VPN, безопасный DNS браузера, прокси, hosts,
    /// чужие DNS на других адаптерах). Пишет в журнал и показывает, что отключить. Сторожу окно не показывается.
    /// </summary>
    private void ReportSystemIssues(bool quiet)
    {
        var addrs = DnsSwitcher.GetActive()?.OnAdapters ?? new List<string>();
        var issues = SystemCheck.Run(addrs);
        if (issues.Count == 0) { Log("Помех в системе не найдено"); return; }
        foreach (var i in issues) Log($"Помеха: {i.Title}. {i.Fix}");
        if (quiet) { ShowToast($"Найдено помех: {issues.Count}, подробности в журнале", "Warn"); return; }
        DnexDialog.Show("Подключение работает, но ему может мешать",
            string.Join("\n\n", issues.Select(i => $"• {i.Title}\n{i.Fix}")),
            DialogKind.Warn, "Что отключить");
    }

    private async void Disconnect_Click(object sender, RoutedEventArgs e) => await DisconnectByUserAsync();

    /// <summary>Отключение по действию пользователя: после него можно отменить и подключиться обратно.</summary>
    private async Task DisconnectByUserAsync()
    {
        if (_busyConn) { ShowToast("Подождите: идет подключение, отключиться можно после него", "Warn"); return; }
        var active = DnsSwitcher.GetActive();
        var srv = active == null ? null : _servers.FirstOrDefault(x => x.Id == active.ServerId);
        if (await DisconnectAsync("по запросу", announce: srv == null) && srv != null)
            OfferUndo($"Отключено от {srv.DisplayName}", hint: RestartHint, undo: async () =>
            {
                if (DnsSwitcher.GetActive() != null) { Log("Отмена не выполнена: подключение уже изменилось"); return; }
                await ConnectToAsync(srv);
            });
    }

    /// <summary>Отмена подключения безопасна, только пока подключение то же самое: его мог сменить сторож или пользователь.</summary>
    private bool StillConnectedTo(DnsServer s)
    {
        if (DnsSwitcher.GetActive()?.ServerId == s.Id) return true;
        Log("Отмена не выполнена: подключение уже изменилось");
        return false;
    }

    /// <summary>
    /// Отключение: сначала возвращаются исходные DNS, проверки идут потом. probe=false при выходе из программы:
    /// только возврат DNS, без проверок. Возвращает true, если исходные DNS восстановлены.
    /// </summary>
    /// <param name="userWaits">Отключение ждет человек: видно облачко загрузки (замена сервера сторожем идет сама).</param>
    /// <param name="announce">Сообщить «Отключено»; false, когда следом идет сообщение с отменой «Отключено от …».</param>
    private async Task<bool> DisconnectAsync(string reason, bool probe = true, bool userWaits = true, bool announce = true)
    {
        if (_busyConn) return false;
        _busyConn = true;
        _dnsFailure = null;
        bool restored = false;
        BeginWork();
        // При выходе из программы облачко не нужно: окно сейчас закроется
        var load = probe && userWaits ? Loading.Begin(this, "Отключаю…", "Отключаю…", "Возвращаю прежние настройки сети") : null;
        string? loadResult = "Отключиться не удалось";
        var loadKind = LoadResult.Bad;
        try
        {
            SetConnectContent("Отключаю…");
            ProgressText.Text = "Отключаю…";
            // «До» — последняя проверка в подключенном виде. Новая шла бы через DNS, который мог уже умереть,
            // и задержала бы возврат интернета на десятки секунд
            _before = _after ?? _traySnap;
            _after = null;
            await DnsSwitcher.RestoreCheckedAsync(Log);
            ConnectionChanged();
            restored = true;
            (loadResult, loadKind) = ("Защита выключена", LoadResult.Ok);
            _disconnectFailed = false;
            Log($"Отключено ({reason})");
            if (DnsSwitcher.Ipv6NotRestored.Count > 0)
            {
                var names = string.Join(", ", DnsSwitcher.Ipv6NotRestored);
                Log($"IPv6 не включился обратно на адаптере {names}. Включите вручную: Параметры → Сеть и Интернет → " +
                    "Дополнительные сетевые параметры → адаптер → Свойства → «IP версии 6 (TCP/IPv6)». CHIMERION попробует снова при следующем отключении");
                ShowToast($"IPv6 не включился обратно ({names}): как включить вручную, написано в журнале", "Warn");
            }
            if (announce) ShowToast($"Отключено\n{RestartHint}", "Idle");
            Log(RestartHint);
            if (probe)
            {
                _ = DnsSwitcher.ReportStateAsync(Log); // что осталось в системе: в журнал, уведомление его не ждет
                _ = AfterChangeProbeAsync("После отключения", connected: false); // DNS уже вернулись, проверка не держит кнопку
            }
        }
        catch (Exception error) when (error is PowerShellDeniedException or DnsRestoreIncompleteException)
        {
            _disconnectFailed = true;
            ReportDnsFailure(error);
        }
        catch (Exception ex)
        {
            Log("Ошибка отключения: " + ex.Message);
            // Пользователь хотел отключиться: сторож не должен «чинить» подключение обратно, пока его не включат снова
            _disconnectFailed = true;
            if (ex is UacDeclinedException) (loadResult, loadKind) = ("Права не выданы, DNS не изменен", LoadResult.Cancel);
            ShowToast(ex is UacDeclinedException
                ? "Права администратора не выданы: DNS остался прежним. Нажмите «Отключить» еще раз и разрешите изменения"
                : ex is StateFileBusyException
                ? "Файл настроек DNS занят другой программой, сеть не менялась. Нажмите «Отключить» еще раз через минуту"
                : "Отключиться не удалось, подробности в журнале. Если повторное отключение не поможет, запустите reset-dns.cmd рядом с программой", "Bad");
        }
        finally
        {
            _busyConn = false;
            EndWork();
            load?.Done(loadResult, loadKind);
            await RefreshConnectionAsync();
        }
        return restored;
    }

    /// <summary>Сколько проверка без подключения годится как снимок «до» нового подключения.</summary>
    internal static readonly TimeSpan FreshSnapshotFor = TimeSpan.FromMinutes(20);
    /// <summary>Когда менялось подключение: снимки старше не описывают текущее состояние сети.</summary>
    private DateTime _connChangedAt = DateTime.MinValue;
    /// <summary>Номер смены подключения: фоновая проверка устаревшего состояния свой итог не записывает.</summary>
    private int _connGeneration;
    /// <summary>Идет фоновая проверка после подключения или отключения.</summary>
    private int _afterProbes;
    private bool _afterProbeRunning => _afterProbes > 0;

    private void ConnectionChanged() { _connChangedAt = DateTime.Now; _connGeneration++; _trayFails = 0; ConnectionProbe.Gate.Invalidate(); }

    /// <summary>
    /// Проверка после смены подключения в фоне: снимок «после», сравнение, журнал, репутация адреса выхода.
    /// Если за это время подключение снова сменилось, итог не записывается.
    /// </summary>
    private async Task AfterChangeProbeAsync(string title, bool connected, bool leakTest = true)
    {
        int generation = _connGeneration;
        _afterProbes++;
        RefreshDashboard();
        try
        {
            if (!connected) await Task.Delay(500); // Windows успевает применить возвращенные DNS
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(connected ? 45 : 20));
            var snap = await ConnectionProbe.TakeAsync(_settings, limit.Token, leakTest: leakTest);
            if (generation != _connGeneration) return;
            _after = snap;
            ShowCompare(disconnected: !connected);
            if (connected) { SetTraySnapshot(snap); _ = CheckEgressReputationAsync(snap); }
            LogSnapshot(title, snap);
        }
        catch (OperationCanceledException) { Log($"{title}: проверка не уложилась во время"); }
        catch (Exception ex) { Log($"{title}: проверка не удалась: {ex.Message}"); }
        finally
        {
            _afterProbes--;
            RefreshDashboard();
        }
    }

    /// <summary>Обновляет плашку и кнопки по фактическому состоянию (файл подключения + системный DNS).</summary>
    private async Task RefreshConnectionAsync(bool resetMonitor = true)
    {
        await RefreshCurrentDnsAsync();
        ModeWindow.Refresh();
        var active = DnsSwitcher.GetActive();
        var unconfirmed = active != null && !NoAutoDns && !await DnsSwitcher.IsAppliedAsync(active);
        if (!ReferenceEquals(active, DnsSwitcher.GetActive())) return;
        _dnsUnconfirmed = unconfirmed || active?.Pending == true;
        bool on = active != null && !_dnsUnconfirmed;
        // Стиль кнопки не меняем: цвет плавно переходит от синего к красному (см. AnimateConnectColor).
        var connText = _dnsUnconfirmed ? "Вернуть настройки" : on ? "Отключить" : "Подключить";
        ConnectButton.Content = connText;
        CompactConnect.Content = connText;
        ConnectButton.ToolTip = active != null ? "Вернуть исходные настройки DNS" : "Подключиться к выбранному серверу. По умолчанию выбирается лучший";
        AnimateConnectColor(on ? "BadSoft" : "AccentButton");
        UpdateSwitchButton();
        var activeName = on ? (_servers.FirstOrDefault(x => x.Id == active!.ServerId)?.ShortName ?? DnsServer.Clip(active!.Name)) : null;
        ConnText.Text = _dnsUnconfirmed ? "Подключение не подтверждено" : on ? $"Подключено · {activeName}" : "Не подключено: нажмите «Подключить»";
        UpdateTray(on ? _servers.FirstOrDefault(x => x.Id == active!.ServerId) : null, activeName);
        foreach (var srv in _servers) srv.IsConnected = on && srv.Id == active!.ServerId;
        _view?.Refresh(); // подключенный сервер поднимается наверх
        UpdateTrayServices();
        UpdateHeaderStats();
        // По ссылке на палитру, а не снимком: при смене темы карточка перекрашивается вместе со всем окном
        ConnPill.SetResourceReference(Border.BorderBrushProperty, on ? "Ok" : "Border");
        ConnPill.SetResourceReference(Border.BackgroundProperty, on ? "OkSoft" : "Surface");
        if (resetMonitor) _monitor.Reset();
        RefreshDashboard();
        if (active != null) _watchdog.Start(); else _watchdog.Stop();
        UpdateConnectionLocation();
        UpdateTopList(); // флаги и страны появились: блок «Лучшие по стабильности» перерисуется с ними
        UpdateStatusVisuals();
    }


    /// <summary>
    /// После запуска: следы оборванного изменения сети. Устаревшая копия убирается сама, откат требует прав и идет из «Диагностики».
    /// </summary>
    private async Task CheckStartupStateAsync()
    {
        if (NoAutoDns) return;
        var issues = await InspectStartupAsync(0);
        // Прежний посредник DoH (отдельный процесс через Планировщик) заменен прокси внутри программы: его задания,
        // процессы и файлы больше не нужны. Подключение через него переводит на прокси EnsureConnectionAfterStartAsync
        await LegacyRelayCleanup.RunAsync(Log);
        if (issues.Contains(StartupIssue.DnsNotRestored)) ShowToast(new DnsRestoreIncompleteException().Message, "Warn");
        else if (issues.Any(StartupCheck.NeedsRestore)) ShowToast("Прошлый запуск оборвался: верните настройки сети в «Диагностике»", "Warn");
    }

    /// <summary>Сколько раз повторять проверку после запуска, пока запись о подключении занята другой программой.</summary>
    private const int StartupBusyRetries = 5;

    private async Task<List<StartupIssue>> InspectStartupAsync(int attempt)
    {
        var issues = await Task.Run(() => StartupCheck.Inspect(StartupCheck.Current(_tools)));
        foreach (var issue in issues)
        {
            if (issue == StartupIssue.StaleBackup) { DnsSwitcher.DropStaleBackup(); Log("Устаревшая копия настроек DNS убрана"); }
            else Log($"После запуска: {StartupCheck.Describe(issue)}");
        }
        // Запись о подключении занята (антивирус, резервное копирование при загрузке): следы не проверялись, сеть не менялась.
        // Повтор через минуту, когда файл скорее всего освободится (аудит DNS-04)
        if (DnsSwitcher.ActiveUnread)
        {
            var again = attempt < StartupBusyRetries;
            Log("Файл подключения занят другой программой: следы прошлого запуска не проверялись, сеть не менялась" +
                (again ? ". Повторю через минуту" : ""));
            if (again) _ = RetryStartupInspectAsync(attempt + 1);
        }
        return issues;
    }

    private async Task RetryStartupInspectAsync(int attempt)
    {
        await Task.Delay(TimeSpan.FromMinutes(1));
        var issues = await InspectStartupAsync(attempt);
        if (issues.Contains(StartupIssue.DnsNotRestored)) ShowToast(new DnsRestoreIncompleteException().Message, "Warn");
        else if (issues.Any(StartupCheck.NeedsRestore)) ShowToast("Прошлый запуск оборвался: верните настройки сети в «Диагностике»", "Warn");
    }

    /// <summary>
    /// После запуска (обычно вместе с Windows): если было подключение, проверяет, что DNS на месте, и возвращает его.
    /// Статический DNS обычно переживает перезагрузку, но его сбрасывают обновления Windows, новый адаптер
    /// (другой Wi-Fi, USB-модем) или другие программы. Сеть после загрузки поднимается не сразу: ждем до 90 секунд.
    /// </summary>
    private async Task EnsureConnectionAfterStartAsync()
    {
        using var cause = NetHistory.Because("возврат подключения после запуска Windows");
        if (DnsSwitcher.GetActive() is not { } active) return;
        // Копия данных для тестов и снимков: подключение в ней чужое, DNS этого компьютера не трогаем
        if (Environment.GetEnvironmentVariable("DNEX_NO_AUTORESTORE") == "1") return;
        // Аварийная запись не является просьбой повторить оборванное переключение.
        if (active.Pending)
        {
            ShowToast(new DnsUnconfirmedException().Message, "Warn");
            return;
        }
        // Подключение через DoH-прокси программы: прокси живет в программе, поднимаем его сразу, до ожидания сети.
        // До этого DNS шел через прежний DNS сети, который стоит на адаптерах после прокси
        bool proxyOk = await DnsSwitcher.EnsureProxyAsync(active, Log);
        // Подключение через прежний посредник (0.1.120–0.1.125) и прокси, который не встал на свой адрес: ставим заново
        bool reconnect = active.RelayChannel != null || !proxyOk;
        // Режим «Два DNS»: кроме адаптеров проверяем правила NRPT (их мог снять откат системы или другая программа)
        if (ConnectionMonitor.Mine(active).Count == 0 && !active.Split) return;

        var waitUntil = DateTime.Now.AddSeconds(90);
        bool waited = false;
        while (!await SystemCheck.NetworkUpAsync())
        {
            if (DateTime.Now > waitUntil)
            {
                Log("После запуска сети нет. Подключение проверит сторож, когда сеть появится");
                return;
            }
            if (!waited) Log("Жду сеть, чтобы проверить подключение…");
            waited = true;
            await Task.Delay(3000);
        }

        var current = await DnsSwitcher.GetCurrentAddressesAsync();
        var adapters = await DnsSwitcher.GetCurrentAdapterAddressesAsync();
        if (reconnect)
        {
            Log(active.RelayChannel != null ? "Подключение шло через прежний посредник DoH. Перевожу его на DoH-прокси программы"
                                            : "DoH-прокси программы не встал на прежний адрес. Ставлю подключение заново");
            if (_servers.FirstOrDefault(x => x.Id == active.ServerId) is { } again && await ConnectToAsync(again, auto: true)) return;
            if (_uacDeclined) return;
            Log("Поставить подключение заново не вышло. Возвращаю исходные настройки DNS");
            try { await DnsSwitcher.RestoreCheckedAsync(Log); }
            catch (Exception ex) { Log("Вернуть исходные настройки DNS не удалось: " + ex.Message); }
            await RefreshConnectionAsync();
            return;
        }
        if (!ConnectionMonitor.NeedsRestore(active, current, SplitDns.RulesPresent(), out bool rulesLost, adapters))
        {
            if (_dnsUnconfirmed) await RefreshConnectionAsync();
            Log($"DNS «{active.Name}» на месте");
            return;
        }
        Log(rulesLost && active.NeedsProxyNrpt && !active.ProxyNrpt
                ? $"Подключение сделано до обновления: закрепляю домены ИИ за DoH-прокси и ставлю «{active.Name}» заново"
            : rulesLost ? $"После запуска правила для доменов ИИ пропали. Возвращаю «{active.Name}»"
                      : $"После запуска DNS системы другой ({string.Join(", ", current)}). Возвращаю «{active.Name}»");
        if (_servers.FirstOrDefault(x => x.Id == active.ServerId) is not { } server)
        {
            Log($"Сервера «{active.Name}» больше нет в списке. Подключаюсь к лучшему по стабильности");
            await SwitchToNextBestAsync(active);
            return;
        }
        if (await ConnectToAsync(server, auto: true))
        {
            Log($"Подключение «{server.DisplayName}» возвращено");
            return;
        }
        if (_uacDeclined) return; // запрос прав отклонен: замену не ищем, это были бы новые запросы
        Log($"«{server.DisplayName}» не отвечает. Ищу замену");
        await SwitchToNextBestAsync(active);
    }

    /// <summary>
    /// Сторож, пока подключено:
    /// 1) сети нет вообще (сон, загрузка, смена Wi-Fi) — ждет, неудачей это не считается;
    /// 2) DNS системы сбросила другая программа или Windows — возвращает подключение;
    /// 3) DNS не отвечает 3 раза подряд — переключает на следующий лучший по стабильности сервер.
    ///    Отключается и возвращает исходные DNS, только если замена не нашлась.
    /// </summary>
    private async void Watchdog_Tick(object? sender, EventArgs e)
    {
        // Один замер может идти дольше интервала сторожа: второй, начатый поверх, посчитал бы те же неудачи дважды
        // и сменил сервер раньше времени. Сбой одного замера не роняет программу, а пишется в журнал (аудит UI-11)
        if (_watchdogBusy) return;
        _watchdogBusy = true;
        try { await WatchdogTickCoreAsync(); }
        catch (Exception ex) { Log($"Сторож: замер прервался: {ex.Message}"); }
        finally { _watchdogBusy = false; }
    }

    private bool _watchdogBusy;

    private async Task WatchdogTickCoreAsync()
    {
        using var cause = NetHistory.Because("сторож");
        if (NoAutoDns) return; // копия данных: подключение в ней чужое
        if (Watchdog.IsChecked != true || _busyConn || _autoPicking) return; // автоподбор сам переключает серверы
        if (_disconnectFailed) return; // пользователь пытался отключиться: подключение не возвращаем
        if (_uacDeclined) return;      // в правах отказали: без действия пользователя запрос не повторяем
        var active = DnsSwitcher.GetActive();
        if (active == null || active.Pending) { _watchdog.Stop(); return; }

        bool up = await SystemCheck.NetworkUpAsync();
        var current = up ? await DnsSwitcher.GetCurrentAddressesAsync() : new List<IPAddress>();
        var adapters = up ? await DnsSwitcher.GetCurrentAdapterAddressesAsync() : new();
        bool rulesPresent = !active.UsesNrpt || SplitDns.RulesPresent();
        var vpns = up ? SystemCheck.ActiveVpns() : new List<string>();
        var verdict = await _monitor.TickAsync(active, up, current, rulesPresent,
            () => ConnectionAnswersAsync(active), vpns.Count > 0, adapters,
            () => SystemCheck.PublicDnsAnswersAsync(TimeSpan.FromSeconds(5)));
        // Проверки шли несколько секунд: за это время пользователь мог начать подключение или отключиться.
        // Тогда решение сторожа устарело: чинить чужое действие нельзя, иначе он сообщил бы о ложном сбое
        if (WatchdogStale(active)) return;
        if (up && _dnsUnconfirmed != ConnectionMonitor.NeedsRestore(active, current, rulesPresent, out _, adapters))
        {
            await RefreshConnectionAsync(resetMonitor: false);
            if (WatchdogStale(active)) return;
        }
        switch (verdict)
        {
            case ConnectionMonitor.Verdict.Ok:
                if (_monitor.Recovered)
                    Notify($"«{DnsServer.Clip(active.Name)}» снова отвечает, подключение работает", "Ok",
                           logLine: $"Сторож: «{active.Name}» снова отвечает", feature: FeatureWatchdog);
                await TryReturnToPreferredAsync(active);
                return;
            case ConnectionMonitor.Verdict.NetworkTrouble:
                // Молчат и сервер, и обычные DNS: менять сервер бесполезно, а винить его неверно
                if (_monitor.OutageReported) { Log("Сторож: сеть по-прежнему не пропускает DNS-запросы, жду. Сервер не меняю"); return; }
                _monitor.ReportOutage();
                Notify($"Не отвечает ни «{DnsServer.Clip(active.Name)}», ни обычные DNS: похоже, пропал интернет или провайдер ограничил доступ. " +
                       "Сервер не меняю, он тут ни при чем. Когда связь вернется, сообщу", "Warn",
                       logLine: $"Сторож: «{active.Name}» и обычные DNS (Яндекс, Cloudflare, Google) не отвечают. Похоже, дело в сети, а не в сервере. Сервер не меняю",
                       feature: FeatureWatchdog);
                return;
            case ConnectionMonitor.Verdict.WaitNetwork:
                if (_monitor.FirstNoNetwork) Log("Сторож: нет сети, жду. Подключение не трогаю");
                return;
            case ConnectionMonitor.Verdict.Restore:
                // Защита от сброса: на адаптерах должны стоять адреса подключения, в «Двух DNS» и правила NRPT
                Log(!rulesPresent ? $"Сторож: пропали правила для доменов ИИ. Возвращаю «{active.Name}»"
                                  : $"Сторож: DNS системы сброшен ({string.Join(", ", current)}). Возвращаю «{active.Name}»");
                HideUndo();
                if (_servers.FirstOrDefault(x => x.Id == active.ServerId) is { } same && await ConnectToAsync(same, auto: true))
                    ShowToast($"DNS был сброшен. Подключение «{same.DisplayName}» возвращено", "Warn");
                else
                    ShowToast("DNS был сброшен, вернуть подключение не удалось: подробности в журнале", "Bad");
                return;
            case ConnectionMonitor.Verdict.VpnHolds:
                if (_monitor.FirstVpnHold)
                {
                    Log($"Сторож: работает VPN ({string.Join(", ", vpns)}), DNS сейчас определяет он. Пока VPN включен, " +
                        "CHIMERION не возвращает DNS и не меняет сервер. Когда VPN выключат, подключение проверится и вернется само");
                    ShowToast("Работает VPN: пока он включен, CHIMERION не спорит с ним за DNS", "Warn");
                }
                return;
            case ConnectionMonitor.Verdict.Conflict:
                // DNS сбрасывают следом за каждым возвратом: со сторожем спорит другая программа. Дальше он не вмешивается,
                // иначе спор шел бы бесконечно, а без прав администратора еще и с запросом UAC каждую минуту
                _uacDeclined = true;
                Log($"Сторож: DNS сбрасывают снова и снова ({ConnectionMonitor.MaxRestores} раза за {ConnectionMonitor.RestoreWindow.TotalMinutes:0} минут), " +
                    $"сейчас стоит {string.Join(", ", current)}. Похоже, его меняет другая программа: VPN, антивирус, «оптимизатор» сети. " +
                    "Сторож больше не возвращает подключение. Закройте такую программу и нажмите «Подключить»");
                ShowToast("DNS постоянно меняет другая программа: сторож перестал спорить, подробности в журнале", "Bad");
                return;
            case ConnectionMonitor.Verdict.Failing:
                Log($"Сторож: DNS не отвечает ({_monitor.Fails}/{ConnectionMonitor.FailsBeforeSwitch})");
                // DoH-прокси программы мог остановиться (ошибка приема): пробуем поднять его снова.
                if (active.ProxyListen != null && !DnsSwitcher.DohProxyRunning(active.ProxyListen) && await DnsSwitcher.EnsureProxyAsync(active, Log))
                    Log("Сторож: DoH-прокси программы перезапущен");
                return;
            case ConnectionMonitor.Verdict.SwitchServer:
                Log($"Сторож: DNS не отвечает ({ConnectionMonitor.FailsBeforeSwitch}/{ConnectionMonitor.FailsBeforeSwitch})");
                await SwitchToNextBestAsync(active);
                return;
        }
    }

    /// <summary>
    /// Отвечает ли сервер подключения. Спрашиваем его напрямую, а не DNS системы: за DoH-прокси на Windows 10 и за
    /// запасным сервером стоит другой DNS, и через него сайты открываются, даже когда сервер давно молчит. Сервера
    /// нет в списке (удален) — остается проверка DNS системы.
    /// </summary>
    private async Task<bool> ConnectionAnswersAsync(DnsSwitcher.ActiveConnection active)
    {
        if (_servers.FirstOrDefault(x => x.Id == active.ServerId) is not { } server)
            return await DnsSwitcher.SystemDnsWorksAsync(ProbeHosts, TimeSpan.FromSeconds(8));
        return await new ServerChecker(_settings).MeasurePingAsync(server, CancellationToken.None) != null;
    }

    /// <summary>
    /// Сторож перевел подключение на замену, а сервер, выбранный пользователем, снова отвечает несколько проверок
    /// подряд: возвращаемся на него. Без этого человек оставался на случайном сервере после минутного сбоя своего.
    /// </summary>
    private async Task TryReturnToPreferredAsync(DnsSwitcher.ActiveConnection active)
    {
        if (_settings.PreferredServerId is not { } pid || pid == active.ServerId || !AutoSwitchOk
            || _servers.FirstOrDefault(x => x.Id == pid) is not { } pref || pref.IsPromo)
        {
            _monitor.ForgetPreferred();
            return;
        }
        bool answers = await new ServerChecker(_settings).MeasurePingAsync(pref, CancellationToken.None) != null;
        if (WatchdogStale(active) || !_monitor.PreferredAnswers(answers)) return;
        Log($"Сторож: «{pref.DisplayName}», выбранный вами, снова отвечает ({ConnectionMonitor.PreferredChecks} проверки подряд). Возвращаю его вместо «{active.Name}»");
        HideUndo();
        if (await ConnectToAsync(pref, auto: true))
            Notify($"«{pref.DisplayName}» снова отвечает: подключение возвращено на него", "Ok", logLine: null, feature: FeatureWatchdog);
    }

    /// <summary>Подключение сменилось или занято другим действием, пока сторож проверял сеть.</summary>
    private bool WatchdogStale(DnsSwitcher.ActiveConnection seen) =>
        _busyConn || DnsSwitcher.GetActive() is not { } now || now.ServerId != seen.ServerId || now.Since != seen.Since;

    /// <summary>Сервер умер: пробуем до трех следующих по стабильности (при равенстве избранные и с меньшим пингом).</summary>
    /// <param name="byUser">Пользователь сам согласился сменить сервер (щелчок по уведомлению): тогда настройка
    /// «Программа может сама менять сервер» не мешает.</param>
    private DateTime _noSwitchNotified = DateTime.MinValue;

    private async Task SwitchToNextBestAsync(DnsSwitcher.ActiveConnection active, bool byUser = false)
    {
        using var cause = byUser ? null : NetHistory.Because("замена сервера: прежний перестал отвечать");
        if (!byUser && SessionOn)
        {
            _monitor.ReportOutage();
            ReportSessionDown(active, $"«{DnsServer.Clip(active.Name)}» не отвечает");
            return;
        }
        if (!byUser && !_settings.AllowServerSwitch)
        {
            // Сторож зовет сюда каждые три неудачи подряд: без ограничения уведомление повторялось бы каждые 3 минуты
            if (DateTime.Now - _noSwitchNotified < TimeSpan.FromMinutes(30)) return;
            _noSwitchNotified = DateTime.Now;
            _monitor.ReportOutage();
            // Смена сервера выключена в настройках: подключение не трогаем, только сообщаем. Сюда сторож приходит,
            // только когда обычные DNS отвечают: интернет есть, молчит именно сервер
            var name = DnsServer.Clip(active.Name);
            Notify(ConnectionMonitor.IsChimerionDns(_servers.FirstOrDefault(x => x.Id == active.ServerId))
                       ? $"Ваш сервер CHIMERION DNS «{name}» не отвечает, хотя остальной интернет работает. Подождите несколько минут, я сообщу, когда он оживет. " +
                         "Не оживет за 10 минут: нажмите «Сообщить о сбое». Чужой сервер выбирайте только вручную: сервисы могут увидеть другую страну"
                       : $"«{name}» не отвечает, хотя остальной интернет работает: сбой на сервере или провайдер закрыл к нему доступ. " +
                         "Сервер сам не меняю: это выключено в «Сторож и трей». Подождите, я сообщу, когда он оживет, или выберите другой сервер вручную",
                   "Bad", logLine: $"Сторож: «{active.Name}» не отвечает (обычные DNS отвечают), смена сервера выключена в настройках", feature: FeatureWatchdog);
            return;
        }
        HideUndo(); // подключение меняется без пользователя: прежняя отмена больше не про то же состояние
        // Сначала запасной сервер подключения: Windows, скорее всего, уже работает через него
        var next = ConnectionMonitor.Replacements(_servers.Where(Usable), active, fit: SafetyFit);
        if (active.BackupId is { } bid && _servers.FirstOrDefault(x => x.Id == bid && x.Status == ServerStatus.Ok && !x.IsJunk) is { } bk)
            next = next.Where(x => x.Id != bid).Prepend(bk).ToList();
        foreach (var s in next)
        {
            if (_uacDeclined) return; // в правах отказали: ни следующих серверов, ни отключения без пользователя
            // Между попытками подключение меняют сами попытки (неудачная откатывает DNS), поэтому здесь проверяется
            // только, не занялся ли подключением пользователь
            if (_busyConn) return;
            Log($"Сторож: «{active.Name}» не отвечает. Переключаюсь на следующий по стабильности: «{s.DisplayName}»");
            if (await ConnectToAsync(s, auto: true))
            {
                ShowToast($"Сервер не отвечал. Переключено на {s.DisplayName}", "Warn");
                return;
            }
        }
        if (_busyConn || _uacDeclined) return; // пользователь уже что-то делает сам или отказал в правах
        Log(_settings.AccountSafetyGuard ? "Сторож: замены с той же страной выхода не нашлось. Отключаюсь и возвращаю исходные DNS"
                                         : "Сторож: замена не нашлась. Отключаюсь и возвращаю исходные DNS");
        if (!await DisconnectAsync("сервер перестал отвечать, замена не нашлась", userWaits: false)) return;
        DnexDialog.Show($"«{active.Name}» перестал отвечать",
            _settings.AccountSafetyGuard
                ? "Рабочей замены с той же страной выхода не нашлось, а менять страну сама программа не будет: это грозит баном аккаунта. CHIMERION отключилась и вернула исходные настройки DNS. Сервер с другой страной можно выбрать вручную, на свой риск."
                : "Рабочей замены не нашлось. CHIMERION отключилась и вернула исходные настройки DNS.", DialogKind.Warn, "Сторож");
    }


    private HashSet<string> _vpnSeen = new();

    /// <summary>Когда сменилась сеть (другой Wi-Fi, пробуждение, обрыв). Страны, измеренные раньше, текущее подключение не подтверждают.</summary>
    private DateTime _netChangedAt = DateTime.MinValue;
    private string _netSignature = "";
    /// <summary>Перепроверка после смены сети: Windows шлет несколько событий подряд, проверяем один раз, когда сеть успокоится.</summary>
    private readonly DispatcherTimer _netRecheck = new() { Interval = TimeSpan.FromSeconds(6) };

    /// <summary>Следит за сетью: если при подключенном CHIMERION включили VPN, предупреждает; после смены сети перепроверяет страну.</summary>
    private void WatchVpn()
    {
        _vpnSeen = SystemCheck.ActiveVpns().ToHashSet();
        _netSignature = SystemCheck.NetworkSignature();
        _netRecheck.Tick += (_, _) => { _netRecheck.Stop(); RecheckAfterNetworkChange(); };
        System.Net.NetworkInformation.NetworkChange.NetworkAddressChanged += (_, _) => Dispatcher.BeginInvoke(OnNetworkChanged);
    }

    /// <summary>Подключено, сеть сменилась: полная проверка с измерением страны.</summary>
    private void RecheckAfterNetworkChange()
    {
        if (DnsSwitcher.GetActive() == null || _busyConn || _afterProbeRunning) return;
        Log("Подключение изменилось. Проверяю, можно ли продолжать");
        _ = AfterChangeProbeAsync("После смены сети", connected: true, leakTest: false);
    }

    private void OnNetworkChanged()
    {
        // Событие приходит и без настоящей смены (адреса IPv6, виртуальные адаптеры): сверяем адреса и шлюзы
        var sig = SystemCheck.NetworkSignature();
        if (sig != _netSignature)
        {
            _netSignature = sig;
            _netChangedAt = DateTime.Now;
            _trayFullAt = DateTime.MinValue; // следующая проверка трея снова меряет страну
            _trayFails = 0;
            ConnectionProbe.Gate.Invalidate(); // результат до смены сети не про текущее подключение
            _netRecheck.Stop();
            _netRecheck.Start();
        }
        var now = SystemCheck.ActiveVpns().ToHashSet();
        var added = now.Except(_vpnSeen).ToList();
        _vpnSeen = now;
        if (added.Count == 0 || DnsSwitcher.GetActive() == null) return;
        var text = $"Включен VPN: {string.Join(", ", added)}. Пока он работает, DNS из CHIMERION может не действовать";
        Log(text);
        ShowToast(text, "Warn"); // при спрятанном окне ShowToast сам покажет уведомление Windows (раньше их было два)
    }
    private Func<Task>? _undo;
    private readonly DispatcherTimer _undoTimer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private DateTime _undoDeadline;
    private TimeSpan _undoLeft;
    private bool _undoPaused;

    /// <summary>
    /// Панель «Отменить» на 8 секунд: что сделано, вторая строка с пояснением, полоска и секунды до исчезновения.
    /// Отменить можно кнопкой или Ctrl+Z. Новое действие заменяет предыдущее. Уведомление справа внизу при этом
    /// не показывается, чтобы внизу не висели две панели.
    /// </summary>
    /// <summary>Сообщение с отменой в облачке загрузки (заменило панель «Отменить» внизу окна).</summary>
    private CloudNotice? _undoNotice;

    private void OfferUndo(string text, Func<Task> undo, string? hint = null)
    {
        _undoNotice?.Close();
        _undoNotice = null;
        _undo = undo;
        HideToast();
        // Одна плашка внизу: отмена с отсчетом идет в облачко. Если там идет действие, отмена покажется сразу после него,
        // перед итогом. Отменить можно и кнопкой, и Ctrl+Z, пока идет отсчет; под мышью отсчет стоит
        CloudNotice? notice = null;
        notice = Loading.Offer(this, text, hint, "Отменить", UndoTime,
            onAction: () =>
            {
                if (_busyConn) { Log("Отменить можно после окончания подключения или отключения"); return false; }
                _ = RunUndoAsync();
                return true;
            },
            onEnd: () => { if (_undoNotice == notice) { _undoNotice = null; _undo = null; } });
        if (notice != null)
        {
            _undoNotice = notice;
            _undoTimer.Stop();
            UndoBar.Visibility = Visibility.Collapsed;
            return;
        }
        UndoText.Text = text;
        SetUndoHint(hint);
        HideToast();
        UndoBar.Visibility = Visibility.Visible;
        UndoBar.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0, 1, Motion(180)));
        _undoPaused = false;
        StartUndoCountdown(UndoTime);
    }

    private void SetUndoHint(string? hint)
    {
        UndoHint.Text = hint ?? "";
        UndoHint.Visibility = string.IsNullOrWhiteSpace(hint) ? Visibility.Collapsed : Visibility.Visible;
    }

    private void StartUndoCountdown(TimeSpan left)
    {
        _undoDeadline = DateTime.Now + left;
        UndoTimeScale.BeginAnimation(ScaleTransform.ScaleXProperty,
            new DoubleAnimation(left.TotalSeconds / UndoTime.TotalSeconds, 0, new Duration(left)));
        UndoSeconds.Text = $"{Math.Ceiling(left.TotalSeconds)} с";
        _undoTimer.Start();
    }

    private void UndoTick()
    {
        var left = _undoDeadline - DateTime.Now;
        if (left <= TimeSpan.Zero) { HideUndo(); return; }
        UndoSeconds.Text = $"{Math.Ceiling(left.TotalSeconds)} с";
    }

    // Под мышью отсчет стоит: можно спокойно прочитать и нажать
    private void UndoBar_MouseEnter(object sender, MouseEventArgs e)
    {
        if (_undo == null || _undoPaused) return;
        _undoPaused = true;
        _undoLeft = _undoDeadline - DateTime.Now;
        _undoTimer.Stop();
        var now = UndoTimeScale.ScaleX;
        UndoTimeScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        UndoTimeScale.ScaleX = now;
    }

    private void UndoBar_MouseLeave(object sender, MouseEventArgs e)
    {
        if (_undo == null || !_undoPaused) return;
        _undoPaused = false;
        StartUndoCountdown(_undoLeft > TimeSpan.FromSeconds(1.5) ? _undoLeft : TimeSpan.FromSeconds(1.5));
    }

    private void HideUndo()
    {
        _undoNotice?.Close();
        _undoNotice = null;
        _undo = null;
        _undoPaused = false;
        _undoTimer.Stop();
        if (UndoBar.Visibility != Visibility.Visible) return;
        var fade = new DoubleAnimation(0, Motion(160));
        fade.Completed += (_, _) => { if (_undo == null) UndoBar.Visibility = Visibility.Collapsed; };
        UndoBar.BeginAnimation(UIElement.OpacityProperty, fade);
    }

    private async Task RunUndoAsync()
    {
        // Во время подключения или отключения отмена подождет: иначе две смены DNS пошли бы одновременно
        if (_busyConn) { Log("Отменить можно после окончания подключения или отключения"); return; }
        var undo = _undo;
        HideUndo();
        if (undo == null) return;
        try { await undo(); }
        catch (Exception ex) { Log("Отменить не удалось: " + ex.Message); }
    }

    private async void Undo_Click(object sender, RoutedEventArgs e) => await RunUndoAsync();
    private void UndoClose_Click(object sender, RoutedEventArgs e) => HideUndo();

    private async Task RefreshCurrentDnsAsync()
    {
        try { CurrentDns.Text = await DnsSwitcher.GetCurrentAsync(); }
        catch (Exception ex) { CurrentDns.Text = "ошибка: " + ex.Message; }
    }

    /// <summary>Запоминает свежий снимок для трея и перезапускает отсчет до следующей проверки.</summary>
    private readonly EgressWatch _egressWatch = new();

    /// <summary>
    /// Страна, из которой сервис видит подключение, сменилась без смены сервера: прокси перевел трафик на другой узел.
    /// Предупреждение в журнал, на экран и в трей (если окно скрыто). Выход в страну, где сервис закрыт, отмечается красным.
    /// </summary>
    /// <summary>
    /// Страна выхода сменилась и подтвердилась двумя проверками подряд (EgressWatch). Одно спокойное уведомление на
    /// все сервисы сразу: что сменилось, почему (прокси сервера или запасной сервер) и что сделать, если страну нужно
    /// сохранить. Слово «регион» не используем: аккаунт от этого регион не меняет.
    /// </summary>
    private void CheckEgressChange(NetSnapshot snap)
    {
        var active = DnsSwitcher.GetActive();
        // Только страны, измеренные этой проверкой: перенесенная из прошлой не подтверждает и не опровергает смену
        var changes = _egressWatch.Update(active?.ServerId.ToString(), snap.Services.Select(s => (s.Name, snap.Measured(s) ? s.Egress!.Country : null)));
        if (changes.Count == 0 || active == null) return;
        // Сервис без подмены адреса: запрос ушел мимо сервера, через DNS сети, и сервис видит реальную страну
        var leaked = snap.Services.Where(s => !s.Proxied).Select(s => s.Name).ToHashSet();
        foreach (var g in changes.GroupBy(c => (c.From, c.To, c.ToClosed, Leak: leaked.Contains(c.Service))))
        {
            var names = g.Select(c => c.Service).ToList();
            var who = names.Count == 1 ? names[0] : string.Join(", ", names.Take(names.Count - 1)) + " и " + names[^1];
            var verb = names.Count == 1 ? "видит" : "видят";
            var from = GeoLocation.CountryName(g.Key.From);
            var to = GeoLocation.CountryName(g.Key.To);
            var backup = active.BackupId is { } bid ? _servers.FirstOrDefault(x => x.Id == bid) : null;
            bool viaBackup = backup != null && backup.EgressBy.Values.Any(e => string.Equals(e.Country, g.Key.To, StringComparison.OrdinalIgnoreCase));
            var text = viaBackup
                ? $"{who} сейчас {verb} вас из страны {to}, а не {from}: основной сервер не ответил вовремя, и Windows пошла через запасной {backup!.ShortName}. Чтобы страна не менялась, выключите запасной сервер в настройках («Сторож и трей»)"
                : $"Прокси сервера {DnsServer.Clip(active.Name)} сменил страну выхода: {who} теперь {verb} вас из страны {to}, раньше {from}. Если важно сохранить прежнюю страну, переключитесь на сервер с выходом в стране {from}";
            if (g.Key.ToClosed) text = $"{who} {verb} вас из страны {to}, там сервис не работает. Переключитесь на другой сервер";
            if (g.Key.Leak)
            {
                // Сервер тут ни при чем: менять его бесполезно, нужно вернуть запросы на него
                text = $"{who} {verb} вас из страны {to}, а не {from}: запросы прошли мимо сервера {DnsServer.Clip(active.Name)}, через DNS сети. Ставлю подключение заново";
                _ = RepairBypassAsync(active, who);
            }
            Log("Смена страны выхода: " + text);
            ShowToast(text, g.Key.ToClosed ? "Bad" : "Warn"); // при спрятанном окне ShowToast сам покажет уведомление Windows
        }
    }

    /// <summary>Переключает на самый надежный из рабочих серверов, кроме текущего.</summary>
    private async Task SwitchToBestAsync()
    {
        if (_busyConn) { ShowToast("Подождите: идет подключение", "Warn"); return; }
        var active = DnsSwitcher.GetActive();
        var best = _servers
            .Where(s => (s.Status == ServerStatus.Ok || s.Status == ServerStatus.Partial) && s.Id != active?.ServerId && Usable(s))
            .OrderByDescending(s => SafetyFit?.Invoke(s) ?? 0) // сначала с привычной страной выхода; иначе ConnectToAsync спросит подтверждение
            .ThenBy(s => s.Rank)
            .FirstOrDefault();
        if (best == null)
        {
            ShowToast("Другого рабочего сервера нет. Проверьте список.", "Warn");
            return;
        }
        Log($"Переключение на лучший сервер: {best.DisplayName}");
        await ConnectToAsync(best);
    }

    /// <summary>На кнопке «Подключить» — текст текущего шага. Ход работы показывает облачко загрузки внизу окна.</summary>
    private void SetConnectContent(string text)
    {
        ConnectButton.Content = BuildConnectContent(text);
        CompactConnect.Content = BuildConnectContent(text);
    }

    /// <summary>Содержимое кнопки подключения: текст текущего шага.</summary>
    private StackPanel BuildConnectContent(string text)
    {
        // Цвет надписи кнопки (подобран по контрасту с ее заливкой): белый терялся на лаймовой кнопке
        var fg = ConnectButton.Foreground as Brush ?? Brushes.White;
        var sp = new StackPanel { Orientation = Orientation.Horizontal };
        sp.Children.Add(new TextBlock { Text = text, FontWeight = FontWeights.SemiBold, Foreground = fg });
        return sp;
    }

    private void AnimateConnectColor(string key)
    {
        var target = ((SolidColorBrush)FindResource(key)).Color;
        // Текст по контрасту с заливкой: свой цвет кнопок может быть светлым. «Отключить» — спокойная кнопка
        // с красным текстом: из двух красных берется тот, что контрастнее на фоне темы
        var fg = ThemeColors.OnFill(target);
        if (key == "BadSoft")
        {
            var bad = ((SolidColorBrush)FindResource("Bad")).Color;
            var badButton = ((SolidColorBrush)FindResource("BadButton")).Color;
            fg = ThemeColors.Contrast(bad, target) >= ThemeColors.Contrast(badButton, target) ? bad : badButton;
        }
        ConnectButton.Foreground = CompactConnect.Foreground = new SolidColorBrush(fg);
        if (_connBrush == null)
        {
            _connBrush = new SolidColorBrush(target);
            ConnectButton.Background = _connBrush;
            CompactConnect.Background = _connBrush;
            return;
        }
        var anim = new ColorAnimation(target, Motion(350))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        };
        anim.Completed += (_, _) =>
        {
            _connBrush!.BeginAnimation(SolidColorBrush.ColorProperty, null);
            _connBrush.Color = target;
        };
        _connBrush.BeginAnimation(SolidColorBrush.ColorProperty, anim);
    }

    /// <summary>Короткое уведомление в углу; само гаснет через пару секунд.</summary>
    /// <summary>
    /// Приложения Claude и ChatGPT (Electron) держат открытые соединения и свой кэш адресов, поэтому после смены DNS
    /// могут продолжать ходить по старым адресам. Программа их не трогает: закрытие чужих соединений обрывало бы
    /// и другие программы. Пользователь перезапускает приложения сам.
    /// </summary>
    private const string RestartHint = "Если Claude или ChatGPT открыты, перезапустите их: приложения помнят старые адреса";
}
