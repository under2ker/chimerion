using System.Windows;
using Dnex.Models;
using Dnex.Services;

namespace Dnex;

/// <summary>Фоновая проверка ИИ-сервисов и самого DNS-сервера с уведомлениями о падении и восстановлении</summary>
public partial class MainWindow
{
    private readonly ServiceHealth _health = new();
    /// <summary>Подключение, к которому относится история _health (сервер и время подключения).</summary>
    private string? _healthFor;
    /// <summary>Избранные серверы, которые не в подключении: отвечают ли они на DNS (по фоновому обновлению пинга).</summary>
    private readonly ServiceHealth _favHealth = new();

    /// <summary>
    /// После каждой проверки подключения (по таймеру трея, после подключения): что с каждым ИИ-сервисом и отвечает
    /// ли сам DNS-сервер. О падении — уведомление в окне и в Windows (щелчок предлагает сменить сервер), по желанию
    /// автоматическое переключение. О восстановлении — короткое уведомление. Пока есть неподтвержденная неудача,
    /// следующая проверка идет через минуту, а не через обычный интервал.
    /// </summary>
    /// <summary>Сколько фоновых проверок подряд нашли недоступный сервис. Сбрасывается при смене подключения и сети.</summary>
    private int _trayFails;

    private async Task CheckServiceHealthAsync(NetSnapshot snap)
    {
        if (_dnsUnconfirmed || DnsSwitcher.GetActive() is not { } active || _busyConn || snap.Services.Count == 0) return;
        var key = $"{active.ServerId}|{active.Since:O}";
        if (_healthFor != key) { _health.Reset(); _healthFor = key; }
        // Работает сторонний VPN: запросы идут через него, и неудачи не про сервер. Ложных тревог не поднимаем
        if (SystemCheck.ActiveVpns().Count > 0) return;
        var server = _servers.FirstOrDefault(x => x.Id == active.ServerId);
        var name = server?.ShortName ?? DnsServer.Clip(active.Name);

        var changes = _health.Update(snap.Services.Select(x => (x.Name, ServiceHealth.Classify(x))));
        bool? serverChange = null;
        if (server != null)
        {
            // Прямой запрос к серверу: отвечает ли он сам (Windows при молчащем сервере тихо уходит на запасной DNS)
            var ping = await new ServerChecker(_settings).MeasurePingAsync(server, CancellationToken.None);
            if (DnsSwitcher.GetActive()?.ServerId != active.ServerId) return; // пока ждали, подключение сменилось
            serverChange = _health.UpdateServer(ping != null);
        }

        if (serverChange == true)
        {
            // Есть запасной сервер и он отвечает: Windows уже работает через него, сервисы живы. Сообщаем мягче и
            // предлагаем сделать запасной основным (тогда подберется новый запасной)
            var backup = active.BackupId is { } bid ? _servers.FirstOrDefault(x => x.Id == bid) : null;
            if (backup != null && await new ServerChecker(_settings).MeasurePingAsync(backup, CancellationToken.None) != null)
                ReportBackupInUse(active, name, backup);
            else
                ReportDown(active, name, $"{name} не отвечает на DNS-запросы. Windows перешла на запасной DNS, ИИ-сервисы через Smart DNS не работают");
        }
        var down = changes.Where(x => x.Down).ToList();
        // «Без подмены», а сервер сам подменяет: запросы Windows шли мимо него, через DNS сети. Это не падение
        // сервера: ставим подключение заново, а не меняем сервер (замена ушла бы с выбранного человеком сервера зря)
        var notProxied = down.Where(x => x.Problem == ServiceHealth.Problem.NotProxied).ToList();
        if (notProxied.Count > 0 && server != null && serverChange != true && await BypassedAsync(server, snap, notProxied))
        {
            if (DnsSwitcher.GetActive()?.ServerId != active.ServerId) return;
            var who = string.Join(", ", notProxied.Select(x => x.Service));
            if (!await RepairBypassAsync(active, who))
                Notify($"{who}: запросы снова идут мимо сервера {name}, через DNS сети. Сервер работает. Так бывает, если DNS меняет VPN, антивирус или другая программа", "Warn");
            down = down.Except(notProxied).ToList();
        }
        if (down.Count > 0 && serverChange != true)
        {
            // Сбой у самого сервиса (страница статуса): сервер ни при чем, менять его бесполезно. Сообщаем и не переключаем
            if (await ServiceOutageAsync(down.Select(x => x.Service)) is { } outage)
                Notify($"{outage}. Сервер {name} ни при чем, менять его не нужно", "Warn");
            else
                ReportDown(active, name, ServiceHealth.DownText(name, down));
        }
        var up = changes.Where(x => !x.Down).ToList();
        if (serverChange == false) Notify($"{name} снова отвечает на DNS-запросы", "Ok");
        if (up.Count > 0) Notify(ServiceHealth.UpText(name, up), "Ok");

        // Неподтвержденная неудача: перепроверить через минуту, чтобы быстрее узнать о падении или о том, что все в порядке.
        // Подтвержденная и повторяющаяся: пауза растет (ProbeGate.Backoff), чтобы не слать запросы к лежащему сервису
        _trayFails = snap.Services.Any(x => !x.Unconfirmed && !x.Access.StartsWith('✓')) ? _trayFails + 1 : 0;
        var normal = TimeSpan.FromMinutes(Math.Clamp(_settings.TrayCheckMinutes, 1, 60));
        var next = _health.Suspicious ? TimeSpan.FromMinutes(1) : ProbeGate<NetSnapshot>.Backoff(normal, _trayFails);
        if (next > normal && _trayTimer.Interval <= normal) Log($"Проверки подряд неудачны: следующая через {next.TotalMinutes:0} мин, чтобы не слать лишних запросов");
        if (_trayTimer.Interval != next) { _trayTimer.Stop(); _trayTimer.Interval = next; _trayTimer.Start(); }
    }

    /// <summary>Сервер на прямой запрос подменяет адрес сервиса, который Windows получила без подмены.</summary>
    private async Task<bool> BypassedAsync(DnsServer server, NetSnapshot snap, IReadOnlyList<ServiceHealth.Change> notProxied)
    {
        foreach (var c in notProxied)
        {
            if (snap.Services.FirstOrDefault(x => x.Name == c.Service) is not { } st) continue;
            try
            {
                var ips = (await new ServerChecker(_settings).ResolveViaAsync(server, st.Host, CancellationToken.None)).Ips;
                if (ConnectionMonitor.Bypassed(st.ResolvedIp, ips)) return true;
            }
            catch (Exception) { }
        }
        return false;
    }

    private DateTime _bypassRepaired = DateTime.MinValue;

    /// <summary>
    /// Запросы шли мимо сервера: ставим то же подключение заново (адаптеры, правила NRPT, прокси). Не чаще раза в
    /// 10 минут: если DNS снова и снова уводит другая программа, повторы ничего не дадут. False — повтор пропущен.
    /// </summary>
    private async Task<bool> RepairBypassAsync(DnsSwitcher.ActiveConnection active, string who)
    {
        if (DateTime.Now - _bypassRepaired < TimeSpan.FromMinutes(10)) return false;
        if (_busyConn || _uacDeclined || _disconnectFailed || NoAutoDns) return false;
        if (_servers.FirstOrDefault(x => x.Id == active.ServerId) is not { } same) return false;
        _bypassRepaired = DateTime.Now;
        Log($"Проверка сервисов: запросы к {who} шли мимо сервера «{same.DisplayName}», через DNS сети. Сам сервер отвечает и подменяет адреса. Ставлю подключение заново");
        HideUndo();
        bool ok = await ConnectToAsync(same, auto: true);
        Notify(ok ? $"{who}: запросы шли мимо сервера {same.ShortName}, подключение поставлено заново"
                  : $"{who}: запросы идут мимо сервера {same.ShortName}, поставить подключение заново не удалось. Подробности в журнале",
               ok ? "Warn" : "Bad", logLine: null, feature: FeatureWatchdog);
        return true;
    }

    /// <summary>Сервисы или сервер упали: журнал, уведомление и, если включено, переключение на лучший рабочий сервер.</summary>
    private void ReportDown(DnsSwitcher.ActiveConnection active, string name, string text)
    {
        Log("Проверка сервисов: " + text);
        if (_settings.AutoSwitchOnServiceDown && AutoSwitchOk && !_uacDeclined)
        {
            Notify(text + ". Переключаюсь на лучший рабочий сервер", "Bad", logLine: null);
            _ = SwitchToNextBestAsync(active);
            return;
        }
        if (IsVisible && WindowState != WindowState.Minimized) ShowToast(text, "Bad", FeatureServices); // спрятано: одно уведомление Windows, с действием
        Balloon(10000, NoticeTitle(FeatureServices), PrivacyGuard.Mask(Loc.T(text)) + Loc.T(". Нажмите, чтобы сменить сервер"),
            System.Windows.Forms.ToolTipIcon.Warning, () =>
        {
            ShowFromTray();
            if (DnsSwitcher.GetActive() is { } now && now.ServerId == active.ServerId &&
                DnexDialog.Ask("Сменить сервер?", text + ".\n\nCHIMERION подключится к лучшему рабочему серверу из списка.", "Сменить", windowTitle: "Проверка сервисов"))
                _ = SwitchToNextBestAsync(now, byUser: true);
        });
    }

    /// <summary>Основной сервер молчит, работает запасной: уведомление и предложение сделать запасной основным.</summary>
    private void ReportBackupInUse(DnsSwitcher.ActiveConnection active, string name, DnsServer backup)
    {
        var text = $"{name} не отвечает, работает запасной сервер {backup.ShortName}";
        Log("Проверка сервисов: " + text);
        if (_settings.AutoSwitchOnServiceDown && AutoSwitchOk && !_uacDeclined)
        {
            Notify(text + ". Делаю его основным", "Warn", logLine: null, feature: FeatureWatchdog);
            _ = ConnectToAsync(backup, auto: true);
            return;
        }
        if (IsVisible && WindowState != WindowState.Minimized) ShowToast(text, "Warn", FeatureWatchdog);
        Balloon(8000, NoticeTitle(FeatureWatchdog), PrivacyGuard.Mask(Loc.T(text)) + Loc.T(". Нажмите, чтобы сделать его основным"), System.Windows.Forms.ToolTipIcon.Warning, () =>
        {
            ShowFromTray();
            if (DnsSwitcher.GetActive() is { } now && now.ServerId == active.ServerId &&
                DnexDialog.Ask("Сделать запасной сервер основным?", text + ".\n\nCHIMERION подключится к нему и подберет новый запасной.", "Сделать основным", windowTitle: "Проверка сервисов"))
                _ = ConnectToAsync(backup);
        });
    }

    /// <summary>Уведомление в окне и, если окно спрятано, в Windows.</summary>
    /// <param name="logLine">Строка в журнал: пусто — текст с приставкой «Проверка сервисов:», null — не писать (вызывающий уже записал).</param>
    // Названия функций в уведомлениях: по ним видно, кто сообщает
    private const string FeatureServices = "Мониторинг сервисов", FeatureWatchdog = "Сторож", FeatureFavorites = "Избранные серверы",
        FeatureSites = "Проверка сайтов", FeatureSafety = "Защита аккаунтов", FeatureBypass = "Обход YouTube и Discord", FeatureUpdate = "Обновление";

    /// <param name="feature">Какая функция сообщает: подпись над текстом в окне и в заголовке уведомления Windows.</param>
    private void Notify(string text, string kind, string? logLine = "", string feature = FeatureServices)
    {
        if (logLine != null) Log(logLine.Length > 0 ? logLine : $"{feature}: {text}");
        ShowToast(text, kind, feature);
        // Предупреждения и ошибки при спрятанном окне ShowToast сам показывает в Windows: второе такое же не нужно
        if (kind == "Ok" && (!IsVisible || WindowState == WindowState.Minimized) && _tray != null)
            Balloon(6000, NoticeTitle(feature), PrivacyGuard.Mask(Loc.T(text)), System.Windows.Forms.ToolTipIcon.Info);
    }

    /// <summary>
    /// Избранные серверы (кроме того, к которому подключено) после фонового обновления пинга: перестал ли какой-то
    /// отвечать на DNS. Сообщаем один раз, когда перестал, и один раз, когда снова отвечает.
    /// </summary>
    private void CheckFavorites(IReadOnlyCollection<DnsServer> answered)
    {
        var activeId = DnsSwitcher.GetActive()?.ServerId;
        var favs = _servers.Where(x => x.IsFavorite && x.Id != activeId).ToList();
        if (favs.Count == 0) return;
        var byKey = favs.ToDictionary(x => x.Id.ToString());
        var changes = _favHealth.Update(favs.Select(x => (x.Id.ToString(), answered.Contains(x) ? ServiceHealth.Problem.None : ServiceHealth.Problem.NoDns)));
        foreach (var ch in changes)
        {
            if (!byKey.TryGetValue(ch.Service, out var srv)) continue;
            Notify(ch.Down ? $"Избранный сервер {srv.ShortName} перестал отвечать на DNS-запросы" : $"Избранный сервер {srv.ShortName} снова отвечает", ch.Down ? "Warn" : "Ok", feature: FeatureFavorites);
        }
    }
}
